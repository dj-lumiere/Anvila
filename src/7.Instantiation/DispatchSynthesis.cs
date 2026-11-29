using Builder.Declaration;
using Builder.Tokenizer;
using SyntaxTree;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Instantiation;

/// <summary>
/// Writes the bodies of the routines of each stored protocol value <c>Dispatched[P]</c>
/// (<see cref="TypeRegistry.DispatchRoutines"/>): a protocol routine, <c>destruct</c> and <c>share</c>. Each body
/// switches on the type hash over exactly the concrete types the program puts into a place of that type (the lowering
/// noted them, <see cref="TypeRegistry.DispatchArms"/>), and calls that type's own routine through a library routine of
/// <c>Dispatched.rvr</c> that reaches the value at the address. The bodies are written as source would be and then
/// analyzed and lowered like the builder's other late bodies, so a call in them reaches each type's routine for the
/// demand collection. There is no table: the last arm is taken without a test, since no other type can be there.
/// </summary>
internal sealed class DispatchSynthesis(TypeRegistry registry)
{
    /// <summary>The bodies written, with the routine each belongs to.</summary>
    /// <param name="include">Which stored protocol values to write the routines of: all when null.</param>
    public List<(RoutineInfo Routine, Statement Body)> Run(Func<RecordTypeSymbol, bool>? include = null)
    {
        var bodies = new List<(RoutineInfo Routine, Statement Body)>();
        foreach (RecordTypeSymbol dispatched in registry.DispatchedTypes.ToList())
        {
            if (TypeRegistry.DispatchedProtocol(type: dispatched) == null || include?.Invoke(arg: dispatched) == false)
            {
                continue;
            }

            IReadOnlyList<TypeSymbol> arms = registry.DispatchArms(dispatched: dispatched);
            foreach (RoutineInfo routine in registry.DispatchRoutines(dispatched: dispatched))
            {
                SourceLocation loc = routine.Location ?? dispatched.Location ??
                    new SourceLocation(FileName: "", Line: 0, Column: 0, Position: 0);
                Statement body = routine.Name switch
                {
                    RuntimeContract.Destroy => DestructBody(arms: arms, loc: loc),
                    RuntimeContract.Duplication.Share => ShareBody(arms: arms, loc: loc),
                    "eq" when TypeRegistry.IsUnknownProtocol(protocol: TypeRegistry.DispatchedProtocol(type: dispatched))
                        => EqBody(arms: arms, loc: loc),
                    RuntimeContract.Dispatch.KeptKind => KeptKindBody(arms: arms, loc: loc),
                    RuntimeContract.Dispatch.KeptAt => new ReturnStatement(
                        Value: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc),
                            MemberName: RuntimeContract.Dispatch.Address,
                            Location: loc),
                        Location: loc),
                    "ne" when TypeRegistry.IsUnknownProtocol(protocol: TypeRegistry.DispatchedProtocol(type: dispatched))
                        => NeBody(loc: loc),
                    "hash" when TypeRegistry.IsUnknownProtocol(protocol: TypeRegistry.DispatchedProtocol(type: dispatched))
                        => HashBody(arms: arms, loc: loc),
                    _ => CallBody(routine: routine, arms: arms, loc: loc)
                };
                bodies.Add(item: (routine, body as BlockStatement ?? new BlockStatement(Statements: [body], Location: loc)));
            }
        }

        return bodies;
    }

    /// <summary>
    /// A protocol routine: on each arm, the routine of the same name on a write token of the value
    /// (<c>dispatched_modify[T](at: me.address).update(...)</c>), its result returned.
    /// </summary>
    private Statement CallBody(RoutineInfo routine, IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        bool returnsValue = routine.ReturnType is { Name: not "None" };
        return Switch(arms: arms, loc: loc, arm: arm =>
        {
            if (!routine.IsReadOnly && IsKeptRecord(arm: arm))
            {
                return ChangeRecordBody(routine: routine, arm: arm, returnsValue: returnsValue, loc: loc);
            }

            var call = new CallExpression(
                Callee: new MemberExpression(Object: Token(arm: arm, loc: loc), MemberName: routine.Name, Location: loc),
                Arguments: routine.Parameters
                                  .Select(selector: p => (Expression)new NamedArgumentExpression(Name: p.Name,
                                       Value: new IdentifierExpression(Name: p.Name, Location: loc),
                                       Location: loc))
                                  .ToList(),
                Location: loc);
            return returnsValue
                ? [new ReturnStatement(Value: call, Location: loc)]
                : [new ExpressionStatement(Expression: call, Location: loc), new ReturnStatement(Value: null, Location: loc)];
        }, noArm: () => NoTypeStored(routine: routine, loc: loc));
    }

    /// <summary>
    /// <c>==</c> of two values of any type: false when their types differ, else that type's own <c>eq</c> on the two
    /// values where they are kept. A type without <c>==</c> stops the program, naming the type.
    /// </summary>
    private Statement EqBody(IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        var differ = new BinaryExpression(
            Left: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc),
                MemberName: RuntimeContract.Dispatch.TypeHash,
                Location: loc),
            Operator: BinaryOperator.NotEqual,
            Right: new MemberExpression(Object: new IdentifierExpression(Name: "you", Location: loc),
                MemberName: RuntimeContract.Dispatch.TypeHash,
                Location: loc),
            Location: loc);
        var statements = new List<Statement>
        {
            new IfStatement(Condition: differ,
                ThenStatement: new BlockStatement(
                    Statements:
                    [
                        new ReturnStatement(
                            Value: new LiteralExpression(Value: false, LiteralType: TokenType.False, Location: loc),
                            Location: loc)
                    ],
                    Location: loc),
                ElseStatement: null,
                Location: loc)
        };
        statements.Add(item: Switch(arms: arms, loc: loc, arm: arm =>
        {
            if (!registry.TypeObeysProtocol(type: TypeRegistry.DispatchArmEntity(type: arm) ?? arm,
                    protocolName: "Equatable"))
            {
                return [Missing(operation: "==", arm: arm, loc: loc)];
            }

            // Each value is read into a name first: the other one is handed where a view of it is taken.
            const string mine = "__dispatched_mine";
            const string yours = "__dispatched_yours";
            var call = new CallExpression(
                Callee: new MemberExpression(Object: new IdentifierExpression(Name: mine, Location: loc),
                    MemberName: "eq",
                    Location: loc),
                Arguments:
                [
                    new NamedArgumentExpression(Name: "you",
                        Value: new IdentifierExpression(Name: yours, Location: loc),
                        Location: loc)
                ],
                Location: loc);
            return
            [
                Local(name: mine, value: ValueAt(arm: arm, loc: loc), loc: loc),
                Local(name: yours, value: ValueAt(arm: arm, loc: loc, owner: "you"), loc: loc),
                new ReturnStatement(Value: call, Location: loc)
            ];
        }, noArm: () => new ReturnStatement(
            Value: new LiteralExpression(Value: true, LiteralType: TokenType.True, Location: loc),
            Location: loc)));
        return new BlockStatement(Statements: statements, Location: loc);
    }

    /// <summary>
    /// ObjectHacker's table of routines for the kept value's type: on each arm the table for that type, a Mielia
    /// entity's through its handle.
    /// </summary>
    private static Statement KeptKindBody(IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        return Switch(arms: arms, loc: loc, arm: arm =>
        {
            (string helper, TypeSymbol typeArgument) = TypeRegistry.DispatchArmEntity(type: arm) is { } entity
                ? (RuntimeContract.Dispatch.KindOfEntity, (TypeSymbol)entity)
                : (RuntimeContract.Dispatch.KindOfRecord, arm);
            string bare = helper[(helper.LastIndexOf(value: '.') + 1)..];
            return [new ReturnStatement(Value: Helper(name: bare, typeArgument: typeArgument, loc: loc), Location: loc)];
        }, noArm: () => new ThrowStatement(
            Error: new CallExpression(Callee: new IdentifierExpression(Name: "NotImplementedError", Location: loc),
                Arguments:
                [
                    new NamedArgumentExpression(Name: "feature",
                        Value: new LiteralExpression(Value: "an Unknown no value was put into",
                            LiteralType: TokenType.TextLiteral,
                            Location: loc),
                        Location: loc)
                ],
                Location: loc),
            Location: loc,
            IsFatal: true));
    }

    /// <summary><c>!=</c> of two values of any type: <c>not me.eq(you: you)</c>.</summary>
    private static Statement NeBody(SourceLocation loc)
    {
        var eq = new CallExpression(
            Callee: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc), MemberName: "eq",
                Location: loc),
            Arguments:
            [
                new NamedArgumentExpression(Name: "you", Value: new IdentifierExpression(Name: "you", Location: loc),
                    Location: loc)
            ],
            Location: loc);
        return new BlockStatement(
            Statements:
            [
                new ReturnStatement(Value: new UnaryExpression(Operator: UnaryOperator.Not, Operand: eq, Location: loc),
                    Location: loc)
            ],
            Location: loc);
    }

    /// <summary>
    /// The keyed hash of a value of any type: that type's own <c>hash</c>. A type without one stops the program,
    /// naming the type.
    /// </summary>
    private Statement HashBody(IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        return Switch(arms: arms, loc: loc, arm: arm =>
        {
            if (!registry.TypeObeysProtocol(type: TypeRegistry.DispatchArmEntity(type: arm) ?? arm,
                    protocolName: "Hashable"))
            {
                return [Missing(operation: "hash", arm: arm, loc: loc)];
            }

            var call = new CallExpression(
                Callee: new MemberExpression(Object: ValueAt(arm: arm, loc: loc), MemberName: "hash", Location: loc),
                Arguments:
                [
                    new NamedArgumentExpression(Name: "k0", Value: new IdentifierExpression(Name: "k0", Location: loc),
                        Location: loc),
                    new NamedArgumentExpression(Name: "k1", Value: new IdentifierExpression(Name: "k1", Location: loc),
                        Location: loc)
                ],
                Location: loc);
            return [new ReturnStatement(Value: call, Location: loc)];
        }, noArm: () => new ReturnStatement(
            Value: new LiteralExpression(Value: "0", LiteralType: TokenType.U64Literal, Location: loc),
            Location: loc));
    }

    /// <summary><c>var name = value</c>.</summary>
    private static Statement Local(string name, Expression value, SourceLocation loc)
    {
        return new DeclarationStatement(
            Declaration: new VariableDeclaration(Name: name, Type: null, Initializer: value,
                Visibility: VisibilityModifier.Open, Location: loc),
            Location: loc);
    }

    /// <summary>The program stops: the kept value's type has no <paramref name="operation"/>.</summary>
    private static Statement Missing(string operation, TypeSymbol arm, SourceLocation loc)
    {
        var error = new CallExpression(Callee: new IdentifierExpression(Name: "StoredOperationError", Location: loc),
            Arguments:
            [
                new NamedArgumentExpression(Name: "operation",
                    Value: new LiteralExpression(Value: operation, LiteralType: TokenType.TextLiteral, Location: loc),
                    Location: loc),
                new NamedArgumentExpression(Name: "type_name",
                    Value: new LiteralExpression(Value: (TypeRegistry.DispatchArmEntity(type: arm) ?? arm).Name,
                        LiteralType: TokenType.TextLiteral,
                        Location: loc),
                    Location: loc)
            ],
            Location: loc);
        return new ThrowStatement(Error: error, Location: loc, IsFatal: true);
    }

    /// <summary>
    /// A routine that changes a record kept in its own memory: it runs on a copy, and the copy goes back
    /// (<c>var changed = dispatched_copy_out[T](at: me.address)</c>, the call on <c>changed</c>, then
    /// <c>dispatched_put_back[T](at: me.address, value: changed)</c>). The record read where it is would be a temporary,
    /// and the change would be lost.
    /// </summary>
    private static List<Statement> ChangeRecordBody(RoutineInfo routine, TypeSymbol arm, bool returnsValue,
        SourceLocation loc)
    {
        const string changed = "__dispatched_changed";
        const string result = "__dispatched_result";
        var statements = new List<Statement>
        {
            new DeclarationStatement(Declaration: new VariableDeclaration(Name: changed,
                    Type: null,
                    Initializer: Helper(name: RuntimeContract.Dispatch.CopyOut, typeArgument: arm, loc: loc),
                    Visibility: VisibilityModifier.Open,
                    Location: loc),
                Location: loc)
        };
        var call = new CallExpression(
            Callee: new MemberExpression(Object: new IdentifierExpression(Name: changed, Location: loc),
                MemberName: routine.Name,
                Location: loc),
            Arguments: routine.Parameters
                              .Select(selector: p => (Expression)new NamedArgumentExpression(Name: p.Name,
                                   Value: new IdentifierExpression(Name: p.Name, Location: loc),
                                   Location: loc))
                              .ToList(),
            Location: loc);
        statements.Add(item: returnsValue
            ? new DeclarationStatement(Declaration: new VariableDeclaration(Name: result,
                    Type: null,
                    Initializer: call,
                    Visibility: VisibilityModifier.Open,
                    Location: loc),
                Location: loc)
            : new ExpressionStatement(Expression: call, Location: loc));
        var putBack = (GenericMemberRoutineCallExpression)Helper(name: RuntimeContract.Dispatch.PutBack,
            typeArgument: arm, loc: loc);
        statements.Add(item: new ExpressionStatement(
            Expression: putBack with
            {
                Arguments =
                [
                    ..putBack.Arguments,
                    new NamedArgumentExpression(Name: "value",
                        Value: new IdentifierExpression(Name: changed, Location: loc),
                        Location: loc)
                ]
            },
            Location: loc));
        statements.Add(item: new ReturnStatement(
            Value: returnsValue
                ? new IdentifierExpression(Name: result, Location: loc)
                : null,
            Location: loc));
        return statements;
    }

    /// <summary>
    /// <c>destruct</c>: nothing for the zero value, else the value's own end on its arm (the entity's
    /// <c>destruct</c>, or a record or handle ended and its memory given back).
    /// </summary>
    private Statement DestructBody(IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        var statements = new List<Statement>
        {
            new IfStatement(Condition: MeCall(name: "holds_nothing", loc: loc),
                ThenStatement: new BlockStatement(Statements: [new ReturnStatement(Value: null, Location: loc)],
                    Location: loc),
                ElseStatement: null,
                Location: loc)
        };
        statements.Add(item: Switch(arms: arms, loc: loc, arm: arm =>
        {
            (string helper, TypeSymbol typeArgument) = IsRecordArm(arm: arm)
                ? (RuntimeContract.Dispatch.EndRecord, arm)
                : (RuntimeContract.Dispatch.EndInline, arm);
            return
            [
                new ExpressionStatement(Expression: Helper(name: helper, typeArgument: typeArgument, loc: loc),
                    Location: loc),
                new ReturnStatement(Value: null, Location: loc)
            ];
        }, noArm: () => new ReturnStatement(Value: null, Location: loc)));
        return new BlockStatement(Statements: statements, Location: loc);
    }

    /// <summary>
    /// <c>share</c> (a place that keeps values): the zero value as it is, else the same type hash with a copy of
    /// the record (or one more holder of a Mielia entity's handle) in memory of its own.
    /// </summary>
    private Statement ShareBody(IReadOnlyList<TypeSymbol> arms, SourceLocation loc)
    {
        var statements = new List<Statement>
        {
            new IfStatement(Condition: MeCall(name: "holds_nothing", loc: loc),
                ThenStatement: new BlockStatement(
                    Statements: [new ReturnStatement(Value: new IdentifierExpression(Name: "me", Location: loc), Location: loc)],
                    Location: loc),
                ElseStatement: null,
                Location: loc)
        };
        statements.Add(item: Switch(arms: arms, loc: loc, arm: arm =>
        {
            Expression copied = Helper(name: RuntimeContract.Dispatch.CopyRecord, typeArgument: arm, loc: loc);
            var withAddress = new CallExpression(
                Callee: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc),
                    MemberName: "with_address",
                    Location: loc),
                Arguments: [new NamedArgumentExpression(Name: "address", Value: copied, Location: loc)],
                Location: loc);
            return [new ReturnStatement(Value: withAddress, Location: loc)];
        }, noArm: () => new ReturnStatement(Value: new IdentifierExpression(Name: "me", Location: loc), Location: loc)));
        return new BlockStatement(Statements: statements, Location: loc);
    }

    /// <summary>
    /// <c>if me.type_hash == h1 ... else if ... else last</c>: one arm per stored type, the last one taken without a
    /// test. No stored type at all gives <paramref name="noArm"/>.
    /// </summary>
    private static Statement Switch(IReadOnlyList<TypeSymbol> arms, SourceLocation loc,
        Func<TypeSymbol, List<Statement>> arm, Func<Statement> noArm)
    {
        if (arms.Count == 0)
        {
            return noArm();
        }

        Statement chain = new BlockStatement(Statements: arm(arg: arms[^1]), Location: loc);
        for (int i = arms.Count - 2; i >= 0; i--)
        {
            var test = new BinaryExpression(
                Left: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc),
                    MemberName: RuntimeContract.Dispatch.TypeHash,
                    Location: loc),
                Operator: BinaryOperator.Equal,
                Right: new LiteralExpression(Value: TypeRegistry.DispatchTypeHash(type: arms[index: i]).ToString(),
                    LiteralType: TokenType.U64Literal,
                    Location: loc),
                Location: loc);
            chain = new IfStatement(Condition: test,
                ThenStatement: new BlockStatement(Statements: arm(arg: arms[index: i]), Location: loc),
                ElseStatement: chain,
                Location: loc);
        }

        return chain;
    }

    /// <summary>The receiver of an arm's call: a write token on the Revare entity at the address, or the record or
    /// Mielia entity's handle read where it is kept.</summary>
    private static Expression Token(TypeSymbol arm, SourceLocation loc, string owner = "me")
    {
        // A choice, a flags type, a variant, a crashable or a routine value is read as a copy: only a record reads where
        // it is kept.
        if (arm is not EntityTypeSymbol && arm.Category != TypeModel.Enums.TypeCategory.Record)
        {
            return Helper(name: RuntimeContract.Dispatch.CopyOut, typeArgument: arm, loc: loc, owner: owner);
        }

        Expression token = Helper(name: RuntimeContract.Dispatch.ModifyAt, typeArgument: arm, loc: loc, owner: owner);
        if (arm is EntityTypeSymbol)
        {
            return token;
        }

        // A record, and a Mielia entity's handle (its routines take the handle as `me`), is read where it is kept:
        // a copy would be one more value to end.
        return new CallExpression(
            Callee: new MemberExpression(Object: token, MemberName: RuntimeContract.ReadInPlace, Location: loc),
            Arguments: [],
            Location: loc);
    }

    /// <summary>The value itself where it is kept, for a routine every type has of its own (<c>eq</c>, <c>hash</c>): a
    /// token is a record with such routines too, which don't reach the value. A Revare entity is read in place, a
    /// record or a Mielia entity's handle as <see cref="Token"/> reads it.</summary>
    private static Expression ValueAt(TypeSymbol arm, SourceLocation loc, string owner = "me")
    {
        return arm is EntityTypeSymbol
            ? Helper(name: RuntimeContract.Dispatch.EntityAt, typeArgument: arm, loc: loc, owner: owner)
            : Token(arm: arm, loc: loc, owner: owner);
    }

    /// <summary>Whether an arm's value is a record kept in memory of its own: not a Revare entity, and not a Mielia
    /// entity's handle (a routine through the handle changes the shared entity).</summary>
    private static bool IsKeptRecord(TypeSymbol arm)
    {
        return arm is not EntityTypeSymbol && TypeRegistry.DispatchArmEntity(type: arm) == null;
    }

    /// <summary>Whether an arm's value is kept in memory of its own (a record, a Mielia entity's handle), not by its
    /// bits (a Revare entity).</summary>
    private static bool IsRecordArm(TypeSymbol arm)
    {
        return arm is not EntityTypeSymbol;
    }

    /// <summary><c>helper[T](at: me.address)</c>, or the address of <paramref name="owner"/>.</summary>
    private static Expression Helper(string name, TypeSymbol typeArgument, SourceLocation loc, string owner = "me")
    {
        return new GenericMemberRoutineCallExpression(Object: new IdentifierExpression(Name: name, Location: loc),
            MemberRoutineName: name,
            TypeArguments:
            [
                new TypeExpression(Name: typeArgument.Name, GenericArguments: null, Location: loc)
                {
                    KnownType = typeArgument
                }
            ],
            Arguments:
            [
                new NamedArgumentExpression(Name: "at",
                    Value: new MemberExpression(Object: new IdentifierExpression(Name: owner, Location: loc),
                        MemberName: RuntimeContract.Dispatch.Address,
                        Location: loc),
                    Location: loc)
            ],
            IsMemoryOperation: false,
            Location: loc) { IsFree = true };
    }

    /// <summary><c>me.name()</c>.</summary>
    private static Expression MeCall(string name, SourceLocation loc)
    {
        return new CallExpression(
            Callee: new MemberExpression(Object: new IdentifierExpression(Name: "me", Location: loc), MemberName: name,
                Location: loc),
            Arguments: [],
            Location: loc);
    }

    /// <summary>A protocol routine called on a place no value was ever put into: it can only be reached on a place
    /// that holds nothing, so it stops the program, naming the routine.</summary>
    private static Statement NoTypeStored(RoutineInfo routine, SourceLocation loc)
    {
        var feature = new LiteralExpression(
            Value: $"{routine.Name} on a {TypeRegistry.DispatchedProtocol(type: routine.OwnerType)?.Name} place no value was put into",
            LiteralType: TokenType.TextLiteral,
            Location: loc);
        var error = new CallExpression(Callee: new IdentifierExpression(Name: "NotImplementedError", Location: loc),
            Arguments: [new NamedArgumentExpression(Name: "feature", Value: feature, Location: loc)],
            Location: loc);
        return new ThrowStatement(Error: error, Location: loc, IsFatal: true);
    }
}
