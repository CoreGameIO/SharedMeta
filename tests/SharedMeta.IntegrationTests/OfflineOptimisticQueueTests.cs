using System.Collections.Concurrent;
using MemoryPack;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Network;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Wire compatibility for M2 optional fields (<c>RpcCallRequest.PreserveOfflineTime</c>,
/// <c>SubscribeResponse.OfflineTimeWindowTicks</c>, <c>SubscriptionResult.OfflineTimeWindowTicks</c>).
/// </summary>
public class OfflineQueueWireCompatTests
{
    private static readonly MessagePack.MessagePackSerializerOptions Msgpack = MessagePack.MessagePackSerializerOptions.Standard;
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public void NewOfflineFields_AreOptionalOnMessagePackAndJson()
    {
        var req = new RpcCallRequest { EntityId = "e1", RequestId = 3, CallCounter = 9, PreserveOfflineTime = true };
        var oldReq = MessagePack.MessagePackSerializer.Deserialize<TelemetryWireCompatTests.OldRpcCallRequest>(
            MessagePack.MessagePackSerializer.Serialize(req, Msgpack), Msgpack);
        Assert.Equal(3, oldReq.RequestId);

        var fromOldReq = MessagePack.MessagePackSerializer.Deserialize<RpcCallRequest>(
            MessagePack.MessagePackSerializer.Serialize(new TelemetryWireCompatTests.OldRpcCallRequest { EntityId = "e1", RequestId = 5 }, Msgpack), Msgpack);
        Assert.False(fromOldReq.PreserveOfflineTime);

        var sub = new SubscribeResponse { Success = true, OfflineTimeWindowTicks = TimeSpan.FromHours(24).Ticks, LastClientTimeTicks = 777, IsPermanentFailure = true };
        var roundTripJson = System.Text.Json.JsonSerializer.Deserialize<SubscribeResponse>(
            System.Text.Json.JsonSerializer.Serialize(sub, Json), Json)!;
        Assert.Equal(TimeSpan.FromHours(24).Ticks, roundTripJson.OfflineTimeWindowTicks);
        Assert.Equal(777, roundTripJson.LastClientTimeTicks);
        Assert.True(roundTripJson.IsPermanentFailure);

        var fromOldSubJson = System.Text.Json.JsonSerializer.Deserialize<SubscribeResponse>(
            """{"success":true}""", Json)!;
        Assert.Equal(0, fromOldSubJson.OfflineTimeWindowTicks);
        Assert.Equal(0, fromOldSubJson.LastClientTimeTicks);
        Assert.False(fromOldSubJson.IsPermanentFailure);

        var connResp = new SessionConnectResponse { Success = true, SupportsPersistentOfflineWal = true };
        var roundTripConn = System.Text.Json.JsonSerializer.Deserialize<SessionConnectResponse>(
            System.Text.Json.JsonSerializer.Serialize(connResp, Json), Json)!;
        Assert.True(roundTripConn.SupportsPersistentOfflineWal);
        var fromOldConn = System.Text.Json.JsonSerializer.Deserialize<SessionConnectResponse>(
            """{"success":true}""", Json)!;
        Assert.False(fromOldConn.SupportsPersistentOfflineWal);

        var verdict = new SubscriptionResult { EntityId = "e1", Status = SubscriptionStatus.Refreshed, OfflineTimeWindowTicks = 12345, LastClientTimeTicks = 678 };
        var roundTripVerdict = MessagePack.MessagePackSerializer.Deserialize<SubscriptionResult>(
            MessagePack.MessagePackSerializer.Serialize(verdict, Msgpack), Msgpack);
        Assert.Equal(12345, roundTripVerdict.OfflineTimeWindowTicks);
        Assert.Equal(678, roundTripVerdict.LastClientTimeTicks);
    }
}

/// <summary>
/// End-to-end tests for M0 (health separation, auto-retry pause, <see cref="IOfflineSyncListener"/>),
/// M1 (in-memory offline queue across session loss, unsent Server barriers, poisoned-entity safety,
/// <see cref="ConnectionStatus.WaitingForNetwork"/>, <c>TryReconnectNowAsync</c>, cancellation,
/// queue cap), and M2 (<c>[OfflineReplay]</c> historical time chains, server-gift soft conflict,
/// security clamps, runtime cap kill switch).
/// </summary>
[Collection(TestClusterCollection.Name)]
public class OfflineOptimisticQueueTests
{
    private const ushort StartBuildId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_StartBuild_v0;
    private const ushort CollectBuildId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_CollectBuild_v0;
    private const ushort RecordProgressId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_RecordProgress_v0;
    private const ushort NonIdempotentStepId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_NonIdempotentStep_v0;
    private const ushort ClaimRewardId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_ClaimReward_v0;
    private const ushort ReceiveServerGiftId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IOfflineBaseService_ReceiveServerGift_v0;

    private readonly TestClusterFixture _fixture;

    public OfflineOptimisticQueueTests(TestClusterFixture fixture) => _fixture = fixture;

    // ── M0: Health, retry pause, IOfflineSyncListener ────────────────────

    [Fact(Timeout = 30_000)]
    public async Task M0_OfflineOptimisticCalls_StayHealthyAndPauseRetry_WhileServerCallTriggersUnresponsive()
    {
        var entityId = $"off_m0_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var health = new RecordingHealthListener();
        var sync = new RecordingSyncListener();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                CountOptimisticInBlockingHealth = false,
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0, // manual probe control
                SyncListener = sync,
            },
            health: health,
            healthOptions: new ConnectionHealthOptions
            {
                SoftTimeoutMs = 50,
                HardTimeoutMs = 120,
                RetryIntervalMs = 40,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        // Drop connection and exhaust reconnect -> WaitingForNetwork.
        conn.SimulateReconnectExhausted();
        Assert.True(client.IsWaitingForNetwork);

        var sendsBefore = conn.RpcSendCount;

        // Queue several Optimistic calls offline.
        await api.RecordProgressAsync(1);
        await api.RecordProgressAsync(2);
        await api.RecordProgressAsync(3);

        // Wait past HardTimeoutMs + multiple RetryIntervalMs and pump ProcessPendingBroadcasts.
        await Task.Delay(220);
        client.Dispatcher.ProcessPendingBroadcasts();
        await Task.Delay(80);
        client.Dispatcher.ProcessPendingBroadcasts();

        // Optimistic calls did NOT trigger Slow/Unresponsive AND did NOT spam dead transport.
        Assert.Empty(health.Transitions);
        Assert.Equal(sendsBefore, conn.RpcSendCount);

        // IOfflineSyncListener saw OptimisticPendingCount=3, BlockingPendingCount=0, IsWaitingForNetwork=true.
        Assert.NotEmpty(sync.States);
        var lastSync = sync.States[^1];
        Assert.Equal(3, lastSync.OptimisticPendingCount);
        Assert.Equal(0, lastSync.BlockingPendingCount);
        Assert.True(lastSync.IsWaitingForNetwork);

        // Now issue a blocking Server call while still offline.
        var barrierTask = api.ClaimRewardAsync();
        client.Dispatcher.ProcessPendingBroadcasts();
        Assert.Equal(1, sync.States[^1].BlockingPendingCount);
        Assert.True(sync.States[^1].HasBlockingBarrier);

        // After HardTimeoutMs, blocking health transitions to Unresponsive, still without spamming dead transport.
        await Task.Delay(160);
        client.Dispatcher.ProcessPendingBroadcasts();
        Assert.Contains(ConnectionHealthStatus.Unresponsive, health.Transitions);
        Assert.Equal(sendsBefore, conn.RpcSendCount);

        // Reconnect and verify everything drains cleanly.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        var reward = await barrierTask;
        Assert.Equal(60, reward); // (1+2+3) * 10

        client.Dispatcher.ProcessPendingBroadcasts();
        Assert.Equal(ConnectionHealthStatus.Healthy, health.Transitions[^1]);
        Assert.Equal(0, sync.States[^1].TotalPendingCount);
        Assert.False(sync.States[^1].IsWaitingForNetwork);
    }

    // ── M1: Full offline queue across session loss + Server barrier + WaitingForNetwork ──

    [Fact(Timeout = 30_000)]
    public async Task M1_SessionLost_20OptimisticAndServerBarrier_WaitingForNetwork_ExecutesInOrder()
    {
        var entityId = $"off_m1_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var statuses = new ConcurrentQueue<ConnectionStatus>();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            });
        client.OnConnectionStatusChanged += (s, _) => statuses.Enqueue(s);

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        // Drop network & exhaust transport retries -> WaitingForNetwork (NOT terminal Failed).
        conn.SimulateReconnectExhausted();
        Assert.True(client.IsWaitingForNetwork);
        Assert.Contains(ConnectionStatus.WaitingForNetwork, statuses);
        Assert.DoesNotContain(ConnectionStatus.Failed, statuses);

        // Kill session on server while client is offline.
        await LoseSessionAsync(client);

        // 20 idempotent Optimistic calls while offline.
        for (int i = 1; i <= 20; i++)
            await api.RecordProgressAsync(1);

        // Blocking Server barrier (ClaimReward) called while offline — stays WasTransmitted=false, does NOT fail.
        var claimTask = api.ClaimRewardAsync();
        Assert.False(claimTask.IsCompleted);
        Assert.Equal(21, ((ClientDispatcher)client.Dispatcher).PendingRequestCount);

        // Probe while network is still down -> returns false, stays WaitingForNetwork, barrier still alive.
        Assert.False(await client.TryReconnectNowAsync());
        Assert.True(client.IsWaitingForNetwork);
        Assert.False(claimTask.IsCompleted);

        // Network returns -> TryReconnectNowAsync performs StartNew + Resubscribe + Repredict + 20 Optimistic + ClaimReward.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        Assert.False(client.IsWaitingForNetwork);
        Assert.True(client.IsSessionConnected);

        var reward = await claimTask;
        Assert.Equal(200, reward); // 20 * 10

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(20, serverState.CompletedBuilds);
        Assert.Equal(200, serverState.RewardClaimed);
        Assert.Equal(21, serverState.EventLog.Count);
        Assert.Equal("claim:200", serverState.EventLog[^1]);
        Assert.Equal(serverState.CompletedBuilds, api.State.CompletedBuilds);
        Assert.Equal(serverState.RewardClaimed, api.State.RewardClaimed);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_PoisonedEntity_ServerBarrierAfterLostTransmittedNonIdempotent_FailsWithSessionLost()
    {
        var entityId = $"off_poison_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        // Seed state on server so ClaimReward would grant 10 if it mistakenly executed on rolled-back state.
        await api.RecordProgressAsync(1);

        // Make RPC drop on wire while client still thinks session is connected -> WasTransmitted = true!
        conn.DropRpcCalls = true;
        await api.NonIdempotentStepAsync(5); // CallCounter == 0, WasTransmitted == true

        // Now transport drops -> subsequent Server barrier is queued with WasTransmitted == false.
        conn.SimulateReconnectExhausted();
        var barrierTask = api.ClaimRewardAsync();

        // Lose session on server and reconnect.
        await LoseSessionAsync(client);
        conn.DropRpcCalls = false;
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());

        // Because the non-idempotent call before it was lost on this entity, ClaimReward MUST fail
        // with SessionLostException instead of running on rolled-back state.
        await Assert.ThrowsAsync<SessionLostException>(() => barrierTask);
        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(1, serverState.CompletedBuilds);
        Assert.Equal(0, serverState.RewardClaimed);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_WaitingForNetwork_PeriodicProbe_ReconnectsAutomaticallyWhenNetworkReturns()
    {
        var entityId = $"off_probe_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 60,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        Assert.True(client.IsWaitingForNetwork);

        await api.RecordProgressAsync(4);
        var barrierTask = api.ClaimRewardAsync();

        // Let at least one failed probe fire, then restore network without calling TryReconnectNowAsync.
        await Task.Delay(120);
        Assert.True(client.IsWaitingForNetwork);
        conn.NetworkAvailable = true;

        var reward = await barrierTask;
        Assert.Equal(40, reward);
        Assert.False(client.IsWaitingForNetwork);
        Assert.True(client.IsSessionConnected);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_CancelUnsentServerBarrier_RemovesFromQueueWithoutOrderingHole()
    {
        var entityId = $"off_cancel_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();

        // Queue: Optimistic #1, Server barrier #2 (cancellable), Optimistic #3.
        await api.RecordProgressAsync(1);

        using var cts = new CancellationTokenSource();
        Task<int> cancelledBarrier;
        using (client.WithCallCancellation(cts.Token))
            cancelledBarrier = api.ClaimRewardAsync();

        await api.RecordProgressAsync(2);

        // User closes "waiting for network" modal -> cancels barrier #2 before reconnect.
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledBarrier);

        // Reconnect on the SAME live session (Resume!) — compaction must prevent a RequestId hole.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());

        // Subsequent Server call confirms there is no ordering hole stalling the session.
        var reward = await api.ClaimRewardAsync();
        Assert.Equal(30, reward); // (1 + 2) * 10; cancelled ClaimReward never ran!

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(3, serverState.CompletedBuilds);
        Assert.Equal(30, serverState.RewardClaimed);
        Assert.Equal(new[] { "prog:1", "prog:2", "claim:30" }, serverState.EventLog);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_MaxQueuedCalls_NotifiesListener_AndRejectsWhenConfigured()
    {
        var entityId = $"off_cap_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var sync = new RecordingSyncListener();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
                MaxQueuedCalls = 2,
                RejectWhenQueueFull = true,
                SyncListener = sync,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();

        await api.RecordProgressAsync(1);
        await api.RecordProgressAsync(2);

        // 3rd call hits MaxQueuedCalls=2 and rejects with OfflineQueueFullException.
        await Assert.ThrowsAsync<OfflineQueueFullException>(() => api.ClaimRewardAsync());
        Assert.Single(sync.LimitEvents);
        Assert.Equal((2, 2), sync.LimitEvents[0]);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_OptimisticCall_IgnoresCancellationAndRejectWhenQueueFull()
    {
        var entityId = $"off_opt_safe_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var sync = new RecordingSyncListener();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
                MaxQueuedCalls = 1,
                RejectWhenQueueFull = true,
                SyncListener = sync,
            });

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();

        // 1. Inside WithCallCancellation: Optimistic call + Server barrier, then cancel.
        //    Server barrier cancels; Optimistic call MUST remain queued so local prediction syncs.
        using var cts = new CancellationTokenSource();
        Task<int> cancelledBarrier;
        using (client.WithCallCancellation(cts.Token))
        {
            await api.RecordProgressAsync(3); // queued (1/1)
            // 2. Exceeds MaxQueuedCalls=1 with RejectWhenQueueFull=true:
            //    Optimistic call notifies OnQueueLimitReached, does NOT throw, and stays queued!
            await api.RecordProgressAsync(4); // queued (2/1) + limit event
            // Server barrier exceeds MaxQueuedCalls -> rejected with OfflineQueueFullException.
            await Assert.ThrowsAsync<OfflineQueueFullException>(() => api.ClaimRewardAsync());
        }
        Assert.True(sync.LimitEvents.Count >= 2);

        // Now raise MaxQueuedCalls so we can test cancellation of a Server barrier alongside Optimistic.
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.MaxQueuedCalls = 10;
        using (client.WithCallCancellation(cts.Token))
        {
            await api.RecordProgressAsync(5);
            cancelledBarrier = api.ClaimRewardAsync();
        }
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledBarrier);

        // Reconnect: all 3 Optimistic calls (3+4+5=12) MUST reach the server with zero desync.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        var finalReward = await api.ClaimRewardAsync();
        Assert.Equal(120, finalReward);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(12, serverState.CompletedBuilds);
        Assert.Equal(serverState.CompletedBuilds, api.State.CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_WaitingForNetwork_ServerRejectionOnProbe_ExitsWaitingAndEmitsFailed()
    {
        var entityId = $"off_reject_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var statuses = new ConcurrentQueue<ConnectionStatus>();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 50,
            });
        client.OnConnectionStatusChanged += (s, _) => statuses.Enqueue(s);

        await client.ConnectAsync();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        Assert.True(client.IsWaitingForNetwork);

        // Server refuses the client build — not a network drop.
        conn.ForcedSessionConnectResult = new ConnectionSessionConnectResult
        {
            Success = false,
            Error = "Client version 1.0.0 is below minimum 2.0.0",
            FailureReason = SessionConnectFailureReason.ClientRejected,
        };
        conn.NetworkAvailable = true;

        // Wait for the probe to run once; it must exit WaitingForNetwork and emit terminal Failed.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (client.IsWaitingForNetwork && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.False(client.IsWaitingForNetwork);
        Assert.Contains(ConnectionStatus.Failed, statuses);

        // Ensure probe loop stopped (no repeated probes).
        var connectsAfterFail = conn.SessionConnectCount;
        await Task.Delay(180);
        Assert.Equal(connectsAfterFail, conn.SessionConnectCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task M1_TryReconnectNow_RefreshesAuthTokenBeforeReconnecting()
    {
        var entityId = $"off_auth_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        int refreshCount = 0;

        await using var client = new MetaClient(
            conn,
            new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
            new MetaClientOptions
            {
                PlayerId = $"alice-{Guid.NewGuid():N}",
                ClientAppVersion = "1.0.0",
                ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
                ImmediateMode = true,
                Offline = new OfflineQueueOptions
                {
                    HoldUnsentCallsAcrossSessionLoss = true,
                    WaitForNetworkOnExhaustedReconnect = true,
                    NetworkWaitProbeIntervalMs = 0,
                },
                OnConnectAuthFailedAsync = _ =>
                {
                    refreshCount++;
                    conn.RejectConnectWith401 = false;
                    return Task.FromResult(true);
                },
            });
        client.Resolver.RegisterAllServices();

        await client.ConnectAsync();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        conn.NetworkAvailable = true;
        conn.RejectConnectWith401 = true;

        Assert.True(await client.TryReconnectNowAsync());
        Assert.Equal(1, refreshCount);
        Assert.True(client.IsSessionConnected);
    }

    // ── M2: Historical time on server ([OfflineReplay]) ──────────────────

    [Fact(Timeout = 30_000)]
    public async Task M2_OfflineReplay_TimerChainWithMidOutageServerGift_SucceedsWithoutDesync()
    {
        var entityId = $"off_m2_chain_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        var conn = new ControllableConnection(server.CreateConnection());
        var issues = new List<string>();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            },
            diagnostics: new RecordingDesyncDiagnostics(issues));

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        // Simulate being offline 25 minutes ago:
        //   10:05 (now - 25m): StartBuild(10 min)
        //   10:15 (now - 15m): Server gift delivered directly to the entity grain (HandleCallFromEntityAsync)
        //   10:20 (now - 10m): CollectBuild() -> 15 min >= 10 min -> succeeds!
        //   10:30 (now):       Session was lost -> reconnect -> StartNew + Resubscribe + Repredict + Replay
        var now = DateTime.UtcNow.Ticks;
        var t1005 = now - TimeSpan.FromMinutes(25).Ticks;
        var t1015 = now - TimeSpan.FromMinutes(15).Ticks;
        var t1020 = now - TimeSpan.FromMinutes(10).Ticks;
        var buildDuration = TimeSpan.FromMinutes(10).Ticks;

        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);

        // Enqueue historical offline calls at 10:05 and 10:20 via the dispatcher (mimicking real elapsed offline time).
        var disp = (ClientDispatcher)client.Dispatcher;
        var stateTypeName = typeof(OfflineBaseState).FullName!;
        var optIdem = RpcCallFlags.Optimistic | RpcCallFlags.Idempotent;

        var startTask = disp.SendAsync(entityId, new RpcCall
        {
            MethodId = StartBuildId,
            Payload = MemoryPackSerializer.Serialize(buildDuration),
            ServerTimeTicks = t1005,
        }, stateTypeName, optIdem);

        // Mid-outage server-side gift at 10:15 (does NOT touch player's LastClientTimeTicks!).
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId);
        await grain.HandleCallFromEntityAsync(new RpcCall
        {
            MethodId = ReceiveServerGiftId,
            Payload = MemoryPackSerializer.Serialize(5),
            ServerTimeTicks = t1015,
        });

        var collectTask = disp.SendAsync(entityId, new RpcCall
        {
            MethodId = CollectBuildId,
            Payload = ReadOnlyMemory<byte>.Empty,
            ServerTimeTicks = t1020,
        }, stateTypeName, optIdem);

        // Reconnect at 10:30 -> StartNew + Resubscribe (snapshot includes gift at 10:15) + Repredict (preserves 10:05 & 10:20!) + Resend.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());

        var startOp = await startTask;
        var collectOp = await collectTask;
        Assert.False(startOp.HasError);
        Assert.False(collectOp.HasError);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(5, serverState.GiftsReceived);
        Assert.Equal(1, serverState.CompletedBuilds);
        Assert.Equal(t1020, serverState.LastClientCallTicks);
        Assert.Equal(new[] { "gift:5", "start", "collect" }, serverState.EventLog);

        // Client re-predicted under the preserved historical timestamps -> matches server with zero desync!
        Assert.Equal(serverState.GiftsReceived, api.State.GiftsReceived);
        Assert.Equal(serverState.CompletedBuilds, api.State.CompletedBuilds);
        Assert.Equal(serverState.LastClientCallTicks, api.State.LastClientCallTicks);
        Assert.Equal(serverState.EventLog, api.State.EventLog);
        Assert.Empty(issues);
    }

    // Taken as an old time, a missing one would run the call at the start of the offline window.
    [Theory(Timeout = 30_000)]
    [InlineData(0L)]
    [InlineData(long.MinValue)]
    public async Task M2_OfflineReplay_NoClientTime_RunsAtTheServerTime(long clientTicks)
    {
        var entityId = $"off_m2_zero_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        var conn = new ControllableConnection(server.CreateConnection());
        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}", ManualProbe());
        await client.ConnectAsync();
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        var before = DateTime.UtcNow.Ticks;
        await conn.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = TestStateTypeIds.Of<OfflineBaseState>(),
            RequestId = 1,
            MethodId = StartBuildId,
            Payload = MemoryPackSerializer.Serialize(1L),
            ServerTimeTicks = clientTicks,
            PreserveOfflineTime = true,
        });
        Assert.InRange((await ReadBaseStateAsync(entityId)).LastClientCallTicks, before, DateTime.UtcNow.Ticks);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_OfflineReplay_FutureForward_ExpiredPast_AndRewindBelowWatermark_AreClamped()
    {
        var entityId = $"off_m2_clamp_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        await using var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        await client.CreateResolver().GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        var stateTypeId = TestStateTypeIds.Of<OfflineBaseState>();
        long reqId = 0;

        // 1. Valid historical call 20 minutes ago -> accepted verbatim, sets watermark to t20m.
        var t20m = DateTime.UtcNow.AddMinutes(-20).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = ++reqId,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = t20m,
            CallCounter = 1,
            PreserveOfflineTime = true,
        });
        Assert.Equal(t20m, (await ReadBaseStateAsync(entityId)).LastClientCallTicks);

        // 2. Clock forward (+1 year) -> clamped to silo now!
        var futureTicks = DateTime.UtcNow.AddYears(1).Ticks;
        var beforeFuture = DateTime.UtcNow.Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = ++reqId,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = futureTicks,
            CallCounter = 2,
            PreserveOfflineTime = true,
        });
        var afterFuture = DateTime.UtcNow.Ticks;
        var afterFutureState = await ReadBaseStateAsync(entityId);
        Assert.InRange(afterFutureState.LastClientCallTicks, beforeFuture, afterFuture);

        // 3. Rewind below player's LastClientTimeTicks watermark (back to 10 min ago < now) -> clamped minimally to watermark in EntityGrain!
        var t10m = DateTime.UtcNow.AddMinutes(-10).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = ++reqId,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = t10m,
            CallCounter = 3,
            PreserveOfflineTime = true,
        });
        var afterRewindState = await ReadBaseStateAsync(entityId);
        Assert.Equal(afterFutureState.LastClientCallTicks, afterRewindState.LastClientCallTicks);

        // 4. Expired offline timestamp (> 24h window) -> start of the window, then up to the watermark.
        var expiredTicks = DateTime.UtcNow.AddHours(-30).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = ++reqId,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = expiredTicks,
            CallCounter = 4,
            PreserveOfflineTime = true,
        });
        var afterExpiredState = await ReadBaseStateAsync(entityId);
        Assert.Equal(afterFutureState.LastClientCallTicks, afterExpiredState.LastClientCallTicks);

        // 5. The same call on an entity without a watermark -> start of the window.
        var freshId = $"off_m2_clamp_{Guid.NewGuid():N}";
        await client.CreateResolver().GetServiceAsync<OfflineBaseServiceApiClient>(freshId);
        var beforeFresh = DateTime.UtcNow.AddHours(-24).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = freshId,
            StateTypeId = stateTypeId,
            RequestId = ++reqId,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = expiredTicks,
            CallCounter = 5,
            PreserveOfflineTime = true,
        });
        Assert.InRange((await ReadBaseStateAsync(freshId)).LastClientCallTicks, beforeFresh, DateTime.UtcNow.AddHours(-24).Ticks);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_MaxOfflineReplayWindowCap_Zero_ActsAsEmergencyKillSwitch()
    {
        var entityId = $"off_m2_cap_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            transportOptions: new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) },
            maxOfflineReplayWindowCap: TimeSpan.Zero));
        await using var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        await client.CreateResolver().GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        // Historical call 10 minutes ago must be clamped to now because MaxOfflineReplayWindowCap == Zero.
        var t10m = DateTime.UtcNow.AddMinutes(-10).Ticks;
        var before = DateTime.UtcNow.Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = TestStateTypeIds.Of<OfflineBaseState>(),
            RequestId = 1,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = t10m,
            CallCounter = 1,
            PreserveOfflineTime = true,
        });
        var after = DateTime.UtcNow.Ticks;

        var state = await ReadBaseStateAsync(entityId);
        Assert.InRange(state.LastClientCallTicks, before, after);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_EntityWithoutOfflineReplay_EnforcesStrictSkew()
    {
        var entityId = $"off_m2_noattr_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        await using var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);

        // CounterState has NO [OfflineReplay] -> even with PreserveOfflineTime=true, 10m ago is clamped!
        var t10m = DateTime.UtcNow.AddMinutes(-10).Ticks;
        var before = DateTime.UtcNow.Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = TestStateTypeIds.Of<CounterState>(),
            RequestId = 1,
            MethodId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.ICounterService_Add_v0,
            Payload = PackAddArgs(5, 1),
            ServerTimeTicks = t10m,
            CallCounter = 1,
            PreserveOfflineTime = true,
        });
        var after = DateTime.UtcNow.Ticks;

        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<CounterState>>(entityId).GetEntityStateAsync();
        var state = _fixture.Serializer.Unpack<CounterState>(bytes!)!;
        Assert.InRange(state.LastServerTimeTicks, before, after);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_ServerMethodAndNonIdempotentOptimistic_WithForgedOfflineTime_AreStrictlyClamped()
    {
        var entityId = $"off_m2_sec_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        await using var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        await client.CreateResolver().GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        var stateTypeId = TestStateTypeIds.Of<OfflineBaseState>();
        var forged23hAgo = DateTime.UtcNow.AddHours(-23).Ticks;

        // 1. Server barrier (ClaimReward) with forged PreserveOfflineTime=true & CallCounter=1 -> MUST clamp to now!
        var beforeServer = DateTime.UtcNow.Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = 1,
            MethodId = ClaimRewardId,
            Payload = ReadOnlyMemory<byte>.Empty,
            ServerTimeTicks = forged23hAgo,
            CallCounter = 1,
            PreserveOfflineTime = true,
        });
        var afterServer = DateTime.UtcNow.Ticks;

        var afterServerState = await ReadBaseStateAsync(entityId);
        Assert.NotEqual(forged23hAgo, afterServerState.LastServerBarrierTicks);
        Assert.InRange(afterServerState.LastServerBarrierTicks, beforeServer, afterServer);

        // 2. Non-idempotent Optimistic method (NonIdempotentStep, Idempotent=false) with forged flags -> MUST clamp to now!
        var beforeNonIdem = DateTime.UtcNow.Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = 2,
            MethodId = NonIdempotentStepId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = forged23hAgo,
            CallCounter = 2,
            PreserveOfflineTime = true,
        });
        var afterNonIdem = DateTime.UtcNow.Ticks;

        var afterNonIdemState = await ReadBaseStateAsync(entityId);
        Assert.NotEqual(forged23hAgo, afterNonIdemState.LastClientCallTicks);
        Assert.InRange(afterNonIdemState.LastClientCallTicks, beforeNonIdem, afterNonIdem);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_MonotonicityClamp_UsesMinimalShiftToLastClientTime_AndAllowsSmallJitter()
    {
        var entityId = $"off_m2_mono_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        await using var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        await client.CreateResolver().GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        var stateTypeId = TestStateTypeIds.Of<OfflineBaseState>();
        var t5m = DateTime.UtcNow.AddMinutes(-5).Ticks;

        // 1. Device B (or earlier call) advances player watermark to now - 5m.
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = 1,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = t5m,
            CallCounter = 1,
            PreserveOfflineTime = true,
        });
        Assert.Equal(t5m, (await ReadBaseStateAsync(entityId)).LastClientCallTicks);

        // 2. Small backward clock-sync jitter (500ms < 2s tolerance) passes verbatim without false clamp.
        var tJitter = t5m - TimeSpan.FromMilliseconds(500).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = 2,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = tJitter,
            CallCounter = 2,
            PreserveOfflineTime = true,
        });
        Assert.Equal(tJitter, (await ReadBaseStateAsync(entityId)).LastClientCallTicks);

        // 3. Genuine rewind (Device A replaying now - 20m < watermark now - 5m) clamps minimally to t5m (NOT now!).
        var t20m = DateTime.UtcNow.AddMinutes(-20).Ticks;
        await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entityId,
            StateTypeId = stateTypeId,
            RequestId = 3,
            MethodId = RecordProgressId,
            Payload = MemoryPackSerializer.Serialize(1),
            ServerTimeTicks = t20m,
            CallCounter = 3,
            PreserveOfflineTime = true,
        });
        Assert.Equal(t5m, (await ReadBaseStateAsync(entityId)).LastClientCallTicks);
    }

    [Fact(Timeout = 30_000)]
    public async Task M2_RepredictPending_FastDeviceClockAndMinorRewind_ClampsWithoutDesync()
    {
        var entityId = $"off_m2_fastclk_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        var conn = new ControllableConnection(server.CreateConnection());
        var issues = new List<string>();

        await using var client = CreateOfflineClient(conn, $"alice-{Guid.NewGuid():N}",
            new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            },
            diagnostics: new RecordingDesyncDiagnostics(issues));

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);

        var disp = (ClientDispatcher)client.Dispatcher;
        var stateTypeName = typeof(OfflineBaseState).FullName!;
        var optIdem = RpcCallFlags.Optimistic | RpcCallFlags.Idempotent;
        var now = DateTime.UtcNow.Ticks;

        // 1. Historical call at now - 10m, followed by minor NTP rewind (now - 10m - 200ms),
        //    followed by a call at now - 5m, followed by a fast-clock call +2 hours in the future.
        var t10m = now - TimeSpan.FromMinutes(10).Ticks;
        var tRewind = t10m - TimeSpan.FromMilliseconds(200).Ticks;
        var t5m = now - TimeSpan.FromMinutes(5).Ticks;
        var tFuture = now + TimeSpan.FromHours(2).Ticks;

        var c1 = disp.SendAsync(entityId, new RpcCall { MethodId = RecordProgressId, Payload = MemoryPackSerializer.Serialize(1), ServerTimeTicks = t10m }, stateTypeName, optIdem);
        var c2 = disp.SendAsync(entityId, new RpcCall { MethodId = RecordProgressId, Payload = MemoryPackSerializer.Serialize(2), ServerTimeTicks = tRewind }, stateTypeName, optIdem);
        var c3 = disp.SendAsync(entityId, new RpcCall { MethodId = RecordProgressId, Payload = MemoryPackSerializer.Serialize(3), ServerTimeTicks = t5m }, stateTypeName, optIdem);
        var c4 = disp.SendAsync(entityId, new RpcCall { MethodId = RecordProgressId, Payload = MemoryPackSerializer.Serialize(4), ServerTimeTicks = tFuture }, stateTypeName, optIdem);

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await Task.WhenAll(c1, c2, c3, c4);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(10, serverState.CompletedBuilds);
        Assert.Equal(10, api.State.CompletedBuilds);
        // Client Repredict and server ClampClientTime must agree on the clamped timestamp (<= now + skew, NOT +2h!).
        Assert.True(api.State.LastClientCallTicks < now + TimeSpan.FromSeconds(30).Ticks);
        Assert.Equal(serverState.LastClientCallTicks, api.State.LastClientCallTicks);
        Assert.Empty(issues);
    }

    // The server never runs a call earlier than the player's previous one, whichever device made it.
    [Fact(Timeout = 30_000)]
    public async Task OfflineCalls_AfterThePlayerPlayedOnAnotherDevice_RunAtTheSameTimeOnBothSides()
    {
        var entityId = $"base-{Guid.NewGuid():N}";
        var playerId = $"devices-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var issues = new List<string>();
        await using var client = CreateOfflineClient(conn, playerId, ManualProbe(), diagnostics: new RecordingDesyncDiagnostics(issues));
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);
        var c1 = QueueProgress(client, entityId, 1, TimeSpan.FromMinutes(10));
        var c2 = QueueProgress(client, entityId, 2, TimeSpan.FromMinutes(5));

        await using (var other = CreateOfflineClient(new ControllableConnection(server.CreateConnection()), playerId, null))
        {
            await other.ConnectAsync();
            await (await other.GetServiceAsync<OfflineBaseServiceApiClient>(entityId)).RecordProgressAsync(10);
            await WaitForDrainAsync(other);
        }
        var otherDeviceTicks = (await ReadBaseStateAsync(entityId)).LastClientCallTicks;

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await Task.WhenAll(c1, c2);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(13, serverState.CompletedBuilds);
        Assert.Equal(otherDeviceTicks, serverState.LastClientCallTicks);
        Assert.Equal(serverState.LastClientCallTicks, api.State.LastClientCallTicks);
        Assert.Equal(serverState.EventLog, api.State.EventLog);
        Assert.Empty(issues);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineCallOlderThanTheWindow_RunsAtTheWindowStartOnBothSides(bool sessionLost)
    {
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var issues = new List<string>();
        await using var client = CreateOfflineClient(conn, $"window-{Guid.NewGuid():N}", ManualProbe(), diagnostics: new RecordingDesyncDiagnostics(issues));
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        if (sessionLost) await LoseSessionAsync(client);
        var before = DateTime.UtcNow.AddHours(-24).AddSeconds(-1).Ticks;
        var call = QueueProgress(client, entityId, 7, TimeSpan.FromHours(30));

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await call;

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.InRange(serverState.LastClientCallTicks, before, DateTime.UtcNow.AddHours(-24).AddSeconds(1).Ticks);
        // A Resume that keeps the subscription replays nothing, so only a new snapshot is re-predicted.
        if (sessionLost) Assert.Equal(serverState.LastClientCallTicks, api.State.LastClientCallTicks);
        Assert.Empty(issues);
    }

    // A Server call runs at the current time, and no call after it can run earlier.
    [Fact(Timeout = 30_000)]
    public async Task OfflineCallBehindAServerCall_RunsAtTheSameTimeOnBothSides()
    {
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        var issues = new List<string>();
        await using var client = CreateOfflineClient(conn, $"barrier-{Guid.NewGuid():N}", ManualProbe(), diagnostics: new RecordingDesyncDiagnostics(issues));
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);
        var c1 = QueueProgress(client, entityId, 1, TimeSpan.FromMinutes(10));
        var claim = api.ClaimRewardAsync();
        // Does not change what the reward is computed from: it runs locally before the claim's reply.
        var c2 = QueueCall(client, entityId, CollectBuildId, ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(5));

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await Task.WhenAll(c1, c2, claim);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.True(serverState.LastClientCallTicks >= serverState.LastServerBarrierTicks);
        Assert.Equal(serverState.LastClientCallTicks, api.State.LastClientCallTicks);
        Assert.Equal(new[] { "prog:1", "claim:10", "not_ready" }, serverState.EventLog);
        Assert.Empty(issues);
    }

    private static OfflineQueueOptions ManualProbe() => new()
    {
        HoldUnsentCallsAcrossSessionLoss = true,
        WaitForNetworkOnExhaustedReconnect = true,
        NetworkWaitProbeIntervalMs = 0,
    };

    private static Task QueueProgress(MetaClient client, string entityId, int amount, TimeSpan ago)
        => QueueCall(client, entityId, RecordProgressId, MemoryPackSerializer.Serialize(amount), ago);

    private static Task QueueCall(MetaClient client, string entityId, ushort methodId, ReadOnlyMemory<byte> payload, TimeSpan ago)
        => ((ClientDispatcher)client.Dispatcher).SendAsync(entityId, new RpcCall
        {
            MethodId = methodId,
            Payload = payload,
            ServerTimeTicks = DateTime.UtcNow.Ticks - ago.Ticks,
        }, typeof(OfflineBaseState).FullName!, RpcCallFlags.Optimistic | RpcCallFlags.Idempotent);

    private static async Task WaitForDrainAsync(MetaClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (((ClientDispatcher)client.Dispatcher).PendingRequestCount > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(15);
    }

    // An internal server error answers without a reason; the queue must outlive it on both paths:
    // resuming the old session and starting a new one after the old was lost.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerErrorOnReconnect_KeepsQueueAndRetries(bool sessionLost)
    {
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        await using var client = CreateOfflineClient(conn, $"err-{Guid.NewGuid():N}", new OfflineQueueOptions
        {
            HoldUnsentCallsAcrossSessionLoss = true,
            WaitForNetworkOnExhaustedReconnect = true,
            NetworkWaitProbeIntervalMs = 0,
        });
        var statuses = new ConcurrentQueue<ConnectionStatus>();
        client.OnConnectionStatusChanged += (s, _) => statuses.Enqueue(s);

        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        if (sessionLost) await LoseSessionAsync(client);
        conn.SimulateReconnectExhausted();
        await api.RecordProgressAsync(4);
        await api.RecordProgressAsync(5);

        conn.NetworkAvailable = true;
        conn.StartNewFailsOnly = sessionLost;
        conn.ForcedSessionConnectResult = new ConnectionSessionConnectResult { Success = false, Error = "Storage timeout" };
        Assert.False(await client.TryReconnectNowAsync());
        Assert.False(await client.TryReconnectNowAsync());
        Assert.True(client.IsWaitingForNetwork);
        Assert.DoesNotContain(ConnectionStatus.Failed, statuses);

        conn.ForcedSessionConnectResult = null;
        Assert.True(await client.TryReconnectNowAsync());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (((ClientDispatcher)client.Dispatcher).PendingRequestCount > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.Equal(9, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Equal(9, api.State.CompletedBuilds);
    }

    // ── Session recovery with an entity the server cannot load ───────────

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionRecovery_OneEntityUnavailable_KeepsSessionForTheOthers(bool offlineEnabled)
    {
        var playerId = $"recover-{Guid.NewGuid():N}";
        var healthyId = $"base-{Guid.NewGuid():N}";
        var brokenId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ControllableConnection(server.CreateConnection());
        await using var client = CreateOfflineClient(conn, playerId, offlineEnabled
            ? new OfflineQueueOptions
            {
                HoldUnsentCallsAcrossSessionLoss = true,
                WaitForNetworkOnExhaustedReconnect = true,
                NetworkWaitProbeIntervalMs = 0,
            }
            : null);
        var statuses = new List<ConnectionStatus>();
        client.Dispatcher.OnConnectionStatusChanged += (s, _) => statuses.Add(s);

        await client.ConnectAsync();
        var healthy = await client.GetServiceAsync<OfflineBaseServiceApiClient>(healthyId);
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(brokenId);

        await LoseSessionAsync(client);
        conn.UnavailableEntityId = brokenId;
        await client.ResumeSessionAsync();

        Assert.True(client.IsSessionConnected);
        Assert.Equal(ConnectionStatus.Connected, statuses[^1]);
        Assert.DoesNotContain(ConnectionStatus.Failed, statuses);
        Assert.False(client.IsWaitingForNetwork);

        // The dropped entity is not claimed again: a plain Resume keeps the same session.
        var sessionId = ((ClientDispatcher)client.Dispatcher).SessionId;
        await client.ResumeSessionAsync();
        Assert.Equal(sessionId, ((ClientDispatcher)client.Dispatcher).SessionId);

        await healthy.RecordProgressAsync(5);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (((ClientDispatcher)client.Dispatcher).PendingRequestCount > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.Equal(5, (await ReadBaseStateAsync(healthyId)).CompletedBuilds);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static MetaClient CreateOfflineClient(
        IConnection connection,
        string playerId,
        OfflineQueueOptions? offline,
        IConnectionHealthListener? health = null,
        ConnectionHealthOptions? healthOptions = null,
        IDesyncDiagnostics? diagnostics = null)
    {
        var client = new MetaClient(
            connection,
            new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
            new MetaClientOptions
            {
                PlayerId = playerId,
                ClientAppVersion = "1.0.0",
                ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
                ImmediateMode = true,
                Offline = offline,
                ConnectionHealth = health,
                ConnectionHealthOptions = healthOptions,
                Diagnostics = diagnostics,
            });
        client.Resolver.RegisterAllServices();
        return client;
    }

    private async Task LoseSessionAsync(MetaClient client)
    {
        var sessionId = ((ClientDispatcher)client.Dispatcher).SessionId;
        Assert.NotEqual(Guid.Empty, sessionId);
        await _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId).GracefulDisconnectAsync(sessionId);
    }

    private async Task<OfflineBaseState> ReadBaseStateAsync(string entityId)
    {
        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId).GetEntityStateAsync();
        Assert.NotNull(bytes);
        return _fixture.Serializer.Unpack<OfflineBaseState>(bytes!)!;
    }

    private ReadOnlyMemory<byte> PackAddArgs(int amount, int callerId)
    {
        using var w = _fixture.Serializer.CreateWriter();
        w.Write(amount);
        w.Write(callerId);
        return w.Complete();
    }

    private sealed class RecordingDesyncDiagnostics : IDesyncDiagnostics
    {
        private readonly List<string> _issues;
        public RecordingDesyncDiagnostics(List<string> issues) => _issues = issues;
        public void OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult)
            => _issues.Add($"ResultMismatch:{serviceName}.{methodName}");
        public void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) { }
        public void OnCrossEntityResultMismatch(string serviceName, string methodName, string targetEntityId,
            ushort serverMethodId, byte[] serverResultBytes, byte[] localResultBytes)
            => _issues.Add($"CrossMismatch:{targetEntityId}.{serviceName}.{methodName}");
        public void OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta)
            => _issues.Add($"RandomDesync:{serviceName}.{methodName}");
        public void OnPatchDesync(string serviceName, string methodName, uint serverCrc, uint localCrc)
            => _issues.Add($"PatchDesync:{serviceName}.{methodName}");
        public Task<StateComparisonResult> CompareFullStateAsync(string entityId)
            => Task.FromResult(new StateComparisonResult { IsMatch = true });
    }

    private sealed class RecordingHealthListener : IConnectionHealthListener
    {
        public List<ConnectionHealthStatus> Transitions { get; } = new();
        public void OnConnectionHealthChanged(ConnectionHealthStatus status, long oldestPendingMs, int pendingCount)
            => Transitions.Add(status);
    }

    private sealed class RecordingSyncListener : IOfflineSyncListener
    {
        public List<OfflineSyncState> States { get; } = new();
        public List<(int Queued, int Max)> LimitEvents { get; } = new();
        public void OnOfflineSyncStateChanged(OfflineSyncState state) => States.Add(state);
        public void OnQueueLimitReached(int queuedCount, int maxQueuedCalls) => LimitEvents.Add((queuedCount, maxQueuedCalls));
    }

    /// <summary>
    /// Controllable wrapper over an <see cref="IConnection"/> that can simulate:
    /// transport reconnect exhaustion, offline network outages, per-RPC drops, and 401 auth errors.
    /// </summary>
    private sealed class ControllableConnection : IConnection
    {
        private readonly IConnection _inner;
        private int _rpcSendCount;
        private volatile bool _connected;

        public ControllableConnection(IConnection inner)
        {
            _inner = inner;
            _inner.OnBatch += r => { if (_connected) OnBatch?.Invoke(r); };
            _inner.OnNotice += n => { if (_connected) OnNotice?.Invoke(n); };
        }

        public bool NetworkAvailable = true;
        public bool DropRpcCalls;
        public string? UnavailableEntityId;
        public bool RejectConnectWith401;
        public ConnectionSessionConnectResult? ForcedSessionConnectResult;
        public bool StartNewFailsOnly;
        private int _sessionConnectCount;
        public int RpcSendCount => Volatile.Read(ref _rpcSendCount);
        public int SessionConnectCount => Volatile.Read(ref _sessionConnectCount);

        public void SimulateReconnectExhausted()
        {
            NetworkAvailable = false;
            _connected = false;
            OnReconnecting?.Invoke();
            OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError);
        }

        public string ConnectionId => _inner.ConnectionId;
        public bool IsConnected => _connected && _inner.IsConnected;

        public async Task ConnectAsync()
        {
            if (!NetworkAvailable) throw new IOException("Network unreachable");
            if (RejectConnectWith401) throw new HttpRequestException("401 Unauthorized");
            if (!_inner.IsConnected)
                await _inner.ConnectAsync();
            _connected = true;
        }

        public async Task DisconnectAsync()
        {
            _connected = false;
            await _inner.DisconnectAsync();
        }

        public Task GracefulDisconnectAsync() => _inner.GracefulDisconnectAsync();

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            Interlocked.Increment(ref _rpcSendCount);
            if (!NetworkAvailable || DropRpcCalls || !_connected)
                throw new IOException("Transport offline");
            return await _inner.RpcCallAsync(request).ConfigureAwait(false);
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion,
            ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId,
            List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        {
            Interlocked.Increment(ref _sessionConnectCount);
            if (ForcedSessionConnectResult != null && (!StartNewFailsOnly || mode == SessionConnectMode.StartNew))
                return Task.FromResult(ForcedSessionConnectResult);
            return _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId);
        }

        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => _inner.RegisterClientSignatureAsync(sessionId, signature);
        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => entityId == UnavailableEntityId
                ? Task.FromResult(new ConnectionSubscribeResult { Success = false, Error = "State failed to load" })
                : _inner.SubscribeAsync(entityId, stateTypeId);
        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => _inner.UnsubscribeAsync(entityId, stateTypeId);
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => _inner.QueryCallAsync(request);
        public Task SignalCallAsync(SignalCallRequest request) => _inner.SignalCallAsync(request);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => _inner.SetDebugOptionsAsync(request);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => _inner.SendDesyncReportAsync(request);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
            => _inner.GetConfigDownloadUrlAsync(configTypeName, version);
        public void Dispose() => _inner.Dispose();

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated { add => _inner.OnSessionTerminated += value; remove => _inner.OnSessionTerminated -= value; }
        public event Action<string>? OnRequireSessionReconnect { add => _inner.OnRequireSessionReconnect += value; remove => _inner.OnRequireSessionReconnect -= value; }
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected { add => _inner.OnReconnected += value; remove => _inner.OnReconnected -= value; }
    }
}
