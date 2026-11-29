using Builder.Declaration;
using Builder.Tokenizer;
using SyntaxTree;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Lowering.Passes;

/// <summary>
/// Lowers <see cref="WhenStatement"/>s whose clauses all use simple or carrier-type patterns
/// into plain <see cref="IfStatement"/> chains. Runs last in the per-file pipeline
/// (after <see cref="Builder.Desugaring.Passes.ControlFlowLoweringPass"/> and <see cref="ExpressionLoweringPass"/>).
///
/// <para>Lowerable patterns (all subject types):</para>
/// <list type="bullet">
/// <item><see cref="WildcardPattern"/> -> always matches, no binding.</item>
/// <item><see cref="LiteralPattern"/> -> emits <c>subject == value</c>.</item>
/// <item><see cref="IdentifierPattern"/> -> always matches, binds subject to name.</item>
/// <item><see cref="ExpressionPattern"/> -> boolean expression, subject is ignored.</item>
/// <item><see cref="ComparisonPattern"/> -> emits <c>subject op value</c>.</item>
/// <item><see cref="ElsePattern"/> -> always matches, optional binding (see below).</item>
/// <item><see cref="GuardPattern"/> -> inner condition AND guard; inner must be lowerable.</item>
/// </list>
///
/// <para>Lowerable patterns (Optional subjects):</para>
/// <list type="bullet">
/// <item><see cref="NonePattern"/> on <c>Optional[T record]</c> -> <c>not subject.present</c>.</item>
/// <item><see cref="TypePattern"/> T on <c>Optional[T record]</c> -> <c>subject.present</c>,
/// binding -> <c>subject.value</c>.</item>
/// <item><see cref="ElsePattern"/> on <c>Optional[T record]</c> -> binding -> <c>subject.value</c>.</item>
/// </list>
///
/// <para>Lowerable patterns (record subjects -> destructuring):</para>
/// <list type="bullet">
/// <item><see cref="DestructuringPattern"/> with all named simple bindings -> always matches,
/// binds <c>var name = subject.field</c> for each binding.</item>
/// <item><see cref="TypeDestructuringPattern"/> with all named simple bindings -> same, plus
/// type check is always true when SA validated the subject type.</item>
/// </list>
///
/// <para>Lowerable patterns (Check and user variant subjects):</para>
/// <list type="bullet">
/// <item><see cref="TypePattern"/> <c>None</c> -> <c>subject.type_id == 0</c>.</item>
/// <item><see cref="TypePattern"/> T -> <c>subject.type_id == FNV-1a(T.FullName)</c>,
/// optional binding -> <see cref="CarrierPayloadExpression"/>.</item>
/// <item><see cref="ElsePattern"/> with binding on Check -> <see cref="CarrierPayloadExpression"/>.</item>
/// </list>
///
/// <para>Lowerable patterns (Optional[T entity] subjects):</para>
/// <list type="bullet">
/// <item><see cref="NonePattern"/> on <c>Optional[T entity]</c> -> <c>subject.value.is_none()</c>.</item>
/// <item><see cref="TypePattern"/> T on <c>Optional[T entity]</c> -> <c>not subject.value.is_none()</c>,
/// binding -> <c>subject.value.extract()</c>.</item>
/// <item><see cref="ElsePattern"/> with binding on <c>Optional[T entity]</c> -> binding -> <c>subject.value.extract()</c>.</item>
/// </list>
///
/// <para><see cref="NegatedTypePattern"/> (<c>isnot T</c>) lowers to the negation of <c>is T</c>'s condition,
/// for every subject <c>is T</c> lowers on.</para>
///
/// <para>The emitter has no <c>when</c> translation: a <c>when</c> this pass leaves in place is a build
/// error there.</para>
/// </summary>
internal sealed class PatternLoweringPass(PostprocessingContext ctx) : AstRewriter
{
    private const string ValueFieldName = Declaration.RuntimeContract.Carrier.ValueField;
    private const string TypeIdFieldName = "type_id";

    /// <summary>Lowers the literals arms compare with, made on first use.</summary>
    private LiteralLoweringPass? _literals;

    /// <summary>
    /// Tracks the temp count while this builder phase runs.
    /// </summary>
    private int _tempCount;

    /// <summary>
    /// Performs the next temp name step for this builder phase.
    /// </summary>
    private string NextTempName(string prefix)
    {
        return $"_pl_{prefix}_{_tempCount++}";
    }

    /// <summary>
    /// Runs this builder phase over its configured input.
    /// </summary>
    public void Run(Program program)
    {
        BodyDispatch.RunOnProgram(registry: ctx.Registry, program: program, lower: r => VisitStatement(stmt: r.Body));
    }

    /// <summary>
    /// Lowers monomorphized generic bodies that GMP cloned from generic-def ASTs after the
    /// per-program Phase 8 sweep finished. Without this, `when me.field is None => ... else x => ...`
    /// over <c>Optional[Wrapper[T]]</c> (e.g. <c>Optional[Retained[ListNode[T]]]</c>) reaches codegen
    /// as an unlowered TypePattern/ElsePattern pair; the codegen TypePattern path then falls
    /// through to an unconditional match, silently selecting the first arm regardless of state.
    /// Mirror of <c>ExpressionLoweringPass.RunOnInstantiatedGenericBodies</c>.
    /// </summary>
    public void RunOnInstantiatedGenericBodies(
        Dictionary<string, Instantiation.MonomorphizedBody> instantiatedGenericBodies)
    {
        BodyDispatch.RunOnInstantiatedGenericBodies(registry: ctx.Registry, bodies: instantiatedGenericBodies,
            lower: (_, entry) => VisitStatement(stmt: entry.Ast.Body));
    }

    /// <summary>
    /// Runs this builder phase over its configured input.
    /// </summary>
    public void RunOnVariantBodies()
    {
        BodyDispatch.RunOnVariantBodies(registry: ctx.Registry, bodies: ctx.VariantBodies,
            lower: (_, body) => VisitStatement(stmt: body));
    }

    // -----------------------------------------------------------------------------

    /// <summary>
    /// The only node this pass rewrites: a lowerable <see cref="WhenStatement"/> becomes a plain
    /// if/else chain (with hoisted subject temps wrapped in a block). All structural recursion —
    /// statements and nested expressions — is supplied by <see cref="AstRewriter"/>. Clause bodies
    /// are recursed here (matching the original order: bodies first, then the when transform) rather
    /// than via <c>base.VisitWhen</c>, because the transform needs the already-lowered clauses to
    /// build the chain and a non-lowerable when must keep its rebuilt clause list.
    /// </summary>
    protected override Statement VisitWhen(WhenStatement s)
    {
        // Recurse into clause bodies first (handles nested WhenStatements).
        bool clauseChanged = false;
        var loweredClauses = new List<WhenClause>(capacity: s.Clauses.Count);
        foreach (WhenClause c in s.Clauses)
        {
            Statement lBody = VisitStatement(stmt: c.Body);
            if (!ReferenceEquals(objA: lBody, objB: c.Body))
            {
                loweredClauses.Add(item: c with { Body = lBody });
                clauseChanged = true;
            }
            else
            {
                loweredClauses.Add(item: c);
            }
        }

        // Subject-less when (Expression == null): each arm is an ExpressionPattern (bool guard)
        // or ElsePattern. Lower directly to an if/else chain.
        if (s.Expression == null)
        {
            return LowerSubjectlessWhen(loweredClauses: loweredClauses, loc: s.Location);
        }

        TypeSymbol? subjectType = s.Expression.ResolvedType;

        // A token subject (`for m in marks` binds one) is matched by the value it reaches.
        if (subjectType is { } tokenType && Declaration.RuntimeContract.AccessTokenTypes.Contains(item: tokenType.BareName) &&
            Verification.Wrappers.GetWrapperInnerType(wrapperType: tokenType) is { } reached)
        {
            // A value that holds an entity (`Box?` from a `List[Box?]`) is never copied, so it is read in its place.
            string reach = reached is RecordTypeSymbol and not VariantTypeSymbol && ctx.Registry.IsEntityKind(type: reached)
                ? Declaration.RuntimeContract.ReadInPlace
                : tokenType.BareName is Declaration.RuntimeContract.Viewing
                    ? Declaration.RuntimeContract.Access
                    : Declaration.RuntimeContract.Control;
            RoutineInfo? reachRoutine = ctx.Registry.LookupMemberRoutine(type: tokenType, memberRoutineName: reach);
            var read = new CallExpression(
                Callee: new MemberExpression(Object: s.Expression, MemberName: reach, Location: s.Location),
                Arguments: [],
                Location: s.Location) { ResolvedRoutine = reachRoutine, ResolvedType = reached };
            if (reachRoutine != null)
            {
                read.LoweringKind = Verification.CallClassifier.ClassifyMemberRoutineCall(memberRoutine: reachRoutine);
            }

            s = s with { Expression = read };
            subjectType = reached;
        }

        if (!IsLowerable(when: s, subjectType: subjectType))
        {
            // Leave for codegen's EmitWhen; update clauses if any bodies changed.
            return clauseChanged
                ? s with { Clauses = loweredClauses }
                : s;
        }

        // -----------------------------------------------------------------------------
        SourceLocation loc = s.Location;

        // Hoist a non-trivial subject to a temp, then build the if/else chain.
        return BuildLowerableWhen(expression: s.Expression,
            subjectType: subjectType,
            loweredClauses: loweredClauses,
            loc: loc,
            ownsSubject: (!s.IsForStep || s.StepHandsOver || StepHandsOver(step: s)) &&
                         !ReadsPlace(expression: s.Expression));
    }

