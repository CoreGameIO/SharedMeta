using System.Runtime.CompilerServices;
using Orleans;
using Orleans.Hosting;
using Orleans.TestingHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MemoryPack;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Network;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using SharedMeta.Test.Server;
using Xunit;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>
/// Wires the global client-side <see cref="MetaLog"/> to a console logger at Error level
/// before any test runs. Default <c>NullLogger</c> silently drops every Error write —
/// in production that's fine (the host injects its own logger), but in tests it caused
/// dispatcher/replay deserialization failures to disappear without trace until something
/// asserted on the side-effect (e.g. <c>Sum == 0</c> while expecting 50). xUnit captures
/// <see cref="Console"/> output per test, so any Error written here surfaces in the
/// failing test's output, not as a silent zero.
/// </summary>
internal static class GlobalTestLoggerInitializer
{
    [ModuleInitializer]
    public static void Initialize()
    {
        MetaLog.SetLogger(LoggerFactory.Create(b => b
                .AddSimpleConsole(o => o.SingleLine = true)
                .SetMinimumLevel(LogLevel.Error))
            .CreateLogger("SharedMeta"));
    }
}

/// <summary>
/// Test cluster fixture that sets up an in-memory Orleans cluster
/// with all meta services properly configured.
/// </summary>
public class TestClusterFixture : IAsyncLifetime
{
    public TestCluster Cluster { get; private set; } = null!;
    public IGrainFactory GrainFactory => Cluster.GrainFactory;
    public IMetaSerializer Serializer { get; } = new MemoryPackMetaSerializer();

    // Real ILoggerFactory feeding the InProcess transport handler. Mirrors the silo's
    // Error-level Console wiring so MetaConnectionHandler diagnostics (rejected RPCs,
    // signature negotiation failures) surface in the test console alongside grain-side errors.
    public ILoggerFactory LoggerFactory { get; } = Microsoft.Extensions.Logging.LoggerFactory.Create(
        b => b.AddSimpleConsole(opt => { opt.SingleLine = true; opt.IncludeScopes = false; })
              .SetMinimumLevel(LogLevel.Error)
              // Records nothing until a telemetry test arms it; Trace so it sees every hop.
              .AddProvider(TelemetryLogCapture.Instance)
              .AddFilter<TelemetryLogCapture>(null, LogLevel.Trace));

    /// <summary>
    /// Shared ExecutionModeProvider registered in the silo.
    /// Tests can set/clear overrides to control execution modes at runtime.
    /// </summary>
    public ExecutionModeProvider ExecutionModeProvider => SiloConfigurator.SharedModeProvider;

    /// <summary>
    /// Persistence policy of every silo until disposed. Tests of the shared cluster run one at a time.
    /// </summary>
    public IDisposable UsePersistencePolicy(PersistencePolicy policy)
        => new OptionScope<EntityGrainOptions, PersistencePolicy>(SiloConfigurator.EntityOptions, o => o.PersistencePolicy, (o, v) => o.PersistencePolicy = v, policy);

    /// <summary>How long every entity repeats a hop that got no answer, until disposed.</summary>
    public IDisposable UseUnansweredCrossCallTimeout(TimeSpan timeout)
        => new OptionScope<EntityGrainOptions, TimeSpan>(SiloConfigurator.EntityOptions, o => o.UnansweredCrossCallTimeout, (o, v) => o.UnansweredCrossCallTimeout = v, timeout);

    /// <summary>Whether and for how long the cluster allows offline play, until disposed.</summary>
    public IDisposable UseOfflineReplayWindow(TimeSpan window)
        => new OptionScope<EntityGrainOptions, TimeSpan>(SiloConfigurator.EntityOptions, o => o.OfflineReplayWindow, (o, v) => o.OfflineReplayWindow = v, window);

    /// <summary>How long a new activation keeps a subscriber that was last active before, until disposed.</summary>
    public IDisposable UseSubscriberTtl(TimeSpan ttl)
        => new OptionScope<EntityGrainOptions, TimeSpan>(SiloConfigurator.EntityOptions, o => o.SubscriberTtl, (o, v) => o.SubscriberTtl = v, ttl);

    /// <summary>Marks kept by an entity until disposed.</summary>
    public IDisposable UseIdempotencyMaxCallers(int count)
        => new OptionScope<EntityGrainOptions, int>(SiloConfigurator.EntityOptions, o => o.IdempotencyMaxCallers, (o, v) => o.IdempotencyMaxCallers = v, count);

    /// <summary>Stall limit of every session until disposed.</summary>
    public IDisposable UseMaxStallDuration(TimeSpan limit)
        => new OptionScope<SessionManagerOptions, TimeSpan>(SiloConfigurator.SessionOptions, o => o.MaxStallDuration, (o, v) => o.MaxStallDuration = v, limit);

