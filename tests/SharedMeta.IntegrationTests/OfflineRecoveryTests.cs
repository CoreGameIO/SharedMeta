using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Saved and queued offline calls reach the server exactly once and in order through interrupted
/// connects, manual reconnects, restarts and queues longer than the server's stash.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class OfflineRecoveryTests : IDisposable
{
    private readonly TestClusterFixture _fixture;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "offline-recovery", Guid.NewGuid().ToString("N"));

    public OfflineRecoveryTests(TestClusterFixture fixture) => _fixture = fixture;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string Dir() => Path.Combine(_root, Guid.NewGuid().ToString("N"));

    private static MetaClient Client(IConnection c, string playerId, IOfflineStorage? storage, IOfflineSyncListener? listener = null, bool waitForNetwork = true,
        ConnectionHealthOptions? health = null)
    {
        var client = new MetaClient(c, new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(), new MetaClientOptions
        {
            PlayerId = playerId,
            ClientAppVersion = "1.0.0",
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = true,
            ConnectionHealthOptions = health,
            SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect),
            Offline = new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = waitForNetwork,
                NetworkWaitProbeIntervalMs = 0,
                Storage = storage,
                StorageFlushIntervalMs = 0,
                SyncListener = listener,
            },
        });
        client.Resolver.RegisterAllServices();
        return client;
    }

    private static int Pending(MetaClient c) => ((ClientDispatcher)c.Dispatcher).PendingRequestCount;

    private static async Task<bool> Until(Func<bool> p, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!p()) { if (DateTime.UtcNow >= end) return false; await Task.Delay(15); }
        return true;
    }

    private async Task<OfflineBaseState> Server(string entityId)
    {
        var b = await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId).GetEntityStateAsync();
        return b is { Length: > 0 } ? _fixture.Serializer.Unpack<OfflineBaseState>(b)! : new OfflineBaseState();
    }

    [Fact(Timeout = 30_000)]
    public async Task HttpPolling_ColdOfflineStart_KeepsWaitingForNetwork()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            await using var c = Client(new Conn(server), player, s);
            await c.ConnectAsync();
            var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            await api.RecordProgressAsync(1);
            await Until(() => Pending(c) == 0);
            await c.SaveOfflineCheckpointsAsync();
        }

        using var s2 = new FileOfflineStorage(dir);
        using var http = new SharedMeta.Transport.HttpPolling.HttpPollingConnection(
            new SharedMeta.Transport.HttpPolling.HttpPollingConnectionOptions { ServerUrl = "http://127.0.0.1:9/meta" });
        await using var client = Client(http, player, s2);
        var statuses = new List<ConnectionStatus>();
        client.Dispatcher.OnConnectionStatusChanged += (st, _) => { lock (statuses) statuses.Add(st); };
        Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        await Until(() => { lock (statuses) return statuses.Contains(ConnectionStatus.Failed); }, 8000);
        lock (statuses) Assert.DoesNotContain(ConnectionStatus.Failed, statuses);
        Assert.True(client.IsWaitingForNetwork);
    }

    [Fact(Timeout = 60_000)]
    public async Task LongQueue_NewCallDuringResubscribe_AllCallsApplied()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new Conn(server);
        await using var client = Client(conn, player, null);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await _fixture.GrainFactory.GetGrain<ISessionManager>(player)
            .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);
        conn.Drop();
        for (int i = 0; i < 300; i++) await api.RecordProgressAsync(1);

        var log = new List<string>();
        client.Dispatcher.OnConnectionStatusChanged += (st, d) => { lock (log) log.Add($"{st}: {d}"); };
        var gate = new TaskCompletionSource();
        conn.SubscribeGate = gate.Task;
        conn.Online = true;
        var reconnect = client.TryReconnectNowAsync();
        Assert.True(await Until(() => client.IsSessionConnected), "session was not established");
        await api.RecordProgressAsync(1);
        await Task.Delay(300);
        gate.SetResult();
        await reconnect;
        await Until(() => Pending(client) == 0, 15000);
        var done = (await Server(entity)).CompletedBuilds;
        lock (log) Assert.True(done == 301, $"applied {done} of 301; {string.Join(" | ", log)}");
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectAfterStartOffline_KeepsAllCallsInOrder()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            var conn = new Conn(server);
            await using var c = Client(conn, player, s);
            await c.ConnectAsync();
            var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            conn.Drop();
            for (int i = 1; i <= 5; i++) await api.RecordProgressAsync(i);
        }
        using var s2 = new FileOfflineStorage(dir);
        var conn2 = new Conn(server) { Online = false };
        await using var c2 = Client(conn2, player, s2);
        Assert.Equal(OfflineConnectResult.Offline, await c2.StartOfflineFirstAsync());
        var api2 = await c2.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        for (int i = 6; i <= 10; i++) await api2.RecordProgressAsync(i);
        conn2.Online = true;
        await c2.ConnectAsync();
        await Until(() => Pending(c2) == 0);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"prog:{i}"), (await Server(entity)).EventLog);
    }

    [Fact(Timeout = 30_000)]
    public async Task RestartSession_SendsSavedCalls()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new Listener();
        using var s = new FileOfflineStorage(dir);
        var conn = new Conn(server);
        await using var c = Client(conn, player, s, listener);
        await c.ConnectAsync();
        var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.Drop();
        await api.RecordProgressAsync(12);
        await api.RecordProgressAsync(18);
        await conn.GracefulDisconnectAsync(); // the server has ended the session
        conn.Terminate("Session terminated due to RPC ordering stall");
        conn.Online = true;
        await c.RestartSessionAsync();
        api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api.RecordProgressAsync(1);
        await Until(() => Pending(c) == 0);
        await c.SaveOfflineCheckpointsAsync();
        Assert.Equal(31, (await Server(entity)).CompletedBuilds);
        Assert.Equal(0, listener.Dropped);
        Assert.Empty(s.LoadWalEntries(player));
    }

    [Fact(Timeout = 30_000)]
    public async Task RetryableDuringBootDrain_CallsSurvive()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            var conn = new Conn(server);
            await using var c = Client(conn, player, s);
            await c.ConnectAsync();
            var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            conn.Drop();
            for (int i = 1; i <= 3; i++) await api.RecordProgressAsync(i);
        }
        var listener = new Listener();
        using var s2 = new FileOfflineStorage(dir);
        var conn2 = new Conn(server) { RetryableOnceForRequestId = 2 };
        await using var c2 = Client(conn2, player, s2, listener);
        await c2.ConnectAsync();
        await Until(() => Pending(c2) == 0, 12000);
        Assert.Equal(new[] { "prog:1", "prog:2", "prog:3" }, (await Server(entity)).EventLog);
    }

    [Fact(Timeout = 30_000)]
    public async Task FailedConnectThenReconnect_SendsSavedCalls()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            var conn = new Conn(server);
            await using var c = Client(conn, player, s);
            await c.ConnectAsync();
            var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            conn.Drop();
            for (int i = 1; i <= 3; i++) await api.RecordProgressAsync(i);
        }
        using var s2 = new FileOfflineStorage(dir);
        var conn2 = new Conn(server) { FailSessionConnectOnce = true };
        await using var c2 = Client(conn2, player, s2);
        await Assert.ThrowsAnyAsync<Exception>(() => c2.ConnectAsync());
        Assert.True(await c2.TryReconnectNowAsync());
        var api2 = await c2.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api2.RecordProgressAsync(4);
        var drained = await Until(() => Pending(c2) == 0, 6000);
        Assert.True(drained, $"{Pending(c2)} call(s) still pending, server log: {string.Join(",", (await Server(entity)).EventLog)}");
    }

    // Pressing "retry" after an offline start: entities opened from a checkpoint need a server
    // subscription even when no call was made on them.
    [Fact(Timeout = 30_000)]
    public async Task ConnectAfterStartOffline_SubscribesEntitiesOpenedFromCheckpoint()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            await using var c = Client(new Conn(server), player, s);
            await c.ConnectAsync();
            await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            await c.SaveOfflineCheckpointsAsync();
        }
        using var s2 = new FileOfflineStorage(dir);
        var conn = new Conn(server) { Online = false };
        await using var client = Client(conn, player, s2);
        Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);

        conn.Online = true;
        await client.ConnectAsync();
        Assert.True(client.IsSessionConnected);
        Assert.False(client.IsWaitingForNetwork);
        await api.RecordProgressAsync(5);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(5, (await Server(entity)).CompletedBuilds);
        Assert.Equal(5, api.State.CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task FailedConnectThenStartOffline_ReplaysSavedCallsOnce()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await SaveCallsAsync(server, dir, player, entity, 3);

        using var s2 = new FileOfflineStorage(dir);
        var conn = new Conn(server) { FailSessionConnectOnce = true };
        await using var client = Client(conn, player, s2);
        await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync());
        conn.Online = false;
        conn.Drop();
        Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.Equal(3, api.State.CompletedBuilds);
        Assert.Equal(3, Pending(client));

        await api.RecordProgressAsync(1);
        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(entity)).CompletedBuilds);
        Assert.Equal(4, api.State.CompletedBuilds);
    }

    // The entity is subscribed only to send its saved calls, so the game does not claim it on Resume.
    [Fact(Timeout = 60_000)]
    public async Task ConnectionLostInTheMiddleOfTheBootDrain_RemainingCallsAreSentAfterResume()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await SaveCallsAsync(server, dir, player, entity, 150);

        var listener = new Listener();
        using var s2 = new FileOfflineStorage(dir);
        var conn = new Conn(server) { DropAtRequestId = 70 };
        await using var client = Client(conn, player, s2, listener);
        using var meter = ReconnectAuthRecoveryTests.ListenToTransitions(out var transitions);
        ReconnectAuthRecoveryTests.CountTransitionsHere.Value = true;
        await client.ConnectAsync();
        Assert.False(client.IsSessionConnected);
        Assert.True(client.IsWaitingForNetwork);
        Assert.Equal("waiting_for_network", transitions.Last().To);
        Assert.True(Pending(client) > 0);

        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0, 15000));
        Assert.Equal(150, (await Server(entity)).CompletedBuilds);
        Assert.Equal(0, listener.Dropped);
    }

    // The first call is answered "retry later", so everything sent after it waits in the server's stash.
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongQueue_FirstCallRetried_DoesNotOverflowTheStash(bool sessionLost)
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new Conn(server);
        await using var client = Client(conn, player, null);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        if (sessionLost)
            await _fixture.GrainFactory.GetGrain<ISessionManager>(player)
                .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);
        conn.Drop();
        for (int i = 0; i < 400; i++) await api.RecordProgressAsync(1);

        conn.RetryableOnceForRequestId = 1;
        conn.Online = true;
        await client.TryReconnectNowAsync();
        Assert.True(await Until(() => Pending(client) == 0, 20000));
        Assert.True(client.IsSessionConnected);
        Assert.Equal(400, (await Server(entity)).CompletedBuilds);
        Assert.Equal(400, api.State.CompletedBuilds);
    }

    // Pressing "retry" while waiting for the network after an online session.
    [Theory(Timeout = 30_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectWhileWaitingForNetwork_KeepsQueue(bool withStorage, bool sessionLost)
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var s = withStorage ? new FileOfflineStorage(Dir()) : null;
        var conn = new Conn(server);
        await using var client = Client(conn, player, s);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        if (sessionLost)
            await _fixture.GrainFactory.GetGrain<ISessionManager>(player)
                .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);
        conn.Drop();
        var queued = api.RecordProgressAsync(2);
        Assert.True(client.IsWaitingForNetwork);

        conn.Online = true;
        await client.ConnectAsync();
        await queued;
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(new[] { "prog:1", "prog:2" }, (await Server(entity)).EventLog);
        Assert.Equal(3, api.State.CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectTwice_ConfirmedCallsStillInTheFile_AreNotQueuedAgain()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var s = new FileOfflineStorage(Dir());
        var conn = new Conn(server);
        await using var client = Client(conn, player, s, waitForNetwork: false);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        for (int i = 0; i < 3; i++) await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(3, s.LoadWalEntries(player).Count);
        conn.Drop();
        await api.RecordProgressAsync(1);
        conn.Online = true;
        conn.FailSessionConnectOnce = true;

        await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync());
        Assert.Equal(1, Pending(client));
        await client.ConnectAsync();
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(entity)).CompletedBuilds);
        Assert.Equal(4, api.State.CompletedBuilds);
    }

    // The access token expired while the player was offline, and the old session is gone too.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TokenExpiredOffline_IsRenewed_AndTheQueueIsSent(bool sessionLost)
    {
        var (client, conn, entity, api) = await OfflineWithQueueAsync(sessionLost);
        await using var _ = client;
        conn.RejectTokenFor = sessionLost ? SessionConnectMode.StartNew : SessionConnectMode.Resume;
        var renewals = 0;
        ((ClientDispatcher)client.Dispatcher).AuthRecoveryHandler = _ => { renewals++; conn.RejectTokenFor = null; return Task.FromResult(true); };

        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(1, renewals);
        Assert.Equal(3, (await Server(entity)).CompletedBuilds);
        Assert.Equal(3, api.State.CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionOpenedWhileTheTransportIsReconnecting_ALaterCloseIsNotAGiveUp()
    {
        var conn = new ControllableConnection(new InProcessServer(_fixture.CreateHandlerFactory()));
        await using var client = Client(conn, "interrupted_" + Guid.NewGuid().ToString("N"), storage: null, waitForNetwork: false);
        await client.ConnectAsync();
        conn.SimulateInterruption();
        Assert.True(await client.TryReconnectNowAsync());
        var statuses = new List<ConnectionStatus>();
        client.Dispatcher.OnConnectionStatusChanged += (st, _) => { lock (statuses) statuses.Add(st); };

        conn.SimulateClose();

        lock (statuses) Assert.Equal([ConnectionStatus.Disconnected], statuses);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task TokenRenewalFails_WaitsForTheNetworkOnlyWhenTheNetworkIsTheCause(bool sessionLost, bool networkError)
    {
        var (client, conn, entity, _) = await OfflineWithQueueAsync(sessionLost);
        await using var __ = client;
        var statuses = new List<ConnectionStatus>();
        client.Dispatcher.OnConnectionStatusChanged += (st, _) => { lock (statuses) statuses.Add(st); };
        var dispatcher = (ClientDispatcher)client.Dispatcher;
        conn.RejectTokenFor = sessionLost ? SessionConnectMode.StartNew : SessionConnectMode.Resume;
        dispatcher.AuthRecoveryHandler = _ => throw (networkError
            ? new IOException("Network unreachable") : new InvalidOperationException("Refresh token revoked"));

        conn.Online = true;
        Assert.False(await client.TryReconnectNowAsync());
        Assert.Equal(networkError, client.IsWaitingForNetwork);
        lock (statuses) Assert.Equal(!networkError, statuses.Contains(ConnectionStatus.Failed));
        if (!networkError) return;

        dispatcher.AuthRecoveryHandler = _ => { conn.RejectTokenFor = null; return Task.FromResult(true); };
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(3, (await Server(entity)).CompletedBuilds);
    }

    // A polling transport reports a failed poll while the session is being established.
    [Fact(Timeout = 30_000)]
    public async Task LostReplyAfterReconnect_IsRetried()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new Conn(server);
        await using var client = Client(conn, player, null,
            health: new ConnectionHealthOptions { SoftTimeoutMs = 50, HardTimeoutMs = 5000, RetryIntervalMs = 50 });
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.Drop();
        conn.Online = true;
        conn.ReportReconnectingDuringSessionConnect = true;
        Assert.True(await client.TryReconnectNowAsync());

        conn.HangNextRpc = true;
        await api.RecordProgressAsync(5);
        Assert.True(await Until(() => { client.Dispatcher.ProcessPendingBroadcasts(); return Pending(client) == 0; }));
        Assert.Equal(5, (await Server(entity)).CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task ColdStart_RecoveryRolledBack_OtherEntitiesStillOpenFromCheckpoints()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var queued = $"base-{Guid.NewGuid():N}";
        var other = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            await using var c = Client(new Conn(server), player, s);
            await c.ConnectAsync();
            await c.GetServiceAsync<OfflineBaseServiceApiClient>(queued);
            await (await c.GetServiceAsync<OfflineBaseServiceApiClient>(other)).RecordProgressAsync(2);
            Assert.True(await Until(() => Pending(c) == 0));
            await c.SaveOfflineCheckpointsAsync();
        }

        using var s2 = new FileOfflineStorage(dir);
        var conn = new Conn(server) { Online = false };
        await using var client = Client(conn, player, s2);
        Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        await (await client.GetServiceAsync<OfflineBaseServiceApiClient>(queued)).RecordProgressAsync(4);

        conn.FailSubscribe = queued;
        conn.Online = true;
        Assert.False(await client.TryReconnectNowAsync());
        Assert.True(client.IsWaitingForNetwork);
        conn.Online = false;
        var otherApi = await client.GetServiceAsync<OfflineBaseServiceApiClient>(other);
        Assert.Equal(2, otherApi.State.CompletedBuilds);

        conn.FailSubscribe = null;
        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        await otherApi.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(queued)).CompletedBuilds);
        Assert.Equal(3, (await Server(other)).CompletedBuilds);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLostWhileSendingTheQueue_IsNotReportedAsConnected(bool sessionLost)
    {
        var (client, conn, entity, api) = await OfflineWithQueueAsync(sessionLost);
        await using var _ = client;
        for (int i = 0; i < 100; i++) await api.RecordProgressAsync(1);
        var statuses = new List<ConnectionStatus>();
        client.Dispatcher.OnConnectionStatusChanged += (st, _) => { lock (statuses) statuses.Add(st); };

        conn.DropAtRequestId = 80;
        conn.Online = true;
        Assert.False(await client.TryReconnectNowAsync());
        Assert.True(Pending(client) > 0);
        lock (statuses) Assert.DoesNotContain(ConnectionStatus.Connected, statuses);

        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0, 15000));
        lock (statuses) Assert.Equal(ConnectionStatus.Connected, statuses[^1]);
        Assert.Equal(103, (await Server(entity)).CompletedBuilds);
        Assert.Equal(103, api.State.CompletedBuilds);
    }

    // The transport cannot cancel its connect: the attempt ends long after the offline start.
    [Fact(Timeout = 30_000)]
    public async Task ConnectTimedOut_NextConnectWaitsForTheAbandonedOne()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var s = new FileOfflineStorage(dir))
        {
            await using var c = Client(new Conn(server), player, s);
            await c.ConnectAsync();
            await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            await c.SaveOfflineCheckpointsAsync();
        }

        using var s2 = new FileOfflineStorage(dir);
        var conn = new Conn(server) { ConnectDelayOnceMs = 1500 };
        await using var client = Client(conn, player, s2);
        Assert.Equal(OfflineConnectResult.Offline, await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(80)));
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api.RecordProgressAsync(6);
        Assert.False(await client.TryReconnectNowAsync());

        Assert.True(await Until(() => client.IsSessionConnected && Pending(client) == 0));
        await Task.Delay(200);
        Assert.True(client.IsSessionConnected);
        Assert.Equal(1, conn.MaxParallelConnects);
        Assert.Equal(6, (await Server(entity)).CompletedBuilds);
    }

    // First launch on a slow network: there is nothing to play offline, so the game connects again.
    [Theory(Timeout = 30_000)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ConnectTimedOut_NoOfflineCache_ConnectAsyncWaitsForTheAbandonedOne(int timeouts)
    {
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var s = new FileOfflineStorage(Dir());
        var conn = new Conn(server) { ConnectDelayOnceMs = 2000 };
        await using var client = Client(conn, $"rec-{Guid.NewGuid():N}", s);
        for (int i = 0; i < timeouts; i++)
            Assert.Equal(OfflineConnectResult.NoOfflineCache, await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(80)));

        using (var cts = new CancellationTokenSource(50))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(cts.Token));
        await client.ConnectAsync();

        // Longer than what was left of the abandoned attempt.
        await Task.Delay(2000);
        Assert.True(client.IsSessionConnected);
        Assert.Equal(1, conn.MaxParallelConnects);
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api.RecordProgressAsync(6);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(6, (await Server(entity)).CompletedBuilds);
    }

    // The game opens the entity while its saved calls are still being sent.
    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedDuringTheBootDrain_ShowsTheSavedCalls()
    {
        var dir = Dir();
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await SaveCallsAsync(server, dir, player, entity, 3);

        using var s2 = new FileOfflineStorage(dir);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { RpcGate = gate.Task };
        await using var client = Client(conn, player, s2);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => client.IsSessionConnected && conn.WaitingRpcs > 0));
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.Equal(3, api.State.CompletedBuilds);

        gate.SetResult();
        await connect;
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(entity)).CompletedBuilds);
        Assert.Equal(4, api.State.CompletedBuilds);
    }

    // The server has run the game's subscribe, its answer is still on the way when the drain ends.
    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedAsTheBootDrainEnds_StaysSubscribed()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var dir = Dir();
        await SaveCallsAsync(server, dir, player, entity, 3);

        using var s = new FileOfflineStorage(dir);
        var rpcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { RpcGate = rpcs.Task };
        await using var client = Client(conn, player, s);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => conn.WaitingRpcs > 0));
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.SubscribeReplyGate = reply.Task;
        var open = client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.True(await Until(() => conn.WaitingSubscribeReplies > 0));

        rpcs.SetResult();
        await connect;
        reply.SetResult();
        var api = await open;
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(entity)).CompletedBuilds);
        Assert.Equal(4, api.State.CompletedBuilds);
    }

    // The rest of the saved calls needs the subscription the game has just given up.
    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedAndClosedDuringTheBootDrain_SavedCallsAreStillApplied()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var dir = Dir();
        await SaveCallsAsync(server, dir, player, entity, 3);

        var listener = new Listener();
        using var s = new FileOfflineStorage(dir);
        var rpcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { RpcGate = rpcs.Task };
        await using var client = Client(conn, player, s, listener);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => conn.WaitingRpcs > 0));
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await client.Dispatcher.UnsubscribeAsync(entity, typeof(OfflineBaseState).FullName!);

        rpcs.SetResult();
        await connect;
        Assert.Equal(0, Pending(client));
        Assert.Equal(3, (await Server(entity)).CompletedBuilds);
        Assert.Equal(0, listener.Dropped);
        Assert.Equal(1, conn.Unsubscribes);
    }

    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedAsTheBootDrainEnds_ThenClosed_IsNotClaimedOnResume()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var dir = Dir();
        await SaveCallsAsync(server, dir, player, entity, 3);

        using var s = new FileOfflineStorage(dir);
        var rpcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { RpcGate = rpcs.Task };
        await using var client = Client(conn, player, s);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => conn.WaitingRpcs > 0));
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.SubscribeReplyGate = reply.Task;
        var open = client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.True(await Until(() => conn.WaitingSubscribeReplies > 0));
        rpcs.SetResult();
        await connect;
        reply.SetResult();
        await open;
        await client.Dispatcher.UnsubscribeAsync(entity, typeof(OfflineBaseState).FullName!);
        Assert.Equal(1, conn.Unsubscribes);

        conn.Drop();
        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.Equal(SessionConnectMode.Resume, conn.LastConnectMode);
        Assert.Equal(0, conn.LastClaims);
    }

    // Over HTTP a subscribe sent after the drain's unsubscribe can reach the server before it.
    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedWhileTheDrainUnsubscribes_StaysSubscribed()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var dir = Dir();
        await SaveCallsAsync(server, dir, player, entity, 3);

        using var s = new FileOfflineStorage(dir);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { UnsubscribeGate = gate.Task };
        await using var client = Client(conn, player, s);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => conn.WaitingUnsubscribes > 0));
        var open = client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await Task.Delay(200);
        gate.SetResult();
        await connect;

        var api = await open;
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(4, (await Server(entity)).CompletedBuilds);
        Assert.Equal(4, api.State.CompletedBuilds);
    }

    // The snapshot was taken before the saved calls ran, and one of them failed on the server.
    [Fact(Timeout = 30_000)]
    public async Task EntityOpenedDuringTheBootDrain_DoesNotShowACallTheServerFailed()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var dir = Dir();
        using (var s = new FileOfflineStorage(dir))
        {
            var c = new Conn(server);
            await using var saving = Client(c, player, s);
            await saving.ConnectAsync();
            var offlineApi = await saving.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
            c.Drop();
            await offlineApi.ServerRejectIfNegativeAsync(-5);
            await offlineApi.RecordProgressAsync(10);
        }

        using var s2 = new FileOfflineStorage(dir);
        var rpcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new Conn(server) { RpcGate = rpcs.Task };
        await using var client = Client(conn, player, s2);
        var connect = client.ConnectAsync();
        Assert.True(await Until(() => conn.WaitingRpcs > 0));
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.SubscribeReplyGate = reply.Task;
        var open = client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.True(await Until(() => conn.WaitingSubscribeReplies > 0));

        rpcs.SetResult();
        Assert.True(await Until(() => Pending(client) == 0));
        reply.SetResult();
        await connect;
        Assert.Equal(10, (await Server(entity)).CompletedBuilds);
        Assert.Equal(10, (await open).State.CompletedBuilds);
    }

    // A request sent into a dead connection may take its whole timeout to fail.
    [Fact(Timeout = 30_000)]
    public async Task ConnectionLostWhileACallHangs_NextReconnectDoesNotWaitForIt()
    {
        var (client, conn, entity, api) = await OfflineWithQueueAsync(sessionLost: false);
        await using var _ = client;
        conn.HangNextRpc = true;
        conn.Online = true;
        var reconnect = client.TryReconnectNowAsync();
        Assert.True(await Until(() => !conn.HangNextRpc));
        conn.Drop();
        Assert.False(await reconnect.WaitAsync(TimeSpan.FromSeconds(5)));

        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(3, (await Server(entity)).CompletedBuilds);
        Assert.Equal(3, api.State.CompletedBuilds);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateSupersededAnswerOfTheLostSession_DoesNotEndTheNewOne(bool resent)
    {
        var (client, conn, entity, api) = await OfflineWithQueueAsync(sessionLost: false);
        await using var _ = client;
        var superseded = 0;
        client.OnSessionSuperseded += _ => superseded++;
        var answer = new TaskCompletionSource<SessionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Online = true;
        if (resent)
        {
            conn.AnswerNextRpc = answer.Task;
            var reconnect = client.TryReconnectNowAsync();
            Assert.True(await Until(() => conn.AnswerNextRpc == null));
            await LoseSession(client);
            conn.Drop();
            await reconnect;
        }
        else
        {
            Assert.True(await client.TryReconnectNowAsync());
            Assert.True(await Until(() => Pending(client) == 0));
            conn.AnswerNextRpc = answer.Task;
            await api.RecordProgressAsync(1);
            Assert.True(await Until(() => conn.AnswerNextRpc == null));
            await LoseSession(client);
            conn.Drop();
        }
        conn.Online = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.True(await Until(() => Pending(client) == 0));

        answer.SetResult(new SessionResponse { Error = "Session superseded", ErrorKind = SessionErrorKind.SessionSuperseded });
        await Task.Delay(200);
        Assert.Equal(0, superseded);
        Assert.True(client.IsSessionConnected);
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(resent ? 4 : 5, (await Server(entity)).CompletedBuilds);
        Assert.Equal(resent ? 4 : 5, api.State.CompletedBuilds);
    }

    // The answer was lost with the session. The next one refuses the entity, so sending the call there
    // would only have it refused and reported a second time.
    [Fact(Timeout = 30_000)]
    public async Task CallSentInTheLostSession_EntityRefusedByTheNext_IsDroppedOnceAndNotSent()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var conn = new Conn(new InProcessServer(_fixture.CreateHandlerFactory()));
        var listener = new Listener();
        using var storage = new FileOfflineStorage(Dir());
        await using var client = Client(conn, player, storage, listener);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.HangNextRpc = true;
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => !conn.HangNextRpc));
        await client.SaveOfflineCheckpointsAsync();
        Assert.Single(storage.LoadAllCheckpoints(player));
        await LoseSession(client);
        conn.Drop();

        conn.RefuseSubscribe = entity;
        conn.Rpcs = 0;
        conn.Online = true;
        await client.TryReconnectNowAsync();
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(1, listener.Dropped);
        Assert.Equal(0, conn.Rpcs);
        Assert.Empty(storage.LoadWalEntries(player));
        Assert.Empty(storage.LoadAllCheckpoints(player));
    }

    [Fact(Timeout = 30_000)]
    public async Task CallBeingWrittenToTheJournal_IsNotSentByAResumeMeanwhile()
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var conn = new Conn(new InProcessServer(_fixture.CreateHandlerFactory()));
        using var file = new FileOfflineStorage(Dir());
        var storage = new AppendHookStorage(file);
        await using var client = Client(conn, player, storage);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.Rpcs = 0;
        var resumed = false;
        var sentBeforeWrite = -1;
        storage.BeforeAppend = () =>
        {
            storage.BeforeAppend = null;
            resumed = Task.Run(() => client.ResumeSessionAsync()).Wait(TimeSpan.FromSeconds(10));
            sentBeforeWrite = conn.Rpcs;
        };

        await api.RecordProgressAsync(1);
        Assert.True(resumed);
        Assert.Equal(0, sentBeforeWrite);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(1, (await Server(entity)).CompletedBuilds);
        Assert.Equal(1, api.State.CompletedBuilds);
    }

    private sealed class AppendHookStorage : IOfflineStorage
    {
        private readonly IOfflineStorage _inner;
        public AppendHookStorage(IOfflineStorage inner) => _inner = inner;
        public Action? BeforeAppend;

        public bool IsAvailable => _inner.IsAvailable;
        public void AppendWalEntry(string playerId, OfflineWalEntry entry) { BeforeAppend?.Invoke(); _inner.AppendWalEntry(playerId, entry); }
        public string? TryGetLastPlayerId() => _inner.TryGetLastPlayerId();
        public OfflineWalHeader? LoadHeader(string playerId) => _inner.LoadHeader(playerId);
        public void SaveHeader(string playerId, OfflineWalHeader header) => _inner.SaveHeader(playerId, header);
        public void DeleteHeader(string playerId) => _inner.DeleteHeader(playerId);
        public List<OfflineWalEntry> LoadWalEntries(string playerId) => _inner.LoadWalEntries(playerId);
        public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries) => _inner.RewriteWalEntries(playerId, remainingEntries);
        public void ClearWalAndHeader(string playerId) => _inner.ClearWalAndHeader(playerId);
        public long GetWalByteLength(string playerId) => _inner.GetWalByteLength(playerId);
        public void Flush(bool flushToDisk) => _inner.Flush(flushToDisk);
        public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName) => _inner.LoadCheckpoint(playerId, entityId, stateTypeName);
        public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId) => _inner.LoadAllCheckpoints(playerId);
        public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint) => _inner.SaveCheckpoint(playerId, checkpoint);
        public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName) => _inner.DeleteCheckpoint(playerId, entityId, stateTypeName);
        public void DeleteAllCheckpoints(string playerId) => _inner.DeleteAllCheckpoints(playerId);
        public void Dispose() { }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false, SessionConnectFailureReason.ClientRejected)]
    [InlineData(true, SessionConnectFailureReason.ClientRejected)]
    [InlineData(false, SessionConnectFailureReason.IdentityUnknown)]
    [InlineData(false, SessionConnectFailureReason.AuthenticationRequired)]
    public async Task ConnectWhileWaitingForNetwork_Refused_ThrowsTheReason(bool sessionLost, SessionConnectFailureReason reason)
    {
        var (client, conn, _, _) = await OfflineWithQueueAsync(sessionLost);
        await using var _c = client;
        conn.RejectTokenFor = sessionLost ? SessionConnectMode.StartNew : SessionConnectMode.Resume;
        conn.RejectReason = reason;
        conn.Online = true;

        var ex = await Assert.ThrowsAsync<MetaSessionConnectException>(() => client.ConnectAsync());
        Assert.Equal(reason, ex.FailureReason);
        Assert.False(client.IsWaitingForNetwork);
    }

    // The game chose not to recover a lost session: that is final, not a reason to play offline.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectWhileWaitingForNetwork_RecoveryDisabled_ThrowsSessionLost(bool orStartOffline)
    {
        var (client, conn, _, _) = await OfflineWithQueueAsync(sessionLost: true);
        await using var _c = client;
        ((ClientDispatcher)client.Dispatcher).SessionRecoveryHandler = new DisconnectOnSessionLost();
        conn.Online = true;

        await Assert.ThrowsAsync<SessionLostException>(() => orStartOffline ? client.ConnectOrStartOfflineAsync() : client.ConnectAsync());
        Assert.False(client.IsWaitingForNetwork);
    }

    private sealed class DisconnectOnSessionLost : IMetaSessionRecoveryHandler
    {
        public Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info) => Task.FromResult(SessionRecoveryAction.Disconnect);
    }

    // The server cannot open the session right now: nothing is refused, the client keeps waiting.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectWhileWaitingForNetwork_ServerFailure_KeepsWaitingWithTheQueue(bool sessionLost)
    {
        var (client, conn, entity, api) = await OfflineWithQueueAsync(sessionLost);
        await using var _ = client;
        conn.RejectTokenFor = sessionLost ? SessionConnectMode.StartNew : SessionConnectMode.Resume;
        conn.RejectReason = SessionConnectFailureReason.None;
        conn.Online = true;

        await client.ConnectAsync();
        Assert.False(client.IsSessionConnected);
        Assert.True(client.IsWaitingForNetwork);

        conn.RejectTokenFor = null;
        await client.ConnectAsync();
        Assert.True(client.IsSessionConnected);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(3, (await Server(entity)).CompletedBuilds);
        Assert.Equal(3, api.State.CompletedBuilds);
    }

    private Task LoseSession(MetaClient client)
        => _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId)
            .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);

    // Three calls made offline; the next connect finds the network off until conn.Online is set.
    private async Task<(MetaClient Client, Conn Conn, string Entity, OfflineBaseServiceApiClient Api)> OfflineWithQueueAsync(bool sessionLost)
    {
        var player = $"rec-{Guid.NewGuid():N}";
        var entity = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new Conn(server);
        var client = Client(conn, player, null);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        if (sessionLost)
            await _fixture.GrainFactory.GetGrain<ISessionManager>(player)
                .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);
        conn.Drop();
        for (int i = 0; i < 3; i++) await api.RecordProgressAsync(1);
        return (client, conn, entity, api);
    }

    private async Task SaveCallsAsync(InProcessServer server, string dir, string player, string entity, int count)
    {
        using var s = new FileOfflineStorage(dir);
        var conn = new Conn(server);
        await using var c = Client(conn, player, s);
        await c.ConnectAsync();
        var api = await c.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.Drop();
        for (int i = 0; i < count; i++) await api.RecordProgressAsync(1);
    }

    private sealed class Listener : IOfflineSyncListener
    {
        public int Dropped;
        public void OnOfflineSyncStateChanged(OfflineSyncState state) { }
        public void OnWalEntryDropped(string entityId, ushort methodId, string reason) => Interlocked.Increment(ref Dropped);
    }

    private sealed class Conn : IConnection
    {
        private readonly InProcessServer _server;
        private volatile IConnection _i;
        private volatile bool _up;
        public Conn(InProcessServer server)
        {
            _server = server;
            _i = CreateInner();
        }

        // The server sees every return of the network as another connection, and what it still sends to
        // the one before reaches nobody.
        private IConnection CreateInner()
        {
            var inner = _server.CreateConnection();
            bool IsCurrent() => _up && ReferenceEquals(inner, _i);
            inner.OnBatch += r => { if (IsCurrent()) OnBatch?.Invoke(r); };
            inner.OnNotice += n => { if (IsCurrent()) OnNotice?.Invoke(n); };
            inner.OnSessionTerminated += r => { if (IsCurrent()) OnSessionTerminated?.Invoke(r); };
            return inner;
        }
        public volatile bool Online = true;
        public string? FailSubscribe;
        public string? RefuseSubscribe;
        public int Rpcs;
        public Task? SubscribeGate;
        public long RetryableOnceForRequestId;
        public bool FailSessionConnectOnce;
        public long DropAtRequestId;
        public SessionConnectMode? RejectTokenFor;
        public SessionConnectFailureReason RejectReason = SessionConnectFailureReason.AuthenticationRequired;
        public Task<SessionResponse>? AnswerNextRpc;
        public Task? SubscribeReplyGate;
        public int WaitingSubscribeReplies;
        public Task? UnsubscribeGate;
        public int WaitingUnsubscribes;
        public int Unsubscribes;
        public SessionConnectMode LastConnectMode;
        public int LastClaims;
        public bool ReportReconnectingDuringSessionConnect;
        public bool HangNextRpc;
        public Task? RpcGate;
        public int WaitingRpcs;
        public int ConnectDelayOnceMs;
        public int MaxParallelConnects;
        private int _connecting;

        public void Drop() { Online = false; _up = false; OnReconnecting?.Invoke(); OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError); }
        public void Terminate(string reason) { _up = false; OnSessionTerminated?.Invoke(reason); }

        public string ConnectionId => _i.ConnectionId;
        public bool IsConnected => _up && _i.IsConnected;
        public async Task ConnectAsync()
        {
            if (!Online) throw new IOException("Network unreachable");
            MaxParallelConnects = Math.Max(MaxParallelConnects, Interlocked.Increment(ref _connecting));
            try
            {
                var delay = Interlocked.Exchange(ref ConnectDelayOnceMs, 0);
                if (delay > 0) await Task.Delay(delay);
                if (_up) return;
                if (_i.IsConnected) _i = CreateInner();
                await _i.ConnectAsync();
                _up = true;
            }
            finally { Interlocked.Decrement(ref _connecting); }
        }
        public async Task DisconnectAsync() { _up = false; await _i.DisconnectAsync(); }
        public Task GracefulDisconnectAsync() => _i.GracefulDisconnectAsync();
        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest r)
        {
            Interlocked.Increment(ref Rpcs);
            if (DropAtRequestId != 0 && r.RequestId == DropAtRequestId)
            {
                DropAtRequestId = 0;
                Drop();
            }
            if (!Online || !_up) throw new IOException("Transport offline");
            if (RetryableOnceForRequestId != 0 && r.RequestId == RetryableOnceForRequestId)
            {
                RetryableOnceForRequestId = 0;
                return new SessionResponse { Error = "silo busy", ErrorKind = SessionErrorKind.Retryable };
            }
            if (AnswerNextRpc is { } answer)
            {
                AnswerNextRpc = null;
                return await answer;
            }
            if (HangNextRpc)
            {
                HangNextRpc = false;
                await new TaskCompletionSource().Task;
            }
            if (RpcGate is { } gate)
            {
                Interlocked.Increment(ref WaitingRpcs);
                await gate;
            }
            return await _i.RpcCallAsync(r).ConfigureAwait(false);
        }
        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string p, Guid? s = null, long l = 0, string? v = null, ulong h = 0,
            SessionConnectMode m = SessionConnectMode.StartNew, long c = 0, List<SubscriptionClaim>? cl = null)
            => SessionConnectAsync(p, s, l, v, h, m, c, cl, Guid.Empty);
        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string p, Guid? s, long l, string? v, ulong h,
            SessionConnectMode m, long c, List<SubscriptionClaim>? cl, Guid instance)
        {
            if (!_up) throw new IOException("Transport offline");
            LastConnectMode = m;
            LastClaims = cl?.Count ?? 0;
            if (ReportReconnectingDuringSessionConnect) { ReportReconnectingDuringSessionConnect = false; OnReconnecting?.Invoke(); }
            if (RejectTokenFor == m)
                return Task.FromResult(new ConnectionSessionConnectResult
                {
                    Success = false,
                    Error = "Token expired",
                    FailureReason = RejectReason,
                });
            if (FailSessionConnectOnce) { FailSessionConnectOnce = false; throw new IOException("Connection reset"); }
            return _i.SessionConnectAsync(p, s, l, v, h, m, c, cl, instance);
        }
        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid s, MetaClientSignature sig) => _i.RegisterClientSignatureAsync(s, sig);
        public async Task<ConnectionSubscribeResult> SubscribeAsync(string e, ushort t)
        {
            if (SubscribeGate is { } g) await g;
            if (RefuseSubscribe == e) return new ConnectionSubscribeResult { Success = false, Error = "Access revoked", IsPermanentFailure = true };
            if (FailSubscribe == e) return new ConnectionSubscribeResult { Success = false, Error = "Corrupt state" };
            var result = await _i.SubscribeAsync(e, t);
            if (SubscribeReplyGate is { } reply)
            {
                Interlocked.Increment(ref WaitingSubscribeReplies);
                await reply;
            }
            return result;
        }
        public async Task<bool> UnsubscribeAsync(string e, ushort t)
        {
            Interlocked.Increment(ref Unsubscribes);
            if (UnsubscribeGate is { } g)
            {
                Interlocked.Increment(ref WaitingUnsubscribes);
                await g;
            }
            return await _i.UnsubscribeAsync(e, t);
        }
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest r) => _i.QueryCallAsync(r);
        public Task SignalCallAsync(SignalCallRequest r) => _i.SignalCallAsync(r);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest r) => _i.SetDebugOptionsAsync(r);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest r) => _i.SendDesyncReportAsync(r);
        public Task AcknowledgeSequenceAsync(long n) => _i.AcknowledgeSequenceAsync(n);
        public Task<string?> GetConfigDownloadUrlAsync(string n, MetaConfigVersion v) => _i.GetConfigDownloadUrlAsync(n, v);
        public void Dispose() => _i.Dispose();

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated;
#pragma warning disable CS0067 // the in-process server reports the end of a session above
        public event Action<string>? OnRequireSessionReconnect;
        public event Action? OnReconnected;
#pragma warning restore CS0067
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
    }
}
