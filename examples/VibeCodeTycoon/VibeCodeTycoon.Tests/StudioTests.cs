using VibeCodeTycoon.Shared;
using Xunit;
using Xunit.Abstractions;

namespace VibeCodeTycoon.Tests;

public class StudioTests(ITestOutputHelper output)
{
    private static TycoonConfig C => TycoonConfig.Bundled;

    [Fact]
    public void IdsRunFromOneWithoutGaps()
    {
        foreach (var list in new IEnumerable<Def>[] { C.Models, C.Agents, C.Mcps, C.Tickets, C.Boosts, C.Events, C.Helps, C.Objectives, C.Approaches, C.Rivals })
            Assert.Equal(Enumerable.Range(1, list.Count()), list.Select(d => d.Id));
        Assert.Equal(Enumerable.Range(1, C.Leagues.Count), C.Leagues.Select(l => l.Id));
        Assert.Equal(100, C.Events.Sum(e => e.Weight));
        Assert.Equal(100, C.BenchmarkPrizes.Sum(p => p.ChancePct));
    }

    /// <summary>Tokens regenerated while offline are there when the server runs the offline calls.</summary>
    [Fact]
    public void ActionsMadeBeforeAFriendsHelpStillWorkAfterIt()
    {
        var alice = Studio.New(3);
        alice.State.Tokens = 0;
        var server = alice.Copy();

        alice.Now += 300; // 10:05, offline
        Assert.Equal(ActionResult.Ok, alice.Do("start", x => x.StartTicket(0, 1)));
        alice.Now += 60; // 10:06
        Assert.Equal(ActionResult.Ok, alice.Do("collect", x => x.CollectTicket(0).Result));

        server.Now = alice.Now + 540; // 10:15, Bob helps
        foreach (var help in C.Helps) server.Help(help.Id);
        Replay(alice, server);
        Assert.Equal(alice.State.Features, server.State.Features);
        Assert.True(server.State.Cash >= alice.State.Cash);
    }

    [Theory]
    [InlineData(3)] // coffee changes tokens and time only
    [InlineData(0)] // no help
    public void HelpThatDoesNotTouchTheRiskChangesNoOutcome(int helpId)
    {
        for (var seed = 1; seed <= 300; seed++)
        {
            var (client, server) = PlayOffline(seed, helpId == 0 ? [] : [helpId]);
            foreach (var (name, here, there) in Replay(client, server))
                if (here == ActionResult.Ok)
                    Assert.True(there == here, $"seed {seed}: {name} was {here}, on the server {there}");
        }
    }

    /// <summary>
    /// Help that lowers the risk can turn a hallucination into a clean merge, so what follows differs a
    /// little. The server must cope with that, and the player must not come out much worse.
    /// </summary>
    [Fact]
    public void AnyHelpLeavesAWorkingStudio()
    {
        var reasons = new SortedDictionary<string, int>();
        int actions = 0, refused = 0, poorer = 0, muchPoorer = 0, lost = 0, total = 0;
        const int games = 600;
        for (var seed = 1; seed <= games; seed++)
        {
            var random = new Random(seed);
            var helps = Enumerable.Range(0, random.Next(1, 5)).Select(_ => random.Next(1, C.Helps.Count + 1)).ToArray();
            var (client, server) = PlayOffline(seed, helps);
            foreach (var (name, here, there) in Replay(client, server))
            {
                if (here != ActionResult.Ok) continue;
                actions++;
                if (there == ActionResult.Ok) continue;
                refused++;
                reasons[$"{name} {there}"] = reasons.GetValueOrDefault($"{name} {there}") + 1;
            }
            var fewer = client.State.Features - server.State.Features;
            if (fewer > 0) poorer++;
            if (fewer * 10 > client.State.Features) muchPoorer++;
            lost += fewer;
            total += client.State.Features;
        }
        output.WriteLine($"{actions} offline actions, {refused} refused after the help; {poorer} of {games} games with fewer features, {muchPoorer} with a tenth fewer, {lost} of {total} features lost");
        output.WriteLine(string.Join("; ", reasons));
        Assert.True(refused < actions / 20);
        Assert.True(poorer < games / 10);
        Assert.True(muchPoorer < games / 20);
        Assert.True(lost <= 0, "help must help on the whole");
    }

    private static (Studio Client, Studio Server) PlayOffline(int seed, int[] helps)
    {
        var random = new Random(seed);
        var client = Studio.New((uint)seed, 1 + seed % 4);
        for (var i = random.Next(400); i > 0; i--) { Bot.Play(client); client.Wall++; }

        var server = client.Copy();
        client.Journal.Clear();
        for (var i = 0; i < 200; i++)
        {
            Bot.PlayWildly(client, random);
            AssertSane(client.State);
            client.Wall += random.Next(4);
        }
        // The help comes while the client is away, so before all of its actions.
        foreach (var help in helps)
        {
            server.Wall += random.Next(200);
            server.Help(help);
        }
        return (client, server);
    }

    private static List<(string Name, ActionResult Here, ActionResult There)> Replay(Studio client, Studio server)
    {
        var results = new List<(string, ActionResult, ActionResult)>();
        foreach (var (at, name, action, result) in client.Journal)
        {
            server.Wall = at;
            results.Add((name, result, server.Run(action)));
            AssertSane(server.State);
        }
        return results;
    }

    private static void AssertSane(StudioState s)
    {
        Assert.True(s.Cash >= 0, "cash");
        Assert.InRange(s.Tokens, 0, StudioRules.TokenCap(s, C));
        Assert.InRange(s.TechDebt, 0, C.Balance.TechDebtMax);
        Assert.True(s.Karma >= 0, "karma");
        Assert.InRange(s.Hero.Desk, 0, s.Desks.Count - 1);
        Assert.InRange(s.Hero.Fatigue, 0, 100);
        Assert.All(s.Desks, d =>
        {
            Assert.InRange(d.ContextPct, 0, C.Balance.CtxMaxPct);
            Assert.True(d.DurationSec >= 0, "duration");
            Assert.InRange(d.RiskPct, 0, 100);
            Assert.InRange(d.Fatigue, 0, 100);
        });
    }
}
