using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Session;

/// <summary>
/// The packets sent to the client that it has not acknowledged: for a resume, which asks for those it
/// missed, and for a request sent again, which gets its first answer.
/// </summary>
internal sealed class SentPackets
{
    private const int MaxCount = 1000;

    // The list of the persisted state, in the order of sequence numbers.
    private readonly List<SessionResponse> _packets;

    // The packet that answers a request. Built when first asked for: an activation gets the list
    // without it. An entry for a packet that is gone would return an answer the client has already
    // acknowledged, a missing one would run the call again.
    private Dictionary<long, SessionResponse>? _byRequestId;

    public SentPackets(List<SessionResponse> packets) => _packets = packets;

    public int Count => _packets.Count;

    public void Add(SessionResponse packet)
    {
        _packets.Add(packet);
        if (_byRequestId != null) Index(_byRequestId, packet);
    }

    public bool TryFindAnswer(long requestId, out SessionResponse packet)
    {
        packet = null!;
        if (_packets.Count == 0) return false;
        if (_byRequestId == null)
        {
            _byRequestId = new Dictionary<long, SessionResponse>();
            foreach (var sent in _packets) Index(_byRequestId, sent);
        }
        return _byRequestId.TryGetValue(requestId, out packet!);
    }

    public List<SessionResponse> After(long sequence) => _packets.FindAll(p => p.SequenceNumber > sequence);

    /// <returns>How many were dropped.</returns>
    public int DropAcknowledged(long sequence)
    {
        var count = 0;
        while (count < _packets.Count && _packets[count].SequenceNumber <= sequence) count++;
        DropOldest(count);
        return count;
    }

    /// <summary>Drops the older half when a client that never acknowledges has let too many gather.</summary>
    /// <returns>How many were dropped.</returns>
    public int DropExcess()
    {
        if (_packets.Count <= MaxCount) return 0;
        var count = _packets.Count - MaxCount / 2;
        DropOldest(count);
        return count;
    }

    public void Clear()
    {
        _packets.Clear();
        _byRequestId = null;
    }

    private void DropOldest(int count)
    {
        if (count == 0) return;
        if (_byRequestId != null)
        {
            for (int i = 0; i < count; i++)
            {
                foreach (var op in _packets[i].Operations)
                    if (op.RequestId > 0 && _byRequestId.TryGetValue(op.RequestId, out var indexed) && ReferenceEquals(indexed, _packets[i]))
                        _byRequestId.Remove(op.RequestId);
            }
        }
        _packets.RemoveRange(0, count);
    }

    private static void Index(Dictionary<long, SessionResponse> index, SessionResponse packet)
    {
        foreach (var op in packet.Operations)
            if (op.RequestId > 0) index.TryAdd(op.RequestId, packet);
    }
}
