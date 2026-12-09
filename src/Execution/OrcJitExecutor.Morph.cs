using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LLVMSharp.Interop;

namespace Builder.Execution;

/// <summary>
/// Morph: a hot reload that changes the member variables of a project entity carries every live entity of that type
/// over to the new member variables. A member variable with the same name and type keeps its value, a removed one is
/// torn down, and a new one starts as all zero bytes, which the builder marks as allowed only for types where that is a
/// value (numbers, <c>Text</c>, <c>Bool</c>, optionals, flags, a choice with a case of value 0, records of those).
///
/// The running program must not touch the entities while they move, so the move happens on the program's own thread,
/// at a point the builder put into <c>start()</c>: before each jump back to the top of one of its loops. Only
/// <c>main</c> and <c>start()</c> are running then. <c>start()</c> keeps the code it started with for good, so a type
/// whose member variables <c>start()</c> reads or writes itself cannot move.
///
/// Every routine of the standard library that uses the layout of a project entity (its destruct, the collector's
/// trace and free routines, a creator of a generic type over it) is called through a slot as a project routine is,
/// so old code that calls it after the move reaches the new body.
///
/// Every Mielia entity is reached through its controller (a <c>RoamManager</c> in that type's slot store), which holds
/// the entity's address. The move walks the live controllers, takes a slot of the new size for each entity of a changed
/// type from a store of its own, copies the member variables it keeps, and points the controller at it. The old slots
/// are then torn down by the old destruct after the kept member variables are zeroed in them.
/// </summary>
internal static unsafe partial class OrcJitExecutor
{
    /// <summary>The bytes of a slot store page and its alignment (Lapila's <c>SLOT_PAGE_BYTES</c>).</summary>
    private const ulong SlotPageBytes = 65536;

    /// <summary>Where a page's first slot value starts (Lapila's <c>SLOT_FIRST_ENTITY</c>).</summary>
    private const ulong SlotFirstValue = 96;

    /// <summary>The store every entity controller lives in.</summary>
    private const string ControllerStore = "rv.store.System.RoamManager";

    /// <summary>The controller's LLVM type and the indexes of its <c>dead</c> and <c>data</c> member variables.</summary>
    private const string ControllerType = "Entity.System.RoamManager";

    private const uint ControllerDeadIndex = 2;
    private const uint ControllerDataIndex = 4;

    /// <summary>The routine <c>start()</c> calls before each jump back in a loop, and the two globals it reads.</summary>
    private const string PollIr = """

                                  @anv.hr.pending = global i32 0
                                  @anv.hr.apply = global ptr null

                                  define void @anv.hr.poll() noinline {
                                  entry:
                                    %pending = load volatile i32, ptr @anv.hr.pending
                                    %go = icmp ne i32 %pending, 0
                                    br i1 %go, label %apply, label %done
                                  apply:
                                    %apply.fn = load ptr, ptr @anv.hr.apply
                                    call void %apply.fn()
                                    br label %done
                                  done:
                                    ret void
                                  }

                                  """;

    private static readonly Regex SymbolReference = new(pattern: @"@(""(?:[^""\\]|\\[0-9A-Fa-f]{2})*""|[-A-Za-z$._][-A-Za-z$._0-9]*)",
        options: RegexOptions.Compiled);

    /// <summary>A member variable as the builder describes it for hot reload.</summary>
    private sealed record HotMember(string Name, string Type, bool ZeroIsAValue, string Shown);

    /// <summary>An entity type: the file it is declared in, the bytes its creator takes, its member variables.</summary>
    private sealed record HotEntity(string File, ulong Size, List<HotMember> Members);

    /// <summary>Where each member variable of an entity is and how many bytes it has.</summary>
    private sealed record HotLayout(ulong[] Offsets, ulong[] Sizes);

    /// <summary>A function of the IR text: the project entity types it uses the layout of, and the symbols it names.</summary>
    private sealed record FunctionScan(HashSet<string> Uses, HashSet<string> Refs);

