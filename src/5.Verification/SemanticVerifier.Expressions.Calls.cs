using Builder.Tokenizer;
using Builder.Diagnostics;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Verification;

public sealed partial class SemanticVerifier
{
    private const string StartRoutineName = "start";

    private const string UseWhenHint =
        "Use 'when' to match the result, or '??' to provide a default.";

    private const string NoneTypeName = "None";
    private const string ModifyMemberRoutineName = "modify";

    /// <summary>
    /// Enforces the realm gate at a free-routine call site: a FOREIGN routine (C extern / LLVM intrinsic)
    /// must be called with its realm qualifier (`C::name(...)` / `LLVM::name(...)`), and a `C::`/`LLVM::`
    /// qualifier must resolve to a routine of that realm. `RV::`/`ME::` qualifiers (native cross-realm
    /// references) are allowed through. Reports a diagnostic when the call is illegal.
    /// </summary>
    private void CheckCallRealm(IdentifierExpression callee, RoutineInfo routine,
        SourceLocation location)
    {
        if (routine.IsForeign && UnsafeSurfaceIsBarred())
        {
            // A foreign routine declared in such a program has its error at the declaration already: its calls are
            // not reported again.
            if (UnsafeSurfaceIsBarredIn(filePath: routine.Location?.FileName))
            {
                return;
            }

            string realm = routine.Realm == RoutineRealm.C
                ? "C"
                : "LLVM";
            ReportError(code: SemanticDiagnosticCode.MieliaNoCInterop,
                message:
                $"You call the foreign routine '{realm}::{routine.Name}' here, but a {_registry.Rules.Name} program " +
                "cannot reach it directly. Call it from a `.rvr` module and import that module from this program." +
                WrappingCNote,
                location: location);
            return;
        }

        string? tag = callee.Realm;
        if (tag == null)
        {
            if (routine.IsForeign)
            {
                string realm = routine.Realm == RoutineRealm.C
                    ? "C"
                    : "LLVM";
                // `import Module.C::name` lifts the qualifier requirement for that one routine — a bare
                // call is then legitimate (the import is the explicit realm-crossing opt-in).
                if (_importedForeignAliases.Contains(item: $"{realm}::{routine.Name}"))
                {
                    return;
                }

                ReportError(code: SemanticDiagnosticCode.DirectWiredRoutineCall,
                    message:
                    $"Foreign routine '{routine.Name}' lives in the {realm} realm — call it as " +
                    $"'{realm}::{routine.Name}(...)', or bring it into scope with " +
                    $"'import <module>.{realm}::{routine.Name}'.",
                    location: location);
            }

            return;
        }

        if (tag is "C" or "LLVM")
        {
            RoutineRealm expected = tag == "C"
                ? RoutineRealm.C
                : RoutineRealm.LLVM;
            if (routine.Realm != expected)
            {
                ReportError(code: SemanticDiagnosticCode.DirectWiredRoutineCall,
                    message: $"'{tag}::{routine.Name}' does not name {Article.For(name: tag)} {tag} routine.",
                    location: location);
            }
        }
    }

    /// <summary>
    /// The buildtime metadata-reflection intrinsics (`nameof`/`orderof`/`typeof`/`typeidof`/`valueof`/
    /// `placeof`/`sizeof`). Each reads a buildtime property off the active `expand` handle (or, for
    /// `sizeof`/`typeof`, a type). Folded off the unroll context at monomorphization; see
    /// <c>GenericAstRewriter.FoldMetadataIntrinsic</c>.
    /// </summary>
    internal static bool IsMetadataIntrinsic(string name)
    {
        return name is "nameof" or "orderof" or "typeof" or "typeidof" or "valueof" or "placeof"
            or "sizeof" or "visibilityof";
    }

    /// <summary>
    /// Analyzes a buildtime metadata intrinsic call (`nameof(m)`, `sizeof(T)`, …). The argument is an
    /// expand handle or a type name; either way its concrete value only exists at monomorphization, so
    /// the intrinsic types leniently (like the old dot-projection) and the real fold runs at instantiation.
    /// </summary>
    private TypeSymbol AnalyzeMetadataIntrinsic(string name)
    {
        return name switch
        {
            "nameof" => _registry.LookupType(name: "Text") ?? ErrorTypeSymbol.Instance,
            "orderof" or "typeidof" or "placeof" or "sizeof" =>
                _registry.LookupType(name: "U64") ?? ErrorTypeSymbol.Instance,
            // `visibilityof(m)` yields the member's OPEN/POSTED/SECRET visibility as the existing
            // `Visibility` choice (BuilderQuery), narrowed by `is SECRET` etc. at the use site. Resolve
            // through imports (Visibility lives in BuilderQuery, not System) so the matched value is the
            // concrete choice type — that lets the `is SECRET` pattern bind the case directly instead of
            // resolving `SECRET` as a bare type via the cross-module short-name scan.
            "visibilityof" => LookupTypeWithImports(name: "Visibility") ?? ErrorTypeSymbol.Instance,
            "valueof" => _registry.LookupType(name: "S32") ?? ErrorTypeSymbol.Instance,
            // `typeof(m)` in expression position is a buildtime typewise receiver (deferred, like the
            // old `${m.type}`): the real type only exists post-monomorph.
            _ => ErrorTypeSymbol.Instance
        };
    }

