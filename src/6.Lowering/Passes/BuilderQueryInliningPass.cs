using Builder.Instantiation;
using Builder.Tokenizer;
using Builder.Declaration;
using Builder.Desugaring;
using Builder.Targeting;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Types;

namespace Builder.Lowering.Passes;

/// <summary>
/// Global pass that folds buildtime-constant BuilderQuery per-type calls to literal
/// expressions, eliminating runtime function calls to synthesized stubs.
///
/// <para>Runs in three contexts:</para>
/// <list type="number">
///   <item>Per-program pass (<see cref="Run"/>) -> handles non-generic user and stdlib bodies.</item>
///   <item>VariantBodies sweep (<see cref="RunOnVariantBodies"/>) -> after <c>WiredRoutinePass</c>.</item>
///   <item>Instantiated generic bodies sweep (<see cref="RunOnInstantiatedGenericBodies()"/>) -> after
///         <c>GenericMonomorphizationPass</c>.</item>
/// </list>
///
/// <para>Covered constant routines: <c>data_size</c>, <c>type_id</c>, <c>type_name</c>,
/// <c>module_name</c>, <c>full_type_name</c>, <c>member_variable_count</c>,
/// <c>is_generic</c>, <c>type_kind</c>.</para>
///
/// <para>For bodies with unbound generic type parameters (e.g. <c>T.data_size()</c> before
/// monomorphization), <see cref="GenericAstRewriter"/> folds these during its substitution
/// rewrite. This pass handles the concrete-type residue left in instantiated or non-generic bodies.</para>
/// </summary>
internal sealed class BuilderQueryInliningPass : AstRewriter
{
    private readonly TypeRegistry _registry;

    private readonly DesugaringContext? _ctx;

    private readonly Dictionary<string, Statement>? _ownedVariantBodies;

    // Tracks the enclosing routine name while walking — used for source_routine() / source_module().
    private string _currentRoutineName = "<unknown>";
    private string _currentRoutineModule = "";

    // The build's target and mode: what target_os()/target_arch()/word_size()/page_size()/cache_line()/
    // build_mode() fold to at their call sites.
    private readonly TargetConfig _target;
    private readonly RvBuildMode _buildMode;

    /// <summary>Creates a pass instance backed by a full <see cref="DesugaringContext"/>.</summary>
    internal BuilderQueryInliningPass(DesugaringContext ctx)
    {
        _ctx = ctx;
        _registry = ctx.Registry;
        _target = ctx.Target;
        _buildMode = ctx.BuildMode;
    }

    /// <summary>
    /// Creates a pass instance from a <see cref="TypeRegistry"/> alone (no desugaring context).
    /// Supports <see cref="Run"/> and <see cref="RunOnVariantBodies"/> only.
    /// </summary>
    internal BuilderQueryInliningPass(TypeRegistry registry,
        Dictionary<string, Statement>? variantBodies = null, TargetConfig? target = null,
        RvBuildMode buildMode = RvBuildMode.Debug)
    {
        _registry = registry;
        _ownedVariantBodies = variantBodies;
        _target = target ?? TargetConfig.Build;
        _buildMode = buildMode;
    }

    private static readonly HashSet<string> _foldableRoutines =
        new(comparer: StringComparer.Ordinal)
        {
            RuntimeContract.DataSize,
            "type_id",
            RuntimeContract.Dispatch.StoredTypeHash,
            "type_name",
            "module_name",
            "full_type_name",
            "member_variable_count",
            "is_generic",
            "is_in_flight",
            "type_kind",
            RuntimeContract.ReachesEntity,
            RuntimeContract.IsEntityType,
            RuntimeContract.IsLinkToken,
            RuntimeContract.SharesEntityAcrossTasks,
            RuntimeContract.BlockSize
        };

    private static readonly HashSet<string> _sourceLocationRoutines =
        new(comparer: StringComparer.Ordinal)
        {
            "source_file",
            "source_line",
            "source_column",
            "source_routine",
            "source_module",
            "source_text",
            "caller_file",
            "caller_line",
            "caller_routine"
        };

    /// <summary>
    /// Returns true if <paramref name="routineName"/> is a BuilderQuery constant routine that
    /// can be folded to a literal. Used by <see cref="GenericAstRewriter"/> to gate its own fold.
    /// </summary>
    internal static bool IsFoldable(string routineName)
    {
        return _foldableRoutines.Contains(item: routineName);
    }

