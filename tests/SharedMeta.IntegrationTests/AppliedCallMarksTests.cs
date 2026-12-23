using SharedMeta.Server.Core.Grains;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class AppliedCallMarksTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(2);

    [Fact]
    public void Record_KeepsHighestCounter_PerPlayerAndInstance()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;

        marks.Record("p1", instance, 3, now, Retention, 256);
        marks.Record("p1", instance, 2, now, Retention, 256);

        Assert.Equal(3, marks.AppliedCounter("p1", instance, now, Retention));
        Assert.True(marks.IsApplied("p1", instance, 3, now, Retention));
        Assert.False(marks.IsApplied("p1", instance, 4, now, Retention));
        Assert.Equal(0, marks.AppliedCounter("p1", Guid.NewGuid(), now, Retention));
        Assert.Equal(0, marks.AppliedCounter("p2", instance, now, Retention));
    }

    [Fact]
    public void NewInstance_KeepsThePreviousInstancesMark()
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        marks.Record("p1", first, 10, now, Retention, 256);
        marks.Record("p1", second, 1, now, Retention, 256);

        Assert.Single(marks.Players);
        Assert.Equal(10, marks.AppliedCounter("p1", first, now, Retention));
        Assert.Equal(1, marks.AppliedCounter("p1", second, now, Retention));
    }

    [Fact]
    public void PastTheInstanceCap_LeastRecentlyActiveInstanceIsDropped()
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        var ids = Enumerable.Range(0, AppliedCallMarks.MaxInstancesPerPlayer + 1).Select(_ => Guid.NewGuid()).ToArray();

        for (int i = 0; i < ids.Length - 1; i++)
            marks.Record("p1", ids[i], i + 1, now + i, null, 256);
        // The oldest instance becomes the most recent one, so the second oldest goes.
        marks.Record("p1", ids[0], 50, now + 100, null, 256);
        marks.Record("p1", ids[^1], 1, now + 101, null, 256);

        Assert.Equal(50, marks.AppliedCounter("p1", ids[0], now + 101, null));
        Assert.Equal(0, marks.AppliedCounter("p1", ids[1], now + 101, null));
        Assert.Equal(3, marks.AppliedCounter("p1", ids[2], now + 101, null));
        Assert.Equal(1, marks.AppliedCounter("p1", ids[^1], now + 101, null));
        Assert.Single(marks.Players);
    }

    private static CrossCallAnswer Answer(string path, byte result, ushort methodId = 7, uint args = 11)
        => new() { Path = path, MethodId = methodId, ArgsCrc = args, EntitySequence = 5, ResultBytes = [result] };

    [Fact]
    public void CrossCalls_AnswersOfTheLatestOuterCallAreKept()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;
        AppliedCallMarks.CrossCallMatch Find(long outer, string path, uint args, out CrossCallAnswer? answer)
            => marks.FindCrossCall("p1", instance, outer, path, 7, args, now, Retention, out answer);

        marks.RecordCrossCall("p1", instance, 4, Answer("0", 1), now, Retention, 256);
        marks.RecordCrossCall("p1", instance, 4, Answer("1.0", 2), now, Retention, 256);

        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, Find(4, "1.0", 11, out var found));
        Assert.Equal([2], found!.ResultBytes);
        Assert.Equal(5, found.EntitySequence);
        Assert.Equal(AppliedCallMarks.CrossCallMatch.None, Find(4, "1", 11, out _));
        Assert.Equal(AppliedCallMarks.CrossCallMatch.Diverged, Find(4, "0", 12, out _));
        Assert.Equal(AppliedCallMarks.CrossCallMatch.None,
            marks.FindCrossCall("p2", instance, 4, "0", 7, 11, now, Retention, out _));
        // Being reached by a call says nothing about the player's direct calls here.
        Assert.Equal(0, marks.AppliedCounter("p1", instance, now, Retention));

        marks.RecordCrossCall("p1", instance, 6, Answer("0", 3), now, Retention, 256);
        Assert.Equal(AppliedCallMarks.CrossCallMatch.None, Find(4, "0", 11, out _));
        // A one-way call that arrived late does not push out the latest answers.
        marks.RecordCrossCall("p1", instance, 5, Answer("0", 4), now, Retention, 256);
        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, Find(6, "0", 11, out _));

        marks.Record("p1", instance, 9, now, Retention, 256);
        Assert.Equal(9, marks.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, Find(6, "0", 11, out _));
        now += Retention.Ticks + 1;
        Assert.Equal(AppliedCallMarks.CrossCallMatch.None, Find(6, "0", 11, out _));
    }

    [Fact]
    public void LatestCrossCalls_AreThoseOfTheInstancesLatestOuterCall()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;
        Assert.Null(marks.LatestCrossCalls("p1", instance, now, Retention));

        marks.Record("p1", instance, 3, now, Retention, 256);
        Assert.Null(marks.LatestCrossCalls("p1", instance, now, Retention));

        marks.RecordCrossCall("p1", instance, 4, Answer("0", 1), now, Retention, 256);
        marks.RecordCrossCall("p1", instance, 5, Answer("0", 2, methodId: 8, args: 12), now, Retention, 256);
        marks.RecordCrossCall("p1", instance, 5, Answer("1.0", 3), now, Retention, 256);
        marks.RecordCrossCall("p1", other, 9, Answer("0", 4), now, Retention, 256);

        var latest = marks.LatestCrossCalls("p1", instance, now, Retention)!;
        Assert.Equal(5, latest.CallCounter);
        Assert.Equal(new[] { ("0", (ushort)8, 12u, (byte)2), ("1.0", (ushort)7, 11u, (byte)3) },
            latest.Calls.Select(c => (c.Path, c.MethodId, c.ArgsCrc, Assert.Single(c.ResultBytes))));
        Assert.Equal(9, marks.LatestCrossCalls("p1", other, now, Retention)!.CallCounter);
        Assert.Null(marks.LatestCrossCalls("p1", Guid.NewGuid(), now, Retention));
        Assert.Null(marks.LatestCrossCalls("p2", instance, now, Retention));

        now += Retention.Ticks + 1;
        Assert.Null(marks.LatestCrossCalls("p1", instance, now, Retention));
        Assert.NotNull(marks.LatestCrossCalls("p1", instance, now, retention: null));
    }

    [Fact]
    public void ExpiredMark_IsNotReported()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var then = DateTime.UtcNow.Ticks;

        marks.Record("p1", instance, 5, then, Retention, 256);

        Assert.Equal(0, marks.AppliedCounter("p1", instance, then + Retention.Ticks + 1, Retention));
    }

    /// <summary>
    /// Each client start has its own instance id, and its answers to cross-entity calls can be large.
    /// </summary>
    [Fact]
    public void ExpiredInstances_AreDroppedByTheNextCallOfAnotherOne()
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        var current = Guid.NewGuid();
        marks.RecordCrossCall("p1", Guid.NewGuid(), 1, Answer("0", 1), now, Retention, 256);
        marks.RecordCrossCall("p1", current, 1, Answer("0", 1), now + 1, Retention, 256);

        now += Retention.Ticks + 1;
        marks.Record("p1", current, 2, now, Retention, 256);

        Assert.Single(marks.Players["p1"].Instances);
        Assert.Equal(2, marks.AppliedCounter("p1", current, now, Retention));
        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, marks.FindCrossCall("p1", current, 1, "0", 7, 11, now, Retention, out _));
    }

    /// <summary>
    /// The client was told there is no mark and counts from there. The next call it makes must not
    /// bring the old number back, or the calls after it would pass for applied ones.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredMark_StaysForgottenAfterANewCall(bool newCallIsACrossCall)
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var then = DateTime.UtcNow.Ticks;
        marks.Record("p1", instance, 40, then, Retention, 256);
        marks.RecordCrossCall("p1", instance, 41, Answer("0", 1), then, Retention, 256);

        var now = then + Retention.Ticks + 1;
        if (newCallIsACrossCall) marks.RecordCrossCall("p1", instance, 3, Answer("0", 2), now, Retention, 256);
        else marks.Record("p1", instance, 3, now, Retention, 256);

        Assert.Equal(newCallIsACrossCall ? 0 : 3, marks.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(AppliedCallMarks.CrossCallMatch.None, marks.FindCrossCall("p1", instance, 41, "0", 7, 11, now, Retention, out _));
        if (newCallIsACrossCall)
            Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, marks.FindCrossCall("p1", instance, 3, "0", 7, 11, now, Retention, out _));
    }

    [Fact]
    public void PastTheCap_LeastRecentlyActiveIsEvicted()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var t = DateTime.UtcNow.Ticks;

        marks.Record("old", instance, 1, t, Retention, 2);
        marks.Record("mid", instance, 1, t + 1, Retention, 2);
        marks.Record("new", instance, 1, t + 2, Retention, 2);

        Assert.Equal(2, marks.Players.Count);
        Assert.Equal(0, marks.AppliedCounter("old", instance, t + 2, Retention));
        Assert.Equal(1, marks.AppliedCounter("new", instance, t + 2, Retention));
    }

    [Fact]
    public void LastClientTimeTicks_SurvivesAnInstanceRestart()
    {
        var marks = new AppliedCallMarks();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;
        var t1 = now - TimeSpan.FromMinutes(20).Ticks;
        var t2 = now - TimeSpan.FromMinutes(10).Ticks;

        marks.Record("p1", first, 1, now, Retention, 256, clientTimeTicks: t1);
        Assert.Equal(t1, marks.LastClientTimeTicks("p1"));

        // Restarting client (new instance id) resets HighestCounter but preserves LastClientTimeTicks watermark.
        marks.Record("p1", second, 1, now, Retention, 256, clientTimeTicks: t1 - 5000);
        Assert.Equal(t1, marks.LastClientTimeTicks("p1"));
        Assert.Equal(1, marks.AppliedCounter("p1", second, now, Retention));

        // RecordClientTime advances watermark without changing counter.
        marks.RecordClientTime("p1", t2, now, Retention, 256);
        Assert.Equal(t2, marks.LastClientTimeTicks("p1"));
        Assert.Equal(1, marks.AppliedCounter("p1", second, now, Retention));
    }

    [Fact]
    public void ClientTimeOfAPlainCall_DoesNotSaveAPlayerFromEviction()
    {
        var marks = new AppliedCallMarks();
        var quiet = Guid.NewGuid();
        var t = DateTime.UtcNow.Ticks;
        marks.Record("visitor", Guid.NewGuid(), 1, t, Retention, 2, clientTimeTicks: t);
        marks.Record("quiet", quiet, 1, t + 1, Retention, 2);

        marks.RecordClientTime("visitor", t + 2, t + 2, Retention, 2);
        marks.Record("newcomer", Guid.NewGuid(), 1, t + 3, Retention, 2);

        Assert.True(marks.IsApplied("quiet", quiet, 1, t + 3, Retention));
        Assert.False(marks.Players.ContainsKey("visitor"));
    }

    [Fact]
    public void OfflineReplayWindow_WithoutALimit_DoesNotOverflow()
    {
        var window = new EntityGrainOptions { OfflineReplayWindow = TimeSpan.MaxValue }.OfflineReplayWindowTicks;
        Assert.InRange(window, TimeSpan.FromDays(365).Ticks, DateTime.UtcNow.Ticks);
        Assert.Equal(0, new EntityGrainOptions { OfflineReplayWindow = TimeSpan.FromHours(-1) }.OfflineReplayWindowTicks);
    }

    [Fact]
    public void NullRetention_NeverExpiresByAge()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var t0 = DateTime.UtcNow.Ticks;

        marks.Record("p1", instance, 17, t0, retention: null, maxCallers: 256);

        // 30 days later — still recognized when retention is null (default for EntityScope.Private).
        var thirtyDaysLater = t0 + TimeSpan.FromDays(30).Ticks;
        Assert.Equal(17, marks.AppliedCounter("p1", instance, thirtyDaysLater, retention: null));
        Assert.True(marks.IsApplied("p1", instance, 17, thirtyDaysLater, retention: null));
        Assert.False(marks.IsApplied("p1", instance, 18, thirtyDaysLater, retention: null));

        // Recording another player still does not evict p1 while under maxCallers.
        marks.Record("p2", Guid.NewGuid(), 1, thirtyDaysLater, retention: null, maxCallers: 256);
        Assert.Equal(17, marks.AppliedCounter("p1", instance, thirtyDaysLater, retention: null));
    }
}
