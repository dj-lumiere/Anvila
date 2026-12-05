using Builder.Declaration;
using SyntaxTree;
using TypeModel.Types;

namespace Builder.Lowering.Passes;

/// <summary>
/// Marks the runtime use-after-steal net on a routine body, so the emitter only translates flags.
///
/// <para>Semantic analysis records every local a routine moves out with <c>steal</c> (or hands to a
/// thread) in <see cref="RoutineDeclaration.EverStolenVariableNames"/>. Static analysis proves most
/// uses after a move dead, but a loop, an alias or an indirect path can still reach the moved-out
/// binding. For each such local holding a movable handle (an entity or an RC wrapper), this pass sets:</para>
/// <list type="bullet">
/// <item><see cref="IdentifierExpression.StealGuardCrash"/> on every read: a <c>crash_report</c> call with
/// <c>UseAfterStealError</c> that the emitter makes when the loaded handle is null, so a moved-out slot
/// crashes loudly instead of handing out a stale pointer.</item>
/// <item><see cref="IdentifierExpression.NullStampAfterMove"/> on a read in a consuming position (a call
/// or creator argument, a variable initializer, or the value of a member-variable write), so the slot is
/// set to null once the value has been handed over.</item>
/// </list>
/// <para>A <c>Roamed[T]</c> member-variable write copies (the field shares the handle), so its value is not
/// consumed. Bodies without a declaration (synthesized variant bodies) steal nothing and get no marks.
/// Runs at Phase 9, after every lowering, over each body that reaches the emitter.</para>
/// </summary>
internal static class StealGuardLoweringPass
{
    /// <summary>The error type a use of a moved-out binding reports.</summary>
    private const string UseAfterStealError = "UseAfterStealError";

    /// <summary>Marks the use-after-steal guards and null-stamps in one routine body.</summary>
    public static void Run(Statement body, HashSet<string>? everStolen, TypeRegistry registry)
    {
        if (everStolen is not { Count: > 0 })
        {
            return;
        }

        // The moved-out names are names, and another scope may bind the same name to a reference (a `for` element
        // of a list of entities, a pattern binding): such a slot holds a reference, which `steal` never empties, so
        // a read of it is not guarded. Each read is matched to the binding in scope.
        HashSet<IdentifierExpression> references = ReadsOfReferenceBindings(body: body, everStolen: everStolen);
        AstWalker.Walk(root: body,
            visit: node =>
            {
                switch (node)
                {
                    case IdentifierExpression id when IsGuarded(id: id, everStolen: everStolen, references: references):
                        id.StealGuardCrash = CrashLoweringPass.Report(registry: registry,
                            typeName: UseAfterStealError,
                            message: $"'{id.Name}' was used after 'steal' handed it over.",
                            location: id.Location);
                        break;
                    case CallExpression call:
                        MarkConsumed(operands: call.Arguments, everStolen: everStolen, references: references);
                        if (call is { ConsumesReceiver: true, Callee: MemberExpression ended })
                        {
                            MarkConsumed(operand: ended.Object, everStolen: everStolen, references: references);
                        }

                        break;
                    case CreatorExpression creator:
                        foreach ((string _, Expression value) in creator.MemberVariables)
                        {
                            if (!IsRoamed(type: value.ResolvedType))
                            {
                                MarkConsumed(operand: value, everStolen: everStolen, references: references);
                            }
                        }

                        break;
                    case BinaryExpression { Operator: BinaryOperator.Assign, Left: MemberExpression } assign:
                        MarkConsumed(operand: assign.Right, everStolen: everStolen, references: references);
                        break;
                    // `b = steal a` into a local: `a`'s slot is emptied as for any other hand-over.
                    case BinaryExpression { Operator: BinaryOperator.Assign, Left: IdentifierExpression } assign:
                        MarkConsumed(operand: assign.Right, everStolen: everStolen, references: references);
                        break;
                    case AssignmentStatement { Target: IdentifierExpression } assign:
                        MarkConsumed(operand: assign.Value, everStolen: everStolen, references: references);
                        break;
                    case VariableDeclaration { Initializer: { } init }:
                        MarkConsumed(operand: init, everStolen: everStolen, references: references);
                        break;
                    case AssignmentStatement { Target: MemberExpression target } assign
                        when !IsRoamed(type: target.ResolvedType):
                        MarkConsumed(operand: assign.Value, everStolen: everStolen, references: references);
                        break;
                    // `drop x` ends the binding: the slot is null from here, so a later read crashes.
                    case DropStatement { Expression: IdentifierExpression dropped }
                        when IsGuarded(id: dropped, everStolen: everStolen, references: references):
                        dropped.NullStampAfterMove = true;
                        break;
                }
            });
    }

