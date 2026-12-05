using Builder.Frontends;

namespace Builder.Execution;

internal partial class Program
{
    internal static partial class CompileDaemon
    {
        /// <summary>How long the files must stay unchanged after a save before the program is built again: an editor
        /// often writes a file in more than one step.</summary>
        private const int HotReloadSettleMs = 150;

        /// <summary>
        /// Runs a Mielia program in a JIT session that stays open (<c>[target] hot-reload = true</c> with
        /// <c>mode = "debug-jit"</c>). While it runs, every save of a <c>.mie</c> or <c>.rvr</c> file under the project
        /// folder builds the program again and puts the new routines in place of the running ones (see
        /// <see cref="OrcJitExecutor.ApplyHotReload"/>). A build that fails, or a change the running values cannot
        /// follow, is reported and the program keeps the code it has.
        /// </summary>
        /// <returns>The program's exit code.</returns>
        internal static int RunHotReload(ResolvedEntry resolved)
        {
            string entryFull = Path.GetFullPath(path: resolved.EntryFile!);
            if (!string.Equals(a: Path.GetExtension(path: entryFull), b: SourceExtensions.Mielia,
                    comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(value: $"error: hot-reload in config.toml is for a Mielia program, and the entry " +
                                               $"{Path.GetFileName(path: entryFull)} is not a .mie file. Remove " +
                                               "hot-reload to run it.");
                return 1;
            }

            if (!OrcJitExecutor.TryInitialize(error: out string? jitError))
            {
                Console.Error.WriteLine(value: $"error: hot reload needs the JIT, which could not start: {jitError}");
                return 1;
            }

            string root = resolved.ProjectRoot ?? Path.GetDirectoryName(path: entryFull)!;
            var warm = new WarmProviders(WarmProvider: GetWarm, IrCallback: null,
                StdlibIndexProvider: (language, roots) => GetStdlibIndex(language: language, libraryRoots: roots));

            // The files are watched before the first build, so a save made while it runs is not missed.
            var watching = new ManualResetEvent(initialState: false);
            var sessionReady = new ManualResetEvent(initialState: false);
            var watcher = new Thread(start: () => WatchAndReload(resolved: resolved, entryFull: entryFull, root: root,
                warm: warm, watching: watching, sessionReady: sessionReady))
            {
                IsBackground = true,
                Name = "hot reload"
            };
            watcher.Start();
            watching.WaitOne();
            int rc = BuildToIr(entryFile: entryFull, ir: out string ir, config: resolved, warm: warm);
            if (rc != 0 || ir.Length == 0)
            {
                return rc != 0 ? rc : 1;
            }

            List<string> libraries = [];
            foreach (string name in resolved.CLibraries)
            {
                if (FindSharedLibrary(name: name, root: root, paths: resolved.LibraryPaths) is not { } file)
                {
                    Console.Error.WriteLine(value: $"error: hot reload loads the C library {name} itself and found no " +
                                                   $"{SharedLibraryFileName(name: name)} in library_paths or the " +
                                                   "project folder.");
                    return 1;
                }

                libraries.Add(item: file);
            }

            OrcJitExecutor.StartHotSession(llvmIr: ir, projectRoot: root, sharedLibraries: libraries);
            sessionReady.Set();
            Console.Error.WriteLine(value: $"[hot reload] watching {root}");
            return OrcJitExecutor.RunHotMain(programName: entryFull);
        }

        /// <summary>Waits for saved source files and applies each new build. Runs until the program ends.</summary>
        /// <param name="watching">Set once the files are watched.</param>
        /// <param name="sessionReady">Set once the program's session is open.</param>
        private static void WatchAndReload(ResolvedEntry resolved, string entryFull, string root, WarmProviders warm,
            EventWaitHandle watching, EventWaitHandle sessionReady)
        {
            using var changed = new AutoResetEvent(initialState: false);
            long lastChange = 0;

            void OnChange(object sender, FileSystemEventArgs e)
            {
                string extension = Path.GetExtension(path: e.FullPath);
                if (extension.Equals(value: SourceExtensions.Mielia, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(value: SourceExtensions.Revare, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Exchange(location1: ref lastChange, value: Environment.TickCount64);
                    changed.Set();
                }
            }

            using var files = new FileSystemWatcher(path: root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            files.Changed += OnChange;
            files.Created += OnChange;
            files.Renamed += (sender, e) => OnChange(sender: sender, e: e);
            files.Error += (_, e) => Console.Error.WriteLine(
                value: $"[hot reload] watching the files stopped working: {e.GetException().Message}");
            files.EnableRaisingEvents = true;
            watching.Set();
            // A file saved while the first build ran is built again once the program runs.
            sessionReady.WaitOne();

            while (true)
            {
                changed.WaitOne();
                while (Environment.TickCount64 - Interlocked.Read(location: ref lastChange) < HotReloadSettleMs)
                {
                    Thread.Sleep(millisecondsTimeout: HotReloadSettleMs / 3);
                }

                var clock = System.Diagnostics.Stopwatch.StartNew();
                Console.Error.WriteLine(value: "[hot reload] building");
                int rc;
                string ir;
                try
                {
                    rc = BuildToIr(entryFile: entryFull, ir: out ir, config: resolved, warm: warm);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(value: $"[hot reload] the build stopped ({ex.Message}). The program keeps " +
                                                   "the code it has.");
                    continue;
                }

                if (rc != 0 || ir.Length == 0)
                {
                    Console.Error.WriteLine(value: "[hot reload] the build failed. The program keeps the code it has.");
                    continue;
                }

                long built = clock.ElapsedMilliseconds;
                string? refused;
                int replaced;
                try
                {
                    refused = OrcJitExecutor.ApplyHotReload(llvmIr: ir, replaced: out replaced);
                }
                catch (InvalidOperationException ex)
                {
                    refused = ex.Message;
                    replaced = 0;
                }

                Console.Error.WriteLine(value: refused == null
                    ? $"[hot reload] {replaced} routines replaced (build {built} ms, swap {clock.ElapsedMilliseconds - built} ms)"
                    : $"[hot reload] not applied: {refused}");
            }
        }

        /// <summary>The file a C library is loaded from: <c>NAME.dll</c> on Windows, <c>libNAME.so</c> elsewhere.</summary>
        private static string SharedLibraryFileName(string name)
        {
            return OperatingSystem.IsWindows() ? $"{name}.dll"
                : OperatingSystem.IsMacOS() ? $"lib{name}.dylib"
                : $"lib{name}.so";
        }

        /// <summary>Finds a C library's file in the library paths, then the project folder, then the system's own
        /// places (by name alone, which the system loader searches).</summary>
        private static string? FindSharedLibrary(string name, string root, IReadOnlyList<string> paths)
        {
            string file = SharedLibraryFileName(name: name);
            foreach (string folder in (IEnumerable<string>)[.. paths, root])
            {
                string candidate = Path.Combine(path1: Path.IsPathRooted(path: folder) ? folder : Path.Combine(path1: root, path2: folder),
                    path2: file);
                if (File.Exists(path: candidate))
                {
                    return candidate;
                }
            }

            return System.Runtime.InteropServices.NativeLibrary.TryLoad(libraryName: name,
                assembly: typeof(Program).Assembly, searchPath: null, handle: out _)
                ? file
                : null;
        }
    }
}
