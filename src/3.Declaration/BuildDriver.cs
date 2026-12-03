using Builder.Diagnostics;
using Builder.Tokenizer;
using Builder.Parser;
using Builder.Verification.Results;
using SyntaxTree;
using TypeModel.Enums;

namespace Builder.Declaration;

/// <summary>
/// Result of building a single source file.
/// </summary>
/// <param name="FilePath">The path to the source file.</param>
/// <param name="Module">The module declared in the file (module path).</param>
/// <param name="Ast">The parsed AST.</param>
/// <param name="Imports">Import declarations found in the file.</param>
/// <param name="ParseWarnings">Warnings from parsing.</param>
public sealed record FileBuildUnit(
    string FilePath,
    string? Module,
    Program Ast,
    List<ImportDeclaration> Imports,
    List<BuildWarning> ParseWarnings);

/// <summary>
/// Result of a complete multi-file build.
/// </summary>
/// <param name="Units">All successfully built file units.</param>
/// <param name="Errors">All errors encountered during building.</param>
/// <param name="Warnings">All warnings encountered during building.</param>
/// <param name="InitializationOrder">Modules in safe initialization order.</param>
public sealed record BuildResult(
    List<FileBuildUnit> Units,
    List<SemanticError> Errors,
    List<BuildWarning> Warnings,
    List<string> InitializationOrder);

/// <summary>
/// Coordinates multi-file building with circular import detection.
/// This is the entry point for building Revare/Mielia projects.
/// </summary>
public sealed class BuildDriver
{
    private readonly ModuleDependencyGraph _dependencyGraph = new();
    private readonly ModuleResolver _resolver;
    private readonly Language _language;
    private readonly string _stdlibRoot;

    private readonly List<SemanticError> _errors = [];
    private readonly List<BuildWarning> _warnings = [];
    private readonly Dictionary<string, FileBuildUnit> _compiledUnits = [];
    private readonly HashSet<string> _processingFiles = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="BuildDriver"/> class.
    /// </summary>
    /// <param name="projectRoot">The root directory of the project.</param>
    /// <param name="stdlibRoot">The root directory of the standard library.</param>
    /// <param name="language">The language being built.</param>
    /// <param name="libraryRoots">
    /// External library dependency directories from the manifest's <c>[target] library</c>
    /// list; their modules join the import search space between the project and the stdlib.
    /// </param>
    /// <param name="cachedStdlibIndex">
    /// An import index captured once by <see cref="BuildStdlibIndex"/> (daemon-cached). When provided,
    /// <see cref="CompileFiles"/> seeds it instead of re-parsing every stdlib file — the ~0.8 s per-request
    /// stdlib re-scan a warm daemon otherwise repeats. Null (cold builds) → parse the stdlib as before.
    /// </param>
    public BuildDriver(string projectRoot, string stdlibRoot, Language language,
        IReadOnlyList<string>? libraryRoots = null,
        IReadOnlyDictionary<string, string>? cachedStdlibIndex = null)
    {
        _projectRoot = projectRoot;
        _libraryRoots = libraryRoots ?? [];
        _resolver = new ModuleResolver(projectRoot: projectRoot,
            stdlibRoot: stdlibRoot,
            libraryRoots: _libraryRoots);
        _stdlibRoot = stdlibRoot;
        _language = language;
        _cachedStdlibIndex = cachedStdlibIndex;
    }

    private readonly IReadOnlyDictionary<string, string>? _cachedStdlibIndex;

    /// <summary>The standard library files this driver parsed for the import index, until they are taken.</summary>
    private ParsedStdlibFiles? _parsedStdlib;

    /// <summary>Hands over the standard library files this driver parsed for the import index (see
    /// <see cref="ParsedStdlibFiles"/>), once: the driver keeps no reference. Null when it parsed none (a daemon
    /// seeded a cached index) or they were taken already.</summary>
    public ParsedStdlibFiles? TakeParsedStdlib()
    {
        ParsedStdlibFiles? parsed = _parsedStdlib;
        _parsedStdlib = null;
        return parsed;
    }

    /// <summary>
    /// Source text that stands in for a file's contents on disk, keyed by full path (case-insensitive): the
    /// language server builds the documents open in the editor as they are being edited, saved or not.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SourceOverrides { get; init; }

    /// <summary>The <c>@test</c> routine of the entry file this build runs in place of the program's own
    /// <c>start()</c> (the <c>test</c> command builds one program per test routine). Null for an ordinary build.</summary>
    public string? TestEntry { get; init; }

