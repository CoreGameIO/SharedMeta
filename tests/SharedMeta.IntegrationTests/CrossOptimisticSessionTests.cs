using System.Buffers;
using System.Collections.Concurrent;
using MemoryPack;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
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
/// What a session does with a call that failed somewhere between it and the entities. A session
/// delivers an entity's operations in sequence order, so a number it never learned stops every later
/// operation of that entity: after each failure here, the next call to every entity must be answered.
/// An entity that answers with a failure is reloaded; an answer that is lost ends the session, and the
/// next one begins with new snapshots.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class CrossOptimisticSessionTests : IAsyncLifetime
{
    private const string HandleCall = nameof(IEntityGrainBase.HandleCallAsync);
    private const string HandleHop = nameof(IEntityGrainBase.HandleCallFromEntityAsync);

    private readonly TestClusterFixture _fixture;
    private readonly string _bagId = $"split_bag_{Guid.NewGuid():N}";
    private readonly string _walletId = $"split_wallet_{Guid.NewGuid():N}";
    private readonly string _playerId = $"split_player_{Guid.NewGuid():N}";
    private readonly Guid _instance = Guid.NewGuid();
    private Guid _sessionId = Guid.NewGuid();
    private RecordingObserver _observer = new();
    private ISessionObserver _observerRef = null!;
    private int _lostSeen;

    public CrossOptimisticSessionTests(TestClusterFixture fixture) => _fixture = fixture;

    private IEntityGrain<SplitBagState> Bag => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitBagState>>(_bagId);
    private IEntityGrain<SplitWalletState> Wallet => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitWalletState>>(_walletId);
    private IEntityGrain<SplitLedgerState> Ledger => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitLedgerState>>(_walletId);
    private ISessionManager Session => _fixture.GrainFactory.GetGrain<ISessionManager>(_playerId);

    public Task InitializeAsync() => ConnectAsync();

    private async Task ConnectAsync()
    {
        _observerRef = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(_observer);
        var connected = await Session.ConnectAsync(_sessionId, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL, _observerRef, _instance);
        Assert.True(connected.Success);
        await SubscribeAsync<SplitBagState>(_bagId);
        await SubscribeAsync<SplitWalletState>(_walletId);
        await SubscribeAsync<SplitLedgerState>(_walletId);
    }

    public async Task DisposeAsync()
    {
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);
        LostAnswerFilter.StopLosingAnswers(Bag.GetGrainId(), HandleCall);
        await Session.GracefulDisconnectAsync(_sessionId);
        GC.KeepAlive(_observer);
    }

    /// <summary>
    /// The wallet's answer to the bag is lost and the hop is repeated. The wallet does not run again,
    /// and still has to tell which number the ledger took the first time.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task RepeatedHop_ReportsTheEntitiesBehindIt()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.LoseAnswers(Wallet.GetGrainId(), HandleHop);

        var buy = await SendAsync(2, Buy(counter: 1, 30));

        Assert.Null(buy.Error);
        Assert.Equal(new[] { (_walletId, 1L), (_walletId, 2L) },
            buy.CrossEntityOperations!.Select(o => (o.EntityId, o.EntitySequenceNumber)));
        await AssertEveryEntityAnswersAsync(3);
        Assert.Empty(_observer.Lost);
    }

    /// <summary>The wallet and the ledger are changed, and the wallet fails to write.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetWriteFails_NoEntityIsLeftWaiting()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        CountingGrainStorage.FailWrites(Wallet.GetGrainId(), times: 1);

        Assert.NotNull((await SendAsync(2, Buy(counter: 0, 30))).Error);

        await ReloadLostAsync(expected: 3);
        await AssertEveryEntityAnswersAsync(3);
    }

    [Fact(Timeout = 60_000)]
    public async Task CalledEntityWriteFails_NoEntityIsLeftWaiting()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 1);

        Assert.NotNull((await SendAsync(2, Buy(counter: 0, 30))).Error);

        await ReloadLostAsync(expected: 3);
        await AssertEveryEntityAnswersAsync(3);
    }

    /// <summary>
    /// Outside CrossOptimistic the wallet broadcasts its change to the caller as well, and the session
    /// receives it while the call that is about to fail is still running.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task BroadcastsOfOtherEntities_SurviveAFailedCall()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.LoseAnswers(Bag.GetGrainId(), HandleCall);
        var buy = Buy(counter: 0, 30);
        buy.Call.IsCrossOptimistic = false;

        Assert.NotNull((await SendAsync(2, buy)).Error);

        await WaitForAsync(() => _observer.Broadcasts(_walletId) == 2);
        await StartOverAsync();
        await AssertEveryEntityAnswersAsync(1);
    }

    /// <summary>
    /// The called entity cannot be reached for a while. The client drops a call it gets an error for,
    /// so there is none: the call waits its turn in the session and runs when the entity is back.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityUnreachable_CallWaitsAndKeepsItsTurn()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall, times: 5);

        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);
        var later = await SendAsync(3, Earn(5));
        var buy = await WaitForOpAsync(2);

        Assert.Null(buy.Error);
        Assert.False(buy.AlreadyApplied);
        Assert.Null(later.Error);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30, 5 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(4);
        Assert.Empty(_observer.Lost);
    }

    /// <summary>
    /// The same for a call that was already waiting for an earlier one: its own request has long been
    /// acknowledged, so nobody but the session can run it again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityUnreachable_ForACallTakenFromTheStash()
    {
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall, times: 5);

        Assert.Empty((await PostAsync(3, Earn(5))).Operations);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);
        var first = await PostAsync(1, Earn(100));

        Assert.Equal(new long[] { 1 }, first.Operations.Select(o => o.RequestId).Where(id => id > 0));
        Assert.Null((await WaitForOpAsync(2)).Error);
        Assert.Null((await WaitForOpAsync(3)).Error);
        Assert.Equal(new[] { 100, -30, 5 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(4);
    }

    /// <summary>A storage error in the called entity: applied in memory, not written yet.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityWriteFails_IdempotentCallIsFinishedNotDropped()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 3);

        var buy = await SendAsync(2, Buy(counter: 1, 30));

        Assert.Null(buy.Error);
        Assert.True(buy.AlreadyApplied);
        await ReloadLostAsync(expected: 3);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(3);
    }

    /// <summary>
    /// An idempotent call that changes one entity is answered from its mark after a failed write. The
    /// client drops the call then, so it must be on disk by that time.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallOnOneEntityWriteFails_AnsweredOnlyOnceWritten()
    {
        CountingGrainStorage.FailWrites(Bag.GetGrainId(), times: 3);

        var put = await SendAsync(1, On<SplitBagState>(_bagId, Ids.ISplitBagService_Put_v0, 1, 7));

        Assert.True(put.AlreadyApplied);
        Assert.Equal(1, CountingGrainStorage.WriteCount(Bag.GetGrainId(), "entity"));
    }

    /// <summary>
    /// Someone else wrote the bag's record, so its writes conflict until it is read again. The call
    /// must reach a fresh activation instead of failing on the old one until it runs out of time.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task WriteConflict_CallRunsOnAFreshActivation()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        CountingGrainStorage.ConflictUntilReload(Bag.GetGrainId());

        var buy = await SendAsync(2, Buy(counter: 1, 30));

        Assert.Null(buy.Error);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
    }

    /// <summary>
    /// The wallet never hears from the ledger and goes on without it; then its own answer is lost. The
    /// repeated hop is answered from the wallet's record, which must still say that a number is missing.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task FailureCaughtByATarget_IsReportedByTheRepeatedHopToo()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.LoseAnswers(Ledger.GetGrainId(), HandleHop, times: int.MaxValue);
        LostAnswerFilter.LoseAnswers(Wallet.GetGrainId(), HandleHop);

        var buy = await SendAsync(2, CrossOptimistic(On<SplitBagState>(_bagId, Ids.ISplitBagService_BuyUnrecorded_v0, 1, _walletId, 30)));
        LostAnswerFilter.StopLosingAnswers(Ledger.GetGrainId(), HandleHop);

        Assert.Null(buy.Error);
        Assert.Equal(new[] { 100, -30, 0 }, (await StateAsync(Wallet)).Log);
        await StartOverAsync();
        await AssertEveryEntityAnswersAsync(1);
    }

    /// <summary>A target that never answers: the call fails, and the session ends with it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetNeverAnswers_CallFailsAndTheSessionEnds()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.LoseAnswers(Wallet.GetGrainId(), HandleHop, times: int.MaxValue);

        Assert.NotNull((await SendAsync(2, Buy(counter: 1, 30))).Error);
        LostAnswerFilter.StopLosingAnswers(Wallet.GetGrainId(), HandleHop);

        await StartOverAsync();
        await AssertEveryEntityAnswersAsync(1);
    }

    /// <summary>
    /// The called entity handles nothing else while it repeats a hop, so an answer that takes a whole
    /// response timeout to fail must not be asked for many times.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task UnansweredHop_IsAskedTwiceEvenPastTheWindow_AndOnceWithoutOne(int windowMs, int expected)
    {
        var asked = 0;
        LostAnswerFilter.LoseAnswers(Wallet.GetGrainId(), HandleHop, times: int.MaxValue);
        using var window = _fixture.UseUnansweredCrossCallTimeout(TimeSpan.FromMilliseconds(windowMs));
        using var counting = LostAnswerFilter.Before(Wallet.GetGrainId(), HandleHop, _ =>
        {
            Interlocked.Increment(ref asked);
            return Task.CompletedTask;
        });

        Assert.NotNull((await SendAsync(1, Buy(counter: 1, 30))).Error);
        LostAnswerFilter.StopLosingAnswers(Wallet.GetGrainId(), HandleHop);

        Assert.Equal(expected, asked);
    }

    /// <summary>A target is gone for longer than a brief hiccup, as while Orleans replaces a lost silo.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetUnreachableForSeconds_CallSucceeds()
    {
        // The pauses between the repeats are random and can add up to almost five seconds.
        using var window = _fixture.UseUnansweredCrossCallTimeout(TimeSpan.FromSeconds(10));
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Wallet.GetGrainId(), HandleHop, times: 3);

        Assert.Null((await SendAsync(2, Buy(counter: 1, 30))).Error);

        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(3);
        Assert.Empty(_observer.Lost);
    }

    /// <summary>
    /// One entity that never comes back must not stop the player's other entities for good. The call is
    /// answered, or the client would bring it along; the one behind it runs in the next session.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityNeverComesBack_CallFailsAndTheSessionEnds()
    {
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);

        Assert.Empty((await PostAsync(1, Buy(counter: 1, 30))).Operations);
        Assert.Empty((await PostAsync(2, Earn(5))).Operations);

        Assert.NotNull((await WaitForOpAsync(1)).Error);
        await StartOverAsync();
        Assert.False(_ended!.Ops.ContainsKey(2));
        Assert.Empty((await StateAsync(Wallet)).Log);
        Assert.Null((await SendAsync(1, Earn(5))).Error);
    }

    /// <summary>
    /// The entity answers, with a failure that is not the method's. It took a number for the call all the
    /// same; it is there, so the session goes on and the entities are reloaded.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CalledEntityFailsOnItsOwn_EntitiesAreReloaded()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        using (LostAnswerFilter.Before(Bag.GetGrainId(), HandleCall, _ => throw new InvalidOperationException("broken")))
            Assert.NotNull((await SendAsync(2, Buy(counter: 1, 30))).Error);

        await ReloadLostAsync(expected: 3);
        await AssertEveryEntityAnswersAsync(3);
        Assert.Null(_observer.Ended);
    }

    /// <summary>
    /// The bag gives up on the wallet and fails, and its answer is lost. The next run succeeds under the
    /// next number, and nothing else tells the session about the number of the failed one. The client
    /// sends the call again in the next session, and it does not run twice.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task FailedRunWhoseAnswerIsLost_NoEntityIsLeftWaiting()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        using var window = _fixture.UseUnansweredCrossCallTimeout(TimeSpan.FromMilliseconds(1));
        LostAnswerFilter.RefuseCalls(Wallet.GetGrainId(), HandleHop, times: 2);
        LostAnswerFilter.LoseAnswers(Bag.GetGrainId(), HandleCall);

        await PostAsync(2, Buy(counter: 1, 30));

        await StartOverAsync();
        Assert.False(_ended!.Ops.ContainsKey(2));
        Assert.True((await SendAsync(1, Buy(counter: 1, 30))).AlreadyApplied);
        Assert.Equal(new[] { 30 }, (await StateAsync(Bag)).Items);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(2);
    }

    /// <summary>
    /// The connection drops while a call waits. The entities are unsubscribed then, which must not turn
    /// the waiting call into an error; the client sends it again after resuming.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task DisconnectWhileACallWaits_ResentCallRuns()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);

        await Session.OnTransportDisconnectedAsync(_sessionId);
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);
        await Task.Delay(500);
        var resumed = await ResumeAsync(lastCompletedRequestId: 1);
        Assert.DoesNotContain(resumed.MissedPackets.SelectMany(p => p.Operations), o => o.RequestId == 2);

        var buy = await SendAsync(2, Buy(counter: 1, 30));

        Assert.Null(buy.Error);
        Assert.False(buy.AlreadyApplied);
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(3);
    }

    /// <summary>
    /// The player stays away for longer than an ordinary gap in the order may last. Nothing is missing
    /// here: the client resumes and sends the call again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task LongDisconnectWhileACallWaits_SessionCanStillBeResumed()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);
        Assert.Empty((await PostAsync(3, Earn(5))).Operations);

        await Session.OnTransportDisconnectedAsync(_sessionId);
        using (_fixture.UseMaxStallDuration(TimeSpan.FromMilliseconds(500)))
            await Task.Delay(1500);
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);
        await ResumeAsync(lastCompletedRequestId: 1);

        Assert.Null((await SendAsync(2, Buy(counter: 1, 30))).Error);
        Assert.Null((await SendAsync(3, Earn(5))).Error);
        Assert.Equal(new[] { 100, -30, 5 }, (await StateAsync(Wallet)).Log);
        await AssertEveryEntityAnswersAsync(4);
    }

    /// <summary>
    /// The client resumes and reports the waiting call as finished. The one behind it gets its own time
    /// to be answered, not what the first one left.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task WaitingCallDroppedByAResume_NextOneHasItsOwnTime()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);
        await Task.Delay(3000);

        await ResumeAsync(lastCompletedRequestId: 2);
        Assert.Empty((await PostAsync(3, Buy(counter: 2, 20))).Operations);
        await Task.Delay(2000);
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);

        Assert.Null((await WaitForOpAsync(3)).Error);
        Assert.Equal(new[] { 100, -20 }, (await StateAsync(Wallet)).Log);
    }

    /// <summary>Another session replaces this one while a call waits: the call is gone with it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionReplacedWhileACallWaits_NewSessionStartsClean()
    {
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);
        Assert.Empty((await PostAsync(1, Buy(counter: 1, 30))).Operations);

        _sessionId = Guid.NewGuid();
        Assert.True((await Session.ConnectAsync(_sessionId, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL, _observerRef, _instance)).Success);
        await SubscribeAsync<SplitBagState>(_bagId);
        await SubscribeAsync<SplitWalletState>(_walletId);
        await SubscribeAsync<SplitLedgerState>(_walletId);
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);
        await Task.Delay(500);

        Assert.False(_observer.Ops.ContainsKey(1));
        await AssertEveryEntityAnswersAsync(1);
        Assert.Equal(new[] { 1 }, (await StateAsync(Bag)).Items);
    }

    /// <summary>
    /// The first run changed every entity and its answer was lost; then the bag ended the subscription.
    /// When the call gives up, the wallet and the ledger still have numbers the session never saw.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SubscriptionGoneWhenACallGivesUp_SessionEnds()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.LoseAnswers(Bag.GetGrainId(), HandleCall, times: int.MaxValue);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);
        await _fixture.GrainFactory.GetGrain<ISessionManagerReference>(_playerId)
            .NotifySubscriptionRevokedAsync(_bagId, typeof(SplitBagState).FullName!);

        Assert.NotNull((await WaitForOpAsync(2)).Error);
        LostAnswerFilter.StopLosingAnswers(Bag.GetGrainId(), HandleCall);

        await StartOverAsync();
        await AssertEveryEntityAnswersAsync(1);
    }

    /// <summary>
    /// The bag's silo went down with the player's subscription, and a change was made there before the
    /// player's next call. An idempotent call is not answered: it is sent again in the next session.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task EntityForgotThePlayer_SessionEnds(long counter)
    {
        await Bag.UnsubscribeAsync(_playerId);
        var foreign = On<SplitBagState>(_bagId, Ids.ISplitBagService_Put_v0, 0, 1).Call;
        foreign.CallerId = "someone else";
        await Bag.HandleCallAsync(foreign);

        await PostAsync(1, On<SplitBagState>(_bagId, Ids.ISplitBagService_Put_v0, counter, 2));

        await StartOverAsync();
        Assert.Equal(counter == 0, _ended!.Ops.TryGetValue(1, out var put) && put.Error != null);
        Assert.Equal(new[] { 1, 2 }, (await StateAsync(Bag)).Items);
        if (counter > 0) Assert.True((await SendAsync(1, On<SplitBagState>(_bagId, Ids.ISplitBagService_Put_v0, counter, 2))).AlreadyApplied);
        await AssertEveryEntityAnswersAsync(counter == 0 ? 1 : 2);
    }

    /// <summary>
    /// The session grain moved to another silo by plan: its record came along, the player's connection
    /// and subscriptions did not. Every request says so until the client connects again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionMovedByPlan_AsksForAResumeAndGoesOn()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        await Session.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(300);

        var earn = Earn(5);
        var refused = await Session.SendToEntityAsync(earn.EntityId, earn.StateType, 2, earn.Call, 1, _sessionId);
        Assert.Equal(SessionErrorKind.SessionNotConnected, refused.ErrorKind);
        var subscribed = await Session.SubscribeToEntityAsync(_sessionId, _bagId, typeof(SplitBagState).FullName!, "1.0.0", 0UL, _instance);
        Assert.True(subscribed.SessionNotConnected);
        await Session.SetObserverAsync(_sessionId, _observerRef);
        await WaitForAsync(() => _observer.Ended == MetaSessionEndReason.Lost);

        await ResumeAsync(lastCompletedRequestId: 1, lastAcknowledgedSequence: 1);
        Assert.Null((await SendAsync(2, Earn(5))).Error);
        Assert.Equal(new[] { 100, 5 }, (await StateAsync(Wallet)).Log);
    }

    /// <summary>
    /// The record the new activation found is older than what the player has seen: the session went on
    /// after it was written, and that part was lost with a silo.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task RecordOlderThanTheClient_IsNotResumed()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        await Session.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(300);

        var resumed = await Session.ConnectAsync(_sessionId, 1000, SessionConnectMode.Resume, 1, null, "1.0.0", 0UL, _observerRef, _instance);

        Assert.False(resumed.Success);
        Assert.Equal(SessionConnectFailureReason.SessionUnknown, resumed.FailureReason);
    }

    /// <summary>
    /// The bag lost its subscriber record, and the session repairs it after the call. A wallet change
    /// that arrives during the repair must not overtake the one the session already holds for the answer.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task BroadcastDuringTheRepairOfASubscription_KeepsItsPlace()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        await Bag.UnsubscribeAsync(_playerId);
        using var _ = LostAnswerFilter.Before(Bag.GetGrainId(), nameof(IEntityGrainBase.ReclaimSubscriptionAsync), async _ =>
        {
            await Wallet.HandleCallAsync(ForeignEarn(1));
            await Task.Delay(300);
        });
        var buy = Buy(counter: 0, 30);
        buy.Call.IsCrossOptimistic = false;

        Assert.Null((await SendAsync(2, buy)).Error);

        await WaitForAsync(() => _observer.Sequences<SplitWalletState>(_walletId).Count() == 2);
        Assert.Equal(new[] { 1L, 2L, 3L }, _observer.InSessionOrder<SplitWalletState>(_walletId));
    }

    /// <summary>
    /// A wallet broadcast that came too early waits for the one before it, which arrives while a call to
    /// the wallet runs. Both happened before the call and must reach the client before its answer.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task HeldBroadcast_GoesOutBeforeTheAnswerOfALaterCall()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var delayed = LostAnswerFilter.Before(Session.GetGrainId(), nameof(ISessionManagerReference.ReceiveBroadcastAsync),
            c => (long)c.Request.GetArgument(3)! == 2 ? release.Task : Task.CompletedTask);
        await Wallet.HandleCallAsync(ForeignEarn(1));
        await Wallet.HandleCallAsync(ForeignEarn(2));
        await Task.Delay(200);
        using var during = LostAnswerFilter.Before(Wallet.GetGrainId(), HandleCall, async _ =>
        {
            release.TrySetResult();
            await Task.Delay(300);
        });

        Assert.Null((await SendAsync(2, Earn(5))).Error);

        Assert.Equal(new[] { 1L, 2L, 3L, 4L }, _observer.InSessionOrder<SplitWalletState>(_walletId));
    }

    /// <summary>The entity ends the subscription while a call waits for it; the client subscribes again.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SubscriptionRevokedWhileACallWaits_CallRunsAfterTheNewOne()
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        LostAnswerFilter.RefuseCalls(Bag.GetGrainId(), HandleCall);
        Assert.Empty((await PostAsync(2, Buy(counter: 1, 30))).Operations);

        await _fixture.GrainFactory.GetGrain<ISessionManagerReference>(_playerId)
            .NotifySubscriptionRevokedAsync(_bagId, typeof(SplitBagState).FullName!);
        LostAnswerFilter.StopRefusingCalls(Bag.GetGrainId(), HandleCall);
        await Task.Delay(400);
        Assert.False(_observer.Ops.ContainsKey(2));
        await ReloadLostAsync(expected: 1);

        Assert.Null((await WaitForOpAsync(2)).Error);
        await AssertEveryEntityAnswersAsync(3);
    }

    /// <summary>
    /// A wallet broadcast that overtook the previous one is held for it. The missing number arrives with
    /// a call to another entity, as a broadcast or inside the call's result, and must release it: the
    /// next broadcast would only be held as well.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldBroadcast_IsReleasedByACallToAnotherEntity(bool crossOptimistic)
    {
        Assert.Null((await SendAsync(1, Earn(100))).Error);
        await _fixture.GrainFactory.GetGrain<ISessionManagerReference>(_playerId).ReceiveBroadcastAsync(
            _walletId, typeof(SplitWalletState).FullName!, new EntityBroadcast { OpBytes = new byte[] { 1 } }, 3);
        Assert.Equal(0, _observer.Broadcasts(_walletId));

        var buy = Buy(counter: 0, 30);
        buy.Call.IsCrossOptimistic = crossOptimistic;
        Assert.Null((await SendAsync(2, buy)).Error);

        // The pushes are sent apart from the answer; the client orders them by the session's number.
        var expected = crossOptimistic ? new[] { 1L, 3L } : new[] { 1L, 2L, 3L };
        await WaitForAsync(() => _observer.InSessionOrder<SplitWalletState>(_walletId).Count() == expected.Length);
        Assert.Equal(expected, _observer.InSessionOrder<SplitWalletState>(_walletId));
    }

    private sealed record Target(string EntityId, string StateType, RpcCall Call);

    private Target Earn(int amount) => On<SplitWalletState>(_walletId, Ids.ISplitWalletService_Earn_v0, 0, amount);
    private Target Buy(long counter, int price)
    {
        var target = On<SplitBagState>(_bagId, counter > 0 ? Ids.ISplitBagService_Buy_v0 : Ids.ISplitBagService_BuyPlain_v0, counter, _walletId, price);
        target.Call.IsCrossOptimistic = true;
        return target;
    }

    private static Target CrossOptimistic(Target target)
    {
        target.Call.IsCrossOptimistic = true;
        return target;
    }

    private RpcCall ForeignEarn(int amount)
    {
        var call = Earn(amount).Call;
        call.CallerId = "someone else";
        return call;
    }

    private async Task<SessionConnectionResult> ResumeAsync(long lastCompletedRequestId, long lastAcknowledgedSequence = 0)
    {
        var resumed = await Session.ConnectAsync(_sessionId, lastAcknowledgedSequence, SessionConnectMode.Resume, lastCompletedRequestId, new[]
        {
            Claim<SplitBagState>(_bagId, 0), Claim<SplitWalletState>(_walletId, 1), Claim<SplitLedgerState>(_walletId, 0),
        }, "1.0.0", 0UL, _observerRef, _instance);
        Assert.True(resumed.Success, resumed.Error);
        return resumed;
    }

    private Target On<TState>(string entityId, ushort methodId, long counter, params object[] args)
    {
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var arg in args) MemoryPackSerializer.Serialize(arg.GetType(), buffer, arg);
        return new Target(entityId, typeof(TState).FullName!, new RpcCall
        {
            MethodId = methodId,
            Payload = buffer.WrittenSpan.ToArray(),
            CallerId = _playerId,
            CallerClientVersion = "1.0.0",
            ClientInstanceId = _instance,
            CallCounter = counter,
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });
    }

    private async Task AssertEveryEntityAnswersAsync(long firstRequestId)
    {
        Assert.Null((await SendAsync(firstRequestId, On<SplitBagState>(_bagId, Ids.ISplitBagService_Put_v0, 0, 1))).Error);
        Assert.Null((await SendAsync(firstRequestId + 1, Earn(1))).Error);
        Assert.Null((await SendAsync(firstRequestId + 2, On<SplitLedgerState>(_walletId, Ids.ISplitLedgerService_Note_v0, 0, 1))).Error);
    }

    private async Task<SessionResponse> PostAsync(long requestId, Target target)
    {
        var response = await Session.SendToEntityAsync(target.EntityId, target.StateType, requestId, target.Call, 0, _sessionId);
        // The call that ends the session is answered by its last batch.
        Assert.True(response.Error == null || response.ErrorKind == SessionErrorKind.SessionNotConnected, response.Error);
        _observer.Add(response);
        return response;
    }

    private async Task<SessionOp> SendAsync(long requestId, Target target)
    {
        await PostAsync(requestId, target);
        return await WaitForOpAsync(requestId);
    }

    private async Task<SessionOp> WaitForOpAsync(long requestId)
    {
        await WaitForAsync(() => _observer.Ops.ContainsKey(requestId), $"request {requestId} was not answered");
        return _observer.Ops[requestId];
    }

    // What the client does when the session is lost.
    private async Task StartOverAsync()
    {
        await WaitForAsync(() => _observer.Ended != null);
        Assert.Equal(MetaSessionEndReason.Lost, _observer.Ended);
        _ended = _observer;
        _observer = new RecordingObserver();
        _sessionId = Guid.NewGuid();
        await ConnectAsync();
    }

    private RecordingObserver? _ended;

    // What the client does on the notice.
    private async Task ReloadLostAsync(int expected)
    {
        await WaitForAsync(() => _observer.Lost.Count - _lostSeen >= expected);
        await Task.Delay(100);
        var lost = _observer.Lost.Skip(_lostSeen).ToList();
        Assert.Equal(expected, lost.Count);
        _lostSeen += expected;
        foreach (var notice in lost)
        {
            if (notice.StateTypeId == TestStateTypeIds.Of<SplitBagState>()) await SubscribeAsync<SplitBagState>(notice.EntityId);
            else if (notice.StateTypeId == TestStateTypeIds.Of<SplitWalletState>()) await SubscribeAsync<SplitWalletState>(notice.EntityId);
            else await SubscribeAsync<SplitLedgerState>(notice.EntityId);
        }
    }

    private async Task SubscribeAsync<TState>(string entityId)
    {
        var subscribed = await Session.SubscribeToEntityAsync(_sessionId, entityId, typeof(TState).FullName!, "1.0.0", 0UL, _instance);
        Assert.True(subscribed.Success, subscribed.Error);
    }

    private static SubscriptionClaim Claim<TState>(string entityId, long sequence)
        => new() { EntityId = entityId, StateTypeName = typeof(TState).FullName!, LastKnownEntitySequence = sequence };

    private async Task<TState> StateAsync<TState>(IEntityGrain<TState> grain) where TState : class, ISharedState, new()
        => await grain.GetEntityStateAsync() is { Length: > 0 } bytes ? _fixture.Serializer.Unpack<TState>(bytes)! : new TState();

    private static async Task WaitForAsync(Func<bool> condition, string? message = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(message ?? "Condition not met in 15s.");
            await Task.Delay(20);
        }
    }

    private sealed class RecordingObserver : ISessionObserver
    {
        public ConcurrentDictionary<long, SessionOp> Ops { get; } = new();
        public ConcurrentQueue<SubscriptionLostNotice> Lost { get; } = new();
        private readonly ConcurrentQueue<SessionOp> _broadcasts = new();
        private readonly ConcurrentQueue<SessionResponse> _responses = new();

        public int Broadcasts(string entityId) => _broadcasts.Count(o => o.EntityId == entityId);

        public IEnumerable<long> Sequences<TState>(string entityId) => _broadcasts
            .Where(o => o.EntityId == entityId && o.StateTypeId == TestStateTypeIds.Of<TState>())
            .Select(o => o.EntitySequenceNumber);

        /// <summary>The entity's operations, answers included, in the order the client applies them.</summary>
        public IEnumerable<long> InSessionOrder<TState>(string entityId) => _responses
            .OrderBy(r => r.SequenceNumber).SelectMany(r => r.Operations)
            .Where(o => o.EntityId == entityId && o.StateTypeId == TestStateTypeIds.Of<TState>())
            .Select(o => o.EntitySequenceNumber);

        public void Add(SessionResponse response)
        {
            _responses.Enqueue(response);
            foreach (var op in response.Operations)
            {
                if (op.RequestId > 0) Assert.True(Ops.TryAdd(op.RequestId, op), $"request {op.RequestId} answered twice");
                else _broadcasts.Enqueue(op);
            }
        }

        public Task OnBatch(SessionResponse response)
        {
            Add(response);
            return Task.CompletedTask;
        }

        public Task OnNotice(SessionNotice notice)
        {
            if (notice.SubscriptionLost != null) Lost.Enqueue(notice.SubscriptionLost);
            return Task.CompletedTask;
        }

        public Task OnEntityDeactivating(string entityId) => Task.CompletedTask;

        public MetaSessionEndReason? Ended { get; private set; }

        public Task OnSessionTerminated(MetaSessionEndReason code, string reason)
        {
            Ended = code;
            return Task.CompletedTask;
        }
    }
}
