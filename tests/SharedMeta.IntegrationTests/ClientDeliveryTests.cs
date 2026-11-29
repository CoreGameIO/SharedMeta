using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Client-side delivery rules, driven through a scripted connection (no server): frame mode,
/// the replay hold after a call's own reply, snapshot-before-missed-packets on Resume,
/// listen-only acknowledgements, session-loss exceptions.
/// </summary>
public class ClientDeliveryTests
{
    private const string EntityId = "delivery-entity";

    [Fact(Timeout = 10_000)]
    public async Task FrameMode_PureBroadcast_WaitsForTheGameLoop()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: false);
        var seen = new List<long>();
        dispatcher.OnBroadcast(EntityId, op => seen.Add(op.EntitySequenceNumber), stateType);

        conn.Push(Broadcast(seq: 1, entitySeq: 6));
        Assert.Empty(seen);

        Assert.Equal(1, dispatcher.ProcessPendingBroadcasts());
        Assert.Equal(new long[] { 6 }, seen);
        Assert.Equal(0, dispatcher.ProcessPendingBroadcasts());
    }

    [Fact(Timeout = 10_000)]
    public async Task FrameMode_Reply_IsDeliveredOnArrival_WithTheBroadcastsBeforeIt()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: false);
        var seen = new List<long>();
        dispatcher.OnBroadcast(EntityId, op => seen.Add(op.EntitySequenceNumber), stateType);

        var call = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);
        conn.Push(Broadcast(seq: 1, entitySeq: 6));
        conn.CompleteRpc(1, Reply(seq: 2, requestId: 1, entitySeq: 7));
        conn.Push(Broadcast(seq: 3, entitySeq: 8));

        await call.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 6 }, seen);

        dispatcher.ProcessPendingBroadcasts();
        Assert.Equal(new long[] { 6, 8 }, seen);
    }

    [Fact(Timeout = 10_000)]
    public async Task ReplayWindow_HoldsLaterResponses_UntilTheCallerClosesIt()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        var seen = new List<long>();
        dispatcher.OnBroadcast(EntityId, op => seen.Add(op.EntitySequenceNumber), stateType);

        dispatcher.SuppressBroadcasts();
        var call = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);
        conn.CompleteRpc(1, Reply(seq: 1, requestId: 1, entitySeq: 6));
        conn.Push(Broadcast(seq: 2, entitySeq: 7));

        await call.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(seen); // the caller has not replayed its reply yet
        dispatcher.ProcessPendingBroadcasts();
        Assert.Empty(seen);

        dispatcher.ResumeBroadcasts();
        Assert.Equal(new long[] { 7 }, seen);
    }

    [Fact(Timeout = 10_000)]
    public async Task CallOutsideAWindow_DoesNotHoldDelivery()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        var seen = new List<long>();
        dispatcher.OnBroadcast(EntityId, op => seen.Add(op.EntitySequenceNumber), stateType);

        var call = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);
        conn.CompleteRpc(1, Reply(seq: 1, requestId: 1, entitySeq: 6));
        conn.Push(Broadcast(seq: 2, entitySeq: 7));

        await call.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 7 }, seen);
    }

    [Fact(Timeout = 10_000)]
    public async Task Resume_InstallsTheSnapshotFirst_AndDropsMissedOpsItAlreadyContains()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        var order = new List<string>();
        dispatcher.OnBroadcast(EntityId, op => order.Add($"op:{op.EntitySequenceNumber}"), stateType);
        dispatcher.OnSubscriptionsReclaimed += verdicts => order.Add($"snapshot:{verdicts[0].EntitySequenceNumber}");

        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true,
            SessionId = dispatcher.SessionId,
            Annotated = conn.Annotated,
            Subscriptions = new List<SubscriptionResult>
            {
                new()
                {
                    EntityId = EntityId,
                    StateTypeId = 0,
                    Status = SubscriptionStatus.Refreshed,
                    EntitySequenceNumber = 10,
                    StateBytes = new byte[] { 1 },
                },
            },
            MissedPackets = new List<SessionResponse>
            {
                Broadcast(seq: 1, entitySeq: 9),
                Broadcast(seq: 2, entitySeq: 11),
            },
        };
        await dispatcher.ConnectSessionAsync(dispatcher.SessionId, 0, mode: SessionConnectMode.Resume);

        Assert.Equal(new[] { "snapshot:10", "op:11" }, order);
        Assert.Equal(11, dispatcher.GetLastKnownEntitySequence(EntityId, stateType));
    }

    [Fact(Timeout = 10_000)]
    public async Task ReplyInsideTheInstalledSnapshot_IsFlaggedForTheCaller()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true); // snapshot at entity seq 5
        var adapter = new SharedMeta.Client.Network.DispatcherNetworkAdapter(
            dispatcher, new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(), EntityId, () => 0, stateType);

        var inside = adapter.CallVoidAsync(0, ReadOnlyMemory<byte>.Empty);
        conn.CompleteRpc(1, Reply(seq: 1, requestId: 1, entitySeq: 5));
        var after = adapter.CallVoidAsync(0, ReadOnlyMemory<byte>.Empty);
        conn.CompleteRpc(2, Reply(seq: 2, requestId: 2, entitySeq: 6));

        Assert.True((await inside).ContainedInSnapshot);
        Assert.False((await after).ContainedInSnapshot);
    }

    [Fact(Timeout = 10_000)]
    public async Task ListenOnlyClient_AcknowledgesWithoutSendingCalls()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        dispatcher.OnBroadcast(EntityId, _ => { }, stateType);

        for (int i = 1; i <= 64; i++)
            conn.Push(Broadcast(seq: i, entitySeq: 5 + i));

        await conn.AckSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(64, conn.Acks.Max());
    }

    [Fact(Timeout = 10_000)]
    public async Task SessionLoss_FailsPendingCallsWithSessionLostException()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        dispatcher.SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Disconnect);
        var call = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);

        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = false,
            FailureReason = SessionConnectFailureReason.SessionUnknown,
            Error = "unknown session",
        };
        await dispatcher.ResumeSessionAsync();

        var ex = await Assert.ThrowsAsync<SessionLostException>(() => call);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }

    [Fact(Timeout = 10_000)]
    public async Task SessionLoss_Restart_RedialsAndRunsTheFullRestart()
    {
        var (dispatcher, conn, _) = await ConnectedAsync(immediate: true);
        dispatcher.SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Restart);
        var restarted = false;
        dispatcher.RestartHandler = () => { restarted = true; return Task.CompletedTask; };
        var statuses = new List<ConnectionStatus>();
        dispatcher.OnConnectionStatusChanged += (status, _) => statuses.Add(status);

        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = false,
            FailureReason = SessionConnectFailureReason.SessionUnknown,
            Error = "unknown session",
        };
        await dispatcher.ResumeSessionAsync();

        Assert.True(restarted);
        Assert.Equal(1, conn.Disconnects);
        Assert.Equal(ConnectionStatus.Connected, statuses[^1]);
    }

    [Fact]
    public void Dispose_DetachesEveryConnectionEvent()
    {
        var conn = new ScriptedConnection();
        var dispatcher = new ClientDispatcher(conn);
        Assert.Equal(1, conn.RequireReconnectHandlers);
        dispatcher.Dispose();
        Assert.Equal(0, conn.RequireReconnectHandlers);
    }

    private static async Task<(ClientDispatcher Dispatcher, ScriptedConnection Conn, string StateType)> ConnectedAsync(bool immediate)
    {
        var signature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
        var stateType = signature.KnownStateTypes[0];
        var conn = new ScriptedConnection
        {
            Annotated = new ClientSignatureAnnotated
            {
                ClientSignatureHash = signature.SignatureHash,
                ServerToClientStateTypes = Enumerable.Range(0, signature.KnownStateTypes.Count).Select(i => (ushort)i).ToArray(),
            },
        };
        var dispatcher = new ClientDispatcher(conn)
        {
            PlayerId = "delivery-player",
            ClientSignature = signature,
            ImmediateMode = immediate,
        };
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true,
            SessionId = Guid.NewGuid(),
            IsNewSession = true,
            Annotated = conn.Annotated,
        };
        await dispatcher.ConnectSessionAsync(Guid.Empty, 0, mode: SessionConnectMode.StartNew);
        conn.NextSubscribe = new ConnectionSubscribeResult { Success = true, StateBytes = new byte[] { 1 }, EntitySequenceNumber = 5 };
        await dispatcher.SubscribeAsync(EntityId, stateType);
        return (dispatcher, conn, stateType);
    }

    private static SessionResponse Broadcast(long seq, long entitySeq) => new()
    {
        SequenceNumber = seq,
        Operations = new List<SessionOp> { new() { EntityId = EntityId, EntitySequenceNumber = entitySeq, StateTypeId = 0 } },
    };

    private static SessionResponse Reply(long seq, long requestId, long entitySeq) => new()
    {
        SequenceNumber = seq,
        Operations = new List<SessionOp> { new() { EntityId = EntityId, RequestId = requestId, EntitySequenceNumber = entitySeq, StateTypeId = 0 } },
    };

    private sealed class FixedRecovery : IMetaSessionRecoveryHandler
    {
        private readonly SessionRecoveryAction _action;
        public FixedRecovery(SessionRecoveryAction action) => _action = action;
        public Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info) => Task.FromResult(_action);
    }

    private sealed class ScriptedConnection : IConnection
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource<SessionResponse>> _rpcs = new();

        public ClientSignatureAnnotated? Annotated { get; init; }
        public ConnectionSessionConnectResult? NextConnect { get; set; }
        public ConnectionSubscribeResult? NextSubscribe { get; set; }
        public ConcurrentBag<long> Acks { get; } = new();
        public TaskCompletionSource AckSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequireReconnectHandlers => _requireReconnect?.GetInvocationList().Length ?? 0;

        public void Push(SessionResponse response) => OnBatch?.Invoke(response);

        public void CompleteRpc(long requestId, SessionResponse response) => Rpc(requestId).TrySetResult(response);

        private TaskCompletionSource<SessionResponse> Rpc(long requestId)
            => _rpcs.GetOrAdd(requestId, _ => new TaskCompletionSource<SessionResponse>());

        public Task<SessionResponse> RpcCallAsync(RpcCallRequest request) => Rpc(request.RequestId).Task;

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
            => Task.FromResult(NextConnect ?? throw new InvalidOperationException("no scripted connect"));

        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => Task.FromResult(NextSubscribe ?? throw new InvalidOperationException("no scripted subscribe"));

        public Task AcknowledgeSequenceAsync(long sequenceNumber)
        {
            Acks.Add(sequenceNumber);
            AckSent.TrySetResult();
            return Task.CompletedTask;
        }

        public string ConnectionId => "scripted";
        public bool IsConnected => true;
        public Task ConnectAsync() => Task.CompletedTask;
        public int Disconnects { get; private set; }
        public Task DisconnectAsync() { Disconnects++; return Task.CompletedTask; }
        public Task GracefulDisconnectAsync() => Task.CompletedTask;
        public void Dispose() { }
        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => Task.FromResult(true);
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => throw new NotSupportedException();
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => Task.FromResult(false);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => throw new NotSupportedException();
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, SharedMeta.Core.MetaConfigVersion version) => Task.FromResult<string?>(null);

        private Action<string>? _requireReconnect;
        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice { add { } remove { } }
        public event Action<string>? OnSessionTerminated { add { } remove { } }
        public event Action<string>? OnRequireSessionReconnect
        {
            add => _requireReconnect += value;
            remove => _requireReconnect -= value;
        }
        public event Action<TransportDisconnectReason>? OnDisconnected { add { } remove { } }
        public event Action? OnReconnecting { add { } remove { } }
        public event Action? OnReconnected { add { } remove { } }
    }
}
