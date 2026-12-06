using TypeModel.Enums;

namespace Builder.Diagnostics;

/// <summary>
/// Semantic diagnostic codes for Revare (RV-S prefix) and Mielia (ME-S prefix, same numbers).
/// Covers semantic analysis errors including type checking, scope resolution,
/// and language-specific validation.
///
/// Code ranges:
/// - RV-S001-RV-S049: Literal and Identifier Errors
/// - RV-S050-RV-S099: Binary and Unary Operator Errors
/// - RV-S100-RV-S149: Type Resolution Errors
/// - RV-S150-RV-S199: Generic and Constraint Errors
/// - RV-S200-RV-S249: Statement Errors
/// - RV-S250-RV-S299: Assignment and Mutability Errors
/// - RV-S300-RV-S349: Control Flow and Return Errors
/// - RV-S350-RV-S399: Pattern Matching Errors
/// - RV-S400-RV-S449: Declaration and Visibility Errors
/// - RV-S450-RV-S499: Member Access Errors
/// - RV-S500-RV-S549: Call and Argument Errors
/// - RV-S550-RV-S599: Collection Literal Errors
/// - RV-S600-RV-S649: Memory Token Errors (Revare-specific)
/// - RV-S650-RV-S699: Modification Inference Errors
/// - RV-S700-RV-S749: Protocol Conformance Errors
/// - RV-S750-RV-S799: Error Handling Errors (throw)
/// - RV-S800-RV-S849: Language Restriction Errors
/// - RV-S850-RV-S899: Intrinsic and Native Call Errors
/// - RV-S900-RV-S949: Concurrency and Task Dependency Errors
///
/// Numbers from 1000 up are not used here. Lapila numbers its own semantic diagnostics from 1000 in the same space, so a
/// number below 1000 names one diagnostic in all three languages, and Lapila's tests/RevareMieliaCodes.txt lists the
/// numbers in this file.
/// </summary>
public enum SemanticDiagnosticCode
{
    // ═══════════════════════════════════════════════════════════════════════════
    // LITERAL AND IDENTIFIER ERRORS (RV-S001 - RV-S049)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Unknown literal type encountered during parsing.</summary>
    UnknownLiteralType = 1,

    /// <summary>Type referenced in literal is not defined in the type registry.</summary>
    LiteralTypeNotDefined = 2,

    /// <summary>Failed to parse a numeric literal using native parsing library.</summary>
    NumericLiteralParseFailed = 3,

    /// <summary>Invalid Integer literal format.</summary>
    InvalidIntegerLiteral = 4,

    /// <summary>Invalid Decimal literal format.</summary>
    InvalidDecimalLiteral = 5,

    /// <summary>'me' keyword used outside a type memberRoutine context.</summary>
    MeOutsideTypeMemberRoutine = 6,

    /// <summary>Referenced identifier is not declared in the current scope.</summary>
    UnknownIdentifier = 7,

    /// <summary>Identifier shadows another identifier in outer scope.</summary>
    IdentifierShadowing = 8,

    /// <summary>Variable with this name already declared in the same scope.</summary>
    VariableRedeclaration = 9,

    /// <summary>Integer literal value overflows the target type's range.</summary>
    IntegerLiteralOverflow = 10,

    /// <summary>Float literal value overflows the target type's range.</summary>
    FloatLiteralOverflow = 11,

    /// <summary>Duration literal value overflows (exceeds maximum representable duration).</summary>
    DurationLiteralOverflow = 12,

    /// <summary>Byte size literal value overflows (exceeds maximum representable size).</summary>
    ByteSizeLiteralOverflow = 13,

    /// <summary>Failed to parse imaginary literal for complex number.</summary>
    ImaginaryLiteralParseFailed = 14,

    /// <summary>Invalid base prefix in numeric literal (expected 0x, 0o, or 0b).</summary>
    InvalidNumericBase = 15,

    /// <summary>
    /// The value literal 'none' was used outside a carrier or variant slot.
    /// Legal contexts: target type is Optional[T] or a variant with a None arm.
    /// </summary>
    NoneOutsideCarrierSlot = 16,

    /// <summary>
    /// A hexadecimal float literal (<c>0x1.8p3</c>) was given a type that is not a binary float.
    /// Hex float literals spell a power-of-two value exactly, so only B16/B32/B64/B128 take them.
    /// </summary>
    HexFloatLiteralNotBinaryFloat = 17,

    /// <summary>
    /// A hexadecimal float literal needs more significand bits (or a smaller exponent) than its
    /// binary float type has, so it would not be stored exactly.
    /// </summary>
    HexFloatLiteralInexact = 18,

    /// <summary>
    /// <c>inf</c> or <c>nan</c> stands where nothing gives it a type (<c>var x = inf</c>). It takes the type of the place
    /// it goes, like a bare number, and has no default type.
    /// </summary>
    SpecialFloatNeedsType = 19,

    /// <summary>
    /// <c>inf</c> or <c>nan</c> goes where a type without an infinity or a NaN goes (<c>Decimal</c>, <c>Int</c>, an
    /// integer type): only the binary floats and the fixed decimal floats have those values.
    /// </summary>
    SpecialFloatNotInType = 20,

    /// <summary>
    /// A text or character literal holds a <c>\xHH</c> escape and goes where text or a character goes. Only a byte
    /// place (<c>Bytes</c>, <c>Byte</c>) takes <c>\xHH</c>, text writes a character with <c>\u</c>.
    /// </summary>
    HexEscapeInText = 21,

    /// <summary>
    /// A character literal that goes where a <c>Byte</c> goes holds a character outside ASCII, which is more than
    /// one byte.
    /// </summary>
    NonAsciiByte = 22,

    // ═══════════════════════════════════════════════════════════════════════════
    // BINARY AND UNARY OPERATOR ERRORS (RV-S050 - RV-S099)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Logical operator (and/or) requires boolean operands.</summary>
    LogicalOperatorRequiresBool = 50,

    /// <summary>Logical 'not' operator requires a boolean operand.</summary>
    LogicalNotRequiresBool = 55,

    /// <summary>Negation operator requires a numeric operand.</summary>
    NegationRequiresNumeric = 56,

    /// <summary>Bitwise 'not' operator requires an integer operand.</summary>
    BitwiseNotRequiresInteger = 57,

    /// <summary>Comparison operator cannot be used with variant types.</summary>
    ComparisonOnVariantType = 59,

    /// <summary>Cannot compare values of incompatible types.</summary>
    IncompatibleComparisonTypes = 60,

    /// <summary>Type does not support ordering comparisons.</summary>
    OrderingNotSupported = 61,

    /// <summary>The '!=' operator cannot be used in comparison chains.</summary>
    NotEqualInComparisonChain = 62,

    /// <summary>Cannot mix ascending and descending operators in a comparison chain.</summary>
    MixedComparisonChainDirection = 63,

    /// <summary>BackIndex operator '^' requires an integer operand.</summary>
    BackIndexRequiresInteger = 64,

    /// <summary>Binary operator memberRoutine not found on type.</summary>
    BinaryOperatorNotFound = 65,

    /// <summary>Unary operator memberRoutine not found on type.</summary>
    UnaryOperatorNotFound = 66,

    /// <summary>Real-to-Complex promotion only allowed for addition and subtraction.</summary>
    RealComplexPromotionInvalid = 68,

    /// <summary>BackIndex (^n) operator only valid in subscript/slice context.</summary>
    BackIndexOutsideSubscript = 69,

    /// <summary>Slice must have both bounds, no step, and produces a read-only view.</summary>
    SliceInvalidUsage = 70,

    // ═══════════════════════════════════════════════════════════════════════════
    // TYPE RESOLUTION ERRORS (RV-S100 - RV-S149)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Referenced type is not defined.</summary>
    UnknownType = 100,

