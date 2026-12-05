using Builder.Tokenizer;
using Builder.Instantiation;
using TypeModel.Symbols;

namespace SyntaxTree;

#region Base Statement Types

/// <summary>
/// Base entity for all statement nodes in the AST.
/// Statements are executable constructs that perform actions but do not produce values.
/// They represent imperative commands that change program state or control flow.
/// </summary>
/// <param name="Location">Source location information for error reporting and debugging</param>
/// <remarks>
/// Statements form the backbone of imperative programming constructs:
/// <list type="bullet">
/// <item>Control flow statements (if, while, for, when)</item>
/// <item>Assignment and variable manipulation</item>
/// <item>Expression evaluation for side effects</item>
/// <item>FreeRoutine returns and loop control</item>
/// </list>
/// </remarks>
public abstract record Statement(SourceLocation Location) : SyntaxTreeNode(Location: Location);

#endregion

#region Simple Statements

/// <summary>
/// Statement that evaluates an expression for its side effects.
/// Used when an expression is called primarily for its side effects rather than its return value.
/// </summary>
/// <param name="Expression">The expression to evaluate</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Common uses include:
/// <list type="bullet">
/// <item>FreeRoutine calls that modify state: print("Hello"), array.append(item)</item>
/// <item>memberRoutine invocations: object.doSomething()</item>
/// <item>Assignment operators: x += 5</item>
/// </list>
/// </remarks>
public record ExpressionStatement(Expression Expression, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>True for <c>becomes value</c>: the last line of a block arm of a <c>when</c> that gives a value,
    /// whose value the arm gives.</summary>
    public bool IsBecomes { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitExpressionStatement(node: this);
    }
}

/// <summary>
/// Statement that wraps a declaration when it appears in statement context.
/// Used when declarations like variable declarations appear inside function bodies or blocks.
/// </summary>
/// <param name="Declaration">The declaration to wrap as a statement</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// This allows declarations to be used in contexts that expect statements:
/// <list type="bullet">
/// <item>Variable declarations inside function bodies: var x = 5</item>
/// <item>Internal declarations inside blocks: var y = computeValue()</item>
/// <item>Nested function definitions inside other functions</item>
/// </list>
/// </remarks>
public record DeclarationStatement(Declaration Declaration, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitDeclarationStatement(node: this);
    }
}

/// <summary>
/// Assignment statement that stores a value into a target location.
/// Represents the assignment operator (=) in both Revare and Mielia.
/// </summary>
/// <param name="Target">The left-hand side target to assign to (variable, property, array element)</param>
/// <param name="Value">The right-hand side expression whose value will be assigned</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Supports various assignment targets:
/// <list type="bullet">
/// <item>Variables: x = 42</item>
/// <item>Object properties: obj.memberVar = value</item>
/// <item>Array elements: arr[index] = item</item>
/// <item>Chained assignments: a.b.c = value</item>
/// </list>
/// </remarks>
public record AssignmentStatement(Expression Target, Expression Value, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>The value assigned. Analysis may put a reference in its place where the target takes one and the
    /// value is the entity.</summary>
    public Expression Value { get; set; } = Value;

    /// <summary>True for the builder-synthesized assignment that initializes a Mielia module-level
    /// <c>global</c> at the top of <c>start()</c>. Signals the Roamed promotion pass to escape the
    /// global's handle to ESCAPED (armed-lock) mode right after init — a global is reachable from every
    /// task, so its access lock must engage for thread-safe concurrent mutation.</summary>
    public bool IsGlobalInit { get; init; }

    /// <summary>True for the store a <c>steal place as old inject fresh</c> makes: what the place held now belongs
    /// to <c>old</c>, so the store tears nothing down.</summary>
    public bool KeepsReplacedValue { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitAssignmentStatement(node: this);
    }
}

/// <summary>
/// Record/entity destructuring statement: var (memberVar, memberVar2) = expression
/// Unpacks record/entity member variables into multiple variables based on member variable names.
/// Destructuring only works when ALL member variables of the type are public.
/// </summary>
/// <param name="Pattern">The destructuring pattern with member variable bindings</param>
/// <param name="Initializer">Expression that evaluates to a record/entity value</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>var (center, radius) = circle - member variable name matches binding name</item>
/// <item>var (center: c, radius: r) = circle - aliased destructuring</item>
/// <item>var ((x, y), radius) = circle - nested destructuring</item>
/// </list>
/// </remarks>
public record DestructuringStatement(
    DestructuringPattern Pattern,
    Expression Initializer,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The type written after the names (<c>var (a, b): (S64, S64) = ask()</c>), which the initializer is
    /// read as, or null when none is written.</summary>
    public TypeExpression? DeclaredType { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitDestructuringStatement(node: this);
    }
}

/// <summary>
/// Return statement that exits from a function with an optional value.
/// Used to terminate function execution and optionally return a result to the caller.
/// </summary>
/// <param name="Value">Optional expression to return as the function result; null for void returns</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Behavior varies by context:
/// <list type="bullet">
/// <item>In functions with return type: must provide compatible value</item>
/// <item>In void functions: value must be null</item>
/// <item>In procedures/routines: may omit return statement (implicit void return)</item>
/// <item>Multiple returns allowed; first encountered terminates execution</item>
/// </list>
/// </remarks>
public record ReturnStatement(Expression? Value, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>The value returned. Analysis may put a reference in its place where the routine gives one back and
    /// the value is the entity.</summary>
    public Expression? Value { get; set; } = Value;

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitReturnStatement(node: this);
    }

    /// <summary>
    /// Compatibility property for tests that expect ReturnStatement.Expression
    /// </summary>
    public Expression? Expression => Value;
}

/// <summary>
/// Statement that fails the current function with an error, returning it via Result[T].
/// Used in Revare and Mielia for recoverable errors that should be handled by the caller.
/// </summary>
/// <param name="Error">Expression that evaluates to a Crashable error type</param>
/// <param name="Location">Source location information</param>
/// <param name="IsFatal">When true the throw crashes where it stands (a <c>throw</c> in a routine not declared
/// <c>failable</c>, or a <c>todo</c>); when false it is the failure of a failable routine, which goes to the caller.</param>
/// <remarks>
/// The throw statement is used for expected throwures that should be handled:
/// <code>
/// routine divide!(a: s32, b: s32) -> s32
///   if b == 0
///     throw DivisionError(message: "Division by zero")
///   return a // b
/// </code>
/// Builder generates safe variants for `try divide()` -> s32? and `check divide()` -> Result[s32]
/// </remarks>
public record ThrowStatement(Expression Error, SourceLocation Location, bool IsFatal = false)
    : Statement(Location: Location)
{
    /// <summary>
    /// When true the throw crashes where it stands (a throw in a routine not declared failable, or a todo): it
    /// does NOT make the routine failable and is NOT rewritten into a recoverable return in try/check/lookup
    /// variants, so a keyword above the call does not receive it. When false this is the failure of a failable
    /// routine. Codegen of the crash is identical, the difference is in the error-handling/variant machinery.
    /// </summary>
    public bool IsFatal { get; init; } = IsFatal;

    /// <summary>True for a <c>todo</c> (a place not written yet), which the parser writes as this fatal crash. The
    /// verifier warns once per routine that has one.</summary>
    public bool IsTodo { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitThrowStatement(node: this);
    }
}