    /// <summary>One entity type's move: the store its entities are in now, the store they go to, the bytes of a new slot,
    /// the bytes kept (from, to, count) and the old destruct (0 for none).</summary>
    private sealed record TypeMove(string Type, ulong OldStore, ulong NewStore, ulong NewSize,
        List<(ulong From, ulong To, ulong Count)> Kept, ulong OldDestruct);

    /// <summary>A reload that waits for <c>start()</c>: the slots to point at the new bodies and the types to move.</summary>
    private sealed class PendingMorph
    {
        public required List<(ulong Slot, ulong Body)> Swaps { get; init; }
        public required List<TypeMove> Moves { get; init; }
        public int Moved { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>The entity types the session's code has, by LLVM type name.</summary>
    private static readonly Dictionary<string, HotEntity> HotEntities = new(comparer: StringComparer.Ordinal);

    /// <summary>The layout of each project entity type the session's code has.</summary>
    private static readonly Dictionary<string, HotLayout> HotLayouts = new(comparer: StringComparer.Ordinal);

    /// <summary>The slot store each project entity type's new entities go to, by LLVM type name.</summary>
    private static readonly Dictionary<string, string> HotStores = new(comparer: StringComparer.Ordinal);

    /// <summary>The project entity types whose layout the running <c>start()</c> uses itself after a poll.</summary>
    private static HashSet<string> _startUses = new(comparer: StringComparer.Ordinal);

    private static ulong _pendingFlag;
    private static ulong _controllerDead;
    private static ulong _controllerData;
    private static bool _controllerKnown;
    private static PendingMorph? _pending;
    private static readonly ManualResetEventSlim MorphDone = new(initialState: false);

    /// <summary>The entity types the IR describes on its <c>; hot-reload entity</c> lines.</summary>
    private static Dictionary<string, HotEntity> ReadHotEntities(string llvmIr)
    {
        const string prefix = "; hot-reload entity ";
        var entities = new Dictionary<string, HotEntity>(comparer: StringComparer.Ordinal);
        foreach (string raw in llvmIr.Split(separator: '\n'))
        {
            if (!raw.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = raw[prefix.Length..].TrimEnd(trimChar: '\r').Split(separator: '\t');
            if (parts.Length < 3 || !ulong.TryParse(s: parts[2], result: out ulong size))
            {
                continue;
            }

            var members = new List<HotMember>();
            for (int i = 3; i + 3 < parts.Length; i += 4)
            {
                members.Add(item: new HotMember(Name: parts[i], Type: parts[i + 1], ZeroIsAValue: parts[i + 2] == "z",
                    Shown: parts[i + 3]));
            }

            entities[key: parts[0]] = new HotEntity(File: parts[1], Size: size, Members: members);
        }

        return entities;
    }

    /// <summary>Whether a source file is under the project folder.</summary>
    private static bool IsProjectFile(string file)
    {
        if (file.Length == 0)
        {
            return false;
        }

        string full = Path.GetFullPath(path: file).Replace(oldChar: '\\', newChar: '/');
        return full.StartsWith(value: _hotRoot, comparisonType: OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal);
    }

    /// <summary>The entity types of <paramref name="entities"/> declared in a project file.</summary>
    private static HashSet<string> ProjectEntityTypes(Dictionary<string, HotEntity> entities)
    {
        return entities.Where(predicate: e => IsProjectFile(file: e.Value.File)).Select(selector: e => e.Key)
            .ToHashSet(comparer: StringComparer.Ordinal);
    }

    /// <summary>The slot store symbol the builder gives an entity type: <c>rv.store.Main.Player</c> for
    /// <c>%Entity.Main.Player</c>.</summary>
    private static string StoreSymbol(string irType)
    {
        string inner = irType.TrimStart(trimChar: '%').Trim(trimChar: '"');
        return "rv.store." + (inner.StartsWith(value: "Entity.", comparisonType: StringComparison.Ordinal) ? inner[7..] : inner);
    }

    /// <summary>Reads every function of the IR text: which of <paramref name="types"/> it uses (a type named in its body,
    /// or the type's slot store) and which symbols it names.</summary>
    private static Dictionary<string, FunctionScan> ScanFunctions(string llvmIr, IReadOnlyCollection<string> types)
    {
        var tokens = new List<(string Type, string Token, bool Bounded)>();
        foreach (string type in types)
        {
            tokens.Add(item: (type, type, !type.EndsWith(value: '"')));
            tokens.Add(item: (type, $"@\"{StoreSymbol(irType: type)}\"", false));
        }

        var functions = new Dictionary<string, FunctionScan>(comparer: StringComparer.Ordinal);
        FunctionScan? current = null;
        foreach (string line in llvmIr.Split(separator: '\n'))
        {
            if (current == null)
            {
                if (!line.StartsWith(value: "define ", comparisonType: StringComparison.Ordinal))
                {
                    continue;
                }

                int at = line.IndexOf(value: " @", comparisonType: StringComparison.Ordinal);
                Match name = at < 0 ? Match.Empty : SymbolReference.Match(input: line, startat: at + 1);
                if (!name.Success)
                {
                    continue;
                }

                current = new FunctionScan(Uses: new HashSet<string>(comparer: StringComparer.Ordinal),
                    Refs: new HashSet<string>(comparer: StringComparer.Ordinal));
                functions[key: SymbolName(token: name.Groups[groupnum: 1].Value)] = current;
                if (!line.TrimEnd().EndsWith(value: '{'))
                {
                    current = null;
                }

                continue;
            }

            if (line.StartsWith(value: '}'))
            {
                current = null;
                continue;
            }

            if (line.Contains(value: "Entity.") || line.Contains(value: "rv.store."))
            {
                foreach ((string type, string token, bool bounded) in tokens)
                {
                    if (current.Uses.Contains(item: type))
                    {
                        continue;
                    }

                    for (int at = line.IndexOf(value: token, comparisonType: StringComparison.Ordinal); at >= 0;
                         at = line.IndexOf(value: token, startIndex: at + 1, comparisonType: StringComparison.Ordinal))
                    {
                        int end = at + token.Length;
                        if (!bounded || end >= line.Length || !IsIdentifierChar(c: line[index: end]))
                        {
                            current.Uses.Add(item: type);
                            break;
                        }
                    }
                }
            }

            if (line.Contains(value: '@'))
            {
                foreach (Match reference in SymbolReference.Matches(input: line))
                {
                    current.Refs.Add(item: SymbolName(token: reference.Groups[groupnum: 1].Value));
                }
            }
        }

        return functions;
    }

    private static bool IsIdentifierChar(char c)
    {
        return char.IsAsciiLetterOrDigit(c: c) || c is '_' or '.' or '$' or '-';
    }

    /// <summary>A symbol as the module names it: the IR token without its quotes and <c>\XX</c> escapes.</summary>
    private static string SymbolName(string token)
    {
        if (!token.StartsWith(value: '"'))
        {
            return token;
        }

        string inner = token[1..^1];
        if (!inner.Contains(value: '\\'))
        {
            return inner;
        }

        var bytes = new List<byte>();
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[index: i] == '\\' && i + 2 < inner.Length)
            {
                bytes.Add(item: Convert.ToByte(value: inner.Substring(startIndex: i + 1, length: 2), fromBase: 16));
                i += 2;
            }
            else
            {
                bytes.AddRange(collection: Encoding.UTF8.GetBytes(s: inner[index: i].ToString()));
            }
        }

        return Encoding.UTF8.GetString(bytes: bytes.ToArray());
    }

