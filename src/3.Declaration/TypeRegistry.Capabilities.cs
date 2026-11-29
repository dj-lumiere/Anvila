using SyntaxTree;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Declaration;

/// <summary>
/// Per-type capability queries. Answers "does this type support wired routine X?"
/// recursively, considering generic-def constraints on the routine in question.
/// </summary>
/// <remarks>
/// Used to gate codegen `declare` emission and reachability seeding for wired
/// routine families whose body has a built-in constraint surface that the registered
/// implementation can't satisfy for every instantiation — e.g. `Array[T, N].eq`
/// declares `needs T obeys Equatable`, so `Array[X, 64]` should NOT carry an
/// `eq` symbol because `X` is not equatable.
///
/// Results are cached per FullName + protocol for the lifetime of the registry.
/// Cache entries are conservative — when the cache cannot decide (incomplete type
/// substitution, missing generic def), the query returns true so the caller does
/// not silently drop a needed symbol.
/// </remarks>
public sealed partial class TypeRegistry
{
    private const string ContainsMemberRoutineName = "has";

    private readonly Dictionary<(string FullName, string Protocol), bool> _capabilityCache = new();

    /// <summary>
    /// Keys currently being computed by <see cref="HasCapability"/> — used for cycle detection.
    /// A self-referential type (record containing itself via a wrapper) that re-enters
    /// <see cref="HasCapability"/> for its own key is assumed to be capable (conservative seed)
    /// so the recursion terminates. Written ONLY while the computation is in progress, never
    /// while the final result is being cached.
    /// </summary>
    private readonly HashSet<(string FullName, string Protocol)> _capabilityInProgress = new();

    /// <summary>
    /// Wired routine name -> (protocol it requires the owner to obey, canonical wired-routine name
    /// to look up on the owner). Derived from the single source of truth
    /// <see cref="WiredRoutineCatalog"/> (entries flagged <see cref="WiredViews.Capability"/>); used
    /// by both the constraint walker (which receives a `T obeys P` constraint and must check T) and
    /// the routine-applicability gate (which receives a routine and must check its owner). To add a
    /// wired routine, edit <see cref="WiredRoutineCatalog"/>, not this projection.
    /// </summary>
    private static readonly Dictionary<string, (string Protocol, string WiredName)>
        _wiredRoutineMap = WiredRoutineCatalog.BuildCapabilityMap();

    /// <summary>
    /// Reverse map: protocol -> canonical wired routine that materialises it. Built once
    /// from <see cref="_wiredRoutineMap"/>; the protocol's "canonical" routine is the one
    /// whose wired name matches the protocol's primary operator.
    /// </summary>
    private static readonly Dictionary<string, string> _protocolToWired = BuildProtocolToWired();

    private static Dictionary<string, string> BuildProtocolToWired()
    {
        var result = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
        foreach ((string _, (string proto, string wired)) in _wiredRoutineMap)
        {
            result[key: proto] = wired;
        }

        return result;
    }

    /// <summary>
    /// Returns true when <paramref name="type"/> can host wired routine <paramref name="wiredName"/>
    /// for this concrete instantiation — i.e. all `T obeys P` constraints on the generic-def
    /// version of that routine are satisfied by <paramref name="type"/>'s type arguments,
    /// AND the routine is either defined directly or derivable through the protocol marker.
    /// </summary>
    public bool TypeHasWiredRoutine(TypeSymbol type, string wiredName)
    {
        // The copy step belongs to every value `=` copies, and to a handle that defines its own.
        if (wiredName == RuntimeContract.Duplication.Share)
        {
            return type is GenericParameterTypeSymbol or ErrorTypeSymbol || IsCopiedByAssignment(type: type) ||
                   LookupMemberRoutine(type: type, memberRoutineName: wiredName) is { OwnerType: not ProtocolTypeSymbol };
        }

        if (!_wiredRoutineMap.TryGetValue(key: wiredName,
                value: out (string Protocol, string WiredName) entry))
        {
            return true;
        }

        return HasCapability(type: type, protocol: entry.Protocol, wiredName: entry.WiredName);
    }

    /// <summary>Returns true if the type implements <c>Equatable</c> (eq).</summary>
    public bool TypeHasEquality(TypeSymbol type)
    {
        return TypeHasWiredRoutine(type: type, wiredName: "eq");
    }
    /// <summary>Returns true if the type implements <c>Containable</c> (contains).</summary>
    public bool TypeHasContainment(TypeSymbol type)
    {
        return TypeHasWiredRoutine(type: type, wiredName: ContainsMemberRoutineName);
    }
    /// <summary>Returns true if the type implements <c>Hashable</c> (hash).</summary>
    public bool TypeHasHashing(TypeSymbol type)
    {
        return TypeHasWiredRoutine(type: type, wiredName: "hash");
    }
    /// <summary>Returns true if the type implements <c>Comparable</c> (compare).</summary>
    public bool TypeHasComparison(TypeSymbol type)
    {
        return TypeHasWiredRoutine(type: type, wiredName: "compare");
    }

    private bool HasCapability(TypeSymbol type, string protocol, string wiredName)
    {
        (string FullName, string protocol) cacheKey = (type.FullName, protocol);
        if (_capabilityCache.TryGetValue(key: cacheKey, value: out bool cached))
        {
            return cached;
        }

        // Cycle-breaking: if this key is already on the call stack (a self-referential type,
        // e.g. a record containing itself via a wrapper), return `true` conservatively so the
        // recursion terminates. The conservative assumption cannot produce false positives because
        // any step that proves the type LACKS the capability overwrites the cache before returning.
        if (!_capabilityInProgress.Add(item: cacheKey))
        {
            return true;
        }

        try
        {
            bool result = ComputeCapability(type: type, protocol: protocol, wiredName: wiredName);
            _capabilityCache[key: cacheKey] = result;
            return result;
        }
        finally
        {
            _capabilityInProgress.Remove(item: cacheKey);
        }
    }