    /// <summary>The files the build was asked for, as full paths (the entry files, not what they import).</summary>
    private readonly HashSet<string> _entryFiles = new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the stdlib import index ONCE (parses every stdlib file for its module/symbol → path entries)
    /// and returns an immutable snapshot for daemon-side caching. Subsequent <see cref="BuildDriver"/>s reuse
    /// it via the <c>cachedStdlibIndex</c> ctor arg, skipping the per-request re-parse.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildStdlibIndex(string stdlibRoot,
        Language language, IReadOnlyList<string>? libraryRoots = null)
    {
        var driver = new BuildDriver(projectRoot: stdlibRoot,
            stdlibRoot: stdlibRoot,
            language: language,
            libraryRoots: libraryRoots);
        driver.PreRegisterStdlib();
        return driver._resolver.IndexSnapshot();
    }

    private readonly string _projectRoot;

    private readonly IReadOnlyList<string> _libraryRoots;

    /// <summary>
    /// The driver's module resolver, fully indexed after <see cref="CompileFiles"/>
    /// (stdlib pre-scan + library roots + every project file processed). Share this with
    /// <c>TypeRegistry.UseModuleResolver</c> so SA-phase import loading resolves the same
    /// module set the build graph did.
    /// </summary>
    public ModuleResolver Resolver => _resolver;

    /// <summary>
    /// Builds a single source file and all its dependencies.
    /// </summary>
    /// <param name="entryFile">The main source file to build.</param>
    /// <returns>The build result with all units and errors.</returns>
    public BuildResult CompileFile(string entryFile)
    {
        return CompileFiles(sourceFiles: [entryFile]);
    }

    /// <summary>
    /// Builds multiple source files and all their dependencies.
    /// </summary>
    /// <param name="sourceFiles">The source files to build.</param>
    /// <returns>The build result with all units and errors.</returns>
    public BuildResult CompileFiles(List<string> sourceFiles)
    {
        // Pre-register all stdlib files so imports resolve without filesystem probing. A daemon supplies a
        // cached index — built once at startup — so warm requests skip stdlib re-parsing; a cold build
        // has no cache and parses as before.
        if (_cachedStdlibIndex != null)
        {
            _resolver.SeedIndex(entries: _cachedStdlibIndex);
        }
        else
        {
            PreRegisterStdlib();
        }

        // Pre-register external library dependencies ([target] library) the same way —
        // their modules declare names in `module` headers, not file-path conventions.
        PreRegisterLibraryRoots();

        // Process each entry file
        _entryFiles.UnionWith(other: sourceFiles.Select(selector: f => Path.GetFullPath(path: f)));
        foreach (string sourceFile in sourceFiles)
        {
            if (!File.Exists(path: sourceFile))
            {
                _errors.Add(item: new SemanticError(
                    Code: SemanticDiagnosticCode.SourceFileNotFound,
                    Message: $"Source file not found: '{sourceFile}'",
                    Location: new SourceLocation(FileName: sourceFile,
                        Line: 0,
                        Column: 0,
                        Position: 0)));
                continue;
            }

            ProcessFile(filePath: sourceFile,
                fromFile: null,
                importLocation: null,
                importPathString: null);
        }

        ReportScriptsOutsideEntryFiles(sourceFiles: sourceFiles);

        // Collect errors from resolver and dependency graph
        _errors.AddRange(collection: _resolver.Errors);
        _errors.AddRange(collection: _dependencyGraph.Errors);

        // Get initialization order (if no cycles)
        List<string> initOrder = [];
        if (_dependencyGraph.Errors.Count == 0)
        {
            try
            {
                initOrder = _dependencyGraph.GetInitializationOrder();
            }
            catch (InvalidOperationException ex)
            {
                _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.CircularImport,
                    Message: ex.Message,
                    Location: new SourceLocation(FileName: "",
                        Line: 0,
                        Column: 0,
                        Position: 0)));
            }
        }

        return new BuildResult(Units: _compiledUnits.Values.ToList(),
            Errors: _errors,
            Warnings: _warnings,
            InitializationOrder: initOrder);
    }

    /// <summary>
    /// Only an entry file may run as a script. Loose top-level statements in an imported file would give
    /// the program a second, accidental entry point, so they are reported at the first statement.
    /// </summary>
    private void ReportScriptsOutsideEntryFiles(List<string> sourceFiles)
    {
        var entries = new HashSet<string>(
            collection: sourceFiles.Select(selector: f => Path.GetFullPath(path: f)),
            comparer: StringComparer.OrdinalIgnoreCase);
        foreach ((string path, FileBuildUnit unit) in _compiledUnits)
        {
            if (entries.Contains(item: path))
            {
                continue;
            }

            RoutineDeclaration? script = unit.Ast.Declarations
                                             .OfType<RoutineDeclaration>()
                                             .FirstOrDefault(predicate: r => r.IsScriptEntry);
            if (script == null)
            {
                continue;
            }

            _errors.Add(item: new SemanticError(
                Code: SemanticDiagnosticCode.ScriptStatementsOutsideEntryFile,
                Message:
                $"You wrote statements at the top level of this file, but it is not the program's entry file: it is " +
                $"built as part of module '{unit.Module}'. Only the entry file can run statements at the top level. " +
                "Move these statements into a routine, or into the entry file.",
                Location: script.Location));
        }
    }

    /// <summary>
    /// Processes a single file: parses it, extracts imports, and recursively processes dependencies.
    /// </summary>
    private void ProcessFile(string filePath, string? fromFile, SourceLocation? importLocation,
        string? importPathString)
    {
        // Normalize the path
        filePath = Path.GetFullPath(path: filePath);

        // Skip if already built
        if (_compiledUnits.ContainsKey(key: filePath))
        {
            HandleAlreadyBuiltFile(filePath: filePath,
                fromFile: fromFile,
                importLocation: importLocation,
                importPathString: importPathString);
            return;
        }

        // Detect re-entrant processing (shouldn't happen with proper cycle detection)
        if (_processingFiles.Contains(item: filePath))
        {
            return;
        }

        _processingFiles.Add(item: filePath);

        try
        {
            // Parse the file
            FileBuildUnit? unit = ParseFile(filePath: filePath);
            if (unit == null)
            {
                return;
            }

            if (TestEntry != null && fromFile == null && _entryFiles.Contains(item: Path.GetFullPath(path: filePath)))
            {
                ReplaceStartWithTest(unit: unit, filePath: filePath);
            }

            // Register the module
            string modulePath = unit.Module ?? Path.GetFileNameWithoutExtension(path: filePath);
            _dependencyGraph.GetOrCreateModule(modulePath: modulePath, sourceFile: filePath);

            // Validate that `/`-form imports refer to an actual module of that path.
            // `import Collections/BitList` is an error if the file declares `module Collections`
            // (BitList is a type, not a submodule).
            if (importPathString != null && importLocation != null)
            {
                ValidateSlashFormImport(importPathString: importPathString,
                    actualModule: modulePath,
                    importLocation: importLocation);
            }

            // Track dependencies from imports. Returns false when a circular dependency is
            // detected, in which case processing must stop.
            if (!TrackImportDependency(modulePath: modulePath,
                    fromFile: fromFile,
                    importLocation: importLocation,
                    importPathString: importPathString))
            {
                return;
            }

            // Store the unit
            _compiledUnits[key: filePath] = unit;
            _warnings.AddRange(collection: unit.ParseWarnings);

            // Register into the resolver index so later imports of this file resolve correctly.
            _resolver.RegisterFile(filePath: filePath, moduleName: modulePath, ast: unit.Ast);

            // Pull in the rest of this file's own module: sibling files in the same directory that
            // declare the same `module`. Files of one module see each other's types without an
            // import, so they must all be analyzed together — even when no `import` links them and
            // this file is the compilation entry (otherwise a sibling's type reads as unknown).
            if (unit.Module != null)
            {
                ProcessSameModuleSiblings(filePath: filePath, modulePath: unit.Module);
            }

            // Process imports recursively
            foreach (ImportDeclaration import in unit.Imports)
            {
                ProcessImport(import: import, filePath: filePath);
            }
        }
        finally
        {
            _processingFiles.Remove(item: filePath);
        }
    }

    /// <summary>
    /// Handles a file that was already built: re-validates the `/`-form import path against the
    /// file's actual module (the only remaining work when the unit already exists).
    /// </summary>
    private void HandleAlreadyBuiltFile(string filePath, string? fromFile,
        SourceLocation? importLocation, string? importPathString)
    {
        // Even if already built, validate the `/`-form import path against the file's actual module.
        if (fromFile != null && importPathString != null && importLocation != null &&
            _compiledUnits.TryGetValue(key: filePath, value: out FileBuildUnit? existing))
        {
            ValidateSlashFormImport(importPathString: importPathString,
                actualModule: existing.Module ?? Path.GetFileNameWithoutExtension(path: filePath),
                importLocation: importLocation);
        }
    }

    /// <summary>
    /// Records the import dependency edge for the just-parsed file. Skips self-dependencies for
    /// member imports (`.` form) and System auto-imports — they're no-ops. Returns false when the
    /// edge creates a circular dependency (the caller must then stop processing), true otherwise.
    /// </summary>
    private bool TrackImportDependency(string modulePath, string? fromFile,
        SourceLocation? importLocation, string? importPathString)
    {
        // Track dependencies from imports.
        // Skip self-dependencies for member imports (`.` form) and System auto-imports — they're no-ops.
        if (fromFile != null && importLocation != null)
        {
            string fromModule = GetModuleForFile(filePath: fromFile);

            bool isMemberImport =
                importPathString != null && importPathString.Contains(value: '.');
            bool isSelfMemberImport = isMemberImport && fromModule == modulePath;
            bool isCoreAutoImport = modulePath == "System";

            if (!isSelfMemberImport && !isCoreAutoImport)
            {
                bool success = _dependencyGraph.AddDependency(fromModule: fromModule,
                    toModule: modulePath,
                    importLocation: importLocation);

                if (!success)
                {
                    // Circular dependency detected - don't continue processing
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves and recursively processes a single import declaration, trying single-file resolution
    /// first, then the directory-as-module case, and finally reporting
    /// the import as unresolved.
    /// </summary>
    private void ProcessImport(ImportDeclaration import, string filePath)
    {
        string? resolvedPath = _resolver.TryResolveImport(importPath: import.ModulePath);

        if (resolvedPath != null && ImportsModuleMissingFromOwnStdlib(modulePath: import.ModulePath, filePath: filePath,
                resolvedPath: resolvedPath) is { } language)
        {
            string module = import.ModulePath.Split(separator: '.')[0];
            _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.ModuleNotInLanguageStandardLibrary,
                Message: $"'{module}' isn't a module of the {language} standard library, so a {language} file " +
                         $"can't import it. Remove `import {import.ModulePath}`.",
                Location: import.Location));
            return;
        }

        if (resolvedPath != null)
        {
            ProcessFile(filePath: resolvedPath,
                fromFile: filePath,
                importLocation: import.Location,
                importPathString: import.ModulePath);
            return;
        }

        // No single file matched. Try the directory-as-module case: a bare/slash import
        // (`import Fun2` / `import Fun2.[A, B]`) naming a directory whose files all declare
        // the same `module Fun2`. Gather and process every such file so the whole module
        // is available, not just one arbitrary anchor file.
        if (ProcessDirectoryModule(moduleName: import.ModulePath,
                fromFile: filePath,
                importLocation: import.Location))
        {
            return;
        }

        // An import never brings the modules under the one it names: `import A/B` doesn't bring `A/B/C`.
        // Truly unresolved — report it (TryResolveImport, unlike ResolveImport, records
        // no error of its own).
        List<string> below = _resolver.ModulesUnder(modulePath: import.ModulePath);
        string folderMessage = below.Count == 0
            ? ""
            : $"'{import.ModulePath}' is a folder of modules ({string.Join(separator: ", ", values: below.Take(count: 3))}" +
              $"{(below.Count > 3 ? ", ..." : "")}), not a module itself, and an import brings only the module it names. " +
              $"Import the module you use: `import {below[index: 0]}`.";
        _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.ModuleNotFound,
            Message: StandardModules.GoneModuleMessage(module: import.ModulePath) ??
                     (folderMessage.Length > 0
                         ? folderMessage
                         : NoModuleMessage(modulePath: import.ModulePath, filePath: filePath)),
            Location: import.Location));
    }

    /// <summary>
    /// What an import that finds no module says: where an import path is looked for (the project folder, which is not
    /// the importing file's folder when the file sits in a folder of its own), and the modules of the same last name the
    /// file could import instead (<c>Shapes</c> → <c>Geometry/Shapes</c>, <c>Console</c> → <c>IO/Console</c>).
    /// </summary>
    private string NoModuleMessage(string modulePath, string filePath)
    {
        string module = modulePath.Split(separator: '.')[0];
        string leaf = module[(module.LastIndexOf(value: '/') + 1)..];
        string extension = Path.GetExtension(path: filePath);
        string root = Path.GetFullPath(path: _projectRoot);
        string stdlib = Path.GetFullPath(path: _stdlibRoot);
        var candidates = _resolver.ModulesNamed(leaf: leaf)
                                  .Where(predicate: c => !string.Equals(a: c.Module, b: module,
                                                             comparisonType: StringComparison.OrdinalIgnoreCase) &&
                                                         Path.GetFullPath(path: c.File) != Path.GetFullPath(path: filePath) &&
                                                         ImportsModuleMissingFromOwnStdlib(modulePath: c.Module,
                                                             filePath: filePath, resolvedPath: c.File) == null)
                                  .Take(count: 3)
                                  .ToList();
        string place = $"An import names a file by where it is in the project folder `{root}`: `import {leaf}` reads " +
                       $"`{leaf}{extension}` in that folder, and `import Geometry/{leaf}` reads `{leaf}{extension}` in " +
                       "its folder `Geometry`.";
        if (candidates.Count == 0)
        {
            return $"There is no module '{module}'. {place} No such file is there, and the standard library has no " +
                   $"module named '{leaf}'.";
        }

        string Where((string Module, string File) c)
        {
            string full = Path.GetFullPath(path: c.File);
            return full.StartsWith(value: stdlib, comparisonType: StringComparison.OrdinalIgnoreCase)
                ? "the standard library"
                : $"`{Path.GetRelativePath(relativeTo: root, path: full)}`";
        }

        string options = string.Join(separator: ", or ", values: candidates.Select(selector: c => $"`import {c.Module}` ({Where(c: c)})"));
        // A file next to the importing one, in a folder below the project folder, is still named from the project folder.
        string? importerDir = Path.GetDirectoryName(path: Path.GetFullPath(path: filePath));
        bool besideImporter = importerDir != null && !string.Equals(a: importerDir, b: root.TrimEnd(Path.DirectorySeparatorChar),
                                  comparisonType: StringComparison.Ordinal) &&
                              candidates.Any(predicate: c => Path.GetDirectoryName(path: Path.GetFullPath(path: c.File)) == importerDir);
        string beside = besideImporter
            ? " The path starts at the project folder even for a file beside this one."
            : "";
        return $"There is no module '{module}'. {place} A module of that name is elsewhere: {options}.{beside}";
    }

    /// <summary>
    /// The name of the importing file's language when the import names a module of the Revare standard library
    /// that the language's own standard library doesn't declare (a Mielia file's <c>import BuilderQuery</c>): such a
    /// module hands out values the language doesn't have. Null when the import is fine: a Revare file, a language
    /// without a standard library of its own, a module of the project or a library, or one the language's standard
    /// library declares too.
    /// </summary>
    private string? ImportsModuleMissingFromOwnStdlib(string modulePath, string filePath, string resolvedPath)
    {
        Language language = Builder.Frontends.Languages.OfFile(fileName: filePath);
        // The standard library's own files reach what they wrap (Mielia's List imports BuilderQuery).
        bool fromStdlib = Path.GetFullPath(path: filePath).StartsWith(value: Path.GetFullPath(path: _stdlibRoot),
            comparisonType: StringComparison.OrdinalIgnoreCase);
        if (fromStdlib || language == Language.Revare || !Builder.Frontends.Languages.IsRegistered(language: language) ||
            !Builder.Frontends.Languages.IsRegistered(language: Language.Revare))
        {
            return null;
        }

        Builder.Frontends.LanguageRules rules = Builder.Frontends.Languages.For(language: language);
        string revareStdlib = Path.GetFullPath(path: Path.Combine(path1: _stdlibRoot,
            path2: Builder.Frontends.Languages.For(language: Language.Revare).Name)) + Path.DirectorySeparatorChar;
        if (!rules.HasOwnStandardLibrary ||
            !Path.GetFullPath(path: resolvedPath).StartsWith(value: revareStdlib,
                comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string module = modulePath.Split(separator: '.')[0];
        IReadOnlySet<string> own = StandardLibraryModules(languageDir: Path.Combine(path1: _stdlibRoot, path2: rules.Name));
        return own.Contains(item: module) ? null : rules.Name;
    }

    /// <summary>The modules the standard library files under <paramref name="languageDir"/> declare (their
    /// <c>module</c> line, else their folder), read once per folder from the files' first lines.</summary>
    private IReadOnlySet<string> StandardLibraryModules(string languageDir)
    {
        string key = Path.GetFullPath(path: languageDir);
        lock (StdlibModulesByDir)
        {
            if (StdlibModulesByDir.TryGetValue(key: key, value: out HashSet<string>? cached))
            {
                return cached;
            }
        }

        var modules = new HashSet<string>(comparer: StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(path: key))
        {
            foreach (string glob in Builder.Frontends.Languages.SourceGlobs)
            {
                foreach (string file in Directory.EnumerateFiles(path: key, searchPattern: glob,
                             searchOption: SearchOption.AllDirectories))
                {
                    modules.Add(item: DeclaredModuleLine(filePath: file) ??
                                      DeriveModuleNameFromPath(filePath: file,
                                          languageSubdir: Path.GetRelativePath(relativeTo: _stdlibRoot, path: key)));
                }
            }
        }

        lock (StdlibModulesByDir)
        {
            StdlibModulesByDir[key: key] = modules;
        }

        return modules;
    }

    /// <summary>The modules of each language's standard library folder, by the folder's full path.</summary>
    private static readonly Dictionary<string, HashSet<string>> StdlibModulesByDir = new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>The module a file's <c>module</c> line names, read from the lines before its first declaration, or null.</summary>
    private static string? DeclaredModuleLine(string filePath)
    {
        foreach (string raw in File.ReadLines(path: filePath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(value: '#') || line.StartsWith(value: '@'))
            {
                continue;
            }

            if (line.StartsWith(value: "module ", comparisonType: StringComparison.Ordinal))
            {
                return line[7..].Split(separator: '#')[0].Trim();
            }

            if (!line.StartsWith(value: "import ", comparisonType: StringComparison.Ordinal))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves and processes a directory-as-module import: several files in one directory that
    /// all declare the same <c>module</c> name (e.g. <c>Fun2/A.rvr</c> and <c>Fun2/B.rvr</c> both
    /// declaring <c>module Fun2</c>), gathered by a bare/selective import (<c>import Fun2</c> or
    /// <c>import Fun2.[A, B]</c>) that no single-file resolution can satisfy.
    /// Only files whose <c>module</c> declaration equals <paramref name="moduleName"/> are taken,
    /// so an unrelated file living in the directory is not pulled in.
    /// </summary>
    /// <returns>True if at least one matching file was found and processed.</returns>
    private bool ProcessDirectoryModule(string moduleName, string fromFile,
        SourceLocation importLocation)
    {
        IReadOnlyList<string> candidates =
            _resolver.EnumerateProjectModuleDirectory(moduleName: moduleName);
        if (candidates.Count == 0)
        {
            return false;
        }

        // Cheap `module` line scan (no full parse) so an unrelated or broken file living in the
        // directory is neither parsed nor pulled in.
        var matched = candidates
                     .Where(predicate: candidate =>
                          ReadDeclaredModule(filePath: candidate) == moduleName)
                     .ToList();

        if (matched.Count == 0)
        {
            return false;
        }

        foreach (string file in matched)
        {
            ProcessFile(filePath: file,
                fromFile: fromFile,
                importLocation: importLocation,
                importPathString: moduleName);
        }

        return true;
    }

    /// <summary>
    /// Discovers and processes the other files of <paramref name="filePath"/>'s own module: sibling
    /// <c>.rvr</c>/<c>.mie</c> files in the same directory that declare the same
    /// <paramref name="modulePath"/>. This makes a module's files mutually visible without an explicit
    /// import, including when one of them is the compilation entry and nothing imports the module.
    /// Only same-directory siblings are gathered, matching the one-module-per-directory convention
    /// (and the directory-as-module import resolution).
    /// </summary>
    private void ProcessSameModuleSiblings(string filePath, string modulePath)
    {
        string? directory = Path.GetDirectoryName(path: filePath);
        if (directory is null)
        {
            return;
        }

        var candidates = new List<string>();
        foreach (string glob in Builder.Frontends.Languages.SourceGlobs)
        {
            candidates.AddRange(collection: Directory.GetFiles(path: directory,
                searchPattern: glob,
                searchOption: SearchOption.TopDirectoryOnly));
        }

        foreach (string candidate in candidates)
        {
            string fullCandidate = Path.GetFullPath(path: candidate);

            // Skip the current file and anything already built or in-flight (the latter guards
            // against re-entrancy when siblings reference each other).
            if (fullCandidate.Equals(value: filePath,
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                _compiledUnits.ContainsKey(key: fullCandidate) ||
                _processingFiles.Contains(item: fullCandidate))
            {
                continue;
            }

            // File-granularity conditional compilation: skip a `.rvr` sibling whose leading
            // `#@target(...)` directive doesn't match the build target (Revare-only).
            if (!Targeting.TargetGate.ShouldCompile(filePath: fullCandidate))
            {
                continue;
            }

            // Read just the `module` declaration (cheap line scan, no full parse) so a broken or
            // unrelated sibling is neither fully parsed nor pulled in — only same-module files are
            // handed to ProcessFile, which is the one place that reports their parse/SA errors.
            if (ReadDeclaredModule(filePath: fullCandidate) != modulePath)
            {
                continue;
            }

            // A program has one entry. A sibling that writes a `routine start()` of its own is another program
            // that happens to share the module name (`main.mie` next to a draft `main.next.mie`), not a part of this
            // one: it stays out of the build, so its errors, a parse error included, are not this build's. Also a
            // line scan, so it answers for a file that does not parse. A sibling that only looks like a script is
            // built: the parser decides whether it is one, and a script that is not an entry file is RV-S443
            // (ReportScriptsOutsideEntryFiles), never a silent omission.
            if (BuildHasEntryPoint() && ManifestLoader.FileDeclaresExplicitStart(filePath: fullCandidate))
            {
                continue;
            }

            // No import edge: same-module siblings are peers, not dependencies.
            ProcessFile(filePath: fullCandidate,
                fromFile: null,
                importLocation: null,
                importPathString: null);
        }
    }

    /// <summary>Whether an entry file of this build declares the program's entry point (computed once).</summary>
    private bool BuildHasEntryPoint()
    {
        _buildHasEntryPoint ??= _entryFiles.Any(predicate: ManifestLoader.FileDeclaresEntryPoint);
        return _buildHasEntryPoint.Value;
    }

    private bool? _buildHasEntryPoint;

    /// <summary>
    /// Parses a single source file. A warm daemon (the driver was handed a cached stdlib index) reuses the
    /// parse of a standard-library file from <see cref="StdlibParseCache"/> while the file is unchanged on disk.
    /// </summary>
    /// <summary>Takes the entry file's own <c>start()</c> (written or made from its top-level statements) out and puts
    /// in one that runs the <c>@test</c> routine <see cref="TestEntry"/>.</summary>
    private void ReplaceStartWithTest(FileBuildUnit unit, string filePath)
    {
        RoutineDeclaration? routine = unit.Ast.Declarations.OfType<RoutineDeclaration>()
                                          .FirstOrDefault(predicate: r => r.Name == TestEntry &&
                                                                          r.Annotations.Contains(item: "test"));
        RoutineTest? test = routine == null
            ? null
            : RoutineTests.Find(program: unit.Ast).FirstOrDefault(predicate: t => t.Name == TestEntry);
        if (routine == null || test == null || test.Problem != null)
        {
            _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.InvalidAnnotation,
                Message: test?.Problem ?? $"There is no @test routine '{TestEntry}' in this file.",
                Location: routine?.Location ?? new SourceLocation(FileName: filePath, Line: 1, Column: 1, Position: 0)));
            return;
        }

        unit.Ast.Declarations.RemoveAll(match: d => d is RoutineDeclaration { Name: "start", GenericParameters: null } r &&
                                                     r.Parameters.Count == 0);
        Language language = Builder.Frontends.Languages.OfFile(fileName: filePath);
        string source = RoutineTests.StartSource(test: test, routine: routine);
        List<Token> tokens = Builder.Tokenizer.Lexers.Tokenize(source: source, fileName: filePath, language: language);
        var parser = new Parser.Parser(tokens: tokens, language: language, fileName: filePath) { PrintsErrors = false };
        Program start = parser.Parse();
        foreach (GrammarException recovered in parser.GetStructuredErrors())
        {
            _errors.Add(item: ToParseError(ex: recovered));
        }

        unit.Ast.Declarations.AddRange(collection: start.Declarations.OfType<RoutineDeclaration>());

        // The start reports a case that differs with `alert`, which the file need not import itself.
        if (test.Cases.Any(predicate: c => c.Output != null) &&
            !unit.Imports.Any(predicate: i => i.ModulePath == "IO/Console"))
        {
            var console = new ImportDeclaration(ModulePath: "IO/Console",
                Alias: null,
                SpecificImports: ["alert"],
                Location: new SourceLocation(FileName: filePath, Line: 1, Column: 1, Position: 0));
            unit.Imports.Add(item: console);
            unit.Ast.Declarations.Insert(index: 1, item: console);
        }
    }

    private FileBuildUnit? ParseFile(string filePath)
    {
        try
        {
            Language language = Builder.Frontends.Languages.OfFile(fileName: filePath);

            // Validate language consistency: a build reads its own language and Revare (the
            // standard library every build shares), never another front end's sources.
            if (language != _language && language != Language.Revare)
            {
                _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.LanguageMismatch,
                    Message: $"Cannot import {language} file '{filePath}' from a {_language} project.",
                    Location: new SourceLocation(FileName: filePath,
                        Line: 1,
                        Column: 1,
                        Position: 0)));
                return null;
            }

            // A Mielia project MAY import Revare modules — MI's System IS RV's System, and a Mielia
            // program consuming a Revare library (e.g. an engine module) is the whole point of the
            // realm split. The `.rvr` file is parsed with the Revare grammar below, so its entities
            // stay RV-realm (bare, not auto-roamed) — an MI↔RV boundary reference, same as `RV::`.
            // (Importing a non-stdlib `.rvr` from MI was blocked; lifted to wire the MI→RV-module handoff.)
            bool isStdlibFile = Path.GetFullPath(path: filePath)
                                    .StartsWith(value: Path.GetFullPath(path: _stdlibRoot),
                                         comparisonType: StringComparison.OrdinalIgnoreCase);

            // Only a warm daemon reuses parses: it builds request after request against the same standard
            // library. The editor's unsaved text (SourceOverrides) is never cached.
            bool reuseParse = isStdlibFile && _cachedStdlibIndex != null && SourceOverrides == null;
            StdlibParseCache.FileStamp stamp = default;
            if (reuseParse)
            {
                stamp = StdlibParseCache.StampOf(filePath: filePath);
                if (StdlibParseCache.TryGet(filePath: filePath, stamp: stamp, unit: out FileBuildUnit? cached))
                {
                    return cached;
                }
            }

            string code = SourceOverrides != null &&
                          SourceOverrides.TryGetValue(key: Path.GetFullPath(path: filePath), value: out string? edited)
                ? edited
                : File.ReadAllText(path: filePath);

            // Tokenize
            List<Token> tokens = Builder.Tokenizer.Lexers.Tokenize(source: code, fileName: filePath, language: language);

            // Parse
            var parser = new Parser.Parser(tokens: tokens, language: language, fileName: filePath)
            {
                PrintsErrors = false
            };
            Program ast = parser.Parse();
            List<BuildWarning> warnings = parser.GetWarnings();

            // An error the parser recovered from still stops the build: the statement it dropped is missing.
            foreach (GrammarException recovered in parser.GetStructuredErrors())
            {
                _errors.Add(item: ToParseError(ex: recovered));
            }
            bool declaresModule = ast.Declarations.Any(predicate: d => d is ModuleDeclaration);

            // Extract module and imports (deriving + inserting a synthetic module header when absent).
            string modulePath = ExtractModuleAndImports(ast: ast,
                filePath: filePath,
                imports: out List<ImportDeclaration> imports);

            // The language's prelude: the always-available modules (no explicit `import` needed).
            if (!isStdlibFile)
            {
                InjectPrelude(ast: ast, filePath: filePath, imports: imports,
                    rules: Builder.Frontends.Languages.For(language: language));
            }

            var unit = new FileBuildUnit(FilePath: filePath,
                Module: modulePath,
                Ast: ast,
                Imports: imports,
                ParseWarnings: warnings);

            // A module derived from the path depends on the project root, so only a file that names its own
            // module parses the same for every project.
            if (reuseParse && declaresModule && parser.GetStructuredErrors().Count == 0)
            {
                StdlibParseCache.Store(filePath: filePath, stamp: stamp, unit: unit);
            }

            return unit;
        }
        catch (GrammarException ex)
        {
            _errors.Add(item: ToParseError(ex: ex));
            return null;
        }
        catch (Exception ex)
        {
            _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.CompilationError,
                Message: $"Error processing '{filePath}': {ex.Message}",
                Location: new SourceLocation(FileName: filePath,
                    Line: 1,
                    Column: 1,
                    Position: 0)));
            return null;
        }
    }

    /// <summary>
    /// Extracts the declared module path and import declarations from a parsed AST. A file with no
    /// <c>module</c> header gets one DERIVED from its path relative to the project root (the config.toml
    /// directory): each path segment is PascalCased (spaces removed), '.'/'..' segments dropped, the
    /// extension stripped, joined with '/'. E.g. <c>../SomeFolder/SomeMoreFolder/file a.rvr</c> ->
    /// <c>SomeFolder/SomeMoreFolder/FileA</c>. A synthetic ModuleDeclaration is inserted at the top of
    /// the AST so every downstream reader (type/routine registration, protocol conformance) sees the
    /// same module uniformly.
    /// </summary>
    private string ExtractModuleAndImports(Program ast, string filePath,
        out List<ImportDeclaration> imports)
    {
        string? modulePath = null;
        imports = new List<ImportDeclaration>();

        foreach (ISyntaxTreeNode decl in ast.Declarations)
        {
            if (decl is ModuleDeclaration ns)
            {
                modulePath = ns.Path;
            }
            else if (decl is ImportDeclaration import)
            {
                imports.Add(item: import);
            }
        }

        if (modulePath == null)
        {
            modulePath = DeriveModuleFromPath(filePath: filePath);
            ast.Declarations.Insert(index: 0,
                item: new ModuleDeclaration(Path: modulePath,
                    Location: new SourceLocation(FileName: filePath,
                        Line: 0,
                        Column: 0,
                        Position: 0)));
        }

        return modulePath;
    }

    /// <summary>
    /// Injects the language's prelude imports (<see cref="Builder.Frontends.LanguageRules.PreludeImports"/>)
    /// into a user file right after its module header, each only if the file does not import it already.
    /// </summary>
    private static void InjectPrelude(Program ast, string filePath, List<ImportDeclaration> imports,
        Builder.Frontends.LanguageRules rules)
    {
        int insertAt = 1; // Module declaration is guaranteed at index 0 by now.
        foreach ((string preludeModule, IReadOnlyList<string>? symbols) in rules.PreludeImports)
        {
            if (imports.Any(predicate: i => i.ModulePath == preludeModule))
            {
                continue;
            }

            var preludeImport = new ImportDeclaration(ModulePath: preludeModule,
                Alias: null,
                SpecificImports: symbols?.ToList(),
                Location: new SourceLocation(FileName: filePath,
                    Line: 1,
                    Column: 1,
                    Position: 0));
            imports.Add(item: preludeImport);
            ast.Declarations.Insert(index: insertAt++, item: preludeImport);
        }
    }

    /// <summary>Derives the module path of a file with no <c>module</c> header from its location relative to the
    /// project root, or to the <c>module_paths</c> folder that holds it (see <see cref="ModulePathDerivation"/>).</summary>
    private string DeriveModuleFromPath(string filePath)
    {
        return ModulePathDerivation.FromFile(projectRoot: _projectRoot, moduleRoots: _libraryRoots, filePath: filePath);
    }

    /// <summary>
    /// Validates a `/`-form import path against the actual module declared by the resolved file.
    /// `import Foo/Bar` requires the file to declare `module Foo/Bar`. If the file declares a
    /// different module (e.g. `module Foo` because `Bar` is a type in that module), emit an error —
    /// the caller should have used `import Foo.Bar` instead.
    /// Member-form imports (paths containing `.`) skip this check.
    /// </summary>
    private void ValidateSlashFormImport(string importPathString, string actualModule,
        SourceLocation importLocation)
    {
        // Member-form imports are not subject to module-path equality.
        if (importPathString.Contains(value: '.'))
        {
            return;
        }

        // The file was found ignoring case (`lib/Shapes` for `Lib/Shapes`, the module a folder `lib` gives), as a
        // member import's path is, so the path names that module.
        if (string.Equals(a: importPathString, b: actualModule, comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _errors.Add(item: new SemanticError(Code: SemanticDiagnosticCode.ModuleNotFound,
            Message:
            $"No module '{importPathString}'. The file resolved to module '{actualModule}'. " +
            $"Use 'import {actualModule}.{importPathString[(importPathString.LastIndexOf(value: '/') + 1)..]}' if you meant to import a member.",
            Location: importLocation));
    }

    /// <summary>
    /// Gets the module path for a file.
    /// </summary>
    private string GetModuleForFile(string filePath)
    {
        filePath = Path.GetFullPath(path: filePath);

        if (_compiledUnits.TryGetValue(key: filePath, value: out FileBuildUnit? unit))
        {
            return unit.Module ?? Path.GetFileNameWithoutExtension(path: filePath);
        }

        return Path.GetFileNameWithoutExtension(path: filePath);
    }

    /// <summary>
    /// Gets the dependency graph for inspection.
    /// </summary>
    public ModuleDependencyGraph DependencyGraph => _dependencyGraph;

    /// <summary>
    /// Parses all stdlib files and registers them in the resolver index.
    /// This replaces the old text-scanning approach with correct AST-based extraction.
    /// </summary>
    private void PreRegisterStdlib()
    {
        _parsedStdlib = new ParsedStdlibFiles();
        foreach (Builder.Frontends.LanguageRules rules in Builder.Frontends.Languages.All)
        {
            RegisterStdlibDirectory(subdirectory: rules.Name, extension: "*" + rules.FileExtension);
        }
    }

    private void RegisterStdlibDirectory(string subdirectory, string extension)
    {
        string dirPath = Path.Combine(path1: _stdlibRoot, path2: subdirectory);
        if (!Directory.Exists(path: dirPath))
        {
            return;
        }

        // Sort by ordinal path so registration order is identical on every OS. Directory.GetFiles
        // returns OS-dependent order (NTFS sorts, ext4/APFS do not); without this, stdlib routines
        // register in different orders per platform, making memberRoutine/overload resolution
        // order-dependent — the root of the Linux/macOS-only overload resolution failures.
        foreach (string filePath in Directory.GetFiles(path: dirPath,
                                                  searchPattern: extension,
                                                  searchOption: SearchOption.AllDirectories)
                                             .OrderBy(keySelector: p => p,
                                                  comparer: StringComparer.Ordinal))
        {
            // File-granularity conditional compilation: skip files gated out for this target.
            if (!Targeting.TargetGate.ShouldCompile(filePath: filePath))
            {
                continue;
            }

            Program? ast = ParseAstOnly(filePath: filePath, cleanParse: out bool cleanParse);
            if (ast is null)
            {
                continue;
            }

            if (cleanParse)
            {
                _parsedStdlib?.Add(filePath: filePath, program: ast);
            }

            string? moduleName = null;
            foreach (ISyntaxTreeNode node in ast.Declarations)
            {
                if (node is ModuleDeclaration md)
                {
                    moduleName = md.Path;
                    break;
                }
            }

            moduleName ??=
                DeriveModuleNameFromPath(filePath: filePath, languageSubdir: subdirectory);
            _resolver.RegisterFile(filePath: filePath, moduleName: moduleName, ast: ast);
        }
    }

    /// <summary>
    /// Parses all sources in the <c>module_paths</c> folders and registers their module names in the resolver index,
    /// mirroring the stdlib pre-scan: a declared module, or the path a header-less file's place in the folder names.
    /// </summary>
    private void PreRegisterLibraryRoots()
    {
        foreach (string libraryRoot in _libraryRoots)
        {
            if (!Directory.Exists(path: libraryRoot))
            {
                continue;
            }

            PreRegisterLibraryRoot(libraryRoot: libraryRoot);
        }
    }

    /// <summary>
    /// Scans one <c>module_paths</c> folder for <c>*.rvr</c> and <c>*.mie</c> sources and registers each into the resolver
    /// index.
    /// </summary>
    private void PreRegisterLibraryRoot(string libraryRoot)
    {
        foreach (string pattern in Builder.Frontends.Languages.SourceGlobs)
        {
            foreach (string filePath in Directory.GetFiles(path: libraryRoot,
                                                      searchPattern: pattern,
                                                      searchOption: SearchOption.AllDirectories)
                                                 .OrderBy(keySelector: p => p,
                                                      comparer: StringComparer.Ordinal))
            {
                TryRegisterLibraryFile(filePath: filePath);
            }
        }
    }

    /// <summary>
    /// Parses a single <c>module_paths</c> source file and registers it in the resolver index when it passes the
    /// build-target gate.
    /// </summary>
    private void TryRegisterLibraryFile(string filePath)
    {
        // File-granularity conditional compilation: skip files gated out for this target.
        if (!Targeting.TargetGate.ShouldCompile(filePath: filePath))
        {
            return;
        }

        Program? ast = ParseAstOnly(filePath: filePath);
        if (ast is null)
        {
            return;
        }

        // A file without a `module` line is the module its place in the folder names (`money/tax.rvr` is Money/Tax).
        string moduleName = ast.Declarations.OfType<ModuleDeclaration>().FirstOrDefault()?.Path ??
                            DeriveModuleFromPath(filePath: filePath);
        _resolver.RegisterFile(filePath: filePath, moduleName: moduleName, ast: ast);
    }

    /// <summary>
    /// A grammar error as a build error. The REAL position is kept (not 1:1) so the caret points at the offending
    /// token, and the grammar code is shown in place of the semantic one.
    /// </summary>
    private static SemanticError ToParseError(GrammarException ex)
    {
        return new SemanticError(Code: SemanticDiagnosticCode.ParseError,
            Message: ex.RawMessage,
            Location: new SourceLocation(FileName: ex.FileName,
                Line: ex.Line > 0
                    ? ex.Line
                    : 1,
                Column: ex.Column > 0
                    ? ex.Column
                    : 1,
                Position: 0))
        {
            GrammarCode = ex.Code.ToCodeString(language: ex.Language), Fix = ex.Fix
        };
    }

    /// <summary>
    /// Parses a file to an AST without language-consistency validation or error accumulation.
    /// Used only for index pre-registration; actual compilation errors surface via <see cref="ParseFile"/>.
    /// </summary>
    private static Program? ParseAstOnly(string filePath)
    {
        return ParseAstOnly(filePath: filePath, cleanParse: out _);
    }

    /// <summary>Parses <paramref name="filePath"/> for the import index. <paramref name="cleanParse"/> tells whether
    /// the parser found no error.</summary>
    private static Program? ParseAstOnly(string filePath, out bool cleanParse)
    {
        cleanParse = false;
        try
        {
            string code = File.ReadAllText(path: filePath);
            Language language = Builder.Frontends.Languages.OfFile(fileName: filePath);
            List<Token> tokens = Builder.Tokenizer.Lexers.Tokenize(source: code, fileName: filePath, language: language);
            // An index scan reads files the build may never use: a file's errors are reported only when it is
            // part of the build (ParseFile).
            var parser = new Parser.Parser(tokens: tokens, language: language, fileName: filePath)
            {
                PrintsErrors = false
            };
            Program program = parser.Parse();
            cleanParse = parser.GetErrors().Count == 0;
            return program;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a file's declared module name from its <c>module</c> line without a full parse.
    /// Used to test directory siblings cheaply before deciding to compile them, so an unrelated or
    /// intentionally-broken file in the same directory is never fully parsed just to be rejected.
    /// Mirrors the manifest's module-name extraction.
    /// </summary>
    private static string? ReadDeclaredModule(string filePath)
    {
        try
        {
            foreach (string line in File.ReadLines(path: filePath))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith(value: "module ",
                        comparisonType: StringComparison.Ordinal))
                {
                    continue;
                }

                string name = trimmed["module ".Length..]
                   .Trim();
                int commentIdx = name.IndexOf(value: '#');
                if (commentIdx >= 0)
                {
                    name = name[..commentIdx]
                       .Trim();
                }

                return name.Length == 0
                    ? null
                    : name;
            }
        }
        catch (IOException)
        {
            // Unreadable file declares no usable module.
        }

        return null;
    }

    /// <summary>
    /// Derives a module name from a file path for stdlib files that lack an explicit module declaration.
    /// Uses the directory path relative to the language subdirectory, with '/' as hierarchy separator.
    /// Files directly in the language root use the filename as their module name.
    /// </summary>
    private string DeriveModuleNameFromPath(string filePath, string languageSubdir)
    {
        try
        {
            string languagePath = Path.GetFullPath(path: Path.Combine(path1: _stdlibRoot,
                path2: languageSubdir));
            string fileDir = Path.GetFullPath(path: Path.GetDirectoryName(path: filePath) ?? "");

            if (!fileDir.StartsWith(value: languagePath,
                    comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFileNameWithoutExtension(path: filePath);
            }

            string relativeDir = fileDir[languagePath.Length..]
               .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return string.IsNullOrEmpty(value: relativeDir)
                ? Path.GetFileNameWithoutExtension(path: filePath)
                : relativeDir.Replace(oldChar: Path.DirectorySeparatorChar, newChar: '/')
                             .Replace(oldChar: Path.AltDirectorySeparatorChar, newChar: '/');
        }
        catch
        {
            return Path.GetFileNameWithoutExtension(path: filePath);
        }
    }
}
