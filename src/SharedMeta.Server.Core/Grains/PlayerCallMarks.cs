using MemoryPack;
using MessagePack;
using Orleans;
using SharedMeta.Core.Packets;

namespace SharedMeta.Server.Core.Grains;

// Bytes are byte[], not ReadOnlyMemory<byte>: the default Orleans storage writes JSON and cannot
// write the latter.

/// <summary>What <see cref="AppliedCallMarks"/> keeps about one player.</summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class PlayerCallMarks
{
    [Id(0), Key(0), MemoryPackOrder(0)] public List<ClientInstanceMark> Instances { get; set; } = new();
    [Id(1), Key(1), MemoryPackOrder(1)] public long LastAppliedTicks { get; set; }

    /// <summary>
    /// Highest effective <c>ServerTimeTicks</c> of the player's calls. Shared by all the player's
    /// instances so a new instance id cannot rewind time.
    /// </summary>
    [Id(2), Key(2), MemoryPackOrder(2)] public long LastClientTimeTicks { get; set; }
}

/// <summary>One client process of a player.</summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class ClientInstanceMark
{
    [Id(0), Key(0), MemoryPackOrder(0)] public Guid Id { get; set; }

    /// <summary>0 when no call was made to this entity directly.</summary>
    [Id(1), Key(1), MemoryPackOrder(1)] public long HighestCounter { get; set; }
    [Id(2), Key(2), MemoryPackOrder(2)] public long LastAppliedTicks { get; set; }

    /// <summary>Of the instance's latest call that reached this entity from another one.</summary>
    [Id(3), Key(3), MemoryPackOrder(3)] public CrossCallAnswers? CrossCalls { get; set; }
}

/// <summary>What this entity answered inside one idempotent call to another entity.</summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class CrossCallAnswers
{
    /// <summary>Counter of the outer call.</summary>
    [Id(0), Key(0), MemoryPackOrder(0)] public long OuterCounter { get; set; }
    [Id(1), Key(1), MemoryPackOrder(1)] public List<CrossCallAnswer> Answers { get; set; } = new();
}

/// <summary>One of <see cref="CrossCallAnswers"/>.</summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class CrossCallAnswer
{
    /// <summary>Position in the outer call's tree of calls, e.g. <c>1</c> or <c>1.0</c>.</summary>
    [Id(0), Key(0), MemoryPackOrder(0)] public string Path { get; set; } = "";
    [Id(1), Key(1), MemoryPackOrder(1)] public ushort MethodId { get; set; }

    /// <summary>CRC of the arguments: a repeat that asks something else is not a repeat.</summary>
    [Id(2), Key(2), MemoryPackOrder(2)] public uint ArgsCrc { get; set; }

    /// <summary>Sequence number the call took here; 0 for a query.</summary>
    [Id(3), Key(3), MemoryPackOrder(3)] public long EntitySequence { get; set; }
    [Id(4), Key(4), MemoryPackOrder(4)] public byte[] ResultBytes { get; set; } = [];

    /// <summary>
    /// Calls this entity made in turn. A repeat does not make them again, and the player's session
    /// still needs the sequence numbers they took.
    /// </summary>
    [Id(5), Key(5), MemoryPackOrder(5)] public List<NestedCallAnswer>? Nested { get; set; }

    /// <summary>Those of the numbers that are not in <see cref="Nested"/>.</summary>
    [Id(6), Key(6), MemoryPackOrder(6)] public MissingSequences MissingTargetSequences { get; set; }
}

/// <summary>A <see cref="CrossEntityOperationInfo"/> as it is stored.</summary>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class NestedCallAnswer
{
    [Id(0), Key(0), MemoryPackOrder(0)] public string EntityId { get; set; } = "";
    [Id(1), Key(1), MemoryPackOrder(1)] public ushort StateTypeId { get; set; }
    [Id(2), Key(2), MemoryPackOrder(2)] public ushort MethodId { get; set; }
    [Id(3), Key(3), MemoryPackOrder(3)] public long EntitySequence { get; set; }
    [Id(4), Key(4), MemoryPackOrder(4)] public byte[] ResultBytes { get; set; } = [];

    public static NestedCallAnswer From(CrossEntityOperationInfo call) => new()
    {
        EntityId = call.EntityId,
        StateTypeId = call.StateTypeId,
        MethodId = call.MethodId,
        EntitySequence = call.EntitySequenceNumber,
        ResultBytes = call.ResultBytes.ToArray(),
    };

    public CrossEntityOperationInfo ToOperation() => new()
    {
        EntityId = EntityId,
        StateTypeId = StateTypeId,
        MethodId = MethodId,
        EntitySequenceNumber = EntitySequence,
        ResultBytes = ResultBytes,
    };
}
