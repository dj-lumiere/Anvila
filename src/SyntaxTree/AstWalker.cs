namespace SyntaxTree;

/// <summary>
/// Depth-first AST traversal utility. Replaces reflection-based walkers — every concrete
/// Statement, Expression, Declaration, Pattern, and auxiliary node has an explicit case
/// in <see cref="EnumerateChildren"/>. Adding a new AST node type without updating
/// EnumerateChildren means children of that node are silently skipped: keep this file
/// in sync with the records in Statements.cs, Expressions.cs, Expressions.Async.cs,
/// and Declarations.cs.
/// </summary>
public static class AstWalker
{
    /// <summary>
    /// Pre-order DFS: invokes <paramref name="visit"/> on <paramref name="root"/>, then on
    /// every descendant. Null roots are ignored. Walking is unconditional; if a visitor
    /// needs to stop recursion into a subtree, it should track state externally.
    /// </summary>
    public static void Walk(object? root, Action<object> visit)
    {
        if (root == null)
        {
            return;
        }

        visit(obj: root);
        IEnumerable<object> children = EnumerateChildren(node: root);
        // Most nodes give their children as an array. Indexing it makes no enumerator.
        if (children is object[] array)
        {
            for (int i = 0; i < array.Length; i++)
            {
                Walk(root: array[i], visit: visit);
            }

            return;
        }

        foreach (object child in children)
        {
            Walk(root: child, visit: visit);
        }
    }

    /// <summary>
    /// <see cref="Walk"/> over the code as written: a <c>try</c> / <c>check</c> that analysis already turned into a
    /// call is walked through the expression it was written over, not the call it became (which takes each name once
    /// and reaches the calls as written only through a routine of its own).
    /// </summary>
    public static void WalkWritten(object? root, Action<object> visit)
    {
        if (root == null)
        {
            return;
        }

        // A call written with type arguments (`grow[S64](o, value: y)`) is still its own node until a later lowering:
        // it is seen as the call it is bound to, and an element call (`fs[0]()`) as the call of the element.
        if (root is GenericMemberRoutineCallExpression { ElementCall: { } element })
        {
            WalkWritten(root: element, visit: visit);
            return;
        }

        if (root is GenericMemberRoutineCallExpression { ResolvedRoutine: { } routine } generic)
        {
            WalkWritten(root: AsCall(generic: generic, routine: routine), visit: visit);
            return;
        }

        visit(obj: root);
        IEnumerable<object> children = root is RecoveryExpression { Inner: var written }
            ? [written]
            : EnumerateChildren(node: root);
        foreach (object child in children)
        {
            WalkWritten(root: child, visit: visit);
        }
    }

    /// <summary>A call written with type arguments as the plain call it is bound to (its receiver and arguments are the
    /// written nodes themselves).</summary>
    public static CallExpression AsCall(GenericMemberRoutineCallExpression generic, TypeModel.Symbols.RoutineInfo routine)
    {
        Expression callee = generic.IsFree
            ? new IdentifierExpression(Name: generic.MemberRoutineName, Location: generic.Location)
            {
                ResolvedRoutine = routine
            }
            : new MemberExpression(Object: generic.Object, MemberName: generic.MemberRoutineName,
                Location: generic.Location);
        return new CallExpression(Callee: callee, Arguments: generic.Arguments, Location: generic.Location)
        {
            ResolvedRoutine = routine,
            ResolvedType = generic.ResolvedType
        };
    }

    /// <summary><see cref="WalkExpressions"/> over the code as written (see <see cref="WalkWritten"/>).</summary>
    public static void WalkWrittenExpressions(object? root, Action<Expression> visit)
    {
        WalkWritten(root: root,
            visit: n =>
            {
                if (n is Expression e)
                {
                    visit(obj: e);
                }
            });
    }

