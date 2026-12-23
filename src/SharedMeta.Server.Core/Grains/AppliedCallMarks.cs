using System.Text;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Per player, the highest idempotent call an entity applied from each of the player's recent
/// client instances: one slot keyed by the server-set caller id, holding a call counter per instance.
/// </summary>
/// <remarks>
/// One number per instance is enough because a client's calls to one entity are applied in counter
/// order — the session's ordering buffer serialises them, and a resend after a lost session replays
/// the queue in counter order. Several instances are kept because a client with a persisted offline
/// queue resends under its old instance id after a restart, possibly after the player has played on
/// another device. The instance id is client-supplied, so their number is bounded per player and a
/// client can evict only its own player's marks.
/// <para>
/// An idempotent call that reaches other entities changes each of them in a separate write, so a
/// crash can leave a target changed and the called entity not. The target therefore also keeps what
/// the instance's latest such call got from it, and a repeat gets the same answers without running
/// anything. The latest call is enough: a session finishes one call on every entity before it starts
/// the next.
/// </para>
/// </remarks>
public sealed class AppliedCallMarks
{
    /// <summary>Client instances remembered per player; the least recently active is dropped past it.</summary>
    public const int MaxInstancesPerPlayer = 8;

    private const byte FormatVersionV1 = 1;
    private const byte FormatVersionV2 = 2;
    private const byte FormatVersionV3 = 3;
    private const byte FormatVersionV4 = 4;

    private struct Instance
    {
        public Guid Id;
        public long HighestCounter;
        public long LastAppliedTicks;
        public CrossCalls? CrossCalls;
    }

    // Answers given to the calls of one outer call, the instance's latest that reached this entity.
    private sealed class CrossCalls
    {
        public long OuterCounter;
        public readonly List<CrossCallRecord> Records = new(1);
    }

    /// <summary>One answer this entity gave inside a player's idempotent call to another entity.</summary>
    /// <param name="Path">Position in the outer call's tree of calls, e.g. <c>1</c> or <c>1.0</c>.</param>
    /// <param name="ArgsCrc">CRC of the arguments: a repeat that asks something else is not a repeat.</param>
    /// <param name="EntitySequence">Sequence number the call took here; 0 for a query.</param>
    /// <param name="Nested">
    /// Calls this entity made in turn. A repeat does not make them again, and the player's session
    /// still needs the sequence numbers they took.
    /// </param>
    /// <param name="MissingTargetSequences">Those of the numbers that are not in <paramref name="Nested"/>.</param>
    public readonly record struct CrossCallRecord(
        string Path, ushort MethodId, uint ArgsCrc, long EntitySequence, ReadOnlyMemory<byte> ResultBytes,
        List<CrossEntityOperationInfo>? Nested = null, MissingSequences MissingTargetSequences = MissingSequences.None);

    public enum CrossCallMatch
    {
        /// <summary>Not answered yet: run it.</summary>
        None,
        /// <summary>Answered before: return the recorded result.</summary>
        Repeat,
        /// <summary>The same place in the call tree asked something else the first time.</summary>
        Diverged,
    }

    private sealed class Slot
    {
        public readonly List<Instance> Instances = new(1);
        public long LastAppliedTicks;
        public long LastClientTimeTicks;
    }

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>The marks changed since the last <see cref="Pack"/>.</summary>
    public bool Dirty { get; private set; }

    public int Count => _slots.Count;

    /// <summary>The call was applied here and its mark is still kept.</summary>
    public bool IsApplied(string playerId, Guid clientInstanceId, long counter, long nowTicks, TimeSpan? retention)
        => counter > 0 && AppliedCounter(playerId, clientInstanceId, nowTicks, retention) >= counter;

