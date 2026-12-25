using System;
using System.Collections.Generic;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// What an entity already did inside this client instance's latest idempotent call that reached
    /// it from another entity. The call may still be waiting for an answer: the entities it changes
    /// are written one after another, so a snapshot of one can contain it while another does not.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer, Immutable]
    public partial class AppliedCrossCalls
    {
        /// <summary>
        /// <c>CallCounter</c> of the outer call. All the instance's earlier calls are inside the
        /// snapshot completely.
        /// </summary>
        [Id(0), Key(0)] public long CallCounter { get; set; }

        /// <summary>The cross-entity calls of it that the snapshot contains.</summary>
        [Id(1), Key(1)] public List<AppliedCrossCall> Calls { get; set; } = new();
    }

    /// <summary>One cross-entity call a snapshot contains, with the answer the entity gave to it.</summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer, Immutable]
    public partial class AppliedCrossCall
    {
        /// <summary>Position in the outer call's tree of cross-entity calls, see <see cref="CrossEntityLocalResult.Path"/>.</summary>
        [Id(0), Key(0)] public string Path { get; set; } = "";

        /// <summary>Server method id.</summary>
        [Id(1), Key(1)] public ushort MethodId { get; set; }

        /// <summary><see cref="Patch.PatchCrc"/> of the arguments in wire form.</summary>
        [Id(2), Key(2)] public uint ArgsCrc { get; set; }

        /// <summary>Empty for a void method.</summary>
        [Id(3), Key(3)] public byte[] ResultBytes { get; set; } = Array.Empty<byte>();
    }
}
