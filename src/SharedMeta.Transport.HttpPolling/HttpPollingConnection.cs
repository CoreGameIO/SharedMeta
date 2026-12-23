using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// HTTP long-polling implementation of IConnection.
    /// Uses HttpClient for request/response and a background Task for polling broadcasts.
    ///
    /// Lifecycle:
    ///   ConnectAsync()        — generates connectionId, no HTTP call
    ///   SessionConnectAsync() — first HTTP call, creates handler on server
    ///   (poll loop starts after successful session connect)
    ///   DisconnectAsync()     — stops poll loop, sends POST /disconnect
    /// </summary>
    public class HttpPollingConnection : IConnection
    {
        private const string ConnectionIdHeader = "X-Connection-Id";

        private readonly HttpPollingConnectionOptions _options;
        private readonly HttpClient _httpClient;
        private readonly HttpClient _pollClient;
        private readonly JsonSerializerOptions _jsonOptions;
        private string _connectionId = "";
        private bool _isConnected;
        private bool _isSessionConnected;
        private CancellationTokenSource? _pollCts;
        // The number of the latest poll loop, the ones before it are ending, and of the first one of the
        // current session.
        private volatile int _pollLoop;
        private volatile int _firstLoopOfSession;
        private Task? _pollTask;

        public string ConnectionId => _connectionId;
        public bool IsConnected => _isConnected;

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated;
        // The server has no separate message for this on this transport: it arrives as
        // OnSessionTerminated, which the client answers the same way.
#pragma warning disable CS0067 // never raised, by the above
        public event Action<string>? OnRequireSessionReconnect;
#pragma warning restore CS0067
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected;

        public HttpPollingConnection(HttpPollingConnectionOptions options, HttpClient? httpClient = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _jsonOptions = MetaJsonContext.Default.Options;

            _httpClient = httpClient ?? new HttpClient { Timeout = options.RequestTimeout };
            _pollClient = new HttpClient { Timeout = options.PollTimeout + TimeSpan.FromSeconds(5) };
        }

        public Task ConnectAsync()
        {
            if (_isConnected)
                throw new InvalidOperationException("Already connected");

            _connectionId = Guid.NewGuid().ToString("N")[..12];
            _isConnected = true;

            MetaLog.Info($"[HttpPoll] Connected with ID: {_connectionId}");
            return Task.CompletedTask;
        }

        public async Task DisconnectAsync()
        {
            if (!_isConnected) return;

            MetaLog.Debug("[HttpPoll] DisconnectAsync called");
            _isConnected = false;
            _isSessionConnected = false;

            StopPollLoop();

            // Notify server (best effort)
            try
            {
                using var request = await CreateRequestAsync(HttpMethod.Post, "/disconnect");
                await _httpClient.SendAsync(request);
            }
            catch (Exception ex)
            {
                MetaLog.Debug($"[HttpPoll] Disconnect notification failed (ok): {ex.Message}");
            }
        }

        public async Task GracefulDisconnectAsync()
        {
            if (!_isSessionConnected) return;

            MetaLog.Debug("[HttpPoll] GracefulDisconnectAsync called");
            _isSessionConnected = false;
            StopPollLoop();
            try
            {
                using var request = await CreateRequestAsync(HttpMethod.Post, "/graceful-disconnect");
                await _httpClient.SendAsync(request);
            }
            catch (Exception ex)
            {
                MetaLog.Debug($"[HttpPoll] GracefulDisconnect failed (ok): {ex.Message}");
            }
            finally
            {
                // Server HandleGracefulDisconnect removes the previous ConnectionId; rotate id so
                // a follow-up SessionConnectAsync on this connection (e.g. after OfflineWalDrainer)
                // binds a fresh server handler without colliding with cancelled polls.
                if (_isConnected)
                    _connectionId = Guid.NewGuid().ToString("N")[..12];
            }
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0, string? clientAppVersion = null, ulong clientSignatureHash = 0, SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0, List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public async Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        {
            EnsureConnected();

            var body = new SessionConnectRequest
            {
                PlayerId = playerId,
                SessionId = sessionId,
                LastAcknowledgedSequence = lastAcknowledgedSequence,
                ClientVersion = clientAppVersion ?? _options.ClientVersion,
                ClientSignatureHash = clientSignatureHash,
                Mode = mode,
                LastCompletedRequestId = lastCompletedRequestId,
                ClaimedSubscriptions = claimedSubscriptions,
                ClientInstanceId = clientInstanceId,
            };

            SessionConnectResponse? response = await PostAsync<SessionConnectResponse>(
                "/session-connect", body, MetaJsonContext.Default.SessionConnectRequest,
                allowUnauthorized: true);

            // Null only when a 401 arrived without a body — an authorization-middleware rejection
            // that never reached the endpoint. Same answer, so the caller handles one shape.
            response ??= SessionConnectResponse.AuthenticationRequired(
                "Authentication is required: the server rejected the handshake with 401.");

            if (response.Success)
            {
                _isSessionConnected = true;
                StartPollLoop(response.IsNewSession);
            }

            return new ConnectionSessionConnectResult
            {
                Success = response.Success,
                Error = response.Error,
                SessionId = response.SessionId,
                IsNewSession = response.IsNewSession,
                MissedPackets = response.MissedPackets,
                ServerTimeTicks = response.ServerTimeTicks,
                Subscriptions = response.Subscriptions,
                ServerVersion = response.ServerVersion,
                MinClientVersion = response.MinClientVersion,
                MaxClientVersion = response.MaxClientVersion,
                NeedsSignatureRegistration = response.NeedsSignatureRegistration,
                ServerSignatureHash = response.ServerSignatureHash,
                Annotated = response.Annotated,
                FailureReason = response.FailureReason,
                DeepDesyncActive = response.DeepDesyncActive,
                SupportsTraceContext = response.SupportsTraceContext,
                SupportsIdempotentCalls = response.SupportsIdempotentCalls,
                LastDispatchedRequestId = response.LastDispatchedRequestId,
                SupportsPersistentOfflineWal = response.SupportsPersistentOfflineWal,
                Permissions = response.Permissions,
            };
        }

        public async Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
        {
            EnsureConnected();
            return await PostAsync<RegisterClientSignatureResponse>(
                "/register-client-signature",
                new RegisterClientSignatureRequest { SessionId = sessionId, Signature = signature },
                MetaJsonContext.Default.RegisterClientSignatureRequest);
        }

        public async Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
        {
            EnsureSessionConnected();

            var response = await PostAsync<SubscribeResponse>(
                "/subscribe",
                new SubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId },
                MetaJsonContext.Default.SubscribeRequest);

            return new ConnectionSubscribeResult
            {
                Success = response.Success,
                Error = response.Error,
                StateBytes = response.StateBytes,
                OptimisticRandomBytes = response.OptimisticRandomBytes,
                NamedRandomsBytes = response.NamedRandomsBytes,
                ConfigVersions = response.ConfigVersions,
                EntitySequenceNumber = response.EntitySequenceNumber,
                FeatureRequirement = response.FeatureRequirement,
                AugmentedCapabilities = response.AugmentedCapabilities,
                AppliedCallCounter = response.AppliedCallCounter,
                LastDispatchedRequestId = response.LastDispatchedRequestId,
                OfflineTimeWindowTicks = response.OfflineTimeWindowTicks,
                LastClientTimeTicks = response.LastClientTimeTicks,
                AppliedCrossCalls = response.AppliedCrossCalls,
                IsPermanentFailure = response.IsPermanentFailure,
            };
        }

        public async Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId)
        {
            EnsureSessionConnected();

            var response = await PostAsync<UnsubscribeResponse>(
                "/unsubscribe",
                new UnsubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId },
                MetaJsonContext.Default.UnsubscribeRequest);

            return response.Success;
        }

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<SessionResponse>("/rpc", request, MetaJsonContext.Default.RpcCallRequest);
        }

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<QueryCallResponse>("/query", request, MetaJsonContext.Default.QueryCallRequest);
        }

        /// <summary>
        /// Fire-and-forget signal — POST to <c>/signal</c>. Server returns 202 immediately;
        /// we do not parse or block on any response body.
        /// </summary>
        public async Task SignalCallAsync(SignalCallRequest request)
        {
            EnsureSessionConnected();
            await PostSignalAsync(request);
        }

        private async Task PostSignalAsync(SignalCallRequest request)
        {
            // Reuse CreateRequest so the connection-id header and URL base match every other endpoint.
            // We don't read the response body — the server returns 202 Accepted and we treat
            // any transport-level failure as a dropped signal (log + continue).
            using var httpRequest = await CreateRequestAsync(HttpMethod.Post, "/signal");
            httpRequest.Content = new StringContent(
                JsonSerializer.Serialize(request, MetaJsonContext.Default.SignalCallRequest),
                System.Text.Encoding.UTF8,
                "application/json");
            try
            {
                using var response = await _httpClient.SendAsync(httpRequest);
                if (!response.IsSuccessStatusCode)
                {
                    SharedMeta.Core.Logging.MetaLog.Warning(
                        $"[HttpPolling] Signal POST returned {(int)response.StatusCode} {response.ReasonPhrase}");
                }
            }
            catch (Exception ex)
            {
                SharedMeta.Core.Logging.MetaLog.Warning($"[HttpPolling] Signal POST failed: {ex.Message}");
            }
        }

        public async Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request)
        {
            EnsureSessionConnected();
            var response = await PostAsync<DebugOptionsResponse>("/debug-options", request, MetaJsonContext.Default.DebugOptionsRequest);
            return response.Success;
        }

        public async Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<DesyncReportResponse>("/desync-report", request, MetaJsonContext.Default.DesyncReportRequest);
        }

        public async Task AcknowledgeSequenceAsync(long sequenceNumber)
        {
            EnsureSessionConnected();
            await PostAsync<AcknowledgeResponse>(
                "/ack",
                new AcknowledgeRequest { SequenceNumber = sequenceNumber },
                MetaJsonContext.Default.AcknowledgeRequest);
        }

        public async Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
        {
            EnsureSessionConnected();
            var response = await PostAsync<ConfigDownloadUrlResponse>(
                "/config-url",
                new ConfigDownloadUrlRequest { ConfigTypeName = configTypeName, ConfigMajorVersion = version.Major, ConfigMinorVersion = version.Minor, ConfigPatchVersion = version.Patch },
                MetaJsonContext.Default.ConfigDownloadUrlRequest);
            return response?.DownloadUrl;
        }

        public async Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion)
        {
            EnsureSessionConnected();
            return await PostAsync<ResolveStatelessConfigVersionResponse>(
                "/config-version-resolve",
                new ResolveStatelessConfigVersionRequest { ConfigTypeName = configTypeName, ClientAppVersion = clientAppVersion },
                MetaJsonContext.Default.ResolveStatelessConfigVersionRequest);
        }

        #region Poll Loop

        // The loop before is not cancelled: its request can already be on the way back with messages, which
        // the server sends once. It hands them over and ends.
        private void StartPollLoop(bool newSession)
        {
            _pollCts ??= new CancellationTokenSource();
            var loop = _pollLoop + 1;
            if (newSession) _firstLoopOfSession = loop;
            _pollLoop = loop;
            var ct = _pollCts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(loop, ct));
        }

        private void StopPollLoop()
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = null;
        }

        private async Task PollLoopAsync(int loop, CancellationToken ct)
        {
            var retryDelay = _options.InitialRetryDelay;
            var consecutiveErrors = 0;

            while (!ct.IsCancellationRequested && _isConnected && loop == _pollLoop)
            {
                try
                {
                    using var request = await CreateRequestAsync(HttpMethod.Post, "/poll");

                    using var httpResponse = await _pollClient.SendAsync(request, ct);

                    // 410 Gone — server lost our connection state
                    if (httpResponse.StatusCode == HttpStatusCode.Gone)
                    {
                        if (loop != _pollLoop) return;
                        MetaLog.Warning("[HttpPoll] Server returned 410 Gone — connection expired");
                        _isConnected = false;
                        _isSessionConnected = false;
                        OnDisconnected?.Invoke(TransportDisconnectReason.ServerDisconnect);
                        return;
                    }

                    httpResponse.EnsureSuccessStatusCode();

                    var pollResponse = await httpResponse.Content.ReadFromJsonAsync(
                        MetaJsonContext.Default.PollResponse, ct);

                    // Fire OnReconnected if we recovered from errors
                    if (consecutiveErrors > 0 && loop == _pollLoop)
                    {
                        MetaLog.Info("[HttpPoll] Poll recovered after errors");
                        OnReconnected?.Invoke();
                    }

                    // Reset retry state on success
                    consecutiveErrors = 0;
                    retryDelay = _options.InitialRetryDelay;

                    if (pollResponse == null) continue;
                    // The numbers of the last session's packets mean other packets in this one.
                    if (loop < _firstLoopOfSession)
                    {
                        pollResponse.Notices = null;
                        pollResponse.Broadcasts = null;
                    }

                    // Notices first: a permission change in the same poll is then in force before
                    // any handler run by the broadcasts below issues a gated call.
                    if (pollResponse.Notices != null)
                    {
                        foreach (var notice in pollResponse.Notices)
                            OnNotice?.Invoke(notice);
                    }

                    // Process broadcasts
                    if (pollResponse.Broadcasts != null)
                    {
                        foreach (var broadcast in pollResponse.Broadcasts)
                        {
                            if (broadcast.Operations is { Count: > 0 })
                            {
                                OnBatch?.Invoke(broadcast);
                            }
                        }
                    }

                    // Process session termination (terminal)
                    if (pollResponse.SessionTerminated != null)
                    {
                        MetaLog.Warning($"[HttpPoll] Session terminated: {pollResponse.SessionTerminated}");
                        // Not the end of the polling: it can be about the session that this one replaced,
                        // and the client decides what to do about any other.
                        OnSessionTerminated?.Invoke(pollResponse.SessionTerminated);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return; // Clean shutdown
                }
                catch (Exception) when (loop != _pollLoop)
                {
                    return;
                }
                catch (HttpRequestException ex)
                {
                    consecutiveErrors++;
                    MetaLog.Warning($"[HttpPoll] Poll error ({consecutiveErrors}): {ex.Message}");

                    if (consecutiveErrors == 1)
                    {
                        OnReconnecting?.Invoke();
                    }

                    // Exponential backoff
                    try
                    {
                        await Task.Delay(retryDelay, ct);
                    }
                    catch (OperationCanceledException) { return; }

                    retryDelay = TimeSpan.FromMilliseconds(
                        Math.Min(retryDelay.TotalMilliseconds * 2, _options.MaxRetryDelay.TotalMilliseconds));
                }
                catch (Exception ex)
                {
                    MetaLog.Error($"[HttpPoll] Unexpected poll error: {ex.Message}", ex);

                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        #endregion

        #region HTTP Helpers

        private async Task<TResponse> PostAsync<TResponse>(
            string path,
            object body,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo requestTypeInfo,
            bool allowUnauthorized = false)
        {
            using var request = await CreateRequestAsync(HttpMethod.Post, path);
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, requestTypeInfo),
                System.Text.Encoding.UTF8,
                "application/json");

            using var httpResponse = await _httpClient.SendAsync(request);

            // 410 Gone = connection expired
            if (httpResponse.StatusCode == HttpStatusCode.Gone)
            {
                _isConnected = false;
                _isSessionConnected = false;
                StopPollLoop();
                OnDisconnected?.Invoke(TransportDisconnectReason.ServerDisconnect);
                throw new InvalidOperationException("Connection expired on server");
            }

            // 401 on the handshake is an answer, not a transport error: the body carries a
            // SessionConnectResponse with FailureReason = AuthenticationRequired, which lets the
            // caller re-acquire a token and retry instead of recognising auth failure from
            // exception text. A 401 raised by ASP.NET authorization middleware has no body at all —
            // the caller substitutes an equivalent answer for that case.
            if (allowUnauthorized && httpResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                var unauthorizedBody = await httpResponse.Content.ReadAsStringAsync();
                return string.IsNullOrWhiteSpace(unauthorizedBody)
                    ? default!
                    : JsonSerializer.Deserialize<TResponse>(unauthorizedBody, _jsonOptions)!;
            }

            httpResponse.EnsureSuccessStatusCode();

            var result = await httpResponse.Content.ReadFromJsonAsync<TResponse>(_jsonOptions);
            return result ?? throw new InvalidOperationException($"Null response from server for {path}");
        }

        private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string path)
        {
            var url = _options.ServerUrl.TrimEnd('/') + path;
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add(ConnectionIdHeader, _connectionId);

            // Resolve the token fresh per request: the provider (when set) returns a currently-valid
            // token, refreshing transparently if the previous one expired. Falls back to the static token.
            var token = _options.AccessTokenProvider != null
                ? await _options.AccessTokenProvider().ConfigureAwait(false)
                : _options.AccessToken;
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            return request;
        }

        #endregion

        private void EnsureConnected()
        {
            if (!_isConnected)
                throw new InvalidOperationException("Not connected");
        }

        private void EnsureSessionConnected()
        {
            EnsureConnected();
            if (!_isSessionConnected)
                throw new InvalidOperationException("Session not connected. Call SessionConnectAsync first.");
        }

        public void Dispose()
        {
            StopPollLoop();
            _httpClient.Dispose();
            _pollClient.Dispose();
        }
    }
}


