using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// One generic sub-object type closed with different type arguments in one state, and shared by a
/// second state of the same namespace. The generated wrappers, appliers and schemas used the open
/// type's name and collided (CS0101 / CS0102 / CS0111); this assembly building is half the test.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class GenericSubTypePatchTests
{
    private readonly TestClusterFixture _fixture;

    public GenericSubTypePatchTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task ServerPatch_ThroughEachGenericClosing_ReachesEveryClient()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await using var observer = new TestClientSetup(server);
        await caller.ConnectAsync();
        await observer.ConnectAsync();

        var entityId = $"slots_{Guid.NewGuid():N}";
        var callerResolver = caller.CreateResolver();
        var api = await callerResolver.GetServiceAsync<GenericSlotsServiceApiClient>(entityId);
        var observerResolver = observer.CreateResolver();
        await observerResolver.GetServiceAsync<GenericSlotsServiceApiClient>(entityId);

        // Wait on OnMutated rather than polling Labels.Count: CollectionPatchApplier applies
        // structural ops (Insert, making Count == 2) before element subtrees (Labels[0].Value = "b!"),
        // so polling Count races mid-patch. OnMutated fires only after the whole patch has applied.
        var observerContainer = observerResolver.GetStateContainer<GenericSlotsState>(entityId);
        var observerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int observerMutations = 0;
        observerContainer.OnMutated += () =>
        {
            if (Interlocked.Increment(ref observerMutations) >= 2)
                observerDone.TrySetResult();
        };

        await api.FillAsync(10, 2, "a");
        await api.FillAsync(5, 1, "b");

        await observerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var resolver in new[] { callerResolver, observerResolver })
        {
            var state = resolver.GetState<GenericSlotsState>(entityId);
            Assert.Equal(15, state.Gold.Value);
            Assert.Equal(3, state.Charges.Value);
            Assert.Equal(new[] { "b!", "b" }, state.Labels.Select(l => l.Value));
        }

        var other = await callerResolver.GetServiceAsync<OtherSlotsServiceApiClient>($"other_{Guid.NewGuid():N}");
        await other.ChargeAsync(4);
        Assert.Equal(4, other.State.Charges.Value);
    }
}
