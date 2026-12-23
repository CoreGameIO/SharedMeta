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
    /// Pending RPC request awaiting response.
    /// </summary>
    internal class PendingRequest
    {
        // Settable: a call kept across a lost session is renumbered into the new one.
        public long RequestId { get; set; }
        // Monotonic across the entire ClientDispatcher lifetime; preserves relative order of both
        // idempotent Optimistic calls and unsent Server barriers across session loss.
        public long EnqueueSeq { get; init; }
        public string EntityId { get; init; } = "";
        // entityId alone doesn't uniquely identify a subscription (see SendAsync) — carried
        // through to RpcCallRequest so SessionManagerGrain can route to the right one.
        public string StateTypeName { get; init; } = "";
        // Resolved once when the call is issued, so an undeclared state type fails the call
        // instead of every resend.
        public ushort StateTypeId { get; init; }
        public ushort MethodId { get; init; }  // 0.24.0+: stamped from RpcCall.MethodId
        public ReadOnlyMemory<byte> Payload { get; init; }
        public bool IsCrossOptimistic { get; init; }
        // The cross-entity calls of a CrossOptimistic call as last predicted: each changed the local
        // copy of its own target. Null when the caller did not pass them.
        public IReadOnlyList<CrossEntityLocalResult>? CrossCalls { get; set; }
        // Entities whose copy cannot be told right or wrong before this call is answered.
        public HashSet<(string EntityId, string StateTypeName)>? ReloadWhenAnswered { get; set; }
        // Restamped when a call kept across a lost session is re-predicted: the resend and the
        // prediction must run under one time, and the old one may be past the server's skew clamp.
        public long ServerTimeTicks { get; set; }
        // 0.26.6+ piggybacked debug-channel data (PayloadDebug); carries deep-state CRCs
        // for methods annotated [MetaMethod(DeepStateCheck = SnapshotTiming.X)].
        public SharedMeta.Core.PayloadDebug? Debug { get; set; }
        // Captured when the call is issued — resends after a reconnect keep the original call id.
        public string? TraceParent { get; init; }
        public TaskCompletionSource<SessionOp> Tcs { get; } = new();
        public DateTime CreatedAt { get; } = DateTime.UtcNow;
        // Set when the call was issued inside a replay window: its reply holds delivery until
        // the window closes.
        public ReplayWindow? Window { get; set; }

        // Plain Optimistic: the body ran locally before sending, so a snapshot installed while
        // the call is pending erased that prediction.
        public bool IsOptimistic { get; init; }
        // Idempotency key (0 = none). Kept across resends and sessions.
        public long CallCounter { get; init; }
        // Saved in the offline journal: a restarted client makes the call again.
        public bool IsJournaled { get; set; }
        // Re-run on a snapshot: the values the caller's continuation captured no longer describe it.
        public bool WasRepredicted { get; set; }
        // Kept from a lost session and renumbered into the new one, not yet sent there: waits for
        // its entity's resubscribe. Until sent, its time may be restamped and its key compared with
        // the snapshot's applied mark.
        public bool AwaitingResubscribe { get; set; }
        // Waits for its turn in the ordered, windowed send that follows a reconnect.
        public bool QueuedForSend { get; set; }
        // Set to true immediately before invoking _connection.RpcCallAsync. False means bytes
        // never started going to the wire (so the call can safely survive session loss or be
        // cancelled without leaving a server-side duplicate).
        public bool WasTransmitted { get; set; }
        // When true, the server is asked to honor the historical ServerTimeTicks within the
        // entity's [OfflineReplay] window rather than clamping to MaxClientTimeSkew.
        public bool PreserveOfflineTime { get; set; }
        // Registration for cancelling this request while !WasTransmitted.
        public CancellationTokenRegistration CancellationRegistration { get; set; }
    }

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
        // Keyed by the pair: two state types can share an entityId (Inventory/Wallet keyed by
        // playerId), and each is a separate subscription on the server.
        private readonly HashSet<(string EntityId, string StateTypeName)> _subscribedEntities = new();
        // Highest sequence applied per entity grain — (entityId, state type), since state types
        // sharing an entityId are separate grains with independent sequences. Claimed on Resume
        // so the grain can answer Continued (no state shipped) instead of Refreshed.
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _lastKnownEntitySeq = new();
        // Entity sequence of the last snapshot installed per grain (subscribe, Refreshed verdict,
        // re-subscribe). A broadcast at or below it is already inside that snapshot. Only
        // snapshots set it: replies and cross-entity results may run ahead of broadcasts still
        // in flight, so the tracker above cannot serve as the filter.
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _snapshotSeq = new();
        // Calls up to this counter were not predicted on the entity's snapshot: it has a later one, and
        // calls run in order.
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _snapshotCallCounter = new();
        // Installing snapshots and predicting the pending calls on them again is one step, and it can
        // wait for configs in the middle: two of them must not mix.
        private readonly SemaphoreSlim _installGate = new(1, 1);
        // Context of the thread the game runs on; null in a program without one.
        private readonly SynchronizationContext? _gameContext;
        // The last call issued before the entity's current copy was installed (EnqueueSeq); the later
        // ones ran on it.
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _installedAtSeq = new();
        // Order in which snapshots were asked for. The answers can arrive in another one, and an older
        // snapshot must not replace a newer.
        private long _snapshotTicket;
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _installedTicket = new();
        // Changes when the snapshots asked for until then lose their meaning: with the session, a
        // restart or the end of this client.
        private int _snapshotEra;
        // While a snapshot is on its way: Optimistic calls answered meanwhile. The snapshot may have been
        // taken before the server ran them, and they are no longer pending when the calls it does not
        // contain are predicted on it.
        private int _snapshotsOnTheWay;
        private readonly List<PendingRequest> _answeredMeanwhile = new();
        // Server-reported [OfflineReplay] historical time window per entity grain (0 = disabled).
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _offlineTimeWindowTicks = new();

        // Client state-type name → id, from the signature in use. Rebuilt when the signature
        // object changes; read under _lock.
        private MetaClientSignature? _stateTypeIdsSignature;
        private Dictionary<string, ushort>? _stateTypeIds;
        private long _nextRequestId;

        // Idempotent calls: this process's id and its call counter. Neither resets with a session —
        // together they name a call to the entity across sessions. Restored from OfflineWalHeader
        // only while an unsettled WAL exists on disk.
        private Guid _clientInstanceId = Guid.NewGuid();
        private long _nextCallCounter;
        private long _nextEnqueueSeq;

        internal Guid ClientInstanceId { get { lock (_lock) return _clientInstanceId; } }
        internal IMetaSerializer? Serializer { get; set; }
        internal Func<string, EntityScope?>? StateScopeLookup { get; set; }

        // Serializes WAL state decisions and file I/O (append vs rewrite vs clear) so a concurrent
        // flush/compaction can never overwrite or delete a newly appended entry.
        // Lock hierarchy: ALWAYS _walSync -> _lock (never _lock -> _walSync).
        private readonly object _walSync = new();
        private readonly HashSet<string> _warnedNonPrivateWalStates = new();

        // Persistent WAL & cold offline mode bookkeeping (all guarded by _lock unless noted).
        private bool _isColdOfflineMode;
        private bool _walHeaderWritten;
        private bool _walDirty;
        private bool _hasObsoleteEntriesInWal;
        private long _minOfflineServerTimeTicks;
        private CancellationTokenSource? _storageFlushCts;
        private readonly Dictionary<long, OfflineWalEntry> _activeWalEntries = new();
        // The latest call contained in the entity's local copy, made to it or from another entity.
        private readonly Dictionary<(string EntityId, string StateTypeName), long> _highestLocalAppliedWalCounter = new();
        // Calls taken out of a lost session (idempotent Optimistic calls and, when offline queue
        // mode holds unsent calls, unsent calls including Server barriers) waiting for StartNew.
        // Non-null (possibly empty) while a recovery is under way.
        private List<PendingRequest>? _heldAcrossSession;
        // Entities that lost an already-transmitted non-idempotent call during the current session
        // loss recovery: unsent barriers queued behind them on the same entity must also fail so
        // they do not run on rolled-back state.
        private HashSet<(string EntityId, string StateTypeName)>? _poisonedEntitiesDuringRecovery;
        // Subscriptions captured on session loss so a transport drop mid-StartNew can retry
        // RecoverViaReconnectAsync when connectivity returns instead of losing the held queue.
        private List<(string EntityId, string StateTypeName)>? _pendingRecoverySubscriptions;

        // Subscribed only to send the calls kept for them; the game has not opened these. A Resume
        // claims them too: the server refuses calls to an entity the session is not subscribed to.
        private readonly HashSet<(string EntityId, string StateTypeName)> _drainOnlySubscriptions = new();
        // The game and the end of a drain can open and close the same subscription at once, and the
        // server keeps the result of the request that arrives last. Subscribes the game has in flight,
        // and unsubscribes of the drain a subscribe has to wait for.
        private readonly Dictionary<(string EntityId, string StateTypeName), int> _openingSubscriptions = new();
        private readonly Dictionary<(string EntityId, string StateTypeName), Task> _drainUnsubscribes = new();
        // Why the last reconnect attempt ended for good; null while none did.
        private Exception? _reconnectFailure;
        // Ambient per-flow cancellation token for Server-barrier calls issued via generated API clients.
        private readonly AsyncLocal<CancellationToken> _callCancellation = new();

        // Pending RPC requests awaiting response
        private readonly Dictionary<long, PendingRequest> _pendingRequests = new();

        // Last request ID that received a real entity response (TCS completed with result)
        private long _lastCompletedRequestId;

        // Session management
        private Guid _sessionId;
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

        // Guards against duplicate HandleSessionTerminated calls
        // (transport event + RPC error can both detect supersede)
        private bool _terminated;

        // One-shot: set by ResetForRestart, consumed by the first "superseded" notification that
        // follows. The server sends it while it opens the new session, and only if it still had the old
        // one: a later one is about another device. Guarded by _lock like the rest of the session state.
        private bool _expectSelfSupersede;
        private DateTime _selfSupersedeDeadline;
        private static readonly TimeSpan SelfSupersedeNoticeLimit = TimeSpan.FromSeconds(30);

        // A Restart after a lost session has begun, and the game has not been told yet that it is done.
        private bool _startingOver;

        // 0.26.3+: Tracks Reconnecting → ? transition so HandleDisconnected can tell whether
        // the transport gave up retrying (Reconnecting → Disconnected with reason != ClientRequested)
        // versus a clean close (Disconnected with no prior Reconnecting). The former gets an
        // extra Failed event so UI can show a permanent Reconnect button.
        private bool _wasReconnecting;

        // How often the transport went down, and how often it came back by itself.
        private int _transportDrops;
        private int _transportReturns;

        // How often the server said that this connection has no session.
        private int _sessionEnds;

        // Server time synchronization
        private long _lastServerTimeTicks;
        private long _localTimeAtLastSync;

        public event Action<ConnectionStatus, string?>? OnConnectionStatusChanged;
        public event Action<string>? OnSessionSuperseded;

        public IConnection Connection => _connection;

        /// <summary>Current session ID.</summary>
        public Guid SessionId => _sessionId;

        /// <summary>Current client-side request ID counter (last sent).</summary>
        public long CurrentRequestId { get { lock (_lock) return _nextRequestId; } }

        /// <summary>Last request ID that received a real entity response.</summary>
        public long LastCompletedRequestId { get { lock (_lock) return _lastCompletedRequestId; } }

        /// <summary>Last acknowledged sequence number.</summary>
        public long LastAcknowledgedSequence => _lastAcknowledgedSequence;

        /// <summary>
        /// Approximate current server time (UTC ticks).
        /// Computed from last received server time + local elapsed delta.
        /// While offline, clamped to at least the highest persisted WAL timestamp so a device
        /// clock rewind freezes game time until the real clock catches up.
        /// </summary>
        public long ServerTimeTicks
        {
            get
            {
                var computed = _lastServerTimeTicks == 0
                    ? DateTime.UtcNow.Ticks
                    : _lastServerTimeTicks + (DateTime.UtcNow.Ticks - _localTimeAtLastSync);
                var floor = Volatile.Read(ref _minOfflineServerTimeTicks);
                return computed < floor ? floor : computed;
            }
        }

        /// <summary>
        /// When true, every response is applied as soon as it arrives in order, on the thread
        /// that delivered it. When false (default), pure broadcasts wait for
        /// <see cref="ProcessPendingBroadcasts"/>; a reply to this client's own call is still
        /// delivered on arrival, together with the broadcasts sequenced before it, so awaiting a
        /// call never depends on the game loop.
        /// </summary>
        public bool ImmediateMode { get; set; }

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
        private bool _isWaitingForNetwork;
        private CancellationTokenSource? _networkWaitCts;
        private volatile bool _disposed;

        /// <summary>
        /// Opt-in offline queue configuration. Null preserves standard online-only behavior.
        /// </summary>
        public OfflineQueueOptions? OfflineOptions { get; set; }

        /// <summary>
        /// True when transport reconnect retries were exhausted while offline queue mode is enabled
        /// and the dispatcher is sleeping/probing in <see cref="ConnectionStatus.WaitingForNetwork"/>.
        /// </summary>
        public bool IsWaitingForNetwork { get { lock (_lock) return _isWaitingForNetwork; } }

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
            _ordering = new OrderedDispatcher(DispatchResponseOps);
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
            var name = StateTypeNameFromServer(serverStateTypeId);
            if (name != null) return name;
            string? only = null;
            foreach (var (id, type) in _subscribedEntities)
            {
                if (id != entityId) continue;
                if (only != null) return null;
                only = type;
            }
            return only;
        }

        private void AdvanceSeqLocked(string entityId, string stateTypeName, long seq)
        {
            var key = (entityId, stateTypeName);
            if (!_lastKnownEntitySeq.TryGetValue(key, out var prev) || seq > prev)
                _lastKnownEntitySeq[key] = seq;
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
            lock (_lock) { useOfflineCheckpoint = !IsSessionConnected && _isColdOfflineMode; }

            if (useOfflineCheckpoint)
            {
                var storage = OfflineOptions?.Storage;
                if (storage is not { IsAvailable: true } || string.IsNullOrEmpty(PlayerId))
                    throw new InvalidOperationException($"Cannot subscribe to '{entityId}' while offline: no offline storage is available.");

                var cp = storage.LoadCheckpoint(PlayerId!, entityId, normalizedStateType);

                string? unusableReason = null;
                if (cp == null)
                {
                    unusableReason = $"No offline checkpoint available for entity '{entityId}' ({normalizedStateType}).";
                }
                else
                {
                    var effectiveSig = ClientSignature ?? (!DisableClientSignatureNegotiation ? ClientSignatureDefault.Value : null);
                    var expectedSigHash = effectiveSig?.SignatureHash ?? 0UL;
                    if (cp.ClientSignatureHash != expectedSigHash
                        || !string.Equals(cp.ClientAppVersion ?? "", _clientAppVersion ?? "", StringComparison.Ordinal))
                    {
                        unusableReason =
                            $"Offline checkpoint for entity '{entityId}' ({normalizedStateType}) was created by a different client build " +
                            $"(version='{cp.ClientAppVersion}', hash=0x{cp.ClientSignatureHash:X16}; current version='{_clientAppVersion}', hash=0x{expectedSigHash:X16}) " +
                            "and cannot be loaded offline.";
                    }
                }

                var key = (entityId, normalizedStateType);
                PredictionRebuild? rebuild = null;
                bool stillOffline;
                lock (_lock)
                {
                    // The checkpoint was read outside the lock. A reconnect that committed its
                    // session meanwhile has already collected the entities to resubscribe without
                    // this one; registering it as offline now would leave it on the checkpoint with
                    // no server subscription. Such an entity takes the network path below instead.
                    stillOffline = !IsSessionConnected && _isColdOfflineMode;
                    if (stillOffline && unusableReason == null)
                    {
                        _subscribedEntities.Add(key);
                        if (_pendingRecoverySubscriptions != null && !_pendingRecoverySubscriptions.Contains(key))
                            _pendingRecoverySubscriptions.Add(key);
                        _offlineTimeWindowTicks[key] = cp!.OfflineTimeWindowTicks;
                        if (cp.EntitySequenceNumber > 0)
                        {
                            _lastKnownEntitySeq[key] = cp.EntitySequenceNumber;
                            _snapshotSeq[key] = cp.EntitySequenceNumber;
                        }
                        rebuild = PrepareColdRebuildLocked(key, cp);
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

            var openingKey = (entityId, normalizedStateType);
            await BeginOpeningSubscriptionAsync(openingKey);
            lock (_lock) _snapshotsOnTheWay++;
            try
            {
                return await SubscribeOverNetworkAsync(entityId, normalizedStateType);
            }
            finally
            {
                lock (_lock)
                {
                    EndSnapshotLocked();
                    if (--_openingSubscriptions[openingKey] == 0) _openingSubscriptions.Remove(openingKey);
                }
                EnsureReloadLoop();
            }
        }

        private async Task BeginOpeningSubscriptionAsync((string EntityId, string StateTypeName) key)
        {
            while (true)
            {
                Task? unsubscribe;
                lock (_lock)
                {
                    if (!_drainUnsubscribes.TryGetValue(key, out unsubscribe))
                    {
                        _openingSubscriptions.TryGetValue(key, out var count);
                        _openingSubscriptions[key] = count + 1;
                        return;
                    }
                }
                await unsubscribe;
            }
        }

        private void EndSnapshotLocked()
        {
            if (--_snapshotsOnTheWay == 0) _answeredMeanwhile.Clear();
        }

        private async Task<(ConnectResponse Response, PredictionRebuild? Rebuild)>
            SubscribeOverNetworkAsync(string entityId, string normalizedStateType)
        {
            long ticket;
            long lastReloadRequest;
            lock (_lock)
            {
                ticket = ++_snapshotTicket;
                lastReloadRequest = _reloadStamp;
            }
            var result = await _connection.SubscribeAsync(entityId, ClientStateTypeId(normalizedStateType));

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
                throw new InvalidOperationException($"Failed to subscribe to entity '{entityId}': {result.Error}");
            }

            PredictionRebuild? rebuild = null;
            lock (_lock)
            {
                var key = (entityId, normalizedStateType);
                _subscribedEntities.Add(key);
                if (!HasPendingCallsLocked(key)) _drainOnlySubscriptions.Remove(key);
                _offlineTimeWindowTicks[key] = result.OfflineTimeWindowTicks;
                _highestLocalAppliedWalCounter[key] = LatestCallIn(result.AppliedCallCounter, result.AppliedCrossCalls);
                RaiseCallCounterLocked(_highestLocalAppliedWalCounter[key]);
                // One asked for since is about something this snapshot may not have.
                if (_needsReload.TryGetValue(key, out var asked) && asked.Stamp <= lastReloadRequest)
                    _needsReload.Remove(key);
                // A Resume or a reload brought a newer one while there was no copy to put it into.
                if (_installedTicket.TryGetValue(key, out var installed)
                         && (installed > ticket || (_snapshotSeq.TryGetValue(key, out var installedSeq) && installedSeq > result.EntitySequenceNumber)))
                    _needsReload[key] = new ReloadRequest(++_reloadStamp, withLinked: false);
                _reloadOnReconnect.Remove(key);
                _installedTicket[key] = ticket;
                _installedAtSeq[key] = _nextEnqueueSeq;
                _snapshotCallCounter[key] = CallsTakenAsAppliedUpTo(result.AppliedCallCounter, result.AppliedCrossCalls);
                // Seed the sequence from the snapshot so the next Resume claim is accurate even if
                // no broadcast arrives before it.
                if (result.EntitySequenceNumber > 0)
                {
                    _lastKnownEntitySeq[key] = result.EntitySequenceNumber;
                    _snapshotSeq[key] = result.EntitySequenceNumber;
                }
                // Calls saved for an entity the game opens only now, or made before it was closed.
                if (SupportsIdempotentCalls)
                {
                    rebuild = PrepareRebuildLocked(new[]
                    {
                        new ReplacedEntity
                        {
                            Key = key,
                            LastDispatchedRequestId = result.LastDispatchedRequestId,
                            AppliedCallCounter = result.AppliedCallCounter,
                            LastClientTimeTicks = result.LastClientTimeTicks,
                            CrossCalls = result.AppliedCrossCalls,
                            InstalledAtSeq = _nextEnqueueSeq,
                        },
                    });
                }
            }

            if (result.AppliedCallCounter > 0)
                MarkWalEntriesSettledUpTo(entityId, normalizedStateType, result.AppliedCallCounter);

            TrySaveServerSnapshotCheckpoint(
                entityId,
                normalizedStateType,
                result.EntitySequenceNumber,
                result.StateBytes,
                result.OptimisticRandomBytes,
                result.NamedRandomsBytes,
                result.ConfigVersions,
                result.OfflineTimeWindowTicks,
                result.AppliedCallCounter,
                result.AppliedCrossCalls);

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

        private bool HasPendingCallsLocked((string EntityId, string StateTypeName) key)
        {
            foreach (var p in _pendingRequests.Values)
                if (p.EntityId == key.EntityId && p.StateTypeName == key.StateTypeName) return true;
            return false;
        }

        public async Task UnsubscribeAsync(string entityId, string stateTypeName)
        {
            if (string.IsNullOrEmpty(entityId))
                throw new ArgumentNullException(nameof(entityId));

            // Local bookkeeping first: once the call is issued the subscription is gone as far as
            // this client is concerned, and a Resume racing it must not claim it back.
            lock (_lock)
            {
                var key = (entityId, stateTypeName ?? "");
                ForgetSubscriptionLocked(key);
                // Its saved calls are still being sent, and the server refuses calls to an entity
                // without a subscription: the drain ends this one after them.
                if (_drainOnlySubscriptions.Contains(key) && HasPendingCallsLocked(key)) return;
                _drainOnlySubscriptions.Remove(key);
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

            var payloadBytes = call.Payload;
            var stateTypeId = ClientStateTypeId(stateTypeName ?? "");
            var offline = OfflineOptions;

            PendingRequest pending;
            bool deferSend;
            bool waitTurn = false;
            bool limitHit = false;
            int queuedSnapshot = 0;
            int maxQueued = 0;
            bool rejectFull = false;
            bool warnUnjournaledOffline = false;
            bool startFlushLoop = false;
            var normalizedStateType = stateTypeName ?? "";
            var storage = offline?.Storage is { IsAvailable: true } s && !string.IsNullOrEmpty(PlayerId) ? s : null;
            bool walCandidate = storage != null
                && isOptimistic
                && (flags & SharedMeta.Core.Network.RpcCallFlags.Idempotent) != 0
                && (!call.IsCrossOptimistic || crossCalls != null)
                && IsWalPersistenceEnabled(normalizedStateType, crossCalls);

            if (walCandidate)
            {
                // Hold _walSync across BOTH the _lock state update AND the buffered WAL write so
                // concurrent FlushOfflineStorage / compaction cannot drop or overwrite this entry.
                lock (_walSync)
                {
                    OfflineWalHeader? walHeaderToWrite = null;
                    OfflineWalEntry? walEntryToWrite = null;

                    lock (_lock)
                    {
                        if (offline is { MaxQueuedCalls: > 0 })
                        {
                            queuedSnapshot = _pendingRequests.Count + (_heldAcrossSession?.Count ?? 0);
                            if (queuedSnapshot >= offline.MaxQueuedCalls)
                            {
                                limitHit = true;
                                maxQueued = offline.MaxQueuedCalls;
                            }
                        }

                        var requestId = ++_nextRequestId;
                        var enqueueSeq = ++_nextEnqueueSeq;
                        var callCounter = SupportsIdempotentCalls ? ++_nextCallCounter : 0;
                        pending = new PendingRequest
                        {
                            RequestId = requestId,
                            EnqueueSeq = enqueueSeq,
                            IsOptimistic = true,
                            CallCounter = callCounter,
                            EntityId = entityId,
                            StateTypeName = normalizedStateType,
                            StateTypeId = stateTypeId,
                            MethodId = call.MethodId,
                            Payload = payloadBytes,
                            IsCrossOptimistic = call.IsCrossOptimistic,
                            CrossCalls = crossCalls,
                            ServerTimeTicks = call.ServerTimeTicks,
                            Debug = call.Debug,
                            TraceParent = SupportsTraceContext ? SharedMeta.Core.Diagnostics.MetaCallScope.CurrentTraceParent() : null,
                        };
                        var window = _window.Value;
                        if (window != null && !window.Bound)
                        {
                            window.Bound = true;
                            pending.Window = window;
                        }
                        _pendingRequests[requestId] = pending;
                        deferSend = (offline is { HoldUnsentCallsAcrossSessionLoss: true } || _isColdOfflineMode)
                            && (!IsSessionConnected || !_connection.IsConnected);
                        if (deferSend && pending.CallCounter > 0
                            && _offlineTimeWindowTicks.TryGetValue((entityId, normalizedStateType), out var offlineWin)
                            && offlineWin > 0)
                        {
                            pending.PreserveOfflineTime = true;
                        }
                        waitTurn = !deferSend && JoinSendQueueLocked(pending);

                        if (pending.CallCounter > 0)
                        {
                            pending.IsJournaled = true;
                            NoteInLocalCopiesLocked(pending);

                            if (deferSend && call.ServerTimeTicks > Volatile.Read(ref _minOfflineServerTimeTicks))
                                Volatile.Write(ref _minOfflineServerTimeTicks, call.ServerTimeTicks);

                            walEntryToWrite = new OfflineWalEntry
                            {
                                CallCounter = pending.CallCounter,
                                EntityId = entityId,
                                StateTypeName = normalizedStateType,
                                StateTypeId = stateTypeId,
                                MethodId = call.MethodId,
                                Payload = payloadBytes.ToArray(),
                                ServerTimeTicks = call.ServerTimeTicks,
                                PreserveOfflineTime = pending.PreserveOfflineTime,
                                TraceParent = pending.TraceParent,
                                CreatedAtUtcTicks = DateTime.UtcNow.Ticks,
                                ClientInstanceId = _clientInstanceId,
                                IsCrossOptimistic = call.IsCrossOptimistic,
                                CrossCalls = ToWalCrossCalls(crossCalls),
                            };
                            _activeWalEntries[pending.CallCounter] = walEntryToWrite;
                            _walDirty = true;
                            if (!_walHeaderWritten)
                            {
                                _walHeaderWritten = true;
                                walHeaderToWrite = BuildWalHeaderLocked(pending.CallCounter);
                            }
                        }
                    }

                    if (walHeaderToWrite != null || walEntryToWrite != null)
                    {
                        try
                        {
                            if (walHeaderToWrite != null)
                                storage!.SaveHeader(PlayerId!, walHeaderToWrite);
                            if (walEntryToWrite != null)
                                storage!.AppendWalEntry(PlayerId!, walEntryToWrite);
                            startFlushLoop = true;
                        }
                        catch (Exception ex)
                        {
                            MetaLog.Error($"[ClientDispatcher] Failed to append offline WAL entry #{pending.CallCounter}: {ex.Message}", ex);
                        }
                    }
                }
            }
            else
            {
                lock (_lock)
                {
                    if (offline is { MaxQueuedCalls: > 0 })
                    {
                        queuedSnapshot = _pendingRequests.Count + (_heldAcrossSession?.Count ?? 0);
                        if (queuedSnapshot >= offline.MaxQueuedCalls)
                        {
                            limitHit = true;
                            maxQueued = offline.MaxQueuedCalls;
                            // Never reject Optimistic calls: their body already mutated local state.
                            // Notify OnQueueLimitReached so UI can warn, and keep the call queued.
                            rejectFull = offline.RejectWhenQueueFull && !isOptimistic;
                            if (rejectFull)
                            {
                                pending = null!;
                                deferSend = true;
                                goto PostLock;
                            }
                        }
                    }

                    var requestId = ++_nextRequestId;
                    var enqueueSeq = ++_nextEnqueueSeq;
                    // Assigned in the same turn as the request id, so a client calling from several
                    // threads cannot send a higher key ahead of a lower one.
                    var callCounter = (flags & SharedMeta.Core.Network.RpcCallFlags.Idempotent) != 0 && SupportsIdempotentCalls
                        ? ++_nextCallCounter
                        : 0;
                    pending = new PendingRequest
                    {
                        RequestId = requestId,
                        EnqueueSeq = enqueueSeq,
                        IsOptimistic = isOptimistic,
                        CallCounter = callCounter,
                        EntityId = entityId,
                        StateTypeName = normalizedStateType,
                        StateTypeId = stateTypeId,
                        MethodId = call.MethodId,
                        Payload = payloadBytes,
                        IsCrossOptimistic = call.IsCrossOptimistic,
                        CrossCalls = crossCalls,
                        ServerTimeTicks = call.ServerTimeTicks,
                        Debug = call.Debug,
                        // Read synchronously: the generated API client set the call context on
                        // this flow just before handing the call over.
                        TraceParent = SupportsTraceContext ? SharedMeta.Core.Diagnostics.MetaCallScope.CurrentTraceParent() : null,
                    };
                    // The window opened by this call's flow belongs to its first request; anything
                    // else sent from that flow later (a UI handler run during the replay) is not it.
                    var window = _window.Value;
                    if (window != null && !window.Bound)
                    {
                        window.Bound = true;
                        pending.Window = window;
                    }
                    _pendingRequests[requestId] = pending;
                    deferSend = (offline is { HoldUnsentCallsAcrossSessionLoss: true } || _isColdOfflineMode)
                        && (!IsSessionConnected || !_connection.IsConnected);
                    if (deferSend && pending.IsOptimistic && pending.CallCounter > 0
                        && _offlineTimeWindowTicks.TryGetValue((entityId, normalizedStateType), out var offlineWin)
                        && offlineWin > 0)
                    {
                        pending.PreserveOfflineTime = true;
                    }
                    waitTurn = !deferSend && JoinSendQueueLocked(pending);

                    if (pending.IsOptimistic && pending.CallCounter > 0)
                    {
                        NoteInLocalCopiesLocked(pending);

                        if (deferSend && call.ServerTimeTicks > Volatile.Read(ref _minOfflineServerTimeTicks))
                            Volatile.Write(ref _minOfflineServerTimeTicks, call.ServerTimeTicks);
                    }
                    if (storage != null && !IsSessionConnected && isOptimistic && callCounter == 0
                        && EntitiesOf(pending).Any(e => IsCheckpointEnabledForStateType(e.StateTypeName)))
                    {
                        warnUnjournaledOffline = true;
                    }
                }
            }

        PostLock:
            if (startFlushLoop)
                EnsureStorageFlushLoopStarted();

            if (warnUnjournaledOffline)
            {
                MetaLog.Warning(
                    $"[ClientDispatcher] Unjournaled local mutation (methodId={call.MethodId}, entity='{entityId}') " +
                    "executed while offline with persistent storage enabled. Mark the method [MetaMethod(Idempotent = true)] " +
                    "to persist across restarts; local checkpointing of the entities it changed is paused until it settles.");
            }

            if (limitHit)
            {
                try { offline?.SyncListener?.OnQueueLimitReached(queuedSnapshot, maxQueued); }
                catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnQueueLimitReached threw: {ex.Message}", ex); }
                if (rejectFull)
                    return Task.FromException<SessionOp>(new OfflineQueueFullException(queuedSnapshot, maxQueued));
            }

            if (cancellationToken.CanBeCanceled)
            {
                pending.CancellationRegistration = cancellationToken.Register(
                    () => CancelPendingIfUnsent(pending, cancellationToken));
                if (pending.Tcs.Task.IsCompleted)
                    pending.CancellationRegistration.Dispose();
            }

            if (!deferSend && !waitTurn)
            {
                // Start RPC call without blocking - completion handled separately.
                _ = SendAndCompleteAsync(pending);
                LogDiag($"SEND reqId={pending.RequestId} methodId={pending.MethodId} entity={pending.EntityId}");
            }
            else
            {
                LogDiag($"{(waitTurn ? "QUEUED_BEHIND" : "QUEUED_OFFLINE")} reqId={pending.RequestId} methodId={pending.MethodId} entity={pending.EntityId}");
            }

            return pending.Tcs.Task;
        }

        private void CancelPendingIfUnsent(PendingRequest pending, CancellationToken ct)
        {
            bool cancelled = false;
            long cancelledReqId = 0;
            lock (_lock)
            {
                if (pending.IsOptimistic || pending.WasTransmitted) return;

                if (_pendingRequests.TryGetValue(pending.RequestId, out var current)
                    && ReferenceEquals(current, pending))
                {
                    // Compact subsequent unsent requests down by 1 so the server's ordering buffer
                    // never sees a RequestId hole. If a higher RequestId has already been sent,
                    // we cannot drop this id safely.
                    foreach (var p in _pendingRequests.Values)
                    {
                        if (p.RequestId > pending.RequestId && p.WasTransmitted)
                            return;
                    }

                    cancelledReqId = pending.RequestId;
                    _pendingRequests.Remove(pending.RequestId);
                    var higher = _pendingRequests.Values
                        .Where(p => p.RequestId > cancelledReqId)
                        .OrderBy(p => p.RequestId)
                        .ToList();
                    foreach (var p in higher)
                    {
                        _pendingRequests.Remove(p.RequestId);
                        if (_scheduledRetries.Remove(p.RequestId))
                            _scheduledRetries.Add(p.RequestId - 1);
                        p.RequestId -= 1;
                        _pendingRequests[p.RequestId] = p;
                    }
                    _nextRequestId -= 1;
                    cancelled = true;
                }
                else if (_heldAcrossSession != null && _heldAcrossSession.Remove(pending))
                {
                    cancelledReqId = pending.RequestId;
                    cancelled = true;
                }
            }

            if (cancelled)
            {
                pending.CancellationRegistration.Dispose();
                LogDiag($"CANCELLED_UNSENT reqId={cancelledReqId} methodId={pending.MethodId}");
                pending.Tcs.TrySetCanceled(ct);
            }
        }

        private async Task SendAndCompleteAsync(PendingRequest pending)
        {
            try
            {
                var request = TryBuildRequestForSend(pending, out var sentInSession);
                if (request == null) return;
                var response = await _connection.RpcCallAsync(request);
                if (IsAnswerFromEndedSession(sentInSession, request.RequestId)) return;

                LogDiag($"RECV reqId={pending.RequestId} seq={response.SequenceNumber} ops={response.Operations?.Count ?? 0} err={response.HasError}");

                if (response.HasError)
                {
                    LogDiag($"ERROR reqId={pending.RequestId} {response.Error}");

                    // SessionNotConnected: server-side session handler is unbound (e.g. fresh
                    // transport reconnect before SessionConnect ran, server restart in flight).
                    // This is a transient transport-level state, NOT a call failure — the server
                    // also pushes RequireSessionReconnect, the client's recovery flow will re-run
                    // SessionConnect, and ResendPendingRequestsAsync will replay this request.
                    // Removing from pending here would drop the request silently AND leave a gap
                    // in the RequestId sequence that breaks the server-side ordering buffer on
                    // the next Resume (client reports a stale LastCompletedRequestId because the
                    // skipped id was never completed and never bumped the counter).
                    if (response.ErrorKind == SessionErrorKind.SessionNotConnected)
                    {
                        LogDiag($"REHANDSHAKE_PENDING reqId={pending.RequestId} (kept for replay after re-handshake)");
                        return;
                    }
                    // The server could not reach the session; the auto-retry resends this id, and a
                    // resend of a call that did run returns its cached result. Dropping it would
                    // leave a hole in the RequestId order that stalls every later call.
                    if (response.ErrorKind == SessionErrorKind.Retryable)
                    {
                        LogDiag($"RETRYABLE_PENDING reqId={pending.RequestId} (kept for the next retry)");
                        ScheduleRetry(pending);
                        return;
                    }
                    if (IsRefusalOfTheSessionBeingReplaced(response)) return;

                    RemovePending(pending);

                    if (response.ErrorKind == SessionErrorKind.SessionSuperseded)
                    {
                        if (pending.CallCounter > 0)
                            MarkWalEntrySettled(pending.CallCounter, pending.EntityId, pending.MethodId, response.Error ?? "Session superseded");
                        pending.Tcs.TrySetException(new InvalidOperationException(response.Error));
                        HandleSuperseded(response.Error ?? "Session superseded");
                        return;
                    }

                    if (pending.CallCounter > 0)
                        MarkWalEntrySettled(pending.CallCounter, pending.EntityId, pending.MethodId, response.Error ?? "RPC call failed");

                    pending.Tcs.TrySetException(
                        new InvalidOperationException($"RPC call failed: {response.Error}"));
                    return;
                }

                ProcessServerResponse(response);
            }
            catch (Exception ex)
            {
                LogDiag($"TRANSPORT_ERROR reqId={pending.RequestId} {ex.GetType().Name}: {ex.Message} (kept pending)");
                MetaLog.Warning($"[ClientDispatcher] RPC transport error (keeping pending for reconnect): {ex.Message}");
            }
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
            foreach (var (id, _) in _subscribedEntities)
                if (id == entityId) return true;
            return false;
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
        /// Replaces the session's permission set. Ignores an update that is not newer, so two
        /// pushes racing cannot leave the older set in place.
        /// </summary>
        public void ApplyPermissions(PlayerPermissions? permissions)
        {
            if (permissions == null) return;
            if (Permissions != null && permissions.Generation < Permissions.Generation) return;

            Permissions = permissions;
            PermissionsChanged?.Invoke(permissions);
        }

        /// <summary>Raised when the server pushed a new permission set — the signal to refresh gated UI.</summary>
        public event Action<PlayerPermissions>? PermissionsChanged;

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
            || (OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true } && !_pendingOnSessionLostExplicitlySet);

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
        public bool IsSessionConnected { get; private set; }

        public Task<SessionConnectResult> ConnectSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion = null, SessionConnectMode? mode = null)
            => ConnectSessionAsync(sessionId, lastAcknowledgedSequence, clientAppVersion, mode, CancellationToken.None);

        internal async Task<SessionConnectResult> ConnectSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion, SessionConnectMode? mode, CancellationToken cancellationToken)
        {
            var hold = new DeliveryHold(this);
            lock (_lock)
            {
                _snapshotsOnTheWay++;
                _sessionHolds.Add(hold);
                foreach (var reload in _reloadHolds) reload.Release();
            }
            try
            {
                return await OpenSessionAsync(sessionId, lastAcknowledgedSequence, clientAppVersion, mode, hold, cancellationToken);
            }
            finally
            {
                lock (_lock) EndSnapshotLocked();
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

            int transportDrops, transportReturns;
            lock (_lock)
            {
                _sessionId = sessionId;
                _lastAcknowledgedSequence = lastAcknowledgedSequence;
                _clientAppVersion = clientAppVersion;
                transportDrops = _transportDrops;
                transportReturns = _transportReturns;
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
            // 0.24.0+ Explicit mode: caller picks (Resume on transport-reconnect path,
            // StartNew on cold-app-start / Reconnect recovery action). Default fallback:
            // Resume when we have a non-empty sessionId, StartNew otherwise.
            var effectiveMode = mode ?? (sessionId != Guid.Empty ? SessionConnectMode.Resume : SessionConnectMode.StartNew);

            // Claims from the locally-tracked subscriptions, only on Resume — StartNew discards the
            // prior session. Each claims its own grain's sequence; zero (nothing seen yet) makes
            // the grain ship a Refreshed snapshot, the correct fallback.
            List<SubscriptionClaim>? claims = null;
            long snapshotTicket = 0;
            int snapshotEra;
            Dictionary<(string EntityId, string StateTypeName), ReloadRequest>? reloads = null;
            if (effectiveMode == SessionConnectMode.Resume)
            {
                lock (_lock)
                {
                    snapshotTicket = ++_snapshotTicket;
                    reloads = new Dictionary<(string EntityId, string StateTypeName), ReloadRequest>(_needsReload);
                    if (_subscribedEntities.Count + _drainOnlySubscriptions.Count > 0)
                    {
                        claims = new List<SubscriptionClaim>(_subscribedEntities.Count + _drainOnlySubscriptions.Count);
                        foreach (var (entityId, stateTypeName) in _subscribedEntities.Union(_drainOnlySubscriptions))
                        {
                            _lastKnownEntitySeq.TryGetValue((entityId, stateTypeName), out var lastSeq);
                            // No entity has this sequence, so the server sends a snapshot.
                            if (_needsReload.ContainsKey((entityId, stateTypeName)) || _reloadOnReconnect.Contains((entityId, stateTypeName)))
                                lastSeq = -1;
                            claims.Add(new SubscriptionClaim
                            {
                                EntityId = entityId,
                                StateTypeId = ClientStateTypeId(stateTypeName),
                                LastKnownEntitySequence = lastSeq,
                            });
                        }
                    }
                }
            }

            // 0.24.0+ Gap-fix: report our highest fully-completed RequestId so the server can
            // advance its RPC ordering baseline past responses it may have lost (eviction/crash
            // before persistence flush). Without this, next-new RequestIds would be classified
            // OutOfOrder against a stale _lastDispatchedRequestId and stashed forever.
            // Only a Resume has a request stream to continue; a new session numbers from 1.
            long lastCompletedRequestId = 0;
            if (effectiveMode == SessionConnectMode.Resume)
                lock (_lock) lastCompletedRequestId = _lastCompletedRequestId;
            var (result, sessionEnds) = await AskForSessionAsync(sessionId == Guid.Empty ? null : sessionId, lastAcknowledgedSequence, clientAppVersion, signatureHash, effectiveMode, lastCompletedRequestId, claims);

            if (cancellationToken.IsCancellationRequested)
            {
                bool noActiveSession;
                lock (_lock) noActiveSession = !IsSessionConnected && _sessionId == Guid.Empty;
                if (result.Success && noActiveSession && _connection.IsConnected)
                {
                    try { await _connection.GracefulDisconnectAsync(); } catch { /* best effort */ }
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!result.Success)
            {
                lock (_lock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(ClientDispatcher));
                    IsSessionConnected = false;
                }
                // If session connect fails completely, fail all pending requests
                if (result.IsNewSession)
                {
                    FailAllPendingRequests($"Session connect failed: {result.Error}");
                }
                return new SessionConnectResult
                {
                    Success = false,
                    Error = result.Error,
                    FailureReason = SessionConnectFailure.ReasonOf(result),
                };
            }

            // 0.24.0+ pick up server-supplied annotation OR fall through to phase-2 if the
            // server didn't recognize our signature hash. Phase-2 is only performed when the
            // consumer wired a ClientSignature — opted-out clients stay annotation-less.
            Annotated = result.Annotated;
            DeepDesyncActive = result.DeepDesyncActive;
            SupportsTraceContext = result.SupportsTraceContext;
            SupportsIdempotentCalls = result.SupportsIdempotentCalls;
            if (!result.SupportsPersistentOfflineWal && OfflineOptions?.Storage is { IsAvailable: true })
            {
                MetaLog.Warning(
                    "[ClientDispatcher] Connected server does not advertise SupportsPersistentOfflineWal (server < 0.56). " +
                    "Private entity idempotency marks on older servers expire after 2 hours; upgrade the server to 0.56+ " +
                    "or configure OfflineQueueOptions.MaxWalAge < 2h to avoid duplicate execution after multi-hour offline play.");
            }
            // Assigned rather than routed through ApplyPermissions: a reconnect can legitimately
            // hand back a lower generation (different silo, restored state), and the connect answer
            // is authoritative for the session it opens.
            Permissions = result.Permissions;

            // Said once per session, because both halves of the answer are only knowable here: the
            // server owns the verdict, the build owns the coverage, and either one alone looks like
            // working diagnostics while reporting nothing.
            if (DeepDesyncActive)
                MetaLog.Info($"[ClientDispatcher] Deep desync analysis ON for this session — {SharedMeta.Core.Diagnostics.DeepDesyncCapabilities.DescribeCoverage()}");
            else
                MetaLog.Info("[ClientDispatcher] Deep desync analysis OFF (server decision) — no patch tracking on this client");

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

            if (result.NeedsSignatureRegistration && ClientSignature != null)
            {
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
                Annotated = phase2.Annotated;
                if (phase2.Annotated != null)
                {
                    var (rej, fp) = CountStatuses(phase2.Annotated.Statuses);
                    MetaLog.Info($"[ClientDispatcher] Handshake phase-2 REGISTERED: clientHash=0x{signatureHash:X16} ({ClientSignature!.KnownMethods.Count} methods) -> serverHash=0x{phase2.Annotated.ServerSignatureHash:X16}, annotation: {rej} rejected, {fp} force-patch");
                }
                else
                {
                    MetaLog.Warning($"[ClientDispatcher] Handshake phase-2 returned success but null annotation — server may have negotiation disabled (clientHash=0x{signatureHash:X16})");
                }
            }

            List<PendingRequest>? orphaned = null;
            bool cancelledBeforeCommit = false;
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ClientDispatcher));
                // The session is bound to a connection that is gone. Taken for connected, the client
                // would stop waiting for the network and never dial again. When the transport is back
                // already, the attempt that follows this recovery binds the session to it; outside of a
                // recovery that attempt is under way.
                if ((transportReturns != _transportReturns && _recovering)
                    || (transportDrops != _transportDrops && !_connection.IsConnected))
                    throw new System.IO.IOException("The connection dropped while the session was being opened.");
                // Ended by the server already, and with no session before it nothing is recovering.
                if (sessionEnds != _sessionEnds && _sessionId == Guid.Empty && _pendingRecoverySubscriptions == null)
                    throw new System.IO.IOException("The server ended the session while it was being opened.");
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelledBeforeCommit = true;
                }
                else
                {
                _sessionId = result.SessionId;
                if (_expectSelfSupersede) _selfSupersedeDeadline = DateTime.UtcNow + SelfSupersedeNoticeLimit;
                // Ended by the server right after it was opened: the recovery asked for then is next.
                IsSessionConnected = sessionEnds == _sessionEnds;
                _isColdOfflineMode = false;
                _terminated = false;
                ExitWaitingForNetworkLocked();

                // Sync clock from connect response
                if (result.ServerTimeTicks > 0)
                {
                    _lastServerTimeTicks = result.ServerTimeTicks;
                    _localTimeAtLastSync = DateTime.UtcNow.Ticks;
                    Volatile.Write(ref _minOfflineServerTimeTicks, 0);
                }

                // A new session numbers everything from 1 on the server: broadcasts (otherwise
                // seq-1 packets read as duplicates of our stale _nextExpected) and RPCs (its
                // ordering buffer waits for RequestId 1 and stashes anything higher forever).
                if (result.IsNewSession)
                {
                    _ordering.Reset(1);
                    _lastAcknowledgedSequence = 0;
                    _lastSentAck = 0;
                    _heldBy = null;
                    _nextRequestId = 0;
                    _lastCompletedRequestId = 0;

                    // Requests still pending were issued for the lost session (e.g. while the
                    // recovery handler ran). They cannot be resent: the new session has no
                    // subscriptions until recovery re-subscribes, and an optimistic call's local
                    // effect is about to be overwritten by the Refreshed snapshot, so running it on
                    // the server would desync. They fail like the ones dropped on session loss.
                    if (_pendingRequests.Count > 0)
                    {
                        if (_heldAcrossSession != null)
                        {
                            var poisoned = _poisonedEntitiesDuringRecovery ??= new HashSet<(string, string)>();
                            orphaned = new List<PendingRequest>();
                            PartitionPendingForSessionLossLocked(
                                _heldAcrossSession,
                                orphaned,
                                allowHoldIdempotent: EffectiveResendIdempotent && result.SupportsIdempotentCalls,
                                allowHoldUnsent: OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true } && result.SupportsIdempotentCalls,
                                poisoned);
                        }
                        else
                        {
                            orphaned = _pendingRequests.Values.ToList();
                            _pendingRequests.Clear();
                        }
                    }

                    // Calls kept from the lost session take the first ids, in the relative order
                    // they were issued (EnqueueSeq): idempotent Optimistic calls stay in CallCounter
                    // order and any unsent Server barrier stays strictly after prior Optimistic calls.
                    if (_heldAcrossSession != null)
                    {
                        var held = _heldAcrossSession;
                        _heldAcrossSession = null;
                        _poisonedEntitiesDuringRecovery = null;
                        if (result.SupportsIdempotentCalls)
                        {
                            foreach (var p in held.OrderBy(h => h.EnqueueSeq))
                            {
                                p.RequestId = ++_nextRequestId;
                                p.AwaitingResubscribe = true;
                                p.QueuedForSend = false;
                                _pendingRequests[p.RequestId] = p;
                            }
                        }
                        else
                        {
                            (orphaned ??= new List<PendingRequest>()).AddRange(held);
                        }
                    }
                    _pendingRecoverySubscriptions = null;
                    _drainOnlySubscriptions.Clear();
                    // The new session subscribes every entity again, and what the old one answered is
                    // in those snapshots.
                    _snapshotEra++;
                    _needsReload.Clear();
                    _reloadOnReconnect.Clear();
                    _answeredMeanwhile.Clear();
                    // Old retries would resend old ids into the new session.
                    _scheduledRetries.Clear();
                    _lifetime.Cancel();
                    _lifetime.Dispose();
                    _lifetime = new CancellationTokenSource();
                }
                }
                snapshotEra = _snapshotEra;
            }

            if (cancelledBeforeCommit)
            {
                bool noActiveSession;
                lock (_lock) noActiveSession = !IsSessionConnected && _sessionId == Guid.Empty;
                if (noActiveSession && _connection.IsConnected)
                {
                    try { await _connection.GracefulDisconnectAsync(); } catch { /* best effort */ }
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (orphaned is { Count: > 0 })
            {
                MetaLog.Warning($"[ClientDispatcher] New session started — failing {orphaned.Count} request(s) issued for the previous session");
                foreach (var pending in orphaned)
                {
                    pending.CancellationRegistration.Dispose();
                    pending.Tcs.TrySetException(new SessionLostException("Request was issued for a session that no longer exists; a new session has started"));
                }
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
                    ProcessServerResponse(packet);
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
                        _lastKnownEntitySeq.TryGetValue((v.EntityId, v.StateTypeName), out var known);
                        MetaLog.Info($"[ClientDispatcher] Subscription {v.EntityId} ({v.StateTypeName}) EntitySequenceNumber = {v.EntitySequenceNumber} Known = {known}");
                    }
                }
                await InstallSnapshotsAsync(
                    result.Subscriptions,
                    snapshotEra,
                    snapshotTicket,
                    reloads,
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

            // A Resume reclaims every subscription (a failed one aborts it), so calls kept from a lost
            // session that a failed resubscribe left waiting can go out now with the rest.
            if (!result.IsNewSession)
                lock (_lock)
                    foreach (var p in _pendingRequests.Values) p.AwaitingResubscribe = false;

            // Re-send remaining pending requests (those not resolved by missed packets). Runs
            // AFTER verdict application so resent RPCs hit the server with the post-Refreshed
            // state already installed locally.
            await ResendPendingRequestsAsync();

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

        /// <returns>
        /// The answer, and <see cref="_sessionEnds"/> when it arrived. The game thread, where the session
        /// is taken over, may get to it a frame later, and an end reported since is about this session,
        /// while an earlier one is about the session before.
        /// </returns>
        private async Task<(ConnectionSessionConnectResult Result, int SessionEnds)> AskForSessionAsync(
            Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong signatureHash,
            SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claims)
        {
            var result = await _connection.SessionConnectAsync(PlayerId!, sessionId, lastAcknowledgedSequence, clientAppVersion,
                signatureHash, mode, lastCompletedRequestId, claims, _clientInstanceId).ConfigureAwait(false);
            lock (_lock) return (result, _sessionEnds);
        }

        // The server runs the calls of a session in RequestId order and stashes the ones that arrive
        // early; a full stash (256 by default) ends the session. Ids sent past the oldest unanswered
        // one stay well below that, so a queue of any length gets through.
        private const int SendWindow = 64;

        // How long a finished recovery waits for the last answers of entities subscribed only to send
        // their saved calls.
        private static readonly TimeSpan DrainAnswerTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Re-send all pending requests after reconnect. Completes when each was sent and answered
        /// or failed, so "Reconnected" is not reported while the server still works through the
        /// queue: calls made then would run on a stale optimistic state.
        /// </summary>
        private async Task ResendPendingRequestsAsync()
        {
            int count = 0;
            lock (_lock)
            {
                foreach (var p in _pendingRequests.Values)
                {
                    if (p.AwaitingResubscribe) continue;
                    p.QueuedForSend = true;
                    count++;
                }
            }
            if (count == 0) return;

            MetaLog.Info($"[ClientDispatcher] Re-sending {count} pending requests after reconnect");
            LogDiag($"RESEND_ALL count={count}");
            await PumpSendQueueAsync();
        }

        // While older calls wait for their turn, a new one waits behind them: sent ahead, it would
        // only take a place in the server's stash.
        private bool JoinSendQueueLocked(PendingRequest pending)
        {
            foreach (var p in _pendingRequests.Values)
            {
                if (ReferenceEquals(p, pending)) continue;
                if (p.AwaitingResubscribe)
                {
                    pending.AwaitingResubscribe = true;
                    pending.QueuedForSend = false;
                    return true;
                }
                if (p.QueuedForSend) pending.QueuedForSend = true;
            }
            return pending.QueuedForSend;
        }

        /// <summary>
        /// Sends the queued requests in RequestId order, at most <see cref="SendWindow"/> past the
        /// oldest unanswered one. Stops when the session drops: what is left stays queued and goes
        /// out with the next Resume or session.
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
                    if (!HasQueuedForSendLocked()) break;
                    var end = _pendingRequests.Keys.Min() + SendWindow;
                    window = _pendingRequests.Values.Where(p => p.RequestId < end).OrderBy(p => p.RequestId).ToList();
                    batch = window.Where(p => p.QueuedForSend).ToList();
                    foreach (var p in batch) p.QueuedForSend = false;
                }
                foreach (var p in batch) sends.Add(ResendRequestAsync(p));

                bool more;
                lock (_lock) more = HasQueuedForSendLocked();
                if (!more) break;
                if (!await WaitAnsweredAsync(window, DateTime.MaxValue)) break;
            }
            // A request sent into a dead connection can take its whole timeout to fail.
            await WaitWhileSessionLivesAsync(Task.WhenAll(sends), DateTime.MaxValue);
        }

        private bool HasQueuedForSendLocked()
        {
            foreach (var p in _pendingRequests.Values)
                if (p.QueuedForSend) return true;
            return false;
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
            lock (_lock)
            {
                if (_pendingRequests.Count == 0) return;
                var end = _pendingRequests.Keys.Min() + SendWindow;
                unanswered = _pendingRequests.Values
                    .Where(p => !p.AwaitingResubscribe && !p.QueuedForSend && p.RequestId < end)
                    .OrderBy(p => p.RequestId)
                    .ToList();
            }
            await Task.WhenAll(unanswered.Select(ResendRequestAsync));
        }

        private readonly HashSet<long> _scheduledRetries = new();

        /// <summary>
        /// A Retryable answer comes over a live connection: no reconnect follows, and the health
        /// check that would resend runs only when the game pumps ProcessPendingBroadcasts (not in
        /// immediate mode, not before the game loop). The resend is scheduled here instead, once
        /// per request; it no-ops if the request resolved meanwhile.
        /// </summary>
        private void ScheduleRetry(PendingRequest pending)
        {
            lock (_lock)
            {
                // A late answer for a request of the previous session must not take the retry slot
                // of the current request that reuses its id.
                if (!_pendingRequests.TryGetValue(pending.RequestId, out var current) || !ReferenceEquals(current, pending))
                    return;
                if (!_scheduledRetries.Add(pending.RequestId)) return;
            }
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
                // A cancelled token means a new session already cleared the set and may be
                // reusing this id for its own retry.
                if (!token.IsCancellationRequested)
                    lock (_lock) { _scheduledRetries.Remove(pending.RequestId); }
            }
            bool stillPending;
            lock (_lock) { stillPending = _pendingRequests.TryGetValue(pending.RequestId, out var current) && ReferenceEquals(current, pending); }
            if (stillPending) await ResendRequestAsync(pending);
        }

        private async Task ResendRequestAsync(PendingRequest pending)
        {
            var sentInSession = Guid.Empty;
            try
            {
                var request = TryBuildRequestForSend(pending, out sentInSession);
                if (request == null) return;
                LogDiag($"RESEND_START reqId={pending.RequestId} methodId={pending.MethodId}");
                var response = await _connection.RpcCallAsync(request);
                if (IsAnswerFromEndedSession(sentInSession, request.RequestId)) return;

                // Top-level transport error
                if (response.HasError)
                {
                    // See SendAndCompleteAsync — same "re-handshake" transient path. Keep pending
                    // so the post-SessionConnect ResendPendingRequestsAsync can replay it.
                    if (response.ErrorKind == SessionErrorKind.SessionNotConnected)
                    {
                        LogDiag($"REHANDSHAKE_RESEND reqId={pending.RequestId} (kept for replay after re-handshake)");
                        return;
                    }
                    if (response.ErrorKind == SessionErrorKind.Retryable)
                    {
                        LogDiag($"RETRYABLE_RESEND reqId={pending.RequestId} (kept for the next retry)");
                        ScheduleRetry(pending);
                        return;
                    }
                    if (IsRefusalOfTheSessionBeingReplaced(response)) return;

                    RemovePending(pending);

                    if (response.ErrorKind == SessionErrorKind.SessionSuperseded)
                    {
                        if (pending.CallCounter > 0)
                            MarkWalEntrySettled(pending.CallCounter, pending.EntityId, pending.MethodId, response.Error ?? "Session superseded");
                        pending.Tcs.TrySetException(new InvalidOperationException(response.Error));
                        HandleSuperseded(response.Error ?? "Session superseded");
                        return;
                    }

                    if (pending.CallCounter > 0)
                        MarkWalEntrySettled(pending.CallCounter, pending.EntityId, pending.MethodId, response.Error ?? "RPC call failed");

                    pending.Tcs.TrySetException(
                        new InvalidOperationException($"RPC call failed: {response.Error}"));
                    return;
                }

                // ProcessServerResponse handles its own locking
                ProcessServerResponse(response);
            }
            catch (Exception ex)
            {
                // Transport error on re-send — keep pending. A dropped connection resends it on
                // reconnect; a single failed request over a live one (an HTTP timeout) gets no such
                // event, so it is rescheduled here.
                LogDiag($"RESEND_ERROR reqId={pending.RequestId} {ex.GetType().Name}: {ex.Message} (kept pending)");
                MetaLog.Warning($"[ClientDispatcher] Re-send transport error (keeping pending): {ex.Message}");
                if (_connection.IsConnected && IsSessionConnected && !IsAnswerFromEndedSession(sentInSession, pending.RequestId))
                    ScheduleRetry(pending);
            }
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
            lock (_lock) if (_sessionId == sentInSession && !_disposed) return false;
            LogDiag($"LATE_ANSWER reqId={requestId} (its session has ended, ignored)");
            return true;
        }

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
        /// Called from ProcessPendingBroadcasts (game-loop thread). Reads _pendingRequests under lock,
        /// computes status and calls listener outside lock (same pattern as broadcast delivery).
        /// </summary>
        private void CheckConnectionHealth()
        {
            long oldestBlockingMs = 0;
            int blockingCount = 0;
            long oldestOptimisticMs = 0;
            int optimisticCount = 0;
            bool isWaitingForNetwork;
            bool sessionConnected;
            var now = DateTime.UtcNow;

            lock (_lock)
            {
                foreach (var pr in _pendingRequests.Values)
                {
                    var age = (long)(now - pr.CreatedAt).TotalMilliseconds;
                    if (pr.IsOptimistic)
                    {
                        optimisticCount++;
                        if (age > oldestOptimisticMs) oldestOptimisticMs = age;
                    }
                    else
                    {
                        blockingCount++;
                        if (age > oldestBlockingMs) oldestBlockingMs = age;
                    }
                }
                if (_heldAcrossSession != null)
                {
                    foreach (var pr in _heldAcrossSession)
                    {
                        var age = (long)(now - pr.CreatedAt).TotalMilliseconds;
                        if (pr.IsOptimistic)
                        {
                            optimisticCount++;
                            if (age > oldestOptimisticMs) oldestOptimisticMs = age;
                        }
                        else
                        {
                            blockingCount++;
                            if (age > oldestBlockingMs) oldestBlockingMs = age;
                        }
                    }
                }
                isWaitingForNetwork = _isWaitingForNetwork;
                sessionConnected = IsSessionConnected;
            }

            var offline = OfflineOptions;
            int totalCount = blockingCount + optimisticCount;
            long oldestTotalMs = Math.Max(oldestBlockingMs, oldestOptimisticMs);

            int healthCount;
            long oldestHealthMs;
            if (offline != null && !offline.CountOptimisticInBlockingHealth)
            {
                healthCount = blockingCount;
                oldestHealthMs = oldestBlockingMs;
            }
            else
            {
                healthCount = totalCount;
                oldestHealthMs = oldestTotalMs;
            }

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
            if (canAutoRetry && retryMs > 0 && totalCount > 0 && oldestTotalMs >= ConnectionHealthOptions.SoftTimeoutMs)
            {
                if ((now - _lastRetryTime).TotalMilliseconds >= retryMs)
                {
                    _lastRetryTime = now;
                    List<long> ids;
                    lock (_lock) { ids = _pendingRequests.Keys.ToList(); }
                    if (ids.Count > 0)
                    {
                        LogDiag($"AUTO_RETRY {totalCount} pending, oldest={oldestTotalMs}ms, ids=[{string.Join(",", ids)}]");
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
            var listener = ConnectionHealthListener;
            if (listener != null && newStatus != _lastHealthStatus)
            {
                _lastHealthStatus = newStatus;
                try
                {
                    listener.OnConnectionHealthChanged(newStatus, oldestHealthMs, healthCount);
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
                    OptimisticPendingCount = optimisticCount,
                    BlockingPendingCount = blockingCount,
                    IsWaitingForNetwork = isWaitingForNetwork,
                };
                if (!syncState.Equals(_lastOfflineSyncState))
                {
                    _lastOfflineSyncState = syncState;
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
                try
                {
                    ApplyPermissions(permissions);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] PermissionsChanged handler threw: {ex.Message}", ex);
                }
            }

            if (notice.SubscriptionLost is { } lost)
                ReloadLostSubscription(lost);

            if (notice.Stall is { } stall)
            {
                // Informational — client auto-retry already handles resending.
                LogDiag($"STALL stage={stall.Stage} missing=#{stall.OldestMissingRequestId} stashed={stall.StashedCount} elapsed={stall.ElapsedMilliseconds}ms");
                try
                {
                    if (stall.Stage == Core.Transport.StallStage.Recovered)
                        SessionHealthListener?.OnSessionRecovered(stall);
                    else
                        SessionHealthListener?.OnSessionStalled(stall);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] SessionHealthListener threw: {ex.Message}", ex);
                }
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
        private void ProcessServerResponse(SessionResponse response)
        {
            // Update server clock from every response.
            if (response.ServerTimeTicks > 0)
            {
                lock (_lock)
                {
                    _lastServerTimeTicks = response.ServerTimeTicks;
                    _localTimeAtLastSync = DateTime.UtcNow.Ticks;
                    Volatile.Write(ref _minOfflineServerTimeTicks, 0);
                }
            }

            // Seq==0 responses (errors, empty acks) don't
            // participate in sequence ordering — dispatch ops directly, if any. Seq>0
            // responses are handed to the ordered dispatcher; it reassembles by seq and
            // calls DispatchResponseOps in order.
            if (response.SequenceNumber <= 0)
            {
                if (response.Operations is { Count: > 0 })
                    DispatchResponseOps(response);
                return;
            }

            var ready = PrefetchExecutedConfigs(response);
            _ordering.Push(response, AnswersPendingRequest(response), ready);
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
                    if (op.RequestId > 0 && _pendingRequests.ContainsKey(op.RequestId)) return true;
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
        /// are matched against <see cref="_pendingRequests"/> and their TCS resolved;
        /// broadcast ops (RequestId == 0) are routed to the entity's handlers.
        ///
        /// Ordering within the response is preserved: the server bundles preceding broadcasts
        /// BEFORE the RPC result op inside <see cref="SessionResponse.Operations"/>, so the
        /// client's local state reflects those broadcasts before the RPC awaiter's continuation
        /// gets to run.
        /// </summary>
        private void DispatchResponseOps(SessionResponse response)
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
                            inSnapshot = op.RequestId == 0
                                && _snapshotSeq.TryGetValue((op.EntityId, stateType), out var snapshotSeq)
                                && op.EntitySequenceNumber <= snapshotSeq;
                            AdvanceSeqLocked(op.EntityId, stateType, op.EntitySequenceNumber);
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
                                    AdvanceSeqLocked(ce.EntityId, ceStateType, ce.EntitySequenceNumber);
                            }
                        }
                    }
                }

                if (op.RequestId > 0)
                {
                    ResolvePending(op);
                }
                else
                {
                    InvokeBroadcastHandlers(op);
                }
            }
        }

        private void ResolvePending(SessionOp op)
        {
            PendingRequest? pending;
            lock (_lock)
            {
                // One turn with the removal: a new session resetting the counter in between would
                // otherwise be overwritten with an id of the previous one.
                if (_pendingRequests.Remove(op.RequestId, out pending) && pending.RequestId > _lastCompletedRequestId)
                    _lastCompletedRequestId = pending.RequestId;
                if (pending is { IsOptimistic: true } && !op.HasError && _snapshotsOnTheWay > 0)
                    _answeredMeanwhile.Add(pending);
            }

            if (pending == null) return; // duplicate / stale / RequestId with no matching pending

            pending.CancellationRegistration.Dispose();
            if (pending.CallCounter > 0)
            {
                if (op.HasError)
                    MarkWalEntrySettled(pending.CallCounter, pending.EntityId, pending.MethodId, op.ErrorMessage ?? "Method error");
                else
                    MarkWalEntrySettled(pending.CallCounter);
            }
            LogDiag($"CONFIRMED reqId={pending.RequestId} methodId={pending.MethodId}");
            // Held before the result is set: an inline continuation may replay and close the
            // window inside TrySetResult, and the release must find the hold already in place.
            if (pending.Window != null && !op.HasError)
                Volatile.Write(ref _heldBy, pending.Window);
            if (pending.WasRepredicted) op.SkipDesyncChecks = true;
            // Before the result is set: the caller's continuation rewrites the server's method ids in place.
            HashSet<(string EntityId, string StateTypeName)>? reload;
            lock (_lock) reload = CopiesWrongByAnswerLocked(pending, op);
            if (reload is { Count: > 0 })
                MetaLog.Info($"[ClientDispatcher] The server ran methodId={pending.MethodId} of {pending.EntityId} another way; reloading {string.Join(", ", reload.Select(k => k.EntityId))}");
            pending.Tcs.TrySetResult(op);
            // A rebuild that adds to it later sees that the call is answered and reloads by itself.
            lock (_lock)
                if (pending.ReloadWhenAnswered != null) (reload ??= new HashSet<(string EntityId, string StateTypeName)>()).UnionWith(pending.ReloadWhenAnswered);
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
        private HashSet<(string EntityId, string StateTypeName)>? CopiesWrongByAnswerLocked(PendingRequest call, SessionOp answer)
        {
            if (!call.IsCrossOptimistic || !call.IsOptimistic || answer.HasError) return null;
            // Ran before, and the answer that said how is lost.
            if (answer.AlreadyApplied)
                return call.WasRepredicted ? new HashSet<(string EntityId, string StateTypeName)>(_subscribedEntities) : null;

            var unmatched = call.CrossCalls?.ToList() ?? new List<CrossEntityLocalResult>();
            var ran = new HashSet<(string EntityId, string StateTypeName)>();
            var withoutPrediction = new HashSet<(string EntityId, string StateTypeName)>();
            bool differs = false, ranOutOfTurn = false;
            foreach (var server in answer.CrossEntityOperations ?? new List<CrossEntityOperationInfo>())
            {
                var stateType = ResolveOpStateTypeLocked(server.EntityId, server.StateTypeId);
                if (stateType == null) continue;
                var key = (server.EntityId, stateType);
                if (_subscribedEntities.Contains(key)) ran.Add(key);
                var isNewer = server.EntitySequenceNumber > 0
                    && !(_snapshotSeq.TryGetValue(key, out var snapshotSeq) && server.EntitySequenceNumber <= snapshotSeq);
                ranOutOfTurn |= isNewer && call.CallCounter > 0
                    && _snapshotCallCounter.TryGetValue(key, out var takenAsApplied) && call.CallCounter <= takenAsApplied;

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
            ran.UnionWith(EntitiesOf(call));
            return ran;
        }

        private void InvokeBroadcastHandlers(SessionOp op)
        {
            List<Action<SessionOp>>? handlersCopy;
            lock (_lock)
            {
                if (!_broadcastHandlers.TryGetValue(op.EntityId, out var handlers))
                {
                    MetaLog.Warning($"[ClientDispatcher] No handlers for entityId={op.EntityId}, registered entities: {string.Join(", ", _broadcastHandlers.Keys)}");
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
                MetaLog.Info($"[ClientDispatcher] Disconnected: {reason}, keeping {_pendingRequests.Count} pending requests for reconnect");

                // Keep _subscribedEntities — needed for re-subscribing after reconnect.
                // Clear (not Reset) preserves _nextExpected so resumed-session missed packets
                // (which continue numbering from lastAcknowledgedSequence+1) drain correctly.
                _ordering.Clear();
                IsSessionConnected = false;
                _transportDrops++;
                // The recovery itself disconnects to dial with a new token.
                if (reason != TransportDisconnectReason.ClientRequested) _recoveryLostConnection = true;
                foreach (var reload in _reloadHolds) reload.Release();

                // 0.26.3+: Capture-and-reset under lock so a Reconnecting → Disconnected
                // race can't be seen by two threads simultaneously.
                transportGaveUp = _wasReconnecting && reason != TransportDisconnectReason.ClientRequested;
                _wasReconnecting = false;

                if (reason == TransportDisconnectReason.ClientRequested)
                {
                    ExitWaitingForNetworkLocked();
                    shouldWaitForNetwork = false;
                }
                else
                {
                    shouldWaitForNetwork = !_terminated && !_disposed
                        && OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true };
                }
            }

            // Keep pending requests - they will be re-sent on reconnect
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Disconnected, reason.ToString());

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
                OnConnectionStatusChanged?.Invoke(
                    ConnectionStatus.Failed,
                    $"Transport reconnect exhausted ({reason})");
            }
        }

        private void EnterWaitingForNetwork(string? detail)
        {
            CancellationToken probeToken;
            lock (_lock)
            {
                if (_terminated || _disposed || _isWaitingForNetwork) return;
                _isWaitingForNetwork = true;
                // Its API clients are gone, so the game can only open entities from their checkpoints.
                if (_startingOver && !IsSessionConnected) _isColdOfflineMode = true;
                _networkWaitCts?.Cancel();
                _networkWaitCts?.Dispose();
                _networkWaitCts = new CancellationTokenSource();
                probeToken = _networkWaitCts.Token;
            }

            MetaLog.Info($"[ClientDispatcher] Entering WaitingForNetwork: {detail}");
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.WaitingForNetwork, detail);

            var intervalMs = OfflineOptions?.NetworkWaitProbeIntervalMs ?? 15_000;
            if (intervalMs > 0)
                _ = NetworkWaitProbeLoopAsync(probeToken);
        }

        private void ExitWaitingForNetworkLocked()
        {
            _isWaitingForNetwork = false;
            if (_networkWaitCts != null)
            {
                _networkWaitCts.Cancel();
                _networkWaitCts.Dispose();
                _networkWaitCts = null;
            }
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
                if (_terminated || _disposed) return false;
                if (IsSessionConnected && _connection.IsConnected) return true;
            }

            if (!TryBeginRecovery(RecoveryRequest.Dial))
                return IsSessionConnected;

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
                            lock (_lock) ExitWaitingForNetworkLocked();
                            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Failed, ex.Message);
                            return false;
                        }
                        try { await _connection.DisconnectAsync(); } catch { /* best effort */ }
                        await _connection.ConnectAsync();
                    }
                }

                await ReconnectAsync();
                return IsSessionConnected;
            }
            catch (ObjectDisposedException) when (_disposed)
            {
                return false;
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[ClientDispatcher] Reconnect probe failed: {ex.Message}");
                if (OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true } && IsTransientNetworkError(ex))
                {
                    EnterWaitingForNetwork(ex.Message);
                }
                else
                {
                    lock (_lock) ExitWaitingForNetworkLocked();
                    OnConnectionStatusChanged?.Invoke(ConnectionStatus.Failed, ex.Message);
                }
                return false;
            }
            finally
            {
                EndRecovery();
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
                IsSessionConnected = false;
                _wasReconnecting = true;
                _transportDrops++;
                _recoveryLostConnection = true;
                if (_terminated) return; // nothing to connect again
            }
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Reconnecting, null);
        }

        private void HandleTransportReconnected()
        {
            MetaLog.Info("[ClientDispatcher] Transport reconnected, re-establishing session...");
            lock (_lock)
            {
                _wasReconnecting = false;
                _transportReturns++;
                _recoveryLostConnection = true;
                ExitWaitingForNetworkLocked();
                if (_terminated) return;
            }
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Reconnected, "Re-establishing session...");
            TriggerRecovery("transport-reconnected", RecoveryRequest.Dial);
        }

        // One recovery at a time: parallel ones would step on each other's pending-request drain.
        // What asks for another meanwhile is remembered here. Guarded by _lock.
        private bool _recovering;
        private RecoveryRequest _recoveryRequest;
        private bool _recoveryLostConnection;

        private enum RecoveryRequest
        {
            None,
            /// <summary>The server has no session for this connection.</summary>
            Resume,
            /// <summary>The network is back, and the running recovery may belong to the connection before.</summary>
            Dial,
        }

        /// <summary>A recovery is opening a session, or has it and is still sending the calls kept for it.</summary>
        internal bool IsRecovering { get { lock (_lock) return _recovering; } }

        private bool TryBeginRecovery(RecoveryRequest request = RecoveryRequest.None)
        {
            lock (_lock)
            {
                if (_recovering)
                {
                    // Without a drop the running recovery is as good as the one asked for. A game that
                    // answers every failure with a new attempt would otherwise dial without a pause.
                    if (request == RecoveryRequest.Dial && !_recoveryLostConnection) return false;
                    if (request > _recoveryRequest) _recoveryRequest = request;
                    return false;
                }
                _recovering = true;
                _recoveryRequest = RecoveryRequest.None;
                _recoveryLostConnection = false;
                return true;
            }
        }

        // What was asked for during a recovery could not start then; nothing else would ask again.
        private void EndRecovery()
        {
            RecoveryRequest request;
            lock (_lock)
            {
                _recovering = false;
                request = _recoveryRequest;
                _recoveryRequest = RecoveryRequest.None;
                if (IsSessionConnected || _terminated || _disposed
                    || (_sessionId == Guid.Empty && _pendingRecoverySubscriptions == null)) return;
                // The one after a session lost over a live connection: a wait for the network would only
                // end with the next probe.
                if (request == RecoveryRequest.Resume && !_connection.IsConnected) return;
            }
            if (request == RecoveryRequest.Resume) TriggerRecovery("requested during the previous recovery", RecoveryRequest.Resume);
            if (request == RecoveryRequest.Dial) _ = TryReconnectNowAsync();
        }

        /// <summary>
        /// 0.24.0+ Single entry point for recovery — both transport-reconnect and the
        /// server-pushed RequireSessionReconnect flow into here. Interlocked debounce so
        /// concurrent triggers (which is the normal case: app-level RPC arrives between
        /// transport reconnect and SessionConnect completion → server pushes recovery
        /// while we're already recovering) don't fire parallel ConnectSessionAsync runs.
        /// </summary>
        private void TriggerRecovery(string reason, RecoveryRequest request)
        {
            // Another device has the player. Connecting by itself, this one would take the player back.
            lock (_lock) if (_terminated || _disposed) return;
            if (!TryBeginRecovery(request))
            {
                MetaLog.Info($"[ClientDispatcher] Recovery already in flight ({reason})");
                return;
            }
            _ = RecoverAndClearFlagAsync();

            async Task RecoverAndClearFlagAsync()
            {
                try { await ReconnectAsync(); }
                finally { EndRecovery(); }
            }
        }

        private void HandleRequireSessionReconnect(string reason)
        {
            // The connection has no session on the server any more: the server ended or lost it, or the
            // transport reconnected to a server that never had it. The answer to a Resume tells whether
            // it goes on, so this is the recovery of a normal transport reconnect.
            lock (_lock)
            {
                _sessionEnds++;
                if (_terminated || _disposed || (_sessionId == Guid.Empty && _pendingRecoverySubscriptions == null)) return;
                IsSessionConnected = false;
            }
            MetaLog.Info($"[ClientDispatcher] RequireSessionReconnect from server: {reason}");
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Reconnecting, reason);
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

        private async Task ReconnectAsync()
        {
            // If an earlier session-loss recovery dropped mid-StartNew while WaitForNetwork kept
            // the held queue alive, resume RecoverViaReconnectAsync directly.
            List<(string EntityId, string StateTypeName)>? pendingRecoverySubs = null;
            lock (_lock)
            {
                if (_sessionId == Guid.Empty && _pendingRecoverySubscriptions != null)
                    pendingRecoverySubs = _pendingRecoverySubscriptions;
            }
            if (pendingRecoverySubs != null)
            {
                await RecoverViaReconnectAsync(pendingRecoverySubs);
                return;
            }

            try
            {
                // Re-establish session with server, passing last known sequence for missed packet recovery.
                // Carry the ClientAppVersion captured on first connect — auto-reconnect must identify
                // the same client version, otherwise per-call config resolution would drift between
                // before / after the transport blip. Mode defaults to Resume when _sessionId is set.
                var result = await ConnectWithAuthRecoveryAsync(
                    () => ConnectSessionAsync(_sessionId, _lastAcknowledgedSequence, _clientAppVersion));

                if (!result.Success)
                {
                    // Re-acquiring here would yield a *different* PlayerId, and the session can't
                    // adopt one mid-flight — every subscription is keyed to the old one. Retrying
                    // would also loop: the account is gone, not the credential. The game has to
                    // restart its login/boot flow.
                    if (result.FailureReason == SessionConnectFailureReason.IdentityUnknown)
                    {
                        MetaLog.Error($"[ClientDispatcher] Session reconnect rejected — player unknown to the server: {result.Error}");
                        lock (_lock) ExitWaitingForNetworkLocked();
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
                    if (ShouldWaitOutFailedConnect(result))
                    {
                        EnterWaitingForNetwork(result.Error);
                        return;
                    }
                    lock (_lock) ExitWaitingForNetworkLocked();
                    ReportReconnectFailure(result.Error, new MetaSessionConnectException(result.FailureReason, result.Error));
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
            catch (Exception) when (_disposed)
            {
                // Closed while the server was answering; the game does not expect any more news.
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Reconnection failed: {ex.Message}");
                if (OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true } && IsTransientNetworkError(ex))
                {
                    EnterWaitingForNetwork(ex.Message);
                }
                else
                {
                    lock (_lock) ExitWaitingForNetworkLocked();
                    ReportReconnectFailure(ex.Message, ex);
                }
            }
        }

        private void ReportReconnectFailure(string? detail, Exception failure)
        {
            lock (_lock)
            {
                _reconnectFailure = failure;
                _startingOver = false;
            }
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Failed, detail);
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
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Connected, detail);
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
            => OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true } && ClassifyNetworkError(ex) == true;

        // A failure without a reason is an internal server error, not a refusal: the next probe can
        // succeed, so the queue is kept for it.
        private bool ShouldWaitOutFailedConnect(SessionConnectResult result)
            => result.FailureReason == SessionConnectFailureReason.None
               && OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true };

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
            catch (Exception ex) when (!(OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true } && IsTransientNetworkError(ex)))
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
            List<(string EntityId, string StateTypeName)> knownSubscriptions;
            List<string> knownEntityIds;
            lock (_lock)
            {
                oldSessionId = _sessionId;
                knownSubscriptions = new List<(string, string)>(_subscribedEntities);
                knownEntityIds = knownSubscriptions.Select(s => s.EntityId).Distinct().ToList();
                _sessionId = Guid.Empty;
                _lastAcknowledgedSequence = 0;
                IsSessionConnected = false;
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
            // Closed while the game was deciding; it does not expect any more news.
            if (_disposed) return;

            MetaLog.Info($"[ClientDispatcher] SessionRecoveryAction: {action} (oldSessionId={oldSessionId}, knownEntities={knownEntityIds.Count})");

            switch (action)
            {
                case SessionRecoveryAction.Reconnect:
                    lock (_lock) { _pendingRecoverySubscriptions = knownSubscriptions; }
                    await RecoverViaReconnectAsync(knownSubscriptions);
                    break;
                case SessionRecoveryAction.Restart:
                    await RestartAfterSessionLossAsync(reason);
                    break;
                case SessionRecoveryAction.Disconnect:
                    FailHeldAcrossSession($"Session lost: {reason} (recovery: {action})");
                    lock (_lock) ExitWaitingForNetworkLocked();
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
            // Calls that may outlive a lost session:
            //   1. Idempotent calls (CallCounter > 0) when ResendIdempotent is active.
            //   2. Unsent calls (!WasTransmitted, including Server barriers) when offline queue mode
            //      holds unsent calls — unless an already-transmitted non-idempotent call on the same
            //      entity failed before them (in which case the barrier must fail too so it does not
            //      execute on rolled-back state).
            var allowHoldIdempotent = EffectiveResendIdempotent && SupportsIdempotentCalls;
            var allowHoldUnsent = OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true } && SupportsIdempotentCalls;
            List<PendingRequest> toFail;
            int keptCount = 0;
            lock (_lock)
            {
                if (allowHoldIdempotent || allowHoldUnsent)
                {
                    _heldAcrossSession ??= new List<PendingRequest>();
                    _poisonedEntitiesDuringRecovery ??= new HashSet<(string, string)>();
                    toFail = new List<PendingRequest>();
                    PartitionPendingForSessionLossLocked(
                        _heldAcrossSession,
                        toFail,
                        allowHoldIdempotent,
                        allowHoldUnsent,
                        _poisonedEntitiesDuringRecovery);
                    keptCount = _heldAcrossSession.Count;
                }
                else
                {
                    toFail = _pendingRequests.Values.ToList();
                    _pendingRequests.Clear();
                }
            }
            if (keptCount > 0)
                MetaLog.Info($"[ClientDispatcher] Keeping {keptCount} call(s) across session loss for the next session");

            foreach (var pending in toFail)
            {
                pending.CancellationRegistration.Dispose();
                pending.Tcs.TrySetException(new SessionLostException($"Session lost: {reason}"));
            }
        }

        private void PartitionPendingForSessionLossLocked(
            List<PendingRequest> held,
            List<PendingRequest> failed,
            bool allowHoldIdempotent,
            bool allowHoldUnsent,
            HashSet<(string EntityId, string StateTypeName)> poisonedEntities)
        {
            var ordered = _pendingRequests.Values.OrderBy(p => p.EnqueueSeq).ToList();
            _pendingRequests.Clear();
            foreach (var p in ordered)
            {
                if (allowHoldIdempotent && p.CallCounter > 0)
                {
                    held.Add(p);
                }
                else if (allowHoldUnsent && !p.WasTransmitted && !EntitiesOf(p).Any(poisonedEntities.Contains))
                {
                    held.Add(p);
                }
                else
                {
                    failed.Add(p);
                    // A CrossOptimistic call that is not sent takes its effect on the other entities
                    // away with it, so the calls predicted on them fail too.
                    if (p.CallCounter == 0 && (p.WasTransmitted || p.IsCrossOptimistic))
                        poisonedEntities.UnionWith(EntitiesOf(p));
                }
            }
        }

        /// <summary>The entities the call changed locally.</summary>
        private static IEnumerable<(string EntityId, string StateTypeName)> EntitiesOf(PendingRequest call)
        {
            yield return (call.EntityId, call.StateTypeName);
            if (call.CrossCalls == null) yield break;
            foreach (var record in call.CrossCalls)
                yield return (record.EntityId, record.StateTypeName);
        }

        /// <summary>
        /// Drops the game's entity connections and API clients and tells the game about each. Called on
        /// <see cref="SessionRecoveryAction.Restart"/> with the transport down. Set by <c>MetaClient</c>.
        /// </summary>
        public Action? DropConnectionsHandler { get; set; }

        private async Task RestartAfterSessionLossAsync(string reason)
        {
            lock (_lock)
            {
                _startingOver = true;
                _pendingRecoverySubscriptions = new List<(string, string)>();
                ExitWaitingForNetworkLocked();
            }
            OnConnectionStatusChanged?.Invoke(ConnectionStatus.Disconnected, "Session restart requested");
            try { await _connection.DisconnectAsync(); } catch { /* best effort */ }

            // What follows runs game code, and the transport's thread may have brought us here.
            if (!ImmediateMode) await new GameThreadAwaitable(_gameContext);
            lock (_lock)
            {
                if (_disposed) return;
                ForgetSubscriptionsLocked();
                _broadcastHandlers.Clear();
            }
            try { DropConnectionsHandler?.Invoke(); }
            catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] DropConnectionsHandler threw: {ex.Message}", ex); }
            // Made while the game was deciding, or by it just now, through clients that are gone.
            FailCallsLostWithSession(reason);

            await RecoverViaReconnectAsync(new List<(string EntityId, string StateTypeName)>(), dial: true);
        }

        private void ForgetSubscriptionsLocked()
        {
            _subscribedEntities.Clear();
            _drainOnlySubscriptions.Clear();
            _lastKnownEntitySeq.Clear();
            _snapshotSeq.Clear();
            _offlineTimeWindowTicks.Clear();
            ClearSnapshotTrackingLocked();
        }

        /// <param name="dial">The transport was disconnected on purpose and has to be connected first.</param>
        private async Task RecoverViaReconnectAsync(List<(string EntityId, string StateTypeName)> knownSubscriptions, bool dial = false)
        {
            // A new session ends it. When that session is given up, the game must again be able to
            // open entities from their checkpoints.
            bool wasColdOffline;
            lock (_lock) wasColdOffline = _isColdOfflineMode;
            try
            {
                // Ensure _heldAcrossSession is non-null whenever offline holding / ResendIdempotent
                // is enabled so calls queued in _pendingRequests during a clean cold offline boot
                // (when wal.bin started empty) or during WaitingForNetwork are partitioned into
                // the new session rather than orphaned by StartNew.
                lock (_lock)
                {
                    if (EffectiveResendIdempotent || OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true })
                        _heldAcrossSession ??= new List<PendingRequest>();
                }

                // Explicit StartNew: server allocates a fresh SessionId and binds.
                var fresh = await ConnectWithAuthRecoveryAsync(async () =>
                {
                    if (dial && !_connection.IsConnected) await _connection.ConnectAsync();
                    return await ConnectSessionAsync(Guid.Empty, 0, _clientAppVersion, SessionConnectMode.StartNew);
                });
                if (!fresh.Success)
                {
                    MetaLog.Error($"[ClientDispatcher] StartNew after session-loss failed: {fresh.Error}");
                    if (ShouldWaitOutFailedConnect(fresh))
                    {
                        lock (_lock) _pendingRecoverySubscriptions = knownSubscriptions;
                        EnterWaitingForNetwork(fresh.Error);
                        return;
                    }
                    lock (_lock)
                    {
                        _pendingRecoverySubscriptions = null;
                        ExitWaitingForNetworkLocked();
                    }
                    FailHeldAcrossSession($"Session lost; new session failed: {fresh.Error}");
                    ReportReconnectFailure(fresh.Error, new MetaSessionConnectException(fresh.FailureReason, fresh.Error));
                    return;
                }

                // Install each snapshot as a Refreshed verdict.
                var toResubscribe = CollectResubscribeTargets(knownSubscriptions);
                var (unanswered, unavailable) = await ResubscribeAsRefreshedAsync(toResubscribe);

                // One entity the server cannot load right now costs the session only when offline
                // mode holds calls for it: sent without a subscription they would be refused and
                // lost. Otherwise the other entities keep playing and this one is asked for again.
                if (OfflineOptions != null && (unanswered.Count > 0 || HasHeldCallsFor(unavailable)))
                {
                    // Transient server/silo subscribe error (timeout, silo restart, re-handshake):
                    // preserve all unsent AwaitingResubscribe calls and WAL entries intact, close
                    // the half-initialized session cleanly so the next StartNew won't trigger a
                    // self-supersede notification on this live connection, and retry via WaitingForNetwork.
                    await AbandonUnsentSessionAsync(toResubscribe, wasColdOffline);

                    if (OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true })
                    {
                        EnterWaitingForNetwork("Transient subscribe failure during reconnect");
                        return;
                    }
                    throw new System.IO.IOException("Transient subscribe failure while recovering session.");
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
            catch (Exception) when (_disposed)
            {
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Reconnect recovery failed: {ex.Message}");
                // IsConnected alone does not tell: a polling transport reports connected without having
                // reached the server.
                if (OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true }
                    && !(IsSessionConnected && _connection.IsConnected)
                    && IsTransientNetworkError(ex))
                {
                    // Preserve _heldAcrossSession and _pendingRecoverySubscriptions so the next
                    // reconnect probe finishes recovery.
                    await DropUnansweredConnectionAsync();
                    lock (_lock) _isColdOfflineMode |= wasColdOffline && !IsSessionConnected;
                    EnterWaitingForNetwork(ex.Message);
                    return;
                }
                lock (_lock)
                {
                    _pendingRecoverySubscriptions = null;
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
        /// The entities a new session needs: the ones the player has open, plus the ones subscribed
        /// only to send calls kept for them.
        /// </summary>
        private List<(string EntityId, string StateTypeName)> CollectResubscribeTargets(
            IReadOnlyList<(string EntityId, string StateTypeName)> knownSubscriptions)
        {
            var all = new List<(string EntityId, string StateTypeName)>();
            lock (_lock)
            {
                _drainOnlySubscriptions.Clear();
                var seen = new HashSet<(string, string)>();
                foreach (var subscription in knownSubscriptions)
                {
                    if (_subscribedEntities.Contains(subscription) && seen.Add(subscription))
                        all.Add(subscription);
                }
                foreach (var subscription in _subscribedEntities)
                {
                    if (seen.Add(subscription))
                        all.Add(subscription);
                }
                foreach (var p in _pendingRequests.Values)
                {
                    if (!p.AwaitingResubscribe) continue;
                    var key = (p.EntityId, p.StateTypeName);
                    if (!seen.Add(key)) continue;
                    all.Add(key);
                    _drainOnlySubscriptions.Add(key);
                }
            }
            return all;
        }

        /// <summary>
        /// Gives up a new session whose kept calls were not sent yet and keeps them for the next one.
        /// The session is closed on the server too: replaced later, it would send a supersede
        /// notification to this live connection.
        /// </summary>
        private async Task AbandonUnsentSessionAsync(List<(string EntityId, string StateTypeName)> resubscribeNext, bool coldOfflineMode)
        {
            lock (_lock)
            {
                // A call without a key made meanwhile may outlive the session only when unsent calls
                // are held; otherwise it stays pending and fails with the session.
                var holdUnkeyed = OfflineOptions is { HoldUnsentCallsAcrossSessionLoss: true };
                var awaiting = _pendingRequests.Values
                    .Where(p => p.AwaitingResubscribe && (p.CallCounter > 0 || holdUnkeyed))
                    .OrderBy(p => p.EnqueueSeq)
                    .ToList();
                foreach (var p in awaiting)
                {
                    _pendingRequests.Remove(p.RequestId);
                    p.RequestId = 0;
                }
                _heldAcrossSession ??= new List<PendingRequest>(awaiting.Count);
                _heldAcrossSession.AddRange(awaiting);
                _pendingRecoverySubscriptions = resubscribeNext;
                _sessionId = Guid.Empty;
                IsSessionConnected = false;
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
            List<(string EntityId, string StateTypeName)> drainOnly;
            lock (_lock) drainOnly = _drainOnlySubscriptions.ToList();
            var deadline = DateTime.UtcNow + DrainAnswerTimeout;
            foreach (var key in drainOnly)
            {
                // A call answered "retry later" is sent again and needs the subscription; without it
                // the server would refuse the call for good.
                List<PendingRequest> unanswered;
                lock (_lock)
                {
                    unanswered = _pendingRequests.Values
                        .Where(p => p.EntityId == key.EntityId && p.StateTypeName == key.StateTypeName)
                        .ToList();
                }
                if (unanswered.Count > 0 && !await WaitAnsweredAsync(unanswered, deadline)) continue;

                if (!IsSessionConnected || !_connection.IsConnected) return;

                var unsubscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    // The game is opening it: the server may have run that subscribe already, and an
                    // unsubscribe now would end it. If it fails, the next recovery closes this one.
                    if (_openingSubscriptions.ContainsKey(key)) continue;
                    // Not in the set any more: the game opened and closed it, and unsubscribed itself.
                    if (!_drainOnlySubscriptions.Remove(key) || _subscribedEntities.Contains(key)) continue;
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

            bool walDrained;
            lock (_lock) walDrained = _activeWalEntries.Count == 0 && _walHeaderWritten;
            if (walDrained)
                FlushOfflineStorage(flushToDisk: true, allowDeleteHeaderWhenEmpty: true);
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
            int held = 0;
            lock (_lock)
            {
                foreach (var p in _pendingRequests.Values)
                {
                    if (!p.AwaitingResubscribe) continue;
                    p.AwaitingResubscribe = false;
                    p.QueuedForSend = true;
                    held++;
                }
            }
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
            List<PendingRequest>? toFail;
            lock (_lock)
            {
                toFail = _heldAcrossSession;
                _heldAcrossSession = null;
                _poisonedEntitiesDuringRecovery = null;
            }
            if (toFail == null) return;
            foreach (var p in toFail)
            {
                p.CancellationRegistration.Dispose();
                p.Tcs.TrySetException(new SessionLostException(reason));
            }
        }

        private static (string EntityId, string StateTypeName) KeyOf(SubscriptionResult verdict)
            => (verdict.EntityId, verdict.StateTypeName);

        /// <summary>
        /// Installs the snapshots of Refreshed <paramref name="verdicts"/> and runs on them the pending
        /// Optimistic calls they do not contain, in the order the server applies them.
        /// </summary>
        /// <param name="era">Value of <see cref="_snapshotEra"/> when the snapshots were asked for.</param>
        /// <param name="ticket">Taken from <see cref="_snapshotTicket"/> before the snapshots were asked for.</param>
        /// <param name="reloads">Copy of <see cref="_needsReload"/> made at that time: these requests are served now.</param>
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
            int era,
            long ticket,
            Dictionary<(string EntityId, string StateTypeName), ReloadRequest>? reloads,
            Func<SubscriptionResult, long> lastDispatchedRequestId,
            DeliveryHold hold,
            Func<SubscriptionResult, long>? knownWhenAsked = null,
            bool predictAgain = true,
            Action? beforePredicting = null)
        {
            // Not installed and asked for again. The server counts a snapshot as received: it leaves out
            // the broadcasts that are in it.
            var overtaken = new HashSet<(string EntityId, string StateTypeName)>();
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
                    if (era != _snapshotEra)
                    {
                        // The request can have reached the server in the new session all the same.
                        overtaken.UnionWith(verdicts
                            .Where(v => v.Status == SubscriptionStatus.Refreshed && v.StateTypeName.Length > 0)
                            .Select(KeyOf));
                        return;
                    }
                    if (knownWhenAsked != null)
                        foreach (var v in verdicts)
                            if (IsOvertakenLocked(v, knownWhenAsked(v))) overtaken.Add(KeyOf(v));
                    // Closed by the game while the snapshot was on its way, or newer already.
                    current = verdicts
                        .Where(v => v.StateTypeName.Length == 0 || IsFollowedLocked(KeyOf(v)))
                        .Where(v => !overtaken.Contains(KeyOf(v)))
                        .Where(v => v.Status != SubscriptionStatus.Refreshed || !HasNewerSnapshotLocked(v, ticket))
                        .ToList();
                    refreshed = current.Where(v => v.Status == SubscriptionStatus.Refreshed && v.StateTypeName.Length > 0).ToList();
                    foreach (var v in current)
                    {
                        if (v.Status == SubscriptionStatus.Failed || v.StateTypeName.Length == 0) continue;
                        var key = KeyOf(v);
                        _offlineTimeWindowTicks[key] = v.OfflineTimeWindowTicks;
                        if (v.Status != SubscriptionStatus.Refreshed)
                        {
                            if (v.EntitySequenceNumber > 0) AdvanceSeqLocked(v.EntityId, v.StateTypeName, v.EntitySequenceNumber);
                            continue;
                        }
                        // The snapshot replaces the local view outright, whatever was tracked; the next
                        // Resume claims its sequence.
                        _lastKnownEntitySeq[key] = v.EntitySequenceNumber;
                        _snapshotSeq[key] = v.EntitySequenceNumber;
                        _snapshotCallCounter[key] = CallsTakenAsAppliedUpTo(v.AppliedCallCounter, v.AppliedCrossCalls);
                        _highestLocalAppliedWalCounter[key] = LatestCallIn(v.AppliedCallCounter, v.AppliedCrossCalls);
                        RaiseCallCounterLocked(_highestLocalAppliedWalCounter[key]);
                        _installedTicket[key] = ticket;
                        _installedAtSeq[key] = _nextEnqueueSeq;
                        // Asked for again since: that one is for a later snapshot.
                        if (reloads != null && reloads.TryGetValue(key, out var asked)
                            && _needsReload.TryGetValue(key, out var latest) && latest.Stamp == asked.Stamp)
                            _needsReload.Remove(key);
                        _reloadOnReconnect.Remove(key);
                    }
                }
                LogDiag($"INSTALL ticket={ticket} {string.Join(", ", refreshed.Select(v => $"{v.EntityId} ({v.StateTypeName}) entitySeq={v.EntitySequenceNumber}"))}"
                    + (overtaken.Count > 0 ? $"; overtaken: {string.Join(", ", overtaken)}" : ""));
                foreach (var v in refreshed)
                {
                    if (v.AppliedCallCounter > 0)
                        MarkWalEntriesSettledUpTo(v.EntityId, v.StateTypeName, v.AppliedCallCounter);
                    TrySaveServerSnapshotCheckpoint(
                        v.EntityId,
                        v.StateTypeName,
                        v.EntitySequenceNumber,
                        v.StateBytes,
                        v.OptimisticRandomBytes,
                        v.NamedRandomsBytes,
                        v.ConfigVersions,
                        v.OfflineTimeWindowTicks,
                        v.AppliedCallCounter,
                        v.AppliedCrossCalls);
                }
                await ApplyVerdictsAsync(current, Installing, hold, () =>
                {
                    beforePredicting?.Invoke();
                    if (predictAgain && SupportsIdempotentCalls) PredictPendingCallsOn(refreshed, ticket, lastDispatchedRequestId);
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
                    if (!IsInstalledLocked(v, ticket)) return false;
                    // A hold ends early when the connection is lost.
                    if (IsOvertakenLocked(v, v.EntitySequenceNumber))
                    {
                        _installedTicket.Remove(KeyOf(v));
                        overtaken.Add(KeyOf(v));
                        return false;
                    }
                    _installedAtSeq[KeyOf(v)] = _nextEnqueueSeq;
                    return true;
                }
            }
        }

        // The old copy got something that the snapshot does not have. A sequence that was higher when
        // the snapshot was asked for already says nothing: the entity lost its last writes.
        private bool IsOvertakenLocked(SubscriptionResult snapshot, long knownWhenAsked)
            => snapshot.Status == SubscriptionStatus.Refreshed
               && _lastKnownEntitySeq.TryGetValue(KeyOf(snapshot), out var known)
               && known > knownWhenAsked && known > snapshot.EntitySequenceNumber;

        // One asked for later can have been taken earlier: a new session asks for its entities one after
        // another while a reload asks for one of them. The server sends no broadcast that is in a
        // snapshot it has just taken, so what that one has more would come from nowhere else.
        private bool HasNewerSnapshotLocked(SubscriptionResult snapshot, long ticket)
            => _installedTicket.TryGetValue(KeyOf(snapshot), out var installed) && installed > ticket
               && _snapshotSeq.TryGetValue(KeyOf(snapshot), out var installedSeq) && installedSeq >= snapshot.EntitySequenceNumber;

        // False when the entity was closed since, or opened again: then it has a newer copy.
        private bool IsInstalledLocked(SubscriptionResult v, long ticket)
            => _installedTicket.TryGetValue(KeyOf(v), out var installed) && installed == ticket;

        // The snapshots erased the predictions of the pending calls.
        private void PredictPendingCallsOn(List<SubscriptionResult> refreshed, long ticket, Func<SubscriptionResult, long> lastDispatchedRequestId)
        {
            PredictionRebuild rebuild;
            var disordered = new HashSet<(string EntityId, string StateTypeName)>();
            lock (_lock)
            {
                var replaced = refreshed.Where(v => IsInstalledLocked(v, ticket)).Select(v => new ReplacedEntity
                {
                    Key = KeyOf(v),
                    LastDispatchedRequestId = lastDispatchedRequestId(v),
                    AppliedCallCounter = v.AppliedCallCounter,
                    LastClientTimeTicks = v.LastClientTimeTicks,
                    CrossCalls = v.AppliedCrossCalls,
                    InstalledAtSeq = _installedAtSeq.TryGetValue(KeyOf(v), out var seq) ? seq : _nextEnqueueSeq,
                }).ToList();
                if (replaced.Count == 0) return;
                rebuild = PrepareRebuildLocked(replaced);
                if (!rebuild.HasWork) return;

                // Made on the new copy already, by a handler of a missed broadcast: it ran before the
                // older calls that follow now.
                foreach (var entity in replaced)
                    foreach (var call in _pendingRequests.Values.Concat(_answeredMeanwhile))
                        if (call.IsOptimistic && call.EnqueueSeq > entity.InstalledAtSeq && EntitiesOf(call).Contains(entity.Key))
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
            var calls = _pendingRequests.Values.Concat(_answeredMeanwhile).OrderBy(p => p.EnqueueSeq).ToList();
            var restamped = new HashSet<PendingRequest>();
            foreach (var entity in replaced)
            {
                entity.IsOpen = _subscribedEntities.Contains(entity.Key);
                entity.Missing.UnionWith(PrepareRepredictionLocked(
                    entity.Key,
                    calls.Where(p => p.EnqueueSeq <= entity.InstalledAtSeq),
                    entity.LastDispatchedRequestId, entity.AppliedCallCounter, entity.LastClientTimeTicks,
                    restamped));
            }
            return NewRebuild(replaced, calls, restamped);
        }

        // For an entity opened from its saved copy while offline. Every call above the copy's counter is
        // still here, in _heldAcrossSession or pending; none is answered before the network returns.
        // The other entities may be on older or newer copies of theirs, or not open.
        private PredictionRebuild PrepareColdRebuildLocked((string EntityId, string StateTypeName) key, OfflineEntityCheckpoint checkpoint)
        {
            var calls = (_heldAcrossSession ?? Enumerable.Empty<PendingRequest>())
                .Concat(_pendingRequests.Values)
                .OrderBy(p => p.EnqueueSeq)
                .ToList();
            var entity = new ReplacedEntity
            {
                Key = key,
                AppliedCallCounter = checkpoint.AppliedCallCounter,
                CrossCalls = checkpoint.AppliedCrossCalls,
                InstalledAtSeq = _nextEnqueueSeq,
                IsOpen = true,
            };
            _highestLocalAppliedWalCounter[key] = LatestCallIn(checkpoint.AppliedCallCounter, checkpoint.AppliedCrossCalls);
            foreach (var p in calls)
            {
                if (!p.IsOptimistic || p.CallCounter == 0 || !EntitiesOf(p).Contains(key)) continue;
                NoteInLocalCopyLocked(key, p.CallCounter);
                if (p.EntityId == key.EntityId && p.StateTypeName == key.StateTypeName && !entity.Contains(p))
                    entity.Missing.Add(p);
            }
            _installedAtSeq[key] = _nextEnqueueSeq;
            return NewRebuild(new[] { entity }, calls, new HashSet<PendingRequest>(), fromSavedCopy: true);
        }

        private PredictionRebuild NewRebuild(IReadOnlyList<ReplacedEntity> replaced, List<PendingRequest> calls,
            HashSet<PendingRequest> restamped, bool fromSavedCopy = false)
            => new(
                replaced,
                calls.Where(p => p.IsOptimistic).ToList(),
                restamped,
                key => { lock (_lock) return _subscribedEntities.Contains(key); },
                id => CapabilitiesGate.TranslateServerToClient(Annotated, id),
                // The first session replaces every open copy by a snapshot anyway.
                fromSavedCopy ? _ => { } : FinishRebuild,
                fromSavedCopy);

        // Of a snapshot. It may lack a part of that call: predicting the call on it adds the part.
        private static long LatestCallIn(long appliedCallCounter, AppliedCrossCalls? appliedCrossCalls)
            => Math.Max(appliedCallCounter, appliedCrossCalls?.CallCounter ?? 0);

        // Of the latest cross-entity call itself the snapshot can have a part, see ReplacedEntity.Contains.
        private static long CallsTakenAsAppliedUpTo(long appliedCallCounter, AppliedCrossCalls? appliedCrossCalls)
            => Math.Max(appliedCallCounter, (appliedCrossCalls?.CallCounter ?? 0) - 1);

        private void NoteInLocalCopiesLocked(PendingRequest call)
        {
            foreach (var key in EntitiesOf(call)) NoteInLocalCopyLocked(key, call.CallCounter);
        }

        private void NoteInLocalCopyLocked((string EntityId, string StateTypeName) key, long callCounter)
        {
            if (!_highestLocalAppliedWalCounter.TryGetValue(key, out var highest) || callCounter > highest)
                _highestLocalAppliedWalCounter[key] = callCounter;
        }

        private void FinishRebuild(PredictionRebuild rebuild)
        {
            lock (_lock)
                foreach (var call in rebuild.Calls)
                    if (call.CallCounter > 0) NoteInLocalCopiesLocked(call);
            SaveChangedCrossCalls(rebuild.Calls);

            // Calls are answered in order, so after the last one a single reload covers them all.
            var lastUnclear = new Dictionary<(string EntityId, string StateTypeName), PendingRequest>();
            foreach (var (call, unclear) in rebuild.UnclearUntilAnswered)
                // The others were computed from the answer that is not known here.
                foreach (var key in EntitiesOf(call).Append(unclear))
                    if (!lastUnclear.TryGetValue(key, out var last) || call.EnqueueSeq > last.EnqueueSeq) lastUnclear[key] = call;
            var reload = new HashSet<(string EntityId, string StateTypeName)>();
            foreach (var (key, call) in lastUnclear)
            {
                lock (_lock) (call.ReloadWhenAnswered ??= new HashSet<(string EntityId, string StateTypeName)>()).Add(key);
                // Answered meanwhile, so nobody would look at it any more.
                if (call.Tcs.Task.IsCompleted) reload.Add(key);
            }
            if (reload.Count > 0) RequestReload(reload, withLinked: false);
            if (rebuild.Stale.Count == 0) return;
            MetaLog.Info($"[ClientDispatcher] Pending calls went another way on the new state; reloading {string.Join(", ", rebuild.Stale.Select(k => k.EntityId))}");
            RequestReload(rebuild.Stale, withLinked: true);
        }

        // On the new state a call can do something else to the other entities. The journal must say the
        // same as the checkpoints of the new snapshots, or a restarted client builds copies that disagree.
        private void SaveChangedCrossCalls(IReadOnlyList<PendingRequest> calls)
        {
            var storage = OfflineOptions?.Storage;
            if (storage is not { IsAvailable: true } || string.IsNullOrEmpty(PlayerId)) return;
            lock (_walSync)
            {
                var changed = new List<OfflineWalEntry>();
                lock (_lock)
                {
                    if (_disposed) return;
                    foreach (var call in calls)
                    {
                        if (call.CrossCalls == null || !_activeWalEntries.TryGetValue(call.CallCounter, out var entry)
                            || IsSame(entry.CrossCalls, call.CrossCalls)) continue;
                        entry.CrossCalls = ToWalCrossCalls(call.CrossCalls);
                        changed.Add(entry);
                    }
                    if (changed.Count == 0) return;
                    _walDirty = true;
                    _hasObsoleteEntriesInWal = true;
                }
                try
                {
                    foreach (var entry in changed) storage.AppendWalEntry(PlayerId!, entry);
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[ClientDispatcher] Failed to update {changed.Count} offline WAL entries: {ex.Message}", ex);
                }
            }
        }

        private static bool IsSame(List<OfflineWalCrossCall>? saved, IReadOnlyList<CrossEntityLocalResult> calls)
        {
            if (saved == null || saved.Count != calls.Count) return false;
            for (int i = 0; i < calls.Count; i++)
            {
                if (saved[i].Path != calls[i].Path || saved[i].EntityId != calls[i].EntityId
                    || saved[i].StateTypeName != calls[i].StateTypeName || saved[i].MethodId != calls[i].MethodId
                    || !saved[i].ArgsBytes.AsSpan().SequenceEqual(calls[i].ArgsBytes)
                    || !saved[i].ResultBytes.AsSpan().SequenceEqual(calls[i].ResultBytes)) return false;
            }
            return true;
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
        /// Calls not sent in this session yet get the time the server will run them at. On an
        /// <c>[OfflineReplay]</c> entity it keeps their own time, except that it accepts none older
        /// than the window and none earlier than the player's previous call there
        /// (<paramref name="lastClientTimeTicks"/>, from any device). A Server call always runs at the
        /// current time, so the Optimistic calls queued behind it do too.
        /// </remarks>
        private List<PendingRequest> PrepareRepredictionLocked(
            (string EntityId, string StateTypeName) key,
            IEnumerable<PendingRequest> calls,
            long lastDispatchedRequestId,
            long appliedCallCounter,
            long lastClientTimeTicks,
            HashSet<PendingRequest> restamped)
        {
            var notInSnapshot = calls
                .Where(p => p.EntityId == key.EntityId && p.StateTypeName == key.StateTypeName
                    && p.RequestId > lastDispatchedRequestId
                    && !(p.CallCounter > 0 && p.CallCounter <= appliedCallCounter))
                .OrderBy(p => p.RequestId)
                .ToList();
            var toRun = new List<PendingRequest>(notInSnapshot.Count);
            var now = ServerTimeTicks;
            _offlineTimeWindowTicks.TryGetValue(key, out var offlineWindowTicks);
            long minAllowedTicks = lastClientTimeTicks;
            foreach (var p in notInSnapshot)
            {
                // Never sent in this session: no copy with the old time is waiting on the server.
                if ((p.AwaitingResubscribe || !p.WasTransmitted) && (p.IsOptimistic || offlineWindowTicks > 0))
                {
                    var keepsTime = p.IsOptimistic && offlineWindowTicks > 0 && p.CallCounter > 0 && p.ServerTimeTicks > 0;
                    // Not above now: a fast device clock would go past the server's MaxClientTimeSkew.
                    var ticks = keepsTime
                        ? Math.Max(Math.Min(p.ServerTimeTicks, now), now - offlineWindowTicks)
                        : now;
                    ticks = Math.Max(ticks, minAllowedTicks);
                    if (ticks != p.ServerTimeTicks) restamped.Add(p);
                    p.ServerTimeTicks = ticks;
                    p.PreserveOfflineTime = keepsTime;
                    if (p.CallCounter > 0 && _activeWalEntries.TryGetValue(p.CallCounter, out var walEntry)
                        && (walEntry.ServerTimeTicks != p.ServerTimeTicks || walEntry.PreserveOfflineTime != p.PreserveOfflineTime))
                    {
                        walEntry.ServerTimeTicks = p.ServerTimeTicks;
                        walEntry.PreserveOfflineTime = p.PreserveOfflineTime;
                        _walDirty = true;
                    }
                }
                minAllowedTicks = Math.Max(minAllowedTicks, Math.Min(p.ServerTimeTicks, now));
                if (!p.IsOptimistic) continue;

                p.WasRepredicted = true;
                p.Debug = null;
                if (p.CallCounter > 0) NoteInLocalCopyLocked(key, p.CallCounter);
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
        private async Task<(List<(string EntityId, string StateTypeName)> Unanswered, List<(string EntityId, string StateTypeName)> Unavailable)> ResubscribeAsRefreshedAsync(IReadOnlyList<(string EntityId, string StateTypeName)> subscriptions)
        {
            long ticket;
            int era;
            Dictionary<(string EntityId, string StateTypeName), ReloadRequest> reloads;
            lock (_lock)
            {
                era = _snapshotEra;
                ticket = ++_snapshotTicket;
                reloads = new Dictionary<(string EntityId, string StateTypeName), ReloadRequest>(_needsReload);
                _snapshotsOnTheWay++;
            }
            try
            {
                var fetched = new Dictionary<(string EntityId, string StateTypeName), FetchedSnapshot>();
                var (unanswered, unavailable) = await FetchSnapshotsOfOneMomentAsync(subscriptions, fetched);
                if (fetched.Count == 0) return (unanswered, unavailable);

                // Not from the start: an entity the server fails to load would stop the whole session
                // for as long. These have just answered.
                var hold = new DeliveryHold(this);
                lock (_lock) _reloadHolds.Add(hold);
                try
                {
                    await _ordering.WhenDeliveryEnds();
                    List<(string EntityId, string StateTypeName)> overtaken;
                    lock (_lock) overtaken = fetched.Where(f => IsOvertakenLocked(f.Value.Verdict, f.Value.KnownWhenAsked)).Select(f => f.Key).ToList();
                    if (overtaken.Count > 0)
                    {
                        var (lost, missed) = await FetchSnapshotsOfOneMomentAsync(overtaken, fetched);
                        unanswered.AddRange(lost);
                        unavailable.AddRange(missed);
                    }
                    await InstallSnapshotsAsync(
                        fetched.Values.Select(s => s.Verdict).ToList(), era, ticket, reloads,
                        v => fetched[KeyOf(v)].LastDispatchedRequestId, hold, v => fetched[KeyOf(v)].KnownWhenAsked);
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
                lock (_lock) EndSnapshotLocked();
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

        private async Task<(List<(string EntityId, string StateTypeName)> Unanswered, List<(string EntityId, string StateTypeName)> Unavailable)> FetchSnapshotsOfOneMomentAsync(
            IReadOnlyList<(string EntityId, string StateTypeName)> subscriptions,
            Dictionary<(string EntityId, string StateTypeName), FetchedSnapshot> fetched)
        {
            var (unanswered, unavailable) = await FetchSnapshotsAsync(subscriptions, fetched);
            for (int attempt = 0; attempt < SnapshotsOfOneMomentAttempts; attempt++)
            {
                List<(string EntityId, string StateTypeName)> behind;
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
        private List<(string EntityId, string StateTypeName)> SnapshotsBehindLocked(
            Dictionary<(string EntityId, string StateTypeName), FetchedSnapshot> fetched)
        {
            var behind = new List<(string EntityId, string StateTypeName)>();
            foreach (var call in _pendingRequests.Values.Concat(_answeredMeanwhile))
            {
                if (call.CrossCalls is not { Count: > 0 }) continue;
                int latest = 0;
                foreach (var key in EntitiesOf(call))
                    if (fetched.TryGetValue(key, out var snapshot) && ShowsCall(snapshot, call)) latest = Math.Max(latest, snapshot.Order);
                foreach (var key in EntitiesOf(call))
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

        private async Task<(List<(string EntityId, string StateTypeName)> Unanswered, List<(string EntityId, string StateTypeName)> Unavailable)> FetchSnapshotsAsync(
            IReadOnlyList<(string EntityId, string StateTypeName)> subscriptions,
            Dictionary<(string EntityId, string StateTypeName), FetchedSnapshot> fetched)
        {
            var unanswered = new List<(string EntityId, string StateTypeName)>();
            var unavailable = new List<(string EntityId, string StateTypeName)>();
            foreach (var (entityId, stateTypeName) in subscriptions)
            {
                try
                {
                    long knownWhenAsked;
                    lock (_lock) _lastKnownEntitySeq.TryGetValue((entityId, stateTypeName), out knownWhenAsked);
                    var sub = await _connection.SubscribeAsync(entityId, ClientStateTypeId(stateTypeName));
                    if (!sub.Success)
                    {
                        if (sub.IsPermanentFailure || sub.FeatureRequirement != null)
                        {
                            // Permanent server refusal (access denied, unknown entity/state type,
                            // breaking schema): remove subscription and drop WAL entries so they
                            // do not loop forever.
                            lock (_lock)
                            {
                                var key = (entityId, stateTypeName);
                                ForgetSubscriptionLocked(key);
                                _highestLocalAppliedWalCounter.Remove(key);
                            }
                            fetched.Remove((entityId, stateTypeName));
                            MetaLog.Error($"[ClientDispatcher] Permanently refused re-subscribe to {entityId}: {sub.Error}");
                            HandleRefusedEntitySubscription(entityId, stateTypeName, sub.Error ?? "Entity subscribe refused");
                            continue;
                        }

                        // Silo restart, Orleans timeout, storage error — or any refusal by a server
                        // that does not report IsPermanentFailure.
                        unavailable.Add((entityId, stateTypeName));
                        MetaLog.Error($"[ClientDispatcher] Failed to re-subscribe to {entityId}: {sub.Error}");
                        continue;
                    }
                    var verdict = new SubscriptionResult
                    {
                        EntityId = entityId,
                        StateTypeName = stateTypeName,
                        Status = SubscriptionStatus.Refreshed,
                        EntitySequenceNumber = sub.EntitySequenceNumber,
                        StateBytes = sub.StateBytes,
                        OptimisticRandomBytes = sub.OptimisticRandomBytes,
                        NamedRandomsBytes = sub.NamedRandomsBytes,
                        ConfigVersions = sub.ConfigVersions,
                        // The verdict replaces the entity's overlay; dropping it would clear it.
                        AugmentedCapabilities = sub.AugmentedCapabilities,
                        AppliedCallCounter = sub.AppliedCallCounter,
                        OfflineTimeWindowTicks = sub.OfflineTimeWindowTicks,
                        LastClientTimeTicks = sub.LastClientTimeTicks,
                        AppliedCrossCalls = sub.AppliedCrossCalls,
                    };
                    var order = fetched.Count == 0 ? 1 : fetched.Values.Max(s => s.Order) + 1;
                    fetched[(entityId, stateTypeName)] = new FetchedSnapshot(verdict, sub.LastDispatchedRequestId, order, knownWhenAsked);
                    LogDiag($"SNAPSHOT entity={entityId} ({stateTypeName}) entitySeq={sub.EntitySequenceNumber} known={knownWhenAsked} lastReq={sub.LastDispatchedRequestId}");
                    MetaLog.Info($"[ClientDispatcher] Re-subscribed to {entityId}");
                }
                catch (Exception ex)
                {
                    unanswered.Add((entityId, stateTypeName));
                    MetaLog.Error($"[ClientDispatcher] Failed to re-subscribe to {entityId}: {ex.Message}");
                }
            }

            return (unanswered, unavailable);
        }

        private bool HasHeldCallsFor(List<(string EntityId, string StateTypeName)> entities)
        {
            if (entities.Count == 0) return false;
            lock (_lock)
            {
                foreach (var p in _pendingRequests.Values)
                    if (p.AwaitingResubscribe && entities.Contains((p.EntityId, p.StateTypeName)))
                        return true;
            }
            return false;
        }

        // The server holds no subscription for these. Claimed on the next Resume they would fail the
        // whole reclaim and send the session into recovery again.
        private void DropSubscriptions(List<(string EntityId, string StateTypeName)> entities)
        {
            if (entities.Count == 0) return;
            lock (_lock)
            {
                foreach (var key in entities) ForgetSubscriptionLocked(key);
            }
        }

        private void ClearSnapshotTrackingLocked()
        {
            _snapshotEra++;
            _snapshotCallCounter.Clear();
            _installedAtSeq.Clear();
            _installedTicket.Clear();
            _needsReload.Clear();
            _reloadOnReconnect.Clear();
            _answeredMeanwhile.Clear();
        }

        private void ForgetSubscriptionLocked((string EntityId, string StateTypeName) key)
        {
            _subscribedEntities.Remove(key);
            _lastKnownEntitySeq.Remove(key);
            _snapshotSeq.Remove(key);
            _snapshotCallCounter.Remove(key);
            _offlineTimeWindowTicks.Remove(key);
            _installedAtSeq.Remove(key);
            _installedTicket.Remove(key);
            _needsReload.Remove(key);
            _reloadOnReconnect.Remove(key);
        }

        // An entity never reports a counter this client instance did not use. Counters of calls that
        // are not journaled are lost with the process while the instance id is restored with the WAL;
        // reused, they would make the server answer AlreadyApplied to a call it never ran.
        private void RaiseCallCounterLocked(long usedCallCounter)
        {
            if (usedCallCounter > _nextCallCounter)
                _nextCallCounter = usedCallCounter;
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
            RequestReload(new[] { (lost.EntityId, stateTypeName) }, withLinked: false);
        }

        private readonly struct ReloadRequest
        {
            public ReloadRequest(long stamp, bool withLinked)
            {
                Stamp = stamp;
                WithLinked = withLinked;
            }

            // A request made while a reload is running may be about something that happened after its
            // snapshot was taken, so it is served by the next one.
            public long Stamp { get; }
            // Together with the entities that pending calls connect to it: their predictions were made
            // from each other's answers, and corrected one at a time they could go on contradicting.
            public bool WithLinked { get; }
        }

        // Entities whose local copy is known to be wrong or no longer updated, until a new snapshot is
        // installed. A Resume asks for their snapshots whatever their sequence.
        private readonly Dictionary<(string EntityId, string StateTypeName), ReloadRequest> _needsReload = new();
        // Reloading them again and again did not help; the next Resume still asks for their snapshots.
        private readonly HashSet<(string EntityId, string StateTypeName)> _reloadOnReconnect = new();
        private long _reloadStamp;
        private bool _reloadLoopRunning;

        private void RequestReload(IEnumerable<(string EntityId, string StateTypeName)> entities, bool withLinked)
        {
            lock (_lock)
            {
                foreach (var key in entities)
                {
                    if (!IsFollowedLocked(key)) continue;
                    var alreadyLinked = _needsReload.TryGetValue(key, out var previous) && previous.WithLinked;
                    _needsReload[key] = new ReloadRequest(++_reloadStamp, withLinked || alreadyLinked);
                }
            }
            EnsureReloadLoop();
        }

        private void EnsureReloadLoop()
        {
            lock (_lock)
            {
                if (_reloadLoopRunning || _needsReload.Count == 0 || _disposed || _sessionHolds.Count > 0) return;
                _reloadLoopRunning = true;
            }
            _ = RunReloadLoopAsync();
        }

        private async Task RunReloadLoopAsync()
        {
            // Entities the server keeps failing to load.
            var attempts = new Dictionary<(string EntityId, string StateTypeName), int>();
            for (int round = 1; ; round++)
            {
                List<(string EntityId, string StateTypeName)> toReload;
                CancellationToken token;
                lock (_lock)
                {
                    foreach (var key in _needsReload.Keys.Where(k => !IsFollowedLocked(k)).ToList()) _needsReload.Remove(key);
                    if (round > ReloadRounds && _needsReload.Count > 0)
                    {
                        MetaLog.Error($"[ClientDispatcher] Reloading {string.Join(", ", _needsReload.Keys.Select(k => k.EntityId))} did not settle; their state may differ from the server's until the next reconnect");
                        _reloadOnReconnect.UnionWith(_needsReload.Keys);
                        _needsReload.Clear();
                    }
                    toReload = WithLinkedEntitiesLocked();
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
                    var givenUp = new List<(string EntityId, string StateTypeName)>();
                    lock (_lock)
                    {
                        foreach (var key in unavailable)
                        {
                            // Only connected to one that has to be reloaded; it still has its subscription.
                            if (!_needsReload.ContainsKey(key)) continue;
                            attempts.TryGetValue(key, out var attempt);
                            attempts[key] = ++attempt;
                            if (attempt >= LostSubscriptionReloadAttempts) givenUp.Add(key);
                            else longestWait = Math.Max(longestWait, attempt);
                        }
                    }
                    DropSubscriptions(givenUp);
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
                    lock (_lock)
                        foreach (var key in toReload) _needsReload.Remove(key);
                }
            }
        }

        private List<(string EntityId, string StateTypeName)> WithLinkedEntitiesLocked()
        {
            var group = new HashSet<(string EntityId, string StateTypeName)>(
                _needsReload.Where(kv => kv.Value.WithLinked).Select(kv => kv.Key));
            bool grew = group.Count > 0;
            while (grew)
            {
                grew = false;
                foreach (var call in _pendingRequests.Values)
                {
                    if (call.CrossCalls is not { Count: > 0 } || !EntitiesOf(call).Any(group.Contains)) continue;
                    foreach (var key in EntitiesOf(call))
                        if (_subscribedEntities.Contains(key)) grew |= group.Add(key);
                }
            }
            group.UnionWith(_needsReload.Keys);
            group.ExceptWith(_openingSubscriptions.Keys);
            return group.ToList();
        }

        // An unsubscribe can cross the server's notice; reloading would subscribe the entity again.
        private bool IsFollowedLocked((string EntityId, string StateTypeName) key)
            => _subscribedEntities.Contains(key) || _drainOnlySubscriptions.Contains(key) || _openingSubscriptions.ContainsKey(key);

        private const int LostSubscriptionReloadAttempts = 10;
        // Each round normally settles what it was started for. The limit only stops predictions that
        // never agree with the server from reloading forever.
        private const int ReloadRounds = 50;

        // Transport notification: the reason arrives as text on every transport, so supersede is
        // recognised by the wording the server uses for it.
        private void HandleSessionTerminated(string reason)
        {
            if (reason.Contains("superseded", StringComparison.OrdinalIgnoreCase)) HandleSuperseded(reason);
            else HandleRequireSessionReconnect(reason);
        }

        private void HandleSuperseded(string reason)
        {
            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                if (_terminated || _disposed) return; // Already handled (transport event + RPC error can both fire)

                // A restart supersedes our OWN previous session, and the server notifies the
                // observers of the session it is replacing — which still includes this connection,
                // since the transport never dropped. Treating that as a termination would kill the
                // session the restart just created: the notification is about the session we
                // deliberately abandoned, not about us.
                if (_expectSelfSupersede)
                {
                    _expectSelfSupersede = false;
                    if (DateTime.UtcNow < _selfSupersedeDeadline)
                    {
                        MetaLog.Info("[ClientDispatcher] Ignoring self-supersede notification from our own session restart.");
                        return;
                    }
                }

                _terminated = true;

                MetaLog.Warning($"[ClientDispatcher] Session terminated: {reason}");
                ForgetSubscriptionsLocked();
                _heldBy = null;
                _ordering.Reset(1);
                IsSessionConnected = false;
                ExitWaitingForNetworkLocked();
                _pendingRecoverySubscriptions = null;
                _startingOver = false;

                pendingToFail = _pendingRequests.Values.ToList();
                _pendingRequests.Clear();
                if (_heldAcrossSession != null) { pendingToFail.AddRange(_heldAcrossSession); _heldAcrossSession = null; }
                _poisonedEntitiesDuringRecovery = null;
            }

            // Another device took over the player's session: drop remaining unsettled WAL
            // entries on disk and notify listener so offline progress is not silently lost.
            List<(string EntityId, ushort MethodId)>? droppedWal = null;
            bool shouldClearStorage = false;
            bool closed;
            lock (_walSync)
            {
                lock (_lock)
                {
                    // The files may belong to the next client already.
                    closed = _disposed;
                    if (_activeWalEntries.Count > 0)
                    {
                        droppedWal = new List<(string, ushort)>(_activeWalEntries.Count);
                        foreach (var e in _activeWalEntries.Values.OrderBy(x => x.CallCounter))
                            droppedWal.Add((e.EntityId, e.MethodId));
                        _activeWalEntries.Clear();
                    }
                    if (!closed && (droppedWal != null || _walHeaderWritten || _walDirty || _hasObsoleteEntriesInWal))
                    {
                        shouldClearStorage = true;
                        _walDirty = false;
                        _hasObsoleteEntriesInWal = false;
                        _walHeaderWritten = false;
                    }
                }
                if (shouldClearStorage && OfflineOptions?.Storage is { IsAvailable: true } st && !string.IsNullOrEmpty(PlayerId))
                {
                    try { st.ClearWalAndHeader(PlayerId!); }
                    catch (Exception ex) { MetaLog.Warning($"[ClientDispatcher] Failed to clear WAL on session supersede: {ex.Message}"); }
                }
            }
            if (droppedWal != null && OfflineOptions?.SyncListener is { } syncListener)
            {
                foreach (var (eid, mid) in droppedWal)
                {
                    try { syncListener.OnWalEntryDropped(eid, mid, reason); }
                    catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnWalEntryDropped threw: {ex.Message}", ex); }
                }
            }

            // Fail TCS outside lock
            foreach (var pending in pendingToFail)
            {
                pending.CancellationRegistration.Dispose();
                pending.Tcs.TrySetException(new InvalidOperationException($"Session terminated: {reason}"));
            }

            if (!closed) OnSessionSuperseded?.Invoke(reason);
        }

        private RpcCallRequest? TryBuildRequestForSend(PendingRequest pending, out Guid sessionId)
        {
            long ack;
            lock (_lock)
            {
                sessionId = _sessionId;
                if (!_pendingRequests.TryGetValue(pending.RequestId, out var current) || !ReferenceEquals(current, pending))
                    return null;
                pending.WasTransmitted = true;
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
                PreserveOfflineTime = pending.PreserveOfflineTime,
            };
        }

        // Request ids restart at 1 with each new session, so a late answer to a request of the
        // previous session can carry the id of a current one; remove only the request it answers.
        private void RemovePending(PendingRequest pending)
        {
            lock (_lock)
            {
                if (_pendingRequests.TryGetValue(pending.RequestId, out var current) && ReferenceEquals(current, pending))
                    _pendingRequests.Remove(pending.RequestId);
            }
            pending.CancellationRegistration.Dispose();
        }

        /// <summary>
        /// Fail all pending requests. Acquires lock internally.
        /// </summary>
        private void FailAllPendingRequests(string reason, bool sessionLost = false)
        {
            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                pendingToFail = _pendingRequests.Values.ToList();
                _pendingRequests.Clear();
            }

            foreach (var pending in pendingToFail)
            {
                pending.CancellationRegistration.Dispose();
                pending.Tcs.TrySetException(sessionLost
                    ? new SessionLostException(reason)
                    : new InvalidOperationException(reason));
            }
        }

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
                }
            }
        }

        /// <summary>
        /// Number of pending requests awaiting response (including calls held across session loss).
        /// </summary>
        public int PendingRequestCount { get { lock (_lock) return _pendingRequests.Count + (_heldAcrossSession?.Count ?? 0); } }

        /// <summary>
        /// Highest per-entity sequence the client has applied, claimed on the next Resume. Returns 0
        /// when no broadcast has been observed yet (cold subscribe + no broadcast since).
        /// </summary>
        public bool IsInSnapshot(string entityId, string stateTypeName, long entitySequenceNumber)
        {
            if (entitySequenceNumber <= 0) return false;
            lock (_lock)
            {
                return _snapshotSeq.TryGetValue((entityId, stateTypeName), out var snapshotSeq)
                       && entitySequenceNumber <= snapshotSeq;
            }
        }

        public long GetLastKnownEntitySequence(string? entityId, string stateTypeName)
        {
            if (string.IsNullOrEmpty(entityId)) return 0;
            lock (_lock)
            {
                return _lastKnownEntitySeq.TryGetValue((entityId!, stateTypeName), out var seq) ? seq : 0;
            }
        }

        /// <summary>
        /// Reset dispatcher state for session restart (after supersede).
        /// Clears all subscriptions, handlers, buffer, and pending requests. Unsent calls saved in the
        /// offline storage stay there; load them again before connecting.
        /// </summary>
        public void ResetForRestart()
        {
            FlushOfflineStorage(flushToDisk: true, allowDeleteHeaderWhenEmpty: true);
            ResetForRestart("Session restart");
        }

        private void ResetForRestart(string reason)
        {
            List<PendingRequest> pendingToFail;
            lock (_lock)
            {
                ForgetSubscriptionsLocked();
                _highestLocalAppliedWalCounter.Clear();
                // The entries stay on disk. Without these resets the next flush would take the empty
                // map for a fully sent WAL and delete them.
                _activeWalEntries.Clear();
                _walDirty = false;
                _hasObsoleteEntriesInWal = false;
                _walHeaderWritten = false;
                _walBytesAfterCompaction = 0;
                _isColdOfflineMode = false;
                Volatile.Write(ref _minOfflineServerTimeTicks, 0);
                _broadcastHandlers.Clear();
                _ordering.Reset(1);
                _heldBy = null;
                pendingToFail = _pendingRequests.Values.ToList();
                _pendingRequests.Clear();
                if (_heldAcrossSession != null) { pendingToFail.AddRange(_heldAcrossSession); _heldAcrossSession = null; }
                _poisonedEntitiesDuringRecovery = null;
                _pendingRecoverySubscriptions = null;
                _startingOver = false;
                ExitWaitingForNetworkLocked();
                _scheduledRetries.Clear();
                _lifetime.Cancel();
                _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
                _lastAcknowledgedSequence = 0;
                _lastSentAck = 0;
                // The StartNew that follows supersedes our own previous session, and the server
                // notifies that session's observers — us, because the transport never dropped.
                // Arm the one-shot guard so the resulting notification doesn't terminate the
                // session we're about to establish. Only when we actually held a session, no other
                // device has taken it over, and the transport has not dropped: with nothing to supersede
                // the server sends nothing, and a new connection does not get the notice of the old one.
                // An armed guard would sit there waiting to swallow someone else's genuine supersede.
                // Read before the reset below clears it.
                _expectSelfSupersede = _sessionId != Guid.Empty && !_terminated && _connection.IsConnected;
                _selfSupersedeDeadline = DateTime.MaxValue;
                _sessionId = Guid.Empty;
                _nextRequestId = 0;
                // Otherwise the next Resume claims a request id from the old session, and the
                // server skips that far ahead, rejecting the new session's requests as stale.
                _lastCompletedRequestId = 0;
                _terminated = false;
                IsSessionConnected = false;
                _lastHealthStatus = ConnectionHealthStatus.Healthy;
                _lastOfflineSyncState = default;
            }

            foreach (var pending in pendingToFail)
            {
                pending.CancellationRegistration.Dispose();
                pending.Tcs.TrySetException(new InvalidOperationException(reason));
            }
        }

        /// <summary>
        /// Waits for a running recovery to end and keeps new ones from starting. False when it is
        /// still running after <paramref name="timeout"/>.
        /// </summary>
        internal async Task<bool> TryBlockRecoveryAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!TryBeginRecovery())
            {
                if (DateTime.UtcNow >= deadline)
                {
                    MetaLog.Warning("[ClientDispatcher] A session recovery is still running.");
                    return false;
                }
                await Task.Delay(20, cancellationToken);
            }
            return true;
        }

        internal void UnblockRecovery() => EndRecovery();

        /// <summary>
        /// Drops every queued call in memory and the saved ones on disk with their checkpoints. The
        /// transport must be disconnected. Returns the number of saved calls dropped.
        /// </summary>
        internal int DropOfflineProgress(string playerId, string reason)
        {
            var storage = OfflineOptions?.Storage is { IsAvailable: true } s && !string.IsNullOrEmpty(playerId) ? s : null;
            List<OfflineWalEntry> dropped;
            bool onlySettledOnDisk;
            bool wasWaiting;
            OfflineSyncState lastSyncState;
            lock (_lock)
            {
                dropped = _activeWalEntries.Values.ToList();
                onlySettledOnDisk = dropped.Count == 0 && _hasObsoleteEntriesInWal;
                wasWaiting = _isWaitingForNetwork;
                lastSyncState = _lastOfflineSyncState;
                // The session was ended with its transport, so no self-supersede notification will
                // come; the guard armed for one would swallow a genuine supersede later.
                _sessionId = Guid.Empty;
            }
            // Not loaded into memory: written by another build, or kept after a terminated session.
            if (dropped.Count == 0 && !onlySettledOnDisk && storage != null)
                dropped = storage.LoadWalEntries(playerId);

            // Outside _walSync: failing the calls runs game continuations.
            ResetForRestart(reason);

            lock (_walSync)
            {
                lock (_lock)
                {
                    _activeWalEntries.Clear();
                    _walDirty = false;
                    _hasObsoleteEntriesInWal = false;
                    _walHeaderWritten = false;
                    // The listener has yet to hear that the queue is empty.
                    _lastOfflineSyncState = lastSyncState;
                }
                if (storage != null)
                {
                    storage.ClearWalAndHeader(playerId);
                    storage.DeleteAllCheckpoints(playerId);
                    // Storages delete best-effort; saved calls left behind would be sent after all.
                    if (storage.LoadWalEntries(playerId).Count > 0)
                        throw new System.IO.IOException("The offline storage could not delete the saved calls.");
                }
            }

            if (dropped.Count > 0)
                MetaLog.Warning($"[ClientDispatcher] Dropped {dropped.Count} saved offline call(s): {reason}");
            var listener = OfflineOptions?.SyncListener;
            foreach (var entry in dropped.OrderBy(e => e.CallCounter))
            {
                try { listener?.OnWalEntryDropped(entry.EntityId, entry.MethodId, reason); }
                catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnWalEntryDropped threw: {ex.Message}", ex); }
            }
            if (wasWaiting)
                OnConnectionStatusChanged?.Invoke(ConnectionStatus.Disconnected, reason);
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

            // Flush any buffered WAL entries (or wipe empty WAL + ephemeral ClientInstanceId)
            // before tearing down state — unless another device took over, which cleared the storage.
            bool wasTerminated;
            lock (_lock) { wasTerminated = _terminated; }
            if (!wasTerminated)
                FlushOfflineStorage(flushToDisk: true);

            List<PendingRequest> pendingToFail;
            // Not while a write is under way: the next client may open the files when this returns.
            lock (_walSync)
            lock (_lock)
            {
                _disposed = true;
                _isColdOfflineMode = false;
                ExitWaitingForNetworkLocked();
                if (_storageFlushCts != null)
                {
                    _storageFlushCts.Cancel();
                    _storageFlushCts.Dispose();
                    _storageFlushCts = null;
                }
                pendingToFail = _pendingRequests.Values.ToList();
                _pendingRequests.Clear();
                if (_heldAcrossSession != null) { pendingToFail.AddRange(_heldAcrossSession); _heldAcrossSession = null; }
                _poisonedEntitiesDuringRecovery = null;
                _pendingRecoverySubscriptions = null;
                _broadcastHandlers.Clear();
                _offlineTimeWindowTicks.Clear();
                ClearSnapshotTrackingLocked();
                _highestLocalAppliedWalCounter.Clear();
                _activeWalEntries.Clear();
                _ordering.Reset(1);
                _heldBy = null;
                _lifetime.Cancel();
                _lastHealthStatus = ConnectionHealthStatus.Healthy;
                _lastOfflineSyncState = default;
            }

            foreach (var pending in pendingToFail)
            {
                pending.CancellationRegistration.Dispose();
                pending.Tcs.TrySetException(new InvalidOperationException("ClientDispatcher disposed"));
            }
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
            var offline = OfflineOptions;
            var storage = offline?.Storage is { IsAvailable: true } s ? s : null;
            var nowUtcTicks = DateTime.UtcNow.Ticks;

            var queuedCounters = new HashSet<long>();
            lock (_lock) CollectQueuedCountersLocked(queuedCounters);

            // Filter out WAL entries older than MaxWalAge, if configured.
            var validEntries = new List<OfflineWalEntry>(walEntries.Count);
            int expiredCount = 0;
            var cutoffTicks = offline?.MaxWalAge is { } maxAge && maxAge > TimeSpan.Zero ? nowUtcTicks - maxAge.Ticks : 0;
            foreach (var entry in walEntries)
            {
                if (entry.CreatedAtUtcTicks > 0 && entry.CreatedAtUtcTicks < cutoffTicks && !queuedCounters.Contains(entry.CallCounter))
                    expiredCount++;
                else
                    validEntries.Add(entry);
            }

            validEntries.Sort((a, b) => a.CallCounter.CompareTo(b.CallCounter));

            long maxWalCounter = validEntries.Count > 0 ? validEntries[validEntries.Count - 1].CallCounter : 0;
            long maxWalServerTimeTicks = 0;
            foreach (var e in validEntries)
                if (e.ServerTimeTicks > maxWalServerTimeTicks)
                    maxWalServerTimeTicks = e.ServerTimeTicks;

            long maxCheckpointCounter = 0;
            long latestCheckpointServerTime = 0;
            long latestCheckpointSavedUtc = 0;
            foreach (var cp in checkpoints)
            {
                maxCheckpointCounter = Math.Max(maxCheckpointCounter, LatestCallIn(cp.AppliedCallCounter, cp.AppliedCrossCalls));
                if (cp.LastServerTimeTicks > 0 && cp.SavedUtcTicks > latestCheckpointSavedUtc)
                {
                    latestCheckpointServerTime = cp.LastServerTimeTicks;
                    latestCheckpointSavedUtc = cp.SavedUtcTicks;
                }
            }

            long savedServerTime = (header != null && header.LastServerTimeTicks > 0 && header.SavedUtcTicks > 0)
                ? header.LastServerTimeTicks
                : latestCheckpointServerTime;
            long savedUtc = (header != null && header.LastServerTimeTicks > 0 && header.SavedUtcTicks > 0)
                ? header.SavedUtcTicks
                : latestCheckpointSavedUtc;

            long clockOffset = (savedServerTime > 0 && savedUtc > 0) ? (savedServerTime - savedUtc) : 0;
            long estimatedServerTime = Math.Max(nowUtcTicks + clockOffset, maxWalServerTimeTicks);

            lock (_lock)
            {
                queuedCounters.Clear();
                CollectQueuedCountersLocked(queuedCounters);

                // This dispatcher already works with the files: its instance id and clock are
                // current, and an entry it does not track as active was confirmed or dropped.
                bool journalInUse = _walHeaderWritten;
                if (journalInUse)
                    validEntries.RemoveAll(e => !_activeWalEntries.ContainsKey(e.CallCounter));

                if (!journalInUse && queuedCounters.Count == 0)
                {
                    Guid recoveredInstanceId = Guid.Empty;
                    if (validEntries.Count > 0)
                    {
                        if (header != null && header.ClientInstanceId != Guid.Empty)
                        {
                            recoveredInstanceId = header.ClientInstanceId;
                        }
                        else
                        {
                            // Fallback if header.bin was lost on sudden power failure before fsync:
                            // recover ClientInstanceId from the latest WAL entry that carried one.
                            for (int i = validEntries.Count - 1; i >= 0; i--)
                            {
                                if (validEntries[i].ClientInstanceId != Guid.Empty)
                                {
                                    recoveredInstanceId = validEntries[i].ClientInstanceId;
                                    break;
                                }
                            }
                        }
                    }

                    if (recoveredInstanceId != Guid.Empty)
                    {
                        _clientInstanceId = recoveredInstanceId;
                        _walHeaderWritten = header != null;
                    }
                    else
                    {
                        _clientInstanceId = Guid.NewGuid();
                        _walHeaderWritten = false;
                    }

                    _lastServerTimeTicks = estimatedServerTime;
                    _localTimeAtLastSync = nowUtcTicks;
                    Volatile.Write(ref _minOfflineServerTimeTicks, maxWalServerTimeTicks);
                    _activeWalEntries.Clear();
                }

                var recoveredCounter = Math.Max(header?.LastCallCounter ?? 0, Math.Max(maxWalCounter, maxCheckpointCounter));
                if (recoveredCounter > _nextCallCounter)
                    _nextCallCounter = recoveredCounter;

                _clientAppVersion = clientAppVersion;
                SupportsIdempotentCalls = true;

                var toQueue = validEntries.Where(e => !queuedCounters.Contains(e.CallCounter)).ToList();
                if (toQueue.Count > 0)
                {
                    // Anything queued in memory was issued after the calls that are only on disk.
                    var enqueueSeq = FirstQueuedSeqLocked() - toQueue.Count;
                    _heldAcrossSession ??= new List<PendingRequest>(toQueue.Count);
                    foreach (var entry in toQueue)
                    {
                        _heldAcrossSession.Add(new PendingRequest
                        {
                            RequestId = 0,
                            EnqueueSeq = enqueueSeq++,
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
                            WasTransmitted = false,
                            PreserveOfflineTime = entry.PreserveOfflineTime,
                        });
                        _activeWalEntries[entry.CallCounter] = entry;
                    }
                }

                if (enterWaitingForNetwork)
                    _isColdOfflineMode = true;

                // Any connect that follows, a manual reconnect after a failed one included, has to
                // subscribe these entities before the held calls can go out.
                if (enterWaitingForNetwork || validEntries.Count > 0)
                {
                    // Without the list the new session would fail the calls queued so far, also the
                    // ones made offline when wal.bin was empty at startup.
                    _heldAcrossSession ??= new List<PendingRequest>();
                    _pendingRecoverySubscriptions ??= new List<(string EntityId, string StateTypeName)>();
                    foreach (var entry in validEntries)
                    {
                        var key = (entry.EntityId, entry.StateTypeName);
                        if (!_pendingRecoverySubscriptions.Contains(key))
                            _pendingRecoverySubscriptions.Add(key);
                    }
                }
            }

            if (expiredCount > 0)
            {
                if (storage != null && !string.IsNullOrEmpty(PlayerId))
                {
                    try
                    {
                        if (validEntries.Count == 0)
                            storage.ClearWalAndHeader(PlayerId!);
                        else
                            storage.RewriteWalEntries(PlayerId!, validEntries);
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[ClientDispatcher] Failed to rewrite WAL after expiring {expiredCount} entries: {ex.Message}");
                    }
                }
                try { offline?.SyncListener?.OnWalExpired(expiredCount); }
                catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnWalExpired threw: {ex.Message}", ex); }
            }

            if (enterWaitingForNetwork)
            {
                EnterWaitingForNetwork("Cold offline start");
            }
        }

        private void CollectQueuedCountersLocked(HashSet<long> counters)
        {
            foreach (var p in _pendingRequests.Values)
                if (p.CallCounter > 0) counters.Add(p.CallCounter);
            if (_heldAcrossSession == null) return;
            foreach (var p in _heldAcrossSession)
                if (p.CallCounter > 0) counters.Add(p.CallCounter);
        }

        private long FirstQueuedSeqLocked()
        {
            var first = _nextEnqueueSeq + 1;
            foreach (var p in _pendingRequests.Values)
                if (p.EnqueueSeq < first) first = p.EnqueueSeq;
            if (_heldAcrossSession != null)
                foreach (var p in _heldAcrossSession)
                    if (p.EnqueueSeq < first) first = p.EnqueueSeq;
            return first;
        }

        /// <summary>
        /// The entities to subscribe once a new session is up, or null when no offline start, saved
        /// call or interrupted recovery waits for one.
        /// </summary>
        internal IReadOnlyList<(string EntityId, string StateTypeName)>? GetPendingRecovery()
        {
            lock (_lock)
                return _pendingRecoverySubscriptions?.ToList();
        }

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
                if (_sessionId == Guid.Empty) return false;
                _reconnectFailure = null;
            }
            await ReconnectAsync();
            Exception? failure;
            lock (_lock)
            {
                if (IsSessionConnected || _isWaitingForNetwork) return true;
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
        internal async Task CompleteOnlineBootWalDrainAsync(IReadOnlyList<(string EntityId, string StateTypeName)> knownSubscriptions)
        {
            var toResubscribe = CollectResubscribeTargets(knownSubscriptions);
            var (unanswered, unavailable) = await ResubscribeAsRefreshedAsync(toResubscribe);
            if (unanswered.Count > 0 || HasHeldCallsFor(unavailable))
            {
                int unconfirmed;
                lock (_lock) unconfirmed = _activeWalEntries.Count;
                bool waitForNetwork = OfflineOptions is { WaitForNetworkOnExhaustedReconnect: true };
                await AbandonUnsentSessionAsync(toResubscribe, coldOfflineMode: waitForNetwork);

                if (waitForNetwork)
                {
                    EnterWaitingForNetwork("Transient subscribe failure during online boot WAL drain");
                    return;
                }

                throw new OfflineWalDrainException(
                    unavailable.Count > 0
                        ? $"the server could not load {string.Join(", ", unavailable.Select(u => u.EntityId))}"
                        : "connection lost while re-subscribing",
                    unconfirmed,
                    serverResponded: unavailable.Count > 0);
            }
            RequestReload(unavailable, withLinked: false);

            await SendHeldAcrossSessionAsync();
            await FinishDrainAsync();
        }

        /// <summary>
        /// Evaluates whether a local checkpoint may safely be persisted for <paramref name="entityId"/>
        /// (<paramref name="stateTypeName"/>). Skips entities filtered out by
        /// <see cref="OfflineQueueOptions.CheckpointStateTypes"/> or changed by a pending call that is
        /// not in the journal, made to it or from another entity: after a restart nobody would send
        /// that call, and the checkpoint would show it as done.
        /// </summary>
        internal (bool Eligible, long AppliedCallCounter, long EntitySeq, long OfflineWindowTicks) EvaluateLocalCheckpointEligibility(
            string entityId, string stateTypeName)
        {
            if (!IsCheckpointEnabledForStateType(stateTypeName))
                return (false, 0, 0, 0);

            bool hasUnjournaledMutation;
            long appliedCounter;
            long entitySeq;
            long offlineWindow;
            lock (_lock)
            {
                var key = (entityId, stateTypeName);
                hasUnjournaledMutation = _pendingRequests.Values
                    .Concat(_heldAcrossSession ?? Enumerable.Empty<PendingRequest>())
                    .Any(p => p.IsOptimistic && !p.IsJournaled && EntitiesOf(p).Contains(key));
                _highestLocalAppliedWalCounter.TryGetValue(key, out appliedCounter);
                _lastKnownEntitySeq.TryGetValue(key, out entitySeq);
                _offlineTimeWindowTicks.TryGetValue(key, out offlineWindow);
            }

            if (hasUnjournaledMutation)
            {
                MetaLog.Warning(
                    $"[ClientDispatcher] Skipping local offline checkpoint for '{entityId}' ({stateTypeName}) — " +
                    "it was changed by pending calls that are not journaled (methods without Idempotent = true, or calls " +
                    "that change a Shared/Global entity while OfflineQueueOptions.MaxWalAge is not set below the server's mark retention).");
                return (false, 0, 0, 0);
            }

            return (true, appliedCounter, entitySeq, offlineWindow);
        }

        /// <summary>
        /// Flushes buffered WAL bytes (and optionally fsyncs to disk).
        /// When <paramref name="allowDeleteHeaderWhenEmpty"/> is true (app pause, explicit flush,
        /// dispose, post-offline drain) and zero unsettled WAL entries remain, deletes <c>wal.bin</c>
        /// and the ephemeral <c>header.bin</c> (<c>ClientInstanceId</c>). When false (periodic
        /// background timer while online), keeps <c>header.bin</c> alive to avoid rewrite churn.
        /// </summary>
        internal void FlushOfflineStorage(bool flushToDisk, bool allowDeleteHeaderWhenEmpty = true)
        {
            var storage = OfflineOptions?.Storage;
            var playerId = PlayerId;
            if (storage is not { IsAvailable: true } || string.IsNullOrEmpty(playerId))
                return;

            bool shouldFsyncAfter = false;

            // Hold _walSync across BOTH the state check AND file replace/delete so concurrent
            // AppendWalEntry calls on the game thread can never be lost to a racing rewrite/clear.
            lock (_walSync)
            {
                bool clearAll = false;
                bool truncateWalOnly = false;
                OfflineWalHeader? updatedHeader = null;
                List<OfflineWalEntry>? compactEntries = null;

                lock (_lock)
                {
                    // The entries are no longer in memory, which would read as "all sent", and the
                    // files may belong to the next client already.
                    if (_disposed) return;
                    var maxBytes = OfflineOptions?.MaxWalFileBytes ?? (256 * 1024);
                    if (_activeWalEntries.Count == 0)
                    {
                        if (allowDeleteHeaderWhenEmpty)
                        {
                            if (_walHeaderWritten || _walDirty || _hasObsoleteEntriesInWal)
                            {
                                clearAll = true;
                                _walBytesAfterCompaction = 0;
                                _walHeaderWritten = false;
                                _walDirty = false;
                                _hasObsoleteEntriesInWal = false;
                            }
                        }
                        else if (maxBytes > 0 && storage.GetWalByteLength(playerId!) > maxBytes)
                        {
                            truncateWalOnly = true;
                            _walBytesAfterCompaction = 0;
                            updatedHeader = BuildWalHeaderLocked(_nextCallCounter);
                            _walHeaderWritten = true;
                            _walDirty = false;
                            _hasObsoleteEntriesInWal = false;
                        }
                        else
                        {
                            _walDirty = false;
                        }
                    }
                    else if (flushToDisk || _walDirty)
                    {
                        if (allowDeleteHeaderWhenEmpty)
                            updatedHeader = BuildWalHeaderLocked(_nextCallCounter);
                        _walHeaderWritten = true;
                        _walDirty = false;
                        if (_hasObsoleteEntriesInWal
                            && (allowDeleteHeaderWhenEmpty || IsWalDueForCompaction(storage, playerId!, maxBytes)))
                        {
                            compactEntries = _activeWalEntries.Values.OrderBy(e => e.CallCounter).ToList();
                            _hasObsoleteEntriesInWal = false;
                            updatedHeader ??= BuildWalHeaderLocked(_nextCallCounter);
                        }
                        shouldFsyncAfter = flushToDisk;
                    }
                }

                try
                {
                    if (clearAll)
                    {
                        storage.ClearWalAndHeader(playerId!);
                        return;
                    }
                    // Entries dropped below may carry the highest used call counter, and then only the
                    // header remembers it. Header first: a kill in between must not lose it.
                    if (updatedHeader != null)
                        storage.SaveHeader(playerId!, updatedHeader);
                    if (truncateWalOnly)
                    {
                        storage.RewriteWalEntries(playerId!, Array.Empty<OfflineWalEntry>());
                        return;
                    }
                    if (compactEntries != null)
                    {
                        storage.RewriteWalEntries(playerId!, compactEntries);
                        Volatile.Write(ref _walBytesAfterCompaction, storage.GetWalByteLength(playerId!));
                    }
                }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[ClientDispatcher] FlushOfflineStorage failed: {ex.Message}");
                }
            }

            // Run fsync OUTSIDE _walSync so AppendWalEntry on the game thread never waits for flash sync.
            if (shouldFsyncAfter)
            {
                try { storage.Flush(flushToDisk: true); }
                catch (Exception ex) { MetaLog.Warning($"[ClientDispatcher] FlushOfflineStorage fsync failed: {ex.Message}"); }
            }
        }

        private long _walBytesAfterCompaction;

        // Unsent calls alone can exceed the limit, and rewriting the file then frees almost nothing.
        // Waiting until it doubles keeps the cost of a long drain linear instead of a full rewrite and
        // fsync for every confirmed call.
        private bool IsWalDueForCompaction(IOfflineStorage storage, string playerId, long maxBytes)
            => maxBytes > 0
               && storage.GetWalByteLength(playerId) > Math.Max(maxBytes, 2 * Volatile.Read(ref _walBytesAfterCompaction));

        private bool IsCheckpointEnabledForStateType(string stateTypeName)
        {
            var filter = OfflineOptions?.CheckpointStateTypes;
            var scope = StateScopeLookup?.Invoke(stateTypeName) ?? EntityScope.Private;
            if (scope == EntityScope.Private)
                return filter == null || filter.Count == 0 || filter.Contains(stateTypeName);

            // Shared and Global states are excluded by default; require explicit opt-in.
            return filter != null && filter.Contains(stateTypeName);
        }

        private bool IsWalPersistenceEnabled(string stateTypeName, IReadOnlyList<CrossEntityLocalResult>? crossCalls)
        {
            if (!IsCheckpointEnabledForStateType(stateTypeName) || !IsRememberedByServer(stateTypeName))
                return false;
            if (crossCalls != null)
                foreach (var record in crossCalls)
                    if (!IsRememberedByServer(record.StateTypeName)) return false;
            return true;
        }

        /// <summary>
        /// Whether an entity of this type still knows the calls it applied when a saved one is sent
        /// again, however late.
        /// </summary>
        private bool IsRememberedByServer(string stateTypeName)
        {
            var scope = StateScopeLookup?.Invoke(stateTypeName) ?? EntityScope.Private;
            if (scope == EntityScope.Private)
                return true;

            // Non-Private (Shared/Global) server idempotency marks expire after
            // EntityGrainOptions.IdempotencyMarkRetention (default 2 h). Refuse WAL persistence
            // unless MaxWalAge is explicitly configured strictly below that retention window.
            var offline = OfflineOptions;
            var retention = offline?.ServerNonPrivateMarkRetention ?? TimeSpan.FromHours(2);
            if (offline?.MaxWalAge is { } maxAge && maxAge > TimeSpan.Zero && maxAge < retention)
                return true;

            bool shouldWarn;
            lock (_lock) shouldWarn = _warnedNonPrivateWalStates.Add(stateTypeName);
            if (shouldWarn)
            {
                MetaLog.Error(
                    $"[ClientDispatcher] Refusing persistent WAL for calls that change non-Private state '{stateTypeName}' (scope={scope}): " +
                    $"OfflineQueueOptions.MaxWalAge must be explicitly set strictly below ServerNonPrivateMarkRetention ({retention}) " +
                    "to prevent duplicate execution after server idempotency marks expire.");
            }
            return false;
        }

        private OfflineWalHeader BuildWalHeaderLocked(long lastCallCounter)
        {
            var sig = ClientSignature ?? (!DisableClientSignatureNegotiation ? ClientSignatureDefault.Value : null);
            byte[]? sigBytes = null;
            if (sig != null && Serializer != null)
            {
                try { sigBytes = Serializer.Pack(sig).ToArray(); }
                catch (Exception ex) { MetaLog.Warning($"[ClientDispatcher] Failed to serialize MetaClientSignature for WAL header: {ex.Message}"); }
            }
            return new OfflineWalHeader
            {
                ClientInstanceId = _clientInstanceId,
                LastCallCounter = Math.Max(lastCallCounter, _nextCallCounter),
                PlayerId = PlayerId ?? "",
                ClientAppVersion = _clientAppVersion,
                ClientSignatureHash = sig?.SignatureHash ?? 0UL,
                ClientSignatureBytes = sigBytes,
                LastServerTimeTicks = ServerTimeTicks,
                SavedUtcTicks = DateTime.UtcNow.Ticks,
            };
        }

        private void TrySaveServerSnapshotCheckpoint(
            string entityId,
            string stateTypeName,
            long entitySequenceNumber,
            byte[]? stateBytes,
            byte[]? optimisticRandomBytes,
            byte[]? namedRandomsBytes,
            List<ConfigVersionEntry>? configVersions,
            long offlineTimeWindowTicks,
            long appliedCallCounter,
            AppliedCrossCalls? appliedCrossCalls)
        {
            var storage = OfflineOptions?.Storage;
            var playerId = PlayerId;
            if (storage is not { IsAvailable: true } || string.IsNullOrEmpty(playerId)) return;
            if (stateBytes is not { Length: > 0 } || _disposed) return;
            if (!IsCheckpointEnabledForStateType(stateTypeName)) return;

            var sig = ClientSignature ?? (!DisableClientSignatureNegotiation ? ClientSignatureDefault.Value : null);
            var utcNowTicks = DateTime.UtcNow.Ticks;
            var checkpoint = new OfflineEntityCheckpoint
            {
                EntityId = entityId,
                StateTypeName = stateTypeName,
                EntitySequenceNumber = entitySequenceNumber,
                StateBytes = stateBytes,
                OptimisticRandomBytes = optimisticRandomBytes,
                NamedRandomsBytes = namedRandomsBytes,
                ConfigVersions = configVersions,
                OfflineTimeWindowTicks = offlineTimeWindowTicks,
                AppliedCallCounter = appliedCallCounter,
                AppliedCrossCalls = appliedCrossCalls,
                ClientSignatureHash = sig?.SignatureHash ?? 0UL,
                ClientAppVersion = _clientAppVersion,
                CapturedAtUtcTicks = utcNowTicks,
                LastServerTimeTicks = ServerTimeTicks,
                SavedUtcTicks = utcNowTicks,
            };

            try
            {
                storage.SaveCheckpoint(playerId!, checkpoint);
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[ClientDispatcher] Failed to save server snapshot checkpoint for '{entityId}': {ex.Message}");
            }
        }

        private void MarkWalEntrySettled(long callCounter, string? droppedEntityId = null, ushort droppedMethodId = 0, string? droppedReason = null)
        {
            var offline = OfflineOptions;
            var storage = offline?.Storage is { IsAvailable: true } s && !string.IsNullOrEmpty(PlayerId) ? s : null;
            bool maybeOversized = false;

            lock (_lock)
            {
                if (_activeWalEntries.Remove(callCounter))
                {
                    _walDirty = true;
                    _hasObsoleteEntriesInWal = true;
                    var maxBytes = offline?.MaxWalFileBytes ?? 0;
                    if (storage != null && IsWalDueForCompaction(storage, PlayerId!, maxBytes))
                        maybeOversized = true;
                }
            }

            if (droppedReason != null && droppedEntityId != null)
            {
                try { offline?.SyncListener?.OnWalEntryDropped(droppedEntityId, droppedMethodId, droppedReason); }
                catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnWalEntryDropped threw: {ex.Message}", ex); }
            }

            if (maybeOversized)
            {
                // Compact wal.bin under _walSync without deleting header.bin while online.
                FlushOfflineStorage(flushToDisk: false, allowDeleteHeaderWhenEmpty: false);
            }
        }

        private void MarkWalEntriesSettledUpTo(string entityId, string stateTypeName, long appliedCallCounter)
        {
            if (appliedCallCounter <= 0) return;
            lock (_lock)
            {
                if (_activeWalEntries.Count == 0) return;
                List<long>? toRemove = null;
                foreach (var kv in _activeWalEntries)
                {
                    if (kv.Key <= appliedCallCounter
                        && kv.Value.EntityId == entityId
                        && kv.Value.StateTypeName == stateTypeName)
                    {
                        (toRemove ??= new List<long>()).Add(kv.Key);
                    }
                }
                if (toRemove != null)
                {
                    foreach (var key in toRemove)
                        _activeWalEntries.Remove(key);
                    _walDirty = true;
                    _hasObsoleteEntriesInWal = true;
                }
            }
        }

        private void HandleRefusedEntitySubscription(string entityId, string stateTypeName, string reason)
        {
            var dropped = new List<PendingRequest>();
            var settledCounters = new List<(long CallCounter, ushort MethodId)>();

            lock (_lock)
            {
                // Find all unsent AwaitingResubscribe calls for the refused entity.
                var matching = _pendingRequests.Values
                    .Where(p => p.AwaitingResubscribe && p.EntityId == entityId && p.StateTypeName == stateTypeName)
                    .OrderBy(p => p.RequestId)
                    .ToList();

                // Settle their WAL entries immediately so they never survive on disk.
                foreach (var p in matching)
                {
                    if (p.CallCounter > 0 && _activeWalEntries.Remove(p.CallCounter))
                    {
                        _walDirty = true;
                        _hasObsoleteEntriesInWal = true;
                        settledCounters.Add((p.CallCounter, p.MethodId));
                    }
                }

                // Also drop any remaining _activeWalEntries for this entity (e.g. if still in _heldAcrossSession).
                List<long>? extraWal = null;
                foreach (var kv in _activeWalEntries)
                {
                    if (kv.Value.EntityId == entityId && kv.Value.StateTypeName == stateTypeName)
                    {
                        (extraWal ??= new List<long>()).Add(kv.Key);
                        settledCounters.Add((kv.Key, kv.Value.MethodId));
                    }
                }
                if (extraWal != null)
                {
                    foreach (var c in extraWal) _activeWalEntries.Remove(c);
                    _walDirty = true;
                    _hasObsoleteEntriesInWal = true;
                }

                // If no request in the new session has been transmitted yet, remove these calls
                // and compact RequestIds so we neither send them nor create an ordering hole.
                bool anyTransmitted = _pendingRequests.Values.Any(p => p.WasTransmitted);
                if (!anyTransmitted && matching.Count > 0)
                {
                    foreach (var p in matching)
                    {
                        _pendingRequests.Remove(p.RequestId);
                        dropped.Add(p);
                    }
                    var remaining = _pendingRequests.Values.OrderBy(p => p.RequestId).ToList();
                    _pendingRequests.Clear();
                    _nextRequestId = 0;
                    foreach (var p in remaining)
                    {
                        p.RequestId = ++_nextRequestId;
                        _pendingRequests[p.RequestId] = p;
                    }
                }
            }

            foreach (var p in dropped)
            {
                p.CancellationRegistration.Dispose();
                p.Tcs.TrySetException(new InvalidOperationException($"Entity '{entityId}' subscribe refused: {reason}"));
            }

            var listener = OfflineOptions?.SyncListener;
            if (listener != null && settledCounters.Count > 0)
            {
                foreach (var (_, methodId) in settledCounters)
                {
                    try { listener.OnWalEntryDropped(entityId, methodId, reason); }
                    catch (Exception ex) { MetaLog.Error($"[ClientDispatcher] OfflineSyncListener.OnWalEntryDropped threw: {ex.Message}", ex); }
                }
            }
        }

        private void EnsureStorageFlushLoopStarted()
        {
            var intervalMs = OfflineOptions?.StorageFlushIntervalMs ?? 0;
            if (intervalMs <= 0) return;

            CancellationToken ct;
            lock (_lock)
            {
                if (_disposed || _storageFlushCts != null) return;
                _storageFlushCts = new CancellationTokenSource();
                ct = _storageFlushCts.Token;
            }

            _ = StorageFlushLoopAsync(ct);
        }

        private async Task StorageFlushLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var intervalMs = OfflineOptions?.StorageFlushIntervalMs ?? 0;
                if (intervalMs <= 0) return;

                try { await Task.Delay(intervalMs, ct); }
                catch (OperationCanceledException) { return; }

                if (ct.IsCancellationRequested) return;

                bool needsFlush;
                lock (_lock) needsFlush = _walDirty && _activeWalEntries.Count > 0;
                if (needsFlush)
                    FlushOfflineStorage(flushToDisk: true, allowDeleteHeaderWhenEmpty: false);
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
