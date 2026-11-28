using Orleans;
using Orleans.Core.Internal;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using SharedMeta.Test.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// [MetaInit] that runs lazily inside a server-originated call must persist the new schema version
/// next to the initialized state. Otherwise the next activation reads version 0 and runs init again
/// over data that is already initialized — here, resetting the gold a later call added.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class LazyInitPersistenceTests
{
    private readonly TestClusterFixture _fixture;

    public LazyInitPersistenceTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 60_000)]
    public async Task InitFromServerApiCall_DoesNotRunAgainAfterReactivation()
    {
        var entityId = $"lazy-init-{Guid.NewGuid():N}";
        var prev = TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion;
        TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion = "1.0.0";
        try
        {
            var api = _fixture.GrainFactory.GetServerApi<IInitStartKitService>(entityId);
            await api.AddGoldAsync(5);                // init grants 100, the call adds 5
            Assert.Equal(105, await api.ReadGoldAsync());

            var grain = new GeneratedEntityGrainResolver()
                .GetEntityGrain(_fixture.GrainFactory, typeof(InitStartKitState).FullName!, entityId)!;
            await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
            await Task.Delay(200);

            Assert.Equal(105, await api.ReadGoldAsync());
        }
        finally { TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion = prev; }
    }
}
