using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Config;

namespace SharedMeta.Orleans.Config
{
    /// <summary>
    /// Server-side <see cref="IMetaConfigProvider{TConfig}"/> backed by
    /// <see cref="IConfigRegistry"/> with an in-memory cache and live invalidation. One
    /// instance per silo per config type — register as a DI singleton.
    ///
    /// <para><b>Lifecycle.</b> Construction is cheap (no I/O). Call <see cref="InitializeAsync"/>
    /// before serving traffic — it subscribes to the per-type
    /// <see cref="IConfigDirectoryGrain"/> as a <see cref="IConfigUpdateObserver"/>, seeds
    /// the known-versions list from the directory's snapshot, and unmarks the "not yet
    /// initialized" guard. <see cref="DisposeAsync"/> unsubscribes — call it on silo shutdown
    /// so the directory grain stops calling this silo at once, not when the subscription
    /// runs out.</para>
    ///
    /// <para><b>Concurrency model.</b> Read-heavy workload — every entity activation calls
    /// <see cref="GetConfigAsync"/> / <see cref="ResolveForClient"/> once or more per call.
    /// Writes are rare (publish/unpublish events arrive from the directory grain at
    /// human-administered cadence). Reads take no lock: the cache is a
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/> and the known versions are an immutable set
    /// that is replaced as a whole. What a publish, an unpublish and a first read write is changed
    /// together under one lock, never held across an <c>await</c>, so that a slow read cannot bring
    /// back what a later notice has replaced.</para>
    ///
    /// <para><b>Multi-silo.</b> Every silo in the cluster runs its own provider per
    /// <typeparamref name="TConfig"/> and registers as a separate observer. The directory
    /// grain fans out to all of them on publish/unpublish. Orleans observer references are
    /// in-memory only on the directory grain, so the subscription is repeated every
    /// <see cref="RenewInterval"/>. Observer callbacks are at-most-once (best effort). A lost
    /// notice about a new or a withdrawn version is made up for by the next renewal. A lost
    /// notice about a republish is not: this silo goes on serving the bytes it has cached for
    /// that version until the version is published again. Publish a changed config as a new
    /// version.</para>
    ///
    /// <para><b>0.21.0:</b> The pre-0.21.0 <c>CurrentVersion</c> property and
    /// <c>SetCurrentVersion</c> mutator have been removed. The framework no longer reads a
    /// "default" version from the provider — every call resolves the version explicitly from
    /// the caller's client app version (real or substituted via
    /// <see cref="IConfigVersionResolver.CurrentClientVersion"/> for server-internal callers).
    /// The provider's job is now strictly to materialize bytes for a specific requested
    /// version.</para>
    /// </summary>
    public class BroadcastingConfigProvider<TConfig> : IMetaConfigProvider<TConfig>, IConfigUpdateObserver, IAsyncDisposable
        where TConfig : class
    {
        private readonly IConfigRegistry _registry;
        private readonly IMetaSerializer _serializer;
        private readonly IGrainFactory _grains;
        private readonly ILogger _logger;
        private readonly MetaConfigVersionResolver? _clientResolver;

        // Replaced and read without the lock, changed only under it.
        private readonly ConcurrentDictionary<MetaConfigVersion, TConfig> _cache = new();
        private ImmutableSortedSet<MetaConfigVersion> _knownVersions =
            ImmutableSortedSet<MetaConfigVersion>.Empty.WithComparer(MetaConfigVersionComparer.Instance);

        private readonly object _writeLock = new();

        // 0 = not initialized, 1 = initialized. CAS via Interlocked.CompareExchange in
        // InitializeAsync — preserves idempotency without taking a lock.
        private int _initialized;

        private IConfigUpdateObserver? _observerReference;

        // Bumped on every publish / unpublish. Entity grains hold their own materialized-config
        // caches for the lifetime of an activation and cannot be reached from here, so they poll
        // this instead: dropping the entry below is necessary but was never sufficient, because a
        // grain that already cached the instance never called back in to notice.
        private int _publishGeneration;

        // The latest notice about each version. What was asked for before it came must not be written after.
        private long _refreshSeq;
        private readonly Dictionary<MetaConfigVersion, long> _latestRefresh = new();

        // Published versions whose bytes this silo cannot turn into the config. Kept out of the known
        // set, so "latest patch" passes over them, and remembered, so the renewal does not take them
        // for new ones every minute.
        private readonly HashSet<MetaConfigVersion> _unreadable = new();

        /// <inheritdoc />
        public int PublishGeneration => Volatile.Read(ref _publishGeneration);

        public BroadcastingConfigProvider(
            IConfigRegistry registry,
            IMetaSerializer serializer,
            IGrainFactory grains,
            ILogger<BroadcastingConfigProvider<TConfig>>? logger = null,
            MetaConfigVersionResolver? clientResolver = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _grains = grains ?? throw new ArgumentNullException(nameof(grains));
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            // Pull [MetaConfigVersion] rules off the config class once at construction so
            // ResolveForClient / ResolveLatestMatching don't re-reflect on every call.
            _clientResolver = clientResolver ?? MetaConfigVersionResolver.ForType(typeof(TConfig));
        }

        /// <summary>
        /// Subscribe to the per-type directory grain and seed the known-versions list.
        /// Idempotent — calling twice is a no-op for the second call.
        /// </summary>
        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0) return;
            try
            {
                _observerReference ??= _grains.CreateObjectReference<IConfigUpdateObserver>(this);
                var snapshot = await Directory.SubscribeAsync(_observerReference);

                lock (_writeLock)
                {
                    foreach (var v in snapshot)
                        // A notice about it came after the list was made, or a first read has failed.
                        if (!_latestRefresh.ContainsKey(v) && !_unreadable.Contains(v)) AddKnownLocked(v);
                }

                _logger.LogInformation(
                    "[BroadcastingConfigProvider:{Type}] initialized with {Count} known version(s)",
                    typeof(TConfig).Name, snapshot.Length);
            }
            catch
            {
                // A transient failure at startup must leave the provider initializable again.
                Volatile.Write(ref _initialized, 0);
                throw;
            }

