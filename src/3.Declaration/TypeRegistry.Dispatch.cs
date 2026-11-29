using Builder.Verification.Enums;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Declaration;

/// <summary>
/// Stored values of a protocol: a place a program declares with a protocol type (<c>var x: Enemy</c>,
/// <c>List[Enemy]</c>, a member variable, <c>Enemy?</c>) holds <c>Dispatched[P]</c>, a type hash and an address
/// (<see cref="RuntimeContract.Dispatch"/>). The registry knows which protocol each such type stands for, gives it the
/// protocol's routines (their bodies are written once the program's stored types are known), keeps those types per
/// protocol, and computes the type hashes.
/// </summary>
public sealed partial class TypeRegistry
{
    /// <summary>The <c>Dispatched[P]</c> types made so far, in the order they were made.</summary>
    private readonly List<RecordTypeSymbol> _dispatchedTypes = [];

    /// <summary>The <c>Dispatched[P]</c> types whose routines are registered.</summary>
    private readonly HashSet<RecordTypeSymbol> _dispatchMembersRegistered =
        new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>Set once every protocol's routines are resolved (body analysis starts): from then on a new
    /// <c>Dispatched[P]</c> gets its routines when it is made.</summary>
    private bool _dispatchMembersReady;

    /// <summary>Per <c>Dispatched[P]</c> (by its full name), the concrete types the program puts into such a place,
    /// in the order the lowering met them.</summary>
    private readonly Dictionary<string, List<TypeSymbol>> _dispatchArms = new(comparer: StringComparer.Ordinal);

    /// <summary>Per protocol, whether a type that obeys it is a Revare entity (see <see cref="ProtocolHoldsEntities"/>).</summary>
    private readonly Dictionary<ProtocolTypeSymbol, bool> _protocolHoldsEntities =
        new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>The routines registered on each <c>Dispatched[P]</c> whose bodies the builder writes, by its full
    /// name.</summary>
    private readonly Dictionary<string, List<RoutineInfo>> _dispatchRoutines = new(comparer: StringComparer.Ordinal);

    /// <summary>The protocol <paramref name="type"/> is the stored value of, when it is a <c>Dispatched[P]</c>.</summary>
    public static ProtocolTypeSymbol? DispatchedProtocol(TypeSymbol? type)
    {
        return type is RecordTypeSymbol
        {
            GenericDefinition.Name: RuntimeContract.Dispatch.Dispatched, TypeArguments: [ProtocolTypeSymbol protocol]
        }
            ? protocol
            : null;
    }

    /// <summary>Whether <paramref name="protocol"/> is <c>Unknown</c>, which every type obeys: a place of it keeps a
    /// value of any type.</summary>
    public static bool IsUnknownProtocol(TypeSymbol? protocol)
    {
        return protocol is ProtocolTypeSymbol { FullName: RuntimeContract.Dispatch.Unknown };
    }

    /// <summary>
    /// <paramref name="type"/> with every <c>Unknown</c> in it a stored value, <c>Dispatched[Unknown]</c>: the place
    /// itself, a container's element, a routine value's parameter or result, a tuple's item. A protocol's or token's
    /// type arguments are left as they are. The library's member variables are resolved this way, since the library
    /// keeps a value of a protocol only as an <c>Unknown</c>.
    /// </summary>
    public TypeSymbol StoredUnknownIn(TypeSymbol type)
    {
        if (IsUnknownProtocol(protocol: type))
        {
            return LookupType(name: RuntimeContract.Dispatch.Dispatched) is { } dispatchedDef
                ? GetOrCreateResolution(genericDef: dispatchedDef, typeArguments: [type])
                : type;
        }

        switch (type)
        {
            case RoutineTypeSymbol routine:
            {
                List<TypeSymbol> parameters = routine.ParameterTypes.Select(selector: StoredUnknownIn).ToList();
                TypeSymbol? returns = routine.ReturnType is { } r ? StoredUnknownIn(type: r) : null;
                return parameters.Zip(second: routine.ParameterTypes).All(predicate: p => ReferenceEquals(objA: p.First, objB: p.Second)) &&
                       ReferenceEquals(objA: returns, objB: routine.ReturnType)
                    ? routine
                    : GetOrCreateRoutineType(parameterTypes: parameters, returnType: returns,
                        isFailable: routine.IsFailable);
            }
            case TupleTypeSymbol tuple:
            {
                List<TypeSymbol> items = tuple.ElementTypes.Select(selector: StoredUnknownIn).ToList();
                return items.Zip(second: tuple.ElementTypes).All(predicate: p => ReferenceEquals(objA: p.First, objB: p.Second))
                    ? tuple
                    : GetOrCreateTupleType(elementTypes: items);
            }
        }

        TypeSymbol? definition = type switch
        {
            RecordTypeSymbol { GenericDefinition: { } record } => record,
            EntityTypeSymbol { GenericDefinition: { } entity } => entity,
            _ => null
        };
        if (definition == null || type.TypeArguments is not { Count: > 0 } arguments ||
            RuntimeContract.AccessTokenTypes.Contains(item: definition.Name) ||
            definition.Name == RuntimeContract.Dispatch.Dispatched)
        {
            return type;
        }

        List<TypeSymbol> stored = arguments.Select(selector: StoredUnknownIn).ToList();
        return stored.Zip(second: arguments).All(predicate: p => ReferenceEquals(objA: p.First, objB: p.Second))
            ? type
            : GetOrCreateResolution(genericDef: definition, typeArguments: stored);
    }

