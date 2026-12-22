using System.Text;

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
/// </remarks>
public sealed class AppliedCallMarks
{
    /// <summary>Client instances remembered per player; the least recently active is dropped past it.</summary>
    public const int MaxInstancesPerPlayer = 8;

    private const byte FormatVersionV1 = 1;
    private const byte FormatVersionV2 = 2;
    private const byte FormatVersionV3 = 3;

    private struct Instance
    {
        public Guid Id;
        public long HighestCounter;
        public long LastAppliedTicks;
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
            if (counter > instance.HighestCounter) instance.HighestCounter = counter;
            instance.LastAppliedTicks = nowTicks;
            slot.Instances[index] = instance;
        }
        else
        {
            slot.Instances.RemoveAll(i => IsExpired(i.LastAppliedTicks, nowTicks, retention));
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
        // the client-time watermark, v3 several instances.
        var version = FormatVersionV1;
        foreach (var slot in _slots.Values)
        {
            if (slot.Instances.Count > 1)
            {
                version = FormatVersionV3;
                break;
            }
            if (slot.LastClientTimeTicks > 0) version = FormatVersionV2;
        }

        using var stream = new MemoryStream(1 + 4 + _slots.Count * 64);
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(version);
            writer.Write(_slots.Count);
            foreach (var (playerId, slot) in _slots)
            {
                writer.Write(playerId);
                if (version == FormatVersionV3)
                {
                    writer.Write(slot.LastAppliedTicks);
                    writer.Write(slot.LastClientTimeTicks);
                    writer.Write((byte)slot.Instances.Count);
                    foreach (var instance in slot.Instances) WriteInstance(writer, instance);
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
    /// Reads packed marks (v1–v3). An unknown format or a damaged record yields no marks: losing
    /// them costs only the protection against a duplicate resend, never the entity.
    /// </summary>
    public static AppliedCallMarks Unpack(byte[]? bytes)
    {
        var marks = new AppliedCallMarks();
        if (bytes == null || bytes.Length == 0) return marks;
        var version = bytes[0];
        if (version is not (FormatVersionV1 or FormatVersionV2 or FormatVersionV3)) return marks;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1), Encoding.UTF8);
            var count = reader.ReadInt32();
            // Smallest slot, with an empty player id: v1 guid + two longs, v2 one long more,
            // v3 two longs and an instance count of zero.
            var minSlotBytes = version switch { FormatVersionV1 => 33, FormatVersionV2 => 41, _ => 18 };
            if (count < 0 || count > (bytes.Length - 5) / minSlotBytes) return marks;
            for (int i = 0; i < count; i++)
            {
                var playerId = reader.ReadString();
                var slot = new Slot();
                if (version == FormatVersionV3)
                {
                    slot.LastAppliedTicks = reader.ReadInt64();
                    slot.LastClientTimeTicks = reader.ReadInt64();
                    var instances = reader.ReadByte();
                    for (int n = 0; n < instances; n++) slot.Instances.Add(ReadInstance(reader));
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