    /// <summary>Type is not a generic type but was used with type arguments.</summary>
    TypeNotGeneric = 101,

    /// <summary>Wrong number of type arguments provided for generic type.</summary>
    WrongTypeArgumentCount = 102,

    /// <summary>Type not found during conversion expression.</summary>
    UnknownConversionTargetType = 103,

    /// <summary>Only protocols can be used with 'obeys' keyword.</summary>
    NotAProtocol = 104,

    /// <summary>Cannot resolve import - module not found.</summary>
    ModuleNotFound = 105,

    /// <summary>Circular type reference detected.</summary>
    CircularTypeReference = 106,

    /// <summary>Module cannot import itself.</summary>
    SelfImport = 107,

    /// <summary>Circular import detected between modules.</summary>
    CircularImport = 108,

    /// <summary>Source file not found.</summary>
    SourceFileNotFound = 109,

    /// <summary>Cannot import file from different language.</summary>
    LanguageMismatch = 110,

    /// <summary>Parse error during building.</summary>
    ParseError = 111,

    /// <summary>General build error.</summary>
    CompilationError = 112,

    /// <summary>Two imports expose the same symbol name in the current scope.</summary>
    ImportNameCollision = 113,

    /// <summary>Import declarations must appear before other declarations in a file.</summary>
    ImportPositionViolation = 114,

    /// <summary>An import names a member its module doesn't declare (<c>import Shapes.perimter</c>).</summary>
    ImportedMemberNotFound = 115,

    /// <summary>A file of a language with a standard library of its own imports a standard library module only the
    /// Revare standard library has (a Mielia file importing BuilderQuery).</summary>
    ModuleNotInLanguageStandardLibrary = 116,

    // ═══════════════════════════════════════════════════════════════════════════
    // GENERIC AND CONSTRAINT ERRORS (RV-S150 - RV-S199)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Type does not implement required protocol from constraint.</summary>
    ProtocolConstraintViolation = 150,

    /// <summary>Type is not a value type (record) as required by constraint.</summary>
    ValueTypeConstraintViolation = 151,

    /// <summary>Type is not a reference type (entity) as required by constraint.</summary>
    ReferenceTypeConstraintViolation = 152,

    /// <summary>Type is not a routine type as required by constraint.</summary>
    RoutineTypeConstraintViolation = 154,

    /// <summary>Type is not a choice type as required by constraint.</summary>
    ChoiceTypeConstraintViolation = 155,

    /// <summary>Type is not a variant type as required by constraint.</summary>
    VariantTypeConstraintViolation = 156,

    /// <summary>Type is not a crashable type as required by constraint.</summary>
    CrashableTypeConstraintViolation = 157,

    /// <summary>Invalid const generic type.</summary>
    InvalidConstGenericType = 158,

    /// <summary>Const generic type mismatch.</summary>
    ConstGenericTypeMismatch = 159,

    /// <summary>Type is not in the allowed set for type equality constraint.</summary>
    TypeEqualityConstraintViolation = 160,

    /// <summary>Generic type argument(s) could not be inferred from the call; specify explicitly.</summary>
    CannotInferTypeArgument = 161,

    /// <summary>Type is not trivially-destructible (Splittable) as required by a SoA constraint.</summary>
    SplittableConstraintViolation = 162,

    /// <summary>Type parameter in constraint is not declared on the type or function.</summary>
    UnknownTypeParameterInConstraint = 163,

    /// <summary>A concrete type defines a routine (e.g. <c>represent</c>) that collides with a universal
    /// <c>@overridable</c> auto-derive template but is not marked <c>@override</c> — it would silently be
    /// shadowed by the auto-derive. Mark it <c>@override</c> to replace the derive, or remove it.</summary>
    OverridableDeriveNeedsOverrideMarker = 164,

    /// <summary>A member routine declared outside a generic type names the type without its parameters
    /// (<c>routine Box.get()</c> for <c>record Box[T]</c>). Write them on the receiver: <c>routine Box[T].get()</c>.</summary>
    GenericReceiverWithoutParameters = 165,

    // ═══════════════════════════════════════════════════════════════════════════
    // STATEMENT ERRORS (RV-S200 - RV-S249)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Variable declaration requires type annotation or initializer.</summary>
    VariableNeedsTypeOrInitializer = 200,

    /// <summary>Cannot assign initializer type to declared variable type.</summary>
    VariableInitializerTypeMismatch = 201,

    /// <summary>A variable declared without a value is read where some path has not given it one yet.</summary>
    ReadBeforeAssigned = 202,

    /// <summary>If condition must be boolean.</summary>
    IfConditionNotBool = 203,

    /// <summary>While condition must be boolean.</summary>
    WhileConditionNotBool = 204,

    /// <summary>Type is not iterable for for-loop (does not follow Iterable protocol).</summary>
    TypeNotIterable = 205,

    /// <summary>Unknown statement type encountered.</summary>
    UnknownStatementType = 206,

    /// <summary>Break statement outside of loop.</summary>
    BreakOutsideLoop = 207,

    /// <summary>Continue statement outside of loop.</summary>
    ContinueOutsideLoop = 208,

    /// <summary>Using statement requires disposable type.</summary>
    UsingRequiresDisposable = 209,

    /// <summary>Warning: Routine call's return value is unused. Use 'drop' to drop it on purpose.</summary>
    UnusedReturnValue = 210,

    /// <summary>An empty block, or a type with no member variables and no body: either holds the line 'nothing'.</summary>
    EmptyBlockWithoutNothing = 211,

    /// <summary>Destructuring pattern arity doesn't match tuple element count.</summary>
    DestructuringArityMismatch = 220,

    // ═══════════════════════════════════════════════════════════════════════════
    // ASSIGNMENT AND MUTABILITY ERRORS (RV-S250 - RV-S299)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Invalid assignment target (not a variable, member variable, or index).</summary>
    InvalidAssignmentTarget = 250,

    /// <summary>Cannot reassign a preset variable.</summary>
    AssignmentToImmutable = 251,

    /// <summary>Cannot assign value type to target type.</summary>
    AssignmentTypeMismatch = 252,

    /// <summary>Cannot assign to published member variable from outside defining file.</summary>
    AssignmentToPublished = 253,

    /// <summary>Compound assignment operator not supported on type.</summary>
    CompoundAssignmentNotSupported = 254,

    /// <summary>Attempting to mutate 'me' member variable in a @readonly memberRoutine.</summary>
    MutationInReadonlyMemberRoutine = 255,

    /// <summary>Cannot call modifying memberRoutine on preset variable.</summary>
    ModifyingCallOnImmutable = 256,

    /// <summary>Cannot assign to member variable of preset variable.</summary>
    MemberVariableAssignmentOnImmutable = 257,

    /// <summary>Preset initializer must be a build-time constant expression.</summary>
    PresetNotConstant = 258,

    /// <summary>Type does not support the given operator (missing wired routine).</summary>
    TypeDoesNotSupportOperator = 259,

    /// <summary>A collection-literal preset must be a fixed-size <c>Array[T, N]</c> or
    /// <c>BitArray[N]</c>. Heap collections (List/Set/Dict/...) would rebuild the whole
    /// collection on every use.</summary>
    NonPresettableCollectionPreset = 260,

    /// <summary>A <c>preset</c> and a type of the same name are declared in the same file — the
    /// bare identifier is ambiguous between the constant and the type.</summary>
    PresetTypeNameCollision = 261,

    /// <summary>A bare type name resolves to declarations in 2+ imported modules (module-scoped names).
    /// The current module declares no such type to shadow it, so the reference is ambiguous — qualify
    /// it or restructure imports.</summary>
    AmbiguousTypeReference = 262,