    /// <summary>
    /// <see cref="StoredUnknownIn"/> for a routine's parameter or result: an <c>Unknown</c> written as the whole of a
    /// parameter stays the protocol (the routine is written for any type there), and a result keeps one when
    /// <paramref name="keepsWhole"/>.
    /// </summary>
    public TypeSymbol? StoredUnknownInParameter(TypeSymbol? type, bool keepsWhole = false)
    {
        return type == null || !keepsWhole && IsUnknownProtocol(protocol: type)
            ? type
            : StoredUnknownIn(type: type);
    }

    /// <summary>Whether a value of <paramref name="type"/> can be kept in a place of <c>Unknown</c>: a record, an
    /// entity, a choice, a flags type, a variant, a crashable or a routine value. A token or a link to a value is not kept: it reads a
    /// value held somewhere else.</summary>
    public static bool KeepsAsUnknown(TypeSymbol type)
    {
        return type.Category is TypeCategory.Record or TypeCategory.Entity or TypeCategory.Choice or TypeCategory.Flags
                   or TypeCategory.Variant or TypeCategory.Crashable or TypeCategory.Routine &&
               DispatchedProtocol(type: type) == null &&
               !ImplicitToken.IsTokenParameter(parameter: type, tokenKind: out _, target: out _) &&
               !ImplicitToken.IsLink(type: type) && !ImplicitToken.IsLinkToken(type: type);
    }

    /// <summary>The protocol as the registry holds it now: resolving a protocol's body puts a new symbol with its
    /// routines in place of the one declared first, which a type made before may still name.</summary>
    public ProtocolTypeSymbol CanonicalProtocol(ProtocolTypeSymbol protocol)
    {
        return LookupType(name: protocol.FullName) as ProtocolTypeSymbol ?? protocol;
    }

    /// <summary>A library routine of <see cref="RuntimeContract.Dispatch"/> by its name.</summary>
    public RoutineInfo? LookupDispatchHelper(string name)
    {
        return LookupRoutine(fullName: $"System.{name}") ?? LookupRoutine(fullName: $"System.Memory.{name}") ??
               LookupRoutine(fullName: name);
    }

    /// <summary>The <c>Dispatched[P]</c> types made so far.</summary>
    public IReadOnlyList<RecordTypeSymbol> DispatchedTypes => _dispatchedTypes;

    /// <summary>Notes a <c>Dispatched[P]</c> just made and, once routines are being resolved, registers its
    /// routines.</summary>
    private void NoteDispatchedType(TypeSymbol resolved)
    {
        if (resolved is not RecordTypeSymbol record || DispatchedProtocol(type: record) == null)
        {
            return;
        }

        _dispatchedTypes.Add(item: record);
        if (_dispatchMembersReady)
        {
            RegisterDispatchMembers(dispatched: record);
        }
    }

    /// <summary>Registers the routines of every <c>Dispatched[P]</c> made so far, and of each one made from now on:
    /// called when the program's routine bodies are about to be analyzed, so every protocol's routines are known.</summary>
    public void PrepareDispatchMembers()
    {
        _dispatchMembersReady = true;
        foreach (RecordTypeSymbol dispatched in _dispatchedTypes.ToList())
        {
            RegisterDispatchMembers(dispatched: dispatched);
        }
    }

