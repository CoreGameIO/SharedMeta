using System.Collections.Generic;
using System.Linq;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>The queue of unanswered calls alone: its numbers, its order and what outlives a session.</summary>
public class PendingCallsTests
{
    private const KeptCalls KeepAll = KeptCalls.Idempotent | KeptCalls.Unsent;

    private readonly PendingCalls _calls = new();

    private PendingRequest Call(string entity = "e1", bool counter = true, bool sent = false, bool cross = false, params string[] targets)
    {
        var call = new PendingRequest
        {
            EntityId = entity,
            StateTypeName = "S",
            IsOptimistic = counter,
            IsCrossOptimistic = cross,
            CrossCalls = targets.Length == 0 ? null : targets.Select(t => new CrossEntityLocalResult { EntityId = t, StateTypeName = "S" }).ToList(),
        };
        _calls.Enqueue(call, counter);
        if (sent) _calls.MarkSent(call);
        return call;
    }

    private long[] Ids() => _calls.InSession.Select(c => c.RequestId).OrderBy(id => id).ToArray();

    [Fact]
    public void WithdrawnCall_LeavesNoGap_AndTheNextTakesTheFreedNumber()
    {
        Call(sent: true);
        var second = Call(counter: false);
        var third = Call();
        Assert.True(_calls.TryWithdraw(new[] { second }));
        Assert.Equal(new long[] { 1, 2 }, Ids());
        Assert.Equal(2, third.RequestId);
        Assert.Equal(3, Call().RequestId);
    }

    [Fact]
    public void Withdraw_AllOrNothing()
    {
        var first = Call();
        var second = Call("e2");
        var third = Call();
        var gone = Call();
        Assert.True(_calls.Take(gone));
        Assert.False(_calls.TryWithdraw(new[] { first, gone }));
        Assert.False(_calls.TryWithdraw(new List<PendingRequest>()));
        Assert.Equal(new long[] { 1, 2, 3 }, Ids());

        Assert.True(_calls.TryWithdraw(new[] { third, first }));
        Assert.Equal(1, second.RequestId);
        Assert.Equal(1, _calls.LastRequestId);
    }

    // The server has the later id: given out again, it would be taken for a repeat.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallBeforeASentOne_IsNotWithdrawn(bool answered)
    {
        var first = Call(counter: false);
        var second = Call(sent: true);
        if (answered) Assert.Same(second, _calls.TakeAnswered(second.RequestId, ran: true));
        Assert.False(_calls.TryWithdraw(new[] { first }));
        Assert.Equal(2, _calls.LastRequestId);
        Assert.Equal(3, Call().RequestId);
    }

    [Fact]
    public void Answer_IsTakenOnce_AndRaisesTheLastAnsweredId()
    {
        Call();
        Call();
        Assert.NotNull(_calls.TakeAnswered(2, ran: true));
        Assert.NotNull(_calls.TakeAnswered(1, ran: true));
        Assert.Null(_calls.TakeAnswered(2, ran: true));
        Assert.Equal(2, _calls.LastAnsweredRequestId);
    }

    [Fact]
    public void WithoutARecovery_ANewSessionKeepsNothing()
    {
        var call = Call();
        Assert.Equal(new[] { call }, _calls.StartSession(KeepAll, takesHeld: true));
        Assert.Equal(0, _calls.Count);
        Assert.Equal(1, Call().RequestId);
    }

    [Fact]
    public void LostSession_KeepsWhatMayBeSentAgain_InTheOrderTheCallsWereMade()
    {
        var sentIdempotent = Call(sent: true);
        var sentBarrier = Call(counter: false, sent: true);
        var behindTheBarrier = Call(counter: false);
        var otherEntity = Call("e2", counter: false);
        Assert.Equal(new[] { sentBarrier, behindTheBarrier }, _calls.HoldLost(KeepAll));
        Assert.All(new[] { sentIdempotent, otherEntity }, c => Assert.Equal(0, c.RequestId));

        var meanwhile = Call("e2");
        Assert.Empty(_calls.StartSession(KeepAll, takesHeld: true));
        Assert.Equal(new long[] { 1, 2, 3 }, new[] { sentIdempotent.RequestId, otherEntity.RequestId, meanwhile.RequestId });
        Assert.All(_calls.InSession, c => Assert.Equal(SendWait.Resubscribe, c.Wait));
        Assert.All(_calls.InSession, c => Assert.False(c.SentInSession));
    }

    [Fact]
    public void CallPredictedOnALostOne_IsNotKept_AlsoWhenMadeAfterTheLoss()
    {
        Call(counter: false, sent: true, cross: true, targets: "e2");
        Assert.Single(_calls.HoldLost(KeepAll));
        var onTheTarget = Call("e2", counter: false);
        var elsewhere = Call("e3", counter: false);
        Assert.Equal(new[] { onTheTarget }, _calls.StartSession(KeepAll, takesHeld: true));
        Assert.Equal(1, elsewhere.RequestId);
        // The next loss starts clean.
        Assert.Empty(_calls.HoldLost(KeepAll));
        Call("e2", counter: false);
        Assert.Empty(_calls.HoldLost(KeepAll));
    }