    // Lazily looked up once per pass instance
    private TypeSymbol? _u64Type;
    private TypeSymbol? _s64Type;
    private TypeSymbol? _textType;
    private TypeSymbol? _boolType;
    private TypeSymbol? _byteSizeType;

    // Set per-body in RunOnInstantiatedGenericBodies so that
    // ResolveReceiverType can resolve unbound generic params (e.g. T -> System.Byte).
    private Dictionary<string, TypeSymbol>? _currentTypeSubs;

    //  Public entry points

    /// <summary>
    /// Runs the pass on all routine declarations in <paramref name="program"/>.
    /// </summary>
    public void Run(Program program)
    {
        // Extract module name from program's ModuleDeclaration (if any)
        string programModule = "";
        foreach (ISyntaxTreeNode decl in program.Declarations)
        {
            if (decl is ModuleDeclaration mod)
            {
                programModule = mod.Path;
                break;
            }
        }

        for (int i = 0; i < program.Declarations.Count; i++)
        {
            switch (program.Declarations[index: i])
            {
                case RoutineDeclaration r:
                {
                    _currentRoutineName = r.Name;
                    _currentRoutineModule = programModule;
                    Statement newBody = VisitStatement(stmt: r.Body);
                    if (!ReferenceEquals(objA: newBody, objB: r.Body))
                    {
                        program.Declarations[index: i] = r with { Body = newBody };
                    }

                    break;
                }

                case EntityDeclaration { GenericParameters: not { Count: > 0 } } e:
                    LowerMemberList(members: e.Members, module: programModule);
                    break;

                case RecordDeclaration { GenericParameters: not { Count: > 0 } } rec:
                    LowerMemberList(members: rec.Members, module: programModule);
                    break;

                case CrashableDeclaration cr:
                    LowerMemberList(members: cr.Members, module: programModule);
                    break;
            }
        }
    }

    /// <summary>
    /// Folds BS constant calls in all synthesized bodies in
    /// <see cref="DesugaringContext.VariantBodies"/>.
    /// Called from <see cref="DesugaringPipeline.RunGlobal"/> after variant bodies are generated.
    /// </summary>
    public void RunOnVariantBodies()
    {
        Dictionary<string, Statement> bodies = _ctx?.VariantBodies ?? _ownedVariantBodies ??
            throw new InvalidOperationException(message: "No variant bodies available");
        foreach (string key in bodies.Keys.ToList())
        {
            Statement body = bodies[key: key];
            Statement lowered = VisitStatement(stmt: body);
            if (!ReferenceEquals(objA: lowered, objB: body))
            {
                bodies[key: key] = lowered;
            }
        }
    }

    /// <summary>
    /// Folds BS constant calls in all instantiated generic bodies in
    /// <see cref="DesugaringContext.InstantiatedGenericBodies"/>.
    /// Called from <see cref="DesugaringPipeline.RunGlobal"/> after
    /// <c>GenericMonomorphizationPass</c> populates the map.
    /// </summary>
    public void RunOnInstantiatedGenericBodies()
    {
        RunOnInstantiatedGenericBodies(bodies: _ctx!.InstantiatedGenericBodies);
    }

    /// <summary>
    /// Inlines builder-query GMCEs in the GIVEN body map. Warm-restore passes a SEPARATE <c>freshBodies</c>
    /// dict so the lowering survives the merge-back into the shared instantiation map (see
    /// <c>GenericCallLoweringPass.RunOnInstantiatedGenericBodies(Dictionary)</c> for why running on the
    /// shared map strands fresh-body lowering). Cold passes the shared map (freshBodies IS the map).
    /// </summary>
    public void RunOnInstantiatedGenericBodies(Dictionary<string, MonomorphizedBody> bodies)
    {
        foreach (string key in bodies.Keys.ToList())
        {
            MonomorphizedBody entry = bodies[key: key];
            if (entry.IsSynthesized)
            {
                continue; // pure-synthesized: no AST to walk
            }

            _currentTypeSubs = entry.TypeSubs;
            Statement lowered = VisitStatement(stmt: entry.Ast.Body);
            _currentTypeSubs = null;
            if (!ReferenceEquals(objA: lowered, objB: entry.Ast.Body))
            {
                bodies[key: key] = entry with { Ast = entry.Ast with { Body = lowered } };
            }
        }
    }

    //  Member list helper

    private void LowerMemberList(List<SyntaxTree.Declaration> members, string module = "")
    {
        for (int j = 0; j < members.Count; j++)
        {
            if (members[index: j] is not RoutineDeclaration m)
            {
                continue;
            }

            _currentRoutineName = m.Name;
            _currentRoutineModule = module;
            Statement newBody = VisitStatement(stmt: m.Body);
            if (!ReferenceEquals(objA: newBody, objB: m.Body))
            {
                members[index: j] = m with { Body = newBody };
            }
        }
    }

