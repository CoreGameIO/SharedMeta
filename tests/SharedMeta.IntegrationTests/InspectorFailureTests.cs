using SharedMeta.Core;
using SharedMeta.Inspector;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;
using Ids = global::SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Failure capture: failed calls are recorded whatever the capture rules, once per entity the error
/// passed through, into a journal of their own, and a failure chain unwinds them across entities.
/// </summary>
[Collection(InspectorClusterCollection.Name)]
public class InspectorFailureTests
{
    private readonly InspectorClusterFixture _fixture;

    public InspectorFailureTests(InspectorClusterFixture fixture) => _fixture = fixture;

    private InspectorService Inspector => _fixture.Service;
    private InspectorRuntime Runtime => _fixture.Runtime;
    private Task Flush() => Runtime.FlushAsync(TimeSpan.FromSeconds(10));

    private static string Key<TState>(string entityId) => MetaInspectorEvent.MakeEntityKey(typeof(TState).FullName!, entityId);

    private List<MetaInspectorEvent> FailuresOf(string entityId)
        => Runtime.Failures.Query(new InspectorQuery { EntityId = entityId });

    [Fact(Timeout = 60_000)]
    public async Task ThrowingMethod_IsRecordedByDefault_WithArgsAndTheWholeException()
    {
        // Default settings: every capture rule Off, failures at Args.
        await _fixture.ResetAsync();
        var entityId = $"fail_args_{Guid.NewGuid():N}";
        var api = _fixture.GrainFactory.GetServerApi<IFailureService>(entityId);

        await Assert.ThrowsAnyAsync<Exception>(() => api.AddThenThrowAsync(5));
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Equal(InspectorEventKinds.CallFailed, failure.Kind);
        Assert.Equal("IFailureService", failure.Service);
        Assert.Equal("AddThenThrow", failure.Method);
        Assert.Equal("cross_entity", failure.CallKind);
        Assert.Equal("error", failure.Result);
        Assert.Equal(nameof(InvalidOperationException), failure.ErrorKind);
        Assert.Equal(5, failure.Args!["amount"]!.GetValue<int>());
        Assert.Null(failure.State); // Args: no state
        Assert.Contains("AddThenThrow failed after mutating state", failure.Exception);
        Assert.Contains(nameof(FailureService.AddThenThrow), failure.Exception); // the stack trace, not just the message
        Assert.Equal(new[] { Key<FailureState>(entityId) }, failure.CallChain);

        // Also on the entity's timeline, with nothing else captured there.
        var timeline = Inspector.Timeline(Key<FailureState>(entityId), null, null, 0, false);
        Assert.Equal(InspectorEventKinds.CallFailed, Assert.Single(timeline).Kind);
    }

    [Fact(Timeout = 60_000)]
    public async Task FullLevel_RecordsStateAtTheFailure_AndTheWatchedStateBeforeIt()
    {
        var entityId = $"fail_full_{Guid.NewGuid():N}";
        await _fixture.ResetAsync(s =>
        {
            s.Failures = InspectorLevel.Full;
            s.WatchedEntities[entityId] = InspectorLevel.Full;
        });
        var api = _fixture.GrainFactory.GetServerApi<IFailureService>(entityId);

        await api.AddAsync(2);
        await Assert.ThrowsAnyAsync<Exception>(() => api.AddThenThrowAsync(5));
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        // A throwing method's changes are not undone: the state at the failure has them.
        Assert.Equal(7, failure.State!["Value"]!.GetValue<int>());

        var chain = await Inspector.FailureChainAsync(failure.CallId!, includePayloads: true);
        Assert.Equal(1, chain["failures"]!.GetValue<int>());
        var link = Assert.Single(chain["chain"]!.AsArray())!;
        var before = link["stateBefore"]!;
        Assert.Equal(2, before["state"]!["Value"]!.GetValue<int>());
        Assert.True(before["isExact"]!.GetValue<bool>());
        Assert.Equal("IFailureService.Add", before["after"]!.GetValue<string>());
    }

