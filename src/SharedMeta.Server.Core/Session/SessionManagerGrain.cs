using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Orleans.Utilities;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Server;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// The player's session: which entities the client follows, the order its requests run in, and the
    /// packets it is sent. One grain per player.
    /// </summary>
    /// <remarks>
    /// Requests run in the order of their ids, and changes of an entity reach the client in the order of
    /// the entity's sequence numbers. Everything a turn produces goes out as one packet with one
    /// sequence number of the session.
    /// <para>
    /// Only broadcasts interleave with other calls of this grain: while one of its methods awaits,
    /// nothing but <see cref="ReceiveBroadcastAsync"/> can run.
    /// </para>
    /// </remarks>
    public class SessionManagerGrain : Grain, ISessionManager, ISessionManagerReference
    {
        private readonly ILogger<SessionManagerGrain> _logger;
        private readonly IEntityGrainResolver _entityGrainResolver;
        private readonly SessionManagerOptions _options;
        private readonly EntityGrainOptions _entityOptions;
        private readonly MetaServerSignature? _serverSignature;
        private readonly SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry _telemetry;

        private readonly string _playerId;
        private Guid _currentSessionId;
        // False in a new activation, also one that read the session's record: the subscriptions and the
        // observer were only in memory, and the client brings them back with a Resume.
        private bool _clientConnected;
        // The client process behind the current session (idempotent calls); Empty when it sends none.
        private Guid _clientInstanceId;
        private long _sequenceNumber;

        // What the next activation needs for a Resume. Written when the session ends or the grain
        // deactivates, never for a call.
        private readonly IPersistentState<SessionManagerGrainState> _persistentState;

        private readonly SessionEntities _entities;
        // Over the list of the persisted state; set on activation.
        private SentPackets _sent = null!;

        private readonly ObserverManager<ISessionObserver> _observerManager;
        // Of the connection that opened or resumed the session last.
        private ISessionObserver? _connectedObserver;
        private IDisposable? _observerCleanupTimer;
        private static readonly TimeSpan ObserverCleanupInterval = TimeSpan.FromSeconds(30);

        // Passed to every Notify, so that a packet costs no closure. The packet goes through a field,
        // which is safe because the calls of an observer are one-way: Notify never waits.
        private readonly Func<ISessionObserver, Task> _sendPacket;
        private SessionResponse? _packetToSend;

        // Set from the start of a turn that runs calls until its ops are complete: broadcasts are queued
        // instead of sent. Any await in between lets one in, and sent at once it would overtake the
        // earlier ops of its entity that the turn still holds.
        private bool _inActiveRpc;
        private readonly List<QueuedBroadcast> _rpcBroadcastQueue = [];

        // Requests that arrived before those with lower ids, and the highest id that ran.
        private readonly RpcOrderingBuffer<SessionRequest> _orderingBuffer;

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

        private readonly record struct SessionRequest(
            long RequestId, string EntityId, string StateTypeName,
            // Keeps its own TraceParent: a stashed call runs later inside another request's turn and
            // must log under its own call id, not the predecessor's.
            RpcCall? Call,
            // Refused before reaching the session (handler gate): answered with this error in its turn.
            string? Rejection,
            // When it arrived ahead of its turn; 0 = it did not, and is parked for another run.
            long StashedTimestamp = 0);

        private readonly record struct QueuedBroadcast(
            string EntityId, string StateTypeName, long EntitySequenceNumber, EntityBroadcast Broadcast);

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

        /// <summary>
        /// State type of a cross-entity call's target: a method belongs to a service, and that to exactly
        /// one state. A host without a signature (a bare test harness) is answered by the only
        /// subscription under that id. "" when even that is unclear: attributing the number to a wrong
        /// entity would break the order of a real subscription.
        /// </summary>
        private string ResolveCrossCallStateType(string entityId, ushort methodId)
        {
            var fromSignature = _serverSignature?.GetMethodEntry(methodId)?.StateTypeName;
            return !string.IsNullOrEmpty(fromSignature) ? fromSignature : _entities.OnlyStateTypeOf(entityId) ?? "";
        }

        public SessionManagerGrain(
            IMetaSerializer serializer,
            ILogger<SessionManagerGrain> logger,
            IEntityGrainResolver entityGrainResolver,
            [PersistentState(SessionStorage.StateName, SessionStorage.ProviderName)] IPersistentState<SessionManagerGrainState> persistentState,
            IOptions<SessionManagerOptions>? options = null,
            MetaServerSignature? serverSignature = null,
            SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry? telemetry = null,
            IOptions<EntityGrainOptions>? entityOptions = null)
        {
            _telemetry = telemetry ?? SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry.Default;
            _serverSignature = serverSignature;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _entityGrainResolver = entityGrainResolver ?? throw new ArgumentNullException(nameof(entityGrainResolver));
            _persistentState = persistentState ?? throw new ArgumentNullException(nameof(persistentState));
            _options = options?.Value ?? new SessionManagerOptions();
            _entityOptions = entityOptions?.Value ?? new EntityGrainOptions();
            _observerManager = new ObserverManager<ISessionObserver>(TimeSpan.FromMinutes(2), _logger);
            _playerId = this.GetPrimaryKeyString();
            _entities = new SessionEntities(StateTypeIdOf);
            _orderingBuffer = new RpcOrderingBuffer<SessionRequest>(Math.Max(1, _options.StashCapacity));
            _sendPacket = observer => observer.OnBatch(_packetToSend!);
        }

        public override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _logger.SessionActivated(_playerId);
            var state = _persistentState.State;
            _sent = new SentPackets(state.PendingPackets ??= new List<SessionResponse>());

            if (state.Populated)
            {
                _currentSessionId = state.CurrentSessionId;
                _sequenceNumber = state.SequenceNumber;
                // Counted from zero, the requests the client sends again would wait for ones it has
                // finished long ago.
                if (state.LastDispatchedRequestId > 0)
                    _orderingBuffer.AdvanceLastDispatched(state.LastDispatchedRequestId);

                _logger.LogInformation(
                    "[SessionManager:{Player}] Reactivated with persisted state: sessionId={Session}, seq={Seq}, pendingPackets={PktCount}, lastDispatched={LastDispatched}",
                    _playerId, _currentSessionId, _sequenceNumber, _sent.Count, _orderingBuffer.LastDispatchedRequestId);
            }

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

            // With the silo go its entities: there is nobody to unsubscribe from.
            var subscriptions = _entities.RemoveAll();
            if (reason.ReasonCode != DeactivationReasonCode.ShuttingDown)
                await UnsubscribeAsync(subscriptions);

            if (_currentSessionId != Guid.Empty) await SaveSessionAsync();
            _sent.Clear();

            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        // The client brings its subscriptions itself.
        private async Task SaveSessionAsync()
        {
            var state = _persistentState.State;
            state.Populated = true;
            state.CurrentSessionId = _currentSessionId;
            state.SequenceNumber = _sequenceNumber;
            state.LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId;
            try { await _persistentState.WriteStateAsync(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SessionManager:{Player}] Failed to persist session state on deactivate", _playerId);
            }
        }

        // Kept on disk, it would be offered for a Resume after the next activation.
        private async Task ForgetSavedSessionAsync()
        {
            var state = _persistentState.State;
            if (!state.Populated) return;
            state.Populated = false;
            state.CurrentSessionId = Guid.Empty;
            state.LastDispatchedRequestId = 0;
            try { await _persistentState.WriteStateAsync(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SessionManager:{Player}] Failed to clear persistent state of a closed session", _playerId);
            }
        }

        #region Session Management

        public Task<SessionConnectionResult> ConnectAsync(Guid sessionId, long lastAcknowledgedSequence, SessionConnectMode mode, long lastCompletedRequestId, IReadOnlyList<SubscriptionClaim>? claimedSubscriptions, string? clientVersion, ulong clientSignatureHash, ISessionObserver? observer = null, Guid clientInstanceId = default)
        {
            if (mode != SessionConnectMode.Resume) return StartSessionAsync(sessionId, observer, clientInstanceId);

            // A client that has seen more packets than the session sent was connected to a later
            // activation, which was lost with its silo: new packets would repeat the old numbers,
            // and the client would skip them.
            if (IsCurrentSession(sessionId) && lastAcknowledgedSequence <= _sequenceNumber)
                return ResumeSessionAsync(sessionId, lastAcknowledgedSequence, lastCompletedRequestId, claimedSubscriptions,
                    clientVersion, clientSignatureHash, observer, clientInstanceId);

            // The client decides whether to start a new one.
            _logger.OldSessionRejected(sessionId, _playerId);
            return Task.FromResult(new SessionConnectionResult
            {
                Success = false,
                Error = "Session unknown to server (resume failed)",
                SessionId = _currentSessionId,
                ServerTimeTicks = DateTime.UtcNow.Ticks,
                FailureReason = SessionConnectFailureReason.SessionUnknown,
            });
        }

        private async Task<SessionConnectionResult> StartSessionAsync(Guid sessionId, ISessionObserver? observer, Guid clientInstanceId)
        {
            if (_currentSessionId != Guid.Empty)
            {
                await _observerManager.Notify(o => o.OnSessionTerminated(
                    MetaSessionEndReason.Superseded, "Session superseded by new connection"));
                await ForgetSessionAsync();
                _logger.SessionSuperseded(sessionId, _playerId);
            }
            else
            {
                _logger.NewSessionStarted(_playerId, sessionId);
            }

            _currentSessionId = sessionId;
            AdoptConnection(observer, clientInstanceId);

            return new SessionConnectionResult
            {
                Success = true,
                SessionId = sessionId,
                IsNewSession = true,
                OfflineReplayWindowTicks = _entityOptions.OfflineReplayWindowTicks,
                MissedPackets = new List<SessionResponse>(),
                ServerTimeTicks = DateTime.UtcNow.Ticks,
                FailureReason = SessionConnectFailureReason.None,
            };
        }

        private async Task<SessionConnectionResult> ResumeSessionAsync(
            Guid sessionId, long lastAcknowledgedSequence, long lastCompletedRequestId, IReadOnlyList<SubscriptionClaim>? claims,
            string? clientVersion, ulong clientSignatureHash, ISessionObserver? observer, Guid clientInstanceId)
        {
            _clientInstanceId = clientInstanceId;
            // The client has answers this grain may have lost with an activation. Counted from the old
            // number, its next request would wait for ones it will never send again.
            var baselineBefore = _orderingBuffer.LastDispatchedRequestId;
            if (lastCompletedRequestId > 0)
                _orderingBuffer.AdvanceLastDispatched(lastCompletedRequestId);
            _logger.LogInformation(
                "[SessionManager:{Player}] Resume baseline check: persisted={Before}, clientReported={Reported}, after={After}",
                _playerId, baselineBefore, lastCompletedRequestId, _orderingBuffer.LastDispatchedRequestId);

            var now = DateTime.UtcNow.Ticks;
            List<SubscriptionResult>? verdicts = null;
            if (claims != null)
            {
                await LeaveUnclaimedAsync(claims);
                if (claims.Count > 0)
                    verdicts = await ReclaimSubscriptionsAsync(claims, clientVersion, clientSignatureHash);
            }

            var failed = verdicts?.Count(v => v.Status == SubscriptionStatus.Failed) ?? 0;
            if (failed > 0)
            {
                // The client falls back to a fresh session, often on this same connection.
                // Superseding the old one then would tell it that another device took over,
                // and it would drop the calls it kept.
                await CloseSessionAsync();

                _logger.LogWarning(
                    "[SessionManager:{Player}] Resume aborted — {FailedCount} of {Total} subscriptions failed reclaim",
                    _playerId, failed, verdicts!.Count);
                return new SessionConnectionResult
                {
                    Success = false,
                    Error = $"Subscription reclaim failed for {failed} entity(ies)",
                    SessionId = sessionId,
                    ServerTimeTicks = now,
                    Subscriptions = verdicts,
                    FailureReason = SessionConnectFailureReason.SubscriptionReclaimFailed,
                };
            }

            // After the reclaim, and with the observer attached in this same turn: packets
            // sent while reclaiming are among the missed ones, and anything later reaches the
            // observer — nothing falls between the response and a separate SetObserver.
            var missedPackets = _sent.After(lastAcknowledgedSequence);
            AdoptConnection(observer, clientInstanceId);
            _logger.SessionResumed(_playerId, missedPackets.Count);

            return new SessionConnectionResult
            {
                Success = true,
                SessionId = sessionId,
                IsNewSession = false,
                OfflineReplayWindowTicks = _entityOptions.OfflineReplayWindowTicks,
                MissedPackets = missedPackets,
                ServerTimeTicks = now,
                Subscriptions = verdicts,
                FailureReason = SessionConnectFailureReason.None,
                // RPCs don't interleave with this turn, so every call up to here completed
                // at its entity before the reclaim snapshots were read.
                LastDispatchedRequestId = _orderingBuffer.LastDispatchedRequestId,
            };
        }

        private void AdoptConnection(ISessionObserver? observer, Guid clientInstanceId)
        {
            _clientInstanceId = clientInstanceId;
            _connectedObserver = observer;
            _clientConnected = true;
            if (observer != null) AttachObserver(observer);
        }

        // Left while the connection was dead and nobody here had noticed that yet.
        private Task LeaveUnclaimedAsync(IReadOnlyList<SubscriptionClaim> claims)
        {
            var claimed = claims.Select(c => (c.EntityId, c.StateTypeName)).ToHashSet();
            var left = _entities.Subscriptions.Where(s => !claimed.Contains((s.EntityId, s.StateTypeName))).ToList();
            foreach (var subscription in left)
                _entities.Remove(subscription.EntityId, subscription.StateTypeName, out _, out _);
            return UnsubscribeAsync(left);
        }

        /// <summary>
        /// Asks each claimed entity whether the client's copy is still the current one; if not, its answer
        /// brings a snapshot. An entity that refuses is reported as failed, for the caller to decide.
        /// </summary>
        private async Task<List<SubscriptionResult>> ReclaimSubscriptionsAsync(
            IReadOnlyList<SubscriptionClaim> claims, string? clientVersion, ulong clientSignatureHash)
        {
            var verdicts = new List<SubscriptionResult>(claims.Count);
            foreach (var claim in claims)
                verdicts.Add(await ReclaimSubscriptionAsync(claim, clientVersion, clientSignatureHash));
            return verdicts;
        }

        private async Task<SubscriptionResult> ReclaimSubscriptionAsync(SubscriptionClaim claim, string? clientVersion, ulong clientSignatureHash)
        {
            SubscriptionResult Failed(string reason) => new()
            {
                EntityId = claim.EntityId,
                Status = SubscriptionStatus.Failed,
                FailureReason = reason,
                StateTypeName = claim.StateTypeName,
            };

            var grain = GetEntityGrain(claim.EntityId, claim.StateTypeName);
            if (grain == null) return Failed($"Unknown state type '{claim.StateTypeName}' on server");

            _entities.AskForSnapshot(claim.EntityId, claim.StateTypeName);
            SubscriptionResult verdict;
            try
            {
                verdict = await grain.ReclaimSubscriptionAsync(
                    _playerId, this.AsReference<ISessionManagerReference>(), claim.LastKnownEntitySequence,
                    clientVersion, clientSignatureHash, _clientInstanceId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SessionManager:{Player}] Reclaim threw for entity {EntityId}", _playerId, claim.EntityId);
                verdict = Failed(ex.Message);
            }

            var due = new List<SessionOp>();
            if (verdict.Status == SubscriptionStatus.Failed)
                _entities.AbandonSnapshot(claim.EntityId, claim.StateTypeName, due);
            else
            {
                _entities.AdoptSnapshot(
                    new EntitySubscription(claim.EntityId, claim.StateTypeName, grain, clientVersion, clientSignatureHash),
                    verdict.EntitySequenceNumber, due);
                _logger.SubscribedToEntity(_playerId, claim.EntityId, verdict.EntitySequenceNumber);
            }
            await SendPacketAsync(due);
            return verdict;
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
                return observer.OnSessionTerminated(MetaSessionEndReason.Lost, NotConnectedError);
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
            await ForgetSessionAsync();
            await ForgetSavedSessionAsync();
        }

        private static readonly TimeSpan UnsubscribeLimit = TimeSpan.FromSeconds(3);

        /// <summary>Nobody can resume the session afterwards.</summary>
        private async Task ForgetSessionAsync()
        {
            _observerManager.Clear();
            _currentSessionId = Guid.Empty;
            _clientConnected = false;
            _connectedObserver = null;
            _sequenceNumber = 0;
            _lostReason = null;
            _sent.Clear();
            _rpcBroadcastQueue.Clear();
            ResetRpcOrderingState();
            // Not for long: an entity on a lost silo answers only by a timeout, and the client is
            // already connecting again.
            await Task.WhenAny(UnsubscribeAsync(_entities.RemoveAll()), Task.Delay(UnsubscribeLimit));
        }

        // Forgotten here before, so that what they still send is not taken for the next session's.
        private Task UnsubscribeAsync(List<EntitySubscription> subscriptions)
        {
            if (subscriptions.Count == 0) return Task.CompletedTask;
            async Task EndAsync(EntitySubscription subscription)
            {
                try { await subscription.Grain.UnsubscribeAsync(_playerId); }
                catch (Exception ex) { _logger.ErrorUnsubscribing(ex, subscription.EntityId); }
            }
            return Task.WhenAll(subscriptions.Select(EndAsync));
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

            // A session nobody listens to gets no broadcasts. The client claims its subscriptions with
            // the Resume. All answers are waited for: one that ended a subscription later than the
            // Resume renewed it would leave the client without broadcasts.
            var subscriptions = _entities.RemoveAll();
            _rpcBroadcastQueue.Clear();
            await UnsubscribeAsync(subscriptions);

            _logger.TransportDisconnected(_playerId, subscriptions.Count);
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

            var grain = GetEntityGrain(entityId, stateTypeName);
            if (grain == null)
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = $"Could not resolve entity grain for type {stateTypeName}",
                    IsPermanentFailure = true,
                };

            EntitySnapshot snapshot;
            var due = new List<SessionOp>();
            _entities.AskForSnapshot(entityId, stateTypeName);
            try
            {
                snapshot = await grain.SubscribeAsync(_playerId, this.AsReference<ISessionManagerReference>(), clientVersion, clientSignatureHash, clientInstanceId);
            }
            catch (Exception ex)
            {
                _logger.ErrorSubscribing(ex, entityId);
                _entities.AbandonSnapshot(entityId, stateTypeName, due);
                await SendPacketAsync(due);
                return new EntitySubscriptionResult
                {
                    Success = false,
                    Error = ex.Message,
                    FeatureRequirement = (ex as IncompatibleFeatureException)?.Requirement,
                    IsPermanentFailure = ex is IncompatibleFeatureException or EntityAccessDeniedException or UnauthorizedAccessException,
                };
            }

            _entities.AdoptSnapshot(
                new EntitySubscription(entityId, stateTypeName, grain, clientVersion, clientSignatureHash),
                snapshot.CurrentSequenceNumber, due);
            await SendPacketAsync(due);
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
                LastClientTimeTicks = snapshot.LastClientTimeTicks,
                AppliedCrossCalls = snapshot.AppliedCrossCalls,
            };
        }

        public async Task UnsubscribeFromEntityAsync(Guid sessionId, string entityId, string stateTypeName)
        {
            if (RejectStale(sessionId, nameof(UnsubscribeFromEntityAsync))) return;
            if (!_entities.Remove(entityId, stateTypeName, out var subscription, out var unanswered)) return;

            // The client has dropped its copy, so the changes before these calls do not matter to it any
            // more, but it still waits for the answers.
            await SendPacketAsync(unanswered
                .Select(answer => SessionEntities.ToOp(entityId, StateTypeIdOf(stateTypeName), answer)).ToList());
            await UnsubscribeAsync([subscription]);
            _logger.UnsubscribedFromEntity(_playerId, entityId);
        }

        #endregion

        #region RPC Handling

        public Task<SessionResponse> SendToEntityAsync(string entityId, string stateTypeName, long requestId, RpcCall call, long lastAcknowledgedSequence, Guid sessionId)
            => ProcessRequestAsync(new SessionRequest(requestId, entityId, stateTypeName, call, Rejection: null), lastAcknowledgedSequence, sessionId);

        public Task<SessionResponse> RejectRequestAsync(Guid sessionId, long requestId, string entityId, string stateTypeName, string error, long lastAcknowledgedSequence)
            => ProcessRequestAsync(new SessionRequest(requestId, entityId, stateTypeName, Call: null, error), lastAcknowledgedSequence, sessionId);

        /// <summary>
        /// Every request id the client sends passes through here in order, executed or refused:
        /// the ordering baseline advances only by dispatch, so an id that is answered without
        /// passing through would stall every later call of the session.
        /// </summary>
        private async Task<SessionResponse> ProcessRequestAsync(SessionRequest request, long lastAcknowledgedSequence, Guid sessionId)
        {
            // Not "superseded": no other device has the session, and the client keeps its calls.
            if (!_clientConnected)
                return SessionResponse.ForError(NotConnectedError, SessionErrorKind.SessionNotConnected);

            var requestId = request.RequestId;
            if (!IsCurrentSession(sessionId))
            {
                _logger.RpcSessionSuperseded(requestId, sessionId, _currentSessionId);
                return SessionResponse.ForError("Session superseded", SessionErrorKind.SessionSuperseded);
            }

            if (requestId <= 0 || requestId > RpcOrderingBuffer<SessionRequest>.MaxRequestId)
                return SessionResponse.ForError($"Invalid request id {requestId}.");

            // Before the ack: a request sent again may carry an ack that covers its own answer, and
            // cleaning first would drop the answer it is asking for.
            if (_sent.TryFindAnswer(requestId, out var answered))
            {
                _logger.CachedResponseReturned(requestId);
                return answered;
            }
            // Ran, but its answer waits for earlier changes of the entity and comes with them.
            if (_entities.IsAnswerHeld(requestId)) return Unnumbered();

            if (lastAcknowledgedSequence > 0) DropAcknowledgedPackets(lastAcknowledgedSequence);

            switch (_orderingBuffer.Classify(requestId))
            {
                case RequestPosition.OutOfOrder: return await StashAsync(request);
                case RequestPosition.Stale: return Unnumbered(await AnswerStaleAsync(request));
            }

            var ops = new List<SessionOp>();
            if (await RunTurnAsync(request, ops) is { } lost)
            {
                await EndLostSessionAsync(lost, ops);
                return SessionResponse.ForError(lost, SessionErrorKind.SessionNotConnected);
            }
            return ops.Count == 0 ? Unnumbered() : PackPacket(ops);
        }

        // Outside the packets a client acknowledges. Without ops: the answer comes later.
        private static SessionResponse Unnumbered(SessionOp? op = null) => new()
        {
            SequenceNumber = 0,
            Operations = op is { } only ? [only] : [],
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        };

        private async Task<SessionResponse> StashAsync(SessionRequest request)
        {
            var requestId = request.RequestId;
            switch (_orderingBuffer.TryStash(requestId, request with { StashedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() }))
            {
                case StashResult.Overflow:
                    // The order cannot be restored any more.
                    await TerminateSessionAsync(MetaSessionEndReason.StashOverflow,
                        $"Request order stash overflow at requestId={requestId} (stashed={_orderingBuffer.Count}, capacity={_orderingBuffer.Capacity})");
                    return SessionResponse.ForError($"Request order stash overflow at requestId={requestId}");
                case StashResult.Duplicate:
                    LogDuplicateStash(requestId);
                    break;
                case StashResult.Stashed:
                    SharedMeta.Server.Core.Telemetry.MetricEvents.RpcOrder.Stashed();
                    if (_stallStartTicks == 0) StartStallClock();
                    break;
            }
            return Unnumbered();
        }

        /// <summary>
        /// The request ran before and its answer is gone. It must not run again: what it did stays, and
        /// the client may have seen it. The entity still knows whether an idempotent call was applied;
        /// for any other the client gets an error, or it would ask forever.
        /// </summary>
        private async Task<SessionOp> AnswerStaleAsync(SessionRequest request)
        {
            var (requestId, entityId, stateTypeName, call, _, _) = request;
            if (call is { CallCounter: > 0 } && call.ClientInstanceId != Guid.Empty
                && _entities.TryGetSubscription(entityId, stateTypeName, out var subscription))
            {
                try
                {
                    if (await subscription.Grain.IsCallAppliedAsync(_playerId, call.ClientInstanceId, call.MethodId, call.CallCounter))
                        return AlreadyAppliedOp(entityId, stateTypeName, requestId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Session:{Player}] Applied-call check failed for requestId={ReqId}", _playerId, requestId);
                }
            }

            _logger.LogWarning(
                "[Session:{Player}] Stale RPC requestId={ReqId} with cache miss, lastDispatched={Last} — returning error to unstick client",
                _playerId, requestId, _orderingBuffer.LastDispatchedRequestId);
            return ErrorOp(entityId, stateTypeName, requestId,
                "Request was processed by a previous server instance — result no longer available");
        }

        /// <summary>
        /// Runs a request that is next in order, or none, and the parked ones behind it, and appends to
        /// <paramref name="ops"/> all that has to reach the client.
        /// </summary>
        /// <returns>Why the session cannot go on, or null.</returns>
        private async Task<string?> RunTurnAsync(SessionRequest? next, List<SessionOp> ops)
        {
            var dispatchedBefore = _orderingBuffer.LastDispatchedRequestId;
            _inActiveRpc = true;
            try
            {
                var answered = true;
                // Already parked: a resend of a call that got no answer yet. It runs from there.
                if (next is { } request && !_orderingBuffer.TryPeekNext(out _))
                {
                    // Dispatched whatever its outcome: the client takes an error op as final and
                    // never resends, so an id left undispatched would hold every later call forever.
                    answered = await RunOneRequestAsync(request, ops);
                    if (answered) _orderingBuffer.MarkDispatchedInOrder(request.RequestId);
                    else _orderingBuffer.TryStash(request.RequestId, request);
                }
                if (answered && _lostReason == null) await RunParkedRequestsAsync(ops);
                if (_lostReason == null) await OnOrderingProgressAsync(dispatchedBefore);
                TakeQueuedBroadcasts(ops);
            }
            finally
            {
                _inActiveRpc = false;
                _rpcBroadcastQueue.Clear();
            }
            return _lostReason;
        }

        /// <summary>
        /// Runs the parked calls that are next in order, until an id is missing or a call gets no
        /// answer. The latter stays at the head: the client was told to wait for it, so the stall
        /// timer runs it again.
        /// </summary>
        private async Task RunParkedRequestsAsync(List<SessionOp> ops)
        {
            while (_lostReason == null && _orderingBuffer.TryPeekNext(out var parked))
            {
                var turn = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!await RunOneRequestAsync(parked, ops)) return;
                _orderingBuffer.TryDequeueNext(out _, out _);
                if (parked.StashedTimestamp != 0)
                    SharedMeta.Server.Core.Telemetry.MetricEvents.RpcOrder.Drained(
                        System.Diagnostics.Stopwatch.GetElapsedTime(parked.StashedTimestamp, turn).TotalMilliseconds);
            }
        }

        // From the stall timer: no request is waiting for these ops, so they go out as a packet.
        private async Task RunUnansweredRequestAsync()
        {
            var ops = new List<SessionOp>();
            if (await RunTurnAsync(next: null, ops) is { } lost) await EndLostSessionAsync(lost, ops);
            else await SendPacketAsync(ops);
        }

        // Set while a request runs, acted on when the turn ends. Goes with the session.
        private string? _lostReason;

        /// <summary>
        /// An entity changed and this session cannot tell the client what happened there: the answer of
        /// a call was lost, on the called entity or on one it reached, or the entity had forgotten the
        /// player. Copies replaced one by one would hide the change from game code that waits for a field
        /// or a method, so the session ends and the game starts over.
        /// </summary>
        private void LoseSession(string reason) => _lostReason ??= reason;

        /// <param name="ops">
        /// What ran before the loss. It goes out first: these answers are in order, and a call that was
        /// given up must not be sent again in the next session, which would end the same way.
        /// </param>
        private async Task EndLostSessionAsync(string reason, List<SessionOp> ops)
        {
            await SendPacketAsync(ops);
            await TerminateSessionAsync(MetaSessionEndReason.Lost, reason);
        }

        /// <summary>
        /// Runs one request in its ordering turn and appends its ops. A refusal, a missing
        /// subscription or a failed entity call become an error op for that request — the others
        /// batched with it still run. Returns false, with no op for the request, when an idempotent
        /// call got no answer and has to run again.
        /// </summary>
        private async Task<bool> RunOneRequestAsync(SessionRequest request, List<SessionOp> ops)
        {
            var (requestId, entityId, stateTypeName, call, error, _) = request;
            // A resume can move the order past the call that was waiting.
            if (_unanswered.RequestId != requestId) _unanswered = default;
            var ranBefore = _unanswered.RequestId != 0;

            EntitySubscription subscription = default;
            if (error == null && call == null) error = "Request carries no call.";
            if (error == null && !_entities.TryGetSubscription(entityId, stateTypeName, out subscription))
            {
                // The entity revoked it between two runs of this call; the client subscribes again.
                if (ranBefore && !UnansweredTimeoutPassed) return false;
                error = $"Not subscribed to entity {entityId}";
                await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call!, $"No answer from {entityId}");
            }

            if (error == null)
            {
                try
                {
                    using (StartCallHop(call!, entityId, requestId, _currentSessionId))
                    {
                        var entry = _serverSignature?.GetMethodEntry(call!.MethodId);
                        _logger.SendToEntity(_playerId, entityId, requestId, entry?.ServiceName ?? "?", entry?.Alias ?? "?");
                        await ExecuteCallAsync(subscription, requestId, call!, ops);
                    }
                    _unanswered = default;
                    return true;
                }
                catch (Exception ex)
                {
                    // Not part of the failure, and nobody sends them again.
                    TakeQueuedBroadcasts(ops);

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
            ops.Add(ErrorOp(entityId, stateTypeName, requestId, error));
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
        /// Runs one call at its entity and appends the broadcasts that came in meanwhile and the answer,
        /// unless the answer has to wait for earlier changes of the entity.
        /// </summary>
        private async Task ExecuteCallAsync(EntitySubscription subscription, long requestId, RpcCall call, List<SessionOp> ops)
        {
            var (entityId, stateTypeName, grain, _, _) = subscription;
            var result = await grain.HandleCallAsync(call);
            _logger.RpcReturned(_playerId, entityId, result.EntitySequenceNumber,
                _entities.KnownSequence(entityId, stateTypeName), _rpcBroadcastQueue.Count, result.HasError);
            TakeQueuedBroadcasts(ops);

            // Nothing ran and no entity sequence was consumed: the answer goes out at once, with
            // no sequence comparison that could defer it or mistake it for a lost subscription.
            if (result.AlreadyApplied)
            {
                ops.Add(AlreadyAppliedOp(entityId, stateTypeName, requestId));
                // Applied by a run that could not tell its number.
                await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call, $"An answer from {entityId} was lost");
                return;
            }

            if (call.IsCrossOptimistic)
            {
                TakeCrossCalls(result.CrossEntityCalls, ops);
                await OnSequencesMissingAsync(result.MissingTargetSequences, entityId, stateTypeName, call,
                    $"An answer to {entityId} from an entity it called was lost");
            }

            if (result.CallerNotSubscribed && !await TryRepairLostSubscriptionAsync(subscription, result.EntitySequenceNumber))
            {
                // The client missed operations the entity never sent it, so this call's result
                // can't be applied on top of its view — a Server-mode replay would run against
                // stale state. Deferring would park it on a gap nothing fills.
                LoseSession($"{entityId} had lost the player's subscription");
                // An idempotent call is sent again in the next session and answered from its mark.
                if (!IsIdempotentCall(call))
                    ops.Add(ErrorOp(entityId, stateTypeName, requestId,
                        $"Subscription to entity {entityId} was lost on the server. The call was applied; " +
                        "a new session gets the entity's state."));
                return;
            }

            if (_entities.TakeAnswer(entityId, stateTypeName, new HeldAnswer(requestId, call, result), ops)) return;

            _logger.DeferredPath(_playerId, requestId, result.EntitySequenceNumber,
                _entities.KnownSequence(entityId, stateTypeName), ops.Count);
            // A run that failed takes a number as well, and only its answer, now lost, carried it.
            await OnSequencesMissingAsync(_unanswered.Missing, entityId, stateTypeName, call, $"An answer from {entityId} was lost");
        }

        // Queries and calls of an entity to itself take no number.
        private void TakeCrossCalls(List<CrossEntityOperationInfo>? calls, List<SessionOp> ops)
        {
            if (calls == null) return;
            foreach (var call in calls)
                if (call.EntitySequenceNumber > 0)
                    _entities.TakeCrossCall(call.EntityId, ResolveCrossCallStateType(call.EntityId, call.MethodId), call.EntitySequenceNumber, ops);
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
            foreach (var subscription in _entities.Subscriptions.ToList())
                await NotifySubscriptionLostAsync(subscription.EntityId, subscription.StateTypeName);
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

        // The client resolves the request as failed and does not read OpBytes.
        private SessionOp ErrorOp(string entityId, string stateTypeName, long requestId, string error) => new()
        {
            EntityId = entityId,
            RequestId = requestId,
            Error = error,
            OpBytes = ReadOnlyMemory<byte>.Empty,
            StateTypeId = StateTypeIdOf(stateTypeName),
        };

        /// <summary>
        /// The entity reported that it no longer broadcasts to us — its subscriber record was lost
        /// across a reactivation. When nothing was missed (this call is the next op after what we
        /// hold) re-registering at the call's sequence is enough and the client never notices.
        /// Returns false when the client has missed operations and must reload the entity.
        /// </summary>
        private async Task<bool> TryRepairLostSubscriptionAsync(EntitySubscription subscription, long callSequence)
        {
            if (_entities.KnownSequence(subscription.EntityId, subscription.StateTypeName) < callSequence - 1)
                return false;

            var verdict = await subscription.Grain.ReclaimSubscriptionAsync(
                _playerId, this.AsReference<ISessionManagerReference>(), callSequence,
                subscription.ClientVersion, subscription.ClientSignatureHash, _clientInstanceId);
            _logger.LogWarning(
                "[SessionManager:{Player}] Entity {EntityId} had lost this subscription; reclaim verdict {Status}",
                _playerId, subscription.EntityId, verdict.Status);
            // Refreshed: another write landed between the call and the reclaim, so ops were missed
            // after all. Failed: the subscription can't be re-established. The client reloads.
            return verdict.Status == SubscriptionStatus.Continued;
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
                await TerminateSessionAsync(MetaSessionEndReason.Stall,
                    $"RPC ordering stall exceeded {elapsed.TotalSeconds:F0}s (oldestMissing={_orderingBuffer.NextExpectedRequestId}, stashed={_orderingBuffer.Count})");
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

        private async Task TerminateSessionAsync(MetaSessionEndReason code, string reason)
        {
            try
            {
                await _observerManager.Notify(o => o.OnSessionTerminated(code, reason));
            }
            catch { /* best effort */ }

            await CloseSessionAsync();
            _logger.LogWarning("[Session] Session terminated for player {Player}: {Reason}", _playerId, reason);
        }

        #endregion

        #region Broadcasts and Packets

        public async Task ReceiveBroadcastAsync(string entityId, string stateTypeName, EntityBroadcast broadcast, long entitySequenceNumber)
        {
            // From an entity the player has left, or had open in an ended session, that has not heard of
            // it. Kept, it would reach the client of the next session.
            if (!_entities.IsFollowed(entityId, stateTypeName)) return;

            if (_inActiveRpc)
            {
                _rpcBroadcastQueue.Add(new QueuedBroadcast(entityId, stateTypeName, entitySequenceNumber, broadcast));
                _logger.BroadcastQueuedForRpc(_playerId, entitySequenceNumber);
                return;
            }

            var due = new List<SessionOp>(1);
            var expected = _entities.KnownSequence(entityId, stateTypeName) + 1;
            switch (_entities.TakeBroadcast(entityId, stateTypeName, broadcast, entitySequenceNumber, due))
            {
                case BroadcastPlace.Next: _logger.BufferBroadcast(_playerId, entityId); break;
                case BroadcastPlace.Ahead: _logger.BroadcastOutOfOrder(entityId, entitySequenceNumber, expected); break;
                case BroadcastPlace.Repeated: _logger.BroadcastDuplicate(_playerId, entitySequenceNumber, expected); break;
            }
            await SendPacketAsync(due);
        }

        private void TakeQueuedBroadcasts(List<SessionOp> ops)
        {
            foreach (var queued in _rpcBroadcastQueue)
                _entities.TakeBroadcast(queued.EntityId, queued.StateTypeName, queued.Broadcast, queued.EntitySequenceNumber, ops);
            _rpcBroadcastQueue.Clear();
        }

        /// <summary>Sends the ops to the client as one packet. Takes the list over.</summary>
        private async Task SendPacketAsync(List<SessionOp> ops)
        {
            if (ops.Count == 0) return;
            var packet = PackPacket(ops);
            _logger.FlushBatch(_playerId, packet.SequenceNumber, ops.Count);
            _packetToSend = packet;
            try
            {
                await _observerManager.Notify(_sendPacket);
            }
            finally
            {
                _packetToSend = null;
            }
        }

        /// <summary>Numbers the packet and keeps it until the client acknowledges it. Takes the list over.</summary>
        private SessionResponse PackPacket(List<SessionOp> ops)
        {
            SortByEntityStable(ops);
            var packet = new SessionResponse
            {
                SequenceNumber = ++_sequenceNumber,
                Operations = ops,
                ServerTimeTicks = DateTime.UtcNow.Ticks,
            };
            _sent.Add(packet);
            if (_sent.DropExcess() is > 0 and var dropped) _logger.PacketsCleanedByCount(dropped);
            return packet;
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

        private void DropAcknowledgedPackets(long sequence)
        {
            if (_sent.DropAcknowledged(sequence) is > 0 and var dropped) _logger.PacketsCleanedBySeq(dropped, sequence);
        }

        public Task AcknowledgeSequenceAsync(Guid sessionId, long sequenceNumber)
        {
            if (!RejectStale(sessionId, nameof(AcknowledgeSequenceAsync))) DropAcknowledgedPackets(sequenceNumber);
            return Task.CompletedTask;
        }

        // Server state-type id for the wire; the client translates it to its own.
        private ushort StateTypeIdOf(string stateTypeName)
            => _serverSignature?.StateTypeIdOrUnknown(stateTypeName) ?? ClientSignatureAnnotated.UnknownClientStateTypeId;

        #endregion

        #region Entity Notifications

        public async Task NotifyEntityDeactivatingAsync(string entityId, string stateTypeName)
        {
            if (!await ForgetEntityAsync(entityId, stateTypeName)) return;
            _logger.EntityDeactivated(entityId);
            await _observerManager.Notify(o => o.OnEntityDeactivating(entityId));
        }

        public async Task NotifySubscriptionRevokedAsync(string entityId, string stateTypeName)
        {
            if (!await ForgetEntityAsync(entityId, stateTypeName)) return;
            _logger.LogInformation(
                "[SessionManager:{Player}] Entity {EntityId} revoked this subscription; the client re-subscribes",
                _playerId, entityId);

            // Unsequenced: a broadcast still queued from before the revoke carries an entity
            // sequence inside the client's new snapshot and is skipped there.
            await NotifySubscriptionLostAsync(entityId, stateTypeName);
        }

        /// <summary>
        /// The entity dropped the player. Answers that waited for changes before them cannot be applied to
        /// the client's copy, which will never get those. Their calls ran, though, and the client waits.
        /// </summary>
        private async Task<bool> ForgetEntityAsync(string entityId, string stateTypeName)
        {
            if (!_entities.Remove(entityId, stateTypeName, out _, out var unanswered)) return false;
            var ops = new List<SessionOp>(unanswered.Count);
            foreach (var (requestId, call, result) in unanswered)
                ops.Add(result.Error == null && IsIdempotentCall(call)
                    ? AlreadyAppliedOp(entityId, stateTypeName, requestId)
                    : ErrorOp(entityId, stateTypeName, requestId, result.Error
                        ?? $"Subscription to entity {entityId} was lost on the server. The call was applied, its result is not available."));
            await SendPacketAsync(ops);
            return true;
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

        #region Helpers

        public Task<Guid> GetCurrentSessionIdAsync() => Task.FromResult(_currentSessionId);

        private IEntityGrainBase? GetEntityGrain(string entityId, string stateTypeName)
            => _entityGrainResolver.GetEntityGrain(GrainFactory, stateTypeName, entityId);

        private Task CleanupExpiredObservers()
        {
            _observerManager.ClearExpired();
            return Task.CompletedTask;
        }

        #endregion
    }
}
