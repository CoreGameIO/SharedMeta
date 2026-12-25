using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// What the game is told about its session and its entities: handlers that throw, entities open while a
/// new session starts, entities the client gives up, a restart, and the connection status.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ClientSessionContinuityTests
{
    private readonly TestClusterFixture _fixture;

    public ClientSessionContinuityTests(TestClusterFixture fixture) => _fixture = fixture;

    // ── Handlers that throw ──

    [Theory(Timeout = 30_000)]
    [InlineData(ConnectionStatus.Reconnecting)]
    [InlineData(ConnectionStatus.Reconnected)]
    [InlineData(ConnectionStatus.Connected)]
    public async Task ThrowingStatusHandler_DoesNotStopTheRecovery(ConnectionStatus throwOn)
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        var threw = 0;
        client.OnConnectionStatusChanged += (status, _) =>
        {
            if (status != throwOn) return;
            threw++;
            throw new InvalidOperationException("UI object used off the main thread");
        };
        var statuses = Record(client);

        await conn.SimulateDropAndReturnAsync();

        Assert.True(await Until(() => client.IsSessionConnected && statuses.Contains(ConnectionStatus.Connected)));
        Assert.True(threw > 0);
        Assert.Equal(new[] { ConnectionStatus.Reconnecting, ConnectionStatus.Reconnected, ConnectionStatus.Connected }, statuses);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(ConnectionStatus.Disconnected)]
    [InlineData(ConnectionStatus.WaitingForNetwork)]
    public async Task ThrowingStatusHandler_DoesNotStopTheWaitForTheNetwork(ConnectionStatus throwOn)
    {
        var conn = NewConnection();
        await using var client = NewClient(conn, probeMs: 50);
        await client.ConnectAsync();
        client.Dispatcher.OnConnectionStatusChanged += (status, _) =>
        {
            if (status == throwOn) throw new InvalidOperationException("UI object used off the main thread");
        };

        conn.SimulateReconnectExhausted();
        Assert.True(client.IsWaitingForNetwork);

        conn.NetworkAvailable = true;
        Assert.True(await Until(() => client.IsSessionConnected));
    }

    [Fact(Timeout = 30_000)]
    public async Task ThrowingSupersedeHandler_DoesNotKeepTheOthersFromHearing()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        var heard = 0;
        client.OnSessionSuperseded += _ => throw new InvalidOperationException("UI object used off the main thread");
        client.OnSessionSuperseded += _ => heard++;

        conn.PushSessionEnd("Session superseded by a new connection");

        Assert.Equal(1, heard);
    }

    // ── A new session while entities are open ──

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewSessionAfterTheRecoveryWasDeclined_SubscribesTheOpenEntitiesAgain(bool byConnect)
    {
        var conn = NewConnection();
        await using var client = NewClient(conn, SessionRecoveryAction.Disconnect);
        await client.ConnectAsync();
        var entity = NewEntity();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));

        await LoseSessionAsync(client);
        await client.ResumeSessionAsync();
        Assert.False(client.IsSessionConnected);

        if (byConnect) await client.ConnectAsync();
        else Assert.True(await client.TryReconnectNowAsync());

        Assert.Same(api, await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity));
        await api.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(2, (await ServerAsync(entity)).CompletedBuilds);
        Assert.Equal(2, api.State.CompletedBuilds);
    }

    // The session is still there, but the transport has given up, and the game connects again.
    [Fact(Timeout = 30_000)]
    public async Task ConnectAfterTheTransportGaveUp_KeepsTheOpenEntitiesInTouch()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn, waitForNetwork: false);
        await client.ConnectAsync();
        var entity = NewEntity();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        conn.SimulateReconnectExhausted();

        conn.NetworkAvailable = true;
        await client.ConnectAsync();
        await using var other = NewClient(NewConnection());
        await other.ConnectAsync();
        await (await other.GetServiceAsync<OfflineBaseServiceApiClient>(entity)).RecordProgressAsync(3);

        Assert.True(await Until(() => api.State.CompletedBuilds == 3), "the broadcast did not arrive");
    }

    [Fact(Timeout = 30_000)]
    public async Task RestartAfterATakeover_LeavesTheEntitiesToTheGame()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        var entity = NewEntity();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await using var otherDevice = await TakeOverAsync(client);
        var subscribes = conn.Subscribes.Count;

        await client.RestartSessionAsync();

        Assert.True(client.IsSessionConnected);
        Assert.False(client.TryGetService<OfflineBaseServiceApiClient>(entity, out _));
        Assert.Equal(subscribes, conn.Subscribes.Count);
    }

    // ── Entities the client gives up ──

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntityTheServerDoesNotServeAnyMore_IsReportedAndDropped(bool refusedForGood)
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        var entity = NewEntity();
        var other = NewEntity();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(other);
        var invalidated = new ConcurrentQueue<(string, Type)>();
        client.ConnectionInvalidated += (id, type) => invalidated.Enqueue((id, type));

        if (refusedForGood) conn.RefusedEntityId = entity;
        else conn.UnavailableEntityId = entity;
        conn.Push(LostSubscription(entity));

        Assert.True(await Until(() => !invalidated.IsEmpty));
        Assert.Equal(new[] { (entity, typeof(OfflineBaseState)) }, invalidated);
        Assert.False(client.TryGetService<OfflineBaseServiceApiClient>(entity, out _));
        Assert.True(client.TryGetService<OfflineBaseServiceApiClient>(other, out _));

        conn.RefusedEntityId = conn.UnavailableEntityId = null;
        var again = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        Assert.NotSame(api, again);
        await again.RecordProgressAsync(1);
        Assert.True(await Until(() => Pending(client) == 0));
        Assert.Equal(1, (await ServerAsync(entity)).CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task GivenUpEntity_IsReportedOnTheGameThread()
    {
        var conn = NewConnection();
        var context = new RecordingContext();
        var entity = NewEntity();
        MetaClient client;
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try { client = NewClient(conn, immediate: false); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        await using var _ = client;
        await client.ConnectAsync();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        SynchronizationContext? raisedOn = null;
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionInvalidated += (_, _) =>
        {
            raisedOn = SynchronizationContext.Current;
            raised.SetResult();
        };

        conn.RefusedEntityId = entity;
        await Task.Run(() => conn.Push(LostSubscription(entity)));

        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(context, raisedOn);
    }

    // ── Restart ──

    [Fact(Timeout = 30_000)]
    public async Task Restart_RefusedByTheServer_SaysWhyAndClosesTheTransport()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        conn.ForcedSessionConnectResult = new ConnectionSessionConnectResult
        {
            Success = false, Error = "update the app", FailureReason = SessionConnectFailureReason.IdentityUnknown,
        };

        var refused = await Assert.ThrowsAsync<MetaSessionConnectException>(() => client.RestartSessionAsync());

        Assert.Equal(SessionConnectFailureReason.IdentityUnknown, refused.FailureReason);
        Assert.False(conn.IsConnected);
    }

    [Fact(Timeout = 30_000)]
    public async Task Restart_WithATokenTheServerRejects_GetsANewOneAndGoesOn()
    {
        var conn = NewConnection();
        var asked = 0;
        await using var client = NewClient(conn, reauthenticate: _ =>
        {
            asked++;
            conn.ForcedSessionConnectResult = null;
            return Task.FromResult(true);
        });
        await client.ConnectAsync();
        var entity = NewEntity();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entity);
        var invalidated = 0;
        client.ConnectionInvalidated += (_, _) => invalidated++;
        conn.ForcedSessionConnectResult = new ConnectionSessionConnectResult
        {
            Success = false, Error = "Authentication is required", FailureReason = SessionConnectFailureReason.AuthenticationRequired,
        };

        await client.RestartSessionAsync();

        Assert.Equal(1, asked);
        Assert.Equal(1, invalidated);
        Assert.True(client.IsSessionConnected);
    }

    // ── Status ──

    [Fact(Timeout = 30_000)]
    public async Task EverySessionTheGameOpens_IsReportedAsConnected()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn, waitForNetwork: false);
        var statuses = Record(client);

        await client.ConnectAsync();
        Assert.Equal(new[] { ConnectionStatus.Connected }, statuses);

        conn.SimulateReconnectExhausted();
        Assert.Equal(ConnectionStatus.Failed, statuses.Last());
        conn.NetworkAvailable = true;
        await client.ConnectAsync();
        Assert.Equal(ConnectionStatus.Connected, statuses.Last());

        await using var otherDevice = await TakeOverAsync(client);
        statuses.Clear();
        await client.RestartSessionAsync();
        Assert.Equal(ConnectionStatus.Connected, statuses.Last());
        Assert.Single(statuses, ConnectionStatus.Connected);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectionLostDuringAProbe_IsReportedAsWaitingAgain()
    {
        var conn = NewConnection();
        await using var client = NewClient(conn);
        await client.ConnectAsync();
        conn.SimulateReconnectExhausted();
        var statuses = Record(client);

        conn.NetworkAvailable = true;
        conn.BeforeSessionAnswer = () =>
        {
            conn.BeforeSessionAnswer = null;
            conn.SimulateReconnectExhausted();
            return Task.CompletedTask;
        };
        Assert.False(await client.TryReconnectNowAsync());

        Assert.True(client.IsWaitingForNetwork);
        Assert.Equal(ConnectionStatus.WaitingForNetwork, statuses.Last());
        Assert.Single(statuses, ConnectionStatus.WaitingForNetwork);
    }

    // ── Helpers ──

    private ControllableConnection NewConnection() => new(new InProcessServer(_fixture.CreateHandlerFactory()));

    private static string NewEntity() => $"continuity-{Guid.NewGuid():N}";

    private static MetaClient NewClient(
        ControllableConnection conn,
        SessionRecoveryAction recovery = SessionRecoveryAction.Reconnect,
        bool immediate = true,
        bool waitForNetwork = true,
        int probeMs = 0,
        Func<Exception, Task<bool>>? reauthenticate = null,
        string? playerId = null)
    {
        var client = new MetaClient(conn, new MemoryPackMetaSerializer(), new MetaClientOptions
        {
            PlayerId = playerId ?? $"continuity-{Guid.NewGuid():N}",
            ClientAppVersion = "1.0.0",
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = immediate,
            Offline = waitForNetwork ? new OfflineQueueOptions { NetworkWaitProbeIntervalMs = probeMs } : null,
            SessionRecoveryHandler = new FixedRecovery(recovery),
            ConnectionHealthOptions = new ConnectionHealthOptions { RetryIntervalMs = 10 },
            OnConnectAuthFailedAsync = reauthenticate,
        });
        client.Resolver.RegisterAllServices();
        return client;
    }

    private async Task<MetaClient> TakeOverAsync(MetaClient client)
    {
        var superseded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnSessionSuperseded += _ => superseded.TrySetResult();
        var other = NewClient(NewConnection(), playerId: client.PlayerId);
        await other.ConnectAsync();
        await superseded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return other;
    }

    private static ConcurrentQueue<ConnectionStatus> Record(MetaClient client)
    {
        var statuses = new ConcurrentQueue<ConnectionStatus>();
        client.OnConnectionStatusChanged += (status, _) => statuses.Enqueue(status);
        return statuses;
    }

    private static int Pending(MetaClient client) => ((ClientDispatcher)client.Dispatcher).PendingRequestCount;

    private static SessionNotice LostSubscription(string entityId) => new()
    {
        SubscriptionLost = new SubscriptionLostNotice { EntityId = entityId, StateTypeId = TestStateTypeIds.Of<OfflineBaseState>() },
    };

    private Task LoseSessionAsync(MetaClient client)
        => _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId)
            .GracefulDisconnectAsync(((ClientDispatcher)client.Dispatcher).SessionId);

    private async Task<OfflineBaseState> ServerAsync(string entityId)
        => _fixture.Serializer.Unpack<OfflineBaseState>(
            await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId).GetEntityStateAsync())!;

    private static async Task<bool> Until(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10);
        }
        return true;
    }

    private sealed class RecordingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => ThreadPool.QueueUserWorkItem(_ =>
            {
                var before = Current;
                SetSynchronizationContext(this);
                try { d(state); }
                finally { SetSynchronizationContext(before); }
            });

        public override SynchronizationContext CreateCopy() => this;
    }
}
