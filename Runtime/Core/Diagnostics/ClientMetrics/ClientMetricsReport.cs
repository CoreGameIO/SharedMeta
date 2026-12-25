using System.Collections.Generic;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>
    /// One client's metrics for one reporting window, posted to the client-metrics endpoint and
    /// serialized by the host's <c>IMetaSerializer</c>. Values are deltas since the client's last
    /// acknowledged report.
    /// </summary>
    // VersionTolerant, unlike the session DTOs: those are agreed per connection, while every client
    // version in the field writes to this endpoint with no handshake.
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
    public partial class ClientMetricsReport
    {
        public const int CurrentSchema = 1;

        [Key(0), MemoryPackOrder(0)] public int Schema { get; set; } = CurrentSchema;

        /// <summary>Client app version as the client knows it; the server keeps <c>major.minor</c>.</summary>
        [Key(1), MemoryPackOrder(1)] public string? ClientVersion { get; set; }

        /// <summary>Platform name; the server maps it to a closed set.</summary>
        [Key(2), MemoryPackOrder(2)] public string? Platform { get; set; }

        /// <summary>Window start, UTC ticks (server-synced when the client knows the server time).</summary>
        [Key(3), MemoryPackOrder(3)] public long WindowStartUtcTicks { get; set; }

        [Key(4), MemoryPackOrder(4)] public int WindowMs { get; set; }

        [Key(5), MemoryPackOrder(5)] public List<ClientHistogramSeries>? Histograms { get; set; }

        [Key(6), MemoryPackOrder(6)] public List<ClientCounterSeries>? Counters { get; set; }
    }

    /// <summary>Non-empty buckets of one histogram series.</summary>
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
    public partial class ClientHistogramSeries
    {
        [Key(0), MemoryPackOrder(0)] public string Name { get; set; } = "";

        /// <summary>Tag values in the definition's tag order.</summary>
        [Key(1), MemoryPackOrder(1)] public string[]? TagValues { get; set; }

        /// <summary><see cref="ClientMetricBuckets.BoundsHash"/> of the bounds the client counted with.</summary>
        [Key(2), MemoryPackOrder(2)] public uint BoundsHash { get; set; }

        /// <summary>Indexes of the non-empty buckets, ascending; parallel to <see cref="BucketCounts"/>.</summary>
        [Key(3), MemoryPackOrder(3)] public ushort[]? BucketIndexes { get; set; }

        [Key(4), MemoryPackOrder(4)] public long[]? BucketCounts { get; set; }

        /// <summary>Sum of the recorded values, in the metric's unit.</summary>
        [Key(5), MemoryPackOrder(5)] public double Sum { get; set; }
    }

    /// <summary>One counter series.</summary>
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
    public partial class ClientCounterSeries
    {
        [Key(0), MemoryPackOrder(0)] public string Name { get; set; } = "";

        [Key(1), MemoryPackOrder(1)] public string[]? TagValues { get; set; }

        [Key(2), MemoryPackOrder(2)] public long Value { get; set; }
    }
}
