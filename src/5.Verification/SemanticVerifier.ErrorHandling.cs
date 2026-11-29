using Builder.Diagnostics;
using SyntaxTree;
using TypeModel.Symbols;
using TypeModel.Types;
using System.Text;
using Builder.Instantiation;

namespace Builder.Verification;

/// <summary>
/// Phase 5: Error handling variant support.
///
/// Revare/Mielia error handling model:
/// - Recovering forms are named by base routine and kind (try, check), never by a suffix
/// - throw statement: signals a failure with an error value
/// - absent statement: signals "not found" without error
///
/// Variant generation rules:
/// - Only absent: try (returns T? -> None on absent)
/// - Only throw: try (returns T? -> None on throw) + check (returns Check&lt;T&gt;)
///
/// The actual variant generation is delegated to <see cref="ErrorHandlingVariantPass"/>
/// which runs in Phase 6 (global desugaring) after body analysis populates <c>_routineBodies</c>.
/// </summary>
public sealed partial class SemanticVerifier
{
    #region Phase 5: Error Handling Body Collection

    /// <summary>
    /// Storage for routine bodies needed during variant generation.
    /// Maps RoutineInfo.RegistryKey to its body statement.
    /// Populated during body analysis; consumed by ErrorHandlingVariantPass in Phase 6.
    /// </summary>
    private readonly Dictionary<string, Statement> _routineBodies = new();

    /// <summary>
    /// Stores a routine body for later variant generation.
    /// Called during Phase 4 body analysis.
    /// </summary>
    /// <param name="routine">The routine whose body is being stored.</param>
    /// <param name="body">The routine's body statement.</param>
    private void StoreRoutineBody(RoutineInfo routine, Statement body)
    {
        _routineBodies[key: routine.RegistryKey] = body;
        StoreKindBody(routine: routine, body: body);
    }

    /// <summary>
    /// The bodies of routines written once per kind of type, by recovery key (<see cref="TypeRegistry.RecoveryBaseKey"/>):
    /// such routines share one registry key, so <see cref="_routineBodies"/> holds one of their bodies only.
    /// </summary>
    private readonly Dictionary<string, Statement> _kindRoutineBodies = new(comparer: StringComparer.Ordinal);

    private void StoreKindBody(RoutineInfo routine, Statement body)
    {
        if (Builder.Declaration.TypeRegistry.IsKindVariant(routine: routine) && _registry.HasKindVariants(routine: routine))
        {
            _kindRoutineBodies[key: _registry.RecoveryBaseKey(routine: routine)] = body;
        }
    }

    /// <summary>
    /// Phase 6 pre-pass: Pre-register error handling variant stubs for user-defined failable routines.
    /// Called before Phase 5 body analysis so that try/check/lookup variants are in scope
    /// when user code calls them from within the same module.
    /// Uses AST-level throw detection -> no full semantic analysis required.
    /// </summary>
    internal void PreRegisterUserVariants(Program program)
    {
        // A user routine that is not failable is recovered through its own variant when it can fail beneath
        // its call (see _recoverableUserBodies).
        _registry.MayFailBeneath = MayFailBeneathForRecovery;
        _registry.RecordRecoverableBody = RecordRecoverableBody;
        var generator = new ErrorHandlingGenerator(registry: _registry);
        string? currentModule = GetCurrentModuleName();

        foreach (ISyntaxTreeNode node in program.Declarations)
        {
            // Failability is inferred from the body when the `!` marker is absent (`foo` and `foo!` are the
            // SAME routine — failability is never a factor in identity/lookup). Pre-register variants for any
            // routine that is `!`-marked OR whose body directly `throw`/`absent`s, so its recovery variants
            // exist for a `try`/`check` call resolving during Phase-5. (Purely-propagated failability
            // — no direct throw — is still finalized by the Phase-7 fixpoint.)
            if (node is not RoutineDeclaration routineDecl || routineDecl.Body == null)
            {
                continue;
            }

            if (!(routineDecl.IsFailable || ErrorHandlingGenerator.BodyHasThrowOrAbsent(body: routineDecl.Body)))
            {
                RecordRecoverableUserBody(decl: routineDecl, module: currentModule);
                continue;
            }

            PreRegisterVariantsForDeclaration(generator: generator,
                decl: routineDecl,
                module: currentModule);
            // A user failable routine gets every recovery variant (see _everyKindBases). Keyed by where it
            // is declared, which holds for the info a later stage re-creates too.
            if (routineDecl.ResolvedInfo is { } declared && DeclarationKey(routine: declared) is { } key)
            {
                _everyKindBases.Add(item: key);
            }
        }
    }

    /// <summary>
    /// Resolves a failable routine declaration and registers its <c>try</c>/<c>check</c>
    /// variant stubs (checking each for a reserved-prefix collision). Shared by
    /// <see cref="PreRegisterUserVariants"/> and <see cref="PreRegisterStdlibVariants"/>. A routine with
    /// direct <c>throw</c> gets precise variants; a propagated-failability routine gets
    /// pessimistic try+lookup stubs so call sites resolve during SA. Skips non-failable or
    /// <c>crash_only</c> routines and generation errors.
    /// </summary>
    private void PreRegisterVariantsForDeclaration(ErrorHandlingGenerator generator,
        RoutineDeclaration decl, string? module)
    {
        // AST scan: routines with direct throw get precise variants.
        // Routines without any (propagated-failability via called `!` routines) get
        // pessimistic try+lookup stubs so callsites can resolve them during SA.
        bool hasDirect = ErrorHandlingGenerator.BodyHasThrowOrAbsent(body: decl.Body);

        RoutineInfo? routineInfo =
            ResolveRoutineInfoForDeclaration(decl: decl, moduleName: module);
        if (routineInfo == null)
        {
            return;
        }

        // Infer failability from a direct throw when the `!` marker is absent — `foo` ≡ `foo!`, so the
        // routine IS failable and must carry recovery infrastructure regardless of the surface marker. (A
        // routine with neither `!` nor a direct throw is left to the Phase-7 propagation fixpoint.)
        if (!routineInfo.IsFailable)
        {
            if (!hasDirect)
            {
                return;
            }

            routineInfo.IsFailable = true;
        }

        if (routineInfo.Annotations.Contains(item: "crash_only"))
        {
            return;
        }

        // Record the base routine's body for ON-DEMAND variant synthesis: the first `try`/`check`
        // of it (TypeRegistry.LookupRecoveryVariant) generates its variants from this body
        // (EnsureRecoveryVariantsForBase). Keyed by the base's recovery key (a routine written once per kind of
        // type keeps one body per kind).
        _registry.DeferredVariantBases[key: _registry.RecoveryBaseKey(routine: routineInfo)] =
            (routineInfo, decl.Body, !hasDirect);

        // ITERATOR `emit` stays EAGER and is owned END-TO-END by the existing pipeline (a `for` loop steps
        // with `try it.emit()`; Phase-8 monomorphization path-2 generates each composed emitter's try-variant
        // BODY). The on-demand hook deliberately SKIPS `emit`: a stub-only on-demand variant would have no body
        // and be pruned (over-prune), and on the warm path — where PreRegisterStdlibVariants is skipped — the
        // generic-def emit variants are RESTORED from the snapshot, so resolution + path-2 monomorphization
        // proceed without the hook. `emit` is a bounded set; the COMBINATORIAL failable surface (every `foo!`
        // → its try/check/lookup variants) is what stays lazy.
        if (routineInfo.Name != "emit")
        {
            return;
        }

        ErrorHandlingResult result = generator.GenerateVariants(routine: routineInfo,
            body: decl.Body,
            pessimistic: !hasDirect,
            withCheck: true);
        if (result.Error != null)
        {
            return;
        }

        foreach (GeneratedVariant variant in result.Variants)
        {
            _registry.RegisterRoutine(routine: variant.Routine);
        }
    }

    // The deferred-variant index itself lives on the registry (TypeRegistry.DeferredVariantBases) so it
    // rides the stdlib snapshot — a snapshot-restored build skips pre-registration, so the index must be
    // captured/restored to keep on-demand synthesis working.

