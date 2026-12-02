using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The client keeps one config pool per entity: every <c>[ServiceConfig]</c> type of the entity's
/// state, resolved at the versions the server shipped for that type. Covers what a
/// per-service list could not: a service the client never opened replaying under its own config,
/// a second service on an existing connection, and the server's per-entity version hook.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ConfigPoolTests
{
    private readonly TestClusterFixture _fixture;

    public ConfigPoolTests(TestClusterFixture fixture) => _fixture = fixture;

    private InProcessServer CreateServer() => new InProcessServer(_fixture.CreateHandlerFactory());

    private static string UniqueId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    // Mirrors the server providers in TestServerConfiguration, so client and server bodies agree.
    private static void RegisterPoolProviders(TestClientSetup client, bool vault = true)
    {
        client.MetaClient.Resolver.RegisterConfigProvider(
            new VersionEchoConfigProvider<PoolShopConfig>(v => new PoolShopConfig { Price = v.Major * 100 }));
        if (vault)
            client.MetaClient.Resolver.RegisterConfigProvider(
                new VersionEchoConfigProvider<PoolVaultConfig>(v => new PoolVaultConfig { Capacity = v.Major * 1000 }));
    }

    [Fact(Timeout = 30_000)]
    public async Task ForeignServiceBroadcast_ReplaysUnderThatServicesConfig()
    {
        var entityId = UniqueId("pool-foreign-");
        var server = CreateServer();

        // Alice holds only the shop API; the vault service's body has to run on her client too.
        await using var alice = new TestClientSetup(server, UniqueId("alice-"));
        RegisterPoolProviders(alice);
        await alice.ConnectAsync();
        var aliceShop = await alice.CreateResolver().GetServiceAsync<PoolShopServiceApiClient>(entityId);

        await using var bob = new TestClientSetup(server, UniqueId("bob-"));
        RegisterPoolProviders(bob);
        await bob.ConnectAsync();
        var bobVault = await bob.CreateResolver().GetServiceAsync<PoolVaultServiceApiClient>(entityId);

        Assert.Equal(1000, await bobVault.StoreAsync());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (aliceShop.State.LastCapacity != 1000 && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.Equal(1000, aliceShop.State.LastCapacity);
        var configs = alice.CreateResolver().GetSubscribedEntities().Single(e => e.EntityId == entityId).Configs;
        Assert.Contains(configs, c => c.Type == typeof(PoolShopConfig));
        Assert.Contains(configs, c => c.Type == typeof(PoolVaultConfig));
        Assert.Empty(alice.DetectedIssues);
        Assert.Empty(bob.DetectedIssues);
    }

    [Fact(Timeout = 30_000)]
    public async Task SecondServiceOnExistingConnection_SeesItsOwnConfig()
    {
        var entityId = UniqueId("pool-second-");
        var server = CreateServer();
        await using var client = new TestClientSetup(server, UniqueId("p-"), clientAppVersion: "2.0.0");
        RegisterPoolProviders(client);
        await client.ConnectAsync();
        var resolver = client.CreateResolver();

        var shop = await resolver.GetServiceAsync<PoolShopServiceApiClient>(entityId);
        var vault = await resolver.GetServiceAsync<PoolVaultServiceApiClient>(entityId);

        Assert.Equal(200, shop.Shop.Price);
        Assert.Equal(2000, vault.Vault.Capacity);
        Assert.Equal(2000, await vault.StoreAsync());
        Assert.Equal(200, await shop.BuyAsync());
        Assert.Empty(client.DetectedIssues);
    }

    [Fact(Timeout = 30_000)]
    public async Task MissingProvider_FailsOnlyTheServiceThatDeclaresIt()
    {
        var entityId = UniqueId("pool-missing-");
        var server = CreateServer();
        await using var client = new TestClientSetup(server, UniqueId("p-"));
        RegisterPoolProviders(client, vault: false);
        await client.ConnectAsync();
        var resolver = client.CreateResolver();

        // The shop does not declare the vault's config, so its subscribe goes through.
        var shop = await resolver.GetServiceAsync<PoolShopServiceApiClient>(entityId);
        Assert.Equal(100, await shop.BuyAsync());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetServiceAsync<PoolVaultServiceApiClient>(entityId));
        Assert.Contains($"IClientMetaConfigProvider<{nameof(PoolVaultConfig)}>", ex.Message);
    }

    [Fact(Timeout = 30_000)]
    public async Task VersionHook_PicksTheBranchPerEntityAndConfigType()
    {
        var abEntity = UniqueId("pool-ab-");
        var controlEntity = UniqueId("pool-control-");
        var overrides = TestServerConfiguration.ConfigVersionResolver.Overrides;
        var key = (typeof(PoolVaultConfig).FullName!, abEntity);
        overrides[key] = new MetaConfigVersion(2, 0, 0);
        try
        {
            var server = CreateServer();
            await using var client = new TestClientSetup(server, UniqueId("p-"), clientAppVersion: "1.0.0");
            RegisterPoolProviders(client);
            await client.ConnectAsync();
            var resolver = client.CreateResolver();

            // The hook moved only the vault config of the A/B entity; its client follows the
            // version the server shipped, so the optimistic body agrees with the server's.
            var abVault = await resolver.GetServiceAsync<PoolVaultServiceApiClient>(abEntity);
            Assert.Equal(2000, await abVault.StoreAsync());
            var abShop = await resolver.GetServiceAsync<PoolShopServiceApiClient>(abEntity);
            Assert.Equal(100, await abShop.BuyAsync());

            var controlVault = await resolver.GetServiceAsync<PoolVaultServiceApiClient>(controlEntity);
            Assert.Equal(1000, await controlVault.StoreAsync());

            var abQuery = new PoolVaultServiceQueryApi(client.Connection, client.Serializer).EntityApi(abEntity);
            Assert.Equal(2000, await abQuery.GetLastCapacityAsync());
            Assert.Empty(client.DetectedIssues);
        }
        finally
        {
            overrides.Remove(key);
        }
    }

    private sealed class VersionEchoConfigProvider<T> : IClientMetaConfigProvider<T> where T : class
    {
        private readonly Func<MetaConfigVersion, T> _factory;
        public VersionEchoConfigProvider(Func<MetaConfigVersion, T> factory) => _factory = factory;
        public Task<T> GetConfigAsync(MetaConfigVersion version) => Task.FromResult(_factory(version));
    }
}
