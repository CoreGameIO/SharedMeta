using MemoryPack;
using Orleans;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The idempotency fields are optional on the wire: a peer built before them reads the new shapes
/// and is read by them, on int-keyed MessagePack (SignalR) and JSON (HTTP polling / Unity HTTP).
/// </summary>
public class IdempotentWireCompatTests
{
    private static readonly MessagePack.MessagePackSerializerOptions Msgpack = MessagePack.MessagePackSerializerOptions.Standard;
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public void NewRequest_ReadsOnOldServer_AndOldRequest_HasNoKey()
    {
        var request = new RpcCallRequest { EntityId = "e1", RequestId = 7, MethodId = 4, CallCounter = 42 };

        var old = MessagePack.MessagePackSerializer.Deserialize<TelemetryWireCompatTests.OldRpcCallRequest>(
            MessagePack.MessagePackSerializer.Serialize(request, Msgpack), Msgpack);
        Assert.Equal(7, old.RequestId);

        var fromOld = MessagePack.MessagePackSerializer.Deserialize<RpcCallRequest>(
            MessagePack.MessagePackSerializer.Serialize(new TelemetryWireCompatTests.OldRpcCallRequest { EntityId = "e1", RequestId = 7 }, Msgpack), Msgpack);
        Assert.Equal(0, fromOld.CallCounter);

        var fromOldJson = System.Text.Json.JsonSerializer.Deserialize<RpcCallRequest>(
            System.Text.Json.JsonSerializer.Serialize(new TelemetryWireCompatTests.OldRpcCallRequest { EntityId = "e1", RequestId = 9 }, Json), Json)!;
        Assert.Equal(0, fromOldJson.CallCounter);
    }

    [Fact]
    public void NewConnectResponse_ReadsOnOldClient_AndOldResponse_TurnsTheFeatureOff()
    {
        var response = new SessionConnectResponse { Success = true, SupportsIdempotentCalls = true, LastDispatchedRequestId = 12 };
        var old = MessagePack.MessagePackSerializer.Deserialize<TelemetryWireCompatTests.OldSessionConnectResponse>(
            MessagePack.MessagePackSerializer.Serialize(response, Msgpack), Msgpack);
        Assert.True(old.Success);

        // The stripped old shape lacks keys every real server sends (SessionId), so the reverse
        // direction is checked on JSON, where absent members simply default.
        var fromOld = System.Text.Json.JsonSerializer.Deserialize<SessionConnectResponse>(
            System.Text.Json.JsonSerializer.Serialize(new TelemetryWireCompatTests.OldSessionConnectResponse { Success = true }, Json), Json)!;
        Assert.False(fromOld.SupportsIdempotentCalls);
        Assert.Equal(0, fromOld.LastDispatchedRequestId);
    }
}

