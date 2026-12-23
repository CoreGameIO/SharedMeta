using System;
using System.Collections.Generic;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// Result of subscribing to an entity.
    /// </summary>
    [GenerateSerializer]
    public class EntitySubscriptionResult
    {
        [Id(0)] public bool Success { get; set; }
        [Id(1)] public string? Error { get; set; }
        [Id(2)] public ReadOnlyMemory<byte> StateBytes { get; set; }
        [Id(3)] public long EntitySequenceNumber { get; set; }
        [Id(4)] public byte[]? OptimisticRandomBytes { get; set; }
        // Ids 5 and 9 (single / positional config versions) are retired — never reuse.
        [Id(6)] public byte[]? NamedRandomsBytes { get; set; }

        /// <summary>Resolved config versions, keyed by <see cref="ConfigTypeKey"/>.</summary>
        [Id(10)] public List<ConfigVersionEntry>? ConfigVersions { get; set; }
        /// <summary>
        /// Structured rejection details when Success=false and the failure is a
        /// version-compatibility mismatch (Breaking schema gate, RejectedMethods entry, etc.).
        /// Propagated to <c>SubscribeResponse.FeatureRequirement</c> on the wire.
        /// </summary>
        [Id(7)] public FeatureRequirement? FeatureRequirement { get; set; }

        /// <summary>
        /// Per-entity capability deltas (RejectedServices / ForceServerPatchServices) computed
        /// from this entity's resolved config version + its bound config's
        /// <c>[MetaConfigStructureBoundary]</c> entries. Forwarded to the client via
        /// <c>SubscribeResponse.AugmentedCapabilities</c>.
        /// </summary>
        [Id(8)] public EntityAugmentedCapabilities? AugmentedCapabilities { get; set; }

        /// <summary>See <see cref="EntitySnapshot.AppliedCallCounter"/>.</summary>
        [Id(11)] public long AppliedCallCounter { get; set; }

        /// <summary>Highest RequestId the session had applied when the snapshot was taken.</summary>
        [Id(12)] public long LastDispatchedRequestId { get; set; }

        /// <summary>See <see cref="EntitySnapshot.OfflineTimeWindowTicks"/>.</summary>
        [Id(13)] public long OfflineTimeWindowTicks { get; set; }

        /// <summary>See <see cref="SubscribeResponse.IsPermanentFailure"/>.</summary>
        [Id(14)] public bool IsPermanentFailure { get; set; }

        /// <summary>See <see cref="SubscriptionResult.LastClientTimeTicks"/>.</summary>
        [Id(15)] public long LastClientTimeTicks { get; set; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCrossCalls"/>.</summary>
        [Id(16)] public AppliedCrossCalls? AppliedCrossCalls { get; set; }

        /// <summary>The session has to be connected again, see <see cref="SessionErrorKind.SessionNotConnected"/>.</summary>
        [Id(17)] public bool SessionNotConnected { get; set; }
    }
}