    /// <summary>An element of an <c>Array[T, N]</c> / <c>BitArray[N]</c> preset is not a literal of the
    /// element type. The preset becomes one constant global, so every element must be a build-time literal
    /// that fits the element type.</summary>
    PresetElementNotConstant = 263,

    /// <summary>A variable matched by a <c>when</c> is given a new value inside an arm that named what it holds
    /// (<c>is Player as p</c>): the old value ends there while the name still reads it.</summary>
    AssignWhileMatched = 264,

    // ═══════════════════════════════════════════════════════════════════════════
    // CONTROL FLOW AND RETURN ERRORS (RV-S300 - RV-S349)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Return statement outside of a routine.</summary>
    ReturnOutsideFunction = 300,

    /// <summary>Return type does not match function's declared return type.</summary>
    ReturnTypeMismatch = 301,

    /// <summary>Conditional expression requires boolean condition.</summary>
    ConditionalNotBool = 302,

    /// <summary>Conditional expression branches have incompatible types.</summary>
    ConditionalBranchTypeMismatch = 303,

    /// <summary>When expression branches have incompatible types.</summary>
    WhenBranchTypeMismatch = 304,

    /// <summary>Missing return statement in non-void function.</summary>
    MissingReturn = 305,

    /// <summary>An arm of a <c>when</c> that gives a value is a block instead of one expression.</summary>
    WhenExpressionArmIsBlock = 307,

    /// <summary><c>becomes</c> stands somewhere other than the last line of a block arm of a <c>when</c> that gives a
    /// value.</summary>
    BecomesOutsideWhenArm = 308,

    // ═══════════════════════════════════════════════════════════════════════════
    // PATTERN MATCHING ERRORS (RV-S350 - RV-S399)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Guard expression must be boolean.</summary>
    PatternGuardNotBool = 350,

    /// <summary>Expression pattern must be boolean.</summary>
    ExpressionPatternNotBool = 351,

    /// <summary>Cannot match variant pattern against non-variant type.</summary>
    VariantPatternOnNonVariant = 352,

    /// <summary>Variant type does not have the specified member type.</summary>
    VariantCaseNotFound = 353,

    /// <summary>Variant member (None) has no payload to destructure.</summary>
    VariantCaseNoPayload = 354,

    /// <summary>Choice type does not have the specified case.</summary>
    ChoiceCaseNotFound = 355,

    /// <summary>Pattern match is not exhaustive.</summary>
    NonExhaustiveMatch = 356,

    /// <summary>Pattern type does not match subject type.</summary>
    PatternTypeMismatch = 357,

    /// <summary>Duplicate pattern in match.</summary>
    DuplicatePattern = 358,

    /// <summary>An <c>else as name</c> arm where more than one type is left, so the name would have no one type.</summary>
    ElseBindsSeveralTypes = 359,

    // ═══════════════════════════════════════════════════════════════════════════
    // DECLARATION AND VISIBILITY ERRORS (RV-S400 - RV-S449)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Type with this name is already defined.</summary>
    DuplicateTypeDefinition = 400,

    /// <summary>Module 'System' is reserved for standard library.</summary>
    ReservedModuleCore = 401,

    /// <summary>
    /// Referenced a <c>secret</c> (module-private) type from outside its declaring module.
    /// The type exists but is intentionally hidden from importers.
    /// </summary>
    SecretTypeAccess = 402,

    /// <summary>Cannot access secret member from outside its defining file.</summary>
    SecretMemberAccess = 403,

    /// <summary> Cannot set posted member from outside its defining file. </summary>
    PostedMemberAccess = 404,

    /// <summary>Cannot define generated operator when base operator exists.</summary>
    GeneratedOperatorOverride = 405,

    /// <summary>Duplicate routine definition.</summary>
    DuplicateRoutineDefinition = 406,

    /// <summary>Duplicate member variable definition.</summary>
    DuplicateMemberVariableDefinition = 407,

    /// <summary>Invalid visibility modifier for this context.</summary>
    InvalidVisibilityModifier = 408,

    /// <summary>Routine name uses reserved '$' prefix but is not a known wired memberRoutine.</summary>
    UnknownWiredRoutine = 410,

    /// <summary>Type defines an operator memberRoutine but does not follow the required protocol.</summary>
    OperatorWithoutProtocol = 411,

    /// <summary>A record holds an entity, or a type parameter that may be one, by value: a record is copied, and a
    /// copy would make two of the one entity. An entity is the declaration that may.</summary>
    RecordHoldsEntity = 409,

    /// <summary>RETIRED: a bundle without type parameters. There is no <c>bundle</c> (RV-G228). Code number reserved
    /// to avoid reuse.</summary>
    BundleWithoutParameters = 445,

    /// <summary>RETIRED: a bundle that contains itself. There is no <c>bundle</c> (RV-G228). Code number reserved to
    /// avoid reuse.</summary>
    RecursiveBundle = 446,

    /// <summary>A Mielia program uses a Revare library type or routine that Mielia's library does not show (no
    /// <c>@rv</c> declaration binds it).</summary>
    UnsharedRevareDeclaration = 447,

    /// <summary>A routine that a Work (or another thread) reaches reads or changes a plain <c>global</c> that is changed
    /// somewhere in the program: another thread may change it while this one reads it.</summary>
    GlobalChangedAcrossThreads = 448,

    /// <summary>A routine of the program has the name and parameter types of a routine that the standard library shows
    /// to every file without an import, so a call could mean either one.</summary>
    RoutineSameAsStandard = 449,

    /// <summary>Record member variable has a type that is not a value type (entities, wrappers, tokens cannot be stored in records).</summary>
    RecordContainsNonValueType = 412,

    /// <summary>Record contains itself by value (directly or transitively) — infinite storage size.</summary>
    RecursiveValueRecord = 960,

    /// <summary>Entity cannot be directly assigned from another variable. Must use .share() or steal.</summary>
    BareEntityAssignment = 413,

    /// <summary>
    /// Implicit copy of a value whose type contains a non-trivially-copyable wrapper
    /// (`T`, `Retained[T]`, `Tracked[T]`, ...). Each ownership wrapper has its
    /// own verb (`steal` / `.retain()` / `.track()`) that must appear at every copy site.
    /// </summary>
    ImplicitWrapperCopy = 420,

    /// <summary>Variant type cannot be stored in member variables.</summary>
    VariantMemberVariableNotAllowed = 414,

    /// <summary>Variant type cannot be used as a parameter type.</summary>
    VariantParameterNotAllowed = 415,

    /// <summary>Variant type cannot have memberRoutines or follow protocols.</summary>
    VariantMemberRoutineNotAllowed = 416,

    /// <summary>Choice cases must have either all explicit values or all implicit values.</summary>
    ChoiceMixedValues = 417,

    /// <summary>Arithmetic operators cannot be used on choice types.</summary>
    ArithmeticOnChoiceType = 418,

    /// <summary>Choice case value exceeds S64 range.</summary>
    ChoiceCaseValueOverflow = 419,

    /// <summary>Duplicate choice case value.</summary>
    ChoiceDuplicateValue = 429,

    /// <summary>Drop target must be a routine call, not an arbitrary expression.</summary>
    InvalidDropTarget = 421,

    /// <summary>Variant type cannot be copied from one variable to another.</summary>
    VariantCopyNotAllowed = 422,

    /// <summary>Variant type cannot be reassigned to a variable.</summary>
    VariantReassignmentNotAllowed = 423,

    /// <summary>Flags type has more than 64 members (U64 bitmask limit).</summary>
    FlagsTooManyMembers = 424,

    /// <summary>Flags member name is duplicated.</summary>
    FlagsDuplicateMember = 425,

    /// <summary>Arithmetic operators cannot be used on flags types.</summary>
    ArithmeticOnFlagsType = 426,

