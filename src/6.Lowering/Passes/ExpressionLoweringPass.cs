using Builder.Declaration;
using Builder.Tokenizer;
using SyntaxTree;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Lowering.Passes;

/// <summary>
/// Lowers high-level expression constructs to simpler ANF-style statement+expression forms.
/// Runs last in the per-file desugaring pipeline (after ControlFlowLoweringPass).
///
/// Sub-transformations applied in-order during a single recursive walk:
/// <list type="bullet">
///   <item>1a. Chained comparisons: <c>a &lt; b &lt; c</c> -> <c>(a &lt; b) and (b &lt; c)</c></item>
///   <item>1b. None-coalescing: <c>a ?? b</c> -> temp vars + WhenStatement (preserves lazy eval)</item>
///   <item>1c. Force-unwrap: <c>a!!</c> -> <c>a.unwrap()</c> -- handled by <see cref="OperatorLoweringPass"/>
///         so that stdlib bodies (which bypass this pass) are also covered.</item>
///   <item>1d. Optional member access: <c>a?.prop</c> -> temp vars + WhenStatement</item>
/// </list>
///
/// Hoisting transforms (1b, 1d) use ANF lifting: they return a list of statements
/// to splice before the containing statement plus a replacement <see cref="IdentifierExpression"/>.
/// </summary>
internal sealed class ExpressionLoweringPass(PostprocessingContext ctx)
{
    private const string NoneTypeName = "None";
    private const string TypeIdFieldName = "type_id";
    private const string MaybeTypeName = "Optional";

    private int _tempCount;

    /// <summary>
    /// Set true whenever this run synthesizes a <see cref="WhenStatement"/> that a subsequent
    /// <see cref="PatternLoweringPass"/> must still fold into an if/else chain — i.e. an absence-when
    /// from <c>??</c>/<c>?.</c> lowering, or a hoisted when-expression. The pipeline reads this after
    /// the first ELP run to decide whether the second PLP+ELP round is needed at all; when nothing
    /// produced a WhenStatement, that round is a pure no-op re-walk and is skipped.
    /// </summary>
    public bool ProducedWhenStatement { get; private set; }

    private string NextTempName(string prefix)
    {
        return $"_{prefix}_{_tempCount++}";
    }

    /// <summary>What the routine being lowered returns, so a returned arm of a variant is wrapped into it.</summary>
    private TypeSymbol? _returnType;

    public void Run(Program program)
    {
        BodyDispatch.RunOnProgram(registry: ctx.Registry, program: program, lower: r =>
        {
            _returnType = r.ReturnType?.ResolvedType;
            Statement lowered = LowerStatementFull(stmt: r.Body);
            _returnType = null;
            return lowered;
        });
    }

    // --- Statement lowering ------------------------------------------------------

    /// <summary>
    /// Fully lowers a statement, wrapping in a <see cref="BlockStatement"/> if hoisted
    /// statements need to precede it.
    /// </summary>
    private Statement LowerStatementFull(Statement stmt)
    {
        (List<Statement> hoisted, Statement lowered) = LowerStatement(stmt: stmt);
        if (hoisted.Count == 0)
        {
            return lowered;
        }

        var stmts = new List<Statement>(capacity: hoisted.Count + 1);
        stmts.AddRange(collection: hoisted);
        stmts.Add(item: lowered);
        return new BlockStatement(Statements: stmts, Location: stmt.Location);
    }

