using System;

namespace SharedMeta.Core
{
    /// <summary>
    /// Access policy for entity subscription.
    /// Defines who can subscribe to entities of this type.
    /// </summary>
    public enum EntityAccessPolicy
    {
        /// <summary>Any player can subscribe. Default behavior.</summary>
        Open = 0,
        /// <summary>
        /// Access checked via IsAuthorized(string playerId) on service implementation.
        /// The service impl must define a public bool IsAuthorized(string playerId) method.
        /// </summary>
        Authorized = 1,
        /// <summary>Only the entity owner (entityId == playerId) can subscribe.</summary>
        OwnerOnly = 2,
        /// <summary>
        /// Entity owned by the player (entityId == playerId).
        /// Same server-side behavior as OwnerOnly.
        /// Generates convenience methods on MetaClient (no entityId needed).
        /// </summary>
        UserOwned = 3
    }

    /// <summary>
    /// Optional readability marker for a shared state class. Has no effect on code generation
    /// or runtime: the framework recognizes state classes by <see cref="ISharedState"/>, and
    /// serialization comes from the class's own MemoryPack / MessagePack / Orleans attributes.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class SharedStateAttribute : Attribute
    {
    }

    /// <summary>
    /// Lifecycle / sharing model of an entity. Drives how the framework resolves config
    /// versions, pins them across calls, validates joining subscribers, and which execution
    /// modes are admissible.
    ///
    /// Declared via <see cref="EntityScopeAttribute"/> on the <see cref="ISharedState"/> class.
    /// Default (no attribute) is <see cref="Private"/>.
    /// </summary>
    public enum EntityScope
    {
        /// <summary>
        /// Single-owner entity — typically the player's profile or a player-owned activity
        /// (e.g. solo expedition). Only the owner subscribes; other players may issue calls
        /// (e.g. send a gift) without subscribing.
        ///
        /// Config-version pin is established on the owner's subscribe and lives in grain
        /// memory for the active session. State migrates forward via <c>[MetaStateVersion]</c>
        /// thresholds when the subscriber's resolved config requires a higher schema.
        /// When the grain deactivates (no active subscribers + idle TTL) the pin is dropped;
        /// next activation re-establishes it from the next subscribe.
        ///
        /// Cold calls into a deactivated Private entity (no active subscriber) fall back to
        /// project policy via <c>IConfigVersionResolver</c>.
        /// </summary>
        Private = 0,

        /// <summary>
        /// Multi-player session entity — e.g. a PvP match, a co-op raid, an ephemeral party.
        /// The first subscriber establishes the config-version pin for the duration of the
        /// active session; every call runs under it. Joiners on any version are admitted:
        /// configs evolve additively, and where a <c>[MetaConfigStructureBoundary]</c> lies
        /// between a joiner's version and the pin, that joiner takes the affected services as
        /// server patches instead of replaying them. The admissible client range is enforced
        /// at the transport (<c>MinClientVersion</c> / <c>MaxClientVersion</c>).
        ///
        /// When all subscribers leave and the grain deactivates, the pin is dropped. The next
        /// session naturally picks up newer versions and migrates state via
        /// <c>[MetaStateVersion]</c> thresholds.
        /// </summary>
        Shared = 1,

        /// <summary>
        /// Global / shared-world entity — e.g. a clan, a leaderboard, a global PvP arena.
        /// No per-session pin; the entity always operates under the versions resolved from
        /// <c>IConfigVersionResolver.CurrentClientVersion</c>; a subscriber is rejected only when
        /// a <c>Breaking</c> schema step needs a config branch it cannot resolve. After a rollout,
        /// subscribers learn the new versions from the <c>ExecutedConfigVersions</c> of the
        /// broadcasts and fetch them on demand — there is no push.
        ///
        /// <see cref="ExecutionMode.Optimistic"/> and <see cref="ExecutionMode.CrossOptimistic"/>
        /// are unsafe on Global entities: the client cannot guarantee its local config matches
        /// the version under which the server will execute, so a method that reads config
        /// desyncs when the two differ. When the service declares a config, the generator
        /// fails the build on such a method (<c>SHMETA_OPT_GLOBAL</c>; <c>Optimistic</c> is the
        /// <see cref="MetaMethodAttribute"/> default) — use <c>Server</c> / <c>ServerPatch</c> /
        /// <c>ServerReplace</c>, or <see cref="MetaMethodAttribute.AllowOptimisticOnGlobal"/>
        /// for a body that does not read config.
        /// </summary>
        Global = 2,
    }

    /// <summary>
    /// Declares the <see cref="EntityScope"/> of an <see cref="ISharedState"/> class.
    /// Absent attribute = <see cref="EntityScope.Private"/>. See <see cref="EntityScope"/>
    /// for the per-scope semantics.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class EntityScopeAttribute : Attribute
    {
        public EntityScope Scope { get; }

        public EntityScopeAttribute(EntityScope scope)
        {
            Scope = scope;
        }
    }

    /// <summary>
    /// Opt-in attribute on an <see cref="EntityScope.Private"/> <see cref="ISharedState"/> class
    /// allowing offline-queued idempotent Optimistic calls to replay on the server under their
    /// original client-captured <c>Context.ServerTimeTicks</c> within a bounded window.
    /// Absent attribute = disabled (strict <c>MaxClientTimeSkew</c> window).
    /// Applying this attribute to <see cref="EntityScope.Shared"/> or <see cref="EntityScope.Global"/>
    /// state is a compile-time error (<c>SHMETA_OFFLINE_REPLAY_SCOPE</c>).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class OfflineReplayAttribute : Attribute
    {
        /// <summary>
        /// Maximum age in seconds of a historical offline timestamp accepted by the server.
        /// Default: 86400 (24 hours). Values &lt;= 0 disable historical timestamps.
        /// </summary>
        public int MaxWindowSeconds { get; set; } = 86_400;
    }

    /// <summary>
    /// Marks a private backing field for push-based change tracking.
    /// The source generator produces a public property with a tracking setter that
    /// records changes into ChangeTracker during method execution (client-only, zero server overhead).
    /// Field must be private, named with underscore prefix (e.g. _health),
    /// and have a serialization attribute ([Key(n)] or [MemoryPackOrder(n)]).
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public class TrackedAttribute : Attribute
    {
    }

    /// <summary>
    /// Declares a named deterministic random on a shared state class.
    /// The generator emits a typed <see cref="SharedMeta.Core.Random.IMetaRandom"/> property on service contexts
    /// operating on this state (e.g. <c>CombatRandom</c>), and the framework persists the random state
    /// alongside the entity as a packed list in attribute declaration order.
    /// <para>
    /// Both server and client run the same PRNG with the same seed — use this to isolate independent
    /// random streams within one entity (e.g. "Combat" vs "Loot") so advancing one does not affect another.
    /// </para>
    /// <para>
    /// Reordering or adding/removing attributes is a code change: positional storage means renamed or shifted
    /// entries are re-seeded from the default derivation. The existing entity's unrelated randoms keep advancing.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public class NamedRandomAttribute : Attribute
    {
        /// <summary>Identifier used to generate the context property (e.g. "Combat" → Context.CombatRandom).</summary>
        public string Name { get; }

        /// <summary>
        /// Optional explicit seed literal. If null, the random is seeded from <c>entityId + ":" + Name</c>.
        /// Set this when you need a globally fixed stream regardless of the entity.
        /// </summary>
        public string? Seed { get; set; }

        public NamedRandomAttribute(string name)
        {
            Name = name;
        }
    }

