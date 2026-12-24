using System.Collections.Concurrent;
using SharedMeta.Core.Transport;
using SharedMeta.Transport.HttpPolling;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The rules of a polling connection, whatever HTTP client is under it: when the client is told that it
/// is offline, and that no message is lost or taken for one of another session.
/// </summary>
public class LongPollingConnectionTests
{
    [Fact(Timeout = 20_000)]
    public async Task FailedPoll_IsReportedOnce_AndPollingGoesOn()
    {
        using var c = await Scripted.InSessionAsync();
        var poll = await c.NextPollAsync();
        poll.Fail(new HttpRequestException("network"));
        // A timeout of the HTTP client, not a stop asked for by the connection.
        (await c.NextPollAsync()).Fail(new OperationCanceledException());
        Assert.Equal("reconnecting", await c.NextEventAsync());

        (await c.NextPollAsync()).Answer(new PollResponse { Broadcasts = [Batch(1)] });
        Assert.Equal("reconnected", await c.NextEventAsync());
        Assert.Equal("batch 1", await c.NextEventAsync());
        await c.NextPollAsync();
        c.AssertNoEvents();
    }

    [Fact(Timeout = 20_000)]
    public async Task HandlerThatThrows_DoesNotTakeTheOtherMessagesWithIt()
    {
        using var c = await Scripted.InSessionAsync();
        c.OnNotice += _ => throw new InvalidOperationException("notice handler");
        c.OnBatch += r => { if (r.SequenceNumber == 1) throw new InvalidOperationException("batch handler"); };

        (await c.NextPollAsync()).Answer(new PollResponse
        {
            Notices = [new SessionNotice()],
            Broadcasts = [Batch(1), Batch(2)],
            SessionTerminated = "over",
        });

        Assert.Equal(["notice", "batch 1", "batch 2", "terminated over"], await c.NextEventsAsync(4));
        await c.NextPollAsync();
    }

    [Fact(Timeout = 20_000)]
    public async Task Gone_ClosesTheConnectionOnce()
    {
        using var c = await Scripted.InSessionAsync();
        var poll = await c.NextPollAsync();
        var request = new TaskCompletionSource<object?>();
        c.On("/rpc", _ => request.Task);
        var calls = new[] { c.RpcCallAsync(new RpcCallRequest()), c.RpcCallAsync(new RpcCallRequest()) };

        request.SetException(c.Gone());
        foreach (var call in calls) await Assert.ThrowsAnyAsync<IOException>(() => call);
        poll.Fail(c.Gone());

        Assert.Equal("disconnected ServerDisconnect", await c.NextEventAsync());
        Assert.False(c.IsConnected);
        await c.AssertNoMorePollsAsync();
        c.AssertNoEvents();
    }