    [Fact(Timeout = 60_000)]
    public async Task CrossEntityCycle_IsUnwoundFromWhereItStarted_WithEveryEntitysState()
    {
        await _fixture.ResetAsync(s => s.Failures = InspectorLevel.Full);
        var a = $"fail_cy_a_{Guid.NewGuid():N}";
        var b = $"fail_cy_b_{Guid.NewGuid():N}";

        // a → b → a: refused at b, which a is waiting on.
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IPingPongService>(a).PingAsync(b, 2));
        await Flush();

        var atA = Assert.Single(FailuresOf(a));
        var atB = Assert.Single(FailuresOf(b));
        Assert.NotNull(atA.CallId);
        Assert.Equal(atA.CallId, atB.CallId);
        Assert.Equal(nameof(CrossEntityCycleException), atB.ErrorKind);
        Assert.Equal(new[] { Key<PingPongState>(a), Key<PingPongState>(b), Key<PingPongState>(a) }, atB.Cycle);
        Assert.Equal(Key<PingPongState>(a), atB.CallerEntity);
        Assert.Contains("Cross-entity call failed", atA.Error);
        // The span tree links them: b's hop is a child of a's.
        Assert.Equal(atA.SpanId, atB.ParentSpanId);
        // Each entity's own state when the error passed through it.
        Assert.Equal(1, atA.State!["Hits"]!.GetValue<int>());
        Assert.Equal(1, atB.State!["Hits"]!.GetValue<int>());

