namespace Builder;

/// <summary>
/// Describes the package metadata declared in <c>config.toml</c>.
/// </summary>
public sealed class PackageInfo
{
    /// <summary>
    /// Gets the package name.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Gets the package version string.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// Gets the list of package authors.
    /// </summary>
    public List<string>? Authors { get; set; }

    /// <summary>
    /// Gets the declared package license identifier or text.
    /// </summary>
    public string? License { get; set; }

    /// <summary>
    /// Gets the human-readable package description.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Gets the repository URL for the package.
    /// </summary>
    public string? Repository { get; set; }

    /// <summary>
    /// Gets the Revare release the package's sources are written for (what <c>migrate</c> reads).
    /// </summary>
    public string? RevareVersion { get; set; }

    /// <summary>
    /// Gets the Mielia release the package's sources are written for.
    /// </summary>
    public string? MieliaVersion { get; set; }
}

/// <summary>
/// Describes the single <c>[target]</c> section of <c>config.toml</c> — what this
/// package builds and what it depends on. There is no target selection (and no CLI
/// flags): the manifest IS the build configuration.
/// <code>
/// [target]
/// executable = "MainModule"
/// module_paths = ["../shared-utils", "libs/json-helpers"]
/// mode = "debug"
/// </code>
/// </summary>
public sealed class BuildTarget
{
    /// <summary>
    /// The executable's entry module (resolved to a file path at load time).
    /// </summary>
    public string Executable { get; set; } = "";

    /// <summary>
    /// EXTERNAL library dependencies (requirements.txt-style): directories — relative to
    /// the manifest — whose modules join the import search space between the project and
    /// the stdlib. Resolved to absolute paths at load time.
    /// FUTURE (post-v0.0.1a package manager): entries will name packages on the package
    /// site with a version (e.g. <c>"json-utils@1.2.0"</c>); the fetch step resolves each
    /// into a cache directory and the build consumes it exactly like a local entry here.
    /// Local directory paths remain supported as the offline/vendored form.
    /// </summary>
    public List<string> ModulePaths { get; set; } = [];

    /// <summary>
    /// External C libraries to link (the <c>-l</c> names, e.g. <c>"SDL2"</c>). Names only — the platform
    /// resolves each to <c>libSDL2.so</c> / <c>SDL2.lib</c> / <c>libSDL2.dylib</c> at link time via the
    /// bundled clang/lld driver. Search directories come from <see cref="LibraryPaths"/>.
    /// </summary>
    public List<string> CLibraries { get; set; } = [];

    /// <summary>
    /// Additional library search directories (the <c>-L</c> paths) for resolving <see cref="CLibraries"/>.
    /// Relative entries are resolved against the manifest directory at load time.
    /// </summary>
    public List<string> LibraryPaths { get; set; } = [];

    /// <summary>
    /// Richly-declared foreign libraries, keyed by name — the <c>[libraries.NAME]</c> tables. This is where
    /// a library's STATIC-vs-DYNAMIC linkage and calling convention live (a packaging decision, kept out of
    /// source), so switching a library static↔dynamic is a one-line manifest edit that never touches call
    /// sites. Source associates a <c>C::</c> extern with one of these via <c>@link(lib: "NAME")</c>.
    /// Coexists with <see cref="CLibraries"/> (the name-only simple form, which defaults to dynamic/C).
    /// </summary>
    public Dictionary<string, CLibrary> LibraryConfigs { get; set; } =
        new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// Build mode for the whole build: "debug" (default), "release", "release-time",
    /// "release-space".
    /// </summary>
    public string Mode { get; set; } = "debug";

    /// <summary>Route builds through the warm compile daemon when one is running (was the
    /// <c>REVARE_DAEMON</c> env var). Controlled by the <c>[target] use-daemon</c> field. The ORC-JIT
    /// dev-loop path (was <c>REVARE_JIT</c>) is now selected by the <c>mode = "debug-jit"</c> build mode.</summary>
    public bool UseDaemon { get; set; }

