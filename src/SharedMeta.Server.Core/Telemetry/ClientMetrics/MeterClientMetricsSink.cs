using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Threading;
using SharedMeta.Core.Diagnostics;

namespace SharedMeta.Server.Core.Telemetry
{
    /// <summary>
    /// Exports client-reported metrics on the <see cref="MeterName"/> meter, summed over all
    /// clients this host received from.
    /// <para>
    /// A histogram <c>X</c> becomes three observable counters: <c>X.bucket</c> with a cumulative
    /// <c>le</c> tag, <c>X.sum</c> and <c>X.count</c> — the shape of a Prometheus classic histogram,
    /// so <c>histogram_quantile(0.99, sum by (le) (rate(X_bucket_total[5m])))</c> works without an
    /// OpenTelemetry view. A counter <c>X</c> stays <c>X</c>. Each host exports its own totals; sum
    /// across hosts in the query.
    /// </para>
    /// <para>
    /// <c>sharedmeta.client.call.duration</c> is per method and carries no client tags; the
    /// derived <see cref="OpDurationName"/> splits the same samples by op, result, platform and
    /// client version instead, which keeps the method × platform × version product out of the
    /// exported series.
    /// </para>
    /// </summary>
    public sealed class MeterClientMetricsSink : IClientMetricsSink, IDisposable
    {
        public const string MeterName = "SharedMeta.ClientReported";
        public const string OpDurationName = "sharedmeta.client.op.duration";

        private static readonly long SweepIntervalMs = 60_000;

        private readonly Meter _meter;
        private readonly Dictionary<ClientMetricDefinition, Store> _stores = new();
        private readonly Store _opDuration;
        private readonly long _ttlMs;
        private long _lastSweep = Environment.TickCount64;

        public MeterClientMetricsSink(ClientMetricsOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            _ttlMs = (long)options.SeriesTtl.TotalMilliseconds;
            // Scope = this: each sink owns its meter, so a listener can tell two sinks in one process apart.
            _meter = new Meter(new MeterOptions(MeterName) { Version = SharedMetaMeters.MeterVersion, Scope = this });
            foreach (var d in options.Definitions)
            {
                var keys = new List<string>();
                foreach (var t in d.Tags) keys.Add(t.Key);
                if (d.PerMethod) keys.Add("mode");
                if (d.SegmentByClient) { keys.Add("platform"); keys.Add("client_version"); }
                var store = new Store(d.Name, keys.ToArray(), d.Bounds);
                store.CreateInstruments(_meter, d.Unit, d.Description);
                _stores.Add(d, store);
            }
            _opDuration = new Store(OpDurationName, new[] { "op", "result", "platform", "client_version" }, ClientMetricBuckets.LatencyMs);
            _opDuration.CreateInstruments(_meter, "ms", "RPC / Query round trip observed on clients, by op, result, platform and client version");
        }

        public void Write(ClientMetricsBatch batch)
        {
            long now = Environment.TickCount64;
            foreach (var p in batch.Histograms)
            {
                if (!_stores.TryGetValue(p.Definition, out var store)) continue;
                store.Add(Values(p.Definition, p.TagValues, p.Mode, batch), p.BucketCounts, p.Sum, p.Count, now);
                if (ReferenceEquals(p.Definition, SharedMetaClientMetricDefinitions.CallDuration))
                {
                    var op = new[] { p.TagValues[0], p.TagValues[3], batch.Platform, batch.ClientVersion };
                    _opDuration.Add(op, p.BucketCounts, p.Sum, p.Count, now);
                }
            }
            foreach (var p in batch.Counters)
            {
                if (!_stores.TryGetValue(p.Definition, out var store)) continue;
                store.Add(Values(p.Definition, p.TagValues, p.Mode, batch), null, 0, p.Value, now);
            }

            long last = Interlocked.Read(ref _lastSweep);
            if (now - last > SweepIntervalMs && Interlocked.CompareExchange(ref _lastSweep, now, last) == last)
            {
                foreach (var store in _stores.Values) store.Evict(now - _ttlMs);
                _opDuration.Evict(now - _ttlMs);
            }
        }

        private static string[] Values(ClientMetricDefinition d, string[] tags, string? mode, ClientMetricsBatch batch)
        {
            int n = tags.Length + (d.PerMethod ? 1 : 0) + (d.SegmentByClient ? 2 : 0);
            var values = new string[n];
            Array.Copy(tags, values, tags.Length);
            int i = tags.Length;
            if (d.PerMethod) values[i++] = mode ?? MethodTags.Unknown;
            if (d.SegmentByClient)
            {
                values[i++] = batch.Platform;
                values[i] = batch.ClientVersion;
            }
            return values;
        }