    //  Real transforms — the only nodes this pass rewrites

    /// <summary>
    /// A zero-arg <see cref="CallExpression"/> is the ONLY node this pass rewrites: it folds either a
    /// standalone source-location constant call (<c>source_file</c>/<c>source_line</c>/...) or a zero-arg
    /// BuilderQuery constant memberRoutine call (<c>data_size</c>/<c>type_id</c>/...) to a literal — each
    /// tried on the RAW call BEFORE its children are visited, matching the original walk order. When
    /// neither fold applies the base rewrites the callee/arguments; the mutable resolution metadata that
    /// <c>with</c> drops is then re-copied onto the rebuilt node.
    /// </summary>
    protected override Expression VisitCall(CallExpression e)
    {
        // Source location constant-call folding (standalone calls, not memberRoutine calls).
        if (TryFoldSourceLocationCall(expr: e) is { } slFolded)
        {
            return slFolded;
        }

        // Build-information call folding (target_os/build_mode/...): the builder writes no body for these.
        if (TryFoldBuildInfoCall(call: e) is { } biFolded)
        {
            return biFolded;
        }

        // BuilderQuery constant-call folding.
        if (TryFoldBuilderQueryCall(expr: e) is { } bqFolded)
        {
            return bqFolded;
        }

        Expression rewrittenExpr = base.VisitCall(e: e);
        // Unchanged: no metadata to preserve.
        if (ReferenceEquals(objA: rewrittenExpr, objB: e))
        {
            return rewrittenExpr;
        }

        // ResolvedRoutine/ResolvedType/etc. are mutable {get;set;} properties — `with` drops them.
        var rewritten = (CallExpression)rewrittenExpr;
        rewritten.ResolvedRoutine = e.ResolvedRoutine;
        rewritten.LoweringKind = e.LoweringKind;
        rewritten.ConstructedType = e.ConstructedType;
        rewritten.TypeArguments = e.TypeArguments;
        rewritten.ResolvedType = e.ResolvedType;
        return rewritten;
    }

    /// <summary>
    /// Extends the base expression dispatch with the node kind the base does not cover
    /// (<see cref="CarrierPayloadExpression"/>) so BuilderQuery calls nested inside it are still folded.
    /// </summary>
    public override Expression VisitExpression(Expression expr)
    {
        switch (expr)
        {
            case CarrierPayloadExpression cpe:
            {
                Expression c = VisitExpression(expr: cpe.Carrier);
                return ReferenceEquals(objA: c, objB: cpe.Carrier)
                    ? expr
                    : cpe with { Carrier = c };
            }

            default:
                return base.VisitExpression(expr: expr);
        }
    }

    //  Fold matchers

    // Folds a standalone source-location constant call (source_file/source_line/...), or null.
    private LiteralExpression? TryFoldSourceLocationCall(Expression expr)
    {
        if (expr is CallExpression
            {
                Callee: IdentifierExpression { Name: var slName },
                Arguments: { Count: 0 }
            } slCall && _sourceLocationRoutines.Contains(item: slName))
        {
            EnsureTypes();
            return FoldSourceLocationCall(routineName: slName, callSite: slCall.Location);
        }

        return null;
    }

    // The standalone BuilderQuery routines that report the build itself. Each is a build-time constant, and the
    // builder registers only their signature, so every call is folded here to the value (a call left standing
    // would name a routine nothing defines).
    private static readonly HashSet<string> _buildInfoRoutines =
        new(comparer: StringComparer.Ordinal)
        {
            "target_os",
            "target_arch",
            "builder_version",
            "build_timestamp",
            "build_mode",
            "page_size",
            "cache_line",
            "word_size"
        };

    // The one timestamp every build_timestamp() call of this build reports.
    private static readonly string _buildTimestamp =
        DateTime.UtcNow.ToString(format: "yyyy-MM-dd'T'HH:mm:ss'Z'",
            provider: System.Globalization.CultureInfo.InvariantCulture);