    /// <summary>
    /// Marks a class as static game configuration data.
    /// Config is provided by IMetaConfigProvider on the server and sent to clients on subscribe.
    /// A service binds it with <see cref="ServiceConfigAttribute"/> and reads it through the
    /// generated named accessor in service methods and [MetaInit].
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class MetaConfigAttribute : Attribute
    {
    }

    /// <summary>
    /// 0.22.0+ Declares a structural-change cutoff on a config class. Clients running on
    /// config versions <c>&lt;</c> <see cref="MinConfigVersion"/> must execute every method
    /// of any service bound to this config as <see cref="ExecutionMode.ServerPatch"/> — the
    /// config structure changed enough that optimistic local execution would interpret data
    /// differently from the server and produce a desync.
    /// <para>
    /// Annotate the config class wherever a structural break shipped: a renamed field, a
    /// re-typed column, a re-keyed table. Additive config changes (new fields, new rows)
    /// do <b>not</b> need this annotation — the existing config-version pin handles them.
    /// </para>
    /// <para>
    /// Multiple attributes may stack to mark several cutoffs across the config's history.
    /// The compute pipeline applies the highest <c>MinConfigVersion</c> that exceeds the
    /// client's resolved config version, picking the most-restrictive applicable boundary.
    /// </para>
    /// <para>Example:</para>
    /// <code>
    /// [MetaConfig]
    /// [MetaConfigStructureBoundary("2.0", Reason = "ExpeditionConfig.Difficulty was split into two enums.")]
    /// public class ExpeditionConfig { ... }
    /// </code>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public class MetaConfigStructureBoundaryAttribute : Attribute
    {
        /// <summary>Minimum config version (Major.Minor) above which structure is stable.
        /// Clients below this version are force-downgraded to ServerPatch for all services
        /// bound to this config.</summary>
        public string MinConfigVersion { get; }

        /// <summary>Optional developer-facing explanation of what broke and why. Surfaced
        /// in diagnostic logs and dev tooling but never shown to end users.</summary>
        public string Reason { get; set; } = "";

        public MetaConfigStructureBoundaryAttribute(string minConfigVersion)
        {
            MinConfigVersion = minConfigVersion;
        }
    }

    /// <summary>
    /// Attribute to mark an interface as a shared meta service.
    /// The generator will produce Client Proxies and Server Dispatchers.
    /// </summary>
    [AttributeUsage(AttributeTargets.Interface)]
    public class MetaServiceAttribute : Attribute
    {
        /// <summary>
        /// The state type this service operates on.
        /// Required for DI registration code generation.
        /// </summary>
        public Type? StateType { get; set; }

        /// <summary>
        /// Access policy for entities of this service's state type.
        /// Controls who can subscribe to the entity.
        /// If multiple services share the same state type, the most restrictive policy wins.
        /// </summary>
        public EntityAccessPolicy AccessPolicy { get; set; } = EntityAccessPolicy.Open;

        /// <summary>
        /// Whether the framework may auto-generate a patch-tracking copy of this service so the
        /// server can produce a state diff for clients force-downgraded to ServerPatch. Default
        /// <c>true</c>.
        /// <para>
        /// A service is "force-patch-able" when it declares a client-callable
        /// <c>Optimistic</c>/<c>Server</c>/<c>CrossOptimistic</c> method whose
        /// <c>Version &gt; MinCompatibleVersion</c> (version-fallback band) or whose bound config
        /// carries <c>[MetaConfigStructureBoundary]</c>, or any client-callable <c>ServerPatch</c>
        /// method (always emits a diff). All three of those modes run the body on the client
        /// (<c>Server</c> replays it from the recorded buffer after the server responds), so all
        /// diverge from a changed server body; <c>Query</c>/<c>Signal</c>/<c>Notification</c>/
        /// <c>Local</c>/<c>ServerReplace</c> do not. For such services the generator emits a
        /// <c>{Impl}_PatchTracked</c> copy whose <c>State</c> routes through the typed
        /// <c>{State}PatchWrapper</c>, so a normal <c>State.X = …</c> write transparently records
        /// a patch when the server runs under force-patch — no manual <c>PatchState</c> needed.
        /// </para>
        /// <para>
        /// Set <c>false</c> to opt out: no copy is generated, and a client that would otherwise be
        /// force-downgraded to ServerPatch for one of this service's methods is instead
        /// <b>rejected</b> at negotiation (it has no safe way to run the diverged method).
        /// Independent of <c>[MetaServiceImpl(DeepDesync = true)]</c>, which generates the same
        /// copy for CRC desync detection; opting out here still rejects force-patch clients.
        /// </para>
        /// </summary>
        public bool PatchTracking { get; set; } = true;

        /// <summary>
        /// Default for per-method metric series of this service's methods; a method's own
        /// <see cref="MetaMethodAttribute.Metrics"/> wins. See <see cref="MetaMetrics"/>.
        /// </summary>
        public MetaMetrics Metrics { get; set; } = MetaMetrics.Default;

        /// <summary>
        /// Makes every <see cref="ExecutionMode.Optimistic"/> and
        /// <see cref="ExecutionMode.CrossOptimistic"/> method of the service idempotent; see
        /// <see cref="MetaMethodAttribute.Idempotent"/>. Methods in other modes are not affected,
        /// and a method's own explicit value wins.
        /// </summary>
        public bool Idempotent { get; set; }
    }

    /// <summary>
    /// Whether a method gets its own metric series (<c>service</c> + <c>method</c> tags). Disabled
    /// methods still count, folded into <c>method="_other"</c> of their service, so totals and
    /// error rates stay complete while series cardinality stays bounded. The host's
    /// <c>MetaTelemetryOptions</c> decides what <see cref="Default"/> means and can override
    /// both values by name pattern.
    /// </summary>
    public enum MetaMetrics
    {
        /// <summary>Inherit: method → service → host option.</summary>
        Default = 0,
        /// <summary>Own series whenever the host collects annotated methods.</summary>
        On = 1,
        /// <summary>Folded into <c>_other</c> unless the host explicitly includes it.</summary>
        Off = 2,
    }

    /// <summary>
    /// Declares an independently-versioned config type on a <c>[MetaService]</c> interface.
    /// Repeatable — a service can declare zero, one, or many. All declared configs are
    /// symmetric/equal (no privileged "primary" config) and this is the only way a service
    /// binds a config. Each declared config gets its own
    /// <c>IMetaConfigProvider&lt;TConfig&gt;</c> (server) /
    /// <c>IClientMetaConfigProvider&lt;TConfig&gt;</c> (client), resolved and published on its
    /// own <see cref="MetaConfigVersion"/> — never merged with any other declared config's branch.
    /// <para>
    /// Resolved synchronously in every execution mode (Optimistic / Server / CrossOptimistic /
    /// ServerPatch / ServerReplace), one per-call cache per declared type. Its
    /// <c>[MetaConfigStructureBoundary]</c> entries, version pins and migration gates apply per
    /// type.
    /// </para>
    /// <para>
    /// Generator emits a named typed accessor on the service's Context partial (e.g.
    /// <c>protected BalanceConfig Balance</c>, resolved via
    /// <c>Context.GetServiceConfig&lt;BalanceConfig&gt;()</c>). Lookup is by config type, not by
    /// position: <c>Context.Configs</c> is the union across every service on the state, so one
    /// service's declaration order says nothing about that list's order, and reordering the
    /// attributes is safe.
    /// </para>
    /// </summary>
    /// <example>
    /// <code>
    /// [MetaService(StateType = typeof(ShopState))]
    /// [ServiceConfig(typeof(ShopConfig), "Shop")]
    /// [ServiceConfig(typeof(BalanceConfig), "Balance")]
    /// [ServiceConfig(typeof(SeasonConfig), "Season")]
    /// public interface IShopService : IMetaService { ... }
    /// </code>
    /// </example>
    [AttributeUsage(AttributeTargets.Interface, AllowMultiple = true)]
    public class ServiceConfigAttribute : Attribute
    {
        /// <summary>The declared <c>[MetaConfig]</c> type. Required.</summary>
        public Type ConfigType { get; }

