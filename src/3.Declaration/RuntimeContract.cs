using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Builder.Declaration;

/// <summary>
/// Central inventory of the plain (non-<c>$</c>) stdlib routine names, stdlib type names, and native
/// runtime symbols that the builder references by hard-coded string literal. This is the "gather in
/// one place" step of the builder↔stdlib name-contract work
///
/// <para><b>Why this exists.</b> Renaming a stdlib routine (e.g. the <c>extract</c>/<c>inject</c> →
/// <c>peek</c>/<c>poke</c> rename, commit 1480acd) silently miscompiles: the builder looks routines
/// up by literal (<c>LookupMemberRoutine(type, "peek")</c>) and sometimes changes teardown/codegen behavior
/// by matching a callee/type NAME. A rename compiles clean and breaks at runtime. Funnelling every
/// such literal through this one file makes the coupling visible and gives a single place to add the
/// <c>validate-stdlib</c> resolution check (Design 1 step 2, not yet wired).</para>
///
/// <para><b>Scope / non-goals (this step).</b> This file only <i>collects</i> the names as named
/// constants and grouped sets whose values are byte-identical to the current literals — no behavior
/// change. The call sites listed in each member's <c>&lt;remarks&gt;</c> still hold their own copies;
/// migrating them to reference these constants (and adding the resolution check) is the follow-up.
/// The <c>$</c>-wired routine names are intentionally NOT here — they already have a single source of
/// truth in <see cref="WiredRoutineCatalog"/>. The two marker-protocol verbs <c>refer</c>/<c>control</c>
/// and the iteration the <c>try</c> variant of <c>emit</c> are builder-generated and appear as literals at lowering sites,
/// so they are cross-referenced here for completeness (their catalog entry, where one exists, stays
/// canonical).</para>
/// </summary>
public static class RuntimeContract
{
    // =====================================================================================
    // B-TIER — plain stdlib routine names looked up / property-matched by literal.
    // These are the rename-sensitive contract: an author renaming any of these must update
    // the builder, and (once step 2 lands) validate-stdlib will fail loudly if they don't.
    // =====================================================================================

    /// <summary>Raw-pointer / entity-escape surface on <c>Hijacked[T]</c> and bare entities.</summary>
    /// <remarks>Sites: WrapperForwardingPass (LookupMemberRoutine/MemberName), PatternLoweringPass,
    /// WiredRoutinePass, LlvmEmitter.Expressions.Calls.</remarks>
    public static class RawPointer
    {
        /// <summary><c>Hijacked[T].peek()</c> — non-destructive read (<c>*ptr</c>).</summary>
        public const string Peek = "peek";

        /// <summary><c>Hijacked[T].poke(value:)</c> — store through the pointer.</summary>
        public const string Poke = "poke";

        /// <summary><c>Hijacked[T].as_entity()</c> — reinterpret the pointee as an owned entity (borrow view).</summary>
        public const string AsEntity = "as_entity";

        /// <summary><c>Hijacked[T].is_hollow()</c>: whether the pointer holds address zero.</summary>
        public const string IsHollow = "is_hollow";

        /// <summary>Entity deallocation primitive.</summary>
        public const string Invalidate = "invalidate";

        /// <summary>Raw-pointer escape hatch that yields a <c>Hijacked[T]</c> (intercepted in codegen).</summary>
        public const string Hijack = "hijack";

        /// <summary><c>Hijacked[T].referent()</c>: the value the pointer refers to, the inverse of <c>hijack</c>.</summary>
        public const string Referent = "referent";
    }

    /// <summary>Reference-counting controller surface (<c>RetainManager[T]</c> and the RC wrappers).</summary>
    /// <remarks>The controllers' count primitives are the canonical vocabulary <c>hold</c>/<c>unhold</c>
    /// (strong ±1) and <c>observe</c>/<c>unobserve</c> (weak ±1) — plain stdlib memberRoutine names, called only
    /// from wrapper <c>.rvr</c> bodies, so they need no constants here.</remarks>
    public static class RefCount
    {
        /// <summary><c>RetainManager[T].raw_data()</c> — read the controlled payload.</summary>
        public const string RawData = "raw_data";

        /// <summary>The UNIFIED RC copy verb: a same-strength co-owner mint on any RC wrapper handle
        /// (Retained/Tracked/Guarded/Witnessed/Roamed) — strong→strong, weak→weak, biased→biased. This is the
        /// user-facing `.share()` and the verb codegen/lowering inserts implicitly for RC copy sites.</summary>
        public const string Share = "share";
    }

    /// <summary>Container shape use (the IterGuard), Mielia only: while a `for` loop over a shared entity or a
    /// call on one of its elements runs, its shape (element count and positions) must stay as it is. The
    /// counter lives on the entity's `Roamed` controller, so every name of the entity sees it. The builder
    /// brackets a use with <see cref="Begin"/>/<see cref="End"/> on the handle, and puts <see cref="RequireFree"/>
    /// before every `@reshaping` call through a handle, which crashes with ReshapingWhileInUseError while a use
    /// is open. Revare rejects the same changes at build time and pays nothing.</summary>
    /// <remarks>Site: Mielia's ShapeUseLoweringPass.</remarks>
    public static class ShapeUse
    {
        /// <summary>Opens one more use of the container's shape.</summary>
        public const string Begin = "begin_shape_use";

        /// <summary>Closes one use opened by <see cref="Begin"/>.</summary>
        public const string End = "end_shape_use";

        /// <summary>Crashes while a use is open; injected at the start of `@reshaping` routines.</summary>
        public const string RequireFree = "require_shape_free";

        /// <summary>The checked form of <c>control()</c>: the held entity, or a crash while a use is open. Put on the
        /// receiver of a `@reshaping` call that no statement-level <see cref="RequireFree"/> can name.</summary>
        public const string ControlToReshape = "control_to_reshape";
    }

    /// <summary>The channel routines that hand a value to whatever job receives it: a handle sent through them
    /// reaches another job as surely as a job's argument does.</summary>
    /// <remarks>Site: RoamedSpawnPromotionLoweringPass (promotes a <c>Roamed</c> item before the send).</remarks>
    public static class ChannelSend
    {
        /// <summary>The sending end of a channel.</summary>
        public const string Transmitter = "Transmitter";

        /// <summary>Sends an item, waiting for room.</summary>
        public const string Transmit = "transmit";

        /// <summary>Sends an item when there is room.</summary>
        public const string TransmitIfRoom = "transmit_if_room";
    }

