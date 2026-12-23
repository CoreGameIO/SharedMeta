using System;
using System.Collections.Generic;
#if !NETSTANDARD2_1
using System.Net.Http;
using System.Net.Http.Json;
#endif
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Auth;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Network;
using SharedMeta.Core.Transport;
using SharedMeta.Client.Network;
using SharedMeta.Client.Telemetry;

namespace SharedMeta.Client
{
    /// <summary>
    /// Options for configuring MetaClient.
    /// </summary>
    public class MetaClientOptions
    {
        /// <summary>
        /// Client-side observability: call observer for analytics, per-method metric series.
        /// Call ids (W3C trace ids shared with the server's logs) are always on.
        /// </summary>
        public MetaClientTelemetryOptions Telemetry { get; set; } = new();

        /// <summary>Execution mode provider. Default: ExecutionModeProvider (all Server mode).</summary>
        public IExecutionModeProvider? ModeProvider { get; set; }

        /// <summary>Diagnostics handler for desync detection. Default: null.</summary>
        public IDesyncDiagnostics? Diagnostics { get; set; }

        /// <summary>
        /// Optional listener for server-side session health notifications (RPC ordering stalls,
        /// recovery). Implementations typically drive a UI overlay. Default: null (no-op).
        /// </summary>
        public ISessionHealthListener? SessionHealth { get; set; }

        /// <summary>
        /// Optional listener for client-side connection health (pending request timeouts).
        /// Notified when requests exceed <see cref="ConnectionHealthOptions"/> thresholds.
        /// Default: null (no monitoring).
        /// </summary>
        public IConnectionHealthListener? ConnectionHealth { get; set; }

        /// <summary>
        /// Timeout thresholds for client-side connection health monitoring.
        /// Only used when <see cref="ConnectionHealth"/> is set. Default: 1s soft, 5s hard.
        /// </summary>
        public ConnectionHealthOptions? ConnectionHealthOptions { get; set; }

        /// <summary>Player ID. Default: random 8-char hex.</summary>
        public string? PlayerId { get; set; }

        /// <summary>
        /// Client app version (e.g. <c>"1.4.3"</c>) — stamped on
        /// <see cref="SessionConnectRequest.ClientVersion"/> at <see cref="MetaClient.ConnectAsync"/>
        /// and used server-side as the default <c>CallerClientVersion</c> for every RPC and
        /// subscribe over this connection. Drives <c>[MetaConfigVersion]</c> per-client config
        /// branch resolution. Default: null — the connection's own client version (passed to the
        /// transport constructor / options) is used instead.
        /// </summary>
        public string? ClientAppVersion { get; set; }

        /// <summary>
        /// 0.24.0+ Generated <c>MetaClientSignature</c> for compatibility negotiation.
        /// Normally leave this <c>null</c>: the generator auto-publishes the assembly's
        /// <c>GameServiceDiscoveryBase.ClientSignature</c> into
        /// <see cref="SharedMeta.Core.Transport.ClientSignatureDefault.Value"/> (from
        /// <c>RegisterAllServices()</c> and, on net5+, a module initializer), and the client falls
        /// back to it at connect time. Set this explicitly only to pin a specific signature when
        /// more than one signature-bearing assembly is loaded.
        /// To force legacy opt-out (Hash=0, no negotiation) set
        /// <see cref="DisableClientSignatureNegotiation"/> instead — note 0.24.0 servers reject
        /// Hash=0 on dispatch, so opt-out only works against a legacy server or query-only client.
        /// </summary>
        public SharedMeta.Core.Transport.MetaClientSignature? ClientSignature { get; set; }

        /// <summary>
        /// 0.24.0+ Force legacy opt-out: when true the client sends Hash=0 and skips the
        /// signature handshake, ignoring both <see cref="ClientSignature"/> and the auto-default.
        /// Default false. Only useful against a legacy (pre-0.24) server — current servers reject
        /// Hash=0 on RPC dispatch.
        /// </summary>
        public bool DisableClientSignatureNegotiation { get; set; }

        /// <summary>
        /// Decides how the game goes on when the server cannot continue the session, for example
        /// after the server that held it went down. Default <c>null</c> uses
        /// <see cref="DefaultSessionRecoveryHandler"/>: a lost session starts over
        /// (<see cref="SessionRecoveryAction.Restart"/>). Override to plug in custom UX (e.g.
        /// "you've been disconnected, tap to reconnect").
        /// </summary>
        public IMetaSessionRecoveryHandler? SessionRecoveryHandler { get; set; }

        private PendingOnSessionLost _pendingOnSessionLost = PendingOnSessionLost.Fail;
        internal bool PendingOnSessionLostExplicitlySet { get; private set; }

        /// <summary>
        /// What happens to calls still pending when the session is lost. Default
        /// <see cref="SharedMeta.Client.PendingOnSessionLost.Fail"/>;
        /// <see cref="SharedMeta.Client.PendingOnSessionLost.ResendIdempotent"/> keeps
        /// <c>[MetaMethod(Idempotent = true)]</c> calls and delivers them in the new session.
        /// Automatically defaults to <see cref="SharedMeta.Client.PendingOnSessionLost.ResendIdempotent"/>
        /// when <see cref="Offline"/> has <see cref="OfflineQueueOptions.HoldUnsentCallsAcrossSessionLoss"/>
        /// enabled unless set explicitly here.
        /// </summary>
        public PendingOnSessionLost PendingOnSessionLost
        {
            get => _pendingOnSessionLost;
            set
            {
                _pendingOnSessionLost = value;
                PendingOnSessionLostExplicitlySet = true;
            }
        }

        /// <summary>
        /// Optional configuration for queueing Optimistic calls and holding unsent Server barriers
        /// across transient disconnects and session loss. Default: null (opt-in disabled).
        /// </summary>
        public OfflineQueueOptions? Offline { get; set; }

        /// <summary>
        /// 0.26.7+ When true (default), <see cref="MetaClient"/> auto-subscribes a handler that
        /// routes <see cref="SharedMeta.Core.Transport.IClientDispatcher.OnConnectionStatusChanged"/>
        /// transitions to <see cref="SharedMeta.Core.Logging.MetaLog"/> at sensible levels
        /// (<c>Reconnecting</c>/<c>Disconnected</c> → Warning, <c>Failed</c> → Error, others → Info).
        /// Game-level handlers (UI overlays, reconnect modals) still cleanly subscribe alongside
        /// — <c>OnConnectionStatusChanged</c> is a multicast event. Opt out by setting this to
        /// false if your own handler does its own logging and you want a quiet console.
        /// </summary>
        public bool LogConnectionStatusToMetaLog { get; set; } = true;

        /// <summary>
        /// Where server pushes are applied. False (default, game engines): pure broadcasts wait
        /// for <c>Dispatcher.ProcessPendingBroadcasts()</c>, called once per frame from the game
        /// loop, so state changes and UI callbacks happen on that thread. True (console tools,
        /// bots, servers hosting a client): everything is applied as it arrives, on the transport's
        /// thread. Replies to this client's own calls are delivered on arrival in both modes.
        /// </summary>
        public bool ImmediateMode { get; set; }