/// <summary>
/// A crash, produced by lowering (never parsed): <c>CrashLoweringPass</c> turns a <c>throw</c> nothing
/// recovers, an <c>absent</c> in a failable routine and a crashable returned from one into a call of System's
/// <c>crash_report</c> (the error type's name, its <c>crash_message()</c>, the source location). The
/// emitter translates the call and ends the block: <c>crash_report</c> never returns.
/// </summary>
/// <param name="Report">The <c>crash_report(...)</c> call.</param>
/// <param name="Location">Source location of the crash.</param>
public record CrashStatement(CallExpression Report, SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitCrashStatement(node: this);
    }
}

/// <summary>
/// A swap of places, from <c>(a, b) = (b, a)</c>: the right side names the left side's places in another order.
/// <c>Places[i]</c> receives the value <c>Places[Sources[i]]</c> held before the statement. Values move between the
/// places as they are: nothing is copied, shared or torn down, so the owners stay the same.
/// </summary>
/// <param name="Places">The places, as the left side lists them: locals, parameters, member variables.</param>
/// <param name="Sources">For each place, the index of the place whose value it receives.</param>
/// <param name="Location">Source location of the assignment.</param>
public record PlaceSwapStatement(List<Expression> Places, List<int> Sources, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitPlaceSwapStatement(node: this);
    }
}

/// <summary>
/// The line <c>nothing</c>: no work, written where a line is required (a <c>when</c> arm with nothing to do, an
/// empty body).
/// </summary>
/// <param name="Location">Source location information</param>
public record NothingStatement(SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitNothingStatement(node: this);
    }
}

/// <summary>
/// Statement that explicitly discards the result of an expression.
/// Used when a routine returns a value but the caller intentionally ignores it.
/// </summary>
/// <param name="Expression">The expression whose result is discarded</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// The drop statement prevents warnings about unused return values:
/// <code>
/// # Without drop - build warning: unused return value
/// process_data()
///
/// # With drop - explicitly ignore return value
/// drop process_data()
/// </code>
/// Benefits:
/// <list type="bullet">
/// <item>Explicit intent - Makes it clear the return value is intentionally ignored</item>
/// <item>Prevents bugs - Catches cases where return values are accidentally ignored</item>
/// <item>Clean code - No need for dummy variables like var _ = process_data()</item>
/// </list>
/// </remarks>
public record DropStatement(Expression Expression, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>
    /// True for <c>drop x</c> on a local binding the routine owns (set by semantic analysis): the binding is torn
    /// down here and ends, as after <c>steal x</c>. False for <c>drop f()</c>, which throws a result away.
    /// </summary>
    public bool EndsBinding { get; set; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitDropStatement(node: this);
    }
}

/// <summary>
/// Taking a value out of its place: <c>steal place as old</c>, or <c>steal place as old inject fresh</c>, which puts
/// <c>fresh</c> in at once so the place is never seen empty. <c>fresh</c> is evaluated first. Without <c>inject</c>
/// the place must be a <c>T?</c> (it is left <c>none</c>) or a whole variable (it ends there).
/// </summary>
/// <param name="Place">The variable, member variable or element taken out of.</param>
/// <param name="Name">The new variable that holds what was there.</param>
/// <param name="Fresh">What goes in its place, or null.</param>
/// <param name="Location">Source location information.</param>
public record StealStatement(Expression Place, string Name, Expression? Fresh, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>The statements analysis expands this one into, in place in its block (see
    /// <c>SemanticVerifier.AnalyzeStealStatement</c>).</summary>
    public List<Statement>? Lowered { get; set; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitStealStatement(node: this);
    }
}

/// <summary>The arithmetic an <see cref="AtomicRmwStatement"/> applies to its field.</summary>
public enum AtomicRmwOperation
{
    /// <summary>field = field + delta</summary>
    Add,

    /// <summary>field = field - delta</summary>
    Subtract
}

/// <summary>
/// A lock-free read-modify-write of one atomic-width scalar field, produced by lowering (never parsed).
/// <c>RoamedLockBracketLoweringPass</c> turns a Mielia module-global update
/// <c>__globals__.n = __globals__.n.add(d)</c> into this node instead of bracketing it with the access
/// lock, and the emitter translates it to a single sequentially consistent <c>atomicrmw</c> on the
/// field's address. The arithmetic wraps on overflow, like every atomic.
/// </summary>
/// <param name="Field">The field access through the Roamed handle (<c>__globals__.n</c>).</param>
/// <param name="Operation">Add or subtract.</param>
/// <param name="Delta">The operand. It reads no module-global field, so evaluating it unlocked is safe.</param>
/// <param name="Location">Source location of the original assignment.</param>
public record AtomicRmwStatement(
    MemberExpression Field,
    AtomicRmwOperation Operation,
    Expression Delta,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitAtomicRmwStatement(node: this);
    }
}

/// <summary>
/// Registers an owned local of a routine that may suspend with the coroutine's cancellation shadow stack,
/// right after the local is constructed: if the coroutine is abandoned while parked, the runtime tears the
/// value down with <paramref name="Destroy"/>. Inserted by CancellationInstrumentationPass, which decided
/// everything here, and translated as is by the emitter (a node slot for the local plus one
/// <c>ig_coro_cf_push</c> call).
/// </summary>
/// <param name="Local">The local's name, as declared in the routine body.</param>
/// <param name="Destroy">The routine the local's own inline teardown calls.</param>
/// <param name="PassesAddress">True when <c>destruct</c> receives the local's storage address (a value
/// type), false when it receives the value the local holds (an entity reference).</param>
/// <param name="Location">Source location of the local's declaration.</param>
public record CancellationPushStatement(
    string Local,
    TypeModel.Symbols.RoutineInfo Destroy,
    bool PassesAddress,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitCancellationPushStatement(node: this);
    }
}

/// <summary>
/// Unlinks a local registered by a <see cref="CancellationPushStatement"/> right before its inline
/// <c>destruct</c>, so an abandoned coroutine never tears it down a second time.
/// </summary>
/// <param name="Local">The local's name.</param>
/// <param name="Location">Source location of the teardown.</param>
public record CancellationPopStatement(string Local, SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitCancellationPopStatement(node: this);
    }
}

#endregion

#region Control Flow Statements

/// <summary>
/// Conditional statement that executes different code paths based on a boolean condition.
/// Represents if-then-else constructs in both Revare and Mielia.
/// </summary>
/// <param name="Condition">Boolean expression to evaluate for branching decision</param>
/// <param name="ThenStatement">Statement to execute when condition is true</param>
/// <param name="ElseStatement">Optional statement to execute when condition is false</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Supports both simple and complex branching:
/// <list type="bullet">
/// <item>Simple if: if (x > 0) show("positive")</item>
/// <item>If-else: if (x > 0) show("positive") else show("not positive")</item>
/// <item>Nested conditions: if (x > 0) if (x &lt; 10) show("single digit")</item>
/// <item>Block statements: if (condition) { multiple \n statements }</item>
/// </list>
/// </remarks>
public record IfStatement(
    Expression Condition,
    Statement ThenStatement,
    Statement? ElseStatement,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitIfStatement(node: this);
    }

    /// <summary>
    /// Compatibility properties for tests that expect ThenBranch and ElseBranch
    /// </summary>
    public Statement ThenBranch => ThenStatement;

    /// <summary>
    /// Compatibility property for tests that expect ElseBranch.
    /// </summary>
    public Statement? ElseBranch => ElseStatement;
}

