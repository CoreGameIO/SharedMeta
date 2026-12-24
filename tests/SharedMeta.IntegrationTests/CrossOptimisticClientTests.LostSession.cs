using System.Collections.Concurrent;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Client;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The server lost something of a live session: the session itself, an entity's answer or a subscription.
/// The game starts over with new API clients, and the calls the server has not confirmed are sent first.
/// </summary>
public partial class CrossOptimisticClientTests
{
    /// <summary>
    /// The silo of the session is gone, and the player's connection, held by another one, is not. It is
    /// not another device: the calls and the journal stay.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionGoneWithItsSilo_GameStartsOverAndTheCallsArrive(bool journal)
    {
        await using var alice = await OpenAsync(gold: 100, storage: journal ? new FileOfflineStorage(_storageDir) : null, recovery: null);
        var seen = new Seen(alice);
        alice.Connection.DropRpcCalls = true;
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);
        await alice.LoseSessionAsync();
        alice.Connection.DropRpcCalls = false;

        await alice.Bag.PutAsync(7);

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 30, 7 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, 5 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30 }, alice.Ledger.State.Entries);
        if (journal) Assert.Empty(alice.Storage!.LoadWalEntries(_playerId));
    }

    /// <summary>
    /// The session moved to another silo by plan and kept its record. Everything it had only in memory,
    /// the subscriptions among it, is gone all the same.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionMovedByPlan_NothingIsMissed()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        await alice.Session.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(300);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);

        await alice.Bag.BuyAsync(_walletId, 30);

        await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 1);
        await alice.SettledAsync();
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await alice.OpenAsync("bwl");
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 6);
        await WaitForAsync(() => alice.Wallet.State.Log.Count == 4);
        await AssertCopiesAsync(alice);
    }

    /// <summary>The purchase ran, and the bag's answer was lost with its silo.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnswerOfAnEntityIsLost_GameStartsOver(bool journal)
    {
        await using var alice = await OpenAsync(gold: 100, storage: journal ? new FileOfflineStorage(_storageDir) : null, recovery: null);
        var seen = new Seen(alice);
        LostAnswerFilter.LoseAnswers(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));

        await alice.Bag.BuyAsync(_walletId, 30);

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// Nobody can tell whether a call without a key ran, so its caller gets the failure at once instead
    /// of waiting, and the game reads the outcome from the new copies.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AnswerToACallWithoutAKeyIsLost_CallerIsTold()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        LostAnswerFilter.LoseAnswers(WalletGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => alice.Wallet.GrantAsync(5).WaitAsync(TimeSpan.FromSeconds(10)));

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 100, 5 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// The wallet's silo went down and the new activation does not know the player, who missed a change
    /// made meanwhile.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task EntityForgotThePlayer_GameStartsOver()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        await WalletGrain.UnsubscribeAsync(alice.Client.PlayerId);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);

        await alice.Wallet.EarnAsync(6);

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 100, 5, 6 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// A call that never gets an answer is given up. It must not come back in the new session, or the
    /// game would start over again and again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallTheServerGaveUpOn_StartsOverOnce()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        try
        {
            await alice.Bag.BuyAsync(_walletId, 30);
            await alice.Wallet.EarnAsync(5);

            await AssertStartedOverAsync(alice, seen);
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Equal(1, seen.StartedOver);
        }
        finally
        {
            LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        }
        Assert.Empty((await StateAsync(BagGrain)).Items);
        Assert.Equal(new[] { 100, 5 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// The server has the session, and one entity does not take the subscription back. Nothing the game
    /// waits for was lost, so its API clients stay, and the new session is not another device.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscriptionIsRefusedOnReconnect_GameKeepsItsClients(bool journal)
    {
        await using var alice = await OpenAsync(gold: 100, storage: journal ? new FileOfflineStorage(_storageDir) : null, recovery: null);
        var seen = new Seen(alice);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyAsync(_walletId, 30);
        LostAnswerFilter.RefuseCalls(WalletGrain.GetGrainId(), nameof(IEntityGrainBase.ReclaimSubscriptionAsync), times: 1);

        await alice.ReconnectAsync();

        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
        Assert.Empty(seen.Invalidated);
        Assert.Equal(0, seen.StartedOver);
        Assert.Equal(0, seen.Superseded);
    }

    /// <summary>The network goes away while the game starts over; the calls wait for it.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkGoesAwayWhileStartingOver_CallsWait(bool journal)
    {
        await using var alice = await OpenAsync(gold: 100, storage: journal ? new FileOfflineStorage(_storageDir) : null, recovery: null);
        var seen = new Seen(alice);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);
        await alice.LoseSessionAsync();
        alice.Client.ConnectionInvalidated += (_, _) => alice.Connection.NetworkAvailable = false;
        alice.Connection.NetworkAvailable = true;

        Assert.False(await alice.Client.TryReconnectNowAsync());
        Assert.True(alice.Client.IsWaitingForNetwork);
        await alice.ReconnectAsync();

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, 5 }, alice.Wallet.State.Log);
    }

    /// <summary>The same, and the game itself connects again when the network is back.</summary>
    [Fact(Timeout = 60_000)]
    public async Task StartingOverIsFinishedByConnect_GameIsTold()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.LoseSessionAsync();
        alice.Client.ConnectionInvalidated += (_, _) => alice.Connection.NetworkAvailable = false;
        alice.Connection.NetworkAvailable = true;
        Assert.False(await alice.Client.TryReconnectNowAsync());
        alice.Connection.NetworkAvailable = true;

        await alice.Client.ConnectAsync();

        await AssertStartedOverAsync(alice, seen);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// The player presses "reconnect" while the client starts over by itself. The two do not open sessions
    /// next to each other, and the saved calls arrive once.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("connect")]
    [InlineData("resume")]
    [InlineData("restart")]
    public async Task GameConnectsWhileTheClientStartsOver_OneFollowsTheOther(string how)
    {
        await using var alice = await OpenAsync(gold: 100, storage: new FileOfflineStorage(_storageDir), recovery: null);
        alice.Connection.DropRpcCalls = true;
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);
        await alice.LoseSessionAsync();
        alice.Connection.DropRpcCalls = false;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opening = 0, most = 0;
        alice.Connection.BeforeSessionAnswer = async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref opening));
            asked.TrySetResult();
            await answer.Task;
            await Task.Delay(50);
            Interlocked.Decrement(ref opening);
        };
        await alice.Bag.PutAsync(7);
        await asked.Task;

        var connecting = how switch
        {
            "connect" => alice.Client.ConnectAsync(),
            "resume" => alice.Client.ResumeSessionAsync(),
            _ => alice.Client.RestartSessionAsync(),
        };
        await Task.Delay(300);
        answer.SetResult();
        await connecting;

        Assert.Equal(1, most);
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await alice.OpenAsync("bwl");
        await alice.SettledAsync();
        Assert.Equal(new[] { 30, 7 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, 5 }, alice.Wallet.State.Log);
        await AssertCopiesAsync(alice);
        Assert.Empty(alice.Storage!.LoadWalEntries(_playerId));
    }

    /// <summary>The reason is for people: whatever the entity's failure says, no other device is meant.</summary>
    [Fact(Timeout = 60_000)]
    public async Task FailureOfAnEntityMentionsATakeover_GameStartsOver()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        using (LostAnswerFilter.Before(WalletGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync),
                   _ => throw new TimeoutException("Session superseded")))
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => alice.Wallet.GrantAsync(5).WaitAsync(TimeSpan.FromSeconds(10)));

        await AssertStartedOverAsync(alice, seen);
    }

    /// <summary>The player closes the game while it asks what to do about the lost session.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(SessionRecoveryAction.Restart)]
    [InlineData(SessionRecoveryAction.Reconnect)]
    [InlineData(SessionRecoveryAction.Disconnect)]
    public async Task ClosedWhileTheGameDecides_NothingMoreIsReported(SessionRecoveryAction action)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new FixedRecovery(action) { BeforeAnswer = () => { asked.TrySetResult(); return decided.Task; } };
        var alice = await OpenAsync(gold: 100, recoveryHandler: recovery);
        await alice.LoseSessionAsync();
        await alice.Wallet.EarnAsync(5);
        await asked.Task;
        await alice.Client.DisposeAsync();
        var reported = new ConcurrentQueue<ConnectionStatus>();
        alice.Client.OnConnectionStatusChanged += (status, _) => reported.Enqueue(status);
        var connects = alice.Connection.SessionConnectCount;

        decided.SetResult();

        await Task.Delay(500);
        Assert.Empty(reported);
        Assert.Equal(connects, alice.Connection.SessionConnectCount);
    }

    /// <summary>
    /// The connection drops while the server's answer to the handshake is on its way to the game thread.
    /// Taken for connected, the client would stop waiting for the network and never dial again. A game
    /// that asks for the connection before the client has noticed gets it all the same.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionDropsWhileTheSessionOpens_ClientConnectsAgain(bool askedAtOnce)
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Wallet.EarnAsync(5);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSessionAnswer = () => { asked.TrySetResult(); return answer.Task; };
        alice.Connection.NetworkAvailable = true;
        var reconnecting = alice.Client.TryReconnectNowAsync();
        await asked.Task;

        alice.Connection.SimulateReconnectExhausted();
        alice.Connection.BeforeSessionAnswer = null;
        if (askedAtOnce)
        {
            alice.Connection.NetworkAvailable = true;
            Assert.False(await alice.Client.TryReconnectNowAsync());
        }
        answer.SetResult();

        Assert.False(await reconnecting);
        if (!askedAtOnce)
        {
            Assert.True(alice.Client.IsWaitingForNetwork);
            Assert.False(alice.Client.IsSessionConnected);
            await alice.ReconnectAsync();
        }
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, 5 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// The transport comes back by itself before the answer is taken over. The session belongs to the
    /// connection before, so the client opens it once more.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TransportReturnsWhileTheSessionOpens_SessionIsOpenedAgain()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Wallet.EarnAsync(5);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSessionAnswer = () => { asked.TrySetResult(); return answer.Task; };
        alice.Connection.NetworkAvailable = true;
        var before = alice.Connection.SessionConnectCount;
        var reconnecting = alice.Client.TryReconnectNowAsync();
        await asked.Task;

        await alice.Connection.SimulateDropAndReturnAsync();
        alice.Connection.BeforeSessionAnswer = null;
        answer.SetResult();
        await reconnecting;

        await WaitForAsync(() => alice.Client.IsSessionConnected && alice.Connection.SessionConnectCount == before + 2);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, 5 }, alice.Wallet.State.Log);
    }

    /// <summary>The server ends the session before the game thread, busy with a frame, has taken it over.</summary>
    [Fact(Timeout = 60_000)]
    public Task SessionEndsWhileItIsTakenOver_ClientConnectsAgain() => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false, recovery: null);
        alice.Connection.SimulateReconnectExhausted();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSessionAnswer = () => { answered.TrySetResult(); return Task.CompletedTask; };
        alice.Connection.NetworkAvailable = true;
        var before = alice.Connection.SessionConnectCount;

        var reconnecting = alice.Client.TryReconnectNowAsync();
        answered.Task.Wait();
        Thread.Sleep(100);
        Task.Run(() => alice.Connection.PushSessionEnd("lost")).Wait();

        await reconnecting;
        await WaitForAsync(() => alice.Client.IsSessionConnected && alice.Connection.SessionConnectCount == before + 2);
    });

    /// <summary>
    /// The same with the first session of a connect, which no recovery would replace: the connect fails,
    /// and the game tries again as after any other failure.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public Task FirstSessionEndsWhileItIsTakenOver_ConnectFails() => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false, recovery: null);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSessionAnswer = () => { answered.TrySetResult(); return Task.CompletedTask; };

        var restarting = alice.Client.RestartSessionAsync();
        answered.Task.Wait();
        Thread.Sleep(100);
        Task.Run(() => alice.Connection.PushSessionEnd("lost")).Wait();

        await Assert.ThrowsAsync<IOException>(() => restarting);
        Assert.False(alice.Client.IsSessionConnected);
        alice.Connection.BeforeSessionAnswer = null;
        await alice.Client.RestartSessionAsync();
        Assert.True(alice.Client.IsSessionConnected);
    });

    /// <summary>
    /// The new session is lost too, before it has subscribed everything, and the server refuses the rest.
    /// That says nothing about the entities: the next session subscribes all of them.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionIsLostAgainWhileItSubscribes_NoEntityIsForgotten(bool noticeIsLate)
    {
        await using var alice = await OpenAsync(gold: 100);
        LostAnswerFilter.LoseAnswers(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.Bag.BuyAsync(_walletId, 30);
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            alice.Connection.BeforeSubscribeAnswer = null;
            if (noticeIsLate) alice.Connection.BeforeSessionEnd = () => Task.Delay(300);
            await alice.LoseSessionAsync();
        };

        await WaitForAsync(() => alice.Connection.BeforeSubscribeAnswer == null);
        await Task.Delay(500);
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
        await CallAsOtherAsync(LedgerGrain, Ids.ISplitLedgerService_Note_v0, 6);

        await WaitForAsync(() => alice.Wallet.State.Log.Count == 3 && alice.Ledger.State.Entries.Count == 2);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The same with calls kept for the entities the server refused: they wait for the next session, and
    /// the client opens it without waiting for its next look at the network.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionIsLostAgainBeforeTheKeptCallsWent_TheyGoWithTheNext(bool noticeIsLate)
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.DropRpcCalls = true;
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);
        await alice.LoseSessionAsync();
        alice.Connection.DropRpcCalls = false;
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            alice.Connection.BeforeSubscribeAnswer = null;
            if (noticeIsLate) alice.Connection.BeforeSessionEnd = () => Task.Delay(300);
            await alice.LoseSessionAsync();
        };

        await alice.Bag.PutAsync(7);

        await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 2);
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await alice.SettledAsync();
        Assert.Equal(new[] { 30, 7 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, 5 }, alice.Wallet.State.Log);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// A reload begun in the lost session asks for the wallet once more in the new one. The server counts
    /// that snapshot as received and sends nothing of what is in it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ReloadGoesOnInTheNextSession_NothingIsMissed()
    {
        await using var alice = await OpenAsync(gold: 100);
        var wallet = (_walletId, TestStateTypeIds.Of<SplitWalletState>());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSubscribeAnswer = (_, _) =>
        {
            alice.Connection.BeforeSubscribeAnswer = null;
            asked.SetResult();
            return answer.Task;
        };
        alice.Connection.Push(Lost("wallet"));
        await asked.Task;
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
        await WaitForAsync(() => alice.Wallet.State.Log.Count == 2);
        await alice.LoseSessionAsync();
        await alice.Bag.PutAsync(7);
        await alice.SettledAsync();
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await WalletGrain.UnsubscribeAsync(alice.Client.PlayerId);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 6);
        var before = alice.Connection.Subscribes.Count(s => s == wallet);

        answer.SetResult();

        await WaitForAsync(() => alice.Connection.Subscribes.Count(s => s == wallet) > before);
        await WaitForAsync(() => alice.Wallet.State.Log.Count == 3);
        await AssertCopiesAsync(alice);
    }

    /// <summary>With polling a request can fail while the connection lives, so no reconnect repeats it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AnswerToASubscribeIsLost_EntityIsAskedForAgain()
    {
        await using var alice = await OpenAsync(gold: 100, offlineQueue: false);
        var wallet = (_walletId, TestStateTypeIds.Of<SplitWalletState>());
        await alice.LoseSessionAsync();
        alice.Connection.BeforeSubscribeAnswer = async (id, type) =>
        {
            if (id == _bagId) await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
            if ((id, type) != wallet) return;
            alice.Connection.BeforeSubscribeAnswer = null;
            throw new IOException("Answer lost");
        };

        try { await alice.Bag.PutAsync(7); }
        catch (InvalidOperationException) { }

        await WaitForAsync(() => alice.Wallet.State.Log.Count == 2);
        await WaitForAsync(() => alice.Client.IsSessionConnected);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The new session asks for the wallet, and so does a reload that began later but got its snapshot
    /// first. What changed between the two is only in the snapshot of the session.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ReloadWhileTheNewSessionSubscribes_NewerSnapshotStays()
    {
        await using var alice = await OpenAsync(gold: 100);
        var wallet = (_walletId, TestStateTypeIds.Of<SplitWalletState>());
        var reloadTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadInstalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Wallet.OnStateRefreshed += _ => reloadInstalled.TrySetResult();
        int bagAnswers = 0, walletAnswers = 0;
        alice.Connection.BeforeSubscribeAnswer = async (id, type) =>
        {
            if (id == _bagId && ++bagAnswers == 1)
            {
                alice.Connection.Push(Lost("wallet"));
                await reloadTaken.Task;
                await WalletGrain.UnsubscribeAsync(alice.Client.PlayerId);
                await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
            }
            else if ((id, type) == wallet && ++walletAnswers == 1)
            {
                reloadTaken.SetResult();
                await reloadAnswer.Task;
            }
            else if ((id, type) == wallet && walletAnswers == 2)
            {
                reloadAnswer.SetResult();
                await reloadInstalled.Task;
            }
        };
        LostAnswerFilter.LoseAnswers(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));

        await alice.Bag.BuyAsync(_walletId, 30);

        await WaitForAsync(() => walletAnswers >= 2 && alice.Client.IsSessionConnected);
        await alice.SettledAsync();
        await WaitForAsync(() => alice.Wallet.State.Log.Count == 3);
        await AssertCopiesAsync(alice);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 6);
        await WaitForAsync(() => alice.Wallet.State.Log.Count == 4);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The game closes the client while the server answers. The saved calls are still on the disk for
    /// the next start, whatever the answer is.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedWhileReconnecting_JournalStays(bool sessionLost)
    {
        var storage = new FileOfflineStorage(_storageDir);
        var alice = await OpenAsync(gold: 100, storage: storage, recovery: null);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Wallet.EarnAsync(5);
        await alice.Wallet.EarnAsync(6);
        if (sessionLost) await alice.LoseSessionAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSessionAnswer = () => { asked.TrySetResult(); return answer.Task; };
        alice.Connection.NetworkAvailable = true;
        var reconnecting = alice.Client.TryReconnectNowAsync();
        await asked.Task;

        await alice.Client.DisposeAsync();
        answer.SetResult();
        await reconnecting;
        await alice.Client.FlushOfflineStorageAsync();

        Assert.Equal(2, storage.LoadWalEntries(_playerId).Count);
        await using var again = await OpenAsync(storage: storage, recovery: null);
        await again.SettledAsync();
        Assert.Equal(new[] { 100, 5, 6 }, (await StateAsync(WalletGrain)).Log);
        await AssertCopiesAsync(again);
    }

    /// <summary>Another device is still another device.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionTakenOverByAnotherDevice_IsNotStartedOver()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);

        await using var tablet = await OpenAsync(recovery: null);

        await WaitForAsync(() => seen.Superseded == 1);
        Assert.Equal(0, seen.StartedOver);
        Assert.False(alice.Client.IsSessionConnected);
        Assert.True(tablet.Client.IsSessionConnected);
    }

    /// <summary>
    /// The network of the device that lost the session blinks. Connecting by itself, it would take the
    /// player back from the other one.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NetworkReturnsAfterATakeover_TheOtherDeviceStays()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        await using var tablet = await OpenAsync(recovery: null);
        await WaitForAsync(() => seen.Superseded == 1);

        await alice.Connection.SimulateDropAndReturnAsync();
        await Task.Delay(1000);

        Assert.False(alice.Client.IsSessionConnected);
        Assert.True(tablet.Client.IsSessionConnected);
        Assert.Equal(1, seen.Superseded);
    }

    /// <summary>
    /// The player goes on here after another device took over: the server sends no notice about a session
    /// that ended already, so the next one is about that device again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionTakenBackAndLostToTheOtherDeviceAgain_ClientIsTold()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        await using var tablet = await OpenAsync(recovery: null);
        await WaitForAsync(() => seen.Superseded == 1);

        await alice.Client.RestartSessionAsync();
        await tablet.Client.RestartSessionAsync();

        await WaitForAsync(() => seen.Superseded == 2);
        Assert.False(alice.Client.IsSessionConnected);
        Assert.True(tablet.Client.IsSessionConnected);
    }

    /// <summary>
    /// The server tells the connection that is gone about the restart, so the next notice is about the
    /// other device.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task RestartedOnANewConnectionAndTakenOver_ClientIsTold()
    {
        await using var alice = await OpenAsync(gold: 100, recovery: null);
        var seen = new Seen(alice);
        alice.Connection.SimulateReconnectExhausted();
        alice.Connection.NetworkAvailable = true;
        await alice.Client.RestartSessionAsync();
        Assert.True(alice.Client.IsSessionConnected);

        await using var tablet = await OpenAsync(recovery: null);

        await WaitForAsync(() => seen.Superseded == 1);
        Assert.False(alice.Client.IsSessionConnected);
    }

    private async Task AssertStartedOverAsync(Player player, Seen seen)
    {
        await WaitForAsync(() => seen.StartedOver > 0 && player.Client.IsSessionConnected);
        Assert.Equal(3, seen.Invalidated.Count);
        Assert.Equal(0, seen.Superseded);
        await player.OpenAsync("bwl");
        await player.SettledAsync();
        await AssertCopiesAsync(player);
        Assert.Equal(1, seen.StartedOver);
    }

    private sealed class Seen
    {
        private int _startedOver;
        private int _superseded;

        public Seen(Player player)
        {
            player.Client.ConnectionInvalidated += (entityId, _) => Invalidated.Enqueue(entityId);
            player.Client.OnSessionSuperseded += _ => Interlocked.Increment(ref _superseded);
            player.Client.OnConnectionStatusChanged += (status, detail) =>
            {
                if (status == ConnectionStatus.Connected && detail == "Session restarted") Interlocked.Increment(ref _startedOver);
            };
        }

        public ConcurrentQueue<string> Invalidated { get; } = new();
        public int StartedOver => Volatile.Read(ref _startedOver);
        public int Superseded => Volatile.Read(ref _superseded);
    }
}
