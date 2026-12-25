#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using BestHTTP.SignalRCore;
using BestHTTP.SignalRCore.Encoders;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.BestHttp
{
    /// <summary>
    /// Options for configuring <see cref="BestHttpSignalRConnection"/>.
    /// </summary>
    public class BestHttpSignalRConnectionOptions
    {
        /// <summary>SignalR hub URL.</summary>
        public string ServerUrl { get; set; } = "http://localhost:5000/meta-hub";

        /// <summary>JWT access token for authenticated connections. Null for anonymous.</summary>
        public string? AccessToken { get; set; }

        /// <summary>
        /// Optional access-token provider, resolved on each pre-auth cycle (connect / reconnect). Takes
        /// precedence over <see cref="AccessToken"/> when set — pair with
        /// <see cref="SharedMeta.Client.MetaTokenManager.GetTokenAsync()"/> so a refreshed token is
        /// picked up automatically on reconnect.
        /// </summary>
        public System.Func<System.Threading.Tasks.Task<string?>>? AccessTokenProvider { get; set; }

        /// <summary>
        /// Custom IProtocol for the SignalR connection.
        /// Defaults to JsonProtocol with LitJsonEncoder if null.
        /// </summary>
        public IProtocol? Protocol { get; set; }

        /// <summary>
        /// How often the client sends ping messages to the server.
        /// Must be less than the server's ClientTimeoutInterval (default 30s).
        /// The other direction is the server's own: with nothing received for 30 seconds this client
        /// closes the connection, so keep the server's KeepAliveInterval well below that (default 15s).
        /// </summary>
        public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Client application version in "major.minor.patch" format (e.g. "1.2.3").
        /// Sent to the server during SessionConnect for compatibility checking.
        /// Null to skip version reporting.
        /// </summary>
        public string? ClientVersion { get; set; }

        /// <summary>
        /// 0 = no automatic reconnect. With any other value, <see cref="ReconnectDelays"/> sets how many
        /// attempts are made.
        /// </summary>
        public int MaxReconnectAttempts { get; set; } = 5;

        /// <summary>
        /// Delays between reconnect attempts. BestHTTP cycles through this array.
        /// A null entry stops reconnecting (used as the final element).
        /// </summary>
        public TimeSpan?[] ReconnectDelays { get; set; } = new TimeSpan?[]
        {
            TimeSpan.FromSeconds(0),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30),
            null
        };
    }

    /// <summary>
    /// BestHTTP SignalR Core implementation of <see cref="IConnection"/>.
    /// Uses <see cref="HubConnection"/> from BestHTTP.SignalRCore for bidirectional communication.
    /// Compatible with all Unity platforms including WebGL.
    ///
    /// BestHTTP SignalR Core uses IFuture-based API — this class wraps it
    /// with <see cref="TaskCompletionSource{T}"/> for async/await compatibility.
    /// </summary>
    public class BestHttpSignalRConnection : MetaHubConnection
    {
        static BestHttpSignalRConnection()
        {
            // LitJson doesn't know how to serialize Guid — register string conversion
            BestHTTP.JSON.LitJson.JsonMapper.RegisterExporter<Guid>((guid, writer) => writer.Write(guid.ToString()));
            BestHTTP.JSON.LitJson.JsonMapper.RegisterImporter<string, Guid>(input => Guid.Parse(input));

            // LitJson doesn't know how to serialize byte[] — register base64 conversion
            // (server-side System.Text.Json expects byte[] as base64 string)
            BestHTTP.JSON.LitJson.JsonMapper.RegisterExporter<byte[]>((bytes, writer) => writer.Write(Convert.ToBase64String(bytes)));
            BestHTTP.JSON.LitJson.JsonMapper.RegisterImporter<string, byte[]>(input => Convert.FromBase64String(input));

            // Wire payloads are ReadOnlyMemory<byte> (post-0.23.1 memory optimization). Without a
            // converter LitJson recurses into the struct's properties until it hits max object depth.
            // Encode as base64 to match server-side System.Text.Json, which serializes
            // ReadOnlyMemory<byte> as a base64 string (built-in since .NET 7).
            BestHTTP.JSON.LitJson.JsonMapper.RegisterExporter<ReadOnlyMemory<byte>>((rom, writer) => writer.Write(Convert.ToBase64String(rom.ToArray())));
            BestHTTP.JSON.LitJson.JsonMapper.RegisterImporter<string, ReadOnlyMemory<byte>>(input => Convert.FromBase64String(input));

            // ulong wire fields (signature hashes: ServerSignatureHash, ClientSignatureHash, ArgHash).
            // LitJson's lexer reads a JSON integer as int, then long, then ulong by magnitude. It has
            // base importers for int->ulong and (huge) ulong->ulong, but NOT long->ulong — so a hash
            // in (int.MaxValue, long.MaxValue] is read as long and can't be assigned to a ulong field.
            // Register the missing rung. Write side already works: ulong is exported as a JSON number
            // and server-side System.Text.Json reads the full ulong range.
            BestHTTP.JSON.LitJson.JsonMapper.RegisterImporter<long, ulong>(input => (ulong)input);
        }

        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

        private readonly BestHttpSignalRConnectionOptions _options;
        private HubConnection? _hub;
        // The hub that this client has asked to close. BestHTTP reports that the same way as giving up.
        private HubConnection? _closing;
        private IMetaHub? _proxy;
        private string _connectionId = "";

        /// <summary>Access to the underlying BestHTTP HubConnection for ext-service adapters.</summary>
        protected HubConnection? Hub => _hub;

        public override string ConnectionId => _connectionId;
        public override bool IsConnected => _hub != null && _hub.State == ConnectionStates.Connected;
        protected override string? DefaultClientVersion => _options.ClientVersion;

        public BestHttpSignalRConnection(string serverUrl, string? accessToken = null)
            : this(new BestHttpSignalRConnectionOptions { ServerUrl = serverUrl, AccessToken = accessToken })
        {
        }

        public BestHttpSignalRConnection(BestHttpSignalRConnectionOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        protected override IMetaHub RequireHub()
            => IsConnected && _proxy is { } proxy ? proxy : throw new InvalidOperationException("Not connected");

        public override Task ConnectAsync()
        {
            var previous = _hub;
            var hub = CreateHub();
            _hub = hub;
            _proxy = null;
            // A hub that is still retrying on its own would report its reconnect or its end as if it
            // were the new connection.
            bool IsCurrent() => ReferenceEquals(hub, _hub);
            previous?.StartClose();

            hub.On<SessionResponse>(nameof(IMetaHubClient.ReceiveBroadcast), response => { if (IsCurrent()) RaiseBatch(response); });
            hub.On<SessionNotice>(nameof(IMetaHubClient.ReceiveNotice), notice => { if (IsCurrent()) RaiseNotice(notice); });
            hub.On<string>(nameof(IMetaHubClient.SessionTerminated), reason => { if (IsCurrent()) RaiseSessionTerminated(reason); });
            hub.On<string>(nameof(IMetaHubClient.EntityDeactivating), entityId => { if (IsCurrent()) MetaLog.Info($"[BestHttpSignalR] Entity deactivating: {entityId}"); });
            hub.On<string>(nameof(IMetaHubClient.RequireSessionReconnect), reason => { if (IsCurrent()) RaiseRequireSessionReconnect(reason); });

            var connected = new TaskCompletionSource<bool>();
            hub.OnConnected += _ =>
            {
                if (!IsCurrent())
                {
                    connected.TrySetException(new IOException("SignalR connection was replaced by a newer one"));
                    return;
                }
                _connectionId = hub.NegotiationResult?.ConnectionId ?? Guid.NewGuid().ToString("N").Substring(0, 8);
                _proxy = new BestHttpMetaHubProxy(hub);
                MetaLog.Info($"[BestHttpSignalR] Connected with ID: {_connectionId}");
                connected.TrySetResult(true);
            };

            hub.OnReconnecting += (_, error) =>
            {
                if (!IsCurrent()) return;
                MetaLog.Info($"[BestHttpSignalR] Reconnecting... ({error})");
                RaiseReconnecting();
            };

            hub.OnReconnected += _ =>
            {
                if (!IsCurrent()) return;
                _connectionId = hub.NegotiationResult?.ConnectionId ?? _connectionId;
                MetaLog.Info($"[BestHttpSignalR] Reconnected with ID: {_connectionId}");
                RaiseReconnected();
            };

            // A hub ends with OnClosed or, after an error, with OnError alone; never told of the latter,
            // the client would wait for a reconnect forever.
            var reported = false;
            void ReportEnd()
            {
                if (reported || !IsCurrent()) return;
                reported = true;
                var reason = ReferenceEquals(hub, _closing)
                    ? TransportDisconnectReason.ClientRequested
                    : TransportDisconnectReason.NetworkError;
                MetaLog.Info($"[BestHttpSignalR] Connection closed: {reason}");
                RaiseDisconnected(reason);
            }

            hub.OnError += (_, error) =>
            {
                connected.TrySetException(new IOException($"SignalR connection failed: {error}"));
                if (IsCurrent()) MetaLog.Error($"[BestHttpSignalR] Error: {error}");
                if (hub.State == ConnectionStates.Closed) ReportEnd();
            };

            hub.OnClosed += _ =>
            {
                connected.TrySetException(new IOException("SignalR connection was closed before it was established"));
                ReportEnd();
            };

            hub.StartConnect();
            return connected.Task;
        }

        private HubConnection CreateHub()
        {
            var protocol = _options.Protocol ?? new JsonProtocol(new LitJsonEncoder());
            var hub = new HubConnection(new Uri(_options.ServerUrl), protocol, new HubOptions
            {
                SkipNegotiation = false,
                PingInterval = _options.PingInterval
            });

            if (_options.MaxReconnectAttempts > 0)
                hub.ReconnectPolicy = new DefaultRetryPolicy(_options.ReconnectDelays);

            if (_options.AccessTokenProvider != null)
                hub.AuthenticationProvider = new BestHttpTokenAuthProvider(_options.AccessTokenProvider);
            else if (!string.IsNullOrEmpty(_options.AccessToken))
                hub.AuthenticationProvider = new BestHttpTokenAuthProvider(_options.AccessToken!);
            return hub;
        }

        public override async Task DisconnectAsync()
        {
            var hub = _hub;
            // A closed hub reports nothing more.
            if (hub == null || hub.State == ConnectionStates.Closed) return;

            _closing = hub;
            var closed = new TaskCompletionSource<bool>();
            hub.OnClosed += _ => closed.TrySetResult(true);
            hub.OnError += (_, __) => closed.TrySetResult(true);
            hub.StartClose();
            await Task.WhenAny(closed.Task, Task.Delay(CloseTimeout));
        }

        public override async Task GracefulDisconnectAsync()
        {
            if (!IsConnected || _proxy is not { } proxy) return;
            try { await proxy.GracefulDisconnect(); }
            catch (Exception ex) { MetaLog.Debug($"[BestHttpSignalR] GracefulDisconnect failed (ok): {ex.Message}"); }
        }

        public override void Dispose()
        {
            // Forgotten first: the plugin can report the end inside StartClose.
            var hub = _hub;
            _hub = null;
            _proxy = null;
            hub?.StartClose();
        }
    }

    /// <summary>
    /// Simple Bearer token auth provider for BestHTTP SignalR.
    /// </summary>
    internal class BestHttpTokenAuthProvider : IAuthenticationProvider
    {
        private readonly System.Func<System.Threading.Tasks.Task<string?>> _provider;
        private string? _token;

        public bool IsPreAuthRequired => true;

        public event OnAuthenticationSuccededDelegate? OnAuthenticationSucceded;
        public event OnAuthenticationFailedDelegate? OnAuthenticationFailed;

        public BestHttpTokenAuthProvider(string token)
        {
            _token = token;
            _provider = () => System.Threading.Tasks.Task.FromResult<string?>(token);
        }

        public BestHttpTokenAuthProvider(System.Func<System.Threading.Tasks.Task<string?>> provider)
        {
            _provider = provider;
        }

        // Pre-auth runs on connect/reconnect: resolve a fresh token here, then signal success so the
        // hub proceeds. PrepareRequest (synchronous) uses the token captured here.
        //
        // A throwing provider must not be reported as success when nothing was ever resolved: the
        // handshake would then go out with no Authorization header at all, and the real cause is lost
        // behind the server's generic "no valid access token". Failing here surfaces the provider's
        // own message. A provider that *returns* null still means "connect anonymously" — only a
        // throw is treated as failure.
        public async void StartAuthentication()
        {
            string? resolved;
            try
            {
                resolved = await _provider();
            }
            catch (Exception ex)
            {
                if (string.IsNullOrEmpty(_token))
                {
                    var reason = "Access-token provider failed: " + ex.Message;
                    MetaLog.Error("[BestHttpSignalR] " + reason);
                    OnAuthenticationFailed?.Invoke(this, reason);
                    return;
                }

                // An earlier token is still on hand — try it rather than dropping the connect; the
                // server answers with a real rejection reason if it is stale.
                MetaLog.Warning("[BestHttpSignalR] Access-token provider failed (" + ex.Message +
                                ") — connecting with the previously resolved token.");
                OnAuthenticationSucceded?.Invoke(this);
                return;
            }

            _token = resolved;
            OnAuthenticationSucceded?.Invoke(this);
        }

        public void PrepareRequest(BestHTTP.HTTPRequest request)
        {
            if (!string.IsNullOrEmpty(_token))
                request.SetHeader("Authorization", "Bearer " + _token);
        }

        public Uri PrepareUri(Uri uri)
        {
            return uri;
        }

        public void Cancel()
        {
        }
    }
}
