using Orleans.Core.Internal;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Meta1.Generated;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// "Live publish without restart" (GUIDE §3) has to reach an entity that is already active.
///
/// It did not. The provider's observer correctly dropped its own cached instance on publish, but
/// the generated provider caches the materialized config per client version in
/// <c>_configCacheByClient</c> / <c>_serviceConfigCacheByClient_X</c>, and those were cleared only
/// from <c>OnDeactivating</c>. The next call hit the dictionary and returned the pre-publish
/// instance — <c>GetConfig</c> was never reached at all. The emitter's own comment claimed the
/// opposite ("the next call here re-fetches via GetConfig").
///
/// <see cref="RolloutState"/> is <c>EntityScope.Global</c> deliberately: Private/Shared entities
/// freeze their version behind a config pin while they have subscribers, and that freeze is the
/// documented contract for a live session. Global never pins, so it is where a rollout is genuinely
/// expected to land.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class LiveConfigRolloutTests
{
    private readonly TestClusterFixture _fixture;

    public LiveConfigRolloutTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 30_000)]
    public async Task PublishedConfig_ReachesAlreadyActiveEntity()
    {
        SharedMeta.Test.Server.TestServerConfiguration.RolloutConfigProvider.Reset(10);

        var entityId = $"rollout_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, "alice");
        await client.ConnectAsync();
        var api = new RolloutServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        // First read activates the entity and warms its per-client config cache.
        Assert.Equal(10, await api.ReadPayoutAsync());

        // Admin publishes new content while the entity stays active — no deactivation anywhere.
        SharedMeta.Test.Server.TestServerConfiguration.RolloutConfigProvider.Publish(42);

        Assert.Equal(42, await api.ReadPayoutAsync());
    }

    /// <summary>
    /// Without a publish, the cache must still do its job. The fix compares a generation counter
    /// rather than dropping the cache per call; this pins that repeated reads keep hitting the
    /// cached instance instead of re-materializing every time.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task WithoutPublish_ConfigStaysStable()
    {
        SharedMeta.Test.Server.TestServerConfiguration.RolloutConfigProvider.Reset(7);

        var entityId = $"rollout_stable_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, "alice");
        await client.ConnectAsync();
        var api = new RolloutServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        Assert.Equal(7, await api.ReadPayoutAsync());
        Assert.Equal(7, await api.ReadPayoutAsync());
        Assert.Equal(7, await api.ReadPayoutAsync());
    }

    /// <summary>
    /// Several rollouts in a row on one activation — the generation comparison has to keep working
    /// after the first invalidation, not just once.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task RepeatedPublishes_EachReachTheEntity()
    {
        SharedMeta.Test.Server.TestServerConfiguration.RolloutConfigProvider.Reset(1);

        var entityId = $"rollout_repeat_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, "alice");
        await client.ConnectAsync();
        var api = new RolloutServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        Assert.Equal(1, await api.ReadPayoutAsync());

        foreach (var payout in new[] { 2, 3, 99 })
        {
            SharedMeta.Test.Server.TestServerConfiguration.RolloutConfigProvider.Publish(payout);
            Assert.Equal(payout, await api.ReadPayoutAsync());
        }
    }

    /// <summary>
    /// A publish against a subscribed entity whose providers are async-backed. The publish drops
    /// the entity's config caches; client calls used to refill them through the sync
    /// <c>GetConfig</c> only, which an async-backed provider cannot serve for a version it no longer
    /// holds — so every RPC and query of the still-active entity failed with "no cached config".
    /// Subscribe-time warming did not help: it ran once, before the publish.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task Publish_AsyncBackedProviders_ActiveSubscribedEntityKeepsServing()
    {
        var primary = SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutPrimaryProvider;
        var extra = SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutExtraProvider;
        primary.Publish(10);
        extra.Publish(1);

        var entityId = $"async_rollout_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, "alice", clientAppVersion: "1.0.0");
        // ServerPatch and query calls only — the client-side values are never read.
        client.MetaClient.Resolver.RegisterConfigProvider(
            new StaticConfigProvider<AsyncRolloutPrimaryConfig>(new AsyncRolloutPrimaryConfig()));
        client.MetaClient.Resolver.RegisterConfigProvider(
            new StaticConfigProvider<AsyncRolloutExtraConfig>(new AsyncRolloutExtraConfig()));
        await client.ConnectAsync();
        var api = await client.CreateResolver().GetServiceAsync<AsyncRolloutServiceApiClient>(entityId);
        var query = new AsyncRolloutServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        Assert.Equal(1001, await api.RecordAsync());

        primary.Publish(42);
        extra.Publish(5);
        Assert.Equal(4205, await api.RecordAsync());

        primary.Publish(7);
        Assert.Equal(705, await query.PeekAsync());
        Assert.Equal(705, await api.RecordAsync());
    }

    /// <summary>
    /// The first subscriber pins the entity to the latest version, and only reading it shows that it is
    /// not the config. The entity must not stay pinned to it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task FirstSubscriber_LatestVersionTurnsOutUnreadable_EntityRunsOnTheNextBest()
    {
        var primary = SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutPrimaryProvider;
        primary.Publish(10);
        SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutExtraProvider.Publish(1);
        primary.OfferUnreadable = new SharedMeta.Core.MetaConfigVersion(1, 0, 9);

        await using var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), clientAppVersion: "1.0.0");
        client.MetaClient.Resolver.RegisterConfigProvider(
            new StaticConfigProvider<AsyncRolloutPrimaryConfig>(new AsyncRolloutPrimaryConfig()));
        client.MetaClient.Resolver.RegisterConfigProvider(
            new StaticConfigProvider<AsyncRolloutExtraConfig>(new AsyncRolloutExtraConfig()));
        await client.ConnectAsync();
        var api = await client.CreateResolver().GetServiceAsync<AsyncRolloutServiceApiClient>($"async_rollout_{Guid.NewGuid():N}");

        Assert.Null(primary.OfferUnreadable);
        Assert.Equal(1001, await api.RecordAsync());
    }

    /// <summary>
    /// The same with a player the entity knows already: restored by an activation, or continuing its
    /// subscription without a snapshot.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturningSubscriber_LatestVersionTurnsOutUnreadable_EntityRunsOnTheNextBest(bool restored)
    {
        var primary = SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutPrimaryProvider;
        primary.Publish(10);
        SharedMeta.Test.Server.TestServerConfiguration.AsyncRolloutExtraProvider.Publish(1);
        var player = $"returning_{Guid.NewGuid():N}";
        var entity = _fixture.GrainFactory.GetGrain<IEntityGrain<AsyncRolloutState>>($"async_rollout_{Guid.NewGuid():N}");
        var session = _fixture.GrainFactory.GetGrain<ISessionManagerReference>(player);
        var sequence = (await entity.SubscribeAsync(player, session, "1.0.0")).CurrentSequenceNumber;
        if (!restored) await entity.UnsubscribeAsync(player);

        primary.OfferUnreadable = new SharedMeta.Core.MetaConfigVersion(1, 0, 9);
        if (restored)
        {
            await entity.Cast<IGrainManagementExtension>().DeactivateOnIdle();
            await Task.Delay(200);
        }
        else
        {
            var reclaimed = await entity.ReclaimSubscriptionAsync(player, session, sequence, "1.0.0");
            Assert.Equal(SubscriptionStatus.Continued, reclaimed.Status);
        }

        var answer = await entity.HandleCallAsync(new RpcCall
        {
            MethodId = GameMethodIds.IAsyncRolloutService_Record_v0,
            CallerId = player,
            CallerClientVersion = "1.0.0",
        });

        Assert.Null(primary.OfferUnreadable);
        Assert.Null(answer.Error);
        Assert.Equal(1001, _fixture.Serializer.Unpack<AsyncRolloutState>((await entity.GetEntityStateAsync())!)!.Last);
    }
}
