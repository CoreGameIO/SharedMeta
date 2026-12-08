using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.Client.Telemetry;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Client-side collection and delivery of client metrics.</summary>
[Collection(TestClusterCollection.Name)]
public class ClientMetricsClientTests
{
    private readonly TestClusterFixture _fixture;

    public ClientMetricsClientTests(TestClusterFixture fixture) => _fixture = fixture;

    private sealed class FakeUploader : IClientMetricsUploader
    {
        public readonly ConcurrentQueue<(byte[] Body, string? Token)> Uploads = new();
        public readonly Queue<Func<int>> Script = new();

        public Task<int> UploadAsync(string url, byte[] body, string? bearerToken, CancellationToken cancellation)
        {
            Uploads.Enqueue((body, bearerToken));
            var next = Script.Count > 0 ? Script.Dequeue() : () => 202;
            return Task.FromResult(next());
        }
    }

    private sealed class FixedToken : SharedMeta.Core.Auth.IAccessTokenSource
    {
        public string? PlayerId => "p";
        public Task<string?> GetTokenAsync(CancellationToken cancellation = default) => Task.FromResult<string?>("jwt-1");
        public void Invalidate() { }
    }

    private static readonly MemoryPackMetaSerializer Serializer = new();

    private static ClientMetricsReport Decode(byte[] body) => Serializer.Unpack<ClientMetricsReport>(body);

    private static long Count(ClientHistogramSeries s) => s.BucketCounts!.Sum();

    private static ClientMetricsReportingOptions Reporting(FakeUploader uploader) => new()
    {
        Url = "http://metrics.test/meta/client-metrics",
        Uploader = uploader,
        AutoFlush = false,
        Platform = "Android",
    };

    private MetaClient NewClient(FakeUploader uploader, Action<ClientMetricsReportingOptions>? configure = null)
    {
        var reporting = Reporting(uploader);
        configure?.Invoke(reporting);
        return new MetaClient(new InProcessServer(_fixture.CreateHandlerFactory()).CreateConnection(), Serializer, new MetaClientOptions
        {
            PlayerId = "cm-" + Guid.NewGuid().ToString("N")[..8],
            ClientAppVersion = "1.4.3",
            AccessTokenSource = new FixedToken(),
            Telemetry = new MetaClientTelemetryOptions { Reporting = reporting },
        });
    }

