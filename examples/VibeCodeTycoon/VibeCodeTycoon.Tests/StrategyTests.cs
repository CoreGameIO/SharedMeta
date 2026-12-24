using System.Collections.Concurrent;
using VibeCodeTycoon.Shared;
using Xunit;
using Xunit.Abstractions;

namespace VibeCodeTycoon.Tests;

/// <summary>
/// The balance of the strategies: races played by bots of different skill, compared with each other and
/// with <see cref="BalanceModel"/>. The printed tables are those of BALANCE.md.
/// </summary>
public class StrategyTests(ITestOutputHelper output)
{
    private const int Races = 100;

    private static readonly (string Name, Func<int, Skill> Of)[] Levels =
        [("expert", Skill.Expert), ("good", Skill.Good), ("average", Skill.Average), ("newcomer", Skill.Newcomer),
            ("listener", Skill.Listener), ("first-timer", Skill.FirstTimer)];

    // Several tests look at the same races.
    private static readonly ConcurrentDictionary<(string, int, int), Lazy<List<Racer>>> Played = new();

    private static TycoonConfig C => TycoonConfig.Bundled;

    private static List<Racer> Play(string level, int approachId, int league = 1)
        => Played.GetOrAdd((level, approachId, league), _ => new(() => Play(Levels.First(l => l.Name == level).Of(approachId), league))).Value;

    private static List<Racer> Play(Skill skill, int league)
    {
        var racers = new Racer[Races];
        Parallel.For(0, Races, seed =>
        {
            racers[seed] = new Racer(C, seed + 1, league, skill);
            racers[seed].Play();
        });
        return racers.ToList();
    }