    /// <summary>
    /// Whether a subject reads a member variable (<c>when x.left</c>, <c>when s.fetch().left</c>): the member still
    /// holds its value, so the temp only reads it and tears nothing down. Tearing it down too ended the entity the
    /// member still held, which the member's container then ended a second time.
    /// </summary>
    private static bool ReadsPlace(Expression expression)
    {
        return expression is MemberExpression;
    }

    /// <summary>
    /// Whether the step of a <c>for</c> loop walks an emitter that hands its items over (<c>select</c>,
    /// <c>select_chained</c>, see <see cref="Declaration.EmitterWalk"/>): the step then owns its item and tears it down
    /// when it ends, unless the step moves it on.
    /// </summary>
    private bool StepHandsOver(WhenStatement step)
    {
        CallExpression? emit = step.Expression switch
        {
            RecoveryExpression { Inner: CallExpression inner } => inner,
            CallExpression call => call,
            _ => null
        };
        return emit != null &&
               Declaration.EmitterWalk.EmitHandsOver(emit: emit.ResolvedRoutine,
                   receiver: (emit.Callee as MemberExpression)?.Object.ResolvedType,
                   registry: ctx.Registry);
    }

    /// <summary>
    /// Builds the output for a lowerable <see cref="WhenStatement"/> after its clauses have been
    /// recursed into: optionally hoists the subject to a temp,
    /// then assembles the if/else chain. Extracted from <see cref="VisitWhen"/> to reduce its
    /// cognitive complexity.
    /// </summary>
    private Statement BuildLowerableWhen(Expression expression, TypeSymbol? subjectType,
        List<WhenClause> loweredClauses, SourceLocation loc, bool ownsSubject)
    {
        var hoisted = new List<Statement>();
        Expression subject = expression;

        if (subject is not (IdentifierExpression or LiteralExpression))
        {
            string subjName = NextTempName(prefix: "subj");
            // The temp owns what the subject produced (`when try watcher.hold()` holds a handle), so it is
            // torn down when the `when` ends. A program is lowered after its scope teardown ran, so the mark
            // tells the late teardown run to give it its destroys. The step of a `for` loop owns nothing,
            // the walk lends its item. A recovery variant's body gets its scope teardown after this lowering,
            // and that run looks at every local, so the temp also says it only reads the item the container
            // keeps. Otherwise `for job in me` in a `try` variant tears each item down once per round.
            AddTempVar(hoisted: hoisted,
                name: subjName,
                typeHint: subjectType,
                initializer: subject,
                loc: loc,
                owesTeardown: ownsSubject,
                readsHeldValue: !ownsSubject);
            subject = new IdentifierExpression(Name: subjName, Location: loc)
            {
                ResolvedType = subjectType
            };
        }

        if (IsCheck(type: subjectType))
        {
            for (int i = 0; i < loweredClauses.Count; i++)
            {
                if (CaughtErrorName(pattern: loweredClauses[index: i].Pattern) is { } errorName)
                {
                    Statement body = new RethrowMover(errorName: errorName, carrier: subject,
                        crashables: CrashablesType, u64: ctx.Registry.LookupType(name: "U64")).VisitStatement(
                        stmt: loweredClauses[index: i].Body);
                    loweredClauses[index: i] = loweredClauses[index: i] with { Body = body };
                }
            }
        }

        bool isElseNarrowed = DetermineElseNarrowed(loweredClauses: loweredClauses,
            subjectType: subjectType);

        Statement? chain = BuildWhenIfChain(loweredClauses: loweredClauses,
            subject: subject,
            subjectType: subjectType,
            isElseNarrowed: isElseNarrowed,
            loc: loc);

        Statement result = chain ?? new BlockStatement(Statements: [], Location: loc);

        if (hoisted.Count == 0)
        {
            return result;
        }

        hoisted.Add(item: result);
        return new BlockStatement(Statements: hoisted, Location: loc);
    }

    /// <summary>
    /// Determines whether a carrier's <c>else</c> arm is narrowed to the inner type — i.e. ALL non-T
    /// alternatives are covered by prior clauses: the error arm (<c>is Crashables</c>, a
    /// <see cref="CrashablePattern"/> by now) .
    /// </summary>
    private static bool DetermineElseNarrowed(List<WhenClause> loweredClauses, TypeSymbol? subjectType)
    {
        if (IsCheck(type: subjectType) && subjectType!.TypeArguments?.Count > 0)
        {
            // A Check is its value or the reason it is absent, so the error arm covers every other case.
            return loweredClauses.Any(predicate: c => c.Pattern is CrashablePattern);
        }

        if (IsMaybeRecord(type: subjectType) || IsMaybeEntity(type: subjectType))
        {
            return loweredClauses.Any(predicate: c =>
                c.Pattern is NonePattern || c.Pattern is TypePattern { Type.Name: "None" });
        }

        return false;
    }

    /// <summary>
    /// Builds the if/else chain for a subject <c>when</c> via right-fold (last clause to first).
    /// An always-matching clause (null condition) becomes the final else and discards any chain
    /// built from subsequent unreachable clauses.
    /// </summary>
    private Statement? BuildWhenIfChain(List<WhenClause> loweredClauses, Expression subject,
        TypeSymbol? subjectType, bool isElseNarrowed, SourceLocation loc)
    {
        Statement? chain = null;
        for (int i = loweredClauses.Count - 1; i >= 0; i--)
        {
            WhenClause clause = loweredClauses[index: i];

            // GuardPattern: materialise the inner binding BEFORE testing the guard, so a guard that
            // references the binding (`is T n and n > 0`) sees it. Both an inner-pattern mismatch and
            // a failed guard fall through to the same next-clause `chain`. A flat `(inner and guard)`
            // condition would instead evaluate the guard before the binding is in scope.
            if (clause.Pattern is GuardPattern gp)
            {
                (Expression? innerCond, Statement? innerBinding) = GetPatternCondition(
                    pattern: gp.InnerPattern,
                    subject: subject,
                    subjectType: subjectType,
                    isElseNarrowed: isElseNarrowed);
                if (innerCond is LiteralExpression { Value: false })
                {
                    continue;
                }

                Statement guardIf = new IfStatement(Condition: gp.Guard,
                    ThenStatement: clause.Body,
                    ElseStatement: chain,
                    Location: loc);
                Statement innerThen =
                    PrependBinding(binding: innerBinding, body: guardIf, loc: loc);

                chain = innerCond == null
                    ? innerThen
                    : new IfStatement(Condition: innerCond,
                        ThenStatement: innerThen,
                        ElseStatement: chain,
                        Location: loc);
                continue;
            }

            (Expression? cond, Statement? binding) = GetPatternCondition(pattern: clause.Pattern,
                subject: subject,
                subjectType: subjectType,
                isElseNarrowed: isElseNarrowed);

            // A clause decided at build time never to match (`is S64 as n` in a body made for `Pt`) is left out: its
            // body reads a binding that is never made.
            if (cond is LiteralExpression { Value: false })
            {
                continue;
            }

            Statement body = PrependBinding(binding: binding, body: clause.Body, loc: loc);

            if (cond == null)
            {
                // Always-matching clause: becomes the unconditional else.
                chain = body;
            }
            else
            {
                chain = new IfStatement(Condition: cond,
                    ThenStatement: body,
                    ElseStatement: chain,
                    Location: loc);
            }
        }

        return chain;
    }

    /// <summary>
    /// Prepends a pattern's binding statement(s) to a branch body so they share its scope.
    /// A multi-binding <see cref="BlockStatement"/> (from destructuring) is flattened in.
    /// Returns <paramref name="body"/> unchanged when there is no binding.
    /// </summary>
    private static Statement PrependBinding(Statement? binding, Statement body, SourceLocation loc)
    {
        if (binding == null)
        {
            return body;
        }

        TypeBindingReferences(binding: binding, body: body);

        if (binding is BlockStatement multiBindBlock)
        {
            var stmts = new List<Statement>(capacity: multiBindBlock.Statements.Count + 1);
            stmts.AddRange(collection: multiBindBlock.Statements);
            stmts.Add(item: body);
            return new BlockStatement(Statements: stmts, Location: loc);
        }

        return new BlockStatement(Statements: [binding, body], Location: loc);
    }

    // -----------------------------------------------------------------------------

    /// <summary>
    /// Lowers a subject-less <c>when</c> (each arm is an <see cref="ExpressionPattern"/> bool guard
    /// or an <see cref="ElsePattern"/>) into an if/else chain.
    /// </summary>
    private static Statement LowerSubjectlessWhen(List<WhenClause> loweredClauses,
        SourceLocation loc)
    {
        // Build if/else chain via right-fold (last clause first).
        Statement? chain = null;
        for (int i = loweredClauses.Count - 1; i >= 0; i--)
        {
            WhenClause clause = loweredClauses[index: i];
            Statement body = clause.Body;
            chain = clause.Pattern switch
            {
                ElsePattern or WildcardPattern =>
                    // Always-matching: becomes the unconditional else.
                    body,
                ExpressionPattern ep => new IfStatement(Condition: ep.Expression,
                    ThenStatement: body,
                    ElseStatement: chain,
                    Location: loc),
                _ => throw new InvalidOperationException(
                    message:
                    $"Unexpected pattern type '{clause.Pattern.GetType().Name}' in subject-less when. " +
                    "Only ElsePattern, WildcardPattern, and ExpressionPattern are valid in subject-less when clauses.")
            };
        }

        return chain ?? new BlockStatement(Statements: [], Location: loc);
    }

