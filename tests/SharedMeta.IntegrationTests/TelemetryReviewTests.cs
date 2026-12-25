using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using Orleans.Core.Internal;
using SharedMeta.Client.Telemetry;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Telemetry;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Meta1;
using Xunit;
using Ids = global::SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Regressions found in review of the observability work: failed methods recorded as success at
/// the transport edge, server spans inheriting the ambient activity, Query / Signal coverage.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class TelemetryReviewTests
{
    private readonly TestClusterFixture _fixture;

    public TelemetryReviewTests(TestClusterFixture fixture) => _fixture = fixture;

    private sealed class FixedMonitor(MetaTelemetryOptions value) : IOptionsMonitor<MetaTelemetryOptions>
    {
        public MetaTelemetryOptions CurrentValue => value;
        public MetaTelemetryOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MetaTelemetryOptions, string?> listener) => null;
    }

    private sealed class ServerCalls : IMetaServerObserver
    {
        public readonly ConcurrentQueue<MetaCallInfo> Calls = new();
        public void OnCallCompleted(in MetaCallInfo call) => Calls.Enqueue(call);
        public void OnSessionStarted(string playerId, string sessionId, string? clientVersion, bool resumed) { }
        public void OnSessionEnded(string playerId, string sessionId, MetaSessionEndReason reason, double durationMs) { }
    }

    private sealed class ClientCalls : IMetaClientCallObserver
    {
        public readonly ConcurrentQueue<MetaCallInfo> Calls = new();
        public void OnCallCompleted(in MetaCallInfo call) => Calls.Enqueue(call);
    }

    private static SharedMetaTelemetry Telemetry(IMetaServerObserver? observer = null, Action<MetaTelemetryOptions>? configure = null)
    {
        var options = new MetaTelemetryOptions { MethodMetrics = MethodMetricsMode.All };
        configure?.Invoke(options);
        return new SharedMetaTelemetry(new FixedMonitor(options), observer == null ? null : new[] { observer }, null);
    }

    /// <summary>Collects (instrument, service, method, result) for one service.</summary>
    private sealed class Points : IDisposable
    {
        private readonly MeterListener _listener = new();
        public readonly ConcurrentQueue<(string Instrument, string? Method, string? Result)> Items = new();
        public readonly ConcurrentQueue<(string Instrument, string? ErrorKind)> Errors = new();

        public Points(string service)
        {
            _listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == SharedMetaMeters.MeterName) l.EnableMeasurementEvents(i); };
            void Add(Instrument i, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                string? s = null, m = null, r = null, e = null;
                foreach (var t in tags)
                {
                    if (t.Key == "service") s = t.Value as string;
                    else if (t.Key == "method") m = t.Value as string;
                    else if (t.Key == "result") r = t.Value as string;
                    else if (t.Key == "error_kind") e = t.Value as string;
                }
                if (s == service) Items.Enqueue((i.Name, m, r));
                if (s == service && e != null) Errors.Enqueue((i.Name, e));
            }
            _listener.SetMeasurementEventCallback<double>((i, _, tags, _) => Add(i, tags));
            _listener.SetMeasurementEventCallback<long>((i, _, tags, _) => Add(i, tags));
            _listener.Start();
        }

        public bool Has(string instrument, string method, string result)
            => Items.Any(p => p.Instrument == instrument && p.Method == method && p.Result == result);

        // Entity-grain instruments read the silo's telemetry options (default Annotated), so the
        // test service's methods are folded into _other there; the handler uses the test's options.
        public bool HasFolded(string instrument, string method, string result)
            => Items.Any(p => p.Instrument == instrument && (p.Method == method || p.Method == MethodTags.OtherMethod) && p.Result == result);

        public void Dispose() => _listener.Dispose();
    }

    [Fact(Timeout = 30_000)]
    public async Task FailedMethod_IsErrorAtTheEntityAndAtTheTransportEdge_AndForObservers()
    {
        using var points = new Points("IFailureService");
        var observer = new ServerCalls();
        var server = new InProcessServer(_fixture.CreateHandlerFactory(telemetry: Telemetry(observer)));
        await using var client = new TestClientSetup(server, "tel-fail-" + Guid.NewGuid().ToString("N")[..6]);
        await client.ConnectAsync();
        var api = await client.CreateResolver().GetServiceAsync<FailureServiceApiClient>($"tel_fail_{Guid.NewGuid():N}");

        await Assert.ThrowsAnyAsync<Exception>(() => api.AddThenThrowAsync(1));

        Assert.True(points.HasFolded("sharedmeta.entity.rpc.duration", "AddThenThrow", MetaCallResults.Error));
        Assert.True(points.Has("sharedmeta.server.rpc.total_duration", "AddThenThrow", MetaCallResults.Error));
        Assert.False(points.Has("sharedmeta.server.rpc.total_duration", "AddThenThrow", MetaCallResults.Success));
        var call = Assert.Single(observer.Calls, c => c.Method == "AddThenThrow");
        Assert.Equal(MetaCallResults.Error, call.Result);
        Assert.Equal(MetaCallErrorKinds.ProviderError, call.ErrorKind);
    }

    [Fact(Timeout = 30_000)]
    public async Task CallWithoutThePermission_HasItsOwnErrorKind()
    {
        using var points = new Points("ICounterService");
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, "tel-perm-" + Guid.NewGuid().ToString("N")[..6]);
        await client.ConnectAsync();
        var entity = $"tel_perm_{Guid.NewGuid():N}";
        await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entity);

        // Past the client's own check.
        var response = await client.Connection.RpcCallAsync(new RpcCallRequest
        {
            EntityId = entity,
            StateTypeId = TestStateTypeIds.Of<CounterState>(),
            RequestId = 1,
            MethodId = Ids.ICounterService_CheatSetSum_v0,
            Payload = client.MetaClient.Serializer.Pack(9999),
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });

        Assert.Contains("permission", response.Error ?? response.Operations.First(o => o.RequestId == 1).ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(points.Errors, e => e == ("sharedmeta.entity.rpc.duration", MetaCallErrorKinds.PermissionDenied));
    }

    /// <summary>
    /// A client built for another server version is refused in all three entries, and all three have to
    /// show it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task RefusedQueryAndSignal_AreCountedAndReported_LikeARefusedCall()
    {
        var refused = new ConcurrentQueue<(string? Service, string? Reason)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Name == "sharedmeta.compat.method_rejected.count") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? service = null, reason = null;
            foreach (var t in tags)
            {
                if (t.Key == "service") service = t.Value as string;
                else if (t.Key == "reason") reason = t.Value as string;
            }
            refused.Enqueue((service, reason));
        });
        listener.Start();

        var observer = new ServerCalls();
        var server = new InProcessServer(_fixture.CreateHandlerFactory(telemetry: Telemetry(observer)));
        var player = "tel-ref-" + Guid.NewGuid().ToString("N")[..6];
        await using var client = new TestClientSetup(server, player);
        await client.ConnectAsync();

        var entity = $"tel_ref_{Guid.NewGuid():N}";
        await client.Connection.QueryCallAsync(new QueryCallRequest { EntityId = entity, MethodId = Ids.IPrivateVaultService_Deposit_v0 });
        await client.Connection.SignalCallAsync(new SignalCallRequest { EntityId = entity, MethodId = Ids.IPrivateVaultService_Deposit_v0 });
        await client.Connection.QueryCallAsync(new QueryCallRequest { EntityId = entity, MethodId = 60_000 });

        Assert.Equal(2, refused.Count(r => r == ("IPrivateVaultService", "not_callable")));
        Assert.Contains(refused, r => r.Reason == "out_of_range");
        var calls = observer.Calls.Where(c => c.EntityId == entity).ToList();
        Assert.Equal(new[] { MetaCallOps.Query, MetaCallOps.Signal, MetaCallOps.Query }, calls.Select(c => c.Op));
        Assert.All(calls, c => Assert.Equal((MetaCallResults.Rejected, MetaCallErrorKinds.Rejected), (c.Result, c.ErrorKind)));
        Assert.All(calls, c => Assert.Equal(player, c.PlayerId));
    }

    /// <summary>A server fault during the handshake is not a client that was turned away.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ConnectThatThrows_IsAnError_NotARefusal()
    {
        var results = new ConcurrentQueue<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Name == "sharedmeta.session.connect.duration") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => { foreach (var t in tags) if (t.Key == "result") results.Enqueue(t.Value as string); });
        listener.Start();

        var player = "tel-con-" + Guid.NewGuid().ToString("N")[..6];
        await using var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), player);
        var session = _fixture.GrainFactory.GetGrain<SharedMeta.Server.Core.Session.ISessionManager>(player).GetGrainId();
        using (LostAnswerFilter.Before(session, nameof(SharedMeta.Server.Core.Session.ISessionManager.ConnectAsync), _ => throw new InvalidOperationException("Injected")))
            await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync());

        Assert.Contains("error", results);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerSpan_ContinuesOnlyTheClientTrace_NeverTheAmbientActivity(bool acceptClientTrace)
    {
        var serverSpans = new ConcurrentQueue<Activity>();
        using var outerSource = new ActivitySource("Tel.Review.Outer");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SharedMetaActivities.SourceName || s.Name == outerSource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.OperationName == SharedMetaActivities.SpanServerRpc) serverSpans.Enqueue(a); },
        };
        ActivitySource.AddActivityListener(listener);

        var server = new InProcessServer(_fixture.CreateHandlerFactory(
            telemetry: Telemetry(configure: o => o.AcceptClientTraceContext = acceptClientTrace)));
        var player = "tel-amb-" + Guid.NewGuid().ToString("N")[..6];
        await using var client = new TestClientSetup(server, player);
        await client.ConnectAsync();
        var counter = await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>($"tel_amb_{Guid.NewGuid():N}");

        // The host's span is ambient on the client flow; InProcess runs the handler on the same
        // flow, the way ASP.NET's request / connection activity is ambient on a real server.
        using (var outer = outerSource.StartActivity("host.operation")!)
        {
            await counter.AddValueAsync(1, 1);
            var span = Assert.Single(serverSpans);
            if (acceptClientTrace)
                Assert.Equal(outer.TraceId, span.TraceId);   // client joined the host trace and sent it
            else
                Assert.NotEqual(outer.TraceId, span.TraceId); // policy: own trace, ambient ignored
            Assert.Same(outer, Activity.Current);             // the flow gets its own activity back
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task QueryAndSignal_AreMeasured_AndQueryReachesTheClientObserver()
    {
        using var points = new Points("ICounterService");
        var clientCalls = new ClientCalls();
        var server = new InProcessServer(_fixture.CreateHandlerFactory(telemetry: Telemetry()));
        await using var client = new TestClientSetup(server, "tel-qs-" + Guid.NewGuid().ToString("N")[..6],
            telemetry: new MetaClientTelemetryOptions { CallObserver = clientCalls });
        await client.ConnectAsync();
        var entityId = $"tel_qs_{Guid.NewGuid():N}";
        var counter = await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await counter.AddValueAsync(2, 1);

        var query = new CounterServiceQueryApi(client.Connection, client.Serializer, clientCalls).EntityApi(entityId);
        Assert.Equal(2, await query.PeekSumAsync());
        counter.NotifyHeartbeatSignal(DateTime.UtcNow.Ticks);

        for (int i = 0; i < 100 && !points.HasFolded("sharedmeta.entity.signal.count", "NotifyHeartbeat", MetaCallResults.Success); i++)
            await Task.Delay(20);

        Assert.True(points.HasFolded("sharedmeta.entity.query.duration", "PeekSum", MetaCallResults.Success));
        Assert.True(points.HasFolded("sharedmeta.entity.signal.count", "NotifyHeartbeat", MetaCallResults.Success));
        var q = Assert.Single(clientCalls.Calls, c => c.Op == MetaCallOps.Query);
        Assert.Equal("PeekSum", q.Method);
        Assert.Equal(32, q.CallId.Length);
        Assert.Contains(clientCalls.Calls, c => c.Op == MetaCallOps.Signal && c.Method == "NotifyHeartbeat");
    }

    /// <summary>Collects the tags of one instrument.</summary>
    private sealed class Recorded : IDisposable
    {
        private readonly MeterListener _listener = new();
        public readonly ConcurrentQueue<Dictionary<string, object?>> Items = new();

        public Recorded(string instrument)
        {
            _listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == SharedMetaMeters.MeterName && i.Name == instrument) l.EnableMeasurementEvents(i); };
            void Add(ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var item = new Dictionary<string, object?>();
                foreach (var t in tags) item[t.Key] = t.Value;
                Items.Enqueue(item);
            }
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) => Add(tags));
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) => Add(tags));
            _listener.Start();
        }

        public int Count(string tag, string value) => Items.Count(i => i.TryGetValue(tag, out var v) && Equals(v, value));

        public async Task<bool> SoonAsync(string tag, string value)
        {
            for (int i = 0; i < 250 && Count(tag, value) == 0; i++) await Task.Delay(20);
            return Count(tag, value) > 0;
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>The provider swallows what goes wrong in a signal; the metric is the only place where it shows.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignalThatFailedOrWasRefused_IsCountedAsAnError(bool refused)
    {
        using var signals = new Recorded("sharedmeta.entity.signal.count");
        var grain = _fixture.GrainFactory.GetGrain<SharedMeta.Server.Core.Grains.IEntityGrain<CounterState>>($"tel_sig_{Guid.NewGuid():N}");
        SharedMeta.Core.RpcCall Signal(ushort methodId, byte[] payload)
            => new() { MethodId = methodId, Payload = payload, CallerId = "eve", ServerTimeTicks = DateTime.UtcNow.Ticks };

        await grain.HandleSignalAsync(refused
            ? Signal(Ids.ICounterService_Reset_v0, Array.Empty<byte>())
            : Signal(Ids.ICounterService_NotifyHeartbeat_v0, new byte[] { 1 }));
        Assert.True(await signals.SoonAsync("result", MetaCallResults.Error));
        Assert.Equal(0, signals.Count("result", MetaCallResults.Success));

        // The next one is judged on its own.
        await grain.HandleSignalAsync(Signal(Ids.ICounterService_NotifyHeartbeat_v0, _fixture.Serializer.Pack(5L).ToArray()));
        Assert.True(await signals.SoonAsync("result", MetaCallResults.Success));
        Assert.Equal(1, signals.Count("result", MetaCallResults.Error));
    }

    [Fact(Timeout = 30_000)]
    public async Task StateWrittenAtDeactivation_IsMeasured()
    {
        using var policy = _fixture.UsePersistencePolicy(PersistencePolicy.OnDeactivationOnly());
        using var writes = new Recorded("sharedmeta.persistence.write.duration");
        var grain = _fixture.GrainFactory.GetGrain<SharedMeta.Server.Core.Grains.IEntityGrain<CounterState>>($"tel_write_{Guid.NewGuid():N}");
        var call = new SharedMeta.Core.RpcCall
        {
            MethodId = Ids.ICounterService_Reset_v0, Payload = Array.Empty<byte>(), CallerId = "p", ServerTimeTicks = DateTime.UtcNow.Ticks,
        };
        await grain.HandleCallAsync(call); // creates the entity, which is written at once
        await grain.HandleCallAsync(call);
        Assert.Equal(1, writes.Count("state_type", nameof(CounterState)));

        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();

        for (int i = 0; i < 250 && writes.Count("state_type", nameof(CounterState)) < 2; i++) await Task.Delay(20);
        Assert.Equal(2, writes.Count("state_type", nameof(CounterState)));
    }

    [Fact(Timeout = 30_000)]
    public async Task ClientSignatureLookup_CountsHitsAndMisses()
    {
        var signature = GameServiceDiscoveryBase.ClientSignature;
        await new SharedMeta.Server.Core.Session.ClientSignatureRegistry(_fixture.GrainFactory).RegisterAsync(signature);
        var registry = new SharedMeta.Server.Core.Session.ClientSignatureRegistry(_fixture.GrainFactory);
        using var lookups = new Recorded("sharedmeta.compat.signature_cache.lookup");

        Assert.NotNull(await registry.TryGetAnnotatedAsync(signature.SignatureHash));
        Assert.Equal((0, 1), (lookups.Count("result", "hit"), lookups.Count("result", "miss")));
        Assert.NotNull(await registry.TryGetAnnotatedAsync(signature.SignatureHash));
        Assert.Equal((1, 1), (lookups.Count("result", "hit"), lookups.Count("result", "miss")));
    }
}