    /// <summary>The hidden storage of module-level <c>global</c>s: every global is a field of one
    /// synthesized entity held behind one <c>Roamed</c> singleton, so the per-statement access-lock
    /// brackets serialize concurrent changes and atomic-width fields get a lock-free fast path.</summary>
    /// <remarks>Sites: Mielia's ModuleGlobalsSynthesisPass (builds both) and GlobalEntityRewritePass
    /// (rewrites global reads and writes onto the singleton), RoamedLockBracketLoweringPass (the atomic
    /// fast path keys on the entity).</remarks>
    public static class ModuleGlobals
    {
        /// <summary>The synthesized entity holding every global as a field.</summary>
        public const string EntityName = "__ModuleGlobals";

        /// <summary>The hidden singleton holding the one <see cref="EntityName"/> instance.</summary>
        public const string SingletonName = "__globals__";
    }

    /// <summary>The routines the builder writes for a Mielia program's own annotations (<c>@Memoize</c> on a routine
    /// whose annotation record has an <c>around</c>): the routine keeps its name and calls <c>around</c>, its body
    /// moves to a routine of its own, and a third one runs that body and keeps the result in an <c>Unknown</c>.</summary>
    /// <remarks>Sites: Mielia's AnnotationSynthesisPass (writes them) and ReflectionTablePass (leaves them out of
    /// ObjectHacker's routine tables).</remarks>
    public static class ProgramAnnotation
    {
        /// <summary>The protocol an annotation record obeys.</summary>
        public const string Protocol = "Annotation";

        /// <summary>The routine an annotation runs once when the program starts.</summary>
        public const string Apply = "apply";

        /// <summary>The routine an annotation runs around every call of the routine it is on.</summary>
        public const string Around = "around";

        /// <summary>What the routine holding the moved body adds to the routine's name.</summary>
        public const string BodySuffix = "__around_body";

        /// <summary>What the routine keeping the body's result in an <c>Unknown</c> adds to the routine's name.</summary>
        public const string UnknownSuffix = "__around_unknown";

        /// <summary>Whether a routine is one the builder wrote for an annotation's <c>around</c>.</summary>
        public static bool IsWritten(string name)
        {
            return name.EndsWith(value: BodySuffix, comparisonType: StringComparison.Ordinal) ||
                   name.EndsWith(value: UnknownSuffix, comparisonType: StringComparison.Ordinal);
        }
    }

    /// <summary><c>Roamed[T]</c> memberRoutines that the lowering passes and the emitter insert
    /// without a surface AST call.</summary>
    /// <remarks>Sites: the Roamed lowering passes (promote at spawn boundary, lock_enter/lock_exit around
    /// direct field access, raw_inner for display-transparency projection) — keep them bound to these constants,
    /// never bare literals.</remarks>
    public static class RoamedMemberRoutine
    {
        /// <summary>Spawn-boundary promotion of a single-thread handle to a shareable one.</summary>
        public const string Promote = "promote";

        /// <summary>Promotion of a handle stored into an entity that has escaped (the holder's header is the argument).</summary>
        public const string PromoteInto = "promote_into";

        /// <summary>The address of the handle's header, the holder argument of <see cref="PromoteInto"/>.</summary>
        public const string ControllerAddress = "controller_address";

        /// <summary>Acquire the roam lock before a direct member-variable read.</summary>
        public const string LockEnter = "lock_enter";

        /// <summary>The lock entry of a debug build: <see cref="LockEnter"/>, then the sharing check (an escaped entity may
        /// hold only escaped handles).</summary>
        public const string LockEnterChecked = "lock_enter_checked";

        /// <summary>The lock entry a build takes: the checked one in a build that checks the sharing invariant.</summary>
        /// <param name="sharingCheck">Whether the build checks the sharing invariant.</param>
        public static string LockEnterFor(bool sharingCheck)
        {
            return sharingCheck ? LockEnterChecked : LockEnter;
        }

        /// <summary>Release the roam lock after a direct member-variable read.</summary>
        public const string LockExit = "lock_exit";

        /// <summary>Project the Roamed handle to the bare inner entity pointer.</summary>
        public const string RawInner = "raw_inner";

        /// <summary>Take the entity out of its only handle, ending the handle (a creator returning a handle).</summary>
        public const string ReleaseInner = "release_inner";

        /// <summary>Whether the handle holds nothing: Mielia's <c>x is None</c> on an optional entity reference.</summary>
        public const string IsHollow = "is_hollow";

        /// <summary>`==` between two handles either of which may hold nothing (a hollow handle), the call `==` on two
        /// handles becomes.</summary>
        public const string HandleEq = "handle_eq";

        /// <summary>`!=` between two handles either of which may hold nothing.</summary>
        public const string HandleNe = "handle_ne";

        /// <summary>The text of a handle that may hold nothing (a hollow handle): `none`, or the entity's `represent`. The
        /// call a display of a handle (`f"{e.next}"`, a member variable in the builder's `represent`) becomes.</summary>
        public const string HandleRepresent = "handle_represent";

        /// <summary>The debug text of a handle that may hold nothing: `none`, or the entity's `diagnose`.</summary>
        public const string HandleDiagnose = "handle_diagnose";

        /// <summary>Make the entity keep another one alive (an emitter adapter keeping the collection it walks), the
        /// builder's call right after a Mielia program makes an adapter.</summary>
        public const string Keep = "keep";

        /// <summary>The standard library's mark on an entity that guards itself (a mailbox over a channel): its member
        /// variables are set once when it is made and what they hold does its own locking, so a call on its handle
        /// takes no access lock. A call that waits inside (taking from an empty mailbox) would otherwise hold the
        /// lock the other side needs to add.</summary>
        public const string SelfLockingAnnotation = "self_locking";
    }

    /// <summary>The two ORTHOGONAL duplication verbs. <c>assign</c> (Assignable) = the implicit shallow
    /// bind/share verb that <see cref="Builder.Lowering.Passes.RecordCopyLoweringPass"/> INJECTS at
    /// every implicit-copy site (<c>b = a</c>, non-<c>steal</c> arg, return) — a bitwise dup for value
    /// records, a refcount++ share for managed leaves. <c>duplicate</c> (Copyable) = the explicit DEEP copy
    /// (<c>a.duplicate()</c>). For a refcounted (RC/BRC/ARC) type the two coincide (deep-clone collapses to
    /// share). Only <c>assign</c> is injected, so it alone is the identity-copy primitive the copy pass must
    /// not re-inject into (self-recursion guard).</summary>
    public static class Duplication
    {
        /// <summary>Implicit shallow bind/share (Assignable) — the verb injected at copy sites.</summary>
        public const string Share = "share";