    [Fact(Timeout = 20_000)]
    public async Task GracefulDisconnect_KeepsTheConnection_UnderAnotherId()
    {
        using var c = await Scripted.InSessionAsync();
        var (poll, id) = (await c.NextPollAsync(), c.ConnectionId);
        var request = new TaskCompletionSource<object?>();
        c.On("/rpc", _ => request.Task);
        var call = c.RpcCallAsync(new RpcCallRequest());

        await c.GracefulDisconnectAsync();
        Assert.Equal(id, Assert.Single(c.Sent, s => s.Path == "/graceful-disconnect").Id);
        Assert.NotEqual(id, c.ConnectionId);

        // The server forgot the old id, which says nothing about the new one.
        poll.Fail(c.Gone());
        request.SetException(c.Gone());
        await Assert.ThrowsAnyAsync<IOException>(() => call);
        Assert.True(c.IsConnected);

        await c.SessionConnectAsync("player");
        Assert.Equal(c.ConnectionId, (await c.NextPollAsync()).Id);
        c.AssertNoEvents();
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollOfTheHandshakeBefore_HandsOverWhatBelongsToThisSession(bool newSession)
    {
        using var c = await Scripted.InSessionAsync();
        var before = await c.NextPollAsync();
        c.NewSession = newSession;
        await c.SessionConnectAsync("player");
        await c.NextPollAsync();

        before.Answer(new PollResponse { Broadcasts = [Batch(1)], SessionTerminated = "over" });

        if (!newSession) Assert.Equal("batch 1", await c.NextEventAsync());
        Assert.Equal("terminated over", await c.NextEventAsync());
        await c.AssertNoMorePollsAsync();
        c.AssertNoEvents();
    }

    [Fact(Timeout = 20_000)]
    public async Task PollOfTheHandshakeBefore_SaysNothingAboutTheConnection()
    {
        using var c = await Scripted.InSessionAsync();
        var before = await c.NextPollAsync();
        await c.SessionConnectAsync("player");
        await c.NextPollAsync();

        before.Fail(new HttpRequestException("network"));

        await c.AssertNoMorePollsAsync();
        c.AssertNoEvents();
        Assert.True(c.IsConnected);
    }

    [Fact(Timeout = 20_000)]
    public async Task Disconnect_StopsPolling_AndIsNotReported()
    {
        using var c = await Scripted.InSessionAsync();
        var poll = await c.NextPollAsync();

        await c.DisconnectAsync();
        poll.Answer(new PollResponse { Broadcasts = [Batch(1)] });

        await c.AssertNoMorePollsAsync();
        c.AssertNoEvents();
        Assert.False(c.IsConnected);
        Assert.Single(c.Sent, s => s.Path == "/disconnect");
        await c.ConnectAsync();
        await c.SessionConnectAsync("player");
        await c.NextPollAsync();
    }

    [Fact(Timeout = 20_000)]
    public async Task Dispose_LeavesNothingConnected()
    {
        using var c = await Scripted.InSessionAsync();
        var poll = await c.NextPollAsync();

        c.Dispose();
        poll.Answer(new PollResponse { Broadcasts = [Batch(1)] });

        Assert.False(c.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SessionConnectAsync("player"));
        await c.AssertNoMorePollsAsync();
        c.AssertNoEvents();
    }

    [Fact(Timeout = 20_000)]
    public async Task HandshakeRejectedBeforeTheEndpoint_AsksForAToken()
    {
        using var c = new Scripted();
        await c.ConnectAsync();
        c.On("/session-connect", r =>
        {
            Assert.True(r.AcceptsUnauthorized);
            return Task.FromResult<object?>(null);
        });

        var result = await c.SessionConnectAsync("player");

        Assert.False(result.Success);
        Assert.Contains("401", result.Error);
        await c.AssertNoMorePollsAsync();
    }

    [Fact(Timeout = 20_000)]
    public async Task CallsNeedAConnectionAndASession()
    {
        using var c = new Scripted();
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SessionConnectAsync("player"));
        Assert.Throws<InvalidOperationException>(() => { _ = c.SignalCallAsync(new SignalCallRequest()); });

        await c.ConnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.ConnectAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.RpcCallAsync(new RpcCallRequest()));
        Assert.Empty(c.Sent);
    }

    [Fact(Timeout = 20_000)]
    public async Task LostSignal_DoesNotFailTheCaller()
    {
        using var c = await Scripted.InSessionAsync();
        c.On("/signal", _ => throw new HttpRequestException("network"));
        await c.SignalCallAsync(new SignalCallRequest());
        c.AssertNoEvents();
    }

    private static SessionResponse Batch(long sequence) => new()
    {
        SequenceNumber = sequence,
        Operations = [new SessionOp()],
    };

    private sealed class Scripted : LongPollingConnection
    {
        public sealed class Poll(string id, CancellationToken ct)
        {
            private readonly TaskCompletionSource<PollResponse?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public string Id => id;
            public CancellationToken Cancelled => ct;
            public Task<PollResponse?> Result => _result.Task;
            public void Answer(PollResponse response) => _result.SetResult(response);
            public void Fail(Exception exception) => _result.SetException(exception);
        }

        public readonly record struct Request(string Path, string Id, bool AcceptsUnauthorized);

        private readonly BlockingCollection<Poll> _polls = new();
        private readonly BlockingCollection<string> _events = new();
        private readonly ConcurrentDictionary<string, Func<Request, Task<object?>>> _answers = new();
        private readonly ConcurrentQueue<Request> _sent = new();

        public bool NewSession = true;
        public IReadOnlyList<Request> Sent => _sent.ToArray();

        public Scripted() : base("Scripted")
        {
            OnBatch += r => _events.Add($"batch {r.SequenceNumber}");
            OnNotice += _ => _events.Add("notice");
            OnSessionTerminated += r => _events.Add($"terminated {r}");
            OnReconnecting += () => _events.Add("reconnecting");
            OnReconnected += () => _events.Add("reconnected");
            OnDisconnected += r => _events.Add($"disconnected {r}");
        }

        public static async Task<Scripted> InSessionAsync()
        {
            var c = new Scripted();
            await c.ConnectAsync();
            Assert.True((await c.SessionConnectAsync("player")).Success);
            return c;
        }

        public Exception Gone() => new GoneException();
        public void On(string path, Func<Request, Task<object?>> answer) => _answers[path] = answer;

        public Task<Poll> NextPollAsync() => Take(_polls, "poll");
        public Task<string> NextEventAsync() => Take(_events, "event");

        public async Task<string[]> NextEventsAsync(int count)
        {
            var events = new string[count];
            for (var i = 0; i < count; i++) events[i] = await NextEventAsync();
            return events;
        }

        public async Task AssertNoMorePollsAsync()
        {
            await Task.Delay(100);
            Assert.False(_polls.TryTake(out _), "Another poll was sent");
        }

        public void AssertNoEvents() => Assert.Empty(_events);

        private static Task<T> Take<T>(BlockingCollection<T> from, string what)
            => Task.Run(() => from.TryTake(out var item, TimeSpan.FromSeconds(5)) ? item : throw new TimeoutException($"No {what}"));

        protected override (TimeSpan Initial, TimeSpan Max) RetryDelays => (TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));

        protected override async Task<TResponse?> SendAsync<TResponse>(PollingRequest request, CancellationToken ct) where TResponse : class
        {
            if (request.IsPoll)
            {
                var poll = new Poll(request.ConnectionId, ct);
                _polls.Add(poll);
                return (TResponse?)(object?)await poll.Result;
            }

            var sent = new Request(request.Path, request.ConnectionId, request.AcceptsUnauthorized);
            _sent.Enqueue(sent);
            if (_answers.TryGetValue(request.Path, out var answer)) return (TResponse?)await answer(sent);
            return request.Path == "/session-connect"
                ? (TResponse)(object)new SessionConnectResponse { Success = true, SessionId = Guid.NewGuid(), IsNewSession = NewSession }
                : Activator.CreateInstance<TResponse>();
        }
    }
}