    /// <summary>The names a routine (or a body) binds: its parameters, its variables, the names its loops, its
    /// patterns, its access and `using` blocks and its `steal ... as` statements give.</summary>
    public static HashSet<string> BoundNames(object node)
    {
        var names = new HashSet<string>(comparer: StringComparer.Ordinal);
        Walk(root: node,
            visit: n =>
            {
                string? name = n switch
                {
                    Parameter parameter => parameter.Name,
                    VariableDeclaration variable => variable.Name,
                    ForStatement each => each.Variable,
                    CarriedValue carried => carried.Name,
                    TypePattern type => type.VariableName,
                    CrashablePattern crashable => crashable.VariableName,
                    ElsePattern other => other.VariableName,
                    SpliceTypePattern splice => splice.VariableName,
                    DestructuringBinding binding => binding.BindingName,
                    StealStatement steal => steal.Name,
                    UsingStatement usingBlock => usingBlock.Name,
                    AccessTarget target => target.Name,
                    _ => null
                };
                if (name != null)
                {
                    names.Add(item: name);
                }
            });
        return names;
    }

    /// <summary>
    /// Convenience overload that only invokes <paramref name="visit"/> on
    /// <see cref="Expression"/> nodes encountered during the walk.
    /// </summary>
    public static void WalkExpressions(object? root, Action<Expression> visit)
    {
        Walk(root: root,
            visit: n =>
            {
                if (n is Expression e)
                {
                    visit(obj: e);
                }
            });
    }

    /// <summary>
    /// Yields the immediate AST children of <paramref name="node"/>. Children include any
    /// Statement, Expression, Declaration, Pattern, or auxiliary record (WhenClause,
    /// Parameter, DestructuringBinding, etc.) reachable from one of <paramref name="node"/>'s
    /// constructor parameters. Non-AST data (strings, enums, primitives, type-system info)
    /// is not yielded.
    /// </summary>
    public static IEnumerable<object> EnumerateChildren(object node)
    {
        // Node types are disjoint across these categories, so at most one helper handles a given
        // node. Chained in the original declaration order (Program → Statements → Expressions →
        // Patterns → Declarations → Auxiliary) so the yielded child order is preserved exactly.
        return EnumerateProgramChildren(node: node) ?? EnumerateStatementChildren(node: node) ??
            EnumerateExpressionChildren(node: node) ?? EnumeratePatternChildren(node: node) ??
            EnumerateDeclarationChildren(node: node) ?? EnumerateAuxiliaryChildren(node: node) ??
            Enumerable.Empty<object>();
    }

    // -------- Program --------
    private static IEnumerable<object>? EnumerateProgramChildren(object node)
    {
        if (node is not Program p)
        {
            return null;
        }

        return ProgramChildren(p: p);
    }

    private static IEnumerable<object> ProgramChildren(Program p)
    {
        foreach (ISyntaxTreeNode d in p.Declarations)
        {
            yield return d;
        }
    }

    // -------- Statements --------
    private static IEnumerable<object>? EnumerateStatementChildren(object node)
    {
        return node switch
        {
            ExpressionStatement s => new object[]
            {
                s.Expression
            },
            DeclarationStatement s => new object[]
            {
                s.Declaration
            },
            AssignmentStatement s => new object[]
            {
                s.Target,
                s.Value
            },
            DestructuringStatement s => new object[]
            {
                s.Pattern,
                s.Initializer
            },
            ReturnStatement s => s.Value != null
                ? new object[]
                {
                    s.Value
                }
                : Enumerable.Empty<object>(),
            ThrowStatement s => new object[]
            {
                s.Error
            },
            CrashStatement s => new object[]
            {
                s.Report
            },
            PlaceSwapStatement s => s.Places.Cast<object>().ToArray(),
            VariantReturnStatement s => s.Value != null
                ? new object[]
                {
                    s.Value
                }
                : Enumerable.Empty<object>(),
            DropStatement s => new object[]
            {
                s.Expression
            },
            StealStatement s => s.Fresh != null
                ? new object[]
                {
                    s.Place, s.Fresh
                }
                : new object[]
                {
                    s.Place
                },
            AtomicRmwStatement s => new object[]
            {
                s.Field,
                s.Delta
            },
            IfStatement s => IfStatementChildren(s: s),
            WhileStatement s => WhileStatementChildren(s: s),
            LoopStatement s => s.ThenBranch != null
                ? new object[] { s.Body, s.ThenBranch }
                : new object[] { s.Body },
            ForStatement s => ForStatementChildren(s: s),
            BlockStatement s => BlockStatementChildren(s: s),
            WhenStatement s => WhenStatementChildren(s: s),
            DangerStatement s => new object[]
            {
                s.Body
            },
            UsingStatement s => new object[] { s.Resource, s.Body },
            AccessStatement s => AccessStatementChildren(s: s),
            NothingStatement or BreakStatement or ContinueStatement => Enumerable
               .Empty<object>(),
            _ => null
        };
    }

