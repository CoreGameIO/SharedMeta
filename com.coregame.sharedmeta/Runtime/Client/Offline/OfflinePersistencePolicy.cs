using System;
using System.Collections.Generic;
using SharedMeta.Core;
using SharedMeta.Core.Logging;

namespace SharedMeta.Client
{
    /// <summary>Which entities and calls may outlive the process.</summary>
    internal sealed class OfflinePersistencePolicy
    {
        private static readonly TimeSpan DefaultMarkRetention = TimeSpan.FromHours(2);

        private readonly Func<OfflineQueueOptions?> _options;
        private readonly HashSet<string> _refusedStates = new();

        public OfflinePersistencePolicy(Func<OfflineQueueOptions?> options) => _options = options;

        /// <summary>Scope of a state type by its name; null for an unknown one, taken as Private.</summary>
        public Func<string, EntityScope?>? ScopeLookup { get; set; }

        private bool IsPrivate(string stateTypeName)
            => (ScopeLookup?.Invoke(stateTypeName) ?? EntityScope.Private) == EntityScope.Private;

        /// <summary>Shared and Global states only when named in <see cref="OfflineQueueOptions.CheckpointStateTypes"/>.</summary>
        public bool KeepsCheckpointsOf(string stateTypeName)
        {
            var filter = _options()?.CheckpointStateTypes;
            if (filter != null && filter.Contains(stateTypeName)) return true;
            return IsPrivate(stateTypeName) && (filter == null || filter.Count == 0);
        }

        /// <summary>
        /// Whether a call may be saved and sent by a restarted client: its entity comes back from a
        /// checkpoint, and every entity it changes would still recognise it as applied.
        /// </summary>
        public bool KeepsCallsOf(string stateTypeName, IReadOnlyList<CrossEntityLocalResult>? crossCalls)
        {
            if (!KeepsCheckpointsOf(stateTypeName) || !IsRememberedByServer(stateTypeName)) return false;
            if (crossCalls != null)
                foreach (var record in crossCalls)
                    if (!IsRememberedByServer(record.StateTypeName)) return false;
            return true;
        }

        /// <summary>Past the limit the server may have forgotten that it applied the call, and would run it again.</summary>
        public bool IsExpired(OfflineWalEntry call)
            => _options()?.MaxWalAge is { } maxAge && maxAge > TimeSpan.Zero
               && call.CreatedAtUtcTicks > 0 && call.CreatedAtUtcTicks < DateTime.UtcNow.Ticks - maxAge.Ticks;

        // A Private entity never forgets the calls it applied. The others do after a while
        // (EntityGrainOptions.IdempotencyMarkRetention), and would run a call that comes later again.
        private bool IsRememberedByServer(string stateTypeName)
        {
            if (IsPrivate(stateTypeName)) return true;

            var options = _options();
            var retention = options?.ServerNonPrivateMarkRetention ?? DefaultMarkRetention;
            if (options?.MaxWalAge is { } maxAge && maxAge > TimeSpan.Zero && maxAge < retention) return true;

            bool firstTime;
            lock (_refusedStates) firstTime = _refusedStates.Add(stateTypeName);
            if (firstTime)
                MetaLog.Error(
                    $"[OfflinePersistencePolicy] Calls that change the non-Private state '{stateTypeName}' are not saved: " +
                    $"OfflineQueueOptions.MaxWalAge must be set below ServerNonPrivateMarkRetention ({retention}), " +
                    "or a call could run twice after the server has forgotten that it applied it.");
            return false;
        }
    }
}