    private static double Seconds(List<Racer> races) => races.Average(r => r.Seconds);
    private static double Tokens(List<Racer> races) => races.Average(r => r.State.Race.TokensSpent);
    private static double Count(List<Racer> races, LogKind kind) => races.Average(r => r.State.Race.Log.Count(e => e.Kind == kind));
    private static double Mvp(List<Racer> races) => races.Average(r => r.State.Race.MilestonesAt[0] - r.State.Race.StartedAt);
    private static string Clock(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";

    /// <summary>No strategy is the only right one, however well the player plays.</summary>
    [Fact]
    public void StrategiesAreEquallyFast()
    {
        output.WriteLine("| player | strategy | release | ± 95% | tokens | burnouts | breaks | MVP |");
        foreach (var (level, _) in Levels)
        {
            var times = new List<double>();
            foreach (var a in C.Approaches)
            {
                var races = Play(level, a.Id);
                Assert.All(races, r => Assert.True(r.State.ReleasedAt > 0));
                times.Add(Seconds(races));
                var deviation = Math.Sqrt(races.Average(r => Math.Pow(r.Seconds - times[^1], 2)));
                output.WriteLine($"| {level} | {a.Key} | {Clock(times[^1])} | {1.96 * deviation / Math.Sqrt(Races):F0} s | {Tokens(races):F0} | {Count(races, LogKind.Burnout):F1} | {Count(races, LogKind.Break):F1} | {Clock(Mvp(races))} |");
            }
            // Without a plan the choice of the strategy itself is a lesson, so those players get more slack. The one
            // who listens to nobody has it easiest alone: there is less to look after.
            Assert.InRange(times.Max() / times.Min(), 1, level switch { "expert" or "good" or "average" => 1.12, "first-timer" => 1.35, _ => 1.25 });
        }
    }

    /// <summary>The same speed, but not the same game.</summary>
    [Fact]
    public void EachStrategyKeepsItsCharacter()
    {
        var (solo, team, balanced, blitz) = (Play("good", 1), Play("good", 2), Play("good", 3), Play("good", 4));
        Assert.True(Tokens(solo) > Tokens(blitz) && Tokens(blitz) > Tokens(balanced) && Tokens(balanced) > Tokens(team));
        Assert.True(Mvp(blitz) < Mvp(balanced) * 0.95 && Mvp(blitz) < Mvp(team) * 0.95);
        Assert.True(Count(team, LogKind.Burnout) < Count(blitz, LogKind.Burnout));
        Assert.All(solo, r => Assert.All(r.State.Desks, d => Assert.True(d.AgentId == 0 || C.Approach(1)!.AgentIds.Contains(d.AgentId))));
    }

    /// <summary>What solo is for: a strong model long before the others, and more big tickets than they get done.</summary>
    [Fact]
    public void SoloIsForBigTickets()
    {
        output.WriteLine("| player | strategy | strong model at | big tickets done | of those started |");
        foreach (var level in new[] { "good", "average", "listener" })
        {
            var rows = C.Approaches.Select(a =>
            {
                var races = Play(level, a.Id);
                var big = races.SelectMany(r => r.State.Race.Log).Where(e => e.Kind is LogKind.Merge or LogKind.ShipYolo or LogKind.Rewrite && C.Ticket(e.Arg)!.Tier >= 3).ToList();
                var clean = big.Count(e => e.Kind == LogKind.Merge);
                var strong = races.Select(r => r.State.Race.Log.Where(e => e.Kind == LogKind.Model && e.Arg2 >= 4).Select(e => (double)e.At).FirstOrDefault(Never)).Order().ElementAt(Races / 2);
                output.WriteLine($"| {level} | {a.Key} | {Clock(strong)} | {(double)clean / Races:F1} | {clean * 100 / big.Count}% |");
                return (a.IsSolo, Strong: strong, Clean: clean);
            }).ToList();
            var solo = rows.Single(r => r.IsSolo);
            Assert.All(rows.Where(r => !r.IsSolo), r => Assert.True(solo.Strong < r.Strong * 0.85, $"{level}: the strong model comes too late"));
            Assert.All(rows.Where(r => !r.IsSolo), r => Assert.True(solo.Clean >= r.Clean, $"{level}: too few big tickets"));
        }
    }

    private const double Never = 3600;

    /// <summary>The formula against the dice.</summary>
    [Fact]
    public void TheModelPredictsTheRaces()
    {
        output.WriteLine("| player | strategy | model | races | time | tokens | at rest | short of tokens |");
        foreach (var (level, of) in Levels.Take(3))
            foreach (var a in C.Approaches)
            {
                var races = Play(level, a.Id);
                var forecast = BalanceModel.Run(C, of(a.Id));
                var (time, tokens) = (forecast.Seconds / Seconds(races) - 1, forecast.TokensSpent / Tokens(races) - 1);
                output.WriteLine($"| {level} | {a.Key} | {Clock(forecast.Seconds)} | {Clock(Seconds(races))} | {time * 100:+0;-0;0}% | {tokens * 100:+0;-0;0}% | {forecast.AtRest * 100:F0}% | {forecast.TokenBound * 100:F0}% |");
                // It knows no waste: no half-finished tickets at the end, no money that waits for a click.
                Assert.InRange(time, -0.2, 0.08);
                // Nor the tickets a solo player starts for the flow and then leaves.
                Assert.InRange(tokens, a.IsSolo ? -0.25 : -0.15, 0.08);
            }
    }

    /// <summary>The model is good for choices too: it finds the same best moment for a break as the races.</summary>
    [Fact]
    public void RestingPaysOff()
    {
        int[] thresholds = [30, 40, 50, 60, 70, 101];
        output.WriteLine("model / races, break at fatigue " + string.Join(", ", thresholds.Select(t => t > 100 ? "never" : t.ToString())));
        foreach (var a in C.Approaches)
        {
            var skills = thresholds.Select(t => Skill.Expert(a.Id) with { RestAtPct = t }).ToList();
            var model = skills.Select(s => BalanceModel.Run(C, s).Seconds).ToList();
            var races = skills.Select(s => Seconds(Play(s, 1))).ToList();
            output.WriteLine($"{a.Key,-9}" + string.Join("  ", model.Zip(races, (m, r) => $"{Clock(m)}/{Clock(r)}")));
            foreach (var times in new[] { model, races })
            {
                Assert.InRange(thresholds[times.IndexOf(times.Min())], 30, 50);
                // A team hardly gets tired, one person does.
                Assert.True(times[^1] > times.Min() * (a.IsSolo ? 1.08 : 1.02), $"{a.Key}: never resting costs too little");
            }
        }
    }

    /// <summary>
    /// Each league is a challenge for its player with every strategy. The first two are for the first races: the
    /// first is won by listening to the adviser, and lost by who does not care; the second takes a few tries.
    /// </summary>
    [Fact]
    public void EachLeagueIsHarderThanTheLast()
    {
        output.WriteLine("first places, % by league");
        var wins = new Dictionary<(string, int), int[]>();
        foreach (var (level, _) in Levels)
            foreach (var a in C.Approaches)
            {
                var row = wins[(level, a.Id)] = C.Leagues.Select(l => Play(level, a.Id, l.Id).Count(r => r.State.Race.Place == 1) * 100 / Races).ToArray();
                output.WriteLine($"| {level} | {a.Key} | {string.Join(" | ", row)} |");
            }
        foreach (var a in C.Approaches)
        {
            Assert.True(Play("listener", a.Id).Count(r => r.State.Race.Place == 4) <= Races / 10, $"{a.Key}: last by listening");
            var places = Enumerable.Range(1, 4).Select(p => Play("listener", a.Id, 2).Count(r => r.State.Race.Place == p) * 100 / Races).ToArray();
            output.WriteLine($"listener, league 2, {a.Key}: places {string.Join(" / ", places)} %");
            Assert.True(places[3] <= 20, $"{a.Key}: sent back to the first league too often");
        }
        foreach (var a in C.Approaches)
        {
            Assert.InRange(wins[("first-timer", a.Id)][0], 2, 55);
            Assert.InRange(wins[("listener", a.Id)][0], 70, 98);
            Assert.InRange(wins[("newcomer", a.Id)][0], 90, 100);
            Assert.InRange(wins[("listener", a.Id)][1], 20, 65);
            Assert.InRange(wins[("newcomer", a.Id)][1], 90, 100);
            Assert.InRange(wins[("average", a.Id)][2], 0, 10);
            Assert.InRange(wins[("good", a.Id)][2], 5, 60);
            Assert.InRange(wins[("good", a.Id)][3], 0, 5);
            Assert.InRange(wins[("expert", a.Id)][3], 1, 50);
        }
    }

    // ── Rules ───────────────────────────────────────────────────────

    [Fact]
    public void AStrategyChangesTheStart()
    {
        Assert.Equal(ActionResult.NotPossible, Restart(0));
        Assert.Equal(ActionResult.NotPossible, Restart(C.Approaches.Count + 1));
        foreach (var a in C.Approaches)
        {
            var s = Studio.New(1, a.Id).State;
            Assert.Equal(a.StartAgentIds.Length, StudioRules.UnlockedDesks(s));
            Assert.Equal(a.StartCash ?? C.Balance.StartCash, s.Cash);
            Assert.All(s.Desks.Take(a.StartAgentIds.Length), d => Assert.Equal(a.StartModelId, d.ModelId));
        }

        static ActionResult Restart(int approachId)
        {
            var s = Studio.New(1);
            s.Run(x => x.GiveUpRace());
            return s.Run(x => x.StartRace(approachId));
        }
    }

    [Fact]
    public void WorkTiresAndABreakHelps()
    {
        var s = Studio.New(1);
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.TakeBreak(0)));
        s.Run(x => x.StartTicket(0, 1));
        s.Now += 60;
        Assert.False(s.Run(x => x.CollectTicket(0)).BurntOut);
        s.Run(x => x.ResolveHallucination(0, HallucinationFix.Rewrite));
        Assert.True(s.State.Desks[0].Fatigue > 0);

        Assert.Equal(ActionResult.Ok, s.Run(x => x.TakeBreak(0)));
        Assert.Equal((0, false), (s.State.Desks[0].Fatigue, s.State.Desks[0].BurntOut));
        Assert.Equal(ActionResult.NotReady, s.Run(x => x.StartTicket(0, 1)));
        s.Now += C.Balance.BreakSec;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.StartTicket(0, 1)));
    }

    [Fact]
    public void AnExhaustedDeskBurnsOut()
    {
        var s = Studio.New(1);
        s.Run(x => x.StartTicket(0, 1));
        s.State.Desks[0].Fatigue = 100;
        s.Now += 60;
        Assert.True(s.Run(x => x.CollectTicket(0)).BurntOut);
        s.Run(x => x.ResolveHallucination(0, HallucinationFix.Rewrite));
        Assert.Equal((0, true), (s.State.Desks[0].Fatigue, s.State.Desks[0].BurntOut));
        Assert.Equal(ActionResult.NotReady, s.Run(x => x.StartTicket(0, 1)));
        s.Now += C.Balance.BurnoutSec;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.StartTicket(0, 1)));
        Assert.Contains(s.State.Race.Log, e => e.Kind == LogKind.Burnout);
    }
}
