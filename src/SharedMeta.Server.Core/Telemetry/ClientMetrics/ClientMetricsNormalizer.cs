using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Telemetry
{
    /// <summary>
    /// Turns a client's report into a <see cref="ClientMetricsBatch"/> whose labels the server
    /// controls: undeclared metrics, wrong bounds and malformed series are dropped; tag values
    /// outside their declared set or past their cap are folded; <c>service</c> / <c>method</c> of a
    /// per-method metric go through the server's own method table, so a client string never
    /// becomes a label. Caps are per host and shared by all reports.
    /// </summary>
    public sealed class ClientMetricsNormalizer
    {
        private readonly ClientMetricsOptions _options;
        private readonly SharedMetaTelemetry _telemetry;
        private readonly MetaServerSignature? _signature;
        private readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _versions = new(StringComparer.Ordinal);

        public ClientMetricsNormalizer(ClientMetricsOptions options, SharedMetaTelemetry? telemetry, MetaServerSignature? signature)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _telemetry = telemetry ?? SharedMetaTelemetry.Default;
            _signature = signature;
            foreach (var d in options.Definitions)
            {
                if (_byName.ContainsKey(d.Name))
                    throw new InvalidOperationException($"Client metric '{d.Name}' is declared twice.");
                _byName.Add(d.Name, new Entry(d));
            }
        }

        public ClientMetricsBatch Normalize(ClientMetricsReport report, string? playerId)
        {
            bool anonymous = playerId == null;
            int budget = _options.MaxSeriesPerReport;
            var table = _telemetry.GetTable(_signature);

            var histograms = new List<ClientHistogramPoint>();
            if (report.Histograms != null)
            {
                foreach (var s in report.Histograms)
                {
                    if (s == null) { Drop("malformed"); continue; }
                    if (budget <= 0) { Drop("too_many"); continue; }
                    var point = Histogram(s, anonymous, table);
                    if (point != null) { histograms.Add(point); budget--; }
                }
            }

            var counters = new List<ClientCounterPoint>();
            if (report.Counters != null)
            {
                foreach (var s in report.Counters)
                {
                    if (s == null) { Drop("malformed"); continue; }
                    if (budget <= 0) { Drop("too_many"); continue; }
                    var point = Counter(s, anonymous, table);
                    if (point != null) { counters.Add(point); budget--; }
                }
            }

            return new ClientMetricsBatch
            {
                PlayerId = playerId,
                Platform = ClientMetricLabels.NormalizePlatform(report.Platform),
                ClientVersion = Version(report.ClientVersion),
                WindowStartUtc = report.WindowStartUtcTicks > DateTime.MinValue.Ticks && report.WindowStartUtcTicks < DateTime.MaxValue.Ticks
                    ? new DateTime(report.WindowStartUtcTicks, DateTimeKind.Utc)
                    : default,
                WindowMs = Math.Max(0, report.WindowMs),
                Histograms = histograms,
                Counters = counters,
            };
        }

        private ClientHistogramPoint? Histogram(ClientHistogramSeries s, bool anonymous, MethodTelemetryTable table)
        {
            var entry = Find(s.Name, ClientMetricKind.Histogram, anonymous);
            if (entry == null) return null;
            var d = entry.Definition;
            if (s.BoundsHash != d.BoundsHash) { Drop("bounds"); return null; }
            var indexes = s.BucketIndexes;
            var counts = s.BucketCounts;
            var bounds = d.Bounds!;
            var dense = new long[bounds.Length + 1];
            if (indexes == null || counts == null || indexes.Length != counts.Length || indexes.Length > dense.Length)
            {
                Drop("malformed");
                return null;
            }

            long total = 0;
            for (int i = 0; i < indexes.Length; i++)
            {
                if (indexes[i] >= dense.Length || counts[i] < 0) { Drop("malformed"); return null; }
                // Checked before adding: a huge count would wrap total negative and pass the cap.
                if (counts[i] > _options.MaxCountPerSeries - total) { Drop("too_large"); return null; }
                dense[indexes[i]] += counts[i];
                total += counts[i];
            }
            if (total == 0) return null;
            if (!TrySum(s.Sum, bounds, dense, out double sum)) { Drop("sum"); return null; }
            if (!TryTags(entry, s.TagValues, table, out var tags, out var mode)) return null;

            return new ClientHistogramPoint { Definition = d, TagValues = tags, Mode = mode, BucketCounts = dense, Count = total, Sum = sum };
        }

        // Overflow-bucket samples are credited up to this multiple of the top bound.
        private const double OverflowSampleFactor = 1000;

        /// <summary>
        /// Checks the reported sum against the buckets it claims. <c>.sum</c> is exported as a
        /// monotonic counter shared by every client in the series, so one report with a negative sum
        /// would read as a counter reset for the whole fleet, and an absurd one would poison the mean
        /// until the series expires. Samples are non-negative and bucket <c>i</c> holds values in
        /// <c>(b[i-1], b[i]]</c>, so the sum has a lower bound (reject below it) and, for finite
        /// buckets, an upper one (clamp above it; overflow samples count up to
        /// <see cref="OverflowSampleFactor"/> × the top bound).
        /// </summary>
        internal static bool TrySum(double reported, double[] bounds, long[] dense, out double sum)
        {
            sum = 0;
            if (double.IsNaN(reported) || double.IsInfinity(reported)) return false;
            double lower = 0, upper = 0;
            for (int i = 0; i < dense.Length; i++)
            {
                if (dense[i] == 0) continue;
                if (i > 0) lower += dense[i] * bounds[i - 1];
                upper += dense[i] * (i < bounds.Length ? bounds[i] : bounds[bounds.Length - 1] * OverflowSampleFactor);
            }
            // The client sends a difference of two running double sums: allow its rounding error.
            double tolerance = 1e-9 * Math.Max(Math.Abs(reported), upper) + 1e-6;
            if (reported < lower - tolerance) return false;
            sum = Math.Min(reported, upper);
            return true;
        }

        private ClientCounterPoint? Counter(ClientCounterSeries s, bool anonymous, MethodTelemetryTable table)
        {
            var entry = Find(s.Name, ClientMetricKind.Counter, anonymous);
            if (entry == null) return null;
            if (s.Value < 0) { Drop("malformed"); return null; }
            if (s.Value > _options.MaxCountPerSeries) { Drop("too_large"); return null; }
            if (s.Value == 0) return null;
            if (!TryTags(entry, s.TagValues, table, out var tags, out var mode)) return null;
            return new ClientCounterPoint { Definition = entry.Definition, TagValues = tags, Mode = mode, Value = s.Value };
        }

        private Entry? Find(string? name, ClientMetricKind kind, bool anonymous)
        {
            if (name == null || !_byName.TryGetValue(name, out var entry)) { Drop("unknown_metric"); return null; }
            if (entry.Definition.Kind != kind) { Drop("kind"); return null; }
            if (anonymous && !entry.Definition.AllowAnonymous) { Drop("anonymous"); return null; }
            return entry;
        }

        private static bool TryTags(Entry entry, string[]? values, MethodTelemetryTable table, out string[] tags, out string? mode)
        {
            var d = entry.Definition;
            mode = null;
            tags = Array.Empty<string>();
            int n = d.Tags.Count;
            if ((values?.Length ?? 0) != n) { Drop("tags"); return false; }
            tags = new string[n];
            int si = d.PerMethod ? entry.ServiceIndex : -1, mi = d.PerMethod ? entry.MethodIndex : -1;
            for (int i = 0; i < n; i++)
            {
                // Service / method come from the method table below; folding them would only fill
                // the folder's cap with client strings.
                if (i == si || i == mi) continue;
                tags[i] = entry.Folders[i].Fold(values![i]);
            }

            if (d.PerMethod)
            {
                var method = table.Find(values![si], values[mi]);
                tags[si] = method.ServiceName;
                tags[mi] = (string)method.MethodTag.Value!;
                mode = method.Mode;
            }
            return true;
        }

        private string Version(string? raw)
        {
            var v = ClientMetricLabels.NormalizeVersion(raw);
            if (v == ClientMetricLabels.Unknown || _versions.ContainsKey(v)) return v;
            if (_versions.Count >= _options.MaxClientVersions) return ClientMetricLabels.Other;
            _versions.TryAdd(v, 0);
            return v;
        }

        private static void Drop(string reason)
            => SharedMetaMeters.ClientMetricsDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));

        private sealed class Entry
        {
            public Entry(ClientMetricDefinition definition)
            {
                Definition = definition;
                Folders = new ValueFolder[definition.Tags.Count];
                for (int i = 0; i < Folders.Length; i++) Folders[i] = new ValueFolder(definition.Tags[i]);
                ServiceIndex = definition.TagIndex("service");
                MethodIndex = definition.TagIndex("method");
            }

            public ClientMetricDefinition Definition { get; }
            public ValueFolder[] Folders { get; }
            public int ServiceIndex { get; }
            public int MethodIndex { get; }
        }

        private sealed class ValueFolder
        {
            private readonly ClientMetricTag _tag;
            private readonly ConcurrentDictionary<string, byte>? _seen;

            public ValueFolder(ClientMetricTag tag)
            {
                _tag = tag;
                if (tag.AllowedValues == null) _seen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            }

            public string Fold(string? value)
            {
                if (string.IsNullOrEmpty(value)) return MethodTags.Unknown;
                if (value.Length > ClientMetricTag.MaxValueLength || ClientMetricTag.HasControlChars(value)) return ClientMetricTag.Other;
                if (_seen == null) return _tag.IsAllowed(value) ? value : ClientMetricTag.Other;
                if (_seen.ContainsKey(value)) return value;
                if (_seen.Count >= _tag.MaxValues) return ClientMetricTag.Other;
                _seen.TryAdd(value, 0);
                return value;
            }
        }
    }
}
