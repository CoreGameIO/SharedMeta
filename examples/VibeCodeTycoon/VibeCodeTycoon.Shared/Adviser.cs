namespace VibeCodeTycoon.Shared;

public enum AdviceKind
{
    AllGood,
    /// <summary>The offer is worth its money now.</summary>
    Buy,
    /// <summary>The best offer costs more than there is.</summary>
    SaveFor,
    /// <summary>Whoever works at the desk is about to burn out.</summary>
    Rest,
    Compact,
    FixDebt,
    /// <summary>The desk has nothing to do.</summary>
    Idle,
    /// <summary>A computer waits for the hero, who is at another one.</summary>
    Run,
    /// <summary>One waits, but the ticket in flow is worth staying for.</summary>
    StayInFlow,
}

/// <summary>Something on sale. <see cref="Kind"/> and the arguments are those of its entry in the race log.</summary>
/// <param name="Pace">The speed of the studio with it.</param>
/// <param name="GoalWorth">What it is worth, as speed, only because the next goal asks for it.</param>
public readonly record struct Offer(LogKind Kind, int Arg, int Arg2, int Cost, int Pace, int GoalWorth);

/// <param name="Desk">Which one it is about, unless it is about an offer or the debt.</param>
public readonly record struct Advice(AdviceKind Kind, int Desk = 0, Offer Offer = default);

/// <summary>
/// What a studio should do next. It knows no more than the player could find out: the offers are tried
/// on a copy of the studio with <see cref="Pace"/>.
/// </summary>
public static class Adviser
{
    // In hundredths of a feature per minute: enough to go for a goal when nothing else is much better.
    private const int GoalWorth = 60;
    // With most of the features done speed pays off no more, but the release still needs its server.
    private const int ReleaseWorth = 100_000;

    // Each ticket has to be chosen, started and merged by somebody.
    private const int HandlingSec = 5;

    /// <summary>
    /// The speed the purchases are compared by: that of a person with these tokens, not of the ideal studio of
    /// <see cref="StudioRules.Pace(StudioState, TycoonConfig, long)"/>. A rest ends soon, so it does not count.
    /// </summary>
    public static int Pace(StudioState studio, TycoonConfig c, long now) => PaceOf(Copy(studio), c, now, HasTokensToSpare(studio, c, now));

    private static int PaceOf(StudioState awake, TycoonConfig c, long now, bool tokensToSpare) => StudioRules.Pace(awake, c, now, HandlingSec, tokensToSpare);

    private static bool HasTokensToSpare(StudioState s, TycoonConfig c, long now) => StudioRules.TokensAt(s, c, now).Tokens * 2 >= StudioRules.TokenCap(s, c);

    public static Advice Next(StudioState s, TycoonConfig c, long now)
    {
        var b = c.Balance;
        for (var i = 0; i < s.Desks.Count; i++)
        {
            var desk = s.Desks[i];
            if (desk.AgentId == 0) continue;
            var worker = StudioRules.Worker(s, c, desk);
            // In solo the one break is taken wherever the hero is.
            if (ReferenceEquals(worker, s.Hero) && s.Hero.Desk != i) continue;
            var free = desk.Status == DeskStatus.Idle || (ReferenceEquals(worker, s.Hero) && !StudioRules.IsInFlow(desk, now));
            if (free && worker.Fatigue >= b.BurnoutFrom && !StudioRules.IsResting(worker, now)) return new Advice(AdviceKind.Rest, i);
        }

        var offer = Best(Offers(s, c, now), Pace(s, c, now));
        if (offer is { } good && s.Cash >= good.Cost) return new Advice(AdviceKind.Buy, Offer: good);

        int? stay = null;
        for (var i = 0; i < s.Desks.Count; i++)
        {
            var desk = s.Desks[i];
            if (desk.AgentId == 0 || StudioRules.IsResting(StudioRules.Worker(s, c, desk), now)) continue;
            if (desk.Status == DeskStatus.Working && !StudioRules.IsReady(desk, now)) continue;
            if (StudioRules.Approach(s, c).IsSolo && s.Hero.Desk != i && !StudioRules.IsLeavingWorthIt(s, c, now))
            {
                stay = s.Hero.Desk;
                continue;
            }
            if (desk.Status == DeskStatus.Idle && desk.ContextPct >= b.CtxTiers[2].From) return new Advice(AdviceKind.Compact, i);
            if (StudioRules.Approach(s, c).IsSolo && s.Hero.Desk != i) return new Advice(AdviceKind.Run, i);
            if (desk.Status == DeskStatus.Idle) return new Advice(AdviceKind.Idle, i);
        }
        if (stay is { } here) return new Advice(AdviceKind.StayInFlow, here);
        if (StudioRules.TierIndex(b.DebtTiers, s.TechDebt) > 0 && s.Cash >= StudioRules.FixDebtCost(s, c)) return new Advice(AdviceKind.FixDebt);
        return offer is { } later ? new Advice(AdviceKind.SaveFor, Offer: later) : new Advice(AdviceKind.AllGood);
    }

