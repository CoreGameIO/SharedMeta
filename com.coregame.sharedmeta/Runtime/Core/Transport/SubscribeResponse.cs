using System;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// Response to entity subscription request.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class SubscribeResponse
    {
        /// <summary>True if subscription was successful.</summary>
        [Id(0), Key(0)] public bool Success { get; set; }

        /// <summary>Error message if subscription failed.</summary>
        [Id(1), Key(1)] public string? Error { get; set; }

        /// <summary>Serialized current state of the entity.</summary>
        [Id(2), Key(2)] public byte[] StateBytes { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Current entity sequence number.
        /// Client uses this to initialize its operation ordering queue.
        /// </summary>
        [Id(3), Key(3)] public long EntitySequenceNumber { get; set; }

        /// <summary>Serialized optimistic random state for deterministic replay.</summary>
        [Id(4), Key(4)] public byte[]? OptimisticRandomBytes { get; set; }

        // 0.33.0+ Id/Key 5/6/8 (ConfigMajor/Minor/PatchVersion ints) retired — see ConfigVersions
        // below. Never reuse ids 5/6/8.

        /// <summary>Serialized named-random states (packed positional list) for deterministic replay.</summary>
        [Id(7), Key(7)] public byte[]? NamedRandomsBytes { get; set; }

        /// <summary>
        /// 0.22.0+: structured rejection payload — populated when subscribe failed because
        /// the client lacks support for a feature (state-schema breaking change, missing
        /// method version, config structure boundary). When non-null, <see cref="Success"/>
        /// is false and <see cref="Error"/> carries the human-readable form; the client
        /// framework rethrows <see cref="IncompatibleFeatureException"/> instead of a
        /// generic exception so game UI can render a "feature requires update" notification.
        /// </summary>
        [Id(9), Key(9)] public FeatureRequirement? FeatureRequirement { get; set; }

        /// <summary>
        /// 0.22.0+ Per-entity capability deltas, computed by <c>EntityGrain</c> from this entity's
        /// resolved config version + <c>[MetaConfigStructureBoundary]</c> declarations. Stacks on
        /// top of session-level <see cref="ClientSignatureAnnotated"/> at the gate / dispatch / broadcast
        /// fan-out layer. Null when negotiation is disabled / no per-entity deltas apply.
        /// </summary>
        [Id(10), Key(10)] public EntityAugmentedCapabilities? AugmentedCapabilities { get; set; }

        // Id 11 (positional version list) is retired — never reuse.
        /// <summary>
        /// Resolved config versions for every config type of the entity, keyed by
        /// <see cref="SharedMeta.Core.ConfigTypeKey"/>. Null/empty means "no configs".
        /// </summary>
        [Id(12), Key(12)] public System.Collections.Generic.List<ConfigVersionEntry>? ConfigVersions { get; set; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCallCounter"/>.</summary>
        [Id(13), Key(13)] public long AppliedCallCounter { get; set; }

        /// <summary>
        /// Highest RequestId the session had applied when the snapshot was taken; pending calls
        /// above it are not in <see cref="StateBytes"/>. 0 when unknown.
        /// </summary>
        [Id(14), Key(14)] public long LastDispatchedRequestId { get; set; }

        /// <summary>
        /// Effective <c>[OfflineReplay]</c> historical time window in ticks for this entity.
        /// 0 when historical offline replay is disabled (or server does not support it).
        /// </summary>
        [Id(15), Key(15)] public long OfflineTimeWindowTicks { get; set; }

        /// <summary>
        /// True when <see cref="Success"/> is false due to a permanent server-side rejection
        /// (access denied, unknown entity/state type, or incompatible feature/schema) rather than a
        /// transient failure (re-handshake required, Orleans timeout, silo restart, storage error).
        /// Clients must only drop persisted offline WAL entries when this flag (or
        /// <see cref="FeatureRequirement"/>) is set; transient failures keep the WAL intact for retry.
        /// </summary>
        [Id(16), Key(16)] public bool IsPermanentFailure { get; set; }

        /// <summary>See <see cref="SubscriptionResult.LastClientTimeTicks"/>.</summary>
        [Id(17), Key(17)] public long LastClientTimeTicks { get; set; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCrossCalls"/>.</summary>
        [Id(18), Key(18)] public AppliedCrossCalls? AppliedCrossCalls { get; set; }
    }
}