    private static IEnumerable<object> IfStatementChildren(IfStatement s)
    {
        yield return s.Condition;
        yield return s.ThenStatement;
        if (s.ElseStatement != null)
        {
            yield return s.ElseStatement;
        }
    }

    private static IEnumerable<object> WhileStatementChildren(WhileStatement s)
    {
        yield return s.Condition;
        yield return s.Body;
        if (s.ThenBranch != null)
        {
            yield return s.ThenBranch;
        }
    }

    private static IEnumerable<object> ForStatementChildren(ForStatement s)
    {
        if (s.VariablePattern != null)
        {
            yield return s.VariablePattern;
        }

        yield return s.Iterable;
        yield return s.Body;
        if (s.ThenBranch != null)
        {
            yield return s.ThenBranch;
        }
    }

    private static IEnumerable<object> BlockStatementChildren(BlockStatement s)
    {
        var children = new object[s.Statements.Count];
        for (int i = 0; i < children.Length; i++)
        {
            children[i] = s.Statements[index: i];
        }

        return children;
    }

    private static IEnumerable<object> WhenStatementChildren(WhenStatement s)
    {
        yield return s.Expression;
        foreach (WhenClause c in s.Clauses)
        {
            yield return c;
        }
    }

    private static IEnumerable<object> AccessStatementChildren(AccessStatement s)
    {
        foreach (AccessTarget target in s.Targets)
        {
            yield return target.Target;
        }

        yield return s.Body;
    }

    // -------- Expressions --------
    private static IEnumerable<object>? EnumerateExpressionChildren(object node)
    {
        return node switch
        {
            InsertedTextExpression e => InsertedTextExpressionChildren(e: e),
            ListLiteralExpression e => ListLiteralExpressionChildren(e: e),
            SetLiteralExpression e => SetLiteralExpressionChildren(e: e),
            DictLiteralExpression e => DictLiteralExpressionChildren(e: e),
            TupleLiteralExpression e => TupleLiteralExpressionChildren(e: e),
            CompoundAssignmentExpression e => new object[]
            {
                e.Target,
                e.Value
            },
            BinaryExpression e => new object[]
            {
                e.Left,
                e.Right
            },
            UnaryExpression e => new object[]
            {
                e.Operand
            },
            CallExpression e => CallExpressionChildren(e: e),
            NamedArgumentExpression e => new object[]
            {
                e.Value
            },
            DictEntryLiteralExpression e => new object[]
            {
                e.Key,
                e.Value
            },
            CreatorExpression e => CreatorExpressionChildren(e: e),
            EntityAllocationExpression { Box: { } box } => new object[]
            {
                box
            },
            // A read of a `@property` is the call analysis made for it: its receiver is the call's.
            MemberExpression { PropertyCall: { } read } => new object[]
            {
                read
            },
            MemberExpression e => new object[]
            {
                e.Object
            },
            IndexExpression e => new object[]
            {
                e.Object,
                e.Index
            },
            ConditionalExpression e => new object[]
            {
                e.Condition,
                e.TrueExpression,
                e.FalseExpression
            },
            BlockExpression e => new object[]
            {
                e.Value
            },
            ChainedComparisonExpression e => ChainedComparisonExpressionChildren(e: e),
            RangeExpression e => RangeExpressionChildren(e: e),
            LambdaExpression e => LambdaExpressionChildren(e: e),
            TypeExpression e => TypeExpressionChildren(e: e),
            TypeConversionExpression e => new object[]
            {
                e.Expression
            },
            GenericMemberRoutineCallExpression e =>
                GenericMemberRoutineCallExpressionChildren(e: e),
            GenericMemberExpression e => GenericMemberExpressionChildren(e: e),
            TypeIdExpression e => new object[]
            {
                e.Type
            },
            VariantWidenExpression e => new object[]
            {
                e.Value
            },
            CarrierPayloadExpression e => new object[]
            {
                e.Carrier,
                e.ConcreteType
            },
            CrashableDispatchExpression e => new object[]
            {
                e.Carrier
            },
            WrapperProjectionExpression e => new object[]
            {
                e.Wrapper
            },
            NativeRoutineExpression e => new object[]
            {
                e.Routine
            },
            NativeCallbackExpression e => new object[]
            {
                e.Value
            },
            TagOfExpression e => new object[]
            {
                e.Value
            },
            BitPackExpression e => e.Bits,
            TaggedCreatorExpression { Payload: null } e => new object[]
            {
                e.Tag
            },
            TaggedCreatorExpression e => new object[]
            {
                e.Tag,
                e.Payload
            },
            AddressOfExpression e => new object[]
            {
                e.Target
            },
            BackendCastExpression e => new object[]
            {
                e.Value
            },
            ClosureValueExpression e => new object[]
            {
                e.Function,
                e.Bound
            },
            IsPatternExpression e => new object[]
            {
                e.Expression,
                e.Pattern
            },
            WhenExpression e => WhenExpressionChildren(e: e),
            StealExpression e => new object[]
            {
                e.Operand
            },
            WorkExpression e => WorkExpressionChildren(e: e),
            BackIndexExpression e => new object[]
            {
                e.Operand
            },
            // A read of a binding that `steal` may have emptied carries the crash it makes then: a call like any other.
            IdentifierExpression { StealGuardCrash: { } guard } => new object[] { guard },
            LiteralExpression or IdentifierExpression => Enumerable.Empty<object>(),
            _ => null
        };
    }

