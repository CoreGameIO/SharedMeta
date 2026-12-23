using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>The order in which a session hands on the changes of its entities, without a grain.</summary>
public class SessionEntitiesTests
{
    private const string Id = "e";
    private const string Type = "State";

    private readonly SessionEntities _entities = new(name => (ushort)name.Length);
    private readonly List<SessionOp> _due = new();

    // A broadcast as its number, an answer as minus the request id.
    private long[] TakeDue()
    {
        var due = _due.Select(op => op.RequestId > 0 ? -op.RequestId : op.EntitySequenceNumber).ToArray();
        _due.Clear();
        return due;
    }

    private void Follow(long sequence, string id = Id, string type = Type)
    {
        _entities.AskForSnapshot(id, type);
        Adopt(sequence, id, type);
    }

    private void Adopt(long sequence, string id = Id, string type = Type)
        => _entities.AdoptSnapshot(new EntitySubscription(id, type, null!, "1.0.0", 0), sequence, _due);

    private BroadcastPlace Broadcast(long sequence, string type = Type)
        => _entities.TakeBroadcast(Id, type, new EntityBroadcast(), sequence, _due);

    private bool Answer(long requestId, long sequence)
        => _entities.TakeAnswer(Id, Type, new HeldAnswer(requestId, new RpcCall(), new EntityCallResult { EntitySequenceNumber = sequence }), _due);

    private void CrossCall(long sequence) => _entities.TakeCrossCall(Id, Type, sequence, _due);

    [Fact]
    public void Broadcasts_AreReleasedInOrder_AndOnce()
    {
        Follow(5);
        Assert.Equal(BroadcastPlace.Ahead, Broadcast(8));
        Assert.Equal(BroadcastPlace.Ahead, Broadcast(7));
        Assert.Empty(TakeDue());

        Assert.Equal(BroadcastPlace.Next, Broadcast(6));
        Assert.Equal(new long[] { 6, 7, 8 }, TakeDue());

        Assert.Equal(BroadcastPlace.Repeated, Broadcast(7));
        Assert.Empty(TakeDue());
        Assert.Equal(8, _entities.KnownSequence(Id, Type));
    }

    [Fact]
    public void AnswerBehindAGap_ComesAfterTheChangesBeforeIt()
    {
        Follow(0);
        Assert.False(Answer(requestId: 11, sequence: 2));
        Assert.True(_entities.IsAnswerHeld(11));
        Assert.Empty(TakeDue());

        // Behind the answer: goes out with it, though it is an ordinary broadcast.
        Broadcast(3);
        Assert.Empty(TakeDue());

        Broadcast(1);
        Assert.Equal(new long[] { 1, -11, 3 }, TakeDue());
        Assert.False(_entities.IsAnswerHeld(11));
    }

    [Fact]
    public void AnswersReleasedTogether_KeepTheOrderOfTheirRequests()
    {
        Follow(0);
        Answer(1, sequence: 2);
        Answer(2, sequence: 3);
        // Failed before it took a number.
        Assert.True(Answer(3, sequence: 0));
        Assert.Equal(new long[] { -3 }, TakeDue());

        Broadcast(1);
        Assert.Equal(new long[] { 1, -1, -2 }, TakeDue());
    }

    [Fact]
    public void CrossCallNumber_IsPassedWithoutAnOp_ButNotAheadOfOthers()
    {
        Follow(0);
        CrossCall(2);
        Broadcast(3);
        Assert.Empty(TakeDue());

        Broadcast(1);
        Assert.Equal(new long[] { 1, 3 }, TakeDue());

        CrossCall(4);
        Assert.Equal(4, _entities.KnownSequence(Id, Type));
        Assert.Empty(TakeDue());
        // An older number does not take the entity back.
        CrossCall(2);
        Assert.Equal(4, _entities.KnownSequence(Id, Type));
    }

    [Fact]
    public void CrossCallNumber_ReleasesTheAnswerBehindIt()
    {
        Follow(0);
        Assert.False(Answer(1, sequence: 2));
        CrossCall(1);
        Assert.Equal(new long[] { -1 }, TakeDue());
    }

