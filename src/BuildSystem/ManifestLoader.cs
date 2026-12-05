using Builder.Frontends;
using Builder.Tokenizer;
using TypeModel.Enums;
using Tomlyn;
using Tomlyn.Model;

namespace Builder;

/// <summary>
/// Loads and validates Revare project manifest files.
/// </summary>
public static class ManifestLoader
{
    /// <summary>
    /// Gets the canonical file name for a Revare project manifest.
    /// </summary>
    public const string ManifestFileName = "config.toml";

    /// <summary>
    /// Walks up from <paramref name="startDir"/> looking for a config.toml file.
    /// Returns the full path to the manifest, or null if not found.
    /// </summary>
    public static string? FindManifest(string startDir)
    {
        string? dir = Path.GetFullPath(path: startDir);
        while (dir != null)
        {
            string candidate = Path.Combine(path1: dir, path2: ManifestFileName);
            if (File.Exists(path: candidate))
            {
                return candidate;
            }

            dir = Path.GetDirectoryName(path: dir);
        }

        return null;
    }

    /// <summary>
    /// Walks up from <paramref name="startDir"/> to the first folder with a manifest and returns the path of the
    /// previous release's manifest there (<c>razorforge.toml</c> or <c>suflae.toml</c>, which is <c>config.toml</c>
    /// now), or null when that folder has a <c>config.toml</c> or no folder has either.
    /// </summary>
    public static string? FindOldManifest(string startDir)
    {
        string? dir = Path.GetFullPath(path: startDir);
        while (dir != null)
        {
            if (File.Exists(path: Path.Combine(path1: dir, path2: ManifestFileName)))
            {
                return null;
            }

            foreach (string old in (string[])["razorforge.toml", "suflae.toml"])
            {
                string candidate = Path.Combine(path1: dir, path2: old);
                if (File.Exists(path: candidate))
                {
                    return candidate;
                }
            }

            dir = Path.GetDirectoryName(path: dir);
        }

        return null;
    }

    /// <summary>The build error for a manifest still named <paramref name="oldManifest"/>, whose fix runs
    /// <paramref name="toolName"/>.</summary>
    public static string OldManifestMessage(string oldManifest, string toolName)
    {
        return $"error: {oldManifest} is not read: the manifest is named {ManifestFileName} now. Rename the file " +
               $"({toolName} migrate renames it), or the build would use the default settings.";
    }

    /// <summary>
    /// Parses a config.toml file and returns a <see cref="ProjectManifest"/>.
    /// Validates that required fields are present and resolves entry modules to files.
    /// When <paramref name="resolveExecutable"/> is false (an explicit entry file on the
    /// command line overrides it), <c>executable</c> is optional and left unresolved —
    /// the manifest still supplies mode, library deps, and debug fields.
    /// </summary>
    public static ProjectManifest Load(string tomlPath, bool resolveExecutable = true)
    {
        string fullPath = Path.GetFullPath(path: tomlPath);
        string content = File.ReadAllText(path: fullPath);

        // An explicit-entry build (the dev loop) reads the cached parse when the manifest is unchanged. A
        // manifest-entry build resolves the executable against the project's files, so it always parses.
        if (!resolveExecutable &&
            ManifestCache.TryRead(fullPath: fullPath, content: content, manifest: out ProjectManifest? cached))
        {
            return cached!;
        }

        ProjectManifest parsed = Parse(fullPath: fullPath, content: content,
            resolveExecutable: resolveExecutable);
        if (!resolveExecutable)
        {
            ManifestCache.TryWrite(fullPath: fullPath, content: content, manifest: parsed);
        }

        return parsed;
    }

    /// <summary>Parses the manifest text. Kept apart from <see cref="Load"/> so a cache hit never loads the
    /// TOML parser.</summary>
    private static ProjectManifest Parse(string fullPath, string content, bool resolveExecutable)
    {
        string manifestDir = Path.GetDirectoryName(path: fullPath)!;
        TomlTable root = Toml.ToModel(text: content);
        RejectUnknownKeys(root: root);

        var manifest = new ProjectManifest { ManifestDirectory = manifestDir };

        // [package]
        if (root.TryGetValue(key: "package", value: out object? packageObj) &&
            packageObj is TomlTable packageTable)
        {
            manifest.Package = ParsePackage(table: packageTable);
        }
        else
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: missing [package] section.");
        }