        /// <summary>
        /// 0.30.1+ Re-acquirable token source (typically your <c>MetaTokenManager</c>). When set, the
        /// client auto-recovers from a connect the server rejected as unauthenticated — e.g. a cached
        /// access token that's still locally valid but signed with a now-changed JWT key: it calls
        /// <see cref="SharedMeta.Core.Auth.IAccessTokenSource.Invalidate"/> and retries the connect once
        /// (no need to wire <see cref="OnConnectAuthFailedAsync"/> yourself). Recovery only works if the
        /// connection reads its token from the same source's provider, not a fixed string:
        /// <code>
        /// var tokens = new MetaTokenManager(auth, deviceId, storage);
        /// var connection = new SignalRConnection(url, tokens.GetTokenAsync);
        /// var client = new MetaClient(connection, serializer, new MetaClientOptions { AccessTokenSource = tokens });
        /// </code>
        /// Also seeds <see cref="PlayerId"/> from the source when <see cref="PlayerId"/> isn't set — so
        /// acquire the first token (e.g. <c>await tokens.GetTokenAsync()</c>) before constructing the client.
        /// </summary>
        public SharedMeta.Core.Auth.IAccessTokenSource? AccessTokenSource { get; set; }

        /// <summary>
        /// 0.30.1+ Invoked when <see cref="MetaClient.ConnectAsync"/> fails (e.g. the server rejected a
        /// cached access token whose signing key changed — surfaced as "Authentication is required").
        /// Gives the host one chance to reacquire credentials: return <c>true</c> if a fresh token was
        /// obtained and the connect should be retried once, <c>false</c> to rethrow the original error.
        /// <para>
        /// Leave this null and set <see cref="AccessTokenSource"/> for the built-in default (invalidate +
        /// retry once on auth-type failures). Set this only to override that policy.
        /// </para>
        /// </summary>
        public Func<Exception, Task<bool>>? OnConnectAuthFailedAsync { get; set; }
    }

    /// <summary>
    /// Unified client entry point for SharedMeta.
    /// Handles dispatcher creation, session management, and service resolution.
    /// Eliminates the need to write per-project setup classes.
    /// </summary>
    public class MetaClient : IAsyncDisposable, IDisposable
    {
        private readonly ClientDispatcher _dispatcher;
        private readonly MetaServiceResolver _resolver;
        private readonly Func<Exception, Task<bool>>? _onConnectAuthFailedAsync;

        /// <summary>The underlying connection.</summary>
        public IConnection Connection { get; }

        /// <summary>The client dispatcher for entity multiplexing.</summary>
        public IClientDispatcher Dispatcher => _dispatcher;

        /// <summary>The service resolver for getting typed API clients.</summary>
        public IMetaServiceResolver Resolver => _resolver;

        /// <summary>The serializer.</summary>
        public IMetaSerializer Serializer { get; }

        /// <summary>Player ID for this client session.</summary>
        public string PlayerId { get; set; }

        /// <summary>
        /// Client app version stamped on <see cref="SessionConnectRequest.ClientVersion"/> at
        /// <see cref="ConnectAsync"/>. Drives server-side <c>[MetaConfigVersion]</c> per-client
        /// resolution and (in upcoming releases) the strict-throw contract. Null = fall back to
        /// the transport's own client version, if any.
        /// </summary>
        public string? ClientAppVersion { get; set; }

        /// <summary>
        /// Client metrics reported to the server; null unless
        /// <c>MetaClientOptions.Telemetry.Reporting</c> is set. Record game metrics here and call
        /// <see cref="ClientMetrics.FlushAsync"/> on pause / quit.
        /// </summary>
        public ClientMetrics? Metrics { get; }

        /// <summary>
        /// The observer this client reports finished calls to: <c>Telemetry.CallObserver</c> and
        /// <see cref="Metrics"/> together. Pass it to hand-built query APIs
        /// (<c>new XServiceQueryApi(connection, serializer, client.CallObserver)</c>).
        /// </summary>
        public IMetaClientCallObserver? CallObserver { get; }

        /// <summary>The connection ID. Available after ConnectAsync.</summary>
        public string ConnectionId => Connection.ConnectionId;

        /// <summary>Whether the session is connected.</summary>
        public bool IsSessionConnected => _dispatcher.IsSessionConnected;

        /// <summary>
        /// True when transport reconnect attempts were exhausted while offline queue mode is enabled
        /// and the client is sleeping/probing for network recovery.
        /// </summary>
        public bool IsWaitingForNetwork => _dispatcher.IsWaitingForNetwork;

        /// <summary>
        /// Trigger an immediate reconnect attempt (e.g. from <c>OnApplicationFocus</c> or
        /// reachability change while in <see cref="ConnectionStatus.WaitingForNetwork"/>).
        /// Returns true if the session is now connected.
        /// </summary>
        public Task<bool> TryReconnectNowAsync() => _dispatcher.TryReconnectNowAsync();

        /// <summary>
        /// Scopes a <see cref="CancellationToken"/> to non-Optimistic (blocking Server) RPC calls
        /// issued on the current async flow. If neither the call nor any later call has begun
        /// transmission when the token fires, it is removed from the queue without being sent.
        /// Ignored for Optimistic calls, whose bodies already executed locally.
        /// </summary>
        public IDisposable WithCallCancellation(CancellationToken cancellationToken)
            => _dispatcher.WithCallCancellation(cancellationToken);

        /// <summary>
        /// Fired when session is superseded by a new connection with the same player ID.
        /// </summary>
        public event Action<string>? OnSessionSuperseded;

        /// <summary>
        /// 0.31.0+ Connection status changes (Connected / Reconnecting / Reconnected / Disconnected /
        /// Failed) with an optional detail message. A passthrough of the dispatcher's event so callers
        /// don't reach into <see cref="Dispatcher"/>. The framework keeps subscriptions alive across a
        /// normal transport reconnect (the resolver's API clients survive and their state is refreshed
        /// in place), so you usually don't need to re-acquire anything; subscribe here to re-acquire
        /// services after a hard reset (supersede → <see cref="RestartSessionAsync"/>, or a lost
        /// session → <c>Connected</c> with the detail "Session restarted") or to drive UI.
        /// </summary>
        public event Action<SharedMeta.Core.Transport.ConnectionStatus, string?>? OnConnectionStatusChanged;

