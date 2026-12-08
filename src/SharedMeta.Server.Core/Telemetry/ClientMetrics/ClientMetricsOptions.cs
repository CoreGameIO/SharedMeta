using System;
using System.Collections.Generic;
using SharedMeta.Core.Diagnostics;

namespace SharedMeta.Server.Core.Telemetry
{
    /// <summary>Server side of client metrics (<c>AddMetaClientMetrics</c>).</summary>
    public sealed class ClientMetricsOptions
    {
        private readonly List<ClientMetricDefinition> _custom = new();

        /// <summary>
        /// Accept reports without an authenticated user. Such reports keep only metrics declared
        /// <see cref="ClientMetricDefinition.AllowAnonymous"/> (connect problems before login) and are
        /// rate-limited per remote address. Default false.
        /// </summary>
        public bool AllowAnonymous { get; set; }

        /// <summary>Largest request body accepted. Default 64 KB.</summary>
        public int MaxBodyBytes { get; set; } = 64 * 1024;

        /// <summary>Series kept per report; the rest are dropped. Default 512.</summary>
        public int MaxSeriesPerReport { get; set; } = 512;

        /// <summary>Largest count one series may carry in one report; a larger one is dropped. Default 1,000,000.</summary>
        public long MaxCountPerSeries { get; set; } = 1_000_000;

        /// <summary>
        /// Distinct <c>client_version</c> values (<c>major.minor</c>) per host; later versions are
        /// exported as <c>other</c>. Default 8.
        /// </summary>
        public int MaxClientVersions { get; set; } = 8;

        /// <summary>Reports a player may burst (token bucket size). Default 3 — a flush on pause / quit still passes.</summary>
        public int ReportBurst { get; set; } = 3;

        /// <summary>One report token comes back per this period, per player. Default 30 s.</summary>
        public TimeSpan ReportReplenishPeriod { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Anonymous reports a remote address may burst. Default 20 (players behind one NAT share it).</summary>
        public int AnonymousBurst { get; set; } = 20;

        /// <summary>One anonymous report token per address comes back per this period. Default 1 s.</summary>
        public TimeSpan AnonymousReplenishPeriod { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Export to the <c>SharedMeta.ClientReported</c> meter (Prometheus / OTLP through the host's
        /// OpenTelemetry pipeline). Default true. Off when only custom <see cref="IClientMetricsSink"/>s are wanted.
        /// </summary>
        public bool UseMeterSink { get; set; } = true;

        /// <summary>A meter series not updated for this long is removed. Default 1 hour.</summary>
        public TimeSpan SeriesTtl { get; set; } = TimeSpan.FromHours(1);

        /// <summary>Accept a game metric. Declare it in code the client shares, and record it there with the same definition.</summary>
        public ClientMetricsOptions Allow(ClientMetricDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            _custom.Add(definition);
            return this;
        }

        /// <summary>Built-in definitions followed by the allowed game metrics.</summary>
        public IReadOnlyList<ClientMetricDefinition> Definitions
        {
            get
            {
                var all = new List<ClientMetricDefinition>(SharedMetaClientMetricDefinitions.All);
                all.AddRange(_custom);
                return all;
            }
        }
    }
}
