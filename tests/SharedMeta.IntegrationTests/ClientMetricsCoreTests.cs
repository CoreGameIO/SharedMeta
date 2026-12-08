using MemoryPack;
using MessagePack;
using SharedMeta.Core.Diagnostics;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Bucket math, definition rules, label normalization and wire tolerance of client metric reports.</summary>
public partial class ClientMetricsCoreTests
{
    [Theory]
    [InlineData(-5, 0)]
    [InlineData(1, 0)]       // a value on a bound belongs to that bound's bucket: (prev, bound]
    [InlineData(1.0001, 1)]
    [InlineData(2, 1)]
    [InlineData(15000, 21)]
    [InlineData(15000.1, 22)] // overflow bucket
    public void BucketIndex_UsesUpperInclusiveBounds(double value, int expected)
        => Assert.Equal(expected, ClientMetricBuckets.BucketIndex(ClientMetricBuckets.LatencyMs, value));

    [Fact]
    public void BoundsHash_DependsOnlyOnTheBounds()
    {
        var copy = (double[])ClientMetricBuckets.LatencyMs.Clone();
        Assert.Equal(ClientMetricBuckets.BoundsHash(ClientMetricBuckets.LatencyMs), ClientMetricBuckets.BoundsHash(copy));
        copy[3] += 0.5;
        Assert.NotEqual(ClientMetricBuckets.BoundsHash(ClientMetricBuckets.LatencyMs), ClientMetricBuckets.BoundsHash(copy));
    }

    [Fact]
    public void Presets_AreValid()
    {
        ClientMetricBuckets.Validate(ClientMetricBuckets.LatencyMs, "latency");
        ClientMetricBuckets.Validate(ClientMetricBuckets.Count, "count");
        ClientMetricBuckets.Validate(ClientMetricBuckets.Fps, "fps");
        Assert.Equal(7, SharedMetaClientMetricDefinitions.All.Select(d => d.Name).Distinct().Count());
    }