/// <summary>
/// A loop that runs its body while a condition holds, tested before each round. The parser makes it for
/// <c>until c</c>, with the condition <c>not (c)</c> (<see cref="IsUntil"/>).
/// </summary>
/// <param name="Condition">Boolean expression evaluated before each iteration</param>
/// <param name="Body">Statement to execute repeatedly while condition is true</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Loop behavior characteristics:
/// <list type="bullet">
/// <item>Pre-condition check: body may not execute if condition is initially false</item>
/// <item>Supports break and continue statements for flow control</item>
/// <item>Infinite loops possible if condition never becomes false</item>
/// <item>Body can be single statement or block statement</item>
/// </list>
/// </remarks>
/// <summary>One value a loop carries from one round to the next: <c>a: T = init</c> after <c>with</c>. It is bound
/// anew each round from what the round's <c>continue with</c> passes, visible in the loop's condition, body and
/// <c>then</c>, and nowhere after the loop.</summary>
public record CarriedValue(string Name, TypeExpression Type, Expression Init, SourceLocation Location);

/// <summary>The places of an <c>until true</c> or <c>until false</c> as written, kept on the loop it is lowered to.</summary>
/// <param name="Literal">The written condition: true for <c>until true</c>.</param>
/// <param name="Location">Where the loop starts.</param>
/// <param name="LiteralLocation">Where the literal is.</param>
/// <param name="BodyStart">Where the body's first statement starts.</param>
/// <param name="BodyEndLine">The body's last line.</param>
public sealed record WrittenLiteralUntil(
    bool Literal,
    SourceLocation Location,
    SourceLocation LiteralLocation,
    SourceLocation BodyStart,
    int BodyEndLine);

public record WhileStatement(
    Expression Condition,
    Statement Body,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The name the loop was given with <c>as</c> (<c>for y in 0 til h as rows</c>), which a <c>break to</c>
    /// or <c>continue to</c> inside it can name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>The values the loop carries (<c>with a: T = init, …</c>), or null.</summary>
    public List<CarriedValue>? With { get; init; }

    /// <summary>The <c>then</c> block after the loop: it runs once whenever the loop is left for the line after it,
    /// when the loop ends by itself and after a <c>break</c>, never on a <c>return</c> or <c>throw</c>.</summary>
    public Statement? ThenBranch { get; init; }

    /// <summary>True for <c>until c</c>, kept as a loop that runs while <c>not (c)</c>: the condition is the negation
    /// of what was written, so the source prints back as written. False only for a loop written with the old
    /// <c>while</c>, which the parser reads to report it (RV-G224) and for <c>migrate</c>.</summary>
    public bool IsUntil { get; init; }

    /// <summary>True when the loop as written carried values (<c>with …</c>), which lowering takes off before it lowers
    /// the loop itself.</summary>
    public bool HadWith { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitWhileStatement(node: this);
    }
}

/// <summary>
/// The loop that doesn't end by itself (the <c>loop</c> keyword): it runs its body again and again until a
/// <c>break</c>, <c>return</c> or <c>throw</c> leaves it. It is also the primitive loop form: <c>until</c> lowers into
/// it.
/// </summary>
/// <param name="Body">Statement to execute on every iteration</param>
/// <param name="Location">Source location information</param>
public record LoopStatement(Statement Body, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>The name the loop was given with <c>as</c> (<c>for y in 0 til h as rows</c>), which a <c>break to</c>
    /// or <c>continue to</c> inside it can name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>The <c>then</c> block of a written <c>loop</c>: it runs once the loop is left by a <c>break</c>.
    /// Lowered away before analysis, so only the parser and the formatter see it.</summary>
    public Statement? ThenBranch { get; init; }

    /// <summary>The values a written <c>loop</c> carries (<c>loop with a: T = init, …</c>), or null. Lowered away
    /// before analysis, like the <c>then</c> block.</summary>
    public List<CarriedValue>? With { get; init; }

    /// <summary>Where the <c>until</c> loop with a literal condition this loop was lowered from was written, so analysis
    /// can say what such a loop means (it never ends by itself, or never runs its body), or null. Only the places are
    /// kept: the loop's body as written is not lowered, so it must not stay in the tree.</summary>
    public WrittenLiteralUntil? WrittenWhile { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitLoopStatement(node: this);
    }

    /// <summary>
    /// True when <see cref="Builder.Desugaring.Passes.ControlFlowLoweringPass"/> synthesized this
    /// loop as the body of a lowered <c>for x in coll</c> — i.e. its body is a
    /// <see cref="WhenStatement"/> over an <c>iter.emit() (under try)</c> call. Marks the loop so the
    /// <c>IteratorInlineLoweringPass</c> can find the iterator-advance loops to rewrite, instead of
    /// brittle shape-matching against every <c>loop</c>.
    /// </summary>
    public bool IsIteratorForLoop { get; init; }

    /// <summary>
    /// For a lowered <c>for x in a</c> loop whose iteration source is a plain variable, the name of
    /// that variable (<c>"a"</c>); otherwise <c>null</c>. ControlFlowLoweringPass (Phase 7) rewrites
    /// the surface <see cref="ForStatement"/> away before Phase 5 body analysis, so this marker is
    /// how the reshaping-during-iteration check (SemanticVerifier) recovers the source name to
    /// populate its active-iteration set.
    /// </summary>
    public string? IterationSourceName { get; init; }

    /// <summary>
    /// For a lowered <c>for x in ...</c> loop whose source is a name, field chain or element, its path
    /// (<c>"a"</c>, <c>"me.items"</c>, <c>"grid[]"</c> for <c>grid[0]</c>: the index is not tracked); otherwise
    /// <c>null</c>. The build-time shape check guards the source through it. A path, not the expression
    /// itself: the expression is lowered afterwards, and a stale copy here would reach backend validation.
    /// </summary>
    public string? IterationSourcePath { get; init; }

    /// <summary>For a lowered <c>for</c> loop, the name of the iterator variable it walks (<c>_lf_iter_N</c>).</summary>
    public string? IteratorName { get; init; }

    /// <summary>
    /// For a lowered <c>for</c> loop over a range literal (<c>for i in a til b</c>), what the range was written
    /// with. Analysis turns such a loop into a counter loop when the range's element type is an integer
    /// (<see cref="Builder.Desugaring.Passes.ControlFlowLoweringPass.RangeCounterLoop"/>), and any other range
    /// keeps the emitter walk. Null for every other loop.
    /// </summary>
    public RangeWalk? RangeWalk { get; init; }

    /// <summary>
    /// For a lowered <c>for</c> loop over an iterator adapter (<c>for x in xs.where(...)</c>), the path of the
    /// container at the head of the adapter chain (<c>"xs"</c>), set by analysis once the chain's types are known (an
    /// adapter has <c>emit</c>, a fresh collection like <c>xs.copy()</c> does not). The shape checks guard it like
    /// <see cref="IterationSourcePath"/>.
    /// </summary>
    public string? AdapterSourcePath { get; set; }

    /// <summary>
    /// Set by the Revare shape check on a <c>for</c> loop whose container a change inside it may reach through
    /// another name the build cannot prove different (two token parameters of the same type, a token taken from a
    /// link): the loop opens a use of its container's shape while it runs, and the change fails with
    /// <c>ReshapingWhileInUseError</c> when it is the same container.
    /// </summary>
    public bool ChecksShapeAtRunTime { get; set; }

    /// <summary>
    /// Set on the second version of an <c>Int</c> counter loop (the one that counts in <c>S64</c>), whose body is a
    /// copy of the general version's: analysis checks it like any loop but keeps none of its diagnostics, so a
    /// mistake in the body is reported once.
    /// </summary>
    public bool IsQuietCopy { get; set; }
}

