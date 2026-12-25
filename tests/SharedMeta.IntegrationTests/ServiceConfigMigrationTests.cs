using Orleans;
using Orleans.Core.Internal;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Meta1.Server;
using SharedMeta.Test.Server;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// 0.33.0 Phase B — proves <c>[MetaStateVersion]</c> schema-floor migration works when the
/// gating config type is declared via <c>[ServiceConfig]</c> instead of the legacy
/// <c>[MetaService(ConfigType=...)]</c> primary. Mirrors <see cref="MigrationTests"/>'s pattern
/// (sequential [MetaInit] steps, config pinned per step) plus new coverage for
/// <c>[NoMigrate]</c> schema-floor pinning and the Breaking-schema compat gate — neither of
/// which had any existing test coverage even for the legacy primary before this work.
/// Fixture: tests/SharedMeta.Test.Meta1/ServiceConfigMigrationFixture.cs.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ServiceConfigMigrationTests
{
    private readonly TestClusterFixture _fixture;

    public ServiceConfigMigrationTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    private InProcessServer CreateServer() => new InProcessServer(_fixture.CreateHandlerFactory());

    private static string UniqueId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static void RegisterClientProvider(TestClientSetup client)
    {
        client.MetaClient.Resolver.RegisterConfigProvider(
            new VersionEchoConfigProvider<ServiceConfigMigrationConfig>(v => new ServiceConfigMigrationConfig
            {
                Major = v.Major,
                Minor = v.Minor,
            }));
    }

    private static ServiceConfigMigrationServiceEntityQueryApi GetQueryApi(TestClientSetup client, string entityId)
        => new ServiceConfigMigrationServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

    [Fact(Timeout = 60_000)]
    public async Task Migration_ConfigBelowAllThresholds_NoMigrationRuns()
    {
        var server = CreateServer();
        var playerId = UniqueId("scm-none-");

        await using var client = new TestClientSetup(server, playerId, clientAppVersion: "0.5.0");
        RegisterClientProvider(client);
        await client.ConnectAsync();

        Assert.Equal(0, await GetQueryApi(client, playerId).GetValueAsync());
    }

    [Fact(Timeout = 60_000)]
    public async Task Migration_ConfigAt2_0_AppliesSchema1Then2_WithCorrectPinnedConfigs()
    {
        var server = CreateServer();
        var playerId = UniqueId("scm-v2-");

        await using var client = new TestClientSetup(server, playerId, clientAppVersion: "2.0.0");
        RegisterClientProvider(client);
        await client.ConnectAsync();

        // Config 2.0 meets thresholds for schema 1 and 2 — sequential migration:
        //   step 1 with Config@1.0 → Value=1; step 2 with Config@2.0 → Value=2.
        Assert.Equal(2, await GetQueryApi(client, playerId).GetValueAsync());
        Assert.Empty(client.DetectedIssues);
    }

    /// <summary>
    /// [NoMigrate]: the call must never trigger migration (state stays at whatever schema
    /// it was already at) and must see Config pinned to the schema-FLOOR branch for
    /// CurrentStateSchemaVersion — not whatever the connecting client's own live branch is.
    /// New coverage: [NoMigrate] schema-floor pinning had no existing test even for the
    /// legacy primary before this Phase B work.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NoMigrate_ServiceConfigLinked_PinsToSchemaFloorBranch()
    {
        var server = CreateServer();
        var playerId = UniqueId("scm-nomigrate-");

        // Subscribe at 1.0.0 first — migrates to schema 1 (floor = Config@1.0).
        await using var client = new TestClientSetup(server, playerId, clientAppVersion: "1.0.0");
        RegisterClientProvider(client);
        await client.ConnectAsync();
        Assert.Equal(1, await GetQueryApi(client, playerId).GetValueAsync());

        var svc = await client.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(playerId);
        var floorMajor = await svc.GetFloorConfigMajorAsync();

        // Schema 1's floor is Config@1.0 — [NoMigrate] must see Major=1, and state.Value
        // must still read 1 (no migration triggered by the NoMigrate call itself).
        Assert.Equal(1, floorMajor);
        Assert.Equal(1, await GetQueryApi(client, playerId).GetValueAsync());
        Assert.Empty(client.DetectedIssues);
    }

    /// <summary>
    /// [NoMigrate] from a client newer than the entity's schema: its own branch would require
    /// migrating, so the call runs under the newest published version below the entity's next
    /// threshold (the provider publishes 0.5, 1.0, 1.3, 2.0) — and the schema stays put.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("1.0.0", 1, 1, 3)]   // schema 1, next threshold 2.0 → 1.3
    [InlineData("0.5.0", 0, 0, 5)]   // schema 0, next threshold 1.0 → 0.5
    public async Task NoMigrate_NewerCaller_RunsUnderHighestBranchBelowNextThreshold(
        string primerVersion, int schema, int major, int minor)
    {
        var server = CreateServer();
        var playerId = UniqueId("scm-floor-");

        await using (var primer = new TestClientSetup(server, playerId, clientAppVersion: primerVersion))
        {
            RegisterClientProvider(primer);
            await primer.ConnectAsync();
            Assert.Equal(schema, await GetQueryApi(primer, playerId).GetValueAsync());
        }

        await using var newer = new TestClientSetup(server, playerId, clientAppVersion: "2.0.0");
        RegisterClientProvider(newer);
        await newer.ConnectAsync();
        var view = await GetQueryApi(newer, playerId).GetFloorViewAsync();

        Assert.Equal(major, view.Major);
        Assert.Equal(minor, view.Minor);
        Assert.Equal(schema, view.Value);
    }

    /// <summary>
    /// A caller that names no version (the version gate allows it) runs as the subscriber's build
    /// would, whichever channel it uses.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallerWithoutAVersion_RunsUnderTheOwnersVersion_OnEveryChannel()
    {
        var entityId = UniqueId("scm-noversion-");
        await using var owner = await SubscribedAsync(entityId, "0.5.0");
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId);
        RpcCall Call(ushort methodId, ReadOnlyMemory<byte> payload = default)
            => new() { MethodId = methodId, CallerId = entityId, Payload = payload.ToArray(), ServerTimeTicks = DateTime.UtcNow.Ticks };

        var query = await grain.HandleQueryAsync(Call(Ids.IServiceConfigMigrationService_GetValue_v0));
        Assert.True(query.Success, query.Error);
        Assert.Equal(0, _fixture.Serializer.Unpack<int>(query.ResultBytes!));

        var rpc = await grain.HandleCallAsync(Call(Ids.IServiceConfigMigrationService_GetConfigBranch_v0));
        Assert.False(rpc.HasError, rpc.Error);

        var probe = Guid.NewGuid().ToString("N");
        await grain.HandleSignalAsync(Call(Ids.IServiceConfigMigrationService_NoteConfigBranch_v0, _fixture.Serializer.Pack(probe)));
        Assert.Equal("0.5 for 0.5.0", await SeenAsync(probe));

        // Nothing above migrated the entity.
        var after = await grain.HandleQueryAsync(Call(Ids.IServiceConfigMigrationService_GetValue_v0));
        Assert.Equal(0, _fixture.Serializer.Unpack<int>(after.ResultBytes!));
    }

    /// <summary>
    /// The server acts on the entity of an offline player as that player's build would: under the
    /// server's own 1.0 the call would migrate the state past what a 0.5 build reads.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerCall_ForAPlayerWhoLeft_RunsUnderTheirVersion(bool reactivated)
    {
        var entityId = UniqueId("scm-left-");
        await VisitAsync(entityId, "0.5.0");
        if (reactivated) await DeactivateAsync(entityId);

        Assert.Equal("0.5", await ServerApi(entityId).GetConfigBranchAsync());
        Assert.Equal(0, await StoredValueAsync(entityId));
    }

    [Fact(Timeout = 60_000)]
    public async Task ServerCall_ForAPlayerWhoUpdatedAndLeft_RunsUnderTheNewVersion()
    {
        var entityId = UniqueId("scm-updated-");
        await VisitAsync(entityId, "0.5.0");
        await VisitAsync(entityId, "1.3.0");

        Assert.Equal("1.3", await ServerApi(entityId).GetConfigBranchAsync());
    }

    /// <summary>The silo crashed with the player subscribed: the entry left behind expires, its version does not.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCall_AfterTheSubscriberExpired_RunsUnderTheirVersion()
    {
        var entityId = UniqueId("scm-expired-");
        await using var owner = await SubscribedAsync(entityId, "0.5.0");
        using (_fixture.UseSubscriberTtl(TimeSpan.FromMilliseconds(-1)))
        {
            await DeactivateAsync(entityId);
            Assert.Equal("0.5", await ServerApi(entityId).GetConfigBranchAsync());
        }
    }

    /// <summary>The store lost the record while the player was there: the entity writes it again, with the version.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCall_WhenTheRecordWasLostUnderThePlayer_RunsUnderTheirVersion()
    {
        var entityId = UniqueId("scm-lostrecord-");
        await using var owner = await SubscribedAsync(entityId, "0.5.0");
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId);
        LosableSubscriptionStorage.LoseUnderActivation(grain.GetGrainId());
        await grain.UnsubscribeAsync(entityId);
        await DeactivateAsync(entityId);

        Assert.Equal("0.5", await ServerApi(entityId).GetConfigBranchAsync());
    }

    /// <summary>A call another entity makes without a client behind it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCallThroughAnotherEntity_ForAPlayerWhoLeft_RunsUnderTheirVersion()
    {
        var entityId = UniqueId("scm-hop-");
        await VisitAsync(entityId, "0.5.0");

        Assert.Equal("0.5", await ServerApi(UniqueId("scm-hopper-")).AskConfigBranchAsync(entityId));
        Assert.Equal(0, await StoredValueAsync(entityId));
    }

    /// <summary>
    /// The state has moved past a Breaking step, so the build that left cannot open it any more and
    /// its configs do not fit the state.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCall_WhenTheBuildThatLeftCannotReadTheState_RunsUnderTheServersVersion()
    {
        var entityId = UniqueId("scm-left-breaking-");
        await VisitAsync(entityId, "0.5.0");
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId);
        Assert.Equal(ForceMigrateOutcome.Migrated, await grain.ForceMigrateToFloorAsync("2.0.0"));

        var resolver = TestServerConfiguration.ConfigVersionResolver;
        var before = resolver.CurrentClientVersion;
        resolver.CurrentClientVersion = "2.0.0";
        try
        {
            Assert.Equal("2.0", await ServerApi(entityId).GetConfigBranchAsync());
        }
        finally { resolver.CurrentClientVersion = before; }
    }

    /// <summary>
    /// The entity in between has a last player of its own, on a newer build. That version says
    /// nothing about the receiver.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCallThroughTheEntityOfAnotherOfflinePlayer_RunsUnderTheReceiversVersion()
    {
        var between = UniqueId("scm-between-");
        var receiver = UniqueId("scm-receiver-");
        await VisitAsync(between, "1.3.0");
        await VisitAsync(receiver, "0.5.0");

        Assert.Equal("0.5", await ServerApi(between).AskConfigBranchAsync(receiver));
        Assert.Equal(0, await StoredValueAsync(receiver));
    }

    /// <summary>A client that names no version says nothing about the player: they are known by the version they named before.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCall_AfterAVisitThatNamedNoVersion_RunsUnderTheVersionNamedBefore()
    {
        var entityId = UniqueId("scm-left-unnamed-");
        await VisitAsync(entityId, "0.5.0");
        await VisitAsync(entityId, "");

        Assert.Equal("0.5", await ServerApi(entityId).GetConfigBranchAsync());
    }

    /// <summary>Service code sees the version its configs were resolved for.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CallWithoutAVersion_OnAnEntityWithoutPlayers_TellsTheServersVersion()
    {
        var entityId = UniqueId("scm-nobody-");
        var probe = Guid.NewGuid().ToString("N");
        await _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId).HandleSignalAsync(new RpcCall
        {
            MethodId = Ids.IServiceConfigMigrationService_NoteConfigBranch_v0,
            CallerId = entityId,
            Payload = _fixture.Serializer.Pack(probe).ToArray(),
        });

        Assert.Equal("1.0 for 1.0.0", await SeenAsync(probe));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerCall_WhenTheConfigOfTheBuildThatLeftIsGone_RunsUnderTheServersVersion(bool wholeBranch)
    {
        var entityId = UniqueId("scm-left-unpublished-");
        await VisitAsync(entityId, "0.7.0");
        if (wholeBranch) TestServiceConfigMigrationConfigProvider.Unpublished = (0, 7);
        else TestServiceConfigMigrationConfigProvider.Missing = new MetaConfigVersion(0, 7, 0);
        try
        {
            // A new activation: the resolved versions are cached per activation.
            await DeactivateAsync(entityId);
            Assert.Equal("1.0", await ServerApi(entityId).GetConfigBranchAsync());
        }
        finally
        {
            TestServiceConfigMigrationConfigProvider.Unpublished = null;
            TestServiceConfigMigrationConfigProvider.Missing = null;
        }
    }

    private ServiceConfigMigrationServiceServerApi ServerApi(string entityId)
        => _fixture.GrainFactory.GetServerApi<IServiceConfigMigrationService>(entityId);

    private async Task VisitAsync(string playerId, string version)
    {
        await using (await SubscribedAsync(playerId, version)) { }
        await _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(playerId).UnsubscribeAsync(playerId);
    }

    private async Task<int> StoredValueAsync(string entityId)
    {
        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId).GetEntityStateAsync();
        return _fixture.Serializer.Unpack<ServiceConfigMigrationState>(bytes!)!.Value;
    }

    private async Task DeactivateAsync(string entityId)
    {
        await _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId)
            .Cast<IGrainManagementExtension>().DeactivateOnIdle();
        // DeactivateOnIdle schedules; let the activation go before the next call lands.
        await Task.Delay(200);
    }

    [Fact(Timeout = 60_000)]
    public async Task NoMigrateSignal_RunsUnderTheSchemaFloorBranch()
    {
        var entityId = UniqueId("scm-signalfloor-");
        await using (await SubscribedAsync(entityId, "1.0.0")) { }
        var probe = Guid.NewGuid().ToString("N");

        await _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId).HandleSignalAsync(new RpcCall
        {
            MethodId = Ids.IServiceConfigMigrationService_NoteFloorBranch_v0,
            CallerId = entityId,
            CallerClientVersion = "2.0.0",
            Payload = _fixture.Serializer.Pack(probe).ToArray(),
        });

        Assert.Equal("1.3", await SeenAsync(probe));
    }

    // A signal is one-way: the call returns before the body has run.
    private static async Task<string?> SeenAsync(string probe)
    {
        for (var i = 0; i < 200; i++)
        {
            if (ServiceConfigMigrationService.SeenBySignal.TryGetValue(probe, out var seen)) return seen;
            await Task.Delay(25);
        }
        return null;
    }

    private async Task<TestClientSetup> SubscribedAsync(string playerId, string version)
    {
        var owner = new TestClientSetup(CreateServer(), playerId, clientAppVersion: version);
        RegisterClientProvider(owner);
        await owner.ConnectAsync();
        await owner.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(playerId);
        return owner;
    }

    /// <summary>
    /// [NoMigrate] on an async-backed provider (sync reads only what was fetched): the floor branch
    /// 1.0 is one no client resolved — the entity was created by 1.2 — so the call can read it only
    /// because the framework fetched it asynchronously first. The provider does not list its
    /// versions, so the floor is the latest patch of schema 1's threshold branch.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NoMigrate_AsyncProvider_FetchesTheFloorBranchBeforeTheCall()
    {
        var server = CreateServer();
        var playerId = UniqueId("scm-asyncfloor-");

        await using (var primer = new TestClientSetup(server, playerId, clientAppVersion: "1.2.0"))
        {
            await primer.ConnectAsync();
            Assert.Equal(1, await new AsyncFloorServiceQueryApi(primer.Connection, primer.Serializer).EntityApi(playerId).GetValueAsync());
        }

        await using var newer = new TestClientSetup(server, playerId, clientAppVersion: "2.0.0");
        await newer.ConnectAsync();
        var view = await new AsyncFloorServiceQueryApi(newer.Connection, newer.Serializer).EntityApi(playerId).GetFloorAsync();

        Assert.Equal((1, 0, 1), (view.Major, view.Minor, view.Value));
    }

    /// <summary>
    /// Schema 2 is declared Breaking=true. Once an entity has migrated to schema 2 (via a
    /// 2.x subscriber), a legacy 1.x client's subscribe must be rejected with
    /// IncompatibleFeatureException — same behavior GlobalScopeState's Breaking gate already
    /// has, now proven for a [ServiceConfig]-linked (non-Global, non-legacy-primary) type.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task Breaking_ServiceConfigLinked_RejectsOldClientOnceMigratedPastThreshold()
    {
        var entityId = UniqueId("scm-breaking-");
        var server = CreateServer();

        // Prime the entity: a 2.x subscriber migrates it to schema 2.
        await using var primer = new TestClientSetup(server, UniqueId("primer-"), clientAppVersion: "2.0.0");
        RegisterClientProvider(primer);
        await primer.ConnectAsync();
        await primer.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(entityId);

        // Legacy 1.x client attempts to subscribe to the SAME entity — rejected.
        await using var legacy = new TestClientSetup(server, UniqueId("legacy-"), clientAppVersion: "1.0.0");
        RegisterClientProvider(legacy);
        await legacy.ConnectAsync();
        var ex = await Assert.ThrowsAsync<IncompatibleFeatureException>(async () =>
            await legacy.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(entityId));
        Assert.Equal("State", ex.Requirement.FeatureKind);
        Assert.Contains(nameof(ServiceConfigMigrationState), ex.Requirement.Identifier);
    }

    /// <summary>
    /// An administrator force-migrates past a Breaking step while a 1.x client is subscribed. Its
    /// subscription is revoked and its re-subscribe refused, so its calls fail — rather than run
    /// on schema 2 under the 1.x pin it was admitted with.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ForceMigrate_PastABreakingStep_RevokesTheOldSubscriber()
    {
        var entityId = UniqueId("scm-force-breaking-");
        var server = CreateServer();

        await using var legacy = new TestClientSetup(server, UniqueId("legacy-"), clientAppVersion: "1.0.0");
        RegisterClientProvider(legacy);
        await legacy.ConnectAsync();
        var svc = await legacy.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(entityId);
        Assert.Equal(1, await svc.GetFloorConfigMajorAsync());

        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(entityId);
        Assert.Equal(ForceMigrateOutcome.Migrated, await grain.ForceMigrateToFloorAsync("2.0.0", evenWithSubscribers: true));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                await svc.GetFloorConfigMajorAsync();
            }
            catch (InvalidOperationException ex)
            {
                // Revoked, and the re-subscribe was refused by the Breaking gate.
                Assert.Contains("Not subscribed", ex.Message);
                break;
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The legacy client kept calling the migrated entity.");
            await Task.Delay(20);
        }

        // The refused subscription is no longer claimed — a later Resume of the session's other
        // entities must not fail on it.
        while (legacy.MetaClient.Dispatcher.IsSubscribed(entityId))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The refused subscription is still tracked.");
            await Task.Delay(20);
        }
    }

    private sealed class VersionEchoConfigProvider<T> : IClientMetaConfigProvider<T> where T : class
    {
        private readonly Func<MetaConfigVersion, T> _factory;
        public VersionEchoConfigProvider(Func<MetaConfigVersion, T> factory) => _factory = factory;
        public Task<T> GetConfigAsync(MetaConfigVersion version) => Task.FromResult(_factory(version));
    }
}
