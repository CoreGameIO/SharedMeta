using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Orleans.Utilities;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Server;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// Session manager grain implementation.
    /// Manages player sessions, entity subscriptions, and message routing.
    ///
    /// Broadcast ordering guarantees:
    /// - Per-entity ordering via EntitySequenceNumber gap detection
    /// - RPC broadcast bundling (all broadcasts queued during active RPC)
    /// - Deferred RPC responses when entity sequence gap is detected
    /// </summary>
    public class SessionManagerGrain : Grain, ISessionManager, ISessionManagerReference
    {
        private readonly IMetaSerializer _serializer;
        private readonly ILogger<SessionManagerGrain> _logger;
        private readonly IEntityGrainResolver _entityGrainResolver;
        private readonly SessionManagerOptions _options;
        private readonly MetaServerSignature? _serverSignature;

        // Session state
        private readonly string _playerId;
        private Guid _currentSessionId;
        // False in a new activation, also one that read the session's record: the subscriptions and the
        // observer were only in memory, and the client brings them back with a Resume.
        private bool _clientConnected;
        // The client process behind the current session (idempotent calls); Empty when it sends none.
        private Guid _clientInstanceId;
        private readonly List<Guid> _previousSessionIds = [];
        private long _sequenceNumber;

        // Pending responses for reconnection replay — one SequenceNumber per response.
        // The persisted list IS the working list (no duplicate field, no defensive copy on persist).
        // Initialized to non-null once in OnActivateAsync; the property is a thin field read after JIT.
        private List<SessionResponse> _pendingPackets => _persistentState.State.PendingPackets!;
        private const int MaxPendingPackets = 1000;

        // Cached delegate for ObserverManager.Notify in FlushOutgoingBatch. Constructed once per
        // grain activation from the instance method group `NotifyOnBatch` — that allocates one
        // Func<ISessionObserver, Task> at construction time and reuses it for every flush.
        // Replaces an in-place lambda `o => o.OnBatch(response)` which used to allocate both the
        // Func and a compiler-generated DisplayClass closure on every flush (4.2 MB/s combined in
        // Run #9 alloc profile).
        // The shared `response` instance is parked in _pendingNotifyResponse before each Notify
        // call and read inside NotifyOnBatch. Safe because Orleans grains are single-threaded:
        // ObserverManager.Notify invokes the delegate synchronously per observer before the first
        // await (it gathers all Tasks then WhenAll's them), so no other grain message can clobber
        // the field mid-iteration.
        private SessionResponse? _pendingNotifyResponse;
        private readonly Func<ISessionObserver, Task> _onBatchInvoker;

        // Subscriptions. Keyed by (entityId, stateTypeName) — NOT entityId alone. The server
        // addresses entities by (state type, entityId) (an Orleans grain identity), so the same
        // entityId string is a valid, independent identity across different state types (e.g.
        // Inventory:playerId, Profile:playerId, Wallet:playerId under the UserOwned convention).
        // Outer key is entityId, inner key is stateTypeName. Use the TryGetSubscription/
        // SetSubscription/RemoveSubscription/AllSubscriptions helpers instead of touching directly.
        private readonly Dictionary<string, Dictionary<string, EntitySubscriptionInfo>> _subscribedEntities = new();

        // Observer (Hub connection) - managed with expiration-based cleanup (Orleans built-in)
        private readonly ObserverManager<ISessionObserver> _observerManager;
        // Of the connection that opened or resumed the session last.
        private ISessionObserver? _connectedObserver;
        private IDisposable? _observerCleanupTimer;
        private static readonly TimeSpan ObserverCleanupInterval = TimeSpan.FromSeconds(30);

        // Per-entity ordering state. Keyed by (entityId, stateTypeName) — same rationale as
        // _subscribedEntities above; a conflated ordering state for two state types sharing an
        // entityId could let one grain's advancing sequence spuriously satisfy the other's
        // gap-detection check, bypassing held-broadcast ordering guarantees.
        private readonly Dictionary<string, Dictionary<string, EntityOrderingState>> _entityStates = new();

        // Sentinel slot-reservation marker for HeldBroadcasts. Used by the CrossOptimistic path
        // to claim the target entity's seq slot for a cross-call whose effect is already inlined
        // in the outer call's replay payload — so when the intermediate (third-party) broadcasts
        // arrive and the drain reaches this slot, the slot advances KnownEntitySequence without
        // emitting anything to the client. Reference-equality-checked.
        private static readonly EntityBroadcast CrossCallSlotMarker = new();

        // Set from the start of a turn that runs calls until its ops are complete: broadcasts are queued
        // instead of sent. Any await in between lets one in, and sent at once it would overtake the
        // earlier ops of its entity that the turn still holds.
        private bool _inActiveRpc;
        private readonly List<QueuedBroadcast> _rpcBroadcastQueue = [];

        // Deferred responses: RPC results waiting for entity sequence gaps to fill
        private readonly List<DeferredResponse> _deferredResponses = [];

        // 0.24.0+ Subscriptions are NOT held server-side across transport drops or grain
        // deactivation — the client owns the subscription list (single source of truth) and
        // claims it via SessionConnectRequest.ClaimedSubscriptions on Resume. SessionManager
        // verifies each claim with the entity grain via EntityGrain.ReclaimSubscriptionAsync.

        // Per-player ClientCapabilities used to live here as a pushed cache. Replaced by
        // the signature-hash flow: MetaConnectionHandler passes the hash on Subscribe and
        // EntityGrain resolves caps locally via IClientSignatureRegistry — single source
        // of truth, no stale push-cache.

        // ── RPC ordering / stash ─────────────────────────────────────────
        // RPC calls that arrive with RequestId > NextExpected are parked in this ring buffer
        // until the gap is filled. The buffer also tracks LastDispatchedRequestId so the gate can
        // classify each incoming call as Stale / NextExpected / OutOfOrder in O(1).
        private readonly RpcOrderingBuffer<StashedRpcCall> _orderingBuffer;

        // Start of the current ordering gap (0 = none); see the stall section.
        private long _stallStartTicks;

        // The call at the head of the buffer when it ran and got no answer. That run may have changed
        // entities under sequence numbers this session never saw.
        private UnansweredCall _unanswered;

        private struct UnansweredCall
        {
            /// <summary>0 = there is none.</summary>
            public long RequestId;
            public long SinceTicks;
            public int Runs;
            /// <summary>Stall ticks to let pass before the next run.</summary>
            public int TicksToSkip;
            public MissingSequences Missing;
        }

        private struct StashedRpcCall
        {
            public long RequestId;
            public string EntityId;
            public string StateTypeName;
            // Keeps its own TraceParent: a stashed call runs later inside another request's turn and
            // must log under its own call id, not the predecessor's.
            public RpcCall? Call;
            /// <summary>Refused before reaching the session (handler gate): answered with this error in its turn.</summary>
            public string? Rejection;
            public long LastAcknowledgedSequence;
            /// <summary>When it arrived ahead of its turn; 0 = it did not, and is parked for another run.</summary>
            public long StashedTimestamp;
        }

        private readonly SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry _telemetry;
        private Guid _sessionTextFor;
        private string? _sessionText;

        private string SessionText(Guid sessionId)
        {
            if (_sessionText == null || _sessionTextFor != sessionId)
            {
                _sessionTextFor = sessionId;
                _sessionText = sessionId.ToString();
            }
            return _sessionText;
        }

        /// <summary>
        /// Log scope for one call this grain forwards to an entity. No span of its own: the hop is
        /// a pass-through between the handler's span and the entity's, and the call keeps its
        /// TraceParent, so the entity span parents straight to the handler's.
        /// </summary>
        private SharedMeta.Server.Core.Telemetry.TelemetryScope StartCallHop(RpcCall call, string entityId, long requestId, Guid sessionId)
        {
            var tags = _telemetry.GetTags(_serverSignature, call.MethodId);
            return SharedMeta.Server.Core.Telemetry.TelemetryScope.Start(
                SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SpanSessionCall,
                System.Diagnostics.ActivityKind.Internal,
                SharedMeta.Server.Core.Telemetry.TelemetryScope.ResolveIncoming(call.TraceParent),
                _logger, _telemetry.Options.LogScopes,
                SharedMeta.Core.Diagnostics.MetaCallOps.Rpc,
                playerId: _playerId,
                entityId: entityId,
                stateType: tags.StateType,
                service: tags.ServiceName,
                method: tags.MethodName,
                sessionId: SessionText(sessionId),
                requestId: requestId,
                startSpan: false);
        }

        #region Nested Types

        private struct EntitySubscriptionInfo
        {
            public EntitySubscriptionInfo(string entityId, string stateTypeName, IEntityGrainBase grainRef,
                string? clientVersion = null, ulong clientSignatureHash = 0)
            {
                EntityId = entityId;
                StateTypeName = stateTypeName;
                GrainRef = grainRef;
                ClientVersion = clientVersion;
                ClientSignatureHash = clientSignatureHash;
            }
            public string EntityId;
            public string StateTypeName;
            public IEntityGrainBase GrainRef;
            // Captured on the original SubscribeToEntityAsync so transport-disconnect
            // resubscribe can replay the per-client config branch + signature mapping. Without
            // these the entity falls back to "no client version" and IMetaConfigProvider's
            // ResolveForClient throws "clientAppVersion is required".
            public string? ClientVersion;
            public ulong ClientSignatureHash;
        }

        private class EntityOrderingState
        {
            public long KnownEntitySequence { get; set; }
            public SortedDictionary<long, EntityBroadcast> HeldBroadcasts { get; } = new();
            /// <summary>
            /// A subscribe / reclaim snapshot is in flight: the baseline is not known yet, so every
            /// broadcast is held — one taken "in order" against a stale baseline would reach the
            /// client before (or instead of) the snapshot that already contains it.
            /// </summary>
            public int PendingSnapshots { get; set; }
        }

        private struct QueuedBroadcast
        {
            public string EntityId;
            public string StateTypeName;
            public long EntitySequenceNumber;
            public EntityBroadcast Broadcast;
        }

        private struct DeferredResponse
        {
            public long RequestId;
            public string EntityId;
            public string StateTypeName;
            public long RequiredEntitySeq;
            public EntityCallResult Result;
            public RpcCall OriginalCall;
        }

        #endregion

        // --- Composite-key (entityId, stateTypeName) subscription/ordering-state helpers ----
        // Mirrors the client-side MetaServiceResolver pattern. Orleans grains are single-
        // threaded, so no locking is needed here (unlike the client's _lock-guarded helpers).

        private bool TryGetSubscription(string entityId, string stateTypeName, out EntitySubscriptionInfo info)
        {
            info = default;
            return _subscribedEntities.TryGetValue(entityId, out var byType) && byType.TryGetValue(stateTypeName, out info);
        }

        private void SetSubscription(string entityId, string stateTypeName, EntitySubscriptionInfo info)
        {
            if (!_subscribedEntities.TryGetValue(entityId, out var byType))
            {
                byType = new Dictionary<string, EntitySubscriptionInfo>();
                _subscribedEntities[entityId] = byType;
            }
            byType[stateTypeName] = info;
        }

        private bool RemoveSubscription(string entityId, string stateTypeName, out EntitySubscriptionInfo info)
        {
            info = default;
            if (_subscribedEntities.TryGetValue(entityId, out var byType) && byType.TryGetValue(stateTypeName, out info))
            {
                byType.Remove(stateTypeName);
                if (byType.Count == 0) _subscribedEntities.Remove(entityId);
                return true;
            }
            return false;
        }

        private IEnumerable<EntitySubscriptionInfo> AllSubscriptions()
        {
            foreach (var byType in _subscribedEntities.Values)
                foreach (var info in byType.Values)
                    yield return info;
        }

        private int SubscriptionCount()
        {
            int count = 0;
            foreach (var byType in _subscribedEntities.Values) count += byType.Count;
            return count;
        }

        /// <summary>
        /// State type of a cross-entity call's target. The call result carries only a methodId,
        /// and a method belongs to a service which is bound to exactly one state — so the server
        /// signature answers this outright.
        /// </summary>
        /// <remarks>
        /// The sole-subscription fallback covers a host that registered no signature (bare test
        /// harness): one subscription under that entityId is unambiguous. Returning "" when even
        /// that is unclear keeps the bookkeeping inert rather than attributing a sequence bump to
        /// the wrong entity, which would corrupt ordering for a real subscription.
        /// </remarks>
        private string ResolveCrossCallStateType(string entityId, ushort methodId)
        {
            var fromSignature = _serverSignature?.GetMethodEntry(methodId)?.StateTypeName;
            if (!string.IsNullOrEmpty(fromSignature)) return fromSignature!;

            if (_subscribedEntities.TryGetValue(entityId, out var byType) && byType.Count == 1)
            {
                foreach (var onlyStateType in byType.Keys) return onlyStateType;
            }
            return "";
        }

        // 0.24.0+ Persistent state — see SessionManagerGrainState. Written on
        // graceful disconnect + OnDeactivateAsync; read on OnActivateAsync. Hot path doesn't write.
        private readonly IPersistentState<SessionManagerGrainState> _persistentState;

        public SessionManagerGrain(
            IMetaSerializer serializer,
            ILogger<SessionManagerGrain> logger,
            IEntityGrainResolver entityGrainResolver,
            [PersistentState(SessionStorage.StateName, SessionStorage.ProviderName)] IPersistentState<SessionManagerGrainState> persistentState,
            IOptions<SessionManagerOptions>? options = null,
            MetaServerSignature? serverSignature = null,
            SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry? telemetry = null)
        {
            _telemetry = telemetry ?? SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry.Default;
            _serverSignature = serverSignature;
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _entityGrainResolver = entityGrainResolver ?? throw new ArgumentNullException(nameof(entityGrainResolver));
            _persistentState = persistentState ?? throw new ArgumentNullException(nameof(persistentState));
            _options = options?.Value ?? new SessionManagerOptions();
            _observerManager = new ObserverManager<ISessionObserver>(TimeSpan.FromMinutes(2), _logger);
            _playerId = this.GetPrimaryKeyString();
            _orderingBuffer = new RpcOrderingBuffer<StashedRpcCall>(Math.Max(1, _options.StashCapacity));
            _onBatchInvoker = NotifyOnBatch;  // one delegate alloc per grain lifetime
        }

        // Delegate target for ObserverManager.Notify — reads _pendingNotifyResponse set by
        // FlushOutgoingBatch immediately before the Notify call. See _onBatchInvoker doc.
        private Task NotifyOnBatch(ISessionObserver observer) => observer.OnBatch(_pendingNotifyResponse!);

        public override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _logger.SessionActivated(_playerId);
            _persistentState.State.PendingPackets ??= new List<SessionResponse>();

            // 0.24.0+ Restore persisted session state (if any). Observer registration is
            // ALWAYS transient — _observerManager stays empty until the first SessionConnect
            // from MetaConnectionHandler re-establishes it via SetObserverAsync.
            if (_persistentState.State.Populated)
            {
                var s = _persistentState.State;
                _currentSessionId = s.CurrentSessionId;
                _sequenceNumber = s.SequenceNumber;

                // 0.24.0+ Subscriptions are no longer persisted — the client owns the
                // subscription list and claims it via SessionConnectRequest.ClaimedSubscriptions
                // on Resume. State.SubscribedEntities is read but ignored here (legacy field
                // tolerated for cross-version state on disk; will be empty going forward).

                // 0.24.0+ Restore RPC ordering baseline so the next Resume's RequestId stream
                // doesn't look like a gap from zero. Critical: without this, client-side
                // re-sends of pending RPCs get stashed and stall the ordering buffer forever.
                if (s.LastDispatchedRequestId > 0)
                {
                    _orderingBuffer.AdvanceLastDispatched(s.LastDispatchedRequestId);
                }

                _logger.LogInformation(
                    "[SessionManager:{Player}] Reactivated with persisted state: sessionId={Session}, seq={Seq}, pendingPackets={PktCount}, lastDispatched={LastDispatched}",
                    _playerId, _currentSessionId, _sequenceNumber, _pendingPackets.Count, _orderingBuffer.LastDispatchedRequestId);
            }

            // Set up timer for cleaning up expired observers
            _observerCleanupTimer = this.RegisterGrainTimer(
                CleanupExpiredObservers,
                ObserverCleanupInterval,
                ObserverCleanupInterval);

            return base.OnActivateAsync(cancellationToken);
        }

        public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            _logger.SessionDeactivating(_playerId);

            StopStallTimerOnly();
            if (!_orderingBuffer.IsEmpty)
            {
                var elapsed = _stallStartTicks > 0
                    ? TimeSpan.FromMilliseconds(Environment.TickCount64 - _stallStartTicks)
                    : TimeSpan.Zero;
                _logger.LogWarning(
                    "[Session] Grain deactivating with {Count} stashed RPCs (missing=#{Missing}, stalled={Elapsed}) for player {Player}",
                    _orderingBuffer.Count, _orderingBuffer.NextExpectedRequestId, elapsed, _playerId);
            }

            _observerCleanupTimer?.Dispose();

            // During silo shutdown all grains deactivate concurrently —
            // entity grains are already gone, no point calling them
            if (reason.ReasonCode != DeactivationReasonCode.ShuttingDown)
            {
                foreach (var sub in AllSubscriptions())
                {
                    try
                    {
                        await sub.GrainRef.UnsubscribeAsync(_playerId);
                    }
                    catch (Exception ex)
                    {
                        _logger.ErrorUnsubscribingOnDeactivate(ex, sub.EntityId);
                    }
                }
            }

            // 0.24.0+ Persist enough state to make Resume work after reactivation. Pending
            // packets are saved before being released; the saved copy holds byte[]-backed
            // SessionResponse instances (Orleans serializer deep-copies on write), so the
            // pool-payload release below doesn't invalidate the persisted version.
            await PersistSessionStateAsync(reason);

            // Return any still-pending pool slots to the registry. Without this they'd live
            // until the registry is itself disposed (process exit) since SessionManagerGrain
            // is per-player and may be activated/deactivated many times during a silo's life.
            ReleaseAndClearPendingPackets();

            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        /// <summary>
        /// 0.24.0+ Snapshot current session state into persistent storage. Called on
        /// graceful disconnect (which then clears state) and on grain deactivation
        /// (which keeps it). On <see cref="DeactivationReasonCode.ShuttingDown"/> we
        /// best-effort still persist — if the silo is shutting down the state may
        /// already be flushed by Orleans, but a write attempt costs little and survives
        /// rolling-restart scenarios where the silo comes back.
        /// </summary>
        private async Task PersistSessionStateAsync(DeactivationReason? deactivationReason)
        {
            if (_currentSessionId == Guid.Empty)
            {
                // No active session — only persist if we had something before (to clear).
                if (_persistentState.State.Populated)
                {
                    _persistentState.State.Populated = false;
                    _persistentState.State.CurrentSessionId = Guid.Empty;
                    ReleaseAndClearPendingPackets();   // shared ref with State.PendingPackets
                    _persistentState.State.LastDispatchedRequestId = 0;
                    try { await _persistentState.WriteStateAsync(); } catch { /* best effort */ }
                }
                return;
            }

            // 0.24.0+ Subscriptions are NOT persisted — the client owns the subscription list
            // and re-claims via ClaimedSubscriptions on Resume. Only the bits that the client
            // cannot reconstruct on its own are kept: sessionId (recovery handshake gate),
            // sequenceNumber (broadcast ordering), pendingPackets tail (missed-broadcast replay),
            // LastDispatchedRequestId (RPC ordering baseline).
            _persistentState.State.Populated = true;
            _persistentState.State.CurrentSessionId = _currentSessionId;
            _persistentState.State.SequenceNumber = _sequenceNumber;
            // PendingPackets — _pendingPackets aliases State.PendingPackets; no assignment needed.
            _persistentState.State.LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId;

            try { await _persistentState.WriteStateAsync(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SessionManager:{Player}] Failed to persist session state on deactivate", _playerId);
            }
        }

        #region Session Management

        public async Task<SessionConnectionResult> ConnectAsync(Guid sessionId, long lastAcknowledgedSequence, SessionConnectMode mode, long lastCompletedRequestId, IReadOnlyList<SubscriptionClaim>? claimedSubscriptions, string? clientVersion, ulong clientSignatureHash, ISessionObserver? observer = null, Guid clientInstanceId = default)
        {
            // 0.24.0+ Resume path: sessionId must match the currently-known one. Otherwise the
            // server-side state is gone (grain reactivated without persistent state, or this is
            // a stale id from another device / older app launch) — return SessionUnknown so the
            // client surfaces the loss to its IMetaSessionRecoveryHandler instead of silently
            // landing on a fresh session.
            if (mode == SessionConnectMode.Resume)
            {
                // A client that has seen more packets than the session sent was connected to a later
                // activation, which was lost with its silo: new packets would repeat the old numbers,
                // and the client would skip them.
                if (IsCurrentSession(sessionId) && lastAcknowledgedSequence <= _sequenceNumber)
                {
                    // ── Happy resume ─────────────────────────────────────────────
                    // Gap-fix: advance the RPC ordering baseline past anything the client has
                    // already completed. Without this, if the server lost cached responses (eviction
                    // or crash before persistence flush) but the client did receive them, the
                    // client's next-new RequestId would be classified OutOfOrder against a stale
                    // _lastDispatchedRequestId and stashed forever.
                    _clientInstanceId = clientInstanceId;
                    var baselineBefore = _orderingBuffer.LastDispatchedRequestId;
                    if (lastCompletedRequestId > 0)
                        _orderingBuffer.AdvanceLastDispatched(lastCompletedRequestId);
                    _logger.LogInformation(
                        "[SessionManager:{Player}] Resume baseline check: persisted={Before}, clientReported={Reported}, after={After}",
                        _playerId, baselineBefore, lastCompletedRequestId, _orderingBuffer.LastDispatchedRequestId);

                    var now = DateTime.UtcNow.Ticks;

                    // 0.24.0+ Client-driven subscription reclaim. For each claimed entity, ask
                    // the entity grain whether it still has us as subscriber AND our seq numbers
                    // agree (→ Continued, no state shipped) or whether we need a fresh snapshot
                    // (→ Refreshed). On any Failed → abort whole Resume so the client falls back
                    // to fresh-session via the recovery handler (cannot safely continue with a
                    // partial subscription set).
                    List<SubscriptionResult>? subscriptionResults = null;
                    if (claimedSubscriptions is { Count: > 0 })
                    {
                        subscriptionResults = await ReclaimClaimedSubscriptionsAsync(
                            claimedSubscriptions, clientVersion, clientSignatureHash);

                        var failed = subscriptionResults.Where(r => r.Status == SubscriptionStatus.Failed).ToList();
                        if (failed.Count > 0)
                        {
                            // The client falls back to a fresh session, often on this same connection.
                            // Superseding the old one then would tell it that another device took over,
                            // and it would drop the calls it kept.
                            await CloseSessionAsync();

                            _logger.LogWarning(
                                "[SessionManager:{Player}] Resume aborted — {FailedCount} of {Total} subscriptions failed reclaim",
                                _playerId, failed.Count, subscriptionResults.Count);
                            return new SessionConnectionResult
                            {
                                Success = false,
                                Error = $"Subscription reclaim failed for {failed.Count} entity(ies)",
                                SessionId = sessionId,
                                ServerTimeTicks = now,
                                Subscriptions = subscriptionResults,
                                FailureReason = SessionConnectFailureReason.SubscriptionReclaimFailed,
                            };
                        }
                    }

                    // After the reclaim, and with the observer attached in this same turn: packets
                    // flushed while reclaiming are in the tail, and anything later reaches the
                    // observer — nothing falls between the response and a separate SetObserver.
                    var missedPackets = _pendingPackets
                        .Where(p => p.SequenceNumber > lastAcknowledgedSequence)
                        .ToList();
                    _connectedObserver = observer;
                    _clientConnected = true;
                    if (observer != null) AttachObserver(observer);

                    _logger.SessionResumed(_playerId, missedPackets.Count);

                    return new SessionConnectionResult
                    {
                        Success = true,
                        SessionId = sessionId,
                        IsNewSession = false,
                        MissedPackets = missedPackets,
                        ServerTimeTicks = now,
                        Subscriptions = subscriptionResults,
                        FailureReason = SessionConnectFailureReason.None,
                        // RPCs don't interleave with this turn, so every call up to here completed
                        // at its entity before the reclaim snapshots were read.
                        LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId,
                    };
                }

                // Resume requested but server doesn't recognize this sessionId. Return structured
                // failure so the handler maps to SessionConnectFailureReason.SessionUnknown on the
                // wire. Client fires its recovery handler and (typical default) retries StartNew.
                _logger.OldSessionRejected(sessionId, _playerId);
                return new SessionConnectionResult
                {
                    Success = false,
                    Error = "Session unknown to server (resume failed)",
                    SessionId = _currentSessionId,
                    ServerTimeTicks = DateTime.UtcNow.Ticks,
                    FailureReason = SessionConnectFailureReason.SessionUnknown,
                };
            }

            // ── Mode = StartNew ─────────────────────────────────────────────────
            // Always allocate a clean session. Supersedes the current one if any.
            if (_currentSessionId != Guid.Empty && sessionId != _currentSessionId)
            {
                // Notify old observers BEFORE clearing
                await _observerManager.Notify(o => o.OnSessionTerminated(
                    SharedMeta.Core.Diagnostics.MetaSessionEndReason.Superseded, "Session superseded by new connection"));
                _observerManager.Clear();

                await UnsubscribeFromAllAsync();

                _previousSessionIds.Add(_currentSessionId);
                ReleaseAndClearPendingPackets();
                ReleaseAndClearEntityStates();
                ReleaseAndClearDeferredResponses();
                ReleaseAndClearRpcBroadcastQueue();
                ResetRpcOrderingState();

                _logger.SessionSuperseded(sessionId, _playerId);
            }
            else
            {
                _logger.NewSessionStarted(_playerId, sessionId);
            }

            _currentSessionId = sessionId;
            _clientInstanceId = clientInstanceId;
            _sequenceNumber = 0;
            _connectedObserver = observer;
            _clientConnected = true;
            if (observer != null) AttachObserver(observer);

            return new SessionConnectionResult
            {
                Success = true,
                SessionId = sessionId,
                IsNewSession = true,
                MissedPackets = new List<SessionResponse>(),
                ServerTimeTicks = DateTime.UtcNow.Ticks,
                FailureReason = SessionConnectFailureReason.None,
            };
        }

        /// <summary>
        /// Session-bound calls from a connection that no longer owns the session (superseded by
        /// another device, a failed Resume, a renewal timer still running) are dropped: acting on
        /// them would tear down or rewire the live session. <see cref="Guid.Empty"/> never matches.
        /// </summary>
        private bool IsCurrentSession(Guid sessionId) => sessionId != Guid.Empty && sessionId == _currentSessionId;

        private const string NotConnectedError = "The server does not have this session; connect it again.";

        private bool RejectStale(Guid sessionId, string operation)
        {
            if (IsCurrentSession(sessionId)) return false;
            _logger.LogDebug(
                "[SessionManager:{PlayerId}] Ignoring {Operation} for stale sessionId={Stale} (current={Current})",
                _playerId, operation, sessionId, _currentSessionId);
            return true;
        }

        public Task SetObserverAsync(Guid sessionId, ISessionObserver observer)
        {
            // A player who only watches learns it here: they make no call that could tell.
            if (!_clientConnected)
                return observer.OnSessionTerminated(SharedMeta.Core.Diagnostics.MetaSessionEndReason.Lost, NotConnectedError);
            if (RejectStale(sessionId, nameof(SetObserverAsync))) return Task.CompletedTask;
            AttachObserver(observer);
            return Task.CompletedTask;
        }

        private void AttachObserver(ISessionObserver observer)
        {
            _observerManager.Subscribe(observer, observer);
            _logger.ObserverSubscribed(_playerId, _observerManager.Count);
        }

        public Task ClearObserverAsync(Guid sessionId)
        {
            if (RejectStale(sessionId, nameof(ClearObserverAsync))) return Task.CompletedTask;
            _observerManager.Clear();
            _logger.ObserversCleared(_playerId);
            return Task.CompletedTask;
        }

        public async Task GracefulDisconnectAsync(Guid sessionId)
        {
            // A stale graceful disconnect (old connection's tear-down arriving after a fresh
            // session bound here, or a connection whose Resume failed) would wipe the live session.
            if (RejectStale(sessionId, nameof(GracefulDisconnectAsync)))
                return;

            await CloseSessionAsync();
            _logger.GracefulDisconnect(_playerId);
        }

        /// <summary>Ends the session without telling its client, who knows.</summary>
        private async Task CloseSessionAsync()
        {
            _observerManager.Clear();
            await UnsubscribeFromAllAsync();

            // Full cleanup — nobody can resume it
            ReleaseAndClearEntityStates();
            ReleaseAndClearDeferredResponses();
            ReleaseAndClearRpcBroadcastQueue();
            ReleaseAndClearPendingPackets();
            _currentSessionId = Guid.Empty;
            _clientConnected = false;
            _sequenceNumber = 0;
            ResetRpcOrderingState();

            // Leaving CurrentSessionId on disk would create misleading "we know this session"
            // responses on reactivation.
            if (_persistentState.State.Populated)
            {
                _persistentState.State.Populated = false;
                _persistentState.State.CurrentSessionId = Guid.Empty;
                // _pendingPackets aliases State.PendingPackets and was cleared above; it must stay
                // a list — a reconnect before deactivation reads it on the first RPC or broadcast.
                _responseByRequestId = null;
                _persistentState.State.LastDispatchedRequestId = 0;
                try { await _persistentState.WriteStateAsync(); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[SessionManager:{Player}] Failed to clear persistent state of a closed session", _playerId);
                }
            }
        }

        private static readonly TimeSpan UnsubscribeLimit = TimeSpan.FromSeconds(3);

        // Together and not for long: an entity on a lost silo answers only by a timeout, and the client
        // is already connecting again.
        private async Task UnsubscribeFromAllAsync()
        {
            async Task UnsubscribeAsync(EntitySubscriptionInfo sub)
            {
                try { await sub.GrainRef.UnsubscribeAsync(_playerId); }
                catch (Exception ex) { _logger.ErrorUnsubscribingOnDeactivate(ex, sub.EntityId); }
            }
            var unsubscribes = AllSubscriptions().Select(UnsubscribeAsync).ToList();
            if (unsubscribes.Count > 0)
                await Task.WhenAny(Task.WhenAll(unsubscribes), Task.Delay(UnsubscribeLimit));
            _subscribedEntities.Clear();
        }

        public async Task OnTransportDisconnectedAsync(Guid sessionId, ISessionObserver? observer = null)
        {
            if (RejectStale(sessionId, nameof(OnTransportDisconnectedAsync))) return;
            // A dead connection is often noticed only by its timeout, after the client has resumed the
            // same session on another one.
            if (observer != null && _connectedObserver != null && !observer.Equals(_connectedObserver))
            {
                _observerManager.Unsubscribe(observer);
                return;
            }
            _observerManager.Clear();
            // The client sends every unanswered call again after a resume, whose snapshots carry the
            // missing sequence numbers. Until then nothing here can run: the entities are unsubscribed,
            // and waiting would only end the session by the stall limit.
            _unanswered = default;
            _orderingBuffer.DropParked();
            StopStallClock();

            // Subscriptions live on the client — no server-side stash. Unsubscribing stops
            // broadcasts flowing into a dead session. On Resume the client re-claims each
            // subscription: an entity whose sequence moved during the gap answers Refreshed with
            // a snapshot; an unchanged one answers Continued and re-registers the subscriber in
            // full (client version, force-patch contributions, config pins).
            var subscribers = AllSubscriptions().ToList();
            foreach (var sub in subscribers)
            {
                try
                {
                    await sub.GrainRef.UnsubscribeAsync(_playerId);
                }
                catch (Exception ex)
                {
                    _logger.ErrorUnsubscribingOnDeactivate(ex, sub.EntityId);
                }
            }

            _subscribedEntities.Clear();
            ReleaseAndClearEntityStates();
            ReleaseAndClearDeferredResponses();
            ReleaseAndClearRpcBroadcastQueue();

            _logger.TransportDisconnected(_playerId, subscribers.Count);
        }

        #endregion

        #region Entity Subscriptions

        public async Task<EntitySubscriptionResult> SubscribeToEntityAsync(Guid sessionId, string entityId, string stateTypeName, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default)
        {
            if (!_clientConnected)
                return new EntitySubscriptionResult { Success = false, Error = NotConnectedError, SessionNotConnected = true };
            if (clientInstanceId == Guid.Empty) clientInstanceId = _clientInstanceId;
            if (RejectStale(sessionId, nameof(SubscribeToEntityAsync)))
                return new EntitySubscriptionResult { Success = false, Error = "Session superseded" };

            // Must match on (entityId, stateTypeName) — matching on entityId alone here was a
            // confirmed bug: a second Subscribe under a different state type sharing this
            // entityId (e.g. Wallet after Inventory, both keyed by playerId) would silently take
            // this "already subscribed" fast path and return the FIRST state type's snapshot for
            // the second subscribe call, with no error.
            if (TryGetSubscription(entityId, stateTypeName, out var existing))
            {
                // Already subscribed - return current state (pass clientVersion for per-client config resolution)
                EntitySnapshot snapshot;
                BeginSnapshot(entityId, stateTypeName);
                try
                {
                    snapshot = await existing.GrainRef.SubscribeAsync(_playerId, this.AsReference<ISessionManagerReference>(), clientVersion, clientSignatureHash, clientInstanceId);
                }
                catch (SharedMeta.Core.IncompatibleFeatureException incompat)
                {
                    AbandonSnapshot(entityId, stateTypeName);
                    return new EntitySubscriptionResult { Success = false, Error = incompat.Message, FeatureRequirement = incompat.Requirement, IsPermanentFailure = true };
                }
                catch (EntityAccessDeniedException denied)
                {
                    AbandonSnapshot(entityId, stateTypeName);
                    return new EntitySubscriptionResult { Success = false, Error = denied.Message, IsPermanentFailure = true };
                }
                catch (UnauthorizedAccessException denied)
                {
                    AbandonSnapshot(entityId, stateTypeName);
                    return new EntitySubscriptionResult { Success = false, Error = denied.Message, IsPermanentFailure = true };
                }
                catch (Exception ex)
                {
                    AbandonSnapshot(entityId, stateTypeName);
                    return new EntitySubscriptionResult { Success = false, Error = ex.Message, IsPermanentFailure = false };
                }

                await AdoptSnapshotSequenceAsync(entityId, stateTypeName, snapshot.CurrentSequenceNumber);

                return new EntitySubscriptionResult
                {
                    Success = true,
                    StateBytes = snapshot.StateBytes,
                    EntitySequenceNumber = snapshot.CurrentSequenceNumber,
                    OptimisticRandomBytes = snapshot.OptimisticRandomBytes,
                    NamedRandomsBytes = snapshot.NamedRandomsBytes,
                    ConfigVersions = snapshot.ConfigVersions,
                    AugmentedCapabilities = snapshot.AugmentedCapabilities,
                    AppliedCallCounter = snapshot.AppliedCallCounter,
                    LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId,
                    OfflineTimeWindowTicks = snapshot.OfflineTimeWindowTicks,
                    LastClientTimeTicks = snapshot.LastClientTimeTicks,
                    AppliedCrossCalls = snapshot.AppliedCrossCalls,
                };
            }

            try
            {
                // Get entity grain by type
                var entityGrain = GetEntityGrain(entityId, stateTypeName);
                if (entityGrain == null)
                {
                    return new EntitySubscriptionResult
                    {
                        Success = false,
                        Error = $"Could not resolve entity grain for type {stateTypeName}",
                        IsPermanentFailure = true,
                    };
                }

                // Pass the negotiated signature hash; EntityGrain resolves caps locally via
                // IClientSignatureRegistry. Zero hash = no negotiation, no caps.
                // The per-entity capability overlay (snapshot.AugmentedCapabilities) is
                // forwarded to the client unchanged. Broadcast tailoring lives on EntityGrain.
                EntitySnapshot snapshot;
                BeginSnapshot(entityId, stateTypeName);
                try
                {
                    snapshot = await entityGrain.SubscribeAsync(_playerId, this.AsReference<ISessionManagerReference>(), clientVersion, clientSignatureHash, clientInstanceId);
                }
                catch
                {
                    AbandonSnapshot(entityId, stateTypeName);
                    throw;
                }

                SetSubscription(entityId, stateTypeName, new EntitySubscriptionInfo(
                    entityId: entityId,
                    stateTypeName: stateTypeName,
                    grainRef: entityGrain,
                    clientVersion: clientVersion,
                    clientSignatureHash: clientSignatureHash
                ));

                await AdoptSnapshotSequenceAsync(entityId, stateTypeName, snapshot.CurrentSequenceNumber);

                _logger.SubscribedToEntity(_playerId, entityId, snapshot.CurrentSequenceNumber);

                return new EntitySubscriptionResult
                {
                    Success = true,
                    StateBytes = snapshot.StateBytes,
                    EntitySequenceNumber = snapshot.CurrentSequenceNumber,
                    OptimisticRandomBytes = snapshot.OptimisticRandomBytes,
                    NamedRandomsBytes = snapshot.NamedRandomsBytes,
                    ConfigVersions = snapshot.ConfigVersions,
                    AugmentedCapabilities = snapshot.AugmentedCapabilities,
                    AppliedCallCounter = snapshot.AppliedCallCounter,
                    LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId,
                    OfflineTimeWindowTicks = snapshot.OfflineTimeWindowTicks,
                    LastClientTimeTicks = snapshot.LastClientTimeTicks,
                    AppliedCrossCalls = snapshot.AppliedCrossCalls,
                };
            }
            catch (SharedMeta.Core.IncompatibleFeatureException incompat)
            {
                // Structured rejection so the client throws a typed exception rather than
                // a generic Exception(string).
                _logger.ErrorSubscribing(incompat, entityId);
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = incompat.Message,
                    FeatureRequirement = incompat.Requirement,
                    IsPermanentFailure = true,
                };
            }
            catch (EntityAccessDeniedException denied)
            {
                _logger.ErrorSubscribing(denied, entityId);
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = denied.Message,
                    IsPermanentFailure = true,
                };
            }
            catch (UnauthorizedAccessException denied)
            {
                _logger.ErrorSubscribing(denied, entityId);
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = denied.Message,
                    IsPermanentFailure = true,
                };
            }
            catch (Exception ex)
            {
                _logger.ErrorSubscribing(ex, entityId);
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = ex.Message,
                    IsPermanentFailure = false,
                };
            }
        }

        public async Task UnsubscribeFromEntityAsync(Guid sessionId, string entityId, string stateTypeName)
        {
            if (RejectStale(sessionId, nameof(UnsubscribeFromEntityAsync))) return;
            var playerId = this.GetPrimaryKeyString();

            if (RemoveSubscription(entityId, stateTypeName, out var sub))
            {
                try
                {
                    await sub.GrainRef.UnsubscribeAsync(playerId);
                }
                catch (Exception ex)
                {
                    _logger.ErrorUnsubscribing(ex, entityId);
                }

                // Clean up ordering state
                RemoveEntityState(entityId, stateTypeName);
                _deferredResponses.RemoveAll(d => d.EntityId == entityId && d.StateTypeName == stateTypeName);

                _logger.UnsubscribedFromEntity(playerId, entityId);
            }
        }

        #endregion

        #region RPC Handling

        public Task<SessionResponse> SendToEntityAsync(string entityId, string stateTypeName, long requestId, RpcCall call, long lastAcknowledgedSequence, Guid sessionId)
            => ProcessRequestAsync(entityId, stateTypeName, requestId, call, rejection: null, lastAcknowledgedSequence, sessionId);

        public Task<SessionResponse> RejectRequestAsync(Guid sessionId, long requestId, string entityId, string stateTypeName, string error, long lastAcknowledgedSequence)
            => ProcessRequestAsync(entityId, stateTypeName, requestId, call: null, rejection: error, lastAcknowledgedSequence, sessionId);

        /// <summary>
        /// Every request id the client sends passes through here in order, executed or refused:
        /// the ordering baseline advances only by dispatch, so an id that is answered without
        /// passing through would stall every later call of the session.
        /// </summary>
        private async Task<SessionResponse> ProcessRequestAsync(
            string entityId, string stateTypeName, long requestId, RpcCall? call, string? rejection,
            long lastAcknowledgedSequence, Guid sessionId)
        {
            // Not "superseded": no other device has the session, and the client keeps its calls.
            if (!_clientConnected)
                return SessionResponse.ForError(NotConnectedError, SessionErrorKind.SessionNotConnected);

            // Reject calls from superseded sessions
            if (!IsCurrentSession(sessionId))
            {
                _logger.RpcSessionSuperseded(requestId, sessionId, _currentSessionId);
                return SessionResponse.ForError("Session superseded", SessionErrorKind.SessionSuperseded);
            }

            if (requestId <= 0 || requestId > RpcOrderingBuffer<StashedRpcCall>.MaxRequestId)
                return SessionResponse.ForError($"Invalid request id {requestId}.");

            // Idempotency before the ack cleanup: a resend may carry an ack that covers its own
            // response, and cleaning first would drop the answer it is asking for.
            if (_pendingPackets.Count > 0 && PendingResponseIndex().TryGetValue(requestId, out var cached))
            {
                _logger.CachedResponseReturned(requestId);
                return cached;
            }
            // Ran, but its response waits on an entity sequence gap: the real answer comes with
            // the gap's fill. Same as a stash ack.
            foreach (var d in _deferredResponses)
                if (d.RequestId == requestId)
                    return new SessionResponse { SequenceNumber = 0, Operations = new List<SessionOp>(), ServerTimeTicks = DateTime.UtcNow.Ticks };

            if (lastAcknowledgedSequence > 0)
                CleanupPendingPacketsBySequence(lastAcknowledgedSequence);

            // ── RPC ordering: requests run in RequestId order ──────────────
            {
                var position = _orderingBuffer.Classify(requestId);
                if (position == RequestPosition.OutOfOrder)
                {
                    var stashedCall = new StashedRpcCall
                    {
                        RequestId = requestId,
                        EntityId = entityId,
                        StateTypeName = stateTypeName,
                        Call = call,
                        Rejection = rejection,
                        LastAcknowledgedSequence = lastAcknowledgedSequence,
                        StashedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                    };
                    var stashResult = _orderingBuffer.TryStash(requestId, stashedCall);
                    switch (stashResult)
                    {
                        case StashResult.Overflow:
                            // No way to recover the intended ordering — terminate.
                            await TerminateSessionForStashOverflow(requestId);
                            return SessionResponse.ForError($"Request order stash overflow at requestId={requestId}");
                        case StashResult.Duplicate:
                            LogDuplicateStash(requestId);
                            break;
                        case StashResult.Stashed:
                            SharedMeta.Server.Core.Telemetry.MetricEvents.RpcOrder.Stashed();
                            if (_stallStartTicks == 0)
                                StartStallClock();
                            break;
                    }

                    // Pure ack response — TCS on the client stays pending until the real
                    // result arrives later (bundled with the predecessor's response).
                    return new SessionResponse
                    {
                        SequenceNumber = 0,
                        Operations = new List<SessionOp>(),
                        ServerTimeTicks = DateTime.UtcNow.Ticks
                    };
                }
                if (position == RequestPosition.Stale)
                {
                    // An idempotent call can still be answered: its entity keeps the mark. Check
                    // only — a call that already ran in this session is never run again, so an
                    // evicted mark falls through to the error below.
                    if (call is { CallCounter: > 0 } && call.ClientInstanceId != Guid.Empty
                        && TryGetSubscription(entityId, stateTypeName, out var staleSub) && staleSub.GrainRef != null)
                    {
                        bool applied;
                        try { applied = await staleSub.GrainRef.IsCallAppliedAsync(_playerId, call.ClientInstanceId, call.MethodId, call.CallCounter); }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[Session:{Player}] Applied-call check failed for requestId={ReqId}", _playerId, requestId);
                            applied = false;
                        }
                        if (applied)
                        {
                            return new SessionResponse
                            {
                                SequenceNumber = 0,
                                Operations = new List<SessionOp> { AlreadyAppliedOp(entityId, stateTypeName, requestId) },
                                ServerTimeTicks = DateTime.UtcNow.Ticks,
                            };
                        }
                    }

                    // Stale + cache-miss: the idempotency cache check above missed (response was
                    // evicted from _pendingPackets, or grain reactivated without it), but the
                    // ordering baseline says this RequestId was already dispatched. We must NOT
                    // re-execute (could violate at-most-once for non-idempotent operations and,
                    // worse, mutate state that the client may have ack'd on a prior response).
                    // Surface an error-SessionOp keyed to the RequestId so the client can resolve
                    // its pending TCS and stop the retry loop. The client treats this as
                    // operation-failed-by-server-loss, not network/retryable.
                    _logger.LogWarning(
                        "[Session:{Player}] Stale RPC requestId={ReqId} with cache miss, lastDispatched={Last} — returning error to unstick client",
                        _playerId, requestId, _orderingBuffer.LastDispatchedRequestId);
                    return new SessionResponse
                    {
                        SequenceNumber = 0,
                        Operations = new List<SessionOp>
                        {
                            new SessionOp
                            {
                                EntityId = entityId,
                                RequestId = requestId,
                                Error = "Request was processed by a previous server instance — result no longer available",
                                OpBytes = ReadOnlyMemory<byte>.Empty,
                                StateTypeId = StateTypeIdOf(stateTypeName),
                            }
                        },
                        ServerTimeTicks = DateTime.UtcNow.Ticks,
                    };
                }
            }

            // Accumulator across the in-order call AND any consecutive stashed calls
            // we drain after it.
            var allOps = new List<SessionOp>();
            var dispatchedBefore = _orderingBuffer.LastDispatchedRequestId;

            _inActiveRpc = true;
            try
            {
                // Already parked: a resend of a call that got no answer yet. It runs from there.
                var answered = true;
                if (!_orderingBuffer.TryPeekNext(out _))
                {
                    // Dispatched whatever its outcome: the client takes an error op as final and
                    // never resends, so an id left undispatched would hold every later call forever.
                    answered = await RunOneRequestAsync(entityId, stateTypeName, requestId, call, rejection, sessionId, allOps);
                    if (answered)
                        _orderingBuffer.MarkDispatchedInOrder(requestId);
                    else
                        _orderingBuffer.TryStash(requestId, new StashedRpcCall
                        {
                            RequestId = requestId,
                            EntityId = entityId,
                            StateTypeName = stateTypeName,
                            Call = call,
                            LastAcknowledgedSequence = lastAcknowledgedSequence,
                        });
                }
                if (answered && _lostReason == null) await RunParkedRequestsAsync(sessionId, allOps);
                if (_lostReason == null) await OnOrderingProgressAsync(dispatchedBefore);
                AppendQueuedBroadcasts(allOps);
            }
            finally
            {
                _inActiveRpc = false;
                _rpcBroadcastQueue.Clear();
            }

            if (_lostReason is { } lost)
            {
                await EndLostSessionAsync(allOps);
                return SessionResponse.ForError(lost, SessionErrorKind.SessionNotConnected);
            }

            // Build a single SessionResponse from all accumulated ops.
            return FinalizeAccumulatedResponse(allOps);
        }

        /// <summary>
        /// Runs the parked calls that are next in order, until an id is missing or a call gets no
        /// answer. The latter stays at the head: the client was told to wait for it, so the stall
        /// timer runs it again.
        /// </summary>
        private async Task RunParkedRequestsAsync(Guid sessionId, List<SessionOp> allOps)
        {
            while (_orderingBuffer.TryPeekNext(out var parked))
            {
                var turn = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!await RunOneRequestAsync(parked.EntityId, parked.StateTypeName, parked.RequestId,
                        parked.Call, parked.Rejection, sessionId, allOps))
                    return;
                _orderingBuffer.TryDequeueNext(out _, out _);
                if (parked.StashedTimestamp != 0)
                    SharedMeta.Server.Core.Telemetry.MetricEvents.RpcOrder.Drained(
                        System.Diagnostics.Stopwatch.GetElapsedTime(parked.StashedTimestamp, turn).TotalMilliseconds);
                if (_lostReason != null) return;
            }
        }

        // From the stall timer: no request is waiting for these ops, so they go out as a batch.
        private async Task RunUnansweredRequestAsync()
        {
            var allOps = new List<SessionOp>();
            var dispatchedBefore = _orderingBuffer.LastDispatchedRequestId;
            _inActiveRpc = true;
            try
            {
                await RunParkedRequestsAsync(_currentSessionId, allOps);
                if (_lostReason == null) await OnOrderingProgressAsync(dispatchedBefore);
                AppendQueuedBroadcasts(allOps);
            }
            finally
            {
                _inActiveRpc = false;
                _rpcBroadcastQueue.Clear();
            }
            if (_lostReason != null)
            {
                await EndLostSessionAsync(allOps);
                return;
            }
            _outgoingBatch.AddRange(allOps);
            await FlushOutgoingBatch();
        }

        // Set while a request runs, acted on when it ends.
        private string? _lostReason;

        /// <summary>
        /// An entity changed and this session cannot tell the client what happened there: the answer of
        /// a call was lost, on the called entity or on one it reached, or the entity had forgotten the
        /// player. Copies replaced one by one would hide the change from game code that waits for a field
        /// or a method, so the session ends and the game starts over.
        /// </summary>
        private void LoseSession(string reason) => _lostReason ??= reason;

        /// <param name="allOps">
        /// What ran before the loss. It goes out first: these answers are in order, and a call that was
        /// given up must not be sent again in the next session, which would end the same way.
        /// </param>
        private async Task EndLostSessionAsync(List<SessionOp> allOps)
        {
            var reason = _lostReason!;
            _lostReason = null;
            _outgoingBatch.AddRange(allOps);
            await FlushOutgoingBatch();
            await TerminateSessionWithReason(SharedMeta.Core.Diagnostics.MetaSessionEndReason.Lost, reason);
        }

        /// <summary>
        /// Runs one request in its ordering turn and appends its ops. A refusal, a missing
        /// subscription or a failed entity call become an error op for that request — the others
        /// batched with it still run. Returns false, with no op for the request, when an idempotent
        /// call got no answer and has to run again.
        /// </summary>
        private async Task<bool> RunOneRequestAsync(
            string entityId, string stateTypeName, long requestId, RpcCall? call, string? rejection,
            Guid sessionId, List<SessionOp> allOps)
        {
            // A resume can move the order past the call that was waiting.
            if (_unanswered.RequestId != requestId) _unanswered = default;
            var ranBefore = _unanswered.RequestId != 0;

            string? error = rejection;
            IEntityGrainBase? grainRef = null;
            if (error == null && call == null) error = "Request carries no call.";
            if (error == null)
            {
                if (TryGetSubscription(entityId, stateTypeName, out var sub) && sub.GrainRef != null) grainRef = sub.GrainRef;
                // The entity revoked it between two runs of this call; the client subscribes again.
                else if (ranBefore && !UnansweredTimeoutPassed) return false;
                else
                {
                    error = $"Not subscribed to entity {entityId}";
                    await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call!, $"No answer from {entityId}");
                }
            }

            if (error == null)
            {
                try
                {
                    using (StartCallHop(call!, entityId, requestId, sessionId))
                    {
                        var entry = _serverSignature?.GetMethodEntry(call!.MethodId);
                        _logger.SendToEntity(_playerId, entityId, requestId, entry?.ServiceName ?? "?", entry?.Alias ?? "?");
                        await ExecuteOneCallAsync(entityId, stateTypeName, requestId, call!, grainRef!, allOps);
                    }
                    _unanswered = default;
                    return true;
                }
                catch (Exception ex)
                {
                    // Broadcasts that came in meanwhile are not part of the failure, and nobody
                    // sends them again.
                    AppendPrecedingOps(entityId, stateTypeName, crossEntityCalls: null, allOps);

                    var missing = IdempotentGrainCall.MissingAfter(ex);
                    if (missing < _unanswered.Missing) missing = _unanswered.Missing;
                    if (KeepsRunningUnanswered(call!, requestId, entityId, ex))
                    {
                        _unanswered.Missing = missing;
                        return false;
                    }

                    _logger.ErrorCallingEntity(ex, entityId);
                    error = ex.Message;
                    // The call may have run all the same.
                    await OnSequencesMissingAsync(missing, entityId, stateTypeName, call!, $"No answer from {entityId}");
                }
            }
            _unanswered = default;

            // Error-only SessionOp: OpBytes empty, Error set. The client resolves the request as
            // failed and does not try to deserialize OpBytes.
            allOps.Add(new SessionOp
            {
                EntityId = entityId,
                RequestId = requestId,
                Error = error,
                OpBytes = ReadOnlyMemory<byte>.Empty,
                StateTypeId = StateTypeIdOf(stateTypeName),
            });
            return true;
        }

        /// <summary>
        /// Whether to run the call again instead of failing it. The client takes an error as final and
        /// drops the call, while the entity, or some of those it reaches, may have applied it. An
        /// idempotent call can be asked about until it is answered; one that never is must not hold
        /// the player's other calls for good.
        /// </summary>
        private bool KeepsRunningUnanswered(RpcCall call, long requestId, string entityId, Exception ex)
        {
            if (!IsIdempotentCall(call) || !IdempotentGrainCall.IsUnanswered(ex)) return false;
            if (_unanswered.RequestId == 0)
            {
                _unanswered = new UnansweredCall { RequestId = requestId, SinceTicks = Environment.TickCount64 };
                _logger.LogWarning(ex, "[Session:{Player}] Idempotent call requestId={ReqId} got no answer from {EntityId}; running it again for up to {Timeout}",
                    _playerId, requestId, entityId, _options.UnansweredCallTimeout);
            }
            if (UnansweredTimeoutPassed) return false;
            _unanswered.TicksToSkip = Math.Min(_unanswered.Runs++, MaxTicksToSkip);
            if (_stallStartTicks == 0) StartStallClock();
            return true;
        }

        private const int MaxTicksToSkip = 4;

        private bool UnansweredTimeoutPassed
            => Environment.TickCount64 - _unanswered.SinceTicks >= _options.UnansweredCallTimeout.TotalMilliseconds;

        /// <summary>
        /// Execute one RPC call against an entity and append its result + preceding broadcasts
        /// to <paramref name="allOps"/>. Returns true if the result was deferred (entity sequence
        /// gap detected) and added to <see cref="_deferredResponses"/> instead of allOps.
        /// </summary>
        private async Task<bool> ExecuteOneCallAsync(
            string entityId, string stateTypeName, long requestId, RpcCall call, IEntityGrainBase grainRef, List<SessionOp> allOps)
        {
            var result = await grainRef.HandleCallAsync(call);

            // Nothing ran and no entity sequence was consumed: the answer goes out at once, with
            // no sequence comparison that could defer it or mistake it for a lost subscription.
            if (result.AlreadyApplied)
            {
                AppendPrecedingOps(entityId, stateTypeName, crossEntityCalls: null, allOps);
                allOps.Add(AlreadyAppliedOp(entityId, stateTypeName, requestId));
                // Applied by a run that could not tell its number.
                await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call, $"An answer from {entityId} was lost");
                return false;
            }

            // CrossOptimistic: reserve the target's sequence slot for this cross-call. The
            // target's own broadcast no longer reaches us — EntityGrain.HandleCallFromEntityAsync
            // now excludes the originating caller from DistributeBroadcasts — but we still
            // need to account for the slot so concurrent third-party broadcasts (server-side
            // timers, background jobs writing the target) don't get dropped by a Math.Max-style
            // overshoot, and so the slot doesn't leave a permanent gap blocking later broadcasts.
            //
            //   * known == seq - 1 — no gap from concurrent writers: bump directly.
            //   * known <  seq - 1 — a third-party mutator incremented the target between our
            //     known and this cross-call. Reserve the cross-call slot with a NOP marker; when
            //     the missing intermediate broadcast(s) arrive, DrainHeldBroadcasts advances
            //     through our slot without emitting (effect is already inlined in this outer
            //     call's replay payload).
            if (call.IsCrossOptimistic && result.CrossEntityCalls is { Count: > 0 })
            {
                foreach (var crossCall in result.CrossEntityCalls)
                {
                    // Cross-entity queries and same-grain nested calls leave the target's
                    // sequence untouched — no slot to account for, and no bucket to create
                    // for an entity this session may never subscribe to.
                    if (crossCall.EntitySequenceNumber <= 0)
                        continue;

                    // A target this session does not follow has no broadcasts to order here; a
                    // bucket and slot marker for it would only accumulate.
                    var crossStateType = ResolveCrossCallStateType(crossCall.EntityId, crossCall.MethodId);
                    if (!TryGetSubscription(crossCall.EntityId, crossStateType, out _))
                        continue;

                    // Must land in the SAME (entityId, stateTypeName) bucket the target's own
                    // subscription uses. Keying this anywhere else silently strands the target:
                    // its grain sequence keeps advancing on every cross-call while the session's
                    // tracked value stands still, and the first direct call to that entity then
                    // reads as a sequence gap, defers its response forever, and the client's
                    // request never resolves.
                    var crossState = GetOrCreateEntityState(crossCall.EntityId, crossStateType);
                    if (crossState.KnownEntitySequence == crossCall.EntitySequenceNumber - 1)
                    {
                        crossState.KnownEntitySequence = crossCall.EntitySequenceNumber;
                    }
                    else if (crossState.KnownEntitySequence < crossCall.EntitySequenceNumber - 1)
                    {
                        crossState.HeldBroadcasts[crossCall.EntitySequenceNumber] = CrossCallSlotMarker;
                    }
                    // crossState.KnownEntitySequence >= crossCall.EntitySequenceNumber: already
                    // applied (shouldn't happen for a fresh cross-call result, but harmless).
                }
            }

            var state = GetOrCreateEntityState(entityId, stateTypeName);
            _logger.RpcReturned(_playerId, entityId, result.EntitySequenceNumber, state.KnownEntitySequence, _rpcBroadcastQueue.Count, result.HasError);

            // Collect preceding broadcasts queued during RPC + drain held.
            // Append directly to allOps to avoid an intermediate List<SessionOp> per RPC.
            AppendPrecedingOps(entityId, stateTypeName, call.IsCrossOptimistic ? result.CrossEntityCalls : null, allOps);

            if (call.IsCrossOptimistic)
                await OnSequencesMissingAsync(result.MissingTargetSequences, entityId, stateTypeName, call,
                    $"An answer to {entityId} from an entity it called was lost");

            if (result.CallerNotSubscribed
                && !await TryRepairLostSubscriptionAsync(entityId, stateTypeName, grainRef, state, result.EntitySequenceNumber))
            {
                // The client missed operations the entity never sent it, so this call's result
                // can't be applied on top of its view — a Server-mode replay would run against
                // stale state. Deferring would park it on a gap nothing fills.
                LoseSession($"{entityId} had lost the player's subscription");
                // An idempotent call is sent again in the next session and answered from its mark.
                if (IsIdempotentCall(call)) return true;
                allOps.Add(new SessionOp
                {
                    EntityId = entityId,
                    RequestId = requestId,
                    Error = $"Subscription to entity {entityId} was lost on the server. The call was applied; " +
                            "a new session gets the entity's state.",
                    OpBytes = ReadOnlyMemory<byte>.Empty,
                    StateTypeId = StateTypeIdOf(stateTypeName),
                });
                return false;
            }

            if (state.KnownEntitySequence >= result.EntitySequenceNumber - 1)
            {
                // Fast path — append result op directly
                state.KnownEntitySequence = Math.Max(state.KnownEntitySequence, result.EntitySequenceNumber);
                allOps.Add(CallResultToSessionOp(entityId, stateTypeName, requestId, result));
                DrainHeldBroadcasts(state, entityId, stateTypeName);
                MergeOutgoingBatch(allOps);
                return false;
            }

            // Deferred path — register for later resolution, append only preceding ops
            _logger.DeferredPath(_playerId, requestId, result.EntitySequenceNumber, state.KnownEntitySequence, allOps.Count);
            _deferredResponses.Add(new DeferredResponse
            {
                RequestId = requestId,
                EntityId = entityId,
                StateTypeName = stateTypeName,
                RequiredEntitySeq = result.EntitySequenceNumber,
                Result = result,
                OriginalCall = call
            });
            // A run that failed takes a number as well, and only its answer, now lost, carried it.
            await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call, $"An answer from {entityId} was lost");
            return true;
        }

        private bool IsIdempotentCall(RpcCall call)
            => call.CallCounter > 0 && call.ClientInstanceId != Guid.Empty && call.CallerId != null
               && _serverSignature?.GetMethodEntry(call.MethodId) is { Idempotent: true };

        /// <summary>
        /// The call took sequence numbers this session never saw: on its entity, and for a
        /// CrossOptimistic call, whose caller gets no broadcasts of it, on any entity it reached. The
        /// next operation there would wait for the gap forever. After a lost answer the session ends.
        /// After a failed write, which hits everyone at once while the storage has trouble, the client
        /// reloads the entities; the new snapshots carry the numbers.
        /// </summary>
        private async Task OnSequencesMissingAsync(MissingSequences missing, string entityId, string stateTypeName, RpcCall call, string reason)
        {
            if (missing == MissingSequences.None) return;
            if (missing == MissingSequences.AnswerLost)
            {
                LoseSession(reason);
                return;
            }
            if (!call.IsCrossOptimistic)
            {
                await NotifySubscriptionLostAsync(entityId, stateTypeName);
                return;
            }
            foreach (var sub in AllSubscriptions().ToList())
                await NotifySubscriptionLostAsync(sub.EntityId, sub.StateTypeName);
        }

        private Task NotifySubscriptionLostAsync(string entityId, string stateTypeName)
        {
            var notice = new SessionNotice
            {
                SubscriptionLost = new SubscriptionLostNotice { EntityId = entityId, StateTypeId = StateTypeIdOf(stateTypeName) },
            };
            return _observerManager.Notify(o => o.OnNotice(notice));
        }

        private SessionOp AlreadyAppliedOp(string entityId, string stateTypeName, long requestId) => new()
        {
            EntityId = entityId,
            RequestId = requestId,
            OpBytes = ReadOnlyMemory<byte>.Empty,
            StateTypeId = StateTypeIdOf(stateTypeName),
            AlreadyApplied = true,
        };

        /// <summary>
        /// The entity reported that it no longer broadcasts to us — its subscriber record was lost
        /// across a reactivation. When nothing was missed (this call is the next op after what we
        /// hold) re-registering at the call's sequence is enough and the client never notices.
        /// Returns false when the client has missed operations and must reload the entity.
        /// </summary>
        private async Task<bool> TryRepairLostSubscriptionAsync(
            string entityId, string stateTypeName, IEntityGrainBase grainRef, EntityOrderingState state, long callSequence)
        {
            if (state.KnownEntitySequence < callSequence - 1)
                return false;
            if (!TryGetSubscription(entityId, stateTypeName, out var sub))
                return false;

            var verdict = await grainRef.ReclaimSubscriptionAsync(
                _playerId, this.AsReference<ISessionManagerReference>(), callSequence,
                sub.ClientVersion, sub.ClientSignatureHash, _clientInstanceId);
            _logger.LogWarning(
                "[SessionManager:{Player}] Entity {EntityId} had lost this subscription; reclaim verdict {Status}",
                _playerId, entityId, verdict.Status);
            // Refreshed: another write landed between the call and the reclaim, so ops were missed
            // after all. Failed: the subscription can't be re-established. The client reloads.
            return verdict.Status == SubscriptionStatus.Continued;
        }

        /// <summary>
        /// Wrap accumulated ops into one SessionResponse with one fresh sequence number,
        /// and add to the replay cache. Returns an empty (seq=0) response if there are no ops.
        /// </summary>
        private SessionResponse FinalizeAccumulatedResponse(List<SessionOp> allOps)
        {
            if (allOps.Count == 0)
            {
                return new SessionResponse
                {
                    SequenceNumber = 0,
                    Operations = new List<SessionOp>(),
                    ServerTimeTicks = DateTime.UtcNow.Ticks
                };
            }

            var sessionSeq = ++_sequenceNumber;
            var response = new SessionResponse
            {
                SequenceNumber = sessionSeq,
                Operations = OrderOps(allOps),
                ServerTimeTicks = DateTime.UtcNow.Ticks
            };

            AddPendingPacket(response);
            CleanupPendingPacketsByCount();
            _logger.FastPath(_playerId, sessionSeq, allOps.Count, 0);
            return response;
        }

        /// <summary>
        /// Append preceding operations (broadcasts queued during the RPC + drained held)
        /// directly onto <paramref name="allOps"/>. Replaces the prior pattern that allocated
        /// a fresh List per RPC just to merge into <paramref name="allOps"/>.
        /// </summary>
        /// <remarks>
        /// Other entities move on as well: by their broadcasts and by the numbers in
        /// <paramref name="crossEntityCalls"/>. What was held or deferred behind those is due now, and
        /// a later broadcast alone would not release it.
        /// </remarks>
        private void AppendPrecedingOps(string entityId, string stateTypeName, List<CrossEntityOperationInfo>? crossEntityCalls, List<SessionOp> allOps)
        {
            AppendQueuedBroadcasts(allOps);
            DrainAndResolve(GetOrCreateEntityState(entityId, stateTypeName), entityId, stateTypeName);
            if (crossEntityCalls != null)
            {
                foreach (var crossCall in crossEntityCalls)
                {
                    if (crossCall.EntitySequenceNumber <= 0) continue;
                    var crossStateType = ResolveCrossCallStateType(crossCall.EntityId, crossCall.MethodId);
                    if (TryGetSubscription(crossCall.EntityId, crossStateType, out _))
                        DrainAndResolve(GetOrCreateEntityState(crossCall.EntityId, crossStateType), crossCall.EntityId, crossStateType);
                }
            }
            // Before the caller adds the call's result, which comes after all of these.
            MergeOutgoingBatch(allOps);
        }

        // ── RPC ordering stash helpers ───────────────────────────────────

        /// <summary>
        /// Reset all RPC reordering state — invoked when the session is reset (supersede,
        /// graceful disconnect, hard terminate). The next caller starts fresh from
        /// <c>RequestId = 1</c>.
        /// </summary>
        private void ResetRpcOrderingState()
        {
            _orderingBuffer.Reset();
            _unanswered = default;
            StopStallClock();
        }

        private void LogDuplicateStash(long requestId)
        {
            switch (_options.DuplicateStashLogLevel)
            {
                case StashDuplicateLogLevel.None: return;
                case StashDuplicateLogLevel.Debug:
                    _logger.LogDebug("[Session] Duplicate stashed RPC requestId={ReqId} player={Player}", requestId, _playerId);
                    break;
                case StashDuplicateLogLevel.Information:
                    _logger.LogInformation("[Session] Duplicate stashed RPC requestId={ReqId} player={Player}", requestId, _playerId);
                    break;
                case StashDuplicateLogLevel.Warning:
                    _logger.LogWarning("[Session] Duplicate stashed RPC requestId={ReqId} player={Player}", requestId, _playerId);
                    break;
            }
        }

        // ── Stall: a gap in RequestId order ───────────────────────────────
        //
        // A timer, not a check on the next request: a client that stopped sending must still be
        // told, and its session closed after MaxStallDuration. Each stage is sent once per gap;
        // when a drain moves the baseline but a later id is still missing, that is a new gap.
        // A call at the head that got no answer holds the order the same way, and each tick runs it.

        private IGrainTimer? _stallTimer;
        private StallStage _stallStageSent;

        private void StartStallClock()
        {
            _stallStartTicks = Environment.TickCount64;
            _stallStageSent = StallStage.None;
            // First tick no later than the soft threshold, so Stalled is not a whole interval late.
            var due = _options.SoftStallNotifyTimeout < _options.StallTickInterval ? _options.SoftStallNotifyTimeout : _options.StallTickInterval;
            _stallTimer ??= this.RegisterGrainTimer(StallTickAsync, due, _options.StallTickInterval);
        }

        private void StopStallClock()
        {
            StopStallTimerOnly();
            _stallStartTicks = 0;
            _stallStageSent = StallStage.None;
        }

        private void StopStallTimerOnly()
        {
            _stallTimer?.Dispose();
            _stallTimer = null;
        }

        private TimeSpan StallElapsed => _stallStartTicks > 0
            ? TimeSpan.FromMilliseconds(Environment.TickCount64 - _stallStartTicks)
            : TimeSpan.Zero;

        private async Task StallTickAsync()
        {
            if (_orderingBuffer.IsEmpty || _stallStartTicks == 0)
            {
                StopStallClock();
                return;
            }

            var elapsed = StallElapsed;
            if (elapsed >= _options.MaxStallDuration)
            {
                await TerminateSessionForStall(elapsed);
                return;
            }

            var stage = elapsed >= _options.HardStallNotifyTimeout ? StallStage.TimeoutPending
                : elapsed >= _options.SoftStallNotifyTimeout ? StallStage.Stalled
                : StallStage.None;
            if (stage > _stallStageSent)
            {
                _stallStageSent = stage;
                await PushStallNotification(stage, elapsed);
            }

            // Last: it can take as long as a grain call may, and the notices above must not wait for it.
            if (_unanswered.RequestId != 0 && _unanswered.TicksToSkip-- <= 0)
                await RunUnansweredRequestAsync();
        }

        /// <summary>After a dispatch: report a closed gap, or restart the clock for the next one.</summary>
        private async Task OnOrderingProgressAsync(long dispatchedBefore)
        {
            if (_stallStartTicks == 0) return;
            bool progressed = _orderingBuffer.LastDispatchedRequestId != dispatchedBefore;
            if (!progressed && !_orderingBuffer.IsEmpty) return;

            if (_stallStageSent != StallStage.None)
                await PushStallNotification(StallStage.Recovered, StallElapsed);

            if (_orderingBuffer.IsEmpty) StopStallClock();
            else
            {
                _stallStartTicks = Environment.TickCount64;
                _stallStageSent = StallStage.None;
            }
        }

        public Task PushPermissionsAsync(SharedMeta.Core.PlayerPermissions permissions)
        {
            if (permissions == null) return Task.CompletedTask;

            var notice = new SessionNotice { Permissions = permissions };
            return _observerManager.Notify(o => o.OnNotice(notice));
        }

        private Task PushStallNotification(StallStage stage, TimeSpan elapsed)
        {
            var notification = new StallNotification
            {
                Stage = stage,
                OldestMissingRequestId = _orderingBuffer.NextExpectedRequestId,
                StashedCount = _orderingBuffer.Count,
                ElapsedMilliseconds = (long)elapsed.TotalMilliseconds,
            };
            var notice = new SessionNotice { Stall = notification };
            return _observerManager.Notify(o => o.OnNotice(notice));
        }


        private async Task TerminateSessionForStashOverflow(long requestId)
        {
            await TerminateSessionWithReason(SharedMeta.Core.Diagnostics.MetaSessionEndReason.StashOverflow,
                $"Request order stash overflow at requestId={requestId} (stashed={_orderingBuffer.Count}, capacity={_orderingBuffer.Capacity})");
        }

        private async Task TerminateSessionForStall(TimeSpan elapsed)
        {
            await TerminateSessionWithReason(SharedMeta.Core.Diagnostics.MetaSessionEndReason.Stall,
                $"RPC ordering stall exceeded {elapsed.TotalSeconds:F0}s (oldestMissing={_orderingBuffer.NextExpectedRequestId}, stashed={_orderingBuffer.Count})");
        }

        private async Task TerminateSessionWithReason(SharedMeta.Core.Diagnostics.MetaSessionEndReason code, string reason)
        {
            try
            {
                await _observerManager.Notify(o => o.OnSessionTerminated(code, reason));
            }
            catch { /* best effort */ }

            _previousSessionIds.Add(_currentSessionId);
            await CloseSessionAsync();

            _logger.LogWarning("[Session] Session terminated for player {Player}: {Reason}", _playerId, reason);
        }

        /// <summary>
        /// Merge any buffered operations from DrainHeldBroadcasts/ResolveDeferredResponses into ops list.
        /// </summary>
        private void MergeOutgoingBatch(List<SessionOp> ops)
        {
            if (_outgoingBatch.Count > 0)
            {
                ops.AddRange(_outgoingBatch);
                _outgoingBatch.Clear();
            }
        }

        /// <summary>
        /// Order operations by entity for deterministic delivery. Sorted in place using a
        /// cached ordinal comparer — Enumerable.OrderBy + ToList allocates a sort buffer,
        /// an OrderedEnumerable, an EnumerableSorter, and walks via Comparer&lt;string&gt;.Default
        /// (CultureAwareComparer). All visible in the per-stack alloc profile.
        /// </summary>
        private static List<SessionOp> OrderOps(List<SessionOp> ops)
        {
            if (ops.Count > 1)
                SortByEntityStable(ops);
            return ops;
        }

        /// <summary>
        /// Groups ops by entity, keeping their order within an entity — a broadcast and the RPC
        /// response of one entity must reach the client in the order they happened. Insertion sort:
        /// stable (List.Sort is not past 16 elements), allocation-free, and batches are small.
        /// </summary>
        private static void SortByEntityStable(List<SessionOp> ops)
        {
            for (int i = 1; i < ops.Count; i++)
            {
                var item = ops[i];
                int j = i - 1;
                while (j >= 0 && string.CompareOrdinal(ops[j].EntityId, item.EntityId) > 0)
                {
                    ops[j + 1] = ops[j];
                    j--;
                }
                ops[j + 1] = item;
            }
        }

        private static readonly Comparison<QueuedBroadcast> QueuedBroadcastByEntityThenSequence =
            static (a, b) =>
            {
                var c = string.CompareOrdinal(a.EntityId, b.EntityId);
                return c != 0 ? c : a.EntitySequenceNumber.CompareTo(b.EntitySequenceNumber);
            };

        #endregion

        #region Broadcast Ordering

        // Batch buffer: collects operations during a single method call, flushed at the end
        private readonly List<SessionOp> _outgoingBatch = new();

        public async Task ReceiveBroadcastAsync(string entityId, string stateTypeName, EntityBroadcast broadcast, long entitySequenceNumber)
        {
            // From an entity the player has left, or had open in an ended session, that has not heard of
            // it. Kept, it would reach the client of the next session.
            if (!IsFollowed(entityId, stateTypeName)) return;

            var state = GetOrCreateEntityState(entityId, stateTypeName);

            if (_inActiveRpc)
            {
                // During active RPC: queue for bundling (no session seq yet)
                _rpcBroadcastQueue.Add(new QueuedBroadcast
                {
                    EntityId = entityId,
                    StateTypeName = stateTypeName,
                    EntitySequenceNumber = entitySequenceNumber,
                    Broadcast = broadcast
                });
                _logger.BroadcastQueuedForRpc(_playerId, entitySequenceNumber);
                return;
            }

            var expectedNext = state.KnownEntitySequence + 1;

            if (state.PendingSnapshots > 0)
            {
                state.HeldBroadcasts[entitySequenceNumber] = broadcast;
            }
            else if (entitySequenceNumber == expectedNext)
            {
                // In order — buffer for batch delivery
                state.KnownEntitySequence = entitySequenceNumber;
                BufferBroadcast(entityId, stateTypeName, broadcast, entitySequenceNumber);

                DrainAndResolve(state, entityId, stateTypeName);
            }
            else if (entitySequenceNumber > expectedNext)
            {
                // Out of order — hold (no session seq yet). Overwrites any prior entry at this
                // seq (rare resubscribe-replay overlap); the displaced broadcast is GC-managed.
                _logger.BroadcastOutOfOrder(entityId, entitySequenceNumber, expectedNext);
                state.HeldBroadcasts[entitySequenceNumber] = broadcast;
            }
            else
            {
                _logger.BroadcastDuplicate(_playerId, entitySequenceNumber, expectedNext);
                // Drop the duplicate — bytes are GC-managed.
            }

            // Flush all buffered operations as one batch to the client
            await FlushOutgoingBatch();
        }

        // The entity starts to send before its snapshot arrives and the subscription is recorded.
        private bool IsFollowed(string entityId, string stateTypeName)
            => TryGetSubscription(entityId, stateTypeName, out _)
               || (_entityStates.TryGetValue(entityId, out var byType)
                   && byType.TryGetValue(stateTypeName, out var state) && state.PendingSnapshots > 0);

        /// <summary>
        /// Buffer a broadcast as a SessionOp for batch delivery. No session-level sequence assigned
        /// yet (FlushOutgoingBatch stamps it); per-entity sequence flows through as-is so the
        /// client can track its highest seen seq per entity.
        /// </summary>
        private void BufferBroadcast(string entityId, string stateTypeName, EntityBroadcast broadcast, long entitySequenceNumber)
        {
            _logger.BufferBroadcast(_playerId, entityId);

            // Add to outgoing batch
            _outgoingBatch.Add(BroadcastToSessionOp(entityId, stateTypeName, broadcast, entitySequenceNumber));
        }

        /// <summary>
        /// Flush all buffered operations as a single SessionResponse with ONE sequence number.
        /// </summary>
        private async Task FlushOutgoingBatch()
        {
            if (_outgoingBatch.Count == 0) return;

            var sessionSeq = ++_sequenceNumber;
            // Sort the in-flight batch in place, then snapshot into a new list for the response
            // (`_outgoingBatch` is cleared below; the response keeps its own list since it lives
            // on in _pendingPackets).
            if (_outgoingBatch.Count > 1)
                SortByEntityStable(_outgoingBatch);
            var response = new SessionResponse
            {
                SequenceNumber = sessionSeq,
                Operations = new List<SessionOp>(_outgoingBatch),
                ServerTimeTicks = DateTime.UtcNow.Ticks
            };

            _logger.FlushBatch(_playerId, sessionSeq, response.Operations.Count);

            // Must clear BEFORE the await below. ReceiveBroadcastAsync is [AlwaysInterleave], so a
            // second broadcast can run while this one is suspended on Notify; it would append to a
            // list still holding this batch's ops and re-ship them under a new session sequence.
            // The client has no per-entity dedup, so those ops replay twice.
            _outgoingBatch.Clear();

            // Store for reconnection replay
            AddPendingPacket(response);
            CleanupPendingPacketsByCount();

            // Park response on the grain instance so the cached _onBatchInvoker delegate can read
            // it without allocating a closure. Cleared in finally so a thrown OnBatch doesn't leave
            // a dangling ref pinning the SessionResponse (and its byte[] payloads).
            _pendingNotifyResponse = response;
            try
            {
                await _observerManager.Notify(_onBatchInvoker);
            }
            finally
            {
                _pendingNotifyResponse = null;
            }
        }

        private void DrainHeldBroadcasts(EntityOrderingState state, string entityId, string stateTypeName)
        {
            while (state.HeldBroadcasts.Count > 0)
            {
                // SortedDictionary.GetEnumerator() returns a struct (no alloc). .First()
                // extension boxes via IEnumerable<KVP>.GetEnumerator — heap alloc per drain step.
                long firstKey;
                EntityBroadcast firstValue;
                using (var e = state.HeldBroadcasts.GetEnumerator())
                {
                    if (!e.MoveNext()) break;
                    var cur = e.Current;
                    firstKey = cur.Key;
                    firstValue = cur.Value;
                }
                if (firstKey != state.KnownEntitySequence + 1) break;

                state.HeldBroadcasts.Remove(firstKey);
                state.KnownEntitySequence = firstKey;
                // CrossCallSlotMarker is a slot reservation, not a real broadcast — its effect
                // is already inlined in the cross-call's replay payload. Skip emission; only
                // advance the sequence counter so subsequent broadcasts aren't held forever.
                if (!ReferenceEquals(firstValue, CrossCallSlotMarker))
                    BufferBroadcast(entityId, stateTypeName, firstValue, firstKey);
            }
        }

        /// <summary>
        /// Moves the broadcasts queued during active RPC, and what they release, onto
        /// <paramref name="allOps"/>. Applies per-entity ordering: in-order broadcasts append,
        /// out-of-order ones go to state.HeldBroadcasts, duplicates drop.
        /// </summary>
        private void AppendQueuedBroadcasts(List<SessionOp> allOps)
        {
            if (_rpcBroadcastQueue.Count == 0) return;

            if (_rpcBroadcastQueue.Count > 1)
                _rpcBroadcastQueue.Sort(QueuedBroadcastByEntityThenSequence);

            foreach (var b in _rpcBroadcastQueue)
            {
                var state = GetOrCreateEntityState(b.EntityId, b.StateTypeName);
                var expectedNext = state.KnownEntitySequence + 1;

                if (b.EntitySequenceNumber == expectedNext)
                {
                    state.KnownEntitySequence = b.EntitySequenceNumber;
                    allOps.Add(BroadcastToSessionOp(b.EntityId, b.StateTypeName, b.Broadcast, b.EntitySequenceNumber));
                }
                else if (b.EntitySequenceNumber > expectedNext)
                {
                    state.HeldBroadcasts[b.EntitySequenceNumber] = b.Broadcast;
                }
                // else: duplicate / old — drop, GC reclaims.
            }

            for (int i = 0; i < _rpcBroadcastQueue.Count; i++)
            {
                var b = _rpcBroadcastQueue[i];
                // Sorted by entity.
                if (i > 0 && _rpcBroadcastQueue[i - 1].EntityId == b.EntityId && _rpcBroadcastQueue[i - 1].StateTypeName == b.StateTypeName) continue;
                DrainAndResolve(GetOrCreateEntityState(b.EntityId, b.StateTypeName), b.EntityId, b.StateTypeName);
            }
            _rpcBroadcastQueue.Clear();
            MergeOutgoingBatch(allOps);
        }

        /// <summary>
        /// Cascading drain + resolve: resolving deferred responses advances KnownEntitySequence,
        /// which may allow held broadcasts to drain, which may satisfy more deferred responses.
        /// Repeats until no more progress is made.
        /// </summary>
        private void DrainAndResolve(EntityOrderingState state, string entityId, string stateTypeName)
        {
            while (true)
            {
                var knownBefore = state.KnownEntitySequence;
                DrainHeldBroadcasts(state, entityId, stateTypeName);
                ResolveDeferredResponses(entityId, stateTypeName);
                if (state.KnownEntitySequence == knownBefore)
                    break;
            }
        }

        /// <summary>
        /// Check if any deferred RPC responses can now be resolved (gap filled).
        /// Resolved responses are buffered to _outgoingBatch.
        /// </summary>
        private void ResolveDeferredResponses(string entityId, string stateTypeName)
        {
            var state = GetOrCreateEntityState(entityId, stateTypeName);

            // Forward, in arrival order: two responses released together keep their request order.
            for (int i = 0; i < _deferredResponses.Count; i++)
            {
                var deferred = _deferredResponses[i];
                if (deferred.EntityId != entityId || deferred.StateTypeName != stateTypeName) continue;
                if (state.KnownEntitySequence < deferred.RequiredEntitySeq - 1) continue;

                // Gap filled!
                _deferredResponses.RemoveAt(i--);
                state.KnownEntitySequence = Math.Max(state.KnownEntitySequence, deferred.RequiredEntitySeq);

                var deferredOp = CallResultToSessionOp(entityId, stateTypeName, deferred.RequestId, deferred.Result);

                _logger.DeferredResolved(deferred.RequestId);

                // Buffer to outgoing batch (will be flushed with other operations)
                _outgoingBatch.Add(deferredOp);
            }
        }

        /// <summary>
        /// Convert an already-per-subscriber-tailored <see cref="EntityBroadcast"/> to a
        /// <see cref="SessionOp"/> for delivery to the client. By contract, the broadcast
        /// arriving here has been stripped per-recipient by <c>EntityGrain.DistributeBroadcasts</c>
        /// → <c>BroadcastTailor.TailorForSubscriber</c> (recursively, including nested trigger
        /// ops in <c>Op.Triggers</c>): exactly one of <c>ReplayPayload</c>/<c>PatchBytes</c> is
        /// populated based on this player's force-patch contributions, and <c>StateBytes</c> is
        /// preserved. SessionManager does NO capability decisioning — it only reshapes the
        /// payload from broadcast-frame to wire-frame.
        /// <para>
        /// 0.24 unification: the broadcast's <c>Op</c> already IS the canonical
        /// <c>MetaOperation</c>, so no field-by-field reconstruction is needed. The pre-refactor
        /// behaviour of repurposing <c>broadcast.ExcludePlayerId</c> into <c>Call.CallerId</c> on
        /// the wire is DROPPED — clients no longer learn the originator id from the broadcast op,
        /// and the server-side caller exclusion in <c>EntityGrain.DistributeBroadcasts</c>
        /// already filters those subscribers out anyway.
        /// </para>
        /// </summary>
        private SessionOp BroadcastToSessionOp(string entityId, string stateTypeName, EntityBroadcast broadcast, long entitySequenceNumber)
        {
            return new SessionOp {
                EntityId = entityId,
                RequestId = 0,
                OpBytes = broadcast.OpBytes,
                EntitySequenceNumber = entitySequenceNumber,
                StateTypeId = StateTypeIdOf(stateTypeName),
            };
        }

        // Server state-type id for the wire; the client translates it to its own.
        private ushort StateTypeIdOf(string stateTypeName)
            => _serverSignature?.StateTypeIdOrUnknown(stateTypeName) ?? ClientSignatureAnnotated.UnknownClientStateTypeId;

        /// <summary>
        /// Convert an EntityCallResult to a SessionOp. The entity sequence number from
        /// <see cref="EntityCallResult.EntitySequenceNumber"/> is carried through to the wire so
        /// the client can populate <see cref="SubscriptionClaim.LastKnownEntitySequence"/> on
        /// next Resume.
        /// </summary>
        private SessionOp CallResultToSessionOp(string entityId, string stateTypeName, long requestId, EntityCallResult result)
        {
            return new SessionOp {
                EntityId = entityId,
                RequestId = requestId,
                OpBytes = result.OpBytes,
                Error = result.Error,
                CrossEntityOperations = result.CrossEntityCalls,
                EntitySequenceNumber = result.EntitySequenceNumber,
                StateTypeId = StateTypeIdOf(stateTypeName),
            };
        }

        private EntityOrderingState GetOrCreateEntityState(string entityId, string stateTypeName)
        {
            if (!_entityStates.TryGetValue(entityId, out var byType))
            {
                byType = new Dictionary<string, EntityOrderingState>();
                _entityStates[entityId] = byType;
            }
            if (!byType.TryGetValue(stateTypeName, out var state))
            {
                state = new EntityOrderingState();
                byType[stateTypeName] = state;
            }
            return state;
        }

        /// <summary>
        /// Takes a subscribe / reclaim snapshot's sequence as the entity's baseline. The entity
        /// registers this session before answering, so broadcasts past the snapshot may already be
        /// held here — merged, not replaced: those at or below the snapshot are in it and dropped,
        /// later ones drain in order now.
        /// </summary>
        /// <summary>Marks a snapshot in flight for the entity; pair with <see cref="AdoptSnapshotSequenceAsync"/> or <see cref="AbandonSnapshot"/>.</summary>
        private void BeginSnapshot(string entityId, string stateTypeName)
            => GetOrCreateEntityState(entityId, stateTypeName).PendingSnapshots++;

        private void AbandonSnapshot(string entityId, string stateTypeName)
        {
            var state = GetOrCreateEntityState(entityId, stateTypeName);
            if (state.PendingSnapshots > 0) state.PendingSnapshots--;
        }

        private async Task AdoptSnapshotSequenceAsync(string entityId, string stateTypeName, long snapshotSequence)
        {
            var state = GetOrCreateEntityState(entityId, stateTypeName);
            if (state.PendingSnapshots > 0) state.PendingSnapshots--;
            // Never backwards: a later snapshot of the same entity may already have moved it on.
            if (snapshotSequence > state.KnownEntitySequence) state.KnownEntitySequence = snapshotSequence;
            if (state.HeldBroadcasts.Count > 0)
            {
                List<long>? covered = null;
                foreach (var key in state.HeldBroadcasts.Keys)
                {
                    if (key > snapshotSequence) break;   // SortedDictionary: ascending
                    (covered ??= new List<long>()).Add(key);
                }
                if (covered != null)
                    foreach (var key in covered) state.HeldBroadcasts.Remove(key);
            }
            DrainAndResolve(state, entityId, stateTypeName);
            await FlushOutgoingBatch();
        }

        private void SetEntityState(string entityId, string stateTypeName, EntityOrderingState state)
        {
            if (!_entityStates.TryGetValue(entityId, out var byType))
            {
                byType = new Dictionary<string, EntityOrderingState>();
                _entityStates[entityId] = byType;
            }
            byType[stateTypeName] = state;
        }

        private void RemoveEntityState(string entityId, string stateTypeName)
        {
            if (_entityStates.TryGetValue(entityId, out var byType))
            {
                byType.Remove(stateTypeName);
                if (byType.Count == 0) _entityStates.Remove(entityId);
            }
        }

        #endregion

        #region Entity Notifications

        public Task NotifyEntityDeactivatingAsync(string entityId, string stateTypeName)
        {
            if (RemoveSubscription(entityId, stateTypeName, out _))
            {
                RemoveEntityState(entityId, stateTypeName);
                _deferredResponses.RemoveAll(d => d.EntityId == entityId && d.StateTypeName == stateTypeName);

                _logger.EntityDeactivated(entityId);

                // Notify observers ([OneWay] — fire-and-forget)
                _observerManager.Notify(o => o.OnEntityDeactivating(entityId));
            }
            return Task.CompletedTask;
        }

        public async Task NotifySubscriptionRevokedAsync(string entityId, string stateTypeName)
        {
            if (!RemoveSubscription(entityId, stateTypeName, out _)) return;
            RemoveEntityState(entityId, stateTypeName);
            _deferredResponses.RemoveAll(d => d.EntityId == entityId && d.StateTypeName == stateTypeName);
            _logger.LogWarning(
                "[SessionManager:{Player}] Entity {EntityId} revoked this subscription; the client re-subscribes",
                _playerId, entityId);

            // Unsequenced: a broadcast still queued from before the revoke carries an entity
            // sequence inside the client's new snapshot and is skipped there.
            var notice = new SessionNotice
            {
                SubscriptionLost = new SubscriptionLostNotice { EntityId = entityId, StateTypeId = StateTypeIdOf(stateTypeName) },
            };
            await _observerManager.Notify(o => o.OnNotice(notice));
        }

        #endregion

        #region Query

        public async Task<QueryCallResponse> QueryEntityAsync(string entityId, string serviceName, RpcCall call)
        {
            // Resolve entity grain directly — no subscription required
            var entityGrain = _entityGrainResolver.GetEntityGrainByService(
                GrainFactory, serviceName, entityId);

            if (entityGrain == null)
                return new QueryCallResponse { Error = $"Cannot resolve entity for service '{serviceName}'" };

            return await entityGrain.HandleQueryAsync(call);
        }

        public Task SignalEntityAsync(string entityId, string serviceName, RpcCall call)
        {
            // Resolve entity grain directly — signal goes through the same grain resolver as queries,
            // bypasses subscription and the session sequence. The grain method is [OneWay] so Orleans
            // does not even send an ACK back to this SessionManager; the task completes immediately
            // after the message is handed to the grain runtime.
            var entityGrain = _entityGrainResolver.GetEntityGrainByService(
                GrainFactory, serviceName, entityId);

            if (entityGrain == null)
            {
                // Scope only on this (rare) path — the happy path logs nothing here.
                using (StartCallHop(call, entityId, 0, _currentSessionId))
                    _logger.LogWarning(
                        "[SessionManager] Signal on unresolved entity '{ServiceName}/{EntityId}' — dropped",
                        serviceName, entityId);
                return Task.CompletedTask;
            }

            return entityGrain.HandleSignalAsync(call);
        }

        #endregion

        #region Acknowledgment

        public Task AcknowledgeSequenceAsync(Guid sessionId, long sequenceNumber)
        {
            if (RejectStale(sessionId, nameof(AcknowledgeSequenceAsync))) return Task.CompletedTask;
            CleanupPendingPacketsBySequence(sequenceNumber);
            return Task.CompletedTask;
        }

        private void CleanupPendingPacketsBySequence(long acknowledgedSequence)
        {
            // _pendingPackets is ordered by SequenceNumber (Add happens with ++_sequenceNumber).
            // Find the first index with seq > ack — everything before is removable as a single
            // O(N-K) RemoveRange, vs N×O(N) on per-element RemoveAt walk.
            int removeUpTo = 0;
            int count = _pendingPackets.Count;
            while (removeUpTo < count && _pendingPackets[removeUpTo].SequenceNumber <= acknowledgedSequence)
                removeUpTo++;
            if (removeUpTo > 0)
            {
                RemoveOldestPendingPackets(removeUpTo);
                _logger.PacketsCleanedBySeq(removeUpTo, acknowledgedSequence);
            }
        }

        // Pool ref-count machinery was removed in the PooledPayload → ROM<byte> refactor.
        // OpBytes is now GC-backed; eviction just drops references and GC reclaims naturally.
        private void ReleaseAndClearPendingPackets()
        {
            _pendingPackets.Clear();
            _responseByRequestId?.Clear();
        }

        // requestId → the pending packet carrying its response. Every change to _pendingPackets
        // goes through the helpers below so the index never answers for an evicted packet —
        // a stale hit would return a reply the client already acknowledged, a miss would re-run
        // the call. Built lazily: the persisted packet list comes back on activation without it.
        private Dictionary<long, SessionResponse>? _responseByRequestId;

        private Dictionary<long, SessionResponse> PendingResponseIndex()
        {
            if (_responseByRequestId != null) return _responseByRequestId;
            var index = new Dictionary<long, SessionResponse>();
            for (int i = 0; i < _pendingPackets.Count; i++)
                IndexPacket(index, _pendingPackets[i]);
            return _responseByRequestId = index;
        }

        private static void IndexPacket(Dictionary<long, SessionResponse> index, SessionResponse packet)
        {
            var ops = packet.Operations;
            for (int j = 0; j < ops.Count; j++)
                if (ops[j].RequestId > 0) index.TryAdd(ops[j].RequestId, packet);
        }

        private void AddPendingPacket(SessionResponse packet)
        {
            _pendingPackets.Add(packet);
            if (_responseByRequestId != null) IndexPacket(_responseByRequestId, packet);
        }

        private void RemoveOldestPendingPackets(int count)
        {
            if (_responseByRequestId != null)
            {
                for (int i = 0; i < count; i++)
                {
                    var packet = _pendingPackets[i];
                    var ops = packet.Operations;
                    for (int j = 0; j < ops.Count; j++)
                    {
                        var id = ops[j].RequestId;
                        if (id > 0 && _responseByRequestId.TryGetValue(id, out var indexed) && ReferenceEquals(indexed, packet))
                            _responseByRequestId.Remove(id);
                    }
                }
            }
            _pendingPackets.RemoveRange(0, count);
        }
        private void ReleaseAndClearDeferredResponses() => _deferredResponses.Clear();
        private void ReleaseAndClearRpcBroadcastQueue() => _rpcBroadcastQueue.Clear();
        private void ReleaseAndClearEntityStates()
        {
            foreach (var byType in _entityStates.Values)
                foreach (var state in byType.Values)
                    state.HeldBroadcasts.Clear();
            _entityStates.Clear();
        }

        #endregion

        #region Helpers

        public Task<Guid> GetCurrentSessionIdAsync()
        {
            return Task.FromResult(_currentSessionId);
        }

        /// <summary>
        /// 0.24.0+ Client-driven subscription reclaim. Per claim, ask the entity grain for a
        /// verdict; populate local <see cref="_subscribedEntities"/> + <see cref="_entityStates"/>
        /// from the successful results. Failed results are returned in the list so the caller
        /// can decide whether to abort the whole Resume.
        /// </summary>
        private async Task<List<SubscriptionResult>> ReclaimClaimedSubscriptionsAsync(
            IReadOnlyList<SubscriptionClaim> claims,
            string? clientVersion,
            ulong clientSignatureHash)
        {
            var results = new List<SubscriptionResult>(claims.Count);
            var sessionRef = this.AsReference<ISessionManagerReference>();

            foreach (var claim in claims)
            {
                try
                {
                    var entityGrain = GetEntityGrain(claim.EntityId, claim.StateTypeName);
                    if (entityGrain == null)
                    {
                        results.Add(new SubscriptionResult
                        {
                            EntityId = claim.EntityId,
                            Status = SubscriptionStatus.Failed,
                            FailureReason = $"Unknown state type '{claim.StateTypeName}' on server",
                            StateTypeName = claim.StateTypeName,
                        });
                        continue;
                    }

                    SubscriptionResult verdict;
                    BeginSnapshot(claim.EntityId, claim.StateTypeName);
                    try
                    {
                        verdict = await entityGrain.ReclaimSubscriptionAsync(
                            _playerId, sessionRef, claim.LastKnownEntitySequence,
                            clientVersion, clientSignatureHash, _clientInstanceId);
                    }
                    catch
                    {
                        AbandonSnapshot(claim.EntityId, claim.StateTypeName);
                        throw;
                    }

                    if (verdict.Status == SubscriptionStatus.Failed)
                        AbandonSnapshot(claim.EntityId, claim.StateTypeName);
                    else
                    {
                        SetSubscription(claim.EntityId, claim.StateTypeName, new EntitySubscriptionInfo(
                            entityId: claim.EntityId,
                            stateTypeName: claim.StateTypeName,
                            grainRef: entityGrain,
                            clientVersion: clientVersion,
                            clientSignatureHash: clientSignatureHash));

                        await AdoptSnapshotSequenceAsync(claim.EntityId, claim.StateTypeName, verdict.EntitySequenceNumber);

                        _logger.SubscribedToEntity(_playerId, claim.EntityId, verdict.EntitySequenceNumber);
                    }

                    results.Add(verdict);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[SessionManager:{Player}] Reclaim threw for entity {EntityId}", _playerId, claim.EntityId);
                    results.Add(new SubscriptionResult
                    {
                        EntityId = claim.EntityId,
                        Status = SubscriptionStatus.Failed,
                        FailureReason = ex.Message,
                        StateTypeName = claim.StateTypeName,
                    });
                }
            }

            return results;
        }

        private IEntityGrainBase? GetEntityGrain(string entityId, string stateTypeName)
        {
            return _entityGrainResolver.GetEntityGrain(GrainFactory, stateTypeName, entityId);
        }

        private Task CleanupExpiredObservers()
        {
            _observerManager.ClearExpired();
            return Task.CompletedTask;
        }

        private void CleanupPendingPacketsByCount()
        {
            if (_pendingPackets.Count > MaxPendingPackets)
            {
                var toRemove = _pendingPackets.Count - MaxPendingPackets / 2;
                // ROM-backed by GC byte[] — eviction just drops the reference.
                RemoveOldestPendingPackets(toRemove);
                _logger.PacketsCleanedByCount(toRemove);
            }
        }

        #endregion
    }
}