        public MetaClient(
            IConnection connection,
            IMetaSerializer serializer,
            MetaClientOptions? options = null)
        {
            options ??= new MetaClientOptions();

            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            Serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            // Seed PlayerId from the token source when not set explicitly — UserOwned entities are
            // keyed by the player id, so it must be the authenticated id (available once a token has
            // been acquired), not a random fallback. Acquire the token before constructing the client
            // (e.g. await tokens.GetTokenAsync()) so AccessTokenSource.PlayerId is populated.
            PlayerId = options.PlayerId
                ?? options.AccessTokenSource?.PlayerId
                ?? options.Offline?.Storage?.TryGetLastPlayerId()
                ?? Guid.NewGuid().ToString("N")[..8];
            ClientAppVersion = options.ClientAppVersion;
            // Explicit hook wins; otherwise a configured token source gives the built-in default:
            // on an auth-type connect failure, invalidate the source and retry the connect once.
            _onConnectAuthFailedAsync = options.OnConnectAuthFailedAsync
                ?? (options.AccessTokenSource is { } tokenSource
                    ? ex =>
                    {
                        if (!IsAuthFailure(ex)) return Task.FromResult(false);
                        tokenSource.Invalidate();
                        return Task.FromResult(true);
                    }
                    : (Func<Exception, Task<bool>>?)null);

            var modeProvider = options.ModeProvider ?? new ExecutionModeProvider();
            var diagnostics = options.Diagnostics;

            var reporting = options.Telemetry.Reporting;
            if (reporting != null)
            {
                if (string.IsNullOrWhiteSpace(reporting.Url))
                    throw new ArgumentException("Telemetry.Reporting.Url is required.", nameof(options));
                Metrics = new ClientMetrics(reporting, reporting.Uploader ?? DefaultMetricsUploader(), serializer,
                    options.AccessTokenSource, () => ClientAppVersion,
                    () => _dispatcher?.ServerTimeTicks is long t && t > 0 ? t : DateTime.UtcNow.Ticks);
            }
            var userObserver = options.Telemetry.CallObserver;
            CallObserver = Metrics == null ? userObserver
                : userObserver == null ? Metrics
                : new CompositeCallObserver(userObserver, Metrics);
            // The caller's options object stays untouched; adapters get the combined observer.
            var adapterTelemetry = new MetaClientTelemetryOptions
            {
                CallObserver = CallObserver,
                MethodMetrics = options.Telemetry.MethodMetrics,
                Reporting = reporting,
            };
#if SHAREDMETA_CLIENT_TELEMETRY
            // Client calls join the host's ambient trace (e.g. an OpenTelemetry-instrumented .NET client).
            SharedMeta.Core.Diagnostics.MetaCallScope.AmbientTrace ??= SharedMeta.Client.Telemetry.SharedMetaClientActivities.AmbientTrace;
#endif

            _dispatcher = new ClientDispatcher(connection)
            {
                SessionHealthListener = options.SessionHealth,
                ConnectionHealthListener = options.ConnectionHealth,
                // Raw passthrough; the dispatcher resolves the MetaClientSignature.Default
                // fallback at connect time (tolerates the auto-publish running post-construction).
                ClientSignature = options.ClientSignature,
                DisableClientSignatureNegotiation = options.DisableClientSignatureNegotiation,
                SessionRecoveryHandler = options.SessionRecoveryHandler ?? new DefaultSessionRecoveryHandler(),
                // Same policy on the background-reconnect path as on the cold connect below. A token
                // typically dies while the app is suspended, so the reconnect is where it surfaces.
                AuthRecoveryHandler = _onConnectAuthFailedAsync,
            };
            if (options.ConnectionHealthOptions != null)
                _dispatcher.ConnectionHealthOptions = options.ConnectionHealthOptions;
            _dispatcher.OnSessionSuperseded += reason => OnSessionSuperseded?.Invoke(reason);
            _dispatcher.OnConnectionStatusChanged += (status, detail) => OnConnectionStatusChanged?.Invoke(status, detail);
            if (Metrics != null)
            {
                _dispatcher.OnConnectionStatusChanged += (status, _) => Metrics.OnConnectionStatus(status);
                _dispatcher.BroadcastQueueDelayObserver = Metrics.OnBroadcastQueueDelay;
            }
            _dispatcher.SnapshotPreparer = verdicts => _resolver!.PrepareSubscriptionVerdictsAsync(verdicts);
            _dispatcher.ExecutedConfigsPrefetch = (op, stateTypeName) => _resolver?.PrefetchExecutedConfigs(op, stateTypeName);
            _dispatcher.DropConnectionsHandler = () => _resolver?.ClearAllConnections();
            _dispatcher.ImmediateMode = options.ImmediateMode;
            _dispatcher.OfflineOptions = options.Offline;
            _dispatcher.Serializer = Serializer;
            if (options.PendingOnSessionLostExplicitlySet)
                _dispatcher.PendingOnSessionLost = options.PendingOnSessionLost;
            _dispatcher.RepredictHandler = (entityId, stateTypeName, methodId, payload, serverTimeTicks, crossCalls)
                => _resolver?.Repredict(entityId, stateTypeName, methodId, payload, serverTimeTicks, crossCalls) ?? false;
            _dispatcher.StateScopeLookup = stateTypeName => _resolver?.GetStateScope(stateTypeName);

            // 0.26.7+ Default connection-status logger — routes Reconnecting/Disconnected/Failed
            // transitions to MetaLog so noisy boilerplate doesn't show up in every game's startup
            // code. Game-level handlers (UI overlay, reconnect modal) compose via the multicast
            // event. Opt out via MetaClientOptions.LogConnectionStatusToMetaLog = false.
            if (options.LogConnectionStatusToMetaLog)
            {
                _dispatcher.OnConnectionStatusChanged += (status, detail) =>
                {
                    var msg = string.IsNullOrEmpty(detail)
                        ? $"Connection {status}"
                        : $"Connection {status}: {detail}";
                    switch (status)
                    {
                        case SharedMeta.Core.Transport.ConnectionStatus.Failed:
                            SharedMeta.Core.Logging.MetaLog.Error(msg);
                            break;
                        case SharedMeta.Core.Transport.ConnectionStatus.Reconnecting:
                        case SharedMeta.Core.Transport.ConnectionStatus.Disconnected:
                        case SharedMeta.Core.Transport.ConnectionStatus.WaitingForNetwork:
                            SharedMeta.Core.Logging.MetaLog.Warning(msg);
                            break;
                        default:
                            SharedMeta.Core.Logging.MetaLog.Info(msg);
                            break;
                    }
                };
            }

            _resolver = new MetaServiceResolver(
                async (entityId, stateTypeName) =>
                {
                    // Before the subscribe: a broadcast can overtake the answer with the snapshot.
                    var network = new DispatcherNetworkAdapter(_dispatcher, Serializer, entityId, () => _dispatcher.ServerTimeTicks, stateTypeName)
                    {
                        PlayerId = PlayerId,
                        Telemetry = adapterTelemetry,
                        Metrics = Metrics,
                    };
                    network.KeepBroadcasts();
                    ConnectResponse connectResponse;
                    PredictionRebuild? rebuild;
                    try
                    {
                        (connectResponse, rebuild) = await _dispatcher.SubscribeWithRebuildAsync(entityId, stateTypeName);
                    }
                    catch
                    {
                        network.Dispose();
                        throw;
                    }
                    // 0.22.0 Per-entity capability overlay from SubscribeResponse →
                    // ConnectResponse.AugmentedCapabilities. CapabilitiesGate consults this
                    // alongside session-level Capabilities at the generated *ApiClient gate.
                    network.EntityCapabilities = connectResponse.AugmentedCapabilities;
                    return new NetworkSubscribeResult
                    {
                        Network = network,
                        StateBytes = connectResponse.StateBytes,
                        OptimisticRandomBytes = connectResponse.OptimisticRandomBytes,
                        NamedRandomsBytes = connectResponse.NamedRandomsBytes,
                        ConfigVersions = connectResponse.ConfigVersions,
                        Rebuild = rebuild,
                        StartDelivery = network.StartDelivery,
                    };
                },
                Serializer,
                modeProvider,
                diagnostics,
                (entityId, stateTypeName) => _dispatcher.UnsubscribeAsync(entityId, stateTypeName)
            );
        }