    /// <summary>The routines outside the project that use the layout of one of <paramref name="types"/>, directly or
    /// through another such routine they name.</summary>
    private static HashSet<string> LayoutUsers(Dictionary<string, FunctionScan> scan, IReadOnlySet<string> types,
        IReadOnlySet<string> project)
    {
        var users = new HashSet<string>(comparer: StringComparer.Ordinal);
        if (types.Count == 0)
        {
            return users;
        }

        var callers = new Dictionary<string, List<string>>(comparer: StringComparer.Ordinal);
        foreach ((string name, FunctionScan function) in scan)
        {
            if (project.Contains(item: name))
            {
                continue;
            }

            foreach (string reference in function.Refs)
            {
                if (reference != name && scan.ContainsKey(key: reference))
                {
                    if (!callers.TryGetValue(key: reference, value: out List<string>? list))
                    {
                        callers[key: reference] = list = [];
                    }

                    list.Add(item: name);
                }
            }
        }

        var work = new Queue<string>();
        foreach ((string name, FunctionScan function) in scan)
        {
            if (!project.Contains(item: name) && name != "main" && function.Uses.Overlaps(other: types))
            {
                users.Add(item: name);
                work.Enqueue(item: name);
            }
        }

        while (work.TryDequeue(result: out string? user))
        {
            foreach (string caller in callers.GetValueOrDefault(key: user) ?? [])
            {
                if (caller != "main" && users.Add(item: caller))
                {
                    work.Enqueue(item: caller);
                }
            }
        }

        return users;
    }

