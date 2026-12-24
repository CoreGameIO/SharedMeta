using SharedMeta.Core.Transport;
using SharedMeta.Transport.HttpPolling;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Which poll gets a message when sessions replace each other on one polling connection.</summary>
public class PollingQueueTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private readonly HttpPollingBroadcastSender _queue = new();
    private readonly Guid _first = Guid.NewGuid(), _second = Guid.NewGuid();

    public PollingQueueTests() => Open(_first);

    [Fact(Timeout = 20_000)]
    public async Task MessagesDuringAHandshake_AreForThePollOfTheNewSession()
    {
        var old = Poll(_first, Long);
        var begun = _queue.BeginHandshake();
        _queue.SendSessionTerminated("new");
        Assert.Null((await Poll(_first, Short)).SessionTerminated);
        Assert.Null((await Poll(null, Short)).SessionTerminated);

        _queue.EndHandshake(begun, _second);

        Assert.Null((await old.WaitAsync(Long / 3)).SessionTerminated);
        Assert.Equal("new", (await Poll(_second, Long)).SessionTerminated);
    }

    [Fact(Timeout = 20_000)]
    public async Task MessagesNotTakenBeforeANewSession_AreDropped()
    {
        _queue.SendEntityDeactivating("old");
        var begun = _queue.BeginHandshake();
        _queue.SendEntityDeactivating("new");
        _queue.EndHandshake(begun, _second);

        Assert.Equal(["new"], (await Poll(_second, Long)).DeactivatingEntities!);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumedOrFailedHandshake_KeepsTheMessagesAndThePoll(bool resumed)
    {
        var waiting = Poll(_first, Long);
        var begun = _queue.BeginHandshake();
        _queue.SendEntityDeactivating("kept");
        Assert.False(waiting.IsCompleted);

        _queue.EndHandshake(begun, resumed ? _first : null);

        Assert.Equal(["kept"], (await waiting).DeactivatingEntities!);
    }

    [Fact(Timeout = 20_000)]
    public async Task PollOfAReplacedSession_ThatComesLate_WaitsAndTakesNothing()
    {
        Open(_second);
        _queue.SendSessionTerminated("new");

        var late = Poll(_first, Long);
        await Task.Delay(Short);
        Assert.False(late.IsCompleted);
        Assert.Equal("new", (await Poll(_second, Long)).SessionTerminated);
        Assert.Null((await Poll(_first, Short)).SessionTerminated);
    }

    private void Open(Guid session) => _queue.EndHandshake(_queue.BeginHandshake(), session);

    private Task<PollResponse> Poll(Guid? session, TimeSpan timeout)
        => _queue.WaitForMessagesAsync(session, timeout, CancellationToken.None);
}
