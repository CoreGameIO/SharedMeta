using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SharedMeta.Core.Logging;

namespace SharedMeta.Core
{
    /// <summary>
    /// The client's configs for one subscribed entity: one instance per <c>[ServiceConfig]</c>
    /// type declared by any service on the entity's state, at the version the subscribe resolved.
    /// </summary>
    /// <remarks>
    /// Shared by every API client, sibling and foreign-service replay on the entity, and updated in
    /// place when a resumed subscription refreshes its versions — holders read
    /// <see cref="Current"/> per use instead of caching the list.
    /// <para>
    /// Replay uses <see cref="ForExecuted"/>: the server ships the versions a call actually ran
    /// under, and the body has to see those configs, not this client's. Replay is synchronous, so
    /// the session dispatcher calls <see cref="Prefetch"/> when a response arrives and holds its
    /// delivery until the missing versions are here. A version that could not be fetched replays
    /// under the session instance.
    /// </para>
    /// </remarks>
    public sealed class EntityConfigSet
    {
        private readonly object _gate = new object();
        private readonly Func<Type, MetaConfigVersion, Task<object?>>? _fetch;
        private readonly Dictionary<(Type, MetaConfigVersion), object> _byVersion = new Dictionary<(Type, MetaConfigVersion), object>();
        private readonly Dictionary<(Type, MetaConfigVersion), Task> _inFlight = new Dictionary<(Type, MetaConfigVersion), Task>();
        private readonly HashSet<(Type, MetaConfigVersion)> _reported = new HashSet<(Type, MetaConfigVersion)>();
        private ResolvedConfig[] _entries;
        private object[] _instances;

        /// <param name="entries">One per config type, at the session's version.</param>
        /// <param name="fetch">Materializes a type at another version for <see cref="ForExecuted"/>.</param>
        public EntityConfigSet(ResolvedConfig[] entries, Func<Type, MetaConfigVersion, Task<object?>>? fetch)
        {
            _entries = entries;
            _instances = InstancesOf(entries);
            _fetch = fetch;
        }

        /// <summary>The session instances, one per config type.</summary>
        public IReadOnlyList<object> Current { get { lock (_gate) return _instances; } }

        /// <summary>The session entries: type, version and instance.</summary>
        public IReadOnlyList<ResolvedConfig> Entries { get { lock (_gate) return _entries; } }

        /// <summary>The session instance of <typeparamref name="TConfig"/>, or null.</summary>
        public TConfig? Get<TConfig>() where TConfig : class => ServiceConfigLookup.Find<TConfig>(Current);

        /// <summary>True when some entry's type is <paramref name="configType"/>.</summary>
        public bool Contains(Type configType)
        {
            lock (_gate)
            {
                foreach (var e in _entries)
                    if (e.Type == configType) return true;
                return false;
            }
        }

        /// <summary>True when every entry is at the version <paramref name="versions"/> lists for its type.</summary>
        public bool Matches(IReadOnlyList<ConfigVersionEntry>? versions)
        {
            lock (_gate)
            {
                foreach (var e in _entries)
                    if ((ConfigTypeKey.Find(versions, e.Type) ?? default) != e.Version) return false;
                return true;
            }
        }

        /// <summary>Replaces the session entries, e.g. after a refreshed subscription.</summary>
        public void Replace(ResolvedConfig[] entries)
        {
            lock (_gate)
            {
                _entries = entries;
                _instances = InstancesOf(entries);
            }
        }

        /// <summary>
        /// The instances to replay a call under: per type, the one at the executed version when the
        /// server reported a different version than this session's and it is materialized; the
        /// session instance otherwise.
        /// </summary>
        public IReadOnlyList<object> ForExecuted(IReadOnlyList<ConfigVersionEntry>? executed)
        {
            lock (_gate)
            {
                if (executed == null || executed.Count == 0) return _instances;

                object[]? result = null;
                for (int i = 0; i < _entries.Length; i++)
                {
                    var entry = _entries[i];
                    var version = ConfigTypeKey.Find(executed, entry.Type);
                    if (version == null || version.Value == entry.Version) continue;

                    var key = (entry.Type, version.Value);
                    if (_byVersion.TryGetValue(key, out var exact))
                    {
                        result ??= (object[])_instances.Clone();
                        result[i] = exact;
                        continue;
                    }
                    StartFetch(key);
                    if (_reported.Add(key))
                        MetaLog.Warning(
                            $"[Config] {entry.Type.Name} {version.Value} (executed on the server) is not materialized; " +
                            $"replaying under {entry.Version}.");
                }
                return result ?? _instances;
            }
        }

