using System.Linq;
using System.Text;
using Builder.Instantiation;
using Builder.Declaration;
using Builder.Targeting;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.LlvmEmit;

/// <summary>
/// LLVM IR code generator for Revare and Mielia.
/// Consumes a fully-typed AST from the semantic analyzer.
/// </summary>
public partial class LlvmEmitter
{
    private const string EntryLabel = "entry:";
    private const string RetVoidInstruction = "  ret void";

    #region Fields

    /// <summary>The type registry from semantic analysis.</summary>
    private readonly TypeRegistry _registry;

    /// <summary>AST bodies for builder-generated derived operators, keyed by RoutineInfo.RegistryKey.</summary>
    private IReadOnlyDictionary<string, Statement> _synthesizedBodies =
        new Dictionary<string, Statement>();

    /// <summary>
    /// Concrete generic memberRoutine bodies from <see cref="Instantiation.Passes.GenericMonomorphizationPass"/>,
    /// keyed by <see cref="TypeModel.Symbols.RoutineInfo.RegistryKey"/>.
    /// Phase B emission iterates this map and emits any body whose
    /// mangled name has been declared in <see cref="_generatedRoutines"/>.
    /// </summary>
    private IReadOnlyDictionary<string, MonomorphizedBody> _instantiatedGenericBodies =
        new Dictionary<string, MonomorphizedBody>();

    /// <summary>
    /// Reachable routine RegistryKeys produced by <c>RoutineReachabilityPass</c>.
    /// When non-empty, Phase A's stdlib body emission gates by this set in addition to
    /// <see cref="_generatedRoutines"/>, preventing the lazy-declaration cascade from
    /// emitting bodies for unreachable routines.
    /// </summary>
    private HashSet<string> _liveRoutineKeys = new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// MANGLED symbol names whose bodies live in the RESIDENT base dylib (resident-JIT incremental,
    /// see <c>internal-wiki/RESIDENT-JIT-INCREMENTAL-V0.5.md</c> §2A/C4). When non-empty, codegen emits
    /// each such routine as an extern <c>declare</c> and SKIPS its <c>define</c> in the per-run delta
    /// module (the resident dylib already exports it), and the over-prune tripwire treats
    /// "referenced-but-not-defined-here" as satisfied for these symbols. EMPTY in the cold/AOT path, so
    /// every gate below is byte-identical to the pre-resident behavior when this is unused.
    /// </summary>
    private HashSet<string> _residentSymbols = new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// True when this routine's body is provided by the resident base dylib and must NOT be re-defined
    /// in the delta module. Short-circuits on the empty set so the cold path pays nothing.
    /// </summary>
    private bool IsResident(string mangledFuncName)
    {
        return _residentSymbols.Count > 0 && _residentSymbols.Contains(item: mangledFuncName);
    }

    /// <summary>
    /// Base-emission mode (resident-JIT incremental Phase 0a, see
    /// <c>internal-wiki/RESIDENT-JIT-INCREMENTAL-V0.5.md</c> §2A.5 / Phase 0a): this generator is
    /// emitting the NON-PRUNED precompiled base (stdlib), not a user program — so it must NOT emit an
    /// <c>@main</c> entry point (the delta module supplies it). Set only by <see cref="GenerateBase"/>.
    /// </summary>
    private bool _baseMode;

    /// <summary>Resident-JIT incremental (B): this module is one routine in a multi-module JIT dylib —
    /// force external linkage on its define + extern the shared runtime trace globals. See
    /// <see cref="LlvmEmitterOptions.ForExternalJitModule"/>.</summary>
    private bool _forExternalJitModule;

    /// <summary>Wrapper type base names for member forwarding in codegen.</summary>
    // These types will eventually all map to an opaque llvm ptr; until then codegen needs this list.
    private static readonly IReadOnlySet<string> WrapperTypeNames = RuntimeContract.WrapperTypes;

    /// <summary>The user program ASTs to generate code for (single-file or multi-file).</summary>
    private readonly List<(Program Program, string FilePath, string Module)> _userPrograms;

    /// <summary>The stdlib programs to include routine bodies from.</summary>
    private readonly List<(Program Program, string FilePath, string Module)> _stdlibPrograms;

    /// <summary>
    /// Type declarations bucketed by kind and sorted lexicographically within each bucket.
    /// Emitted in category order: record -> choice -> variant -> entity -> crashable.
    /// Key = mangled LLVM type name; value = full declaration text (struct line + comment line).
    /// </summary>
    private readonly SortedDictionary<string, string> _typeDeclarationsRecord = new();

    private readonly SortedDictionary<string, string> _typeDeclarationsVariant = new();
    private readonly SortedDictionary<string, string> _typeDeclarationsEntity = new();

    /// <summary>Output buffer for global declarations (constants, presets).</summary>
    private readonly StringBuilder _globalDeclarations = new();

    /// <summary>Output buffer for native/extern function declarations (always emitted).</summary>
    private readonly StringBuilder _functionDeclarations = new();

    /// <summary>
    /// RV function forward declarations keyed by mangled name.
    /// Entries whose name is in <see cref="_generatedRoutineDefs"/> are suppressed at output
    /// time to avoid declare+define conflicts in the same LLVM module.
    /// </summary>
    private readonly Dictionary<string, string> _rfRoutineDeclarations = new();

    /// <summary>Output buffer for function definitions.</summary>
    private readonly StringBuilder _functionDefinitions = new();

    /// <summary>Counter for generating unique temporary variable names.</summary>
    private int _tempCounter;

    /// <summary>Counter for generating unique label names.</summary>
    private int _labelCounter;


    /// <summary>Set of already-generated type declarations to avoid duplicates.</summary>
    private readonly HashSet<string> _generatedTypes = [];

    /// <summary>Set of already-generated function declarations to avoid duplicates.</summary>
    private readonly HashSet<string> _generatedRoutines = [];

    /// <summary>Counter for generating unique string constant names.</summary>
    private int _stringCounter;

    /// <summary>Counter for generating unique C string constant names.</summary>
    private int _cstrCounter;

    /// <summary>Map of string values to their global constant names (for deduplication).</summary>
    private readonly Dictionary<string, string> _stringConstants = new();

    /// <summary>Map of C string values to their global constant names (for deduplication).</summary>
    private readonly Dictionary<string, string> _cstrConstants =
        new(comparer: StringComparer.Ordinal);

    /// <summary>Map of local variable names to their types for the current function.</summary>
    private readonly Dictionary<string, TypeSymbol> _localVariables = new();

    /// <summary>Mielia module-level <c>global</c> variables: source name -&gt; (type, LLVM <c>@global</c>
    /// symbol). Populated by <see cref="GenerateGlobalVariables"/> before routine bodies are emitted;
    /// consulted by the identifier read / assignment / lvalue paths as a fallback after local lookup.</summary>
    private readonly Dictionary<string, (TypeSymbol Type, string Symbol)> _moduleGlobals = new();

    /// <summary>The same globals by module and name: two modules may each have a global of one name, and a
    /// reference that analysis resolved to one of them finds that one's cell.</summary>
    private readonly Dictionary<(string? Module, string Name), (TypeSymbol Type, string Symbol)>
        _moduleGlobalsByModule = new();

    /// <summary>The cell of the global <paramref name="name"/> names, preferring the global analysis resolved it to
    /// (<paramref name="variable"/>) over the last global of that name.</summary>
    private bool TryGetModuleGlobal(string name, VariableInfo? variable, out (TypeSymbol Type, string Symbol) slot)
    {
        if (variable is { IsGlobal: true } &&
            _moduleGlobalsByModule.TryGetValue(key: (variable.Module, name), value: out slot))
        {
            return true;
        }

        // A name a lowering wrote without the variable: the global of the module the routine is in, when it has one.
        if (_currentEmittingRoutine?.Module is { } routineModule &&
            _moduleGlobalsByModule.TryGetValue(key: (routineModule, name), value: out slot))
        {
            return true;
        }

        return _moduleGlobals.TryGetValue(key: name, value: out slot);
    }

    /// <summary>Map of source variable names to unique LLVM variable names (handles shadowing).</summary>
    private readonly Dictionary<string, string> _localVarLlvmNames = new();


    /// <summary>Counter for deduplicating variable names within a function.</summary>
    private readonly Dictionary<string, int> _varNameCounts = new();

    /// <summary>Set of already-generated function definitions to avoid duplicates.</summary>
    // Keyed by mangled name string; a future refactor could key by RoutineInfo instead.
    private readonly HashSet<string> _generatedRoutineDefs = [];

    /// <summary>
    /// The emitted <c>define …</c> header line for each generated routine, keyed by mangled name.
    /// Used at output assembly to assert that a routine's <c>define</c> agrees with any <c>declare</c>
    /// recorded for the same symbol (see <see cref="NormalizeFunctionSignature"/>). A mismatch means
    /// codegen computed the function type two different ways — an internal builder bug that would
    /// otherwise surface as a cryptic <c>llvm-as</c>/<c>opt</c> "call argument type mismatch" far from
    /// the source. We catch it here instead.
    /// </summary>
    private readonly Dictionary<string, string> _generatedRoutineDefHeaders = new();

    /// <summary>
    /// Number of routine bodies actually emitted (the transitive closure referenced from the entry
    /// point). This is the meaningful "how much code did we compile" figure — far smaller than the
    /// registry's total routine count, which holds every stdlib routine available for resolution.
    /// Valid after <see cref="Generate"/> returns.
    /// </summary>
    public int EmittedRoutineCount => _generatedRoutineDefs.Count;

    /// <summary>
    /// Returns a snapshot of the mangled LLVM symbol names this generator actually emitted a
    /// <c>define</c> for. This is the PRODUCER side of the resident/delta split (resident-JIT
    /// incremental): when a base module is codegen'd + JIT'd into the resident dylib, its emitted
    /// symbols become the <c>residentSymbols</c> set fed to the delta build's generator, which then
    /// emits those as extern <c>declare</c>s instead of re-defining them. Valid after
    /// <see cref="Generate"/>.
    /// </summary>
    public IReadOnlyCollection<string> GetEmittedRoutineSymbols()
    {
        return new HashSet<string>(collection: _generatedRoutineDefs.Concat(second: _definedStores),
            comparer: StringComparer.Ordinal);
    }

    /// <summary>The return type of the current function being generated.</summary>
    private TypeSymbol? _currentRoutineReturnType;

    /// <summary>Diagnostic-only: owner-qualified name of the routine currently being emitted.</summary>
    private string? _currentRoutineDiagName;

    /// <summary>
    /// True when the current function returns its value through a hidden <c>ptr sret(%T) %sret</c>
    /// first parameter rather than by value (the ABI Indirect return form of the struct-ABI
    /// boundary-coercion design). When set, every <c>return</c> stores
    /// through <c>%sret</c> and emits <c>ret void</c>.
    /// </summary>
    private bool _currentReturnViaSret;