    /// <summary>Retires every client version below <paramref name="version"/>, until disposed.</summary>
    public async Task<IAsyncDisposable> UseMinClientVersionAsync(string version)
    {
        var policy = GrainFactory.GetGrain<IVersionPolicyGrain>("global");
        await policy.SetMinClientVersionAsync(version);
        return new AsyncScope(() => policy.SetMinClientVersionAsync(null));
    }

    /// <summary>The client version the server counts as current, until disposed.</summary>
    public IDisposable UseCurrentClientVersion(string version)
    {
        var resolver = TestServerConfiguration.ConfigVersionResolver;
        var scope = new OptionScope<TestConfigVersionResolver, string>([resolver], r => r.CurrentClientVersion, (r, v) => r.CurrentClientVersion = v, version);
        return scope;
    }

    private sealed class AsyncScope(Func<Task> end) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await end();
    }

    private sealed class OptionScope<TOptions, TValue> : IDisposable
    {
        private readonly List<(TOptions Options, TValue Value)> _before = new();
        private readonly Action<TOptions, TValue> _set;

        public OptionScope(IEnumerable<TOptions> all, Func<TOptions, TValue> get, Action<TOptions, TValue> set, TValue value)
        {
            _set = set;
            foreach (var options in all)
            {
                _before.Add((options, get(options)));
                set(options, value);
            }
        }

        public void Dispose()
        {
            foreach (var (options, value) in _before) _set(options, value);
        }
    }

    public async Task InitializeAsync()
    {
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();

        Cluster = builder.Build();
        using var deployCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await Cluster.DeployAsync().WaitAsync(deployCts.Token);
    }

    public async Task DisposeAsync()
    {
        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Cluster.StopAllSilosAsync().WaitAsync(stopCts.Token);
    }

    /// <summary>
    /// Create a MetaConnectionHandlerFactory that can be used with InProcessServer.
    /// Server-side RPC reordering is configured globally on the silo via
    /// <see cref="SiloConfigurator.Configure"/> (<c>SessionManagerOptions.EnforceRpcOrder = true</c>).
    /// </summary>
    /// <param name="deepDesyncMode">
    /// Silo-side deep desync activation the handler resolves at SessionConnect. Defaults to the
    /// cluster's own <c>Forced</c> so existing tests keep the coverage they had; per-mode tests
    /// pass their own.
    /// </param>
    /// <summary>Server signature over both service assemblies the silo hosts.</summary>
    public static readonly SharedMeta.Core.Transport.MetaServerSignature ServerSignature =
        SharedMeta.Core.Transport.MetaServerSignature.Merge(
            SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ServerSignature,
            SharedMeta.Test.SplitConfig.Services.GameServiceDiscoveryBase.ServerSignature);

    public IMetaConnectionHandlerFactory CreateHandlerFactory(
        MetaTransportOptions? transportOptions = null,
        IPlayerIdentityValidator? identityValidator = null,
        DeepDesyncMode deepDesyncMode = DeepDesyncMode.Forced,
        SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry? telemetry = null)
    {
        // 0.24.0+ Construct IClientSignatureRegistry + MetaServerSignature outside the silo
        // DI graph so MetaConnectionHandler can translate client→server MethodId on every RPC.
        // (TestCluster's SiloHandle does not expose ServiceProvider in Orleans 8, so we recreate
        // the same wiring ConfigureMeta would have done.) The silo hosts two service assemblies,
        // so the signature is their merge — what the generated ConfigureMeta registers.
        var serverSignature = ServerSignature;
        var sigRegistry = new SharedMeta.Server.Core.Session.ClientSignatureRegistry(GrainFactory, serverSignature);

        return new MetaConnectionHandlerFactory(
            GrainFactory,
            new GeneratedEntityGrainResolver(),
            LoggerFactory,
            transportOptions,
            transportOptions != null ? Serializer : null,
            schemaRegistry: null,
            versionPolicy: null,
            signatureRegistry: sigRegistry,
            serverSignature: serverSignature,
            identityValidator: identityValidator,
            entityGrainOptions: Microsoft.Extensions.Options.Options.Create(
                new EntityGrainOptions
                {
                    DeepDesyncMode = deepDesyncMode,
                }),
            // Same store the silo's gate reads, so the connect-time set a client receives and the
            // set the server enforces against cannot disagree.
            entitlements: new SharedMeta.Server.Core.Permissions.GrainPlayerEntitlements(GrainFactory),
            telemetry: telemetry);
    }

    /// <summary>
    /// Silo configurator that registers all meta services.
    /// </summary>
    private class SiloConfigurator : ISiloConfigurator
    {
        /// <summary>
        /// Static shared instance so tests can set/clear overrides.
        /// Safe because TestCluster is shared via xunit collection fixture (single instance).
        /// </summary>
        internal static readonly ExecutionModeProvider SharedModeProvider = new();

        internal static readonly System.Collections.Concurrent.ConcurrentBag<EntityGrainOptions> EntityOptions = new();
        internal static readonly System.Collections.Concurrent.ConcurrentBag<SessionManagerOptions> SessionOptions = new();

        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder
                // "Default" is the counting pass-through registered below.
                .AddMemoryGrainStorage("DefaultMemory")
                .AddIncomingGrainCallFilter<LostAnswerFilter>()
                // Surface Error-level diagnostics from server-side framework code (EntityGrain,
                // MetaProviderBase, SessionManagerGrain) to the test console. Default DI logging
                // returns NullLogger, which silently dropped every ProviderCallError — that's
                // how the signal/replay arg-encoding bugs hid until they tripped a value assert.
                .ConfigureLogging(logging => logging
                    .ClearProviders()
                    .AddSimpleConsole(opt => { opt.SingleLine = true; opt.IncludeScopes = false; })
                    .SetMinimumLevel(LogLevel.Error)
                    .AddProvider(TelemetryLogCapture.Instance)
                    .AddFilter<TelemetryLogCapture>(null, LogLevel.Trace))
                .ConfigureServices(services =>
                {
                    // Register serializer
                    services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());

                    // Entity grain options. Force-enable deep desync globally so the
                    // DeepDesyncTests / DesyncReportingTests don't need a per-test toggle —
                    // the runtime opt-in logic is covered separately by the toggle in
                    // production code paths.
                    services.Configure<EntityGrainOptions>(o =>
                    {
                        o.SubscriberTtl = TimeSpan.FromMinutes(5);
                        o.DeepDesyncMode = DeepDesyncMode.Forced;
                        o.UnansweredCrossCallTimeout = TimeSpan.FromSeconds(4);
                        o.OfflineReplayWindow = TimeSpan.FromHours(24);
                        EntityOptions.Add(o);
                    });

                    // Force-enable RPC reordering at the session manager so the in-process
                    // tests exercise the same path that production HTTP transports use.
                    // Stall thresholds are kept reasonable: heavy concurrent test runs can
                    // starve the threadpool for several seconds on .NET 10, so MaxStallDuration
                    // is generous. Notification timeouts are still small so stall-notification
                    // tests don't take long to assert.
                    services.Configure<SessionManagerOptions>(o =>
                    {
                        o.SoftStallNotifyTimeout = TimeSpan.FromMilliseconds(200);
                        o.HardStallNotifyTimeout = TimeSpan.FromMilliseconds(800);
                        o.MaxStallDuration = TimeSpan.FromSeconds(30);
                        o.StallTickInterval = TimeSpan.FromMilliseconds(100);
                        o.UnansweredCallTimeout = TimeSpan.FromSeconds(4);
                        SessionOptions.Add(o);
                    });

                    // Register execution mode provider (shared with tests)
                    services.AddSingleton<IExecutionModeProvider>(SharedModeProvider);

                    // Idle until a call-tap test arms it.
                    services.AddSingleton<SharedMeta.Server.Core.Diagnostics.IMetaCallTap>(RecordingCallTap.Instance);

                    services.AddKeyedSingleton<global::Orleans.Storage.IGrainStorage>(
                        "Default",
                        (sp, _) => new CountingGrainStorage(
                            sp.GetRequiredKeyedService<global::Orleans.Storage.IGrainStorage>("DefaultMemory")));

                    // Subscriber records in a store tests can make forget a grain — registered
                    // before ConfigureTestMeta, so the framework's "Default" alias stands aside.
                    services.AddKeyedSingleton<global::Orleans.Storage.IGrainStorage>(
                        SharedMeta.Server.Core.Grains.EntitySubscriptionStorage.ProviderName,
                        (sp, _) => new LosableSubscriptionStorage(
                            sp.GetRequiredKeyedService<global::Orleans.Storage.IGrainStorage>("Default")));

                    // The config registry behind IConfigAdminGrain.
                    SharedMeta.Orleans.Config.ConfigVersioningExtensions.AddSharedMetaConfigVersioning(services);

                    // Reads the bounds from the grain every time, so a test that raises the minimum
                    // sees it at once.
                    services.AddSingleton(sp => new ClientVersionPolicy(grainFactory: sp.GetRequiredService<IGrainFactory>())
                    {
                        RefreshInterval = TimeSpan.Zero,
                    });

                    // Configure test meta services
                    services.ConfigureTestMeta();
                });
        }
    }
}

/// <summary>
/// Collection definition for sharing the test cluster across tests.
/// </summary>
[CollectionDefinition(Name)]
public class TestClusterCollection : ICollectionFixture<TestClusterFixture>
{
    public const string Name = "TestCluster";
}