    private static IEnumerable<object> InsertedTextExpressionChildren(InsertedTextExpression e)
    {
        foreach (InsertedTextPart part in e.Parts)
        {
            yield return part;
        }
    }

    private static IEnumerable<object> ListLiteralExpressionChildren(ListLiteralExpression e)
    {
        foreach (Expression el in e.Elements)
        {
            yield return el;
        }

        if (e.ElementType != null)
        {
            yield return e.ElementType;
        }
    }

    private static IEnumerable<object> SetLiteralExpressionChildren(SetLiteralExpression e)
    {
        foreach (Expression el in e.Elements)
        {
            yield return el;
        }

        if (e.ElementType != null)
        {
            yield return e.ElementType;
        }
    }

    private static IEnumerable<object> DictLiteralExpressionChildren(DictLiteralExpression e)
    {
        foreach ((Expression Key, Expression Value) pair in e.Pairs)
        {
            yield return pair.Key;
            yield return pair.Value;
        }

        if (e.KeyType != null)
        {
            yield return e.KeyType;
        }

        if (e.ValueType != null)
        {
            yield return e.ValueType;
        }
    }

    private static IEnumerable<object> TupleLiteralExpressionChildren(TupleLiteralExpression e)
    {
        foreach (Expression el in e.Elements)
        {
            yield return el;
        }
    }

    private static IEnumerable<object> CallExpressionChildren(CallExpression e)
    {
        int typeArguments = e.TypeArguments?.Count ?? 0;
        var children = new object[1 + e.Arguments.Count + typeArguments];
        children[0] = e.Callee;
        int next = 1;
        foreach (Expression arg in e.Arguments)
        {
            children[next++] = arg;
        }

        if (e.TypeArguments != null)
        {
            foreach (TypeExpression t in e.TypeArguments)
            {
                children[next++] = t;
            }
        }

        return children;
    }

    private static IEnumerable<object> CreatorExpressionChildren(CreatorExpression e)
    {
        if (e.TypeArguments != null)
        {
            foreach (TypeExpression t in e.TypeArguments)
            {
                yield return t;
            }
        }

        foreach ((string Name, Expression Value) mv in e.MemberVariables)
        {
            yield return mv.Value;
        }

        if (e.Box != null)
        {
            yield return e.Box;
        }
    }

    private static IEnumerable<object> ChainedComparisonExpressionChildren(
        ChainedComparisonExpression e)
    {
        foreach (Expression op in e.Operands)
        {
            yield return op;
        }
    }

    private static IEnumerable<object> RangeExpressionChildren(RangeExpression e)
    {
        yield return e.Start;
        yield return e.End;
        if (e.Step != null)
        {
            yield return e.Step;
        }
    }