    /// <summary>
    /// When non-null, the current function's struct return is COERCED to this ABI register type
    /// (e.g. <c>i64</c> / <c>{ i64, i32 }</c>) — the Phase 2 small-struct register form. The header
    /// returns this type and every <c>return</c> reinterprets the struct value into it. Mutually
    /// exclusive with <see cref="_currentReturnViaSret"/>.
    /// </summary>
    private string? _currentReturnCoerceType;

    /// <summary>FreeRoutine-entry alloca instructions emitted once per function.</summary>
    private readonly StringBuilder _currentRoutineEntryAllocas = new();

    /// <summary>Tracks alloca names already emitted for the current function to prevent duplicates.</summary>
    private readonly HashSet<string> _emittedAllocaNames = [];

    /// <summary>Target platform configuration (triple, data layout, page size, etc.).</summary>
    private readonly TargetConfig _target;

    /// <summary>The CPU attributes every routine this module defines carries (see
    /// <see cref="TargetConfig.FunctionAttributes"/>): the same set as Ingrid's Lapila library, so its helpers inline
    /// into Revare code.</summary>
    private string CpuAttributes => _target.FunctionAttributes;

    /// <summary>Requested build optimization mode.</summary>
    private readonly RvBuildMode _buildMode;

    /// <summary>Pointer bit width for the target platform (64 for x86_64, 32 for x86).</summary>
    private readonly int _pointerBitWidth;

    /// <summary>Pointer size in bytes, derived from <see cref="_pointerBitWidth"/>.</summary>
    private readonly int _pointerSizeBytes;

    /// <summary>LLVM target triple for the current platform.</summary>
    private readonly string _targetTriple;

    /// <summary>LLVM data layout string for the current platform.</summary>
    private readonly string _dataLayout;

    /// <summary>Whether the current function being generated is failable (has ! suffix, can return absent).</summary>
    private bool _currentRoutineIsFailable;

    /// <summary>The routine currently being compiled (for source_routine() / source_module() injection).</summary>
    private RoutineInfo? _currentEmittingRoutine;

    #endregion

    #region Constructor

    /// <summary>
    /// Creates a new LLVM code generator for a single user program.
    /// </summary>
    /// <param name="program">The program AST to generate code for.</param>
    /// <param name="registry">The type registry from semantic analysis.</param>
    /// <param name="options">Optional generation settings (stdlib, target, build mode, bodies, keys).</param>
    public LlvmEmitter(Program program, TypeRegistry registry,
        LlvmEmitterOptions? options = null) : this(userPrograms:
        [
            (program, program.Location.FileName, program.Declarations
                                                        .OfType<ModuleDeclaration>()
                                                        .FirstOrDefault()
                                                       ?.Path ?? "")
        ],
        registry: registry,
        options: options)
    {
    }

    /// <summary>
    /// Creates a new LLVM code generator for multiple user programs (multi-file build).
    /// </summary>
    /// <param name="userPrograms">The user program ASTs with file paths and module names.</param>
    /// <param name="registry">The type registry from semantic analysis.</param>
    /// <param name="options">Optional generation settings (stdlib, target, build mode, bodies, keys).</param>
    public LlvmEmitter(List<(Program Program, string FilePath, string Module)> userPrograms,
        TypeRegistry registry, LlvmEmitterOptions? options = null)
    {
        options ??= new LlvmEmitterOptions();
        _target = options.Target ?? TargetConfig.Build;
        if (_target.PointerBitWidth != 64)
        {
            throw new ArgumentException(
                message:
                $"Only 64-bit targets are currently supported (got {_target.PointerBitWidth}).",
                paramName: nameof(options));
        }

        _userPrograms = userPrograms;
        _registry = registry;
        _stdlibPrograms = options.StdlibPrograms ?? [];
        if (options.SynthesizedBodies != null)
        {
            _synthesizedBodies = options.SynthesizedBodies;
        }

        if (options.InstantiatedGenericBodies != null)
        {
            _instantiatedGenericBodies = options.InstantiatedGenericBodies;
        }

        if (options.LiveRoutineKeys is { Count: > 0 })
        {
            _liveRoutineKeys = new HashSet<string>(collection: options.LiveRoutineKeys,
                comparer: StringComparer.Ordinal);
        }

        if (options.ResidentSymbols is { Count: > 0 })
        {
            _residentSymbols = new HashSet<string>(collection: options.ResidentSymbols,
                comparer: StringComparer.Ordinal);
        }

        _forExternalJitModule = options.ForExternalJitModule;
        _buildMode = options.BuildMode;
        _traceFromStack = options.TraceFromStack && ShouldEmitTrace;
        _pointerBitWidth = _target.PointerBitWidth;
        _pointerSizeBytes = _target.PointerBitWidth / 8;
        _targetTriple = _target.Triple;
        _dataLayout = _target.DataLayout;
    }

    #endregion

    #region Helpers

    /// <summary>Whether to emit ig_trace_push/ig_trace_pop calls for stack trace diagnostics.</summary>
    private bool ShouldEmitTrace => Builder.Collection.TraceFrames.Enabled(mode: _buildMode);

    /// <summary>
    /// Whether to emit trace push/pop for the currently-compiled routine.
    /// In Release, @inline routines are excluded — they are implementation details
    /// that inflate the shadow stack without adding navigable frames.
    /// In Debug, all routines are traced.
    /// </summary>
    private bool _traceCurrentRoutine;

    /// <summary>Whether this build reads the crash trace from the stack (Lapila's <c>TraceTable</c>): a traced
    /// routine pushes no frame and updates no place, each of its calls carries its place as its debug location, and
    /// the module lists the traced routines in <c>!lapila.trace</c> for the native toolchain's table.</summary>
    private readonly bool _traceFromStack;

    /// <summary>The traced routines of a build that reads the trace from the stack, by symbol: the name and file their
    /// frames show, and whether a frame names the library instead of a line.</summary>
    private readonly Dictionary<string, (string Name, string File, bool HidesPosition)> _tracedRoutines =
        new(comparer: StringComparer.Ordinal);

    /// <summary>The symbol of the routine being emitted, as its DISubprogram is keyed.</summary>
    private string? _currentRoutineSymbol;

    /// <summary>True while emitting a routine whose frame names the library instead of a file position (a library
    /// routine in a build that shares entities): its frame keeps line 0.</summary>
    private bool _traceHidesPosition;

    /// <summary>Where entities are shared, the library routines whose frames the crash trace leaves out, made on the
    /// first traced routine.</summary>
    private Builder.Collection.LibraryFrames? _libraryFrames;

    /// <summary>Which emitted routines can crash; set before routine definitions are generated.</summary>
    private Builder.Collection.CrashReachability? _crashReachability;

    /// <summary>
    /// Gets the generic definition for a resolved generic type.
    /// </summary>
    internal static TypeSymbol? GetGenericBaseStatic(TypeSymbol type)
    {
        return type switch
        {
            RecordTypeSymbol { GenericDefinition: not null } r => r.GenericDefinition,
            EntityTypeSymbol { GenericDefinition: not null } e => e.GenericDefinition,
            ProtocolTypeSymbol { GenericDefinition: not null } p => p.GenericDefinition,
            _ => null
        };
    }

    /// <summary>
    /// Gets the generic definition's name for a resolved generic type.
    /// Returns null for non-generic or non-resolved types.
    /// </summary>
    private static string? GetGenericBaseName(TypeSymbol type)
    {
        return GetGenericBaseNameStatic(type: type);
    }

    /// <summary>Guarded helper for resolved-generic base-name lookups.</summary>
    internal static string? GetGenericBaseNameStatic(TypeSymbol type)
    {
        return GetGenericBaseStatic(type: type)
          ?.Name;
    }

    #endregion

    #region Public API

    /// <summary>
    /// Generates LLVM IR for the entire program.
    /// </summary>
    /// <returns>The generated LLVM IR as a string.</returns>
    /// <summary>
    /// When true, prints per-phase wall-clock timings to stderr. Set externally before calling
    /// <see cref="Generate"/>. Mirrors the <c>sa-timing</c> manifest flag for codegen visibility.
    /// </summary>
    public bool Timing { get; set; }

    /// <summary>
    /// The manifest executable module (the entry file's module). Selects which <c>start</c> becomes
    /// the program entry when several modules define one (e.g. a test harness importing many
    /// modules). Null/empty for a single-module program, where the sole <c>start</c> is used.
    /// </summary>
    public string? EntryModule { get; init; }

    /// <summary>Generates LLVM IR for all user programs and returns it as a string.</summary>
    public string Generate()
    {
        bool timing = Timing;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        void Mark(string label)
        {
            if (!timing)
            {
                return;
            }

            sw.Stop();
            Console.Error.WriteLine(value: $"[CG] {label}: {sw.ElapsedMilliseconds} ms");
            sw.Restart();
        }

        // Stage 1: Generate all type declarations
        GenerateTypeDeclarations();
        Mark(label: "Stage 1 TypeDeclarations");

        // Stage 1b: Emit Mielia module-level `global` storage before routine bodies reference it.
        GenerateGlobalVariables();
        Mark(label: "Stage 1b GlobalVariables");

        // Stage 2: Generate function declarations (signatures)
        GenerateRoutineDeclarations();
        Mark(label: "Stage 2 RoutineDeclarations");

        // Stage 3: Generate function definitions (bodies)
        _crashReachability = BuildCrashReachability();
        GenerateRoutineDefinitions();
        Mark(label: "Stage 3 RoutineDefinitions");

        // Stage 4: Generate runtime support (if needed)
        GenerateRuntimeSupport();
        Mark(label: "Stage 4 RuntimeSupport");

        // Combine all sections
        string output = BuildOutput();
        Mark(label: "BuildOutput");
        return output;
    }

    /// <summary>
    /// Base-mode emission (resident-JIT incremental Phase 0a): emits the stdlib as a NON-PRUNED
    /// precompiled base — every declared stdlib body, no user code, and NO <c>@main</c> (the delta module
    /// supplies the entry point). Construct this generator with an EMPTY <c>userPrograms</c> and
    /// <c>liveRoutineKeys: null</c> (⇒ empty live set ⇒ the reachability gate is off ⇒ non-pruned). Returns
    /// the base IR plus the mangled symbols it defined — that symbol set becomes the <c>residentSymbols</c>
    /// fed to the delta build's generator (which then emits those as extern <c>declare</c>s via C4). See
    /// <c>internal-wiki/RESIDENT-JIT-INCREMENTAL-V0.5.md</c> §2A.5 / Phase 0a.
    /// </summary>
    public (string ir, IReadOnlyCollection<string> symbols) GenerateBase()
    {
        _baseMode = true;
        string ir = Generate();
        return (ir, GetEmittedRoutineSymbols());
    }

    #endregion

    #region Code Generation Phases

