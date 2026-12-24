using SharedMeta.Core.Transport;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Debug.InProcess
{
    /// <summary>
    /// In-process server for testing without network transport.
    /// Manages connections and routes messages to IMetaConnectionHandler.
    /// </summary>
    public class InProcessServer
    {
        private readonly IMetaConnectionHandlerFactory _handlerFactory;
        private readonly IConfigDownloadUrlResolver? _configUrlResolver;
        private readonly IConfigVersionResolutionSource? _configVersionSource;
        private readonly Dictionary<string, InProcessConnectionState> _connections = new();
        private readonly object _lock = new();

        /// <summary>
        /// Settings for failure simulation.
        /// </summary>
        public FailureSimulationSettings FailureSettings { get; } = new();

        public InProcessServer(IMetaConnectionHandlerFactory handlerFactory, IConfigDownloadUrlResolver? configUrlResolver = null, IConfigVersionResolutionSource? configVersionSource = null)
        {
            _handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
            _configUrlResolver = configUrlResolver;
            _configVersionSource = configVersionSource;
        }

        /// <summary>
        /// Create a new client connection to this server.
        /// </summary>
        public InProcessConnection CreateConnection()
        {
            var connectionId = Guid.NewGuid().ToString("N")[..8];
            var connection = new InProcessConnection(this, connectionId);
            return connection;
        }

        /// <summary>
        /// Internal: Called when client connects.
        /// </summary>
        internal void OnClientConnected(InProcessConnection connection, InProcessBroadcastSender broadcastSender)
        {
            lock (_lock)
            {
                var handler = _handlerFactory.Create(connection.ConnectionId, broadcastSender);
                _connections[connection.ConnectionId] = new InProcessConnectionState
                {
                    Connection = connection,
                    Handler = handler,
                    BroadcastSender = broadcastSender
                };
            }
        }

        /// <summary>
        /// Internal: Called when client disconnects.
        /// </summary>
        internal async Task OnClientDisconnectedAsync(string connectionId)
        {
            InProcessConnectionState? state;
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out state))
                    return;
                _connections.Remove(connectionId);
            }

            // Away from the caller's thread: a client's UI thread may be gone before the server is done.
            await Task.Run(async () =>
            {
                await state.Handler.OnDisconnectedAsync();
                state.Handler.Dispose();
            });
        }

        internal IMetaHub HubFor(string connectionId) => new Hub(this, connectionId);

        private IMetaConnectionHandler GetHandler(string connectionId)
        {
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var state))
                    throw new InvalidOperationException($"Connection {connectionId} not found");
                return state.Handler;
            }
        }

        /// <summary>
        /// Force disconnect a specific client (for testing).
        /// </summary>
        public async Task ForceDisconnectAsync(string connectionId)
        {
            InProcessConnectionState? state;
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out state))
                    return;
            }

            state.Connection.SimulateDisconnect();
            await OnClientDisconnectedAsync(connectionId);
        }

        /// <summary>
        /// Get all active connection IDs.
        /// </summary>
        public IReadOnlyList<string> GetActiveConnections()
        {
            lock (_lock)
            {
                return _connections.Keys.ToList();
            }
        }

        // Finds the handler for each call: a connection that connects again gets another one.
        private sealed class Hub(InProcessServer server, string connectionId) : IMetaHub
        {
            private IMetaConnectionHandler Handler => server.GetHandler(connectionId);

            public Task<SessionConnectResponse> SessionConnect(SessionConnectRequest request) => Handler.SessionConnectAsync(request);
            public Task<RegisterClientSignatureResponse> RegisterClientSignature(RegisterClientSignatureRequest request) => Handler.RegisterClientSignatureAsync(request);
            public Task<SubscribeResponse> Subscribe(SubscribeRequest request) => Handler.SubscribeAsync(request);
            public Task<UnsubscribeResponse> Unsubscribe(UnsubscribeRequest request) => Handler.UnsubscribeAsync(request);
            public Task<SessionResponse> RpcCall(RpcCallRequest request) => Handler.RpcCallAsync(request);
            public Task<QueryCallResponse> QueryCall(QueryCallRequest request) => Handler.QueryCallAsync(request);
            public Task SignalCall(SignalCallRequest request) => Handler.SignalCallAsync(request);
            public Task<AcknowledgeResponse> AcknowledgeSequence(AcknowledgeRequest request) => Handler.AcknowledgeSequenceAsync(request);
            public Task<DebugOptionsResponse> SetDebugOptions(DebugOptionsRequest request) => Handler.SetDebugOptionsAsync(request);
            public Task<DesyncReportResponse> SendDesyncReport(DesyncReportRequest request) => Handler.SendDesyncReportAsync(request);
            public Task GracefulDisconnect() => Handler.GracefulDisconnectAsync();

            public Task<ConfigDownloadUrlResponse> GetConfigDownloadUrl(ConfigDownloadUrlRequest request)
                => Task.FromResult(server._configUrlResolver.Answer(request));

            public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersion(ResolveStatelessConfigVersionRequest request)
                => Task.FromResult(server._configVersionSource.Answer(request));
        }

        private class InProcessConnectionState
        {
            public required InProcessConnection Connection { get; init; }
            public required IMetaConnectionHandler Handler { get; init; }
            public required InProcessBroadcastSender BroadcastSender { get; init; }
        }
    }

    /// <summary>
    /// Settings for simulating network failures.
    /// </summary>
    public class FailureSimulationSettings
    {
        /// <summary>
        /// Probability (0-1) that a broadcast will be "lost".
        /// </summary>
        public double BroadcastLossProbability { get; set; }

        /// <summary>
        /// Probability (0-1) that the connection will be "dropped" on each operation.
        /// </summary>
        public double DisconnectProbability { get; set; }

        /// <summary>
        /// Random generator for failure simulation.
        /// </summary>
        public Random Random { get; set; } = new();

        /// <summary>
        /// Check if a broadcast should be dropped.
        /// </summary>
        public bool ShouldDropBroadcast()
        {
            return BroadcastLossProbability > 0 && Random.NextDouble() < BroadcastLossProbability;
        }

        /// <summary>
        /// Check if the connection should be dropped.
        /// </summary>
        public bool ShouldDisconnect()
        {
            return DisconnectProbability > 0 && Random.NextDouble() < DisconnectProbability;
        }
    }
}
