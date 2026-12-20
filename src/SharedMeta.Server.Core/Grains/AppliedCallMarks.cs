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
    private const byte FormatVersionV1 = 1;
    private const byte FormatVersion = 2;

    private struct Slot
    {
        public Guid ClientInstanceId;
        public long HighestCounter;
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
    /// Highest applied counter of this client instance, or 0 (none, expired, another instance).
    /// When <paramref name="retention"/> is <c>null</c>, marks do not expire by age (used for
    /// single-owner <c>EntityScope.Private</c> entities).
    /// </summary>
    public long AppliedCounter(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
    {
        if (clientInstanceId == Guid.Empty || !_slots.TryGetValue(playerId, out var slot)) return 0;
        if (slot.ClientInstanceId != clientInstanceId) return 0;
        if (retention.HasValue && nowTicks - slot.LastAppliedTicks > retention.Value.Ticks) return 0;
        return slot.HighestCounter;
    }

    /// <summary>
    /// Highest effective <c>ServerTimeTicks</c> of client-originated calls by this player, or 0
    /// when none has been recorded. Preserved across client restarts so a new instance id cannot
    /// rewind time backwards.
    /// </summary>
    public long LastClientTimeTicks(string playerId)
        => _slots.TryGetValue(playerId, out var slot) ? slot.LastClientTimeTicks : 0;

    /// <summary>
    /// Records an applied call. A different instance id means the player's client restarted: its
    /// old queue died with the process, so the counter starts over for the new one while preserving
    /// the player's monotonic <see cref="LastClientTimeTicks"/> watermark.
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
        maxCallers = Math.Max(1, maxCallers);
        if (_slots.TryGetValue(playerId, out var slot) && slot.ClientInstanceId == clientInstanceId)
        {
            if (counter > slot.HighestCounter) slot.HighestCounter = counter;
            slot.LastAppliedTicks = nowTicks;
            if (clientTimeTicks > slot.LastClientTimeTicks) slot.LastClientTimeTicks = clientTimeTicks;
        }
        else
        {
            var prevClientTime = slot.LastClientTimeTicks;
            slot = new Slot
            {
                ClientInstanceId = clientInstanceId,
                HighestCounter = counter,
                LastAppliedTicks = nowTicks,
                LastClientTimeTicks = Math.Max(prevClientTime, clientTimeTicks),
            };
        }
        _slots[playerId] = slot;
        Dirty = true;

        if (_slots.Count > maxCallers) Evict(nowTicks, retention, maxCallers);
    }

    /// <summary>
    /// Advances a player's monotonic client-time watermark for non-idempotent client calls on an
    /// <c>[OfflineReplay]</c> entity without altering their idempotency counter.
    /// </summary>
    public void RecordClientTime(string playerId, long clientTimeTicks, long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (clientTimeTicks <= 0) return;
        maxCallers = Math.Max(1, maxCallers);
        if (_slots.TryGetValue(playerId, out var slot))
        {
            if (clientTimeTicks <= slot.LastClientTimeTicks) return;
            slot.LastClientTimeTicks = clientTimeTicks;
            slot.LastAppliedTicks = nowTicks;
            _slots[playerId] = slot;
            Dirty = true;
            return;
        }

        _slots[playerId] = new Slot
        {
            ClientInstanceId = Guid.Empty,
            HighestCounter = 0,
            LastAppliedTicks = nowTicks,
            LastClientTimeTicks = clientTimeTicks,
        };
        Dirty = true;

        if (_slots.Count > maxCallers) Evict(nowTicks, retention, maxCallers);
    }

    // Runs only past the cap, so a hot shared entity does not scan its slots on every call.
    private void Evict(long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (retention.HasValue)
        {
            List<string>? drop = null;
            foreach (var (playerId, slot) in _slots)
            {
                if (nowTicks - slot.LastAppliedTicks > retention.Value.Ticks)
                    (drop ??= new List<string>()).Add(playerId);
            }
            if (drop != null)
                foreach (var playerId in drop) _slots.Remove(playerId);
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

        // Rolling-deploy compatibility: emit v1 whenever no slot carries a LastClientTimeTicks
        // watermark (i.e. all entities without [OfflineReplay]), so older 0.55 silos still read
        // their idempotency marks intact during rollout or rollback.
        bool writeV2 = false;
        foreach (var slot in _slots.Values)
        {
            if (slot.LastClientTimeTicks > 0)
            {
                writeV2 = true;
                break;
            }
        }

        byte version = writeV2 ? FormatVersion : FormatVersionV1;
        using var stream = new MemoryStream(1 + 4 + _slots.Count * (writeV2 ? 56 : 48));
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(version);
            writer.Write(_slots.Count);
            Span<byte> guid = stackalloc byte[16];
            foreach (var (playerId, slot) in _slots)
            {
                writer.Write(playerId);
                slot.ClientInstanceId.TryWriteBytes(guid);
                writer.Write(guid);
                writer.Write(slot.HighestCounter);
                writer.Write(slot.LastAppliedTicks);
                if (writeV2) writer.Write(slot.LastClientTimeTicks);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Reads packed marks (v1 or v2). An unknown format or a damaged record yields no marks: losing
    /// them costs only the protection against a duplicate resend, never the entity.
    /// </summary>
    public static AppliedCallMarks Unpack(byte[]? bytes)
    {
        var marks = new AppliedCallMarks();
        if (bytes == null || bytes.Length == 0) return marks;
        var version = bytes[0];
        if (version != FormatVersionV1 && version != FormatVersion) return marks;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, 1, bytes.Length - 1), Encoding.UTF8);
            var count = reader.ReadInt32();
            // Each v1 slot takes at least 33 bytes (empty id + guid + two longs); v2 takes 41 (+ LastClientTimeTicks).
            var minSlotBytes = version == FormatVersionV1 ? 33 : 41;
            if (count < 0 || count > (bytes.Length - 5) / minSlotBytes) return marks;
            for (int i = 0; i < count; i++)
            {
                var playerId = reader.ReadString();
                var guidBytes = reader.ReadBytes(16);
                if (guidBytes.Length != 16) throw new EndOfStreamException();
                var counter = reader.ReadInt64();
                var ticks = reader.ReadInt64();
                var lastClientTimeTicks = version == FormatVersion ? reader.ReadInt64() : 0;
                marks._slots[playerId] = new Slot
                {
                    ClientInstanceId = new Guid(guidBytes),
                    HighestCounter = counter,
                    LastAppliedTicks = ticks,
                    LastClientTimeTicks = lastClientTimeTicks,
                };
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
