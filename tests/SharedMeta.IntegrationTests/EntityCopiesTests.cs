using System.Collections.Generic;
using System.Linq;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>What the client knows about its copies of entities, alone: who is followed, which snapshot wins, what is reloaded.</summary>
public class EntityCopiesTests
{
    private static readonly EntityKey A = new("a", "S");
    private static readonly EntityKey B = new("b", "S");
    private static readonly EntityKey C = new("c", "S");

    private readonly EntityCopies _copies = new();

    private static SubscriptionResult Snapshot(EntityKey key, long sequence, long appliedUpTo = 0, long crossCall = 0) => new()
    {
        EntityId = key.EntityId,
        StateTypeName = key.StateTypeName,
        Status = SubscriptionStatus.Refreshed,
        EntitySequenceNumber = sequence,
        AppliedCallCounter = appliedUpTo,
        AppliedCrossCalls = crossCall == 0 ? null : new AppliedCrossCalls { CallCounter = crossCall },
    };

    private EntityCopy Open(EntityKey key, long sequence = 1)
    {
        var copy = _copies.Install(Snapshot(key, sequence), _copies.AskForSnapshots(), lastEnqueueSeq: 0);
        _copies.MarkOpen(key);
        return copy;
    }

    private static PendingRequest CrossCall(EntityKey from, params EntityKey[] to) => new()
    {
        EntityId = from.EntityId,
        StateTypeName = from.StateTypeName,
        CrossCalls = to.Select(k => new CrossEntityLocalResult { EntityId = k.EntityId, StateTypeName = k.StateTypeName }).ToList(),
    };

    private long ClaimOf(EntityKey key) => _copies.Claims().Single(c => c.Key == key).Sequence;

    [Fact]
    public void CopyLivesAsLongAsSomebodyFollowsTheEntity()
    {
        Open(A);
        _copies.BeginDraining(A);
        _copies.RequestReload(A, withLinked: false);
        Assert.True(_copies.EndDraining(A));
        Assert.NotNull(_copies.Find(A));

        _copies.Forget(A);
        Assert.Null(_copies.Find(A));
        Assert.False(_copies.AnyReload);
        Assert.False(_copies.IsFollowed(A));
    }

    [Fact]
    public void DrainEnds_CopyNobodyElseFollowsIsForgotten()
    {
        _copies.BeginDraining(A);
        _copies.Install(Snapshot(A, 3), _copies.AskForSnapshots(), 0);
        Assert.True(_copies.EndDraining(A));
        Assert.Null(_copies.Find(A));
        Assert.False(_copies.EndDraining(A));
    }

    [Fact]
    public void FailedOpening_LeavesNothing_UnlessAnotherOneIsUnderWay()
    {
        _copies.BeginOpening(A);
        _copies.BeginOpening(A);
        _copies.RequestReload(A, withLinked: false);
        _copies.EndOpening(A);
        Assert.True(_copies.AnyReload);
        _copies.EndOpening(A);
        Assert.False(_copies.AnyReload);
        Assert.False(_copies.IsOpening(A));
    }

    [Fact]
    public void ReloadIsAskedOnlyForAFollowedEntity()
    {
        _copies.RequestReload(A, withLinked: false);
        Assert.False(_copies.AnyReload);
    }

    [Fact]
    public void Claims_GoOnFromTheSequence_AndAskForASnapshotOfAWrongCopy()
    {
        Open(A, 5).Advance(7);
        Open(B, 5);
        _copies.BeginDraining(C);
        _copies.RequestReload(B, withLinked: false);
        Assert.Equal(7, ClaimOf(A));
        Assert.Equal(-1, ClaimOf(B));
        Assert.Equal(0, ClaimOf(C));

        Assert.Equal(new[] { B }, _copies.LeaveReloadsToResume());
        Assert.False(_copies.AnyReload);
        Assert.Equal(-1, ClaimOf(B));

        _copies.Install(Snapshot(B, 6), _copies.AskForSnapshots(), 0);
        Assert.Equal(6, ClaimOf(B));
    }

    [Fact]
    public void SnapshotServesTheReloadsAskedForBeforeIt()
    {
        Open(A);
        _copies.RequestReload(A, withLinked: true);
        var asked = _copies.AskForSnapshots();
        _copies.RequestReload(A, withLinked: false);
        _copies.Install(Snapshot(A, 2), asked, 0);
        Assert.True(_copies.NeedsReload(A));

        _copies.Install(Snapshot(A, 3), _copies.AskForSnapshots(), 0);
        Assert.False(_copies.NeedsReload(A));
    }