    /// <summary>The routine <c>main</c> runs the program with: the project routine it calls.</summary>
    private static string? StartRoutine(Dictionary<string, FunctionScan> scan, IReadOnlySet<string> project)
    {
        return scan.TryGetValue(key: "main", value: out FunctionScan? main)
            ? main.Refs.FirstOrDefault(predicate: project.Contains)
            : null;
    }

    /// <summary>Puts a call of <c>anv.hr.poll</c> before every jump back to an earlier block of <paramref name="fn"/>: the
    /// end of each turn of a loop, where a pending move is made.</summary>
    /// <returns>The project entity types of <paramref name="types"/> whose layout the code that can run after a poll
    /// uses: a field reached, or a new entity made in the type's store.</returns>
    private static HashSet<string> AddPolls(LLVMOpaqueModule* mod, LLVMOpaqueValue* fn, IReadOnlySet<string> types)
    {
        var uses = new HashSet<string>(comparer: StringComparer.Ordinal);
        LLVMOpaqueValue* poll;
        byte[] pollName = Encoding.UTF8.GetBytes(s: "anv.hr.poll\0");
        fixed (byte* p = pollName)
        {
            poll = LLVM.GetNamedFunction(M: mod, Name: (sbyte*)p);
        }

        if (poll == null)
        {
            return uses;
        }

        var order = new Dictionary<nint, int>();
        var blocks = new List<nint>();
        for (LLVMOpaqueBasicBlock* block = LLVM.GetFirstBasicBlock(Fn: fn); block != null; block = LLVM.GetNextBasicBlock(BB: block))
        {
            order[key: (nint)block] = blocks.Count;
            blocks.Add(item: (nint)block);
        }

        LLVMOpaqueBuilder* builder = LLVM.CreateBuilderInContext(C: LLVM.GetModuleContext(M: mod));
        var after = new Stack<nint>();
        byte[] empty = [0];
        for (int i = 0; i < blocks.Count; i++)
        {
            LLVMOpaqueValue* terminator = LLVM.GetBasicBlockTerminator(BB: (LLVMOpaqueBasicBlock*)blocks[index: i]);
            if (terminator == null)
            {
                continue;
            }

            bool back = false;
            uint successors = LLVM.GetNumSuccessors(Term: terminator);
            for (uint k = 0; k < successors && !back; k++)
            {
                back = order.TryGetValue(key: (nint)LLVM.GetSuccessor(Term: terminator, i: k), value: out int target) && target <= i;
            }

            if (!back)
            {
                continue;
            }

            for (uint k = 0; k < successors; k++)
            {
                after.Push(item: (nint)LLVM.GetSuccessor(Term: terminator, i: k));
            }

            LLVM.PositionBuilderBefore(Builder: builder, Instr: terminator);
            fixed (byte* e = empty)
            {
                LLVMOpaqueValue* call = LLVM.BuildCall2(param0: builder, param1: LLVM.GlobalGetValueType(Global: poll), Fn: poll,
                    Args: null, NumArgs: 0, Name: (sbyte*)e);
                LLVMOpaqueMetadata* location = LLVM.InstructionGetDebugLoc(Inst: terminator);
                if (location != null)
                {
                    LLVM.InstructionSetDebugLoc(Inst: call, Loc: location);
                }
            }
        }

        LLVM.DisposeBuilder(Builder: builder);

        var inner = types.ToDictionary(keySelector: t => t.TrimStart(trimChar: '%').Trim(trimChar: '"'), elementSelector: t => t,
            comparer: StringComparer.Ordinal);
        var stores = types.ToDictionary(keySelector: StoreSymbol, elementSelector: t => t, comparer: StringComparer.Ordinal);
        var seen = new HashSet<nint>();
        while (after.TryPop(result: out nint next))
        {
            if (!seen.Add(item: next))
            {
                continue;
            }

            var block = (LLVMOpaqueBasicBlock*)next;
            for (LLVMOpaqueValue* instruction = LLVM.GetFirstInstruction(BB: block); instruction != null;
                 instruction = LLVM.GetNextInstruction(Inst: instruction))
            {
                if (LLVM.GetInstructionOpcode(Inst: instruction) == LLVMOpcode.LLVMGetElementPtr &&
                    LLVM.GetGEPSourceElementType(GEP: instruction) is var source && source != null &&
                    LLVM.GetTypeKind(Ty: source) == LLVMTypeKind.LLVMStructTypeKind && LLVM.GetStructName(Ty: source) is var named &&
                    named != null && inner.TryGetValue(key: new string(value: named), value: out string? type))
                {
                    uses.Add(item: type);
                }

                int operands = LLVM.GetNumOperands(Val: instruction);
                for (uint o = 0; o < operands; o++)
                {
                    LLVMOpaqueValue* operand = LLVM.GetOperand(Val: instruction, Index: o);
                    if (operand != null && LLVM.IsAGlobalVariable(Val: operand) != null &&
                        stores.TryGetValue(key: ValueName(value: operand), value: out string? stored))
                    {
                        uses.Add(item: stored);
                    }
                }
            }

            LLVMOpaqueValue* end = LLVM.GetBasicBlockTerminator(BB: block);
            uint count = end == null ? 0 : LLVM.GetNumSuccessors(Term: end);
            for (uint k = 0; k < count; k++)
            {
                after.Push(item: (nint)LLVM.GetSuccessor(Term: end, i: k));
            }
        }

        return uses;
    }

