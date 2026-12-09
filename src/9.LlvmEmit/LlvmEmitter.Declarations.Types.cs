using System.Text;
using TypeModel.Symbols;
using TypeModel.Types;
using TypeModel.Enums;
using Builder.Declaration;

namespace Builder.LlvmEmit;

/// <summary>
/// Declaration code generation for LLVM types and routine signatures.
/// </summary>
public partial class LlvmEmitter
{
    private void GenerateEntityType(EntityTypeSymbol entity)
    {
        string typeName = RawEntityTypeName(entity: entity);
        entity = RefreshEntityMembers(entity: entity);

        // Skip if already generated
        if (!_generatedTypes.Add(item: typeName))
        {
            return;
        }

        // Recursively ensure struct types for member variable types are defined
        EnsureMemberVariableTypesGenerated(memberVariables: entity.MemberVariables);

        // Empty struct needs at least a dummy byte for addressability.
        string decl = BuildStructTypeDeclaration(typeName: typeName,
            memberVariables: entity.MemberVariables,
            fieldTypeSelector: mv => GetLlvmType(type: mv.Type),
            emptyBody: "{ i8 }");
        _typeDeclarationsEntity[key: typeName] = decl + HotReloadMembersLine(typeName: typeName, entity: entity);
    }

    /// <summary>
    /// The comment line hot reload reads to carry live entities over a change of their member variables
    /// (<c>OrcJitExecutor.Morph</c>): the file the entity is declared in, the bytes its creator takes from the type's
    /// slot store, then for each member variable its name, its type, whether all zero bytes are a value of that type
    /// (<c>z</c>) or not (<c>-</c>) and the type as the program writes it, separated by tabs.
    /// </summary>
    private static string HotReloadMembersLine(string typeName, EntityTypeSymbol entity)
    {
        var line = new StringBuilder();
        int size = entity.HeapBlockSize(pointerSize: Builder.Targeting.TargetConfig.Build.PointerBytes);
        line.Append(handler: $"; hot-reload entity {typeName}\t{entity.Location?.FileName ?? ""}\t{size}");
        foreach (MemberVariableInfo member in entity.MemberVariables)
        {
            line.Append(handler: $"\t{member.Name}\t{member.Type.FullName}\t{(ZeroIsAValue(type: member.Type, depth: 0) ? "z" : "-")}" +
                                 $"\t{Builder.Collection.TraceFrames.Shown(type: member.Type)}");
        }

        return line.AppendLine().ToString();
    }

    /// <summary>Whether all zero bytes are a value of <paramref name="type"/>: a number or another value the backend
    /// keeps as one, <c>Text</c> (""), an optional (zero is none), flags (no flag set), a choice with a case of value 0,
    /// or a record whose member variables all are. A handle to an entity is not: zero is no entity, not an empty one.</summary>
    private static bool ZeroIsAValue(TypeSymbol type, int depth)
    {
        if (depth > 16)
        {
            return false;
        }

        return type switch
        {
            RecordTypeSymbol { CarrierKind: CarrierKind.Optional } => true,
            RecordTypeSymbol { CarrierKind: CarrierKind.Check } => false,
            FlagsTypeSymbol => true,
            ChoiceTypeSymbol choice => choice.Cases.Any(predicate: c => c.ComputedValue == 0),
            VariantTypeSymbol => false,
            // Text keeps no list for an empty text: zero characters at no address is "".
            RecordTypeSymbol { FullName: "System.Text" } => true,
            RecordTypeSymbol record when TypeRegistry.GetRcWrapperBaseName(type: record) != null => false,
            RecordTypeSymbol { BackendType: not null } => true,
            RecordTypeSymbol { MemberVariables.Count: > 0 } record => record.MemberVariables.All(predicate: m =>
                ZeroIsAValue(type: m.Type, depth: depth + 1)),
            _ => false
        };
    }

    /// <summary>
    /// The entity, checked to carry its definition's member variables: the registry refreshes every cached
    /// resolution when a definition's members are set.
    /// </summary>
    private static EntityTypeSymbol RefreshEntityMembers(EntityTypeSymbol entity)
    {
        return entity is { MemberVariables.Count: 0, GenericDefinition.MemberVariables.Count: > 0 }
            ? throw new InvalidOperationException(
                message: $"The entity '{entity.FullName}' reached the LLVM emitter without its member variables.")
            : entity;
    }