        /// <summary>Identifier used to generate the typed accessor (e.g. "Balance" → Context.Balance).</summary>
        public string Name { get; }

        public ServiceConfigAttribute(Type configType, string name)
        {
            ConfigType = configType;
            Name = name;
        }
    }


    public enum ExecutionMode
    {
        /// <summary>
        /// 0.29.0+ Read-only method executed on the client over the locally replicated
        /// state — no RPC, no server roundtrip. Method body returns a value computed over
        /// <c>State</c>; result is never confirmed by the server because the body never
        /// runs there. Pair with <c>{Service}ApiClient</c> sync overloads.
        /// <para>Contract (enforced where possible by the generator):</para>
        /// <list type="bullet">
        /// <item>Must return a non-<c>Task</c> value (<c>T</c>) — the read runs synchronously over
        ///       local <c>State</c> and is exposed as <c>{Method}Sync()</c> and/or <c>{Method}Async()</c>
        ///       per <c>Sync</c> (default sync-only); <c>void</c>, <c>Task</c>, <c>Task&lt;T&gt;</c> rejected.</item>
        /// <item>Must not mutate <c>State</c> — divergence between clients would be permanent.</item>
        /// <item>Must not call cross-entity services — those round-trip to the server.</item>
        /// <item>Must not consume <c>Context.Random</c> — would advance scroll position
        ///       only on the calling client, desyncing every other observer.</item>
        /// <item>Requires the entity to be subscribed at call time — otherwise <c>State</c> is null.</item>
        /// </list>
        /// <para>Differs from <see cref="Query"/> which is server-roundtrip read for entities the
        /// caller has NOT subscribed to. Use <see cref="LocalQuery"/> for cheap method-level
        /// computations over your own (or any subscribed) entity's state; use <see cref="Query"/>
        /// when authoritative source is on the server.</para>
        /// <para>Replaces the pre-0.29.0 <c>Local</c> mode which permitted client-only writes —
        /// that was a divergence anti-pattern (server never confirms, two clients diverge forever).
        /// UI-state mutations belong in a ViewModel / POCO outside SharedMeta.</para>
        /// </summary>
        LocalQuery,
        /// <summary>Execute on client first (optimistic), then sync with server. Default mode.</summary>
        Optimistic,
        /// <summary>Execute on server first, then replay on client.</summary>
        Server,
        /// <summary>
        /// Execute locally including cross-entity calls on local state,
        /// then confirm on server. Cross-entity broadcasts are suppressed
        /// for the caller. Server-only services will throw at runtime.
        /// </summary>
        CrossOptimistic,
        /// <summary>
        /// Execute only on server, generate state diff patch.
        /// Client applies patch directly without executing the method.
        /// Used for hotfixing server-side bugs when clients can't be updated.
        /// </summary>
        ServerPatch,
        /// <summary>
        /// Execute only on server, send full serialized state.
        /// Client replaces its entire state without executing the method or applying patches.
        /// Efficient when state is fully regenerated (e.g., generating a game map).
        /// </summary>
        ServerReplace,

        /// <summary>
        /// Read-only request/response method. Must return a value (void not allowed),
        /// callable without subscribing to the entity, and does not participate in state sync,
        /// broadcasts, replay, random state, or persistence. Called through the generated
        /// <c>{Service}QueryApi</c>; it has no member on <c>{Service}ApiClient</c> — reads over a
        /// subscribed replica are <see cref="LocalQuery"/>. Cannot be overridden at runtime via
        /// <see cref="SharedMeta.Core.Network.IExecutionModeProvider"/> — this is a structural
        /// trait of the method, not a routing strategy.
        /// </summary>
        Query,

        /// <summary>
        /// Fire-and-forget signal. Method must return <c>void</c>; the client generates a
        /// synchronous <c>{Method}Signal()</c> that delegates to
        /// <see cref="SharedMeta.Core.Network.INetwork.SendSignalAsync"/> and never waits for a
        /// response. Server-side execution is read-only (no state mutation, no broadcast,
        /// no sequence increment, no persistence); errors are logged and swallowed.
        /// Cannot be overridden at runtime — this is a structural trait, not a routing strategy.
        /// </summary>
        Signal,

        /// <summary>
        /// 0.22.0+: Entity-to-entity fire-and-forget notification. The peer of <see cref="Signal"/>
        /// on the cross-entity axis — Signal is "client → entity, no wait", Notification is
        /// "entity → entity, no wait". Source grain dispatches via an Orleans <c>[OneWay]</c>
        /// path and continues without awaiting; the target processes normally (state mutates,
        /// broadcasts its own subscribers), but no result is recorded into the replay payload
        /// and no exception is propagated back to the source.
        /// <para>
        /// Constraints (validated by the generator with <c>#error</c>):
        /// <list type="bullet">
        /// <item>Return type must be <c>void</c>, <c>Task</c> or <c>ValueTask</c> — no value.</item>
        /// <item>Implicit <c>GenerateClientApi = false</c> — clients never originate notifications.</item>
        /// <item>Cannot combine with <c>Sync</c>, <c>SkipServerOnFalse</c>, <c>ForcePersist</c>.</item>
        /// <item>Cannot be overridden at runtime — structural trait.</item>
        /// </list>
        /// </para>
        /// <para>
        /// Cross-entity callers get <c>Task XAsync(...)</c>, completing when the call is sent, and a
        /// synchronous <c>void X(...)</c> that stops compiling once the method is no longer a
        /// Notification.
        /// </para>
        /// <para>
        /// Use when the cross-entity call doesn't need to block the caller — e.g.
        /// <c>ProfileService.GainPoints → ClanService.AddPower</c>: the profile doesn't need
        /// to wait for the clan to apply the delta because clan broadcasts to its own
        /// subscribers and the profile never reads clan state after the call. Removes one
        /// grain-to-grain await from the latency path.
        /// </para>
        /// </summary>
        Notification
    }

    /// <summary>
    /// Controls generation of a synchronous client API overload for an Optimistic (or Local) method.
    /// </summary>
    public enum SyncApi
    {
        /// <summary>Do not generate a sync overload. Only the async method is produced.</summary>
        None = 0,

        /// <summary>Generate both the async method and a sync `{Method}Sync` overload.</summary>
        Generate = 1,

        /// <summary>Generate ONLY the sync method; no async overload is produced.</summary>
        OnlySync = 2
    }

