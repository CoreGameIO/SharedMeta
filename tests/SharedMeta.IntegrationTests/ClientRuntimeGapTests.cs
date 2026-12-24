using System.Buffers;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Patch;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Client-runtime behaviour around stage-4 fixes that the first tests left uncovered: generated
/// reply-in-snapshot skip, single-drainer delivery, retries, restart wiring, acknowledgement
/// accounting, state-type fallback, CrossOptimistic siblings, one-sided desync diffs, deferred
/// collection serialization, the debug connection wrapper and the file config cache.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ClientRuntimeGapTests
{
    private const string EntityId = "gap-entity";
    private static readonly MemoryPackMetaSerializer Serializer = new();
    private readonly TestClusterFixture _fixture;

    public ClientRuntimeGapTests(TestClusterFixture fixture) => _fixture = fixture;

    // ── Reply already inside a Refreshed snapshot (generated Server / ServerReplace paths) ──

    [Theory(Timeout = 15_000)]
    [InlineData(9, 100)]   // reply inside the snapshot: not applied again
    [InlineData(11, 105)]  // reply after it: replayed on top
    public async Task ServerCall_ReplyInsideRefreshedSnapshot_IsNotReplayedAgain(long replyEntitySeq, int expected)
    {
        var (client, conn) = await ConnectClientAsync();
        await using var _ = client;
        conn.NextSubscribe = Snapshot(new FailureState { Value = 1 }, entitySeq: 5);
        var api = await client.GetServiceAsync<FailureServiceApiClient>(EntityId);

        var call = api.AddAsync(5);
        var resume = ResumeWithSnapshotAsync(client, conn, StateTypeId<FailureState>(), Serializer.Pack(new FailureState { Value = 100 }).ToArray());
        conn.CompleteRpc(1, Reply(requestId: 1, replyEntitySeq, StateTypeId<FailureState>(), new MetaOperation()));
        await call.WaitAsync(TimeSpan.FromSeconds(5));
        await resume.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(expected, client.Resolver.GetState<FailureState>(EntityId).Value);
    }

    [Fact(Timeout = 15_000)]
    public async Task ServerReplaceCall_ReplyInsideRefreshedSnapshot_DoesNotRollItBack()
    {
        var (client, conn) = await ConnectClientAsync();
        await using var _ = client;
        conn.NextSubscribe = Snapshot(new ForcePatchFixtureState { Value = 1 }, entitySeq: 5);
        var api = await client.GetServiceAsync<ForcePatchFixtureServiceApiClient>(EntityId);

        var call = api.BumpReplaceAsync(5);
        var resume = ResumeWithSnapshotAsync(client, conn, StateTypeId<ForcePatchFixtureState>(), Serializer.Pack(new ForcePatchFixtureState { Value = 100 }).ToArray());
        conn.CompleteRpc(1, Reply(requestId: 1, entitySeq: 9, StateTypeId<ForcePatchFixtureState>(), new MetaOperation
        {
            StateBytes = Serializer.Pack(new ForcePatchFixtureState { Value = 6 }).ToArray(),
            ResultBytes = Serializer.Pack(6).ToArray(),
        }));

        Assert.Equal(6, await call.WaitAsync(TimeSpan.FromSeconds(5)));
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, client.Resolver.GetState<ForcePatchFixtureState>(EntityId).Value);
    }

    // ── Single drainer ──

    [Fact(Timeout = 15_000)]
    public async Task ResponsePushedFromAnotherThreadDuringDelivery_IsDeliveredAfterTheHandlerReturns()
    {
        var (dispatcher, conn, stateType) = await ConnectDispatcherAsync(immediate: true);
        var events = new List<string>();
        dispatcher.OnBroadcast(EntityId, op =>
        {
            lock (events) events.Add($"start:{op.EntitySequenceNumber}");
            if (op.EntitySequenceNumber == 6)
            {
                // The pushing thread inherits this handler's execution context; it used to take
                // the re-entrant path and deliver alongside this handler.
                Task.Run(() => conn.Push(Broadcast(seq: 2, entitySeq: 7))).Wait();
                Thread.Sleep(50);
            }
            lock (events) events.Add($"end:{op.EntitySequenceNumber}");
        }, stateType);

        conn.Push(Broadcast(seq: 1, entitySeq: 6));

        Assert.Equal(new[] { "start:6", "end:6", "start:7", "end:7" }, events);
        await Task.CompletedTask;
    }

    // ── Retries ──

    [Fact(Timeout = 15_000)]
    public async Task RetryableAnswer_IsResent_UnlessTheDispatcherIsDisposedFirst()
    {
        var (resent, connA, stateTypeA) = await ConnectDispatcherAsync(immediate: true);
        resent.ConnectionHealthOptions.RetryIntervalMs = 100;
        connA.AnswerImmediately = _ => new SessionResponse { Error = "unreachable", ErrorKind = SessionErrorKind.Retryable };
        _ = resent.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateTypeA);
        await WaitUntilAsync(() => connA.Sends.GetValueOrDefault(1) >= 2);

        var (disposed, connB, stateTypeB) = await ConnectDispatcherAsync(immediate: true);
        disposed.ConnectionHealthOptions.RetryIntervalMs = 100;
        connB.AnswerImmediately = _ => new SessionResponse { Error = "unreachable", ErrorKind = SessionErrorKind.Retryable };
        var call = disposed.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateTypeB);
        disposed.Dispose();
        await Task.Delay(400);
        Assert.Equal(1, connB.Sends.GetValueOrDefault(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call);
    }

    [Fact(Timeout = 15_000)]
    public async Task ResendThatFailsOnALiveConnection_IsScheduledAgain()
    {
        var (dispatcher, conn, stateType) = await ConnectDispatcherAsync(immediate: true);
        dispatcher.ConnectionHealthOptions.RetryIntervalMs = 50;
        conn.AnswerImmediately = request => conn.Sends[request.RequestId] == 1
            ? new SessionResponse { Error = "unreachable", ErrorKind = SessionErrorKind.Retryable }
            : null;

        _ = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType);
        conn.FailNextSend = true; // the retry's send throws

        await WaitUntilAsync(() => conn.Sends.GetValueOrDefault(1) >= 3);
    }

    // ── Restart wiring ──

    [Fact(Timeout = 15_000)]
    public async Task RestartRecovery_ThroughMetaClient_DropsConnectionsAndStartsANewSession()
    {
        var (client, conn) = await ConnectClientAsync(new FixedRecovery(SessionRecoveryAction.Restart));
        await using var _ = client;
        conn.NextSubscribe = Snapshot(new FailureState { Value = 1 }, entitySeq: 5);
        await client.GetServiceAsync<FailureServiceApiClient>(EntityId);
        var statuses = new List<(ConnectionStatus, string?)>();
        client.OnConnectionStatusChanged += (status, detail) => statuses.Add((status, detail));

        var newSession = Guid.NewGuid();
        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult { Success = false, FailureReason = SessionConnectFailureReason.SessionUnknown });
        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult { Success = true, SessionId = newSession, IsNewSession = true, Annotated = conn.Annotated });
        await client.ResumeSessionAsync();

        Assert.Equal(newSession, ((ClientDispatcher)client.Dispatcher).SessionId);
        Assert.False(client.Resolver.TryGetService<FailureServiceApiClient>(EntityId, out var _gone));
        Assert.Contains((ConnectionStatus.Connected, "Session restarted"), statuses);
    }

    [Fact(Timeout = 15_000)]
    public async Task RestartRecovery_WithoutAHandler_ResetsTheDispatcherItself()
    {
        var (dispatcher, conn, _) = await ConnectDispatcherAsync(immediate: true);
        dispatcher.SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Restart);

        var newSession = Guid.NewGuid();
        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult { Success = false, FailureReason = SessionConnectFailureReason.SessionUnknown });
        conn.ConnectQueue.Enqueue(new ConnectionSessionConnectResult { Success = true, SessionId = newSession, IsNewSession = true, Annotated = conn.Annotated });
        await dispatcher.ResumeSessionAsync();

        Assert.Equal(newSession, dispatcher.SessionId);
        Assert.True(dispatcher.IsSessionConnected);
        Assert.False(dispatcher.IsSubscribed(EntityId));
    }

    // ── Acknowledgements ──

    [Fact(Timeout = 15_000)]
    public async Task AckCarriedByAnRpc_CountsTowardsTheStandaloneAckThreshold()
    {
        var (dispatcher, conn, stateType) = await ConnectDispatcherAsync(immediate: true);
        dispatcher.OnBroadcast(EntityId, _ => { }, stateType);

        for (int i = 1; i <= 10; i++) conn.Push(Broadcast(seq: i, entitySeq: 5 + i));
        _ = dispatcher.SendAsync(EntityId, new RpcCall { MethodId = 0 }, stateType); // carries ack 10

        for (int i = 11; i <= 73; i++) conn.Push(Broadcast(seq: i, entitySeq: 5 + i));
        await Task.Delay(50);
        Assert.Empty(conn.Acks);

        conn.Push(Broadcast(seq: 74, entitySeq: 79));
        await conn.AckSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(74, conn.Acks.Max());
    }

    // ── Unknown method, several state types on one entity id, no state-type map ──

    [Theory(Timeout = 15_000)]
    [InlineData(false, 99)] // one state type under the id: applied
    [InlineData(true, 1)]   // two: no telling whose bytes these are
    public async Task UnknownMethodStateBytes_WithoutStateTypeMap_ApplyOnlyWhenTheIdIsUnshared(bool shared, int expected)
    {
        var (client, conn) = await ConnectClientAsync(annotated: new ClientSignatureAnnotated());
        await using var _ = client;
        conn.NextSubscribe = Snapshot(new FailureState { Value = 1 }, entitySeq: 5);
        await client.GetServiceAsync<FailureServiceApiClient>(EntityId);
        if (shared)
        {
            conn.NextSubscribe = Snapshot(new ForcePatchFixtureState { Value = 2 }, entitySeq: 5);
            await client.GetServiceAsync<ForcePatchFixtureServiceApiClient>(EntityId);
        }

        conn.Push(new SessionResponse
        {
            SequenceNumber = 1,
            Operations = new List<SessionOp>
            {
                new()
                {
                    EntityId = EntityId,
                    EntitySequenceNumber = 6,
                    StateTypeId = ClientSignatureAnnotated.UnknownClientStateTypeId,
                    OpBytes = Serializer.Pack(new MetaOperation
                    {
                        MethodId = 0xFFFE,
                        StateBytes = Serializer.Pack(new FailureState { Value = 99 }).ToArray(),
                    }).ToArray(),
                },
            },
        });

        Assert.Equal(expected, client.Resolver.GetState<FailureState>(EntityId).Value);
        if (shared) Assert.Equal(2, client.Resolver.GetState<ForcePatchFixtureState>(EntityId).Value);
    }

    // ── CrossOptimistic: siblings in the target context, per-call results ──

    [Fact(Timeout = 30_000)]
    public async Task CrossOptimistic_TargetResolvesItsOwnSibling()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await caller.ConnectAsync();
        var resolver = caller.CreateResolver();
        var entityA = $"sib_A_{Guid.NewGuid():N}";
        var entityB = $"sib_B_{Guid.NewGuid():N}";
        var apiA = await resolver.GetServiceAsync<CounterServiceApiClient>(entityA);
        await resolver.GetServiceAsync<CounterServiceApiClient>(entityB);

        var result = await apiA.SiblingAddCrossEntityAsync(entityB, 7);

        Assert.Equal(7, result);
        Assert.Equal(7, resolver.GetState<CounterState>(entityB).Sum);
        Assert.Empty(caller.DetectedIssues);
    }

    [Fact]
    public void CrossEntityRecord_KeepsTheResultAsItWasReturned()
    {
        var target = new CrossOptimisticMetaContext<CounterState>(new CounterState(), Serializer) { EntityId = "b", CrossCallPath = "1.0" };
        var returned = new List<int> { 1, 2 };

        var record = CrossEntityLocalResult.Create(target, "S", 7, new byte[] { 9 }, "I", "M", typeof(List<int>), returned);
        returned.Add(3);

        Assert.Equal(("b", "S", (ushort)7, "1.0"), (record.EntityId, record.StateTypeName, record.MethodId, record.Path));
        Assert.Equal(new byte[] { 9 }, record.ArgsBytes);
        Assert.Equal(new[] { 1, 2 }, Serializer.Unpack<List<int>>(record.ResultBytes));
    }

    [Fact]
    public void CrossEntityRecord_OfAVoidCall_HasNoResultBytes()
    {
        var target = new CrossOptimisticMetaContext<CounterState>(new CounterState(), Serializer) { EntityId = "b" };

        Assert.Empty(CrossEntityLocalResult.Create(target, "S", 7, new byte[0], "I", "M", null, null).ResultBytes);
    }

    // ── Desync report with a patch on one side only ──

    [Fact(Timeout = 60_000)]
    public async Task DesyncReport_ServerPatchOnly_ReportsTheServerSide()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory(new MetaTransportOptions
        {
            DesyncReportingEnabled = true,
            DesyncReportPatchCacheSize = 16,
        }));
        var playerId = "report-onesided-" + Guid.NewGuid().ToString("N")[..8];
        await using var client = new TestClientSetup(server, playerId);
        await client.ConnectAsync();
        var api = await client.CreateResolver().GetServiceAsync<DesyncTestServiceApiClient>(playerId);
        await api.AddNonDeterministicAsync();
        await Task.Delay(300);

        var response = await client.Connection.SendDesyncReportAsync(new DesyncReportRequest
        {
            EntityId = playerId,
            ServiceName = "IDesyncTestService",
            MethodName = "AddNonDeterministic",
            MismatchKind = (int)DesyncMismatchKind.Patch,
        });

        Assert.Null(response.Error);
        var reports = await _fixture.GrainFactory.GetGrain<IDesyncReportGrain>(playerId).GetRecentAsync(10);
        var oneSided = Assert.Single(reports, r => r.ClientPatchBytes is not { Length: > 0 } && r.ServerPatchBytes != null);
        Assert.NotNull(oneSided.Diff);
        Assert.NotEmpty(oneSided.Diff!);
        Assert.All(oneSided.Diff!, d => Assert.Equal(PatchDiffType.OnlyServer, d.Type));
        Assert.NotNull(response);
    }

    // ── Deferred collection serialization ──

    [Fact]
    public void CollectionWrites_AreSerializedOncePerPatch()
    {
        var counting = new CountingSerializer(Serializer);
        var root = new PatchNode(-1);
        var dict = new PatchableDictionary<string, int>(new Dictionary<string, int>(), root, 1, counting);
        var set = new PatchableHashSet<int>(new HashSet<int>(), root, 2, counting);
        var array = new PatchableArray<int>(new int[100], root, 3, counting);

        for (int i = 0; i < 100; i++)
        {
            dict[$"k{i % 10}"] = i;   // 10 keys, each written 10 times
            set.Add(i % 10);          // 10 items, added once each
            array[i % 10] = i;        // 10 elements, each written 10 times
        }
        Assert.Equal(0, counting.Packs);

        root.Prune();
        // Per changed entry / item / element, whatever the number of writes: dictionary key + value,
        // set item (its key), array element.
        Assert.Equal(10 * 2 + 10 + 10, counting.Packs);
        var entries = root.Children!.Single(c => c.FieldId == 1).Children!;
        Assert.Equal(10, entries.Count);
        Assert.Equal(99, Serializer.Unpack<int>(entries.Single(e => Serializer.Unpack<string>(e.Key!) == "k9").Value!));
        var elements = root.Children!.Single(c => c.FieldId == 3).Children!;
        Assert.Equal(99, Serializer.Unpack<int>(elements.Single(e => e.FieldId == 9).Value!));
    }

    // ── DebugConnectionWrapper ──

    [Fact(Timeout = 15_000)]
    public async Task DebugWrapper_RequestHang_HangsUntilDisposed()
    {
        var wrapper = new DebugConnectionWrapper(new ScriptedConnection(), new DebugConnectionSettings
        {
            PacketLossPercent = 100,
            LossMode = PacketLossMode.RequestHang,
        });

        var call = wrapper.RpcCallAsync(new RpcCallRequest { RequestId = 1 });
        await Task.Delay(200);
        Assert.False(call.IsCompleted);

        wrapper.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact(Timeout = 15_000)]
    public async Task DebugWrapper_ForwardsStatelessConfigResolution()
    {
        var inner = new ScriptedConnection { StatelessAnswer = new ResolveStatelessConfigVersionResponse() };
        var wrapper = new DebugConnectionWrapper(inner, new DebugConnectionSettings { Enabled = false });

        Assert.Same(inner.StatelessAnswer, await wrapper.ResolveStatelessConfigVersionAsync("Cfg", "1.0.0"));
    }

    [Fact(Timeout = 15_000)]
    public async Task DebugWrapper_FailedSimulatedReconnect_DoesNotMuteTheConnection()
    {
        var inner = new ScriptedConnection { FailConnect = true };
        var wrapper = new DebugConnectionWrapper(inner);
        int batches = 0;
        wrapper.OnBatch += _ => batches++;

        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.SimulateTemporaryDisconnectAsync(durationMs: 0));
        inner.Push(new SessionResponse { SequenceNumber = 1 });

        Assert.Equal(1, batches);
    }

    // ── Server time ──

    /// <summary>The time is read by the UI thread while the transport's thread synchronizes it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerTime_ReadDuringTheFirstSync_IsNeverAbsurd()
    {
        ClientDispatcher? current = null;
        long reads = 0, absurd = 0;
        var stop = false;
        var reader = Task.Factory.StartNew(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                if (Volatile.Read(ref current) is not { } dispatcher) continue;
                if (Math.Abs(dispatcher.ServerTimeTicks - DateTime.UtcNow.Ticks) > TimeSpan.TicksPerDay) absurd++;
                Volatile.Write(ref reads, reads + 1);
            }
        }, TaskCreationOptions.LongRunning);

        try
        {
            for (var i = 0; i < 2_000; i++)
            {
                var conn = new ScriptedConnection();
                using var dispatcher = new ClientDispatcher(conn);
                Volatile.Write(ref current, dispatcher);
                var seen = Volatile.Read(ref reads);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) > seen + 1 || reader.IsCompleted, TimeSpan.FromSeconds(10)));
                conn.Push(new SessionResponse { SequenceNumber = 1, ServerTimeTicks = DateTime.UtcNow.Ticks });
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            await reader;
        }

        Assert.Equal(0, absurd);
    }

    [Fact(Timeout = 15_000)]
    public async Task ServerTime_FollowsTheServersClock_AndOutlivesTheClient()
    {
        var ahead = TimeSpan.FromHours(2);
        var conn = new ScriptedConnection { Annotated = IdentityAnnotation() };
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true, SessionId = Guid.NewGuid(), IsNewSession = true, Annotated = conn.Annotated,
            ServerTimeTicks = (DateTime.UtcNow + ahead).Ticks,
        };
        var client = new MetaClient(conn, Serializer, new MetaClientOptions
        {
            PlayerId = "clock-player", ClientAppVersion = "1.0.0", ClientSignature = GameServiceDiscoveryBase.ClientSignature,
        });
        void IsAheadBy(TimeSpan offset)
        {
            var expected = DateTime.UtcNow + offset;
            Assert.InRange(client.ServerTimeTicks, expected.AddSeconds(-10).Ticks, expected.AddSeconds(10).Ticks);
        }

        IsAheadBy(TimeSpan.Zero);
        await client.ConnectAsync();
        IsAheadBy(ahead);
        await client.DisposeAsync();
        IsAheadBy(ahead);
    }

    [Fact(Timeout = 15_000)]
    public async Task ServerTime_IsNotTakenFromPacketsMissedWhileAway()
    {
        var (dispatcher, conn, _) = await ConnectDispatcherAsync(immediate: true);
        using var _d = dispatcher;
        var missed = Broadcast(seq: 1, entitySeq: 6);
        missed.ServerTimeTicks = DateTime.UtcNow.AddHours(-1).Ticks;
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true, SessionId = dispatcher.SessionId, Annotated = conn.Annotated,
            ServerTimeTicks = DateTime.UtcNow.Ticks, MissedPackets = new List<SessionResponse> { missed },
        };

        await dispatcher.ConnectSessionAsync(dispatcher.SessionId, 0, mode: SessionConnectMode.Resume);

        Assert.InRange(dispatcher.ServerTimeTicks, DateTime.UtcNow.AddMinutes(-1).Ticks, DateTime.UtcNow.AddMinutes(1).Ticks);
    }

    /// <summary>The header is written with the first unsent call, a checkpoint also after the server's time came.</summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void ServerTime_AfterAColdStart_FollowsTheLatestSavedFile(int headerHoursAgo, int checkpointHoursAgo)
    {
        using var dispatcher = new ClientDispatcher(new ScriptedConnection());
        long SavedAt(int hoursAgo) => DateTime.UtcNow.AddHours(-hoursAgo).Ticks;
        var header = new OfflineWalHeader { SavedUtcTicks = SavedAt(headerHoursAgo), LastServerTimeTicks = SavedAt(headerHoursAgo) + TimeSpan.FromMinutes(10).Ticks };
        var checkpoint = new OfflineEntityCheckpoint
        {
            EntityId = EntityId, SavedUtcTicks = SavedAt(checkpointHoursAgo), LastServerTimeTicks = SavedAt(checkpointHoursAgo) + TimeSpan.FromMinutes(20).Ticks,
        };

        dispatcher.InitializeFromOfflineStorage(header, new List<OfflineWalEntry>(), new List<OfflineEntityCheckpoint> { checkpoint }, "1.0.0", enterWaitingForNetwork: true);

        var expected = DateTime.UtcNow.AddMinutes(headerHoursAgo < checkpointHoursAgo ? 10 : 20);
        Assert.InRange(dispatcher.ServerTimeTicks, expected.AddMinutes(-1).Ticks, expected.AddMinutes(1).Ticks);
    }

    [Fact(Timeout = 15_000)]
    public async Task Client_DisposeAsync_EndsQuietlyWhenTheConnectionCannotBeClosed()
    {
        var (client, conn) = await ConnectClientAsync();
        conn.FailDisconnect = true;

        await client.DisposeAsync();

        Assert.True(conn.Disposed);
    }

    // ── FileConfigCache ──

    [Fact]
    public void FileConfigCache_KeepsTheMostRecentVersions_AndLeavesNoTempFiles()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "fcc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new FileConfigCache<RosterHero>(dir, Serializer);
            for (int patch = 1; patch <= 4; patch++)
            {
                cache.Put(new MetaConfigVersion(1, 0, patch), new RosterHero { Hp = patch });
                Thread.Sleep(20); // distinct write times
            }

            Assert.Null(cache.TryGet(new MetaConfigVersion(1, 0, 1)));
            for (int patch = 2; patch <= 4; patch++)
                Assert.Equal(patch, cache.TryGet(new MetaConfigVersion(1, 0, patch))!.Hp);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ── Helpers ──

    private static ushort StateTypeId<TState>()
        => (ushort)GameServiceDiscoveryBase.ClientSignature.KnownStateTypes.ToList().IndexOf(typeof(TState).FullName!);

    private static ClientSignatureAnnotated IdentityAnnotation()
    {
        var signature = GameServiceDiscoveryBase.ClientSignature;
        return new ClientSignatureAnnotated
        {
            ClientSignatureHash = signature.SignatureHash,
            ServerToClientStateTypes = Enumerable.Range(0, signature.KnownStateTypes.Count).Select(i => (ushort)i).ToArray(),
        };
    }

    private static async Task<(MetaClient Client, ScriptedConnection Conn)> ConnectClientAsync(
        IMetaSessionRecoveryHandler? recovery = null, ClientSignatureAnnotated? annotated = null)
    {
        var conn = new ScriptedConnection { Annotated = annotated ?? IdentityAnnotation() };
        conn.NextConnect = new ConnectionSessionConnectResult { Success = true, SessionId = Guid.NewGuid(), IsNewSession = true, Annotated = conn.Annotated };
        var client = new MetaClient(conn, Serializer, new MetaClientOptions
        {
            PlayerId = "gap-player",
            ClientAppVersion = "1.0.0",
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = true,
            SessionRecoveryHandler = recovery,
        });
        client.Resolver.RegisterAllServices();
        await client.ConnectAsync();
        return (client, conn);
    }

    private static async Task<(ClientDispatcher Dispatcher, ScriptedConnection Conn, string StateType)> ConnectDispatcherAsync(bool immediate)
    {
        var signature = GameServiceDiscoveryBase.ClientSignature;
        var stateType = signature.KnownStateTypes[0];
        var conn = new ScriptedConnection { Annotated = IdentityAnnotation() };
        var dispatcher = new ClientDispatcher(conn) { PlayerId = "gap-player", ClientSignature = signature, ImmediateMode = immediate };
        conn.NextConnect = new ConnectionSessionConnectResult { Success = true, SessionId = Guid.NewGuid(), IsNewSession = true, Annotated = conn.Annotated };
        await dispatcher.ConnectSessionAsync(Guid.Empty, 0, mode: SessionConnectMode.StartNew);
        conn.NextSubscribe = new ConnectionSubscribeResult { Success = true, StateBytes = new byte[] { 1 }, EntitySequenceNumber = 5 };
        await dispatcher.SubscribeAsync(EntityId, stateType);
        return (dispatcher, conn, stateType);
    }

    // Starts a Resume whose verdict ships a snapshot at entity seq 10. Not awaited by the caller
    // before the pending call is answered: the Resume resends it and waits for the answer.
    private static Task ResumeWithSnapshotAsync(MetaClient client, ScriptedConnection conn, ushort stateTypeId, byte[] stateBytes)
    {
        var dispatcher = (ClientDispatcher)client.Dispatcher;
        conn.NextConnect = new ConnectionSessionConnectResult
        {
            Success = true,
            SessionId = dispatcher.SessionId,
            Annotated = conn.Annotated,
            Subscriptions = new List<SubscriptionResult>
            {
                new() { EntityId = EntityId, StateTypeId = stateTypeId, Status = SubscriptionStatus.Refreshed, EntitySequenceNumber = 10, StateBytes = stateBytes },
            },
        };
        return dispatcher.ConnectSessionAsync(dispatcher.SessionId, 0, mode: SessionConnectMode.Resume);
    }

    private static ConnectionSubscribeResult Snapshot<TState>(TState state, long entitySeq) => new()
    {
        Success = true,
        StateBytes = Serializer.Pack(state).ToArray(),
        EntitySequenceNumber = entitySeq,
    };

    private static SessionResponse Reply(long requestId, long entitySeq, ushort stateTypeId, MetaOperation op) => new()
    {
        SequenceNumber = 1,
        Operations = new List<SessionOp>
        {
            new() { EntityId = EntityId, RequestId = requestId, EntitySequenceNumber = entitySeq, StateTypeId = stateTypeId, OpBytes = Serializer.Pack(op).ToArray() },
        },
    };

    private static SessionResponse Broadcast(long seq, long entitySeq) => new()
    {
        SequenceNumber = seq,
        Operations = new List<SessionOp> { new() { EntityId = EntityId, EntitySequenceNumber = entitySeq, StateTypeId = 0 } },
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }

    private sealed class CountingSerializer : IMetaSerializer
    {
        private readonly IMetaSerializer _inner;
        public int Packs;
        public CountingSerializer(IMetaSerializer inner) => _inner = inner;

        public ReadOnlyMemory<byte> Pack<T>(T value) { Packs++; return _inner.Pack(value); }
        public ReadOnlyMemory<byte> Pack(Type type, object value) { Packs++; return _inner.Pack(type, value); }
        public void Pack<T>(T value, IBufferWriter<byte> writer) { Packs++; _inner.Pack(value, writer); }
        public byte[] PackForExternalUsage<T>(T value) { Packs++; return _inner.PackForExternalUsage(value); }
        public IPayloadWriter CreateWriter() => _inner.CreateWriter();
        public IPayloadReader CreateReader(byte[] data) => _inner.CreateReader(data);
        public IPayloadReader CreateReader(ReadOnlyMemory<byte> data) => _inner.CreateReader(data);
        public T Unpack<T>(byte[] data) => _inner.Unpack<T>(data);
        public T Unpack<T>(ReadOnlyMemory<byte> data) => _inner.Unpack<T>(data);
        public T Unpack<T>(ReadOnlySpan<byte> data) => _inner.Unpack<T>(data);
        public object? Unpack(Type type, byte[] data) => _inner.Unpack(type, data);
        public byte[] SerializeRpcCall(RpcCall call) => _inner.SerializeRpcCall(call);
        public RpcCall DeserializeRpcCall(byte[] data) => _inner.DeserializeRpcCall(data);
        public T Clone<T>(T value) => _inner.Clone(value);
    }
}
