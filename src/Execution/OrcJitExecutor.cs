using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LLVMSharp.Interop;

namespace Builder.Execution;

/// <summary>
/// In-process ORC LLJIT executor: JITs a full Revare LLVM-IR module at -O0 and calls its
/// <c>@main(argc, argv)</c> directly, skipping the opt/clang/lld subprocess chain, the on-disk exe, and
/// the process spawn that <see cref="Program.BuildAndRun"/>'s AOT path pays. This is Stage 2b of the
/// dev-loop-speed work — paired with the warm-compile daemon (which removes the ~5 s stdlib SA), it takes
/// the edit→run loop toward the sub-250 ms goal.
///
/// The emitted <c>@main</c> is self-contained: it calls <c>ig_runtime_init()</c>, sets trace mode, runs
/// <c>start()</c>, and returns 0 — so calling it directly does full runtime initialization exactly as the
/// AOT entry point would. The JIT runs IN THIS PROCESS, so the program's stdout/stderr/stdin are the
/// caller's own streams (no forwarding) and a program crash (RV fails loudly by aborting) surfaces as this
/// process's crash — identical to running the AOT exe. That is why JIT-and-run happens client-side, never
/// in the daemon (whose stdio the user can't see).
///
/// The LLVMSharp bindings and the loaded libLLVM come from the same LLVM release (the libLLVM.runtime
/// package for the host). <c>LLVMOrcCreateNewThreadSafeContextFromLLVMContext</c> is still resolved by hand
/// from the loaded module handle, which works whether or not the bindings declare it.
/// (Proven end-to-end first by tests/Perf/OrcJitSpike.cs, incl. ig_* runtime-symbol resolution.)
/// </summary>
#pragma warning disable S6640 // unsafe is required for LLVM ORC function-pointer interop (delegate* unmanaged[Cdecl])
internal static unsafe partial class OrcJitExecutor
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>The native runtime's file, searched by path as well, because on Linux and macOS a library
    /// loaded by the .NET host is not visible to a process-wide symbol search.</summary>
    private static string? _runtimePath;

    // Error-context label for the OrcCreateLLJIT C-API call (passed to CheckErr).
    private const string OrcCreateLljitWhat = "OrcCreateLLJIT";

    /// <summary>Ingrid's object as the warm daemon found it for this run (see
    /// <see cref="Builder.IngridLapila.WatchedObjectPath"/>). The daemon watches the library's sources, so a client
    /// that got this path skips checking every source itself. Null without a daemon, and then the JIT checks.</summary>
    internal static string? DaemonIngridObjectPath { get; set; }

    // --- Fully-lazy on-demand materialization (resident-JIT incremental (B), M2a) ---
    // Set for the duration of one JitAndRunLazy call. The ORC custom definition generator fires (under the
    // ExecutionSession lock) with the batch of unresolved RV symbols a materialization needs; the callback
    // codegens each one's external-linkage one-routine module on demand and adds it, so ONLY what @main
    // transitively reaches AT RUNTIME is ever emitted + JIT-compiled — no caller-side closure walk.
    private static Func<string, string?>? _lazyMaterialize;
    private static LLVMOrcOpaqueLLJIT* _lazyJit;
    // The JIT's global prefix ('_' on Mach-O, 0 on ELF and x86-64 COFF). ORC asks the generator for MANGLED names,
    // and the materialize delegate knows a routine by its IR name, so the callback strips it first.
    private static sbyte _lazyGlobalPrefix;
    private static readonly HashSet<string> _lazyDone = new(comparer: StringComparer.Ordinal);

    // LLVM 21 replaced LLVMOrcThreadSafeContextGetContext with this; LLVMSharp 20 doesn't bind it, so we
    // resolve it from our own libLLVM handle and call it through a function pointer.
    private static delegate* unmanaged[Cdecl]<LLVMOpaqueContext*, LLVMOrcOpaqueThreadSafeContext*>
        _fromCtx;

    /// <summary>Whether a JIT run is even possible in this layout (libLLVM + runtime DLL locatable).
    /// A false lets the caller fall back to the AOT build path with a clear message.</summary>
    public static bool TryInitialize(out string? error)
    {
        lock (InitLock)
        {
            if (_initialized)
            {
                error = null;
                return true;
            }

            try
            {
                string dir = BuilderLocation.Directory;

                // libLLVM: the LLVM-C library from the libLLVM.runtime.<rid> package, the same version as the
                // LLVMSharp bindings. The runtime resolves it from runtimes/<rid>/native through the deps file,
                // so the build never depends on an LLVM installed on the machine. The Windows package names the
                // file LLVM-C.dll (the name LLVMSharp's own resolver loads there), the others libLLVM.
                string llvmSrc = OperatingSystem.IsWindows() ? "LLVM-C" : "libLLVM";
                if (!NativeLibrary.TryLoad(libraryName: llvmSrc,
                        assembly: typeof(OrcJitExecutor).Assembly,
                        searchPath: null,
                        handle: out nint llvmHandle) &&
                    !TryLoadSystemLlvm(handle: out llvmHandle))
                {
                    error = $"{llvmSrc} could not be loaded from next to the builder (the libLLVM.runtime package " +
                            $"for this platform){LoadFailureDetail(libraryName: llvmSrc)}.";
                    return false;
                }
                if (!NativeLibrary.TryGetExport(handle: llvmHandle,
                        name: "LLVMOrcCreateNewThreadSafeContextFromLLVMContext",
                        address: out nint fromCtxPtr))
                {
                    error =
                        $"libLLVM at '{llvmSrc}' is missing LLVMOrcCreateNewThreadSafeContextFromLLVMContext.";
                    return false;
                }

                _fromCtx =
                    (delegate* unmanaged[Cdecl]<LLVMOpaqueContext*, LLVMOrcOpaqueThreadSafeContext*
                        >)fromCtxPtr;

                // Load the native runtime so its ig_* exports are visible to ORC's process-wide symbol
                // search (this is what lets JIT'd RV code link against ig_console_show, the scheduler, …).
                // The handle is intentionally not stored: the library stays loaded for the process lifetime
                // by virtue of NativeLibrary.Load, so no explicit reference is needed.
                string rtName = OperatingSystem.IsWindows() ? "revare_runtime.dll"
                    : OperatingSystem.IsMacOS() ? "librevare_runtime.dylib"
                    : "librevare_runtime.so";
                string rtPath = Path.Combine(path1: dir, path2: rtName);
                _runtimePath = File.Exists(path: rtPath) ? rtPath : null;
                _ = NativeLibrary.Load(libraryPath: _runtimePath ?? "revare_runtime");

                LLVM.InitializeNativeTarget();
                LLVM.InitializeNativeAsmPrinter();
                // Ingrid's library has inline assembly (the hardware word division), which the JIT's object
                // streamer can only lower with the target's assembly parser.
                LLVM.InitializeNativeAsmParser();

                _initialized = true;
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// On Linux, the system's libLLVM of the version the bindings are for (<c>libLLVM.so.22.1</c>, from LLVM's own
    /// packages), loaded when the packaged one can't be: the packaged library is linked against the shared libraries of
    /// one distribution release (<c>libxml2.so.2</c>), which a later release no longer ships. The bindings then resolve
    /// to the same library.
    /// </summary>
    private static bool TryLoadSystemLlvm(out nint handle)
    {
        handle = 0;
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        Version version = typeof(LLVM).Assembly.GetName().Version ?? new Version(major: 22, minor: 1);
        string soname = $"libLLVM.so.{version.Major}.{version.Minor}";
        foreach (string candidate in new[] { soname, $"/usr/lib/llvm-{version.Major}/lib/{soname}" })
        {
            if (NativeLibrary.TryLoad(libraryPath: candidate, handle: out handle))
            {
                nint found = handle;
                System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
                    name.StartsWith(value: "libLLVM", comparisonType: StringComparison.Ordinal) ? found : 0;
                return true;
            }
        }

        return false;
    }

    /// <summary>The loader's own reason a library failed to load (on macOS and Linux the dlopen message, which names a
    /// missing dependency), as ": reason", or empty when there is none to add.</summary>
    private static string LoadFailureDetail(string libraryName)
    {
        try
        {
            NativeLibrary.Free(handle: NativeLibrary.Load(libraryName: libraryName,
                assembly: typeof(OrcJitExecutor).Assembly,
                searchPath: null));
            return "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            return ": " + ex.Message.ReplaceLineEndings(replacementText: " ");
        }
    }

    /// <summary>
    /// JITs <paramref name="llvmIr"/> and calls its <c>@main</c> with the given program arguments (argv[0]
    /// is <paramref name="programName"/>). Returns the program's exit code. The JIT and code stay mapped
    /// for the life of the process — RV's runtime spawns scheduler threads that may outlive <c>main</c>'s
    /// return, so we deliberately do NOT tear the JIT down (the process exit that follows a one-shot run
    /// reclaims everything, exactly as the AOT exe's process exit does).
    /// </summary>
    public static int JitAndRun(string llvmIr, string programName, string[] programArgs)
    {
        if (!TryInitialize(error: out string? error))
        {
            throw new InvalidOperationException(message: $"ORC JIT unavailable: {error}");
        }

        byte[] ir = Encoding.ASCII.GetBytes(s: llvmIr);
        byte[] modName = Encoding.ASCII.GetBytes(s: "anv_jit\0");

        LLVMOpaqueContext* ctx = LLVM.ContextCreate();
        LLVMOpaqueModule* mod;
        sbyte* parseErr;
        fixed (byte* irp = ir)
        fixed (byte* np = modName)
        {
            LLVMOpaqueMemoryBuffer* buf = LLVM.CreateMemoryBufferWithMemoryRangeCopy(
                InputData: (sbyte*)irp,
                InputDataLength: (nuint)ir.Length,
                BufferName: (sbyte*)np);
            int rc = LLVM.ParseIRInContext(ContextRef: ctx,
                MemBuf: buf,
                OutM: &mod,
                OutMessage: &parseErr);
            if (rc != 0)
            {
                string m = parseErr != null
                    ? new string(value: parseErr)
                    : "unknown parse error";
                throw new InvalidOperationException(message: $"JIT IR parse failed: {m}");
            }
        }

        LeaveDataLayoutToJit(mod: mod);
        CompileWithoutOptimizing(mod: mod);
        LLVMOrcOpaqueThreadSafeContext* tsCtx = _fromCtx(ctx);
        LLVMOrcOpaqueThreadSafeModule* tsm =
            LLVM.OrcCreateNewThreadSafeModule(M: mod, TSCtx: tsCtx);

        LLVMOrcOpaqueLLJITBuilder* builder = LLVM.OrcCreateLLJITBuilder();
        // Windows: link each object into ONE contiguous slab so SEH-unwind IMAGE_REL_AMD64_ADDR32NB
        // relocations resolve (default SectionMemoryManager lays sections out unordered → intermittent
        // "relocation requires an ordered section layout" crash). No-op elsewhere.
        bool traceJit = Builder.Diagnostics.DiagnosticFlags.JitTrace;

        void JitStage(string s)
        {
            if (traceJit)
            {
                Console.Error.WriteLine(value: $"[jit-stage] {s}");
                Console.Error.Flush();
            }
        }

        JitStage(s: "IR parsed, builder created");
        if (OperatingSystem.IsWindows())
        {
            OrcContiguousMemoryManager.InstallOn(builder: builder);
            JitStage(s: "contiguous MM installed on builder");
        }

        LLVMOrcOpaqueLLJIT* jit;
        jit = CreateLljit(builder: builder);
        JitStage(s: "LLJIT created");

        LLVMOrcOpaqueJITDylib* dylib = AddProcessSearchGenerator(jit: jit);
        AddIngridLapila(jit: jit, dylib: dylib);

        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: jit, JD: dylib, TSM: tsm),
            what: "OrcLLJITAddLLVMIRModule");
        JitStage(s: "IR module added");

        ulong addr = ResolveMain(jit: jit);
        JitStage(s: $"main resolved @ 0x{addr:X} — calling");

        return InvokeMain(addr: addr, programName: programName, programArgs: programArgs);
    }

    /// <summary>Adds Ingrid's Lapila library (see <see cref="Builder.IngridLapila"/>) to the dylib: its routines are
    /// not in the runtime DLL, so the process-search generator can't find them. It goes in as the object compiled once
    /// from the library's IR, so a run doesn't parse and compile the whole library: the object is linked only when the
    /// program reaches one of its symbols. Without an object (no clang to compile it) the JIT compiles the IR. The
    /// object's constant-pool symbols were made local when it was compiled, so it is loaded as it is.</summary>
    private static void AddIngridLapila(LLVMOrcOpaqueLLJIT* jit, LLVMOrcOpaqueJITDylib* dylib)
    {
        if ((DaemonIngridObjectPath ?? Builder.IngridLapila.ObjectPath(exeDir: AppContext.BaseDirectory)) is
            { } objectPath)
        {
            AddObjectFile(jit: jit, dylib: dylib, objectPath: objectPath, what: "ingrid", localize: false);
            return;
        }

        string ir = File.ReadAllText(path: Builder.IngridLapila.IrPath(exeDir: AppContext.BaseDirectory));
        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: jit, JD: dylib, TSM: ParseToTsm(llvmIr: ir, modName: "ingrid")),
            what: "AddLLVMIRModule(ingrid)");
    }

    /// <summary>
    /// Makes the JIT compile the module the way a debug build wants: every routine it defines is marked
    /// <c>optnone noinline</c>, so code generation takes the fast instruction selector and skips its optimizing passes
    /// for it, and a module compiles in a fraction of the time. A program run by the JIT runs once after each edit.
    /// The JIT's own target machine stays the one it detects for the host: that one keeps emulated TLS (the Ingrid
    /// object and the base object are compiled with <c>-femulated-tls</c>, and on Windows native TLS would ask for
    /// <c>_tls_index</c>) and the init-array constructors, which a target machine made by hand does not.
    /// A routine marked <c>alwaysinline</c>, <c>optsize</c> or <c>minsize</c> keeps its attributes (they cannot go
    /// with <c>optnone</c>).
    /// </summary>
    private static void CompileWithoutOptimizing(LLVMOpaqueModule* mod)
    {
        LLVMOpaqueContext* ctx = LLVM.GetModuleContext(M: mod);
        uint optNone = AttributeKind(name: "optnone");
        uint noInline = AttributeKind(name: "noinline");
        uint[] incompatible = [AttributeKind(name: "alwaysinline"), AttributeKind(name: "optsize"), AttributeKind(name: "minsize")];
        const LLVMAttributeIndex functionIndex = LLVMAttributeIndex.LLVMAttributeFunctionIndex;
        for (LLVMOpaqueValue* fn = LLVM.GetFirstFunction(M: mod); fn != null; fn = LLVM.GetNextFunction(Fn: fn))
        {
            if (LLVM.IsDeclaration(Global: fn) != 0 ||
                LLVM.GetEnumAttributeAtIndex(F: fn, Idx: functionIndex, KindID: optNone) != null ||
                incompatible.Any(predicate: kind => LLVM.GetEnumAttributeAtIndex(F: fn, Idx: functionIndex, KindID: kind) != null))
            {
                continue;
            }

            LLVM.AddAttributeAtIndex(F: fn, Idx: functionIndex, A: LLVM.CreateEnumAttribute(C: ctx, KindID: noInline, Val: 0));
            LLVM.AddAttributeAtIndex(F: fn, Idx: functionIndex, A: LLVM.CreateEnumAttribute(C: ctx, KindID: optNone, Val: 0));
        }
    }

    /// <summary>The kind number LLVM gives the attribute named <paramref name="name"/>.</summary>
    private static uint AttributeKind(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(s: name);
        fixed (byte* p = bytes)
        {
            return LLVM.GetEnumAttributeKindForName(Name: (sbyte*)p, SLen: (nuint)bytes.Length);
        }
    }

    /// <summary>Creates the LLJIT the builder describes. On Windows every object it compiles has its constant-pool
    /// symbols made local before it is linked (see <see cref="OrcCoffConstantPools"/>).</summary>
    private static LLVMOrcOpaqueLLJIT* CreateLljit(LLVMOrcOpaqueLLJITBuilder* builder)
    {
        LLVMOrcOpaqueLLJIT* jit;
        CheckErr(err: LLVM.OrcCreateLLJIT(Result: &jit, Builder: builder), what: OrcCreateLljitWhat);
        if (OperatingSystem.IsWindows())
        {
            OrcCoffConstantPools.InstallOn(jit: jit);
        }

        return jit;
    }

    /// <summary>Adds the process-search generator to the JIT's main dylib and returns that dylib. The
    /// generator resolves any symbol already loaded in the process, including the ig_* runtime exports
    /// (revare_runtime.dll is loaded in TryInitialize).</summary>
    private static LLVMOrcOpaqueJITDylib* AddProcessSearchGenerator(LLVMOrcOpaqueLLJIT* jit)
    {
        LLVMOrcOpaqueJITDylib* dylib = LLVM.OrcLLJITGetMainJITDylib(J: jit);
        sbyte prefix = LLVM.OrcLLJITGetGlobalPrefix(J: jit);
        // The C runtime first, on Windows: the runtime library allocates through the Universal CRT, and a process that
        // also has msvcrt.dll loaded (a GPU driver, ole32 through SDL) could resolve `free` there, which then frees
        // memory of another heap (a crash in RtlFreeHeap). Generators are asked in the order they were added.
        if (OperatingSystem.IsWindows())
        {
            AddPathGenerator(dylib: dylib, prefix: prefix, path: "ucrtbase.dll", required: false);
        }

        LLVMOrcOpaqueDefinitionGenerator* gen;
        CheckErr(err: LLVM.OrcCreateDynamicLibrarySearchGeneratorForProcess(Result: &gen,
                GlobalPrefx: prefix,
                Filter: null,
                FilterCtx: null),
            what: "GeneratorForProcess");
        LLVM.OrcJITDylibAddGenerator(JD: dylib, DG: gen);
        if (_runtimePath != null && !OperatingSystem.IsWindows())
        {
            AddPathGenerator(dylib: dylib, prefix: prefix, path: _runtimePath, required: true);
        }

        // Compiler support routines the emitted code calls (__floattidf and the other 128-bit conversions). A managed
        // builder gets them from the libgcc_s that the .NET host process already has loaded. A NativeAOT builder links
        // no libgcc_s, so the JIT is pointed at it.
        if (OperatingSystem.IsLinux())
        {
            AddPathGenerator(dylib: dylib, prefix: prefix, path: "libgcc_s.so.1", required: false);
        }

        return dylib;
    }

    /// <summary>Lets the JIT resolve symbols from the shared library at <paramref name="path"/>. A library that is not
    /// required and cannot be opened is skipped.</summary>
    private static void AddPathGenerator(LLVMOrcOpaqueJITDylib* dylib, sbyte prefix, string path, bool required)
    {
        LLVMOrcOpaqueDefinitionGenerator* generator;
        byte[] pathBytes = System.Text.Encoding.UTF8.GetBytes(s: path + "\0");
        fixed (byte* pathPtr = pathBytes)
        {
            if (!required)
            {
                // dlopen the name first: the generator would raise an error for a library that is not there.
                if (!NativeLibrary.TryLoad(libraryPath: path, handle: out _))
                {
                    return;
                }
            }

            CheckErr(err: LLVM.OrcCreateDynamicLibrarySearchGeneratorForPath(Result: &generator,
                    FileName: (sbyte*)pathPtr,
                    GlobalPrefix: prefix,
                    Filter: null,
                    FilterCtx: null),
                what: "GeneratorForPath");
        }

        LLVM.OrcJITDylibAddGenerator(JD: dylib, DG: generator);
    }

    /// <summary>Resolves <c>@main</c> in the JIT and returns its address (throwing if unresolved).</summary>
    private static ulong ResolveMain(LLVMOrcOpaqueLLJIT* jit)
    {
        byte[] mainName = Encoding.ASCII.GetBytes(s: "main\0");
        ulong addr;
        fixed (byte* sp = mainName)
        {
            CheckErr(err: LLVM.OrcLLJITLookup(J: jit, Result: &addr, Name: (sbyte*)sp),
                what: "OrcLLJITLookup(main)");
        }

        if (addr == 0)
        {
            throw new InvalidOperationException(message: "JIT could not resolve @main.");
        }

        return addr;
    }

    /// <summary>Builds a C argv (argv[0] = program name, then the program args, NULL-terminated) and calls
    /// the JIT'd <c>@main</c> at <paramref name="addr"/>, returning its exit code.</summary>
    private static int InvokeMain(ulong addr, string programName, string[] programArgs)
    {
        // Build a C argv: argv[0] = program name, then the program args, NULL-terminated (argv[argc]).
        string[] args = new string[programArgs.Length + 1];
        args[0] = programName;
        Array.Copy(sourceArray: programArgs,
            sourceIndex: 0,
            destinationArray: args,
            destinationIndex: 1,
            length: programArgs.Length);
        int argc = args.Length;

        byte** argv = (byte**)Marshal.AllocHGlobal(cb: (argc + 1) * sizeof(nint));
        try
        {
            for (int i = 0; i < argc; i++)
            {
                argv[i] = (byte*)Marshal.StringToHGlobalAnsi(s: args[i]);
            }

            argv[argc] = null;

            var fn = (delegate* unmanaged[Cdecl]<int, byte**, int>)addr;
            return fn(argc, argv);
        }
        finally
        {
            for (int i = 0; i < argc; i++)
            {
                if (argv[i] != null)
                {
                    Marshal.FreeHGlobal(hglobal: (nint)argv[i]);
                }
            }

            Marshal.FreeHGlobal(hglobal: (nint)argv);
        }
    }

    private static void CheckErr(LLVMOpaqueError* err, string what)
    {
        if (err != null)
        {
            sbyte* msg = LLVM.GetErrorMessage(Err: err);
            string m = msg != null
                ? new string(value: msg)
                : "<null>";
            throw new InvalidOperationException(message: $"{what} failed: {m}");
        }
    }

    /// <summary>
    /// Parses one LLVM-IR string into a fresh context and wraps it in an ORC ThreadSafeModule. Each module
    /// gets its OWN context (cross-module symbol resolution in ORC is by name within the dylib, independent
    /// of context), so a base and a delta module can be added to the same dylib safely.
    /// </summary>
    private static LLVMOrcOpaqueThreadSafeModule* ParseToTsm(string llvmIr, string modName)
    {
        byte[] ir = Encoding.ASCII.GetBytes(s: llvmIr);
        byte[] nm = Encoding.ASCII.GetBytes(s: modName + "\0");
        LLVMOpaqueContext* ctx = LLVM.ContextCreate();
        LLVMOpaqueModule* mod;
        sbyte* parseErr;
        fixed (byte* irp = ir)
        fixed (byte* np = nm)
        {
            LLVMOpaqueMemoryBuffer* buf = LLVM.CreateMemoryBufferWithMemoryRangeCopy(
                InputData: (sbyte*)irp,
                InputDataLength: (nuint)ir.Length,
                BufferName: (sbyte*)np);
            int rc = LLVM.ParseIRInContext(ContextRef: ctx,
                MemBuf: buf,
                OutM: &mod,
                OutMessage: &parseErr);
            if (rc != 0)
            {
                string m = parseErr != null
                    ? new string(value: parseErr)
                    : "unknown parse error";
                throw new InvalidOperationException(
                    message: $"JIT IR parse failed ({modName}): {m}");
            }
        }

        LeaveDataLayoutToJit(mod: mod);
        CompileWithoutOptimizing(mod: mod);
        LLVMOrcOpaqueThreadSafeContext* tsCtx = _fromCtx(ctx);
        return LLVM.OrcCreateNewThreadSafeModule(M: mod, TSCtx: tsCtx);
    }

    /// <summary>Clears the data layout the emitter wrote into a parsed module, so the LLJIT gives it its own when the
    /// module is added. The emitter's layout is a fixed string per target, and the LLVM the JIT runs on may describe
    /// the same target with a newer one (LLVM 22's aarch64-apple-darwin adds address spaces and <c>Fn32</c>): LLJIT
    /// refuses a module whose layout differs from its own, and fills in one that has none.</summary>
    private static void LeaveDataLayoutToJit(LLVMOpaqueModule* mod)
    {
        sbyte empty = 0;
        LLVM.SetDataLayout(M: mod, DataLayoutStr: &empty);
    }

    /// <summary>Resolves <c>@main</c> in the JIT and calls it with a C argv; returns its exit code.</summary>
    private static int RunMain(LLVMOrcOpaqueLLJIT* jit, string programName, string[] programArgs)
    {
        bool traceJit = Builder.Diagnostics.DiagnosticFlags.JitTrace;
        var clk = System.Diagnostics.Stopwatch.StartNew();
        ulong addr = ResolveMain(jit: jit);
        if (traceJit)
        {
            Console.Error.WriteLine(
                value: $"[jit-stage] {clk.ElapsedMilliseconds} ms — main resolved (delta compiled + base linked)");
            Console.Error.Flush();
            clk.Restart();
        }

        int rc = InvokeMain(addr: addr, programName: programName, programArgs: programArgs);
        if (traceJit)
        {
            Console.Error.WriteLine(value: $"[jit-stage] {clk.ElapsedMilliseconds} ms — main executed");
            Console.Error.Flush();
        }

        return rc;
    }

    /// <summary>
    /// Resident-JIT base/delta split, DISK-OBJECT base (Step 2): loads a PRECOMPILED base object file (the
    /// stdlib closure AOT-compiled once by <see cref="BaseObjectCache"/>) into the dylib — NOT JIT-compiled,
    /// just relocated+linked — then JITs ONLY the small per-run <paramref name="deltaIr"/> (user code +
    /// non-resident instantiations), whose extern <c>declare</c>s for base symbols resolve to the object's
    /// defines. The ~MB stdlib base is compiled once to a cached <c>.o</c>, and each dev-loop run only JITs the
    /// delta.
    /// Single dylib, disposable client (option 3): no cross-dylib link order or ResourceTracker teardown.
    /// Returns the program exit code.
    /// </summary>
    public static int JitAndRunSplitWithBaseObject(string baseObjectPath, string deltaIr,
        string programName, string[] programArgs, IReadOnlyList<string>? layerObjectPaths = null)
    {
        if (!TryInitialize(error: out string? error))
        {
            throw new InvalidOperationException(message: $"ORC JIT unavailable: {error}");
        }

        bool traceJit = Builder.Diagnostics.DiagnosticFlags.JitTrace;
        var jitClk = System.Diagnostics.Stopwatch.StartNew();

        void JitStage(string s)
        {
            if (traceJit)
            {
                Console.Error.WriteLine(value: $"[jit-stage] {jitClk.ElapsedMilliseconds} ms — {s}");
                Console.Error.Flush();
            }
        }

        LLVMOrcOpaqueThreadSafeModule* tsmDelta = ParseToTsm(llvmIr: deltaIr, modName: "anv_delta");
        JitStage(s: "delta IR parsed");

        LLVMOrcOpaqueLLJITBuilder* builder = LLVM.OrcCreateLLJITBuilder();
        if (OperatingSystem.IsWindows())
        {
            OrcContiguousMemoryManager.InstallOn(builder: builder);
        }

        LLVMOrcOpaqueLLJIT* jit;
        jit = CreateLljit(builder: builder);
        LLVMOrcOpaqueJITDylib* dylib = AddProcessSearchGenerator(jit: jit);
        if (SharedLibrariesFor(baseObjectPath: baseObjectPath, layerObjectPaths: layerObjectPaths) is { } libraries)
        {
            // The system loader maps them, and the process search above finds their symbols.
            LoadRuntimeGlobally();
            foreach (string library in libraries)
            {
                LoadSharedLibraryGlobally(path: library);
            }
        }
        else
        {
            AddIngridLapila(jit: jit, dylib: dylib);

            // Load the precompiled stdlib base object — linked into the dylib, NOT JIT-compiled.
            AddObjectFile(jit: jit, dylib: dylib, objectPath: baseObjectPath);
            // The daemon's resident layers: stdlib routines earlier builds needed beyond the base, AOT'd the
            // same way, so the delta extern-declares them too.
            foreach (string layerObjectPath in layerObjectPaths ?? [])
            {
                AddObjectFile(jit: jit, dylib: dylib, objectPath: layerObjectPath);
            }
        }

        JitStage(s: "base object loaded");

        // JIT ONLY the delta; its extern declares for base symbols resolve to the object's defines.
        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: jit, JD: dylib, TSM: tsmDelta),
            what: "AddLLVMIRModule(delta)");
        JitStage(s: "delta module added — resolving main");

        return RunMain(jit: jit, programName: programName, programArgs: programArgs);
    }

    /// <summary>
    /// The shared libraries made from the base, the layers and Ingrid's object (see
    /// <see cref="Builder.NativeToolchain.LinkJitSharedLibrary"/>), in the order they are loaded, or null when the JIT
    /// links the objects instead (another system, or a library missing or older than its object). The order lets every
    /// library's data references resolve while it is loaded: Ingrid reads the trace tables the base defines.
    /// </summary>
    private static List<string>? SharedLibrariesFor(string baseObjectPath, IReadOnlyList<string>? layerObjectPaths)
    {
        if (!Builder.NativeToolchain.JitLoadsSharedLibraries ||
            (DaemonIngridObjectPath ?? Builder.IngridLapila.ObjectPath(exeDir: AppContext.BaseDirectory)) is not
            { } ingridObjectPath)
        {
            return null;
        }

        var libraries = new List<string>();
        foreach (string objectPath in (IEnumerable<string>)[baseObjectPath, .. layerObjectPaths ?? [], ingridObjectPath])
        {
            string library = Builder.NativeToolchain.JitSharedLibraryPath(objFile: objectPath);
            if (!File.Exists(path: library) ||
                File.GetLastWriteTimeUtc(path: library) < File.GetLastWriteTimeUtc(path: objectPath))
            {
                return null;
            }

            libraries.Add(item: library);
        }

        return libraries;
    }

    private const int RtldLazy = 0x1;
    private const int RtldNoload = 0x4;
    private const int RtldGlobal = 0x100;

    [DllImport(dllName: "libc.so.6", EntryPoint = "dlopen")]
    private static extern nint DlOpen(string file, int mode);

    [DllImport(dllName: "libc.so.6", EntryPoint = "dlerror")]
    private static extern nint DlError();

    /// <summary>Puts the runtime library, which .NET loaded for this process only, in the global scope, where the
    /// shared libraries loaded next look up the runtime routines they call.</summary>
    private static void LoadRuntimeGlobally()
    {
        if (_runtimePath != null && DlOpen(file: _runtimePath, mode: RtldLazy | RtldNoload | RtldGlobal) == 0)
        {
            throw new InvalidOperationException(
                message: $"dlopen({_runtimePath}): {Marshal.PtrToStringUTF8(ptr: DlError())}");
        }
    }

    /// <summary>Loads a shared library into the global scope. Its routines are bound when first called.</summary>
    private static void LoadSharedLibraryGlobally(string path)
    {
        if (DlOpen(file: path, mode: RtldLazy | RtldGlobal) == 0)
        {
            throw new InvalidOperationException(message: $"dlopen({path}): {Marshal.PtrToStringUTF8(ptr: DlError())}");
        }
    }

    /// <summary>Loads a native object file from disk into the given JITDylib (relocated + linked, not
    /// compiled). ORC takes ownership of the memory buffer (a COPY of the file bytes). <paramref name="what"/> names
    /// the object in the buffer and in an error. <paramref name="localize"/> is false for an object whose constant-pool
    /// symbols were already made local when it was written.</summary>
    private static void AddObjectFile(LLVMOrcOpaqueLLJIT* jit, LLVMOrcOpaqueJITDylib* dylib,
        string objectPath, string what = "base", bool localize = true)
    {
        byte[] obj = File.ReadAllBytes(path: objectPath);
        // Before ORC reads the object's symbols: a constant-pool symbol it lists would be a weak definition of the
        // dylib, which another object's copy of the same constant collides with.
        if (localize && OperatingSystem.IsWindows())
        {
            OrcCoffConstantPools.Localize(obj: obj);
        }

        // A symbol in an empty section would resolve to address 0 (see OrcCoffEmptySections). Every object, also
        // Ingrid's, whose constant pools were made local when it was compiled.
        if (OperatingSystem.IsWindows())
        {
            OrcCoffEmptySections.Grow(obj: obj);
        }

        byte[] nm = Encoding.ASCII.GetBytes(s: $"anv_{what}_obj\0");
        LLVMOpaqueMemoryBuffer* buf;
        fixed (byte* objp = obj)
        fixed (byte* np = nm)
        {
            buf = LLVM.CreateMemoryBufferWithMemoryRangeCopy(InputData: (sbyte*)objp,
                InputDataLength: (nuint)obj.Length,
                BufferName: (sbyte*)np);
        }

        CheckErr(err: LLVM.OrcLLJITAddObjectFile(J: jit, JD: dylib, ObjBuffer: buf),
            what: $"OrcLLJITAddObjectFile({what})");
    }

    /// <summary>
    /// Resident-JIT incremental (B) FULLY-LAZY on-demand materialization (M2a). JITs <paramref name="mainIr"/>
    /// (@main + user routines + shared runtime globals; every stdlib callee an extern <c>declare</c>) and
    /// attaches an ORC custom definition generator: when a materialization needs an unresolved RV symbol,
    /// <paramref name="materialize"/> is called with that symbol's IR name (ORC's name without the global prefix)
    /// and returns its external-linkage one-routine IR module (or null → defer to the process-search generator for <c>ig_*</c>
    /// runtime symbols). Codegen happens strictly on demand as ORC resolves each symbol — only what <c>@main</c>
    /// transitively reaches at run time is emitted, with NO caller-side closure walk (that was M1b's
    /// <c>JitAndRunModules</c>). The materialize output MUST use external linkage
    /// (<c>LlvmEmitterOptions.ForExternalJitModule</c>) or sibling modules can't see the define.
    /// </summary>
    public static int JitAndRunLazy(string mainIr, Func<string, string?> materialize,
        string programName, string[] programArgs)
    {
        if (!TryInitialize(error: out string? error))
        {
            throw new InvalidOperationException(message: $"ORC JIT unavailable: {error}");
        }

        _lazyMaterialize = materialize;
        _lazyDone.Clear();

        LLVMOrcOpaqueThreadSafeModule* tsmMain = ParseToTsm(llvmIr: mainIr, modName: "anv_main");

        LLVMOrcOpaqueLLJITBuilder* builder = LLVM.OrcCreateLLJITBuilder();
        if (OperatingSystem.IsWindows())
        {
            OrcContiguousMemoryManager.InstallOn(builder: builder);
        }

        LLVMOrcOpaqueLLJIT* jit;
        jit = CreateLljit(builder: builder);
        _lazyJit = jit;
        _lazyGlobalPrefix = LLVM.OrcLLJITGetGlobalPrefix(J: jit);
        LLVMOrcOpaqueJITDylib* dylib = AddProcessSearchGenerator(jit: jit);
        AddIngridLapila(jit: jit, dylib: dylib);

        // Attach the on-demand generator BEFORE adding main, so main's unresolved stdlib callees route to it.
        // LLVMSharp 20 binds F as a raw `delegate* unmanaged[Cdecl]` fn-ptr (not the managed delegate type),
        // so the callback is an [UnmanagedCallersOnly] static whose address we take with `&`.
        delegate* unmanaged[Cdecl]<LLVMOrcOpaqueDefinitionGenerator*, void*,
            LLVMOrcOpaqueLookupState**, LLVMOrcLookupKind, LLVMOrcOpaqueJITDylib*,
            LLVMOrcJITDylibLookupFlags, LLVMOrcCLookupSetElement*, nuint, LLVMOpaqueError*> cb =
            &LazyGeneratorCallback;
        LLVMOrcOpaqueDefinitionGenerator* gen =
            LLVM.OrcCreateCustomCAPIDefinitionGenerator(F: cb, Ctx: null, Dispose: null);
        LLVM.OrcJITDylibAddGenerator(JD: dylib, DG: gen);

        CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: jit, JD: dylib, TSM: tsmMain),
            what: "AddLLVMIRModule(main)");

        return RunMain(jit: jit, programName: programName, programArgs: programArgs);
    }

    /// <summary>The ORC custom-definition-generator callback: for each requested RV symbol, codegen its
    /// external-linkage one-routine module (via the materialize delegate) and add it to the dylib on demand.
    /// Runs under the ExecutionSession lock — adding the module here IS re-entrancy-safe (the added module's
    /// definitions satisfy the in-flight lookup, and its own unresolved callees re-fire this generator). A
    /// symbol the delegate can't produce is left for the process-search generator (ig_* runtime).</summary>