    /// <summary>
    /// What to do at runtime if the sync overload is invoked but conditions block synchronous execution
    /// (e.g. the effective execution mode has been overridden to a server-round-trip mode via config).
    /// </summary>
    public enum SyncPolicy
    {
        /// <summary>Throw InvalidOperationException. Default — catches misuse immediately.</summary>
        Throw = 0,

        /// <summary>Log a warning via MetaLog + IDiagnostics and continue executing locally.</summary>
        Warn = 1,

        /// <summary>Silently continue executing locally. Use only when you accept the risk.</summary>
        Silent = 2
    }

    /// <summary>
    /// 0.26.6+ Per-method opt-in for deep state comparison between client and server.
    /// Used via <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c>.
    /// <para>
    /// Mechanism: when set on a method, the client computes the generated
    /// <c>{State}CanonicalHash</c> of the entity state at the chosen moment(s) and stamps it on
    /// <c>RpcCallRequest.PreStateCrc</c>. The hash covers content, not dictionary / hash set
    /// iteration order, which legitimately differs between client and server copies. The server
    /// (real Orleans <c>MetaProviderBase</c> or local <c>LocalConnection</c>) hashes its own state
    /// at the same moments, compares, and on mismatch ships its own full serialized state back via
    /// <c>MetaOperation.DesyncStateBytes</c>. The client's generated <c>*ApiClient</c>
    /// fires <c>IDesyncDiagnostics.OnDeepStateDesync</c> with both binaries so a user
    /// callback can deserialize and diff (e.g. via JSON conversion).
    /// </para>
    /// <para>
    /// Zero-cost when not used: methods without this attribute property compile with no
    /// snapshot / CRC / wire overhead — the generator emits the wrap path only for
    /// annotated methods.
    /// </para>
    /// <para>
    /// Supported on <see cref="ExecutionMode.Optimistic"/> only — the client takes the snapshot on
    /// its optimistic pass, the server on its own execution of the same call. Any other mode fails
    /// the build with <c>SHMETA_DSC_MODE</c>: server-first modes have no client pre-call pass to
    /// compare, and <see cref="ExecutionMode.CrossOptimistic"/> would need one consistent snapshot
    /// across several entities.
    /// </para>
    /// </summary>
    public enum SnapshotTiming : byte
    {
        /// <summary>Default — no deep state check on this method. Generator emits no wrap.</summary>
        None = 0,

        /// <summary>Snapshot the state BEFORE the method runs on each side. Catches state
        /// drift that accumulated from prior calls — the current call's body never gets to
        /// diverge if pre-states already disagree.</summary>
        Before = 1,

        /// <summary>Snapshot the state AFTER the method runs on each side. Catches divergence
        /// in the method's own execution (e.g. non-deterministic ordering, missed
        /// <see cref="Context.Random"/> path).</summary>
        After = 2,

        /// <summary>Snapshot at BOTH moments. Identifies whether divergence existed before
        /// the call or was introduced by it.</summary>
        Both = 3,
    }

    /// <summary>
    /// Which client-side replay events the generator emits for a method. These are UI
    /// observation points on the generated API client — they watch broadcasts arriving from
    /// other players and never participate in shared logic, so a handler cannot cause a desync.
    /// </summary>
    /// <remarks>
    /// Opt-in per method because the events cost a delegate field each: a fifty-method service
    /// that emitted both unconditionally would carry a hundred, nearly all of them never
    /// subscribed. Declare only what the UI actually listens to — it is the only way to observe a
    /// method's replay.
    /// </remarks>
    [Flags]
    public enum ReplayEvents
    {
        /// <summary>No events generated. Default.</summary>
        None = 0,

        /// <summary>
        /// <c>On{Method}_Replaying</c> — fires before the broadcast is applied to local state,
        /// so a handler still reads the pre-change values (the "from" end of a tween). Raised
        /// ahead of every state-application path, so this holds in <c>ServerPatch</c> and
        /// <c>ServerReplace</c> just as it does for a replayed body.
        /// </summary>
        Before = 1,

        /// <summary>
        /// <c>On{Method}_Replayed</c> — fires after the broadcast has been applied. Raised for
        /// every broadcast of the method, including the <c>ServerPatch</c> / <c>ServerReplace</c>
        /// paths where no local body ran.
        /// </summary>
        After = 2,

        /// <summary>Both events. Subscribe to the pair to read a before/after delta.</summary>
        Both = Before | After,
    }

    [AttributeUsage(AttributeTargets.Method)]
    public class MetaMethodAttribute : Attribute
    {
        /// <summary>
        /// RPC method alias (defaults to method name). When multiple <c>[MetaMethod]</c>
        /// declarations share the same <see cref="Alias"/>, they must differ in
        /// <see cref="Version"/>; the framework dispatches by <c>(Alias, MethodVersion)</c>
        /// tuple and routes legacy clients (MethodVersion == 0) to the lowest-versioned
        /// implementation under that alias.
        /// </summary>
        public string Alias { get; set; } = "";

        /// <summary>
        /// Method version for compatibility (0.22.0+).
        /// <para>
        /// Default <c>0</c> (legacy / unversioned) — the dispatcher treats it as the single
        /// implementation under the alias. Set explicitly (1, 2, ...) when introducing a
        /// new method body that must coexist with an older one for old clients. Each
        /// <c>(Alias, Version)</c> tuple must be unique within a service.
        /// </para>
        /// </summary>
        public int Version { get; set; }

        /// <summary>
        /// Lowest client method-version the server will still serve for this method (0.23.0+).
        /// Default <c>0</c> = serve everyone.
        /// <para>
        /// Works together with the version-fallback matching in the compatibility handshake:
        /// </para>
        /// <list type="bullet">
        ///   <item>A client whose declared <see cref="Version"/> exactly matches a version the
        ///     server still declares runs the method <b>locally</b> (its body matches a live
        ///     server surface). <c>MinCompatibleVersion</c> does NOT gate exact matches.</item>
        ///   <item>A client whose version isn't declared on the server but is <c>&gt;=
        ///     MinCompatibleVersion</c> (and arg-shape-compatible) is force-downgraded to
        ///     <see cref="ExecutionMode.ServerPatch"/> — the server runs the authoritative body
        ///     and ships a state diff, so the stale client body never executes.</item>
        ///   <item>A client whose version is <c>&lt; MinCompatibleVersion</c> is <b>rejected</b>
        ///     for this method (per-method <see cref="System.InvalidOperationException"/> on
        ///     call) — too old to serve even via patch; force the client to update.</item>
        /// </list>
        /// <para>
        /// Typical hotfix: you changed a method body in a way that diverges from deployed
        /// clients. Bump <see cref="Version"/> (the new body's version) and leave
        /// <c>MinCompatibleVersion = 0</c> — deployed clients (below the new version) auto-patch,
        /// freshly-built clients at the new version run locally, and once everyone updates the
        /// patch path naturally stops. Raise <c>MinCompatibleVersion</c> only when you want to
        /// hard-block clients below a floor rather than patch them.
        /// </para>
        /// </summary>
        public int MinCompatibleVersion { get; set; }

        public bool GenerateClientApi { get; set; } = true;

        /// <summary>Execution mode. Defaults to Optimistic (client-first).</summary>
        public ExecutionMode Mode { get; set; } = ExecutionMode.Optimistic;