/// <summary>
/// How a range literal a <c>for</c> loop walks was written: the local the lowering put the range in
/// (<c>_lf_src_N</c>), whether it includes its end (<c>to</c>) and whether it has a <c>by</c> step.
/// </summary>
/// <param name="SourceName">The local that holds the range.</param>
/// <param name="Inclusive">True for <c>to</c>, false for <c>til</c>.</param>
/// <param name="Stepped">True when the range was written with <c>by</c>.</param>
public sealed record RangeWalk(string SourceName, bool Inclusive, bool Stepped);

/// <summary>
/// Iterator loop statement that executes a body for each element in an iterable collection.
/// Represents for-in loops that automatically handle iteration over collections.
/// </summary>
/// <param name="Variable">Loop variable name that receives each element value</param>
/// <param name="Iterable">Expression that evaluates to an iterable collection (arrays, ranges, strings)</param>
/// <param name="Body">Statement to execute for each iteration with the loop variable bound</param>
/// <param name="Location">Source location information</param>
/// <param name="VariablePattern">Optional destructuring pattern used instead of a single loop variable.</param>
/// <remarks>
/// Supports iteration over various collection types:
/// <list type="bullet">
/// <item>Arrays: for item in [1, 2, 3]</item>
/// <item>Ranges: for i in (0 to 10)</item>
/// <item>Strings: for char in "hello"</item>
/// <item>Custom iterables implementing iteration protocols</item>
/// <item>Tuple destructuring: for (index, item) in items.enumerate()</item>
/// </list>
/// </remarks>
public record ForStatement(
    string? Variable,
    DestructuringPattern? VariablePattern,
    Expression Iterable,
    Statement Body,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The name the loop was given with <c>as</c> (<c>for y in 0 til h as rows</c>), which a <c>break to</c>
    /// or <c>continue to</c> inside it can name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>The type written after the loop's name (<c>for i: S64 in 1 to 10**10</c>), which a range literal's
    /// bounds take, or null.</summary>
    public TypeExpression? VariableType { get; init; }

    /// <summary>The values the loop carries (<c>with a: T = init, …</c>), or null.</summary>
    public List<CarriedValue>? With { get; init; }

    /// <summary>The <c>then</c> block after the loop: it runs once whenever the loop is left for the line after it,
    /// when the loop ends by itself and after a <c>break</c>, never on a <c>return</c> or <c>throw</c>.</summary>
    public Statement? ThenBranch { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitForStatement(node: this);
    }

    /// <summary>
    /// Set on a loop in a recovery variant body whose iterator may call a routine value (an adapter holding a
    /// lambda): the loop steps with the iterator's lookup variant, so its end stays the absent state, and a
    /// failure beneath a step (inside the lambda) returns as this variant kind's failure instead of crashing.
    /// </summary>
    public Builder.Instantiation.ErrorHandlingVariantKind? StepFailureKind { get; init; }
}

/// <summary>The buildtime source an <see cref="ExpandStatement"/> iterates over.</summary>
public enum ExpandSourceKind
{
    /// <summary><c>openmemvarof(T)</c> — the OPEN ∪ POSTED (publicly readable) member variables,
    /// declaration order. Filters out <c>secret</c> fields. Use for public serialization.</summary>
    OpenMemberVariables,

    /// <summary><c>allmemvarof(T)</c> — ALL member variables incl <c>secret</c>, declaration order.
    /// Use for full-state internal derives (hash/compare/represent/diagnose/destroy).</summary>
    AllMemberVariables,

    /// <summary><c>selfmemvarof(T)</c> — the member variables of an entity that hold an entity of the same type
    /// (<c>next: Node?</c> of <c>Node</c>), declaration order. Lets a derive end a chain of nodes in a loop instead
    /// of by one nested call per node.</summary>
    SelfMemberVariables,

    /// <summary><c>branchof(T)</c> — the arms of a variant, tag order. Used inside a <c>when</c> to
    /// generate one type-dispatch clause per arm.</summary>
    Arms,

    /// <summary><c>caseof(T)</c> — the cases of a choice (S32 discriminants) or the members of a flags
    /// (U64 bit values), declaration order. The handle exposes <c>c.name</c>, <c>c.id</c> (ordinal) and
    /// <c>c.value</c> (the case's numeric constant, spliced via <c>${c.value}</c>).</summary>
    Cases,

    /// <summary><c>protocolof(T)</c> — the protocols a type obeys, in the order its declaration and the builder
    /// give them. The handle exposes <c>nameof(p)</c> (the protocol's name) and <c>orderof(p)</c>.</summary>
    Protocols
}

/// <summary>
/// Buildtime member-expansion loop: <c>expand m in allmemvarof(T)</c>. Unlike the runtime
/// <see cref="ForStatement"/>, this never survives to codegen — it is UNROLLED at monomorphization
/// (once per member of the concrete <c>T</c>) by the generic AST rewriter, with the handle
/// projections (<c>m.name</c>, <c>m.id</c>) folded to literals and <c>x.${m.name}</c> splices
/// rewritten to real member accesses.
/// </summary>
/// <param name="HandleName">The per-part handle identifier (e.g. <c>m</c>).</param>
/// <param name="SourceName">The intrinsic name following <c>in</c> (e.g. <c>allmemvarof</c>, <c>openmemvarof</c>, <c>caseof</c>); classified to an <see cref="ExpandSourceKind"/> by the semantic verifier.</param>
/// <param name="SourceType">The type inside <c>allmemvarof(...)</c> (a generic param before monomorph).</param>
/// <param name="Body">The loop body, cloned per part at monomorphization.</param>
/// <param name="Location">Source location information.</param>
public record ExpandStatement(
    string HandleName,
    string SourceName,
    TypeExpression SourceType,
    Statement Body,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>
    /// The reflection kind, classified from the source intrinsic NAME (`allmemvarof`/`openmemvarof`/
    /// `caseof`). The parser is name-agnostic — it stores whatever identifier follows `in` as
    /// <see cref="SourceName"/> (the sources are BuilderExpansion module intrinsics, not keywords); this
    /// maps it to the kind the unroller branches on. SemanticVerifier validates the name + import-gates
    /// on <c>import BuilderExpansion</c> before the unroll runs.
    /// </summary>
    public ExpandSourceKind SourceKind => ExpandSources.KindOf(name: SourceName);

    /// <summary>The body once per part, when the source is a concrete type the analyzer knows (an <c>expand</c> in
    /// a routine that is not generic): the analyzer unrolls it then, checks the copies, and puts them in place of the
    /// statement. Null for a source that is a type parameter, unrolled at monomorphization.</summary>
    public BlockStatement? Unrolled { get; set; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitExpandStatement(node: this);
    }
}

