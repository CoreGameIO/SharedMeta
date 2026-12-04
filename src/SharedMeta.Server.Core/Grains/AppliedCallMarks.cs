using System.Text;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Per player, the highest idempotent call an entity applied: one slot keyed by the server-set
/// caller id, holding the client process it came from and that process's call counter.
/// </summary>
/// <remarks>
/// One number per player is enough because a client's calls to one entity are applied in counter
/// order — the session's ordering buffer serialises them, and a resend after a lost session replays
/// the queue in counter order. Keying by player rather than by the client-supplied instance id keeps
/// a player to one slot however often its app restarts, and lets no client evict another's mark.
/// </remarks>
public sealed class AppliedCallMarks
{
    private const byte FormatVersion = 1;

    private struct Slot
    {
        public Guid ClientInstanceId;
        public long HighestCounter;
        public long LastAppliedTicks;
    }

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>The marks changed since the last <see cref="Pack"/>.</summary>
    public bool Dirty { get; private set; }

    public int Count => _slots.Count;

    /// <summary>The call was applied here and its mark is still kept.</summary>
    public bool IsApplied(string playerId, Guid clientInstanceId, long counter, long nowTicks, TimeSpan retention)
        => counter > 0 && AppliedCounter(playerId, clientInstanceId, nowTicks, retention) >= counter;

    /// <summary>Highest applied counter of this client instance, or 0 (none, expired, another instance).</summary>
    public long AppliedCounter(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan retention)
    {
        if (clientInstanceId == Guid.Empty || !_slots.TryGetValue(playerId, out var slot)) return 0;
        if (slot.ClientInstanceId != clientInstanceId) return 0;
        if (nowTicks - slot.LastAppliedTicks > retention.Ticks) return 0;
        return slot.HighestCounter;
    }

    /// <summary>
    /// Records an applied call. A different instance id means the player's client restarted: its
    /// old queue died with the process, so the slot starts over for the new one.
    /// </summary>
    public void Record(string playerId, Guid clientInstanceId, long counter, long nowTicks, TimeSpan retention, int maxCallers)
    {
        maxCallers = Math.Max(1, maxCallers);
        if (_slots.TryGetValue(playerId, out var slot) && slot.ClientInstanceId == clientInstanceId)
        {
            if (counter > slot.HighestCounter) slot.HighestCounter = counter;
            slot.LastAppliedTicks = nowTicks;
        }
        else
        {
            slot = new Slot { ClientInstanceId = clientInstanceId, HighestCounter = counter, LastAppliedTicks = nowTicks };
        }
        _slots[playerId] = slot;
        Dirty = true;

        if (_slots.Count > maxCallers) Evict(nowTicks, retention, maxCallers);
    }

    // Runs only past the cap, so a hot shared entity does not scan its slots on every call.
    private void Evict(long nowTicks, TimeSpan retention, int maxCallers)
    {
        List<string>? drop = null;
        foreach (var (playerId, slot) in _slots)
        {
            if (nowTicks - slot.LastAppliedTicks > retention.Ticks)
                (drop ??= new List<string>()).Add(playerId);
        }
        if (drop != null)
            foreach (var playerId in drop) _slots.Remove(playerId);

        var excess = _slots.Count - maxCallers;
        if (excess <= 0) return;
        foreach (var playerId in _slots.OrderBy(kv => kv.Value.LastAppliedTicks).Take(excess).Select(kv => kv.Key).ToList())
            _slots.Remove(playerId);
    }

    public byte[]? Pack()
    {
        Dirty = false;
        if (_slots.Count == 0) return null;

        using var stream = new MemoryStream(1 + 4 + _slots.Count * 48);
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(FormatVersion);
            writer.Write(_slots.Count);
            Span<byte> guid = stackalloc byte[16];
            foreach (var (playerId, slot) in _slots)
            {
                writer.Write(playerId);
                slot.ClientInstanceId.TryWriteBytes(guid);
                writer.Write(guid);
                writer.Write(slot.HighestCounter);
                writer.Write(slot.LastAppliedTicks);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Reads packed marks. An unknown format or a damaged record yields no marks: losing them costs
    /// only the protection against a duplicate resend, never the entity.
    /// </summary>
    public static AppliedCallMarks Unpack(byte[]? bytes)
    {
        var marks = new AppliedCallMarks();
        if (bytes == null || bytes.Length == 0 || bytes[0] != FormatVersion) return marks;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1), Encoding.UTF8);
            var count = reader.ReadInt32();
            // Each slot takes at least 33 bytes (empty id + guid + two longs).
            if (count < 0 || count > (bytes.Length - 5) / 33) return marks;
            for (int i = 0; i < count; i++)
            {
                var playerId = reader.ReadString();
                var guidBytes = reader.ReadBytes(16);
                if (guidBytes.Length != 16) throw new EndOfStreamException();
                var counter = reader.ReadInt64();
                var ticks = reader.ReadInt64();
                marks._slots[playerId] = new Slot { ClientInstanceId = new Guid(guidBytes), HighestCounter = counter, LastAppliedTicks = ticks };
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
