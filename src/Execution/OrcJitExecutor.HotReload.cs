using System.Runtime.InteropServices;
using System.Text;
using LLVMSharp.Interop;

namespace Builder.Execution;

/// <summary>
/// Hot reload: a JIT session that stays open while the program runs, so the routines of a source file saved meanwhile
/// replace the running ones.
///
/// Every routine defined in a project source file (its debug info names a file under the project folder) is reached
/// through a forwarding routine under its own name, which calls whatever address its slot (<c>name.hrslot</c>) holds.
/// The body is renamed <c>name.hr0</c>. A reload builds the whole program again and adds only what changed meaning:
/// a project routine's new body goes in as <c>name.hrN</c> and its slot gets the new address, every other symbol the
/// session already has becomes a declaration of the running one (so the program's state, its globals and its
/// entities stay as they are), and a symbol the session lacks is added. A routine frame already running finishes on
/// the code it started with, and every later call takes the new code.
///
/// A reload that changes the member variables of a project entity moves its live entities (OrcJitExecutor.Morph.cs).
/// One that changes any other type's layout or a routine's result type is refused with a message: the live values
/// would not fit the new code.
/// </summary>
internal static unsafe partial class OrcJitExecutor
{
    private static LLVMOrcOpaqueLLJIT* _hotJit;
    private static LLVMOrcOpaqueJITDylib* _hotDylib;
    private static string _hotRoot = "";
    private static int _hotVersion;

    /// <summary>Every symbol the session defines (and later modules declare).</summary>
    private static readonly HashSet<string> HotDefined = new(comparer: StringComparer.Ordinal);

    /// <summary>The project routines reached through a slot, with the text of their routine type.</summary>
    private static readonly Dictionary<string, string> HotSwappable = new(comparer: StringComparer.Ordinal);

    /// <summary>The body of every named type the session has, by name.</summary>
    private static readonly Dictionary<string, string> HotTypes = new(comparer: StringComparer.Ordinal);

    /// <summary>The address of each slot, once looked up.</summary>
    private static readonly Dictionary<string, ulong> HotSlots = new(comparer: StringComparer.Ordinal);