    /// <summary>
    /// Whether a value of protocol <paramref name="protocol"/> or of one of its parents (at any depth) is a value of
    /// <paramref name="target"/>: the protocol itself or one it obeys.
    /// </summary>
    public bool ProtocolIncludes(ProtocolTypeSymbol protocol, TypeSymbol? target)
    {
        if (target is not ProtocolTypeSymbol wanted)
        {
            return false;
        }

        var seen = new HashSet<ProtocolTypeSymbol>(comparer: ReferenceEqualityComparer.Instance);
        var stack = new Stack<ProtocolTypeSymbol>();
        stack.Push(item: protocol);
        while (stack.Count > 0)
        {
            ProtocolTypeSymbol current = stack.Pop();
            if (!seen.Add(item: current))
            {
                continue;
            }

            if (ReferenceEquals(objA: current, objB: wanted) || current.FullName == wanted.FullName)
            {
                return true;
            }

            foreach (ProtocolTypeSymbol parent in CanonicalProtocol(protocol: current).ParentProtocols)
            {
                stack.Push(item: parent);
            }
        }

        return false;
    }

    /// <summary>The protocol and each protocol it obeys (at any depth), the protocol first.</summary>
    public List<ProtocolTypeSymbol> ProtocolAndParents(ProtocolTypeSymbol protocol)
    {
        var result = new List<ProtocolTypeSymbol>();
        var seen = new HashSet<string>(comparer: StringComparer.Ordinal);
        var queue = new Queue<ProtocolTypeSymbol>();
        queue.Enqueue(item: protocol);
        while (queue.Count > 0)
        {
            ProtocolTypeSymbol current = queue.Dequeue();
            if (!seen.Add(item: current.FullName))
            {
                continue;
            }

            result.Add(item: current);
            foreach (ProtocolTypeSymbol parent in CanonicalProtocol(protocol: current).ParentProtocols)
            {
                queue.Enqueue(item: parent);
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a Revare place of <paramref name="protocol"/> keeps entities: some entity type of the program obeys
    /// it. Such a place has one original, as an entity has: it moves with <c>steal</c>, is never copied by <c>=</c>,
    /// and a read of it gives a token. A record kept there is kept the same way. In a build whose entities are shared
    /// (Mielia) every place is a value: an entity there is its handle.
    /// </summary>
    public bool ProtocolHoldsEntities(ProtocolTypeSymbol protocol)
    {
        if (CompilationRules.EntitiesAreShared)
        {
            return false;
        }

        if (_protocolHoldsEntities.TryGetValue(key: protocol, value: out bool known))
        {
            return known;
        }

        bool holds = false;
        foreach (TypeSymbol type in GetTypesByCategory(category: TypeCategory.Entity).ToList())
        {
            if (type is EntityTypeSymbol { IsGenericDefinition: false } entity &&
                !IsStdlibSourcePath(path: entity.Location?.FileName) &&
                (IsUnknownProtocol(protocol: protocol)
                    ? entity.Location?.FileName is { Length: > 0 }
                    : TypeObeysProtocol(type: entity, protocolName: protocol.Name, resolvedProtocol: protocol) ||
                      HasProtocolRoutines(type: entity, protocol: protocol)))
            {
                holds = true;
                break;
            }
        }

        _protocolHoldsEntities[key: protocol] = holds;
        return holds;
    }

    /// <summary>
    /// The types a place of <paramref name="protocol"/> may hold in this build, for the reader: the ones the program
    /// puts into such a place when the lowering has run, else every concrete type of the program that obeys the
    /// protocol (by <c>obeys</c> or by having its routines). Sorted by name.
    /// </summary>
    public List<TypeSymbol> StorableTypes(ProtocolTypeSymbol protocol)
    {
        var result = new List<TypeSymbol>();
        foreach (RecordTypeSymbol dispatched in _dispatchedTypes)
        {
            if (DispatchedProtocol(type: dispatched) is { } held && held.FullName == protocol.FullName)
            {
                result.AddRange(collection: DispatchArms(dispatched: dispatched)
                   .Select(selector: arm => (TypeSymbol?)DispatchArmEntity(type: arm) ?? arm));
            }
        }

        if (result.Count == 0)
        {
            ProtocolTypeSymbol canonical = CanonicalProtocol(protocol: protocol);
            foreach (TypeCategory category in new[] { TypeCategory.Record, TypeCategory.Entity })
            {
                foreach (TypeSymbol type in GetTypesByCategory(category: category).ToList())
                {
                    if (!type.IsGenericDefinition && DispatchedProtocol(type: type) == null &&
                        !IsStdlibSourcePath(path: type.Location?.FileName) &&
                        (IsUnknownProtocol(protocol: canonical) && KeepsAsUnknown(type: type) ||
                         TypeObeysProtocol(type: type, protocolName: canonical.Name, resolvedProtocol: canonical) ||
                         HasProtocolRoutines(type: type, protocol: canonical)))
                    {
                        result.Add(item: type);
                    }
                }
            }
        }

        return result.DistinctBy(keySelector: t => t.FullName)
                     .OrderBy(keySelector: t => t.Name, comparer: StringComparer.Ordinal)
                     .ToList();
    }

    /// <summary>Whether <paramref name="type"/> has a routine of every name <paramref name="protocol"/> and its
    /// parents ask for (a type obeys a protocol by having its routines).</summary>
    private bool HasProtocolRoutines(TypeSymbol type, ProtocolTypeSymbol protocol)
    {
        HashSet<string> names = CollectProtocolMemberRoutineNames(proto: CanonicalProtocol(protocol: protocol));
        return names.Count > 0 && names.All(predicate: name =>
            GetMemberRoutinesForType(type: type).Any(predicate: r => r.Name == name));
    }

    /// <summary>Whether <paramref name="path"/> is a standard library source file.</summary>
    private static bool IsStdlibSourcePath(string? path)
    {
        return path != null && path.Replace(oldChar: '\\', newChar: '/').Contains(value: "/Standard/");
    }

    /// <summary>
    /// The type hash of <paramref name="type"/> as a stored protocol value: the type id
    /// (<see cref="TypeIdHelper.ComputeTypeId"/>, FNV-1a in 64 bits) of its name with its module and its type arguments
    /// (<see cref="TypeSymbol.FullName"/>). A Mielia entity's handle (<c>Roamed[E]</c>) has the hash of the entity.
    /// </summary>
    public static ulong DispatchTypeHash(TypeSymbol type)
    {
        return TypeIdHelper.ComputeTypeId(type: DispatchArmEntity(type: type) ?? type);
    }

    /// <summary>The entity a Mielia handle <c>Roamed[E]</c> stands for, or null.</summary>
    public static EntityTypeSymbol? DispatchArmEntity(TypeSymbol type)
    {
        return type is RecordTypeSymbol
        {
            GenericDefinition.Name: RuntimeContract.Roamed, TypeArguments: [EntityTypeSymbol entity]
        }
            ? entity
            : null;
    }

    /// <summary>Notes that the program puts a value of <paramref name="concrete"/> into a place of
    /// <paramref name="dispatched"/>.</summary>
    public void NoteDispatchArm(TypeSymbol dispatched, TypeSymbol concrete)
    {
        if (!_dispatchArms.TryGetValue(key: dispatched.FullName, value: out List<TypeSymbol>? arms))
        {
            arms = [];
            _dispatchArms[key: dispatched.FullName] = arms;
        }

        if (arms.All(predicate: a => a.FullName != concrete.FullName))
        {
            arms.Add(item: concrete);
        }
    }

    /// <summary>Per <c>Dispatched[P]</c> (by its full name), the stored values of other protocols the program keeps as a
    /// value of <c>P</c> (a stored <c>Enemy</c> kept as an <c>Unknown</c>): every type they hold can be there too.</summary>
    private readonly Dictionary<string, List<TypeSymbol>> _dispatchArmSources = new(comparer: StringComparer.Ordinal);

    /// <summary>Notes that the program keeps a stored value of <paramref name="source"/> as a value of
    /// <paramref name="dispatched"/>.</summary>
    public void NoteDispatchArmSource(TypeSymbol dispatched, TypeSymbol source)
    {
        if (!_dispatchArmSources.TryGetValue(key: dispatched.FullName, value: out List<TypeSymbol>? sources))
        {
            sources = [];
            _dispatchArmSources[key: dispatched.FullName] = sources;
        }

        if (sources.All(predicate: s => s.FullName != source.FullName))
        {
            sources.Add(item: source);
        }
    }

    /// <summary>The concrete types the program puts into places of <paramref name="dispatched"/>, with those of the
    /// stored values of other protocols kept there.</summary>
    public IReadOnlyList<TypeSymbol> DispatchArms(TypeSymbol dispatched)
    {
        var result = new List<TypeSymbol>();
        var seen = new HashSet<string>(comparer: StringComparer.Ordinal);
        var visited = new HashSet<string>(comparer: StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(item: dispatched.FullName);
        while (pending.TryPop(result: out string? name))
        {
            if (!visited.Add(item: name))
            {
                continue;
            }

            if (_dispatchArms.TryGetValue(key: name, value: out List<TypeSymbol>? arms))
            {
                result.AddRange(collection: arms.Where(predicate: a => seen.Add(item: a.FullName)));
            }

            if (_dispatchArmSources.TryGetValue(key: name, value: out List<TypeSymbol>? sources))
            {
                foreach (TypeSymbol source in sources)
                {
                    pending.Push(item: source.FullName);
                }
            }
        }

        return result;
    }

    /// <summary>The routines registered on <paramref name="dispatched"/> whose bodies the builder writes.</summary>
    public IReadOnlyList<RoutineInfo> DispatchRoutines(TypeSymbol dispatched)
    {
        return _dispatchRoutines.TryGetValue(key: dispatched.FullName, value: out List<RoutineInfo>? routines)
            ? routines
            : [];
    }

    /// <summary>
    /// Registers on <paramref name="dispatched"/> a routine for each routine of its protocol and the protocols the
    /// protocol obeys that a value of unknown type can take (no parameter or result of the protocol's own type
    /// <c>Me</c>), its <c>destruct</c>, and, when the place is a value (<see cref="ProtocolHoldsEntities"/> false),
    /// its <c>share</c>. Their bodies switch on the type hash and are written once the stored types are known.
    /// </summary>
    private void RegisterDispatchMembers(RecordTypeSymbol dispatched)
    {
        if (!_dispatchMembersRegistered.Add(item: dispatched) ||
            DispatchedProtocol(type: dispatched) is not { } protocol)
        {
            return;
        }

        var registered = new List<RoutineInfo>();
        var names = new HashSet<string>(comparer: StringComparer.Ordinal);
        foreach (ProtocolTypeSymbol owner in ProtocolAndParents(protocol: CanonicalProtocol(protocol: protocol)))
        {
            foreach (ProtocolMemberRoutineInfo member in owner.MemberRoutines)
            {
                if (!member.IsInstanceMemberRoutine || !names.Add(item: member.Name) ||
                    member.ParameterTypes.Any(predicate: HoldsProtocolSelf) ||
                    member.ReturnType is { } selfReturn && HoldsProtocolSelf(type: selfReturn))
                {
                    continue;
                }

                bool readOnly = member.Mutation == MutationCategory.Readonly;
                var parameters = new List<ParamInfo>();
                for (int i = 0; i < member.ParameterTypes.Count; i++)
                {
                    string name = i < member.ParameterNames.Count
                        ? member.ParameterNames[index: i]
                        : $"arg{i}";
                    parameters.Add(item: new ParamInfo(name: name, type: member.ParameterTypes[index: i]) { Index = i });
                }

                var routine = new RoutineInfo(name: member.Name)
                {
                    Kind = RoutineKind.MemberRoutine,
                    OwnerType = dispatched,
                    Parameters = parameters,
                    ReturnType = member.ReturnType ?? LookupType(name: "None"),
                    IsFailable = member.IsFailable,
                    DeclaredMutation = member.Mutation,
                    MutationCategory = member.Mutation,
                    Location = dispatched.GenericDefinition?.Location ?? dispatched.Location,
                    Module = dispatched.Module,
                    Annotations = [.. readOnly ? ["readonly"] : Array.Empty<string>(),
                        .. member.IsProperty ? [RoutineInfo.PropertyAnnotation] : Array.Empty<string>()],
                    IsSynthesized = true
                };
                RegisterRoutine(routine: routine);
                registered.Add(item: routine);
            }
        }

        // The value shows itself as what it is: its own type's `represent`.
        if (names.Add(item: RuntimeContract.Display.Represent) && LookupType(name: "Text") is { } text)
        {
            registered.Add(item: DispatchMember(dispatched: dispatched, name: RuntimeContract.Display.Represent, returns: text,
                parameters: []));
        }

        // ... and serializes as itself.
        if (names.Add(item: "serialize") && LookupType(name: "SerialValue") is { } serialValue)
        {
            registered.Add(item: DispatchMember(dispatched: dispatched, name: "serialize", returns: serialValue,
                parameters: []));
        }

        // A value of any type compares and hashes as that value, when its type does.
        if (IsUnknownProtocol(protocol: protocol) && LookupType(name: "Bool") is { } boolType &&
            LookupType(name: "U64") is { } u64 && LookupType(name: RuntimeContract.Viewing) is { } viewingDef)
        {
            TypeSymbol viewed = GetOrCreateResolution(genericDef: viewingDef, typeArguments: [dispatched]);
            registered.Add(item: DispatchMember(dispatched: dispatched, name: "eq", returns: boolType,
                parameters: [new ParamInfo(name: "you", type: viewed) { Index = 0 }]));
            registered.Add(item: DispatchMember(dispatched: dispatched, name: "ne", returns: boolType,
                parameters: [new ParamInfo(name: "you", type: viewed) { Index = 0 }]));
            registered.Add(item: DispatchMember(dispatched: dispatched, name: "hash", returns: u64,
                parameters:
                [
                    new ParamInfo(name: "k0", type: u64) { Index = 0 },
                    new ParamInfo(name: "k1", type: u64) { Index = 1 }
                ]));
        }

        // ObjectHacker reaches the kept value through its table of routines for the value's type and its address.
        if (IsUnknownProtocol(protocol: protocol) &&
            LookupRoutine(fullName: RuntimeContract.Dispatch.KindOfRecord) is { ReturnType: { } kindTable } &&
            LookupType(name: "Addr") is { } addrType)
        {
            registered.Add(item: DispatchMember(dispatched: dispatched, name: RuntimeContract.Dispatch.KeptKind,
                returns: kindTable, parameters: []));
            registered.Add(item: DispatchMember(dispatched: dispatched, name: RuntimeContract.Dispatch.KeptAt,
                returns: addrType, parameters: []));
        }

        TypeSymbol? none = LookupType(name: "None");
        var destruct = new RoutineInfo(name: RuntimeContract.Destroy)
        {
            Kind = RoutineKind.MemberRoutine,
            OwnerType = dispatched,
            ReturnType = none,
            Location = dispatched.GenericDefinition?.Location ?? dispatched.Location,
            Module = dispatched.Module,
            Visibility = SyntaxTree.VisibilityModifier.Secret,
            Annotations = ["override"],
            IsSynthesized = true
        };
        RegisterRoutine(routine: destruct);
        registered.Add(item: destruct);

        if (!ProtocolHoldsEntities(protocol: protocol))
        {
            var share = new RoutineInfo(name: RuntimeContract.Duplication.Share)
            {
                Kind = RoutineKind.MemberRoutine,
                OwnerType = dispatched,
                ReturnType = dispatched,
                Location = dispatched.GenericDefinition?.Location ?? dispatched.Location,
                Module = dispatched.Module,
                Visibility = SyntaxTree.VisibilityModifier.Secret,
                DeclaredMutation = MutationCategory.Readonly,
                MutationCategory = MutationCategory.Readonly,
                Annotations = ["readonly", "override"],
                IsSynthesized = true
            };
            RegisterRoutine(routine: share);
            registered.Add(item: share);
        }

        _dispatchRoutines[key: dispatched.FullName] = registered;
    }

    /// <summary>Registers a read-only routine of <paramref name="dispatched"/> whose body the builder writes.</summary>
    private RoutineInfo DispatchMember(RecordTypeSymbol dispatched, string name, TypeSymbol returns,
        List<ParamInfo> parameters)
    {
        var routine = new RoutineInfo(name: name)
        {
            Kind = RoutineKind.MemberRoutine,
            OwnerType = dispatched,
            Parameters = parameters,
            ReturnType = returns,
            DeclaredMutation = MutationCategory.Readonly,
            MutationCategory = MutationCategory.Readonly,
            Location = dispatched.GenericDefinition?.Location ?? dispatched.Location,
            Module = dispatched.Module,
            Annotations = ["readonly"],
            IsSynthesized = true
        };
        RegisterRoutine(routine: routine);
        return routine;
    }

    private static bool HoldsProtocolSelf(TypeSymbol type)
    {
        return type is ProtocolSelfTypeSymbol ||
               (type.TypeArguments ?? []).Any(predicate: HoldsProtocolSelf);
    }
}