        /// <summary>
        /// Allows <see cref="ExecutionMode.Optimistic"/> / <see cref="ExecutionMode.CrossOptimistic"/>
        /// on a service over an <see cref="EntityScope.Global"/> state that declares a config —
        /// otherwise a build error (<c>SHMETA_OPT_GLOBAL</c>). Global entities run every call under
        /// the server's current config version, so a client on another version replays a
        /// config-reading body differently and desyncs. Set it only when the body does not read
        /// config, or reads only values identical across every live config version.
        /// Generator-only: not part of any signature hash, no runtime effect.
        /// </summary>
        public bool AllowOptimisticOnGlobal { get; set; }

        /// <summary>
        /// If true: when local execution returns false/default, skip server call.
        /// Use for validation methods that can fail locally.
        /// </summary>
        public bool SkipServerOnFalse { get; set; }

        /// <summary>
        /// If true, EntityGrain always persists state after this method executes,
        /// regardless of the configured PersistencePolicy.
        /// Use for critical operations: purchases, currency changes, etc.
        /// </summary>
        public bool ForcePersist { get; set; }

        /// <summary>
        /// [DEPRECATED in 0.12.0] Use <c>Mode = ExecutionMode.Query</c> instead. Retained for
        /// backward compatibility; the generator accepts either form but not both on the same method.
        /// </summary>
        [System.Obsolete("Use Mode = ExecutionMode.Query instead. This bool flag will be removed in a future major version.")]
        public bool Query { get; set; }

        /// <summary>
        /// If true AND Query is true, skip EntityAccessPolicy checks for this query method.
        /// Allows reading public info from entities the caller cannot subscribe to.
        /// Ignored if Query is false.
        /// </summary>
        public bool OpenAccess { get; set; }

        /// <summary>
        /// Controls generation of a synchronous client API overload (e.g. `{Method}Sync`).
        /// Only valid for <see cref="ExecutionMode.Optimistic"/> and <see cref="ExecutionMode.LocalQuery"/>.
        /// The service method itself must have a non-Task return type.
        /// Use this in frame-critical code paths (e.g. DOTS main-thread) where the mutation must be
        /// visible in the same frame without an `await` boundary.
        /// <para><see cref="ExecutionMode.LocalQuery"/> defaults to <see cref="SyncApi.OnlySync"/> when this
        /// property is left unset (its natural API is a synchronous local-state read). An explicit value is
        /// honoured: <see cref="SyncApi.None"/> emits only the async wrapper, <see cref="SyncApi.Generate"/>
        /// emits both. For LocalQuery the async wrapper completes synchronously (no RPC) — it exists so a
        /// caller can <c>await</c> it and keep compiling if the method later moves to a server-backed mode.</para>
        /// </summary>
        public SyncApi Sync { get; set; } = SyncApi.None;

        /// <summary>
        /// What the generated sync method does when runtime conditions block synchronous execution
        /// (e.g. execution mode was overridden to Server via config). Defaults to <see cref="SyncPolicy.Throw"/>.
        /// </summary>
        public SyncPolicy SyncPolicy { get; set; } = SyncPolicy.Throw;

        /// <summary>
        /// [DEPRECATED in 0.12.0] Use <c>Mode = ExecutionMode.Signal</c> instead. Retained for
        /// backward compatibility; the generator accepts either form but not both on the same method.
        /// </summary>
        [System.Obsolete("Use Mode = ExecutionMode.Signal instead. This bool flag will be removed in a future major version.")]
        public bool Signal { get; set; }

        /// <summary>
        /// 0.26.6+ Per-method opt-in for deep state comparison between client and server. When
        /// set to anything other than <see cref="SnapshotTiming.None"/>, the generator emits
        /// state-hash logic (<c>{State}CanonicalHash</c>, independent of dictionary / hash set
        /// iteration order) on the client *ApiClient for THIS method only — other
        /// methods are unaffected. The client stamps the resulting hash on
        /// <c>RpcCallRequest.PreStateCrc</c>; the server (real or local) re-computes its own
        /// hash at the matching moment and ships full serialized state back via
        /// <c>MetaOperation.DesyncStateBytes</c> on mismatch. Client fires
        /// <c>IDesyncDiagnostics.OnDeepStateDesync</c> with both binaries.
        /// <para>
        /// <see cref="ExecutionMode.Optimistic"/> only; any other mode fails the build with
        /// <c>SHMETA_DSC_MODE</c>.
        /// </para>
        /// </summary>
        public SnapshotTiming DeepStateCheck { get; set; } = SnapshotTiming.None;

        /// <summary>
        /// Which client-side replay events the generated API client exposes for this method.
        /// Default <see cref="ReplayEvents.None"/> — declare what the UI subscribes to.
        /// <code>
        /// [MetaMethod(ReplayEvents = ReplayEvents.Both)]
        /// void Buy(int itemId);
        ///
        /// shop.OnBuy_Replaying += a => _before = state.Coins;   // pre-change value
        /// shop.OnBuy_Replayed  += a => Tween(_before, state.Coins);
        /// </code>
        /// </summary>
        public ReplayEvents ReplayEvents { get; set; } = ReplayEvents.None;

        /// <summary>
        /// Per-method metric series opt-in / opt-out; <see cref="MetaMetrics.Default"/> inherits
        /// <see cref="MetaServiceAttribute.Metrics"/>. Not part of any signature hash —
        /// changing it never invalidates client compatibility.
        /// </summary>
        public MetaMetrics Metrics { get; set; } = MetaMetrics.Default;

        /// <summary>
        /// The entity applies each call of this method at most once, even when the client resends it
        /// after a lost response or a lost session. Every call carries a key that survives sessions;
        /// the entity keeps, per player, the highest key it applied — in the same storage write as the
        /// call's effect — and answers a repeat without running it. That makes it safe to keep these
        /// calls when the session is lost and resend them in the new one
        /// (<c>MetaClientOptions.PendingOnSessionLost = ResendIdempotent</c>).
        /// <para>
        /// <see cref="ExecutionMode.Optimistic"/> and <see cref="ExecutionMode.CrossOptimistic"/> only;
        /// any other mode fails the build. An explicit value overrides
        /// <see cref="MetaServiceAttribute.Idempotent"/>.
        /// </para>
        /// <para>
        /// A call that changes other entities is applied once on each of them. For that the entity and
        /// every entity it changes are written to storage at once, whatever their persistence policy.
        /// </para>
        /// </summary>
        public bool Idempotent { get; set; }
    }

    /// <summary>
    /// Marks a method on a [MetaServiceImpl] class as a state initializer.
    /// Called during EntityGrain activation with the current state version.
    /// <para>
    /// Two signatures are supported:
    /// </para>
    /// <list type="bullet">
    ///   <item><c>Task&lt;int&gt; Init(int version)</c> — receives current schema version.</item>
    ///   <item><c>Task&lt;int&gt; Init(int version, int targetVersion)</c> — also receives the
    ///   target schema. A fresh entity (version == 0) gets a single call whose target is the
    ///   highest <see cref="MetaStateVersionAttribute.StateVersion"/> the triggering client's configs
    ///   satisfy (1 when no <c>[MetaStateVersion]</c> is declared) — build the current shape and
    ///   return target. A persisted entity gets one call per remaining step with target = that
    ///   step's <see cref="MetaStateVersionAttribute.StateVersion"/>. If a call returns less than
    ///   target, the remaining steps still run.</item>
    /// </list>
    /// Every call sees the configs resolved for the client that triggered it, never a historical
    /// threshold branch. Returns the new version number to persist.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public class MetaInitAttribute : Attribute
    {
    }

