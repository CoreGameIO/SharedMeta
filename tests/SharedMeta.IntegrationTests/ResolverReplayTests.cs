using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Resolver-side replay: CrossOptimistic targets run as their grain runs them, foreign-service
/// replays get the entity id and siblings, a lazily subscribed entity keeps its broadcasts,
/// snapshots are installed once with the randoms already adopted.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ResolverReplayTests
{
    private readonly TestClusterFixture _fixture;

    public ResolverReplayTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task CrossOptimistic_TargetUsesItsOwnRandomAndEntityId_AndRaisesItsMutation()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await using var observer = new TestClientSetup(server);
        await caller.ConnectAsync();
        await observer.ConnectAsync();

        var entityA = $"roll_A_{Guid.NewGuid():N}";
        var entityB = $"roll_B_{Guid.NewGuid():N}";
        var resolver = caller.CreateResolver();
        var apiA = await resolver.GetServiceAsync<CounterServiceApiClient>(entityA);
        var apiB = await resolver.GetServiceAsync<CounterServiceApiClient>(entityB);
        var observerResolver = observer.CreateResolver();
        await observerResolver.GetServiceAsync<CounterServiceApiClient>(entityB);

        int mutations = 0;
        apiB.OnStateMutated += () => Interlocked.Increment(ref mutations);

        await apiA.RollCrossEntityAsync(entityB);
        await apiA.RollCrossEntityAsync(entityB);

        Assert.Equal(2, mutations);
        await WaitUntilAsync(() => observerResolver.GetState<CounterState>(entityB).Sum
                                   == resolver.GetState<CounterState>(entityB).Sum);
        Assert.Empty(caller.DetectedIssues);
    }

    [Fact(Timeout = 30_000)]
    public async Task ForeignServiceReplay_HasTheEntityIdAndSiblings()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await using var observer = new TestClientSetup(server);
        await caller.ConnectAsync();
        await observer.ConnectAsync();

        var entityId = $"aux_sibling_{Guid.NewGuid():N}";
        var aux = await caller.CreateResolver().GetServiceAsync<CounterAuxServiceApiClient>(entityId);
        var observerResolver = observer.CreateResolver();
        await observerResolver.GetServiceAsync<CounterServiceApiClient>(entityId); // no Aux client here

        var serverSum = await aux.AuxViaSiblingAsync(5);

        Assert.Equal(5 + entityId.Length, serverSum);
        await WaitUntilAsync(() => observerResolver.GetState<CounterState>(entityId).Sum == serverSum);
    }

    [Fact(Timeout = 30_000)]
    public async Task EnsureSubscribed_KeepsTheServicesBroadcasts()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var lazy = new TestClientSetup(server);
        await using var other = new TestClientSetup(server);
        await lazy.ConnectAsync();
        await other.ConnectAsync();

        var entityId = $"lazy_{Guid.NewGuid():N}";
        var lazyResolver = lazy.CreateResolver();
        await ((ICrossEntityResolver)lazyResolver).EnsureSubscribedAsync(entityId, typeof(CounterState).FullName!);
        var otherApi = await other.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);

        await otherApi.AddValueAsync(10, 1);

        await WaitUntilAsync(() => lazyResolver.GetState<CounterState>(entityId).Sum == 10);
    }

    [Fact(Timeout = 30_000)]
    public async Task RefreshedSnapshot_IsInstalledOnce_AfterEveryClientAdoptedItsRandoms()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);
        await client.ConnectAsync();

        var entityId = $"snapshot_{Guid.NewGuid():N}";
        var resolver = client.CreateResolver();
        var counter = await resolver.GetServiceAsync<CounterServiceApiClient>(entityId);
        var aux = await resolver.GetServiceAsync<CounterAuxServiceApiClient>(entityId);
        var container = resolver.GetStateContainer<CounterState>(entityId);
        var before = container.MutationCount;

        var events = new List<string>();
        counter.OnStateMutated += () => events.Add("counter:mutated");
        aux.OnStateMutated += () => events.Add("aux:mutated");
        counter.OnStateRefreshed += s => events.Add($"counter:refreshed:{s.Sum}");
        aux.OnStateRefreshed += s => events.Add($"aux:refreshed:{s.Sum}");

        resolver.ApplySubscriptionVerdicts(new List<SubscriptionResult>
        {
            new()
            {
                EntityId = entityId,
                StateTypeName = typeof(CounterState).FullName!,
                Status = SubscriptionStatus.Refreshed,
                EntitySequenceNumber = 99,
                StateBytes = client.Serializer.Pack(new CounterState { Sum = 77 }).ToArray(),
            },
        });

        Assert.Equal(before + 1, container.MutationCount);
        Assert.Equal(new[] { "counter:mutated", "aux:mutated", "counter:refreshed:77", "aux:refreshed:77" }, events);
        Assert.Equal(77, counter.State.Sum);
    }

    /// <summary>
    /// A Refreshed verdict at another config version: the configs are downloaded before the
    /// snapshot goes in, so the first game code to see the snapshot already sees the new configs.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task RefreshedSnapshot_AtNewConfigVersion_IsInstalledWithItsConfigs()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, clientAppVersion: "1.0.0");
        await client.ConnectAsync();

        var entityId = $"refresh_cfg_{Guid.NewGuid():N}";
        var resolver = client.CreateResolver();
        var api = await resolver.GetServiceAsync<SharedScopeServiceApiClient>(entityId);
        Assert.Equal(1, api.LocalConfigMajorSync());

        // A slow download: a refresh left running in the background would lose the race.
        resolver.RegisterConfigProvider(new SlowConfigProvider<SharedScopeConfig>(v => new SharedScopeConfig { Major = v.Major }));
        int majorSeenOnRefresh = 0;
        api.OnStateRefreshed += _ => majorSeenOnRefresh = api.LocalConfigMajorSync();

        await resolver.ApplySubscriptionVerdictsAsync(new List<SubscriptionResult>
        {
            new()
            {
                EntityId = entityId,
                StateTypeName = typeof(SharedScopeState).FullName!,
                Status = SubscriptionStatus.Refreshed,
                EntitySequenceNumber = 5,
                StateBytes = client.Serializer.Pack(new SharedScopeState()).ToArray(),
                ConfigVersions = new List<ConfigVersionEntry> { ConfigVersionEntry.For(typeof(SharedScopeConfig), new MetaConfigVersion(2, 0, 0)) },
            },
        });

        Assert.Equal(2, majorSeenOnRefresh);
    }

    private sealed class SlowConfigProvider<T> : IClientMetaConfigProvider<T> where T : class
    {
        private readonly Func<MetaConfigVersion, T> _factory;
        public SlowConfigProvider(Func<MetaConfigVersion, T> factory) => _factory = factory;

        public async Task<T> GetConfigAsync(MetaConfigVersion version)
        {
            await Task.Delay(100);
            return _factory(version);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task DisposedApiClient_NoLongerRaisesOnStateMutated()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);
        await client.ConnectAsync();

        var entityId = $"disposed_{Guid.NewGuid():N}";
        var resolver = client.CreateResolver();
        var api = await resolver.GetServiceAsync<CounterServiceApiClient>(entityId);
        var container = resolver.GetStateContainer<CounterState>(entityId);
        int fired = 0;
        api.OnStateMutated += () => fired++;

        api.Dispose();
        container.NotifyMutated();

        Assert.Equal(0, fired);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }
}
