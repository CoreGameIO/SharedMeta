using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.Debug.Mux;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Permissions;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Transport.HttpPolling;
using SharedMeta.Transport.SignalR;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Every transport carries every call and every kind of push, over a real web server.</summary>
[Collection(TestClusterCollection.Name)]
public class TransportWireTests
{
    private readonly TestClusterFixture _fixture;

    public TransportWireTests(TestClusterFixture fixture) => _fixture = fixture;

    [Theory(Timeout = 60_000)]
    [InlineData("polling")]
    [InlineData("signalr")]
    [InlineData("mux")]
    [InlineData("mux-batched")]
    [InlineData("in-process")]
    public async Task EveryCallAndPushGetsThrough(string transport)
    {
        var hubCalls = new HubCalls();
        await using var host = await WireHost.StartAsync(_fixture, services: s => s
            .AddSingleton<IConfigDownloadUrlResolver, Urls>()
            .AddSingleton<IConfigVersionResolutionSource, Versions>()
            .Configure<HubOptions>(o => o.AddFilter(hubCalls)));
        await using var channel = new MuxChannel(host.BaseUrl + "/meta-mux", enableBatching: transport == "mux-batched");
        if (transport.StartsWith("mux")) await channel.StartAsync();
        IConnection connection = transport switch
        {
            "polling" => new HttpPollingConnection(new HttpPollingConnectionOptions { ServerUrl = host.BaseUrl + "/meta" }),
            "signalr" => new SignalRConnection(host.BaseUrl + "/meta-hub"),
            "in-process" => new InProcessServer(_fixture.CreateHandlerFactory(), new Urls(), new Versions()).CreateConnection(),
            _ => channel.CreateConnection(),
        };
        var playerId = $"wire_{transport}_{Guid.NewGuid():N}";
        await using var player = new TestClientSetup(connection, playerId);
        await player.ConnectAsync();

        var entityId = $"wire_{Guid.NewGuid():N}";
        var api = await player.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await api.AddValueAsync(5, 1);
        Assert.Equal(5, player.CreateResolver().GetState<CounterState>(entityId).Sum);
        Assert.InRange(player.MetaClient.ServerTimeTicks, DateTime.UtcNow.AddMinutes(-1).Ticks, DateTime.UtcNow.AddMinutes(1).Ticks);
        Assert.Equal(transport is "signalr" or "mux", hubCalls.Methods.ContainsKey("RpcCall"));
        Assert.Equal(transport == "mux-batched", hubCalls.Methods.ContainsKey("BatchRpcCall"));
        Assert.Equal(5, await new CounterServiceQueryApi(connection, player.Serializer).EntityApi(entityId).PeekSumAsync());

        var version = await connection.ResolveStatelessConfigVersionAsync("Prices", "1.2.3");
        Assert.Equal((true, 1, 2, 3), (version.Found, version.Major, version.Minor, version.Patch));
        Assert.False((await connection.ResolveStatelessConfigVersionAsync("Unknown", "1.2.3")).Found);
        Assert.Equal("Prices/1.2.3", await connection.GetConfigDownloadUrlAsync("Prices", new MetaConfigVersion(1, 2, 3)));

        await using var other = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), "wire_other_" + Guid.NewGuid().ToString("N"));
        await other.ConnectAsync();
        var otherApi = await other.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await otherApi.AddValueAsync(7, 1);
        await Until(() => player.CreateResolver().GetState<CounterState>(entityId).Sum == 12);

        var permitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MetaClient.Dispatcher.PermissionsChanged += _ => permitted.TrySetResult();
        await new GrainPlayerEntitlements(_fixture.GrainFactory).GrantAsync(playerId, new[] { "Cheat" });
        await permitted.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var superseded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MetaClient.OnSessionSuperseded += _ => superseded.TrySetResult();
        await using var tablet = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), playerId);
        await tablet.ConnectAsync();
        await superseded.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(player.DetectedIssues);
    }

    /// <summary>A client passed in for its proxy or certificates carries the polls too, and stays the caller's.</summary>
    [Fact(Timeout = 60_000)]
    public async Task Polling_SendsEverythingThroughTheGivenClient_AndDoesNotDisposeIt()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        var seen = new Recorder();
        using var http = new HttpClient(seen);
        await using (var player = new TestClientSetup(new HttpPollingConnection(
            new HttpPollingConnectionOptions { ServerUrl = host.BaseUrl + "/meta" }, http), $"wire_{Guid.NewGuid():N}"))
        {
            await player.ConnectAsync();
            await Until(() => seen.Paths.Any(p => p.EndsWith("/poll")));
        }

        using var answer = await http.GetAsync(host.BaseUrl + "/nothing-here");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, answer.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task Polling_RequestTimeout_AppliesToTheGivenClient()
    {
        using var http = new HttpClient(new Recorder { Hang = true });
        using var connection = new HttpPollingConnection(
            new HttpPollingConnectionOptions { ServerUrl = "http://localhost:1/meta", RequestTimeout = TimeSpan.FromMilliseconds(200) }, http);
        await connection.ConnectAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => connection.SessionConnectAsync("player").WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.IsNotType<TimeoutException>(error); // that one would be of the test's own wait
    }

    private sealed class Recorder() : DelegatingHandler(new HttpClientHandler())
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Paths = new();
        public bool Hang;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            return await base.SendAsync(request, ct);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalR_ConnectWhileDisconnecting_KeepsTheNewConnection()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
        await connection.ConnectAsync();

        var disconnecting = connection.DisconnectAsync();
        await connection.ConnectAsync();
        await disconnecting;

        Assert.True(connection.IsConnected);
        Assert.True((await connection.SessionConnectAsync("wire_again_" + Guid.NewGuid().ToString("N"), clientAppVersion: "1.0.0",
            clientSignatureHash: GameServiceDiscoveryBase.ClientSignature.SignatureHash)) is { } answer
            && (answer.Success || answer.NeedsSignatureRegistration));
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalR_ConnectionThatIsReplaced_DoesNotReportItsEnd()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
        var ended = false;
        connection.OnDisconnected += _ => ended = true;
        await connection.ConnectAsync();

        await connection.ConnectAsync();
        await Task.Delay(500);

        Assert.False(ended);
        Assert.True(connection.IsConnected);
    }

    private sealed class AbortingFilter : IHubFilter
    {
        public ValueTask<object?> InvokeMethodAsync(HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
        {
            context.Context.Abort();
            return next(context);
        }
    }

    /// <summary>The client recovers from what the server did, not from what the game asked for.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true, TransportDisconnectReason.ServerDisconnect)]
    [InlineData(false, TransportDisconnectReason.ClientRequested)]
    public async Task SignalR_EndWithoutAnError_SaysWhoEndedIt(bool byServer, TransportDisconnectReason expected)
    {
        await using var host = await WireHost.StartAsync(_fixture,
            services: s => { if (byServer) s.Configure<HubOptions>(o => o.AddFilter(new AbortingFilter())); });
        using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
        var ended = new TaskCompletionSource<TransportDisconnectReason>();
        var reports = 0;
        connection.OnDisconnected += r => { Interlocked.Increment(ref reports); ended.TrySetResult(r); };
        await connection.ConnectAsync();

        if (byServer) _ = connection.SessionConnectAsync("wire_abort_" + Guid.NewGuid().ToString("N"));
        else
        {
            await connection.DisconnectAsync();
            Assert.True(ended.Task.IsCompleted, "the end was not reported by the time DisconnectAsync returned");
        }

        Assert.Equal(expected, await ended.Task);
        await connection.DisconnectAsync();
        Assert.Equal(1, reports);
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalR_DisconnectBeforeItIsOpen_ReportsNoEnd()
    {
        var asked = new TaskCompletionSource();
        await using var host = await WireHost.StartAsync(_fixture, configure: app => app.Use(async (ctx, next) =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
            await next(ctx);
        }));
        using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
        var ended = false;
        connection.OnDisconnected += _ => ended = true;
        var connecting = connection.ConnectAsync();
        await asked.Task;

        await connection.DisconnectAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => connecting);
        Assert.False(ended);
        Assert.False(connection.IsConnected);
    }

    /// <summary>Whoever asks for the end second also waits for it, and it is reported once.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SignalR_DisconnectedTwiceAtOnce_ReportsOneEnd_BeforeEitherReturns()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        for (var i = 0; i < 20; i++)
        {
            using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
            var ends = new ConcurrentQueue<TransportDisconnectReason>();
            connection.OnDisconnected += ends.Enqueue;
            await connection.ConnectAsync();

            async Task<int> EndsSeenAfterAsync()
            {
                await connection.DisconnectAsync();
                return ends.Count;
            }
            var seen = await Task.WhenAll(Task.Run(EndsSeenAfterAsync), Task.Run(EndsSeenAfterAsync));

            Assert.Equal(new[] { 1, 1 }, seen);
            Assert.Equal(TransportDisconnectReason.ClientRequested, Assert.Single(ends));
        }
    }

    /// <summary>
    /// A client that comes while the server stops is cut off, so that the shutdown does not wait for it
    /// until its timeout, and goes on trying, whatever its transport: another server may take it.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task SignalR_ClientOfAStoppingServer_IsSentAway_AndDoesNotHoldTheShutdown(HttpTransportType transport)
    {
        var host = await WireHost.StartAsync(_fixture);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(host.BaseUrl + "/meta-hub", o => o.Transports = transport)
            .WithAutomaticReconnect(new ComeBackAtOnce())
            .Build();
        var cameBack = false;
        hub.Reconnecting += _ => { cameBack = true; return Task.CompletedTask; };
        host.BeginStopping();
        await hub.StartAsync();
        await Until(() => cameBack);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await host.DisposeAsync();

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    private sealed class ComeBackAtOnce : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext)
            => retryContext.PreviousRetryCount == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(100);
    }

    /// <summary>The connection id belongs to the player who opened it, and the server will never take it from another.</summary>
    [Fact(Timeout = 60_000)]
    public async Task Polling_TokenOfAnotherPlayer_EndsTheConnection()
    {
        await using var host = await WireHost.StartAsync(_fixture, configure: app => app.Use((ctx, next) =>
        {
            if (ctx.Request.Headers.Authorization.ToString() is { Length: > 7 } bearer)
                ctx.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("sub", bearer[7..])], "test"));
            return next(ctx);
        }));
        var player = "wire_owner_" + Guid.NewGuid().ToString("N");
        var token = player;
        using var connection = new HttpPollingConnection(new HttpPollingConnectionOptions
        {
            ServerUrl = host.BaseUrl + "/meta", AccessTokenProvider = () => Task.FromResult<string?>(token),
        });
        var ended = new TaskCompletionSource<TransportDisconnectReason>();
        connection.OnDisconnected += r => ended.TrySetResult(r);
        await connection.ConnectAsync();
        Assert.True((await connection.SessionConnectAsync(player)).Success);

        // Expired, then renewed: the same connection goes on.
        token = "";
        await Assert.ThrowsAsync<HttpRequestException>(() => connection.AcknowledgeSequenceAsync(1));
        token = player;
        await connection.AcknowledgeSequenceAsync(1);
        Assert.True(connection.IsConnected);

        token = "someone_else";
        await Assert.ThrowsAnyAsync<IOException>(() => connection.AcknowledgeSequenceAsync(1));

        Assert.Equal(TransportDisconnectReason.ServerDisconnect, await ended.Task);
        Assert.False(connection.IsConnected);
    }

    /// <summary>The server ends a connection it hears nothing from; the pings of an idle client prevent it.</summary>
    [Fact(Timeout = 90_000)]
    public async Task SignalR_IdleConnection_OutlivesTheServersTimeout()
    {
        // Above the default ping interval of 15 seconds, below the default timeout of 30.
        var timeout = TimeSpan.FromSeconds(20);
        await using var host = await WireHost.StartAsync(_fixture,
            services: s => s.Configure<HubOptions>(o => o.ClientTimeoutInterval = timeout));
        using var connection = new SignalRConnection(host.BaseUrl + "/meta-hub");
        await using var channel = new MuxChannel(host.BaseUrl + "/meta-mux");
        var lost = new ConcurrentQueue<string>();
        connection.OnReconnecting += () => lost.Enqueue("signalr");
        connection.OnDisconnected += _ => lost.Enqueue("signalr");
        await connection.ConnectAsync();
        await channel.StartAsync();
        using var mux = channel.CreateConnection();
        await mux.ConnectAsync();
        mux.OnReconnecting += () => lost.Enqueue("mux");
        mux.OnDisconnected += _ => lost.Enqueue("mux");

        await Task.Delay(timeout + TimeSpan.FromSeconds(8));

        Assert.Empty(lost);
        Assert.True(connection.IsConnected);
        Assert.True(mux.IsConnected);
    }

    /// <summary>A single-threaded client (a browser) cannot wait for the socket inside Dispose.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SignalR_Dispose_ClosesTheHubWithoutWaitingForIt()
    {
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sockets = new Sockets { MayClose = close.Task };
        await using var host = await WireHost.StartAsync(_fixture);
        var connection = new SignalRConnection(host.BaseUrl + "/meta-hub", configureBuilder: sockets.Watch);
        var ended = 0;
        connection.OnDisconnected += _ => Interlocked.Increment(ref ended);
        await connection.ConnectAsync();

        var disposing = Task.Run(connection.Dispose);
        try { await disposing.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { close.SetResult(); }

        Assert.False(connection.IsConnected);
        await Until(() => sockets.Open == 0);
        await Task.Delay(300); // the hub reports its end after the socket is closed
        Assert.Equal(0, Volatile.Read(ref ended));
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalR_DisposeWhileConnecting_LeavesNoConnectionOpen()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        SignalRConnection? connection = null;
        connection = new SignalRConnection(host.BaseUrl + "/meta-hub", configureBuilder: _ => connection!.Dispose());

        await Assert.ThrowsAsync<ObjectDisposedException>(connection.ConnectAsync);
        Assert.False(connection.IsConnected);
        await Assert.ThrowsAsync<ObjectDisposedException>(connection.ConnectAsync);
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalR_DisposeDuringTheHandshake_LeavesNoConnectionOpen()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sockets = new Sockets { MayOpen = open.Task };
        await using var host = await WireHost.StartAsync(_fixture);
        var connection = new SignalRConnection(host.BaseUrl + "/meta-hub", configureBuilder: sockets.Watch);

        var connecting = connection.ConnectAsync();
        await sockets.Opening.Task.WaitAsync(TimeSpan.FromSeconds(10));
        connection.Dispose();
        open.SetResult();

        await Assert.ThrowsAnyAsync<Exception>(() => connecting);
        await Until(() => sockets.Open == 0);
        Assert.False(connection.IsConnected);
    }

    /// <summary>A connect given up for being slow goes on while the next one runs.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SignalR_OverlappingConnects_LeaveOneConnectionOpen()
    {
        var sockets = new Sockets();
        await using var host = await WireHost.StartAsync(_fixture);
        SignalRConnection? connection = null;
        Task? other = null;
        connection = new SignalRConnection(host.BaseUrl + "/meta-hub", configureBuilder: b =>
        {
            sockets.Watch(b);
            if (other != null) return;
            other = Task.CompletedTask;
            other = connection!.ConnectAsync();
        });
        using var _ = connection;

        await connection.ConnectAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => other!);

        await Until(() => sockets.Open == 1);
        Assert.True(connection.IsConnected);
    }

    /// <summary>On a UI thread the server's continuations wait for the very thread that is inside Dispose.</summary>
    [Fact(Timeout = 60_000)]
    public async Task InProcess_DisposeOnAUiThread_DoesNotDeadlock_AndTheServerCleansUp()
    {
        var handlers = new WatchedHandlers(_fixture.CreateHandlerFactory());
        var connection = new InProcessServer(handlers).CreateConnection();
        await using var player = new TestClientSetup(connection, "ui_dispose_" + Guid.NewGuid().ToString("N"));
        await player.ConnectAsync();

        var ui = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BusyUi());
            connection.Dispose();
        }) { IsBackground = true };
        ui.Start();

        Assert.True(await Task.Run(() => ui.Join(TimeSpan.FromSeconds(10))));
        Assert.False(connection.IsConnected);
        await handlers.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory(Timeout = 60_000)]
    [InlineData("polling")]
    [InlineData("signalr")]
    [InlineData("in-process")]
    public async Task SessionResumedOnAnotherConnection_StillGetsWhatTheServerSends(string transport)
    {
        await using var host = await WireHost.StartAsync(_fixture);
        IConnection connection = transport switch
        {
            "polling" => new HttpPollingConnection(new HttpPollingConnectionOptions { ServerUrl = host.BaseUrl + "/meta" }),
            "signalr" => new SignalRConnection(host.BaseUrl + "/meta-hub"),
            _ => new InProcessServer(_fixture.CreateHandlerFactory()).CreateConnection(),
        };
        await using var player = new TestClientSetup(connection, "wire_resume_" + Guid.NewGuid().ToString("N"));
        await player.ConnectAsync();
        var entityId = $"wire_{Guid.NewGuid():N}";
        await player.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        var session = player.MetaClient.Dispatcher.SessionId;

        await connection.DisconnectAsync();
        Assert.True(await player.MetaClient.TryReconnectNowAsync());
        Assert.Equal(session, player.MetaClient.Dispatcher.SessionId);

        await using var other = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), "wire_other_" + Guid.NewGuid().ToString("N"));
        await other.ConnectAsync();
        await (await other.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId)).AddValueAsync(7, 1);
        await Until(() => player.CreateResolver().GetState<CounterState>(entityId).Sum == 7);
    }

    /// <summary>
    /// A poll sent for the session before is still waiting on the server. The client drops what it brings.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task Polling_MessageOfANewSession_IsNotTakenByAPollOfTheOneBefore()
    {
        await using var host = await WireHost.StartAsync(_fixture);
        var playerId = "wire_restart_" + Guid.NewGuid().ToString("N");
        await using var player = new TestClientSetup(new HttpPollingConnection(new HttpPollingConnectionOptions { ServerUrl = host.BaseUrl + "/meta" }), playerId);
        await player.ConnectAsync();
        var entitlements = new GrainPlayerEntitlements(_fixture.GrainFactory);

        // Which of the two polls would get the message is a matter of chance.
        for (var i = 0; i < 10; i++)
        {
            await player.MetaClient.RestartSessionAsync();
            await Task.Delay(50);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(PlayerPermissions _) => changed.TrySetResult();
            player.MetaClient.Dispatcher.PermissionsChanged += OnChanged;
            await (i % 2 == 0 ? entitlements.GrantAsync(playerId, new[] { "Cheat" }) : entitlements.RevokeAsync(playerId, new[] { "Cheat" }));
            try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Assert.Fail($"No message after restart {i}"); }
            player.MetaClient.Dispatcher.PermissionsChanged -= OnChanged;
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow.AddSeconds(15); !condition(); await Task.Delay(15))
            Assert.True(DateTime.UtcNow < end, "Not in time");
    }

    /// <summary>A UI thread that is busy: what is posted to it does not run.</summary>
    private sealed class BusyUi : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    private sealed class WatchedHandlers(IMetaConnectionHandlerFactory inner) : IMetaConnectionHandlerFactory
    {
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender)
        {
            var handler = DispatchProxy.Create<IMetaConnectionHandler, Watcher>();
            ((Watcher)(object)handler).Set(inner.Create(connectionId, broadcastSender), Disposed);
            return handler;
        }

        public class Watcher : DispatchProxy
        {
            private IMetaConnectionHandler? _inner;
            private TaskCompletionSource? _disposed;

            public void Set(IMetaConnectionHandler inner, TaskCompletionSource disposed) => (_inner, _disposed) = (inner, disposed);

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                var result = method!.Invoke(_inner, args);
                if (method.Name == nameof(IDisposable.Dispose)) _disposed!.TrySetResult();
                return result;
            }
        }
    }

    /// <summary>Counts the sockets a client has open, and can hold their opening and closing.</summary>
    private sealed class Sockets
    {
        public readonly TaskCompletionSource Opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task MayOpen = Task.CompletedTask;
        public Task MayClose = Task.CompletedTask;
        private int _open;

        public int Open => Volatile.Read(ref _open);
        public void Opened() => Interlocked.Increment(ref _open);
        public void Closed() => Interlocked.Decrement(ref _open);

        public void Watch(IHubConnectionBuilder builder) => builder.Services.AddSingleton<IConnectionFactory>(
            sp => new WatchedFactory(ActivatorUtilities.CreateInstance<HttpConnectionFactory>(sp), this));
    }

    private sealed class WatchedFactory(IConnectionFactory inner, Sockets sockets) : IConnectionFactory
    {
        public async ValueTask<ConnectionContext> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
        {
            sockets.Opening.TrySetResult();
            await sockets.MayOpen;
            var context = await inner.ConnectAsync(endpoint, cancellationToken);
            sockets.Opened();
            return new WatchedContext(context, sockets);
        }
    }

    private sealed class WatchedContext(ConnectionContext inner, Sockets sockets) : ConnectionContext
    {
        private int _closed;

        public override string ConnectionId { get => inner.ConnectionId; set => inner.ConnectionId = value; }
        public override IFeatureCollection Features => inner.Features;
        public override IDictionary<object, object?> Items { get => inner.Items; set => inner.Items = value; }
        public override IDuplexPipe Transport { get => inner.Transport; set => inner.Transport = value; }

        public override async ValueTask DisposeAsync()
        {
            await sockets.MayClose;
            await inner.DisposeAsync();
            if (Interlocked.Exchange(ref _closed, 1) == 0) sockets.Closed();
        }
    }

    private sealed class HubCalls : IHubFilter
    {
        public readonly ConcurrentDictionary<string, bool> Methods = new();

        public ValueTask<object?> InvokeMethodAsync(HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
        {
            Methods[context.HubMethodName] = true;
            return next(context);
        }
    }

    private sealed class Urls : IConfigDownloadUrlResolver
    {
        public string? GetDownloadUrl(string configTypeName, MetaConfigVersion version)
            => $"{configTypeName}/{version.Major}.{version.Minor}.{version.Patch}";
    }

    private sealed class Versions : IConfigVersionResolutionSource
    {
        public MetaConfigVersion? ResolveVersion(string configTypeName, string clientAppVersion)
            => configTypeName == "Prices" ? MetaConfigVersion.Parse(clientAppVersion) : null;
    }
}