    /// <summary>The reads, among the moved-out names, that name a local bound to a reference in their scope: a local
    /// whose first value is a read or write reference, or a pattern binding to what a <c>when</c> matched.</summary>
    private static HashSet<IdentifierExpression> ReadsOfReferenceBindings(Statement body, HashSet<string> everStolen)
    {
        var found = new HashSet<IdentifierExpression>(comparer: ReferenceEqualityComparer.Instance);
        var scopes = new List<Dictionary<string, bool>> { new(comparer: StringComparer.Ordinal) };

        void Visit(object node)
        {
            switch (node)
            {
                case BlockStatement:
                    scopes.Add(item: new Dictionary<string, bool>(comparer: StringComparer.Ordinal));
                    foreach (object child in AstWalker.EnumerateChildren(node: node))
                    {
                        Visit(node: child);
                    }

                    scopes.RemoveAt(index: scopes.Count - 1);
                    return;
                case VariableDeclaration decl when everStolen.Contains(item: decl.Name):
                    foreach (object child in AstWalker.EnumerateChildren(node: node))
                    {
                        Visit(node: child);
                    }

                    scopes[^1][key: decl.Name] = decl.IsPatternBinding ||
                                                 decl.Initializer?.ResolvedType?.BareName is RuntimeContract.Viewing
                                                     or RuntimeContract.Modifying;
                    return;
                case IdentifierExpression id when everStolen.Contains(item: id.Name):
                    for (int i = scopes.Count - 1; i >= 0; i--)
                    {
                        if (scopes[index: i].TryGetValue(key: id.Name, value: out bool isReference))
                        {
                            if (isReference)
                            {
                                found.Add(item: id);
                            }

                            break;
                        }
                    }

                    break;
            }

            foreach (object child in AstWalker.EnumerateChildren(node: node))
            {
                Visit(node: child);
            }
        }

        Visit(node: body);
        return found;
    }

    private static void MarkConsumed(IEnumerable<Expression> operands, HashSet<string> everStolen,
        HashSet<IdentifierExpression> references)
    {
        foreach (Expression operand in operands)
        {
            MarkConsumed(operand: operand, everStolen: everStolen, references: references);
        }
    }

    private static void MarkConsumed(Expression operand, HashSet<string> everStolen,
        HashSet<IdentifierExpression> references)
    {
        Expression unwrapped = operand is NamedArgumentExpression named
            ? named.Value
            : operand;
        bool stolen = false;
        if (unwrapped is StealExpression steal)
        {
            unwrapped = steal.Operand;
            stolen = true;
        }

        // A bare entity handed over moves. An RC wrapper handed over without `steal` is copied (one more
        // holder), so the binding keeps its own handle.
        if (unwrapped is IdentifierExpression id && IsGuarded(id: id, everStolen: everStolen, references: references) &&
            (stolen || id.ResolvedType is EntityTypeSymbol))
        {
            id.NullStampAfterMove = true;
        }
    }

    /// <summary>True when the identifier names a moved-out local holding a movable handle: an entity
    /// or an RC wrapper, the values whose slot holds a pointer that <c>steal</c> hands over. A read of a local
    /// of the same name bound to a reference is not one.</summary>
    private static bool IsGuarded(IdentifierExpression id, HashSet<string> everStolen,
        HashSet<IdentifierExpression> references)
    {
        return everStolen.Contains(item: id.Name) && !references.Contains(item: id) && id.ResolvedType is { } t &&
               (t is EntityTypeSymbol || WrapperShape.Is(type: t) ||
                TypeRegistry.GetRcWrapperBaseName(type: t) is not null);
    }

    private static bool IsRoamed(TypeSymbol? type)
    {
        return type is not null &&
               TypeRegistry.GetRcWrapperBaseName(type: type) == RuntimeContract.Roamed;
    }
}