    /// <summary>
    /// Highest applied counter of this client instance, or 0 (none, expired, unknown instance).
    /// When <paramref name="retention"/> is <c>null</c>, marks do not expire by age (used for
    /// single-owner <c>EntityScope.Private</c> entities).
    /// </summary>
    public long AppliedCounter(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
    {
        if (clientInstanceId == Guid.Empty || !_slots.TryGetValue(playerId, out var slot)) return 0;
        var index = IndexOf(slot, clientInstanceId);
        if (index < 0) return 0;
        var instance = slot.Instances[index];
        return IsExpired(instance.LastAppliedTicks, nowTicks, retention) ? 0 : instance.HighestCounter;
    }

    /// <summary>
    /// Highest effective <c>ServerTimeTicks</c> of client-originated calls by this player, or 0
    /// when none has been recorded. Shared by all the player's instances so a new instance id cannot
    /// rewind time backwards.
    /// </summary>
    public long LastClientTimeTicks(string playerId)
        => _slots.TryGetValue(playerId, out var slot) ? slot.LastClientTimeTicks : 0;

    /// <summary>
    /// Records an applied call. A new instance id (restarted client, another device) counts from
    /// its own zero and leaves the marks of the player's other recent instances in place.
    /// </summary>
    public void Record(
        string playerId,
        Guid clientInstanceId,
        long counter,
        long nowTicks,
        TimeSpan? retention,
        int maxCallers,
        long clientTimeTicks = 0)
    {
        if (!_slots.TryGetValue(playerId, out var slot))
            _slots[playerId] = slot = new Slot();

        var index = IndexOf(slot, clientInstanceId);
        if (index >= 0)
        {
            var instance = slot.Instances[index];
            // An expired mark is reported to the client as none, so the client may count from there
            // again: brought back to life, it would pass new calls for applied ones.
            if (IsExpired(instance.LastAppliedTicks, nowTicks, retention))
            {
                instance.HighestCounter = 0;
                instance.CrossCalls = null;
            }
            if (counter > instance.HighestCounter) instance.HighestCounter = counter;
            instance.LastAppliedTicks = nowTicks;
            slot.Instances[index] = instance;
            RemoveExpired(slot.Instances, nowTicks, retention);
        }
        else
        {
            RemoveExpired(slot.Instances, nowTicks, retention);
            if (slot.Instances.Count >= MaxInstancesPerPlayer)
                slot.Instances.RemoveAt(LeastRecentlyActive(slot.Instances));
            slot.Instances.Add(new Instance
            {
                Id = clientInstanceId,
                HighestCounter = counter,
                LastAppliedTicks = nowTicks,
            });
        }

        slot.LastAppliedTicks = nowTicks;
        if (clientTimeTicks > slot.LastClientTimeTicks) slot.LastClientTimeTicks = clientTimeTicks;
        Dirty = true;

        maxCallers = Math.Max(1, maxCallers);
        if (_slots.Count > maxCallers) Evict(nowTicks, retention, maxCallers);
    }

    /// <summary>
    /// Looks up the answer this entity already gave at <paramref name="path"/> inside the player's
    /// idempotent call <paramref name="outerCounter"/>.
    /// </summary>
    public CrossCallMatch FindCrossCall(
        string playerId, Guid clientInstanceId, long outerCounter, string path, ushort methodId, uint argsCrc,
        long nowTicks, TimeSpan? retention, out CrossCallRecord record)
    {
        record = default;
        if (!_slots.TryGetValue(playerId, out var slot)) return CrossCallMatch.None;
        var index = IndexOf(slot, clientInstanceId);
        if (index < 0) return CrossCallMatch.None;
        var instance = slot.Instances[index];
        if (instance.CrossCalls == null || instance.CrossCalls.OuterCounter != outerCounter
            || IsExpired(instance.LastAppliedTicks, nowTicks, retention))
            return CrossCallMatch.None;

        foreach (var candidate in instance.CrossCalls.Records)
        {
            if (candidate.Path != path) continue;
            record = candidate;
            return candidate.MethodId == methodId && candidate.ArgsCrc == argsCrc
                ? CrossCallMatch.Repeat
                : CrossCallMatch.Diverged;
        }
        return CrossCallMatch.None;
    }

    /// <summary>
    /// The answers this entity gave inside the client instance's latest idempotent call that reached
    /// it from another entity, or null (none, expired, unknown instance).
    /// </summary>
    public AppliedCrossCalls? LatestCrossCalls(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
    {
        if (!_slots.TryGetValue(playerId, out var slot)) return null;
        var index = IndexOf(slot, clientInstanceId);
        if (index < 0) return null;
        var instance = slot.Instances[index];
        if (instance.CrossCalls is not { } kept || IsExpired(instance.LastAppliedTicks, nowTicks, retention)) return null;

        var calls = new List<AppliedCrossCall>(kept.Records.Count);
        foreach (var record in kept.Records)
        {
            calls.Add(new AppliedCrossCall
            {
                Path = record.Path,
                MethodId = record.MethodId,
                ArgsCrc = record.ArgsCrc,
                ResultBytes = record.ResultBytes.ToArray(),
            });
        }
        return new AppliedCrossCalls { CallCounter = kept.OuterCounter, Calls = calls };
    }

    /// <summary>
    /// Keeps the answer given inside the player's idempotent call <paramref name="outerCounter"/>,
    /// dropping those of the instance's earlier calls. An answer to an older call than the kept one
    /// (a one-way call that arrived late) is not kept.
    /// </summary>
    public void RecordCrossCall(
        string playerId, Guid clientInstanceId, long outerCounter, in CrossCallRecord record,
        long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (_slots.TryGetValue(playerId, out var slot))
        {
            var known = IndexOf(slot, clientInstanceId);
            if (known >= 0 && slot.Instances[known].CrossCalls is { } kept && kept.OuterCounter > outerCounter
                && !IsExpired(slot.Instances[known].LastAppliedTicks, nowTicks, retention)) return;
        }

        // Counter 0 adds the instance without claiming that a direct call was applied.
        Record(playerId, clientInstanceId, 0, nowTicks, retention, maxCallers);
        if (!_slots.TryGetValue(playerId, out slot)) return;
        var index = IndexOf(slot, clientInstanceId);
        var instance = slot.Instances[index];
        if (instance.CrossCalls == null || instance.CrossCalls.OuterCounter != outerCounter)
            instance.CrossCalls = new CrossCalls { OuterCounter = outerCounter };
        var path = record.Path;
        instance.CrossCalls.Records.RemoveAll(r => r.Path == path);
        instance.CrossCalls.Records.Add(record);
        slot.Instances[index] = instance;
    }

    /// <summary>
    /// Advances a player's monotonic client-time watermark for non-idempotent client calls on an
    /// <c>[OfflineReplay]</c> entity without altering their idempotency counters.
    /// </summary>
    public void RecordClientTime(string playerId, long clientTimeTicks, long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (clientTimeTicks <= 0) return;
        if (!_slots.TryGetValue(playerId, out var slot))
            _slots[playerId] = slot = new Slot();
        else if (clientTimeTicks <= slot.LastClientTimeTicks)
            return;

        slot.LastClientTimeTicks = clientTimeTicks;
        slot.LastAppliedTicks = nowTicks;
        Dirty = true;

        maxCallers = Math.Max(1, maxCallers);
        if (_slots.Count > maxCallers) Evict(nowTicks, retention, maxCallers);
    }

    private static int IndexOf(Slot slot, Guid clientInstanceId)
    {
        for (int i = 0; i < slot.Instances.Count; i++)
            if (slot.Instances[i].Id == clientInstanceId) return i;
        return -1;
    }

    // A loop, not RemoveAll: its lambda would allocate on every idempotent call.
    private static void RemoveExpired(List<Instance> instances, long nowTicks, TimeSpan? retention)
    {
        for (int i = instances.Count - 1; i >= 0; i--)
            if (IsExpired(instances[i].LastAppliedTicks, nowTicks, retention)) instances.RemoveAt(i);
    }

    private static int LeastRecentlyActive(List<Instance> instances)
    {
        var oldest = 0;
        for (int i = 1; i < instances.Count; i++)
            if (instances[i].LastAppliedTicks < instances[oldest].LastAppliedTicks) oldest = i;
        return oldest;
    }

    private static bool IsExpired(long lastAppliedTicks, long nowTicks, TimeSpan? retention)
        => retention.HasValue && nowTicks - lastAppliedTicks > retention.Value.Ticks;

    // Runs only past the cap, so a hot shared entity does not scan its slots on every call.
    private void Evict(long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (retention.HasValue)
        {
            foreach (var playerId in _slots
                         .Where(kv => IsExpired(kv.Value.LastAppliedTicks, nowTicks, retention))
                         .Select(kv => kv.Key).ToList())
                _slots.Remove(playerId);
        }

        var excess = _slots.Count - maxCallers;
        if (excess <= 0) return;
        foreach (var playerId in _slots.OrderBy(kv => kv.Value.LastAppliedTicks).Take(excess).Select(kv => kv.Key).ToList())
            _slots.Remove(playerId);
    }

    public byte[]? Pack()
    {
        Dirty = false;
        if (_slots.Count == 0) return null;

        // An older silo reads only the versions it knows and drops the marks of any other, so the
        // oldest version able to carry the data is written: v1 has one instance per player, v2 adds
        // the client-time watermark, v3 several instances, v4 the answers given to other entities.
        var version = FormatVersionV1;
        foreach (var slot in _slots.Values)
        {
            if (slot.Instances.Exists(i => i.CrossCalls != null))
            {
                version = FormatVersionV4;
                break;
            }
            if (slot.Instances.Count > 1) version = FormatVersionV3;
            else if (slot.LastClientTimeTicks > 0 && version == FormatVersionV1) version = FormatVersionV2;
        }

        using var stream = new MemoryStream(1 + 4 + _slots.Count * 64);
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(version);
            writer.Write(_slots.Count);
            foreach (var (playerId, slot) in _slots)
            {
                writer.Write(playerId);
                if (version >= FormatVersionV3)
                {
                    writer.Write(slot.LastAppliedTicks);
                    writer.Write(slot.LastClientTimeTicks);
                    writer.Write((byte)slot.Instances.Count);
                    foreach (var instance in slot.Instances)
                    {
                        WriteInstance(writer, instance);
                        if (version == FormatVersionV4) WriteCrossCalls(writer, instance.CrossCalls);
                    }
                }
                else
                {
                    // A slot holding only a watermark has no instance.
                    WriteInstance(writer, slot.Instances.Count > 0
                        ? slot.Instances[0]
                        : new Instance { LastAppliedTicks = slot.LastAppliedTicks });
                    if (version == FormatVersionV2) writer.Write(slot.LastClientTimeTicks);
                }
            }
        }
        return stream.ToArray();
    }

    private static void WriteInstance(BinaryWriter writer, in Instance instance)
    {
        Span<byte> guid = stackalloc byte[16];
        instance.Id.TryWriteBytes(guid);
        writer.Write(guid);
        writer.Write(instance.HighestCounter);
        writer.Write(instance.LastAppliedTicks);
    }

    private static void WriteCrossCalls(BinaryWriter writer, CrossCalls? calls)
    {
        writer.Write(calls?.Records.Count ?? 0);
        if (calls == null || calls.Records.Count == 0) return;
        writer.Write(calls.OuterCounter);
        foreach (var record in calls.Records)
        {
            writer.Write(record.Path);
            writer.Write(record.MethodId);
            writer.Write(record.ArgsCrc);
            writer.Write(record.EntitySequence);
            WriteBytes(writer, record.ResultBytes);
            writer.Write((byte)record.MissingTargetSequences);
            writer.Write(record.Nested?.Count ?? 0);
            if (record.Nested == null) continue;
            foreach (var nested in record.Nested)
            {
                writer.Write(nested.EntityId);
                writer.Write(nested.StateTypeId);
                writer.Write(nested.MethodId);
                writer.Write(nested.EntitySequenceNumber);
                WriteBytes(writer, nested.ResultBytes);
            }
        }
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlyMemory<byte> bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes.Span);
    }

