using System.Diagnostics;
using Builder.Desugaring;
using Builder.Lowering;
using Builder.Lowering.Passes;
using Builder.Diagnostics;
using Builder.Instantiation;
using Builder.Instantiation.Passes;
using Builder.Desugaring.Passes;
using Builder.Declaration;
using Builder.Targeting;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;
using Builder.Verification.Enums;
using Builder.Verification.Results;
using Builder.Verification.Scopes;
using Builder.Collection.Passes;
using Builder.LlvmEmit;
using Builder.Collection;
using Builder.Tokenizer;

namespace Builder.Verification;

/// <summary>
/// Semantic analyzer for Revare and Mielia programs.
/// Performs type checking, scope analysis, and inference for:
/// - memberRoutine modification (readonly/writable/reshaping)
/// - Reshaping modification tracking (buffer relocation detection)
/// - Error handling variant generation (try/check/lookup)
/// </summary>
public sealed partial class SemanticVerifier
{
    #region Fields

    /// <summary>The type registry for storing and looking up types.</summary>
    internal readonly TypeRegistry _registry;

    /// <summary>Errors collected during analysis (insertion order preserved; deduplicated).</summary>
    private readonly List<SemanticError> _errors = [];

    /// <summary>Warnings collected during analysis (insertion order preserved; deduplicated).</summary>
    private readonly List<SemanticWarning> _warnings = [];

    // The analyzer runs several passes and re-resolves expressions (post type/protocol
    // registration, monomorphization, etc.), so the SAME diagnostic can be produced more than
    // once for one source location. These sets dedup by value — SemanticError/SemanticWarning are
    // records whose equality is (Code, Message, Location) — so a re-reported diagnostic is dropped
    // while the List keeps first-seen order. All add-sites route through AddError/AddWarning.
    private readonly HashSet<SemanticError> _seenErrors = [];
    private readonly HashSet<SemanticWarning> _seenWarnings = [];

    /// <summary>Adds an error unless an identical one (same code/message/location) was already recorded.</summary>
    private void AddError(SemanticError error)
    {
        error = error with { Message = ShowStoredProtocols(message: error.Message) };
        if (_seenErrors.Add(item: error))
        {
            _errors.Add(item: error);
        }
    }

    /// <summary>A program writes a protocol where it stores a value of one, and the builder holds the value as
    /// <c>Dispatched[P]</c>: a message names the type as the program wrote it, the protocol.</summary>
    internal static string ShowStoredProtocols(string message)
    {
        const string stored = RuntimeContract.Dispatch.Dispatched + "[";
        int at = message.IndexOf(value: stored, comparisonType: StringComparison.Ordinal);
        while (at >= 0)
        {
            int start = at;
            if (start >= "System.".Length &&
                message.AsSpan(start: start - "System.".Length, length: "System.".Length).SequenceEqual(other: "System."))
            {
                start -= "System.".Length;
            }

            int open = at + stored.Length;
            int depth = 1;
            int close = open;
            while (close < message.Length && depth > 0)
            {
                depth += message[index: close] switch
                {
                    '[' => 1,
                    ']' => -1,
                    _ => 0
                };
                close++;
            }

            if (depth != 0)
            {
                break;
            }

            string inner = message[open..(close - 1)];
            message = message[..start] + inner + message[close..];
            at = message.IndexOf(value: stored, startIndex: start, comparisonType: StringComparison.Ordinal);
        }

        return message;
    }

    /// <summary>Adds a warning unless an identical one (same code/message/location) was already recorded.</summary>
    private void AddWarning(SemanticWarning warning)
    {
        warning = warning with { Message = ShowStoredProtocols(message: warning.Message) };
        if (_seenWarnings.Add(item: warning))
        {
            _warnings.Add(item: warning);
        }
    }

    /// <summary>
    /// Warnings visible to a user build: stdlib-internal warnings are excluded (surface them with
    /// the <c>validate-stdlib</c> verb instead). EVERY AnalysisResult must use this — passing the
    /// raw <c>_warnings</c> list leaks stdlib style warnings into user output.
    /// </summary>
    private List<SemanticWarning> UserVisibleWarnings()
    {
        return _warnings.Where(predicate: w =>
                             !w.IsNotice && !string.IsNullOrEmpty(value: w.Location.FileName) &&
                             !IsStdlibFile(filePath: w.Location.FileName))
                        .ToList();
    }

    /// <summary>The notices of the user's files (see <see cref="ReportNotice"/>): shown by <c>check</c>
    /// and the language server, never by a build.</summary>
    private List<SemanticWarning> UserVisibleNotices()
    {
        return _warnings.Where(predicate: w =>
                             w.IsNotice && !string.IsNullOrEmpty(value: w.Location.FileName) &&
                             !IsStdlibFile(filePath: w.Location.FileName))
                        .ToList();
    }

    /// <summary>
    /// Parsed literal values for types requiring native library parsing.
    /// Keyed by source location for code generator lookup.
    /// </summary>
    private readonly Dictionary<SourceLocation, ParsedLiteral> _parsedLiterals = new();

    /// <summary>Current function being analyzed (for return type checking).</summary>
    internal RoutineInfo? _currentRoutine;

    /// <summary>The routines already warned about for a <c>todo</c> (one warning each).</summary>
    private readonly HashSet<RoutineInfo> _routinesWarnedForTodo = new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>Current type being analyzed (for me reference resolution).</summary>
    internal TypeSymbol? _currentType;

    /// <summary>Danger block nesting depth (0 = not in danger block, >0 = inside danger block).</summary>
    private int _dangerBlockDepth;

    /// <summary>Gets whether we're currently inside a danger block.</summary>
    private bool InDangerBlock => _dangerBlockDepth > 0;

    /// <summary>True while analyzing a builder-generated body (variant or synthesized derived operator).
    /// Suppresses the wired-routine direct-call check so SA can fully annotate ResolvedType on
    /// all nodes -> errors are already discarded by AnalyzeCompilerGeneratedBody's error-count guard.</summary>
    internal bool _isInCompilerGeneratedBody;

    /// <summary>
    /// Concrete type-parameter bindings for the builder-generated body currently being re-analyzed
    /// (<see cref="AnalyzeCompilerGeneratedBody"/>). Maps a generic parameter NAME (<c>T</c>, <c>N</c>) to
    /// the concrete argument of the routine's owner instance (<c>T</c>→<c>Particle</c>). Consulted by the
    /// type resolver BEFORE the global type lookup so a bare parameter reference in a re-SA'd member body of a
    /// concrete generic instance (e.g. <c>var result = T.blank()</c> in <c>SplitList[Particle].getitem</c>)
    /// resolves to the concrete argument — NOT to a same-named global user type (a <c>record T</c>), which
    /// otherwise hijacks it (the generic-param-name-collision class). Null outside a builder-generated body.
    /// </summary>
    internal Dictionary<string, TypeSymbol>? _compilerGeneratedTypeParamBindings;

    /// <summary>True while analyzing a synthesized derived-operator body (DerivedOperatorPass output).
    /// Instructs AnalyzeExpression to skip re-analysis of nodes that already have ResolvedType set,
    /// preserving the pre-annotations applied by DerivedOperatorPass.</summary>
    internal bool _preservePresetTypes;

    /// <summary>Member variable names seen in the current type during body resolution (for duplicate detection).</summary>
    internal HashSet<string>? _currentTypeMemberVariableNames;

    /// <summary>The source file path of the program being analyzed (for import resolution).</summary>
    internal string _currentFilePath = string.Empty;

    /// <summary>The module name declared in the current file (from 'module' declaration).</summary>
    internal string? _currentModuleName;

    /// <summary>Modules imported by the current file. Used for type resolution of non-System types.</summary>
    internal readonly HashSet<string> _importedModules =
        new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>Tracks imported symbol names for collision detection (#105).</summary>
    internal readonly HashSet<string> _importedSymbolNames = new(comparer: StringComparer.Ordinal);

    /// <summary>Foreign routines the current file imported into BARE scope via `import Module.C::name`
    /// (or `LLVM::name`). Keyed <c>"REALM::name"</c> (e.g. <c>"C::qsort"</c>). A bare call resolving to
    /// such a foreign routine skips the usual <c>C::</c>/<c>LLVM::</c> call-site qualifier requirement.</summary>
    internal readonly HashSet<string> _importedForeignAliases =
        new(comparer: StringComparer.Ordinal);

    /// <summary>Per-file import snapshots used when re-analyzing builder-generated bodies.</summary>
    private readonly Dictionary<string, HashSet<string>> _importSnapshots =
        new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-file imported symbol snapshots used when re-analyzing builder-generated bodies.</summary>
    private readonly Dictionary<string, HashSet<string>> _symbolNameSnapshots =
        new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-file module-name snapshots used when re-analyzing builder-generated bodies.</summary>
    private readonly Dictionary<string, string?> _moduleNameSnapshots =
        new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-file <see cref="_importedForeignAliases"/> snapshots (realm-qualified bare imports),
    /// so a bare-aliased foreign call inside a re-analyzed builder-generated body (e.g. a failable
    /// user routine's `try` variant) keeps passing the realm gate.</summary>
    private readonly Dictionary<string, HashSet<string>> _foreignAliasSnapshots =
        new(comparer: StringComparer.OrdinalIgnoreCase);

    /// <summary>Nesting depth for conditional expressions (for #145 deep nesting warning).</summary>
    private int _conditionalNestingDepth;

    /// <summary>
    /// When statements determined to be exhaustive (either via catch-all or full type coverage).
    /// Consulted by control-flow termination analysis so that an exhaustive `when` whose every
    /// arm terminates also terminates.
    /// </summary>
    private readonly HashSet<WhenStatement> _exhaustiveWhens = [];


    /// <summary>Tracks variables invalidated by steal/ownership transfer (#11).</summary>
    private readonly HashSet<string> _deadrefVariables = [];

    /// <summary>
    /// The mark in <see cref="_deadrefVariables"/> for a variable declared without a value that some path has not
    /// assigned yet (<c>unassigned:label</c>). It flows through the branches like a steal does: an assignment clears
    /// it, and after an <c>if</c> or a <c>when</c> it stays when any path going on past it still has it. No identifier
    /// contains <c>:</c>, so the mark is never taken for a binding.
    /// </summary>
    private const string UnassignedMark = "unassigned:";

    /// <summary>One entry per loop being analyzed: the marks of <see cref="UnassignedMark"/> at each <c>break</c> of
    /// it, which are the marks the code after the loop starts with.</summary>
    private readonly Stack<HashSet<string>> _unassignedAtBreak = new();

    /// <summary>For each loop being analyzed, the bindings already taken (<c>steal</c>) or dropped at one of its
    /// <c>continue</c>s: that turn goes on to the next one, where the binding is gone.</summary>
    private readonly Stack<HashSet<string>> _endedAtContinue = new();

    /// <summary>Clears the not-yet-assigned mark of <paramref name="name"/>: it is being given a value.</summary>
    private void NoteAssigned(string name)
    {
        _deadrefVariables.Remove(item: UnassignedMark + name);
    }

    /// <summary>
    /// Clears the not-yet-assigned mark of the variable an assignment writes into: the variable itself
    /// (<c>label = "x"</c>) or one of its member variables (<c>result.x = 1</c>, filling a <c>lateinit</c> record one
    /// member at a time). Writing a member is not a read of the variable.
    /// </summary>
    private void NoteAssignedPlace(Expression target)
    {
        while (target is MemberExpression or SpliceMemberExpression)
        {
            target = target is MemberExpression member ? member.Object : ((SpliceMemberExpression)target).Object;
        }

        if (target is IdentifierExpression id)
        {
            NoteAssigned(name: id.Name);
        }
    }

    /// <summary>The <c>steal</c> that made each name in <see cref="_deadrefVariables"/> dead, so a use can say
    /// whether it lost to a steal earlier in the code or to one inside the same call.</summary>
    private readonly Dictionary<string, StealExpression> _stealSites = new(comparer: StringComparer.Ordinal);

    /// <summary>Where each <c>steal</c> of a name moved the value, worded for a message (<c>'held'</c>, <c>the
    /// call to 'keep'</c>), when the steal sits in a declaration, an assignment or a call argument.</summary>
    private readonly Dictionary<StealExpression, string> _stealDestinations = new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>The argument lists of the calls whose arguments are being analyzed, innermost last.</summary>
    private readonly Stack<List<Expression>> _callArgumentsInAnalysis = new();

    /// <summary>Ever-stolen-anywhere set (never cleared per-branch) — drives the codegen UAS guard-elision.</summary>
    private readonly HashSet<string> _everStolenVariables = [];

    /// <summary>The locals of the routine being analyzed that a <c>drop x</c> ended (a later use says so).</summary>
    private readonly HashSet<string> _droppedVariables = new(comparer: StringComparer.Ordinal);

    /// <summary>Flags-context stack: while a flags type is on top, bare identifiers are resolved
    /// against the flag members of that type.</summary>
    private readonly Stack<TypeSymbol> _flagsContextStack = new();

    /// <summary>Tracks the current for-loop iteration variable names for reshaping check (#22).</summary>
    private readonly HashSet<string> _activeIterationSources = [];

    /// <summary>
    /// The iterators and adapters (<c>var big = boxes.where(...)</c>, the iterator a <c>for</c> loop declares) whose
    /// walk starts at a read-only place (a <c>Viewing</c> token, or <c>me</c> in a <c>@readonly</c> routine). An
    /// <c>for</c> loop over one hands its elements out as <c>Viewing</c>, whatever token <c>emit</c> gives, so a
    /// read-only start stays read-only through every adapter.
    /// </summary>
    private readonly HashSet<string> _readOnlyIterators = [];

    /// <summary>Routine declarations collected in Phase 3/4, pending resolution and registration in Phase 4.1.</summary>
    internal readonly List<PendingRoutine> _pendingRoutines = [];

    /// <summary>The tokens a <c>viewing</c> / <c>modifying</c> block bound for a <c>Guarded</c> whose access it took,
    /// live for that block's body, with whether each one writes. Such a token is a plain <c>Viewing[T]</c> /
    /// <c>Modifying[T]</c>: that the block holds its access is where it came from, so the checks that care (a job
    /// argument, the same write token passed twice) ask here instead of its type. Keyed by the variable itself, so a
    /// shadowing local is not mistaken for it.</summary>
    private readonly Dictionary<VariableInfo, bool> _lockBackedTokens = new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>The argument lists of the calls already reported for passing one lock-backed write token twice
    /// (RV-S603), so the general same-container check (RV-S623) does not report the same mistake again.</summary>
    private readonly HashSet<List<Expression>> _lockTokenDuplicateCalls = new(comparer: ReferenceEqualityComparer.Instance);

    /// <summary>The Guarded accesses the enclosing <c>viewing</c> / <c>modifying</c> blocks of the routine hold. Each
    /// hold records the syntactic handle path AND the controller identity it resolves to (see
    /// <see cref="_sharedHandleIdentity"/>), so aliased handles (<c>s2 = s.share()</c>) count as the same one even
    /// though their names differ. Pushed on a block's entry, popped on its exit, so a nested block sees the holds it
    /// overlaps: opening one again is RV-S630.</summary>
    private readonly List<(string Handle, int Identity, bool IsWriter, SourceLocation Location)>
        _activeAccessHolds = [];

    /// <summary>Maps a Guarded/Witnessed handle path (`s`, `s.a`) to the identity of the controller
    /// (the atomic Arc cell) it refers to. A fresh `T.share[P]()` mints a new identity;
    /// `.share()`/`.watch()` clones and plain copies INHERIT the source handle's identity, so all
    /// handles to one controller share an identity. Lets the readers-XOR-writer check key on the
    /// shared DATA rather than the variable name. Paths never bound to a tracked handle are
    /// lazily assigned a unique identity on first use (degrades to per-path = the old behaviour).</summary>
    private readonly Dictionary<string, int> _sharedHandleIdentity =
        new(comparer: StringComparer.Ordinal);

    /// <summary>Monotonic source of fresh controller identities for <see cref="_sharedHandleIdentity"/>.</summary>
    private int _nextSharedHandleIdentity;

    /// <summary>Tracks (TypeName, ProtocolName) pairs added by implicit marker conformance, excluded from validation.
    /// Held by the registry, whose conformance answer for an entity's handle leaves them out.</summary>
    internal HashSet<(string TypeName, string ProtocolName)> _implicitProtocolConformances =>
        _registry.ImplicitProtocolConformances;

    /// <summary>
    /// AST bodies synthesized for derived operators (ne, lt, le, gt, ge, notcontains).
    /// Keyed by RoutineInfo.RegistryKey. Analyzed in Phase 4 via AnalyzeSynthesizedBodies().
    /// </summary>
    private readonly Dictionary<string, (RoutineInfo Routine, Statement Body)> _synthesizedBodies =
        new();

    /// <summary>Handles resolution of type expressions (TypeResolution logic).</summary>
    internal TypeResolver _typeResolver;

    /// <summary>Handles resolution of type bodies (member variables, protocol conformances, etc.).</summary>
    internal TypeBodyResolver _typeBodyResolver;

    /// <summary>Handles resolution and registration of routine signatures.</summary>
    internal SignatureResolver _signatureResolver;

    /// <summary>Handles implicit marker protocol conformance application.</summary>
    internal ProtocolConformanceAnalyzer _conformanceAnalyzer;

    /// <summary>
    /// Pre-transformed bodies for error-handling variant routines (try/check/lookup), produced
    /// by <see cref="ErrorHandlingVariantPass"/> during Phase 6 global desugaring.
    /// Merged into <c>SynthesizedBodies</c> when building the <see cref="AnalysisResult"/>.
    /// </summary>
    private Dictionary<string, Statement> _variantBodies = new();

    /// <summary>The checks that can fail which the builder puts into the program's routines (a token a link may have
    /// given, a container a running loop may walk), kept to put them into the bodies variants are made from.</summary>
    private RuntimeCheckPass? _runtimeChecks;

    /// <summary>
    /// Concrete generic memberRoutine bodies produced by <see cref="GenericMonomorphizationPass"/>.
    /// Captured from <see cref="DesugaringContext.InstantiatedGenericBodies"/> in
    /// <see cref="RunPhase6GlobalDesugaring"/> and forwarded to <see cref="AnalysisResult"/>.
    /// </summary>
    private Dictionary<string, MonomorphizedBody> _instantiatedGenericBodies = new();

    /// <summary>
    /// Reachable routine keys produced by <c>RoutineReachabilityPass</c>.
    /// Captured from <see cref="InstantiationContext.LiveRoutineKeys"/> after Phase 7.
    /// </summary>
    private IReadOnlyCollection<string> _liveRoutineKeys = Array.Empty<string>();

    private IReadOnlyCollection<string> _liveOwnerTypeNames = Array.Empty<string>();

    /// <summary>
    /// May-suspend routine keys from <see cref="MaySuspendAnalysis"/>, captured from
    /// <see cref="InstantiationContext.MaySuspendRoutineKeys"/> after Phase 7. Drives 9-2
    /// cancellation instrumentation in codegen.
    /// </summary>
    private IReadOnlyCollection<string> _maySuspendRoutineKeys = Array.Empty<string>();

    #endregion

    #region Constructor

    /// <summary>
    /// Stores the target state used by this builder phase.
    /// </summary>
    private readonly TargetConfig _target;

    /// <summary>
    /// Stores the build mode state used by this builder phase.
    /// </summary>
    private readonly RvBuildMode _buildMode;

    /// <summary>
    /// True when this instance was constructed from a pre-analyzed stdlib snapshot.
    /// Causes Phase 3 to skip <c>PreRegisterStdlibVariants</c> (already registered in snapshot)
    /// and Phase 4 to skip <c>AnalyzeStdlibBodies</c> (already analyzed in snapshot).
    /// Only valid with <see cref="SaOnly"/> = true; the full pipeline re-runs stdlib lowering
    /// so it cannot safely reuse snapshot state.
    /// </summary>
    private readonly StdlibMemo _memo;

    /// <summary>
    /// Initializes a new instance of the <see cref="SemanticVerifier"/> class.
    /// </summary>
    /// <param name="language">The language being analyzed (Revare or Mielia).</param>
    /// <param name="stdlibPath">Optional path to the stdlib directory.</param>
    /// <param name="target">Target platform -> drives BuilderQuery platform constants. Defaults to host.</param>
    /// <param name="buildMode">Build mode -> drives BuilderQuery.build_mode. Defaults to Debug.</param>
    /// <param name="parsedStdlib">Standard library files the build driver already parsed for its import index
    /// (<see cref="BuildDriver.TakeParsedStdlib"/>), taken in place of parsing them again.</param>
    public SemanticVerifier(Language language, string? stdlibPath = null,
        TargetConfig? target = null, RvBuildMode buildMode = RvBuildMode.Debug, ParsedStdlibFiles? parsedStdlib = null)
    {
        _registry = new TypeRegistry(language: language, stdlibPath: stdlibPath, parsedStdlib: parsedStdlib);
        _registry.CurrentModule = GetCurrentModuleName;
        _typeResolver = new TypeResolver(sa: this);
        _typeBodyResolver = new TypeBodyResolver(sa: this, typeResolver: _typeResolver);
        _signatureResolver = new SignatureResolver(sa: this, typeResolver: _typeResolver);
        _conformanceAnalyzer = new ProtocolConformanceAnalyzer(sa: this);
        _target = target ?? TargetConfig.Build;
        _buildMode = buildMode;
        _memo = StdlibMemo.Empty;
    }

    /// <summary>
    /// Constructs a <see cref="SemanticVerifier"/> pre-warmed from a stdlib snapshot.
    /// Stdlib loading, body analysis, and variant pre-registration are all skipped on the
    /// first <see cref="Analyze"/> call — use with <see cref="SaOnly"/> = true only.
    /// </summary>
    public SemanticVerifier(Language language, TypeRegistry.StdlibSnapshot snapshot,
        TargetConfig? target = null, RvBuildMode buildMode = RvBuildMode.Debug)
    {
        _registry = new TypeRegistry(language: language, snapshot: snapshot);
        _registry.CurrentModule = GetCurrentModuleName;
        _typeResolver = new TypeResolver(sa: this);
        _typeBodyResolver = new TypeBodyResolver(sa: this, typeResolver: _typeResolver);
        _signatureResolver = new SignatureResolver(sa: this, typeResolver: _typeResolver);
        _conformanceAnalyzer = new ProtocolConformanceAnalyzer(sa: this);
        _target = target ?? TargetConfig.Build;
        _buildMode = buildMode;
        _memo = StdlibMemo.Empty with { IsWarm = true };
    }

    /// <summary>
    /// Captures a pre-analyzed stdlib snapshot for the given language.
    /// Runs a full SA initialization (including stdlib body analysis) on a minimal program,
    /// then returns the registry snapshot for fast-restore in subsequent test instances.
    /// </summary>
    public static TypeRegistry.StdlibSnapshot CaptureStdlibSnapshot(Language language)
    {
        return CaptureStdlibSnapshotWithPrograms(language: language)
           .Snapshot;
    }

    /// <summary>
    /// <see cref="CaptureStdlibSnapshot"/>, together with the analyzed stdlib programs it was captured from and
    /// the file each came from, for a tool that reads the stdlib's resolved syntax trees (the language server
    /// colors a stdlib file by the types its analysis resolved).
    /// </summary>
    public static (TypeRegistry.StdlibSnapshot Snapshot, List<(Program Program, string FilePath)> Programs)
        CaptureStdlibSnapshotWithPrograms(Language language)
    {
        var sa = new SemanticVerifier(language: language) { SaOnly = true };
        List<Token> tokens = Builder.Tokenizer.Lexers.Tokenize(source: "module __snapshot__",
            fileName: "__snapshot__",
            language: language);
        var parser = new Builder.Parser.Parser(tokens: tokens,
            language: language,
            fileName: "__snapshot__");
        sa.Analyze(program: parser.Parse());
        return (sa._registry.CaptureSnapshot(),
            sa._registry.StdlibPrograms
              .Select(selector: p => (p.Program, p.FilePath))
              .ToList());
    }

    /// <summary>
    /// When true, AnalyzeMultiple prints per-phase timings to stderr.
    /// Set from the manifest's <c>sa-timing</c> target field.
    /// </summary>
    public bool SaTiming { get; set; }

    /// <summary>
    /// Resident-JIT incremental (B) §2A.2②: an optional predicate — set ONLY on the incremental JIT path —
    /// that returns true for a monomorphized instance whose codegen'd IR is ALREADY in the per-routine disk
    /// cache. Phase 9 (<see cref="RunPhase9PostDesugarChecks"/>) skips backend-representation + validation for
    /// such an instance, because a cached instance will be an M2b codegen cache HIT this run (its body is never
    /// re-emitted), making the ~repr+validate work redundant. Null on every non-JIT path ⇒ no behavior change.
    /// The predicate is built in the Execution/daemon layer (it mangles the name + probes the cache) and passed
    /// in as a closure, so this stage stays free of any LlvmEmit / cache dependency.
    /// </summary>
    public Func<RoutineInfo, bool>? SkipInstanceCheckIfIrCached { get; set; }

    /// <summary>
    /// When true, stops after Phase 5 (semantic analysis) and skips Phase 6 global
    /// desugaring, Phase 7 instantiation, Phase 8 postprocessing, and Phase 9 checks.
    /// Use for tests that only assert on SA errors or type annotations — saves ~10× time
    /// by avoiding monomorphization and lowering passes.
    /// </summary>
    public bool SaOnly { get; set; }

    /// <summary>
    /// When true, root EVERY concrete stdlib routine in reachability so monomorphization materializes the
    /// full stdlib generic closure — for emitting a precompiled stdlib base (see
    /// <see cref="Builder.LlvmEmit.LlvmEmitter.GenerateBase"/>) that must define everything it
    /// references. Threaded into <see cref="InstantiationContext.SeedAllStdlibRoutines"/> and (as
    /// <see cref="Builder.Desugaring.DesugaringContext.SynthesizeAllDerives"/>) the Phase-6 derive
    /// synthesis. Default false = normal builds (byte-identical).
    /// </summary>
    public bool SeedAllStdlibRoutines { get; set; }

    /// <summary>
    /// Set on the verifier that captures the warm stdlib snapshot (<see cref="CaptureCompiledStdlib"/>). Every
    /// warm build analyzes the snapshot's files again on demand, on its own clone, so the capture leaves the
    /// stdlib bodies unannotated for the backend: annotation follows that later analysis.
    /// </summary>
    private bool CapturingSnapshot { get; init; }

    /// <summary>
    /// Resident-JIT base/delta: <c>RegistryKey</c> values already built into the precompiled base
    /// object (the base's collected instance set). Threaded into
    /// <see cref="InstantiationContext.ResidentInstanceKeys"/> so the demand collector skips re-building /
    /// re-analyzing / expanding those instances (they are defined in the base dylib). Empty on a normal build.
    /// </summary>
    public IReadOnlySet<string>? ResidentInstanceKeys { get; set; }

    #endregion

    #region Public API

    /// <summary>
    /// Analyzes a complete program AST.
    /// </summary>
    /// <param name="program">The program to analyze.</param>
    /// <param name="filePath">Optional source file path for import resolution.</param>
    /// <returns>Analysis result containing errors, warnings, and the populated type registry.</returns>
    public AnalysisResult Analyze(Program program, string? filePath = null)
    {
        _importSnapshots.Clear();
        _symbolNameSnapshots.Clear();
        _moduleNameSnapshots.Clear();
        _foreignAliasSnapshots.Clear();
        _registry.ImportScopes.Clear();
        _currentFilePath = filePath ?? program.Location.FileName;
        _currentModuleName = null;
        _importedModules.Clear();
        _importedSymbolNames.Clear();
        _importedForeignAliases.Clear();
        // As AnalyzeMultiple does from its build graph: the program is not in UserPrograms yet when the Phase-3
        // stub synthesis registers the BuilderQuery per-type routines, so the program's own imports decide. The
        // snapshot capture imports every module, BuilderQuery among them, and is not a program asking for it.
        if (!CapturingSnapshot)
        {
            _builderQueryUserImportedOverride =
                DetectUserBuilderQueryImport(files: [(program, _currentFilePath)]);
        }

        bool saTiming = SaTiming;
        var swPhase = Stopwatch.StartNew();

        void Mark(string label)
        {
            if (!saTiming)
            {
                return;
            }

            swPhase.Stop();
            Console.Error.WriteLine(value: $"{label}: {swPhase.ElapsedMilliseconds} ms");
            swPhase.Restart();
        }

        // Phase numbers now run in EXECUTION ORDER (1 = first to run), independent of the source folder
        // prefixes (01.Tokenizer…10.CodeGen) — the old scheme reused folder numbers, so the driver read
        // out of order (Phase 5 after 6/7). The pull/(B) pipeline in execution order:
        //   1 Declarations · 2 Resolution · 3 Stub synthesis · 4 Syntax prepass · 5 Semantic analysis ·
        //   6 Global desugaring · 7 Instantiation (reachability) · 8 Postprocessing lowering ·
        //   [demand collect+monomorphize] · 9 Post-desugar checks.
        // Stub synthesis (3) + syntax prepass (4) run BEFORE semantic analysis (5) so their stubs are in
        // scope. Under the demand flip, stdlib SA+desugaring is driven per-file by the collector, not eagerly.
        // Install the on-demand failable-variant synthesizer hook (by RESOLVED base reference): the `try`/
        // `check`/`lookup` keyword and the variant-body rewriter mint a base's recovery variant on demand
        // from the deferred base index, rather than eagerly registering every failable's variants.
        _registry.EnsureRecoveryVariants = EnsureRecoveryVariantsForBase;
        if (!_registry.Rules.SynthesizeBeforeAnalysis(files: [(program, _currentFilePath)],
                report: ReportError))
        {
            return AbortedResult();
        }

        BlockingCallSynthesisPass.Run(files: [(program, _currentFilePath)]);
        PropertyReaderSynthesisPass.Run(files: [(program, _currentFilePath)], registry: _registry);

        RunPhase1Declarations(program: program);
        Mark(label: "Phase 1 Declarations");
        CaptureCurrentImportStateSnapshot(filePath: _currentFilePath);
        RunPhase2Resolution(program: program);
        Mark(label: "Phase 2 Resolution");
        RunPhase3StubSynthesis(program: program);
        Mark(label: "Phase 3 Stub synthesis");
        RunPhase4SyntaxPrepass(program: program);
        Mark(label: "Phase 4 Syntax prepass");
        ReportMissingImportedMembers(files: [_currentFilePath]);
        RunPhase5SemanticAnalysis(program: program);
        Mark(label: "Phase 5 Semantic analysis");
        // Failability inference: recompute RoutineInfo.IsFailable from throw + propagated
        // failable callees now that all bodies (incl. synthesized) are analyzed, BEFORE variant
        // generation and codegen key the failable-carrier ABI on it.
        InferFailableRoutines();
        Mark(label: "Failability inference");
        // Register user program before global desugaring so GenericMonomorphizationPass can
        // search user-program ASTs for generic routine bodies (like FindInStdlib does for stdlib).
        _registry.RegisterUserProgram(program: program,
            filePath: _currentFilePath,
            module: _currentModuleName ?? "");

        // Register auto-derive templates UNCONDITIONALLY (even under SaOnly): the warm-stdlib snapshot is
        // captured with SaOnly=true, before CollectStdlibBodiesForVariantGeneration would register them,
        // so a warm full-analyze needs the templates in the snapshot to clone per-type derive bodies
        // (e.g. CLong.destroy). Idempotent — CollectStdlibBodiesForVariantGeneration's re-scan no-ops.
        RegisterStdlibDeriveTemplates();

        if (!SaOnly)
        {
            CollectStdlibBodiesForVariantGeneration();
            Mark(label: "CollectStdlibBodies");
            // Skip in snapshot/warm mode: the derive-marker validation is a property of the STDLIB SOURCE,
            // already enforced in the cold capture run. The opt-in-derive marking (_optInDeriveMemberRoutines,
            // which excludes eq/compare/assign/copy) is NOT part of the serialized snapshot, so re-running here
            // over the restored stdlib would false-positive on Array.assign/Dict.copy/etc.
            if (!_memo.IsWarm)
            {
                CheckOverridableDeriveMarkers();
            }

            RunPhase6GlobalDesugaring();
            Mark(label: "Phase 6 Global desugaring");
            RunPhase7Instantiation();
            Mark(label: "Phase 7 Instantiation");
            RunPhase8Postprocessing(program: program);
            Mark(label: "Phase 8 Postprocessing");
            SynthesizeDispatchBodies();
            // Stage ② of the pull architecture: after Phase 8 lowered subscript/operator calls to real
            // getitem/member CallExpressions, run the demand collector so it walks from the entry points and
            // monomorphizes exactly the referenced generic closure. The AnalyzeMultiple path does this after
            // its per-file Phase-9 loop; the single-program path (unit tests, `check`/`codegen` verbs) needs
            // the same call or InstantiatedGenericBodies stays empty of user generics (eager GMP is retired
            // for non-base builds, so the collector is the SOLE monomorphizer).
            RunShadowCollectorIfNeeded();
            RunPhase9PostDesugarChecks();
            Mark(label: "Phase 9 Post-desugar checks");
            FinalizeReturnTypes();
            Mark(label: "FinalizeReturnTypes");
        }

        // Merge synthesized operator bodies and pre-transformed variant bodies
        var allSynthesized = _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
            elementSelector: kvp => kvp.Value.Body);
        foreach ((string key, Statement variantBody) in _variantBodies)
        {
            allSynthesized[key: key] = variantBody;
        }

        return new AnalysisResult(Registry: _registry,
            Errors: _errors.ToList(),
            Warnings: UserVisibleWarnings(),
            ParsedLiterals: _parsedLiterals,
            SynthesizedBodies: allSynthesized,
            InstantiatedGenericBodies: _instantiatedGenericBodies,
            LiveRoutineKeys: _liveRoutineKeys,
            LiveOwnerTypeNames: _liveOwnerTypeNames,
            MaySuspendRoutineKeys: _maySuspendRoutineKeys) { Notices = UserVisibleNotices() };
    }