    /// <summary>
    /// Generates LLVM type declarations for all types in the registry.
    /// </summary>
    private void GenerateTypeDeclarations()
    {
        // When reachability ran (real builds), SKIP the broad registry type sweep entirely: every
        // struct that emitted code uses is generated on-demand — records & variants via GetLlvmType,
        // entities & crashables via Get{Entity,Crashable}TypeName at their alloc/access/size sites,
        // and nested by-value field types recursively via EnsureTypeGenerated. The no-reachability
        // config (unit tests without RoutineReachabilityPass) still needs the full sweep.
        if (_liveRoutineKeys.Count != 0)
        {
            return;
        }

        GenerateEntityTypeDeclarations();

        // A crashable is a record (its own category, so the record sweep below does not reach it).
        foreach (TypeSymbol type in _registry.GetTypesByCategory(category: TypeCategory.Crashable))
        {
            if (type is CrashableTypeSymbol crashable)
            {
                GenerateRecordType(record: crashable);
            }
        }

        GenerateRecordTypeDeclarations();

        // Generate variant types (tagged unions -> tag + payload record)
        foreach (TypeSymbol type in _registry.GetTypesByCategory(category: TypeCategory.Variant))
        {
            if (type is VariantTypeSymbol { IsGenericDefinition: false } variant)
            {
                GenerateVariantType(variant: variant);
            }
        }
    }

    /// <summary>Generates struct types for all concrete entity resolutions in the registry.</summary>
    private void GenerateEntityTypeDeclarations()
    {
        foreach (TypeSymbol type in _registry.GetTypesByCategory(category: TypeCategory.Entity))
        {
            // Skip resolutions with unresolved generic parameters at any depth (e.g.
            // List[BTreeSetNode[T]] where T is nested inside a type argument).
            if (type is EntityTypeSymbol { IsGenericDefinition: false } entity &&
                entity.TypeArguments?.Any(predicate: ContainsGenericParameter) != true)
            {
                GenerateEntityType(entity: entity);
            }
        }
    }

    /// <summary>Generates struct types for all concrete record resolutions in the registry.</summary>
    private void GenerateRecordTypeDeclarations()
    {
        foreach (TypeSymbol type in _registry.GetTypesByCategory(category: TypeCategory.Record))
        {
            if (type is RecordTypeSymbol { IsGenericDefinition: false } record &&
                record.TypeArguments?.Any(predicate: t =>
                    ContainsGenericParameter(type: t) || t is ErrorTypeSymbol ||
                    ContainsAbstractProjection(type: t)) != true)
            {
                GenerateRecordType(record: record);
            }
        }
    }

    /// <summary>
    /// Checks if a type contains unresolved generic parameters at any nesting depth.
    /// </summary>
    /// <summary>
    /// True if <paramref name="type"/> is, or contains, an unresolved associated-type projection
    /// ('Me/Value', 'S/Iter'). Such a type is abstract until monomorphization resolves the slot, so
    /// a record instantiation built over it (e.g. Optional[Me/Value] from an abstract protocol memberRoutine
    /// signature) is not emittable LLVM IR and must be skipped at the record-declaration sites.
    /// Kept separate from <see cref="ContainsGenericParameter"/> so routine emission is unaffected.
    /// </summary>
    private static bool ContainsAbstractProjection(TypeSymbol type)
    {
        if (type is AssociatedProjectionTypeSymbol)
        {
            return true;
        }

        return type.TypeArguments?.Any(predicate: ContainsAbstractProjection) == true;
    }

    private static bool ContainsGenericParameter(TypeSymbol type)
    {
        // A buildtime const-generic (`${…}` payload-size splice) that has FOLDED to a literal constant
        // (e.g. the `128` length arg of Array[U64, 128]) is concrete — it mangles to a fixed
        // value and its LLVM layout is fixed. Only a STILL-UNFOLDED one (an expression over an unresolved
        // type param) is non-concrete. Without distinguishing these, a folded-const instance is wrongly
        // treated as generic, so its routine declaration is SKIPPED while its call site still emits the
        // concrete mangled name → "use of undefined value" at LLVM parse (surfaced by the resident-JIT base).
        if (type is BuildtimeConstGenericTypeSymbol cc)
        {
            return !cc.TryFold(resolveTypeParam: _ => null, pointerSize: 8, result: out _);
        }

        if (type is GenericParameterTypeSymbol or ErrorTypeSymbol)
        {
            return true;
        }

        // Protocol self-type ('Me') has no concrete LLVM representation — treat the same as an
        // unresolved generic parameter so that abstract protocol memberRoutine stubs are never declared.
        // Build-time dispatch: concrete implementers emit their own declarations; the abstract
        // stub with 'Me' in its signature is never valid LLVM IR.
        if (type is ProtocolSelfTypeSymbol)
        {
            return true;
        }

        // Types annotated @llvm("...") always map to a fixed LLVM type regardless of type
        // arguments — treat as concrete (e.g. Hijacked[DictEntry[K,V]] -> ptr is valid LLVM IR).
        if (type is RecordTypeSymbol { BackendType: not null })
        {
            return false;
        }

        // A generic DEFINITION type itself (e.g. `RoamManager[T]`, `Guarded[T, P]`) has no concrete
        // layout — its own type parameters are unbound, so its `TypeArguments` are the param placeholders
        // (or null). Treat it as non-concrete so an INSTANCE routine anchored on a generic-def owner (a
        // template like `RoamManager[T].member_type_id`, wrongly demand-collected under its generic-def
        // key) is skipped, not emitted by-value — emitting its `me` param recurses into a generic-def field
        // (`Guarded`) with no LLVM layout and detonates codegen. Concrete instances emit under their own key.
        if (type.IsGenericDefinition)
        {
            return true;
        }

        if (type.TypeArguments == null)
        {
            return false;
        }

        return type.TypeArguments.Any(predicate: ContainsGenericParameter);
    }