    /// <summary>
    /// Marks a <c>[MetaMethod]</c> as exempt from lazy schema migration. When the method is
    /// invoked on an entity whose state schema is below the current required version, the
    /// framework will <b>not</b> trigger a <c>[MetaInit]</c> migration — the method runs against
    /// whatever schema is currently persisted.
    /// <para>
    /// Use for cross-entity "administrative" calls (e.g. inbox/gift sending) that must work on
    /// entities owned by clients on older config branches without forcing a migration the
    /// receiver hasn't asked for. The method body is responsible for being schema-tolerant.
    /// </para>
    /// <para>
    /// While this method runs, each config named by a <see cref="MetaStateVersionAttribute"/>
    /// gate is pinned to the branch that matches the entity's current state schema (per the
    /// inverse of the gate thresholds), not the latest provider version.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class NoMigrateAttribute : Attribute
    {
    }

    /// <summary>
    /// Caps lazy schema migration for this method. If the entity's state schema is below
    /// <see cref="StateVersion"/>, the framework migrates only up to <see cref="StateVersion"/>
    /// before dispatching — never beyond. If the schema is already at or above
    /// <see cref="StateVersion"/>, no migration runs (the method may still observe a higher schema).
    /// <para>
    /// Use when a release intentionally raises the floor for a specific operation (e.g. a new
    /// feature path requires schema ≥ 2) without forcing a full migration to whatever the
    /// current latest schema is.
    /// </para>
    /// <para>
    /// Conflicts with <see cref="NoMigrateAttribute"/> on the same method (compile-time error).
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class MinStateVersionAttribute : Attribute
    {
        public int StateVersion { get; }

        public MinStateVersionAttribute(int stateVersion)
        {
            StateVersion = stateVersion;
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class MetaServiceImplAttribute : Attribute
    {
        public Type ServiceInterface { get; }
        public Type StateType { get; }
        public Type[] Dependencies { get; }

        /// <summary>
        /// When true, the generator produces an additional PatchTracked copy of this service class.
        /// The copy routes all State access through PatchWrapper, enabling field-level desync detection
        /// by comparing patch CRCs between server and client.
        /// <para>
        /// <b>Experimental.</b> The copy is a rewrite of this class against a wrapper-typed
        /// <c>State</c>, and not every service body takes it cleanly — some fail to compile, some
        /// compile but record a patch the server did not, reporting a desync in the diagnostics
        /// rather than in the game. That is why this is per service: one that misbehaves can be left
        /// out without disturbing the rest of the build.
        /// </para>
        /// <para>
        /// Generating the copy does not switch detection on. Who the analysis runs for is decided
        /// separately by <c>EntityGrainOptions.DeepDesyncMode</c>; a service without this attribute
        /// stays silent whatever that says, because its generated client has no comparison to run.
        /// </para>
        /// </summary>
        public bool DeepDesync { get; set; }

        public MetaServiceImplAttribute(Type serviceInterface, Type stateType, params Type[] dependencies)
        {
            ServiceInterface = serviceInterface;
            StateType = stateType;
            Dependencies = dependencies;
        }
    }

    /// <summary>
    /// Marks an interface as a contract a meta service can inherit, so server code can address
    /// that service through the contract instead of naming the game's service type.
    /// </summary>
    /// <remarks>
    /// The generator emits an awaitable mirror, <c>I{Contract}ServerApi</c>, into the contract's
    /// own assembly — a `void OnX(TEvent)` member becomes `Task OnXAsync(string entityId, TEvent)`.
    /// Inject the mirror and call any entity through it; the implementation is generated into the
    /// assembly of whichever service inherits the contract and registered in DI.
    /// <para>
    /// The mirror has to live beside the contract because its consumer is code that cannot
    /// reference the game — a framework grain delivering into a player's entity, say. That is the
    /// whole reason this exists rather than server code just calling
    /// <c>GetServerApi&lt;IGameService&gt;(...)</c> directly.
    /// </para>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Interface)]
    public class MetaServiceContractAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Interface)]
    public class ServerMetaServiceAttribute : Attribute
    {
        // Marker for services that run on Server and Replay on Client
    }

    /// <summary>
    /// Marks an interface as a stateless meta service: no <c>[SharedState]</c>, no entity,
    /// no dispatcher — resolution only requires materializing the linked <see cref="ConfigType"/>.
    /// <para>
    /// Two resolution paths:
    /// </para>
    /// <list type="bullet">
    /// <item>From inside any <c>[MetaServiceImpl]</c>: declare the interface as a dependency and
    /// the generator emits <c>GetI{Iface}Async()</c>, which resolves <see cref="ConfigType"/>
    /// via <see cref="SharedMeta.Server.Core.IMetaConfigProvider{TConfig}"/> and constructs the
    /// impl. Server-only — same constraint as multi-config sibling resolution, because config
    /// materialization is async DI-backed and cannot run during client-side synchronous replay.
    /// Only callable from methods running <c>Mode = Server</c> / <c>ServerReplace</c> /
    /// <c>ServerPatch</c>.</item>
    /// <item>Directly from <c>MetaClient</c>, without subscribing to any entity: the generator
    /// emits a <c>client.GetI{Iface}Async()</c> extension that resolves the config version via a
    /// lightweight non-entity RPC, then materializes it through the registered
    /// <c>IClientMetaConfigProvider&lt;TConfig&gt;</c>.</item>
    /// </list>
    /// <para>
    /// The paired <see cref="StatelessMetaServiceImplAttribute"/> impl receives only a typed
    /// <c>Config</c> property — no <c>Context</c>, no <c>Random</c>, no <c>ServerTimeTicks</c>,
    /// no dependencies. It is a pure function of <c>(Config, method args)</c> by design.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Interface)]
    public class StatelessMetaServiceAttribute : Attribute
    {
        /// <summary>The <c>[MetaConfig]</c> type this service resolves. Required.</summary>
        public Type ConfigType { get; }

        public StatelessMetaServiceAttribute(Type configType)
        {
            ConfigType = configType;
        }
    }

    /// <summary>
    /// Marks the implementation class of a <see cref="StatelessMetaServiceAttribute"/> interface.
    /// Must be <c>partial</c> — the generator injects a typed <c>Config</c> property (matching
    /// the interface's <see cref="StatelessMetaServiceAttribute.ConfigType"/>) into a sibling
    /// partial. No other members are injected.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class StatelessMetaServiceImplAttribute : Attribute
    {
        /// <summary>The <see cref="StatelessMetaServiceAttribute"/>-marked interface this class implements.</summary>
        public Type ServiceInterface { get; }

        public StatelessMetaServiceImplAttribute(Type serviceInterface)
        {
            ServiceInterface = serviceInterface;
        }
    }

    /// <summary>
    /// Defines a trigger that executes a method when a condition is met after another method completes.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public class TriggerAttribute : Attribute
    {
        /// <summary>
        /// The method name that triggers this check.
        /// </summary>
        public string On { get; set; } = "";
        
        /// <summary>
        /// Boolean method name to check. If true, the marked method is executed.
        /// </summary>
        public string Condition { get; set; } = "";
    }