    private static IEnumerable<object> LambdaExpressionChildren(LambdaExpression e)
    {
        foreach (Parameter p in e.Parameters)
        {
            yield return p;
        }

        yield return e.Body;
    }

    private static IEnumerable<object> TypeExpressionChildren(TypeExpression e)
    {
        if (e.GenericArguments is not { Count: > 0 } arguments)
        {
            return Array.Empty<object>();
        }

        var children = new object[arguments.Count];
        for (int i = 0; i < children.Length; i++)
        {
            children[i] = arguments[index: i];
        }

        return children;
    }

    private static IEnumerable<object> GenericMemberRoutineCallExpressionChildren(
        GenericMemberRoutineCallExpression e)
    {
        if (e.ElementCall is { } elementCall)
        {
            yield return elementCall;
            yield break;
        }

        yield return e.Object;
        foreach (TypeExpression t in e.TypeArguments)
        {
            yield return t;
        }

        foreach (Expression arg in e.Arguments)
        {
            yield return arg;
        }
    }

    private static IEnumerable<object> GenericMemberExpressionChildren(GenericMemberExpression e)
    {
        yield return e.Object;
        foreach (TypeExpression t in e.TypeArguments)
        {
            yield return t;
        }
    }

    private static IEnumerable<object> WhenExpressionChildren(WhenExpression e)
    {
        if (e.Expression != null)
        {
            yield return e.Expression;
        }

        foreach (WhenClause c in e.Clauses)
        {
            yield return c;
        }
    }

    private static IEnumerable<object> WorkExpressionChildren(WorkExpression e)
    {
        yield return e.LoweredCall ?? e.Inner;
    }

    // -------- Patterns --------
    private static IEnumerable<object>? EnumeratePatternChildren(object node)
    {
        return node switch
        {
            TypePattern p => TypePatternChildren(p: p),
            NegatedTypePattern p => new object[]
            {
                p.Type
            },
            ExpressionPattern p => new object[]
            {
                p.Expression
            },
            ComparisonPattern p => p.AllValues.Cast<object>().ToArray(),
            VariantPattern p => VariantPatternChildren(p: p),
            GuardPattern p => new object[]
            {
                p.InnerPattern,
                p.Guard
            },
            CrashablePattern p => p.ErrorType != null
                ? new object[]
                {
                    p.ErrorType
                }
                : Enumerable.Empty<object>(),
            DestructuringPattern p => DestructuringPatternChildren(p: p),
            TypeDestructuringPattern p => TypeDestructuringPatternChildren(p: p),
            LiteralPattern or IdentifierPattern or WildcardPattern or NonePattern
                or ElsePattern => Enumerable.Empty<object>(),
            _ => null
        };
    }

    private static IEnumerable<object> TypePatternChildren(TypePattern p)
    {
        yield return p.Type;
        if (p.Bindings != null)
        {
            foreach (DestructuringBinding b in p.Bindings)
            {
                yield return b;
            }
        }
    }

    private static IEnumerable<object> VariantPatternChildren(VariantPattern p)
    {
        if (p.Bindings != null)
        {
            foreach (DestructuringBinding b in p.Bindings)
            {
                yield return b;
            }
        }
    }

    private static IEnumerable<object> DestructuringPatternChildren(DestructuringPattern p)
    {
        foreach (DestructuringBinding b in p.Bindings)
        {
            yield return b;
        }
    }

    private static IEnumerable<object> TypeDestructuringPatternChildren(TypeDestructuringPattern p)
    {
        yield return p.Type;
        foreach (DestructuringBinding b in p.Bindings)
        {
            yield return b;
        }
    }