    /// <summary>Base RegistryKeys whose variants have already been synthesized+registered on demand
    /// (memoization — a base's variants are generated once regardless of how many call sites hit it).
    /// Per-run state (not captured): a fresh verifier re-derives it as calls arrive.</summary>
    private readonly HashSet<string> _synthesizedVariantBases = new();

    /// <summary>
    /// <c>TypeRegistry.EnsureRecoveryVariants</c>: generates and registers the recovery variants of
    /// <paramref name="baseRoutine"/> the first time one of them is needed. A failable routine of a protocol
    /// has no body: it gets a body-less <c>try</c> variant, which monomorphization replaces with the
    /// implementer's own. The iterator <c>emit</c> is left to its eager pipeline.
    /// </summary>
    internal bool EnsureRecoveryVariantsForBase(RoutineInfo baseRoutine)
    {
        // A wrapper forwarder (`Viewing[T].getitem`) recovers through its inner routine's variants.
        if (baseRoutine is { WrapperForwarderInnerMemberRoutine: not null, Recovery: null })
        {
            return GetOrCreateWrapperForwardingPass().SynthesizeRecoveryVariants(forwarder: baseRoutine);
        }

        if (!baseRoutine.IsFailable && !baseRoutine.HasThrow &&
            RecoverableUserBody(routine: baseRoutine) is { } recoverable)
        {
            // A concrete instance of a generic routine takes its definition's variants, substituted (the
            // registry asks for the definition's next).
            return !(baseRoutine.GenericDefinition is { } definition &&
                     !ReferenceEquals(objA: definition, objB: baseRoutine)) &&
                   EnsureVariantsForRecoverableBody(routine: baseRoutine, body: recoverable);
        }

        // A protocol's routine, or a protocol's requirement reached through a type parameter it binds (`T(from: x)`
        // under `needs T obeys Parsable`): the variant is a signature that instantiation rebinds to the
        // concrete routine's own variant.
        if (baseRoutine is { OwnerType: ProtocolTypeSymbol, IsFailable: true } or
            { OwnerType: GenericParameterTypeSymbol, IsSynthesized: true, IsFailable: true })
        {
            if (_synthesizedVariantBases.Add(item: _registry.RecoveryBaseKey(routine: baseRoutine)))
            {
                // Both keywords: under `check` the concrete routine's own error must come through, not the
                // absent-value error a `try` stub would leave.
                var generator = new ErrorHandlingGenerator(registry: _registry);
                _registry.RegisterRoutine(routine: generator.GenerateTryVariantStub(original: baseRoutine));
                _registry.RegisterRoutine(routine: generator.GenerateCheckVariantStub(original: baseRoutine));
            }

            return true;
        }

        return baseRoutine.Name != EmitRoutineName &&
               EnsureVariantsSynthesizedForBase(baseRoutine: baseRoutine);
    }

    /// <summary>The iterator step whose recovery variants are generated eagerly.</summary>
    private const string EmitRoutineName = "emit";

    /// <summary>
    /// Generates + registers the variants of a base failable routine from the deferred index, ONCE
    /// (memoized on the generic-def base key). Returns false if the base was never recorded as a deferred
    /// variant base (e.g. <c>@crash_only</c>). The index is keyed by the GENERIC-DEF base key
    /// (pre-registration ran over generic-def routines); a lookup on a monomorphized receiver returns a
    /// SUBSTITUTED base whose key differs, so fall back to the base's GenericDefinition key.
    /// </summary>
    private bool EnsureVariantsSynthesizedForBase(RoutineInfo baseRoutine)
    {
        if (!_registry.DeferredVariantBases.TryGetValue(key: _registry.RecoveryBaseKey(routine: baseRoutine),
                value: out (RoutineInfo baseRoutine, Statement body, bool pessimistic) deferred) &&
            !(_registry.BodyDefinitionOf(routine: baseRoutine) is { } baseDef &&
              _registry.DeferredVariantBases.TryGetValue(key: _registry.RecoveryBaseKey(routine: baseDef),
                  value: out deferred)))
        {
            // Not in the pre-registered index (e.g. a `Type!(from_text:)` constructor whose declaration
            // resolves under a different key than its registered `create#…` overload). Its body is still in
            // the collected routine bodies (CollectStdlibBodiesForVariantGeneration) — synthesize from there.
            // WARM (memo carries restored bodies): stdlib routine bodies are NOT collected into
            // _routineBodies and PreRegisterStdlibVariants (which fills DeferredVariantBases) is skipped —
            // so a STDLIB base reached on demand by a USER variant body has no body here. The captured
            // stdlib bodies ARE available via `_memo.WarmStdlibRoutineBodies`; use them so warm can synthesize
            // the variant exactly as cold does — else the inner rewrite fails and the user variant calls
            // the raw failable form, crashing on the recoverable path.
            // A variant's arm extraction (`sv.to![S64]()`) has the body the builder mints for it.
            // A routine written once per kind of type takes the body for its kind, from the definition it was made from.
            RoutineInfo kindBase = _registry.HasKindVariants(routine: baseRoutine)
                ? _registry.BodyDefinitionOf(routine: baseRoutine) ?? baseRoutine
                : baseRoutine;
            Statement? collectedBody = BuildVariantArmExtractorBody(extractor: baseRoutine);
            if (collectedBody == null && !ReferenceEquals(objA: kindBase, objB: baseRoutine) &&
                _kindRoutineBodies.TryGetValue(key: _registry.RecoveryBaseKey(routine: kindBase), value: out collectedBody))
            {
                baseRoutine = kindBase;
            }

            if (collectedBody == null && !_kindRoutineBodies.TryGetValue(key: _registry.RecoveryBaseKey(routine: baseRoutine),
                    value: out collectedBody) && !_routineBodies.TryGetValue(key: baseRoutine.RegistryKey,
                    value: out collectedBody) && (_memo.WarmStdlibRoutineBodies == null ||
                                                  !_memo.WarmStdlibRoutineBodies.TryGetValue(
                                                      key: baseRoutine.RegistryKey,
                                                      value: out collectedBody)))
            {
                return false;
            }

            bool hasDirect = ErrorHandlingGenerator.BodyHasThrowOrAbsent(body: collectedBody);
            deferred = (baseRoutine, collectedBody, !hasDirect);
        }

        if (_synthesizedVariantBases.Add(item: _registry.RecoveryBaseKey(routine: deferred.baseRoutine)))
        {
            var generator = new ErrorHandlingGenerator(registry: _registry);
            ErrorHandlingResult result = generator.GenerateVariants(routine: deferred.baseRoutine,
                body: deferred.body,
                pessimistic: deferred.pessimistic,
                everyKind: DeclarationKey(routine: deferred.baseRoutine) is { } declared &&
                           _everyKindBases.Contains(item: declared));
            if (result.Error == null)
            {
                foreach (GeneratedVariant variant in result.Variants)
                {
                    _registry.RegisterRoutine(routine: variant.Routine);
                }

                // ENQUEUE body generation — do NOT generate here: this runs inside the LookupMemberRoutine
                // on-demand hook (re-entry-guarded), and generating a body re-looks-up its inner variants,
                // which must re-fire the hook. So bodies are built later by DrainVariantBodyGenQueue, OUTSIDE
                // the guard, where those transitive inner lookups synthesize freely.
                _variantBodyGenQueue.Enqueue(
                    item: (deferred.baseRoutine, deferred.body, result.Variants));
            }
        }

        return true;
    }

    /// <summary>
    /// The bodies of the user's routines that are NOT failable, and of lifted lambdas, by registry key. A routine
    /// that is not failable is a wall: a failure inside it crashes there, even under <c>try</c>/<c>check</c>
    /// above its call. Only the failures of the routine values it was handed as <c>failable Callable[...]</c> pass
    /// through it, so a call of it under a keyword goes through a recovery variant built from this body that
    /// passes those on and nothing else (<see cref="RoutineValueReach"/>). A lifted lambda is the routine value
    /// itself: its own failures (a checked operator, a subscript, a call of a failable routine) are its failures.
    /// </summary>
    private readonly Dictionary<string, Statement> _recoverableUserBodies = new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// The user's failable routines, by registry key: they get every recovery variant (try, check and
    /// lookup), since a failure beneath them (a checked operator, a subscript, a user routine that fails
    /// beneath its call) may be one their own throw do not show, and each keyword must keep it.
    /// </summary>
    private readonly HashSet<string> _everyKindBases = new(comparer: StringComparer.Ordinal);