    /// <summary>
    /// Marks a transformer class. By default the generator discovers it at compile time and
    /// applies it to every parameter of its complex type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class TransformerAttribute : Attribute
    {
        /// <summary>
        /// The transformer needs DI. Such a transformer is never applied: generated call sites
        /// use one shared parameterless instance, and the client has no container to resolve from.
        /// </summary>
        [Obsolete("A transformer with UseResolver = true is never applied: generated call sites use one shared parameterless instance. Remove the flag and drop the DI dependency.")]
        public bool UseResolver { get; set; } = false;

        /// <summary>
        /// Exclude from discovery; the transformer applies only where a parameter names it with
        /// <see cref="TransformAttribute"/>.
        /// </summary>
        public bool NoAutoRegister { get; set; } = false;
    }

    /// <summary>
    /// Explicitly specify a transformer for a method parameter.
    /// Overrides compile-time discovery.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    public class TransformAttribute : Attribute
    {
        public Type TransformerType { get; }

        /// <summary>Use specific transformer type.</summary>
        public TransformAttribute(Type transformerType) => TransformerType = transformerType;
    }

    /// <summary>
    /// Explicitly skip transformation for a method parameter.
    /// Use this to disable auto-discovery for a specific parameter.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    public class SkipTransformAttribute : Attribute
    {
    }

    /// <summary>
    /// Serializer type for code generation.
    /// Controls how the generator produces serialization code.
    /// </summary>
    public enum SerializerType
    {
        /// <summary>
        /// Auto-detect serializer from referenced assemblies.
        /// Checks for MemoryPack first, falls back to generic IPayloadWriter.
        /// </summary>
        Auto = 0,

        /// <summary>
        /// Generate MemoryPack-specific code using ref struct writers.
        /// Requires MemoryPack package reference.
        /// </summary>
        MemoryPack = 1,

        /// <summary>
        /// Generate generic code using IPayloadWriter interface.
        /// Works with any serializer implementing IMetaSerializer.
        /// </summary>
        Generic = 2
    }

    /// <summary>
    /// First method id of this assembly's <c>GameMethodIds</c>. Needed only when one process (a
    /// server, a client, or a shared assembly referencing another) loads more than one assembly
    /// with <c>[MetaService]</c> interfaces: their ids are compile-time constants, so each
    /// assembly must number its methods in its own range. Without it the range starts at 0.
    /// </summary>
    /// <remarks>
    /// Ranges may move between releases: client and server ids are matched by
    /// (service, alias, version) at the handshake, never by number. A build that sees two
    /// overlapping ranges fails with <c>SHMETA_ID_RANGE</c>.
    /// </remarks>
    /// <example>
    /// [assembly: SharedMeta.Core.MetaMethodIdRange(1000)]
    /// </example>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MetaMethodIdRangeAttribute : Attribute
    {
        public ushort Start { get; }
        public MetaMethodIdRangeAttribute(ushort start) => Start = start;
    }

