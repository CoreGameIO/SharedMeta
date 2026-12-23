using System;
using System.Collections.Generic;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Snapshot of entity state. <see cref="StateBytes"/> may be a slice into a pool-rented
    /// buffer owned by the producing <c>EntityGrain</c>; the buffer is reclaimed at the next
    /// <c>HandleCallAsync</c> entry on that grain (Orleans deep-copies <see cref="EntitySnapshot"/>
    /// across the SessionManager grain hop, so the source slice is safe to recycle by the
    /// time the next RPC arrives — in-silo single-thread grain execution).
    /// </summary>
    [GenerateSerializer, Immutable]
    public struct EntitySnapshot
    {
        [Id(0)] public ReadOnlyMemory<byte> StateBytes { get; set; }
        [Id(1)] public long CurrentSequenceNumber { get; set; }
        [Id(2)] public byte[]? OptimisticRandomBytes { get; set; }
        // Ids 3 and 6 (single / positional config versions) are retired. Ephemeral grain-to-grain
        // snapshot (not persisted), tombstoned for the codebase's field-numbering discipline.
        [Id(4)] public byte[]? NamedRandomsBytes { get; set; }

        /// <summary>Resolved config versions, keyed by <see cref="ConfigTypeKey"/>.</summary>
        [Id(7)] public List<ConfigVersionEntry>? ConfigVersions { get; set; }

        /// <summary>
        /// Per-entity capability deltas for the subscribing player. Computed from this
        /// entity's resolved config version + the bound config's
        /// <c>[MetaConfigStructureBoundary]</c> declarations. Forwarded to the client via
        /// <c>SubscribeResponse.AugmentedCapabilities</c>.
        /// </summary>
        [Id(5)] public EntityAugmentedCapabilities? AugmentedCapabilities { get; set; }

        /// <summary>
        /// Highest idempotent call counter of the subscribing client instance the state already
        /// contains, read in the same turn as <see cref="StateBytes"/>. 0 when none.
        /// </summary>
        [Id(8)] public long AppliedCallCounter { get; set; }

        /// <summary>
        /// Effective <c>[OfflineReplay]</c> historical time window in ticks for this entity (0 = disabled).
        /// </summary>
        [Id(9)] public long OfflineTimeWindowTicks { get; set; }

        /// <summary>See <see cref="SubscriptionResult.LastClientTimeTicks"/>.</summary>
        [Id(10)] public long LastClientTimeTicks { get; set; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCrossCalls"/>.</summary>
        [Id(11)] public AppliedCrossCalls? AppliedCrossCalls { get; set; }
    }
}