    /// <summary>Set once every user body is analyzed (the start of Phase 6): from then on
    /// <see cref="MayFailBeneathForRecovery"/> reads the analyzed bodies instead of answering for any user
    /// routine.</summary>
    private bool _recoverableBodiesAnalyzed;

    /// <summary>Memo of <see cref="MayFailBeneathForRecovery"/> once the bodies are analyzed (false while a
    /// routine is still being scanned, so a recursive routine does not loop).</summary>
    private readonly Dictionary<string, bool> _mayFailBeneath = new(comparer: StringComparer.Ordinal);

    private void RecordRecoverableUserBody(RoutineDeclaration decl, string? module)
    {
        // The info registered for the declaration itself when it has one: matching by parameter types misses a
        // Mielia routine whose entity parameter already became its Roamed handle.
        if ((decl.ResolvedInfo ?? ResolveRoutineInfoForDeclaration(decl: decl, moduleName: module)) is not { } routine ||
            routine.IsFailable || routine.Annotations.Contains(item: "crash_only") ||
            DeclarationKey(routine: routine) is not { } key)
        {
            return;
        }

        _recoverableUserBodies[key: key] = decl.Body!;
    }

    /// <summary>
    /// Where a routine was declared, as the key of the per-declaration sets above. A routine's info can be
    /// re-created after its declaration was recorded (a Mielia entity parameter becomes its Roamed handle,
    /// which changes the registry key), but it stays the routine declared there. A recovery variant shares its
    /// routine's declaration and is never one of them.
    /// </summary>
    private static string? DeclarationKey(RoutineInfo routine)
    {
        return routine is { IsRecoveryVariant: false, Location: { } at }
            ? $"{at.FileName}|{at.Line}|{at.Column}|{routine.OwnerType?.Name}.{routine.Name}"
            : null;
    }

    /// <summary>The recorded body of a user routine that is not failable (a concrete instance of a generic
    /// one finds its definition's), or else the body of a library routine that reaches a routine value
    /// (<see cref="RecoverableLibraryBody"/>), or null.</summary>
    private Statement? RecoverableUserBody(RoutineInfo routine)
    {
        return DeclarationKey(routine: routine) is { } key &&
               _recoverableUserBodies.TryGetValue(key: key, value: out Statement? body)
            ? body
            : RecoverableLibraryBody(routine: routine);
    }

    /// <summary>
    /// Records the body of a routine the builder made after analysis (a lambda lifted into a routine) as a
    /// recoverable body, like a user routine's (<c>TypeRegistry.RecordRecoverableBody</c>).
    /// </summary>
    private void RecordRecoverableBody(RoutineInfo routine, Statement body)
    {
        if (DeclarationKey(routine: routine) is { } key)
        {
            _recoverableUserBodies[key: key] = body;
        }
    }

    /// <summary>
    /// The library routines that are not failable but reach a routine value, by declaration (the bodies their
    /// recovery variants are built from), and the base routines whose variants were built from one. A library
    /// routine that calls a routine it was handed (<c>any</c>, <c>sort_by</c>), hands one on, or steps an
    /// iterator that may call one (<c>List()</c> over a <c>select</c>) passes the failure of that routine on: a
    /// call of it beneath a recovery keyword goes through its own recovery variant. Its own failures (a checked
    /// operator in its body) are not recovered: a library routine that can fail by itself is declared failable.
    /// </summary>
    private readonly Dictionary<string, Statement> _recoverableLibraryBodies = new(comparer: StringComparer.Ordinal);

    private readonly HashSet<string> _libraryVariantBases = new(comparer: StringComparer.Ordinal);

    /// <summary>The body of a library routine that is not failable and reaches a routine value (see
    /// <see cref="_recoverableLibraryBodies"/>), or null.</summary>
    private Statement? RecoverableLibraryBody(RoutineInfo routine)
    {
        if (routine.IsFailable || routine.HasThrow || routine.IsRecoveryVariant ||
            routine.Annotations.Contains(item: "crash_only") || DeclarationKey(routine: routine) is not { } key)
        {
            return null;
        }

        if (_recoverableLibraryBodies.TryGetValue(key: key, value: out Statement? known))
        {
            return known;
        }

        for (RoutineInfo? source = routine;
             source != null;
             source = ReferenceEquals(objA: source.GenericDefinition, objB: source) ? null : source.GenericDefinition)
        {
            if (LibraryBody(key: source.RegistryKey) is not { } body)
            {
                continue;
            }

            if (!RoutineValueReach.Reaches(routine: routine, body: body))
            {
                return null;
            }

            _recoverableLibraryBodies[key: key] = body;
            return body;
        }

        return null;
    }

    /// <summary>A library routine's body by registry key: collected for variant generation on a cold build,
    /// restored on a warm one.</summary>
    private Statement? LibraryBody(string key)
    {
        if (_routineBodies.TryGetValue(key: key, value: out Statement? body))
        {
            return body;
        }

        return _memo.WarmStdlibRoutineBodies != null &&
               _memo.WarmStdlibRoutineBodies.TryGetValue(key: key, value: out body)
            ? body
            : null;
    }

    /// <summary>
    /// <c>TypeRegistry.MayFailBeneath</c>: whether a routine that is not failable can fail beneath its call.
    /// A routine that is not failable is a wall, so a user or library routine can only through a routine value
    /// that may fail: it calls one it was handed or holds, hands one on, or steps an iterator whose type may hold
    /// one (<see cref="RoutineValueReach"/>). A lifted lambda is a routine value itself: before the user bodies
    /// are analyzed it counts, afterwards its body is scanned (a checked operator, a failable subscript, a call
    /// that can fail or a call through a routine value that may fail).
    /// </summary>
    private bool MayFailBeneathForRecovery(RoutineInfo routine)
    {
        string? key = DeclarationKey(routine: routine);
        if (key == null || !_recoverableUserBodies.TryGetValue(key: key, value: out Statement? body))
        {
            return RecoverableLibraryBody(routine: routine) is { } libraryBody &&
                   RoutineValueReach.MayFail(routine: routine, body: libraryBody);
        }

        if (!routine.IsLambda)
        {
            return RoutineValueReach.MayFail(routine: routine, body: body);
        }

        if (!_recoverableBodiesAnalyzed)
        {
            return true;
        }

        if (_mayFailBeneath.TryGetValue(key: key, value: out bool known))
        {
            return known;
        }

        _mayFailBeneath[key: key] = false;
        bool result = FailurePointCalls.HasFailurePoint(body: body, registry: _registry);
        _mayFailBeneath[key: key] = result;
        return result;
    }

    /// <summary>
    /// Registers the recovery variants of a routine that is not failable but can fail beneath its call (see
    /// <see cref="_recoverableUserBodies"/> and <see cref="_recoverableLibraryBodies"/>) and queues their bodies,
    /// with the pessimistic shape: what can fail beneath it is only known once its body is built.
    /// </summary>
    private bool EnsureVariantsForRecoverableBody(RoutineInfo routine, Statement body)
    {
        if (!MayFailBeneathForRecovery(routine: routine))
        {
            return false;
        }

        if (_synthesizedVariantBases.Add(item: _registry.RecoveryBaseKey(routine: routine)))
        {
            ErrorHandlingResult result = new ErrorHandlingGenerator(registry: _registry).GenerateVariants(
                routine: routine,
                body: body,
                pessimistic: true,
                everyKind: true);
            foreach (GeneratedVariant variant in result.Variants)
            {
                _registry.RegisterRoutine(routine: variant.Routine);
            }

            // A wall passes on only the failures of the routine values it reaches, a lifted lambda its own too.
            if (!routine.IsLambda)
            {
                _libraryVariantBases.Add(item: routine.RegistryKey);
            }

            _variantBodyGenQueue.Enqueue(item: (routine, body, result.Variants));
        }

        return true;
    }

