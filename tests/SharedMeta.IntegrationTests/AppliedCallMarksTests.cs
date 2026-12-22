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

        Assert.Equal(1, marks.Count);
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
        Assert.Equal(1, marks.Count);
    }

    [Fact]
    public void FormatV3_WrittenOnlyForSeveralInstances_RoundTrips_AndDamageNeverThrows()
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        marks.Record("p1", first, 10, now, null, 256, clientTimeTicks: now - 5);
        marks.RecordClientTime("p2", now - 7, now, null, 256);
        Assert.Equal((byte)2, marks.Pack()![0]);

        marks.Record("p1", second, 4, now + 1, null, 256);
        var bytes = marks.Pack()!;
        Assert.Equal((byte)3, bytes[0]);

        var restored = AppliedCallMarks.Unpack(bytes);
        Assert.Equal(2, restored.Count);
        Assert.Equal(10, restored.AppliedCounter("p1", first, now, null));
        Assert.Equal(4, restored.AppliedCounter("p1", second, now, null));
        Assert.Equal(now - 5, restored.LastClientTimeTicks("p1"));
        Assert.Equal(now - 7, restored.LastClientTimeTicks("p2"));
        Assert.Equal(bytes, restored.Pack());

        for (int length = 0; length < bytes.Length; length++)
            Assert.Equal(0, AppliedCallMarks.Unpack(bytes.Take(length).ToArray()).Count);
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

    [Fact]
    public void FormatV2_RoundTripsLastClientTimeTicks_AndPreservesAcrossInstanceRestart()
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

        var bytes = marks.Pack();
        var restored = AppliedCallMarks.Unpack(bytes);
        Assert.Equal(t2, restored.LastClientTimeTicks("p1"));
        Assert.Equal(1, restored.AppliedCounter("p1", second, now, Retention));
    }

    [Fact]
    public void FormatV1_UnpacksBackwardCompatibly_WithZeroLastClientTimeTicks()
    {
        var instance = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;

        // Synthesize a format v1 payload (no LastClientTimeTicks field).
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)1);
            w.Write(1);
            w.Write("p1");
            w.Write(instance.ToByteArray());
            w.Write(42L);
            w.Write(now);
        }

        var restored = AppliedCallMarks.Unpack(ms.ToArray());
        Assert.Equal(1, restored.Count);
        Assert.Equal(42, restored.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(0, restored.LastClientTimeTicks("p1"));
    }

    [Fact]
    public void Pack_UsesV1Format_WhenNoSlotHasClientTimeTicks_AndV2WhenPresent()
    {
        var marks = new AppliedCallMarks();
        var instance = Guid.NewGuid();
        var now = DateTime.UtcNow.Ticks;

        // Rolling-deploy compatibility: no LastClientTimeTicks recorded -> writes v1.
        marks.Record("p1", instance, 5, now, Retention, 256);
        var v1Bytes = marks.Pack()!;
        Assert.Equal((byte)1, v1Bytes[0]);

        var restoredV1 = AppliedCallMarks.Unpack(v1Bytes);
        Assert.Equal(5, restoredV1.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(0, restoredV1.LastClientTimeTicks("p1"));

        // Once any slot records a non-zero clientTimeTicks -> writes v2.
        var tClient = now - TimeSpan.FromMinutes(10).Ticks;
        marks.Record("p1", instance, 6, now, Retention, 256, clientTimeTicks: tClient);
        var v2Bytes = marks.Pack()!;
        Assert.Equal((byte)2, v2Bytes[0]);

        var restoredV2 = AppliedCallMarks.Unpack(v2Bytes);
        Assert.Equal(6, restoredV2.AppliedCounter("p1", instance, now, Retention));
        Assert.Equal(tClient, restoredV2.LastClientTimeTicks("p1"));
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
