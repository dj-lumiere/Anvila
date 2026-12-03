using System.Runtime.CompilerServices;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Declaration;

public sealed partial class TypeRegistry
{
    #region Routine Registration and Lookup

    /// <summary>Kind-named creator lookup — resolves the constructor of <paramref name="type"/> without any
    /// call site spelling a name. Creators carry <see cref="RoutineInfo.CreatorName"/> (empty), so this
    /// wraps <see cref="LookupMemberRoutine"/> with that key.</summary>
    public RoutineInfo? LookupCreator(TypeSymbol type, bool? isFailable = null,
        TypeSymbol? forImplementer = null)
    {
        return LookupMemberRoutine(type: type,
            memberRoutineName: RoutineInfo.CreatorName,
            isFailable: isFailable,
            forImplementer: forImplementer);
    }

    /// <summary>Overload-resolving creator lookup. Wraps <see cref="LookupMemberRoutineOverload"/>.</summary>
    public RoutineInfo? LookupCreatorOverload(TypeSymbol type, List<TypeSymbol> argTypes)
    {
        return LookupMemberRoutineOverload(type: type,
            memberRoutineName: RoutineInfo.CreatorName,
            argTypes: argTypes);
    }

    /// <summary>Collects every creator candidate of <paramref name="type"/> into <paramref name="candidates"/>.
    /// Wraps <see cref="CollectMemberRoutineCandidates"/>.</summary>
    public void CollectCreatorCandidates(TypeSymbol type, List<RoutineInfo> candidates)
    {
        CollectMemberRoutineCandidates(type: type,
            memberRoutineName: RoutineInfo.CreatorName,
            candidates: candidates);
    }

    /// <summary>
    /// Divergent cross-file duplicate routines found during registration: two routines sharing a
    /// signature but with DIFFERENT bodies, defined in DIFFERENT files. Registration is last-wins, so
    /// one silently shadows the other — the hazard class that made <c>B64(from: B128)</c> resolve to a
    /// recursive-forwarder stub instead of the real engine impl (infinite recursion), and that let
    /// <c>B16.sin()</c> exist in both B16.rvr and CoreMath/B16Sin.rvr with no diagnostic. Surfaced as a
    /// build error by <see cref="Builder.Verification.SemanticVerifier"/>. Benign identical duplicates (same
    /// body, e.g. <c>U16(from: U8)</c> in both U8.rvr and U16.rvr) are NOT recorded (equal body hash).
    /// </summary>
    public List<(RoutineInfo First, RoutineInfo Second)> DivergentDuplicateRoutines { get; } = [];

    /// <summary>
    /// Routines declared twice in the SAME file with the same signature, failability and constraints (two
    /// <c>T.lacks(you: T) needs FlagsType T</c> in one file). Registration keeps one of them silently, so the
    /// other body is never called. Surfaced as a build error by <see cref="Builder.Verification.SemanticVerifier"/>.
    /// Re-registering the same declaration (same location) is not recorded.
    /// </summary>
    public List<(RoutineInfo First, RoutineInfo Second)> RepeatedRoutineDeclarations { get; } = [];

    /// <summary>
    /// Declared bodies of registered routines, kept so the divergent-duplicate guard can hash a body only
    /// when two routines actually collide on a registry key (hashing every body up front would print the
    /// whole stdlib at registration).
    /// </summary>
    private readonly Dictionary<RoutineInfo, Statement> _declaredBodies =
        new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>Records <paramref name="routine"/>'s declared body for the divergent-duplicate guard.</summary>
    public void NoteDeclaredBody(RoutineInfo routine, Statement? body)
    {
        if (body != null)
        {
            _declaredBodies[key: routine] = body;
        }
    }

    // The routine's structural body hash, computed on first need from its noted declared body.
    private int? DeclaredBodyHash(RoutineInfo routine)
    {
        if (routine.BodyHash == null &&
            _declaredBodies.TryGetValue(key: routine, value: out Statement? body))
        {
            routine.BodyHash = ComputeCreatorBodyHash(body: body);
        }

        return routine.BodyHash;
    }

    /// <summary>
    /// Location-free structural hash of a constructor body for the divergent-duplicate guard (source
    /// text, not record ToString which embeds SourceLocation — so identical logic in two files hashes
    /// equal). Null for empty / extern (NothingStatement) bodies. Computed on a registry-key collision
    /// (see DeclaredBodyHash).
    /// </summary>
    public static int? ComputeCreatorBodyHash(Statement? body)
    {
        if (body is null or NothingStatement)
        {
            return null;
        }

        return body.Accept(visitor: new Builder.RvSyntaxTreePrinter())
                   .GetHashCode(comparisonType: StringComparison.Ordinal);
    }

    /// <summary>Registers a routine by its <see cref="RoutineInfo.RegistryKey"/> (overload-exact) and <see cref="RoutineInfo.BaseName"/> (first-match unqualified).</summary>
    /// <summary>
    /// An iterator's `Item` (`Emittable[T]`'s associated type, what `emit!` hands out) is whatever its `emit!`
    /// returns: a token on a stored element, or a value. Recorded on the iterator type when its `emit!` is
    /// registered, so no iterator names it. A binding still holding an error type (the return type was not resolved
    /// at first registration) is replaced when the routine is registered again.
    /// </summary>
    private static void BindEmittedItem(RoutineInfo routine)
    {
        const string itemSlot = "Item";
        if (routine is not { Name: RuntimeContract.Emit, ReturnType: { } emitted } ||
            emitted is ErrorTypeSymbol)
        {
            return;
        }

        // An `emit` a generic type forwards for one instance (`Modifying[T]`'s for `Modifying[ListEmitter[S64]]`, which
        // gives `Modifying[S64]`) says what that instance emits, not the type itself. Binding an instance of the type on
        // its own definition would make every instance hold another one, without end.
        if (routine.OwnerType is { IsGenericDefinition: true } owner && Mentions(type: emitted, definition: owner))
        {
            return;
        }

        Dictionary<string, TypeSymbol>? bindings = routine.OwnerType switch
        {
            EntityTypeSymbol entity => entity.AssociatedTypeBindings,
            RecordTypeSymbol record => record.AssociatedTypeBindings,
            _ => null
        };
        if (bindings != null &&
            (!bindings.TryGetValue(key: itemSlot, value: out TypeSymbol? bound) || bound is ErrorTypeSymbol))
        {
            bindings[key: itemSlot] = emitted;
        }
    }

