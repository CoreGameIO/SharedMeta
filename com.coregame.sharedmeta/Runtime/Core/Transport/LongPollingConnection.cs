using System;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core.Logging;
using SharedMeta.Transport.HttpPolling;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// A connection to the HTTP polling endpoints, for any HTTP client: a subclass only sends a POST.
    /// </summary>
    /// <remarks>
    /// There is nothing to open: <see cref="ConnectAsync"/> chooses a connection id and sends nothing. The
    /// server learns the id with the session handshake, and after it a poll is always on the way.
    /// </remarks>
    public abstract class LongPollingConnection : MetaHubConnection
    {
        protected const string ConnectionIdHeader = "X-Connection-Id";

        protected readonly struct PollingRequest
        {
            /// <summary>Appended to the server's URL; starts with a slash.</summary>
            public string Path { get; }
            /// <summary>For the <see cref="ConnectionIdHeader"/>.</summary>
            public string ConnectionId { get; }
            /// <summary>Sent as JSON; null for an empty body.</summary>
            public object? Body { get; }
            /// <summary>The server holds the answer back until it has something to say.</summary>
            public bool IsPoll { get; }
            /// <summary>
            /// The answer to a 401 is its body, not a failure: it says that a token is needed.
            /// </summary>
            public bool AcceptsUnauthorized { get; }

            internal PollingRequest(string path, string connectionId, object? body = null, bool isPoll = false, bool acceptsUnauthorized = false)
            {
                Path = path;
                ConnectionId = connectionId;
                Body = body;
                IsPoll = isPoll;
                AcceptsUnauthorized = acceptsUnauthorized;
            }
        }

        /// <summary>
        /// The server will not take the connection id any more: 410, it has forgotten the id, or 403, the
        /// id belongs to another player than the token.
        /// </summary>
        protected sealed class GoneException : System.IO.IOException
        {
            public GoneException() : base("The server does not accept this connection any more.") { }
        }

        /// <summary>Whether to throw a <see cref="GoneException"/> for this HTTP status.</summary>
        protected static bool IsGone(int statusCode) => statusCode is 410 or 403;

        private readonly string _logName;
        private readonly Endpoints _endpoints;
        private readonly object _lock = new object();
        private volatile string _connectionId = "";
        private volatile bool _isConnected;
        private volatile bool _isSessionConnected;
        private CancellationTokenSource? _polling;
        // The number of the latest poll loop, the ones before it are ending, and of the first one of the
        // current session.
        private volatile int _latestLoop;
        private volatile int _firstLoopOfSession;

        public override string ConnectionId => _connectionId;
        public override bool IsConnected => _isConnected;

        protected LongPollingConnection(string logName)
        {
            _logName = logName;
            _endpoints = new Endpoints(this);
        }

        /// <summary>
        /// Sends a POST and reads the JSON of the answer; null when the answer has no body. Throws
        /// <see cref="GoneException"/> when <see cref="IsGone"/> says so, and anything else for any other failure.
        /// </summary>
        protected abstract Task<TResponse?> SendAsync<TResponse>(PollingRequest request, CancellationToken ct) where TResponse : class;

        /// <summary>Between failed polls; doubled from the first up to the second.</summary>
        protected abstract (TimeSpan Initial, TimeSpan Max) RetryDelays { get; }

        /// <summary>Starts a poll loop, by default on the caller's context: events are raised where it runs.</summary>
        protected virtual void RunPolling(Func<Task> loop) => _ = loop();

        protected override IMetaHub RequireHub() => _endpoints;

        public override Task ConnectAsync()
        {
            lock (_lock)
            {
                if (_isConnected) throw new InvalidOperationException("Already connected");
                _connectionId = NewConnectionId();
                _isConnected = true;
            }
            MetaLog.Info($"[{_logName}] Connected with ID: {_connectionId}");
            return Task.CompletedTask;
        }

        public override Task DisconnectAsync()
        {
            string connectionId;
            lock (_lock)
            {
                if (!_isConnected) return Task.CompletedTask;
                connectionId = _connectionId;
                Close();
            }
            return TellServerAsync("/disconnect", connectionId);
        }

        public override Task GracefulDisconnectAsync()
        {
            string connectionId;
            lock (_lock)
            {
                if (!_isSessionConnected) return Task.CompletedTask;
                connectionId = _connectionId;
                _isSessionConnected = false;
                StopPolling();
                // The server forgets the id, while the connection may go on with another session.
                _connectionId = NewConnectionId();
            }
            return TellServerAsync("/graceful-disconnect", connectionId);
        }

        public override void Dispose()
        {
            lock (_lock) Close();
        }

        private static string NewConnectionId() => Guid.NewGuid().ToString("N").Substring(0, 12);

        // The server also finds out by itself, when the polls stop.
        private async Task TellServerAsync(string path, string connectionId)
        {
            try { await SendAsync<object>(new PollingRequest(path, connectionId), CancellationToken.None); }
            catch (Exception ex) { MetaLog.Debug($"[{_logName}] {path} failed (ok): {ex.Message}"); }
        }

        private void Close()
        {
            _isConnected = false;
            _isSessionConnected = false;
            StopPolling();
        }

        /// <param name="connectionId">The one the server refused, which need not be the current one any more.</param>
        private void LoseConnection(string connectionId)
        {
            lock (_lock)
            {
                if (!_isConnected || connectionId != _connectionId) return;
                Close();
            }
            MetaLog.Warning($"[{_logName}] The server does not accept this connection any more");
            Guarded(() => RaiseDisconnected(TransportDisconnectReason.ServerDisconnect));
        }

        #region Poll loop

        private void StartPolling(string connectionId, Guid sessionId, bool newSession)
        {
            int loop;
            CancellationToken ct;
            lock (_lock)
            {
                if (!_isConnected || connectionId != _connectionId) return;
                _isSessionConnected = true;
                // The loop before is not cancelled: its request can already be on the way back with
                // messages, which the server sends once. It hands them over and ends.
                _polling ??= new CancellationTokenSource();
                ct = _polling.Token;
                loop = _latestLoop + 1;
                if (newSession) _firstLoopOfSession = loop;
                _latestLoop = loop;
            }
            RunPolling(() => PollAsync(loop, connectionId, sessionId, ct));
        }

        private void StopPolling()
        {
            _polling?.Cancel();
            _polling?.Dispose();
            _polling = null;
        }

        private async Task PollAsync(int loop, string connectionId, Guid sessionId, CancellationToken ct)
        {
            bool IsOver() => ct.IsCancellationRequested || loop != _latestLoop;

            // Polls of the session before can still be on the server. Named, they are not given what is
            // meant for this one.
            var poll = new PollingRequest($"/poll?session={sessionId:N}", connectionId, isPoll: true);
            var delay = RetryDelays.Initial;
            var failures = 0;
            while (!IsOver())
            {
                PollResponse? polled;
                try
                {
                    polled = await SendAsync<PollResponse>(poll, ct);
                }
                catch (GoneException)
                {
                    if (!IsOver()) LoseConnection(connectionId);
                    return;
                }
                catch (Exception ex)
                {
                    if (IsOver()) return;
                    failures++;
                    MetaLog.Warning($"[{_logName}] Poll error ({failures}): {ex.Message}");
                    if (failures == 1) Guarded(RaiseReconnecting);

                    try { await Task.Delay(delay, ct); }
                    catch (OperationCanceledException) { return; }
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, RetryDelays.Max.TotalMilliseconds));
                    continue;
                }

                if (ct.IsCancellationRequested) return;
                if (failures > 0 && !IsOver())
                {
                    MetaLog.Info($"[{_logName}] Poll recovered after errors");
                    Guarded(RaiseReconnected);
                }
                failures = 0;
                delay = RetryDelays.Initial;
                if (polled != null) HandOver(polled, ofLastSession: loop < _firstLoopOfSession);
            }
        }

        private void HandOver(PollResponse polled, bool ofLastSession)
        {
            // The numbers of the last session's packets mean other packets in this one.
            if (!ofLastSession)
            {
                // Notices first: a permission change in the same poll is then in force before any
                // handler run by the broadcasts below issues a gated call.
                if (polled.Notices != null)
                    foreach (var notice in polled.Notices) Guarded(() => RaiseNotice(notice));
                if (polled.Broadcasts != null)
                    foreach (var broadcast in polled.Broadcasts) Guarded(() => RaiseBatch(broadcast));
            }

            if (polled.SessionTerminated is { } reason)
            {
                MetaLog.Warning($"[{_logName}] Session terminated: {reason}");
                // Not the end of the polling: it can be about the session that this one replaced, and the
                // client decides what to do about any other.
                Guarded(() => RaiseSessionTerminated(reason));
            }
        }

        // The server sends each message once, so a handler that throws must not take the others with it.
        private void Guarded(Action raise)
        {
            try { raise(); }
            catch (Exception ex) { MetaLog.Error($"[{_logName}] A handler of the connection threw: {ex.Message}", ex); }
        }

        #endregion

        private sealed class Endpoints : IMetaHub
        {
            private readonly LongPollingConnection _owner;

            public Endpoints(LongPollingConnection owner) => _owner = owner;

            public async Task<SessionConnectResponse> SessionConnect(SessionConnectRequest request)
            {
                var connectionId = _owner._connectionId;
                // No body when the 401 came from an authorization middleware, before the endpoint.
                var response = await PostAsync<SessionConnectResponse>("/session-connect", request, connectionId, acceptsUnauthorized: true)
                    ?? SessionConnectResponse.AuthenticationRequired(
                        "Authentication is required: the server rejected the handshake with 401.");
                if (response.Success) _owner.StartPolling(connectionId, response.SessionId, response.IsNewSession);
                return response;
            }

            public Task<RegisterClientSignatureResponse> RegisterClientSignature(RegisterClientSignatureRequest request)
                => AskAsync<RegisterClientSignatureResponse>("/register-client-signature", request);

            public Task<SubscribeResponse> Subscribe(SubscribeRequest request) => AskInSessionAsync<SubscribeResponse>("/subscribe", request);
            public Task<UnsubscribeResponse> Unsubscribe(UnsubscribeRequest request) => AskInSessionAsync<UnsubscribeResponse>("/unsubscribe", request);
            public Task<SessionResponse> RpcCall(RpcCallRequest request) => AskInSessionAsync<SessionResponse>("/rpc", request);
            public Task<QueryCallResponse> QueryCall(QueryCallRequest request) => AskInSessionAsync<QueryCallResponse>("/query", request);
            public Task<AcknowledgeResponse> AcknowledgeSequence(AcknowledgeRequest request) => AskInSessionAsync<AcknowledgeResponse>("/ack", request);
            public Task<DebugOptionsResponse> SetDebugOptions(DebugOptionsRequest request) => AskInSessionAsync<DebugOptionsResponse>("/debug-options", request);
            public Task<DesyncReportResponse> SendDesyncReport(DesyncReportRequest request) => AskInSessionAsync<DesyncReportResponse>("/desync-report", request);
            public Task<ConfigDownloadUrlResponse> GetConfigDownloadUrl(ConfigDownloadUrlRequest request) => AskInSessionAsync<ConfigDownloadUrlResponse>("/config-url", request);

            public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersion(ResolveStatelessConfigVersionRequest request)
                => AskInSessionAsync<ResolveStatelessConfigVersionResponse>("/config-version-resolve", request);

            public Task GracefulDisconnect() => _owner.GracefulDisconnectAsync();

            // The server answers before it runs the signal. One that is lost is only logged.
            public Task SignalCall(SignalCallRequest request)
            {
                EnsureSession();
                return SendSignalAsync(request);
            }

            private async Task SendSignalAsync(SignalCallRequest request)
            {
                try { await PostAsync<object>("/signal", request, _owner._connectionId); }
                catch (Exception ex) { MetaLog.Warning($"[{_owner._logName}] Signal failed: {ex.Message}"); }
            }

            private Task<TResponse> AskInSessionAsync<TResponse>(string path, object body) where TResponse : class
            {
                EnsureSession();
                return AskAsync<TResponse>(path, body);
            }

            private async Task<TResponse> AskAsync<TResponse>(string path, object body) where TResponse : class
                => await PostAsync<TResponse>(path, body, _owner._connectionId)
                   ?? throw new InvalidOperationException($"Null response from server for {path}");

            private async Task<TResponse?> PostAsync<TResponse>(string path, object body, string connectionId, bool acceptsUnauthorized = false) where TResponse : class
            {
                if (!_owner._isConnected) throw new InvalidOperationException("Not connected");
                try
                {
                    return await _owner.SendAsync<TResponse>(
                        new PollingRequest(path, connectionId, body, acceptsUnauthorized: acceptsUnauthorized), CancellationToken.None);
                }
                catch (GoneException)
                {
                    _owner.LoseConnection(connectionId);
                    throw;
                }
            }

            private void EnsureSession()
            {
                if (!_owner._isConnected) throw new InvalidOperationException("Not connected");
                if (!_owner._isSessionConnected)
                    throw new InvalidOperationException("Session not connected. Call SessionConnectAsync first.");
            }
        }
    }
}