    /// <summary>Bases whose variants are registered but whose bodies are not yet generated. Drained by
    /// <see cref="DrainVariantBodyGenQueue"/> before variant-body analysis.</summary>
    private readonly
        Queue<(RoutineInfo baseRoutine, Statement baseBody, List<GeneratedVariant> variants)>
        _variantBodyGenQueue = new();

    /// <summary>Base RegistryKeys whose body has already been SA-annotated for variant-body generation (see
    /// <see cref="DrainVariantBodyGenQueue"/>) — analyze once per base.</summary>
    private readonly HashSet<string> _variantBaseBodiesAnalyzed =
        new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// Generates the bodies of all on-demand-synthesized variants (the demand-driven replacement for
    /// ErrorHandlingVariantPass.TransformPendingBodies, which now only builds `emit` bodies). Each body is
    /// built via <see cref="Builder.Instantiation.ErrorHandlingVariantPass.GenerateVariantBody"/>; its broad-propagation
    /// rewrite re-looks-up inner failable calls, whose on-demand hook enqueues MORE bases — so this drains
    /// until the queue is empty (transitive closure). Skips variants whose body is already present (a warm
    /// restore or the eager `emit` path).
    /// </summary>
    internal void DrainVariantBodyGenQueue()
    {
        // The first drain runs once every user body is analyzed (Phase 6), so from here on what can fail
        // beneath a user routine is read from its analyzed body.
        _recoverableBodiesAnalyzed = true;
        while (_variantBodyGenQueue.Count > 0)
        {
            (RoutineInfo baseRoutine, Statement baseBody, List<GeneratedVariant> variants) =
                _variantBodyGenQueue.Dequeue();

            // The captured base body is the PRE-SA declaration body: if the base failable routine was never
            // DIRECTLY called (only its try/check/lookup variant is used — e.g. `S64.from_digit_bytes!`,
            // reached solely through its try variant), SA never annotated its body, so an inner failable
            // call (`from_digit_bytes_at`) carries NO ResolvedRoutine. The variant-body rewriter's non-tail
            // propagation (ErrorHandlingVariantPass.TryBuildTryPropagation) keys on `ce.ResolvedRoutine is
            // { IsFailable: true }` to convert that inner call into its own try variant + Optional-unwrap; with a
            // null ResolvedRoutine it silently skips, leaving the RAW crashable call in the recover variant →
            // the throw propagates and CRASHES on the recoverable path instead of returning absent. Annotate
            // the base body in its owner's context FIRST (idempotent, once per base) so the inner call is
            // resolved before the clone+transform.
            if (_variantBaseBodiesAnalyzed.Add(item: baseRoutine.RegistryKey))
            {
                AnalyzeCompilerGeneratedBody(routineInfo: baseRoutine, body: baseBody);
                _runtimeChecks?.InsertInto(routine: baseRoutine, body: baseBody);
            }

            // A call written with type arguments (`x.to[U8]()`) is a plain call once analyzed: lower it so the
            // variant's rewrite sees it as the failable call it is and recovers it.
            baseBody = new Builder.Desugaring.Passes.GenericCallLoweringPass(registry: _registry,
                variantBodies: new Dictionary<string, Statement>()).VisitStatement(stmt: baseBody);

            // A generic body that unrolls an `expand` over its own type parameter has its failable calls only once
            // the types are known: its variants are built from each monomorphized body instead.
            if (baseRoutine.GenericParameters is { Count: > 0 } && ErrorHandlingVariantPass.HasExpand(body: baseBody))
            {
                continue;
            }

            foreach (GeneratedVariant variant in variants)
            {
                string key = variant.Routine.RegistryKey;
                if (_memo.RestoredVariantKeys.Contains(item: key) &&
                    _variantBodies.TryGetValue(key: key, value: out Statement? restored))
                {
                    EnsureInnerRecoveryVariants(body: restored);
                    continue;
                }

                if (_variantBodies.ContainsKey(key: key))
                {
                    continue;
                }

                _variantBodies[key: key] = ErrorHandlingVariantPass.GenerateVariantBody(
                    baseBody: baseBody,
                    variant: variant,
                    registry: _registry,
                    resolveFailurePoints: !_libraryVariantBases.Contains(item: baseRoutine.RegistryKey));
            }
        }
    }

    /// <summary>
    /// Registers the recovery variants that a variant body restored from the warm state calls, the same ones
    /// building that body would have looked up. A built body binds each inner failable call to the inner
    /// routine's variant through <see cref="TypeRegistry.LookupRecoveryVariant"/>, which registers that variant
    /// and queues its body. A restored body arrives already bound, so without this its inner variants stay
    /// unregistered in this build and are called but never defined (a warm build of <c>check a // b</c> left
    /// <c>S64.sub</c>'s check variant undefined while a cold one defined it). The lookups queue the inner bases,
    /// and the drain loop restores or builds their bodies in turn.
    /// </summary>
    private void EnsureInnerRecoveryVariants(Statement body)
    {
        AstWalker.WalkExpressions(root: body, visit: expression =>
        {
            if (expression is CallExpression { ResolvedRoutine: { RecoveryOf: { } recovered, Recovery: { } kind } })
            {
                _registry.LookupRecoveryVariant(recovered: recovered, kind: kind);
            }
        });
    }

    /// <summary>
    /// Mints the body of an auto-generated variant arm EXTRACTOR (<c>Arm.create!(from: V)</c>) the first
    /// time a call site resolves it, keyed off the EXACT overload SA resolved (no name-scan). Stores into
    /// <see cref="_variantBodies"/> so <see cref="AnalyzeVariantBodies"/> annotates it like a try/check/
    /// lookup body and it flows through the SAME lowering + reachability + codegen path. Body:
    /// <code>when me { is Arm v =&gt; return v.duplicate(), else =&gt; throw AbsentValueError }</code>
    /// — extract the arm payload when the active arm matches (DEEP-copied via <c>duplicate</c> so the caller
    /// does not alias the variant's heap payload → double-free), else the failable <c>absent</c> crashes on a
    /// wrong arm. (Was <c>WiredRoutinePass.TryBuildVariantArmConstructorBody</c>, deleted with that pass; the
    /// mirror BOX creator <c>V.create(from: Arm)</c> is inlined at the call by ExpressionLoweringPass and
    /// needs no body.) Idempotent — a warm-restored or already-minted body is left untouched.
    /// </summary>
    private void EnsureVariantArmExtractorBody(RoutineInfo extractor)
    {
        string key = extractor.RegistryKey;
        if (_variantBodies.ContainsKey(key: key) ||
            _memo.RestoredVariantKeys.Contains(item: key) ||
            BuildVariantArmExtractorBody(extractor: extractor) is not { } body)
        {
            return;
        }

        _variantBodies[key: key] = body;
    }