        /// <summary>Explicit deep copy (Copyable).</summary>
        public const string Duplicate = "duplicate";
    }

    /// <summary>The System routines a capturing lambda's value is built and read with (System/Memory/Closure.rvr).
    /// LambdaLiftingPass writes the calls (see <see cref="Builder.Lowering.Passes.ClosurePlumbing"/>): the payload is
    /// a counted entity whose data is a slot table, and the lambda's hook routines end its captures.</summary>
    public static class Closure
    {
        /// <summary><c>closure_new(slots:)</c>: allocates the slot table.</summary>
        public const string New = "closure_new";

        /// <summary><c>closure_put[T](bound:, slot:, value:)</c>: copies a captured value into its cell.</summary>
        public const string Put = "closure_put";

        /// <summary><c>closure_seal(table:, drop_hook:)</c>: the payload of a lambda the collector need not trace.</summary>
        public const string Seal = "closure_seal";

        /// <summary><c>closure_seal_traced(table:, drop_hook:, trace_hook:, free_hook:)</c>: the payload of a lambda
        /// whose captures may reach a shared entity or another routine value.</summary>
        public const string SealTraced = "closure_seal_traced";

        /// <summary><c>closure_get[T](bound:, slot:)</c>: a copy of a captured value.</summary>
        public const string Get = "closure_get";

        /// <summary><c>closure_get_bound[T](bound:, slot:)</c>: a token or entity the lambda is bound to, as it is.</summary>
        public const string GetBound = "closure_get_bound";

        /// <summary><c>closure_drop[T](table:, slot:)</c>: ends a captured value (the drop hook).</summary>
        public const string Drop = "closure_drop";

        /// <summary><c>closure_trace[T](table:, slot:)</c>: reports a captured value's handles (the trace hook).</summary>
        public const string Trace = "closure_trace";

        /// <summary><c>closure_reap[T](table:, slot:)</c>: ends a captured value except its handles (the free hook).</summary>
        public const string Reap = "closure_reap";

        /// <summary><c>closure_end(table:, slots:)</c>: frees the cells and the table.</summary>
        public const string End = "closure_end";
    }

    /// <summary>The kind a buildtime type switch tests (<c>when T</c> / <c>is DerivedDisplay</c>) for a record or entity
    /// whose <c>represent</c> is the one the builder derives (see <see cref="TypeRegistry.DisplaysByDerive"/>).</summary>
    public const string DerivedDisplayKind = "DerivedDisplay";

    /// <summary>The auto-derived display routines emitted for every type.</summary>
    public static class Display
    {
        /// <summary>User-facing textual form (simple type name).</summary>
        public const string Represent = "represent";

        /// <summary>Diagnostic textual form (module-qualified, all fields).</summary>
        public const string Diagnose = "diagnose";
    }

    /// <summary>The universal derive that turns any value into a <c>SerialValue</c> — every value has one so
    /// a composite walk can call <c>me.field.serialize()</c> unconditionally.</summary>
    /// <remarks>Sites: AutoWiredRegistrationPass (registration), WiredRoutinePass (body synthesis),
    /// RoutineReachabilityPass (seed). Body is aggregate field-walk or scalar box.</remarks>
    public const string Serialize = "serialize";

    /// <summary>The teardown member routine every entity has: what scope exit and a last strong release run.</summary>
    public const string Destroy = "destruct";

    /// <summary>The all-zero value <c>T.hollow()</c> every type has (System, bodyless, builder-made).</summary>
    public const string Hollow = "hollow";

    /// <summary>The intrinsic that reads a value's bits as another type (<c>LLVM::reinterpret_bits[From, To]</c>).</summary>
    public const string ReinterpretBits = "reinterpret_bits";

    /// <summary>The address record (<c>@llvm("ptr")</c>, C's <c>void*</c>): what native code takes and gives back as an
    /// untyped pointer, and what a routine is handed to native code as.</summary>
    public const string Addr = "Addr";

    /// <summary>The C strings Revare makes and the C string pointers they go in place of. A <c>CStr</c>
    /// argument to a <c>CStrView</c> parameter becomes <c>arg.view()</c>, and <c>steal arg</c> becomes
    /// <c>arg.leak()</c> (memory handed to C for good). The same holds for <c>CWStr</c> and <c>CWStrView</c>.</summary>
    public static class CString
    {
        /// <summary>Each C string type with the pointer type it goes in place of.</summary>
        public static readonly IReadOnlyDictionary<string, string> ViewOf = new Dictionary<string, string>
        {
            ["CStr"] = "CStrView",
            ["CWStr"] = "CWStrView"
        };

        /// <summary>The routine that gives C the pointer while the C string lives on.</summary>
        public const string View = "view";

        /// <summary>The routine that gives C the pointer and memory it keeps.</summary>
        public const string Leak = "leak";
    }

    /// <summary>The container routine that puts a value in an element place and gives back the one that was there
    /// (<c>steal xs[i] as old inject fresh</c>).</summary>
    public const string Exchange = "exchange";

    /// <summary>The value carrier that says only whether a value is there (<c>T?</c>).</summary>
    public const string OptionalCarrier = "Optional";

    /// <summary>
    /// The builder's name of a link written without <c>?</c> (<c>target: @Enemy</c> in a member variable, a collection's
    /// element, a global): <c>Linked[Modifying[Enemy]]</c>. It is laid out and read as the <c>Optional</c> of its token
    /// (its routines are the <c>Optional</c> ones), and it is a type of its own so that a possibly empty value never goes
    /// in (<c>List[@Enemy]</c> and <c>List[@Enemy?]</c> differ). A program spells it <c>@Enemy</c>.
    /// </summary>
    public const string RequiredLink = "Linked";

    /// <summary>The value carrier that gives one value or the reason it is absent (the error).</summary>
    public const string CheckCarrier = "Check";

    /// <summary>Whether <paramref name="bareName"/> names one of the two value carriers, <c>Optional</c> (a value is
    /// there or not) and <c>Check</c> (one value or the reason it is absent).</summary>
    public static bool IsValueCarrier(string? bareName)
    {
        return bareName is OptionalCarrier or CheckCarrier;
    }

    /// <summary>Carrier record field names on <c>Optional[T]</c>/<c>Check[T]</c>.</summary>
    /// <remarks>Sites: ExpressionLoweringPass (tuple synthesis), PatternLoweringPass, ErrorHandlingVariantPass,
    /// LlvmEmitter.Statements (field lookup).</remarks>
    public static class Carrier
    {
        /// <summary>Presence flag field (<c>true</c> = value present / not-absent).</summary>
        public const string PresentField = "present";

