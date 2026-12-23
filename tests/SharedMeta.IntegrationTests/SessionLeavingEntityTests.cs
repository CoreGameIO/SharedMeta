using System.Buffers;
using System.Collections.Concurrent;
using MemoryPack;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A session stops following an entity: what becomes of the answers that still wait for earlier
/// changes, and of the entity's own list of subscribers.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionLeavingEntityTests : IAsyncLifetime
{
    private static readonly string StateType = typeof(IdempotentState).FullName!;

    private readonly TestClusterFixture _fixture;
    private readonly string _playerId = $"leaving_player_{Guid.NewGuid():N}";
    private readonly string _entityId = $"leaving_entity_{Guid.NewGuid():N}";
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Observer _observer = new();

    public SessionLeavingEntityTests(TestClusterFixture fixture) => _fixture = fixture;

    private ISessionManager Session => _fixture.GrainFactory.GetGrain<ISessionManager>(_playerId);
    private ISessionManagerReference SessionReference => _fixture.GrainFactory.GetGrain<ISessionManagerReference>(_playerId);
    private IEntityGrain<IdempotentState> Entity => _fixture.GrainFactory.GetGrain<IEntityGrain<IdempotentState>>(_entityId);

    public async Task InitializeAsync()
    {
        await ConnectAsync(_sessionId, _observer);
        var subscribed = await Session.SubscribeToEntityAsync(_sessionId, _entityId, StateType, "1.0.0");
        Assert.True(subscribed.Success, subscribed.Error);
    }

    public async Task DisposeAsync()
    {
        await Session.GracefulDisconnectAsync(await Session.GetCurrentSessionIdAsync());
        GC.KeepAlive(_observer);
    }

    [Fact(Timeout = 60_000)]
    public async Task ClientUnsubscribes_AnswerThatWaitedIsDelivered()
    {
        await SendBehindAGapAsync(Ids.IIdempotentService_AddPlain_v0, counter: 0);

        await Session.UnsubscribeFromEntityAsync(_sessionId, _entityId, StateType);

        var answer = await _observer.WaitForAnswerAsync(1);
        Assert.Null(answer.Error);
        Assert.False(answer.OpBytes.IsEmpty);
        Assert.False(await EntityHasSubscriberAsync());
    }

    [Fact(Timeout = 60_000)]
    public async Task EntityRevokes_IdempotentCallIsReportedAsApplied()
    {
        await SendBehindAGapAsync(Ids.IIdempotentService_Add_v0, counter: 1);

        await SessionReference.NotifySubscriptionRevokedAsync(_entityId, StateType);

        Assert.True((await _observer.WaitForAnswerAsync(1)).AlreadyApplied);
    }

    /// <summary>
    /// The result would be replayed on a copy that lacks the changes before it, so the client only
    /// learns that it is lost.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task EntityRevokes_PlainCallGetsAnError()
    {
        await SendBehindAGapAsync(Ids.IIdempotentService_AddPlain_v0, counter: 0);

        await SessionReference.NotifySubscriptionRevokedAsync(_entityId, StateType);

        var answer = await _observer.WaitForAnswerAsync(1);
        Assert.Contains("was applied", answer.Error);
        Assert.True(answer.OpBytes.IsEmpty);
    }

    /// <summary>
    /// The client left the entity while its connection was dead, and the server has not noticed either.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_LeavesEntitiesTheClientNoLongerClaims(bool claimsAnother)
    {
        var other = $"leaving_other_{Guid.NewGuid():N}";
        var claims = new List<SubscriptionClaim>();
        if (claimsAnother) claims.Add(new SubscriptionClaim { EntityId = other, StateTypeName = StateType });

        var resumed = await Session.ConnectAsync(_sessionId, 0, SessionConnectMode.Resume, 0, claims, "1.0.0", 0UL, null, _instance);

        Assert.True(resumed.Success, resumed.Error);
        Assert.False(await EntityHasSubscriberAsync());
        Assert.Contains(await SendAsync(1, Ids.IIdempotentService_AddPlain_v0, 0), op => op.RequestId == 1 && op.HasError);
    }

    /// <summary>A caller without claims says nothing about them.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ResumeWithoutClaims_KeepsTheSubscriptions()
    {
        var resumed = await Session.ConnectAsync(_sessionId, 0, SessionConnectMode.Resume, 0, null, "1.0.0", 0UL, null, _instance);

        Assert.True(resumed.Success, resumed.Error);
        Assert.True(await EntityHasSubscriberAsync());
    }

    [Fact(Timeout = 60_000)]
    public async Task NewSession_TellsTheOldObserverOnce_AndSendsItNothingMore()
    {
        var newer = new Observer();
        var newSessionId = Guid.NewGuid();
        await ConnectAsync(newSessionId, newer);
        Assert.False(await EntityHasSubscriberAsync());
        var subscribed = await Session.SubscribeToEntityAsync(newSessionId, _entityId, StateType, "1.0.0");
        Assert.True(subscribed.Success, subscribed.Error);

        await Entity.HandleCallAsync(Call("someone else", Ids.IIdempotentService_AddPlain_v0, 0));

        await newer.WaitForBatchAsync();
        await WaitForAsync(() => !_observer.Ended.IsEmpty);
        Assert.Equal(new[] { MetaSessionEndReason.Superseded }, _observer.Ended);
        Assert.Empty(_observer.Ops);
        GC.KeepAlive(newer);
    }

    /// <summary>
    /// The entity changes while the player is not on its list, and nobody tells the session, so the
    /// answer to the next call has a number too far ahead.
    /// </summary>
    private async Task SendBehindAGapAsync(ushort methodId, long counter)
    {
        await Entity.UnsubscribeAsync(_playerId);
        await Entity.HandleCallAsync(Call("someone else", Ids.IIdempotentService_AddPlain_v0, 0));
        await Entity.SubscribeAsync(_playerId, SessionReference, "1.0.0", 0, _instance);

        Assert.Empty(await SendAsync(1, methodId, counter));
    }

    private async Task<List<SessionOp>> SendAsync(long requestId, ushort methodId, long counter)
        => (await Session.SendToEntityAsync(_entityId, StateType, requestId, Call(_playerId, methodId, counter), 0, _sessionId)).Operations;

    private async Task<bool> EntityHasSubscriberAsync()
        => !(await Entity.HandleCallAsync(Call(_playerId, Ids.IIdempotentService_AddPlain_v0, 0))).CallerNotSubscribed;

    private RpcCall Call(string callerId, ushort methodId, long counter)
    {
        var payload = new ArrayBufferWriter<byte>();
        MemoryPackSerializer.Serialize(payload, 1);
        return new RpcCall
        {
            MethodId = methodId,
            Payload = payload.WrittenSpan.ToArray(),
            CallerId = callerId,
            CallerClientVersion = "1.0.0",
            CallCounter = counter,
            ClientInstanceId = counter > 0 ? _instance : Guid.Empty,
        };
    }

    private async Task ConnectAsync(Guid sessionId, Observer observer)
    {
        var reference = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(observer);
        var connected = await Session.ConnectAsync(sessionId, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL, reference, _instance);
        Assert.True(connected.Success, connected.Error);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Nothing came within 10 seconds.");
            await Task.Delay(20);
        }
    }

    private sealed class Observer : ISessionObserver
    {
        public readonly ConcurrentQueue<SessionOp> Ops = new();
        public readonly ConcurrentQueue<MetaSessionEndReason> Ended = new();

        public Task WaitForBatchAsync() => WaitForAsync(() => !Ops.IsEmpty);

        public async Task<SessionOp> WaitForAnswerAsync(long requestId)
        {
            await WaitForAsync(() => Ops.Any(op => op.RequestId == requestId));
            return Ops.Single(op => op.RequestId == requestId);
        }

        public Task OnBatch(SessionResponse response)
        {
            foreach (var op in response.Operations) Ops.Enqueue(op);
            return Task.CompletedTask;
        }

        public Task OnNotice(SessionNotice notice) => Task.CompletedTask;
        public Task OnEntityDeactivating(string entityId) => Task.CompletedTask;

        public Task OnSessionTerminated(MetaSessionEndReason reason, string message)
        {
            Ended.Enqueue(reason);
            return Task.CompletedTask;
        }
    }
}