    // Folds a zero-arg build-information call (target_os/build_mode/...) to its value, or null.
    private Expression? TryFoldBuildInfoCall(CallExpression call)
    {
        if (call is not { Callee: IdentifierExpression { Name: var name }, Arguments.Count: 0 } ||
            !_buildInfoRoutines.Contains(item: name) ||
            call.ResolvedRoutine is { } resolved && resolved.Module != "BuilderQuery")
        {
            return null;
        }

        EnsureTypes();
        SourceLocation loc = call.Location;
        switch (name)
        {
            case "target_os" when _textType != null:
                return MakeLiteralText(value: _target.TargetOS, type: _textType, loc: loc);
            case "target_arch" when _textType != null:
                return MakeLiteralText(value: _target.TargetArch, type: _textType, loc: loc);
            case "builder_version" when _textType != null:
                return MakeLiteralText(
                    value: Builder.Frontends.Languages.For(language: _registry.Language).Version,
                    type: _textType,
                    loc: loc);
            case "build_timestamp" when _textType != null:
                return MakeLiteralText(value: _buildTimestamp, type: _textType, loc: loc);
            case "page_size" or "cache_line" or "word_size" when _u64Type != null && _byteSizeType != null:
            {
                ulong bytes = name switch
                {
                    "page_size" => (ulong)_target.PageSize,
                    "cache_line" => (ulong)_target.CacheLineSize,
                    _ => (ulong)(_target.PointerBitWidth / 8)
                };
                return MakeByteSizeCreator(value: bytes,
                    u64Type: _u64Type,
                    byteSizeType: _byteSizeType,
                    loc: loc);
            }
            case "build_mode":
            {
                if (_registry.LookupType(name: "BuilderQuery.BuildMode") is not ChoiceTypeSymbol modeChoice)
                {
                    return null;
                }

                string caseName = _buildMode switch
                {
                    RvBuildMode.Release => "RELEASE",
                    RvBuildMode.ReleaseTime => "RELEASE_TIME",
                    RvBuildMode.ReleaseSpace => "RELEASE_SPACE",
                    _ => "DEBUG"
                };
                ChoiceCaseInfo? found = modeChoice.Cases.FirstOrDefault(predicate: c => c.Name == caseName);
                return found == null
                    ? null
                    : MakeLiteralS64(value: found.ComputedValue, type: modeChoice, loc: loc);
            }
            default:
                return null;
        }
    }

    // Folds a zero-arg BuilderQuery constant memberRoutine call (data_size/type_id/...), or null.
    private Expression? TryFoldBuilderQueryCall(Expression expr)
    {
        if (expr is CallExpression
            {
                Callee: MemberExpression { MemberName: var routineName } bsCallee,
                Arguments: { Count: 0 }
            } bsCall && _foldableRoutines.Contains(item: routineName))
        {
            TypeSymbol? receiverType = ResolveReceiverType(receiver: bsCallee.Object);
            if (receiverType != null)
            {
                return FoldBsCall(routineName: routineName,
                    type: receiverType,
                    loc: bsCall.Location,
                    receiverIsInFlight: bsCallee.Object.IsInFlight);
            }
        }

        return null;
    }

    //  Type resolution

    /// <summary>Whether <paramref name="type"/> still has a type parameter in its arguments, at any depth.</summary>
    private static bool ContainsTypeParameter(TypeSymbol type)
    {
        return type is GenericParameterTypeSymbol ||
               type.TypeArguments is { Count: > 0 } args && args.Any(predicate: ContainsTypeParameter);
    }

    /// <summary>
    /// Resolves the <see cref="TypeSymbol"/> for the receiver of a potential BS call.
    /// Returns null when the receiver is an unbound generic type parameter (can't fold).
    /// </summary>
    private TypeSymbol? ResolveReceiverType(Expression receiver)
    {
        // 1. Use the expression's ResolvedType if it's a concrete (non-generic-param) type. A type built over a
        //    parameter (`Check[T]` in a generic body) is not concrete yet: its `T` arm would count no bytes, so it
        //    DEFERS like a bare parameter, and the fold re-runs on the concrete body after monomorphization.
        if (receiver.ResolvedType is { } rt and not GenericParameterTypeSymbol)
        {
            return ContainsTypeParameter(type: rt)
                ? null
                : rt;
        }

        // 1b. ResolvedType is a generic param -> look it up in the current body's TypeSubs
        //     (e.g. T in List[T].getitem! body with TypeSubs {T -> System.Byte, I -> System.S64}).
        if (receiver.ResolvedType is GenericParameterTypeSymbol gp)
        {
            if (_currentTypeSubs != null &&
                _currentTypeSubs.TryGetValue(key: gp.Name, value: out TypeSymbol? subFromSubs))
            {
                return subFromSubs;
            }

            // Still an UNBOUND parameter (no substitution available): DEFER — the fold re-runs on the
            // concrete owner post-monomorphization. Must NOT fall through to the global LookupType below,
            // which a same-named user `record T` would hijack: `T.data_size()` in `Transmitter[T].transmit` would
            // fold to the RECORD's size (4) instead of the real element's (8), a too-small channel/buffer
            // allocation → heap overflow ([[generic-parameter identity = SLOT]]).
            return null;
        }

        // 2. Look up an identifier as a type name (handles post-monomorphization identifiers
        //    like IdentifierExpression("System.Byte") produced by GenericAstRewriter).
        if (receiver is IdentifierExpression { Name: var idName })
        {
            // If identifier name is a generic param name, resolve via TypeSubs first.
            if (_currentTypeSubs != null &&
                _currentTypeSubs.TryGetValue(key: idName, value: out TypeSymbol? subByName))
            {
                return subByName;
            }

            return _registry.LookupType(name: idName);
        }

        // 3. TypeExpression used as the receiver (e.g. in type-level memberRoutine calls).
        if (receiver is TypeExpression { Name: var teName })
        {
            if (_currentTypeSubs != null &&
                _currentTypeSubs.TryGetValue(key: teName, value: out TypeSymbol? teSub))
            {
                return teSub;
            }

            return _registry.LookupType(name: teName);
        }

        return null;
    }