    /// <summary>
    /// Returns whether is lowerable applies in the current builder context.
    /// </summary>
    private static bool IsLowerable(WhenStatement when, TypeSymbol? subjectType)
    {
        return when.Clauses.All(predicate: c => IsLowerablePattern(pattern: c.Pattern,
            subjectType: subjectType));
    }

    /// <summary>
    /// Returns whether is lowerable pattern applies in the current builder context.
    /// </summary>
    private static bool IsLowerablePattern(Pattern pattern, TypeSymbol? subjectType)
    {
        return pattern switch
        {
            WildcardPattern => true,
            LiteralPattern => true,
            IdentifierPattern => true,
            ExpressionPattern => true,
            ComparisonPattern => true,

            // ElsePattern with binding on Check, Optional[T entity], or Optional[T record]: lowerable.
            ElsePattern ep => !ep.VariableName.HasValue() || IsCheck(type: subjectType) ||
                              IsMaybeEntity(type: subjectType) || IsMaybeRecord(type: subjectType) ||
                              ep.RemainingType != null,

            NonePattern => IsMaybeRecord(type: subjectType) || IsMaybeEntity(type: subjectType) ||
                           IsCheck(type: subjectType),

            // Optional[T record] TypePattern: lowerable (uses bool present field, if/else is optimal)
            TypePattern when IsMaybeRecord(type: subjectType) => true,

            // Optional[T entity] TypePattern: lowerable (null-ptr check via is_none())
            TypePattern when IsMaybeEntity(type: subjectType) => true,

            // Check and user variant TypePatterns: lowerable -> condition is type_id == constant.
            TypePattern when IsCheck(type: subjectType) || subjectType is VariantTypeSymbol
                => true,

            // A stored value of a protocol: its type hash is the type's.
            TypePattern when StoredProtocolSubject(subjectType: subjectType) != null => true,

            // User choice `is CASE`: lowerable to a discriminant identity compare (subject `is` case value),
            // but only when the case name resolves — an unknown case is left for codegen (br failLabel).
            TypePattern choiceTp when subjectType is ChoiceTypeSymbol choiceCti =>
                choiceCti.Cases.Any(predicate: c =>
                    c.Name == LastNameSegment(name: choiceTp.Type.Name)),

            // Entity `is T`: RV entities have no subtyping, so it is BUILDTIME-decidable (same concrete
            // type = always match, different = never) — lowerable to a constant condition + optional binding.
            TypePattern when subjectType is EntityTypeSymbol => true,

            // Any other concrete type (`when x is S64 as n` in a body made for `S64` from `x: Unknown`): decided at
            // build time the same way.
            TypePattern when IsBuildtimeTypeSubject(subjectType: subjectType) => true,

            // The single un-fanned `is Crashable` arm on a carrier (CrashableExpansionPass no longer fans it
            // per-type; it rewrites the arm body to CrashableDispatchExpression and keeps ONE CrashablePattern).
            // Lowerable -> condition is `type_id != 0 && type_id != <T>.type_id()` (i.e. "holds an error").
            CrashablePattern when IsCheck(type: subjectType) => true,

            // `isnot T`: lowerable wherever `is T` is (the condition is its negation).
            NegatedTypePattern neg => IsLowerablePattern(pattern: AsTypePattern(negated: neg), subjectType: subjectType),

            // A tuple pattern (`(0, y) => …`) matches the tuple's members by position.
            DestructuringPattern tuplePattern when subjectType is TupleTypeSymbol tupleType =>
                AreTupleBindingsLowerable(bindings: tuplePattern.Bindings, tuple: tupleType),

            DestructuringPattern dp when subjectType is RecordTypeSymbol or EntityTypeSymbol &&
                                         AreDestructuringBindingsLowerable(bindings: dp.Bindings,
                                             subjectType: subjectType) => true,

            TypeDestructuringPattern tdp when subjectType is RecordTypeSymbol or EntityTypeSymbol &&
                                              AreDestructuringBindingsLowerable(
                                                  bindings: tdp.Bindings,
                                                  subjectType: subjectType) => true,

            GuardPattern gp => IsLowerablePattern(pattern: gp.InnerPattern,
                subjectType: subjectType),

            _ => false
        };
    }

    // -----------------------------------------------------------------------------

    /// <summary>
    /// Returns the if-condition expression and optional binding statement for a lowerable pattern.
    /// A <c>null</c> condition means the pattern always matches (becomes the final <c>else</c>).
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetPatternCondition(Pattern pattern,
        Expression subject, TypeSymbol? subjectType, bool isElseNarrowed = false)
    {
        SourceLocation loc = pattern.Location;
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");

        switch (pattern)
        {
            case WildcardPattern:
                return (null, null);

            case LiteralPattern lit:
            {
                // Literal lowering has already run, so a literal this arm makes for a type that has no scalar form
                // (an `Int`, a `Char`) is lowered here.
                _literals ??= new LiteralLoweringPass(ctx: ctx);
                Expression value = _literals.VisitExpression(expr: new LiteralExpression(Value: lit.Value,
                    LiteralType: lit.LiteralType,
                    Location: loc) { ResolvedType = subject.ResolvedType });
                var cond = new BinaryExpression(Left: subject,
                    Operator: BinaryOperator.Equal,
                    Right: value,
                    Location: loc) { ResolvedType = boolType };
                return (cond, null);
            }

            case IdentifierPattern id:
                // Always matches; bind the subject to the identifier name.
                return (null, MakeBinding(name: id.Name, value: subject, loc: id.Location));

            case ExpressionPattern ep:
                // Boolean expression -> subject is not referenced.
                return (ep.Expression, null);

            case ComparisonPattern cmp:
            {
                // `== a, b, c`: equal to any of them, the comparisons joined with `or` in order.
                Expression? cond = null;
                foreach (Expression value in cmp.AllValues)
                {
                    var one = new BinaryExpression(
                        Left: subject,
                        Operator: TokenTypeToBinaryOp(op: cmp.Operator),
                        Right: value,
                        Location: loc) { ResolvedType = boolType };
                    cond = cond == null
                        ? one
                        : new BinaryExpression(Left: cond, Operator: BinaryOperator.Or, Right: one, Location: loc)
                            { ResolvedType = boolType };
                }

                return (cond!, null);
            }

            case ElsePattern ep:
            {
                (Expression? elseCond, Statement? elseBinding) = GetElsePatternCondition(ep: ep,
                    subject: subject,
                    subjectType: subjectType,
                    isElseNarrowed: isElseNarrowed,
                    loc: loc);
                if (ep.MovesPayloadOut && elseBinding != null && IsCheck(type: subjectType))
                {
                    TypeSymbol? u64 = ctx.Registry.LookupType(name: "U64");
                    var clearTag = new AssignmentStatement(
                        Target: new TagOfExpression(Value: subject, Location: loc) { ResolvedType = u64 },
                        Value: new LiteralExpression(Value: 0UL, LiteralType: TokenType.U64Literal, Location: loc)
                        {
                            ResolvedType = u64
                        },
                        Location: loc);
                    elseBinding = new BlockStatement(Statements: [elseBinding, clearTag], Location: loc);
                }

                return (elseCond, elseBinding);
            }

            case GuardPattern gp:
            {
                (Expression? innerCond, Statement? innerBinding) =
                    GetPatternCondition(pattern: gp.InnerPattern,
                        subject: subject,
                        subjectType: subjectType);

                // Combine inner condition with guard: (inner AND guard), or just guard.
                Expression guardCond = innerCond != null
                    ? new BinaryExpression(Left: innerCond,
                        Operator: BinaryOperator.And,
                        Right: gp.Guard,
                        Location: loc) { ResolvedType = boolType }
                    : gp.Guard;

                return (guardCond, innerBinding);
            }

            // -----------------------------------------------------------------------------

            case NonePattern when IsCheck(type: subjectType):
                // Check carrier: absent is `type_id == 0` (mirrors the TypePattern("None")
                // path in GetResultLookupTypePatternCondition). A check/lookup composition's
                // BuildCarrierPropagationWhen emits a raw NonePattern (not TypePattern) for an
                // inner call whose best-available variant is lookup, so this arm must lower too.
                return (MakeTypeIdIsZero(subject: subject,
                    loc: loc,
                    boolType: boolType,
                    u64Type: ctx.Registry.LookupType(name: "U64")), null);

            case NonePattern:
                // Optional[T] (both entity and record T): use the present flag. Bound T is
                // record-shaped (pointer slot), so the entity-vs-record split collapses at
                // the carrier level.
                return (MakeNotPresent(subject: subject, loc: loc, boolType: boolType), null);

            case TypePattern tp
                when IsMaybeRecord(type: subjectType) || IsMaybeEntity(type: subjectType):
                return GetMaybeTypePatternCondition(tp: tp,
                    subject: subject,
                    subjectType: subjectType,
                    loc: loc,
                    boolType: boolType);

            case NegatedTypePattern negType:
            {
                // `isnot T` matches exactly when `is T` does not; it binds nothing.
                (Expression? positive, _) = GetPatternCondition(pattern: AsTypePattern(negated: negType),
                    subject: subject,
                    subjectType: subjectType);
                Expression negated = positive != null
                    ? new UnaryExpression(Operator: UnaryOperator.Not, Operand: positive, Location: loc)
                    {
                        ResolvedType = boolType
                    }
                    : new LiteralExpression(Value: false, LiteralType: TokenType.False, Location: loc)
                    {
                        ResolvedType = boolType
                    };
                return (negated, null);
            }

            case VariantPattern:
                throw new InvalidOperationException(
                    message:
                    "VariantPattern reached PatternLoweringPass -> this pattern type is no longer " +
                    "generated by the parser (use TypePattern / NegatedTypePattern instead).");

            case CrashablePattern cp when IsCheck(type: subjectType):
                return GetCrashableArmCondition(subject: subject,
                    bindName: cp.VariableName,
                    loc: loc,
                    boolType: boolType);

            case CrashablePattern:
                throw new InvalidOperationException(
                    message:
                    "CrashablePattern reached PatternLoweringPass on a non-carrier subject -> only a " +
                    "Check carrier's `is Crashable` arm is expected here.");

            case TypePattern tp
                when IsCheck(type: subjectType) || subjectType is VariantTypeSymbol:
                return GetResultLookupTypePatternCondition(tp: tp,
                    subject: subject,
                    loc: loc,
                    boolType: boolType);

            case TypePattern tp when StoredProtocolSubject(subjectType: subjectType) is { } stored:
                return GetStoredProtocolTypePatternCondition(tp: tp, subject: subject, subjectType: subjectType!,
                    stored: stored, loc: loc, boolType: boolType);

            case TypePattern tp when subjectType is ChoiceTypeSymbol choiceSubj:
                return GetChoiceTypePatternCondition(tp: tp,
                    subject: subject,
                    choiceSubj: choiceSubj,
                    loc: loc,
                    boolType: boolType);

            case TypePattern tp when subjectType is EntityTypeSymbol || IsBuildtimeTypeSubject(subjectType: subjectType):
                return GetEntityTypePatternCondition(tp: tp,
                    subject: subject,
                    subjectType: subjectType,
                    loc: loc,
                    boolType: boolType);

            // -----------------------------------------------------------------------------

            case DestructuringPattern tuplePattern when subjectType is TupleTypeSymbol tupleType:
                return GetTupleCondition(bindings: tuplePattern.Bindings,
                    subject: subject,
                    tuple: tupleType,
                    loc: loc);

            case DestructuringPattern dp when subjectType is RecordTypeSymbol rec:
                return GetDestructuringCondition(bindings: dp.Bindings,
                    subject: subject,
                    memberVars: rec.MemberVariables,
                    loc: loc);

            case DestructuringPattern dp when subjectType is EntityTypeSymbol ent:
                return GetDestructuringCondition(bindings: dp.Bindings,
                    subject: subject,
                    memberVars: ent.MemberVariables,
                    loc: loc);

            case TypeDestructuringPattern tdp when subjectType is RecordTypeSymbol rec:
                return GetDestructuringCondition(bindings: tdp.Bindings,
                    subject: subject,
                    memberVars: rec.MemberVariables,
                    loc: loc);

            case TypeDestructuringPattern tdp when subjectType is EntityTypeSymbol ent:
                return GetDestructuringCondition(bindings: tdp.Bindings,
                    subject: subject,
                    memberVars: ent.MemberVariables,
                    loc: loc);

            default:
                throw new InvalidOperationException(
                    message:
                    $"Non-lowerable pattern type '{pattern.GetType().Name}' reached LowerPattern ??" +
                    "IsLowerable should have rejected this pattern before lowering.");
        }
    }

