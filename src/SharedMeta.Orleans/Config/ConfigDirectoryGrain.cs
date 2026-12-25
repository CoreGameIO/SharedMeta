using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using MemoryPack;
using MessagePack;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Core;

namespace SharedMeta.Orleans.Config
{
    /// <summary>
    /// Persisted state: the set of currently published versions for one configType. Observer
    /// references are intentionally NOT in this state: a reference dies with its silo.
    /// </summary>
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
    public partial class ConfigDirectoryGrainState
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public HashSet<MetaConfigVersion> Versions { get; set; } = new();
    }

    /// <summary>
    /// Grain implementation of <see cref="IConfigDirectoryGrain"/>. Holds the version set
    /// in persistent state and the observers in memory.
    ///
    /// <para><b>Observer cleanup.</b> The callbacks are one-way, so a call to a silo that is gone
    /// reports nothing. An observer that has not subscribed again for <see cref="ObserverLease"/>
    /// is taken for dead and forgotten.</para>
    /// </summary>
    public class ConfigDirectoryGrain : Grain, IConfigDirectoryGrain
    {
        private readonly IPersistentState<ConfigDirectoryGrainState> _state;
        private readonly ILogger<ConfigDirectoryGrain> _logger;
        // With the time of the last subscription.
        private readonly Dictionary<IConfigUpdateObserver, DateTimeOffset> _observers = new();

        /// <summary>How long an observer is told about changes after its last <see cref="SubscribeAsync"/>.</summary>
        internal static readonly TimeSpan ObserverLease = TimeSpan.FromMinutes(5);

        internal TimeProvider Clock { get; init; } = TimeProvider.System;

        public ConfigDirectoryGrain(
            [PersistentState("ConfigDirectory", "Default")] IPersistentState<ConfigDirectoryGrainState> state,
            ILogger<ConfigDirectoryGrain> logger)
        {
            _state = state;
            _logger = logger;
        }

        public Task<MetaConfigVersion[]> ListVersionsAsync()
            => Task.FromResult(SortedSnapshot());

        public async Task RecordPublishAsync(MetaConfigVersion version)
        {
            var added = _state.State.Versions.Add(version);
            if (added)
                await WriteAsync(undo: () => _state.State.Versions.Remove(version), isStored: () => _state.State.Versions.Contains(version));
            // Republish (added == false) still fans out — subscribers invalidate the cached
            // bytes and refetch on next read.
            await FanOutAsync(o => o.OnConfigPublished(version), "OnConfigPublished", version);
        }

        public async Task RecordUnpublishAsync(MetaConfigVersion version)
        {
            var removed = _state.State.Versions.Remove(version);
            if (!removed) return; // idempotent — nothing to broadcast
            await WriteAsync(undo: () => _state.State.Versions.Add(version), isStored: () => !_state.State.Versions.Contains(version));
            await FanOutAsync(o => o.OnConfigUnpublished(version), "OnConfigUnpublished", version);
        }

        // Reads what is stored instead of starting a new activation, which would have no observers: the
        // repeated publish, and any republish until they subscribe again, would reach no silo. A write that
        // turns out to be stored has succeeded: repeated, an unpublish would find nothing to announce.
        private async Task WriteAsync(Action undo, Func<bool> isStored)
        {
            try
            {
                await _state.WriteStateAsync();
            }
            catch (Exception failure)
            {
                undo();
                try
                {
                    await _state.ReadStateAsync();
                }
                catch
                {
                    DeactivateOnIdle();
                    ExceptionDispatchInfo.Throw(failure);
                }
                if (!isStored()) throw;
            }
        }

        public Task<MetaConfigVersion[]> SubscribeAsync(IConfigUpdateObserver observer)
        {
            ForgetSilentObservers();
            _observers[observer] = Clock.GetUtcNow();
            return Task.FromResult(SortedSnapshot());
        }

        public Task UnsubscribeAsync(IConfigUpdateObserver observer)
        {
            _observers.Remove(observer);
            return Task.CompletedTask;
        }

        private MetaConfigVersion[] SortedSnapshot()
            // MetaConfigVersion has comparison operators but does not implement IComparable;
            // OrderBy chain is the portable way to sort by (Major, Minor, Patch).
            => _state.State.Versions
                .OrderBy(v => v.Major).ThenBy(v => v.Minor).ThenBy(v => v.Patch)
                .ToArray();

        private void ForgetSilentObservers()
        {
            var oldest = Clock.GetUtcNow() - ObserverLease;
            foreach (var silent in _observers.Where(o => o.Value < oldest).Select(o => o.Key).ToList())
                _observers.Remove(silent);
        }

        /// <summary>
        /// Fire <paramref name="notify"/> on every observer. One that cannot be called at all is
        /// removed; the publish itself does not fail because of it.
        /// </summary>
        private async Task FanOutAsync(
            Func<IConfigUpdateObserver, Task> notify, string callbackName, MetaConfigVersion version)
        {
            ForgetSilentObservers();
            List<IConfigUpdateObserver>? dead = null;
            // Snapshot the current observer list — notify callbacks can take time and we
            // don't want to hold the iterator while concurrent subscribe/unsubscribe runs
            // (single-threaded grain semantics mean we can't actually race here, but copying
            // is cheap and protects against future changes to grain reentrancy).
            var snapshot = _observers.Keys.ToArray();
            foreach (var observer in snapshot)
            {
                try { await notify(observer); }
                catch (Exception ex)
                {
                    (dead ??= new List<IConfigUpdateObserver>()).Add(observer);
                    _logger.LogDebug(ex,
                        "[ConfigDirectory:{Type}] {Callback}(v={Version}) failed for observer — pruning",
                        this.GetPrimaryKeyString(), callbackName, version);
                }
            }
            if (dead != null)
                foreach (var d in dead) _observers.Remove(d);
        }
    }
}
