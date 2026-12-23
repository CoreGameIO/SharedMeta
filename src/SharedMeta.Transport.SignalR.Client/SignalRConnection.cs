using Microsoft.AspNetCore.SignalR.Client;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.SignalR
{
    /// <summary>
    /// Client-only SignalR implementation of <see cref="IConnection"/>.
    /// Connects to a MetaHub on the server for bidirectional communication.
    /// Uses JSON protocol by default (no extra dependencies).
    /// Optionally configure the HubConnectionBuilder for MessagePack or other protocols.
    /// </summary>
    public class SignalRConnection : IConnection
    {
        private readonly string _serverUrl;
        private readonly Func<Task<string?>>? _accessTokenProvider;
        private readonly Action<IHubConnectionBuilder>? _configureBuilder;
        private readonly string? _clientVersion;
        private HubConnection? _hubConnection;
        private IMetaHub? _hub;
        private string _connectionId = "";

        public string ConnectionId => _connectionId;
        public bool IsConnected => _hubConnection?.State == HubConnectionState.Connected;

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated;
        public event Action<string>? OnRequireSessionReconnect;
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected;

        /// <param name="serverUrl">SignalR hub URL (e.g., "http://localhost:5000/meta").</param>
        /// <param name="accessToken">Optional JWT access token for authentication.</param>
        /// <param name="configureBuilder">Optional callback to configure HubConnectionBuilder (e.g., add MessagePack protocol).</param>
        /// <param name="clientVersion">Optional client version in "major.minor.patch" format for server-side compatibility checking.</param>
        public SignalRConnection(string serverUrl, string? accessToken = null, Action<IHubConnectionBuilder>? configureBuilder = null, string? clientVersion = null)
        {
            _serverUrl = serverUrl ?? throw new ArgumentNullException(nameof(serverUrl));
            _accessTokenProvider = accessToken != null ? () => Task.FromResult<string?>(accessToken) : null;
            _configureBuilder = configureBuilder;
            _clientVersion = clientVersion;
        }

        /// <summary>
        /// Construct with a token <paramref name="accessTokenProvider"/> instead of a fixed string. SignalR
        /// invokes it on every (re)connect, so a token refreshed between connects is picked up automatically
        /// — pair with <see cref="SharedMeta.Client.MetaTokenManager.GetTokenAsync()"/>.
        /// </summary>
        public SignalRConnection(string serverUrl, Func<Task<string?>> accessTokenProvider, Action<IHubConnectionBuilder>? configureBuilder = null, string? clientVersion = null)
        {
            _serverUrl = serverUrl ?? throw new ArgumentNullException(nameof(serverUrl));
            _accessTokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
            _configureBuilder = configureBuilder;
            _clientVersion = clientVersion;
        }

        // A hub that is still retrying on its own would report its reconnect or its end as if it were
        // the new connection.
        private async Task CloseReplacedHubAsync(HubConnection hub)
        {
            hub.Closed -= OnConnectionClosed;
            hub.Reconnecting -= HandleReconnecting;
            hub.Reconnected -= HandleReconnected;
            try { await hub.DisposeAsync(); }
            catch (Exception ex) { MetaLog.Debug($"[SignalR] Closing the replaced connection failed (ok): {ex.Message}"); }
        }

        public async Task ConnectAsync()
        {
            var previous = _hubConnection;
            _hubConnection = null;
            _hub = null;
            if (previous != null) _ = CloseReplacedHubAsync(previous);

            var builder = new HubConnectionBuilder()
                .WithUrl(_serverUrl, options =>
                {
                    if (_accessTokenProvider != null)
                    {
                        options.AccessTokenProvider = _accessTokenProvider;
                    }
                })
                .WithAutomaticReconnect(new SignalRRetryPolicy());

            _configureBuilder?.Invoke(builder);

            var hub = builder.Build();
            _hubConnection = hub;

            // A replaced hub is disposed in the background and can still deliver what the server sent
            // to the old connection, such as the notice that its session was replaced.
            bool IsCurrent() => ReferenceEquals(hub, _hubConnection);

            // Register for typed broadcast events from server
            hub.On<SessionResponse>(nameof(IMetaHubClient.ReceiveBroadcast), response => { if (IsCurrent()) OnReceiveBroadcast(response); });
            hub.On<SessionNotice>(nameof(IMetaHubClient.ReceiveNotice), notice => { if (IsCurrent()) OnNotice?.Invoke(notice); });
            hub.On<string>(nameof(IMetaHubClient.SessionTerminated), msg => { if (IsCurrent()) OnSessionTerminated?.Invoke(msg); });
            hub.On<string>(nameof(IMetaHubClient.EntityDeactivating), entityId => { if (IsCurrent()) OnEntityDeactivating(entityId); });
            hub.On<string>(nameof(IMetaHubClient.RequireSessionReconnect), msg => { if (IsCurrent()) OnRequireSessionReconnect?.Invoke(msg); });

            // Connection lifecycle events
            hub.Closed += OnConnectionClosed;
            hub.Reconnecting += HandleReconnecting;
            hub.Reconnected += HandleReconnected;

#if DEBUG
            hub.ServerTimeout = TimeSpan.FromMinutes(30);
            hub.KeepAliveInterval = TimeSpan.FromMinutes(15);
#endif

            await hub.StartAsync();
            if (!IsCurrent()) throw new System.IO.IOException("The connection was closed or replaced while it was starting.");
            _connectionId = hub.ConnectionId ?? Guid.NewGuid().ToString("N")[..8];

            _hub = new MetaHubProxy(hub);

            MetaLog.Info($"[SignalR] Connected with ID: {_connectionId}");
        }

        public async Task DisconnectAsync()
        {
            MetaLog.Debug("[SignalR] DisconnectAsync called");
            if (_hubConnection != null)
            {
                await _hubConnection.StopAsync();
                await _hubConnection.DisposeAsync();
                _hubConnection = null;
                _hub = null;
            }
        }

        public async Task GracefulDisconnectAsync()
        {
            MetaLog.Debug("[SignalR] GracefulDisconnectAsync called");
            if (_hub != null && IsConnected)
            {
                try
                {
                    await _hub.GracefulDisconnect();
                }
                catch (Exception ex)
                {
                    MetaLog.Debug($"[SignalR] GracefulDisconnect failed (ok): {ex.Message}");
                }
            }
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0, string? clientAppVersion = null, ulong clientSignatureHash = 0, SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0, List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public async Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        {
            EnsureConnected();

            var response = await _hub!.SessionConnect(new SessionConnectRequest
            {
                PlayerId = playerId,
                SessionId = sessionId,
                LastAcknowledgedSequence = lastAcknowledgedSequence,
                ClientVersion = clientAppVersion ?? _clientVersion,
                ClientSignatureHash = clientSignatureHash,
                Mode = mode,
                LastCompletedRequestId = lastCompletedRequestId,
                ClaimedSubscriptions = claimedSubscriptions,
                ClientInstanceId = clientInstanceId,
            });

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
            return await _hub!.RegisterClientSignature(new RegisterClientSignatureRequest
            {
                SessionId = sessionId,
                Signature = signature,
            });
        }

        public async Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
        {
            EnsureConnected();

            var response = await _hub!.Subscribe(new SubscribeRequest
            {
                EntityId = entityId,
                StateTypeId = stateTypeId
            });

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
            EnsureConnected();

            var response = await _hub!.Unsubscribe(new UnsubscribeRequest
            {
                EntityId = entityId,
                StateTypeId = stateTypeId,
            });

            return response.Success;
        }

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            EnsureConnected();
            return await _hub!.RpcCall(request);
        }

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
        {
            EnsureConnected();
            return await _hub!.QueryCall(request);
        }

        public Task SignalCallAsync(SignalCallRequest request)
        {
            EnsureConnected();
            return _hub!.SignalCall(request);
        }

        public async Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request)
        {
            EnsureConnected();
            var response = await _hub!.SetDebugOptions(request);
            return response.Success;
        }

        public async Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
        {
            EnsureConnected();
            return await _hub!.SendDesyncReport(request);
        }

        public async Task AcknowledgeSequenceAsync(long sequenceNumber)
        {
            EnsureConnected();

            await _hub!.AcknowledgeSequence(new AcknowledgeRequest
            {
                SequenceNumber = sequenceNumber
            });
        }

        public async Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
        {
            EnsureConnected();
            var response = await _hub!.GetConfigDownloadUrl(new ConfigDownloadUrlRequest { ConfigTypeName = configTypeName, ConfigMajorVersion = version.Major, ConfigMinorVersion = version.Minor, ConfigPatchVersion = version.Patch });
            return response.DownloadUrl;
        }

        public async Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion)
        {
            EnsureConnected();
            return await _hub!.ResolveStatelessConfigVersion(new ResolveStatelessConfigVersionRequest { ConfigTypeName = configTypeName, ClientAppVersion = clientAppVersion });
        }

        #region Event Handlers

        private void OnReceiveBroadcast(SessionResponse message)
        {
            if (message.Operations is { Count: > 0 })
            {
                OnBatch?.Invoke(message);
            }
        }

        private void OnEntityDeactivating(string entityId)
        {
            MetaLog.Info($"[SignalR] Entity deactivating: {entityId}");
        }

        private Task OnConnectionClosed(Exception? exception)
        {
            var reason = exception != null
                ? TransportDisconnectReason.NetworkError
                : TransportDisconnectReason.ClientRequested;

            if (exception != null)
                MetaLog.Error($"[SignalR] Connection closed: {reason}", exception);
            else
                MetaLog.Info($"[SignalR] Connection closed: {reason}");

            OnDisconnected?.Invoke(reason);
            return Task.CompletedTask;
        }

        private Task HandleReconnecting(Exception? exception)
        {
            MetaLog.Info($"[SignalR] Reconnecting... ({exception?.Message})");
            OnReconnecting?.Invoke();
            return Task.CompletedTask;
        }

        private Task HandleReconnected(string? connectionId)
        {
            _connectionId = connectionId ?? _connectionId;
            MetaLog.Info($"[SignalR] Reconnected with ID: {_connectionId}");
            OnReconnected?.Invoke();
            return Task.CompletedTask;
        }

        #endregion

        private void EnsureConnected()
        {
            if (_hubConnection == null || !IsConnected || _hub == null)
                throw new InvalidOperationException("Not connected");
        }

        public void Dispose()
        {
            _hubConnection?.DisposeAsync().AsTask().Wait();
        }
    }

    /// <summary>
    /// Retry policy for automatic reconnection with exponential backoff.
    /// </summary>
    internal class SignalRRetryPolicy : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays =
        [
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30)
        ];

        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            var index = Math.Min(retryContext.PreviousRetryCount, Delays.Length - 1);
            return Delays[index];
        }
    }
}