    /// <summary>The result of an analysis that stopped before the declaration phases because a
    /// pre-analysis step reported errors.</summary>
    private AnalysisResult AbortedResult()
    {
        return new AnalysisResult(Registry: _registry,
            Errors: _errors.ToList(),
            Warnings: UserVisibleWarnings(),
            ParsedLiterals: _parsedLiterals,
            SynthesizedBodies: new Dictionary<string, Statement>(),
            InstantiatedGenericBodies: _instantiatedGenericBodies,
            LiveRoutineKeys: _liveRoutineKeys,
            LiveOwnerTypeNames: _liveOwnerTypeNames,
            MaySuspendRoutineKeys: _maySuspendRoutineKeys) { Notices = UserVisibleNotices() };
    }

    /// <summary>Phase 1: Collect all type shapes and routine stubs -> no names resolved.</summary>
    private void RunPhase1Declarations(Program program)
    {
        // The standard library takes its `@rv("...")` declarations out as it loads them, so one that reaches here
        // is in a program: there it would declare a routine with no body or a second type of an existing name.
        foreach (SyntaxTree.Declaration binding in program.Declarations.OfType<SyntaxTree.Declaration>()
                                                          .Where(predicate: RvBindingCheck.IsBinding)
                                                          .ToList())
        {
            ReportError(code: SemanticDiagnosticCode.InvalidAnnotation,
                message: "You wrote @rv on a declaration in your program. Only the standard library uses @rv. " +
                         "Remove it, and give a routine its body.",
                location: binding.Location);
            // Reported once: the rest of the analysis does not see it, so its missing body is not reported again.
            program.Declarations.Remove(item: binding);
        }

        CollectDeclarations(program: program);
    }

    /// <summary>Phase 2: Resolve all bare names to qualified types.</summary>
    private void RunPhase2Resolution(Program program)
    {
        _conformanceAnalyzer.ApplyKindMarkerConformanceEarly();
        _typeBodyResolver.ResolveTypeBodies(program: program);
        _signatureResolver.ResolveAndRegisterPendingRoutines();
        _signatureResolver.ResolveExternalSignatures(program: program);
        // Reject self-containing value records BEFORE conformance analysis, which computes
        // LlvmType/SizeBytes and would otherwise stack-overflow on the cycle.
        if (!ValidateNoRecursiveValueRecords())
        {
            _conformanceAnalyzer.ApplyImplicitMarkerConformance();
        }
    }

    /// <summary>
    /// Phase 3 (stub pre-pass): Generate synthesized wired routines and derived operators.
    /// Runs before Phase 5 body analysis so stubs are in scope.
    /// Structural routines (represent/hash/eq/diagnose) remain as IsSynthesized stubs.
    /// Derived operators (ne/lt/le/gt/ge/notcontains) have real AST bodies stored in _synthesizedBodies.
    /// </summary>
    private void RunPhase3StubSynthesis(Program program)
    {
        AutoRegisterWiredRoutines();
        GenerateDerivedOperators();
        // Phase 4.1 (signature resolution) and all member-routine registration are now complete; re-derive the
        // wired attribute the parser no longer sets from the surface `$` sigil.
        InferWiredMemberRoutines();
        ValidateProtocolImplementations();
        ValidatePropertyNames(program: program);
        PreRegisterUserVariants(program: program);
        // Memo content: when the memo carries restored stdlib bodies, the stdlib failable variants were
        // already registered in the restored registry — re-registering is pure warm overhead. A cold
        // compile's memo has no restored bodies (WarmStdlibRoutineBodies == null) ⇒ it does the work.
        if (_memo.WarmStdlibRoutineBodies == null)
        {
            PreRegisterStdlibVariants();
        }
    }

    /// <summary>True while analyzing the body of a buildtime <c>expand</c> statement. Expansion is
    /// single-level, so a nested <c>expand</c> is rejected (RV-S635).</summary>
    private bool _inExpandBody;

    private SharedEntities? _sharedEntities;

    /// <summary>Shared entity references (see <see cref="Verification.SharedEntities"/>).</summary>
    private SharedEntities SharedEntities => _sharedEntities ??= new SharedEntities(registry: _registry);

    private NameSuggestions? _suggestions;

    /// <summary>"Did you mean …?" suffixes for name-resolution diagnostics.</summary>
    internal NameSuggestions Suggestions => _suggestions ??= new NameSuggestions(registry: _registry);

    /// <summary>The build's shape checker (see <see cref="ShapeEffectChecker"/>), made on first use.</summary>
    private ShapeEffectChecker? _shapeEffects;

    /// <summary>The language's own check over analyzed user bodies (<see cref="LanguageRules.CreateUserBodyCheck"/>),
    /// made on first use.</summary>
    private IUserBodyCheck? _userBodyCheck;

    private bool _userBodyCheckMade;

    /// <summary>Runs the build-time shape checks over the user programs, where the language checks ownership
    /// (a language without them checks shapes at run time instead).</summary>
    private void CheckShapeEffects(IEnumerable<Program> programs)
    {
        List<Program> list = programs.ToList();
        if (_registry.Rules.ChecksOwnership)
        {
            (_shapeEffects ??= new ShapeEffectChecker(report: ReportError, reportedCalls: _lockTokenDuplicateCalls))
                .Check(programs: list);
            _registry.RuntimeShapeUses |= _shapeEffects.RuntimeShapeUses;
            _registry.RuntimeShapeLoops.UnionWith(other: _shapeEffects.RuntimeShapeLoops);
            new WorkOneThreadChecker(report: ReportError).Check(programs: list);
            CheckWorkBoundCallables();
            new GuardAccessArgumentChecker(report: ReportError).Check(programs: list);
            new WorkCollectedChecker(warn: ReportWarning).Check(programs: list);
            new MemberKindGateChecker(registry: _registry, report: ReportError).Check(programs: list);
            new BoundLambdaChecker(report: AddError).Check(programs: list);
            if (_registry.Rules.ChecksAccessTokens)
            {
                new ViewedCopyChecker(report: ReportError).Check(programs: list);
            }
        }

        new EmitterReuseChecker(registry: _registry, report: ReportError).Check(programs: list);

        if (!_userBodyCheckMade)
        {
            _userBodyCheck = _registry.Rules.CreateUserBodyCheck(report: ReportError);
            _userBodyCheckMade = true;
        }

        _userBodyCheck?.Check(programs: list);
    }

    /// <summary>
    /// Phase 5: Type-annotate and verify all routine bodies.
    /// Runs after Phase 6/7 stub pre-passes because body analysis needs stubs in scope;
    /// runs before Phase 6 main pass because synthesis needs type-annotated AST.
    /// </summary>
    private void RunPhase5SemanticAnalysis(Program program)
    {
        _registry.PrepareDispatchMembers();
        AnalyzeBodies(program: program);
        CheckSharedDeclarationsAreBound(program: program);
        if (program.Location.FileName is { Length: > 0 } ownFile)
        {
            ReportDocNotes(files: [(program, ownFile)],
                importSnapshots: new Dictionary<string, HashSet<string>>(),
                moduleNameSnapshots: new Dictionary<string, string?>());
        }

        CheckShapeEffects(programs: [program]);
        AnalyzeSynthesizedBodies();
        // The routines written for `to[Work]` conversions are analyzed by now, so the routines a Work reaches are known.
        if (_registry.Rules.ChecksOwnership)
        {
            new GlobalThreadChecker(report: ReportError).Check(programs: [program]);
        }

        // M-0: Annotate stdlib expression types so desugaring passes can lower stdlib bodies
        // uniformly (OperatorLoweringPass, ExpressionLoweringPass, etc.).
        // Stdlib errors and warnings are suppressed from user-visible output -> use 'validate-stdlib' to surface them.
        // Snapshot mode: the RESTORED stdlib bodies were analyzed during snapshot capture; AnalyzeStdlibBodies
        // now iterates only the FRESHLY-loaded programs (cold: all; warm: on-demand imports), so it is a
        // no-op for the restored set and correctly analyzes modules the warm compile imported on-demand.
        // Base build (SeedAllStdlibRoutines) ALWAYS analyzes the whole stdlib eagerly — it must DEFINE every
        // routine for the precompiled base, which demand-from-`start` cannot (it only reaches what one entry
        // program uses). Only NORMAL builds take the demand path.
        if (SeedAllStdlibRoutines)
        {
            int errorsBeforeStdlib = _errors.Count;
            int warningsBeforeStdlib = _warnings.Count;
            AnalyzeStdlibBodies();
            if (_errors.Count > errorsBeforeStdlib)
            {
                TraceDroppedErrors(from: errorsBeforeStdlib);
                _errors.RemoveRange(index: errorsBeforeStdlib,
                    count: _errors.Count - errorsBeforeStdlib);
            }

            if (_warnings.Count > warningsBeforeStdlib)
            {
                _warnings.RemoveRange(index: warningsBeforeStdlib,
                    count: _warnings.Count - warningsBeforeStdlib);
            }
        }

        EagerSynthesizeAllWrapperForwarders();
    }

    /// <summary>
    /// Phase 6 (global): Runs registry-wide synthesis once after all Phase 4 analysis.
    /// Generates error-handling variants, wired routine bodies, prunes unused generics,
    /// then applies Phase 3 passes to generated variant bodies and stdlib programs.
    /// Immediately followed by Phase 8 global: lowers variant bodies and stdlib with type-aware passes.
    /// </summary>
    private void RunPhase6GlobalDesugaring()
    {
        // A token a link may have given is checked where it is used, and a container a running loop may walk where it
        // is changed, before the recovery variants are made.
        _runtimeChecks = new RuntimeCheckPass(registry: _registry);
        _runtimeChecks.Run(programs: _registry.UserPrograms.Select(selector: p => p.Program));
        DecideTasksCross();
        Stopwatch? swSub = SaTiming
            ? Stopwatch.StartNew()
            : null;

        void SubMark(string label)
        {
            if (swSub == null)
            {
                return;
            }

            swSub.Stop();
            Console.Error.WriteLine(value: $"    P6sub - {label}: {swSub.ElapsedMilliseconds} ms");
            swSub.Restart();
        }

        // BASE build only (SeedAllStdlibRoutines): const-generic Array[T,N] and other instances created
        // during stdlib body analysis carry the "defer until user code touches it" lazy flag, which
        // excludes them from AllConcreteGenericInstances (so GMP never monomorphizes them) and from the
        // routine sweeps below (so their derive stubs are never registered). A precompiled base must
        // DEFINE everything it references, so clear the flag on all of them here — before the derive-stub
        // registration + WiredRoutinePass body-building below and before Phase 8 monomorphization — so
        // their destroy/represent/hash derives are synthesized and emitted. Normal builds skip this
        // entirely (flag stays; entry-point liveness drives what gets materialized), so they are unchanged.
        if (SeedAllStdlibRoutines)
        {
            int materialized = _registry.MaterializeAllLazyStdlibTypes();
            if (SaTiming)
            {
                Console.Error.WriteLine(
                    value: $"    P6sub - MaterializeAllLazyStdlibTypes: {materialized} types");
            }
        }

        // Build the bodies of all on-demand-synthesized variants (Phase-5 demand + transitive) BEFORE the
        // desugaring pipeline, so they flow through the same variant-body lowering (PresetInlining,
        // control-flow, operator, etc.) the eager `emit` bodies get — otherwise a body's preset identifiers
        // (e.g. S64_MIN in try variant of floordiv) survive to codegen (RV-S958).
        DrainVariantBodyGenQueue();

        var ctx = new DesugaringContext(registry: _registry,
            routineBodies: _routineBodies,
            target: _target,
            buildMode: _buildMode)
        {
            VariantBodies = _variantBodies,
            SynthesizeAllDerives = SeedAllStdlibRoutines,
            RestoredVariantKeys = _memo.RestoredVariantKeys
        };
        new DesugaringPipeline(ctx: ctx).RunGlobal();
        SubMark(label: $"{nameof(DesugaringPipeline)}.RunGlobal");
        // Every failable routine's crashables are collected now (ErrorHandlingVariantPass): a `@throws` list is checked
        // against them.
        ValidateThrowsLists();
        // Capture variant bodies produced by ErrorHandlingVariantPass for codegen. On the warm-restore
        // path _variantBodies is pre-seeded with the captured stdlib variants, so ErrorHandlingVariantPass
        // only ADDS user variants here — the seeded restored ones survive for codegen.
        _variantBodies = ctx.VariantBodies;
        AnalyzeVariantBodies();
        AnalyzeWorkRoutinesOfGeneratedBodies();
        LowerLanguageEntitiesInVariantBodies(bodies: _variantBodies);
        SubMark(label: nameof(AnalyzeVariantBodies));

        // Phase 8 global: lower variant bodies and stdlib programs with type-aware passes.
        // Also pass synthesized operator bodies so CallOverloadResolutionPass can classify
        // the CallExpression nodes inside them (LoweringKind = Unknown otherwise).
        var synthesizedBodyStatements =
            _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
                elementSelector: kvp => kvp.Value.Body);
        // Phase 6.5: re-run wired-routine synthesis to catch tuple types (and any other
        // lazily-registered types) created during Phase 4 SA. The original Phase 6 sweep
        // could not see these because they did not yet exist in the registry.
        // Re-run AutoRegisterWiredRoutines first so user variants (registered in Phase 3
        // per-file via PreRegisterUserVariants, AFTER the Phase 3 global AutoRegister sweep)
        // get their represent/diagnose stubs registered before WiredRoutinePass synthesizes
        // bodies. MaybeRegisterWired is idempotent on existing memberRoutines.
        AutoRegisterWiredRoutines();
        SubMark(label: nameof(AutoRegisterWiredRoutines));