    /// <summary>Enable the incremental JIT dev loop (resident-JIT (B)): with <c>mode="debug-jit"</c>, run
    /// <c>@main</c> via the fully-lazy ORC generator + a per-routine on-disk IR cache, so a re-run reuses each
    /// cached pure-stdlib routine instead of re-codegen'ing it (the path toward the sub-250ms loop). Controlled
    /// by the <c>[target] incremental</c> field; consumed by <c>CompileDaemon.TryClientJitRunIncremental</c>.
    /// (Cross-run ANALYSIS reuse — the dominant cost — is a separate later step.) Enabling this also turns on
    /// the resident-JIT base/delta split: the daemon AOT-compiles the stdlib base to a cached native object
    /// ONCE, then ships only the small per-run DELTA IR (see <c>CompileDaemon.TryDaemonIr</c>). Base/delta is
    /// no longer a separate opt-in — it is part of the incremental JIT path.</summary>
    public bool Incremental { get; set; }

    /// <summary>Keep a Mielia program's JIT session open while it runs and swap in the routines of every source file
    /// saved meanwhile (<c>[target] hot-reload</c>, with <c>mode = "debug-jit"</c>). Consumed by
    /// <c>Program.RunHotReload</c>.</summary>
    public bool HotReload { get; set; }

    /// <summary>The backend that translates the program, by registered name (<c>[target] backend</c>):
    /// <c>"llvm"</c> (the default, the LLVM emitter) or another registered backend such as Lapila.</summary>
    public string Backend { get; set; } = "llvm";

    /// <summary>Whether config.toml writes <c>backend</c> itself, rather than leaving the default.</summary>
    public bool BackendWritten { get; set; }

    /// <summary>The target the program is built for (<c>[target] triple</c>): <c>"wasm32-wasip1-none"</c> for
    /// WebAssembly under WASI, or null for this machine.</summary>
    public string? Triple { get; set; }

    /// <summary>The program that runs a build this machine can't run by itself (<c>[target] runner</c>): a name looked
    /// up on PATH, or a path from the config.toml's folder. A WASI program runs in wasmtime from PATH without it.</summary>
    public string? Runner { get; set; }
}

/// <summary>
/// The <c>[debug]</c> section — internal builder diagnostics, formerly the <c>RF_*</c> /
/// <c>REVARE_JIT_TRACE</c> environment variables. All default off; niche developer tooling.
/// </summary>
public sealed class DebugOptions
{
    /// <summary>Write the post-desugar AST to a <c>.rvr.desugared</c> file alongside the build
    /// (<c>dump-ast</c>).</summary>
    public bool DumpAst { get; set; }

    /// <summary>Print compile timing — BOTH the coarse <c>[phase]</c> totals and the granular <c>[SA]</c>
    /// sub-phases (<c>timing</c>). Merges the former separate <c>sa-timing</c> + <c>REVARE_PHASE_TIMING</c>,
    /// which were redundant (phase-timing already forced sa-timing on).</summary>
    public bool Timing { get; set; }

    /// <summary>Print build-stage banners ("=== SEMANTIC ANALYSIS ===", etc.) during build/run
    /// (<c>show-build-stages</c>). Default off: only errors/warnings print, program stdout passes unframed.</summary>
    public bool ShowBuildStages { get; set; }

    /// <summary>Survey unresolved marker-protocol conformances (<c>marker-survey</c>).</summary>
    /// <summary>Print codegen DCE prune statistics (<c>prune-stats</c>).</summary>
    public bool PruneStats { get; set; }

    /// <summary>Trace ORC-JIT lowering stages (<c>jit-trace</c>).</summary>
    public bool JitTrace { get; set; }

    /// <summary>Keep the emitted LLVM IR as <c>&lt;entry&gt;.ll</c> next to the source (<c>dump-ir</c>).
    /// Forces the local AOT path for <c>run</c> (the daemon / in-memory JIT never write a
    /// <c>.ll</c>) and suppresses the post-run <c>.ll</c> cleanup.</summary>
    public bool DumpIr { get; set; }