    /// <summary>
    /// Lowers a statement, returning any statements that must be prepended before it.
    /// </summary>
    private (List<Statement> Hoisted, Statement Lowered) LowerStatement(Statement stmt)
    {
        return stmt switch
        {
            // -- Compound: recurse into children --------------------------------
            BlockStatement b => LowerBlockStatement(b: b),
            IfStatement ifs => LowerIfStatement(ifs: ifs),
            WhileStatement w => LowerWhileStatement(w: w),
            LoopStatement loop => LowerLoopStatement(loop: loop, stmt: stmt),
            WhenStatement w => LowerWhenStatement(w: w),
            UsingStatement u => LowerUsingStatement(u: u),
            DangerStatement d => LowerDangerStatement(d: d, stmt: stmt),
            // -- Simple: lower the contained expressions -------------------------
            AssignmentStatement asgn => LowerAssignmentStatement(asgn: asgn, stmt: stmt),
            DeclarationStatement
            {
                Declaration: VariableDeclaration { Initializer: not null } vd
            } decl => LowerDeclarationStatement(decl: decl, vd: vd, stmt: stmt),
            ReturnStatement { Value: not null } ret => LowerReturnStatement(ret: ret, stmt: stmt),
            ExpressionStatement { Expression: CompoundAssignmentExpression } es =>
                LowerCompoundAssignmentStatement(es: es),
            ExpressionStatement es => LowerExpressionStatement(es: es, stmt: stmt),
            DropStatement ds => LowerDropStatement(ds: ds, stmt: stmt),
            ThrowStatement t => LowerThrowStatement(t: t, stmt: stmt),
            // D-AST-7: recurse into variant return value expressions.
            VariantReturnStatement { Value: not null } vrs => LowerVariantReturnStatement(vrs: vrs,
                stmt: stmt),
            _ => ([], stmt)
        };
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerBlockStatement(BlockStatement b)
    {
        List<Statement> loweredList = LowerStatementList(stmts: b.Statements);
        if (ReferenceEquals(objA: loweredList, objB: b.Statements))
        {
            return ([], b);
        }

        return ([], b with { Statements = loweredList });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerLoopStatement(LoopStatement loop,
        Statement stmt)
    {
        Statement body = LowerStatementFull(stmt: loop.Body);
        if (ReferenceEquals(objA: body, objB: loop.Body))
        {
            return ([], stmt);
        }

        return ([], loop with { Body = body });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerDangerStatement(DangerStatement d,
        Statement stmt)
    {
        Statement lowered = LowerStatementFull(stmt: d.Body);
        if (ReferenceEquals(objA: lowered, objB: d.Body))
        {
            return ([], stmt);
        }

        return ([], d with { Body = (BlockStatement)lowered });
    }

    // Lowers a when-statement: lowers the subject expression and each clause body.
    private (List<Statement> Hoisted, Statement Lowered) LowerWhenStatement(WhenStatement w)
    {
        (List<Statement> subjH, Expression loweredSubj) = LowerExpr(expr: w.Expression);
        bool clauseChanged = false;
        var clauses = new List<WhenClause>(capacity: w.Clauses.Count);
        foreach (WhenClause c in w.Clauses)
        {
            Statement lBody = LowerStatementFull(stmt: c.Body);
            if (!ReferenceEquals(objA: lBody, objB: c.Body))
            {
                clauses.Add(item: c with { Body = lBody });
                clauseChanged = true;
            }
            else
            {
                clauses.Add(item: c);
            }
        }

        bool changed = !ReferenceEquals(objA: loweredSubj, objB: w.Expression) || clauseChanged;
        if (!changed && subjH.Count == 0)
        {
            return ([], w);
        }

        return (subjH, w with { Expression = loweredSubj, Clauses = clauses });
    }

    // Lowers a using-statement: lowers the resource expression and body/fallback.
    private (List<Statement> Hoisted, Statement Lowered) LowerUsingStatement(UsingStatement u)
    {
        (List<Statement> hoisted, Expression loweredRes) = LowerExpr(expr: u.Resource);
        Statement body = LowerStatementFull(stmt: u.Body);
        bool changed = !ReferenceEquals(objA: loweredRes, objB: u.Resource) ||
                       !ReferenceEquals(objA: body, objB: u.Body);
        if (!changed && hoisted.Count == 0)
        {
            return ([], u);
        }

        return (hoisted, u with { Resource = loweredRes, Body = body });
    }

    // Lowers an if-statement: lowers the condition and both branches.
    private (List<Statement> Hoisted, Statement Lowered) LowerIfStatement(IfStatement ifs)
    {
        (List<Statement> condH, Expression loweredCond) = LowerExpr(expr: ifs.Condition);
        Statement then = LowerStatementFull(stmt: ifs.ThenStatement);
        Statement? elseS = ifs.ElseStatement != null
            ? LowerStatementFull(stmt: ifs.ElseStatement)
            : null;
        bool changed = !ReferenceEquals(objA: loweredCond, objB: ifs.Condition) ||
                       !ReferenceEquals(objA: then, objB: ifs.ThenStatement) ||
                       !ReferenceEquals(objA: elseS, objB: ifs.ElseStatement);
        if (!changed && condH.Count == 0)
        {
            return ([], ifs);
        }

        return (condH,
            ifs with { Condition = loweredCond, ThenStatement = then, ElseStatement = elseS });
    }

    // Lowers a while-statement: lowers the condition and the body.
    private (List<Statement> Hoisted, Statement Lowered) LowerWhileStatement(WhileStatement w)
    {
        (List<Statement> condH, Expression loweredCond) = LowerExpr(expr: w.Condition);
        Statement body = LowerStatementFull(stmt: w.Body);
        bool changed = !ReferenceEquals(objA: loweredCond, objB: w.Condition) ||
                       !ReferenceEquals(objA: body, objB: w.Body);
        if (!changed && condH.Count == 0)
        {
            return ([], w);
        }

        return (condH, w with { Condition = loweredCond, Body = body });
    }

    // Lowers a compound-assignment expression-statement: discards the residual LHS reference
    // and collapses the hoisted assignment(s) into the statement position.
    private (List<Statement> Hoisted, Statement Lowered) LowerCompoundAssignmentStatement(
        ExpressionStatement es)
    {
        // Compound assignment in statement position: the result value is discarded.
        // LowerExpr for the fallback path returns (hoisted=[AssignmentStatement], residual=LHS).
        // Don't emit the residual as a bare expression statement.
        (List<Statement> hoisted, Expression loweredExpr) = LowerExpr(expr: es.Expression);
        if (hoisted.Count == 0)
        {
            return ([], es with { Expression = loweredExpr });
        }

        if (hoisted.Count == 1)
        {
            return ([], hoisted[index: 0]);
        }

        return ([], new BlockStatement(Statements: hoisted, Location: es.Location));
    }

    // Lowers an assignment statement, auto-wrapping the value into an Optional creator when the
    // target member field is Optional[T] and the value is a bare T.
    private (List<Statement> Hoisted, Statement Lowered) LowerAssignmentStatement(
        AssignmentStatement asgn, Statement stmt)
    {
        // The position an element assignment writes to (`xs[0] = v`) is read like any expression, before the value.
        if (asgn.Target is IndexExpression target)
        {
            (List<Statement> indexHoisted, Expression loweredIndex) = LowerExpr(expr: target.Index);
            if (indexHoisted.Count > 0 || !ReferenceEquals(objA: loweredIndex, objB: target.Index))
            {
                AssignmentStatement retargeted = asgn with { Target = target with { Index = loweredIndex } };
                (List<Statement> rest, Statement lowered) = LowerAssignmentStatement(asgn: retargeted, stmt: retargeted);
                indexHoisted.AddRange(collection: rest);
                return (indexHoisted, lowered);
            }
        }

        (List<Statement> hoisted, Expression loweredVal) = LowerExpr(expr: asgn.Value);
        // Optional auto-wrap on a member store: `me.field = x` where `field : Optional[T]` and
        // `x : T` boxes the bare value into `Optional[T](present: true, value: x)` as a real
        // CreatorExpression (codegen's record-creator path builds the { i1, T } aggregate),
        // instead of codegen hand-building the insertvalue at the store site.
        Expression effectiveVal =
            TryWrapStored(targetType: asgn.Target.ResolvedType, init: loweredVal) ??
            TryWrapMemberMaybe(target: asgn.Target, value: loweredVal) ??
            TryWrapVariantArm(targetType: asgn.Target.ResolvedType, init: loweredVal) ?? loweredVal;
        if (hoisted.Count == 0 && ReferenceEquals(objA: effectiveVal, objB: asgn.Value))
        {
            return ([], stmt);
        }

        return (hoisted, asgn with { Value = effectiveVal });
    }

    // Lowers a variable declaration statement with an initializer, auto-wrapping carrier types.
    private (List<Statement> Hoisted, Statement Lowered) LowerDeclarationStatement(
        DeclarationStatement decl, VariableDeclaration vd, Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredInit) = LowerExpr(expr: vd.Initializer!);
        Expression effectiveInit =
            TryWrapStored(targetType: vd.Type?.ResolvedType, init: loweredInit) ??
            TryWrapCarrier(varType: vd.Type, init: loweredInit) ?? loweredInit;
        if (hoisted.Count == 0 && ReferenceEquals(objA: effectiveInit, objB: vd.Initializer))
        {
            return ([], stmt);
        }

        return (hoisted, decl with { Declaration = vd with { Initializer = effectiveInit } });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerReturnStatement(ReturnStatement ret,
        Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredVal) = LowerExpr(expr: ret.Value!);
        // A value of one of the variant's types, returned as the variant: `return text` from `-> S64 | Text`.
        loweredVal = TryWrapStored(targetType: _returnType, init: loweredVal) ??
                     TryWrapVariantArm(targetType: _returnType, init: loweredVal) ?? loweredVal;
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredVal, objB: ret.Value))
        {
            return ([], stmt);
        }

        return (hoisted, ret with { Value = loweredVal });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerExpressionStatement(
        ExpressionStatement es, Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredExpr) = LowerExpr(expr: es.Expression);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredExpr, objB: es.Expression))
        {
            return ([], stmt);
        }

        return (hoisted, es with { Expression = loweredExpr });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerDropStatement(DropStatement ds,
        Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredExpr) = LowerExpr(expr: ds.Expression);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredExpr, objB: ds.Expression))
        {
            return ([], stmt);
        }

        return (hoisted, ds with { Expression = loweredExpr });
    }

    private (List<Statement> Hoisted, Statement Lowered) LowerThrowStatement(ThrowStatement t,
        Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredErr) = LowerExpr(expr: t.Error);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredErr, objB: t.Error))
        {
            return ([], stmt);
        }

        return (hoisted, t with { Error = loweredErr });
    }

    // D-AST-7: recurse into variant return value expressions.
    private (List<Statement> Hoisted, Statement Lowered) LowerVariantReturnStatement(
        VariantReturnStatement vrs, Statement stmt)
    {
        (List<Statement> hoisted, Expression loweredVal) = LowerExpr(expr: vrs.Value!);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredVal, objB: vrs.Value))
        {
            return ([], stmt);
        }

        return (hoisted, vrs with { Value = loweredVal });
    }

    /// <summary>
    /// Lowers a flat statement list, splicing in hoisted statements at each site.
    /// Returns the original list if no changes were made (preserving reference identity).
    /// </summary>
    private List<Statement> LowerStatementList(List<Statement> stmts)
    {
        var result = new List<Statement>(capacity: stmts.Count);
        bool anyChanged = false;

        foreach (Statement stmt in stmts)
        {
            (List<Statement> hoisted, Statement lowered) = LowerStatement(stmt: stmt);
            if (hoisted.Count > 0 || !ReferenceEquals(objA: lowered, objB: stmt))
            {
                anyChanged = true;
            }

            result.AddRange(collection: hoisted);
            result.Add(item: lowered);
        }

        return anyChanged
            ? result
            : stmts;
    }

    // --- Expression lowering -----------------------------------------------------

    /// <summary>
    /// Lowers an expression, returning:
    /// <list type="bullet">
    ///   <item>A list of statements to hoist before the containing statement.</item>
    ///   <item>A replacement expression (often the original, or a temp-var ref).</item>
    /// </list>
    /// </summary>
    /// <summary>
    /// Lowers <c>steal x</c>. The wrapper goes, except on a record whose copy takes one more count (a <c>Text</c>, a
    /// record holding a counted value): there the copy pass that runs later must see the move, or it would
    /// copy the value into its new place while the name it was taken from is never torn down, and the count stays
    /// one too high.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerSteal(StealExpression steal)
    {
        (List<Statement> hoisted, Expression operand) = LowerExpr(expr: steal.Operand);
        TypeSymbol? type = steal.Operand.ResolvedType;
        // A counted handle keeps the stripped form: the lowerings after this one balance a handle's count by the
        // copy they add for it (a Mielia construction takes a handle it is given without one).
        if (type is null or EntityTypeSymbol || TypeRegistry.GetRcWrapperBaseName(type: type) is not null)
        {
            return (hoisted, operand);
        }

        TypeRegistry.Lifecycle lifecycle = ctx.Registry.GetLifecycle(type: type);
        return lifecycle is { IsBorrow: false, Store: not null }
            ? (hoisted, steal with { Operand = operand })
            : (hoisted, operand);
    }

    private (List<Statement> Hoisted, Expression Expr) LowerExpr(Expression expr)
    {
        return expr switch
        {
            // -- Step 0: flow-narrowed read ---------------------------------------
            // `x` narrowed to a single arm/payload of a carrier/variant (SA set NarrowedFrom =
            // declared aggregate, ResolvedType = the arm). Rewrite the read into a payload extraction
            // from the full underlying value so codegen loads the arm, not the whole aggregate.
            IdentifierExpression { NarrowedFrom: not null } narrowedId => LowerNarrowedIdentifier(
                narrowedId: narrowedId),
            // -- Step 1a: chained comparisons -------------------------------------
            // Multi-comparison chains (a <= b <= c) are lowered to pairwise comparisons
            // joined by And. The And must then be further lowered to ConditionalExpression.
            ChainedComparisonExpression chain => LowerChainedComparisonExpr(chain: chain),
            // -- Steps 1b/1e/1f-2/1f-3/1g/1h/1h-2/1j: binary expression dispatch ---
            BinaryExpression bin => LowerBinaryExpr(bin: bin, expr: expr),
            // -- Step 1c: force-unwrap (!!) -- handled by OperatorLoweringPass --------
            // !! is desugared to operand.unwrap() in OperatorLoweringPass so that
            // stdlib bodies (which bypass ExpressionLoweringPass) are also covered.
            // try/check/lookup recovery: splice in the recovery-variant call SA analyzed and lower that. One SA left
            // unbound (a call on a receiver whose type is still a parameter) stays a recovery, so monomorphization
            // binds the concrete receiver's variant. Dropping to the inner call would drop the `try`.
            RecoveryExpression recovery => recovery.LoweredCall is { } loweredCall
                ? LowerExpr(expr: loweredCall)
                : ([], recovery),
            // -- Step 1f: carrier absence checks (is None / is None) -------------
            IsPatternExpression ipe => LowerIsPatternExpression(ipe: ipe),
            // -- Step 1i: logical not -> ConditionalExpression ----------------------
            // Lowers "not x" to a conditional: true branch yields false, false branch yields true.
            // BitwiseNot (~) on FlagsTypeSymbol stays as UnaryExpression for OperatorLoweringPass.
            UnaryExpression { Operator: UnaryOperator.Not } notExpr => LowerLogicalNot(
                notExpr: notExpr),
            UnaryExpression unary => LowerGenericUnary(unary: unary, expr: expr),
            CallExpression call => LowerCallExpr(call: call, expr: expr),
            MemberExpression mem => LowerMemberExpr(mem: mem, expr: expr),
            IndexExpression idx => LowerIndexExpr(idx: idx, expr: expr),
            NamedArgumentExpression named =>
                // Strip the wrapper -- after SA the argument is already in its correct position.
                LowerExpr(expr: named.Value),
            CreatorExpression creator => LowerCreatorExpr(creator: creator, expr: expr),
            GenericMemberRoutineCallExpression gmc => LowerGenericMemberRoutineCall(gmc: gmc,
                expr: expr),
            CompoundAssignmentExpression compound => LowerCompoundAssignment(compound: compound),
            // `steal handle` takes the entity out through the handle's release_inner.
            StealExpression { TakesInnerThrough: { } release } steal => LowerExpr(expr: new CallExpression(
                Callee: new MemberExpression(Object: steal.Operand, MemberName: release.Name, Location: steal.Location),
                Arguments: [],
                Location: steal.Location)
            {
                ResolvedRoutine = release,
                ResolvedType = steal.ResolvedType,
                ConsumesReceiver = true,
                LoweringKind = Verification.CallClassifier.ClassifyMemberRoutineCall(memberRoutine: release)
            }),
            StealExpression steal => LowerSteal(steal: steal),
            InsertedTextExpression ftext => LowerInsertedText(ftext: ftext, expr: expr),
            ConditionalExpression cond => LowerConditionalExpr(cond: cond),
            TupleLiteralExpression tuple => LowerTupleLiteral(tuple: tuple),
            ListLiteralExpression list => LowerListLiteral(list: list),
            SetLiteralExpression set => LowerSetLiteral(set: set),
            DictLiteralExpression dict => LowerDictLiteral(dict: dict),
            DictEntryLiteralExpression dictEntry => LowerDictEntryLiteral(dictEntry: dictEntry),
            RangeExpression range => LowerRange(range: range),
            WhenExpression whenExpr => LowerWhenExpr(whenExpr: whenExpr, expr: expr),
            IdentifierExpression id => LowerIdentifierExpr(id: id, expr: expr),
            // Bare unsuffixed literals: rewrite LiteralType to the SA-resolved concrete type
            // so codegen never receives UndecidedInteger / UndecidedDecimal tokens.
            LiteralExpression { LiteralType: TokenType.UndecidedInteger } undecInt => ([],
                undecInt with
                {
                    LiteralType = ResolveUndecidedIntegerLiteral(undecInt: undecInt)
                }),
            LiteralExpression { LiteralType: TokenType.UndecidedDecimal } undecDec => ([],
                undecDec with
                {
                    LiteralType = ResolveUndecidedDecimalLiteral(undecDec: undecDec)
                }),
            // Lambda bodies are lifted to top-level routines by LambdaLiftingPass, which runs
            // AFTER this pass — so the lifted body is never lowered again. Descend into the body
            // here so its undecided-integer and undecided-decimal literals get a concrete token type.
            // otherwise codegen treats them as text string constants, producing an IR type mismatch
            // in arithmetic operations.
            // Lambda bodies are expression-position and cannot carry hoisted statements, so only
            // rewrite when lowering produced none; complex bodies with coalesce or optional-member
            // access fall through unchanged.
            LambdaExpression lambda => LowerLambdaExpr(lambda: lambda, expr: expr),
            _ => ([], expr)
        };
    }

    // Step 0: rewrites a flow-narrowed identifier to a carrier/variant payload extraction.
    private static (List<Statement> Hoisted, Expression Expr) LowerNarrowedIdentifier(
        IdentifierExpression narrowedId)
    {
        TypeSymbol declared = narrowedId.NarrowedFrom!;
        TypeSymbol target = narrowedId.ResolvedType!;
        SourceLocation nloc = narrowedId.Location;

        IdentifierExpression rawRead()
        {
            return new IdentifierExpression(Name: narrowedId.Name, Location: nloc)
            {
                ResolvedType = declared
            };
        }

        CarrierPayloadExpression extractStep(Expression carrier, TypeSymbol step)
        {
            return new CarrierPayloadExpression(Carrier: carrier,
                ConcreteType: TypeInfoToExpr(type: step, loc: nloc),
                Location: nloc) { ResolvedType = step };
        }

        // Non-carrier variant: extract along the arm path — which may be NESTED, e.g. an
        // `Outer` narrowed to `Inner` then to `Inner`'s arm `S32` yields Outer -> Inner -> S32
        // (each level a field-1 payload load).
        if (declared is VariantTypeSymbol variant && !IsMaybeRecord(type: declared) &&
            !IsCheck(type: declared) &&
            FindVariantArmPath(from: variant, target: target) is { } path)
        {
            Expression acc = rawRead();
            foreach (TypeSymbol step in path)
            {
                acc = extractStep(carrier: acc, step: step);
            }

            return ([], acc);
        }

        // Carrier (Optional/Check): single-level payload extraction.
        return ([], extractStep(carrier: rawRead(), step: target));
    }

    // Dispatches all binary-expression lowering by operator and operand types.
    private static bool IsFlagsOrChoice(TypeSymbol type)
    {
        return type is FlagsTypeSymbol or ChoiceTypeSymbol;
    }

    private (List<Statement> Hoisted, Expression Expr) LowerBinaryExpr(BinaryExpression bin,
        Expression expr)
    {
        return bin switch
        {
            // Step 1b: none-coalescing (??) -> temp + when-statement
            { Operator: BinaryOperator.NoneCoalesce } => LowerNoneCoalesce(binary: bin),
            // Step 1e: flags combination (and on FlagsTypeSymbol) -> bitwise op
            {
                Operator: BinaryOperator.And,
                Left.ResolvedType: FlagsTypeSymbol
            } => LowerFlagsCombination(binary: bin),
            // Step 1f-2: variant type test (x is T / x isnot T) -> type_id compare
            {
                Operator: BinaryOperator.Is or BinaryOperator.IsNot,
                Left.ResolvedType: VariantTypeSymbol
            } => LowerVariantIsExpression(bin: bin),
            // Step 1f-3: choice discriminant test (`is`/`isnot` or `==`/`!=`) -> S32 equality
            {
                Operator: BinaryOperator.Is or BinaryOperator.IsNot
                    or BinaryOperator.Equal or BinaryOperator.NotEqual,
                Left.ResolvedType: ChoiceTypeSymbol ct
            } => LowerChoiceIsExpression(bin: bin, choiceType: ct),
            // `x == none` / `x != none` on a carrier -> `x is None` / `x isnot None`
            {
                Operator: BinaryOperator.Equal or BinaryOperator.NotEqual,
                Right: LiteralExpression { LiteralType: TokenType.NoneValue },
                Left.ResolvedType: { } noneOperand
            } when !IsFlagsOrChoice(type: noneOperand) => LowerIsPatternExpression(ipe: new IsPatternExpression(
                Expression: bin.Left,
                Pattern: new TypePattern(Type: new TypeExpression(Name: "None", GenericArguments: null,
                        Location: bin.Location),
                    VariableName: null, Bindings: null, Location: bin.Location),
                IsNegated: bin.Operator == BinaryOperator.NotEqual,
                Location: bin.Location) { ResolvedType = bin.ResolvedType }),
            // Step 1g: boolean And -> short-circuit ConditionalExpression
            { Operator: BinaryOperator.And, Left.ResolvedType: not FlagsTypeSymbol } =>
                LowerBooleanAnd(bin: bin),
            // Step 1h: boolean Or -> short-circuit ConditionalExpression
            { Operator: BinaryOperator.Or } => LowerBooleanOr(bin: bin),
            // Step 1h-2: obeys -> buildtime Bool literal
            { Operator: BinaryOperator.Obeys } => LowerObeysExpr(
                obeysBin: bin),
            // Step 1j: binary-assign with Optional member target
            { Operator: BinaryOperator.Assign } => LowerBinaryAssign(assignBin: bin, expr: expr),
            // Recursive descent for all other binary nodes
            _ => LowerGenericBinary(bin: bin, expr: expr)
        };
    }

    // Step 1a: lowers a chained comparison, further lowering the resulting And to a conditional.
    private (List<Statement> Hoisted, Expression Expr) LowerChainedComparisonExpr(
        ChainedComparisonExpression chain)
    {
        (List<Statement> h, Expression lowered) = LowerChainedComparison(chain: chain);
        if (lowered is BinaryExpression { Operator: BinaryOperator.And } andBin)
        {
            (List<Statement> andH, Expression andLowered) = LowerBooleanAnd(bin: andBin);
            return (Concat(a: h, b: andH), andLowered);
        }

        return (h, lowered);
    }

    // Step 1h-2: folds obeys/disobeys to a buildtime Bool literal (true for obeys, false for disobeys).
    private (List<Statement> Hoisted, Expression Expr) LowerObeysExpr(BinaryExpression obeysBin)
    {
        bool obeysValue = obeysBin.Operator == BinaryOperator.Obeys;
        return ([], new LiteralExpression(Value: obeysValue,
            LiteralType: obeysValue
                ? TokenType.True
                : TokenType.False,
            Location: obeysBin.Location)
        {
            ResolvedType = obeysBin.ResolvedType ?? ctx.Registry.LookupType(name: "Bool")
        });
    }

    // Step 1j: lowers a binary-assign expression, auto-wrapping the RHS into an Optional creator
    // when the LHS member field type is Optional[T] and the RHS is a bare T.
    private (List<Statement> Hoisted, Expression Expr) LowerBinaryAssign(
        BinaryExpression assignBin, Expression expr)
    {
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: assignBin.Left);
        (List<Statement> rightH, Expression loweredRight) = LowerExpr(expr: assignBin.Right);
        // The target's declared type: a variable narrowed by an earlier `is` is still the variant it was declared as.
        TypeSymbol? targetType = loweredLeft is IdentifierExpression named &&
                                 ctx.Registry.LookupVariable(name: named.Name) is { } declared
            ? declared.Type
            : loweredLeft.ResolvedType;
        Expression wrappedRight = TryWrapStored(targetType: targetType, init: loweredRight) ??
                                  TryWrapMemberMaybe(target: loweredLeft, value: loweredRight) ??
                                  TryWrapVariantArm(targetType: targetType, init: loweredRight) ?? loweredRight;
        List<Statement> hoisted = Concat(a: leftH, b: rightH);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredLeft, objB: assignBin.Left) &&
            ReferenceEquals(objA: wrappedRight, objB: assignBin.Right))
        {
            return ([], expr);
        }

        return (hoisted, assignBin with { Left = loweredLeft, Right = wrappedRight });
    }

    // Recursive descent for generic binary nodes (no special operator handling needed).
    private (List<Statement> Hoisted, Expression Expr) LowerGenericBinary(BinaryExpression bin,
        Expression expr)
    {
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: bin.Left);
        (List<Statement> rightH, Expression loweredRight) = LowerExpr(expr: bin.Right);
        // The left operand runs first even when the right one hoists setup (see HoistAfter).
        var hoisted = new List<Statement>(collection: leftH);
        var leftFirst = new List<Expression> { loweredLeft };
        HoistAfter(hoisted: hoisted, setup: rightH, earlier: leftFirst);
        loweredLeft = leftFirst[index: 0];
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredLeft, objB: bin.Left) &&
            ReferenceEquals(objA: loweredRight, objB: bin.Right))
        {
            return ([], expr);
        }

        return (hoisted, bin with { Left = loweredLeft, Right = loweredRight });
    }

    // Recursive descent for generic unary nodes (non-Not operators).
    private (List<Statement> Hoisted, Expression Expr) LowerGenericUnary(UnaryExpression unary,
        Expression expr)
    {
        (List<Statement> h, Expression lowered) = LowerExpr(expr: unary.Operand);
        if (h.Count == 0 && ReferenceEquals(objA: lowered, objB: unary.Operand))
        {
            return ([], expr);
        }

        return (h, unary with { Operand = lowered });
    }

    // Recursive descent for index expressions: lowers both the object and the index sub-expressions.
    private (List<Statement> Hoisted, Expression Expr) LowerIndexExpr(IndexExpression idx,
        Expression expr)
    {
        (List<Statement> objH, Expression loweredObj) = LowerExpr(expr: idx.Object);
        (List<Statement> idxH, Expression loweredIdx) = LowerExpr(expr: idx.Index);
        List<Statement> hoisted = Concat(a: objH, b: idxH);
        if (hoisted.Count == 0 && ReferenceEquals(objA: loweredObj, objB: idx.Object) &&
            ReferenceEquals(objA: loweredIdx, objB: idx.Index))
        {
            return ([], expr);
        }

        IndexExpression rewritten = idx with { Object = loweredObj, Index = loweredIdx };
        rewritten.ResolvedType = idx.ResolvedType;
        return (hoisted, rewritten);
    }

    // Recursive descent for creator expressions: lowers each member-variable initializer.
    private (List<Statement> Hoisted, Expression Expr) LowerCreatorExpr(CreatorExpression creator,
        Expression expr)
    {
        var hoisted = new List<Statement>();
        var members = new List<(string Name, Expression Value)>(
            capacity: creator.MemberVariables.Count);
        bool changed = false;
        TypeSymbol? constructed = creator.ConstructedType ?? creator.ResolvedType;
        var earlier = new List<Expression>();
        foreach ((string name, Expression value) in creator.MemberVariables)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: value);
            HoistAfter(hoisted: hoisted, setup: h, earlier: earlier);
            for (int k = 0; k < earlier.Count; k++)
            {
                if (!ReferenceEquals(objA: earlier[index: k], objB: members[index: k].Value))
                {
                    members[index: k] = (members[index: k].Name, earlier[index: k]);
                    changed = true;
                }
            }
            // A bare value for a `T?` member variable (`Slot(spare: item)`) goes in as a present `T?`.
            if (TryWrapMaybe(targetType: FieldTypeOf(constructed: constructed, name: name), value: lowered) is
                { } wrapped)
            {
                lowered = wrapped;
            }

            members.Add(item: (name, lowered));
            earlier.Add(item: lowered);
            if (!ReferenceEquals(objA: lowered, objB: value))
            {
                changed = true;
            }
        }

        if (!changed && hoisted.Count == 0)
        {
            return ([], expr);
        }

        return (hoisted, creator with { MemberVariables = members });
    }

    // Recursive descent for generic member routine call expressions: lowers the receiver and each argument.
    private (List<Statement> Hoisted, Expression Expr) LowerGenericMemberRoutineCall(
        GenericMemberRoutineCallExpression gmc, Expression expr)
    {
        var hoisted = new List<Statement>();
        (List<Statement> objH, Expression loweredObj) = LowerExpr(expr: gmc.Object);
        hoisted.AddRange(collection: objH);

        // The receiver, when it is a new value, and each argument run left to right (see HoistAfter).
        bool receiverRuns = loweredObj is CallExpression or GenericMemberRoutineCallExpression or CreatorExpression;
        var earlier = receiverRuns ? new List<Expression> { loweredObj } : new List<Expression>();
        int first = earlier.Count;
        foreach (Expression arg in gmc.Arguments)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: arg);
            HoistAfter(hoisted: hoisted, setup: h, earlier: earlier);
            earlier.Add(item: lowered);
        }

        if (receiverRuns)
        {
            loweredObj = earlier[index: 0];
        }

        List<Expression> args = earlier.GetRange(index: first, count: earlier.Count - first);
        bool argsChanged = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (!ReferenceEquals(objA: args[index: i], objB: gmc.Arguments[index: i]))
            {
                argsChanged = true;
            }
        }

        if (hoisted.Count == 0 && !argsChanged &&
            ReferenceEquals(objA: loweredObj, objB: gmc.Object))
        {
            return ([], expr);
        }

        return (hoisted, gmc with { Object = loweredObj, Arguments = args });
    }

    // Recursive descent for inserted-text (f-string) expressions: lowers each expression part.
    private (List<Statement> Hoisted, Expression Expr) LowerInsertedText(
        InsertedTextExpression ftext, Expression expr)
    {
        var hoisted = new List<Statement>();
        var parts = new List<InsertedTextPart>(capacity: ftext.Parts.Count);
        bool changed = false;
        // The holes run left to right (see HoistAfter): `earlier` holds each lowered hole, `holeAt` its part.
        var earlier = new List<Expression>();
        var holeAt = new List<int>();
        foreach (InsertedTextPart part in ftext.Parts)
        {
            if (part is ExpressionPart ep)
            {
                (List<Statement> h, Expression lowered) = LowerExpr(expr: ep.Expression);
                if (h.Count > 0)
                {
                    HoistAfter(hoisted: hoisted, setup: h, earlier: earlier);
                    for (int k = 0; k < earlier.Count; k++)
                    {
                        parts[index: holeAt[index: k]] = (ExpressionPart)parts[index: holeAt[index: k]] with
                        {
                            Expression = earlier[index: k]
                        };
                    }

                    changed = true;
                }

                earlier.Add(item: lowered);
                holeAt.Add(item: parts.Count);
                parts.Add(item: ep with { Expression = lowered });
                if (!ReferenceEquals(objA: lowered, objB: ep.Expression))
                {
                    changed = true;
                }
            }
            else
            {
                parts.Add(item: part);
            }
        }

        if (!changed && hoisted.Count == 0)
        {
            return ([], expr);
        }

        return (hoisted, ftext with { Parts = parts });
    }

    // Lowers the body of a lambda expression for UndecidedInteger/Decimal resolution.
    // Only rewrites when lowering the body produced no hoisted statements (expression-position only).
    private (List<Statement> Hoisted, Expression Expr) LowerLambdaExpr(LambdaExpression lambda,
        Expression expr)
    {
        (List<Statement> bodyH, Expression loweredBody) = LowerExpr(expr: lambda.Body);
        if (bodyH.Count == 0 && !ReferenceEquals(objA: loweredBody, objB: lambda.Body))
        {
            return ([], lambda with { Body = loweredBody });
        }

        return ([], expr);
    }

    // Lowers a call expression: recurses into callee + args, auto-wraps variant arm arguments,
    // and rewrites a call-form variant construction into a CreatorExpression.
    private (List<Statement> Hoisted, Expression Expr) LowerCallExpr(CallExpression call,
        Expression expr)
    {
        // A member conversion `x.Type()` is the construction `Type(<first parameter>: x)` its creator
        // describes: rewrite it to that call, so it is emitted (ABI, defaults) like any construction.
        if (call is
            {
                LoweringKind: CallLoweringKind.TypeConstructor, Callee: MemberExpression conversion,
                ResolvedRoutine: { Parameters.Count: > 0 } creator
            })
        {
            ParamInfo source = creator.Parameters.First(predicate: p => p.Name != "me");
            var construction = new CallExpression(
                Callee: new IdentifierExpression(Name: creator.OwnerType?.Name ?? creator.Name,
                    Location: conversion.Location) { ResolvedRoutine = creator },
                Arguments:
                [
                    new NamedArgumentExpression(Name: source.Name, Value: conversion.Object,
                        Location: conversion.Object.Location),
                    ..call.Arguments
                ],
                Location: call.Location)
            {
                ResolvedRoutine = creator,
                ResolvedType = call.ResolvedType,
                LoweringKind = call.LoweringKind,
                ConstructedType = call.ConstructedType,
                IsInFlight = call.IsInFlight
            };
            return LowerCallExpr(call: construction, expr: construction);
        }

        var hoisted = new List<Statement>();
        (List<Statement> calleeH, Expression loweredCallee) = LowerExpr(expr: call.Callee);
        hoisted.AddRange(collection: calleeH);

        // A receiver that is a new value (`make().use(...)`) runs before the arguments: an argument's hoisted setup
        // binds it first. A receiver that is a place stays a place.
        var earlier = new List<Expression>();
        bool receiverRuns = loweredCallee is MemberExpression
        {
            Object: CallExpression or GenericMemberRoutineCallExpression or CreatorExpression
        };
        if (receiverRuns)
        {
            earlier.Add(item: ((MemberExpression)loweredCallee).Object);
        }

        bool argsChanged = false;
        List<Expression> args =
            LowerCallArguments(call: call, hoisted: hoisted, argsChanged: ref argsChanged, earlier: earlier);
        if (receiverRuns && !ReferenceEquals(objA: earlier[index: 0], objB: ((MemberExpression)loweredCallee).Object))
        {
            loweredCallee = (MemberExpression)loweredCallee with { Object = earlier[index: 0] };
        }

        // Variant construction via the call form: `Inner(7_s32)` / `Inner(none)`. SA leaves
        // these as CallExpressions with ConstructedType=<variant> but no create routine, so
        // codegen would emit a bogus `call @Inner`. Rewrite to the variant CreatorExpression
        // that ConstructionLoweringPass turns into a tagged creator (the same shape the assignment auto-wrap uses).
        if (TryRewriteVariantCallConstruction(call: call, args: args) is { } variantCreator)
        {
            return (hoisted, variantCreator);
        }

        if (hoisted.Count == 0 && !argsChanged &&
            ReferenceEquals(objA: loweredCallee, objB: call.Callee))
        {
            return ([], expr);
        }

        return (hoisted, call with { Callee = loweredCallee, Arguments = args });
    }

    // Lowers the argument list of a call, auto-wrapping variant arm values against the resolved
    // parameter types. Named arguments preserve their wrapper; positional arguments map by index.
    private List<Expression> LowerCallArguments(CallExpression call, List<Statement> hoisted,
        ref bool argsChanged, List<Expression> earlier)
    {
        // `earlier` holds what runs before the arguments (the receiver) and then each lowered argument, so a later
        // argument's hoisted setup can bind the ones before it first.
        int first = earlier.Count;
        RoutineInfo? callRoutine = call.ResolvedRoutine;
        int posArgIdx = 0;
        foreach (Expression arg in call.Arguments)
        {
            // Preserve NamedArgumentExpression wrappers -- codegen uses arg names to detect
            // direct field constructors (e.g., Point(x: 1, y: 2) vs Retained(from: steal e)).
            // Only lower the inner value expression, not the wrapper itself.
            if (arg is NamedArgumentExpression namedArg)
            {
                Expression loweredNamed = LowerNamedCallArg(namedArg: namedArg,
                    callRoutine: callRoutine,
                    hoisted: hoisted,
                    constructed: callRoutine == null ? call.ConstructedType : null,
                    earlier: earlier);
                earlier.Add(item: loweredNamed);
            }
            else
            {
                Expression wrapped = LowerPositionalCallArg(arg: arg,
                    callRoutine: callRoutine,
                    posArgIdx: posArgIdx,
                    hoisted: hoisted,
                    earlier: earlier,
                    constructed: callRoutine == null ? call.ConstructedType : null);
                earlier.Add(item: wrapped);
            }

            posArgIdx++;
        }

        List<Expression> args = earlier.GetRange(index: first, count: earlier.Count - first);
        for (int i = 0; i < args.Count; i++)
        {
            if (!ReferenceEquals(objA: args[index: i], objB: call.Arguments[index: i]))
            {
                argsChanged = true;
            }
        }

        return args;
    }

    // Lowers a single named argument, wrapping the value for a variant arm or Optional parameter if needed.
    private NamedArgumentExpression LowerNamedCallArg(NamedArgumentExpression namedArg,
        RoutineInfo? callRoutine, List<Statement> hoisted, TypeSymbol? constructed, List<Expression> earlier)
    {
        (List<Statement> h, Expression loweredValue) = LowerExpr(expr: namedArg.Value);
        HoistAfter(hoisted: hoisted, setup: h, earlier: earlier);
        TypeSymbol? paramType = callRoutine?.Parameters
                                          .FirstOrDefault(predicate: p => p.Name == namedArg.Name)
                                         ?.Type ?? FieldTypeOf(constructed: constructed, name: namedArg.Name);
        Expression wrappedValue = TryWrapStored(targetType: paramType, init: loweredValue) ??
                                  TryWrapVariantArm(targetType: paramType, init: loweredValue) ??
                                  TryWrapMaybe(targetType: paramType, value: loweredValue) ??
                                  loweredValue;
        // The named argument carries its value's type: a wrapped value changes it.
        return ReferenceEquals(objA: wrappedValue, objB: namedArg.Value)
            ? namedArg
            : namedArg with { Value = wrappedValue, ResolvedType = wrappedValue.ResolvedType };
    }

    /// <summary>The type of the member variable <paramref name="name"/> of the type a creator builds, or null.</summary>
    private static TypeSymbol? FieldTypeOf(TypeSymbol? constructed, string name)
    {
        List<MemberVariableInfo>? fields = constructed switch
        {
            EntityTypeSymbol entity => entity.MemberVariables,
            RecordTypeSymbol record => record.MemberVariables,
            _ => null
        };
        return fields?.FirstOrDefault(predicate: f => f.Name == name)?.Type;
    }

    /// <summary>The type of the member variable at <paramref name="index"/> of the type a creator builds, or null.</summary>
    private static TypeSymbol? FieldTypeAt(TypeSymbol? constructed, int index)
    {
        List<MemberVariableInfo>? fields = constructed switch
        {
            EntityTypeSymbol entity => entity.MemberVariables,
            RecordTypeSymbol record => record.MemberVariables,
            _ => null
        };
        return fields != null && index < fields.Count ? fields[index: index].Type : null;
    }

    // Lowers a single positional argument, wrapping the value for a variant arm or Optional parameter if needed.
    private Expression LowerPositionalCallArg(Expression arg, RoutineInfo? callRoutine,
        int posArgIdx, List<Statement> hoisted, List<Expression> earlier, TypeSymbol? constructed)
    {
        (List<Statement> h, Expression lowered) = LowerExpr(expr: arg);
        HoistAfter(hoisted: hoisted, setup: h, earlier: earlier);
        // A member-wise construction written positionally (`Slot(1)`) gives the member variables in order.
        TypeSymbol? paramType = callRoutine != null && posArgIdx < callRoutine.Parameters.Count
            ? callRoutine.Parameters[index: posArgIdx].Type
            : FieldTypeAt(constructed: constructed, index: posArgIdx);
        return TryWrapStored(targetType: paramType, init: lowered) ??
               TryWrapVariantArm(targetType: paramType, init: lowered) ??
               TryWrapMaybe(targetType: paramType, value: lowered) ??
               lowered;
    }

    // Lowers a member expression, folding choice/flags member access to a literal where applicable.
    private (List<Statement> Hoisted, Expression Expr) LowerMemberExpr(MemberExpression mem,
        Expression expr)
    {
        // Fold choice case member access (e.g. Direction.NORTH, someVar.NORTH) -> int literal
        if (mem.Object.ResolvedType is ChoiceTypeSymbol choiceType)
        {
            ChoiceCaseInfo? caseInfo =
                choiceType.Cases.FirstOrDefault(predicate: c => c.Name == mem.MemberName);
            if (caseInfo != null)
            {
                return ([],
                    new LiteralExpression(Value: caseInfo.ComputedValue,
                        LiteralType: TokenType.S32Literal,
                        Location: mem.Location) { ResolvedType = mem.ResolvedType ?? choiceType });
            }
        }

        // Fold flags member access (e.g. Perms.READ) -> bitmask literal
        if (mem.Object.ResolvedType is FlagsTypeSymbol flagsType)
        {
            FlagsMemberInfo? memberInfo =
                flagsType.Members.FirstOrDefault(predicate: m => m.Name == mem.MemberName);
            if (memberInfo != null)
            {
                return ([],
                    new LiteralExpression(Value: 1UL << memberInfo.BitPosition,
                        LiteralType: TokenType.U64Literal,
                        Location: mem.Location) { ResolvedType = mem.ResolvedType ?? flagsType });
            }
        }

        // A field path a check narrowed from a carrier reads as the carrier's payload.
        if (mem.NarrowedFrom is { } declared)
        {
            MemberExpression whole = mem with { NarrowedFrom = null, ResolvedType = declared };
            (List<Statement> wholeH, Expression wholeRead) = LowerMemberExpr(mem: whole, expr: whole);
            TypeSymbol payload = mem.ResolvedType!;
            return (wholeH,
                new CarrierPayloadExpression(Carrier: wholeRead,
                    ConcreteType: TypeInfoToExpr(type: payload, loc: mem.Location),
                    Location: mem.Location) { ResolvedType = payload });
        }

        (List<Statement> h, Expression lowered) = LowerExpr(expr: mem.Object);
        if (h.Count == 0 && ReferenceEquals(objA: lowered, objB: mem.Object))
        {
            return ([], expr);
        }

        return (h, mem with { Object = lowered });
    }

    // Lowers a compound assignment (x += y) to an in-place member call when available, else the
    // fallback `x = x OP y; x`.
    private (List<Statement> Hoisted, Expression Expr) LowerCompoundAssignment(
        CompoundAssignmentExpression compound)
    {
        string? inPlaceName = compound.Operator.GetInPlaceMemberRoutineName();
        (List<Statement> targetH, Expression loweredTarget) = LowerExpr(expr: compound.Target);
        (List<Statement> valueH, Expression loweredValue) = LowerExpr(expr: compound.Value);
        var hoisted = new List<Statement>(capacity: targetH.Count + valueH.Count + 1);
        hoisted.AddRange(collection: targetH);
        hoisted.AddRange(collection: valueH);
        SourceLocation loc = compound.Location;
        // Try in-place memberRoutine first (iadd, isub, etc.)
        if (inPlaceName != null && loweredTarget.ResolvedType != null &&
            ctx.Registry.LookupMemberRoutine(type: loweredTarget.ResolvedType,
                memberRoutineName: inPlaceName) != null)
        {
            var inPlaceCall = new CallExpression(
                Callee: new MemberExpression(Object: loweredTarget,
                    MemberName: inPlaceName,
                    Location: loc),
                Arguments:
                [new NamedArgumentExpression(Name: "you", Value: loweredValue, Location: loc)],
                Location: loc) { ResolvedType = compound.ResolvedType };
            return (hoisted, inPlaceCall);
        }

        // Fallback: hoist x = x OP y; return x
        var binExpr = new BinaryExpression(
            Left: loweredTarget,
            Operator: compound.Operator,
            Right: loweredValue,
            Location: loc) { ResolvedType = compound.ResolvedType };
        hoisted.Add(item: new AssignmentStatement(Target: loweredTarget,
            Value: binExpr,
            Location: loc));
        return (hoisted, loweredTarget);
    }

    // D-AST-6: hoists a conditional expression to a temp variable plus an if/else statement,
    // replacing the expression with a reference to the temp (ANF lifting).
    private (List<Statement> Hoisted, Expression Expr) LowerConditionalExpr(
        ConditionalExpression cond)
    {
        // ResolvedType must be set -- SA annotates user ternaries, and synthesized
        // ConditionalExpression nodes (from DerivedOperatorPass) are explicitly typed.
        // Prefer a concrete (non-generic-definition) candidate: SA types a conditional from
        // its TRUE branch, and in a monomorphized body `if e==0 then me else …` the cond node's
        // own ResolvedType can keep the generic self-type (`Box[T]` rather than `Box[S64]`) (the
        // rewriter concretizes the `me` IDENTIFIER but not the conditional node it feeds). A
        // generic-definition record lowers to `ptr` (GetLlvmType), mistyping the `_cif` slot —
        // so fall through to a branch type that the rewriter DID concretize.
        TypeSymbol? resultType = FirstConcrete(cond.ResolvedType,
            cond.TrueExpression.ResolvedType,
            cond.FalseExpression.ResolvedType);
        if (resultType == null)
        {
            throw new InvalidOperationException(
                message:
                $"ConditionalExpression reached ExpressionLoweringPass without a resolved type " +
                $"at {cond.Location}. Semantic verifier must annotate all " +
                $"ConditionalExpression nodes.");
        }

        (List<Statement> condH, Expression loweredCond) = LowerExpr(expr: cond.Condition);
        (List<Statement> trueH, Expression loweredTrue) = LowerExpr(expr: cond.TrueExpression);
        (List<Statement> falseH, Expression loweredFalse) = LowerExpr(expr: cond.FalseExpression);
        string tempName = NextTempName(prefix: "cif");
        SourceLocation loc = cond.Location;

        var hoisted = new List<Statement>(capacity: condH.Count + 2);
        hoisted.AddRange(collection: condH);
        AddTempVarUninit(hoisted: hoisted,
            name: tempName,
            typeHint: resultType,
            loc: loc);

        Expression tempRef = MakeRef(name: tempName, resolvedType: resultType, loc: loc);

        Statement thenBody = trueH.Count > 0
            ? new BlockStatement(Statements:
                [
                    .. trueH,
                    new AssignmentStatement(Target: tempRef, Value: loweredTrue, Location: loc)
                ],
                Location: loc)
            : new AssignmentStatement(Target: tempRef, Value: loweredTrue, Location: loc);

        Statement elseBody = falseH.Count > 0
            ? new BlockStatement(Statements:
                [
                    .. falseH,
                    new AssignmentStatement(Target: tempRef, Value: loweredFalse, Location: loc)
                ],
                Location: loc)
            : new AssignmentStatement(Target: tempRef, Value: loweredFalse, Location: loc);

        hoisted.Add(item: new IfStatement(Condition: loweredCond,
            ThenStatement: thenBody,
            ElseStatement: elseBody,
            Location: loc));

        return (hoisted, tempRef);
    }

    // Lowers a tuple literal to a `Tuple` record CreatorExpression (item0/item1/... members).
    private (List<Statement> Hoisted, Expression Expr) LowerTupleLiteral(
        TupleLiteralExpression tuple)
    {
        var hoisted = new List<Statement>();
        var elems = new List<Expression>(capacity: tuple.Elements.Count);
        foreach (Expression el in tuple.Elements)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: el);
            HoistAfter(hoisted: hoisted, setup: h, earlier: elems);
            elems.Add(item: lowered);
        }

        if (tuple.ResolvedType is not TupleTypeSymbol tupleType)
        {
            throw new InvalidOperationException(
                message:
                $"TupleLiteralExpression has no resolved TupleTypeSymbol at {tuple.Location}.");
        }

        var memberVars = new List<(string Name, Expression Value)>(capacity: elems.Count);
        for (int i = 0; i < elems.Count; i++)
        {
            memberVars.Add(item: ($"item{i}", elems[index: i]));
        }

        var creator = new CreatorExpression(
            TypeName: tupleType.Name,
            TypeArguments: null,
            MemberVariables: memberVars,
            Location: tuple.Location) { ResolvedType = tupleType };
        return (hoisted, creator);
    }

    // D-AST-10: hoists a when-expression to a temp variable declaration, emits a WhenStatement
    // that assigns into the temp per clause, and replaces the expression with the temp reference.
    private (List<Statement> Hoisted, Expression Expr) LowerWhenExpr(WhenExpression whenExpr,
        Expression expr)
    {
        // Skip hoisting if the result type is unknown (e.g., unanalyzed stdlib bodies).
        if (whenExpr.ResolvedType == null)
        {
            return ([], expr);
        }

        TypeSymbol? resultType = whenExpr.ResolvedType;
        string tempName = NextTempName(prefix: "wres");
        SourceLocation loc = whenExpr.Location;

        var hoisted = new List<Statement>();

        // Lower the subject expression if present.
        Expression? loweredSubject = null;
        if (whenExpr.Expression != null)
        {
            (List<Statement> subjH, Expression ls) = LowerExpr(expr: whenExpr.Expression);
            hoisted.AddRange(collection: subjH);
            loweredSubject = ls;
        }

        // Declare result temp.
        AddTempVarUninit(hoisted: hoisted,
            name: tempName,
            typeHint: resultType,
            loc: loc);
        Expression tempRef = MakeRef(name: tempName, resolvedType: resultType, loc: loc);

        // Build new clauses: body of each clause becomes body + assignment to _wres_N.
        var clauses = new List<WhenClause>(capacity: whenExpr.Clauses.Count);
        foreach (WhenClause c in whenExpr.Clauses)
        {
            // The clause body is an expression -- wrap in ExpressionStatement or
            // AssignmentStatement. If the body is a BlockExpression, extract its last
            // expression as the value; otherwise treat the clause body directly.
            Statement clauseBody;
            if (c.Body is ExpressionStatement { Expression: var clauseExpr })
            {
                (List<Statement> h, Expression loweredClauseExpr) = LowerExpr(expr: clauseExpr);
                Statement assignment = new AssignmentStatement(Target: tempRef,
                    Value: loweredClauseExpr,
                    Location: loc);
                clauseBody = h.Count > 0
                    ? new BlockStatement(Statements: [.. h, assignment], Location: loc)
                    : assignment;
            }
            else if (c.Body is BlockStatement { Statements: [.., ExpressionStatement { IsBecomes: true } becomes] } block)
            {
                // A block arm ends with `becomes value`: its lines run, then the value goes into the result.
                var assignment = new AssignmentStatement(Target: tempRef, Value: becomes.Expression, Location: becomes.Location);
                clauseBody = LowerStatementFull(stmt: block with { Statements = [.. block.Statements.SkipLast(count: 1), assignment] });
            }
            else
            {
                // Body is already a statement; run LowerStatementFull on it.
                clauseBody = LowerStatementFull(stmt: c.Body);
            }

            clauses.Add(item: c with { Body = clauseBody });
        }

        // Subjectless (condition-based) when-expressions have no subject to lower.
        // synthesize a Bool literal true as the subject — the when emitter
        // unconditionally emits the subject expression.
        Expression whenSubject = loweredSubject ??
                                 new LiteralExpression(Value: true,
                                     LiteralType: TokenType.True,
                                     Location: loc)
                                 {
                                     ResolvedType = ctx.Registry.LookupType(name: "Bool")
                                 };

        ProducedWhenStatement = true;
        hoisted.Add(item: new WhenStatement(Expression: whenSubject,
            Clauses: clauses,
            Location: loc));

        return (hoisted, tempRef);
    }

    // Folds bare flag-context / choice-case identifiers to their literal value.
    private (List<Statement> Hoisted, Expression Expr) LowerIdentifierExpr(IdentifierExpression id,
        Expression expr)
    {
        // Fold bare flag-context identifiers (e.g. a bare `READ` in a flags test)
        // -> bitmask literal. SA stamps ResolvedFlagsBit when it resolves a bare
        // identifier against a flag context.
        // `empty` where a flags value goes: the zero bitmask.
        if (id.ResolvedFlagsEmpty && id.ResolvedType is FlagsTypeSymbol)
        {
            return ([],
                new LiteralExpression(Value: 0UL,
                    LiteralType: TokenType.U64Literal,
                    Location: id.Location) { ResolvedType = id.ResolvedType });
        }

        if (id.ResolvedFlagsBit is int bit && id.ResolvedType is FlagsTypeSymbol)
        {
            return ([],
                new LiteralExpression(Value: 1UL << bit,
                    LiteralType: TokenType.U64Literal,
                    Location: id.Location) { ResolvedType = id.ResolvedType });
        }

        // Fold standalone choice case identifiers (e.g. ME_SMALL) -> int literal. Only a name analysis resolved to
        // a case is one: a variable, or a parameter of the routine or type in scope (`Array[T, COUNT]`'s `COUNT`), of
        // the same name keeps its own meaning, so a choice case named like it never takes its place.
        ChoiceCaseInfo? caseInfo = null;
        ChoiceTypeSymbol? caseType = null;
        if (id.ResolvedVariable == null)
        {
            if (id.ResolvedType is ChoiceTypeSymbol resolvedChoice)
            {
                caseInfo = resolvedChoice.Cases.FirstOrDefault(predicate: c => c.Name == id.Name);
                caseType = resolvedChoice;
            }
            else if (id.ResolvedType == null &&
                     ctx.Registry.LookupChoiceCase(caseName: id.Name) is { } unresolvedCase)
            {
                // A builder-made identifier analysis never saw.
                (caseType, caseInfo) = unresolvedCase;
            }
        }

        if (caseInfo != null)
        {
            return ([],
                new LiteralExpression(Value: caseInfo.ComputedValue,
                    LiteralType: TokenType.S32Literal,
                    Location: id.Location)
                {
                    ResolvedType = id.ResolvedType ?? caseType
                });
        }

        return ([], expr);
    }

    // Maps an UndecidedInteger literal's SA-resolved type to its concrete integer LiteralType.
    private static TokenType ResolveUndecidedIntegerLiteral(LiteralExpression undecInt)
    {
        return UndecidedLiteralConformance.ResolveInteger(resolved: undecInt.ResolvedType);
    }

    // Maps an UndecidedDecimal literal's SA-resolved type to its concrete decimal LiteralType.
    private static TokenType ResolveUndecidedDecimalLiteral(LiteralExpression undecDec)
    {
        return UndecidedLiteralConformance.ResolveDecimal(resolved: undecDec.ResolvedType);
    }

    /// <summary>
    /// Rewrites a call-form variant construction (<c>Inner(7_s32)</c> / <c>Inner(none)</c>) into the
    /// variant <see cref="CreatorExpression"/> codegen expects. Returns null when the call is not a
    /// bodyless single-argument variant construction or the argument matches no arm.
    /// </summary>
    private static CreatorExpression? TryRewriteVariantCallConstruction(CallExpression call,
        List<Expression> args)
    {
        // Fire when SA left this construction routine-less OR bound it to the SYNTHESIZED, bodiless variant
        // arm-boxing creator (`SerialValue.create(from: S32)`, registered by RegisterVariantArmConstructors
        // with IsSynthesized and NO body). Both must lower to the arm-shaped CreatorExpression that
        // the tagged creator builds inline — emitting a CALL to the bodiless creator links undefined. A
        // user-written variant creator (IsSynthesized:false) has a real body and keeps the call.
        // SA stamps ConstructedType on a construction it analyzed; a call resolved by the AST rewriter inside
        // a monomorphized body (`T(from: payload)` in `variant_from_serial[Shape]`) carries only the resolved
        // synthesized creator, whose owner is the variant.
        VariantTypeSymbol? callVariant = call.ConstructedType as VariantTypeSymbol ??
                                         (call.ResolvedRoutine is
                                         {
                                             IsCreator: true, IsSynthesized: true,
                                             OwnerType: VariantTypeSymbol creatorOwner
                                         }
                                             ? creatorOwner
                                             : null);
        if (callVariant == null || args.Count != 1 ||
            call.ResolvedRoutine is { IsSynthesized: false })
        {
            return null;
        }

        Expression vArg = args[index: 0] is NamedArgumentExpression vna
            ? vna.Value
            : args[index: 0];
        string? armName = null;
        if (vArg is LiteralExpression { LiteralType: TokenType.NoneValue })
        {
            if (callVariant.Members.Any(predicate: m => m.IsNone))
            {
                armName = NoneTypeName;
            }
        }
        else if (vArg.ResolvedType is { } vArgType)
        {
            VariantMemberInfo? m = FindVariantMember(variant: callVariant, initType: vArgType);
            if (m != null)
            {
                armName = m.IsNone
                    ? NoneTypeName
                    : m.Type!.Name;
            }
        }

        if (armName == null)
        {
            return null;
        }

        return new CreatorExpression(TypeName: callVariant.Name,
            TypeArguments: null,
            MemberVariables: [(armName, vArg)],
            Location: call.Location) { ResolvedType = callVariant, ConstructedType = callVariant };
    }

    // --- Flags-test & range lowerings --------------------------------------------

    /// <summary>
    /// OR-folds the bit positions of <paramref name="flagNames"/> into a mask against
    /// <paramref name="flagsType"/>. Unknown names contribute nothing.
    /// </summary>
    private static ulong FlagMaskFor(FlagsTypeSymbol flagsType, IEnumerable<string>? flagNames)
    {
        ulong mask = 0;
        if (flagNames == null)
        {
            return mask;
        }

        foreach (string flagName in flagNames)
        {
            FlagsMemberInfo? m =
                flagsType.Members.FirstOrDefault(predicate: x => x.Name == flagName);
            if (m != null)
            {
                mask |= 1UL << m.BitPosition;
            }
        }

        return mask;
    }


    /// <summary>
    /// Builds the step expression for a range: the explicit step if present, otherwise a default
    /// of 1 (the static Int record for an Int range, <c>T.from_literal("1")</c> for another record
    /// element type, else a raw S64 literal).
    /// Appends any hoisted statements from lowering an explicit step to <paramref name="hoisted"/>.
    /// </summary>
    private Expression LowerRangeStep(RangeExpression range, TypeSymbol? elemType,
        SourceLocation loc, ref List<Statement> hoisted)
    {
        // A negative literal step: the range counts down by its magnitude (`descending` says which way).
        if (range is { DownwardStep.Value: string magnitude, Step: not null })
        {
            // The written literal as the literal pass left it (its kind settled), with the sign dropped.
            (List<Statement> stepH, Expression loweredStep) = LowerExpr(expr: range.Step);
            hoisted = Concat(a: hoisted, b: stepH);
            return StepLiteral(text: magnitude, elemType: elemType, literal: loweredStep as LiteralExpression,
                loc: loc);
        }

        if (range.Step != null)
        {
            (List<Statement> stepH, Expression loweredStep) = LowerExpr(expr: range.Step);
            hoisted = Concat(a: hoisted, b: stepH);
            return loweredStep;
        }

        return StepLiteral(text: "1", elemType: elemType, literal: null, loc: loc);
    }

    /// <summary>
    /// A step of <paramref name="text"/> (a non-negative number) of the range's element type.
    /// </summary>
    private Expression StepLiteral(string text, TypeSymbol? elemType, LiteralExpression? literal,
        SourceLocation loc)
    {
        // LiteralLoweringPass has ALREADY run, so a raw literal stamped
        // with a record element type (Mielia's arbitrary-precision `Int`/`Decimal`)
        // would reach codegen as an invalid `%Record.Int 1` constant. An Int step is the
        // static Int record LiteralLoweringPass builds for the start/end literals. Another
        // element type with a `from_literal` constructor builds `T.from_literal(text: "1")`.
        // Scalar element types (RV's S64) have no `from_literal` and keep the raw literal.
        if (elemType is { Name: "Int" } && long.TryParse(s: text.Replace(oldValue: "_", newValue: ""),
                result: out long integerStep))
        {
            return LiteralLoweringPass.IntegerCreator(registry: ctx.Registry, value: integerStep, loc: loc);
        }

        RoutineInfo? stepFromLiteral = elemType != null
            ? ctx.Registry.LookupMemberRoutine(type: elemType, memberRoutineName: "from_literal")
            : null;
        if (elemType != null && stepFromLiteral != null)
        {
            var stepText =
                new LiteralExpression(Value: text,
                    LiteralType: TokenType.TextLiteral,
                    Location: loc) { ResolvedType = ctx.Registry.LookupType(name: "Text") };
            return new CallExpression(
                Callee: new MemberExpression(
                    Object: new IdentifierExpression(Name: elemType.Name, Location: loc)
                    {
                        ResolvedType = elemType
                    },
                    MemberName: "from_literal",
                    Location: loc),
                Arguments:
                [new NamedArgumentExpression(Name: "text", Value: stepText, Location: loc)],
                Location: loc)
            {
                ResolvedRoutine = stepFromLiteral, ResolvedType = stepFromLiteral.ReturnType
            };
        }

        if (literal != null)
        {
            return literal with { Value = text, ResolvedType = elemType ?? literal.ResolvedType };
        }

        // The step takes the token of the element type, so a `Decimal` or float step of 1 is that number, not the raw
        // bits of an S64 1.
        return new LiteralExpression(Value: text,
            LiteralType: UndecidedLiteralConformance.HasNumberToken(type: elemType)
                ? UndecidedLiteralConformance.ResolveInteger(resolved: elemType)
                : TokenType.S64Literal,
            Location: loc)
        {
            ResolvedType = elemType
        };
    }

    /// <summary>
    /// Lowers a range expression (<c>a..b</c> / <c>a..=b step s</c>) to a
    /// <c>Range[T](start, end, step, inclusive)</c> creator.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerRange(RangeExpression range)
    {
        (List<Statement> startH, Expression loweredStart) = LowerExpr(expr: range.Start);
        (List<Statement> endH, Expression loweredEnd) = LowerExpr(expr: range.End);
        List<Statement> hoisted = Concat(a: startH, b: endH);
        SourceLocation loc = range.Location;
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        TypeSymbol? elemType = loweredStart.ResolvedType ?? loweredEnd.ResolvedType;

        Expression stepExpr = LowerRangeStep(range: range,
            elemType: elemType,
            loc: loc,
            hoisted: ref hoisted);

        var inclusiveLit = new LiteralExpression(Value: !range.IsExclusive,
            LiteralType: !range.IsExclusive
                ? TokenType.True
                : TokenType.False,
            Location: loc) { ResolvedType = boolType };

        // Build TypeArguments from resolved element type so EmitConstructorCall
        // uses the concrete Range[T] definition instead of the generic definition.
        // Prefer the type arg from the resolved Range[T] type, then fall back to
        // the inferred element type from the start/end sub-expressions.
        TypeSymbol? resolvedElem = range.ResolvedType?.TypeArguments is { Count: > 0 }
            ? range.ResolvedType.TypeArguments[index: 0]
            : elemType;

        if (resolvedElem == null)
        {
            throw new InvalidOperationException(
                message: $"RangeExpression at {range.Location} has no resolvable element type. " +
                         "Semantic verifier must annotate the start/end expressions before " +
                         "ExpressionLoweringPass runs.");
        }

        List<TypeExpression> typeArgs = [TypeInfoToExpr(type: resolvedElem, loc: loc)];

        return (hoisted, new CreatorExpression(TypeName: "Range",
            TypeArguments: typeArgs,
            MemberVariables:
            [
                ("start", loweredStart),
                ("end", loweredEnd),
                ("step", stepExpr),
                ("inclusive", inclusiveLit),
                ("descending", new LiteralExpression(Value: range.DownwardStep != null,
                    LiteralType: range.DownwardStep != null
                        ? TokenType.True
                        : TokenType.False,
                    Location: loc) { ResolvedType = boolType })
            ],
            Location: loc) { ResolvedType = range.ResolvedType });
    }

    // --- Collection literal lowerings --------------------------------------------

    /// <summary>
    /// Lowers a list literal to: var _lit_N = Collection(); _lit_N.add_last(e)...
    /// Array[T,N] and BitArray[N] are inline IR -- kept as ListLiteralExpression for codegen.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerListLiteral(ListLiteralExpression list)
    {
        TypeSymbol? resolvedType = list.ResolvedType;
        // Unwrap the RC wrappers (Retained[T], Tracked[T]) so that Retained[List[S64]] uses "List" as baseName.
        TypeSymbol? listType = UnwrapOwnershipWrapper(type: resolvedType) ?? resolvedType;
        SourceLocation loc = list.Location;

        string baseName = GetCollectionBaseName(type: listType) ?? "List";

        // Array/Slots/BitArray are pure inline IR (insertvalue) -- pass through with element recursion only.
        if (baseName is "Items" or "Slots" or "Bits")
        {
            return LowerInlineArrayLiteral(list: list);
        }

        // A ListLiteral-conforming type lowers to `Type.from_literal(a, b, c)` (SA resolved the
        // monomorphized builder). The literal elements are packed into an inline `Array[T, K]`.
        if (list.ResolvedLiteralBuilder is { Parameters.Count: >= 1 } listBuilder)
        {
            (List<Statement> h, List<Expression> elems) = LowerElements(elements: list.Elements,
                elementType: LiteralElementType(builder: listBuilder));
            return (h,
                MakeFromLiteralCall(builder: listBuilder,
                    arrayElements: elems,
                    literalResultType: resolvedType ?? listType,
                    loc: loc));
        }

        if (listType == null)
        {
            return ([], list);
        }

        string tempName = NextTempName(prefix: "lit");
        var hoisted2 = new List<Statement>();

        AddTempVar(hoisted: hoisted2,
            name: tempName,
            typeHint: listType,
            initializer: MakeZeroArgCreator(collectionType: listType,
                baseName: baseName,
                loc: loc),
            loc: loc);
        Expression colRef = MakeRef(name: tempName, resolvedType: listType, loc: loc);

        // List, RotatableList, BitList append at the end; everything else uses add().
        string addMemberRoutine = baseName is "List" or "RotatableList" or "BitList"
            ? Declaration.RuntimeContract.Collection.AddLast
            : Declaration.RuntimeContract.Collection.Add;

        foreach (Expression elem in list.Elements)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: elem);
            hoisted2.AddRange(collection: h);
            hoisted2.Add(item: MakeCollectionAddCall(receiver: colRef,
                receiverType: listType,
                memberRoutineName: addMemberRoutine,
                args: [lowered],
                loc: loc));
        }

        // If the original expression was wrapped in Retained/Tracked, restore that
        // wrapper type on the returned reference so downstream code sees the correct type.
        Expression result =
            resolvedType != null && !ReferenceEquals(objA: resolvedType, objB: listType)
                ? new IdentifierExpression(Name: tempName, Location: loc)
                {
                    ResolvedType = resolvedType
                }
                : colRef;
        return (hoisted2, result);
    }

    /// <summary>
    /// Lowers an inline Array/BitArray literal: recurse into elements only (pure insertvalue IR),
    /// keeping the node as a ListLiteralExpression for codegen.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerInlineArrayLiteral(
        ListLiteralExpression list)
    {
        var hoisted = new List<Statement>();
        var elems = new List<Expression>(capacity: list.Elements.Count);
        bool changed = false;
        foreach (Expression el in list.Elements)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: el);
            if (h.Count > 0)
            {
                changed = true;
            }

            HoistAfter(hoisted: hoisted, setup: h, earlier: elems);
            elems.Add(item: lowered);
            if (!ReferenceEquals(objA: lowered, objB: el))
            {
                changed = true;
            }
        }

        if (!changed && hoisted.Count == 0)
        {
            return ([], list);
        }

        return (hoisted, list with { Elements = elems });
    }

    /// <summary>
    /// Lowers a set literal to: var _lit_N = Set(); _lit_N.add(e)...
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerSetLiteral(SetLiteralExpression set)
    {
        TypeSymbol? resolvedType = set.ResolvedType;
        SourceLocation loc = set.Location;
        if (resolvedType == null)
        {
            return ([], set);
        }

        // Unwrap Retained/Tracked so the temp var holds the inner collection (Set/SortedSet/
        // SecureSet/...) instead of the wrapper. Without this, MakeCollectionAddCall resolves
        // `.add` against Retained[…] (which has no add) and codegen throws "no resolved member routine".
        TypeSymbol setType = UnwrapOwnershipWrapper(type: resolvedType) ?? resolvedType;
        string baseName = GetCollectionBaseName(type: setType) ?? "Set";

        // A SetLiteral-conforming type lowers to `Type.from_literal(a, b, c)`.
        if (set.ResolvedLiteralBuilder is { Parameters.Count: >= 1 } setBuilder)
        {
            (List<Statement> h, List<Expression> elems) = LowerElements(elements: set.Elements,
                elementType: LiteralElementType(builder: setBuilder));
            return (h,
                MakeFromLiteralCall(builder: setBuilder,
                    arrayElements: elems,
                    literalResultType: resolvedType,
                    loc: loc));
        }

        string tempName = NextTempName(prefix: "lit");
        var hoisted = new List<Statement>();

        AddTempVar(hoisted: hoisted,
            name: tempName,
            typeHint: setType,
            initializer: MakeZeroArgCreator(collectionType: setType, baseName: baseName, loc: loc),
            loc: loc);
        Expression colRef = MakeRef(name: tempName, resolvedType: setType, loc: loc);

        foreach (Expression elem in set.Elements)
        {
            (List<Statement> h, Expression lowered) = LowerExpr(expr: elem);
            hoisted.AddRange(collection: h);
            hoisted.Add(item: MakeCollectionAddCall(receiver: colRef,
                receiverType: setType,
                memberRoutineName: Declaration.RuntimeContract.Collection.Add,
                args: [lowered],
                loc: loc));
        }

        Expression result = !ReferenceEquals(objA: resolvedType, objB: setType)
            ? new IdentifierExpression(Name: tempName, Location: loc)
            {
                ResolvedType = resolvedType
            }
            : colRef;
        return (hoisted, result);
    }

    /// <summary>
    /// Lowers a dict literal to: var _lit_N = Dict(); _lit_N.add(k, v)...
    /// PriorityQueue {priority: element} -> add(element, priority) (arguments reversed).
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerDictLiteral(DictLiteralExpression dict)
    {
        TypeSymbol? resolvedType = dict.ResolvedType;
        SourceLocation loc = dict.Location;
        if (resolvedType == null)
        {
            return ([], dict);
        }

        // Unwrap Retained/Tracked — see LowerSetLiteral for the rationale.
        TypeSymbol dictType = UnwrapOwnershipWrapper(type: resolvedType) ?? resolvedType;
        string baseName = GetCollectionBaseName(type: dictType) ?? "Dict";

        // A DictLiteral-conforming type lowers to `Type.from_literal(DictEntry(k, v), …)`.
        if (dict.ResolvedLiteralBuilder is { Parameters.Count: >= 1 } dictBuilder &&
            dictBuilder.Parameters[index: 0].Type.TypeArguments is [{ } entryElementType, ..])
        {
            var hoistedB = new List<Statement>();
            var entries = new List<Expression>(capacity: dict.Pairs.Count);
            foreach ((Expression key, Expression value) in dict.Pairs)
            {
                (List<Statement> kh, Expression lk) = LowerExpr(expr: key);
                (List<Statement> vh, Expression lv) = LowerExpr(expr: value);
                hoistedB.AddRange(collection: kh);
                hoistedB.AddRange(collection: vh);
                entries.Add(item: MakeDictEntry(entryType: entryElementType,
                    key: WrapForSlot(slotType: entryElementType.TypeArguments?.ElementAtOrDefault(index: 0), value: lk),
                    value: WrapForSlot(slotType: entryElementType.TypeArguments?.ElementAtOrDefault(index: 1), value: lv),
                    loc: loc));
            }

            return (hoistedB,
                MakeFromLiteralCall(builder: dictBuilder,
                    arrayElements: entries,
                    literalResultType: resolvedType,
                    loc: loc));
        }

        string tempName = NextTempName(prefix: "lit");
        var hoisted = new List<Statement>();

        AddTempVar(hoisted: hoisted,
            name: tempName,
            typeHint: dictType,
            initializer: MakeZeroArgCreator(collectionType: dictType,
                baseName: baseName,
                loc: loc),
            loc: loc);
        Expression colRef = MakeRef(name: tempName, resolvedType: dictType, loc: loc);

        bool isPriorityQueue = baseName == "PriorityQueue";

        foreach ((Expression key, Expression value) in dict.Pairs)
        {
            (List<Statement> keyH, Expression loweredKey) = LowerExpr(expr: key);
            (List<Statement> valH, Expression loweredVal) = LowerExpr(expr: value);
            hoisted.AddRange(collection: keyH);
            var keyFirst = new List<Expression> { loweredKey };
            HoistAfter(hoisted: hoisted, setup: valH, earlier: keyFirst);
            loweredKey = keyFirst[index: 0];

            // PriorityQueue literal: {priority: element} -> add(element, priority)
            List<Expression> args = isPriorityQueue
                ? [loweredVal, loweredKey]
                : [loweredKey, loweredVal];
            hoisted.Add(item: MakeCollectionAddCall(receiver: colRef,
                receiverType: dictType,
                memberRoutineName: Declaration.RuntimeContract.Collection.Add,
                args: args,
                loc: loc));
        }

        Expression result = !ReferenceEquals(objA: resolvedType, objB: dictType)
            ? new IdentifierExpression(Name: tempName, Location: loc)
            {
                ResolvedType = resolvedType
            }
            : colRef;
        return (hoisted, result);
    }

    /// <summary>
    /// Lowers a standalone dict-entry literal <c>key:value</c> to the tuple literal <c>(key, value)</c>.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerDictEntryLiteral(
        DictEntryLiteralExpression dictEntry)
    {
        (List<Statement> keyH, Expression loweredKey) = LowerExpr(expr: dictEntry.Key);
        (List<Statement> valH, Expression loweredVal) = LowerExpr(expr: dictEntry.Value);
        List<Statement> hoisted = Concat(a: keyH, b: valH);

        TypeSymbol? entryType = dictEntry.ResolvedType;
        if (entryType == null)
        {
            if (ReferenceEquals(objA: loweredKey, objB: dictEntry.Key) &&
                ReferenceEquals(objA: loweredVal, objB: dictEntry.Value) && hoisted.Count == 0)
            {
                return ([], dictEntry);
            }

            return (hoisted, dictEntry with { Key = loweredKey, Value = loweredVal });
        }

        return (hoisted,
            new CreatorExpression(TypeName: entryType.Name,
                TypeArguments: null,
                MemberVariables: [("item0", loweredKey), ("item1", loweredVal)],
                Location: dictEntry.Location) { ResolvedType = entryType });
    }

    // --- Carrier wrap lowering ----------------------------------------------------

    /// <summary>
    /// A value of a concrete type going into a place that stores a value of a protocol (<c>Dispatched[P]</c>, or a
    /// <c>Dispatched[P]?</c>): the value is kept with its type hash by the library routine for its kind, a Revare
    /// entity by its own bits, a record (and a Mielia entity's handle) in memory of its own. The type is noted as
    /// one the protocol's dispatch routines switch over. Returns null when the target stores no protocol value or
    /// the value is one already.
    /// </summary>
    private Expression? TryWrapStored(TypeSymbol? targetType, Expression init)
    {
        TypeSymbol? dispatched = targetType;
        bool optional = false;
        if (targetType != null && CarrierBaseName(type: targetType) == MaybeTypeName &&
            targetType.TypeArguments is [{ } held] && TypeRegistry.DispatchedProtocol(type: held) != null)
        {
            dispatched = held;
            optional = true;
        }

        // A stored value of another protocol, kept as a value of this one (a stored `Enemy` as an `Unknown`): the same
        // type hash, and every type the other's places hold can be here too.
        if (TypeRegistry.DispatchedProtocol(type: dispatched) is { } wanted &&
            init.ResolvedType is { } storedType && TypeRegistry.DispatchedProtocol(type: storedType) is { } heldProtocol &&
            storedType.FullName != dispatched!.FullName &&
            (TypeRegistry.IsUnknownProtocol(protocol: wanted) ||
             ctx.Registry.ProtocolIncludes(protocol: heldProtocol, target: wanted)) &&
            ctx.Registry.LookupDispatchHelper(name: RuntimeContract.Dispatch.Rewrap) is { } rewrapDef)
        {
            RoutineInfo rewrap = ctx.Registry.GetOrCreateRoutineResolution(genericDef: rewrapDef,
                typeArguments: [wanted, heldProtocol]);
            Expression rewrapped = new CallExpression(
                Callee: new IdentifierExpression(Name: RuntimeContract.Dispatch.Rewrap, Location: init.Location)
                {
                    ResolvedType = rewrap.ReturnType
                },
                Arguments:
                [
                    new NamedArgumentExpression(Name: "value", Value: init, Location: init.Location)
                    {
                        ResolvedType = storedType
                    }
                ],
                Location: init.Location)
            {
                ResolvedRoutine = rewrap,
                ResolvedType = dispatched,
                LoweringKind = CallLoweringKind.DirectRoutine
            };
            ctx.Registry.NoteDispatchArmSource(dispatched: dispatched, source: storedType);
            return optional
                ? TryWrapMaybe(targetType: targetType, value: rewrapped) ?? rewrapped
                : rewrapped;
        }

        if (TypeRegistry.DispatchedProtocol(type: dispatched) is not { } protocol ||
            init is LiteralExpression { LiteralType: TokenType.NoneValue } ||
            init.ResolvedType is not { } concrete || TypeRegistry.DispatchedProtocol(type: concrete) != null ||
            concrete is GenericParameterTypeSymbol or ErrorTypeSymbol ||
            // A type still holding a type parameter (`Roamed[E]` in a routine written for any `E`) is known only in each
            // copy of the routine, which keeps the value there.
            TypeContainsGenericParameter(type: concrete) ||
            // An optional value fills a `P?` place itself. Only a place of any type keeps one as a value.
            CarrierBaseName(type: concrete) == MaybeTypeName && (optional || !TypeRegistry.IsUnknownProtocol(protocol: protocol)))
        {
            return null;
        }

        // A Revare entity is kept where it is. A record, and a Mielia entity's handle, is kept in memory of its own.
        bool byBits = concrete is EntityTypeSymbol;
        string helper = byBits
            ? RuntimeContract.Dispatch.KeepInline
            : RuntimeContract.Dispatch.KeepRecord;
        if (ctx.Registry.LookupDispatchHelper(name: helper) is not { } helperDef ||
            ctx.Registry.LookupType(name: "U64") is not { } u64)
        {
            return null;
        }

        RoutineInfo keep = ctx.Registry.GetOrCreateRoutineResolution(genericDef: helperDef,
            typeArguments: [protocol, concrete]);
        var hash = new LiteralExpression(Value: TypeRegistry.DispatchTypeHash(type: concrete).ToString(),
            LiteralType: TokenType.U64Literal,
            Location: init.Location) { ResolvedType = u64 };
        Expression wrapped = new CallExpression(
            Callee: new IdentifierExpression(Name: helper, Location: init.Location) { ResolvedType = keep.ReturnType },
            Arguments:
            [
                new NamedArgumentExpression(Name: "value", Value: init, Location: init.Location)
                {
                    ResolvedType = concrete
                },
                new NamedArgumentExpression(Name: "type_hash", Value: hash, Location: init.Location)
                {
                    ResolvedType = u64
                }
            ],
            Location: init.Location)
        {
            ResolvedRoutine = keep,
            ResolvedType = dispatched,
            LoweringKind = CallLoweringKind.DirectRoutine
        };
        ctx.Registry.NoteDispatchArm(dispatched: dispatched!, concrete: concrete);
        return optional
            ? TryWrapMaybe(targetType: targetType, value: wrapped) ?? wrapped
            : wrapped;
    }

    /// <summary>
    /// Implicit carrier-wrap rewrite for variable declarations:
    /// <c>var m: Optional[T] = expr</c> where <c>expr : T</c> is rewritten to
    /// <c>var m: Optional[T] = Optional[T](present: true, value: expr)</c>.
    /// Returns null when no wrap applies (init already matches the carrier, type
    /// annotation is absent, or carrier isn't Optional). Mirrors the SA assignability
    /// rule that permits <c>T -&gt; Optional[T]</c> in initializers.
    /// </summary>
    private static Expression? TryWrapCarrier(TypeExpression? varType, Expression init)
    {
        if (varType is null)
        {
            return null;
        }

        TypeSymbol? targetType = varType.ResolvedType;
        TypeSymbol? initType = init.ResolvedType;
        if (initType is null)
        {
            return null;
        }

        // Variant auto-wrap: `var x: Number = 42_s64` where Number has an S64 arm
        // becomes a CreatorExpression that ConstructionLoweringPass turns into a tagged creator.
        if (TryWrapVariantArm(targetType: targetType, init: init) is { } wrapped)
        {
            return wrapped;
        }

        if (targetType is VariantTypeSymbol)
        {
            return null; // variant target, but not a wrappable arm
        }

        string carrierName = LastNameSegment(name: varType.Name);
        // Only Optional handled at this stage. Check payloads need TypeLayoutPass
        // to stamp byte sizes before their construction can be synthesized.
        if (carrierName != MaybeTypeName ||
            targetType != null && CarrierBaseName(type: targetType) != MaybeTypeName)
        {
            return null;
        }

        if (varType.GenericArguments is not { Count: 1 } typeArgs)
        {
            return null;
        }

        // Skip if init already produces the carrier itself (e.g. explicit Optional[T](...)).
        string initBase = CarrierBaseName(type: initType);
        if (initBase == MaybeTypeName)
        {
            return null;
        }

        // Build `Optional[T](present: true, value: init)`. The carrier is a stdlib record
        // with named fields {present: Bool, value: T} — field-init lowering in codegen
        // handles construction via the existing record-creator path.
        var trueLit = new LiteralExpression(Value: true,
            LiteralType: TokenType.True,
            Location: init.Location);
        var maybeCreator = new CreatorExpression(TypeName: MaybeTypeName,
            TypeArguments: typeArgs,
            MemberVariables:
            [
                (Declaration.RuntimeContract.Carrier.PresentField, trueLit),
                (Declaration.RuntimeContract.Carrier.ValueField, init)
            ],
            Location: init.Location) { ResolvedType = targetType, ConstructedType = targetType };
        return maybeCreator;
    }

    /// <summary>
    /// Member-store Optional auto-wrap: when the assignment target is a <c>MemberExpression</c> whose
    /// resolved field type is <c>Optional[T]</c> and the value is a bare <c>T</c> (not already an Optional,
    /// not the <c>none</c> literal), box it into <c>Optional[T](present: true, value: value)</c>. Returns
    /// null otherwise. Mirrors <see cref="TryWrapCarrier"/> but keys off the target member's resolved
    /// TypeSymbol rather than a declared TypeExpression — replaces the hand-built { i1, T } insertvalue
    /// that codegen used to emit at the member store (D3).
    /// </summary>
    private CreatorExpression? TryWrapMemberMaybe(Expression target, Expression value)
    {
        return target is MemberExpression member
            ? TryWrapMaybe(targetType: member.ResolvedType, value: value)
            : null;
    }

    /// <summary>
    /// Optional auto-wrap into a slot of type <paramref name="targetType"/> (a member store, a call argument):
    /// when the slot is <c>Optional[T]</c> and the value is a bare <c>T</c> (not already an Optional, not the
    /// <c>none</c> literal), box it into <c>Optional[T](present: true, value: value)</c>. Returns null otherwise.
    /// </summary>
    private CreatorExpression? TryWrapMaybe(TypeSymbol? targetType, Expression value)
    {
        TypeSymbol? fieldType = targetType;
        if (fieldType is null || CarrierBaseName(type: fieldType) != MaybeTypeName)
        {
            return null;
        }

        if (fieldType.TypeArguments is not { Count: 1 })
        {
            return null;
        }

        // The `none` literal is Optional's zero value — leave it as-is (codegen stores zeroinitializer).
        if (value is LiteralExpression { LiteralType: TokenType.NoneValue })
        {
            return null;
        }

        // Already an Optional carrier — no wrap.
        TypeSymbol? valueType = value.ResolvedType;
        if (valueType != null && CarrierBaseName(type: valueType) == MaybeTypeName)
        {
            return null;
        }

        List<TypeExpression> typeArgs =
            [TypeInfoToExpr(type: fieldType.TypeArguments[index: 0], loc: value.Location)];
        var trueLit =
            new LiteralExpression(Value: true,
                LiteralType: TokenType.True,
                Location: value.Location) { ResolvedType = ctx.Registry.LookupType(name: "Bool") };
        return new CreatorExpression(TypeName: MaybeTypeName,
            TypeArguments: typeArgs,
            MemberVariables:
            [
                (Declaration.RuntimeContract.Carrier.PresentField, trueLit),
                (Declaration.RuntimeContract.Carrier.ValueField, value)
            ],
            Location: value.Location) { ResolvedType = fieldType, ConstructedType = fieldType };
    }

    /// <summary>
    /// Wraps a value of a variant ARM into a variant construction when the target type is that
    /// variant (an <c>S32</c> value into a <c>Shape</c> param/slot, <c>none</c> into a variant that
    /// has a None arm). Returns null when the target isn't a variant, the value already IS the
    /// variant (passthrough — including a different variant that is itself an arm must still wrap),
    /// or it matches no arm. Guarded by the declaration auto-wrap and the call-argument auto-wrap.
    /// </summary>
    internal static Expression? TryWrapVariantArm(TypeSymbol? targetType, Expression init)
    {
        if (targetType is not VariantTypeSymbol variant)
        {
            return null;
        }

        // A smaller variant whose every type is one of the target's: held as the target as it is.
        if (init.ResolvedType is VariantTypeSymbol smaller && smaller.FullName != variant.FullName &&
            Verification.SemanticVerifier.VariantWidensTo(source: smaller, target: variant))
        {
            return new VariantWidenExpression(Value: init, Location: init.Location) { ResolvedType = variant };
        }

        // `= none` / `f(none)` → the variant's None arm if it has one.
        if (init is LiteralExpression { LiteralType: TokenType.NoneValue })
        {
            return variant.Members.Any(predicate: m => m.IsNone)
                ? MakeVariantArmCreator(variant: variant, armName: NoneTypeName, init: init)
                : null;
        }

        TypeSymbol? initType = init.ResolvedType;
        if (initType is null || initType.FullName == variant.FullName)
        {
            return null;
        }

        VariantMemberInfo? member = FindVariantMember(variant: variant, initType: initType);
        if (member is null)
        {
            return null;
        }

        string armName = member.IsNone
            ? NoneTypeName
            : member.Type!.Name;
        return MakeVariantArmCreator(variant: variant, armName: armName, init: init);
    }

    private static CreatorExpression MakeVariantArmCreator(VariantTypeSymbol variant, string armName,
        Expression init)
    {
        return new CreatorExpression(TypeName: variant.Name,
            TypeArguments: null,
            MemberVariables: [(armName, init)],
            Location: init.Location) { ResolvedType = variant, ConstructedType = variant };
    }

    private static VariantMemberInfo? FindVariantMember(VariantTypeSymbol variant, TypeSymbol initType)
    {
        foreach (VariantMemberInfo m in variant.Members)
        {
            if (m.IsNone)
            {
                continue;
            }

            if (m.Type is null)
            {
                continue;
            }

            if (m.Type.Name == initType.Name || m.Type.FullName == initType.FullName)
            {
                return m;
            }
        }

        return null;
    }

    private static string LastNameSegment(string name)
    {
        int dot = name.LastIndexOf(value: '.');
        return dot >= 0
            ? name[(dot + 1)..]
            : name;
    }

    private static string CarrierBaseName(TypeSymbol type)
    {
        string raw = type switch
        {
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition.Name,
            EntityTypeSymbol { GenericDefinition: not null } e => e.GenericDefinition.Name,
            _ => type.Name
        };
        return LastNameSegment(name: raw);
    }

    // --- Collection lowering helpers ----------------------------------------------

    private static TypeSymbol? UnwrapOwnershipWrapper(TypeSymbol? type)
    {
        // Retained[T] / Tracked[T] are declared as `record` in stdlib, so they surface as RecordTypeSymbol. Check by
        // base name + single TypeArgument and return the inner collection so downstream lowering sees the actual
        // base (BitList, SortedSet, …) instead of the wrapper.
        if (type is RecordTypeSymbol { TypeArguments: { Count: 1 } recArgs } rec &&
            (rec.GenericDefinition?.Name is Declaration.RuntimeContract.Retained or Declaration.RuntimeContract.Tracked ||
             GetCollectionBaseName(type: rec) is Declaration.RuntimeContract.Retained or Declaration.RuntimeContract.Tracked))
        {
            return recArgs[index: 0];
        }

        return null;
    }

    private static string GetCollectionBaseName(TypeSymbol? type)
    {
        if (type == null)
        {
            return "Collection";
        }

        return type switch
        {
            EntityTypeSymbol { GenericDefinition: not null } e => e.GenericDefinition.Name,
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition.Name,
            _ => type.BareName
        };
    }

    private static CreatorExpression MakeZeroArgCreator(TypeSymbol collectionType, string baseName,
        SourceLocation loc)
    {
        List<TypeExpression>? typeArgs = collectionType.TypeArguments?.Count > 0
            ? collectionType.TypeArguments
                            .Select(selector: t => TypeInfoToExpr(type: t, loc: loc))
                            .ToList()
            : null;

        return new CreatorExpression(TypeName: baseName,
            TypeArguments: typeArgs,
            MemberVariables: [],
            Location: loc) { ResolvedType = collectionType, ConstructedType = collectionType };
    }

    private DropStatement MakeCollectionAddCall(Expression receiver, TypeSymbol receiverType,
        string memberRoutineName, List<Expression> args, SourceLocation loc)
    {
        RoutineInfo? memberRoutine = ctx.Registry.LookupMemberRoutine(type: receiverType,
            memberRoutineName: memberRoutineName);

        var callee = new MemberExpression(Object: receiver,
            MemberName: memberRoutineName,
            Location: loc);
        var call = new CallExpression(Callee: callee, Arguments: args, Location: loc)
        {
            ResolvedType = memberRoutine?.ReturnType,
            ResolvedRoutine = memberRoutine,
            LoweringKind = memberRoutine != null
                ? CallLoweringKind.DirectMemberRoutine
                : CallLoweringKind.Unknown
        };
        return new DropStatement(Expression: call, Location: loc);
    }

    /// <summary>The element type a <c>from_literal(elements: Array[E, K])</c> builder takes.</summary>
    private static TypeSymbol? LiteralElementType(RoutineInfo builder)
    {
        return builder.Parameters[index: 0].Type.TypeArguments is [{ } element, ..] ? element : null;
    }

    /// <summary>A value going into a slot of <paramref name="slotType"/>, held the way the slot holds it: as the
    /// stored protocol value, the variant or the optional it is an arm or the value of.</summary>
    private Expression WrapForSlot(TypeSymbol? slotType, Expression value)
    {
        return TryWrapStored(targetType: slotType, init: value) ??
               TryWrapVariantArm(targetType: slotType, init: value) ??
               TryWrapMaybe(targetType: slotType, value: value) ?? value;
    }

    /// <summary>Lowers a list of element expressions, collecting their hoisted statements.</summary>
    private (List<Statement> Hoisted, List<Expression> Lowered) LowerElements(
        List<Expression> elements, TypeSymbol? elementType = null)
    {
        var hoisted = new List<Statement>();
        var lowered = new List<Expression>(capacity: elements.Count);
        foreach (Expression el in elements)
        {
            (List<Statement> h, Expression low) = LowerExpr(expr: el);
            HoistAfter(hoisted: hoisted, setup: h, earlier: lowered);
            // An element of a variant collection (`List[Int | Text]`) is held as the variant, and one of an optional
            // collection (`List[S64?]`) as the optional.
            lowered.Add(item: WrapForSlot(slotType: elementType, value: low));
        }

        return (hoisted, lowered);
    }

    /// <summary>
    /// Builds the `Type.from_literal(a, b, c)` call a collection literal lowers to: packs the (already
    /// lowered) elements into an inline `Array[E, K]` literal and calls the monomorphized `from_literal[K]`
    /// static builder. `from_literal` is a `common` routine (no `me`), so its single parameter is the Array.
    /// </summary>
    private static CallExpression MakeFromLiteralCall(RoutineInfo builder,
        List<Expression> arrayElements, TypeSymbol? literalResultType, SourceLocation loc)
    {
        TypeSymbol arrayType = builder.Parameters[index: 0].Type; // Array[E, K]
        var arrayLit =
            new ListLiteralExpression(Elements: arrayElements, ElementType: null, Location: loc)
            {
                ResolvedType = arrayType
            };

        TypeSymbol? ownerType = builder.OwnerType;
        var typeRef =
            new IdentifierExpression(Name: GetCollectionBaseName(type: ownerType), Location: loc)
            {
                ResolvedType = ownerType
            };
        var callee =
            new MemberExpression(Object: typeRef, MemberName: "from_literal", Location: loc);
        return new CallExpression(Callee: callee, Arguments: [arrayLit], Location: loc)
        {
            ResolvedRoutine = builder,
            ResolvedType = literalResultType ?? builder.ReturnType,
            LoweringKind = CallLoweringKind.DirectMemberRoutine
        };
    }

    /// <summary>Builds a `DictEntry[K, V](key: k, value: v)` record construction for a dict-literal pair.</summary>
    private static CreatorExpression MakeDictEntry(TypeSymbol entryType, Expression key,
        Expression value, SourceLocation loc)
    {
        List<TypeExpression>? typeArgs = entryType.TypeArguments is { Count: > 0 } eargs
            ? eargs.Select(selector: t => TypeInfoToExpr(type: t, loc: loc))
                   .ToList()
            : null;
        return new CreatorExpression(TypeName: GetCollectionBaseName(type: entryType),
            TypeArguments: typeArgs,
            MemberVariables: [("key", key), ("value", value)],
            Location: loc) { ResolvedType = entryType };
    }

    // --- Specific hoisting lowerings ---------------------------------------------

    /// <summary>
    /// 1f-2. Lowers <c>x is T</c> / <c>x isnot T</c> for variant subjects to a
    /// <c>type_id</c> field comparison:
    /// <c>x is S64</c> -> <c>x.type_id == FNV("S64")</c>,
    /// <c>x isnot S64</c> -> <c>x.type_id != FNV("S64")</c>.
    /// None maps to tag 0.  Falls through for unresolved right-hand types.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerVariantIsExpression(
        BinaryExpression bin)
    {
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: bin.Left);
        bool isNot = bin.Operator == BinaryOperator.IsNot;
        SourceLocation loc = bin.Location;

        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        if (u64Type == null || boolType == null)
        {
            return (leftH, bin with { Left = loweredLeft });
        }

        // Resolve the right-hand type name.
        string? typeName = bin.Right switch
        {
            IdentifierExpression id => id.Name,
            TypeExpression te => te.Name,
            _ => null
        };
        if (typeName == null)
        {
            return (leftH, bin with { Left = loweredLeft });
        }

        ulong typeId;
        if (typeName is NoneTypeName or "None")
        {
            typeId = 0;
        }
        else
        {
            TypeSymbol? targetType = ctx.Registry.LookupType(name: typeName) ??
                                   (bin.Right is IdentifierExpression rid
                                       ? rid.ResolvedType
                                       : null) ?? (bin.Right is TypeExpression rte
                                       ? rte.ResolvedType
                                       : null);
            if (targetType == null)
            {
                return (leftH, bin with { Left = loweredLeft });
            }

            if (targetType is CrashableTypeSymbol crashable && IsCheck(type: loweredLeft.ResolvedType))
            {
                return CaughtCrashableTest(carrier: loweredLeft, crashable: crashable, negated: isNot, loc: loc,
                    hoisted: leftH);
            }

            typeId = TypeIdHelper.ComputeTypeId(fullName: targetType.FullName);
        }

        var typeIdAccess = new MemberExpression(
            Object: loweredLeft,
            MemberName: TypeIdFieldName,
            Location: loc) { ResolvedType = u64Type };
        var constant = new LiteralExpression(
            Value: typeId,
            LiteralType: TokenType.U64Literal,
            Location: loc) { ResolvedType = u64Type };
        var cmp = new BinaryExpression(Left: typeIdAccess,
            Operator: isNot
                ? BinaryOperator.NotEqual
                : BinaryOperator.Equal,
            Right: constant,
            Location: loc) { ResolvedType = boolType };
        return (leftH, cmp);
    }

    /// <summary>
    /// Lowers a choice discriminant test <c>a is b</c> / <c>a isnot b</c> to an S32 equality:
    /// reinterpret both choice values to their underlying S32 (<c>S32(from: _)</c>, a no-op bit view)
    /// and compare with <c>==</c> / <c>!=</c>, which OperatorLoweringPass lowers to <c>S32.eq</c> /
    /// <c>S32.ne</c> (icmp eq/ne i32). This keeps the <c>is</c> operator out of codegen.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerChoiceIsExpression(
        BinaryExpression bin, ChoiceTypeSymbol choiceType)
    {
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: bin.Left);
        (List<Statement> rightH, Expression loweredRight) = LowerExpr(expr: bin.Right);
        bool isNot = bin.Operator is BinaryOperator.IsNot or BinaryOperator.NotEqual;
        SourceLocation loc = bin.Location;

        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        TypeSymbol? underlying = choiceType.UnderlyingType ?? ctx.Registry.LookupType(name: "S32");
        List<Statement> hoisted = Concat(a: leftH, b: rightH);
        if (boolType == null || underlying == null)
        {
            return (hoisted, bin with { Left = loweredLeft, Right = loweredRight });
        }

        CreatorExpression Reinterpret(Expression inner)
        {
            return new CreatorExpression(TypeName: underlying.Name,
                TypeArguments: null,
                MemberVariables: [("from", inner)],
                Location: loc)
            {
                ResolvedType = underlying, LoweringKind = CallLoweringKind.TypeConstructor
            };
        }

        var cmp = new BinaryExpression(Left: Reinterpret(inner: loweredLeft),
            Operator: isNot
                ? BinaryOperator.NotEqual
                : BinaryOperator.Equal,
            Right: Reinterpret(inner: loweredRight),
            Location: loc) { ResolvedType = boolType };
        return (hoisted, cmp);
    }

    /// <summary>
    /// 1g. Lowers boolean short-circuit And to <see cref="ConditionalExpression"/>:
    /// <c>a and b</c> -> <c>if a { _cif = b } else { _cif = false }</c>.
    /// The right operand (<paramref name="bin"/>.Right) is NOT pre-lowered here;
    /// the ConditionalExpression case hoists its setup into the true branch only,
    /// preserving short-circuit evaluation.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerBooleanAnd(BinaryExpression bin)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        if (boolType == null)
        {
            return ([], bin);
        }

        SourceLocation loc = bin.Location;
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: bin.Left);

        var falseLit =
            new LiteralExpression(Value: false, LiteralType: TokenType.False, Location: loc)
            {
                ResolvedType = boolType
            };

        var condExpr = new ConditionalExpression(Condition: loweredLeft,
            TrueExpression: bin.Right,
            FalseExpression: falseLit,
            Location: loc) { ResolvedType = boolType };

        (List<Statement> condH, Expression condRef) = LowerExpr(expr: condExpr);
        return (Concat(a: leftH, b: condH), condRef);
    }

    /// <summary>
    /// 1h. Lowers boolean short-circuit Or to <see cref="ConditionalExpression"/>:
    /// <c>a or b</c> -> <c>if a { _cif = true } else { _cif = b }</c>.
    /// The right operand is placed in the false branch only, preserving lazy evaluation.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerBooleanOr(BinaryExpression bin)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        if (boolType == null)
        {
            return ([], bin);
        }

        SourceLocation loc = bin.Location;
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: bin.Left);

        var trueLit =
            new LiteralExpression(Value: true, LiteralType: TokenType.True, Location: loc)
            {
                ResolvedType = boolType
            };

        var condExpr = new ConditionalExpression(Condition: loweredLeft,
            TrueExpression: trueLit,
            FalseExpression: bin.Right,
            Location: loc) { ResolvedType = boolType };

        (List<Statement> condH, Expression condRef) = LowerExpr(expr: condExpr);
        return (Concat(a: leftH, b: condH), condRef);
    }

    /// <summary>
    /// 1i. Lowers logical not to <see cref="ConditionalExpression"/>:
    /// <c>not x</c> -> <c>if x { _cif = false } else { _cif = true }</c>.
    /// FlagsTypeSymbol bitwise-not (<c>~</c>) is lowered to <c>bitnot()</c> by
    /// <see cref="OperatorLoweringPass"/> and never reaches this path.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerLogicalNot(UnaryExpression notExpr)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        if (boolType == null)
        {
            return ([], notExpr);
        }

        SourceLocation loc = notExpr.Location;
        (List<Statement> h, Expression loweredOp) = LowerExpr(expr: notExpr.Operand);

        var trueLit =
            new LiteralExpression(Value: true, LiteralType: TokenType.True, Location: loc)
            {
                ResolvedType = boolType
            };
        var falseLit =
            new LiteralExpression(Value: false, LiteralType: TokenType.False, Location: loc)
            {
                ResolvedType = boolType
            };

        var condExpr = new ConditionalExpression(Condition: loweredOp,
            TrueExpression: falseLit,
            FalseExpression: trueLit,
            Location: loc) { ResolvedType = boolType };

        (List<Statement> condH, Expression condRef) = LowerExpr(expr: condExpr);
        return (Concat(a: h, b: condH), condRef);
    }

    /// <summary>
    /// 1e. Lowers flags combination operators to plain bitwise operations:
    /// <list type="bullet">
    ///   <item><c>a and b</c> (union of active bits)      -> <c>BitwiseOr(a, b)</c></item>
    ///   <item><c>a but b</c> (bit clear: a &amp; ~b)     -> <c>BitwiseAnd(a, BitwiseNot(b))</c></item>
    /// </list>
    /// Codegen emits <c>or i64</c> / <c>and i64 ... xor i64 ..., -1</c> for these via
    /// <c>EmitPrimitiveBinaryOp</c>, making <c>EmitFlagsCombine</c> / <c>EmitBitClear</c> dead.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerFlagsCombination(
        BinaryExpression binary)
    {
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: binary.Left);
        (List<Statement> rightH, Expression loweredRight) = LowerExpr(expr: binary.Right);
        List<Statement> hoisted = Concat(a: leftH, b: rightH);

        var flagsType = (FlagsTypeSymbol)binary.Left.ResolvedType!;

        Expression lowered;
        if (binary.Operator == BinaryOperator.And)
        {
            // flags and flags -> bitwise OR (union of active bits)
            lowered = new BinaryExpression(Left: loweredLeft,
                Operator: BinaryOperator.BitwiseOr,
                Right: loweredRight,
                Location: binary.Location) { ResolvedType = flagsType };
        }
        else
        {
            // flags but flags -> bitwise AND with NOT of right (bit clear)
            var notRight = new UnaryExpression(
                Operator: UnaryOperator.BitwiseNot,
                Operand: loweredRight,
                Location: binary.Location) { ResolvedType = flagsType };
            lowered = new BinaryExpression(Left: loweredLeft,
                Operator: BinaryOperator.BitwiseAnd,
                Right: notRight,
                Location: binary.Location) { ResolvedType = flagsType };
        }

        return (hoisted, lowered);
    }

    /// <summary>
    /// 1f. Lowers <c>x is None</c> / <c>x is None</c> / their negated forms for carriers:
    /// <list type="bullet">
    ///   <item><c>Optional[T record] is None</c>  ->  <c>not x.present</c></item>
    ///   <item><c>Optional[T record] isnot None</c>  ->  <c>x.present</c></item>
    ///   <item><c>Check[T] is None</c>  ->  <c>x.type_id == 0_u64</c></item>
    ///   <item><c>Check[T] isnot None</c>  ->  <c>x.type_id != 0_u64</c></item>
    /// </list>
    /// <c>Optional[T entity]</c> absence checks are NOT lowered here (require Snatched null compare);
    /// they fall through unchanged for <c>EmitIsPattern</c> in codegen.
    /// </summary>
    // Hoists the with-base to a temp var if it isn't already a trivial identifier (avoid double-eval),
    // returning the reference to use for the base.
    private Expression HoistWithBase(Expression loweredBase, TypeSymbol baseType, SourceLocation loc,
        List<Statement> hoisted)
    {
        if (loweredBase is IdentifierExpression)
        {
            return loweredBase;
        }

        string tempName = NextTempName(prefix: "with_base");
        AddTempVar(hoisted: hoisted,
            name: tempName,
            typeHint: baseType,
            initializer: loweredBase,
            loc: loc);
        return new IdentifierExpression(Name: tempName, Location: loc) { ResolvedType = baseType };
    }

    // Lowers each with-override value expression, appending any hoisted statements. Returns
    // AllSimple=false the moment a nested path or index update is seen (not yet lowered).

    // Builds `var with_copy = baseRef.assign(); with_copy.field = value; …` returning the copy ref.
    private IdentifierExpression BuildWithCopy(Expression baseRef, TypeSymbol baseType,
        RecordTypeSymbol recordType, List<(string Field, Expression Value)> loweredOverrides,
        SourceLocation loc, List<Statement> hoisted)
    {
        // var with_copy = baseRef.assign()
        var copyCall = new CallExpression(
            Callee: new MemberExpression(Object: baseRef, MemberName: "share", Location: loc)
            {
                ResolvedType = baseType
            },
            Arguments: [],
            Location: loc) { ResolvedType = baseType };

        string copyTempName = NextTempName(prefix: "with_copy");
        AddTempVar(hoisted: hoisted,
            name: copyTempName,
            typeHint: baseType,
            initializer: copyCall,
            loc: loc);
        var copyRef = new IdentifierExpression(Name: copyTempName, Location: loc)
        {
            ResolvedType = baseType
        };

        // with_copy.field = value
        foreach ((string fieldName, Expression value) in loweredOverrides)
        {
            MemberVariableInfo? memberInfo =
                recordType.LookupMemberVariable(memberVariableName: fieldName);
            var target =
                new MemberExpression(Object: copyRef, MemberName: fieldName, Location: loc)
                {
                    ResolvedType = memberInfo?.Type
                };
            hoisted.Add(item: new AssignmentStatement(
                Target: target,
                Value: value,
                Location: loc));
        }

        return copyRef;
    }

    private (List<Statement> Hoisted, Expression Expr) LowerIsPatternExpression(
        IsPatternExpression ipe)
    {
        TypeSymbol? operandType = ipe.Expression.ResolvedType;
        bool isNoneCheck = ipe.Pattern is NonePattern or TypePattern { Type.Name: "None" };
        bool isNoneTypeCheck = ipe.Pattern is TypePattern { Type.Name: NoneTypeName };

        // Lower the operand expression first.
        (List<Statement> hoisted, Expression loweredExpr) = LowerExpr(expr: ipe.Expression);

        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");

        // Optional[T record]: x is None -> not x.present; x isnot None -> x.present
        if (isNoneCheck && IsMaybeRecord(type: operandType))
        {
            return LowerMaybeAbsenceCheck(ipe: ipe,
                loweredExpr: loweredExpr,
                boolType: boolType,
                hoisted: hoisted);
        }

        // Check: x is None -> x.type_id == 0_u64; x isnot None -> x.type_id != 0_u64
        if (isNoneTypeCheck && IsCheck(type: operandType))
        {
            return (hoisted,
                MakeTypeIdZeroCompare(loweredExpr: loweredExpr,
                    isNegated: ipe.IsNegated,
                    loc: ipe.Location,
                    u64Type: u64Type,
                    boolType: boolType));
        }

        // `x is Boss` on a stored value of a protocol: its type hash is Boss's.
        if (ipe.Pattern is TypePattern { Type.ResolvedType: { } storedArm } &&
            TypeRegistry.DispatchedProtocol(type: operandType) != null &&
            ctx.Registry.LookupType(name: "U64") is { } u64)
        {
            return (hoisted, new BinaryExpression(
                Left: new MemberExpression(Object: loweredExpr, MemberName: RuntimeContract.Dispatch.TypeHash,
                    Location: ipe.Location) { ResolvedType = u64 },
                Operator: ipe.IsNegated
                    ? BinaryOperator.NotEqual
                    : BinaryOperator.Equal,
                Right: new LiteralExpression(Value: TypeRegistry.DispatchTypeHash(type: storedArm).ToString(),
                    LiteralType: TokenType.U64Literal,
                    Location: ipe.Location) { ResolvedType = u64 },
                Location: ipe.Location) { ResolvedType = boolType });
        }

        if (ipe.Pattern is TypePattern tp)
        {
            (List<Statement> Hoisted, Expression Expr)? dispatched =
                TryLowerTypedIsPattern(ipe: ipe,
                    tp: tp,
                    operandType: operandType,
                    loweredExpr: loweredExpr,
                    u64Type: u64Type,
                    boolType: boolType,
                    hoisted: hoisted);
            if (dispatched.HasValue)
            {
                return dispatched.Value;
            }
        }

        // Not lowerable (Optional[T entity] or other): pass through, but recurse operand.
        if (ReferenceEquals(objA: loweredExpr, objB: ipe.Expression) && hoisted.Count == 0)
        {
            return ([], ipe);
        }

        return (hoisted, ipe with { Expression = loweredExpr });
    }

    // Dispatches TypePattern-based is/isnot checks for Variant, Choice, Flags, and Entity operands.
    // Returns null when no arm matched (caller falls through to the pass-through path).
    private (List<Statement> Hoisted, Expression Expr)? TryLowerTypedIsPattern(
        IsPatternExpression ipe, TypePattern tp, TypeSymbol? operandType,
        Expression loweredExpr, TypeSymbol? u64Type, TypeSymbol? boolType,
        List<Statement> hoisted)
    {
        // D-AST-11: user VariantTypeSymbol -- x is T -> x.type_id == FNV-1a(T.FullName)
        if (operandType is VariantTypeSymbol)
        {
            (bool matched, (List<Statement> Hoisted, Expression Expr) result) =
                LowerVariantIsPattern(ipe: ipe,
                    tp: tp,
                    loweredExpr: loweredExpr,
                    u64Type: u64Type,
                    boolType: boolType,
                    hoisted: hoisted);
            if (matched)
            {
                return result;
            }
        }

        // Choice type: `c is CASE` -> `c == CASE_value`; `c isnot CASE` -> `c != CASE_value`.
        // ChoiceType is backed by an integer (default i32) with each case having a discrete
        // ComputedValue; comparison lowers to a direct integer eq/ne against the case constant.
        if (operandType is ChoiceTypeSymbol choiceType)
        {
            (bool matched, (List<Statement> Hoisted, Expression Expr) result) =
                LowerChoiceIsPattern(ipe: ipe,
                    choiceTp: tp,
                    choiceType: choiceType,
                    loweredExpr: loweredExpr,
                    boolType: boolType,
                    hoisted: hoisted);
            if (matched)
            {
                return result;
            }
        }

        // Flags type: `p is FLAG` -> `(p & mask) != 0`; `p isnot FLAG` -> `(p & mask) == 0`
        if (operandType is FlagsTypeSymbol flagsType2)
        {
            (bool matched, (List<Statement> Hoisted, Expression Expr) result) =
                LowerFlagsIsPattern(ipe: ipe,
                    flagsTp: tp,
                    flagsType2: flagsType2,
                    loweredExpr: loweredExpr,
                    hoisted: hoisted);
            if (matched)
            {
                return result;
            }
        }

        // Entity `x is T`: RV entities have no subtyping, so a concrete-entity `is` a concrete-entity is
        // BUILDTIME-decidable — same type = always true, different = always false. Fold to a Bool literal
        // so codegen never sees an entity type-test (the old "optimistic match" hack disappears). A
        // protocol/Unknown operand carries a runtime type_id and is handled by its own path, not here.
        if (operandType is EntityTypeSymbol)
        {
            return TryLowerEntityIsPattern(ipe: ipe,
                tp: tp,
                operandType: operandType,
                hoisted: hoisted,
                boolType: boolType);
        }

        return null;
    }

    // Entity `x is T`: fold to a Bool literal since RV entities have no subtyping.
    // Returns null when the target is not a concrete entity (falls through to pass-through path).
    private (List<Statement> Hoisted, Expression Expr)? TryLowerEntityIsPattern(
        IsPatternExpression ipe, TypePattern tp, TypeSymbol operandType,
        List<Statement> hoisted, TypeSymbol? boolType)
    {
        TypeSymbol? target = tp.Type.ResolvedType ?? ctx.Registry.LookupType(name: tp.Type.Name);
        if (target is not EntityTypeSymbol)
        {
            return null;
        }

        bool same = operandType.FullName == target.FullName;
        bool value = ipe.IsNegated
            ? !same
            : same;
        return (hoisted, new LiteralExpression(Value: value,
            LiteralType: value
                ? TokenType.True
                : TokenType.False,
            Location: ipe.Location) { ResolvedType = boolType });
    }

    // Optional[T record]: x is None -> not x.present; x isnot None -> x.present
    private (List<Statement> Hoisted, Expression Expr) LowerMaybeAbsenceCheck(
        IsPatternExpression ipe, Expression loweredExpr, TypeSymbol? boolType,
        List<Statement> hoisted)
    {
        var presentAccess = new MemberExpression(
            Object: loweredExpr,
            MemberName: Declaration.RuntimeContract.Carrier.PresentField,
            Location: ipe.Location) { ResolvedType = boolType };
        if (ipe.IsNegated)
        {
            return (hoisted, presentAccess);
        }

        var notNode = new UnaryExpression(
            Operator: UnaryOperator.Not,
            Operand: presentAccess,
            Location: ipe.Location) { ResolvedType = boolType };
        (List<Statement> notH, Expression loweredNot) = LowerLogicalNot(notExpr: notNode);
        hoisted.AddRange(collection: notH);
        return (hoisted, loweredNot);
    }

    // x.type_id == 0_u64 (or != for isnot).
    private static BinaryExpression MakeTypeIdZeroCompare(Expression loweredExpr, bool isNegated,
        SourceLocation loc, TypeSymbol? u64Type, TypeSymbol? boolType)
    {
        var typeIdAccess = new MemberExpression(
            Object: loweredExpr,
            MemberName: TypeIdFieldName,
            Location: loc) { ResolvedType = u64Type };
        var zero =
            new LiteralExpression(Value: 0UL, LiteralType: TokenType.U64Literal, Location: loc)
            {
                ResolvedType = u64Type
            };
        return new BinaryExpression(Left: typeIdAccess,
            Operator: isNegated
                ? BinaryOperator.NotEqual
                : BinaryOperator.Equal,
            Right: zero,
            Location: loc) { ResolvedType = boolType };
    }

    // D-AST-11: user VariantTypeSymbol -- x is T -> x.type_id == FNV-1a(T.FullName).
    // Returns Matched=false when the target type is unresolvable (caller falls through).
    private (bool Matched, (List<Statement> Hoisted, Expression Expr) Result)
        LowerVariantIsPattern(IsPatternExpression ipe, TypePattern tp, Expression loweredExpr,
            TypeSymbol? u64Type, TypeSymbol? boolType, List<Statement> hoisted)
    {
        TypeSymbol? targetType = tp.Type.ResolvedType ?? ctx.Registry.LookupType(name: tp.Type.Name);
        // None: type_id == 0
        if (tp.Type.Name == NoneTypeName || targetType?.Name == NoneTypeName)
        {
            Expression cmp0 = MakeTypeIdZeroCompare(loweredExpr: loweredExpr,
                isNegated: ipe.IsNegated,
                loc: ipe.Location,
                u64Type: u64Type,
                boolType: boolType);
            return (true, (hoisted, cmp0));
        }

        if (targetType is CrashableTypeSymbol crashable && IsCheck(type: loweredExpr.ResolvedType))
        {
            return (true, CaughtCrashableTest(carrier: loweredExpr, crashable: crashable, negated: ipe.IsNegated,
                loc: ipe.Location, hoisted: hoisted));
        }

        // Specific member type: type_id == FNV-1a(fullName)
        if (targetType != null)
        {
            ulong typeId = TypeIdHelper.ComputeTypeId(fullName: targetType.FullName);
            var typeIdAccess = new MemberExpression(
                Object: loweredExpr,
                MemberName: TypeIdFieldName,
                Location: ipe.Location) { ResolvedType = u64Type };
            var constant = new LiteralExpression(
                Value: typeId,
                LiteralType: TokenType.U64Literal,
                Location: ipe.Location) { ResolvedType = u64Type };
            BinaryOperator op = ipe.IsNegated
                ? BinaryOperator.NotEqual
                : BinaryOperator.Equal;
            Expression cmpT = new BinaryExpression(
                Left: typeIdAccess,
                Operator: op,
                Right: constant,
                Location: ipe.Location) { ResolvedType = boolType };
            return (true, (hoisted, cmpT));
        }

        return (false, default);
    }

    // Choice type: `c is CASE` -> `c == CASE_value`; `c isnot CASE` -> `c != CASE_value`.
    // Returns Matched=false when the case name doesn't resolve (caller falls through).
    private (bool Matched, (List<Statement> Hoisted, Expression Expr) Result) LowerChoiceIsPattern(
        IsPatternExpression ipe, TypePattern choiceTp, ChoiceTypeSymbol choiceType,
        Expression loweredExpr, TypeSymbol? boolType, List<Statement> hoisted)
    {
        // Pattern name may be qualified (`Color.RED`) from f-string holes or bare (`RED`)
        // from when-clause arms. Check on the trailing segment either way.
        string choiceCaseName = choiceTp.Type.Name;
        int choiceDot = choiceCaseName.LastIndexOf(value: '.');
        if (choiceDot >= 0)
        {
            choiceCaseName = choiceCaseName.Substring(startIndex: choiceDot + 1);
        }

        ChoiceCaseInfo? choiceCase = choiceType.Cases.FirstOrDefault(
            predicate: c => c.Name == choiceCaseName);
        if (choiceCase != null && boolType != null)
        {
            TypeSymbol underlying =
                choiceType.UnderlyingType ?? ctx.Registry.LookupType(name: "S32")!;
            var caseLit = new LiteralExpression(
                Value: (long)choiceCase.ComputedValue,
                LiteralType: TokenType.S32Literal,
                Location: ipe.Location) { ResolvedType = underlying };
            Expression cmpChoice = new BinaryExpression(Left: loweredExpr,
                Operator: ipe.IsNegated
                    ? BinaryOperator.NotEqual
                    : BinaryOperator.Equal,
                Right: caseLit,
                Location: ipe.Location) { ResolvedType = boolType };
            return (true, (hoisted, cmpChoice));
        }

        return (false, default);
    }

    // Flags type: `p is FLAG` -> `(p & mask) != 0`; `p isnot FLAG` -> `(p & mask) == 0`.
    // Returns Matched=false when U64/Bool are unresolvable (caller falls through).
    private (bool Matched, (List<Statement> Hoisted, Expression Expr) Result) LowerFlagsIsPattern(
        IsPatternExpression ipe, TypePattern flagsTp, FlagsTypeSymbol flagsType2,
        Expression loweredExpr, List<Statement> hoisted)
    {
        TypeSymbol? u64Type2 = ctx.Registry.LookupType(name: "U64");
        TypeSymbol? boolType2 = ctx.Registry.LookupType(name: "Bool");
        if (u64Type2 == null || boolType2 == null)
        {
            return (false, default);
        }

        FlagsMemberInfo? member = flagsType2.Members.FirstOrDefault(
            predicate: m => m.Name == flagsTp.Type.Name);
        if (member != null)
        {
            ulong mask = 1UL << member.BitPosition;
            var maskLit2 = new LiteralExpression(
                Value: mask,
                LiteralType: TokenType.U64Literal,
                Location: ipe.Location) { ResolvedType = u64Type2 };
            var zeroLit2 = new LiteralExpression(
                Value: 0UL,
                LiteralType: TokenType.U64Literal,
                Location: ipe.Location) { ResolvedType = u64Type2 };
            Expression bitAnd = new BinaryExpression(Left: loweredExpr,
                Operator: BinaryOperator.BitwiseAnd,
                Right: maskLit2,
                Location: ipe.Location) { ResolvedType = u64Type2 };
            Expression cmpFlags = new BinaryExpression(Left: bitAnd,
                Operator: ipe.IsNegated
                    ? BinaryOperator.Equal
                    : BinaryOperator.NotEqual,
                Right: zeroLit2,
                Location: ipe.Location) { ResolvedType = boolType2 };
            return (true, (hoisted, cmpFlags));
        }

        // Option A: `subj is <expr>` on flags-typed LHS where the name is not a
        // member — treat as variable reference, lower to subset check
        // `(subj & rhs) == rhs` (or `!= rhs` for isnot).
        var rhsRef =
            new IdentifierExpression(Name: flagsTp.Type.Name, Location: ipe.Location)
            {
                ResolvedType = flagsType2
            };
        Expression bitAnd2 = new BinaryExpression(
            Left: loweredExpr,
            Operator: BinaryOperator.BitwiseAnd,
            Right: rhsRef,
            Location: ipe.Location) { ResolvedType = flagsType2 };
        Expression cmpSubset = new BinaryExpression(Left: bitAnd2,
            Operator: ipe.IsNegated
                ? BinaryOperator.NotEqual
                : BinaryOperator.Equal,
            Right: rhsRef,
            Location: ipe.Location) { ResolvedType = boolType2 };
        return (true, (hoisted, cmpSubset));
    }

    /// <summary>
    /// 1a. Lowers a chained comparison <c>a &lt; b &lt; c</c> to <c>(a &lt; b) and (b &lt; c)</c>. Every operand
    /// is evaluated once, eagerly, left to right, before any comparison: when an operand is more than a name or
    /// a literal, each operand that is not a literal is bound to a temporary in order (a name too, so it is read
    /// where it stands in the chain, before an operand to its right runs). Only the comparisons stop at the first
    /// false link.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerChainedComparison(
        ChainedComparisonExpression chain)
    {
        SourceLocation loc = chain.Location;
        var hoisted = new List<Statement>();

        // Lower all operands, keeping each one's own hoisted statements with it.
        var lowered = chain.Operands.Select(selector: op => LowerExpr(expr: op)).ToList();
        bool anyComputed = lowered.Any(predicate: l =>
            l.Hoisted.Count > 0 || l.Expr is not (IdentifierExpression or LiteralExpression));

        // In order: an operand's own statements, then (when the chain computes anything) its binding.
        var operands = new List<Expression>(capacity: lowered.Count);
        foreach ((List<Statement> own, Expression operand) in lowered)
        {
            hoisted.AddRange(collection: own);
            // An entity named in place is read through its owner (a temporary would be a second owner).
            if (!anyComputed || operand is LiteralExpression ||
                operand is IdentifierExpression { ResolvedType.Category: TypeModel.Enums.TypeCategory.Entity })
            {
                operands.Add(item: operand);
                continue;
            }

            string tempName = NextTempName(prefix: "cmp_op");
            TypeSymbol? operandType = operand.ResolvedType;
            hoisted.Add(item: new DeclarationStatement(Declaration: new VariableDeclaration(Name: tempName,
                    Type: operandType != null
                        ? TypeInfoToExpr(type: operandType, loc: loc)
                        : null,
                    Initializer: operand,
                    Visibility: VisibilityModifier.Secret,
                    Location: loc),
                Location: loc));
            operands.Add(item: new IdentifierExpression(Name: tempName, Location: loc)
            {
                ResolvedType = operandType
            });
        }

        // Build pairwise comparisons, chained with 'and'.
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");

        Expression result = new BinaryExpression(Left: operands[index: 0],
            Operator: chain.Operators[index: 0],
            Right: operands[index: 1],
            Location: loc) { ResolvedType = boolType };

        for (int i = 1; i < chain.Operators.Count; i++)
        {
            Expression pairCmp = new BinaryExpression(Left: operands[index: i],
                Operator: chain.Operators[index: i],
                Right: operands[index: i + 1],
                Location: loc) { ResolvedType = boolType };

            result = new BinaryExpression(Left: result,
                Operator: BinaryOperator.And,
                Right: pairCmp,
                Location: loc) { ResolvedType = boolType };
        }

        return (hoisted, result);
    }

    /// <summary>
    /// 1b. Lowers <c>a ?? b</c> to:
    /// <code>
    ///   var _car_N = a
    ///   var _qq_N: T
    ///   when _car_N
    ///     is None/None -> _qq_N = b
    ///     else v        -> _qq_N = v
    ///   // replacement: _qq_N
    /// </code>
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) LowerNoneCoalesce(BinaryExpression binary)
    {
        SourceLocation loc = binary.Location;
        TypeSymbol? carrierType = binary.Left.ResolvedType;
        TypeSymbol? valueType = binary.ResolvedType; // T = the inner type

        // Skip hoisting if types are unknown (e.g., unanalyzed stdlib bodies).
        if (carrierType == null || valueType == null)
        {
            return ([], binary);
        }

        string carName = NextTempName(prefix: "car");
        string qqName = NextTempName(prefix: "qq");
        string valName = NextTempName(prefix: "val");

        var hoisted = new List<Statement>();

        // Lower both sides first, collecting any of their own hoisted stmts.
        (List<Statement> leftH, Expression loweredLeft) = LowerExpr(expr: binary.Left);
        (List<Statement> rightH, Expression loweredRight) = LowerExpr(expr: binary.Right);
        hoisted.AddRange(collection: leftH);

        // var _car_N = a
        AddTempVar(hoisted: hoisted,
            name: carName,
            typeHint: carrierType,
            initializer: loweredLeft,
            loc: loc);

        // var _qq_N: T  (uninitialized; type annotation gives codegen the LLVM type)
        AddTempVarUninit(hoisted: hoisted,
            name: qqName,
            typeHint: valueType,
            loc: loc);

        Expression carRef = MakeRef(name: carName, resolvedType: carrierType, loc: loc);
        Expression qqRef = MakeRef(name: qqName, resolvedType: valueType, loc: loc);
        Expression valRef = MakeRef(name: valName, resolvedType: valueType, loc: loc);

        // None/None clause: prepend any hoisting from the right operand, then assign.
        var noneBody = new List<Statement>(capacity: rightH.Count + 1);
        noneBody.AddRange(collection: rightH);
        // A fallback that gives no value (`?? stop()`, which analysis allows only for a `@crash_only` routine)
        // is called for its crash. Should such a routine come back after all, the result is the zero value of
        // its type rather than storage nothing wrote.
        if (loweredRight.ResolvedType is { IsNone: true })
        {
            noneBody.Add(item: new ExpressionStatement(Expression: loweredRight, Location: loc));
            noneBody.Add(item: new AssignmentStatement(Target: qqRef,
                Value: new ZeroValueExpression(Location: loc) { ResolvedType = valueType },
                Location: loc));
        }
        else
        {
            noneBody.Add(item: new AssignmentStatement(Target: qqRef, Value: loweredRight, Location: loc));
        }

        ProducedWhenStatement = true;
        // The value arm is the only one that keeps the carrier's content: every other arm (`None`, a caught
        // error) takes the fallback.
        var whenStmt = new WhenStatement(Expression: carRef,
            Clauses:
            [
                new WhenClause(Pattern: new TypePattern(Type: TypeInfoToExpr(type: valueType, loc: loc),
                        VariableName: valName,
                        Bindings: null,
                        Location: loc),
                    Body: new AssignmentStatement(Target: qqRef, Value: valRef, Location: loc),
                    Location: loc),
                new WhenClause(Pattern: new ElsePattern(VariableName: null, Location: loc),
                    Body: new BlockStatement(Statements: noneBody, Location: loc),
                    Location: loc)
            ],
            Location: loc);
        hoisted.Add(item: whenStmt);

        return (hoisted, MakeRef(name: qqName, resolvedType: valueType, loc: loc));
    }

    // --- Helpers -----------------------------------------------------------------

    private static List<Statement> Concat(List<Statement> a, List<Statement> b)
    {
        if (a.Count == 0)
        {
            return b;
        }

        if (b.Count == 0)
        {
            return a;
        }

        var result = new List<Statement>(capacity: a.Count + b.Count);
        result.AddRange(collection: a);
        result.AddRange(collection: b);
        return result;
    }

    /// <summary>
    /// <c>x is NopeError</c> on a <c>Check</c>: x holds an error (its tag is the <c>Crashables</c> arm's),
    /// and that error's type id, read from its <c>Crashables</c>, is <c>NopeError</c>'s. A carrier that is not a plain name is
    /// read once, into a temp.
    /// </summary>
    private (List<Statement> Hoisted, Expression Expr) CaughtCrashableTest(Expression carrier,
        CrashableTypeSymbol crashable, bool negated, SourceLocation loc, List<Statement> hoisted)
    {
        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        TypeSymbol crashables = ctx.Registry.LookupType(name: Builder.Declaration.RuntimeContract.Crashables) ??
                                throw new InvalidOperationException(message: "System.Crashables is not registered.");
        if (carrier is not IdentifierExpression)
        {
            string name = NextTempName(prefix: "carrier");
            AddTempVar(hoisted: hoisted, name: name, typeHint: carrier.ResolvedType, initializer: carrier, loc: loc);
            carrier = new IdentifierExpression(Name: name, Location: loc) { ResolvedType = carrier.ResolvedType };
        }

        LiteralExpression U64(ulong value)
        {
            return new LiteralExpression(Value: value, LiteralType: TokenType.U64Literal, Location: loc)
            {
                ResolvedType = u64Type
            };
        }

        var holdsError = new BinaryExpression(
            Left: new MemberExpression(Object: carrier, MemberName: TypeIdFieldName, Location: loc)
            {
                ResolvedType = u64Type
            },
            Operator: BinaryOperator.Equal,
            Right: U64(value: TypeIdHelper.ComputeTypeId(fullName: crashables.FullName)),
            Location: loc) { ResolvedType = boolType };
        var errorTypeId = new CrashableDispatchExpression(
            Carrier: new CarrierPayloadExpression(Carrier: carrier,
                ConcreteType: TypeInfoToExpr(type: crashables, loc: loc),
                Location: loc) { ResolvedType = crashables },
            MemberName: Builder.Declaration.RuntimeContract.CrashTypeId,
            Location: loc) { ResolvedType = u64Type };
        var isThatType = new BinaryExpression(Left: errorTypeId,
            Operator: BinaryOperator.Equal,
            Right: U64(value: TypeIdHelper.ComputeTypeId(fullName: crashable.FullName)),
            Location: loc) { ResolvedType = boolType };
        (List<Statement> andHoisted, Expression test) = LowerBooleanAnd(bin: new BinaryExpression(Left: holdsError,
            Operator: BinaryOperator.And,
            Right: isThatType,
            Location: loc) { ResolvedType = boolType });
        hoisted.AddRange(collection: andHoisted);
        return (hoisted, negated
            ? new UnaryExpression(Operator: UnaryOperator.Not, Operand: test, Location: loc) { ResolvedType = boolType }
            : test);
    }

    /// <summary>
    /// Adds a sibling's hoisted setup lines, keeping left-to-right order: the setup runs before the statement, so every
    /// earlier sibling that may do something (a call anywhere in it) is first bound to a temp ahead of those lines and
    /// read from the temp in its place. A name, a literal, or a member read of one stays where it is.
    /// </summary>
    private void HoistAfter(List<Statement> hoisted, List<Statement> setup, List<Expression> earlier)
    {
        if (setup.Count == 0)
        {
            return;
        }

        for (int i = 0; i < earlier.Count; i++)
        {
            earlier[index: i] = SpillForOrder(expr: earlier[index: i], hoisted: hoisted);
        }

        hoisted.AddRange(collection: setup);
    }

    /// <summary>Whether evaluating <paramref name="expr"/> only reads: a literal, a name, or a member of one.</summary>
    private static bool ReadsOnly(Expression expr)
    {
        return expr switch
        {
            LiteralExpression or IdentifierExpression => true,
            MemberExpression member => ReadsOnly(expr: member.Object),
            NamedArgumentExpression named => ReadsOnly(expr: named.Value),
            _ => false
        };
    }

    /// <summary>
    /// <paramref name="expr"/> bound to a temp in <paramref name="hoisted"/>, and the read of that temp; a named
    /// argument keeps its name. An expression that only reads stays as it is.
    /// </summary>
    private Expression SpillForOrder(Expression expr, List<Statement> hoisted)
    {
        if (ReadsOnly(expr: expr))
        {
            return expr;
        }

        if (expr is NamedArgumentExpression named)
        {
            return named with { Value = SpillForOrder(expr: named.Value, hoisted: hoisted) };
        }

        string name = NextTempName(prefix: "ord");
        AddTempVar(hoisted: hoisted, name: name, typeHint: expr.ResolvedType, initializer: expr, loc: expr.Location);
        return new IdentifierExpression(Name: name, Location: expr.Location) { ResolvedType = expr.ResolvedType };
    }

    /// <summary>Adds <c>var name = initializer</c> to <paramref name="hoisted"/>.</summary>
    private static void AddTempVar(List<Statement> hoisted, string name, TypeSymbol? typeHint,
        Expression initializer, SourceLocation loc)
    {
        var decl = new VariableDeclaration(Name: name,
            Type: typeHint != null
                ? TypeInfoToExpr(type: typeHint, loc: loc)
                : null,
            Initializer: initializer,
            Visibility: VisibilityModifier.Secret,
            Location: loc);
        hoisted.Add(item: new DeclarationStatement(Declaration: decl, Location: loc));
    }

    /// <summary>
    /// Picks the first candidate type that is concrete (not a generic-definition record/entity,
    /// which would lower to <c>ptr</c>), falling back to the first non-null candidate. Used to type
    /// a hoisted result temp from a conditional/when whose own ResolvedType may carry a stale generic
    /// self-type even when a branch was concretized during monomorphization.
    /// </summary>
    private static TypeSymbol? FirstConcrete(params TypeSymbol?[] candidates)
    {
        TypeSymbol? firstNonNull = null;
        foreach (TypeSymbol? c in candidates)
        {
            if (c == null)
            {
                continue;
            }

            firstNonNull ??= c;
            if (!c.IsGenericDefinition)
            {
                return c;
            }
        }

        return firstNonNull;
    }

    private static void AddTempVarUninit(List<Statement> hoisted, string name, TypeSymbol? typeHint,
        SourceLocation loc)
    {
        if (typeHint == null)
        {
            return; // can't emit without a type; leave to codegen fallback
        }

        // IsLateInit so codegen zero-inits the placeholder (entities get a calloc'd block, value/
        // managed-leaf records get zeroinitializer). Each when/`??`/`?.` arm assigns this temp, and
        // an owned-type assignment releases the OLD value first (entities via ScopeTeardownLoweringPass,
        // managed-leaf records via TemporaryTeardownPass) — so the placeholder it tears down on the
        // first assignment must be a null-safe zeroed value, not garbage.
        var decl = new VariableDeclaration(Name: name,
            Type: TypeInfoToExpr(type: typeHint, loc: loc),
            Initializer: null,
            Visibility: VisibilityModifier.Secret,
            Location: loc,
            IsLateInit: true);
        hoisted.Add(item: new DeclarationStatement(Declaration: decl, Location: loc));
    }

    /// <summary>
    /// Creates an <see cref="IdentifierExpression"/> for a synthetic temp variable.
    /// </summary>
    private static IdentifierExpression MakeRef(string name, TypeSymbol? resolvedType,
        SourceLocation loc)
    {
        return new IdentifierExpression(Name: name, Location: loc) { ResolvedType = resolvedType };
    }

    /// <summary>
    /// Returns true if <paramref name="type"/> is <c>Optional[T]</c> where T is a record/value type
    /// (the two-field variant with <c>present</c> and <c>value</c> fields).
    /// </summary>
    private static bool IsMaybeRecord(TypeSymbol? type)
    {
        if (type == null)
        {
            return false;
        }

        string baseName = type switch
        {
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition.Name,
            _ => type.Name
        };
        if (baseName != MaybeTypeName)
        {
            return false;
        }

        if (type.TypeArguments is not { Count: > 0 })
        {
            return false;
        }

        // Optional[T entity] uses the same record-shaped carrier
        // as Optional[T record] (single `present`+`value` layout), so accept both.
        return true;
    }

    /// <summary>
    /// Finds the chain of variant arm types leading from <paramref name="from"/> to
    /// <paramref name="target"/> — <c>[target]</c> when it is a direct arm, or the nested path
    /// (e.g. <c>[Inner, S32]</c> for an <c>Outer</c> whose <c>Inner</c> arm holds <c>S32</c>).
    /// Returns null when unreachable. Arms are distinct types, so the path is unique.
    /// </summary>
    private static List<TypeSymbol>? FindVariantArmPath(VariantTypeSymbol from, TypeSymbol target)
    {
        foreach (VariantMemberInfo member in from.Members)
        {
            if (member.Type is not { } armType)
            {
                continue;
            }

            if (armType.Name == target.Name)
            {
                return [armType];
            }

            if (armType is VariantTypeSymbol sub && FindVariantArmPath(from: sub, target: target) is
                    { } rest)
            {
                rest.Insert(index: 0, item: armType);
                return rest;
            }
        }

        return null;
    }

    /// <summary>Returns true if the type is <c>Check[T]</c>.</summary>
    private static bool IsCheck(TypeSymbol? type)
    {
        if (type == null)
        {
            return false;
        }

        string baseName = type switch
        {
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition.Name,
            _ => type.Name
        };
        return baseName is "Check";
    }

    /// <summary>
    /// Converts a <see cref="TypeSymbol"/> to a <see cref="TypeExpression"/> suitable for
    /// use as a variable type annotation in a synthetic <see cref="VariableDeclaration"/>.
    /// </summary>
    internal static TypeExpression TypeInfoToExpr(TypeSymbol type, SourceLocation loc)
    {
        // For generic resolutions, use the base definition name (not the resolved "Optional[S64]").
        string baseName = type switch
        {
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition.Name,
            EntityTypeSymbol { GenericDefinition: not null } e => e.GenericDefinition.Name,
            _ => type.IsGenericResolution
                ? type.BareName
                : type.Name
        };

        List<TypeExpression>? args = type.TypeArguments is { Count: > 0 }
            ? type.TypeArguments
                  .Select(selector: a => TypeInfoToExpr(type: a, loc: loc))
                  .ToList()
            : null;

        // Carry the already-resolved TypeSymbol so codegen uses it directly instead of re-resolving the
        // bare name via the cross-module short-name scan. ONLY for a fully-concrete type — annotating an
        // unsubstituted generic parameter would trip the Track-C monomorphization-completeness guard.
        return new TypeExpression(Name: baseName, GenericArguments: args, Location: loc)
        {
            ResolvedType = TypeContainsGenericParameter(type: type)
                ? null
                : type
        };
    }

    /// <summary>True when <paramref name="type"/> is (or transitively contains) an unsubstituted
    /// generic parameter / protocol-self — such a type must NOT be frozen onto a synthesized
    /// TypeExpression's ResolvedType (the monomorphizer would fail its completeness check).</summary>
    private static bool TypeContainsGenericParameter(TypeSymbol type)
    {
        return type is GenericParameterTypeSymbol or ProtocolSelfTypeSymbol
                   or BuildtimeConstGenericTypeSymbol ||
               (type.TypeArguments?.Any(predicate: TypeContainsGenericParameter) ?? false);
    }

    /// <summary>
    /// D-AST-7: Runs expression lowering on all synthesized variant bodies in
    /// <see cref="PostprocessingContext.VariantBodies"/> so that hoisting transforms
    /// (conditional expressions, when expressions, etc.) are applied to variant bodies
    /// generated by <c>ErrorHandlingVariantPass</c>.
    /// </summary>
    public void RunOnVariantBodies()
    {
        BodyDispatch.RunOnVariantBodies(registry: ctx.Registry, bodies: ctx.VariantBodies,
            lower: (_, body) => LowerStatementFull(stmt: body));
    }

    /// <summary>
    /// Lowers monomorphized generic bodies that GMP cloned from generic-def ASTs after the
    /// per-program Phase 8 sweep finished. Without this, constructs like
    /// <c>for i in 0u64 til arr_size</c> (RangeExpression) and `not expr` (UnaryExpression Not)
    /// inside a monomorphized routine reach codegen unchanged and trip the residual-node guards.
    /// Mirror of <c>OperatorLoweringPass.RunOnInstantiatedGenericBodies</c>.
    /// </summary>
    public void RunOnInstantiatedGenericBodies(
        Dictionary<string, Instantiation.MonomorphizedBody> instantiatedGenericBodies)
    {
        BodyDispatch.RunOnInstantiatedGenericBodies(registry: ctx.Registry, bodies: instantiatedGenericBodies,
            lower: (_, entry) =>
            {
                _returnType = entry.Info.ReturnType;
                Statement lowered = LowerStatementFull(stmt: entry.Ast.Body);
                _returnType = null;
                return lowered;
            });
    }
}