    /// <summary>
    /// Builds (without storing) the body of a variant's arm extraction <c>V.to![Arm]()</c>, or returns
    /// null when <paramref name="extractor"/> is not one. See <see cref="EnsureVariantArmExtractorBody"/>.
    /// </summary>
    private Statement? BuildVariantArmExtractorBody(RoutineInfo extractor)
    {
        if (!Instantiation.AutoWiredRegistrationPass.IsVariantArmExtractor(routine: extractor) ||
            extractor.OwnerType is not VariantTypeSymbol variant || extractor.TypeArguments is not [{ } armType])
        {
            return null;
        }

        var loc = new SourceLocation(FileName: "", Line: 0, Column: 0, Position: 0);
        var fromRef = new IdentifierExpression(Name: "me", Location: loc)
        {
            ResolvedType = variant
        };
        // The arm's type as it is, not its name: a variant written in place (`Circle | Square`) lives in System, where
        // the name of an arm from the program's own module finds nothing.
        var typeExpr = new TypeExpression(Name: armType.Name, GenericArguments: null, Location: loc)
        {
            ResolvedType = armType, KnownType = armType
        };
        var vRef = new IdentifierExpression(Name: "v", Location: loc) { ResolvedType = armType };
        // `v.duplicate()` — DEEP copy the payload out so the extracted value is independent of the
        // source variant's heap arm (identity for scalars, deep for Dict/List/Text).
        Expression extracted = new CallExpression(
            Callee: new MemberExpression(Object: vRef,
                MemberName: Declaration.RuntimeContract.Duplication.Duplicate,
                Location: loc) { ResolvedType = armType },
            Arguments: [],
            Location: loc) { ResolvedType = armType };
        var matchClause = new WhenClause(
            Pattern: new TypePattern(Type: typeExpr,
                VariableName: "v",
                Bindings: null,
                Location: loc),
            Body: new ReturnStatement(Value: extracted, Location: loc),
            Location: loc);
        var elseClause = new WhenClause(
            Pattern: new ElsePattern(VariableName: null, Location: loc),
            Body: new ThrowStatement(Error: new CreatorExpression(TypeName: "AbsentValueError",
                    TypeArguments: null,
                    MemberVariables: [],
                    Location: loc),
                Location: loc),
            Location: loc);
        // A routine body is a block, like every parsed one (later passes rewrite its statement list).
        return new BlockStatement(
            Statements:
            [
                new WhenStatement(Expression: fromRef,
                    Clauses: [matchClause, elseClause],
                    Location: loc)
            ],
            Location: loc);
    }

    /// <summary>
    /// Phase 3 global: pre-registers try/check/lookup stub variants for all failable stdlib
    /// member routines (e.g., Tracked[T].recover!, ListEmitter[T].emit!).
    /// Must run before Phase 4 user-body analysis so that user code calling these variants
    /// (e.g., <c>try rt.recover()</c> or desugared for-loop <c>iter.emit() (under try)</c>) resolves
    /// without S450. Mirrors <see cref="PreRegisterUserVariants"/> but for stdlib programs.
    /// </summary>
    private void PreRegisterStdlibVariants()
    {
        var generator = new ErrorHandlingGenerator(registry: _registry);

        foreach ((Program program, _, string module) in _registry.StdlibPrograms)
        {
            foreach (ISyntaxTreeNode node in program.Declarations)
            {
                if (node is not RoutineDeclaration decl || !decl.IsFailable || decl.Body == null)
                {
                    continue;
                }

                PreRegisterVariantsForDeclaration(generator: generator,
                    decl: decl,
                    module: module);
            }
        }

    }

    /// <summary>
    /// Collects stdlib member-routine bodies into <c>_routineBodies</c> keyed by
    /// <see cref="RoutineInfo.RegistryKey"/>. Stdlib routines aren't semantically analyzed
    /// (only registered), so <c>_routineBodies</c> would otherwise contain only user-side
    /// failable routines. Downstream passes need stdlib bodies too:
    /// <see cref="ErrorHandlingVariantPass"/> for failable iterators (e.g.
    /// <c>ListEmitter[T].emit!</c>) and <see cref="Builder.Instantiation.Passes.ProtocolDefaultImplLoweringPass"/>
    /// for protocol-extension routines (e.g. <c>Iterable[Text].join</c>).
    /// Called before RunPhase4GlobalDesugaring() so the bodies are visible to both phases.
    /// </summary>
    private void CollectStdlibBodiesForVariantGeneration()
    {
        foreach ((Program program, _, string module) in _registry.StdlibPrograms)
        {
            foreach (ISyntaxTreeNode node in program.Declarations)
            {
                if (node is not RoutineDeclaration decl || decl.Body == null)
                {
                    continue;
                }

                // Only member routines: standalone free routines aren't candidates for
                // either variant generation or protocol-default-impl monomorphization.
                if (decl.MemberRoutineName is null)
                {
                    continue;
                }

                // Auto-derive template (`@overridable/@override routine T.MemberRoutine()`): register it
                // in the derive-template store and SKIP `_routineBodies` (its body is consumed ONLY via
                // GetDeriveTemplate / CloneUniversalDeriveBody). See TryRegisterStdlibDeriveTemplate.
                if (TryRegisterStdlibDeriveTemplate(decl: decl))
                {
                    continue;
                }

                // Memo content: derive templates (above) MUST still register — user types clone their
                // destroy/represent/… derives from them (WiredRoutinePass). But when the memo already
                // carries the restored stdlib bodies, the stdlib routine BODIES must NOT re-enter
                // _routineBodies: the snapshot already restored the stdlib variant/synthesized bodies, and
                // re-adding the bases here would make ErrorHandlingVariantPass.RunGlobal REGENERATE all
                // stdlib variants (key drift → thousands of duplicate variant bodies that AnalyzeVariantBodies
                // re-analyzes (~8 s) + codegen over-prune). Branch on memo CONTENT: a cold compile has no
                // restored bodies (WarmStdlibRoutineBodies == null) ⇒ it collects every stdlib body here.
                if (_memo.WarmStdlibRoutineBodies != null)
                {
                    continue;
                }

                RoutineInfo? routineInfo =
                    ResolveRoutineInfoForDeclaration(decl: decl, moduleName: module);
                if (routineInfo == null)
                {
                    continue;
                }

                if (!_routineBodies.ContainsKey(key: routineInfo.RegistryKey))
                {
                    _routineBodies[key: routineInfo.RegistryKey] = decl.Body;
                }

                StoreKindBody(routine: routineInfo, body: decl.Body);
            }
        }
    }

    /// <summary>
    /// Registers every stdlib auto-derive TEMPLATE into the derive-template store, standalone from
    /// <see cref="CollectStdlibBodiesForVariantGeneration"/>. Runs UNCONDITIONALLY (even under
    /// <see cref="SaOnly"/>) so a warm-stdlib snapshot — captured with <c>SaOnly=true</c>, before the
    /// variant-body collection ever runs — still carries the templates. Without this the warm
    /// <c>snapshot:</c> full-analyze path has an empty template store (its restored registry has no
    /// StdlibPrograms to re-scan) and <c>WiredRoutinePass</c> throws cloning e.g. <c>CLong.destruct()</c>.
    /// Registration is idempotent (RegisterDeriveTemplate dedups by arity+gate set), so the re-scan inside
    /// CollectStdlibBodiesForVariantGeneration is a harmless no-op.
    /// </summary>
    private void RegisterStdlibDeriveTemplates()
    {
        foreach ((Program program, _, _) in _registry.StdlibPrograms)
        foreach (ISyntaxTreeNode node in program.Declarations)
        {
            if (node is RoutineDeclaration decl)
            {
                TryRegisterStdlibDeriveTemplate(decl: decl);
            }
        }
    }

