using System.Collections.Concurrent;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

// Things that happen at the same time as a snapshot is on its way or being installed.
public partial class CrossOptimisticClientTests
{
    /// <summary>
    /// The server stopped after the wallet had refused. The session goes on, so only the wallet comes
    /// back, and nothing is missing in it: the refusal is all there is to learn, and the bag and the
    /// ledger still show the purchase.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallRefusedInPart_OnlyTheWalletComesBack_TheOthersAreCorrected()
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.HoldPushes = true;
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -90);
        await StopBeforeTheBagWritesAsync(alice, () => alice.Bag.BuyAsync(_walletId, 30));
        alice.Connection.HoldPushes = false;
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);

        await alice.ReconnectAsync();
        await alice.SettledAsync();
        await WaitForAsync(() => alice.Bag.State.Refused == 1);

        await AssertCopiesAsync(alice);
        Assert.Empty(alice.Bag.State.Items);
        Assert.Empty(alice.Ledger.State.Entries);
    }

    /// <summary>
    /// The session is back and its snapshots wait for the game thread, which makes a purchase in the
    /// meantime. The answer comes before they are installed, and they do not contain the purchase.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public Task CallAnsweredWhileAReconnectInstalls_KeepsItsEffect() => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false);
        alice.Connection.SimulateReconnectExhausted();
        alice.Connection.Push(Lost("wallet"));
        var answered = new ManualResetEventSlim();
        alice.Connection.BeforeRpcAnswer = _ =>
        {
            answered.Set();
            return Task.CompletedTask;
        };

        alice.Connection.NetworkAvailable = true;
        var reconnected = Task.Run(() => alice.Client.TryReconnectNowAsync());
        KeepGameThreadBusy(() =>
        {
            Assert.True(SpinWait.SpinUntil(() => alice.Dispatcher.IsSessionConnected, 10_000));
            _ = alice.Bag.BuyAsync(_walletId, 30);
            Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
            Assert.True(answered.Wait(10_000));
            Thread.Sleep(50);
        });
        Assert.True(await reconnected);
        await alice.SettledAsync();

        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
        await AssertCopiesAsync(alice);
    });

    /// <summary>
    /// Somebody else changes the wallet after its snapshot was taken, and the broadcast overtakes the
    /// snapshot. It is not sent again.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BroadcastThatOvertakesASnapshot_IsNotLost(bool opening)
    {
        await using var alice = await OpenAsync(gold: 100);
        if (opening) await alice.Client.Resolver.DisconnectAsync<SplitWalletState>(_walletId);
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            snapshotTaken.TrySetResult();
            await deliver.Task;
        };

        var opened = Task.CompletedTask;
        if (opening) opened = alice.OpenAsync("w");
        else alice.Connection.Push(Lost("wallet"));
        await snapshotTaken.Task;
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
        await Task.Delay(100);
        deliver.SetResult();
        await opened;
        await Task.Delay(100);

        Assert.Equal(new[] { 100, 5 }, alice.Wallet.State.Log);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 6);
        await WaitForAsync(() => alice.Wallet.State.Log.Contains(6));
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The player changes the wallet after its snapshot was taken, and has the answer before the snapshot.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnCallAnsweredBeforeAnOlderSnapshotArrives_KeepsItsEffect(bool optimistic)
    {
        await using var alice = await OpenAsync(gold: 100);
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            snapshotTaken.TrySetResult();
            await deliver.Task;
        };

        alice.Connection.Push(Lost("wallet"));
        await snapshotTaken.Task;
        if (optimistic) await alice.Wallet.EarnAsync(7);
        else await alice.Wallet.GrantAsync(7);
        await alice.SettledAsync();
        Assert.Equal(new[] { 100, 7 }, alice.Wallet.State.Log);
        deliver.SetResult();
        await Task.Delay(200);

        Assert.Equal(new[] { 100, 7 }, alice.Wallet.State.Log);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The purchase is made while the wallet is being opened, so it is not predicted there, and the
    /// wallet's snapshot was taken before the server ran it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetOpenedWhileACallIsMade_GetsItsEffect()
    {
        await using var alice = await OpenAsync(gold: 100);
        await alice.Client.Resolver.DisconnectAsync<SplitWalletState>(_walletId);
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            snapshotTaken.TrySetResult();
            await deliver.Task;
        };

        var opened = alice.OpenAsync("w");
        await snapshotTaken.Task;
        alice.Connection.BeforeRpcAnswer = _ => opened;
        _ = alice.Bag.BuyUnrecordedAsync(_walletId, 30);
        await Task.Delay(100);
        deliver.SetResult();
        await opened;
        await alice.SettledAsync();

        await WaitForAsync(() => CopiesEqualAsync(alice));
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
    }

    /// <summary>The server loses the subscription right after it was made, before the client knows of it.</summary>
    [Fact(Timeout = 60_000)]
    public Task SubscriptionLostWhileTheEntityIsOpening_IsMadeAgain() => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false, open: "bw");
        alice.Connection.BeforeSubscribeAnswer = (_, _) =>
        {
            alice.Connection.BeforeSubscribeAnswer = null;
            alice.Connection.Push(Lost("ledger"));
            return Task.CompletedTask;
        };

        await alice.OpenAsync("l");

        var ledger = (_walletId, TestStateTypeIds.Of<SplitLedgerState>());
        await WaitForAsync(() => alice.Connection.Subscribes.Count(s => s == ledger) == 2);
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
    });

    /// <summary>
    /// The bag failed under the purchase, and the server ran the calls made after it. The player did not
    /// hear of that and sends the purchase again. The wallet's new snapshot has a later call, but not
    /// the purchase.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallThatFailedUnheard_RunsAfterLaterOnesAndReachesEveryCopy()
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.LoseAnswers = alice.Connection.HoldPushes = true;
        using (LostAnswerFilter.Before(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync), _ => throw new InvalidOperationException("broken")))
        {
            await alice.Bag.BuyAsync(_walletId, 24);
            await alice.Wallet.EarnAsync(6);
            await WaitForAsync(async () => (await StateAsync(WalletGrain)).Log.Contains(6));
        }
        alice.Connection.SimulateReconnectExhausted();
        await alice.LoseSessionAsync();
        alice.Connection.LoseAnswers = alice.Connection.HoldPushes = false;

        await alice.ReconnectAsync();
        await alice.SettledAsync();

        Assert.Equal(new[] { 100, 6, -24 }, (await StateAsync(WalletGrain)).Log);
        await WaitForAsync(() => CopiesEqualAsync(alice));
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The session is gone on the server, and the refusal of a call sent in it arrives after the
    /// connection was lost, or while the client is opening a new session. No other device took over: the
    /// handshake says what happens next.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallRefusedByTheLostSession_IsSentAgain(bool duringTheHandshake)
    {
        await using var alice = await OpenAsync(gold: 100);
        var refusal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.AnswerNextRpc = async () =>
        {
            await refusal.Task;
            return new SessionResponse { Error = "Session superseded", ErrorKind = SessionErrorKind.SessionSuperseded };
        };
        alice.Connection.BeforeSessionAnswer = () =>
        {
            refusal.TrySetResult();
            return Task.Delay(100);
        };

        Assert.True(await alice.Bag.BuyAsync(_walletId, 30));
        await WaitForAsync(() => alice.Connection.AnswerNextRpc == null);
        await alice.LoseSessionAsync();
        alice.Connection.SimulateReconnectExhausted();
        if (!duringTheHandshake)
        {
            refusal.SetResult();
            await Task.Delay(100);
        }
        await alice.ReconnectAsync();
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
    }

    /// <summary>
    /// The price check is a Query, and the wallet has no API client: nobody asked for one. The answer of
    /// the new wallet leads the purchase the other way.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task QueryOfAnEntityWithoutAnApiClient_IsAskedAgain()
    {
        await using var alice = await OpenAsync(open: "bl");
        await ((ICrossEntityResolver)alice.Client.Resolver).EnsureSubscribedAsync(_walletId, typeof(SplitWalletState).FullName!);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 100);
        await WaitForAsync(() => alice.Client.Resolver.GetState<SplitWalletState>(_walletId).Gold == 100);
        alice.Connection.SimulateReconnectExhausted();
        Assert.False(await alice.Bag.BuyIfRichAsync(_walletId, 1000));
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 2000);

        await alice.ReconnectAsync();
        await alice.SettledAsync();
        await WaitForAsync(() => alice.Bag.State.Items.Count == 1);

        await alice.OpenAsync("w");
        await WaitForAsync(() => CopiesEqualAsync(alice));
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 1000 }, alice.Bag.State.Items);
    }

    /// <summary>
    /// The trigger fails on the new wallet only. That is the purchase's failure, as on the server, and
    /// the wallet's own API must go on working.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TriggerFailingOnTheNewCopy_DoesNotBlockTheCalledEntity()
    {
        await using var alice = await OpenAsync(gold: 10_000);
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        Assert.True(await alice.Bag.BuyCountedAsync(_walletId, 30));
        alice.Connection.HoldPushes = true;
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 7777 + 30 - 10_000);

        var blocked = false;
        alice.Wallet.OnStateMutated += () => blocked |= alice.Wallet.HasError;

        alice.Connection.Push(Lost("wallet"));
        await WaitForAsync(() => alice.Wallet.State.Log.Contains(7777 + 30 - 10_000));
        await Task.Delay(100);

        Assert.False(blocked);
        await alice.Wallet.EarnAsync(5);
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
    }

    /// <summary>
    /// A handler makes a call as soon as it sees the new copy. The server runs it after the calls that
    /// were waiting already, so the handler must see a copy that has them.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallMadeByAStateHandler_ComesAfterTheWaitingOnes(bool onMutated)
    {
        await using var alice = await OpenAsync(gold: 100);
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.Bag.PutAsync(1);
        await alice.Bag.PutAsync(2);
        var seen = new ConcurrentQueue<int[]>();
        var reacted = 0;
        void React()
        {
            seen.Enqueue(alice.Bag.State.Items.ToArray());
            if (Interlocked.Exchange(ref reacted, 1) == 0) _ = alice.Bag.PutAsync(99);
        }
        if (onMutated) alice.Bag.OnStateMutated += React;
        else alice.Bag.OnStateRefreshed += _ => React();

        alice.Connection.Push(Lost("bag"));
        await WaitForAsync(() => alice.Bag.State.Items.Contains(99));
        await Task.Delay(100);
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.SettledAsync();

        Assert.Equal(new[] { 1, 2 }, seen.First());
        Assert.Equal(new[] { 1, 2, 99 }, (await StateAsync(BagGrain)).Items);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The bag answers for the whole purchase, the wallet and the ledger for their parts. Taken after a
    /// lost session, these snapshots are all of the same moment.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SnapshotsWithTheWholeCall_AreNotAskedForAgain()
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.LoseAnswers = true;
        await alice.Bag.BuyAsync(_walletId, 30);
        await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 1);
        alice.Connection.SimulateReconnectExhausted();
        alice.Connection.LoseAnswers = false;
        await alice.LoseSessionAsync();
        var subscribes = alice.Connection.Subscribes.Count;

        await alice.ReconnectAsync();
        await alice.SettledAsync();

        Assert.Equal(subscribes + 3, alice.Connection.Subscribes.Count);
        await AssertCopiesAsync(alice);
    }

    /// <summary>One entity never settles. After the client gave up on it, reloading another one leaves it alone.</summary>
    [Fact(Timeout = 60_000)]
    public async Task EntityThatNeverSettles_IsNotReloadedWithTheNextOne()
    {
        await using var alice = await OpenAsync(gold: 100);
        var ledger = (_walletId, TestStateTypeIds.Of<SplitLedgerState>());
        int LedgerSubscribes() => alice.Connection.Subscribes.Count(s => s == ledger);
        alice.Connection.BeforeSubscribeAnswer = (id, type) =>
        {
            if ((id, type) == ledger) alice.Connection.Push(Lost("ledger"));
            return Task.CompletedTask;
        };
        alice.Connection.Push(Lost("ledger"));
        var last = 0;
        await WaitForAsync(async () =>
        {
            last = LedgerSubscribes();
            await Task.Delay(200);
            return last > 10 && last == LedgerSubscribes();
        });

        var all = alice.Connection.Subscribes.Count;
        alice.Connection.Push(Lost("bag"));
        await WaitForAsync(() => alice.Connection.Subscribes.Count > all);
        await Task.Delay(200);
        Assert.Equal(last, LedgerSubscribes());

        // The next reconnect asks for it once more.
        alice.Connection.BeforeSubscribeAnswer = null;
        await CallAsOtherAsync(LedgerGrain, Ids.ISplitLedgerService_Note_v0, 1);
        alice.Connection.SimulateReconnectExhausted();
        await alice.ReconnectAsync();
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The snapshot was asked for and waits for the game thread when the game closes the entity or
    /// the whole client. Nothing of it may show afterwards.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task SnapshotOfWhatIsClosedMeanwhile_IsDropped(bool closeClient) => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false);
        await alice.Bag.BuyAsync(_walletId, 10);
        await alice.SettledAsync();
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.Bag.BuyAsync(_walletId, 30);
        var changes = 0;
        alice.Ledger.OnStateMutated += () => changes++;
        alice.Ledger.OnStateRefreshed += _ => changes++;
        alice.Dispatcher.OnSubscriptionsReclaimed += verdicts => changes += verdicts.Count;
        var snapshotSent = false;
        alice.Connection.BeforeSubscribeAnswer = (_, _) => { snapshotSent = true; return Task.CompletedTask; };

        var closing = Task.CompletedTask;
        KeepGameThreadBusy(() =>
        {
            _ = Task.Run(() => alice.Connection.Push(Lost("ledger")));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref snapshotSent), 10_000));
            Thread.Sleep(100);
            closing = closeClient ? alice.Client.DisposeAsync().AsTask() : alice.Client.Resolver.DisconnectAsync<SplitLedgerState>(_walletId);
        });
        await closing;
        await Task.Delay(200);

        Assert.Equal(0, changes);
        if (!closeClient)
            Assert.Equal(0, alice.Dispatcher.GetLastKnownEntitySequence(_walletId, typeof(SplitLedgerState).FullName!));
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
    });

    /// <summary>The game closes a target and opens it again while a purchase that uses it waits for its answer.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData("wallet")]
    [InlineData("ledger")]
    public async Task TargetOpenedWhileACallToItWaits_CopyIsComplete(string opened)
    {
        await using var alice = await OpenAsync(gold: 100);
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Bag.PutAsync(7);
        if (opened == "wallet") await alice.Client.Resolver.DisconnectAsync<SplitWalletState>(_walletId);
        else await alice.Client.Resolver.DisconnectAsync<SplitLedgerState>(_walletId);

        await alice.OpenAsync(opened == "wallet" ? "w" : "l");
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30 }, alice.Ledger.State.Entries);
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.SettledAsync();

        await WaitForAsync(() => CopiesEqualAsync(alice));
        await AssertCopiesAsync(alice);
        await alice.Bag.BuyAsync(_walletId, 10);
        await alice.SettledAsync();
        await WaitForAsync(() => CopiesEqualAsync(alice));
    }

    /// <summary>The ledger's part fails and the wallet handles it. So does a wallet that is loaded again.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CallThatHandlesAFailedPart_IsPredictedAgain()
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyUnrecordedAsync(_walletId, 30);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);

        await alice.ReconnectAsync();
        await alice.SettledAsync();

        await WaitForAsync(() => CopiesEqualAsync(alice));
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, 5, -30 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// Occupies the calling game thread, like a long frame. The network goes on, and so do calls made
    /// inside: what they await must not need this thread.
    /// </summary>
    private static void KeepGameThreadBusy(Action work)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { work(); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }
}