    /// <summary>Whether <paramref name="type"/> is or holds an instance of <paramref name="definition"/>.</summary>
    private static bool Mentions(TypeSymbol type, TypeSymbol definition)
    {
        TypeSymbol? made = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            _ => null
        };
        return ReferenceEquals(objA: made, objB: definition) ||
               (type.TypeArguments ?? []).Any(predicate: a => Mentions(type: a, definition: definition));
    }

    /// <summary>
    /// An iterable's `Iter` (`Iterable[T]`'s associated type, the iterator `iter()` gives) is whatever its `iter()`
    /// returns, recorded on the type when that routine is registered, as `Item` is from `emit!`. A type that writes
    /// `relates X as Iter` keeps what it wrote.
    /// </summary>
    private static void BindIteratorType(RoutineInfo routine)
    {
        const string iterSlot = "Emitter";
        // Only a concrete iterator of a concrete type: a generic one is written with `relates` (the library's), and
        // binding a type that still names parameters or projections could make a type that holds itself.
        if (routine is not { Name: RuntimeContract.Iter, Parameters.Count: 0, ReturnType: { } iterator } ||
            routine.OwnerType is null or { IsGenericDefinition: true } || !IsClosedType(type: iterator) ||
            !IsClosedType(type: routine.OwnerType))
        {
            return;
        }

        Dictionary<string, TypeSymbol>? bindings = routine.OwnerType switch
        {
            EntityTypeSymbol entity => entity.AssociatedTypeBindings,
            RecordTypeSymbol record => record.AssociatedTypeBindings,
            _ => null
        };
        if (bindings != null &&
            (!bindings.TryGetValue(key: iterSlot, value: out TypeSymbol? bound) || bound is ErrorTypeSymbol))
        {
            bindings[key: iterSlot] = iterator;
        }
    }

    /// <summary>Whether <paramref name="type"/> names no generic parameter, protocol self or projection at any
    /// depth.</summary>
    private static bool IsClosedType(TypeSymbol type)
    {
        return type is not (ErrorTypeSymbol or GenericParameterTypeSymbol or AssociatedProjectionTypeSymbol
                   or ProtocolSelfTypeSymbol or ProtocolTypeSymbol) && !type.IsGenericDefinition &&
               (type.TypeArguments ?? []).All(predicate: IsClosedType);
    }

    public void RegisterRoutine(RoutineInfo routine)
    {
        TypeShapeVersion.Bump();
        // Realm-aware storage key: ambient-realm routines key bare (unchanged); a bridged-realm routine
        // (e.g. the RV-realm System.List reached via RV:: inside an MI compile) is `{realm}::`-prefixed so it
        // never collides with / shadows the ambient same-signature routine — the two world-lines coexist.
        string registryKey = RealmRoutineKey(routine: routine);
        string baseName = routine.BaseName;

        // Register under RegistryKey for exact overload matching.
        bool keyExisted =
            _routines.TryGetValue(key: registryKey, value: out RoutineInfo? existingByKey);
        RegisterRoutineByKey(routine: routine,
            registryKey: registryKey,
            keyExisted: keyExisted,
            existingByKey: existingByKey);

        // A recovery variant shares its failable routine's name, so it is reached only through that
        // routine (LookupRecoveryVariant), never by a name lookup.
        if (routine.IsRecoveryVariant)
        {
            IndexRecoveryVariant(variant: routine);
            return;
        }

        BindEmittedItem(routine: routine);
        BindIteratorType(routine: routine);

        // Also register under base name (first overload wins for unqualified lookup). A foreign
        // (C/LLVM) routine is only legitimately reachable via its realm qualifier (`LLVM::name`) or an
        // explicit import alias, so it must NEVER shadow an ambient same-named routine at an
        // unqualified call site: e.g. the `LLVM::atan2` intrinsic must not hide the free `atan2(y, x)`.
        // The first ambient overload therefore claims the bare slot AND displaces a foreign squatter
        // that merely registered first. (A foreign routine still takes the slot when it is the only
        // one, so a bare call to a foreign-only name still reports the RV-S460 "call it as LLVM::…".)
        bool bareExists = _routines.TryGetValue(key: baseName, value: out RoutineInfo? existingBare);
        if (!bareExists || (existingBare!.IsForeign && !routine.IsForeign))
        {
            SetRoutineEntry(key: baseName, routine: routine);
        }

        // A foreign routine is ALSO indexed under its realm-qualified base name (`LLVM::atan2`) so an
        // explicit `LLVM::name(...)` / `C::name(...)` call resolves to it directly — independent of the
        // bare-name slot above, which an ambient same-named routine now legitimately owns.
        if (routine.OwnerType == null && routine.IsForeign)
        {
            string realmTag = routine.Realm == RoutineRealm.C
                ? "C"
                : "LLVM";
            string qualifiedBase = $"{realmTag}::{baseName}";
            if (!_routines.ContainsKey(key: qualifiedBase))
            {
                SetRoutineEntry(key: qualifiedBase, routine: routine);
            }
        }

        // Index by module-qualified name for unambiguous lookup
        string qualifiedName = routine.QualifiedName;
        if (qualifiedName != registryKey && qualifiedName != baseName)
        {
            _routinesByQualifiedName.TryAdd(key: qualifiedName, value: routine);
        }

        // Index by owner type → memberRoutine name → overloads for fast O(1) `owner.MemberRoutine` lookup.
        if (routine.OwnerType != null)
        {
            RegisterRoutineByOwner(routine: routine,
                registryKey: registryKey,
                keyExisted: keyExisted);
        }

        // Free-function (owner-less) overloads: fold into _routinesByOwner under the canonical FreeOwnerKey.
        if (routine.OwnerType == null)
        {
            RegisterFreeRoutine(routine: routine, baseName: baseName);
        }
    }

    /// <summary>
    /// Stores <paramref name="routine"/> under its exact <paramref name="registryKey"/>, recording the
    /// divergent cross-file duplicate-constructor guard and honoring the rule that a synthesized routine
    /// never overwrites an existing user-written one.
    /// </summary>
    private void RegisterRoutineByKey(RoutineInfo routine, string registryKey, bool keyExisted,
        RoutineInfo? existingByKey)
    {
        // Never let a synthesized (builder-generated) routine overwrite a user-written one:
        // explicit user routines override synthetic same-signature defaults (e.g., a user
        // `T.create(field: Foo)` overrides the auto-generated record field constructor).
        if (keyExisted)
        {
            // Divergent cross-file duplicate routine guard (see DivergentDuplicateRoutines):
            // same signature + SAME failability, both real (non-synthetic), different files, DIFFERENT
            // bodies. Failability must match: a checked `T!(from: X)` and a reinterpret `T(from: X)`
            // legitimately share a signature (they coexist via the owner+IsFailable index) and are NOT a
            // divergent duplicate — only same-failability same-signature different-body pairs are the bug.
            // The body hashes are only computed here, on an actual collision.
            if (existingByKey is { IsSynthesized: false } &&
                routine is { IsSynthesized: false } &&
                existingByKey.Location?.FileName is { } f1 &&
                routine.Location?.FileName is { } f2 && !string.Equals(a: f1,
                    b: f2,
                    comparisonType: StringComparison.OrdinalIgnoreCase) &&
                DeclaredBodyHash(routine: existingByKey) is { } h1 &&
                DeclaredBodyHash(routine: routine) is { } h2 && h1 != h2)
            {
                DivergentDuplicateRoutines.Add(item: (existingByKey, routine));
            }

            RecordKindVariants(registryKey: registryKey, existing: existingByKey!, incoming: routine);

            bool existingIsUser = !existingByKey!.IsSynthesized;
            bool incomingIsSynthetic = routine.IsSynthesized;
            if (!(existingIsUser && incomingIsSynthetic))
            {
                SetRoutineEntry(key: registryKey, routine: routine);
            }
        }
        else
        {
            SetRoutineEntry(key: registryKey, routine: routine);
        }
    }

    /// <summary>
    /// Adds <paramref name="routine"/> to the by-owner overload index. A bare generic-param owner
    /// (`routine T.m()`) is normalized to the canonical GenericOwnerKey so its default-impl member
    /// routines resolve by name off this same store. Re-registrations (same key + Me-constraint set)
    /// replace in place instead of appending.
    /// </summary>
    private void RegisterRoutineByOwner(RoutineInfo routine, string registryKey, bool keyExisted)
    {
        string ownerKey = routine.OwnerType is GenericParameterTypeSymbol
            ? GenericOwnerKey
            : RealmRegistryKey(type: routine.OwnerType!);
        if (!_routinesByOwner.TryGetValue(key: ownerKey,
                value: out Dictionary<string, List<RoutineInfo>>? byName))
        {
            byName = new Dictionary<string, List<RoutineInfo>>(comparer: StringComparer.Ordinal);
            _routinesByOwner[key: ownerKey] = byName;
        }

        if (!byName.TryGetValue(key: routine.Name, value: out List<RoutineInfo>? list))
        {
            list = [];
            byName[key: routine.Name] = list;
        }

        // Dedup by (RegistryKey, Me-constraint set): a re-registered routine (same owner and
        // signature) REPLACES its prior list entry instead of appending. Appending duplicates
        // here let memberRoutine resolution iterate stale-and-fresh copies of the same overload and pick
        // order-dependently — a non-determinism that manifested as platform-specific codegen.
        // Failability is NOT part of the identity: a name maps to at most one routine (declaring
        // both `mul` and `mul!` is a name collision, not two coexisting routines), and `!` is
        // never in the name. The dedup scan only runs when the RegistryKey was already present
        // (`keyExisted`); a key's first registration stays an O(1) append. User-written routines
        // are never replaced by a synthesized same-identity routine.
        if (keyExisted)
        {
            // Identity includes the Me-constraint set: several `needs Me is VariantType` /
            // `obeys X`-gated protocol-default bodies share a RegistryKey (same signature) yet are
            // DISTINCT overloads that must coexist so within-dispatch can pick the kind-matched
            // one. Only a truly same-signature, same-constraint re-registration replaces in place.
            NoteRepeatedDeclaration(overloads: list, routine: routine, registryKey: registryKey);
            int existingIdx = list.FindIndex(match: r =>
                r.RegistryKey == registryKey && SameMeConstraintSet(a: r, b: routine));
            if (existingIdx < 0)
            {
                list.Add(item: routine);
            }
            else if (!(!list[index: existingIdx].IsSynthesized && routine.IsSynthesized))
            {
                list[index: existingIdx] = routine;
            }
        }
        else
        {
            list.Add(item: routine);
        }
    }

    /// <summary>
    /// Folds an owner-less (free / independent) <paramref name="routine"/> into <c>_routinesByOwner</c>
    /// under the canonical FreeOwnerKey, keyed by base name → overloads (append + reference-dedup).
    /// </summary>
    private void RegisterFreeRoutine(RoutineInfo routine, string baseName)
    {
        if (!_routinesByOwner.TryGetValue(key: FreeOwnerKey,
                value: out Dictionary<string, List<RoutineInfo>>? freeByName))
        {
            freeByName =
                new Dictionary<string, List<RoutineInfo>>(comparer: StringComparer.Ordinal);
            _routinesByOwner[key: FreeOwnerKey] = freeByName;
        }

        if (!freeByName.TryGetValue(key: baseName, value: out List<RoutineInfo>? overloadList))
        {
            overloadList = [];
            freeByName[key: baseName] = overloadList;
        }

        if (!overloadList.Contains(item: routine))
        {
            NoteRepeatedDeclaration(overloads: overloadList, routine: routine,
                registryKey: RealmRoutineKey(routine: routine));
            overloadList.Add(item: routine);
        }
    }

    /// <summary>
    /// Records <paramref name="routine"/> in <see cref="RepeatedRoutineDeclarations"/> when
    /// <paramref name="overloads"/> already holds another declaration of it from the same file: same registry
    /// key, failability and constraints (every <c>needs</c>, not only the <c>Me</c> gates), both written by hand,
    /// at a different place.
    /// </summary>
    private void NoteRepeatedDeclaration(List<RoutineInfo> overloads, RoutineInfo routine, string registryKey)
    {
        if (routine.IsSynthesized || routine.Location is not { } incoming)
        {
            return;
        }

        foreach (RoutineInfo existing in overloads)
        {
            if (existing.IsSynthesized || existing.Location is not { } prior ||
                ReferenceEquals(objA: existing, objB: routine) ||
                RealmRoutineKey(routine: existing) != registryKey ||
                existing.Kind != routine.Kind ||
                !string.Equals(a: prior.FileName, b: incoming.FileName, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                prior.Line == incoming.Line && prior.Column == incoming.Column ||
                !SameConstraintSet(a: existing, b: routine))
            {
                continue;
            }

            RepeatedRoutineDeclarations.Add(item: (existing, routine));
            return;
        }
    }

    /// <summary>True when two routines carry the same <c>needs</c> constraints on every parameter.</summary>
    private static bool SameConstraintSet(RoutineInfo a, RoutineInfo b)
    {
        static List<string> Gates(RoutineInfo r)
        {
            return (r.GenericConstraints ?? []).Select(selector: c =>
                                                    $"{c.ParameterName}:{c.ConstraintType}:{string.Join(separator: ",", values: (c.ConstraintTypes ?? []).Select(selector: t => t.Name))}")
                                               .OrderBy(keySelector: s => s, comparer: StringComparer.Ordinal)
                                               .ToList();
        }

        return Gates(r: a).SequenceEqual(second: Gates(r: b));
    }

    /// <summary>
    /// Checks if a routine with the given key is registered.
    /// </summary>
    public bool HasRoutine(string key)
    {
        return _routines.ContainsKey(key: key);
    }

    /// <summary>
    /// Looks up a routine overload that matches the given argument types.
    /// Falls back to the default (first-registered) overload if no exact match.
    /// </summary>
    /// <param name="baseName">The routine's base name (e.g., "List.append", "IO.show").</param>
    /// <param name="argTypes">The argument types to match against.</param>
    public RoutineInfo? LookupRoutineOverload(string baseName, List<TypeSymbol> argTypes)
    {
        // Try exact overload match by RegistryKey format.
        // Zero-arg routines register under baseName (no '#' suffix) — match that directly.
        string paramTypeNames = string.Join(separator: ",",
            values: argTypes.Select(selector: RoutineInfo.GetTypeIdentity));
        string registryKey = argTypes.Count == 0
            ? baseName
            : $"{baseName}#{paramTypeNames}";
        if (_routines.TryGetValue(key: registryKey, value: out RoutineInfo? overload))
        {
            return overload;
        }

        // System-prefix fallback: bare callee names (e.g., "allocate_dynamic_uninit") register
        // under "System.allocate_dynamic_uninit#…". Mirror LookupRoutine's behavior so overload
        // resolution can find module-qualified registrations from unqualified call sites.
        if (!baseName.Contains(value: '.'))
        {
            string coreKey = argTypes.Count == 0
                ? $"System.{baseName}"
                : $"System.{baseName}#{paramTypeNames}";
            if (_routines.TryGetValue(key: coreKey, value: out RoutineInfo? coreOverload))
            {
                return coreOverload;
            }
        }

        // Imported-module free overload: a free routine declared in a NON-System module keys as
        // `{Module}.name#…` (its BaseName carries the module), so neither the bare-key nor the
        // System-prefix lookup above finds it from an unqualified call. Scan the free-overload index by
        // the routine's BARE name + exact argument-type identity — this reaches e.g. the module-Numerics
        // free `atan2(y, x)` that an unqualified `atan2(y: a, x: b)` must bind (the
        // D/F-type atan2 overloads live in module System and resolve via the System-prefix above).
        if (MatchFreeOverloadByArgTypes(baseName: baseName, argTypes: argTypes) is { } freeOverload)
        {
            return freeOverload;
        }

        // Try matching generic overloads by reconstructing the generic parameter pattern.
        if (MatchGenericOverloadByPattern(baseName: baseName, argTypes: argTypes) is
            { } genericOverload)
        {
            return genericOverload;
        }

        // Structural candidate search: iterate all overloads registered for this base name and
        // match positionally by full type identity (module-qualified, includes generic args).
        // Runs before the first-wins fallback so multi-overload disambiguation is type-correct.
        if (MatchStructuralFreeOverload(baseName: baseName, argTypes: argTypes) is
            { } structuralMatch)
        {
            return structuralMatch;
        }

        // Fall back to the first-registered overload ONLY when there is a single overload (first-wins is
        // then the correct, unambiguous choice). With ≥2 overloads and no exact/generic/structural match,
        // first-wins silently picks the WRONG one — the overloads are declared S8, S16, S32, S64, U64… so
        // it always returns the S8 conversion regardless of the argument type (the reported bug). Return
        // null instead; the caller reports ArgumentTypeMismatch rather than emitting a mis-typed call.
        if (HasMultipleRegisteredOverloads(baseName: baseName))
        {
            return null;
        }

        // The single routine of that name still has to take this many arguments: a zero-parameter `Text()`
        // is not the overload of a three-argument call, whatever its name.
        return LookupRoutine(fullName: baseName) is { } single && AcceptsArgumentCount(routine: single, count: argTypes.Count)
            ? single
            : null;
    }

    /// <summary>Whether <paramref name="routine"/> can take <paramref name="count"/> arguments: its parameter count,
    /// fewer when the rest have defaults, or any number past a variadic parameter.</summary>
    private static bool AcceptsArgumentCount(RoutineInfo routine, int count)
    {
        List<ParamInfo> parameters = routine.Parameters;
        if (parameters.Any(predicate: p => p.IsVariadicParam))
        {
            return true;
        }

        return count <= parameters.Count && parameters.Skip(count: count).All(predicate: p => p.HasDefaultValue);
    }

    /// <summary>
    /// Finds a STALE overload to repair: an entry registered under <paramref name="baseName"/> (or a
    /// <c>baseName#…</c> overload key) with the same arity as <paramref name="resolvedParams"/>, carrying at
    /// least one <see cref="ErrorTypeSymbol"/> param, whose NON-error params agree with the freshly-resolved
    /// ones. Used by the on-demand signature re-resolution: an <c>&lt;error&gt;</c> param poisons the
    /// registry key (e.g. <c>round_and_pack#System.Bool,&lt;error&gt;,&lt;error&gt;,System.S32</c>), so the
    /// exact-type overload lookup by the now-correct types misses the stale entry — this recovers it so
    /// <see cref="UpdateRoutine"/> can rewrite it with the resolved signature (and its correct key).
    /// </summary>
    internal RoutineInfo? LookupOverloadNeedingRepair(string baseName, List<ParamInfo> resolvedParams)
    {
        foreach (string key in RoutineKeysWithBaseName(baseName: baseName))
        {
            RoutineInfo r = _routines[key: key];
            if (r.Parameters.Count != resolvedParams.Count ||
                r.Parameters.All(predicate: p => p.Type is not ErrorTypeSymbol))
            {
                continue;
            }

            bool nonErrorAgree = true;
            for (int i = 0; i < r.Parameters.Count; i++)
            {
                if (r.Parameters[index: i].Type is ErrorTypeSymbol)
                {
                    continue;
                }

                if (r.Parameters[index: i].Type?.FullName != resolvedParams[index: i].Type?.FullName)
                {
                    nonErrorAgree = false;
                    break;
                }
            }

            if (nonErrorAgree)
            {
                return r;
            }
        }

        return null;
    }

    /// <summary>The free routines registered under <paramref name="baseName"/> (<c>Module.name</c>), every
    /// overload.</summary>
    public IEnumerable<RoutineInfo> FreeRoutinesWithBaseName(string baseName)
    {
        return _routinesByOwner.TryGetValue(key: FreeOwnerKey, value: out Dictionary<string, List<RoutineInfo>>? byName) &&
               byName.TryGetValue(key: baseName, value: out List<RoutineInfo>? routines)
            ? VisibleOverloads(overloads: routines)
            : [];
    }

    /// <summary>True if <paramref name="baseName"/> has more than one registered overload (keys
    /// <c>baseName</c> and/or <c>baseName#…</c>). Used to gate the first-wins fallback, which is only
    /// correct for a lone overload.</summary>
    private bool HasMultipleRegisteredOverloads(string baseName)
    {
        return RoutineKeysWithBaseName(baseName: baseName).Count > 1;
    }

    /// <summary>
    /// Tries to match a generic overload by reconstructing the generic-parameter pattern from a generic
    /// argument. e.g. arg <c>SortedSet[S64]</c> → its def <c>SortedSet[T]</c> → key
    /// <c>{baseName}#SortedSet[T]</c>. Skips variadic overloads (the variadic fallback handles those).
    /// </summary>
    private RoutineInfo? MatchGenericOverloadByPattern(string baseName, List<TypeSymbol> argTypes)
    {
        foreach (TypeSymbol argType in argTypes)
        {
            RoutineInfo? hit = MatchGenericOverloadForArg(baseName: baseName, argType: argType);
            if (hit != null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>
    /// Tries to match a single <paramref name="argType"/> against a generic-pattern overload
    /// of <paramref name="baseName"/>. Returns the non-variadic overload if found, otherwise null.
    /// </summary>
    private RoutineInfo? MatchGenericOverloadForArg(string baseName, TypeSymbol argType)
    {
        if (!argType.IsGenericResolution)
        {
            return null;
        }

        TypeSymbol? genericDef = argType switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };
        if (genericDef?.GenericParameters == null)
        {
            return null;
        }

        string genericArgName = RoutineInfo.GetTypeIdentity(type: genericDef);
        string genericRegistryKey = $"{baseName}#{genericArgName}";
        if (_routines.TryGetValue(key: genericRegistryKey,
                value: out RoutineInfo? genericOverload) &&
            !genericOverload.IsVariadic) // Skip variadic overloads — handled by variadic fallback
        {
            return genericOverload;
        }

        return null;
    }

    /// <summary>
    /// Structural candidate search over the free-overload list for <paramref name="baseName"/> (with the
    /// System-prefix fallback): matches positionally by full type identity. Only disambiguates when more
    /// than one overload exists; returns null otherwise.
    /// </summary>
    private RoutineInfo? MatchStructuralFreeOverload(string baseName, List<TypeSymbol> argTypes)
    {
        List<RoutineInfo>? overloadCandidates = FreeOverloads(baseName: baseName);
        if (overloadCandidates == null && !baseName.Contains(value: '.'))
        {
            overloadCandidates = FreeOverloads(baseName: $"System.{baseName}");
        }

        if (overloadCandidates is not { Count: > 1 })
        {
            return null;
        }

        return overloadCandidates.FirstOrDefault(predicate: candidate =>
            StructuralFreeOverloadMatches(candidate: candidate, argTypes: argTypes));
    }

    /// <summary>
    /// Returns true when <paramref name="candidate"/>'s parameters match <paramref name="argTypes"/>
    /// by count and full type identity (module-qualified, includes generic args).
    /// </summary>
    private static bool StructuralFreeOverloadMatches(RoutineInfo candidate,
        List<TypeSymbol> argTypes)
    {
        if (candidate.Parameters.Count != argTypes.Count)
        {
            return false;
        }

        for (int i = 0; i < argTypes.Count; i++)
        {
            if (RoutineInfo.GetTypeIdentity(type: candidate.Parameters[index: i].Type) !=
                RoutineInfo.GetTypeIdentity(type: argTypes[index: i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Looks up the routine registered under an exact <see cref="RoutineInfo.RegistryKey"/>.
    /// Unlike <see cref="LookupRoutineOverload"/> this applies no System-prefix or generic
    /// fallbacks — it answers "is this precise owner+name+signature slot occupied?", which
    /// reserved-variant collision detection needs to compare a generated variant against any
    /// hand-written routine sharing its key.
    /// </summary>
    public RoutineInfo? GetRoutineByExactKey(string registryKey)
    {
        return _routines.TryGetValue(key: registryKey, value: out RoutineInfo? routine)
            ? routine
            : null;
    }

    /// <summary>
    /// Looks up a routine by its full name. A routine's identity is (owner, bare-name) — the
    /// failable `!` is NOT part of the name, so a name maps to at most ONE routine and failability
    /// is an attribute read off that routine, never a lookup key. When <paramref name="isFailable"/>
    /// is given it filters the found routine (returns null on a failability mismatch) so a bare call
    /// can retry for the failable-only form; it never selects between two same-named variants
    /// (declaring both `foo` and `foo!` is a name collision, not two coexisting routines).
    /// </summary>
    /// <param name="fullName">The fully qualified name of the routine.</param>
    /// <param name="isFailable">If non-null, require the routine's failability to match.</param>
    /// <returns>The routine info if found, null otherwise.</returns>
    public RoutineInfo? LookupRoutine(string fullName, bool? isFailable = null)
    {
        RoutineInfo? routine = _routines.GetValueOrDefault(key: fullName) ??
                               _routineResolutions.GetValueOrDefault(key: fullName) ??
                               _routinesByQualifiedName.GetValueOrDefault(key: fullName) ??
                               (!fullName.Contains(value: '.')
                                   ? _routines.GetValueOrDefault(key: $"System.{fullName}")
                                   : null);

        if (routine == null)
        {
            return null;
        }

        routine = SurfaceStandIn(routine: routine);
        return routine;
    }

    /// <summary>
    /// The routine the code being analyzed calls in place of a shared free routine found by its name: its
    /// realm's surface routine called the same way (Mielia's generic <c>memvars</c> handing back its own list),
    /// when there is one, else the routine itself.
    /// </summary>
    private RoutineInfo SurfaceStandIn(RoutineInfo routine)
    {
        if (routine.SurfaceRealm != null || routine.OwnerType != null ||
            FreeOverloads(baseName: routine.BaseName) is not { } visible ||
            visible.Contains(item: routine))
        {
            return routine;
        }

        string shape = CallShape(routine: routine);
        return visible.FirstOrDefault(predicate: r => r.SurfaceRealm != null && CallShape(routine: r) == shape) ??
               routine;
    }

    /// <summary>
    /// Looks up a routine by its module-qualified name (e.g., "System.S8.add").
    /// </summary>
    public RoutineInfo? LookupRoutineByQualifiedName(string qualifiedName)
    {
        return _routinesByQualifiedName.GetValueOrDefault(key: qualifiedName);
    }

    /// <summary>
    /// Looks up a routine by its short name (without module prefix).
    /// Used by codegen when the AST has "Console.show" but the registry key is "IO.show".
    /// Falls back to a linear scan only when neither fast-path dictionaries find a match.
    /// </summary>
    public RoutineInfo? LookupRoutineByName(string name, bool? isFailable = null)
    {
        // Fast path: the primary _routines index covers the common case; fall back to a System prefix
        // and finally a targeted linear scan for codegen short-name lookups.
        if (_routines.TryGetValue(key: name, value: out RoutineInfo? found) &&
            found.OwnerType == null)
        {
            return found;
        }

        if (_routines.TryGetValue(key: $"System.{name}", value: out found) &&
            found.OwnerType == null)
        {
            return found;
        }

        // Fallback: targeted linear scan (rare; used only by codegen short-name lookups)
        return _routines.Values.FirstOrDefault(predicate: routine =>
            routine.Name == name && routine.OwnerType == null);
    }

    /// <summary>
    /// Finds a generic overload of a free function by name (e.g., show[T] for "show").
    /// Backed by <see cref="GenericFreeFunctions"/>, which scans the FreeOwnerKey store.
    /// </summary>
    /// <param name="name">The routine name (without generic params).</param>
    /// <param name="preferredArity">Expected argument count; -1 means any arity is acceptable.</param>
    /// <param name="includeForeign">When true, also bind foreign (C/LLVM) generic routines; those are
    /// only reachable via a realm-qualified call site.</param>
    /// <param name="module">When set, only a generic routine declared in this module.</param>
    public RoutineInfo? LookupGenericOverload(string name, int preferredArity = -1,
        bool includeForeign = false, string? module = null, Func<RoutineInfo, bool>? visible = null)
    {
        List<RoutineInfo> candidates = GenericFreeFunctions(name: name);
        if (module != null)
        {
            candidates = candidates.Where(predicate: c => c.Module == module).ToList();
        }

        // A generic routine of the same bare name in a module the calling file cannot see is another routine, not
        // an overload of the one the call names: it is left out before an overload is chosen.
        if (visible != null)
        {
            candidates = candidates.Where(predicate: visible).ToList();
        }

        // A foreign (C/LLVM) generic routine is only reachable via its realm qualifier — an unqualified
        // lookup must NOT bind it, or a bare call to a name shared with an intrinsic (the free
        // `atan2(y, x)` vs the `LLVM::atan2[T]` intrinsic) would fall through to the intrinsic and emit
        // an invalid `@llvm.atan2.<non-float>` (e.g. instantiated on a record type).
        // Realm-qualified call sites opt in with includeForeign:true.
        if (!includeForeign)
        {
            candidates = candidates.Where(predicate: c => !c.IsForeign).ToList();
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // Prefer non-variadic overloads matching the preferred arity first.
        RoutineInfo? arityMismatch = null;
        RoutineInfo? variadicFallback = null;
        foreach (RoutineInfo routine in candidates)
        {
            if (routine.IsVariadic)
            {
                variadicFallback ??= routine;
                continue;
            }

            if (preferredArity < 0 || routine.Parameters.Count == preferredArity)
            {
                return routine;
            }

            arityMismatch ??= routine;
        }

        return variadicFallback ?? arityMismatch;
    }

    /// <summary>
    /// Finds a variadic generic overload of a free function by name (e.g., show[T](values...: T) for "show").
    /// Backed by <see cref="GenericFreeFunctions"/>, which scans the FreeOwnerKey store.
    /// </summary>
    public RoutineInfo? LookupVariadicGenericOverload(string name)
    {
        return GenericFreeFunctions(name: name)
           .FirstOrDefault(predicate: routine => routine.IsVariadic);
    }

    /// <summary>
    /// Updates a routine with resolved parameters and return type.
    /// Used for external declarations that are registered in Phase 1 without params.
    /// </summary>
    /// <param name="routine">The routine to update.</param>
    /// <param name="parameters">The resolved parameters.</param>
    /// <param name="returnType">The resolved return type.</param>
    /// <param name="genericParameters">Updated generic parameters (may include implicit ones from protocol-as-type).</param>
    /// <param name="genericConstraints">Updated generic constraints (may include implicit ones from protocol-as-type).</param>
    public RoutineInfo? UpdateRoutine(RoutineInfo routine, List<ParamInfo> parameters,
        TypeSymbol? returnType, List<string>? genericParameters,
        List<GenericConstraintDeclaration>? genericConstraints)
    {
        string baseName = routine.BaseName;
        if (!_routines.ContainsKey(key: baseName))
        {
            return null;
        }

        TypeShapeVersion.Bump();

        // Create updated routine with resolved signature
        var updatedRoutine = new RoutineInfo(name: routine.Name)
        {
            Kind = routine.Kind,
            OwnerType = routine.OwnerType,
            MeType = routine.MeType,
            Parameters = parameters,
            ReturnType = returnType,
            IsFailable = routine.IsFailable,
            DeclaredMutation = routine.DeclaredMutation,
            MutationCategory = routine.MutationCategory,
            GenericParameters = genericParameters,
            GenericConstraints = genericConstraints,
            Visibility = routine.Visibility,
            Location = routine.Location,
            Documentation = routine.Documentation,
            Module = routine.Module,
            ModulePath = routine.ModulePath,
            Annotations = routine.Annotations,
            CallingConvention = routine.CallingConvention,
            IsVariadic = routine.IsVariadic,
            IsDangerous = routine.IsDangerous,
            FailableVariant = routine.FailableVariant,
            RecoveryOf = routine.RecoveryOf,
            SurfaceRealm = routine.SurfaceRealm,
            Recovery = routine.Recovery
        };

        // Replace base name entry
        SetRoutineEntry(key: baseName, routine: updatedRoutine);

        // Register with resolved RegistryKey for overload-specific lookup
        string registryKey = updatedRoutine.RegistryKey;
        if (registryKey != baseName)
        {
            SetRoutineEntry(key: registryKey, routine: updatedRoutine);
        }

        // Update the module-qualified name index
        string qualifiedName = updatedRoutine.QualifiedName;
        if (qualifiedName != baseName)
        {
            _routinesByQualifiedName[key: qualifiedName] = updatedRoutine;
        }

        // Update the routines-by-owner index if this is a memberRoutine
        if (routine.OwnerType != null)
        {
            UpdateRoutineByOwnerIndex(routine: routine,
                updatedRoutine: updatedRoutine,
                baseName: baseName);
        }

        // Update the free-function overload entry (now under FreeOwnerKey) — replace old instance by reference
        if (updatedRoutine.OwnerType == null)
        {
            UpdateFreeRoutineOverload(routine: routine,
                updatedRoutine: updatedRoutine,
                baseName: baseName);
        }

        return updatedRoutine;
    }

    /// <summary>Replaces the by-owner overload-list entry for a re-resolved member routine in place.</summary>
    private void UpdateRoutineByOwnerIndex(RoutineInfo routine, RoutineInfo updatedRoutine,
        string baseName)
    {
        string ownerKey = routine.OwnerType is GenericParameterTypeSymbol
            ? GenericOwnerKey
            : routine.OwnerType!.FullName;
        if (_routinesByOwner.TryGetValue(key: ownerKey,
                value: out Dictionary<string, List<RoutineInfo>>? byName) &&
            byName.TryGetValue(key: baseName, value: out List<RoutineInfo>? list))
        {
            int index = list.FindIndex(match: r => r.BaseName == baseName);
            if (index >= 0)
            {
                list[index: index] = updatedRoutine;
            }
        }
    }

    /// <summary>Replaces the FreeOwnerKey overload-list entry (by reference) for a re-resolved free routine.</summary>
    private void UpdateFreeRoutineOverload(RoutineInfo routine, RoutineInfo updatedRoutine,
        string baseName)
    {
        // The stored list itself, not the visible view of it: with a surface routine of the same name the view is a
        // filtered copy, and a change to it would be lost.
        if (!_routinesByOwner.TryGetValue(key: FreeOwnerKey,
                value: out Dictionary<string, List<RoutineInfo>>? byName) ||
            !byName.TryGetValue(key: baseName, value: out List<RoutineInfo>? overloadList))
        {
            return;
        }

        int idx = overloadList.FindIndex(match: r => ReferenceEquals(objA: r, objB: routine));
        if (idx >= 0)
        {
            overloadList[index: idx] = updatedRoutine;
        }
        else if (!overloadList.Contains(item: updatedRoutine))
        {
            overloadList.Add(item: updatedRoutine);
        }
    }

    /// <summary>
    /// Recursively unifies a specialized-receiver pattern (a memberRoutine's <c>MeType</c>, e.g.
    /// <c>List[Work[V]]</c>) against the concrete receiver (<c>List[Work[S64]]</c>), recording
    /// each memberRoutine generic parameter's binding (V → S64) into <paramref name="into"/>. Used so a
    /// member declared on a specialized generic instantiation resolves to a fully concrete memberRoutine.
    /// </summary>
    internal static void UnifyReceiverGenerics(TypeSymbol pattern, TypeSymbol concrete,
        List<string>? genericParams, Dictionary<string, TypeSymbol> into)
    {
        if (genericParams is not { Count: > 0 })
        {
            return;
        }

        if (pattern is GenericParameterTypeSymbol gp)
        {
            if (genericParams.Contains(item: gp.Name) && !into.ContainsKey(key: gp.Name) &&
                concrete is not GenericParameterTypeSymbol)
            {
                into[key: gp.Name] = concrete;
            }

            return;
        }

        // A Mielia entity's `me` is its shared handle (`Roamed[List[T]]` for `routine List[T].second()`), while the
        // owner it is called on is the entity itself (`List[Int]`): the handle's entity is the pattern.
        if (pattern is RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed, TypeArguments: [var handled] } &&
            concrete is not RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed })
        {
            UnifyReceiverGenerics(pattern: handled, concrete: concrete, genericParams: genericParams, into: into);
            return;
        }

        // A member written on a protocol pattern (`routine Emittable[Tuple[TKey, TValue]].to[Dict[TKey, TValue]]()`)
        // homed on a type that obeys it (`List[Tuple[S64, Text]]`) is unified against the protocol as that type obeys
        // it (`Emittable[Tuple[S64, Text]]`), not against the type's own arguments.
        if (pattern is ProtocolTypeSymbol { GenericDefinition: { } patternDef } &&
            !(concrete is ProtocolTypeSymbol { GenericDefinition: { } concreteDef } && concreteDef == patternDef) &&
            ObeyedProtocols(type: concrete)
               .FirstOrDefault(predicate: p => p is ProtocolTypeSymbol { GenericDefinition: { } obeyedDef } &&
                                               obeyedDef == patternDef) is { } obeyed)
        {
            UnifyReceiverGenerics(pattern: pattern, concrete: obeyed, genericParams: genericParams, into: into);
            return;
        }

        if (pattern.TypeArguments is { Count: > 0 } pArgs &&
            concrete.TypeArguments is { Count: > 0 } cArgs)
        {
            for (int i = 0; i < pArgs.Count && i < cArgs.Count; i++)
            {
                UnifyReceiverGenerics(pattern: pArgs[index: i],
                    concrete: cArgs[index: i],
                    genericParams: genericParams,
                    into: into);
            }
        }
    }

    /// <summary>
    /// Binds a routine's own type parameters that only a constraint names (<c>TElement</c> of
    /// <c>routine Retained[T].emitter() -> ... needs T obeys Emittable[TElement]</c>) from the conformance of a
    /// parameter already bound: <c>T</c> bound to <c>List[S64]</c>, which obeys <c>Emittable[S64]</c>, so
    /// <c>TElement</c> is <c>S64</c>. A protocol the bound type obeys through another (<c>Emittable</c> of an
    /// emitter) counts. The constraint's arguments are unified against the conformance's as patterns, so a nested
    /// one (<c>Emittable[Tuple[TKey, TValue]]</c>) binds its parts. Runs to a fixed point, since one binding can
    /// make another constraint's parameter known.
    /// </summary>
    internal void BindFromConformance(List<GenericConstraintDeclaration>? constraints,
        List<string>? genericParams, Dictionary<string, TypeSymbol> into)
    {
        if (constraints is not { Count: > 0 } || genericParams is not { Count: > 0 })
        {
            return;
        }

        bool bound;
        do
        {
            bound = false;
            foreach (GenericConstraintDeclaration constraint in constraints)
            {
                if (constraint.ConstraintType != ConstraintKind.Obeys ||
                    !into.TryGetValue(key: constraint.ParameterName, value: out TypeSymbol? known) ||
                    known is GenericParameterTypeSymbol || constraint.ConstraintTypes is not { } protocols)
                {
                    continue;
                }

                foreach (TypeExpression written in protocols)
                {
                    if (written.GenericArguments is not { Count: > 0 } writtenArgs ||
                        CanonicalProtocolDef(t: LookupType(name: written.Name)) is not { } protocolDef ||
                        ObeyedProtocols(type: RoamedHandleEntity(type: known))
                           .FirstOrDefault(predicate: p =>
                                ReferenceEquals(objA: CanonicalProtocolDef(t: p), objB: protocolDef)) is not
                            { TypeArguments: { } conformanceArgs })
                    {
                        continue;
                    }

                    for (int i = 0; i < writtenArgs.Count && i < conformanceArgs.Count; i++)
                    {
                        int before = into.Count;
                        UnifyWrittenPattern(pattern: writtenArgs[index: i], concrete: conformanceArgs[index: i],
                            genericParams: genericParams, into: into);
                        bound |= into.Count > before;
                    }
                }
            }
        } while (bound);
    }

    /// <summary>The entity a shared handle stands for (<c>E</c> of <c>Roamed[E]</c>), else the type itself: the handle
    /// obeys what the entity obeys.</summary>
    private static TypeSymbol RoamedHandleEntity(TypeSymbol type)
    {
        return type is RecordTypeSymbol
        {
            GenericDefinition.Name: RuntimeContract.Roamed, TypeArguments: [EntityTypeSymbol entity]
        }
            ? entity
            : type;
    }

    /// <summary>Unifies a written type pattern of a constraint (<c>TElement</c>, <c>Tuple[TKey, TValue]</c>) against a
    /// concrete type, recording each of <paramref name="genericParams"/> it binds.</summary>
    private static void UnifyWrittenPattern(TypeExpression pattern, TypeSymbol concrete, List<string> genericParams,
        Dictionary<string, TypeSymbol> into)
    {
        if (pattern.GenericArguments is not { Count: > 0 } parts)
        {
            if (genericParams.Contains(item: pattern.Name) && !into.ContainsKey(key: pattern.Name) &&
                concrete is not GenericParameterTypeSymbol)
            {
                into[key: pattern.Name] = concrete;
            }

            return;
        }

        if (concrete.TypeArguments is not { } concreteParts)
        {
            return;
        }

        for (int i = 0; i < parts.Count && i < concreteParts.Count; i++)
        {
            UnifyWrittenPattern(pattern: parts[index: i], concrete: concreteParts[index: i],
                genericParams: genericParams, into: into);
        }
    }

    /// <summary>
    /// True when two routines carry the same set of <c>needs Me …</c> gate constraints (compared by
    /// kind + constraint-type names, order-insensitive). Differently-gated same-signature protocol
    /// defaults are DISTINCT overloads and must not dedup each other in the owner memberRoutine list.
    /// </summary>
    /// <param name="a">First routine to compare.</param>
    /// <param name="b">Second routine to compare.</param>
    private static bool SameMeConstraintSet(RoutineInfo a, RoutineInfo b)
    {
        static List<string> MeGates(RoutineInfo r)
        {
            return (r.GenericConstraints ?? []).Where(predicate: c => c.ParameterName == "Me")
                                               .Select(selector: c =>
                                                    $"{c.ConstraintType}:{string.Join(separator: ",", values: (c.ConstraintTypes ?? []).Select(selector: t => t.Name))}")
                                               .OrderBy(keySelector: s => s,
                                                    comparer: StringComparer.Ordinal)
                                               .ToList();
        }

        List<string> ga = MeGates(r: a);
        List<string> gb = MeGates(r: b);
        return ga.Count == gb.Count && ga.SequenceEqual(second: gb);
    }

    /// <summary>
    /// Picks the most-specific of several same-name candidate routines for a concrete implementer:
    /// among those whose <c>needs Me …</c> constraints the implementer satisfies, the one with the
    /// MOST such constraints wins (an unconstrained body is the least-specific fallback). Ties and
    /// the no-satisfied-candidate case fall back to the first candidate.
    /// </summary>
    private RoutineInfo? SelectMostSpecificForImplementer(List<RoutineInfo> candidates,
        TypeSymbol implementer)
    {
        RoutineInfo? best = null;
        int bestScore = -1;
        foreach (RoutineInfo candidate in candidates)
        {
            List<GenericConstraintDeclaration> meConstraints = candidate.GenericConstraints
              ?.Where(predicate: c => c.ParameterName == "Me")
               .ToList() ?? [];
            if (!meConstraints.All(predicate: c =>
                    ImplementerSatisfiesConstraint(implementer: implementer, constraint: c)))
            {
                continue; // some Me-constraint is unmet — this body doesn't apply
            }

            if (meConstraints.Count > bestScore)
            {
                bestScore = meConstraints.Count;
                best = candidate;
            }
        }

        return best ?? candidates.FirstOrDefault();
    }

    /// <summary>
    /// The creator of the plain type <paramref name="type"/> that has type parameters of its own
    /// (<c>Unknown(from: T)</c>), bound for concrete <paramref name="argTypes"/>: each parameter type is matched
    /// against its argument's type, and the first creator whose <c>needs</c> lines hold is the one. A creator
    /// written for exactly these types wins over them. Null when none fits.
    /// </summary>
    public RoutineInfo? ResolveCreatorWithOwnTypeParameters(TypeSymbol type, IReadOnlyList<TypeSymbol> argTypes)
    {
        if (type.IsGenericDefinition || type.TypeArguments is { Count: > 0 })
        {
            return null;
        }

        var candidates = new List<RoutineInfo>();
        CollectCreatorCandidates(type: type, candidates: candidates);

        // A creator written for exactly these argument types (`Unknown(from: Unknown)`) comes before any with
        // type parameters.
        if (candidates.FirstOrDefault(predicate: c =>
                c.GenericParameters is not { Count: > 0 } && c.Parameters.Count == argTypes.Count &&
                c.Parameters.Select(selector: p => p.Type.FullName)
                 .SequenceEqual(second: argTypes.Select(selector: a => a.FullName))) is { } exact)
        {
            return exact;
        }

        foreach (RoutineInfo candidate in candidates)
        {
            if (candidate.GenericParameters is not { Count: > 0 } parameters ||
                candidate.Parameters.Count != argTypes.Count)
            {
                continue;
            }

            var bound = new Dictionary<string, TypeSymbol>(comparer: StringComparer.Ordinal);
            bool fits = true;
            for (int i = 0; i < argTypes.Count && fits; i++)
            {
                fits = BindTypeParameters(pattern: candidate.Parameters[index: i].Type,
                    actual: argTypes[index: i],
                    bound: bound);
            }

            if (!fits || parameters.Any(predicate: p => !bound.ContainsKey(key: p)))
            {
                continue;
            }

            List<TypeSymbol> arguments = parameters.Select(selector: p => bound[key: p])
                                                   .ToList();
            if (RoutineConstraintsHold(routine: candidate, typeArguments: arguments))
            {
                return GetOrCreateRoutineResolution(genericDef: candidate, typeArguments: arguments);
            }
        }

        return null;
    }

    /// <summary>Matches a parameter type that may name type parameters against a concrete argument type, recording
    /// what each type parameter stands for. False when the two cannot be the same type.</summary>
    private static bool BindTypeParameters(TypeSymbol pattern, TypeSymbol actual,
        Dictionary<string, TypeSymbol> bound)
    {
        if (pattern is GenericParameterTypeSymbol parameter)
        {
            if (bound.TryGetValue(key: parameter.Name, value: out TypeSymbol? earlier))
            {
                return earlier.FullName == actual.FullName;
            }

            bound[key: parameter.Name] = actual;
            return true;
        }

        if (pattern.TypeArguments is not { Count: > 0 } patternArguments)
        {
            return pattern.FullName == actual.FullName;
        }

        static TypeSymbol? DefinitionOf(TypeSymbol type)
        {
            return type switch
            {
                RecordTypeSymbol record => record.GenericDefinition,
                EntityTypeSymbol entity => entity.GenericDefinition,
                ProtocolTypeSymbol protocol => protocol.GenericDefinition,
                _ => null
            };
        }

        TypeSymbol? patternDefinition = DefinitionOf(type: pattern);
        if (patternDefinition == null || DefinitionOf(type: actual)?.FullName != patternDefinition.FullName ||
            actual.TypeArguments is not { } actualArguments || actualArguments.Count != patternArguments.Count)
        {
            return false;
        }

        for (int i = 0; i < patternArguments.Count; i++)
        {
            if (!BindTypeParameters(pattern: patternArguments[index: i], actual: actualArguments[index: i],
                    bound: bound))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether every <c>needs</c> line of <paramref name="routine"/> holds for its own type parameters
    /// bound to <paramref name="typeArguments"/>, in order. A type argument that is itself a type parameter of a
    /// body not yet made concrete holds every line: the instance made for it checks again.</summary>
    public bool RoutineConstraintsHold(RoutineInfo routine, IReadOnlyList<TypeSymbol> typeArguments)
    {
        if (routine.GenericConstraints is not { Count: > 0 } constraints ||
            routine.GenericParameters is not { Count: > 0 } parameters)
        {
            return true;
        }

        foreach (GenericConstraintDeclaration constraint in constraints)
        {
            int slot = parameters.IndexOf(item: constraint.ParameterName);
            if (slot >= 0 && slot < typeArguments.Count &&
                typeArguments[index: slot] is not GenericParameterTypeSymbol &&
                !ImplementerSatisfiesConstraint(implementer: typeArguments[index: slot], constraint: constraint))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when a concrete implementer type satisfies a single <c>needs Me …</c> constraint used to
    /// gate a protocol-default body (the kind constraints <c>is variant/choice/flags/record/entity</c>
    /// plus <c>obeys P</c>).
    /// </summary>
    private bool ImplementerSatisfiesConstraint(TypeSymbol implementer,
        GenericConstraintDeclaration constraint)
    {
        return constraint.ConstraintType switch
        {
            ConstraintKind.VariantType => implementer is VariantTypeSymbol,
            ConstraintKind.ChoiceType => implementer is ChoiceTypeSymbol,
            ConstraintKind.FlagsType => implementer is FlagsTypeSymbol,
            ConstraintKind.TupleType => implementer is TupleTypeSymbol,
            ConstraintKind.RoutineType => implementer is RoutineTypeSymbol,
            ConstraintKind.Crashable => implementer is CrashableTypeSymbol,
            ConstraintKind.RedirectType =>
                // A field-less aggregate: an empty record, or a scalar kind (choice/flags carry no
                // member variables). Its `allmemvarof` is empty, so the base field-walk is degenerate.
                implementer switch
                {
                    RecordTypeSymbol r => r.MemberVariables.Count == 0,
                    EntityTypeSymbol e => e.MemberVariables.Count == 0,
                    _ => false
                },
            ConstraintKind.EntityType =>
                // `is EntityType` — an entity.
                implementer is EntityTypeSymbol,
            ConstraintKind.OwningValueType =>
                // A value aggregate that holds an entity: copied never, so its derives walk its members.
                implementer is RecordTypeSymbol and not VariantTypeSymbol && IsEntityKind(type: implementer),
            ConstraintKind.RecordType =>
                // `is RecordType` — a value record. A crashable is one, so it takes the record derives
                // (copy, field-walk `destruct`); its crashable-specific members (represent/diagnose/
                // crash_message) still come from HandleCrashable via DispatchByOwnerType, which routes by
                // owner type before any template.
                implementer is RecordTypeSymbol,
            ConstraintKind.Obeys =>
                // TypeObeysProtocol folds in the reflexive marker-protocol rule, so no separate check here.
                constraint.ConstraintTypes?.All(predicate: p =>
                    TypeObeysProtocol(type: implementer, protocolName: p.Name)) ?? true,
            ConstraintKind.AnyType =>
                // `is TypeName` — a bare type-parameter declaration; satisfied by every type.
                true,
            _ => true
        };
    }

    /// <summary>
    /// Registers an auto-derive template captured directly from a stdlib <c>@overridable/@override
    /// routine T.MemberRoutine()</c> declaration: the owner type-parameter name (<c>T</c>), the memberRoutine's
    /// kind gate constraints (<c>needs T is VariantType/…</c>), and its AST body. Several
    /// same-signature templates coexist (distinguished by their gate set) because selection is
    /// per-type at SYNTHESIS time — this store never goes through the signature-keyed registry.
    /// </summary>
    /// <summary>The default-impl member routine named <paramref name="memberRoutineName"/> declared on a bare
    /// generic-param owner (`routine T.m()`), or null. Found under the canonical GenericOwnerKey in
    /// _routinesByOwner — the by-name resolution path that replaced the old separate _universalMemberRoutines index.
    /// First overload wins (matching the prior first-registration-wins TryAdd).</summary>
    private RoutineInfo? DefaultMemberRoutine(string memberRoutineName, TypeSymbol forType)
    {
        if (!_routinesByOwner.TryGetValue(key: GenericOwnerKey,
                value: out Dictionary<string, List<RoutineInfo>>? byName) ||
            !byName.TryGetValue(key: memberRoutineName, value: out List<RoutineInfo>? list) ||
            list.Count == 0)
        {
            return null;
        }

        // A receiver whose kind is still open (a generic parameter, a protocol or its self type, whose
        // implementer may be any kind) cannot be checked against the kind gates yet; it takes the first
        // default, as before.
        if (forType is GenericParameterTypeSymbol or ProtocolTypeSymbol or ProtocolSelfTypeSymbol
            or TypeParameterPlaceholder)
        {

            return list[index: 0];
        }

        // A derive name (`represent`, `destruct`, `count`, ...): the registered default is only a stub, and the
        // body is chosen per receiver from the derive templates by kind. It applies when one of those
        // templates fits the receiver. `count` has only the choice and flags templates, so it is not a
        // `count` of a `Retained[List[S64]]`, whose call must be forwarded to the list instead; binding it
        // anyway called a routine whose body can never be built for that receiver (declared, called, never
        // defined). A field-less record such as `Hijacked` does fit the record `destruct` template.
        if (HasDeriveTemplate(name: memberRoutineName))
        {
            return list.FirstOrDefault(predicate: candidate =>
                GetDeriveTemplate(name: memberRoutineName,
                    arity: candidate.Parameters.Count,
                    forType: forType) != null);
        }

        // Any other default takes a concrete receiver only when its own kind gates allow it
        // (`routine T.modify() needs EntityType T` is not a routine of a record). Among the defaults whose every
        // `needs` line holds (`obeys` lines too), the most specific is the one: more kind gates, then more `obeys`
        // lines (`routine T.kept_equal() needs T obeys Equatable` over the one for any type).
        RoutineInfo? fullyHeld = MostSpecific(variants: list,
            holds: candidate => (candidate.GenericConstraints ?? [])
               .All(predicate: line => line.ConstraintType != ConstraintKind.Obeys ||
                                       ImplementerSatisfiesConstraint(implementer: forType, constraint: line)) &&
                                DeriveKindGates(constraints: candidate.GenericConstraints)
                                   .All(predicate: gate =>
                                        ImplementerSatisfiesConstraint(implementer: forType, constraint: gate)));
        return fullyHeld ?? list.FirstOrDefault(predicate: candidate =>
            DeriveKindGates(constraints: candidate.GenericConstraints)
               .All(predicate: gate => ImplementerSatisfiesConstraint(implementer: forType, constraint: gate)));
    }

    /// <summary>The free-function (owner-less) overload list for <paramref name="baseName"/>, or null —
    /// stored under the canonical FreeOwnerKey in _routinesByOwner (replaced the old _routineOverloads).</summary>
    /// <summary>Whether the shared library (no realm's surface) declares a free routine of this base name.</summary>
    internal bool HasSharedFreeRoutine(string baseName)
    {
        return _routinesByOwner.TryGetValue(key: FreeOwnerKey,
                   value: out Dictionary<string, List<RoutineInfo>>? byName) &&
               byName.TryGetValue(key: baseName, value: out List<RoutineInfo>? list) &&
               list.Any(predicate: r => r.SurfaceRealm == null);
    }

    private List<RoutineInfo>? FreeOverloads(string baseName)
    {
        return _routinesByOwner.TryGetValue(key: FreeOwnerKey,
                   value: out Dictionary<string, List<RoutineInfo>>? byName) &&
               byName.TryGetValue(key: baseName, value: out List<RoutineInfo>? list)
            ? VisibleOverloads(overloads: list)
            : null;
    }

    /// <summary>Generic-definition free functions with the given bare name — filtered off
    /// the FreeOwnerKey store (which is keyed by BaseName = Module.Name), replacing the old separate
    /// _genericFreeFunctions by-Name index. Matches the old semantics (all modules' same-named generics).</summary>
    /// <summary>
    /// Finds a CONCRETE free-routine overload by (bare name, exact argument-type identity) via the
    /// free-overload index — which folds every owner-less routine regardless of its declaring module.
    /// This reaches imported-module free routines (BaseName = <c>Module.name</c>) that the module-blind
    /// <c>{name}#…</c> / <c>System.{name}#…</c> keys in <see cref="LookupRoutineOverload"/> cannot. Matches
    /// on full type identity (never assignability), so it only binds a genuinely exact overload.
    /// </summary>
    private RoutineInfo? MatchFreeOverloadByArgTypes(string baseName, List<TypeSymbol> argTypes)
    {
        string bareName = baseName;
        if (baseName.Contains(value: '.'))
        {
            // An OWNER-qualified base name (`Work[T].waitfor`, `Point.foo`) is a MEMBER-routine
            // lookup — it must NOT fall to a same-named FREE routine (that mis-bound the member
            // `Work[T].waitfor` call to the free `waitfor(duration:)`). Only a MODULE-qualified name
            // (`Numerics.atan2`) or a bare name denotes a free routine. Distinguish by the prefix: a
            // generic owner carries `[`, and a non-generic owner resolves as a registered TYPE.
            string prefix = baseName[..baseName.LastIndexOf(value: '.')];
            // A module path of several parts (`Text/Patterns`) names a module even when its first part is also a
            // type's name.
            bool modulePath = prefix.Contains(value: '/') && !prefix.Contains(value: '[');
            if (!modulePath && (prefix.Contains(value: '[') || LookupType(name: prefix) != null))
            {
                return null;
            }

            bareName = baseName[(baseName.LastIndexOf(value: '.') + 1)..];
        }

        if (!_routinesByOwner.TryGetValue(key: FreeOwnerKey,
                value: out Dictionary<string, List<RoutineInfo>>? byName))
        {
            return null;
        }

        string[]? want = null;
        RoutineInfo? withDefaults = null;
        foreach (List<RoutineInfo> overloads in FreeOverloadListsNamed(byName: byName, name: bareName))
        foreach (RoutineInfo routine in VisibleOverloads(overloads: overloads))
        {
            if (routine.Name != bareName || routine.IsGenericDefinition ||
                !TakesLeadingArguments(routine: routine, count: argTypes.Count))
            {
                continue;
            }

            want ??= argTypes.Select(selector: RoutineInfo.GetTypeIdentity).ToArray();
            if (!LeadingParameterTypesAre(routine: routine, identities: want))
            {
                continue;
            }

            // An overload with exactly this many parameters is the one meant. One whose later parameters have
            // defaults (`show(value: Text, end: Text = "\n")` for `show(text)`) takes the call otherwise,
            // before a routine of its own generic parameters (`show[T]`) does.
            if (routine.Parameters.Count == argTypes.Count)
            {
                return routine;
            }

            withDefaults ??= routine;
        }

        return withDefaults;
    }

    /// <summary>Whether the first parameters of <paramref name="routine"/> have exactly these type identities.</summary>
    private static bool LeadingParameterTypesAre(RoutineInfo routine, string[] identities)
    {
        for (int i = 0; i < identities.Length; i++)
        {
            if (RoutineInfo.GetTypeIdentity(type: routine.Parameters[index: i].Type) != identities[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="routine"/> has at least <paramref name="count"/> parameters and every one
    /// after the first <paramref name="count"/> has a default value.</summary>
    private static bool TakesLeadingArguments(RoutineInfo routine, int count)
    {
        return routine.Parameters.Count >= count &&
               routine.Parameters.Skip(count: count).All(predicate: p => p.HasDefaultValue);
    }

    private List<RoutineInfo> GenericFreeFunctions(string name)
    {
        return _routinesByOwner.TryGetValue(key: FreeOwnerKey,
            value: out Dictionary<string, List<RoutineInfo>>? byName)
            ? FreeOverloadListsNamed(byName: byName, name: name)
             .SelectMany(selector: VisibleOverloads)
             .Where(predicate: r => r.Name == name && r.IsGenericDefinition)
             .ToList()
            : [];
    }

    /// <summary>
    /// All non-variadic generic free-routine overloads of <paramref name="name"/> whose parameter
    /// count equals <paramref name="arity"/>. Multiple generic overloads may share a name and arity,
    /// distinguished ONLY by parameter type (e.g. a `Guarded[T, P]` context vs a `Roamed[T]` context);
    /// overload resolution tries each candidate's type-argument inference to pick the one that unifies.
    /// </summary>
    public List<RoutineInfo> GenericOverloadsByArity(string name, int arity)
    {
        return GenericFreeFunctions(name: name)
              .Where(predicate: r => !r.IsVariadic && r.Parameters.Count == arity)
              .ToList();
    }

    /// <summary>
    /// Registers an auto-derive template body for <paramref name="memberRoutine"/>, keyed by
    /// <paramref name="ownerParam"/> (the T placeholder), <paramref name="arity"/>, and the kind
    /// gate constraints extracted from <paramref name="constraints"/>. Duplicate registrations
    /// (same arity and gate set) are silently ignored to allow re-runs across passes.
    /// </summary>
    /// <param name="memberRoutine">The derive member routine name (e.g. <c>represent</c>).</param>
    /// <param name="ownerParam">The generic parameter name standing in for the owner type.</param>
    /// <param name="arity">The parameter count of the template.</param>
    /// <param name="constraints">Generic constraints; kind gates are extracted for per-type selection.</param>
    /// <param name="body">The template AST body to splice at synthesis time.</param>
    public void RegisterDeriveTemplate(string memberRoutine, string ownerParam, int arity,
        List<GenericConstraintDeclaration>? constraints, Statement body, string? realm = null)
    {
        // A realm's own derive (Mielia's `all_cases` giving its own `List`) is kept apart from the shared one,
        // under the realm's key, and serves only that realm's types.
        memberRoutine = DeriveTemplateKey(name: memberRoutine, realm: realm);
        if (!_deriveTemplates.TryGetValue(key: memberRoutine,
                value: out
                List<(string, int, List<GenericConstraintDeclaration>, Statement)>? list))
        {
            list = [];
            _deriveTemplates[key: memberRoutine] = list;
        }

        // The kind gates select the template, and `obeys` lines are kept beside them: two templates for the same
        // kind (one for any type, one `needs T obeys Equatable`) are told apart by them (see GetDeriveTemplate).
        List<GenericConstraintDeclaration> gates = DeriveKindGates(constraints: constraints);
        gates.AddRange(collection: (constraints ?? []).Where(predicate: c => c.ConstraintType == ConstraintKind.Obeys));
        string gateKey = DeriveGateKey(gates: gates);
        // Dedup by (arity, gate set): several same-name templates coexist — kind-gated overrides
        // (different gates) and, for `hash`, the fast `hash()` vs keyed `hash(k0, k1)` forms
        // (different arity, same gates).
        if (list.Any(predicate: e => e.Item2 == arity && DeriveGateKey(gates: e.Item3) == gateKey))
        {
            return; // already captured (re-run across passes)
        }

        list.Add(item: (ownerParam, arity, gates, body));
    }

    private const char RealmDeriveSeparator = '~';

    /// <summary>
    /// The realm whose derives a type takes: the language of the file that declares it (a choice written in a
    /// <c>.mie</c> file takes Mielia's <c>all_cases</c>, even in a build whose ambient realm is Revare's), else
    /// the type's own realm.
    /// </summary>
    public string DeriveRealmOf(TypeSymbol type)
    {
        return type.Location?.FileName is { } file && Builder.Frontends.Languages.HasSourceExtension(fileName: file)
            ? Builder.Frontends.Languages.RealmOf(fileName: file)
            : type.Realm;
    }

    private static string DeriveTemplateKey(string name, string? realm)
    {
        return realm == null
            ? name
            : $"{realm}{RealmDeriveSeparator}{name}";
    }

    /// <summary>Whether <paramref name="realm"/> writes its own derive called <paramref name="name"/>.</summary>
    public bool HasRealmDeriveTemplate(string name, string realm)
    {
        return _deriveTemplates.ContainsKey(key: DeriveTemplateKey(name: name, realm: realm));
    }

    /// <summary>True when a universal auto-derive template (<c>@overridable routine T.&lt;name&gt;()</c>) is
    /// registered for <paramref name="name"/> — i.e. a body exists for the everywhere-derive registration to
    /// fill. Guards generic stub registration so a member with no universal body is never stubbed.</summary>
    public bool HasDeriveTemplate(string name)
    {
        return _deriveTemplates.ContainsKey(key: name);
    }

    /// <summary>
    /// Selects the most-specific auto-derive template for <paramref name="forType"/>: among the
    /// candidates whose kind gates (<c>needs T is VariantType/…</c>) the type satisfies, the one
    /// with the MOST gates wins; the unconstrained base is the fallback. Returns the owner
    /// type-parameter name (for the T→type substitution) and the template body.
    /// </summary>
    /// <param name="name">The derive member routine name to look up.</param>
    /// <param name="arity">The parameter count to filter by.</param>
    /// <param name="forType">The concrete type being derived for; used to evaluate kind gate constraints.</param>
    public (string OwnerParam, Statement Body)? GetDeriveTemplate(string name, int arity,
        TypeSymbol forType)
    {
        // A type of a realm with its own derive of this name takes that one.
        string realm = DeriveRealmOf(type: forType);
        if (realm != AmbientRealm &&
            !name.Contains(value: RealmDeriveSeparator) &&
            GetDeriveTemplate(name: DeriveTemplateKey(name: name, realm: realm), arity: arity,
                forType: forType) is { } own)
        {
            return own;
        }

        if (!_deriveTemplates.TryGetValue(key: name,
                value: out
                List<(string, int, List<GenericConstraintDeclaration>, Statement)>? list))
        {
            return null;
        }

        (string, Statement)? best = null;
        int bestScore = -1;
        foreach ((string ownerParam, int tArity, List<GenericConstraintDeclaration> gates,
                     Statement body) in list)
        {
            if (tArity != arity)
            {
                continue;
            }

            List<GenericConstraintDeclaration> kindGates = DeriveKindGates(constraints: gates);
            if (!kindGates.All(predicate: g =>
                    ImplementerSatisfiesConstraint(implementer: forType, constraint: g)))
            {
                continue;
            }

            // An `obeys` line decides only between templates of one kind: with no sibling for the same kind it is
            // not a gate (the field-walk `eq` serves every record), with one it picks the template whose lines
            // hold, the one asking more winning.
            List<GenericConstraintDeclaration> obeysLines =
                gates.Where(predicate: g => g.ConstraintType == ConstraintKind.Obeys).ToList();
            bool hasSibling = list.Any(predicate: other => other.Item2 == arity && !ReferenceEquals(objA: other.Item4, objB: body) &&
                                                           DeriveGateKey(gates: DeriveKindGates(constraints: other.Item3)) ==
                                                           DeriveGateKey(gates: kindGates));
            if (hasSibling && !obeysLines.All(predicate: g =>
                    ImplementerSatisfiesConstraint(implementer: forType, constraint: g)))
            {
                continue;
            }

            int score = kindGates.Count * 100 + (hasSibling ? obeysLines.Count : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = (ownerParam, body);
            }
        }

        return best;
    }

    /// <summary>The kind gate constraints (<c>is VariantType/choice/flags/…</c>) that drive
    /// per-type derive selection. Obeys/other constraints are ignored for gating.</summary>
    /// <summary>
    /// The implementations of one routine split by the KIND of a type argument: same signature, each with its
    /// own <c>needs</c> (<c>@overridable</c> base with <c>needs AnyType T</c>, <c>@override</c> ones with
    /// <c>needs EntityType T</c> / <c>needs VariantType T</c>). They share one registry key, so the registry holds
    /// one of them; the full set is kept here, keyed by that registry key. A concrete owner gets the most
    /// specific one whose <c>needs</c> hold: <see cref="SelectKindVariant"/> for the call-site constraint check,
    /// and the monomorphizer ranks the bodies the same way.
    /// </summary>
    private readonly Dictionary<string, List<RoutineInfo>> _kindVariants = new(comparer: StringComparer.Ordinal);

    /// <summary>Whether <paramref name="routine"/> is one implementation of a kind-split routine
    /// (<c>@overridable</c> / <c>@override</c> on a routine of a generic type), or of a routine split by an owner
    /// parameter's <c>needs P in [...]</c> (<see cref="IsPolicySplit"/>).</summary>
    internal static bool IsKindVariant(RoutineInfo routine)
    {
        return routine.Annotations.Contains(value: "overridable") || routine.Annotations.Contains(value: "override") ||
               IsPolicySplit(routine: routine);
    }

    /// <summary>Whether <paramref name="routine"/> is gated by a <c>needs P in [...]</c> on a parameter of its generic
    /// owner. Several such routines of one name may coexist when their sets do not overlap, each with its own return
    /// type (<c>Guarded[T, TPolicy].view()</c>: a lock-free <c>Viewing[T]</c> for <c>ReadOnly</c>, what <c>using</c>
    /// opens for <c>MultiRead</c>). The owner's type arguments pick one (<see cref="SelectKindVariant"/>).</summary>
    internal static bool IsPolicySplit(RoutineInfo routine)
    {
        return routine.OwnerType is { GenericParameters: { Count: > 0 } ownerParams } &&
               (routine.GenericConstraints ?? []).Any(predicate: c =>
                   c.ConstraintType == ConstraintKind.TypeEquality && ownerParams.Contains(item: c.ParameterName));
    }

    /// <summary>Whether every owner-parameter <c>needs P in [...]</c> of <paramref name="memberRoutine"/> holds for
    /// <paramref name="ownerType"/>'s type arguments. A parameter still generic holds.</summary>
    private static bool OwnerTypeEqualitySatisfied(RoutineInfo memberRoutine, TypeSymbol ownerType)
    {
        List<string>? paramNames = ownerType switch
        {
            RecordTypeSymbol { GenericDefinition: { } recordDef } => recordDef.GenericParameters,
            EntityTypeSymbol { GenericDefinition: { } entityDef } => entityDef.GenericParameters,
            _ => null
        };
        List<TypeSymbol>? args = ownerType.TypeArguments;
        if (paramNames is null || args is null)
        {
            return true;
        }

        foreach (GenericConstraintDeclaration c in memberRoutine.GenericConstraints ?? [])
        {
            int index = paramNames.IndexOf(item: c.ParameterName);
            if (c.ConstraintType != ConstraintKind.TypeEquality || index < 0 || index >= args.Count ||
                args[index: index] is GenericParameterTypeSymbol)
            {
                continue;
            }

            TypeSymbol bound = args[index: index];
            if (!(c.ConstraintTypes ?? []).Any(predicate: t => t.Name == bound.Name || t.Name == bound.BareName))
            {
                return false;
            }
        }

        return true;
    }

    private void RecordKindVariants(string registryKey, RoutineInfo existing, RoutineInfo incoming)
    {
        if (!IsKindVariant(routine: existing) || !IsKindVariant(routine: incoming) ||
            ConstraintKey(routine: existing) == ConstraintKey(routine: incoming))
        {
            return;
        }

        if (!_kindVariants.TryGetValue(key: registryKey, value: out List<RoutineInfo>? variants))
        {
            variants = [existing];
            _kindVariants[key: registryKey] = variants;
        }

        // A routine registered again (a warm rebuild re-reads its file) replaces its earlier self.
        string incomingKey = ConstraintKey(routine: incoming);
        variants.RemoveAll(match: v => ConstraintKey(routine: v) == incomingKey);
        variants.Add(item: incoming);
    }

    internal static string ConstraintKey(RoutineInfo routine)
    {
        return string.Join(separator: "&",
            values: (routine.GenericConstraints ?? [])
                   .Select(selector: c =>
                        $"{c.ParameterName}:{c.ConstraintType}:" +
                        string.Join(separator: ",", values: (c.ConstraintTypes ?? []).Select(selector: t => t.Name)))
                   .OrderBy(keySelector: s => s, comparer: StringComparer.Ordinal));
    }

    /// <summary>
    /// The implementation of a kind-split routine that applies to <paramref name="owner"/>: the one with the most
    /// kind gates (<c>needs EntityType T</c> beats <c>needs AnyType T</c>) among those whose <c>needs</c> hold for
    /// its type arguments. When none applies (an entity element that is not Copyable), the one for the owner's
    /// KIND, so the call is checked against what that kind needs and the error names it. <paramref name="routine"/>
    /// itself when it is not kind-split.
    /// </summary>
    public RoutineInfo SelectKindVariant(RoutineInfo routine, TypeSymbol? owner)
    {
        if (owner == null ||
            !_kindVariants.TryGetValue(key: RealmRoutineKey(routine: routine.GenericDefinition ?? routine),
                value: out List<RoutineInfo>? variants))
        {
            return routine;
        }

        return MostSpecific(variants: variants,
                   holds: v => OwnerConstraintsSatisfied(memberRoutine: v, ownerType: owner) &&
                               OwnerTypeEqualitySatisfied(memberRoutine: v, ownerType: owner)) ??
               MostSpecific(variants: variants, holds: v => OwnerConstraintsSatisfied(memberRoutine: v, ownerType: owner)) ??
               MostSpecific(variants: variants, holds: v => OwnerKindGatesSatisfied(memberRoutine: v, ownerType: owner)) ??
               routine;
    }

    private static RoutineInfo? MostSpecific(List<RoutineInfo> variants, Func<RoutineInfo, bool> holds)
    {
        RoutineInfo? best = null;
        int bestScore = -1;
        foreach (RoutineInfo v in variants)
        {
            if (!holds(arg: v))
            {
                continue;
            }

            // Kind gates first, then `obeys` lines: among implementations for the same kind, one that asks more of
            // the type (`needs T obeys Equatable`) is the more specific one, whatever order they were declared in.
            int obeysLines = (v.GenericConstraints ?? []).Count(predicate: c => c.ConstraintType == ConstraintKind.Obeys);
            int score = DeriveKindGates(constraints: v.GenericConstraints).Count * 100 + obeysLines;
            if (score > bestScore)
            {
                best = v;
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>Whether the KIND gates of <paramref name="memberRoutine"/> (<c>needs EntityType T</c>, …) hold for
    /// <paramref name="ownerType"/>'s type arguments, its <c>obeys</c> constraints aside.</summary>
    private bool OwnerKindGatesSatisfied(RoutineInfo memberRoutine, TypeSymbol ownerType)
    {
        List<GenericConstraintDeclaration> gates = DeriveKindGates(constraints: memberRoutine.GenericConstraints);
        if (gates.Count == 0)
        {
            return true;
        }

        var gatesOnly = new RoutineInfo(name: memberRoutine.Name)
        {
            OwnerType = memberRoutine.OwnerType, GenericConstraints = gates
        };
        return OwnerConstraintsSatisfied(memberRoutine: gatesOnly, ownerType: ownerType);
    }

    /// <summary>Whether the kind gates of <paramref name="routine"/>'s definition (<c>needs RecordType T</c> on a
    /// <c>List[T]</c> routine) hold for <paramref name="owner"/>'s type arguments.</summary>
    public bool OwnerKindGatesAdmit(RoutineInfo routine, TypeSymbol owner)
    {
        return OwnerKindGatesSatisfied(memberRoutine: routine.GenericDefinition ?? routine, ownerType: owner);
    }

    /// <summary>The implementations of a kind- or policy-split routine (see <see cref="SelectKindVariant"/>), or
    /// <paramref name="routine"/> alone when it is not split.</summary>
    public IReadOnlyList<RoutineInfo> KindVariantsOf(RoutineInfo routine)
    {
        return _kindVariants.TryGetValue(key: RealmRoutineKey(routine: routine.GenericDefinition ?? routine),
            value: out List<RoutineInfo>? variants)
            ? variants
            : [routine];
    }

    /// <summary>
    /// The body <paramref name="routine"/> takes when it is written once per kind of type: a definition is its own
    /// body, a routine made from one takes the body for its owner's kind (<see cref="SelectKindVariant"/>).
    /// <paramref name="routine"/> itself when it is not split.
    /// </summary>
    public RoutineInfo KindBodyOf(RoutineInfo routine)
    {
        return routine.GenericDefinition is { } definition && !ReferenceEquals(objA: definition, objB: routine) &&
               HasKindVariants(routine: routine)
            ? SelectKindVariant(routine: definition, owner: routine.OwnerType)
            : routine;
    }

    /// <summary>The definition a routine made from a generic one takes its body from (<see cref="KindBodyOf"/>), or
    /// null when <paramref name="routine"/> is a definition itself.</summary>
    public RoutineInfo? BodyDefinitionOf(RoutineInfo routine)
    {
        if (routine.GenericDefinition is not { } definition || ReferenceEquals(objA: definition, objB: routine))
        {
            return null;
        }

        // A body that is the routine itself (a written body made concrete in place) is not a definition to go up to.
        RoutineInfo body = KindBodyOf(routine: routine);
        return ReferenceEquals(objA: body, objB: routine) ? definition : body;
    }

    /// <summary>
    /// The key the recovery index files <paramref name="routine"/> under: its registry key, and for a routine written
    /// once per kind of type the <c>needs</c> of the body it takes, so each body has its own variants.
    /// </summary>
    public string RecoveryBaseKey(RoutineInfo routine)
    {
        string key = RealmRoutineKey(routine: routine);
        return HasKindVariants(routine: routine) && routine.Name != RuntimeContract.Emit
            ? $"{key}@{ConstraintKey(routine: KindBodyOf(routine: routine))}"
            : key;
    }

    /// <summary>Whether <paramref name="routine"/> has kind-split implementations (see <see cref="SelectKindVariant"/>).</summary>
    public bool HasKindVariants(RoutineInfo routine)
    {
        return _kindVariants.ContainsKey(key: RealmRoutineKey(routine: routine.GenericDefinition ?? routine));
    }

    /// <summary>
    /// Whether <paramref name="routine"/> is a universal routine (written on a bare type parameter) with one body per
    /// kind of type (<c>T.changed_member</c> for any value and for an entity, <c>T.kept_unknown</c>). Its instances
    /// get no recovery variant: a call of one stays plain, and a failure inside it stops there.
    /// </summary>
    public bool IsKindSplitUniversal(RoutineInfo routine)
    {
        return (routine.GenericDefinition ?? routine).OwnerType is GenericParameterTypeSymbol &&
               HasKindVariants(routine: routine);
    }

    /// <summary>
    /// Whether the variant <paramref name="definitionVariant"/> of a routine's definition was built from the body
    /// <paramref name="recovered"/> takes. A routine written once per kind of type (<c>Modifying[T].access</c> for a
    /// record and for an entity) has one key for all its bodies, so the variant kept under that key was built from
    /// the body of one kind only: a routine of another kind has no variant, its call stays plain and a failure inside
    /// it stops there.
    /// </summary>
    private bool VariantOfSameKind(RoutineInfo recovered, RoutineInfo definitionVariant)
    {
        // An iterator's step is the exception: its variants are built for each concrete emitter from that emitter's
        // own body.
        if (!HasKindVariants(routine: recovered) || recovered.Name == RuntimeContract.Emit)
        {
            return true;
        }

        // The body a concrete routine takes is its owner's kind's (the definition it was made from may name another).
        RoutineInfo written = SelectKindVariant(routine: recovered.GenericDefinition ?? recovered, owner: recovered.OwnerType);
        return DeriveGateKey(gates: DeriveKindGates(constraints: written.GenericConstraints)) ==
               DeriveGateKey(gates: DeriveKindGates(constraints: definitionVariant.GenericConstraints));
    }

    internal static List<GenericConstraintDeclaration> DeriveKindGates(
        List<GenericConstraintDeclaration>? constraints)
    {
        return (constraints ?? []).Where(predicate: c =>
                                       c.ConstraintType is ConstraintKind.VariantType
                                           or ConstraintKind.ChoiceType or ConstraintKind.FlagsType
                                           or ConstraintKind.TupleType or ConstraintKind.RecordType
                                           or ConstraintKind.EntityType
                                           or ConstraintKind.OwningValueType
                                           or ConstraintKind.RoutineType
                                           or ConstraintKind.Crashable
                                           or ConstraintKind.RedirectType)
                                  .ToList();
    }

    private static string DeriveGateKey(List<GenericConstraintDeclaration> gates)
    {
        return string.Join(separator: "&",
            values: gates.Select(selector: c => c.ConstraintType + ":" +
                                                string.Join(separator: ",",
                                                    values: (c.ConstraintTypes ?? []).Select(selector: t => t.Name)))
                         .OrderBy(keySelector: s => s, comparer: StringComparer.Ordinal));
    }

    /// <summary>Looks up a memberRoutine on a type, returning a fully-resolved <see cref="RoutineInfo"/> with type parameters substituted for generic owners and protocol memberRoutines.</summary>
    /// <param name="type">The type to search.</param>
    /// <param name="memberRoutineName">The memberRoutine name to look up.</param>
    /// <param name="isFailable">Filter by failability; null = accept either.</param>
    /// <param name="forImplementer">Concrete implementer for protocol memberRoutine substitution.</param>
    public RoutineInfo? LookupMemberRoutine(TypeSymbol type, string memberRoutineName,
        bool? isFailable = null, TypeSymbol? forImplementer = null)
    {
        // A link written without `?` runs the routines of the optional it is laid out as.
        type = OptionalOfRequiredLink(type: type);

        // First check the type's own memberRoutines (O(1) by name via the nested store)
        if (LookupOwnMemberRoutine(type: type,
                memberRoutineName: memberRoutineName,
                isFailable: isFailable,
                forImplementer: forImplementer) is { } ownMatch)
        {
            return ownMatch;
        }

        // The type declares several routines of this name (`B128.hash()` and `B128.hash(k0:, k1:)`), so the
        // name alone cannot pick one. Falling through to a universal default would pick one anyway by name
        // (`T.hash(k0:, k1:)` for `x.hash()`), so the caller resolves it from the call's arguments instead.
        if (HasSeveralOwnMemberRoutines(type: type, memberRoutineName: memberRoutineName, isFailable: isFailable))
        {
            return null;
        }

        // For protocol types, check the protocol's memberRoutine signatures
        if (type is ProtocolTypeSymbol proto)
        {
            RoutineInfo? protoResult = LookupProtocolOwnMemberRoutine(proto: proto,
                memberRoutineName: memberRoutineName,
                isFailable: isFailable);
            if (protoResult != null)
            {
                return protoResult;
            }
        }

        // For resolved generics, check the generic definition's memberRoutines
        if (type.IsGenericResolution)
        {
            RoutineInfo? genericResult = LookupGenericResolutionMemberRoutine(type: type,
                memberRoutineName: memberRoutineName,
                isFailable: isFailable);
            if (genericResult != null)
            {
                return genericResult;
            }
        }

        // Fallback: a default-impl member routine on a bare generic-param owner (routine T.m()),
        // found under the canonical GenericOwnerKey and substituted onto the concrete receiver.
        // The default is judged against the concrete implementer when there is one: a lookup that walks an
        // implementer's protocols (`Sized` of a `Viewing[List[S64]]`) is still about that implementer.
        if (DefaultMemberRoutine(memberRoutineName: memberRoutineName,
                forType: forImplementer ?? type) is { } defaultMember)
        {
            return SubstituteMemberRoutineForOwner(memberRoutine: defaultMember,
                resolvedOwner: type);
        }

        // Generic parameter receivers route through caller-supplied constraints — see
        // LookupMemberRoutineViaConstraints below. The plain LookupMemberRoutine path has no routine
        // context to discover Obeys constraints, so it cannot resolve them here.

        // Check implemented protocols (and those they obey) for default implementations
        List<TypeSymbol>? protocols = type is RecordTypeSymbol or EntityTypeSymbol
            ? ObeyedProtocols(type: type)
            : null;
        if (protocols != null)
        {
            return LookupMemberRoutineViaImplementedProtocols(type: type,
                protocols: protocols,
                memberRoutineName: memberRoutineName,
                forImplementer: forImplementer,
                isFailable: isFailable);
        }

        return null;
    }

    /// <summary>
    /// Checks a protocol type's own declared member routine signatures and synthesizes a
    /// <see cref="RoutineInfo"/> for the first name/failability match.
    /// </summary>
    private RoutineInfo? LookupProtocolOwnMemberRoutine(ProtocolTypeSymbol proto,
        string memberRoutineName, bool? isFailable)
    {
        ProtocolMemberRoutineInfo? protoMemberRoutine =
            proto.MemberRoutines.FirstOrDefault(predicate: m =>
                m.Name == memberRoutineName);
        if (protoMemberRoutine == null)
        {
            return null;
        }

        return SynthesizeProtocolMemberRoutine(proto: proto,
            protoMemberRoutine: protoMemberRoutine,
            ownerType: proto);
    }

    /// <summary>
    /// For a resolved generic instantiation, resolves the member routine via the generic definition's
    /// own table and substitutes the concrete type arguments. Returns null when the resolved routine's
    /// GenericDefinition is itself a universal-owner routine (those fall through to the universal path).
    /// </summary>
    private RoutineInfo? LookupGenericResolutionMemberRoutine(TypeSymbol type,
        string memberRoutineName, bool? isFailable)
    {
        TypeSymbol? genericDef = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };
        if (genericDef == null)
        {
            return null;
        }

        // A wrapper's forwarders are made per inner type: the receiver's inner type picks among them.
        if (LookupForwarder(wrapperType: type, memberRoutineName: memberRoutineName, isFailable: isFailable) is
            { } forwarder)
        {
            return forwarder;
        }

        RoutineInfo? genericMemberRoutine = LookupMemberRoutine(type: genericDef,
            memberRoutineName: memberRoutineName,
            isFailable: isFailable);
        if (genericMemberRoutine?.WrapperForwarderInnerGenericDef != null)
        {
            return null;
        }

        // Skip the generic-def → concrete substitution path when the inner lookup
        // resolved via the universal-memberRoutine fallback (e.g. `T.hijack()`). In that
        // case `genericMemberRoutine` already has its universal T baked to the generic-def
        // (e.g. `Hijacked[Retained-genericdef]`), and a second
        // SubstituteMemberRoutineForOwner with the concrete `type` only substitutes the
        // OUTER record's generic params (Retained's T → Counter) — it can't reach
        // the inner T binding any more. Fall through to the universal path below
        // so `T` binds directly to the concrete `type` (e.g. Retained[Counter])
        // and produces `Hijacked[Retained[Counter]]`.
        if (genericMemberRoutine != null &&
            genericMemberRoutine.GenericDefinition?.OwnerType is not GenericParameterTypeSymbol)
        {
            return SubstituteMemberRoutineForOwner(memberRoutine: genericMemberRoutine,
                resolvedOwner: type);
        }

        return null;
    }

    /// <summary>
    /// Verifier-installed hook that generates and registers the recovery variants of a failable routine
    /// (its <c>try</c>/<c>check</c> forms) the first time one is needed. Returns false when
    /// the routine has none (it is not failable, or is <c>@crash_only</c>).
    /// </summary>
    public Func<RoutineInfo, bool>? EnsureRecoveryVariants { get; set; }

    /// <summary>
    /// Verifier-installed hook: whether a routine that is not failable can still fail beneath a call of it. Such a
    /// routine is a wall, so only through a routine value that may fail (a <c>failable Callable[...]</c> it was
    /// handed or holds, a lifted lambda's own body). Under <c>try</c>/<c>check</c> such a call goes through the
    /// routine's own recovery variant, which passes that failure on instead of crashing.
    /// </summary>
    public Func<RoutineInfo, bool>? MayFailBeneath { get; set; }

    /// <summary>
    /// Verifier-installed hook: records the analyzed body of a routine the builder made after analysis (a
    /// lambda lifted into a routine) as one a recovery variant can be built from, as a user routine's body is.
    /// </summary>
    public Action<RoutineInfo, SyntaxTree.Statement>? RecordRecoverableBody { get; set; }

    /// <summary>
    /// Whether a call of <paramref name="routine"/> made beneath a recovery keyword has a failure to
    /// recover: the routine is failable (declared or inferred), or it can fail beneath its call
    /// (<see cref="MayFailBeneath"/>).
    /// </summary>
    public bool CanFailUnderRecovery(RoutineInfo? routine)
    {
        return routine is { IsFailable: true } or { HasThrow: true } ||
               routine != null && MayFailBeneath?.Invoke(arg: routine) == true;
    }

    /// <summary>
    /// Routines lifted from the lambdas of recovery variant bodies, waiting for the program of the file
    /// they were written in. Variant bodies are lowered before the programs, and a lifted routine is an
    /// ordinary declaration of its program, so the program's own lambda lifting takes them over.
    /// </summary>
    public List<SyntaxTree.RoutineDeclaration> PendingLiftedLambdas { get; } = [];

    /// <summary>Recovery variants by the registry key of the failable routine they recover and their
    /// kind. Rebuilt from <see cref="_routines"/> when a snapshot is restored.</summary>
    private readonly Dictionary<(string Recovered, RecoveryKind Kind), RoutineInfo> _recoveryVariants = new();

    private void IndexRecoveryVariant(RoutineInfo variant)
    {
        if (variant is { RecoveryOf: { } recovered, Recovery: { } kind })
        {
            _recoveryVariants[key: (RecoveryBaseKey(routine: recovered), kind)] = variant;
        }
    }

    /// <summary>
    /// The recovery variant of <paramref name="recovered"/> for <paramref name="kind"/>: the routine a
    /// <c>try</c> or <c>check</c> call of it binds to. A routine of a concrete owner or a
    /// concrete instance of a generic routine gets its definition's variant substituted the same way.
    /// The variant is generated on first use (<see cref="EnsureRecoveryVariants"/>). Null when the
    /// routine has no such variant.
    /// </summary>
    public RoutineInfo? LookupRecoveryVariant(RoutineInfo recovered, RecoveryKind kind)
    {
        // A universal routine made concrete for an owner that writes its own of the same shape (`T.hash(k0:, k1:)` for
        // `Text`, which has `Text.hash(k0:, k1:)`) recovers through the owner's own: that is the routine a plain call
        // of it reaches once the body is concrete.
        if (UniversalWrittenByOwner(recovered: recovered) is { } ownShaped)
        {
            return LookupRecoveryVariant(recovered: ownShaped, kind: kind);
        }

        // The routine's own variant first (generated from its own body when it has one: a protocol
        // default re-homed onto an implementer has a concrete body of its own), then its definition's,
        // substituted.
        string recoveredKey = RecoveryBaseKey(routine: recovered);
        if (_recoveryVariants.TryGetValue(key: (recoveredKey, kind), value: out RoutineInfo? own) ||
            EnsureRecoveryVariants?.Invoke(arg: recovered) == true &&
            _recoveryVariants.TryGetValue(key: (recoveredKey, kind), value: out own))
        {
            return VariantOfSameKind(recovered: recovered, definitionVariant: own)
                ? own
                : null;
        }

        if (FindRecoveryVariant(recovered: recovered, kind: kind) is { } found)
        {
            return found;
        }

        // The definition whose body this routine takes: for a routine written once per kind of type, the one for
        // its owner's kind.
        return BodyDefinitionOf(routine: recovered) is { } definition &&
               EnsureRecoveryVariants?.Invoke(arg: definition) == true
            ? FindRecoveryVariant(recovered: recovered, kind: kind)
            : null;
    }

    /// <summary>The routine the concrete owner of <paramref name="recovered"/> writes itself, when
    /// <paramref name="recovered"/> is a universal routine (<c>T.hash(k0:, k1:)</c>) made concrete for an owner that
    /// writes its own of the same shape (<c>Text.hash(k0:, k1:)</c>), else null.</summary>
    private RoutineInfo? UniversalWrittenByOwner(RoutineInfo recovered)
    {
        return recovered is { GenericDefinition.OwnerType: GenericParameterTypeSymbol, OwnerType: { } concreteOwner } &&
               concreteOwner is not GenericParameterTypeSymbol &&
               OwnShapedRoutine(owner: concreteOwner, like: recovered) is { } ownShaped &&
               !ReferenceEquals(objA: ownShaped, objB: recovered)
            ? ownShaped
            : null;
    }

    /// <summary>The routine <paramref name="owner"/> itself writes with the name and call shape of
    /// <paramref name="like"/>, when it writes exactly one.</summary>
    private RoutineInfo? OwnShapedRoutine(TypeSymbol owner, RoutineInfo like)
    {
        var candidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: owner, memberRoutineName: like.Name, candidates: candidates);
        string shape = CallShape(routine: like);
        return candidates.Where(predicate: r => ReferenceEquals(objA: r.OwnerType, objB: owner) &&
                                                r.GenericDefinition?.OwnerType is not GenericParameterTypeSymbol &&
                                                CallShape(routine: r) == shape)
                         .ToList() is [var single]
            ? single
            : null;
    }

    /// <summary>
    /// The instance of <paramref name="protocol"/> that <paramref name="owner"/> obeys, when a protocol's default
    /// routine is made concrete for an implementer: the protocol's parameters are bound by that conformance, not by
    /// the implementer's own parameters of the same name (`SelectEmittable[T, TResult, Me]` obeys
    /// `Emittable[TResult]`, so the protocol's `T` is the implementer's `TResult`). Null when
    /// <paramref name="protocol"/> is not a protocol or the owner is one itself.
    /// </summary>
    private TypeSymbol? ObeyedProtocolInstance(TypeSymbol owner, TypeSymbol? protocol)
    {
        if (protocol is not ProtocolTypeSymbol proto || owner is ProtocolTypeSymbol ||
            owner is not (RecordTypeSymbol or EntityTypeSymbol))
        {
            return null;
        }

        TypeSymbol definition = proto.GenericDefinition ?? proto;
        return ObeyedProtocols(type: owner)?.FirstOrDefault(predicate: p =>
            p is ProtocolTypeSymbol obeyed && ReferenceEquals(objA: obeyed.GenericDefinition ?? obeyed, objB: definition));
    }

    /// <summary>
    /// The recovery variant of <paramref name="recovered"/> for <paramref name="kind"/> when it has already
    /// been generated (substituted for a concrete owner or instance as in <see cref="LookupRecoveryVariant"/>),
    /// without generating it.
    /// </summary>
    private static bool ContainsGenericParameter(TypeSymbol? type)
    {
        return type is GenericParameterTypeSymbol ||
               (type?.TypeArguments?.Any(predicate: ContainsGenericParameter) ?? false);
    }

    /// <summary>The names of the generic parameters <paramref name="type"/> mentions, at any depth.</summary>
    private static void CollectGenericParameterNames(TypeSymbol? type, HashSet<string> into)
    {
        if (type is GenericParameterTypeSymbol parameter)
        {
            into.Add(item: parameter.Name);
            return;
        }

        foreach (TypeSymbol argument in type?.TypeArguments ?? [])
        {
            CollectGenericParameterNames(type: argument, into: into);
        }
    }

    public RoutineInfo? FindRecoveryVariant(RoutineInfo recovered, RecoveryKind kind)
    {
        // A universal routine made concrete for an owner that writes its own of the same shape has that routine's
        // key, so the template's variant substituted for the owner would take the place of the owner's own.
        if (UniversalWrittenByOwner(recovered: recovered) is { } ownShaped)
        {
            return LookupRecoveryVariant(recovered: ownShaped, kind: kind);
        }

        string recoveredKey = RecoveryBaseKey(routine: recovered);
        if (_recoveryVariants.TryGetValue(key: (recoveredKey, kind), value: out RoutineInfo? variant))
        {
            return variant;
        }

        // A routine of a concrete owner, or a concrete instance of a generic routine: substitute the
        // definition's variant the same way and remember it.
        if (BodyDefinitionOf(routine: recovered) is not { } definition ||
            FindRecoveryVariant(recovered: definition, kind: kind) is not { } definitionVariant ||
            !VariantOfSameKind(recovered: recovered, definitionVariant: definitionVariant))
        {
            return null;
        }

        // The owner first (a universal `N.to[T]` recovered as `S64.to[U8]` binds `N`), then the routine's own type
        // arguments (`T`), the same two steps the call itself took.
        RoutineInfo? substituted = recovered.OwnerType is { } owner &&
                                   !ReferenceEquals(objA: owner, objB: definitionVariant.OwnerType)
            ? SubstituteMemberRoutineForOwner(memberRoutine: definitionVariant, resolvedOwner: owner,
                bindingOwner: ObeyedProtocolInstance(owner: owner, protocol: definitionVariant.OwnerType))
            : definitionVariant;
        // A specialization's bracket is not its arguments: one with parameters of its own (`to[Array[T, N]]`) binds
        // them by matching the bracket (`to[Array[S64, 3]]` sets `N` to 3).
        substituted = recovered.IsSpecialization && substituted is { IsGenericDefinition: true } &&
                      recovered.TypeArguments is { Count: > 0 } bracket
            ? BindSpecializationBracket(member: substituted, typeArguments: bracket)
            : recovered.TypeArguments is { Count: > 0 } typeArguments &&
              substituted is { IsGenericDefinition: true } open &&
              open.GenericParameters!.Count == typeArguments.Count
            ? GetOrCreateRoutineResolution(genericDef: open, typeArguments: typeArguments)
            : ReferenceEquals(objA: substituted, objB: definitionVariant)
                ? null
                : substituted;
        // A definition whose parameters do not follow the owner's (a protocol's default routine re-homed
        // onto an implementer: the protocol's `V` is not the owner's) cannot be substituted this way. A
        // parameter the owner itself still carries (`ListEmittable[Work[V]]` inside a routine of
        // `List[Work[V]]`) is not that: it is bound when the enclosing routine is made concrete.
        if (substituted != null && !recovered.IsGenericDefinition &&
            recovered.OwnerType is not { IsGenericDefinition: true })
        {
            var ownerParameters = new HashSet<string>(comparer: StringComparer.Ordinal);
            CollectGenericParameterNames(type: recovered.OwnerType, into: ownerParameters);
            // A parameter the call names in its own type arguments (`serial_decode[T](...)` inside a routine
            // generic in `T`) is the caller's, bound when the caller is made concrete, as an owner's is.
            foreach (TypeSymbol argument in recovered.TypeArguments ?? [])
            {
                CollectGenericParameterNames(type: argument, into: ownerParameters);
            }

            var leftover = new HashSet<string>(comparer: StringComparer.Ordinal);
            CollectGenericParameterNames(type: substituted.ReturnType, into: leftover);
            foreach (ParamInfo parameter in substituted.Parameters)
            {
                CollectGenericParameterNames(type: parameter.Type, into: leftover);
            }

            if (!leftover.IsSubsetOf(other: ownerParameters))
            {
                return null;
            }
        }

        if (substituted != null)
        {
            _recoveryVariants[key: (recoveredKey, kind)] = substituted;
        }

        return substituted;
    }

    /// <summary>
    /// Resolves a memberRoutine through <paramref name="type"/>'s implemented protocols' default
    /// implementations (threading the concrete implementer for within-dispatch). Skips the loop for
    /// Retained/Tracked records so the call dispatcher falls through to wrapper-forwarder synthesis
    /// (their pointer addresses a controller struct, not T directly). Always returns a definite result
    /// (the found routine or null) — mirroring the original terminal `return null`.
    /// </summary>
    private RoutineInfo? LookupMemberRoutineViaImplementedProtocols(TypeSymbol type,
        List<TypeSymbol> protocols, string memberRoutineName, TypeSymbol? forImplementer,
        bool? isFailable)
    {
        // Retained/Tracked obey `Controlling[T]`. The recursive LookupMemberRoutine call on a
        // `Controlling[X]` protocol triggers the marker-protocol unwrap at the top of this
        // memberRoutine, dispatching the lookup transparently to X's memberRoutine. That is correct for
        // protocol-as-type parameter receivers (where the call site already holds an X-shaped
        // pointer), but WRONG for RC wrappers — their pointer addresses a `RetainManager[T]`
        // struct, NOT T directly. Letting the unwrap proceed here returns the inner T memberRoutine
        // (e.g. `ListNode.chain_text`), which the call dispatcher then invokes with the
        // controller pointer as `me`, reading strong+weak counts as if they were T's first
        // fields. Skip the protocols loop for Retained/Tracked records so the call dispatcher
        // falls through to the wrapper-forwarder synthesis path, which emits the correct
        // double-indirection body.
        string recBaseName = type switch
        {
            RecordTypeSymbol r2 => (r2.GenericDefinition ?? r2).BareName,
            _ => type.BareName
        };
        bool skipProtocols = recBaseName is RuntimeContract.Retained or RuntimeContract.Tracked;
        if (!skipProtocols)
        {
            foreach (TypeSymbol protocol in protocols)
            {
                // Thread the concrete implementer so a protocol with several `needs`-gated
                // default bodies dispatches to the kind-matched one (within-dispatch).
                // Thread isFailable: a protocol default of the same name+failability must NOT shadow the
                // implementer's OWN method of the OTHER failability. E.g. resolving `a.first()` first probes
                // isFailable=False; `Array[T, N].first!()` (failable) is correctly excluded upstream expecting
                // a failable retry — but if this protocol path drops the filter it returns the failable
                // `Iterable[T].first` default anyway, shadowing the own method (whose iterating body leaks an
                // abstract Emittable[T] into codegen). Respecting isFailable makes the probe miss here and the
                // failable retry find the own method.
                RoutineInfo? res = LookupMemberRoutine(type: protocol,
                    memberRoutineName: memberRoutineName,
                    forImplementer: forImplementer ?? type,
                    isFailable: isFailable);
                // The protocol's own signature only says the type must have the routine. When the type
                // declares it with the other failability (`Duration.neg!()` for `Negatable.neg()`), that
                // declaration is the routine, and the lookup for the other failability finds it.
                if (res is { OwnerType: ProtocolTypeSymbol } && HasOwnMemberRoutineNamed(type: type,
                        memberRoutineName: memberRoutineName))
                {
                    continue;
                }

                if (res != null)
                {
                    return res;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Looks up a memberRoutine directly on <paramref name="type"/>'s own overload table (O(1) by name).
    /// Applies within-dispatch (most-specific for a concrete implementer when &gt;1 candidate) and
    /// normalizes a generic-def owner to the concrete owner. Returns null when the type has no own table
    /// entry or no name/failability match (caller falls through to the other resolution paths).
    /// </summary>
    /// <summary>Whether the type itself declares more than one routine named <paramref name="memberRoutineName"/>
    /// with the requested failability.</summary>
    /// <summary>Whether the type itself declares a routine named <paramref name="memberRoutineName"/>, of either
    /// failability.</summary>
    private bool HasOwnMemberRoutineNamed(TypeSymbol type, string memberRoutineName)
    {
        return _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
                   value: out Dictionary<string, List<RoutineInfo>>? ownByName) &&
               ownByName.TryGetValue(key: memberRoutineName, value: out List<RoutineInfo>? memberRoutines) &&
               VisibleOverloads(overloads: memberRoutines).Any();
    }

    internal bool HasSeveralOwnMemberRoutines(TypeSymbol type, string memberRoutineName, bool? isFailable)
    {
        return _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
                   value: out Dictionary<string, List<RoutineInfo>>? ownByName) &&
               ownByName.TryGetValue(key: memberRoutineName, value: out List<RoutineInfo>? memberRoutines) &&
               VisibleOverloads(overloads: memberRoutines)
                  .Count() > 1;
    }

    private RoutineInfo? LookupOwnMemberRoutine(TypeSymbol type, string memberRoutineName,
        bool? isFailable, TypeSymbol? forImplementer)
    {
        if (!_routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
                value: out Dictionary<string, List<RoutineInfo>>? ownByName) ||
            !ownByName.TryGetValue(key: memberRoutineName,
                value: out List<RoutineInfo>? memberRoutines))
        {
            return null;
        }

        var nameMatches = VisibleOverloads(overloads: memberRoutines)
                                                  .ToList();

        // A routine's identity is (declaration-name, parameter-types). NAME ALONE cannot pin a
        // unique overload once >1 same-name routine is registered — so a name-only lookup here must
        // NOT silently take the first-registered one (that is the S8-vs-S64 mis-pick bug class: the
        // numeric overloads register S8, S16, …, S64, so first-wins always returns the S8 form). With
        // >1 candidate the ONLY legitimate name-only disambiguation is protocol `within`-dispatch:
        // several `needs`-gated default bodies (`needs Me is VariantType` / `is ChoiceType` / `obeys X`)
        // resolved FOR a concrete implementer — pick the MOST-SPECIFIC whose Me-constraints it satisfies.
        // Otherwise the lookup is genuinely ambiguous → return null so the caller re-resolves through the
        // argType-aware overload matcher (LookupMemberRoutineOverload) instead of mis-binding. The
        // single-candidate path (0 or 1 match) is unchanged.
        RoutineInfo? memberRoutine;
        if (nameMatches.Count > 1)
        {
            memberRoutine = forImplementer != null
                ? SelectMostSpecificForImplementer(candidates: nameMatches,
                    implementer: forImplementer)
                : null;
        }
        else
        {
            memberRoutine = nameMatches.FirstOrDefault();
        }

        if (memberRoutine != null)
        {
            bool shouldNormalizeConcreteOwner =
                type.IsGenericResolution && (memberRoutine.OwnerType is { IsGenericDefinition: true } ||
                       memberRoutine.IsGenericDefinition);
            if (shouldNormalizeConcreteOwner)
            {
                return SubstituteMemberRoutineForOwner(memberRoutine: memberRoutine,
                    resolvedOwner: type);
            }

            return memberRoutine;
        }

        return null;
    }

    /// <summary>
    /// Resolves a memberRoutine on a generic-parameter receiver by walking <c>Obeys</c> constraints
    /// supplied by the caller (typically the current routine + its owner type). Each constraint
    /// protocol is queried via <see cref="LookupMemberRoutine"/>, which synthesizes a <see cref="RoutineInfo"/>
    /// from the matching <see cref="ProtocolMemberRoutineInfo"/>. Returns the first hit, or null.
    /// </summary>
    public RoutineInfo? LookupMemberRoutineViaConstraints(GenericParameterTypeSymbol param,
        string memberRoutineName, bool? isFailable,
        IEnumerable<GenericConstraintDeclaration> constraints,
        Func<string, TypeSymbol?>? protocolResolver = null,
        Func<TypeExpression, TypeSymbol?>? typeArgumentResolver = null)
    {
        foreach (GenericConstraintDeclaration c in constraints)
        {
            if (c.ParameterName != param.Name || c.ConstraintType != ConstraintKind.Obeys ||
                c.ConstraintTypes == null)
            {
                continue;
            }

            foreach (TypeExpression protocolExpr in c.ConstraintTypes)
            {
                RoutineInfo? hit = LookupMemberRoutineViaProtocolExpr(param: param,
                    memberRoutineName: memberRoutineName,
                    isFailable: isFailable,
                    protocolExpr: protocolExpr,
                    protocolResolver: protocolResolver,
                    typeArgumentResolver: typeArgumentResolver);
                if (hit != null)
                {
                    return hit;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Tries to resolve a member routine on a single constraint protocol expression. Returns null
    /// when the expression does not resolve to a protocol or the protocol has no matching member.
    /// </summary>
    private RoutineInfo? LookupMemberRoutineViaProtocolExpr(GenericParameterTypeSymbol param,
        string memberRoutineName, bool? isFailable, TypeExpression protocolExpr,
        Func<string, TypeSymbol?>? protocolResolver, Func<TypeExpression, TypeSymbol?>? typeArgumentResolver = null)
    {
        // Resolve the constraint's protocol IMPORT-aware (a user protocol like `Greetable`
        // lives in the referring module, not System) — the bare registry lookup only resolved it
        // via the cross-module short-name scan. Fall back to the bare lookup when no resolver.
        TypeSymbol? proto = protocolResolver?.Invoke(arg: protocolExpr.Name) ??
                          LookupType(name: protocolExpr.Name);
        if (proto is not ProtocolTypeSymbol protoInfo)
        {
            return null;
        }

        // A constraint naming the protocol's type arguments (`needs T obeys Builds[N]`, for a protocol
        // `Builds[S]` requiring `routine Me!(from: S)`) binds them, so the requirement's signature reads `from: N`, not
        // the protocol's own `from: S`. The arguments are read in
        // the constrained routine's scope (its own `N` is its parameter even where a `record N` exists), which
        // only the caller's resolver knows.
        if (protoInfo.IsGenericDefinition && typeArgumentResolver != null &&
            protocolExpr.GenericArguments is { Count: > 0 } protocolArgs)
        {
            List<TypeSymbol> boundArgs = protocolArgs
                                        .Select(selector: a => typeArgumentResolver(arg: a) ??
                                                               new GenericParameterTypeSymbol(name: a.Name))
                                        .ToList();
            if (GetOrCreateResolution(genericDef: protoInfo, typeArguments: boundArgs) is ProtocolTypeSymbol bound)
            {
                protoInfo = bound;
            }
        }

        // Synthesize directly with the generic parameter as ownerType so that
        // Me-self-type slots in the protocol signature substitute to `param`
        // (e.g. `T`), not to the protocol itself. Going through LookupMemberRoutine
        // would bind Me to the protocol type, yielding signatures like
        // `combine(you: Combinable) -> Combinable` instead of `-> T`.
        // A routine of a protocol this one extends (`protocol Animal obeys Named`) is a requirement of it too.
        if (FindProtocolRequirement(proto: protoInfo, memberRoutineName: memberRoutineName, isFailable: isFailable,
                seen: []) is ({ } declaring, { } protoMemberRoutine))
        {
            return SynthesizeProtocolMemberRoutine(proto: declaring,
                protoMemberRoutine: protoMemberRoutine,
                ownerType: param);
        }

        // Extension memberRoutines (default implementations) declared as
        // `routine Iterable[T].List()` are registered against the protocol's owner
        // table, NOT in `protoInfo.MemberRoutines` (which holds only the abstract signatures).
        // Resolve them through the protocol's generic definition so a generic-parameter
        // receiver (`S obeys Iterable[T]`) can call them.
        RoutineInfo? extensionMemberRoutine = LookupMemberRoutine(type: protoInfo,
            memberRoutineName: memberRoutineName,
            isFailable: isFailable);
        if (extensionMemberRoutine is { OwnerType: not GenericParameterTypeSymbol })
        {
            return extensionMemberRoutine;
        }

        return null;
    }

    /// <summary>The requirement named <paramref name="memberRoutineName"/> of <paramref name="proto"/> or of a
    /// protocol it extends, at any depth, with the protocol that declares it.</summary>
    private (ProtocolTypeSymbol? Declaring, ProtocolMemberRoutineInfo? Requirement) FindProtocolRequirement(
        ProtocolTypeSymbol proto, string memberRoutineName, bool? isFailable, HashSet<string> seen)
    {
        if (!seen.Add(item: proto.FullName))
        {
            return (null, null);
        }

        ProtocolMemberRoutineInfo? own = proto.MemberRoutines.FirstOrDefault(predicate: m =>
            m.Name == memberRoutineName || memberRoutineName == RoutineInfo.CreatorName && m.IsCreatorRequirement);
        if (own != null)
        {
            return (proto, own);
        }

        foreach (ProtocolTypeSymbol parent in (proto.GenericDefinition ?? proto).ParentProtocols)
        {
            // A parent captured before its routines were registered is read again from the registry.
            ProtocolTypeSymbol current = parent.MemberRoutines.Count == 0 &&
                                         LookupType(name: parent.FullName) is ProtocolTypeSymbol latest
                ? latest
                : parent;
            if (FindProtocolRequirement(proto: current, memberRoutineName: memberRoutineName, isFailable: isFailable,
                    seen: seen) is ({ } declaring, { } requirement))
            {
                return (declaring, requirement);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// Looks up a memberRoutine overload on a type using the argument types for disambiguation.
    /// This is used for operator/member dispatch where multiple wired overloads may exist
    /// on the same owner type (for example Moment.sub(Duration) and Moment.sub(Moment)).
    /// </summary>
    public RoutineInfo? LookupMemberRoutineOverload(TypeSymbol type, string memberRoutineName,
        List<TypeSymbol> argTypes)
    {
        type = OptionalOfRequiredLink(type: type);
        var candidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: type,
            memberRoutineName: memberRoutineName,
            candidates: candidates);

        // Protocol abstract memberRoutines are never a valid dispatch target on a concrete receiver —
        // RV protocols are abstract-only (no default impls). Including them would let lookup
        // pick `Equatable.eq(Self)` for `S128 == S64`, masking the integer-promotion fallback
        // and emitting an unresolved `System.Equatable.eq` symbol at link time.
        if (type is not ProtocolTypeSymbol)
        {
            candidates.RemoveAll(match: c => c.OwnerType is ProtocolTypeSymbol);
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // A full-arity match wins; only when none exists may trailing defaulted parameters be left out
        // (`Int(text: t)` against `create(text: Text, radix: S32 = 10)`).
        return MatchMemberOverloadByArgTypes(candidates: candidates,
                   receiverType: type,
                   argTypes: argTypes,
                   allowOmittedDefaults: false) ??
               MatchMemberOverloadByArgTypes(candidates: candidates,
                   receiverType: type,
                   argTypes: argTypes,
                   allowOmittedDefaults: true);
    }

    /// <summary>
    /// THE single member-overload matcher: resolves the UNIQUE routine among <paramref name="candidates"/>
    /// whose parameters match <paramref name="argTypes"/> (a routine's identity is its name + parameter
    /// types, so name + argTypes name at most one). Two tiers, exact before assignable:
    /// <list type="number">
    ///   <item>EXACT type-name match — unique by construction (no two routines share an owner + signature),
    ///     so the first exact hit is the answer.</item>
    ///   <item>ASSIGNABLE match — collected across ALL candidates; a lone survivor wins, but TWO OR MORE
    ///     assignable candidates are genuinely ambiguous → return null (the caller reports an
    ///     ArgumentTypeMismatch). No first-registered fallback: name + argTypes must pin exactly one, else
    ///     it is an error, never an arbitrary pick.</item>
    /// </list>
    /// A <see cref="ProtocolSelfTypeSymbol"/> parameter binds to the concrete <paramref name="receiverType"/>;
    /// a universal (bare generic-param owner) winner is re-homed onto it via
    /// <see cref="SubstituteMemberRoutineForOwner"/>.
    /// </summary>
    private RoutineInfo? MatchMemberOverloadByArgTypes(List<RoutineInfo> candidates,
        TypeSymbol receiverType, List<TypeSymbol> argTypes, bool allowOmittedDefaults)
    {
        // Tier 1 — exact type-name match (unique by declaration).
        RoutineInfo? exactMatch = candidates.FirstOrDefault(predicate: candidate =>
            OverloadParamsMatch(candidate: candidate,
                receiverType: receiverType,
                argTypes: argTypes,
                allowOmittedDefaults: allowOmittedDefaults,
                match: (arg, param) => param.Name == arg.Name));
        if (exactMatch != null)
        {
            return HomeCandidate(winner: exactMatch, receiverType: receiverType);
        }

        // Tier 2 — assignable match; UNIQUE or null (no first-wins on ambiguity).
        RoutineInfo? assignable = null;
        foreach (RoutineInfo candidate in candidates)
        {
            if (!OverloadParamsMatch(candidate: candidate,
                    receiverType: receiverType,
                    argTypes: argTypes,
                    allowOmittedDefaults: allowOmittedDefaults,
                    match: (arg, param) =>
                        IsMemberRoutineArgumentAssignable(source: arg, target: param)))
            {
                continue;
            }

            if (assignable != null && !ReferenceEquals(objA: assignable, objB: candidate))
            {
                return null; // ≥2 assignable overloads — genuinely ambiguous.
            }

            assignable = candidate;
        }

        return assignable != null
            ? HomeCandidate(winner: assignable, receiverType: receiverType)
            : null;
    }

    /// <summary>The <c>me</c> type of <paramref name="memberRoutine"/> once bound to <paramref name="resolvedOwner"/>:
    /// its written <c>me</c> with the owner's parameters substituted, a protocol's <c>Me</c> as the owner itself, and
    /// a shared entity's as the handle (<c>Roamed[E]</c>) its own routines take. Null when the routine has none.</summary>
    private TypeSymbol? BoundMeType(RoutineInfo memberRoutine, TypeSymbol resolvedOwner,
        Dictionary<string, TypeSymbol> substitution)
    {
        // A routine written on a protocol or a type parameter records no `me` of its own: its `me` is the owner it
        // is bound to.
        TypeSymbol bound = memberRoutine.MeType is not { } written ||
                           written is ProtocolSelfTypeSymbol || written.FullName == memberRoutine.OwnerType?.FullName
            ? resolvedOwner
            : RoutineInfo.SubstituteType(type: written, substitution: substitution);
        if (memberRoutine.MeType == null && memberRoutine.OwnerType is not (ProtocolTypeSymbol or GenericParameterTypeSymbol))
        {
            return null;
        }
        // A protocol's member bound to a shared entity takes the entity itself as `me`, like the entity's own
        // members: the caller projects its handle (and holds the lock) at the call.
        return bound;
    }

    /// <summary>
    /// Re-homes a universal (generic-param-owner) candidate onto the concrete receiver type.
    /// Non-universal candidates are returned unchanged.
    /// </summary>
    private RoutineInfo HomeCandidate(RoutineInfo winner, TypeSymbol receiverType)
    {
        return winner.OwnerType is GenericParameterTypeSymbol
            ? SubstituteMemberRoutineForOwner(memberRoutine: winner,
                resolvedOwner: receiverType) ?? winner
            : winner;
    }

    /// <summary>
    /// Returns true when <paramref name="candidate"/>'s parameters match <paramref name="argTypes"/>
    /// positionally according to <paramref name="match"/>. A <see cref="ProtocolSelfTypeSymbol"/> parameter
    /// is treated as the concrete <paramref name="receiverType"/>.
    /// </summary>
    private bool OverloadParamsMatch(RoutineInfo candidate, TypeSymbol receiverType,
        List<TypeSymbol> argTypes, bool allowOmittedDefaults, Func<TypeSymbol, TypeSymbol, bool> match)
    {
        if (candidate.Parameters.Count != argTypes.Count &&
            !(allowOmittedDefaults && argTypes.Count < candidate.Parameters.Count &&
              candidate.Parameters.Skip(count: argTypes.Count)
                       .All(predicate: p => p.HasDefaultValue && !p.IsVariadicParam)))
        {
            return false;
        }

        for (int i = 0; i < argTypes.Count; i++)
        {
            TypeSymbol paramType = ReplaceProtocolSelf(type: candidate.Parameters[index: i].Type, owner: receiverType);

            if (!match(arg1: argTypes[index: i], arg2: paramType))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Builds the type-argument substitution map for an instantiated generic protocol (e.g. Iterator[S64]: T→S64). Returns null for non-generic protocols.</summary>
    private static Dictionary<string, TypeSymbol>? BuildProtocolSubstitution(ProtocolTypeSymbol proto)
    {
        if (proto.TypeArguments is not { Count: > 0 })
        {
            return null;
        }

        ProtocolTypeSymbol genericDef = proto.GenericDefinition ?? proto;
        if (genericDef.GenericParameters is not { Count: > 0 })
        {
            return null;
        }

        var substitution = new Dictionary<string, TypeSymbol>();
        for (int i = 0;
             i < genericDef.GenericParameters.Count && i < proto.TypeArguments.Count;
             i++)
        {
            substitution[key: genericDef.GenericParameters[index: i]] =
                proto.TypeArguments[index: i];
        }

        return substitution;
    }

    /// <summary>Resolves the return type of a protocol member routine, applying generic substitution and replacing ProtocolSelf with the concrete owner.</summary>
    private TypeSymbol? ResolveProtocolReturnType(ProtocolMemberRoutineInfo protoMemberRoutine,
        Dictionary<string, TypeSymbol>? substitution, TypeSymbol ownerType)
    {
        TypeSymbol? resolvedReturn = protoMemberRoutine.ReturnType;
        if (resolvedReturn != null && substitution != null)
        {
            resolvedReturn =
                SubstituteTypeInProtocol(type: resolvedReturn, substitution: substitution);
        }

        if (resolvedReturn is ProtocolSelfTypeSymbol)
        {
            resolvedReturn = ownerType;
        }

        return resolvedReturn;
    }

    /// <summary>Builds the parameter list for a synthesized protocol member routine, substituting generics and replacing ProtocolSelf with the concrete owner type.</summary>
    private List<ParamInfo> BuildProtocolParameters(
        ProtocolMemberRoutineInfo protoMemberRoutine, Dictionary<string, TypeSymbol>? substitution,
        TypeSymbol ownerType)
    {
        var parameters = new List<ParamInfo>();
        for (int i = 0; i < protoMemberRoutine.ParameterTypes.Count; i++)
        {
            TypeSymbol paramType = protoMemberRoutine.ParameterTypes[index: i];
            if (substitution != null)
            {
                paramType = SubstituteTypeInProtocol(type: paramType, substitution: substitution);
            }

            paramType = ReplaceProtocolSelf(type: paramType, owner: ownerType);

            string paramName = i < protoMemberRoutine.ParameterNames.Count
                ? protoMemberRoutine.ParameterNames[index: i]
                : $"arg{i}";
            parameters.Add(
                item: new ParamInfo(name: paramName, type: paramType) { Index = i });
        }

        return parameters;
    }

    /// <summary>
    /// Synthesizes a complete RoutineInfo from a ProtocolMemberRoutineInfo, including parameters,
    /// modification category, storage, and all other metadata. Substitutes generic type
    /// parameters for instantiated generic protocols (e.g., Iterator[S64]: T -> S64).
    /// </summary>
    private RoutineInfo SynthesizeProtocolMemberRoutine(ProtocolTypeSymbol proto,
        ProtocolMemberRoutineInfo protoMemberRoutine, TypeSymbol ownerType)
    {
        Dictionary<string, TypeSymbol>? substitution = BuildProtocolSubstitution(proto: proto);
        TypeSymbol? resolvedReturn = ResolveProtocolReturnType(
            protoMemberRoutine: protoMemberRoutine,
            substitution: substitution,
            ownerType: ownerType);
        List<ParamInfo> parameters = BuildProtocolParameters(
            protoMemberRoutine: protoMemberRoutine,
            substitution: substitution,
            ownerType: ownerType);
        return new RoutineInfo(name: protoMemberRoutine.IsCreatorRequirement
            ? RoutineInfo.CreatorName
            : protoMemberRoutine.Name)
        {
            OwnerType = ownerType,
            Parameters = parameters,
            ReturnType = resolvedReturn,
            IsFailable = protoMemberRoutine.IsFailable,
            MutationCategory = protoMemberRoutine.Mutation,
            // Instance protocol member → MemberRoutine, the creator requirement → Creator, any other
            // type-level one → CommonRoutine.
            Kind = protoMemberRoutine.IsInstanceMemberRoutine
                ? RoutineKind.MemberRoutine
                : protoMemberRoutine.IsCreatorRequirement
                    ? RoutineKind.Creator
                    : RoutineKind.CommonRoutine,
            IsSynthesized = true,
            Annotations = protoMemberRoutine.IsProperty ? [RoutineInfo.PropertyAnnotation] : [],
            Location = protoMemberRoutine.Location
        };
    }

    /// <summary>
    /// Substitutes a universal (bare generic-param owner, <c>routine T.m()</c>) memberRoutine onto the
    /// concrete <paramref name="resolvedOwner"/>: binds <c>T</c>→owner in params + return, drops <c>T</c>
    /// from the memberRoutine generics, keeps memberRoutine-own + owner <c>in [...]</c> constraints, and caches.
    /// </summary>
    private RoutineInfo? SubstituteUniversalOwnerMemberRoutine(RoutineInfo memberRoutine,
        TypeSymbol resolvedOwner, GenericParameterTypeSymbol universalOwner)
    {
        var substitution = new Dictionary<string, TypeSymbol>
        {
            [key: universalOwner.Name] = resolvedOwner
        };
        BindProtocolSelf(substitution: substitution, resolvedOwner: resolvedOwner);

        var substitutedParams = memberRoutine.Parameters
                                             .Select(selector: p =>
                                                  RoutineInfo.SubstituteParameterType(param: p,
                                                      substitution: substitution))
                                             .ToList();
        TypeSymbol? substitutedReturn = memberRoutine.ReturnType != null
            ? RoutineInfo.SubstituteType(type: memberRoutine.ReturnType,
                substitution: substitution)
            : null;
        var memberRoutineOnlyGenericParams = memberRoutine.GenericParameters
                                                         ?.Where(predicate: gp =>
                                                               gp != universalOwner.Name)
                                                          .ToList();
        if (memberRoutineOnlyGenericParams?.Count == 0)
        {
            memberRoutineOnlyGenericParams = null;
        }

        // Keep constraints on the memberRoutine's own generic params, PLUS `in [...]` (TypeEquality)
        // constraints on the OWNER's params (e.g. `Guarded[T, P].modify() needs P in [...]`). The
        // owner param is already substituted on the resolved instance, but the constraint is not
        // validated here — it is preserved so the call-site verifier can check it against the
        // receiver's bound argument (otherwise a memberRoutine constraint on an inherited param vanishes
        // unchecked).
        var memberRoutineOnlyConstraints = memberRoutine.GenericConstraints
                                                       ?.Where(predicate: c =>
                                                             memberRoutineOnlyGenericParams
                                                               ?.Contains(item: c.ParameterName) ==
                                                             true || c.ConstraintType ==
                                                             ConstraintKind.TypeEquality)
                                                        .ToList();
        if (memberRoutineOnlyConstraints?.Count == 0)
        {
            memberRoutineOnlyConstraints = null;
        }

        var resolvedUniversalMemberRoutine = new RoutineInfo(name: memberRoutine.Name)
        {
            Kind = memberRoutine.Kind,
            OwnerType = resolvedOwner,
            Parameters = substitutedParams,
            ReturnType = substitutedReturn,
            IsFailable = memberRoutine.IsFailable,
            DeclaredMutation = memberRoutine.DeclaredMutation,
            MutationCategory = memberRoutine.MutationCategory,
            GenericParameters = memberRoutineOnlyGenericParams,
            GenericConstraints = memberRoutineOnlyConstraints,
            Visibility = memberRoutine.Visibility,
            Location = memberRoutine.Location,
            Documentation = memberRoutine.Documentation,
            Module = memberRoutine.Module,
            ModulePath = memberRoutine.ModulePath,
            Annotations = memberRoutine.Annotations,
            CallingConvention = memberRoutine.CallingConvention,
            IsVariadic = memberRoutine.IsVariadic,
            IsDangerous = memberRoutine.IsDangerous,
            IsSynthesized = memberRoutine.IsSynthesized,
            TypeArguments = memberRoutine.TypeArguments,
            GenericDefinition = memberRoutine.GenericDefinition ?? memberRoutine,
            WrapperForwarderInnerMemberRoutine =
                memberRoutine.WrapperForwarderInnerMemberRoutine,
            WrapperForwarderInnerGenericDef = memberRoutine.WrapperForwarderInnerGenericDef,
            FailableVariant = memberRoutine.FailableVariant,
            RecoveryOf = memberRoutine.RecoveryOf,
            SurfaceRealm = memberRoutine.SurfaceRealm,
            Recovery = memberRoutine.Recovery
        };

        return CacheResolvedOwnerMemberRoutine(
            resolvedMemberRoutine: resolvedUniversalMemberRoutine);
    }

    /// <summary>
    /// Re-resolves a synthesized wrapper-forwarder memberRoutine against the concrete inner type's real
    /// memberRoutine (avoiding the inner-T/wrapper-T name collision that naive substitution causes). Returns
    /// null when the concrete inner type does not have the forwarded memberRoutine (do not fabricate it).
    /// </summary>
    /// <summary>
    /// The routine of <paramref name="concreteInner"/> that a wrapper forwarder built from
    /// <paramref name="innerGenMemberRoutine"/> calls: the routine of that name and failability (the overload
    /// with its parameter names when the name has several), or, for a forwarder of a recovery variant, that
    /// routine's variant of the same kind. Null when the concrete inner type has no such routine.
    /// </summary>
    public RoutineInfo? ConcreteForwardedInner(TypeSymbol concreteInner, RoutineInfo innerGenMemberRoutine)
    {
        if (innerGenMemberRoutine is { Recovery: { } kind, RecoveryOf: { } innerBase })
        {
            return ConcreteForwardedInner(concreteInner: concreteInner, innerGenMemberRoutine: innerBase) is { } concreteBase
                ? LookupRecoveryVariant(recovered: concreteBase, kind: kind)
                : null;
        }

        // The overload with the forwarded routine's parameter names first: a name with several (`getitem` by index
        // and by range) has no single routine by name.
        return ConcreteInnerOverload(concreteInner: concreteInner, innerGenMemberRoutine: innerGenMemberRoutine) ??
               LookupMemberRoutine(type: concreteInner, memberRoutineName: innerGenMemberRoutine.Name);
    }

    /// <summary>
    /// The overload of <paramref name="concreteInner"/> a forwarder stands for when the name has several
    /// (`Text.find!(letter:)` and `Text.find!(other:)`): the one with its failability and parameter names.
    /// </summary>
    private RoutineInfo? ConcreteInnerOverload(TypeSymbol concreteInner, RoutineInfo innerGenMemberRoutine)
    {
        var overloads = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: concreteInner,
            memberRoutineName: innerGenMemberRoutine.Name,
            candidates: overloads);
        string shape = CallShape(routine: innerGenMemberRoutine);
        return overloads.FirstOrDefault(predicate: o =>
            o.OwnerType is not ProtocolTypeSymbol &&
            CallShape(routine: o) == shape);
    }

    private RoutineInfo? SubstituteWrapperForwarderMemberRoutine(RoutineInfo memberRoutine,
        TypeSymbol resolvedOwner, RoutineInfo innerGenMemberRoutine)
    {
        TypeSymbol concreteInner = resolvedOwner.TypeArguments![index: 0];
        RoutineInfo? concreteInnerMemberRoutine = ConcreteForwardedInner(concreteInner: concreteInner,
            innerGenMemberRoutine: innerGenMemberRoutine);
        if (concreteInnerMemberRoutine != null)
        {
            var fwdParams = concreteInnerMemberRoutine.Parameters
                                                      .Select(selector: p => p.Name == "me"
                                                           ? p.WithSubstitutedType(
                                                               newType: resolvedOwner)
                                                           : p)
                                                      .ToList();
            var resolvedWrapperForwarder = new RoutineInfo(name: memberRoutine.Name)
            {
                Kind = memberRoutine.Kind,
                OwnerType = resolvedOwner,
                Parameters = fwdParams,
                ReturnType = ForwardedReturnType(wrapper: resolvedOwner, innerReturn: concreteInnerMemberRoutine.ReturnType),
                IsFailable = memberRoutine.IsFailable,
                DeclaredMutation = memberRoutine.DeclaredMutation,
                MutationCategory = memberRoutine.MutationCategory,
                Visibility = memberRoutine.Visibility,
                Location = memberRoutine.Location,
                Documentation = memberRoutine.Documentation,
                Module = memberRoutine.Module,
                ModulePath = memberRoutine.ModulePath,
                Annotations = memberRoutine.Annotations,
                CallingConvention = memberRoutine.CallingConvention,
                IsVariadic = memberRoutine.IsVariadic,
                IsDangerous = memberRoutine.IsDangerous,
                IsSynthesized = true,
                TypeArguments = memberRoutine.TypeArguments,
                GenericDefinition = memberRoutine.GenericDefinition ?? memberRoutine,
                WrapperForwarderInnerMemberRoutine = concreteInnerMemberRoutine,
                WrapperForwarderInnerGenericDef = memberRoutine.WrapperForwarderInnerGenericDef,
                FailableVariant = memberRoutine.FailableVariant,
                RecoveryOf = memberRoutine.RecoveryOf,
                SurfaceRealm = memberRoutine.SurfaceRealm,
            Recovery = memberRoutine.Recovery,
                // Propagate memberRoutine-level generic parameters from the concrete inner memberRoutine so
                // OperatorLoweringPass can monomorphize (e.g. Text.getitem![I] -> [U64]).
                GenericParameters =
                    concreteInnerMemberRoutine.GenericParameters ??
                    memberRoutine.GenericParameters,
                GenericConstraints = concreteInnerMemberRoutine.GenericConstraints ??
                                     memberRoutine.GenericConstraints
            };
            return CacheResolvedOwnerMemberRoutine(
                resolvedMemberRoutine: resolvedWrapperForwarder);
        }

        // The concrete inner type does not have this forwarded memberRoutine — do not fabricate it.
        return null;
    }

    /// <summary>
    /// Substitutes the owner type's generic type parameters into a memberRoutine's signature.
    /// For example, List[S32].add(item: T) -> List[S32].add(item: S32).
    /// </summary>
    /// <param name="bindingOwner">The type whose type arguments bind the routine's owner parameters, when that is not
    /// <paramref name="resolvedOwner"/>: the protocol instance an implementer obeys, for a protocol's default routine
    /// made concrete on that implementer.</param>
    internal RoutineInfo? SubstituteMemberRoutineForOwner(RoutineInfo memberRoutine,
        TypeSymbol resolvedOwner, TypeSymbol? bindingOwner = null)
    {
        if (memberRoutine.OwnerType is GenericParameterTypeSymbol universalOwner)
        {
            return SubstituteUniversalOwnerMemberRoutine(memberRoutine: memberRoutine,
                resolvedOwner: resolvedOwner,
                universalOwner: universalOwner);
        }

        // Build substitution map from the resolved owner's generic definition
        TypeSymbol binding = bindingOwner ?? resolvedOwner;
        TypeSymbol? genericDef = binding switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };

        if (genericDef?.GenericParameters == null || binding.TypeArguments == null)
        {
            return memberRoutine;
        }

        // A routine split by an owner parameter's `needs P in [...]` has one implementation per set, each with its own
        // return type: the owner's type arguments pick the one this owner gets.
        if (memberRoutine.OwnerType is { IsGenericDefinition: true } && IsPolicySplit(routine: memberRoutine) &&
            HasKindVariants(routine: memberRoutine))
        {
            memberRoutine = SelectKindVariant(routine: memberRoutine, owner: resolvedOwner);
        }

        var substitution2 = new Dictionary<string, TypeSymbol>();
        for (int i = 0;
             i < genericDef.GenericParameters.Count && i < binding.TypeArguments.Count;
             i++)
        {
            substitution2[key: genericDef.GenericParameters[index: i]] =
                binding.TypeArguments[index: i];
        }

        // Specialized-receiver member (e.g. `routine List[Work[V]].gather!()`): the memberRoutine's
        // generic param V is determined by the receiver PATTERN (MeType = List[Work[V]]), not by a
        // call-site `[..]`. Unify MeType against the concrete owner (List[Work[S64]]) to bind V=S64
        // and fold it into the owner substitution. This makes the resolved memberRoutine FULLY CONCRETE
        // (V dropped from memberRoutine generics, no `[S64]` mangle suffix), so SA, reachability, GMP and
        // codegen all key on the same name — `System.List[Work[S64]].gather`.
        if (memberRoutine.MeType is { } mePattern)
        {
            // The routine's own parameters shadow the owner's of the same name: in `routine List[Box[T]].items()
            // -> List[T]` the `T` is the pattern's (bound to `S64` for a `List[Box[S64]]`), not the list's slot
            // (bound to `Box[S64]`). Identity is the slot, so the owner's binding does not reach the routine.
            foreach (string own in memberRoutine.GenericParameters ?? [])
            {
                substitution2.Remove(key: own);
            }

            UnifyReceiverGenerics(pattern: mePattern,
                concrete: resolvedOwner,
                genericParams: memberRoutine.GenericParameters,
                into: substitution2);
        }

        // A routine parameter only a constraint names binds from the conformance of the owner's bound arguments
        // (`routine Retained[T].emitter() -> RetainedEmitter[TElement, T/Emitter, T] needs T obeys
        // Emittable[TElement]` on `Retained[List[S64]]`: `TElement` is `S64`), so the routine is concrete here too.
        BindFromConformance(constraints: memberRoutine.GenericConstraints,
            genericParams: memberRoutine.GenericParameters, into: substitution2);

        if (substitution2.Count == 0)
        {
            return memberRoutine;
        }

        BindProtocolSelf(substitution: substitution2, resolvedOwner: resolvedOwner);

        // Wrapper-forwarder: re-resolve signature against the concrete inner memberRoutine instead of
        // naive name substitution (inner-T vs wrapper-T collision: both T and List[T] use T,
        // so {T: List[Char]} would map List[T].getitem!'s T to List[Char], not Char).
        if (memberRoutine is
            {
                IsSynthesized: true, WrapperForwarderInnerMemberRoutine: { } innerGenMemberRoutine
            } && resolvedOwner.TypeArguments is { Count: 1 } &&
            resolvedOwner is not GenericParameterTypeSymbol)
        {
            return SubstituteWrapperForwarderMemberRoutine(memberRoutine: memberRoutine,
                resolvedOwner: resolvedOwner,
                innerGenMemberRoutine: innerGenMemberRoutine);
        }

        // Substitute types in parameters
        var substitutedParams2 = memberRoutine.Parameters
                                              .Select(selector: p =>
                                                   RoutineInfo.SubstituteParameterType(param: p,
                                                       substitution: substitution2))
                                              .ToList();

        // Substitute return type
        TypeSymbol? substitutedReturn2 = SubstituteOwnerReturnType(memberRoutine: memberRoutine,
            genericDef: genericDef,
            resolvedOwner: resolvedOwner,
            substitution: substitution2);

        // Only keep memberRoutine-level generic parameters (owner params are now resolved)
        var memberRoutineOnlyGenericParams2 = memberRoutine.GenericParameters
                                                          ?.Where(predicate: gp =>
                                                                !substitution2
                                                                   .ContainsKey(key: gp))
                                                           .ToList();
        if (memberRoutineOnlyGenericParams2?.Count == 0)
        {
            memberRoutineOnlyGenericParams2 = null;
        }

        // Keep memberRoutine-level constraints PLUS owner-param `in [...]` (TypeEquality) constraints, so a
        // memberRoutine constraint on an inherited param (e.g. `Guarded[T, P].modify() needs P in [...]`)
        // survives to be validated at the call site against the receiver's bound argument.
        var memberRoutineOnlyConstraints2 = memberRoutine.GenericConstraints
                                                        ?.Where(predicate: c =>
                                                              memberRoutineOnlyGenericParams2
                                                                ?.Contains(
                                                                      item: c.ParameterName) ==
                                                              true || c.ConstraintType ==
                                                              ConstraintKind.TypeEquality)
                                                         .ToList();
        if (memberRoutineOnlyConstraints2?.Count == 0)
        {
            memberRoutineOnlyConstraints2 = null;
        }

        var resolvedOwnerMemberRoutine = new RoutineInfo(name: memberRoutine.Name)
        {
            Kind = memberRoutine.Kind,
            OwnerType = resolvedOwner,
            // Carry the specialized-receiver pattern (e.g. List[Work[V]]) unchanged: V is a memberRoutine
            // generic param, not an owner param, so owner substitution leaves it intact. Receiver-
            // based memberRoutine-generic inference at the call site needs this pattern to bind V. (The
            // Mielia entity `me`=Roamed[E] handle is substituted downstream in
            // GenericMonomorphizationPass, so it does not need owner substitution here — and doing it
            // here mistyped some stdlib Hijacked `me` receivers, tripping RV-S627.)
            // `me` is the owner's own `me` form: a protocol's `Me` (or a universal `T`) bound to the concrete owner, and
            // for a shared entity its handle (the form the entity's own routines take), so a call through the handle
            // reaches the right body with the right receiver.
            MeType = BoundMeType(memberRoutine: memberRoutine, resolvedOwner: resolvedOwner,
                substitution: substitution2),
            Parameters = substitutedParams2,
            ReturnType = substitutedReturn2,
            IsFailable = memberRoutine.IsFailable,
            DeclaredMutation = memberRoutine.DeclaredMutation,
            MutationCategory = memberRoutine.MutationCategory,
            GenericParameters = memberRoutineOnlyGenericParams2,
            GenericConstraints = memberRoutineOnlyConstraints2,
            Visibility = memberRoutine.Visibility,
            Location = memberRoutine.Location,
            Documentation = memberRoutine.Documentation,
            Module = memberRoutine.Module,
            ModulePath = memberRoutine.ModulePath,
            Annotations = memberRoutine.Annotations,
            CallingConvention = memberRoutine.CallingConvention,
            IsVariadic = memberRoutine.IsVariadic,
            IsDangerous = memberRoutine.IsDangerous,
            IsSynthesized = memberRoutine.IsSynthesized,
            // A specialization's bracket names types in the owner's parameters (`Iterable[T].to[List[T]]`): it is
            // bound with them (`to[List[S64]]` on `Iterable[S64]`).
            TypeArguments = memberRoutine.TypeArguments
                                        ?.Select(selector: t => RoutineInfo.SubstituteType(type: t,
                                             substitution: substitution2))
                                         .ToList(),
            GenericDefinition = memberRoutine.GenericDefinition ?? memberRoutine,
            WrapperForwarderInnerMemberRoutine = memberRoutine.WrapperForwarderInnerMemberRoutine,
            WrapperForwarderInnerGenericDef = memberRoutine.WrapperForwarderInnerGenericDef,
            FailableVariant = memberRoutine.FailableVariant,
            RecoveryOf = memberRoutine.RecoveryOf,
            SurfaceRealm = memberRoutine.SurfaceRealm,
            Recovery = memberRoutine.Recovery
        };
        return CacheResolvedOwnerMemberRoutine(resolvedMemberRoutine: resolvedOwnerMemberRoutine);
    }

    /// <summary>
    /// Adds <c>Me</c>→<paramref name="resolvedOwner"/> to a re-homing substitution when the owner is concrete. A
    /// protocol-extension routine re-homed onto its implementer must have <c>Me</c> bound everywhere in its
    /// signature, including inside type arguments (<c>Iterable[T].exclude[SO] -> ExcludeIterable[T, Me, SO]</c> on
    /// <c>List[S64]</c> is <c>ExcludeIterable[S64, List[S64], SO]</c>). Left unbound, the routine's signature still
    /// counted as generic, so the emitter skipped declaring it and a module that calls it without defining it
    /// (the lazy JIT's main module) referenced an undefined symbol.
    /// </summary>
    private static void BindProtocolSelf(Dictionary<string, TypeSymbol> substitution,
        TypeSymbol resolvedOwner)
    {
        if (resolvedOwner is GenericParameterTypeSymbol or ProtocolTypeSymbol or ProtocolSelfTypeSymbol ||
            resolvedOwner.IsGenericDefinition)
        {
            return;
        }

        substitution[key: ProtocolSelfTypeSymbol.Instance.Name] = resolvedOwner;
    }

    /// <summary>
    /// Computes the substituted return type for owner-substitution: if the return type IS the owner's
    /// generic definition, returns the concrete owner; otherwise substitutes type arguments and
    /// instantiates any remaining generic-definition return type using the substitution map.
    /// </summary>
    private static TypeSymbol? SubstituteOwnerReturnType(RoutineInfo memberRoutine,
        TypeSymbol? genericDef, TypeSymbol resolvedOwner, Dictionary<string, TypeSymbol> substitution)
    {
        // Special case: if return type IS the owner's generic def (e.g. Optional.store returns Maybe_def),
        // the concrete return type is resolvedOwner itself (Optional[ListNode[S64]], not Maybe_def).
        TypeSymbol? result;
        if (memberRoutine.ReturnType != null && genericDef != null &&
            (ReferenceEquals(objA: memberRoutine.ReturnType, objB: genericDef) ||
             memberRoutine.ReturnType.Name == genericDef.Name &&
             memberRoutine.ReturnType.IsGenericDefinition))
        {
            result = resolvedOwner;
        }
        else
        {
            result = memberRoutine.ReturnType != null
                ? RoutineInfo.SubstituteType(type: memberRoutine.ReturnType,
                    substitution: substitution)
                : null;
        }

        // If return type is still a generic definition (e.g., track() -> Tracked_def when
        // Tracked[T] was declared), instantiate it using the substitution map.
        if (result is
            { IsGenericDefinition: true, GenericParameters: { } retGenericParams } retDef)
        {
            var retArgs = retGenericParams.Select(selector: p =>
                                               substitution.TryGetValue(key: p,
                                                   value: out TypeSymbol? subType)
                                                   ? subType
                                                   : null)
                                          .ToList();
            if (retArgs.All(predicate: a => a != null))
            {
                result = retDef.CreateInstance(typeArguments: retArgs.Select(selector: a => a!)
                   .ToList());
            }
        }

        return result;
    }

    /// <summary>
    /// Public entry to register a fully-resolved RoutineInfo into the resolutions cache,
    /// keyed by <see cref="RoutineInfo.RegistryKey"/>. Returns the cached instance if one
    /// already exists for that key; otherwise inserts and returns <paramref name="resolvedMemberRoutine"/>.
    /// Used by reachability/instantiation when it constructs concrete routine clones (e.g.
    /// substituting memberRoutine-level TypeArguments after owner monomorphization) that need to be
    /// visible to <c>GenericMonomorphizationPass</c> via <see cref="GetAllRoutineResolutions"/>.
    /// </summary>
    public RoutineInfo RegisterRoutineResolution(RoutineInfo resolvedMemberRoutine)
    {
        return CacheResolvedOwnerMemberRoutine(resolvedMemberRoutine: resolvedMemberRoutine);
    }

    /// <summary>
    /// Removes a routine resolution entry by its (current) registry key. Used when a
    /// resolution's parameter types have been mutated in-place (e.g.
    /// MarkerProtocolDesugarPass rewriting Accessing[T] → T) so the resolution needs to
    /// be re-inserted under its new <see cref="RoutineInfo.RegistryKey"/>.
    /// </summary>
    public bool UnregisterRoutineResolution(string oldKey)
    {
        return _routineResolutions.Remove(key: oldKey);
    }

    private RoutineInfo CacheResolvedOwnerMemberRoutine(RoutineInfo resolvedMemberRoutine)
    {
        // A universal memberRoutine substituted onto a generic-def owner (e.g. `Node.retain()`) produces
        // the same RegistryKey as one substituted onto a concrete instantiation (`Node[T_param].retain()`)
        // because GetTypeIdentity collapses both to "Module.Name[Param]". Caching the first form
        // would then return wrongly-substituted return types (Retained[Node] instead of
        // Retained[Node[T_param]]) for subsequent lookups on the resolution. Only honor the cache
        // when the owner type is referentially the same.
        if (_routineResolutions.TryGetValue(key: resolvedMemberRoutine.RegistryKey,
                value: out RoutineInfo? cached) && ReferenceEquals(objA: cached.OwnerType,
                objB: resolvedMemberRoutine.OwnerType))
        {
            return cached;
        }

        _routineResolutions[key: resolvedMemberRoutine.RegistryKey] = resolvedMemberRoutine;
        return resolvedMemberRoutine;
    }

    /// <summary>
    /// The specializations named <paramref name="name"/> a value of <paramref name="owner"/> has: the owner's own
    /// (<c>routine S64.to[U8]()</c>) and those written for any type whose kind gates the owner passes
    /// (<c>routine T.to[S32]() needs ChoiceType T</c>), bound to the owner. Recovery variants are not among them.
    /// </summary>
    public List<RoutineInfo> LookupSpecializedMemberRoutines(TypeSymbol owner, string name)
    {
        // The answer depends on the owner, the name, which surface routines the asking code sees
        // (VisibleOverloads), and what the registry and the types hold, which TypeShapeVersion counts.
        var key = new SpecializedMemberRoutinesKey(Owner: owner,
            Name: name,
            SurfaceViewSet: _surfaceViewSet,
            SurfaceView: _surfaceView,
            InStdlibSource: _stdlibSourceScopes != 0,
            Realm: ResolutionRealm,
            Version: TypeShapeVersion.Current);
        if (_specializedMemberRoutines.TryGetValue(key: key, value: out List<RoutineInfo>? known))
        {
            return [.. known];
        }

        List<RoutineInfo> found = FindSpecializedMemberRoutines(owner: owner, name: name);
        // Finding them may itself register a type or a routine, which moves the count: the answer is then
        // kept under the count it was asked at only if nothing moved.
        if (key.Version == TypeShapeVersion.Current)
        {
            _specializedMemberRoutines[key: key] = [.. found];
        }

        return found;
    }

    /// <summary>What <see cref="LookupSpecializedMemberRoutines"/> answers depend on. The owner is compared by
    /// reference: two symbols of one name can obey different protocols while one is being filled in.</summary>
    private readonly record struct SpecializedMemberRoutinesKey(
        TypeSymbol Owner,
        string Name,
        bool SurfaceViewSet,
        string? SurfaceView,
        bool InStdlibSource,
        string? Realm,
        long Version)
    {
        public bool Equals(SpecializedMemberRoutinesKey other)
        {
            return ReferenceEquals(objA: Owner, objB: other.Owner) && Name == other.Name &&
                   SurfaceViewSet == other.SurfaceViewSet && SurfaceView == other.SurfaceView &&
                   InStdlibSource == other.InStdlibSource && Realm == other.Realm && Version == other.Version;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(value1: RuntimeHelpers.GetHashCode(o: Owner),
                value2: Name,
                value3: SurfaceViewSet,
                value4: SurfaceView,
                value5: InStdlibSource,
                value6: Realm,
                value7: Version);
        }
    }

    private readonly Dictionary<SpecializedMemberRoutinesKey, List<RoutineInfo>> _specializedMemberRoutines = [];

    /// <summary>The work of <see cref="LookupSpecializedMemberRoutines"/>, without the memo.</summary>
    private List<RoutineInfo> FindSpecializedMemberRoutines(TypeSymbol owner, string name)
    {
        var candidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: owner, memberRoutineName: name, candidates: candidates);
        var found = candidates.Where(predicate: r => r is { IsSpecialization: true, IsRecoveryVariant: false })
                              .ToList();
        if (owner is GenericParameterTypeSymbol)
        {
            return found;
        }

        foreach (RoutineInfo universal in UniversalSpecializations(name: name))
        {
            if (universal.OwnerType is not GenericParameterTypeSymbol receiver ||
                !KindGatesAdmit(constraints: (universal.GenericConstraints ?? [])
                                   .Where(predicate: c => c.ParameterName == receiver.Name),
                    type: owner) ||
                SubstituteMemberRoutineForOwner(memberRoutine: universal, resolvedOwner: owner) is not { } bound)
            {
                continue;
            }

            found.Add(item: bound);
        }

        // A family written on a protocol (`routine Iterable[T].to[List[T]]()`) reaches every type that obeys it. A
        // member the type writes for the same target wins.
        if (owner is not GenericParameterTypeSymbol)
        {
            List<TypeSymbol> protocols = ObeyedProtocols(type: owner);
            foreach (TypeSymbol protocol in protocols)
            {
                List<RoutineInfo> ofProtocol = LookupSpecializedMemberRoutines(owner: protocol, name: name);
                // A family on a generic protocol is written on its definition: bind it to this instance.
                if (ofProtocol.Count == 0 && protocol is ProtocolTypeSymbol { GenericDefinition: { } protocolDef })
                {
                    var written = new List<RoutineInfo>();
                    CollectMemberRoutineCandidates(type: protocolDef, memberRoutineName: name, candidates: written);
                    ofProtocol = written.Where(predicate: r => r is { IsSpecialization: true, IsRecoveryVariant: false })
                                        .Select(selector: r => SubstituteMemberRoutineForOwner(memberRoutine: r,
                                             resolvedOwner: protocol))
                                        .OfType<RoutineInfo>()
                                        .ToList();
                }

                // A member written on a pattern of the protocol (`Emittable[Tuple[TKey, TValue]].to[Dict[...]]`)
                // reaches only a type whose conformance has that shape (`Emittable[Tuple[S64, Text]]`).
                found.AddRange(collection: ofProtocol.Where(predicate: r =>
                    ReceiverPatternAdmits(pattern: (r.GenericDefinition ?? r).MeType, concrete: protocol) &&
                    found.All(predicate: f => f.RegistryKey != r.RegistryKey && !SameTargets(a: f, b: r))));
            }
        }

        return found.Where(predicate: r => ReceiverPatternAdmits(pattern: (r.GenericDefinition ?? r).MeType,
                         concrete: owner))
                    .ToList();
    }

    /// <summary>Whether a protocol receiver pattern a member is written on (<c>Emittable[Tuple[TKey, TValue]]</c>) has
    /// the shape of <paramref name="concrete"/> (<c>Emittable[Tuple[S64, Text]]</c>): a generic parameter matches any
    /// type, anything else the same type or the same generic type with matching arguments. A member with no
    /// pattern, or one on another kind of receiver, always matches.</summary>
    private static bool ReceiverPatternAdmits(TypeSymbol? pattern, TypeSymbol concrete)
    {
        if (pattern is not ProtocolTypeSymbol)
        {
            return true;
        }

        // A type that obeys the protocol is matched through its conformance (`List[S64]` as `Emittable[S64]`).
        TypeSymbol patternDef = GenericDefinitionOf(type: pattern) ?? pattern;
        TypeSymbol? obeyed = concrete is ProtocolTypeSymbol
            ? concrete
            : ObeyedProtocols(type: concrete)
               .FirstOrDefault(predicate: p => (GenericDefinitionOf(type: p) ?? p).FullName == patternDef.FullName);
        return obeyed == null || Admits(p: pattern, c: obeyed);

        static bool Admits(TypeSymbol p, TypeSymbol c)
        {
            if (p is GenericParameterTypeSymbol or ProtocolSelfTypeSymbol)
            {
                return true;
            }

            if (p.TypeArguments is not { Count: > 0 } pArgs)
            {
                return p.FullName == c.FullName;
            }

            bool sameShape = p is TupleTypeSymbol pt
                ? c is TupleTypeSymbol ct && ct.Arity == pt.Arity
                : (GenericDefinitionOf(type: p) ?? p).FullName == (GenericDefinitionOf(type: c) ?? c).FullName;
            return sameShape && c.TypeArguments is { } cArgs && cArgs.Count == pArgs.Count &&
                   pArgs.Zip(second: cArgs).All(predicate: pair => Admits(p: pair.First, c: pair.Second));
        }
    }

    /// <summary>
    /// The protocols <paramref name="type"/> obeys: those it declares and, at any depth, those they obey
    /// (<c>ListEmitter[S64]</c> obeys <c>Emitter[S64]</c> and so <c>Emittable[S64]</c>), each with the arguments it has
    /// there. A protocol counts once.
    /// </summary>
    internal static List<TypeSymbol> ObeyedProtocols(TypeSymbol type)
    {
        List<TypeSymbol> declared = type switch
        {
            RecordTypeSymbol r => r.ImplementedProtocols,
            EntityTypeSymbol e => e.ImplementedProtocols,
            ProtocolTypeSymbol p => [.. InheritedProtocols(protocol: p)],
            _ => []
        };
        var result = new List<TypeSymbol>(collection: declared);
        foreach (TypeSymbol protocol in declared)
        {
            if (protocol is ProtocolTypeSymbol obeyed)
            {
                AddInherited(protocol: obeyed, into: result);
            }
        }

        return result;

        static void AddInherited(ProtocolTypeSymbol protocol, List<TypeSymbol> into)
        {
            foreach (ProtocolTypeSymbol parent in InheritedProtocols(protocol: protocol))
            {
                if (into.Any(predicate: p => p.FullName == parent.FullName))
                {
                    continue;
                }

                into.Add(item: parent);
                AddInherited(protocol: parent, into: into);
            }
        }
    }

    /// <summary>The protocols <paramref name="protocol"/> itself obeys, with its own arguments in place
    /// (<c>Emitter[S64]</c> obeys <c>Emittable[S64]</c>). Read from its definition, which has them once every
    /// protocol is registered.</summary>
    private static IEnumerable<ProtocolTypeSymbol> InheritedProtocols(ProtocolTypeSymbol protocol)
    {
        // The registered definition: its parents are filled in after the protocol is first registered, so an
        // instance made before that points at a definition without them.
        ProtocolTypeSymbol written = protocol.GenericDefinition ?? protocol;
        ProtocolTypeSymbol definition = Ambient?.LookupType(name: written.FullName) is ProtocolTypeSymbol
            {
                ParentProtocols.Count: > 0
            } latest && latest.Name == written.Name
            ? latest
            : written;
        if (definition.GenericParameters is not { Count: > 0 } parameters || protocol.TypeArguments is not { } args ||
            ReferenceEquals(objA: written, objB: protocol))
        {
            return definition.ParentProtocols;
        }

        var substitution = new Dictionary<string, TypeSymbol>();
        for (int i = 0; i < parameters.Count && i < args.Count; i++)
        {
            substitution[key: parameters[index: i]] = args[index: i];
        }

        return definition.ParentProtocols.Select(selector: parent =>
                                              RoutineInfo.SubstituteType(type: parent, substitution: substitution))
                         .OfType<ProtocolTypeSymbol>();
    }

    /// <summary>Whether two specializations go to the same types (the same name in the same language).</summary>
    private static bool SameTargets(RoutineInfo a, RoutineInfo b)
    {
        return a.TypeArguments is { } x && b.TypeArguments is { } y && x.Count == y.Count &&
               Enumerable.Range(start: 0, count: x.Count).All(predicate: i =>
                   Builder.Verification.SemanticVerifier.SameTypeInRealm(
                       a: Builder.Verification.SemanticVerifier.FamilyTarget(routine: a, index: i),
                       b: Builder.Verification.SemanticVerifier.FamilyTarget(routine: b, index: i)));
    }

    /// <summary>The specializations named <paramref name="name"/> written for any type (<c>routine T.to[S32]()</c>).</summary>
    private List<RoutineInfo> UniversalSpecializations(string name)
    {
        if (!_routinesByName.TryGetValue(key: name, value: out List<RoutineInfo>? named))
        {
            return [];
        }

        return named.Where(predicate: r => r is
                     {
                         IsSpecialization: true, IsRecoveryVariant: false,
                         OwnerType: GenericParameterTypeSymbol
                     } && IsListedRoutine(r: r, requireLive: false))
                    .ToList();
    }

    /// <summary>The specialization of <paramref name="name"/> on <paramref name="owner"/> written for exactly
    /// <paramref name="typeArguments"/> (<c>n.to[U8]()</c> picks <c>routine S64.to[U8]()</c>), or null.</summary>
    public RoutineInfo? LookupSpecializedMemberRoutine(TypeSymbol owner, string name,
        IReadOnlyList<TypeSymbol> typeArguments)
    {
        List<RoutineInfo> family = LookupSpecializedMemberRoutines(owner: owner, name: name);
        return family.FirstOrDefault(predicate: r => r.TypeArguments is { } args && args.Count == typeArguments.Count &&
                                                     args.Zip(second: typeArguments)
                                                         .All(predicate: pair =>
                                                              pair.First.FullName == pair.Second.FullName)) ??
               family.Select(selector: r => BindSpecializationBracket(member: r, typeArguments: typeArguments))
                     .FirstOrDefault(predicate: r => r != null);
    }

    /// <summary>
    /// A member of a family whose bracket uses parameters of its own (<c>routine Emittable[T].to[Array[T, N]]()</c>
    /// with <c>needs U64 N</c>, bound to a receiver as <c>to[Array[S64, N]]</c>) bound to the bracket of a call
    /// (<c>to[Array[S64, 3]]</c>): each own parameter takes what stands in its place (<c>N</c> is 3), and the result
    /// is the specialization for exactly those arguments. The parameters are matched by where they stand in the
    /// entry, never by name. Null when the member has no such parameters or the call's bracket does not have the
    /// entry's shape.
    /// </summary>
    public RoutineInfo? BindSpecializationBracket(RoutineInfo member, IReadOnlyList<TypeSymbol> typeArguments)
    {
        if (member is not { IsSpecialization: true, TypeArguments: { } written, GenericParameters: { Count: > 0 } own } ||
            written.Count != typeArguments.Count ||
            typeArguments.Any(predicate: t => t is GenericParameterTypeSymbol or ErrorTypeSymbol))
        {
            return null;
        }

        var subs = new Dictionary<string, TypeSymbol>();
        for (int i = 0; i < written.Count; i++)
        {
            UnifyReceiverGenerics(pattern: written[index: i], concrete: typeArguments[index: i], genericParams: own,
                into: subs);
        }

        if (subs.Count == 0)
        {
            return null;
        }

        List<TypeSymbol> bound = written.Select(selector: t => RoutineInfo.SubstituteType(type: t, substitution: subs))
                                        .ToList();
        if (!bound.Zip(second: typeArguments)
                  .All(predicate: pair => Builder.Verification.SemanticVerifier.SameTypeInRealm(a: pair.First,
                       b: pair.Second)))
        {
            return null;
        }

        List<string> remaining = own.Where(predicate: p => !subs.ContainsKey(key: p))
                                    .ToList();
        var resolved = new RoutineInfo(name: member.Name)
        {
            Kind = member.Kind,
            OwnerType = member.OwnerType,
            MeType = member.MeType,
            Parameters = member.Parameters
                               .Select(selector: p => RoutineInfo.SubstituteParameterType(param: p, substitution: subs))
                               .ToList(),
            ReturnType = member.ReturnType == null
                ? null
                : RoutineInfo.SubstituteType(type: member.ReturnType, substitution: subs),
            IsFailable = member.IsFailable,
            DeclaredMutation = member.DeclaredMutation,
            MutationCategory = member.MutationCategory,
            GenericParameters = remaining.Count > 0 ? remaining : null,
            GenericConstraints = member.GenericConstraints?.Where(predicate: c => !subs.ContainsKey(key: c.ParameterName))
                                       .ToList() is { Count: > 0 } kept
                ? kept
                : null,
            Visibility = member.Visibility,
            Location = member.Location,
            Documentation = member.Documentation,
            Module = member.Module,
            ModulePath = member.ModulePath,
            Annotations = member.Annotations,
            CallingConvention = member.CallingConvention,
            IsVariadic = member.IsVariadic,
            IsDangerous = member.IsDangerous,
            IsSynthesized = member.IsSynthesized,
            TypeArguments = bound,
            GenericDefinition = member.GenericDefinition ?? member,
            WrapperForwarderInnerMemberRoutine = member.WrapperForwarderInnerMemberRoutine,
            WrapperForwarderInnerGenericDef = member.WrapperForwarderInnerGenericDef,
            FailableVariant = member.FailableVariant,
            RecoveryOf = member.RecoveryOf,
            SurfaceRealm = member.SurfaceRealm,
            Recovery = member.Recovery
        };
        return CacheResolvedOwnerMemberRoutine(resolvedMemberRoutine: resolved);
    }

    /// <summary>
    /// The routine a call of the family <paramref name="name"/> on <paramref name="owner"/> with
    /// <paramref name="typeArguments"/> runs: the specialization written for exactly those arguments, or else the
    /// instance of the routine written for their kind (see <see cref="LookupKindGatedMemberRoutine"/>). Null when
    /// neither exists.
    /// </summary>
    public RoutineInfo? LookupFamilyMember(TypeSymbol owner, string name, IReadOnlyList<TypeSymbol> typeArguments)
    {
        return LookupSpecializedMemberRoutine(owner: owner, name: name, typeArguments: typeArguments) ??
               (LookupKindGatedMemberRoutine(owner: owner, name: name, typeArguments: typeArguments) is { } forKind
                   ? GetOrCreateRoutineResolution(genericDef: forKind, typeArguments: typeArguments.ToList())
                   : null);
    }

    /// <summary>
    /// The routine of the family <paramref name="name"/> on <paramref name="owner"/> written for a whole kind of type
    /// argument instead of one type: a generic member routine whose own parameters take
    /// <paramref name="typeArguments"/> under its kind gates (<c>routine Text.to[T]() -> T needs TupleType T</c> for
    /// <c>line.to[(S64, S64)]()</c>). A specialization written for the exact arguments wins over it, so this is asked
    /// only when there is none. Null when no such routine admits the arguments.
    /// </summary>
    public RoutineInfo? LookupKindGatedMemberRoutine(TypeSymbol owner, string name,
        IReadOnlyList<TypeSymbol> typeArguments)
    {
        if (typeArguments.Any(predicate: t => t is GenericParameterTypeSymbol or ErrorTypeSymbol))
        {
            return null;
        }

        var candidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: owner, memberRoutineName: name, candidates: candidates);
        foreach (RoutineInfo candidate in candidates)
        {
            if (candidate is not { IsSpecialization: false, IsRecoveryVariant: false, GenericParameters: { } own } ||
                own.Count != typeArguments.Count)
            {
                continue;
            }

            List<GenericConstraintDeclaration> gates = candidate.GenericConstraints ?? [];
            bool admits = true;
            for (int i = 0; i < own.Count && admits; i++)
            {
                List<GenericConstraintDeclaration> mine = gates.Where(predicate: c => c.ParameterName == own[index: i])
                                                               .ToList();
                admits = mine.Count > 0 &&
                         mine.All(predicate: c => ImplementerSatisfiesConstraint(implementer: typeArguments[index: i],
                             constraint: c));
            }

            if (admits)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Whether the kind gates among <paramref name="constraints"/> (<c>needs ChoiceType T</c>, ...) let
    /// <paramref name="type"/> through. An <c>obeys</c> constraint is not a kind gate.</summary>
    internal static bool KindGatesAdmit(IEnumerable<GenericConstraintDeclaration> constraints, TypeSymbol type)
    {
        return constraints.All(predicate: c => c.ConstraintType switch
        {
            ConstraintKind.ChoiceType => type is ChoiceTypeSymbol,
            ConstraintKind.FlagsType => type is FlagsTypeSymbol,
            // A routine value is a value too: a copy is the same routine.
            ConstraintKind.RecordType => type is RecordTypeSymbol or RoutineTypeSymbol,
            ConstraintKind.EntityType => type is EntityTypeSymbol,
            ConstraintKind.VariantType => type is VariantTypeSymbol,
            ConstraintKind.Obeys or ConstraintKind.AnyType => true,
            _ => false
        });
    }

    /// <summary>
    /// EXISTENCE check: true when <paramref name="type"/> hosts at least one CONCRETE (non-protocol-owner)
    /// overload named <paramref name="memberRoutineName"/>. Unlike <see cref="LookupMemberRoutine"/> this
    /// never needs a unique winner, so it stays correct for an overloaded member (e.g. a container's
    /// <c>getitem(index:)</c> + <c>getitem(range:)</c>) where a name-only unique lookup returns null.
    /// </summary>
    internal bool HasConcreteMemberOverload(TypeSymbol type, string memberRoutineName)
    {
        var candidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: type,
            memberRoutineName: memberRoutineName,
            candidates: candidates);
        return candidates.Any(predicate: c => c.OwnerType is not ProtocolTypeSymbol);
    }

    internal void CollectMemberRoutineCandidates(TypeSymbol type, string memberRoutineName,
        List<RoutineInfo> candidates, TypeSymbol? forImplementer = null)
    {
        if (_routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
                value: out Dictionary<string, List<RoutineInfo>>? byName) &&
            byName.TryGetValue(key: memberRoutineName,
                value: out List<RoutineInfo>? memberRoutines))
        {
            candidates.AddRange(collection: VisibleOverloads(overloads: memberRoutines));
        }

        if (type is ProtocolTypeSymbol proto)
        {
            foreach (ProtocolMemberRoutineInfo protoMemberRoutine in proto.MemberRoutines.Where(
                         predicate: m => m.Name == memberRoutineName))
            {
                candidates.Add(item: SynthesizeProtocolMemberRoutine(proto: proto,
                    protoMemberRoutine: protoMemberRoutine,
                    ownerType: type));
            }
        }

        if (type.IsGenericResolution)
        {
            CollectGenericResolutionCandidates(type: type,
                memberRoutineName: memberRoutineName,
                candidates: candidates);
        }

        // A universal DEFAULT member (e.g. `T.hijack() -> Hijacked[T]`) must NOT be substituted onto a bare
        // GENERIC DEFINITION. CollectGenericResolutionCandidates walks a concrete instance's genericDef to
        // re-substitute its OWN generic members; if the default is substituted onto the bare def here it
        // produces an UNRECOVERABLE `Hijacked[<bare def>]` return (the universal `T` binds to the def, not the
        // instance), which then pollutes the concrete instance's candidate set and — being a same-name overload
        // — can win over the correct `Hijacked[ListEmittable[S32]]`, link-failing on the bare symbol. The
        // concrete instance collects the default itself (with the right `T -> ListEmittable[S32]`), so skipping
        // it for the generic-def pass loses nothing.
        // Judged against the concrete implementer while walking its protocols (see LookupMemberRoutine).
        // Only for the type itself: while its protocols are walked (`forImplementer` set) the default was already
        // added for the implementer, and bound to a protocol it would give `T.hijack()` the protocol as `T`.
        if (forImplementer == null && !type.IsGenericDefinition &&
            DefaultMemberRoutine(memberRoutineName: memberRoutineName, forType: type) is { } defaultMember)
        {
            candidates.Add(item: SubstituteMemberRoutineForOwner(memberRoutine: defaultMember,
                resolvedOwner: type)!);
        }

        List<TypeSymbol>? protocols = type switch
        {
            RecordTypeSymbol r => r.ImplementedProtocols,
            EntityTypeSymbol e => e.ImplementedProtocols,
            _ => null
        };

        if (protocols != null)
        {
            foreach (TypeSymbol protocol in protocols)
            {
                CollectMemberRoutineCandidates(type: protocol,
                    memberRoutineName: memberRoutineName,
                    candidates: candidates,
                    forImplementer: forImplementer ?? type);
            }
        }
    }

    /// <summary>
    /// Collects member routine candidates from the generic definition of a resolved generic type,
    /// substituting concrete type arguments for universal-owner candidates.
    /// </summary>
    private void CollectGenericResolutionCandidates(TypeSymbol type, string memberRoutineName,
        List<RoutineInfo> candidates)
    {
        TypeSymbol? genericDef = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };
        if (genericDef == null)
        {
            return;
        }

        var genericCandidates = new List<RoutineInfo>();
        CollectMemberRoutineCandidates(type: genericDef,
            memberRoutineName: memberRoutineName,
            candidates: genericCandidates);
        foreach (RoutineInfo genericCandidate in genericCandidates)
        {
            // A protocol's requirement (`Container.contains(value: T)`, made from the protocol, with no body) is not
            // the type's routine: rebound to the instance it would pass for one and win over the routine that
            // implements it. A routine written for the protocol (`Iterable[T].enumerate()`) is.
            if (genericCandidate is { OwnerType: ProtocolTypeSymbol, IsSynthesized: true } ||
                !ForwardsTo(forwarder: genericCandidate, wrapperType: type))
            {
                continue;
            }

            if (genericCandidate.OwnerType is GenericParameterTypeSymbol)
            {
                candidates.Add(item: genericCandidate);
            }
            else
            {
                RoutineInfo? substituted =
                    SubstituteMemberRoutineForOwner(memberRoutine: genericCandidate,
                        resolvedOwner: type);
                if (substituted != null)
                {
                    candidates.Add(item: substituted);
                }
            }
        }
    }

    /// <summary>
    /// The forwarder of <paramref name="memberRoutineName"/> on <paramref name="wrapperType"/> (a <c>Viewing[X]</c>)
    /// made for its inner type, bound to the receiver, or null when there is none or several (overloads are then
    /// picked by their arguments).
    /// </summary>
    public RoutineInfo? LookupForwarder(TypeSymbol wrapperType, string memberRoutineName, bool? isFailable)
    {
        TypeSymbol? wrapperDef = wrapperType switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            _ => null
        };
        if (wrapperDef == null ||
            !_routinesByOwner.TryGetValue(key: RealmRegistryKey(type: wrapperDef),
                value: out Dictionary<string, List<RoutineInfo>>? ownByName) ||
            !ownByName.TryGetValue(key: memberRoutineName, value: out List<RoutineInfo>? routines))
        {
            return null;
        }

        var fitting = routines.Where(predicate: r => r.WrapperForwarderInnerGenericDef != null &&
                                                     ForwardsTo(forwarder: r, wrapperType: wrapperType))
                              .ToList();
        return fitting.Count == 1
            ? SubstituteMemberRoutineForOwner(memberRoutine: fitting[index: 0], resolvedOwner: wrapperType)
            : null;
    }

    /// <summary>Whether <paramref name="forwarder"/> (when it is one) was made for the inner type of
    /// <paramref name="wrapperType"/>. Any routine that is not a forwarder fits.</summary>
    private static bool ForwardsTo(RoutineInfo forwarder, TypeSymbol wrapperType)
    {
        if (forwarder.WrapperForwarderInnerGenericDef is not { } forwarded ||
            wrapperType.TypeArguments is not [{ } inner, ..])
        {
            return true;
        }

        TypeSymbol innerDef = inner switch
        {
            RecordTypeSymbol { GenericDefinition: { } d } => d,
            EntityTypeSymbol { GenericDefinition: { } d } => d,
            _ => inner
        };
        return ReferenceEquals(objA: innerDef, objB: forwarded) || innerDef.FullName == forwarded.FullName;
    }

    private static bool IsMemberRoutineArgumentAssignable(TypeSymbol source, TypeSymbol target)
    {
        // Compare by Name (includes generic args, e.g. "List[S64]") rather than FullName
        // because arg types constructed during SA may lack a module prefix while registry
        // types are always module-qualified — FullName comparison would break that pairing.
        if (source.Name == target.Name || ImplicitToken.Accepts(source: source, parameter: target))
        {
            return true;
        }

        if (target is ProtocolTypeSymbol targetProto)
        {
            // For generic-protocol targets (e.g. Accessing[Bytes]), require the type-argument
            // to match the source. Without this check, ANY type matches ANY generic protocol —
            // CStr.create(Accessing[Bytes]) "accepts" a Text arg, beating
            // CStr.create(Accessing[Text]) by source order and producing garbled output
            // when SA emits a call to the wrong overload.
            if (targetProto.TypeArguments is { Count: 1 } pTypeArgs)
            {
                return pTypeArgs[index: 0].Name == source.Name ||
                       pTypeArgs[index: 0].FullName == source.FullName;
            }

            return true;
        }

        if (target.Name == "Me")
        {
            return true;
        }

        // A Mielia entity and its shared handle are the same value: an argument typed `Counter` fills a
        // parameter whose `T` became `Roamed[Counter]`, and the other way round.
        return IsRoamedHandleOf(handle: target, entity: source) ||
               IsRoamedHandleOf(handle: source, entity: target);
    }

    /// <summary>True when <paramref name="handle"/> is <c>Roamed[E]</c> for the entity <paramref name="entity"/>.</summary>
    private static bool IsRoamedHandleOf(TypeSymbol handle, TypeSymbol entity)
    {
        return entity is EntityTypeSymbol &&
               handle is RecordTypeSymbol
               {
                   GenericDefinition.Name: RuntimeContract.Roamed, TypeArguments: [{ } inner]
               } && inner.FullName == entity.FullName;
    }

    /// <summary>
    /// Gets all registered routines, excluding pruned generic stubs.
    /// </summary>
    /// <returns>An enumerable of all registered routines.</returns>
    public IEnumerable<RoutineInfo> GetAllRoutines(bool requireLive = true)
    {
        // `_routines` indexes each first-overload routine under BOTH its RegistryKey and its
        // (owner-qualified) BaseName, so `.Values` yields that object twice. Dedup by reference so
        // every consumer (codegen, synthesis passes, the registered-count) sees each routine once
        // instead of ~2x — the inflated count that made a trivial program look like it had 12k
        // routines when it actually has ~6.6k.
        return _routines.Values.Distinct().Where(predicate: r => IsListedRoutine(r: r, requireLive: requireLive));
    }

    /// <summary>The routines <see cref="GetAllRoutines"/> lists whose <see cref="RoutineInfo.Name"/> is
    /// <paramref name="name"/>, read from the by-name index instead of every routine.</summary>
    public IEnumerable<RoutineInfo> GetRoutinesNamed(string name, bool requireLive = true)
    {
        return _routinesByName.TryGetValue(key: name, value: out List<RoutineInfo>? named)
            ? named.Where(predicate: r => IsListedRoutine(r: r, requireLive: requireLive))
            : [];
    }

    /// <summary>Whether <see cref="GetAllRoutines"/> lists <paramref name="r"/>.</summary>
    private bool IsListedRoutine(RoutineInfo r, bool requireLive)
    {
        if (_prunedGenericBases.Count > 0 && _prunedGenericBases.Contains(item: r.BaseName))
        {
            return false;
        }

        // Exclude four categories of routines from codegen output:
        // - Innate routines: buildtime-only stubs (type_name, module_name, etc.) that
        //   BuilderQueryInliningPass folds to literals; they have no body and must never reach codegen.
        // Generic owner definitions are excluded because their bodies are synthesized for each
        // concrete instance; emitting a definition would leave generic placeholders in LLVM IR.
        // - Routines on None owners: None lowers to LLVM void, which is illegal as a parameter type.
        // - Routines on non-live concrete generic owner types: phantom instantiations.
        // When requireLive is false (base build): keep every concrete non-generic-def routine regardless
        // of liveness, so the resident base materializes the full stdlib generic closure ahead of time.
        // Normal builds pass requireLive as true for byte-identical output.
        return
            !r.Annotations.Contains(value: "innate") && (r.OwnerType == null ||
                                                         !r.OwnerType.IsNone &&
                                                         !r.OwnerType.IsGenericDefinition &&
                                                         (r.OwnerType.TypeArguments == null ||
                                                          r.OwnerType.TypeArguments.All(
                                                              predicate: a => !a.IsNone)) &&
                                                         (!requireLive ||
                                                          IsConcreteTypeLive(t: r.OwnerType)));
    }

    /// <summary>
    /// Gets all concrete generic routine resolutions created from generic routine definitions.
    /// </summary>
    public IEnumerable<RoutineInfo> GetAllRoutineResolutions()
    {
        return _routineResolutions.Values;
    }

    /// <summary>How many concrete generic routine resolutions there are: a caller that grouped them sees from a change
    /// of it that new ones were made.</summary>
    public int RoutineResolutionCount => _routineResolutions.Count;

    /// <summary>
    /// Removes generic-definition routines that were never instantiated for any concrete type.
    /// Called at the end of Phase 6 global desugaring, after all variant and wired bodies have
    /// been generated. Routines whose <c>BaseName</c> has no concrete entry in either
    /// <c>_routines</c> or <c>_routineResolutions</c> are marked as pruned and excluded from
    /// subsequent <see cref="GetAllRoutines"/> calls (codegen, AST printer, etc.).
    /// </summary>
    public void PruneUnusedGenericRoutines()
    {
        HashSet<string> concreteBases = CollectConcreteBasenames();
        MarkUninstantiatedGenericBases(concreteBases: concreteBases);
        MarkErrorTypedRoutineBases();
    }

    /// <summary>Collects base names of all routines that have at least one concrete (non-generic) instance.</summary>
    private HashSet<string> CollectConcreteBasenames()
    {
        var concreteBases =
            new HashSet<string>(capacity: _routines.Count + _routineResolutions.Count);
        foreach (RoutineInfo r in _routines.Values)
        {
            if (!r.IsGenericDefinition)
            {
                concreteBases.Add(item: r.BaseName);
            }
        }

        foreach (RoutineInfo r in _routineResolutions.Values)
        {
            concreteBases.Add(item: r.BaseName);
        }

        return concreteBases;
    }

    /// <summary>Marks every generic-definition base name that has no concrete instance as pruned.</summary>
    private void MarkUninstantiatedGenericBases(HashSet<string> concreteBases)
    {
        foreach (RoutineInfo r in _routines.Values)
        {
            if (r.IsGenericDefinition && !concreteBases.Contains(item: r.BaseName))
            {
                _prunedGenericBases.Add(item: r.BaseName);
            }
        }
    }

    /// <summary>
    /// Marks routine base names where any routine has <c>&lt;error&gt;</c> in a parameter or return
    /// type — these arise from unresolved implicit-generic parameters and can never be called validly.
    /// </summary>
    private void MarkErrorTypedRoutineBases()
    {
        foreach (RoutineInfo r in _routines.Values)
        {
            if (r.Parameters.Any(predicate: p => p.Type.Name.Contains(value: "<error>")) ||
                (r.ReturnType?.Name.Contains(value: "<error>") ?? false))
            {
                _prunedGenericBases.Add(item: r.BaseName);
            }
        }
    }

    /// <summary>
    /// Returns true if the routine with the given base name was pruned as an unused generic.
    /// Used by the desugaring pipeline to also evict matching entries from the variant-body dictionary.
    /// </summary>
    public bool IsRoutinePruned(string baseName)
    {
        return _prunedGenericBases.Contains(item: baseName);
    }

    /// <summary>
    /// Gets the memberRoutines registered DIRECTLY on a type's own table (raw). Returns empty for a generic
    /// resolution like <c>List[S64]</c> whose concrete owner is never written into
    /// <c>_routinesByOwner</c>. Callers that need the resolved own-memberRoutine set of a generic resolution
    /// (e.g. unified teardown/copy lifecycle resolution) must use
    /// <see cref="GetOwnMemberRoutinesResolved"/> instead.
    /// </summary>
    /// <param name="type">The type to get memberRoutines for.</param>
    /// <returns>An enumerable of all memberRoutines for the type.</returns>
    public IEnumerable<RoutineInfo> GetMemberRoutinesForType(TypeSymbol type)
    {
        return _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
            value: out Dictionary<string, List<RoutineInfo>>? byName)
            ? OwnerMemberRoutines(byName: byName)
            : [];
    }

    /// <summary>The cache key of a type's own member routines: which surface routines are seen depends on the
    /// code asking (see <see cref="VisibleOverloads"/>).</summary>
    private string MemberRoutinesCacheKey(TypeSymbol type)
    {
        string? viewer = _surfaceViewSet
            ? _surfaceView
            : _stdlibSourceScopes == 0
                ? ResolutionRealm
                : null;
        return viewer == null
            ? $"lib:{ResolutionRealm}|{type.RealmQualifiedName}"
            : $"{viewer}|{type.RealmQualifiedName}";
    }

    private readonly Dictionary<string, List<RoutineInfo>> _memberRoutinesForTypeCache =
        new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// The unified own-memberRoutine resolver: returns the memberRoutines a type provides ITSELF, including — for a
    /// generic resolution — the generic definition's own memberRoutines substituted for this owner (via
    /// <see cref="SubstituteMemberRoutineForOwner"/>) for every name the concrete owner has none of in
    /// <c>_routinesByOwner</c>.
    /// This is the single source of truth the find-side and the lifecycle (teardown/copy) passes share,
    /// so <c>GetMemberRoutinesForType</c> (raw) and <see cref="LookupMemberRoutine"/> can no longer disagree about
    /// whether e.g. <c>Retained[Tracer]</c> has a <c>destruct</c>.
    ///
    /// <para>Plain OWN-memberRoutine enumeration only — no protocol-memberRoutine synthesis, no universal-memberRoutine
    /// stub, no marker/wrapper unwrap (those are dispatch concerns). That keeps it from surfacing the
    /// no-owner universal <c>T.destroy</c> stub for a borrowed referent. Results are cached per
    /// <c>FullName</c>; only fully-concrete resolutions are admitted to the cache.</para>
    /// </summary>
    public IEnumerable<RoutineInfo> GetOwnMemberRoutinesResolved(TypeSymbol type)
    {
        bool hasOwn = _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
            value: out Dictionary<string, List<RoutineInfo>>? ownByName);
        if (!type.IsGenericResolution || type.TypeArguments is null ||
            type.TypeArguments.Any(predicate: a =>
                a is GenericParameterTypeSymbol or ErrorTypeSymbol || a.IsNone))
        {
            return hasOwn
                ? OwnerMemberRoutines(byName: ownByName)
                : [];
        }

        if (hasOwn)
        {
            // A concrete instance can hold routines of its own before its definition's routines are built for it: a
            // routine the builder writes for this instance alone (a protocol default `List[S32].where`). Those do not
            // stand for the rest, so a definition routine of a name the instance has not got yet is the definition's
            // one, written for this instance (`List[S32].destruct`). Read without that, a local of the instance would
            // have no teardown.
            var own = OwnerMemberRoutines(byName: ownByName).ToList();
            var ownNames = new HashSet<string>(collection: own.Select(selector: m => m.Name),
                comparer: StringComparer.Ordinal);
            return own.Concat(second: DefinitionMemberRoutinesFor(type: type)
                              .Where(predicate: m => !ownNames.Contains(item: m.Name)));
        }

        return DefinitionMemberRoutinesFor(type: type);
    }

    /// <summary>The routines named <paramref name="name"/> among <see cref="GetOwnMemberRoutinesResolved"/>, in the same
    /// order. Only the definition's routines of that name are written for a generic resolution, so asking a type for its
    /// <c>destruct</c> does not write every other routine of its definition for it.</summary>
    public List<RoutineInfo> GetOwnMemberRoutinesResolvedNamed(TypeSymbol type, string name)
    {
        bool hasOwn = _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: type),
            value: out Dictionary<string, List<RoutineInfo>>? ownByName);
        List<RoutineInfo> own = hasOwn && ownByName!.TryGetValue(key: name, value: out List<RoutineInfo>? ownList)
            ? VisibleOverloads(overloads: ownList).ToList()
            : [];
        if (own.Count > 0 || !type.IsGenericResolution || type.TypeArguments is null ||
            type.TypeArguments.Any(predicate: a =>
                a is GenericParameterTypeSymbol or ErrorTypeSymbol || a.IsNone))
        {
            return own;
        }

        return DefinitionMemberRoutinesNamed(type: type, name: name);
    }

    /// <summary>The routines named <paramref name="name"/> of a concrete generic resolution's definition, written for
    /// that resolution, cached per resolution and name. Taken from <see cref="DefinitionMemberRoutinesFor"/> when the
    /// whole set is already written.</summary>
    private List<RoutineInfo> DefinitionMemberRoutinesNamed(TypeSymbol type, string name)
    {
        string typeKey = MemberRoutinesCacheKey(type: type);
        if (_memberRoutinesForTypeCache.TryGetValue(key: typeKey, value: out List<RoutineInfo>? all))
        {
            return all.Where(predicate: m => m.Name == name)
                      .ToList();
        }

        (string, string) key = (typeKey, name);
        if (_namedMemberRoutinesForTypeCache.TryGetValue(key: key, value: out List<RoutineInfo>? cached))
        {
            return cached;
        }

        var result = new List<RoutineInfo>();
        TypeSymbol? genericDef = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };
        if (genericDef != null && !ReferenceEquals(objA: genericDef, objB: type) &&
            _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: genericDef),
                value: out Dictionary<string, List<RoutineInfo>>? defByName) &&
            defByName.TryGetValue(key: name, value: out List<RoutineInfo>? defList))
        {
            AddResolvedOwnMemberRoutines(type: type,
                defByName: new Dictionary<string, List<RoutineInfo>>(comparer: StringComparer.Ordinal)
                {
                    [key: name] = defList
                },
                result: result);
        }

        _namedMemberRoutinesForTypeCache[key: key] = result;
        return result;
    }

    private readonly Dictionary<(string, string), List<RoutineInfo>> _namedMemberRoutinesForTypeCache = [];

    /// <summary>The routines of a concrete generic resolution's definition, written for that resolution (see
    /// <see cref="GetOwnMemberRoutinesResolved"/>), cached per resolution.</summary>
    private List<RoutineInfo> DefinitionMemberRoutinesFor(TypeSymbol type)
    {

        // Cache key is realm-QUALIFIED: RV and MI resolutions share a realm-free FullName
        // (`System.List[System.U64]`), so a FullName key would cross-contaminate — the first-computed realm's
        // member set (e.g. MI List's `inner`-forwarders) would be served for the other realm's instance.
        if (_memberRoutinesForTypeCache.TryGetValue(key: MemberRoutinesCacheKey(type: type),
                value: out List<RoutineInfo>? cached))
        {
            return cached;
        }

        var result = new List<RoutineInfo>();
        TypeSymbol? genericDef = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };
        if (genericDef != null && !ReferenceEquals(objA: genericDef, objB: type) &&
            _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: genericDef),
                value: out Dictionary<string, List<RoutineInfo>>? defByName))
        {
            AddResolvedOwnMemberRoutines(type: type, defByName: defByName, result: result);
        }

        _memberRoutinesForTypeCache[key: MemberRoutinesCacheKey(type: type)] = result;
        return result;
    }

    /// <summary>The owned-value lifecycle of a type, resolved through the single unified own-memberRoutine
    /// resolver (<see cref="GetOwnMemberRoutinesResolved"/>) so the teardown and copy passes agree about
    /// generic resolutions like <c>Retained[Tracer]</c> / <c>Optional[Text]</c>.</summary>
    public readonly record struct Lifecycle(
        RoutineInfo? Store,
        RoutineInfo? Destroy,
        bool IsBorrow);

    /// <summary>
    /// Lifecycle and reference are governed by the four wired routines
    /// <c>create</c>/<c>refer</c>/<c>control</c>/<c>destruct</c> — the system is AGNOSTIC to
    /// specific wrapper-type names (no hardcoded Viewing/Modifying/Hijacked list). Teardown simply calls
    /// <c>destruct</c> uniformly: it is a real destructor on owning types and a no-op on the
    /// access/borrow wrappers, so firing it is always safe by construction. The only thing this gate
    /// excludes is the ABSTRACT tier — generic parameters and protocols (the latter also covering the
    /// <c>Accessing</c>/<c>Controlling</c> access markers) — which have no concrete <c>destruct</c> to
    /// resolve. The one remaining hazard, a <c>T</c> reference bound to the bare referent type via the
    /// reference primitives <c>refer</c>/<c>control</c>/<c>as_entity</c>, is excluded at the binding
    /// site by <c>ScopeTeardownLoweringPass.IsViewBinding</c> (keyed on the producing verb, since the
    /// binding's static type is the referent itself, not a borrow wrapper).
    /// </summary>
    private static bool IsBorrowTier(TypeSymbol type)
    {
        return type is GenericParameterTypeSymbol or ProtocolTypeSymbol;
    }

    /// <summary>
    /// If <paramref name="type"/> is an RC wrapper (Retained/Tracked/Guarded/Witnessed/Roamed) — matched
    /// by its generic base name — returns that base name, else null. Used to redirect the abstract
    /// <c>store</c> hook to the wrapper's concrete refcount copy verb (see
    /// <c>RuntimeContract.RcCopyVerb</c>).
    /// </summary>
    internal static string? GetRcWrapperBaseName(TypeSymbol type)
    {
        // Prefer the generic DEFINITION's name (a resolution's own Name may carry a module prefix, e.g.
        // `System.Roamed[...]`, which would not match the bare `Roamed` allowlist). `BareName` drops the
        // `[typeargs]` suffix, so no manual bracket parsing here.
        string? baseName = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } gd } => gd.BareName,
            RecordTypeSymbol r => r.BareName,
            _ => null
        };

        return baseName is not null && RuntimeContract.RcWrapperBaseNames.Contains(item: baseName)
            ? baseName
            : null;
    }

    /// <summary>
    /// Resolves a type's owned-value lifecycle: its retaining <c>store</c> (a hand-written, i.e.
    /// non-synthesized, zero-arg <c>store</c> on a record — the managed-leaf retain hook), its
    /// <c>destruct</c> (preferring the user-written one), and whether it is a borrow-tier type. The
    /// teardown and copy lowering passes both drive off THIS one decision, so a value is either both
    /// retaining-copied and balanced-destroyed, or neither — never the asymmetry that double-freed
    /// before. Resolved via <see cref="GetOwnMemberRoutinesResolved"/>, so it works for generic resolutions.
    /// </summary>
    // True iff a memberRoutine's owner-level `needs <param> obeys <Protocol>` constraints HOLD for the concrete
    // owner's type args. e.g. `Array[T,N].assign() needs T obeys Assignable` — for `Array[Node]` the map
    // T→Node fails (an entity is not Assignable), so the store hook must NOT be handed to the copy-lowering
    // pass: injecting a `needs`-gated memberRoutine whose constraint is unmet produces a body that can't resolve
    // its inner `element.assign()` → the "declared+called but never defined" over-prune crash. Monomorph's
    // ConstraintsSatisfied deliberately trusts SA for `Obeys`, and no SA site rejects `var b = a` on a
    // container of a non-Assignable element, so this is the guard that keeps the injection honest.
    private bool OwnerConstraintsSatisfied(RoutineInfo memberRoutine, TypeSymbol ownerType)
    {
        if (memberRoutine.GenericConstraints is not { Count: > 0 } constraints)
        {
            return true;
        }

        // The owner's parameter names come from its generic definition, whether it is a record (`Optional[T]`) or
        // an entity (`List[T]`).
        List<string>? paramNames = ownerType switch
        {
            RecordTypeSymbol { GenericDefinition: { } recordDef } => recordDef.GenericParameters,
            EntityTypeSymbol { GenericDefinition: { } entityDef } => entityDef.GenericParameters,
            _ => null
        } ?? ownerType.GenericParameters;
        List<TypeSymbol>? args = ownerType.TypeArguments;
        if (paramNames is null || args is null)
        {
            return true;
        }

        var subs = new Dictionary<string, TypeSymbol>(comparer: StringComparer.Ordinal);
        for (int i = 0; i < paramNames.Count && i < args.Count; i++)
        {
            subs[key: paramNames[index: i]] = args[index: i];
        }

        foreach (GenericConstraintDeclaration c in constraints)
        {
            if (subs.TryGetValue(key: c.ParameterName, value: out TypeSymbol? actual) &&
                !ImplementerSatisfiesConstraint(implementer: actual, constraint: c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the <see cref="Lifecycle"/> (store/destroy hooks) for <paramref name="type"/>, or a borrow-tier sentinel for generic/protocol types.</summary>
    public Lifecycle GetLifecycle(TypeSymbol type)
    {
        if (IsBorrowTier(type: type))
        {
            return new Lifecycle(Store: null, Destroy: null, IsBorrow: true);
        }

        // A stored value of a protocol gets its routines when the program's bodies are about to be analyzed, after an
        // earlier question about it: its answer is never kept.
        if (DispatchedProtocol(type: type) != null)
        {
            return FindLifecycle(type: type);
        }

        // Asked for the same types again and again by the lowering passes and the emitter. The answer depends on
        // what the asking code sees and on what the registry and the types hold, as a member lookup does.
        var key = new SpecializedMemberRoutinesKey(Owner: type,
            Name: "",
            SurfaceViewSet: _surfaceViewSet,
            SurfaceView: _surfaceView,
            InStdlibSource: _stdlibSourceScopes != 0,
            Realm: ResolutionRealm,
            Version: TypeShapeVersion.Current);
        if (_lifecycles.TryGetValue(key: key, value: out Lifecycle known))
        {
            return known;
        }

        Lifecycle found = FindLifecycle(type: type);
        if (key.Version == TypeShapeVersion.Current)
        {
            _lifecycles[key: key] = found;
        }

        return found;
    }

    private readonly Dictionary<SpecializedMemberRoutinesKey, Lifecycle> _lifecycles = [];

    /// <summary>The work of <see cref="GetLifecycle"/>, without the memo.</summary>
    private Lifecycle FindLifecycle(TypeSymbol type)
    {
        var own = new List<RoutineInfo>(collection: GetOwnMemberRoutinesResolvedNamed(type: type, name: "destruct"));
        own.AddRange(collection: GetOwnMemberRoutinesResolvedNamed(type: type,
            name: RuntimeContract.Duplication.Share));
        RoutineInfo? destroy = own
                              .Where(predicate: m =>
                                   m.Name == "destruct" && m.Parameters.Count == 0)
                              .OrderBy(keySelector: m => m.IsSynthesized
                                   ? 1
                                   : 0)
                              .FirstOrDefault();
        // A routine type owns no routines until a lookup writes its derives for it, so they are looked up here.
        if (type is RoutineTypeSymbol)
        {
            destroy ??= LookupMemberRoutine(type: type, memberRoutineName: RuntimeContract.Destroy);
        }

        RoutineInfo? store = ResolveStoreHook(type: type, own: own);
        return new Lifecycle(Store: store, Destroy: destroy, IsBorrow: false);
    }

    /// <summary>
    /// The store-site hook the copy-lowering pass injects at each <c>store</c> point to make an aliased
    /// value sound: the RC <c>share</c> verb for a Mielia RC wrapper, the deep <c>duplicate</c> for a
    /// variant with a destructible arm, or the retaining record <c>assign</c> (hand-written, or the
    /// synthesized field-walk when a field itself retains). Null ⇒ the value is not Assignable and no
    /// implicit copy is injected.
    /// </summary>
    private RoutineInfo? ResolveStoreHook(TypeSymbol type, List<RoutineInfo> own)
    {
        // Variant MUST be checked before RecordTypeSymbol: VariantTypeSymbol is a RecordTypeSymbol subclass,
        // so `type is RecordTypeSymbol` would otherwise capture variants and give them the record
        // field-walk copy — but a variant is a { tag, payload } union whose deep copy needs tag
        // dispatch (BuildVariantCopyBody). Using the record copy on a variant double-frees / corrupts
        // its heap arm (the nested_serialize regression).
        // RC wrappers (Retained/Tracked/Guarded/Witnessed/Roamed) define no literal `store` memberRoutine — their
        // retaining copy IS the refcount verb (retain/track/share/watch/roam). LookupMemberRoutine redirects
        // `store`→that verb, but GetOwnMemberRoutinesResolved (below) never surfaces a `store` for them, so the
        // record branch's name=="share" filter would miss it → Store=null → no retain injected. A container
        // storing a Roamed element (`List[Roamed[E]].add_last`'s `poke(value)`) then aliases without a
        // refcount bump → the element dangles when the caller's handle releases (the List[entity] UAF).
        // Resolve the copy verb through the redirect so instantiated generic bodies get a real retaining
        // copy — checked BEFORE the RecordTypeSymbol branch (RC wrappers ARE records). AUTO-RETAIN IN BOTH
        // REALMS (2026-09-21): an RC copy IS an implicit `share` (a refcount bump), so `var b = rc` is allowed
        // and copy-lowering injects the retain here; release is already automatic (`destruct` at teardown IS
        // the decrement — see Retained.rvr). This is the store side of the copy-policy decoupling; thread-
        // boundary crossing stays barred separately via `IsThreadUnsafeReferenceWrapper`. (MI already relied on
        // this for `Roamed[E]` container elements; Revare now shares the retaining-copy path.)
        if (GetRcWrapperBaseName(type: type) is not null)
        {
            // RC copy verb is `share` (the refcount-bump co-owner mint) — renamed from the STEP-3 unified
            // `store` so it reads as the explicit-share op and is distinct from value-record `store`.
            return LookupMemberRoutine(type: type,
                memberRoutineName: RuntimeContract.RefCount.Share);
        }

        // A stored value of a protocol that is a value keeps its record in memory of its own (or one more holder of a
        // Mielia entity's handle): its copy is the `share` the builder writes for it, balanced by its `destruct`.
        if (DispatchedProtocol(type: type) != null)
        {
            return DispatchRoutines(dispatched: type)
               .FirstOrDefault(predicate: m => m.Name == RuntimeContract.Duplication.Share);
        }

        // A routine value holds its lambda's counted payload: its copy step is one more holder (the `share` derive for
        // a RoutineType in Derivation.rvr), balanced by its `destruct` at teardown.
        if (type is RoutineTypeSymbol)
        {
            return own.FirstOrDefault(predicate: m =>
                       m.Name == RuntimeContract.Duplication.Share && m.Parameters.Count == 0) ??
                   LookupMemberRoutine(type: type, memberRoutineName: RuntimeContract.Duplication.Share);
        }

        if (type is VariantTypeSymbol variant)
        {
            // A variant is copied like a record: its copy step rebuilds the live case around that case's own
            // copy, so a case holding a handle (a Text buffer, an RC wrapper) gains one more holder instead of
            // being aliased bit for bit. A variant with an ENTITY case owns that entity (it drops it), so `=` never
            // copies it: it moves with `steal`, or is copied on purpose with `.duplicate()`. No hook then.
            return IsCopiedByAssignment(type: variant) && VariantHasDestructibleArm(variant: variant)
                ? own.FirstOrDefault(predicate: m => m.Name == RuntimeContract.Duplication.Share && m.Parameters.Count == 0)
                : null;
        }

        // A stored value of a protocol is copied by the routine the builder writes for it (a record copy kept in
        // memory of its own, one more holder of a handle), or not at all when it keeps entities.
        if (DispatchedProtocol(type: type) != null)
        {
            return IsEntityKind(type: type)
                ? null
                : own.FirstOrDefault(predicate: m => m.Name == RuntimeContract.Duplication.Share && m.Parameters.Count == 0);
        }

        if (type is RecordTypeSymbol rec)
        {
            // A value aggregate holding an entity (a tuple or variant holding a `Battery`) is never copied by
            // `=`: it moves with `steal`, or is copied on purpose with `.duplicate()`. No copy step then.
            if (rec is { IsGenericResolution: true } && IsEntityKind(type: rec))
            {
                return null;
            }

            // A hand-written store is always a retaining copy (the managed-leaf retain hook,
            // e.g. Text/Decimal bumping a shared controller). Skip it when its owner-level `needs`
            // constraint is unmet for the concrete type — e.g. `Array[SomeEntity]` whose element-loop
            // store `needs T obeys Assignable` (an entity is not Assignable): returning it would inject a
            // store whose body can't resolve → over-prune crash. Store=null ⇒ the value is not Assignable
            // and the implicit copy is (correctly) not injected.
            RoutineInfo? store = own.FirstOrDefault(predicate: m =>
                m.Name == "share" && m.Parameters.Count == 0 && !m.IsSynthesized &&
                OwnerConstraintsSatisfied(memberRoutine: m, ownerType: type));

            if (store is not null && !HandWrittenStoreRetains(record: rec))
            {
                store = null;
            }

            // The synthesized record store is field-delegating (WiredRoutinePass.
            // BuildRecordCopyBody) — symmetric with the field-delegating synthesized destroy.
            // Treat it as a retaining copy iff some field itself needs one, so it gets injected
            // at copy sites and balances the per-field destroy at teardown (else: double-free).
            if (store is null && RecordHasRetainingMemberVariable(record: rec))
            {
                store = own.FirstOrDefault(predicate: m =>
                    m.Name == "share" && m.Parameters.Count == 0);
            }

            return store;
        }

        return null;
    }

    /// <summary>
    /// Whether a variant has at least one arm whose payload owns a real destructor — i.e. an arm type
    /// with a non-borrow <c>destruct</c> (a heap entity/collection, a managed leaf like <c>Text</c>, or
    /// a record that transitively owns one). Such an arm double-frees on bitwise alias, so the variant
    /// needs a synthesized deep <c>copy</c>. None/None/scalar arms are safe to bitwise-copy and are
    /// ignored. Drives the variant branch of <see cref="GetLifecycle"/> and the copy/Copyable synthesis.
    /// </summary>
    public bool VariantHasDestructibleArm(VariantTypeSymbol variant)
    {
        if (variant.IsGenericDefinition)
        {
            return false;
        }

        foreach (VariantMemberInfo member in variant.Members)
        {
            if (member.IsNone || member.Type is null)
            {
                continue;
            }

            Lifecycle armLc = GetLifecycle(type: member.Type);
            if (!armLc.IsBorrow && armLc.Destroy is not null)
            {
                return true;
            }

            // An ENTITY arm is a heap reference with a destructor and double-frees on bitwise alias,
            // even when its (generic-instance) destructor isn't materialized yet at this phase — so
            // GetLifecycle reports a null Destroy. Recognize it directly by kind (mirrors the copy
            // body in WiredRoutinePass.BuildVariantCopyBody, which copies every non-borrow arm).
            if (member.Type is EntityTypeSymbol)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a record's hand-written <c>assign</c> really retains. A non-generic one does (the managed
    /// leaf hook of <c>Text</c>/<c>Decimal</c>). A generic record's hand-written store only retains through
    /// its type arguments: <c>Array[T, N]</c> stores element by element, <c>Hijacked[T]</c> copies the
    /// pointer. When no argument itself needs a retaining copy (<c>Array[U64, 6]</c>,
    /// <c>Hijacked[Array[U64, 6]]</c>) the store is a bitwise duplicate, so no call is injected and the
    /// value is trivially Assignable.
    /// </summary>
    private bool HandWrittenStoreRetains(RecordTypeSymbol record)
    {
        return record.TypeArguments is not { Count: > 0 } typeArgs ||
               typeArgs.Any(predicate: arg => GetLifecycle(type: arg).Store is not null);
    }

    /// <summary>
    /// Whether a record transitively contains a field that needs a retaining copy — i.e. a
    /// field whose type has a hand-written <c>store</c> (a managed leaf such as <c>Text</c> or
    /// <c>Decimal</c>), or a composite record that itself contains one. Drives whether the
    /// synthesized field-delegating <c>store</c> counts as retaining in <see cref="GetLifecycle"/>.
    /// </summary>
    private bool RecordHasRetainingMemberVariable(RecordTypeSymbol record,
        HashSet<string>? visited = null)
    {
        if (record.BackendType != null || record.MemberVariables is null)
        {
            return false;
        }

        visited ??= new HashSet<string>();
        if (!visited.Add(item: record.FullName ?? record.Name))
        {
            return false; // recursive-record cycle guard
        }

        foreach (MemberVariableInfo field in record.MemberVariables)
        {
            // A routine value holds a counted payload: copying it adds a holder.
            if (field.Type is RoutineTypeSymbol)
            {
                return true;
            }

            if (field.Type is not RecordTypeSymbol fieldRec)
            {
                continue;
            }

            // An RC handle field (Retained/Guarded/Roamed/...) gains one more holder on every copy: its copy step is
            // the refcount bump (the same rule ResolveStoreHook applies to the handle itself).
            if (GetRcWrapperBaseName(type: fieldRec) is not null)
            {
                return true;
            }

            List<RoutineInfo> fieldOwn = GetOwnMemberRoutinesResolvedNamed(type: fieldRec, name: "share");
            if (fieldOwn.Any(predicate: m =>
                    m.Name == "share" && m.Parameters.Count == 0 && !m.IsSynthesized) &&
                HandWrittenStoreRetains(record: fieldRec))
            {
                return true;
            }

            if (RecordHasRetainingMemberVariable(record: fieldRec, visited: visited))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets or creates a resolved generic routine.
    /// </summary>
    /// <param name="genericDef">The generic routine definition.</param>
    /// <param name="typeArguments">The type arguments for resolution.</param>
    /// <returns>The resolved routine (cached if already created).</returns>
    public RoutineInfo GetOrCreateRoutineResolution(RoutineInfo genericDef,
        List<TypeSymbol> typeArguments)
    {
        RoutineInfo resolved = genericDef.CreateInstance(typeArguments: typeArguments);
        string key = resolved.RegistryKey;

        if (_routineResolutions.TryGetValue(key: key, value: out RoutineInfo? existing))
        {
            return existing;
        }

        _routineResolutions[key: key] = resolved;

        return resolved;
    }

    #endregion

    #region Protocol Type Substitution

    /// <summary>
    /// Recursively substitutes generic type parameters in a type.
    /// Handles both direct parameters (T -> S64) and composite types (Iterator[T] -> Iterator[S64]).
    /// </summary>
    private TypeSymbol SubstituteTypeInProtocol(TypeSymbol type,
        Dictionary<string, TypeSymbol> substitution)
    {
        // Direct substitution for generic parameters
        if (type is GenericParameterTypeSymbol &&
            substitution.TryGetValue(key: type.Name, value: out TypeSymbol? sub))
        {
            return sub;
        }

        // Recursive substitution in type arguments
        if (type.TypeArguments is not { Count: > 0 })
        {
            return type;
        }

        bool anyChanged = false;
        var newArgs = new List<TypeSymbol>();
        foreach (TypeSymbol arg in type.TypeArguments)
        {
            TypeSymbol resolved = SubstituteTypeInProtocol(type: arg, substitution: substitution);
            newArgs.Add(item: resolved);
            if (!ReferenceEquals(objA: resolved, objB: arg))
            {
                anyChanged = true;
            }
        }

        if (!anyChanged)
        {
            return type;
        }

        // Get the generic definition and create a new instance with substituted args
        TypeSymbol? genDef = type switch
        {
            EntityTypeSymbol e => e.GenericDefinition,
            RecordTypeSymbol r => r.GenericDefinition,
            ProtocolTypeSymbol p => p.GenericDefinition,
            _ => null
        };

        if (genDef != null)
        {
            return GetOrCreateResolution(genericDef: genDef, typeArguments: newArgs);
        }

        return type;
    }

    /// <summary>
    /// Returns all memberRoutines registered for the given owner type (by FullName key).
    /// Used by SA's eager wrapper-forwarder synthesis to enumerate inner-type memberRoutines.
    /// </summary>
    public List<RoutineInfo> GetMemberRoutinesForOwner(TypeSymbol ownerType)
    {
        return _routinesByOwner.TryGetValue(key: RealmRegistryKey(type: ownerType),
            value: out Dictionary<string, List<RoutineInfo>>? byName)
            ? OwnerMemberRoutines(byName: byName)
               .ToList()
            : [];
    }

    /// <summary>
    /// Enumerates every registered member routine object exactly once. <c>_routinesByOwner</c> holds
    /// the full per-owner memberRoutine lists (including all overloads), which is the comprehensive set the
    /// wired-ness inference pass must iterate. Deduped by reference because the same routine object can
    /// appear under multiple owner keys (e.g. a shell/canonical duplicate of a generic definition).
    /// </summary>
    public IEnumerable<RoutineInfo> EnumerateMemberRoutines()
    {
        var seen = new HashSet<RoutineInfo>(comparer: ReferenceEqualityComparer.Instance);
        return _routinesByOwner
              .Where(predicate: kvp =>
                   kvp.Key != FreeOwnerKey) // free functions are not member routines
              .SelectMany(selector: kvp => OwnerMemberRoutines(byName: kvp.Value))
              .Where(predicate: r => seen.Add(item: r));
    }

    #endregion

    private void AddResolvedOwnMemberRoutines(TypeSymbol type,
        Dictionary<string, List<RoutineInfo>> defByName, List<RoutineInfo> result)
    {
        foreach (RoutineInfo m in OwnerMemberRoutines(byName: defByName))
        {
            // Universal (T-owned) memberRoutines are not the type's OWN memberRoutines — skip them so the
            // no-owner T.destroy stub never leaks in for a borrowed referent.
            if (m.OwnerType is GenericParameterTypeSymbol)
            {
                continue;
            }

            RoutineInfo? sub =
                SubstituteMemberRoutineForOwner(memberRoutine: m, resolvedOwner: type);
            if (sub != null)
            {
                result.Add(item: sub);
            }
        }
    }
}
