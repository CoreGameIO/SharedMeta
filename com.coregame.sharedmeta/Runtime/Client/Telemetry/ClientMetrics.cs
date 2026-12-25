using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Auth;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client.Telemetry
{
    /// <summary>
    /// Client metrics of one <see cref="MetaClient"/>, reported to the server's client-metrics
    /// endpoint (<see cref="MetaClient.Metrics"/>; exists when <c>Telemetry.Reporting</c> is set).
    /// The framework records call round trips, connects, connection transitions, call errors and
    /// desyncs; record game metrics through <see cref="Histogram"/> / <see cref="Counter"/> with a
    /// <see cref="ClientMetricDefinition"/> the server also registers.
    /// <para>
    /// Values accumulate for the life of the client and each report carries the difference from the
    /// last one the server accepted, so a failed upload loses nothing: the next report includes it.
    /// </para>
    /// </summary>
    public sealed class ClientMetrics : IMetaClientCallObserver, IDisposable
    {
        private readonly ClientMetricsReportingOptions _options;
        private readonly IClientMetricsUploader _uploader;
        private readonly IMetaSerializer _serializer;
        private readonly IAccessTokenSource? _tokenSource;
        private readonly Func<long> _utcTicks;
        private readonly Func<string?> _clientVersion;
        private readonly ConcurrentDictionary<ClientMetricDefinition, HistogramMetric> _histograms = new();
        private readonly ConcurrentDictionary<ClientMetricDefinition, CounterMetric> _counters = new();
        private readonly SemaphoreSlim _flushGate = new SemaphoreSlim(1, 1);
        private readonly Timer? _timer;
        private readonly object _connectionLock = new object();

        private long _windowStartUtcTicks;
        private long _windowStartTimestamp;
        private long _lastAttemptTimestamp;
        private readonly ConnectionTransitions _connection = new ConnectionTransitions();
        private long _reconnectStartTimestamp;
        private int _disposed;

        internal ClientMetrics(
            ClientMetricsReportingOptions options,
            IClientMetricsUploader uploader,
            IMetaSerializer serializer,
            IAccessTokenSource? tokenSource,
            Func<string?> clientVersion,
            Func<long>? utcTicks = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _uploader = uploader ?? throw new ArgumentNullException(nameof(uploader));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _tokenSource = tokenSource;
            _clientVersion = clientVersion ?? throw new ArgumentNullException(nameof(clientVersion));
            _utcTicks = utcTicks ?? (() => DateTime.UtcNow.Ticks);
            _windowStartUtcTicks = _utcTicks();
            _windowStartTimestamp = _lastAttemptTimestamp = Stopwatch.GetTimestamp();
            _callDuration = Histogram(SharedMetaClientMetricDefinitions.CallDuration);
            _signals = Counter(SharedMetaClientMetricDefinitions.SignalCount);
            _callErrors = Counter(SharedMetaClientMetricDefinitions.CallErrors);
            _connectDuration = Histogram(SharedMetaClientMetricDefinitions.ConnectDuration);
            _transitions = Counter(SharedMetaClientMetricDefinitions.ConnectionTransition);
            _desyncs = Counter(SharedMetaClientMetricDefinitions.Desync);
            _broadcastQueueDelay = Histogram(SharedMetaClientMetricDefinitions.BroadcastQueueDelay);
            if (options.AutoFlush && options.Interval > TimeSpan.Zero)
                _timer = new Timer(_ => Tick(), null, options.Interval, options.Interval);
        }

        private readonly ClientHistogram _callDuration;
        private readonly ClientCounter _signals;
        private readonly ClientCounter _callErrors;
        private readonly ClientHistogram _connectDuration;
        private readonly ClientCounter _transitions;
        private readonly ClientCounter _desyncs;
        private readonly ClientHistogram _broadcastQueueDelay;

        /// <summary>Recording handle of a histogram metric.</summary>
        public ClientHistogram Histogram(ClientMetricDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            if (definition.Kind != ClientMetricKind.Histogram)
                throw new ArgumentException($"Client metric '{definition.Name}' is not a histogram.", nameof(definition));
            return _histograms.GetOrAdd(definition, d => new HistogramMetric(d)).Handle;
        }

        /// <summary>Recording handle of a counter metric.</summary>
        public ClientCounter Counter(ClientMetricDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            if (definition.Kind != ClientMetricKind.Counter)
                throw new ArgumentException($"Client metric '{definition.Name}' is not a counter.", nameof(definition));
            return _counters.GetOrAdd(definition, d => new CounterMetric(d)).Handle;
        }

        // ── Framework recording sites ────────────────────────────────────────────

        void IMetaClientCallObserver.OnCallCompleted(in MetaCallInfo call)
        {
            if (call.Op == MetaCallOps.Signal)
            {
                _signals.Add(1, call.Service, call.Method);
                return;
            }
            string op = call.Op == MetaCallOps.Query ? SharedMetaClientMetricDefinitions.OpQuery : SharedMetaClientMetricDefinitions.OpRpc;
            _callDuration.Record(call.DurationMs, op, call.Service, call.Method, call.Result);
            if (call.ErrorKind != null)
                _callErrors.Add(1, op, call.ErrorKind);
        }

        /// <summary>Cold connect (transport + session handshake) finished.</summary>
        internal void OnColdConnect(bool success, double durationMs)
        {
            _connectDuration.Record(durationMs,
                SharedMetaClientMetricDefinitions.ConnectCold,
                success ? SharedMetaClientMetricDefinitions.ConnectSuccess : SharedMetaClientMetricDefinitions.ConnectFailed);
            lock (_connectionLock)
            {
                // A cold connect starts over: a recovery that never finished is not timed.
                _reconnectStartTimestamp = 0;
                Transition("connecting");
                Transition(success ? "connected" : "failed");
            }
        }

        /// <summary>Dispatcher status change (background reconnect, restart, loss).</summary>
        internal void OnConnectionStatus(ConnectionStatus status)
        {
            string state = ConnectionTransitions.NameOf(status);
            lock (_connectionLock)
            {
                // Recovery runs from the first Reconnecting to Connected or Failed, whatever comes
                // between: a Restart passes through Disconnected, and a transport that gives up
                // reports Disconnected before Failed.
                if (state == "reconnecting" && _reconnectStartTimestamp == 0)
                    _reconnectStartTimestamp = Stopwatch.GetTimestamp();
                else if ((state == "connected" || state == "failed") && _reconnectStartTimestamp != 0)
                {
                    _connectDuration.Record(ElapsedMs(_reconnectStartTimestamp),
                        SharedMetaClientMetricDefinitions.ConnectReconnect,
                        state == "connected" ? SharedMetaClientMetricDefinitions.ConnectSuccess : SharedMetaClientMetricDefinitions.ConnectFailed);
                    _reconnectStartTimestamp = 0;
                }
                Transition(state);
            }
        }

        internal void OnDesync(string kind) => _desyncs.Add(1, kind);

        internal void OnBroadcastQueueDelay(double ms) => _broadcastQueueDelay.Record(ms);

        private void Transition(string to)
        {
            if (_connection.MoveTo(to, out var from))
                _transitions.Add(1, from, to);
        }

        // ── Reporting ────────────────────────────────────────────────────────────

        /// <summary>
        /// Sends a report once the reporting interval has passed since the last attempt. Cheap when
        /// it has not; call it from the game loop when <c>AutoFlush</c> is off.
        /// </summary>
        public void Tick()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            long last = Interlocked.Read(ref _lastAttemptTimestamp);
            if (ElapsedMs(last) < _options.Interval.TotalMilliseconds) return;
            _ = FlushAsync();
        }

        /// <summary>
        /// Sends what has accumulated now — call on pause / quit. True when the server accepted the
        /// report or there was nothing to send; false when it could not be delivered (kept for the
        /// next attempt, up to <c>MaxUnsentAge</c>) or another flush was already running.
        /// </summary>
        public async Task<bool> FlushAsync(CancellationToken cancellation = default)
        {
            if (!await _flushGate.WaitAsync(0).ConfigureAwait(false)) return false;
            try
            {
                Interlocked.Exchange(ref _lastAttemptTimestamp, Stopwatch.GetTimestamp());
                var report = BuildReport();
                if (report == null)
                {
                    Commit();
                    return true;
                }

                var body = _serializer.PackForExternalUsage(report);
                int status;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    timeout.CancelAfter(_options.UploadTimeout);
                    string? token = null;
                    if (_tokenSource != null)
                    {
                        try { token = await _tokenSource.GetTokenAsync(timeout.Token).ConfigureAwait(false); }
                        catch (Exception ex) { MetaLog.Debug("[ClientMetrics] No token for the report: " + ex.Message); }
                    }
                    status = await _uploader.UploadAsync(_options.Url, body, token, timeout.Token).ConfigureAwait(false);
                }

                if (status >= 200 && status < 300)
                {
                    Commit();
                    return true;
                }
                // A rejected report would be rejected again: drop it. 429 and 5xx are worth a retry,
                // and so is 401: the token may be refreshed, or the player not logged in yet.
                if (status >= 400 && status < 500 && status != 429 && status != 401)
                {
                    MetaLog.Warning($"[ClientMetrics] Report rejected with HTTP {status}; dropped.");
                    Commit();
                    return false;
                }
                MetaLog.Debug($"[ClientMetrics] Report not delivered (HTTP {status}); kept for the next attempt.");
                DropIfTooOld();
                return false;
            }
            catch (Exception ex)
            {
                MetaLog.Debug("[ClientMetrics] Report not delivered: " + ex.Message);
                DropIfTooOld();
                return false;
            }
            finally
            {
                _flushGate.Release();
            }
        }

        /// <summary>
        /// The report that would be sent now (difference from the last accepted one), or null when
        /// nothing changed. Does not advance the baseline.
        /// </summary>
        internal ClientMetricsReport? BuildReport()
        {
            List<ClientHistogramSeries>? histograms = null;
            List<ClientCounterSeries>? counters = null;
            foreach (var metric in _histograms.Values)
                metric.Snapshot(ref histograms);
            foreach (var metric in _counters.Values)
                metric.Snapshot(ref counters);
            if (histograms == null && counters == null) return null;
            return new ClientMetricsReport
            {
                ClientVersion = _clientVersion(),
                Platform = _options.Platform,
                WindowStartUtcTicks = Interlocked.Read(ref _windowStartUtcTicks),
                WindowMs = (int)Math.Min(int.MaxValue, ElapsedMs(Interlocked.Read(ref _windowStartTimestamp))),
                Histograms = histograms,
                Counters = counters,
            };
        }

        /// <summary>Makes the last <see cref="BuildReport"/> snapshot the baseline and starts a new window.</summary>
        private void Commit()
        {
            foreach (var metric in _histograms.Values) metric.Commit();
            foreach (var metric in _counters.Values) metric.Commit();
            Interlocked.Exchange(ref _windowStartUtcTicks, _utcTicks());
            Interlocked.Exchange(ref _windowStartTimestamp, Stopwatch.GetTimestamp());
        }

        private void DropIfTooOld()
        {
            if (ElapsedMs(Interlocked.Read(ref _windowStartTimestamp)) <= _options.MaxUnsentAge.TotalMilliseconds) return;
            MetaLog.Warning("[ClientMetrics] Undelivered metrics older than MaxUnsentAge dropped.");
            Commit();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer?.Dispose();
        }

        private static double ElapsedMs(long startTimestamp)
            => (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

        // ── Series storage ───────────────────────────────────────────────────────

        internal readonly struct SeriesKey : IEquatable<SeriesKey>
        {
            public readonly string? A, B, C, D;
            public SeriesKey(string? a, string? b, string? c, string? d) { A = a; B = b; C = c; D = d; }

            public bool Equals(SeriesKey other)
                => string.Equals(A, other.A, StringComparison.Ordinal) && string.Equals(B, other.B, StringComparison.Ordinal)
                   && string.Equals(C, other.C, StringComparison.Ordinal) && string.Equals(D, other.D, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is SeriesKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = A?.GetHashCode() ?? 0;
                    h = h * 31 + (B?.GetHashCode() ?? 0);
                    h = h * 31 + (C?.GetHashCode() ?? 0);
                    return h * 31 + (D?.GetHashCode() ?? 0);
                }
            }

            public string[] ToArray(int count)
            {
                var result = new string[count];
                if (count > 0) result[0] = A!;
                if (count > 1) result[1] = B!;
                if (count > 2) result[2] = C!;
                if (count > 3) result[3] = D!;
                return result;
            }
        }

        // Folds client tag values the way the server would, so a client cannot grow unbounded
        // series locally either.
        internal sealed class TagFolder
        {
            private readonly ClientMetricTag _tag;
            private readonly ConcurrentDictionary<string, byte>? _seen;

            public TagFolder(ClientMetricTag tag)
            {
                _tag = tag;
                if (tag.AllowedValues == null) _seen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            }

            public string Fold(string? value)
            {
                if (string.IsNullOrEmpty(value)) return MethodTagsUnknown;
                if (value!.Length > ClientMetricTag.MaxValueLength || ClientMetricTag.HasControlChars(value)) return ClientMetricTag.Other;
                if (_seen == null) return _tag.IsAllowed(value) ? value : ClientMetricTag.Other;
                if (_seen.ContainsKey(value)) return value;
                if (_seen.Count >= _tag.MaxValues) return ClientMetricTag.Other;
                _seen.TryAdd(value, 0);
                return value;
            }

            private const string MethodTagsUnknown = "_unknown";
        }

        internal abstract class MetricBase
        {
            protected readonly ClientMetricDefinition Definition;
            private readonly TagFolder[] _folders;
            private int _warnedArity;

            protected MetricBase(ClientMetricDefinition definition)
            {
                Definition = definition;
                _folders = new TagFolder[definition.Tags.Count];
                for (int i = 0; i < _folders.Length; i++) _folders[i] = new TagFolder(definition.Tags[i]);
            }

            protected bool TryKey(int given, string? a, string? b, string? c, string? d, out SeriesKey key)
            {
                if (given != _folders.Length)
                {
                    if (Interlocked.Exchange(ref _warnedArity, 1) == 0)
                        MetaLog.Warning($"[ClientMetrics] '{Definition.Name}' takes {_folders.Length} tag value(s), got {given}; dropped.");
                    key = default;
                    return false;
                }
                key = new SeriesKey(
                    given > 0 ? _folders[0].Fold(a) : null,
                    given > 1 ? _folders[1].Fold(b) : null,
                    given > 2 ? _folders[2].Fold(c) : null,
                    given > 3 ? _folders[3].Fold(d) : null);
                return true;
            }

            protected int TagCount => _folders.Length;
        }

        internal sealed class HistogramMetric : MetricBase
        {
            private readonly ConcurrentDictionary<SeriesKey, Cell> _cells = new();
            private readonly double[] _bounds;
            public readonly ClientHistogram Handle;

            public HistogramMetric(ClientMetricDefinition definition) : base(definition)
            {
                _bounds = definition.Bounds!;
                Handle = new ClientHistogram(this);
            }

            public void Record(double value, int given, string? a, string? b, string? c, string? d)
            {
                // Negative samples are dropped like negative counter deltas: the sum is exported as a monotonic counter.
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return;
                if (!TryKey(given, a, b, c, d, out var key)) return;
                // TryGetValue first: the GetOrAdd factory captures this and would allocate per record.
                if (!_cells.TryGetValue(key, out var cell))
                    cell = _cells.GetOrAdd(key, new Cell(key, _bounds.Length + 1));
                Interlocked.Increment(ref cell.Counts[ClientMetricBuckets.BucketIndex(_bounds, value)]);
                double current = Volatile.Read(ref cell.Sum);
                while (true)
                {
                    double seen = Interlocked.CompareExchange(ref cell.Sum, current + value, current);
                    if (seen.Equals(current)) break;
                    current = seen;
                }
            }

            public void Snapshot(ref List<ClientHistogramSeries>? into)
            {
                foreach (var cell in _cells.Values)
                {
                    int nonZero = 0;
                    for (int i = 0; i < cell.Counts.Length; i++)
                    {
                        cell.Pending[i] = Interlocked.Read(ref cell.Counts[i]);
                        if (cell.Pending[i] != cell.Sent[i]) nonZero++;
                    }
                    cell.PendingSum = Interlocked.CompareExchange(ref cell.Sum, 0, 0);
                    cell.HasPending = true;
                    if (nonZero == 0) continue;

                    var indexes = new ushort[nonZero];
                    var counts = new long[nonZero];
                    for (int i = 0, j = 0; i < cell.Counts.Length; i++)
                    {
                        long delta = cell.Pending[i] - cell.Sent[i];
                        if (delta == 0) continue;
                        indexes[j] = (ushort)i;
                        counts[j++] = delta;
                    }
                    (into ??= new List<ClientHistogramSeries>()).Add(new ClientHistogramSeries
                    {
                        Name = Definition.Name,
                        TagValues = cell.Key.ToArray(TagCount),
                        BoundsHash = Definition.BoundsHash,
                        BucketIndexes = indexes,
                        BucketCounts = counts,
                        Sum = cell.PendingSum - cell.SentSum,
                    });
                }
            }

            public void Commit()
            {
                foreach (var cell in _cells.Values)
                {
                    if (!cell.HasPending) continue;
                    Array.Copy(cell.Pending, cell.Sent, cell.Sent.Length);
                    cell.SentSum = cell.PendingSum;
                    cell.HasPending = false;
                }
            }

            internal sealed class Cell
            {
                public readonly SeriesKey Key;
                public readonly long[] Counts;
                public double Sum;
                // Reporter-only state, touched under the flush gate.
                public readonly long[] Sent;
                public readonly long[] Pending;
                public double SentSum, PendingSum;
                public bool HasPending;

                public Cell(SeriesKey key, int buckets)
                {
                    Key = key;
                    Counts = new long[buckets];
                    Sent = new long[buckets];
                    Pending = new long[buckets];
                }
            }
        }

        internal sealed class CounterMetric : MetricBase
        {
            private readonly ConcurrentDictionary<SeriesKey, Cell> _cells = new();
            public readonly ClientCounter Handle;

            public CounterMetric(ClientMetricDefinition definition) : base(definition) => Handle = new ClientCounter(this);

            public void Add(long delta, int given, string? a, string? b, string? c, string? d)
            {
                if (delta <= 0) return;
                if (!TryKey(given, a, b, c, d, out var key)) return;
                if (!_cells.TryGetValue(key, out var cell))
                    cell = _cells.GetOrAdd(key, new Cell(key));
                Interlocked.Add(ref cell.Value, delta);
            }

            public void Snapshot(ref List<ClientCounterSeries>? into)
            {
                foreach (var cell in _cells.Values)
                {
                    cell.Pending = Interlocked.Read(ref cell.Value);
                    cell.HasPending = true;
                    long delta = cell.Pending - cell.Sent;
                    if (delta == 0) continue;
                    (into ??= new List<ClientCounterSeries>()).Add(new ClientCounterSeries
                    {
                        Name = Definition.Name,
                        TagValues = cell.Key.ToArray(TagCount),
                        Value = delta,
                    });
                }
            }

            public void Commit()
            {
                foreach (var cell in _cells.Values)
                {
                    if (!cell.HasPending) continue;
                    cell.Sent = cell.Pending;
                    cell.HasPending = false;
                }
            }

            internal sealed class Cell
            {
                public readonly SeriesKey Key;
                public long Value;
                public long Sent, Pending;
                public bool HasPending;
                public Cell(SeriesKey key) => Key = key;
            }
        }
    }

    /// <summary>Records into one histogram metric. Tag values follow the definition's tag order.</summary>
    public sealed class ClientHistogram
    {
        private readonly ClientMetrics.HistogramMetric _metric;
        internal ClientHistogram(ClientMetrics.HistogramMetric metric) => _metric = metric;

        public void Record(double value) => _metric.Record(value, 0, null, null, null, null);
        public void Record(double value, string? tag0) => _metric.Record(value, 1, tag0, null, null, null);
        public void Record(double value, string? tag0, string? tag1) => _metric.Record(value, 2, tag0, tag1, null, null);
        public void Record(double value, string? tag0, string? tag1, string? tag2) => _metric.Record(value, 3, tag0, tag1, tag2, null);
        public void Record(double value, string? tag0, string? tag1, string? tag2, string? tag3) => _metric.Record(value, 4, tag0, tag1, tag2, tag3);
    }

    /// <summary>Adds to one counter metric. Tag values follow the definition's tag order.</summary>
    public sealed class ClientCounter
    {
        private readonly ClientMetrics.CounterMetric _metric;
        internal ClientCounter(ClientMetrics.CounterMetric metric) => _metric = metric;

        public void Add(long delta) => _metric.Add(delta, 0, null, null, null, null);
        public void Add(long delta, string? tag0) => _metric.Add(delta, 1, tag0, null, null, null);
        public void Add(long delta, string? tag0, string? tag1) => _metric.Add(delta, 2, tag0, tag1, null, null);
        public void Add(long delta, string? tag0, string? tag1, string? tag2) => _metric.Add(delta, 3, tag0, tag1, tag2, null);
        public void Add(long delta, string? tag0, string? tag1, string? tag2, string? tag3) => _metric.Add(delta, 4, tag0, tag1, tag2, tag3);
    }

    /// <summary>The connection state of one client, as metrics name it.</summary>
    internal sealed class ConnectionTransitions
    {
        private string _state = "disconnected";

        public static string NameOf(ConnectionStatus status) => status switch
        {
            ConnectionStatus.Connected => "connected",
            ConnectionStatus.Reconnecting => "reconnecting",
            ConnectionStatus.Reconnected => "reconnected",
            ConnectionStatus.Disconnected => "disconnected",
            ConnectionStatus.WaitingForNetwork => "waiting_for_network",
            _ => "failed",
        };

        /// <summary>False when the state is already <paramref name="to"/>: nothing to count.</summary>
        public bool MoveTo(string to, out string from)
        {
            from = System.Threading.Interlocked.Exchange(ref _state, to);
            return from != to;
        }
    }

    /// <summary>Hands every finished call to two observers; one failing does not stop the other.</summary>
    internal sealed class CompositeCallObserver : IMetaClientCallObserver
    {
        private readonly IMetaClientCallObserver _first;
        private readonly IMetaClientCallObserver _second;

        public CompositeCallObserver(IMetaClientCallObserver first, IMetaClientCallObserver second)
        {
            _first = first;
            _second = second;
        }

        public void OnCallCompleted(in MetaCallInfo call)
        {
            try { _first.OnCallCompleted(call); }
            catch (Exception ex) { MetaLog.Warning($"[Telemetry] Call observer failed: {ex.Message}"); }
            _second.OnCallCompleted(call);
        }
    }
}
