using VibeCodeTycoon.Shared;
using Xunit;

namespace VibeCodeTycoon.Tests;

/// <summary>One person who runs from one computer to another, and what helps a new player.</summary>
public class SoloTests
{
    private const int Solo = 1, Balanced = 3;

    private static TycoonConfig C => TycoonConfig.Bundled;
    private static ApproachDef A => C.Approach(Solo)!;

    private static Studio TwoComputers()
    {
        var s = Studio.New(1, Solo);
        s.State.Cash = 100_000;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.UnlockDesk(1)));
        return s;
    }

    [Fact]
    public void NobodyIsHired()
    {
        var s = TwoComputers();
        // A new place has its computer, ready to work with the best model there is.
        Assert.Equal((A.DeskAgentId, 1, A.StartModelId), (s.State.Desks[1].AgentId, s.State.Desks[1].AgentLevel, s.State.Desks[1].ModelId));
        for (var agent = 1; agent <= 4; agent++) Assert.Equal(ActionResult.NotPossible, s.Run(x => x.HireAgent(0, agent)));
        Assert.Equal(ActionResult.Ok, s.Run(x => x.HireAgent(0, 6)));
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.UnlockDesk(A.MaxDesks)));
        for (s.State.ObjectivesClaimed = 0; StudioRules.Goal(s.State, C) is { } goal; s.State.ObjectivesClaimed++)
        {
            Assert.True(goal.UnlockedDesksReq <= A.MaxDesks, goal.Key);
            Assert.All(goal.ReqAnyAgentIds, id => Assert.Contains(id, A.AgentIds));
        }
        Assert.Equal(ActionResult.NotPossible, Studio.New(1, Balanced).Run(x => x.HireAgent(0, 6)));
    }

    [Fact]
    public void EverythingNeedsTheHeroAtTheComputer()
    {
        var s = TwoComputers();
        s.State.Desks[1].ContextPct = 50;
        Func<StudioService, ActionResult>[] actions =
            [x => x.HireAgent(1, 7), x => x.UpgradeAgent(1), x => x.EquipModel(1, 1), x => x.CompactContext(1), x => x.StartTicket(1, 1)];
        Assert.All(actions, a => Assert.Equal(ActionResult.NotReady, s.Run(a)));

        Assert.Equal(ActionResult.Ok, s.Run(x => x.GoTo(1)));
        Assert.All(actions, a => Assert.Equal(ActionResult.NotReady, s.Run(a)));
        Assert.Equal(ActionResult.NotReady, s.Run(x => x.GoTo(0)));
        s.Now += A.WalkSec;
        Assert.All(actions, a => Assert.Equal(ActionResult.Ok, s.Run(a)));

        s.Now += 60;
        s.Run(x => x.GoTo(0));
        s.Now += A.WalkSec;
        Assert.Equal(ActionResult.NotReady, s.Run(x => x.CollectTicket(1).Result));
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.GoTo(2))); // no place there yet
        Assert.Equal(ActionResult.NotPossible, Studio.New(1, Balanced).Run(x => x.GoTo(1)));
    }

    [Fact]
    public void LeavingBreaksTheFlowForGood()
    {
        var s = TwoComputers();
        var d = s.State.Desks[0];
        d.ContextPct = 60; // enough risk for the flow to cut
        var (flow, left) = (StudioRules.Quote(s.State, C, d, C.Ticket(1)!, s.Now), StudioRules.Quote(s.State, C, d, C.Ticket(1)!, s.Now, left: true));
        Assert.Equal(flow.RiskPct + A.FlowRiskCut, left.RiskPct);
        s.Run(x => x.StartTicket(0, 1));
        var (risk, seconds) = (d.RiskPct, d.DurationSec);
        Assert.Equal((flow.RiskPct, flow.DurationSec), (risk, seconds));
        s.Now += 4;
        // What is done stays done: only the rest slows down.
        var slower = seconds + (seconds - 4) * A.FlowSpeedPct / 100;
        for (var i = 0; i < 2; i++)
        {
            s.Run(x => x.GoTo(1));
            s.Now += A.WalkSec;
            Assert.Equal((risk + A.FlowRiskCut, slower, true), (d.RiskPct, d.DurationSec, d.Unwatched));
            s.Run(x => x.GoTo(0));
            s.Now += A.WalkSec;
        }
        s.Now += 60;
        s.Run(x => x.CollectTicket(0));
        s.Run(x => x.ResolveHallucination(0, HallucinationFix.Rewrite));

        // A finished one can wait.
        s.Run(x => x.StartTicket(0, 1));
        s.Now += 60;
        s.Run(x => x.GoTo(1));
        Assert.False(d.Unwatched);
    }

    [Fact]
    public void ABreakBreaksTheFlowToo()
    {
        var s = TwoComputers();
        s.Run(x => x.StartTicket(0, 1));
        s.State.Hero.Fatigue = 40;
        s.Run(x => x.TakeBreak(0));
        Assert.True(s.State.Desks[0].Unwatched);

        // Desks have no flow to lose.
        var team = Studio.New(1, 2);
        team.Run(x => x.StartTicket(0, 1));
        Assert.Equal((0, 0), StudioRules.CostOfLeaving(team.State, C, team.State.Desks[0], team.Now));
    }

    [Fact]
    public void TheAdviserKnowsWhenToStay()
    {
        var s = TwoComputers();
        s.State.Cash = 0;
        s.Run(x => x.StartTicket(0, 1));
        Assert.Equal((AdviceKind.Run, 1), Kind()); // the other one would stand still for the whole ticket
        s.Now += s.State.Desks[0].DurationSec - 2;
        Assert.Equal((AdviceKind.StayInFlow, 0), Kind());
        s.Now += 2;
        Assert.NotEqual(AdviceKind.StayInFlow, Kind().Item1);

        // A rest is short, so it does not change what is worth buying.
        s.State.Hero.RestUntil = s.Now + 50;
        Assert.Equal(0, StudioRules.Pace(s.State, C, s.Now));
        Assert.True(Adviser.Pace(s.State, C, s.Now) > 0);

        (AdviceKind, int) Kind() { var a = Adviser.Next(s.State, C, s.Now); return (a.Kind, a.Desk); }
    }

    [Fact]
    public void ComputersWorkWhileTheHeroRests()
    {
        var s = TwoComputers();
        s.Run(x => x.StartTicket(0, 1));
        s.State.Hero.Fatigue = 40;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.TakeBreak(0)));
        Assert.Equal((0, ActionResult.NotReady), (s.State.Hero.Fatigue, s.Run(x => x.GoTo(1))));
        s.Now += C.Balance.BreakSec;
        var left = StudioRules.RemainingSec(s.State.Desks[0], s.Now);
        Assert.True(left < s.State.Desks[0].DurationSec);

        // Every computer tires the same person, and a burnout stops everything done by hand.
        s.State.Hero.Fatigue = 100;
        s.Now += left;
        Assert.True(s.Run(x => x.CollectTicket(0)).BurntOut);
        Assert.Equal(ActionResult.NotReady, s.Run(x => x.StartTicket(0, 1)));
        Assert.All(s.State.Desks, d => Assert.Equal(0, d.Fatigue));
    }

    // ── A new player ────────────────────────────────────────────────

    [Fact]
    public void GoalsPayByThemselvesButTheReleaseWaits()
    {
        var s = Studio.New(1);
        s.State.Cash = 1_000;
        s.State.Features = 1;
        s.Run(x => x.UnlockModel(2));
        Assert.Equal(2, s.State.ObjectivesClaimed);
        Assert.Equal(1_000 - 100 + C.Objective(1)!.RewardCash + C.Objective(2)!.RewardCash, s.State.Cash);

        s.State.Features = C.Release.FeaturesReq;
        s.State.ObjectivesClaimed = C.Release.Id - 1;
        s.State.Cash = 100_000;
        while (s.State.Mcps[C.Release.ReqMcpId - 1].Level < C.Release.ReqMcpLevel) s.Run(x => x.UpgradeMcp(C.Release.ReqMcpId));
        Assert.Equal(0, s.State.ReleasedAt);
        Assert.Equal(ActionResult.Ok, s.Run(x => x.ClaimObjective(C.Release.Id)));
    }

    [Fact]
    public void ANewModelMovesInAndAnAgentIsTrainedAtWork()
    {
        var s = Studio.New(1);
        s.State.Cash = 10_000;
        s.Run(x => x.UnlockDesk(1));
        s.Run(x => x.EquipModel(1, 1));
        s.Run(x => x.StartTicket(0, 1));
        s.Run(x => x.UnlockModel(4));
        Assert.Equal((4, 4), (s.State.Desks[0].ModelId, s.State.Desks[1].ModelId));
        // An older one bought later changes nothing.
        s.Run(x => x.UnlockModel(2));
        Assert.Equal(4, s.State.Desks[0].ModelId);
        Assert.Equal(ActionResult.Ok, s.Run(x => x.UpgradeAgent(0)));
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.HireAgent(0, 2)));
    }

    [Fact]
    public void TheAdviserLeavesTheStudioAloneAndSaysWhatWorks()
    {
        foreach (var a in C.Approaches)
        {
            var racer = new Racer(C, 5, 1, Skill.Listener(a.Id));
            var kinds = new HashSet<AdviceKind>();
            racer.Play(r =>
            {
                var before = MemoryPack.MemoryPackSerializer.Serialize(r.State);
                var advice = Adviser.Next(r.State, C, r.Now);
                Assert.Equal(before, MemoryPack.MemoryPackSerializer.Serialize(r.State));
                kinds.Add(advice.Kind);
                if (advice.Kind == AdviceKind.Buy) Assert.True(advice.Offer.Cost <= r.State.Cash);
            });
            Assert.Contains(AdviceKind.Buy, kinds);
            Assert.Contains(AdviceKind.SaveFor, kinds);
        }
    }
}