    /// <summary>
    /// Returns the (always-matching) condition and optional binding for an <see cref="ElsePattern"/>.
    /// Extracted from <see cref="GetPatternCondition"/>.
    /// </summary>
    private static (Expression? Cond, Statement? Binding) GetElsePatternCondition(ElsePattern ep,
        Expression subject, TypeSymbol? subjectType, bool isElseNarrowed,
        SourceLocation loc)
    {
        Statement? binding = null;
        TypeSymbol? rest = ep.RemainingType;
        bool restIsSubject = rest == null || subjectType == null || rest.FullName == subjectType.FullName;
        if (ep.VariableName != null && rest is { Name: "None" } && !restIsSubject)
        {
            // Only `None` is left: the name holds `none`, which the arm may still use (`show(e)` shows `None`).
            return (null, MakeBinding(name: ep.VariableName,
                value: new LiteralExpression(Value: null!, LiteralType: TokenType.NoneValue, Location: loc)
                {
                    ResolvedType = rest
                },
                loc: loc));
        }

        if (ep.VariableName != null && !restIsSubject && subjectType is VariantTypeSymbol &&
            !IsCheck(type: subjectType))
        {
            // A variant with one member type left: the name holds that member.
            binding = MakeBinding(name: ep.VariableName,
                value: MakeCarrierPayload(subject: subject, innerType: rest!, loc: loc),
                loc: loc);
        }
        else if (ep.VariableName != null && restIsSubject && ep.RemainingType != null)
        {
            binding = MakeBinding(name: ep.VariableName, value: subject, loc: loc);
        }
        else if (ep.VariableName != null)
        {
            Expression bindValue;
            if (IsMaybeRecord(type: subjectType) || IsMaybeEntity(type: subjectType))
            {
                // Optional[T] (record or entity): bind to inner .value field. Bound T is
                // record-shaped (pointer slot) so both branches read the same way.
                bindValue = MakeMemberAccess(subject: subject,
                    field: ValueFieldName,
                    fieldType: subjectType!.TypeArguments![index: 0],
                    loc: loc);
            }
            else if (IsCheck(type: subjectType) &&
                     subjectType!.TypeArguments?.Count > 0 &&
                     (isElseNarrowed || rest?.FullName == subjectType.TypeArguments[index: 0].FullName))
            {
                // Check: truly narrowed-to-T else arm -> extract payload.
                // Only when all non-T arms (None + all Crashable types) are handled.
                TypeSymbol innerType = subjectType.TypeArguments[index: 0];
                bindValue = MakeCarrierPayload(subject: subject, innerType: innerType, loc: loc);
            }
            else
            {
                bindValue = subject;
            }

            binding = MakeBinding(name: ep.VariableName, value: bindValue, loc: loc);
        }

        return (null, binding);
    }