        var p7ctx = new PostprocessingContext(registry: _registry,
            variantBodies: _variantBodies,
            synthesizedBodies: synthesizedBodyStatements,
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies)
        {
            SynthesizeAllDerives = SeedAllStdlibRoutines
        };
        // WARM-GATE (②): variant bodies restored from a warm snapshot were fully lowered at capture
        // time, so re-running the ~15 RunGlobal lowering passes over them is an idempotent no-op — the
        // dominant warm cost of this phase. Temporarily remove the restored keys from the SHARED
        // _variantBodies dict (every RunGlobal pass iterates this one object) so each pass sweeps only
        // the USER-delta fresh keys, then restore them afterward (codegen reads the lowered bodies back
        // from _variantBodies). Safe because no pass looks up a variant body by a key it isn't currently
        // iterating (verified: no ContainsKey/TryGetValue and every indexer read is the loop's own key).
        // Cold path is untouched: _restoredVariantKeys is empty, so the block is skipped entirely.
        Dictionary<string, Statement>? stashedRestoredVariants = null;
        if (_memo.RestoredVariantKeys.Count > 0)
        {
            stashedRestoredVariants = new Dictionary<string, Statement>(
                capacity: _memo.RestoredVariantKeys.Count,
                comparer: StringComparer.Ordinal);
            foreach (string key in _memo.RestoredVariantKeys)
            {
                if (_variantBodies.TryGetValue(key: key, value: out Statement? restoredBody))
                {
                    stashedRestoredVariants[key: key] = restoredBody;
                    _variantBodies.Remove(key: key);
                }
            }
        }

        new PostprocessingPipeline(ctx: p7ctx).RunGlobal();
        if (stashedRestoredVariants != null)
        {
            foreach (KeyValuePair<string, Statement> kv in stashedRestoredVariants)
            {
                _variantBodies[key: kv.Key] = kv.Value;
            }
        }

