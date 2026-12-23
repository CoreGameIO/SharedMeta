#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BestHTTP;
using Newtonsoft.Json;
using SharedMeta.Core;
using Newtonsoft.Json.Serialization;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.BestHttp
{
    /// <summary>
    /// Options for configuring <see cref="BestHttpPollingConnection"/>.
    /// </summary>
    public class BestHttpPollingConnectionOptions
    {
        /// <summary>Base URL of the SharedMeta HTTP polling endpoint.</summary>
        public string ServerUrl { get; set; } = "http://localhost:5100/meta";

        /// <summary>JWT access token for authenticated connections. Null for anonymous.</summary>
        public string? AccessToken { get; set; }

        /// <summary>
        /// Optional access-token provider, resolved fresh on every request. Takes precedence over
        /// <see cref="AccessToken"/> when set — pair with
        /// <see cref="SharedMeta.Client.MetaTokenManager.GetTokenAsync()"/> so a refreshed token is
        /// picked up automatically. The provider's fast path returns the cached token without a network call.
        /// </summary>
        public System.Func<System.Threading.Tasks.Task<string?>>? AccessTokenProvider { get; set; }

        /// <summary>Timeout for normal HTTP requests (seconds).</summary>
        public int RequestTimeoutSeconds { get; set; } = 30;

        /// <summary>Timeout for long-poll requests (seconds).</summary>
        public int PollTimeoutSeconds { get; set; } = 35;

        /// <summary>Initial retry delay when poll errors occur.</summary>
        public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>Maximum retry delay for exponential backoff.</summary>
        public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Client application version in "major.minor.patch" format (e.g. "1.2.3").
        /// Sent to the server during SessionConnect for compatibility checking.
        /// Null to skip version reporting.
        /// </summary>
        public string? ClientVersion { get; set; }
    }

    /// <summary>
    /// BestHTTP-based HTTP long-polling implementation of <see cref="IConnection"/>.
    /// Uses <see cref="HTTPRequest"/> for HTTP and Newtonsoft.Json for JSON serialization.
    /// Compatible with all Unity platforms including WebGL.
    ///
    /// Lifecycle:
    ///   ConnectAsync()        — generates connectionId, no HTTP call
    ///   SessionConnectAsync() — first HTTP call, creates handler on server
    ///   (poll loop starts after successful session connect)
    ///   DisconnectAsync()     — stops poll loop, sends POST /disconnect
    /// </summary>
    public class BestHttpPollingConnection : IConnection
    {
        private const string ConnectionIdHeader = "X-Connection-Id";

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            // ROM<byte> ↔ base64 string. See RomByteJsonConverter.cs — wire DTOs use
            // ReadOnlyMemory<byte> after 0.23.0; without this converter Newtonsoft serializes
            // the struct's fields and the server's System.Text.Json deserializer (which expects
            // base64) throws JsonException.
            Converters = { new RomByteJsonConverter() },
        };

        private readonly BestHttpPollingConnectionOptions _options;
        private string _connectionId = "";
        private bool _isConnected;
        private bool _isSessionConnected;
        private CancellationTokenSource? _pollCts;
        // The number of the latest poll loop, the ones before it are ending, and of the first one of the
        // current session.
        private int _pollLoop;
        private int _firstLoopOfSession;

        /// <summary>Access to connection options (URL, auth) for ext-service adapters.</summary>
        protected BestHttpPollingConnectionOptions Options => _options;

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

        public BestHttpPollingConnection(BestHttpPollingConnectionOptions? options = null)
        {
            _options = options ?? new BestHttpPollingConnectionOptions();
        }

        public Task ConnectAsync()
        {
            if (_isConnected)
                throw new InvalidOperationException("Already connected");

            _connectionId = Guid.NewGuid().ToString("N").Substring(0, 12);
            _isConnected = true;

            MetaLog.Info($"[BestHttp] Connected with ID: {_connectionId}");
            return Task.CompletedTask;
        }

        public async Task DisconnectAsync()
        {
            if (!_isConnected) return;

            _isConnected = false;
            _isSessionConnected = false;
            StopPollLoop();

            try { await PostRawAsync("/disconnect", null); }
            catch { /* best effort */ }
        }

        public async Task GracefulDisconnectAsync()
        {
            if (!_isSessionConnected) return;

            _isSessionConnected = false;
            StopPollLoop();
            try { await PostRawAsync("/graceful-disconnect", null); }
            catch { /* best effort */ }
            finally
            {
                if (_isConnected)
                    _connectionId = Guid.NewGuid().ToString("N").Substring(0, 12);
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
                "/session-connect", body, allowUnauthorized: true);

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
                MissedPackets = response.MissedPackets ?? new List<SessionResponse>(),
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
                new RegisterClientSignatureRequest { SessionId = sessionId, Signature = signature });
        }

        public async Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
        {
            EnsureSessionConnected();

            var response = await PostAsync<SubscribeResponse>(
                "/subscribe",
                new SubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId });

            return new ConnectionSubscribeResult
            {
                Success = response.Success,
                Error = response.Error,
                StateBytes = response.StateBytes ?? Array.Empty<byte>(),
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
                new UnsubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId });

            return response.Success;
        }

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<SessionResponse>("/rpc", request);
        }

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<QueryCallResponse>("/query", request);
        }

        /// <summary>
        /// Fire-and-forget signal via HTTP POST to <c>/signal</c>. The server responds 202
        /// before executing the signal; we log non-success statuses but never throw.
        /// </summary>
        public async Task SignalCallAsync(SignalCallRequest request)
        {
            EnsureSessionConnected();
            try
            {
                // PostAsync returns a response type but for signals we discard it —
                // the server returns 202 Accepted with no meaningful body.
                await PostAsync<object>("/signal", request);
            }
            catch (Exception ex)
            {
                SharedMeta.Core.Logging.MetaLog.Warning($"[BestHttpPolling] Signal failed: {ex.Message}");
            }
        }

        public async Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request)
        {
            EnsureSessionConnected();
            var response = await PostAsync<DebugOptionsResponse>("/debug-options", request);
            return response.Success;
        }

        public async Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
        {
            EnsureSessionConnected();
            return await PostAsync<DesyncReportResponse>("/desync-report", request);
        }

        public async Task AcknowledgeSequenceAsync(long sequenceNumber)
        {
            EnsureSessionConnected();
            await PostAsync<AcknowledgeResponse>(
                "/ack",
                new AcknowledgeRequest { SequenceNumber = sequenceNumber });
        }

        public async Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
        {
            EnsureSessionConnected();
            var response = await PostAsync<ConfigDownloadUrlResponse>(
                "/config-url",
                new ConfigDownloadUrlRequest { ConfigTypeName = configTypeName, ConfigMajorVersion = version.Major, ConfigMinorVersion = version.Minor, ConfigPatchVersion = version.Patch });
            return response?.DownloadUrl;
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
            RunPollLoop(loop, _pollCts.Token);
        }

        private void StopPollLoop()
        {
            if (_pollCts != null)
            {
                _pollCts.Cancel();
                _pollCts.Dispose();
                _pollCts = null;
            }
        }

        private async void RunPollLoop(int loop, CancellationToken ct)
        {
            var retryDelay = _options.InitialRetryDelay;
            var consecutiveErrors = 0;

            while (!ct.IsCancellationRequested && _isConnected && loop == _pollLoop)
            {
                try
                {
                    var responseText = await PostRawAsync("/poll", null, _options.PollTimeoutSeconds);
                    if (ct.IsCancellationRequested) return;

                    var pollResponse = JsonConvert.DeserializeObject<BestHttpPollResponse>(responseText, JsonSettings);

                    if (consecutiveErrors > 0 && loop == _pollLoop)
                    {
                        MetaLog.Info("[BestHttp] Poll recovered after errors");
                        OnReconnected?.Invoke();
                    }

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

                    if (pollResponse.Broadcasts != null)
                    {
                        foreach (var broadcast in pollResponse.Broadcasts)
                        {
                            if (broadcast.Operations != null && broadcast.Operations.Count > 0)
                                OnBatch?.Invoke(broadcast);
                        }
                    }

                    if (pollResponse.SessionTerminated != null)
                    {
                        MetaLog.Warning($"[BestHttp] Session terminated: {pollResponse.SessionTerminated}");
                        // Not the end of the polling: it can be about the session that this one replaced,
                        // and the client decides what to do about any other.
                        OnSessionTerminated?.Invoke(pollResponse.SessionTerminated);
                    }
                }
                catch (Exception) when (loop != _pollLoop)
                {
                    return;
                }
                catch (HttpGoneException)
                {
                    MetaLog.Warning("[BestHttp] Server returned 410 Gone — connection expired");
                    _isConnected = false;
                    _isSessionConnected = false;
                    OnDisconnected?.Invoke(TransportDisconnectReason.ServerDisconnect);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;

                    consecutiveErrors++;
                    MetaLog.Warning($"[BestHttp] Poll error ({consecutiveErrors}): {ex.Message}");

                    if (consecutiveErrors == 1)
                        OnReconnecting?.Invoke();

                    try { await Task.Delay(retryDelay, ct); }
                    catch (OperationCanceledException) { return; }

                    retryDelay = TimeSpan.FromMilliseconds(
                        Math.Min(retryDelay.TotalMilliseconds * 2, _options.MaxRetryDelay.TotalMilliseconds));
                }
            }
        }

        #endregion

        #region HTTP Helpers

        protected async Task<T> PostAsync<T>(string path, object? body, int timeoutSeconds = 0,
            bool allowUnauthorized = false)
        {
            var responseText = await PostRawAsync(path, body, timeoutSeconds, allowUnauthorized);
            return JsonConvert.DeserializeObject<T>(responseText, JsonSettings)!;
        }

        protected async Task<string> PostRawAsync(string path, object? body, int timeoutSeconds = 0,
            bool allowUnauthorized = false)
        {
            var url = _options.ServerUrl.TrimEnd('/') + path;
            // A reconnect may replace the id while the token is being resolved.
            var connectionId = _connectionId;

            // Resolve the token before building the request (BestHTTP's PrepareRequest is synchronous).
            var token = _options.AccessTokenProvider != null
                ? await _options.AccessTokenProvider()
                : _options.AccessToken;

            var tcs = new TaskCompletionSource<string>();

            var request = new HTTPRequest(new Uri(url), HTTPMethods.Post, (req, resp) =>
            {
                if (resp == null)
                {
                    tcs.TrySetException(new System.IO.IOException($"HTTP request failed: no response (request state: {req.State})"));
                    return;
                }

                if (resp.StatusCode == 410)
                {
                    tcs.TrySetException(new HttpGoneException());
                    return;
                }

                // 401 on the handshake is an answer, not a transport error: the body carries a
                // SessionConnectResponse with FailureReason = AuthenticationRequired, so the client
                // can re-acquire a token and retry instead of pattern-matching exception text. An
                // authorization-middleware 401 has no body; the caller substitutes the same answer.
                if (allowUnauthorized && resp.StatusCode == 401)
                {
                    tcs.TrySetResult(resp.DataAsText ?? "");
                    return;
                }

                if (!resp.IsSuccess)
                {
                    tcs.TrySetException(new System.IO.IOException($"HTTP {resp.StatusCode}: {resp.Message}"));
                    return;
                }

                tcs.TrySetResult(resp.DataAsText ?? "");
            });

            request.Timeout = TimeSpan.FromSeconds(
                timeoutSeconds > 0 ? timeoutSeconds : _options.RequestTimeoutSeconds);

            if (body != null)
            {
                var json = JsonConvert.SerializeObject(body, JsonSettings);
                request.RawData = Encoding.UTF8.GetBytes(json);
                request.SetHeader("Content-Type", "application/json");
            }

            request.SetHeader(ConnectionIdHeader, connectionId);
            if (!string.IsNullOrEmpty(token))
                request.SetHeader("Authorization", "Bearer " + token);

            HTTPManager.SendRequest(request);
            return await tcs.Task;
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
        }
    }

    /// <summary>
    /// Thrown when server returns HTTP 410 Gone (connection expired).
    /// </summary>
    internal class HttpGoneException : System.IO.IOException
    {
        public HttpGoneException() : base("Server returned 410 Gone") { }
    }

    /// <summary>
    /// Poll response DTO (mirrors server-side PollResponse).
    /// </summary>
    internal class BestHttpPollResponse
    {
        public List<SessionResponse>? Broadcasts { get; set; }
        public List<SessionNotice>? Notices { get; set; }
        public string? SessionTerminated { get; set; }
        public List<string>? DeactivatingEntities { get; set; }
    }
}