            _renewTimer ??= new Timer(_ => _ = RenewSubscriptionAsync(), null, RenewInterval, RenewInterval);
        }

        /// <summary>How often the subscription to the directory grain is re-confirmed.</summary>
        public static readonly TimeSpan RenewInterval = TimeSpan.FromMinutes(1);

        private Timer? _renewTimer;
        private int _renewing;

        private IConfigDirectoryGrain Directory => _grains.GetGrain<IConfigDirectoryGrain>(typeof(TConfig).FullName!);

        /// <summary>
        /// The directory grain keeps observers in memory only: reads are served from this silo's
        /// cache, so the grain idles, deactivates and forgets every subscriber — after which no
        /// publish reaches this silo. Re-subscribing (idempotent) brings it back; diffing the
        /// version list catches publishes and unpublishes missed in between. A republish of an
        /// existing version during the gap is not visible in the list: the old bytes stay cached
        /// until that version is published again.
        /// </summary>
        internal async Task RenewSubscriptionAsync()
        {
            if (_observerReference == null || Interlocked.Exchange(ref _renewing, 1) == 1) return;
            try
            {
                long asked;
                lock (_writeLock) asked = _refreshSeq;
                var snapshot = await Directory.SubscribeAsync(_observerReference);
                // A notice that came meanwhile may be newer than the list.
                bool Heard(MetaConfigVersion v) => _latestRefresh.GetValueOrDefault(v) > asked;
                List<MetaConfigVersion> published;
                lock (_writeLock)
                {
                    bool Have(MetaConfigVersion v) => _knownVersions.Contains(v) || _unreadable.Contains(v);
                    published = snapshot.Where(v => !Have(v) && !Heard(v)).ToList();
                }
                foreach (var v in published) await RefreshAsync(v, asked);
                // Last, so that a replacement is there before the version it replaces goes. Compared only
                // now: the reads above took time, and notices went on arriving.
                lock (_writeLock)
                {
                    foreach (var v in _knownVersions.Concat(_unreadable).Where(v => !snapshot.Contains(v) && !Heard(v)).ToList())
                        WithdrawLocked(v);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[BroadcastingConfigProvider:{Type}] subscription renewal failed — retrying next interval", typeof(TConfig).Name);
            }
            finally
            {
                Volatile.Write(ref _renewing, 0);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _renewTimer?.Dispose();
            _renewTimer = null;
            if (_observerReference == null) return;
            try
            {
                await Directory.UnsubscribeAsync(_observerReference);
            }
            catch (Exception ex)
            {
                // Cluster might already be tearing down. The subscription runs out by itself.
                _logger.LogDebug(ex, "[BroadcastingConfigProvider:{Type}] unsubscribe failed on dispose", typeof(TConfig).Name);
            }
            try { _grains.DeleteObjectReference<IConfigUpdateObserver>(_observerReference); }
            catch { /* runtime already gone */ }
            _observerReference = null;
        }

        // ── IConfigUpdateObserver ──────────────────────────────────────────────────────

        public Task OnConfigPublished(MetaConfigVersion version) => RefreshAsync(version, unlessHeardAfter: null);

        private async Task RefreshAsync(MetaConfigVersion version, long? unlessHeardAfter)
        {
            // Swap the fresh instance in BEFORE the version becomes resolvable and grains are told
            // to drop their caches. Dropping the entry instead left a hole that the sync GetConfig
            // cannot fill: every entity resolving to this version failed each call until something
            // on the silo happened to await GetConfigAsync for it. Safe to await here — the callback
            // is [OneWay], so the directory grain's fan-out never waits on this fetch.
            long seq;
            lock (_writeLock)
            {
                if (_latestRefresh.GetValueOrDefault(version) > unlessHeardAfter) return;
                seq = _latestRefresh[version] = ++_refreshSeq;
            }
            byte[]? bytes = null;
            bool fetched = false;
            try
            {
                bytes = await _registry.GetAsync(typeof(TConfig), version);
                fetched = true;
            }
            catch (Exception ex)
            {
                // Fall back to invalidation: the async paths refetch on miss.
                _logger.LogWarning(ex,
                    "[BroadcastingConfigProvider:{Type}] refresh of v{Version} on publish failed — entry invalidated",
                    typeof(TConfig).Name, version);
            }

            TConfig? config = null;
            Exception? unreadable = null;
            if (bytes != null)
            {
                try { config = Unpack(version, bytes); }
                catch (Exception ex) { unreadable = ex; }
            }

            // Overlapping republishes of one version: only the newest refresh may write, otherwise a
            // slow older fetch would pin stale bytes until the next publish. An unpublish that
            // overtook this refresh is newer too: the version stays unknown.
            lock (_writeLock)
            {
                if (_latestRefresh[version] == seq)
                {
                    if (unreadable != null) MarkUnreadableLocked(version, unreadable);
                    else
                    {
                        _unreadable.Remove(version);
                        if (config != null) _cache[version] = config;
                        else _cache.TryRemove(version, out _);
                        if (config != null || !fetched) AddKnownLocked(version);
                        else ForgetLocked(version); // gone again by the time we looked
                    }
                }
                Interlocked.Increment(ref _publishGeneration);
            }
        }

        private TConfig Unpack(MetaConfigVersion version, byte[] bytes)
            => _serializer.Unpack<TConfig>(bytes)
               ?? throw new InvalidOperationException($"[BroadcastingConfigProvider:{typeof(TConfig).Name}] the bytes of v{version} hold no config.");

        private void MarkUnreadableLocked(MetaConfigVersion version, Exception ex)
        {
            _unreadable.Add(version);
            ForgetLocked(version);
            _logger.LogError(ex,
                "[BroadcastingConfigProvider:{Type}] v{Version} is published but cannot be read as this config — it is not offered as the latest patch until it is republished",
                typeof(TConfig).Name, version);
        }

        private void AddKnownLocked(MetaConfigVersion version) => Volatile.Write(ref _knownVersions, _knownVersions.Add(version));

        private void ForgetLocked(MetaConfigVersion version)
        {
            _cache.TryRemove(version, out _);
            Volatile.Write(ref _knownVersions, _knownVersions.Remove(version));
            // Entities that resolved to it have to choose again.
            Interlocked.Increment(ref _publishGeneration);
        }

        public Task OnConfigUnpublished(MetaConfigVersion version)
        {
            lock (_writeLock) WithdrawLocked(version);
            return Task.CompletedTask;
        }

        private void WithdrawLocked(MetaConfigVersion version)
        {
            _latestRefresh[version] = ++_refreshSeq;
            _unreadable.Remove(version);
            ForgetLocked(version);
        }

        // ── IMetaConfigProvider<TConfig> ───────────────────────────────────────────────

        /// <summary>
        /// Synchronous read. Throws on cache miss — there's no way to fetch bytes
        /// synchronously across a grain call. Code paths where a cache miss is expected
        /// should use <see cref="GetConfigAsync"/> instead. The 0.21.0 framework calls
        /// the async path during entity activation (<c>InitializeConfigAsync</c>); sync
        /// <see cref="GetConfig"/> is reserved for already-warm reads after that point.
        /// </summary>
        public TConfig GetConfig(MetaConfigVersion version)
        {
            if (_cache.TryGetValue(version, out var cached)) return cached;
            throw new InvalidOperationException(
                $"[BroadcastingConfigProvider:{typeof(TConfig).Name}] no cached config for {version}. " +
                $"Call GetConfigAsync first or invoke via the framework's async activation path (InitializeConfigAsync).");
        }

        public async Task<TConfig> GetConfigAsync(MetaConfigVersion version)
        {
            if (_cache.TryGetValue(version, out var cached)) return cached;

            long refresh;
            lock (_writeLock) refresh = _latestRefresh.GetValueOrDefault(version);
            var bytes = await _registry.GetAsync(typeof(TConfig), version)
                ?? throw new InvalidOperationException(
                    $"[BroadcastingConfigProvider:{typeof(TConfig).Name}] version {version} is not published in the registry. " +
                    $"Available versions: {AvailableVersionsForDiagnostics()}");

            TConfig config;
            try
            {
                config = Unpack(version, bytes);
            }
            catch (Exception ex)
            {
                // The initial version list comes without the bytes, so this can be the first look at them.
                lock (_writeLock)
                    if (_latestRefresh.GetValueOrDefault(version) == refresh) MarkUnreadableLocked(version, ex);
                throw;
            }

            lock (_writeLock)
            {
                // Published again or withdrawn meanwhile: these bytes serve this call and are not kept.
                if (_latestRefresh.GetValueOrDefault(version) != refresh)
                    return _cache.TryGetValue(version, out var newer) ? newer : config;
                _unreadable.Remove(version);
                // Its notice may still be on the way.
                AddKnownLocked(version);
                return _cache.GetOrAdd(version, config);
            }
        }

        /// <summary>
        /// Return the highest known patch for the given <c>Major.Minor</c> branch. Throws
        /// when no patch in that branch has been published — there is no "default" fallback
        /// in 0.21.0+. Callers (typically <see cref="ResolveForClient"/>) are expected to
        /// route only versions they know are supported.
        /// </summary>
        public MetaConfigVersion ResolveLatestMatching(int major, int minor)
            => ResolveLatestMatching(major, minor, minPatch: 0);

        public MetaConfigVersion ResolveLatestMatching(int major, int minor, int minPatch)
        {
            var known = Volatile.Read(ref _knownVersions);
            MetaConfigVersion best = default;
            bool found = false;
            foreach (var v in known)
            {
                if (v.Major != major || v.Minor != minor || v.Patch < minPatch) continue;
                if (!found || v.Patch > best.Patch) { best = v; found = true; }
            }
            if (!found)
                throw new InvalidOperationException(
                    $"[BroadcastingConfigProvider:{typeof(TConfig).Name}] no published version in branch {major}.{minor}" +
                    (minPatch > 0 ? $" at patch {minPatch} or later" : "") + ". " +
                    $"Available versions: {AvailableVersionsForDiagnostics()}");
            return best;
        }

        public bool TryResolveLatestBelow(MetaConfigVersion bound, out MetaConfigVersion version)
        {
            foreach (var v in Volatile.Read(ref _knownVersions).Reverse())
            {
                if (v < bound) { version = v; return true; }
            }
            version = default;
            return false;
        }

        public MetaConfigVersion ResolveForClient(string? clientAppVersion, MetaConfigVersionResolver? resolver)
        {
            // 0.21.0+: strict — null/empty clientAppVersion throws. Server-internal callers
            // must substitute IConfigVersionResolver.CurrentClientVersion before calling;
            // EntityScope.Global entities do this inside the framework's per-call dispatch.
            if (string.IsNullOrEmpty(clientAppVersion))
                throw new InvalidOperationException(
                    $"[BroadcastingConfigProvider:{typeof(TConfig).Name}] ResolveForClient: clientAppVersion is required. " +
                    $"Server-internal callers must substitute IConfigVersionResolver.CurrentClientVersion before calling.");

            // Prefer the resolver passed in by the framework; fall back to the one captured at
            // construction (the [MetaConfigVersion] rules on TConfig).
            resolver ??= _clientResolver;
            if (resolver == null)
                return default;

            var request = resolver.Resolve(clientAppVersion!);
            if (request == null)
                return default;

            return request.PatchIsLatest
                ? ResolveLatestMatching(request.Major, request.Minor, request.PatchMin)
                : new MetaConfigVersion(request.Major, request.Minor, request.PatchMin);
        }

        private string AvailableVersionsForDiagnostics()
        {
            var known = Volatile.Read(ref _knownVersions);
            string unreadable;
            lock (_writeLock)
                unreadable = _unreadable.Count == 0 ? "" : $"; published but unreadable: {string.Join(", ", _unreadable.OrderBy(v => v, MetaConfigVersionComparer.Instance))}";
            if (known.Count == 0)
                return (Volatile.Read(ref _initialized) == 0
                    ? "(none — this provider was never initialized: register the config bootstrap " +
                      "(services.ConfigureConfigs(...)) or call IServiceProvider.WarmUpConfigProvidersAsync at startup)"
                    : "(none)") + unreadable;
            return string.Join(", ", known.Select(v => $"{v.Major}.{v.Minor}.{v.Patch}")) + unreadable;
        }

        private sealed class MetaConfigVersionComparer : IComparer<MetaConfigVersion>
        {
            public static readonly MetaConfigVersionComparer Instance = new();
            public int Compare(MetaConfigVersion x, MetaConfigVersion y)
            {
                int c = x.Major.CompareTo(y.Major); if (c != 0) return c;
                c = x.Minor.CompareTo(y.Minor); if (c != 0) return c;
                return x.Patch.CompareTo(y.Patch);
            }
        }
    }
}
