using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Core.Network;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Server;
using SharedMeta.Server.Core.Session;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Context implementation for IMetaProvider.
    /// </summary>
    internal class MetaProviderContext : IMetaProviderContext
    {
        public string EntityId { get; }
        public IMetaSerializer Serializer { get; }
        public IGrainFactory GrainFactory { get; }
        public ILogger? Logger { get; }
        public byte[]? NamedRandomsBytes { get; }

        public MetaProviderContext(string entityId, IMetaSerializer serializer, IGrainFactory grainFactory,
            ILogger? logger = null, byte[]? namedRandomsBytes = null)
        {
            EntityId = entityId;
            Serializer = serializer;
            GrainFactory = grainFactory;
            Logger = logger;
            NamedRandomsBytes = namedRandomsBytes;
        }
    }

    /// <summary>
    /// Thin entity grain wrapper with persistent state.
    /// Delegates all business logic to IMetaProvider.
    /// State, subscribers, and sequence numbers survive deactivation/reactivation.
    /// </summary>
    /// <typeparam name="TState">The state type.</typeparam>
    public class EntityGrain<TState> : Grain, IEntityGrain<TState>
        where TState : class, ISharedState, new()
    {
        private readonly IPersistentState<EntityGrainState<TState>> _persistentState;
        private readonly IPersistentState<EntitySubscribersState> _subscribersState;
        private readonly IMetaProviderFactory<TState> _providerFactory;
        private readonly IMetaSerializer _serializer;
        private readonly ILogger _logger;
        private readonly EntityGrainOptions _options;
        private readonly IEntityGrainResolver _entityGrainResolver;
        private readonly IExecutionModeProvider? _executionModeProvider;
        private readonly IConfigVersionResolver? _configVersionResolver;
        // Resolves capabilities from the caller's signature hash at Subscribe time.
        // Null = host hasn't wired negotiation; grain stays in pass-through mode.
        private readonly IClientSignatureRegistry? _signatureRegistry;

        private IMetaProvider<TState>? _provider;

        // 0.25.1+: typed alias for _provider when it's a MetaProviderBase<TState>, set once in
        // OnActivateAsync. The cross-entity instance-method handlers (HandleCrossEntityCallAsync
        // etc.) read it to short-circuit self-targeting calls via HandleNestedCallAsync without
        // re-casting on every cross-entity hop.
        private MetaProviderBase<TState>? _activeProviderBase;

        // Per-activation scratch pool + grain-scoped serializer. All intermediate Pack(value)
        // calls inside HandleCallAsync / SubscribeAsync write into
        // this pool's byte[] and return ROM slices — no per-call GC alloc. Reset before each
        // grain method entry; the rom slices from the previous call become invalid then.
        private readonly Memory.ScratchBufferPool _scratchPool = new(initialCapacity: 8192);
        private SharedMeta.Server.Core.Memory.GrainScopedSerializer? _scopedSerializer;

        // Cached once in OnActivateAsync — GetPrimaryKeyString allocates a fresh
        // string on every call and hot paths read this 5-10× per RPC.
        private string _entityId = string.Empty;

        // Persistence policy tracking
        private int _requestsSinceLastSave;
        private DateTime _lastSaveTime = DateTime.UtcNow;
        private bool _isDirty;

        /// <summary>
        /// Runtime grain references for subscribers.
        /// Reconstructed from persisted PlayerId on activation.
        /// </summary>
        private readonly Dictionary<string, ISessionManagerReference> _subscriberRefs = new();

        // Force-ServerPatch refcounts aggregated across active subscribers. HandleCallAsync
        // consults these to activate patch tracking on dispatches whose declared mode isn't
        // ServerPatch, so the broadcast carries both replay and patch and per-subscriber
        // tailoring can ship only what each player needs.
        //
        // Two granularities, OR'd at dispatch time:
        //   Method-level — driven by per-subscriber capabilities (MinCompatibleVersion).
        //   Service-level — driven by per-entity ConfigStructureBoundary effects.
        //
        // Per-subscriber contribution snapshots so Unsubscribe decrements deterministically
        // without re-asking the session.
        //
        // 0.24.0+ Method-level refcounts are indexed by server-side global MethodId rather
        // than a (Service, Alias, Version) string tuple — ~200 bytes for 100 methods vs
        // ~6 KB of dictionary overhead, and ContainsKey on the RPC hot path becomes a single
        // bounds check + int read. Lazily allocated on first subscribe (depends on signature).
        private int[]? _forcePatchMethodRefs;
        private readonly Dictionary<string, List<ushort>> _subscriberForcePatchContributions = new();
        private readonly Dictionary<string, int> _forcePatchServiceRefs = new();
        private readonly Dictionary<string, List<string>> _subscriberForcePatchServiceContributions = new();

        public EntityGrain(
            [PersistentState("entity", "Default")] IPersistentState<EntityGrainState<TState>> persistentState,
            [PersistentState("entitySubscribers", EntitySubscriptionStorage.ProviderName)] IPersistentState<EntitySubscribersState> subscribersState,
            IMetaProviderFactory<TState> providerFactory,
            IMetaSerializer serializer,
            ILogger<EntityGrain<TState>> logger,
            IOptions<EntityGrainOptions> options,
            IEntityGrainResolver entityGrainResolver,
            MetaServerSignature serverSignature,
            IExecutionModeProvider? executionModeProvider = null,
            IConfigVersionResolver? configVersionResolver = null,
            IClientSignatureRegistry? signatureRegistry = null,
            SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry? telemetry = null,
            SharedMeta.Server.Core.Diagnostics.IMetaCallTap? callTap = null)
        {
            _telemetry = telemetry ?? SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry.Default;
            _callTap = callTap;
            _persistentState = persistentState ?? throw new ArgumentNullException(nameof(persistentState));
            _subscribersState = subscribersState ?? throw new ArgumentNullException(nameof(subscribersState));
            _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _entityGrainResolver = entityGrainResolver ?? throw new ArgumentNullException(nameof(entityGrainResolver));
            _executionModeProvider = executionModeProvider;
            _configVersionResolver = configVersionResolver;
            _serverSignature = serverSignature;
            _signatureRegistry = signatureRegistry;
        }

        // ConfigBoundaries + service-to-config bindings. Null = host hasn't wired
        // MetaServerSignature in DI; Subscribe emits no per-entity capability overlay.
        private readonly MetaServerSignature _serverSignature;

        private readonly SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry _telemetry;
        private readonly SharedMeta.Server.Core.Diagnostics.IMetaCallTap? _callTap;

        private SharedMeta.Server.Core.Telemetry.MethodTags TagsOf(ushort methodId)
            => _telemetry.GetTags(_serverSignature, methodId);

        /// <summary>
        /// Opens this grain hop's telemetry: span child of the incoming trace (the call's
        /// TraceParent; the request context on the subscribe path; a fresh trace for calls with
        /// none — ServerApi, timers), call context, log scope. Cross-entity calls made inside read
        /// the hop's trace from <c>MetaCallContext.Current</c> into their own RpcCall.
        /// </summary>
        private SharedMeta.Server.Core.Telemetry.TelemetryScope StartHop(
            string spanName, string op, SharedMeta.Server.Core.Telemetry.MethodTags? tags, string? callerId,
            string? traceParent)
            => SharedMeta.Server.Core.Telemetry.TelemetryScope.Start(
                spanName, System.Diagnostics.ActivityKind.Internal,
                SharedMeta.Server.Core.Telemetry.TelemetryScope.ResolveIncoming(traceParent),
                _logger, _telemetry.Options.LogScopes,
                op,
                playerId: callerId,
                entityId: _entityId,
                stateType: typeof(TState).Name,
                service: tags?.ServiceName,
                method: tags?.MethodName);

        public override async Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _entityId = this.GetPrimaryKeyString();   // cache once for the grain lifetime
            var entityId = _entityId;
            var state = _persistentState.State;

            _logger.EntityGrainActivated(typeof(TState).Name, entityId);

            SharedMeta.Server.Core.Telemetry.MetricEvents.Grain.Activated(typeof(TState).Name);

            var subscribers = Subscribers;
            _logger.EntityStateLoaded(typeof(TState).Name, entityId, subscribers.Count, state.EntitySequenceNumber);

            // Prune expired subscribers. LastActiveUtc is refreshed on graceful deactivation, so this
            // removes entries left behind by a crash, not live subscribers of an idle entity.
            var cutoff = DateTime.UtcNow - _options.SubscriberTtl;
            var expired = subscribers.Where(kv => kv.Value.LastActiveUtc < cutoff).Select(kv => kv.Key).ToList();
            if (expired.Count > 0)
            {
                foreach (var playerId in expired)
                    subscribers.Remove(playerId);

                _logger.ExpiredSubscribersPruned(entityId, expired.Count);
                await WriteSubscribersAsync();
            }

            // Before provider init so [MetaInit] and migrations see the normalized state.
            var normalizedOnLoad = state.UserState is IStateLoadedHook loadedHook
                && loadedHook.OnLoadedFromStorage();

            // Create and initialize provider with persisted state
            _provider = _providerFactory.Create();

            // Wire execution mode provider and cross-entity call handlers.
            // 0.25.1+: extracted from local lambdas to instance method-group references so each
            // OnActivateAsync skips the four delegate-closure allocations and stack traces show
            // named frames (HandleCrossEntityCallAsync etc.) instead of `<>c__DisplayClass…`.
            if (_provider is MetaProviderBase<TState> providerBase)
            {
                providerBase.ExecutionModeProvider = _executionModeProvider;
                providerBase.CallTap = _callTap;
                providerBase.SeedEntitySequence(state.EntitySequenceNumber);
                _activeProviderBase = providerBase;
                providerBase.EntityCallHandler = HandleCrossEntityCallAsync;
                providerBase.EntityQueryHandler = HandleCrossEntityQueryAsync;
                providerBase.EntityCallOneWayHandler = HandleCrossEntityOneWayAsync;
                providerBase.EntityStateHandler = LoadCrossEntityStateAsync;
                providerBase.SaveStateHandler = ForcePersistStateAsync;
                providerBase.TriggerForcePatchQuery = IsMethodForcePatched;

                // 0.24.0+ Forward the server signature so the provider can do reverse
                // methodId → (Service, Alias, Version) resolution for diagnostics. Trigger
                // method ids no longer need a runtime lookup — the dispatcher emits
                // GameMethodIds constants directly into DispatchResult.TriggersToExecute.
                if (_serverSignature != null)
                {
                    providerBase.ServerSignature = _serverSignature;
                }

                // Forward optional global seed factory so MetaProviderBase.CreateFreshRandomSeed
                // can mix in non-deterministic entropy when host opts in. Must be set BEFORE
                // Initialize() — Initialize seeds fresh randoms during its body.
                providerBase.FreshRandomSeedFactory = _options.FreshRandomSeedFactory;
            }

            // Wrap the silo-singleton IMetaSerializer with a per-grain GrainScopedSerializer
            // that routes Pack<T>(T) through this grain's scratch pool — every intermediate
            // serialization (dispatcher result, patch tree, state pack, triggers) goes into
            // pool-rented memory instead of allocating a fresh byte[] per call.
            _scopedSerializer = new Memory.GrainScopedSerializer(_serializer, _scratchPool);
            var context = new MetaProviderContext(entityId, _scopedSerializer, GrainFactory, _logger, state.NamedRandomsBytes);
            _provider.Initialize(context, state.UserState, state.ServerRandomBytes, state.OptimisticRandomBytes);

            // Silo-wide deep desync activation. Always applied — the mode has a real default
            // (PerPlayer), so there is no "unset" case for the provider to fall back on.
            if (_provider is MetaProviderBase<TState> ddProvider)
                ddProvider.DeepDesyncMode = _options.DeepDesyncMode;

            // Seed the provider's schema version from persisted state.Version so the
            // fresh-entity-floor rule doesn't re-run [MetaInit] on every activation.
            // Migration itself is deferred to Subscribe/HandleCall (client version unknown here).
            if (_provider is MetaProviderBase<TState> seedProvider)
                seedProvider.SeedSchemaVersion(state.Version);

            // [MetaInit] migration is intentionally NOT run here. The client triggering
            // activation isn't known yet, so we can't pick a config branch to migrate to.
            // Migration is deferred to SubscribeAsync (capped to subscriber's branch) and
            // HandleCallAsync (lazy, capped to call.CallerClientVersion). Fresh entities
            // run base init through the same path via the "fresh entity floor" rule.

            // Restore surviving subscribers through the subscribe-time registration so broadcast
            // targets and both force-patch granularities come back without the client re-subscribing.
            // After provider init: the service-level overlay reads the provider's config versions.
            foreach (var (playerId, sub) in subscribers.ToList())
            {
                try
                {
                    // Pins are runtime-only and died with the old activation. A surviving subscriber
                    // is still running under the branch it pinned, so the first one re-pins as its
                    // subscribe did — otherwise lazy migration could move the state off that branch.
                    if (_provider is MetaProviderBase<TState> mpbPin && mpbPin.Scope != EntityScope.Global
                        && mpbPin.ActiveConfigPins.Count == 0)
                        mpbPin.EstablishConfigPinsFromClientVersion(sub.ClientVersion);

                    await RegisterSubscriberAsync(playerId, GrainFactory.GetGrain<ISessionManagerReference>(playerId),
                        sub.ClientVersion, sub.ClientSignatureHash, ComputePerEntityCapabilities(sub.ClientVersion, out _));
                    _logger.SubscriberRestored(entityId, playerId);
                }
                catch (Exception ex)
                {
                    // A stale record (no version, its config branch unpublished since) must not keep
                    // the entity from activating. Dropped: the client resubscribes or gets a
                    // structured refusal on its next call.
                    Subscribers.Remove(playerId);
                    _logger.LogWarning(ex, "[EntityGrain] Dropped persisted subscriber {PlayerId} of {EntityId}: its config could not be resolved", playerId, entityId);
                }
            }

            ResetPersistenceTracking();

            // Persist the normalization on deactivation so stored records converge. Skipped for
            // an entity without a record — an activation with no calls must not create one.
            if (normalizedOnLoad && _persistentState.RecordExists)
                _isDirty = true;

            await base.OnActivateAsync(cancellationToken);
        }

        public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            var entityId = _entityId;
            _logger.EntityGrainDeactivating(typeof(TState).Name, entityId);

            _provider?.OnDeactivating();

            // Only persist if there were actual player interactions
            if (_isDirty)
            {
                SyncAppliedMarks();
                await _persistentState.WriteStateAsync();
                _logger.EntityStatePersisted(entityId);
            }

            // Subscribers outlive this activation (idle collection, rebalancing) and the next one
            // restores them from this record. Stamp them as live now: their LastActiveUtc tracks
            // calls, and an entity idle long enough to be collected would otherwise come back with
            // every subscriber past the TTL and pruned.
            if (Subscribers.Count > 0)
            {
                var now = DateTime.UtcNow;
                foreach (var sub in Subscribers.Values)
                    sub.LastActiveUtc = now;
                await WriteSubscribersAsync();
            }

            SharedMeta.Server.Core.Telemetry.MetricEvents.Grain.Deactivated(
                typeof(TState).Name, reason.ReasonCode.ToString());

            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        public async Task<EntitySnapshot> SubscribeAsync(string playerId, ISessionManagerReference sessionManager, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanEntitySubscribe,
                SharedMeta.Core.Diagnostics.MetaCallOps.Subscribe, null, playerId, null);
            using var __m = SharedMeta.Server.Core.Telemetry.SubscribeMeasurement.Start(typeof(TState).Name, __t.Activity);
            try
            {
            await EnsureSubscriberAccessAsync(playerId);

            var state = _persistentState.State;

            await InitOrMigrateForSubscriberAsync(clientVersion);

            // Reject clients whose resolved config version is below the minimum required for
            // the entity's current state schema — but only when the schema bump was marked
            // Breaking=true on [MetaStateVersion]. Non-breaking bumps let old clients subscribe
            // and rely on VersionTolerant deserialization to skip new fields.
            if (_provider != null)
            {
                if (!_provider.IsClientConfigCompatible(clientVersion, out var requirement))
                {
                    _logger.LogWarning(
                        "[EntityGrain] Subscribe rejected (breaking schema): entity={EntityId} player={PlayerId} " +
                        "client configs do not meet {Requirement} required by the current state schema.",
                        _entityId, playerId, requirement);
                    // Throw structured exception so SessionManagerGrain / MetaConnectionHandler
                    // can propagate FeatureRequirement to the client via SubscribeResponse.
                    throw new IncompatibleFeatureException(new FeatureRequirement
                    {
                        FeatureKind = "State",
                        Identifier = typeof(TState).FullName ?? typeof(TState).Name,
                        MinRequiredVersion = requirement ?? "",
                        Reason = "State schema introduced a structural change ([MetaStateVersion(..., Breaking = true)]). Update the client to use this entity.",
                    });
                }
            }

            // Establish runtime config-version pin (first subscriber) or validate against
            // an existing pin (subsequent Shared joiners). Global scope never pins — it
            // resolves freshly from IConfigVersionResolver.CurrentClientVersion every call.
            // A Shared joiner runs under the session's pin whatever its own branch; one whose
            // branch lies across a [MetaConfigStructureBoundary] is force-patched instead.
            if (_provider is MetaProviderBase<TState> mpbPin && mpbPin.Scope != EntityScope.Global)
            {
                if (mpbPin.ActiveConfigPins.Count == 0)
                {
                    mpbPin.EstablishConfigPinsFromClientVersion(clientVersion);
                }
                else if (mpbPin.Scope == EntityScope.Shared
                    && !mpbPin.ValidateClientCompatibleWithPins(clientVersion, out var pinReason))
                {
                    _logger.LogWarning(
                        "[EntityGrain] Shared-session pin mismatch: entity={EntityId} player={PlayerId} reason={Reason}",
                        _entityId, playerId, pinReason);
                    throw new EntityAccessDeniedException(
                        $"Cannot join this shared session — your app version is on a different config branch. {pinReason}");
                }
            }

            // Async pre-warm every [ServiceConfig] provider for this subscriber's resolved
            // version(s) — see MetaProviderBase.InitializeConfigsAsync doc. Idempotent (each
            // generated branch checks its own cache before fetching), safe to call on every
            // subscribe including resubscribes. Failure here must not block the subscribe
            // itself — the sync accessor on the first real call falls back to today's
            // behavior (cold fetch, or a clear cold-call exception) if warmup didn't land.
            if (_provider is MetaProviderBase<TState> mpbWarm)
            {
                try
                {
                    await mpbWarm.InitializeConfigsAsync(clientVersion);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "[EntityGrain] InitializeConfigsAsync failed for entity={EntityId} player={PlayerId} — " +
                        "[ServiceConfig] providers may still be cold on first call.", _entityId, playerId);
                }
            }

            // Per-entity [MetaConfigStructureBoundary] overlay for this subscriber. Computed once
            // here (before any state mutation) so a hard rejection can short-circuit cleanly, then
            // reused below for the force-patch contributions.
            var augmentedCaps = ComputePerEntityCapabilities(clientVersion, out var boundaryRequirements);
            if (augmentedCaps is { RejectedServices.Count: > 0 })
            {
                // A structural boundary force-patches these services for this old client, but they
                // can't produce a patch (PatchTracking = false). There is no safe way to serve the
                // diverged body — reject the subscription so the client updates, rather than
                // shipping an empty patch / letting it replay a diverged body and desync.
                var rejectedCsv = string.Join(",", augmentedCaps.RejectedServices);
                // The pin above was set for this subscriber; refused, it must not hold the entity
                // on its branch for the next one.
                if (Subscribers.Count == 0 && _provider is MetaProviderBase<TState> mpbRejected)
                    mpbRejected.ClearConfigPins();
                _logger.LogWarning(
                    "[EntityGrain] Subscribe rejected (config boundary, no patch tracking): entity={EntityId} " +
                    "player={PlayerId} services={Services} — client config is below a structural boundary and " +
                    "the service opted out of patch tracking.",
                    _entityId, playerId, rejectedCsv);
                throw new IncompatibleFeatureException(new FeatureRequirement
                {
                    FeatureKind = "Service",
                    Identifier = rejectedCsv,
                    MinRequiredVersion = string.Join(", ", boundaryRequirements),
                    Reason = "A config structural boundary requires ServerPatch for these services, but they " +
                             "opted out of patch tracking ([MetaService(PatchTracking = false)]). Update the client.",
                });
            }

            await RegisterSubscriberAsync(playerId, sessionManager, clientVersion, clientSignatureHash, augmentedCaps);

            _logger.PlayerSubscribed(_entityId, playerId);

            await WriteSubscribersAsync();

            // Snapshot StateBytes is NOT pool-tracked: Orleans's in-silo copier shares the
            // ROM by reference (no defensive copy of the inner byte[]) for cross-grain hops,
            // so releasing the pool slot at the next HandleCallAsync entry would recycle the
            // buffer while the receiving SessionManager / client still references the same
            // bytes. Allocate a fresh byte[] for the snapshot — the cost is a single state
            // serialization per subscribe (not on the per-RPC hot path).
            ReadOnlyMemory<byte> stateBytes = _provider?.GetStateBytes() ?? _serializer.Pack(state.UserState);

            var namedBytes = _provider?.GetNamedRandomsBytes();
            return new EntitySnapshot
            {
                StateBytes = stateBytes,
                CurrentSequenceNumber = state.EntitySequenceNumber,
                OptimisticRandomBytes = _provider?.GetOptimisticRandomBytes(),
                NamedRandomsBytes = namedBytes is { Length: > 0 } ? namedBytes : null,
                // Scope-aware effective version: pinned for Private/Shared, resolver-driven
                // for Global — so the client materializes the same config the server will
                // dispatch under, not its own natural branch. One keyed entry per config type.
                ConfigVersions = BuildConfigVersionsList(clientVersion),
                AugmentedCapabilities = augmentedCaps,
                AppliedCallCounter = AppliedCallCounterFor(playerId, clientInstanceId),
                OfflineTimeWindowTicks = EffectiveOfflineWindowTicks,
                LastClientTimeTicks = EffectiveOfflineWindowTicks > 0 ? LastClientTimeFor(playerId) : 0,
                AppliedCrossCalls = AppliedCrossCallsFor(playerId, clientInstanceId),
            };
            }
            catch
            {
                __m.MarkError();
                throw;
            }
        }

        // ── Idempotent calls ─────────────────────────────────────────────
        // Unpacked on first use, so entities without idempotent methods never pay for it.
        private AppliedCallMarks? _appliedCallMarks;

        private AppliedCallMarks AppliedMarks
            => _appliedCallMarks ??= AppliedCallMarks.Unpack(_persistentState.State.AppliedCallMarksBytes);

        private long EffectiveOfflineWindowTicks =>
            EntityGrainOptions.ComputeEffectiveOfflineWindowTicks(
                _activeProviderBase?.OfflineReplayWindowSeconds ?? 0,
                _options.MaxOfflineReplayWindowCap);

        private TimeSpan? EffectiveIdempotencyRetention
        {
            get
            {
                var isPrivate = _activeProviderBase == null || _activeProviderBase.Scope == EntityScope.Private;
                var baseRetention = isPrivate
                    ? _options.PrivateIdempotencyMarkRetention
                    : (TimeSpan?)_options.IdempotencyMarkRetention;
                if (!baseRetention.HasValue) return null; // Non-expiring (Private default)

                var windowTicks = EffectiveOfflineWindowTicks;
                if (windowTicks <= 0) return baseRetention;
                var minTicks = windowTicks + TimeSpan.FromHours(1).Ticks;
                return minTicks > baseRetention.Value.Ticks
                    ? TimeSpan.FromTicks(minTicks)
                    : baseRetention;
            }
        }

        private long AppliedCallCounterFor(string playerId, Guid clientInstanceId)
        {
            if (clientInstanceId == Guid.Empty) return 0;
            if (_appliedCallMarks == null && _persistentState.State.AppliedCallMarksBytes == null) return 0;
            return AppliedMarks.AppliedCounter(playerId, clientInstanceId, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention);
        }

        private AppliedCrossCalls? AppliedCrossCallsFor(string playerId, Guid clientInstanceId)
        {
            if (clientInstanceId == Guid.Empty) return null;
            if (_appliedCallMarks == null && _persistentState.State.AppliedCallMarksBytes == null) return null;
            return AppliedMarks.LatestCrossCalls(playerId, clientInstanceId, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention);
        }

        private long LastClientTimeFor(string playerId)
            => _appliedCallMarks != null || _persistentState.State.AppliedCallMarksBytes != null
                ? AppliedMarks.LastClientTimeTicks(playerId)
                : 0;

        private bool IsIdempotentCall(RpcCall call)
            => call.CallCounter > 0
               && call.ClientInstanceId != Guid.Empty
               && call.CallerId != null
               && _activeProviderBase != null
               && _activeProviderBase.IsIdempotentMethod(call.MethodId);

        // Small clock-sync jitter tolerance for online calls: prevents normal RTT re-sync shifts
        // of a few milliseconds backwards from triggering a false monotonicity clamp or desync.
        // Because LastClientTimeTicks only ever moves forward (Math.Max), this cannot be chained
        // to rewind more than this fixed tolerance.
        private static readonly long OfflineTimeJitterToleranceTicks = TimeSpan.FromSeconds(2).Ticks;

        private void RecordAppliedCall(RpcCall call, long effectiveClientTimeTicks)
            => AppliedMarks.Record(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers,
                effectiveClientTimeTicks);

        // ── Idempotent calls that reach other entities ───────────────────
        // The client call this grain is working for and this grain's place in its tree of calls. Set
        // at each entry; one call at a time, so a field suffices. CallCounter 0 = not idempotent.
        private struct IdempotentOrigin
        {
            public Guid ClientInstanceId;
            public long CallCounter;
            public string? Path;
            public int NextOrdinal;
            public bool ChangedOthers;
        }

        private IdempotentOrigin _origin;

        // Numbers the hops of the current call took and could not tell. Set for any call, reset at each entry.
        private MissingSequences _missingTargetSequences;

        private void AddMissingTargetSequences(MissingSequences missing)
        {
            if (missing > _missingTargetSequences) _missingTargetSequences = missing;
        }

        /// <summary>
        /// Place of the next outgoing hop in the client call's tree, or null outside an idempotent
        /// call. Numbered by the caller, not by arrival at the target: a repeat that skips a branch
        /// already applied would shift the arrival order below it.
        /// </summary>
        private string? NextCrossCallPath(bool changesTarget)
        {
            if (_origin.CallCounter == 0) return null;
            _origin.ChangedOthers |= changesTarget;
            var ordinal = (_origin.NextOrdinal++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return _origin.Path == null ? ordinal : _origin.Path + "." + ordinal;
        }

        private static bool IsInsideIdempotentCall(RpcCall call)
            => call.CrossCallPath != null
               && call.CallCounter > 0
               && call.ClientInstanceId != Guid.Empty
               && call.CallerId != null;

        private bool TryGetRecordedCrossCall(RpcCall call, uint argsCrc, out AppliedCallMarks.CrossCallRecord record)
        {
            var match = AppliedMarks.FindCrossCall(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                call.CrossCallPath!, call.MethodId, argsCrc, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, out record);
            if (match == AppliedCallMarks.CrossCallMatch.Repeat)
            {
                _logger.LogInformation(
                    "[EntityGrain] Cross-entity call already applied: entity={EntityId} player={PlayerId} counter={Counter} path={Path}",
                    _entityId, call.CallerId, call.CallCounter, call.CrossCallPath);
                return true;
            }
            // The calling entity changed between a crash and the resend and decided differently.
            // What this entity already applied cannot be taken back.
            if (match == AppliedCallMarks.CrossCallMatch.Diverged)
                _logger.LogError(
                    "[EntityGrain] Repeated call took another path: entity={EntityId} player={PlayerId} counter={Counter} path={Path} " +
                    "first ran methodId={FirstMethodId}, now asks methodId={MethodId}. Both are applied.",
                    _entityId, call.CallerId, call.CallCounter, call.CrossCallPath, record.MethodId, call.MethodId);
            return false;
        }

        // A write that was due and has not succeeded yet. The effect and the call's mark are in memory
        // then, so a repeat is answered without running — and must finish the write first.
        private bool _writeOwed;

        private async ValueTask FinishOwedWriteAsync()
        {
            if (_writeOwed) await PersistIfNeededImpl(forcePersist: true);
        }

        private void RecordCrossCall(RpcCall call, uint argsCrc, long entitySequence, ReadOnlyMemory<byte> resultBytes,
            List<CrossEntityOperationInfo>? nested = null)
            => AppliedMarks.RecordCrossCall(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                new AppliedCallMarks.CrossCallRecord(call.CrossCallPath!, call.MethodId, argsCrc, entitySequence, resultBytes, nested, _missingTargetSequences),
                DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers);

        // Called before every state write: whichever write persists a call's effect persists its
        // mark with it. Packed only when a mark changed — a deferred policy skips the work.
        private void SyncAppliedMarks()
        {
            if (_appliedCallMarks is { Dirty: true } marks)
                _persistentState.State.AppliedCallMarksBytes = marks.Pack();
        }

        public Task<bool> IsCallAppliedAsync(string playerId, Guid clientInstanceId, ushort methodId, long callCounter)
            => Task.FromResult(callCounter > 0
                && _activeProviderBase != null && _activeProviderBase.IsIdempotentMethod(methodId)
                && AppliedCallCounterFor(playerId, clientInstanceId) >= callCounter);

        private Dictionary<string, PersistedSubscriberInfo> Subscribers => _subscribersState.State.Subscribers;

        /// <summary>
        /// Persists the subscriber record. A failure is logged, not thrown: the in-memory set is
        /// authoritative for this activation, and a record lost with its store is detected and
        /// repaired on the next call from each affected player.
        /// </summary>
        private async Task WriteSubscribersAsync()
        {
            try
            {
                await _subscribersState.WriteStateAsync();
            }
            catch (Orleans.Storage.InconsistentStateException)
            {
                // The store lost or replaced the record (e.g. a flushed Redis), so our ETag is
                // stale. Re-read for a fresh ETag, then write this activation's set back over it.
                var live = new Dictionary<string, PersistedSubscriberInfo>(Subscribers);
                try
                {
                    await _subscribersState.ReadStateAsync();
                    _subscribersState.State.Subscribers = live;
                    await _subscribersState.WriteStateAsync();
                }
                catch (Exception ex)
                {
                    _subscribersState.State.Subscribers = live;
                    _logger.LogWarning(ex, "[EntityGrain] Subscriber record write failed after ETag refresh: entity={EntityId}", _entityId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EntityGrain] Subscriber record write failed: entity={EntityId}", _entityId);
            }
        }

        /// <summary>
        /// Writes everything the grain keeps per subscriber: the persisted entry (with the client
        /// version server-originated calls resolve configs against), the broadcast target, and
        /// the method- and service-level force-patch contributions. Shared by subscribe, the
        /// reclaim cheap path and activation restore — a path that restored only the broadcast
        /// target would leave a legacy client receiving replay variants of methods it was told to
        /// take as patches. Does not persist; callers write the record.
        /// </summary>
        private async Task RegisterSubscriberAsync(
            string playerId,
            ISessionManagerReference sessionManager,
            string? clientVersion,
            ulong clientSignatureHash,
            SharedMeta.Core.Transport.EntityAugmentedCapabilities? augmentedCaps)
        {
            Subscribers[playerId] = new PersistedSubscriberInfo
            {
                PlayerId = playerId,
                LastActiveUtc = DateTime.UtcNow,
                ClientVersion = clientVersion,
                ClientSignatureHash = clientSignatureHash,
            };
            _subscriberRefs[playerId] = sessionManager;

            // Force-patch declarations come from the silo-local annotation cache. Walk
            // ServerToClient[serverId] → clientId and check Statuses[clientId] == ForceServerPatch.
            // Walking ServerToClient (rather than clientToServer) covers both client-callable
            // methods and server-only broadcast methods (Notification / GenerateClientApi=false),
            // whose clientToServer entries stay at ushort.MaxValue to block forged client RPCs.
            ClientSignatureAnnotated? annotated = null;
            if (clientSignatureHash != 0 && _signatureRegistry != null)
            {
                annotated = await _signatureRegistry.TryGetAnnotatedAsync(clientSignatureHash);
            }

            // Always drop prior contributions unconditionally — even when the new list is
            // null/empty — otherwise refcounts drift permanently upward when a resubscribe
            // brings a smaller force-patch set (e.g. client upgraded out of legacy path).
            if (_subscriberForcePatchContributions.Remove(playerId, out var prior))
            {
                foreach (var id in prior)
                    DecrementMethodRef(id);
            }
            if (annotated != null && _serverSignature != null)
            {
                EnsureForcePatchRefs();
                var contributions = new List<ushort>();
                var statuses = annotated.Statuses;
                var serverToClient = annotated.ServerToClient;
                for (int i = 0; i < serverToClient.Length; i++)
                {
                    var clientId = serverToClient[i];
                    if (clientId == ClientSignatureAnnotated.UnknownClientMethodId || clientId >= statuses.Length)
                        continue;
                    if (statuses[clientId] != MethodStatus.ForceServerPatch) continue;
                    var serverId = (ushort)i;
                    contributions.Add(serverId);
                    IncrementMethodRef(serverId);
                }
                if (contributions.Count > 0)
                    _subscriberForcePatchContributions[playerId] = contributions;
            }

            // Per-entity service-level overlay. Callers have already rejected subscribers whose
            // overlay names non-trackable services. Same unconditional-drop pattern as above.
            if (_subscriberForcePatchServiceContributions.Remove(playerId, out var priorSvc))
            {
                foreach (var svc in priorSvc)
                    DecrementServiceRef(svc);
            }
            if (augmentedCaps is { ForceServerPatchServices.Count: > 0 })
            {
                var svcContributions = new List<string>(augmentedCaps.ForceServerPatchServices.Count);
                foreach (var svc in augmentedCaps.ForceServerPatchServices)
                {
                    svcContributions.Add(svc);
                    IncrementServiceRef(svc);
                }
                _subscriberForcePatchServiceContributions[playerId] = svcContributions;
            }
        }

        /// <summary>
        /// Keyed config versions for a subscribe snapshot: the scope-aware effective version of
        /// every <c>[ServiceConfig]</c> type of the state (pin, or Global's current version).
        /// </summary>
        private List<ConfigVersionEntry>? BuildConfigVersionsList(string? clientVersion)
        {
            if (_provider is not MetaProviderBase<TState> providerBase) return null;
            return providerBase.ToConfigVersionEntries(providerBase.ResolveEffectiveServiceConfigVersions(clientVersion));
        }

        public async Task<SubscriptionResult> ReclaimSubscriptionAsync(
            string playerId,
            ISessionManagerReference sessionManager,
            long lastKnownEntitySequence,
            string? clientVersion = null,
            ulong clientSignatureHash = 0,
            Guid clientInstanceId = default)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            try
            {
                var state = _persistentState.State;

                // The claim list comes from the client, so the reclaim is a subscribe like any
                // other: the access policy is checked on every path, Continued included.
                await EnsureSubscriberAccessAsync(playerId);

                // Cheap path. Truth-source for "data is in sync" is state.EntitySequenceNumber
                // (the persisted grain state advances strictly through dispatched calls). The
                // Subscribers map is derivable bookkeeping — it can be lost across grain
                // deactivation/reactivation, subscriber-TTL expiry, or server restart without
                // any underlying state change. So:
                //   * Seq matches AND signature matches → no data divergence; either re-attach
                //     to existing Subscribers entry OR re-register the player. Either way,
                //     ship Continued with no state snapshot, because the client's view is
                //     already current.
                //   * Seq mismatch OR signature change → fall through to the full Subscribe
                //     path which ships a fresh snapshot.
                // Prior behaviour required Subscribers.TryGetValue to succeed before allowing
                // Continued, which caused state-clobbering Refreshed verdicts every time the
                // subscriber bookkeeping was lost while the underlying state was identical
                // (e.g. server stop+restart cycle with offline-client optimistic moves —
                // local mutations got wiped by the snapshot even though data was synchronized).
                if (state.EntitySequenceNumber == lastKnownEntitySequence)
                {
                    // Signature change at the same seq is rare but possible (client rebuild
                    // between disconnect and reconnect without touching state). Fall through
                    // to full Subscribe so access-policy + capability cache re-run.
                    if (Subscribers.TryGetValue(playerId, out var existing)
                        && existing.ClientSignatureHash != clientSignatureHash)
                    {
                        // fall through to Refreshed path
                    }
                    // Init / migration that runs now changes state the client doesn't have, and an
                    // incompatible client is rejected by the full path — both leave Continued.
                    else if (!await InitOrMigrateForSubscriberAsync(clientVersion)
                        && (_provider == null || _provider.IsClientConfigCompatible(clientVersion, out _))
                        && TryPrepareCheapReclaim(clientVersion, out var augmentedCaps))
                    {
                        // Data is in sync — ship Continued, no snapshot. The subscriber entry is
                        // usually missing here (every transport disconnect unsubscribes), so
                        // re-register in full rather than just the broadcast target: client
                        // version and force-patch contributions go with it.
                        await RegisterSubscriberAsync(playerId, sessionManager, clientVersion, clientSignatureHash, augmentedCaps);
                        // Persist like subscribe does: the disconnect before this persisted the
                        // removal, so without it a crash would restore the entity without this player.
                        await WriteSubscribersAsync();
                        return new SubscriptionResult
                        {
                            EntityId = _entityId,
                            Status = SubscriptionStatus.Continued,
                            EntitySequenceNumber = state.EntitySequenceNumber,
                            StateTypeName = StateTypeName,
                            AugmentedCapabilities = augmentedCaps,
                            OfflineTimeWindowTicks = EffectiveOfflineWindowTicks,
                        };
                    }
                }

                // Full path — sequence gap or signature change. Run the canonical Subscribe to
                // re-establish access policy, migration, config pin, force-patch refs, snapshot.
                // Caller treats the result as Refreshed.
                var snapshot = await SubscribeAsync(playerId, sessionManager, clientVersion, clientSignatureHash, clientInstanceId);
                return new SubscriptionResult
                {
                    EntityId = _entityId,
                    Status = SubscriptionStatus.Refreshed,
                    EntitySequenceNumber = snapshot.CurrentSequenceNumber,
                    StateBytes = snapshot.StateBytes.IsEmpty ? null : snapshot.StateBytes.ToArray(),
                    OptimisticRandomBytes = snapshot.OptimisticRandomBytes,
                    NamedRandomsBytes = snapshot.NamedRandomsBytes,
                    ConfigVersions = snapshot.ConfigVersions,
                    StateTypeName = StateTypeName,
                    AugmentedCapabilities = snapshot.AugmentedCapabilities,
                    AppliedCallCounter = snapshot.AppliedCallCounter,
                    OfflineTimeWindowTicks = snapshot.OfflineTimeWindowTicks,
                    LastClientTimeTicks = snapshot.LastClientTimeTicks,
                    AppliedCrossCalls = snapshot.AppliedCrossCalls,
                };
            }
            catch (EntityAccessDeniedException ex)
            {
                _logger.LogWarning("[EntityGrain] Reclaim denied: entity={EntityId} player={PlayerId} reason={Reason}", _entityId, playerId, ex.Message);
                return new SubscriptionResult
                {
                    EntityId = _entityId,
                    Status = SubscriptionStatus.Failed,
                    FailureReason = ex.Message,
                    StateTypeName = StateTypeName,
                };
            }
            catch (IncompatibleFeatureException ex)
            {
                _logger.LogWarning("[EntityGrain] Reclaim schema-incompatible: entity={EntityId} player={PlayerId} reason={Reason}", _entityId, playerId, ex.Requirement.Reason);
                return new SubscriptionResult
                {
                    EntityId = _entityId,
                    Status = SubscriptionStatus.Failed,
                    FailureReason = $"Schema incompatible: {ex.Requirement.Reason}",
                    StateTypeName = StateTypeName,
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[EntityGrain] Reclaim unexpected error: entity={EntityId} player={PlayerId}", _entityId, playerId);
                return new SubscriptionResult
                {
                    EntityId = _entityId,
                    Status = SubscriptionStatus.Failed,
                    FailureReason = $"Reclaim failed: {ex.Message}",
                    StateTypeName = StateTypeName,
                };
            }
        }

        /// <summary>Throws <see cref="EntityAccessDeniedException"/> when the entity's access policy refuses the player.</summary>
        private async Task EnsureSubscriberAccessAsync(string playerId)
        {
            if (_provider == null) return;
            var policy = _provider.AccessPolicy;
            if (policy == EntityAccessPolicy.Open) return;

            bool allowed = policy is EntityAccessPolicy.OwnerOnly or EntityAccessPolicy.UserOwned
                ? _entityId == playerId
                : await _provider.CheckAccessAsync(playerId);
            if (!allowed)
            {
                _logger.EntityAccessDenied(_entityId, playerId, policy.ToString());
                throw new EntityAccessDeniedException(
                    $"Player '{playerId}' is not authorized to access entity '{_entityId}'");
            }
        }

        /// <summary>
        /// Runs [MetaInit] / migration capped to the subscriber's branch and persists the result.
        /// Returns true when the state changed — a client holding the old state needs a snapshot.
        /// Runs BEFORE the compatibility gate, so a 1.x client joining a fresh entity never causes
        /// a 2.0 schema jump. Global scope migrates with the server's CurrentClientVersion, not the
        /// joiner's.
        /// </summary>
        private async Task<bool> InitOrMigrateForSubscriberAsync(string? clientVersion)
        {
            if (_provider is not MetaProviderBase<TState> mpbInit) return false;
            // A live session holds the pin and the state shape it was opened under. A joiner on a
            // newer client must not migrate it underneath the subscribers already there (who would
            // never hear of it), nor run [MetaInit] under their pin — calls follow the same rule.
            if (mpbInit.ActiveConfigPins.Count > 0 && mpbInit.Scope != EntityScope.Global) return false;
            // Without the subscriber's version (resubscribe that didn't capture it) fall back to the
            // server's CurrentClientVersion so config resolution has a version to resolve against.
            var migrationDriverVersion = mpbInit.Scope == EntityScope.Global
                ? (_configVersionResolver?.CurrentClientVersion ?? clientVersion)
                : (!string.IsNullOrEmpty(clientVersion) ? clientVersion : _configVersionResolver?.CurrentClientVersion);
            var cap = mpbInit.ComputeSchemaCapForClient(migrationDriverVersion);
            if (!await mpbInit.RunInitOrMigrateAsync(migrationDriverVersion, cap)) return false;

            var state = _persistentState.State;
            AdoptLazyMigration();
            PersistRandomBytes();
            await _persistentState.WriteStateAsync();
            ResetPersistenceTracking();
            _logger.EntityStateInitialized(typeof(TState).Name, _entityId, state.Version);
            return true;
        }

        /// <summary>
        /// The subscribe-time checks a Continued reclaim still owes: config pins (cleared when the
        /// last subscriber left) re-established as a first subscribe would, a Shared pin mismatch
        /// and a rejecting per-entity overlay both declined. Declined → the caller takes the full
        /// subscribe path, which reports the rejection.
        /// </summary>
        private bool TryPrepareCheapReclaim(string? clientVersion, out SharedMeta.Core.Transport.EntityAugmentedCapabilities? augmentedCaps)
        {
            augmentedCaps = null;
            if (_provider is MetaProviderBase<TState> mpbPin && mpbPin.Scope != EntityScope.Global)
            {
                if (mpbPin.ActiveConfigPins.Count == 0)
                    mpbPin.EstablishConfigPinsFromClientVersion(clientVersion);
                else if (mpbPin.Scope == EntityScope.Shared && !mpbPin.ValidateClientCompatibleWithPins(clientVersion, out _))
                    return false;
            }

            augmentedCaps = ComputePerEntityCapabilities(clientVersion, out _);
            return augmentedCaps is not { RejectedServices.Count: > 0 };
        }

        // Full type name of TState, matching the format the client resolver keys its
        // config-by-state-type-name registry on (config.StateType.FullName ?? config.StateType.Name).
        private static string StateTypeName => typeof(TState).FullName ?? typeof(TState).Name;

        // Delegates the boundary check to ConfigBoundaryEvaluator (pure, unit-tested).
        // Returns null when no boundaries apply; requirements lists every triggered boundary.
        private SharedMeta.Core.Transport.EntityAugmentedCapabilities? ComputePerEntityCapabilities(
            string? clientVersion, out List<string> requirements)
        {
            requirements = new List<string>();
            if (_serverSignature == null
                || _serverSignature.ConfigBoundaries == null
                || _serverSignature.ConfigBoundaries.Count == 0
                || _provider is not MetaProviderBase<TState> provider
                || provider.ServiceConfigTypes.Length == 0)
                return null;

            // Two versions per config type:
            //   * pinned     — what the server executes under (Private/Shared pin, or Global's
            //                  CurrentClientVersion resolution). The bytes on the wire reflect this.
            //   * clientCode — what the client's code was built to interpret, derived purely
            //                  from its ClientVersion via [MetaConfigVersion] rules. Unclamped
            //                  by the entity pin — it's the client's natural schema.
            var pinned = ByConfigType(provider.ServiceConfigTypes, provider.ResolveEffectiveServiceConfigVersions(clientVersion));
            var clientCode = ByConfigType(provider.ServiceConfigTypes, provider.ResolveClientServiceConfigVersions(clientVersion));

            var services = SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.ComputeAffectedServices(
                _serverSignature.ConfigBoundaries, _serverSignature.Methods, pinned, clientCode, requirements);
            if (services.Count == 0) return null;

            // Split by whether the server can actually produce a patch: a boundary force-patching a
            // service that opted out of patch tracking (no copy → no diff) goes to RejectedServices,
            // and the subscribe path rejects rather than mis-serving an empty patch.
            SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.SplitByPatchTrackability(
                services, _serverSignature.Methods, out var forcePatch, out var rejected);

            return new SharedMeta.Core.Transport.EntityAugmentedCapabilities
            {
                ForceServerPatchServices = forcePatch,
                RejectedServices = rejected,
            };
        }

        private static Dictionary<string, MetaConfigVersion> ByConfigType(Type[] types, MetaConfigVersion[] versions)
        {
            var result = new Dictionary<string, MetaConfigVersion>(types.Length, StringComparer.Ordinal);
            for (int i = 0; i < types.Length && i < versions.Length; i++)
                result[types[i].FullName ?? types[i].Name] = versions[i];
            return result;
        }

        public async Task UnsubscribeAsync(string playerId)
        {
            DropSubscriber(playerId);
            _logger.PlayerUnsubscribed(_entityId, playerId);
            ClearPinsWhenUnsubscribed();
            await WriteSubscribersAsync();
        }

        // Everything RegisterSubscriberAsync wrote for the player; does not persist.
        private void DropSubscriber(string playerId)
        {
            // Telemetry: decrement subscriber gauge regardless of whether the player was
            // actually present (idempotency — UnsubscribeAsync may fire from disposed sessions).
            if (Subscribers.ContainsKey(playerId))
            {
                SharedMeta.Server.Core.Telemetry.MetricEvents.Subscriber.Removed(typeof(TState).Name);
            }
            Subscribers.Remove(playerId);
            _subscriberRefs.Remove(playerId);

            // Decrement force-patch refcounts for this player's prior contributions.
            if (_subscriberForcePatchContributions.Remove(playerId, out var contributions))
            {
                foreach (var id in contributions)
                    DecrementMethodRef(id);
            }
            if (_subscriberForcePatchServiceContributions.Remove(playerId, out var svcContributions))
            {
                foreach (var svc in svcContributions)
                    DecrementServiceRef(svc);
            }
        }

        // Pin lives only while there are active subscribers. When the last leaves, drop pins so
        // the next first-subscriber re-establishes fresh — picks up any patch published while the
        // entity was effectively idle.
        private void ClearPinsWhenUnsubscribed()
        {
            if (Subscribers.Count == 0
                && _provider is MetaProviderBase<TState> mpbClear
                && mpbClear.ActiveConfigPins.Count > 0)
            {
                mpbClear.ClearConfigPins();
                _logger.LogDebug(
                    "[EntityGrain] Cleared config pins on '{EntityId}' — no active subscribers remain.",
                    _entityId);
            }
        }

        public async ValueTask<EntityCallResult> HandleCallAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            if (_provider == null)
            {
                return new EntityCallResult { Error = "Provider not initialized" };
            }

            // 0.24.0+ Resolve names once via the server signature — RpcCall no longer carries
            // the strings. Empty strings when the id is unknown; downstream sites must tolerate
            // that (logs / telemetry / refcount lookup all degrade gracefully).
            var sigEntry = _serverSignature?.GetMethodEntry(call.MethodId);
            var callServiceName = sigEntry?.ServiceName ?? string.Empty;
            var callMethodName = sigEntry?.Alias ?? string.Empty;

            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanEntityRpc,
                SharedMeta.Core.Diagnostics.MetaCallOps.Rpc, tags, call.CallerId, call.TraceParent);
            using var __m = SharedMeta.Server.Core.Telemetry.RpcMeasurement.Start(tags, call.Payload.Length, __t.Activity);

            var state = _persistentState.State;

            // Before the sequence number: a repeat runs nothing and must not leave a number that
            // no subscriber ever receives an op for.
            var effectiveOfflineWindowTicks = EffectiveOfflineWindowTicks;
            var idempotent = IsIdempotentCall(call);
            if (idempotent && AppliedMarks.IsApplied(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                    DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention))
            {
                _logger.LogInformation(
                    "[EntityGrain] Idempotent call already applied: entity={EntityId} player={PlayerId} counter={Counter}",
                    _entityId, call.CallerId, call.CallCounter);
                await FinishOwedWriteAsync();
                return new EntityCallResult { AlreadyApplied = true };
            }

            // Per-player monotonic lower bound for historical offline timestamps: checked in the
            // same grain turn as AppliedCallMarks so a client cannot rewind time before its own
            // previously applied call, while server-originated notifications/cross-entity calls do
            // not advance this player watermark. A small jitter tolerance absorbs normal online
            // clock re-sync drift; genuine rewinds clamp minimally to lastClientTime (not now).
            if (effectiveOfflineWindowTicks > 0 && call.CallerId != null && call.ServerTimeTicks > 0)
            {
                var lastClientTime = LastClientTimeFor(call.CallerId);
                if (lastClientTime > 0 && call.ServerTimeTicks < lastClientTime - OfflineTimeJitterToleranceTicks)
                {
                    _logger.ClientOfflineTimeRewound(
                        call.CallerId, _entityId, call.MethodId,
                        TimeSpan.FromTicks(lastClientTime - call.ServerTimeTicks).TotalSeconds);
                    call.ServerTimeTicks = lastClientTime;
                }
            }

            var operationSequence = ++state.EntitySequenceNumber;
            var forcePersist = false;
            var failed = false;

            // Update caller's last active time
            if (call.CallerId != null && Subscribers.TryGetValue(call.CallerId, out var callerSub))
                callerSub.LastActiveUtc = DateTime.UtcNow;

            // Client RPCs arrive only through a session holding the subscription, so a caller we
            // don't broadcast to means the subscriber record lost it across a reactivation. One
            // lookup; the session repairs it. (Server-side callers never read the flag.)
            var callerNotSubscribed = call.CallerId != null && !_subscriberRefs.ContainsKey(call.CallerId);

            _origin = idempotent
                ? new IdempotentOrigin { ClientInstanceId = call.ClientInstanceId, CallCounter = call.CallCounter }
                : default;
            _missingTargetSequences = MissingSequences.None;
            List<CrossEntityOperationInfo>? crossEntityCalls = null;

            try
            {
                bool requirePatchForFanOut = ShouldForcePatchForFanOut(call.MethodId, callServiceName, callMethodName);

                // isClientOriginated: true → provider rejects [MetaMethod(GenerateClientApi=false)]
                // methods. Cross-entity peers land at HandleCallFromEntityAsync below with false.
                var providerResult = await _provider.HandleCallAsync(call, isClientOriginated: true, requirePatchForFanOut: requirePatchForFanOut, entitySequenceNumber: operationSequence);
                forcePersist = providerResult.ForcePersist;
                crossEntityCalls = providerResult.CrossEntityCalls;

                // Take outgoing bytes from the provider. ROM-backed by GC byte[]; the receiving
                // grain (SessionManager / sibling EntityGrain) holds the reference until GC
                // reclaims. Orleans [Immutable] markers on wire DTOs (EntityCallResult,
                // EntityBroadcast) avoid in-silo defensive deep-copy.
                ReadOnlyMemory<byte> responsePayload = default;
                ReadOnlyMemory<byte> replayPayload = default;
                ReadOnlyMemory<byte> patchPayload = default;
                if (_provider is MetaProviderBase<TState> mpbTake)
                {
                    responsePayload = mpbTake.TakeOutgoingResponse();
                    replayPayload = mpbTake.TakeOutgoingBroadcastReplay();
                    patchPayload = mpbTake.TakeOutgoingBroadcastPatch();
                }

                forcePersist |= AdoptLazyMigration();

                if (providerResult.Error != null)
                {
                    failed = true;
                    __m.MarkError(providerResult.Rejected
                        ? SharedMeta.Core.Diagnostics.MetaCallErrorKinds.Rejected
                        : SharedMeta.Core.Diagnostics.MetaCallErrorKinds.ProviderError);
                    // The caller takes the resync from its response, not from the fan-out.
                    var (sequence, opBytes) = await SettleFailedCallAsync(
                        call, providerResult.Error, providerResult.Rejected, operationSequence, responsePayload,
                        callServiceName, callMethodName, excludePlayerId: call.CallerId);
                    return new EntityCallResult
                    {
                        EntitySequenceNumber = sequence,
                        OpBytes = opBytes,
                        // Entities this call reached before failing have moved on; the session
                        // needs their sequence numbers either way.
                        CrossEntityCalls = crossEntityCalls,
                        Error = providerResult.Error,
                        CallerNotSubscribed = callerNotSubscribed,
                        MissingTargetSequences = _missingTargetSequences,
                    };
                }

                PersistRandomBytes();
                if (idempotent)
                {
                    RecordAppliedCall(call, effectiveOfflineWindowTicks > 0 ? call.ServerTimeTicks : 0);
                    // The targets are written already. Left to a lazy policy, this entity could lose
                    // its half of the call in a crash after the client was told it is done.
                    if (_origin.ChangedOthers) forcePersist = _writeOwed = true;
                }
                else if (effectiveOfflineWindowTicks > 0 && call.CallerId != null && call.ServerTimeTicks > 0)
                    AppliedMarks.RecordClientTime(call.CallerId, call.ServerTimeTicks, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers);

                await DistributeBroadcasts(
                    replayPayload,
                    patchPayload,
                    callServiceName, callMethodName, call.MethodId,
                    operationSequence, excludePlayerId: call.CallerId);

                __m.SetResponseBytes(responsePayload.Length);
                return new EntityCallResult
                {
                    EntitySequenceNumber = operationSequence,
                    OpBytes = responsePayload,
                    CrossEntityCalls = crossEntityCalls,
                    Error = providerResult.Error,
                    CallerNotSubscribed = callerNotSubscribed,
                    MissingTargetSequences = _missingTargetSequences,
                };
            }
            catch (Exception ex)
            {
                __m.MarkError(MetaProviderBase<TState>.IsRejection(ex)
                    ? SharedMeta.Core.Diagnostics.MetaCallErrorKinds.Rejected
                    : SharedMeta.Core.Diagnostics.MetaCallErrorKinds.Exception);
                _logger.ErrorHandlingCall(ex);
                failed = true;
                _activeProviderBase?.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Rpc,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                // Reaches here only from outside the provider's own catch — a permission gate in
                // the generated override, or the grain's own post-dispatch work.
                var (sequence, opBytes) = await SettleFailedCallAsync(
                    call, ex.Message, MetaProviderBase<TState>.IsRejection(ex), operationSequence, default,
                    callServiceName, callMethodName, excludePlayerId: call.CallerId);
                return new EntityCallResult
                {
                    EntitySequenceNumber = sequence,
                    OpBytes = opBytes,
                    CrossEntityCalls = crossEntityCalls,
                    Error = ex.Message,
                    CallerNotSubscribed = callerNotSubscribed,
                    MissingTargetSequences = _missingTargetSequences,
                };
            }
            finally
            {
                // Outgoing pool tokens are NOT released here — receivers own them once the
                // payload crosses the grain boundary. Untaken tokens (e.g. exception path) are
                // released as a safety net by MetaProviderBase.FlushPendingOutgoing at the
                // next provider entry.
                // Lifecycle work only — telemetry flushes via RpcMeasurement.Dispose.
                _origin = default;
                _activeProviderBase?.EndFailureScope();
                if (!failed) await PersistIfNeeded(forcePersist);
            }
        }

        /// <summary>
        /// Settles a call that did not complete. Returns the sequence number and response op for
        /// the caller.
        /// </summary>
        /// <remarks>
        /// A refusal ran no code: its sequence number is handed back, since a number nothing is
        /// delivered under stalls every other subscriber's session waiting for it.
        /// <para>
        /// A method that threw may have changed state and consumed randoms first — a defect, but
        /// one every subscriber must see the same way. The resulting state and random positions go
        /// out under the call's sequence number (the caller gets them in its response), and the
        /// call writes nothing: the store keeps the state from before it, restorable, until the next
        /// successful call persists as usual (in-memory state included).
        /// </para>
        /// </remarks>
        private async Task<(long Sequence, ReadOnlyMemory<byte> OpBytes)> SettleFailedCallAsync(
            RpcCall call, string error, bool rejected, long operationSequence, ReadOnlyMemory<byte> refusalOp,
            string serviceName, string methodName, string? excludePlayerId)
        {
            if (rejected)
            {
                _persistentState.State.EntitySequenceNumber = operationSequence - 1;
                _activeProviderBase?.SeedEntitySequence(operationSequence - 1);
                return (operationSequence - 1, refusalOp);
            }

            // Not marked dirty: with nothing else pending, deactivation leaves the store as it was.
            PersistRandomBytes();

            var named = _provider!.GetNamedRandomsBytes();
            var resync = (ReadOnlyMemory<byte>)_serializer.PackForExternalUsage(new MetaOperation
            {
                MethodId = call.MethodId,
                CallerId = call.CallerId,
                Error = error,
                ServerTimeTicks = call.ServerTimeTicks,
                StateBytes = _provider.GetStateBytes(),
                OptimisticRandomBytes = _provider.GetOptimisticRandomBytes(),
                NamedRandomsBytes = named.Length > 0 ? named : null,
            });

            await DistributeBroadcasts(
                resync, default, serviceName, methodName, call.MethodId,
                operationSequence, excludePlayerId);
            return (operationSequence, resync);
        }

        // SECURITY INVARIANT: this entry point must NEVER be reached by direct client traffic.
        // It is intentionally not gated by IsClientCallable because cross-entity calls are
        // server-internal — the caller is another grain that has already authorized the
        // originating client through its own public API. Transports (SignalR MetaHub, HTTP
        // polling, etc.) must route client packets only to HandleCallAsync / HandleQueryAsync /
        // HandleSignalAsync. Adding any client-reachable wiring to HandleCallFromEntityAsync
        // would silently bypass the [MetaMethod(GenerateClientApi = false)] protection.
        public async ValueTask<CrossEntityCallReturn> HandleCallFromEntityAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(call.CallChain, SelfChainKey);
            if (_provider == null)
            {
                return new CrossEntityCallReturn { Error = "Provider not initialized" };
            }

            // 0.24.0+ Resolve names from the server signature — cross-entity peers already
            // populated call.MethodId on the recorder side, so no string fallback is needed.
            var sigEntry = _serverSignature?.GetMethodEntry(call.MethodId);
            var callServiceName = sigEntry?.ServiceName ?? string.Empty;
            var callMethodName = sigEntry?.Alias ?? string.Empty;

            // kind="normal" splits the awaited cross-entity path from the [OneWay] notification
            // path (kind="notification") in the same histogram.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanCrossEntityCall,
                SharedMeta.Core.Diagnostics.MetaCallOps.CrossEntity, tags, call.CallerId, call.TraceParent);
            using var __m = SharedMeta.Server.Core.Telemetry.CrossEntityCallMeasurement.Start(tags, "normal", __t.Activity);

            // Before the sequence number, as for a client's repeat.
            var insideIdempotent = IsInsideIdempotentCall(call);
            var argsCrc = insideIdempotent ? SharedMeta.Core.Patch.PatchCrc.Compute(call.Payload) : 0u;
            if (insideIdempotent && TryGetRecordedCrossCall(call, argsCrc, out var recorded))
            {
                await FinishOwedWriteAsync();
                return new CrossEntityCallReturn
                {
                    // The original number: the caller's session skips it when it has it already, and
                    // fills its gap when it does not.
                    EntitySequenceNumber = recorded.EntitySequence,
                    ResultBytes = recorded.ResultBytes,
                    NestedCrossEntityCalls = recorded.Nested,
                    MissingTargetSequences = recorded.MissingTargetSequences,
                };
            }

            var state = _persistentState.State;
            var operationSequence = ++state.EntitySequenceNumber;
            var forcePersist = false;
            var failed = false;
            _incomingCallChain = call.CallChain;
            _origin = OriginOf(call, insideIdempotent);
            _missingTargetSequences = MissingSequences.None;
            List<CrossEntityOperationInfo>? nestedCalls = null;

            try
            {
                // isClientOriginated: false → cross-entity calls are server-internal; the
                // calling entity's public method already authorized the originating client
                // through its own access policy. [MetaMethod(GenerateClientApi=false)] methods
                // are reachable here.
                bool requirePatchForFanOut = ShouldForcePatchForFanOut(call.MethodId, callServiceName, callMethodName);

                // No client behind this call, so hand the provider the version of the player the
                // entity belongs to. Recomputed per call rather than cached at activation: the
                // subscriber set changes underneath us as players connect and drop.
                if (_provider is MetaProviderBase<TState> mpbOwner)
                    mpbOwner.OwnerClientVersion = ResolveOwnerClientVersion();

                var providerResult = await _provider.HandleCallAsync(
                    call,
                    isClientOriginated: false,
                    requirePatchForFanOut: requirePatchForFanOut,
                    entitySequenceNumber: operationSequence);
                forcePersist = providerResult.ForcePersist;
                nestedCalls = providerResult.CrossEntityCalls;
                forcePersist |= AdoptLazyMigration();

                ReadOnlyMemory<byte> resultPayload = default;
                ReadOnlyMemory<byte> replayPayload = default;
                ReadOnlyMemory<byte> patchPayload = default;
                if (_provider is MetaProviderBase<TState> mpbTake)
                {
                    resultPayload = mpbTake.TakeOutgoingResult();
                    replayPayload = mpbTake.TakeOutgoingBroadcastReplay();
                    patchPayload = mpbTake.TakeOutgoingBroadcastPatch();
                }

                if (providerResult.Error != null)
                {
                    failed = true;
                    __m.MarkError();
                    // No exclusion: a CrossOptimistic originator inlined this call as a success,
                    // and no client response carries the resync here.
                    var (sequence, _) = await SettleFailedCallAsync(
                        call, providerResult.Error, providerResult.Rejected, operationSequence, default,
                        callServiceName, callMethodName, excludePlayerId: null);
                    return new CrossEntityCallReturn
                    {
                        EntitySequenceNumber = sequence,
                        Error = providerResult.Error,
                        NestedCrossEntityCalls = nestedCalls,
                        MissingTargetSequences = _missingTargetSequences,
                    };
                }

                PersistRandomBytes();
                if (insideIdempotent)
                {
                    RecordCrossCall(call, argsCrc, operationSequence, resultPayload, nestedCalls);
                    // Whatever the policy: the calling entity must not keep its half without this one,
                    // and only the latest call's answers are kept, which holds if it is on disk before
                    // the next call starts.
                    forcePersist = _writeOwed = true;
                }

                // Conditional caller exclusion:
                //   * CrossOptimistic outer call — exclude the originating client. The cross-call's
                //     effect on this target is already inlined in the outer call's replay payload
                //     (CrossEntityCallInfo.ResultBytes + inner replay tape), so a duplicate
                //     broadcast would double-apply on the caller's client.
                //   * Non-CrossOptimistic outer call — caller did NOT execute the cross-call
                //     locally, relies on this broadcast to learn the target's state change.
                var excludeCaller = call.IsCrossOptimistic ? call.CallerId : null;
                await DistributeBroadcasts(
                    replayPayload,
                    patchPayload,
                    callServiceName, callMethodName, call.MethodId,
                    operationSequence, excludePlayerId: excludeCaller);

                // Slim return — source grain only reads ResultBytes / EntitySequenceNumber.
                // ResultBytes is the SOURCE grain's responsibility to release (we are the
                // receiver of this outgoing token).
                return new CrossEntityCallReturn
                {
                    EntitySequenceNumber = operationSequence,
                    ResultBytes = resultPayload,
                    Error = providerResult.Error,
                    NestedCrossEntityCalls = nestedCalls,
                    MissingTargetSequences = _missingTargetSequences,
                };
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.ErrorHandlingCrossEntityCall(ex);
                failed = true;
                _activeProviderBase?.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.CrossEntity,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                var (sequence, _) = await SettleFailedCallAsync(
                    call, ex.Message, MetaProviderBase<TState>.IsRejection(ex), operationSequence, default,
                    callServiceName, callMethodName, excludePlayerId: null);
                return new CrossEntityCallReturn
                {
                    EntitySequenceNumber = sequence,
                    Error = ex.Message,
                    NestedCrossEntityCalls = nestedCalls,
                    MissingTargetSequences = _missingTargetSequences,
                };
            }
            finally
            {
                _incomingCallChain = null;
                _origin = default;
                _activeProviderBase?.EndFailureScope();
                // Outgoing pool tokens are NOT released here — receivers own them.
                // Lifecycle work only — telemetry flushes via CrossEntityCallMeasurement.Dispose.
                if (!failed) await PersistIfNeeded(forcePersist);
            }
        }

        // Fire-and-forget cross-entity entry: same body as HandleCallFromEntityAsync, result
        // discarded, exceptions logged-only since the caller dispatched via Orleans [OneWay].
        // Broadcasts still reach THIS entity's subscribers normally.
        public async Task HandleCallFromEntityOneWayAsync(RpcCall call)
        {
            // Notification-kind count is recorded both here and as "normal" inside
            // HandleCallFromEntityAsync — intentional, gives "outer dispatch" and "inner
            // execution" perspectives in the same histogram.
            SharedMeta.Server.Core.Telemetry.MetricEvents.CrossEntity.OneWayDispatched(
                _serverSignature?.GetMethodEntry(call.MethodId)?.ServiceName ?? "?");
            try
            {
                await HandleCallFromEntityAsync(call);
            }
            catch (Exception ex)
            {
                _logger.ErrorHandlingCrossEntityCall(ex);
            }
        }

        public async ValueTask<QueryCallResponse> HandleQueryAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            if (_provider == null)
                return new QueryCallResponse { Error = "Provider not initialized" };

            // Method-level (IsQueryMethod / IsClientCallable / IsOpenAccessQuery) and
            // entity-level (AccessPolicy / CheckAccessAsync) validation lives inside
            // MetaProviderBase.HandleQueryAsync. EntityGrain just routes. 0.24.0+ RpcCall
            // carries only MethodId; the MetaConnectionHandler already translated client→server
            // and rejected unknown ids before reaching the grain.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanEntityQuery,
                SharedMeta.Core.Diagnostics.MetaCallOps.Query, tags, call.CallerId, call.TraceParent);
            using var __m = SharedMeta.Server.Core.Telemetry.RpcMeasurement.StartQuery(tags, __t.Activity);
            try
            {
                var response = await _provider.HandleQueryAsync(call);
                if (response.Error != null)
                {
                    __m.MarkError(SharedMeta.Core.Diagnostics.MetaCallErrorKinds.ProviderError);
                    ReportRefusedQuery(call, response.Error);
                }
                return response;
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.ErrorHandlingCall(ex);
                _activeProviderBase?.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Query,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                return new QueryCallResponse { Error = ex.Message };
            }
            finally
            {
                _activeProviderBase?.EndFailureScope();
            }
        }

        // SECURITY INVARIANT: server-internal, like HandleCallFromEntityAsync — transports must
        // never route client packets here; it skips the client access policy.
        // Deliberately not [ReadOnly]/[AlwaysInterleave]: the provider's query path rewrites the
        // shared MetaContext and resets scratch pools, which would corrupt an in-flight call.
        public async ValueTask<QueryCallResponse> HandleQueryFromEntityAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(call.CallChain, SelfChainKey);
            if (_provider == null)
                return new QueryCallResponse { Error = "Provider not initialized" };

            // Same anchor as HandleCallFromEntityAsync for a hop that carries no client version.
            if (_provider is MetaProviderBase<TState> mpbOwner)
                mpbOwner.OwnerClientVersion = ResolveOwnerClientVersion();

            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanEntityQuery,
                SharedMeta.Core.Diagnostics.MetaCallOps.CrossEntity, tags, call.CallerId, call.TraceParent);
            using var __m = SharedMeta.Server.Core.Telemetry.CrossEntityCallMeasurement.Start(tags, "query", __t.Activity);
            // The calling method may read this entity first and change it next. After a crash in
            // between, its repeat must read what it read then, not its own change — or it would
            // decide differently and leave half of the call applied.
            var insideIdempotent = IsInsideIdempotentCall(call);
            var argsCrc = insideIdempotent ? SharedMeta.Core.Patch.PatchCrc.Compute(call.Payload) : 0u;
            if (insideIdempotent && TryGetRecordedCrossCall(call, argsCrc, out var recorded))
                return new QueryCallResponse { Success = true, ResultBytes = recorded.ResultBytes };

            // A query may still reach other entities (sibling hops): the chain must carry on.
            _incomingCallChain = call.CallChain;
            _origin = OriginOf(call, insideIdempotent);
            try
            {
                var response = await _provider.HandleQueryFromEntityAsync(call);
                if (response.Error != null)
                {
                    __m.MarkError();
                    ReportRefusedQuery(call, response.Error);
                }
                // In memory only: the answer matters once this entity is changed by the same call,
                // and that change writes it.
                else if (insideIdempotent)
                    RecordCrossCall(call, argsCrc, 0, response.ResultBytes.ToArray());
                return response;
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.ErrorHandlingCrossEntityCall(ex);
                _activeProviderBase?.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Query,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                return new QueryCallResponse { Error = ex.Message };
            }
            finally
            {
                _incomingCallChain = null;
                _origin = default;
                _activeProviderBase?.EndFailureScope();
            }
        }

        private static IdempotentOrigin OriginOf(RpcCall call, bool insideIdempotent)
            => insideIdempotent
                ? new IdempotentOrigin { ClientInstanceId = call.ClientInstanceId, CallCounter = call.CallCounter, Path = call.CrossCallPath }
                : default;

        public async Task HandleSignalAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            if (_provider == null)
            {
                _logger.ErrorHandlingCall(new InvalidOperationException("Provider not initialized"));
                return;
            }

            // Method-level (IsSignalMethod / IsClientCallable) and entity-level (AccessPolicy /
            // CheckAccessAsync) validation lives inside MetaProviderBase.HandleSignalAsync.
            // Fire-and-forget by contract: provider errors are logged and swallowed there.
            // 0.24.0+ RpcCall carries only MethodId; MetaConnectionHandler resolved the wire id.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanEntitySignal,
                SharedMeta.Core.Diagnostics.MetaCallOps.Signal, tags, call.CallerId, call.TraceParent);
            using var __m = SharedMeta.Server.Core.Telemetry.RpcMeasurement.StartSignal(tags, __t.Activity);
            try
            {
                await _provider.HandleSignalAsync(call);
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _activeProviderBase?.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Signal,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                throw;
            }
            finally
            {
                _activeProviderBase?.EndFailureScope();
            }
        }

        // An error answer the provider's own catch did not report: a generated gate refused the
        // query (wrong method kind, access policy) without throwing.
        private void ReportRefusedQuery(RpcCall call, string error)
        {
            var provider = _activeProviderBase;
            if (provider == null || provider.IsFailureReported(call)) return;
            provider.ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Query, call, null, error, rejected: true);
        }

        public Task<byte[]?> GetEntityStateAsync() => Task.FromResult(PackStateIfExists());

        // Null for an entity nobody created: no stored record, no in-memory change, never
        // initialized. GetState<T> documents null for a missing entity — a default-constructed
        // state would read as a real, empty one.
        private byte[]? PackStateIfExists()
        {
            var state = _persistentState.State;
            if (!_persistentState.RecordExists && !_isDirty && state.Version == 0 && state.EntitySequenceNumber == 0)
                return null;
            return _serializer.Pack(state.UserState).ToArray();
        }

        public async Task<ForceMigrateOutcome> ForceMigrateToFloorAsync(string floorClientVersion, bool evenWithSubscribers = false)
        {
            if (_provider is not MetaProviderBase<TState> mpb) return ForceMigrateOutcome.AlreadyAtFloor;
            if (Subscribers.Count > 0 && !evenWithSubscribers)
                return ForceMigrateOutcome.SkippedActiveSubscribers;

            var migrated = await mpb.ForceMigrateToFloorAsync(floorClientVersion);
            if (!migrated) return ForceMigrateOutcome.AlreadyAtFloor;
            var state = _persistentState.State;
            state.Version = mpb.LazyMigrationNewVersion;
            mpb.LazyMigrationCompleted = false;

            // The state changed outside any call: a new sequence number, so a session that knew the
            // old one sees a gap on its next reclaim and gets the new state instead of Continued.
            var sequence = ++state.EntitySequenceNumber;
            _activeProviderBase?.SeedEntitySequence(sequence);

            // Every live subscription was admitted against the old schema: its pin, config versions,
            // force-patch overlay and Breaking check all describe a branch the state has left. They
            // are dropped, and each client subscribes again through the full checks — one whose
            // code cannot run the new schema is refused there.
            var evicted = new List<(string PlayerId, ISessionManagerReference Session)>(_subscriberRefs.Count);
            foreach (var (playerId, session) in _subscriberRefs) evicted.Add((playerId, session));
            foreach (var playerId in Subscribers.Keys.ToList()) DropSubscriber(playerId);
            ClearPinsWhenUnsubscribed();

            PersistRandomBytes();
            await _persistentState.WriteStateAsync();
            ResetPersistenceTracking();
            if (evicted.Count > 0) await WriteSubscribersAsync();
            _logger.EntityStateInitialized(typeof(TState).Name, _entityId, state.Version);

            foreach (var (playerId, session) in evicted)
            {
                try
                {
                    await session.NotifySubscriptionRevokedAsync(_entityId, StateTypeName);
                }
                catch (Exception ex)
                {
                    // The session learns on its next call (CallerNotSubscribed) and reloads then.
                    _logger.LogWarning(ex, "[EntityGrain] Revoking {PlayerId}'s subscription to {EntityId} failed", playerId, _entityId);
                }
            }
            return ForceMigrateOutcome.Migrated;
        }

        /// <summary>
        /// Determines whether state should be persisted based on the configured policy.
        /// </summary>
        private bool ShouldPersist(bool forcePersist)
        {
            if (forcePersist) return true;
            if (!_isDirty) return false;

            var policy = _options.PersistencePolicy;
            return policy.Mode switch
            {
                PersistenceMode.EveryCall => true,
                PersistenceMode.EveryNRequests => _requestsSinceLastSave >= policy.RequestInterval,
                PersistenceMode.EveryNMinutes =>
                    (DateTime.UtcNow - _lastSaveTime).TotalMinutes >= policy.TimeIntervalMinutes,
                PersistenceMode.RequestsOrTime =>
                    _requestsSinceLastSave >= policy.RequestInterval
                    || (DateTime.UtcNow - _lastSaveTime).TotalMinutes >= policy.TimeIntervalMinutes,
                PersistenceMode.OnDeactivationOnly => false,
                _ => true // Unknown mode: safe default
            };
        }

        /// <summary>
        /// Persist state if the policy allows it. Always updates tracking counters.
        /// Non-async outer: when persistence is debounced (the dominant case under load —
        /// e.g. PersistencePolicy.EveryNMinutes(10) means most RPCs skip the write), we
        /// return `default` ValueTask without constructing a state-machine struct.
        /// </summary>
        private ValueTask PersistIfNeeded(bool forcePersist)
        {
            forcePersist |= _migrationNotPersisted | _writeOwed;
            _requestsSinceLastSave++;
            _isDirty = true;

            if (!ShouldPersist(forcePersist))
            {
                if (_options.PersistencePolicy.Mode != PersistenceMode.EveryCall)
                {
                    _logger.PersistenceDeferred(_entityId,
                        _requestsSinceLastSave, _options.PersistencePolicy.Mode.ToString());
                }
                return default;
            }

            return new ValueTask(PersistIfNeededImpl(forcePersist));
        }

        private async Task PersistIfNeededImpl(bool forcePersist)
        {
            _writeOwed = true;
            using (SharedMeta.Server.Core.Telemetry.PersistenceWriteMeasurement.Start(typeof(TState).Name))
            {
                SyncAppliedMarks();
                await _persistentState.WriteStateAsync();
            }
            var entityId = _entityId;
            if (forcePersist || _options.PersistencePolicy.Mode != PersistenceMode.EveryCall)
                _logger.PersistenceForced(entityId, _requestsSinceLastSave);
            ResetPersistenceTracking();
        }

        private void ResetPersistenceTracking()
        {
            _migrationNotPersisted = false;
            _writeOwed = false;
            _requestsSinceLastSave = 0;
            _lastSaveTime = DateTime.UtcNow;
            _isDirty = false;
        }

        // Force-patch refcount helpers — indexed by server-side global MethodId.
        // Sized by the highest method id, not the method count: ids are sparse across service assemblies.

        private void EnsureForcePatchRefs()
        {
            if (_forcePatchMethodRefs == null && _serverSignature != null)
                _forcePatchMethodRefs = new int[_serverSignature.MethodIdCapacity];
        }

        private void IncrementMethodRef(ushort methodId)
        {
            if (_forcePatchMethodRefs == null || methodId >= _forcePatchMethodRefs.Length) return;
            _forcePatchMethodRefs[methodId]++;
        }

        private void DecrementMethodRef(ushort methodId)
        {
            if (_forcePatchMethodRefs == null || methodId >= _forcePatchMethodRefs.Length) return;
            if (_forcePatchMethodRefs[methodId] > 0) _forcePatchMethodRefs[methodId]--;
        }

        private void IncrementServiceRef(string serviceName)
        {
            ref var count = ref System.Runtime.InteropServices.CollectionsMarshal
                .GetValueRefOrAddDefault(_forcePatchServiceRefs, serviceName, out _);
            count++;
        }

        /// <summary>
        /// Decides whether this call must produce a patch-bearing broadcast: some subscriber
        /// needs the ServerPatch fallback (method-level MinCompatibleVersion mismatch, or
        /// service-level ConfigStructureBoundary trigger). The resulting broadcast carries BOTH
        /// ReplayPayload and PatchBytes; per-subscriber tailoring strips one on fan-out.
        /// </summary>
        /// <remarks>
        /// Applied to server-originated calls (cross-entity, server-side service API, lobby
        /// notifications) as well as client RPCs. A subscriber that cannot run the diverged
        /// method body needs the diff regardless of who initiated the call — shipping a
        /// replay-only broadcast to such a client makes it replay a body it is known to
        /// disagree with, which is a silent desync.
        /// </remarks>
        private bool IsMethodForcePatched(ushort methodId)
            => _forcePatchMethodRefs != null
                && methodId < _forcePatchMethodRefs.Length
                && _forcePatchMethodRefs[methodId] > 0;

        private bool ShouldForcePatchForFanOut(ushort methodId, string serviceName, string methodName)
        {
            bool byMethod = IsMethodForcePatched(methodId);
            bool byService = _forcePatchServiceRefs.ContainsKey(serviceName);
            if (!byMethod && !byService) return false;

            SharedMeta.Server.Core.Telemetry.MetricEvents.Compat.ForcePatchApplied(
                TagsOf(methodId), byService ? "service" : "method");
            return true;
        }

        /// <summary>
        /// App version of the client this entity belongs to, from its persisted subscribers.
        /// Null when it has never had one.
        /// </summary>
        /// <remarks>
        /// Subscriber versions survive reactivation, unlike the runtime config pin, which is
        /// dropped once the last subscriber leaves — so this still answers for an offline player,
        /// which is exactly the admin case.
        /// <para>
        /// With several subscribers on a shared entity, the LOWEST version wins: running under the
        /// oldest client's branch is the only choice that cannot drive state past what one of them
        /// can read. Callers needing a different branch pass an explicit version to the server API.
        /// </para>
        /// </remarks>
        private string? ResolveOwnerClientVersion()
        {
            string? lowest = null;
            foreach (var subscriber in Subscribers.Values)
            {
                var version = subscriber.ClientVersion;
                if (string.IsNullOrEmpty(version)) continue;
                if (lowest == null || CompareClientVersions(version!, lowest) < 0) lowest = version;
            }
            return lowest;
        }

        /// <summary>
        /// Ordinal Major.Minor.Patch comparison. Unparsable versions sort as 0.0.0, which keeps
        /// them "oldest" and therefore the conservative pick.
        /// </summary>
        private static int CompareClientVersions(string left, string right)
        {
            ParseVersion(left, out var lMajor, out var lMinor, out var lPatch);
            ParseVersion(right, out var rMajor, out var rMinor, out var rPatch);
            if (lMajor != rMajor) return lMajor.CompareTo(rMajor);
            if (lMinor != rMinor) return lMinor.CompareTo(rMinor);
            return lPatch.CompareTo(rPatch);
        }

        private static void ParseVersion(string value, out int major, out int minor, out int patch)
        {
            major = minor = patch = 0;
            var parts = value.Split('.');
            if (parts.Length > 0) int.TryParse(parts[0], out major);
            if (parts.Length > 1) int.TryParse(parts[1], out minor);
            if (parts.Length > 2) int.TryParse(parts[2], out patch);
        }

        private void DecrementServiceRef(string serviceName)
        {
            ref var count = ref System.Runtime.InteropServices.CollectionsMarshal
                .GetValueRefOrNullRef(_forcePatchServiceRefs, serviceName);
            if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref count)) return;
            if (count <= 1) _forcePatchServiceRefs.Remove(serviceName);
            else count--;
        }

        // 0.25.1+ Cross-entity handler instance methods. Assigned as method-group references to
        // the provider's delegate properties in OnActivateAsync — replaces four per-activation
        // lambda closures. Logic preserved verbatim from the previous lambda bodies.

        private async Task<CrossEntityOperationInfo> HandleCrossEntityCallAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            var serviceName = _serverSignature.GetMethodEntry(methodId)?.ServiceName;
            if (serviceName == null)
                throw new InvalidOperationException(
                    $"Cannot resolve entity grain service name for method {methodId}, entity {targetEntityId}");

            // Self-targeting cross-entity call (gift-to-self, sibling service on the same state):
            // dispatch locally as a nested op instead of routing through Orleans. EntityGrain is
            // non-reentrant — a self-call through the grain reference would deadlock against the
            // outer call's held scheduler turn.
            if (targetEntityId == _entityId && _activeProviderBase != null)
            {
                var resolved = _entityGrainResolver.GetEntityGrainByService(
                    GrainFactory, serviceName, targetEntityId);
                if (resolved is IEntityGrain<TState>)
                {
                    // Self-call short-circuit doesn't go through Orleans — pass ROM bytes directly
                    // (no copy). HandleNestedCallAsync still uses byte[] for now to keep its
                    // internal recorder/replay shape stable; cheap .ToArray() copy here is the
                    // only allocation on this very-rare path.
                    return await _activeProviderBase.HandleNestedCallAsync(targetEntityId, methodId, argsBytes.ToArray());
                }
            }

            var targetGrain = _entityGrainResolver.GetEntityGrainByService(
                GrainFactory, serviceName, targetEntityId);
            if (targetGrain == null)
                throw new InvalidOperationException(
                    $"Cannot resolve entity grain for service {serviceName}, entity {targetEntityId}");

            // Propagate the originating client's app version so the target resolves schema cap
            // against the same version as the session-level call. Fall back to the resolver when
            // no MetaContext is present (server-internal call from a timer / background job /
            // server-only service).
            var callerCtx = MetaContextAccessor.Current;
            var callerClientVersion = callerCtx?.CallerClientVersion ?? _configVersionResolver?.CurrentClientVersion;
            // Propagate CrossOptimistic flag so the target excludes the originating caller from
            // its broadcast — the effect is already inlined in the outer's replay payload; a
            // duplicate would double-apply.
            var callerId = callerCtx?.CallerId;
            var isCrossOptimistic = callerCtx?.IsCrossOptimistic ?? false;
            var callChain = OutgoingCallChain(targetEntityId, methodId);
            var crossCallPath = NextCrossCallPath(changesTarget: true);

            var hop = new RpcCall
            {
                ClientInstanceId = _origin.ClientInstanceId,
                CallCounter = _origin.CallCounter,
                CrossCallPath = crossCallPath,
                MethodId = methodId,
                Payload = argsBytes,
                ServerTimeTicks = serverTimeTicks,
                CallerClientVersion = callerClientVersion,
                CallerId = callerId,
                IsCrossOptimistic = isCrossOptimistic,
                TraceParent = SharedMeta.Core.Diagnostics.MetaCallContext.Current?.Trace.ToTraceParent(),
                CallChain = callChain,
            };
            CrossEntityCallReturn result;
            try
            {
                result = crossCallPath == null
                    ? await targetGrain.HandleCallFromEntityAsync(hop)
                    : await IdempotentGrainCall.RunAsync(() => targetGrain.HandleCallFromEntityAsync(hop), _options.UnansweredCrossCallTimeout,
                        ex => LogHopRetry(ex, targetEntityId, methodId));
            }
            catch (Exception ex)
            {
                AddMissingTargetSequences(IdempotentGrainCall.MissingAfter(ex));
                throw;
            }

            // Entities the target reached in turn join this call's list, ahead of the target's own
            // entry (which the caller's recorder adds on return). A target that failed afterwards
            // leaves them changed all the same.
            AddMissingTargetSequences(result.MissingTargetSequences);
            if (result.NestedCrossEntityCalls is { Count: > 0 } nested)
                _activeProviderBase?.AppendCrossEntityCalls(nested);

            if (result.HasError)
                throw new InvalidOperationException($"Cross-entity call failed: {result.Error}");

            // Cross-entity result: target grain produced ResultBytes as GC byte[]
            // (PackForExternalUsage on the wire-exit boundary). The Orleans [Immutable] marker on
            // CrossEntityCallReturn shared the ROM by reference on this in-silo hop; we can use
            // the bytes as-is.
            return new CrossEntityOperationInfo
            {
                EntityId = targetEntityId,
                EntitySequenceNumber = result.EntitySequenceNumber,
                MethodId = methodId,
                ResultBytes = result.ResultBytes,
                StateTypeId = _serverSignature.StateTypeIdOfMethod(methodId),
            };
        }

        private void LogHopRetry(Exception ex, string targetEntityId, ushort methodId)
            => _logger.LogWarning(ex, "[EntityGrain] Hop {EntityId} → {TargetEntityId} (methodId={MethodId}) failed inside an idempotent call; sending it again",
                _entityId, targetEntityId, methodId);

        // Read-only counterpart of HandleCrossEntityCallAsync for Query methods: the target runs
        // the method through HandleQueryFromEntityAsync, so its sequence stays put and its
        // subscribers get no broadcast. EntitySequenceNumber = 0 tells session/client sequence
        // tracking there is nothing to advance.
        private async Task<CrossEntityOperationInfo> HandleCrossEntityQueryAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            var serviceName = _serverSignature.GetMethodEntry(methodId)?.ServiceName;
            if (serviceName == null)
                throw new InvalidOperationException(
                    $"Cannot resolve entity grain service name for method {methodId}, entity {targetEntityId}");

            // Self-target: a grain call to ourselves would deadlock (non-reentrant). The nested
            // dispatch already reports no sequence advance.
            if (targetEntityId == _entityId && _activeProviderBase != null)
            {
                var resolved = _entityGrainResolver.GetEntityGrainByService(
                    GrainFactory, serviceName, targetEntityId);
                if (resolved is IEntityGrain<TState>)
                    return await _activeProviderBase.HandleNestedCallAsync(targetEntityId, methodId, argsBytes.ToArray());
            }

            var targetGrain = _entityGrainResolver.GetEntityGrainByService(
                GrainFactory, serviceName, targetEntityId);
            if (targetGrain == null)
                throw new InvalidOperationException(
                    $"Cannot resolve entity grain for service {serviceName}, entity {targetEntityId}");

            var callerCtx = MetaContextAccessor.Current;
            var callChain = OutgoingCallChain(targetEntityId, methodId);
            var crossCallPath = NextCrossCallPath(changesTarget: false);
            var hop = new RpcCall
            {
                ClientInstanceId = _origin.ClientInstanceId,
                CallCounter = _origin.CallCounter,
                CrossCallPath = crossCallPath,
                MethodId = methodId,
                Payload = argsBytes,
                ServerTimeTicks = serverTimeTicks,
                CallerClientVersion = callerCtx?.CallerClientVersion ?? _configVersionResolver?.CurrentClientVersion,
                CallerId = callerCtx?.CallerId,
                TraceParent = SharedMeta.Core.Diagnostics.MetaCallContext.Current?.Trace.ToTraceParent(),
                CallChain = callChain,
            };
            var result = crossCallPath == null
                ? await targetGrain.HandleQueryFromEntityAsync(hop)
                : await IdempotentGrainCall.RunAsync(() => targetGrain.HandleQueryFromEntityAsync(hop), _options.UnansweredCrossCallTimeout,
                    ex => LogHopRetry(ex, targetEntityId, methodId));

            if (!result.Success)
                throw new InvalidOperationException($"Cross-entity query failed: {result.Error}");

            return new CrossEntityOperationInfo
            {
                EntityId = targetEntityId,
                EntitySequenceNumber = 0,
                MethodId = methodId,
                ResultBytes = result.ResultBytes,
                StateTypeId = _serverSignature.StateTypeIdOfMethod(methodId),
            };
        }

        // Fire-and-forget cross-entity dispatch for [MetaMethod(Mode = ExecutionMode.Notification)].
        // Routes through the [OneWay]-marked grain entry, then RETURNS the Orleans-dispatch Task —
        // so the source can `await` to ensure the call left this silo before continuing (send-flush
        // semantics), while still not waiting for the receiver's processing.
        private Task HandleCrossEntityOneWayAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            var serviceName = _serverSignature.GetMethodEntry(methodId)?.ServiceName;
            if (serviceName == null)
            {
                _logger.LogWarning("[EntityGrain] OneWay for {MethodId} dropped: cannot resolve service Name for entity {EntityId}",
                    methodId, targetEntityId);
                return Task.CompletedTask;
            }
            var targetGrain = _entityGrainResolver.GetEntityGrainByService(GrainFactory, serviceName, targetEntityId);
            if (targetGrain == null)
            {
                _logger.LogWarning("[EntityGrain] OneWay {Service}.{MethodId} dropped: cannot resolve grain for entity {EntityId}",
                    serviceName, methodId, targetEntityId);
                return Task.CompletedTask;
            }

            var callerCtx = MetaContextAccessor.Current;
            var callerClientVersion = callerCtx?.CallerClientVersion ?? _configVersionResolver?.CurrentClientVersion;
            var callerId = callerCtx?.CallerId;

            // Return the [OneWay] grain-call Task — Orleans completes it on dispatch (not on
            // receiver completion), giving callers await-the-send semantics without waiting for
            // the reply envelope (which [OneWay] suppresses anyway).
            var crossCallPath = NextCrossCallPath(changesTarget: true);
            var dispatch = targetGrain.HandleCallFromEntityOneWayAsync(new RpcCall
            {
                ClientInstanceId = _origin.ClientInstanceId,
                CallCounter = _origin.CallCounter,
                CrossCallPath = crossCallPath,
                MethodId = methodId,
                Payload = argsBytes,
                ServerTimeTicks = serverTimeTicks,
                CallerClientVersion = callerClientVersion,
                CallerId = callerId,
                // Also inside a CrossOptimistic call: the client does not predict this one and nothing
                // in the answer tells about it, so it needs the target's broadcast.
                IsCrossOptimistic = false,
                TraceParent = SharedMeta.Core.Diagnostics.MetaCallContext.Current?.Trace.ToTraceParent(),
            });
            // The synchronous Notification caller drops this Task, so a failed send is logged here
            // or nowhere.
            return dispatch.IsCompletedSuccessfully
                ? dispatch
                : LogFailedOneWayDispatchAsync(dispatch, serviceName, methodId, targetEntityId);
        }

        private async Task LogFailedOneWayDispatchAsync(Task dispatch, string serviceName, ushort methodId, string targetEntityId)
        {
            try
            {
                await dispatch;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EntityGrain] OneWay {Service}.{MethodId} to entity {EntityId} failed to send",
                    serviceName, methodId, targetEntityId);
                throw;
            }
        }

        // Chain of the call this grain is executing (null for a client call or server code outside
        // an entity call). Set at each entry; one call at a time, so a field suffices.
        private string[]? _incomingCallChain;

        private string SelfChainKey => CrossEntityCallScope.Key(StateTypeName, _entityId);

        /// <summary>
        /// The chain an outgoing call carries: this entity appended to the one waiting on it.
        /// Throws <see cref="CrossEntityCycleException"/> when the target is already in the chain.
        /// </summary>
        private string[] OutgoingCallChain(string targetEntityId, ushort methodId)
        {
            var targetStateId = _serverSignature.StateTypeIdOfMethod(methodId);
            var targetStateName = targetStateId < _serverSignature.StateTypes.Count
                ? _serverSignature.StateTypes[targetStateId]
                : null;
            var incoming = _incomingCallChain;
            if (targetStateName != null && incoming != null)
            {
                var targetKey = targetStateName + "|" + targetEntityId;
                foreach (var key in incoming)
                    if (key == targetKey)
                        throw new CrossEntityCycleException(
                            $"Cross-entity call cycle: {string.Join(" → ", incoming)} → {SelfChainKey} → {targetKey}. " +
                            "The target is waiting for this call; restructure so the inner call does not call back.",
                            CrossEntityCallScope.Append(CrossEntityCallScope.Append(incoming, SelfChainKey), targetKey));
            }

            var chain = new string[(incoming?.Length ?? 0) + 1];
            incoming?.CopyTo(chain, 0);
            chain[chain.Length - 1] = SelfChainKey;
            return chain;
        }

        private async Task<byte[]?> LoadCrossEntityStateAsync(string targetEntityId, string stateTypeName)
        {
            // Own state: no grain hop.
            if (targetEntityId == _entityId && (stateTypeName == StateTypeName || stateTypeName == typeof(TState).Name))
                return PackStateIfExists();

            var targetGrain = _entityGrainResolver.GetEntityGrain(GrainFactory, stateTypeName, targetEntityId);
            if (targetGrain == null) return null;
            return await targetGrain.GetEntityStateAsync();
        }

        private async Task ForcePersistStateAsync()
        {
            AdoptLazyMigration();
            PersistRandomBytes();
            await _persistentState.WriteStateAsync();
            _logger.PersistenceForced(_entityId, _requestsSinceLastSave);
            ResetPersistenceTracking();
        }

        /// <summary>
        /// Copies a lazy migration's new schema version onto the persisted state. Must run on every
        /// path that dispatches into the provider (client, cross-entity, query): the migrated state
        /// is written with whatever Version sits next to it, and a stale one makes the next
        /// activation run [MetaInit] / migration again over already migrated data. Returns true
        /// when a migration ran, so the caller persists it now.
        /// </summary>
        private bool AdoptLazyMigration()
        {
            if (_provider is not MetaProviderBase<TState> mpb || !mpb.LazyMigrationCompleted) return false;
            _persistentState.State.Version = mpb.LazyMigrationNewVersion;
            mpb.LazyMigrationCompleted = false;
            _migrationNotPersisted = true;
            return true;
        }

        // A migration whose call then failed writes nothing (failed calls never persist); the next
        // successful call must still write it at once, whatever the persistence policy.
        private bool _migrationNotPersisted;

        private void PersistRandomBytes()
        {
            if (_provider == null)
                return;
            var state = _persistentState.State;
            state.ServerRandomBytes = _provider.GetServerRandomBytes();
            state.OptimisticRandomBytes = _provider.GetOptimisticRandomBytes();
            var namedBytes = _provider.GetNamedRandomsBytes();
            state.NamedRandomsBytes = namedBytes.Length > 0 ? namedBytes : null;
            SyncAppliedMarks();
        }

        // Fan-out: each broadcast variant is a ROM-over-byte[] from the provider. The same
        // ROM is handed to every subscriber via EntityBroadcast.OpBytes; Orleans honors the
        // class-level [Immutable] marker on EntityBroadcast and shares by reference on
        // in-silo hops (no defensive deep-copy). GC reclaims the byte[] once all subscriber
        // packets evict from SessionManager's _pendingPackets and the wire-send completes.
        private ValueTask DistributeBroadcasts(
            ReadOnlyMemory<byte> replayPayload,
            ReadOnlyMemory<byte> patchPayload,
            string serviceName, string methodName, ushort methodId,
            long operationSequence, string? excludePlayerId)
        {
            // Triggers force-patched on their own (the method itself is not) — a subscriber
            // needing any of them takes the patch variant, which carries their patches.
            var patchedTriggers = _activeProviderBase?.FanOutPatchedTriggerIds;
            if (patchedTriggers is { Count: 0 }) patchedTriggers = null;

            bool replayEmpty = replayPayload.IsEmpty;
            bool patchEmpty = patchPayload.IsEmpty;
            if (replayEmpty && patchEmpty)
                return default;
            if (_subscriberRefs.Count == 0)
                return default;
            if (excludePlayerId != null && _subscriberRefs.Count == 1 && _subscriberRefs.ContainsKey(excludePlayerId))
                return default;
            return new ValueTask(DistributeBroadcastsImpl(replayPayload, patchPayload, serviceName, methodName, methodId, patchedTriggers, operationSequence, excludePlayerId));
        }

        private async Task DistributeBroadcastsImpl(
            ReadOnlyMemory<byte> replayPayload,
            ReadOnlyMemory<byte> patchPayload,
            string serviceName, string methodName, ushort methodId,
            IReadOnlyList<ushort>? patchedTriggers,
            long operationSequence, string? excludePlayerId)
        {
            var entityId = _entityId;
            var subscriberCount = _subscriberRefs.Count;

            _logger.DistributingBroadcasts(entityId, operationSequence, 1, subscriberCount, excludePlayerId ?? "none");

            bool replayAvailable = !replayPayload.IsEmpty;
            bool patchAvailable = !patchPayload.IsEmpty;

            var sentCount = 0;
            int patchSent = 0;
            int replaySent = 0;
            foreach (var (playerId, sessionManager) in _subscriberRefs)
            {
                if (excludePlayerId != null && playerId == excludePlayerId)
                {
                    _logger.SkippingExcludedSubscriber(playerId);
                    continue;
                }

                try
                {
                    // Pick variant: subscriber's force-patch contributions (method-level OR
                    // service-level) dictate the patch variant; everyone else gets replay.
                    bool subscriberNeedsPatch = patchAvailable
                        && (SubscriberNeedsPatch(playerId, serviceName, methodId)
                            || (patchedTriggers != null && SubscriberNeedsAnyPatch(playerId, patchedTriggers)));
                    var opPayload = subscriberNeedsPatch ? patchPayload : replayPayload;
                    if (opPayload.IsEmpty) continue;

                    var broadcast = new EntityBroadcast
                    {
                        ExcludePlayerId = excludePlayerId,
                        OpBytes = opPayload,
                        MethodId = methodId
                    };
                    _logger.SendingBroadcast(playerId, entityId, operationSequence, serviceName, methodName);
                    await sessionManager.ReceiveBroadcastAsync(entityId, StateTypeName, broadcast, operationSequence);
                    sentCount++;
                    if (subscriberNeedsPatch) patchSent++;
                    else replaySent++;
                }
                catch (Exception ex)
                {
                    _logger.ErrorBroadcasting(ex, playerId);
                }
            }

            _logger.BroadcastSent(sentCount, subscriberCount, serviceName, methodName);

            SharedMeta.Server.Core.Telemetry.MetricEvents.Broadcast.Recorded(
                typeof(TState).Name, sentCount,
                replayLength: replayAvailable ? replayPayload.Length : 0, replaySent: replaySent,
                patchLength: patchAvailable ? patchPayload.Length : 0, patchSent: patchSent);
        }

        private bool SubscriberNeedsPatch(string playerId, string serviceName, ushort methodId)
        {
            if (_subscriberForcePatchServiceContributions.TryGetValue(playerId, out var svc))
            {
                for (int i = 0; i < svc.Count; i++)
                    if (svc[i] == serviceName) return true;
            }
            if (_subscriberForcePatchContributions.TryGetValue(playerId, out var meth))
            {
                for (int i = 0; i < meth.Count; i++)
                    if (meth[i] == methodId) return true;
            }
            return false;
        }

        private bool SubscriberNeedsAnyPatch(string playerId, IReadOnlyList<ushort> methodIds)
        {
            if (!_subscriberForcePatchContributions.TryGetValue(playerId, out var meth)) return false;
            for (int i = 0; i < methodIds.Count; i++)
                if (meth.Contains(methodIds[i])) return true;
            return false;
        }
    }
}