    /// <summary>Opens the session: loads the program's C libraries, puts every project routine behind its slot and
    /// adds the module. <see cref="RunHotMain"/> runs it.</summary>
    /// <param name="llvmIr">The whole program.</param>
    /// <param name="projectRoot">The project folder: a routine whose source file is under it can be replaced.</param>
    /// <param name="sharedLibraries">The C libraries' files, loaded before the program.</param>
    public static void StartHotSession(string llvmIr, string projectRoot, IReadOnlyList<string> sharedLibraries)
    {
        if (!TryInitialize(error: out string? error))
        {
            throw new InvalidOperationException(message: $"ORC JIT unavailable: {error}");
        }

        _hotRoot = NormalizeDirectory(path: Path.GetFullPath(path: projectRoot));
        foreach (string library in sharedLibraries)
        {
            if (OperatingSystem.IsWindows())
            {
                NativeLibrary.Load(libraryPath: library);
            }
            else
            {
                LoadSharedLibraryGlobally(path: library);
            }
        }

        llvmIr += PollIr;
        foreach ((string name, string body) in NamedTypes(llvmIr: llvmIr))
        {
            HotTypes[key: name] = body;
        }

        foreach ((string name, HotEntity entity) in ReadHotEntities(llvmIr: llvmIr))
        {
            HotEntities[key: name] = entity;
        }

        LLVMOpaqueModule* mod = ParseModule(llvmIr: llvmIr, modName: "anv_hot0");
        HashSet<string> project = ProjectRoutines(mod: mod);
        HashSet<string> projectTypes = ProjectEntityTypes(entities: HotEntities);
        Dictionary<string, FunctionScan> scan = ScanFunctions(llvmIr: llvmIr, types: projectTypes);
        HashSet<string> layoutUsers = LayoutUsers(scan: scan, types: projectTypes, project: project);
        if (StartRoutine(scan: scan, project: project) is { } start)
        {
            byte[] startName = Encoding.UTF8.GetBytes(s: start + "\0");
            fixed (byte* p = startName)
            {
                _startUses = AddPolls(mod: mod, fn: LLVM.GetNamedFunction(M: mod, Name: (sbyte*)p), types: projectTypes);
            }
        }

        foreach (nint handle in DefinedFunctions(mod: mod))
        {
            var fn = (LLVMOpaqueValue*)handle;
            string name = ValueName(value: fn);
            if (LLVM.GetLinkage(Global: fn) == LLVMLinkage.LLVMPrivateLinkage)
            {
                continue;
            }

            if (project.Contains(item: name) || layoutUsers.Contains(item: name))
            {
                HotSwappable[key: name] = TypeText(type: LLVM.GlobalGetValueType(Global: fn));
                PutBehindSlot(mod: mod, fn: fn, name: name, version: 0);
                HotDefined.Add(item: name + ".hr0");
                HotDefined.Add(item: name + ".hrslot");
            }
            else
            {
                LLVM.SetLinkage(Global: fn, Linkage: LLVMLinkage.LLVMExternalLinkage);
            }

            HotDefined.Add(item: name);
        }

        for (LLVMOpaqueValue* g = LLVM.GetFirstGlobal(M: mod); g != null; g = LLVM.GetNextGlobal(GlobalVar: g))
        {
            string name = ValueName(value: g);
            if (LLVM.IsDeclaration(Global: g) != 0 || name.StartsWith(value: "llvm.", comparisonType: StringComparison.Ordinal) ||
                LLVM.GetLinkage(Global: g) == LLVMLinkage.LLVMPrivateLinkage || name.EndsWith(value: ".hrslot", comparisonType: StringComparison.Ordinal))
            {
                continue;
            }

            if (LLVM.GetLinkage(Global: g) == LLVMLinkage.LLVMInternalLinkage)
            {
                LLVM.SetLinkage(Global: g, Linkage: LLVMLinkage.LLVMExternalLinkage);
            }

            HotDefined.Add(item: name);
        }

        LLVMOrcOpaqueLLJITBuilder* builder = LLVM.OrcCreateLLJITBuilder();
        if (OperatingSystem.IsWindows())
        {
            OrcContiguousMemoryManager.InstallOn(builder: builder);
        }

        _hotJit = CreateLljit(builder: builder);
        _hotDylib = AddProcessSearchGenerator(jit: _hotJit);
        AddIngridLapila(jit: _hotJit, dylib: _hotDylib);
        foreach ((string type, HotLayout layout) in Layouts(mod: mod, types: projectTypes))
        {
            HotLayouts[key: type] = layout;
            HotStores[key: type] = StoreSymbol(irType: type);
        }

        ReadControllerLayout(mod: mod);
        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: _hotJit, JD: _hotDylib, TSM: ToThreadSafeModule(mod: mod)),
            what: "AddLLVMIRModule(hot)");
        ConnectPoll();
    }

    /// <summary>The routines of <paramref name="mod"/> written in a project source file.</summary>
    private static HashSet<string> ProjectRoutines(LLVMOpaqueModule* mod)
    {
        var project = new HashSet<string>(comparer: StringComparer.Ordinal);
        foreach (nint handle in DefinedFunctions(mod: mod))
        {
            var fn = (LLVMOpaqueValue*)handle;
            string name = ValueName(value: fn);
            if (LLVM.GetLinkage(Global: fn) != LLVMLinkage.LLVMPrivateLinkage && IsProjectRoutine(fn: fn, name: name))
            {
                project.Add(item: name);
            }
        }

        return project;
    }

    /// <summary>Runs the program the session holds on this thread.</summary>
    /// <param name="programName">The program's name, its first argument.</param>
    /// <returns>The program's exit code.</returns>
    public static int RunHotMain(string programName)
    {
        return RunMain(jit: _hotJit, programName: programName, programArgs: []);
    }

    /// <summary>Puts the routines of a new build of the program in place of the running ones. When the member variables
    /// of project entities changed, the live entities move too, at <c>start()</c>'s next turn of a loop.</summary>
    /// <param name="llvmIr">The whole program, built again.</param>
    /// <param name="replaced">How many routines got a new body.</param>
    /// <param name="moved">How many live entities moved to new member variables.</param>
    /// <returns>Null when it was applied, else why it was not.</returns>
    public static string? ApplyHotReload(string llvmIr, out int replaced, out int moved)
    {
        replaced = 0;
        moved = 0;
        Dictionary<string, HotEntity> nextEntities = ReadHotEntities(llvmIr: llvmIr);
        var newTypes = new List<(string Name, string Body)>();
        var changed = new List<string>();
        foreach ((string name, string body) in NamedTypes(llvmIr: llvmIr))
        {
            if (HotTypes.TryGetValue(key: name, value: out string? old))
            {
                if (old != body || (HotEntities.TryGetValue(key: name, value: out HotEntity? before) &&
                                    nextEntities.TryGetValue(key: name, value: out HotEntity? after) &&
                                    !before.Members.SequenceEqual(second: after.Members)))
                {
                    changed.Add(item: name);
                    newTypes.Add(item: (name, body));
                }
            }
            else
            {
                newTypes.Add(item: (name, body));
            }
        }

        if (changed.Count > 0 && PlanMorphs(changed: changed, next: nextEntities, llvmIr: llvmIr) is { } refused)
        {
            return refused;
        }

        int version = _hotVersion + 1;
        LLVMOpaqueModule* mod = ParseModule(llvmIr: llvmIr, modName: $"anv_hot{version}");
        HashSet<string> project = ProjectRoutines(mod: mod);
        HashSet<string> projectTypes = ProjectEntityTypes(entities: nextEntities);
        Dictionary<string, FunctionScan> scan = ScanFunctions(llvmIr: llvmIr, types: projectTypes);
        HashSet<string> layoutUsers = LayoutUsers(scan: scan, types: projectTypes, project: project);
        HashSet<string> changedUsers = LayoutUsers(scan: scan, types: changed.ToHashSet(comparer: StringComparer.Ordinal),
            project: project);
        var swaps = new List<string>();
        var newDefined = new List<string>();
        var newSwappable = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
        foreach (nint handle in DefinedFunctions(mod: mod))
        {
            var fn = (LLVMOpaqueValue*)handle;
            string name = ValueName(value: fn);
            if (LLVM.GetLinkage(Global: fn) == LLVMLinkage.LLVMPrivateLinkage)
            {
                continue;
            }

            bool fromProject = project.Contains(item: name);
            if (HotSwappable.TryGetValue(key: name, value: out string? oldType))
            {
                string type = TypeText(type: LLVM.GlobalGetValueType(Global: fn));
                if (oldType != type)
                {
                    LLVM.ContextDispose(C: LLVM.GetModuleContext(M: mod));
                    return $"the result type of {DisplayName(irName: name)} changed, and the code already " +
                           "running calls it the old way. Restart the program to use it.";
                }

                if (fromProject || changedUsers.Contains(item: name))
                {
                    SetValueName(value: fn, name: $"{name}.hr{version}");
                    LLVM.SetLinkage(Global: fn, Linkage: LLVMLinkage.LLVMExternalLinkage);
                    ReplaceWithDeclaration(mod: mod, fn: fn, name: name, deleteOld: false);
                    swaps.Add(item: name);
                    newDefined.Add(item: $"{name}.hr{version}");
                }
                else
                {
                    ReplaceWithDeclaration(mod: mod, fn: fn, name: name, deleteOld: true);
                }
            }
            else if (HotDefined.Contains(item: name))
            {
                if (changedUsers.Contains(item: name))
                {
                    LLVM.ContextDispose(C: LLVM.GetModuleContext(M: mod));
                    return $"{DisplayName(irName: name)} uses the member variables of a changed entity and was not " +
                           "built to be replaced. Restart the program to use it.";
                }

                ReplaceWithDeclaration(mod: mod, fn: fn, name: name, deleteOld: true);
            }
            else if (fromProject || layoutUsers.Contains(item: name))
            {
                newSwappable[key: name] = TypeText(type: LLVM.GlobalGetValueType(Global: fn));
                PutBehindSlot(mod: mod, fn: fn, name: name, version: version);
                newDefined.AddRange(collection: [name, $"{name}.hr{version}", name + ".hrslot"]);
            }
            else
            {
                LLVM.SetLinkage(Global: fn, Linkage: LLVMLinkage.LLVMExternalLinkage);
                newDefined.Add(item: name);
            }
        }

        // A changed type's new entities go to a store of their own: the old one keeps slots of the old size.
        var newStores = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
        foreach (string type in changed)
        {
            newStores[key: type] = $"{StoreSymbol(irType: type)}.hr{version}";
        }

        var dropped = new List<nint>();
        for (LLVMOpaqueValue* g = LLVM.GetFirstGlobal(M: mod); g != null; g = LLVM.GetNextGlobal(GlobalVar: g))
        {
            string name = ValueName(value: g);
            if (name is "llvm.global_ctors" or "llvm.global_dtors")
            {
                // The session ran the program's constructors once already.
                dropped.Add(item: (nint)g);
                continue;
            }

            if (LLVM.IsDeclaration(Global: g) != 0 || name.StartsWith(value: "llvm.", comparisonType: StringComparison.Ordinal) ||
                LLVM.GetLinkage(Global: g) == LLVMLinkage.LLVMPrivateLinkage || newDefined.Contains(item: name))
            {
                continue;
            }

            if (changed.FirstOrDefault(predicate: t => StoreSymbol(irType: t) == name) is { } storeType)
            {
                SetValueName(value: g, name: newStores[key: storeType]);
                LLVM.SetLinkage(Global: g, Linkage: LLVMLinkage.LLVMExternalLinkage);
                LLVM.SetComdat(V: g, C: null);
                newDefined.Add(item: newStores[key: storeType]);
            }
            else if (HotDefined.Contains(item: name))
            {
                // The running program's value stays: this module reads and writes the session's.
                LLVM.SetInitializer(GlobalVar: g, ConstantVal: null);
                LLVM.SetLinkage(Global: g, Linkage: LLVMLinkage.LLVMExternalLinkage);
                LLVM.SetComdat(V: g, C: null);
            }
            else
            {
                if (LLVM.GetLinkage(Global: g) == LLVMLinkage.LLVMInternalLinkage)
                {
                    LLVM.SetLinkage(Global: g, Linkage: LLVMLinkage.LLVMExternalLinkage);
                }

                newDefined.Add(item: name);
            }
        }

        foreach (nint g in dropped)
        {
            LLVM.DeleteGlobal(GlobalVar: (LLVMOpaqueValue*)g);
        }

        foreach (string type in changed)
        {
            if (!newDefined.Contains(item: newStores[key: type]))
            {
                AddStore(mod: mod, name: newStores[key: type]);
                newDefined.Add(item: newStores[key: type]);
            }
        }

        Dictionary<string, HotLayout> newLayouts = Layouts(mod: mod, types: projectTypes);
        LLVMOrcOpaqueResourceTracker* tracker = LLVM.OrcJITDylibCreateResourceTracker(JD: _hotDylib);
        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModuleWithRT(J: _hotJit, JD: tracker, TSM: ToThreadSafeModule(mod: mod)),
            what: "AddLLVMIRModule(reload)");
        var addresses = new List<(string Name, ulong Body)>();
        var moves = new List<TypeMove>();
        try
        {
            foreach (string name in swaps)
            {
                addresses.Add(item: (name, Lookup(name: $"{name}.hr{version}")));
            }

            foreach (string name in swaps)
            {
                if (!HotSlots.ContainsKey(key: name))
                {
                    HotSlots[key: name] = Lookup(name: name + ".hrslot");
                }
            }

            foreach (string type in changed)
            {
                moves.Add(item: MakeMove(type: type, after: nextEntities[key: type], newLayout: newLayouts[key: type],
                    newStore: newStores[key: type]));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            LLVM.OrcResourceTrackerRemove(RT: tracker);
            LLVM.OrcReleaseResourceTracker(RT: tracker);
            return $"the new code could not be linked to the running program: {ex.Message}";
        }

        LLVM.OrcReleaseResourceTracker(RT: tracker);
        if (moves.Count == 0)
        {
            foreach ((string name, ulong body) in addresses)
            {
                Volatile.Write(location: ref *(ulong*)HotSlots[key: name], value: body);
            }
        }
        else
        {
            Console.Error.WriteLine(value: $"[hot reload] the member variables of " +
                                           $"{string.Join(separator: ", ", values: changed.Select(selector: t => DisplayName(irName: t)))} " +
                                           "changed: the live entities move when start() next goes around a loop");
            var morph = new PendingMorph
            {
                Swaps = addresses.Select(selector: a => (HotSlots[key: a.Name], a.Body)).ToList(),
                Moves = moves
            };
            if (WaitForMorph(morph: morph, moved: out moved) is { } failed)
            {
                return failed;
            }
        }

        _hotVersion = version;
        foreach (string name in newDefined)
        {
            HotDefined.Add(item: name);
        }

        foreach ((string name, string type) in newSwappable)
        {
            HotSwappable[key: name] = type;
        }

        foreach ((string name, HotEntity entity) in nextEntities)
        {
            HotEntities[key: name] = entity;
        }

        foreach ((string type, HotLayout layout) in newLayouts)
        {
            HotLayouts[key: type] = layout;
            HotStores.TryAdd(key: type, value: StoreSymbol(irType: type));
        }

        foreach ((string type, string store) in newStores)
        {
            HotStores[key: type] = store;
        }

        foreach ((string name, string body) in newTypes)
        {
            HotTypes[key: name] = body;
        }

        replaced = swaps.Count;
        return null;
    }

    /// <summary>Adds an empty slot store (32 zero bytes) named <paramref name="name"/>.</summary>
    private static void AddStore(LLVMOpaqueModule* mod, string name)
    {
        LLVMOpaqueContext* ctx = LLVM.GetModuleContext(M: mod);
        LLVMOpaqueType* type = LLVM.ArrayType2(ElementType: LLVM.Int64TypeInContext(C: ctx), ElementCount: 4);
        byte[] bytes = Encoding.UTF8.GetBytes(s: name + "\0");
        fixed (byte* p = bytes)
        {
            LLVMOpaqueValue* store = LLVM.AddGlobal(M: mod, Ty: type, Name: (sbyte*)p);
            LLVM.SetInitializer(GlobalVar: store, ConstantVal: LLVM.ConstNull(Ty: type));
            LLVM.SetAlignment(V: store, Bytes: 16);
        }
    }

    /// <summary>Renames <paramref name="fn"/>'s body to <c>name.hrN</c> and puts a routine under its name that calls
    /// what the slot <c>name.hrslot</c> holds, which starts as that body. Every use of the routine in the module
    /// calls through the slot.</summary>
    private static void PutBehindSlot(LLVMOpaqueModule* mod, LLVMOpaqueValue* fn, string name, int version)
    {
        LLVMOpaqueContext* ctx = LLVM.GetModuleContext(M: mod);
        LLVMOpaqueType* type = LLVM.GlobalGetValueType(Global: fn);
        SetValueName(value: fn, name: $"{name}.hr{version}");
        LLVM.SetLinkage(Global: fn, Linkage: LLVMLinkage.LLVMExternalLinkage);
        LLVMOpaqueValue* forward = ReplaceWithDeclaration(mod: mod, fn: fn, name: name, deleteOld: false);

        LLVMOpaqueType* pointer = LLVM.PointerTypeInContext(C: ctx, AddressSpace: 0);
        LLVMOpaqueValue* slot;
        byte[] slotName = Encoding.UTF8.GetBytes(s: name + ".hrslot\0");
        fixed (byte* p = slotName)
        {
            slot = LLVM.AddGlobal(M: mod, Ty: pointer, Name: (sbyte*)p);
        }

        LLVM.SetInitializer(GlobalVar: slot, ConstantVal: fn);
        LLVM.SetLinkage(Global: slot, Linkage: LLVMLinkage.LLVMExternalLinkage);

        byte[] empty = [0];
        fixed (byte* e = empty)
        {
            LLVMOpaqueBuilder* b = LLVM.CreateBuilderInContext(C: ctx);
            LLVM.PositionBuilderAtEnd(Builder: b, Block: LLVM.AppendBasicBlockInContext(C: ctx, Fn: forward, Name: (sbyte*)e));
            LLVMOpaqueValue* target = LLVM.BuildLoad2(param0: b, Ty: pointer, PointerVal: slot, Name: (sbyte*)e);
            uint count = LLVM.CountParams(Fn: forward);
            var args = new LLVMOpaqueValue*[count];
            for (uint i = 0; i < count; i++)
            {
                args[i] = LLVM.GetParam(Fn: forward, Index: i);
            }

            LLVMOpaqueValue* call;
            fixed (LLVMOpaqueValue** a = args)
            {
                call = LLVM.BuildCall2(param0: b, param1: type, Fn: target, Args: a, NumArgs: count, Name: (sbyte*)e);
            }

            LLVM.SetInstructionCallConv(Instr: call, CC: LLVM.GetFunctionCallConv(Fn: fn));
            CopyAttributes(from: fn, count: count, to: call, callSite: true);
            if (LLVM.GetTypeKind(Ty: LLVM.GetReturnType(FunctionTy: type)) == LLVMTypeKind.LLVMVoidTypeKind)
            {
                LLVM.BuildRetVoid(param0: b);
            }
            else
            {
                LLVM.BuildRet(param0: b, V: call);
            }

            LLVM.DisposeBuilder(Builder: b);
        }
    }

    /// <summary>Adds a declaration named <paramref name="name"/> with <paramref name="fn"/>'s type, attributes and
    /// calling convention, and points every use of <paramref name="fn"/> at it.</summary>
    /// <param name="mod">The module both are in.</param>
    /// <param name="fn">The routine whose uses move to the declaration.</param>
    /// <param name="name">The declaration's name.</param>
    /// <param name="deleteOld">Whether <paramref name="fn"/> goes (it is renamed first so the name is free).</param>
    /// <returns>The declaration.</returns>
    private static LLVMOpaqueValue* ReplaceWithDeclaration(LLVMOpaqueModule* mod, LLVMOpaqueValue* fn, string name,
        bool deleteOld)
    {
        if (deleteOld)
        {
            SetValueName(value: fn, name: name + ".hrold");
        }

        LLVMOpaqueValue* declaration;
        byte[] bytes = Encoding.UTF8.GetBytes(s: name + "\0");
        fixed (byte* p = bytes)
        {
            declaration = LLVM.AddFunction(M: mod, Name: (sbyte*)p, FunctionTy: LLVM.GlobalGetValueType(Global: fn));
        }

        LLVM.SetFunctionCallConv(Fn: declaration, CC: LLVM.GetFunctionCallConv(Fn: fn));
        CopyAttributes(from: fn, count: LLVM.CountParams(Fn: fn), to: declaration, callSite: false);
        LLVM.ReplaceAllUsesWith(OldVal: fn, NewVal: declaration);
        if (deleteOld)
        {
            LLVM.DeleteFunction(Fn: fn);
        }

        return declaration;
    }

    /// <summary>Copies each return and parameter attribute of <paramref name="from"/> to a routine or a call (the ones
    /// that decide how arguments are passed, such as <c>sret</c> and <c>byval</c>, must match).</summary>
    private static void CopyAttributes(LLVMOpaqueValue* from, uint count, LLVMOpaqueValue* to, bool callSite)
    {
        for (uint index = 0; index <= count; index++)
        {
            var at = (LLVMAttributeIndex)index;
            uint n = LLVM.GetAttributeCountAtIndex(F: from, Idx: at);
            if (n == 0)
            {
                continue;
            }

            var attributes = new nint[n];
            fixed (nint* a = attributes)
            {
                LLVM.GetAttributesAtIndex(F: from, Idx: at, Attrs: (LLVMOpaqueAttributeRef**)a);
            }

            foreach (nint attribute in attributes)
            {
                if (callSite)
                {
                    LLVM.AddCallSiteAttribute(C: to, Idx: at, A: (LLVMOpaqueAttributeRef*)attribute);
                }
                else
                {
                    LLVM.AddAttributeAtIndex(F: to, Idx: at, A: (LLVMOpaqueAttributeRef*)attribute);
                }
            }
        }
    }

    /// <summary>Whether a routine was written in a project source file: its debug info names a file under the
    /// project folder. The program's own entry routine stays where it is.</summary>
    private static bool IsProjectRoutine(LLVMOpaqueValue* fn, string name)
    {
        if (name == "main")
        {
            return false;
        }

        LLVMOpaqueMetadata* subprogram = LLVM.GetSubprogram(Func: fn);
        if (subprogram == null)
        {
            return false;
        }

        LLVMOpaqueMetadata* file = LLVM.DIScopeGetFile(Scope: subprogram);
        if (file == null)
        {
            return false;
        }

        uint length;
        sbyte* directory = LLVM.DIFileGetDirectory(File: file, Len: &length);
        if (directory == null)
        {
            return false;
        }

        string folder = NormalizeDirectory(path: Encoding.UTF8.GetString(bytes: (byte*)directory, byteCount: (int)length));
        return folder.StartsWith(value: _hotRoot, comparisonType: OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal);
    }

    /// <summary>A type or routine as the program names it, without the emitter's marks (<c>%</c>, quotes, the kind
    /// prefix such as <c>Entity.</c> or <c>[member] </c>).</summary>
    private static string DisplayName(string irName)
    {
        string name = irName.TrimStart(trimChar: '%').Trim(trimChar: '"');
        if (name.StartsWith(value: '[') && name.IndexOf(value: "] ", comparisonType: StringComparison.Ordinal) is var close and > 0)
        {
            name = name[(close + 2)..];
        }

        foreach (string kind in (string[])["Entity.", "Record.", "Choice.", "Flags.", "Variant."])
        {
            if (name.StartsWith(value: kind, comparisonType: StringComparison.Ordinal))
            {
                return name[kind.Length..];
            }
        }

        return name;
    }

    private static string NormalizeDirectory(string path)
    {
        string forward = path.Replace(oldChar: '\\', newChar: '/');
        return forward.EndsWith(value: '/') ? forward : forward + "/";
    }

    /// <summary>The named types the IR defines (<c>%name = type { ... }</c>), with their bodies.</summary>
    private static IEnumerable<(string Name, string Body)> NamedTypes(string llvmIr)
    {
        foreach (string line in llvmIr.Split(separator: '\n'))
        {
            if (line.Length == 0 || line[index: 0] != '%')
            {
                continue;
            }

            int at = line.IndexOf(value: " = type ", comparisonType: StringComparison.Ordinal);
            if (at > 0)
            {
                yield return (line[..at], line[(at + 8)..].TrimEnd(trimChar: '\r'));
            }
        }
    }

    /// <summary>The routines the module defines, taken before any is changed.</summary>
    private static List<nint> DefinedFunctions(LLVMOpaqueModule* mod)
    {
        var functions = new List<nint>();
        for (LLVMOpaqueValue* fn = LLVM.GetFirstFunction(M: mod); fn != null; fn = LLVM.GetNextFunction(Fn: fn))
        {
            if (LLVM.IsDeclaration(Global: fn) == 0)
            {
                functions.Add(item: (nint)fn);
            }
        }

        return functions;
    }

    private static string ValueName(LLVMOpaqueValue* value)
    {
        nuint length;
        sbyte* name = LLVM.GetValueName2(Val: value, Length: &length);
        return Encoding.UTF8.GetString(bytes: (byte*)name, byteCount: (int)length);
    }

    private static void SetValueName(LLVMOpaqueValue* value, string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s: name);
        fixed (byte* p = bytes)
        {
            LLVM.SetValueName2(Val: value, Name: (sbyte*)p, NameLen: (nuint)bytes.Length);
        }
    }

    private static string TypeText(LLVMOpaqueType* type)
    {
        sbyte* text = LLVM.PrintTypeToString(Val: type);
        string result = new(value: text);
        LLVM.DisposeMessage(Message: text);
        return result;
    }

    private static ulong Lookup(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s: name + "\0");
        ulong address;
        fixed (byte* p = bytes)
        {
            CheckErr(err: LLVM.OrcLLJITLookup(J: _hotJit, Result: &address, Name: (sbyte*)p), what: $"lookup({name})");
        }

        return address;
    }

    /// <summary>Parses IR into a module of its own context.</summary>
    private static LLVMOpaqueModule* ParseModule(string llvmIr, string modName)
    {
        byte[] ir = Encoding.UTF8.GetBytes(s: llvmIr);
        byte[] nm = Encoding.ASCII.GetBytes(s: modName + "\0");
        LLVMOpaqueContext* ctx = LLVM.ContextCreate();
        LLVMOpaqueModule* mod;
        sbyte* parseErr;
        fixed (byte* irp = ir)
        fixed (byte* np = nm)
        {
            LLVMOpaqueMemoryBuffer* buf = LLVM.CreateMemoryBufferWithMemoryRangeCopy(InputData: (sbyte*)irp,
                InputDataLength: (nuint)ir.Length, BufferName: (sbyte*)np);
            if (LLVM.ParseIRInContext(ContextRef: ctx, MemBuf: buf, OutM: &mod, OutMessage: &parseErr) != 0)
            {
                string m = parseErr != null ? new string(value: parseErr) : "unknown parse error";
                throw new InvalidOperationException(message: $"JIT IR parse failed ({modName}): {m}");
            }
        }

        return mod;
    }

    private static LLVMOrcOpaqueThreadSafeModule* ToThreadSafeModule(LLVMOpaqueModule* mod)
    {
        LeaveDataLayoutToJit(mod: mod);
        CompileWithoutOptimizing(mod: mod);
        return LLVM.OrcCreateNewThreadSafeModule(M: mod, TSCtx: _fromCtx(LLVM.GetModuleContext(M: mod)));
    }
}