#pragma warning disable S107 // signature is fixed by the LLVM ORC C-API generator fn-ptr type — params can't be bundled
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static LLVMOpaqueError* LazyGeneratorCallback(
        LLVMOrcOpaqueDefinitionGenerator* generatorObj, void* ctx,
        LLVMOrcOpaqueLookupState** lookupState, LLVMOrcLookupKind kind, LLVMOrcOpaqueJITDylib* jd,
        LLVMOrcJITDylibLookupFlags jdLookupFlags, LLVMOrcCLookupSetElement* lookupSet,
        nuint lookupSetSize)
    {
#pragma warning restore S107
        Func<string, string?>? materialize = _lazyMaterialize;
        if (materialize == null)
        {
            return null;
        }

        ulong n = (ulong)lookupSetSize;
        for (ulong i = 0; i < n; i++)
        {
            sbyte* namePtr = LLVM.OrcSymbolStringPoolEntryStr(S: lookupSet[i].Name);
            if (namePtr == null)
            {
                continue;
            }

            // ORC's names carry the object format's global prefix, which the IR names the delegate knows do not.
            // A name without the prefix is no IR global's, so it is never ours.
            if (_lazyGlobalPrefix != 0)
            {
                if (*namePtr != _lazyGlobalPrefix)
                {
                    continue;
                }

                namePtr++;
            }

            string name = new(value: namePtr);
            if (!_lazyDone.Add(item: name))
            {
                continue;
            }

            string? ir = materialize(arg: name);
            if (ir == null)
            {
                continue; // not ours — process-search (ig_* runtime) resolves it
            }

            LLVMOrcOpaqueThreadSafeModule* tsm = ParseToTsm(llvmIr: ir, modName: "anv_lazy");
            CheckErr(err: LLVM.OrcLLJITAddLLVMIRModule(J: _lazyJit, JD: jd, TSM: tsm),
                what: $"AddLLVMIRModule(lazy:{name})");
        }

        return null;
    }
}