    /// <summary>Custom operator overloading is not allowed on flags types.</summary>
    FlagsCustomOperatorNotAllowed = 427,

    /// <summary>'or' connective on flags is only valid in test context (is ... or), not in assignment.</summary>
    FlagsOrInAssignment = 428,

    /// <summary>Flags member not found in the flags type.</summary>
    FlagsMemberNotFound = 430,

    /// <summary>Operand is not a flags type for a flags operator.</summary>
    FlagsTypeMismatch = 431,

    /// <summary>Enumeration type (choice, variant, flags) must have at least one member/case.</summary>
    EmptyEnumerationBody = 433,

    /// <summary>Variant must be dismantled immediately with 'when' — cannot be used after other statements.</summary>
    VariantNotDismantled = 434,

    /// <summary><c>var</c> declared at module level. <c>var</c> is a routine-local binding; module-level
    /// mutable state must use a Mielia <c>global</c> (Revare has no module-level mutable state).</summary>
    ModuleLevelVarNotAllowed = 435,

    /// <summary>Circular Mielia <c>global</c> initialization — a set of globals directly reference each
    /// other (or a global references itself) in their initializers, so none can initialize first.</summary>
    ModuleGlobalCircularInit = 436,

    /// <summary>A Mielia <c>global</c> whose initializer reads another global has a type the build cannot
    /// seed before the ordered initialization runs (only number, <c>Text</c> and <c>Bool</c> globals can).</summary>
    ModuleGlobalDependentInitUnsupported = 437,

    /// <summary>Mielia <c>global</c> declarations exist but no file in the build has a
    /// <c>routine start()</c> (or top-level statements) to host their initialization.</summary>
    ModuleGlobalWithoutStart = 438,

    /// <summary>A Mielia routine's parameter or return type is a bare <c>RV::</c> Revare entity. An
    /// RV entity has no reference count, so passing it by value across an MI routine boundary would let
    /// MI's scope-exit teardown destroy the same object more than once (caller + callee + return) →
    /// heap corruption. Hold it as a field of an MI entity, or hand it across as <c>Retained[T]</c>
    /// (persistent) / <c>Viewing[T]</c>·<c>Modifying[T]</c> (in-call access) instead.</summary>
    MieliaBareRvEntityInSignature = 439,

    /// <summary>An operand of the reference-identity operator <c>===</c>/<c>!==</c> is not a
    /// reference-carrying type. Identity ("same object?") is only meaningful for an <c>entity</c> or a
    /// forwarding wrapper (Viewing/Modifying/Retained/Tracked/Guarded/Witnessed/Roamed);
    /// a value (record/scalar/Text-as-value) has no identity — use <c>==</c> for value equality.</summary>
    IdentityOperandNotReference = 440,

    /// <summary>A <c>@layout("...")</c> annotation has an unrecognized argument (not <c>C</c>,
    /// <c>packed</c>, or <c>align=N</c>), or <c>align=N</c> where N is not a positive power of two.</summary>
    InvalidLayoutAnnotation = 441,

    /// <summary>A <c>@layout("...")</c> annotation appears somewhere other than a <c>record</c> type
    /// declaration (e.g. on a variable declaration or a use-site type). Memory layout is a per-type
    /// property fixed at the record's declaration.</summary>
    LayoutAnnotationNotOnRecord = 442,

    /// <summary>A file other than the build's entry file has loose top-level statements. Only the entry
    /// file may run as a script; anywhere else they would silently create a second program entry.</summary>
    ScriptStatementsOutsideEntryFile = 443,

    /// <summary>A routine refers to a top-level <c>var</c> of a script-mode file. Those variables are
    /// locals of the implicit <c>start()</c>, so routines in the same file cannot see them.</summary>
    ScriptVariableNotVisibleInRoutine = 444,

    // ═══════════════════════════════════════════════════════════════════════════
    // MEMBER ACCESS ERRORS (RV-S450 - RV-S499)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Type does not have the specified member.</summary>
    MemberNotFound = 450,

    /// <summary>Type does not support member variable initialization.</summary>
    TypeNotMemberVariableInitializable = 451,

    /// <summary>Duplicate member variable initializer in creator expression.</summary>
    DuplicateMemberVariableInitializer = 452,

    /// <summary>Type does not have the specified member variable.</summary>
    MemberVariableNotFound = 453,

    /// <summary>Cannot assign type to member variable of different type.</summary>
    MemberVariableTypeMismatch = 454,

    /// <summary>Missing required member variable in creator.</summary>
    MissingRequiredMemberVariable = 455,

    /// <summary>Cannot call writable memberRoutine through read-only wrapper.</summary>
    WritableMemberRoutineThroughReadOnlyWrapper = 456,

    /// <summary>memberRoutine not found on type.</summary>
    MemberRoutineNotFound = 458,

    /// <summary>Common routine called on object or vice versa.</summary>
    CommonRoutineMismatch = 459,

    /// <summary>Wired routine ($-prefixed) called directly by user code.</summary>
    DirectWiredRoutineCall = 460,

    // ═══════════════════════════════════════════════════════════════════════════
    // CALL AND ARGUMENT ERRORS (RV-S500 - RV-S549)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Wrong number of arguments provided (too few).</summary>
    TooFewArguments = 500,

    /// <summary>Wrong number of arguments provided (too many).</summary>
    TooManyArguments = 501,

    /// <summary>Argument type does not match parameter type.</summary>
    ArgumentTypeMismatch = 502,

    /// <summary>Range bounds must be numeric types.</summary>
    RangeBoundsNotNumeric = 503,

    /// <summary>Type is not callable.</summary>
    TypeNotCallable = 504,

    /// <summary>Named argument not found in parameter list.</summary>
    UnknownNamedArgument = 505,

    /// <summary>Duplicate named argument.</summary>
    DuplicateNamedArgument = 506,

    /// <summary>Positional argument after named argument.</summary>
    PositionalAfterNamed = 507,

    /// <summary>Index expression requires integer index.</summary>
    IndexNotInteger = 508,

    /// <summary>Type does not support indexing.</summary>
    TypeNotIndexable = 509,

    /// <summary>An argument without a label is the name of another parameter, in a place that is not its own: it needs a label.</summary>
    NamedArgumentRequired = 510,

    /// <summary>A user `create` may not take exactly the type's field-name set — that signature
    /// is the built-in memberwise constructor and cannot be overridden.</summary>
    AllMemberVariablesCreatorReserved = 511,

    /// <summary>A call writes an argument without a label after a labeled one: the arguments without
    /// a label come first, in the order of the parameters.</summary>
    MixedPositionalAndNamedArguments = 512,

    /// <summary>A module-qualified call (`Leaf.routine(...)`) matches module-level routines in more
    /// than one imported module that share the same path leaf. Disambiguate the module name.</summary>
    AmbiguousModuleQualifiedCall = 513,

    /// <summary>An `LLVM::` conversion intrinsic is given a source/target type pair its LLVM cast
    /// cannot take — a truncation to a type that is not narrower, an extension to a type that is
    /// not wider, a bit reinterpretation between types of different sizes, or an integer cast on a
    /// floating-point type (and the reverse).</summary>
    IntrinsicConversionTypeMismatch = 514,

    /// <summary>A routine parameter written without a type (<c>routine f(x)</c>). Only a lambda's parameters
    /// are inferred.</summary>
    RoutineParameterWithoutType = 515,

    /// <summary>A range's literal step is zero (<c>by 0</c>): it never moves. The step's sign sets the direction
    /// (<c>10 to 0 by -1</c> counts down).</summary>
    RangeStepZero = 516,

    /// <summary>A <c>for</c> over an emitter that has certainly run out: an earlier <c>for</c> over the same name
    /// took every item on every path here, or the emitter was made outside a loop that walks it on every pass. It
    /// would run zero times. Make a new emitter for the loop, or walk the collection itself.</summary>
    EmitterRunOut = 517,