    /// <summary>
    /// Builds an LLVM struct type declaration line plus its documentation comment mapping field
    /// index to member-variable name. <paramref name="emptyBody"/> is the struct body used when the
    /// type has no members (e.g. <c>{ i8 }</c> for entities, <c>{ }</c> for records).
    /// </summary>
    private static string BuildStructTypeDeclaration(string typeName,
        List<MemberVariableInfo> memberVariables,
        Func<MemberVariableInfo, string> fieldTypeSelector, string emptyBody, bool packed = false)
    {
        var decl = new StringBuilder();
        if (memberVariables.Count == 0)
        {
            decl.AppendLine(value: $"{typeName} = type {emptyBody}");
            return decl.ToString();
        }

        string memberVars = string.Join(separator: ", ",
            values: memberVariables.Select(selector: fieldTypeSelector));
        // @layout("packed") → LLVM native packed struct `<{ ... }>`: no inter-field padding, so field
        // offsets/GEP match the packed C layout without any explicit padding members.
        string body = packed
            ? $"<{{ {memberVars} }}>"
            : $"{{ {memberVars} }}";
        decl.AppendLine(value: $"{typeName} = type {body}");

        decl.Append(handler: $"; {typeName} member variables: ");
        for (int i = 0; i < memberVariables.Count; i++)
        {
            if (i > 0)
            {
                decl.Append(value: ", ");
            }

            decl.Append(handler: $"{i}={memberVariables[index: i].Name}");
        }

        decl.AppendLine();
        return decl.ToString();
    }

    /// <summary>
    /// Generates the LLVM struct type for a record.
    /// Record = value type, stack-allocated, copy semantics.
    /// Single-member-variable wrappers are unwrapped to their underlying intrinsic.
    /// </summary>
    /// <param name="record">The record type info.</param>
    private void GenerateRecordType(RecordTypeSymbol record)
    {
        // Backend-annotated records don't need struct types.
        // Skip generic definitions and any type whose type arguments still contain unresolved
        // generic parameters (they produce invalid IR). Defence-in-depth: this runs both from
        // GenerateTypeDeclarations and as a body-emission side-effect.
        if (ShouldSkipRecordTypeGeneration(record: record))
        {
            return;
        }

        string typeName = GetRecordTypeName(record: record);

        // Skip if already generated
        if (!_generatedTypes.Add(item: typeName))
        {
            return;
        }

        // Check[T] now declare their inline payload buffer as a real RV field
        // (`payload: Array[U8, ${max(T.data_size().byte_size(), 8)}]`), so the ordinary record layout
        // below produces the same `{ i64 type_id, [N x i8] payload }` the codegen-owned synthesis used
        // to build. No carrier special-case here anymore.
        record = RefreshRecordMembers(record: record);

        // Recursively ensure struct types for member variable types are defined
        EnsureMemberVariableTypesGenerated(memberVariables: record.MemberVariables);

        // Build the struct type. Bool fields use their i8 STORAGE type (not i1) — see
        // GetFieldStorageLlvmType.
        _typeDeclarationsRecord[key: typeName] = BuildStructTypeDeclaration(typeName: typeName,
            memberVariables: record.MemberVariables,
            fieldTypeSelector: mv => GetFieldStorageLlvmType(record: record, field: mv),
            emptyBody: "{ }",
            packed: record.IsPacked);
    }

    /// <summary>
    /// Whether a record needs no struct type generated: backend-annotated types and generic
    /// definitions / partially-concrete resolutions (whose layout would be invalid IR).
    /// </summary>
    private static bool ShouldSkipRecordTypeGeneration(RecordTypeSymbol record)
    {
        return record.BackendType != null || record.IsGenericDefinition || record.IsEntityOptional ||
               record.TypeArguments?.Any(predicate: t =>
                   ContainsGenericParameter(type: t) || t is ErrorTypeSymbol ||
                   ContainsAbstractProjection(type: t)) == true;
    }


    /// <summary>
    /// The record, checked to carry its definition's member variables: the registry refreshes every cached
    /// resolution when a definition's members are set.
    /// </summary>
    private static RecordTypeSymbol RefreshRecordMembers(RecordTypeSymbol record)
    {
        return record is { MemberVariables.Count: 0, GenericDefinition.MemberVariables.Count: > 0 }
            ? throw new InvalidOperationException(
                message: $"The record '{record.FullName}' reached the LLVM emitter without its member variables.")
            : record;
    }