        if (string.IsNullOrWhiteSpace(value: manifest.Package.Name))
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: package.name is required.");
        }

        // Build module index for resolving entry modules (skipped when the CLI entry
        // file overrides [target] executable — avoids a full project scan and lets
        // scratch builds work even while the manifest's executable module is in flux).
        Dictionary<string, string>? moduleIndex = resolveExecutable
            ? BuildModuleIndex(projectDir: manifestDir)
            : null;

        // [target] — the single build description: executable + external library deps.
        if (root.TryGetValue(key: "target", value: out object? targetObj) &&
            targetObj is TomlTable targetTable)
        {
            manifest.Target = ParseBuildTarget(table: targetTable,
                moduleIndex: moduleIndex,
                manifestDir: manifestDir);
        }
        else
        {
            throw new InvalidOperationException(
                message:
                $"{ManifestFileName}: missing [target] section. Declare what the package builds, e.g.\n" +
                "[target]\nexecutable = \"MainModule\"\nmodule_paths = [\"../shared-utils\"]\nmode = \"debug\"");
        }

        // [libraries.NAME] — richly-declared foreign C libraries (linkage kind + calling convention). This
        // is where static-vs-dynamic lives, keeping that packaging decision out of source. Optional.
        if (root.TryGetValue(key: "libraries", value: out object? librariesObj) &&
            librariesObj is TomlTable librariesTable)
        {
            foreach ((string libName, object? libValue) in librariesTable)
            {
                if (libValue is TomlTable libTable)
                {
                    manifest.Target.LibraryConfigs[key: libName] =
                        ParseLibrary(name: libName, table: libTable);
                }
            }
        }

        // [debug] — internal builder diagnostics (formerly the RF_* / REVARE_JIT_TRACE env vars).
        // All optional; niche developer tooling.
        if (root.TryGetValue(key: "debug", value: out object? debugObj) &&
            debugObj is TomlTable debugTable)
        {
            ParseDebugOptions(debugTable: debugTable, d: manifest.Debug);
        }

        // Resolve external library dependency directories relative to the manifest.
        ResolveLibraryDependencyDirectories(manifest: manifest, manifestDir: manifestDir);

        return manifest;
    }

    /// <summary>The keys each section of config.toml reads. A key that is not here is a build error, so a misspelled
    /// key never passes without a word.</summary>
    private static readonly Dictionary<string, string[]> KnownKeys = new()
    {
        ["package"] =
        [
            "name", "version", "license", "description", "authors", "repository", "revare-version", "mielia-version",
            "razorforge-version", "suflae-version"
        ],
        ["target"] =
        [
            "executable", "mode", "use-daemon", "incremental", "hot-reload", "backend", "triple", "runner", "module_paths",
            "c_libraries", "library_paths", "library"
        ],
        ["debug"] =
        [
            "dump-ast", "timing", "show-build-stages", "prune-stats", "jit-trace", "dump-ir", "dump-lapila",
            "reachability-dump", "maysuspend-dump", "deadlock-check", "access-order", "trace-stdlib", "sanitize"
        ],
        ["libraries"] = []
    };

    private static readonly string[] KnownLibraryKeys = ["name", "kind", "calling-convention"];

    /// <summary>Refuses a section or key config.toml does not read, naming the key meant when one is close.</summary>
    private static void RejectUnknownKeys(TomlTable root)
    {
        foreach ((string section, object? value) in root)
        {
            if (!KnownKeys.TryGetValue(key: section, value: out string[]? keys))
            {
                throw new InvalidOperationException(
                    message: $"{ManifestFileName}: [{section}] is not a section config.toml reads. Its sections are " +
                             $"{string.Join(separator: ", ", values: KnownKeys.Keys.Select(selector: k => $"[{k}]"))}." +
                             MeantSuffix(unknown: section, known: KnownKeys.Keys));
            }

            if (value is not TomlTable table)
            {
                continue;
            }

            if (section == "libraries")
            {
                foreach ((string library, object? libraryValue) in table)
                {
                    if (libraryValue is TomlTable libraryTable)
                    {
                        RejectUnknownKeys(section: $"libraries.{library}", table: libraryTable, keys: KnownLibraryKeys);
                    }
                }

                continue;
            }

            RejectUnknownKeys(section: section, table: table, keys: keys);
        }
    }

    private static void RejectUnknownKeys(string section, TomlTable table, IReadOnlyCollection<string> keys)
    {
        foreach (string key in table.Keys)
        {
            if (!keys.Contains(value: key))
            {
                throw new InvalidOperationException(
                    message: $"{ManifestFileName}: [{section}] has no key named {key}. Its keys are " +
                             $"{string.Join(separator: ", ", values: keys)}." + MeantSuffix(unknown: key, known: keys));
            }
        }
    }

    /// <summary>" Did you mean X?" for the known name that is the unknown one with its <c>-</c> and <c>_</c> swapped or
    /// one or two letters apart, else empty.</summary>
    private static string MeantSuffix(string unknown, IEnumerable<string> known)
    {
        string swapped = unknown.Replace(oldChar: '-', newChar: '_');
        string? meant = known.FirstOrDefault(predicate: k => k.Replace(oldChar: '-', newChar: '_') == swapped) ??
                        known.Where(predicate: k => EditDistance(a: k, b: unknown) <= 2)
                             .OrderBy(keySelector: k => EditDistance(a: k, b: unknown))
                             .FirstOrDefault();
        return meant is null
            ? ""
            : $" Did you mean {meant}?";
    }

    private static int EditDistance(string a, string b)
    {
        int[] previous = Enumerable.Range(start: 0, count: b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int[] current = new int[b.Length + 1];
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(val1: Math.Min(val1: current[j - 1] + 1, val2: previous[j] + 1),
                    val2: previous[j - 1] + (a[i - 1] == b[j - 1]
                        ? 0
                        : 1));
            }

            previous = current;
        }

        return previous[b.Length];
    }

    /// <summary>Reads the optional <c>[debug]</c> flags into <paramref name="d"/>.</summary>
    private static void ParseDebugOptions(TomlTable debugTable, DebugOptions d)
    {
        if (debugTable.TryGetValue(key: "dump-ast", value: out object? da))
        {
            d.DumpAst = da is true;
        }

        if (debugTable.TryGetValue(key: "timing", value: out object? tm))
        {
            d.Timing = tm is true;
        }

        if (debugTable.TryGetValue(key: "show-build-stages", value: out object? sbs))
        {
            d.ShowBuildStages = sbs is true;
        }

        if (debugTable.TryGetValue(key: "prune-stats", value: out object? ps))
        {
            d.PruneStats = ps is true;
        }

        if (debugTable.TryGetValue(key: "jit-trace", value: out object? jt))
        {
            d.JitTrace = jt is true;
        }

        if (debugTable.TryGetValue(key: "dump-ir", value: out object? di))
        {
            d.DumpIr = di is true;
        }

        if (debugTable.TryGetValue(key: "dump-lapila", value: out object? dt))
        {
            d.DumpLapila = dt is true;
        }

        if (debugTable.TryGetValue(key: "reachability-dump", value: out object? rd) &&
            !string.IsNullOrWhiteSpace(value: rd?.ToString()))
        {
            d.ReachabilityDump = rd.ToString();
        }

        if (debugTable.TryGetValue(key: "maysuspend-dump", value: out object? md) &&
            !string.IsNullOrWhiteSpace(value: md?.ToString()))
        {
            d.MaySuspendDump = md.ToString();
        }

        if (debugTable.TryGetValue(key: "deadlock-check", value: out object? dc) && dc is bool deadlockCheck)
        {
            d.DeadlockCheck = deadlockCheck;
        }

        if (debugTable.TryGetValue(key: "access-order", value: out object? ao))
        {
            d.AccessOrder = ao is true;
        }

        if (debugTable.TryGetValue(key: "trace-stdlib", value: out object? ts))
        {
            d.TraceStdlib = ts is true;
        }

        if (debugTable.TryGetValue(key: "sanitize", value: out object? sz))
        {
            string name = sz?.ToString() ?? "";
            if (name is "thread")
            {
                d.Sanitize = name;
            }
            else if (name is not ("" or "none"))
            {
                throw new InvalidOperationException(
                    message: $"{ManifestFileName}: [debug] sanitize = \"{name}\" is not a sanitizer. Write \"thread\" " +
                             "(ThreadSanitizer) or \"none\".");
            }
        }
    }

    /// <summary>Resolves each external library dependency directory relative to the manifest,
    /// mutating the target's <c>ModulePaths</c> list in place and validating existence.</summary>
    private static void ResolveLibraryDependencyDirectories(ProjectManifest manifest,
        string manifestDir)
    {
        for (int i = 0; i < manifest.Target.ModulePaths.Count; i++)
        {
            string rawEntry = manifest.Target.ModulePaths[index: i];
            string resolved = Path.GetFullPath(path: Path.Combine(path1: manifestDir,
                path2: rawEntry));
            if (!Directory.Exists(path: resolved))
            {
                throw new InvalidOperationException(
                    message:
                    $"{ManifestFileName}: module_paths folder '{rawEntry}' not found (resolved to '{resolved}'). " +
                    "module_paths lists folders of modules.");
            }

            manifest.Target.ModulePaths[index: i] = resolved;
        }
    }

    /// <summary>
    /// Parses one <c>[libraries.NAME]</c> table into a <see cref="CLibrary"/>. Fields (all optional):
    /// <c>name</c> (the <c>-l</c> link name; defaults to the table key), <c>kind</c> (<c>"dynamic"</c>
    /// default / <c>"static"</c>), <c>calling-convention</c> (<c>"c"</c> default).
    /// </summary>
    private static CLibrary ParseLibrary(string name, TomlTable table)
    {
        var lib = new CLibrary { Name = name };

        if (table.TryGetValue(key: "name", value: out object? linkName) &&
            !string.IsNullOrWhiteSpace(value: linkName?.ToString()))
        {
            lib.Name = linkName.ToString()!.Trim();
        }

        if (table.TryGetValue(key: "kind", value: out object? kindObj))
        {
            string kind = kindObj?.ToString()
                                 ?.Trim()
                                  .ToLowerInvariant() ?? "";
            lib.Kind = kind switch
            {
                "static" => CLinkKind.Static,
                "dynamic" or "" => CLinkKind.Dynamic,
                _ => throw new InvalidOperationException(
                    message:
                    $"{ManifestFileName}: [libraries.{name}] kind must be \"static\" or \"dynamic\", got \"{kind}\".")
            };
        }

        if (table.TryGetValue(key: "calling-convention", value: out object? ccObj) &&
            !string.IsNullOrWhiteSpace(value: ccObj?.ToString()))
        {
            lib.CallingConvention = ccObj.ToString()!.Trim()
                                          .ToLowerInvariant();
        }

        return lib;
    }

    private static PackageInfo ParsePackage(TomlTable table)
    {
        var pkg = new PackageInfo();

        if (table.TryGetValue(key: "name", value: out object? name))
        {
            pkg.Name = name?.ToString() ?? "";
        }

        if (table.TryGetValue(key: "version", value: out object? version))
        {
            pkg.Version = version?.ToString();
        }

        if (table.TryGetValue(key: "license", value: out object? license))
        {
            pkg.License = license?.ToString();
        }

        if (table.TryGetValue(key: "description", value: out object? description))
        {
            pkg.Description = description?.ToString();
        }

        if (table.TryGetValue(key: "authors", value: out object? authorsObj) &&
            authorsObj is TomlArray authorsArray)
        {
            pkg.Authors = authorsArray.Select(selector: a => a?.ToString() ?? "")
                                      .ToList();
        }

        if (table.TryGetValue(key: "repository", value: out object? repository))
        {
            pkg.Repository = repository?.ToString();
        }

        // The language version keys from before 0.5 are named for the renamed languages.
        foreach ((string old, string renamed) in (ReadOnlySpan<(string, string)>)
                 [("razorforge-version", "revare-version"), ("suflae-version", "mielia-version")])
        {
            if (table.ContainsKey(key: old))
            {
                throw new InvalidOperationException(
                    message: $"{ManifestFileName}: [package] {old} is named {renamed} now (migrate --step extensions " +
                             "renames it).");
            }
        }

        if (table.TryGetValue(key: "revare-version", value: out object? rvVersion))
        {
            pkg.RevareVersion = rvVersion?.ToString();
        }

        if (table.TryGetValue(key: "mielia-version", value: out object? miVersion))
        {
            pkg.MieliaVersion = miVersion?.ToString();
        }

        return pkg;
    }

    private static BuildTarget ParseBuildTarget(TomlTable table,
        Dictionary<string, string>? moduleIndex, string manifestDir)
    {
        var target = new BuildTarget();
        if (moduleIndex != null)
        {
            target.Executable = ReadRequiredString(table: table,
                key: "executable",
                context: "[target]");
        }
        else if (table.TryGetValue(key: "executable", value: out object? executable))
        {
            // Entry file given on the command line — keep the raw module name for
            // display only; it is neither required nor resolved.
            target.Executable = executable?.ToString() ?? "";
        }

        ParseTargetLibraries(table: table, target: target, manifestDir: manifestDir);

        if (table.TryGetValue(key: "mode", value: out object? mode) &&
            !string.IsNullOrWhiteSpace(value: mode?.ToString()))
        {
            target.Mode = mode.ToString()!;
        }

        // Dev-loop daemon routing (formerly the REVARE_DAEMON env var). The JIT dev loop is now the
        // `mode = "debug-jit"` build mode; all other diagnostics live in [debug].
        if (table.TryGetValue(key: "use-daemon", value: out object? useDaemon))
        {
            target.UseDaemon = useDaemon is true;
        }

        // Incremental JIT (resident-JIT (B) M3): `mode="debug-jit"` + this runs @main via the fully-lazy ORC
        // generator + per-routine disk IR cache (CompileDaemon.TryClientJitRunIncremental) — a re-run reuses
        // each cached pure-stdlib routine instead of re-codegen'ing it. Enabling this also turns on the
        // base/delta split (daemon AOTs the stdlib base once + ships only the delta IR); it is no longer a
        // separate `base-delta` field.
        if (table.TryGetValue(key: "incremental", value: out object? incremental))
        {
            target.Incremental = incremental is true;
        }

        // Hot reload: a debug-jit Mielia run keeps its JIT session and swaps in the routines of saved files.
        if (table.TryGetValue(key: "hot-reload", value: out object? hotReload))
        {
            target.HotReload = hotReload is true;
        }

        if (table.TryGetValue(key: "backend", value: out object? backend) &&
            !string.IsNullOrWhiteSpace(value: backend?.ToString()))
        {
            target.Backend = backend.ToString()!;
            target.BackendWritten = true;
        }

        if (table.TryGetValue(key: "triple", value: out object? triple) &&
            !string.IsNullOrWhiteSpace(value: triple?.ToString()))
        {
            target.Triple = triple.ToString()!;
        }

        // A runner named with a folder is a path from the config.toml's folder, a bare name is looked up on PATH.
        if (table.TryGetValue(key: "runner", value: out object? runner) && runner?.ToString() is { Length: > 0 } named)
        {
            target.Runner = named.Contains(value: '/') || named.Contains(value: '\\')
                ? Path.GetFullPath(path: named, basePath: manifestDir)
                : named;
        }

        // Resolve the executable's module name to a file path
        if (moduleIndex == null)
        {
            return target;
        }

        ResolveExecutableFile(target: target, moduleIndex: moduleIndex, manifestDir: manifestDir);
        return target;
    }

    /// <summary>Parses the <c>module_paths</c>, <c>c_libraries</c>, and <c>library_paths</c> entries into
    /// <paramref name="target"/>. Each accepts a single string or an array of strings.</summary>
    private static void ParseTargetLibraries(TomlTable table, BuildTarget target,
        string manifestDir)
    {
        // `module_paths` = folders whose modules join the project, relative to the manifest. Accept a single string or
        // an array of strings. A library is a sealed package (`c_libraries`, `[libraries.NAME]`), so the old `library`
        // key for source folders is an error that names the new one.
        if (table.ContainsKey(key: "library"))
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: [target] library is named module_paths: module_paths = [\"../shared\"] " +
                         "lists the folders whose modules join the project.");
        }

        if (table.TryGetValue(key: "module_paths", value: out object? modulePathsObj))
        {
            ParseLibraryEntries(value: modulePathsObj, target: target);
        }

        // `c_libraries` = external C libraries to link (the `-l` names, e.g. "SDL2"). Names only.
        if (table.TryGetValue(key: "c_libraries", value: out object? cLibsObj))
        {
            ParseCLibraryEntries(value: cLibsObj, target: target);
        }

        // `library_paths` = additional `-L` search directories for `c_libraries`, resolved relative
        // to the manifest directory (absolute entries pass through).
        if (table.TryGetValue(key: "library_paths", value: out object? libPathsObj))
        {
            ParseLibraryPathEntries(value: libPathsObj, target: target, manifestDir: manifestDir);
        }
    }

    /// <summary>Adds non-empty raw library entries to <paramref name="target"/>'s Libraries list.</summary>
    private static void ParseLibraryEntries(object? value, BuildTarget target)
    {
        foreach (string? rawEntry in AsStringEntries(value: value)
                    .Where(predicate: e => !string.IsNullOrWhiteSpace(value: e)))
        {
            target.ModulePaths.Add(item: rawEntry!);
        }
    }

    /// <summary>Adds trimmed, non-empty C-library names to <paramref name="target"/>'s CLibraries list.</summary>
    private static void ParseCLibraryEntries(object? value, BuildTarget target)
    {
        foreach (string? rawEntry in AsStringEntries(value: value)
                    .Where(predicate: e => !string.IsNullOrWhiteSpace(value: e)))
        {
            target.CLibraries.Add(item: rawEntry!.Trim());
        }
    }

    /// <summary>Resolves and adds library search-path entries to <paramref name="target"/>'s LibraryPaths list.</summary>
    private static void ParseLibraryPathEntries(object? value, BuildTarget target,
        string manifestDir)
    {
        foreach (string? rawEntry in AsStringEntries(value: value)
                    .Where(predicate: e => !string.IsNullOrWhiteSpace(value: e)))
        {
            target.LibraryPaths.Add(item: Path.GetFullPath(
                path: Path.Combine(path1: manifestDir, path2: rawEntry!.Trim())));
        }
    }

    /// <summary>Normalizes a TOML value that may be a single string or an array of strings into a
    /// sequence of raw string entries.</summary>
    private static IEnumerable<string?> AsStringEntries(object? value)
    {
        return value switch
        {
            TomlArray array => array.Select(selector: item => item?.ToString()),
            _ => [value?.ToString()]
        };
    }

    /// <summary>Resolves <c>target.Executable</c> (a source-file path or a module name) to a concrete
    /// file path, throwing when the file/module cannot be found.</summary>
    private static void ResolveExecutableFile(BuildTarget target,
        Dictionary<string, string> moduleIndex, string manifestDir)
    {
        // A file named with its language's extension from before 0.5 (`main.rf`) is not read: the message names the
        // new extension and the migrate step.
        if (Builder.Frontends.Languages.PreviousExtensionMessage(fileName: target.Executable) is { } oldExtension)
        {
            throw new InvalidOperationException(message: $"{ManifestFileName}: executable: {oldExtension}");
        }

        // File-based executable (the standard): `executable = "foo.rvr"` / a path to a source file runs
        // that single file directly (module inferred from its path — no `module` declaration needed).
        if (LooksLikeSourceFile(name: target.Executable))
        {
            string filePath = Path.IsPathRooted(path: target.Executable)
                ? target.Executable
                : Path.GetFullPath(
                    path: Path.Combine(path1: manifestDir, path2: target.Executable));
            if (!File.Exists(path: filePath))
            {
                throw new InvalidOperationException(
                    message:
                    $"{ManifestFileName}: executable file '{target.Executable}' not found at {filePath}.");
            }

            target.Executable = filePath;
            return;
        }

        if (!moduleIndex.TryGetValue(key: target.Executable, value: out string? resolvedFile))
        {
            string available = moduleIndex.Count > 0
                ? string.Join(separator: ", ",
                    values: moduleIndex.Keys.OrderBy(keySelector: k => k))
                : "(none found)";
            throw new InvalidOperationException(
                message:
                $"{ManifestFileName}: executable module '{target.Executable}' not found. Available modules: {available}");
        }

        target.Executable = resolvedFile;
    }

    /// <summary>True when the manifest <c>executable</c> value names a source FILE (.rvr/.mie) rather
    /// than a module — file-based single-file execution is the standard entry form.</summary>
    private static bool LooksLikeSourceFile(string name)
    {
        return Builder.Frontends.Languages.HasSourceExtension(fileName: name);
    }

    private static string ReadRequiredString(TomlTable table, string key, string context)
    {
        if (!table.TryGetValue(key: key, value: out object? raw))
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: {context} must define '{key}'.");
        }

        string? value = raw?.ToString();
        if (string.IsNullOrWhiteSpace(value: value))
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: {context} field '{key}' cannot be empty.");
        }

        return value;
    }

    /// <summary>
    /// Scans all .rvr and .mie files under <paramref name="projectDir"/> and builds a
    /// map of module name -> file path by reading module declarations.
    /// </summary>
    /// <remarks>
    /// A module may legally span several files (e.g. one <c>module Fun</c> across many files in a
    /// directory), so a shared module name is NOT an error. This index exists only to resolve a
    /// <c>[target] executable</c> module to its entry file, so when files share a module name the
    /// one declaring <c>routine start()</c> wins. Two entry points for the same module is the only
    /// genuine ambiguity and is reported.
    /// </remarks>
    private static Dictionary<string, string> BuildModuleIndex(string projectDir)
    {
        var index = new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase);
        var entryModules = new HashSet<string>(comparer: StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(path: projectDir))
        {
            return index;
        }

        foreach (string pattern in Builder.Frontends.Languages.SourceGlobs)
        {
            foreach (string filePath in Directory.GetFiles(path: projectDir,
                         searchPattern: pattern,
                         searchOption: SearchOption.AllDirectories))
            {
                IndexSourceFile(filePath: filePath,
                    projectDir: projectDir,
                    index: index,
                    entryModules: entryModules);
            }
        }

        return index;
    }

    /// <summary>Indexes one source file into <paramref name="index"/>: extracts its module name,
    /// records the mapping, and promotes/validates entry-point-bearing files (throwing on a genuine
    /// two-entry-point ambiguity for one module). A file with no <c>module</c> header is indexed under
    /// the module path the build driver derives from its location.</summary>
    private static void IndexSourceFile(string filePath, string projectDir,
        Dictionary<string, string> index, HashSet<string> entryModules)
    {
        // Skip debug AST dump files — they share the module name with the real source
        if (filePath.EndsWith(value: ".rvr.desugared",
                comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // File-granularity conditional compilation: skip a `.rvr` file whose leading
        // `#@target(...)` directive doesn't match the build target (Revare-only).
        if (!Builder.Targeting.TargetGate.ShouldCompile(filePath: filePath))
        {
            return;
        }

        string moduleName = Declaration.ModulePathDerivation.ReadDeclaredModule(filePath: filePath) ??
                            Declaration.ModulePathDerivation.FromFile(projectRoot: projectDir,
                                filePath: filePath);

        string fullPath = Path.GetFullPath(path: filePath);
        bool hasEntryPoint = FileDeclaresEntryPoint(filePath: filePath);

        if (!index.TryGetValue(key: moduleName, value: out string? existingPath))
        {
            index[key: moduleName] = fullPath;
            if (hasEntryPoint)
            {
                entryModules.Add(item: moduleName);
            }

            return;
        }

        // Module name already seen in another file. A library/module file (no entry point)
        // sharing the name is fine — keep whichever entry candidate we already have.
        if (!hasEntryPoint)
        {
            return;
        }

        if (entryModules.Contains(item: moduleName))
        {
            throw new InvalidOperationException(
                message: $"{ManifestFileName}: module '{moduleName}' declares " +
                         $"'routine start()' in both '{existingPath}' and '{fullPath}'.");
        }

        // Promote the entry-bearing file over a previously-indexed library file.
        index[key: moduleName] = fullPath;
        entryModules.Add(item: moduleName);
    }

    /// <summary>
    /// Returns true if the file declares the program entry point: an explicit <c>routine start()</c>, or
    /// a loose top-level statement (script mode, whose <c>start()</c> the parser synthesizes). Member
    /// routines (<c>routine Type.start()</c>) are excluded — only the bare, module-level <c>start</c> is
    /// an entry point. This is a line scan, not a parse: it only has to pick the entry among files that
    /// share one declared module name, and the build driver uses it to leave a second program of the entry's
    /// module out of the build (a file that does not parse still answers).
    /// </summary>
    internal static bool FileDeclaresEntryPoint(string filePath)
    {
        Language language = Languages.OfFile(fileName: filePath);
        return AnyLine(filePath: filePath,
            predicate: line => IsExplicitStartLine(line: line) || IsTopLevelStatementLine(line: line, language: language));
    }

    /// <summary>
    /// True if the file writes its own <c>routine start()</c>. Unlike <see cref="FileDeclaresEntryPoint"/>, top-level
    /// statements do not count: whether a file is a script is the parser's call, and the build reports a script that
    /// is not an entry file (RV-S443) instead of leaving it out.
    /// </summary>
    internal static bool FileDeclaresExplicitStart(string filePath)
    {
        return AnyLine(filePath: filePath, predicate: IsExplicitStartLine);
    }

    private static bool IsExplicitStartLine(string line)
    {
        return line.Trim().StartsWith(value: "routine start(", comparisonType: StringComparison.Ordinal);
    }

    private static bool AnyLine(string filePath, Func<string, bool> predicate)
    {
        try
        {
            return File.ReadLines(path: filePath).Any(predicate: predicate);
        }
        catch (IOException)
        {
            // Unreadable file contributes no entry point.
            return false;
        }
    }

    /// <summary>
    /// True for an unindented line that starts a statement: not blank, not a comment or annotation, not
    /// the closing bracket of a multi-line literal or parameter list, and not opened by a token the parser
    /// counts as a declaration starter (<see cref="Builder.Parser.Parser.DeclarationStarters"/>, which also holds
    /// the modifiers and a declaration's <c>needs</c>/<c>relates</c> clause). A top-level <c>var</c> counts as a
    /// declaration here, since alone it does not make a script.
    /// </summary>
    private static bool IsTopLevelStatementLine(string line, Language language)
    {
        if (line.Length == 0 || char.IsWhiteSpace(c: line[index: 0]) ||
            line[index: 0] is '#' or '@' or ')' or ']' or '}')
        {
            return false;
        }

        int wordEnd = 0;
        while (wordEnd < line.Length && (char.IsLetterOrDigit(c: line[index: wordEnd]) || line[index: wordEnd] == '_'))
        {
            wordEnd++;
        }

        return !StartsDeclaration(word: line[..wordEnd], language: language);
    }

    /// <summary>Whether <paramref name="word"/> opens a top-level declaration in <paramref name="language"/>: the
    /// language's own lexer names the word's token, and the parser's set decides. Answers are cached per word.</summary>
    private static bool StartsDeclaration(string word, Language language)
    {
        if (word.Length == 0)
        {
            return false;
        }

        return DeclarationWordCache.GetOrAdd(key: (language, word),
            valueFactory: key =>
            {
                if (Builder.Parser.Parser.RetiredDeclarationWords.Contains(item: key.Word))
                {
                    return true;
                }

                try
                {
                    List<Token> tokens = Languages.For(language: key.Language)
                                                  .Tokenize(source: key.Word, fileName: "<line scan>");
                    return tokens.Count > 0 &&
                           Builder.Parser.Parser.DeclarationStarters.Contains(item: tokens[index: 0].Type);
                }
                catch (Exception)
                {
                    // A word the lexer rejects opens no declaration.
                    return false;
                }
            });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Language Language, string Word), bool>
        DeclarationWordCache = new();

}
