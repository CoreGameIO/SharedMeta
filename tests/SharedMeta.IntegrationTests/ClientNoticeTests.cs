using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>What the game is told while nobody pumps, and when a new session changes what it was told before.</summary>
public class ClientNoticeTests
{
    [Fact(Timeout = 20_000)]
    public async Task ImmediateMode_WatchesTheHealthOfCallsByItself()
    {
        var health = new Health();
        var (dispatcher, conn) = await ConnectAsync(d =>
        {
            d.ImmediateMode = true;
            d.ConnectionHealthListener = health;
            d.ConnectionHealthOptions = new ConnectionHealthOptions { SoftTimeoutMs = 300, HardTimeoutMs = 1500, RetryIntervalMs = 200 };
        });
        using var _ = dispatcher;

        var stateType = GameServiceDiscoveryBase.ClientSignature.KnownStateTypes[0];
        conn.NextSubscribe = new ConnectionSubscribeResult { Success = true, StateBytes = [1], EntitySequenceNumber = 5 };
        await dispatcher.SubscribeAsync("entity", stateType);
        var call = dispatcher.SendAsync("entity", new RpcCall { MethodId = 0 }, stateType);
        Assert.Equal(ConnectionHealthStatus.Slow, await health.NextAsync());
        Assert.Equal(ConnectionHealthStatus.Unresponsive, await health.NextAsync());
        Assert.True(conn.Sends.Values.Single() > 1, "a call whose answer was lost is sent again");

        conn.CompleteRpc(1, new SessionResponse { SequenceNumber = 1, Operations = [new SessionOp { EntityId = "entity", RequestId = 1 }] });
        Assert.Equal(ConnectionHealthStatus.Healthy, await health.NextAsync());
        await call;
    }

    [Fact(Timeout = 20_000)]
    public async Task EndOfASlowSpell_IsInTheDiagnosticsLog_WithoutAListener()
    {
        var log = new ConcurrentQueue<string>();
        var (dispatcher, conn) = await ConnectAsync(d =>
        {
            d.ImmediateMode = true;
            d.DiagnosticsLog = log.Enqueue;
            d.ConnectionHealthOptions = new ConnectionHealthOptions { SoftTimeoutMs = 200, HardTimeoutMs = 5000, RetryIntervalMs = 200 };
        });
        using var _ = dispatcher;

        var stateType = GameServiceDiscoveryBase.ClientSignature.KnownStateTypes[0];
        conn.NextSubscribe = new ConnectionSubscribeResult { Success = true, StateBytes = [1], EntitySequenceNumber = 5 };
        await dispatcher.SubscribeAsync("entity", stateType);
        var call = dispatcher.SendAsync("entity", new RpcCall { MethodId = 0 }, stateType);
        while (!log.Any(l => l.Contains("AUTO_RETRY"))) await Task.Delay(20);

        conn.CompleteRpc(1, new SessionResponse { SequenceNumber = 1, Operations = [new SessionOp { EntityId = "entity", RequestId = 1 }] });
        await call;
        while (!log.Any(l => l.Contains("HEALTH_CLEAR"))) await Task.Delay(20);
        await Task.Delay(500);
        Assert.Single(log, l => l.Contains("HEALTH_CLEAR"));
    }

    [Fact(Timeout = 20_000)]
    public async Task PermissionsChangedWhileAway_AreReportedOnReconnect()
    {
        var (dispatcher, conn) = await ConnectAsync(permissions: new PlayerPermissions { Names = ["Shop"], Generation = 5 });
        using var _ = dispatcher;
        var seen = new List<string>();
        dispatcher.PermissionsChanged += p => { seen.Add(string.Join(",", p.Names)); throw new InvalidOperationException("handler"); };

        await ResumeAsync(dispatcher, conn, new PlayerPermissions { Names = ["Shop"], Generation = 6 });
        Assert.Empty(seen);

        // Another silo, restored state: an older number, and still what the server goes by.
        await ResumeAsync(dispatcher, conn, new PlayerPermissions { Names = ["Shop", "Cheat"], Generation = 2 });
        Assert.Equal(["Shop,Cheat"], seen);
        Assert.True(dispatcher.Permissions!.Has("Cheat"));
        Assert.True(dispatcher.IsSessionConnected);
    }

    [Fact(Timeout = 20_000)]
    public async Task PermissionsOfARefusedAttempt_AreNotKept()
    {
        var (dispatcher, conn) = await ConnectAsync(permissions: new PlayerPermissions { Names = ["Shop"], Generation = 5 });
        using var _ = dispatcher;
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            // Registers the signature, which the connection does not answer: the attempt fails half way.
            Success = true, SessionId = dispatcher.SessionId, NeedsSignatureRegistration = true, Permissions = new PlayerPermissions { Generation = 6 },
        };

        await Assert.ThrowsAnyAsync<Exception>(() => dispatcher.ConnectSessionAsync(dispatcher.SessionId, 0, mode: SessionConnectMode.Resume));