    /// <summary>The layout of each of <paramref name="types"/> in <paramref name="mod"/>, as the session lays it out.</summary>
    private static Dictionary<string, HotLayout> Layouts(LLVMOpaqueModule* mod, IEnumerable<string> types)
    {
        var layouts = new Dictionary<string, HotLayout>(comparer: StringComparer.Ordinal);
        LLVMOpaqueTargetData* data = LLVM.CreateTargetData(StringRep: LLVM.OrcLLJITGetDataLayoutStr(J: _hotJit));
        LLVMOpaqueContext* ctx = LLVM.GetModuleContext(M: mod);
        foreach (string type in types)
        {
            byte[] name = Encoding.UTF8.GetBytes(s: type.TrimStart(trimChar: '%').Trim(trimChar: '"') + "\0");
            LLVMOpaqueType* found;
            fixed (byte* p = name)
            {
                found = LLVM.GetTypeByName2(C: ctx, Name: (sbyte*)p);
            }

            if (found == null || LLVM.GetTypeKind(Ty: found) != LLVMTypeKind.LLVMStructTypeKind)
            {
                continue;
            }

            uint count = LLVM.CountStructElementTypes(StructTy: found);
            var offsets = new ulong[count];
            var sizes = new ulong[count];
            for (uint i = 0; i < count; i++)
            {
                offsets[i] = LLVM.OffsetOfElement(TD: data, StructTy: found, Element: i);
                sizes[i] = LLVM.ABISizeOfType(TD: data, Ty: LLVM.StructGetTypeAtIndex(StructTy: found, i: i));
            }

            layouts[key: type] = new HotLayout(Offsets: offsets, Sizes: sizes);
        }

        LLVM.DisposeTargetData(TD: data);
        return layouts;
    }

    /// <summary>Reads where the controller keeps <c>dead</c> and <c>data</c>.</summary>
    private static void ReadControllerLayout(LLVMOpaqueModule* mod)
    {
        if (Layouts(mod: mod, types: ["%" + ControllerType]).TryGetValue(key: "%" + ControllerType, value: out HotLayout? layout) &&
            layout.Offsets.Length > ControllerDataIndex)
        {
            _controllerDead = layout.Offsets[ControllerDeadIndex];
            _controllerData = layout.Offsets[ControllerDataIndex];
            _controllerKnown = true;
        }
    }

