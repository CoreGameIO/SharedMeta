using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Session-bound calls carry the caller's session id. A connection that lost the session — another
/// device took it over, or its own Resume failed — must not be able to tear down or rewire the
/// session that is live now.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionSupersedeTests
{
    private const ushort BumpId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IForcePatchFixtureService_Bump_v1;
    private static readonly string StateType = typeof(ForcePatchFixtureState).FullName!;
    private readonly TestClusterFixture _fixture;

    public SessionSupersedeTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task LateDisconnectOfSupersededConnection_LeavesNewSessionIntact()
    {
        var entityId = $"supersede_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"supersede-{Guid.NewGuid():N}");

        var deviceA = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(deviceA, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(deviceA, entityId, StateType, "1.0.0")).Success);

        var deviceB = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(deviceB, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(deviceB, entityId, StateType, "1.0.0")).Success);

        // Device A's socket closes after B took over.
        await grain.OnTransportDisconnectedAsync(deviceA);
        await grain.UnsubscribeFromEntityAsync(deviceA, entityId, StateType);
        await grain.AcknowledgeSequenceAsync(deviceA, long.MaxValue);
        Assert.False((await grain.SubscribeToEntityAsync(deviceA, entityId, StateType, "1.0.0")).Success);

        var call = await grain.SendToEntityAsync(entityId, StateType, 1, Bump(1), 0, deviceB);
        Assert.False(call.HasError, call.Error);
        Assert.DoesNotContain(call.Operations, op => op.HasError);
    }

    /// <summary>
    /// The network changes: the client resumes its session on a new connection, and the server notices
    /// only later that the old one is dead.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task LateDisconnectOfTheConnectionBeforeAResume_LeavesTheSessionIntact()
    {
        var entityId = $"resumed_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"resumed-{Guid.NewGuid():N}");
        var session = Guid.NewGuid();
        var (oldObserver, newObserver) = (new CountingObserver(), new CountingObserver());
        var oldRef = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(oldObserver);
        var newRef = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(newObserver);

        Assert.True((await grain.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL, oldRef)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(session, entityId, StateType, "1.0.0")).Success);
        Assert.True((await grain.ConnectAsync(session, 0, SessionConnectMode.Resume, 0, new[]
        {
            new SubscriptionClaim { EntityId = entityId, StateTypeName = StateType, LastKnownEntitySequence = 0 },
        }, "1.0.0", 0UL, newRef)).Success);

        // Still held by the dead connection's handler.
        await grain.SetObserverAsync(session, oldRef);
        await grain.OnTransportDisconnectedAsync(session, oldRef);

        var call = await grain.SendToEntityAsync(entityId, StateType, 1, Bump(1), 0, session);
        Assert.DoesNotContain(call.Operations, op => op.HasError);
        await _fixture.GrainFactory.GetGrain<IEntityGrain<ForcePatchFixtureState>>(entityId).HandleCallAsync(Bump(1));
        for (int i = 0; i < 100 && newObserver.Batches == 0; i++) await Task.Delay(20);
        Assert.Equal(1, newObserver.Batches);
        Assert.Equal(0, oldObserver.Batches);

        await grain.OnTransportDisconnectedAsync(session, newRef);
        call = await grain.SendToEntityAsync(entityId, StateType, 2, Bump(1), 0, session);
        Assert.Contains(call.Operations, op => op.HasError);
        GC.KeepAlive(oldObserver);
        GC.KeepAlive(newObserver);
    }

    private sealed class CountingObserver : ISessionObserver
    {
        public int Batches;
        public Task OnBatch(SessionResponse response)
        {
            Interlocked.Increment(ref Batches);
            return Task.CompletedTask;
        }
        public Task OnNotice(SessionNotice notice) => Task.CompletedTask;
        public Task OnEntityDeactivating(string entityId) => Task.CompletedTask;
        public Task OnSessionTerminated(SharedMeta.Core.Diagnostics.MetaSessionEndReason code, string reason) => Task.CompletedTask;
    }

    /// <summary>
    /// The server tells about the end of a session twice: in the answer to a call and in a message of the
    /// grain. The client can have its next session on this connection before the message arrives.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task LateMessagesOfTheLastSession_DoNotReachTheNextOne()
    {
        var player = $"late-{Guid.NewGuid():N}";
        var (handler, sender, observers) = CreateHandler();
        Assert.True((await handler.SessionConnectAsync(StartNew(player))).Success);
        var lastSession = observers.Last();
        await handler.GracefulDisconnectAsync();
        var next = await handler.SessionConnectAsync(StartNew(player));
        Assert.True(next.Success);

        await lastSession.OnBatch(new SessionResponse { SequenceNumber = 1 });
        await lastSession.OnNotice(new SessionNotice());
        await lastSession.OnEntityDeactivating("bag");
        await lastSession.OnSessionTerminated(MetaSessionEndReason.Lost, "late");
        await lastSession.OnSessionTerminated(MetaSessionEndReason.Superseded, "late");
        await observers.Last().OnEntityDeactivating("wallet");

        await sender.WaitAsync("deactivating wallet");
        await Task.Delay(300);
        Assert.Equal(new[] { "deactivating wallet" }, sender.Sent);
        Assert.Equal(next.SessionId, handler.SessionId);
    }

    /// <summary>
    /// A client that restarts its session waits for exactly one notice about the session it left. The
    /// next one is about another device.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task RestartOnTheSameConnection_ItsNoticeIsToldFromAnotherDevice()
    {
        var player = $"restart-{Guid.NewGuid():N}";
        var (handler, sender, _) = CreateHandler();
        Assert.True((await handler.SessionConnectAsync(StartNew(player))).Success);

        var restarted = await handler.SessionConnectAsync(StartNew(player));
        Assert.True(restarted.Success);
        await sender.WaitAsync("terminated", 1);
        Assert.Equal(restarted.SessionId, handler.SessionId);

        var (tablet, _, _) = CreateHandler();
        Assert.True((await tablet.SessionConnectAsync(StartNew(player))).Success);
        await sender.WaitAsync("terminated", 2);
        Assert.False(handler.IsSessionConnected);
    }

    /// <summary>
    /// An entity that has not heard that the player left it goes on sending. The next session does not
    /// have it open, and its client did not ask for any of that.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BroadcastOfAnEntityThatIsNotOpen_IsDropped(bool sessionOpen)
    {
        var player = $"stray-{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>(player);
        var session = Guid.NewGuid();
        var observer = new CountingObserver();
        var reference = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(observer);
        async Task ConnectAsync() => Assert.True((await grain.ConnectAsync(
            session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL, reference)).Success);
        if (sessionOpen) await ConnectAsync();

        await _fixture.GrainFactory.GetGrain<ISessionManagerReference>(player)
            .ReceiveBroadcastAsync("left", StateType, new EntityBroadcast { OpBytes = new byte[] { 1 } }, 1);
        await grain.GetCurrentSessionIdAsync();
        if (!sessionOpen) await ConnectAsync();

        var resumed = await grain.ConnectAsync(session, 0, SessionConnectMode.Resume, 0, null, "1.0.0", 0UL, reference);
        Assert.True(resumed.Success);
        Assert.Empty(resumed.MissedPackets!);
        Assert.Equal(0, observer.Batches);
        GC.KeepAlive(observer);
    }

    /// <summary>
    /// The entity's silo is gone, and telling it that the player leaves takes a whole timeout. The next
    /// session does not wait for that.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntityDoesNotAnswerWhenThePlayerLeaves_NextSessionOpensAllTheSame(bool takenOver)
    {
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"leaving-{Guid.NewGuid():N}");
        var session = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        var hooks = new List<IDisposable>();
        for (int i = 0; i < 3; i++)
        {
            var entityId = $"leaving_{Guid.NewGuid():N}";
            Assert.True((await grain.SubscribeToEntityAsync(session, entityId, StateType, "1.0.0")).Success);
            hooks.Add(LostAnswerFilter.Before(
                _fixture.GrainFactory.GetGrain<IEntityGrain<ForcePatchFixtureState>>(entityId).GetGrainId(),
                nameof(IEntityGrainBase.UnsubscribeAsync), _ => Task.Delay(TimeSpan.FromSeconds(10))));
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (!takenOver) await grain.GracefulDisconnectAsync(session);
        Assert.True((await grain.ConnectAsync(Guid.NewGuid(), 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);

        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 8);
        foreach (var hook in hooks) hook.Dispose();
    }

    private static SessionConnectRequest StartNew(string player) =>
        new() { PlayerId = player, ClientVersion = "1.0.0", Mode = SessionConnectMode.StartNew };

    private (MetaConnectionHandler Handler, RecordingSender Sender, ConcurrentQueue<ISessionObserver> Observers) CreateHandler()
    {
        var factory = DispatchProxy.Create<IGrainFactory, ObserverCapture>();
        var capture = (ObserverCapture)(object)factory;
        capture.Inner = _fixture.GrainFactory;
        var sender = new RecordingSender();
        return (new MetaConnectionHandler("conn", factory, new GeneratedEntityGrainResolver(), sender, NullLogger.Instance),
            sender, capture.Observers);
    }

    public class ObserverCapture : DispatchProxy
    {
        public IGrainFactory Inner = null!;
        public ConcurrentQueue<ISessionObserver> Observers { get; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(Inner, args);
            if (result is ISessionObserver observer) Observers.Enqueue(observer);
            return result;
        }
    }

    private sealed class RecordingSender : IBroadcastSender
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public void SendBroadcast(SessionResponse message) => Sent.Enqueue("batch");
        public void SendNotice(SessionNotice notice) => Sent.Enqueue("notice");
        public void SendSessionTerminated(string reason) => Sent.Enqueue("terminated");
        public void SendEntityDeactivating(string entityId) => Sent.Enqueue("deactivating " + entityId);
        public void SendRequireSessionReconnect(string reason) => Sent.Enqueue("reconnect");
        public void Reset() { }

        public async Task WaitAsync(string message, int count = 1)
        {
            while (Sent.Count(sent => sent == message) < count) await Task.Delay(20);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task GracefulDisconnectWithoutSessionId_IsIgnored()
    {
        var entityId = $"graceful_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"graceful-{Guid.NewGuid():N}");
        var session = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(session, entityId, StateType, "1.0.0")).Success);

        // A connection whose Resume failed has no session id of its own.
        await grain.GracefulDisconnectAsync(Guid.Empty);

        Assert.Equal(session, await grain.GetCurrentSessionIdAsync());
        var call = await grain.SendToEntityAsync(entityId, StateType, 1, Bump(1), 0, session);
        Assert.False(call.HasError, call.Error);
    }

    /// <summary>
    /// The server can still be opening a session for a connection that has left. That session ends when
    /// the client opens the next one, and the client is not to read it as the end of the new one.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task InProcessConnectionReturns_NothingSentToTheOneBeforeArrives()
    {
        var factory = new SenderCapture(_fixture.CreateHandlerFactory());
        using var connection = new InProcessServer(factory).CreateConnection();
        var received = new List<string>();
        connection.OnSessionTerminated += received.Add;
        connection.OnNotice += _ => received.Add("notice");
        connection.OnBatch += _ => received.Add("batch");
        await connection.ConnectAsync();
        await connection.DisconnectAsync();
        await connection.ConnectAsync();
        var batch = new SessionResponse { Operations = new List<SessionOp> { new() } };

        factory.Senders[0].SendSessionTerminated("superseded");
        factory.Senders[0].SendNotice(new SessionNotice());
        factory.Senders[0].SendBroadcast(batch);
        Assert.Empty(received);

        factory.Senders[1].SendBroadcast(batch);
        factory.Senders[1].SendNotice(new SessionNotice());
        factory.Senders[1].SendSessionTerminated("superseded");
        Assert.Equal(new[] { "batch", "notice", "superseded" }, received);
    }

    private sealed class SenderCapture(IMetaConnectionHandlerFactory inner) : IMetaConnectionHandlerFactory
    {
        public readonly List<IBroadcastSender> Senders = new();
        public IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender)
        {
            Senders.Add(broadcastSender);
            return inner.Create(connectionId, broadcastSender);
        }
    }

    private static RpcCall Bump(int value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        global::MemoryPack.MemoryPackSerializer.Serialize(buffer, value);
        return new RpcCall
        {
            MethodId = BumpId,
            Payload = buffer.WrittenSpan.ToArray(),
            CallerId = "test",
            CallerClientVersion = "1.0.0",
        };
    }
}