    /// <summary>
    /// Registers a single stdlib routine decl as a UNIVERSAL auto-derive template if it is one, returning
    /// true when it was (so the caller SKIPS filing it into <c>_routineBodies</c> — a template body is
    /// consumed only via the derive-template store).
    /// <para>The template is captured straight from the decl (owner param + kind gates + body), NOT via a
    /// resolved RoutineInfo — the owner is a type-parameter placeholder that doesn't resolve, and several
    /// same-signature kind-gated templates must coexist in the store, which the signature-keyed registry
    /// cannot hold.</para>
    /// <para>ONLY a bare type-PARAMETER owner (<c>routine T.represent()</c>) is a universal derive: its
    /// <c>T</c> binds the WHOLE receiver, so the body is re-usable for any type. A GENERIC-INSTANCE
    /// receiver (<c>routine Dict[K, V].represent()</c>) is keyed by its OWN args (<c>K</c>/<c>V</c>), not a
    /// whole-receiver <c>T</c>; registering it universal poisons the store (GetDeriveTemplate could hand
    /// Dict's K/V-bearing body to an unrelated type, leaving K/V unsubstituted). Discriminated on the
    /// parser's STRUCTURED <c>HasReceiverTypeArgs</c> — NOT <c>LookupType(owner)</c>, which a user
    /// <c>record T</c> would trap into dropping the real stdlib template (name-as-identity, [[generic-
    /// parameter identity = SLOT]]).</para>
    /// </summary>
    private bool TryRegisterStdlibDeriveTemplate(RoutineDeclaration decl)
    {
        if (decl.Body == null)
        {
            return false;
        }

        if (decl.HasReceiverTypeArgs)
        {
            return false;
        }

        if (decl.OwnerName is not { } deriveOwner)
        {
            return false;
        }

        if (decl.MemberRoutineName is not { } deriveMember)
        {
            return false;
        }

        // A derive TEMPLATE is per-type MATERIALIZED (its body is cloned into the template store, NOT filed
        // as one shared generic routine body). Two shapes qualify, and both are read from what's already
        // written — no dedicated marker:
        //   • @overridable / @override — universal or kind-specialized derives (`represent`, choice `count`).
        //   • an OWNER `obeys` constraint (`routine T.lt() needs T obeys Comparable`) — a capability-conferred
        //     derived helper (`lt`/`le`/`gt`/`ge` from `compare`), which is NOT `@overridable` (you override
        //     `compare`, not `lt`).
        // An untagged bare-`T` routine with only a KIND gate (`T.view() needs T is EntityType`) is a normal
        // GENERIC method — one shared body via `_routineBodies` — and must NOT be diverted into the store.
        bool hasDeriveAnnotation = decl.Annotations.Contains(item: "overridable") ||
                                   decl.Annotations.Contains(item: "override");
        bool hasOwnerObeysConstraint = decl.GenericConstraints?.Any(predicate: c =>
            c.ParameterName == deriveOwner && c.ConstraintType == ConstraintKind.Obeys) == true;
        if (!hasDeriveAnnotation && !hasOwnerObeysConstraint)
        {
            return false;
        }

        if (!DeriveOwnerIsTypeParameter(ownerName: deriveOwner, decl: decl))
        {
            return false;
        }

        string? writtenIn = decl.Location.FileName is { } file &&
                            Builder.Frontends.Languages.HasSourceExtension(fileName: file)
            ? Builder.Frontends.Languages.RealmOf(fileName: file)
            : null;
        _registry.RegisterDeriveTemplate(memberRoutine: deriveMember,
            ownerParam: deriveOwner,
            arity: decl.Parameters.Count,
            constraints: decl.GenericConstraints,
            body: decl.Body,
            realm: writtenIn == _registry.AmbientRealm
                ? null
                : writtenIn);
        return true;
    }

    /// <summary>
    /// True when a bare-owner <c>@overridable/@override</c> derive decl's owner is a type-PARAMETER
    /// placeholder (the <c>T</c> in <c>@overridable routine T.represent()</c>) rather than a CONCRETE
    /// type. A concrete stdlib owner (e.g. <c>@override routine Byte.represent()</c>) is a per-type
    /// OVERRIDE, not a universal template — registering it in the derive-template store would file its
    /// body under a fake "Byte" type-param and hand it to unrelated types. It must instead flow through
    /// the normal per-type body path so it simply overrides the universal derive for its own type.
    /// <para>Name-trap ([[name-canonicalization]]): a USER <c>record T</c> makes <c>LookupType("T")</c>
    /// resolve to the user type, which would wrongly mark the stdlib <c>T.represent</c> template as a
    /// concrete override and drop it. Excluded by requiring the resolved owner to be STDLIB-defined:
    /// this loop only processes stdlib decls, so a real concrete override always resolves to a stdlib
    /// type; an owner resolving to a USER type is the placeholder letter coincidentally reused.</para>
    /// </summary>
    /// <summary>
    /// Enforces the <c>@override</c> marker on a concrete type's routine that collides with a UNIVERSAL
    /// <c>@overridable</c> auto-derive template (<c>represent</c>/<c>diagnose</c>/<c>serialize</c>/
    /// <c>destruct</c> — the never-capability-gated derives). Without the marker the concrete routine is
    /// SILENTLY shadowed by the auto-derive (the Byte.represent → "Byte()" bug), so require it to be
    /// explicit: <c>@override</c> replaces the derive; otherwise it is an error. Opt-in derives
    /// (eq/compare/hash/copy/store — capability-gated) are excluded: those only exist when the type
    /// <c>obeys</c> the protocol, so a bare user <c>eq</c> is its own definition, not a collision.
    /// Runs after <see cref="CollectStdlibBodiesForVariantGeneration"/> so every template is registered.
    /// </summary>
    private void CheckOverridableDeriveMarkers()
    {
        foreach (TypeSymbol type in _registry.GetTypesWithMemberRoutines())
        {
            // Templates live in the derive-template store keyed on a `T` placeholder, never as member
            // routines, so a GenericParameterTypeSymbol owner cannot appear here — but guard anyway.
            if (type is GenericParameterTypeSymbol)
            {
                continue;
            }

            foreach (RoutineInfo routine in _registry.GetMemberRoutinesForType(type: type))
            {
                CheckRoutineForOverridableDeriveCollision(type: type, routine: routine);
            }
        }
    }

    /// <summary>
    /// Checks a single routine on <paramref name="type"/> for an <c>@override</c>-marker violation:
    /// reports <see cref="SemanticDiagnosticCode.OverridableDeriveNeedsOverrideMarker"/> when the routine
    /// collides with a non-opt-in auto-derive template that <paramref name="type"/> actually receives
    /// but is not marked <c>@override</c>. Skips synthesized routines and opt-in derives.
    /// </summary>
    private void CheckRoutineForOverridableDeriveCollision(TypeSymbol type, RoutineInfo routine)
    {
        if (routine.IsSynthesized)
        {
            return;
        }

        // Gate-aware: only a collision if THIS type actually RECEIVES a derive of this name+arity —
        // i.e. it satisfies the template's `needs T is <kind>` gate. A name-only HasDeriveTemplate
        // check wrongly flagged a collection's own `count()` against the choice/flags-gated `count`
        // derive (RV-S164), which no non-choice/flags type receives. count/all_cases are ChoiceType/
        // FlagsType-gated buildtime derives; represent/diagnose keep the universal (`T is TypeName`)
        // template, so they still require @override on every concrete override.
        if (_registry.GetDeriveTemplate(name: routine.Name,
                arity: routine.Parameters.Count,
                forType: type) == null)
        {
            return;
        }

        if (_registry.IsOptInDeriveMemberRoutine(memberRoutine: routine.Name))
        {
            return;
        }

        if (routine.Annotations.Contains(value: "override"))
        {
            return;
        }

        ReportError(code: SemanticDiagnosticCode.OverridableDeriveNeedsOverrideMarker,
            message:
            $"'{type.Name}.{routine.Name}' collides with the auto-derived '{routine.Name}' every type " +
            $"receives. Mark it '@override' to replace the auto-derive, or remove it (without the " +
            $"marker it would be silently shadowed).",
            location: routine.Location ?? new SourceLocation(FileName: "",
                Line: 0,
                Column: 0,
                Position: 0));
    }

    private static bool DeriveOwnerIsTypeParameter(string ownerName, RoutineDeclaration decl)
    {
        // A derive TEMPLATE is IDENTIFIED, structurally and resolution-independently, by declaring its
        // owner as a type parameter via a `needs <owner> is …` constraint (`needs T is TypeName`, or a
        // kind-gate like `needs T is VariantType`). EVERY universal derive template in the stdlib carries
        // one. A routine WITHOUT such a constraint on its owner is a per-type OVERRIDE on a concrete type
        // (`@override routine Byte.represent()`, `@override dangerous routine SignalCaster.destruct()`) —
        // it must NOT enter the derive-template store, or e.g. SignalCaster's `me.sig` body would be
        // handed to `Unbroken[U8]`. No `LookupType` (which returned null for a not-yet-resolvable bare owner
        // and mis-registered it as a template) and no `record T` name-trap — pure structure.
        return (decl.GenericConstraints ?? []).Any(predicate: c => c.ParameterName == ownerName);
    }

