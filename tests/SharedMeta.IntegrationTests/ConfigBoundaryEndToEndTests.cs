using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// [MetaConfigStructureBoundary] on a [ServiceConfig], end to end: an old client joining a session
/// pinned past the boundary has its calls force-patched, a current one runs them locally — and both
/// end up with the server's state.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ConfigBoundaryEndToEndTests
{
    private readonly TestClusterFixture _fixture;

    public ConfigBoundaryEndToEndTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 60_000)]
    public async Task OldClient_OnSessionPinnedPastTheBoundary_IsForcePatched()
    {
        using var serverVersion = _fixture.UseCurrentClientVersion("2.0.0");
        var entityId = $"boundary_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        await using var current = new TestClientSetup(server, $"new_{Guid.NewGuid():N}", clientAppVersion: "2.0.0");
        await current.ConnectAsync();
        var currentResolver = current.CreateResolver();
        var currentApi = await currentResolver.GetServiceAsync<BoundaryServiceApiClient>(entityId);   // pins 2.0

        await using var old = new TestClientSetup(server, $"old_{Guid.NewGuid():N}", clientAppVersion: "1.0.0");
        await old.ConnectAsync();
        var oldResolver = old.CreateResolver();
        var oldApi = await oldResolver.GetServiceAsync<BoundaryServiceApiClient>(entityId);

        // Run locally, the old client would add its 1.x step (10); the server adds 2.x's (20).
        await oldApi.BumpAsync();
        Assert.Equal(20, oldResolver.GetState<BoundaryState>(entityId).Value);

        // An Optimistic call answers from the local state, which has the other client's call only now.
        await WaitUntilAsync(() => currentResolver.GetState<BoundaryState>(entityId).Value == 20);
        await currentApi.BumpAsync();
        Assert.Equal(40, currentResolver.GetState<BoundaryState>(entityId).Value);
        await WaitUntilAsync(() => oldResolver.GetState<BoundaryState>(entityId).Value == 40);

        Assert.Empty(old.DetectedIssues);
        Assert.Empty(current.DetectedIssues);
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