    /// <summary>
    /// True if a routine's SIGNATURE (return type or any parameter type) still carries an unresolved
    /// generic parameter — a template that is NOT caught by <see cref="RoutineInfo.IsGenericDefinition"/>
    /// (which only covers a routine's OWN declared type params). Example:
    /// <c>List[Char].from_literal(elements: Array[Char, __Vararg0])</c> — the owner is concrete
    /// but the const-generic array arity <c>__Vararg0</c> is unresolved, so emitting it yields malformed IR
    /// (<c>[__Vararg0 x i32]</c>). The normal (pruned) build never reaches such a routine because it is
    /// never live; base-mode emission (<see cref="_baseMode"/>) has no liveness gate, so it must skip these
    /// explicitly — they are materialized on demand (§2A.5), never in the non-pruned base.
    /// </summary>
    private static bool SignatureHasUnresolvedGeneric(RoutineInfo r)
    {
        if (r.ReturnType is TypeSymbol rt && SignatureTypeIsUnresolved(t: rt))
        {
            return true;
        }

        foreach (ParamInfo p in r.Parameters)
        {
            if (p.Type is TypeSymbol pt && SignatureTypeIsUnresolved(t: pt))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A signature type is unresolved (⇒ a template, not emittable) if it contains a generic parameter or an
    /// unbound variadic arity (VariadicParamDesugar.IsUnboundArity), which a not-yet-instantiated
    /// <c>Array[T, __VarargN]</c> carries as a plain type rather than a <see cref="GenericParameterTypeSymbol"/>.
    /// </summary>
    private static bool SignatureTypeIsUnresolved(TypeSymbol t)
    {
        if (ContainsGenericParameter(type: t))
        {
            return true;
        }

        if (Declaration.VariadicParamDesugar.IsUnboundArity(type: t))
        {
            return true;
        }

        return t.TypeArguments?.Any(predicate: SignatureTypeIsUnresolved) == true;
    }

    /// <summary>
    /// Generates LLVM function declarations (signatures only).
    /// Only emits 'declare' for external routines that don't have bodies.
    /// Routines with bodies (user program and stdlib) are handled by GenerateRoutineDefinitions().
    /// </summary>
    /// <summary>
    /// Emits one zero-initialized LLVM <c>@global</c> per Mielia module-level <c>global</c> declaration
    /// and records the name-&gt;symbol mapping in <see cref="_moduleGlobals"/>. The initializer itself is
    /// NOT emitted here — <c>ModuleGlobalsSynthesisPass</c> moved it into a runtime assignment at the top of
    /// <c>start()</c>, so the storage only needs a zero placeholder. The global's resolved type comes from
    /// the registry (the declaration's initializer was stripped by that injection).
    /// </summary>
    private void GenerateGlobalVariables()
    {
        foreach ((Program program, string _, string module) in _userPrograms)
        {
            string? declaredModule = Builder.Desugaring.ModuleGlobalOrder.ModuleOf(program: program);
            foreach (ISyntaxTreeNode decl in program.Declarations)
            {
                if (decl is not VariableDeclaration { IsGlobal: true } g)
                {
                    continue;
                }

                TypeSymbol? type = (_registry.LookupGlobal(module: declaredModule, name: g.Name) ??
                                    _registry.LookupVariable(name: g.Name))
                                 ?.Type;
                if (type == null)
                {
                    continue; // SA registered every global; skip defensively if absent
                }

                string llvmType = GetValueLlvmType(type: type);
                string qualified = string.IsNullOrEmpty(value: module)
                    ? g.Name
                    : $"{module}.{g.Name}";
                string symbol = $"@\"global.{qualified}\"";

                EmitLine(sb: _globalDeclarations,
                    line: $"{symbol} = global {llvmType} zeroinitializer");
                _moduleGlobals[key: g.Name] = (type, symbol);
                _moduleGlobalsByModule[key: (declaredModule, g.Name)] = (type, symbol);
            }
        }
    }

    private void GenerateRoutineDeclarations()
    {
        // Build set of routine names that have bodies (in user programs or stdlib)
        HashSet<string> routinesWithBodies = CollectRoutinesWithBodies();

        foreach (RoutineInfo routine in _registry.GetAllRoutines()
                                                 .Where(predicate: r =>
                                                      !ShouldSkipRoutineDeclaration(routine: r,
                                                          routinesWithBodies: routinesWithBodies)))
        {
            // Only emit 'declare' for truly external routines
            GenerateRoutineDeclaration(routine: routine);
        }
    }

    /// <summary>Collects the names of routines that have bodies (user program + stdlib).</summary>
    private HashSet<string> CollectRoutinesWithBodies()
    {
        var routinesWithBodies = new HashSet<string>();
        foreach ((Program program, string _, string _) in _userPrograms.Concat(
                     second: _stdlibPrograms))
        {
            foreach (ISyntaxTreeNode decl in program.Declarations)
            {
                if (decl is RoutineDeclaration routine)
                {
                    routinesWithBodies.Add(item: routine.QualifiedName);
                }
            }
        }

        return routinesWithBodies;
    }

    /// <summary>
    /// Whether a routine needs no external <c>declare</c>: generic definitions / unresolved-type /
    /// generic-owner / synthesized / protocol-abstract routines, and non-extern routines that have
    /// an emitted body. C-externs are always declared (they never have an RV body and their bare
    /// symbol can collide with a same-named RV wrapper overload).
    /// </summary>
    private static bool ShouldSkipRoutineDeclaration(RoutineInfo routine,
        HashSet<string> routinesWithBodies)
    {
        if (routine.IsGenericDefinition || HasErrorTypes(routine: routine) ||
            routine.OwnerType is { IsGenericDefinition: true } or GenericParameterTypeSymbol ||
            routine.IsSynthesized || routine.OwnerType is ProtocolTypeSymbol)
        {
            return true;
        }

        // C-externs are declared unconditionally (declarations dedupe by symbol name).
        if (routine.CallingConvention == "C")
        {
            return false;
        }

        // Skip routines that have bodies (emitted as 'define' in GenerateRoutineDefinitions).
        string fullName = routine.OwnerType != null
            ? $"{routine.OwnerType.Name}.{routine.Name}"
            : routine.Name;
        return routinesWithBodies.Contains(item: routine.Name) ||
               routinesWithBodies.Contains(item: fullName);
    }

    /// <summary>
    /// Checks if a routine has any error types in its signature.
    /// </summary>
    private static bool HasErrorTypes(RoutineInfo routine)
    {
        // Check return type
        if (routine.ReturnType?.Category == TypeCategory.Error)
        {
            return true;
        }

        // Check parameter types
        foreach (ParamInfo param in routine.Parameters)
        {
            if (param.Type.Category == TypeCategory.Error)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Generates LLVM function definitions (with bodies).
    /// Includes both user program routines and stdlib routines (for intrinsics).
    /// </summary>
    /// <summary>
    /// Which routines about to be emitted can crash (see <see cref="Builder.Collection.CrashReachability"/>):
    /// only those get a stack-trace frame.
    /// </summary>
    private Builder.Collection.CrashReachability BuildCrashReachability()
    {
        var reach = new Builder.Collection.CrashReachability();
        foreach ((Program userProgram, string _, string _) in _userPrograms)
        {
            foreach (ISyntaxTreeNode decl in userProgram.Declarations)
            {
                if (decl is RoutineDeclaration { ResolvedInfo: { } info } routine)
                {
                    reach.Add(routine: info, body: routine.Body);
                }
            }
        }

        foreach ((string _, MonomorphizedBody body) in _instantiatedGenericBodies)
        {
            reach.Add(routine: body.Info, body: body.Ast.Body);
        }

        return reach;
    }

    private void GenerateRoutineDefinitions()
    {
        // First, generate user program routines (these take priority)
        foreach ((Program userProgram, string _, string userModule) in _userPrograms)
        {
            foreach (ISyntaxTreeNode decl in userProgram.Declarations)
            {
                if (decl is RoutineDeclaration routine)
                {
                    GenerateRoutineDefinition(routine: routine, moduleContext: userModule);
                }
            }
        }

        // DUMB TRANSLATOR (big-bang): codegen makes NO liveness/set/resolution decision. The step before
        // codegen — the demand collector (RoutineCollectionPass) — materialized EVERY body to emit into
        // `_instantiatedGenericBodies` (reached stdlib + monomorphized + synthesized + wrapper-forwarder,
        // each pre-resolved). Codegen just translates that one set to IR: no Phase-A stdlib resolution,
        // no per-body liveness gate, no `_referencedKeys` fixpoint, no per-owner synthesis at emission.
        // The only checks below are correctness bookkeeping (don't define a symbol twice; a resident body
        // lives in the base dylib; an empty sentinel is not a real body) — not decisions about WHAT exists.
        foreach ((string _, MonomorphizedBody body) in _instantiatedGenericBodies)
        {
            string instFuncName = MangleRoutineName(routine: body.Info);
            if (_generatedRoutineDefs.Contains(item: instFuncName) ||
                IsResident(mangledFuncName: instFuncName))
            {
                continue;
            }

            // A body anchored on a generic-DEFINITION owner (a template like `RoamManager[T].member_type_id`
            // or `Array[T, N].member_type_id` wrongly demand-collected under its generic-def key, not a
            // concrete instance) has no concrete `me` layout — emitting its param list recurses into an
            // unbound/generic-def field type with no LLVM layout and detonates codegen. `IsGenericDefinition`
            // is the precise "this is a template" signal (unlike ContainsGenericParameter, which early-returns
            // concrete for an `@llvm`-backed generic def like `Array[T, N]`). Skip it (correctness bookkeeping,
            // like the sentinel/resident skips above); concrete instances still emit under their own key. The
            // non-synthesized branch's GenerateRoutineDefinition applies the same guard via ShouldSkipRoutine.
            if (body.Info.OwnerType is { IsGenericDefinition: true })
            {
                continue;
            }

            // A pseudo-instance whose const-generic arg is a still-symbolic buildtime splice
            // (`Array[U8, ${buildtime}]` — an SoA/emittable column carrying the owner's own `N`): its `N`
            // never folds, so emitting the SYNTHESIZED body (which bypasses ShouldSkipRoutineDefinition)
            // errors "Unknown identifier N". `IsGenericDefinition` misses it (it has concrete-looking type
            // args), so also skip an owner carrying an unfolded buildtime type arg. The real FOLDED instance
            // (`Array[U8, 63]`) still emits under its own key. Mirrors the seed guard in
            // GenericMonomorphizationPass.SeedLifecycleHooks.
            if (body.Info.OwnerType?.TypeArguments?.Any(
                    predicate: a => a is BuildtimeConstGenericTypeSymbol) == true)
            {
                continue;
            }

            if (body.IsSynthesized)
            {
                if (body.Ast.Body is BlockStatement { Statements.Count: 0 })
                {
                    continue; // sentinel, not a body
                }

                _generatedRoutineDefs.Add(item: instFuncName);
                _generatedRoutines.Add(item: instFuncName);
                EmitSynthesizedBodyFromAst(routine: body.Info,
                    funcName: instFuncName,
                    body: body.Ast.Body);
            }
            else
            {
                GenerateRoutineDefinition(routine: body.Ast, preResolvedInfo: body.Info);
            }
        }
    }


    /// <summary>
    /// Generates runtime support functions.
    /// External("C") routines from NativeDeclarations.rvr are declared via GenerateRoutineDeclarations().
    /// </summary>
    private static void GenerateRuntimeSupport()
    {
        // No-op: external("C") routines are handled by GenerateRoutineDeclarations()
        // via the TypeRegistry (registered from NativeDeclarations.rvr).
    }

    /// <summary>
    /// Builds the final output by combining all sections.
    /// </summary>
    /// <returns>The complete LLVM IR module.</returns>
    private string BuildOutput()
    {
        var output = new StringBuilder();

        // Module header
        output.AppendLine(value: "; ModuleID = 'revare_module'");
        output.AppendLine(value: "source_filename = \"revare_module\"");
        output.AppendLine(handler: $"target datalayout = \"{_dataLayout}\"");
        output.AppendLine(handler: $"target triple = \"{_targetTriple}\"");
        output.AppendLine();

        AppendTypeDeclarations(output: output);

        // Global declarations
        if (_globalDeclarations.Length > 0)
        {
            output.AppendLine(value: "; Global declarations");
            output.Append(value: _globalDeclarations);
            output.AppendLine();
        }

        // Native/extern function declarations (always emitted)
        if (_functionDeclarations.Length > 0)
        {
            output.AppendLine(value: "; FreeRoutine declarations");
            output.Append(value: _functionDeclarations);
        }

        AppendRvForwardDeclarations(output: output);

        // Shadow-stack helpers, in every mode: System's crash_report reads the trace through the accessors
        // (a build without a trace pushes nothing, so its depth stays 0).
        // A DELTA build (resident base present, not the base itself) must REFERENCE the base's shared
        // trace TLS globals as extern, not re-define them — else the base+delta JIT combine hits a
        // duplicate-definition of `__emutls_v._ig_trace_stack`. Base/normal-cold builds define them.
        AppendShadowStackHelpers(output: output,
            deltaMode: _forExternalJitModule || (_residentSymbols.Count > 0 && !_baseMode));

        // FreeRoutine definitions
        if (_functionDefinitions.Length > 0)
        {
            output.AppendLine(value: "; FreeRoutine definitions");
            output.Append(value: _functionDefinitions);
        }

        // The dispatch on caught errors, one function per member a caught error is asked for.
        output.Append(value: _crashableDispatchDefinitions);
        if (_usesFailureMold)
        {
            // Ingrid's: the mold of the flow running here, where a failure is written while it flies. It is declared
            // memory(none): for one flow it always gives the same mold (a coroutine keeps its own, a thread made by C
            // gets its own at its first call and keeps it), so to the program it is a constant read of where the
            // flow is. An unmarked call would make LLVM assume it changes the program's globals, and `nocallback`,
            // which would also say it doesn't, is dropped by llvm-link. Then every path through a failure reloads
            // the trace depth, and a loop with a check in it keeps the depth in flight on its success path too (a
            // composite check in Mielia ran 5.5 ns instead of 3.5 ns, a chain of three 12 ns instead of 7.7 ns).
            output.AppendLine(value: "declare ptr @ig_failure_mold() nounwind cold nofree nosync memory(none)");
            output.AppendLine();
            // A throw: notes the failure and gives its number, with the bit that says the crashable is in the mold,
            // and the mold the crashable goes into.
            output.AppendLine(value: $"define private {{ i64, ptr }} @_ig_failure_throw() noinline cold {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  %seq = call i64 @_ig_failure_note()");
            output.AppendLine(value: $"  %flagged = or i64 %seq, {FailureInMold}");
            output.AppendLine(value: "  %mold = call ptr @ig_failure_mold()");
            output.AppendLine(value: "  %number = insertvalue { i64, ptr } poison, i64 %flagged, 0");
            output.AppendLine(value: "  %both = insertvalue { i64, ptr } %number, ptr %mold, 1");
            output.AppendLine(value: "  ret { i64, ptr } %both");
            output.AppendLine(value: "}");
        }

        AppendRecoverEntryTable(output: output);

        AppendMainEntryPoint(output: output);

        // Normalize to Unix line endings (clang/LLVM requires LF, not CRLF)
        string normalized = output.ToString()
                                  .Replace(oldValue: "\r\n", newValue: "\n")
                                  .Replace(oldValue: "\r", newValue: "\n");
        output.Clear().Capacity = 0;
        // The passes below read and write the module as lines, so a pass copies only the lines it changes.
        List<string> lines = IrLineWriter.Lines(text: normalized);
        normalized = null!;
        // TBAA first (tags loads/stores), then line-tables debug info (tags instructions + define
        // headers). Both are text post-passes that append their own metadata block; DI numbers itself
        // above TBAA's fixed !0..!22. ApplyDebugInfo is a no-op outside debug builds.
        lines = ApplyTbaa(lines: lines);
        lines = ApplyDebugInfo(lines: lines);
        lines = ApplyLargeAggregateCopies(lines: lines);
        lines = ApplyLargeAggregateBuilds(lines: lines);
        lines = ApplyLargeAggregateFieldReads(lines: lines);
        DropUnusedDeclarations(lines: lines);
        return string.Join(separator: '\n', values: lines);
    }

    /// <summary>
    /// The module without the <c>declare</c> lines no other line refers to. Every routine the registry knows and has no
    /// body here is declared up front, about 800 of them for a one-line program, and the JIT parsed them all on every
    /// run. A declaration nothing uses changes nothing in the module. The lines are changed in place.
    /// </summary>
    private static void DropUnusedDeclarations(List<string> lines)
    {
        var used = new HashSet<string>(comparer: StringComparer.Ordinal);
        var declared = new List<(int Line, string Symbol)>();
        for (int index = 0; index < lines.Count; index++)
        {
            string line = lines[index: index];
            // Metadata lines name no routine.
            if (line.Length == 0 || line[index: 0] == '!')
            {
                continue;
            }

            bool isDeclare = line.StartsWith(value: "declare ", comparisonType: StringComparison.Ordinal);
            bool first = true;
            for (int at = line.IndexOf(value: '@');
                 at >= 0;
                 at = at + 1 < line.Length ? line.IndexOf(value: '@', startIndex: at + 1) : -1)
            {
                (string symbol, int after) = SymbolAt(ir: line, at: at, end: line.Length);
                if (symbol.Length == 0)
                {
                    continue;
                }

                if (isDeclare && first)
                {
                    declared.Add(item: (index, symbol));
                }
                else
                {
                    used.Add(item: symbol);
                }

                first = false;
                at = after - 1;
            }
        }

        var dropped = new HashSet<int>();
        foreach ((int line, string symbol) in declared)
        {
            if (!used.Contains(item: symbol))
            {
                dropped.Add(item: line);
            }
        }

        if (dropped.Count == 0)
        {
            return;
        }

        // A dropped line goes with the '\n' after it. The last line has none, so it is left empty.
        int kept = 0;
        for (int index = 0; index < lines.Count; index++)
        {
            if (!dropped.Contains(item: index))
            {
                lines[index: kept++] = lines[index: index];
            }
            else if (index == lines.Count - 1)
            {
                lines[index: kept++] = "";
            }
        }

        lines.RemoveRange(index: kept, count: lines.Count - kept);
    }

    /// <summary>The symbol named at <paramref name="at"/> (an <c>@</c>): a quoted name or a bare one, and where it
    /// ends. Empty when no name follows.</summary>
    private static (string Symbol, int After) SymbolAt(string ir, int at, int end)
    {
        int i = at + 1;
        if (i < end && ir[index: i] == '"')
        {
            int close = ir.IndexOf(value: '"', startIndex: i + 1, count: end - i - 1);
            return close < 0
                ? ("", i)
                : (ir.Substring(startIndex: i + 1, length: close - i - 1), close + 1);
        }

        int j = i;
        while (j < end && (char.IsLetterOrDigit(c: ir[index: j]) || ir[index: j] is '_' or '.' or '$' or '-'))
        {
            j++;
        }

        return (ir.Substring(startIndex: i, length: j - i), j);
    }

    /// <summary>
    /// Appends the type-declaration block (record -> variant -> entity -> closure, each
    /// bucket already name-sorted), skipping empty buckets and the header when no types exist.
    /// </summary>
    private void AppendTypeDeclarations(StringBuilder output)
    {
        bool anyTypes = _typeDeclarationsRecord.Count > 0 || _typeDeclarationsVariant.Count > 0 ||
                        _typeDeclarationsEntity.Count > 0;
        if (!anyTypes)
        {
            return;
        }

        output.AppendLine(value: "; Type declarations");

        void EmitTypeSection(string header, SortedDictionary<string, string> bucket)
        {
            if (bucket.Count == 0)
            {
                return;
            }

            output.AppendLine(handler: $"; -- {header} --");
            foreach (string decl in bucket.Values)
            {
                output.Append(value: decl);
            }
        }

        EmitTypeSection(header: "records", bucket: _typeDeclarationsRecord);
        EmitTypeSection(header: "variants", bucket: _typeDeclarationsVariant);
        EmitTypeSection(header: "entities", bucket: _typeDeclarationsEntity);
        output.AppendLine();
    }

    /// <summary>
    /// Appends the RV function forward declarations, skipping any symbol that now has a definition
    /// (define wins). A symbol with BOTH a declare and a define is an RV routine, so the two MUST
    /// describe the same function type — the signatures are asserted equal before the declare is
    /// dropped (a mismatch is an internal codegen bug).
    /// </summary>
    private void AppendRvForwardDeclarations(StringBuilder output)
    {
        foreach ((string name, string line) in _rfRoutineDeclarations)
        {
            if (!_generatedRoutineDefs.Contains(item: name))
            {
                output.AppendLine(value: line);
                continue;
            }

            if (_generatedRoutineDefHeaders.TryGetValue(key: name, value: out string? defHeader))
            {
                AssertDeclareDefineAgree(name: name, declLine: line, defHeader: defHeader);
            }
        }
    }

    /// <summary>Throws when a routine's forward declaration and emitted body disagree on type.</summary>
    private static void AssertDeclareDefineAgree(string name, string declLine, string defHeader)
    {
        string declSig = NormalizeFunctionSignature(header: declLine);
        string defSig = NormalizeFunctionSignature(header: defHeader);
        if (declSig == defSig)
        {
            return;
        }

        throw new InvalidOperationException(
            message: $"Codegen bug: declare/define signature mismatch for @{name}.\n" +
                     $"  declare: {declSig}  ({declLine.Trim()})\n" +
                     $"  define : {defSig}  ({defHeader.Trim()})\n" +
                     "The forward declaration and the emitted body disagree on the routine type. " +
                     "This is an internal builder error — the conversion/mangling path that built " +
                     "the declare differs from the one that built the define.");
    }

    /// <summary>
    /// Appends the inline shadow-stack helpers (push/pop/update-loc, and the two accessors System's
    /// crash_report reads the trace through). A 32-entry power-of-2 ring; indices mask with AND so
    /// push/pop stay branchless.
    /// </summary>
    private void AppendShadowStackHelpers(StringBuilder output, bool deltaMode = false)
    {
        // Ingrid's library reads a trace from the stack through Lapila's table, which only a build that reads the
        // trace from the stack writes (the native toolchain). Elsewhere (the JIT, a shadow stack) an empty table
        // stands in, so its unused readers still link. The table's zero section count keeps the reader off the
        // chains and frames, yet each holds one zeroed entry instead of none: the resident base object is compiled
        // with -fdata-sections, which gives each global its own section, and on Windows the JIT's linker (RuntimeDyld)
        // does not load a COFF section of size zero, so a symbol defined in one resolves to address 0 and the link
        // of Ingrid's object, which refers to it, stops with "Program used external function ... which could not be
        // resolved". The base or the whole module defines them and a delta refers to the base's. They are not weak:
        // COFF names a weak definition's default after the first external symbol of the object, and when that is a
        // thread-local's emulated TLS variable (`__emutls_v._ig_trace_depth`) the Windows JIT can't materialize it.
        if (!_traceFromStack)
        {
            string linkage = deltaMode ? "external" : "";
            string init = deltaMode ? "" : " zeroinitializer";
            output.AppendLine(value: $"@lapila_trace_table = {linkage} constant [2 x i32]{init}");
            output.AppendLine(value: $"@lapila_trace_chains = {linkage} constant [1 x {{ i32, i32 }}]{init}");
            output.AppendLine(value: $"@lapila_trace_frames = {linkage} constant [1 x {{ ptr, ptr, i32, i32 }}]{init}");
        }

        if (deltaMode)
        {
            AppendShadowStackForwarders(output: output);
            return;
        }

        output.AppendLine(value: "; Shadow stack (inline — no DLL call)");
        output.AppendLine(
            value:
            "@_ig_trace_stack = thread_local global [32 x { ptr, ptr, i32, i32 }] zeroinitializer");
        output.AppendLine(value: "@_ig_trace_depth = thread_local global i32 0");

        output.AppendLine();
        // push helper — branchless: mask index to [0,31] with AND. It gives the frame's ring slot, which the
        // routine keeps for its location updates: a frame stays at its slot for its whole life (a coroutine's trace
        // moves to another thread at the same ring positions, see _ig_trace_exchange), so an update is two stores.
        output.AppendLine(
            value:
            $"define private i64 @_ig_trace_push(ptr %r, ptr %f, i32 %ln, i32 %col) alwaysinline {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(value: "  %d = load i32, ptr @_ig_trace_depth");
        output.AppendLine(value: "  %idx32 = and i32 %d, 31");
        output.AppendLine(value: "  %idx = zext i32 %idx32 to i64");
        output.AppendLine(
            value:
            "  %slot = getelementptr inbounds [32 x { ptr, ptr, i32, i32 }], ptr @_ig_trace_stack, i64 0, i64 %idx");
        output.AppendLine(
            value:
            "  %p0 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %slot, i32 0, i32 0");
        output.AppendLine(value: "  store ptr %r, ptr %p0");
        output.AppendLine(
            value:
            "  %p1 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %slot, i32 0, i32 1");
        output.AppendLine(value: "  store ptr %f, ptr %p1");
        output.AppendLine(
            value:
            "  %p2 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %slot, i32 0, i32 2");
        output.AppendLine(value: "  store i32 %ln, ptr %p2");
        output.AppendLine(
            value:
            "  %p3 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %slot, i32 0, i32 3");
        output.AppendLine(value: "  store i32 %col, ptr %p3");
        output.AppendLine(value: "  %nd = add i32 %d, 1");
        output.AppendLine(value: "  store i32 %nd, ptr @_ig_trace_depth");
        output.AppendLine(value: "  ret i64 %idx");
        output.AppendLine(value: "}");
        output.AppendLine();
        // pop helper — branchless: depth is always > 0 when pop is called (paired with push)
        output.AppendLine(value: $"define private void @_ig_trace_pop() alwaysinline {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(value: "  %d = load i32, ptr @_ig_trace_depth");
        output.AppendLine(value: "  %nd = add i32 %d, -1");
        output.AppendLine(value: "  store i32 %nd, ptr @_ig_trace_depth");
        output.AppendLine(value: RetVoidInstruction);
        output.AppendLine(value: "}");
        output.AppendLine();
        // update-loc helper — overwrites the line/col of the routine's own frame, at the slot its push gave.
        // Emitted before each call so the trace reflects the call's source line.
        output.AppendLine(
            value: $"define private void @_ig_trace_update_loc(i64 %slot, i32 %ln, i32 %col) alwaysinline {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(
            value:
            "  %frame = getelementptr inbounds [32 x { ptr, ptr, i32, i32 }], ptr @_ig_trace_stack, i64 0, i64 %slot");
        output.AppendLine(
            value:
            "  %p2 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %frame, i32 0, i32 2");
        output.AppendLine(value: "  store i32 %ln, ptr %p2");
        output.AppendLine(
            value:
            "  %p3 = getelementptr inbounds { ptr, ptr, i32, i32 }, ptr %frame, i32 0, i32 3");
        output.AppendLine(value: "  store i32 %col, ptr %p3");
        output.AppendLine(value: RetVoidInstruction);
        output.AppendLine(value: "}");
        output.AppendLine();
        // accessors — System's crash_report (LLVM::trace_depth / LLVM::trace_frames) reads the trace here
        if (_traceFromStack)
        {
            // Read from the stack (Ingrid's lapila_trace_fill_ring): reading the depth walks the calling flow's frames
            // and fills the ring as a shadow stack of that depth would hold them.
            output.AppendLine(value: "declare i32 @lapila_trace_fill_ring(ptr)");
            output.AppendLine(value: $"define private i32 @_ig_trace_get_depth() {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  %d = call i32 @lapila_trace_fill_ring(ptr @_ig_trace_stack)");
            output.AppendLine(value: "  ret i32 %d");
            output.AppendLine(value: "}");
            output.AppendLine();
            // Every reader asks for the depth first, which filled the ring: the frames are read without a second walk
            // (a stack overflow's report reads them many times over a deep stack).
            output.AppendLine(value: $"define private ptr @_ig_trace_get_frames() {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  ret ptr @_ig_trace_stack");
            output.AppendLine(value: "}");
            output.AppendLine();
            // Nothing to move between coroutines: each reads its own stack.
            output.AppendLine(value: $"define private void @_ig_trace_exchange(ptr %area) {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: RetVoidInstruction);
            output.AppendLine(value: "}");
            output.AppendLine();
        }
        else
        {
            output.AppendLine(value: $"define private i32 @_ig_trace_get_depth() alwaysinline {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  %d = load i32, ptr @_ig_trace_depth");
            output.AppendLine(value: "  ret i32 %d");
            output.AppendLine(value: "}");
            output.AppendLine();
            output.AppendLine(value: $"define private ptr @_ig_trace_get_frames() alwaysinline {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  ret ptr @_ig_trace_stack");
            output.AppendLine(value: "}");
            output.AppendLine();
            AppendTraceExchange(output: output);
        }
        AppendFailureRing(output: output);

        // The innermost frame alone, for the AccessManager's place of each access: read from the stack, the walk
        // stops at the first frame.
        output.AppendLine(value: $"define private i32 @_ig_trace_get_innermost(ptr %out) {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        if (_traceFromStack)
        {
            output.AppendLine(value: "  %found = call i32 @lapila_trace_innermost(ptr %out)");
            output.AppendLine(value: "  ret i32 %found");
        }
        else
        {
            output.AppendLine(value: "  %d = load i32, ptr @_ig_trace_depth");
            output.AppendLine(value: "  %none = icmp sle i32 %d, 0");
            output.AppendLine(value: "  br i1 %none, label %empty, label %copy");
            output.AppendLine(value: "empty:");
            output.AppendLine(value: "  ret i32 0");
            output.AppendLine(value: "copy:");
            output.AppendLine(value: "  %top = sub i32 %d, 1");
            output.AppendLine(value: "  %idx32 = and i32 %top, 31");
            output.AppendLine(value: "  %idx = zext i32 %idx32 to i64");
            output.AppendLine(handler: $"  %slot = getelementptr inbounds {TraceRingType}, ptr @_ig_trace_stack, i64 0, i64 %idx");
            output.AppendLine(value: "  %frame = load { ptr, ptr, i32, i32 }, ptr %slot");
            output.AppendLine(value: "  store { ptr, ptr, i32, i32 } %frame, ptr %out");
            output.AppendLine(value: "  ret i32 1");
        }

        output.AppendLine(value: "}");
        output.AppendLine();
        if (_traceFromStack)
        {
            output.AppendLine(value: "declare i32 @lapila_trace_innermost(ptr)");
        }

        // Exported entry points for the modules that do not own the stack (see AppendShadowStackForwarders).
        foreach ((string name, string returns, string parameters, string arguments) in ShadowStackHelpers)
        {
            output.AppendLine(value: $"define {returns} @{name}_shared({parameters}) {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: ForwardingCall(returns: returns, callee: name, arguments: arguments));
            output.AppendLine(value: "}");
            output.AppendLine();
        }
    }

    /// <summary>The shadow-stack helpers as (name, LLVM return type, parameter list, forwarded argument list).</summary>
    private static readonly (string Name, string Returns, string Parameters, string Arguments)[] ShadowStackHelpers =
    [
        ("_ig_trace_push", "i64", "ptr %r, ptr %f, i32 %ln, i32 %col", "ptr %r, ptr %f, i32 %ln, i32 %col"),
        ("_ig_trace_pop", "void", "", ""),
        ("_ig_trace_update_loc", "void", "i64 %slot, i32 %ln, i32 %col", "i64 %slot, i32 %ln, i32 %col"),
        ("_ig_trace_get_depth", "i32", "", ""),
        ("_ig_trace_get_frames", "ptr", "", ""),
        ("_ig_trace_exchange", "void", "ptr %area", "ptr %area"),
        ("_ig_failure_note", "i64", "", ""),
        ("_ig_failure_get_frames", "ptr", "i64 %seq", "i64 %seq"),
        ("_ig_failure_get_depth", "i32", "i64 %seq", "i64 %seq"),
        ("_ig_trace_get_innermost", "i32", "ptr %out", "ptr %out")
    ];

    /// <summary>The trace ring: 32 frames of (routine name, file, line, column).</summary>
    private const string TraceRingType = "[32 x { ptr, ptr, i32, i32 }]";

    /// <summary>A trace kept aside (the runtime's <c>TraceArea</c>, one in each coroutine): the depth, then the ring.</summary>
    private const string TraceAreaType = "{ i32, " + TraceRingType + " }";

    /// <summary>
    /// <c>_ig_trace_exchange(area)</c> swaps the thread's trace with a <c>TraceArea</c>: the runtime calls it on the way
    /// into a coroutine and on the way back (ig_set_trace_exchange), so the thread's trace is always the running
    /// coroutine's, on whichever thread it goes on after a park. Only the live frames are moved (a coroutine's trace is
    /// a few frames deep), each at its ring position, through a copy on the stack.
    /// </summary>
    private void AppendTraceExchange(StringBuilder output)
    {
        const string frame = "{ ptr, ptr, i32, i32 }";
        output.AppendLine(value: $"define private void @_ig_trace_copy_live(ptr %dst, ptr %src, i32 %depth) alwaysinline {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(value: "  %big = icmp sgt i32 %depth, 32");
        output.AppendLine(value: "  %capped = select i1 %big, i32 32, i32 %depth");
        output.AppendLine(value: "  %any = icmp sgt i32 %capped, 0");
        output.AppendLine(value: "  br i1 %any, label %copy, label %done");
        output.AppendLine(value: "copy:");
        output.AppendLine(value: "  %k = phi i32 [ 0, %entry ], [ %k1, %copy ]");
        output.AppendLine(value: "  %top = sub i32 %depth, 1");
        output.AppendLine(value: "  %at = sub i32 %top, %k");
        output.AppendLine(value: "  %idx32 = and i32 %at, 31");
        output.AppendLine(value: "  %idx = zext i32 %idx32 to i64");
        output.AppendLine(handler: $"  %from = getelementptr inbounds {TraceRingType}, ptr %src, i64 0, i64 %idx");
        output.AppendLine(handler: $"  %to = getelementptr inbounds {TraceRingType}, ptr %dst, i64 0, i64 %idx");
        output.AppendLine(handler: $"  %frame = load {frame}, ptr %from");
        output.AppendLine(handler: $"  store {frame} %frame, ptr %to");
        output.AppendLine(value: "  %k1 = add i32 %k, 1");
        output.AppendLine(value: "  %more = icmp slt i32 %k1, %capped");
        output.AppendLine(value: "  br i1 %more, label %copy, label %done");
        output.AppendLine(value: "done:");
        output.AppendLine(value: RetVoidInstruction);
        output.AppendLine(value: "}");
        output.AppendLine();
        output.AppendLine(value: $"define private void @_ig_trace_exchange(ptr %area) {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(handler: $"  %held = alloca {TraceRingType}");
        output.AppendLine(value: "  %td = load i32, ptr @_ig_trace_depth");
        output.AppendLine(value: "  %ad = load i32, ptr %area");
        output.AppendLine(handler: $"  %ring = getelementptr inbounds {TraceAreaType}, ptr %area, i32 0, i32 1");
        output.AppendLine(value: "  call void @_ig_trace_copy_live(ptr %held, ptr @_ig_trace_stack, i32 %td)");
        output.AppendLine(value: "  call void @_ig_trace_copy_live(ptr @_ig_trace_stack, ptr %ring, i32 %ad)");
        output.AppendLine(value: "  call void @_ig_trace_copy_live(ptr %ring, ptr %held, i32 %td)");
        output.AppendLine(value: "  store i32 %ad, ptr @_ig_trace_depth");
        output.AppendLine(value: "  store i32 %td, ptr %area");
        output.AppendLine(value: RetVoidInstruction);
        output.AppendLine(value: "}");
        output.AppendLine();
    }

    /// <summary>One failure the thread remembers: its number, the depth of the trace when it was thrown, and the trace's
    /// 32 frames (System's <c>Crashables.thrown_trace_frames</c> / <c>thrown_trace_depth</c> read it).</summary>
    private const string FailureEntryType = "{ i64, i32, " + TraceRingType + " }";

    /// <summary>How many failures the program remembers where they were thrown: the most recent ones, from any thread
    /// (a failure a Work threw is reported where it is retrieved, on another thread).</summary>
    private const int FailureRingSize = 64;

    /// <summary>
    /// The ring of recent failures, one for the program: when a crashable lands in a carrier, <c>_ig_failure_note</c>
    /// copies the thread's trace into the entry its new number picks (unique, never 0) and gives the number, which the
    /// carrier's <c>Crashables</c> keeps. A report of the error thrown again (on any thread) finds the trace by the
    /// number, or reports none when later failures took its place. Nothing is allocated.
    /// </summary>
    private void AppendFailureRing(StringBuilder output)
    {
        output.AppendLine(handler: $"@_ig_failure_ring = global [{FailureRingSize} x {FailureEntryType}] zeroinitializer");
        output.AppendLine(value: "@_ig_failure_count = global i64 0");
        output.AppendLine();
        output.AppendLine(value: $"define private i64 @_ig_failure_note() {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(value: "  %prev = atomicrmw add ptr @_ig_failure_count, i64 1 monotonic");
        output.AppendLine(value: "  %seq = add i64 %prev, 1");
        output.AppendLine(handler: $"  %slot = and i64 %prev, {FailureRingSize - 1}");
        output.AppendLine(handler: $"  %slotPtr = getelementptr inbounds [{FailureRingSize} x {FailureEntryType}], ptr @_ig_failure_ring, i64 0, i64 %slot");
        output.AppendLine(handler: $"  %seqPtr = getelementptr inbounds {FailureEntryType}, ptr %slotPtr, i32 0, i32 0");
        output.AppendLine(value: "  store atomic i64 0, ptr %seqPtr release, align 8");
        output.AppendLine(handler: $"  %depthPtr = getelementptr inbounds {FailureEntryType}, ptr %slotPtr, i32 0, i32 1");
        output.AppendLine(handler: $"  %framesPtr = getelementptr inbounds {FailureEntryType}, ptr %slotPtr, i32 0, i32 2");
        if (_traceFromStack)
        {
            // The trace read from the stack goes straight into the entry's ring.
            output.AppendLine(value: "  %d = call i32 @lapila_trace_fill_ring(ptr %framesPtr)");
            output.AppendLine(value: "  store i32 %d, ptr %depthPtr");
        }
        else
        {
            output.AppendLine(value: "  %d = load i32, ptr @_ig_trace_depth");
            output.AppendLine(value: "  store i32 %d, ptr %depthPtr");
            output.AppendLine(handler: $"  %frames = load {TraceRingType}, ptr @_ig_trace_stack");
            output.AppendLine(handler: $"  store {TraceRingType} %frames, ptr %framesPtr");
        }
        output.AppendLine(value: "  store atomic i64 %seq, ptr %seqPtr release, align 8");
        output.AppendLine(value: "  ret i64 %seq");
        output.AppendLine(value: "}");
        output.AppendLine();
        foreach ((string name, int field, string returns, string missing) in new[]
                 {
                     ("_ig_failure_get_frames", 2, "ptr", "null"), ("_ig_failure_get_depth", 1, "i32", "0")
                 })
        {
            output.AppendLine(value: $"define private {returns} @{name}(i64 %seq) {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: "  %none = icmp eq i64 %seq, 0");
            output.AppendLine(value: "  br i1 %none, label %missing, label %look");
            output.AppendLine(value: "look:");
            output.AppendLine(value: "  %i = phi i64 [ 0, %entry ], [ %i1, %next ]");
            output.AppendLine(handler: $"  %at = getelementptr inbounds [{FailureRingSize} x {FailureEntryType}], ptr @_ig_failure_ring, i64 0, i64 %i");
            output.AppendLine(handler: $"  %seqPtr = getelementptr inbounds {FailureEntryType}, ptr %at, i32 0, i32 0");
            output.AppendLine(value: "  %held = load atomic i64, ptr %seqPtr acquire, align 8");
            output.AppendLine(value: "  %found = icmp eq i64 %held, %seq");
            output.AppendLine(value: "  br i1 %found, label %hit, label %next");
            output.AppendLine(value: "next:");
            output.AppendLine(value: "  %i1 = add i64 %i, 1");
            output.AppendLine(handler: $"  %more = icmp ult i64 %i1, {FailureRingSize}");
            output.AppendLine(value: "  br i1 %more, label %look, label %missing");
            output.AppendLine(value: "hit:");
            output.AppendLine(handler: $"  %fieldPtr = getelementptr inbounds {FailureEntryType}, ptr %at, i32 0, i32 {field}");
            output.AppendLine(value: returns == "ptr" ? "  ret ptr %fieldPtr" : "  %v = load i32, ptr %fieldPtr\n  ret i32 %v");
            output.AppendLine(value: "missing:");
            output.AppendLine(value: $"  ret {returns} {missing}");
            output.AppendLine(value: "}");
            output.AppendLine();
        }
    }

    /// <summary>The body of a helper that forwards to <paramref name="callee"/>: the call, then its value.</summary>
    private static string ForwardingCall(string returns, string callee, string arguments)
    {
        return returns == "void"
            ? $"  call void @{callee}({arguments})\n  ret void"
            : $"  %v = call {returns} @{callee}({arguments})\n  ret {returns} %v";
    }

    /// <summary>
    /// The shadow-stack helpers of a module that does not own the stack (a resident-JIT delta or layer): each
    /// forwards to the owning module's exported <c>_shared</c> entry point, so only the owner ever touches the
    /// thread-local stack. Referencing the owner's thread-locals directly broke once such a module was
    /// AOT-compiled: under emulated TLS the object file defines its own copy of each control block, the JIT's
    /// object loader does not merge them, and the module crashed on its first push.
    /// </summary>
    private void AppendShadowStackForwarders(StringBuilder output)
    {
        output.AppendLine(value: "; Shadow stack (owned by the resident base — forward to it)");
        foreach ((string name, string returns, string parameters, string arguments) in ShadowStackHelpers)
        {
            output.AppendLine(value: $"declare {returns} @{name}_shared({parameters})");
            output.AppendLine(value: $"define private {returns} @{name}({parameters}) alwaysinline {CpuAttributes} {{");
            output.AppendLine(value: EntryLabel);
            output.AppendLine(value: ForwardingCall(returns: returns, callee: $"{name}_shared", arguments: arguments));
            output.AppendLine(value: "}");
            output.AppendLine();
        }
    }

    /// <summary>
    /// Appends the <c>main()</c> entry point that inits the runtime, sets the trace mode, calls
    /// the entry module's <c>start()</c>, and returns the exit status <c>set_exit_code</c> stored
    /// (the runtime's <c>ig_exit_code</c>, 0 when nothing set one), or 82 when a routine test's heap went past its
    /// memory limit. No-op when no start symbol is found.
    /// </summary>
    private void AppendMainEntryPoint(StringBuilder output)
    {
        // Base mode emits the resident stdlib base — no @main (the delta module supplies the entry point).
        string? startFunc = ResolveEntryStartSymbol();
        if (_baseMode || startFunc == null)
        {
            return;
        }

        // Trace mode: 2=shadow (debug+release), 0=none (release-time/space).
        int traceMode = _buildMode switch
        {
            RvBuildMode.Debug or RvBuildMode.Release => 2,
            _ => 0
        };

        output.AppendLine(value: "declare void @__ig_set_trace_mode(i32)");
        output.AppendLine(value: "declare void @ig_set_stack_overflow_report(ptr)");
        output.AppendLine(value: "declare i32 @ig_exit_code()");
        output.AppendLine(value: "declare void @ig_heap_limit_init()");
        output.AppendLine(value: "declare i32 @ig_heap_limit_status(i32)");
        output.AppendLine(value: "declare void @ig_failure_mold_size(i64)");
        // Revare reports a stack overflow, Mielia (no "stack" in its vocabulary) running out of memory.
        string overflowReport = _registry.Language == Language.Mielia
            ? "lapila_deep_calls_report"
            : "lapila_stack_overflow_report";
        output.AppendLine(handler: $"declare void @{overflowReport}(i64)");
        output.AppendLine(value: "declare void @ig_access_configure(i32, i32, i32, ptr)");
        output.AppendLine(value: "declare void @ingrid_access_place(ptr)");
        output.AppendLine(value: "declare void @ig_set_crash_report(ptr)");
        output.AppendLine(value: "declare void @ig_set_trace_exchange(ptr)");
        output.AppendLine(value: "declare void @lapila_runtime_crash_report(ptr, ptr, ptr)");
        output.AppendLine(value: "declare void @lapila_set_library_folder(ptr)");
        // The arguments the program was started with, kept by the runtime for Environment.arguments().
        output.AppendLine(value: "declare void @lapila_set_arguments(i32, ptr)");
        // Descriptors 0, 1 and 2 closed by the parent get the null device, before the runtime opens anything.
        output.AppendLine(value: "declare void @lapila_keep_standard_descriptors()");
        // The standard library's folder, so a crash the runtime raises names where the program called into the library.
        string library = _registry.StdlibPath is null ? "" : TypeRegistry.ProgramLibraryFolder;
        output.AppendLine(handler:
            $"@.crash.library = private unnamed_addr constant [{Encoding.UTF8.GetByteCount(s: library) + 1} x i8] c\"{LlvmCStringBody(value: library)}\"");

        output.AppendLine();
        output.AppendLine(value: "; Entry point");
        output.AppendLine(value: $"define i32 @main(i32 %argc, ptr %argv) {CpuAttributes} {{");
        output.AppendLine(value: EntryLabel);
        output.AppendLine(value: "  call void @lapila_keep_standard_descriptors()");
        // A routine test with @memory_limit counts the heap from the start (Ingrid's memory library, RV_MEMORY_LIMIT).
        output.AppendLine(value: "  call void @ig_heap_limit_init()");
        output.AppendLine(value: "  call void @ig_runtime_init()");
        // Every flow's failure mold holds the program's largest crashable: the main thread's is reserved here.
        output.AppendLine(handler: $"  call void @ig_failure_mold_size(i64 {(CrashablesRoomBytes() + 7) / 8 * 8})");
        output.AppendLine(value: "  call void @lapila_set_arguments(i32 %argc, ptr %argv)");
        output.AppendLine(handler: $"  call void @__ig_set_trace_mode(i32 {traceMode})");
        // A stack overflow is reported by Ingrid's crash report, linked into the program with the crash trace, and so
        // is a crash the runtime raises (a deadlock, a failed allocation).
        output.AppendLine(handler: $"  call void @ig_set_stack_overflow_report(ptr @{overflowReport})");
        output.AppendLine(value: "  call void @ig_set_crash_report(ptr @lapila_runtime_crash_report)");
        // Each coroutine keeps its own crash trace: the runtime swaps it in and out as the coroutine runs.
        output.AppendLine(value: "  call void @ig_set_trace_exchange(ptr @_ig_trace_exchange_shared)");
        output.AppendLine(value: "  call void @lapila_set_library_folder(ptr @.crash.library)");
        // The AccessManager's checks ([debug] deadlock-check, on in debug, and access-order), the language its
        // reports speak, and where the program's code is when it takes an access (the crash trace's top frame).
        (int deadlockCheck, int accessOrder, int language) = AccessChecks(registry: _registry, mode: _buildMode);
        output.AppendLine(handler:
            $"  call void @ig_access_configure(i32 {deadlockCheck}, i32 {accessOrder}, i32 {language}, ptr @ingrid_access_place)");

        // The entry has no debug location to keep start's frame in if LLVM inlined start there: with the trace read
        // from the stack, start stays a routine of its own.
        output.AppendLine(handler: $"  call void @{startFunc}(){(_traceFromStack ? " noinline" : "")}");
        output.AppendLine(value: "  %set = call i32 @ig_exit_code()");
        output.AppendLine(value: "  %status = call i32 @ig_heap_limit_status(i32 %set)");
        output.AppendLine(value: "  ret i32 %status");
        output.AppendLine(value: "}");
    }

    /// <summary>What the emitted entry passes the runtime's AccessManager: whether the deadlock check is on
    /// (<c>[debug] deadlock-check</c>, else on in a debug build and in a Mielia program with globals), whether the
    /// access-order check is (<c>[debug] access-order</c>), and the language its reports speak (1 Revare, 2
    /// Mielia). A Mielia statement that uses the globals and a shared entity takes both locks, so two jobs doing it in
    /// opposite orders wait on each other: with globals the check is on in every mode, so that ends as a
    /// <c>DeadlockError</c> instead of a hang. It runs only when a job is about to wait.</summary>
    internal static (int DeadlockCheck, int AccessOrder, int Language) AccessChecks(TypeRegistry registry,
        RvBuildMode mode)
    {
        bool deadlockCheck = Diagnostics.DiagnosticFlags.DeadlockCheck ??
                             (mode == RvBuildMode.Debug || HasModuleGlobals(registry: registry));
        return (deadlockCheck ? 1 : 0, Diagnostics.DiagnosticFlags.AccessOrder ? 1 : 0,
            registry.Language == Language.Mielia ? 2 : 1);
    }

    /// <summary>Whether the program keeps Mielia globals (the hidden singleton entity holding them exists).</summary>
    private static bool HasModuleGlobals(TypeRegistry registry)
    {
        return registry.Language == Language.Mielia &&
               registry.GetAllTypes().Any(predicate: t => t.BareName == RuntimeContract.ModuleGlobals.EntityName);
    }

    /// <summary>
    /// The program-entry <c>start</c> symbol among the routines this module defines (EntryPoint), or null.
    /// </summary>
    private string? ResolveEntryStartSymbol()
    {
        RoutineInfo? start = Builder.Collection.EntryPoint.StartOf(
            defined: _registry.GetRoutinesNamed(name: Builder.Collection.EntryPoint.Start, requireLive: false)
                              .Where(predicate: r => _generatedRoutineDefs.Contains(item: MangleRoutineName(routine: r))),
            entryModule: EntryModule);
        return start is null
            ? null
            : MangleRoutineName(routine: start);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Attribute/linkage words that may precede the return type of a <c>declare</c>/<c>define</c>
    /// header (e.g. <c>define private noalias ptr @f</c>). Stripped when isolating the bare type.
    /// </summary>
    private static readonly HashSet<string> ReturnAttributeWords =
    [
        "private", "internal", "external", "linkonce", "linkonce_odr", "weak", "weak_odr", "hidden",
        "noalias", "zeroext", "signext", "inreg", "noundef", "nonnull"
    ];

    /// <summary>
    /// Reduces a <c>declare …</c> or <c>define … {</c> header to a canonical type-only signature
    /// such as <c>i64(i32,ptr)</c> — return type plus the ordered parameter types, with parameter
    /// names and all attributes (sret/byval/align/…) stripped. Two headers for the same symbol that
    /// describe the same LLVM function type normalize to the same string, so an inequality is a real
    /// signature divergence. Used only by the declare/define consistency assertion at output assembly.
    /// </summary>
    private static string NormalizeFunctionSignature(string header)
    {
        int at = header.IndexOf(value: '@');
        int open = at < 0
            ? -1
            : header.IndexOf(value: '(', startIndex: at);
        if (at < 0 || open < 0)
        {
            return header.Trim();
        }

        int close = FindMatchingParen(text: header, open: open);
        if (close < 0)
        {
            return header.Trim();
        }

        // Return segment = everything between the leading keyword (declare/define) and '@'.
        string head = header[..at]
           .Trim();
        int firstSpace = head.IndexOf(value: ' ');
        string returnSegment = firstSpace < 0
            ? ""
            : head[(firstSpace + 1)..]
               .Trim();
        string returnType = NormalizeTypeToken(token: returnSegment);

        // Parameter types: split on top-level commas, normalize each to its bare type.
        List<string> paramTypes = SplitAndNormalizeParams(paramSegment: header[(open + 1)..close]);

        return $"{returnType}({string.Join(separator: ",", values: paramTypes)})";
    }

    /// <summary>
    /// Returns the index of the paren that matches the <c>(</c> at <paramref name="open"/>, or
    /// <c>-1</c> if unbalanced. Depth-aware so nested parens (e.g. <c>sret(...)</c>) don't confuse it.
    /// </summary>
    private static int FindMatchingParen(string text, int open)
    {
        int depth = 0;
        for (int i = open; i < text.Length; i++)
        {
            char c = text[index: i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Splits a parameter-list body on top-level commas and normalizes each entry to its bare type.
    /// </summary>
    private static List<string> SplitAndNormalizeParams(string paramSegment)
    {
        var paramTypes = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= paramSegment.Length; i++)
        {
            bool atBoundary = i == paramSegment.Length ||
                              paramSegment[index: i] == ',' && depth == 0;
            if (atBoundary)
            {
                string raw = paramSegment[start..i]
                   .Trim();
                if (raw.Length > 0)
                {
                    paramTypes.Add(item: NormalizeTypeToken(token: raw));
                }

                start = i + 1;
            }
            else if (paramSegment[index: i] == '(')
            {
                depth++;
            }
            else if (paramSegment[index: i] == ')')
            {
                depth--;
            }
        }

        return paramTypes;
    }

    /// <summary>
    /// Extracts the leading LLVM type from a parameter or return token, discarding any leading
    /// return attributes, any trailing parameter attributes, and the <c>%name</c>. Handles struct
    /// (<c>{…}</c>), array (<c>[…]</c>), and quoted named (<c>%"…"</c>) types whose spelling contains
    /// spaces or commas.
    /// </summary>
    private static string NormalizeTypeToken(string token)
    {
        token = StripLeadingReturnAttributes(token: token.Trim());
        if (token.Length == 0)
        {
            return "";
        }

        char first = token[index: 0];
        if (first is '{' or '[')
        {
            return ReadBalancedType(token: token, openChar: first);
        }

        if (token.StartsWith(value: "%\"", comparisonType: StringComparison.Ordinal))
        {
            int endQuote = token.IndexOf(value: '"', startIndex: 2);
            return endQuote < 0
                ? token
                : token[..(endQuote + 1)];
        }

        // Simple type: up to the first whitespace or '(' (an attribute like sret(...) following ptr).
        int stop = token.Length;
        for (int i = 0; i < token.Length; i++)
        {
            if (token[index: i] is ' ' or '(')
            {
                stop = i;
                break;
            }
        }

        return token[..stop];
    }

    /// <summary>
    /// Drops leading attribute/linkage words (these precede a return type). Parameter attributes
    /// follow the type, so they are handled by reading only the leading type in the caller.
    /// </summary>
    private static string StripLeadingReturnAttributes(string token)
    {
        while (token.Length > 0)
        {
            int sp = token.IndexOf(value: ' ');
            string firstWord = sp < 0
                ? token
                : token[..sp];
            if (!ReturnAttributeWords.Contains(item: firstWord))
            {
                break;
            }

            token = sp < 0
                ? ""
                : token[(sp + 1)..]
                   .TrimStart();
        }

        return token;
    }

    /// <summary>
    /// Reads the leading balanced struct (<c>{…}</c>) or array (<c>[…]</c>) type from
    /// <paramref name="token"/>. Returns the whole token if the brackets are unbalanced.
    /// </summary>
    private static string ReadBalancedType(string token, char openChar)
    {
        char closeChar = openChar == '{'
            ? '}'
            : ']';
        int depth = 0;
        for (int i = 0; i < token.Length; i++)
        {
            if (token[index: i] == openChar)
            {
                depth++;
            }
            else if (token[index: i] == closeChar && --depth == 0)
            {
                return token[..(i + 1)];
            }
        }

        return token;
    }

    /// <summary>
    /// Gets the next unique temporary variable name.
    /// </summary>
    /// <returns>A unique temporary name like %tmp0, %tmp1, etc.</returns>
    private string NextTemp()
    {
        return $"%tmp{_tempCounter++}";
    }

    /// <summary>
    /// Gets the next unique label name.
    /// </summary>
    /// <param name="prefix">Optional prefix for the label.</param>
    /// <returns>A unique label name.</returns>
    private string NextLabel(string prefix = "label")
    {
        return $"{prefix}{_labelCounter++}";
    }

    /// <summary>
    /// Emits a line to a StringBuilder.
    /// </summary>
    private static void EmitLine(StringBuilder sb, string line)
    {
        sb.AppendLine(value: line);
    }

    /// <summary>
    /// Emits a function-local stack allocation into the current function's entry block.
    /// This avoids repeated stack growth when the source declaration appears inside loops.
    /// </summary>
    private void EmitEntryAlloca(string llvmName, string llvmType, int? align = null)
    {
        if (!_emittedAllocaNames.Add(item: llvmName))
        {
            return; // Already emitted for this function — pattern variables shared across when arms
        }

        // @layout("align=N") on a record raises its stack slot's alignment so a pointer handed to C
        // matches the C-side over-aligned struct.
        string alignSuffix = align is { } a
            ? $", align {a}"
            : "";
        EmitLine(sb: _currentRoutineEntryAllocas,
            line: $"  {llvmName} = alloca {llvmType}{alignSuffix}");
    }

    /// <summary>The forced stack-slot alignment for a value of <paramref name="type"/>, from a record's
    /// <c>@layout("align=N")</c>; null when the type has no forced alignment.</summary>
    private static int? ForcedAllocaAlignment(TypeSymbol type)
    {
        return type is RecordTypeSymbol { ForcedAlignment: { } n }
            ? n
            : null;
    }

    /// <summary>
    /// Emits a null-terminated C string as an LLVM global constant.
    /// Returns the global name (e.g., "@.cstr.0") which can be used as a ptr.
    /// </summary>
    private string EmitCStringConstant(string value)
    {
        if (_cstrConstants.TryGetValue(key: value, value: out string? cached))
        {
            return cached;
        }

        string name = $"@.cstr.{_cstrCounter++}";
        EmitLine(sb: _globalDeclarations,
            line:
            $"{name} = private unnamed_addr constant [{Encoding.UTF8.GetByteCount(s: value) + 1} x i8] c\"{LlvmCStringBody(value: value)}\"");
        _cstrConstants[key: value] = name;
        return name;
    }

    /// <summary>The body of an LLVM <c>c"..."</c> constant holding <paramref name="value"/> as UTF-8 with a NUL at the
    /// end: printable ASCII as it is, every other byte (and <c>\</c> and <c>"</c>) as <c>\XX</c>.</summary>
    private static string LlvmCStringBody(string value)
    {
        var sb = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(s: value + "\0"))
        {
            if (b is >= 0x20 and < 0x7F && b != (byte)'\\' && b != (byte)'"')
            {
                sb.Append(value: (char)b);
            }
            else
            {
                sb.Append(handler: $"\\{b:X2}");
            }
        }

        return sb.ToString();
    }

    #endregion
}