        var chain = await Inspector.FailureChainAsync(atA.CallId!, includePayloads: true);
        Assert.Equal(Key<PingPongState>(b), chain["origin"]!.GetValue<string>());
        var links = chain["chain"]!.AsArray();
        Assert.Equal(2, links.Count);
        Assert.Equal(Key<PingPongState>(b), links[0]!["entityKey"]!.GetValue<string>());
        Assert.Equal(Key<PingPongState>(a), links[1]!["entityKey"]!.GetValue<string>());
        Assert.Equal(3, chain["cycle"]!.AsArray().Count);
        Assert.Contains("cycle refused", chain["mermaid"]!.GetValue<string>());
    }

    [Fact(Timeout = 60_000)]
    public async Task PermissionRefusal_IsRecordedAsRejected()
    {
        await _fixture.ResetAsync();
        var entityId = $"fail_perm_{Guid.NewGuid():N}";
        var grain = new GeneratedEntityGrainResolver().GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId)!;

        var result = await grain.HandleCallAsync(new RpcCall
        {
            MethodId = Ids.ICounterService_CheatSetSum_v0,
            Payload = _fixture.Serializer.Pack(9999).ToArray(),
            CallerId = "mallory",
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });
        Assert.NotNull(result.Error);
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Equal("rejected", failure.Result);
        Assert.Equal("rpc", failure.CallKind);
        Assert.Equal("CheatSetSum", failure.Method);
        Assert.Equal("mallory", failure.CallerId);
        Assert.Equal(9999, failure.Args!["value"]!.GetValue<int>());
        Assert.Contains("MetaPermissionDeniedException", failure.Exception);
    }

    [Fact(Timeout = 60_000)]
    public async Task FailureCaptureOff_RecordsNothing()
    {
        await _fixture.ResetAsync(s => s.Failures = InspectorLevel.Off);
        var entityId = $"fail_off_{Guid.NewGuid():N}";

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IFailureService>(entityId).AddThenThrowAsync(1));
        await Flush();

        Assert.Empty(FailuresOf(entityId));
        Assert.Empty(Inspector.Timeline(Key<FailureState>(entityId), null, null, 0, false));
    }

    [Fact(Timeout = 60_000)]
    public async Task IdsLevel_KeepsTheExceptionButNoArgs()
    {
        await _fixture.ResetAsync(s => s.Failures = InspectorLevel.Ids);
        var entityId = $"fail_ids_{Guid.NewGuid():N}";

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IFailureService>(entityId).AddThenThrowAsync(3));
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Null(failure.Args);
        Assert.Null(failure.State);
        Assert.Contains("AddThenThrow failed after mutating state", failure.Exception);
    }

    [Fact(Timeout = 60_000)]
    public async Task TriggerFailure_IsTheCallsFailure_NamingTheTrigger_WithTheStateAfterTheMethodBefore()
    {
        var entityId = $"fail_trig_{Guid.NewGuid():N}";
        await _fixture.ResetAsync(s =>
        {
            s.Failures = InspectorLevel.Full;
            s.WatchedEntities[entityId] = InspectorLevel.Full;
        });

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IFailureService>(entityId).AddThenTriggerThrowsAsync(4));
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Equal("AddThenTriggerThrows", failure.Method);
        Assert.Equal("IFailureService.OnAddedThenThrow", failure.FailedTrigger);
        Assert.Equal(4, failure.Args!["amount"]!.GetValue<int>());
        Assert.Equal(5, failure.State!["Value"]!.GetValue<int>());

        var link = Assert.Single((await Inspector.FailureChainAsync(failure.CallId!, includePayloads: true))["chain"]!.AsArray())!;
        Assert.Equal(4, link["stateBefore"]!["state"]!["Value"]!.GetValue<int>());
        Assert.Equal(failure.EntitySequence, link["stateBefore"]!["seq"]!.GetValue<long>());
        Assert.True(link["stateBefore"]!["isExact"]!.GetValue<bool>());
    }

    [Fact(Timeout = 60_000)]
    public async Task RefusalInsideTheDispatch_StaysAfterTheLastOperation_AndBeforeTheNext()
    {
        var entityId = $"fail_ncc_{Guid.NewGuid():N}";
        await _fixture.ResetAsync(s => s.WatchedEntities[entityId] = InspectorLevel.Full);
        var api = _fixture.GrainFactory.GetServerApi<ICounterService>(entityId);
        var grain = new GeneratedEntityGrainResolver().GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId)!;

        await api.AddValueAsync(1, 1);
        // GenerateClientApi = false, reached through the client entry: refused inside the dispatcher.
        var refused = await grain.HandleCallAsync(new RpcCall
        {
            MethodId = Ids.ICounterService_RollHere_v0,
            Payload = Array.Empty<byte>(),
            CallerId = "mallory",
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });
        Assert.NotNull(refused.Error);
        await api.AddValueAsync(2, 2);
        await Flush();

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Equal("rejected", failure.Result);
        Assert.Equal(nameof(SharedMeta.Core.MetaNotClientCallableException), failure.ErrorKind);

        var timeline = Inspector.Timeline(Key<CounterState>(entityId), null, null, 0, includePayloads: true);
        var adds = timeline.Where(e => e.Method == "Add" && e.Kind == InspectorEventKinds.CallCompleted).ToList();
        Assert.Equal(2, adds.Count);
        Assert.Equal(adds[0].EntitySequence, failure.EntitySequence);
        Assert.Equal(adds[0].EntitySequence + 1, adds[1].EntitySequence);
        var failed = timeline.Single(e => e.Kind == InspectorEventKinds.CallFailed);
        Assert.True(timeline.IndexOf(adds[0]) < timeline.IndexOf(failed));
        Assert.True(timeline.IndexOf(failed) < timeline.IndexOf(adds[1]));
        // The ordinary record of the refused dispatch gave its number back too.
        var refusedDispatch = timeline.Single(e => e.Method == "RollHere" && e.Kind == InspectorEventKinds.CallCompleted);
        Assert.Equal(adds[0].EntitySequence, refusedDispatch.EntitySequence);
    }

    [Fact(Timeout = 60_000)]
    public async Task QueryRefusedWithoutAnException_IsRecorded_AndTheSameCallAgainIsRecordedAgain()
    {
        await _fixture.ResetAsync();
        var entityId = $"fail_q_{Guid.NewGuid():N}";
        var grain = new GeneratedEntityGrainResolver().GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId)!;
        var call = new RpcCall
        {
            MethodId = Ids.ICounterService_Reset_v0, // not a query: the generated gate answers an error
            Payload = Array.Empty<byte>(),
            CallerId = "eve",
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        };

        Assert.NotNull((await grain.HandleQueryAsync(call)).Error);
        Assert.NotNull((await grain.HandleQueryAsync(call)).Error);
        await Flush();

        var failures = FailuresOf(entityId);
        Assert.Equal(2, failures.Count);
        Assert.All(failures, f =>
        {
            Assert.Equal("query", f.CallKind);
            Assert.Equal("rejected", f.Result);
            Assert.Equal("Refused", f.ErrorKind);
            Assert.Null(f.Exception);
            Assert.Contains("not a query method", f.Error);
        });
    }

    [Fact(Timeout = 60_000)]
    public async Task SignalRefusedByTheGeneratedGate_IsRecorded()
    {
        await _fixture.ResetAsync();
        var entityId = $"fail_sig_{Guid.NewGuid():N}";
        var grain = new GeneratedEntityGrainResolver().GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId)!;

        await grain.HandleSignalAsync(new RpcCall
        {
            MethodId = Ids.ICounterService_Reset_v0, // not a signal
            Payload = Array.Empty<byte>(),
            CallerId = "eve",
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });
        // [OneWay]: the await returns before the grain has run it.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        do await Flush();
        while (FailuresOf(entityId).Count == 0 && DateTime.UtcNow < deadline);

        var failure = Assert.Single(FailuresOf(entityId));
        Assert.Equal("signal", failure.CallKind);
        Assert.Equal("rejected", failure.Result);
        Assert.Contains("is not a signal method", failure.Exception);
    }

    [Fact]
    public void OversizedException_IsCutForTheBroker_KeepingHeadAndTail()
    {
        var text = "HEAD" + new string('x', 300_000) + "TAIL";
        var cut = SharedMeta.Inspector.Nats.NatsEventCodec.WithoutPayloads(new MetaInspectorEvent { Kind = InspectorEventKinds.CallFailed, Exception = text }).Exception!;
        Assert.StartsWith("HEAD", cut);
        Assert.EndsWith("TAIL", cut);
        Assert.Contains("characters cut", cut);
        Assert.True(cut.Length < SharedMeta.Inspector.Nats.NatsEventCodec.MaxExceptionChars + 200);
        Assert.Equal("short", SharedMeta.Inspector.Nats.NatsEventCodec.Truncate("short", 10));
    }

    [Fact]
    public void Budget_NextMinute_RecordsAgain_AndReportsWhatItSkipped()
    {
        long minute = 100;
        var budget = new FailureBudget(1, () => minute);
        Assert.True(budget.TryTake(7, "E", out _));
        Assert.False(budget.TryTake(7, "E", out _));
        Assert.False(budget.TryTake(7, "E", out _));
        minute++;
        Assert.True(budget.TryTake(7, "E", out var suppressedBefore));
        Assert.Equal(2, suppressedBefore);
        Assert.False(budget.TryTake(7, "E", out _));
    }

    [Fact]
    public void Budget_RecordsUpToTheLimit_ThenCountsAndReportsWhatItSkipped()
    {
        var budget = new FailureBudget(2);
        Assert.True(budget.TryTake(7, "E", out var s0));
        Assert.True(budget.TryTake(7, "E", out _));
        Assert.False(budget.TryTake(7, "E", out _));
        Assert.False(budget.TryTake(7, "E", out _));
        // Another method or exception type has its own allowance.
        Assert.True(budget.TryTake(8, "E", out _));
        Assert.True(budget.TryTake(7, "F", out _));
        Assert.Equal(0, s0);
        Assert.Equal(2, budget.Suppressed);
        Assert.True(new FailureBudget(0).TryTake(7, "E", out _)); // 0 = no limit
    }
}
