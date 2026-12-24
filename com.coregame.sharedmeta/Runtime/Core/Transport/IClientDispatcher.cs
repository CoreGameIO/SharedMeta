using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// Session connection result from server.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class SessionConnectResult
    {
        /// <summary>Whether connection was accepted.</summary>
        [Id(0), Key(0)] public bool Success { get; set; }

        /// <summary>Error message if connection failed.</summary>
        [Id(1), Key(1)] public string? Error { get; set; }

        /// <summary>The current session ID.</summary>
        [Id(2), Key(2)] public Guid SessionId { get; set; }

        /// <summary>Whether this is a new session (vs resuming).</summary>
        [Id(3), Key(3)] public bool IsNewSession { get; set; }

        /// <summary>Missed responses since last acknowledged sequence.</summary>
        [Id(4), Key(4)] public List<SessionResponse> MissedPackets { get; set; } = new();

        /// <summary>Current server UTC ticks for clock synchronization.</summary>
        [Id(5), Key(5)] public long ServerTimeTicks { get; set; }

        /// <summary>
        /// 0.24.0+ Per-claim subscription verdicts. Replaces the older server-driven
        /// <c>ResubscribedEntities</c> flow — client owns the subscription list and claims it
        /// on Resume via <c>SessionConnectRequest.ClaimedSubscriptions</c>.
        /// </summary>
        [Id(6), Key(6)] public List<SubscriptionResult>? Subscriptions { get; set; }

        /// <summary>
        /// 0.24.0+ Structured rejection reason when <see cref="Success"/> is false. See
        /// <see cref="SessionConnectFailureReason"/>. Drives client-side recovery routing:
        /// <see cref="SessionConnectFailureReason.SessionUnknown"/> fires
        /// <c>IMetaSessionRecoveryHandler.OnSessionLostAsync</c>.
        /// </summary>
        [Id(7), Key(7)] public SessionConnectFailureReason FailureReason { get; set; }

        /// <summary>
        /// Whether the server switched deep desync analysis on for this session. Decided entirely
        /// server-side (silo mode, plus this player's flag under PerPlayer) — the client does not
        /// get a vote, it only learns the verdict.
        /// </summary>
        [Id(8), Key(8)] public bool DeepDesyncActive { get; set; }
    }

    /// <summary>
    /// Connection status for UI feedback.
    /// </summary>
    public enum ConnectionStatus
    {
        /// <summary>Connected and session active.</summary>
        Connected,
        /// <summary>Transport lost, attempting to reconnect.</summary>
        Reconnecting,
        /// <summary>Transport reconnected, re-establishing session.</summary>
        Reconnected,
        /// <summary>Connection lost (not reconnecting).</summary>
        Disconnected,
        /// <summary>Reconnection failed after all retries.</summary>
        Failed,
        /// <summary>
        /// Transport reconnect retries were exhausted while offline queue mode is enabled;
        /// the client is sleeping and periodically probing for network recovery.
        /// </summary>
        WaitingForNetwork
    }

    /// <summary>
    /// Client-side dispatcher for multiplexing multiple entities over a single connection.
    /// Manages request/response correlation and broadcast routing.
    /// One dispatcher per player/client.
    /// </summary>
    public interface IClientDispatcher : IDisposable
    {
        /// <summary>
        /// Fired when connection status changes. Provides status and optional detail message.
        /// </summary>
        event Action<ConnectionStatus, string?>? OnConnectionStatusChanged;

        /// <summary>
        /// Fired when session is superseded by a new connection with the same player ID.
        /// The old client should clean up and optionally restart the session.
        /// </summary>
        event Action<string>? OnSessionSuperseded;
        /// <summary>
        /// The underlying connection.
        /// </summary>
        IConnection Connection { get; }

        /// <summary>
        /// Highest per-entity sequence the client has applied, claimed on the next Resume. Returns 0
        /// when no broadcast or Subscribe seed has been recorded yet.
        /// </summary>
        long GetLastKnownEntitySequence(string? entityId, string stateTypeName);

        /// <summary>
        /// Subscribe to an entity and receive initial state.
        /// Auto-creates the entity on server if it doesn't exist.
        /// </summary>
        /// <param name="entityId">Entity to subscribe to</param>
        /// <param name="stateTypeName">State type name for auto-creation</param>
        /// <returns>Connection response with initial state</returns>
        Task<ConnectResponse> SubscribeAsync(string entityId, string? stateTypeName = null);

        /// <summary>
        /// Unsubscribe from an entity. <paramref name="stateTypeName"/> must match the one passed to
        /// <see cref="SubscribeAsync"/> — other state types sharing the entityId stay subscribed.
        /// </summary>
        Task UnsubscribeAsync(string entityId, string stateTypeName);

        /// <summary>
        /// Send an RPC call to an entity and receive response.
        /// Returns the single RPC result operation. Broadcasts are separated
        /// and delivered internally via OnBroadcast handlers.
        /// </summary>
        /// <param name="entityId">Target entity</param>
        /// <param name="call">The RPC call</param>
        /// <param name="stateTypeName">State type name (required for Orleans routing)</param>
        /// <param name="flags">How the generated client issued the call: locally predicted, idempotent.</param>
        /// <returns>The RPC result operation</returns>
        Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName = null, SharedMeta.Core.Network.RpcCallFlags flags = SharedMeta.Core.Network.RpcCallFlags.None);

        /// <summary>
        /// Send a non-Optimistic RPC call with a cancellation token. If neither this call nor any
        /// subsequent call in the session's RequestId stream has begun transmission when
        /// <paramref name="cancellationToken"/> fires (the normal case while offline), the call is
        /// removed from the queue without sending to the server and the returned task is cancelled.
        /// Once this call or a later call has started transmission, cancellation is ignored so no
        /// RequestId gap is left in the server's ordering buffer. Ignored for Optimistic calls,
        /// whose bodies already executed locally.
        /// </summary>
        Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName, SharedMeta.Core.Network.RpcCallFlags flags, CancellationToken cancellationToken)
            => SendAsync(entityId, call, stateTypeName, flags);

        /// <summary>
        /// Send a call that already ran locally on several entities. <paramref name="crossCalls"/>:
        /// the cross-entity calls it made, see <see cref="SharedMeta.Core.Network.INetwork.CallCrossOptimisticVoidAsync"/>.
        /// </summary>
        Task<SessionOp> SendAsync(string entityId, RpcCall call, string? stateTypeName, SharedMeta.Core.Network.RpcCallFlags flags, IReadOnlyList<CrossEntityLocalResult> crossCalls)
            => SendAsync(entityId, call, stateTypeName, flags);

        /// <summary>
        /// The connected server reads <c>TraceParent</c> on call requests (announced at
        /// SessionConnect); the client then sends the current call id with every call.
        /// </summary>
        bool SupportsTraceContext => false;

        /// <summary>
        /// Register a handler for broadcasts from a specific entity.
        /// </summary>
        /// <param name="entityId">Entity to listen to</param>
        /// <param name="handler">Handler for broadcast operations</param>
        /// <param name="stateTypeName">
        /// Only ops of this state type reach the handler — state types sharing an entityId are
        /// separate grains. Null receives every op under the entityId.
        /// </param>
        /// <returns>Subscription that can be disposed to unsubscribe</returns>
        IDisposable OnBroadcast(string entityId, Action<SessionOp> handler, string? stateTypeName = null);

        /// <summary>
        /// Get missing broadcasts for gap recovery.
        /// </summary>
        /// <param name="entityId">Entity ID</param>
        /// <param name="fromSequence">Start sequence (exclusive)</param>
        /// <returns>List of missing broadcasts</returns>
        Task<List<RpcCall>?> GetMissingBroadcastsAsync(string entityId, long fromSequence);

        /// <summary>
        /// Check if subscribed to an entity.
        /// </summary>
        bool IsSubscribed(string entityId);

        /// <summary>
        /// Player ID for this session. Must be set before calling ConnectSessionAsync.
        /// </summary>
        string? PlayerId { get; set; }

        /// <summary>
        /// 0.22.0+: Client signature transmitted during <c>ConnectSessionAsync</c>. Set by the
        /// consumer (typically <c>MetaClient</c> startup wiring) to the generated
        /// <c>GameServiceDiscoveryBase.ClientSignature</c> so the server can negotiate
        /// per-build compatibility (rejected methods, force-ServerPatch). Null = opt-out;
        /// the handshake transmits <c>ClientSignatureHash = 0</c> and the server treats the
        /// session as fully compatible (legacy behaviour).
        /// </summary>
        MetaClientSignature? ClientSignature { get; set; }

        /// <summary>
        /// 0.24.0+ Annotated client signature returned by the server (verdict + id mapping).
        /// Set after <c>ConnectSessionAsync</c> (phase-1) or <c>RegisterClientSignatureAsync</c>
        /// (phase-2). Consumed by generated <c>*ApiClient</c> through
        /// <c>CapabilitiesGate.IsRejected(annotated, methodId)</c> — O(1) array index per call.
        /// Null until handshake resolves or when negotiation is disabled.
        /// </summary>
        ClientSignatureAnnotated? Annotated { get; }

        /// <summary>
        /// Deep desync analysis verdict for the current session. Resolved at SessionConnect, and
        /// updated by <see cref="ApplyDeepDesyncVerdict"/> when the server accepts a mid-session
        /// change. False until a session is connected, and false again after it drops.
        /// </summary>
        bool DeepDesyncActive { get; }

        /// <summary>
        /// Adopt a verdict the server has already applied to this session. Only ever called with
        /// the server's answer, never optimistically: a client that started tracking before the
        /// server did would build patch trees for calls the server never hashed.
        /// </summary>
        void ApplyDeepDesyncVerdict(bool active);

        /// <summary>
        /// Account-level permissions the server reported for this player, or null while unknown —
        /// no session yet, or a host with no entitlements store. Gated methods read it to refuse
        /// locally; the server checks the same thing again regardless.
        /// </summary>
        SharedMeta.Core.PlayerPermissions? Permissions { get; }

        /// <summary>Adopt a permission set the server pushed mid-session.</summary>
        void ApplyPermissions(SharedMeta.Core.PlayerPermissions? permissions);

        /// <summary>Raised when the server pushed a new permission set — refresh gated UI here.</summary>
        event System.Action<SharedMeta.Core.PlayerPermissions>? PermissionsChanged;

        /// <summary>
        /// True if session has been established with server.
        /// </summary>
        bool IsSessionConnected { get; }

        /// <summary>
        /// Current session ID.
        /// </summary>
        Guid SessionId { get; }

        /// <summary>
        /// Current client-side request ID counter.
        /// </summary>
        long CurrentRequestId { get; }

        /// <summary>
        /// Last acknowledged sequence number.
        /// </summary>
        long LastAcknowledgedSequence { get; }

        /// <summary>
        /// Connect/reconnect with session ID.
        /// If resuming an existing session, returns missed packets.
        /// </summary>
        /// <param name="sessionId">Session ID (Guid.NewGuid() for new session).</param>
        /// <param name="lastAcknowledgedSequence">Last sequence the client received (0 for new).</param>
        /// <param name="clientAppVersion">
        /// Optional client app version (e.g. <c>"1.4.3"</c>) — stamped on
        /// <see cref="SessionConnectRequest.ClientVersion"/> and used server-side as the
        /// default <c>CallerClientVersion</c> for every RPC and subscribe over this session.
        /// Cached by the dispatcher so auto-reconnect re-uses the same version.
        /// </param>
        /// <returns>Connection result with missed packets if resuming.</returns>
        Task<SessionConnectResult> ConnectSessionAsync(Guid sessionId, long lastAcknowledgedSequence, string? clientAppVersion = null, SessionConnectMode? mode = null);

        /// <summary>
        /// Acknowledge that all broadcasts up to this sequence have been processed.
        /// Allows server to clean up stored packets.
        /// </summary>
        /// <param name="sequenceNumber">Highest processed sequence number.</param>
        Task AcknowledgeSequenceAsync(long sequenceNumber);

        /// <summary>
        /// Whether the entity's last installed snapshot (subscribe, Refreshed verdict, re-subscribe)
        /// already contains the operation at <paramref name="entitySequenceNumber"/>. A reply that
        /// is contained must not be applied again by its caller.
        /// </summary>
        bool IsInSnapshot(string entityId, string stateTypeName, long entitySequenceNumber);

        /// <summary>
        /// When true, every response is applied as it arrives (on the transport's thread).
        /// When false (default), pure broadcasts are queued and applied by ProcessPendingBroadcasts();
        /// replies to this client's calls, with the broadcasts sequenced before them, are still
        /// delivered on arrival. Set to true for console apps/tests. Leave false for game engines.
        /// </summary>
        bool ImmediateMode { get; set; }

        /// <summary>
        /// Apply all queued responses. Call this once per frame from the game loop when
        /// ImmediateMode is false. Returns how many server responses this call applied.
        /// </summary>
        int ProcessPendingBroadcasts();

        /// <summary>
        /// Open a replay window on the calling flow. The first request sent from that flow binds
        /// to it; once its reply is delivered, nothing sequenced after the reply is applied until
        /// <see cref="ResumeBroadcasts"/> closes the window on the same flow. Used by generated
        /// Server / ServerPatch / ServerReplace calls, which replay their reply locally.
        /// </summary>
        void SuppressBroadcasts();

        /// <summary>
        /// Close the replay window opened by <see cref="SuppressBroadcasts"/> on this flow and
        /// continue delivery.
        /// </summary>
        void ResumeBroadcasts();
    }
}