        SubMark(label: $"{nameof(PostprocessingPipeline)}.RunGlobal");
    }

    /// <summary>The recovery variant bodies whose entity model is lowered already (each is lowered once).</summary>
    private readonly HashSet<string> _entityLoweredVariantKeys = new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// Lowers the entity model in the analyzed recovery variant bodies of routines written where entities are
    /// shared (a Mielia file): each body is a copy of its base taken before the base was lowered. A body restored
    /// from a warm snapshot was lowered when it was captured.
    /// </summary>
    private void LowerLanguageEntitiesInVariantBodies(Dictionary<string, Statement> bodies)
    {
        foreach (string key in bodies.Keys.ToList())
        {
            if (_memo.RestoredVariantKeys.Contains(item: key) || _entityLoweredVariantKeys.Contains(item: key) ||
                _registry.GetRoutineByExactKey(registryKey: key) is not { } routine)
            {
                continue;
            }

            Statement body = bodies[key: key];
            string? file = routine.Location?.FileName ?? body.Location.FileName;
            if (file == null || !_registry.EntitiesAreSharedIn(filePath: file))
            {
                continue;
            }

            _entityLoweredVariantKeys.Add(item: key);
            bodies[key: key] = _registry.CompilationRules.LowerEntitiesInVariantBody(body: body, routine: routine,
                registry: _registry);
        }
    }

    /// <summary>
    /// Lowers Mielia <c>entity E</c> local bindings to <c>Roamed[E]</c> biased-RC wrappers
    /// over all user programs. No-op for Revare programs.
    /// </summary>
    private void LowerLanguageEntityBindings()
    {
        foreach ((Program program, _, _) in _registry.UserPrograms)
        {
            _registry.Rules.LowerEntities(program: program, registry: _registry);
        }

        // The language's own library files hold entities the same way, once analyzed (the demand path lowers
        // a file it analyzes later in AnalyzeStdlibProgramOnDemand).
        if (_eagerStdlibAnalyzed)
        {
            foreach ((Program program, string filePath, _) in _registry.FreshlyLoadedStdlibPrograms)
            {
                if (_registry.EntitiesAreSharedIn(filePath: filePath))
                {
                    _registry.CompilationRules.LowerEntities(program: program, registry: _registry);
                }
            }
        }
    }

    /// <summary>
    /// Expands <c>is Crashable err</c> pattern clauses in user and stdlib programs so that the
    /// per-crashable <c>err.crash_message()</c> calls participate in liveness analysis before
    /// reachability runs.
    /// </summary>
    private void ExpandCrashableClauses(PostprocessingContext markerCtx,
        IReadOnlyList<(Program Program, string FilePath, string Module)> freshStdlib)
    {
        var crashablePass = new CrashableExpansionPass(ctx: markerCtx);
        foreach ((Program program, _, _) in _registry.UserPrograms)
        {
            crashablePass.Run(program: program);
        }

        foreach ((Program program, _, _) in freshStdlib)
        {
            crashablePass.Run(program: program);
        }
    }

    /// <summary>
    /// Phase 7: close reachable generic bodies up front so codegen no longer owns the
    /// common-case monomorphization entry point.
    /// </summary>
    /// <summary>
    /// Builds the variant-body dictionary passed into instantiation: the pre-transformed variant
    /// bodies plus every synthesized wrapper-forwarder body and derived-operator body on a generic
    /// owner type (GMP must monomorphize both; the generic-def version must not be emitted).
    /// </summary>
    private Dictionary<string, Statement> BuildMergedVariantBodies()
    {
        var mergedVariantBodies = new Dictionary<string, Statement>(dictionary: _variantBodies);
        foreach ((string key, (RoutineInfo Routine, Statement Body) pair) in _synthesizedBodies)
        {
            // Include wrapper forwarders AND derived operators on generic owner types.
            // GMP must monomorphize both; Phase C must not emit the generic-def version.
            if (pair.Routine.WrapperForwarderInnerMemberRoutine != null ||
                pair.Routine.OwnerType?.IsGenericDefinition == true)
            {
                mergedVariantBodies[key: key] = pair.Body;
            }
        }

        return mergedVariantBodies;
    }

    /// <summary>
    /// Adds to the variant bodies the wrapper forwarders onto a generic inner type synthesized since
    /// <paramref name="synthesizedBefore"/> was taken, ones <see cref="BuildMergedVariantBodies"/> would have added
    /// had they existed when it ran, lowered by the passes the variant bodies get before instantiation. A body
    /// already there is kept.
    /// </summary>
    private void MergeLateInstantiableBodies(HashSet<string> synthesizedBefore)
    {
        var late = new Dictionary<string, Statement>(comparer: StringComparer.Ordinal);
        foreach ((string key, (RoutineInfo Routine, Statement Body) pair) in _synthesizedBodies)
        {
            if (synthesizedBefore.Contains(item: key) || _variantBodies.ContainsKey(key: key))
            {
                continue;
            }

            // Only a forwarder onto a generic inner type (`Viewing[T].getitem` over `List[T]`): its instances need the
            // template rewritten for the concrete type. One onto a plain type (`Modifying[T].find` over `Text`) is
            // taken from the synthesized bodies by the collector as it is.
            if (pair.Routine.WrapperForwarderInnerGenericDef is { IsGenericDefinition: true })
            {
                late[key: key] = pair.Body;
            }
        }

        if (late.Count == 0)
        {
            return;
        }

        // The passes RunPhase7Instantiation runs on the variant bodies before instantiation, on these alone.
        var lateCtx = new PostprocessingContext(registry: _registry,
            variantBodies: late,
            synthesizedBodies: _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
                elementSelector: kvp => kvp.Value.Body),
            target: _target,
            buildMode: _buildMode);
        new Lowering.Passes.AccessLoweringPass(registry: _registry).RunOnVariantBodies(ctx: lateCtx);
        new ScopeTeardownLoweringPass(ctx: lateCtx).RunOnVariantBodies();
        new TemporaryTeardownPass(ctx: lateCtx).RunOnBodies(bodies: lateCtx.VariantBodies);
        foreach ((string key, Statement body) in lateCtx.VariantBodies)
        {
            _variantBodies[key: key] = body;
        }
    }

    /// <summary>Instantiation context retained from <see cref="RunPhase7Instantiation"/> so the pull
    /// collector's shadow can run post-Phase-9 (see <c>_shadowCtx</c> assignment / RunPhase8Postprocessing).</summary>
    private InstantiationContext? _shadowCtx;

    private void RunPhase7Instantiation()
    {
        // Include wrapper forwarder bodies in variantBodies so GMP can rewrite them with
        // concrete type substitutions. Without this, GMP creates empty-body sentinels for
        // concrete forwarder instances instead of properly monomorphized bodies.
        Dictionary<string, Statement> mergedVariantBodies = BuildMergedVariantBodies();

        // WARM GATE: the teardown/temp-teardown/marker passes below re-walk EVERY variant body each warm
        // run. Restored variant bodies (from the snapshot) were already teardown/marker-lowered at capture,
        // and those passes are idempotent on an already-lowered body (proven: warm output == cold), so the
        // re-walk is pure wasted work. Stash the restored keys OUT of mergedVariantBodies for the duration of
        // those passes (so they only touch the fresh user-delta bodies), then restore them BEFORE reachability
        // /GMP, which must still walk the FULL set for liveness. Cold path: _restoredVariantKeys is empty →
        // no-op. mergedVariantBodies IS ctx.VariantBodies (shared object), so removing/re-adding here is what
        // the passes and the fixpoint below observe.
        Dictionary<string, Statement>? stashedP8Variants = null;
        long _p8GateStash = 0;
        if (_memo.RestoredVariantKeys.Count > 0)
        {
            Stopwatch? _swGate = SaTiming
                ? Stopwatch.StartNew()
                : null;
            stashedP8Variants =
                new Dictionary<string, Statement>(comparer: StringComparer.Ordinal);
            foreach (string key in _memo.RestoredVariantKeys)
            {
                if (mergedVariantBodies.TryGetValue(key: key, value: out Statement? body))
                {
                    stashedP8Variants[key: key] = body;
                    mergedVariantBodies.Remove(key: key);
                }
            }

            _p8GateStash = _swGate?.ElapsedMilliseconds ?? 0;
        }

        var ctx = new InstantiationContext(registry: _registry,
            userPrograms: _registry.UserPrograms,
            routineBodies: _routineBodies,
            options: new InstantiationOptions
            {
                VariantBodies = mergedVariantBodies,
                InstantiatedGenericBodies = _instantiatedGenericBodies,
                Target = _target,
                BuildMode = _buildMode,
                StdlibTemplateBodies = _memo.WarmStdlibRoutineBodies,
                RestoredVariantKeys = _memo.RestoredVariantKeys,
                ResidentInstanceKeys = ResidentInstanceKeys
            }) { SaTiming = SaTiming, SeedAllStdlibRoutines = SeedAllStdlibRoutines };

        // Rewrite Accessing[T]/Controlling[T] params to inner T before reachability so
        // the resulting RegistryKeys / mangled names captured downstream match codegen.
        // Call-site refer/control coercion was already injected during SA argument binding.
        // Pass mergedVariantBodies (not _variantBodies) so the dict used by reachability/GMP
        // gets re-keyed to the post-mutation form.
        var markerCtx = new PostprocessingContext(registry: _registry,
            variantBodies: mergedVariantBodies,
            synthesizedBodies: _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
                elementSelector: kvp => kvp.Value.Body),
            target: _target,
            buildMode: _buildMode);

        // The `viewing` / `modifying` blocks and `g.view()` / `g.modify()` arguments become plain calls here, before
        // scope teardown, so the handles they keep are torn down like any local, and before reachability, so their
        // calls drive liveness. (The checks that need the blocks as written ran in Phase 5.)
        var accessLowering = new Lowering.Passes.AccessLoweringPass(registry: _registry);
        foreach ((Program program, _, _) in _registry.UserPrograms)
        {
            accessLowering.Run(program: program);
        }

        accessLowering.RunOnVariantBodies(ctx: markerCtx);

        // Mielia only: lower `entity E` bindings to a `Roamed[E]` biased-RC backing. MUST run BEFORE
        // scope-teardown below so teardown inserts `Roamed.destroy` (→ release → cycle-collector
        // chain) for entity locals instead of a bare-entity `destruct` (which double-frees an alias
        // and never reaches the RC/cc machinery). Also before reachability, so the roam/promote/lock/
        // cc hooks seed off the live `Roamed` wrapper type. No-op for Revare.
        LowerLanguageEntityBindings();

        // Insert scope-exit `destruct()` calls BEFORE reachability (so the calls drive liveness —
        // no manual seeding needed) and BEFORE the marker pass (so Accessing[T]/Controlling[T]
        // params are still protocol-typed and excluded as access types, not yet stripped to the
        // inner entity). Generic bodies are processed here too, then monomorphized with the calls.
        // Warm-restore: the restored stdlib programs already carry teardown/temp-teardown/marker/
        // crashable lowering from the capture, so re-running those passes on them would double-apply and
        // diverge. Only the FRESHLY-loaded stdlib programs (cold: all; warm: on-demand imports) need it.
        // Reachability + GMP below still walk the FULL (restored + fresh) StdlibPrograms.
        List<(Program Program, string FilePath, string Module)> freshStdlib =
            _registry.FreshlyLoadedStdlibPrograms;

        var teardownPass = new ScopeTeardownLoweringPass(ctx: markerCtx);
        foreach ((Program program, _, _) in _registry.UserPrograms)
        {
            teardownPass.Run(program: program);
        }

        // A library file the demand path analyzes later carries no types yet, and both teardown passes need
        // them (a local's type comes from its initializer), so such a file gets them right after its own
        // analysis and lowering (AnalyzeStdlibProgramOnDemand) instead of here.
        List<(Program Program, string FilePath, string Module)> analyzedStdlib = _eagerStdlibAnalyzed
            ? freshStdlib
            : [];
        foreach ((Program program, _, _) in analyzedStdlib)
        {
            teardownPass.Run(program: program);
        }

        teardownPass.RunOnVariantBodies();

        // Tear down owned RVALUE temporaries (heap-owning receiver/discarded producers) that the
        // binding-only ScopeTeardownLoweringPass cannot see. Runs AFTER teardown so it never
        // double-frees the temps' bindings, and BEFORE reachability so its destroy calls drive
        // liveness. Stdlib + variant bodies are already Phase-8 lowered here (when→if done); USER
        // programs are lowered later (Phase 8 per-file), so they get this pass in RunPhase8Postprocessing.
        var tempTeardownPass = new TemporaryTeardownPass(ctx: markerCtx);
        foreach ((Program program, _, _) in analyzedStdlib)
        {
            tempTeardownPass.Run(program: program);
        }

        tempTeardownPass.RunOnBodies(bodies: markerCtx.VariantBodies);

        // MarkerProtocolDesugarPass. The warm-daemon RV-S413 false positive is ALREADY fixed by routing
        // marker protocols through the ordinary generic-bound desugar in SignatureResolver: a param is now
        // a bound generic, never a bare marker protocol, so RewriteAllSignatures finds no marker param to
        // erase in place — the shared/cached RoutineInfo is no longer mutated, so the cache can't be
        // poisoned. The pass is kept because its expression cleanup + late-resolution/instantiated-body
        // re-keying is still load-bearing for non-marker lowering (e.g. Sender-of-T GMCE construction).
        // Fully removing it requires separately solving that GMCE-lowering gap (warm-restore-gmce-bug).
        // The marker-protocol erase pass is no longer needed: marker protocols now desugar to generic
        // bounds in SignatureResolver, so no bare marker-protocol param reaches this pass for erasure.
        // Re-keying via RewriteAllSignatures is also disabled. The GMCE-lowering gap it addressed
        // (Sender-of-T construction) is tracked separately.

        // Restore the stashed restored variant bodies BEFORE reachability/GMP — the fixpoint below must walk
        // the FULL (restored + fresh) set for liveness (its GMP re-monomorphization short-circuits on the
        // already-present InstantiatedGenericBodies keys, so this only re-adds them for the liveness WALK).
        if (stashedP8Variants != null)
        {
            foreach (KeyValuePair<string, Statement> kv in stashedP8Variants)
            {
                mergedVariantBodies[key: kv.Key] = kv.Value;
            }

            if (SaTiming)
            {
                Console.Error.WriteLine(
                    value:
                    $"  Phase 8 warm-gate - skipped teardown/marker on {stashedP8Variants.Count} restored variants (stash {_p8GateStash} ms)");
            }
        }

        // Expand `is Crashable err` clauses BEFORE reachability so that the new
        // per-crashable `err.crash_message()` calls participate in liveness analysis.
        // Without this, the fanout happens in Phase 8 and the crash_message memberRoutine on
        // each concrete crashable is never marked reachable -> linker errors.
        ExpandCrashableClauses(markerCtx: markerCtx, freshStdlib: freshStdlib);

        // Fold constant list-returning BuilderQuery reflection calls (routine_names/protocols/annotations/…)
        // into inline analyzed List[Text] literals BEFORE reachability, so RRP walks the literal (seeding its
        // from_literal builder) rather than a per-type reflection routine — no such routine is synthesized, so
        // none survives into codegen. Must run after the marker/crashable AST rewrites above (stable call
        // shape) and before ReachableGenericCollectionPass/RRP below.
        new BuilderQueryReflectionFold(registry: _registry,
            variantBodies: _variantBodies,
            analyzeList: (list, expectedType) => AnalyzeListLiteralExpression(list: list, expectedType: expectedType))
           .Run();

        // Full-stdlib-closure FIXPOINT (only when SeedAllStdlibRoutines is set, i.e. building the precompiled
        // stdlib base): each reachability+monomorphization round materializes new instances whose bodies then
        // reference STILL-MORE concrete instances a single pass never seeded. Re-run reachability (which
        // re-seeds ALL concrete routines, now including the freshly-materialized ones) + monomorphization
        // until InstantiatedGenericBodies stops growing → the full closure the base must define. Bounded (the
        // instance set is finite; the guard caps any runaway). Normal builds run exactly ONE round (the
        // while-condition is false) → byte-identical.
        RunReachabilityMonomorphizationFixpoint(ctx: ctx);

        _variantBodies = ctx.VariantBodies;
        _instantiatedGenericBodies = ctx.InstantiatedGenericBodies;
        _liveRoutineKeys = ctx.LiveRoutineKeys.ToArray();
        _liveOwnerTypeNames = ctx.LiveOwnerTypeNames.ToArray();
        // Retain the instantiation context so the pull collector's SHADOW can run AFTER per-program Phase 9
        // lowering (RunPhase8Postprocessing), where user bodies have their subscript/operator calls lowered
        // to real getitem/member CallExpressions — the entry-point walk needs those to follow start()'s chain.
        _shadowCtx = ctx;
        ctx.PreparedRoutineIndex = _preparedRoutineIndex;
        ctx.PreparedBodyIndex = _preparedBodyIndex;
        // Stage-2 (pull/(B)): bind the demand-resolution hook so the collector can analyze a reached
        // stdlib file on first touch. No-op until the Stage-5 flip (guarded by _eagerStdlibAnalyzed).
        ctx.AnalyzeRoutineOnDemand = AnalyzeStdlibProgramOnDemand;
        // Bind the sibling hook that SA-annotates a derive-template body the collector clones per concrete
        // owner (lt/le/gt/ge from compare, represent/compare/… on a plain type) — the raw template body needs types
        // resolved in the owner's context before the fresh-body lowering sweep folds its operators.
        ctx.AnalyzeMaterializedDeriveBody = AnalyzeMaterializedDeriveBodyOnDemand;
        ctx.AnalyzePerUseBody = AnalyzePerUseBodyOnDemand;
        ctx.CheckInstanceBody = CheckBitReadsInInstance;
        ctx.BuildVariantArmExtractorBody = BuildVariantArmExtractorBody;

        // v0.2.0 may-suspend effect analysis over the call graph RoutineReachabilityPass populated
        // (in either the timed or pipeline path above). Runs here — after both branches — so it is
        // computed exactly once regardless of SaTiming. Empty for any program that never reaches a
        // suspend primitive (all current code), so codegen instruments nothing extra.
        ComputeMaySuspend(ctx: ctx);

        // Classify call expressions (set LoweringKind) in rewritten instantiated generic bodies.
        // GenericAstRewriter preserves source-AST structure but doesn't re-classify emit's try variant
        // and other wired calls — they stay Unknown and cause codegen exceptions if not fixed here.
        var classCtx = new PostprocessingContext(registry: _registry,
            variantBodies: _variantBodies,
            target: _target,
            buildMode: _buildMode);
        // WARM GATE: restored instantiation bodies were already call-classified at capture; only re-classify
        // the FRESH (user-delta) ones. Cold path: _restoredInstantiationKeys empty → classifies all.
        new CallOverloadResolutionPass(ctx: classCtx).RunOnStatements(
            statements: _instantiatedGenericBodies
                       .Where(predicate: kv => !_memo.RestoredInstantiationKeys.Contains(item: kv.Key))
                       .Select(selector: kv => kv.Value.Ast.Body));
    }

    /// <summary>
    /// Runs the reachability + monomorphization passes (ReachableGenericCollection →
    /// RoutineReachability → GenericClosure), then canonicalizes. For a normal build this executes
    /// exactly ONE round; only a full-stdlib-closure base build (<c>SeedAllStdlibRoutines</c>)
    /// re-runs the round until <c>InstantiatedGenericBodies</c> stops growing (bounded by a guard).
    /// </summary>
    private void RunReachabilityMonomorphizationFixpoint(InstantiationContext ctx)
    {
        // PULL UNIFICATION: for NORMAL builds the demand collector (RunShadowCollectorIfNeeded ->
        // RoutineCollectionPass) is the SOLE monomorphizer + liveness authority — it OVERWRITES
        // _liveRoutineKeys/_liveOwnerTypeNames and builds InstantiatedGenericBodies. The push reachability
        // walk below merely DUPLICATED that work and, running first, POLLUTED the shared registry by
        // materializing instances the demand walk never reaches (e.g. Range[U64] pulled in via reflection
        // over-reach), which the demand collector then inherited — the warm/cold define-set divergence.
        // Skip the whole push fixpoint for normal builds; keep it ONLY for the base build, whose eager
        // GenericClosurePass must define the ENTIRE stdlib closure (demand-from-start cannot).
        if (!ctx.SeedAllStdlibRoutines)
        {
            return;
        }

        int prevCount;
        int guard = 0;
        do
        {
            prevCount = ctx.InstantiatedGenericBodies.Count;
            if (SaTiming)
            {
                var sw = Stopwatch.StartNew();

                void Step(string label)
                {
                    sw.Stop();
                    Console.Error.WriteLine(
                        value: $"  Phase 8 sub - {label}: {sw.ElapsedMilliseconds} ms");
                    sw.Restart();
                }

                new ReachableGenericCollectionPass(ctx: ctx).Run();
                Step(label: nameof(ReachableGenericCollectionPass));
                // Base-only path: GenericClosurePass builds the WHOLE stdlib closure eagerly. (The push
                // RoutineReachabilityPass walk is gone — the demand collector is the sole walk for normal
                // builds, and base emits everything via the closure + empty LiveRoutineKeys.)
                new GenericClosurePass(ctx: ctx).Run();
                Step(label: nameof(GenericClosurePass));
            }
            else
            {
                new ReachableGenericCollectionPass(ctx: ctx).Run();
                // Base-only path: eager full-stdlib closure. (No push RoutineReachabilityPass.)
                new GenericClosurePass(ctx: ctx).Run();
            }
        } while (ctx.SeedAllStdlibRoutines && ctx.InstantiatedGenericBodies.Count != prevCount &&
                 ++guard < 20);

        if (ctx.SeedAllStdlibRoutines)
        {
            new GenericClosurePass(ctx: ctx).RunIsolatedTail();
        }

        GenericCanonicalizationPass.Run();
        if (SaTiming && ctx.SeedAllStdlibRoutines)
        {
            Console.Error.WriteLine(value: $"  Phase 8 base-closure fixpoint rounds={guard + 1}");
        }
    }

    /// <summary>
    /// Runs the v0.2.0 may-suspend fixpoint over the call graph that
    /// <c>RoutineReachabilityPass</c> populated, storing the result for codegen's 9-2
    /// cancellation instrumentation. Optional <c>RV_MAYSUSPEND_DUMP</c> writes the set for probes.
    /// </summary>
    private void ComputeMaySuspend(InstantiationContext ctx)
    {
        IReadOnlyCollection<string> maySuspend =
            new MaySuspendAnalysis(callGraph: ctx.MaySuspendGraph).Compute()
               .ToArray();
        foreach (string key in maySuspend)
        {
            ctx.MaySuspendRoutineKeys.Add(item: key);
        }

        _maySuspendRoutineKeys = maySuspend;

        string? dumpPath = DiagnosticFlags.MaySuspendDump;
        if (!string.IsNullOrEmpty(value: dumpPath))
        {
            var lines = new List<string> { "=== MAY-SUSPEND ROUTINES ===" };
            lines.AddRange(collection: maySuspend.OrderBy(keySelector: s => s));
            File.WriteAllLines(path: dumpPath, contents: lines);
        }
    }

    /// <summary>
    /// Phase 4 (syntax prepass): Syntax-only lowering that requires no type information.
    /// Runs before Phase 5 annotates ResolvedType on expressions.
    /// </summary>
    private void RunPhase4SyntaxPrepass(Program program)
    {
        var ctx = new DesugaringContext(registry: _registry,
            routineBodies: _routineBodies,
            target: _target,
            buildMode: _buildMode) { CurrentFile = (_currentFilePath, _currentModuleName) };
        new DesugaringPipeline(ctx: ctx).Run(program: program);
    }

    /// <summary>
    /// Phase 8 (per-file): Type-aware lowering on a verified, type-annotated program.
    /// Runs after Phase 5 has annotated ResolvedType on all expressions.
    /// </summary>
    private void RunPhase8Postprocessing(Program program)
    {
        var ctx = new PostprocessingContext(registry: _registry,
            variantBodies: _variantBodies,
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies);
        // Now that Phase 7 has produced the concrete instances, lower any carrier-return sites inside
        // them (a monomorphized try/check/lookup variant) to real record construction.
        new VariantReturnLoweringPass(ctx: ctx).RunOnMonomorphizedBodies();
        // Inline simple iterator `emit!` bodies into their for-loops before the rest of Phase 8
        // lowering, replacing the `emit`'s try variant call with the spliced advance. By Phase 8 the concrete
        // `emit!` bodies are already monomorphized (Phase 7 ran), so the lookup succeeds; the
        // spliced body then flows through the normal Phase 8 lowering below. Composed/filtering
        // iterators fall back to the existing `emit`'s try variant loop.
        new IteratorInlineLoweringPass(registry: _registry, monoBodies: _instantiatedGenericBodies)
           .Run(program: program);
        new PostprocessingPipeline(ctx: ctx).Run(program: program);

        // A lambda lifted above that can fail beneath its call got a recovery variant its routine value carries
        // (LambdaLiftingPass.RecoverEntryFor): build, analyze and lower its body now.
        if (_variantBodyGenQueue.Count > 0)
        {
            FinalizeLateVariantBodies();
        }

        // Rvalue-temporary teardown for user code, now that Phase 8 has lowered when→if so the
        // producing calls sit in real statements. ScopeTeardownLoweringPass already ran (pre-lowering,
        // step 4) and will not revisit this program, so the temps' bindings are freed exactly once by
        // the destroy calls this pass emits (codegen emit-on-demand resolves the concrete destroy).
        // The locals the lowering made that own a value (a hoisted `when` subject) came after scope teardown,
        // so they get their destroys from its late run, first, so the temporaries' spills see them in place.
        new ScopeTeardownLoweringPass(ctx: ctx).RunLate(program: program);
        new TemporaryTeardownPass(ctx: ctx).Run(program: program);
    }


    /// <summary>
    /// Builds, analyzes and lowers the variant bodies queued while a user program was lowered (the recovering
    /// entries of the lambdas it lifted), and only those: every other variant body is lowered already, and the
    /// global variant pipelines are not safe to run over a lowered body twice.
    /// </summary>
    private void FinalizeLateVariantBodies()
    {
        var priorKeys = new HashSet<string>(collection: _variantBodies.Keys, comparer: StringComparer.Ordinal);
        DrainVariantBodyGenQueue();
        Dictionary<string, Statement> fresh = _variantBodies
                                              .Where(predicate: kv => !priorKeys.Contains(item: kv.Key) &&
                                                                      !_memo.RestoredVariantKeys.Contains(
                                                                          item: kv.Key))
                                              .ToDictionary(keySelector: kv => kv.Key,
                                                   elementSelector: kv => kv.Value,
                                                   comparer: StringComparer.Ordinal);
        if (fresh.Count == 0)
        {
            return;
        }

        foreach ((string key, Statement body) in fresh)
        {
            if (_registry.GetRoutineByExactKey(registryKey: key) is { } variantInfo)
            {
                AnalyzeCompilerGeneratedBody(routineInfo: variantInfo, body: body);
            }
        }

        LowerLanguageEntitiesInVariantBodies(bodies: fresh);

        var dctx = new DesugaringContext(registry: _registry,
            routineBodies: _routineBodies,
            target: _target,
            buildMode: _buildMode)
        {
            VariantBodies = fresh,
            RestoredVariantKeys = _memo.RestoredVariantKeys
        };
        // The variant-body steps of DesugaringPipeline.RunGlobal, without its eager variant generation.
        new PresetInliningPass(ctx: dctx).RunOnVariantBodies();
        new ControlFlowLoweringPass(ctx: dctx).RunOnVariantBodies();
        new GenericCallLoweringPass(ctx: dctx).RunOnVariantBodies();
        var pctx = new PostprocessingContext(registry: _registry,
            variantBodies: dctx.VariantBodies,
            synthesizedBodies: new Dictionary<string, Statement>(),
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies);
        new PostprocessingPipeline(ctx: pctx).RunGlobal();
        // The teardown the other variant bodies got before instantiation.
        new ScopeTeardownLoweringPass(ctx: pctx).RunOnVariantBodies();
        new TemporaryTeardownPass(ctx: pctx).RunOnBodies(bodies: pctx.VariantBodies);
        foreach ((string key, Statement body) in pctx.VariantBodies)
        {
            _variantBodies[key: key] = body;
        }
    }

    /// <summary>
    /// Writes the routines of each stored protocol value (<c>Dispatched[P]</c>) once the program is lowered: the
    /// lowering noted every concrete type a place of the protocol is given, so each dispatch switches over exactly
    /// those (<see cref="DispatchSynthesis"/>). The bodies are analyzed and lowered as the late recovery variants are,
    /// and join the builder-written bodies the demand collection walks.
    /// </summary>
    private void SynthesizeDispatchBodies()
    {
        foreach ((string key, (RoutineInfo routine, Statement body)) in WriteDispatchBodies(onlyGrown: false))
        {
            _synthesizedBodies[key: key] = (routine, body);
        }
    }

    /// <summary>How many stored types each <c>Dispatched[P]</c> (by its full name) had when its routines were last
    /// written.</summary>
    private readonly Dictionary<string, int> _dispatchArmsWritten = new(comparer: StringComparer.Ordinal);

    /// <summary>
    /// Writes, analyzes and lowers the routines of the stored protocol values: all of them, or with
    /// <paramref name="onlyGrown"/> those given a stored type since they were last written (a monomorphized body the
    /// demand walk built puts a value of its type argument into a place). Gives the lowered bodies by routine key.
    /// </summary>
    private Dictionary<string, (RoutineInfo Routine, Statement Body)> WriteDispatchBodies(bool onlyGrown)
    {
        var result = new Dictionary<string, (RoutineInfo Routine, Statement Body)>(comparer: StringComparer.Ordinal);
        List<(RoutineInfo Routine, Statement Body)> written = new DispatchSynthesis(registry: _registry).Run(
            include: dispatched => !onlyGrown ||
                                   _dispatchArmsWritten.GetValueOrDefault(key: dispatched.FullName, defaultValue: -1) !=
                                   _registry.DispatchArms(dispatched: dispatched).Count);
        foreach (RecordTypeSymbol dispatched in _registry.DispatchedTypes)
        {
            _dispatchArmsWritten[key: dispatched.FullName] = _registry.DispatchArms(dispatched: dispatched).Count;
        }

        if (written.Count == 0)
        {
            return result;
        }

        CheckDispatchTypeHashes();
        var fresh = new Dictionary<string, Statement>(comparer: StringComparer.Ordinal);
        var routines = new Dictionary<string, RoutineInfo>(comparer: StringComparer.Ordinal);
        foreach ((RoutineInfo routine, Statement body) in written)
        {
            AnalyzeCompilerGeneratedBody(routineInfo: routine, body: body);
            fresh[key: routine.RegistryKey] = body;
            routines[key: routine.RegistryKey] = routine;
        }

        LowerLanguageEntitiesInVariantBodies(bodies: fresh);
        var dctx = new DesugaringContext(registry: _registry,
            routineBodies: _routineBodies,
            target: _target,
            buildMode: _buildMode) { VariantBodies = fresh, RestoredVariantKeys = _memo.RestoredVariantKeys };
        new PresetInliningPass(ctx: dctx).RunOnVariantBodies();
        new ControlFlowLoweringPass(ctx: dctx).RunOnVariantBodies();
        new GenericCallLoweringPass(ctx: dctx).RunOnVariantBodies();
        var pctx = new PostprocessingContext(registry: _registry,
            variantBodies: dctx.VariantBodies,
            synthesizedBodies: new Dictionary<string, Statement>(),
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies);
        new PostprocessingPipeline(ctx: pctx).RunGlobal();
        new ScopeTeardownLoweringPass(ctx: pctx).RunOnVariantBodies();
        new TemporaryTeardownPass(ctx: pctx).RunOnBodies(bodies: pctx.VariantBodies);
        foreach ((string key, Statement body) in pctx.VariantBodies)
        {
            if (routines.TryGetValue(key: key, value: out RoutineInfo? routine))
            {
                result[key: key] = (routine, body);
            }
        }

        return result;
    }

    /// <summary>
    /// Two types of one build with the same type hash would take each other's arm in a dispatch: a build error naming
    /// both, for every pair among the types a protocol place is given.
    /// </summary>
    private void CheckDispatchTypeHashes()
    {
        var seen = new Dictionary<ulong, TypeSymbol>();
        foreach (RecordTypeSymbol dispatched in _registry.DispatchedTypes)
        {
            foreach (TypeSymbol arm in _registry.DispatchArms(dispatched: dispatched))
            {
                TypeSymbol named = TypeRegistry.DispatchArmEntity(type: arm) ?? arm;
                ulong hash = TypeRegistry.DispatchTypeHash(type: arm);
                if (seen.TryGetValue(key: hash, value: out TypeSymbol? other) && other.FullName != named.FullName)
                {
                    ReportError(code: SemanticDiagnosticCode.DispatchTypeHashCollision,
                        message: $"'{named.Name}' and '{other.Name}' have the same type hash ({hash}), so a place of a " +
                                 "protocol that holds either couldn't tell them apart. Rename one of the two types.",
                        location: named.Location ?? other.Location ?? dispatched.Location!);
                    continue;
                }

                seen[key: hash] = named;
            }
        }
    }

    /// <summary>Stamps the last emitter-facing decisions on every routine body of a program: how each
    /// construction is built (<see cref="ConstructionLoweringPass"/>), the use-after-steal guards (<see cref="StealGuardLoweringPass"/>), each crash as a <c>crash_report</c>
    /// call (<see cref="CrashLoweringPass"/>) and the entity behind each wrapper access
    /// (<see cref="WrapperProjectionLoweringPass"/>).</summary>
    private void AnnotateForBackend(Program program)
    {
        AstWalker.Walk(root: program,
            visit: node =>
            {
                // A generic template is never emitted: each instantiation's concrete copy is annotated itself, and
                // a template annotated here would hand its stamps (types still holding its parameters) to every copy.
                if (node is RoutineDeclaration { Body: { } body } routine &&
                    routine.ResolvedInfo is not ({ IsGenericDefinition: true } or { OwnerType.IsGenericDefinition: true }))
                {
                    AnnotateBodyForBackend(body: body,
                        everStolen: routine.EverStolenVariableNames,
                        routine: routine.ResolvedInfo);
                }
            });
    }

    private void AnnotateBodyForBackend(Statement body, HashSet<string>? everStolen, RoutineInfo? routine)
    {
        LiteralTypeStampPass.Run(body: body, registry: _registry);
        CreateMeLoweringPass.Run(body: body, routine: routine);
        FallOffReturnLoweringPass.Run(body: body, routine: routine);
        LocalTypeStampPass.Run(body: body);
        LocalStorageLoweringPass.Run(body: body);
        ConstructionLoweringPass.Run(body: body, registry: _registry);
        CallArgumentOrderPass.Run(body: body);
        StealGuardLoweringPass.Run(body: body, everStolen: everStolen, registry: _registry);
        CrashLoweringPass.Run(body: body, routine: routine, registry: _registry);
        MaybeReturnLoweringPass.Run(body: body, routine: routine, registry: _registry);
        WrapperProjectionLoweringPass.Run(body: body, registry: _registry);
        AddressLoweringPass.Run(body: body, registry: _registry);
        CallBindingPass.Run(body: body, routine: routine, registry: _registry);
        LinkLoweringPass.Run(body: body, registry: _registry);
        TextLiteralLoweringPass.Run(body: body, registry: _registry);
        BitArrayLiteralLoweringPass.Run(body: body, registry: _registry);
        RepresentationCastPass.Run(body: body);
    }

    /// <summary>
    /// Phase 9: validates that postprocessing produced a backend-safe normalized AST.
    /// </summary>
    private void RunPhase9PostDesugarChecks()
    {
        var reprPass = new BackendRepresentationPass(registry: _registry, target: _target);
        var validator = new BackendEntryValidator(registry: _registry);

        // SaTiming diagnostic: split the three loops. These are cheap (single-digit ms) — the bulk once
        // attributed to "PostDesugarChecks" was actually the demand collector (RunShadowCollectorIfNeeded),
        // now timed separately by its own `mark` in RunMultipleFullPipeline.
        System.Diagnostics.Stopwatch? sw = SaTiming
            ? System.Diagnostics.Stopwatch.StartNew()
            : null;
        void Mark(string label)
        {
            if (sw == null)
            {
                return;
            }

            Console.Error.WriteLine(value: $"    P9sub - {label}: {sw.ElapsedMilliseconds} ms");
            sw.Restart();
        }

        foreach ((Program program, _, _) in _registry.UserPrograms)
        {
            AnnotateForBackend(program: program);
            reprPass.Run(program: program);
            foreach (SemanticError error in validator.ValidateProgram(program: program))
            {
                AddError(error: error);
            }
        }

        Mark(label: $"user-programs repr ({_registry.UserPrograms.Count} prog)");

        // A stdlib program is annotated for the backend once its bodies were analyzed and lowered in this build,
        // as a user program is: annotation is the last step, after analysis. A file this build never analyzed
        // keeps its bodies as parsed, because analysis may still come to it later: a warm build analyzes the
        // snapshot's files on demand, and a body annotated before that analysis carries lowered nodes the
        // analyzer has no rule for (a text literal's #constant_data came back typed <error>). Each warm build
        // works on its own clone of every stdlib program, so annotating one in place is private to the build.
        // The snapshot capture analyzes no bodies for keeps, so it annotates none.
        // Only the routines a backend will define are annotated (the live set, when the collector made one), which
        // keeps this to the few routines a small program reaches instead of every routine of every file it touched.
        if (!CapturingSnapshot)
        {
            HashSet<string>? live = _liveRoutineKeys.Count > 0
                ? new HashSet<string>(collection: _liveRoutineKeys, comparer: StringComparer.Ordinal)
                : null;
            foreach ((Program stdlibProgram, string filePath, _) in _registry.StdlibPrograms)
            {
                if (!_eagerStdlibAnalyzed && !_demandAnalyzedFiles.Contains(item: filePath))
                {
                    continue;
                }

                foreach (RoutineDeclaration routine in DeclaredRoutines(program: stdlibProgram))
                {
                    if (routine.Body is not { } body ||
                        routine.ResolvedInfo is { IsGenericDefinition: true } or { OwnerType.IsGenericDefinition: true } ||
                        live != null && routine.ResolvedInfo is { } info && !info.IsLiftedFromLambda &&
                        !live.Contains(item: info.RegistryKey))
                    {
                        continue;
                    }

                    AnnotateBodyForBackend(body: body,
                        everStolen: routine.EverStolenVariableNames,
                        routine: routine.ResolvedInfo);
                    reprPass.Run(statement: body);
                }
            }
        }

        int variantsDone = 0;
        foreach ((string key, Statement body) in _variantBodies)
        {
            // Warm-restore: variants captured from the snapshot were already repr'd + validated.
            if (_memo.RestoredVariantKeys.Contains(item: key))
            {
                continue;
            }

            RoutineInfo? variantRoutine = _registry.LookupRoutine(fullName: key) ??
                                          (_synthesizedBodies.TryGetValue(key: key,
                                              value: out (RoutineInfo Routine, Statement Body) synthesized)
                                              ? synthesized.Routine
                                              : null);
            AnnotateBodyForBackend(body: body,
                everStolen: null,
                routine: variantRoutine);
            reprPass.Run(statement: body);
            foreach (SemanticError error in validator.ValidateStatement(statement: body,
                         parameterNames: variantRoutine?.Parameters.Select(selector: p => p.Name)))
            {
                AddError(error: error with { Message = $"[{key}] {error.Message}" });
            }

            variantsDone++;
        }

        Mark(label: $"variant-bodies repr ({variantsDone}/{_variantBodies.Count} done)");

        int instancesDone = 0;
        int instancesSkipped = 0;
        foreach ((string key, MonomorphizedBody mono) in _instantiatedGenericBodies)
        {
            // Warm-restore: instantiations captured from the snapshot were already repr'd + validated.
            if (_memo.RestoredInstantiationKeys.Contains(item: key))
            {
                instancesSkipped++;
                continue;
            }

            // Incremental JIT: this instance's codegen'd IR is already in the disk cache, so its body will
            // be served from disk (M2b hit) and NEVER re-emitted this run — repr+validate is redundant. Safe
            // ONLY because the same cache gates codegen: cached ⟺ codegen-skipped, so no un-repr'd body reaches
            // the backend. (See SkipInstanceCheckIfIrCached; null on every non-JIT path.)
            if (SkipInstanceCheckIfIrCached?.Invoke(arg: mono.Info) == true)
            {
                instancesSkipped++;
                continue;
            }

            try
            {
                AnnotateBodyForBackend(body: mono.Ast.Body,
                    everStolen: mono.Ast.EverStolenVariableNames,
                    routine: mono.Info);
            }
            catch (InvalidOperationException e)
            {
                // Name the instance: the lowering passes only see the body.
                throw new InvalidOperationException(message: $"{e.Message} (in {key})", innerException: e);
            }

            if (!mono.IsSynthesized)
            {
                reprPass.Run(statement: mono.Ast.Body);
            }

            foreach (SemanticError error in BackendEntryValidator.ValidateMonomorphizedBody(
                         body: mono))
            {
                AddError(error: error with { Message = $"[mono:{key}] {error.Message}" });
            }

            instancesDone++;
        }

        Mark(label:
            $"instance repr+validate ({instancesDone} done, {instancesSkipped} skipped / {_instantiatedGenericBodies.Count} total)");
    }

    /// <summary>
    /// Validates routine bodies in the standard library and returns the full error list.
    /// Used by the <c>validate-stdlib</c> CLI subcommand to surface stdlib errors that the
    /// normal build pipeline suppresses. The main build pipeline calls
    /// <see cref="AnalyzeStdlibBodies"/> (via M-0) but discards its errors so they don't
    /// block user builds.
    /// </summary>
    /// <returns>List of errors found in stdlib routine bodies.</returns>
    /// <summary>Runs the <see cref="Builder.Declaration.RuntimeContractCheck"/> against the loaded
    /// stdlib registry: asserts every name the builder hard-codes against the stdlib still resolves.
    /// Call AFTER <see cref="ValidateStdlibBodies"/> (which loads and analyzes the stdlib). Returns a
    /// description per broken contract; empty means all contracts hold.</summary>
    public List<string> CheckRuntimeContract()
    {
        return RuntimeContractCheck.Check(registry: _registry);
    }

    /// <summary>The syntax errors in the standard library's files. A file with one loads only what parsed, so a
    /// declaration could be missing without any other error saying so.</summary>
    public List<string> CheckStdlibParse()
    {
        return _registry.StdlibParseErrors().ToList();
    }

    /// <summary>Checks the standard library's <c>@rv("...")</c> declarations against the Revare ones they name,
    /// and returns one line per problem.</summary>
    public List<string> CheckRvBindings()
    {
        RvBindingCheck.LoadModules(registry: _registry);
        return RvBindingCheck.Check(registry: _registry);
    }

    /// <summary>True while <see cref="ValidateStdlibBodies"/> runs its reduced-phase stdlib check, so
    /// the structural operator-protocol gate (which needs full-pipeline derived operators) is suppressed.</summary>
    private bool _isReducedStdlibValidation;

    /// <summary>Runs a reduced-phase semantic check over stdlib routine bodies; returns the errors found.</summary>
    public List<SemanticError> ValidateStdlibBodies()
    {
        int errorsBefore = _errors.Count;

        // The operator-protocol conformance gate (AnalyzeBinaryExpression) relies on STRUCTURAL
        // conformance, whose derived operator memberRoutines (e.g. ByteSize's wrapping-multiply) are only
        // fully materialized by the FULL pipeline — this reduced validation phase runs a trimmed
        // GenerateDerivedOperators, so structural conformance under-reports and the gate false-fires
        // on stdlib operators that the full-pipeline StdlibHarness already validates. Suppress the gate
        // here; it stays active for user code, which is where an operator mis-bind actually matters.
        _isReducedStdlibValidation = true;

        // Run global phases that stdlib body analysis depends on
        // (StdlibLoader registered types and routines, but these phases were not run)
        _conformanceAnalyzer.ApplyImplicitMarkerConformance();
        AutoRegisterWiredRoutines();
        GenerateDerivedOperators();
        InferWiredMemberRoutines();
        AnalyzeSynthesizedBodies();

        // Index failable stdlib routines for on-demand variant synthesis (no eager GenerateVariants),
        // then install the by-RESOLVED-base synthesizer hook so a stdlib body's `try`/`check` (or
        // the variant-body rewriter) mints a base's variant during analysis. AST-level detection — no full
        // body analysis required.
        PreRegisterStdlibVariants();
        _registry.EnsureRecoveryVariants = EnsureRecoveryVariantsForBase;

        AnalyzeStdlibBodies();
        ValidateStdlibProtocolImplementations();

        // Collect stdlib-specific errors
        var stdlibErrors = new List<SemanticError>();
        for (int i = errorsBefore; i < _errors.Count; i++)
        {
            stdlibErrors.Add(item: _errors[index: i]);
        }

        return stdlibErrors;
    }

    /// <summary>
    /// Runs per-program body analysis on every stdlib program registered via StdlibLoader.
    /// Sets up the correct module/import context for each file, calls <see cref="AnalyzeBodies"/>
    /// (which type-annotates expressions and populates <c>_routineBodies</c>), then restores state.
    ///
    /// Assumes the caller has already run the Phase 4/6 prerequisites
    /// (<c>ApplyImplicitMarkerConformance</c>, <see cref="AutoRegisterWiredRoutines"/>,
    /// <see cref="GenerateDerivedOperators"/>). Errors are appended to <c>_errors</c> ->
    /// callers that need to partition stdlib errors must snapshot <c>_errors.Count</c> themselves.
    /// </summary>
    private void AnalyzeStdlibBodies()
    {
        // The eager sweep is in effect (whether or not there are fresh programs — a warm restore's stdlib
        // was analyzed at capture). Mark it so the Stage-2 demand hook stays a no-op until the Stage-5 flip.
        _eagerStdlibAnalyzed = true;
        // Analyze only FRESHLY-loaded stdlib programs: in a cold compile that is every stdlib program.
        // In a warm-restore compile the restored bodies were already analyzed at capture, so this is just
        // the modules imported on-demand (e.g. IO/Console) — which still need SA before lowering/codegen.
        List<(Program Program, string FilePath, string Module)> freshStdlibPrograms =
            _registry.FreshlyLoadedStdlibPrograms;
        if (freshStdlibPrograms.Count == 0)
        {
            return;
        }

        // Mark the registry so that any concrete generic instances created as side-effects
        // of stdlib body analysis are tagged IsStdlibLazy and excluded from GMP iteration.
        // Types the user program actually needs will be materialized when user SA references them.
        // The stdlib is always Revare source (MI ≡ RV grammar; MI's System IS RV's System). Analyze
        // its bodies in Revare mode so language-sensitive SA — unsuffixed-literal defaults, the
        // danger/extern gates, generic-call resolution — matches how the stdlib was authored. Under
        // Mielia mode the RV stdlib's generic calls fail to resolve and survive lowering (RV-S954).
        TypeRegistry.StdlibSourceScope stdlibSource = _registry.AnalyzingStdlibSource();
        _registry.BeginStdlibAnalysis();
        try
        {

            string previousFilePath = _currentFilePath;
            var previousImports = new HashSet<string>(collection: _importedModules,
                comparer: StringComparer.OrdinalIgnoreCase);
            var previousForeignAliases = new HashSet<string>(collection: _importedForeignAliases,
                comparer: StringComparer.Ordinal);
            string? previousModuleName = _currentModuleName;
            foreach ((Program program, string filePath, string module) in freshStdlibPrograms)
            {
                AnalyzeOneStdlibProgram(program: program, filePath: filePath, module: module);
            }

            _currentFilePath = previousFilePath;
            _currentModuleName = previousModuleName;
            _registry.ResolutionRealm = _registry.AmbientRealm;
            _importedModules.Clear();
            foreach (string ns in previousImports)
            {
                _importedModules.Add(item: ns);
            }

            _importedForeignAliases.Clear();
            foreach (string alias in previousForeignAliases)
            {
                _importedForeignAliases.Add(item: alias);
            }

        }
        finally
        {
            _registry.EndStdlibAnalysis();
            _registry.ResolutionRealm = _registry.AmbientRealm;
            stdlibSource.Dispose();
        }

        _eagerStdlibAnalyzed = true;
    }

    /// <summary>
    /// Sets up one stdlib file's resolution scope (realm + auto-System + own-module + its <c>import</c>s)
    /// and analyzes every body in it. Extracted from <see cref="AnalyzeStdlibBodies"/>'s per-program loop
    /// so the SAME setup can run ON DEMAND (Stage-2 pull/(B)) — <see cref="AnalyzeStdlibProgramOnDemand"/>
    /// calls it the first time the collector reaches a routine declared in this file, instead of the eager
    /// sweep analyzing every stdlib file up front.
    /// </summary>
    /// <param name="program">The parsed stdlib program (single file) to set up scope for and analyze.</param>
    /// <param name="filePath">Absolute path of the stdlib file backing <paramref name="program"/>.</param>
    /// <param name="module">The module name this file declares (its resolution/own-module scope).</param>
    /// <param name="repairOnly">Run only the per-file scope setup + cross-module signature repair
    /// (<see cref="StdlibLoader.ReResolveProgramForLazyImports"/>), skipping body analysis. Used at SNAPSHOT
    /// CAPTURE (<see cref="EagerlyRepairStdlibSignatures"/>) to fold every cross-module-lazy signature repair
    /// into the snapshot registry ONCE, so no warm build repeats it per-file and every file is cacheable.
    /// Safe on a RAW (un-analyzed) program — the repair only rewrites error-typed signatures; running it on an
    /// ALREADY-analyzed program is NOT (it strips internal/nounwind off leaf destroy routines), so this is
    /// capture-only, never the warm cache-hit path.</param>
    private void AnalyzeOneStdlibProgram(Program program, string filePath, string module,
        bool repairOnly = false)
    {
        _currentFilePath = filePath;
        _currentModuleName = module;
        // Prefer this file's own realm when resolving its bare type names: an MI-realm (`.mie`) stdlib
        // file's bare `List` resolves to the MI-realm `System.List` (bridged) it declares, while an RV file
        // keeps the ambient RV resolution. Zero effect on RV (resolution realm == ambient there).
        _registry.ResolutionRealm = Builder.Frontends.Languages.RealmOf(fileName: filePath);
        _importedModules.Clear();
        _importedSymbolNames.Clear();
        _importedForeignAliases.Clear();

        // System module types are auto-imported
        _importedModules.Add(item: "System");

        // Add the file's own module so sibling types resolve
        if (!string.IsNullOrEmpty(value: module))
        {
            _importedModules.Add(item: module);
        }

        // Process import declarations for this stdlib file
        foreach (ISyntaxTreeNode node in program.Declarations)
        {
            if (node is not ImportDeclaration import)
            {
                continue;
            }

            string importModule = import.ModulePath;
            int dotIdx = importModule.IndexOf(value: '.');
            if (dotIdx > 0)
            {
                _importedModules.Add(item: importModule[..dotIdx]);
            }

            _importedModules.Add(item: importModule);
        }

        // Kept so a body the builder later takes from this file (a derive in Derivation.rvr instantiated for
        // some other type) is analyzed with this file's imports.
        CaptureCurrentImportStateSnapshot(filePath: filePath);

        // Repair declarations that reference a LAZILY-loaded imported module's type. A `module System` file
        // (eagerly registered) whose signature/field names a type from an on-demand module — e.g.
        // FloatConvert's `round_and_pack(num_in: Int, …)` or a record field `mantissa: Int`, where
        // `Int` lives in the lazily-loaded `Numerics` module — had that param/field collapse to
        // `<error>`/get dropped at eager System registration (the removed cross-module short-name scan). Now
        // that this file is being analyzed on demand (its imported modules loaded), re-resolve its member
        // variables + routine signatures with the file's imports installed, so the bare cross-module names
        // bind and the corrected, re-keyed routine is what body analysis below resolves calls against.
        // Idempotent: member re-resolution only fills a type whose field count is short; signature
        // re-resolution only rewrites an entry still carrying an error param / missing return.
        IReadOnlyCollection<string>? savedImports = _registry.ActiveRegistrationImports;
        _registry.ActiveRegistrationImports = _importedModules.ToArray();
        try
        {
            StdlibLoader.ReResolveProgramForLazyImports(registry: _registry,
                program: program,
                moduleName: module);
        }
        finally
        {
            _registry.ActiveRegistrationImports = savedImports;
        }

        if (repairOnly)
        {
            return; // capture-time eager repair: signatures re-keyed; bodies are analyzed on-demand per build.
        }

        AnalyzeBodies(program: program);
    }

    /// <summary>
    /// SNAPSHOT-CAPTURE ONLY: fold every stdlib file's cross-module-lazy SIGNATURE REPAIR into the registry
    /// ONCE, so the captured snapshot carries repaired signatures (e.g. <c>pow10_int -&gt; Numerics.Int</c>,
    /// a record field <c>mantissa: Int</c>). Without this the repair runs per-file on-demand in EVERY warm
    /// build (<see cref="StdlibLoader.ReResolveProgramForLazyImports"/> re-keys a routine PER BUILD, a mutation
    /// not shared across builds), which forced the warm <see cref="CompiledStdlibState.AnalyzedFileCache"/> to
    /// EXCLUDE any file whose analysis repaired a signature (else a cache-reuse build resolves the stale
    /// error-keyed signature — dropped return type / missing sret). Running it here — where the capture has
    /// imported EVERY module, so every referenced type is registered — makes the repair a shared, one-time
    /// snapshot result, so no build repeats it and ALL files become cacheable. Bounded: one guarded pass over
    /// stdlib declarations, NO body analysis and NO instantiation (so no eager-monomorphization runaway).
    /// Mirrors <see cref="AnalyzeStdlibProgramOnDemand"/>'s scope management (stdlib-analysis mode, per-file
    /// realm/imports via <see cref="AnalyzeOneStdlibProgram"/>, discard stdlib-internal diagnostics).
    /// </summary>
    public void EagerlyRepairStdlibSignatures()
    {
        string previousFilePath = _currentFilePath;
        string? previousModuleName = _currentModuleName;
        var previousImports = new HashSet<string>(collection: _importedModules,
            comparer: StringComparer.OrdinalIgnoreCase);
        bool prevReduced = _isReducedStdlibValidation;
        int errorsBefore = _errors.Count;
        int warningsBefore = _warnings.Count;
        TypeRegistry.StdlibSourceScope stdlibSource = _registry.AnalyzingStdlibSource();
        _registry.BeginStdlibAnalysis();
        _isReducedStdlibValidation = true;
        try
        {
            foreach ((Program Program, string FilePath, string Module) entry in _registry
                        .StdlibPrograms.ToList())
            {
                AnalyzeOneStdlibProgram(program: entry.Program,
                    filePath: entry.FilePath,
                    module: entry.Module,
                    repairOnly: true);
            }
        }
        finally
        {
            if (_errors.Count > errorsBefore)
            {
                TraceDroppedErrors(from: errorsBefore);
                _errors.RemoveRange(index: errorsBefore, count: _errors.Count - errorsBefore);
            }

            if (_warnings.Count > warningsBefore)
            {
                _warnings.RemoveRange(index: warningsBefore, count: _warnings.Count - warningsBefore);
            }

            _registry.EndStdlibAnalysis();
            _registry.ResolutionRealm = _registry.AmbientRealm;
            stdlibSource.Dispose();
            _isReducedStdlibValidation = prevReduced;
            _currentFilePath = previousFilePath;
            _currentModuleName = previousModuleName;
            _importedModules.Clear();
            foreach (string ns in previousImports)
            {
                _importedModules.Add(item: ns);
            }
        }
    }

    /// <summary>
    /// Stage-2 (pull/(B)) DEMAND analysis: the map from a routine <c>RegistryKey</c> to the stdlib
    /// program (file) that declares it, plus the set of files already analyzed. Built lazily on first use.
    /// Program-granularity is the first cut — reaching any routine in a file analyzes the whole file (the
    /// proven per-file scope setup is what makes resolution correct); per-routine granularity is a later
    /// refinement. USER routines are excluded (they were analyzed eagerly in the driver's Phase 5).
    /// </summary>
    private Dictionary<string, (Program Program, string FilePath, string Module)>?
        _demandStdlibProgramForKey;

    private readonly HashSet<string> _demandAnalyzedFiles = new(comparer: StringComparer.Ordinal);

    /// <summary>Set once a cold build has run <see cref="EagerlyRepairStdlibSignatures"/> ahead of its first
    /// on-demand stdlib analysis.</summary>
    private bool _coldLazySignaturesRepaired;

    /// <summary>Stdlib files this build restored already analyzed from the warm cache
    /// (<see cref="CompiledStdlibState.AnalyzedFileCache"/>). Reaching one replays what its analysis would
    /// have left behind instead of analyzing it again (see <see cref="ReplayCachedFileAnalysis"/>).</summary>
    private readonly HashSet<string> _warmCachedFiles = new(comparer: StringComparer.Ordinal);

    /// <summary>This build's copies of the cached files' analyzed routine bodies, by registry key
    /// (<see cref="CachedFileAnalysis.AnalyzedBodies"/>). Empty outside a warm build.</summary>
    private readonly Dictionary<string, Statement> _warmCachedBodies = new(comparer: StringComparer.Ordinal);

    /// <summary>The demand collector's index entries of this warm build's stdlib programs, read before the build began
    /// (<see cref="PreparedRestore"/>). Null in a cold build.</summary>
    private readonly Builder.Instantiation.ProgramIndexCache<(string Key, RoutineDeclaration Decl)>? _preparedRoutineIndex;

    private readonly Builder.Instantiation.ProgramIndexCache<(string Key, Statement Body)>? _preparedBodyIndex;

    /// <summary>Set once the EAGER <see cref="AnalyzeStdlibBodies"/> sweep has run — while true, the
    /// demand hook is a no-op (the eager pass already analyzed every stdlib file). The Stage-5 flip stops
    /// calling the eager sweep, leaving this false, so <see cref="AnalyzeStdlibProgramOnDemand"/> becomes
    /// load-bearing (the collector drives per-file analysis on reach).</summary>
    private bool _eagerStdlibAnalyzed;


    /// <summary>
    /// SA-annotates a derive-template body the collector cloned for a concrete owner (T→owner already
    /// substituted): resolves types/calls in the owner's context via <see cref="AnalyzeCompilerGeneratedBody"/>
    /// so the fresh-body lowering sweep can fold its operators (<c>me.type_name() + "("</c>) and resolve its
    /// delegated calls (<c>me.compare(you)</c>). Annotates in place; returns the same body. Bound to
    /// <see cref="InstantiationContext.AnalyzeMaterializedDeriveBody"/>.
    /// </summary>
    private Statement AnalyzePerUseBodyOnDemand(RoutineInfo routine, Statement body)
    {
        int errorsBefore = _errors.Count;
        AnalyzeCompilerGeneratedBody(routineInfo: routine, body: body, writtenByProgram: true);

        // The same lines are checked once per set of types, so each error says which use it is about.
        string use = string.Join(separator: ", ",
            values: routine.Parameters.Where(predicate: p => p.Name != "me")
                           .Select(selector: p => $"{p.Name}: {p.Type.Name}"));
        for (int i = errorsBefore; i < _errors.Count; i++)
        {
            SemanticError error = _errors[index: i];
            _errors[index: i] = error with { Message = $"{error.Message} (in '{routine.Name}' used with {use})" };
        }

        return body;
    }

    private Statement AnalyzeMaterializedDeriveBodyOnDemand(RoutineInfo routine, Statement body)
    {
        // A derive a realm writes for its own types (Mielia's `all_cases` making Mielia's `List`) names that
        // realm's types, so its body resolves names there, not in the realm the build happens to be in.
        string? ownRealm = routine.OwnerType is { } owner &&
                           _registry.DeriveRealmOf(type: owner) is var realm &&
                           _registry.HasRealmDeriveTemplate(name: routine.Name, realm: realm)
            ? realm
            : null;
        string savedRealm = _registry.ResolutionRealm;
        if (ownRealm != null)
        {
            _registry.ResolutionRealm = ownRealm;
        }

        try
        {
            AnalyzeCompilerGeneratedBody(routineInfo: routine, body: body);
        }
        finally
        {
            _registry.ResolutionRealm = savedRealm;
        }

        return body;
    }

    /// <summary>
    /// Ensures the stdlib file declaring <paramref name="routineKey"/> has been body-analyzed, running the
    /// per-file setup + analysis exactly as the eager sweep would — but only when the collector actually
    /// reaches a routine in it. Wraps the same RV-language / stdlib-analysis-mode toggles as
    /// <see cref="AnalyzeStdlibBodies"/>. No-op if the file is already analyzed or the key is not a stdlib
    /// routine. This is the hook <see cref="InstantiationContext.AnalyzeRoutineOnDemand"/> is bound to.
    /// </summary>
    internal Program? AnalyzeStdlibProgramOnDemand(string routineKey)
    {
        // While the eager sweep is in effect, every stdlib file is already analyzed → no-op (avoids
        // double-analysis / duplicate registration). Becomes active after the Stage-5 flip.
        if (_eagerStdlibAnalyzed)
        {
            return null;
        }

        _demandStdlibProgramForKey ??= BuildDemandStdlibProgramForKey();

        // A cold build repairs every stdlib file's cross-module-lazy signatures once, before the first file
        // is body-analyzed (the warm snapshot already folded this in at capture). The per-file repair below
        // only fixes the file being analyzed, so a file analyzed first would bind its calls into a not-yet-
        // analyzed file (B128Text's `format_shortest(m: Int, ...)` from FloatConvert) against the
        // unrepaired, error-typed signature, which then reaches the LLVM emitter.
        if (_warmState == null && !_coldLazySignaturesRepaired)
        {
            _coldLazySignaturesRepaired = true;
            EagerlyRepairStdlibSignatures();
        }

        if (!_demandStdlibProgramForKey.TryGetValue(key: routineKey,
                value: out (Program Program, string FilePath, string Module) entry))
        {
            return null;
        }

        if (!_demandAnalyzedFiles.Add(item: entry.FilePath))
        {
            return null;
        }

        if (_warmCachedFiles.Contains(item: entry.FilePath))
        {
            return ReplayCachedFileAnalysis(program: entry.Program, filePath: entry.FilePath);
        }

        string previousFilePath = _currentFilePath;
        string? previousModuleName = _currentModuleName;
        var previousImports = new HashSet<string>(collection: _importedModules,
            comparer: StringComparer.OrdinalIgnoreCase);
        TypeRegistry.StdlibSourceScope stdlibSource = _registry.AnalyzingStdlibSource();
        _registry.BeginStdlibAnalysis();
        // Suppress the operator-protocol conformance gate for stdlib bodies: a demand-analyzed file's
        // cross-file operators (e.g. ByteSize's wrapping-multiply used in List.rvr) resolve against derived
        // operators only fully materialized by the whole pipeline — per-file demand SA under-reports
        // structural conformance and the gate false-fires (RV-S065). The gate stays active for USER code,
        // where an operator mis-bind actually matters. Mirrors ValidateStdlibBodies' rationale.
        bool prevReduced = _isReducedStdlibValidation;
        _isReducedStdlibValidation = true;
        // Stdlib-body diagnostics are SUPPRESSED from a user build (surfaced only via `validate-stdlib`) —
        // the eager path does this by RemoveRange-ing everything AnalyzeStdlibBodies() reports (Phase 5).
        // The demand path analyzes each reached stdlib file HERE instead, so it must discard its diagnostics
        // the same way; otherwise a stdlib-internal diagnostic that the eager sweep silently drops (a bare
        // foreign call RV-S460, a teardown-injected `destruct` RV-S609, an iterator-protocol RV-S205) leaks
        // into the user build and fails it — the demand-only regression across the stdlib fixtures.
        int errorsBeforeStdlib = _errors.Count;
        int warningsBeforeStdlib = _warnings.Count;
        // Warm AnalyzedFileCache (daemon-lifetime): a cached file was restored analyzed+lowered (with its
        // variant/synth bodies) in the warm ctor and took the replay branch above. This is a MISS: analyze
        // fully, then store the result for the next build. Snapshot the variant/synth keys before analysis so
        // the store captures exactly the bodies THIS file's analysis adds.
        bool cacheThisFile = _warmState != null &&
                             !_warmState.AnalyzedFileCache.ContainsKey(key: entry.FilePath);
        HashSet<string>? variantKeysBefore = cacheThisFile
            ? new HashSet<string>(collection: _variantBodies.Keys, comparer: StringComparer.Ordinal)
            : null;
        HashSet<string>? synthKeysBefore = cacheThisFile
            ? new HashSet<string>(collection: _synthesizedBodies.Keys,
                comparer: StringComparer.Ordinal)
            : null;
        HashSet<string>? routineBodyKeysBefore = cacheThisFile
            ? new HashSet<string>(collection: _routineBodies.Keys, comparer: StringComparer.Ordinal)
            : null;
        // The bodies analysis is about to annotate in place, before desugaring and lowering replace them in the
        // program: this build's templates are these objects, so the cache keeps them too.
        List<CachedRoutineBody>? analyzedBodies = cacheThisFile
            ? DeclaredRoutines(program: entry.Program)
             .Where(predicate: decl => decl.ResolvedInfo != null)
             .Select(selector: decl => new CachedRoutineBody(Key: decl.ResolvedInfo!.RegistryKey,
                  Owner: decl,
                  Body: decl.Body))
             .ToList()
            : null;
        // Reset the repair flag so we can tell if THIS file's analysis re-keyed a cross-module-lazy signature
        // (which makes the file uncacheable — the repair is per-build; see StdlibSignatureRepairOccurred).
        if (cacheThisFile)
        {
            _registry.StdlibSignatureRepairOccurred = false;
        }

        // The wrapper forwarders this file's analysis synthesizes (a `Viewing[List[Text]].getitem` reached only from
        // this file) join the variant bodies instantiation already holds, as BuildMergedVariantBodies adds the
        // ones synthesized before it ran. Without that, their concrete instances get an empty sentinel body.
        var synthesizedBefore = new HashSet<string>(collection: _synthesizedBodies.Keys, comparer: StringComparer.Ordinal);

        try
        {
            AnalyzeOneStdlibProgram(program: entry.Program,
                filePath: entry.FilePath,
                module: entry.Module);
            // FLIP: fully lower this reached file so codegen sees ready bodies — the same per-file passes the
            // eager sweep ran (DesugaringPipeline.Run = syntactic Phase-3; PostprocessingPipeline.Run =
            // type-aware Phase-8). Variant/wired bodies come via the on-demand variant synthesizer + the
            // collector's per-owner materialization, so only the per-file program passes run here.
            var dctx =
                new DesugaringContext(registry: _registry,
                    routineBodies: _routineBodies,
                    target: _target,
                    buildMode: _buildMode)
                {
                    VariantBodies = _variantBodies,
                    SynthesizeAllDerives = SeedAllStdlibRoutines,
                    RestoredVariantKeys = _memo.RestoredVariantKeys
                };
            new DesugaringPipeline(ctx: dctx).Run(program: entry.Program);
            var pctx = new PostprocessingContext(registry: _registry,
                variantBodies: _variantBodies,
                synthesizedBodies: _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
                    elementSelector: kvp => kvp.Value.Body),
                target: _target,
                buildMode: _buildMode,
                monomorphizedBodies: _instantiatedGenericBodies);
            // Teardown in the order a user program gets it: scope-exit destroys for owned bindings after
            // analysis and before the type-aware lowering (whose copy pass must see the statements as written,
            // so a returned field read still gets its holder), destroys for owned temporaries after it.
            if (_registry.EntitiesAreSharedIn(filePath: entry.FilePath))
            {
                _registry.CompilationRules.LowerEntities(program: entry.Program, registry: _registry);
            }

            new Lowering.Passes.AccessLoweringPass(registry: _registry).Run(program: entry.Program);
            new ScopeTeardownLoweringPass(ctx: pctx).Run(program: entry.Program);
            new PostprocessingPipeline(ctx: pctx).Run(program: entry.Program);
            new ScopeTeardownLoweringPass(ctx: pctx).RunLate(program: entry.Program);
            new TemporaryTeardownPass(ctx: pctx).Run(program: entry.Program);

            // A failable `try`/`check` variant synthesized DURING this file's on-demand
            // analysis (e.g. `proc_result_of` calls `try term_signal_value(...)`) enqueues its raw body onto
            // _variantBodyGenQueue but is NEVER finalized: the eager DrainVariantBodyGenQueue /
            // AnalyzeVariantBodies / RunGlobal variant-body sweep already ran (before demand collection),
            // and the per-file .Run(program) overloads above process only this program's own decls, not
            // _variantBodies. So the enqueued variant body would be orphaned (SA resolved the call → codegen
            // emits the call site, but no body → declare-not-define → link fail). Finalize any bodies THIS
            // file's analysis enqueued, mirroring the eager sequence but scoped to the newly-synthesized keys.
            if (_variantBodyGenQueue.Count > 0)
            {
                FinalizeEnqueuedVariantBodies();
            }

            MergeLateInstantiableBodies(synthesizedBefore: synthesizedBefore);
        }
        finally
        {
            // Discard stdlib-body diagnostics (see snapshot above): mirror the eager sweep's RemoveRange so a
            // user build never fails on a stdlib-internal diagnostic. Trim back to the pre-analysis counts.
            // An unknown identifier or a missing operator is the exception: neither is a user-code rule
            // false-firing on stdlib (the operator protocol gate, which does false-fire there, is off), each
            // leaves an error type in a body that is about to be emitted, and dropping it turned a plain
            // "unknown identifier" into an LLVM-emitter crash. Keep those. A secret type of another module is the
            // same case: the name stays unresolved, and the call built a memberwise creator with wrongly typed fields.
            if (_errors.Count > errorsBeforeStdlib)
            {
                List<SemanticError> unresolvedNames = _errors.Skip(count: errorsBeforeStdlib)
                                                             .Where(predicate: e =>
                                                                  e.Code is SemanticDiagnosticCode
                                                                         .UnknownIdentifier
                                                                      or SemanticDiagnosticCode
                                                                         .SecretTypeAccess
                                                                      or SemanticDiagnosticCode
                                                                         .BinaryOperatorNotFound)
                                                             .ToList();
                TraceDroppedErrors(from: errorsBeforeStdlib);
                _errors.RemoveRange(index: errorsBeforeStdlib,
                    count: _errors.Count - errorsBeforeStdlib);
                _errors.AddRange(collection: unresolvedNames);
            }

            if (_warnings.Count > warningsBeforeStdlib)
            {
                _warnings.RemoveRange(index: warningsBeforeStdlib,
                    count: _warnings.Count - warningsBeforeStdlib);
            }

            _registry.EndStdlibAnalysis();
            _registry.ResolutionRealm = _registry.AmbientRealm;
            stdlibSource.Dispose();
            _isReducedStdlibValidation = prevReduced;
            _currentFilePath = previousFilePath;
            _currentModuleName = previousModuleName;
            _importedModules.Clear();
            foreach (string ns in previousImports)
            {
                _importedModules.Add(item: ns);
            }
        }

        // Store this freshly-analyzed file into the daemon-lifetime cache so the NEXT build reaching it skips
        // the ~420 ms of SA+desugar+lower (see CompiledStdlibState.AnalyzedFileCache). Clone the program NOW —
        // entry.Program is fully analyzed+lowered at this point (the collector does not further mutate stdlib
        // template/non-generic program bodies; it materializes reached ones into InstantiatedGenericBodies) —
        // so the cached copy is a pristine snapshot. Capture only the variant/synth bodies THIS file's analysis
        // added (the delta since the pre-analysis snapshot); monomorphized INSTANCES are never cached (they
        // stay per-build demand → no define-set pollution, no eager runaway).
        if (cacheThisFile && variantKeysBefore != null && synthKeysBefore != null &&
            routineBodyKeysBefore != null && analyzedBodies != null &&
            !_registry.StdlibSignatureRepairOccurred)
        {
            StoreAnalyzedFileInWarmCache(filePath: entry.FilePath,
                program: entry.Program,
                variantKeysBefore: variantKeysBefore,
                synthKeysBefore: synthKeysBefore,
                routineBodyKeysBefore: routineBodyKeysBefore,
                analyzedBodies: analyzedBodies);
        }

        return entry.Program; // analyzed+desugared a NEW file → collector re-indexes THAT program's decls
    }

    /// <summary>
    /// Builds the RegistryKey → (Program, filePath, module) index over every stdlib program's routine
    /// declarations, so on-demand analysis can locate the file declaring a reached routine key.
    /// </summary>
    private Dictionary<string, (Program, string, string)> BuildDemandStdlibProgramForKey()
    {
        var map = new Dictionary<string, (Program, string, string)>(comparer: StringComparer.Ordinal);
        foreach ((Program p, string fp, string mod) in _registry.StdlibPrograms)
        foreach (ISyntaxTreeNode d in p.Declarations)
        {
            if (d is RoutineDeclaration { ResolvedInfo: { } ri })
            {
                map[key: ri.RegistryKey] = (p, fp, mod);
            }
        }

        return map;
    }

    /// <summary>
    /// Finalizes any failable-variant bodies enqueued during this file's on-demand analysis: drains the
    /// gen queue into <c>_variantBodies</c>, SA-annotates ONLY the newly-added keys (never re-analyzing
    /// prior/restored keys), desugars the whole variant-body dict (the recovery-variant pass reads it all) and
    /// lowers only the newly-added keys.
    /// Without this the enqueued variant body is orphaned — SA resolved the call and codegen emits the call
    /// site, but no body means declare-not-define and a link failure.
    /// </summary>
    private void FinalizeEnqueuedVariantBodies()
    {
        var priorVariantKeys = new HashSet<string>(collection: _variantBodies.Keys,
            comparer: StringComparer.Ordinal);
        // Generates raw bodies for the enqueued variants into _variantBodies (drains transitively).
        DrainVariantBodyGenQueue();
        // SA-annotate ONLY the newly-added keys (mirrors AnalyzeVariantBodies; do NOT re-analyze all).
        foreach (string key in _variantBodies.Keys.ToList())
        {
            if (priorVariantKeys.Contains(item: key) ||
                _memo.RestoredVariantKeys.Contains(item: key))
            {
                continue;
            }

            RoutineInfo? variantInfo = _registry.LookupRoutine(fullName: key) ?? _registry
               .GetAllRoutines()
               .FirstOrDefault(predicate: r => r.RegistryKey == key);
            if (variantInfo == null)
            {
                continue;
            }

            AnalyzeCompilerGeneratedBody(routineInfo: variantInfo,
                body: _variantBodies[key: key]);
        }

        LowerLanguageEntitiesInVariantBodies(bodies: _variantBodies);

        // Desugar the newly-added variant bodies. The desugaring passes are no-ops on the prior ones, and the
        // recovery-variant pass in it reads the whole dict to see which variants exist.
        var dctx2 = new DesugaringContext(registry: _registry,
            routineBodies: _routineBodies,
            target: _target,
            buildMode: _buildMode)
        {
            VariantBodies = _variantBodies,
            SynthesizeAllDerives = SeedAllStdlibRoutines,
            RestoredVariantKeys = _memo.RestoredVariantKeys
        };
        new DesugaringPipeline(ctx: dctx2).RunGlobal();
        _variantBodies = dctx2.VariantBodies;

        // The bodies this file added. The prior ones were lowered when they were added, and lowering one again
        // changes nothing, so the lowering passes walk only these: walking every body for every file the collector
        // reaches made the cost grow with the number of files times the number of bodies.
        Dictionary<string, Statement> fresh = _variantBodies
                                              .Where(predicate: kv => !priorVariantKeys.Contains(item: kv.Key) &&
                                                                      !_memo.RestoredVariantKeys.Contains(
                                                                          item: kv.Key))
                                              .ToDictionary(keySelector: kv => kv.Key,
                                                   elementSelector: kv => kv.Value,
                                                   comparer: StringComparer.Ordinal);
        var pctx2 = new PostprocessingContext(registry: _registry,
            variantBodies: fresh,
            synthesizedBodies: _synthesizedBodies.ToDictionary(
                keySelector: kvp => kvp.Key,
                elementSelector: kvp => kvp.Value.Body),
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies)
        {
            SynthesizeAllDerives = SeedAllStdlibRoutines
        };
        new PostprocessingPipeline(ctx: pctx2).RunGlobal();
        fresh = pctx2.VariantBodies;
        foreach ((string key, Statement body) in fresh)
        {
            _variantBodies[key: key] = body;
        }

        // The teardown the other variant bodies got before instantiation (RunPhase8Postprocessing), which ran
        // before this file was reached. Only the newly-added keys get it: teardown is not idempotent. Without it
        // the variant and every instance built from it destroy none of their locals, and the warm file cache
        // hands that body to the next build as an already-lowered one.
        if (fresh.Count == 0)
        {
            return;
        }

        var teardownCtx = new PostprocessingContext(registry: _registry,
            variantBodies: fresh,
            synthesizedBodies: new Dictionary<string, Statement>(),
            target: _target,
            buildMode: _buildMode,
            monomorphizedBodies: _instantiatedGenericBodies);
        new ScopeTeardownLoweringPass(ctx: teardownCtx).RunOnVariantBodies();
        new TemporaryTeardownPass(ctx: teardownCtx).RunOnBodies(bodies: teardownCtx.VariantBodies);
        foreach ((string key, Statement body) in teardownCtx.VariantBodies)
        {
            _variantBodies[key: key] = body;
        }
    }

    /// <summary>
    /// Stores a freshly analyzed+lowered stdlib file into the daemon-lifetime warm cache so the next build
    /// reaching it skips the ~420 ms of SA+desugar+lower. Clones the program (a pristine snapshot) and
    /// captures only the variant/synth bodies THIS file's analysis added (the delta since the pre-analysis
    /// snapshot); monomorphized INSTANCES are never cached (they stay per-build demand).
    /// </summary>
    private void StoreAnalyzedFileInWarmCache(string filePath, Program program,
        HashSet<string> variantKeysBefore, HashSet<string> synthKeysBefore,
        HashSet<string> routineBodyKeysBefore, List<CachedRoutineBody> analyzedBodies)
    {
        List<KeyValuePair<string, Statement>> variantDelta = _variantBodies
           .Where(predicate: kv => !variantKeysBefore.Contains(item: kv.Key))
           .ToList();
        List<KeyValuePair<string, (RoutineInfo Routine, Statement Body)>> synthDelta =
            _synthesizedBodies
               .Where(predicate: kv => !synthKeysBefore.Contains(item: kv.Key))
               .ToList();
        List<string> routineBodyKeys = _routineBodies.Keys
                                                     .Where(predicate: key =>
                                                          !routineBodyKeysBefore.Contains(item: key))
                                                     .ToList();
        var addedRoutineBodyKeys = new HashSet<string>(collection: routineBodyKeys, comparer: StringComparer.Ordinal);
        // Keep the bodies a later build hands out as templates (a key the snapshot carries a routine body for)
        // or puts in _routineBodies (a key this analysis added there), each as this build holds it now.
        var keptBodies = new List<CachedRoutineBody>();
        foreach (CachedRoutineBody body in analyzedBodies)
        {
            Statement current;
            if (addedRoutineBodyKeys.Contains(item: body.Key))
            {
                current = _routineBodies[key: body.Key];
            }
            else if (_warmState!.RoutineBodies.ContainsKey(key: body.Key))
            {
                current = body.Body;
            }
            else
            {
                continue;
            }

            keptBodies.Add(item: body with
            {
                Body = Builder.Instantiation.StdlibProgramBodyCloner.CloneRoutineBody(owner: body.Owner,
                    body: current)
            });
        }

        _warmState!.AnalyzedFileCache[key: filePath] = new CachedFileAnalysis(
            AnalyzedProgram: Builder.Instantiation.StdlibProgramBodyCloner.CloneBodies(
                program: program),
            VariantBodies: variantDelta,
            SynthBodies: synthDelta,
            RoutineBodyKeys: routineBodyKeys,
            AnalyzedBodies: keptBodies);
        _warmState.AnalyzedFileCacheVersion++;
    }

    /// <summary>
    /// The cache-hit counterpart of analyzing a reached stdlib file. Analysis leaves the file's failable
    /// routine bodies in <c>_routineBodies</c>, where protocol-extension lowering prefers them over the raw
    /// snapshot templates (<c>Iterable[T].min!</c> specialized for <c>List[S64]</c> must clone the ANALYZED body,
    /// whose <c>value &lt; result</c> is already a resolved <c>lt</c> call). A cache hit skipped that analysis, so
    /// the same keys are pointed at this build's copies of the bodies that analysis left behind (not the lowered
    /// program's, see <see cref="CachedFileAnalysis.AnalyzedBodies"/>), at the moment the file is first
    /// reached, just as a miss would add them. Returns the program so the collector indexes it like a
    /// freshly analyzed one.
    /// </summary>
    private Program ReplayCachedFileAnalysis(Program program, string filePath)
    {
        CachedFileAnalysis cached = _warmState!.AnalyzedFileCache[key: filePath];
        foreach (string key in cached.RoutineBodyKeys)
        {
            if (_warmCachedBodies.TryGetValue(key: key, value: out Statement? body))
            {
                _routineBodies[key: key] = body;
            }
        }

        return program;
    }

    /// <summary>Every routine declared in <paramref name="program"/>: top-level ones and the member routines
    /// written inside type declarations.</summary>
    private static IEnumerable<RoutineDeclaration> DeclaredRoutines(Program program)
    {
        foreach (ISyntaxTreeNode node in program.Declarations)
        {
            switch (node)
            {
                case RoutineDeclaration routine:
                    yield return routine;
                    break;
                case EntityDeclaration entity:
                    foreach (RoutineDeclaration member in entity.Members.OfType<RoutineDeclaration>())
                    {
                        yield return member;
                    }

                    break;
                case RecordDeclaration record:
                    foreach (RoutineDeclaration member in record.Members.OfType<RoutineDeclaration>())
                    {
                        yield return member;
                    }

                    break;
                case CrashableDeclaration crashable:
                    foreach (RoutineDeclaration member in crashable.Members.OfType<RoutineDeclaration>())
                    {
                        yield return member;
                    }

                    break;
                case ChoiceDeclaration choice:
                    foreach (RoutineDeclaration member in choice.MemberRoutines)
                    {
                        yield return member;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Analyzes multiple program ASTs from a multi-file build.
    /// Phases are split so per-file phases run with correct import scoping,
    /// while global phases run once across the combined registry.
    /// </summary>
    /// <param name="files">The programs and their file paths, in topological (dependency) order.</param>
    /// <returns>Analysis result containing errors, warnings, and the populated type registry.</returns>
    public AnalysisResult AnalyzeMultiple(List<(Program Program, string FilePath)> files)
    {
        // On-demand failable-variant synthesis (see Analyze): install the by-RESOLVED-base hook here too —
        // the multi-file / stdlib build path does not go through Analyze.
        _registry.EnsureRecoveryVariants = EnsureRecoveryVariantsForBase;
        _importSnapshots.Clear();
        _symbolNameSnapshots.Clear();
        _moduleNameSnapshots.Clear();
        _foreignAliasSnapshots.Clear();
        _registry.ImportScopes.Clear();
        bool saTiming = SaTiming;
        var swPhase = Stopwatch.StartNew();

        void Mark(string label)
        {
            if (!saTiming)
            {
                return;
            }

            swPhase.Stop();
            Console.Error.WriteLine(value: $"{label}: {swPhase.ElapsedMilliseconds} ms");
            swPhase.Restart();
        }

        // Snapshot storage: file path -> imported modules after Phase 1
        var importSnapshots =
            new Dictionary<string, HashSet<string>>(comparer: StringComparer.OrdinalIgnoreCase);
        var symbolNameSnapshots =
            new Dictionary<string, HashSet<string>>(comparer: StringComparer.OrdinalIgnoreCase);
        var moduleNameSnapshots =
            new Dictionary<string, string?>(comparer: StringComparer.OrdinalIgnoreCase);

        // Mielia `global`s move onto the shared __ModuleGlobals singleton before any declaration is
        // collected, so the synthesized entity and singleton register like user declarations.
        if (!_registry.Rules.SynthesizeBeforeAnalysis(files: files, report: ReportError))
        {
            return AbortedResult();
        }

        BlockingCallSynthesisPass.Run(files: files);
        PropertyReaderSynthesisPass.Run(files: files, registry: _registry);

        // Every file in the build graph contributes its declarations via Phase 1 below.
        // Pre-mark their declared modules as provided so `import` statements between them
        // record the module name instead of re-loading the file through StdlibLoader
        // (which would register every routine a second time -> duplicate-definition errors).
        foreach ((Program program, string filePath) in files)
        {
            foreach (ISyntaxTreeNode node in program.Declarations)
            {
                if (node is ModuleDeclaration moduleDecl)
                {
                    _registry.MarkModuleProvided(modulePath: moduleDecl.Path, filePath: filePath);
                    break;
                }
            }
        }

        _registry.SourceFile = string.Empty;

        // Phase 1: Collect declarations from ALL files (populates registry with all types/routines)
        foreach ((Program program, string filePath) in files)
        {
            _currentFilePath = filePath;
            _registry.SourceFile = filePath;
            _currentModuleName = null;
            _importedModules.Clear();
            _importedSymbolNames.Clear();

            RunPhase1Declarations(program: program);

            importSnapshots[key: filePath] = new HashSet<string>(collection: _importedModules,
                comparer: StringComparer.OrdinalIgnoreCase);
            symbolNameSnapshots[key: filePath] =
                new HashSet<string>(collection: _importedSymbolNames,
                    comparer: StringComparer.Ordinal);
            moduleNameSnapshots[key: filePath] = _currentModuleName;
            CaptureCurrentImportStateSnapshot(filePath: filePath);
        }

        _registry.SourceFile = string.Empty;

        Mark(label: "Phase 1 -> Declarations");

        // Record per-module import lists for BuilderQuery's T.dependencies(). importSnapshots is keyed
        // by file; a module may span files, so accumulate each file's imports under its declared module.
        foreach ((string filePath, HashSet<string> imports) in importSnapshots)
        {
            string? mod = moduleNameSnapshots.GetValueOrDefault(key: filePath);
            if (!string.IsNullOrEmpty(value: mod))
            {
                _registry.AddModuleDependencies(module: mod, imports: imports);
            }
        }

        // Phase 1b: Re-resolve record/entity `obeys` conformances now that ALL files' types AND
        // every referenced (lazily-loaded) protocol are registered. Initial per-file declaration
        // resolution can drop a protocol whose definition wasn't loaded yet — e.g. a user module
        // record obeying a System protocol (FloorDivisible) registered before that protocol's file
        // loaded — leaving ImplementedProtocols short. Re-resolving here (before signature
        // resolution runs the generic-constraint checks, RV-S150) fills them in.
        foreach ((Program program, string _) in files)
        {
            StdlibLoader.ResolveProgramProtocolConformances(registry: _registry, program: program);
        }

        Mark(label: "Phase 1b -> re-resolve conformances");


        // Phase 2: Resolve type bodies across ALL files (members can reference types from other files)
        _conformanceAnalyzer.ApplyKindMarkerConformanceEarly();
        foreach ((Program program, string filePath) in files)
        {
            RestoreImportState(filePath: filePath,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots);

            _typeBodyResolver.ResolveTypeBodies(program: program);
            _signatureResolver.ResolveAndRegisterPendingRoutines(filterFilePath: filePath);
            _signatureResolver.ResolveExternalSignatures(program: program);
        }

        _registry.SourceFile = string.Empty;

        Mark(label: "Phase 2 -> Type/signature resolution");

        // Divergent cross-file duplicate routines: same signature + different body in different
        // files -> last-wins registration silently shadows one (the B64(from:B128) recursion class).
        // Benign identical duplicates (equal BodyHash) were not recorded, so anything here is a real bug.
        foreach ((RoutineInfo first, RoutineInfo second) in _registry.DivergentDuplicateRoutines)
        {
            SourceLocation? loc = second.Location ?? first.Location;
            if (loc == null)
            {
                continue;
            }

            string parameterTypes =
                string.Join(separator: ", ", values: second.Parameters.Select(selector: p => p.Type.Name));
            string what = second.IsCreator
                ? $"Constructor '{second.OwnerType?.Name}({parameterTypes})'"
                : second.OwnerType != null
                    ? $"Member routine '{second.OwnerType.Name}.{second.Name}({parameterTypes})'"
                    : $"Routine '{second.Name}({parameterTypes})'";
            ReportError(code: SemanticDiagnosticCode.DuplicateRoutineDefinition,
                message:
                $"{what} " +
                $"is defined with DIFFERENT bodies in two files ('{first.Location?.FileName}' and " +
                $"'{second.Location?.FileName}'). Registration is last-wins, so one silently shadows the " +
                "other — remove the redundant definition (keep the real one; a same-signature forwarder " +
                "stub self-recurses). Identical duplicates are allowed.",
                location: loc);
        }

        // The same routine declared twice in one file: one declaration is kept silently, so the other body is
        // never called (two `T.lacks` in Derivation.rvr answered "not all" for "none").
        foreach ((RoutineInfo first, RoutineInfo second) in _registry.RepeatedRoutineDeclarations)
        {
            string parameterTypes =
                string.Join(separator: ", ", values: second.Parameters.Select(selector: p => p.Type.Name));
            string what = second.OwnerType != null
                ? $"'{second.OwnerType.Name}.{second.Name}({parameterTypes})'"
                : $"'{second.Name}({parameterTypes})'";
            ReportError(code: SemanticDiagnosticCode.DuplicateRoutineDefinition,
                message:
                $"You declare {what} twice in this file, here and at line {first.Location?.Line}, with the same " +
                "parameters and constraints. Only one of them is called. Keep the one you mean and remove the other.",
                location: second.Location!);
        }

        // Reject self-containing value records (incl. cross-file mutual recursion) BEFORE conformance
        // analysis, which computes LlvmType/SizeBytes and would otherwise stack-overflow on the cycle.
        // Bail out entirely on a cycle — every downstream phase computes layout and would crash.
        if (ValidateNoRecursiveValueRecords())
        {
            return new AnalysisResult(Registry: _registry,
                Errors: _errors.ToList(),
                Warnings: UserVisibleWarnings(),
                ParsedLiterals: _parsedLiterals,
                SynthesizedBodies: new Dictionary<string, Statement>(),
                InstantiatedGenericBodies: _instantiatedGenericBodies,
                LiveRoutineKeys: _liveRoutineKeys,
                LiveOwnerTypeNames: _liveOwnerTypeNames,
                MaySuspendRoutineKeys: _maySuspendRoutineKeys) { Notices = UserVisibleNotices() };
        }

        // Phase 2 global: once, registry-only -> no per-file import scoping needed
        _conformanceAnalyzer.ApplyImplicitMarkerConformance();
        Mark(label: "Phase 2 global -> implicit marker conformance");

        // Detect a NON-stdlib `import BuilderQuery` from the build graph directly: UserPrograms is
        // not populated until the Phase-5 sweep below, so the AutoRegisterWiredRoutines UserPrograms
        // scan would see an empty list here and never register the gated entity-list metadata
        // routines. The stdlib imports BuilderQuery everywhere, so only a file OUTSIDE StdlibPath
        // counts as a genuine user opt-in (this preserves the "skip the heavy List[FieldInfo] closure
        // unless the user actually asked for BuilderQuery" optimization).
        _builderQueryUserImportedOverride = DetectUserBuilderQueryImport(files: files);

        // Phase 3 (stub) global: synthesized routine stubs, derived operators, protocol validation.
        // (AutoRegisterWiredRoutines registers the derive templates itself before the everywhere-derive
        // sweep, so lt/le/gt/ge resolve here regardless of phase ordering.)
        AutoRegisterWiredRoutines();
        Mark(label: $"Phase 3 global -> {nameof(AutoRegisterWiredRoutines)}");
        GenerateDerivedOperators();
        Mark(label: $"Phase 3 global -> {nameof(GenerateDerivedOperators)}");
        InferWiredMemberRoutines();
        Mark(label: $"Phase 3 global -> {nameof(InferWiredMemberRoutines)}");
        ValidateProtocolImplementations();
        Mark(label: $"Phase 3 global -> {nameof(ValidateProtocolImplementations)}");

        // Phase 3 pre-file: pre-register error-handling variants before Phase 5 body analysis
        foreach ((Program program, string filePath) in files)
        {
            RestoreImportState(filePath: filePath,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots);

            ValidatePropertyNames(program: program);
            PreRegisterUserVariants(program: program);
        }

        _registry.SourceFile = string.Empty;

        Mark(label: $"Phase 3 pre-file -> {nameof(PreRegisterUserVariants)}");

        // Phase 3 global (pre-pass): pre-register stdlib failable memberRoutine variants (emit's and recover's try variants, etc.)
        // Must run before Phase 5 body analysis and before Phase 4 syntax prepass
        // (ControlFlowLoweringPass generates emit's try variant calls that Phase 5 must resolve).
        // Memo content: the memo's restored stdlib bodies imply the stdlib variants are already registered
        // in the restored registry (parity with the single-file Analyze gate) — re-registering them is pure
        // warm-compile overhead (~240 ms). A cold compile has no restored bodies ⇒ it does the work.
        if (_memo.WarmStdlibRoutineBodies == null)
        {
            PreRegisterStdlibVariants();
        }

        Mark(label: $"Phase 3 global -> {nameof(PreRegisterStdlibVariants)}");

        // Phase 4 per-file: syntax-only lowering (no type info needed; runs before Phase 5 annotates types)
        foreach ((Program program, string filePath) in files)
        {
            RestoreImportState(filePath: filePath,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots);

            RunPhase4SyntaxPrepass(program: program);
        }

        _registry.SourceFile = string.Empty;

        Mark(label: "Phase 4 per-file -> syntax-only desugaring");

        // Phase 5: Analyze bodies per file (expressions need correct import scoping)
        ReportMissingImportedMembers(files: files.Select(selector: f => f.FilePath).ToList());
        _registry.PrepareDispatchMembers();
        foreach ((Program program, string filePath) in files)
        {
            RestoreImportState(filePath: filePath,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots);

            AnalyzeBodies(program: program);
            CheckSharedDeclarationsAreBound(program: program);
        }

        _registry.SourceFile = string.Empty;

        ReportDocNotes(files: files, importSnapshots: importSnapshots, moduleNameSnapshots: moduleNameSnapshots);
        CheckShapeEffects(programs: files.Select(selector: f => f.Program));

        // Per-file resolution realm is a body-analysis convenience only; global passes (synthesis,
        // instantiation, GMP) re-resolve concrete instantiations and must run at the ambient realm so
        // an explicit `RV::` inside an MI-realm body (the wrapper's `inner: RV::System.List[T]()`) keeps
        // its RV binding instead of being re-resolved under a leaked MI resolution realm.
        _registry.ResolutionRealm = _registry.AmbientRealm;
        Mark(label: $"Phase 5 per-file -> {nameof(AnalyzeBodies)} (user)");

        // Phase 5 global: synthesized body analysis, modification inference
        AnalyzeSynthesizedBodies();
        Mark(label: $"Phase 5 global -> {nameof(AnalyzeSynthesizedBodies)}");
        if (_registry.Rules.ChecksOwnership)
        {
            new GlobalThreadChecker(report: ReportError).Check(programs: files.Select(selector: f => f.Program));
        }

        // M-0: Annotate stdlib expression types so desugaring passes can lower stdlib bodies
        // uniformly (OperatorLoweringPass, ExpressionLoweringPass, etc.).
        // Stdlib errors are suppressed from user-visible output -> use 'validate-stdlib' to surface them.
        // STAGE-5 FLIP (pull/(B)): mirror the single-program Analyze() gate (see RunPhase5SemanticAnalysis).
        // Under the demand flip, the collector drives per-file stdlib SA + LOWERING on reach
        // (AnalyzeStdlibProgramOnDemand). Running the eager stdlib SA here sets _eagerStdlibAnalyzed=true, which
        // turns the on-demand hook into a no-op — but the global desugar/postprocess sweep SKIPS stdlib under
        // the flip, so stdlib bodies would end up SA'd-but-NEVER-LOWERED (a raw `me == 0u64` in U64.represent
        // reaching codegen). Skip the eager sweep here for a normal build; the BASE build (SeedAllStdlibRoutines)
        // still needs it (it must DEFINE + lower the whole stdlib, not a demand slice).
        if (SeedAllStdlibRoutines)
        {
            int errorsBeforeStdlib = _errors.Count;
            AnalyzeStdlibBodies();
            Mark(label: $"Phase 5 global -> {nameof(AnalyzeStdlibBodies)}");
            if (_errors.Count > errorsBeforeStdlib)
            {
                TraceDroppedErrors(from: errorsBeforeStdlib);
                _errors.RemoveRange(index: errorsBeforeStdlib,
                    count: _errors.Count - errorsBeforeStdlib);
            }
        }

        EagerSynthesizeAllWrapperForwarders();
        Mark(label: $"Phase 5 global -> {nameof(EagerSynthesizeAllWrapperForwarders)}");

        // Failability inference: recompute RoutineInfo.IsFailable from throw + propagated
        // failable callees now that all bodies (user + stdlib + synthesized) are analyzed, BEFORE
        // variant generation and codegen key the failable-carrier ABI on it.
        InferFailableRoutines();
        Mark(label: $"Phase 5 global -> {nameof(InferFailableRoutines)}");

        // If SA produced errors in user code, skip desugaring. Lowering passes over a broken
        // AST produce garbage types and can drive GenericMonomorphizationPass's fixed-point loop
        // with <error>-typed instances. The CLI driver aborts on any errors.
        if (_errors.Count > 0)
        {
            return new AnalysisResult(Registry: _registry,
                Errors: _errors.ToList(),
                Warnings: UserVisibleWarnings(),
                ParsedLiterals: _parsedLiterals,
                SynthesizedBodies: new Dictionary<string, Statement>(),
                InstantiatedGenericBodies: _instantiatedGenericBodies,
                LiveRoutineKeys: _liveRoutineKeys,
                LiveOwnerTypeNames: _liveOwnerTypeNames,
                MaySuspendRoutineKeys: _maySuspendRoutineKeys) { Notices = UserVisibleNotices() };
        }

        foreach ((Program program, string filePath) in files)
        {
            string moduleName = moduleNameSnapshots.GetValueOrDefault(key: filePath) ?? "";
            _registry.RegisterUserProgram(program: program,
                filePath: filePath,
                module: moduleName);
        }

        _registry.SourceFile = string.Empty;

        // Phase 5 global: compute type liveness — mark which concrete generic instances are
        // actually reachable from routine signatures.  Must run before Phase 6 global desugaring so that
        // WiredRoutinePass and GMP only operate on live types, preventing phantom instantiations
        // (e.g. BTreeListNode[None]) from reaching codegen.
        new TypeLivenessPass(registry: _registry).Run();
        Mark(label: $"Phase 5 global -> {nameof(TypeLivenessPass)}");

        if (!SaOnly)
        {
            RunMultipleFullPipeline(files: files,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots,
                mark: Mark);
        }

        // Merge synthesized operator bodies and pre-transformed variant bodies
        var allSynthesized2 = _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
            elementSelector: kvp => kvp.Value.Body);
        foreach ((string key, Statement variantBody) in _variantBodies)
        {
            allSynthesized2[key: key] = variantBody;
        }

        return new AnalysisResult(Registry: _registry,
            Errors: _errors.ToList(),
            Warnings: UserVisibleWarnings(),
            ParsedLiterals: _parsedLiterals,
            SynthesizedBodies: allSynthesized2,
            InstantiatedGenericBodies: _instantiatedGenericBodies,
            LiveRoutineKeys: _liveRoutineKeys,
            LiveOwnerTypeNames: _liveOwnerTypeNames,
            MaySuspendRoutineKeys: _maySuspendRoutineKeys) { Notices = UserVisibleNotices() };
    }

    /// <summary>
    /// Runs phases 6–9 of the multi-file pipeline (global desugaring, instantiation, per-file
    /// postprocessing, shadow demand-collection, and post-desugar checks). Called from
    /// <see cref="AnalyzeMultiple"/> only when <see cref="SaOnly"/> is false.
    /// </summary>
    private void RunMultipleFullPipeline(List<(Program Program, string FilePath)> files,
        Dictionary<string, HashSet<string>> importSnapshots,
        Dictionary<string, HashSet<string>> symbolNameSnapshots,
        Dictionary<string, string?> moduleNameSnapshots, Action<string> mark)
    {
        // Phase 6 global: error handling variants + global desugaring (runs once)
        CollectStdlibBodiesForVariantGeneration();
        mark(obj: $"Phase 6 global -> {nameof(CollectStdlibBodiesForVariantGeneration)}");
        RunPhase6GlobalDesugaring();
        mark(obj: $"Phase 6 global -> {nameof(RunPhase6GlobalDesugaring)}");
        RunPhase7Instantiation();
        mark(obj: "Phase 7 -> Instantiation (monomorphization)");

        // Phase 8 per-file: type-aware lowering on verified, type-annotated AST
        foreach ((Program program, string filePath) in files)
        {
            RestoreImportState(filePath: filePath,
                importSnapshots: importSnapshots,
                symbolNameSnapshots: symbolNameSnapshots,
                moduleNameSnapshots: moduleNameSnapshots);

            RunPhase8Postprocessing(program: program);
        }

        _registry.SourceFile = string.Empty;

        mark(obj: "Phase 8 per-file -> type-aware postprocessing");
        SynthesizeDispatchBodies();

        // Stage ② of the pull architecture, in SHADOW: all programs are now fully lowered
        // (subscript/operator → real call expressions), so the demand collector can walk from
        // the entry points. Flag-gated — a no-op in normal builds; builds into an isolated copy.
        RunShadowCollectorIfNeeded();
        // The demand collector (RoutineCollectionPass) is the sole monomorphizer + liveness authority under
        // the pull flip; on a warm dev-loop compile it is the dominant SA cost, so time it on its own line
        // instead of folding it into PostDesugarChecks below (which is actually cheap).
        mark(obj: "Phase 8b -> demand collector (RoutineCollectionPass)");

        RunPhase9PostDesugarChecks();
        mark(obj: $"Phase 9 -> PostDesugarChecks");
        FinalizeReturnTypes();
        mark(obj: $"Phase 9 -> {nameof(FinalizeReturnTypes)}");
    }

    /// <summary>
    /// Runs the pull-architecture shadow demand-collector when the instantiation context
    /// (<see cref="_shadowCtx"/>) is available. Materializes per-owner synthesized bodies in
    /// <c>InstantiatedGenericBodies</c> from the full synthesized-body source set, then
    /// re-snapshots the live-routine keys so codegen's liveness gate admits the freshly-built bodies.
    /// No-op in normal builds.
    /// </summary>
    /// <summary>The builder-written bodies and the recovery variant bodies, by routine key.</summary>
    private Dictionary<string, Statement> SynthesizedBodySources()
    {
        var synthSources = _synthesizedBodies.ToDictionary(keySelector: kvp => kvp.Key,
            elementSelector: kvp => kvp.Value.Body,
            comparer: StringComparer.Ordinal);
        foreach ((string key, Statement variantBody) in _variantBodies)
        {
            synthSources[key: key] = variantBody;
        }

        return synthSources;
    }

    private void RunShadowCollectorIfNeeded()
    {
        if (_shadowCtx == null)
        {
            return;
        }

        // The bodies as they stand now, plus each wrapper forwarder written later while the walk analyzes a
        // library file it reaches (an element token's call on a member of the value). Other bodies written then
        // are finished by the analysis that wrote them and reach the walk on their own.
        Dictionary<string, Statement> sources = SynthesizedBodySources();
        IReadOnlyDictionary<string, Statement> Current()
        {
            // A recovery variant the walk reached for a routine whose file is analyzed already (`Text.hash`'s
            // `try` variant, asked for by a monomorphized `Dict` body) is queued with no file analysis to finish
            // it: its body is built here, between rounds, as an on-demand file's are.
            if (_variantBodyGenQueue.Count > 0)
            {
                FinalizeLateVariantBodies();
                foreach ((string key, Statement variantBody) in _variantBodies)
                {
                    sources.TryAdd(key: key, value: variantBody);
                }
            }

            foreach ((string key, (RoutineInfo routine, Statement body)) in _synthesizedBodies)
            {
                if (routine.WrapperForwarderInnerMemberRoutine != null)
                {
                    sources.TryAdd(key: key, value: body);
                }
            }

            return sources;
        }

        // A value put into a stored protocol place in a body the walk builds gives that place a stored type only then:
        // its routines are written again, and the walk goes on through them.
        _shadowCtx.RewriteDispatchBodies = () =>
        {
            var rewritten = new Dictionary<string, Statement>(comparer: StringComparer.Ordinal);
            foreach ((string key, (RoutineInfo routine, Statement body)) in WriteDispatchBodies(onlyGrown: true))
            {
                _synthesizedBodies[key: key] = (routine, body);
                sources[key: key] = body;
                rewritten[key: key] = body;
            }

            return rewritten;
        };
        new RoutineCollectionPass(ctx: _shadowCtx).RunCollect(synthesizedBodies: Current);
        _liveRoutineKeys = _shadowCtx.LiveRoutineKeys.ToArray();
        _liveOwnerTypeNames = _shadowCtx.LiveOwnerTypeNames.ToArray();
    }

    /// <summary>
    /// Analyzes all synthesized AST bodies (derived operators registered in _synthesizedBodies).
    /// Provides semantic validation for bodies produced by GenerateDerivedOperators.
    /// </summary>
    private void AnalyzeSynthesizedBodies()
    {
        foreach ((string _, (RoutineInfo Routine, Statement Body) pair) in _synthesizedBodies)
        {
            // A wrapper forwarder on a generic definition (`Viewing[T].getitem`) is a template: it calls `T`'s
            // member, which `T` alone does not have. Only its instantiations mean anything, and monomorphization
            // builds and resolves those against the concrete inner type.
            if (pair.Routine is { WrapperForwarderInnerMemberRoutine: not null, OwnerType.IsGenericDefinition: true })
            {
                continue;
            }

            AnalyzeCompilerGeneratedBody(routineInfo: pair.Routine,
                body: pair.Body,
                preservePresetTypes: true);
        }
    }

    /// <summary>
    /// Analyzes all error-handling variant bodies in the context of their registered RoutineInfo.
    /// These bodies are builder-generated, but they still need full semantic annotation before
    /// the type-aware postprocessing pipeline rewrites operators and expressions.
    /// </summary>
    private void AnalyzeVariantBodies()
    {
        // Build the bodies of every on-demand-synthesized variant reached so far (+ transitive) before
        // analyzing them. Snapshot the keys: analysis of a variant body can resolve an inner variant call
        // that synthesizes+enqueues yet another base, so drain again afterwards until fixed.
        DrainVariantBodyGenQueue();
        foreach (string key in _variantBodies.Keys.ToList())
        {
            Statement body = _variantBodies[key: key];
            // Warm-restore: variants captured from the snapshot were already analyzed at capture time.
            if (_memo.RestoredVariantKeys.Contains(item: key))
            {
                continue;
            }

            RoutineInfo? routineInfo = _registry.LookupRoutine(fullName: key) ?? _registry
               .GetAllRoutines()
               .FirstOrDefault(predicate: r => r.RegistryKey == key);
            if (routineInfo == null)
            {
                continue;
            }

            AnalyzeCompilerGeneratedBody(routineInfo: routineInfo, body: body);
        }
    }

    /// <summary>
    /// Analyzes a single builder-generated AST body in the context of its RoutineInfo.
    /// Sets up scope and parameters identically to AnalyzeFunctionBody, but skips
    /// validation that doesn't apply to builder-generated code.
    /// </summary>
    private void AnalyzeCompilerGeneratedBody(RoutineInfo routineInfo, Statement body,
        bool preservePresetTypes = false, bool writtenByProgram = false)
    {
        string previousFilePath = _currentFilePath;
        var previousImports = new HashSet<string>(collection: _importedModules,
            comparer: StringComparer.OrdinalIgnoreCase);
        var previousSymbols = new HashSet<string>(collection: _importedSymbolNames,
            comparer: StringComparer.Ordinal);
        string? previousModuleName = _currentModuleName;
        string previousSourceFile = _registry.SourceFile;

        RestoreImportScopeForCompilerGeneratedBody(routineInfo: routineInfo, body: body);
        // The body is analyzed as the language of the file its routine is declared in.
        _registry.SourceFile = routineInfo.Location?.FileName ?? body.Location.FileName ?? string.Empty;

        // The body is analyzed in the language it is written in: a stdlib routine is Revare even in a Mielia
        // build, so its builder-written variants keep their `danger` blocks and dangerous calls. So is a body
        // the builder took from a stdlib template for a user type (a derive such as `serialize` on a Mielia
        // record): the routine sits at the user type, but its body is Revare source, whose entity types are
        // bare, not Mielia's Roamed handles.
        bool stdlibRoutine = routineInfo.Location?.FileName is { } routineFile && IsStdlibFile(filePath: routineFile);
        bool stdlibBody = body.Location.FileName is { } bodyFile && IsStdlibFile(filePath: bodyFile);
        TypeRegistry.StdlibSourceScope? stdlibSource = stdlibRoutine || stdlibBody
            ? _registry.AnalyzingStdlibSource()
            : null;

        // BuilderQuery per-type entity-list routines (member_variable_info / protocol_info / routine_info)
        // synthesize bodies that construct FieldInfo/ProtocolInfo/RoutineInfo/Visibility values — all in
        // the BuilderQuery module. Their owner is a user/stdlib type, so the import scope restored above
        // does NOT include BuilderQuery; without this those constructors resolve to ErrorType (silently,
        // since synthesized-body errors are suppressed below) and the body is dropped, surfacing as an
        // over-prune "declared and called but never defined" at codegen. Make BuilderQuery visible.
        if (BuilderInfoProvider.IsBuilderQueryRoutine(name: routineInfo.Name))
        {
            _importedModules.Add(item: "BuilderQuery");
        }

        // Analyze the builder-generated body in its OWNER's module, not whatever module happens to be
        // current when the body is first made live. A synthesized failable variant of a System routine
        // (e.g. the try variant of `Decimal.logb`) references System module-private `secret` types; resolved
        // under a user module those fail the secret-visibility check and silently become ErrorType,
        // which surfaces later as codegen "Error type found in codegen" for the variant — an
        // order/liveness-dependent (CI-flaky) failure. Pin the module to the routine's owner so
        // same-module secret types resolve.
        string? ownerModule = routineInfo.OwnerType?.Module ?? routineInfo.Module;
        if (!string.IsNullOrEmpty(value: ownerModule))
        {
            _currentModuleName = ownerModule;
        }

        RoutineInfo? prevRoutine = _currentRoutine;
        TypeSymbol? prevType = _currentType;
        _currentRoutine = routineInfo;
        _currentType = routineInfo.OwnerType;

        // Names in the body prefer the realm the body was written in, whichever file asked for it: a
        // Revare body reached through Mielia's own list still means Revare's types.
        string prevResolutionRealm = _registry.ResolutionRealm;
        if (body.Location.FileName is { } writtenIn &&
            Builder.Frontends.Languages.HasSourceExtension(fileName: writtenIn))
        {
            _registry.ResolutionRealm = Builder.Frontends.Languages.RealmOf(fileName: writtenIn);
        }

        _registry.EnterScope(kind: ScopeKind.Function, name: routineInfo.Name);

        foreach (ParamInfo param in routineInfo.Parameters)
        {
            _registry.DeclareVariable(name: param.Name, type: param.Type, isParameter: true);
        }

        // The body starts with every name alive, as a routine's own analysis does: the body may be analyzed while
        // another routine is (a recovery variant made on demand), and what that routine stole is its own.
        MoveState outerMoves = SaveAndClearMoveState();

        // Bind the owner type's generic parameters for this re-analysis. When re-analyzing a member body of a
        // concrete generic instance (e.g. `SplitList[Particle].getitem`, `SplitArray[Point, 4].count`), bare
        // parameter references must resolve to the concrete arguments, not be re-resolved from scratch.
        //  - a TYPE param in type/callee position (`var result = T.blank()`) would otherwise resolve to a
        //    same-named global user type (`record T`, the generic-param-name-collision) giving a wrong
        //    `result` type
        //  - a CONST param in value position (`return N`) would otherwise be "Unknown identifier N"
        // Zip the generic DEFINITION's parameter names against the concrete owner's type args: const args go in
        // the value scope (`DeclareVariable`), and ALL params go in `_compilerGeneratedTypeParamBindings` so the
        // type resolver maps a bare `T`/`N` to its concrete argument before any global lookup.
        Dictionary<string, TypeSymbol>? prevTypeParamBindings = _compilerGeneratedTypeParamBindings;
        _compilerGeneratedTypeParamBindings =
            BindOwnerGenericParamsForReanalysis(routineInfo: routineInfo);

        // Suppress errors for synthesized bodies -> they are builder-generated and correct by construction.
        // Any error indicates a builder bug, not user code error, so we don't surface them.
        // _isInCompilerGeneratedBody bypasses the wired-routine direct-call guard so SA can fully
        // annotate ResolvedType on all nodes (needed by CallOverloadResolutionPass later).
        bool prevIsInCompilerGeneratedBody = _isInCompilerGeneratedBody;
        bool prevPreservePresetTypes = _preservePresetTypes;
        // A body the program wrote (a routine checked per use) is the program's code: its errors are reported.
        _isInCompilerGeneratedBody = !writtenByProgram;
        _preservePresetTypes = preservePresetTypes;
        int errorsBefore = _errors.Count;
        // A `dangerous` routine's body is a danger context, as it is when the routine is written by hand.
        int prevDangerDepth = _dangerBlockDepth;
        if (routineInfo.IsDangerous)
        {
            _dangerBlockDepth = 1;
        }

        AnalyzeStatement(statement: body);
        _dangerBlockDepth = prevDangerDepth;
        if (_errors.Count > errorsBefore && !writtenByProgram)
        {
            TraceDroppedErrors(from: errorsBefore);
            _errors.RemoveRange(index: errorsBefore, count: _errors.Count - errorsBefore);
        }

        _isInCompilerGeneratedBody = prevIsInCompilerGeneratedBody;
        _preservePresetTypes = prevPreservePresetTypes;
        _compilerGeneratedTypeParamBindings = prevTypeParamBindings;
        RestoreMoveState(saved: outerMoves);

        _registry.ExitScope();
        _registry.ResolutionRealm = prevResolutionRealm;
        stdlibSource?.Dispose();
        _currentRoutine = prevRoutine;
        _currentType = prevType;
        _currentFilePath = previousFilePath;
        _registry.SourceFile = previousSourceFile;
        _currentModuleName = previousModuleName;
        _importedModules.Clear();
        foreach (string ns in previousImports)
        {
            _importedModules.Add(item: ns);
        }

        _importedSymbolNames.Clear();
        foreach (string symbol in previousSymbols)
        {
            _importedSymbolNames.Add(item: symbol);
        }
    }

    /// <summary>What a routine's analysis knows of the names it stole, dropped or moved (see
    /// <see cref="SaveAndClearMoveState"/>).</summary>
    private sealed record MoveState(HashSet<string> Dead, HashSet<string> EverStolen, HashSet<string> Dropped,
        Dictionary<string, StealExpression> StealSites, Dictionary<StealExpression, string> StealDestinations);

    /// <summary>Takes the move state of the routine being analyzed and leaves it empty for another body.</summary>
    private MoveState SaveAndClearMoveState()
    {
        var saved = new MoveState(Dead: [.. _deadrefVariables], EverStolen: [.. _everStolenVariables],
            Dropped: new HashSet<string>(collection: _droppedVariables, comparer: StringComparer.Ordinal),
            StealSites: new Dictionary<string, StealExpression>(dictionary: _stealSites, comparer: StringComparer.Ordinal),
            StealDestinations: new Dictionary<StealExpression, string>(dictionary: _stealDestinations,
                comparer: ReferenceEqualityComparer.Instance));
        _deadrefVariables.Clear();
        _everStolenVariables.Clear();
        _droppedVariables.Clear();
        _stealSites.Clear();
        _stealDestinations.Clear();
        return saved;
    }

    /// <summary>Puts back the move state <see cref="SaveAndClearMoveState"/> took.</summary>
    private void RestoreMoveState(MoveState saved)
    {
        _deadrefVariables.Clear();
        _deadrefVariables.UnionWith(other: saved.Dead);
        _everStolenVariables.Clear();
        _everStolenVariables.UnionWith(other: saved.EverStolen);
        _droppedVariables.Clear();
        _droppedVariables.UnionWith(other: saved.Dropped);
        _stealSites.Clear();
        foreach ((string name, StealExpression site) in saved.StealSites)
        {
            _stealSites[key: name] = site;
        }

        _stealDestinations.Clear();
        foreach ((StealExpression site, string destination) in saved.StealDestinations)
        {
            _stealDestinations[key: site] = destination;
        }
    }

    /// <summary>
    /// The modules a file imports: its snapshot when it has been analyzed, otherwise read from its stdlib
    /// declarations (a stdlib file a builder body is taken from before the file itself is analyzed).
    /// </summary>
    private IEnumerable<string> ImportsOfFile(string filePath)
    {
        if (_importSnapshots.TryGetValue(key: filePath, value: out HashSet<string>? snapshot))
        {
            return snapshot;
        }

        Program? program = _registry.StdlibPrograms
                                    .FirstOrDefault(predicate: s => s.FilePath == filePath)
                                    .Program;
        if (program == null)
        {
            return [];
        }

        var imports = new List<string>();
        foreach (ImportDeclaration import in program.Declarations.OfType<ImportDeclaration>())
        {
            imports.Add(item: import.ModulePath);
            int dotIdx = import.ModulePath.IndexOf(value: '.');
            if (dotIdx > 0)
            {
                imports.Add(item: import.ModulePath[..dotIdx]);
            }
        }

        return imports;
    }

    /// <summary>
    /// Restores the import scope for a builder-generated body: from the routine's snapshot when one
    /// exists, otherwise (single-file path, no stdlib snapshot) a minimal System + own-module scope so SA
    /// can resolve System type annotations (S128, U32, …) referenced in the body.
    /// </summary>
    private void RestoreImportScopeForCompilerGeneratedBody(RoutineInfo routineInfo, Statement? body = null)
    {
        bool restored = TryRestoreImportStateForRoutine(routineInfo: routineInfo);

        // The body also sees what the file it was written in imports: a derive template from Derivation.rvr
        // instantiated for a type declared elsewhere, or a body whose routine's own file left no snapshot.
        if (body?.Location.FileName is { Length: > 0 } bodyFile)
        {
            _importedModules.UnionWith(other: ImportsOfFile(filePath: bodyFile));
            // and the names of its own module: a template in ObjectHacker calls ObjectHacker's routines.
            if (_registry.StdlibPrograms.FirstOrDefault(predicate: s => s.FilePath == bodyFile).Module is
                { Length: > 0 } bodyModule)
            {
                _importedModules.Add(item: bodyModule);
            }
        }

        if (restored)
        {
            return;
        }

        _importedModules.Add(item: "System");
        if (!string.IsNullOrEmpty(value: routineInfo.Module))
        {
            _importedModules.Add(item: routineInfo.Module);
            int dotIdx = routineInfo.Module.IndexOf(value: '.');
            if (dotIdx > 0)
            {
                _importedModules.Add(item: routineInfo.Module[..dotIdx]);
            }
        }
    }

    /// <summary>
    /// Binds the owner type's generic parameters for re-analysis of a concrete generic instance's member
    /// body (e.g. <c>SplitList[Particle].getitem</c>). Zips the generic DEFINITION's parameter names against
    /// the concrete owner's type args: const args also go into the value scope (<c>DeclareVariable</c>), and
    /// ALL params go into the returned bindings so the type resolver maps a bare <c>T</c>/<c>N</c> to its
    /// concrete argument before any global lookup. Returns null when there are no bindings.
    /// </summary>
    private Dictionary<string, TypeSymbol>? BindOwnerGenericParamsForReanalysis(RoutineInfo routineInfo)
    {
        if (routineInfo.GenericDefinition?.OwnerType?.GenericParameters is not { } defParams ||
            routineInfo.OwnerType?.TypeArguments is not { } ownerArgs)
        {
            return null;
        }

        var bindings = new Dictionary<string, TypeSymbol>(comparer: StringComparer.Ordinal);
        for (int i = 0; i < defParams.Count && i < ownerArgs.Count; i++)
        {
            bindings[key: defParams[index: i]] = ownerArgs[index: i];
            if (ownerArgs[index: i] is ConstGenericValueTypeSymbol)
            {
                _registry.DeclareVariable(name: defParams[index: i], type: ownerArgs[index: i]);
            }
        }

        return bindings.Count > 0
            ? bindings
            : null;
    }
    /// <summary>
    /// Phase 7: Sets ReturnType = None for every routine still carrying null after all analysis.
    /// Null is a transient "not yet inferred" state. Stdlib routines without a return type
    /// annotation never go through AnalyzeFunctionBody, so they keep null permanently unless
    /// this pass runs.
    /// </summary>
    private void FinalizeReturnTypes()
    {
        TypeSymbol? blank = _registry.LookupType(name: "None");
        if (blank == null)
        {
            return;
        }

        foreach (RoutineInfo routine in _registry.GetAllRoutines())
        {
            routine.ReturnType ??= blank;
        }
    }

    /// <summary>
    /// Restores per-file import state (_currentFilePath, _importedModules, _importedSymbolNames, _currentModuleName)
    /// from previously captured snapshots.
    /// </summary>
    private void RestoreImportState(string filePath,
        Dictionary<string, HashSet<string>> importSnapshots,
        Dictionary<string, HashSet<string>> symbolNameSnapshots,
        Dictionary<string, string?>? moduleNameSnapshots = null)
    {
        _currentFilePath = filePath;
        _registry.SourceFile = filePath;
        _importedModules.Clear();
        _importedSymbolNames.Clear();
        _importedForeignAliases.Clear();
        _currentModuleName = null;

        // Prefer this file's own realm when resolving its bare type names. A user `.mie` file's bare
        // `List` resolves to the MI-realm (bridged) `System.List` — the approachable MI wrapper — while an
        // `.rvr` file keeps ambient RV resolution. Mirrors the stdlib-body loop; zero effect on RV
        // (resolution realm == ambient there). Restored to AmbientRealm by the caller after the phase.
        _registry.ResolutionRealm = Builder.Frontends.Languages.OfFile(fileName: filePath) != Language.Revare
            ? Builder.Frontends.Languages.RealmOf(fileName: filePath)
            : _registry.AmbientRealm;

        if (importSnapshots.TryGetValue(key: filePath, value: out HashSet<string>? imports))
        {
            foreach (string module in imports)
            {
                _importedModules.Add(item: module);
            }
        }

        if (symbolNameSnapshots.TryGetValue(key: filePath, value: out HashSet<string>? symbols))
        {
            foreach (string symbol in symbols)
            {
                _importedSymbolNames.Add(item: symbol);
            }
        }

        if (moduleNameSnapshots != null &&
            moduleNameSnapshots.TryGetValue(key: filePath, value: out string? moduleName))
        {
            _currentModuleName = moduleName;
        }

        if (_foreignAliasSnapshots.TryGetValue(key: filePath, value: out HashSet<string>? aliases))
        {
            foreach (string alias in aliases)
            {
                _importedForeignAliases.Add(item: alias);
            }
        }
    }

    /// <summary>
    /// Performs the capture current import state snapshot step for this builder phase.
    /// </summary>
    private void CaptureCurrentImportStateSnapshot(string filePath)
    {
        _importSnapshots[key: filePath] = new HashSet<string>(collection: _importedModules,
            comparer: StringComparer.OrdinalIgnoreCase);
        _symbolNameSnapshots[key: filePath] = new HashSet<string>(collection: _importedSymbolNames,
            comparer: StringComparer.Ordinal);
        _moduleNameSnapshots[key: filePath] = _currentModuleName;
        _foreignAliasSnapshots[key: filePath] =
            new HashSet<string>(collection: _importedForeignAliases,
                comparer: StringComparer.Ordinal);
    }

    /// <summary>
    /// Attempts to restore import state for routine and reports whether it succeeded.
    /// </summary>
    /// <summary>
    /// Runs <paramref name="analyze"/> with the import state (imports, module, realm) of <paramref name="file"/>, then
    /// puts the current state back. Runs it as it is when the file left no snapshot.
    /// </summary>
    private T InImportStateOf<T>(string file, Func<T> analyze)
    {
        if (string.IsNullOrEmpty(value: file) || ResolveSnapshotFilePath(locationFile: file) is not { } snapshotFile)
        {
            return analyze();
        }

        string savedFile = _currentFilePath;
        string savedSource = _registry.SourceFile;
        var savedImports = new HashSet<string>(collection: _importedModules, comparer: StringComparer.OrdinalIgnoreCase);
        var savedSymbols = new HashSet<string>(collection: _importedSymbolNames, comparer: StringComparer.Ordinal);
        var savedAliases = new HashSet<string>(collection: _importedForeignAliases, comparer: StringComparer.Ordinal);
        string? savedModule = _currentModuleName;
        var savedRealm = _registry.ResolutionRealm;
        RestoreImportState(filePath: snapshotFile,
            importSnapshots: _importSnapshots,
            symbolNameSnapshots: _symbolNameSnapshots,
            moduleNameSnapshots: _moduleNameSnapshots);
        try
        {
            return analyze();
        }
        finally
        {
            _currentFilePath = savedFile;
            _registry.SourceFile = savedSource;
            _importedModules.Clear();
            _importedModules.UnionWith(other: savedImports);
            _importedSymbolNames.Clear();
            _importedSymbolNames.UnionWith(other: savedSymbols);
            _importedForeignAliases.Clear();
            _importedForeignAliases.UnionWith(other: savedAliases);
            _currentModuleName = savedModule;
            _registry.ResolutionRealm = savedRealm;
        }
    }

    private bool TryRestoreImportStateForRoutine(RoutineInfo routineInfo)
    {
        string? locationFile = routineInfo.Location?.FileName;
        if (string.IsNullOrWhiteSpace(value: locationFile))
        {
            return false;
        }

        string? matchedFilePath = ResolveSnapshotFilePath(locationFile: locationFile);
        if (matchedFilePath == null)
        {
            return false;
        }

        RestoreImportState(filePath: matchedFilePath,
            importSnapshots: _importSnapshots,
            symbolNameSnapshots: _symbolNameSnapshots,
            moduleNameSnapshots: _moduleNameSnapshots);
        return true;
    }

    /// <summary>
    /// Resolves the snapshot file path from semantic builder state.
    /// </summary>
    private string? ResolveSnapshotFilePath(string locationFile)
    {
        if (_importSnapshots.ContainsKey(key: locationFile))
        {
            return locationFile;
        }

        string locationFileName = Path.GetFileName(path: locationFile);
        return _importSnapshots.Keys.FirstOrDefault(predicate: candidate =>
            string.Equals(a: Path.GetFileName(path: candidate),
                b: locationFileName,
                comparisonType: StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gets the type registry after analysis.
    /// </summary>
    public TypeRegistry Registry => _registry;

    /// <summary>
    /// Gets all errors collected during analysis.
    /// </summary>
    public List<SemanticError> Errors => _errors;

    /// <summary>
    /// Gets all warnings collected during analysis.
    /// </summary>
    public List<SemanticWarning> Warnings => _warnings;

    #endregion

    #region Error Reporting

    /// <summary>
    /// Reports a semantic error with a diagnostic code.
    /// </summary>
    /// <param name="code">The diagnostic code for this error.</param>
    /// <param name="message">The error message.</param>
    /// <param name="location">The source location of the error.</param>
    /// <summary>Debug aid: with <c>RV_TRACE_STDLIB_ERRORS</c> set, prints the diagnostics from index
    /// <paramref name="from"/> on before they are dropped (stdlib and builder-written bodies).</summary>
    private void TraceDroppedErrors(int from)
    {
        if (Environment.GetEnvironmentVariable(variable: "RV_TRACE_STDLIB_ERRORS") is not { Length: > 0 })
        {
            return;
        }

        string? routine = _currentRoutine?.RegistryKey;
        for (int i = from; i < _errors.Count; i++)
        {
            Console.Error.WriteLine(value: $"[dropped] {_errors[index: i].Code} {_errors[index: i].Location.FileName}:{_errors[index: i].Location.Line}:" +
                                           $"{_errors[index: i].Location.Column} {_errors[index: i].Message} [in {routine}]");
        }
    }

    internal void ReportError(SemanticDiagnosticCode code, string message, SourceLocation location)
    {
        AddError(error: new SemanticError(Code: code, Message: message, Location: location));
    }

    /// <summary>Reports an error that proposes <paramref name="fix"/> (a quick fix in the editor).</summary>
    internal void ReportError(SemanticDiagnosticCode code, string message, SourceLocation location, SuggestedFix? fix)
    {
        AddError(error: new SemanticError(Code: code, Message: message, Location: location) { Fix = fix });
    }

    /// <summary>Reports an error about code that never runs, from <paramref name="location"/> through
    /// <paramref name="endLine"/>: an editor also shows that code faded.</summary>
    internal void ReportNeverRunsError(SemanticDiagnosticCode code, string message, SourceLocation location,
        int endLine)
    {
        AddError(error: new SemanticError(Code: code, Message: message, Location: location)
        {
            EndLine = endLine, NeverRuns = true
        });
    }

    /// <summary>
    /// Reports a semantic warning with a diagnostic code.
    /// </summary>
    /// <param name="code">The diagnostic code for this warning.</param>
    /// <param name="message">The warning message.</param>
    /// <param name="location">The source location of the warning.</param>
    internal void ReportWarning(SemanticWarningCode code, string message, SourceLocation location)
    {
        ReportWarning(code: code, message: message, location: location, fix: null);
    }

    /// <summary>Reports a warning that proposes <paramref name="fix"/> (a quick fix in the editor).</summary>
    internal void ReportWarning(SemanticWarningCode code, string message, SourceLocation location, SuggestedFix? fix)
    {
        if (SuppressedWarnings.Contains(item: code))
        {
            return;
        }

        AddWarning(warning: new SemanticWarning(Code: code, Message: message, Location: location) { Fix = fix });
    }

    /// <summary>
    /// Reports a notice: something that is most likely a slip but builds as written (a Mielia result left unused).
    /// A build stays quiet about it. <c>check</c> and the language server show it.
    /// </summary>
    internal void ReportNotice(SemanticWarningCode code, string message, SourceLocation location,
        int? endLine = null, bool neverRuns = false, SuggestedFix? fix = null)
    {
        AddWarning(warning: new SemanticWarning(Code: code, Message: message, Location: location)
        {
            IsNotice = true, EndLine = endLine, NeverRuns = neverRuns, Fix = fix
        });
    }

    /// <summary>
    /// The notes about doc comments (see <see cref="Builder.Documentation.DocLint"/>) for the user's files. A Mielia
    /// routine needs its comment only when another file of the build imports its module.
    /// </summary>
    private void ReportDocNotes(List<(Program Program, string FilePath)> files,
        Dictionary<string, HashSet<string>> importSnapshots, Dictionary<string, string?> moduleNameSnapshots)
    {
        var imported = new HashSet<string>(comparer: StringComparer.Ordinal);
        foreach ((string importer, HashSet<string> modules) in importSnapshots)
        {
            string? own = moduleNameSnapshots.GetValueOrDefault(key: importer);
            foreach (string module in modules.Where(predicate: m => m != own))
            {
                imported.Add(item: module);
            }
        }

        foreach ((Program program, string filePath) in files)
        {
            if (IsStdlibFile(filePath: filePath) || !Builder.Frontends.Languages.HasSourceExtension(fileName: filePath))
            {
                continue;
            }

            string? module = moduleNameSnapshots.GetValueOrDefault(key: filePath);
            bool isImported = !string.IsNullOrEmpty(value: module) && imported.Contains(item: module);
            foreach (Builder.Documentation.DocNote note in Builder.Documentation.DocLint.Check(program: program,
                         file: filePath,
                         language: Builder.Frontends.Languages.OfFile(fileName: filePath),
                         isImported: isImported))
            {
                ReportNotice(code: note.Code, message: note.Message, location: note.Location);
            }
        }
    }

    /// <summary>The last source line of <paramref name="statement"/>: its own line, or the last line of the
    /// statements it holds.</summary>
    internal static int LastLine(Statement statement)
    {
        return statement switch
        {
            BlockStatement { Statements.Count: > 0 } block => Math.Max(val1: block.Location.Line,
                val2: LastLine(statement: block.Statements[^1])),
            IfStatement ifStmt => Math.Max(val1: LastLine(statement: ifStmt.ThenStatement),
                val2: ifStmt.ElseStatement is { } otherwise ? LastLine(statement: otherwise) : 0),
            WhileStatement loop => Math.Max(val1: LastLine(statement: loop.Body),
                val2: loop.ThenBranch is { } then ? LastLine(statement: then) : 0),
            LoopStatement loop => LastLine(statement: loop.Body),
            _ => statement.Location.Line
        };
    }

    private static readonly HashSet<SemanticWarningCode> SuppressedWarnings = new()
    {
        SemanticWarningCode.UnhandledCrashableCall
    };

    #endregion

    #region Type Resolution Delegation Stubs

    /// <summary>Resolves a type expression. Delegates to <see cref="TypeResolver"/>.</summary>
    public TypeSymbol ResolveType(TypeExpression? typeExpr)
    {
        return _typeResolver.ResolveType(typeExpr: typeExpr);
    }

    /// <summary>Looks up a type by name, searching imported modules. Delegates to <see cref="TypeResolver"/>.</summary>
    internal TypeSymbol? LookupTypeWithImports(string name)
    {
        return _typeResolver.LookupTypeWithImports(name: name);
    }

    /// <summary>Returns true if name is a generic type parameter in the current context. Delegates to <see cref="TypeResolver"/>.</summary>
    internal bool IsGenericParameter(string name)
    {
        return _typeResolver.IsGenericParameter(name: name);
    }

    /// <summary>True when name is a GENUINE parameter of a generic-definition scope (so it shadows a
    /// same-named global type). Delegates to <see cref="TypeResolver"/>.</summary>
    internal bool IsGenericDefinitionScopeParam(string name)
    {
        return _typeResolver.IsGenericDefinitionScopeParam(name: name);
    }

    /// <summary>The 0-based positional slot of the in-scope generic parameter. Delegates to <see cref="TypeResolver"/>.</summary>
    internal int GenericParameterSlot(string name)
    {
        return _typeResolver.GenericParameterSlot(name: name);
    }

    /// <summary>Resolves a type expression in a protocol context (handles 'Me'). Delegates to <see cref="TypeResolver"/>.</summary>
    internal TypeSymbol ResolveProtocolType(TypeExpression? typeExpr)
    {
        return _typeResolver.ResolveProtocolType(typeExpr: typeExpr);
    }

    /// <summary>Looks up a routine by name, searching System and imported modules. Delegates to <see cref="TypeResolver"/>.</summary>
    internal RoutineInfo? LookupRoutineWithImports(string name)
    {
        return _typeResolver.LookupRoutineWithImports(name: name);
    }

    /// <summary>Validates that type arguments satisfy generic constraints. Delegates to <see cref="TypeResolver"/>.</summary>
    internal void ValidateGenericConstraints(TypeSymbol genericDef, List<TypeSymbol> typeArgs,
        SourceLocation location)
    {
        _typeResolver.ValidateGenericConstraints(genericDef: genericDef,
            typeArgs: typeArgs,
            location: location);
    }

    #endregion

    #region Helper memberRoutines

    /// <summary>
    /// Walks the current scope chain and returns the fully-qualified module name
    /// for the scope being analyzed, or null if analysis is not inside any module scope.
    /// </summary>
    internal string? GetCurrentModuleName()
    {
        Scope? current = _registry.CurrentScope;
        var namespaces = new List<string>();

        while (current != null)
        {
            if (current is { Kind: ScopeKind.Module, Name: not null })
            {
                namespaces.Insert(index: 0, item: current.Name);
            }

            current = current.Parent;
        }

        return namespaces.Count > 0
            ? string.Join(separator: ".", values: namespaces)
            : _currentModuleName;
    }

    #endregion

    #region Pending Routine

    /// <summary>
    /// A routine declaration collected in Phase 3/4, pending resolution and registration in Phase 4.1.
    /// </summary>
    internal sealed record PendingRoutine(
        RoutineDeclaration Declaration,
        TypeSymbol? OwnerType,
        RoutineKind Kind,
        string RoutineName,
        string? Module,
        string FilePath);

    #endregion
}