/// <summary>
/// Classifies a BuilderExpansion reflection-source intrinsic name (<c>allmemvarof</c>/<c>openmemvarof</c>/
/// <c>caseof</c>/<c>branchof</c>) into an <see cref="ExpandSourceKind"/>. Lives in the AST layer (not the
/// parser grammar, which is name-agnostic) so both <see cref="ExpandStatement"/> and the analyzer agree on
/// the mapping. Unknown names fall back to <see cref="ExpandSourceKind.AllMemberVariables"/>; the analyzer
/// rejects them first (a name that is not a real source is a semantic error, gated on the module import).
/// </summary>
public static class ExpandSources
{
    /// <summary>The recognized reflection-source intrinsic names.</summary>
    public static readonly IReadOnlySet<string> Names =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            "openmemvarof", "allmemvarof", "selfmemvarof", "caseof", "branchof", "protocolof"
        };

    /// <summary>True if <paramref name="name"/> is a recognized reflection-source intrinsic.</summary>
    public static bool IsSource(string name)
    {
        return Names.Contains(item: name);
    }

    /// <summary>Maps a source intrinsic name to its <see cref="ExpandSourceKind"/>.</summary>
    public static ExpandSourceKind KindOf(string name)
    {
        return name switch
        {
            "openmemvarof" => ExpandSourceKind.OpenMemberVariables,
            "allmemvarof" => ExpandSourceKind.AllMemberVariables,
            "selfmemvarof" => ExpandSourceKind.SelfMemberVariables,
            "caseof" => ExpandSourceKind.Cases,
            "branchof" => ExpandSourceKind.Arms,
            "protocolof" => ExpandSourceKind.Protocols,
            _ => ExpandSourceKind.AllMemberVariables
        };
    }
}

/// <summary>
/// Compound statement that groups multiple statements into a single logical unit.
/// Represents block statements enclosed in braces that create new lexical scopes.
/// </summary>
/// <param name="Statements">Ordered list of statements to execute sequentially</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Block statement characteristics:
/// <list type="bullet">
/// <item>Sequential execution: statements execute in declaration order</item>
/// <item>Lexical scoping: creates new scope for variable declarations</item>
/// <item>Early termination: return, break, continue can exit block early</item>
/// <item>Nested blocks: blocks can contain other block statements</item>
/// </list>
/// </remarks>
public record BlockStatement(List<Statement> Statements, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>
    /// False for a block a lowering pass made only to keep a statement next to its cleanup (a local and the
    /// temporaries its initializer built, then their teardown): the locals it declares stay visible after it, as if
    /// it were the statement it stands for. A source block is a scope.
    /// </summary>
    public bool IntroducesScope { get; init; } = true;

    /// <summary>True when a statement of the block did not parse (the parser reported it and went on): what the block
    /// does is not known, so a check like "every path returns" takes it as returning instead of adding to the report.</summary>
    public bool HadParseError { get; init; }

    /// <summary>True for a block that reads a member variable of an entity and writes it back in more than one
    /// statement (a <c>+=</c> whose arithmetic can fail, split so a recovering variant passes the failure on). The
    /// access lock of every entity it touches is held across the whole block, so no other job changes the member
    /// variable between the read and the write.</summary>
    public bool HoldsAccessLock { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitBlockStatement(node: this);
    }
}

/// <summary>
/// Pattern matching statement that executes different code based on value structure.
/// Represents when/match expressions that provide powerful destructuring and conditional logic.
/// </summary>
/// <param name="Expression">Expression whose value will be matched against patterns</param>
/// <param name="Clauses">List of pattern-action pairs with optional guard conditions</param>
/// <param name="Location">Source location information</param>
/// <param name="ArmExpansion">Buildtime arm-expansion template; when set, clauses are unrolled per variant arm at monomorphization. Null for ordinary <c>when</c>.</param>
/// <remarks>
/// Advanced pattern matching features:
/// <list type="bullet">
/// <item>Structural matching: when value { Point(x, y) => ... }</item>
/// <item>Guard conditions: when x { n if n > 0 => ... }</item>
/// <item>Exhaustiveness checking: builder ensures all cases are covered</item>
/// <item>Variable binding: patterns can extract and bind values</item>
/// </list>
/// </remarks>
public record WhenStatement(
    Expression Expression,
    List<WhenClause> Clauses,
    SourceLocation Location,
    // Buildtime arm-expansion: `when me` / `expand m in branchof(T)` / `is ${m.type} x => …`. When set,
    // the (initially empty) Clauses are UNROLLED from this template at monomorphization — one clause
    // per variant arm, with `${m.type}` folded to the arm type. Null for an ordinary `when`.
    WhenArmExpansion? ArmExpansion = null) : Statement(Location: Location)
{
    /// <summary>
    /// The step of a <c>for</c> loop, matching what the walk hands out next. The item is lent by the walk,
    /// which still keeps it (a walk over a list reads the element in place), so the subject owns nothing and
    /// is not torn down when the step ends.
    /// </summary>
    public bool IsForStep { get; init; }

    /// <summary>
    /// With <see cref="IsForStep"/>: the walk hands each item over instead of lending it (<c>for x in steal xs</c>),
    /// so the subject owns the item and is torn down when the step ends, unless the step moves the item on.
    /// </summary>
    public bool StepHandsOver { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitWhenStatement(node: this);
    }
}

/// <summary>
/// Pattern matching clause that associates a pattern with an action and optional guard.
/// Used within when statements to define conditional execution paths.
/// </summary>
/// <param name="Pattern">Pattern to match against the when expression value</param>
/// <param name="Body">Statement to execute when pattern matches and guard (if present) is true</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Guards provide additional filtering beyond structural pattern matching.
/// </remarks>
public record WhenClause(Pattern Pattern, Statement Body, SourceLocation Location);

/// <summary>
/// A buildtime clause-template for <c>expand m in branchof(T)</c> inside a <c>when</c>. Carries the
/// handle name, the variant source type, and the single template clause (whose pattern is a
/// <see cref="SpliceTypePattern"/>). Monomorphization unrolls this into one concrete
/// <see cref="WhenClause"/> per arm.
/// </summary>
public record WhenArmExpansion(string HandleName, TypeExpression SourceType, WhenClause Template);

/// <summary>
/// Control flow statement that immediately exits the innermost loop.
/// Transfers control to the statement following the loop construct.
/// </summary>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Break statement behavior:
/// <list type="bullet">
/// <item>Exits innermost loop only (while, for, when with iteration)</item>
/// <item>Build-time error if used outside loop context</item>
/// <item>Skips any remaining loop iterations</item>
/// <item>Continues execution after loop construct</item>
/// </list>
/// </remarks>
public record BreakStatement(SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The loop named by <c>break to rows</c>, or null for a plain <c>break</c> that leaves the innermost
    /// loop. Removed by the control-flow lowering before analysis.</summary>
    public string? TargetName { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitBreakStatement(node: this);
    }
}

