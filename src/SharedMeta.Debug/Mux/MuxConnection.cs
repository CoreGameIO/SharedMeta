using System;
using System.Threading.Tasks;
using SharedMeta.Core.Transport;

namespace SharedMeta.Debug.Mux
{
    /// <summary>
    /// Logical <see cref="IConnection"/> riding on a shared <see cref="MuxChannel"/>.
    /// One MuxConnection per simulated player; many of them share the same SignalR
    /// socket. Every call forwards to the channel's hub proxy with this connection's
    /// <c>SessionTag</c>; receive events are raised by the channel after it routes
    /// inbound tag-keyed messages back to us.
    /// <para>
    /// <see cref="ConnectAsync"/> / <see cref="DisconnectAsync"/> are no-ops at the
    /// physical-channel level — the channel is started/stopped by the test runner.
    /// The "graceful disconnect" path still informs the server-side
    /// <see cref="MuxHub"/> so it can tear down the per-tag handler explicitly.
    /// </para>
    /// </summary>
    public sealed class MuxConnection : MetaHubConnection
    {
        private readonly MuxChannel _channel;
        private readonly IMuxMetaHub _hub;
        private readonly TaggedHub _taggedHub;
        private readonly int _sessionTag;
        private readonly string _connectionId;
        private bool _disposed;

        public int SessionTag => _sessionTag;
        public override string ConnectionId => _connectionId;
        public override bool IsConnected => _channel.IsConnected && !_disposed;

        internal MuxConnection(MuxChannel channel, IMuxMetaHub hub, int sessionTag, string physicalConnectionId)
        {
            _channel = channel;
            _hub = hub;
            _taggedHub = new TaggedHub(channel, hub, sessionTag);
            _sessionTag = sessionTag;
            // Composite id mirrors server-side handler key — useful in logs and avoids two
            // tags on the same socket collapsing onto the same connection identifier.
            _connectionId = $"{physicalConnectionId}#{sessionTag}";
        }

        protected override IMetaHub RequireHub()
            => IsConnected ? _taggedHub : throw new InvalidOperationException("Not connected");

        public override Task ConnectAsync() => Task.CompletedTask;

        // The channel stays open for the other players.
        public override Task DisconnectAsync() => GracefulDisconnectAsync();

        public override Task GracefulDisconnectAsync()
            => IsConnected ? _hub.GracefulDisconnect(_sessionTag) : Task.CompletedTask;

        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _channel.RemoveConnection(_sessionTag);
        }

        // For the channel, which receives for all its connections.
        internal new void RaiseBatch(SessionResponse message) => base.RaiseBatch(message);
        internal new void RaiseNotice(SessionNotice notice) => base.RaiseNotice(notice);
        internal new void RaiseSessionTerminated(string reason) => base.RaiseSessionTerminated(reason);
        internal new void RaiseDisconnected(TransportDisconnectReason reason) => base.RaiseDisconnected(reason);
        internal new void RaiseReconnecting() => base.RaiseReconnecting();
        internal new void RaiseReconnected() => base.RaiseReconnected();

        /// <summary>The methods of the shared hub, for one session.</summary>
        private sealed class TaggedHub(MuxChannel channel, IMuxMetaHub hub, int tag) : IMetaHub
        {
            public Task<SessionConnectResponse> SessionConnect(SessionConnectRequest request) => hub.SessionConnect(tag, request);
            public Task<RegisterClientSignatureResponse> RegisterClientSignature(RegisterClientSignatureRequest request) => hub.RegisterClientSignature(tag, request);
            public Task<SubscribeResponse> Subscribe(SubscribeRequest request) => hub.Subscribe(tag, request);
            public Task<UnsubscribeResponse> Unsubscribe(UnsubscribeRequest request) => hub.Unsubscribe(tag, request);
            public Task<SessionResponse> RpcCall(RpcCallRequest request)
                => channel.BatchingEnabled ? channel.SubmitBatchedRpcCall(tag, request) : hub.RpcCall(tag, request);
            public Task<QueryCallResponse> QueryCall(QueryCallRequest request) => hub.QueryCall(tag, request);
            public Task SignalCall(SignalCallRequest request) => hub.SignalCall(tag, request);
            public Task<AcknowledgeResponse> AcknowledgeSequence(AcknowledgeRequest request) => hub.AcknowledgeSequence(tag, request);
            public Task<ConfigDownloadUrlResponse> GetConfigDownloadUrl(ConfigDownloadUrlRequest request) => hub.GetConfigDownloadUrl(tag, request);
            public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersion(ResolveStatelessConfigVersionRequest request) => hub.ResolveStatelessConfigVersion(tag, request);
            public Task GracefulDisconnect() => hub.GracefulDisconnect(tag);

            // Debug-time features are not for a load test; a test that needs them uses the regular hub.
            public Task<DebugOptionsResponse> SetDebugOptions(DebugOptionsRequest request) => Task.FromResult(new DebugOptionsResponse { Success = false });
            public Task<DesyncReportResponse> SendDesyncReport(DesyncReportRequest request) => Task.FromResult(new DesyncReportResponse { Status = "disabled" });
        }
    }
}