    [Fact]
    public void OlderSnapshotDoesNotReplaceANewerOne_UnlessItHasMore()
    {
        Open(A, 1);
        var older = _copies.AskForSnapshots();
        var newer = _copies.AskForSnapshots();
        _copies.Install(Snapshot(A, 5), newer, 0);
        Assert.True(_copies.HasNewer(Snapshot(A, 4), older));
        Assert.True(_copies.HasNewer(Snapshot(A, 5), older));
        Assert.False(_copies.HasNewer(Snapshot(A, 6), older));
        Assert.True(_copies.IsInstalled(Snapshot(A, 5), newer));
        Assert.False(_copies.IsInstalled(Snapshot(A, 5), older));
    }

    [Fact]
    public void SnapshotIsOvertaken_OnlyByWhatCameAfterItWasAskedFor()
    {
        var copy = Open(A, 5);
        copy.Advance(9);
        Assert.False(_copies.IsOvertaken(Snapshot(A, 6), knownWhenAsked: 9));
        copy.Advance(10);
        Assert.True(_copies.IsOvertaken(Snapshot(A, 6), knownWhenAsked: 9));
        Assert.False(_copies.IsOvertaken(Snapshot(A, 10), knownWhenAsked: 9));
    }

    [Fact]
    public void NewerSnapshotThatCameWhileTheGameWasOpeningTheEntity_IsNoticed()
    {
        _copies.BeginOpening(A);
        var opening = _copies.AskForSnapshots();
        _copies.Install(Snapshot(A, 5), _copies.AskForSnapshots(), 0);
        Assert.True(_copies.MissedNewer(Snapshot(A, 4), opening));

        _copies.Forget(A);
        Assert.False(_copies.MissedNewer(Snapshot(A, 4), opening));
    }

    [Fact]
    public void RejectedSnapshot_IsNotInstalled()
    {
        Open(A, 1);
        var asked = _copies.AskForSnapshots();
        _copies.Install(Snapshot(A, 2), asked, 0).Reject();
        Assert.False(_copies.IsInstalled(Snapshot(A, 2), asked));
        Assert.False(_copies.HasNewer(Snapshot(A, 2), default));
    }

    [Fact]
    public void LatestCrossEntityCallOfASnapshot_IsNotTakenAsAppliedAsAWhole()
    {
        var copy = _copies.Install(Snapshot(A, 1, appliedUpTo: 3, crossCall: 7), _copies.AskForSnapshots(), 0);
        Assert.Equal(6, copy.TakenAsAppliedUpTo);
        Assert.Equal(7, copy.LatestCall);
        copy.NoteCall(5);
        Assert.Equal(7, copy.LatestCall);
        copy.NoteCall(8);
        Assert.Equal(8, copy.LatestCall);
    }

    [Fact]
    public void NewSession_KeepsTheOpenCopies_AndEndsTheRest()
    {
        Open(A, 4);
        _copies.BeginDraining(B);
        _copies.RequestReload(A, withLinked: false);
        var asked = _copies.AskForSnapshots();
        _copies.StartSession();
        Assert.Equal(4, _copies.Find(A)!.Sequence);
        Assert.False(_copies.IsFollowed(B));
        Assert.False(_copies.AnyReload);
        Assert.NotEqual(asked.Era, _copies.Era);
        Assert.Equal(asked.Ticket, asked.InEra(_copies.Era).Ticket);
    }

    [Fact]
    public void ForgetAll_EndsTheEra_ButNotASubscribeInFlight()
    {
        Open(A);
        _copies.BeginOpening(B);
        var asked = _copies.AskForSnapshots();
        _copies.ForgetAll();
        Assert.NotEqual(asked.Era, _copies.Era);
        Assert.Empty(_copies.Open);
        Assert.Null(_copies.Find(A));
        Assert.True(_copies.IsOpening(B));
        _copies.EndOpening(B);
    }

    [Fact]
    public void Reload_TakesTheEntitiesThatCallsConnect_OnlyWhereAskedFor()
    {
        Open(A);
        Open(B);
        Open(C);
        var calls = new List<PendingRequest> { CrossCall(B, C), CrossCall(A, B) };
        _copies.RequestReload(A, withLinked: false);
        Assert.Equal(new[] { A }, _copies.ToReload(calls));

        _copies.RequestReload(A, withLinked: true);
        Assert.Equal(new[] { A, B, C }, _copies.ToReload(calls).OrderBy(k => k.EntityId));

        _copies.RequestReload(A, withLinked: false);
        _copies.BeginOpening(B);
        Assert.Equal(new[] { A, C }, _copies.ToReload(calls).OrderBy(k => k.EntityId));
    }

    [Fact]
    public void TypeOpenUnderAnId_IsTold_OnlyWhenThereIsOne()
    {
        Assert.Null(_copies.OnlyOpenTypeOf("a"));
        Open(A);
        Assert.Equal("S", _copies.OnlyOpenTypeOf("a"));
        Open(new EntityKey("a", "T"));
        Assert.Null(_copies.OnlyOpenTypeOf("a"));
    }
}