    // ═══════════════════════════════════════════════════════════════════════════
    // COLLECTION LITERAL ERRORS (RV-S550 - RV-S599)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>List element type mismatch.</summary>
    ListElementTypeMismatch = 550,

    /// <summary>Cannot infer element type from empty list literal.</summary>
    EmptyListNoTypeAnnotation = 551,

    /// <summary>Cannot infer element type from empty set literal.</summary>
    EmptySetNoTypeAnnotation = 552,

    /// <summary>Cannot infer types from empty dict literal.</summary>
    EmptyDictNoTypeAnnotation = 553,

    /// <summary>Dict key type mismatch.</summary>
    DictKeyTypeMismatch = 554,

    /// <summary>Dict value type mismatch.</summary>
    DictValueTypeMismatch = 555,

    /// <summary>Set element type mismatch.</summary>
    SetElementTypeMismatch = 556,

    /// <summary>Collection literal constructor argument count mismatch (e.g., Array[S64, 4] given 3 args).</summary>
    ArgumentCountMismatch = 557,

    /// <summary>An empty <c>{}</c> (an empty set) written where a dict-shaped collection is expected (write <c>{:}</c>).</summary>
    EmptySetWhereDictExpected = 558,

    // ═══════════════════════════════════════════════════════════════════════════
    // MEMORY TOKEN ERRORS - REVARE SPECIFIC (RV-S600 - RV-S649)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Cannot return scope-bound token from routine.</summary>
    TokenReturnNotAllowed = 600,

    /// <summary>A token stored in a member variable, or written or inferred as a type argument (<c>List[Viewing[T]]</c>,
    /// a tuple, a variant, a generic type), or a <c>Optional</c> of a token kept in a name.</summary>
    TokenMemberVariableNotAllowed = 601,

    /// <summary>Cannot use scope-bound token as variant payload.</summary>
    TokenVariantPayloadNotAllowed = 602,

    /// <summary>Cannot pass same exclusive token multiple times in single call.</summary>
    ExclusiveTokenDuplicate = 603,

    /// <summary>Cannot steal scope-bound token.</summary>
    StealScopeBoundToken = 604,

    /// <summary>Cannot steal Hijacked type.</summary>
    StealHijacked = 605,

    /// <summary>Cannot steal a reference-counted handle (Retained/Tracked) — shared ownership, not unique.</summary>
    StealSharedOwnership = 617,

    /// <summary>Cannot steal out of an aggregate's middle (a field or an index) — it would leave a hole.</summary>
    StealAggregatePart = 622,

    /// <summary>Cannot capture scope-bound token in lambda.</summary>
    LambdaCaptureToken = 606,

    /// <summary>Cannot capture raw entity in lambda.</summary>
    LambdaCaptureRawEntity = 607,

    /// <summary>Nested grasping is not allowed - cannot grasp a member of an already-grasped object.</summary>
    NestedHijackingNotAllowed = 608,

    /// <summary>Dangerous routine called outside a danger block.</summary>
    DangerousCallOutsideDangerBlock = 609,

    /// <summary>Lambda captures variable without declaring it in 'given' clause.</summary>
    LambdaCaptureWithoutGiven = 610,

    /// <summary>A routine handed to a C:: extern callback slot must be a bare, non-capturing top-level
    /// routine — it becomes a raw C function pointer with no environment. A lambda / captured routine
    /// cannot cross the C boundary (its captures are extra bound args with no C slot).</summary>
    ForeignCallbackMustBeNonCapturing = 637,

    /// <summary>A lambda parameter's type cannot be inferred — no annotation and no typed target/context.
    /// Revare is statically typed with no runtime routine lookup, so an un-inferable parameter has no
    /// resolvable type. Annotate it (`(a: S32, b: S32) => …`) or assign the lambda to a typed target.</summary>
    LambdaParameterTypeNotInferable = 638,

    /// <summary><c>try viewing</c> / <c>try modifying</c> names a target the block doesn't enter (an access token, an
    /// entity of the routine): only a target with <c>view_enter</c> / <c>modify_enter</c> can fail to open.</summary>
    TryAccessOnUntryable = 611,

    /// <summary>Using target must have enter/exit for resource management. Access is opened with <c>viewing</c> /
    /// <c>modifying</c>, not <c>using</c>.</summary>
    UsingTargetMissingEnterExit = 612,

    /// <summary>Using-bound token cannot escape the using block scope.</summary>
    UsingTokenScopeEscape = 613,

    /// <summary>Using-bound resource cannot escape the using block scope.</summary>
    UsingResourceScopeEscape = 614,

    /// <summary>A name is used after a <c>steal</c> moved its value out.</summary>
    UseAfterSteal = 615,

    /// <summary>Cannot downgrade token permission (e.g., .view() on Modifying).</summary>
    TokenDowngradeProhibited = 618,

    /// <summary>Mielia: member access on a possibly-none (`E?`) entity reference that has not been
    /// null-checked in the current flow. Guard it with `if x isnot none` / `when x is none`.</summary>
    NullableEntityDeref = 619,

    /// <summary>Same entity cannot be modified multiple times in one call.</summary>
    HijackDuplicateInCall = 620,

    /// <summary>Cannot re-modify an already-modifying token.</summary>
    ReHijackingProhibited = 621,

    /// <summary>Reshaping operation on collection during iteration is not allowed.</summary>
    ReshapingDuringIteration = 625,

    /// <summary>Cannot write to member variable through a read-only wrapper (Viewing, a ReadOnly Guarded).</summary>
    WriteThroughReadOnlyWrapper = 631,

    /// <summary>Hijacked[T] memberRoutine calls require danger block.</summary>
    HijackedRequiresDanger = 627,

    /// <summary>.hijack() on Guarded/Witnessed requires danger block.</summary>
    SnatchRequiresDanger = 628,

    /// <summary>A <c>viewing</c> / <c>modifying</c> block (or a <c>g.view()</c> / <c>g.modify()</c> argument) opens a
    /// <c>Guarded</c> that an enclosing block of the same routine already opened, for reading or for writing: the
    /// job would wait for itself, or see its own block's work half done.</summary>
    GuardedOpenedAgain = 630,

    /// <summary>The source of a live access token (or something that owns it) is reassigned or stolen
    /// while the token is in use — inside the token's `using` block, or in the same call the token is
    /// passed to — which would leave the token pointing at freed memory.</summary>
    TokenSourceReplaced = 639,

    /// <summary>A token on an element of one container is held while another token or handle to the same kind of
    /// container changes shape, and the two may be the same container: the element could be moved or freed under
    /// the held token. Two tokens opened together by one <c>viewing</c> / <c>modifying</c> block are known to
    /// differ.</summary>
    HeldElementOfAliasReshaped = 640,

    /// <summary>One call is handed the same container as a write token and as another token: the two are the same
    /// container, so a change through one moves what the other reads.</summary>
    SameContainerTwiceInCall = 623,

    /// <summary>`Array[T, N]()` fills every slot with zero bits, but `T` has no zero value (an entity, a
    /// Retained/Tracked-style handle, or a record/tuple/variant holding one), so a zero slot is a null
    /// handle that crashes when read or torn down.</summary>
    ArrayElementHasNoZeroValue = 641,

    /// <summary><c>to[Work]</c> is written on something that is not a routine, or over values whose types are
    /// still a generic routine's parameters (a Work's run routine is one concrete routine).</summary>
    WorkNotSupportedHere = 642,

    /// <summary>An access token is used after the object it was taken from was replaced, moved out, or went
    /// out of scope (or, for an element token, after its container could have moved its elements): the token
    /// no longer points at a live object.</summary>
    TokenUsedAfterSourceChanged = 643,

