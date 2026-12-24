using System.Collections.Concurrent;
using MemoryPack;
using VibeCodeTycoon.Shared;
using Xunit;
using Xunit.Abstractions;

namespace VibeCodeTycoon.Tests;

public class RaceTests(ITestOutputHelper output)
{
    private static TycoonConfig C => TycoonConfig.Bundled;

    /// <summary>The cheapest ticket all race long must not be the way to win.</summary>
    [Fact]
    public void BigTicketsBeatTypos()
    {
        var used = new ConcurrentDictionary<int, int>();
        Parallel.For(0, 20, seed =>
        {
            var racer = new Racer(C, seed, 2, Skill.Expert(1 + seed % 4));
            racer.Play();
            foreach (var e in racer.State.Race.Log.Where(e => e.Kind == LogKind.Merge)) used.AddOrUpdate(C.Ticket(e.Arg)!.Tier, 1, (_, n) => n + 1);
        });
        output.WriteLine("merged by tier: " + string.Join(", ", used.OrderBy(u => u.Key).Select(u => $"{u.Key}: {u.Value}")));
        Assert.True(used[1] < used.Values.Sum() / 4);
    }

    [Fact]
    public void EveryRivalReleasesInReasonableTime()
    {
        var minutes = new ConcurrentDictionary<string, ConcurrentBag<int>>();
        Parallel.For(0, 40, seed =>
        {
            foreach (var league in C.Leagues)
                foreach (var rival in RaceTrack.Finished(new Racer(C, seed, league.Id, new()).State, C).Rivals)
                {
                    Assert.True(rival.State.ReleasedAt > 0, $"{rival.Def.Key}, league {league.Id}, seed {seed}: {rival.State.Features} features, debt {rival.State.TechDebt}");
                    minutes.GetOrAdd($"{league.Id} {rival.Def.Key}", _ => new()).Add((int)(rival.State.ReleasedAt - rival.State.Race.StartedAt));
                }
        });
        foreach (var (name, times) in minutes.OrderBy(m => m.Key))
        {
            var sorted = times.Order().ToList();
            output.WriteLine($"{name,-22} {sorted[0] / 60.0:F1} / {sorted[20] / 60.0:F1} / {sorted[^1] / 60.0:F1} min");
            // The first two leagues wait for those who are new to the game.
            var (from, to) = name[0] switch { '1' => (19, 29), '2' => (16, 22), _ => (6, 16) };
            Assert.InRange(sorted[20] / 60, from, to);
        }
    }

    /// <summary>
    /// The client looks at the rivals every second, the server only when the race needs them, maybe hours
    /// later and from a saved state: they must see the same race.
    /// </summary>
    [Fact]
    public void ClientAndServerSeeTheSameRivals()
    {
        for (var seed = 0; seed < 10; seed++)
        {
            var client = new Racer(C, seed, 1 + seed % 4, new());
            client.Play(watch: racer => RaceTrack.Of(racer.State, C, racer.Now));
            var server = Clone(client.State);
            Assert.Equal(Describe(RaceTrack.Of(client.State, C, client.Now)), Describe(RaceTrack.Of(server, C, client.Now)));
            Assert.Equal(Describe(RaceTrack.Finished(client.State, C)), Describe(RaceTrack.Finished(server, C)));
        }

        static string Describe(RaceTrack track) => string.Join("\n", track.Rivals.Select(r => Convert.ToHexString(MemoryPackSerializer.Serialize(r.State))));
    }

    /// <summary>A rival the player beats to a milestone gets the smaller prize, and so a different race.</summary>
    [Fact]
    public void ThePlayerChangesTheRivalsRace()
    {
        var racer = new Racer(C, 1, 1, new());
        var before = Prizes(RaceTrack.Finished(racer.State, C));
        racer.State.Race.MilestonesAt.Add(racer.State.Race.StartedAt + 60);
        var after = Prizes(RaceTrack.Finished(racer.State, C));
        Assert.Contains(0, before);
        Assert.DoesNotContain(0, after);

        static List<int> Prizes(RaceTrack track) => track.Rivals
            .Select(r => r.State.Race.Log.First(e => e.Kind == LogKind.Milestone && e.Arg == 0).Arg2).ToList();
    }

    [Fact]
    public void PlacesMoveThePlayerBetweenLeagues()
    {
        var s = Studio.New(1);
        s.State.Karma = 7;
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.StartRace(3)));
        Assert.Equal(ActionResult.Ok, s.Run(x => x.GiveUpRace()));
        Assert.Equal((4, 1, 7), (s.State.Race.Place, s.State.Race.NextLeague, s.State.Karma));
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.GiveUpRace()));

        s.Run(x => x.StartRace(3));
        s.State.Features = C.Release.FeaturesReq;
        s.State.ObjectivesClaimed = C.Release.Id - 1;
        s.State.Mcps[C.Release.ReqMcpId - 1].Level = C.Release.ReqMcpLevel;
        s.Now += 60;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.ClaimObjective(C.Release.Id)));
        Assert.Equal((1, 2, 1, 60), (s.State.Race.Place, s.State.Race.NextLeague, s.State.Race.Wins, s.State.Race.BestSec));

        s.Run(x => x.StartRace(3));
        Assert.Equal((3, 2, 0, 1), (s.State.Race.Number, s.State.Race.League, s.State.Race.Place, s.State.Race.Wins));
        Assert.Equal((C.Balance.StartCash, 0, 0, 7 + C.Balance.PlaceKarma[0]), (s.State.Cash, s.State.Features, s.State.Race.Log.Count, s.State.Karma));
    }

    [Fact]
    public void TheLogTellsWhatADecisionDidToTheSpeed()
    {
        var s = Studio.New(1);
        s.State.Cash = 1_000;
        s.Run(x => x.UnlockModel(2));
        s.Run(x => x.EquipModel(0, 2));
        s.State.Desks[0].ContextPct = 100;
        s.Run(x => x.CompactContext(0));
        var log = s.State.Race.Log;
        Assert.Equal([LogKind.Model, LogKind.Compact], log.Select(e => e.Kind));
        Assert.All(log, e => Assert.True(e.PaceAfter > e.PaceBefore, $"{e.Kind}: {e.PaceBefore} -> {e.PaceAfter}"));
    }

    private static T Clone<T>(T value) => MemoryPackSerializer.Deserialize<T>(MemoryPackSerializer.Serialize(value))!;
}