    /// <summary>Points <c>anv.hr.apply</c> at <see cref="ApplyPendingMorph"/> and keeps the address of
    /// <c>anv.hr.pending</c>.</summary>
    private static void ConnectPoll()
    {
        _pendingFlag = Lookup(name: "anv.hr.pending");
        delegate* unmanaged<void> apply = &ApplyPendingMorph;
        *(ulong*)Lookup(name: "anv.hr.apply") = (ulong)apply;
    }

    /// <summary>Hands a reload to <c>start()</c> and waits until it was made there.</summary>
    /// <returns>Null when it was made, else why not.</returns>
    private static string? WaitForMorph(PendingMorph morph, out int moved)
    {
        MorphDone.Reset();
        _pending = morph;
        Volatile.Write(location: ref *(int*)_pendingFlag, value: 1);
        MorphDone.Wait();
        _pending = null;
        moved = morph.Moved;
        return morph.Error;
    }

    /// <summary>Called by <c>start()</c> at the end of a turn of a loop while a reload waits: moves the entities of the
    /// changed types, points the slots at the new bodies, then tears down the old entities.</summary>
    [UnmanagedCallersOnly]
    private static void ApplyPendingMorph()
    {
        Volatile.Write(location: ref *(int*)_pendingFlag, value: 0);
        PendingMorph? morph = _pending;
        if (morph == null)
        {
            return;
        }

        try
        {
            var take = (delegate* unmanaged<ulong, ulong, ulong>)Lookup(name: "ig_slot_take");
            var moved = new List<(ulong Old, TypeMove Move)>();
            foreach (ulong controller in LiveSlots(store: Lookup(name: ControllerStore)))
            {
                if (*(byte*)(controller + _controllerDead) != 0)
                {
                    continue;
                }

                ulong data = *(ulong*)(controller + _controllerData);
                if (data == 0)
                {
                    continue;
                }

                ulong store = *(ulong*)(data & ~(SlotPageBytes - 1));
                foreach (TypeMove move in morph.Moves)
                {
                    if (move.OldStore != store)
                    {
                        continue;
                    }

                    ulong box = take(move.NewStore, move.NewSize);
                    if (box == 0)
                    {
                        throw new InvalidOperationException(message: "there was no memory for the moved entities");
                    }

                    foreach ((ulong from, ulong to, ulong count) in move.Kept)
                    {
                        Buffer.MemoryCopy(source: (void*)(data + from), destination: (void*)(box + to),
                            destinationSizeInBytes: (long)count, sourceBytesToCopy: (long)count);
                    }

                    *(ulong*)(controller + _controllerData) = box;
                    moved.Add(item: (data, move));
                    break;
                }
            }

            foreach ((ulong slot, ulong body) in morph.Swaps)
            {
                Volatile.Write(location: ref *(ulong*)slot, value: body);
            }

            var end = (delegate* unmanaged<ulong, void>)Lookup(name: "ig_slot_end");
            var giveBack = (delegate* unmanaged<ulong, void>)Lookup(name: "ig_slot_give_back");
            foreach ((ulong old, TypeMove move) in moved)
            {
                // The kept member variables live on in the new slot: zeroed here, the old destruct leaves them alone.
                foreach ((ulong from, _, ulong count) in move.Kept)
                {
                    new Span<byte>(pointer: (void*)(old + from), length: (int)count).Clear();
                }

                if (move.OldDestruct != 0)
                {
                    ((delegate* unmanaged<ulong, void>)move.OldDestruct)(old);
                }
                else
                {
                    end(old);
                    giveBack(old);
                }
            }

            morph.Moved = moved.Count;
        }
        catch (Exception ex)
        {
            morph.Error = $"moving the entities failed: {ex.Message}";
        }
        finally
        {
            MorphDone.Set();
        }
    }

