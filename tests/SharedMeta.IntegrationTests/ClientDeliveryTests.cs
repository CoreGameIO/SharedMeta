using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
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
    public async Task SessionLoss_StartsOver_WithTheTransportDownWhileConnectionsAreDropped()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        var call = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);
        var disconnectsAtDrop = 0;
        dispatcher.DropConnectionsHandler = () => disconnectsAtDrop = conn.Disconnects;
        var statuses = new List<(ConnectionStatus, string?)>();
        dispatcher.OnConnectionStatusChanged += (status, detail) => statuses.Add((status, detail));

        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult
        {
            Success = false,
            FailureReason = SessionConnectFailureReason.SessionUnknown,
            Error = "unknown session",
        });
        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult
        {
            Success = true, SessionId = Guid.NewGuid(), IsNewSession = true, Annotated = conn.Annotated,
        });
        await dispatcher.ResumeSessionAsync();

        await Assert.ThrowsAsync<SessionLostException>(() => call);
        Assert.Equal(1, disconnectsAtDrop);
        Assert.False(dispatcher.IsSubscribed(EntityId));
        Assert.Equal((ConnectionStatus.Connected, "Session restarted"), statuses[^1]);
    }

    [Fact(Timeout = 10_000)]
    public async Task LostSubscriptionNotice_AfterAnUnsubscribe_DoesNotSubscribeAgain()
    {
        var (dispatcher, conn, stateType) = await ConnectedAsync(immediate: true);
        var subscribes = 0;
        conn.AnswerSubscribe = _ => { subscribes++; return Task.FromResult(conn.NextSubscribe!); };

        conn.Notify(LostNotice);
        Assert.Equal(1, subscribes);

        await dispatcher.UnsubscribeAsync(EntityId, stateType);
        conn.Notify(LostNotice);
        Assert.Equal(1, subscribes);
    }

    /// <summary>
    /// Several calls failing in a row report the same entity several times. Each notice needs a
    /// snapshot taken after it, but two reloads at once could install theirs in the wrong order.
    /// </summary>
    [Fact(Timeout = 10_000)]
    public async Task LostSubscriptionNotices_DuringAReload_CauseOneMore()
    {
        var (dispatcher, conn, _) = await ConnectedAsync(immediate: true);
        var installed = new List<long>();
        dispatcher.OnSubscriptionsReclaimed += verdicts => installed.AddRange(verdicts.Select(v => v.EntitySequenceNumber));
        var answers = new List<TaskCompletionSource<ConnectionSubscribeResult>>();
        conn.AnswerSubscribe = _ =>
        {
            answers.Add(new TaskCompletionSource<ConnectionSubscribeResult>());
            return answers[^1].Task;
        };
        static ConnectionSubscribeResult Snapshot(long seq) => new() { Success = true, StateBytes = new byte[] { 1 }, EntitySequenceNumber = seq };

        for (int i = 0; i < 3; i++) conn.Notify(LostNotice);
        Assert.Single(answers);
        answers[0].SetResult(Snapshot(10));
        Assert.Equal(2, answers.Count);
        answers[1].SetResult(Snapshot(12));
        Assert.Equal(2, answers.Count);
        Assert.Equal(new long[] { 10, 12 }, installed);

        conn.Notify(LostNotice);
        Assert.Equal(3, answers.Count);
    }

    private static readonly SessionNotice LostNotice = new() { SubscriptionLost = new SubscriptionLostNotice { EntityId = EntityId, StateTypeId = 0 } };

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

}
