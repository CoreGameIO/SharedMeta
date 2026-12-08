using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedMeta.Client;
using SharedMeta.Client.Telemetry;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server;
using SharedMeta.Server.Core.Telemetry;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Validation, export and the HTTP endpoint of client metrics.</summary>
[Collection(TestClusterCollection.Name)]
public class ClientMetricsServerTests
{
    private readonly TestClusterFixture _fixture;

    public ClientMetricsServerTests(TestClusterFixture fixture) => _fixture = fixture;

    private sealed class FixedMonitor(MetaTelemetryOptions value) : IOptionsMonitor<MetaTelemetryOptions>
    {
        public MetaTelemetryOptions CurrentValue => value;
        public MetaTelemetryOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MetaTelemetryOptions, string?> listener) => null;
    }

    private static MetaServerSignature Signature() => new()
    {
        Methods = new List<ServerMethodEntry>
        {
            new() { ServiceName = "IShop", Alias = "Buy", GlobalIndex = 0, StateTypeName = "Game.ShopState", Mode = ExecutionMode.Server, Metrics = MetaMetrics.On },
            new() { ServiceName = "IShop", Alias = "Peek", GlobalIndex = 1, StateTypeName = "Game.ShopState", Mode = ExecutionMode.Query },
        }
    };

    private static readonly ClientMetricDefinition Fps = new("game.fps", ClientMetricKind.Histogram, ClientMetricBuckets.Fps,
        ClientMetricTag.Free("scene", maxValues: 2)) { SegmentByClient = true };

    private static ClientMetricsNormalizer Normalizer(ClientMetricsOptions? options = null)
    {
        options ??= new ClientMetricsOptions().Allow(Fps);
        return new ClientMetricsNormalizer(options,
            new SharedMetaTelemetry(new FixedMonitor(new MetaTelemetryOptions()), null, null), Signature());
    }

    private static ClientHistogramSeries Call(string service, string method, string result = "success", long count = 1) => new()
    {
        Name = SharedMetaClientMetricDefinitions.CallDuration.Name,
        TagValues = new[] { "rpc", service, method, result },
        BoundsHash = SharedMetaClientMetricDefinitions.CallDuration.BoundsHash,
        BucketIndexes = new ushort[] { 4 },
        BucketCounts = new[] { count },
        Sum = 7 * count,
    };

    private static ClientHistogramSeries FpsSeries(string scene, uint? hash = null) => new()
    {
        Name = "game.fps",
        TagValues = new[] { scene },
        BoundsHash = hash ?? Fps.BoundsHash,
        BucketIndexes = new ushort[] { 8 },
        BucketCounts = new long[] { 3 },
        Sum = 180,
    };

    [Fact]
    public void Normalizer_FoldsMethodsThroughTheServerTable_AndAddsMode()
    {
        var batch = Normalizer().Normalize(new ClientMetricsReport
        {
            ClientVersion = "2.3.9", Platform = "IPhonePlayer",
            Histograms = new() { Call("IShop", "Buy"), Call("IShop", "Peek"), Call("IShop", "<script>") },
        }, "p1");

        Assert.Equal("p1", batch.PlayerId);
        Assert.Equal("ios", batch.Platform);
        Assert.Equal("2.3", batch.ClientVersion);
        var tags = batch.Histograms.Select(h => (string.Join(",", h.TagValues), h.Mode)).ToList();
        Assert.Contains(("rpc,IShop,Buy,success", "server"), tags);          // Metrics = On
        Assert.Contains(("rpc,IShop,_other,success", "query"), tags);        // default Annotated: folded
        Assert.Contains(("rpc,_unknown,_unknown,success", "_unknown"), tags); // client string never a label
        var buy = batch.Histograms.First(h => h.TagValues[2] == "Buy");
        Assert.Equal(1, buy.Count);
        Assert.Equal(1, buy.BucketCounts[4]);
        Assert.Equal(ClientMetricBuckets.LatencyMs.Length + 1, buy.BucketCounts.Length);
    }

    [Fact]
    public void Normalizer_DropsWhatItCannotTrust()
    {
        var batch = Normalizer().Normalize(new ClientMetricsReport
        {
            Histograms = new()
            {
                FpsSeries("menu", hash: 12345),                                        // other bounds
                new ClientHistogramSeries { Name = "game.undeclared", TagValues = Array.Empty<string>() },
                new ClientHistogramSeries { Name = "game.fps", TagValues = new[] { "menu" }, BoundsHash = Fps.BoundsHash,
                    BucketIndexes = new ushort[] { 99 }, BucketCounts = new long[] { 1 } },          // index out of range
                new ClientHistogramSeries { Name = "game.fps", TagValues = new[] { "menu" }, BoundsHash = Fps.BoundsHash,
                    BucketIndexes = new ushort[] { 1 }, BucketCounts = new long[] { -5 } },          // negative
                new ClientHistogramSeries { Name = "game.fps", TagValues = new[] { "a", "b" }, BoundsHash = Fps.BoundsHash,
                    BucketIndexes = new ushort[] { 1 }, BucketCounts = new long[] { 1 } },           // arity
                new ClientHistogramSeries { Name = "game.fps", TagValues = new[] { "menu" }, BoundsHash = Fps.BoundsHash,
                    BucketIndexes = new ushort[] { 1 }, BucketCounts = new long[] { 2_000_000 } },   // too large
            },
            Counters = new() { new ClientCounterSeries { Name = "game.fps", TagValues = new[] { "menu" }, Value = 1 } }, // kind
        }, "p1");

        Assert.Empty(batch.Histograms);
        Assert.Empty(batch.Counters);
    }

    [Fact]
    public void Normalizer_RejectsOverflowingCounts_AndSumsTheBucketsCannotHold()
    {
        static ClientHistogramSeries Series(ushort[] indexes, long[] counts, double sum) => new()
        {
            Name = "game.fps", TagValues = new[] { "menu" }, BoundsHash = Fps.BoundsHash,
            BucketIndexes = indexes, BucketCounts = counts, Sum = sum,
        };
        double Normalized(ClientHistogramSeries s)
            => Normalizer().Normalize(new ClientMetricsReport { Histograms = new() { s } }, "p").Histograms.SingleOrDefault()?.Sum ?? double.NaN;

        // Bucket 8 of the Fps preset is (50, 60]; bucket 13 is (144, +Inf).
        Assert.Equal(double.NaN, Normalized(Series(new ushort[] { 8, 8 }, new[] { 500_000L, long.MaxValue }, 0))); // total would wrap negative
        Assert.Equal(double.NaN, Normalized(Series(Enumerable.Repeat((ushort)8, 15).ToArray(), Enumerable.Repeat(1L, 15).ToArray(), 15 * 55))); // more entries than buckets
        Assert.Equal(double.NaN, Normalized(Series(new ushort[] { 8 }, new long[] { 3 }, -1)));      // negative: a counter reset fleet-wide
        Assert.Equal(double.NaN, Normalized(Series(new ushort[] { 8 }, new long[] { 3 }, 100)));     // below 3 × 50
        Assert.Equal(165, Normalized(Series(new ushort[] { 8 }, new long[] { 3 }, 165)));            // consistent: kept as is
        Assert.Equal(180, Normalized(Series(new ushort[] { 8 }, new long[] { 3 }, 1e300)));          // clamped to 3 × 60
        Assert.Equal(144_000, Normalized(Series(new ushort[] { 13 }, new long[] { 1 }, 1e300)));     // overflow sample: 1000 × top bound
        Assert.Equal("_other", Normalizer().Normalize(new ClientMetricsReport { Histograms = new() { FpsSeries("a\u001fb") } }, "p")
            .Histograms.Single().TagValues[0]);                                                         // control chars could forge series keys
    }

    [Fact]
    public void Normalizer_Anonymous_KeepsOnlyAnonymousMetrics()
    {
        var batch = Normalizer().Normalize(new ClientMetricsReport
        {
            Histograms = new()
            {
                Call("IShop", "Buy"),
                new ClientHistogramSeries
                {
                    Name = SharedMetaClientMetricDefinitions.ConnectDuration.Name, TagValues = new[] { "cold", "failed" },
                    BoundsHash = SharedMetaClientMetricDefinitions.ConnectDuration.BoundsHash,
                    BucketIndexes = new ushort[] { 20 }, BucketCounts = new long[] { 1 }, Sum = 3000,
                },
            },
        }, playerId: null);

        var h = Assert.Single(batch.Histograms);
        Assert.Same(SharedMetaClientMetricDefinitions.ConnectDuration, h.Definition);
    }

    [Fact]
    public void Normalizer_CapsTagValues_ClientVersions_AndSeries()
    {
        var options = new ClientMetricsOptions { MaxClientVersions = 2, MaxSeriesPerReport = 3 }.Allow(Fps);
        var normalizer = Normalizer(options);
        Assert.Equal("1.0", normalizer.Normalize(new ClientMetricsReport { ClientVersion = "1.0.5" }, "p").ClientVersion);
        Assert.Equal("1.1", normalizer.Normalize(new ClientMetricsReport { ClientVersion = "1.1" }, "p").ClientVersion);
        Assert.Equal("other", normalizer.Normalize(new ClientMetricsReport { ClientVersion = "1.2" }, "p").ClientVersion);
        Assert.Equal("1.0", normalizer.Normalize(new ClientMetricsReport { ClientVersion = "1.0.9" }, "p").ClientVersion);

        var batch = normalizer.Normalize(new ClientMetricsReport
        {
            Histograms = new() { FpsSeries("menu"), FpsSeries("battle"), FpsSeries("shop"), FpsSeries("lobby") },
        }, "p");
        Assert.Equal(new[] { "menu", "battle", "_other" }, batch.Histograms.Select(h => h.TagValues[0]));
    }

    private sealed class ObservedPoints : IDisposable
    {
        private readonly MeterListener _listener = new();
        public readonly ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> Items = new();

        public ObservedPoints(MeterClientMetricsSink sink)
        {
            // Other tests' sinks publish under the same meter name; the scope tells them apart.
            _listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == MeterClientMetricsSink.MeterName && ReferenceEquals(i.Meter.Scope, sink)) l.EnableMeasurementEvents(i);
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            _listener.Start();
        }

        private void Add(Instrument i, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            Items.Enqueue((i.Name, value, d));
        }

        public void Collect() => _listener.RecordObservableInstruments();

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public void MeterSink_ExportsCumulativeBuckets_AndTheDerivedOpSeries()
    {
        var options = new ClientMetricsOptions().Allow(Fps);
        using var sink = new MeterClientMetricsSink(options);
        using var points = new ObservedPoints(sink);
        var normalizer = Normalizer(options);

        for (int i = 0; i < 2; i++)
            sink.Write(normalizer.Normalize(new ClientMetricsReport
            {
                Platform = "Android", ClientVersion = "1.4.0",
                Histograms = new() { Call("IShop", "Buy", count: 2), FpsSeries("menu") },
                Counters = new() { new ClientCounterSeries { Name = SharedMetaClientMetricDefinitions.Desync.Name, TagValues = new[] { "result" }, Value = 1 } },
            }, "p"));
        points.Collect();

        var buckets = points.Items.Where(p => p.Instrument == "sharedmeta.client.call.duration.bucket" && (string?)p.Tags["method"] == "Buy").ToList();
        Assert.Equal(ClientMetricBuckets.LatencyMs.Length + 1, buckets.Count);
        Assert.Equal(0, buckets.Single(p => (string?)p.Tags["le"] == "3").Value);   // bucket 4 is (5, 8]
        Assert.Equal(4, buckets.Single(p => (string?)p.Tags["le"] == "8").Value);
        Assert.Equal(4, buckets.Single(p => (string?)p.Tags["le"] == "+Inf").Value);
        Assert.Equal("server", buckets[0].Tags["mode"]);
        Assert.False(buckets[0].Tags.ContainsKey("platform"));                       // per-method: no client tags
        Assert.Equal(28, points.Items.Single(p => p.Instrument == "sharedmeta.client.call.duration.sum").Value);
        Assert.Equal(4, points.Items.Single(p => p.Instrument == "sharedmeta.client.call.duration.count").Value);

        var op = points.Items.Single(p => p.Instrument == MeterClientMetricsSink.OpDurationName + ".count");
        Assert.Equal(4, op.Value);
        Assert.Equal("rpc", op.Tags["op"]);
        Assert.Equal("android", op.Tags["platform"]);
        Assert.Equal("1.4", op.Tags["client_version"]);

        var fps = points.Items.Single(p => p.Instrument == "game.fps.count");
        Assert.Equal(6, fps.Value);
        Assert.Equal("menu", fps.Tags["scene"]);
        Assert.Equal("android", fps.Tags["platform"]);
        var desync = points.Items.Single(p => p.Instrument == SharedMetaClientMetricDefinitions.Desync.Name);
        Assert.Equal(2, desync.Value);
    }

    // ── HTTP endpoint on a real Kestrel host ─────────────────────────────

    private sealed class CapturingSink : IClientMetricsSink
    {
        public readonly ConcurrentQueue<ClientMetricsBatch> Batches = new();
        public void Write(ClientMetricsBatch batch) => Batches.Enqueue(batch);
    }

    private sealed class FixedToken(string? token) : SharedMeta.Core.Auth.IAccessTokenSource
    {
        public string? PlayerId => token;
        public Task<string?> GetTokenAsync(CancellationToken cancellation = default) => Task.FromResult(token);
        public void Invalidate() { }
    }

    private static async Task<(WebApplication App, string Url, CapturingSink Sink)> StartHostAsync(Action<ClientMetricsOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());
        builder.Services.AddSingleton(SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ServerSignature);
        builder.Services.AddSharedMetaTelemetry(o => o.MethodMetrics = MethodMetricsMode.All);
        var sink = new CapturingSink();
        builder.Services.AddSingleton<IClientMetricsSink>(sink);
        builder.Services.AddMetaClientMetrics(o => { o.UseMeterSink = false; configure?.Invoke(o); });
        var app = builder.Build();
        // Stand-in for JWT bearer: the bearer value is the subject.
        app.Use((ctx, next) =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.Ordinal))
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", auth.Substring(7)) }, "test"));
            return next(ctx);
        });
        app.MapMetaClientMetrics();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, address + "/meta/client-metrics", sink);
    }

    [Fact(Timeout = 60_000)]
    public async Task EndToEnd_RealClient_ToRealEndpoint()
    {
        var (app, url, sink) = await StartHostAsync();
        await using var _ = app;

        var serializer = new MemoryPackMetaSerializer();
        await using var client = new MetaClient(new InProcessServer(_fixture.CreateHandlerFactory()).CreateConnection(), serializer, new MetaClientOptions
        {
            PlayerId = "cm-http-" + Guid.NewGuid().ToString("N")[..6],
            ClientAppVersion = "3.1.4",
            ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
            AccessTokenSource = new FixedToken("player-42"),
            Telemetry = new MetaClientTelemetryOptions
            {
                Reporting = new ClientMetricsReportingOptions { Url = url, AutoFlush = false, Platform = "WindowsPlayer" },
            },
            ImmediateMode = true,
        });
        client.Resolver.RegisterAllServices();
        client.Resolver.RegisterConfigProvider(new StaticConfigProvider<SharedMeta.Test.Meta1.CounterConfig>(new SharedMeta.Test.Meta1.CounterConfig()));
        await client.ConnectAsync();
        var counter = await client.Resolver.GetServiceAsync<CounterServiceApiClient>($"cm_http_{Guid.NewGuid():N}");
        await counter.AddValueAsync(1, 1);

        Assert.True(await client.Metrics!.FlushAsync());

        var batch = Assert.Single(sink.Batches);
        Assert.Equal("player-42", batch.PlayerId);
        Assert.Equal("windows", batch.Platform);
        Assert.Equal("3.1", batch.ClientVersion);
        var call = Assert.Single(batch.Histograms, h => ReferenceEquals(h.Definition, SharedMetaClientMetricDefinitions.CallDuration));
        Assert.Equal(new[] { "rpc", "ICounterService", "Add", "success" }, call.TagValues);
        Assert.Equal(1, call.Count);
        Assert.NotNull(call.Mode);
        Assert.Contains(batch.Histograms, h => ReferenceEquals(h.Definition, SharedMetaClientMetricDefinitions.ConnectDuration));
    }

    [Fact(Timeout = 60_000)]
    public async Task Endpoint_Refuses_Unauthenticated_Oversized_Garbage_AndBursts()
    {
        var (app, url, sink) = await StartHostAsync(o => { o.MaxBodyBytes = 1024; o.ReportBurst = 2; o.ReportReplenishPeriod = TimeSpan.FromHours(1); });
        await using var _ = app;
        using var http = new HttpClient();
        var serializer = new MemoryPackMetaSerializer();
        var body = serializer.PackForExternalUsage(new ClientMetricsReport { ClientVersion = "1.0" });

        Task<HttpResponseMessage> Post(byte[] content, string? token)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(content) };
            if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return http.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(body, null)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(new byte[4096], "big")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(new byte[] { 0xFF, 0x01, 0x02 }, "junk")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(body, "burst")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(body, "burst")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(body, "burst")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(body, "someone-else")).StatusCode);
        Assert.Equal(3, sink.Batches.Count);
    }

    [Fact(Timeout = 60_000)]
    public async Task Endpoint_AllowAnonymous_AcceptsConnectMetricsOnly()
    {
        var (app, url, sink) = await StartHostAsync(o => o.AllowAnonymous = true);
        await using var _ = app;
        var uploader = new HttpClientMetricsUploader();
        var report = new ClientMetricsReport
        {
            Histograms = new()
            {
                Call("ICounterService", "Add"),
                new ClientHistogramSeries
                {
                    Name = SharedMetaClientMetricDefinitions.ConnectDuration.Name, TagValues = new[] { "cold", "failed" },
                    BoundsHash = SharedMetaClientMetricDefinitions.ConnectDuration.BoundsHash,
                    BucketIndexes = new ushort[] { 20 }, BucketCounts = new long[] { 1 }, Sum = 3000,
                },
            },
        };

        var status = await uploader.UploadAsync(url, new MemoryPackMetaSerializer().PackForExternalUsage(report), null, CancellationToken.None);

        Assert.Equal(202, status);
        var batch = Assert.Single(sink.Batches);
        Assert.Null(batch.PlayerId);
        Assert.Same(SharedMetaClientMetricDefinitions.ConnectDuration, Assert.Single(batch.Histograms).Definition);
    }
}
