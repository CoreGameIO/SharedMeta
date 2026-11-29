using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A Server-mode call replays its reply locally in the caller's continuation. Under a
/// SynchronizationContext (Unity's main thread) that continuation is posted and runs later; when
/// the reply is delivered by another thread (a push, or the thread that filled the gap in front
/// of it), a broadcast the server sequenced after the reply must still wait for that replay.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ServerReplayOrderTests
{
    private readonly TestClusterFixture _fixture;

    public ServerReplayOrderTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task BroadcastAfterTheReply_WaitsForThePostedReplay()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var callerConnection = new PushedReplyConnection(server.CreateConnection());
        await using var caller = new TestClientSetup(callerConnection, $"replay-a-{Guid.NewGuid():N}");
        await using var other = new TestClientSetup(server, $"replay-b-{Guid.NewGuid():N}");
        await caller.ConnectAsync();
        await other.ConnectAsync();

        var entityId = $"replay_order_{Guid.NewGuid():N}";
        var callerResolver = caller.CreateResolver();
        var callerApi = await callerResolver.GetServiceAsync<FailureServiceApiClient>(entityId);
        var otherApi = await other.CreateResolver().GetServiceAsync<FailureServiceApiClient>(entityId);

        callerConnection.HoldNextReply = true;
        var posted = new QueueingContext();
        Task call;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(posted);
        try { call = callerApi.AddAsync(5); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        while (!callerConnection.ReplyHeld)
        {
            posted.RunPending();
            await Task.Delay(5);
        }

        // Sequenced after the caller's reply; it reaches the caller first and waits for the gap.
        await otherApi.AddAsync(7);
        await Task.Delay(200);
        Assert.Equal(0, callerResolver.GetState<FailureState>(entityId).Value);

        // The reply arrives on a pool thread; the caller's replay is posted to the next frame.
        await Task.Run(callerConnection.ReleaseReply);
        Assert.False(call.IsCompleted);
        Assert.Equal(0, callerResolver.GetState<FailureState>(entityId).Value);

        while (!call.IsCompleted)
        {
            posted.RunPending();
            await Task.Delay(10);
        }
        await call;

        await WaitUntilAsync(() => callerResolver.GetState<FailureState>(entityId).Value == 12);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }

    /// <summary>Posts run only when the test pumps them — a frame loop that has not ticked yet.</summary>
    private sealed class QueueingContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        /// <summary>Runs what was posted before this call; posts made while running wait.</summary>
        public void RunPending()
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                for (int n = _queue.Count; n > 0 && _queue.TryDequeue(out var item); n--)
                    item.Callback(item.State);
            }
            finally { SetSynchronizationContext(previous); }
        }
    }

    /// <summary>
    /// In-process connection that can hold one RPC reply back and later deliver it as a push,
    /// from whichever thread releases it.
    /// </summary>
    private sealed class PushedReplyConnection : IConnection
    {
        private readonly IConnection _inner;
        private SessionResponse? _held;

        public PushedReplyConnection(IConnection inner)
        {
            _inner = inner;
            _inner.OnBatch += r => OnBatch?.Invoke(r);
        }

        public bool HoldNextReply { get; set; }
        public bool ReplyHeld => Volatile.Read(ref _held) != null;

        public void ReleaseReply() => OnBatch?.Invoke(Interlocked.Exchange(ref _held, null)!);

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            var response = await _inner.RpcCallAsync(request).ConfigureAwait(false);
            if (!HoldNextReply || response.SequenceNumber <= 0) return response;
            HoldNextReply = false;
            Volatile.Write(ref _held, response);
            return new SessionResponse();
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
            => _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence,
                clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions);

        public Task ConnectAsync() => _inner.ConnectAsync();
        public string ConnectionId => _inner.ConnectionId;
        public bool IsConnected => _inner.IsConnected;
        public void Dispose() => _inner.Dispose();
        public Task DisconnectAsync() => _inner.DisconnectAsync();
        public Task GracefulDisconnectAsync() => _inner.GracefulDisconnectAsync();
        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => _inner.RegisterClientSignatureAsync(sessionId, signature);
        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => _inner.SubscribeAsync(entityId, stateTypeId);
        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => _inner.UnsubscribeAsync(entityId, stateTypeId);
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => _inner.QueryCallAsync(request);
        public Task SignalCallAsync(SignalCallRequest request) => _inner.SignalCallAsync(request);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => _inner.SetDebugOptionsAsync(request);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
            => _inner.SendDesyncReportAsync(request);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, SharedMeta.Core.MetaConfigVersion version)
            => _inner.GetConfigDownloadUrlAsync(configTypeName, version);

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice
        {
            add => _inner.OnNotice += value;
            remove => _inner.OnNotice -= value;
        }
        public event Action<string>? OnSessionTerminated
        {
            add => _inner.OnSessionTerminated += value;
            remove => _inner.OnSessionTerminated -= value;
        }
        public event Action<string>? OnRequireSessionReconnect
        {
            add => _inner.OnRequireSessionReconnect += value;
            remove => _inner.OnRequireSessionReconnect -= value;
        }
        public event Action<TransportDisconnectReason>? OnDisconnected
        {
            add => _inner.OnDisconnected += value;
            remove => _inner.OnDisconnected -= value;
        }
        public event Action? OnReconnecting
        {
            add => _inner.OnReconnecting += value;
            remove => _inner.OnReconnecting -= value;
        }
        public event Action? OnReconnected
        {
            add => _inner.OnReconnected += value;
            remove => _inner.OnReconnected -= value;
        }
    }
}