    private static bool LooksLikeGenericParamArg(string ownerTypeName)
    {
        if (TypeSymbol.ExtractTypeArgsString(name: ownerTypeName) is not { } inside)
        {
            return false;
        }

        foreach (string arg in inside.Split(separator: ','))
        {
            string a = arg.Trim();
            if (a.Length == 0)
            {
                return false;
            }

            if (a.Length > 2)
            {
                return false; // T, K, V, N — single/double upper letters
            }

            if (!char.IsUpper(c: a[index: 0]))
            {
                return false;
            }

            if (a.Length == 2 && !char.IsLetterOrDigit(c: a[index: 1]))
            {
                return false;
            }
        }

        return true;
    }

    private RoutineInfo? ResolveRoutineInfoForDeclaration(RoutineDeclaration decl,
        string? moduleName = null)
    {
        // A routine of another realm's type, or a realm's surface routine, shares its name with the shared
        // routine the lookups below find: the info registered for the declaration itself is its own.
        // A routine of any type (`routine T.hijack()`, whose receiver is a type parameter) has no owner to look
        // up by name either, and a specialization (`routine S64.to[U8]()`) is told apart from its siblings only by
        // its type arguments.
        if (decl.ResolvedInfo is { } own && (own.SurfaceRealm != null ||
                                             own.OwnerType is GenericParameterTypeSymbol ||
                                             own.IsSpecialization ||
                                             // A routine written for a kind of type argument
                                             // (`routine Text.to[T]() needs TupleType T`) shares its name
                                             // with the family's specializations.
                                             own is { GenericParameters.Count: > 0, OwnerType: { } kindOwner } &&
                                             _registry.LookupSpecializedMemberRoutines(owner: kindOwner,
                                                 name: own.Name).Count > 0 ||
                                             own.OwnerType is { } ownOwner && ownOwner.Realm != _registry.AmbientRealm))
        {
            return _registry.GetRoutineByExactKey(registryKey: own.RegistryKey) ?? own;
        }

        // A routine written once per kind of type shares its key with its siblings, and the registry holds one of
        // them: the info registered for the declaration is its own body's.
        if (decl.ResolvedInfo is { } kindBody && Builder.Declaration.TypeRegistry.IsKindVariant(routine: kindBody) &&
            _registry.HasKindVariants(routine: kindBody))
        {
            return kindBody;
        }

        // A creator (`routine Int!(text: Text)`) has no member name to look up by: the info registered for
        // the declaration is its own.
        if (decl.ResolvedInfo is { IsCreator: true } creator)
        {
            return _registry.GetRoutineByExactKey(registryKey: creator.RegistryKey) ?? creator;
        }

        // Any other declaration is a shared routine, whichever program asks: the lookups below must not find
        // a surface routine standing in for it, or its body is stored under the surface routine's key.
        using IDisposable sharedOnly = _registry.ViewSurface(realm: null);

        if (decl.MemberRoutineName is { } memberRoutineName)
        {
            return ResolveRoutineInfoForMemberDeclaration(decl: decl,
                memberRoutineName: memberRoutineName,
                moduleName: moduleName);
        }

        string bareName = decl.Name;
        string qualifiedName = string.IsNullOrEmpty(value: moduleName)
            ? bareName
            : $"{moduleName}.{bareName}";

        var standaloneCandidates = _registry.GetRoutinesNamed(name: bareName)
                                            .Where(predicate: routine =>
                                                 routine.OwnerType == null &&
                                                 (string.IsNullOrEmpty(value: moduleName) ||
                                                  routine.Module == moduleName ||
                                                  routine.BaseName == qualifiedName))
                                            .ToList();
        // Matching by the parameters' written type names misses a type written another way than its info names it
        // (`Roamed[ME::System.Dict[Text, Unknown]]`): the info registered for the declaration is its own then.
        return MatchRoutineDeclaration(candidates: standaloneCandidates,
                   decl: decl,
                   moduleName: moduleName) ??
               ResolveCreatorDeclaration(typeName: bareName, decl: decl) ??
               (decl.ResolvedInfo is { SurfaceRealm: null, OwnerType: null } declared
                   ? _registry.GetRoutineByExactKey(registryKey: declared.RegistryKey)
                   : null);
    }

    /// <summary>
    /// Resolves a TYPE-NAME failable creator declaration (<c>routine S64!(from_text: Text)</c>) to its
    /// creator <see cref="RoutineInfo"/>. Such a decl parses with its type name as the routine name, but the
    /// creator is REGISTERED under the empty <see cref="RoutineInfo.CreatorName"/> (keyed <c>Owner#Params</c>),
    /// so the by-NAME free/member resolution above misses it — leaving the failable creator with NO
    /// deferred-variant base, so its <c>try</c>/<c>check</c> conversion variant is never
    /// synthesized and a recover call (<c>try_S64_from_text</c> whose tail is <c>S64!(from_text:)</c>) falls
    /// through to the RAW crashable creator, CRASHING on the recoverable path. Matching the creator overload
    /// by the decl's parameter types registers it as a deferred base like any other failable routine.
    /// (The variant it generates is keyed as a member routine — see
    /// <c>ErrorHandlingGenerator.VariantKind</c> — so it does NOT collide with the anonymous base creator.)
    /// Returns null when the name is not a concrete type or no matching creator overload exists.
    /// </summary>
    private RoutineInfo? ResolveCreatorDeclaration(string typeName, RoutineDeclaration decl)
    {
        if (_registry.LookupType(name: typeName) is not { IsGenericDefinition: false } ctorType)
        {
            return null;
        }

        // Resolve the decl's parameter types to match the creator overload. This runs at PRE-REGISTRATION
        // (Phase 3), where a param type may not yet resolve in scope (a forward-declared / not-yet-imported
        // type like `Int` in a numeric conversion `routine S64!(from: Int)`); ResolveType would
        // otherwise EMIT an RV-S100 as a side effect. Suppress those — an unresolvable param simply means
        // this creator can't be matched here, so it is skipped (no deferred base), not a user-facing error.
        int errorsBefore = _errors.Count;
        var argTypes = new List<TypeSymbol>(capacity: decl.Parameters.Count);
        // Not a plain projection. An unresolved (null) param type bails the whole method after trimming
        // the speculative errors, and each ResolveType has diagnostic side effects. A Select cannot express
        // the early method-return, so S3267 is a false positive here.
        #pragma warning disable S3267
        foreach (Parameter p in decl.Parameters)
        {
            if (p.Type is null)
            {
                TrimErrorsTo(count: errorsBefore);
                return null;
            }

            argTypes.Add(item: ResolveType(typeExpr: p.Type));
        }
        #pragma warning restore S3267

        TrimErrorsTo(count: errorsBefore);
        return _registry.LookupCreatorOverload(type: ctorType, argTypes: argTypes);
    }

    /// <summary>Discards any diagnostics appended since <paramref name="count"/> (a snapshot of
    /// <c>_errors.Count</c>) — used to suppress the side-effect diagnostics of a speculative resolution.</summary>
    private void TrimErrorsTo(int count)
    {
        if (_errors.Count > count)
        {
            _errors.RemoveRange(index: count, count: _errors.Count - count);
        }
    }

