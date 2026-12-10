using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Broadcasts for a method whose ApiClient this client does not hold are applied at entity level.
/// That handler is then the only one that runs, so it has to do everything an ApiClient would:
/// advance the optimistic random past a patch, and apply the method's trigger ops.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class UnownedMethodBroadcastTests
{
    private const ushort BumpId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IForcePatchFixtureService_Bump_v1;
    private const ushort BumpRandomId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IForcePatchFixtureService_BumpRandom_v1;

    private readonly TestClusterFixture _fixture;

    public UnownedMethodBroadcastTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 30_000)]
    public async Task PatchBroadcast_AdvancesOptimisticRandom()
    {
        // Legacy build: BumpRandom at v0 → ForceServerPatch, so its broadcasts arrive as patches.
        await using var pair = await ConnectPairAsync(LegacySignature(BumpRandomId));

        var value = await pair.BobApi.BumpRandomAsync();
        await WaitUntilAsync(() => pair.AliceView.MutationCount > 0 && pair.AliceView.State.Value == value);

        // Bob's random is in step with the server (he ran BumpRandom himself) and he replays
        // Alice's roll from its broadcast, so his LastRoll is the server's.
        var aliceRoll = await pair.AliceView.RollAsync();
        await WaitUntilAsync(() => pair.BobApi.State.Rolls == 1);

        Assert.Equal(pair.BobApi.State.LastRoll, aliceRoll);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReplayBroadcast_AppliesTriggers()
    {
        await using var pair = await ConnectPairAsync(null);

        // Wait for both mutations (Bump + its OnBumped trigger) via OnStateMutated rather than
        // polling State.Value: HandleEntityBroadcast applies Bump before ApplyTriggerOperations,
        // so polling State.Value can race ahead of OnBumped setting State.Bumps = 1.
        var done = WaitForMutations(pair.AliceView, 2);

        var value = await pair.BobApi.BumpAsync(5);
        await done.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(value, pair.AliceView.State.Value);
        Assert.Equal(1, pair.AliceView.State.Bumps);
    }

    [Fact(Timeout = 30_000)]
    public async Task PatchBroadcast_AppliesTriggerPatches()
    {
        await using var pair = await ConnectPairAsync(LegacySignature(BumpId));

        var done = WaitForMutations(pair.AliceView, 2);

        var value = await pair.BobApi.BumpAsync(5);
        await done.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(value, pair.AliceView.State.Value);
        Assert.Equal(1, pair.AliceView.State.Bumps);
    }

    private static Task WaitForMutations(ForcePatchFixtureViewServiceApiClient api, int expectedCount)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int seen = 0;
        api.OnStateMutated += () =>
        {
            if (Interlocked.Increment(ref seen) >= expectedCount)
                tcs.TrySetResult();
        };
        return tcs.Task;
    }

    /// <summary>
    /// Owned-service counterpart: even when Alice holds ForcePatchFixtureServiceApiClient herself,
    /// an OnStateMutated listener fires during HandleEntityBroadcast's ApplyPatch — before the
    /// ApiClient's own broadcast handler runs. The optimistic random must already be advanced so a
    /// synchronous optimistic call from OnStateMutated stays in step with the server.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task OwnedPatchBroadcast_OnStateMutatedSeesAdvancedOptimisticRandom()
    {
        var entityId = $"owned_patch_mut_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var alice = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}",
            clientSignature: LegacySignature(BumpRandomId));
        await using var bob = new TestClientSetup(server, $"bob-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        await bob.ConnectAsync();

        var aliceApi = await alice.CreateResolver().GetServiceAsync<ForcePatchFixtureServiceApiClient>(entityId);
        var aliceView = await alice.CreateResolver().GetServiceAsync<ForcePatchFixtureViewServiceApiClient>(entityId);
        var bobApi = await bob.CreateResolver().GetServiceAsync<ForcePatchFixtureServiceApiClient>(entityId);

        bool triggered = false;
        Task<int>? rollFromMutated = null;
        aliceApi.OnStateMutated += () =>
        {
            if (!triggered && aliceApi.State.Value > 0)
            {
                triggered = true;
                rollFromMutated = aliceView.RollAsync();
            }
        };

        await bobApi.BumpRandomAsync();
        await WaitUntilAsync(() => rollFromMutated != null);

        var aliceRoll = await rollFromMutated!;
        await WaitUntilAsync(() => bobApi.State.Rolls == 1);

        Assert.Equal(bobApi.State.LastRoll, aliceRoll);
        Assert.Empty(alice.DetectedIssues);
    }

    /// <summary>Alice holds only the view service on the entity; Bob holds the fixture service.</summary>
    private async Task<Pair> ConnectPairAsync(MetaClientSignature? aliceSignature)
    {
        var entityId = $"unowned_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var alice = new TestClientSetup(server, $"alice-{Guid.NewGuid():N}", clientSignature: aliceSignature);
        var bob = new TestClientSetup(server, $"bob-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        await bob.ConnectAsync();
        var aliceView = await alice.CreateResolver().GetServiceAsync<ForcePatchFixtureViewServiceApiClient>(entityId);
        var bobApi = await bob.CreateResolver().GetServiceAsync<ForcePatchFixtureServiceApiClient>(entityId);
        return new Pair(alice, bob, aliceView, bobApi);
    }

    private sealed record Pair(TestClientSetup Alice, TestClientSetup Bob,
        ForcePatchFixtureViewServiceApiClient AliceView, ForcePatchFixtureServiceApiClient BobApi) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Alice.DisposeAsync();
            await Bob.DisposeAsync();
        }
    }

    private static MetaClientSignature LegacySignature(ushort legacyMethodId)
    {
        var current = GameServiceDiscoveryBase.ClientSignature;
        var signature = new MetaClientSignature
        {
            ClientVersion = current.ClientVersion,
            KnownMethods = current.KnownMethods.Select(m => new KnownMethodEntry
            {
                ServiceName = m.ServiceName,
                Alias = m.Alias,
                Version = m.GlobalIndex == legacyMethodId ? 0 : m.Version,
                ArgHash = m.ArgHash,
                GlobalIndex = m.GlobalIndex,
            }).ToList(),
            KnownStateTypes = current.KnownStateTypes,
        };
        signature.SignatureHash = signature.ComputeHash();
        return signature;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached in 5s.");
            await Task.Delay(20);
        }
    }
}
