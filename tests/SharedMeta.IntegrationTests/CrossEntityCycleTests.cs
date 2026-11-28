using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Entity grains handle one call at a time. A → B → A used to block both until the grain call
/// timeout; it is refused at once. Reading a waiting caller's state is not a cycle and answers.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class CrossEntityCycleTests
{
    private readonly TestClusterFixture _fixture;

    public CrossEntityCycleTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 15_000)]
    public async Task CallBackIntoWaitingCaller_FailsFastWithCycle()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IPingPongService>(a).PingAsync(b, 2));
        Assert.Contains("cycle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 15_000)]
    public async Task OneHop_IsNotACycle()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";
        Assert.Equal(1, await _fixture.GrainFactory.GetServerApi<IPingPongService>(a).PingAsync(b, 1));
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadingWaitingCallersState_Answers()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";
        Assert.Equal(42, await _fixture.GrainFactory.GetServerApi<IPingPongService>(a).AskToReadMeAsync(b));
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadingAnEntityNobodyCreated_ReturnsNull()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        Assert.Equal(-1, await _fixture.GrainFactory.GetServerApi<IPingPongService>(a).ReadHitsAsync($"pp_none_{Guid.NewGuid():N}"));
    }
}
