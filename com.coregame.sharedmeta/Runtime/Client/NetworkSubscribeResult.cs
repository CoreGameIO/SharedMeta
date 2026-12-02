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
    }
}