    private static byte[] ReadBytes(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        // Checked before the read: a damaged length would allocate that much first.
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position) throw new EndOfStreamException();
        return reader.ReadBytes(length);
    }

    private static CrossCalls? ReadCrossCalls(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count == 0) return null;
        if (count < 0) throw new FormatException();
        var calls = new CrossCalls { OuterCounter = reader.ReadInt64() };
        for (int i = 0; i < count; i++)
        {
            var path = reader.ReadString();
            var methodId = reader.ReadUInt16();
            var argsCrc = reader.ReadUInt32();
            var sequence = reader.ReadInt64();
            var result = ReadBytes(reader);
            var missing = (MissingSequences)reader.ReadByte();
            var nestedCount = reader.ReadInt32();
            if (nestedCount < 0) throw new FormatException();
            List<CrossEntityOperationInfo>? nested = null;
            for (int n = 0; n < nestedCount; n++)
            {
                (nested ??= new List<CrossEntityOperationInfo>()).Add(new CrossEntityOperationInfo
                {
                    EntityId = reader.ReadString(),
                    StateTypeId = reader.ReadUInt16(),
                    MethodId = reader.ReadUInt16(),
                    EntitySequenceNumber = reader.ReadInt64(),
                    ResultBytes = ReadBytes(reader),
                });
            }
            calls.Records.Add(new CrossCallRecord(path, methodId, argsCrc, sequence, result, nested, missing));
        }
        return calls;
    }

    private static Instance ReadInstance(BinaryReader reader)
    {
        var guidBytes = reader.ReadBytes(16);
        if (guidBytes.Length != 16) throw new EndOfStreamException();
        return new Instance
        {
            Id = new Guid(guidBytes),
            HighestCounter = reader.ReadInt64(),
            LastAppliedTicks = reader.ReadInt64(),
        };
    }

    /// <summary>
    /// Reads packed marks (v1–v4). An unknown format or a damaged record yields no marks: losing
    /// them costs only the protection against a duplicate resend, never the entity.
    /// </summary>
    public static AppliedCallMarks Unpack(byte[]? bytes)
    {
        var marks = new AppliedCallMarks();
        if (bytes == null || bytes.Length == 0) return marks;
        var version = bytes[0];
        if (version is < FormatVersionV1 or > FormatVersionV4) return marks;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1), Encoding.UTF8);
            var count = reader.ReadInt32();
            // Smallest slot, with an empty player id: v1 guid + two longs, v2 one long more,
            // v3 and v4 two longs and an instance count of zero.
            var minSlotBytes = version switch { FormatVersionV1 => 33, FormatVersionV2 => 41, _ => 18 };
            if (count < 0 || count > (bytes.Length - 5) / minSlotBytes) return marks;
            for (int i = 0; i < count; i++)
            {
                var playerId = reader.ReadString();
                var slot = new Slot();
                if (version >= FormatVersionV3)
                {
                    slot.LastAppliedTicks = reader.ReadInt64();
                    slot.LastClientTimeTicks = reader.ReadInt64();
                    var instances = reader.ReadByte();
                    for (int n = 0; n < instances; n++)
                    {
                        var instance = ReadInstance(reader);
                        if (version == FormatVersionV4) instance.CrossCalls = ReadCrossCalls(reader);
                        slot.Instances.Add(instance);
                    }
                }
                else
                {
                    var instance = ReadInstance(reader);
                    slot.LastAppliedTicks = instance.LastAppliedTicks;
                    if (instance.Id != Guid.Empty) slot.Instances.Add(instance);
                    if (version == FormatVersionV2) slot.LastClientTimeTicks = reader.ReadInt64();
                }
                marks._slots[playerId] = slot;
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or OverflowException)
        {
            // EndOfStreamException is an IOException; a damaged length prefix surfaces as the others.
            marks._slots.Clear();
        }
        marks.Dirty = false;
        return marks;
    }
}