    private TypeSymbol AnalyzeCallExpression(CallExpression call, TypeSymbol? expectedType = null)
    {
        // `destruct` is the builder's to call: a program's value is torn down at its scope's end, or now with
        // `drop x`. Only a type's own `destruct` body calls its members' `destruct`.
        if (call.Callee is MemberExpression { MemberName: Declaration.RuntimeContract.Destroy, Object: { } torn } &&
            call.Arguments.Count == 0 && IsProgramFile(filePath: call.Location.FileName) &&
            _currentRoutine?.Name != Declaration.RuntimeContract.Destroy)
        {
            string value = torn is IdentifierExpression named ? named.Name : "the value";
            ReportError(code: SemanticDiagnosticCode.DestructIsBuilderCalled,
                message: $"'{value}' is torn down by the builder when its scope ends. To end it here, write " +
                         (torn is IdentifierExpression ? $"'drop {value}'." : "'drop' with the binding's name."),
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        // `from_serial` is the builder's own: a program reads a value back with `sv.to[T]()`. The call's own file
        // says who wrote it: a library body is analyzed from the program that reaches it, and a body the builder
        // writes has no file.
        if (call.Callee is MemberExpression { MemberName: Instantiation.AutoWiredRegistrationPass.FromSerialRoutineName } &&
            IsProgramFile(filePath: call.Location.FileName))
        {
            ReportError(code: SemanticDiagnosticCode.FromSerialIsBuilderInternal,
                message: "'from_serial' is the builder's own routine. Read the value back with 'sv.to[T]()' " +
                         "(for example 'sv.to[Point]()').",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        // A call the builder bound to a recovery variant names the failable routine it recovers (the
        // variant has its name and parameters): keep the binding and analyze only the arguments, since
        // resolving the name again would bind the failable routine.
        if (call.ResolvedRoutine is { IsRecoveryVariant: true, ReturnType: { } carrier })
        {
            // Only what is not analyzed yet: a body built before analysis carries raw arguments, an analyzed one
            // keeps the types its context gave (a literal typed by its parameter).
            if (call.Callee is MemberExpression { Object: { ResolvedType: null } receiver })
            {
                AnalyzeExpression(expression: receiver);
            }

            for (int i = 0; i < call.Arguments.Count; i++)
            {
                Expression argument = call.Arguments[index: i];
                Expression value = argument is NamedArgumentExpression named ? named.Value : argument;
                if (value.ResolvedType != null)
                {
                    continue;
                }

                TypeSymbol? parameterType = i < call.ResolvedRoutine.Parameters.Count
                    ? call.ResolvedRoutine.Parameters[index: i].Type
                    : null;
                AnalyzeExpression(expression: value, expectedType: parameterType);
                if (argument is NamedArgumentExpression namedArgument)
                {
                    namedArgument.ResolvedType = namedArgument.Value.ResolvedType;
                }
            }

            // The binding already gave the carrier of what the call returns here (`Optional[T]` for a call bound to one
            // member of a specialization family), which the variant's own return may not be.
            call.ResolvedType = call.ResolvedType is { } here and not ErrorTypeSymbol ? here : carrier;
            return call.ResolvedType;
        }

        bool heldDerived = HoldDerivedExpectation(call: call);
        TypeSymbol result;
        try
        {
            result = AnalyzeCallExpressionCore(call: call, expectedType: expectedType);
        }
        finally
        {
            ReleaseDerivedExpectation(call: call, held: heldDerived);
        }

        // Nothing that changes comes out of a `Viewing`: a write token a routine hands out on a viewed place
        // (`links[0].target.fetch()`, a stamp read where it is in a view) is a read token of the same value.
        if (result is { BareName: Declaration.RuntimeContract.Modifying, TypeArguments: [var reached] } &&
            call.Callee is MemberExpression { Object: var viewedReceiver } && IsViewedHere(expression: viewedReceiver))
        {
            result = _registry.GetOrCreateWrapperType(wrapperName: Declaration.RuntimeContract.Viewing,
                innerType: reached,
                isReadOnly: true);
            call.ResolvedType = result;
        }

        EnforceUnsafeCallAllowed(resolved: call.ResolvedRoutine, builderWritten: call.IsSynthesizedLowering, location: call.Location);
        if (call is { IsInfix: true, Callee: MemberExpression infix, ResolvedRoutine: { } called } &&
            !DeclaredWith(routine: called, annotation: "infix"))
        {
            ReportError(code: SemanticDiagnosticCode.InvalidAnnotation,
                message: $"'{infix.MemberName}' is written between two values, which only a routine marked '@infix' " +
                         $"is. Call it as 'a.{infix.MemberName}(b)', or mark '{infix.MemberName}' '@infix'.",
                location: call.Location);
        }

        return result;
    }

    /// <summary>True while analyzing a program's own file in a language whose programs may not use the
    /// memory-unsafe surface (<c>LanguageRules.AllowsUnsafeCode</c> false). The standard library always may, and so
    /// does a module of another language the program imports (a `.rvr` module of a Mielia program).</summary>
    /// <summary>
    /// The line that ends a diagnostic sending code out of a program without unsafe code into a <c>.rvr</c> module:
    /// where the wiki shows such a module wrapping a C library.
    /// </summary>
    internal const string WrappingCNote =
        "\nA `.rvr` module that wraps a C library: https://mielia.lumi-dev.xyz/docs/appendix-revare/#reaching-c";

    private bool UnsafeSurfaceIsBarred()
    {
        return UnsafeSurfaceIsBarredIn(filePath: _currentFilePath);
    }

    private bool UnsafeSurfaceIsBarredIn(string? filePath)
    {
        return !_registry.Rules.AllowsUnsafeCode && filePath != null && !IsStdlibFile(filePath: filePath) &&
               Builder.Frontends.Languages.HasSourceExtension(fileName: filePath) &&
               Builder.Frontends.Languages.OfFile(fileName: filePath) == _registry.Language;
    }

    /// <summary>
    /// Unsafe-call gate for a language whose programs have no unsafe code (<c>LanguageRules.AllowsUnsafeCode</c>
    /// false): whatever overload a call finally resolved to, a <c>dangerous</c> routine is outside the program's
    /// surface. This is the one choke point (called from both the plain- and generic-call analyzers). Stdlib files
    /// are exempt.
    /// </summary>
    private void EnforceUnsafeCallAllowed(RoutineInfo? resolved, SourceLocation location, bool builderWritten = false)
    {
        // The builder's own calls (the box give-back it appends to a `destruct` body) are not the program's.
        if (UnsafeSurfaceIsBarred() && !InDangerBlock && !builderWritten && resolved is { IsDangerous: true } dangerousRoutine)
        {
            ReportError(code: SemanticDiagnosticCode.FeatureNotInMielia,
                message:
                $"You call '{dangerousRoutine.Name}' here, but it handles memory directly (`dangerous`), and a " +
                $"{_registry.Rules.Name} program never does. Code that must goes in a `.rvr` module this program imports." +
                WrappingCNote,
                location: location);
        }
    }

    /// <summary>
    /// Packs the trailing positional arguments of a call to a variadic routine into a single
    /// <c>Array[T, K]</c> literal, in place. A variadic parameter <c>nums...: T</c> was desugared to a
    /// const-generic <c>Array[T, __VarargN]</c> (via the variadic-param desugaring pass); wrapping the K
    /// call arguments into an <c>Array[T, K]</c> makes the argument count match the single parameter, so
    /// the normal const-generic inference below binds <c>__VarargN = K</c> and one specialized body is
    /// monomorphized per arity. No-op when the routine is not variadic or the args are already packed.
    /// Trailing NAMED arguments (e.g. <c>sep:</c>/<c>end:</c>) stay after the packed Array.
    /// </summary>
    private void PackVariadicCallArgs(CallExpression call, RoutineInfo routine)
    {
        PackVariadicCallArgs(arguments: call.Arguments, routine: routine, location: call.Location);
    }

    /// <summary>Discarding wrapper for call sites that don't need the "did it pack?" result.</summary>
    private void PackVariadicCallArgs(List<Expression> arguments, RoutineInfo routine,
        SourceLocation location)
    {
        TryPackVariadicCallArgs(arguments: arguments, routine: routine, location: location);
    }

    /// <summary>
    /// Argument-list form used by every call shape (plain call, member call, generic member call). Packs
    /// the trailing positional args into a single Array[T, K] literal, mutating <paramref name="arguments"/>
    /// in place. Returns true when a pack was performed. Returns FALSE when there are no positional args to
    /// pack (e.g. a memberwise field-init `BitList(data:.., count:..)` on a type that also has a variadic
    /// `create` — packing an empty group there would prepend a bogus `Array[T, 0]` and corrupt the call),
    /// so callers can skip variadic monomorphization.
    /// </summary>
    private bool TryPackVariadicCallArgs(List<Expression> arguments, RoutineInfo routine,
        SourceLocation location)
    {
        if (!routine.IsVariadic)
        {
            return false;
        }

        int variadicIndex = -1;
        for (int i = 0; i < routine.Parameters.Count; i++)
        {
            if (routine.Parameters[index: i].IsVariadicParam)
            {
                variadicIndex = i;
                break;
            }
        }

        // Element type T comes from the desugared Array[T, __VarargN] parameter (first type arg).
        if (variadicIndex < 0 || routine.Parameters[index: variadicIndex].Type is not
                { IsGenericResolution: true, TypeArguments: [var elemType, ..] })
        {
            return false;
        }

        var leading = new List<Expression>();
        var group = new List<Expression>();
        var trailingNamed = new List<Expression>();
        for (int i = 0; i < arguments.Count; i++)
        {
            Expression a = arguments[index: i];
            if (a is NamedArgumentExpression)
            {
                trailingNamed.Add(item: a);
            }
            else if (i < variadicIndex)
            {
                leading.Add(item: a);
            }
            else
            {
                group.Add(item: a);
            }
        }

        // Already packed: a single positional list literal occupies the variadic slot.
        if (group is [ListLiteralExpression])
        {
            return false;
        }

        // No positional args to pack: this call is NOT using the variadic form (e.g. a memberwise
        // field-init `T(data:.., count:..)` on a type that also has a variadic `create`). Packing an
        // empty `Array[T, 0]` here would prepend a bogus literal and corrupt the field-init call.
        // A plain routine called with no value for its variadic parameter (`total()`) gets an empty group.
        if (group.Count == 0 && routine.IsCreator)
        {
            return false;
        }

        // The pack is the parameter's own type (`Slots`, or `Array` in Mielia), as the declaration desugared it.
        TypeSymbol? arrayDef = routine.Parameters[index: variadicIndex].Type is RecordTypeSymbol { GenericDefinition: { } packDef }
            ? packDef
            : _registry.LookupType(name: Builder.Declaration.VariadicParamDesugar.PackTypeName);
        if (arrayDef == null)
        {
            return false;
        }

        int arity = group.Count;
        var arityConst = new ConstGenericValueTypeSymbol(literalText: arity.ToString(),
            value: arity,
            explicitTypeName: "U64");
        TypeSymbol arrayType = _registry.GetOrCreateResolution(genericDef: arrayDef,
            typeArguments: [elemType, arityConst]);

        var arrayLit =
            new ListLiteralExpression(Elements: group, ElementType: null, Location: location);
        AnalyzeExpression(expression: arrayLit, expectedType: arrayType);

        arguments.Clear();
        arguments.AddRange(collection: leading);
        arguments.Add(item: arrayLit);
        arguments.AddRange(collection: trailingNamed);
        return true;
    }

    /// <summary>
    /// Resolves a zero-arg construction <c>Type()</c> on a non-generic, non-variant/protocol
    /// <paramref name="zeroArgType"/>: binds the no-arg <c>create</c> (routing through a user-declared
    /// one for its side-effects; leaving a synthesized memberwise creator to inline construction) and
    /// returns the BARE type (so the MI entity-lowering pass wraps the construction in <c>.roam()</c>).
    /// </summary>
    private TypeSymbol AnalyzeZeroArgConstruction(CallExpression call, TypeSymbol zeroArgType)
    {
        RoutineInfo? zeroCreate = _registry.LookupCreatorOverload(type: zeroArgType,
            argTypes: new List<TypeSymbol>());
        // No creator takes nothing, and the member variables have no defaults to build from: name them, with the
        // call written out, instead of leaving the call unbound for the emitter.
        if (zeroCreate == null &&
            MissingMemberwiseFields(callableType: zeroArgType, call: call) is { Count: > 0 } missing)
        {
            ReportMissingMemberwiseFields(call: call, type: zeroArgType, missing: missing);
            return ErrorTypeSymbol.Instance;
        }

        call.ConstructedType = zeroArgType;
        call.LoweringKind = ClassifyConstruction(type: zeroArgType);
        // A user-declared (non-synthesized) `create` has a real body/side-effects — route the
        // call through it (this ALSO seeds it for reachability). A synthesized memberwise creator
        // is left to inline construction.
        if (zeroCreate is { IsSynthesized: false })
        {
            call.ResolvedRoutine = zeroCreate;
        }

        call.IsInFlight = zeroCreate?.IsInFlightReturn ?? false;
        // Return the BARE entity type (NOT create's declared return, which for a Mielia entity is
        // `Roamed[E]`): the MI entity-lowering pass keys on `ResolvedType is EntityTypeSymbol` to
        // wrap a construction in `.roam()`, so a Roamed return type would divert it to the
        // arg-carrying-create path and drop the wrap. For an RV entity the two coincide.
        return zeroArgType;
    }

    private TypeSymbol AnalyzeCallExpressionCore(CallExpression call,
        TypeSymbol? expectedType = null)
    {
        // Buildtime `expand` gate: a member-routine call on a buildtime member value (me.$nameof(m).compare()/
        // .hash()/…) is a wired op — a GATED one (compare/hash/…) needs the enclosing template's `needs P
        // everywhere` guarantee; a universal one (represent/serialize) passes freely.
        if (call.Callee is MemberExpression
            {
                Object: SpliceMemberExpression, MemberName: var buildtimeOp
            })
        {
            ExpandMemberGate.Check(registry: _registry, routine: _currentRoutine, wiredName: buildtimeOp, location: call.Location, report: ReportError);
        }

        if (TryAnalyzeMetadataIntrinsicCall(call: call) is { } intrinsicResult)
        {
            return intrinsicResult;
        }

        // A local holding a routine value shadows a routine of the same name (`var add = (a, b) => a + b` then
        // `add(a: 2, b: 3)` calls the lambda), as a local shadows any other name.
        if (call.Callee is IdentifierExpression { Realm: null } local &&
            _registry.GetLocalScopeVariables().TryGetValue(key: local.Name, value: out VariableInfo? localVar) &&
            localVar.Type is RoutineTypeSymbol)
        {
            return AnalyzeDynamicCallExpression(call: call);
        }

        TypeSymbol? resolved = call.Callee switch
        {
            IdentifierExpression id => AnalyzeIdentifierCall(call: call,
                id: id,
                expectedType: expectedType),
            MemberExpression member => AnalyzeMemberCall(call: call, member: member, expectedType: expectedType),
            _ => null
        };
        if (resolved != null)
        {
            return resolved;
        }

        return AnalyzeDynamicCallExpression(call: call);
    }

    /// <summary>
    /// Intercepts buildtime metadata intrinsic calls (`nameof(m)` / `sizeof(T)` / …) — a call
    /// whose callee is one of the reserved `*of` names with a single argument. These have no
    /// RoutineInfo; they fold off the expand-unroll context at monomorphization.
    /// Returns the intrinsic's result type when matched, or null when the call is not an intrinsic.
    /// </summary>
    private TypeSymbol? TryAnalyzeMetadataIntrinsicCall(CallExpression call)
    {
        if (call.Callee is not IdentifierExpression { Name: var ofName } ||
            !IsMetadataIntrinsic(name: ofName) || call.Arguments is not { Count: 1 })
        {
            return null;
        }

        // BuilderExpansion gate: the reflection intrinsics live in the BuilderExpansion module
        // (siblings of the `expand` sources); using one requires the opt-in import.
        if (!_importedModules.Contains(item: "BuilderExpansion"))
        {
            ReportError(code: SemanticDiagnosticCode.BuilderExpansionImportRequired,
                message: $"'{ofName}(...)' requires 'import BuilderExpansion'.",
                location: call.Location);
        }

        return AnalyzeMetadataIntrinsic(name: ofName);
    }

    /// <summary>
    /// Handles a dynamic (non-identifier, non-member) call expression — analyzes the callee and
    /// arguments, sets DynamicCall lowering kind, and returns the result type (unwrapping
    /// RoutineTypeSymbol to its return type).
    /// </summary>
    private TypeSymbol AnalyzeDynamicCallExpression(CallExpression call)
    {
        TypeSymbol calleeType = AnalyzeExpression(expression: call.Callee);
        ValidateDangerousCallableCall(callee: call.Callee);

        // A routine value's parameter types are where its arguments go, so a bare number conforms to them
        // (`double_it(21)` with `double_it: (S32) -> S32`).
        List<TypeSymbol>? parameterTypes = (calleeType as RoutineTypeSymbol)?.ParameterTypes;
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            TypeSymbol? parameterType = parameterTypes != null && i < parameterTypes.Count ? parameterTypes[index: i] : null;
            TypeSymbol argumentType = AnalyzeExpression(expression: call.Arguments[index: i], expectedType: parameterType);
            // A reference slot of a routine value (`compare: Callable[(%T, %T), Bool]`) takes an entity as a
            // reference, as a routine's own reference parameter does.
            if (parameterType != null &&
                ImplicitTokenArgument(argExpr: call.Arguments[index: i], argType: argumentType, paramType: parameterType) is { } reference)
            {
                call.Arguments[index: i] = reference;
            }
        }

        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);

        call.LoweringKind = CallLoweringKind.DynamicCall;

        if (calleeType is RoutineTypeSymbol routineType)
        {
            return routineType.ReturnType ??
                   _registry.LookupType(name: NoneTypeName) ?? ErrorTypeSymbol.Instance;
        }

        // Only a routine value can be called. Anything else (`count()()`, a number in a variable) is a mistake;
        // an unknown or still-generic callee is left to where its type is known.
        if (calleeType is not (ErrorTypeSymbol or GenericParameterTypeSymbol or ProtocolTypeSymbol))
        {
            string what = call.Callee switch
            {
                IdentifierExpression id => $"'{id.Name}'",
                CallExpression { Callee: MemberExpression { MemberName: var produced } } => $"the result of '{produced}()'",
                CallExpression { Callee: IdentifierExpression { Name: var producedBy } } => $"the result of '{producedBy}()'",
                _ => "this value"
            };
            ReportError(code: SemanticDiagnosticCode.TypeNotCallable,
                message:
                $"You are calling {what}, but it is {Article.For(name: calleeType.Name)} '{calleeType.Name}', not a routine. Only a routine value can be " +
                "called: remove the extra parentheses, or call the routine you meant.",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        return calleeType;
    }

    private TypeSymbol? AnalyzeIdentifierCall(CallExpression call, IdentifierExpression id,
        TypeSymbol? expectedType)
    {
        // The failable `!` marker is a structured flag on the CallExpression, not part of
        // the identifier string (which is bare).
        bool isFailableCall = call.IsFailable;
        string callName = id.Name;

        // `import Shop/Prices.total as price_total`: `price_total(...)` calls Shop/Prices' `total`.
        if (ImportedRoutineUnderAlias(name: callName) is { } aliased)
        {
            return AnalyzeRoutineCallOfModule(call: call, routine: aliased.Routine, name: aliased.Member);
        }

        TypeSymbol? callableType = ResolveCallableType(call: call, id: id, callName: callName);

        // `Dict(1: 10, 2: 20)`: key-value pairs build a map only as a literal.
        if (callableType != null && call.Arguments.Any(predicate: a => a is DictEntryLiteralExpression))
        {
            ReportError(code: SemanticDiagnosticCode.TypeNotCallable,
                message: $"'{callableType.Name}' is not built from key-value pairs in a call. Write them as a " +
                         $"literal into a variable of that type: `var d: {callableType.Name}{(callableType.GenericParameters is { Count: > 0 } ps ? "[" + string.Join(separator: ", ", values: ps) + "]" : "")} = {{1: 10, 2: 20}}`.",
                location: call.Location);
            foreach (Expression argument in call.Arguments)
            {
                if (argument is DictEntryLiteralExpression entry)
                {
                    AnalyzeExpression(expression: entry.Key);
                    AnalyzeExpression(expression: entry.Value);
                }
            }

            return ErrorTypeSymbol.Instance;
        }

        RoutineInfo? routine = ResolveInitialFreeRoutine(call: call,
            callName: callName,
            isFailableCall: isFailableCall,
            calleeRealm: id.Realm);

        RefineLocalFreeRoutine(call: call,
            callName: callName,
            expectedType: expectedType,
            routine: ref routine);

        // A creator found by its name may be the other language's type of the same name (`BitList()` in a Mielia
        // file finding Revare's): the type the name resolves to in this file decides, and its own creators are
        // reached through it below.
        if (routine is { Kind: RoutineKind.Creator, OwnerType: { } creatorOwner } && callableType != null &&
            creatorOwner.FullName == callableType.FullName && creatorOwner.Realm != callableType.Realm)
        {
            routine = null;
        }

        // Zero-arg construction `Type()`: the arg-bearing constructor block below is gated on
        // `Arguments.Count > 0`, and the free-routine path requires `routine != null`. A no-arg
        // `Type()` therefore had NO handler here and relied on `LookupRoutine("Type")` (above)
        // finding the routed `create` via the cross-module short-name scan; scan-off that misses
        // and the call reaches codegen unresolved, emitting a bare `@Type()` stub → linker
        // "undefined value @Type". Resolve the no-arg `create` on the import-resolved callableType
        // directly (scan-independent). Variant/protocol construction and generic-def bare `T()`
        // have their own paths, so exclude them.
        if (callableType is { IsGenericDefinition: false } zeroArgType && routine == null &&
            call.Arguments.Count == 0 && zeroArgType is not (VariantTypeSymbol or ProtocolTypeSymbol))
        {
            return AnalyzeZeroArgConstruction(call: call, zeroArgType: zeroArgType);
        }

        // A generic type's creator where an instance of that type is expected (`var c: Cell[U8] = Cell(value: 1)`,
        // a `List[Cell[U8]]` literal's element) takes the expected instance's type arguments, so the arguments
        // conform to them instead of picking their own.
        if (callableType is { IsGenericDefinition: true } && call.Arguments.Count > 0 &&
            expectedType is { IsGenericResolution: true, TypeArguments.Count: > 0 } expectedInstance &&
            DefinitionOf(type: expectedInstance).FullName == callableType.FullName &&
            !(expectedInstance.TypeArguments?.Any(predicate: t => t is GenericParameterTypeSymbol) ?? false))
        {
            callableType = expectedInstance;
        }

        if (AnalyzeArgumentConstruction(call: call,
                callableType: ref callableType) is { } resultAnalyzeArgumentConstruction)
        {
            return resultAnalyzeArgumentConstruction;
        }

        if (AnalyzeResolvedFreeRoutine(call: call, id: id, routine: routine) is
            { } resultAnalyzeResolvedFreeRoutine)
        {
            return resultAnalyzeResolvedFreeRoutine;
        }

        // Could be a type creator
        if (AnalyzeNamedTypeConstruction(call: call, id: id, type: callableType) is
            { } resultAnalyzeNamedTypeConstruction)
        {
            return resultAnalyzeNamedTypeConstruction;
        }

        return AnalyzeImportFallbackCall(call: call, id: id, callName: callName,
            expectedType: expectedType);
    }

    /// <summary>
    /// Resolves the callable type for a constructor call: performs realm-blind lookup,
    /// applies explicit realm override, and reports ambiguous multi-module construction.
    /// Also resolves explicit constructor type arguments (`List[T](...)`).
    /// </summary>
    private TypeSymbol? ResolveCallableType(CallExpression call, IdentifierExpression id,
        string callName)
    {
        // Look up the type with `!` stripped — `U32!(level)` is a failable type
        // constructor call routing to `U32.create!(from: U64)`. Without stripping,
        // `LookupTypeWithImports("U32!")` returns null and the call falls through to
        // non-creator paths, eventually mis-picking a non-failable overload by name.
        TypeSymbol? callableType = LookupTypeWithImports(name: callName);
        // `Me(...)` in a member routine builds the type the routine is on, as `Me` names it in a type position.
        if (callableType == null && callName == "Me" && id.Realm == null &&
            _currentRoutine?.OwnerType is { } meOwner && meOwner is not ProtocolTypeSymbol)
        {
            callableType = meOwner;
        }
        // `T(from: x)` inside a generic routine builds the type parameter `T` (the instantiation's type). A parameter
        // of the definition in scope shadows a type of the same name (`record T` elsewhere), as in type positions.
        if (id.Realm == null && _typeResolver.IsGenericParameter(name: callName) &&
            (callableType == null || _typeResolver.IsGenericDefinitionScopeParam(name: callName)))
        {
            callableType = new GenericParameterTypeSymbol(name: callName,
                slot: _typeResolver.GenericParameterSlot(name: callName));
        }
        // Honor an explicit `RV::`/`ME::` realm on a constructor call (`RV::System.List[T]()`): the
        // lookup above is realm-blind (prefers the file's resolution realm), so inside an MI file
        // `RV::System.List[T]()` would resolve to the MI-realm list and the MI wrapper's constructor
        // `return List[T](inner: RV::System.List[T]())` would self-recurse. Swap to the qualified realm.
        if (id.Realm is { } calleeRealm && callableType is TypeSymbol calleeDef &&
            calleeDef.Realm != calleeRealm &&
            _registry.ReResolveInRealm(type: calleeDef, realm: calleeRealm) is { } realmDef)
        {
            callableType = realmDef;
        }

        // Module-scoped ambiguity for a bare construction `T(...)`: T declared in 2+ imported
        // modules (own module not shadowing) is ambiguous. Mirrors the type-annotation check in
        // TypeResolver.ResolveTypeCore; still constructs (first-match) so no null cascade.
        if (callableType != null)
        {
            List<string> ambigCtor = _typeResolver.ImportedModulesDeclaring(name: callName);
            if (ambigCtor.Count >= 2)
            {
                ReportError(code: SemanticDiagnosticCode.AmbiguousTypeReference,
                    message: $"Type '{callName}' is declared in multiple imported modules " +
                             $"({string.Join(separator: ", ", values: ambigCtor)}) — the current module " +
                             "declares no such type to shadow it. Qualify the reference or restructure imports.",
                    location: call.Location);
            }
        }

        ResolveExplicitConstructorTypeArguments(call: call, callableType: ref callableType);
        return callableType;
    }

    /// <summary>
    /// Performs initial free-routine lookup: module-local by name, module-prefixed fallback,
    /// implicit-failable retry, on-demand variant synthesis, and variadic arg packing.
    /// </summary>
    private RoutineInfo? ResolveInitialFreeRoutine(CallExpression call, string callName,
        bool isFailableCall, string? calleeRealm = null)
    {
        // A realm-qualified foreign call (`LLVM::atan2(...)` / `C::name(...)`) resolves to the foreign
        // routine via its realm-qualified index, NOT the bare-name slot (which an ambient same-named
        // free routine may now own — e.g. the free `atan2(y, x)` vs the `LLVM::atan2` intrinsic). Only
        // the realm-qualified lookup reaches the intrinsic; without it the qualified call would bind the
        // ambient routine and then trip the RV-S460 realm gate.
        if (calleeRealm is "LLVM" or "C" && !callName.Contains(value: '.'))
        {
            RoutineInfo? foreignRoutine = _registry.LookupRoutine(
                fullName: $"{calleeRealm}::{callName}", isFailable: isFailableCall);
            if (foreignRoutine != null)
            {
                return foreignRoutine;
            }
        }

        // (A direct free call to a wired routine is unreachable now: `$` is a separate Dollar
        // token that the parser consumes structurally — a free-call `callName` is always bare and
        // free routines are never wired member routines. Wired-member misuse is caught on the
        // member-call path below via IsOperatorWired / the iter·access·control guard.)

        // Display-routine desugaring (phase 1): `show(x)` / `alert(x)` where x is a
        // copy-restricted wrapper becomes `show(x.represent())` / `alert(x.diagnose())`
        // BEFORE overload resolution. The rewrite turns the call into a Text-typed
        // argument, so overload resolution picks the `show(value: Accessing[Text])`
        // / `alert(value: Accessing[Text])` overload instead of the generic-T variant
        // that would either trigger S420 (implicit copy of the wrapper) or — worse —
        // bind to the wrong overload and emit a garbage call at runtime.
        if (_registry.Rules.RewritesDisplayWrapperArguments)
        {
            RewriteDisplayRoutineWrapperArgs(callName: callName, arguments: call.Arguments);
        }

        // The current module's routine comes first (e.g., "infinite_loop" -> "HelloWorld.infinite_loop"):
        // another module's routine of the same bare name must not shadow it, and neither may a foreign
        // (C/LLVM) routine, reachable only through its realm qualifier (the bare lookup falls back to
        // `System.add`, which the `LLVM::add[T]` intrinsic owns).
        // A call never writes `!`, so the module's failable routine (`two_sum!`) is its routine too: a non-failable
        // one of the same name elsewhere (the library's `two_sum`) must not win over it.
        RoutineInfo? routine = _currentModuleName != null && !callName.Contains(value: '.')
            ? _registry.LookupRoutine(fullName: $"{_currentModuleName}.{callName}", isFailable: isFailableCall) ??
              (isFailableCall
                  ? null
                  : _registry.LookupRoutine(fullName: $"{_currentModuleName}.{callName}", isFailable: true))
            : null;
        routine ??= _registry.LookupRoutine(fullName: callName, isFailable: isFailableCall);

        // The bare lookup sees every module: a routine the file's imports narrowed out is not this call's.
        if (routine != null && !callName.Contains(value: '.') && IsNarrowedOut(module: routine.Module, name: callName))
        {
            routine = null;
        }

        // Same rule for a routine of that name in an imported module. A foreign routine stays only
        // when nothing else of that name is visible, so the realm gate can say "call it as LLVM::…".
        if (routine is { IsForeign: true } && calleeRealm == null &&
            LookupRoutineWithImports(name: callName) is { IsForeign: false } ambient)
        {
            routine = ambient;
        }

        // Call-site `!` is OPTIONAL: a bare `foo()` call may bind a failable routine `foo!`
        // when only the failable form exists. The name is BARE and failability is a
        // structural flag, not part of the name — so a non-`!` call to a `!`-only routine
        // resolves to the failable form and is crash-on-failure (the failability tracking
        // below keys off routine.IsFailable, and the UnhandledCrashableCall warning is
        // suppressed). Retry with isFailable: true when the bare lookup missed.
        LookupImplicitFailableRoutine(isFailableCall: isFailableCall,
            callName: callName,
            routine: ref routine);

        // Variadic call: pack the K trailing args into an Array[T, K] literal so the arg count
        // matches the desugared single Array parameter and const-generic inference binds the
        // arity (must run before the generic branches below).
        if (routine != null)
        {
            PackVariadicCallArgs(call: call, routine: routine);
        }

        return routine;
    }

    /// <summary>
    /// Refines the locally-resolved free routine via explicit type-arg binding, generic arity
    /// selection, implicit inference, arity rebinding, arg-type overload resolution, and
    /// variadic fallback — all on the module-local candidate.
    /// </summary>
    private void RefineLocalFreeRoutine(CallExpression call, string callName,
        TypeSymbol? expectedType, ref RoutineInfo? routine)
    {
        // Explicit type arguments on a generic routine call — monomorphize immediately so
        // that ResolvedType is concrete (e.g., signed_div[S32](...) -> ReturnType = S32, not T).
        BindExplicitFreeTypeArguments(call: call, routine: ref routine);

        // Generic overload disambiguation by arity: several generic free routines can share one
        // name (e.g. `zip(a,b)` / `zip(a,b,c)` / `zip(a,b,c,d)`), but the first-wins name lookup
        // returns a single instance. When that instance is a generic definition whose parameter
        // count doesn't match the call, re-resolve to the same-name generic overload with the
        // matching arity so inference below runs against the right template.
        SelectGenericFreeOverloadByArity(call: call, callName: callName, routine: ref routine);

        // Implicit type-argument inference for a generic routine call without explicit `[...]`.
        // Without this, callers like `set_byte_at(arr, 0, b)` keep the generic definition and
        // its return type stays `Array[Byte, N]`, breaking assignment/conversion checks.
        InferFreeRoutineArguments(call: call, expectedType: expectedType, routine: ref routine);

        // Overload resolution: re-resolve when the initial lookup (first-wins by base name)
        // returns a routine with a different arity than the call site. This handles the case
        // where a zero-arg overload was registered first but the call has arguments, or where
        // a same-first-param overload was registered first but the call has different arity.
        RebindFreeOverloadByArity(call: call, callName: callName, routine: ref routine);

        // Overload resolution: if the found routine is non-generic and any
        // positional argument doesn't match the bound routine's parameter type,
        // try a specific or generic overload (e.g., show[T] or a ByteSize overload
        // when the U64 overload was first-bound).
        ResolveFreeOverloadByArgumentTypes(call: call, callName: callName, routine: ref routine);

        // Variadic fallback: if resolved routine is non-variadic but has too many args,
        // try a variadic generic overload (e.g., show("a","b","c") -> show[T](values...: T))
        RecoverMissingFreeOverload(call: call, callName: callName, routine: ref routine);

        // FINAL signature check: after every arity/type/generic refinement above, if the routine STILL cannot
        // accept the call's argument count (more args than params with no variadic tail, or fewer than the
        // required non-default params) it is NOT a valid resolution — the arity-blind first-wins name lookup
        // handed back the wrong overload and no correct one exists as a FREE routine. Drop it so the call
        // routes to type-construction (`BitList(data:, count:, capacity:)` → the entity memberwise creator,
        // which the 0-arg `BitList()` first-wins wrongly shadowed → StackOverflow) or a proper unresolved-call
        // error — NOT a bare, unmangled `@name` emitted for a wrong-arity overload. This runs AFTER refinement,
        // so a genuine multi-arity overload set (`describe(n)`/`describe(t)`/`describe(a, b)`) already bound the
        // right member and passes.
        if (routine != null && !RoutineCanAcceptArgCount(routine: routine,
                argCount: call.Arguments.Count))
        {
            routine = null;
            call.ResolvedRoutine = null;
        }
    }

    /// <summary>True when a call supplying <paramref name="argCount"/> positional/named arguments can bind to
    /// <paramref name="routine"/>: at least the required (non-default, non-variadic) parameters are covered,
    /// and no more args than parameters unless the tail is variadic.</summary>
    private static bool RoutineCanAcceptArgCount(RoutineInfo routine, int argCount)
    {
        // A variadic tail absorbs any number of extra args (its position in the list — RV puts it FIRST —
        // does not matter to arity acceptance: it only lifts the upper bound). Required = the non-default,
        // non-variadic parameters that MUST be supplied.
        bool hasVariadic = routine.Parameters.Any(predicate: p => p.IsVariadicParam);
        int requiredCount = routine.Parameters.Count(predicate: p =>
            !p.HasDefaultValue && !p.IsVariadicParam);
        if (argCount < requiredCount)
        {
            return false;
        }

        return hasVariadic || argCount <= routine.Parameters.Count;
    }

    /// <summary>
    /// Import-fallback call path: looks up a module-prefixed free routine (e.g. `System.normalize_duration`),
    /// refines it via arity/inference/overload resolution, and delegates to
    /// <see cref="AnalyzeFallbackFreeRoutine"/>.
    /// </summary>
    private TypeSymbol? AnalyzeImportFallbackCall(CallExpression call, IdentifierExpression id,
        string callName, TypeSymbol? expectedType)
    {
        // Try module-prefixed routine lookup (e.g., System.normalize_duration)
        // This is done after type creator check to avoid shadowing type creators
        // with identically-named convenience functions (e.g., "routine U32(from: U8)")
        RoutineInfo? routine = PreferImportedRoutineThatFits(call: call,
            callName: callName,
            routine: LookupRoutineWithImports(name: callName));

        // Generic overload disambiguation by arity for an import-resolved routine: several
        // generic free routines can share one name (e.g. `zip(a,b)` / `zip(a,b,c)` /
        // `zip(a,b,c,d)` in EmitterTools). The import lookup returns a single arbitrary-arity
        // instance; when its parameter count doesn't match the call, re-resolve to the
        // same-name generic overload with the matching arity so inference below runs against
        // the right template.
        SelectFallbackGenericOverload(call: call, callName: callName, routine: ref routine);

        // Import-resolved generic routine with matching arity but no explicit type args:
        // infer type arguments so the resolved routine is concrete (mirrors the
        // module-local inference path above). Without this, an import-resolved `zip(a,b)`
        // keeps its generic definition and RV-S161 fires downstream.
        InferFallbackFreeTypeArguments(call: call,
            expectedType: expectedType,
            routine: ref routine);

        // Overload resolution for import-resolved routines (e.g., show[T] from IO/Console)
        ResolveFallbackFreeOverload(call: call, callName: callName, routine: ref routine);

        // Variadic fallback for import-resolved routines
        RecoverFallbackFreeOverload(call: call, callName: callName, routine: ref routine);

        return AnalyzeFallbackFreeRoutine(call: call, id: id, routine: routine);
    }

    private TypeSymbol? AnalyzeMemberCall(CallExpression call, MemberExpression member,
        TypeSymbol? expectedType = null)
    {
        // Module-qualified routine call: `Module.routine(...)`. When the callee's object is a
        // bare identifier that names an imported module — and is neither a value nor a type in
        // scope — resolve it to a module-level routine (they register under the `Module.name`
        // key). The identifier may be a full single-segment module name (`ModuleA`) OR the
        // LEAF of a hierarchical module path (`JsonEncodeApi` for `Tests/Stdlib/JsonEncodeApi`),
        // since a `/`-path can't be written in expression position (`/` is division). This MUST
        // run before AnalyzeExpression(member.Object), which would otherwise report the module
        // name as an unknown identifier (RV-S007).
        if (AnalyzeImportedModuleCall(call: call, member: member) is
            { } resultAnalyzeImportedModuleCall)
        {
            return resultAnalyzeImportedModuleCall;
        }

        // The type expected of this call reaches its receiver when the receiver is a call too (`i.to().sqrt()`
        // where a B128 goes): it holds once the receiver's type is known and gives this routine back that type.
        TypeSymbol objectType = AnalyzeChainReceiver(call: call, member: member, expectedType: expectedType);

        // A call through a link is made on its token, taken first.
        if (LinkTokenOfReceiver(objectType: objectType, name: member.MemberName, location: member.Location) is { } linkToken)
        {
            member.TakesLink = true;
            NoteLinkTaken();
            objectType = linkToken;
        }

        // Under `try`/`check` a call on a `T?` receiver is made on the `T`.
        if (OptionalReceiverPayloadUnderRecovery(objectType: objectType, name: member.MemberName) is { } optionalPayload)
        {
            member.UnwrapsOptionalReceiver = true;
            objectType = optionalPayload;
        }

        // `x.to()`: a family of specializations (`routine S64.to[U8]()`, `routine S64.to[U16]()`, ...) is picked by
        // the type the result goes to.
        if (call.Arguments.Count == 0 && objectType is not (ErrorTypeSymbol or GenericParameterTypeSymbol) &&
            _registry.LookupSpecializedMemberRoutines(owner: objectType, name: member.MemberName) is
                { Count: > 0 } family)
        {
            return AnalyzeInferredSpecialization(call: call, member: member, objectType: objectType, family: family,
                expectedType: ResultOnlyExpectation(call: call, expectedType: expectedType));
        }

        // A buildtime `expand` handle has no callable methods — its metadata is read via the
        // function-form intrinsics (`nameof(m)`/`typeof(m)`/…), so `m.foo(...)` is a mistake.
        if (AnalyzeBuildtimeHandleCall(call: call, member: member, objectType: objectType) is
            { } resultAnalyzeBuildtimeHandleCall)
        {
            return resultAnalyzeBuildtimeHandleCall;
        }

        // iter / refer / control are dunder-private to their protocols — only the
        // corresponding lowering passes may emit them (for-loop → iter; argument
        // coercion → refer/control). Forbidding user calls prevents storing the
        // result in a variable, which would let a borrow / iterator outlive its source.
        // Stdlib is exempt — its iterator implementations and wrapper bodies chain these
        // dunders directly (e.g., `me.source.iter()`, wrapper `refer` forwarders).
        if (ValidateDirectWiredMemberCall(call: call, member: member) is
            { } resultValidateDirectWiredMemberCall)
        {
            return resultValidateDirectWiredMemberCall;
        }

        if (ValidateMemberCallOperandType(call: call, member: member,
                objectType: objectType) is { } typeError)
        {
            return typeError;
        }

        bool isFailableMemberRoutineCall = member.IsFailable;
        string callLookupName = member.MemberName;
        TypeSymbol dispatchType = objectType;

        ResolveMemberRoutineCandidate(call: call,
            member: member,
            objectType: objectType,
            isFailableMemberRoutineCall: isFailableMemberRoutineCall,
            dispatchType: ref dispatchType,
            memberRoutine: out RoutineInfo? memberRoutine,
            ambiguousSeed: out bool ambiguousSeed);

        SelectMemberOverloadByArgumentTypes(call: call,
            callLookupName: callLookupName,
            dispatchType: dispatchType,
            memberRoutine: ref memberRoutine,
            ambiguousSeed: ambiguousSeed);

        ReportReferenceVerb(call: call, member: member, objectType: objectType, routine: memberRoutine);

        // A specialization is one routine of a family picked by type, and a type parameter has no family.
        if (memberRoutine is { IsSpecialization: true } && objectType is GenericParameterTypeSymbol)
        {
            ReportSpecializationNotFound(name: member.MemberName, owner: objectType,
                typeArguments: expectedType is null or ErrorTypeSymbol ? [] : [expectedType],
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        // Clean-diagnostic gate, on the overload the arguments picked: a member routine whose owner-level
        // `needs param obeys P` constraint is unmet by the concrete receiver (e.g. `List[Widget].duplicate()` with
        // `needs T obeys Copyable`, Widget not Copyable) is RV-S150 here, not an over-prune crash. A kind-split
        // routine (`Optional[T].unwrap_or` for value / entity / variant T) is checked against the implementation that
        // applies to this owner.
        if (memberRoutine != null)
        {
            ValidateMemberOwnerConstraints(
                memberRoutine: _registry.SelectKindVariant(routine: memberRoutine, owner: dispatchType),
                ownerType: dispatchType,
                location: member.Location);
            ValidateOwningValueDuplicate(memberRoutine: memberRoutine, ownerType: dispatchType,
                location: member.Location);
        }

        if (AnalyzeResolvedMemberCall(call: call,
                member: member,
                objectType: objectType,
                dispatchType: dispatchType,
                memberRoutine: memberRoutine,
                expectedType: expectedType) is { } resultAnalyzeResolvedMemberCall)
        {
            return resultAnalyzeResolvedMemberCall;
        }

        if (AnalyzeMemberChainConversion(call: call,
                member: member,
                objectType: objectType) is { } resultAnalyzeMemberChainConversion)
        {
            return resultAnalyzeMemberChainConversion;
        }

        // Unresolved member call on a concrete field-bearing receiver. `.field` (member
        // variable access) and `.field()` (routine call) are DISTINCT forms that may
        // coexist on the same name; the parentheses pick the routine. So a `.name()` that
        // resolved to no routine is an error — EXCEPT the genuine dynamic call through a
        // Routine-typed field (a `ptr` closure, e.g. `me.predicate(item)`), which is
        // dispatched indirectly and must fall through to the dynamic-call path below.
        // Without this guard such calls silently became DynamicCall and only "worked" via
        // a codegen fallback that read the field or re-resolved a failable variant — the
        // intent-rediscovery task #23 removes. Restricted to Entity/Record receivers so
        // generic-parameter / protocol / wrapper receivers keep their deferred resolution.
        return AnalyzeUnresolvedMemberFieldCall(call: call,
            member: member,
            objectType: objectType,
            callLookupName: callLookupName);
    }

    /// <summary>
    /// Early-exit type guard for member calls: rejects arithmetic operators on Choice and Flags
    /// types, and pre-checks nested grasping (detect before routine resolution since modify()
    /// may not resolve by concrete type name).
    /// Returns <see cref="ErrorTypeSymbol.Instance"/> on a hard error, null when the call may proceed.
    /// </summary>
    private ErrorTypeSymbol? ValidateMemberCallOperandType(CallExpression call, MemberExpression member,
        TypeSymbol objectType)
    {
        // A call the builder wrote for an operator (`ne` derived as `not me.eq(you: you)`) is how `!=` works.
        if (call.IsSynthesizedLowering)
        {
            return null;
        }

        // Choice types cannot use any operator wired memberRoutines
        if (objectType is ChoiceTypeSymbol && IsOperatorWired(name: member.MemberName))
        {
            ReportError(code: SemanticDiagnosticCode.ArithmeticOnChoiceType,
                message:
                $"Operator '{member.MemberName}' cannot be used with choice type '{objectType.Name}'. " +
                "Choice types do not support operators. Use 'is' for case matching and regular member routines for additional behavior.",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        // #134/#135: Flags types cannot use any operator wired memberRoutines. Their own tests (`has`, `has_any`,
        // `lacks`) are plain routines of the flags protocol.
        if (objectType is FlagsTypeSymbol && IsOperatorWired(name: member.MemberName) &&
            member.MemberName is not ("has" or "has_any" or "lacks"))
        {
            ReportError(code: SemanticDiagnosticCode.ArithmeticOnFlagsType,
                message:
                $"Operator '{member.MemberName}' cannot be used with flags type '{objectType.Name}'. " +
                "Combine flags with 'and' (READ and WRITE), take some off with 'without' (perms.without(WRITE)), and test them with 'has' / 'has_any' / 'lacks'.",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        // #137: Nested grasping detection — checked before memberRoutine resolution
        // since modify() is generic extension T.modify() that may not resolve by concrete type name
        if (member.MemberName == ModifyMemberRoutineName &&
            IsNestedModifying(source: member.Object))
        {
            ReportError(code: SemanticDiagnosticCode.NestedHijackingNotAllowed,
                message: "Cannot modify a member of an already-modified object. " +
                         "Modify the parent entity directly instead.",
                location: call.Location);
        }

        return null;
    }

    /// <summary>
    /// Performs the full member-routine candidate resolution pipeline: initial lookup by name +
    /// failability, implicit-failable retry, owner-constraint validation, transparent wrapper
    /// forwarding, Roamed/generic-param receiver forwarding, ambiguous-seed disambiguation, and
    /// named-argument overload pinning. Outputs the resolved <paramref name="memberRoutine"/>,
    /// updated <paramref name="dispatchType"/>, and whether an <paramref name="ambiguousSeed"/>
    /// forces a full arg-type retry.
    /// </summary>
    /// <summary>Whether every named argument of a call names a parameter of <paramref name="routine"/> and the
    /// arguments are not more than its parameters.</summary>
    private static bool ArgumentNamesFit(RoutineInfo routine, List<Expression> arguments)
    {
        List<string> names = routine.Parameters.Where(predicate: p => p.Name != "me")
                                    .Select(selector: p => p.Name)
                                    .ToList();
        return arguments.Count <= names.Count && arguments.All(predicate: a =>
            a is not NamedArgumentExpression named || names.Contains(item: named.Name));
    }

    /// <summary>Whether <paramref name="routine"/> is one written for every type (<c>routine T.view()</c>), bound
    /// to a receiver.</summary>
    private static bool IsUniversalDefault(RoutineInfo? routine)
    {
        return routine is { OwnerType: not GenericParameterTypeSymbol } &&
               routine.GenericDefinition?.OwnerType is GenericParameterTypeSymbol;
    }

    private void ResolveMemberRoutineCandidate(CallExpression call, MemberExpression member,
        TypeSymbol objectType, bool isFailableMemberRoutineCall,
        ref TypeSymbol dispatchType, out RoutineInfo? memberRoutine, out bool ambiguousSeed)
    {
        string callLookupName = member.MemberName;
        // A shared entity's handle stands for the entity: a call on it is a call on the entity, unless the handle
        // itself has the routine for these arguments (`share`, `destruct`, `lock_enter`, ...): `view(first:, room:)`
        // of a `Buffer[T]` is the buffer's, `view()` the handle's. Library code holds such handles where a program's
        // code still holds the entity at this point, and finds the same routines. A common routine has no `me` to stand
        // for anything: `Roamed[E].hollow()` is the handle's own hollow value, not the entity's.
        if (dispatchType is RecordTypeSymbol
            {
                GenericDefinition: { } handleDef, TypeArguments: [EntityTypeSymbol]
            } sharedHandle && handleDef.Name == Declaration.RuntimeContract.Roamed &&
            !_registry.GetMemberRoutinesForType(type: handleDef)
                      .Any(predicate: r => r.Name == callLookupName &&
                                           r.Parameters.Count(predicate: p => p.Name != "me") == call.Arguments.Count) &&
            _registry.LookupMemberRoutine(type: dispatchType, memberRoutineName: callLookupName) is not { IsCommon: true })
        {
            dispatchType = sharedHandle.TypeArguments![0];
        }

        memberRoutine = _registry.LookupMemberRoutine(type: dispatchType,
            memberRoutineName: callLookupName,
            isFailable: isFailableMemberRoutineCall);

        // Call-site `!` is OPTIONAL: a bare (`x.retrieve()`) call may bind a failable
        // routine when only the failable form exists. The name is BARE and failability is
        // a structural flag, not part of the name — so a non-`!` call to a `!`-only routine
        // resolves to the failable form and is crash-on-failure (the UnhandledCrashableCall
        // warning is suppressed). Retry with isFailable: true when the bare lookup missed.
        if (memberRoutine == null && !isFailableMemberRoutineCall)
        {
            memberRoutine = _registry.LookupMemberRoutine(type: dispatchType,
                memberRoutineName: callLookupName,
                isFailable: true);
        }
        else if (!isFailableMemberRoutineCall && IsUniversalDefault(routine: memberRoutine) &&
                 _registry.LookupMemberRoutine(type: dispatchType, memberRoutineName: callLookupName,
                     isFailable: true) is { } ownFailable && !IsUniversalDefault(routine: ownFailable))
        {
            // The type's own failable routine (`Buffer[T].view!(first:, room:)`) comes before a routine written for
            // every type (`T.view()`), as it would if it were not failable.
            memberRoutine = ownFailable;
        }

        // Phase D: Transparent wrapper forwarding — if the memberRoutine isn't found directly on
        // the wrapper, synthesize a forwarder that delegates to the inner type's memberRoutine
        // via `Hijacked[T](me).extract().MemberRoutine(...)`.
        if (memberRoutine == null && Wrappers.IsWrapperType(type: dispatchType))
        {
            memberRoutine = TrySynthesizeWrapperForwarder(wrapperType: dispatchType,
                memberRoutineName: callLookupName,
                isFailable: isFailableMemberRoutineCall);
            // A bare call binds a failable inner routine too (`line.find(letter: ' ')` on a `Modifying[Text]`
            // reaches `Text.find!`), as it does on the inner value itself.
            if (memberRoutine == null && !isFailableMemberRoutineCall)
            {
                memberRoutine = TrySynthesizeWrapperForwarder(wrapperType: dispatchType,
                    memberRoutineName: callLookupName,
                    isFailable: true);
            }
        }
        // A wrapper that obeys a protocol only through its inner type (`Roamed[T] obeys Copyable when T
        // obeys Copyable`) finds the protocol's member or the universal derive (`duplicate` = `assign`), not
        // a routine of its own. The inner type's routine is the real one: `duplicate` on a Roamed handle is
        // the entity's own duplicate, never one more share.
        else if (memberRoutine?.OwnerType is ProtocolTypeSymbol or GenericParameterTypeSymbol &&
                 Wrappers.IsWrapperType(type: dispatchType) &&
                 TrySynthesizeWrapperForwarder(wrapperType: dispatchType,
                     memberRoutineName: callLookupName,
                     isFailable: isFailableMemberRoutineCall) is { } forwarded)
        {
            memberRoutine = forwarded;
        }

        ResolveTransparentMemberRoutine(objectType: objectType,
            isFailableMemberRoutineCall: isFailableMemberRoutineCall,
            callLookupName: callLookupName,
            dispatchType: ref dispatchType,
            memberRoutine: ref memberRoutine);

        // A token on a value of a type parameter (`parts: Viewing[TList]`) reaches the value: the call is the
        // value's, found through the parameter's constraints, and the token's `access()`/`control()` reaches it
        // once the instance is made (TokenReadLoweringPass).
        if (memberRoutine == null && dispatchType is RecordTypeSymbol
            {
                TypeArguments: [GenericParameterTypeSymbol held]
            } token && token.BareName is Declaration.RuntimeContract.Viewing or Declaration.RuntimeContract.Modifying)
        {
            dispatchType = held;
        }

        // Generic-parameter receiver: resolve via Obeys constraints from the current
        // routine and its owner type. e.g. `key.hash()` where `K obeys Hashable`
        // dispatches through Hashable's protocol memberRoutine.
        ResolveConstrainedMemberRoutine(isFailableMemberRoutineCall: isFailableMemberRoutineCall,
            callLookupName: callLookupName,
            dispatchType: dispatchType,
            memberRoutine: ref memberRoutine);

        // Associated-type receiver (`S/Iter`): resolve through the protocol its slot is bound by.
        ResolveProjectionMemberRoutine(isFailableMemberRoutineCall: isFailableMemberRoutineCall,
            callLookupName: callLookupName,
            dispatchType: dispatchType,
            memberRoutine: ref memberRoutine);

        // Ambiguous multi-overload seed. A routine's identity is (name, parameter-types), so once
        // >1 same-name overload is registered the name-only lookups above returned null BY DESIGN
        // (no first-wins — that was the S8-vs-S64 mis-pick bug class). Pin the unique overload from
        // the call shape: filter the candidates by arity + supplied named-argument names, preferring
        // the requested failability. A single survivor IS the answer. Several survivors differ only
        // by parameter TYPE (e.g. `Text.split(Char)` vs `split(Text)`) — scaffold with one so
        // the arguments can be analyzed for their expected param types, and set `ambiguousSeed` to
        // FORCE the argType-driven retry below to pin the unique (name, argTypes) match.
        ambiguousSeed = false;
        SynthesizeMemberVariantOnDemand(call: call,
            isFailableMemberRoutineCall: isFailableMemberRoutineCall,
            callLookupName: callLookupName,
            dispatchType: dispatchType,
            memberRoutine: ref memberRoutine,
            ambiguousSeed: ref ambiguousSeed);

        // Named-argument overload disambiguation. LookupMemberRoutine returns one overload by name.
        // When the call supplies a named argument that the initial overload lacks — e.g.
        // get_count with a predicate argument resolving first to the zero-arg get_count — prefer
        // the overload whose parameters cover every named argument. This MUST run before the
        // arguments are analyzed below: otherwise a callback argument is analyzed against a
        // missing/wrong parameter type, collapses to an error type, and the later type-based
        // overload retry can no longer recover the right memberRoutine.
        TryDisambiguateMemberOverloadByNamedArgs(call: call,
            callLookupName: callLookupName,
            dispatchType: dispatchType,
            memberRoutine: ref memberRoutine);
    }

    /// <summary>
    /// When the call supplies named arguments that the current candidate doesn't cover, searches
    /// for an overload whose parameter list covers all provided named-argument names. Updates
    /// <paramref name="memberRoutine"/> when a unique arity+name match is found.
    /// </summary>
    private void TryDisambiguateMemberOverloadByNamedArgs(CallExpression call,
        string callLookupName, TypeSymbol dispatchType, ref RoutineInfo? memberRoutine)
    {
        if (memberRoutine == null || call.Arguments.Count == 0 ||
            !call.Arguments.Any(predicate: a => a is NamedArgumentExpression))
        {
            return;
        }

        var providedNames = call.Arguments
                                .OfType<NamedArgumentExpression>()
                                .Select(selector: n => n.Name)
                                .ToList();
        // Capture in a local so the lambda below can close over it (ref params can't be captured).
        RoutineInfo currentCandidate = memberRoutine;
        bool covers = providedNames.All(predicate: n =>
            currentCandidate.Parameters.Any(predicate: p => p.Name == n));
        if (covers)
        {
            return;
        }

        var candidates = new List<RoutineInfo>();
        _registry.CollectMemberRoutineCandidates(type: dispatchType,
            memberRoutineName: callLookupName,
            candidates: candidates);
        RoutineInfo? byName = candidates.FirstOrDefault(predicate: c =>
            c.Parameters.Count == call.Arguments.Count &&
            providedNames.All(predicate: n => c.Parameters.Any(predicate: p => p.Name == n)));
        if (byName != null)
        {
            memberRoutine = byName;
        }
    }

    /// <summary>
    /// Binds <c>x.to()</c> to the specialization of the family whose result is the expected type (the declared
    /// variable, the return type, the parameter, or the payload of a <c>try</c>/<c>check</c> carrier).
    /// </summary>
    private TypeSymbol AnalyzeInferredSpecialization(CallExpression call, MemberExpression member,
        TypeSymbol objectType, List<RoutineInfo> family, TypeSymbol? expectedType)
    {
        if (expectedType is null or ErrorTypeSymbol or GenericParameterTypeSymbol)
        {
            ReportError(code: SemanticDiagnosticCode.ResultTypeArgumentUnknown,
                message: ResultTypeArgumentUnknownMessage(call: call, name: member.MemberName, typeParameter: null),
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        RoutineInfo? chosen = family.FirstOrDefault(predicate: r => r.TypeArguments is [var only] &&
                                                                    only.FullName == expectedType.FullName);
        if (chosen != null && IsOwnTypeConversion(name: member.MemberName, owner: objectType,
                typeArguments: [expectedType], location: call.Location))
        {
            chosen = null;
        }

        // No routine for exactly this type: one written for its kind (`needs TupleType T`) takes it, instantiated
        // for the type as an explicit `x.to[(S64, S64)]()` would be, and the call is bound to that instance.
        if (chosen == null && _registry.LookupKindGatedMemberRoutine(owner: objectType, name: member.MemberName,
                typeArguments: [expectedType]) is { } forKind)
        {
            var spelled = new GenericMemberRoutineCallExpression(Object: member.Object,
                MemberRoutineName: member.MemberName,
                TypeArguments: [new TypeExpression(Name: expectedType.Name, GenericArguments: null,
                    Location: call.Location) { KnownType = expectedType }],
                Arguments: call.Arguments,
                IsMemoryOperation: false,
                Location: call.Location);
            TypeSymbol result = AnalyzeGenericReceiverMemberRoutineCall(generic: spelled,
                objectType: objectType,
                memberRoutine: forKind,
                typeArgs: [expectedType]);
            call.ResolvedRoutine = spelled.ResolvedRoutine;
            call.LoweringKind = spelled.LoweringKind;
            call.IsInFlight = spelled.IsInFlight;
            return result;
        }

        if (chosen == null)
        {
            ReportSpecializationNotFound(name: member.MemberName, owner: objectType, typeArguments: [expectedType],
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        return AnalyzeResolvedMemberCall(call: call,
                   member: member,
                   objectType: objectType,
                   dispatchType: objectType,
                   memberRoutine: chosen,
                   expectedType: expectedType) ??
               ErrorTypeSymbol.Instance;
    }

    /// <summary>Reports a call of a specialization the receiver does not have: for <c>to</c>, a missing
    /// conversion.</summary>
    private void ReportSpecializationNotFound(string name, TypeSymbol owner, IReadOnlyList<TypeSymbol> typeArguments,
        SourceLocation location)
    {
        string arguments = string.Join(separator: ", ", values: typeArguments.Select(selector: WrittenTypeName));
        string ownerName = WrittenTypeName(type: owner);
        string message = name != ToConversionName
            ? $"'{ownerName}' has no '{name}[{arguments}]'."
            : owner is GenericParameterTypeSymbol
                ? $"'{ownerName}' is a type parameter, and conversions are written for each concrete type " +
                  $"('routine S64.to[{arguments}]()'), so a value of '{ownerName}' has none. Take the " +
                  $"parameter as '{arguments}', or convert where the type is known."
                : typeArguments is [{ } only] && (only.FullName == owner.FullName || only.Name == owner.Name)
                    ? $"The value is already {Article.For(name: owner.Name)} '{ownerName}'. Use it as it is, without '.to[{arguments}]()'."
                    : $"There is no conversion from '{ownerName}' to '{arguments}'." +
                      UnimportedConversionHint(name: name, owner: owner, typeArguments: typeArguments) +
                      ByteCharConversionHint(owner: owner.Name, target: arguments);
        ReportError(code: SemanticDiagnosticCode.SpecializationNotFound, message: message, location: location);
    }

    /// <summary>The import a missing specialization needs when a module this file doesn't import declares it for the
    /// receiver's type or a protocol it obeys (`(0 til n).to[List]()` is in `EmitterTools`), or an empty text.</summary>
    private string UnimportedConversionHint(string name, TypeSymbol owner, IReadOnlyList<TypeSymbol> typeArguments)
    {
        if (typeArguments is not [{ } only])
        {
            return "";
        }

        // A Mielia entity type argument is its shared handle (`Roamed[List]`): the routine names the type itself.
        string written = only.BareName == Declaration.RuntimeContract.Roamed && only.TypeArguments is [{ } inner]
            ? inner.BareName
            : only.BareName;
        return _registry.UnimportedModuleWithMemberRoutine(routineName: name, receiver: owner,
                   typeArgument: written) is { } module
            ? $" '{name}[{written}]' comes from the module '{module}', which this file does not import. " +
              $"Add `import {module}`."
            : "";
    }

    /// <summary>What is written instead of a conversion between a byte or a character and a number, which are named
    /// routines (<c>b.value()</c>, <c>c.codepoint()</c>, <c>Byte(v)</c>, <c>Char.from_codepoint(n:)</c>), with a
    /// leading space, or an empty string.</summary>
    private static string ByteCharConversionHint(string owner, string target)
    {
        bool number = target.Length > 1 && target[0] is 'U' or 'S' && char.IsAsciiDigit(c: target[1]);
        bool fromNumber = owner.Length > 1 && owner[0] is 'U' or 'S' && char.IsAsciiDigit(c: owner[1]);
        return (owner, target) switch
        {
            ("Byte", "U8") => " A byte's value is read with 'b.value()', a 'U8'.",
            ("Byte", _) when number => $" A byte's value is read with 'b.value()', a 'U8': 'b.value().to[{target}]()'.",
            ("Char", "U32") => " A character's codepoint is read with 'c.codepoint()', a 'U32'.",
            ("Char", _) when number =>
                $" A character's codepoint is read with 'c.codepoint()', a 'U32': 'c.codepoint().to[{target}]()'.",
            ("U8", "Byte") => " Every 'U8' is a byte: make one with 'Byte(v)'.",
            (_, "Byte") when fromNumber => $" Make a byte from a 'U8': 'Byte(v.to[U8]())'.",
            ("U32", "Char") => " Not every number is a character: make one with 'Char.from_codepoint(n: v)', which " +
                               "fails on a surrogate or a value above 0x10FFFF (recover with 'try').",
            (_, "Char") when fromNumber =>
                " Not every number is a character: make one from a 'U32' with " +
                "'Char.from_codepoint(n: v.to[U32]())', which fails on a surrogate or a value above 0x10FFFF " +
                "(recover with 'try').",
            _ => ""
        };
    }

    /// <summary>Whether a call in a program (not the library) converts a value to its own type.</summary>
    private bool IsOwnTypeConversion(string name, TypeSymbol owner, IReadOnlyList<TypeSymbol> typeArguments,
        SourceLocation location)
    {
        return name == ToConversionName && typeArguments is [{ } only] && SameTypeInRealm(a: only, b: owner) &&
               !IsStdlibFile(filePath: location.FileName);
    }

    /// <summary>Whether two types are the same type: the same name in the same language's library (Mielia's
    /// <c>List[Text]</c> and Revare's are two types of one name).</summary>
    internal static bool SameTypeInRealm(TypeSymbol a, TypeSymbol b)
    {
        return a.FullName == b.FullName && DefinitionOf(type: a).Realm == DefinitionOf(type: b).Realm;
    }

    /// <summary>The generic definition a type is an instance of, or the type itself.</summary>
    internal static TypeSymbol DefinitionOf(TypeSymbol type)
    {
        return type switch
        {
            RecordTypeSymbol { GenericDefinition: { } r } => r,
            EntityTypeSymbol { GenericDefinition: { } e } => e,
            ProtocolTypeSymbol { GenericDefinition: { } p } => p,
            _ => type
        };
    }

    /// <summary>The routine family conversions are written with: <c>routine S64.to[U8]()</c>.</summary>
    private const string ToConversionName = "to";

    /// <summary>
    /// A member call named after a type (<c>xs.List()</c>, <c>"42".S32()</c>) that resolved to no routine: a
    /// conversion is written <c>x.to[T]()</c>, so the error says that. Returns null when the name is not a type.
    /// </summary>
    private TypeSymbol? AnalyzeMemberChainConversion(CallExpression call, MemberExpression member,
        TypeSymbol objectType)
    {
        if (objectType is ErrorTypeSymbol || LookupTypeWithImports(name: member.MemberName) == null)
        {
            return null;
        }

        ReportError(code: SemanticDiagnosticCode.MemberRoutineNotFound,
            message: $"No routine '{member.MemberName}()' is defined on '{WrittenTypeName(type: objectType)}'. A conversion to " +
                     $"'{member.MemberName}' is written 'x.to[{member.MemberName}]()'.",
            location: call.Location);
        return ErrorTypeSymbol.Instance;
    }

    /// <summary>
    /// Resolves a module-qualified routine reference `moduleRef.routineName` to a module-level
    /// routine. <paramref name="moduleRef"/> may be a full single-segment module name (<c>ModuleA</c>)
    /// or the LEAF of a hierarchical imported module path (<c>JsonEncodeApi</c> →
    /// <c>Tests/Stdlib/JsonEncodeApi</c>) — a `/`-path can't be spelled in expression position because
    /// `/` is division. Candidate modules are the imported modules whose full path equals the ref or
    /// whose last `/`-segment equals it. Returns the unique matching routine, or null when none match.
    /// If more than one distinct routine matches (two imported modules sharing a leaf), reports an
    /// ambiguity error, sets <paramref name="ambiguous"/>, and returns null.
    /// </summary>
    private RoutineInfo? ResolveModuleQualifiedRoutine(string moduleRef, string routineName,
        SourceLocation location, out bool ambiguous, int arity = -1)
    {
        ambiguous = false;
        var matches = new List<RoutineInfo>();
        var seenKeys = new HashSet<string>(comparer: StringComparer.Ordinal);
        // `import IO/Console as C`: `C` names that module alone. The module's own name still reaches it too.
        string? aliased = ImportAliasModule(name: moduleRef);
        IEnumerable<string> candidates = aliased != null ? [aliased] : _importedModules;
        foreach (string module in candidates)
        {
            bool isLeafOrFull = aliased != null || module == moduleRef ||
                                module.LastIndexOf(value: '/') is var slash && slash >= 0 && module
                                   .AsSpan(start: slash + 1)
                                   .SequenceEqual(other: moduleRef);
            if (!isLeafOrFull)
            {
                continue;
            }

            // A routine set of generic overloads only is not under the plain name key.
            RoutineInfo? candidate = _registry.LookupRoutine(fullName: $"{module}.{routineName}") ??
                                     _registry.LookupGenericOverload(name: routineName, preferredArity: arity,
                                         module: module);
            if (candidate is { OwnerType: null } && seenKeys.Add(item: candidate.RegistryKey))
            {
                matches.Add(item: candidate);
            }
        }

        if (matches.Count > 1)
        {
            ambiguous = true;
            ReportError(code: SemanticDiagnosticCode.AmbiguousModuleQualifiedCall,
                message:
                $"'{moduleRef}.{routineName}' is ambiguous — it matches routines in multiple " +
                $"imported modules ({string.Join(separator: ", ", values: matches.Select(selector: m => m.BaseName))}). " +
                "Use a more specific module name.",
                location: location);
            return null;
        }

        return matches.Count == 1
            ? matches[index: 0]
            : null;
    }

    /// <summary>
    /// Finalizes a module-qualified routine call (`ModuleName.routine(...)`): binds the resolved
    /// module-level routine to the call, records failable-call bookkeeping, validates access and
    /// arguments, and returns the call's result type. Mirrors the standalone-routine branch of
    /// <see cref="AnalyzeCallExpression"/>; the callee stays a <c>MemberExpression</c> but the
    /// resolved routine has no owner, which is how codegen and reachability tell the two apart.
    /// </summary>
    private TypeSymbol AnalyzeModuleQualifiedRoutineCall(CallExpression call, RoutineInfo routine)
    {
        call.ResolvedRoutine = routine;
        call.LoweringKind = ClassifyStandaloneRoutineCall(routine: routine);

        // Track failable calls for error-handling variant generation (same rule as a bare call).
        if (routine.IsFailable && _currentRoutine != null)
        {
            _currentRoutine.HasFailableCalls = true;
            _currentRoutine.FailableCallees.Add(item: routine);

            if (!_currentRoutine.IsFailable && _currentRoutine.Name != StartRoutineName &&
                !_currentRoutine.IsSynthesized)
            {
                ReportWarning(code: SemanticWarningCode.UnhandledCrashableCall,
                    message:
                    $"Failable routine '{routine.Name}!' called without error handling. " +
                    UseWhenHint,
                    location: call.Location);
            }
        }

        ValidateRoutineAccess(routine: routine,
            accessLocation: call.Location,
            isCompilerSynthesized: call.IsSynthesizedLowering);
        AnalyzeCallArguments(routine: routine, arguments: call.Arguments, location: call.Location);
        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);

        TypeSymbol returnType = routine.ReturnType ??
                                _registry.LookupType(name: NoneTypeName) ?? ErrorTypeSymbol.Instance;
        call.IsInFlight = routine.IsInFlightReturn;

        return returnType;
    }

    private static CallLoweringKind ClassifyStandaloneRoutineCall(RoutineInfo routine)
    {
        if (routine.LlvmIrTemplate != null)
        {
            return CallLoweringKind.LlvmIntrinsic;
        }

        if (routine.IsSynthesized &&
            BuilderInfoProvider.IsBuilderQueryStandalone(name: routine.Name))
        {
            return CallLoweringKind.BuilderIntrinsic;
        }

        return CallLoweringKind.DirectRoutine;
    }

    private static CallLoweringKind ClassifyMemberRoutineCall(RoutineInfo memberRoutine)
    {
        if (memberRoutine.LlvmIrTemplate != null)
        {
            return CallLoweringKind.LlvmIntrinsic;
        }

        if (memberRoutine.IsSynthesized &&
            BuilderInfoProvider.IsBuilderQueryRoutine(name: memberRoutine.Name))
        {
            return CallLoweringKind.BuilderIntrinsic;
        }

        return CallLoweringKind.DirectMemberRoutine;
    }

    private static CallLoweringKind ClassifyConstruction(TypeSymbol type)
    {
        return WrapperShape.Is(type: type)
            ? CallLoweringKind.WrapperConstruction
            : CallLoweringKind.TypeConstructor;
    }

    /// <summary>
    /// Validates a called memberRoutine's <c>needs P in [...]</c> (<see cref="ConstraintKind.TypeEquality"/>)
    /// constraints when the constrained parameter is inherited from the receiver type rather than
    /// supplied as an explicit type argument — e.g. <c>Guarded[T, P].modify() needs P in [Exclusive,
    /// MultiRead]</c> called on a <c>Guarded[Counter, ReadOnly]</c>. The standard constraint validator
    /// (<c>TypeResolver.ValidateTypeEqualityConstraint</c>) only fires when a generic type/memberRoutine is
    /// explicitly instantiated, so receiver-bound parameters would otherwise go unchecked.
    /// </summary>
    /// <summary>What a Guarded's policy offers instead of the access it refused, or empty for any other receiver.</summary>
    private static string GuardedPolicyHint(TypeSymbol receiverType, MemberExpression member, string policy)
    {
        if (receiverType.BareName != Declaration.RuntimeContract.Guarded)
        {
            return "";
        }

        string holder = member.Object is IdentifierExpression named ? named.Name : "the handle";
        return (member.MemberName, policy) switch
        {
            ("view" or "view_enter", "Exclusive") =>
                $" A Guarded with the Exclusive policy lets one user in at a time, for reading too: read it inside " +
                $"'modifying {holder} as m', or share the value under the MultiRead policy to let readers in together.",
            ("modify" or "modify_enter", "ReadOnly") =>
                $" A Guarded with the ReadOnly policy is never changed, so nothing may write to it: read it directly or " +
                $"with '{holder}.view()', or share the value under the Exclusive or MultiRead policy to change it.",
            _ => ""
        };
    }

    private void ValidateReceiverInheritedTypeEqualityConstraints(RoutineInfo memberRoutine,
        TypeSymbol receiverType, MemberExpression member, SourceLocation location)
    {
        if (memberRoutine.GenericConstraints is not { Count: > 0 } constraints)
        {
            return;
        }

        // Map the receiver's generic parameter names to its bound type arguments. The names live on
        // the generic definition; the bindings on the resolved instance.
        List<string>? paramNames = receiverType.GenericParameters ??
                                   (receiverType as RecordTypeSymbol)?.GenericDefinition
                                 ?.GenericParameters;
        List<TypeSymbol>? boundArgs = receiverType.TypeArguments;
        if (paramNames is not { Count: > 0 } || boundArgs is not { Count: > 0 })
        {
            return;
        }

        foreach (GenericConstraintDeclaration constraint in constraints)
        {
            if (constraint.ConstraintType != ConstraintKind.TypeEquality ||
                constraint.ConstraintTypes is not { Count: > 0 } allowed)
            {
                continue;
            }

            int paramIndex = paramNames.IndexOf(item: constraint.ParameterName);
            if (paramIndex < 0 || paramIndex >= boundArgs.Count)
            {
                continue;
            }

            TypeSymbol bound = boundArgs[index: paramIndex];
            string boundBase = bound.BareName;
            string boundShort = boundBase.Contains(value: '.')
                ? boundBase[(boundBase.LastIndexOf(value: '.') + 1)..]
                : boundBase;

            bool inSet = allowed.Any(predicate: ce =>
                ce.Name == bound.Name || ce.Name == boundBase || ce.Name == boundShort);
            if (inSet)
            {
                continue;
            }

            // A routine split by this constraint (Guarded's `view()` per policy) is available for every set it is split
            // into, so the message names them all.
            string allowedList = string.Join(separator: ", ",
                values: _registry.KindVariantsOf(routine: memberRoutine)
                                 .SelectMany(selector: v => v.GenericConstraints ?? [])
                                 .Where(predicate: c => c.ConstraintType == ConstraintKind.TypeEquality &&
                                                        c.ParameterName == constraint.ParameterName)
                                 .SelectMany(selector: c => c.ConstraintTypes ?? [])
                                 .Select(selector: t => t.Name)
                                 .Distinct()
                                 .Order(comparer: StringComparer.Ordinal));
            ReportError(code: SemanticDiagnosticCode.TypeEqualityConstraintViolation,
                message: $"'{member.MemberName}()' is not available on '{receiverType.Name}': " +
                         $"'{boundShort}' is not in [{allowedList}] " +
                         $"(constraint on '{constraint.ParameterName}')." +
                         GuardedPolicyHint(receiverType: receiverType, member: member, policy: boundShort),
                location: location);
        }
    }


    private TypeSymbol? AnalyzeArgumentConstruction(CallExpression call,
        ref TypeSymbol? callableType)
    {

        if (callableType == null || call.Arguments.Count == 0)
        {
            return null;
        }

        // NOTE: explicit `Type(...)` construction resolves to FIXED-ARITY constructors only —
        // the variadic literal builder is a distinct `from_literal` static routine (never a
        // constructor), so `List(5)` stays the capacity ctor and only `[..]` literals lower to
        // the variadic path. No variadic packing here.

        // Field-init shorthand: `Point(x, y)` == `Point(x: x, y: y)` — pun bare identifiers
        // matching field names into named args before construction binding.
        List<MemberVariableInfo>? punFields = callableType switch
        {
            EntityTypeSymbol punEntity => punEntity.MemberVariables,
            RecordTypeSymbol punRecord => punRecord.MemberVariables,
            _ => null
        };
        if (punFields != null)
        {
            PunMatchingNamedArgs(arguments: call.Arguments,
                targetNames: punFields.Select(selector: f => f.Name)
                                      .ToList());
        }

        List<TypeSymbol> creatorArgTypes = AnalyzeConstructorArguments(call: call,
            callableType: callableType);

        TryInferVariantArmCreatorType(callableType: ref callableType,
            creatorArgTypes: creatorArgTypes);

        RoutineInfo? creator = _registry.LookupCreatorOverload(type: callableType,
            argTypes: creatorArgTypes);

        // A value's token passed where the value is wanted (an element of a `for` over a list) reads the value, as an
        // argument to a routine does (TokenReadLoweringPass inserts the read). A creator that takes the token itself
        // matched above.
        if (creator == null && creatorArgTypes.Any(predicate: t => ValueTokenTarget(type: t) != null))
        {
            creator = _registry.LookupCreatorOverload(type: callableType,
                argTypes: creatorArgTypes.Select(selector: t => ValueTokenTarget(type: t) ?? t).ToList());
        }

        // A creator on a generic DEFINITION (e.g. `Retained[T].create(from: T)`) cannot be
        // arg-matched: a concrete arg (`Node`) never "matches" the unbound param `T`, so the
        // overload matcher returns null. Fall back to the def's creator selected by arity — the
        // type args are inferred from it right below (callableType → the concrete instance).
        creator ??= FallbackGenericDefCreatorByArity(callableType: callableType,
            creatorArgTypes: creatorArgTypes,
            arguments: call.Arguments);

        // Field-init recovery: the by-TYPE overload lookup above misses when an argument's type failed
        // to resolve (e.g. a generic-call arg `hijacked_from[U64](addr)` left un-lowered by the reduced
        // stdlib-validation pipeline yields ErrorType, so no by-type creator matches). A memberwise
        // field-init `Type(field: value, ...)` is identified by NAMES, not arg types — every provided
        // name is a field of the type — so recover the synthesized all-fields creator by matching field
        // names. Keeps field-init construction resolving for EVERY type regardless of whether each arg
        // type resolved; a no-op in the full pipeline, where the by-type lookup already succeeds.
        creator ??= FallbackMemberwiseCreatorByFieldNames(callableType: callableType, call: call);

        // `T(from: x)` on a type parameter builds through the creator a protocol it obeys requires
        // (`needs T obeys Parsable`). Binding that requirement tells a recovery variant the call can
        // fail, and instantiation rebinds it to the concrete type's creator.
        if (creator == null && callableType is GenericParameterTypeSymbol creatorParameter)
        {
            creator = _registry.LookupMemberRoutineViaConstraints(param: creatorParameter,
                memberRoutineName: RoutineInfo.CreatorName,
                isFailable: null,
                constraints: ActiveConstraintsFor(paramName: creatorParameter.Name).ToList(),
                protocolResolver: LookupTypeWithImports,
                typeArgumentResolver: typeArgument => ResolveType(typeExpr: typeArgument));
        }

        TryInferGenericDefinitionCreatorType(callableType: ref callableType,
            creator: creator,
            creatorArgTypes: creatorArgTypes);
        // Re-resolve creator after type inference may have specialized callableType.
        if (creator != null && callableType is { IsGenericDefinition: false })
        {
            creator = _registry.LookupCreatorOverload(type: callableType,
                argTypes: creatorArgTypes) ?? creator;
        }

        // A memberwise construction that leaves out a member variable with no written default has nothing to put
        // there: name what is missing instead of leaving the call unbound for the emitter.
        if (creator == null && MissingMemberwiseFields(callableType: callableType, call: call) is { Count: > 0 } missing)
        {
            ReportMissingMemberwiseFields(call: call, type: callableType, missing: missing);
            return ErrorTypeSymbol.Instance;
        }

        // Trailing defaulted parameters may be left out; the emitter fills them in.
        if (creator == null || creator.Parameters.Any(predicate: p => p.IsVariadicParam) ||
            !RoutineCanAcceptArgCount(routine: creator, argCount: creatorArgTypes.Count))
        {
            return null;
        }

        if (ReportsCharFromCodepointBits(call: call, creator: creator))
        {
            return ErrorTypeSymbol.Instance;
        }

        CheckCreatorArgumentNames(arguments: call.Arguments, creator: creator, type: callableType);
        if (creator.IsSynthesized && callableType is not GenericParameterTypeSymbol)
        {
            ValidateMemberwiseConstructionAccess(type: callableType, arguments: call.Arguments, location: call.Location);
        }

        ValidateCreatorEntityOwnershipArgs(call: call,
            creator: creator,
            creatorArgTypes: creatorArgTypes);

        // A memberwise construction is not bound to its synthesized creator (it is built field by field), so
        // the member variables it leaves out get their written defaults here, not from the bound-call path.
        if (creator.IsSynthesized && creatorArgTypes.Count < creator.Parameters.Count)
        {
            AppendDefaultArguments(call: call, routine: creator, arguments: call.Arguments);
        }

        call.ConstructedType = callableType;
        call.LoweringKind = ClassifyConstruction(type: callableType);

        // `Type(...)` written *inside* Type's own `create` only needs the
        // inline base case when it resolves back to the SAME `create` we are
        // compiling — that is the genuine self-recursion to break. A call to a
        // *different* overload (e.g. `B128(from: hi)` resolving to
        // `create(from: U64)` inside `create(from: U128)`) is an ordinary
        // conversion and must keep its resolved routine; otherwise codegen is left
        // to guess and, for bit-carrier types like B128, mis-lowers it to a raw
        // `sext`/reinterpret of the integer into the i128 IEEE carrier.
        bool insideOwnCreate = _currentRoutine is { IsCreator: true } currentCreate &&
                               currentCreate.OwnerType != null &&
                               (currentCreate.OwnerType.FullName == callableType.FullName ||
                                currentCreate.OwnerType.Name == callableType.Name) &&
                               ReferenceEquals(objA: creator, objB: currentCreate);

        // Route through a *user-declared* `create` so its body/side-effects run.
        // The synthesized memberwise creator (IsSynthesized) is pure field-init and
        // is left to inline construction in codegen. A type parameter's creator (bound through a protocol it
        // obeys) is a real call that instantiation rebinds.
        if (!insideOwnCreate &&
            (!creator.IsSynthesized || callableType is GenericParameterTypeSymbol))
        {
            call.ResolvedRoutine = creator;
            TrackFailableConstructorCall(creator: creator,
                typeName: callableType.Name,
                location: call.Location);
        }

        call.IsInFlight = creator.IsInFlightReturn;
        // A field-by-field construction builds the type itself: after inference that is the concrete instance
        // (`Pair(first: 1, second: "one")` is a `Pair[S64, Text]`), not the definition the transient creator names.
        return creator.IsSynthesized && callableType is not GenericParameterTypeSymbol
            ? callableType
            : creator.ReturnType ?? callableType;
    }

    /// <summary>
    /// Analyzes each constructor argument, resolving the expected field type for contextual
    /// inference (e.g. literal adaptation). Returns the list of
    /// analyzed argument types to feed into creator overload resolution.
    /// </summary>
    private List<TypeSymbol> AnalyzeConstructorArguments(CallExpression call,
        TypeSymbol callableType)
    {
        // Variant construction auto-wraps the argument into the variant (e.g.
        // `Inner(7_s32)` -> Inner's S32 arm, `Inner(none)` -> Inner's None arm), so the
        // argument's contextual type is the variant itself. Without this, a bare `none`
        // argument has no expected type and errors S016.
        TypeSymbol? variantArgContext = callableType is VariantTypeSymbol
            ? callableType
            : null;
        var creatorArgTypes = new List<TypeSymbol>(capacity: call.Arguments.Count);
        int creatorPosIdx = 0;
        List<MemberVariableInfo>? ctorMemberVariables = callableType switch
        {
            EntityTypeSymbol entityCtor => entityCtor.MemberVariables,
            RecordTypeSymbol recordCtor => recordCtor.MemberVariables,
            _ => null
        };
        foreach (Expression arg in call.Arguments)
        {
            TypeSymbol? argExpected = variantArgContext;
            if (argExpected == null && ctorMemberVariables != null)
            {
                argExpected = ResolveConstructorArgExpectedType(arg: arg,
                    posIdx: creatorPosIdx,
                    argCount: call.Arguments.Count,
                    callableType: callableType,
                    ctorMemberVariables: ctorMemberVariables);
                creatorArgTypes.Add(item: AnalyzeExpression(expression: arg, expectedType: argExpected));
                creatorPosIdx++;
                continue;
            }

            creatorArgTypes.Add(item: AnalyzeExpression(expression: arg,
                expectedType: argExpected));
            creatorPosIdx++;
        }

        return creatorArgTypes;
    }

    /// <summary>
    /// Resolves the target field for a constructor argument at the given positional index,
    /// used to supply a contextual expected type for literal adaptation.
    /// </summary>
    private static MemberVariableInfo? ResolveCtorField(Expression arg, int posIdx,
        List<MemberVariableInfo> ctorMemberVariables)
    {
        if (arg is NamedArgumentExpression na)
        {
            return ctorMemberVariables.FirstOrDefault(predicate: mv => mv.Name == na.Name);
        }

        return posIdx < ctorMemberVariables.Count
            ? ctorMemberVariables[index: posIdx]
            : null;
    }

    /// <summary>
    /// Resolves the expected type for a constructor argument: first by matching the field name
    /// (or positional slot), then by falling back to the <c>create</c> parameter name when the
    /// user constructor's parameter names differ from the field names, then by substituting
    /// generic type parameters for a concrete instantiation.
    /// </summary>
    private TypeSymbol? ResolveConstructorArgExpectedType(Expression arg, int posIdx, int argCount,
        TypeSymbol callableType, List<MemberVariableInfo> ctorMemberVariables)
    {
        // Field-init constructor `T(field: value)` — the arg's expected type is the target
        // field's type, so a bare integer literal adapts to it (S64/…) instead of stalling
        // at the Mielia `Int` default (RV escapes this only because its default IS S64).
        // BOTH entity and record targets do inline field-init construction, so both need
        // this — gating on EntityTypeSymbol alone left RECORD constructors (`Point(x: 1)`)
        // with a null expected type → `1` stayed Int → codegen `Int`-into-`i64` /
        // pruned `Int.from_literal`. Inferring the field type is the builder's job.
        // A creator the type's author wrote decides first: `List[S64](count: 2, fill_value: n)` gives `2` the type
        // of the creator's `count` parameter, not of a member variable that happens to share the name.
        TypeSymbol? argExpected = WrittenCreatorParameterType(arg: arg, posIdx: posIdx, argCount: argCount,
            callableType: callableType);
        MemberVariableInfo? field = argExpected == null
            ? ResolveCtorField(arg: arg, posIdx: posIdx, ctorMemberVariables: ctorMemberVariables)
            : null;
        argExpected ??= field?.Type;

        // A USER constructor's PARAMETER names may differ from the field names
        // (`routine Pt(v: S64) -> Pt` with a field `x`), so the field-by-name lookup
        // above finds nothing → the bare literal would stall at Mielia's `Int`
        // default (→ a pruned `Int.from_literal`). Fall back to the matching
        // `create` param's type so `Pt(v: 3)` coerces `3` to the param's type.
        if (argExpected == null && arg is NamedArgumentExpression ctorArg)
        {
            argExpected = _registry.GetMemberRoutinesForType(type: callableType)
                                   .Where(predicate: m => m.IsCreator)
                                   .SelectMany(selector: m => m.Parameters)
                                   .FirstOrDefault(predicate: p => p.Name == ctorArg.Name)
                                  ?.Type;
        }

        // For a generic record/entity instantiation (Box[S64]), resolve the field's
        // formal param (`T`) to the concrete type arg so the literal conforms to S64,
        // not to the unresolved `T`.
        if (argExpected != null && callableType is
                { IsGenericResolution: true, TypeArguments: not null })
        {
            argExpected = SubstituteTypeParameters(type: argExpected, genericType: callableType);
        }

        return argExpected;
    }

    /// <summary>
    /// The type the written creators of <paramref name="callableType"/> give an argument: the parameter of that
    /// name, or the one at <paramref name="posIdx"/> among the creators taking exactly <paramref name="argCount"/>
    /// parameters, when they all agree on its type. Null when no written creator has it, or when they disagree (the
    /// arguments pick then).
    /// </summary>
    private TypeSymbol? WrittenCreatorParameterType(Expression arg, int posIdx, int argCount, TypeSymbol callableType)
    {
        TypeSymbol owner = DefinitionOf(type: callableType);
        List<RoutineInfo> written = _registry.GetMemberRoutinesForType(type: owner)
                                             .Where(predicate: m => m.IsCreator && !m.IsSynthesized)
                                             .ToList();
        IEnumerable<ParamInfo> candidates = arg is NamedArgumentExpression named
            ? written.SelectMany(selector: m => m.Parameters).Where(predicate: p => p.Name == named.Name)
            : written.Where(predicate: m => m.Parameters.Count == argCount)
                     .Select(selector: m => m.Parameters[index: posIdx]);
        List<TypeSymbol> types = candidates.Select(selector: p => p.Type)
                                           .DistinctBy(keySelector: t => t.FullName)
                                           .ToList();
        return types is [{ } only] ? only : null;
    }

    /// <summary>
    /// When the callable type is a generic definition and the sole constructor argument is a
    /// variant, adopts the type arguments of the matching variant arm so that (for example)
    /// <c>Dict(from: sv)</c> resolves to the concrete <c>Dict[Text, SerialValue]</c> arm type
    /// instead of the bare generic definition.
    /// </summary>
    private static void TryInferVariantArmCreatorType(ref TypeSymbol callableType,
        List<TypeSymbol> creatorArgTypes)
    {
        // Type-arg inference for a variant arm extractor: `Dict(from: sv)` where `Dict` is a
        // generic definition and the single argument is a variant — adopt the type args of the
        // variant's arm whose generic base is `Dict`.
        if (!callableType.IsGenericDefinition ||
            creatorArgTypes is not [VariantTypeSymbol argVariant])
        {
            return;
        }

        string baseName = callableType.Name;
        VariantMemberInfo? matchArm = argVariant.Members.FirstOrDefault(predicate: m =>
            !m.IsNone && m.Type is not null && (m.Type switch
            {
                EntityTypeSymbol e => e.GenericDefinition?.Name,
                RecordTypeSymbol r => r.GenericDefinition?.Name,
                _ => null
            } ?? m.Type.Name) == baseName);
        if (matchArm?.Type is { } inferredArmType)
        {
            callableType = inferredArmType;
        }
    }

    /// <summary>
    /// When a creator exists on a generic definition, infers the concrete type arguments from
    /// the constructor's parameter types and re-specializes <paramref name="callableType"/> to
    /// the resulting concrete instance (e.g. <c>Retained(from: n)</c> → <c>Retained[Node]</c>).
    /// Mutates <paramref name="callableType"/> in place; the caller must re-lookup the creator
    /// on the new concrete type.
    /// </summary>
    /// <summary>
    /// When the overload-matched creator is null on a generic-definition type, falls back to the
    /// single arity-matching creator from the definition's member routine list. A concrete arg
    /// (`Node`) never matches the unbound param `T` in the overload matcher, so this arity-only
    /// fallback seeds the creator before type-arg inference specializes the callableType.
    /// </summary>
    private RoutineInfo? FallbackGenericDefCreatorByArity(TypeSymbol callableType,
        List<TypeSymbol> creatorArgTypes, List<Expression> arguments)
    {
        if (!callableType.IsGenericDefinition ||
            callableType.GenericParameters is not { Count: > 0 } defParams)
        {
            return null;
        }

        // A candidate takes as many arguments as the call gives, and has a parameter for each name the call
        // gives: `Set(from: xs)` is not `Set(key: k)`.
        var named = arguments.OfType<NamedArgumentExpression>()
                             .Select(selector: a => a.Name)
                             .ToList();
        var defCreators = _registry.GetMemberRoutinesForType(type: callableType)
                                   .Where(predicate: m =>
                                        m.IsCreator && m.Parameters.Count == creatorArgTypes.Count &&
                                        named.All(predicate: n => m.Parameters.Any(predicate: p => p.Name == n)) &&
                                        TakesFixedParameterArguments(candidate: m, creatorArgTypes: creatorArgTypes,
                                            arguments: arguments))
                                   .ToList();
        if (defCreators.Count <= 1)
        {
            return defCreators.Count == 1 ? defCreators[index: 0] : null;
        }

        // Several creators take the same names (`List(from: Set[T])`, `List(from: RV::List[T])`). Bind the
        // type arguments through each and ask the concrete type for a creator taking these arguments: the call
        // means the one creator they all lead to.
        var reached = new List<(RoutineInfo Candidate, RoutineInfo Concrete)>();
        foreach (RoutineInfo candidate in defCreators)
        {
            var inferred = new TypeSymbol?[defParams.Count];
            for (int i = 0; i < creatorArgTypes.Count; i++)
            {
                InferMemberRoutineTypeArgumentsFromTypes(paramType: candidate.Parameters[index: i].Type,
                    argType: creatorArgTypes[index: i],
                    genericParameters: defParams,
                    inferred: inferred);
            }

            if (inferred.All(predicate: t => t is not null) &&
                _registry.GetOrCreateResolution(genericDef: callableType,
                    typeArguments: inferred.Select(selector: t => t!).ToList()) is { } concrete &&
                _registry.LookupCreatorOverload(type: concrete, argTypes: creatorArgTypes) is
                    { } concreteCreator)
            {
                reached.Add(item: (candidate, concreteCreator));
            }
        }

        if (reached.Select(selector: r => r.Concrete.RegistryKey).Distinct().Count() != 1)
        {
            return null;
        }

        return reached.FirstOrDefault(predicate: r => ReferenceEquals(objA: r.Concrete.GenericDefinition,
                           objB: r.Candidate))
                      .Candidate ?? reached[index: 0].Candidate;
    }

    /// <summary>
    /// Whether every argument that goes to a parameter whose type names no type parameter fits that parameter:
    /// <c>List(xs)</c> is not <c>List(capacity: ...)</c>, since a list is no <c>Int</c>. A parameter that names a
    /// type parameter is matched by inference, a number literal adapts to its parameter, and an argument whose type
    /// did not resolve is left to the error already reported for it.
    /// </summary>
    private bool TakesFixedParameterArguments(RoutineInfo candidate, List<TypeSymbol> creatorArgTypes,
        List<Expression> arguments)
    {
        for (int i = 0; i < creatorArgTypes.Count && i < arguments.Count; i++)
        {
            Expression argument = arguments[index: i];
            ParamInfo? parameter = argument is NamedArgumentExpression namedArgument
                ? candidate.Parameters.FirstOrDefault(predicate: p => p.Name == namedArgument.Name)
                : i < candidate.Parameters.Count
                    ? candidate.Parameters[index: i]
                    : null;
            Expression value = argument is NamedArgumentExpression n ? n.Value : argument;
            TypeSymbol argType = creatorArgTypes[index: i];
            if (parameter == null || argType is ErrorTypeSymbol || value is LiteralExpression ||
                MentionsGenericParameter(type: parameter.Type))
            {
                continue;
            }

            if (!IsAssignableTo(source: argType, target: parameter.Type))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Field-init recovery when the by-TYPE creator lookup missed because an argument's type failed to
    /// resolve. A memberwise <c>Type(field: value, ...)</c> is identified by NAMES: every named argument
    /// is a field of the type and the arity matches the field count. Returns the synthesized all-fields
    /// creator (params == the fields, registered by AutoWiredRegistrationPass) matched by field-NAME set
    /// rather than arg types, so field-init construction resolves even when an arg type is ErrorType (as
    /// in the reduced stdlib-validation pipeline, whose un-lowered generic-call args do not resolve).
    /// Null when the call is not a name-complete field-init (arity/name mismatch, positional, or a
    /// non-aggregate target) — so it never displaces a genuine by-type overload match.
    /// </summary>
    /// <summary>
    /// The member variables a field-by-field construction leaves out that have no written default, when every
    /// argument names a member variable of a record or entity (<c>Size(width: 3)</c> for a <c>Size</c> with
    /// <c>width</c> and <c>height</c>). Null when the call is not such a construction.
    /// </summary>
    /// <summary>Reports a field-by-field construction that leaves out <paramref name="missing"/>, member variables
    /// with no written default, with the whole call written out.</summary>
    private void ReportMissingMemberwiseFields(CallExpression call, TypeSymbol type, List<string> missing)
    {
        List<MemberVariableInfo> fields = type is EntityTypeSymbol e
            ? e.MemberVariables
            : ((RecordTypeSymbol)type).MemberVariables;
        string all = string.Join(separator: ", ", values: fields.Select(selector: f => $"{f.Name}: ..."));
        ReportError(code: SemanticDiagnosticCode.MissingRequiredMemberVariable,
            message: $"'{type.Name}' is built from its member variables, and this leaves out " +
                     $"'{string.Join(separator: "', '", values: missing)}', which " +
                     (missing.Count == 1 ? "has" : "have") + " no default. Give each one a value: " +
                     $"'{type.Name}({all})'.",
            location: call.Location);
    }

    private static List<string>? MissingMemberwiseFields(TypeSymbol callableType, CallExpression call)
    {
        List<MemberVariableInfo>? fields = callableType switch
        {
            EntityTypeSymbol e => e.MemberVariables,
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (fields is not { Count: > 0 } || call.Arguments.Count >= fields.Count ||
            !call.Arguments.All(predicate: a =>
                a is NamedArgumentExpression named && fields.Any(predicate: f => f.Name == named.Name)))
        {
            return null;
        }

        var provided = call.Arguments.OfType<NamedArgumentExpression>()
                           .Select(selector: a => a.Name)
                           .ToHashSet(comparer: StringComparer.Ordinal);
        return fields.Where(predicate: f => !f.HasDefaultValue && !provided.Contains(item: f.Name))
                     .Select(selector: f => f.Name)
                     .ToList();
    }

    private RoutineInfo? FallbackMemberwiseCreatorByFieldNames(TypeSymbol callableType, CallExpression call)
    {
        List<MemberVariableInfo>? fields = callableType switch
        {
            EntityTypeSymbol e => e.MemberVariables,
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (fields is not { Count: > 0 } || call.Arguments.Count != fields.Count)
        {
            return null;
        }

        // Every argument must be a NAMED arg naming a field (positional field-init was already punned to
        // named form by PunMatchingNamedArgs before this point).
        var fieldNames = fields.Select(selector: f => f.Name).ToHashSet();
        foreach (Expression arg in call.Arguments)
        {
            if (arg is not NamedArgumentExpression named || !fieldNames.Contains(item: named.Name))
            {
                return null;
            }

            // The recovery is for an argument whose type did not resolve. An argument that did resolve, to
            // a type its member variable cannot hold (an `Int` for a `Real`), is a real mismatch: the
            // by-type lookup was right to find no creator, and the construction is reported as such.
            TypeSymbol fieldType = fields.First(predicate: f => f.Name == named.Name).Type;
            if (callableType is { IsGenericResolution: true, TypeArguments: not null })
            {
                fieldType = SubstituteTypeParameters(type: fieldType, genericType: callableType);
            }

            if (named.Value.ResolvedType is { Category: not TypeCategory.Error } argType &&
                fieldType.Category != TypeCategory.Error && !MentionsGenericParameter(type: fieldType) &&
                !IsAssignableTo(source: argType, target: fieldType))
            {
                return null;
            }
        }

        // Prefer a registered memberwise creator (entities get one from AutoWiredRegistrationPass),
        // matched by field-NAME set rather than by arg types.
        RoutineInfo? registered = _registry.GetMemberRoutinesForType(type: callableType)
                                           .FirstOrDefault(predicate: m =>
                                                m.IsCreator && m.Parameters.Count == fields.Count &&
                                                m.Parameters.Select(selector: p => p.Name)
                                                 .ToHashSet()
                                                 .SetEquals(other: fieldNames));
        if (registered != null)
        {
            return registered;
        }

        // A RECORD has no registered memberwise creator — its field-init is inline construction — so
        // synthesize a transient all-fields creator here. The caller treats a synthesized creator as
        // inline field-init (it emits no ResolvedRoutine), so this only supplies the ConstructedType /
        // arity the resolution needs; codegen still does inline field construction.
        return new RoutineInfo(name: RoutineInfo.CreatorName)
        {
            Kind = RoutineKind.Creator,
            OwnerType = callableType,
            Parameters = fields.Select(selector: f => new ParamInfo(name: f.Name, type: f.Type))
                               .ToList(),
            ReturnType = callableType,
            IsSynthesized = true
        };
    }

    private void TryInferGenericDefinitionCreatorType(ref TypeSymbol callableType,
        RoutineInfo? creator, List<TypeSymbol> creatorArgTypes)
    {
        // Generic-def constructor routed through a user `create`: infer the wrapper's type args
        // from the creator's params so callableType becomes the CONCRETE instance and the creator
        // re-resolves to its instantiated form. `Retained(from: n)` (n: Node) → creator
        // `Retained[T].create(from: T)` binds T = Node ⇒ `Retained[Node]`, so ConstructedType,
        // ResolvedRoutine, and result type all match the explicit `Retained[Node](from: n)` path
        // (else codegen calls an uninstantiated create → AccessViolation). Reuses the already-
        // analyzed creatorArgTypes so `steal`-marked args are not re-analyzed (no double deadref).
        if (creator == null || !callableType.IsGenericDefinition ||
            callableType.GenericParameters is not { Count: > 0 } ctorDefParams)
        {
            return;
        }

        var ctorInferred = new TypeSymbol?[ctorDefParams.Count];
        int ctorArgN = Math.Min(val1: creator.Parameters.Count, val2: creatorArgTypes.Count);
        for (int ci = 0; ci < ctorArgN; ci++)
        {
            InferMemberRoutineTypeArgumentsFromTypes(
                paramType: creator.Parameters[index: ci].Type,
                argType: creatorArgTypes[index: ci],
                genericParameters: ctorDefParams,
                inferred: ctorInferred);
        }

        if (ctorInferred.All(predicate: t => t is not null) &&
            _registry.GetOrCreateResolution(genericDef: callableType,
                typeArguments: ctorInferred.Select(selector: t => t!)
                                           .ToList()) is { } ctorConcrete)
        {
            callableType = ctorConcrete;
        }
    }

    /// <summary>
    /// RV-S413 for constructor calls: reports an error when a bare entity is passed to a
    /// consuming entity parameter without an explicit <c>steal</c>. Verb-wrapped args
    /// (<c>steal x</c>, <c>x.copy()</c>) are <c>StealExpression</c>/<c>CallExpression</c>
    /// nodes, not <c>IdentifierExpression</c>/<c>MemberExpression</c>, so they pass freely.
    /// No-op in Mielia mode (Mielia does not use the RV ownership transfer model).
    /// </summary>
    private void ValidateCreatorEntityOwnershipArgs(CallExpression call, RoutineInfo creator,
        List<TypeSymbol> creatorArgTypes)
    {
        // RV-S413 for CONSTRUCTOR/creator calls: a bare entity passed to a consuming
        // entity parameter needs an explicit `steal` — same rule AnalyzeCallArguments
        // enforces for ordinary calls, but the creator path analyzes args separately and
        // used to bypass it. Without this, `Bytes(from_list: raw)` (raw a bare List entity)
        // slips through un-stolen; the callee owns and tears down the param while the
        // caller still owns `raw` → double-free once the param type's `destruct` is
        // materialized. Verb-wrapped args (`steal x`, `x.copy()`) are Steal/Call nodes, not
        // Identifier/Member, so they are excluded automatically.
        for (int ci = 0; ci < call.Arguments.Count; ci++)
        {
            Expression cArg = call.Arguments[index: ci];
            Expression cArgValue = cArg is NamedArgumentExpression cna ? cna.Value : cArg;
            ParamInfo? cParam;
            if (cArg is NamedArgumentExpression cNamed)
            {
                cParam = creator.Parameters.FirstOrDefault(predicate: p => p.Name == cNamed.Name);
            }
            else
            {
                cParam = ci < creator.Parameters.Count ? creator.Parameters[index: ci] : null;
            }

            // A parameter that takes an entity, or an `E?` (an entity that may be absent: the same original).
            // A place that stores a value of a protocol keeping entities takes an entity the same way.
            if (cParam is { Type: var cParamType } &&
                (IsEntityOrOptionalEntity(type: cParamType) || StoresEntities(type: cParamType)) &&
                ReadsKeptEntity(value: cArgValue, includeVariables: true) &&
                creatorArgTypes[index: ci] is { } cArgEntity && IsEntityOrOptionalEntity(type: cArgEntity) &&
                ChecksHolderOf(type: cArgEntity))
            {
                string creatorName = string.IsNullOrEmpty(value: creator.Name)
                    ? creator.OwnerType?.Name ?? "the creator"
                    : creator.Name;
                ReportError(code: SemanticDiagnosticCode.BareEntityAssignment,
                    message: KeptEntityMessage(
                        action: $"'{creatorName}' keeps what its '{cParam.Name}' is given, and you are passing it",
                        value: cArgValue, type: cArgEntity),
                    location: cArgValue.Location);
            }
        }
    }

    /// <summary>Whether <paramref name="type"/> is a stored value of a protocol keeping entities, or a <c>P?</c> of
    /// one.</summary>
    private bool StoresEntities(TypeSymbol type)
    {
        TypeSymbol held = type is { BareName: "Optional", TypeArguments: [{ } inner] } ? inner : type;
        return Declaration.TypeRegistry.DispatchedProtocol(type: held) != null && _registry.IsEntityKind(type: held);
    }

    private static bool IsEntityOrOptionalEntity(TypeSymbol type)
    {
        return type is EntityTypeSymbol ||
               type is { BareName: "Optional", TypeArguments: [EntityTypeSymbol] };
    }

    /// <summary>
    /// Records a failable constructor call on the enclosing routine and emits
    /// <see cref="SemanticWarningCode.UnhandledCrashableCall"/> when the enclosing routine is
    /// non-failable and not synthesized. Mirrors the same tracking done for failable member
    /// routine calls so that constructor failability propagates correctly.
    /// </summary>
    private void TrackFailableConstructorCall(RoutineInfo creator, string typeName,
        SourceLocation location)
    {
        // Failability propagation for failable constructors (e.g. `U32!(x)`
        // routing to `U32.create!(from: U64)`).
        if (!creator.IsFailable || _currentRoutine == null)
        {
            return;
        }

        _currentRoutine.HasFailableCalls = true;
        _currentRoutine.FailableCallees.Add(item: creator);
        if (!_currentRoutine.IsFailable && _currentRoutine.Name != StartRoutineName &&
            !_currentRoutine.IsSynthesized)
        {
            ReportWarning(code: SemanticWarningCode.UnhandledCrashableCall,
                message: $"Failable constructor '{typeName}!' called without error handling. " +
                         UseWhenHint,
                location: location);
        }
    }

    private void RecoverMissingFreeOverload(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is { IsVariadic: false } && call.Arguments.Count > routine.Parameters.Count)
        {
            RoutineInfo? variadicGeneric = _registry.LookupVariadicGenericOverload(name: callName);
            if (variadicGeneric != null)
            {
                List<TypeSymbol>? inferred =
                    InferGenericTypeArguments(genericRoutine: variadicGeneric,
                        arguments: call.Arguments);
                routine = inferred != null
                    ? _registry.GetOrCreateRoutineResolution(genericDef: variadicGeneric,
                        typeArguments: inferred)
                    : variadicGeneric;
                call.ResolvedRoutine = routine;
            }
        }
    }

    private void ResolveFreeOverloadByArgumentTypes(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is not { IsGenericDefinition: false } || call.Arguments.Count == 0 ||
            routine.Parameters.Count != call.Arguments.Count)
        {
            return;
        }

        if (TryResolveFreeOverloadByLiteralDefaults(call: call,
                callName: callName,
                routine: ref routine))
        {
            return;
        }

        if (!HasArgumentTypeMismatch(call: call, routine: routine))
        {
            return;
        }

        // Collect all resolved arg types for better overload disambiguation, in the bound routine's parameter
        // order: a named argument stands at its parameter's position.
        var resolvedArgTypes = new List<TypeSymbol>();
        List<Expression> ordered = OrderByParameters(arguments: call.Arguments, routine: routine);
        for (int i = 0; i < ordered.Count; i++)
        {
            Expression actualArg = ordered[index: i] is NamedArgumentExpression nai
                ? nai.Value
                : ordered[index: i];
            // A lambda's untyped parameters take their types from the parameter it is bound to: without one it
            // has nothing to infer them from.
            TypeSymbol argType = actualArg is LambdaExpression
                ? AnalyzeExpression(expression: actualArg, expectedType: routine.Parameters[index: i].Type)
                : AnalyzeExpression(expression: actualArg);
            if (argType != ErrorTypeSymbol.Instance)
            {
                resolvedArgTypes.Add(item: argType);
            }
        }

        // Bare callName misses module-qualified overloads (the routines register
        // under `Module.name#params`). Fall back to the resolved routine's qualified
        // BaseName so overload resolution finds sibling overloads in the same module.
        RoutineInfo? better = LookupVisibleFreeOverload(callName: callName,
            routine: routine,
            argTypes: resolvedArgTypes);
        // Only accept a CONCRETE overload here. A generic definition can leak out of the
        // by-argType lookup when an argument is itself a bare generic parameter whose NAME
        // collides with the overload's own parameter name (e.g. arg `value: T` at a call
        // inside `wrap[T]`, matching `tag[T](value: T)`'s registry key `tag#T`). Taking it
        // raw would leave `routine` an un-inferred generic def → RV-S161. Fall through to
        // the generic-overload + inference path below instead.
        if (better is { IsGenericDefinition: false } && better != routine)
        {
            routine = better;
            call.ResolvedRoutine = routine;
            return;
        }

        TryRebindFreeOverloadAsGeneric(call: call,
            callName: callName,
            routine: ref routine);
    }

    /// <summary>
    /// A call whose arguments include a bare unsuffixed literal first looks for the overload taking the
    /// literals' DEFAULT types (B64 / S64, or Mielia's defaults). <paramref name="routine"/> arrives as the
    /// first overload registered under the bare name, and a bare literal conforms to any numeric parameter,
    /// so without this `hypot_unchecked(x: 0.1, y: 0.2)` bound whichever overload's file registered first
    /// (B128) instead of the B64 one a literal defaults to. Returns false (leaving the conformance path to
    /// run) when there is no bare literal or no concrete overload for the default types.
    /// </summary>
    private bool TryResolveFreeOverloadByLiteralDefaults(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        bool hasBareLiteral = call.Arguments.Any(predicate: a =>
            (a is NamedArgumentExpression na
                ? na.Value
                : a) is LiteralExpression
            {
                LiteralType: TokenType.UndecidedInteger or TokenType.UndecidedDecimal
            });
        if (!hasBareLiteral || routine == null)
        {
            return false;
        }

        // In the routine's parameter order, as the default-types lookup and the comparison below read them.
        var defaultArgTypes = new List<TypeSymbol>(capacity: call.Arguments.Count);
        List<Expression> ordered = OrderByParameters(arguments: call.Arguments, routine: routine);
        for (int i = 0; i < ordered.Count; i++)
        {
            Expression actualArg = ordered[index: i] is NamedArgumentExpression na
                ? na.Value
                : ordered[index: i];
            // Only a bare literal is read at its default type here: that is what picks the overload. Anything
            // else takes the type of the parameter it is bound to, as it will when the call is checked: a lambda
            // needs it to type its parameters, and a `none` has no type without it.
            bool bareLiteral = actualArg is LiteralExpression
            {
                LiteralType: TokenType.UndecidedInteger or TokenType.UndecidedDecimal
            };
            // The default type is read off the literal without analyzing it: the call is analyzed again once the
            // overload is known, and a number too wide for its default type must not be reported here.
            TypeSymbol argType = bareLiteral
                ? LookupTypeWithImports(name: MapLiteralTypeName(literal: (LiteralExpression)actualArg) ?? "") ??
                  ErrorTypeSymbol.Instance
                : i < routine.Parameters.Count
                    ? AnalyzeExpression(expression: actualArg, expectedType: routine.Parameters[index: i].Type)
                    : AnalyzeExpression(expression: actualArg);
            if (argType == ErrorTypeSymbol.Instance)
            {
                return false;
            }

            defaultArgTypes.Add(item: argType);
        }

        // Already the overload for the default types: nothing to rebind. (Looking it up again could hand back
        // a same-signature sibling.)
        if (routine.Parameters.Count == defaultArgTypes.Count &&
            routine.Parameters.Select(selector: p => p.Type.FullName)
                   .SequenceEqual(second: defaultArgTypes.Select(selector: t => t.FullName)))
        {
            return false;
        }

        RoutineInfo? byDefaults = LookupVisibleFreeOverload(callName: callName,
            routine: routine,
            argTypes: defaultArgTypes);
        if (byDefaults is not { IsGenericDefinition: false })
        {
            return false;
        }

        routine = byDefaults;
        call.ResolvedRoutine = routine;
        return true;
    }

    /// <summary>
    /// Returns true when any argument's analyzed type does not match the corresponding
    /// parameter type of <paramref name="routine"/> (by full name or assignability).
    /// Used to determine whether overload re-resolution is necessary.
    /// </summary>
    /// <summary>
    /// The call's arguments in <paramref name="routine"/>'s parameter order: positional ones keep their
    /// place, a named one moves to its parameter's position (an unknown name stays where it is written).
    /// </summary>
    private static List<Expression> OrderByParameters(List<Expression> arguments, RoutineInfo routine)
    {
        if (!arguments.Any(predicate: a => a is NamedArgumentExpression))
        {
            return arguments;
        }

        return arguments
              .Select(selector: (a, i) => (Argument: a,
                   Position: a is NamedArgumentExpression named &&
                             routine.Parameters.FindIndex(match: p => p.Name == named.Name) is var slot and >= 0
                       ? slot
                       : i))
              .OrderBy(keySelector: x => x.Position)
              .Select(selector: x => x.Argument)
              .ToList();
    }

    /// <summary>
    /// The free overload of <paramref name="callName"/> for <paramref name="argTypes"/> a call may rebind to:
    /// the bound routine's own overload set first (its module-qualified base name), then any overload by the
    /// bare name — but only one visible here (this module, System, or an imported module). A routine of the same
    /// name in a module this file does not import must not take the call.
    /// </summary>
    private RoutineInfo? LookupVisibleFreeOverload(string callName, RoutineInfo routine, List<TypeSymbol> argTypes)
    {
        // The registry's lookup falls back to the bare name across modules even for a qualified base name,
        // so both results are filtered.
        if (_registry.LookupRoutineOverload(baseName: routine.BaseName, argTypes: argTypes) is { } sameSet &&
            IsFreeRoutineVisible(routine: sameSet))
        {
            return sameSet;
        }

        // The bare-name lookup can hand back the only routine of that name whatever it takes (the library's
        // `two_sum(a: B64, b: B64)` for a program's `two_sum(nums:, target:)`): it counts only when it takes the
        // arguments.
        return _registry.LookupRoutineOverload(baseName: callName, argTypes: argTypes) is { } byName &&
               IsFreeRoutineVisible(routine: byName) && TakesArgumentTypes(routine: byName, argTypes: argTypes)
            ? byName
            : null;
    }

    /// <summary>Whether <paramref name="routine"/> has a parameter for each of <paramref name="argTypes"/>, in order,
    /// that takes it.</summary>
    private bool TakesArgumentTypes(RoutineInfo routine, List<TypeSymbol> argTypes)
    {
        List<ParamInfo> parameters = routine.Parameters.Where(predicate: p => p.Name != "me").ToList();
        return parameters.Count >= argTypes.Count && argTypes.Select(selector: (t, i) =>
                   parameters[index: i].Type is GenericParameterTypeSymbol ||
                   IsAssignableTo(source: t, target: parameters[index: i].Type))
              .All(predicate: ok => ok);
    }

    /// <summary>The module a module-qualified call (<c>Console.show(...)</c>) named while its overload is picked:
    /// only that module's routines are candidates then.</summary>
    private (string Module, string Name)? _qualifiedCall;

    /// <summary>Whether a free routine is visible in the file being analyzed: declared in this module, in
    /// System, or in an imported module (and not narrowed out by the import).</summary>
    private bool IsFreeRoutineVisible(RoutineInfo routine)
    {
        // Only the qualified call's own routine set is restricted: the calls inside its arguments resolve as usual.
        if (_qualifiedCall is var (module, name) && routine.Name == name)
        {
            return string.Equals(a: routine.Module, b: module, comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        return string.IsNullOrEmpty(value: routine.Module) || routine.Module == "System" ||
               routine.Module == _currentModuleName ||
               _importedModules.Contains(item: routine.Module) &&
               !IsNarrowedOut(module: routine.Module, name: routine.Name);
    }

    private bool HasArgumentTypeMismatch(CallExpression call, RoutineInfo routine)
    {
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            Expression argExpr = call.Arguments[index: i] is NamedArgumentExpression nax
                ? nax.Value
                : call.Arguments[index: i];
            // A named argument binds the parameter of its name, wherever it is written.
            ParamInfo? bound = call.Arguments[index: i] is NamedArgumentExpression named
                ? routine.Parameters.FirstOrDefault(predicate: p => p.Name == named.Name)
                : routine.Parameters[index: i];
            if (bound == null)
            {
                return true;
            }

            TypeSymbol pt = bound.Type;
            // Pass the parameter type as the expected type so a context-dependent arg
            // (`none`, a bare literal) resolves here instead of prematurely erroring —
            // AnalyzeCallArguments re-checks with the correct per-binding type afterwards.
            TypeSymbol at = AnalyzeExpression(expression: argExpr, expectedType: pt);
            if (at == ErrorTypeSymbol.Instance)
            {
                continue;
            }

            // A token parameter takes the value itself (`one(xs: xs)` for `xs: Viewing[List[S64]]`): the call writes
            // the token, as the overload lookup already counts it. Read as a mismatch, it sent the call back to the
            // overload search, which analyzes every argument without its parameter's type, so an argument that takes
            // its type from there (`n: w.to()`) had none.
            if (!IsAssignableTo(source: at, target: pt) && !Declaration.ImplicitToken.Accepts(source: at, parameter: pt))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// When a concrete overload re-resolution fails, attempts to find a generic overload
    /// by arity and infer its type arguments, falling back to sibling overloads when the
    /// first-pick generic does not unify.
    /// </summary>
    private void TryRebindFreeOverloadAsGeneric(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        RoutineInfo? generic = _registry.LookupGenericOverload(name: callName,
            preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible);
        if (generic == null || !RoutineCanAcceptArgCount(routine: generic, argCount: call.Arguments.Count))
        {
            return;
        }

        List<TypeSymbol>? inferred = InferGenericTypeArguments(genericRoutine: generic,
            arguments: call.Arguments);
        // Use GetOrCreateRoutineResolution so the monomorphisation lands
        // in `_routineResolutions`. CreateInstance alone produced a stray
        // instance that codegen mangled to `show(Point)` but
        // ProcessResolvedMemberRoutineGenericRoutines never picked up — no body
        // emitted, link errors followed.
        if (inferred != null)
        {
            ValidateConstraintTypeArguments(routine: generic, typeArgs: inferred, receiver: null,
                location: call.Location);
        }

        routine = inferred != null
            ? _registry.GetOrCreateRoutineResolution(genericDef: generic,
                typeArguments: inferred)
            : generic;
        call.ResolvedRoutine = routine;
    }

    private void RebindFreeOverloadByArity(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        // A routine that takes this many arguments (parameter defaults fill the rest) keeps the call. A generic
        // routine found first by its name may be the wrong overload as well: a plain routine of the same name with
        // another arity (`call(target: T, name:, args:)` beside `call(info:, args:)`) is looked for the same way.
        if (routine is not { IsVariadic: false } ||
            RoutineCanAcceptArgCount(routine: routine, argCount: call.Arguments.Count))
        {
            return;
        }

        var arityArgTypes = new List<TypeSymbol>();
        foreach (Expression arg in call.Arguments)
        {
            Expression actual = arg is NamedArgumentExpression nai ? nai.Value : arg;
            TypeSymbol t = AnalyzeExpression(expression: actual);
            if (t != ErrorTypeSymbol.Instance)
            {
                arityArgTypes.Add(item: t);
            }
        }

        RoutineInfo? arityMatch = LookupVisibleFreeOverload(callName: callName,
            routine: routine,
            argTypes: arityArgTypes) ?? FreeOverloadTakingNumbers(call: call, callName: callName);
        if (arityMatch != null && arityMatch != routine)
        {
            routine = arityMatch;
            call.ResolvedRoutine = routine;
            return;
        }

        // `LookupGenericOverload` returns the first same-arity overload; it cannot
        // choose among generic overloads that differ only in PARAMETER TYPE (e.g.
        // `watch[T, P](Guarded[T, P])` vs `watch[T](Roamed[T])`).
        // If the first pick does not unify, try the sibling overloads.
        TryRebindFreeOverloadAsGenericWithSiblings(call: call,
            callName: callName,
            routine: ref routine);
    }

    /// <summary>
    /// The one visible concrete free routine named <paramref name="callName"/> that takes the call when its bare
    /// numbers are given the types of the parameters they fill (`integer_bitop(a: x, b: y, op: 0, ...)` against
    /// `op: U32`): a number carries no type of its own, so an exact lookup by the argument types misses it. A
    /// routine of the current module wins over others. Null when there is no bare number or no single such routine.
    /// </summary>
    private RoutineInfo? FreeOverloadTakingNumbers(CallExpression call, string callName)
    {
        if (!call.Arguments.Any(predicate: IsBareNumber))
        {
            return null;
        }

        List<RoutineInfo> fitting = _registry.GetRoutinesNamed(name: callName, requireLive: false)
                                             .Where(predicate: r =>
                                                  r.OwnerType == null && !r.IsGenericDefinition &&
                                                  IsFreeRoutineVisible(routine: r) &&
                                                  RoutineCanAcceptArgCount(routine: r, argCount: call.Arguments.Count) &&
                                                  TakesArgumentsWithNumbers(call: call, routine: r))
                                             .ToList();
        List<RoutineInfo> own = fitting.Where(predicate: r => r.Module == _currentModuleName).ToList();
        return own.Count == 1
            ? own[index: 0]
            : fitting.Count == 1
                ? fitting[index: 0]
                : null;
    }

    /// <summary>Whether <paramref name="routine"/> takes the call's arguments, a bare number going to any number
    /// parameter.</summary>
    private bool TakesArgumentsWithNumbers(CallExpression call, RoutineInfo routine)
    {
        List<Expression> ordered = OrderByParameters(arguments: call.Arguments, routine: routine);
        for (int i = 0; i < ordered.Count && i < routine.Parameters.Count; i++)
        {
            TypeSymbol parameterType = routine.Parameters[index: i].Type;
            if (ordered[index: i] is NamedArgumentExpression named &&
                routine.Parameters[index: i].Name != named.Name)
            {
                return false;
            }

            if (IsBareNumber(argument: ordered[index: i]))
            {
                if (!IsNumericType(type: parameterType))
                {
                    return false;
                }

                continue;
            }

            Expression actual = ordered[index: i] is NamedArgumentExpression value
                ? value.Value
                : ordered[index: i];
            TypeSymbol argumentType = actual.ResolvedType ?? AnalyzeExpression(expression: actual);
            if (parameterType is not GenericParameterTypeSymbol &&
                !IsAssignableTo(source: argumentType, target: parameterType))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Looks up a generic overload by arity for <paramref name="callName"/>, tries to infer
    /// its type arguments, and when the first pick does not unify iterates sibling overloads of
    /// the same arity until one does. Binds <paramref name="routine"/> to the resolved instance.
    /// </summary>
    private void TryRebindFreeOverloadAsGenericWithSiblings(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        RoutineInfo? generic = _registry.LookupGenericOverload(name: callName,
            preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible);
        if (generic == null || !IsFreeRoutineVisible(routine: generic))
        {
            return;
        }

        List<TypeSymbol>? inferred = InferGenericTypeArguments(genericRoutine: generic,
            arguments: call.Arguments);

        if (inferred == null)
        {
            TryInferFromGenericSiblings(call: call,
                generic: ref generic,
                inferred: ref inferred);
        }

        if (inferred != null)
        {
            ValidateConstraintTypeArguments(routine: generic, typeArgs: inferred, receiver: null,
                location: call.Location);
        }

        routine = inferred != null
            ? _registry.GetOrCreateRoutineResolution(genericDef: generic,
                typeArguments: inferred)
            : generic;
        call.ResolvedRoutine = routine;
    }

    /// <summary>
    /// Iterates same-name, same-arity generic sibling overloads and returns the first one
    /// whose type arguments can be inferred from the call's arguments. Mutates
    /// <paramref name="generic"/> and <paramref name="inferred"/> when a matching sibling
    /// is found.
    /// </summary>
    private void TryInferFromGenericSiblings(CallExpression call, ref RoutineInfo generic,
        ref List<TypeSymbol>? inferred)
    {
        foreach (RoutineInfo sibling in _registry.GenericOverloadsByArity(
                     name: generic.Name,
                     arity: call.Arguments.Count))
        {
            if (sibling == generic || !IsFreeRoutineVisible(routine: sibling))
            {
                continue;
            }

            List<TypeSymbol>? siblingInferred = InferGenericTypeArguments(genericRoutine: sibling,
                arguments: call.Arguments);
            if (siblingInferred != null)
            {
                generic = sibling;
                inferred = siblingInferred;
                break;
            }
        }
    }

    private void InferFreeRoutineArguments(CallExpression call, TypeSymbol? expectedType,
        ref RoutineInfo? routine)
    {
        // Parameters left to their defaults (`joined(1, 2, 3)` against `joined(nums...: Int,
        // separator: Text = ", ")`) take no part in inference, so a call may give fewer arguments.
        if (routine is not { IsGenericDefinition: true } ||
            call.TypeArguments is { Count: > 0 } ||
            routine.GenericParameters is not { Count: > 0 } ||
            !RoutineCanAcceptArgCount(routine: routine, argCount: call.Arguments.Count))
        {
            return;
        }

        // A derived expectation binds only a type parameter nothing but the result names.
        if (ResultOnlyTypeParameter(routine: routine, ownerParameters: []) != null)
        {
            expectedType = ResultOnlyExpectation(call: call, expectedType: expectedType);
        }

        List<TypeSymbol>? inferred = InferGenericTypeArguments(genericRoutine: routine,
            arguments: call.Arguments,
            expectedType: expectedType);

        // The initial pick is first-wins by name+arity, which is not enough to choose among
        // several generic overloads that differ only in PARAMETER TYPE (e.g.
        // `watch[T, P](Guarded[T, P])` vs `watch[T](Roamed[T])`). If it
        // does not unify with the arguments, try the sibling overloads and take the one that does.
        if (inferred == null)
        {
            TryInferFromGenericSiblingsWithExpected(call: call,
                expectedType: expectedType,
                generic: ref routine,
                inferred: ref inferred);
        }

        // Inference can also succeed against an overload the arguments do not fit: `T` comes from the first
        // argument alone, so `merge(into: Modifying[T], from: Modifying[T])` infers `T` for a call whose second
        // argument is a `Viewing`. A sibling that both infers and takes every argument wins then.
        if (inferred != null && !TakesInferredArguments(call: call, generic: routine, inferred: inferred))
        {
            PreferGenericSiblingTakingArguments(call: call,
                expectedType: expectedType,
                generic: ref routine,
                inferred: ref inferred);
        }

        if (inferred != null)
        {
            // Same clean-diagnostic constraint check as the explicit-type-arg branch, for an
            // INFERRED generic call (arg-typed, no `[...]`).
            ValidateRoutineGenericConstraints(routine: routine,
                typeArgs: inferred,
                location: call.Location);
            routine = _registry.GetOrCreateRoutineResolution(
                genericDef: routine,
                typeArguments: inferred);
        }
    }

    private void SelectGenericFreeOverloadByArity(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is { IsGenericDefinition: true, IsVariadic: false } &&
            (call.TypeArguments == null || call.TypeArguments.Count == 0) &&
            routine.Parameters.Count != call.Arguments.Count)
        {
            RoutineInfo? arityGeneric =
                _registry.LookupGenericOverload(name: callName,
                    preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible) ??
                _registry.LookupGenericOverload(name: routine.BaseName,
                    preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible);
            if (arityGeneric is { IsVariadic: false } &&
                arityGeneric.Parameters.Count == call.Arguments.Count)
            {
                routine = arityGeneric;
            }
        }
    }

    private void BindExplicitFreeTypeArguments(CallExpression call, ref RoutineInfo? routine)
    {
        if (routine is { IsGenericDefinition: true } &&
            call.TypeArguments is { Count: > 0 } routineExplicitTypeArgs &&
            routine.GenericParameters?.Count == routineExplicitTypeArgs.Count)
        {
            var resolvedTypeArguments =
                new List<TypeSymbol>(capacity: routineExplicitTypeArgs.Count);
            foreach (TypeExpression ta in routineExplicitTypeArgs)
            {
                resolvedTypeArguments.Add(item: ResolveType(typeExpr: ta));
            }

            // Enforce the routine's `needs <param> obeys P` constraints against the explicit type
            // args as a CLEAN semantic error (RV-S150) — before monomorphization prunes the body
            // and codegen would instead trip an "over-prune / undefined symbol" crash.
            ValidateRoutineGenericConstraints(routine: routine,
                typeArgs: resolvedTypeArguments,
                location: call.Location);
            routine = _registry.GetOrCreateRoutineResolution(
                genericDef: routine,
                typeArguments: resolvedTypeArguments);
        }
    }

    private void LookupImplicitFailableRoutine(bool isFailableCall, string callName,
        ref RoutineInfo? routine)
    {
        if (routine == null && !isFailableCall)
        {
            routine = _registry.LookupRoutine(fullName: callName, isFailable: true);
            if (routine == null && _currentModuleName != null && !callName.Contains(value: '.'))
            {
                routine = _registry.LookupRoutine(fullName: $"{_currentModuleName}.{callName}",
                    isFailable: true);
            }
        }
    }

    private void ResolveExplicitConstructorTypeArguments(CallExpression call,
        ref TypeSymbol? callableType)
    {
        if (callableType != null && call.TypeArguments is { Count: > 0 } typeArguments)
        {
            var resolvedTypeArguments = new List<TypeSymbol>(capacity: typeArguments.Count);
            foreach (TypeExpression typeArg in typeArguments)
            {
                resolvedTypeArguments.Add(item: ResolveType(typeExpr: typeArg));
            }

            resolvedTypeArguments = _typeResolver.StoredTypeArguments(genericDef: callableType,
                typeArguments: resolvedTypeArguments);
            if (callableType.IsGenericDefinition)
            {
                ValidateGenericConstraints(genericDef: callableType,
                    typeArgs: resolvedTypeArguments,
                    location: call.Location);
                callableType = _registry.GetOrCreateResolution(genericDef: callableType,
                    typeArguments: resolvedTypeArguments.ToList());
            }
        }
    }

    /// <summary>Whether the value a token holds has a routine of this name that changes it.</summary>
    private bool HeldValueHasChangingRoutine(TypeSymbol held, string name)
    {
        TypeSymbol definition = held is RecordTypeSymbol { GenericDefinition: { } record } ? record
            : held is EntityTypeSymbol { GenericDefinition: { } entity } ? entity
            : held;
        return _registry.GetMemberRoutinesForType(type: definition).Any(predicate: r =>
            r.Name == name && !r.IsReadOnly && !r.IsCommon);
    }

    private ErrorTypeSymbol? AnalyzeUnresolvedMemberFieldCall(CallExpression call,
        MemberExpression member, TypeSymbol objectType, string callLookupName)
    {
        if (objectType is EntityTypeSymbol or RecordTypeSymbol)
        {
            // Through an access token (`for h in holders` hands out `Modifying[Holder]`) the member variables are
            // the held value's, as a member variable read through the token sees them.
            TypeSymbol fieldOwner = IsAccessToken(type: objectType) && WrapperShape.InnerOf(type: objectType) is { } held
                ? held
                : objectType;
            List<MemberVariableInfo> receiverFields = fieldOwner switch
            {
                EntityTypeSymbol e => e.MemberVariables,
                RecordTypeSymbol r => r.MemberVariables,
                _ => []
            };
            MemberVariableInfo? namedField =
                receiverFields.FirstOrDefault(predicate: mv => mv.Name == callLookupName);

            // A Routine-typed field is the only legitimate "member routine == null" member call:
            // it is invoked indirectly through the stored closure pointer.
            if (namedField is not { Type: RoutineTypeSymbol })
            {
                // #151: a common (static) routine invoked on an instance reaches here because instance
                // overload resolution excludes common routines. Report the precise static/instance
                // mismatch instead of a misleading "no routine defined". Enumerate own routines by owner
                // (not a name-only LookupMemberRoutine — that returns null when >1 overload shares the
                // name, e.g. the synthesized constructor `create(value:)` alongside a user `create()`).
                RoutineInfo? commonMatch = _registry.GetMemberRoutinesForType(type: objectType)
                    .FirstOrDefault(predicate: r => r.Name == callLookupName && r.IsCommon);
                if (commonMatch != null)
                {
                    ReportError(code: SemanticDiagnosticCode.CommonRoutineMismatch,
                        message:
                        $"Common routine '{commonMatch.Name}' must be called on the type '{objectType.Name}', not on an instance.",
                        location: call.Location);
                    return ErrorTypeSymbol.Instance;
                }

                // The walk a `for x in steal xs` loop or a `(steal xs).emitter()` asks for: only a collection that
                // can be taken apart has one.
                if (call.IsSynthesizedLowering && member.MemberName == Declaration.RuntimeContract.TakeEach)
                {
                    ReportError(code: SemanticDiagnosticCode.MemberRoutineNotFound,
                        message: $"Walking with 'steal' takes the elements out of a 'List' or a 'Slots', and '{objectType.Name}' " +
                                 "can't be taken apart that way. Walk it without 'steal', or move its elements " +
                                 "into a 'List' first.",
                        location: call.Location);
                    return ErrorTypeSymbol.Instance;
                }

                // A Viewing token only reads: a routine of the held value that changes it is missing on the token.
                if (objectType is RecordTypeSymbol { } viewToken &&
                    (viewToken.GenericDefinition ?? viewToken).BareName == Declaration.RuntimeContract.Viewing &&
                    WrapperShape.InnerOf(type: objectType) is { } viewed &&
                    HeldValueHasChangingRoutine(held: viewed, name: callLookupName))
                {
                    string tokenName = member.Object is IdentifierExpression tokenId ? $"'{tokenId.Name}'" : "This reference";
                    ReportError(code: SemanticDiagnosticCode.MemberRoutineNotFound,
                        message:
                        $"{tokenName} is a read reference (`%{WrittenTypeName(type: viewed)}`), and '{member.MemberName}' " +
                        $"changes the '{WrittenTypeName(type: viewed)}'. Take a write reference (`@{WrittenTypeName(type: viewed)}`) " +
                        "where it has to change, or open a Guarded with `modifying` instead of `viewing`.",
                        location: call.Location);
                    return ErrorTypeSymbol.Instance;
                }

                // An `E?` is read through only after it is checked.
                if (SharedEntities.IsOptionalEntityRef(type: objectType))
                {
                    ReportNullableEntityDeref(member: member);
                    return ErrorTypeSymbol.Instance;
                }

                // A routine of the protocol that takes or gives the protocol's own type can't be called on a stored
                // value, whose type is one of several.
                if (Declaration.TypeRegistry.DispatchedProtocol(type: ValueTokenTarget(type: objectType) ?? objectType) is
                        { } storedProtocol &&
                    _registry.ProtocolAndParents(protocol: _registry.CanonicalProtocol(protocol: storedProtocol))
                             .SelectMany(selector: p => p.MemberRoutines)
                             .Any(predicate: m => m.Name == member.MemberName))
                {
                    ReportError(code: SemanticDiagnosticCode.ProtocolRoutineNotDispatchable,
                        message: $"'{member.MemberName}' of '{storedProtocol.Name}' takes or gives a value of the type " +
                                 $"that obeys '{storedProtocol.Name}' ('Me'), and a stored value of '{storedProtocol.Name}' " +
                                 "may be any of those types, so there is no one 'Me' to call it with. Take the value apart " +
                                 $"with `when` (`is T as t`) and call it on 't', or give '{storedProtocol.Name}' a routine " +
                                 "that doesn't name 'Me'.",
                        location: call.Location);
                    return ErrorTypeSymbol.Instance;
                }

                string hint = BuildUnresolvedMemberCallHint(callLookupName: callLookupName,
                    namedField: namedField);
                if (hint.Length == 0)
                {
                    hint = Suggestions.ForMember(type: objectType, name: member.MemberName);
                }

                ReportError(code: SemanticDiagnosticCode.MemberRoutineNotFound,
                    message:
                    $"No routine '{member.MemberName}()' is defined on '{WrittenTypeName(type: objectType)}'.{hint}",
                    location: call.Location);
                return ErrorTypeSymbol.Instance;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the trailing hint for a "no routine defined" diagnostic: points at a same-named field
    /// (access without parentheses).
    /// </summary>
    private static string BuildUnresolvedMemberCallHint(string callLookupName,
        MemberVariableInfo? namedField)
    {
        if (namedField != null)
        {
            return $" '{callLookupName}' is a field — access it as '.{callLookupName}' " +
                   "(no parentheses), or define a routine of that name.";
        }

        return "";
    }

    /// <summary>
    /// The <c>Emittable</c> routines that keep what the walk hands out: the collecting conversions (<c>to[List]</c>,
    /// <c>to[Set]</c>, <c>to[Items]</c>, ...) and the terminals that give one item back.
    /// </summary>
    private static readonly HashSet<string> KeepingTerminals =
    [
        ToConversionName, "first", "last", "first_or_default", "last_or_default", "min", "max", "min_by", "max_by"
    ];

    /// <summary>
    /// RV-S413 at a terminal that would keep entities a walk only lends (<c>xs.where(...).to[List]()</c> over a
    /// <c>List[Crate]</c>): the walk reaches each entity where the container keeps it, so a new collection of them, or
    /// one of them given back, would keep the same entity in a second place, and both places would end it.
    /// </summary>
    private void CheckKeepsLentEntities(Expression receiver, TypeSymbol? objectType, RoutineInfo? memberRoutine,
        SourceLocation location)
    {
        if (memberRoutine == null || objectType == null)
        {
            return;
        }

        RoutineInfo declared = memberRoutine.RecoveryOf ?? memberRoutine;
        declared = declared.GenericDefinition ?? declared;
        if (_registry.EntitiesAreShared || IsStdlibFile(filePath: _currentFilePath) ||
            !KeepingTerminals.Contains(item: declared.Name) ||
            declared.OwnerType is not { } owner || owner.BareName != "Emittable" ||
            !Declaration.EmitterWalk.LendsEntities(emittable: objectType, registry: _registry,
                lentEntity: out TypeSymbol? entity))
        {
            return;
        }

        // The container the chain walks: the receiver under every adapter call (`xs` in `xs.where(...).take(2)`).
        Expression root = receiver;
        while (root switch
               {
                   CallExpression { Callee: MemberExpression { Object: var called } } => called,
                   GenericMemberRoutineCallExpression { Object: var specialized } => specialized,
                   _ => null
               } is { } inner)
        {
            root = inner;
        }

        string container = root is IdentifierExpression { Name: var source } ? source : "xs";
        string terminal = declared.Name == ToConversionName
            ? $"'.to[{(memberRoutine.ReturnType is { } made ? ShortTypeName(type: made) : "...")}]()' would put them in a " +
              "new collection"
            : $"'.{declared.Name}()' would give one of them back";
        ReportError(code: SemanticDiagnosticCode.BareEntityAssignment,
            message: $"This walk reaches each '{ShortTypeName(type: entity!)}' where '{container}' keeps it, and {terminal}. " +
                     $"An entity has one original, which this would hold there too. To get copies, make them in the walk with " +
                     $"'.select(e => e.duplicate())'. To hand the originals over, take the container: " +
                     $"'(steal {container}).where(...)'. To use them where they are, walk them with 'for' and pass " +
                     "each one where a reference goes.",
            location: location);
    }

    private TypeSymbol? AnalyzeResolvedMemberCall(CallExpression call, MemberExpression member,
        TypeSymbol objectType, TypeSymbol dispatchType, RoutineInfo? memberRoutine,
        TypeSymbol? expectedType = null)
    {
        if (memberRoutine == null)
        {
            return null;
        }

        call.LoweringKind = ClassifyMemberRoutineCall(memberRoutine: memberRoutine);
        ReportPropertyCalled(call: call, member: member, routine: memberRoutine);

        // Import-gating: BuilderQuery routines require 'import BuilderQuery'
        if (memberRoutine.IsSynthesized &&
            BuilderInfoProvider.IsBuilderQueryRoutine(name: memberRoutine.Name) &&
            !_importedModules.Contains(item: "BuilderQuery"))
        {
            // A language with a standard library of its own has no BuilderQuery module to import (its import is
            // the S116 error), so the message doesn't send the reader there.
            Builder.Frontends.LanguageRules fileRules = Builder.Frontends.Languages.For(
                language: Builder.Frontends.Languages.OfFile(fileName: _currentFilePath));
            ReportError(code: SemanticDiagnosticCode.BuilderQueryImportRequired,
                message: fileRules.HasOwnStandardLibrary
                    ? $"'{memberRoutine.Name}()' isn't a routine of a {fileRules.Name} value: the {fileRules.Name} " +
                      "standard library has no module that gives it."
                    : $"'{memberRoutine.Name}()' requires 'import BuilderQuery'.",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        TrackFailableMemberRoutineCall(memberRoutine: memberRoutine, location: call.Location);

        // #151: Static/instance mismatch — common routine called on instance.
        // Generic type parameters (e.g., `T` inside `Dict[K, V]` body) are not
        // registered as types but ARE valid receivers for common routines.
        // An instance is a variable: a name with no variable behind it names a type, even one this file cannot
        // spell (`T` monomorphized to a user's `Point` inside a stdlib body).
        if (memberRoutine.IsCommon && member.Object is IdentifierExpression instanceId &&
            _registry.LookupVariable(name: instanceId.Name) != null &&
            LookupTypeWithImports(name: instanceId.Name) == null &&
            !IsGenericParameter(name: instanceId.Name) &&
            _compilerGeneratedTypeParamBindings?.ContainsKey(key: instanceId.Name) != true)
        {
            ReportError(code: SemanticDiagnosticCode.CommonRoutineMismatch,
                message:
                $"Common routine '{memberRoutine.Name}' must be called on the type '{objectType.Name}', not on an instance.",
                location: call.Location);
        }

        // The `iter()` / `emit()` a `for` loop is lowered to are the loop the program wrote, so a dangerous one
        // needs the loop inside `danger` like any other call.
        ValidateRoutineAccess(routine: memberRoutine,
            accessLocation: call.Location,
            isCompilerSynthesized: call.IsSynthesizedLowering &&
                                   memberRoutine.Name is not ("emitter" or "emit"));

        ValidateMemberCallMutability(call: call,
            member: member,
            objectType: objectType,
            dispatchType: dispatchType,
            memberRoutine: memberRoutine);

        CheckKeepsLentEntities(receiver: member.Object, objectType: objectType, memberRoutine: memberRoutine,
            location: call.Location);

        // Variadic member routine (e.g. a collection `create(elements...: T)`): pack the K
        // trailing args into an Array[T, K] literal so arg count matches the desugared single
        // Array parameter and the arity binds during inference below.
        bool didPackVariadic = TryPackVariadicCallArgs(arguments: call.Arguments,
            routine: memberRoutine,
            location: call.Location);

        // For a VARIADIC generic member routine (e.g. `List[T].from_literal(elements...: T)`),
        // the arity generic `__VarargN` must be inferred from the packed `Array[T, K]` literal
        // BEFORE AnalyzeCallArguments below re-analyzes that literal against the still-generic
        // parameter type `Array[T, __VarargN]` — which would re-resolve the array's arity type-arg
        // back to the unbound `__VarargN` and lose K. Infer + monomorphize here so the subsequent
        // analysis runs against the concrete per-arity body. (Mirrors the free-routine path: pack →
        // infer → analyze.)
        //
        // The guard also fires when the args are ALREADY packed (`!didPackVariadic` but the routine
        // is variadic): a variadic-generic call nested as another call's ARGUMENT is analyzed more
        // than once (overload probe + arg type-check), and every pass after the first sees the
        // packed `Array[T, K]` literal. Those later passes still land here with `memberRoutine` reset
        // to the generic definition, so they must re-infer from the (still concretely-typed) packed
        // literal — otherwise the routine reaches codegen unmonomorphized. `arg.ResolvedType` is
        // consumed before the corrupting re-analysis below, so K survives.
        if ((didPackVariadic || memberRoutine.IsVariadic) && memberRoutine.IsGenericDefinition)
        {
            List<TypeSymbol>? variadicArgs = InferMemberRoutineGenericTypeArguments(
                genericMemberRoutine: memberRoutine,
                arguments: call.Arguments,
                receiverType: dispatchType);
            if (variadicArgs != null)
            {
                memberRoutine = _registry.GetOrCreateRoutineResolution(
                    genericDef: memberRoutine,
                    typeArguments: variadicArgs);
            }
        }

        AnalyzeCallArguments(routine: memberRoutine,
            arguments: call.Arguments,
            location: call.Location,
            callObjectType: dispatchType);

        if (memberRoutine.IsGenericDefinition)
        {
            HashSet<string> ownerTypeParameters = GetOwnerGenericParameterNames(ownerType: dispatchType)
                                                  .Union(second: GetOwnerGenericParameterNames(ownerType: memberRoutine.OwnerType))
                                                  .ToHashSet();
            List<TypeSymbol>? inferredMemberRoutineTypeArgs =
                InferMemberRoutineGenericTypeArguments(genericMemberRoutine: memberRoutine,
                    arguments: call.Arguments,
                    receiverType: dispatchType,
                    expectedType: ResultOnlyTypeParameter(routine: memberRoutine, ownerParameters: ownerTypeParameters) != null
                        ? ResultOnlyExpectation(call: call, expectedType: expectedType)
                        : expectedType);
            if (inferredMemberRoutineTypeArgs == null &&
                ResultOnlyTypeParameter(routine: memberRoutine,
                    ownerParameters: GetOwnerGenericParameterNames(ownerType: dispatchType)
                       .Union(second: GetOwnerGenericParameterNames(ownerType: memberRoutine.OwnerType))
                       .ToHashSet()) is { } resultOnly)
            {
                ReportError(code: SemanticDiagnosticCode.ResultTypeArgumentUnknown,
                    message: ResultTypeArgumentUnknownMessage(call: call, name: member.MemberName,
                        typeParameter: resultOnly),
                    location: call.Location);
                return ErrorTypeSymbol.Instance;
            }

            if (inferredMemberRoutineTypeArgs != null)
            {
                ValidateConstraintTypeArguments(routine: memberRoutine,
                    typeArgs: inferredMemberRoutineTypeArgs,
                    receiver: dispatchType,
                    location: call.Location);
                memberRoutine = _registry.GetOrCreateRoutineResolution(
                    genericDef: memberRoutine,
                    typeArguments: inferredMemberRoutineTypeArgs);
                // AnalyzeCallArguments above ran against the still-generic signature, so a
                // lambda argument whose parameter binds a memberRoutine-level generic kept it
                // unresolved (e.g. `acc` in `accumulate[U](combiner: Callable[(U,T),U])`
                // stayed `U`). Now that the memberRoutine generics are bound, re-analyze the
                // lambda arguments against the resolved parameter types so their
                // parameters become concrete — otherwise the lifted lambda mangles with an
                // unbound generic (`[lambda]...(U,S64)`) and codegen cannot emit it.
                ReanalyzeLambdaArguments(resolvedMemberRoutine: memberRoutine,
                    arguments: call.Arguments,
                    callObjectType: dispatchType);
            }
        }

        // P1: Store fully resolved RoutineInfo (with owner-level generic substitution)
        call.ResolvedRoutine = memberRoutine;

        ValidateMemberCallSemantics(call: call,
            member: member,
            objectType: objectType,
            memberRoutine: memberRoutine);

        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);

        TypeSymbol callReturnType = SubstituteMemberReturnType(memberRoutine: memberRoutine,
            dispatchType: dispatchType);
        call.IsInFlight = memberRoutine.IsInFlightReturn;
        return callReturnType;
    }

    /// <summary>
    /// The first of <paramref name="routine"/>'s own type parameters that only its result mentions (no parameter, no
    /// receiver pattern), so only the expected type can bind it (<c>N.to[T]() -> T</c>). A parameter of the owner
    /// (<c>T</c> of <c>List[T]</c>) is not the routine's own: the receiver binds it. Null when there is none.
    /// </summary>
    private static string? ResultOnlyTypeParameter(RoutineInfo routine, HashSet<string> ownerParameters)
    {
        if (routine.GenericParameters is not { Count: > 0 } parameters || routine.ReturnType is not { } result)
        {
            return null;
        }

        return parameters.FirstOrDefault(predicate: name =>
            !ownerParameters.Contains(item: name) &&
            MentionsTypeParameter(type: result, name: name) &&
            !routine.Parameters.Any(predicate: p => MentionsTypeParameter(type: p.Type, name: name)) &&
            !(routine.MeType is { } me && MentionsTypeParameter(type: me, name: name)));
    }

    private static bool MentionsTypeParameter(TypeSymbol type, string name)
    {
        return type is GenericParameterTypeSymbol parameter && parameter.Name == name ||
               (type.TypeArguments?.Any(predicate: a => MentionsTypeParameter(type: a, name: name)) ?? false);
    }

    /// <summary>
    /// Records a failable member-routine call on the enclosing routine and emits
    /// <see cref="SemanticWarningCode.UnhandledCrashableCall"/> when the enclosing routine is
    /// non-failable and not synthesized. Mirrors <c>TrackFailableConstructorCall</c> for the
    /// member-call path.
    /// </summary>
    private void TrackFailableMemberRoutineCall(RoutineInfo memberRoutine, SourceLocation location)
    {
        if (!memberRoutine.IsFailable || _currentRoutine == null)
        {
            return;
        }

        _currentRoutine.HasFailableCalls = true;
        _currentRoutine.FailableCallees.Add(item: memberRoutine);
        if (!_currentRoutine.IsFailable && _currentRoutine.Name != StartRoutineName &&
            !_currentRoutine.IsSynthesized)
        {
            ReportWarning(code: SemanticWarningCode.UnhandledCrashableCall,
                message: $"Failable routine '{memberRoutine.Name}!' called without error handling. " +
                         UseWhenHint,
                location: location);
        }
    }

    /// <summary>
    /// Validates mutability constraints for a member-routine call: read-only wrapper protocol,
    /// <c>@readonly</c> context enforcement (<c>me.mutate()</c> in a <c>@readonly</c> routine),
    /// and preset-variable mutation prohibition.
    /// </summary>
    private void ValidateMemberCallMutability(CallExpression call, MemberExpression member,
        TypeSymbol objectType, TypeSymbol dispatchType, RoutineInfo memberRoutine)
    {
        // A read token (`Viewing[T]`) reaches only the inner value's `@readonly` routines: a call
        // that changes the value goes through a write token. The token's own routines and builder-written calls
        // are left out.
        if (!_isInCompilerGeneratedBody && !call.IsSynthesizedLowering && Wrappers.IsLockedGuarded(type: dispatchType) &&
            memberRoutine.WrapperForwarderInnerMemberRoutine != null)
        {
            ReportGuardedReachedWithoutLock(wrapperType: dispatchType, memberName: memberRoutine.Name,
                receiver: member.Object, location: call.Location, isCall: true);
        }

        // The wrapper's own routines (a Guarded's `destruct`, `share`) act on the handle, not on the value inside,
        // so a same-named routine of the inner type is no reason to stop them.
        bool isWrapperOwnRoutine = memberRoutine.WrapperForwarderInnerMemberRoutine == null &&
                                   memberRoutine.OwnerType is { } owner && owner.BareName == dispatchType.BareName;
        if (_registry.CompilationRules.ChecksReadonly && !_isInCompilerGeneratedBody && !call.IsSynthesizedLowering &&
            !isWrapperOwnRoutine &&
            Wrappers.IsReadOnlyWrapper(type: dispatchType) && !memberRoutine.IsReadOnly &&
            Wrappers.GetWrapperInnerType(wrapperType: dispatchType) is { } inner &&
            _registry.LookupMemberRoutine(type: inner, memberRoutineName: memberRoutine.Name,
                isFailable: memberRoutine.IsFailable) is { IsReadOnly: false })
        {
            ValidateReadOnlyWrapperMemberRoutineAccess(wrapperType: dispatchType, memberRoutine: memberRoutine,
                location: call.Location, receiver: member.Object);
        }

        // @readonly enforcement: cannot call mutating memberRoutines on 'me'. Revare-only —
        // Mielia hides @readonly/@reshaping, so a Mielia build never enforces it (even on the
        // borrowed RV stdlib, whose readonly discipline is Revare's own concern). A builder-written body is
        // left out: its `@readonly` is the builder's own claim, and it calls routines (a user's `crash_message`,
        // `eq`, `destruct`) nobody is required to mark.
        if (_registry.CompilationRules.ChecksReadonly && !_isInCompilerGeneratedBody &&
            _currentRoutine is { IsReadOnly: true } &&
            member.Object is IdentifierExpression { Name: "me" } && !memberRoutine.IsReadOnly)
        {
            ReportError(code: SemanticDiagnosticCode.MutationInReadonlyMemberRoutine,
                message: _currentRoutine.IsProperty
                    ? $"A @property only reads 'me', and '{memberRoutine.Name}' may change it. Mark " +
                      $"'{memberRoutine.Name}' @readonly if it only reads, or make this a plain routine."
                    : $"Cannot call non-readonly member routine '{memberRoutine.Name}' on 'me' in a @readonly member routine. " +
                      $"Mark '{memberRoutine.Name}' @readonly if it only reads, or take '@readonly' off this routine.",
                location: call.Location);
        }

        // Preset enforcement: cannot call mutating memberRoutines on preset variables. Uses
        // IsReadOnly (annotation OR category) not a bare category check — a member routine
        // whose registration left MutationCategory at the default would otherwise look
        // mutating and spuriously reject a plainly-@readonly call (e.g. list.count()).
        if (member.Object is IdentifierExpression letTarget && !memberRoutine.IsReadOnly)
        {
            VariableInfo? targetVar = _registry.LookupVariable(name: letTarget.Name);
            // A record is a VALUE type: a method receives a COPY of the receiver, so calling it can
            // never mutate the caller's binding in place. In-place mutation (and therefore this
            // immutable-binding guard) is an ENTITY concern — records are exempt. This also removes a
            // false positive: numeric value methods (e.g. B64.truediv_unchecked) are categorized
            // "modifying" only because mutation inference floors at Writable and never demotes to
            // Readonly, so without this skip they wrongly reject `SOME_PRESET.method(x)`.
            if (targetVar is { IsModifiable: false } && targetVar.Type is not RecordTypeSymbol)
            {
                ReportError(code: SemanticDiagnosticCode.ModifyingCallOnImmutable,
                    message:
                    ImmutableBindingMessage(name: letTarget.Name, what: $"it can't be changed by '{memberRoutine.Name}'"),
                    location: call.Location);
            }
        }
    }

    /// <summary>
    /// Validates call-site semantic rules that apply AFTER argument analysis: real↔complex
    /// promotion, partial-entity access (.view()/.modify() on a member field), nested grasping,
    /// re-grasping, token downgrade, Guarded/Watched hijack in danger, receiver-inherited
    /// type-equality constraints, multi-threaded access-token using-requirement, reshaping
    /// during iteration, initonly-record grasp warning, and Channel send deadref marking.
    /// </summary>
    private void ValidateMemberCallSemantics(CallExpression call, MemberExpression member,
        TypeSymbol objectType, RoutineInfo memberRoutine)
    {
        ValidateMemberCallOperatorSemantics(call: call,
            member: member,
            objectType: objectType,
            memberRoutine: memberRoutine);

        ValidateMemberCallTokenSemantics(call: call,
            member: member,
            objectType: objectType,
            memberRoutine: memberRoutine);

        // #22: Reject reshaping operations on the collection being iterated (RV-S625). Keyed on
        // the @reshaping marker (via IsReshaping) — the definitional signal, and robust to
        // member-routine registration paths that leave MutationCategory at its default. Mielia reports the
        // direct call here too and leaves the hidden ones (inside a called routine) to its run-time check.
        if (member.Object is IdentifierExpression iterTarget &&
            _activeIterationSources.Contains(item: iterTarget.Name) &&
            (memberRoutine.IsReshaping ||
             _registry.CompilationRules.ChecksShapeAtRunTime && objectType is EntityTypeSymbol or RecordTypeSymbol
             {
                 GenericDefinition.Name: Declaration.RuntimeContract.Roamed
             } && (memberRoutine.GenericDefinition ?? memberRoutine).WritesOwnMemberVariables))
        {
            ReportError(code: SemanticDiagnosticCode.ReshapingDuringIteration,
                message:
                $"'{memberRoutine.Name}' adds to or removes from '{iterTarget.Name}' while a 'for' loop goes through " +
                "it, so the loop could no longer trust that its next element is really the next one. Collect the " +
                "changes and make them after the loop.",
                location: call.Location);
        }

        // #47: .grasp() on @initonly record warns — record is frozen after construction
        // Check if the variable holding the record is @initonly bound. A handle's `modify()` (a Guarded's) changes the
        // entity behind it, not the record, so it is left out.
        if (member.MemberName == ModifyMemberRoutineName && objectType is RecordTypeSymbol &&
            !Wrappers.IsWrapperType(type: objectType) && member.Object is IdentifierExpression graspTarget)
        {
            VariableInfo? targetVar = _registry.LookupVariable(name: graspTarget.Name);
            if (targetVar is { IsModifiable: false })
            {
                ReportWarning(code: SemanticWarningCode.HijackOnInitOnly,
                    message:
                    $"Calling '.grasp()' on @initonly-bound record '{graspTarget.Name}'. " +
                    "The record is frozen after construction — grasping has no practical effect.",
                    location: call.Location);
            }
        }
    }

    /// <summary>
    /// Validates operator-specific semantic constraints: real↔complex promotion prohibition
    /// (operators other than add/sub do not allow it).
    /// </summary>
    private void ValidateMemberCallOperatorSemantics(CallExpression call, MemberExpression member,
        TypeSymbol objectType, RoutineInfo memberRoutine)
    {
        // #68: Real-to-Complex promotion. A complex value takes a real operand in `+ - * /` (its own
        // overloads), but a real receiver never takes a complex argument: `2.0 * z` has no B64 routine
        // for it, so write `z * 2.0` or convert explicitly.
        if (!IsOperatorWired(name: member.MemberName) ||
            call.Arguments.Count == 0 || memberRoutine.Parameters.Count == 0)
        {
            return;
        }

        TypeSymbol argType = memberRoutine.Parameters[index: 0].Type;
        if (IsFloatType(type: objectType) && IsComplexType(type: argType))
        {
            ReportError(code: SemanticDiagnosticCode.RealComplexPromotionInvalid,
                message:
                $"Operator '{member.MemberName}' has no real receiver taking a complex operand. " +
                "Put the complex value first (`z * 2.0`), or convert the real explicitly.",
                location: call.Location);
        }
    }

    /// <summary>
    /// Validates access-token and modify-member semantic constraints: partial entity access,
    /// nested grasping, re-grasping, view downgrade, hijack danger requirement, receiver-
    /// inherited type-equality constraints, and multi-threaded access-token using requirement.
    /// </summary>
    private void ValidateMemberCallTokenSemantics(CallExpression call, MemberExpression member,
        TypeSymbol objectType, RoutineInfo memberRoutine)
    {
        ValidateAccessTokenViewModifyRules(call: call, member: member, objectType: objectType);

        // #97: A Hijacked[T] memberRoutine requires a danger block ONLY when the memberRoutine itself is
        // `dangerous` (peek/poke/as_entity/invalidate/… — real deref/free/UB ops). That is
        // already enforced uniformly by the `routine.IsDangerous` gate in
        // ValidateRoutineAccess, so there is NO blanket "any Hijacked member routine needs danger"
        // rule: the pointer-value ops (address/type_name/is_none/compare/hash/represent) read
        // an integer without dereferencing and are safe outside danger (danger-audit).

        // #98: .hijack() on Guarded/Witnessed requires danger block
        if (member.MemberName == Declaration.RuntimeContract.RawPointer.Hijack &&
            !InDangerBlock &&
            (Wrappers.IsSharedType(type: objectType) || Wrappers.IsWatchedType(type: objectType)))
        {
            ReportError(code: SemanticDiagnosticCode.SnatchRequiresDanger,
                message:
                $"Calling '.hijack()' on '{objectType.Name}' requires a 'danger' block. " +
                "Hijacked values bypasses reference counting safety.",
                location: call.Location);
        }

        // `view` and `modify` on a Guarded are ordinary member routines: their policy legality (`modify` not on
        // ReadOnly, `view` not on Exclusive) is enforced by the type-equality constraint (RV-S160), and where the
        // access may be held (a call argument, held for that call) by GuardAccessArgumentChecker (RV-S652).

        // Enforce a memberRoutine's `needs P in [...]` (TypeEquality) constraint when the
        // constrained parameter is INHERITED FROM THE RECEIVER (e.g.
        // `Guarded[T, P].modify() needs P in [Exclusive, MultiRead]`, with P bound by the
        // receiver `Guarded[Counter, ReadOnly]`). The general constraint validator only
        // fires for explicitly-instantiated generics, so a receiver-bound param — which
        // carries no explicit type args at the call site — is validated here instead.
        ValidateReceiverInheritedTypeEqualityConstraints(memberRoutine: memberRoutine,
            receiverType: objectType,
            member: member,
            location: call.Location);

    }

    /// <summary>
    /// Validates the view/modify access-token usage rules: partial entity-field access prohibition
    /// (entity.field.view()/grasp()), nested grasping prohibition, re-grasping prohibition, and
    /// view-downgrade prohibition on Modifying tokens.
    /// </summary>
    private void ValidateAccessTokenViewModifyRules(CallExpression call, MemberExpression member,
        TypeSymbol objectType)
    {
        // #137: Nested grasping detection
        if (member.MemberName == ModifyMemberRoutineName &&
            IsNestedModifying(source: member.Object))
        {
            ReportError(code: SemanticDiagnosticCode.NestedHijackingNotAllowed,
                message: "Cannot grasp a member of an already-grasped object. " +
                         "Hijack the parent entity directly instead.",
                location: call.Location);
        }

        // #92: Re-grasping prohibition — cannot grasp an already-grasped token
        if (member.MemberName == ModifyMemberRoutineName && Wrappers.IsModifyingType(type: objectType))
        {
            ReportError(code: SemanticDiagnosticCode.ReHijackingProhibited,
                message: $"Cannot re-modify an already-modified reference '{objectType.Name}'. " +
                         "The entity is already exclusively accessed.",
                location: call.Location);
        }

        // #170: Downgrade prohibition — cannot call .view() on Modifying
        // A Modifying token handed to a Viewing parameter narrows implicitly: the builder writes that.
        if (member.MemberName == "view" && !call.IsSynthesizedLowering &&
            Wrappers.IsModifyingType(type: objectType))
        {
            ReportError(code: SemanticDiagnosticCode.TokenDowngradeProhibited,
                message: $"You narrow '{objectType.Name}' with '.view()'. A write reference goes where a read " +
                         "reference is expected as it is: use it directly.",
                location: call.Location);
        }
    }

    /// <summary>
    /// Computes the concrete return type of a resolved member-routine call by applying all
    /// applicable substitutions: generic-parameter receiver, protocol owner type args,
    /// ProtocolSelf "Me" placeholder, and obeys-constraint protocol params for generic-param
    /// dispatch types. Falls back to <c>None</c> when the routine declares no return type.
    /// </summary>
    private TypeSymbol SubstituteMemberReturnType(RoutineInfo memberRoutine, TypeSymbol dispatchType)
    {
        TypeSymbol? callReturnType = memberRoutine.ReturnType;
        if (callReturnType == null)
        {
            return _registry.LookupType(name: NoneTypeName) ?? ErrorTypeSymbol.Instance;
        }

        var substitutions = new Dictionary<string, TypeSymbol>();

        // GenericParameterTypeSymbol owner -> map param name to receiver type
        if (memberRoutine.OwnerType is GenericParameterTypeSymbol genParamOwner)
        {
            substitutions[key: genParamOwner.Name] = dispatchType;
        }

        // Protocol owner -> map protocol generic params to receiver's type args
        if (memberRoutine.OwnerType is ProtocolTypeSymbol protoOwner && dispatchType is
                { IsGenericResolution: true, TypeArguments: not null })
        {
            ProtocolTypeSymbol protoGenDef = protoOwner.GenericDefinition ?? protoOwner;
            if (protoGenDef.GenericParameters is { Count: > 0 })
            {
                for (int i = 0;
                     i < protoGenDef.GenericParameters.Count &&
                     i < dispatchType.TypeArguments.Count;
                     i++)
                {
                    substitutions[key: protoGenDef.GenericParameters[index: i]] =
                        dispatchType.TypeArguments[index: i];
                }
            }
        }

        // The ProtocolSelf placeholder "Me" in a return type always denotes the receiver.
        // For example, Iterable[T].enumerate returns an EnumerateIterator parameterized
        // by Me. Bind Me to the concrete receiver so the call's return type is the
        // concrete adapter type. This is unconditional: the protocol-extension routine
        // is re-homed onto the implementer (owner is the concrete type, not the protocol),
        // so an owner-is-protocol gate would miss it; for non-protocol routines no return
        // type contains Me, so this substitution is a no-op.
        // An entity a program writes is reached through its handle (its routines take the handle as `me`), so `Me`
        // is the handle: an adapter built over it (`WhereEmittable[T, Me]`) holds the handle and can call the
        // entity's routines.
        TypeSymbol meBinding = _registry.HandleTakenAsMe(type: dispatchType) ?? dispatchType;
        substitutions[key: "Me"] = meBinding;

        // Protocol memberRoutine resolved through a generic param's `obeys` constraint
        // (e.g. `r.iter()` where `r: __T0 obeys Iterable[S64]`). The resolved memberRoutine
        // is homed on the bare generic param, and its signature carries the PROTOCOL's
        // own element param (`Iterator[T]`), which is distinct from `__T0` and so isn't
        // bound by the branches above. Bind each obeys-constraint protocol's params from
        // the constraint's type args (`Iterable[S64]` ⇒ T=S64) so a return type like
        // `Iterator[T]` resolves to `Iterator[S64]` instead of leaking the element param
        // into the monomorphized body (`GenericParameterTypeSymbol 'T' reached GetLlvmType`).
        if (dispatchType is GenericParameterTypeSymbol dispatchParam)
        {
            BindObeyingConstraintSubstitutions(dispatchParam: dispatchParam,
                substitutions: substitutions);
        }

        if (substitutions.Count > 0)
        {
            callReturnType = SubstituteWithMapping(type: callReturnType,
                substitutions: substitutions);
        }

        // `Me` as the base of an associated type (`Emittable.emit!() -> Me/Item`) is the receiver too.
        return _registry.ReplaceProtocolSelf(type: callReturnType, owner: meBinding);
    }

    /// <summary>
    /// Populates <paramref name="substitutions"/> with mappings from each
    /// <c>obeys</c>-constrained protocol's generic parameters to the constraint's concrete
    /// type arguments, for a dispatch type that is a generic parameter (e.g.
    /// <c>__T0 obeys Iterable[S64]</c> → T = S64).
    /// </summary>
    private void BindObeyingConstraintSubstitutions(GenericParameterTypeSymbol dispatchParam,
        Dictionary<string, TypeSymbol> substitutions)
    {
        foreach (GenericConstraintDeclaration gc in ActiveConstraintsFor(
                     paramName: dispatchParam.Name))
        {
            if (gc is not { ConstraintType: ConstraintKind.Obeys, ConstraintTypes: not null })
            {
                continue;
            }

            BindObeyingConstraintTypeExpressions(constraintTypes: gc.ConstraintTypes,
                substitutions: substitutions);
        }
    }

    /// <summary>
    /// For each constraint type expression in an <c>obeys</c> constraint, resolves the protocol
    /// and populates the substitution dict with its generic parameter→argument mappings.
    /// </summary>
    private void BindObeyingConstraintTypeExpressions(IEnumerable<TypeExpression> constraintTypes,
        Dictionary<string, TypeSymbol> substitutions)
    {
        foreach (TypeExpression ce in constraintTypes)
        {
            TypeSymbol resolvedConstraint = _typeResolver.ResolveType(typeExpr: ce);
            if (resolvedConstraint is not ProtocolTypeSymbol rcProto ||
                rcProto.TypeArguments is not { Count: > 0 } cArgs)
            {
                continue;
            }

            ProtocolTypeSymbol rcDef = rcProto.GenericDefinition ?? rcProto;
            if (rcDef.GenericParameters is not { Count: > 0 } cParams)
            {
                continue;
            }

            for (int i = 0; i < cParams.Count && i < cArgs.Count; i++)
            {
                substitutions[key: cParams[index: i]] = cArgs[index: i];
            }
        }
    }

    private void SelectMemberOverloadByArgumentTypes(CallExpression call, string callLookupName,
        TypeSymbol dispatchType, ref RoutineInfo? memberRoutine, bool ambiguousSeed)
    {
        // A call without arguments still goes through the arity check below: `x.hash()` whose seed is
        // the keyed `hash(k0:, k1:)` must move to the zero-parameter overload.
        if (memberRoutine is not { IsGenericDefinition: false })
        {
            return;
        }

        List<TypeSymbol> resolvedArgTypes = ResolveMemberCallArgTypes(call: call,
            memberRoutine: memberRoutine,
            dispatchType: dispatchType);

        bool arityMismatch = memberRoutine.Parameters.Count != resolvedArgTypes.Count;
        bool firstArgMismatch = !arityMismatch && memberRoutine.Parameters.Count > 0 &&
                                resolvedArgTypes.Count > 0 &&
                                !IsAssignableTo(source: resolvedArgTypes[index: 0],
                                    target: memberRoutine.Parameters[index: 0].Type);

        if (!arityMismatch && !firstArgMismatch && !ambiguousSeed)
        {
            return;
        }

        RoutineInfo? betterMemberRoutine =
            _registry.LookupMemberRoutineOverload(type: dispatchType,
                memberRoutineName: callLookupName,
                argTypes: resolvedArgTypes);
        // A wrapper forwarder is synthesized by name and failability alone, and `!` is optional, so one name
        // can have a failable and a plain overload with different parameters (List's `getitem!(index:)` and
        // slice `getitem(range:)`): `view.getitem(index: i)` got the slice forwarder. Synthesize the other
        // one and take it when it is the one whose parameters the call names.
        if (betterMemberRoutine == null && Wrappers.IsWrapperType(type: dispatchType) &&
            !ArgumentNamesFit(routine: memberRoutine, arguments: call.Arguments))
        {
            foreach (bool failable in (bool[])[true, false])
            {
                if (TrySynthesizeWrapperForwarder(wrapperType: dispatchType,
                        memberRoutineName: callLookupName,
                        isFailable: failable) is { } forwarder && forwarder != memberRoutine &&
                    ArgumentNamesFit(routine: forwarder, arguments: call.Arguments))
                {
                    betterMemberRoutine = forwarder;
                    break;
                }
            }
        }

        betterMemberRoutine ??= OverloadForBareNumberRanges(call: call,
            memberRoutineName: callLookupName,
            dispatchType: dispatchType,
            argTypes: resolvedArgTypes);

        // No overload with written parameter types takes the arguments: a member routine of its own generic
        // parameters (`write[T](value: T)` next to `write(value: Text)`) takes them, and the call infers `T`.
        if (betterMemberRoutine == null && (arityMismatch || firstArgMismatch))
        {
            betterMemberRoutine = GenericMemberOverloadForCall(call: call,
                callLookupName: callLookupName,
                dispatchType: dispatchType);
        }

        if (betterMemberRoutine != null)
        {
            memberRoutine = betterMemberRoutine;
        }
    }

    /// <summary>
    /// The one member routine with generic parameters of its own named <paramref name="callLookupName"/> on
    /// <paramref name="dispatchType"/> whose parameters fit the call's shape: as many arguments as parameters, or fewer
    /// with the rest defaulted, and every named argument a parameter of it. Null when there is none or more than one.
    /// </summary>
    private RoutineInfo? GenericMemberOverloadForCall(CallExpression call, string callLookupName,
        TypeSymbol dispatchType)
    {
        var candidates = new List<RoutineInfo>();
        _registry.CollectMemberRoutineCandidates(type: dispatchType,
            memberRoutineName: callLookupName,
            candidates: candidates);
        var names = call.Arguments.OfType<NamedArgumentExpression>().Select(selector: n => n.Name).ToList();
        int count = call.Arguments.Count;
        List<RoutineInfo> fits = candidates.Where(predicate: c =>
                                               c.IsGenericDefinition && c.Parameters.Count >= count &&
                                               c.Parameters.Skip(count: count).All(predicate: p => p.HasDefaultValue) &&
                                               names.All(predicate: n => c.Parameters.Any(predicate: p => p.Name == n)))
                                           .ToList();
        return fits.Count == 1
            ? fits[index: 0]
            : null;
    }

    /// <summary>
    /// The overload a call means when one of its arguments is a range of bare numbers (<c>p.repeat(2 to 4)</c>) and no
    /// overload took the arguments as first analyzed: the range was typed against the first overload's parameter and
    /// fell back to <c>Range[S64]</c>, while a bare number takes the type of the place it goes. The one overload whose
    /// parameter there is a <c>Range</c> (and whose other parameters take the other arguments) is the call's, and the
    /// range is analyzed again against it. Null when there is none or more than one.
    /// </summary>
    private RoutineInfo? OverloadForBareNumberRanges(CallExpression call, string memberRoutineName,
        TypeSymbol dispatchType, List<TypeSymbol> argTypes)
    {
        List<Expression> values = call.Arguments.Select(selector: UnwrapNamedArgument).ToList();
        if (values.Count != argTypes.Count || !values.Any(predicate: IsBareNumberRange))
        {
            return null;
        }

        var candidates = new List<RoutineInfo>();
        _registry.CollectMemberRoutineCandidates(type: dispatchType,
            memberRoutineName: memberRoutineName,
            candidates: candidates);
        RoutineInfo? found = null;
        foreach (RoutineInfo candidate in candidates)
        {
            if (candidate.IsGenericDefinition || candidate.Parameters.Count != values.Count)
            {
                continue;
            }

            bool fits = true;
            for (int i = 0; i < values.Count && fits; i++)
            {
                TypeSymbol paramType = candidate.Parameters[index: i].Type;
                fits = IsBareNumberRange(expression: values[index: i])
                    ? paramType.BareName == "Range"
                    : IsAssignableTo(source: argTypes[index: i], target: paramType);
            }

            if (!fits)
            {
                continue;
            }

            if (found != null && !ReferenceEquals(objA: found, objB: candidate))
            {
                return null;
            }

            found = candidate;
        }

        if (found == null)
        {
            return null;
        }

        for (int i = 0; i < values.Count; i++)
        {
            if (IsBareNumberRange(expression: values[index: i]))
            {
                AnalyzeExpression(expression: values[index: i], expectedType: found.Parameters[index: i].Type);
            }
        }

        return found;
    }

    /// <summary>Whether an expression is a range whose bounds (and step) are bare whole numbers, maybe negated.</summary>
    private static bool IsBareNumberRange(Expression expression)
    {
        return expression is RangeExpression range && IsBareWholeNumber(expression: range.Start) &&
               IsBareWholeNumber(expression: range.End) &&
               (range.Step == null || IsBareWholeNumber(expression: range.Step));

        static bool IsBareWholeNumber(Expression expression)
        {
            return expression switch
            {
                LiteralExpression { LiteralType: TokenType.IntegerLiteral } => true,
                UnaryExpression { Operand: var operand } => IsBareWholeNumber(expression: operand),
                _ => false
            };
        }
    }

    /// <summary>
    /// Analyzes each call argument against its expected parameter type (with owner-generic
    /// substitution applied) and returns the list of resolved argument types, skipping
    /// error-typed args.
    /// </summary>
    private List<TypeSymbol> ResolveMemberCallArgTypes(CallExpression call,
        RoutineInfo memberRoutine, TypeSymbol dispatchType)
    {
        var resolvedArgTypes = new List<TypeSymbol>(capacity: call.Arguments.Count);
        int posIdx = 0;
        foreach (Expression arg in call.Arguments)
        {
            Expression actualArg = arg is NamedArgumentExpression named ? named.Value : arg;
            TypeSymbol? expectedParamType = ResolveMemberCallArgExpectedType(arg: arg,
                posIdx: posIdx,
                memberRoutine: memberRoutine);

            if (expectedParamType != null && memberRoutine.OwnerType is { IsGenericDefinition: true })
            {
                expectedParamType = SubstituteOwnerGenerics(paramType: expectedParamType,
                    lookupType: dispatchType,
                    ownerType: memberRoutine.OwnerType) ?? expectedParamType;
            }

            TypeSymbol argType = AnalyzeExpression(expression: actualArg,
                expectedType: expectedParamType);
            if (argType != ErrorTypeSymbol.Instance)
            {
                resolvedArgTypes.Add(item: argType);
            }

            posIdx++;
        }

        return resolvedArgTypes;
    }

    /// <summary>
    /// Resolves the expected parameter type for a single call argument, using named-argument
    /// lookup or positional index into the routine's parameter list.
    /// </summary>
    private static TypeSymbol? ResolveMemberCallArgExpectedType(Expression arg, int posIdx,
        RoutineInfo memberRoutine)
    {
        if (arg is NamedArgumentExpression namedArg)
        {
            ParamInfo? p = memberRoutine.Parameters.FirstOrDefault(predicate: pp =>
                pp.Name == namedArg.Name);
            return p?.Type;
        }

        return posIdx < memberRoutine.Parameters.Count
            ? memberRoutine.Parameters[index: posIdx].Type
            : null;
    }

    private void SynthesizeMemberVariantOnDemand(CallExpression call,
        bool isFailableMemberRoutineCall, string callLookupName, TypeSymbol dispatchType,
        ref RoutineInfo? memberRoutine, ref bool ambiguousSeed)
    {
        if (memberRoutine == null)
        {
            var seedCandidates = new List<RoutineInfo>();
            _registry.CollectMemberRoutineCandidates(type: dispatchType,
                memberRoutineName: callLookupName,
                candidates: seedCandidates);
            if (seedCandidates.Count > 1)
            {
                var seedNames = call.Arguments
                                    .OfType<NamedArgumentExpression>()
                                    .Select(selector: n => n.Name)
                                    .ToList();
                bool NamesFit(RoutineInfo c)
                {
                    return seedNames.All(predicate: n => c.Parameters.Any(predicate: p => p.Name == n));
                }

                // A full-arity match wins. Only when none exists may trailing defaulted parameters be left out
                // (`FileManager.copy(from:, to:)` against `copy(from:, to:, replacing: Bool = false)`).
                var arityMatches = seedCandidates.Where(predicate: c =>
                                                      c.Parameters.Count == call.Arguments.Count && NamesFit(c: c))
                                                 .ToList();
                if (arityMatches.Count == 0)
                {
                    arityMatches = seedCandidates.Where(predicate: c =>
                                                      c.Parameters.Count > call.Arguments.Count &&
                                                      c.Parameters.Skip(count: call.Arguments.Count)
                                                       .All(predicate: p => p.HasDefaultValue) && NamesFit(c: c))
                                                 .ToList();
                }
                List<RoutineInfo> pick = arityMatches;
                if (pick.Count == 1)
                {
                    memberRoutine = pick[index: 0];
                }
                else if (pick.Count > 1)
                {
                    memberRoutine = pick[index: 0];
                    ambiguousSeed = true;
                }
            }
        }
    }

    private void ResolveConstrainedMemberRoutine(bool isFailableMemberRoutineCall,
        string callLookupName, TypeSymbol dispatchType, ref RoutineInfo? memberRoutine)
    {
        if (memberRoutine == null && dispatchType is GenericParameterTypeSymbol genParam)
        {
            var constraints = ActiveConstraintsFor(paramName: genParam.Name)
               .ToList();
            memberRoutine = _registry.LookupMemberRoutineViaConstraints(param: genParam,
                memberRoutineName: callLookupName,
                isFailable: isFailableMemberRoutineCall,
                constraints: constraints,
                protocolResolver: LookupTypeWithImports);
            if (memberRoutine == null && !isFailableMemberRoutineCall)
            {
                memberRoutine = _registry.LookupMemberRoutineViaConstraints(param: genParam,
                    memberRoutineName: callLookupName,
                    isFailable: true,
                    constraints: constraints,
                    protocolResolver: LookupTypeWithImports);
            }
        }
    }

    /// <summary>
    /// A call on an associated type (<c>it.emit()</c> where <c>it: S/Iter</c>) dispatches as a call on the
    /// protocol the slot is bound by: <c>Iterable[T]</c> declares <c>relates Iter obeys Emittable[T]</c>, so any
    /// <c>S/Iter</c> of an <c>S obeys Iterable[S64]</c> has <c>Emittable[S64]</c>'s routines. The protocol's own
    /// routine is bound (its recovery variants included), and instantiation rebinds it to the implementer's.
    /// </summary>
    private void ResolveProjectionMemberRoutine(bool isFailableMemberRoutineCall, string callLookupName,
        TypeSymbol dispatchType, ref RoutineInfo? memberRoutine)
    {
        if (memberRoutine != null || dispatchType is not AssociatedProjectionTypeSymbol projection ||
            ProjectionBound(projection: projection) is not { } bound)
        {
            return;
        }

        memberRoutine = _registry.LookupMemberRoutine(type: bound, memberRoutineName: callLookupName,
                            isFailable: isFailableMemberRoutineCall) ??
                        (isFailableMemberRoutineCall
                            ? null
                            : _registry.LookupMemberRoutine(type: bound, memberRoutineName: callLookupName,
                                isFailable: true));
    }

    /// <summary>
    /// The protocol an associated type is bound by: the <c>relates Slot obeys P</c> of a protocol its base
    /// obeys. The base is a generic parameter (its <c>obeys</c> constraints), <c>Me</c> or the protocol itself in
    /// a protocol's own routine (that protocol), or another associated type (its bound). Null when none declares
    /// the slot.
    /// </summary>
    private ProtocolTypeSymbol? ProjectionBound(AssociatedProjectionTypeSymbol projection)
    {
        return ProjectionSlot(projection: projection).Bound;
    }

    /// <summary>The protocol that declares an associated type's slot (`Emittable[T]` for `S/Iter/Item`), or
    /// null.</summary>
    private ProtocolTypeSymbol? ProjectionOwner(AssociatedProjectionTypeSymbol projection)
    {
        return ProjectionSlot(projection: projection).Owner;
    }

    /// <summary>The protocol declaring an associated type's slot and the protocol bounding it, when found.</summary>
    private (ProtocolTypeSymbol? Owner, ProtocolTypeSymbol? Bound) ProjectionSlot(
        AssociatedProjectionTypeSymbol projection)
    {
        IEnumerable<TypeSymbol> obeyed = projection.Base switch
        {
            GenericParameterTypeSymbol parameter => ActiveConstraintsFor(paramName: parameter.Name)
                                                   .Where(predicate: c => c is
                                                    {
                                                        ConstraintType: ConstraintKind.Obeys,
                                                        ConstraintTypes: not null
                                                    })
                                                   .SelectMany(selector: c => c.ConstraintTypes!)
                                                   .Select(selector: t => ResolveType(typeExpr: t)),
            ProtocolSelfTypeSymbol when _currentRoutine?.OwnerType is ProtocolTypeSymbol own => [own],
            // `me` in a protocol's own routine is typed as the protocol, so `me.iter()` is `Iterable/Iter`.
            ProtocolTypeSymbol protocolBase => [protocolBase],
            AssociatedProjectionTypeSymbol inner when ProjectionBound(projection: inner) is { } innerBound =>
                [innerBound],
            _ => []
        };
        foreach (TypeSymbol type in obeyed)
        {
            if (type is not ProtocolTypeSymbol protocol)
            {
                continue;
            }

            foreach (ProtocolTypeSymbol p in new[] { protocol }.Concat(second: protocol.ParentProtocols))
            {
                if (p.AssociatedTypes.FirstOrDefault(predicate: s => s.Name == projection.SlotName) is { } slot)
                {
                    return (p, slot.Constraint as ProtocolTypeSymbol);
                }
            }
        }

        return (null, null);
    }

    private void ResolveTransparentMemberRoutine(TypeSymbol objectType,
        bool isFailableMemberRoutineCall, string callLookupName, ref TypeSymbol dispatchType,
        ref RoutineInfo? memberRoutine)
    {
        // A token taken on a marker-bound parameter (`b.view()` with `b: Accessing[Box]`) is a token on the entity it
        // stands for, not on the parameter's placeholder type, so it resolves on the inner type like any member.
        bool tokenMint = callLookupName is "view" or ModifyMemberRoutineName &&
                         memberRoutine?.OwnerType is GenericParameterTypeSymbol &&
                         objectType is GenericParameterTypeSymbol;
        // A routine every type has (`a.hijack()` with `a: Accessing[X]`) works on the value the borrow stands
        // for, so it yields `Hijacked[X]`, not a pointer to the borrow.
        bool universalOnBorrow = memberRoutine?.OwnerType is GenericParameterTypeSymbol &&
                                 objectType is ProtocolTypeSymbol;
        if ((memberRoutine == null || tokenMint || universalOnBorrow) &&
            TryUnwrapMarkerReceiver(type: objectType, innerType: out TypeSymbol target))
        {
            RoutineInfo? onInner = _registry.LookupMemberRoutine(type: target,
                memberRoutineName: callLookupName,
                isFailable: isFailableMemberRoutineCall);
            if (onInner == null && !isFailableMemberRoutineCall)
            {
                onInner = _registry.LookupMemberRoutine(type: target,
                    memberRoutineName: callLookupName,
                    isFailable: true);
            }

            if (onInner != null || memberRoutine == null)
            {
                dispatchType = target;
                memberRoutine = onInner;
            }
        }
    }

    /// <summary>
    /// Reports <c>.view()</c> / <c>.modify()</c> written in a Revare program (RV-S659): an entity becomes a reference by
    /// itself where one is expected, a shared handle is used as it is, and a <c>Guarded</c> is opened with a block. The
    /// call still resolves, so nothing else reports.
    /// </summary>
    private void ReportReferenceVerb(CallExpression call, MemberExpression member, TypeSymbol objectType,
        RoutineInfo? routine)
    {
        if (member.MemberName is not ("view" or "modify") || call.IsSynthesizedLowering || call.Arguments.Count > 0 ||
            !_registry.Rules.ChecksAccessTokens ||
            routine?.ReturnType?.BareName is not (Declaration.RuntimeContract.Viewing or Declaration.RuntimeContract.Modifying) ||
            !IsProgramRevareSource(filePath: call.Location.FileName))
        {
            return;
        }

        bool reads = member.MemberName == "view";
        string written = member.Object is IdentifierExpression id ? id.Name : "the value";
        string hint = objectType.BareName switch
        {
            Declaration.RuntimeContract.Guarded =>
                $"A `Guarded` is opened with a block: `{(reads ? "viewing" : "modifying")} {written} as " +
                $"{(reads ? "v" : "m")}`, then use the name inside it.",
            Declaration.RuntimeContract.Retained or Declaration.RuntimeContract.Roamed or
                Declaration.RuntimeContract.Modifying or Declaration.RuntimeContract.Viewing =>
                $"Use {(member.Object is IdentifierExpression ? $"'{written}'" : "it")} as it is: it becomes the " +
                "reference where one is expected.",
            _ => $"Write {(member.Object is IdentifierExpression ? $"'{written}'" : "the value")} itself: an entity becomes " +
                 $"{(reads ? "a read" : "a write")} reference by itself where one is expected (an argument, a typed " +
                 "variable, a link), and a new name for it (`var b = a`) is a write reference."
        };
        ReportError(code: SemanticDiagnosticCode.ReferenceVerbWritten,
            message: $"You write `.{member.MemberName}()`, which a program does not write. {hint} " +
                     "(`migrate --step references` drops it where the place it goes says what it becomes.)",
            location: call.Location);
    }

    private ErrorTypeSymbol? ValidateDirectWiredMemberCall(CallExpression call,
        MemberExpression member)
    {
        if ((member.MemberName == "access" || member.MemberName == "control") && !call.IsSynthesizedLowering &&
            !IsStdlibFile(filePath: call.Location.FileName))
        {
            string hint = member.MemberName switch
            {
                _ when _registry.Language == Language.Mielia => "Use the value itself.",
                "access" => "Use the handle itself: a 'Retained' is used directly, and a 'Guarded' is opened with " +
                            "'viewing g as v'.",
                _ => "Use the handle itself: a 'Retained' is used directly, and a 'Guarded' is opened with " +
                     "'modifying g as m'."
            };
            ReportError(code: SemanticDiagnosticCode.DirectWiredRoutineCall,
                message:
                $"You call '{member.MemberName}()', which only the builder calls. {hint}",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        return null;
    }

    private TypeSymbol? AnalyzeBuildtimeHandleCall(CallExpression call, MemberExpression member,
        TypeSymbol objectType)
    {
        if (objectType is BuildtimeHandleTypeSymbol)
        {
            ReportError(code: SemanticDiagnosticCode.MemberNotFound,
                message: $"A buildtime expand handle has no method '{member.MemberName}(...)'. Read " +
                         "its metadata with an intrinsic instead: nameof(m), orderof(m), typeof(m), " +
                         "typeidof(m), valueof(m), placeof(m), sizeof(m), or visibilityof(m).",
                location: call.Location);
            return ErrorTypeSymbol.Instance;
        }

        return null;
    }

    private TypeSymbol? AnalyzeImportedModuleCall(CallExpression call, MemberExpression member)
    {
        if (member.Object is IdentifierExpression moduleRef &&
            _registry.LookupVariable(name: moduleRef.Name) == null &&
            (_currentModuleName == null ||
             _registry.LookupVariable(name: $"{_currentModuleName}.{moduleRef.Name}") == null) &&
            LookupTypeWithImports(name: moduleRef.Name) == null)
        {
            string modName = member.MemberName;
            RoutineInfo? modRoutine = ResolveModuleQualifiedRoutine(moduleRef: moduleRef.Name,
                routineName: modName,
                location: call.Location,
                ambiguous: out bool ambiguous,
                arity: call.Arguments.Count);
            if (ambiguous)
            {
                return ErrorTypeSymbol.Instance;
            }

            if (modRoutine is { OwnerType: null })
            {
                return AnalyzeRoutineCallOfModule(call: call, routine: modRoutine, name: modName);
            }
        }

        return null;
    }

    /// <summary>
    /// A call that names its module (<c>Console.show(...)</c>, or a name an import aliased to a module's routine):
    /// picks the overload of that module the arguments fit, as a bare call does among the visible ones
    /// (<c>Console.show(42)</c> is the S64 <c>show</c>, not the first one), and analyzes the call.
    /// </summary>
    private TypeSymbol? AnalyzeRoutineCallOfModule(CallExpression call, RoutineInfo routine, string name)
    {
        RoutineInfo? picked = routine;
        (string, string)? previous = _qualifiedCall;
        _qualifiedCall = (routine.Module ?? "", name);
        try
        {
            SelectFallbackGenericOverload(call: call, callName: name, routine: ref picked);
            InferFallbackFreeTypeArguments(call: call, expectedType: null, routine: ref picked);
            ResolveFallbackFreeOverload(call: call, callName: name, routine: ref picked);
        }
        finally
        {
            _qualifiedCall = previous;
        }

        return picked != null
            ? AnalyzeModuleQualifiedRoutineCall(call: call, routine: picked)
            : null;
    }

    private TypeSymbol? AnalyzeFallbackFreeRoutine(CallExpression call, IdentifierExpression id,
        RoutineInfo? routine)
    {
        if (routine == null)
        {
            return null;
        }

        // Realm gate: a foreign routine (C extern / LLVM intrinsic) must be called via its
        // `C::`/`LLVM::` qualifier, and a `C::`/`LLVM::` qualifier must name a matching realm.
        CheckCallRealm(callee: id, routine: routine, location: call.Location);
        // An ambiguous name stops here, as the module-qualified path does: checking the arguments against the
        // routine found first would add errors that depend on which import came first.
        if (CheckAmbiguousImportedRoutine(call: call, id: id, routine: routine))
        {
            return ErrorTypeSymbol.Instance;
        }

        if (CheckUnresolvableGenericRoutine(call: call, routine: routine))
        {
            return ErrorTypeSymbol.Instance;
        }

        call.ResolvedRoutine = routine;
        call.LoweringKind = ClassifyStandaloneRoutineCall(routine: routine);

        // Standalone BuilderQuery routines are plain `module BuilderQuery` members now:
        // normal import scoping gates them (no import → UnknownIdentifier), so no bespoke
        // import-required diagnostic here. (Per-type reflection routines keep their gate.)

        TrackFailableMemberRoutineCall(memberRoutine: routine, location: call.Location);

        ValidateRoutineAccess(routine: routine,
            accessLocation: call.Location,
            isCompilerSynthesized: call.IsSynthesizedLowering);
        AnalyzeCallArguments(routine: routine, arguments: call.Arguments, location: call.Location);
        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);

        TypeSymbol returnType = routine.ReturnType ??
                                _registry.LookupType(name: NoneTypeName) ??
                                ErrorTypeSymbol.Instance;
        call.IsInFlight = routine.IsInFlightReturn;
        return returnType;
    }

    private void RecoverFallbackFreeOverload(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is { IsVariadic: false } && call.Arguments.Count > routine.Parameters.Count)
        {
            RoutineInfo? variadicGeneric = _registry.LookupVariadicGenericOverload(name: callName);
            if (variadicGeneric != null)
            {
                List<TypeSymbol>? inferred =
                    InferGenericTypeArguments(genericRoutine: variadicGeneric,
                        arguments: call.Arguments);
                routine = inferred != null
                    ? _registry.GetOrCreateRoutineResolution(genericDef: variadicGeneric,
                        typeArguments: inferred)
                    : variadicGeneric;
                call.ResolvedRoutine = routine;
            }
        }
    }

    private void ResolveFallbackFreeOverload(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is not { IsGenericDefinition: false } || call.Arguments.Count == 0 ||
            routine.Parameters.Count == 0)
        {
            return;
        }

        Expression firstArgImport =
            call.Arguments[index: 0] is NamedArgumentExpression naImport
                ? naImport.Value
                : call.Arguments[index: 0];
        TypeSymbol firstArgTypeImport = AnalyzeExpression(expression: firstArgImport);
        TypeSymbol firstParamTypeImport = routine.Parameters[index: 0].Type;
        if (firstArgTypeImport == ErrorTypeSymbol.Instance ||
            firstArgTypeImport.FullName == firstParamTypeImport.FullName ||
            IsAssignableTo(source: firstArgTypeImport, target: firstParamTypeImport))
        {
            // The first argument fits, a later one may not (`capture("year", digit)` bound the overload taking a
            // `BytesPiece`): the concrete overload whose parameters take every argument, when there is one.
            ResolveFallbackFreeOverloadByLaterArguments(call: call, routine: ref routine);
            return;
        }

        // Collect all resolved arg types for better overload disambiguation
        var resolvedArgTypesImport = new List<TypeSymbol> { firstArgTypeImport };
        for (int i = 1; i < call.Arguments.Count; i++)
        {
            Expression actualArgImport =
                call.Arguments[index: i] is NamedArgumentExpression naiImport
                    ? naiImport.Value
                    : call.Arguments[index: i];
            TypeSymbol argTypeImport = AnalyzeExpression(expression: actualArgImport);
            if (argTypeImport != ErrorTypeSymbol.Instance)
            {
                resolvedArgTypesImport.Add(item: argTypeImport);
            }
        }

        // Try module-qualified specific overload (e.g., "IO.show#S64")
        RoutineInfo? betterImport =
            _registry.LookupRoutineOverload(baseName: routine.BaseName,
                argTypes: resolvedArgTypesImport);
        if (betterImport != null && betterImport != routine)
        {
            routine = betterImport;
            call.ResolvedRoutine = routine;
            return;
        }

        // `LookupGenericOverload` returns the first same-name overload; it cannot
        // choose among generic overloads that differ only in PARAMETER TYPE (e.g.
        // `watch[T, P](Guarded[T, P])` vs `watch[T](Roamed[T])`).
        // If the first pick does not unify, try the sibling overloads of matching arity.
        RoutineInfo? genericImport = _registry.LookupGenericOverload(name: callName,
            preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible);
        if (genericImport == null)
        {
            return;
        }

        List<TypeSymbol>? inferredImport = InferGenericTypeArguments(genericRoutine: genericImport,
            arguments: call.Arguments);
        if (inferredImport == null)
        {
            TryInferFromGenericSiblings(call: call,
                generic: ref genericImport,
                inferred: ref inferredImport);
        }

        if (inferredImport != null)
        {
            ValidateConstraintTypeArguments(routine: genericImport, typeArgs: inferredImport, receiver: null,
                location: call.Location);
        }

        routine = inferredImport != null
            ? _registry.GetOrCreateRoutineResolution(genericDef: genericImport,
                typeArguments: inferredImport)
            : genericImport;
        call.ResolvedRoutine = routine;
    }

    /// <summary>
    /// Rebinds an import-resolved free call whose first argument fits the bound overload but a later one doesn't, to
    /// the concrete overload of the same set that takes every argument. Leaves the call as it is when none does.
    /// </summary>
    private void ResolveFallbackFreeOverloadByLaterArguments(CallExpression call, ref RoutineInfo? routine)
    {
        if (routine == null || call.Arguments.Count < 2 || routine.Parameters.Count != call.Arguments.Count ||
            !HasArgumentTypeMismatch(call: call, routine: routine))
        {
            return;
        }

        var argTypes = new List<TypeSymbol>(capacity: call.Arguments.Count);
        foreach (Expression argument in OrderByParameters(arguments: call.Arguments, routine: routine))
        {
            Expression value = UnwrapNamedArgument(argument: argument);
            if (value is LambdaExpression)
            {
                return;
            }

            TypeSymbol argType = AnalyzeExpression(expression: value);
            if (argType == ErrorTypeSymbol.Instance)
            {
                return;
            }

            argTypes.Add(item: argType);
        }

        if (_registry.LookupRoutineOverload(baseName: routine.BaseName, argTypes: argTypes) is
                { IsGenericDefinition: false } better && better != routine)
        {
            routine = better;
            call.ResolvedRoutine = routine;
        }
    }

    private void InferFallbackFreeTypeArguments(CallExpression call, TypeSymbol? expectedType,
        ref RoutineInfo? routine)
    {
        if (routine is not { IsGenericDefinition: true } ||
            call.TypeArguments is { Count: > 0 } ||
            routine.GenericParameters is not { Count: > 0 } ||
            call.Arguments.Count != routine.Parameters.Count)
        {
            return;
        }

        // A derived expectation binds only a type parameter nothing but the result names.
        if (ResultOnlyTypeParameter(routine: routine, ownerParameters: []) != null)
        {
            expectedType = ResultOnlyExpectation(call: call, expectedType: expectedType);
        }

        List<TypeSymbol>? inferredImportGen = InferGenericTypeArguments(genericRoutine: routine,
            arguments: call.Arguments,
            expectedType: expectedType);

        // First-wins by name+arity cannot choose among generic overloads that differ only in
        // PARAMETER TYPE (e.g. `watch[T, P](Guarded[T, P])` vs
        // `watch[T](Roamed[T])`). If the initial pick does not unify, try the
        // sibling overloads and take the one that does.
        if (inferredImportGen == null)
        {
            TryInferFromGenericSiblingsWithExpected(call: call,
                expectedType: expectedType,
                generic: ref routine,
                inferred: ref inferredImportGen);
        }

        if (inferredImportGen != null)
        {
            ValidateConstraintTypeArguments(routine: routine, typeArgs: inferredImportGen, receiver: null,
                location: call.Location);
            routine = _registry.GetOrCreateRoutineResolution(
                genericDef: routine,
                typeArguments: inferredImportGen);
        }
    }

    /// <summary>
    /// Variant of <see cref="TryInferFromGenericSiblings"/> that passes an expected-type hint to
    /// <see cref="InferGenericTypeArguments"/>. Used by the fallback inference path where a
    /// return-type-only generic may need a contextual type to bind its parameters.
    /// </summary>
    private void TryInferFromGenericSiblingsWithExpected(CallExpression call,
        TypeSymbol? expectedType, ref RoutineInfo generic, ref List<TypeSymbol>? inferred)
    {
        foreach (RoutineInfo sibling in _registry.GenericOverloadsByArity(
                     name: generic.Name,
                     arity: call.Arguments.Count))
        {
            // A routine of that name in a module this file can't see is another routine, not an overload.
            if (sibling == generic || !IsFreeRoutineVisible(routine: sibling))
            {
                continue;
            }

            List<TypeSymbol>? siblingInferred = InferGenericTypeArguments(
                genericRoutine: sibling,
                arguments: call.Arguments,
                expectedType: expectedType);
            if (siblingInferred != null)
            {
                generic = sibling;
                inferred = siblingInferred;
                break;
            }
        }
    }

    /// <summary>
    /// Whether every analyzed argument of <paramref name="call"/> fits its parameter in <paramref name="generic"/>
    /// once <paramref name="inferred"/> fills the generic parameters. An argument not analyzed yet counts as fitting.
    /// </summary>
    private bool TakesInferredArguments(CallExpression call, RoutineInfo generic, List<TypeSymbol> inferred)
    {
        RoutineInfo resolved = _registry.GetOrCreateRoutineResolution(genericDef: generic, typeArguments: inferred);
        List<Expression> ordered = OrderByParameters(arguments: call.Arguments, routine: resolved);
        for (int i = 0; i < ordered.Count && i < resolved.Parameters.Count; i++)
        {
            Expression argument = ordered[index: i] is NamedArgumentExpression named
                ? named.Value
                : ordered[index: i];
            if (argument.ResolvedType is not { } argType || argType.Category == TypeCategory.Error)
            {
                continue;
            }

            TypeSymbol paramType = resolved.Parameters[index: i].Type;
            if (paramType.Category != TypeCategory.Error && !IsAssignableTo(source: argType, target: paramType))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Moves <paramref name="generic"/> to a same-arity sibling overload that infers its generic parameters from
    /// <paramref name="call"/> and takes every argument. Leaves both as they are when no sibling does.
    /// </summary>
    private void PreferGenericSiblingTakingArguments(CallExpression call, TypeSymbol? expectedType,
        ref RoutineInfo generic, ref List<TypeSymbol>? inferred)
    {
        foreach (RoutineInfo sibling in _registry.GenericOverloadsByArity(name: generic.Name,
                     arity: call.Arguments.Count))
        {
            if (sibling == generic || !IsFreeRoutineVisible(routine: sibling))
            {
                continue;
            }

            List<TypeSymbol>? siblingInferred = InferGenericTypeArguments(genericRoutine: sibling,
                arguments: call.Arguments,
                expectedType: expectedType);
            if (siblingInferred != null &&
                TakesInferredArguments(call: call, generic: sibling, inferred: siblingInferred))
            {
                generic = sibling;
                inferred = siblingInferred;
                return;
            }
        }
    }

    private void SelectFallbackGenericOverload(CallExpression call, string callName,
        ref RoutineInfo? routine)
    {
        if (routine is { IsGenericDefinition: true, IsVariadic: false } &&
            (call.TypeArguments == null || call.TypeArguments.Count == 0) &&
            routine.Parameters.Count != call.Arguments.Count)
        {
            RoutineInfo? arityGeneric =
                _registry.LookupGenericOverload(name: callName,
                    preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible) ??
                _registry.LookupGenericOverload(name: routine.BaseName,
                    preferredArity: call.Arguments.Count, visible: IsFreeRoutineVisible);
            if (arityGeneric is { IsVariadic: false } &&
                arityGeneric.Parameters.Count == call.Arguments.Count)
            {
                routine = arityGeneric;
            }
        }
    }

    /// <summary>
    /// A creator with type parameters of its own on a type that has none (<c>Unknown(from: T)</c>, written for
    /// any value): its type arguments come from the call's arguments, and the first such creator whose
    /// <c>needs</c> lines hold for them is the one called.
    /// </summary>
    private RoutineInfo? ResolveCreatorWithOwnTypeParameters(CallExpression call, TypeSymbol type)
    {
        if (type.IsGenericDefinition || type.TypeArguments is { Count: > 0 })
        {
            return null;
        }

        var candidates = new List<RoutineInfo>();
        _registry.CollectCreatorCandidates(type: type, candidates: candidates);
        foreach (RoutineInfo candidate in candidates)
        {
            if (!candidate.IsGenericDefinition || candidate.Parameters.Count != call.Arguments.Count)
            {
                continue;
            }

            List<TypeSymbol>? inferred = InferGenericTypeArguments(genericRoutine: candidate,
                arguments: call.Arguments);
            if (inferred == null || !_registry.RoutineConstraintsHold(routine: candidate, typeArguments: inferred))
            {
                continue;
            }

            return _registry.GetOrCreateRoutineResolution(genericDef: candidate, typeArguments: inferred);
        }

        return null;
    }

    /// <summary>
    /// A creator is chosen by the types of its arguments, so a named argument may still name a parameter the
    /// chosen creator does not have (`Set(from: xs)` reaching `Set(key: SecureHashKey)`). Reports each such
    /// name (RV-S505).
    /// </summary>
    private void CheckCreatorArgumentNames(List<Expression> arguments, RoutineInfo creator, TypeSymbol type)
    {
        // Arguments without a label fill the creator's parameters in order, up to the first label.
        for (int i = 0; i < arguments.Count && i < creator.Parameters.Count &&
                        arguments[index: i] is not NamedArgumentExpression; i++)
        {
            ReportArgumentInAnotherParametersPlace(arg: arguments[index: i],
                routine: creator,
                parameters: creator.Parameters,
                index: i,
                calledName: type.Name);
        }

        // Naming every member variable is the memberwise field-init: no written creator takes the same types
        // (S511), so the names are the fields'.
        List<MemberVariableInfo>? fields = type switch
        {
            EntityTypeSymbol e => e.MemberVariables,
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (fields != null && arguments.Count == fields.Count &&
            arguments.All(predicate: a => a is NamedArgumentExpression named &&
                                          fields.Any(predicate: f => f.Name == named.Name)))
        {
            return;
        }

        for (int i = 0; i < arguments.Count; i++)
        {
            if (arguments[index: i] is not NamedArgumentExpression named ||
                creator.Parameters.Any(predicate: p => p.Name == named.Name))
            {
                continue;
            }

            string expected = i < creator.Parameters.Count
                ? $", and the one taking this argument calls it '{creator.Parameters[index: i].Name}'"
                : "";
            ReportError(code: SemanticDiagnosticCode.UnknownNamedArgument,
                message: $"You name the argument '{named.Name}', but no creator of '{type.Name}' has a " +
                         $"parameter called that{expected}.",
                location: named.Location);
        }
    }

    private TypeSymbol? AnalyzeNamedTypeConstruction(CallExpression call, IdentifierExpression id,
        TypeSymbol? type)
    {
        if (type == null)
        {
            return null;
        }

        call.ConstructedType = type;
        call.LoweringKind = ClassifyConstruction(type: type);

        // `S32(3)`: a number type called with one number written out reads that number as the type. The number is
        // checked against the type's range as it is anywhere a number goes where the type is expected. A variable
        // (`S32(n)`) is a conversion, which the error below says.
        if (IsNumberType(type: type) && call.Arguments is [var written and (LiteralExpression or
            UnaryExpression { Operator: UnaryOperator.Minus, Operand: LiteralExpression })])
        {
            TypeSymbol literalType = AnalyzeExpression(expression: written, expectedType: type);
            if (literalType is ErrorTypeSymbol)
            {
                return ErrorTypeSymbol.Instance;
            }

            if (literalType.FullName == type.FullName)
            {
                call.IsNumberLiteralOfType = true;
                return type;
            }
        }

        List<TypeSymbol> argTypes = AnalyzeNamedTypeConstructionArgs(call: call, type: type);

        // C95: Try create overload match first
        // e.g., BitList(capacity: 32u64) -> BitList.create(capacity: U64)
        // e.g., BitList(32u64) -> BitList.create(capacity: U64) instead of collection literal
        if (call.Arguments.Count > 0)
        {
            RoutineInfo? creator = _registry.LookupCreatorOverload(type: type, argTypes: argTypes);
            // A creator with type parameters of its own matches any argument by its parameter type alone: the one
            // whose `needs` lines hold is picked by its own resolution.
            if (creator is null or { IsGenericDefinition: true })
            {
                creator = ResolveCreatorWithOwnTypeParameters(call: call, type: type) ?? creator;
            }

            if (creator != null && creator.Parameters.Count == argTypes.Count &&
                !creator.Parameters.Any(predicate: p => p.IsVariadicParam))
            {
                if (ReportsCharFromCodepointBits(call: call, creator: creator))
                {
                    return ErrorTypeSymbol.Instance;
                }

                CheckCreatorArgumentNames(arguments: call.Arguments, creator: creator, type: type);
                call.ResolvedRoutine = creator;
                call.LoweringKind = ClassifyConstruction(type: type);
                call.IsInFlight = creator.IsInFlightReturn;
                return creator.ReturnType ?? type;
            }

            // Entity types can only be constructed via create — no fallback
            if (type is EntityTypeSymbol)
            {
                ReportError(code: SemanticDiagnosticCode.TypeNotCallable,
                    message:
                    $"No matching 'create' overload found for entity type '{type.Name}' " +
                    $"with {argTypes.Count} argument(s).",
                    location: call.Location);
            }
            else if (type is RecordTypeSymbol { BackendType: not null } && IsRepresentationChange(call: call) &&
                     IsBitReadGuardedType(type: type) && !NumberBitReadAllowedHere())
            {
                ReportNumberBitRead(call: call, type: type, argTypes: argTypes);
                return ErrorTypeSymbol.Instance;
            }
            else if (type is RecordTypeSymbol { BackendType: not null } && !IsRepresentationChange(call: call))
            {
                // A primitive has no member variables to fill: its construction from one value reads that value's
                // bits, so the value must be a primitive too. A variant holding one gives it up with `to`.
                string from = argTypes is [{ } only] ? $" from {Article.For(name: only.Name)} '{only.Name}'" : "";
                string hint = argTypes is [VariantTypeSymbol] && call.Arguments is [var arm]
                    ? $" If the value holds one, take it out with '{Unnamed(argument: arm)}.to[{type.Name}]()'."
                    : IsNumberType(type: type) && call.Arguments is [var number] &&
                      NumberLiteralFix(type: type, value: number) is { } literalFix
                        ? " " + literalFix
                        : $" Convert with '.to[{type.Name}]()' where a conversion exists.";
                ReportError(code: SemanticDiagnosticCode.SpecializationNotFound,
                    message: $"{Article.Capital(name: type.Name)} '{type.Name}' is not built{from}: no creator of '{type.Name}' takes these arguments." +
                             hint,
                    location: call.Location);
                return ErrorTypeSymbol.Instance;
            }
            else if (type is VariantTypeSymbol variant &&
                     !(argTypes is [{ } given] && (given.FullName == type.FullName || given.IsNone)) &&
                     call.Arguments is not [LiteralExpression { LiteralType: TokenType.NoneValue }])
            {
                // A variant is built from a value of one of its member types, which then becomes it.
                string from = argTypes is [{ } only] ? $"{Article.For(name: only.Name)} '{only.Name}'" : "these arguments";
                string members = string.Join(separator: ", ",
                    values: variant.Members.Where(predicate: m => m.Type != null).Select(selector: m => m.Type!.Name));
                ReportError(code: SemanticDiagnosticCode.SpecializationNotFound,
                    message: $"'{type.Name}' is not built from {from}: it holds one of {members}, and no creator of " +
                             $"'{type.Name}' takes {from}. Convert the value to one of those types first.",
                    location: call.Location);
                return ErrorTypeSymbol.Instance;
            }
            else if (PositionalMemberwiseMismatch(call: call, type: type) is { } fields)
            {
                ReportPositionalMemberwiseMismatch(call: call, type: type, fields: fields, argTypes: argTypes);
                return ErrorTypeSymbol.Instance;
            }
            else
            {
                // A generic definition named without a creator for its arguments has no type arguments to take, so
                // there is no type to go on with.
                if (ReportUnknownMemberVariableArguments(call: call, type: type) && type.IsGenericDefinition)
                {
                    return ErrorTypeSymbol.Instance;
                }

                ValidateMemberwiseConstructionAccess(type: type, arguments: call.Arguments, location: call.Location);
            }
        }

        ValidateConstructorArgumentNaming(call: call, id: id, type: type);
        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);
        call.IsInFlight = type.ImplicitConstructorReturnsInFlight;

        return type;
    }

    /// <summary>
    /// The member variables of <paramref name="type"/> when no creator took the call and its arguments, all written
    /// without names, are not one value per member variable (<c>Point(3)</c> for <c>x</c> and <c>y</c>), so the
    /// memberwise construction cannot bind them either. Null otherwise.
    /// </summary>
    private static List<MemberVariableInfo>? PositionalMemberwiseMismatch(CallExpression call, TypeSymbol type)
    {
        return type is RecordTypeSymbol { BackendType: null, MemberVariables: { Count: > 0 } fields } and
                   not VariantTypeSymbol &&
               !type.IsGenericDefinition && call.Arguments.Count != fields.Count &&
               call.Arguments.All(predicate: a => a is not NamedArgumentExpression)
            ? fields
            : null;
    }

    /// <summary>
    /// Reports a construction whose unnamed arguments are not one value per member variable. A type whose member
    /// variables this module may not set (<c>Int(1)</c>) is not built from those values at all: the message points
    /// to the spelling that gives one (a number written where the type is expected, or a conversion). Otherwise it
    /// names the member variables to give.
    /// </summary>
    private void ReportPositionalMemberwiseMismatch(CallExpression call, TypeSymbol type,
        List<MemberVariableInfo> fields, List<TypeSymbol> argTypes)
    {
        string name = type.BareName;
        bool closed = !_isInCompilerGeneratedBody && !IsAccessingFromSameModule(memberModule: type.Module) &&
                      fields.Any(predicate: f => f.Visibility is VisibilityModifier.Secret or VisibilityModifier.Posted);
        if (closed && argTypes is [{ } same] && same.FullName == type.FullName)
        {
            ReportError(code: SemanticDiagnosticCode.SpecializationNotFound,
                message: $"You build {Article.For(name: name)} '{name}' from a value that is {Article.For(name: name)} " +
                         $"'{name}' already: use the value as it is.",
                location: call.Location);
            return;
        }

        if (closed)
        {
            string from = argTypes is [{ } only] ? $" from {Article.For(name: only.Name)} '{only.Name}'" : "";
            string hint = call.Arguments is [LiteralExpression literal]
                ? $" Write the number where {Article.For(name: name)} '{name}' is expected and it becomes one: " +
                  $"'var n: {name} = {literal.Value}'."
                : $" Convert the value with '.to[{name}]()' where a conversion exists.";
            ReportError(code: SemanticDiagnosticCode.SpecializationNotFound,
                message: $"{Article.Capital(name: name)} '{name}' is not built{from}: no creator of '{name}' takes " +
                         "these arguments." + hint,
                location: call.Location);
            return;
        }

        string all = string.Join(separator: ", ", values: fields.Select(selector: f => $"{f.Name}: ..."));
        string count = call.Arguments.Count == 1 ? "1 value" : $"{call.Arguments.Count} values";
        ReportError(code: SemanticDiagnosticCode.MissingRequiredMemberVariable,
            message: $"'{name}' is built from its member variables, and you give {count} for its " +
                     $"{fields.Count} member variables. Give each one a value: '{name}({all})'.",
            location: call.Location);
    }

    /// <summary>Told of each number <c>T(x)</c> reported as reading bits (the call, the number type, the value's
    /// type): <c>migrate --step numbers</c> reads them to rewrite the calls.</summary>
    internal static Action<CallExpression, TypeSymbol, TypeSymbol?>? NumberBitReadSeen;

    /// <summary>A number type: an integer, a binary float (<c>BF16</c> too) or a decimal float.</summary>
    private bool IsNumberType(TypeSymbol type)
    {
        return IsNumericType(type: type) || type.Name is "BF16";
    }

    /// <summary>
    /// Reports <c>Char(n)</c> in a program file when it binds the library's own creator of a character from a
    /// codepoint (the one a character literal uses), which takes the bits as they are, unchecked, like any
    /// <c>T(x)</c> that reads bits (RV-S655).
    /// </summary>
    private bool ReportsCharFromCodepointBits(CallExpression call, RoutineInfo creator)
    {
        if (creator is not { IsCreator: true, Visibility: VisibilityModifier.Secret, ReturnType: { Name: "Char" } made } ||
            call.Arguments is not [var codepoint] ||
            (codepoint is NamedArgumentExpression named ? named.Value : codepoint).ResolvedType is not
                RecordTypeSymbol { BackendType: not null } source || NumberBitReadAllowedHere())
        {
            return false;
        }

        ReportNumberBitRead(call: call, type: made, argTypes: [source]);
        return true;
    }

    /// <summary>A type whose <c>T(x)</c> from another value reads that value's bits (RV-S655): a number type, a
    /// <c>Char</c> (the bits are taken as a codepoint, unchecked) and a <c>Bool</c> (only the lowest bit is
    /// kept, so <c>Bool(2)</c> is <c>false</c>).</summary>
    private bool IsBitReadGuardedType(TypeSymbol type)
    {
        return IsNumberType(type: type) || type.Name is "Char" or "Bool";
    }

    /// <summary>
    /// Whether a number may be built from another value's bits here (<c>U8(x)</c> keeping the low eight bits of an
    /// <c>S64</c>, <c>B64(bits)</c> reading a <c>U64</c> as a float): in a library file, in a body the builder
    /// writes, and in a <c>danger</c> block. In a program file it changes the number without a word, so it is a
    /// build error there.
    /// </summary>
    private bool NumberBitReadAllowedHere()
    {
        return _isInCompilerGeneratedBody || InDangerBlock || string.IsNullOrEmpty(value: _currentFilePath) ||
               _currentFilePath.StartsWith(value: '<') || IsStdlibFile(filePath: _currentFilePath);
    }

    /// <summary>
    /// Reports a number built from one value with <c>T(x)</c> in a program file (RV-S655). That construction reads
    /// the value's bits as the new type, so the number changes (<c>U8(300)</c> is 44, <c>Decimal(2)</c> is not 2).
    /// The message points to the spelling that keeps the number: a literal written where the type is expected, or
    /// the conversion <c>x.to[T]()</c>, which fails when the value does not fit.
    /// </summary>
    private void ReportNumberBitRead(CallExpression call, TypeSymbol type, List<TypeSymbol> argTypes)
    {
        Expression value = call.Arguments[index: 0] is NamedArgumentExpression named ? named.Value : call.Arguments[index: 0];
        TypeSymbol? source = argTypes is [{ Category: not TypeCategory.Error } only] ? only : null;
        if (IsNumberType(type: type))
        {
            NumberBitReadSeen?.Invoke(arg1: call, arg2: type, arg3: argTypes is [{ } seen] ? seen : null);
        }

        ReportError(code: SemanticDiagnosticCode.NumberBuiltFromBits,
            message: BitReadMessage(written: type.BareName, type: type, value: value, source: source,
                instance: null, at: call.Location),
            location: call.Location);
    }

    /// <summary>
    /// The RV-S655 message for <c>written(value)</c> building a <paramref name="type"/> from a value of
    /// <paramref name="source"/>: what the bits become and the spelling that keeps the value. <paramref name="written"/>
    /// is the type as the call names it (<c>T</c> in a generic routine), <paramref name="instance"/> the
    /// monomorphized routine the check is about (<c>make[U8]</c>), or null for a call checked as written.
    /// </summary>
    private string BitReadMessage(string written, TypeSymbol type, Expression value, TypeSymbol? source,
        string? instance, SourceLocation at)
    {
        string name = type.BareName;
        string from = source != null ? $"{Article.For(name: source.Name)} '{source.Name}'" : "its value";
        string call = $"'{written}({WrittenArgumentText(value: value)})'";
        string where = instance != null ? $" in '{instance}'" : "";
        string receiver = ConversionReceiverText(value: value);
        switch (name)
        {
            case "Char":
            {
                // A Mielia program makes a character from an `Int`, a Revare program from a `U32`.
                string codepointType = DiagnosticLanguage.OfFile(fileName: at.FileName) == Language.Mielia
                    ? "Int"
                    : "U32";
                string codepoint = source?.Name == codepointType ? receiver : $"{receiver}.to[{codepointType}]()";
                string fix = value is LiteralExpression
                    ? "Write the character itself ('A'), or make it with 'Char.from_codepoint(n: ...)', which fails " +
                      "when the number is not a Unicode scalar."
                    : $"Make the character with 'Char.from_codepoint(n: {codepoint})', which fails when the number " +
                      "is not a Unicode scalar.";
                return $"{call}{where} reads the bits of {from} as a 'Char' and does not check that they are a " +
                       $"character's codepoint, so the result can be another character or no character at all. {fix}";
            }
            case "Bool":
            {
                string fix = value is LiteralExpression
                    ? "Write 'true' or 'false'."
                    : $"Compare the value instead: '{receiver} != 0'.";
                return $"{call}{where} keeps only the lowest bit of {from}, so a value like 2 gives 'false'. {fix}";
            }
        }

        string conversion = instance != null
            ? $"'{receiver}.to[{written}]()'"
            : $"'{receiver}.to[{name}]()'";
        string numberFix = (instance == null ? NumberLiteralFix(type: type, value: value) : null) ??
                           $"Convert the value with {conversion}, which keeps the number and fails when it does not " +
                           $"fit {Article.For(name: name)} '{name}'.";
        string built = instance != null ? $" as the '{name}' it is there" : $" as {Article.For(name: name)} '{name}'";
        return $"{call}{where} reads the bits of {from}{built} and does not convert the number, so the result can " +
               $"be a different number. {numberFix}";
    }

    /// <summary>
    /// RV-S655 for one monomorphized copy of a generic routine a program wrote. A <c>T(x)</c> there is checked when
    /// the routine is analyzed, where <c>T</c> is no number type yet, so a copy whose <c>T</c> is a number, a
    /// <c>Char</c> or a <c>Bool</c> built from a value of another type (<c>make[U8](x: 300)</c> gives 44) is
    /// reported here, naming the copy and pointing to <c>x.to[T]()</c>. <paramref name="definition"/> is the body as
    /// written, <paramref name="body"/> the copy: only a construction whose type or value the definition left to
    /// a type parameter is checked (any other one was checked as written), outside <c>danger</c>.
    /// </summary>
    internal void CheckBitReadsInInstance(RoutineInfo instance, Statement definition, Statement body)
    {
        string file = definition.Location.FileName ?? "";
        if (file.Length == 0 || file.StartsWith(value: '<') || IsStdlibFile(filePath: file))
        {
            return;
        }

        // The constructions the definition left to a type parameter, by where they are written, with the name the
        // call gives the type.
        var generic = new Dictionary<SourceLocation, string>();
        AstWalker.WalkExpressions(root: definition, visit: e =>
        {
            if (e is CallExpression { Callee: IdentifierExpression callee, Arguments: [var only] } call &&
                only is not NamedArgumentExpression &&
                (call.ConstructedType is GenericParameterTypeSymbol || only.ResolvedType is GenericParameterTypeSymbol))
            {
                generic[key: call.Location] = callee.Name;
            }
        });
        if (generic.Count == 0)
        {
            return;
        }

        string use = InstanceText(routine: instance);
        var reported = new HashSet<SourceLocation>();
        CheckBitReadsOutsideDanger(node: body, generic: generic, reported: reported, use: use);
    }

    /// <summary>Walks <paramref name="node"/> for <see cref="CheckBitReadsInInstance"/>, leaving <c>danger</c>
    /// blocks out.</summary>
    private void CheckBitReadsOutsideDanger(Statement node, Dictionary<SourceLocation, string> generic,
        HashSet<SourceLocation> reported, string use)
    {
        AstWalker.Walk(root: node, visit: n =>
        {
            if (n is not CallExpression { Arguments: [var only] } call || only is NamedArgumentExpression ||
                !generic.TryGetValue(key: call.Location, value: out string? written) ||
                (call.ConstructedType ?? call.ResolvedType) is not RecordTypeSymbol { BackendType: not null } built ||
                !IsBitReadGuardedType(type: built) ||
                only.ResolvedType is not RecordTypeSymbol { BackendType: not null } source ||
                source.FullName == built.FullName || IsInsideDanger(root: node, target: call) ||
                !reported.Add(item: call.Location))
            {
                return;
            }

            ReportError(code: SemanticDiagnosticCode.NumberBuiltFromBits,
                message: BitReadMessage(written: written, type: built, value: only, source: source, instance: use,
                    at: call.Location),
                location: call.Location);
        });
    }

    /// <summary>Whether <paramref name="target"/> sits inside a <c>danger</c> block of <paramref name="root"/>.</summary>
    private static bool IsInsideDanger(Statement root, Expression target)
    {
        bool inside = false;
        AstWalker.Walk(root: root, visit: n =>
        {
            if (!inside && n is DangerStatement danger)
            {
                AstWalker.WalkExpressions(root: danger.Body, visit: e => inside |= ReferenceEquals(objA: e, objB: target));
            }
        });
        return inside;
    }

    /// <summary>A monomorphized routine as a message names it: <c>make[U8]</c>, <c>Box[U8].get</c>.</summary>
    private static string InstanceText(RoutineInfo routine)
    {
        static string TypeText(TypeSymbol type)
        {
            return type.TypeArguments is { Count: > 0 } arguments
                ? $"{type.BareName}[{string.Join(separator: ", ", values: arguments.Select(selector: TypeText))}]"
                : type.BareName;
        }

        string name = routine.TypeArguments is { Count: > 0 } typeArguments
            ? $"{routine.Name}[{string.Join(separator: ", ", values: typeArguments.Select(selector: TypeText))}]"
            : routine.Name;
        return routine.OwnerType is { } owner ? $"{TypeText(type: owner)}.{name}" : name;
    }

    /// <summary>
    /// How to write a number literal given to <c>T(...)</c> as a <c>T</c>: in a declaration of that type, where the
    /// builder checks that it fits. Null when the value is not a literal.
    /// </summary>
    private string? NumberLiteralFix(TypeSymbol type, Expression value)
    {
        LiteralExpression? written = value switch
        {
            LiteralExpression lit => lit,
            UnaryExpression { Operator: UnaryOperator.Minus, Operand: LiteralExpression lit } => lit,
            _ => null
        };
        if (written == null)
        {
            return null;
        }

        string name = type.BareName;
        string an = Article.For(name: name);
        string text = (value is UnaryExpression ? "-" : "") + written.Value;
        bool fraction = written.LiteralType is TokenType.UndecidedDecimal or
            (>= TokenType.B16Literal and <= TokenType.DecimalLiteral);
        if (fraction && IsIntegerType(type: type))
        {
            return $"{Article.Capital(name: name)} '{name}' holds whole numbers: write one where {an} '{name}' is " +
                   $"expected ('var n: {name} = 1'), or convert a computed value with '.to[{name}]()'.";
        }

        if (text.StartsWith(value: '-') && name.StartsWith(value: 'U'))
        {
            return $"{Article.Capital(name: name)} '{name}' holds no negative numbers: write the number you mean " +
                   $"where {an} '{name}' is expected ('var n: {name} = {name}_MAX' for all bits set).";
        }

        return $"Write the number where {an} '{name}' is expected, and the builder checks that it fits: " +
               $"'var n: {name} = {text}'.";
    }

    /// <summary>The argument of a <c>T(x)</c> as the message shows it: a name or a number as written, anything else
    /// as <c>...</c>.</summary>
    private static string WrittenArgumentText(Expression value)
    {
        return value switch
        {
            IdentifierExpression id => id.Name,
            LiteralExpression lit => $"{lit.Value}",
            UnaryExpression { Operator: UnaryOperator.Minus, Operand: LiteralExpression lit } => $"-{lit.Value}",
            _ => "..."
        };
    }

    /// <summary>The receiver text of the suggested <c>.to[T]()</c>: a name as written, anything else in
    /// parentheses.</summary>
    private static string ConversionReceiverText(Expression value)
    {
        return value switch
        {
            IdentifierExpression id => id.Name,
            MemberExpression { Object: IdentifierExpression owner } member => $"{owner.Name}.{member.MemberName}",
            _ => "(value)"
        };
    }

    /// <summary>True when a primitive's construction reads another primitive's bits (`S64(x)` with `x` a `U64`):
    /// one unnamed argument of a type the backend represents.</summary>
    private static bool IsRepresentationChange(CallExpression call)
    {
        return call.Arguments is [{ } value] && value is not NamedArgumentExpression &&
               value.ResolvedType is RecordTypeSymbol { BackendType: not null } or null;
    }

    /// <summary>The source text of an argument as the program wrote it, for a message.</summary>
    private static string Unnamed(Expression argument)
    {
        return argument switch
        {
            NamedArgumentExpression named => Unnamed(argument: named.Value),
            IdentifierExpression id => id.Name,
            _ => "value"
        };
    }

    /// <summary>
    /// A construction no creator takes, naming an argument after no member variable of the type
    /// (`InvalidValueError(message: m)` where the member variables are `input` and `target`): reports each
    /// such name (RV-S505), since the memberwise construction cannot bind it either. A name that is a member
    /// variable must carry a value that member variable can hold.
    /// </summary>
    /// <returns>Whether a name was reported as unknown.</returns>
    private bool ReportUnknownMemberVariableArguments(CallExpression call, TypeSymbol type)
    {
        List<MemberVariableInfo>? fields = type switch
        {
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (fields is not { Count: > 0 })
        {
            return false;
        }

        bool reported = false;

        // A generic definition (`Watched(from: s)`, no type arguments written) may still be built by a creator the
        // lookup by argument types could not match against its unbound parameters, so a name only counts as unknown
        // when no creator has a parameter of that name either.
        HashSet<string>? creatorParameterNames = null;
        if (type.IsGenericDefinition)
        {
            var creators = new List<RoutineInfo>();
            _registry.CollectCreatorCandidates(type: type, candidates: creators);
            creatorParameterNames = creators.SelectMany(selector: c => c.Parameters)
                                            .Select(selector: p => p.Name)
                                            .ToHashSet(comparer: StringComparer.Ordinal);
        }

        foreach (NamedArgumentExpression named in call.Arguments.OfType<NamedArgumentExpression>())
        {
            if (creatorParameterNames != null)
            {
                if (fields.All(predicate: f => f.Name != named.Name) && !creatorParameterNames.Contains(item: named.Name))
                {
                    ReportUnknownMemberVariableArgument(named: named, type: type, fields: fields);
                    reported = true;
                }

                continue;
            }

            if (fields.FirstOrDefault(predicate: f => f.Name == named.Name) is { } field)
            {
                // No creator took the arguments, so this is the memberwise construction: each value must be one
                // its member variable can hold (an `Int` is not a `Real`).
                TypeSymbol fieldType = type is { IsGenericResolution: true, TypeArguments: not null }
                    ? SubstituteTypeParameters(type: field.Type, genericType: type)
                    : field.Type;
                if (named.Value.ResolvedType is { Category: not TypeCategory.Error } valueType &&
                    fieldType.Category != TypeCategory.Error && !MentionsGenericParameter(type: fieldType) &&
                    !IsAssignableTo(source: valueType, target: fieldType))
                {
                    ReportError(code: SemanticDiagnosticCode.MemberVariableTypeMismatch,
                        message: $"The value you give '{named.Name}' has type '{valueType.Name}', but the member " +
                                 $"variable '{named.Name}' of '{type.Name}' holds type '{fieldType.Name}', and no " +
                                 $"creator of '{type.Name}' takes these arguments. Give it a value of type " +
                                 $"'{fieldType.Name}'.",
                        location: named.Value.Location);
                }

                continue;
            }

            ReportUnknownMemberVariableArgument(named: named, type: type, fields: fields);
            reported = true;
        }

        return reported;
    }

    private void ReportUnknownMemberVariableArgument(NamedArgumentExpression named, TypeSymbol type,
        List<MemberVariableInfo> fields)
    {
        // Member variables this module may not set are not named: the program cannot build the type from them.
        bool sameModule = _isInCompilerGeneratedBody || IsAccessingFromSameModule(memberModule: type.Module);
        List<string> settable = fields.Where(predicate: f => sameModule ||
                                                             f.Visibility is not (VisibilityModifier.Secret or
                                                                 VisibilityModifier.Posted))
                                      .Select(selector: f => $"'{f.Name}'")
                                      .ToList();
        string known = settable.Count > 0
            ? $" Its member variables are {string.Join(separator: ", ", values: settable)}."
            : "";
        ReportError(code: SemanticDiagnosticCode.UnknownNamedArgument,
            message: $"You name the argument '{named.Name}', but '{type.Name}' has no member variable or " +
                     $"creator parameter called that.{known}",
            location: named.Location);
    }

    /// <summary>
    /// Analyzes each argument of a named-type construction call (<c>Type(args…)</c>), supplying
    /// the matching field type as the contextual expected type for literal adaptation and generic
    /// binding. Returns the list of analyzed argument types.
    /// </summary>
    /// <summary>Whether a bare literal of <paramref name="literal"/>'s kind can take <paramref name="type"/>: an
    /// integer literal any integer type, a float literal any float type, a text literal <c>Text</c>.</summary>
    private bool LiteralCanBe(LiteralExpression literal, TypeSymbol type)
    {
        return literal.LiteralType switch
        {
            TokenType.IntegerLiteral or TokenType.UndecidedInteger => IsIntegerType(type: type),
            TokenType.DecimalLiteral or TokenType.UndecidedDecimal => IsFloatType(type: type),
            TokenType.TextLiteral => type.Name == "Text",
            _ => false
        };
    }

    private List<TypeSymbol> AnalyzeNamedTypeConstructionArgs(CallExpression call, TypeSymbol type)
    {
        // Analyze all arguments once before branching. Variant construction auto-wraps
        // the argument into the variant, so its contextual type is the variant itself
        // (lets a bare `none` argument resolve to the variant's None arm).
        TypeSymbol? variantArgContext = type is VariantTypeSymbol ? type : null;
        // Both entity AND record targets do inline field-init construction here — gating on
        // EntityTypeSymbol alone left a RECORD constructor's arg with a null expected type, so
        // a bare `1` reset to the Mielia `Int` default (this is the SECOND, final ctor
        // block: it re-analyzes and would clobber the first block's conformance → the record
        // literal ended up Int → codegen `Int`-into-`i64` / pruned from_literal).
        List<MemberVariableInfo>? ctorMemberVariables = type switch
        {
            EntityTypeSymbol entityCtorType => entityCtorType.MemberVariables,
            RecordTypeSymbol recordCtorType => recordCtorType.MemberVariables,
            _ => null
        };
        var argTypes = new List<TypeSymbol>();
        int ctorPosIdx = 0;
        foreach (Expression arg in call.Arguments)
        {
            TypeSymbol? argExpected = variantArgContext;
            if (argExpected == null && ctorMemberVariables != null)
            {
                MemberVariableInfo? field = ResolveCtorField(arg: arg,
                    posIdx: ctorPosIdx,
                    ctorMemberVariables: ctorMemberVariables);
                argExpected = field?.Type;
                if (argExpected != null && type is
                        { IsGenericResolution: true, TypeArguments: not null })
                {
                    argExpected = SubstituteTypeParameters(type: argExpected, genericType: type);
                }
            }

            // A bare literal named for a creator's parameter and no member variable (`Suit(from: 2)` for the choice's
            // `create(from: S32)`, beside `create(from: Text)`) takes the type of the one parameter of that name a
            // literal of its kind can be: an integer literal an integer type, a text literal `Text`.
            if (argExpected == null && arg is NamedArgumentExpression { Name: { } parameterName, Value: LiteralExpression literal })
            {
                List<TypeSymbol> parameterTypes = _registry.GetMemberRoutinesForType(type: type)
                                                           .Where(predicate: r => r.IsCreator)
                                                           .SelectMany(selector: r => r.Parameters)
                                                           .Where(predicate: p => p.Name == parameterName &&
                                                                                  LiteralCanBe(literal: literal, type: p.Type))
                                                           .Select(selector: p => p.Type)
                                                           .DistinctBy(keySelector: t => t.FullName)
                                                           .ToList();
                if (parameterTypes is [{ } agreed])
                {
                    argExpected = agreed;
                }
            }

            argTypes.Add(item: AnalyzeExpression(expression: arg, expectedType: argExpected));
            ctorPosIdx++;
        }

        return argTypes;
    }

    /// <summary>
    /// A type construction fills its member variables in order from the arguments without a label. A bare name of
    /// another member variable in a place that is not its own (<c>Point(y, x)</c>) needs a label: RV-S510.
    /// </summary>
    private void ValidateConstructorArgumentNaming(CallExpression call, IdentifierExpression id,
        TypeSymbol type)
    {
        List<MemberVariableInfo>? fields = type switch
        {
            EntityTypeSymbol e => e.MemberVariables,
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (fields == null)
        {
            return;
        }

        for (int i = 0; i < call.Arguments.Count && i < fields.Count; i++)
        {
            if (call.Arguments[index: i] is IdentifierExpression arg && arg.Name != fields[index: i].Name &&
                fields.Any(predicate: f => f.Name == arg.Name))
            {
                ReportError(code: SemanticDiagnosticCode.NamedArgumentRequired,
                    message: $"'{arg.Name}' is the name of another member variable of '{id.Name}', and this argument sits " +
                             $"in the place of '{fields[index: i].Name}': label it so the call says which it is, " +
                             $"{fields[index: i].Name}: {arg.Name}.",
                    location: arg.Location);
            }

            if (call.Arguments[index: i] is NamedArgumentExpression)
            {
                break;
            }
        }
    }

    /// <summary>
    /// A bare call found a routine of an imported module by its name alone. When that module has no routine of the
    /// name that takes the call's arguments (their count and names) and exactly one other imported module does, the
    /// call means that module's routine.
    /// </summary>
    private RoutineInfo? PreferImportedRoutineThatFits(CallExpression call, string callName, RoutineInfo? routine)
    {
        if (routine is not { IsForeign: false, Module: { } home } || callName.Contains(value: '.') ||
            home == _currentModuleName)
        {
            return routine;
        }

        bool Fits(RoutineInfo r)
        {
            int count = call.Arguments.Count;
            if (r.IsVariadic)
            {
                return true;
            }

            if (count > r.Parameters.Count || r.Parameters.Skip(count: count).Any(predicate: p => !p.HasDefaultValue))
            {
                return false;
            }

            return call.Arguments.OfType<NamedArgumentExpression>()
                       .All(predicate: a => r.Parameters.Any(predicate: p => p.Name == a.Name));
        }

        // The routine found first stays when it takes the call. Otherwise another routine of its module with that
        // name that does is the one meant (a generic `call(target:, name:, args:)` found before `call(info:, args:)`).
        if (Fits(r: routine))
        {
            return routine;
        }

        if (_registry.FreeRoutinesWithBaseName(baseName: $"{home}.{callName}").FirstOrDefault(predicate: Fits) is { } homeFit)
        {
            return homeFit;
        }

        List<RoutineInfo> fitting = _importedModules
                                   .Where(predicate: ns => ns != home && !IsNarrowedOut(module: ns, name: callName))
                                   .Select(selector: ns => _registry.FreeRoutinesWithBaseName(baseName: $"{ns}.{callName}")
                                                                    .FirstOrDefault(predicate: r => !r.IsForeign && Fits(r: r)))
                                   .OfType<RoutineInfo>()
                                   .ToList();
        return fitting is [var only]
            ? only
            : routine;
    }

    /// <summary>
    /// A bare call to a routine of an imported module, when another imported module has a routine of the same name,
    /// could mean either: the module goes in front (`Prices.label(...)`). Reports RV-S513 instead of picking one and returns true. The
    /// current module's own routine is not ambiguous: it comes first.
    /// </summary>
    private bool CheckAmbiguousImportedRoutine(CallExpression call, IdentifierExpression id, RoutineInfo routine)
    {
        if (call.IsSynthesizedLowering || id.Name.Contains(value: '.') || routine.IsForeign ||
            routine.IsSynthesized || routine.Module is not { } home || home == _currentModuleName)
        {
            return false;
        }

        List<string> others = _importedModules
                             .Where(predicate: ns => ns != home && ns != _currentModuleName &&
                                                     !IsNarrowedOut(module: ns, name: routine.Name))
                             .Where(predicate: ns => _registry.FreeRoutinesWithBaseName(baseName: $"{ns}.{routine.Name}")
                                                              .Any(predicate: r => !r.IsForeign))
                             .Order(comparer: StringComparer.Ordinal)
                             .ToList();
        if (others.Count == 0)
        {
            return false;
        }

        // Sorted, and the example names the first module in that order: the message does not depend on which
        // import came first.
        List<string> modulePaths = others.Prepend(element: home)
                                         .Order(comparer: StringComparer.Ordinal)
                                         .ToList();
        List<string> all = modulePaths.Select(selector: m => $"'{m}'").ToList();
        string modules = string.Join(separator: ", ", values: all.SkipLast(count: 1)) + " and " + all[^1];
        string first = modulePaths[0];
        string leaf = first[(first.LastIndexOfAny(anyOf: ['/', '.']) + 1)..];
        ReportError(code: SemanticDiagnosticCode.AmbiguousModuleQualifiedCall,
            message: $"'{routine.Name}' is in {modules}, and this file imports each of them, so a bare " +
                     $"'{routine.Name}(...)' could mean {(all.Count == 2 ? "either" : "any of them")}. Put the module in front, as in " +
                     $"'{leaf}.{routine.Name}(...)'.",
            location: call.Location);
        return true;
    }

    private TypeSymbol? AnalyzeResolvedFreeRoutine(CallExpression call, IdentifierExpression id,
        RoutineInfo? routine)
    {
        if (routine == null)
        {
            return null;
        }

        // Realm gate: a foreign routine (C extern / LLVM intrinsic) must be called via its
        // `C::`/`LLVM::` qualifier, and a `C::`/`LLVM::` qualifier must name a matching realm.
        CheckCallRealm(callee: id, routine: routine, location: call.Location);

        if (CheckUnresolvableGenericRoutine(call: call, routine: routine))
        {
            return ErrorTypeSymbol.Instance;
        }

        call.ResolvedRoutine = routine;
        call.LoweringKind = ClassifyStandaloneRoutineCall(routine: routine);

        // Standalone BuilderQuery routines are plain `module BuilderQuery` members now:
        // normal import scoping gates them (no import → UnknownIdentifier), so no bespoke
        // import-required diagnostic here. (Per-type reflection routines keep their gate.)

        TrackFailableMemberRoutineCall(memberRoutine: routine, location: call.Location);

        ValidateRoutineAccess(routine: routine,
            accessLocation: call.Location,
            isCompilerSynthesized: call.IsSynthesizedLowering);

        AnalyzeCallArguments(routine: routine, arguments: call.Arguments, location: call.Location);
        ValidateExclusiveTokenUniqueness(arguments: call.Arguments, location: call.Location);
        if (ReportsCharFromCodepointBits(call: call, creator: routine))
        {
            return ErrorTypeSymbol.Instance;
        }

        TypeSymbol returnType = routine.ReturnType ??
                                _registry.LookupType(name: NoneTypeName) ??
                                ErrorTypeSymbol.Instance;
        call.IsInFlight = routine.IsInFlightReturn;

        return returnType;
    }

    /// <summary>
    /// Returns true (and reports RV-S161) when a generic routine could not be instantiated:
    /// no explicit type args were supplied, arity matches, but inference left a type parameter
    /// unbound (e.g. a return-only <c>To</c> with no expected-type context).
    /// </summary>
    private bool CheckUnresolvableGenericRoutine(CallExpression call, RoutineInfo routine)
    {
        // Inference guard: if the routine is STILL a generic definition here — no explicit
        // `[...]` args and matching arity, yet none of the inference/overload passes above
        // instantiated it — then some type parameter (e.g. a return-only `To` with no
        // expected-type context) could not be bound. Report cleanly instead of letting a
        // call whose return type is an abstract type parameter reach codegen and crash.
        if (routine is not { IsGenericDefinition: true } ||
            call.TypeArguments is { Count: > 0 } ||
            call.Arguments.Count != routine.Parameters.Count)
        {
            return false;
        }

        // An argument with no type yet (a buildtime splice like `me.$nameof(m)`, typed when the template is
        // instantiated, or an argument that already failed) leaves the inference to the instance: reporting here
        // would only repeat that.
        if (call.Arguments.Any(predicate: a =>
                (a is NamedArgumentExpression named ? named.Value : a).ResolvedType is ErrorTypeSymbol))
        {
            return false;
        }

        // A type parameter only the result names comes from where the result goes (`ask()` where an S64 goes).
        if (ResultOnlyTypeParameter(routine: routine, ownerParameters: []) is { } resultOnly)
        {
            ReportError(code: SemanticDiagnosticCode.CannotInferTypeArgument,
                message: ResultTypeArgumentUnknownMessage(call: call,
                    name: call.Callee is IdentifierExpression calleeName ? calleeName.Name : routine.Name,
                    typeParameter: resultOnly, isMember: false),
                location: call.Location);
            return true;
        }

        string genericNames = string.Join(separator: ", ",
            values: routine.GenericParameters ?? []);
        ReportError(code: SemanticDiagnosticCode.CannotInferTypeArgument,
            message:
            $"Cannot infer type argument(s) [{genericNames}] for generic routine " +
            $"'{routine.BaseName}' from this call. Specify them explicitly, e.g. " +
            $"{routine.BaseName}[{genericNames}](...).",
            location: call.Location);
        return true;
    }
}
