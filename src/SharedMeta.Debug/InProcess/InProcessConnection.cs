using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Debug.InProcess
{
    /// <summary>
    /// In-process client connection for testing.
    /// Implements IConnection to provide the same interface as SignalRConnection.
    ///
    /// InProcess does not provide wire-level FIFO between RPC-reply delivery and
    /// broadcast observer delivery — responses can arrive in any order. Ordering
    /// is reconstructed on the client side by ClientDispatcher / OrderedDispatcher
    /// via SessionResponse.SequenceNumber (see docs/ORDERING-GUARANTEES.md).
    /// </summary>
    public class InProcessConnection : MetaHubConnection
    {
        private readonly InProcessServer _server;
        private readonly string _connectionId;
        private readonly IMetaHub _hub;
        private InProcessBroadcastSender? _broadcastSender;
        private volatile bool _isConnected;

        public override string ConnectionId => _connectionId;
        public override bool IsConnected => _isConnected;

        internal InProcessConnection(InProcessServer server, string connectionId)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _connectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
            _hub = server.HubFor(connectionId);
        }

        protected override IMetaHub RequireHub()
        {
            if (_isConnected && _server.FailureSettings.ShouldDisconnect()) _ = DropAsync();
            return _isConnected ? _hub : throw new InvalidOperationException("Not connected");
        }

        public override Task ConnectAsync()
        {
            if (_isConnected)
                throw new InvalidOperationException("Already connected");

            _broadcastSender = new InProcessBroadcastSender(this, _server.FailureSettings);
            _server.OnClientConnected(this, _broadcastSender);
            _isConnected = true;

            MetaLog.Debug($"[InProcess] Connected: {_connectionId}");
            return Task.CompletedTask;
        }

        public override async Task GracefulDisconnectAsync()
        {
            if (!_isConnected) return;
            await _hub.GracefulDisconnect();
            MetaLog.Debug($"[InProcess] Graceful disconnect: {_connectionId}");
        }

        public override async Task DisconnectAsync()
        {
            if (!_isConnected)
                return;

            _isConnected = false;
            await _server.OnClientDisconnectedAsync(_connectionId);
            MetaLog.Debug($"[InProcess] Disconnected: {_connectionId}");
        }

        /// <summary>The server ends the session in the background: a UI thread waiting for it would wait for itself.</summary>
        public override void Dispose() => _ = CloseInBackgroundAsync();

        private async Task CloseInBackgroundAsync()
        {
            try { await DisconnectAsync(); }
            catch (Exception ex) { MetaLog.Debug($"[InProcess] Closing the connection failed (ok): {ex.Message}"); }
        }

        // The server may still be answering the connection this object was before it reconnected, and
        // what it sends there is not for the session opened since.
        private bool Receives(InProcessBroadcastSender sender) => _isConnected && ReferenceEquals(sender, _broadcastSender);

        internal void DeliverBroadcast(InProcessBroadcastSender sender, SessionResponse message)
        {
            if (Receives(sender)) RaiseBatch(message);
        }

        internal void DeliverNotice(InProcessBroadcastSender sender, SessionNotice notice)
        {
            if (Receives(sender)) RaiseNotice(notice);
        }

        internal void DeliverSessionTerminated(InProcessBroadcastSender sender, string reason)
        {
            if (Receives(sender)) RaiseSessionTerminated(reason);
        }

        /// <summary>
        /// The connection breaks: the server ends its side as well. The event comes after the server has
        /// let go of it, so a client that connects again right in the handler keeps the new one.
        /// </summary>
        internal Task DropAsync()
        {
            if (!_isConnected) return Task.CompletedTask;

            _isConnected = false;
            var ended = _server.OnClientDisconnectedAsync(_connectionId);
            RaiseDisconnected(TransportDisconnectReason.NetworkError);
            return ended;
        }

        internal void Drop(InProcessBroadcastSender sender)
        {
            if (Receives(sender)) _ = DropAsync();
        }
    }
}