    [Fact]
    public void Definition_RejectsWhatTheServerCouldNotExportSafely()
    {
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Counter("Game.Fps"));
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Counter("game.x", ClientMetricTag.Free("platform")));
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Counter("game.x", ClientMetricTag.Free("a"), ClientMetricTag.Free("a")));
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Counter("game.x",
            ClientMetricTag.Free("a"), ClientMetricTag.Free("b"), ClientMetricTag.Free("c"), ClientMetricTag.Free("d"), ClientMetricTag.Free("e")));
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Histogram("game.x", new double[] { 1, 1 }));
        Assert.Throws<ArgumentException>(() => ClientMetricDefinition.Histogram("game.x", new double[] { -1, 1 })); // sum is a monotonic counter
        Assert.Throws<ArgumentException>(() => new ClientMetricDefinition("game.x", ClientMetricKind.Counter, new double[] { 1 }));
        Assert.Throws<ArgumentException>(() => new ClientMetricDefinition("game.x", ClientMetricKind.Counter, null, ClientMetricTag.Free("service")) { PerMethod = true });
    }

    [Theory]
    [InlineData("IPhonePlayer", "ios")]
    [InlineData("Android", "android")]
    [InlineData("WindowsEditor", "windows")]
    [InlineData("OSXPlayer", "macos")]
    [InlineData("LinuxPlayer", "linux")]
    [InlineData("WebGLPlayer", "webgl")]
    [InlineData("PS5", "console")]
    [InlineData("GameCoreXboxSeries", "console")]
    [InlineData("Toaster", "other")]
    [InlineData(null, "unknown")]
    public void Platform_IsNormalizedToAClosedSet(string? input, string expected)
        => Assert.Equal(expected, ClientMetricLabels.NormalizePlatform(input));

    [Theory]
    [InlineData("1.4.3", "1.4")]
    [InlineData("v2.10-beta", "2.10")]
    [InlineData("01.02", "1.2")]
    [InlineData("1", "unknown")]
    [InlineData("abc", "unknown")]
    [InlineData("1.٣", "unknown")] // non-ASCII digit
    [InlineData("", "unknown")]
    public void Version_IsCutToMajorMinor(string input, string expected)
        => Assert.Equal(expected, ClientMetricLabels.NormalizeVersion(input));

    private static ClientMetricsReport Sample() => new()
    {
        ClientVersion = "1.4.3",
        Platform = "android",
        WindowStartUtcTicks = 638_000_000_000_000_000,
        WindowMs = 60_000,
        Histograms = new()
        {
            new ClientHistogramSeries
            {
                Name = "sharedmeta.client.call.duration",
                TagValues = new[] { "rpc", "IShop", "Buy", "success" },
                BoundsHash = SharedMetaClientMetricDefinitions.CallDuration.BoundsHash,
                BucketIndexes = new ushort[] { 3, 9 },
                BucketCounts = new long[] { 5, 2 },
                Sum = 123.5,
            },
        },
        Counters = new() { new ClientCounterSeries { Name = "sharedmeta.client.desync", TagValues = new[] { "result" }, Value = 1 } },
    };

    private static void AssertSample(ClientMetricsReport r)
    {
        Assert.Equal(ClientMetricsReport.CurrentSchema, r.Schema);
        Assert.Equal("1.4.3", r.ClientVersion);
        var h = Assert.Single(r.Histograms!);
        Assert.Equal(new ushort[] { 3, 9 }, h.BucketIndexes);
        Assert.Equal(new long[] { 5, 2 }, h.BucketCounts);
        Assert.Equal(123.5, h.Sum);
        Assert.Equal(SharedMetaClientMetricDefinitions.CallDuration.BoundsHash, h.BoundsHash);
        Assert.Equal(1, Assert.Single(r.Counters!).Value);
    }

    [Fact]
    public void Report_RoundTrips_MemoryPack_And_MessagePack()
    {
        AssertSample(MemoryPackSerializer.Deserialize<ClientMetricsReport>(MemoryPackSerializer.Serialize(Sample()))!);
        AssertSample(MessagePackSerializer.Deserialize<ClientMetricsReport>(MessagePackSerializer.Serialize(Sample())));
    }

    // A client built before a field existed (here: before Counters) must still be read, and a newer
    // client's extra field skipped — the endpoint serves every version in the field at once.
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
    public partial class ReportWithoutCounters
    {
        [Key(0), MemoryPackOrder(0)] public int Schema { get; set; } = 1;
        [Key(1), MemoryPackOrder(1)] public string? ClientVersion { get; set; }
        [Key(2), MemoryPackOrder(2)] public string? Platform { get; set; }
        [Key(3), MemoryPackOrder(3)] public long WindowStartUtcTicks { get; set; }
        [Key(4), MemoryPackOrder(4)] public int WindowMs { get; set; }
        [Key(5), MemoryPackOrder(5)] public List<ClientHistogramSeries>? Histograms { get; set; }
    }

    [Fact]
    public void Report_IsVersionTolerant_BothWays()
    {
        var older = new ReportWithoutCounters { ClientVersion = "1.0", WindowMs = 1000 };

        var fromOldMp = MemoryPackSerializer.Deserialize<ClientMetricsReport>(MemoryPackSerializer.Serialize(older))!;
        Assert.Equal("1.0", fromOldMp.ClientVersion);
        Assert.Null(fromOldMp.Counters);
        var fromOldMsg = MessagePackSerializer.Deserialize<ClientMetricsReport>(MessagePackSerializer.Serialize(older));
        Assert.Equal(1000, fromOldMsg.WindowMs);

        var newOnOldMp = MemoryPackSerializer.Deserialize<ReportWithoutCounters>(MemoryPackSerializer.Serialize(Sample()))!;
        Assert.Equal("android", newOnOldMp.Platform);
        Assert.Single(newOnOldMp.Histograms!);
        var newOnOldMsg = MessagePackSerializer.Deserialize<ReportWithoutCounters>(MessagePackSerializer.Serialize(Sample()));
        Assert.Equal("android", newOnOldMsg.Platform);
    }
}