        /// <summary>Wrapped-value field.</summary>
        public const string ValueField = "value";

        /// <summary>Tag field of a <c>Check[T]</c> carrier: the payload type's <c>type_id</c>.</summary>
        public const string TypeIdField = "type_id";

        /// <summary>Payload byte-buffer field of a <c>Check[T]</c> carrier.</summary>
        public const string PayloadField = "payload";
    }

    /// <summary>Collection-shape routines resolved by literal during lowering / reachability.</summary>
    /// <remarks>Sites: OperatorLoweringPass, ExpressionLoweringPass, RoutineReachabilityPass,
    /// LlvmEmitter.Expressions.Collections. <see cref="AddLast"/> vs <see cref="Add"/> is chosen
    /// by base-name (<c>List</c>/<c>RotatableList</c>/<c>BitList</c> → add_last, else add).</remarks>
    public static class Collection
    {
        /// <summary>Element count (see also the shipped <c>Sized.count()</c> protocol).</summary>
        public const string Count = "count";

        /// <summary>Unordered insert (Set/Dict).</summary>
        public const string Add = "add";

        /// <summary>Ordered append (List/RotatableList/BitList).</summary>
        public const string AddLast = "add_last";

        /// <summary>Element replacement.</summary>
        public const string Replace = "replace";
    }

    /// <summary><c>back_resolve(count:, offset:)</c> — free routine resolving a `^n` back-index offset
    /// to a forward `U64` position against a container size. The `^` syntax is sugar with no runtime
    /// type; this routine is the lowering target.</summary>
    /// <remarks>Sites: OperatorLoweringPass, RoutineReachabilityPass. Failable (throws IndexOutOfBoundsError).</remarks>
    public const string BackResolve = "back_resolve";

    /// <summary><c>data_size()</c> — per-type byte size (buildtime BuilderQuery intrinsic, folded not called).</summary>
    /// <remarks>Sites: BuilderInfoProvider, BuilderQueryInliningPass, GenericAstRewriter.</remarks>
    public const string DataSize = "data_size";

    /// <summary>The type <c>f.to[Work](...)</c> gives: concurrent work a verb starts and a collecting verb waits for.</summary>
    public const string WorkTypeName = "Work";

    /// <summary>Link.rvr: <c>require_modifying_live[T](token:)</c> and <c>require_viewing_live[T](token:)</c>, put before a
    /// statement that uses a reference the builder could not prove alive, which fail with <c>EntityEndedError</c> once
    /// the entity ended (its slot's generation is no longer the reference's).</summary>
    /// <remarks>Sites: RuntimeCheckPass.</remarks>
    public const string RequireModifyingLive = "require_modifying_live";

    /// <inheritdoc cref="RequireModifyingLive"/>
    public const string RequireViewingLive = "require_viewing_live";

    /// <summary>Link.rvr: <c>live_modifying[T](token:)</c> and <c>live_viewing[T](token:)</c>, the same check as an
    /// expression that gives the token back. It wraps a token used where no statement of its own can go before the use:
    /// one a routine-value call gives, used in the same expression (<c>f().x</c>).</summary>
    /// <remarks>Sites: RuntimeCheckPass.</remarks>
    public const string LiveModifying = "live_modifying";

    /// <inheritdoc cref="LiveModifying"/>
    public const string LiveViewing = "live_viewing";

    /// <summary>Link.rvr: <c>T.entity_generation()</c>, kept when a routine starts whose <c>me</c> a reference the builder
    /// could not prove alive was handed to.</summary>
    /// <remarks>Sites: RuntimeCheckPass.</remarks>
    public const string EntityGeneration = "entity_generation";

    /// <summary>Link.rvr: <c>T.require_entity_generation(generation:)</c>, put before a statement that uses such a
    /// <c>me</c>.</summary>
    /// <remarks>Sites: RuntimeCheckPass.</remarks>
    public const string RequireEntityGeneration = "require_entity_generation";

    /// <summary>Link.rvr: <c>take_modifying_link(link:)</c>, the token a link holds for a use that does not take the link
    /// by <c>when</c> (<c>node.parent.id</c>), failing with <c>StaleLinkError</c> once the entity ended.</summary>
    /// <remarks>Sites: LinkTaking (the recovery hoister, LinkConversionPass).</remarks>
    public const string TakeModifyingLink = "take_modifying_link";

    /// <summary>The same for a <c>Viewing[T]?</c> link.</summary>
    public const string TakeViewingLink = "take_viewing_link";

    /// <summary>BuilderQuery: whether a type is an entity type, whose values live in slots of its type's store.</summary>
    public const string IsEntityType = "is_entity_type";

    /// <summary>BuilderQuery: whether a type is a reference to an entity type, so its optional is a link.</summary>
    public const string IsLinkToken = "is_link_token";

    /// <summary>The routines (Link.rvr, NativeDeclarations.rvr) an entity's slot, a reference's and a link's layout are
    /// written with. A reference to an entity, and a link, is 128 bits: the entity's address and its slot's generation.</summary>
    /// <remarks>Sites: LinkLoweringPass.</remarks>
    public static class Link
    {
        /// <summary><c>LLVM::slot_store[T]()</c>: the address of an entity type's slot store.</summary>
        public const string SlotStore = "slot_store";

        /// <summary><c>C::ig_slot_take(store:, size:)</c>: a slot for a new entity.</summary>
        public const string SlotTake = "ig_slot_take";

        /// <summary><c>LLVM::token_make[T](at:)</c>: a reference to the entity at an address, with its slot's
        /// generation.</summary>
        public const string TokenMake = "token_make";

        /// <summary><c>LLVM::link_make[T](present:, token:)</c>: a link from a token.</summary>
        public const string Make = "link_make";

        /// <summary><c>LLVM::link_live[T](link:)</c>: whether a link names its entity still.</summary>
        public const string Live = "link_live";

        /// <summary><c>LLVM::link_token[T](link:)</c>: the token a link holds.</summary>
        public const string Token = "link_token";

        /// <summary><c>LLVM::link_same[T](a:, b:)</c>: whether two links name the same entity, what <c>a === b</c> on
        /// two links runs (OperatorLoweringPass).</summary>
        public const string Same = "link_same";

        /// <summary><c>LLVM::link_other[T](a:, b:)</c>: whether two links name different entities, what <c>a !== b</c>
        /// runs.</summary>
        public const string Other = "link_other";
    }