    /// <summary>An emitter or adapter that points at the container it walks (`xs.emitter()`, `xs.where(...)`) is kept in
    /// a field, or returned when it walks something other than `me` or a token parameter. It is a token on the
    /// container's elements: a local variable may hold it, a routine may return one made from `me` or a token
    /// parameter, nothing else that outlives the container may. One taken from a `Retained` handle (`r.emitter()`)
    /// holds one more reference to the container and is no token.</summary>
    SourceIterableKept = 644,

    /// <summary>A generic routine whose type argument appears only in its result (<c>x.to()</c>) is called
    /// where nothing gives that result's type. The expected type flows inward from a declared variable type,
    /// an assignment or compound assignment target, a parameter, a return type, a <c>try</c>/<c>check</c> carrier,
    /// the result of an operator whose routine takes and gives <c>Me</c>, the other side of a comparison, and a call
    /// on the result that gives <c>Me</c> back. With none of these the type argument has to be written
    /// (<c>x.to[S64]()</c>).</summary>
    ResultTypeArgumentUnknown = 645,

    /// <summary>A call picks a specialization the receiver does not have (<c>flag.to[U8]()</c> where no
    /// <c>routine Bool.to[U8]()</c> is written): for <c>to</c>, there is no such conversion.</summary>
    SpecializationNotFound = 646,

    /// <summary><c>steal place as old</c> without <c>inject</c> on a place that cannot be left empty (a member
    /// variable or element that is not a <c>T?</c>): put a value in with <c>inject</c>.</summary>
    StealLeavesEmptyPlace = 647,

    /// <summary><c>steal … as …</c> takes from something that is not a place (a variable, a member variable or an
    /// element).</summary>
    StealNotAPlace = 648,

    /// <summary>A <c>to[Work]</c> conversion's argument is neither trivially copyable (passed by value), stolen, nor a
    /// thread-shareable wrapper (Unbroken/Guarded/Witnessed); passing it would silently alias unsynchronized state
    /// across work running in parallel.</summary>
    ThreadArgNotShareable = 632,

    /// <summary>The value inside a <c>Guarded[T, Exclusive]</c> / <c>Guarded[T, MultiRead]</c> is reached on the handle
    /// itself, outside a <c>using … modify()</c> / <c>view()</c> that holds its lock. Only a
    /// <c>Guarded[T, ReadOnly]</c>, which has no lock, is read directly.</summary>
    GuardedReachedWithoutLock = 649,

    /// <summary>One <c>viewing</c> / <c>modifying</c> block names the same target, or gives the same name, twice.</summary>
    AccessTargetNamedTwice = 650,

    /// <summary>A <c>viewing</c> / <c>modifying</c> target that the block can't open that way: not a type with
    /// <c>view_enter</c> / <c>modify_enter</c>, an access token or an entity (a <c>Retained</c> or a <c>Roamed</c> is
    /// used directly, a weak handle is held first), a verb its policy doesn't have (<c>modifying</c> a
    /// <c>ReadOnly</c>, <c>viewing</c> an <c>Exclusive</c>), write access asked of a read token, or a target with no name
    /// of its own and no <c>as</c>.</summary>
    AccessTargetNotOpenable = 651,

    /// <summary><c>view()</c> / <c>modify()</c> on a <c>Guarded</c> with an <c>Exclusive</c> or <c>MultiRead</c> policy
    /// somewhere other than a call argument: the access is held for that call, so it has to be an argument (or
    /// opened with a block).</summary>
    GuardAccessOutsideArgument = 652,

    /// <summary>A <c>view_enter</c> / <c>modify_enter</c> that doesn't give the token its block hands out: a type a
    /// <c>viewing</c> block enters returns a <c>Viewing[T]</c> from <c>view_enter()</c>, and one a <c>modifying</c>
    /// block enters a <c>Modifying[T]</c> from <c>modify_enter()</c>, with the matching <c>view_exit()</c> /
    /// <c>modify_exit()</c>.</summary>
    AccessEnterWithoutToken = 654,

    /// <summary>A number built from one value with <c>T(x)</c> in a program file outside <c>danger</c>: the
    /// construction reads the value's bits as the new type and changes the number (<c>U8(300)</c> is 44). A literal
    /// goes where the type is expected, a value converts with <c>x.to[T]()</c>.</summary>
    NumberBuiltFromBits = 655,

    /// <summary>A value that holds a way to change an entity (a manager handle, a write token, or a
    /// record, tuple or variant with such a member variable) copied out of a <c>Viewing</c>. A view promises that
    /// nothing reachable from it can be changed, so such a value is read in place there.</summary>
    ViewedValueHoldsWayToChange = 657,

    /// <summary>A reference written by the builder's name for it (<c>Viewing[Node]</c>, <c>Modifying[Node]</c>) in a
    /// program: a read reference is written <c>%Node</c> and a write reference <c>@Node</c>.</summary>
    ReferenceWrittenByName = 658,

    /// <summary><c>.view()</c> / <c>.modify()</c> written in a program. An entity becomes a reference by itself where one
    /// is expected (an argument, a typed variable, a link), a shared handle is used as it is, and a <c>Guarded</c> is
    /// opened with a <c>viewing</c> / <c>modifying</c> block.</summary>
    ReferenceVerbWritten = 659,

    /// <summary>A <c>viewing</c> / <c>modifying</c> block over a target that needs none (an entity, a reference, a
    /// <c>Retained</c>): only a <c>Guarded</c> (or a type with an enter / exit pair) is opened with a block.</summary>
    AccessBlockNotNeeded = 660,

    /// <summary>A reference to a record (<c>@Point</c>, <c>%Point?</c>) kept in a member variable, a collection's element
    /// or a global. A record is a value with no identity, so nothing can point at it from storage.</summary>
    RecordReferenceKept = 661,

    /// <summary><c>steal</c> on something that holds no original: a reference, a link or a weak handle.</summary>
    StealWithoutHolding = 662,

    /// <summary>A reference given where the original is handed over (a <c>T</c> parameter, an original member
    /// variable): a reference holds no original to give.</summary>
    ReferenceForHandOver = 663,

    /// <summary>A binding from outside an <c>if</c>, a <c>when</c> or a loop is taken with <c>steal</c> on some paths
    /// that go on past it and kept on others (or taken inside a loop, so it is gone on the next turn): what a scope
    /// holds is torn down at its end by one rule, with no hidden flag remembering which path ran.</summary>
    StealOnSomePaths = 616,

    // ═══════════════════════════════════════════════════════════════════════════
    // MUTATION INFERENCE ERRORS (RV-S650 - RV-S699)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Mutation category conflict detected.</summary>
    MutationCategoryConflict = 653,

    // ═══════════════════════════════════════════════════════════════════════════
    // PROTOCOL CONFORMANCE ERRORS (RV-S700 - RV-S749)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Thrown value must implement Crashable protocol.</summary>
    ThrowNotCrashable = 700,

    /// <summary>Crashable type missing crash_message() Text implementation.</summary>
    CrashMessageNotImplemented = 704,

    /// <summary>Only record types can be thrown (error types must be records).</summary>
    ThrowRequiresRecordType = 701,

    /// <summary>Missing required protocol memberRoutine implementation.</summary>
    MissingProtocolMemberRoutine = 702,

    /// <summary>Protocol memberRoutine signature mismatch.</summary>
    ProtocolMemberRoutineSignatureMismatch = 703,

    /// <summary>@generated or @innate annotation used outside a protocol routine declaration.</summary>
    InvalidGeneratedInnatePlacement = 710,

    /// <summary>Cannot override an @innate protocol routine.</summary>
    InnateOverrideNotAllowed = 705,

    /// <summary>An annotation was used in an invalid context or with invalid arguments.</summary>
    InvalidAnnotation = 706,

