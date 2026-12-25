using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Transport
{
    /// <summary>
    /// Interface for sending broadcasts back to the transport layer.
    /// Transport-agnostic - works with SignalR, WebSocket, or any other transport.
    /// </summary>
    public interface IBroadcastSender
    {
        /// <summary>
        /// Send a response/broadcast to the client.
        /// Uses unified SessionResponse for both direct responses and broadcasts.
        /// Both carry the next sequence number of the session.
        /// </summary>
        void SendBroadcast(SessionResponse message);

        /// <summary>
        /// Send a message about the session itself (stall, permission change) on the transport's
        /// notice channel, apart from broadcasts.
        /// </summary>
        void SendNotice(SessionNotice notice);

        /// <summary>
        /// Notify client that session was terminated.
        /// </summary>
        void SendSessionTerminated(string reason);

        /// <summary>
        /// Notify client that an entity is deactivating.
        /// </summary>
        void SendEntityDeactivating(string entityId);

        /// <summary>
        /// Notify client that no session is bound to its connection any more: the server lost it,
        /// ended it, or the connection reached a server that never had it. The client runs
        /// <c>SessionConnect</c> with the saved <c>SessionId</c> + <c>LastAcknowledgedSequence</c>,
        /// and the answer tells whether the session goes on. A transport without a message of its own
        /// for this sends <see cref="SendSessionTerminated"/>, which the client answers the same way
        /// unless the reason starts with "Session superseded".
        /// </summary>
        void SendRequireSessionReconnect(string reason) => SendSessionTerminated(reason);

        /// <summary>
        /// Clear all queued data (broadcasts, termination, deactivations).
        /// Called when a new session is established on the same connection,
        /// to prevent stale data from the old session being delivered.
        /// </summary>
        void Reset() { }
    }

    /// <summary>
    /// Handler for meta operations on a single connection.
    /// Transport-agnostic - doesn't know about SignalR, WebSocket, etc.
    /// Knows about ISessionManager and Orleans grains.
    /// </summary>
    public interface IMetaConnectionHandler : IDisposable
    {
        /// <summary>
        /// Player ID for this connection (set after SessionConnect).
        /// </summary>
        string? PlayerId { get; }

        /// <summary>
        /// Session ID for this connection.
        /// </summary>
        Guid SessionId { get; }

        /// <summary>
        /// Whether session is connected.
        /// </summary>
        bool IsSessionConnected { get; }

        /// <summary>
        /// Connect to a session.
        /// </summary>
        Task<SessionConnectResponse> SessionConnectAsync(SessionConnectRequest request);

        /// <summary>
        /// Phase-2 of compatibility negotiation: accept the client's full
        /// <see cref="MetaClientSignature"/> and return the computed
        /// <see cref="ClientSignatureAnnotated"/>. Default impl returns success with null
        /// annotation so transport adapters that haven't adopted the new handshake remain
        /// compilable.
        /// </summary>
        Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(RegisterClientSignatureRequest request)
            => Task.FromResult(new RegisterClientSignatureResponse { Success = true });

        /// <summary>
        /// Subscribe to an entity.
        /// </summary>
        Task<SubscribeResponse> SubscribeAsync(SubscribeRequest request);

        /// <summary>
        /// Unsubscribe from an entity.
        /// </summary>
        Task<UnsubscribeResponse> UnsubscribeAsync(UnsubscribeRequest request);

        /// <summary>
        /// Execute an RPC call.
        /// Returns unified SessionResponse with result and sequence numbers.
        /// </summary>
        Task<SessionResponse> RpcCallAsync(RpcCallRequest request);

        /// <summary>
        /// Execute a query call on an entity without subscribing.
        /// Bypasses SessionManager — calls EntityGrain directly.
        /// </summary>
        Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request);

        /// <summary>
        /// Fire a signal call — one-way, void return, fire-and-forget. Completes as soon as the
        /// call is handed off to the target entity grain (Orleans <c>[OneWay]</c> invocation).
        /// Bypasses SessionManager — calls EntityGrain directly, same as query.
        /// Server-side errors are logged, not propagated.
        /// Default throws so transport-layer handlers must explicitly opt in.
        /// </summary>
        Task SignalCallAsync(SignalCallRequest request)
            => throw new System.NotSupportedException(
                "This handler does not support signal calls.");

        /// <summary>
        /// Acknowledge received broadcasts up to a sequence number.
        /// </summary>
        Task<AcknowledgeResponse> AcknowledgeSequenceAsync(AcknowledgeRequest request);

        /// <summary>
        /// Client explicitly leaves — full cleanup, session cannot be resumed.
        /// </summary>
        Task GracefulDisconnectAsync();

        /// <summary>
        /// Set debug options for this session (deep desync, etc.).
        /// Returns false if debug API is disabled on server.
        /// </summary>
        Task<DebugOptionsResponse> SetDebugOptionsAsync(DebugOptionsRequest request);

        /// <summary>
        /// Receive a desync report from the client. Server diffs against cached server patch
        /// and stores the report in DesyncReportGrain. Requires DesyncReportingEnabled.
        /// </summary>
        Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request);

        /// <summary>
        /// Called when the transport connection is closed (timeout, network loss). The session waits
        /// for the client to come back.
        /// </summary>
        Task OnDisconnectedAsync();

        /// <summary>
        /// As <see cref="OnDisconnectedAsync()"/>, from a transport that knows why it closed the
        /// connection. The cause goes to the metrics and session observers, unless the session had
        /// ended for another one before.
        /// </summary>
        Task OnDisconnectedAsync(SharedMeta.Core.Diagnostics.MetaSessionEndReason reason) => OnDisconnectedAsync();
    }

    /// <summary>
    /// Factory for creating connection handlers.
    /// </summary>
    public interface IMetaConnectionHandlerFactory
    {
        /// <summary>
        /// Create a new handler for a connection.
        /// </summary>
        /// <param name="connectionId">Transport connection ID</param>
        /// <param name="broadcastSender">Interface for sending broadcasts back to transport</param>
        IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender);
    }
}