/// <summary>
/// Control flow statement that skips to the next iteration of the innermost loop.
/// Jumps to the loop condition check, skipping remaining statements in current iteration.
/// </summary>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Continue statement behavior:
/// <list type="bullet">
/// <item>Skips remaining statements in current loop iteration</item>
/// <item>Returns to loop condition evaluation (while) or next element (for)</item>
/// <item>Build-time error if used outside loop context</item>
/// <item>Does not exit the loop, only skips current iteration</item>
/// </list>
/// </remarks>
public record ContinueStatement(SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The loop named by <c>continue to rows</c>, or null for a plain <c>continue</c> that goes on with the
    /// innermost loop. Removed by the control-flow lowering before analysis.</summary>
    public string? TargetName { get; init; }

    /// <summary>What the next round's carried values are (<c>continue with a: v, b: w</c>), or null for a loop that
    /// carries nothing.</summary>
    public List<(string Name, Expression Value, SourceLocation Location)>? With { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitContinueStatement(node: this);
    }
}

#endregion

#region Pattern Matching

/// <summary>
/// Base entity for patterns used in when/match statements for structural matching.
/// Patterns define how to match and destructure values during pattern matching operations.
/// </summary>
/// <param name="Location">Source location information for error reporting</param>
/// <remarks>
/// Pattern types support various matching scenarios:
/// <list type="bullet">
/// <item>Value matching: exact literal comparison</item>
/// <item>Type matching: structural type checking with optional binding</item>
/// <item>Variable binding: capturing matched values for use in action</item>
/// <item>Wildcard matching: accepting any value without binding</item>
/// </list>
/// </remarks>
public abstract record Pattern(SourceLocation Location);

