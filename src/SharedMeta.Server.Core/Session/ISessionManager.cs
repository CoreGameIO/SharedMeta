using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// Session manager grain interface.
    /// One instance per player, manages all their sessions and entity subscriptions.
    /// </summary>
    public interface ISessionManager : IGrainWithStringKey
    {
        /// <summary>
        /// Connect to the session manager.
        /// <para>
        /// 0.24.0+ Explicit mode:
        /// <list type="bullet">
        ///   <item><see cref="SessionConnectMode.StartNew"/> — always create a fresh session.
        ///     Supersedes any current session (clears observers, unsubscribes from entities,
        ///     resets sequence numbers). <paramref name="sessionId"/> is the new id to assign
        ///     (handler allocates via <c>Guid.NewGuid()</c>). <c>IsNewSession=true</c>.</item>
        ///   <item><see cref="SessionConnectMode.Resume"/> — re-bind to an existing session.
        ///     If <paramref name="sessionId"/> matches the current one, replays missed packets
        ///     and returns <c>IsNewSession=false</c>. Otherwise returns
        ///     <c>Success=false</c> with
        ///     <see cref="SessionConnectionResult.FailureReason"/> =
        ///     <see cref="SessionConnectFailureReason.SessionUnknown"/> — the client decides
        ///     whether to retry with StartNew.</item>
        /// </list>
        /// </para>
        /// </summary>
        /// <param name="sessionId">The client's session ID (Resume) or the allocated new id (StartNew).</param>
        /// <param name="lastAcknowledgedSequence">The last sequence number the client received.</param>
        /// <param name="mode">0.24.0+ Connect intent.</param>
        /// <param name="lastCompletedRequestId">0.24.0+ The highest RequestId the client has fully completed (response delivered + resolved).
        /// Used on Resume to advance the server's RPC ordering baseline past any responses the server lost (eviction/crash before persistence flush)
        /// but the client did receive — prevents the next-new RequestId from being misclassified as OutOfOrder and stashed forever.</param>
        /// <param name="claimedSubscriptions">0.24.0+ Client-owned subscription list to reclaim on Resume.
        /// Each claim names an entity (id + state type) and the client's last-known entity sequence number;
        /// the grain calls <c>EntityGrain.ReclaimSubscriptionAsync</c> per claim to verify (Continued / Refreshed / Failed).
        /// Null/empty for StartNew or for first-ever connect. If any single claim returns Failed,
        /// the whole Resume aborts with <c>SubscriptionReclaimFailed</c>.</param>
        /// <param name="clientVersion">0.24.0+ Forwarded to <c>ReclaimSubscriptionAsync</c> so the entity grain
        /// can drive per-client config branch resolution + force-patch refcount setup on the Refreshed path.</param>
        /// <param name="clientSignatureHash">0.24.0+ Forwarded to <c>ReclaimSubscriptionAsync</c> for signature-aware
        /// reclaim. Mismatch with the entity grain's stored hash triggers Refreshed (force-patch refs recompute).</param>
        /// <param name="observer">Attached on success in the same turn that computes the missed
        /// packets, so no broadcast falls between the response and a separate SetObserver.</param>
        /// <param name="clientInstanceId">The connecting client process (idempotent calls). Kept for
        /// the session and forwarded to entity subscribe / reclaim so their snapshots report the
        /// highest idempotent call of this process they contain.</param>
        /// <returns>Connection result with missed packets, subscription verdicts, new id, or structured failure.</returns>
        Task<SessionConnectionResult> ConnectAsync(
            Guid sessionId,
            long lastAcknowledgedSequence,
            SessionConnectMode mode,
            long lastCompletedRequestId,
            IReadOnlyList<SubscriptionClaim>? claimedSubscriptions,
            string? clientVersion,
            ulong clientSignatureHash,
            ISessionObserver? observer = null,
            Guid clientInstanceId = default);

        /// <summary>
        /// Set the observer for receiving notifications.
        /// Called after successful ConnectAsync.
        /// </summary>
        /// <param name="sessionId">Caller's session — ignored unless it is the current one.</param>
        /// <param name="observer">The observer (Hub connection).</param>
        Task SetObserverAsync(Guid sessionId, ISessionObserver observer);

        /// <summary>
        /// Clear the observer when disconnecting. Ignored unless <paramref name="sessionId"/> is the current session.
        /// </summary>
        Task ClearObserverAsync(Guid sessionId);

        /// <summary>
        /// Graceful disconnect: client explicitly leaves.
        /// Full cleanup — clear observer, unsubscribe from all entities, reset session.
        /// Client cannot resume this session.
        /// <para>
        /// 0.24.0+ The caller supplies <paramref name="sessionId"/> so the grain can guard
        /// against stale graceful-disconnect messages from a superseded handler (typical
        /// cause: old SignalR connection's tear-down arrives at the grain after a fresh
        /// session has been established on a new connection). Mismatched sessionId →
        /// the grain logs and skips cleanup, leaving the current session intact.
        /// <see cref="Guid.Empty"/> never matches.
        /// </para>
        /// </summary>
        Task GracefulDisconnectAsync(Guid sessionId);

        /// <summary>
        /// Transport disconnected (timeout/network loss): unsubscribes from entity grains but
        /// keeps the session alive so the client can resume with the same sessionId. Ignored
        /// unless <paramref name="sessionId"/> is the current session — a superseded connection
        /// closing late must not tear down the session that replaced it.
        /// </summary>
        /// <param name="sessionId">Caller's session.</param>
        /// <param name="observer">The observer the closed connection passed to <see cref="ConnectAsync"/>.
        /// When the session has been resumed with another one since, only this observer is removed.</param>
        Task OnTransportDisconnectedAsync(Guid sessionId, ISessionObserver? observer = null);

        /// <summary>
        /// Subscribe to an entity.
        /// Returns current state and registers for broadcasts.
        /// </summary>
        /// <param name="sessionId">Caller's session — refused unless it is the current one.</param>
        /// <param name="entityId">The entity to subscribe to.</param>
        /// <param name="stateTypeName">The state type name for auto-creation.</param>
        /// <param name="clientVersion">Caller's app version for per-client config resolution.</param>
        /// <param name="clientSignatureHash">Negotiated signature hash. EntityGrain resolves
        ///     <see cref="ClientSignatureAnnotated"/> locally via <c>IClientSignatureRegistry</c>.
        ///     0 = no negotiation (no force-patch contributions).</param>
        /// <returns>Subscription result with current state.</returns>
        Task<EntitySubscriptionResult> SubscribeToEntityAsync(Guid sessionId, string entityId, string stateTypeName, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default);

        /// <summary>
        /// Unsubscribe from an entity. Ignored unless <paramref name="sessionId"/> is the current session.
        /// </summary>
        /// <param name="sessionId">Caller's session.</param>
        /// <param name="entityId">The entity to unsubscribe from.</param>
        /// <param name="stateTypeName">
        /// The state type name identifying which subscription to remove. entityId alone is not
        /// a unique key — the server addresses entities by (state type, entityId), so the same
        /// entityId can be shared by independent state types (e.g. Inventory/Profile/Wallet all
        /// keyed by playerId).
        /// </param>
        Task UnsubscribeFromEntityAsync(Guid sessionId, string entityId, string stateTypeName);

        /// <summary>
        /// Send a request to an entity.
        /// If requestId was already processed, returns cached response (idempotency).
        /// Returns SessionResponse with a list of SessionOp operations.
        /// Rejects calls where sessionId doesn't match the current session (superseded).
        /// </summary>
        /// <param name="entityId">The target entity.</param>
        /// <param name="stateTypeName">
        /// The state type name identifying which subscription to route the call through —
        /// entityId alone is not a unique key (see <see cref="UnsubscribeFromEntityAsync"/>).
        /// </param>
        /// <param name="requestId">Client-managed request ID for idempotency.</param>
        /// <param name="call">The RPC call.</param>
        /// <param name="lastAcknowledgedSequence">Piggybacked ack: highest sequence client has processed.</param>
        /// <param name="sessionId">Caller's session ID — rejected if it doesn't match the current session.</param>
        /// <returns>SessionResponse with result and sequence numbers.</returns>
        Task<SessionResponse> SendToEntityAsync(string entityId, string stateTypeName, long requestId, RpcCall call, long lastAcknowledgedSequence, Guid sessionId);

        /// <summary>
        /// Answers a request the transport handler refused before it reached the session
        /// (unknown method, rejected by the signature, unknown state type) with an error op, in
        /// its ordering turn. Requests run in RequestId order, so an id answered outside the
        /// session would leave a hole that holds every later call.
        /// </summary>
        Task<SessionResponse> RejectRequestAsync(Guid sessionId, long requestId, string entityId, string stateTypeName, string error, long lastAcknowledgedSequence);

        /// <summary>
        /// Execute a query call on an entity without subscribing.
        /// Resolves the entity grain and forwards the call. No subscription check,
        /// no sequence numbers, no broadcasts.
        /// </summary>
        Task<QueryCallResponse> QueryEntityAsync(string entityId, string serviceName, RpcCall call);

        /// <summary>
        /// Fire a signal call on an entity — fire-and-forget, void return.
        /// Resolves the entity grain and forwards the call via the grain's <c>[OneWay]</c>
        /// <c>HandleSignalAsync</c>. No subscription check, no sequence numbers, no broadcasts,
        /// no response. Server-side errors are logged, not propagated.
        /// </summary>
        Task SignalEntityAsync(string entityId, string serviceName, [Immutable]RpcCall call);

        /// <summary>
        /// Acknowledge that all packets up to and including this sequence have been received.
        /// Allows SessionManager to clean up stored packets. Ignored unless
        /// <paramref name="sessionId"/> is the current session: a late ack from an old session
        /// would drop packets the new one has not received.
        /// </summary>
        /// <param name="sessionId">Caller's session.</param>
        /// <param name="sequenceNumber">The highest received sequence number.</param>
        Task AcknowledgeSequenceAsync(Guid sessionId, long sequenceNumber);

        /// <summary>
        /// Get the current session ID.
        /// </summary>
        Task<Guid> GetCurrentSessionIdAsync();

        /// <summary>
        /// Push a changed permission set to this player's connected client, if any. No-op when
        /// nobody is observing — the next connect reads the set fresh, so nothing is lost.
        /// </summary>
        /// <remarks>
        /// Refreshes the client's gate and also the set the connection stamps on its calls, which is
        /// what <c>[RequirePermission]</c> checks. If the push is missed, a revoked permission still
        /// admits calls until the player connects again.
        /// </remarks>
        Task PushPermissionsAsync(SharedMeta.Core.PlayerPermissions permissions);
    }
}
