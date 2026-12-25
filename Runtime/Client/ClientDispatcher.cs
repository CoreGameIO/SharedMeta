using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Reactive;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// One SuppressBroadcasts / ResumeBroadcasts pair of a generated Server, ServerPatch or
    /// ServerReplace call: the caller replays the reply locally, and nothing the server sent
    /// after that reply may be applied first.
    /// </summary>
    internal sealed class ReplayWindow
    {
        public ReplayWindow? Previous { get; init; }
        public bool Bound { get; set; }
    }

    /// <summary>
    /// Client-side dispatcher for managing entity subscriptions and broadcasts.
    /// Wraps IConnection to provide broadcast subscription pattern and frame-based processing.
    ///
    /// All shared state is protected by a single reentrant lock (_lock).
    /// Client-side traffic is low, so contention is negligible and simplicity wins.
    ///
    /// IMPORTANT: Callbacks (broadcast handlers, TCS completions, events) are always
    /// invoked OUTSIDE _lock to prevent deadlocks when handlers make reentrant calls
    /// (e.g., firing RPCs from a broadcast handler on a background thread).
    ///
    /// Two processing modes:
    /// - Frame-based (default): call ProcessPendingBroadcasts() once per frame from the game loop
    /// - Immediate: set ImmediateMode = true for console apps or tests
    /// </summary>
    public class ClientDispatcher : IClientDispatcher
    {
        private readonly IConnection _connection;
        private readonly object _lock = new();

        private readonly Dictionary<string, List<(string? StateTypeName, Action<SessionOp> Handler)>> _broadcastHandlers = new();
        private readonly EntityCopies _copies = new();
        // Installing snapshots and predicting the pending calls on them again is one step, and it can
        // wait for configs in the middle: two of them must not mix.
        private readonly SemaphoreSlim _installGate = new(1, 1);
        // Context of the thread the game runs on; null in a program without one.
        private readonly SynchronizationContext? _gameContext;

        // Client state-type name → id, from the signature in use. Rebuilt when the signature
        // object changes; read under _lock.
        private MetaClientSignature? _stateTypeIdsSignature;
        private Dictionary<string, ushort>? _stateTypeIds;

        // Names a call to the entity across sessions, together with its call counter. Restored from
        // OfflineWalHeader only while an unsettled WAL exists on disk.
        private Guid _clientInstanceId = Guid.NewGuid();

        internal Guid ClientInstanceId { get { lock (_lock) return _clientInstanceId; } }
        internal IMetaSerializer? Serializer { get; set; }
        internal OfflinePersistencePolicy Persistence { get; }
        internal OfflineJournal Journal { get; }

        // Persistent WAL & cold offline mode bookkeeping (all guarded by _lock unless noted).
        private bool _isColdOfflineMode;
        private long _minOfflineServerTimeTicks;

        // The game and the end of a drain can open and close the same subscription at once, and the
        // server keeps the result of the request that arrives last: a subscribe waits for these.
        private readonly Dictionary<EntityKey, Task> _drainUnsubscribes = new();
        // Why the last reconnect attempt ended for good; null while none did.
        private Exception? _reconnectFailure;
        // Ambient per-flow cancellation token for Server-barrier calls issued via generated API clients.
        private readonly AsyncLocal<CancellationToken> _callCancellation = new();

        private readonly PendingCalls _calls = new();

        private readonly SessionLifecycle _session = new();
        private readonly RecoveryTurn _turn = new();
        private long _lastAcknowledgedSequence;
        // 0.21.0: stamped from MetaClientOptions.ClientAppVersion at ConnectSessionAsync.
        // Reused on resume / restart so reconnects identify the same client version.
        private string? _clientAppVersion;

        // Ordering: all seq>0 SessionResponses drain through this dispatcher in sequence
        // order. It absorbs the reassembly logic, re-entrant handler detection, and
        // single-thread dispatch invariant that the client cares about.
        private readonly OrderedDispatcher _ordering;

        // Replay windows. A window opened on a call's flow binds to the first request that flow
        // sends; once that request's reply is delivered, delivery holds until the window closes —
        // the caller's continuation may run later (a posted SynchronizationContext callback) and
        // must replay before anything the server sequenced after its reply.
        private readonly AsyncLocal<ReplayWindow?> _window = new();
        private ReplayWindow? _heldBy;
        private bool IsHeld() => Volatile.Read(ref _heldBy) != null || Volatile.Read(ref _deliveryHolds) > 0;

        /// <summary>
        /// Stops delivery until released. What the server sends after it took a snapshot is not in it,
        /// and delivered before the snapshot is installed it would land on the copy that goes away.
        /// </summary>
        private sealed class DeliveryHold
        {
            private ClientDispatcher? _owner;

            public DeliveryHold(ClientDispatcher owner)
            {
                _owner = owner;
                Interlocked.Increment(ref owner._deliveryHolds);
            }

            public void Release()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner != null) Interlocked.Decrement(ref owner._deliveryHolds);
            }
        }

        private int _deliveryHolds;
        // Of the sessions being opened, until their snapshots are installed; no reload starts meanwhile.
        private readonly HashSet<DeliveryHold> _sessionHolds = new();
        // Of the reloads. Their snapshots may never come once the connection is lost.
        private readonly HashSet<DeliveryHold> _reloadHolds = new();

        // Highest acknowledgement actually sent (piggybacked on an RPC or sent on its own).
        private long _lastSentAck;
        private DateTime _lastAckSentAt = DateTime.UtcNow;
        private const long AckEveryPackets = 64;
        private static readonly TimeSpan AckIdleInterval = TimeSpan.FromSeconds(5);

        // Cancelled on Dispose / ResetForRestart so delayed retries of a dead session stop.
        private CancellationTokenSource _lifetime = new();

        // A Restart after a lost session has begun, and the game has not been told yet that it is done.
        private bool _startingOver;

        // The transport is trying to get back by itself. A disconnect now means that it gave up, and
        // the game is told Failed as well, for a permanent Reconnect button.
        private bool _wasReconnecting;

        // Server time synchronization
        // One number, not a pair: it is read by any thread while a transport thread updates it.
        private long _serverClockOffset;

        public event Action<ConnectionStatus, string?>? OnConnectionStatusChanged;
        public event Action<string>? OnSessionSuperseded;

        // What the game was told last.
        private ConnectionStatus? _lastStatus;

        private void RaiseStatus(ConnectionStatus status, string? detail)
        {
            lock (_lock) _lastStatus = status;
            NotifyEach(OnConnectionStatusChanged, h => h(status, detail), nameof(OnConnectionStatusChanged));
        }

        /// <summary>
        /// Calls every handler of an event of the game. They run between the steps of a recovery, often on
        /// the transport's thread: one that throws must not stop it, nor keep the others from hearing.
        /// </summary>
        internal static void NotifyEach<THandler>(THandler? handlers, Action<THandler> notify, string eventName) where THandler : Delegate
        {
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { notify((THandler)handler); }
                catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] {eventName} handler threw: {ex.Message}", ex); }
            }
        }

        public IConnection Connection => _connection;

        /// <summary>Current session ID.</summary>
        public Guid SessionId => _session.Id;

        /// <summary>Current client-side request ID counter (last sent).</summary>
        public long CurrentRequestId { get { lock (_lock) return _calls.LastRequestId; } }

        /// <summary>Last request ID that received a real entity response.</summary>
        public long LastCompletedRequestId { get { lock (_lock) return _calls.LastAnsweredRequestId; } }

        /// <summary>Last acknowledged sequence number.</summary>
        public long LastAcknowledgedSequence => _lastAcknowledgedSequence;

        /// <summary>
        /// Approximate current server time (UTC ticks).
        /// Local time plus the server's offset as of the last answer; plain local time before the first one.
        /// While offline, clamped to at least the highest persisted WAL timestamp so a device
        /// clock rewind freezes game time until the real clock catches up.
        /// </summary>
        public long ServerTimeTicks
        {
            get
            {
                var computed = DateTime.UtcNow.Ticks + Volatile.Read(ref _serverClockOffset);
                var floor = Volatile.Read(ref _minOfflineServerTimeTicks);
                return computed < floor ? floor : computed;
            }
        }

        // For saving: ServerTimeTicks minus the local time would be wrong while the floor holds it.
        internal long ServerClockOffset => Volatile.Read(ref _serverClockOffset);

        /// <summary>
        /// When true, every response is applied as soon as it arrives in order, on the thread
        /// that delivered it. When false (default), pure broadcasts wait for
        /// <see cref="ProcessPendingBroadcasts"/>; a reply to this client's own call is still
        /// delivered on arrival, together with the broadcasts sequenced before it, so awaiting a
        /// call never depends on the game loop.
        /// <para>
        /// Pending calls are then watched by a timer instead of <see cref="ProcessPendingBroadcasts"/>:
        /// <see cref="IConnectionHealthListener"/> and <see cref="IOfflineSyncListener"/> are called on
        /// a thread of the pool.
        /// </para>
        /// </summary>
        public bool ImmediateMode
        {
            get => _immediateMode;
            set
            {
                lock (_lock)
                {
                    _immediateMode = value;
                    if (value && !_disposed) _healthTimer ??= StartHealthTimer(new WeakReference<ClientDispatcher>(this));
                    else StopHealthTimerLocked();
                }
            }
        }

        private volatile bool _immediateMode;
        private Timer? _healthTimer;
        private int _checkingHealth;
        private const int HealthTimerIntervalMs = 250;

        // Holds no reference to the dispatcher: one that was forgotten without Dispose can be collected.
        private static Timer StartHealthTimer(WeakReference<ClientDispatcher> dispatcher)
            => new(_ => { if (dispatcher.TryGetTarget(out var d)) d.CheckConnectionHealth(); }, null, HealthTimerIntervalMs, HealthTimerIntervalMs);

        private void StopHealthTimerLocked()
        {
            _healthTimer?.Dispose();
            _healthTimer = null;
        }

        /// <summary>
        /// Optional listener for server-side stall notifications. Set by <c>MetaClient</c>
        /// from <c>MetaClientOptions.SessionHealth</c>; null = drop notifications silently.
        /// </summary>
        public ISessionHealthListener? SessionHealthListener { get; set; }

        /// <summary>
        /// Optional listener for client-side connection health (pending request timeouts).
        /// Set by <c>MetaClient</c> from <c>MetaClientOptions.ConnectionHealth</c>.
        /// </summary>
        public IConnectionHealthListener? ConnectionHealthListener { get; set; }

        /// <summary>
        /// Timeout thresholds for client-side connection health monitoring.
        /// </summary>
        public ConnectionHealthOptions ConnectionHealthOptions { get; set; } = new();

        private ConnectionHealthStatus _lastHealthStatus = ConnectionHealthStatus.Healthy;
        private OfflineSyncState _lastOfflineSyncState;
        private DateTime _lastRetryTime;
        // Ends the probes; null while the client does not wait for the network.
        private CancellationTokenSource? _networkWait;
        private volatile bool _disposed;

        /// <summary>
        /// Opt-in offline queue configuration. Null preserves standard online-only behavior.
        /// </summary>
        public OfflineQueueOptions? OfflineOptions { get; set; }

        // Whether the server lets the game be played offline. Told with every new session; before the
        // first one only saved files can be played from, and they exist only where it was allowed.
        private volatile bool _offlineAllowed = true;
        // How old a call may be to run at its own time on the server; 0 = MaxClientTimeSkew applies.
        private long _offlineReplayWindowTicks;

        private bool HoldsUnsentCalls => _offlineAllowed && OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true };

        private bool PlaysFromSavedCopies => _offlineAllowed && _isColdOfflineMode;

        /// <summary>
        /// True when transport reconnect retries were exhausted while offline queue mode is enabled
        /// and the dispatcher is sleeping/probing in <see cref="ConnectionStatus.WaitingForNetwork"/>.
        /// </summary>
        public bool IsWaitingForNetwork { get { lock (_lock) return _networkWait != null; } }

        /// <summary>
        /// Scopes a <see cref="CancellationToken"/> to RPC calls issued on the current async flow.
        /// Unsent calls cancelled via this token are removed from the queue without being sent.
        /// </summary>
        public IDisposable WithCallCancellation(CancellationToken cancellationToken)
        {
            var previous = _callCancellation.Value;
            _callCancellation.Value = cancellationToken;
            return new CallCancellationScope(this, previous);
        }

        /// <summary>
        /// Optional diagnostics log for request lifecycle tracing. When set, all send/receive/resend/stall
        /// events are logged via this delegate. Typically writes to a file for post-mortem analysis.
        /// </summary>
        public Action<string>? DiagnosticsLog { get; set; }

        private void LogDiag(string msg)
        {
            var log = DiagnosticsLog;
            if (log == null) return;
            var ts = DateTime.UtcNow.ToString("HH:mm:ss.fff");
            log($"[{ts}] {msg}");
        }

        /// <summary>
        /// Next expected broadcast sequence number.
        /// </summary>
        public long NextExpectedSequence => _ordering.Head;

        /// <summary>
        /// True if there's a gap in received broadcasts.
        /// </summary>
        public bool HasSequenceGap => _ordering.HasGap;

        /// <summary>Told how long each pure broadcast waited before it was applied, in ms.</summary>
        internal Action<double>? BroadcastQueueDelayObserver
        {
            get => _broadcastQueueDelayObserver;
            set
            {
                _broadcastQueueDelayObserver = value;
#if !SHAREDMETA_CLIENT_TELEMETRY
                // Without the client meter nobody else listens: no hook, no per-broadcast call.
                _ordering.BroadcastQueueDelay = value;
#endif
            }
        }

        private Action<double>? _broadcastQueueDelayObserver;

        public ClientDispatcher(IConnection connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _gameContext = SynchronizationContext.Current;
            _ordering = new OrderedDispatcher(response => DispatchResponseOps(response, ofSession: null));
            Persistence = new OfflinePersistencePolicy(() => OfflineOptions);
            Journal = new OfflineJournal(_lock, () => OfflineOptions, () => _offlineAllowed, () => PlayerId, CurrentWalHeaderLocked);
#if SHAREDMETA_CLIENT_TELEMETRY
            _ordering.BroadcastQueueDelay = ms =>
            {
                if (SharedMeta.Client.Telemetry.SharedMetaClientMeters.BroadcastQueueDelay.Enabled)
                    SharedMeta.Client.Telemetry.SharedMetaClientMeters.BroadcastQueueDelay.Record(ms);
                _broadcastQueueDelayObserver?.Invoke(ms);
            };
#endif
            _connection.OnBatch += HandleBatch;
            _connection.OnNotice += HandleNotice;
            _connection.OnDisconnected += HandleDisconnected;
            _connection.OnSessionTerminated += HandleSessionTerminated;
            _connection.OnRequireSessionReconnect += HandleRequireSessionReconnect;
            _connection.OnReconnecting += HandleReconnecting;
            _connection.OnReconnected += HandleTransportReconnected;

            // Default to frame-based mode: pure broadcasts queue until ProcessPendingBroadcasts() is
            // called; replies to this client's calls are delivered on arrival.
            ImmediateMode = false;
        }

        // State types cross the wire as ids: this client's on the way out, the server's on the way
        // in (translated through the annotation). Inside the client they stay names.

        /// <summary>Client state-type id for a name; throws when this build doesn't declare it.</summary>
        private ushort ClientStateTypeId(string stateTypeName)
        {
            var signature = ClientSignature ?? ClientSignatureDefault.Value
                ?? throw new InvalidOperationException(
                    "No client signature: state types are sent as signature ids. Register services (RegisterAllServices) or set MetaClientOptions.ClientSignature.");
            lock (_lock)
            {
                if (!ReferenceEquals(_stateTypeIdsSignature, signature) || _stateTypeIds == null)
                {
                    _stateTypeIds = new Dictionary<string, ushort>(signature.KnownStateTypes.Count);
                    for (int i = 0; i < signature.KnownStateTypes.Count; i++)
                        _stateTypeIds[signature.KnownStateTypes[i]] = (ushort)i;
                    _stateTypeIdsSignature = signature;
                }
                if (_stateTypeIds.TryGetValue(stateTypeName, out var id)) return id;
            }
            throw new InvalidOperationException(
                $"State type '{stateTypeName}' is not in the client signature — no [MetaService] of this build is bound to it.");
        }

        /// <summary>
        /// State-type name for an id the server sent, or null when this client has no such state
        /// type (a newer server) or no annotation to translate with.
        /// </summary>
        private string? StateTypeNameFromServer(ushort serverStateTypeId)
        {
            var map = Annotated?.ServerToClientStateTypes;
            if (map == null || serverStateTypeId >= map.Length) return null;
            var clientId = map[serverStateTypeId];
            var known = (ClientSignature ?? ClientSignatureDefault.Value)?.KnownStateTypes;
            return known != null && clientId < known.Count ? known[clientId] : null;
        }

        /// <summary>
        /// The subscription an op with this server state-type id belongs to. When the id can't be
        /// translated, falls back to the only state type subscribed under the entityId; with none
        /// or several it returns null and the op does not move any sequence — the next Resume
        /// then claims low and gets a snapshot, never a wrong Continued.
        /// </summary>
        private string? ResolveOpStateTypeLocked(string entityId, ushort serverStateTypeId)
        {
            return StateTypeNameFromServer(serverStateTypeId) ?? _copies.OnlyOpenTypeOf(entityId);
        }

        public async Task<ConnectResponse> SubscribeAsync(string entityId, string? stateTypeName = null)
        {
            var (response, _) = await SubscribeWithRebuildAsync(entityId, stateTypeName);
            return response;
        }

        /// <summary>
        /// Subscribe, with the pending calls to predict on the returned state before the game sees it.
        /// </summary>
        internal async Task<(ConnectResponse Response, PredictionRebuild? Rebuild)>
            SubscribeWithRebuildAsync(string entityId, string? stateTypeName = null)
        {
            if (string.IsNullOrEmpty(entityId))
                throw new ArgumentNullException(nameof(entityId));

            var normalizedStateType = stateTypeName ?? "";
            bool useOfflineCheckpoint;
            lock (_lock) { useOfflineCheckpoint = !IsSessionConnected && PlaysFromSavedCopies; }

            if (useOfflineCheckpoint)
            {
                if (Journal.Storage is not { } storage)
                    throw new InvalidOperationException($"Cannot subscribe to '{entityId}' while offline: no offline storage is available.");

                var cp = storage.LoadCheckpoint(PlayerId!, entityId, normalizedStateType);

                string? unusableReason = null;
                if (cp == null)
                {
                    unusableReason = $"No offline checkpoint available for entity '{entityId}' ({normalizedStateType}).";
                }
                else
                {
                    var build = BuildOf(_clientAppVersion);
                    if (!build.Made(cp))
                    {
                        unusableReason =
                            $"Offline checkpoint for entity '{entityId}' ({normalizedStateType}) was created by a different client build " +
                            $"(version='{cp.ClientAppVersion}', hash=0x{cp.ClientSignatureHash:X16}; current {build}) " +
                            "and cannot be loaded offline.";
                    }
                }

                var key = new EntityKey(entityId, normalizedStateType);
                PredictionRebuild? rebuild = null;
                bool stillOffline;
                lock (_lock)
                {
                    // The checkpoint was read outside the lock. A reconnect that committed its
                    // session meanwhile has already collected the entities to resubscribe without
                    // this one; registering it as offline now would leave it on the checkpoint with
                    // no server subscription. Such an entity takes the network path below instead.
                    stillOffline = !IsSessionConnected && PlaysFromSavedCopies;
                    if (stillOffline && unusableReason == null)
                    {
                        if (_session.Owed != null) _session.OweAlso(key);
                        rebuild = PrepareColdRebuildLocked(key, cp!);
                    }
                }

                if (stillOffline)
                {
                    if (unusableReason != null)
                        throw new InvalidOperationException(unusableReason);

                    var offlineResponse = new ConnectResponse
                    {
                        StateBytes = cp!.StateBytes,
                        CurrentSequenceNumber = cp.EntitySequenceNumber,
                        OptimisticRandomBytes = cp.OptimisticRandomBytes,
                        NamedRandomsBytes = cp.NamedRandomsBytes,
                        ConfigVersions = cp.ConfigVersions,
                    };
                    return (offlineResponse, rebuild);
                }
            }

            var openingKey = new EntityKey(entityId, normalizedStateType);
            await BeginOpeningSubscriptionAsync(openingKey);
            lock (_lock) _calls.BeginSnapshot();
            try
            {
                return await SubscribeOverNetworkAsync(openingKey);
            }
            finally
            {
                lock (_lock)
                {
                    _calls.EndSnapshot();
                    _copies.EndOpening(openingKey);
                }
                EnsureReloadLoop();
            }
        }

        private async Task BeginOpeningSubscriptionAsync(EntityKey key)
        {
            while (true)
            {
                Task? unsubscribe;
                lock (_lock)
                {
                    if (!_drainUnsubscribes.TryGetValue(key, out unsubscribe))
                    {
                        _copies.BeginOpening(key);
                        return;
                    }
                }
                await unsubscribe;
            }
        }

        private async Task<(ConnectResponse Response, PredictionRebuild? Rebuild)>
            SubscribeOverNetworkAsync(EntityKey key)
        {
            SnapshotRequest asked;
            lock (_lock) asked = _copies.AskForSnapshots();
            var result = await _connection.SubscribeAsync(key.EntityId, ClientStateTypeId(key.StateTypeName));

            if (!result.Success)
            {
                // 0.22.0+: structured rejection (Breaking schema gate, RejectedMethods, …)
                // surfaces as IncompatibleFeatureException with the full FeatureRequirement
                // so game UI can render a "feature requires app update" non-blocking notification
                // instead of a generic error dialog. Generic transport / business errors keep
                // the legacy InvalidOperationException for backward-compat with existing catch
                // blocks in user code.
                if (result.FeatureRequirement != null)
                    throw new IncompatibleFeatureException(result.FeatureRequirement);
                throw new InvalidOperationException($"Failed to subscribe to entity '{key.EntityId}': {result.Error}");
            }

            var snapshot = RefreshedBy(key, result);
            PredictionRebuild? rebuild = null;
            lock (_lock)
            {
                var missedNewer = _copies.MissedNewer(snapshot, asked);
                InstallLocked(snapshot, asked);
                _copies.MarkOpen(key);
                if (missedNewer) _copies.RequestReload(key, withLinked: false);
                if (!_calls.HasCallsTo(key)) _copies.EndDraining(key);
                // Calls saved for an entity the game opens only now, or made before it was closed.
                if (SupportsIdempotentCalls)
                    rebuild = PrepareRebuildLocked(new[] { ReplacedBy(snapshot, result.LastDispatchedRequestId, _calls.LastEnqueueSeq) });
            }

            Journal.SettleUpTo(key.EntityId, key.StateTypeName, result.AppliedCallCounter);
            TrySaveServerSnapshotCheckpoint(snapshot);

            var response = new ConnectResponse
            {
                StateBytes = result.StateBytes,
                CurrentSequenceNumber = result.EntitySequenceNumber,
                OptimisticRandomBytes = result.OptimisticRandomBytes,
                NamedRandomsBytes = result.NamedRandomsBytes,
                ConfigVersions = result.ConfigVersions,
                AugmentedCapabilities = result.AugmentedCapabilities,
            };
            return (response, rebuild);
        }

        public async Task UnsubscribeAsync(string entityId, string stateTypeName)
        {
            if (string.IsNullOrEmpty(entityId))
                throw new ArgumentNullException(nameof(entityId));

            // Local bookkeeping first: once the call is issued the subscription is gone as far as
            // this client is concerned, and a Resume racing it must not claim it back.
            lock (_lock)
            {
                var key = new EntityKey(entityId, stateTypeName ?? "");
                // Its saved calls are still being sent, and the server refuses calls to an entity
                // without a subscription: the drain ends this one after them.
                var draining = _copies.Draining.Contains(key) && _calls.HasCallsTo(key);
                _copies.Forget(key);
                if (draining)
                {
                    _copies.BeginDraining(key);
                    return;
                }
            }
            // Broadcast handlers are not touched: each adapter owns and disposes its own, and a
            // sibling state type on the same entityId keeps receiving.

            // A send that fails still unsubscribes in effect: a dropped transport already removed the
            // server-side subscription, and the next Resume no longer claims it.
            try
            {
                if (!await _connection.UnsubscribeAsync(entityId, ClientStateTypeId(stateTypeName ?? "")))
                    MetaLog.Warning($"[ClientDispatcher] Server did not confirm unsubscribe from {entityId} ({stateTypeName})");
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[ClientDispatcher] Unsubscribe from {entityId} ({stateTypeName}) not sent: {ex.Message}");
            }
        }

        public Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName = null, SharedMeta.Core.Network.RpcCallFlags flags = SharedMeta.Core.Network.RpcCallFlags.None)
            => SendAsync(entityId, call, stateTypeName, flags, CancellationToken.None);

        public Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName, SharedMeta.Core.Network.RpcCallFlags flags, CancellationToken cancellationToken)
            => SendAsync(entityId, call, stateTypeName, flags, crossCalls: null, cancellationToken);

        public Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName, SharedMeta.Core.Network.RpcCallFlags flags, IReadOnlyList<CrossEntityLocalResult> crossCalls)
            => SendAsync(entityId, call, stateTypeName, flags, crossCalls, CancellationToken.None);

        private Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName, SharedMeta.Core.Network.RpcCallFlags flags,
            IReadOnlyList<CrossEntityLocalResult>? crossCalls, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(entityId))
                throw new ArgumentNullException(nameof(entityId));
            if (call == null)
                throw new ArgumentNullException(nameof(call));

            var isOptimistic = (flags & SharedMeta.Core.Network.RpcCallFlags.Optimistic) != 0;

            // Optimistic calls already executed locally before SendAsync was invoked; cancelling
            // them here would orphan the local prediction and silently desync client and server.
            if (isOptimistic)
            {
                cancellationToken = CancellationToken.None;
            }
            else
            {
                if (!cancellationToken.CanBeCanceled)
                    cancellationToken = _callCancellation.Value;
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled<SessionOp>(cancellationToken);
            }

            var normalizedStateType = stateTypeName ?? "";
            var idempotent = (flags & SharedMeta.Core.Network.RpcCallFlags.Idempotent) != 0;
            var offline = OfflineOptions;
            var canSave = Journal.Storage != null;
            var pending = new PendingRequest
            {
                IsOptimistic = isOptimistic,
                EntityId = entityId,
                StateTypeName = normalizedStateType,
                StateTypeId = ClientStateTypeId(normalizedStateType),
                MethodId = call.MethodId,
                Payload = call.Payload,
                IsCrossOptimistic = call.IsCrossOptimistic,
                CrossCalls = crossCalls,
                ServerTimeTicks = call.ServerTimeTicks,
                Debug = call.Debug,
                // Read synchronously: the generated API client set the call context on
                // this flow just before handing the call over.
                TraceParent = SupportsTraceContext ? SharedMeta.Core.Diagnostics.MetaCallScope.CurrentTraceParent() : null,
            };

            var journaled = canSave && isOptimistic && idempotent
                && (!call.IsCrossOptimistic || crossCalls != null)
                && Persistence.KeepsCallsOf(normalizedStateType, crossCalls);
            int? fullAt = null;
            Exception? refusal = null;
            var turn = SendTurn.WithNextSession;
            if (journaled)
            {
                var saved = Journal.Append(() =>
                {
                    refusal = EnqueueLocked(pending, idempotent, offline, out fullAt);
                    if (refusal != null || pending.CallCounter == 0) return null;
                    pending.IsBeingWritten = true;
                    return ToWalEntryLocked(pending);
                });
                lock (_lock)
                {
                    pending.IsJournaled = saved;
                    pending.IsBeingWritten = false;
                    if (refusal == null) turn = TakeTurnLocked(pending);
                }
            }
            else
                lock (_lock)
                {
                    refusal = EnqueueLocked(pending, idempotent, offline, out fullAt);
                    if (refusal == null) turn = TakeTurnLocked(pending);
                }

            if (canSave && !IsSessionConnected && isOptimistic && pending.CallCounter == 0
                && pending.Entities.Any(e => Persistence.KeepsCheckpointsOf(e.StateTypeName)))
                MetaLog.Warning(
                    $"[ClientDispatcher] Unjournaled local mutation (methodId={call.MethodId}, entity='{entityId}') " +
                    "executed while offline with persistent storage enabled. " +
                    (idempotent
                        ? "The server this client last talked to does not support idempotent calls"
                        : "Mark the method [MetaMethod(Idempotent = true)] to persist across restarts") +
                    "; local checkpointing of the entities it changed is paused until it settles.");

            if (fullAt is { } queued)
            {
                var limit = offline!.MaxQueuedCalls;
                NotifySyncListener(l => l.OnQueueLimitReached(queued, limit));
            }
            if (refusal != null) return Task.FromException<SessionOp>(refusal);

            if (cancellationToken.CanBeCanceled)
            {
                pending.CancellationRegistration = cancellationToken.Register(
                    () => CancelPendingIfUnsent(pending, cancellationToken));
                if (pending.Tcs.Task.IsCompleted)
                    pending.CancellationRegistration.Dispose();
            }

            if (turn == SendTurn.Now)
                _ = SendRequestAsync(pending);
            else
                LogDiag($"{(turn == SendTurn.BehindOthers ? "QUEUED_BEHIND" : "QUEUED_OFFLINE")} reqId={pending.RequestId} methodId={pending.MethodId} entity={pending.EntityId}");

            return pending.Tcs.Task;
        }

        private enum SendTurn
        {
            Now,
            BehindOthers,
            WithNextSession,
        }

        /// <param name="fullAt">The queue length that reached <see cref="OfflineQueueOptions.MaxQueuedCalls"/>; null below it.</param>
        /// <returns>Why the call is refused; null when it is in the queue.</returns>
        private Exception? EnqueueLocked(PendingRequest pending, bool idempotent, OfflineQueueOptions? offline, out int? fullAt)
        {
            fullAt = null;
            // Whoever ended the client has failed the queued calls already; nobody would settle this one.
            if (_disposed) return new ObjectDisposedException(nameof(ClientDispatcher));
            if (_session.IsTakenOver) return new InvalidOperationException("The session was terminated; restart it first.");
            if (offline is { MaxQueuedCalls: > 0 })
            {
                var queued = _calls.Count;
                if (queued >= offline.MaxQueuedCalls) fullAt = queued;
                // Never an Optimistic call: its body already changed the local state.
                if (fullAt != null && offline.RejectWhenQueueFull && !pending.IsOptimistic)
                    return new OfflineQueueFullException(queued, offline.MaxQueuedCalls);
            }

            // The window opened by this call's flow belongs to its first request; anything
            // else sent from that flow later (a UI handler run during the replay) is not it.
            var window = _window.Value;
            if (window != null && !window.Bound)
            {
                window.Bound = true;
                pending.Window = window;
            }
            _calls.Enqueue(pending, withCounter: idempotent && SupportsIdempotentCalls);

            if (pending.IsOptimistic && pending.CallCounter > 0)
            {
                NoteInCopiesLocked(pending);
                if (NewCallsWaitForSessionLocked() && pending.ServerTimeTicks > Volatile.Read(ref _minOfflineServerTimeTicks))
                    Volatile.Write(ref _minOfflineServerTimeTicks, pending.ServerTimeTicks);
            }

            return null;
        }

        private bool NewCallsWaitForSessionLocked()
            => (HoldsUnsentCalls || PlaysFromSavedCopies)
                && (!IsSessionConnected || !_connection.IsConnected);

        private SendTurn TakeTurnLocked(PendingRequest pending)
        {
            // The session was lost or ended while the entry was being written, or a queue has the call.
            if (!_calls.CanSend(pending)) return SendTurn.WithNextSession;
            if (NewCallsWaitForSessionLocked()) return SendTurn.WithNextSession;
            return _calls.QueueBehindOthers(pending) ? SendTurn.BehindOthers : SendTurn.Now;
        }

        private OfflineWalEntry ToWalEntryLocked(PendingRequest pending) => new()
        {
            CallCounter = pending.CallCounter,
            EntityId = pending.EntityId,
            StateTypeName = pending.StateTypeName,
            StateTypeId = pending.StateTypeId,
            MethodId = pending.MethodId,
            Payload = pending.Payload.ToArray(),
            ServerTimeTicks = pending.ServerTimeTicks,
            TraceParent = pending.TraceParent,
            CreatedAtUtcTicks = DateTime.UtcNow.Ticks,
            ClientInstanceId = _clientInstanceId,
            IsCrossOptimistic = pending.IsCrossOptimistic,
            CrossCalls = ToWalCrossCalls(pending.CrossCalls),
        };

        private static PendingRequest FromWalEntry(OfflineWalEntry entry) => new()
        {
            EntityId = entry.EntityId,
            StateTypeName = entry.StateTypeName,
            StateTypeId = entry.StateTypeId,
            MethodId = entry.MethodId,
            Payload = entry.Payload,
            IsCrossOptimistic = entry.IsCrossOptimistic,
            CrossCalls = FromWalCrossCalls(entry.CrossCalls),
            ServerTimeTicks = entry.ServerTimeTicks,
            TraceParent = entry.TraceParent,
            IsOptimistic = true,
            CallCounter = entry.CallCounter,
            IsJournaled = true,
        };

        private void CancelPendingIfUnsent(PendingRequest pending, CancellationToken ct)
        {
            long requestId;
            lock (_lock)
            {
                if (pending.IsOptimistic || pending.SentInSession) return;
                requestId = pending.RequestId;
                if (!_calls.TryWithdraw(new[] { pending }) && !_calls.TryWithdrawHeld(pending)) return;
            }
            pending.CancellationRegistration.Dispose();
            LogDiag($"CANCELLED_UNSENT reqId={requestId} methodId={pending.MethodId}");
            pending.Tcs.TrySetCanceled(ct);
        }

        public IDisposable OnBroadcast(string entityId, Action<SessionOp> handler, string? stateTypeName = null)
        {
            if (string.IsNullOrEmpty(entityId))
                throw new ArgumentNullException(nameof(entityId));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            lock (_lock)
            {
                if (!_broadcastHandlers.TryGetValue(entityId, out var handlers))
                {
                    handlers = new List<(string?, Action<SessionOp>)>();
                    _broadcastHandlers[entityId] = handlers;
                }
                handlers.Add((stateTypeName, handler));
            }

            return new BroadcastSubscription(this, entityId, handler);
        }

        public Task<List<RpcCall>?> GetMissingBroadcastsAsync(string entityId, long fromSequence)
        {
            // Gap recovery is now handled by session reconnect with lastAcknowledgedSequence
            // This method is kept for API compatibility but returns null
            return Task.FromResult<List<RpcCall>?>(null);
        }

        public bool IsSubscribed(string entityId)
        {
            lock (_lock)
            {
                return IsSubscribedLocked(entityId);
            }
        }

        private bool IsSubscribedLocked(string entityId)
        {
            return _copies.Open.Any(k => k.EntityId == entityId);
        }

        /// <summary>
        /// Player ID for this session. Must be set before calling ConnectSessionAsync.
        /// </summary>
        public string? PlayerId { get; set; }

        /// <inheritdoc />
        public MetaClientSignature? ClientSignature { get; set; }

        /// <summary>
        /// 0.24.0+ When true, skip the auto-default fallback and connect with Hash=0 (legacy
        /// opt-out). Set by <c>MetaClient</c> from <c>MetaClientOptions.DisableClientSignatureNegotiation</c>.
        /// </summary>
        public bool DisableClientSignatureNegotiation { get; set; }

        /// <inheritdoc />
        public ClientSignatureAnnotated? Annotated { get; private set; }

        /// <summary>
        /// Deep desync verdict for the live session. Generated clients read it once at the top of
        /// each call, so a change here only affects calls that start afterwards — and those are
        /// exactly the calls the server will also have hashed.
        /// </summary>
        public bool DeepDesyncActive { get; private set; }

        /// <inheritdoc />
        public bool SupportsTraceContext { get; private set; }

        /// <summary>
        /// Permissions the server reported for this player, or null while unknown (no store wired,
        /// or not connected yet). Generated gates read it per call, so a push that replaces it takes
        /// effect on the next call rather than needing a reconnect.
        /// </summary>
        public PlayerPermissions? Permissions { get; private set; }

        /// <summary>
        /// Replaces the session's permission set. Ignores an update older than the current one, so two
        /// pushes racing cannot leave the older set in place.
        /// </summary>
        public void ApplyPermissions(PlayerPermissions? permissions)
        {
            if (permissions == null) return;
            lock (_lock)
            {
                // Without a session the known set is that of an earlier one, whose numbers do not
                // compare with those of the one being opened.
                if ((IsSessionConnected || _permissionsPushed) && permissions.Generation < Permissions?.Generation) return;
                Permissions = permissions;
                _permissionsPushed = true;
            }
            NotifyEach(PermissionsChanged, h => h(permissions), nameof(PermissionsChanged));
        }

        // Whether the known set was pushed since the session last began to open.
        private bool _permissionsPushed;

        /// <summary>
        /// Raised when the server pushed a new permission set, or a reconnect brought one with other
        /// permissions — the signal to refresh gated UI.
        /// </summary>
        public event Action<PlayerPermissions>? PermissionsChanged;

        /// <summary>
        /// Takes the set of the connect answer, which is authoritative for the session it opens: its
        /// generation can be lower (another silo, restored state). Only a push received since the session
        /// was asked for can be newer than the answer.
        /// </summary>
        /// <returns>Whether the player's permissions are others than before.</returns>
        private bool TakePermissionsLocked(PlayerPermissions? answered)
        {
            var current = Permissions;
            if (_permissionsPushed && current?.Generation > answered?.Generation) return false;
            Permissions = answered;
            return current != null && answered != null
                && !new HashSet<string>(current.Names ?? Array.Empty<string>()).SetEquals(answered.Names ?? Array.Empty<string>());
        }

        public void ApplyDeepDesyncVerdict(bool active)
        {
            if (DeepDesyncActive == active) return;

            DeepDesyncActive = active;
            MetaLog.Info(active
                ? $"[ClientDispatcher] Deep desync analysis switched ON — {SharedMeta.Core.Diagnostics.DeepDesyncCapabilities.DescribeCoverage()}"
                : "[ClientDispatcher] Deep desync analysis switched OFF — no patch tracking on this client");
        }

        /// <summary>
        /// 0.24.0+ Game-level recovery decision callback (see <see cref="IMetaSessionRecoveryHandler"/>).
        /// Set by <c>MetaClient</c> from <c>MetaClientOptions.SessionRecoveryHandler</c>;
        /// defaults to <see cref="DefaultSessionRecoveryHandler"/> when the host doesn't override.
        /// Invoked when the server returns
        /// <see cref="SessionConnectFailureReason.SessionUnknown"/> on a Resume attempt.
        /// </summary>
        public IMetaSessionRecoveryHandler? SessionRecoveryHandler { get; set; }

        private PendingOnSessionLost _pendingOnSessionLost = PendingOnSessionLost.Fail;
        private bool _pendingOnSessionLostExplicitlySet;

        /// <summary>What happens to pending calls when the session is lost. Set by <see cref="MetaClient"/>.</summary>
        public PendingOnSessionLost PendingOnSessionLost
        {
            get => _pendingOnSessionLost;
            set
            {
                _pendingOnSessionLost = value;
                _pendingOnSessionLostExplicitlySet = true;
            }
        }

        private bool EffectiveResendIdempotent =>
            _pendingOnSessionLost == PendingOnSessionLost.ResendIdempotent
            || (HoldsUnsentCalls && !_pendingOnSessionLostExplicitlySet);

        /// <summary>
        /// The server keys idempotent calls for this session (and reports the applied request id
        /// with its snapshots). Without it no key is sent and nothing is re-predicted.
        /// </summary>
        public bool SupportsIdempotentCalls { get; private set; }

        /// <summary>
        /// Re-runs a pending Optimistic call (entityId, state type, method id, wire args, server time,
        /// the cross-entity calls of a CrossOptimistic one) on the entity's current state; false when
        /// nothing owns the method. Set by <see cref="MetaClient"/>.
        /// </summary>
        public Func<string, string, ushort, ReadOnlyMemory<byte>, long, ICrossCallReplay?, bool>? RepredictHandler { get; set; }

        /// <summary>
        /// True if session has been established with server.
        /// </summary>
        public bool IsSessionConnected => _session.IsConnected;

        public Task<SessionConnectResult> ConnectSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion = null, SessionConnectMode? mode = null)
            => ConnectSessionAsync(sessionId, lastAcknowledgedSequence, clientAppVersion, mode, CancellationToken.None);

        internal async Task<SessionConnectResult> ConnectSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion, SessionConnectMode? mode, CancellationToken cancellationToken)
        {
            var hold = new DeliveryHold(this);
            lock (_lock)
            {
                _calls.BeginSnapshot();
                _sessionHolds.Add(hold);
                foreach (var reload in _reloadHolds) reload.Release();
            }
            try
            {
                return await OpenSessionAsync(sessionId, lastAcknowledgedSequence, clientAppVersion, mode, hold, cancellationToken);
            }
            finally
            {
                lock (_lock) _calls.EndSnapshot();
                EndSessionHold(hold);
            }
        }

        private void EndSessionHold(DeliveryHold hold)
        {
            lock (_lock)
                if (!_sessionHolds.Remove(hold)) return;
            hold.Release();
            Drain();
            EnsureReloadLoop();
        }

        /// <param name="hold">Taken before the server is asked, ended here once the session's snapshots are installed.</param>
        private async Task<SessionConnectResult> OpenSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion, SessionConnectMode? mode, DeliveryHold hold, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(PlayerId))
                throw new InvalidOperationException("PlayerId must be set before connecting session");

            cancellationToken.ThrowIfCancellationRequested();

            var effectiveMode = mode ?? (sessionId != Guid.Empty ? SessionConnectMode.Resume : SessionConnectMode.StartNew);
            SessionLifecycle.Opening opening;
            long turn;
            lock (_lock)
            {
                if (_turn.IsRevoked) throw new InvalidOperationException(SessionLifecycle.TakenOverMeanwhile);
                turn = _turn.Current;
                _permissionsPushed = false;
                opening = _session.BeginOpening(sessionId, isNew: effectiveMode == SessionConnectMode.StartNew, _connection.ConnectionId);
                _lastAcknowledgedSequence = lastAcknowledgedSequence;
                _clientAppVersion = clientAppVersion;
            }

            // 0.24.0+ Auto-default: when the consumer didn't pin a signature, fall back to the one
            // the generator published into MetaClientSignature.Default (from RegisterAllServices /
            // module initializer). Resolved here at connect time — not in the ctor — so it tolerates
            // the publish running after MetaClient construction. Idempotent across reconnects.
            if (ClientSignature == null && !DisableClientSignatureNegotiation)
                ClientSignature = ClientSignatureDefault.Value;

            // 0.22.0: phase-1 of the compatibility handshake. Transmit the generated
            // ClientSignature.SignatureHash when negotiation is enabled (consumer assigned
            // ClientSignature); otherwise pass 0 so the server treats us as legacy/opt-out.
            var signatureHash = ClientSignature?.SignatureHash ?? 0UL;

            // Claims from the locally-tracked subscriptions, only on Resume — StartNew discards the
            // prior session. Each claims its own grain's sequence; zero (nothing seen yet) makes
            // the grain ship a Refreshed snapshot, the correct fallback.
            List<SubscriptionClaim>? claims = null;
            SnapshotRequest asked;
            lock (_lock)
            {
                asked = _copies.AskForSnapshots();
                if (effectiveMode == SessionConnectMode.Resume)
                    claims = _copies.Claims().Select(claim => new SubscriptionClaim
                    {
                        EntityId = claim.Key.EntityId,
                        StateTypeId = ClientStateTypeId(claim.Key.StateTypeName),
                        LastKnownEntitySequence = claim.Sequence,
                    }).ToList();
            }

            // 0.24.0+ Gap-fix: report our highest fully-completed RequestId so the server can
            // advance its RPC ordering baseline past responses it may have lost (eviction/crash
            // before persistence flush). Without this, next-new RequestIds would be classified
            // OutOfOrder against a stale _lastDispatchedRequestId and stashed forever.
            // Only a Resume has a request stream to continue; a new session numbers from 1.
            long lastCompletedRequestId = 0;
            if (effectiveMode == SessionConnectMode.Resume)
                lock (_lock) lastCompletedRequestId = _calls.LastAnsweredRequestId;
            var (result, sessionEnds) = await AskForSessionAsync(sessionId == Guid.Empty ? null : sessionId, lastAcknowledgedSequence, clientAppVersion, signatureHash, effectiveMode, lastCompletedRequestId, claims);

            lock (_lock) EnsureTurnLocked(turn);
            if (cancellationToken.IsCancellationRequested)
            {
                if (result.Success) await LeaveUnwantedSessionAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!result.Success)
            {
                lock (_lock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(ClientDispatcher));
                    _session.Refused();
                }
                return new SessionConnectResult
                {
                    Success = false,
                    Error = result.Error,
                    FailureReason = SessionConnectFailure.ReasonOf(result),
                };
            }

            var annotated = await NegotiateSignatureAsync(result, signatureHash);

            List<PendingRequest>? orphaned = null;
            bool cancelled, wasAllowed, permissionsChanged = false;
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ClientDispatcher));
                EnsureTurnLocked(turn);
                _session.EnsureUsable(opening, sessionEnds, _connection.IsConnected);
                cancelled = cancellationToken.IsCancellationRequested;
                wasAllowed = _offlineAllowed;
                if (!cancelled)
                {
                    orphaned = CommitSessionLocked(result, sessionEnds, annotated);
                    permissionsChanged = TakePermissionsLocked(result.Permissions);
                }
                asked = asked.InEra(_copies.Era);
            }

            if (cancelled)
            {
                await LeaveUnwantedSessionAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (permissionsChanged) NotifyEach(PermissionsChanged, h => h(result.Permissions!), nameof(PermissionsChanged));
            EndReportedStall();

            // Said once per session, because both halves of the answer are only knowable here: the
            // server owns the verdict, the build owns the coverage, and either one alone looks like
            // working diagnostics while reporting nothing.
            if (result.DeepDesyncActive)
                MetaLog.Info($"[ClientDispatcher] Deep desync analysis ON for this session — {SharedMeta.Core.Diagnostics.DeepDesyncCapabilities.DescribeCoverage()}");
            else
                MetaLog.Info("[ClientDispatcher] Deep desync analysis OFF (server decision) — no patch tracking on this client");

            if (orphaned is { Count: > 0 })
            {
                MetaLog.Warning($"[ClientDispatcher] New session started — failing {orphaned.Count} request(s) issued for the previous session");
                foreach (var pending in orphaned)
                    pending.Fail(new SessionLostException("Request was issued for a session that no longer exists; a new session has started"));
            }

            if (result.IsNewSession && OfflineOptions != null && result.OfflineReplayWindowTicks == 0)
            {
                MetaLog.Warning(
                    "[ClientDispatcher] The server does not allow offline play: EntityGrainOptions.OfflineReplayWindow is not set, " +
                    "or the server is older than 0.56. Nothing is saved on the device, and unsent calls end with the session.");
                DropRefusedProgress(wasAllowed ? orphaned?.Count(p => p.IsOptimistic && p.CallCounter > 0) ?? 0 : 0);
            }

            // Subscription verdicts go first, then the missed packets, then the resends. A Refreshed
            // snapshot is the state at its entity sequence: packets the server held around it carry
            // later sequences and must land on top of it, while older ones are already inside it
            // and are dropped by the per-grain snapshot filter. Resent RPCs answer against the
            // post-snapshot state, so they go last.
            void ReplayMissedPackets()
            {
                if (result.MissedPackets is not { Count: > 0 }) return;
                MetaLog.Info($"[ClientDispatcher] Processing {result.MissedPackets.Count} missed packets");
                foreach (var packet in result.MissedPackets)
                {
                    // Made while the client was away: its time is of then.
                    ProcessServerResponse(packet, syncClock: false);
                }
            }

            if (result.Subscriptions is { Count: > 0 })
            {
                MetaLog.Info($"[ClientDispatcher] Server returned {result.Subscriptions.Count} subscription verdict(s)");
                lock (_lock)
                {
                    foreach (var v in result.Subscriptions)
                    {
                        // The wire names the state type by server id; everything downstream
                        // (resolver, seq tracking) works on names.
                        v.StateTypeName = StateTypeNameFromServer(v.StateTypeId) ?? "";
                        var known = _copies.Find(EntityKey.Of(v))?.Sequence ?? 0;
                        MetaLog.Info($"[ClientDispatcher] Subscription {v.EntityId} ({v.StateTypeName}) EntitySequenceNumber = {v.EntitySequenceNumber} Known = {known}");
                    }
                }
                await InstallSnapshotsAsync(
                    result.Subscriptions,
                    asked,
                    _ => result.LastDispatchedRequestId,
                    hold,
                    predictAgain: !result.IsNewSession,
                    beforePredicting: ReplayMissedPackets);
                EndSessionHold(hold);
            }
            else
            {
                EndSessionHold(hold);
                ReplayMissedPackets();
            }

            // Re-send remaining pending requests (those not resolved by missed packets). Runs
            // AFTER verdict application so resent RPCs hit the server with the post-Refreshed
            // state already installed locally. A Resume reclaims every subscription (a failed one
            // aborts it), so calls kept from a lost session that a failed resubscribe left waiting go
            // out with the rest.
            await ResendPendingRequestsAsync(allSubscribed: !result.IsNewSession);

            return new SessionConnectResult
            {
                Success = true,
                SessionId = result.SessionId,
                IsNewSession = result.IsNewSession,
                MissedPackets = result.MissedPackets,
                ServerTimeTicks = result.ServerTimeTicks,
                Subscriptions = result.Subscriptions,
                FailureReason = result.FailureReason,
                DeepDesyncActive = result.DeepDesyncActive,
            };
        }

        // An attempt that hangs is given up, and what it brings later must not touch the session and the
        // connection of the one that followed.
        private void EnsureTurnLocked(long turn)
        {
            if (turn != _turn.Current) throw new System.IO.IOException("The attempt to connect was given up.");
        }

        /// <summary>Makes the opened session the current one.</summary>
        /// <returns>The calls of the session before that cannot be sent in this one; null when it goes on.</returns>
        private List<PendingRequest>? CommitSessionLocked(ConnectionSessionConnectResult result, int endsWhenAnswered, ClientSignatureAnnotated? annotated)
        {
            _session.Opened(result.SessionId, result.IsNewSession, endsWhenAnswered);
            _isColdOfflineMode = false;
            // A polling transport may not say that it is back: the poll that would have is replaced by
            // the ones of this session.
            _wasReconnecting = false;
            ExitWaitingForNetworkLocked();

            Annotated = annotated;
            DeepDesyncActive = result.DeepDesyncActive;
            SupportsTraceContext = result.SupportsTraceContext;
            SupportsIdempotentCalls = result.SupportsIdempotentCalls;

            if (result.ServerTimeTicks > 0)
            {
                Volatile.Write(ref _serverClockOffset, result.ServerTimeTicks - DateTime.UtcNow.Ticks);
                Volatile.Write(ref _minOfflineServerTimeTicks, 0);
            }

            // Also on a Resume: predicted at another time than the server uses, a call would give another result.
            _offlineReplayWindowTicks = result.OfflineReplayWindowTicks;

            if (!result.IsNewSession) return null;

            // Only with a new session: the calls of one that goes on have their numbers in it already.
            var refusesProgress = _offlineAllowed && OfflineOptions != null && result.OfflineReplayWindowTicks == 0;
            _offlineAllowed = result.OfflineReplayWindowTicks > 0;

            // A new session numbers everything from 1 on the server: broadcasts (otherwise
            // seq-1 packets read as duplicates of our stale _nextExpected) and RPCs (its
            // ordering buffer waits for RequestId 1 and stashes anything higher forever).
            _ordering.Reset(1);
            _lastAcknowledgedSequence = 0;
            _lastSentAck = 0;
            _heldBy = null;

            // The calls that are not kept cannot be resent: the new session has no subscriptions
            // until recovery re-subscribes, and an optimistic call's local effect is about to be
            // overwritten by the Refreshed snapshot, so running it on the server would desync.
            var orphaned = _calls.StartSession(CallsThatOutliveASession, takesHeld: result.SupportsIdempotentCalls && !refusesProgress);
            _copies.StartSession();
            _lifetime.Cancel();
            _lifetime.Dispose();
            _lifetime = new CancellationTokenSource();
            return orphaned;
        }

        /// <summary>Ends on the server a session opened for a connect that was cancelled meanwhile.</summary>
        private async Task LeaveUnwantedSessionAsync()
        {
            lock (_lock)
                if (IsSessionConnected || _session.Id != Guid.Empty) return;
            if (!_connection.IsConnected) return;
            try { await _connection.GracefulDisconnectAsync(); } catch { /* best effort */ }
        }

        /// <summary>
        /// The server's verdicts on this build's methods. A server that sees the signature for the first
        /// time gets it sent here; a client without one has no verdicts.
        /// </summary>
        private async Task<ClientSignatureAnnotated?> NegotiateSignatureAsync(ConnectionSessionConnectResult result, ulong signatureHash)
        {
            // 0.24.0+ Mirror the server-side handshake trace so a developer running
            // client + server can verify they understood each other from each side's logs.
            if (signatureHash != 0)
            {
                if (result.Annotated != null)
                {
                    var (rej, fp) = CountStatuses(result.Annotated.Statuses);
                    MetaLog.Info($"[ClientDispatcher] Handshake phase-1 HIT: clientHash=0x{signatureHash:X16}, serverHash=0x{result.ServerSignatureHash:X16}, annotation: {result.Annotated.Statuses.Length} methods ({rej} rejected, {fp} force-patch)");
                }
                else if (result.NeedsSignatureRegistration)
                {
                    MetaLog.Info($"[ClientDispatcher] Handshake phase-1 MISS: clientHash=0x{signatureHash:X16}, serverHash=0x{result.ServerSignatureHash:X16}; sending phase-2 RegisterClientSignature");
                }
                else
                {
                    MetaLog.Info($"[ClientDispatcher] Handshake: no annotation returned and no registration needed — negotiation likely disabled server-side (clientHash=0x{signatureHash:X16}, serverHash=0x{result.ServerSignatureHash:X16})");
                }
            }

            if (!result.NeedsSignatureRegistration || ClientSignature == null) return result.Annotated;

            // Fail-loud: if phase-2 errors out, the server has NO signature for this
            // client, and every subsequent RPC/Query fails with the misleading
            // "out of range for client signature." Surface the real cause at
            // ConnectAsync instead of letting the user hunt it on the first RPC.
            // Common cause: a Unity transport implementation that hasn't overridden
            // RegisterClientSignatureAsync, so IConnection's DIM throws
            // NotSupportedException.
            RegisterClientSignatureResponse phase2;
            try
            {
                phase2 = await _connection.RegisterClientSignatureAsync(result.SessionId, ClientSignature);
            }
            catch (NotSupportedException ex)
            {
                throw new InvalidOperationException(
                    $"Phase-2 signature registration failed: the connection of type " +
                    $"'{_connection.GetType().FullName}' does not implement " +
                    $"IConnection.RegisterClientSignatureAsync. Either override that method " +
                    $"on the transport, or clear MetaClientOptions.ClientSignature to opt out " +
                    $"of compatibility negotiation. Original message: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Phase-2 signature registration threw on transport " +
                    $"'{_connection.GetType().Name}': {ex.Message}", ex);
            }
            if (!phase2.Success)
            {
                throw new InvalidOperationException(
                    $"Phase-2 signature registration was rejected by the server: " +
                    $"{phase2.Error ?? "<no error message>"}");
            }
            if (phase2.Annotated != null)
            {
                var (rej, fp) = CountStatuses(phase2.Annotated.Statuses);
                MetaLog.Info($"[ClientDispatcher] Handshake phase-2 REGISTERED: clientHash=0x{signatureHash:X16} ({ClientSignature!.KnownMethods.Count} methods) -> serverHash=0x{phase2.Annotated.ServerSignatureHash:X16}, annotation: {rej} rejected, {fp} force-patch");
            }
            else
            {
                MetaLog.Warning($"[ClientDispatcher] Handshake phase-2 returned success but null annotation — server may have negotiation disabled (clientHash=0x{signatureHash:X16})");
            }
            return phase2.Annotated;
        }

        /// <returns>
        /// The answer, and <see cref="SessionLifecycle.EndsByServer"/> when it arrived. The game thread,
        /// where the session is committed, may get to it a frame later, and an end reported since is
        /// about this session, while an earlier one is about the session before.
        /// </returns>
        private async Task<(ConnectionSessionConnectResult Result, int SessionEnds)> AskForSessionAsync(
            Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong signatureHash,
            SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claims)
        {
            var result = await _connection.SessionConnectAsync(PlayerId!, sessionId, lastAcknowledgedSequence, clientAppVersion,
                signatureHash, mode, lastCompletedRequestId, claims, _clientInstanceId).ConfigureAwait(false);
            lock (_lock) return (result, _session.EndsByServer);
        }

        // How long a finished recovery waits for the last answers of entities subscribed only to send
        // their saved calls.
        private static readonly TimeSpan DrainAnswerTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Re-send all pending requests after reconnect. Completes when each was sent and answered
        /// or failed, so "Reconnected" is not reported while the server still works through the
        /// queue: calls made then would run on a stale optimistic state.
        /// </summary>
        private async Task ResendPendingRequestsAsync(bool allSubscribed)
        {
            int count;
            lock (_lock) count = _calls.QueueAll(allSubscribed);
            if (count == 0) return;

            MetaLog.Info($"[ClientDispatcher] Re-sending {count} pending requests after reconnect");
            LogDiag($"RESEND_ALL count={count}");
            await PumpSendQueueAsync();
        }

        /// <summary>
        /// Sends the queued requests in order, as many at once as the server can take. Stops when the
        /// session drops: what is left stays queued and goes out with the next Resume or session.
        /// </summary>
        private async Task PumpSendQueueAsync()
        {
            var sends = new List<Task>();
            while (true)
            {
                List<PendingRequest> window;
                List<PendingRequest> batch;
                lock (_lock)
                {
                    if (!_calls.TryTakeTurn(out batch, out window)) break;
                }
                foreach (var p in batch) sends.Add(SendRequestAsync(p));

                bool more;
                lock (_lock) more = _calls.AnyQueued;
                if (!more) break;
                if (!await WaitAnsweredAsync(window, DateTime.MaxValue)) break;
            }
            // A request sent into a dead connection can take its whole timeout to fail.
            await WaitWhileSessionLivesAsync(Task.WhenAll(sends), DateTime.MaxValue);
        }

        /// <summary>False when the session dropped or the deadline passed first.</summary>
        private Task<bool> WaitAnsweredAsync(List<PendingRequest> calls, DateTime deadlineUtc)
        {
            var answered = Task.WhenAll(calls.Select(c => c.Tcs.Task));
            _ = answered.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return WaitWhileSessionLivesAsync(answered, deadlineUtc);
        }

        private async Task<bool> WaitWhileSessionLivesAsync(Task task, DateTime deadlineUtc)
        {
            while (!task.IsCompleted)
            {
                // A lost session answers nothing, and the recovery that would resend these calls
                // cannot start before the one waiting here ends.
                if (!IsSessionConnected || !_connection.IsConnected || DateTime.UtcNow >= deadlineUtc) return false;
                await Task.WhenAny(task, Task.Delay(50));
            }
            return true;
        }

        private async Task RetryUnansweredAsync()
        {
            List<PendingRequest> unanswered;
            lock (_lock) unanswered = _calls.Window().Where(p => p.Wait == SendWait.None).ToList();
            await Task.WhenAll(unanswered.Select(SendRequestAsync));
        }

        /// <summary>
        /// A Retryable answer comes over a live connection: no reconnect follows, and the health
        /// check that would resend runs only when the game pumps ProcessPendingBroadcasts (not in
        /// immediate mode, not before the game loop). The resend is scheduled here instead, once
        /// per request; it no-ops if the request resolved meanwhile.
        /// </summary>
        private void ScheduleRetry(PendingRequest pending)
        {
            lock (_lock)
                if (!_calls.TryScheduleRetry(pending)) return;
            _ = RetryAfterDelayAsync(pending);
        }

        private async Task RetryAfterDelayAsync(PendingRequest pending)
        {
            var delayMs = ConnectionHealthOptions.RetryIntervalMs > 0 ? ConnectionHealthOptions.RetryIntervalMs : 1000;
            CancellationToken token;
            lock (_lock) { token = _lifetime.Token; }
            try
            {
                await Task.Delay(delayMs, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                // A cancelled token means that this retry ended with its session: one scheduled since
                // is of the new session.
                lock (_lock)
                    if (!token.IsCancellationRequested) _calls.EndRetry(pending);
            }
            await SendRequestAsync(pending);
        }

        private async Task SendRequestAsync(PendingRequest pending)
        {
            var request = TryBuildRequestForSend(pending, out var sentInSession);
            if (request == null) return;
            LogDiag($"SEND reqId={request.RequestId} methodId={request.MethodId} entity={request.EntityId}");
            SessionResponse response;
            try
            {
                response = await _connection.RpcCallAsync(request);
            }
            catch (Exception ex)
            {
                // The request stays pending. A dropped connection sends it again on reconnect; one that
                // failed over a live connection (an HTTP timeout) gets no such event.
                LogDiag($"TRANSPORT_ERROR reqId={request.RequestId} {ex.GetType().Name}: {ex.Message} (kept pending)");
                MetaLog.Warning($"[ClientDispatcher] RPC transport error (keeping pending): {ex.Message}");
                if (_connection.IsConnected && IsSessionConnected && !IsAnswerFromEndedSession(sentInSession, request.RequestId))
                    ScheduleRetry(pending);
                return;
            }

            if (IsAnswerFromEndedSession(sentInSession, request.RequestId)) return;
            LogDiag($"RECV reqId={request.RequestId} seq={response.SequenceNumber} ops={response.Operations?.Count ?? 0} err={response.HasError}");
            // Runs game code, and a recovery may be waiting for this send: its errors end here.
            try
            {
                if (response.HasError)
                    HandleRequestError(pending, response, sentInSession);
                else
                    ProcessServerResponse(response, sentInSession);
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Handling the answer to request {request.RequestId} threw: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// The server did not run the request. One it may still accept stays pending: dropped, it would
        /// also leave a hole in the RequestId order that stalls every later call.
        /// </summary>
        private void HandleRequestError(PendingRequest pending, SessionResponse response, Guid sentInSession)
        {
            LogDiag($"ERROR reqId={pending.RequestId} kind={response.ErrorKind} {response.Error}");
            switch (response.ErrorKind)
            {
                // No session is bound to the connection yet (a fresh reconnect, a server restart). The
                // server also asks for a handshake, and everything pending is sent again after it.
                case SessionErrorKind.SessionNotConnected:
                    return;
                // A resend of a call that did run returns its cached result.
                case SessionErrorKind.Retryable:
                    ScheduleRetry(pending);
                    return;
            }
            if (IsRefusalOfTheSessionBeingReplaced(response)) return;
            if (!TryTakePending(pending, sentInSession)) return;

            var superseded = response.ErrorKind == SessionErrorKind.SessionSuperseded;
            if (pending.CallCounter > 0)
                SettleDropped(pending, response.Error ?? (superseded ? "Session superseded" : "RPC call failed"));
            // The caller's continuation runs inside Fail and must find the session ended already.
            try { if (superseded) HandleSuperseded(response.Error ?? "Session superseded", sentInSession); }
            finally { pending.Fail(new InvalidOperationException(superseded ? response.Error : $"RPC call failed: {response.Error}")); }
        }

        // A lost session refuses late calls with the same words as one taken over by another device. With
        // the connection down or a handshake under way, the answer to the handshake tells which it was,
        // and the call is sent again after it.
        private bool IsRefusalOfTheSessionBeingReplaced(SessionResponse response)
        {
            if (response.ErrorKind != SessionErrorKind.SessionSuperseded) return false;
            lock (_lock) return !_connection.IsConnected || _sessionHolds.Count > 0;
        }

        // Sequence numbers and request ids restart with each session, and the calls of the ended one
        // were kept or failed when it ended: its late answers would be read as answers to other calls,
        // and its "superseded" as the end of the current session.
        private bool IsAnswerFromEndedSession(Guid sentInSession, long requestId)
        {
            lock (_lock) if (IsCurrentSessionLocked(sentInSession)) return false;
            LogDiag($"LATE_ANSWER reqId={requestId} (its session has ended, ignored)");
            return true;
        }

        private bool IsCurrentSessionLocked(Guid session) => _session.Id == session && !_disposed;

        public async Task AcknowledgeSequenceAsync(long sequenceNumber)
        {
            lock (_lock)
            {
                _lastAcknowledgedSequence = sequenceNumber;
            }
            await _connection.AcknowledgeSequenceAsync(sequenceNumber);
        }

        /// <inheritdoc/>
        public void SuppressBroadcasts()
        {
            // Set on the caller's flow (this method is synchronous, so the value stays visible to
            // the generated call after it returns, across its awaits).
            _window.Value = new ReplayWindow { Previous = _window.Value };
        }

        /// <inheritdoc/>
        public void ResumeBroadcasts()
        {
            var window = _window.Value;
            if (window == null) return;
            _window.Value = window.Previous;
            Interlocked.CompareExchange(ref _heldBy, null, window);
            Drain();
        }

        /// <summary>
        /// Process pending broadcasts. Call this once per frame from game loop.
        /// Drains all ready responses (those without gaps before them) and delivers them to
        /// handlers. Stops while a call's local replay is outstanding (see
        /// <see cref="SuppressBroadcasts"/>).
        /// </summary>
        /// <returns>Number of server responses applied by this call — a frame loop can skip its
        /// UI refresh when it is 0.</returns>
        public int ProcessPendingBroadcasts()
        {
            // Check client-side response timeouts FIRST — must run every frame regardless
            // of a held replay, otherwise auto-retry stops while waiting for RPC replay.
            CheckConnectionHealth();
            var delivered = _ordering.Drain(repliesOnly: false, IsHeld);
            AdvanceAcknowledgement();
            return delivered;
        }

        // Arrival-side drain: everything in immediate mode, otherwise only up to the last reply —
        // the rest waits for the game loop.
        private void Drain() => _ordering.Drain(repliesOnly: !ImmediateMode, IsHeld);

        /// <summary>
        /// Check pending request ages against timeout thresholds and notify listener on transitions.
        /// Called from ProcessPendingBroadcasts (game-loop thread) and, in immediate mode, by a timer.
        /// Measures the calls under lock, computes status and calls listener outside lock (same pattern
        /// as broadcast delivery).
        /// </summary>
        private void CheckConnectionHealth()
        {
            if (Interlocked.Exchange(ref _checkingHealth, 1) == 1) return;
            try { CheckConnectionHealthOnce(); }
            finally { Volatile.Write(ref _checkingHealth, 0); }
        }

        private void CheckConnectionHealthOnce()
        {
            PendingCallAges ages;
            bool isWaitingForNetwork;
            bool sessionConnected;
            var now = DateTime.UtcNow;

            lock (_lock)
            {
                if (_disposed) return;
                ages = _calls.Ages(now);
                isWaitingForNetwork = _networkWait != null;
                sessionConnected = IsSessionConnected;
            }

            var offline = OfflineOptions;
            var onlyBlocking = offline is { CountOptimisticInBlockingHealth: false };
            int healthCount = onlyBlocking ? ages.Blocking : ages.Total;
            long oldestHealthMs = onlyBlocking ? ages.OldestBlockingMs : ages.OldestMs;

            ConnectionHealthStatus newStatus;
            if (healthCount == 0)
                newStatus = ConnectionHealthStatus.Healthy;
            else if (oldestHealthMs >= ConnectionHealthOptions.HardTimeoutMs)
                newStatus = ConnectionHealthStatus.Unresponsive;
            else if (oldestHealthMs >= ConnectionHealthOptions.SoftTimeoutMs)
                newStatus = ConnectionHealthStatus.Slow;
            else
                newStatus = ConnectionHealthStatus.Healthy;

            // Auto-retry: periodically resend pending requests that exceeded soft timeout.
            // When offline queue mode is enabled, pause auto-retry while transport/session is
            // disconnected or reconnecting so we don't spam a dead transport; on a live socket
            // (e.g. HTTP polling losing a single packet) auto-retry runs as usual. _wasReconnecting is
            // not a reason to pause: a polling transport can still report a failed poll after a manual
            // reconnect has established the session.
            bool canAutoRetry = offline == null
                || (sessionConnected && _connection.IsConnected && !isWaitingForNetwork);
            var retryMs = ConnectionHealthOptions.RetryIntervalMs;
            if (canAutoRetry && retryMs > 0 && ages.Total > 0 && ages.OldestMs >= ConnectionHealthOptions.SoftTimeoutMs)
            {
                if ((now - _lastRetryTime).TotalMilliseconds >= retryMs)
                {
                    _lastRetryTime = now;
                    List<long> ids;
                    lock (_lock)
                    {
                        if (_disposed) return;
                        ids = _calls.InSession.Select(p => p.RequestId).ToList();
                    }
                    if (ids.Count > 0)
                    {
                        LogDiag($"AUTO_RETRY {ages.Total} pending, oldest={ages.OldestMs}ms, ids=[{string.Join(",", ids)}]");
                        _ = RetryUnansweredAsync();
                    }
                }
            }
            else if (healthCount == 0 && _lastHealthStatus != ConnectionHealthStatus.Healthy)
            {
                // Was unhealthy, now all resolved
                LogDiag("HEALTH_CLEAR all pending resolved");
            }

            // Notify connection health listener on status transitions
            bool statusChanged;
            lock (_lock)
            {
                if (_disposed) return;
                statusChanged = newStatus != _lastHealthStatus;
                _lastHealthStatus = newStatus;
            }
            if (statusChanged)
            {
                try
                {
                    ConnectionHealthListener?.OnConnectionHealthChanged(newStatus, oldestHealthMs, healthCount);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] ConnectionHealthListener threw: {ex.Message}", ex);
                }
            }

            // Notify offline sync listener on state changes (game-loop thread)
            var syncListener = offline?.SyncListener;
            if (syncListener != null)
            {
                var syncState = new OfflineSyncState
                {
                    OptimisticPendingCount = ages.Optimistic,
                    BlockingPendingCount = ages.Blocking,
                    IsWaitingForNetwork = isWaitingForNetwork,
                };
                bool syncChanged;
                lock (_lock)
                {
                    if (_disposed) return;
                    syncChanged = !syncState.Equals(_lastOfflineSyncState);
                    _lastOfflineSyncState = syncState;
                }
                if (syncChanged)
                {
                    try
                    {
                        syncListener.OnOfflineSyncStateChanged(syncState);
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Error($"[ClientDispatcher] OfflineSyncListener threw: {ex.Message}", ex);
                    }
                }
            }
        }

        private void HandleBatch(SessionResponse response)
        {
            LogDiag($"BATCH seq={response.SequenceNumber} ops={response.Operations?.Count ?? 0}");
            // ProcessServerResponse handles its own locking
            ProcessServerResponse(response);
        }

        /// <summary>
        /// Notices bypass ordering and request matching entirely: they describe the session, not an
        /// entity, and carry no sequence number.
        /// </summary>
        private void HandleNotice(SessionNotice notice)
        {
            if (notice.Permissions is { } permissions)
            {
                LogDiag($"PERMISSIONS gen={permissions.Generation} count={permissions.Names?.Length ?? 0}");
                ApplyPermissions(permissions);
            }

            if (notice.SubscriptionLost is { } lost)
                ReloadLostSubscription(lost);

            if (notice.Stall is { } stall)
            {
                // Informational — client auto-retry already handles resending.
                LogDiag($"STALL stage={stall.Stage} missing=#{stall.OldestMissingRequestId} stashed={stall.StashedCount} elapsed={stall.ElapsedMilliseconds}ms");
                Volatile.Write(ref _reportedStall, stall.Stage == StallStage.Recovered ? null : stall);
                ReportStall(stall);
            }
        }

        // The last one the game was told of and that is not over yet.
        private StallNotification? _reportedStall;

        /// <summary>A stall ends with its session, or with the reconnect to it; the server says nothing then.</summary>
        private void EndReportedStall()
        {
            if (Interlocked.Exchange(ref _reportedStall, null) is not { } stall) return;
            ReportStall(new StallNotification { Stage = StallStage.Recovered, ElapsedMilliseconds = stall.ElapsedMilliseconds });
        }

        private void ReportStall(StallNotification stall)
        {
            try
            {
                if (stall.Stage == StallStage.Recovered) SessionHealthListener?.OnSessionRecovered(stall);
                else SessionHealthListener?.OnSessionStalled(stall);
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] SessionHealthListener threw: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Unified processing for all server responses (RPC results, broadcasts, bundles of both).
        ///
        /// Every seq>0 SessionResponse is pushed into <see cref="_ordering"/> keyed by
        /// SequenceNumber — responses are drained in strict sequence order regardless of which
        /// transport channel delivered them. This is required because transports without wire
        /// FIFO (HTTP polling, InProcess, anything with a separate RPC-reply channel plus a
        /// broadcast observer channel) can deliver responses out of order. By unifying both
        /// channels through the buffer, the client always observes server state transitions in
        /// the same order the SessionManager grain committed them: broadcasts that were
        /// produced before an RPC reply are applied before that reply's pending TCS is
        /// resolved.
        ///
        /// Drain handles ops by RequestId: RequestId>0 matches a pending request and resolves
        /// its TCS; RequestId==0 is a pure broadcast dispatched to its entity handlers. A
        /// single SessionResponse can carry a mix (server bundles preceding broadcasts with
        /// an RPC reply during active RPC) — all ops inside it share one SequenceNumber, and
        /// drain delivers them in the order they appear in Operations.
        ///
        /// State mutations happen under _lock; callbacks (handlers, TCS) happen outside _lock.
        /// </summary>
        /// <param name="ofSession">The session a reply belongs to; null for what the transport pushed.</param>
        private void ProcessServerResponse(SessionResponse response, Guid? ofSession = null, bool syncClock = true)
        {
            var ordered = response.SequenceNumber > 0;
            var ready = ordered ? PrefetchExecutedConfigs(response) : null;
            lock (_lock)
            {
                // One turn with the push: a new session starts its sequence from 1, and a reply of the
                // previous one would take the place of a packet of the new.
                if (ofSession is { } session && !IsCurrentSessionLocked(session)) return;
                if (syncClock && response.ServerTimeTicks > 0)
                {
                    Volatile.Write(ref _serverClockOffset, response.ServerTimeTicks - DateTime.UtcNow.Ticks);
                    Volatile.Write(ref _minOfflineServerTimeTicks, 0);
                }
                if (ordered) _ordering.Push(response, AnswersPendingRequest(response), ready);
            }

            // Seq==0 responses (errors, empty acks) take no part in the ordering.
            if (!ordered)
            {
                if (response.Operations is { Count: > 0 })
                    DispatchResponseOps(response, ofSession);
                return;
            }

            // The held responses go out after this method returned, so they are acknowledged there
            // too — a pure observer may receive nothing else to piggyback on.
            if (ready != null)
                ready.ContinueWith(_ => { Drain(); AdvanceAcknowledgement(); },
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            Drain();
            AdvanceAcknowledgement();
        }

        /// <summary>
        /// Starts downloading the configs an incoming op ran under that this client has not
        /// materialized, given the op and its state-type name (null when unknown). Returns null when
        /// none are missing; otherwise a task, never faulting, that delivery of the op's response
        /// waits for — so its replay sees the server's configs. <see cref="MetaClient"/> sets it to
        /// the resolver. A provider that fetches through this session would wait on itself.
        /// </summary>
        public Func<SessionOp, string?, Task?>? ExecutedConfigsPrefetch { get; set; }

        private Task? PrefetchExecutedConfigs(SessionResponse response)
        {
            var prefetch = ExecutedConfigsPrefetch;
            if (prefetch == null || response.Operations == null) return null;

            List<Task>? pending = null;
            foreach (var op in response.Operations)
            {
                if (op.HasError || op.OpBytes.Length == 0 || string.IsNullOrEmpty(op.EntityId)) continue;
                string? stateType;
                lock (_lock) stateType = ResolveOpStateTypeLocked(op.EntityId, op.StateTypeId);
                Task? ready;
                try
                {
                    ready = prefetch(op, stateType);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] Config prefetch for entity '{op.EntityId}' threw: {ex.Message}", ex);
                    continue;
                }
                if (ready is { IsCompleted: false }) (pending ??= new List<Task>()).Add(ready);
            }
            if (pending == null) return null;
            return pending.Count == 1 ? pending[0] : Task.WhenAll(pending);
        }

        private bool AnswersPendingRequest(SessionResponse response)
        {
            if (response.Operations == null) return false;
            lock (_lock)
            {
                foreach (var op in response.Operations)
                    if (op.RequestId > 0 && _calls.IsAwaited(op.RequestId)) return true;
            }
            return false;
        }

        // The ack normally rides on the next RPC. A client that only listens (spectator, chat,
        // lobby) sends none, and the server would keep every packet it ever pushed, so the ack
        // also goes out on its own every AckEveryPackets packets or after AckIdleInterval.
        private void AdvanceAcknowledgement()
        {
            var ackTo = _ordering.Head - 1;
            if (ackTo <= 0) return;
            bool send;
            lock (_lock)
            {
                if (ackTo > _lastAcknowledgedSequence)
                    _lastAcknowledgedSequence = ackTo;
                send = IsSessionConnected && ShouldSendAckLocked(ackTo);
                if (send)
                {
                    _lastSentAck = ackTo;
                    _lastAckSentAt = DateTime.UtcNow;
                }
            }
            if (send) _ = SendAcknowledgementAsync(ackTo);
        }

        private bool ShouldSendAckLocked(long ackTo)
        {
            if (ackTo <= _lastSentAck) return false;
            return ackTo - _lastSentAck >= AckEveryPackets
                   || DateTime.UtcNow - _lastAckSentAt >= AckIdleInterval;
        }

        private async Task SendAcknowledgementAsync(long sequenceNumber)
        {
            try
            {
                await _connection.AcknowledgeSequenceAsync(sequenceNumber);
            }
            catch (Exception ex)
            {
                LogDiag($"ACK_ERROR seq={sequenceNumber} {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Dispatch every op in a drained response in order. RPC results (RequestId > 0)
        /// settle the call they answer;
        /// broadcast ops (RequestId == 0) are routed to the entity's handlers.
        ///
        /// Ordering within the response is preserved: the server bundles preceding broadcasts
        /// BEFORE the RPC result op inside <see cref="SessionResponse.Operations"/>, so the
        /// client's local state reflects those broadcasts before the RPC awaiter's continuation
        /// gets to run.
        /// </summary>
        private void DispatchResponseOps(SessionResponse response, Guid? ofSession)
        {
            if (response.Operations == null) return;

            foreach (var op in response.Operations)
            {
                // Track the highest sequence per grain for the next Resume claim. The server stamps
                // each op with its grain's sequence and state-type id. Zero sequence means no
                // entity association (session-level errors) — not tracked.
                if (op.EntitySequenceNumber > 0 && !string.IsNullOrEmpty(op.EntityId))
                {
                    bool inSnapshot = false;
                    lock (_lock)
                    {
                        var stateType = ResolveOpStateTypeLocked(op.EntityId, op.StateTypeId);
                        if (stateType != null)
                        {
                            var copy = _copies.Find(new EntityKey(op.EntityId, stateType));
                            inSnapshot = op.RequestId == 0 && op.EntitySequenceNumber <= copy?.SnapshotSequence;
                            copy?.Advance(op.EntitySequenceNumber);
                        }
                    }
                    if (inSnapshot)
                    {
                        LogDiag($"SKIP_IN_SNAPSHOT entity={op.EntityId} entitySeq={op.EntitySequenceNumber}");
                        continue;
                    }
                }

                // Cross-entity ops carry the TARGET entity's post-call seq. The target entity
                // advances on the server through this cross-call, but its own broadcast to us
                // is suppressed (we're the originator — the effect is inlined in the outer op's
                // replay payload). Without recording these seqs the next Resume claim would
                // report stale LastKnownEntitySequence for the target, server would see a gap
                // and ship a fresh state snapshot (Refreshed verdict), clobbering local state.
                if (op.CrossEntityOperations is { Count: > 0 } crossOps)
                {
                    lock (_lock)
                    {
                        for (int i = 0; i < crossOps.Count; i++)
                        {
                            var ce = crossOps[i];
                            if (ce.EntitySequenceNumber > 0 && !string.IsNullOrEmpty(ce.EntityId))
                            {
                                var ceStateType = ResolveOpStateTypeLocked(ce.EntityId, ce.StateTypeId);
                                if (ceStateType != null)
                                    _copies.Find(new EntityKey(ce.EntityId, ceStateType))?.Advance(ce.EntitySequenceNumber);
                            }
                        }
                    }
                }

                if (op.RequestId > 0)
                {
                    ResolvePending(op, ofSession);
                }
                else
                {
                    InvokeBroadcastHandlers(op);
                }
            }
        }

        private void ResolvePending(SessionOp op, Guid? ofSession)
        {
            PendingRequest? pending;
            lock (_lock)
            {
                if (ofSession is { } session && !IsCurrentSessionLocked(session)) return;
                // One turn with the removal: a new session resetting the counter in between would
                // otherwise be overwritten with an id of the previous one.
                pending = _calls.TakeAnswered(op.RequestId, ran: !op.HasError);
            }

            if (pending == null) return; // duplicate / stale / RequestId with no matching pending

            pending.CancellationRegistration.Dispose();
            if (pending.CallCounter > 0)
            {
                if (op.HasError)
                    SettleDropped(pending, op.ErrorMessage ?? "Method error");
                else
                    Journal.Settle(pending.CallCounter);
            }
            LogDiag($"CONFIRMED reqId={pending.RequestId} methodId={pending.MethodId}");
            // Held before the result is set: an inline continuation may replay and close the
            // window inside TrySetResult, and the release must find the hold already in place.
            if (pending.Window != null && !op.HasError)
                Volatile.Write(ref _heldBy, pending.Window);
            if (pending.WasRepredicted) op.SkipDesyncChecks = true;
            // Before the result is set: the caller's continuation rewrites the server's method ids in place.
            HashSet<EntityKey>? reload;
            lock (_lock) reload = CopiesWrongByAnswerLocked(pending, op);
            if (reload is { Count: > 0 })
                MetaLog.Info($"[ClientDispatcher] The server ran methodId={pending.MethodId} of {pending.EntityId} another way; reloading {string.Join(", ", reload.Select(k => k.EntityId))}");
            pending.Tcs.TrySetResult(op);
            // A rebuild that adds to it later sees that the call is answered and reloads by itself.
            lock (_lock)
                if (pending.ReloadWhenAnswered != null) (reload ??= new HashSet<EntityKey>()).UnionWith(pending.ReloadWhenAnswered);
            if (reload is { Count: > 0 }) RequestReload(reload, withLinked: false);
        }

        /// <summary>
        /// Open entities whose copies the answer to a CrossOptimistic call shows to be wrong. The server
        /// leaves this client out of the broadcasts of its own call, so nothing else would correct them.
        /// </summary>
        /// <remarks>
        /// A call predicted only once that got another result is left to the desync report: a game with
        /// such a method would otherwise reload with every call. One predicted again is not reported, as
        /// its first prediction is gone, and it can have gone the server's way on some copies only.
        /// <para>
        /// The server gives up on a call after a while and runs the later ones. If the player missed that
        /// and sends the call again, it runs after them, while the copies were built as if it had run in
        /// its turn. The sequence number tells: it is higher than the snapshot's.
        /// </para>
        /// </remarks>
        private HashSet<EntityKey>? CopiesWrongByAnswerLocked(PendingRequest call, SessionOp answer)
        {
            if (!call.IsCrossOptimistic || !call.IsOptimistic || answer.HasError) return null;
            // Ran before, and the answer that said how is lost.
            if (answer.AlreadyApplied)
                return call.WasRepredicted ? new HashSet<EntityKey>(_copies.Open) : null;

            var unmatched = call.CrossCalls?.ToList() ?? new List<CrossEntityLocalResult>();
            var ran = new HashSet<EntityKey>();
            var withoutPrediction = new HashSet<EntityKey>();
            bool differs = false, ranOutOfTurn = false;
            foreach (var server in answer.CrossEntityOperations ?? new List<CrossEntityOperationInfo>())
            {
                var stateType = ResolveOpStateTypeLocked(server.EntityId, server.StateTypeId);
                if (stateType == null) continue;
                var key = new EntityKey(server.EntityId, stateType);
                if (_copies.IsOpen(key)) ran.Add(key);
                var copy = _copies.Find(key);
                var isNewer = server.EntitySequenceNumber > (copy?.SnapshotSequence ?? 0);
                ranOutOfTurn |= isNewer && call.CallCounter > 0
                    && call.CallCounter <= copy?.TakenAsAppliedUpTo;

                var methodId = CapabilitiesGate.TranslateServerToClient(Annotated, server.MethodId);
                bool IsRecordOf(CrossEntityLocalResult r)
                    => r.EntityId == server.EntityId && r.StateTypeName == stateType && r.MethodId == methodId;
                var match = unmatched.FindIndex(r => IsRecordOf(r) && server.ResultBytes.Span.SequenceEqual(r.ResultBytes));
                if (match < 0)
                {
                    match = unmatched.FindIndex(IsRecordOf);
                    // Another answer matters to the caller, whether its target is open or not.
                    differs |= match >= 0 || ran.Contains(key);
                }
                if (match >= 0)
                    unmatched.RemoveAt(match);
                // Without a sequence it did not change the entity.
                else if (ran.Contains(key) && isNewer)
                    withoutPrediction.Add(key);
            }
            if (!ranOutOfTurn)
            {
                if (!call.WasRepredicted) return withoutPrediction;
                if (!differs && unmatched.Count == 0) return null;
            }
            ran.UnionWith(call.Entities);
            return ran;
        }

        private void InvokeBroadcastHandlers(SessionOp op)
        {
            List<Action<SessionOp>>? handlersCopy;
            lock (_lock)
            {
                if (!_broadcastHandlers.TryGetValue(op.EntityId, out var handlers))
                {
                    // Usual right after an unsubscribe: the server had sent it already.
                    MetaLog.Debug($"[ClientDispatcher] Broadcast for entityId={op.EntityId}, which is not open here; dropped.");
                    return;
                }

                // State types sharing an entityId are separate grains: an op goes only to handlers
                // of its own state type. Without a negotiated map (no signature) every handler under
                // the id gets it, as before; with one, an id this build lacks reaches nobody.
                string? opStateType = StateTypeNameFromServer(op.StateTypeId);
                if (opStateType == null && Annotated?.ServerToClientStateTypes is { Length: > 0 })
                {
                    MetaLog.Warning($"[ClientDispatcher] Broadcast for entityId={op.EntityId} has a state type this client does not know (id={op.StateTypeId}); dropped.");
                    return;
                }

                // Copy — handlers may unsubscribe during delivery (Dispose → RemoveBroadcastHandler)
                handlersCopy = new List<Action<SessionOp>>(handlers.Count);
                foreach (var (stateTypeName, handler) in handlers)
                {
                    if (opStateType != null && stateTypeName != null && stateTypeName != opStateType) continue;
                    handlersCopy.Add(handler);
                }
            }

            foreach (var handler in handlersCopy)
            {
                try
                {
                    handler(op);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] Broadcast handler error: {ex.Message}");
                }
            }
        }

        private void HandleDisconnected(TransportDisconnectReason reason)
        {
            bool transportGaveUp;
            bool shouldWaitForNetwork;
            lock (_lock)
            {
                MetaLog.Info($"[ClientDispatcher] Disconnected: {reason}, keeping {_calls.InSession.Count} pending requests for reconnect");

                // The open entities stay in _copies: needed for re-subscribing after reconnect.
                // Clear (not Reset) preserves _nextExpected so resumed-session missed packets
                // (which continue numbering from lastAcknowledgedSequence+1) drain correctly.
                _ordering.Clear();
                _session.ConnectionClosed();
                // The recovery itself disconnects to dial with a new token.
                if (reason != TransportDisconnectReason.ClientRequested) _turn.NoteLostConnection();
                foreach (var reload in _reloadHolds) reload.Release();

                transportGaveUp = _wasReconnecting && reason != TransportDisconnectReason.ClientRequested;
                _wasReconnecting = false;

                if (reason == TransportDisconnectReason.ClientRequested)
                {
                    ExitWaitingForNetworkLocked();
                    shouldWaitForNetwork = false;
                }
                else
                {
                    shouldWaitForNetwork = !_session.IsTakenOver && !_disposed && WaitsForNetwork;
                }
            }

            // Nothing brings the session back by itself.
            if (!shouldWaitForNetwork) EndReportedStall();

            // Keep pending requests - they will be re-sent on reconnect
            RaiseStatus(ConnectionStatus.Disconnected, reason.ToString());

            if (shouldWaitForNetwork)
            {
                EnterWaitingForNetwork(transportGaveUp
                    ? $"Transport reconnect exhausted ({reason})"
                    : $"Disconnected ({reason})");
                return;
            }

            // 0.26.3+: Transport ran out of reconnect attempts (e.g. BestHTTP
            // "No more reconnect attempt!" after Negotiation/transport errors). Emit Failed
            // as a follow-up signal so UI can show a permanent Reconnect button instead of
            // waiting for an event that the dispatcher would only emit from its own recovery
            // path (ResumeSessionAsync / RestartSessionAsync). Clean closes — server-initiated
            // or ClientRequested via DisconnectAsync — stay Disconnected only.
            if (transportGaveUp)
            {
                RaiseStatus(
                    ConnectionStatus.Failed,
                    $"Transport reconnect exhausted ({reason})");
            }
        }

        private void EnterWaitingForNetwork(string? detail)
        {
            CancellationToken probeToken = default;
            bool begins;
            lock (_lock)
            {
                if (_session.IsTakenOver || _disposed) return;
                begins = _networkWait == null;
                // The wait goes on, but a connection lost during a probe was reported as a disconnect.
                if (!begins && _lastStatus == ConnectionStatus.WaitingForNetwork) return;
                if (begins)
                {
                    // Its API clients are gone, so the game can only open entities from their checkpoints.
                    if (_startingOver && !IsSessionConnected) _isColdOfflineMode = true;
                    _networkWait = new CancellationTokenSource();
                    probeToken = _networkWait.Token;
                }
                // The transport and the probe report the same drop, each on its own thread.
                _lastStatus = ConnectionStatus.WaitingForNetwork;
            }

            MetaLog.Info($"[ClientDispatcher] Entering WaitingForNetwork: {detail}");
            RaiseStatus(ConnectionStatus.WaitingForNetwork, detail);
            if (!begins) return;

            var intervalMs = OfflineOptions?.NetworkWaitProbeIntervalMs ?? 15_000;
            if (intervalMs > 0)
                _ = NetworkWaitProbeLoopAsync(probeToken);
        }

        private void ExitWaitingForNetworkLocked()
        {
            _networkWait?.Cancel();
            _networkWait?.Dispose();
            _networkWait = null;
        }

        private async Task NetworkWaitProbeLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var intervalMs = OfflineOptions?.NetworkWaitProbeIntervalMs ?? 15_000;
                if (intervalMs <= 0) return;

                try
                {
                    await Task.Delay(intervalMs, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested) return;
                if (await TryReconnectNowAsync()) return;
            }
        }

        /// <summary>
        /// Immediately attempt to reconnect the transport (with JWT refresh via
        /// <see cref="AuthRecoveryHandler"/> if rejected for authentication) and re-establish the
        /// session. Safe to call from UI / focus / network-reachability callbacks while in
        /// <see cref="ConnectionStatus.WaitingForNetwork"/> or <see cref="ConnectionStatus.Disconnected"/>.
        /// Returns true if the session is connected after the attempt. While another recovery runs this
        /// returns false at once; the attempt follows by itself if that one lost its connection.
        /// </summary>
        public async Task<bool> TryReconnectNowAsync()
        {
            lock (_lock)
            {
                if (_session.IsTakenOver || _disposed) return false;
                if (IsSessionConnected && _connection.IsConnected) return true;
            }

            var turn = TryBeginRecovery(RecoveryRequest.Dial);
            if (turn == 0) return IsSessionConnected;

            try
            {
                if (!_connection.IsConnected)
                {
                    try
                    {
                        await _connection.ConnectAsync();
                    }
                    catch (Exception ex) when (SharedMeta.Core.Auth.AuthFailureHeuristic.LooksLikeAuthFailure(ex) && AuthRecoveryHandler != null)
                    {
                        bool retry = false;
                        try { retry = await AuthRecoveryHandler(ex); }
                        catch (Exception hookEx) when (!ShouldWaitOutCredentialError(hookEx))
                        {
                            MetaLog.Warning($"[ClientDispatcher] Auth recovery handler threw during TryReconnectNowAsync: {hookEx.Message}");
                        }
                        if (!retry)
                        {
                            ReportReconnectFailure(ex.Message, ex);
                            return false;
                        }
                        try { await _connection.DisconnectAsync(); } catch { /* best effort */ }
                        await _connection.ConnectAsync();
                    }
                }

                await ReconnectAsync();
                return IsSessionConnected;
            }
            catch (Exception) when (IsOver)
            {
                return false;
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[ClientDispatcher] Reconnect probe failed: {ex.Message}");
                WaitForNetworkOrGiveUp(ex.Message, ex, transient: IsTransientNetworkError(ex));
                return false;
            }
            finally
            {
                EndRecovery(turn);
            }
        }

        // Distinguishes transient transport/network errors (worth sleeping and probing in
        // WaitingForNetwork) from deterministic server/protocol/version/auth rejections (which
        // must stop probing and surface terminal ConnectionStatus.Failed immediately).
        private bool IsTransientNetworkError(Exception ex)
            => ClassifyNetworkError(ex) ?? !_connection.IsConnected;

        // null: the type says nothing about the cause.
        private static bool? ClassifyNetworkError(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is MetaSessionConnectException
                    or SessionLostException
                    or IncompatibleFeatureException
                    or NotSupportedException
                    or ArgumentException
                    or ObjectDisposedException)
                    return false;

                if (SharedMeta.Core.Auth.AuthFailureHeuristic.LooksLikeAuthFailure(cur))
                    return false;

                if (cur is System.IO.IOException
                    or TimeoutException
                    or System.Net.Sockets.SocketException
                    or System.Net.WebSockets.WebSocketException
                    or System.Net.Http.HttpRequestException)
                    return true;
            }
            return null;
        }

        private void HandleReconnecting()
        {
            MetaLog.Info("[ClientDispatcher] Transport reconnecting...");
            lock (_lock)
            {
                _session.ConnectionInterrupted();
                _wasReconnecting = true;
                _turn.NoteLostConnection();
                if (_session.IsTakenOver) return; // nothing to connect again
            }
            RaiseStatus(ConnectionStatus.Reconnecting, null);
        }

        private void HandleTransportReconnected()
        {
            MetaLog.Info("[ClientDispatcher] Transport reconnected, re-establishing session...");
            lock (_lock)
            {
                _wasReconnecting = false;
                _session.ConnectionReturned();
                _turn.NoteLostConnection();
                ExitWaitingForNetworkLocked();
                if (_session.IsTakenOver) return;
            }
            RaiseStatus(ConnectionStatus.Reconnected, "Re-establishing session...");
            TriggerRecovery("transport-reconnected", RecoveryRequest.Dial);
        }

        /// <summary>A connect or a recovery is opening a session, or has it and is still sending the calls kept for it.</summary>
        internal bool IsRecovering { get { lock (_lock) return _turn.IsTaken; } }

        private long TryBeginRecovery(RecoveryRequest request)
        {
            lock (_lock) return _turn.TryBegin(request);
        }

        // What was asked for during a recovery could not start then; nothing else would ask again.
        private void EndRecovery(long turn)
        {
            RecoveryRequest request;
            lock (_lock)
            {
                request = _turn.End(turn);
                if (IsSessionConnected || _session.IsTakenOver || _disposed || !_session.CanRecover) return;
                // The one after a session lost over a live connection: a wait for the network would only
                // end with the next probe.
                if (request == RecoveryRequest.Resume && !_connection.IsConnected) return;
            }
            if (request == RecoveryRequest.Resume) TriggerRecovery("requested during the previous recovery", RecoveryRequest.Resume);
            if (request == RecoveryRequest.Dial) _ = TryReconnectNowAsync();
        }

        /// <summary>
        /// 0.24.0+ Single entry point for recovery — both transport-reconnect and the
        /// server-pushed RequireSessionReconnect flow into here. One turn at a time, so
        /// concurrent triggers (which is the normal case: app-level RPC arrives between
        /// transport reconnect and SessionConnect completion → server pushes recovery
        /// while we're already recovering) don't fire parallel ConnectSessionAsync runs.
        /// </summary>
        private void TriggerRecovery(string reason, RecoveryRequest request)
        {
            // Another device has the player. Connecting by itself, this one would take the player back.
            lock (_lock) if (_session.IsTakenOver || _disposed) return;
            var turn = TryBeginRecovery(request);
            if (turn == 0)
            {
                MetaLog.Info($"[ClientDispatcher] Recovery already in flight ({reason})");
                return;
            }
            _ = RecoverAndClearFlagAsync();

            async Task RecoverAndClearFlagAsync()
            {
                try { await ReconnectAsync(); }
                finally { EndRecovery(turn); }
            }
        }

        private void HandleRequireSessionReconnect(string reason)
        {
            // The connection has no session on the server any more: the server ended or lost it, or the
            // transport reconnected to a server that never had it. The answer to a Resume tells whether
            // it goes on, so this is the recovery of a normal transport reconnect.
            lock (_lock)
            {
                if (!_session.EndedByServer() || _session.IsTakenOver || _disposed) return;
            }
            MetaLog.Info($"[ClientDispatcher] RequireSessionReconnect from server: {reason}");
            RaiseStatus(ConnectionStatus.Reconnecting, reason);
            TriggerRecovery("server-push", RecoveryRequest.Resume);
        }

        /// <summary>
        /// Raised after subscription verdicts (Resume, or a re-subscribe after a lost
        /// subscription) were applied through <see cref="SubscriptionsReclaimedHandler"/>.
        /// </summary>
        public event Action<List<SubscriptionResult>>? OnSubscriptionsReclaimed;

        /// <summary>
        /// Applies subscription verdicts — installs Refreshed snapshots with their configs. Awaited
        /// before missed packets are replayed and with delivery held, so everything sequenced after
        /// a snapshot lands on it. For a dispatcher used without a <see cref="MetaClient"/>, which
        /// hands the snapshots to its resolver itself.
        /// </summary>
        public Func<List<SubscriptionResult>, Task>? SubscriptionsReclaimedHandler { get; set; }

        /// <summary>
        /// Loads what the snapshots need and returns the action that installs them, asking for each one
        /// whether it is still wanted. Set by <see cref="MetaClient"/>.
        /// </summary>
        internal Func<List<SubscriptionResult>, Task<Action<Func<SubscriptionResult, bool>?>>>? SnapshotPreparer { get; set; }

        /// <param name="hold">Released here, after the installation.</param>
        /// <param name="installed">Runs in the same step as the installation: the game sees nothing in between.</param>
        private async Task ApplyVerdictsAsync(List<SubscriptionResult> verdicts, Func<SubscriptionResult, bool> installing, DeliveryHold hold, Action installed)
        {
            Action<Func<SubscriptionResult, bool>?>? install = null;
            void Install()
            {
                try { install?.Invoke(installing); }
                finally { hold.Release(); }
                if (verdicts.Count > 0) OnSubscriptionsReclaimed?.Invoke(verdicts);
                Drain();
                installed();
            }

            if (SubscriptionsReclaimedHandler is { } handler) await handler(verdicts);
            else if (SnapshotPreparer is { } prepare) install = await prepare(verdicts);
            StateEvents.Hold(Install);
        }

        /// <summary>
        /// Resume the current session — re-establish with the same sessionId and
        /// recover missed packets. Called internally on transport reconnect, and
        /// can be called manually via <see cref="MetaClient.ResumeSessionAsync"/>
        /// for user-initiated "try again" after connection health timeout.
        /// </summary>
        public async Task ResumeSessionAsync()
        {
            using var turn = await TryBlockRecoveryAsync(TimeSpan.FromSeconds(30))
                ?? throw new TimeoutException("A reconnect attempt is still running.");
            await ResumeInTurnAsync();
        }

        /// <summary><see cref="ResumeSessionAsync"/> for a caller that has blocked other recoveries.</summary>
        internal async Task ResumeInTurnAsync()
        {
            if (!_connection.IsConnected)
                throw new InvalidOperationException("Transport is not connected. Call Connection.ConnectAsync() first.");

            await ReconnectAsync();
        }

        /// <summary>
        /// Invoked when a background reconnect is rejected for authentication. Returns true if fresh
        /// credentials were obtained and the handshake is worth one retry. Set by <c>MetaClient</c>
        /// from <c>MetaClientOptions.AccessTokenSource</c> / <c>OnConnectAuthFailedAsync</c>; null
        /// means no recovery is attempted and the reconnect simply reports failure.
        /// </summary>
        public Func<Exception, Task<bool>>? AuthRecoveryHandler { get; set; }

        /// <summary>
        /// This client is closed, or another device took the player over while the attempt was running.
        /// The attempt ends, and the game expects no more news of it.
        /// </summary>
        private bool IsOver { get { lock (_lock) return _disposed || _turn.IsRevoked; } }

        private async Task ReconnectAsync()
        {
            if (IsOver) return;
            IReadOnlyList<EntityKey>? owed;
            lock (_lock) owed = _session.Id == Guid.Empty ? NeededByNewSessionLocked() : null;
            if (owed != null)
            {
                await RecoverViaReconnectAsync(owed);
                return;
            }

            try
            {
                // Re-establish session with server, passing last known sequence for missed packet recovery.
                // Carry the ClientAppVersion captured on first connect — auto-reconnect must identify
                // the same client version, otherwise per-call config resolution would drift between
                // before / after the transport blip. Mode defaults to Resume when there is a session id.
                var result = await ConnectWithAuthRecoveryAsync(
                    () => ConnectSessionAsync(_session.Id, _lastAcknowledgedSequence, _clientAppVersion));

                if (!result.Success)
                {
                    // Re-acquiring here would yield a *different* PlayerId, and the session can't
                    // adopt one mid-flight — every subscription is keyed to the old one. Retrying
                    // would also loop: the account is gone, not the credential. The game has to
                    // restart its login/boot flow.
                    if (result.FailureReason == SessionConnectFailureReason.IdentityUnknown)
                    {
                        MetaLog.Error($"[ClientDispatcher] Session reconnect rejected — player unknown to the server: {result.Error}");
                        ReportReconnectFailure(result.Error, new MetaSessionConnectException(result.FailureReason, result.Error));
                        return;
                    }

                    // The old session cannot go on; the game decides how the new one begins.
                    if (result.FailureReason == SessionConnectFailureReason.SessionUnknown
                        || result.FailureReason == SessionConnectFailureReason.SubscriptionReclaimFailed)
                    {
                        await HandleSessionLostAsync(result.FailureReason, result.Error ?? $"server reported {result.FailureReason}");
                        return;
                    }
                    MetaLog.Error($"[ClientDispatcher] Session reconnect failed: {result.Error}");
                    WaitForNetworkOrGiveUp(result.Error, new MetaSessionConnectException(result.FailureReason, result.Error),
                        transient: IsInternalServerError(result));
                    return;
                }

                // 0.24.0+ Subscription verdicts already applied inside ConnectSessionAsync
                // (BEFORE ResendPendingRequestsAsync), so the state container is current by the
                // time pending RPCs come back.
                await FinishDrainAsync();

                // Dropped again meanwhile; the drop reported its own status.
                if (!IsSessionConnected) return;

                MetaLog.Info("[ClientDispatcher] Reconnection complete");
                ReportRecovered("Reconnected");
            }
            catch (Exception) when (IsOver)
            {
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Reconnection failed: {ex.Message}");
                WaitForNetworkOrGiveUp(ex.Message, ex, transient: IsTransientNetworkError(ex));
            }
        }

        private bool WaitsForNetwork => OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true };

        /// <param name="transient">The next attempt may succeed as things are.</param>
        private void WaitForNetworkOrGiveUp(string? detail, Exception failure, bool transient)
        {
            if (transient && WaitsForNetwork) EnterWaitingForNetwork(detail);
            else ReportReconnectFailure(detail, failure);
        }

        private void ReportReconnectFailure(string? detail, Exception failure)
        {
            lock (_lock)
            {
                ExitWaitingForNetworkLocked();
                _reconnectFailure = failure;
                _startingOver = false;
            }
            EndReportedStall();
            RaiseStatus(ConnectionStatus.Failed, detail);
        }

        // A Restart interrupted by the network is finished by what follows: a plain Resume, or a connect
        // the game asked for. The game is still waiting to be told that it can open its entities.
        internal void ReportRecovered(string detail)
        {
            lock (_lock)
            {
                if (_startingOver) detail = "Session restarted";
                _startingOver = false;
            }
            RaiseStatus(ConnectionStatus.Connected, detail);
        }

        /// <summary>
        /// Runs a session connect and, when the server rejects the credentials, gets new ones and
        /// runs it once more. The common cause is an access token that expired while the app was in
        /// the background or offline. Re-acquiring keeps the same PlayerId (refresh), so the session
        /// and the calls kept for it stay valid.
        /// </summary>
        private async Task<SessionConnectResult> ConnectWithAuthRecoveryAsync(Func<Task<SessionConnectResult>> connect)
        {
            SessionConnectResult result;
            try
            {
                result = await connect();
            }
            catch (Exception ex) when (SharedMeta.Core.Auth.AuthFailureHeuristic.LooksLikeAuthFailure(ex))
            {
                // Pre-0.37.2 servers throw the auth rejection instead of answering with a reason,
                // and some transports raise a 401 client-side before any response exists. Normalize
                // into the structured shape so there is one recovery path below, not two.
                result = new SessionConnectResult
                {
                    Success = false,
                    Error = ex.Message,
                    FailureReason = SessionConnectFailureReason.AuthenticationRequired,
                };
            }

            if (!result.Success
                && result.FailureReason == SessionConnectFailureReason.AuthenticationRequired
                && await TryReacquireCredentialsAsync(result.Error))
                result = await connect();
            return result;
        }

        // The network went away while the credentials were being renewed: they were not refused, so
        // the caller waits for the network instead of giving up the queue. The transport is usually
        // down here, so its state does not tell a refused refresh from a lost network.
        private bool ShouldWaitOutCredentialError(Exception ex)
            => WaitsForNetwork && ClassifyNetworkError(ex) == true;

        // A failure without a reason is an internal server error, not a refusal: the next probe can
        // succeed, so the queue is kept for it.
        private static bool IsInternalServerError(SessionConnectResult result)
            => result.FailureReason == SessionConnectFailureReason.None;

        /// <summary>
        /// Ask the host for fresh credentials after an authentication rejection, then re-dial the
        /// transport. Both halves are required: SignalR resolves its access token during the
        /// connection handshake, not per invocation, so a newly-issued token only reaches the server
        /// on a new connection — invalidating the token source alone would re-run the handshake with
        /// the same dead credential the server just refused.
        /// </summary>
        private async Task<bool> TryReacquireCredentialsAsync(string? detail)
        {
            var handler = AuthRecoveryHandler;
            if (handler == null)
            {
                MetaLog.Warning("[ClientDispatcher] Session reconnect rejected for authentication and no " +
                                "AccessTokenSource is configured — cannot re-acquire a token. Wire " +
                                "MetaClientOptions.AccessTokenSource (and a provider-based connection).");
                return false;
            }

            MetaLog.Info("[ClientDispatcher] Session reconnect rejected for authentication — re-acquiring token");
            try
            {
                // The hook's contract is exception-shaped (shared with the cold-connect path). The
                // message is preserved so a host policy that inspects it sees the server's wording.
                if (!await handler(new InvalidOperationException(
                        detail ?? "Authentication rejected by server")))
                    return false;
            }
            catch (Exception ex) when (!ShouldWaitOutCredentialError(ex))
            {
                MetaLog.Warning($"[ClientDispatcher] Auth recovery handler threw: {ex.Message}");
                return false;
            }

            try
            {
                await _connection.DisconnectAsync();
                await _connection.ConnectAsync();
                return true;
            }
            catch (Exception ex) when (!(WaitsForNetwork && IsTransientNetworkError(ex)))
            {
                MetaLog.Error($"[ClientDispatcher] Transport re-dial after re-auth failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// The server refused to resume the session. Fails the pending calls that cannot outlive it,
        /// asks the game what to do, and executes the chosen action (Reconnect / Restart / Disconnect).
        /// </summary>
        private async Task HandleSessionLostAsync(SessionConnectFailureReason failureReason, string reason)
        {
            MetaLog.Info($"[ClientDispatcher] Session lost on server: {reason}");

            // Capture the old sessionId + subscribed entities BEFORE we reset state.
            Guid oldSessionId;
            List<EntityKey> knownSubscriptions;
            List<string> knownEntityIds;
            lock (_lock)
            {
                oldSessionId = _session.Lost();
                knownSubscriptions = _copies.Open.ToList();
                knownEntityIds = knownSubscriptions.Select(s => s.EntityId).Distinct().ToList();
                _lastAcknowledgedSequence = 0;
            }
            Annotated = null;
            // Session-scoped like the annotation: the next connect re-resolves it, and until then
            // there is no session whose verdict this could be.
            DeepDesyncActive = false;
            SupportsTraceContext = false;

            FailCallsLostWithSession(reason);

            var lost = new SessionLostInfo
            {
                OldSessionId = oldSessionId,
                KnownEntityIds = knownEntityIds,
                FailureReason = failureReason,
                Reason = reason,
            };
            SessionRecoveryAction action;
            try
            {
                action = SessionRecoveryHandler is { } handler
                    ? await handler.OnSessionLostAsync(lost)
                    : DefaultSessionRecoveryHandler.ActionFor(lost);
            }
            catch (Exception ex)
            {
                action = DefaultSessionRecoveryHandler.ActionFor(lost);
                MetaLog.Error($"[ClientDispatcher] SessionRecoveryHandler threw — defaulting to {action}: {ex.Message}");
            }
            if (IsOver) return;

            MetaLog.Info($"[ClientDispatcher] SessionRecoveryAction: {action} (oldSessionId={oldSessionId}, knownEntities={knownEntityIds.Count})");

            switch (action)
            {
                case SessionRecoveryAction.Reconnect:
                    lock (_lock) _session.Owe(knownSubscriptions);
                    await RecoverViaReconnectAsync(knownSubscriptions);
                    break;
                case SessionRecoveryAction.Restart:
                    await RestartAfterSessionLossAsync(reason);
                    break;
                case SessionRecoveryAction.Disconnect:
                    FailHeldAcrossSession($"Session lost: {reason} (recovery: {action})");
                    ReportReconnectFailure("Session lost — recovery disabled", new SessionLostException("Session lost — recovery disabled"));
                    try { await _connection.DisconnectAsync(); } catch { /* best effort */ }
                    break;
            }
        }

        /// <summary>
        /// Keeps the pending calls that may outlive the lost session and fails the others.
        /// </summary>
        private void FailCallsLostWithSession(string reason)
        {
            List<PendingRequest> toFail;
            int keptCount;
            lock (_lock)
            {
                toFail = _calls.HoldLost(SupportsIdempotentCalls ? CallsThatOutliveASession : KeptCalls.None);
                keptCount = _calls.Count;
            }
            if (keptCount > 0)
                MetaLog.Info($"[ClientDispatcher] Keeping {keptCount} call(s) across session loss for the next session");

            foreach (var pending in toFail)
                pending.Fail(new SessionLostException($"Session lost: {reason}"));
            EndReportedStall();
        }

        // Against a server that recognises repeated calls; with any other none does.
        private KeptCalls CallsThatOutliveASession
            => (EffectiveResendIdempotent ? KeptCalls.Idempotent : KeptCalls.None)
               | (HoldsUnsentCalls ? KeptCalls.Unsent : KeptCalls.None);

        /// <summary>
        /// Drops the game's entity connections and API clients and tells the game about each. Called on
        /// <see cref="SessionRecoveryAction.Restart"/> with the transport down. Set by <c>MetaClient</c>.
        /// </summary>
        public Action? DropConnectionsHandler { get; set; }

        /// <summary>
        /// Finds the game's connection to one entity. What it returns drops that connection, unless
        /// another one has replaced it, and tells the game. Set by <c>MetaClient</c>.
        /// </summary>
        internal Func<EntityKey, Action?>? FindConnectionToDrop { get; set; }

        // The server does not serve these any more, and no later session asks for them. Not told, the game
        // would go on showing a state that never changes.
        private async Task DropGivenUpAsync(IReadOnlyCollection<EntityKey> entities)
        {
            if (entities.Count == 0 || FindConnectionToDrop is not { } find) return;
            try
            {
                if (!ImmediateMode) await new GameThreadAwaitable(_gameContext);
                foreach (var key in entities)
                {
                    // Found first: a connection opened again by the game meanwhile is there only after
                    // its entity is marked as open, so what is found now and not open was given up.
                    if (find(key) is not { } drop) continue;
                    lock (_lock) if (_disposed || _copies.IsOpen(key)) continue;
                    drop();
                }
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Dropping {string.Join(", ", entities.Select(k => k.EntityId))} failed: {ex.Message}", ex);
            }
        }

        private async Task RestartAfterSessionLossAsync(string reason)
        {
            lock (_lock)
            {
                _startingOver = true;
                _session.Owe(Array.Empty<EntityKey>());
                ExitWaitingForNetworkLocked();
            }
            RaiseStatus(ConnectionStatus.Disconnected, "Session restart requested");
            try { await _connection.DisconnectAsync(); } catch { /* best effort */ }

            // What follows runs game code, and the transport's thread may have brought us here.
            if (!ImmediateMode) await new GameThreadAwaitable(_gameContext);
            lock (_lock)
            {
                if (_disposed || _turn.IsRevoked) return;
                _copies.ForgetAll();
                _broadcastHandlers.Clear();
            }
            try { DropConnectionsHandler?.Invoke(); }
            catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] DropConnectionsHandler threw: {ex.Message}", ex); }
            // Made while the game was deciding, or by it just now, through clients that are gone.
            FailCallsLostWithSession(reason);

            await RecoverViaReconnectAsync(new List<EntityKey>(), dial: true);
        }

        /// <param name="dial">The transport was disconnected on purpose and has to be connected first.</param>
        private async Task RecoverViaReconnectAsync(IReadOnlyList<EntityKey> knownSubscriptions, bool dial = false)
        {
            // A new session ends it. When that session is given up, the game must again be able to
            // open entities from their checkpoints.
            bool wasColdOffline;
            lock (_lock) wasColdOffline = _isColdOfflineMode;
            try
            {
                // Calls made during a cold offline start or while waiting for the network were made
                // without a session to lose; the new one takes them all the same.
                lock (_lock)
                    if (CallsThatOutliveASession != KeptCalls.None) _calls.BeginHolding();

                // Explicit StartNew: server allocates a fresh SessionId and binds.
                var fresh = await ConnectWithAuthRecoveryAsync(async () =>
                {
                    if (dial && !_connection.IsConnected) await _connection.ConnectAsync();
                    return await ConnectSessionAsync(Guid.Empty, 0, _clientAppVersion, SessionConnectMode.StartNew);
                });
                if (!fresh.Success)
                {
                    MetaLog.Error($"[ClientDispatcher] StartNew after session-loss failed: {fresh.Error}");
                    if (WaitsForNetwork && IsInternalServerError(fresh))
                    {
                        EnterWaitingForNetwork(fresh.Error);
                        return;
                    }
                    lock (_lock)
                    {
                        _session.OweNothing();
                        ExitWaitingForNetworkLocked();
                    }
                    FailHeldAcrossSession($"Session lost; new session failed: {fresh.Error}");
                    ReportReconnectFailure(fresh.Error, new MetaSessionConnectException(fresh.FailureReason, fresh.Error));
                    return;
                }

                if (await SubscribeAndSendKeptAsync(knownSubscriptions, coldOfflineMode: wasColdOffline) != null)
                {
                    const string detail = "Transient subscribe failure while recovering session.";
                    if (!WaitsForNetwork) throw new System.IO.IOException(detail);
                    EnterWaitingForNetwork(detail);
                    return;
                }

                if (!IsSessionConnected)
                {
                    // Dropped while the kept calls were being sent. The drop reported its own status,
                    // and the recovery that follows it sends the rest.
                    lock (_lock) _isColdOfflineMode |= wasColdOffline && !IsSessionConnected;
                    return;
                }

                MetaLog.Info("[ClientDispatcher] Session recovery complete");
                ReportRecovered("Reconnected (new session)");
            }
            catch (Exception) when (IsOver)
            {
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Reconnect recovery failed: {ex.Message}");
                // IsConnected alone does not tell: a polling transport reports connected without having
                // reached the server.
                if (WaitsForNetwork
                    && !(IsSessionConnected && _connection.IsConnected)
                    && IsTransientNetworkError(ex))
                {
                    // The held calls and the owed session stay, so the next
                    // reconnect probe finishes recovery.
                    await DropUnansweredConnectionAsync();
                    lock (_lock) _isColdOfflineMode |= wasColdOffline && !IsSessionConnected;
                    EnterWaitingForNetwork(ex.Message);
                    return;
                }
                lock (_lock)
                {
                    _session.OweNothing();
                    ExitWaitingForNetworkLocked();
                }
                FailHeldAcrossSession($"Session lost; recovery failed: {ex.Message}");
                // Calls already renumbered into the new session must still pass through it in order,
                // or the hole they leave holds every later call.
                if (_connection.IsConnected)
                {
                    try { await SendHeldAcrossSessionAsync(); }
                    catch (Exception sendEx) { MetaLog.Warning($"[ClientDispatcher] Sending kept calls failed: {sendEx.Message}"); }
                }
                ReportReconnectFailure(ex.Message, ex);
            }
        }

        /// <summary>
        /// Subscribes the entities a new session needs and sends the calls kept for it. When those
        /// calls cannot be sent yet, the session is given up and they stay for the next one.
        /// </summary>
        /// <param name="coldOfflineMode">Whether the game opens entities from their checkpoints after the session is given up.</param>
        /// <returns>Null, or for a session given up the entities the server could not load; empty when it did not answer.</returns>
        private async Task<List<EntityKey>?> SubscribeAndSendKeptAsync(IReadOnlyList<EntityKey> knownSubscriptions, bool coldOfflineMode)
        {
            var toResubscribe = CollectResubscribeTargets(knownSubscriptions);
            var (unanswered, unavailable) = await ResubscribeAsRefreshedAsync(toResubscribe);

            // One entity the server cannot load right now costs the session only when offline
            // mode holds calls for it: sent without a subscription they would be refused and
            // lost. Otherwise the other entities keep playing and this one is asked for again.
            if (OfflineOptions != null && _offlineAllowed && (unanswered.Count > 0 || HasHeldCallsFor(unavailable)))
            {
                await AbandonUnsentSessionAsync(toResubscribe, coldOfflineMode);
                return unavailable;
            }
            // Not forgotten: a session that is lost again already is refused every entity, and the
            // notice about it can come after the refusals. The next one needs them all.
            RequestReload(unavailable.Concat(unanswered), withLinked: false);

            // A resubscribe lost to the transport: the kept calls wait, and the Resume that
            // follows the reconnect sends them. Sent now they would only be refused as not
            // subscribed. Over a live connection they go out — refused in order, not stranded.
            if (unanswered.Count == 0 || _connection.IsConnected)
                await SendHeldAcrossSessionAsync();

            await FinishDrainAsync();
            return null;
        }

        /// <summary>
        /// The entities a new session needs: the ones the player has open, plus the ones subscribed
        /// only to send calls kept for them.
        /// </summary>
        private List<EntityKey> CollectResubscribeTargets(
            IReadOnlyList<EntityKey> knownSubscriptions)
        {
            lock (_lock)
            {
                _copies.EndAllDraining();
                var targets = knownSubscriptions.Where(_copies.IsOpen).Union(_copies.Open).ToList();
                foreach (var call in _calls.InSession)
                    if (call.Wait == SendWait.Resubscribe && !_copies.IsOpen(call.Key) && _copies.BeginDraining(call.Key))
                        targets.Add(call.Key);
                return targets;
            }
        }

        /// <summary>
        /// Gives up a new session whose kept calls were not sent yet and keeps them for the next one.
        /// The session is closed on the server too: replaced later, it would send a supersede
        /// notification to this live connection.
        /// </summary>
        private async Task AbandonUnsentSessionAsync(List<EntityKey> resubscribeNext, bool coldOfflineMode)
        {
            lock (_lock)
            {
                // A call without a key made meanwhile may outlive the session only when unsent calls
                // are held; otherwise it stays pending and fails with the session.
                _calls.HoldUnsubscribed(unkeyed: (CallsThatOutliveASession & KeptCalls.Unsent) != 0);
                _session.Lost();
                _session.Owe(resubscribeNext);
                _isColdOfflineMode = coldOfflineMode;
            }

            if (_connection.IsConnected)
            {
                try { await _connection.GracefulDisconnectAsync(); }
                catch { /* best effort */ }
            }
        }

        /// <summary>
        /// Ends the subscriptions opened only to send kept calls and removes a fully sent WAL.
        /// </summary>
        private async Task FinishDrainAsync()
        {
            List<EntityKey> drainOnly;
            lock (_lock) drainOnly = _copies.Draining.ToList();
            var deadline = DateTime.UtcNow + DrainAnswerTimeout;
            foreach (var key in drainOnly)
            {
                // A call answered "retry later" is sent again and needs the subscription; without it
                // the server would refuse the call for good.
                List<PendingRequest> unanswered;
                lock (_lock) unanswered = _calls.InSession.Where(p => p.Key == key).ToList();
                if (unanswered.Count > 0 && !await WaitAnsweredAsync(unanswered, deadline)) continue;

                if (!IsSessionConnected || !_connection.IsConnected) return;

                var unsubscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    // The game is opening it: the server may have run that subscribe already, and an
                    // unsubscribe now would end it. If it fails, the next recovery closes this one.
                    if (_copies.IsOpening(key)) continue;
                    // Not in the set any more: the game opened and closed it, and unsubscribed itself.
                    if (!_copies.EndDraining(key) || _copies.IsOpen(key)) continue;
                    _drainUnsubscribes[key] = unsubscribed.Task;
                }
                try { await _connection.UnsubscribeAsync(key.EntityId, ClientStateTypeId(key.StateTypeName)); }
                catch { /* best effort */ }
                finally
                {
                    lock (_lock) _drainUnsubscribes.Remove(key);
                    unsubscribed.TrySetResult(true);
                }
            }

            Journal.DeleteIfAllSettled();
        }

        // The server may have created the session and only its answer got lost. The next StartNew then
        // replaces that session, and its supersede notification, delivered to this same connection,
        // would read as another device taking over. A new connection does not receive it.
        private async Task DropUnansweredConnectionAsync()
        {
            if (!_connection.IsConnected) return;
            async Task DisconnectAsync()
            {
                try { await _connection.DisconnectAsync(); } catch { /* best effort */ }
            }
            await Task.WhenAny(DisconnectAsync(), Task.Delay(TimeSpan.FromSeconds(3)));
        }

        /// <summary>
        /// Sends the calls kept across the lost session, now that their entities are
        /// subscribed again. They hold the lowest request ids of the new session, so the server
        /// applies them before anything the game called since. A call whose entity could not be
        /// resubscribed still goes out: the session answers it with an error in its turn, which a
        /// local failure would leave as a hole that holds every later call.
        /// </summary>
        private async Task SendHeldAcrossSessionAsync()
        {
            int held;
            lock (_lock) held = _calls.QueueResubscribed();
            if (held == 0) return;
            MetaLog.Info($"[ClientDispatcher] Resending {held} call(s) kept from the lost session");
            await PumpSendQueueAsync();
        }

        /// <summary>
        /// Fails calls kept from a lost session that no new session has taken yet. Calls
        /// already renumbered into one hold its request ids and must pass through it instead.
        /// </summary>
        private void FailHeldAcrossSession(string reason)
        {
            List<PendingRequest> toFail;
            lock (_lock) toFail = _calls.TakeHeld();
            foreach (var p in toFail)
                p.Fail(new SessionLostException(reason));
        }

        /// <summary>
        /// Installs the snapshots of Refreshed <paramref name="verdicts"/> and runs on them the pending
        /// Optimistic calls they do not contain, in the order the server applies them.
        /// </summary>
        /// <param name="asked">Taken before the server was asked for the snapshots.</param>
        /// <param name="lastDispatchedRequestId">What the session had run when it took the snapshot.</param>
        /// <param name="hold">Keeps delivery stopped; released with the installation.</param>
        /// <param name="knownWhenAsked">
        /// The entity's sequence the client had when it asked for the snapshot, when something could be
        /// delivered since. A snapshot without it is not installed, and the entity is reloaded again.
        /// </param>
        /// <param name="predictAgain">False for a session that never had calls.</param>
        /// <param name="beforePredicting">Applies what the server sequenced after the snapshots and before the pending calls.</param>
        private async Task InstallSnapshotsAsync(
            List<SubscriptionResult> verdicts,
            SnapshotRequest asked,
            Func<SubscriptionResult, long> lastDispatchedRequestId,
            DeliveryHold hold,
            Func<SubscriptionResult, long>? knownWhenAsked = null,
            bool predictAgain = true,
            Action? beforePredicting = null)
        {
            // Not installed and asked for again. The server counts a snapshot as received: it leaves out
            // the broadcasts that are in it.
            var overtaken = new HashSet<EntityKey>();
            await _installGate.WaitAsync();
            try
            {
                // Begun before the hold, on another thread. Its change can be in the snapshot, and it
                // must not land on the new copy.
                await _ordering.WhenDeliveryEnds();
                // A reconnect or a notice starts this on the transport's thread, while it replaces
                // states and runs game code that the game may be calling at the same moment.
                if (!ImmediateMode) await new GameThreadAwaitable(_gameContext);
                List<SubscriptionResult> current;
                List<SubscriptionResult> refreshed;
                lock (_lock)
                {
                    if (_disposed) return;
                    if (asked.Era != _copies.Era)
                    {
                        // The request can have reached the server in the new session all the same.
                        overtaken.UnionWith(verdicts
                            .Where(v => v.Status == SubscriptionStatus.Refreshed && v.StateTypeName.Length > 0)
                            .Select(EntityKey.Of));
                        return;
                    }
                    if (knownWhenAsked != null)
                        foreach (var v in verdicts)
                            if (_copies.IsOvertaken(v, knownWhenAsked(v))) overtaken.Add(EntityKey.Of(v));
                    // Closed by the game while the snapshot was on its way, or newer already.
                    current = verdicts
                        .Where(v => v.StateTypeName.Length == 0 || _copies.IsFollowed(EntityKey.Of(v)))
                        .Where(v => !overtaken.Contains(EntityKey.Of(v)))
                        .Where(v => v.Status != SubscriptionStatus.Refreshed || !_copies.HasNewer(v, asked))
                        .ToList();
                    refreshed = current.Where(v => v.Status == SubscriptionStatus.Refreshed && v.StateTypeName.Length > 0).ToList();
                    foreach (var v in current)
                    {
                        if (v.Status == SubscriptionStatus.Failed || v.StateTypeName.Length == 0) continue;
                        if (v.Status == SubscriptionStatus.Refreshed) InstallLocked(v, asked);
                        else _copies.Find(EntityKey.Of(v))?.Advance(v.EntitySequenceNumber);
                    }
                }
                LogDiag($"INSTALL ticket={asked.Ticket} {string.Join(", ", refreshed.Select(v => $"{v.EntityId} ({v.StateTypeName}) entitySeq={v.EntitySequenceNumber}"))}"
                    + (overtaken.Count > 0 ? $"; overtaken: {string.Join(", ", overtaken)}" : ""));
                foreach (var v in refreshed)
                {
                    Journal.SettleUpTo(v.EntityId, v.StateTypeName, v.AppliedCallCounter);
                    TrySaveServerSnapshotCheckpoint(v);
                }
                await ApplyVerdictsAsync(current, Installing, hold, () =>
                {
                    beforePredicting?.Invoke();
                    if (predictAgain && SupportsIdempotentCalls) PredictPendingCallsOn(refreshed, asked, lastDispatchedRequestId);
                });
            }
            finally
            {
                _installGate.Release();
                if (overtaken.Count > 0) RequestReload(overtaken, withLinked: true);
            }

            // The configs of the snapshots are loaded before it, while the game goes on: it calls
            // methods on the old copy, and it can close the entity.
            bool Installing(SubscriptionResult v)
            {
                lock (_lock)
                {
                    if (!_copies.IsInstalled(v, asked)) return false;
                    var copy = _copies.Find(EntityKey.Of(v))!;
                    // A hold ends early when the connection is lost.
                    if (_copies.IsOvertaken(v, v.EntitySequenceNumber))
                    {
                        copy.Reject();
                        overtaken.Add(EntityKey.Of(v));
                        return false;
                    }
                    copy.PutInPlace(_calls.LastEnqueueSeq);
                    return true;
                }
            }
        }

        private void InstallLocked(SubscriptionResult snapshot, SnapshotRequest asked)
            => _calls.RaiseCallCounter(_copies.Install(snapshot, asked, _calls.LastEnqueueSeq).LatestCall);

        /// <summary>The answer to a subscribe as the verdict a Resume would give.</summary>
        private static SubscriptionResult RefreshedBy(EntityKey key, ConnectionSubscribeResult answer) => new()
        {
            EntityId = key.EntityId,
            StateTypeName = key.StateTypeName,
            Status = SubscriptionStatus.Refreshed,
            EntitySequenceNumber = answer.EntitySequenceNumber,
            StateBytes = answer.StateBytes,
            OptimisticRandomBytes = answer.OptimisticRandomBytes,
            NamedRandomsBytes = answer.NamedRandomsBytes,
            ConfigVersions = answer.ConfigVersions,
            // The verdict replaces the entity's overlay; dropping it would clear it.
            AugmentedCapabilities = answer.AugmentedCapabilities,
            AppliedCallCounter = answer.AppliedCallCounter,
            LastClientTimeTicks = answer.LastClientTimeTicks,
            AppliedCrossCalls = answer.AppliedCrossCalls,
        };

        private static ReplacedEntity ReplacedBy(SubscriptionResult snapshot, long lastDispatchedRequestId, long installedAtSeq) => new()
        {
            Key = EntityKey.Of(snapshot),
            LastDispatchedRequestId = lastDispatchedRequestId,
            AppliedCallCounter = snapshot.AppliedCallCounter,
            LastClientTimeTicks = snapshot.LastClientTimeTicks,
            CrossCalls = snapshot.AppliedCrossCalls,
            InstalledAtSeq = installedAtSeq,
        };

        // The snapshots erased the predictions of the pending calls.
        private void PredictPendingCallsOn(List<SubscriptionResult> refreshed, SnapshotRequest asked, Func<SubscriptionResult, long> lastDispatchedRequestId)
        {
            PredictionRebuild rebuild;
            var disordered = new HashSet<EntityKey>();
            lock (_lock)
            {
                var replaced = refreshed.Where(v => _copies.IsInstalled(v, asked))
                    .Select(v => ReplacedBy(v, lastDispatchedRequestId(v), _copies.Find(EntityKey.Of(v))!.InstalledAtSeq))
                    .ToList();
                if (replaced.Count == 0) return;
                rebuild = PrepareRebuildLocked(replaced);
                if (!rebuild.HasWork) return;

                // Made on the new copy already, by a handler of a missed broadcast: it ran before the
                // older calls that follow now.
                foreach (var entity in replaced)
                    foreach (var call in _calls.InSessionOrAnsweredMeanwhile)
                        if (call.IsOptimistic && call.EnqueueSeq > entity.InstalledAtSeq && call.Entities.Contains(entity.Key))
                            disordered.Add(entity.Key);
            }
            MetaLog.Info($"[ClientDispatcher] Re-predicting pending calls on the snapshots of {string.Join(", ", refreshed.Select(v => v.EntityId))}");
            var handler = RepredictHandler;
            rebuild.Run(handler == null ? null : new RepredictCall(handler.Invoke));
            if (disordered.Count > 0) RequestReload(disordered, withLinked: true);
        }

        /// <summary>Continues on the context's thread; at once when already there or without a context.</summary>
        private readonly struct GameThreadAwaitable : System.Runtime.CompilerServices.INotifyCompletion
        {
            private readonly SynchronizationContext? _context;

            public GameThreadAwaitable(SynchronizationContext? context) => _context = context;

            public GameThreadAwaitable GetAwaiter() => this;
            public bool IsCompleted => _context == null || SynchronizationContext.Current == _context;
            public void OnCompleted(Action continuation) => _context!.Post(static c => ((Action)c!)(), continuation);
            public void GetResult() { }
        }

        private PredictionRebuild PrepareRebuildLocked(IReadOnlyList<ReplacedEntity> replaced)
        {
            var calls = _calls.InSessionOrAnsweredMeanwhile.OrderBy(p => p.EnqueueSeq).ToList();
            var restamped = new HashSet<PendingRequest>();
            foreach (var entity in replaced)
            {
                entity.IsOpen = _copies.IsOpen(entity.Key);
                entity.Missing.UnionWith(PrepareRepredictionLocked(
                    entity.Key,
                    calls.Where(p => p.EnqueueSeq <= entity.InstalledAtSeq),
                    entity.LastDispatchedRequestId, entity.AppliedCallCounter, entity.LastClientTimeTicks,
                    restamped));
            }
            return NewRebuild(replaced, calls, restamped);
        }

        // For an entity opened from its saved copy while offline. Every call above the copy's counter is
        // still here, held or pending; none is answered before the network returns.
        // The other entities may be on older or newer copies of theirs, or not open.
        private PredictionRebuild PrepareColdRebuildLocked(EntityKey key, OfflineEntityCheckpoint checkpoint)
        {
            var calls = _calls.All.OrderBy(p => p.EnqueueSeq).ToList();
            var entity = new ReplacedEntity
            {
                Key = key,
                AppliedCallCounter = checkpoint.AppliedCallCounter,
                CrossCalls = checkpoint.AppliedCrossCalls,
                InstalledAtSeq = _calls.LastEnqueueSeq,
                IsOpen = true,
            };
            var copy = _copies.OpenSaved(key, checkpoint, _calls.LastEnqueueSeq);
            foreach (var p in calls)
            {
                if (!p.IsOptimistic || p.CallCounter == 0 || !p.Entities.Contains(key)) continue;
                copy.NoteCall(p.CallCounter);
                if (p.Key == key && !entity.Contains(p))
                    entity.Missing.Add(p);
            }
            return NewRebuild(new[] { entity }, calls, new HashSet<PendingRequest>(), fromSavedCopy: true);
        }

        private PredictionRebuild NewRebuild(IReadOnlyList<ReplacedEntity> replaced, List<PendingRequest> calls,
            HashSet<PendingRequest> restamped, bool fromSavedCopy = false)
            => new(
                replaced,
                calls.Where(p => p.IsOptimistic).ToList(),
                restamped,
                key => { lock (_lock) return _copies.IsOpen(key); },
                id => CapabilitiesGate.TranslateServerToClient(Annotated, id),
                // The first session replaces every open copy by a snapshot anyway.
                fromSavedCopy ? _ => { } : FinishRebuild,
                fromSavedCopy);

        private void NoteInCopiesLocked(PendingRequest call)
        {
            foreach (var key in call.Entities) _copies.Find(key)?.NoteCall(call.CallCounter);
        }

        private void FinishRebuild(PredictionRebuild rebuild)
        {
            lock (_lock)
                foreach (var call in rebuild.Calls)
                    if (call.CallCounter > 0) NoteInCopiesLocked(call);
            // On the new state a call can do something else to the other entities.
            Journal.UpdateCrossCalls(rebuild.Calls
                .Where(call => call.CallCounter > 0 && call.CrossCalls != null)
                .Select(call => (call.CallCounter, ToWalCrossCalls(call.CrossCalls)!))
                .ToList());

            // Calls are answered in order, so after the last one a single reload covers them all.
            var lastUnclear = new Dictionary<EntityKey, PendingRequest>();
            foreach (var (call, unclear) in rebuild.UnclearUntilAnswered)
                // The others were computed from the answer that is not known here.
                foreach (var key in call.Entities.Append(unclear))
                    if (!lastUnclear.TryGetValue(key, out var last) || call.EnqueueSeq > last.EnqueueSeq) lastUnclear[key] = call;
            var reload = new HashSet<EntityKey>();
            foreach (var (key, call) in lastUnclear)
            {
                lock (_lock) (call.ReloadWhenAnswered ??= new HashSet<EntityKey>()).Add(key);
                // Answered meanwhile, so nobody would look at it any more.
                if (call.Tcs.Task.IsCompleted) reload.Add(key);
            }
            if (reload.Count > 0) RequestReload(reload, withLinked: false);
            if (rebuild.Stale.Count == 0) return;
            MetaLog.Info($"[ClientDispatcher] Pending calls went another way on the new state; reloading {string.Join(", ", rebuild.Stale.Select(k => k.EntityId))}");
            RequestReload(rebuild.Stale, withLinked: true);
        }

        private static List<OfflineWalCrossCall>? ToWalCrossCalls(IReadOnlyList<CrossEntityLocalResult>? calls)
            => calls?.Select(c => new OfflineWalCrossCall
            {
                Path = c.Path,
                EntityId = c.EntityId,
                StateTypeName = c.StateTypeName,
                MethodId = c.MethodId,
                ArgsBytes = c.ArgsBytes,
                ResultBytes = c.ResultBytes,
            }).ToList();

        private static List<CrossEntityLocalResult>? FromWalCrossCalls(List<OfflineWalCrossCall>? calls)
            => calls?.Select(c => new CrossEntityLocalResult
            {
                Path = c.Path,
                EntityId = c.EntityId,
                StateTypeName = c.StateTypeName,
                MethodId = c.MethodId,
                ArgsBytes = c.ArgsBytes,
                ResultBytes = c.ResultBytes,
            }).ToList();

        /// <summary>
        /// Picks the Optimistic <paramref name="calls"/> of the entity that its new snapshot does not
        /// contain, in the order the server applies them: a call above
        /// <paramref name="lastDispatchedRequestId"/> never reached the entity, and one with a key at or
        /// below <paramref name="appliedCallCounter"/> is in the snapshot already.
        /// </summary>
        /// <remarks>
        /// Calls not sent in this session yet get the time the server will run them at. One that allows
        /// offline play keeps the time of idempotent calls, except that it accepts none older than its
        /// window and none earlier than the player's previous call to the entity
        /// (<paramref name="lastClientTimeTicks"/>, from any device). A Server call always runs at the
        /// current time, so the Optimistic calls queued behind it do too.
        /// </remarks>
        private List<PendingRequest> PrepareRepredictionLocked(
            EntityKey key,
            IEnumerable<PendingRequest> calls,
            long lastDispatchedRequestId,
            long appliedCallCounter,
            long lastClientTimeTicks,
            HashSet<PendingRequest> restamped)
        {
            var notInSnapshot = calls
                .Where(p => p.Key == key
                    && p.RequestId > lastDispatchedRequestId
                    && !(p.CallCounter > 0 && p.CallCounter <= appliedCallCounter))
                .OrderBy(p => p.RequestId)
                .ToList();
            var toRun = new List<PendingRequest>(notInSnapshot.Count);
            var now = ServerTimeTicks;
            var copy = _copies.Find(key);
            var offlineWindowTicks = _offlineReplayWindowTicks;
            long minAllowedTicks = lastClientTimeTicks;
            foreach (var p in notInSnapshot)
            {
                // Once sent, a copy with the old time may be waiting on the server.
                if (!p.SentInSession && (p.IsOptimistic || offlineWindowTicks > 0))
                {
                    var keepsTime = p.IsOptimistic && offlineWindowTicks > 0 && p.CallCounter > 0 && p.ServerTimeTicks > 0;
                    // Not above now: a fast device clock would go past the server's MaxClientTimeSkew.
                    var ticks = keepsTime
                        ? Math.Max(Math.Min(p.ServerTimeTicks, now), now - offlineWindowTicks)
                        : now;
                    ticks = Math.Max(ticks, minAllowedTicks);
                    if (ticks != p.ServerTimeTicks) restamped.Add(p);
                    p.ServerTimeTicks = ticks;
                    Journal.RestampLocked(p.CallCounter, ticks);
                }
                minAllowedTicks = Math.Max(minAllowedTicks, Math.Min(p.ServerTimeTicks, now));
                if (!p.IsOptimistic) continue;

                p.WasRepredicted = true;
                p.Debug = null;
                copy?.NoteCall(p.CallCounter);
                toRun.Add(p);
            }
            return toRun;
        }

        /// <summary>
        /// Subscribes again to each (entityId, stateTypeName) and installs every returned snapshot
        /// through <see cref="OnSubscriptionsReclaimed"/> as a Refreshed verdict — the same path a
        /// Resume's verdicts take — replacing the local view of those entities.
        /// </summary>
        /// <returns>
        /// Unanswered: the entities whose subscribe failed in the transport; the server may have run it.
        /// Unavailable: the ones the server answered it cannot serve now, without refusing them for good.
        /// Both are still tracked as subscribed; the caller decides whether to retry or to drop them.
        /// </returns>
        private async Task<(List<EntityKey> Unanswered, List<EntityKey> Unavailable)> ResubscribeAsRefreshedAsync(IReadOnlyList<EntityKey> subscriptions)
        {
            SnapshotRequest asked;
            lock (_lock)
            {
                asked = _copies.AskForSnapshots();
                _calls.BeginSnapshot();
            }
            try
            {
                var fetched = new Dictionary<EntityKey, FetchedSnapshot>();
                var (unanswered, unavailable) = await FetchSnapshotsOfOneMomentAsync(subscriptions, fetched);
                if (fetched.Count == 0) return (unanswered, unavailable);

                // Not from the start: an entity the server fails to load would stop the whole session
                // for as long. These have just answered.
                var hold = new DeliveryHold(this);
                lock (_lock) _reloadHolds.Add(hold);
                try
                {
                    await _ordering.WhenDeliveryEnds();
                    List<EntityKey> overtaken;
                    lock (_lock) overtaken = fetched.Where(f => _copies.IsOvertaken(f.Value.Verdict, f.Value.KnownWhenAsked)).Select(f => f.Key).ToList();
                    if (overtaken.Count > 0)
                    {
                        var (lost, missed) = await FetchSnapshotsOfOneMomentAsync(overtaken, fetched);
                        unanswered.AddRange(lost);
                        unavailable.AddRange(missed);
                    }
                    await InstallSnapshotsAsync(
                        fetched.Values.Select(s => s.Verdict).ToList(), asked,
                        v => fetched[EntityKey.Of(v)].LastDispatchedRequestId, hold, v => fetched[EntityKey.Of(v)].KnownWhenAsked);
                }
                finally
                {
                    hold.Release();
                    lock (_lock) _reloadHolds.Remove(hold);
                    Drain();
                }
                return (unanswered, unavailable);
            }
            finally
            {
                lock (_lock) _calls.EndSnapshot();
            }
        }

        private const int SnapshotsOfOneMomentAttempts = 5;

        private sealed class FetchedSnapshot
        {
            public FetchedSnapshot(SubscriptionResult verdict, long lastDispatchedRequestId, int order, long knownWhenAsked)
            {
                Verdict = verdict;
                LastDispatchedRequestId = lastDispatchedRequestId;
                Order = order;
                KnownWhenAsked = knownWhenAsked;
            }

            public SubscriptionResult Verdict { get; }
            public long LastDispatchedRequestId { get; }
            public int Order { get; }
            public long KnownWhenAsked { get; }
        }

        private async Task<(List<EntityKey> Unanswered, List<EntityKey> Unavailable)> FetchSnapshotsOfOneMomentAsync(
            IReadOnlyList<EntityKey> subscriptions,
            Dictionary<EntityKey, FetchedSnapshot> fetched)
        {
            var (unanswered, unavailable) = await FetchSnapshotsAsync(subscriptions, fetched);
            for (int attempt = 0; attempt < SnapshotsOfOneMomentAttempts; attempt++)
            {
                List<EntityKey> behind;
                lock (_lock) behind = SnapshotsBehindLocked(fetched);
                if (behind.Count == 0) break;
                var (lost, missed) = await FetchSnapshotsAsync(behind, fetched);
                unanswered.AddRange(lost);
                unavailable.AddRange(missed);
            }
            return (unanswered, unavailable);
        }

        // Between two subscribes the session can run a call that changes both entities. Predicted from
        // its record on the older snapshot, the call could do something else there than it did on the
        // server, so that entity is asked for again.
        private List<EntityKey> SnapshotsBehindLocked(
            Dictionary<EntityKey, FetchedSnapshot> fetched)
        {
            var behind = new List<EntityKey>();
            foreach (var call in _calls.InSessionOrAnsweredMeanwhile)
            {
                if (call.CrossCalls is not { Count: > 0 }) continue;
                int latest = 0;
                foreach (var key in call.Entities)
                    if (fetched.TryGetValue(key, out var snapshot) && ShowsCall(snapshot, call)) latest = Math.Max(latest, snapshot.Order);
                foreach (var key in call.Entities)
                    if (fetched.TryGetValue(key, out var snapshot) && snapshot.Order < latest && !ShowsCall(snapshot, call)
                        && !behind.Contains(key)) behind.Add(key);
            }
            return behind;
        }

        // Finished by the session, or a part of it is in the snapshot.
        private static bool ShowsCall(FetchedSnapshot snapshot, PendingRequest call)
            => snapshot.LastDispatchedRequestId >= call.RequestId
               || (call.CallCounter > 0 && (snapshot.Verdict.AppliedCallCounter >= call.CallCounter
                                            || snapshot.Verdict.AppliedCrossCalls?.CallCounter >= call.CallCounter));

        private async Task<(List<EntityKey> Unanswered, List<EntityKey> Unavailable)> FetchSnapshotsAsync(
            IReadOnlyList<EntityKey> subscriptions,
            Dictionary<EntityKey, FetchedSnapshot> fetched)
        {
            var unanswered = new List<EntityKey>();
            var unavailable = new List<EntityKey>();
            foreach (var key in subscriptions)
            {
                try
                {
                    long knownWhenAsked;
                    lock (_lock) knownWhenAsked = _copies.Find(key)?.Sequence ?? 0;
                    var sub = await _connection.SubscribeAsync(key.EntityId, ClientStateTypeId(key.StateTypeName));
                    if (sub.Success)
                    {
                        var order = fetched.Count == 0 ? 1 : fetched.Values.Max(s => s.Order) + 1;
                        fetched[key] = new FetchedSnapshot(RefreshedBy(key, sub), sub.LastDispatchedRequestId, order, knownWhenAsked);
                        LogDiag($"SNAPSHOT entity={key} entitySeq={sub.EntitySequenceNumber} known={knownWhenAsked} lastReq={sub.LastDispatchedRequestId}");
                        MetaLog.Info($"[ClientDispatcher] Re-subscribed to {key.EntityId}");
                        continue;
                    }
                    LogDiag($"NO_SNAPSHOT entity={key} permanent={sub.IsPermanentFailure} {sub.Error}");
                    if (sub.IsPermanentFailure || sub.FeatureRequirement != null)
                    {
                        // Access denied, unknown entity or state type, breaking schema. Asked for again
                        // with every session, the entity and its calls would never be done.
                        MetaLog.Error($"[ClientDispatcher] Permanently refused re-subscribe to {key.EntityId}: {sub.Error}");
                        lock (_lock) _copies.Forget(key);
                        fetched.Remove(key);
                        DropCallsToRefusedEntity(key, sub.Error ?? "Entity subscribe refused");
                        _ = DropGivenUpAsync(new[] { key });
                        continue;
                    }
                    // Silo restart, Orleans timeout, storage error — or any refusal by a server
                    // that does not report IsPermanentFailure.
                    unavailable.Add(key);
                    MetaLog.Error($"[ClientDispatcher] Failed to re-subscribe to {key.EntityId}: {sub.Error}");
                }
                catch (Exception ex)
                {
                    unanswered.Add(key);
                    MetaLog.Error($"[ClientDispatcher] Failed to re-subscribe to {key.EntityId}: {ex.Message}");
                }
            }

            return (unanswered, unavailable);
        }

        private bool HasHeldCallsFor(List<EntityKey> entities)
        {
            if (entities.Count == 0) return false;
            lock (_lock) return _calls.InSession.Any(p => p.Wait == SendWait.Resubscribe && entities.Contains(p.Key));
        }

        private void ReloadLostSubscription(SubscriptionLostNotice lost)
        {
            var stateTypeName = StateTypeNameFromServer(lost.StateTypeId);
            if (stateTypeName == null)
            {
                MetaLog.Error($"[ClientDispatcher] Server lost the subscription to {lost.EntityId}, state type id {lost.StateTypeId} unknown to this client — cannot reload it");
                return;
            }
            MetaLog.Warning($"[ClientDispatcher] Server lost the subscription to {lost.EntityId} ({stateTypeName}) — reloading its state");
            RequestReload(new[] { new EntityKey(lost.EntityId, stateTypeName) }, withLinked: false);
        }

        private bool _reloadLoopRunning;

        private void RequestReload(IEnumerable<EntityKey> entities, bool withLinked)
        {
            lock (_lock)
                foreach (var key in entities) _copies.RequestReload(key, withLinked);
            EnsureReloadLoop();
        }

        private void EnsureReloadLoop()
        {
            lock (_lock)
            {
                if (_reloadLoopRunning || !_copies.AnyReload || _disposed || _sessionHolds.Count > 0) return;
                _reloadLoopRunning = true;
            }
            _ = RunReloadLoopAsync();
        }

        private async Task RunReloadLoopAsync()
        {
            // Entities the server keeps failing to load.
            var attempts = new Dictionary<EntityKey, int>();
            for (int round = 1; ; round++)
            {
                List<EntityKey> toReload;
                CancellationToken token;
                lock (_lock)
                {
                    if (round > ReloadRounds && _copies.AnyReload)
                        MetaLog.Error($"[ClientDispatcher] Reloading {string.Join(", ", _copies.LeaveReloadsToResume().Select(k => k.EntityId))} did not settle; their state may differ from the server's until the next reconnect");
                    toReload = _copies.ToReload(_calls.InSession);
                    // Whatever is left when the connection is down gets its snapshot on Resume, and an
                    // entity being opened is reloaded after that: now there is no copy to replace.
                    if (toReload.Count == 0 || _disposed || !IsSessionConnected || !_connection.IsConnected || _sessionHolds.Count > 0)
                    {
                        _reloadLoopRunning = false;
                        return;
                    }
                    token = _lifetime.Token;
                }

                try
                {
                    var (unanswered, unavailable) = await ResubscribeAsRefreshedAsync(toReload);
                    // An earlier snapshot of the same round may have been installed.
                    RequestReload(unanswered, withLinked: false);
                    // The request often comes from the very failure that makes the entity unreachable
                    // for a while. Giving up at once would leave it without updates.
                    int longestWait = unanswered.Count == 0 ? 0 : 1;
                    var givenUp = new List<EntityKey>();
                    lock (_lock)
                    {
                        foreach (var key in unavailable)
                        {
                            // Only connected to one that has to be reloaded; it still has its subscription.
                            if (!_copies.NeedsReload(key)) continue;
                            attempts.TryGetValue(key, out var attempt);
                            attempts[key] = ++attempt;
                            if (attempt < LostSubscriptionReloadAttempts)
                            {
                                longestWait = Math.Max(longestWait, attempt);
                                continue;
                            }
                            // The server holds no subscription for it. Claimed on the next Resume it would
                            // fail the whole reclaim and send the session into recovery again.
                            _copies.Forget(key);
                            givenUp.Add(key);
                        }
                    }
                    if (givenUp.Count > 0)
                        MetaLog.Error($"[ClientDispatcher] Giving up {string.Join(", ", givenUp.Select(k => k.EntityId))} after {LostSubscriptionReloadAttempts} attempts to reload; the game has to open it again");
                    _ = DropGivenUpAsync(givenUp);
                    if (longestWait == 0) continue;
                    var delayMs = ConnectionHealthOptions.RetryIntervalMs > 0 ? ConnectionHealthOptions.RetryIntervalMs : 1000;
                    await Task.Delay(delayMs * Math.Min(longestWait, 5), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // A new session subscribes on its own.
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] Reloading {string.Join(", ", toReload.Select(k => k.EntityId))} failed: {ex.Message}", ex);
                    lock (_lock) _copies.CancelReloads(toReload);
                }
            }
        }

        private const int LostSubscriptionReloadAttempts = 10;
        // Each round normally settles what it was started for. The limit only stops predictions that
        // never agree with the server from reloading forever.
        private const int ReloadRounds = 50;

        // The reason arrives as text on every transport, so a takeover is recognised by the server's
        // wording. Only at the start: other reasons quote entity ids and errors.
        private void HandleSessionTerminated(string reason)
        {
            if (reason.StartsWith("Session superseded", StringComparison.OrdinalIgnoreCase)) HandleSuperseded(reason);
            else HandleRequireSessionReconnect(reason);
        }

        /// <param name="ofSession">The session that was refused; null when the transport reports the end of the current one.</param>
        private void HandleSuperseded(string reason, Guid? ofSession = null)
        {
            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                if (ofSession is { } session && !IsCurrentSessionLocked(session)) return;
                if (_disposed) return;
                if (!_session.TryTakeOver(out var ownNotice))
                {
                    if (ownNotice) MetaLog.Info("[ClientDispatcher] Ignoring self-supersede notification from our own session restart.");
                    return;
                }
                _turn.Revoke();

                MetaLog.Warning($"[ClientDispatcher] Session terminated: {reason}");
                _copies.ForgetAll();
                _heldBy = null;
                _ordering.Reset(1);
                ExitWaitingForNetworkLocked();
                _startingOver = false;

                pendingToFail = _calls.TakeAll();
            }

            // Offline progress must not be lost silently.
            foreach (var entry in Journal.DeleteAll())
                NotifyWalEntryDropped(entry.EntityId, entry.MethodId, reason);

            foreach (var pending in pendingToFail)
                pending.Fail(new InvalidOperationException($"Session terminated: {reason}"));

            EndReportedStall();
            if (!_disposed) NotifyEach(OnSessionSuperseded, h => h(reason), nameof(OnSessionSuperseded));
        }

        private RpcCallRequest? TryBuildRequestForSend(PendingRequest pending, out Guid sessionId)
        {
            long ack;
            lock (_lock)
            {
                sessionId = _session.Id;
                if (_disposed || !_calls.CanSend(pending)) return null;
                _calls.MarkSent(pending);
                ack = _lastAcknowledgedSequence;
                if (ack > _lastSentAck)
                {
                    _lastSentAck = ack;
                    _lastAckSentAt = DateTime.UtcNow;
                }
            }
            return new RpcCallRequest
            {
                EntityId = pending.EntityId,
                StateTypeId = pending.StateTypeId,
                RequestId = pending.RequestId,
                MethodId = pending.MethodId,
                Payload = pending.Payload,
                LastAcknowledgedSequence = ack,
                IsCrossOptimistic = pending.IsCrossOptimistic,
                ServerTimeTicks = pending.ServerTimeTicks,
                Debug = pending.Debug,
                TraceParent = pending.TraceParent,
                CallCounter = pending.CallCounter,
            };
        }

        // False when the request was settled by another answer, or has moved to a new session: there it
        // is sent again, and the answer of the previous one says nothing about it.
        private bool TryTakePending(PendingRequest pending, Guid sentInSession)
        {
            lock (_lock)
                return IsCurrentSessionLocked(sentInSession) && _calls.Take(pending);
        }

        internal void NotifySyncListener(Action<IOfflineSyncListener> notify)
        {
            var listener = OfflineOptions?.SyncListener;
            if (listener == null) return;
            try { notify(listener); }
            catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener threw: {ex.Message}", ex); }
        }

        internal void NotifyWalEntryDropped(string entityId, ushort methodId, string reason)
            => NotifySyncListener(l => l.OnWalEntryDropped(entityId, methodId, reason));

        private void RemoveBroadcastHandler(string entityId, Action<SessionOp> handler)
        {
            lock (_lock)
            {
                if (_broadcastHandlers.TryGetValue(entityId, out var handlers))
                {
                    for (int i = 0; i < handlers.Count; i++)
                    {
                        if (handlers[i].Handler != handler) continue;
                        handlers.RemoveAt(i);
                        break;
                    }
                    if (handlers.Count == 0) _broadcastHandlers.Remove(entityId);
                }
            }
        }

        /// <summary>
        /// Number of pending requests awaiting response (including calls held across session loss).
        /// </summary>
        public int PendingRequestCount { get { lock (_lock) return _calls.Count; } }

        /// <inheritdoc/>
        public bool IsInSnapshot(string entityId, string stateTypeName, long entitySequenceNumber)
        {
            if (entitySequenceNumber <= 0) return false;
            lock (_lock) return entitySequenceNumber <= _copies.Find(new EntityKey(entityId, stateTypeName))?.SnapshotSequence;
        }

        /// <inheritdoc/>
        public long GetLastKnownEntitySequence(string? entityId, string stateTypeName)
        {
            if (string.IsNullOrEmpty(entityId)) return 0;
            lock (_lock) return _copies.Find(new EntityKey(entityId!, stateTypeName))?.Sequence ?? 0;
        }

        /// <summary>
        /// Reset dispatcher state for session restart (after supersede).
        /// Clears all subscriptions, handlers, buffer, and pending requests. Unsent calls saved in the
        /// offline storage stay there; load them again before connecting.
        /// </summary>
        public void ResetForRestart()
        {
            Journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
            ResetForRestart("Session restart");
        }

        private void ResetForRestart(string reason)
        {
            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                _copies.ForgetAll();
                Journal.ForgetLocked();
                _isColdOfflineMode = false;
                Volatile.Write(ref _minOfflineServerTimeTicks, 0);
                _broadcastHandlers.Clear();
                _ordering.Reset(1);
                _heldBy = null;
                pendingToFail = _calls.TakeAll();
                _startingOver = false;
                ExitWaitingForNetworkLocked();
                _lifetime.Cancel();
                _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
                _lastAcknowledgedSequence = 0;
                _lastSentAck = 0;
                _session.Reset();
                _lastHealthStatus = ConnectionHealthStatus.Healthy;
                _lastOfflineSyncState = default;
            }

            EndReportedStall();
            foreach (var pending in pendingToFail)
                pending.Fail(new InvalidOperationException(reason));
        }

        /// <summary>
        /// Waits for a running recovery to end and keeps new ones from starting until the result is
        /// disposed. Null when one is still running after <paramref name="timeout"/>.
        /// </summary>
        internal async Task<IDisposable?> TryBlockRecoveryAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                var turn = TryBeginRecovery(RecoveryRequest.None);
                if (turn != 0) return new HeldTurn(this, turn);
                if (DateTime.UtcNow >= deadline)
                {
                    MetaLog.Warning("[ClientDispatcher] A session recovery is still running.");
                    return null;
                }
                await Task.Delay(20, cancellationToken);
            }
        }

        private sealed class HeldTurn : IDisposable
        {
            private readonly ClientDispatcher _owner;
            private readonly long _turn;

            public HeldTurn(ClientDispatcher owner, long turn)
            {
                _owner = owner;
                _turn = turn;
            }

            public void Dispose() => _owner.EndRecovery(_turn);
        }

        /// <summary>
        /// The server does not take what was done offline: deletes the saved calls and copies.
        /// </summary>
        /// <param name="callCount">Calls lost with it; the game is told unless there are none.</param>
        internal void DropRefusedProgress(int callCount)
        {
            try { Journal.DeleteProgress(PlayerId!); }
            // Refused again after the next connect, and deleted then.
            catch (System.IO.IOException ex) { MetaLog.Warning($"[ClientDispatcher] The refused offline progress is not deleted: {ex.Message}"); }

            if (callCount == 0) return;
            MetaLog.Warning($"[ClientDispatcher] The server refused {callCount} call(s) made offline.");
            NotifySyncListener(l => l.OnOfflineProgressRefused(callCount));
        }

        /// <summary>
        /// Drops every queued call in memory and the saved ones on disk with their checkpoints. The
        /// transport must be disconnected. Returns the number of saved calls dropped.
        /// </summary>
        internal int DropOfflineProgress(string playerId, string reason)
        {
            var dropped = Journal.ReadUnsent(playerId);
            bool wasWaiting;
            OfflineSyncState lastSyncState;
            lock (_lock)
            {
                wasWaiting = _networkWait != null;
                lastSyncState = _lastOfflineSyncState;
            }
            ResetForRestart(reason);
            // The listener has yet to hear that the queue is empty.
            lock (_lock) _lastOfflineSyncState = lastSyncState;
            Journal.DeleteProgress(playerId);

            if (dropped.Count > 0)
                MetaLog.Warning($"[ClientDispatcher] Dropped {dropped.Count} saved offline call(s): {reason}");
            foreach (var entry in dropped)
                NotifyWalEntryDropped(entry.EntityId, entry.MethodId, reason);
            if (wasWaiting)
                RaiseStatus(ConnectionStatus.Disconnected, reason);
            return dropped.Count;
        }

        public void Dispose()
        {
            _connection.OnBatch -= HandleBatch;
            _connection.OnNotice -= HandleNotice;
            _connection.OnDisconnected -= HandleDisconnected;
            _connection.OnSessionTerminated -= HandleSessionTerminated;
            _connection.OnRequireSessionReconnect -= HandleRequireSessionReconnect;
            _connection.OnReconnecting -= HandleReconnecting;
            _connection.OnReconnected -= HandleTransportReconnected;

            bool terminated;
            lock (_lock)
            {
                // From here on calls are refused, so the journal has everything it will ever get.
                _disposed = true;
                StopHealthTimerLocked();
                terminated = _session.IsTakenOver;
            }
            Journal.Close(keepFiles: !terminated);

            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                _isColdOfflineMode = false;
                ExitWaitingForNetworkLocked();
                pendingToFail = _calls.TakeAll();
                _session.OweNothing();
                _broadcastHandlers.Clear();
                _copies.ForgetAll();
                _ordering.Reset(1);
                _heldBy = null;
                _lifetime.Cancel();
                _lastHealthStatus = ConnectionHealthStatus.Healthy;
                _lastOfflineSyncState = default;
            }

            foreach (var pending in pendingToFail)
                pending.Fail(new InvalidOperationException("ClientDispatcher disposed"));
        }

        // ==================== Persistent Offline WAL & Cold Start ====================

        internal bool IsTransientError(Exception ex) => IsTransientNetworkError(ex);

        /// <summary>
        /// Hydrates dispatcher state from persisted offline WAL + checkpoints.
        /// Used both for cold offline boot (<paramref name="enterWaitingForNetwork"/> = true) and
        /// for online boot when an unsettled matching-version WAL exists on disk (false).
        /// Entries whose calls are already queued in memory are not queued again.
        /// </summary>
        internal void InitializeFromOfflineStorage(
            OfflineWalHeader? header,
            List<OfflineWalEntry> walEntries,
            List<OfflineEntityCheckpoint> checkpoints,
            string? clientAppVersion,
            bool enterWaitingForNetwork)
        {
            int expiredCount;
            lock (_lock)
            {
                var queued = new HashSet<long>(_calls.All.Where(p => p.CallCounter > 0).Select(p => p.CallCounter));
                // This dispatcher already works with the files: its instance id and clock are
                // current, and an entry the journal does not have was confirmed or dropped.
                bool journalInUse = Journal.IsInUseLocked;
                var unsettled = walEntries
                    .Where(e => !journalInUse || Journal.ContainsLocked(e.CallCounter))
                    .OrderBy(e => e.CallCounter)
                    .ToList();
                var calls = unsettled.Where(e => queued.Contains(e.CallCounter) || !Persistence.IsExpired(e)).ToList();
                var toQueue = calls.Where(e => !queued.Contains(e.CallCounter)).ToList();
                expiredCount = unsettled.Count - calls.Count;

                bool headerFits = false;
                if (!journalInUse && queued.Count == 0)
                {
                    // One client instance as long as it has calls to send.
                    headerFits = calls.Count > 0 && header != null && header.ClientInstanceId != Guid.Empty;
                    _clientInstanceId = headerFits ? header!.ClientInstanceId : Guid.NewGuid();

                    var lastCallTime = calls.Select(e => e.ServerTimeTicks).DefaultIfEmpty().Max();
                    Volatile.Write(ref _serverClockOffset, SavedClockOffset(header, checkpoints));
                    Volatile.Write(ref _minOfflineServerTimeTicks, lastCallTime);
                }
                Journal.AdoptLocked(toQueue, headerFits, fileHasMore: expiredCount > 0);

                // Counters of the calls that are not sent any more were used too.
                _calls.RaiseCallCounter(header?.LastCallCounter ?? 0);
                foreach (var entry in walEntries) _calls.RaiseCallCounter(entry.CallCounter);
                foreach (var checkpoint in checkpoints)
                    _calls.RaiseCallCounter(EntityCopy.LatestCallIn(checkpoint.AppliedCallCounter, checkpoint.AppliedCrossCalls));

                _clientAppVersion = clientAppVersion;
                SupportsIdempotentCalls = true;

                if (toQueue.Count > 0) _calls.HoldSaved(toQueue.Select(FromWalEntry).ToList());

                if (enterWaitingForNetwork)
                    _isColdOfflineMode = true;

                // Any connect that follows, a manual reconnect after a failed one included, has to
                // subscribe these entities before the held calls can go out.
                if (enterWaitingForNetwork || calls.Count > 0)
                {
                    // Otherwise the new session would fail the calls queued so far, also the ones
                    // made offline when wal.bin was empty at startup.
                    _calls.BeginHolding();
                    if (_session.Owed == null) _session.Owe(Array.Empty<EntityKey>());
                    foreach (var entry in calls) _session.OweAlso(new EntityKey(entry.EntityId, entry.StateTypeName));
                }
            }

            if (expiredCount > 0)
            {
                Journal.Flush(flushToDisk: false, deleteWhenEmpty: true);
                NotifySyncListener(l => l.OnWalExpired(expiredCount));
            }

            if (enterWaitingForNetwork)
            {
                EnterWaitingForNetwork("Cold offline start");
            }
        }

        // Server time minus the device's clock when the files were last written.
        private static long SavedClockOffset(OfflineWalHeader? header, List<OfflineEntityCheckpoint> checkpoints)
        {
            var latest = checkpoints.Select(c => (Server: c.LastServerTimeTicks, Local: c.SavedUtcTicks))
                .Append((Server: header?.LastServerTimeTicks ?? 0, Local: header?.SavedUtcTicks ?? 0))
                .Where(t => t.Server > 0 && t.Local > 0)
                .OrderBy(t => t.Local)
                .LastOrDefault();
            return latest.Server - latest.Local;
        }

        /// <summary>
        /// The entities to subscribe once a new session is up, or null when nothing waits for one: no
        /// offline start, saved call or interrupted recovery, and no entity the game still has open.
        /// </summary>
        internal IReadOnlyList<EntityKey>? GetPendingRecovery()
        {
            lock (_lock) return NeededByNewSessionLocked();
        }

        // Nothing is owed after a recovery that the game declined or that failed for good, but the game
        // keeps its API clients. Not subscribed, their calls would be refused and no broadcast would come.
        private IReadOnlyList<EntityKey>? NeededByNewSessionLocked()
            => _session.Owed?.ToList() ?? (_copies.Open.Count > 0 || _calls.Count > 0 ? _copies.Open.ToList() : null);

        /// <summary>
        /// Resumes the session lost with the network, queue included. The caller blocks other
        /// recoveries and has connected the transport. False when there is no session to resume.
        /// True also when the attempt left the client waiting for the network; throws the server's
        /// refusal when it ended for good.
        /// </summary>
        internal async Task<bool> TryResumeLostSessionAsync()
        {
            lock (_lock)
            {
                if (_session.Id == Guid.Empty) return false;
                _reconnectFailure = null;
            }
            await ReconnectAsync();
            Exception? failure;
            lock (_lock)
            {
                if (IsSessionConnected || _networkWait != null) return true;
                failure = _reconnectFailure;
            }
            if (failure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw new System.IO.IOException("The session could not be re-established.");
        }

        /// <summary>
        /// Subscribes the entities a <see cref="MetaClient.ConnectAsync()"/> found waiting (see
        /// <see cref="GetPendingRecovery"/>) and sends the calls kept for them, right after
        /// <see cref="ConnectSessionAsync"/> established the new session.
        /// </summary>
        internal async Task CompleteOnlineBootWalDrainAsync(IReadOnlyList<EntityKey> knownSubscriptions)
        {
            var unavailable = await SubscribeAndSendKeptAsync(knownSubscriptions, coldOfflineMode: WaitsForNetwork);
            if (unavailable == null) return;

            if (WaitsForNetwork)
            {
                EnterWaitingForNetwork("Transient subscribe failure during online boot WAL drain");
                return;
            }

            int unconfirmed;
            lock (_lock) unconfirmed = Journal.UnsettledCountLocked;
            throw new OfflineWalDrainException(
                unavailable.Count > 0
                    ? $"the server could not load {string.Join(", ", unavailable.Select(u => u.EntityId))}"
                    : "connection lost while re-subscribing",
                unconfirmed,
                serverResponded: unavailable.Count > 0);
        }

        /// <summary>
        /// Evaluates whether a local checkpoint may safely be persisted for <paramref name="entityId"/>
        /// (<paramref name="stateTypeName"/>). Skips entities filtered out by
        /// <see cref="OfflineQueueOptions.CheckpointStateTypes"/> or changed by a pending call that is
        /// not in the journal, made to it or from another entity: after a restart nobody would send
        /// that call, and the checkpoint would show it as done.
        /// </summary>
        internal (bool Eligible, long AppliedCallCounter, long EntitySeq) EvaluateLocalCheckpointEligibility(
            string entityId, string stateTypeName)
        {
            if (!Persistence.KeepsCheckpointsOf(stateTypeName))
                return (false, 0, 0);

            lock (_lock)
            {
                var key = new EntityKey(entityId, stateTypeName);
                // The server does not serve it any more: what the game still shows is nobody's progress.
                if (_copies.Find(key) is not { } copy) return (false, 0, 0);
                if (!_calls.All.Any(p => p.IsOptimistic && !p.IsJournaled && p.Entities.Contains(key)))
                    return (true, copy.LatestCall, copy.Sequence);
            }

            MetaLog.Warning(
                $"[ClientDispatcher] Skipping local offline checkpoint for '{entityId}' ({stateTypeName}) — " +
                "it was changed by pending calls that are not journaled (methods without Idempotent = true, or calls " +
                "that change a Shared/Global entity while OfflineQueueOptions.MaxWalAge is not set below the server's mark retention).");
            return (false, 0, 0);
        }

        /// <summary>Null when the client identifies itself without a signature.</summary>
        internal MetaClientSignature? EffectiveSignature
            => ClientSignature ?? (DisableClientSignatureNegotiation ? null : ClientSignatureDefault.Value);

        internal ClientBuild BuildOf(string? appVersion) => new(EffectiveSignature?.SignatureHash ?? 0UL, appVersion);

        private OfflineWalHeader CurrentWalHeaderLocked()
        {
            var sig = EffectiveSignature;
            byte[]? sigBytes = null;
            if (sig != null && Serializer != null)
            {
                try { sigBytes = Serializer.Pack(sig).ToArray(); }
                catch (Exception ex) { MetaLog.Warning($"[ClientDispatcher] Failed to serialize MetaClientSignature for WAL header: {ex.Message}"); }
            }
            var utcNowTicks = DateTime.UtcNow.Ticks;
            return new OfflineWalHeader
            {
                ClientInstanceId = _clientInstanceId,
                LastCallCounter = _calls.LastCallCounter,
                PlayerId = PlayerId ?? "",
                ClientAppVersion = _clientAppVersion,
                ClientSignatureHash = sig?.SignatureHash ?? 0UL,
                ClientSignatureBytes = sigBytes,
                LastServerTimeTicks = utcNowTicks + ServerClockOffset,
                SavedUtcTicks = utcNowTicks,
            };
        }

        private void TrySaveServerSnapshotCheckpoint(SubscriptionResult snapshot)
        {
            if (Journal.Storage == null || snapshot.StateBytes is not { Length: > 0 } stateBytes) return;
            if (!Persistence.KeepsCheckpointsOf(snapshot.StateTypeName)) return;

            var utcNowTicks = DateTime.UtcNow.Ticks;
            Journal.SaveCheckpoint(new OfflineEntityCheckpoint
            {
                EntityId = snapshot.EntityId,
                StateTypeName = snapshot.StateTypeName,
                EntitySequenceNumber = snapshot.EntitySequenceNumber,
                StateBytes = stateBytes,
                OptimisticRandomBytes = snapshot.OptimisticRandomBytes,
                NamedRandomsBytes = snapshot.NamedRandomsBytes,
                ConfigVersions = snapshot.ConfigVersions,
                AppliedCallCounter = snapshot.AppliedCallCounter,
                AppliedCrossCalls = snapshot.AppliedCrossCalls,
                ClientSignatureHash = EffectiveSignature?.SignatureHash ?? 0UL,
                ClientAppVersion = _clientAppVersion,
                CapturedAtUtcTicks = utcNowTicks,
                LastServerTimeTicks = utcNowTicks + ServerClockOffset,
                SavedUtcTicks = utcNowTicks,
            });
        }

        private void SettleDropped(PendingRequest call, string reason)
        {
            Journal.Settle(call.CallCounter);
            NotifyWalEntryDropped(call.EntityId, call.MethodId, reason);
        }

        private void DropCallsToRefusedEntity(EntityKey key, string reason)
        {
            // Refused for good, it must not open offline either, least of all with the calls dropped here.
            Journal.DeleteCheckpoint(key.EntityId, key.StateTypeName);
            List<PendingRequest> dropped;
            lock (_lock)
            {
                dropped = _calls.InSession.Where(p => p.Wait == SendWait.Resubscribe && p.Key == key).OrderBy(p => p.RequestId).ToList();
                // With a later one sent already they go out too: the server refuses them in their turn.
                if (!_calls.TryWithdraw(dropped)) return;
            }
            foreach (var call in dropped)
            {
                if (call.CallCounter > 0) SettleDropped(call, reason);
                call.Fail(new InvalidOperationException($"Entity '{key.EntityId}' subscribe refused: {reason}"));
            }
        }

        private sealed class CallCancellationScope : IDisposable
        {
            private readonly ClientDispatcher _dispatcher;
            private readonly CancellationToken _previous;
            private bool _disposed;

            public CallCancellationScope(ClientDispatcher dispatcher, CancellationToken previous)
            {
                _dispatcher = dispatcher;
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _dispatcher._callCancellation.Value = _previous;
            }
        }

        private class BroadcastSubscription : IDisposable
        {
            private readonly ClientDispatcher _dispatcher;
            private readonly string _entityId;
            private readonly Action<SessionOp> _handler;
            private bool _disposed;

            public BroadcastSubscription(ClientDispatcher dispatcher, string entityId, Action<SessionOp> handler)
            {
                _dispatcher = dispatcher;
                _entityId = entityId;
                _handler = handler;
            }

            public void Dispose()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _dispatcher.RemoveBroadcastHandler(_entityId, _handler);
                }
            }
        }

        // 0.24.0+ Handshake-tracing helper: scan the Statuses array once and report
        // (rejected, force-patch) counts for the connect-time log lines.
        private static (int rejected, int forcePatch) CountStatuses(MethodStatus[] statuses)
        {
            int rej = 0, fp = 0;
            for (int i = 0; i < statuses.Length; i++)
            {
                if (statuses[i] == MethodStatus.Rejected) rej++;
                else if (statuses[i] == MethodStatus.ForceServerPatch) fp++;
            }
            return (rej, fp);
        }
    }
}