    //  Source location folding

    private LiteralExpression? FoldSourceLocationCall(string routineName, SourceLocation callSite)
    {
        return routineName switch
        {
            "source_file" or "caller_file" when _textType != null => MakeLiteralText(
                value: callSite.FileName,
                type: _textType,
                loc: callSite),
            "source_line" or "caller_line" when _s64Type != null => MakeLiteralS64(
                value: callSite.Line,
                type: _s64Type,
                loc: callSite),
            "source_column" when _s64Type != null => MakeLiteralS64(value: callSite.Column,
                type: _s64Type,
                loc: callSite),
            "source_routine" or "caller_routine" when _textType != null => MakeLiteralText(
                value: _currentRoutineName,
                type: _textType,
                loc: callSite),
            "source_module" when _textType != null => MakeLiteralText(value: _currentRoutineModule,
                type: _textType,
                loc: callSite),
            "source_text" when _textType != null => MakeLiteralText(value: "<expr>",
                type: _textType,
                loc: callSite),
            _ => null
        };
    }

    //  Constant computation

    /// <summary>
    /// Returns a folded <see cref="LiteralExpression"/> for the given BuilderQuery constant
    /// routine on <paramref name="type"/>, or null if the routine is not supported or required
    /// types are not yet registered.
    /// </summary>
    private Expression? FoldBsCall(string routineName, TypeSymbol type, SourceLocation loc,
        bool receiverIsInFlight = false)
    {
        EnsureTypes();
        // A name question about a shared entity's handle is about the entity. Its size and id stay the handle's.
        if (routineName is "type_name" or "full_type_name" or "module_name")
        {
            type = _registry.ReflectedType(type: type);
        }
        string inFlightPrefix = receiverIsInFlight && type is EntityTypeSymbol
            ? "?"
            : "";
        switch (routineName)
        {
            case RuntimeContract.DataSize when _u64Type != null && _byteSizeType != null:
                return MakeByteSizeCreator(value: CalculateDataSizeForType(type: type),
                    u64Type: _u64Type,
                    byteSizeType: _byteSizeType,
                    loc: loc);

            case "type_id" when _u64Type != null:
                return MakeLiteralU64(value: TypeIdHelper.ComputeTypeId(type: type),
                    type: _u64Type,
                    loc: loc);

            case RuntimeContract.Dispatch.StoredTypeHash when _u64Type != null:
                return MakeLiteralU64(value: TypeRegistry.DispatchTypeHash(type: type),
                    type: _u64Type,
                    loc: loc);

            case "type_name" when _textType != null:
            {
                // Defer when receiver is still a generic definition (no type subs available):
                // GenericMonomorphizationPass will fold per concrete instance later, producing
                // the correct "List[S64]" form (full_type_name gives "System.List[System.S64]").
                // Folding here would bake the bare "List".
                if (type.IsGenericDefinition && _currentTypeSubs == null)
                {
                    return null;
                }

                return MakeLiteralText(value: inFlightPrefix + _registry.Rules.SurfaceText(text: GetShortTypeName(type: type)),
                    type: _textType,
                    loc: loc);
            }

            case "module_name" when _textType != null:
                return MakeLiteralText(value: type.Module ?? "", type: _textType, loc: loc);

            case "full_type_name" when _textType != null:
                if (type.IsGenericDefinition && _currentTypeSubs == null)
                {
                    return null;
                }

                return MakeLiteralText(
                    value: InsertInFlightMark(fullName: _registry.Rules.SurfaceText(text: GetFullTypeName(type: type)),
                        mark: inFlightPrefix),
                    type: _textType,
                    loc: loc);

            case "member_variable_count" when _s64Type != null:
                return FoldMemberVariableCount(type: type, loc: loc);

            case "is_generic" when _boolType != null:
                return FoldIsGeneric(type: type, loc: loc);

            case "is_in_flight" when _boolType != null:
                return FoldIsInFlight(type: type,
                    receiverIsInFlight: receiverIsInFlight,
                    loc: loc);

            case "type_kind":
                return FoldTypeKind(type: type, loc: loc);

            case RuntimeContract.ReachesEntity when _boolType != null:
            {
                bool reaches = HandleReach.Reaches(type: type);
                return new LiteralExpression(Value: reaches,
                    LiteralType: reaches
                        ? TokenType.True
                        : TokenType.False,
                    Location: loc) { ResolvedType = _boolType };
            }

            case RuntimeContract.IsEntityType when _boolType != null:
            {
                bool entity = type is EntityTypeSymbol;
                return new LiteralExpression(Value: entity,
                    LiteralType: entity
                        ? TokenType.True
                        : TokenType.False,
                    Location: loc) { ResolvedType = _boolType };
            }

            case RuntimeContract.IsLinkToken when _boolType != null:
            {
                bool linkToken = ImplicitToken.IsLinkToken(type: type);
                return new LiteralExpression(Value: linkToken,
                    LiteralType: linkToken
                        ? TokenType.True
                        : TokenType.False,
                    Location: loc) { ResolvedType = _boolType };
            }

            case RuntimeContract.SharesEntityAcrossTasks when _boolType != null:
            {
                bool shares = _registry.TasksCross && HandleReach.Reaches(type: type);
                return new LiteralExpression(Value: shares,
                    LiteralType: shares
                        ? TokenType.True
                        : TokenType.False,
                    Location: loc) { ResolvedType = _boolType };
            }

            case RuntimeContract.BlockSize when _s64Type != null:
                return MakeLiteralS64(value: type is EntityTypeSymbol block
                        ? block.HeapBlockSize(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes)
                        : -1,
                    type: _s64Type,
                    loc: loc);

            default:
                return null;
        }
    }

