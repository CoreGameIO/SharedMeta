using System.Collections.Generic;
using SharedMeta.Core;
using SharedMeta.Core.Network;

namespace SharedMeta.Client
{
    /// <summary>
    /// Result of subscribing to an entity via the network factory.
    /// Contains the network adapter and initial state data.
    /// </summary>
    public class NetworkSubscribeResult
    {
        public INetwork Network { get; init; } = null!;
        public byte[]? StateBytes { get; init; }
        public byte[]? OptimisticRandomBytes { get; init; }
        public byte[]? NamedRandomsBytes { get; init; }

        /// <summary>
        /// Resolved config versions, one keyed entry per config type of the entity's state.
        /// </summary>
        public List<ConfigVersionEntry>? ConfigVersions { get; init; }

        /// <summary>
        /// True when the snapshot came from local <see cref="IOfflineStorage"/> during cold offline start.
        /// </summary>
        internal bool IsOfflineCheckpoint { get; init; }

        /// <summary>
        /// Highest <c>CallCounter</c> already reflected in <see cref="StateBytes"/> when
        /// <see cref="IsOfflineCheckpoint"/> is true; WAL entries above this counter must be re-predicted.
        /// </summary>
        internal long OfflineCheckpointAppliedCallCounter { get; init; }

        /// <summary>
        /// Un-repredicted WAL tail (<c>CallCounter &gt; OfflineCheckpointAppliedCallCounter</c>)
        /// captured atomically under the dispatcher's lock when hydrating an offline checkpoint,
        /// so a concurrent background reconnect cannot settle/remove entries before replay runs.
        /// </summary>
        internal IReadOnlyList<(ushort MethodId, System.ReadOnlyMemory<byte> Payload, long ServerTimeTicks)>? ColdOfflineWalCalls { get; init; }
    }
}