    /// <summary>BuilderQuery: whether a value of the type holds a handle to a shared entity (<c>Roamed[E]</c>).</summary>
    public const string ReachesEntity = "reaches_entity";

    /// <summary>BuilderQuery: whether a value of the type holds an entity handle and the program being built can
    /// hand a handle to another task (<c>reaches_entity</c> and <c>TypeRegistry.TasksCross</c>).</summary>
    public const string SharesEntityAcrossTasks = "shares_entity_across_tasks";

    /// <summary>The routine the builder calls before it stores a record or tuple holding entity handles into a member
    /// variable of an entity that may have escaped.</summary>
    public const string AdmitStoredInto = "admit_stored_into";

    /// <summary>BuilderQuery: the bytes of an entity's block (its member variables, aligned), -1 for a type that is no
    /// entity. A retroactive entity's slot holds that many bytes after its header.</summary>
    public const string BlockSize = "block_size";

    /// <summary><c>crash_message()</c> on error types — extracts the diagnostic string on the throw path.</summary>
    /// <remarks>Sites: LlvmEmitter.Statements.Returns, WiredRoutinePass, RoutineReachabilityPass.</remarks>
    public const string CrashMessage = "crash_message";

    /// <summary>System's <c>crash_report(type_name:, message:, file:, line:, column:)</c>: every crash the
    /// builder writes out (CrashLoweringPass) calls it.</summary>
    public const string CrashReport = "crash_report";

    /// <summary>System's <c>crash_report_rethrown(type_name:, message:, error:, file:, line:, column:)</c>: the crash of a
    /// caught error thrown again (a <c>Crashables</c>), which reports the trace the error was first thrown with
    /// (CrashLoweringPass).</summary>
    public const string CrashReportRethrown = "crash_report_rethrown";

    /// <summary><c>crash_title()</c> on error types — the second Crashable protocol member.</summary>
    /// <remarks>Sites: CrashableExpansionPass (dispatchable-member set).</remarks>
    public const string CrashTitle = "crash_title";

    /// <summary>The stdlib record any caught crashable is seen as: <c>is Crashables e</c>.</summary>
    public const string Crashables = "Crashables";

    /// <summary>The <c>Crashables</c> routine reading the caught error's type id.</summary>
    public const string CrashTypeId = "crash_type_id";

    /// <summary>The <c>Crashables</c> routine giving back what the caught error holds (its carrier's).</summary>
    public const string CrashFree = "free";

    /// <summary>
    /// The routines a call on a caught error of unknown type (a <c>Crashables</c>) reaches: the builder writes, for each
    /// one, a switch on the error's type id over the crashables the program throws, so each crashable's own is live.
    /// </summary>
    public static readonly string[] CrashDispatchMembers =
        [CrashTitle, CrashMessage, Display.Represent, Display.Diagnose, Destroy];

    // =====================================================================================
    // Marker-protocol verbs — builder-generated $-names that are NOT in WiredRoutineCatalog
    // but are matched by literal at teardown/lowering sites (grouped with the view-verb sets).
    // =====================================================================================

    /// <summary><c>access</c> — the <c>Accessing</c> marker-protocol coercion (yields a read-only view).</summary>
    public const string Access = "access";

    /// <summary><c>control</c> — the <c>Controlling</c> marker-protocol coercion (yields a borrow view).</summary>
    public const string Control = "control";

    /// <summary><c>read_in_place</c> — a token's value read where it is with no copy (<c>Viewing.rvr</c>,
    /// <c>Modifying.rvr</c>), for a value that holds an entity, which is never copied.</summary>
    /// <remarks>Sites: OperatorLoweringPass (an element read that holds an entity), PatternLoweringPass (a token
    /// subject reaching one), ScopeTeardownLoweringPass.ViewVerbs.</remarks>
    public const string ReadInPlace = "read_in_place";

    /// <summary>The routine-name contracts that MUST resolve to a real, declared stdlib routine —
    /// the rename-sensitive set that <c>validate-stdlib</c>'s <see cref="RuntimeContractCheck"/>
    /// asserts. Deliberately EXCLUDES builder-generated / intrinsic names that have no stdlib
    /// routine body: the marker verbs
    /// <see cref="Access"/>/<see cref="Control"/>, <see cref="DataSize"/> + the BuilderQuery sets
    /// (folded intrinsics), and the native <see cref="Runtime"/> externs (link-checked C-ABI). The
    /// carrier FIELDS (<see cref="Carrier"/>) are member variables, not routines — checked separately.</summary>
    public static readonly IReadOnlyList<string> StdlibRoutineContracts =
    [
        RawPointer.Peek, RawPointer.Poke, RawPointer.AsEntity, RawPointer.IsHollow,
        RawPointer.Invalidate, RawPointer.Hijack,
        RefCount.RawData,
        Collection.Count, Collection.Add, Collection.AddLast, Collection.Replace,
        BackResolve, CrashMessage
    ];

    /// <summary>Additional wrapper / marker-protocol TYPE-name contracts that must each resolve to a
    /// registered type (checked alongside <see cref="WrapperTypes"/> by <see cref="RuntimeContractCheck"/>).</summary>
    public static readonly IReadOnlyList<string> StdlibTypeContracts =
    [
        Unbroken
    ];

    // =====================================================================================
    // C-TIER — name→behavior heuristics. Teardown/codegen change behavior by matching these
    // name SETS. These stay name-based for now; the deep fix derives them from the signature
    // (Design 2B). Kept here so the sets have one definition to point every copy at.
    // =====================================================================================

