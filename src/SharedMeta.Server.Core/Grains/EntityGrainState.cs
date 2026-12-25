using MemoryPack;
using MessagePack;
using Orleans;
using SharedMeta.Core;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Wrapper state for EntityGrain persistence.
/// Holds user state, entity sequence number, and subscriber information.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class EntityGrainState<TState> where TState : class, ISharedState, new()
{
    [Id(0), Key(0), MemoryPackOrder(0)] public TState UserState { get; set; } = new();
    [Id(1), Key(1), MemoryPackOrder(1)] public long EntitySequenceNumber { get; set; }

    // Id(2) was the subscriber map — moved to its own record (EntitySubscribersState) in 0.43.0.
    // Not migrated: subscribers do not survive a full redeploy anyway. Never reuse Id(2).

    [Id(3), Key(3), MemoryPackOrder(3)] public byte[]? ServerRandomBytes { get; set; }
    [Id(4), Key(4), MemoryPackOrder(4)] public byte[]? OptimisticRandomBytes { get; set; }
    [Id(5), Key(5), MemoryPackOrder(5)] public int Version { get; set; }

    // Id(6) was MetaConfigVersion ConfigVersion (per-entity pin) — removed in 0.19.0.
    // Config is now resolved per-call from the caller's clientVersion via [MetaConfigVersion]
    // rules on the config class. Old persisted data with Id(6) is silently ignored
    // (EntityGrainState is GenerateType.VersionTolerant + uses explicit Orleans/MessagePack Ids).

    /// <summary>
    /// Packed positional list of MetaRandom states for [NamedRandom] declarations on TState.
    /// Null/empty for states without named randoms. Restored via IMetaProviderContext.NamedRandomsBytes.
    /// </summary>
    [Id(7), Key(7), MemoryPackOrder(7)] public byte[]? NamedRandomsBytes { get; set; }

    // Id(8) was the marks below, packed into bytes. Never reuse Id(8).

    /// <summary>
    /// Per player, the idempotent calls this entity applied. In the same record as
    /// <see cref="UserState"/>, so a call's effect and its mark are durable — or lost — together.
    /// Null for entities that never ran an idempotent call.
    /// </summary>
    [Id(9), Key(9), MemoryPackOrder(9)] public AppliedCallMarks? AppliedCallMarks { get; set; }
}

/// <summary>
/// Who is subscribed to an entity. A record of its own, apart from <see cref="EntityGrainState{TState}"/>,
/// so subscription churn writes a few hundred bytes to a store the host picks
/// (<see cref="EntitySubscriptionStorage.ProviderName"/>) instead of rewriting the entity's state.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class EntitySubscribersState
{
    [Id(0), Key(0), MemoryPackOrder(0)] public Dictionary<string, PersistedSubscriberInfo> Subscribers { get; set; } = new();

    /// <summary>
    /// App version of the subscriber who left last. While nobody is subscribed, a call that names no
    /// version runs under it, so the server does not migrate the entity of an offline player past
    /// what their build reads. Null when nobody has left yet, and on records from before the field.
    /// </summary>
    [Id(1), Key(1), MemoryPackOrder(1)] public string? LastSubscriberVersion { get; set; }
}

/// <summary>
/// Persisted subscriber information.
/// Grain references are reconstructed from PlayerId on activation.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class PersistedSubscriberInfo
{
    [Id(0), Key(0), MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    [Id(1), Key(1), MemoryPackOrder(1)] public DateTime LastActiveUtc { get; set; }

    /// <summary>
    /// 0.24.0+ Subscriber's app version captured at Subscribe time. Persisted so the grain
    /// can re-evaluate <see cref="ConfigBoundaryEvaluator"/> per-entity force-patch services
    /// after reactivation without waiting for the next Subscribe call.
    /// </summary>
    [Id(2), Key(2), MemoryPackOrder(2)] public string? ClientVersion { get; set; }

    /// <summary>
    /// 0.24.0+ Subscriber's negotiated client signature hash. Persisted so the grain can
    /// resolve the same <see cref="SharedMeta.Core.Transport.ClientSignatureAnnotated"/>
    /// via <c>IClientSignatureRegistry.TryGetAnnotatedAsync</c> after reactivation, and
    /// rebuild force-patch refcounts without round-tripping to the client.
    /// </summary>
    [Id(3), Key(3), MemoryPackOrder(3)] public ulong ClientSignatureHash { get; set; }
}