        public void Dispose() => _meter.Dispose();

        private sealed class Store
        {
            private readonly string _name;
            private readonly string[] _keys;
            private readonly double[]? _bounds;
            private readonly string[]? _le;
            private readonly ConcurrentDictionary<string, Series> _series = new(StringComparer.Ordinal);

            public Store(string name, string[] keys, double[]? bounds)
            {
                _name = name;
                _keys = keys;
                _bounds = bounds;
                if (bounds != null)
                {
                    _le = new string[bounds.Length + 1];
                    for (int i = 0; i < bounds.Length; i++) _le[i] = bounds[i].ToString(CultureInfo.InvariantCulture);
                    _le[bounds.Length] = "+Inf";
                }
            }

            public void CreateInstruments(Meter meter, string? unit, string? description)
            {
                if (_bounds == null)
                {
                    meter.CreateObservableCounter(_name, ObserveCount, unit, description);
                    return;
                }
                meter.CreateObservableCounter(_name + ".bucket", ObserveBuckets, null, description + " (cumulative buckets, le)");
                meter.CreateObservableCounter(_name + ".sum", ObserveSum, unit, description + " (sum)");
                meter.CreateObservableCounter(_name + ".count", ObserveCount, null, description + " (count)");
            }

            public void Add(string[] values, long[]? buckets, double sum, long count, long now)
            {
                var key = string.Join("\u001f", values);
                while (true)
                {
                    if (!_series.TryGetValue(key, out var s))
                        s = _series.GetOrAdd(key, new Series(_keys, values, _le, now));
                    lock (s)
                    {
                        // Evicted between the lookup and the lock: this series is no longer exported.
                        if (s.Evicted) continue;
                        if (buckets != null)
                            for (int i = 0; i < buckets.Length && i < s.Buckets.Length; i++) s.Buckets[i] += buckets[i];
                        s.Sum += sum;
                        s.Count += count;
                        s.LastUpdate = now;
                        return;
                    }
                }
            }

            public void Evict(long olderThan)
            {
                foreach (var kv in _series)
                {
                    var s = kv.Value;
                    lock (s)
                    {
                        if (s.LastUpdate >= olderThan) continue;
                        s.Evicted = true;
                        _series.TryRemove(kv.Key, out _);
                    }
                }
            }

            private IEnumerable<Measurement<long>> ObserveBuckets()
            {
                var result = new List<Measurement<long>>();
                foreach (var s in _series.Values)
                {
                    lock (s)
                    {
                        long cumulative = 0;
                        for (int i = 0; i < s.Buckets.Length; i++)
                        {
                            cumulative += s.Buckets[i];
                            result.Add(new Measurement<long>(cumulative, s.BucketTags![i]));
                        }
                    }
                }
                return result;
            }

            private IEnumerable<Measurement<double>> ObserveSum()
            {
                var result = new List<Measurement<double>>();
                foreach (var s in _series.Values)
                    lock (s) result.Add(new Measurement<double>(s.Sum, s.Tags));
                return result;
            }

            private IEnumerable<Measurement<long>> ObserveCount()
            {
                var result = new List<Measurement<long>>();
                foreach (var s in _series.Values)
                    lock (s) result.Add(new Measurement<long>(s.Count, s.Tags));
                return result;
            }
        }

        private sealed class Series
        {
            public readonly KeyValuePair<string, object?>[] Tags;
            public readonly KeyValuePair<string, object?>[][]? BucketTags;
            public readonly long[] Buckets;
            public double Sum;
            public long Count;
            public long LastUpdate;
            public bool Evicted;

            public Series(string[] keys, string[] values, string[]? le, long now)
            {
                LastUpdate = now;
                Tags = new KeyValuePair<string, object?>[keys.Length];
                for (int i = 0; i < keys.Length; i++) Tags[i] = new KeyValuePair<string, object?>(keys[i], values[i]);
                Buckets = new long[le?.Length ?? 0];
                if (le != null)
                {
                    BucketTags = new KeyValuePair<string, object?>[le.Length][];
                    for (int b = 0; b < le.Length; b++)
                    {
                        var tags = new KeyValuePair<string, object?>[keys.Length + 1];
                        Array.Copy(Tags, tags, keys.Length);
                        tags[keys.Length] = new KeyValuePair<string, object?>("le", le[b]);
                        BucketTags[b] = tags;
                    }
                }
            }
        }
    }
}