    [Fact(Timeout = 30_000)]
    public async Task CallsAndConnect_AreReported_AndASecondFlushSendsNothing()
    {
        var uploader = new FakeUploader();
        await using var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()),
            "cm-e2e-" + Guid.NewGuid().ToString("N")[..6],
            telemetry: new MetaClientTelemetryOptions { Reporting = Reporting(uploader) });
        await client.ConnectAsync();
        var entityId = $"cm_e2e_{Guid.NewGuid():N}";
        var counter = await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await counter.AddValueAsync(1, 1);
        await counter.AddValueAsync(2, 1);
        var query = new CounterServiceQueryApi(client.Connection, client.Serializer, client.MetaClient.CallObserver).EntityApi(entityId);
        await query.PeekSumAsync();
        counter.NotifyHeartbeatSignal(DateTime.UtcNow.Ticks);

        Assert.True(await client.MetaClient.Metrics!.FlushAsync());

        var (body, _) = Assert.Single(uploader.Uploads);
        var report = Decode(body);
        Assert.Equal("1.0.0", report.ClientVersion);
        Assert.Equal("Android", report.Platform);
        Assert.True(report.WindowMs >= 0);

        var calls = report.Histograms!.Where(h => h.Name == SharedMetaClientMetricDefinitions.CallDuration.Name).ToList();
        var rpc = Assert.Single(calls, h => h.TagValues![0] == "rpc");
        Assert.Equal(new[] { "rpc", "ICounterService", "Add", "success" }, rpc.TagValues); // method alias
        Assert.Equal(2, Count(rpc));
        Assert.Equal(SharedMetaClientMetricDefinitions.CallDuration.BoundsHash, rpc.BoundsHash);
        Assert.True(rpc.Sum > 0);
        Assert.Single(calls, h => h.TagValues![0] == "query" && h.TagValues[2] == "PeekSum");
        Assert.Contains(report.Counters!, c => c.Name == SharedMetaClientMetricDefinitions.SignalCount.Name
                                               && c.TagValues![1] == "NotifyHeartbeat" && c.Value == 1);

        var connect = Assert.Single(report.Histograms!, h => h.Name == SharedMetaClientMetricDefinitions.ConnectDuration.Name);
        Assert.Equal(new[] { "cold", "success" }, connect.TagValues);
        var transitions = report.Counters!.Where(c => c.Name == SharedMetaClientMetricDefinitions.ConnectionTransition.Name)
            .Select(c => (c.TagValues![0], c.TagValues[1])).ToList();
        Assert.Contains(("disconnected", "connecting"), transitions);
        Assert.Contains(("connecting", "connected"), transitions);

        // Everything above was accepted: nothing left to send.
        Assert.True(await client.MetaClient.Metrics.FlushAsync());
        Assert.Single(uploader.Uploads);
    }

    [Fact(Timeout = 30_000)]
    public async Task UndeliveredReport_IsCarriedIntoTheNext_AndTheTokenIsSent()
    {
        var uploader = new FakeUploader();
        uploader.Script.Enqueue(() => 503);
        uploader.Script.Enqueue(() => throw new HttpRequestException("offline"));
        await using var client = NewClient(uploader);
        var fps = new ClientMetricDefinition("game.fps", ClientMetricKind.Histogram, ClientMetricBuckets.Fps);
        var h = client.Metrics!.Histogram(fps);

        h.Record(60);
        Assert.False(await client.Metrics.FlushAsync());
        h.Record(30);
        Assert.False(await client.Metrics.FlushAsync());
        h.Record(30);
        Assert.True(await client.Metrics.FlushAsync());

        Assert.Equal(3, uploader.Uploads.Count);
        var (body, token) = uploader.Uploads.Last();
        Assert.Equal("jwt-1", token);
        var series = Assert.Single(Decode(body).Histograms!);
        Assert.Equal(3, Count(series));
        Assert.Equal(120, series.Sum);
        var idx30 = (ushort)ClientMetricBuckets.BucketIndex(ClientMetricBuckets.Fps, 30);
        Assert.Equal(2, series.BucketCounts![Array.IndexOf(series.BucketIndexes!, idx30)]);
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectedReport_IsDropped_NotRetried()
    {
        var uploader = new FakeUploader();
        uploader.Script.Enqueue(() => 400);
        await using var client = NewClient(uploader);
        var c = client.Metrics!.Counter(ClientMetricDefinition.Counter("game.clicks"));

        c.Add(5);
        Assert.False(await client.Metrics.FlushAsync());
        c.Add(1);
        Assert.True(await client.Metrics.FlushAsync());

        Assert.Equal(1, Assert.Single(Decode(uploader.Uploads.Last().Body).Counters!).Value);
    }

    [Fact(Timeout = 30_000)]
    public async Task Unauthorized_IsRetried_NotDropped()
    {
        // The token may be refreshed by the next report, or the player not logged in yet.
        var uploader = new FakeUploader();
        uploader.Script.Enqueue(() => 401);
        await using var client = NewClient(uploader);
        var c = client.Metrics!.Counter(ClientMetricDefinition.Counter("game.clicks"));

        c.Add(5);
        Assert.False(await client.Metrics.FlushAsync());
        c.Add(1);
        Assert.True(await client.Metrics.FlushAsync());

        Assert.Equal(6, Assert.Single(Decode(uploader.Uploads.Last().Body).Counters!).Value);
    }

    [Fact(Timeout = 30_000)]
    public async Task NegativeSamples_AreIgnored()
    {
        var uploader = new FakeUploader();
        await using var client = NewClient(uploader);
        var h = client.Metrics!.Histogram(new ClientMetricDefinition("game.load", ClientMetricKind.Histogram, ClientMetricBuckets.LatencyMs));

        h.Record(-5);
        h.Record(40);

        Assert.True(await client.Metrics.FlushAsync());
        var series = Assert.Single(Decode(uploader.Uploads.Single().Body).Histograms!);
        Assert.Equal(1, Count(series));
        Assert.Equal(40, series.Sum);
    }

    [Fact(Timeout = 30_000)]
    public async Task DataOlderThanMaxUnsentAge_IsDropped()
    {
        var uploader = new FakeUploader();
        uploader.Script.Enqueue(() => 503);
        await using var client = NewClient(uploader, r => r.MaxUnsentAge = TimeSpan.Zero);
        client.Metrics!.Counter(ClientMetricDefinition.Counter("game.clicks")).Add(1);

        Assert.False(await client.Metrics.FlushAsync());
        Assert.True(await client.Metrics.FlushAsync());

        Assert.Single(uploader.Uploads);
    }

    [Fact(Timeout = 30_000)]
    public async Task TagValues_AreFoldedOnTheClient()
    {
        var uploader = new FakeUploader();
        await using var client = NewClient(uploader);
        var def = ClientMetricDefinition.Counter("game.events",
            ClientMetricTag.Free("scene", maxValues: 2), ClientMetricTag.OneOf("kind", "a", "b"));
        var c = client.Metrics!.Counter(def);

        c.Add(1, "s1", "a");
        c.Add(1, "s2", "b");
        c.Add(1, "s3", "a");                       // third scene → _other
        c.Add(1, "s1", "zzz");                     // not an allowed kind → _other
        c.Add(1, new string('x', 100), "a");       // too long → _other
        c.Add(1, "s1\u0001", "a");                 // control character → _other
        c.Add(1, "only-one-tag");                  // wrong arity → dropped

        Assert.True(await client.Metrics.FlushAsync());
        var series = Decode(uploader.Uploads.Single().Body).Counters!
            .ToDictionary(s => string.Join("|", s.TagValues!), s => s.Value);
        Assert.Equal(1, series["s1|a"]);
        Assert.Equal(1, series["s2|b"]);
        Assert.Equal(3, series["_other|a"]);
        Assert.Equal(1, series["s1|_other"]);
        Assert.Equal(4, series.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task BackgroundReconnect_IsTimed_AndTransitionsCounted()
    {
        var uploader = new FakeUploader();
        await using var client = NewClient(uploader);
        var m = client.Metrics!;
        m.OnColdConnect(true, 12);
        m.OnConnectionStatus(ConnectionStatus.Reconnecting);
        m.OnConnectionStatus(ConnectionStatus.Reconnecting); // repeated: no transition, timer not restarted
        m.OnConnectionStatus(ConnectionStatus.Reconnected);
        m.OnConnectionStatus(ConnectionStatus.Connected);
        m.OnConnectionStatus(ConnectionStatus.Reconnecting);
        m.OnConnectionStatus(ConnectionStatus.Failed);

        Assert.True(await m.FlushAsync());
        var report = Decode(uploader.Uploads.Single().Body);
        var connects = report.Histograms!.Where(h => h.Name == SharedMetaClientMetricDefinitions.ConnectDuration.Name)
            .ToDictionary(h => string.Join("|", h.TagValues!), Count);
        Assert.Equal(1, connects["cold|success"]);
        Assert.Equal(1, connects["reconnect|success"]);
        Assert.Equal(1, connects["reconnect|failed"]);
        var transitions = report.Counters!.Where(c => c.Name == SharedMetaClientMetricDefinitions.ConnectionTransition.Name)
            .ToDictionary(c => string.Join(">", c.TagValues!), c => c.Value);
        Assert.Equal(2, transitions["connected>reconnecting"]);
        Assert.Equal(1, transitions["reconnecting>reconnected"]);
        Assert.Equal(1, transitions["reconnected>connected"]);
        Assert.Equal(1, transitions["reconnecting>failed"]);
    }

    [Fact(Timeout = 30_000)]
    public async Task Recovery_ThroughDisconnected_IsStillTimed()
    {
        var uploader = new FakeUploader();
        await using var client = NewClient(uploader);
        var m = client.Metrics!;
        m.OnColdConnect(true, 12);
        // SessionRecoveryAction.Restart: the dispatcher reports Disconnected before the new session.
        m.OnConnectionStatus(ConnectionStatus.Reconnecting);
        m.OnConnectionStatus(ConnectionStatus.Reconnected);
        m.OnConnectionStatus(ConnectionStatus.Disconnected);
        m.OnConnectionStatus(ConnectionStatus.Connected);
        // A transport that runs out of attempts: Disconnected, then Failed.
        m.OnConnectionStatus(ConnectionStatus.Reconnecting);
        m.OnConnectionStatus(ConnectionStatus.Disconnected);
        m.OnConnectionStatus(ConnectionStatus.Failed);
        // A plain disconnect outside recovery is not a reconnect.
        m.OnConnectionStatus(ConnectionStatus.Disconnected);
        m.OnColdConnect(true, 9);

        Assert.True(await m.FlushAsync());
        var connects = Decode(uploader.Uploads.Single().Body).Histograms!
            .Where(h => h.Name == SharedMetaClientMetricDefinitions.ConnectDuration.Name)
            .ToDictionary(h => string.Join("|", h.TagValues!), Count);
        Assert.Equal(1, connects["reconnect|success"]);
        Assert.Equal(1, connects["reconnect|failed"]);
        Assert.Equal(2, connects["cold|success"]);
    }

    [Fact(Timeout = 30_000)]
    public async Task BroadcastQueueDelay_CountsPureBroadcastsOnly()
    {
        var delays = new List<double>();
        var ordering = new OrderedDispatcher(_ => { }) { BroadcastQueueDelay = delays.Add };
        ordering.Push(new SessionResponse { SequenceNumber = 1 }, isReply: true);
        ordering.Push(new SessionResponse { SequenceNumber = 2 }, isReply: false);
        await Task.Delay(40);

        Assert.Equal(2, ordering.Drain(repliesOnly: false, () => false));
        var delay = Assert.Single(delays);
        Assert.InRange(delay, 30, 10_000);
    }

    [Fact(Timeout = 30_000)]
    public async Task BroadcastFromAnotherPlayer_IsReportedAsQueueDelay()
    {
        var uploader = new FakeUploader();
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var entityId = $"cm_bq_{Guid.NewGuid():N}";
        await using var watcher = new TestClientSetup(server, "cm-bq-w-" + Guid.NewGuid().ToString("N")[..6],
            telemetry: new MetaClientTelemetryOptions { Reporting = Reporting(uploader) });
        await using var actor = new TestClientSetup(server, "cm-bq-a-" + Guid.NewGuid().ToString("N")[..6]);
        await watcher.ConnectAsync();
        await actor.ConnectAsync();
        var watched = await watcher.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        var acting = await actor.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);

        await acting.AddValueAsync(4, 1);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (watched.State.Sum != 4 && DateTime.UtcNow < deadline)
        {
            watcher.MetaClient.Dispatcher.ProcessPendingBroadcasts();
            await Task.Delay(10);
        }
        Assert.Equal(4, watched.State.Sum);

        Assert.True(await watcher.MetaClient.Metrics!.FlushAsync());
        var series = Assert.Single(Decode(uploader.Uploads.Single().Body).Histograms!,
            h => h.Name == SharedMetaClientMetricDefinitions.BroadcastQueueDelay.Name);
        Assert.True(Count(series) >= 1);
        Assert.Empty(series.TagValues!);
    }

    [Fact]
    public void ReportingWithoutUrl_IsRejectedAtConstruction()
    {
        var reporting = Reporting(new FakeUploader());
        reporting.Url = "";
        Assert.Throws<ArgumentException>(() => new MetaClient(new InProcessServer(_fixture.CreateHandlerFactory()).CreateConnection(),
            Serializer, new MetaClientOptions { Telemetry = new MetaClientTelemetryOptions { Reporting = reporting } }));
    }

    [Fact]
    public void WithoutReporting_NothingIsCollected_AndTheUserObserverIsUsedAsIs()
    {
        var observer = new NullObserver();
        using var client = new MetaClient(new InProcessServer(_fixture.CreateHandlerFactory()).CreateConnection(), Serializer,
            new MetaClientOptions { Telemetry = new MetaClientTelemetryOptions { CallObserver = observer } });
        Assert.Null(client.Metrics);
        Assert.Same(observer, client.CallObserver);
    }

    private sealed class NullObserver : IMetaClientCallObserver
    {
        public void OnCallCompleted(in MetaCallInfo call) { }
    }
}
