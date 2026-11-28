using System.Collections.Concurrent;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Integration tests for the server-side RPC reordering gate in <c>SessionManagerGrain</c>.
/// Tests directly invoke the grain to deliver out-of-order requests deterministically —
/// going through a real client + transport adds noise from threadpool scheduling that
/// makes some scenarios (especially overflow / stall escalation) hard to provoke.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionOrderingTests
{
    private readonly TestClusterFixture _fixture;

    public SessionOrderingTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60_000)]
    public async Task OutOfOrder_StashesAndDrainsInOrder()
    {
        var (sessionId, observer, grain, entityId) = await SetupSessionAsync("ordering-drain");

        // Send req=2 first (gap), then req=1 (closes gap and drains stash).
        var resp2 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);
        // Stashed → empty ack response
        Assert.Empty(resp2.Operations);
        Assert.Equal(0, resp2.SequenceNumber);

        var resp1 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 1, BuildAddCall(1), 0, sessionId);
        // Real response: contains both req=1 and req=2 ops
        var requestIds = resp1.Operations.Select(o => o.RequestId).Where(id => id > 0).OrderBy(x => x).ToList();
        Assert.Equal(new long[] { 1, 2 }, requestIds);

        // Verify the entity grain saw both adds, in order, by reading state through a query call.
        var state = await ReadCounterStateAsync(grain, entityId);
        Assert.Equal(3, state.Sum);             // 1 + 2 = 3
        Assert.Equal(2, state.Operations.Count); // Both ops applied
        Assert.Equal(1, state.Operations[0].Value);
        Assert.Equal(2, state.Operations[1].Value);

        await grain.GracefulDisconnectAsync(sessionId);
    }

    [Fact(Timeout = 60_000)]
    public async Task StallNotification_FiresStalledThenRecovered()
    {
        var (sessionId, observer, grain, entityId) = await SetupSessionAsync("ordering-stall");

        // Send req=2 → stash. Stall diagnostics are lazy — notification arrives on NEXT request.
        var resp2 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);
        Assert.Empty(resp2.Operations);

        // Send req=3 → stash. This triggers lazy stall notification for the gap (missing req=1).
        var resp3 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 3, BuildAddCall(3), 0, sessionId);
        Assert.Empty(resp3.Operations);

        var stalled = await observer.WaitForStallAsync(StallStage.Stalled, TimeSpan.FromSeconds(5));
        Assert.NotNull(stalled);
        Assert.Equal(1, stalled!.OldestMissingRequestId);

        // Now send req=1 to close the gap. Server drains stash (req=1, req=2, req=3).
        var resp1 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 1, BuildAddCall(1), 0, sessionId);
        Assert.Equal(3, resp1.Operations.Count(o => o.RequestId > 0));

        await grain.GracefulDisconnectAsync(sessionId);
    }

    [Fact(Timeout = 60_000)]
    public async Task StashOverflow_TerminatesSession()
    {
        var (sessionId, observer, grain, entityId) = await SetupSessionAsync("ordering-overflow");

        // Default StashCapacity = 256. The first request that requires offset >= capacity
        // overflows. Stashing requestIds 2..256 (offsets 1..255) fills the buffer; the next
        // request (id=257, offset=256) trips overflow and terminates the session.
        const int capacity = 256;
        for (int i = 2; i <= capacity; i++)
        {
            var resp = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: i, BuildAddCall(i), 0, sessionId);
            Assert.Empty(resp.Operations);
        }

        // The capacity+1th call overflows.
        var overflow = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: capacity + 1, BuildAddCall(capacity + 1), 0, sessionId);
        Assert.True(overflow.HasError);
        Assert.Contains("stash overflow", overflow.Error);

        // Observer should have received OnSessionTerminated.
        var reason = await observer.WaitForTerminatedAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(reason);
        Assert.Contains("stash overflow", reason);
    }

    [Fact(Timeout = 60_000)]
    public async Task StallDiagnostics_EscalatesWithElapsedTime()
    {
        // Lazy stall diagnostics escalate based on elapsed time since first stash.
        // Send req=2 (stash), wait past HardStallNotifyTimeout, send req=3 →
        // should get TimeoutPending (not just Stalled).
        var (sessionId, observer, grain, entityId) = await SetupSessionAsync("ordering-stall-stages");

        // req=2 → stash, starts stall clock
        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);

        // req=3 → triggers lazy stall notification (Stalled, elapsed < HardStallNotifyTimeout)
        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 3, BuildAddCall(3), 0, sessionId);
        var stalled = await observer.WaitForStallAsync(StallStage.Stalled, TimeSpan.FromSeconds(5));
        Assert.NotNull(stalled);

        // Wait past HardStallNotifyTimeout (fixture uses short timeouts for tests)
        await Task.Delay(TimeSpan.FromSeconds(2));

        // req=4 → triggers lazy notification again, now elapsed > HardStallNotifyTimeout → TimeoutPending
        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 4, BuildAddCall(4), 0, sessionId);
        var pending = await observer.WaitForStallAsync(StallStage.TimeoutPending, TimeSpan.FromSeconds(5));
        Assert.NotNull(pending);

        // Recover by sending req=1 — drains all stashed
        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 1, BuildAddCall(1), 0, sessionId);

        await grain.GracefulDisconnectAsync(sessionId);
    }

    [Fact(Timeout = 60_000)]
    public async Task StallTimer_NotifiesWithoutFurtherRequests_ThenRecovered()
    {
        var (sessionId, observer, grain, entityId) = await SetupSessionAsync("ordering-stall-timer");

        // One stashed request and nothing after it: the client went quiet. The timer still reports.
        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);
        Assert.NotNull(await observer.WaitForStallAsync(StallStage.Stalled, TimeSpan.FromSeconds(5)));

        await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 1, BuildAddCall(1), 0, sessionId);
        Assert.NotNull(await observer.WaitForStallAsync(StallStage.Recovered, TimeSpan.FromSeconds(5)));

        await grain.GracefulDisconnectAsync(sessionId);
    }

    [Fact(Timeout = 60_000)]
    public async Task FailedInOrderRequest_StillTakesItsTurn()
    {
        var (sessionId, _, grain, entityId) = await SetupSessionAsync("ordering-failed-turn");

        // Request 1 targets an entity the session is not subscribed to: an error op for 1, and the
        // baseline moves — request 2 runs at once instead of waiting for a 1 that never comes.
        var resp1 = await grain.SendToEntityAsync($"not_subscribed_{Guid.NewGuid():N}", typeof(CounterState).FullName!,
            requestId: 1, BuildAddCall(1), 0, sessionId);
        Assert.Contains(resp1.Operations, op => op.RequestId == 1 && op.HasError);

        var resp2 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);
        Assert.Contains(resp2.Operations, op => op.RequestId == 2 && !op.HasError);

        await grain.GracefulDisconnectAsync(sessionId);
    }

    [Fact(Timeout = 60_000)]
    public async Task RequestRefusedByTheHandler_TakesItsTurn()
    {
        var (sessionId, _, grain, entityId) = await SetupSessionAsync("ordering-refused-turn");

        // Request 2 arrives first and waits for 1; 1 is refused before reaching the session
        // (e.g. a method this client may not call). The refusal still releases 2.
        var resp2 = await grain.SendToEntityAsync(entityId, typeof(CounterState).FullName!, requestId: 2, BuildAddCall(2), 0, sessionId);
        Assert.Empty(resp2.Operations);

        var resp1 = await grain.RejectRequestAsync(sessionId, 1, entityId, typeof(CounterState).FullName!, "not callable", 0);
        Assert.Contains(resp1.Operations, op => op.RequestId == 1 && op.ErrorMessage == "not callable");
        Assert.Contains(resp1.Operations, op => op.RequestId == 2 && !op.HasError);

        await grain.GracefulDisconnectAsync(sessionId);
    }

    // ─────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────

    private async Task<(Guid sessionId, TestObserver observer, ISessionManager grain, string entityId)> SetupSessionAsync(string namePrefix)
    {
        var playerId = $"{namePrefix}-{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>(playerId);

        var sessionId = Guid.NewGuid();
        var connect = await grain.ConnectAsync(sessionId, 0, SharedMeta.Core.Transport.SessionConnectMode.StartNew, 0, null, null, 0UL);
        Assert.True(connect.Success);

        var observer = new TestObserver();
        var observerRef = _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(observer);
        await grain.SetObserverAsync(sessionId, observerRef);

        var entityId = $"counter_{Guid.NewGuid():N}";
        // 0.21.0: pass a real clientVersion — server-side ResolveForClient is now strict
        // (null/empty throws). Tests don't exercise per-client config routing, so "1.0.0"
        // is the same default TestClientSetup uses.
        var subscribe = await grain.SubscribeToEntityAsync(sessionId, entityId, typeof(CounterState).FullName!, clientVersion: "1.0.0");
        Assert.True(subscribe.Success, subscribe.Error);

        return (sessionId, observer, grain, entityId);
    }

    private RpcCall BuildAddCall(int value)
    {
        // CounterService.AddValue(int value, int clientSequence) — must produce the same wire
        // shape the generated ApiClient does: raw MemoryPack concatenation via MemoryPackWriter,
        // NOT the length-prefixed IPayloadWriter envelope. The MemoryPack dispatcher reads via
        // MemoryPackReader.ReadValue<int>() which expects raw values in sequence.
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        global::MemoryPack.MemoryPackSerializer.Serialize(buffer, value);
        global::MemoryPack.MemoryPackSerializer.Serialize(buffer, 0);
        var bytes = buffer.WrittenSpan.ToArray();
        return new RpcCall
        {
            MethodId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.ICounterService_Add_v0,
            Payload = bytes,
            CallerId = "test",
            // 0.21.0: ResolveForClient strict — pass a real version. "1.0.0" matches the
            // session's subscribe-time version above for consistent per-call routing.
            CallerClientVersion = "1.0.0",
        };
    }

    private async Task<CounterState> ReadCounterStateAsync(ISessionManager grain, string entityId)
    {
        var resolver = new SharedMeta.Test.Meta1.Server.GeneratedEntityGrainResolver();
        var entityGrain = resolver.GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId);
        var stateBytes = await entityGrain!.GetEntityStateAsync();
        return _fixture.Serializer.Unpack<CounterState>(stateBytes!)!;
    }

    /// <summary>
    /// Captures stall notices and termination reasons.
    /// </summary>
    private class TestObserver : ISessionObserver
    {
        private readonly ConcurrentQueue<StallNotification> _stalls = new();
        private readonly TaskCompletionSource<string> _terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnBatch(SessionResponse response) => Task.CompletedTask;

        public Task OnNotice(SessionNotice notice)
        {
            if (notice.Stall != null)
                _stalls.Enqueue(notice.Stall);
            return Task.CompletedTask;
        }

        public Task OnEntityDeactivating(string entityId) => Task.CompletedTask;

        public Task OnSessionTerminated(SharedMeta.Core.Diagnostics.MetaSessionEndReason code, string reason)
        {
            _terminated.TrySetResult(reason);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Waits up to <paramref name="timeout"/> for a stall notification of the given
        /// <paramref name="stage"/> to arrive. Returns the notification or null on timeout.
        /// </summary>
        public async Task<StallNotification?> WaitForStallAsync(StallStage stage, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                while (_stalls.TryDequeue(out var n))
                {
                    if (n.Stage == stage) return n;
                }
                await Task.Delay(20);
            }
            return null;
        }

        public async Task<string?> WaitForTerminatedAsync(TimeSpan timeout)
        {
            var completed = await Task.WhenAny(_terminated.Task, Task.Delay(timeout));
            return completed == _terminated.Task ? _terminated.Task.Result : null;
        }
    }
}