    /// <summary>A record annotated with @llvm("typename") declares member variables. The
    /// annotation IS the LLVM layout; user-declared fields are silently discarded by codegen,
    /// producing unsound representations. Body must be `nothing` (or empty).</summary>
    LlvmAnnotatedRecordMustHaveNothingBody = 708,

    /// <summary>A non-crashable type (record, entity, …) declares <c>obeys Crashable</c>. The
    /// Crashable contract — being a throwable error — is conferred ONLY by the <c>crashable</c>
    /// type kind. Declare the type with the <c>crashable</c> keyword instead.</summary>
    CrashableObeyedByNonCrashableKind = 709,

    /// <summary>A routine's <c>@throws([...])</c> leaves out a crashable the routine can throw.</summary>
    ThrowsListIncomplete = 712,

    /// <summary><c>@throws([...])</c> on a routine that isn't failable, or a list that names something other than
    /// crashables.</summary>
    ThrowsListMisplaced = 713,

    /// <summary>Two types a place of a protocol is given have the same type hash, so a dispatch couldn't tell them
    /// apart.</summary>
    DispatchTypeHashCollision = 714,

    /// <summary>A routine of a protocol that takes or gives the protocol's own type (<c>Me</c>) is called on a stored
    /// value of the protocol, whose type is known only at run time.</summary>
    ProtocolRoutineNotDispatchable = 715,

    /// <summary>A value whose type is a type parameter goes into a place that stores a value of a protocol, and the type
    /// parameter isn't known to obey the protocol.</summary>
    TypeParameterValueIntoProtocolPlace = 716,

    /// <summary>A <c>@property</c> routine that is not a member routine with no parameters and a result.</summary>
    PropertyShape = 717,

    /// <summary>A <c>@property</c> routine whose body changes <c>me</c>.</summary>
    PropertyChangesMe = 718,

    /// <summary>A type with a member variable and a <c>@property</c> of the same name.</summary>
    PropertyNameTaken = 719,

    /// <summary>A <c>@property</c> called with parentheses (<c>foe.alive()</c>): it is read as <c>foe.alive</c>.</summary>
    PropertyCalled = 720,

    /// <summary>An assignment to a <c>@property</c> (<c>foe.alive = false</c>): a property is only read.</summary>
    PropertyWritten = 721,

    /// <summary>A protocol's <c>@property</c> filled by a plain routine, or a plain routine requirement filled by a
    /// <c>@property</c>.</summary>
    PropertyConformanceMismatch = 722,

    /// <summary>An <c>expand</c> template body applies a GATED wired-protocol operation (e.g. <c>eq</c>
    /// via <c>==</c>, <c>compare</c>, <c>hash</c>) to a buildtime member value (<c>me.$nameof(m)</c>) without
    /// the enclosing routine declaring the matching <c>needs P everywhere</c> gate — so nothing
    /// guarantees every member supports that operation. Add the gate (e.g. <c>needs Equatable
    /// everywhere</c>). Universal operations (represent/diagnose/serialize) need no gate.</summary>
    ExpandMemberMissingEverywhereGate = 633,

    /// <summary>A type cannot derive a gated wired routine (e.g. <c>eq</c>) because one of its member
    /// variables' type does not provide it. Names the culprit member.</summary>
    ExpandMemberVariableLacksWiredRoutine = 634,

    /// <summary>A buildtime <c>expand</c> statement is nested inside another <c>expand</c>. Expansion is
    /// single-level — a member walk cannot itself contain a member walk.</summary>
    NestedExpandNotAllowed = 635,


    // ═══════════════════════════════════════════════════════════════════════════
    // ERROR HANDLING ERRORS (RV-S750 - RV-S799)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Error during variant generation.</summary>
    VariantGenerationError = 752,

    /// <summary>Error handling type (Check) cannot be used as parameter type.</summary>
    ErrorHandlingTypeAsParameter = 754,

    /// <summary>Error handling type (Check) cannot be used as member variable type.</summary>
    ErrorHandlingTypeAsMemberVariable = 755,

    /// <summary>RETIRED: a routine declared <c>failable</c> that never throws. There is no <c>failable</c> any more
    /// (every routine passes its failures on), so nothing reports it. The number is not reused.</summary>
    FailableWithoutThrow = 756,

    /// <summary>@crash_only annotation applied to a non-failable routine.</summary>
    CrashOnlyOnNonFailable = 757,

    /// <summary>Check stored in variable beyond immediate dismantling.</summary>
    ErrorHandlingTypeStoredInVariable = 758,

    /// <summary>A <c>try</c>/<c>check</c> written over a call of a <c>@crash_only</c> routine, which
    /// may only be called bare.</summary>
    CrashOnlyRecovered = 759,

    /// <summary>RETIRED: a <c>try</c>/<c>check</c> over nothing failable. A keyword over a value that cannot fail now
    /// gives the value, present. The number is not reused.</summary>
    NothingToRecover = 760,

    /// <summary>RETIRED: a routine value that may fail handed to a plain <c>Callable</c>. Every routine value passes its
    /// failure on now, and there is no <c>failable Callable[...]</c>. The number is not reused.</summary>
    FailableValueToPlainParameter = 761,

    /// <summary>Variant member cannot be Check[T], a token, or a duplicate type.</summary>
    VariantCaseContainsInvalidType = 764,

    /// <summary>RETIRED: index-operator legality is governed by protocol conformance
    /// (ViewingIndexable/ModifyingIndexable, enforced by RV-S411 OperatorWithoutProtocol), not by type kind.
    /// Code number reserved to avoid reuse.</summary>
    IndexOperatorTypeKindRestriction = 765,

    /// <summary>Cannot use compound assignment on a read-only token (Viewing).</summary>
    CompoundAssignmentOnReadOnlyToken = 766,

    /// <summary>Fixed-width numeric types must match exactly; explicit conversion required.</summary>
    FixedWidthTypeMismatch = 767,

    /// <summary>Varargs parameter must be the first parameter in the parameter list.</summary>
    VarargsNotFirst = 768,

    /// <summary>Only one varargs parameter is allowed per routine.</summary>
    VarargsMultiple = 769,

    /// <summary>memberRoutine-chain syntax only works with single-argument constructors.</summary>
    MemberRoutineChainMultiArg = 770,

    /// <summary>Protocol mutation contract violated: implementation does not match protocol's mutation category.</summary>
    ProtocolMutationContractViolation = 771,

    /// <summary>Cannot use multiple protocols directly as a type; use generic parameter with 'requires' clause.</summary>
    MultipleProtocolAsType = 772,

    /// <summary>Type does not implement the required protocol.</summary>
    ProtocolNotImplemented = 773,

    /// <summary>Pattern order violation: unreachable or misordered pattern in when statement.</summary>
    PatternOrderViolation = 774,

    /// <summary>Invalid combination of visibility modifiers (e.g., both open and secret).</summary>
    InvalidVisibilityCombination = 775,

    /// <summary>Conflicting mutation category annotations (e.g., both @readonly and @writable).</summary>
    MutationCategoryContradiction = 776,

    /// <summary>Annotation arguments must be build-time constants.</summary>
    AnnotationArgNotConstant = 777,

    /// <summary>Annotation arguments must be buildtime constant literals or identifiers.</summary>
    AnnotationArgNotLiteral = 784,

    /// <summary>A statement is unreachable: a preceding statement in the same block always diverges
    /// (return / throw / break / continue), so control can never reach this one.</summary>
    UnreachableStatement = 786,

    /// <summary>Deprecated — ValueTuple distinction removed, all tuples are inline structs.</summary>
    ValueTupleContainmentViolation = 779,