    /// <summary>
    /// Emitted by the generator on every assembly with <c>[MetaService]</c> interfaces — do not
    /// apply by hand. Lets an assembly that references it check method-id ranges and namespace
    /// clashes, and find its <c>GameServiceDiscoveryBase</c>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MetaServiceAssemblyAttribute : Attribute
    {
        /// <summary>First method id the assembly uses.</summary>
        public ushort FirstMethodId { get; }
        /// <summary>Number of method ids, contiguous from <see cref="FirstMethodId"/>.</summary>
        public ushort MethodCount { get; }
        /// <summary>Namespace of the assembly's <c>GameServiceDiscoveryBase</c>.</summary>
        public string DiscoveryNamespace { get; }
        /// <summary>
        /// Namespaces of the assembly's <c>[MetaService]</c> interfaces — where its per-assembly
        /// generated types (<c>GameMethodIds</c>, discovery, client aggregates) live.
        /// </summary>
        public string[] ServiceNamespaces { get; }

        public MetaServiceAssemblyAttribute(ushort firstMethodId, ushort methodCount, string discoveryNamespace,
            params string[] serviceNamespaces)
        {
            FirstMethodId = firstMethodId;
            MethodCount = methodCount;
            DiscoveryNamespace = discoveryNamespace;
            ServiceNamespaces = serviceNamespaces ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// Specifies the serializer type for code generation.
    /// Apply to the assembly to control generated serialization code.
    /// If not specified, auto-detection is used (MemoryPack if available, otherwise Generic).
    /// </summary>
    /// <example>
    /// [assembly: SharedMeta.Core.MetaSerializer(SharedMeta.Core.SerializerType.MemoryPack)]
    /// </example>
    [AttributeUsage(AttributeTargets.Assembly)]
    public class MetaSerializerAttribute : Attribute
    {
        /// <summary>
        /// The serializer type to use for code generation.
        /// </summary>
        public SerializerType Type { get; }

        public MetaSerializerAttribute(SerializerType type)
        {
            Type = type;
        }
    }

    /// <summary>
    /// 0.22.0+ Project-level opt-out for the compatibility-negotiation generator features
    /// (client signature emit, capabilities gate in <c>*ApiClient</c>, force-ServerPatch
    /// routing). Default is <see cref="Enabled"/> = <c>true</c> — the generator emits the
    /// full negotiation surface, the runtime behaviour stays no-op until the consumer
    /// wires up the registry (so an unused negotiation is essentially free).
    /// <para>
    /// Apply this on a project's assembly with <c>Enabled = false</c> when you've decided
    /// not to use compatibility negotiation at all and want to drop the generated code from
    /// your build. The generator emits empty / no-op fallbacks in that mode.
    /// </para>
    /// <para>Example:</para>
    /// <code>
    /// [assembly: SharedMeta.Core.SharedMetaCompatibilityOptions(Enabled = false)]
    /// </code>
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class SharedMetaCompatibilityOptionsAttribute : Attribute
    {
        /// <summary>
        /// When <c>true</c> (default), the generator emits client signature + capabilities
        /// gate machinery. When <c>false</c>, those emits are skipped — generated client
        /// code never consults capabilities, and <c>GameServiceDiscoveryBase.ClientSignature</c>
        /// is still emitted but with an empty <see cref="SharedMeta.Core.Transport.MetaClientSignature.KnownMethods"/>
        /// list (so the type is still resolvable for opt-in test scaffolding).
        /// </summary>
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// How much of a result value the generated desync diagnostics print.
    /// </summary>
    public enum DesyncValueDetail
    {
        /// <summary>
        /// Dump every public member, recursing into nested types and listing collection
        /// elements (bounded — 3 levels deep, 8 elements per collection).
        /// </summary>
        Full = 0,

        /// <summary>
        /// Dump scalar members only. Nested types collapse to <c>&lt;TypeName&gt;</c> and
        /// collections to an element count. Keeps desync log lines short on states whose
        /// result DTOs carry large graphs.
        /// </summary>
        Short = 1,
    }

    /// <summary>
    /// Project-level knobs for generated diagnostics.
    /// <para>Example:</para>
    /// <code>
    /// [assembly: SharedMeta.Core.SharedMetaDiagnosticsOptions(DesyncValues = SharedMeta.Core.DesyncValueDetail.Short)]
    /// </code>
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class SharedMetaDiagnosticsOptionsAttribute : Attribute
    {
        /// <summary>
        /// Detail level of result values in desync log lines and
        /// <see cref="SharedMeta.Core.Diagnostics.DesyncException"/> messages.
        /// Default <see cref="DesyncValueDetail.Full"/>.
        /// <para>
        /// The generator emits a per-type formatter for every method result type, because
        /// the default <c>object.ToString()</c> prints only a type name — the two sides of a
        /// desync then look identical in the log while their bytes differ. Types that
        /// override <c>ToString()</c> (records included) keep their own rendering.
        /// </para>
        /// </summary>
        public DesyncValueDetail DesyncValues { get; set; } = DesyncValueDetail.Full;
    }

    /// <summary>
    /// Restricts a method to callers holding at least one of the named permissions. Permissions
    /// are entitlements of the account — <c>Cheat</c>, <c>Admin</c>, <c>Support</c> — resolved
    /// server-side per player and never writable from shared game logic.
    /// </summary>
    /// <remarks>
    /// On an interface the requirement applies to every method it declares; a method's own
    /// attribute replaces the interface's rather than adding to it, so a single method can be
    /// opened up or tightened without splitting the service.
    /// <para>
    /// Deliberately NOT the tool for in-game roles (clan leader, officer, party host). Those are
    /// properties of a (player, entity) pair, they live in the entity's own state, and they change
    /// as a result of game logic — so they belong in a check against that state, which both sides
    /// evaluate identically and replay reproduces. A permission is an account-level fact with a
    /// different source of truth, a different lifetime, and a write path players must never reach.
    /// </para>
    /// <code>
    /// [RequirePermission("Cheat")]
    /// void GrantGold(int amount);
    ///
    /// [RequirePermission("Admin", "Moderator")]   // any one of them suffices
    /// void MuteMember(string playerId, int minutes);
    /// </code>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Interface)]
    public sealed class RequirePermissionAttribute : Attribute
    {
        /// <summary>Permissions accepted for this method. Holding any one of them admits the call.</summary>
        public string[] Permissions { get; }

        public RequirePermissionAttribute(params string[] permissions)
        {
            Permissions = permissions ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// The permissions this game recognizes. Optional: without it any string is accepted, and a
    /// typo silently becomes a permission nobody holds — a method no caller can ever reach.
    /// Declared, it turns that typo into a build error naming the method.
    /// <para>Example:</para>
    /// <code>
    /// [assembly: SharedMeta.Core.DeclaredPermissions("Cheat", "Admin", "Support")]
    /// </code>
    /// </summary>
    /// <remarks>
    /// Order is irrelevant. The server assigns each permission a bit by sorted position over the
    /// union of every name it knows, so adding or rearranging declarations never moves an existing
    /// permission's bit — and that bit is server-internal, computed from the server's own build and
    /// never shipped for a client to index into.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class DeclaredPermissionsAttribute : Attribute
    {
        /// <summary>Permission names declared by this attribute instance.</summary>
        public string[] Permissions { get; }

        public DeclaredPermissionsAttribute(params string[] permissions)
        {
            Permissions = permissions ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// Marks a method generated by SharedMeta.Generator as the counterpart of a specific
    /// <c>[MetaMethod]</c> on a <c>[MetaService]</c> interface.
    /// <para>
    /// Emitted on every method produced by the source generator that mirrors a user-declared
    /// <c>[MetaMethod]</c> — across all execution modes (Async / Sync / Signal / Query) and
    /// all generated client classes (<c>{Service}ApiClient</c>, <c>{Service}EntityQueryApi</c>,
    /// <c>{Service}EntityRecorder</c>, <c>{Service}LocalEntityCaller</c>,
    /// <c>{Service}EntityReplayer</c>, plus the <c>{Interface}EntityCaller</c> proxy
    /// interface).
    /// </para>
    /// <para>
    /// Tooling (e.g. the SharedMeta Rider plugin) reads this attribute to bridge
    /// "Find Usages" between the user-authored interface method and every generated
    /// counterpart, without depending on naming conventions.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class GeneratedFromMetaMethodAttribute : Attribute
    {
        /// <summary>The original <c>[MetaService]</c> interface type.</summary>
        public Type ServiceInterface { get; }

        /// <summary>
        /// The original <c>[MetaMethod]</c> name as declared on the interface
        /// (without any <c>Async</c> / <c>Sync</c> / <c>Signal</c> suffix added by the
        /// generator).
        /// </summary>
        public string MethodName { get; }

        public GeneratedFromMetaMethodAttribute(Type serviceInterface, string methodName)
        {
            ServiceInterface = serviceInterface;
            MethodName = methodName;
        }
    }

    /// <summary>
    /// Declares a state schema migration breakpoint on an <see cref="ISharedState"/> class.
    ///
    /// A client may bring an entity to schema N only when its resolved configs meet every
    /// condition for N (AND semantics across attributes with the same <see cref="StateVersion"/>).
    /// A fresh entity is initialized directly at the highest such schema with one <c>[MetaInit]</c>
    /// call; a persisted one receives one call per unprocessed step in ascending order. All calls
    /// run under the triggering client's configs — the threshold gates, it is not the config used.
    ///
    /// Only declare breakpoints — points where the schema actually changes.
    /// Config bumps that require no schema change need no entry.
    ///
    /// Example:
    /// <code>
    /// [MetaStateVersion(2, "2.1", typeof(ExpeditionConfig))]   // schema 2 when config >= 2.1
    /// [MetaStateVersion(3, "3.1", typeof(ExpeditionConfig))]   // schema 3 when BOTH reach threshold
    /// [MetaStateVersion(3, "1.4", typeof(SeasonConfig))]
    /// public partial class ProfileState : ISharedState { ... }
    /// </code>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public class MetaStateVersionAttribute : Attribute
    {
        /// <summary>The target state schema version this migration step produces.</summary>
        public int StateVersion { get; }

        /// <summary>
        /// Minimum config version (Major.Minor) that triggers this schema transition.
        /// Format: "Major.Minor" — e.g. "2.1".
        /// </summary>
        public string MinConfigVersion { get; }

        /// <summary>
        /// The <c>[MetaConfig]</c> type whose resolved version this threshold reads. A
        /// <see cref="ServiceConfigAttribute"/> of some service on the state, or a config served
        /// to the entity's providers through this declaration alone.
        /// </summary>
        public Type ConfigType { get; }

        /// <summary>
        /// When <c>true</c> (0.22.0+), this schema step represents a STRUCTURAL change to
        /// the persisted state — old clients cannot deserialize / reason about the new
        /// shape. The framework rejects subscribe attempts from clients whose resolved
        /// config is below this threshold's <see cref="MinConfigVersion"/> with
        /// <see cref="IncompatibleFeatureException"/>; the client UI is expected to surface
        /// a non-blocking "update required for this entity" notification.
        /// <para>
        /// Default <c>false</c>: schema bumps are treated as backward-compatible — the new
        /// shape is a superset (additive fields tolerated by MemoryPack
        /// <c>GenerateType.VersionTolerant</c> / MessagePack key-based deserialization).
        /// Old clients still subscribe, miss any new fields they don't know about, and the
        /// game keeps progressing for them.
        /// </para>
        /// </summary>
        public bool Breaking { get; set; }

        public MetaStateVersionAttribute(int stateVersion, string minConfigVersion, Type configType)
        {
            StateVersion = stateVersion;
            MinConfigVersion = minConfigVersion;
            ConfigType = configType;
        }
    }
}
