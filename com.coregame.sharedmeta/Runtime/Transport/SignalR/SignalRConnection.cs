using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

#if UNITY_5_3_OR_NEWER
namespace SharedMeta.Client.Network
#else
namespace SharedMeta.Transport.SignalR
#endif
{
    /// <summary>
    /// SignalR implementation of <see cref="IConnection"/>: connects to a MetaHub on the server for
    /// bidirectional communication. Uses the JSON protocol by default; the server also takes MessagePack.
    /// </summary>
    public partial class SignalRConnection : MetaHubConnection
    {
        private readonly string _serverUrl;
        private readonly Func<Task<string?>>? _accessTokenProvider;
        private readonly string? _clientVersion;
        private readonly Action<IHubConnectionBuilder>? _configureBuilder;
        // The hub and its proxy change together: apart, one of them could be of another connect.
        private volatile Link? _link;
        private volatile bool _disposed;
        private string _connectionId = "";

        public override string ConnectionId => _connectionId;
        public override bool IsConnected => _link?.Hub.State == HubConnectionState.Connected;
        protected override string? DefaultClientVersion => _clientVersion;

        private SignalRConnection(string serverUrl, Func<Task<string?>>? accessTokenProvider, string? clientVersion, Action<IHubConnectionBuilder>? configureBuilder)
        {
            _serverUrl = serverUrl ?? throw new ArgumentNullException(nameof(serverUrl));
            _accessTokenProvider = accessTokenProvider;
            _clientVersion = clientVersion;
            _configureBuilder = configureBuilder;
        }

        private static Func<Task<string?>>? Always(string? accessToken)
        {
            if (accessToken == null) return null;
            return () => Task.FromResult<string?>(accessToken);
        }

        protected override IMetaHub RequireHub()
            => ConnectedHub() ?? throw new InvalidOperationException("Not connected");

        private IMetaHub? ConnectedHub()
            => _link is { } link && link.Hub.State == HubConnectionState.Connected ? link.Proxy : null;

        public override async Task ConnectAsync()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SignalRConnection));
            Replace(null);

            var builder = new HubConnectionBuilder()
                .WithUrl(_serverUrl, options =>
                {
                    if (_accessTokenProvider != null) options.AccessTokenProvider = _accessTokenProvider;
                })
                .WithAutomaticReconnect(new SignalRRetryPolicy());
            _configureBuilder?.Invoke(builder);

            var hub = builder.Build();
            var link = new Link(hub);
            // Closes also the hub of a connect that began meanwhile: the last one to get here stays.
            Replace(link);
            // A Dispose before this line found no hub to close.
            if (_disposed)
            {
                Forget(link);
                await CloseInBackgroundAsync(hub);
                throw new ObjectDisposedException(nameof(SignalRConnection));
            }

            // A replaced hub is disposed in the background. It can still deliver what the server sent to
            // the old connection, and would report its own end as that of the new one.
            bool IsCurrent() => ReferenceEquals(link, _link);

            hub.On<SessionResponse>(nameof(IMetaHubClient.ReceiveBroadcast), response => { if (IsCurrent()) RaiseBatch(response); });
            hub.On<SessionNotice>(nameof(IMetaHubClient.ReceiveNotice), notice => { if (IsCurrent()) RaiseNotice(notice); });
            hub.On<string>(nameof(IMetaHubClient.SessionTerminated), reason => { if (IsCurrent()) RaiseSessionTerminated(reason); });
            hub.On<string>(nameof(IMetaHubClient.EntityDeactivating), entityId => { if (IsCurrent()) MetaLog.Info($"[SignalR] Entity deactivating: {entityId}"); });
            hub.On<string>(nameof(IMetaHubClient.RequireSessionReconnect), reason => { if (IsCurrent()) RaiseRequireSessionReconnect(reason); });

            hub.Closed += exception => { if (IsCurrent()) HandleClosed(exception); return Task.CompletedTask; };
            hub.Reconnecting += exception => { if (IsCurrent()) HandleReconnecting(exception); return Task.CompletedTask; };
            hub.Reconnected += connectionId => { if (IsCurrent()) HandleReconnected(connectionId); return Task.CompletedTask; };

#if DEBUG || UNITY_EDITOR
            // A breakpoint on either side must not end the connection.
            hub.ServerTimeout = TimeSpan.FromMinutes(30);
            hub.KeepAliveInterval = TimeSpan.FromMinutes(15);
#endif

            await hub.StartAsync();
            if (!IsCurrent()) throw new IOException("The connection was closed or replaced while it was starting.");
            _connectionId = hub.ConnectionId ?? Guid.NewGuid().ToString("N").Substring(0, 8);

            MetaLog.Info($"[SignalR] Connected with ID: {_connectionId}");
        }

        public override async Task DisconnectAsync()
        {
            if (_link is not { } link) return;
            try { await link.Hub.StopAsync(); }
            finally
            {
                await CloseInBackgroundAsync(link.Hub);
                Forget(link);
            }
        }

        public override async Task GracefulDisconnectAsync()
        {
            if (ConnectedHub() is not { } hub) return;
            try { await hub.GracefulDisconnect(); }
            catch (Exception ex) { MetaLog.Debug($"[SignalR] GracefulDisconnect failed (ok): {ex.Message}"); }
        }

        /// <summary>
        /// Closes the connection in the background: a single-threaded client (a browser) cannot wait
        /// for the socket. Call <see cref="DisconnectAsync"/> first to wait for the end.
        /// </summary>
        public override void Dispose()
        {
            _disposed = true;
            Replace(null);
        }

        private void Replace(Link? link)
        {
            if (Interlocked.Exchange(ref _link, link) is { } previous) _ = CloseInBackgroundAsync(previous.Hub);
        }

        // Another connect may have begun meanwhile.
        private void Forget(Link link) => Interlocked.CompareExchange(ref _link, null, link);

        private sealed class Link
        {
            public readonly HubConnection Hub;
            public readonly IMetaHub Proxy;

            public Link(HubConnection hub)
            {
                Hub = hub;
                Proxy = new MetaHubProxy(hub);
            }
        }

        private static async Task CloseInBackgroundAsync(HubConnection hub)
        {
            try { await hub.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { MetaLog.Debug($"[SignalR] Closing the connection failed (ok): {ex.Message}"); }
        }

        private void HandleClosed(Exception? exception)
        {
            var reason = exception != null
                ? TransportDisconnectReason.NetworkError
                : TransportDisconnectReason.ClientRequested;

            if (exception != null)
                MetaLog.Error($"[SignalR] Connection closed: {reason}", exception);
            else
                MetaLog.Info($"[SignalR] Connection closed: {reason}");

            RaiseDisconnected(reason);
        }

        private void HandleReconnecting(Exception? exception)
        {
            MetaLog.Info($"[SignalR] Reconnecting... ({exception?.Message})");
            RaiseReconnecting();
        }

        private void HandleReconnected(string? connectionId)
        {
            _connectionId = connectionId ?? _connectionId;
            MetaLog.Info($"[SignalR] Reconnected with ID: {_connectionId}");
            RaiseReconnected();
        }
    }

    /// <summary>Keeps trying for as long as the client wants the connection, less and less often.</summary>
    internal class SignalRRetryPolicy : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays =
        {
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30),
        };

        public TimeSpan? NextRetryDelay(RetryContext retryContext)
            => Delays[(int)Math.Min(retryContext.PreviousRetryCount, Delays.Length - 1)];
    }
}