    // -------- Declarations --------
    private static IEnumerable<object>? EnumerateDeclarationChildren(object node)
    {
        return node switch
        {
            VariableDeclaration d => VariableDeclarationChildren(d: d),
            RoutineDeclaration d => RoutineDeclarationChildren(d: d),
            EntityDeclaration d => EntityDeclarationChildren(d: d),
            RecordDeclaration d => RecordDeclarationChildren(d: d),
            ChoiceDeclaration d => ChoiceDeclarationChildren(d: d),
            CrashableDeclaration d => CrashableDeclarationChildren(d: d),
            VariantDeclaration d => VariantDeclarationChildren(d: d),
            ProtocolDeclaration d => ProtocolDeclarationChildren(d: d),
            PresetDeclaration d => new object[]
            {
                d.Type,
                d.Value
            },
            ExternalDeclaration d => ExternalDeclarationChildren(d: d),
            ExternalBlockDeclaration d => ExternalBlockDeclarationChildren(d: d),
            NothingDeclaration or FlagsDeclaration or ModuleDeclaration or ImportDeclaration
                or DefineDeclaration => Enumerable.Empty<object>(),
            _ => null
        };
    }

    private static IEnumerable<object> VariableDeclarationChildren(VariableDeclaration d)
    {
        if (d.Type != null)
        {
            yield return d.Type;
        }

        if (d.Initializer != null)
        {
            yield return d.Initializer;
        }
    }

    private static IEnumerable<object> RoutineDeclarationChildren(RoutineDeclaration d)
    {
        foreach (Parameter p in d.Parameters)
        {
            yield return p;
        }

        if (d.ReturnType != null)
        {
            yield return d.ReturnType;
        }

        yield return d.Body;
    }

    private static IEnumerable<object> EntityDeclarationChildren(EntityDeclaration d)
    {
        foreach (TypeExpression t in d.Protocols)
        {
            yield return t;
        }

        foreach (Declaration m in d.Members)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> RecordDeclarationChildren(RecordDeclaration d)
    {
        foreach (TypeExpression t in d.Protocols)
        {
            yield return t;
        }

        foreach (Declaration m in d.Members)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> ChoiceDeclarationChildren(ChoiceDeclaration d)
    {
        foreach (ChoiceCase c in d.Cases)
        {
            yield return c;
        }

        foreach (RoutineDeclaration m in d.MemberRoutines)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> CrashableDeclarationChildren(CrashableDeclaration d)
    {
        foreach (Declaration m in d.Members)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> VariantDeclarationChildren(VariantDeclaration d)
    {
        foreach (VariantMember m in d.Members)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> ProtocolDeclarationChildren(ProtocolDeclaration d)
    {
        foreach (TypeExpression t in d.ParentProtocols)
        {
            yield return t;
        }

        foreach (RoutineSignature m in d.MemberRoutines)
        {
            yield return m;
        }
    }

    private static IEnumerable<object> ExternalDeclarationChildren(ExternalDeclaration d)
    {
        foreach (Parameter p in d.Parameters)
        {
            yield return p;
        }

        if (d.ReturnType != null)
        {
            yield return d.ReturnType;
        }
    }

    private static IEnumerable<object> ExternalBlockDeclarationChildren(ExternalBlockDeclaration d)
    {
        foreach (Declaration child in d.Declarations)
        {
            yield return child;
        }
    }

    // -------- Auxiliary records --------
    private static IEnumerable<object>? EnumerateAuxiliaryChildren(object node)
    {
        return node switch
        {
            WhenClause c => new object[]
            {
                c.Pattern,
                c.Body
            },
            DestructuringBinding b => b.NestedPattern != null
                ? new object[]
                {
                    b.NestedPattern
                }
                : Enumerable.Empty<object>(),
            Parameter p => ParameterChildren(p: p),
            ChoiceCase c => c.Value != null
                ? new object[]
                {
                    c.Value
                }
                : Enumerable.Empty<object>(),
            VariantMember m => new object[]
            {
                m.Type
            },
            RoutineSignature r => RoutineSignatureChildren(r: r),
            ExpressionPart ep => new object[]
            {
                ep.Expression
            },
            TextPart => Enumerable.Empty<object>(),
            _ => null
        };
    }

    private static IEnumerable<object> ParameterChildren(Parameter p)
    {
        if (p.Type != null)
        {
            yield return p.Type;
        }

        if (p.DefaultValue != null)
        {
            yield return p.DefaultValue;
        }
    }

    private static IEnumerable<object> RoutineSignatureChildren(RoutineSignature r)
    {
        foreach (Parameter p in r.Parameters)
        {
            yield return p;
        }

        if (r.ReturnType != null)
        {
            yield return r.ReturnType;
        }
    }
}
