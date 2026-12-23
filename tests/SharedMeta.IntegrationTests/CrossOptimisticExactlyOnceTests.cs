using System.Buffers;
using System.Collections.Concurrent;
using MemoryPack;
using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Server side of idempotent CrossOptimistic calls. The bag, the wallet and the ledger each write
/// their own state, so a crash can leave the first ones changed and the called entity not; the
/// client then sends the call again, and every entity must end up changed exactly once.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class CrossOptimisticExactlyOnceTests
{
    private readonly TestClusterFixture _fixture;
    private readonly string _bagId = $"split_bag_{Guid.NewGuid():N}";
    private readonly string _walletId = $"split_wallet_{Guid.NewGuid():N}";
    private readonly Guid _instance = Guid.NewGuid();

    public CrossOptimisticExactlyOnceTests(TestClusterFixture fixture) => _fixture = fixture;

    private IEntityGrain<SplitBagState> Bag => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitBagState>>(_bagId);
    private IEntityGrain<SplitWalletState> Wallet => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitWalletState>>(_walletId);
    private IEntityGrain<SplitLedgerState> Ledger => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitLedgerState>>(_walletId);

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashBeforeTheCalledEntityIsWritten_ResendChangesEveryEntityOnce(bool targetsRestartToo)
    {
        await EarnAsync(100);
        var buy = Call(Ids.ISplitBagService_Buy_v0, 1, _walletId, 30);

        await CrashInsteadOfWritingAsync(Bag, () => Bag.HandleCallAsync(buy).AsTask());
        if (targetsRestartToo)
        {
            await DeactivateAsync(Wallet);
            await DeactivateAsync(Ledger);
        }
        // Half of the call is on disk: the money is gone, the item is not there.
        Assert.Empty((await StateAsync(Bag)).Items);
        Assert.Equal(70, (await StateAsync(Wallet)).Gold);

        var resent = await Bag.HandleCallAsync(buy);

        Assert.Null(resent.Error);
        Assert.False(resent.AlreadyApplied);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        Assert.Equal(new[] { 30 }, (await StateAsync(Ledger)).Entries);

        Assert.True((await Bag.HandleCallAsync(buy)).AlreadyApplied);

        // The next call is a new one everywhere.
        Assert.Null((await Bag.HandleCallAsync(Call(Ids.ISplitBagService_Buy_v0, 2, _walletId, 30))).Error);
        Assert.Equal(new[] { 100, -30, -30 }, (await StateAsync(Wallet)).Log);
        Assert.Equal(new[] { 30, 30 }, (await StateAsync(Bag)).Items);
    }

    /// <summary>
    /// The method reads the wallet, then spends. Read again after the crash, the wallet would show
    /// what is left, and the repeat would refuse the purchase that was already paid for.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ResendReadsWhatTheFirstRunRead()
    {
        await EarnAsync(40);
        var buy = Call(Ids.ISplitBagService_BuyIfRich_v0, 1, _walletId, 30);

        await CrashInsteadOfWritingAsync(Bag, () => Bag.HandleCallAsync(buy).AsTask());
        await DeactivateAsync(Wallet);
        Assert.Equal(10, (await StateAsync(Wallet)).Gold);

        await Bag.HandleCallAsync(buy);

        var bag = await StateAsync(Bag);
        Assert.Equal(new[] { 30 }, bag.Items);
        Assert.Equal(0, bag.Refused);
        Assert.Equal(new[] { 40, -30 }, (await StateAsync(Wallet)).Log);
    }

    /// <summary>
    /// Two hops bag → wallet → ledger; the crash comes after the second ledger write and before the
    /// second wallet write. The resend must skip the first branch whole and, in the second, only the
    /// ledger.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CrashDeepInTheSecondBranch_ResendContinuesFromThere()
    {
        await EarnAsync(100);
        var buy = Call(Ids.ISplitBagService_BuyTwo_v0, 1, _walletId, 10, 20);

        await CrashInsteadOfWritingAsync(Wallet, async () =>
        {
            var failed = await Bag.HandleCallAsync(buy);
            if (failed.Error != null) throw new IOException(failed.Error);
        }, skip: 1);
        await DeactivateAsync(Bag);
        Assert.Equal(new[] { 100, -10 }, (await StateAsync(Wallet)).Log);
        Assert.Equal(new[] { 10, 20 }, (await StateAsync(Ledger)).Entries);

        Assert.Null((await Bag.HandleCallAsync(buy)).Error);

        Assert.Equal(new[] { 10, 20 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -10, -20 }, (await StateAsync(Wallet)).Log);
        Assert.Equal(new[] { 10, 20 }, (await StateAsync(Ledger)).Entries);
    }

    /// <summary>
    /// A lazy policy could write one half of the call and lose the other. Only idempotent calls that
    /// change other entities pay for the write.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task LazyPersistence_WritesEveryEntityOfAnIdempotentCall()
    {
        await EarnAsync(100);
        using var _ = _fixture.UsePersistencePolicy(PersistencePolicy.OnDeactivationOnly());
        var before = Writes();

        await Bag.HandleCallAsync(Call(Ids.ISplitBagService_BuyPlain_v0, 0, _walletId, 5));
        await Bag.HandleCallAsync(Call(Ids.ISplitBagService_Put_v0, 1, 7));
        Assert.Equal(before, Writes());

        await Bag.HandleCallAsync(Call(Ids.ISplitBagService_Buy_v0, 2, _walletId, 30));
        Assert.Equal((before.Bag + 1, before.Wallet + 1, before.Ledger + 1), Writes());
    }

    /// <summary>A target whose answer is lost is asked again by the calling entity, inside the same call.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetAnswerLost_CallSucceedsWithOneEffect()
    {
        await EarnAsync(100);
        LostAnswerFilter.LoseAnswers(Wallet.GetGrainId(), nameof(IEntityGrainBase.HandleCallFromEntityAsync));

        var result = await Bag.HandleCallAsync(Call(Ids.ISplitBagService_Buy_v0, 1, _walletId, 30));

        Assert.Null(result.Error);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        Assert.Equal(new[] { 30 }, (await StateAsync(Ledger)).Entries);
    }

    /// <summary>
    /// The write failed but the grain lives on, with the effect and its mark in memory. The repeat
    /// runs nothing, and still must not report as done what a crash would undo. The bag repeats the
    /// wallet's part itself; its own failed write goes to whoever called it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task WriteFailedInALiveEntity_RepeatFinishesItBeforeAnswering()
    {
        await EarnAsync(100);
        using var _ = _fixture.UsePersistencePolicy(PersistencePolicy.OnDeactivationOnly());
        var buy = Call(Ids.ISplitBagService_Buy_v0, 1, _walletId, 30);
        var before = Writes();

        CountingGrainStorage.FailWrites(Wallet.GetGrainId(), times: 1);
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 1);
        await Assert.ThrowsAnyAsync<Exception>(() => Bag.HandleCallAsync(buy).AsTask());
        Assert.Equal((before.Bag, before.Wallet + 1), (Writes().Bag, Writes().Wallet));

        Assert.True((await Bag.HandleCallAsync(buy)).AlreadyApplied);

        Assert.Equal((before.Bag + 1, before.Wallet + 1), (Writes().Bag, Writes().Wallet));
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
    }

    /// <summary>
    /// The called entity is lost on the way while the session lives. An error would make the client
    /// drop a call that may be half applied, so the session asks again. What happened in the attempt
    /// whose answer was lost it cannot tell: the game starts over, with this call answered.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityLostOnTheWay_SessionAsksAgainAndTheGameStartsOver()
    {
        await EarnAsync(100);
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var alice = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        var resolver = alice.CreateResolver();
        await resolver.GetServiceAsync<SplitBagServiceApiClient>(_bagId);
        await resolver.GetServiceAsync<SplitWalletServiceApiClient>(_walletId);
        var startedOver = StartedOver(alice);
        var pushed = new ConcurrentQueue<SessionOp>();
        alice.Connection.OnBatch += b => { foreach (var o in b.Operations) if (o.RequestId == 1) pushed.Enqueue(o); };

        LostAnswerFilter.LoseAnswers(Bag.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        var response = await alice.Connection.RpcCallAsync(Request(1, Ids.ISplitBagService_Buy_v0, counter: 1, 30));

        // Acknowledged now, answered later: the session does not keep the request waiting.
        Assert.Empty(response.Operations);
        await WaitForAsync(() => !pushed.IsEmpty);
        var op = Assert.Single(pushed);
        Assert.Null(op.Error);
        Assert.True(op.AlreadyApplied);
        await startedOver;
        var bag = await resolver.GetServiceAsync<SplitBagServiceApiClient>(_bagId);
        var wallet = await resolver.GetServiceAsync<SplitWalletServiceApiClient>(_walletId);
        Assert.Equal(new[] { 30 }, bag.State.Items);
        Assert.Equal(70, wallet.State.Gold);

        var next = await alice.Connection.RpcCallAsync(Request(1, Ids.ISplitBagService_Buy_v0, counter: 2, 20));
        var nextOp = Assert.Single(next.Operations, o => o.RequestId == 1);
        Assert.Null(nextOp.Error);
        Assert.False(nextOp.AlreadyApplied);
        Assert.Equal(new[] { 100, -30, -20 }, (await StateAsync(Wallet)).Log);
    }

    private static Task StartedOver(TestClientSetup client)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MetaClient.OnConnectionStatusChanged += (_, detail) => { if (detail == "Session restarted") done.TrySetResult(); };
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// The storage fails twice under a player's call. No error reaches the game, the predicted change
    /// stays, and the client ends up with what the server has.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task WriteFailsUnderAClientCall_TheGameSeesNoError()
    {
        await using var alice = await ConnectAsync();
        var resolver = alice.CreateResolver();
        var bag = await resolver.GetServiceAsync<SplitBagServiceApiClient>(_bagId);
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 2);

        await bag.PutAsync(1);
        await bag.PutAsync(2);

        await WaitForAsync(async () => (await StateAsync(Bag)).Items.SequenceEqual(new[] { 1, 2 }));
        await WaitForAsync(() => ((SharedMeta.Client.ClientDispatcher)alice.MetaClient.Dispatcher).PendingRequestCount == 0);
        Assert.Equal(new[] { 1, 2 }, bag.State.Items);
        Assert.Empty(alice.DetectedIssues);
    }

    /// <summary>
    /// The client is told to reload the entities while one of them still cannot answer. It must keep
    /// trying: dropped, the entity would stay stale on this client for good.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task EntityStillUnreachableWhenReloaded_ClientTriesAgain()
    {
        await EarnAsync(100);
        await using var alice = await ConnectAsync();
        ((SharedMeta.Client.ClientDispatcher)alice.MetaClient.Dispatcher).ConnectionHealthOptions.RetryIntervalMs = 200;
        var resolver = alice.CreateResolver();
        var bag = await resolver.GetServiceAsync<SplitBagServiceApiClient>(_bagId);
        await resolver.GetServiceAsync<SplitWalletServiceApiClient>(_walletId);
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 1);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), nameof(IEntityGrainBase.SubscribeAsync), times: 2);

        await bag.BuyPlainAsync(_walletId, 30);

        // The client predicted its own purchase; a change by someone else reaches it only through the
        // reload, behind the number the session never saw.
        await WaitForAsync(async () => (await StateAsync(Bag)).Items.Count == 1);
        Assert.Null((await Bag.HandleCallAsync(Call(Ids.ISplitBagService_Put_v0, 0, 9))).Error);
        await WaitForAsync(() => bag.State.Items.SequenceEqual(new[] { 30, 9 }) && resolver.GetState<SplitWalletState>(_walletId).Gold == 70);
        await bag.PutAsync(7);
        await WaitForAsync(async () => (await StateAsync(Bag)).Items.SequenceEqual(new[] { 30, 9, 7 }));
        Assert.Equal(new[] { 30, 9, 7 }, bag.State.Items);
    }

    /// <summary>
    /// A purchase made offline is sent later and keeps its time, as an Optimistic call does. Without a
    /// key it runs at the server's time.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OfflineTime_IsKeptForAnIdempotentCall()
    {
        await EarnAsync(100);
        await using var alice = await ConnectAsync();
        await alice.CreateResolver().GetServiceAsync<SplitBagServiceApiClient>(_bagId);
        var tenMinutesAgo = DateTime.UtcNow.AddMinutes(-10).Ticks;

        var offline = Request(1, Ids.ISplitBagService_Buy_v0, counter: 1, 10);
        offline.ServerTimeTicks = tenMinutesAgo;
        await alice.Connection.RpcCallAsync(offline);
        Assert.Equal(tenMinutesAgo, (await StateAsync(Bag)).LastBuyTicks);

        var plain = Request(2, Ids.ISplitBagService_BuyPlain_v0, counter: 0, 10);
        plain.ServerTimeTicks = tenMinutesAgo;
        plain.PreserveOfflineTime = true;
        await alice.Connection.RpcCallAsync(plain);
        Assert.True((await StateAsync(Bag)).LastBuyTicks > DateTime.UtcNow.AddMinutes(-1).Ticks);
    }

    private async Task<TestClientSetup> ConnectAsync()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            new SharedMeta.Server.Core.Transport.MetaTransportOptions { MaxClientTimeSkew = TimeSpan.FromSeconds(30) }));
        var client = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        return client;
    }

    private async Task CrashInsteadOfWritingAsync(IEntityGrainBase grain, Func<Task> call, int skip = 0)
    {
        var id = grain.GetGrainId();
        CountingGrainStorage.FailWrites(id, skip);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(call);
            await DeactivateAsync(grain);
        }
        finally
        {
            CountingGrainStorage.StopFailingWrites(id);
        }
    }

    private static async Task DeactivateAsync(IEntityGrainBase grain)
    {
        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        // DeactivateOnIdle schedules; let the activation go before the next call lands.
        await Task.Delay(200);
    }

    private async Task EarnAsync(int amount)
        => Assert.Null((await Wallet.HandleCallAsync(Call(Ids.ISplitWalletService_Earn_v0, 0, amount))).Error);

    private (int Bag, int Wallet, int Ledger) Writes() => (
        CountingGrainStorage.WriteCount(Bag.GetGrainId(), "entity"),
        CountingGrainStorage.WriteCount(Wallet.GetGrainId(), "entity"),
        CountingGrainStorage.WriteCount(Ledger.GetGrainId(), "entity"));

    private async Task<TState> StateAsync<TState>(IEntityGrain<TState> grain) where TState : class, ISharedState, new()
    {
        var bytes = await grain.GetEntityStateAsync();
        return bytes == null ? new TState() : _fixture.Serializer.Unpack<TState>(bytes)!;
    }

    private RpcCall Call(ushort methodId, long counter, params object[] args) => new()
    {
        MethodId = methodId,
        Payload = Pack(args),
        CallerId = "p1",
        CallerClientVersion = "1.0.0",
        ClientInstanceId = _instance,
        CallCounter = counter,
        IsCrossOptimistic = true,
        ServerTimeTicks = DateTime.UtcNow.Ticks,
    };

    private RpcCallRequest Request(long requestId, ushort methodId, long counter, int price) => new()
    {
        EntityId = _bagId,
        StateTypeId = TestStateTypeIds.Of<SplitBagState>(),
        RequestId = requestId,
        MethodId = methodId,
        Payload = Pack(_walletId, price),
        CallCounter = counter,
        IsCrossOptimistic = true,
        ServerTimeTicks = DateTime.UtcNow.Ticks,
    };

    private static byte[] Pack(params object[] args)
    {
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var arg in args) MemoryPackSerializer.Serialize(arg.GetType(), buffer, arg);
        return buffer.WrittenSpan.ToArray();
    }

    private static Task WaitForAsync(Func<bool> condition) => WaitForAsync(() => Task.FromResult(condition()));

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in 10s.");
            await Task.Delay(20);
        }
    }
}