    // Folds `member_variable_count` to an S64 literal of the type's declared member count.
    private LiteralExpression FoldMemberVariableCount(TypeSymbol type, SourceLocation loc)
    {
        long count = type switch
        {
            TupleTypeSymbol t => t.MemberVariables.Count,
            ChoiceTypeSymbol ch => ch.Cases.Count,
            FlagsTypeSymbol f => f.Members.Count,
            VariantTypeSymbol v => v.Members.Count,
            RecordTypeSymbol r => r.MemberVariables.Count,
            EntityTypeSymbol e => e.MemberVariables.Count,
            _ => 0L
        };
        return MakeLiteralS64(value: count, type: _s64Type!, loc: loc);
    }

    // Folds `is_generic` to a Bool literal.
    private LiteralExpression FoldIsGeneric(TypeSymbol type, SourceLocation loc)
    {
        bool isGen = type.IsGenericDefinition;
        return new LiteralExpression(Value: isGen,
            LiteralType: isGen
                ? TokenType.True
                : TokenType.False,
            Location: loc) { ResolvedType = _boolType };
    }

    // Folds `is_in_flight` to a Bool literal (true only for an in-flight entity receiver).
    private LiteralExpression FoldIsInFlight(TypeSymbol type, bool receiverIsInFlight,
        SourceLocation loc)
    {
        bool inFlight = receiverIsInFlight && type is EntityTypeSymbol;
        return new LiteralExpression(Value: inFlight,
            LiteralType: inFlight
                ? TokenType.True
                : TokenType.False,
            Location: loc) { ResolvedType = _boolType };
    }