/// <summary>
/// Pattern that matches exact literal values like numbers, texts, or booleans.
/// Used for precise value comparison in pattern matching constructs.
/// </summary>
/// <param name="Value">The exact value to match against (42, "hello", true, etc.)</param>
/// <param name="LiteralType">Token type for typed literal suffixes (e.g., S32Literal for 1_s32)</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples: when x { 42 => ..., "hello" => ..., true => ... }
/// </remarks>
public record LiteralPattern(object Value, TokenType LiteralType, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern that binds a matched value to a variable name for use in the action.
/// Creates a new variable in the action scope containing the matched value.
/// </summary>
/// <param name="Name">Variable name to bind the matched value to</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Example: when someValue { x => show(x) } binds someValue to x.
/// </remarks>
public record IdentifierPattern(string Name, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern that matches values of a specific type, optionally binding to a variable.
/// Performs runtime type checking and optional destructuring of typed values.
/// </summary>
/// <param name="Type">Type expression specifying the type to match</param>
/// <param name="VariableName">Optional variable name to bind the typed value to</param>
/// <param name="Location">Source location information</param>
/// <param name="Bindings">Optional list of bindings for destructuring (e.g., CIRCLE (x, y) or CIRCLE ((x, y), radius))</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>when obj { is Text => ... } matches any text</item>
/// <item>when obj { is Point p => ... } matches Point and binds to p</item>
/// <item>when obj { is Message.TEXT content => ... } matches variant case with binding</item>
/// <item>when obj { is CIRCLE (x, y) => ... } matches variant case with destructuring</item>
/// <item>when obj { is CIRCLE ((x, y), radius) => ... } matches with nested destructuring</item>
/// </list>
/// </remarks>
public record TypePattern(
    TypeExpression Type,
    string? VariableName,
    List<DestructuringBinding>? Bindings,
    SourceLocation Location) : Pattern(Location: Location)
{
    /// <summary>The type the analysis gave the name the pattern binds (<see cref="VariableName"/>). In a routine written
    /// for any type it is the arm's own type, and a copy of the routine binds the name as that type.</summary>
    public TypeModel.Types.TypeSymbol? BoundType { get; set; }
}

/// <summary>
/// A buildtime type-splice pattern: <c>is ${m.type} x</c> inside an <c>expand m in branchof(T)</c>.
/// The concrete arm type is unknown until monomorphization, where this is replaced by a
/// <see cref="TypePattern"/> bound to the current arm's type. <see cref="VariableName"/> is null
/// for a payload-less arm (<c>is ${m.type} =></c>).
/// </summary>
public record SpliceTypePattern(string HandleName, string? VariableName, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern that matches when a value is NOT a specific type.
/// Used for negated type checking in when clauses: when value { isnot Text => ... }
/// </summary>
/// <param name="Type">The type to check against (negated -> matches if NOT this type)</param>
/// <param name="Location">Source location information</param>
public record NegatedTypePattern(TypeExpression Type, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern that matches any value without binding it to a variable.
/// Used as a catch-all pattern, typically in the final clause of pattern matching.
/// </summary>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>when value { _ => print("default case") }</item>
/// <item>Often used for exhaustive pattern matching</item>
/// </list>
/// </remarks>
public record WildcardPattern(SourceLocation Location) : Pattern(Location: Location);

/// <summary>
/// Expression pattern for when statements with guard conditions.
/// Used in standalone when blocks: when { x > 10 => ..., _ => ... }
/// </summary>
/// <param name="Expression">The boolean expression that acts as a guard condition</param>
/// <param name="Location">Source location information</param>
public record ExpressionPattern(Expression Expression, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern for comparison-based matching in when clauses.
/// Compares the when subject against a value using the specified operator.
/// </summary>
/// <param name="Operator">The comparison operator (==, !=, &lt;, &gt;, &lt;=, &gt;=)</param>
/// <param name="Value">The expression to compare the when subject against</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>== 42 => ... (value equality for literals)</item>
/// <item>!= 0 => ... (value inequality)</item>
/// <item>&lt; 0 => ... (numeric comparison)</item>
/// <item>&gt;= 65 => ... (numeric comparison)</item>
/// <item>== true => ... (boolean matching)</item>
/// </list>
/// </remarks>
public record ComparisonPattern(TokenType Operator, Expression Value, SourceLocation Location)
    : Pattern(Location: Location)
{
    /// <summary>The values after the first in <c>== 4, 6, 9, 11 =></c>: the arm matches a subject equal to any of
    /// them. Only <c>==</c> takes more than one.</summary>
    public List<Expression> MoreValues { get; init; } = [];

    /// <summary>Every value the arm compares against, the first one included.</summary>
    public IEnumerable<Expression> AllValues => MoreValues.Prepend(element: Value);
}

/// <summary>
/// Pattern for matching variant cases with optional destructuring.
/// Supports both qualified (Variant.CASE) and unqualified (CASE) syntax.
/// </summary>
/// <param name="VariantType">Optional type qualifier (e.g., "Message" in Message.TEXT)</param>
/// <param name="CaseName">The variant case name (e.g., "TEXT", "NUMBER")</param>
/// <param name="Bindings">Optional member variable bindings for destructuring the case data</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>is TEXT content => ... (unqualified, binds data to 'content')</item>
/// <item>is Message.TEXT content => ... (qualified, explicit type)</item>
/// <item>is CIRCLE (center, radius) => ... (destructuring)</item>
/// <item>is Shape.RECTANGLE (top_left: corner, size: s) => ... (aliased destructuring)</item>
/// </list>
/// </remarks>
public record VariantPattern(
    string? VariantType,
    string CaseName,
    List<DestructuringBinding>? Bindings,
    SourceLocation Location) : Pattern(Location: Location);

/// <summary>
/// Represents a single binding in destructuring patterns.
/// Supports both direct member-variable-name binding and aliased binding.
/// </summary>
/// <param name="MemberVariableName">The member variable name to extract (null for positional binding)</param>
/// <param name="BindingName">The variable name to bind the value to</param>
/// <param name="NestedPattern">Optional nested pattern for deep destructuring</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>(center, radius) - member variable name matches binding name</item>
/// <item>(center: c, radius: r) - explicit alias</item>
/// <item>((x, y), radius) - nested destructuring</item>
/// </list>
/// </remarks>
public record DestructuringBinding(
    string? MemberVariableName,
    string? BindingName,
    Pattern? NestedPattern,
    SourceLocation Location);

/// <summary>
/// Pattern that adds a guard condition to another pattern.
/// Matches when both the inner pattern matches and the guard evaluates to true.
/// </summary>
/// <param name="InnerPattern">The pattern to match first</param>
/// <param name="Guard">Boolean expression that must be true for the pattern to match</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>is s32 n where n > 0 => ... (type with guard)</item>
/// <item>is NetworkError e where e.code == 404 => ... (error type with guard)</item>
/// </list>
/// </remarks>
public record GuardPattern(Pattern InnerPattern, Expression Guard, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern for matching the None/absent value in Optional or Check types.
/// </summary>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>is None => ... (matches Optional.None)</item>
/// </list>
/// </remarks>
public record NonePattern(SourceLocation Location) : Pattern(Location: Location);

/// <summary>
/// Pattern for matching Crashable errors in Check types.
/// Optionally binds the error to a variable for inspection.
/// </summary>
/// <param name="ErrorType">Optional specific error type to match (null matches any Crashable)</param>
/// <param name="VariableName">Optional variable name to bind the error to</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>is Crashable e => ... (matches any error)</item>
/// <item>is FileNotFoundError e => ... (matches specific error type)</item>
/// <item>is Crashable => ... (matches error without binding)</item>
/// </list>
/// </remarks>
public record CrashablePattern(
    TypeExpression? ErrorType,
    string? VariableName,
    SourceLocation Location) : Pattern(Location: Location);

/// <summary>
/// Else pattern that matches any remaining value and optionally binds it.
/// Must be the last pattern in a when statement.
/// </summary>
/// <param name="VariableName">Optional variable name to bind the matched value to</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>else => ... (catch-all without binding)</item>
/// <item>else user => ... (catch-all with binding)</item>
/// </list>
/// </remarks>
public record ElsePattern(string? VariableName, SourceLocation Location)
    : Pattern(Location: Location)
{
    /// <summary>
    /// Set by semantic analysis when the subject is a <c>Check</c> carrier and every
    /// earlier arm already covers the value, so the only case left is the
    /// caught error. The binding then holds that error (typed <c>Crashable</c>), exactly like
    /// <c>is Crashable e</c>, and lowering treats the clause as that arm.
    /// </summary>
    public bool BindsCarrierError { get; set; }

    /// <summary>
    /// Set by semantic analysis on an <c>else as name</c> arm: the one type left after the earlier arms, which the name
    /// has (the value of a <c>Optional</c>, a variant's remaining member type, or the subject's own type when nothing was
    /// taken out). Lowering binds the name to that part of the subject.
    /// </summary>
    public TypeModel.Types.TypeSymbol? RemainingType { get; set; }

    /// <summary>
    /// Set by the builder on the value arm of a <c>Check</c> carrier whose payload cannot be shared
    /// (an entity): the binding takes the payload and the carrier forgets it (its tag cleared), so only the
    /// binding tears it down.
    /// </summary>
    public bool MovesPayloadOut { get; init; }
}

/// <summary>
/// Pattern for destructuring records and similar types.
/// Used in var bindings and pattern matching for extracting member variables.
/// </summary>
/// <param name="Bindings">List of member variable bindings to extract</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>var (center, radius) = circle</item>
/// <item>var (x, y) = point</item>
/// <item>var ((x, y), radius) = circle (nested)</item>
/// </list>
/// </remarks>
public record DestructuringPattern(List<DestructuringBinding> Bindings, SourceLocation Location)
    : Pattern(Location: Location);

/// <summary>
/// Pattern for type checking with simultaneous destructuring.
/// Used in is expressions like: value is Point (x, y)
/// </summary>
/// <param name="Type">The type to check and destructure</param>
/// <param name="Bindings">List of member variable bindings to extract from the matched value</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Examples:
/// <list type="bullet">
/// <item>value is Point (x, y) - positional, member variable names match binding names</item>
/// <item>value is Point (x: a, y: b) - named, member variable 'x' binds to 'a', 'y' binds to 'b'</item>
/// <item>value is Line ((x: x1, y: y1), (x: x2, y: y2)) - nested destructuring</item>
/// <item>value is Rectangle (topLeft, _) - partial destructuring with wildcard</item>
/// </list>
/// Destructuring is only allowed when ALL member variables of the type are public.
/// </remarks>
/// <summary>What a pattern leaves to chance.</summary>
public static class PatternFacts
{
    /// <summary>
    /// Whether a pattern can fail on a value of the type it names: a guard (<c>is T as t and …</c>), or a type pattern
    /// that tests one of its member variables (<c>is Monster(hp: 0)</c>, <c>is Chest(item: is Weapon as w)</c>).
    /// Such an arm neither covers its type for exhaustiveness nor repeats another arm of the same type.
    /// </summary>
    public static bool IsConditional(Pattern pattern)
    {
        return pattern switch
        {
            GuardPattern => true,
            TypePattern { Bindings: { } bindings } => bindings.Any(predicate: TestsMember),
            TypeDestructuringPattern td => td.Bindings.Any(predicate: TestsMember),
            _ => false
        };
    }

    private static bool TestsMember(DestructuringBinding binding)
    {
        return binding.NestedPattern switch
        {
            null => false,
            DestructuringPattern nested => nested.Bindings.Any(predicate: TestsMember),
            _ => true
        };
    }
}

public record TypeDestructuringPattern(
    TypeExpression Type,
    List<DestructuringBinding> Bindings,
    SourceLocation Location) : Pattern(Location: Location);

#endregion

#region Unsafe Statements

/// <summary>
/// Statement representing a danger block that disables safety checks.
/// Allows access to unsafe memory operations and bypasses normal language restrictions.
/// </summary>
/// <param name="Body">Block statement containing the unsafe operations</param>
/// <param name="Location">Source location information</param>
/// <remarks>
/// Danger blocks enable low-level memory operations:
/// <list type="bullet">
/// <item>Raw memory access with read_as! and write_as!</item>
/// <item>Volatile operations for memory-mapped I/O</item>
/// <item>Type punning and pointer arithmetic</item>
/// <item>Forced object invalidation</item>
/// <item>Bypassing bounds checking and null checks</item>
/// </list>
/// Should be used sparingly and with extreme caution.
/// </remarks>
public record DangerStatement(BlockStatement Body, SourceLocation Location)
    : Statement(Location: Location)
{
    /// <summary>
    /// True for a danger block the builder wrote (the routines that build and run a Work recipe). It is
    /// allowed in Mielia, where a written danger block is not.
    /// </summary>
    public bool IsBuilderWritten { get; init; }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitDangerStatement(node: this);
    }
}

#endregion

/// <summary>
/// Identifies which control-flow site was transformed into a <see cref="VariantReturnStatement"/>.
/// </summary>
public enum VariantSiteKind
{
    /// <summary>Transformed from a <see cref="ThrowStatement"/>.</summary>
    FromThrow,

    /// <summary>Transformed from an <c>absent</c> (no longer written).</summary>
    FromAbsent,

    /// <summary>Transformed from a <see cref="ReturnStatement"/>.</summary>
    FromReturn,

    /// <summary>
    /// <c>Value</c> is already a variant carrier of the right type (rewritten by
    /// <see cref="Builder.Instantiation.ErrorHandlingVariantPass"/> when the original wrapper body
    /// tail-returned a call to a failable routine, e.g. <c>return F!(x)</c> -> <c>return try_F(x)</c>).
    /// Codegen returns <c>Value</c> directly without wrapping it in Some/Ok/Found.
    /// </summary>
    FromVariantPassthrough
}

/// <summary>
/// Synthesized return statement inserted into error-handling variant bodies by
/// <see cref="ErrorHandlingVariantPass"/>.
/// Replaces <see cref="ThrowStatement"/> and
/// <see cref="ReturnStatement"/> so that codegen can emit carrier construction via
/// <c>EmitVariantReturn</c> without relying on mutable flags.
/// </summary>
/// <param name="VariantKind">Which variant body this belongs to (Try, TryBool, Check).</param>
/// <param name="SiteKind">Which original statement was replaced.</param>
/// <param name="Value">Original expression (error for FromThrow, value for FromReturn; null for FromAbsent).</param>
/// <param name="Location">Source location for diagnostics.</param>
public record VariantReturnStatement(
    ErrorHandlingVariantKind VariantKind,
    VariantSiteKind SiteKind,
    Expression? Value,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <inheritdoc/>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitVariantReturnStatement(node: this);
    }
}

/// <summary>
/// Represents a scoped resource management block (using expr as name).
/// Resource lifetime is tied to the indented body; cleanup occurs at block exit.
/// </summary>
/// <remarks>
/// <para>Syntax: <c>using open("file.txt") as file</c></para>
/// <para>The resource expression must return an object that implements a disposable/closeable protocol.
/// Access to an entity is not a resource: it is opened with <see cref="AccessStatement"/>.</para>
/// <para>Example:</para>
/// <code>
/// using open("file.txt") as file
///   var content = file.read_all()
///   process(content)
///   # file is automatically closed at block exit
/// </code>
/// </remarks>
public record UsingStatement(
    Expression Resource,
    string Name,
    Statement Body,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The names of <c>using r as (a, b)</c>, one per item of the tuple the scope binds, which then goes by
    /// the hidden <see cref="Name"/>. Null for <c>using r as x</c>.</summary>
    public List<string>? Parts { get; init; }

    /// <summary>The names the body sees: the parts of a tuple binding, or the one name.</summary>
    public string BoundText => Parts == null ? Name : "(" + string.Join(separator: ", ", values: Parts) + ")";

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitUsingStatement(node: this);
    }
}

/// <summary>
/// One target of a <c>viewing</c> / <c>modifying</c> block: whether the block writes through it, what it opens, and
/// the name its token goes by inside the block.
/// </summary>
/// <param name="IsWrite">True under <c>modifying</c>, false under <c>viewing</c>.</param>
/// <param name="Target">What the block opens: a <c>Guarded</c>, an access token, or an entity.</param>
/// <param name="Name">The name of the token inside the block: the one after <c>as</c>, else the target's own name.</param>
/// <param name="HasAlias">Whether the target was written with <c>as</c>.</param>
/// <param name="Location">Source location of the target.</param>
public sealed record AccessTarget(bool IsWrite, Expression Target, string Name, bool HasAlias, SourceLocation Location)
{
    /// <summary>For a target the block enters (a <c>Guarded</c>, a <c>FileStorage</c>, any type with the pair), the
    /// analyzed call that enters it, <c>t.view_enter()</c> / <c>t.modify_enter()</c>, or <c>try t.view_enter()</c> in a
    /// <c>try</c> block. Null for a token or an entity, which the builder only checks to differ from the others.</summary>
    public Expression? Enter { get; set; }

    /// <summary>The analyzed call that gives the entered target up, <c>t.view_exit()</c> / <c>t.modify_exit()</c>, run
    /// on every way out of the block (in a <c>try</c> block only when it was entered). Null when <see cref="Enter"/>
    /// is.</summary>
    public Expression? Exit { get; set; }

    /// <summary>The variable the target is held in for the block when it is a value made there (a call), so it is
    /// made once and entered and given up as one: <see cref="Enter"/> and <see cref="Exit"/> call it on this name. Null
    /// when the target is a name or a member path, which they call directly.</summary>
    public string? Hidden { get; set; }
}

/// <summary>
/// A block that opens access for its body: <c>viewing rates, modifying payer, payee</c>. A verb applies to the targets
/// after it until another verb comes, and a target without <c>as</c> keeps its own name as its token. A target with an
/// enter / exit pair is entered in the order written (<c>view_enter()</c> / <c>modify_enter()</c>, whose token the name
/// is) and given up in the opposite order on every way out of the body (<c>view_exit()</c> / <c>modify_exit()</c>), so
/// <c>modifying a, b</c> is <c>modifying a</c> with <c>modifying b</c> inside. With <see cref="IsTry"/>
/// (<c>try modifying seats as s</c>) each name is a <c>Optional</c> of its token, present when the target was entered.
/// </summary>
/// <param name="Targets">The targets, in source order.</param>
/// <param name="Body">The block body, where each target's name is its token.</param>
/// <param name="IsTry">Whether the block enters with <c>try</c>, its names <c>Optional</c>s of the tokens.</param>
/// <param name="Location">Source location of the block.</param>
public record AccessStatement(
    List<AccessTarget> Targets,
    Statement Body,
    bool IsTry,
    SourceLocation Location) : Statement(Location: Location)
{
    /// <summary>The block's verbs and targets as written (<c>viewing rates, modifying payer, payee</c>), for
    /// messages.</summary>
    public string Text
    {
        get
        {
            var parts = new List<string>();
            bool? verb = null;
            foreach (AccessTarget target in Targets)
            {
                string shown = target.HasAlias ? $"{AccessTargetText(target: target)} as {target.Name}" : target.Name;
                parts.Add(item: verb == target.IsWrite ? shown : $"{(target.IsWrite ? "modifying" : "viewing")} {shown}");
                verb = target.IsWrite;
            }

            return (IsTry ? "try " : "") + string.Join(separator: ", ", values: parts);
        }
    }

    private static string AccessTargetText(AccessTarget target)
    {
        return target.Target switch
        {
            IdentifierExpression id => id.Name,
            MemberExpression { Object: IdentifierExpression o, MemberName: var m } => $"{o.Name}.{m}",
            _ => "..."
        };
    }

    /// <summary>Accepts a visitor for AST traversal and transformation</summary>
    public override T Accept<T>(ISyntaxTreeVisitor<T> visitor)
    {
        return visitor.VisitAccessStatement(node: this);
    }
}
