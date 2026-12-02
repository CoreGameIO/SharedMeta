using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A call the server ran under a config version this client has not downloaded yet must still
/// replay under that version. Replay is synchronous, so it used to fall back to the session's config
/// for the first call at a new version, and the client state stayed off by the difference.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ExecutedConfigReplayTests
{
    private readonly TestClusterFixture _fixture;

    public ExecutedConfigReplayTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 60_000)]
    public async Task GlobalRollout_FirstCallAtNewVersion_ReplaysUnderIt_ForCallerAndObserver()
    {
        var entityId = $"exec_replay_{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        var prev = TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion;
        TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion = "1.0.0";
        try
        {
            await using var caller = new TestClientSetup(server, $"caller_{Guid.NewGuid():N}", clientAppVersion: "1.0.0");
            await caller.ConnectAsync();
            var callerResolver = caller.CreateResolver();
            var api = await callerResolver.GetServiceAsync<ExecutedReplayServiceApiClient>(entityId);

            await using var observer = new TestClientSetup(server, $"observer_{Guid.NewGuid():N}", clientAppVersion: "1.0.0");
            await observer.ConnectAsync();
            var observerResolver = observer.CreateResolver();
            await observerResolver.GetServiceAsync<ExecutedReplayServiceApiClient>(entityId);

            await api.AddAsync();   // config 1.0: +10
            Assert.Equal(10, callerResolver.GetState<ExecutedReplayState>(entityId).Value);
            await WaitUntilAsync(() => observerResolver.GetState<ExecutedReplayState>(entityId).Value == 10);

            // Live rollout: the Global entity now runs under 1.1, which neither session has.
            TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion = "1.1.0";
            await api.AddAsync();   // config 1.1: +20

            Assert.Equal(30, callerResolver.GetState<ExecutedReplayState>(entityId).Value);
            await WaitUntilAsync(() => observerResolver.GetState<ExecutedReplayState>(entityId).Value != 10);
            Assert.Equal(30, observerResolver.GetState<ExecutedReplayState>(entityId).Value);

            Assert.Empty(caller.DetectedIssues);
            Assert.Empty(observer.DetectedIssues);
        }
        finally
        {
            TestServerConfiguration.ConfigVersionResolver.CurrentClientVersion = prev;
        }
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