    // Folds `type_kind` to the matching TypeKind choice case, or null if unresolvable.
    private LiteralExpression? FoldTypeKind(TypeSymbol type, SourceLocation loc)
    {
        // TypeKind lives in `module BuilderQuery` — qualify (bare lookup relied on the short-name scan).
        TypeSymbol? tkType = _registry.LookupType(name: "BuilderQuery.TypeKind");
        if (tkType is not ChoiceTypeSymbol tkChoice)
        {
            return null;
        }

        // Wrappers (Retained/Modifying/etc) report the inner type's kind.
        TypeSymbol kindType = WrapperShape.InnerOf(type: type) ?? type;
        string caseName = kindType.Category switch
        {
            TypeCategory.Record => "RECORD",
            TypeCategory.Entity => "ENTITY",
            TypeCategory.Crashable => "CRASHABLE",
            TypeCategory.Choice => "CHOICE",
            TypeCategory.Variant => "VARIANT",
            TypeCategory.Flags => "FLAGS",
            TypeCategory.Routine => "ROUTINE",
            TypeCategory.Protocol => "PROTOCOL",
            _ => throw new InvalidOperationException(
                message:
                $"Unhandled TypeCategory '{kindType.Category}' in type_kind BuilderQuery mapping.")
        };
        ChoiceCaseInfo? found = tkChoice.Cases.FirstOrDefault(predicate: c => c.Name == caseName);
        if (found == null)
        {
            return null;
        }

        // Emit as S64 literal with ResolvedType = TypeKind (choice), mirrors WiredRoutinePass.
        return MakeLiteralS64(value: found.ComputedValue, type: tkType, loc: loc);
    }

    private void EnsureTypes()
    {
        _u64Type ??= _registry.LookupType(name: "U64");
        _s64Type ??= _registry.LookupType(name: "S64");
        _textType ??= _registry.LookupType(name: "Text");
        _boolType ??= _registry.LookupType(name: "Bool");
        _byteSizeType ??= _registry.LookupType(name: "ByteSize");
    }

    //  Literal factory helpers

    private static LiteralExpression MakeLiteralU64(ulong value, TypeSymbol type, SourceLocation loc)
    {
        return new LiteralExpression(Value: value,
            LiteralType: TokenType.U64Literal,
            Location: loc) { ResolvedType = type };
    }

    private static CreatorExpression MakeByteSizeCreator(ulong value, TypeSymbol u64Type,
        TypeSymbol byteSizeType, SourceLocation loc)
    {
        return MakeByteSizeCreatorPublic(value: value,
            u64Type: u64Type,
            byteSizeType: byteSizeType,
            loc: loc);
    }

    internal static CreatorExpression MakeByteSizeCreatorPublic(ulong value, TypeSymbol u64Type,
        TypeSymbol byteSizeType, SourceLocation loc)
    {
        LiteralExpression u64Lit = MakeLiteralU64(value: value, type: u64Type, loc: loc);
        return new CreatorExpression(TypeName: "ByteSize",
            TypeArguments: null,
            MemberVariables: [("value", u64Lit)],
            Location: loc) { ResolvedType = byteSizeType };
    }

    private static LiteralExpression MakeLiteralS64(long value, TypeSymbol type, SourceLocation loc)
    {
        return new LiteralExpression(Value: value,
            LiteralType: TokenType.S64Literal,
            Location: loc) { ResolvedType = type };
    }

    private static LiteralExpression MakeLiteralText(string value, TypeSymbol type,
        SourceLocation loc)
    {
        return new LiteralExpression(Value: value,
            LiteralType: TokenType.TextLiteral,
            Location: loc) { ResolvedType = type };
    }

    private string GetShortTypeName(TypeSymbol type)
    {
        if (type is GenericParameterTypeSymbol gp)
        {
            return _currentTypeSubs != null &&
                   _currentTypeSubs.TryGetValue(key: gp.Name, value: out TypeSymbol? sub)
                ? GetShortTypeName(type: sub)
                : gp.Name;
        }

        // A shared entity's handle is named as the entity, a type argument too (`List[Node]`, `Optional[Node]`).
        type = _registry.ReflectedType(type: type);

        // A routine type's signature is its name (`Callable[(S32,), S32]`), not type arguments.
        if (type is RoutineTypeSymbol)
        {
            return type.Name;
        }

        if (type.TypeArguments is not { Count: > 0 } args)
        {
            return type.BareName;
        }

        string argList =
            string.Join(separator: ", ", values: args.Select(selector: GetShortTypeName));
        return $"{type.BareName}[{argList}]";
    }

    private static string InsertInFlightMark(string fullName, string mark)
    {
        if (mark.Length == 0)
        {
            return fullName;
        }

        int dot = fullName.LastIndexOf(value: '.');
        return dot < 0
            ? mark + fullName
            : fullName[..(dot + 1)] + mark + fullName[(dot + 1)..];
    }

