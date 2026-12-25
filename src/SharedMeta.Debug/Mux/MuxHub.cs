using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Debug.Mux
{
    /// <summary>
    /// Multiplexed SignalR hub for stress-testing. One physical hub connection (one
    /// WebSocket) carries many logical client sessions identified by <c>sessionTag</c>.
    /// Each tag has its own <see cref="IMetaConnectionHandler"/> stored in
    /// <see cref="HubCallerContext.Items"/>, so the rest of the server-side pipeline
    /// (sessions, grains, broadcasts, capability negotiation) works exactly the way
    /// it does for a regular per-connection <c>MetaHub</c> client.
    /// <para>
    /// Place this hub on a separate endpoint (e.g. <c>app.MapHub&lt;MuxHub&gt;("/meta-mux")</c>)
    /// alongside the normal <c>MetaHub</c> at <c>/meta</c>. Production traffic uses the
    /// normal hub; debug/load tests opt in to <c>/meta-mux</c>.
    /// </para>
    /// <para>
    /// Lifecycle: when the underlying SignalR connection drops, every per-tag handler
    /// is disposed in <see cref="OnDisconnectedAsync"/>. A single tag can leave via
    /// <see cref="GracefulDisconnect"/> without affecting siblings on the same channel.
    /// </para>
    /// </summary>
    public class MuxHub : Hub<IMuxMetaHubClient>, IMuxMetaHub
    {
        private const string SessionsKey = "MuxSessions";

        private readonly IMetaConnectionHandlerFactory _handlerFactory;
        private readonly IConfigDownloadUrlResolver? _configUrlResolver;
        private readonly MetaTransportOptions? _transportOptions;
        private readonly IConfigVersionResolutionSource? _configVersionSource;
        private readonly ILogger<MuxHub> _logger;

        public MuxHub(
            IMetaConnectionHandlerFactory handlerFactory,
            ILogger<MuxHub> logger,
            IConfigDownloadUrlResolver? configUrlResolver = null,
            MetaTransportOptions? transportOptions = null,
            IConfigVersionResolutionSource? configVersionSource = null)
        {
            _handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _configUrlResolver = configUrlResolver;
            _transportOptions = transportOptions;
            _configVersionSource = configVersionSource;
        }

        private ConcurrentDictionary<int, IMetaConnectionHandler> GetSessions()
        {
            if (!Context.Items.TryGetValue(SessionsKey, out var bag)
                || bag is not ConcurrentDictionary<int, IMetaConnectionHandler> sessions)
            {
                sessions = new ConcurrentDictionary<int, IMetaConnectionHandler>();
                Context.Items[SessionsKey] = sessions;
            }
            return sessions;
        }

        private IMetaConnectionHandler GetOrCreateHandler(int sessionTag)
        {
            var sessions = GetSessions();
            return sessions.GetOrAdd(sessionTag, tag =>
            {
                // Per-tag handler with its own broadcast sender stamped with the tag — the
                // shared hub-client proxy belongs to the physical connection but routing to
                // a specific logical client happens via the tag stamp.
                var sender = new MuxBroadcastSender(Clients.Caller, tag, _logger);
                // Synthesize a connection id that bakes in the tag — handy in logs and ensures
                // grain-side connection bookkeeping doesn't collapse tags on the same socket.
                var connectionId = $"{Context.ConnectionId}#{tag}";
                return _handlerFactory.Create(connectionId, sender);
            });
        }

        public Task<SessionConnectResponse> SessionConnect(int sessionTag, SessionConnectRequest request)
        {
            if (_transportOptions?.RequireAuthentication == true)
                throw new HubException("MuxHub does not implement JWT authentication — disable RequireAuthentication or use the regular MetaHub for prod traffic.");
            var handler = GetOrCreateHandler(sessionTag);
            return handler.SessionConnectAsync(request);
        }

        public Task<RegisterClientSignatureResponse> RegisterClientSignature(int sessionTag, RegisterClientSignatureRequest request)
            => GetOrCreateHandler(sessionTag).RegisterClientSignatureAsync(request);

        public Task<SubscribeResponse> Subscribe(int sessionTag, SubscribeRequest request)
            => GetOrCreateHandler(sessionTag).SubscribeAsync(request);

        public Task<UnsubscribeResponse> Unsubscribe(int sessionTag, UnsubscribeRequest request)
            => GetOrCreateHandler(sessionTag).UnsubscribeAsync(request);

        public Task<SessionResponse> RpcCall(int sessionTag, RpcCallRequest request)
            => GetOrCreateHandler(sessionTag).RpcCallAsync(request);

        public async Task<BatchRpcResponse> BatchRpcCall(BatchRpcRequest request)
        {
            // Dispatch all entries in parallel. Each entry routes to its own per-tag
            // MetaConnectionHandler, which in turn enqueues to its SessionManagerGrain.
            // Net effect: one client→server SignalR frame contains N requests, server
            // processes them concurrently (subject to grain-level serialization per
            // SessionManagerGrain), and one server→client frame carries all N responses.
            var entries = request.Entries;
            // The hub filter counts this as one invocation; the batch size says how many calls it carried.
            SharedMeta.Server.Core.Telemetry.TransportTelemetry.RecordBatch(nameof(BatchRpcCall), entries.Count);
            var tasks = new Task<SessionResponse?>[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                tasks[i] = CallOrNullAsync(entry);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            var response = new BatchRpcResponse { Results = new System.Collections.Generic.List<BatchRpcResult>(entries.Count) };
            for (int i = 0; i < entries.Count; i++)
            {
                response.Results.Add(new BatchRpcResult
                {
                    CorrelationId = entries[i].CorrelationId,
                    Response = tasks[i].Result!,
                });
            }
            return response;
        }

        // The other entries are calls of other players, done by the time this one fails.
        private async Task<SessionResponse?> CallOrNullAsync(BatchRpcEntry entry)
        {
            try
            {
                return await GetOrCreateHandler(entry.SessionTag).RpcCallAsync(entry.Request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[MuxHub] A call of a batch failed (tag={Tag}, method={MethodId})", entry.SessionTag, entry.Request?.MethodId);
                return null;
            }
        }

        public Task<QueryCallResponse> QueryCall(int sessionTag, QueryCallRequest request)
            => GetOrCreateHandler(sessionTag).QueryCallAsync(request);

        public Task SignalCall(int sessionTag, SignalCallRequest request)
            => GetOrCreateHandler(sessionTag).SignalCallAsync(request);

        public Task<AcknowledgeResponse> AcknowledgeSequence(int sessionTag, AcknowledgeRequest request)
            => GetOrCreateHandler(sessionTag).AcknowledgeSequenceAsync(request);

        public Task<ConfigDownloadUrlResponse> GetConfigDownloadUrl(int sessionTag, ConfigDownloadUrlRequest request)
            => Task.FromResult(_configUrlResolver.Answer(request, _logger));

        public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersion(int sessionTag, ResolveStatelessConfigVersionRequest request)
            => Task.FromResult(_configVersionSource.Answer(request, _logger));

        public async Task GracefulDisconnect(int sessionTag)
        {
            var sessions = GetSessions();
            if (sessions.TryRemove(sessionTag, out var handler))
            {
                try
                {
                    await handler.GracefulDisconnectAsync();
                    // The channel stays open, so nobody else will say that this player's connection is over.
                    await handler.OnDisconnectedAsync();
                }
                finally { handler.Dispose(); }
            }
        }

        public override Task OnConnectedAsync()
        {
            _logger.LogDebug("[MuxHub] connected: {ConnectionId}", Context.ConnectionId);
            return base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            // When the physical channel drops, tear down every logical session that was
            // riding it. Each handler runs its own OnDisconnectedAsync first so Orleans
            // observer leases get released cleanly before disposal.
            var sessions = GetSessions();
            var tornDown = 0;
            foreach (var kv in sessions)
            {
                tornDown++;
                try { await kv.Value.OnDisconnectedAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[MuxHub] OnDisconnectedAsync(tag={Tag}) failed", kv.Key); }
                finally { kv.Value.Dispose(); }
            }
            sessions.Clear();
            Context.Items.Remove(SessionsKey);
            _logger.LogDebug("[MuxHub] disconnected: {ConnectionId} (tornDown={Count})", Context.ConnectionId, tornDown);
            await base.OnDisconnectedAsync(exception);
        }
    }
}
