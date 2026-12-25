using SharedMeta.Core.Framework;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Orleans.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The reference lobby: matches form and reach every player's entity, invalid requests are
/// refused, a wait limit cancels with Timeout. The players are counters implementing ILobbyListener.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class LobbyGrainTests
{
    private readonly TestClusterFixture _fixture;

    public LobbyGrainTests(TestClusterFixture fixture) => _fixture = fixture;

    private ILobbyGrain Lobby() => _fixture.GrainFactory.GetGrain<ILobbyGrain>($"mode-{Guid.NewGuid():N}");

    private async Task<CounterState> ReadAsync(string entityId)
    {
        var grain = new GeneratedEntityGrainResolver().GetEntityGrain(_fixture.GrainFactory, typeof(CounterState).FullName!, entityId)!;
        var bytes = await grain.GetEntityStateAsync();
        return bytes == null ? new CounterState() : _fixture.Serializer.Unpack<CounterState>(bytes)!;
    }

    private async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (int i = 0; i < 100; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Condition not met within timeout.");
    }

    [Fact(Timeout = 30_000)]
    public async Task TwoPlayers_FormAMatch_BothEntitiesHearIt()
    {
        var lobby = Lobby();
        var a = $"lobby_a_{Guid.NewGuid():N}";
        var b = $"lobby_b_{Guid.NewGuid():N}";

        var first = await lobby.RequestMatchAsync(a, "alice", new MatchRequest { PlayerCount = 2, MaxWaitSeconds = 0 });
        Assert.True(first.Success);
        Assert.Equal(1, first.QueuePosition);

        var second = await lobby.RequestMatchAsync(b, "bob", new MatchRequest { PlayerCount = 2, MaxWaitSeconds = 0 });
        Assert.True(second.Success);
        Assert.Equal(0, second.QueuePosition);   // completed the match at once
        Assert.Equal(0, await lobby.GetQueueLengthAsync());

        await WaitForAsync(async () => (await ReadAsync(a)).LastMatchId != null && (await ReadAsync(b)).LastMatchId != null);
        Assert.Equal((await ReadAsync(a)).LastMatchId, (await ReadAsync(b)).LastMatchId);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(1)]
    public async Task InvalidPlayerCount_IsRefused(int playerCount)
    {
        var result = await Lobby().RequestMatchAsync($"lobby_x_{Guid.NewGuid():N}", "x", new MatchRequest { PlayerCount = playerCount });
        Assert.False(result.Success);
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitLimit_CancelsWithTimeout()
    {
        var lobby = Lobby();
        var a = $"lobby_t_{Guid.NewGuid():N}";
        Assert.True((await lobby.RequestMatchAsync(a, "alice", new MatchRequest { PlayerCount = 2, MaxWaitSeconds = 1 })).Success);

        await WaitForAsync(async () => await lobby.GetQueueLengthAsync() == 0);
        // OnMatchmakingUpdate on enqueue, then OnMatchCancelled on timeout.
        await WaitForAsync(async () => (await ReadAsync(a)).LobbyNotifications >= 2);
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitingWithoutALimit_SurvivesTheIdleCollection()
    {
        var lobby = Lobby();
        Assert.True((await lobby.RequestMatchAsync($"lobby_i_{Guid.NewGuid():N}", "alice", new MatchRequest { PlayerCount = 2, MaxWaitSeconds = 0 })).Success);

        await Task.Delay(TimeSpan.FromSeconds(5));
        await _fixture.GrainFactory.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.FromSeconds(3));
        await Task.Delay(500);

        Assert.Equal(1, await lobby.GetQueueLengthAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task Cancel_RemovesFromQueue_WithoutCallingBackTheCaller()
    {
        var lobby = Lobby();
        var a = $"lobby_c_{Guid.NewGuid():N}";
        Assert.True((await lobby.RequestMatchAsync(a, "alice", new MatchRequest { PlayerCount = 3, MaxWaitSeconds = 0 })).Success);
        await WaitForAsync(async () => (await ReadAsync(a)).LobbyNotifications == 1);   // the enqueue update

        Assert.True(await lobby.CancelMatchAsync(a));
        Assert.Equal(0, await lobby.GetQueueLengthAsync());
        await Task.Delay(300);
        Assert.Equal(1, (await ReadAsync(a)).LobbyNotifications);   // no OnMatchCancelled for the caller
    }
}