        Assert.True(dispatcher.Permissions!.Has("Shop"));
    }

    [Fact(Timeout = 20_000)]
    public async Task StallThatEndsWithAReconnect_IsReportedAsOver()
    {
        var stalls = new Stalls();
        var (dispatcher, conn) = await ConnectAsync(d => d.SessionHealthListener = stalls);
        using var _ = dispatcher;

        await ResumeAsync(dispatcher, conn);
        Assert.Empty(stalls.Seen);

        conn.Notify(new SessionNotice { Stall = new StallNotification { Stage = StallStage.Stalled, OldestMissingRequestId = 3 } });
        await ResumeAsync(dispatcher, conn);
        Assert.Equal([StallStage.Stalled, StallStage.Recovered], stalls.Seen);

        await ResumeAsync(dispatcher, conn);
        Assert.Equal(2, stalls.Seen.Count);
    }

    [Fact(Timeout = 20_000)]
    public async Task StallOfASessionTheGameLeaves_IsReportedAsOver()
    {
        var stalled = new SessionNotice { Stall = new StallNotification { Stage = StallStage.Stalled, OldestMissingRequestId = 3 } };
        var stalls = new Stalls();
        var (dispatcher, conn) = await ConnectAsync(d => d.SessionHealthListener = stalls);
        using var _ = dispatcher;

        conn.Notify(stalled);
        conn.Disconnect(TransportDisconnectReason.ClientRequested);
        Assert.Equal([StallStage.Stalled, StallStage.Recovered], stalls.Seen);

        conn.Notify(stalled);
        conn.Disconnect(TransportDisconnectReason.ServerDisconnect);
        Assert.Equal(4, stalls.Seen.Count);
        stalls.Seen.RemoveRange(2, 2);

        conn.Notify(stalled);
        dispatcher.ResetForRestart();
        Assert.Equal([StallStage.Stalled, StallStage.Recovered, StallStage.Stalled, StallStage.Recovered], stalls.Seen);
    }

    /// <summary>
    /// The push of a session that is just being opened comes before its answer. The generation known
    /// from the old one says nothing about it: another silo, restored state.
    /// </summary>
    [Fact(Timeout = 20_000)]
    public async Task PermissionsPushedWhileTheSessionOpens_AreNotComparedWithTheOldOnes()
    {
        var (dispatcher, conn) = await ConnectAsync(permissions: new PlayerPermissions { Names = ["Shop"], Generation = 5 });
        using var _ = dispatcher;

        conn.Notify(new SessionNotice { Permissions = new PlayerPermissions { Names = ["Old"], Generation = 4 } });
        Assert.True(dispatcher.Permissions!.Has("Shop"));

        conn.Disconnect(TransportDisconnectReason.NetworkError);
        conn.BeforeConnectAnswer = () =>
        {
            conn.Notify(new SessionNotice { Permissions = new PlayerPermissions { Names = ["Cheat"], Generation = 2 } });
            Assert.True(dispatcher.Permissions!.Has("Cheat"));
            // Late.
            conn.Notify(new SessionNotice { Permissions = new PlayerPermissions { Names = ["Later"], Generation = 1 } });
        };
        // Answered before the change that was pushed.
        await ResumeAsync(dispatcher, conn, new PlayerPermissions { Names = ["Shop"], Generation = 1 });
        Assert.True(dispatcher.Permissions!.Has("Cheat"));
    }

    private static async Task<(ClientDispatcher Dispatcher, ScriptedConnection Conn)> ConnectAsync(
        Action<ClientDispatcher>? configure = null, PlayerPermissions? permissions = null)
    {
        var signature = GameServiceDiscoveryBase.ClientSignature;
        var conn = new ScriptedConnection
        {
            Annotated = new ClientSignatureAnnotated
            {
                ClientSignatureHash = signature.SignatureHash,
                ServerToClientStateTypes = Enumerable.Range(0, signature.KnownStateTypes.Count).Select(i => (ushort)i).ToArray(),
            },
        };
        var dispatcher = new ClientDispatcher(conn) { PlayerId = "notice-player", ClientSignature = signature };
        configure?.Invoke(dispatcher);
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true, SessionId = Guid.NewGuid(), IsNewSession = true, Annotated = conn.Annotated, Permissions = permissions,
        };
        await dispatcher.ConnectSessionAsync(Guid.Empty, 0, mode: SessionConnectMode.StartNew);
        return (dispatcher, conn);
    }

    private static Task ResumeAsync(ClientDispatcher dispatcher, ScriptedConnection conn, PlayerPermissions? permissions = null)
    {
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true, SessionId = dispatcher.SessionId, Annotated = conn.Annotated, Permissions = permissions,
        };
        return dispatcher.ConnectSessionAsync(dispatcher.SessionId, 0, mode: SessionConnectMode.Resume);
    }

    private sealed class Health : IConnectionHealthListener
    {
        private readonly ConcurrentQueue<ConnectionHealthStatus> _seen = new();
        private readonly SemaphoreSlim _any = new(0);

        public void OnConnectionHealthChanged(ConnectionHealthStatus status, long oldestPendingMs, int pendingCount)
        {
            _seen.Enqueue(status);
            _any.Release();
        }

        public async Task<ConnectionHealthStatus> NextAsync()
        {
            if (!await _any.WaitAsync(TimeSpan.FromSeconds(10))) throw new TimeoutException("No health status was reported.");
            _seen.TryDequeue(out var status);
            return status;
        }
    }

    private sealed class Stalls : ISessionHealthListener
    {
        public readonly List<StallStage> Seen = new();
        public void OnSessionStalled(StallNotification notification) => Seen.Add(notification.Stage);
        public void OnSessionRecovered(StallNotification notification) => Seen.Add(notification.Stage);
    }
}