        /// <summary>
        /// Convenience helper for <see cref="DownloadingConfigProvider{TConfig}"/>: maps a
        /// <see cref="MetaConfigVersion"/> to the server-issued download URL by calling
        /// <see cref="IConnection.GetConfigDownloadUrlAsync"/>, keyed by the config's
        /// <c>Type.FullName</c> and version — no state involved.
        /// </summary>
        public ConfigProvider.UrlResolverDelegate ConfigDownloadUrlResolver => Connection.GetConfigDownloadUrlAsync;

        /// <summary>
        /// Connect transport and establish session with the server. On failure, if
        /// <see cref="MetaClientOptions.OnConnectAuthFailedAsync"/> is set it is invoked once to
        /// reacquire credentials (e.g. a cached token rejected because the server's signing key changed)
        /// and the connect is retried a single time.
        /// </summary>
        /// <remarks>
        /// Completing without an exception does not always mean online. With
        /// <see cref="OfflineQueueOptions.Storage"/> and <see cref="OfflineQueueOptions.WaitForNetworkOnExhaustedReconnect"/>
        /// set, a transient server failure while re-subscribing entities that have a persisted offline WAL
        /// leaves the client in <see cref="ConnectionStatus.WaitingForNetwork"/> with
        /// <see cref="IsSessionConnected"/> = <c>false</c>; the WAL stays on disk and is sent on the next reconnect.
        /// The same holds for a call made in <see cref="ConnectionStatus.WaitingForNetwork"/> whose attempt
        /// ends waiting again. Check <see cref="IsSessionConnected"/> after the call.
        /// <para>
        /// Throws <see cref="MetaSessionConnectException"/> with the reason when the server refuses the session.
        /// </para>
        /// <para>
        /// Throws <see cref="OfflineWalDrainException"/> when progress saved by a previous app build
        /// could not be sent after <see cref="OfflineQueueOptions.DrainAttempts"/> attempts. It is kept;
        /// <see cref="DiscardOfflineProgressAsync"/> lets the player continue without it.
        /// </para>
        /// </remarks>
        public Task ConnectAsync() => ConnectAsync(CancellationToken.None);

        /// <summary>
        /// Connect transport and establish session with the server, honoring
        /// <paramref name="cancellationToken"/> between connect phases.
        /// </summary>
        /// <remarks>
        /// Can complete without an exception and without a session, in
        /// <see cref="ConnectionStatus.WaitingForNetwork"/>, as described on <see cref="ConnectAsync()"/>.
        /// </remarks>
        public async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await WaitForAbandonedConnectAsync(cancellationToken);
            try
            {
                await ConnectCoreAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (_onConnectAuthFailedAsync != null && !cancellationToken.IsCancellationRequested)
            {
                bool retry = false;
                try { retry = await _onConnectAuthFailedAsync(ex); }
                catch (Exception hookEx)
                {
                    SharedMeta.Core.Logging.MetaLog.Warning("[MetaClient] OnConnectAuthFailedAsync threw: " + hookEx.Message);
                }
                if (!retry) throw; // rethrow the original connect failure

                cancellationToken.ThrowIfCancellationRequested();
                SharedMeta.Core.Logging.MetaLog.Info("[MetaClient] Reauthenticated after connect failure — retrying connect once.");
                // Reconnect the transport so a provider-sourced token is re-read with the fresh
                // credentials (SignalR reads the token at the handshake), then retry the session connect.
                try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
                cancellationToken.ThrowIfCancellationRequested();
                await ConnectCoreAsync(cancellationToken);
            }
        }

        private async Task ConnectCoreAsync(CancellationToken cancellationToken = default)
        {
            if (!_dispatcher.IsWaitingForNetwork && !_dispatcher.IsRecovering)
            {
                await ConnectNewSessionAsync(cancellationToken);
                return;
            }

            // The client may be connecting by itself or sending the queue right now; a second new
            // session would replace the first one.
            await BlockRecoveryAsync(cancellationToken);
            try
            {
                if (_dispatcher.IsSessionConnected && Connection.IsConnected) return;
                if (!Connection.IsConnected)
                    await Connection.ConnectAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (!await _dispatcher.TryResumeLostSessionAsync())
                    await ConnectNewSessionAsync(cancellationToken);
            }
            finally
            {
                _dispatcher.UnblockRecovery();
            }
        }

        private async Task BlockRecoveryAsync(CancellationToken cancellationToken = default)
        {
            if (!await _dispatcher.TryBlockRecoveryAsync(TimeSpan.FromSeconds(30), cancellationToken))
                throw new TimeoutException("A reconnect attempt is still running.");
        }

        /// <summary>
        /// Queues the calls saved in the offline storage for the session about to start. Calls saved
        /// by another app build are sent here, under that build's signature.
        /// </summary>
        private async Task LoadSavedCallsAsync(CancellationToken cancellationToken)
        {
            var offline = _dispatcher.OfflineOptions;
            if (offline?.Storage is not { IsAvailable: true } storage) return;

            var header = storage.LoadHeader(PlayerId);
            var walEntries = storage.LoadWalEntries(PlayerId);
            if (walEntries.Count == 0) return;

            var effectiveSig = GetEffectiveClientSignature();
            var curSigHash = effectiveSig?.SignatureHash ?? 0UL;
            var checkpoints = storage.LoadAllCheckpoints(PlayerId);
            header ??= TryRecoverMissingWalHeader(storage, walEntries, checkpoints, effectiveSig, curSigHash);
            var versionMatch = header != null
                && header.ClientSignatureHash == curSigHash
                && string.Equals(header.ClientAppVersion ?? "", ClientAppVersion ?? "", StringComparison.Ordinal);

            cancellationToken.ThrowIfCancellationRequested();
            if (versionMatch)
            {
                _dispatcher.InitializeFromOfflineStorage(
                    header, walEntries, checkpoints, ClientAppVersion, enterWaitingForNetwork: false);
                return;
            }

            DropExpiredCalls(offline, storage, walEntries);
            for (int attempt = 1; ; attempt++)
            {
                OfflineWalDrainException? failure;
                var unsent = walEntries.Count;
                try
                {
                    failure = await OfflineWalDrainer.DrainAsync(
                        Connection,
                        Serializer,
                        storage,
                        PlayerId,
                        header ?? new OfflineWalHeader { PlayerId = PlayerId },
                        walEntries,
                        offline.VersionMismatchPolicy,
                        offline.SyncListener,
                        _dispatcher.IsTransientError);
                }
                finally
                {
                    // Calls this attempt settled must not be reported as dropped again by the next connect.
                    if (walEntries.Count > 0 && walEntries.Count < unsent)
                        storage.RewriteWalEntries(PlayerId, walEntries);
                }
                if (failure == null) return;
                if (!failure.ServerResponded || attempt >= offline.DrainAttempts) throw failure;

                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                if (!Connection.IsConnected)
                    await Connection.ConnectAsync();
            }
        }