    /// <summary>
    /// Returns the condition and optional binding for a <see cref="TypePattern"/> over a
    /// <c>Optional[T record]</c>/<c>Optional[T entity]</c> subject. Extracted from
    /// <see cref="GetPatternCondition"/>.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetMaybeTypePatternCondition(TypePattern tp,
        Expression subject, TypeSymbol? subjectType, SourceLocation loc,
        TypeSymbol? boolType)
    {
        // `is None` on Optional[T record] tests absence (`not present`); other TypePatterns
        // test presence. Parser emits `is None` as TypePattern with Type.Name == "None".
        TypeSymbol? innerType = subjectType!.TypeArguments![index: 0];
        TypeSymbol? armType = tp.Type.ResolvedType ?? ctx.Registry.LookupType(name: tp.Type.Name);
        if (tp.Type.Name != "None" && innerType is VariantTypeSymbol carried && armType != null &&
            armType.FullName != carried.FullName)
        {
            // `is Deposit` on a `Optional[Command]`: present, and the value holds a Deposit.
            Expression value = MakeMemberAccess(subject: subject, field: ValueFieldName, fieldType: carried, loc: loc);
            (Expression? armCond, Statement? armBinding) = GetResultLookupTypePatternCondition(tp: tp,
                subject: value,
                loc: loc,
                boolType: boolType);
            Expression present = MakePresentAccess(subject: subject, loc: loc);
            return (armCond == null
                ? present
                : new BinaryExpression(Left: present, Operator: BinaryOperator.And, Right: armCond, Location: loc)
                    { ResolvedType = boolType }, armBinding);
        }

        Expression cond = tp.Type.Name == "None"
            ? MakeNotPresent(subject: subject, loc: loc, boolType: boolType)
            : MakePresentAccess(subject: subject, loc: loc);
        Statement? binding = tp.VariableName != null
            ? MakeBinding(name: tp.VariableName,
                value: MakeMemberAccess(subject: subject,
                    field: ValueFieldName,
                    fieldType: innerType,
                    loc: loc),
                loc: loc)
            : null;
        return (cond, binding);
    }

    /// <summary>The positive <c>is T</c> pattern an <c>isnot T</c> negates (no binding).</summary>
    private static TypePattern AsTypePattern(NegatedTypePattern negated)
    {
        return new TypePattern(Type: negated.Type, VariableName: null, Bindings: null, Location: negated.Location);
    }

    // -----------------------------------------------------------------------------

    /// <summary>The last dot-separated segment of a (possibly qualified) name, e.g. "Color.RED" -> "RED".</summary>
    private static string LastNameSegment(string name)
    {
        int dot = name.LastIndexOf(value: '.');
        return dot >= 0
            ? name[(dot + 1)..]
            : name;
    }

    /// <summary>
    /// Lowers a user-choice <c>is CASE</c> <see cref="TypePattern"/> to a discriminant equality:
    /// reinterpret the choice to its underlying integer (S32) via <c>S32(from: subject)</c> and compare
    /// to the case's computed discriminant with <c>==</c>. OperatorLoweringPass (which runs AFTER this
    /// pass) lowers the <c>==</c> to <c>S32.eq</c> (icmp eq i32), so the <c>is</c> operator never reaches
    /// codegen. No binding (a choice case carries no payload).
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetChoiceTypePatternCondition(TypePattern tp,
        Expression subject, ChoiceTypeSymbol choiceSubj, SourceLocation loc,
        TypeSymbol? boolType)
    {
        string caseName = LastNameSegment(name: tp.Type.Name);
        ChoiceCaseInfo? matched =
            choiceSubj.Cases.FirstOrDefault(predicate: c => c.Name == caseName);
        // IsLowerablePattern only returns true when the case exists, so `matched` is non-null here.
        TypeSymbol? underlying = choiceSubj.UnderlyingType ?? ctx.Registry.LookupType(name: "S32");
        var reinterpret =
            new CreatorExpression(TypeName: underlying?.Name ?? "S32",
                TypeArguments: null,
                MemberVariables: [("from", subject)],
                Location: loc)
            {
                ResolvedType = underlying, LoweringKind = CallLoweringKind.TypeConstructor
            };
        var valueLit = new LiteralExpression(
            Value: matched!.ComputedValue,
            LiteralType: TokenType.S32Literal,
            Location: loc) { ResolvedType = underlying };
        var cond = new BinaryExpression(
            Left: reinterpret,
            Operator: BinaryOperator.Equal,
            Right: valueLit,
            Location: loc) { ResolvedType = boolType };
        return (cond, null);
    }

    /// <summary>
    /// Lowers an entity <c>is T</c> <see cref="TypePattern"/> to a BUILDTIME-constant condition: RV entities
    /// have no subtyping, so a concrete-entity subject `is` a concrete-entity target is statically known —
    /// same type always matches (null condition = the arm is unconditional; binds `is T name` to the subject),
    /// a different type never matches (a `false` literal). No runtime type test reaches codegen.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetEntityTypePatternCondition(TypePattern tp,
        Expression subject, TypeSymbol? subjectType, SourceLocation loc,
        TypeSymbol? boolType)
    {
        TypeSymbol? target = tp.Type.ResolvedType ?? ctx.Registry.LookupType(name: tp.Type.Name);
        // A Mielia entity is held through its handle: `is Hero` on a `Roamed[Hero]` is the same type.
        bool same = target != null && subjectType != null &&
                    Unroamed(type: subjectType).FullName == Unroamed(type: target).FullName;
        if (same)
        {
            // Always matches; bind `is T name` to the subject (already this exact type).
            Statement? binding = tp.VariableName is { } name
                ? MakeBinding(name: name, value: subject, loc: loc)
                : null;
            return WithTypePatternBindings(tp: tp,
                matched: (null, binding),
                payload: subject,
                payloadType: subjectType!,
                loc: loc,
                boolType: boolType);
        }

        // Different concrete entity — never matches.
        return (
            new LiteralExpression(Value: false, LiteralType: TokenType.False, Location: loc)
            {
                ResolvedType = boolType
            }, null);
    }

    /// <summary>
    /// Lowers a <c>TypePattern</c> over a Check/Variant carrier to a <c>type_id ==</c> test
    /// (plus the payload binding, if the pattern binds a name). Extracted from
    /// <see cref="GetPatternCondition"/>.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetResultLookupTypePatternCondition(
        TypePattern tp, Expression subject, SourceLocation loc,
        TypeSymbol? boolType)
    {
        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");
        TypeSymbol? targetType = tp.Type.ResolvedType ?? ctx.Registry.LookupType(name: tp.Type.Name);

        // `is NopeError e` on a Check: the error arm, then the caught error's own type.
        if (targetType is CrashableTypeSymbol crashable && IsCheck(type: subject.ResolvedType))
        {
            return GetCaughtCrashableCondition(subject: subject, crashable: crashable, bindName: tp.VariableName,
                loc: loc, boolType: boolType);
        }

        // `is None`  on Variant carriers tests type_id == 0.
        if (tp.Type.Name is "None")
        {
            return (MakeTypeIdIsZero(subject: subject,
                loc: loc,
                boolType: boolType,
                u64Type: u64Type), null);
        }

        // `is Deposit` on a `Check[Command]` (or a variant that holds `Command`): the subject holds a Command, and that
        // Command holds a Deposit. Tested one level at a time, so a type held deeper still is found the same way.
        if (targetType != null && (subject.ResolvedType as VariantTypeSymbol)?.HolderOf(type: targetType) is { } holder)
        {
            Expression held = MakeCarrierPayload(subject: subject, innerType: holder, loc: loc);
            Expression holdsHolder = new BinaryExpression(
                Left: MakeMemberAccess(subject: subject, field: TypeIdFieldName, fieldType: u64Type, loc: loc),
                Operator: BinaryOperator.Equal,
                Right: new LiteralExpression(Value: TypeIdHelper.ComputeTypeId(fullName: holder.FullName),
                    LiteralType: TokenType.U64Literal,
                    Location: loc) { ResolvedType = u64Type },
                Location: loc) { ResolvedType = boolType };
            (Expression? innerCond, Statement? innerBinding) = GetResultLookupTypePatternCondition(tp: tp,
                subject: held,
                loc: loc,
                boolType: boolType);
            return (innerCond == null
                ? holdsHolder
                : new BinaryExpression(Left: holdsHolder, Operator: BinaryOperator.And, Right: innerCond, Location: loc)
                    { ResolvedType = boolType }, innerBinding);
        }

        // Specific type: type_id == FNV-1a(type.FullName).
        // GENERIC PARAM (e.g. `is T` in Result[T].represent): a baked FNV("T") literal
        // would never match after monomorphization (success stores FNV of the concrete type).
        // The binding already substitutes correctly (CarrierPayloadExpression carries the
        // type), but a frozen literal does not. Emit `<T>.type_id()` instead — a type-memberRoutine
        // call GenericAstRewriter folds via the T->concrete substitution map
        // (TryFoldBsCallViaStringSubs) to ComputeTypeId(concrete.FullName), so the condition
        // matches the success state once instantiated.
        Expression typeIdRhs;
        if (targetType is GenericParameterTypeSymbol)
        {
            typeIdRhs = new CallExpression(
                Callee: new MemberExpression(
                    Object: new IdentifierExpression(Name: tp.Type.Name, Location: loc),
                    MemberName: TypeIdFieldName,
                    Location: loc),
                Arguments: [],
                Location: loc) { ResolvedType = u64Type };
        }
        else
        {
            string fullName = targetType?.FullName ?? tp.Type.Name;
            typeIdRhs = new LiteralExpression(
                Value: TypeIdHelper.ComputeTypeId(fullName: fullName),
                LiteralType: TokenType.U64Literal,
                Location: loc) { ResolvedType = u64Type };
        }

        Expression cond = new BinaryExpression(
            Left: MakeMemberAccess(subject: subject,
                field: TypeIdFieldName,
                fieldType: u64Type,
                loc: loc),
            Operator: BinaryOperator.Equal,
            Right: typeIdRhs,
            Location: loc) { ResolvedType = boolType };

        Statement? binding = null;
        if (tp.VariableName != null && targetType != null)
        {
            binding = MakeBinding(name: tp.VariableName,
                value: MakeCarrierPayload(subject: subject, innerType: targetType, loc: loc),
                loc: loc);
        }

        return targetType != null
            ? WithTypePatternBindings(tp: tp,
                matched: (cond, binding),
                payload: MakeCarrierPayload(subject: subject, innerType: targetType, loc: loc),
                payloadType: targetType,
                loc: loc,
                boolType: boolType)
            : (cond, binding);
    }

    /// <summary>
    /// Adds the destructuring of an <c>is T (a, b)</c> arm to the arm's own test and binding: each named member
    /// variable of the matched value is bound (<c>var a = payload.a</c>), and a nested pattern's test is joined
    /// after the type test, so it reads the payload only once the type is known to match.
    /// </summary>
    private (Expression? Cond, Statement? Binding) WithTypePatternBindings(TypePattern tp,
        (Expression? Cond, Statement? Binding) matched, Expression payload, TypeSymbol payloadType,
        SourceLocation loc, TypeSymbol? boolType)
    {
        List<MemberVariableInfo>? memberVars = payloadType switch
        {
            RecordTypeSymbol record => record.MemberVariables,
            EntityTypeSymbol entity => entity.MemberVariables,
            _ => null
        };
        if (tp.Bindings is not { Count: > 0 } bindings || memberVars == null)
        {
            return matched;
        }

        (Expression? fieldCond, Statement? fieldBinding) = GetDestructuringCondition(bindings: bindings,
            subject: payload,
            memberVars: memberVars,
            loc: loc);
        Expression? cond = CombineConditions(left: matched.Cond, right: fieldCond, loc: loc, boolType: boolType);
        Statement? binding = (matched.Binding, fieldBinding) switch
        {
            (null, var only) => only,
            (var only, null) => only,
            var (first, second) => new BlockStatement(Statements: [first!, second!], Location: loc)
        };
        return (cond, binding);
    }

    /// <summary>Builds <c>not subject.present</c> for Optional absence check.</summary>
    private UnaryExpression MakeNotPresent(Expression subject, SourceLocation loc,
        TypeSymbol? boolType)
    {
        return new UnaryExpression(Operator: UnaryOperator.Not,
            Operand: MakePresentAccess(subject: subject, loc: loc),
            Location: loc) { ResolvedType = boolType };
    }

    /// <summary>Builds <c>subject.present</c> member access (Bool).</summary>
    private MemberExpression MakePresentAccess(Expression subject, SourceLocation loc)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        return new MemberExpression(Object: subject,
            MemberName: Declaration.RuntimeContract.Carrier.PresentField,
            Location: loc) { ResolvedType = boolType };
    }

    /// <summary>
    /// Whether an <c>is T</c> on a subject of <paramref name="subjectType"/> is decided at build time, as for an entity:
    /// a concrete record, tuple, crashable, flags or routine value that is no carrier, variant, choice or stored value.
    /// Such a subject comes from a body made for one type (<c>x: Unknown</c> given an <c>S64</c>).
    /// </summary>
    private static bool IsBuildtimeTypeSubject(TypeSymbol? subjectType)
    {
        return subjectType is RecordTypeSymbol or TupleTypeSymbol or CrashableTypeSymbol or FlagsTypeSymbol or
                   RoutineTypeSymbol && !subjectType.IsGenericDefinition && !IsMaybeRecord(type: subjectType) &&
               !IsMaybeEntity(type: subjectType) && !IsCheck(type: subjectType) &&
               StoredProtocolSubject(subjectType: subjectType) == null;
    }

    /// <summary>The entity a Mielia handle (<c>Roamed[E]</c>) stands for, else the type itself.</summary>
    private static TypeSymbol Unroamed(TypeSymbol type)
    {
        return type is RecordTypeSymbol { GenericDefinition.Name: Declaration.RuntimeContract.Roamed, TypeArguments: [{ } inner] }
            ? inner
            : type;
    }

    /// <summary>The <c>Dispatched[P]</c> a <c>when</c> subject of <paramref name="subjectType"/> holds: itself, or the one
    /// a token is on (an element a <c>for</c> hands out).</summary>
    private static TypeSymbol? StoredProtocolSubject(TypeSymbol? subjectType)
    {
        if (TypeRegistry.DispatchedProtocol(type: subjectType) != null)
        {
            return subjectType;
        }

        return subjectType is RecordTypeSymbol
               {
                   GenericDefinition.Name: RuntimeContract.Modifying or RuntimeContract.Viewing, TypeArguments: [{ } held]
               } && TypeRegistry.DispatchedProtocol(type: held) != null
            ? held
            : null;
    }

    /// <summary>
    /// <c>is T as b</c> on a stored value of a protocol: the value's type hash is <c>T</c>'s, and <c>b</c> is read with
    /// the library routine for <c>T</c>'s kind at the value's address: a write token on a Revare entity, a copy of a
    /// record, one more holder of a Mielia entity's handle. The copy and the handle are <c>b</c>'s own and are torn
    /// down with it.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetStoredProtocolTypePatternCondition(TypePattern tp,
        Expression subject, TypeSymbol subjectType, TypeSymbol stored, SourceLocation loc, TypeSymbol? boolType)
    {
        // A token on the stored value is read where the value is.
        Expression value = subject;
        if (!ReferenceEquals(objA: subjectType, objB: stored) &&
            ctx.Registry.LookupMemberRoutine(type: subjectType, memberRoutineName: "read_in_place") is { } readInPlace)
        {
            value = new CallExpression(
                Callee: new MemberExpression(Object: subject, MemberName: "read_in_place", Location: loc)
                {
                    ResolvedType = subjectType
                },
                Arguments: [],
                Location: loc)
            {
                ResolvedRoutine = readInPlace,
                ResolvedType = stored,
                LoweringKind = CallLoweringKind.DirectMemberRoutine
            };
        }

        TypeSymbol armType = tp.Type.ResolvedType ?? ErrorTypeSymbol.Instance;
        TypeSymbol? u64 = ctx.Registry.LookupType(name: "U64");
        var cond = new BinaryExpression(
            Left: MakeMemberAccess(subject: value, field: RuntimeContract.Dispatch.TypeHash, fieldType: u64, loc: loc),
            Operator: BinaryOperator.Equal,
            Right: new LiteralExpression(Value: TypeRegistry.DispatchTypeHash(type: armType).ToString(),
                LiteralType: TokenType.U64Literal,
                Location: loc) { ResolvedType = u64 },
            Location: loc) { ResolvedType = boolType };
        if (tp.VariableName == null)
        {
            return (cond, null);
        }

        // In a copy of a routine written for any type, the analysis saw the subject as a value of the type parameter
        // and gave the name the entity's own type: the name is the entity read where the place keeps it.
        bool entityInPlace = armType is EntityTypeSymbol && tp.BoundType is EntityTypeSymbol;
        (string helper, TypeSymbol typeArgument) = armType switch
        {
            EntityTypeSymbol when entityInPlace => (RuntimeContract.Dispatch.EntityAt, armType),
            EntityTypeSymbol => (RuntimeContract.Dispatch.ModifyAt, armType),
            _ => (RuntimeContract.Dispatch.CopyOut, armType)
        };
        if (ctx.Registry.LookupDispatchHelper(name: helper) is not { } helperDef ||
            ctx.Registry.LookupType(name: "Addr") is not { } addr)
        {
            return (cond, null);
        }

        RoutineInfo read = ctx.Registry.GetOrCreateRoutineResolution(genericDef: helperDef, typeArguments: [typeArgument]);
        var call = new CallExpression(
            Callee: new IdentifierExpression(Name: helper, Location: loc) { ResolvedType = read.ReturnType },
            Arguments:
            [
                new NamedArgumentExpression(Name: "at",
                    Value: MakeMemberAccess(subject: value, field: RuntimeContract.Dispatch.Address, fieldType: addr,
                        loc: loc),
                    Location: loc) { ResolvedType = addr }
            ],
            Location: loc)
        {
            ResolvedRoutine = read,
            ResolvedType = read.ReturnType,
            LoweringKind = CallLoweringKind.DirectRoutine
        };
        TypeSymbol boundType = read.ReturnType ?? armType;
        var binding = new DeclarationStatement(
            Declaration: new VariableDeclaration(Name: tp.VariableName,
                Type: TypeInfoToExpr(type: boundType, loc: loc),
                Initializer: call,
                Visibility: VisibilityModifier.Secret,
                Location: loc) { IsPatternBinding = entityInPlace },
            Location: loc);
        return (cond, binding);
    }

    /// <summary>Builds a member-access expression with a known field type.</summary>
    private static MemberExpression MakeMemberAccess(Expression subject, string field,
        TypeSymbol? fieldType, SourceLocation loc)
    {
        return new MemberExpression(Object: subject, MemberName: field, Location: loc)
        {
            ResolvedType = fieldType
        };
    }

    /// <summary>
    /// Lowers a carrier's error arm (<c>is Crashables e</c>): the carrier's tag is the <c>Crashables</c> arm's, and
    /// <c>e</c> is the caught error read out of the arm (the carrier keeps owning it).
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetCrashableArmCondition(Expression subject, string? bindName,
        SourceLocation loc, TypeSymbol? boolType)
    {
        TypeSymbol crashables = CrashablesType;
        Statement? binding = bindName != null
            ? MakeBinding(name: bindName,
                value: MakeCarrierPayload(subject: subject, innerType: crashables, loc: loc),
                loc: loc)
            : null;
        return (MakeTagIs(subject: subject, typeId: TypeIdHelper.ComputeTypeId(fullName: crashables.FullName),
            loc: loc, boolType: boolType), binding);
    }

    /// <summary><c>subject.type_id == typeId</c>.</summary>
    private BinaryExpression MakeTagIs(Expression subject, ulong typeId, SourceLocation loc, TypeSymbol? boolType)
    {
        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");
        return new BinaryExpression(
            Left: MakeMemberAccess(subject: subject, field: TypeIdFieldName, fieldType: u64Type, loc: loc),
            Operator: BinaryOperator.Equal,
            Right: new LiteralExpression(Value: typeId, LiteralType: TokenType.U64Literal, Location: loc)
            {
                ResolvedType = u64Type
            },
            Location: loc) { ResolvedType = boolType };
    }

    /// <summary>
    /// <c>is NopeError e</c> straight on a <c>Check</c>: the carrier holds an error, and the error's type
    /// id (its <c>Crashables</c>' first field) is <c>NopeError</c>'s. <c>e</c> is the crashable the <c>Crashables</c> holds.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetCaughtCrashableCondition(Expression subject,
        CrashableTypeSymbol crashable, string? bindName, SourceLocation loc, TypeSymbol? boolType)
    {
        TypeSymbol? u64Type = ctx.Registry.LookupType(name: "U64");
        (Expression? holdsError, _) = GetCrashableArmCondition(subject: subject, bindName: null, loc: loc,
            boolType: boolType);
        var typeId = new CrashableDispatchExpression(
            Carrier: MakeCarrierPayload(subject: subject, innerType: CrashablesType, loc: loc),
            MemberName: Builder.Declaration.RuntimeContract.CrashTypeId,
            Location: loc) { ResolvedType = u64Type };
        var isThatType = new BinaryExpression(Left: typeId,
            Operator: BinaryOperator.Equal,
            Right: new LiteralExpression(Value: TypeIdHelper.ComputeTypeId(fullName: crashable.FullName),
                LiteralType: TokenType.U64Literal,
                Location: loc) { ResolvedType = u64Type },
            Location: loc) { ResolvedType = boolType };
        Expression cond = new BinaryExpression(Left: holdsError!,
            Operator: BinaryOperator.And,
            Right: isThatType,
            Location: loc) { ResolvedType = boolType };
        Statement? binding = bindName != null
            ? MakeBinding(name: bindName, value: MakeCarrierPayload(subject: subject, innerType: crashable, loc: loc),
                loc: loc)
            : null;
        return (cond, binding);
    }

    private TypeSymbol CrashablesType =>
        ctx.Registry.LookupType(name: Builder.Declaration.RuntimeContract.Crashables) ??
        throw new InvalidOperationException(message: "System.Crashables is not registered.");

    /// <summary>Builds <c>subject.type_id == 0_u64</c> for a None/absent check on Check.</summary>
    private static BinaryExpression MakeTypeIdIsZero(Expression subject, SourceLocation loc,
        TypeSymbol? boolType, TypeSymbol? u64Type)
    {
        MemberExpression typeIdAccess = MakeMemberAccess(subject: subject,
            field: TypeIdFieldName,
            fieldType: u64Type,
            loc: loc);
        var zero =
            new LiteralExpression(Value: 0UL, LiteralType: TokenType.U64Literal, Location: loc)
            {
                ResolvedType = u64Type
            };
        return new BinaryExpression(Left: typeIdAccess,
            Operator: BinaryOperator.Equal,
            Right: zero,
            Location: loc) { ResolvedType = boolType };
    }

    /// <summary>
    /// Builds a <see cref="CarrierPayloadExpression"/> that extracts the inner value
    /// from the carrier's <c>data_address</c> field cast to <paramref name="innerType"/>.
    /// </summary>
    private static CarrierPayloadExpression MakeCarrierPayload(Expression subject,
        TypeSymbol innerType, SourceLocation loc)
    {
        return new CarrierPayloadExpression(Carrier: subject,
            ConcreteType: TypeInfoToExpr(type: innerType, loc: loc),
            Location: loc) { ResolvedType = innerType };
    }

    /// <summary>
    /// Lowers a named destructuring pattern applied to a record/entity subject to a (condition, binding)
    /// pair. A SIMPLE binding (<c>y: name</c>) always matches and binds <c>var name = subject.field</c>.
    /// A NESTED binding (<c>y: SubPattern</c>) recurses: the field access becomes the sub-pattern's
    /// subject, its condition is AND-combined into the total, and its bindings are appended. Field access
    /// is a pure GEP+load, so re-evaluating it across a nested pattern's condition+binding is side-effect-free.
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetDestructuringCondition(
        List<DestructuringBinding> bindings, Expression subject,
        List<MemberVariableInfo> memberVars, SourceLocation loc)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        Expression? cond = null;
        var stmts = new List<Statement>(capacity: bindings.Count);
        foreach (DestructuringBinding b in bindings)
        {
            if (b.MemberVariableName == null)
            {
                continue;
            }

            MemberVariableInfo? member =
                memberVars.FirstOrDefault(predicate: m => m.Name == b.MemberVariableName);
            if (member == null)
            {
                continue;
            }

            Expression fieldAccess = MakeMemberAccess(subject: subject,
                field: b.MemberVariableName,
                fieldType: member.Type,
                loc: loc);

            if (b.NestedPattern is { } nested)
            {
                (Expression? subCond, Statement? subBinding) = GetPatternCondition(pattern: nested,
                    subject: fieldAccess,
                    subjectType: member.Type);
                cond = CombineConditions(left: cond,
                    right: subCond,
                    loc: loc,
                    boolType: boolType);
                if (subBinding != null)
                {
                    stmts.Add(item: subBinding);
                }
            }
            else if (b.BindingName != null)
            {
                stmts.Add(item: MakeBinding(name: b.BindingName, value: fieldAccess, loc: loc));
            }
        }

        Statement? binding = stmts.Count switch
        {
            0 => null,
            1 => stmts[index: 0],
            _ => new BlockStatement(Statements: stmts, Location: loc)
        };
        return (cond, binding);
    }

    /// <summary>
    /// AND-combines two nullable conditions: when <paramref name="left"/> is null, returns
    /// <paramref name="right"/> unchanged; otherwise wraps both in a <see cref="BinaryExpression"/>.
    /// </summary>
    private static Expression? CombineConditions(Expression? left, Expression? right,
        SourceLocation loc, TypeSymbol? boolType)
    {
        if (right == null)
        {
            return left;
        }

        if (left == null)
        {
            return right;
        }

        return new BinaryExpression(Left: left,
            Operator: BinaryOperator.And,
            Right: right,
            Location: loc) { ResolvedType = boolType };
    }

    // -----------------------------------------------------------------------------

    /// <summary>
    /// Returns the generic base name of a type (e.g., "Optional" for <c>Optional[S64]</c>).
    /// Returns the type's own name if it is not a resolved generic.
    /// </summary>
    private static string GetCarrierBaseName(TypeSymbol type)
    {
        if (type is RecordTypeSymbol { GenericDefinition: not null } r)
        {
            return r.GenericDefinition.Name;
        }

        if (type is EntityTypeSymbol { GenericDefinition: not null } e)
        {
            return e.GenericDefinition.Name;
        }

        return type.Name;
    }

    /// <summary>
    /// Returns true if <paramref name="type"/> is <c>Optional[T]</c> where T is a record/value type
    /// (the two-field variant with an accessible <c>present</c> and <c>value</c> field).
    /// Entity-T Optional has no <c>present</c> field and is not lowerable here.
    /// </summary>
    private static bool IsMaybeRecord(TypeSymbol? type)
    {
        if (type == null)
        {
            return false;
        }

        if (GetCarrierBaseName(type: type) != "Optional")
        {
            return false;
        }

        if (type.TypeArguments is not { Count: > 0 })
        {
            return false;
        }

        // Entity-T Optional only has `value: Hijacked[T]`, no `present` field.
        return type.TypeArguments[index: 0] is not EntityTypeSymbol;
    }

    /// <summary>
    /// Returns true if <paramref name="type"/> is <c>Optional[T]</c> where T is an entity type
    /// (the single-field variant with only a <c>Hijacked[T]</c> value field -> no <c>present</c>).
    /// </summary>
    private static bool IsMaybeEntity(TypeSymbol? type)
    {
        if (type == null)
        {
            return false;
        }

        if (GetCarrierBaseName(type: type) != "Optional")
        {
            return false;
        }

        if (type.TypeArguments is not { Count: > 0 })
        {
            return false;
        }

        return type.TypeArguments[index: 0] is EntityTypeSymbol;
    }

    /// <summary>Returns true if the type is <c>Check[T]</c>.</summary>
    private static bool IsCheck(TypeSymbol? type)
    {
        if (type == null)
        {
            return false;
        }

        string baseName = GetCarrierBaseName(type: type);
        return baseName is "Check";
    }

    /// <summary>
    /// Returns true when every named binding is lowerable: a SIMPLE binding (member name + alias, no nested
    /// pattern) always is; a NESTED binding is lowerable when its sub-pattern is lowerable on the member's
    /// type (recursively). Positional bindings (no member name) are left for codegen.
    /// </summary>
    /// <summary>
    /// Whether a tuple pattern lowers: one element per tuple member, each a binding, <c>_</c> or a lowerable
    /// pattern on that member.
    /// </summary>
    private static bool AreTupleBindingsLowerable(List<DestructuringBinding> bindings, TupleTypeSymbol tuple)
    {
        if (bindings.Count != tuple.ElementTypes.Count)
        {
            return false;
        }

        for (int i = 0; i < bindings.Count; i++)
        {
            DestructuringBinding binding = bindings[index: i];
            if (binding.NestedPattern != null &&
                !IsLowerablePattern(pattern: binding.NestedPattern, subjectType: tuple.ElementTypes[index: i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The condition and bindings of a tuple pattern: each element tests or binds the tuple member at its
    /// position (<c>item0</c>, <c>item1</c>, …).
    /// </summary>
    private (Expression? Cond, Statement? Binding) GetTupleCondition(List<DestructuringBinding> bindings,
        Expression subject, TupleTypeSymbol tuple, SourceLocation loc)
    {
        TypeSymbol? boolType = ctx.Registry.LookupType(name: "Bool");
        Expression? cond = null;
        var stmts = new List<Statement>(capacity: bindings.Count);
        for (int i = 0; i < bindings.Count; i++)
        {
            DestructuringBinding b = bindings[index: i];
            TypeSymbol elementType = tuple.ElementTypes[index: i];
            Expression element = MakeMemberAccess(subject: subject, field: $"item{i}", fieldType: elementType, loc: loc);
            if (b.NestedPattern is { } nested)
            {
                (Expression? subCond, Statement? subBinding) = GetPatternCondition(pattern: nested,
                    subject: element,
                    subjectType: elementType);
                cond = CombineConditions(left: cond, right: subCond, loc: loc, boolType: boolType);
                if (subBinding != null)
                {
                    stmts.Add(item: subBinding);
                }
            }
            else if (b.BindingName is { } name && name != "_")
            {
                stmts.Add(item: MakeBinding(name: name, value: element, loc: loc));
            }
        }

        Statement? binding = stmts.Count switch
        {
            0 => null,
            1 => stmts[index: 0],
            _ => new BlockStatement(Statements: stmts, Location: loc)
        };
        return (cond, binding);
    }

    private static bool AreDestructuringBindingsLowerable(List<DestructuringBinding> bindings,
        TypeSymbol? subjectType)
    {
        List<MemberVariableInfo>? memberVars = subjectType switch
        {
            RecordTypeSymbol r => r.MemberVariables,
            EntityTypeSymbol e => e.MemberVariables,
            _ => null
        };
        if (memberVars == null)
        {
            return false;
        }

        return bindings.All(predicate: b =>
        {
            if (b.MemberVariableName == null)
            {
                return false; // positional — not lowered here
            }

            if (b.NestedPattern == null)
            {
                return b.BindingName != null; // simple field -> name binding
            }

            MemberVariableInfo? member =
                memberVars.FirstOrDefault(predicate: m => m.Name == b.MemberVariableName);
            return member != null &&
                   IsLowerablePattern(pattern: b.NestedPattern, subjectType: member.Type);
        });
    }

    /// <summary>
    /// Gives each reference to a binding declared in <paramref name="binding"/> that has no type in
    /// <paramref name="body"/> the bound value's type. A generic template analyzed before its subject was
    /// concrete (a <c>for</c> over a protocol-typed <c>me</c>) leaves those references untyped, and the
    /// bound value is concrete once the body is monomorphized. Also used for the loop variable an inlined
    /// iterator step binds (IteratorInlineLoweringPass).
    /// </summary>
    internal static void TypeBindingReferences(Statement binding, Statement body)
    {
        var bound = new Dictionary<string, TypeSymbol>(comparer: StringComparer.Ordinal);
        AstWalker.Walk(root: binding,
            visit: node =>
            {
                if (node is VariableDeclaration { Initializer.ResolvedType: { } type } declaration &&
                    type is not (ErrorTypeSymbol or GenericParameterTypeSymbol) &&
                    !TypeContainsGenericParameter(type: type))
                {
                    bound[key: declaration.Name] = type;
                }
            });
        if (bound.Count == 0)
        {
            return;
        }

        AstWalker.Walk(root: body,
            visit: node =>
            {
                if (node is IdentifierExpression { ResolvedType: null or ErrorTypeSymbol } reference &&
                    bound.TryGetValue(key: reference.Name, value: out TypeSymbol? type))
                {
                    reference.ResolvedType = type;
                }
            });
    }

    // -----------------------------------------------------------------------------

    /// <summary>
    /// Builds the make binding used by later builder work.
    /// </summary>
    private static DeclarationStatement MakeBinding(string name, Expression value,
        SourceLocation loc)
    {
        TypeSymbol? type = value.ResolvedType;
        // Emit NO declared type when the resolved type still carries a generic parameter (e.g. an
        // else-var bound to a `PQEntry[TPriority, TElement]` field inside a generic-def body). Such an
        // annotation cannot survive standalone: TypeInfoToExpr must null its ResolvedType (the
        // completeness guard forbids freezing an unsubstituted parameter) and rebuild it from the param
        // NAME. Monomorphization then substitutes only the NAME (via a string-only rewrite path that has
        // no TypeSubs), leaving the ResolvedType null — and codegen cannot re-resolve a bare/qualified
        // name string, so the whole generic instance collapses back to its bare generic-def and trips the
        // "generic-definition reached GetLlvmType" guard. The initializer already carries the fully
        // substituted concrete type post-monomorphization, so leave Type null and let codegen infer it.
        bool annotate = type != null && !TypeContainsGenericParameter(type: type);
        var decl = new VariableDeclaration(Name: name,
            Type: annotate
                ? TypeInfoToExpr(type: type!, loc: loc)
                : null,
            Initializer: value,
            Visibility: VisibilityModifier.Secret,
            Location: loc) { IsPatternBinding = true };
        return new DeclarationStatement(Declaration: decl, Location: loc);
    }

    /// <summary>
    /// Performs the add temp var step for this builder phase.
    /// </summary>
    private static void AddTempVar(List<Statement> hoisted, string name, TypeSymbol? typeHint,
        Expression initializer, SourceLocation loc, bool owesTeardown = false, bool readsHeldValue = false)
    {
        var decl = new VariableDeclaration(Name: name,
            Type: typeHint != null
                ? TypeInfoToExpr(type: typeHint, loc: loc)
                : null,
            Initializer: initializer,
            Visibility: VisibilityModifier.Secret,
            Location: loc) { OwesTeardown = owesTeardown, ReadsHeldValue = readsHeldValue };
        hoisted.Add(item: new DeclarationStatement(Declaration: decl, Location: loc));
    }

    /// <summary>
    /// Converts a <see cref="TypeSymbol"/> back to a <see cref="TypeExpression"/> for use
    /// in synthetic variable type annotations.
    /// </summary>
    private static TypeExpression TypeInfoToExpr(TypeSymbol type, SourceLocation loc)
    {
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
        // bare name (which depended on the cross-module short-name scan — e.g. a synthesized
        // `var v: IOError = <payload>` for a `when e is IOError v` arm, IOError living in another module).
        // ONLY for a fully-concrete type: annotating an unsubstituted generic parameter would trip the
        // Track-C monomorphization-completeness guard (ResolvedType='T' reaching codegen).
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
    /// Maps a <see cref="TokenType"/> comparison operator (as used in
    /// <see cref="ComparisonPattern"/>) to the corresponding <see cref="BinaryOperator"/>.
    /// </summary>
    private static BinaryOperator TokenTypeToBinaryOp(TokenType op)
    {
        return op switch
        {
            TokenType.Equal => BinaryOperator.Equal,
            TokenType.NotEqual => BinaryOperator.NotEqual,
            TokenType.Less => BinaryOperator.Less,
            TokenType.LessEqual => BinaryOperator.LessEqual,
            TokenType.Greater => BinaryOperator.Greater,
            TokenType.GreaterEqual => BinaryOperator.GreaterEqual,
            _ => BinaryOperator.Equal
        };
    }

    /// <summary>The name an error arm of a carrier binds the caught error to: <c>is Crashables e</c> or
    /// <c>is NopeError e</c>.</summary>
    private static string? CaughtErrorName(Pattern pattern)
    {
        return pattern switch
        {
            CrashablePattern { VariableName: { } name } => name,
            TypePattern { Type.ResolvedType: CrashableTypeSymbol, VariableName: { } name } => name,
            _ => null
        };
    }

    /// <summary>
    /// Rethrowing a carrier's caught error (<c>throw e</c> in a <c>check</c> variant, which returns it in
    /// the routine's own carrier) MOVES the error's object out: the return carries the <c>Crashables</c> read out of
    /// the carrier, and the carrier's tag is cleared first so its teardown does not free the object the returned
    /// carrier now holds.
    /// </summary>
    private sealed class RethrowMover(string errorName, Expression carrier, TypeSymbol crashables, TypeSymbol? u64)
        : AstRewriter
    {
        public override Statement VisitStatement(Statement stmt)
        {
            // The rethrow as VariantReturnLoweringPass leaves it: `return Carrier(Crashables: e)`.
            if (stmt is ReturnStatement
                {
                    Value: CreatorExpression
                    {
                        ResolvedType: RecordTypeSymbol
                        {
                            CarrierKind: TypeModel.Enums.CarrierKind.Check
                        },
                        MemberVariables: [(Builder.Declaration.RuntimeContract.Crashables, IdentifierExpression id)]
                    } creator
                } ret && id.Name == errorName)
            {
                return Moved(location: ret.Location, rethrow: moved => ret with
                {
                    Value = creator with { MemberVariables = [(Builder.Declaration.RuntimeContract.Crashables, moved)] }
                });
            }

            return base.VisitStatement(stmt: stmt);
        }

        protected override Statement VisitVariantReturn(VariantReturnStatement s)
        {
            return s is
                   {
                       SiteKind: VariantSiteKind.FromThrow,
                       VariantKind: Builder.Instantiation.ErrorHandlingVariantKind.Check,
                       Value: IdentifierExpression id
                   } && id.Name == errorName
                ? Moved(location: s.Location, rethrow: moved => s with { Value = moved })
                : s;
        }

        private BlockStatement Moved(SourceLocation location, Func<Expression, Statement> rethrow)
        {
            var clearTag = new AssignmentStatement(
                Target: new TagOfExpression(Value: carrier, Location: location) { ResolvedType = u64 },
                Value: new LiteralExpression(Value: 0UL, LiteralType: TokenType.U64Literal, Location: location)
                {
                    ResolvedType = u64
                },
                Location: location);
            Expression moved = MakeCarrierPayload(subject: carrier, innerType: crashables, loc: location);
            return new BlockStatement(Statements: [clearTag, rethrow(arg: moved)], Location: location);
        }
    }
}

/// <summary>Extension to check for a non-null, non-empty string in one expression.</summary>
static file class StringExt
{
    /// <summary>
    /// Returns whether has value applies in the current builder context.
    /// </summary>
    public static bool HasValue(this string? s)
    {
        return !string.IsNullOrEmpty(value: s);
    }
}