    private bool ComputeCapability(TypeSymbol type, string protocol, string wiredName)
    {
        // Generic parameters, error / blank types pass through — they're either further
        // substituted downstream or already a no-op.
        if (type is GenericParameterTypeSymbol or ErrorTypeSymbol || type.IsNone)
        {
            return true;
        }

        // No backend-type shortcut: scalar primitives still define `eq`/`hash` explicitly
        // (see System/Numerics/*.rvr) and will be picked up by the LookupMemberRoutine fallback below.
        // The shortcut used to fire on every `@llvm("…")`-backed record — including aggregate-
        // backed records like `Array[T, N]` (`@llvm("[{N} x {T}]")`) — which masked the
        // generic-constraint check we need for correctness.

        // For a generic resolution G[T1, T2, ...], the generic def's wired-memberRoutine may carry
        // `Ti obeys P` constraints. Each must hold for the corresponding type arg, where
        // the capability being demanded is keyed by P (not by the outer `protocol` we're
        // currently evaluating) — e.g. Array.contains demands `T obeys Equatable`, so we
        // recurse for Equatable on T, not for Container.
        TypeSymbol? genericDef = type switch
        {
            RecordTypeSymbol r => r.GenericDefinition,
            EntityTypeSymbol e => e.GenericDefinition,
            _ => null
        };
        if (genericDef != null && type.TypeArguments is { Count: > 0 } typeArgs &&
            genericDef.GenericParameters is { Count: > 0 } gParams &&
            gParams.Count == typeArgs.Count)
        {
            RoutineInfo? defMemberRoutine =
                LookupMemberRoutine(type: genericDef, memberRoutineName: wiredName);
            if (defMemberRoutine is { GenericConstraints: { Count: > 0 } constraints } &&
                !GenericArgConstraintsHoldForWired(constraints: constraints,
                    gParams: gParams,
                    typeArgs: typeArgs))
            {
                return false;
            }
        }

        // Direct support: type has a CONCRETE impl of the memberRoutine (explicit or synthesised).
        // A lookup that resolves to the ABSTRACT protocol memberRoutine (e.g. `Equatable.eq` for a
        // plain record that neither defines `eq` nor obeys Equatable) does NOT count — it has no
        // body, so reporting capability here would let callers emit a call to the unimplemented
        // abstract symbol (LINKERR). Genuine conformance is established by the TypeObeysProtocol
        // check below (concrete impl) or by obeying the protocol.
        RoutineInfo? direct = LookupMemberRoutine(type: type, memberRoutineName: wiredName);
        if (direct != null && direct.OwnerType is not ProtocolTypeSymbol)
        {
            return true;
        }

        // A name-only lookup returns null when >1 overload shares the name (no first-wins). This is an
        // EXISTENCE check ("does the type host a concrete impl?"), not a unique binding — any concrete
        // overload counts. Probe the candidate set directly so an overloaded member (e.g. a container's
        // `getitem(index:)` + `getitem(range:)`) still reports the capability instead of losing it.
        if (direct == null && HasConcreteMemberOverload(type: type, memberRoutineName: wiredName))
        {
            return true;
        }

        // Marker conformance: the type obeys the named protocol — we expect a body to
        // appear eventually (via auto-synthesis) or for it to be an abstract marker.
        if (TypeObeysProtocol(type: type, protocolName: protocol))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks each <c>Ti obeys P</c> constraint on a generic-def wired routine against the corresponding
    /// type argument: for every obeys-constraint whose parameter maps to a slot, the type arg in that
    /// slot must have P's underlying wired capability. Returns false as soon as one fails; unknown
    /// protocols (marker traits with no wired routine) are skipped.
    /// </summary>
    private bool GenericArgConstraintsHoldForWired(List<GenericConstraintDeclaration> constraints,
        List<string> gParams, List<TypeSymbol> typeArgs)
    {
        foreach (GenericConstraintDeclaration c in constraints)
        {
            if (c.ConstraintType != ConstraintKind.Obeys ||
                c.ConstraintTypes is not { Count: > 0 } protos)
            {
                continue;
            }

            int idx = FindParamSlot(gParams: gParams, paramName: c.ParameterName);
            if (idx < 0)
            {
                continue;
            }

            if (!ProtocolsHoldForArg(protos: protos, argType: typeArgs[index: idx]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Finds the zero-based slot of <paramref name="paramName"/> in <paramref name="gParams"/>,
    /// or -1 when not present.
    /// </summary>
    private static int FindParamSlot(List<string> gParams, string paramName)
    {
        for (int i = 0; i < gParams.Count; i++)
        {
            if (gParams[index: i] == paramName)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Returns false as soon as one of <paramref name="protos"/> names a protocol whose wired
    /// routine <paramref name="argType"/> does not satisfy. Unknown protocols (marker traits with
    /// no canonical wired routine) are skipped — they carry no wired capability to verify.
    /// </summary>
    private bool ProtocolsHoldForArg(List<TypeExpression> protos, TypeSymbol argType)
    {
        return protos.Select(selector: protoExpr => protoExpr.Name)
                     .Where(predicate: name => _protocolToWired.ContainsKey(key: name))
                     .All(predicate: name => HasCapability(type: argType,
                          protocol: name,
                          wiredName: _protocolToWired[key: name]));
    }

    /// <summary>
    /// Whether <c>=</c> copies a value of <paramref name="type"/>. A record (choice, flags, tuple, variant and
    /// handle included) is copied unless it owns an entity (a variant with an entity arm, an <c>Array</c> of
    /// entities) or is an access token, and a routine value is copied too. The copy runs the type's <c>share</c>
    /// step: nothing for plain bits, a walk over the fields for a record or variant, one more holder for a
    /// handle. An entity, a value owning one and a token are never copied by <c>=</c>.
    /// </summary>
    public bool IsCopiedByAssignment(TypeSymbol type)
    {
        return type switch
        {
            RoutineTypeSymbol => true,
            RecordTypeSymbol { IsGenericDefinition: true } => false,
            RecordTypeSymbol record => !RuntimeContract.AccessTokenTypes.Contains(
                item: record.GenericDefinition?.Name ?? record.Name) && !IsEntityKind(type: record),
            _ => false
        };
    }

    /// <summary>
    /// Returns true iff <paramref name="type"/> can auto-derive <c>Assignable</c>:
    /// its LLVM layout contains no <c>ptr</c> (and is not zero-sized in a way that
    /// indicates a managed reference). Concretely:
    /// <list type="bullet">
    ///   <item><description>Records: <see cref="RecordTypeSymbol.LlvmType"/> contains no "ptr" substring.</description></item>
    ///   <item><description>Choice/Flags: always (tag-only layout).</description></item>
    ///   <item><description>Tuples: every element is auto-deriveable.</description></item>
    ///   <item><description>Entities, wrappers, variants, crashables, protocols: never (always ptr-shaped).</description></item>
    ///   <item><description>Routines: yes — a routine value's copy step adds a holder of its lambda's payload.</description></item>
    ///   <item><description>Generic parameters: false (decision deferred to instantiation).</description></item>
    /// </list>
    /// Raw-pointer types like <c>Hijacked[T]</c> and <c>Addr</c> are ptr-shaped and
    /// therefore must opt in manually with a trivial <c>assign() -> Me  return me</c>.
    /// </summary>
    public bool CanAutoDeriveAssignable(TypeSymbol type)
    {
        return type switch
        {
            ChoiceTypeSymbol => true,
            FlagsTypeSymbol => true,
            // A routine VALUE is C's `(fnptr, userdata)` pair, the userdata a lambda's counted payload. Its copy
            // step is one more holder of that payload (its `share`), balanced by its `destruct`, so it is
            // always Assignable, like an RC handle.
            RoutineTypeSymbol => true,
            TupleTypeSymbol tuple => tuple.ElementTypes.All(predicate: CanAutoDeriveAssignable),
            RecordTypeSymbol record => !record.IsGenericDefinition &&
                                     !LayoutContainsPtr(layout: record.LlvmType),
            _ => false
        };
    }

    /// <summary>
    /// Returns true iff <paramref name="type"/> can auto-derive <c>Assignable</c> by FIELD-WALK: every field /
    /// element is itself Assignable — it obeys <c>Assignable</c> (a managed leaf <c>Text</c>/<c>Int</c>, or
    /// an RC wrapper) or cascades. Unlike <see cref="CanAutoDeriveAssignable"/> (no-ptr → a bitwise copy that
    /// is also <c>Copyable</c>), this PERMITS managed (ptr) fields — the synthesized <c>store</c> field-walks
    /// them, calling each field's <c>store</c>. Blocked by an <c>entity</c> or access-token field (no store).
    /// Wrapper types are excluded here — RC wrappers derive <c>Assignable</c> via
    /// <c>ProtocolConformanceAnalyzer.ApplyAutoAssignableConformance</c>, and the borrow/access tokens are
    /// deliberately unAssignable (scope-bound). This is the "identity-less → freely copyable" predicate,
    /// structural — the store-based replacement for the arbitrary <c>IsTriviallyAssignable</c> heuristic.
    /// </summary>
    public bool CanMemberVariableWalkAssignable(TypeSymbol type)
    {
        // An aggregate that holds an entity (a tuple, a variant, a Slots) is kept in one place:
        // a shallow store would make two owners. It is never Assignable, whatever protocols its entity obeys.
        if (IsEntityKind(type: type))
        {
            return false;
        }

        string? wrapperBase = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } gd } => gd.Name,
            RecordTypeSymbol r => r.Name,
            _ => null
        };
        if (wrapperBase != null && RuntimeContract.WrapperTypes.Contains(item: wrapperBase))
        {
            return false;
        }

        // A field is copyable if it derives Assignable trivially/by-walk, OR obeys Assignable — the RC
        // wrappers (Retained/Guarded/Tracked/Witnessed/Roamed) now obey it (copy = an implicit retain/share),
        // so a record holding one is freely copyable via this TypeObeysProtocol path. An `entity` field does
        // NOT obey Assignable → the containing record is entity-kind (move-only), not copyable. A raw
        // `Hijacked`/`Addr` field is left as-is (it opts into `assign` manually, or the record stays
        // non-Assignable) — the raw-pointer escape hatch is the user's responsibility.
        bool MemberVariableAssignable(TypeSymbol f)
        {
            return CanAutoDeriveAssignable(type: f) || CanMemberVariableWalkAssignable(type: f) ||
                   IsCopiedByAssignment(type: f);
        }

        return type switch
        {
            ChoiceTypeSymbol or FlagsTypeSymbol => true,
            TupleTypeSymbol t => t.ElementTypes.All(predicate: MemberVariableAssignable),
            RecordTypeSymbol { IsGenericDefinition: false } r => r.MemberVariables is { Count: > 0 }
                ? r.MemberVariables.All(predicate: m => MemberVariableAssignable(f: m.Type))
                // No AST member variables: an `@llvm` inline-storage record (Array[T,N], Vector[T,N])
                // stores its type-KIND generic args INLINE — cascade storability to them so Array[Text] is
                // Assignable (Text is) but Array[SomeEntity] is NOT (entity has no store). A const-generic
                // VALUE arg (N) stores nothing → filtered out. A field-less record ⇒ vacuously Assignable.
                : (r.TypeArguments ?? []).Where(predicate: a =>
                                              a.Category != TypeModel.Enums.TypeCategory
                                                 .ConstGenericValue)
                                         .All(predicate: MemberVariableAssignable),
            _ => false
        };
    }

    /// <summary>
    /// The induced-KIND predicate: true iff <paramref name="type"/> behaves as an ENTITY — it is a declared
    /// <c>entity</c>, OR a value aggregate (record / tuple / variant / inline <c>@llvm</c> record like
    /// <c>Array[T,N]</c>) that TRANSITIVELY OWNS an entity by value. Ownership is the test: a bare entity
    /// field/element propagates; a WRAPPER field (Retained/Guarded/Roamed/Viewing/… — a copyable handle or a
    /// scope-bound door, never an inline owner) does NOT propagate and STOPS the walk, so a record holding a
    /// <c>Retained[Entity]</c> stays a record. This is the single source of truth for the identity axis
    /// ("move-only + owns its teardown" vs "freely-copyable value"): a type for which this is true must be
    /// moved (<c>steal</c>), not copied, and is responsible for its transitive entities' teardown. An
    /// unresolved generic parameter (or a generic DEFINITION) answers false — kind is decided per concrete
    /// instantiation. Mirrors the structural walk of <see cref="CanMemberVariableWalkAssignable"/> (the dual:
    /// that predicate is blocked BY an entity field; this one detects it).
    /// </summary>
    public bool IsEntityKind(TypeSymbol type)
    {
        // A declared entity is the base case — the walk stops here (no need to descend into its fields). An entity
        // laid out in place (`Slots`) is one whatever it holds.
        if (type is EntityTypeSymbol or RecordTypeSymbol { IsInPlaceEntity: true } ||
            type is RecordTypeSymbol { GenericDefinition: RecordTypeSymbol { IsInPlaceEntity: true } })
        {
            return true;
        }

        // A stored value of a protocol keeps an entity when an entity of the program obeys the protocol: the place has
        // one original then.
        if (DispatchedProtocol(type: type) is { } dispatched)
        {
            return ProtocolHoldsEntities(protocol: dispatched);
        }

        // A zero-is-none record (`@none_is_zero`) names what it reaches by value and holds no entity: freely copyable.
        if (type is RecordTypeSymbol { NoneIsZero: true })
        {
            return false;
        }

        // A wrapper (RC handle / access token / raw pointer) is a DOOR to an entity, not an inline owner: it
        // is itself freely copyable (or scope-bound), so it never confers entity-kind on its holder. Stop.
        string? wrapperBase = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } gd } => gd.Name,
            RecordTypeSymbol r => r.Name,
            _ => null
        };
        if (wrapperBase != null && RuntimeContract.WrapperTypes.Contains(item: wrapperBase))
        {
            return false;
        }

        return type switch
        {
            TupleTypeSymbol t => t.ElementTypes.Any(predicate: IsEntityKind),
            // A variant is entity-kind iff any member arm (transitively) owns an entity. Checked before the
            // RecordTypeSymbol arm below because VariantTypeSymbol derives from it.
            VariantTypeSymbol v => v.Members.Any(predicate: m =>
                m.Type != null && IsEntityKind(type: m.Type)),
            // A record owns its member variables by value; an @llvm inline-storage record (Array[T,N],
            // Vector[T,N]) owns its type-KIND args inline (a const-generic VALUE arg like N stores nothing).
            RecordTypeSymbol { IsGenericDefinition: false } r => r.MemberVariables is { Count: > 0 }
                ? r.MemberVariables.Any(predicate: m => IsEntityKind(type: m.Type))
                : (r.TypeArguments ?? []).Where(predicate: a =>
                                              a.Category != TypeModel.Enums.TypeCategory.ConstGenericValue)
                                         .Any(predicate: IsEntityKind),
            _ => false
        };
    }

    /// <summary>
    /// The first of the record's type parameters that <paramref name="type"/> holds by value and that is not kept to
    /// values by a kind constraint, or null. A parameter is held by value directly, or through a tuple, a variant or a
    /// carrier (whose kind follows its arguments); behind a handle (<c>Retained[T]</c>, …) or inside a record it is not.
    /// </summary>
    public static string? EntityParameterIn(TypeSymbol type, IReadOnlyList<SyntaxTree.GenericConstraintDeclaration>? constraints)
    {
        switch (type)
        {
            case GenericParameterTypeSymbol parameter:
                // A kind constraint that excludes entities keeps it to values.
                return constraints?.Any(predicate: c => c.ParameterName == parameter.Name && c.ConstraintType is
                    SyntaxTree.ConstraintKind.RecordType or SyntaxTree.ConstraintKind.ChoiceType or SyntaxTree.ConstraintKind.FlagsType or
                    SyntaxTree.ConstraintKind.RoutineType or SyntaxTree.ConstraintKind.ConstGeneric) == true
                    ? null
                    : parameter.Name;
            case TupleTypeSymbol tuple:
                return tuple.ElementTypes.Select(selector: e => EntityParameterIn(type: e, constraints: constraints))
                            .FirstOrDefault(predicate: p => p != null);
            case VariantTypeSymbol variant:
                return variant.Members.Where(predicate: m => m.Type != null)
                              .Select(selector: m => EntityParameterIn(type: m.Type!, constraints: constraints))
                              .FirstOrDefault(predicate: p => p != null);
            case RecordTypeSymbol { CarrierKind: not TypeModel.Enums.CarrierKind.None }:
                return (type.TypeArguments ?? [])
                      .Select(selector: a => EntityParameterIn(type: a, constraints: constraints))
                      .FirstOrDefault(predicate: p => p != null);
            default:
                return null;
        }
    }

    /// <summary>
    /// ④ standard-impl eligibility evaluator (<c>needs P everywhere</c>): the CONCRETE type
    /// <paramref name="type"/> obeys <paramref name="protocol"/> structurally IFF EVERY member
    /// (allmemvarof per kind) obeys it — ∀-only, concrete-only. Per-member verdict uses the declared
    /// conformance query (<see cref="TypeObeysProtocol"/>), matching how <c>needs T obeys P</c> is
    /// checked. Empty member set (field-less record, choice/flags) ⇒ vacuously true.
    /// <para>
    /// WRAPPER types (RC handles, raw-pointer <c>Hijacked</c>/<c>Addr</c>, scope-bound access tokens) are
    /// excluded up front — a raw/shared handle is never structurally copyable (bitwise dup would alias →
    /// double-free), and the Assignable wrappers declare their conformance explicitly (so the gate would skip
    /// them anyway). An <c>@llvm</c> aggregate (Array[T,N], Vector[T,N]) has NO AST member variables — its
    /// elements live in the layout string — so <see cref="MemberProjection"/> cascades to its type-KIND
    /// generic args, making <c>Array[Entity]</c> correctly NON-conforming rather than vacuously true.
    /// </para>
    /// </summary>
    public bool EverywhereObeys(TypeSymbol type, string protocol)
    {
        string? wrapperBase = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } gd } => gd.Name,
            RecordTypeSymbol r => r.Name,
            _ => null
        };
        if (wrapperBase != null && RuntimeContract.WrapperTypes.Contains(item: wrapperBase))
        {
            return false;
        }

        // `==` and the hash ask each member variable the way the conformance the builder gives them does (a
        // Mielia `List` member is held by its handle, and a number hashes without naming `Hashable`).
        return protocol is "Equatable" or "Hashable"
            ? MemberProjection(type: type)
               .All(predicate: m => MemberVariableHasValueRoutine(type: m, protocolName: protocol))
            : MemberProjection(type: type)
               .All(predicate: m => TypeObeysProtocol(type: m, protocolName: protocol));
    }

    /// <summary>
    /// Kind-appropriate member sequence for the <c>everywhere</c> quantifier: record/entity →
    /// member-variable types (allmemvarof), variant → live branch payload types (branchof, skipping the
    /// payload-less None branch), choice/flags → none (scalar discriminant, no member types). A TUPLE is
    /// NOT special-cased: by the time <c>everywhere</c> is evaluated it has been lowered to a
    /// <see cref="RecordTypeSymbol"/> (positional member variables), so it flows through the record arm. An
    /// <c>@llvm</c> type has no member variables, so <c>everywhere</c> does not apply to it — it declares
    /// its conformance explicitly instead.
    /// </summary>
    // Choice/Flags/Variant derive from RecordTypeSymbol, so the more-derived arms MUST precede the record
    // arm (else CS8510 unreachable). Variant → branchof; choice/flags → none; plain record/entity →
    // allmemvarof.
    private static IEnumerable<TypeSymbol> MemberProjection(TypeSymbol type)
    {
        return type switch
        {
            ChoiceTypeSymbol or FlagsTypeSymbol => [],
            VariantTypeSymbol { IsGenericDefinition: false } v => v.Members
               .Where(predicate: m => m.Type != null)
               .Select(selector: m => m.Type!),
            RecordTypeSymbol { IsGenericDefinition: false } r => r.MemberVariables is
                { Count: > 0 } mv
                ? mv.Select(selector: m => m.Type)
                // No AST members: an `@llvm` inline-storage record (Array[T,N], Vector[T,N]) stores its
                // type-KIND generic args INLINE — cascade to them (const-generic N filtered) so Array[Entity]
                // is NOT vacuously conforming. A truly field-less record with no type args ⇒ [] ⇒ vacuous.
                : (r.TypeArguments ?? []).Where(predicate: a =>
                    a.Category != TypeModel.Enums.TypeCategory.ConstGenericValue),
            EntityTypeSymbol { IsGenericDefinition: false } e => e.MemberVariables.Select(
                selector: m => m.Type),
            _ => []
        };
    }


    private static bool LayoutContainsPtr(string layout)
    {
        // "void" (zero-sized) and any layout without "ptr" auto-derives.
        // Substring check is safe: LLVM type syntax uses "ptr" only as a literal type
        // token; no primitive scalar contains the substring (i8, i64, b32, [N x T], etc.).
        return layout.Contains(value: "ptr", comparisonType: StringComparison.Ordinal);
    }

    /// <summary>
    /// Public conformance probe by protocol NAME — backs the buildtime <c>m.obeys(Protocol)</c> expand
    /// projection. Returns true when <paramref name="type"/> either DECLARES the protocol (walks
    /// <c>ImplementedProtocols</c> transitively) OR STRUCTURALLY satisfies it by supplying a concrete
    /// (non-abstract) impl of every memberRoutine the protocol requires. The structural arm matters for
    /// synthesized capabilities that aren't spelled as an explicit <c>obeys</c>: e.g. every
    /// Record/Entity/Variant gets a synthesized <c>serialize()</c>, so a scalar field like <c>S32</c>
    /// satisfies <c>Serializable</c> (it has the memberRoutine) even though it lists only numeric protocols.
    /// A positive result therefore guarantees the protocol's wired memberRoutine resolves to a real body —
    /// safe for a derive template to gate a <c>me.field.serialize()</c> call on (else fall back to
    /// <c>represent</c>), and the buildtime-if prune then drops the untaken branch before codegen.
    /// </summary>
    public bool DoesTypeObeyProtocol(TypeSymbol type, string protocolName)
    {
        if (TypeObeysProtocol(type: type, protocolName: protocolName))
        {
            return true;
        }

        // Structural satisfaction: the type has a concrete impl of every memberRoutine the protocol declares.
        // The required names come from the protocol's OWN declared memberRoutines (plus those it inherits from
        // parent protocols), NOT from GetMemberRoutinesForType(...).Where(OwnerType is ProtocolTypeSymbol) — the
        // latter can be empty for a protocol whose sole memberRoutine was substituted onto a non-protocol owner
        // (e.g. Serializable's `serialize`), which then wrongly reported EVERY structural implementer as
        // NON-conforming. That masked itself for records/entities that obey via a declared conformance
        // (RecordType/EntityType), but broke a type like `List[Text]` that carries a conditionally-
        // available `serialize` without declaring Serializable — its derived `serialize()` field-walk
        // then boxed `represent()` instead of recursing (the json_encode `tags` regression).
        if (LookupType(name: protocolName) is not ProtocolTypeSymbol proto)
        {
            return false;
        }

        HashSet<string> requiredNames = CollectProtocolMemberRoutineNames(proto: proto);
        return requiredNames.Count > 0 && requiredNames.All(predicate: name =>
            LookupMemberRoutine(type: type, memberRoutineName: name) is
                { OwnerType: not ProtocolTypeSymbol });
    }

    /// <summary>
    /// The set of memberRoutine names a protocol requires an implementer to provide — its own declared
    /// <see cref="ProtocolTypeSymbol.MemberRoutines"/> plus every name inherited from its parent protocols
    /// (transitively). Used by the structural-conformance path of <see cref="DoesTypeObeyProtocol"/>.
    /// </summary>
    private static HashSet<string> CollectProtocolMemberRoutineNames(ProtocolTypeSymbol proto)
    {
        var names = new HashSet<string>(comparer: StringComparer.Ordinal);
        var seen = new HashSet<string>(comparer: StringComparer.Ordinal);
        var stack = new Stack<ProtocolTypeSymbol>();
        stack.Push(item: proto);
        while (stack.Count > 0)
        {
            ProtocolTypeSymbol current = stack.Pop();
            if (!seen.Add(item: current.Name))
            {
                continue;
            }

            foreach (ProtocolMemberRoutineInfo m in current.MemberRoutines)
            {
                names.Add(item: m.Name);
            }

            foreach (ProtocolTypeSymbol parent in current.ParentProtocols)
            {
                stack.Push(item: parent);
            }
        }

        return names;
    }

    /// <summary>
    /// The SINGLE authority for "does this concrete <paramref name="type"/> obey the protocol named
    /// <paramref name="protocolName"/>" via its DECLARED conformance: the type's own
    /// <c>ImplementedProtocols</c> (+ their parent chain), gated by any <c>when</c> clause, plus the
    /// reflexive marker-protocol rule. Both the generic-constraint gate (<see cref="ImplementerSatisfiesConstraint"/>)
    /// and the SA-level <c>SemanticVerifier.ImplementsProtocol</c> delegate here for the declared-conformance
    /// check (the latter adds category/generic-param/structural cases around this core). Matches on either the
    /// exact name or the bare (bracket-stripped) name, so a parameterised <c>Controlling[List[S64]]</c> and the
    /// registered generic-def <c>Controlling</c> both resolve.
    /// </summary>
    /// <param name="resolvedProtocol">The protocol <paramref name="protocolName"/> names where the caller looked it up
    /// (a protocol of the caller's own module), when the caller has it: a bare-name lookup misses a protocol a user
    /// module declares, or finds a library protocol of the same name.</param>
    internal bool TypeObeysProtocol(TypeSymbol type, string protocolName, TypeSymbol? resolvedProtocol = null)
    {
        // A link compares and hashes by identity, the entity it names and its slot generation (Link.rvr).
        // A reference to an entity hashes as part of its link (`Optional[T].hash` asks it of its `T`).
        if (protocolName is "Equatable" or "Hashable" && ImplicitToken.IsLink(type: type) ||
            protocolName is "Equatable" or "Hashable" && ImplicitToken.IsLinkToken(type: type))
        {
            return true;
        }

        // Every type obeys `Unknown`.
        if ((resolvedProtocol is ProtocolTypeSymbol ? IsUnknownProtocol(protocol: resolvedProtocol)
                : protocolName == "Unknown" && IsUnknownProtocol(protocol: LookupType(name: RuntimeContract.Dispatch.Unknown))) &&
            KeepsAsUnknown(type: type))
        {
            return true;
        }

        // A value of any type compares and hashes as the value it keeps.
        if (protocolName is "Equatable" or "Hashable" && IsUnknownProtocol(protocol: DispatchedProtocol(type: type)))
        {
            return true;
        }

        // A stored value of a protocol obeys that protocol and each protocol it obeys: a call of one of their routines
        // on it dispatches to the value's own type.
        if (DispatchedProtocol(type: type) is { } dispatched &&
            ProtocolIncludes(protocol: dispatched, target: resolvedProtocol ?? LookupType(name: protocolName)))
        {
            return true;
        }

        // The handle library code holds an entity a program writes as (HandleTakenAsMe) stands for the entity, so it
        // obeys what the entity obeys: an adapter over it (`WhereEmittable[T, Roamed[Steps]]`) needs its source to be
        // emittable, and `==` on two handles compares the entities.
        if (EntityOfHandleTakenAsMe(type: type) is { } handled &&
            TypeObeysOwnProtocol(type: handled, protocolName: protocolName, resolvedProtocol: resolvedProtocol))
        {
            return true;
        }

        return TypeObeysOwnProtocol(type: type, protocolName: protocolName, resolvedProtocol: resolvedProtocol);
    }

    /// <summary>Whether <paramref name="type"/> writes its own <c>eq</c> (for <c>Equatable</c>) or its own keyed
    /// <c>hash(k0: U64, k1: U64)</c> (for <c>Hashable</c>), not one the builder writes or the library's field walk
    /// for every type.</summary>
    internal bool WritesOwnValueRoutine(TypeSymbol type, string protocolName)
    {
        IEnumerable<RoutineInfo> own = GetMemberRoutinesForType(type: type).Where(predicate: r => !r.IsSynthesized);
        return protocolName switch
        {
            "Equatable" => own.Any(predicate: r => r.Name == "eq"),
            "Hashable" => own.Any(predicate: r =>
                r.Name == "hash" && r.Parameters.Count(predicate: p => p.Name != "me") == 2),
            _ => false
        };
    }

    /// <summary>Whether a member variable of type <paramref name="type"/> has what <paramref name="protocolName"/>
    /// asks for, so the record or entity holding it gets the routine walking its member variables: it obeys the
    /// protocol, or, for <c>Hashable</c>, it is a value (no entity, handle or token) whose type writes its keyed
    /// hash (the numbers hash without naming the protocol).</summary>
    internal bool MemberVariableHasValueRoutine(TypeSymbol type, string protocolName)
    {
        // A member variable holding a library entity through its `Roamed` handle (a Mielia `List` field) compares and
        // hashes the entity: `==` on the handle goes to the entity's own.
        if (type is RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed, TypeArguments: [EntityTypeSymbol held] })
        {
            return TypeObeysProtocol(type: held, protocolName: protocolName);
        }

        if (TypeObeysProtocol(type: type, protocolName: protocolName))
        {
            return true;
        }

        // A tuple compares and hashes its parts one by one, so it has what each part has.
        if (type is TupleTypeSymbol tuple)
        {
            return tuple.ElementTypes.All(predicate: part => MemberVariableHasValueRoutine(type: part,
                protocolName: protocolName));
        }

        return protocolName == "Hashable" && type is RecordTypeSymbol record &&
               !RuntimeContract.WrapperTypes.Contains(item: record.GenericDefinition?.Name ?? record.Name) &&
               !IsEntityKind(type: record) && WritesOwnValueRoutine(type: record, protocolName: protocolName);
    }

    /// <summary>The (type, protocol) pairs the builder conferred on a type from its kind (the marker protocol
    /// <c>RecordType</c>/<c>EntityType</c>/... and what the marker obeys) or from its structure (<c>Copyable</c>,
    /// <c>Equatable</c>), not from the declaration's <c>obeys</c> line.</summary>
    internal HashSet<(string TypeName, string ProtocolName)> ImplicitProtocolConformances { get; } = [];

    /// <summary>The marker protocol every type of <paramref name="type"/>'s kind obeys (<c>RecordType</c>,
    /// <c>EntityType</c>, <c>ChoiceType</c>, <c>FlagsType</c>), else null.</summary>
    /// <summary>
    /// Whether <paramref name="type"/> is a record or an entity whose <c>represent</c> is the one the builder derives
    /// (it writes none of its own, and neither does its generic definition): its text is its type name and its member
    /// variables, so a derived <c>diagnose</c> can write it the same way with each member in its diagnose form. A
    /// tuple, a crashable and a type that writes its own <c>represent</c> (a number, <c>Text</c>, a collection) are not.
    /// </summary>
    public bool DisplaysByDerive(TypeSymbol type)
    {
        if (type is not (RecordTypeSymbol or EntityTypeSymbol) || type is TupleTypeSymbol or CrashableTypeSymbol ||
            GetRcWrapperBaseName(type: type) is not null || WrapperShape.TryGet(type: type, name: out _, inner: out _))
        {
            return false;
        }

        RoutineInfo? represent = LookupMemberRoutine(type: type, memberRoutineName: RuntimeContract.Display.Represent);
        return represent == null || represent.IsSynthesized || represent.OwnerType is GenericParameterTypeSymbol;
    }

    internal static string? KindMarkerProtocolName(TypeSymbol type)
    {
        return type.Category switch
        {
            TypeModel.Enums.TypeCategory.Record => "RecordType",
            TypeModel.Enums.TypeCategory.Entity => "EntityType",
            TypeModel.Enums.TypeCategory.Choice => "ChoiceType",
            TypeModel.Enums.TypeCategory.Flags => "FlagsType",
            _ => null
        };
    }

    /// <summary><see cref="TypeObeysProtocol(TypeSymbol, string)"/> for one type, a handle not looked through.</summary>
    private bool TypeObeysOwnProtocol(TypeSymbol type, string protocolName, TypeSymbol? resolvedProtocol = null)
    {
        List<TypeSymbol>? implemented = ImplementedProtocolsWithAmbientFold(type: type);
        if (implemented == null)
        {
            return false;
        }

        // Reduce the target to the registry's ONE canonical protocol object, then match every implemented
        // protocol (+ its parent chain) by reference IDENTITY against it — no name-string equality anywhere.
        // Canonicalizing both sides through the registry (rather than trusting the object a type happened to
        // store at declaration time) is what makes identity reliable despite realm/registration duplication.
        TypeSymbol? targetDef = CanonicalProtocolDef(t: resolvedProtocol ?? LookupType(name: protocolName));
        if (targetDef == null)
        {
            return false;
        }

        // A conditional conformance (`obeys P when T obeys Q`) that does not hold for this instance confers
        // neither P nor P's parents, so it is left out before the walk.
        implemented = implemented.Where(predicate: p => ConditionalConformanceHolds(type: type, protocolName: p.Name))
                                 .ToList();

        var seen = new HashSet<string>(comparer: StringComparer.Ordinal);
        if (!implemented.Any(predicate: p => Walk(candidate: p, tgtDef: targetDef, seenSet: seen)))
        {
            return false;
        }

        // Conditional-conformance gate: an `obeys P when …` protocol is obeyed by a concrete
        // generic INSTANCE only when the clause's conditions hold for its bound type args.
        return ConditionalConformanceHolds(type: type, protocolName: protocolName);

        bool Walk(TypeSymbol candidate, TypeSymbol tgtDef, HashSet<string> seenSet)
        {
            if (!seenSet.Add(item: candidate.Name))
            {
                return false;
            }

            if (ReferenceEquals(objA: CanonicalProtocolDef(t: candidate), objB: tgtDef))
            {
                return true;
            }

            TypeSymbol latest = LookupType(name: candidate.Name) ?? candidate;
            if (latest is ProtocolTypeSymbol proto)
            {
                return proto.ParentProtocols.Any(predicate: parent =>
                    Walk(candidate: parent, tgtDef: tgtDef, seenSet: seenSet));
            }

            return false;
        }
    }

    /// <summary>Returns <paramref name="type"/>'s own declared <c>ImplementedProtocols</c>, or null when the
    /// type is not a conformance-bearing kind (choice/flags/record/entity).</summary>
    private static List<TypeSymbol>? OwnImplementedProtocols(TypeSymbol? type)
    {
        return type switch
        {
            ChoiceTypeSymbol c => c.ImplementedProtocols,
            FlagsTypeSymbol f => f.ImplementedProtocols,
            RecordTypeSymbol r => r.ImplementedProtocols,
            EntityTypeSymbol e => e.ImplementedProtocols,
            _ => null
        };
    }

    /// <summary>
    /// The type's declared conformances, folding in the ambient generic-DEFINITION's protocols when needed.
    /// Returns null when the type is not a conformance-bearing kind.
    /// </summary>
    private List<TypeSymbol>? ImplementedProtocolsWithAmbientFold(TypeSymbol type)
    {
        List<TypeSymbol>? implemented = OwnImplementedProtocols(type: type);
        if (implemented == null)
        {
            return null;
        }

        // A generic INSTANCE (e.g. `Dict[S64, S64]`) — or a REALM-BRIDGED copy of a type (the MI-realm `System.Dict`
        // an `.mie` file resolves to) — can carry an EMPTY own ImplementedProtocols: the declared conformances
        // (`obeys Container, Iterable, …`) are populated by the eager Phase-3 conformance pass onto the AMBIENT
        // (RV-realm) generic DEFINITION only. Without inheriting them, `x in dict` in an MI file false-fires
        // RV-S065. Fold in the ambient definition's protocols (realm-blind lookup by bare name reaches the
        // populated RV-realm def even under an MI ResolutionRealm); conditional (`when`) conformances stay
        // gated per-instance by ConditionalConformanceHolds (checked against THIS instance's type args).
        if (implemented.Count == 0 || type.IsGenericResolution)
        {
            List<TypeSymbol>? defImplemented = OwnImplementedProtocols(
                type: LookupTypeInAmbient(name: type.BareName));
            if (defImplemented is { Count: > 0 })
            {
                implemented = implemented.Concat(second: defImplemented).ToList();
            }
        }

        return implemented;
    }

    /// <summary>The registry's single CANONICAL object for the protocol <paramref name="t"/> names — its
    /// generic definition, re-fetched through <see cref="LookupType(string)"/> so two references to the "same"
    /// protocol (one stored on a type's <c>ImplementedProtocols</c>, one freshly resolved) collapse to ONE
    /// object that reference-identity can compare. Returns the type unchanged when it is not a protocol.</summary>
    private TypeSymbol? CanonicalProtocolDef(TypeSymbol? t)
    {
        if (t is not ProtocolTypeSymbol p)
        {
            return t;
        }

        // The full name first: a protocol a user module declares may share its bare name with a library one.
        TypeSymbol def = p.GenericDefinition ?? p;
        return LookupType(name: def.FullName) ?? LookupType(name: def.Name) ?? def;
    }

    /// <summary>
    /// Evaluates an <c>obeys P when param obeys proto and …</c> clause for a concrete generic instance:
    /// true unless <paramref name="type"/> is an instance whose definition declared conditions for
    /// <paramref name="protocolName"/> and some condition fails for the bound type argument. Permissive on
    /// anything it cannot evaluate (a bare def with no args, an unknown param) — the clause only ever
    /// TIGHTENS an already-positive conformance, never widens it.
    /// </summary>
    internal bool ConditionalConformanceHolds(TypeSymbol type, string protocolName)
    {
        if (type.TypeArguments is not { Count: > 0 } args)
        {
            return true;
        }

        // The instance's own generic definition: a bare-name lookup misses a definition in a user module.
        TypeSymbol? def = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } recordDef } => (TypeSymbol)recordDef,
            EntityTypeSymbol { GenericDefinition: { } entityDef } => entityDef,
            _ => null
        } ?? LookupType(name: type.BareName);
        Dictionary<string, List<(string ParamName, string ProtocolName)>>? map = def switch
        {
            EntityTypeSymbol e => e.ConditionalObeys,
            RecordTypeSymbol r => r.ConditionalObeys,
            _ => null
        };
        if (map == null ||
            !map.TryGetValue(key: protocolName, value: out List<(string, string)>? conds))
        {
            return true;
        }

        List<string>? defParams = def!.GenericParameters;
        if (defParams == null)
        {
            return true;
        }

        foreach ((string param, string proto) in conds)
        {
            int idx = defParams.IndexOf(item: param);
            if (idx < 0 || idx >= args.Count)
            {
                continue;
            }

            if (!TypeObeysProtocol(type: args[index: idx], protocolName: proto))
            {
                return false;
            }
        }

        return true;
    }
}