        // Past MaxWalAge the server may have forgotten that it applied a call and would run it again.
        private void DropExpiredCalls(OfflineQueueOptions offline, IOfflineStorage storage, List<OfflineWalEntry> walEntries)
        {
            if (offline.MaxWalAge is not { } maxAge || maxAge <= TimeSpan.Zero) return;
            var cutoffTicks = DateTime.UtcNow.Ticks - maxAge.Ticks;
            var expired = walEntries.RemoveAll(e => e.CreatedAtUtcTicks > 0 && e.CreatedAtUtcTicks < cutoffTicks);
            if (expired == 0) return;

            // With no entry left the drainer clears the files.
            if (walEntries.Count > 0)
                storage.RewriteWalEntries(PlayerId, walEntries);
            try { offline.SyncListener?.OnWalExpired(expired); }
            catch (Exception ex) { SharedMeta.Core.Logging.MetaLog.Error($"[MetaClient] OfflineSyncListener.OnWalExpired threw: {ex.Message}", ex); }
        }

        private async Task ConnectNewSessionAsync(CancellationToken cancellationToken)
        {
            bool wasWaitingForNetwork = _dispatcher.IsWaitingForNetwork;
#if SHAREDMETA_CLIENT_TELEMETRY
            SharedMeta.Client.Telemetry.SharedMetaClientMeters.ConnectionStateTransition.Add(1,
                new KeyValuePair<string, object?>("from", "disconnected"),
                new KeyValuePair<string, object?>("to", "connecting"));
            using var __connActivity = SharedMeta.Client.Telemetry.SharedMetaClientActivities.Source.StartActivity(
                SharedMeta.Client.Telemetry.SharedMetaClientActivities.SpanClientConnect);
#endif
            long connectStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Connection.IsConnected)
                    await Connection.ConnectAsync();
                if (cancellationToken.IsCancellationRequested)
                {
                    try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                _dispatcher.PlayerId = PlayerId;

                await LoadSavedCallsAsync(cancellationToken);
                var pendingRecovery = _dispatcher.GetPendingRecovery();

                cancellationToken.ThrowIfCancellationRequested();

                // 0.24.0+ Fresh app launch — explicit StartNew; server allocates the SessionId.
                // Pass Guid.Empty + Mode=StartNew so dispatcher's default-mode logic doesn't
                // misclassify the seed Guid as a resume attempt.
                var sessionResult = await _dispatcher.ConnectSessionAsync(Guid.Empty, 0, ClientAppVersion, SessionConnectMode.StartNew, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    try { await Connection.GracefulDisconnectAsync(); } catch { /* best effort */ }
                    try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                // The catch below records connecting → failed for this throw too.
                if (!sessionResult.Success)
                    throw new MetaSessionConnectException(sessionResult.FailureReason, sessionResult.Error);

                if (pendingRecovery != null)
                    await _dispatcher.CompleteOnlineBootWalDrainAsync(pendingRecovery);
                if (wasWaitingForNetwork && _dispatcher.IsSessionConnected)
                    _dispatcher.ReportRecovered("Connected");
#if SHAREDMETA_CLIENT_TELEMETRY
                SharedMeta.Client.Telemetry.SharedMetaClientMeters.ConnectionStateTransition.Add(1,
                    new KeyValuePair<string, object?>("from", "connecting"),
                    new KeyValuePair<string, object?>("to", "connected"));
#endif
                Metrics?.OnColdConnect(true, ElapsedMs(connectStart));
            }
            catch
            {
                if (!_dispatcher.IsSessionConnected && !_dispatcher.IsWaitingForNetwork && Connection.IsConnected)
                {
                    try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
                }
#if SHAREDMETA_CLIENT_TELEMETRY
                SharedMeta.Client.Telemetry.SharedMetaClientMeters.ConnectionStateTransition.Add(1,
                    new KeyValuePair<string, object?>("from", "connecting"),
                    new KeyValuePair<string, object?>("to", "failed"));
#endif
                Metrics?.OnColdConnect(false, ElapsedMs(connectStart));
                throw;
            }
        }