    /// <summary>Write the program's Lapila translation as <c>&lt;entry&gt;.lpa</c> next to the source
    /// (<c>dump-lapila</c>), whichever backend builds it.</summary>
    public bool DumpLapila { get; set; }

    /// <summary>Path to dump the routine-reachability set (<c>reachability-dump</c>); null = off.</summary>
    public string? ReachabilityDump { get; set; }

    /// <summary>Path to dump the maysuspend analysis (<c>maysuspend-dump</c>); null = off.</summary>
    public string? MaySuspendDump { get; set; }

    /// <summary>Whether jobs waiting on each other for access stop the program with a crash naming them
    /// (<c>deadlock-check</c>); null for the mode's default: on in a debug build, off in the release modes.</summary>
    public bool? DeadlockCheck { get; set; }

    /// <summary>Whether two accesses taken in opposite orders stop the program before they can wait on each other
    /// (<c>access-order</c>). Off unless the manifest turns it on: it costs time on every access.</summary>
    public bool AccessOrder { get; set; }

    /// <summary>Whether the standard library's routines keep frames on the crash trace too (<c>trace-stdlib</c>),
    /// for work on the library itself. Off unless the manifest turns it on: a program's trace shows its own routines,
    /// and where it called into the library.</summary>
    public bool TraceStdlib { get; set; }

    /// <summary>The sanitizer the build runs the program under (<c>sanitize</c>): <c>"thread"</c> instruments every
    /// memory access of the program and of the runtime with ThreadSanitizer, so a race between two threads that no
    /// lock or atomic orders is reported when it happens. Null for none. The program is built by the local build, never the
    /// warm daemon or the JIT, and runs several times slower.</summary>
    public string? Sanitize { get; set; }
}

/// <summary>How a foreign C library is linked.</summary>
public enum CLinkKind
{
    /// <summary>Linked against a shared object at load time — the <c>.dll</c>/<c>.so</c>/<c>.dylib</c> must be
    /// present at runtime (staged beside the exe or on the system search path). The default.</summary>
    Dynamic,

    /// <summary>Pulled from a <c>.a</c>/<c>.lib</c> archive into the executable at link time — no runtime
    /// dependency.</summary>
    Static
}

/// <summary>
/// A richly-declared foreign C library from a <c>[libraries.NAME]</c> manifest table. Holds the packaging
/// facts that must NOT live in source: linkage kind and calling convention. Referenced from a <c>C::</c>
/// extern via <c>@link(lib: "NAME")</c>.
/// </summary>
public sealed class CLibrary
{
    /// <summary>The library name — the <c>-l</c> link name and the key <c>@link(lib: …)</c> matches.
    /// Defaults to the table key; override with the table's <c>name</c> field when the link name differs.</summary>
    public string Name { get; set; } = "";

    /// <summary>Static or dynamic linkage. Default <see cref="CLinkKind.Dynamic"/>.</summary>
    public CLinkKind Kind { get; set; } = CLinkKind.Dynamic;

    /// <summary>Calling convention for this library's functions (<c>"c"</c> default; <c>"stdcall"</c> etc. for
    /// e.g. 32-bit Win32 APIs). Stored for the backend to lower; non-<c>c</c> lowering is not yet emitted.</summary>
    public string CallingConvention { get; set; } = "c";
}

/// <summary>
/// Represents the parsed contents of a project manifest file.
/// </summary>
public sealed class ProjectManifest
{
    /// <summary>
    /// Gets the package metadata section.
    /// </summary>
    public PackageInfo Package { get; set; } = new();

    /// <summary>
    /// Gets the single build target declared by the <c>[target]</c> section.
    /// </summary>
    public BuildTarget Target { get; set; } = new();

    /// <summary>Gets the optional <c>[debug]</c> section (internal builder diagnostics).</summary>
    public DebugOptions Debug { get; set; } = new();

    /// <summary>
    /// Gets the directory containing the loaded manifest file.
    /// </summary>
    public string ManifestDirectory { get; set; } = "";
}