    /// <summary>The value address of every slot of a store that holds a value: its generation is odd.</summary>
    private static List<ulong> LiveSlots(ulong store)
    {
        var live = new List<ulong>();
        // SlotStore: lock, room, stride, pages. SlotPage: store, free, used, slots, live, floor, next, previous, bytes,
        // chain, stride.
        for (ulong page = *(ulong*)(store + 24); page != 0; page = *(ulong*)(page + 72))
        {
            ulong used = *(ulong*)(page + 16);
            ulong stride = *(ulong*)(page + 80);
            for (ulong i = 0; i < used; i++)
            {
                ulong box = page + SlotFirstValue + (i * stride);
                if ((*(ulong*)(box - 8) & 1) == 1)
                {
                    live.Add(item: box);
                }
            }
        }

        return live;
    }

    /// <summary>The moves a reload makes for the project entity types whose member variables changed, or why it can't.
    /// </summary>
    private static string? PlanMorphs(List<string> changed, Dictionary<string, HotEntity> next, string llvmIr)
    {
        foreach (string type in changed)
        {
            string shown = DisplayName(irName: type);
            if (!HotEntities.TryGetValue(key: type, value: out HotEntity? before) || !IsProjectFile(file: before.File) ||
                !next.TryGetValue(key: type, value: out HotEntity? after) || !HotLayouts.ContainsKey(key: type))
            {
                return $"the member variables of {shown} changed, and the values the program already has keep the old " +
                       "ones. Restart the program to use it.";
            }

            if (!_controllerKnown)
            {
                return $"the member variables of {shown} changed, and this program has no entity controllers to move " +
                       "its entities with. Restart the program to use it.";
            }

            if (_startUses.Contains(item: type))
            {
                return $"the member variables of {shown} changed, and start() uses them itself while it keeps running " +
                       "the code it started with. Move that part of start() into a routine, or restart the program.";
            }

            foreach (HotMember member in after.Members)
            {
                if (!member.ZeroIsAValue && !before.Members.Any(predicate: m => m.Name == member.Name && m.Type == member.Type))
                {
                    return $"the new member variable '{member.Name}' of {shown} has no value to start from in the " +
                           $"entities the program already has (a {member.Shown} can't start as all zero bytes). " +
                           "Restart the program to use it.";
                }
            }
        }

        if (llvmIr.Contains(value: "@ig_task_create(", comparisonType: StringComparison.Ordinal) ||
            llvmIr.Contains(value: "@ig_task_spawn_threaded(", comparisonType: StringComparison.Ordinal))
        {
            return $"the member variables of {DisplayName(irName: changed[index: 0])} changed, and the program runs " +
                   "work on other threads, which could use the entities while they move. Restart the program to use it.";
        }

        return null;
    }

    /// <summary>A changed type's move: the old and new layouts matched by member variable name and type.</summary>
    private static TypeMove MakeMove(string type, HotEntity after, HotLayout newLayout, string newStore)
    {
        HotEntity before = HotEntities[key: type];
        HotLayout oldLayout = HotLayouts[key: type];
        var kept = new List<(ulong, ulong, ulong)>();
        for (int j = 0; j < after.Members.Count && j < newLayout.Offsets.Length; j++)
        {
            HotMember member = after.Members[index: j];
            int i = before.Members.FindIndex(match: m => m.Name == member.Name && m.Type == member.Type);
            if (i >= 0 && i < oldLayout.Offsets.Length)
            {
                kept.Add(item: (oldLayout.Offsets[i], newLayout.Offsets[j], newLayout.Sizes[j]));
            }
        }

        // The old destruct is the body its slot points at now (it is a layout user, so it is behind a slot).
        string inner = type.TrimStart(trimChar: '%').Trim(trimChar: '"');
        string destruct = $"[member] {(inner.StartsWith(value: "Entity.", comparisonType: StringComparison.Ordinal) ? inner[7..] : inner)}.destruct()";
        ulong oldDestruct = HotSwappable.ContainsKey(key: destruct) ? *(ulong*)Lookup(name: destruct + ".hrslot") : 0;
        return new TypeMove(Type: type, OldStore: Lookup(name: HotStores[key: type]), NewStore: Lookup(name: newStore),
            NewSize: after.Size, Kept: kept, OldDestruct: oldDestruct);
    }
}