        private static double ElapsedMs(long startTimestamp)
            => (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        private static IClientMetricsUploader DefaultMetricsUploader()
        {
#if !NETSTANDARD2_1 && !UNITY_5_3_OR_NEWER
            return new HttpClientMetricsUploader();
#else
            throw new ArgumentException(
                "Telemetry.Reporting.Uploader is required on this platform — UnityClientMetricsUploader " +
                "for a Unity client, or your own IClientMetricsUploader.");
#endif
        }

        // Does this connect failure look like the server rejecting the token (vs. a network error)?
        // Gates the built-in auto-reauth so a transient outage doesn't trigger a relogin. Reached on
        // the cold-connect path, where the rejection arrives as a thrown exception rather than the
        // structured SessionConnectFailureReason the reconnect path can read.
        // IdentityUnknown is excluded: reacquiring for the same PlayerId can't help (the account is
        // gone), and a full re-login yields a new PlayerId this client was built with the old one of —
        // the caller has to rebuild the connection and client.
        private static bool IsAuthFailure(Exception ex)
        {
            if (ex is MetaSessionConnectException sce)
                return sce.FailureReason == SessionConnectFailureReason.AuthenticationRequired;
            return SharedMeta.Core.Auth.AuthFailureHeuristic.LooksLikeAuthFailure(ex);
        }

        private MetaClientSignature? GetEffectiveClientSignature()
            => _dispatcher.ClientSignature
               ?? (!_dispatcher.DisableClientSignatureNegotiation ? ClientSignatureDefault.Value : null);

        /// <summary>
        /// Reconstructs <see cref="OfflineWalHeader"/> when sudden power loss wiped an un-fsynced
        /// <c>header.bin</c> while <c>wal.bin</c> survived: recovers <c>ClientInstanceId</c> from
        /// WAL v2 entries and build metadata from the latest persisted checkpoint (or the current
        /// build when no checkpoint exists).
        /// </summary>
        private OfflineWalHeader? TryRecoverMissingWalHeader(
            IOfflineStorage storage,
            List<OfflineWalEntry> walEntries,
            List<OfflineEntityCheckpoint> checkpoints,
            MetaClientSignature? currentSignature,
            ulong currentSignatureHash)
        {
            Guid recoveredInstanceId = Guid.Empty;
            long maxCounter = 0;
            long maxServerTicks = 0;
            for (int i = 0; i < walEntries.Count; i++)
            {
                var e = walEntries[i];
                if (e.CallCounter > maxCounter) maxCounter = e.CallCounter;
                if (e.ServerTimeTicks > maxServerTicks) maxServerTicks = e.ServerTimeTicks;
                if (e.ClientInstanceId != Guid.Empty) recoveredInstanceId = e.ClientInstanceId;
            }

            OfflineEntityCheckpoint? latestCp = null;
            for (int i = 0; i < checkpoints.Count; i++)
            {
                var cp = checkpoints[i];
                if (latestCp == null || cp.SavedUtcTicks >= latestCp.SavedUtcTicks)
                    latestCp = cp;
            }

            if (recoveredInstanceId == Guid.Empty && latestCp == null)
                return null;

            var sigHash = latestCp?.ClientSignatureHash ?? currentSignatureHash;
            var appVer = latestCp != null ? latestCp.ClientAppVersion : ClientAppVersion;
            var matchesCurrent = sigHash == currentSignatureHash
                && string.Equals(appVer ?? "", ClientAppVersion ?? "", StringComparison.Ordinal);

            byte[]? sigBytes = null;
            if (matchesCurrent && currentSignature != null)
            {
                try { sigBytes = Serializer.Pack(currentSignature).ToArray(); }
                catch { /* best effort */ }
            }

            var recovered = new OfflineWalHeader
            {
                ClientInstanceId = recoveredInstanceId != Guid.Empty ? recoveredInstanceId : Guid.NewGuid(),
                LastCallCounter = maxCounter,
                PlayerId = PlayerId,
                ClientAppVersion = appVer,
                ClientSignatureHash = sigHash,
                ClientSignatureBytes = sigBytes,
                LastServerTimeTicks = latestCp is { LastServerTimeTicks: > 0 } ? latestCp.LastServerTimeTicks : maxServerTicks,
                SavedUtcTicks = latestCp is { SavedUtcTicks: > 0 } ? latestCp.SavedUtcTicks : DateTime.UtcNow.Ticks,
            };

            if (matchesCurrent)
            {
                try { storage.SaveHeader(PlayerId, recovered); }
                catch { /* best effort */ }
            }

            return recovered;
        }

        /// <summary>
        /// Cold offline-first boot: immediately hydrates local state from persisted checkpoints and
        /// WAL without waiting for network I/O, and starts background reconnect probes in
        /// <see cref="ConnectionStatus.WaitingForNetwork"/>.
        /// </summary>
        public Task<OfflineConnectResult> StartOfflineFirstAsync()
        {
            var offline = _dispatcher.OfflineOptions;
            var storage = offline?.Storage;
            if (storage is not { IsAvailable: true })
                return Task.FromResult(OfflineConnectResult.NoOfflineCache);

            _dispatcher.PlayerId = PlayerId;
            var effectiveSig = GetEffectiveClientSignature();
            var curSigHash = effectiveSig?.SignatureHash ?? 0UL;

            var header = storage.LoadHeader(PlayerId);
            var walEntries = storage.LoadWalEntries(PlayerId);
            var allCheckpoints = storage.LoadAllCheckpoints(PlayerId);
            if (walEntries.Count > 0)
            {
                header ??= TryRecoverMissingWalHeader(storage, walEntries, allCheckpoints, effectiveSig, curSigHash);
                var versionMatch = header != null
                    && header.ClientSignatureHash == curSigHash
                    && string.Equals(header.ClientAppVersion ?? "", ClientAppVersion ?? "", StringComparison.Ordinal);

                if (!versionMatch)
                {
                    if (offline!.VersionMismatchPolicy == WalVersionMismatchPolicy.DrainWithOldSignature)
                        return Task.FromResult(OfflineConnectResult.RequiresOnlineDrainForUpgrade);

                    storage.ClearWalAndHeader(PlayerId);
                    storage.DeleteAllCheckpoints(PlayerId);
                    try { offline.SyncListener?.OnWalDiscardedVersionMismatch("WalVersionMismatchPolicy.Discard", walEntries.Count); }
                    catch (Exception ex) { SharedMeta.Core.Logging.MetaLog.Error($"[MetaClient] OfflineSyncListener.OnWalDiscardedVersionMismatch threw: {ex.Message}", ex); }
                    return Task.FromResult(OfflineConnectResult.NoOfflineCache);
                }
            }

            var compatibleCheckpoints = new List<OfflineEntityCheckpoint>(allCheckpoints.Count);
            foreach (var cp in allCheckpoints)
            {
                if (cp.ClientSignatureHash == curSigHash
                    && string.Equals(cp.ClientAppVersion ?? "", ClientAppVersion ?? "", StringComparison.Ordinal))
                {
                    compatibleCheckpoints.Add(cp);
                }
            }

            if (compatibleCheckpoints.Count == 0)
                return Task.FromResult(OfflineConnectResult.NoOfflineCache);

            _dispatcher.InitializeFromOfflineStorage(
                header,
                walEntries,
                compatibleCheckpoints,
                ClientAppVersion,
                enterWaitingForNetwork: true);

            // Kick off an immediate non-blocking background reconnect probe so connectivity
            // is picked up as soon as the network is available without blocking cold boot.
            _ = ReconnectAfterAbandonedConnectAsync();

            return Task.FromResult(OfflineConnectResult.Offline);
        }

        // Ends when no connect attempt given up by ConnectOrStartOfflineAsync uses the connection. The
        // end of such an attempt closes the connection, also one dialled meanwhile.
        private Task _abandonedConnect = Task.CompletedTask;

        private async Task WaitForAbandonedConnectAsync(CancellationToken cancellationToken)
        {
            var abandoned = _abandonedConnect;
            if (abandoned.IsCompleted) return;
            // Bounded: a transport that never finishes must not make the client unusable.
            await Task.WhenAny(abandoned, Task.Delay(TimeSpan.FromSeconds(30), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }

        private async Task ReconnectAfterAbandonedConnectAsync()
        {
            if (!_abandonedConnect.IsCompleted)
            {
                // The periodic probe and the game's TryReconnectNowAsync must not dial either. Not
                // blocked here when the abandoned attempt itself holds the block.
                var blocked = await _dispatcher.TryBlockRecoveryAsync(TimeSpan.Zero);
                try { await WaitForAbandonedConnectAsync(CancellationToken.None); }
                finally { if (blocked) _dispatcher.UnblockRecovery(); }
            }
            await _dispatcher.TryReconnectNowAsync();
        }

        private async Task AbandonConnectAsync(Task connectTask)
        {
            try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
            try { await connectTask; } catch { /* cancelled */ }
        }

        /// <summary>
        /// Attempts an online <see cref="ConnectAsync(CancellationToken)"/> bounded by
        /// <paramref name="connectTimeout"/> (default 8 seconds), cancelling the connect attempt
        /// and falling back cleanly to <see cref="StartOfflineFirstAsync"/> on timeout or transient
        /// network failure.
        /// </summary>
        public async Task<OfflineConnectResult> ConnectOrStartOfflineAsync(TimeSpan? connectTimeout = null)
        {
            var timeout = connectTimeout ?? TimeSpan.FromSeconds(8);
            using var timeoutCts = new CancellationTokenSource();
            try
            {
                var connectTask = ConnectAsync(timeoutCts.Token);
                if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
                {
                    var delayTask = Task.Delay(timeout, timeoutCts.Token);
                    var completed = await Task.WhenAny(connectTask, delayTask);
                    if (completed != connectTask)
                    {
                        timeoutCts.Cancel();
                        // Usually done at once, but over a dead network a polling transport waits for
                        // its request timeout, and the player has already waited for connectTimeout.
                        _abandonedConnect = Task.WhenAll(_abandonedConnect, AbandonConnectAsync(connectTask));
                        await Task.WhenAny(_abandonedConnect, Task.Delay(500));
                        return await StartOfflineFirstAsync();
                    }
                    timeoutCts.Cancel(); // stop the delay timer
                }
                await connectTask;
                // CompleteOnlineBootWalDrainAsync may have transitioned cleanly into WaitingForNetwork
                // on a transient subscribe failure (with WAL already loaded and queued for retry).
                if (!IsSessionConnected && IsWaitingForNetwork)
                    return OfflineConnectResult.Offline;
                return OfflineConnectResult.Online;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                return await StartOfflineFirstAsync();
            }
            catch (Exception ex) when (_dispatcher.IsTransientError(ex))
            {
                return await StartOfflineFirstAsync();
            }
        }

        /// <summary>
        /// Captures local state checkpoints for all currently subscribed eligible entities (online
        /// and offline) and fsyncs the offline WAL to disk. Call from <c>OnApplicationPause(true)</c>
        /// and <c>OnApplicationQuit()</c>. Entities changed by pending calls that are not journaled
        /// (methods without <c>Idempotent = true</c>, or calls that change a Shared/Global entity without
        /// a short enough <see cref="OfflineQueueOptions.MaxWalAge"/>) are skipped with a warning.
        /// <para>
        /// Runs synchronously (including <c>fsync</c>) on the calling thread and returns a completed
        /// <see cref="Task"/> so mobile OS pause/quit hooks finish persisting before suspension.
        /// </para>
        /// </summary>
        public Task SaveOfflineCheckpointsAsync()
        {
            var storage = _dispatcher.OfflineOptions?.Storage;
            if (storage is not { IsAvailable: true })
                return Task.CompletedTask;

            var effectiveSig = GetEffectiveClientSignature();
            var checkpoints = _resolver.CaptureLocalCheckpoints(
                _dispatcher.EvaluateLocalCheckpointEligibility,
                effectiveSig?.SignatureHash ?? 0UL,
                ClientAppVersion,
                _dispatcher.ServerTimeTicks);

            foreach (var cp in checkpoints)
                storage.SaveCheckpoint(PlayerId, cp);

            _dispatcher.FlushOfflineStorage(flushToDisk: true, allowDeleteHeaderWhenEmpty: true);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Flushes and fsyncs pending offline WAL bytes to disk, or deletes <c>wal.bin</c> and the
        /// ephemeral <c>header.bin</c> (<c>ClientInstanceId</c>) when no unsettled calls remain.
        /// <para>
        /// Runs synchronously (including <c>fsync</c>) on the calling thread and returns a completed
        /// <see cref="Task"/>.
        /// </para>
        /// </summary>
        public Task FlushOfflineStorageAsync()
        {
            _dispatcher.FlushOfflineStorage(flushToDisk: true, allowDeleteHeaderWhenEmpty: true);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Gives up the offline progress that has not reached the server: deletes the saved calls and
        /// checkpoints from <see cref="OfflineQueueOptions.Storage"/>, whichever app build wrote them,
        /// and fails every queued call. Cannot be undone. Calls the server applied before stay applied.
        /// <para>
        /// Ends the current session and drops every entity connection, as
        /// <see cref="RestartSessionAsync"/> does. Call <see cref="ConnectAsync()"/> afterwards and get
        /// the services again; their state comes from the server.
        /// </para>
        /// <para>
        /// <see cref="IOfflineSyncListener.OnWalEntryDropped"/> is called for each saved call. Throws
        /// <see cref="System.IO.IOException"/> when the storage could not delete them: they would be
        /// sent by the next connect, so call this again first. Does nothing without
        /// <see cref="MetaClientOptions.Offline"/>.
        /// </para>
        /// </summary>
        /// <returns>The number of saved calls dropped; calls that were only in memory are not counted.</returns>
        public async Task<int> DiscardOfflineProgressAsync()
        {
            if (_dispatcher.OfflineOptions == null) return 0;

            // The connection goes down first, so that a recovery in progress ends instead of
            // sending the calls being dropped, and none can start until they are gone.
            await DisconnectBestEffortAsync();
            var recoveryBlocked = await _dispatcher.TryBlockRecoveryAsync(TimeSpan.FromSeconds(5));
            try
            {
                if (Connection.IsConnected)
                    await DisconnectBestEffortAsync();
                try
                {
                    return _dispatcher.DropOfflineProgress(PlayerId, "Discarded by DiscardOfflineProgressAsync");
                }
                finally
                {
                    _resolver.ClearAllConnections();
                }
            }
            finally
            {
                if (recoveryBlocked) _dispatcher.UnblockRecovery();
            }
        }

        // Over a dead network a polling transport waits for its request timeout here.
        private async Task DisconnectBestEffortAsync()
        {
            async Task DisconnectCoreAsync()
            {
                try { if (Connection.IsConnected) await Connection.GracefulDisconnectAsync(); } catch { /* best effort */ }
                try { await Connection.DisconnectAsync(); } catch { /* best effort */ }
            }
            await Task.WhenAny(DisconnectCoreAsync(), Task.Delay(TimeSpan.FromSeconds(3)));
        }

        /// <summary>
        /// Attempt to resume the current session after a connection issue.
        /// Reconnects the transport if needed, then re-establishes the session
        /// with the same sessionId — server returns missed packets and re-subscribes entities.
        /// Use this for "try again" scenarios (metro/tunnel, temporary network loss).
        /// Throws on failure — caller can fall back to <see cref="RestartSessionAsync"/> if needed.
        /// </summary>
        public async Task ResumeSessionAsync()
        {
            var recovering = _dispatcher.IsRecovering;
            await BlockRecoveryAsync();
            try
            {
                if (recovering && _dispatcher.IsSessionConnected && Connection.IsConnected) return;
                if (!Connection.IsConnected)
                {
                    await Connection.ConnectAsync();
                }

                await _dispatcher.ResumeSessionAsync();
            }
            finally
            {
                _dispatcher.UnblockRecovery();
            }
        }

        /// <summary>
        /// Restart session after supersede. Clears all state, reconnects session.
        /// After this, re-subscribe to entities as if connecting from scratch.
        /// <para>
        /// Calls saved in <see cref="OfflineQueueOptions.Storage"/> and not yet confirmed are sent
        /// first, as on <see cref="ConnectAsync()"/> and with the same outcomes: the client can end in
        /// <see cref="ConnectionStatus.WaitingForNetwork"/>. The tasks of queued calls fail either way.
        /// To drop the saved calls instead, use <see cref="DiscardOfflineProgressAsync"/>.
        /// </para>
        /// </summary>
        public async Task RestartSessionAsync()
        {
            // The client may be opening a session by itself. Without its connection that ends soon.
            if (_dispatcher.IsRecovering) await DisconnectBestEffortAsync();
            await BlockRecoveryAsync();
            try
            {
                await RestartSessionCoreAsync();
            }
            finally
            {
                _dispatcher.UnblockRecovery();
            }
        }

        private async Task RestartSessionCoreAsync()
        {
            _resolver.ClearAllConnections();
            _dispatcher.ResetForRestart();

            if (!Connection.IsConnected)
            {
                await Connection.ConnectAsync();
            }

            _dispatcher.PlayerId = PlayerId;
            await LoadSavedCallsAsync(CancellationToken.None);
            var pendingRecovery = _dispatcher.GetPendingRecovery();
            // Empty id + explicit StartNew. Passing a fresh Guid instead made the dispatcher's
            // mode default pick Resume (any non-empty id resumes), and the server answers
            // SessionUnknown for an id it has never issued — so this method could not succeed
            // against a healthy server at all.
            var sessionResult = await _dispatcher.ConnectSessionAsync(
                Guid.Empty, 0, ClientAppVersion, SessionConnectMode.StartNew);

            if (!sessionResult.Success)
            {
                throw new InvalidOperationException($"Failed to restart session: {sessionResult.Error}");
            }
            if (pendingRecovery != null)
                await _dispatcher.CompleteOnlineBootWalDrainAsync(pendingRecovery);
        }

        /// <summary>
        /// Enable or disable deep desync detection for this session.
        /// Requires server to have AllowDebugApi = true in MetaTransportOptions.
        /// </summary>
        public async Task<bool> SetDeepDesyncAsync(bool enabled)
        {
            var result = await Connection.SetDebugOptionsAsync(new Core.Transport.DebugOptionsRequest
            {
                DeepDesyncEnabled = enabled
            });

            // Adopt it only once the server has answered: the two sides must start tracking on the
            // same call, or the client builds patch trees for calls nobody hashed. Calls already in
            // flight are unaffected — they captured the old verdict and will be skipped.
            if (result)
                _dispatcher.ApplyDeepDesyncVerdict(enabled);

            return result;
        }

        /// <summary>
        /// Get a typed API client for an entity.
        /// </summary>
        public Task<TApiClient> GetServiceAsync<TApiClient>(string entityId) where TApiClient : class
        {
            return _resolver.GetServiceAsync<TApiClient>(entityId);
        }

        /// <summary>
        /// Synchronous, allocation-free accessor for an already-resolved API client (true when the
        /// entity is subscribed and the client was already created via <see cref="GetServiceAsync{TApiClient}"/>;
        /// otherwise false). Never subscribes or allocates a Task — use on hot paths.
        /// </summary>
        public bool TryGetService<TApiClient>(string entityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TApiClient? api) where TApiClient : class
        {
            return _resolver.TryGetService(entityId, out api);
        }

        /// <summary>
        /// Raised after an entity's connection was dropped and its API clients disposed — an
        /// explicit disconnect, or the session restart that follows a supersede. Nothing
        /// re-subscribes automatically, so this is where game code restores its entities.
        /// Arguments are the entity id and the connection's state type.
        /// </summary>
        public event Action<string, Type>? ConnectionInvalidated
        {
            add => _resolver.ConnectionInvalidated += value;
            remove => _resolver.ConnectionInvalidated -= value;
        }

        /// <summary>
        /// A handle to <typeparamref name="TApiClient"/> on <paramref name="entityId"/> that stays
        /// valid across disconnects and session restarts — it resolves through the resolver on each
        /// access instead of caching a client that a teardown would dispose. Safe to register in a
        /// DI container for the process lifetime.
        /// </summary>
        public MetaRef<TApiClient> Ref<TApiClient>(string entityId) where TApiClient : class
            => new MetaRef<TApiClient>(_resolver, entityId);

        /// <summary>
        /// A handle bound to this client's <see cref="PlayerId"/> rather than a fixed id, so it
        /// follows the player across a relogin. The UserOwned counterpart of
        /// <see cref="Ref{TApiClient}(string)"/>; resolvable before login, usable after it.
        /// </summary>
        public MetaRef<TApiClient> PlayerRef<TApiClient>() where TApiClient : class
            => new MetaRef<TApiClient>(_resolver, () => PlayerId);

        /// <summary>
        /// Get current state for a connected entity.
        /// </summary>
        public TState GetState<TState>(string entityId) where TState : class, ISharedState
        {
            return _resolver.GetState<TState>(entityId);
        }

        /// <summary>
        /// Non-throwing <see cref="GetState{TState}"/> — false when the entity isn't subscribed.
        /// Use it anywhere state is polled on a loop: the connection can be torn down between two
        /// reads, and a guard done separately either duplicates the lookup or races it.
        /// </summary>
        public bool TryGetState<TState>(string entityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TState? state)
            where TState : class, ISharedState
        {
            return _resolver.TryGetState(entityId, out state);
        }

        /// <summary>
        /// Get the resolved config for a connected entity.
        /// Returns null if the entity is not connected or has no config.
        /// </summary>
        public TConfig? GetEntityConfig<TConfig>(string entityId) where TConfig : class
        {
            return _resolver.GetEntityConfig<TConfig>(entityId);
        }

        /// <summary>
        /// Debug/dev command: wipe every registered config provider's cache (e.g. the on-disk
        /// <see cref="FileConfigCache{TConfig}"/>). The next entity subscribe re-downloads the
        /// config. Use after re-publishing a config under the same version during development —
        /// the version-keyed cache would otherwise serve the stale copy. Safe to call anytime;
        /// no-op when no clearable config provider is registered.
        /// </summary>
        public void ClearConfigCaches() => _resolver.ClearConfigCaches();

        /// <summary>
        /// 0.20.3: read-only snapshot of every currently subscribed entity for debug
        /// inspection. See <see cref="MetaServiceResolver.GetSubscribedEntities"/>.
        /// </summary>
        public IReadOnlyList<SubscribedEntityInfo> GetSubscribedEntities()
            => _resolver.GetSubscribedEntities();

        /// <summary>
        /// 0.20.3: human-readable one-liner per subscribed entity (id, state type, pinned
        /// config, locally-registered services). Format is debug-only; do not parse.
        /// </summary>
        public string DescribeSubscriptions() => _resolver.DescribeSubscriptions();

        public async ValueTask DisposeAsync()
        {
            Metrics?.Dispose();
            _resolver.Dispose();
            _dispatcher.Dispose();

            // Graceful disconnect tells the server to clean up immediately (no saved subscriptions)
            try
            {
                if (Connection.IsConnected)
                    await Connection.GracefulDisconnectAsync();
            }
            catch
            {
                // Best-effort — connection may already be lost
            }

            await Connection.DisconnectAsync();
            Connection.Dispose();
        }

        public void Dispose()
        {
            Metrics?.Dispose();
            _resolver.Dispose();
            _dispatcher.Dispose();
            Connection.Dispose();
        }

#if !NETSTANDARD2_1
        // One client for the process: a new HttpClient per login leaves a socket in TIME_WAIT
        // each time, which a bot swarm logging in runs out of.
        private static readonly HttpClient LoginHttp = new();

        /// <summary>
        /// Authenticate with the server using a DeviceId.
        /// Returns a login result with JWT token and PlayerId.
        /// Not available on netstandard2.1 (Unity) — use platform-specific HTTP instead.
        /// </summary>
        /// <param name="authUrl">Auth endpoint URL (e.g., "http://localhost:5100/meta/auth").</param>
        /// <param name="deviceId">Unique device identifier.</param>
        public static async Task<MetaLoginResult> LoginAsync(string authUrl, string deviceId)
        {
            var response = await LoginHttp.PostAsJsonAsync(
                $"{authUrl.TrimEnd('/')}/login",
                new { DeviceId = deviceId });
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<MetaLoginResult>();
            return result ?? throw new InvalidOperationException("Login returned null response");
        }
#endif
    }

    public static class MetaClientExt
    {
        public static void RegisterDownloadingConfigProvider<TConfig>(
            this MetaClient client
            , Func<string, Task<byte[]>> downloader
            , ConfigProvider.UrlResolverDelegate? urlResolver = null
            , IMetaSerializer? serializer = null
            , IClientMetaConfigCache<TConfig>? cache = null
            , string configCacheDir = "./config-cache"
        )
        where TConfig : class
        {
            serializer ??= client.Serializer;
            client.Resolver.RegisterConfigProvider(
                ConfigProvider.Downloading(
                    urlResolver : urlResolver ?? client.ConfigDownloadUrlResolver
                    , downloader : downloader
                    , serializer : serializer
                    , cache: cache ?? new FileConfigCache<TConfig>(configCacheDir, serializer)
                )
            );
        }
    }

}
