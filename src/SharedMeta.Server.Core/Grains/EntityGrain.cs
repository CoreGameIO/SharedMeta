using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Network;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Patch;
using SharedMeta.Core.Transport;
using SharedMeta.Server;
using SharedMeta.Server.Core.Diagnostics;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Telemetry;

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
        // Null when the host has not set up negotiation: every client counts as up to date then.
        private readonly IClientSignatureRegistry? _signatureRegistry;

        // Both set on activation. The second is the same provider, null only for a hand-written one
        // that does not derive from the base class.
        private IMetaProvider<TState> _provider = null!;
        private MetaProviderBase<TState>? _activeProviderBase;

        // What one call serializes on the way goes into this pool, which the provider resets when it
        // starts the next: such bytes are never handed to another grain.
        private readonly Memory.ScratchBufferPool _scratchPool = new(initialCapacity: 8192);

        // GetPrimaryKeyString allocates a new string each time.
        private string _entityId = string.Empty;

        private readonly EntityWriteSchedule _writes = new();

        // The sessions broadcasts go to, by player. Restored from the persisted subscribers on activation.
        private readonly Dictionary<string, ISessionManagerReference> _subscriberRefs = new();
        private readonly ForcePatchSubscribers _forcePatch;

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
            SharedMetaTelemetry? telemetry = null,
            IMetaCallTap? callTap = null)
        {
            _telemetry = telemetry ?? SharedMetaTelemetry.Default;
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
            _forcePatch = new ForcePatchSubscribers(serverSignature.MethodIdCapacity);
        }

        private readonly MetaServerSignature _serverSignature;

        private readonly SharedMetaTelemetry _telemetry;
        private readonly IMetaCallTap? _callTap;

        private MethodTags TagsOf(ushort methodId)
            => _telemetry.GetTags(_serverSignature, methodId);

        /// <summary>
        /// Opens this grain hop's telemetry: span child of the incoming trace (the call's
        /// TraceParent; the request context on the subscribe path; a fresh trace for calls with
        /// none — ServerApi, timers), call context, log scope. Cross-entity calls made inside read
        /// the hop's trace from <c>MetaCallContext.Current</c> into their own RpcCall.
        /// </summary>
        private TelemetryScope StartHop(
            string spanName, string op, MethodTags? tags, string? callerId,
            string? traceParent)
            => TelemetryScope.Start(
                spanName, System.Diagnostics.ActivityKind.Internal,
                TelemetryScope.ResolveIncoming(traceParent),
                _logger, _telemetry.Options.LogScopes,
                op,
                playerId: callerId,
                entityId: _entityId,
                stateType: typeof(TState).Name,
                service: tags?.ServiceName,
                method: tags?.MethodName);

        public override async Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _entityId = this.GetPrimaryKeyString();
            var state = _persistentState.State;

            _logger.EntityGrainActivated(typeof(TState).Name, _entityId);
            MetricEvents.Grain.Activated(typeof(TState).Name);

            _logger.EntityStateLoaded(typeof(TState).Name, _entityId, Subscribers.Count, state.EntitySequenceNumber);

            // Prune expired subscribers. LastActiveUtc is refreshed on graceful deactivation, so this
            // removes entries left behind by a crash, not live subscribers of an idle entity.
            var cutoff = DateTime.UtcNow - _options.SubscriberTtl;
            var expired = Subscribers.Where(kv => kv.Value.LastActiveUtc < cutoff).Select(kv => kv.Key).ToList();
            if (expired.Count > 0)
            {
                RemoveSubscriberRecords(expired);
                _logger.ExpiredSubscribersPruned(_entityId, expired.Count);
                await WriteSubscribersAsync();
            }

            // Before provider init so [MetaInit] and migrations see the normalized state.
            var normalizedOnLoad = state.UserState is IStateLoadedHook loadedHook
                && loadedHook.OnLoadedFromStorage();

            InitializeProvider(state);

            // [MetaInit] and migrations do not run here: they need a client version, and nobody has
            // called yet. The first subscribe or call runs them.

            await RestoreSubscribersAsync();

            _writes.Written();

            // Persist the normalization on deactivation so stored records converge. Skipped for
            // an entity without a record — an activation with no calls must not create one.
            if (normalizedOnLoad && _persistentState.RecordExists)
                _writes.Changed();

            await base.OnActivateAsync(cancellationToken);
        }

        private void InitializeProvider(EntityGrainState<TState> state)
        {
            _provider = _providerFactory.Create();
            _activeProviderBase = _provider as MetaProviderBase<TState>;

            if (_activeProviderBase is { } provider)
            {
                provider.ExecutionModeProvider = _executionModeProvider;
                provider.CallTap = _callTap;
                provider.SeedEntitySequence(state.EntitySequenceNumber);
                provider.EntityCallHandler = HandleCrossEntityCallAsync;
                provider.EntityQueryHandler = HandleCrossEntityQueryAsync;
                provider.EntityCallOneWayHandler = HandleCrossEntityOneWayAsync;
                provider.EntityStateHandler = LoadCrossEntityStateAsync;
                provider.SaveStateHandler = ForcePersistStateAsync;
                provider.TriggerForcePatchQuery = _forcePatch.AnyoneNeedsMethod;
                provider.ServerSignature = _serverSignature;
                // Before Initialize, which draws the seeds of a new entity.
                provider.FreshRandomSeedFactory = _options.FreshRandomSeedFactory;
            }

            _provider.Initialize(
                new MetaProviderContext(_entityId, new Memory.GrainScopedSerializer(_serializer, _scratchPool), GrainFactory, _logger, state.NamedRandomsBytes),
                state.UserState, state.ServerRandomBytes, state.OptimisticRandomBytes);

            if (_activeProviderBase is { } initialized)
            {
                initialized.DeepDesyncMode = _options.DeepDesyncMode;
                // Unseeded, every activation would take the entity for a new one and run [MetaInit].
                initialized.SeedSchemaVersion(state.Version);
            }
        }

        /// <summary>
        /// Registers the persisted subscribers as a subscribe does, so that their clients notice nothing.
        /// </summary>
        private async Task RestoreSubscribersAsync()
        {
            var dropped = false;
            var lowestVersion = LowestSubscriberVersion();
            foreach (var (playerId, subscriber) in Subscribers.ToList())
            {
                try
                {
                    // Pins are not persisted. The client still runs under the branch it pinned, and an
                    // entity without a pin could migrate off it.
                    if (_subscriberRefs.Count == 0) await TryJoinConfigPinsAsync(playerId, subscriber.ClientVersion);
                    await RegisterSubscriberAsync(playerId, GrainFactory.GetGrain<ISessionManagerReference>(playerId),
                        subscriber.ClientVersion, subscriber.ClientSignatureHash, ComputePerEntityCapabilities(subscriber.ClientVersion, out _));
                    _logger.SubscriberRestored(_entityId, playerId);
                }
                catch (Exception ex)
                {
                    // A stale record (no version, its config branch unpublished since) must not keep
                    // the entity from activating. Dropped: the client resubscribes or gets a
                    // structured refusal on its next call.
                    DropSubscriber(playerId);
                    // Its pin must not hold for the others.
                    if (_subscriberRefs.Count == 0) _activeProviderBase?.ClearConfigPins();
                    dropped = true;
                    _logger.LogWarning(ex, "[EntityGrain] Dropped persisted subscriber {PlayerId} of {EntityId}: its config could not be resolved", playerId, _entityId);
                }
            }
            if (!dropped) return;
            // Dropped one by one, only the last of them would be remembered.
            if (Subscribers.Count == 0) _subscribersState.State.LastSubscriberVersion = lowestVersion;
            await WriteSubscribersAsync();
        }

        public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            _logger.EntityGrainDeactivating(typeof(TState).Name, _entityId);

            // Null when the activation failed.
            _provider?.OnDeactivating();

            // Nothing is written for an entity nobody has called.
            if (_writes.IsDirty)
            {
                await WriteEntityStateAsync();
                _logger.EntityStatePersisted(_entityId);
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

            if (_subscriberRefs.Count > 0) MetricEvents.Subscriber.Removed(typeof(TState).Name, _subscriberRefs.Count);
            MetricEvents.Grain.Deactivated(
                typeof(TState).Name, reason.ReasonCode.ToString());

            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        public async Task<EntitySnapshot> SubscribeAsync(string playerId, ISessionManagerReference sessionManager, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            using var __t = StartHop(SharedMetaActivities.SpanEntitySubscribe,
                MetaCallOps.Subscribe, null, playerId, null);
            using var __m = SubscribeMeasurement.Start(typeof(TState).Name, __t.Activity);
            try
            {
                return await SubscribeCoreAsync(playerId, sessionManager, clientVersion, clientSignatureHash, clientInstanceId);
            }
            catch
            {
                __m.MarkError();
                // Set for this player; refused, they must not hold the entity on their branch for the next.
                ClearPinsWhenUnsubscribed();
                throw;
            }
        }

        private async Task<EntitySnapshot> SubscribeCoreAsync(
            string playerId, ISessionManagerReference sessionManager, string? clientVersion, ulong clientSignatureHash, Guid clientInstanceId)
        {
            await EnsureSubscriberAccessAsync(playerId);
            await InitOrMigrateForSubscriberAsync(clientVersion);

            // Only a schema step marked Breaking refuses older clients: the others can skip fields
            // they do not know.
            if (!_provider.IsClientConfigCompatible(clientVersion, out var requirement))
            {
                _logger.LogWarning(
                    "[EntityGrain] Subscribe rejected (breaking schema): entity={EntityId} player={PlayerId} " +
                    "client configs do not meet {Requirement} required by the current state schema.",
                    _entityId, playerId, requirement);
                throw new IncompatibleFeatureException(new FeatureRequirement
                {
                    FeatureKind = "State",
                    Identifier = StateTypeName,
                    MinRequiredVersion = requirement ?? "",
                    Reason = "State schema introduced a structural change ([MetaStateVersion(..., Breaking = true)]). Update the client to use this entity.",
                });
            }

            await JoinConfigPinsAsync(playerId, clientVersion);

            var augmentedCaps = ComputePerEntityCapabilities(clientVersion, out var boundaries);
            if (augmentedCaps != null && _logger.IsEnabled(LogLevel.Debug))
                _logger.ConfigBoundaryApplies(_entityId, playerId, string.Join(",", augmentedCaps.ForceServerPatchServices), ConfigBoundaryEvaluator.Describe(boundaries));
            if (augmentedCaps is { RejectedServices.Count: > 0 })
            {
                // This client would need patches of these services, which do not produce any.
                var rejectedCsv = string.Join(",", augmentedCaps.RejectedServices);
                _logger.LogWarning(
                    "[EntityGrain] Subscribe rejected (config boundary, no patch tracking): entity={EntityId} " +
                    "player={PlayerId} services={Services} — client config is below a structural boundary and " +
                    "the service opted out of patch tracking. Boundary: {Boundary}",
                    _entityId, playerId, rejectedCsv, ConfigBoundaryEvaluator.Describe(boundaries));
                throw new IncompatibleFeatureException(new FeatureRequirement
                {
                    FeatureKind = "Service",
                    Identifier = rejectedCsv,
                    MinRequiredVersion = string.Join(", ", boundaries.Select(ConfigBoundaryEvaluator.RequirementOf)),
                    Reason = "A config structural boundary requires ServerPatch for these services, but they " +
                             "opted out of patch tracking ([MetaService(PatchTracking = false)]). Update the client.",
                });
            }

            await RegisterSubscriberAsync(playerId, sessionManager, clientVersion, clientSignatureHash, augmentedCaps);
            _logger.PlayerSubscribed(_entityId, playerId);
            await WriteSubscribersAsync();

            var namedBytes = _provider.GetNamedRandomsBytes();
            return new EntitySnapshot
            {
                StateBytes = _provider.GetStateBytes(),
                CurrentSequenceNumber = _persistentState.State.EntitySequenceNumber,
                OptimisticRandomBytes = _provider.GetOptimisticRandomBytes(),
                NamedRandomsBytes = namedBytes is { Length: > 0 } ? namedBytes : null,
                // Those the server runs the calls under, which need not be the client's own.
                ConfigVersions = _activeProviderBase?.ToConfigVersionEntries(
                    _activeProviderBase.ResolveEffectiveServiceConfigVersions(clientVersion)),
                AugmentedCapabilities = augmentedCaps,
                AppliedCallCounter = AppliedCallCounterFor(playerId, clientInstanceId),
                LastClientTimeTicks = AllowsOfflinePlay ? LastClientTimeFor(playerId) : 0,
                AppliedCrossCalls = AppliedCrossCallsFor(playerId, clientInstanceId),
            };
        }

        // ── Idempotent calls ─────────────────────────────────────────────
        private AppliedCallMarks? KnownMarks => _persistentState.State.AppliedCallMarks;

        private AppliedCallMarks MarksToChange => _persistentState.State.AppliedCallMarks ??= new AppliedCallMarks();

        private bool AllowsOfflinePlay => _options.OfflineReplayWindowTicks > 0;

        private bool IsPrivate => _activeProviderBase == null || _activeProviderBase.Scope == EntityScope.Private;

        private TimeSpan? EffectiveIdempotencyRetention
        {
            get
            {
                var baseRetention = IsPrivate
                    ? _options.PrivateIdempotencyMarkRetention
                    : (TimeSpan?)_options.IdempotencyMarkRetention;
                if (!baseRetention.HasValue) return null; // Non-expiring (Private default)

                if (!AllowsOfflinePlay) return baseRetention;
                var minTicks = _options.OfflineReplayWindowTicks + TimeSpan.FromHours(1).Ticks;
                return minTicks > baseRetention.Value.Ticks
                    ? TimeSpan.FromTicks(minTicks)
                    : baseRetention;
            }
        }

        private long AppliedCallCounterFor(string playerId, Guid clientInstanceId)
            => KnownMarks?.AppliedCounter(playerId, clientInstanceId, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention) ?? 0;

        private AppliedCrossCalls? AppliedCrossCallsFor(string playerId, Guid clientInstanceId)
            => clientInstanceId == Guid.Empty
                ? null
                : KnownMarks?.LatestCrossCalls(playerId, clientInstanceId, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention);

        private long LastClientTimeFor(string playerId) => KnownMarks?.LastClientTimeTicks(playerId) ?? 0;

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
            => MarksToChange.Record(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers,
                effectiveClientTimeTicks);

        // On an entity of many players only for one it has marks of: a new entry for everybody who calls
        // it would push out marks of others, whose repeated calls would then run twice.
        private void RecordClientTime(string playerId, long clientTimeTicks)
        {
            if (IsPrivate || KnownMarks?.Players.ContainsKey(playerId) == true)
                MarksToChange.RecordClientTime(playerId, clientTimeTicks, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers);
        }

        // ── Idempotent calls that reach other entities ───────────────────

        /// <summary>
        /// What the call this grain is running was sent with, and what its own hops add. Set at each
        /// entry and cleared at the end; one call at a time, so a field suffices.
        /// </summary>
        private struct RunningCall
        {
            /// <summary>Entities waiting for this one; null for a call of a client or of server code.</summary>
            public string[]? Chain;

            /// <summary>0 = not inside an idempotent call; the fields up to ChangedOthers mean nothing then.</summary>
            public long CallCounter;
            public Guid ClientInstanceId;
            /// <summary>This grain's place in the tree of calls; null for the entity the client called.</summary>
            public string? Path;
            public int NextOrdinal;
            public bool ChangedOthers;

            /// <summary>Numbers the hops took and could not tell. Kept for any call.</summary>
            public MissingSequences MissingTargetSequences;
        }

        private RunningCall _running;

        private static RunningCall RunningFrom(RpcCall call, bool insideIdempotent)
            => insideIdempotent
                ? new RunningCall { Chain = call.CallChain, ClientInstanceId = call.ClientInstanceId, CallCounter = call.CallCounter, Path = call.CrossCallPath }
                : new RunningCall { Chain = call.CallChain };

        private void AddMissingTargetSequences(MissingSequences missing)
        {
            if (missing > _running.MissingTargetSequences) _running.MissingTargetSequences = missing;
        }

        /// <summary>
        /// Place of the next outgoing hop in the client call's tree, or null outside an idempotent
        /// call. Numbered by the caller, not by arrival at the target: a repeat that skips a branch
        /// already applied would shift the arrival order below it.
        /// </summary>
        private string? NextCrossCallPath(bool changesTarget)
        {
            if (_running.CallCounter == 0) return null;
            _running.ChangedOthers |= changesTarget;
            var ordinal = (_running.NextOrdinal++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return _running.Path == null ? ordinal : _running.Path + "." + ordinal;
        }

        private static bool IsInsideIdempotentCall(RpcCall call)
            => call.CrossCallPath != null
               && call.CallCounter > 0
               && call.ClientInstanceId != Guid.Empty
               && call.CallerId != null;

        private bool TryGetRecordedCrossCall(RpcCall call, uint argsCrc, [NotNullWhen(true)] out CrossCallAnswer? answer)
        {
            answer = null;
            if (KnownMarks is not { } marks) return false;
            var match = marks.FindCrossCall(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                call.CrossCallPath!, call.MethodId, argsCrc, DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, out answer);
            if (match == AppliedCallMarks.CrossCallMatch.Repeat && answer is not null)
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
                    _entityId, call.CallerId, call.CallCounter, call.CrossCallPath, answer!.MethodId, call.MethodId);
            return false;
        }

        private async ValueTask FinishOwedWriteAsync()
        {
            if (_writes.IsOwed) await PersistIfNeededImpl(forcePersist: true);
        }

        private void RecordCrossCall(RpcCall call, uint argsCrc, long entitySequence, ReadOnlyMemory<byte> resultBytes,
            List<CrossEntityOperationInfo>? nested = null)
            => MarksToChange.RecordCrossCall(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                new CrossCallAnswer
                {
                    Path = call.CrossCallPath!,
                    MethodId = call.MethodId,
                    ArgsCrc = argsCrc,
                    EntitySequence = entitySequence,
                    ResultBytes = resultBytes.ToArray(),
                    Nested = nested?.ConvertAll(NestedCallAnswer.From),
                    MissingTargetSequences = _running.MissingTargetSequences,
                },
                DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention, _options.IdempotencyMaxCallers);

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
                var lastVersion = _subscribersState.State.LastSubscriberVersion;
                void PutBack()
                {
                    _subscribersState.State.Subscribers = live;
                    _subscribersState.State.LastSubscriberVersion = lastVersion;
                }
                try
                {
                    await _subscribersState.ReadStateAsync();
                    PutBack();
                    await _subscribersState.WriteStateAsync();
                }
                catch (Exception ex)
                {
                    PutBack();
                    _logger.LogWarning(ex, "[EntityGrain] Subscriber record write failed after ETag refresh: entity={EntityId}", _entityId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EntityGrain] Subscriber record write failed: entity={EntityId}", _entityId);
            }
        }

        /// <summary>
        /// Everything the grain keeps of a subscriber, for a subscribe, a reclaim and an activation
        /// alike. Does not persist; callers write the record.
        /// </summary>
        private async Task RegisterSubscriberAsync(
            string playerId, ISessionManagerReference sessionManager, string? clientVersion, ulong clientSignatureHash,
            EntityAugmentedCapabilities? augmentedCaps)
        {
            // First: when it fails, the player is not half registered.
            var signature = clientSignatureHash != 0 && _signatureRegistry != null
                ? await _signatureRegistry.TryGetAnnotatedAsync(clientSignatureHash)
                : null;

            Subscribers[playerId] = new PersistedSubscriberInfo
            {
                PlayerId = playerId,
                LastActiveUtc = DateTime.UtcNow,
                ClientVersion = clientVersion,
                ClientSignatureHash = clientSignatureHash,
            };
            if (!_subscriberRefs.ContainsKey(playerId)) MetricEvents.Subscriber.Added(typeof(TState).Name);
            _subscriberRefs[playerId] = sessionManager;
            _forcePatch.Set(playerId, ForcePatchSubscribers.MethodsOf(signature),
                augmentedCaps?.ForceServerPatchServices.ToArray() ?? Array.Empty<string>());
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
            SubscriptionResult Failed(string reason)
            {
                ClearPinsWhenUnsubscribed();
                return new SubscriptionResult
                {
                    EntityId = _entityId,
                    Status = SubscriptionStatus.Failed,
                    FailureReason = reason,
                    StateTypeName = StateTypeName,
                };
            }

            try
            {
                // The claims come from the client: no path may skip the check.
                await EnsureSubscriberAccessAsync(playerId);

                // The sequence number alone tells whether the client's copy is current. The list of
                // subscribers does not: an unsubscribe on a dropped connection, a restart or the
                // expiry of an entry leave the state as it was, and a snapshot sent then would undo
                // what the player did offline.
                var sameClient = !Subscribers.TryGetValue(playerId, out var existing) || existing.ClientSignatureHash == clientSignatureHash;
                if (_persistentState.State.EntitySequenceNumber == lastKnownEntitySequence && sameClient
                    // Init or a migration that runs now changes the state under the client.
                    && !await InitOrMigrateForSubscriberAsync(clientVersion)
                    && _provider.IsClientConfigCompatible(clientVersion, out _)
                    && (await TryJoinConfigPinsAsync(playerId, clientVersion)).Joined
                    && ComputePerEntityCapabilities(clientVersion, out _) is var augmentedCaps
                    && augmentedCaps is not { RejectedServices.Count: > 0 })
                {
                    await RegisterSubscriberAsync(playerId, sessionManager, clientVersion, clientSignatureHash, augmentedCaps);
                    await WriteSubscribersAsync();
                    return new SubscriptionResult
                    {
                        EntityId = _entityId,
                        Status = SubscriptionStatus.Continued,
                        EntitySequenceNumber = _persistentState.State.EntitySequenceNumber,
                        StateTypeName = StateTypeName,
                        AugmentedCapabilities = augmentedCaps,
                    };
                }

                // Also for a client the checks above declined: this one says why.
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
                    LastClientTimeTicks = snapshot.LastClientTimeTicks,
                    AppliedCrossCalls = snapshot.AppliedCrossCalls,
                };
            }
            catch (EntityAccessDeniedException ex)
            {
                _logger.LogWarning("[EntityGrain] Reclaim denied: entity={EntityId} player={PlayerId} reason={Reason}", _entityId, playerId, ex.Message);
                return Failed(ex.Message);
            }
            catch (IncompatibleFeatureException ex)
            {
                _logger.LogWarning("[EntityGrain] Reclaim schema-incompatible: entity={EntityId} player={PlayerId} reason={Reason}", _entityId, playerId, ex.Requirement.Reason);
                return Failed($"Schema incompatible: {ex.Requirement.Reason}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[EntityGrain] Reclaim unexpected error: entity={EntityId} player={PlayerId}", _entityId, playerId);
                return Failed($"Reclaim failed: {ex.Message}");
            }
        }

        /// <summary>Throws <see cref="EntityAccessDeniedException"/> when the entity's access policy refuses the player.</summary>
        private async Task EnsureSubscriberAccessAsync(string playerId)
        {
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
            if (_activeProviderBase is not { } mpbInit) return false;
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
            if (!await mpbInit.RunInitOrMigrateAsync(migrationDriverVersion, cap))
            {
                // Perhaps migrated by an earlier subscribe that failed at the store: this client was
                // not told of it.
                if (!_writes.IsOwed) return false;
                await FinishOwedWriteAsync();
                return true;
            }

            PersistRandomBytes();
            await WriteEntityStateAsync();
            _logger.EntityStateInitialized(typeof(TState).Name, _entityId, _persistentState.State.Version);
            return true;
        }

        /// <summary>
        /// The first subscriber of an entity decides which config versions it runs under; a Shared entity
        /// refuses those who cannot join them. A Global one always runs under the server's current versions.
        /// </summary>
        private async Task JoinConfigPinsAsync(string playerId, string? clientVersion)
        {
            var (joined, reason) = await TryJoinConfigPinsAsync(playerId, clientVersion);
            if (joined) return;
            _logger.LogWarning(
                "[EntityGrain] Shared-session pin mismatch: entity={EntityId} player={PlayerId} reason={Reason}",
                _entityId, playerId, reason);
            throw new EntityAccessDeniedException(
                $"Cannot join this shared session — your app version is on a different config branch. {reason}");
        }

        private async Task<(bool Joined, string? Reason)> TryJoinConfigPinsAsync(string playerId, string? clientVersion)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (!TryJoinConfigPins(clientVersion, out var reason)) return (false, reason);

                try
                {
                    if (_activeProviderBase != null) await _activeProviderBase.InitializeConfigsAsync(clientVersion);
                    return (true, null);
                }
                catch (Exception ex)
                {
                    // Not a reason to refuse: a call fetches what is still missing.
                    _logger.LogWarning(ex,
                        "[EntityGrain] InitializeConfigsAsync failed for entity={EntityId} player={PlayerId} — " +
                        "[ServiceConfig] providers may still be cold on first call.", _entityId, playerId);
                }

                // The version may have turned out to be unreadable. Pinned to it, the entity would fail every
                // call while anyone is subscribed; resolved again, it gets another one. Not under the others.
                if (attempt == ConfigPinAttempts || _subscriberRefs.Keys.Any(id => id != playerId)) return (true, null);
                _activeProviderBase?.ClearConfigPins();
            }
        }

        private const int ConfigPinAttempts = 3;

        private bool TryJoinConfigPins(string? clientVersion, out string? reason)
        {
            reason = null;
            if (PinConfigsIfUnpinned(clientVersion)) return true;
            return _activeProviderBase is not { Scope: EntityScope.Shared } shared
                || shared.ValidateClientCompatibleWithPins(clientVersion, out reason);
        }

        private bool PinConfigsIfUnpinned(string? clientVersion)
        {
            if (_activeProviderBase is not { ActiveConfigPins.Count: 0 } provider || provider.Scope == EntityScope.Global) return false;
            provider.EstablishConfigPinsFromClientVersion(clientVersion);
            return true;
        }

        // As the client spells it in its list of state types.
        private static string StateTypeName => typeof(TState).FullName ?? typeof(TState).Name;

        // Delegates the boundary check to ConfigBoundaryEvaluator (pure, unit-tested).
        // Returns null when no boundaries apply; triggered lists the boundaries the client is behind.
        private EntityAugmentedCapabilities? ComputePerEntityCapabilities(
            string? clientVersion, out List<ConfigBoundaryEntry> triggered)
        {
            triggered = new List<ConfigBoundaryEntry>();
            if (_serverSignature.ConfigBoundaries is not { Count: > 0 }
                || _activeProviderBase is not { ServiceConfigTypes.Length: > 0 } provider)
                return null;

            // Two versions per config type:
            //   * pinned     — what the server executes under (Private/Shared pin, or Global's
            //                  CurrentClientVersion resolution). The bytes on the wire reflect this.
            //   * clientCode — what the client's code was built to interpret, derived purely
            //                  from its ClientVersion via [MetaConfigVersion] rules. Unclamped
            //                  by the entity pin — it's the client's natural schema.
            var pinned = ByConfigType(provider.ServiceConfigTypes, provider.ResolveEffectiveServiceConfigVersions(clientVersion));
            var clientCode = ByConfigType(provider.ServiceConfigTypes, provider.ResolveClientServiceConfigVersions(clientVersion));

            var services = ConfigBoundaryEvaluator.ComputeAffectedServices(
                _serverSignature.ConfigBoundaries, _serverSignature.Methods, pinned, clientCode, out triggered);
            if (services.Count == 0) return null;

            // Split by whether the server can actually produce a patch: a boundary force-patching a
            // service that opted out of patch tracking (no copy → no diff) goes to RejectedServices,
            // and the subscribe path rejects rather than mis-serving an empty patch.
            ConfigBoundaryEvaluator.SplitByPatchTrackability(
                services, _serverSignature.Methods, out var forcePatch, out var rejected);

            return new EntityAugmentedCapabilities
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
            RemoveSubscriberRecords([playerId]);
            if (_subscriberRefs.Remove(playerId)) MetricEvents.Subscriber.Removed(typeof(TState).Name);
            _forcePatch.Remove(playerId);
        }

        // Every removal goes through here: the version the entity ran under must outlive its last subscriber.
        private void RemoveSubscriberRecords(IReadOnlyCollection<string> playerIds)
        {
            if (Subscribers.Count == 0) return;
            var version = playerIds.Count < Subscribers.Count ? null : LowestSubscriberVersion();
            foreach (var playerId in playerIds) Subscribers.Remove(playerId);
            // Null for a client that named none: it ran under the server's version, and so will the calls.
            if (Subscribers.Count == 0) _subscribersState.State.LastSubscriberVersion = version;
        }

        // Pin lives only while there are active subscribers. When the last leaves, drop pins so
        // the next first-subscriber re-establishes fresh — picks up any patch published while the
        // entity was effectively idle.
        private void ClearPinsWhenUnsubscribed()
        {
            if (Subscribers.Count == 0 && _activeProviderBase is { ActiveConfigPins.Count: > 0 } provider)
            {
                provider.ClearConfigPins();
                _logger.LogDebug(
                    "[EntityGrain] Cleared config pins on '{EntityId}' — no active subscribers remain.",
                    _entityId);
            }
        }

        public async ValueTask<EntityCallResult> HandleCallAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);

            var sigEntry = _serverSignature.GetMethodEntry(call.MethodId);
            var callServiceName = sigEntry?.ServiceName ?? string.Empty;
            var callMethodName = sigEntry?.Alias ?? string.Empty;

            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMetaActivities.SpanEntityRpc,
                MetaCallOps.Rpc, tags, call.CallerId, call.TraceParent);
            using var __m = RpcMeasurement.Start(tags, call.Payload.Length, __t.Activity);

            var state = _persistentState.State;

            // Each of these modes has a channel with checks of its own, or none at all. Run from
            // here, a Query would skip its [RequirePermission]. The signature knows the mode also of
            // a method that belongs to another state type.
            if (sigEntry?.Mode is ExecutionMode.Query or ExecutionMode.Signal or ExecutionMode.LocalQuery)
            {
                var refusal = new MetaNotClientCallableException(callServiceName, callMethodName, sigEntry.Mode);
                __m.MarkError(MetaCallErrorKinds.Rejected);
                _logger.ErrorHandlingCall(refusal);
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.Rpc, call, refusal, refusal.Message, rejected: true);
                _activeProviderBase?.EndFailureScope();
                return new EntityCallResult { EntitySequenceNumber = state.EntitySequenceNumber, Error = refusal.Message };
            }

            // Before the sequence number: a repeat runs nothing and must not leave a number that
            // no subscriber ever receives an op for.
            var idempotent = IsIdempotentCall(call);
            if (idempotent && KnownMarks?.IsApplied(call.CallerId!, call.ClientInstanceId, call.CallCounter,
                    DateTime.UtcNow.Ticks, EffectiveIdempotencyRetention) == true)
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
            if (AllowsOfflinePlay && call.CallerId != null && call.ServerTimeTicks > 0)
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

            _running = idempotent
                ? new RunningCall { ClientInstanceId = call.ClientInstanceId, CallCounter = call.CallCounter }
                : default;
            List<CrossEntityOperationInfo>? crossEntityCalls = null;

            try
            {
                bool requirePatchForFanOut = ShouldForcePatchForFanOut(call.MethodId, callServiceName);
                await SupplyOwnerVersionIfMissingAsync(call);

                // isClientOriginated: true → provider rejects [MetaMethod(GenerateClientApi=false)]
                // methods. Cross-entity peers land at HandleCallFromEntityAsync below with false.
                var providerResult = await _provider.HandleCallAsync(call, isClientOriginated: true, requirePatchForFanOut: requirePatchForFanOut, entitySequenceNumber: operationSequence);
                forcePersist = providerResult.ForcePersist;
                crossEntityCalls = providerResult.CrossEntityCalls;

                ReadOnlyMemory<byte> responsePayload = default;
                ReadOnlyMemory<byte> replayPayload = default;
                ReadOnlyMemory<byte> patchPayload = default;
                if (_activeProviderBase is { } outgoing)
                {
                    responsePayload = outgoing.TakeOutgoingResponse();
                    replayPayload = outgoing.TakeOutgoingBroadcastReplay();
                    patchPayload = outgoing.TakeOutgoingBroadcastPatch();
                }

                forcePersist |= AdoptLazyMigration();

                if (providerResult.Error != null)
                {
                    failed = true;
                    __m.MarkError(providerResult.ErrorKind
                        ?? (providerResult.Rejected ? MetaCallErrorKinds.Rejected : MetaCallErrorKinds.ProviderError));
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
                        MissingTargetSequences = _running.MissingTargetSequences,
                    };
                }

                PersistRandomBytes();
                if (idempotent)
                {
                    RecordAppliedCall(call, AllowsOfflinePlay ? call.ServerTimeTicks : 0);
                    // The targets are written already. Left to a lazy policy, this entity could lose
                    // its half of the call in a crash after the client was told it is done.
                    if (_running.ChangedOthers) _writes.Owe();
                }
                else if (AllowsOfflinePlay && call.CallerId != null && call.ServerTimeTicks > 0)
                    RecordClientTime(call.CallerId, call.ServerTimeTicks);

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
                    MissingTargetSequences = _running.MissingTargetSequences,
                };
            }
            catch (Exception ex)
            {
                __m.MarkError(MetaProviderBase<TState>.ErrorKindOf(ex, MetaCallErrorKinds.Exception));
                _logger.ErrorHandlingCall(ex);
                failed = true;
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.Rpc,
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
                    MissingTargetSequences = _running.MissingTargetSequences,
                };
            }
            finally
            {
                _running = default;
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

            var named = _provider.GetNamedRandomsBytes();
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
        // It does not check GenerateClientApi, because cross-entity calls are
        // server-internal — the caller is another grain that has already authorized the
        // originating client through its own public API. Transports (SignalR MetaHub, HTTP
        // polling, etc.) must route client packets only to HandleCallAsync / HandleQueryAsync /
        // HandleSignalAsync. Adding any client-reachable wiring to HandleCallFromEntityAsync
        // would silently bypass the [MetaMethod(GenerateClientApi = false)] protection.
        public async ValueTask<CrossEntityCallReturn> HandleCallFromEntityAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(call.CallChain, SelfChainKey);

            var sigEntry = _serverSignature.GetMethodEntry(call.MethodId);
            var callServiceName = sigEntry?.ServiceName ?? string.Empty;
            var callMethodName = sigEntry?.Alias ?? string.Empty;

            // kind="normal" splits the awaited cross-entity path from the [OneWay] notification
            // path (kind="notification") in the same histogram.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMetaActivities.SpanCrossEntityCall,
                MetaCallOps.CrossEntity, tags, call.CallerId, call.TraceParent);
            using var __m = CrossEntityCallMeasurement.Start(tags, "normal", __t.Activity);

            // Before the sequence number, as for a client's repeat.
            var insideIdempotent = IsInsideIdempotentCall(call);
            var argsCrc = insideIdempotent ? PatchCrc.Compute(call.Payload) : 0u;
            if (insideIdempotent && TryGetRecordedCrossCall(call, argsCrc, out var recorded))
            {
                await FinishOwedWriteAsync();
                return new CrossEntityCallReturn
                {
                    // The original number: the caller's session skips it when it has it already, and
                    // fills its gap when it does not.
                    EntitySequenceNumber = recorded.EntitySequence,
                    ResultBytes = recorded.ResultBytes,
                    NestedCrossEntityCalls = recorded.Nested?.ConvertAll(n => n.ToOperation()),
                    MissingTargetSequences = recorded.MissingTargetSequences,
                };
            }

            var state = _persistentState.State;
            var operationSequence = ++state.EntitySequenceNumber;
            var forcePersist = false;
            var failed = false;
            _running = RunningFrom(call, insideIdempotent);
            List<CrossEntityOperationInfo>? nestedCalls = null;

            try
            {
                // isClientOriginated: false → cross-entity calls are server-internal; the
                // calling entity's public method already authorized the originating client
                // through its own access policy. [MetaMethod(GenerateClientApi=false)] methods
                // are reachable here.
                bool requirePatchForFanOut = ShouldForcePatchForFanOut(call.MethodId, callServiceName);

                await SupplyOwnerVersionIfMissingAsync(call);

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
                if (_activeProviderBase is { } outgoing)
                {
                    resultPayload = outgoing.TakeOutgoingResult();
                    replayPayload = outgoing.TakeOutgoingBroadcastReplay();
                    patchPayload = outgoing.TakeOutgoingBroadcastPatch();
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
                        MissingTargetSequences = _running.MissingTargetSequences,
                    };
                }

                PersistRandomBytes();
                if (insideIdempotent)
                {
                    RecordCrossCall(call, argsCrc, operationSequence, resultPayload, nestedCalls);
                    // Whatever the policy: the calling entity must not keep its half without this one,
                    // and only the latest call's answers are kept, which holds if it is on disk before
                    // the next call starts.
                    _writes.Owe();
                }

                // Conditional caller exclusion:
                //   * CrossOptimistic outer call — exclude the originating client. The cross-call's
                //     effect on this target is already inlined in the outer call's replay payload
                //     (the nested call's result + inner replay tape), so a duplicate
                //     broadcast would double-apply on the caller's client.
                //   * Non-CrossOptimistic outer call — caller did NOT execute the cross-call
                //     locally, relies on this broadcast to learn the target's state change.
                var excludeCaller = call.IsCrossOptimistic ? call.CallerId : null;
                await DistributeBroadcasts(
                    replayPayload,
                    patchPayload,
                    callServiceName, callMethodName, call.MethodId,
                    operationSequence, excludePlayerId: excludeCaller);

                return new CrossEntityCallReturn
                {
                    EntitySequenceNumber = operationSequence,
                    ResultBytes = resultPayload,
                    Error = providerResult.Error,
                    NestedCrossEntityCalls = nestedCalls,
                    MissingTargetSequences = _running.MissingTargetSequences,
                };
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.ErrorHandlingCrossEntityCall(ex);
                failed = true;
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.CrossEntity,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                var (sequence, _) = await SettleFailedCallAsync(
                    call, ex.Message, MetaProviderBase<TState>.IsRejection(ex), operationSequence, default,
                    callServiceName, callMethodName, excludePlayerId: null);
                return new CrossEntityCallReturn
                {
                    EntitySequenceNumber = sequence,
                    Error = ex.Message,
                    NestedCrossEntityCalls = nestedCalls,
                    MissingTargetSequences = _running.MissingTargetSequences,
                };
            }
            finally
            {
                _running = default;
                _activeProviderBase?.EndFailureScope();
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
            MetricEvents.CrossEntity.OneWayDispatched(
                _serverSignature.GetMethodEntry(call.MethodId)?.ServiceName ?? "?");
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
            // Whether the client may ask this is checked by the provider.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMetaActivities.SpanEntityQuery,
                MetaCallOps.Query, tags, call.CallerId, call.TraceParent);
            using var __m = RpcMeasurement.StartQuery(tags, __t.Activity);
            try
            {
                await SupplyOwnerVersionIfMissingAsync(call);
                var response = await _provider.HandleQueryAsync(call);
                if (response.Error != null)
                {
                    __m.MarkError(MetaCallErrorKinds.ProviderError);
                    ReportRefusedQuery(call, response.Error);
                }
                return response;
            }
            catch (Exception ex)
            {
                __m.MarkError(MetaProviderBase<TState>.ErrorKindOf(ex, MetaCallErrorKinds.Exception));
                _logger.ErrorHandlingCall(ex);
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.Query,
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

            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMetaActivities.SpanEntityQuery,
                MetaCallOps.CrossEntity, tags, call.CallerId, call.TraceParent);
            using var __m = CrossEntityCallMeasurement.Start(tags, "query", __t.Activity);
            // The calling method may read this entity first and change it next. After a crash in
            // between, its repeat must read what it read then, not its own change — or it would
            // decide differently and leave half of the call applied.
            var insideIdempotent = IsInsideIdempotentCall(call);
            var argsCrc = insideIdempotent ? PatchCrc.Compute(call.Payload) : 0u;
            if (insideIdempotent && TryGetRecordedCrossCall(call, argsCrc, out var recorded))
                return new QueryCallResponse { Success = true, ResultBytes = recorded.ResultBytes };

            // A query may still reach other entities (sibling hops): the chain must carry on.
            _running = RunningFrom(call, insideIdempotent);
            try
            {
                await SupplyOwnerVersionIfMissingAsync(call);
                var response = await _provider.HandleQueryFromEntityAsync(call);
                if (response.Error != null)
                {
                    __m.MarkError();
                    ReportRefusedQuery(call, response.Error);
                }
                // In memory only: the answer matters once this entity is changed by the same call,
                // and that change writes it.
                else if (insideIdempotent)
                    RecordCrossCall(call, argsCrc, 0, response.ResultBytes);
                return response;
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.ErrorHandlingCrossEntityCall(ex);
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.Query,
                    call, ex, ex.Message, MetaProviderBase<TState>.IsRejection(ex));
                return new QueryCallResponse { Error = ex.Message };
            }
            finally
            {
                _running = default;
                _activeProviderBase?.EndFailureScope();
            }
        }

        public async Task HandleSignalAsync(RpcCall call)
        {
            using var __frame = CrossEntityCallScope.Enter(null, SelfChainKey);
            // Whether the client may send this is checked by the provider, which also logs and
            // swallows its errors: nobody waits for an answer.
            var tags = TagsOf(call.MethodId);
            using var __t = StartHop(SharedMetaActivities.SpanEntitySignal,
                MetaCallOps.Signal, tags, call.CallerId, call.TraceParent);
            using var __m = RpcMeasurement.StartSignal(tags, __t.Activity);
            try
            {
                if (_activeProviderBase != null) _activeProviderBase.SignalErrorKind = null;
                await SupplyOwnerVersionIfMissingAsync(call);
                await _provider.HandleSignalAsync(call);
                if (_activeProviderBase?.SignalErrorKind is { } failed) __m.MarkError(failed);
            }
            catch (Exception ex)
            {
                __m.MarkError(MetaProviderBase<TState>.ErrorKindOf(ex, MetaCallErrorKinds.Exception));
                _activeProviderBase?.ReportCallFailure(MetaDispatchKind.Signal,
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
            provider.ReportCallFailure(MetaDispatchKind.Query, call, null, error, rejected: true);
        }

        public Task<byte[]?> GetEntityStateAsync() => Task.FromResult(PackStateIfExists());

        // Null for an entity nobody created: no stored record, no in-memory change, never
        // initialized. GetState<T> documents null for a missing entity — a default-constructed
        // state would read as a real, empty one.
        private byte[]? PackStateIfExists()
        {
            var state = _persistentState.State;
            if (!_persistentState.RecordExists && !_writes.IsDirty && state.Version == 0 && state.EntitySequenceNumber == 0)
                return null;
            return _serializer.Pack(state.UserState).ToArray();
        }

        public async Task<ForceMigrateOutcome> ForceMigrateToFloorAsync(string floorClientVersion, bool evenWithSubscribers = false)
        {
            if (_activeProviderBase is not { } mpb) return ForceMigrateOutcome.AlreadyAtFloor;
            if (Subscribers.Count > 0 && !evenWithSubscribers)
                return ForceMigrateOutcome.SkippedActiveSubscribers;

            var migrated = await mpb.ForceMigrateToFloorAsync(floorClientVersion);
            if (!migrated)
            {
                await FinishOwedWriteAsync();
                return ForceMigrateOutcome.AlreadyAtFloor;
            }
            var state = _persistentState.State;

            // The state changed outside any call: a new sequence number, so a session that knew the
            // old one sees a gap on its next reclaim and gets the new state instead of Continued.
            var sequence = ++state.EntitySequenceNumber;
            mpb.SeedEntitySequence(sequence);

            // Every live subscription was admitted against the old schema: its pin, config versions,
            // force-patch overlay and Breaking check all describe a branch the state has left. They
            // are dropped, and each client subscribes again through the full checks — one whose
            // code cannot run the new schema is refused there.
            var evicted = new List<(string PlayerId, ISessionManagerReference Session)>(_subscriberRefs.Count);
            foreach (var (playerId, session) in _subscriberRefs) evicted.Add((playerId, session));
            // Together, so that the lowest of their versions is the one remembered.
            RemoveSubscriberRecords(Subscribers.Keys.ToList());
            foreach (var (playerId, _) in evicted) DropSubscriber(playerId);
            ClearPinsWhenUnsubscribed();

            PersistRandomBytes();
            await WriteEntityStateAsync();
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
        /// Writes the state if the policy asks for it. Not async: most calls write nothing, and then no
        /// state machine is created.
        /// </summary>
        private ValueTask PersistIfNeeded(bool forcePersist)
        {
            if (!_writes.CallCompleted(_options.PersistencePolicy, ref forcePersist))
            {
                if (_options.PersistencePolicy.Mode != PersistenceMode.EveryCall)
                {
                    _logger.PersistenceDeferred(_entityId,
                        _writes.CallsSinceWrite, _options.PersistencePolicy.Mode.ToString());
                }
                return default;
            }

            return new ValueTask(PersistIfNeededImpl(forcePersist));
        }

        /// <summary>The only place that writes the state: every write is measured, and a failed one stays owed.</summary>
        private async Task WriteEntityStateAsync()
        {
            AdoptLazyMigration();
            _writes.Owe();
            using var __w = PersistenceWriteMeasurement.Start(typeof(TState).Name);
            await _persistentState.WriteStateAsync();
            _writes.Written();
        }

        private async Task PersistIfNeededImpl(bool forcePersist)
        {
            var calls = _writes.CallsSinceWrite;
            await WriteEntityStateAsync();
            if (forcePersist || _options.PersistencePolicy.Mode != PersistenceMode.EveryCall)
                _logger.PersistenceForced(_entityId, calls);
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
        private bool ShouldForcePatchForFanOut(ushort methodId, string serviceName)
        {
            bool byService = _forcePatch.AnyoneNeedsService(serviceName);
            if (!byService && !_forcePatch.AnyoneNeedsMethod(methodId)) return false;

            MetricEvents.Compat.ForcePatchApplied(
                TagsOf(methodId), byService ? "service" : "method");
            return true;
        }

        // Found per call, not once at activation: the subscribers change as players come and go.
        private ValueTask SupplyOwnerVersionIfMissingAsync(RpcCall call)
        {
            _versionTravels = true;
            return _activeProviderBase == null || !string.IsNullOrEmpty(call.CallerClientVersion)
                ? default
                : SupplyOwnerVersionAsync(_activeProviderBase);
        }

        // Whether the entities this call reaches run under its version too. A version found here with
        // no player present says nothing about them: each finds its own.
        private bool _versionTravels = true;

        private async ValueTask SupplyOwnerVersionAsync(MetaProviderBase<TState> provider)
        {
            // A Global entity runs under the server's version, whoever is subscribed.
            var version = provider.Scope == EntityScope.Global ? null : LowestSubscriberVersion();
            _versionTravels = version != null;
            if (version == null && provider.Scope != EntityScope.Global && Subscribers.Count == 0
                && _subscribersState.State.LastSubscriberVersion is { Length: > 0 } last && await CouldSubscribeAgainAsync(provider, last))
                version = last;
            provider.OwnerClientVersion = version ?? _configVersionResolver?.CurrentClientVersion;
        }

        // A build that could not open this entity any more has nothing to protect, and its configs may
        // be gone or not fit the state.
        private async ValueTask<bool> CouldSubscribeAgainAsync(MetaProviderBase<TState> provider, string clientVersion)
        {
            try
            {
                if (!provider.IsClientConfigCompatible(clientVersion, out _)) return false;
                provider.ComputeSchemaCapForClient(clientVersion);
                await provider.WarmConfigCachesAsync(clientVersion);
                return true;
            }
            // How providers say that there is no such config. Any other failure (a store out of reach)
            // fails the call: a migration done under the server's version could not be undone.
            catch (InvalidOperationException ex)
            {
                // Asked again on every such call.
                if (!_unresolvableVersionReported)
                    _logger.LogWarning(ex, "[EntityGrain] {EntityId} was last used by client version {ClientVersion}, whose config cannot be resolved: running under the server's version", _entityId, clientVersion);
                _unresolvableVersionReported = true;
                return false;
            }
        }

        private bool _unresolvableVersionReported;

        /// <summary>
        /// Running under the oldest client's branch is the only choice that cannot drive state past
        /// what one of several subscribers can read. Callers needing a different branch pass an
        /// explicit version to the server API.
        /// </summary>
        private string? LowestSubscriberVersion()
        {
            string? lowest = null;
            var lowestVersion = default(MetaConfigVersion);
            foreach (var subscriber in Subscribers.Values)
            {
                if (string.IsNullOrEmpty(subscriber.ClientVersion)) continue;
                var version = MetaConfigVersion.Parse(subscriber.ClientVersion);
                if (lowest != null && version >= lowestVersion) continue;
                (lowest, lowestVersion) = (subscriber.ClientVersion, version);
            }
            return lowest;
        }

        // ── Calls to other entities ──────────────────────────────────────

        private async Task<CrossEntityOperationInfo> HandleCrossEntityCallAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            var target = ResolveTarget(targetEntityId, methodId, out _)
                ?? throw UnresolvedTarget(targetEntityId, methodId);
            if (IsSelf(target, targetEntityId))
                return await _activeProviderBase!.HandleNestedCallAsync(targetEntityId, methodId, argsBytes.ToArray());

            var hop = NewHop(methodId, argsBytes, serverTimeTicks, changesTarget: true, OutgoingCallChain(targetEntityId, methodId));
            // The target does not broadcast to the client then, which applies this call with the answer
            // to its own.
            hop.IsCrossOptimistic = MetaContextAccessor.Current?.IsCrossOptimistic ?? false;
            CrossEntityCallReturn result;
            try
            {
                result = hop.CrossCallPath == null
                    ? await target.HandleCallFromEntityAsync(hop)
                    : await IdempotentGrainCall.RunAsync(() => target.HandleCallFromEntityAsync(hop), _options.UnansweredCrossCallTimeout,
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
            return HopResult(targetEntityId, methodId, result.EntitySequenceNumber, result.ResultBytes);
        }

        /// <summary>
        /// The target changes nothing and tells nobody, so there is no sequence number: 0 says so to the
        /// session and the client.
        /// </summary>
        private async Task<CrossEntityOperationInfo> HandleCrossEntityQueryAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            var target = ResolveTarget(targetEntityId, methodId, out _)
                ?? throw UnresolvedTarget(targetEntityId, methodId);
            if (IsSelf(target, targetEntityId))
                return await _activeProviderBase!.HandleNestedCallAsync(targetEntityId, methodId, argsBytes.ToArray());

            var hop = NewHop(methodId, argsBytes, serverTimeTicks, changesTarget: false, OutgoingCallChain(targetEntityId, methodId));
            var result = hop.CrossCallPath == null
                ? await target.HandleQueryFromEntityAsync(hop)
                : await IdempotentGrainCall.RunAsync(() => target.HandleQueryFromEntityAsync(hop), _options.UnansweredCrossCallTimeout,
                    ex => LogHopRetry(ex, targetEntityId, methodId));

            if (!result.Success)
                throw new InvalidOperationException($"Cross-entity query failed: {result.Error}");
            return HopResult(targetEntityId, methodId, 0, result.ResultBytes);
        }

        /// <summary>
        /// Completes when the call has been sent, so a caller that awaits it knows the call left this
        /// silo; the receiver is never waited for. An unknown target is logged and dropped.
        /// </summary>
        private Task HandleCrossEntityOneWayAsync(
            string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            if (ResolveTarget(targetEntityId, methodId, out var serviceName) is not { } target)
            {
                _logger.LogWarning("[EntityGrain] OneWay {Service}.{MethodId} dropped: cannot resolve grain for entity {EntityId}",
                    serviceName ?? "?", methodId, targetEntityId);
                return Task.CompletedTask;
            }

            // Not marked as CrossOptimistic, even inside such a call: the client does not predict this
            // one and nothing in the answer tells about it, so it needs the target's broadcast. No
            // chain: nobody waits, so there is no cycle.
            var dispatch = target.HandleCallFromEntityOneWayAsync(
                NewHop(methodId, argsBytes, serverTimeTicks, changesTarget: true, callChain: null));
            // The synchronous Notification caller drops this Task, so a failed send is logged here
            // or nowhere.
            return dispatch.IsCompletedSuccessfully
                ? dispatch
                : LogFailedOneWayDispatchAsync(dispatch, serviceName!, methodId, targetEntityId);
        }

        private IEntityGrainBase? ResolveTarget(string targetEntityId, ushort methodId, out string? serviceName)
        {
            serviceName = _serverSignature.GetMethodEntry(methodId)?.ServiceName;
            return serviceName == null ? null : _entityGrainResolver.GetEntityGrainByService(GrainFactory, serviceName, targetEntityId);
        }

        private InvalidOperationException UnresolvedTarget(string targetEntityId, ushort methodId)
            => new($"Cannot resolve entity grain for service {_serverSignature.GetMethodEntry(methodId)?.ServiceName ?? "?"}, method {methodId}, entity {targetEntityId}");

        // A call to itself (a gift to oneself, another service on the same state) runs right here: sent
        // through its reference, it would wait for the call that makes it.
        private bool IsSelf(IEntityGrainBase target, string targetEntityId)
            => targetEntityId == _entityId && _activeProviderBase != null && target is IEntityGrain<TState>;

        private RpcCall NewHop(ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks, bool changesTarget, string[]? callChain)
        {
            var caller = MetaContextAccessor.Current;
            return new RpcCall
            {
                ClientInstanceId = _running.ClientInstanceId,
                CallCounter = _running.CallCounter,
                CrossCallPath = NextCrossCallPath(changesTarget),
                MethodId = methodId,
                Payload = argsBytes,
                ServerTimeTicks = serverTimeTicks,
                // The target picks its config and schema by the same version. Left out without a client
                // behind the call (a timer, a background job): the target knows its own player's.
                CallerClientVersion = _versionTravels ? caller?.CallerClientVersion : null,
                CallerId = caller?.CallerId,
                TraceParent = MetaCallContext.Current?.Trace.ToTraceParent(),
                CallChain = callChain,
            };
        }

        private CrossEntityOperationInfo HopResult(string targetEntityId, ushort methodId, long sequence, ReadOnlyMemory<byte> resultBytes) => new()
        {
            EntityId = targetEntityId,
            EntitySequenceNumber = sequence,
            MethodId = methodId,
            ResultBytes = resultBytes,
            StateTypeId = _serverSignature.StateTypeIdOfMethod(methodId),
        };

        private void LogHopRetry(Exception ex, string targetEntityId, ushort methodId)
            => _logger.LogWarning(ex, "[EntityGrain] Hop {EntityId} → {TargetEntityId} (methodId={MethodId}) failed inside an idempotent call; sending it again",
                _entityId, targetEntityId, methodId);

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
            var incoming = _running.Chain;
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
            PersistRandomBytes();
            var calls = _writes.CallsSinceWrite;
            await WriteEntityStateAsync();
            _logger.PersistenceForced(_entityId, calls);
        }

        /// <summary>
        /// Copies a lazy migration's new schema version onto the persisted state: the migrated state
        /// is written with whatever Version sits next to it, and a stale one makes the next
        /// activation run [MetaInit] / migration again over already migrated data. Every write does
        /// it; a call does it before it decides whether to write. Returns true when a migration ran,
        /// so the caller persists it now.
        /// </summary>
        private bool AdoptLazyMigration()
        {
            if (_activeProviderBase is not { LazyMigrationCompleted: true } mpb) return false;
            _persistentState.State.Version = mpb.LazyMigrationNewVersion;
            mpb.LazyMigrationCompleted = false;
            _writes.Migrated();
            return true;
        }

        private void PersistRandomBytes()
        {
            var state = _persistentState.State;
            state.ServerRandomBytes = _provider.GetServerRandomBytes();
            state.OptimisticRandomBytes = _provider.GetOptimisticRandomBytes();
            var namedBytes = _provider.GetNamedRandomsBytes();
            state.NamedRandomsBytes = namedBytes.Length > 0 ? namedBytes : null;
        }

        // All subscribers on this silo share the same bytes: EntityBroadcast is [Immutable], so Orleans
        // does not copy it.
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
            var subscriberCount = _subscriberRefs.Count;

            _logger.DistributingBroadcasts(_entityId, operationSequence, 1, subscriberCount, excludePlayerId ?? "none");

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
                    bool subscriberNeedsPatch = patchAvailable
                        && _forcePatch.NeedsPatch(playerId, serviceName, methodId, patchedTriggers);
                    var opPayload = subscriberNeedsPatch ? patchPayload : replayPayload;
                    if (opPayload.IsEmpty) continue;

                    var broadcast = new EntityBroadcast
                    {
                        ExcludePlayerId = excludePlayerId,
                        OpBytes = opPayload,
                        MethodId = methodId
                    };
                    _logger.SendingBroadcast(playerId, _entityId, operationSequence, serviceName, methodName);
                    await sessionManager.ReceiveBroadcastAsync(_entityId, StateTypeName, broadcast, operationSequence);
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

            MetricEvents.Broadcast.Recorded(
                typeof(TState).Name, sentCount,
                replayLength: replayAvailable ? replayPayload.Length : 0, replaySent: replaySent,
                patchLength: patchAvailable ? patchPayload.Length : 0, patchSent: patchSent);
        }
    }
}