    /// <summary>The <c>LLVM::</c> intrinsics that write a value into raw memory.</summary>
    private static readonly IReadOnlySet<string> RawStoreIntrinsics =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            "store", "store_element_ref", "atomic_store"
        };

    /// <summary>
    /// Whether a call writes its value into raw memory: a call of an <c>LLVM::</c> store intrinsic, decided by
    /// the routine the call resolved to (or, before resolution, the <c>LLVM::</c>-qualified callee), never by a
    /// bare name, so a user routine named <c>store</c> is an ordinary call. The memory slot written is a new
    /// holder of the value: a counted value (Text, an RC wrapper, Roamed) is retained there, exactly once
    /// however many routines (<c>poke</c>, a collection's add) passed the value down to it.
    /// </summary>
    public static bool IsRawStore(RoutineInfo? resolved, Expression? callee)
    {
        if (resolved is { Realm: RoutineRealm.LLVM })
        {
            return RawStoreIntrinsics.Contains(item: resolved.Name);
        }

        RoutineInfo? named = (callee as IdentifierExpression)?.ResolvedRoutine;
        if (named is { Realm: RoutineRealm.LLVM })
        {
            return RawStoreIntrinsics.Contains(item: named.Name);
        }

        return callee is IdentifierExpression { Realm: "LLVM", Name: var name } &&
               RawStoreIntrinsics.Contains(item: name);
    }

    /// <summary>
    /// Whether a construction call puts its arguments straight into the member variables of the new value, so
    /// each argument becomes one more holder there: a memberwise construction, where no written creator runs.
    /// A written creator (<c>Buffer[T](count:, fill:)</c>, a conversion) is a routine like any other: it only
    /// reads its arguments, and whatever its body stores, the body keeps (a memberwise construction or a raw
    /// store inside it). The same holds for <c>setitem</c>, the call an index assignment lowers to.
    /// </summary>
    /// <param name="constructedType">The type the call constructs, null for a call that constructs nothing.</param>
    /// <param name="resolved">The creator the call resolved to, null for a memberwise construction.</param>
    public static bool IsMemberwiseConstruction(TypeSymbol? constructedType, RoutineInfo? resolved)
    {
        return constructedType is not null && resolved is null or { IsSynthesized: true, IsFailable: false };
    }

    /// <summary>Reference primitives whose result BORROWS a referent owned elsewhere — a binding or
    /// temporary initialized by one owns nothing and must not be torn down.</summary>
    /// <remarks>Sites: ScopeTeardownLoweringPass.ViewVerbs, TemporaryTeardownPass.ViewVerbs.</remarks>
    public static readonly IReadOnlySet<string> ViewVerbs =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            RawPointer.AsEntity, Access, Control, ReadInPlace, ShapeUse.ControlToReshape
        };

    /// <summary>An emitter's step (`Emitter.emit`): what it returns is the emitter's `Item`.</summary>
    public const string Emit = "emit";

    /// <summary>The walk over the places of a memory (Mielia's <c>List</c>, <c>RotatableList</c>, <c>Memory</c> and
    /// <c>Span</c> loops): each <c>emit</c> reads one place of the row.</summary>
    public const string MemoryEmitter = "MemoryEmitter";

    /// <summary>The <c>MemoryEmitter[T]</c> routine that gives the place its last <c>emit</c> read (a
    /// <c>Hijacked[T]</c>): a Mielia <c>for</c> loop over records reaches its element there, so a change to the
    /// element changes the record in its place.</summary>
    public const string EmittedPlace = "emitted_place";

    /// <summary>The <c>Emittable[T]</c> routine that gives a fresh emitter; what it returns is the type's <c>Emitter</c>.</summary>
    public const string Iter = "emitter";

    /// <summary>The protocol of an emittable value whose walk hands out its elements by position (<c>List</c>): a
    /// <c>for</c> loop over it counts the positions (<see cref="ViewAt"/>, <see cref="ModifyAt"/>).</summary>
    public const string IndexEmittable = "IndexEmittable";

    /// <summary>The <c>IndexEmittable[T]</c> routine that gives a read token on the element at a position.</summary>
    public const string ViewAt = "view_at";

    /// <summary>The <c>IndexEmittable[T]</c> routine that gives a write token on the element at a position.</summary>
    public const string ModifyAt = "modify_at";

    /// <summary>The <c>Optional[T]</c> routine a <c>try</c>/<c>check</c> call on a <c>T?</c> receiver goes through: the held
    /// value, failing with <c>AbsentValueError</c> when the optional is none.</summary>
    public const string ReachThroughOptional = "reach";

    /// <summary>The <c>Optional[T]</c> routine that moves an entity or a variant out of the optional a chain ends in, so
    /// the keyword's <c>T?</c> holds it (the end is a value the call made, nothing else keeps it).</summary>
    public const string MoveEntityOutThroughOptional = "reach_out_entity";

    /// <summary>The same for a variant.</summary>
    public const string MoveVariantOutThroughOptional = "reach_out_variant";

    /// <summary>The same for an entity or variant payload: a write token on the original where the optional keeps it,
    /// not a copy, so a call that changes it acts on the original.</summary>
    public const string ReachInPlaceThroughOptional = "reach_in_place";

    /// <summary>The routine that hands a collection's elements over to a walk, for <c>for x in steal xs</c>.</summary>
    public const string TakeEach = "take_each";

    /// <summary>The list a walk takes apart (<c>(steal xs).where(...)</c> walks <c>TakenList(list: steal xs)</c>).</summary>
    public const string TakenList = "TakenList";

    /// <summary>The name prefix of the local a reassignment's new value is first written to, before the old value
    /// is torn down (<c>var __li_N = EXPR ; x.destruct() ; x = __li_N</c>). Such a local owns that value and hands it
    /// over to the target: the write does not make one more holder.</summary>
    public const string ReassignSpillPrefix = "__li_";

    // =====================================================================================
    // Wrapper TYPE names — genuine type-identity checks (legitimate to keep as checks, but the
    // string should be a symbol reference eventually — Design 2B). One definition per set here.
    // =====================================================================================

    /// <summary>Read-only single-threaded borrow token.</summary>
    public const string Viewing = "Viewing";

    /// <summary>Exclusive-write single-threaded borrow token.</summary>
    public const string Modifying = "Modifying";

    /// <summary>Reference-counted single-threaded handle.</summary>
    public const string Retained = "Retained";

    /// <summary>Weak-reference single-threaded handle.</summary>
    public const string Tracked = "Tracked";

    /// <summary>Reference-counted multi-threaded handle.</summary>
    public const string Guarded = "Guarded";

    /// <summary>Weak-reference multi-threaded handle.</summary>
    public const string Witnessed = "Witnessed";

    /// <summary>Unmanaged raw-pointer handle.</summary>
    public const string Hijacked = "Hijacked";

    /// <summary>An observer of an entity that doesn't keep it alive.</summary>
    public const string Watched = "Watched";

    /// <summary>Biased-reference-counted, auto-promoting handle (Mielia `entity` backing). Registered
    /// as an RC wrapper for lifetime (retain/release), but deliberately NOT in the forwarding /
    /// read-only / coercion sets: access is builder-inserted lock-wrapping, never <c>refer</c>/
    /// <c>control</c> (which would hand out a lock-bypassing raw reference).</summary>
    public const string Roamed = "Roamed";

    /// <summary>Controller behind <c>Retained[T]</c> / <c>Tracked[T]</c>.</summary>
    public const string RetainManager = "RetainManager";

    /// <summary>
    /// A stored value of a protocol (<c>var x: Enemy</c>, <c>List[Enemy]</c>, a member variable, <c>Enemy?</c>):
    /// the record <c>Dispatched[P]</c> (System/Memory, <c>Dispatched.rvr</c>) of a type hash and an address, and the
    /// library routines the builder calls to put a value in, reach it, copy it and end it. The routines of
    /// <c>Dispatched[P]</c> itself (the protocol's routines, <c>destruct</c>, <c>share</c>) are written by the builder
    /// per protocol, switching on the type hash.
    /// </summary>
    public static class Dispatch
    {
        /// <summary>The record a protocol place holds.</summary>
        public const string Dispatched = "Dispatched";

        /// <summary>Its type hash member variable.</summary>
        public const string TypeHash = "type_hash";

        /// <summary>Its address member variable.</summary>
        public const string Address = "address";

        /// <summary>Keeps a Revare entity by its own bits.</summary>
        public const string KeepInline = "dispatched_keep_inline";

        /// <summary>Keeps a record copy, or a Mielia entity's handle, in memory of its own.</summary>
        public const string KeepRecord = "dispatched_keep_record";

        /// <summary>A write token on the value kept at an address.</summary>
        public const string ModifyAt = "dispatched_modify";

        /// <summary>A stored value of one protocol kept as a value of another it obeys.</summary>
        public const string Rewrap = "dispatched_rewrap";

        /// <summary>The Revare entity kept at an address, read where it is.</summary>
        public const string EntityAt = "dispatched_entity_at";

        /// <summary>The routine asking whether a value is of a type (<c>u.is[T]()</c>).</summary>
        public const string Is = "is";

        /// <summary><c>x.is[U]()</c> on a value of a type parameter: for any type, and for a stored value its own.</summary>
        public const string UnknownIs = "unknown_is";

        /// <summary><c>x.to[U]()</c> on a value of a type parameter: for any type, and for a stored value its own.</summary>
        public const string UnknownTo = "unknown_to";


        /// <summary>A copy of a kept record, or one more holder of a kept handle (an <c>is</c> arm's binding).</summary>
        public const string CopyOut = "dispatched_copy_out";

        /// <summary>Puts a changed copy of a kept record back in its memory.</summary>
        public const string PutBack = "dispatched_put_back";


        /// <summary>Copies a kept record into new memory.</summary>
        public const string CopyRecord = "dispatched_copy_record";


        /// <summary>Ends a Revare entity kept by its own bits.</summary>
        public const string EndInline = "dispatched_end_inline";

        /// <summary>Ends a kept record or handle and gives its memory back.</summary>
        public const string EndRecord = "dispatched_end_record";

        /// <summary>The builder query for the type hash a value of a type carries in a place of a protocol.</summary>
        public const string StoredTypeHash = "stored_type_hash";

        /// <summary>The routine of <c>Dispatched[Unknown]</c> giving ObjectHacker's table of routines for the kept
        /// value's type.</summary>
        public const string KeptKind = "kept_kind";

        /// <summary>The routine of <c>Dispatched[Unknown]</c> giving the address of the kept value.</summary>
        public const string KeptAt = "kept_at";

        /// <summary>ObjectHacker's table of routines for a kept record (any value that is not an entity).</summary>
        public const string KindOfRecord = "ObjectHacker.unknown_kind_record";

        /// <summary>ObjectHacker's table of routines for a kept Mielia entity, through its handle.</summary>
        public const string KindOfEntity = "ObjectHacker.unknown_kind_entity";

        /// <summary>The protocol every type obeys: a place of it keeps a value of any type.</summary>
        public const string Unknown = "System.Unknown";
    }

    /// <summary>Controller behind <c>Guarded[T, P]</c> / <c>Witnessed[T, P]</c>. It also holds the access policy's
    /// state, which the runtime's AccessManager reads: who is using the entity right now (the readers, the one
    /// writer).</summary>
    public const string GuardManager = "GuardManager";

    /// <summary>
    /// The routines a <c>viewing</c> / <c>modifying</c> block and a <c>g.view()</c> / <c>g.modify()</c> argument are
    /// lowered to (AccessLoweringPass). A target with an enter / exit pair (a <c>Guarded</c>, a <c>FileStorage</c>, any
    /// type that declares them) is entered with <see cref="ViewEnter"/> / <see cref="ModifyEnter"/>, which give the
    /// block's token, and every way out calls <see cref="ViewExit"/> / <see cref="ModifyExit"/>, the targets entered in
    /// the order written and exited in the opposite order. Tokens and entities of the routine are only checked to be
    /// different entities: each is named with <see cref="EnlistIdentity"/>, then <see cref="OpenEnlisted"/> checks them.
    /// <see cref="View"/> / <see cref="Modify"/> are the <c>g.view()</c> / <c>g.modify()</c> an argument writes, and
    /// the token of an entity target.
    /// </summary>
    public static class AccessBlock
    {
        public const string View = "view";
        public const string Modify = "modify";
        public const string ViewEnter = "view_enter";
        public const string ModifyEnter = "modify_enter";
        public const string ViewExit = "view_exit";
        public const string ModifyExit = "modify_exit";
        public const string EnlistIdentity = "enlist_identity";
        public const string OpenEnlisted = "access_open_enlisted";
    }

    /// <summary>Controller behind <c>Roamed[T]</c>.</summary>
    public const string RoamManager = "RoamManager";

    /// <summary>The controller field that holds the entity behind a controller-backed wrapper.</summary>
    public const string ControllerData = "data";

    /// <summary>
    /// The controller a pointer-backed wrapper points at, or null when the wrapper holds the entity (or a
    /// value) directly. A generic controller takes the wrapper's type arguments unchanged
    /// (<c>Guarded[T, P]</c> → <c>GuardManager[T, P]</c>), and <c>RoamManager</c> is one controller for every
    /// <c>Roamed[T]</c>. The entity itself lives in the controller's <c>data</c> field.
    /// </summary>
    public static string? ControllerOf(string wrapperBaseName)
    {
        return wrapperBaseName switch
        {
            Retained or Tracked => RetainManager,
            Guarded or Witnessed => GuardManager,
            Roamed => RoamManager,
            _ => null
        };
    }

    // Related wrapper / marker-protocol type names that appear in the same type-identity checks as
    // the nine borrow wrappers above, but are NOT part of the borrow-wrapper contract sets.
    /// <summary>Unbroken value wrapper.</summary>
    public const string Unbroken = "Unbroken";

    /// <summary>All wrapper types recognized for layout/dispatch. Mirrors WrapperForwardingPass.WrapperTypes
    /// and LlvmEmitter.WrapperTypeNames.</summary>
    public static readonly IReadOnlySet<string> WrapperTypes =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Viewing,
            Modifying,
            Guarded,
            Witnessed,
            Retained,
            Tracked,
            Hijacked,
            Roamed
        };

    /// <summary>The wrapper types <c>===</c> / <c>!==</c> (<c>same</c> / <c>notsame</c>) take besides an entity: the
    /// handles through which two names can reach one entity. The access tokens (<c>Viewing</c>, <c>Modifying</c>) are
    /// left out: they are permission to reach an entity, so the entity itself is compared.</summary>
    public static readonly IReadOnlySet<string> IdentityComparableWrapperTypes =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Hijacked,
            Watched,
            Guarded,
            Witnessed,
            Retained,
            Tracked,
            Roamed
        };

    /// <summary>Wrapper types that transparently forward inner-type memberRoutines — every wrapper EXCEPT
    /// <see cref="Hijacked"/> (the raw-pointer escape hatch). Mirrors WrapperForwardingPass.ForwardingWrapperTypes.</summary>
    public static readonly IReadOnlySet<string> ForwardingWrapperTypes =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Viewing,
            Modifying,
            Guarded,
            Witnessed,
            Retained,
            Tracked,
            Roamed
        };

    /// <summary>Read-only borrow tokens (only <c>@readonly</c> memberRoutines reachable). Mirrors
    /// WrapperForwardingPass.ReadOnlyWrapperTypes.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyWrapperTypes =
        new HashSet<string>(comparer: StringComparer.Ordinal) { Viewing };

    /// <summary>Borrow/view wrappers whose value points INTO another value, so a memberRoutine returning one
    /// may ALIAS its receiver. Mirrors TemporaryTeardownPass.ReferringWrapperNAmes.</summary>
    public static readonly IReadOnlySet<string> ReferringWrapperNAmes =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Viewing,
            Modifying,
            Retained
        };

    /// <summary>The access tokens: scope-bound, never stored and never copied by <c>=</c>.</summary>
    public static readonly IReadOnlySet<string> AccessTokenTypes =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Viewing,
            Modifying
        };

    /// <summary>The reference-counting wrapper base names: a value of one of these co-owns a
    /// controller, so overwriting a local of that type destroys the old value first
    /// (TemporaryTeardownPass).</summary>
    public static readonly IReadOnlySet<string> RcWrapperBaseNames =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            Retained,
            Tracked,
            Guarded,
            Witnessed,
            Roamed
        };

    // =====================================================================================
    // BuilderQuery intrinsic names — reflection-style routines folded at build time
    // (Axis-2 intrinsics: no linkable body, no user-import dependency). Mirrors
    // BuilderInfoProvider.PerTypeRoutines / .StandaloneRoutines.
    // =====================================================================================

    /// <summary>Per-type BuilderQuery member routines (require <c>import BuilderQuery</c>).</summary>
    public static readonly IReadOnlySet<string> BuilderPerTypeRoutines =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            "type_name",
            "type_kind",
            "type_id",
            Dispatch.StoredTypeHash,
            "module_name",
            "is_generic",
            "is_in_flight",
            "generic_args",
            "member_variable_count",
            "member_variable_info",
            "protocols",
            "protocol_info",
            "routine_names",
            "routine_info",
            "annotations",
            DataSize,
            ReachesEntity,
            IsEntityType,
            IsLinkToken,
            SharesEntityAcrossTasks,
            BlockSize,
            "full_type_name",
            "dependencies",
            "member_type_id"
        };

    /// <summary>Standalone BuilderQuery routines (require <c>import BuilderQuery</c>).</summary>
    public static readonly IReadOnlySet<string> BuilderStandaloneRoutines =
        new HashSet<string>(comparer: StringComparer.Ordinal)
        {
            "source_file",
            "source_line",
            "source_column",
            "source_routine",
            "source_module",
            "source_text",
            "caller_file",
            "caller_line",
            "caller_routine",
            "target_os",
            "target_arch",
            "builder_version",
            "build_mode",
            "build_timestamp",
            "page_size",
            "cache_line",
            "word_size"
        };

    // =====================================================================================
    // Native runtime externs — C-ABI symbols emitted directly into the module by codegen.
    // These are matched against Ingrid (its Lapila code: runtime-lapila in the runtime library,
    // lapila/ linked into every module), NOT stdlib .rvr, so they are a DIFFERENT contract (a rename
    // here means editing Ingrid too, and validate-stdlib cannot check them). Collected here so codegen has one name table.
    // Sites: LlvmEmitter.Expressions (declarations + call sites).
    // =====================================================================================

    /// <summary>Native runtime function symbols referenced by codegen. Names must match Ingrid's
    /// exported routines (<c>#export("...")</c>).
    ///
    /// <para>INVENTORY-ONLY: unlike the stdlib names above, codegen still emits these inline in its
    /// IR-template strings (<c>declare .. @ig_allocate_dynamic ..</c> / <c>call .. @ig_...</c>). A
    /// rename here breaks LOUDLY at link (undefined symbol), so it needs no silent-break guard and is
    /// deliberately not funnelled through these consts — they exist to document the one name table.</para></summary>
    public static class Runtime
    {
        /// <summary>Zero-initialized heap allocation.</summary>
        public const string AllocateDynamic = "ig_allocate_dynamic";

        /// <summary>Uninitialized heap allocation.</summary>
        public const string AllocateDynamicUninit = "ig_allocate_dynamic_uninit";

        /// <summary>Entity invalidation / free.</summary>
        public const string Invalidate = "ig_invalidate";

        /// <summary>Trace: update current source location.</summary>
        public const string TraceUpdateLoc = "_ig_trace_update_loc";

        /// <summary>Work/task: create.</summary>
        public const string TaskCreate = "ig_task_create";

        /// <summary>Work/task: spawn on a dedicated thread.</summary>
        public const string TaskSpawnThreaded = "ig_task_spawn_threaded";

        /// <summary>Work/task: complete with a value payload.</summary>
        public const string TaskCompleteValue = "ig_task_complete_value";

        /// <summary>Coroutine: create.</summary>
        public const string CoroCreate = "ig_coro_create";

        /// <summary>Coroutine: push a cancellation frame.</summary>
        public const string CoroCfPush = "ig_coro_cf_push";

        /// <summary>Coroutine: pop a cancellation frame.</summary>
        public const string CoroCfPop = "ig_coro_cf_pop";

        /// <summary>Scheduler: spawn onto the default scheduler.</summary>
        public const string SchedSpawnDefault = "ig_sched_spawn_default";
    }
}
