using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Session;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class SentPacketsTests
{
    private readonly List<SessionResponse> _stored = new();
    private readonly SentPackets _sent;

    public SentPacketsTests() => _sent = new SentPackets(_stored);

    private static SessionResponse Packet(long sequence, params long[] requestIds) => new()
    {
        SequenceNumber = sequence,
        Operations = requestIds.Select(id => new SessionOp { EntityId = "e", RequestId = id }).ToList(),
    };

    [Fact]
    public void Answer_IsFoundUntilItIsAcknowledged()
    {
        _sent.Add(Packet(1, 0, 10));
        Assert.True(_sent.TryFindAnswer(10, out var found));
        Assert.Equal(1, found.SequenceNumber);
        // After the index was built.
        _sent.Add(Packet(2, 11, 12));
        Assert.True(_sent.TryFindAnswer(12, out found));
        Assert.Equal(2, found.SequenceNumber);

        Assert.Equal(1, _sent.DropAcknowledged(1));
        Assert.False(_sent.TryFindAnswer(10, out _));
        Assert.True(_sent.TryFindAnswer(11, out _));
        Assert.False(_sent.TryFindAnswer(0, out _));
        Assert.Equal(0, _sent.DropAcknowledged(1));
    }

    [Fact]
    public void PacketsOfAnEarlierActivation_AreFoundToo()
    {
        var restored = new SentPackets(new List<SessionResponse> { Packet(4, 40), Packet(5, 50) });
        Assert.True(restored.TryFindAnswer(50, out var found));
        Assert.Equal(5, found.SequenceNumber);
        Assert.Equal(new long[] { 5 }, restored.After(4).Select(p => p.SequenceNumber));
    }

    [Fact]
    public void ChangesReachTheStoredList()
    {
        _sent.Add(Packet(1));
        _sent.Add(Packet(2));
        Assert.Equal(new long[] { 1, 2 }, _stored.Select(p => p.SequenceNumber));
        _sent.Clear();
        Assert.Empty(_stored);
    }

    [Fact]
    public void ClientThatNeverAcknowledges_KeepsTheNewestHalf()
    {
        for (var i = 1; i <= 1000; i++) _sent.Add(Packet(i, i));
        Assert.Equal(0, _sent.DropExcess());

        _sent.TryFindAnswer(1, out _);
        _sent.Add(Packet(1001, 1001));
        Assert.Equal(501, _sent.DropExcess());

        Assert.Equal(500, _sent.Count);
        Assert.False(_sent.TryFindAnswer(501, out _));
        Assert.True(_sent.TryFindAnswer(502, out _));
        Assert.Equal(500, _sent.After(0).Count);
    }
}
