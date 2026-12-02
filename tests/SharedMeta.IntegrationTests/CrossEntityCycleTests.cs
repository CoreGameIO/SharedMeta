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

    // A → server code (ServerApi) → B → A: the chain used to stop at the server code, so B's call
    // back into the waiting A blocked both until the grain call timeout.
    [Fact(Timeout = 15_000)]
    public async Task CycleThroughServerCode_FailsFast()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IPingPongService>(a).RelayViaServerAsync(b, a, 1));
        Assert.Contains("cycle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 15_000)]
    public async Task ServerCodeCallingBackIntoItsOwnEntity_FailsFast()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IPingPongService>(a).RelayViaServerAsync(a, b, 0));
        Assert.Contains("cycle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 15_000)]
    public async Task ChainThroughServerCode_WithoutACycle_Answers()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        var b = $"pp_b_{Guid.NewGuid():N}";
        var c = $"pp_c_{Guid.NewGuid():N}";

        // A → server code → B → C, nobody calls back.
        Assert.Equal(1, await _fixture.GrainFactory.GetServerApi<IPingPongService>(a).RelayViaServerAsync(b, c, 1));
    }

    [Fact]
    public void FinishedCall_NoLongerCountsAsWaiting()
    {
        var self = SharedMeta.Server.Core.Grains.CrossEntityCallScope.Key("S", "a");
        var frame = SharedMeta.Server.Core.Grains.CrossEntityCallScope.Enter(new[] { "S|z" }, self);

        Assert.Throws<SharedMeta.Server.Core.Grains.CrossEntityCycleException>(
            () => SharedMeta.Server.Core.Grains.CrossEntityCallScope.ChainFor("S", "z"));
        Assert.Equal(new[] { "S|z", self }, SharedMeta.Server.Core.Grains.CrossEntityCallScope.ChainFor("S", "b"));

        // Work the call started without awaiting still holds the frame after the call ended.
        frame.Dispose();
        Assert.Null(SharedMeta.Server.Core.Grains.CrossEntityCallScope.ChainFor("S", "z"));
    }

    [Fact(Timeout = 15_000)]
    public async Task ReadingAnEntityNobodyCreated_ReturnsNull()
    {
        var a = $"pp_a_{Guid.NewGuid():N}";
        Assert.Equal(-1, await _fixture.GrainFactory.GetServerApi<IPingPongService>(a).ReadHitsAsync($"pp_none_{Guid.NewGuid():N}"));
    }
}