    /// <summary>
    /// Recursively ensures struct type definitions exist for member variable types.
    /// Handles nested generic resolutions that may not be in the registry (e.g.,
    /// Optional[BTreeSetNode[S64]] created during member variable substitution).
    /// </summary>
    private void EnsureMemberVariableTypesGenerated(List<MemberVariableInfo> memberVariables)
    {
        var visited = new HashSet<string>();
        foreach (MemberVariableInfo mv in memberVariables)
        {
            EnsureTypeGenerated(type: mv.Type, visited: visited);
        }
    }

    // Recursively descends into a type's TypeArguments and wrapper inner types so that
    // concrete nested generics (e.g. Retained[BTreeDictNode[S64, S64]] inside a
    // Optional[Retained[...]] field of SortedDict[S64, S64]) get their struct types emitted.
    private void EnsureTypeGenerated(TypeSymbol? type, HashSet<string> visited)
    {
        if (type == null)
        {
            return;
        }

        if (!visited.Add(item: type.FullName))
        {
            return;
        }

        // Skip not-yet-concrete generic resolutions. A `ListNode[T]` resolution (where T is
        // still `GenericParameterTypeSymbol`) has IsGenericDefinition=false but its type
        // arguments include an unbound parameter; emitting its layout would force `T`
        // through GetLlvmType and crash. The same filter applies in GenerateTypeDeclarations
        // for top-level emission — replicate it here so it also gates recursive descent
        // into nested field types of monomorphized parents.
        bool hasUnboundTypeArg = type.TypeArguments is { Count: > 0 } args &&
                                 args.Any(predicate: ContainsGenericParameter);

        switch (type)
        {
            // NOTE: no Entity/Crashable case. Those are reference types — they appear as `ptr` in a
            // containing struct's layout, so an enclosing record/entity never needs their struct
            // emitted. Their structs are emitted on-demand at the actual use sites (alloc /
            // field-access / size GEP) via GetEntityTypeName / GetCrashableTypeName. Recursing into
            // them here would drag the whole reference-type graph (BTreeNode, SortedList, ...) into
            // every build.
            case RecordTypeSymbol
            {
                IsGenericDefinition: false, BackendType: null
            } nestedRecord when !hasUnboundTypeArg:
                GenerateRecordType(record: nestedRecord);
                break;
        }

        if (type.TypeArguments is { Count: > 0 } typeArgs)
        {
            foreach (TypeSymbol ta in typeArgs)
            {
                EnsureTypeGenerated(type: ta, visited: visited);
            }
        }
    }

    /// <summary>
    /// Generates the LLVM type for a variant (type-based tagged union).
    /// Variant = { i64 tag, [W x i64] payload } where W is the largest member's size in 8-byte words. The payload
    /// is words, not bytes: LLVM splits a value of the variant into its elements, so a byte array turns reading a
    /// 64-bit arm into eight byte loads put back together, on every pass of the value. The size is the same either
    /// way, since the i64 tag already rounds the whole up to 8 bytes.
    /// </summary>
    /// <param name="variant">The variant type info.</param>
    private void GenerateVariantType(VariantTypeSymbol variant)
    {
        string typeName = RawVariantTypeName(variant: variant);

        // Skip if already generated
        if (!_generatedTypes.Add(item: typeName))
        {
            return;
        }

        // Calculate max payload size
        int maxPayloadSize = 0;
        foreach (VariantMemberInfo member in variant.Members)
        {
            if (member is not { IsNone: false, Type: not null })
            {
                continue;
            }

            int payloadSize = GetTypeSize(type: member.Type);
            maxPayloadSize = Math.Max(val1: maxPayloadSize, val2: payloadSize);
        }

        var decl = new StringBuilder();
        // Variant is { i64 tag, [W x i64] payload }
        if (maxPayloadSize > 0)
        {
            decl.AppendLine(value: $"{typeName} = type {{ i64, [{VariantTypeSymbol.PayloadWords(payloadBytes: maxPayloadSize)} x i64] }}");
        }
        else
        {
            decl.AppendLine(value: $"{typeName} = type {{ i64 }}");
        }

        // Add member info as comment
        decl.Append(handler: $"; {typeName} members: ");
        for (int i = 0; i < variant.Members.Count; i++)
        {
            if (i > 0)
            {
                decl.Append(value: ", ");
            }

            VariantMemberInfo m = variant.Members[index: i];
            decl.Append(handler: $"{m.Name}={m.Ordinal}");
        }

        decl.AppendLine();

        _typeDeclarationsVariant[key: typeName] = decl.ToString();
    }
}