    [Fact]
    public void BroadcastsBeforeTheSnapshot_WaitForIt_AndTheOnesInsideItAreDropped()
    {
        _entities.AskForSnapshot(Id, Type);
        Assert.True(_entities.IsFollowed(Id, Type));
        Broadcast(1);
        Broadcast(2);
        Broadcast(3);
        Assert.Empty(TakeDue());

        Adopt(2);
        Assert.Equal(new long[] { 3 }, TakeDue());
    }

    [Fact]
    public void SecondSnapshotOfAFollowedEntity_HoldsAndReleasesToo()
    {
        Follow(1);
        _entities.AskForSnapshot(Id, Type);
        Assert.Equal(BroadcastPlace.Ahead, Broadcast(2));
        Assert.Empty(TakeDue());

        _entities.AbandonSnapshot(Id, Type, _due);
        Assert.Equal(new long[] { 2 }, TakeDue());
        Assert.True(_entities.TryGetSubscription(Id, Type, out _));
    }

    /// <summary>Released after the first snapshot, a change would come once more inside the second.</summary>
    [Fact]
    public void TwoSnapshotsAsked_NothingIsReleasedBeforeBothAreHere()
    {
        Follow(0);
        _entities.AskForSnapshot(Id, Type);
        _entities.AskForSnapshot(Id, Type);
        Broadcast(1);
        Broadcast(2);

        Adopt(0);
        Assert.Empty(TakeDue());
        Adopt(1);
        Assert.Equal(new long[] { 2 }, TakeDue());
    }

    [Fact]
    public void SnapshotOlderThanWhatWasSent_DoesNotTakeTheEntityBack()
    {
        Follow(5);
        Follow(3);

        Assert.Equal(5, _entities.KnownSequence(Id, Type));
        Assert.Equal(BroadcastPlace.Repeated, Broadcast(4));
        Assert.Equal(BroadcastPlace.Next, Broadcast(6));
    }

    [Fact]
    public void SnapshotThatFailed_LeavesNothingOfANewEntity()
    {
        _entities.AskForSnapshot(Id, Type);
        Broadcast(1);
        _entities.AbandonSnapshot(Id, Type, _due);

        Assert.Empty(TakeDue());
        Assert.False(_entities.IsFollowed(Id, Type));
    }

    [Fact]
    public void SnapshotPastAHeldAnswer_LetsItOut()
    {
        Follow(0);
        Answer(1, sequence: 5);
        Follow(7);
        Assert.Equal(new long[] { -1 }, TakeDue());
        Assert.Equal(7, _entities.KnownSequence(Id, Type));
    }

    [Fact]
    public void OneIdWithTwoStateTypes_IsTwoEntities()
    {
        Follow(0, type: "A");
        Assert.Equal("A", _entities.OnlyStateTypeOf(Id));
        Follow(10, type: "BB");
        Assert.Null(_entities.OnlyStateTypeOf(Id));

        Broadcast(1, "A");
        Broadcast(11, "BB");
        Assert.Equal(new[] { (1L, (ushort)1), (11L, (ushort)2) }, _due.Select(op => (op.EntitySequenceNumber, op.StateTypeId)));

        Assert.True(_entities.Remove(Id, "A", out _, out _));
        Assert.Equal(new[] { "BB" }, _entities.Subscriptions.Select(s => s.StateTypeName));
    }

    [Fact]
    public void Removed_GivesBackTheAnswersThatWaited()
    {
        Follow(0);
        Answer(1, sequence: 2);
        Answer(2, sequence: 3);

        Assert.True(_entities.Remove(Id, Type, out var subscription, out var unanswered));
        Assert.Equal(Id, subscription.EntityId);
        Assert.Equal(new long[] { 1, 2 }, unanswered.Select(a => a.RequestId));
        Assert.False(_entities.IsAnswerHeld(1));
        Assert.False(_entities.Remove(Id, Type, out _, out _));
        Assert.Equal(BroadcastPlace.Repeated, Broadcast(1));
        Assert.Empty(TakeDue());
    }

    [Fact]
    public void RemoveAll_ReturnsOnlyRealSubscriptions()
    {
        Follow(0);
        Answer(1, sequence: 2);
        _entities.AskForSnapshot("asked", Type);

        Assert.Equal(new[] { Id }, _entities.RemoveAll().Select(s => s.EntityId));
        Assert.False(_entities.IsFollowed("asked", Type));
        Assert.False(_entities.IsAnswerHeld(1));
    }
}