    [Fact]
    public void ServerThatRunsRepeats_GetsNoneOfTheHeldCalls()
    {
        var held = Call(sent: true);
        _calls.HoldLost(KeepAll);
        var meanwhile = Call();
        Assert.Equal(new[] { meanwhile, held }, _calls.StartSession(KeepAll, takesHeld: false));
        Assert.Equal(0, _calls.Count);
    }

    [Fact]
    public void SavedCalls_GoBeforeTheOnesMadeSince()
    {
        var current = Call();
        var saved = new[] { new PendingRequest { EntityId = "e1", CallCounter = 7 }, new PendingRequest { EntityId = "e1", CallCounter = 8 } };
        _calls.HoldSaved(saved);
        _calls.RaiseCallCounter(8);
        Assert.Equal(3, _calls.Count);
        // None: what a client that keeps nothing itself still owes to the saved ones.
        Assert.Equal(new[] { current }, _calls.StartSession(KeptCalls.None, takesHeld: true));
        Assert.Equal(new long[] { 1, 2 }, saved.Select(c => c.RequestId));
        Assert.Equal(9, Call().CallCounter);
    }

    [Fact]
    public void AbandonedSession_HoldsOnlyWhatWaitedForItsEntity()
    {
        Call();
        _calls.HoldLost(KeepAll);
        _calls.StartSession(KeepAll, takesHeld: true);
        var barrier = Call(counter: false);
        Assert.True(_calls.QueueBehindOthers(barrier));
        Assert.Equal(SendWait.Resubscribe, barrier.Wait);
        _calls.HoldUnsubscribed(unkeyed: false);
        Assert.Equal(new[] { barrier }, _calls.InSession);
        Assert.Equal(2, _calls.Count);
        _calls.HoldUnsubscribed(unkeyed: true);
        Assert.Empty(_calls.InSession);
        Assert.Equal(2, _calls.TakeHeld().Count);
    }

    [Fact]
    public void NewCall_WaitsBehindQueuedOnes_ButNotBehindOneBeingWritten()
    {
        Call().IsBeingWritten = true;
        Assert.False(_calls.QueueBehindOthers(Call()));
        _calls.QueueAll(allSubscribed: true);
        var next = Call();
        Assert.True(_calls.QueueBehindOthers(next));
        Assert.Equal(SendWait.Turn, next.Wait);
    }

    // The queue passed it by and waits for its answer: queued again behind the later ones, it would
    // never be sent.
    [Fact]
    public void CallBeingWrittenWhenItsTurnCame_GoesAtOnceWhenWritten()
    {
        var written = Call();
        written.IsBeingWritten = true;
        for (int i = 0; i < 70; i++) Call();
        _calls.QueueAll(allSubscribed: true);
        Assert.True(_calls.TryTakeTurn(out var batch, out var window));
        Assert.Equal(64, batch.Count);
        Assert.Contains(written, window);
        Assert.False(_calls.CanSend(written));

        written.IsBeingWritten = false;
        Assert.True(_calls.CanSend(written));
        Assert.False(_calls.QueueBehindOthers(written));
    }

    [Fact]
    public void CallBeingWritten_IsNotSentByANewSessionEither()
    {
        var call = Call();
        call.IsBeingWritten = true;
        _calls.HoldLost(KeepAll);
        _calls.StartSession(KeepAll, takesHeld: true);
        _calls.QueueResubscribed();
        Assert.True(_calls.TryTakeTurn(out _, out _));
        Assert.False(_calls.CanSend(call));
        call.IsBeingWritten = false;
        Assert.True(_calls.CanSend(call));
    }

    [Fact]
    public void Window_HoldsTheOldestCalls_AndMovesWithTheAnswers()
    {
        for (int i = 0; i < 100; i++) Call();
        Assert.Equal(Enumerable.Range(1, 64).Select(i => (long)i), _calls.Window().Select(c => c.RequestId));
        _calls.TakeAnswered(1, ran: true);
        _calls.TakeAnswered(2, ran: true);
        _calls.TakeAnswered(4, ran: true);
        Assert.Equal((3L, 66L), (_calls.Window().First().RequestId, _calls.Window().Last().RequestId));
    }

    [Fact]
    public void Retry_OncePerCall_AndNotForOneThatIsGone()
    {
        var call = Call(sent: true);
        Assert.True(_calls.TryScheduleRetry(call));
        Assert.False(_calls.TryScheduleRetry(call));
        _calls.EndRetry(call);
        Assert.True(_calls.TryScheduleRetry(call));
        _calls.TakeAll();
        Assert.False(_calls.TryScheduleRetry(call));
    }
}
