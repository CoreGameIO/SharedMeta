using System;
using System.Collections.Generic;
using SharedMeta.Core.Diagnostics;

namespace SharedMeta.Server.Core.Telemetry
{
    /// <summary>
    /// Receives every accepted client metrics report after validation. Register as many as needed
    /// (<c>services.AddSingleton&lt;IClientMetricsSink, MySink&gt;()</c>); the built-in meter export is
    /// separate (<see cref="ClientMetricsOptions.UseMeterSink"/>). Called on the request thread —
    /// queue anything slow. Exceptions are logged and do not fail the request.
    /// </summary>
    public interface IClientMetricsSink
    {
        void Write(ClientMetricsBatch batch);
    }

    /// <summary>One validated report: every tag value is from a declared set or folded.</summary>
    public sealed class ClientMetricsBatch
    {
        /// <summary>Authenticated player; null for an anonymous report.</summary>
        public string? PlayerId { get; init; }

        /// <summary>Closed set (<see cref="ClientMetricLabels"/>).</summary>
        public string Platform { get; init; } = ClientMetricLabels.Unknown;

        /// <summary><c>major.minor</c>, <c>other</c> past the per-host limit, or <c>unknown</c>.</summary>
        public string ClientVersion { get; init; } = ClientMetricLabels.Unknown;

        /// <summary>Window start as the client reported it (UTC).</summary>
        public DateTime WindowStartUtc { get; init; }

        public int WindowMs { get; init; }

        public IReadOnlyList<ClientHistogramPoint> Histograms { get; init; } = Array.Empty<ClientHistogramPoint>();

        public IReadOnlyList<ClientCounterPoint> Counters { get; init; } = Array.Empty<ClientCounterPoint>();
    }

    /// <summary>One histogram series of a report, buckets dense (<c>Bounds.Length + 1</c>).</summary>
    public sealed class ClientHistogramPoint
    {
        public ClientMetricDefinition Definition { get; init; } = null!;

        /// <summary>Tag values in the definition's order, folded.</summary>
        public string[] TagValues { get; init; } = Array.Empty<string>();

        /// <summary>The method's mode for a <see cref="ClientMetricDefinition.PerMethod"/> metric, else null.</summary>
        public string? Mode { get; init; }

        public long[] BucketCounts { get; init; } = Array.Empty<long>();

        public long Count { get; init; }

        public double Sum { get; init; }
    }

    /// <summary>One counter series of a report.</summary>
    public sealed class ClientCounterPoint
    {
        public ClientMetricDefinition Definition { get; init; } = null!;

        public string[] TagValues { get; init; } = Array.Empty<string>();

        public string? Mode { get; init; }

        public long Value { get; init; }
    }
}