    /// <summary>The one that gives the most for its price, null when nothing helps.</summary>
    public static Offer? Best(List<Offer> offers, int pace)
    {
        Offer? best = null;
        long bestWorth = 0;
        foreach (var offer in offers)
        {
            var worth = ((offer.Pace - pace) + offer.GoalWorth) * 10_000L / Math.Max(1, offer.Cost);
            if (worth > bestWorth) (best, bestWorth) = (offer, worth);
        }
        return best;
    }

    /// <summary>Everything the studio could get, whether it has the money or not.</summary>
    public static List<Offer> Offers(StudioState studio, TycoonConfig c, long now)
    {
        var s = Copy(studio);
        var approach = StudioRules.Approach(s, c);
        var goal = StudioRules.Goal(s, c);
        var goalWorth = goal is { IsEndGoal: true } && s.Features >= goal.FeaturesReq * 3 / 4 ? ReleaseWorth : GoalWorth;
        var toSpare = HasTokensToSpare(studio, c, now);
        var offers = new List<Offer>();
        void Add(LogKind kind, int arg, int arg2, int cost, bool forGoal) => offers.Add(new Offer(kind, arg, arg2, cost, PaceOf(s, c, now, toSpare), forGoal ? goalWorth : 0));

        foreach (var mcp in c.Mcps)
        {
            if (StudioRules.McpUpgradeCost(s, c, mcp.Id) is not { } cost) continue;
            var state = s.Mcps[mcp.Id - 1];
            var forGoal = goal != null && ((goal.ReqMcpId == mcp.Id && state.Level < goal.ReqMcpLevel) || (goal.ReqMcpId2 == mcp.Id && state.Level < goal.ReqMcpLevel2));
            state.Level++;
            Add(LogKind.Mcp, mcp.Id, state.Level, cost, forGoal);
            state.Level--;
        }

        var newest = s.UnlockedModels.Max();
        foreach (var model in c.Models)
        {
            if (model.Id <= newest) continue;
            var before = s.Desks.Select(d => d.ModelId).ToArray();
            foreach (var d in s.Desks) d.ModelId = model.Id;
            Add(LogKind.Model, -1, model.Id, StudioRules.ModelCost(s, c, model), goal is { MinUnlockedModelId: var wanted and > 0 } && wanted > newest && model.Id == wanted);
            for (var i = 0; i < before.Length; i++) s.Desks[i].ModelId = before[i];
        }

        var locked = s.Desks.FindIndex(d => d.Status == DeskStatus.Locked);
        for (var i = 0; i < s.Desks.Count; i++)
        {
            var desk = s.Desks[i];
            if (desk.Status == DeskStatus.Locked)
            {
                if (i != locked || StudioRules.DeskCost(s, c, i) is not { } cost) continue;
                var agentId = approach.DeskAgentId > 0 ? approach.DeskAgentId : approach.AgentIds[0];
                (desk.Status, desk.AgentId, desk.AgentLevel, desk.ModelId) = (DeskStatus.Idle, agentId, 1, newest);
                Add(LogKind.Desk, i, 0, cost + (approach.DeskAgentId > 0 ? 0 : StudioRules.HireCost(s, c, c.Agent(agentId)!)), goal?.UnlockedDesksReq > i);
                (desk.Status, desk.AgentId, desk.AgentLevel, desk.ModelId) = (DeskStatus.Locked, 0, 0, 0);
                continue;
            }

            var (hired, level, modelId) = (desk.AgentId, desk.AgentLevel, desk.ModelId);
            foreach (var id in approach.AgentIds)
            {
                if (id == hired) continue;
                (desk.AgentId, desk.AgentLevel) = (id, 1);
                Add(LogKind.Hire, i, id, StudioRules.HireCost(s, c, c.Agent(id)!),
                    hired == 0 || (goal is { ReqAnyAgentIds.Length: > 0 } && goal.ReqAnyAgentIds.Contains(id) && !studio.Desks.Any(d => goal.ReqAnyAgentIds.Contains(d.AgentId))));
            }
            (desk.AgentId, desk.AgentLevel) = (hired, level);
            if (hired == 0) continue;
            if (StudioRules.AgentUpgradeCost(s, c, desk) is { } training)
            {
                desk.AgentLevel++;
                Add(LogKind.AgentUp, i, desk.AgentLevel, training, false);
                desk.AgentLevel--;
            }
            if (modelId == newest) continue;
            desk.ModelId = newest;
            Add(LogKind.Model, i, newest, 0, false);
            desk.ModelId = modelId;
        }
        return offers;
    }

    // What the speed and the prices depend on, with everybody awake.
    private static StudioState Copy(StudioState s) => new()
    {
        Cash = s.Cash,
        TechDebt = s.TechDebt,
        Features = s.Features,
        SkillBuffUntil = s.SkillBuffUntil,
        ObjectivesClaimed = s.ObjectivesClaimed,
        UnlockedModels = s.UnlockedModels,
        Hero = new HeroState { Desk = s.Hero.Desk },
        Race = s.Race,
        Mcps = s.Mcps.Select(m => new McpState { Level = m.Level, StalledUntil = m.StalledUntil }).ToList(),
        Desks = s.Desks.Select(d => new DeskState
        {
            Status = d.Status,
            AgentId = d.AgentId,
            AgentLevel = d.AgentLevel,
            ModelId = d.ModelId,
            ContextPct = d.ContextPct,
        }).ToList(),
    };
}