    // ═══════════════════════════════════════════════════════════════════════════
    // LANGUAGE RESTRICTION ERRORS (RV-S800 - RV-S849)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Feature not available in Mielia.</summary>
    FeatureNotInMielia = 800,

    /// <summary>Danger blocks cannot be nested.</summary>
    NestedDangerBlock = 801,

    /// <summary>`T` rvalue mark is only valid at routine return position (slots are lvalue).</summary>
    RvalueMarkInSlotPosition = 802,

    /// <summary>Bare entity in return position must use `T` rvalue mark.</summary>
    BareEntityReturnMissingRvalueMark = 803,

    /// <summary>None cannot be used as a generic type argument (it has no value).</summary>
    NoneAsTypeArgument = 805,

    /// <summary>A written `destruct` without `dangerous`: only the builder calls it (at the scope's end or at
    /// `drop x`), and it handles what the entity holds by hand, so it is `dangerous routine T.destruct()`.</summary>
    DestroyNotDangerous = 807,

    /// <summary>RETIRED: a <c>destruct</c> written <c>failable</c>. The word is gone, and a <c>destruct</c> is a wall
    /// without a marker. The number is not reused.</summary>
    DestructNotFailable = 815,

    /// <summary>A program does not call `destruct` itself: a value is torn down at its scope's end, or now with
    /// `drop x`. Only a type's own `destruct` body calls its members' `destruct`.</summary>
    DestructIsBuilderCalled = 812,

    /// <summary>Mielia cannot use C interop directly.</summary>
    MieliaNoCInterop = 810,

    /// <summary>Two external("C") declarations for the same C symbol disagree on signature.</summary>
    ExternalSignatureMismatch = 811,

    /// <summary>A C routine takes or returns a C string Revare made (`CStr`, `CWStr`) where C has a pointer
    /// (`CStrView`, `CWStrView`).</summary>
    OwnedCStringAtCBoundary = 814,

    /// <summary>Invalid f-text format specifier.</summary>
    InvalidFTextFormatSpec = 816,

    /// <summary>Lazy Sequence[T] cannot escape the scope of the token it was created from.</summary>
    SequenceScopeEscape = 820,

    /// <summary>A program in a language where entities are shared handles writes its own <c>destruct</c>: the last
    /// holder letting go, or the cycle collector, decides when an entity goes, so nothing written there would run at a
    /// known point. A resource that must be released at a known point uses <c>using</c> (<c>enter</c>/<c>exit</c>).</summary>
    SharedEntityDestruct = 821,

    /// <summary>Mielia untyped parameter defaults to Data.</summary>
    MieliaImplicitDataType = 830,

    /// <summary>Mielia type inference falls back to Data.</summary>
    MieliaDataFallback = 831,

    /// <summary>Routine cannot directly return Check[T], which only `check` makes. A routine may return T?.</summary>
    ErrorHandlingTypeAsReturnType = 806,

    ///<summary>Nested Optional types (Optional[Optional[T]] / T??) are not allowed.</summary>
    NestedMaybeProhibited = 808,

    /// <summary>`from_serial` is the builder's own name: a program neither writes nor calls it, it reads a value
    /// back with `sv.to[T]()`.</summary>
    FromSerialIsBuilderInternal = 809,

    /// <summary>`sv.to[T]()` names a type that cannot be rebuilt from its serialized form: it, or a type it holds,
    /// has no `from_serial` and keeps a `secret` member variable.</summary>
    NotRebuildableFromSerial = 813,

    // ═══════════════════════════════════════════════════════════════════════════
    // INTRINSIC AND NATIVE CALL ERRORS (RV-S850 - RV-S899)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Intrinsic call only allowed inside danger block.</summary>
    IntrinsicOutsideDanger = 850,

    /// <summary>Native call only allowed inside danger block.</summary>
    NativeOutsideDanger = 851,

    /// <summary>Unknown intrinsic operation.</summary>
    UnknownIntrinsic = 852,

    /// <summary>Invalid intrinsic arguments.</summary>
    InvalidIntrinsicArguments = 853,

    /// <summary>Unchecked arithmetic operator used outside a danger block or @dangerous routine.</summary>
    UncheckedOperatorOutsideDanger = 854,

    // ═══════════════════════════════════════════════════════════════════════════
    // CONCURRENCY AND TASK DEPENDENCY ERRORS (RV-S900 - RV-S949)
    // ═══════════════════════════════════════════════════════════════════════════


    /// <summary>BuilderQuery routine called without 'import BuilderQuery'.</summary>
    BuilderQueryImportRequired = 950,

    /// <summary>Routine declaration body could not be matched to a registered routine.</summary>
    UnresolvedRoutineBody = 951,

    /// <summary><c>expand</c> or a reflection intrinsic (nameof/typeof/…) used without 'import BuilderExpansion'.</summary>
    BuilderExpansionImportRequired = 952,

    /// <summary>Unknown <c>expand</c> source — not allmemvarof/openmemvarof/caseof/branchof.</summary>
    UnknownExpandSource = 953,

    /// <summary>Bare entity type used as type argument to Optional/Check. Wrap in Retained[T] or Guarded[T].</summary>
    BareEntityInCarrierType = 961,

    // ═══════════════════════════════════════════════════════════════════════════
    // CONCURRENCY AND TASK DEPENDENCY ERRORS (RV-S900 - RV-S949)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>A program built for a target that can't run a Work (WebAssembly under WASI: one thread, no stack
    /// switching) starts one. The message shows the call path from <c>start</c>.</summary>
    WorkNeedsStackOnTarget = 900,

    /// <summary>Residual high-level AST node survived backend-entry lowering validation.</summary>
    IllegalBackendResidualNode = 954,

    /// <summary>Backend-visible expression reached backend entry without resolved ABI/storage metadata.</summary>
    MissingBackendRepresentation = 955,

    /// <summary>Backend-visible routine or expression still carries unresolved generic placeholders.</summary>
    UnresolvedBackendGeneric = 956,

    /// <summary>Concrete monomorphized routine reached backend entry without a concrete AST body.</summary>
    MissingMonomorphizedBody = 957,

    /// <summary>Preset identifier survived to backend entry instead of being inlined earlier in the pipeline.</summary>
    IllegalBackendPresetIdentifier = 958,

    /// <summary>Constructor-like call reached backend entry without semantic lowering metadata.</summary>
    MissingCallLoweringMetadata = 959
}

/// <summary>
/// Provides formatting helpers for <see cref="SemanticDiagnosticCode"/>.
/// </summary>
public static class SemanticDiagnosticCodeExtensions
{
    /// <summary>
    /// Formats code as RV-Snnn or ME-Snnn depending on language (e.g., RV-S413, ME-S436). Both
    /// languages share one number space, so the same number means the same rule in either.
    /// </summary>
    public static string ToCodeString(this SemanticDiagnosticCode code, Language language)
    {
        return $"{DiagnosticLanguage.Prefix(language: language)}-S{(int)code:D3}";
    }

    /// <summary>
    /// Gets the error category for grouping and documentation.
    /// </summary>
    public static string GetCategory(this SemanticDiagnosticCode code)
    {
        return (int)code switch
        {
            < 50 => "Literal and Identifier",
            < 100 => "Operator",
            < 150 => "Type Resolution",
            < 200 => "Generic Constraint",
            < 250 => "Statement",
            < 300 => "Assignment",
            < 350 => "Control Flow",
            < 400 => "Pattern Matching",
            < 450 => "Declaration",
            < 500 => "Member Access",
            < 550 => "Call and Argument",
            < 600 => "Collection Literal",
            < 650 => "Memory Token",
            < 700 => "Modification",
            < 750 => "Protocol",
            < 800 => "Error Handling",
            < 850 => "Language Restriction",
            < 900 => "Intrinsic",
            < 950 => "Concurrency",
            _ => "Other"
        };
    }
}