        /// <summary>
        /// Starts materializing the versions in <paramref name="executed"/> that
        /// <see cref="ForExecuted"/> would not find. Null when nothing is missing; otherwise a task
        /// that completes, never faulting, once each missing version was fetched or failed.
        /// </summary>
        public Task? Prefetch(IReadOnlyList<ConfigVersionEntry>? executed)
        {
            if (executed == null || executed.Count == 0 || _fetch == null) return null;
            List<Task>? pending = null;
            lock (_gate)
            {
                foreach (var entry in _entries)
                {
                    var version = ConfigTypeKey.Find(executed, entry.Type);
                    if (version == null || version.Value == entry.Version) continue;
                    var key = (entry.Type, version.Value);
                    if (_byVersion.ContainsKey(key)) continue;
                    var fetch = StartFetch(key);
                    if (fetch != null) (pending ??= new List<Task>()).Add(fetch);
                }
            }
            if (pending == null) return null;
            return pending.Count == 1 ? pending[0] : Task.WhenAll(pending);
        }

        private static object[] InstancesOf(ResolvedConfig[] entries)
        {
            var instances = new object[entries.Length];
            for (int i = 0; i < entries.Length; i++) instances[i] = entries[i].Instance;
            return instances;
        }

        // Caller holds _gate. Returns the fetch's settlement (never faults), or null when it could
        // not even start.
        private Task? StartFetch((Type Type, MetaConfigVersion Version) key)
        {
            if (_fetch == null) return null;
            if (_inFlight.TryGetValue(key, out var running)) return running;
            Task<object?> fetch;
            try
            {
                fetch = _fetch(key.Type, key.Version);
            }
            catch (Exception ex)
            {
                FetchFailedLocked(key, ex);
                return null;
            }
            // The continuation needs _gate, which the caller holds, so it records the instance
            // only after _inFlight has the entry.
            var settled = fetch.ContinueWith(t =>
            {
                lock (_gate)
                {
                    _inFlight.Remove(key);
                    if (t.Status == TaskStatus.RanToCompletion && t.Result != null) _byVersion[key] = t.Result;
                    else FetchFailedLocked(key, t.Exception?.GetBaseException());
                }
            }, TaskScheduler.Default);
            _inFlight[key] = settled;
            return settled;
        }

        // A failed fetch is retried on the next replay that needs the version — and warned about
        // again then, instead of the first warning having silenced it for good.
        private void FetchFailedLocked((Type Type, MetaConfigVersion Version) key, Exception? error)
        {
            _reported.Remove(key);
            var message = $"[Config] {key.Type.Name} {key.Version} could not be fetched for replay: {error?.Message ?? "no instance returned"}";
            if (error != null) MetaLog.Error(message, error);
            else MetaLog.Error(message);
        }
    }

    /// <summary>One materialized config of an entity: its type, version and instance.</summary>
    public sealed class ResolvedConfig
    {
        public ResolvedConfig(Type type, MetaConfigVersion version, object instance)
        {
            Type = type;
            Version = version;
            Instance = instance;
        }

        public Type Type { get; }
        public MetaConfigVersion Version { get; }
        public object Instance { get; }

        public override string ToString() => $"{Type.Name}@{Version}";
    }

    /// <summary>
    /// Resolves a <c>[ServiceConfig]</c> entry out of an entity's config list.
    /// </summary>
    /// <remarks>
    /// The list is per ENTITY: several services can share one state, and it holds the union of
    /// their declarations, deduplicated by type. A service's own declaration order is therefore not
    /// the list's order, so addressing it by a service-local index reads a sibling's config —
    /// which is what happened until the accessors moved to a type lookup. Types are unique in the
    /// list, so this is unambiguous and immune to the aggregation order entirely.
    /// <para>
    /// Server and client both go through here so the two generators that emit typed accessors
    /// cannot drift apart on the rule.
    /// </para>
    /// </remarks>
    public static class ServiceConfigLookup
    {
        /// <summary>
        /// The entry of exactly <typeparamref name="TConfig"/>, else the first one assignable to it,
        /// or null.
        /// </summary>
        /// <remarks>
        /// Exact first: with a base and a derived config on one state (<c>ShopConfig</c>,
        /// <c>VipShopConfig : ShopConfig</c>) the base accessor must not get the derived instance
        /// just because its service registered first.
        /// </remarks>
        public static TConfig? Find<TConfig>(IReadOnlyList<object>? configs) where TConfig : class
        {
            if (configs == null) return null;

            // One entry per [ServiceConfig] declared on the entity — small enough that a scan
            // beats building and carrying a per-context type map.
            TConfig? assignable = null;
            for (int i = 0; i < configs.Count; i++)
            {
                if (configs[i] is not TConfig match) continue;
                if (match.GetType() == typeof(TConfig)) return match;
                assignable ??= match;
            }
            return assignable;
        }
    }
}