    private string GetFullTypeName(TypeSymbol type)
    {
        if (type is GenericParameterTypeSymbol gp)
        {
            return _currentTypeSubs != null &&
                   _currentTypeSubs.TryGetValue(key: gp.Name, value: out TypeSymbol? sub)
                ? GetFullTypeName(type: sub)
                : gp.Name;
        }

        type = _registry.ReflectedType(type: type);
        if (type is RoutineTypeSymbol)
        {
            return type.Name;
        }

        string baseName = string.IsNullOrEmpty(value: type.Module) ||
                          _registry.Language == Language.Mielia && type.Module == "System"
            ? type.BareName
            : $"{type.Module}.{type.BareName}";
        if (type.TypeArguments is not { Count: > 0 } args)
        {
            return baseName;
        }

        string argList =
            string.Join(separator: ", ", values: args.Select(selector: GetFullTypeName));
        return $"{baseName}[{argList}]";
    }

    //  Data size computation (single source of truth — also used by GenericAstRewriter's fold)

    /// <summary>
    /// Returns the byte size of <paramref name="type"/> as seen by collection pointer arithmetic.
    /// </summary>
    internal static ulong CalculateDataSizeForType(TypeSymbol type)
    {
        return type switch
        {
            // Tuple is a RecordTypeSymbol (item0/item1/... members) — delegate to SizeBytes like records.
            // `element_count * 8` was wrong for tuples holding a non-8-byte element (e.g. a Text=24).
            TupleTypeSymbol t => (ulong)t.SizeBytes(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes),
            // Variant is a tagged union: tag + MAX arm payload (not sum). Delegate to SizeBytes.
            // Variant is a RecordTypeSymbol subclass, so it MUST precede the Record arms below.
            VariantTypeSymbol v => (ulong)v.SizeBytes(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes),
            RecordTypeSymbol { BackendType: not null } r => LlvmBackendTypeSize(
                llvmType: r.BackendType),
            // Delegate to the SAME size function codegen uses (RecordTypeSymbol.SizeBytes) so the List
            // element stride matches the actual struct layout. `member_count * 8` was wrong for any
            // record with a non-8-byte member (a nested value-record like Text=24, or i32/i128).
            RecordTypeSymbol r => (ulong)r.SizeBytes(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes),
            // A heap pointer (Crashable, an entity subclass, included).
            EntityTypeSymbol => (ulong)Builder.Targeting.TargetConfig.Build.PointerBytes,
            // A routine value is two pointers (the routine and what it is bound to). Counted as 0, a heap cell made
            // for one (a Work's recipe argument) was a 0-byte block the 16-byte store overran.
            RoutineTypeSymbol r => (ulong)r.SizeBytes(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes),
            _ => 0
        };
    }

    /// <summary>
    /// Returns the byte size of an LLVM scalar type string from an <c>@llvm("...")</c> annotation.
    /// </summary>
    private static ulong LlvmBackendTypeSize(string llvmType)
    {
        return llvmType.Trim() switch
        {
            "void" => 0,
            "i1" or "i8" => 1,
            "i16" or "half" => 2,
            "i32" or "float" => 4,
            "i64" or "double" => 8,
            "ptr" => (ulong)Builder.Targeting.TargetConfig.Build.PointerBytes,
            "i128" or "fp128" => 16,
            var s when s.StartsWith(value: '[') => ParseLlvmArraySize(arrayType: s),
            var s when s.Contains(value: '{') => 0,
            // Arbitrary-width integer `iN` (i256/i512/i1024 — the wide U*/S* numeric types): ceil(N/8).
            // These reach here only in the non-pruned base, which force-builds data_size() for every width.
            var s when s.Length > 1 && s[index: 0] == 'i' &&
                       int.TryParse(s: s[1..], result: out int bits) &&
                       bits > 0 => (ulong)((bits + 7) / 8),
            _ => throw new InvalidOperationException(
                message:
                $"Unknown LLVM type '{llvmType}' in LlvmBackendTypeSize — cannot determine byte size.")
        };
    }

    private static ulong ParseLlvmArraySize(string arrayType)
    {
        int xIdx = arrayType.IndexOf(value: " x ", comparisonType: StringComparison.Ordinal);
        if (xIdx < 0)
        {
            return 0;
        }

        string countPart = arrayType[1..xIdx]
           .Trim();
        string elemPart = arrayType[(xIdx + 3)..]
                         .TrimEnd(trimChar: ']')
                         .Trim();
        if (!ulong.TryParse(s: countPart, result: out ulong count))
        {
            return 0;
        }

        return count * LlvmBackendTypeSize(llvmType: elemPart);
    }
}