    /// <summary>
    /// Resolves a <see cref="RoutineDeclaration"/> that names a member routine: looks up the owner type
    /// (realm-aware, module-qualified when available), collects member-routine candidates on the bare owner
    /// and on any matching bracketed-owner bucket (for protocol-extension decls such as
    /// <c>Iterable[Text].join</c>), then matches by signature.
    /// </summary>
    private RoutineInfo? ResolveRoutineInfoForMemberDeclaration(RoutineDeclaration decl,
        string memberRoutineName, string? moduleName)
    {
        // Owner is the RENDERED receiver (Iterable[Text]) — the bracketed-owner bucket key used below.
        string ownerTypeName = decl.RenderedReceiver!;

        // Stdlib protocol-extension decls like `Iterable[Text].join` register their routines
        // under the bracketed-owner bucket (FullName = "System.Iterable[Text]"). Try the
        // bracketed form first, falling back to the gen-def name. Both lookups can succeed
        // on different types: prefer the one that actually has the candidate memberRoutine.
        string bareLookupName = TypeSymbol.StripTypeArgs(name: ownerTypeName);

        // Own-module + own-REALM FIRST: a member decl `routine List[T].add_last` in an MI-realm
        // `Standard/Mielia/…` file owns the MI-realm `System.List`, not the Revare-realm one that
        // shares the bare key. The decl's source-file extension (.mie → MI) gives its realm; a realm-
        // blind lookup would type `me` as the RV list (which lacks the MI wrapper's `inner`) → RV-S450.
        string declRealm = Builder.Frontends.Languages.RealmOf(fileName: decl.Location?.FileName);
        TypeSymbol? bareOwner = LookupBareOwner(moduleName: moduleName,
            bareLookupName: bareLookupName,
            declRealm: declRealm);
        if (bareOwner == null)
        {
            return null;
        }

        var candidates = new List<RoutineInfo>();
        _registry.CollectMemberRoutineCandidates(type: bareOwner,
            memberRoutineName: memberRoutineName,
            candidates: candidates);

        // Protocol-extension decls like `Iterable[Text].join` register their routines under
        // a bracketed-owner bucket (e.g. owner FullName="System.Iterable[Text]") that the
        // gen-def lookup misses. Scan all routines for owners whose name shape matches the
        // bracketed form.
        if (ownerTypeName.Contains(value: '[') &&
            !LooksLikeGenericParamArg(ownerTypeName: ownerTypeName))
        {
            TypeSymbol? bracketed = _registry.LookupType(name: ownerTypeName);
            if (bracketed != null && !ReferenceEquals(objA: bracketed, objB: bareOwner))
            {
                _registry.CollectMemberRoutineCandidates(type: bracketed,
                    memberRoutineName: memberRoutineName,
                    candidates: candidates);
            }
        }

        // For member-routine decls, prefer the decl's actual module (passed in) over the
        // owner type's module: common routines for built-in types (e.g. `S64.from_digit_bytes`
        // declared in `IO/BytesIO`) live in a different module from the owner.
        return MatchRoutineDeclaration(candidates: candidates,
            decl: decl,
            moduleName: moduleName ?? bareOwner.Module);
    }

    /// <summary>
    /// Looks up the bare (unparameterized) owner type for a member-routine declaration, preferring a
    /// realm-and-module-qualified lookup when <paramref name="moduleName"/> is known.
    /// </summary>
    private TypeSymbol? LookupBareOwner(string? moduleName, string bareLookupName,
        string declRealm)
    {
        if (moduleName != null)
        {
            string qualified = $"{moduleName}.{bareLookupName}";
            TypeSymbol? realmQualified = _registry.LookupType(name: qualified, realm: declRealm) ??
                                         _registry.LookupType(name: qualified);
            if (realmQualified != null)
            {
                return realmQualified;
            }
        }

        return _registry.LookupType(name: bareLookupName);
    }

    private static RoutineInfo? MatchRoutineDeclaration(List<RoutineInfo> candidates,
        RoutineDeclaration decl, string? moduleName)
    {
        if (decl.Parameters.Any(predicate: param => param.Type == null))
        {
            return null;
        }

        var astParamTypeNames = decl.Parameters
                                    .Select(selector: param =>
                                         NormalizeMatchTypeName(
                                             name: GetAstMatchTypeName(typeExpr: param.Type!)))
                                    .ToList();

        return candidates.FirstOrDefault(predicate: candidate =>
            CandidateMatchesDeclaration(candidate: candidate,
                decl: decl,
                moduleName: moduleName,
                astParamTypeNames: astParamTypeNames));
    }

    /// <summary>
    /// True when a candidate RoutineInfo matches the declaration by failability, module (when
    /// constrained), and normalized parameter-type names.
    /// </summary>
    private static bool CandidateMatchesDeclaration(RoutineInfo candidate, RoutineDeclaration decl,
        string? moduleName, List<string> astParamTypeNames)
    {
        if (!string.IsNullOrEmpty(value: moduleName) && candidate.Module != null &&
            candidate.Module != moduleName)
        {
            return false;
        }

        if (candidate.Parameters.Count != astParamTypeNames.Count)
        {
            return false;
        }

        for (int i = 0; i < astParamTypeNames.Count; i++)
        {
            string candidateTypeName =
                NormalizeMatchTypeName(name: candidate.Parameters[index: i].Type.Name);
            if (candidateTypeName != astParamTypeNames[index: i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Strips whitespace and namespace qualifiers from a rendered type name so an AST-derived name and a
    /// registered RoutineInfo parameter-type name compare on their leaf identifiers only.
    /// </summary>
    private static string NormalizeMatchTypeName(string name)
    {
        name = name.Replace(oldValue: " ", newValue: "");
        var sb = new StringBuilder(capacity: name.Length);
        var token = new StringBuilder();

        static void FlushToken(StringBuilder source, StringBuilder dest)
        {
            if (source.Length == 0)
            {
                return;
            }

            string segment = source.ToString();
            int lastDot = segment.LastIndexOf(value: '.');
            dest.Append(value: lastDot >= 0
                ? segment[(lastDot + 1)..]
                : segment);
            source.Clear();
        }

        foreach (char ch in name)
        {
            if (char.IsLetterOrDigit(c: ch) || ch is '_' or '.' or '/')
            {
                token.Append(value: ch);
                continue;
            }

            FlushToken(source: token, dest: sb);
            sb.Append(value: ch);
        }

        FlushToken(source: token, dest: sb);
        return sb.ToString();
    }

    /// <summary>
    /// Renders a parameter's AST <see cref="TypeExpression"/> to the same textual shape a registered
    /// <c>RoutineInfo</c> parameter type carries, so the two compare by string in
    /// <see cref="MatchRoutineDeclaration"/>. Special-cases the <c>Callable[(params), ret]</c> form.
    /// </summary>
    private static string GetAstMatchTypeName(TypeExpression typeExpr)
    {
        if (typeExpr.GenericArguments is not { Count: > 0 })
        {
            return typeExpr.Name;
        }

        // `Callable[(params), ret]`: RoutineTypeSymbol.Name renders the parameter-list tuple
        // PARENTHESIZED — `(T,)` for one element, `(A, B)` for several — and the return type
        // directly, NOT as `Tuple[...]` (see RoutineTypeSymbol.BuildName). The AST instead parses
        // the param-list as a generic `Tuple[...]`. Render the Routine form to match exactly, so
        // lambda-taking protocol-extension memberRoutines (Iterable[T].where/select/accumulate/...) match
        // their registered RoutineInfo signature; otherwise their bodies aren't collected and
        // ProtocolDefaultImplLoweringPass can't synthesize per-implementer instances → "undefined
        // symbol" at codegen. Scoped to the Routine param-list ONLY — a standalone `Tuple[...]`
        // parameter keeps its `Tuple[...]` rendering (which matches TupleTypeSymbol.Name).
        if (typeExpr.Name == "Callable" && typeExpr.GenericArguments.Count == 2)
        {
            TypeExpression paramTupleExpr = typeExpr.GenericArguments[index: 0];
            string paramList;
            if (paramTupleExpr.Name == "Tuple" && paramTupleExpr.GenericArguments is
                    { Count: > 0 } tupleArgs)
            {
                paramList = tupleArgs.Count == 1
                    ? "(" + GetAstMatchTypeName(typeExpr: tupleArgs[index: 0]) + ",)"
                    : "(" + string.Join(separator: ", ",
                        values: tupleArgs.Select(selector: GetAstMatchTypeName)) + ")";
            }
            else
            {
                // 0-parameter routine type: RoutineTypeSymbol.BuildName renders "None".
                paramList = GetAstMatchTypeName(typeExpr: paramTupleExpr);
            }

            return
                $"Callable[{paramList}, {GetAstMatchTypeName(typeExpr: typeExpr.GenericArguments[index: 1])}]";
        }

        return $"{typeExpr.Name}[{string.Join(separator: ",",
            values: typeExpr.GenericArguments.Select(selector: GetAstMatchTypeName))}]";
    }

    #endregion
}
