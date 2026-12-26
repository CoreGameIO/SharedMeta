using SharedMeta.Client;
using SharedMeta.Serialization.MemoryPack;
using VibeCodeTycoon.Shared;
using Xunit;

namespace VibeCodeTycoon.Tests;

public class LeaderboardTests
{
    private readonly LeaderboardService _board = new()
    {
        Context = new ClientMetaContext<LeaderboardState>(new LeaderboardState(), new MemoryPackMetaSerializer()),
    };

    private static RaceResult Release(string player, int seconds, int tokens, int approachId = 1, int rivalId = 0, int league = 1)
        => new() { PlayerId = player, RivalId = rivalId, ApproachId = approachId, League = league, Seconds = seconds, TokensSpent = tokens };

    private string Top(LeaderboardOrder order, int approachId = 0)
        => string.Join(" ", _board.GetTop(order, approachId, "").Top.Select(r => $"{r.Rank}.{r.Result.PlayerId}{(r.Result.RivalId > 0 ? "#" + r.Result.RivalId : "")}"));

    [Fact]
    public void OrdersByHoursOrByTokens()
    {
        _board.Submit([Release("ann", 500, 3000), Release("bob", 600, 1500, approachId: 2), Release("", 550, 2000, approachId: 3, rivalId: 4)]);
        Assert.Equal("1.ann 2.#4 3.bob", Top(LeaderboardOrder.Hours));
        Assert.Equal("1.bob 2.#4 3.ann", Top(LeaderboardOrder.Tokens));
        Assert.Equal("1.bob", Top(LeaderboardOrder.Hours, approachId: 2));
    }

    /// <summary>The fastest release and the thriftiest one can be two different races.</summary>
    [Fact]
    public void KeepsTheBestOfATeamInEachOrder()
    {
        _board.Submit([Release("ann", 500, 3000)]);
        _board.Submit([Release("ann", 700, 2500)]);
        _board.Submit([Release("ann", 800, 4000)]);
        Assert.Equal(500, Assert.Single(_board.GetTop(LeaderboardOrder.Hours, 0, "").Top).Result.Seconds);
        Assert.Equal(2500, Assert.Single(_board.GetTop(LeaderboardOrder.Tokens, 0, "").Top).Result.TokensSpent);

        _board.Submit([Release("ann", 900, 5000, approachId: 2)]);
        Assert.Equal("1.ann 2.ann", Top(LeaderboardOrder.Hours));
    }

    [Fact]
    public void TheSameResultTwiceChangesNothing()
    {
        for (var i = 0; i < 2; i++) _board.Submit([Release("ann", 500, 3000), Release("", 600, 2000, rivalId: 1)]);
        Assert.Equal("1.ann 2.#1", Top(LeaderboardOrder.Hours));
    }

    [Fact]
    public void ShowsThePlayersOwnPlaceBelowTheTop()
    {
        _board.Submit(Enumerable.Range(1, 15).Select(i => Release("player" + i, 400 + i, 1000)).ToList());
        var view = _board.GetTop(LeaderboardOrder.Hours, 0, "player13");
        Assert.Equal((10, 13), (view.Top.Count, view.Mine!.Rank));
        Assert.Null(_board.GetTop(LeaderboardOrder.Hours, 0, "player3").Mine);
        Assert.Null(_board.GetTop(LeaderboardOrder.Hours, 0, "nobody").Mine);
    }

    [Fact]
    public void ALeagueHasItsPlayersWithTheirBestAndNoRivals()
    {
        _board.Submit([Release("ann", 900, 3000), Release("ann", 800, 3500, approachId: 2), Release("bob", 850, 2000), Release("", 700, 2000, rivalId: 4)]);
        _board.Submit([Release("ann", 500, 3000, league: 2), Release("eve", 600, 1000, league: 2)]);
        string League(int league, LeaderboardOrder order = LeaderboardOrder.Hours, int approachId = 0)
            => string.Join(" ", _board.GetLeagueTop(league, order, approachId, "").Top.Select(r => $"{r.Rank}.{r.Result.PlayerId}:{r.Result.Seconds}"));

        Assert.Equal("1.ann:800 2.bob:850", League(1));
        Assert.Equal("1.bob:850 2.ann:900", League(1, LeaderboardOrder.Tokens));
        Assert.Equal("1.bob:850 2.ann:900", League(1, approachId: 1));
        Assert.Equal("1.ann:500 2.eve:600", League(2));
        Assert.Equal("", League(3));
        // A team is once with a strategy in the list of all leagues.
        Assert.Equal("1.ann 2.eve 3.#4 4.ann 5.bob", Top(LeaderboardOrder.Hours));
    }

    [Fact]
    public void ExpertsDoNotPushBeginnersOut()
    {
        _board.Submit([Release("slow", 2000, 5000)]);
        _board.Submit(Enumerable.Range(1, 1_001).Select(i => Release("pro" + i, 400, 1000, league: 4)).ToList());
        Assert.Equal("slow", Assert.Single(_board.GetLeagueTop(1, LeaderboardOrder.Hours, 0, "").Top).Result.PlayerId);
        Assert.Equal(1_000, _board.GetLeagueTop(4, LeaderboardOrder.Hours, 0, "pro1000").Mine!.Rank);
        Assert.Null(_board.GetLeagueTop(4, LeaderboardOrder.Hours, 0, "pro1001").Mine);
    }

    [Fact]
    public void AReleaseKeepsItsTimeAndTokens()
    {
        var racer = new Racer(TycoonConfig.Bundled, 1, 1, Skill.Expert(2));
        racer.Play();
        var result = Assert.Single(racer.State.Results);
        Assert.Equal((2, 1, racer.Seconds, racer.State.Race.TokensSpent), (result.ApproachId, result.League, result.Seconds, result.TokensSpent));
        Assert.True(result.TokensSpent > 1000);
    }
}