/// <summary>
/// Idempotent Optimistic calls: the entity keeps, per player, the highest call key it applied in
/// the same write as the call's effect, answers a repeat without running it, and reports the mark
/// with its snapshots — so a client may keep such calls across a lost session and resend them.
/// Also covers re-predicting pending calls after a Refreshed snapshot on a live session.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class IdempotentCallTests
{
    private const ushort AddId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IIdempotentService_Add_v0;
    private const ushort AddPlainId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IIdempotentService_AddPlain_v0;

    private readonly TestClusterFixture _fixture;

    public IdempotentCallTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task RepeatedKey_IsAlreadyApplied_WithoutSequenceOrEffect()
    {
        var entityId = $"idem_grain_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<IdempotentState>>(entityId);
        var instance = Guid.NewGuid();

        var first = await grain.HandleCallAsync(Call(AddId, 5, "p1", instance, 1));
        Assert.False(first.AlreadyApplied);
        Assert.True(first.EntitySequenceNumber > 0);

        var repeat = await grain.HandleCallAsync(Call(AddId, 5, "p1", instance, 1));
        Assert.True(repeat.AlreadyApplied);
        Assert.Equal(0, repeat.EntitySequenceNumber);
        Assert.Equal(5, (await ReadServerStateAsync(entityId)).Value);

        // A higher key runs; the next call takes the next sequence number — the repeat consumed none.
        var next = await grain.HandleCallAsync(Call(AddId, 2, "p1", instance, 2));
        Assert.False(next.AlreadyApplied);
        Assert.Equal(first.EntitySequenceNumber + 1, next.EntitySequenceNumber);

        // A restarted client process starts its keys over, apart from the previous instance's mark.
        var restarted = await grain.HandleCallAsync(Call(AddId, 3, "p1", Guid.NewGuid(), 1));
        Assert.False(restarted.AlreadyApplied);

        // Another player's key 1 is its own.
        var other = await grain.HandleCallAsync(Call(AddId, 4, "p2", instance, 1));
        Assert.False(other.AlreadyApplied);

        Assert.Equal(new[] { 5, 2, 3, 4 }, (await ReadServerStateAsync(entityId)).Log);
        Assert.True(await grain.IsCallAppliedAsync("p1", instance, AddId, 2));
        Assert.True(await grain.IsCallAppliedAsync("p2", instance, AddId, 1));
        // A key on a method that is not idempotent never counts as applied.
        Assert.False(await grain.IsCallAppliedAsync("p2", instance, AddPlainId, 1));
    }

    [Fact(Timeout = 30_000)]
    public async Task NonIdempotentMethod_IgnoresTheKey()
    {
        var entityId = $"idem_plain_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<IdempotentState>>(entityId);
        var instance = Guid.NewGuid();

        await grain.HandleCallAsync(Call(AddPlainId, 5, "p1", instance, 1));
        var second = await grain.HandleCallAsync(Call(AddPlainId, 5, "p1", instance, 1));

        Assert.False(second.AlreadyApplied);
        Assert.Equal(10, (await ReadServerStateAsync(entityId)).Value);
    }

    /// <summary>
    /// The field report: the server is unreachable, Optimistic calls queue up, the server comes back
    /// without the session. The kept idempotent calls are re-predicted on the resubscribe snapshot
    /// and delivered once, in order; a non-idempotent call of the same outage fails as before.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SessionLost_QueuedIdempotentCalls_AreDeliveredOnceInOrder()
    {
        var entityId = $"idem_queue_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var gate = new GateConnection(server.CreateConnection());
        await using var alice = new TestClientSetup(gate, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        Dispatcher(alice).SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect);
        Dispatcher(alice).PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent;
        Assert.True(Dispatcher(alice).SupportsIdempotentCalls);

        var api = await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        await api.AddOnServerAsync(100);

        gate.Offline = true;
        await api.AddAsync(1);
        await api.AddAsync(2);
        await api.RollAsync(1000);
        await api.AddPlainAsync(50);
        await api.AddAsync(3);

        await LoseSessionAsync(alice);
        gate.Offline = false;
        await alice.MetaClient.ResumeSessionAsync();
        Assert.True(alice.MetaClient.Dispatcher.IsSessionConnected);

        var serverState = await ReadServerStateAsync(entityId);
        Assert.Equal(106, serverState.Value);
        Assert.Equal(6, serverState.Log.Count);
        Assert.Equal(new[] { 100, 1, 2 }, serverState.Log.Take(3));
        Assert.Equal(7777, serverState.Log[4]);   // Roll's trigger — re-predicted locally too
        Assert.Equal(3, serverState.Log[5]);

        // Re-predicted on the snapshot, the local view is the server's — the roll included.
        Assert.Equal(serverState.Value, api.State.Value);
        Assert.Equal(serverState.Log, api.State.Log);
        Assert.Equal(serverState.LastRoll, api.State.LastRoll);
        Assert.Empty(alice.DetectedIssues);
    }

    /// <summary>
    /// The call reached the entity and was applied, the reply was lost, then the session. The
    /// resend in the new session is recognised by its key and not applied again — and the snapshot
    /// already holds its effect, so the client does not re-predict it either.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SessionLost_AppliedCallWithLostReply_IsNotAppliedTwice()
    {
        var entityId = $"idem_lostreply_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var gate = new GateConnection(server.CreateConnection());
        await using var alice = new TestClientSetup(gate, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        Dispatcher(alice).SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect);
        Dispatcher(alice).PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent;

        var api = await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        await api.AddOnServerAsync(10);

        gate.DropReplies = true;
        await api.AddAsync(7);
        await WaitUntilAsync(async () => (await ReadServerStateAsync(entityId)).Value == 17);
        gate.DropReplies = false;
        Assert.Equal(1, Dispatcher(alice).PendingRequestCount);

        await LoseSessionAsync(alice);
        await alice.MetaClient.ResumeSessionAsync();

        var serverState = await ReadServerStateAsync(entityId);
        Assert.Equal(17, serverState.Value);
        Assert.Equal(new[] { 10, 7 }, serverState.Log);
        Assert.Equal(17, api.State.Value);
        Assert.Equal(serverState.Log, api.State.Log);
        // Resume returns once the resend is answered, but the answer clears the pending call
        // through the ordered response drain, which may run after.
        await WaitUntilAsync(() => Task.FromResult(Dispatcher(alice).PendingRequestCount == 0));
        Assert.Empty(alice.DetectedIssues);
    }

    /// <summary>
    /// Default <see cref="PendingOnSessionLost.Fail"/>: nothing is kept — today's behaviour.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SessionLost_DefaultPolicy_DropsQueuedCalls()
    {
        var entityId = $"idem_default_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var gate = new GateConnection(server.CreateConnection());
        await using var alice = new TestClientSetup(gate, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        Dispatcher(alice).SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect);

        var api = await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        await api.AddOnServerAsync(100);

        gate.Offline = true;
        await api.AddAsync(1);
        await LoseSessionAsync(alice);
        gate.Offline = false;
        await alice.MetaClient.ResumeSessionAsync();

        Assert.Equal(100, (await ReadServerStateAsync(entityId)).Value);
        Assert.Equal(100, api.State.Value);
        Assert.Equal(0, Dispatcher(alice).PendingRequestCount);
    }

    /// <summary>
    /// A live session resumes and an entity answers Refreshed: the snapshot replaces the local state
    /// the pending calls were predicted on. The calls the session never dispatched are re-predicted
    /// on it — idempotent or not — so the client ends on the server's state instead of silently
    /// missing their effects.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task Resume_RefreshedSnapshot_RepredictsUndispatchedCalls()
    {
        var entityId = $"idem_refresh_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var gate = new GateConnection(server.CreateConnection());
        await using var alice = new TestClientSetup(gate, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        var aliceApi = await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        await aliceApi.AddOnServerAsync(1);

        await using var bob = new TestClientSetup(server, $"bob-{Guid.NewGuid():N}");
        await bob.ConnectAsync();
        var bobApi = await bob.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);

        gate.Offline = true;
        await aliceApi.AddPlainAsync(5);
        await aliceApi.RollAsync(1000);
        await bobApi.AddOnServerAsync(10);
        // Bob's broadcast reaches alice's connection asynchronously; it must be lost before she is
        // back online, or it lands in the middle of her Resume.
        await WaitUntilAsync(() => Task.FromResult(gate.DroppedBatches > 0));
        gate.Offline = false;

        await alice.MetaClient.ResumeSessionAsync();

        var serverState = await ReadServerStateAsync(entityId);
        Assert.Equal(16, serverState.Value);
        Assert.Equal(1, serverState.Log[0]);
        Assert.Equal(10, serverState.Log[1]);
        Assert.Equal(5, serverState.Log[2]);
        Assert.Equal(7777, serverState.Log[4]);
        Assert.Equal(serverState.Log, aliceApi.State.Log);
        Assert.Equal(serverState.LastRoll, aliceApi.State.LastRoll);
        Assert.Empty(alice.DetectedIssues);
    }

    /// <summary>
    /// An idempotent call made while the game's recovery handler runs is kept with those of the
    /// lost session and delivered after them, in the order they were made.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SessionLost_IdempotentCallDuringRecoveryHandler_IsKeptInOrder()
    {
        var entityId = $"idem_handler_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var gate = new GateConnection(server.CreateConnection());
        await using var alice = new TestClientSetup(gate, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        Dispatcher(alice).PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent;

        var api = await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        await api.AddOnServerAsync(100);
        Dispatcher(alice).SessionRecoveryHandler = new CallDuringRecoveryHandler(() => api.AddAsync(9));

        gate.Offline = true;
        await api.AddAsync(1);
        await LoseSessionAsync(alice);
        gate.Offline = false;
        await alice.MetaClient.ResumeSessionAsync();

        var serverState = await ReadServerStateAsync(entityId);
        Assert.Equal(new[] { 100, 1, 9 }, serverState.Log);
        Assert.Equal(serverState.Log, api.State.Log);
        await WaitUntilAsync(() => Task.FromResult(Dispatcher(alice).PendingRequestCount == 0));
    }

    /// <summary>
    /// A resend of a call the session already dispatched, whose cached answer is gone (acknowledged):
    /// for an idempotent call the session asks the entity check-only and answers AlreadyApplied; a
    /// non-idempotent call — even one carrying an applied key — gets the stale error. Nothing runs again.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task StaleResend_WithoutCachedAnswer_IsCheckedNotExecuted()
    {
        var entityId = $"idem_stale_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var alice = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        await alice.CreateResolver().GetServiceAsync<IdempotentServiceApiClient>(entityId);
        var conn = alice.Connection;

        var first = await conn.RpcCallAsync(Request(entityId, 1, AddId, 5, counter: 1, ack: 0));
        // Acknowledging the first answer drops it from the session's cache.
        var second = await conn.RpcCallAsync(Request(entityId, 2, AddPlainId, 1, counter: 0, ack: first.SequenceNumber));

        var idempotentAgain = await conn.RpcCallAsync(Request(entityId, 1, AddId, 5, counter: 1, ack: second.SequenceNumber));
        var op = Assert.Single(idempotentAgain.Operations);
        Assert.True(op.AlreadyApplied);
        Assert.Null(op.Error);

        var plainAgain = await conn.RpcCallAsync(Request(entityId, 2, AddPlainId, 1, counter: 0, ack: second.SequenceNumber));
        Assert.NotNull(Assert.Single(plainAgain.Operations).Error);

        var forged = await conn.RpcCallAsync(Request(entityId, 2, AddPlainId, 1, counter: 1, ack: second.SequenceNumber));
        var forgedOp = Assert.Single(forged.Operations);
        Assert.False(forgedOp.AlreadyApplied);
        Assert.NotNull(forgedOp.Error);

        Assert.Equal(6, (await ReadServerStateAsync(entityId)).Value);
    }

    private static RpcCallRequest Request(string entityId, long requestId, ushort methodId, int amount, long counter, long ack) => new()
    {
        EntityId = entityId,
        StateTypeId = TestStateTypeIds.Of<IdempotentState>(),
        RequestId = requestId,
        MethodId = methodId,
        Payload = MemoryPackSerializer.Serialize(amount),
        CallCounter = counter,
        LastAcknowledgedSequence = ack,
        ServerTimeTicks = DateTime.UtcNow.Ticks,
    };

    private sealed class CallDuringRecoveryHandler : IMetaSessionRecoveryHandler
    {
        private readonly Func<Task> _call;
        public CallDuringRecoveryHandler(Func<Task> call) => _call = call;

        public async Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info)
        {
            await _call();
            return SessionRecoveryAction.Reconnect;
        }
    }

    private static RpcCall Call(ushort methodId, int amount, string callerId, Guid instance, long counter) => new()
    {
        MethodId = methodId,
        Payload = MemoryPackSerializer.Serialize(amount),
        CallerId = callerId,
        CallerClientVersion = "1.0.0",
        ClientInstanceId = instance,
        CallCounter = counter,
        ServerTimeTicks = DateTime.UtcNow.Ticks,
    };

    private static ClientDispatcher Dispatcher(TestClientSetup client) => (ClientDispatcher)client.MetaClient.Dispatcher;

    private async Task LoseSessionAsync(TestClientSetup client)
    {
        var sessionId = Dispatcher(client).SessionId;
        Assert.NotEqual(Guid.Empty, sessionId);
        await _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId).GracefulDisconnectAsync(sessionId);
    }

    private async Task<IdempotentState> ReadServerStateAsync(string entityId)
    {
        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<IdempotentState>>(entityId).GetEntityStateAsync();
        Assert.NotNull(bytes);
        return _fixture.Serializer.Unpack<IdempotentState>(bytes!)!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// In-process connection that can go dark: requests fail with a transport error and pushes are
    /// lost (<see cref="Offline"/>), or requests reach the server and only their replies are lost
    /// (<see cref="DropReplies"/>).
    /// </summary>
    private sealed class GateConnection : IConnection
    {
        private readonly IConnection _inner;

        public GateConnection(IConnection inner)
        {
            _inner = inner;
            _inner.OnBatch += r =>
            {
                if (Offline) Interlocked.Increment(ref _droppedBatches);
                else OnBatch?.Invoke(r);
            };
        }

        private int _droppedBatches;
        public int DroppedBatches => Volatile.Read(ref _droppedBatches);
        public volatile bool Offline;
        public volatile bool DropReplies;

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            if (Offline) throw new IOException("offline");
            var response = await _inner.RpcCallAsync(request).ConfigureAwait(false);
            if (DropReplies) throw new IOException("reply lost");
            return response;
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion,
            ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId,
            List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
            => _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId);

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
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => _inner.SendDesyncReportAsync(request);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
            => _inner.GetConfigDownloadUrlAsync(configTypeName, version);

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice { add => _inner.OnNotice += value; remove => _inner.OnNotice -= value; }
        public event Action<string>? OnSessionTerminated { add => _inner.OnSessionTerminated += value; remove => _inner.OnSessionTerminated -= value; }
        public event Action<string>? OnRequireSessionReconnect { add => _inner.OnRequireSessionReconnect += value; remove => _inner.OnRequireSessionReconnect -= value; }
        public event Action<TransportDisconnectReason>? OnDisconnected { add => _inner.OnDisconnected += value; remove => _inner.OnDisconnected -= value; }
        public event Action? OnReconnecting { add => _inner.OnReconnecting += value; remove => _inner.OnReconnecting -= value; }
        public event Action? OnReconnected { add => _inner.OnReconnected += value; remove => _inner.OnReconnected -= value; }
    }
}
