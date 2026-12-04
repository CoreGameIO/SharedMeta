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
    public void NewInstance_ReplacesThePlayersSlot()
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        marks.Record("p1", first, 10, now, Retention, 256);
        marks.Record("p1", second, 1, now, Retention, 256);

        Assert.Equal(1, marks.Count);
        Assert.Equal(0, marks.AppliedCounter("p1", first, now, Retention));
        Assert.Equal(1, marks.AppliedCounter("p1", second, now, Retention));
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

    [Fact]
    public void PastTheCap_LeastRecentlyActiveIsEvicted()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var t = DateTime.UtcNow.Ticks;

        marks.Record("old", instance, 1, t, Retention, 2);
        marks.Record("mid", instance, 1, t + 1, Retention, 2);
        marks.Record("new", instance, 1, t + 2, Retention, 2);

        Assert.Equal(2, marks.Count);
        Assert.Equal(0, marks.AppliedCounter("old", instance, t + 2, Retention));
        Assert.Equal(1, marks.AppliedCounter("new", instance, t + 2, Retention));
    }

    [Fact]
    public void PackUnpack_RoundTrips_AndBadBytesYieldNoMarks()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;
        marks.Record("p1", instance, 7, now, Retention, 256);
        marks.Record("p2", instance, 9, now, Retention, 256);
        Assert.True(marks.Dirty);

        var bytes = marks.Pack();
        Assert.False(marks.Dirty);
        var restored = AppliedCallMarks.Unpack(bytes);

        Assert.Equal(7, restored.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(9, restored.AppliedCounter("p2", instance, now, Retention));
        Assert.Null(new AppliedCallMarks().Pack());
        Assert.Equal(0, AppliedCallMarks.Unpack(new byte[] { 99, 1, 2 }).Count);
        Assert.Equal(0, AppliedCallMarks.Unpack(bytes!.Take(bytes!.Length - 3).ToArray()).Count);
    }

    [Fact]
    public void DamagedBytes_NeverThrow()
    {
        var marks = new AppliedCallMarks();
        marks.Record("p1", Guid.NewGuid(), 7, DateTime.UtcNow.Ticks, Retention, 256);
        var bytes = marks.Pack()!;

        // Every truncation, including one inside the 16-byte instance id.
        for (int length = 0; length < bytes.Length; length++)
            Assert.Equal(0, AppliedCallMarks.Unpack(bytes.Take(length).ToArray()).Count);

        // A negative or impossible slot count.
        var negative = (byte[])bytes.Clone();
        BitConverter.GetBytes(-1).CopyTo(negative, 1);
        Assert.Equal(0, AppliedCallMarks.Unpack(negative).Count);
        var huge = (byte[])bytes.Clone();
        BitConverter.GetBytes(int.MaxValue).CopyTo(huge, 1);
        Assert.Equal(0, AppliedCallMarks.Unpack(huge).Count);

        // A corrupted string length prefix.
        var badString = (byte[])bytes.Clone();
        badString[5] = 0xFF;
        AppliedCallMarks.Unpack(badString);
    }
}
