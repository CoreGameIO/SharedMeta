using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Tests;

/// <summary>
/// The race as a formula instead of a simulation: expected values, no dice. Between two purchases a studio
/// earns features, cash and tokens at constant rates, so the time to the next purchase is a division, and
/// the race is the sum of such steps.
/// <para>
/// Answers in microseconds what thousands of simulated races answer in seconds, and tells why: which of
/// the rates holds a strategy back.
/// </para>
/// </summary>
public sealed class BalanceModel
{
    /// <summary>All per second.</summary>
    public readonly record struct Rates(double Features, double Cash, double Tokens, double Regenerated, double Duty);

    public sealed record Forecast(double Seconds, double TokensSpent, double AtRest, double TokenBound);

    private const double Never = 3600;

    private readonly TycoonConfig _c;
    private readonly Skill _skill;
    private readonly StudioState _s = new();
    private double _cash, _stock, _features, _seconds, _spent, _rest, _bound;
    private int _milestones, _step;

    private BalanceModel(TycoonConfig config, Skill skill)
    {
        _c = config;
        _skill = skill;
        var approach = config.Approach(skill.ApproachId)!;
        _s.Race.ApproachId = skill.ApproachId;
        _cash = approach.StartCash ?? config.Balance.StartCash;
        _stock = approach.StartTokens ?? config.Balance.StartTokens;
        for (var i = 0; i < config.Balance.DeskUnlockCosts.Length; i++) _s.Desks.Add(new DeskState());
        for (var i = 0; i < approach.StartAgentIds.Length; i++)
            _s.Desks[i] = new DeskState { Status = DeskStatus.Idle, AgentId = approach.StartAgentIds[i], AgentLevel = 1, ModelId = approach.StartModelId };
        foreach (var mcp in config.Mcps) _s.Mcps.Add(new McpState { Level = mcp.StartLevel });
        _s.UnlockedModels = Enumerable.Range(1, approach.StartModelId).ToList();
    }

    public static Forecast Run(TycoonConfig config, Skill skill) => new BalanceModel(config, skill).Run();

    private Forecast Run()
    {
        var release = _c.Release;
        while (_seconds < Never)
        {
            _s.Features = (int)_features;
            ClaimGoals();
            var next = NextPurchase();
            if (next is { } affordable && _cash >= affordable.Cost)
            {
                _cash -= affordable.Cost;
                affordable.Apply();
                continue;
            }
            if (_features >= release.FeaturesReq && next == null) break;

            var rates = RatesOf(_s, _c, _skill);
            // With no stock left the desks wait for tokens: everything runs at the speed they regenerate.
            var bound = _stock < 1 && rates.Tokens > rates.Regenerated;
            var use = bound ? rates.Regenerated / rates.Tokens : 1;
            var (features, cash) = (rates.Features * use, rates.Cash * use);
            var drain = bound ? 0 : rates.Tokens - rates.Regenerated;

            // To the first thing that changes the rates.
            var step = 30.0;
            if (next is { } wanted && cash > 0) step = Math.Min(step, (wanted.Cost - _cash) / cash);
            foreach (var at in Thresholds())
                if (at > _features && features > 0) step = Math.Min(step, (at - _features) / features);
            if (drain > 0 && _stock >= 1) step = Math.Min(step, _stock / drain);
            step = Math.Max(step, 0.05);

            _seconds += step;
            _features += features * step;
            _cash += cash * step;
            _stock = Math.Clamp(_stock - drain * step, 0, StudioRules.TokenCap(_s, _c));
            _spent += rates.Tokens * use * step;
            _rest += (1 - rates.Duty) * step;
            if (bound) _bound += step;
            while (_milestones < _c.Milestones.Count && _features >= _c.Milestones[_milestones].Features)
                _cash += _c.Milestones[_milestones++].LaterCash;
        }
        return new Forecast(_seconds, _spent, _rest / _seconds, _bound / _seconds);
    }

    private IEnumerable<double> Thresholds()
        => _c.Tickets.Select(t => (double)t.UnlockFeatures).Concat(_c.Milestones.Select(m => (double)m.Features))
            .Append(_c.Release.FeaturesReq).Concat(StudioRules.Goal(_s, _c) is { } goal ? [goal.FeaturesReq] : []);

    private void ClaimGoals()
    {
        // Compacting and paying debts happen all the time, so those demands count as met.
        (_s.TotalCompacts, _s.TotalDebtFixes) = (99, 99);
        while (StudioRules.Goal(_s, _c) is { IsEndGoal: false } goal && StudioRules.IsObjectiveMet(_s, goal))
        {
            _s.ObjectivesClaimed++;
            _cash += goal.RewardCash;
            _stock += goal.RewardTokens;
        }
    }

    /// <summary>The next step of the plan, then what the goals ask for.</summary>
    private (int Cost, Action Apply)? NextPurchase()
    {
        for (; _step < _skill.Plan!.Length; _step++)
            if (Purchase(_skill.Plan[_step]) is { } planned) return planned;
        if (StudioRules.Goal(_s, _c) is not { } goal) return null;
        if (goal.MinUnlockedModelId > _s.UnlockedModels.Max()) return Purchase($"model:{goal.MinUnlockedModelId}");
        foreach (var (id, level) in new[] { (goal.ReqMcpId, goal.ReqMcpLevel), (goal.ReqMcpId2, goal.ReqMcpLevel2) })
            if (id > 0 && _s.Mcps[id - 1].Level < level) return Purchase($"mcp:{id}:{level}");
        if (StudioRules.UnlockedDesks(_s) < goal.UnlockedDesksReq) return Purchase($"desk:{StudioRules.UnlockedDesks(_s) + 1}");
        if (_s.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, AgentId: 0 }) is var empty and >= 0) return Purchase($"hire:{empty + 1}:1");
        return null;
    }

    /// <summary>Null when the studio has it already.</summary>
    private (int Cost, Action Apply)? Purchase(string item)
    {
        var parts = item.Split(':');
        int first = int.Parse(parts[1]), second = parts.Length > 2 ? int.Parse(parts[2]) : 0;
        var desk = first <= _s.Desks.Count ? _s.Desks[first - 1] : null;
        switch (parts[0])
        {
            case "model" when !_s.UnlockedModels.Contains(first):
                return (StudioRules.ModelCost(_s, _c, _c.Model(first)!), () =>
                {
                    _s.UnlockedModels.Add(first);
                    foreach (var d in _s.Desks) d.ModelId = Math.Max(d.ModelId, first);
                });
            case "mcp" when _s.Mcps[first - 1].Level < second:
                return (StudioRules.McpUpgradeCost(_s, _c, first)!.Value, () => _s.Mcps[first - 1].Level++);
            case "desk" when desk!.Status == DeskStatus.Locked:
                return (StudioRules.DeskCost(_s, _c, first - 1) ?? int.MaxValue, () =>
                {
                    (desk.Status, desk.ModelId) = (DeskStatus.Idle, _s.UnlockedModels.Max());
                    if (_c.Approach(_skill.ApproachId)!.DeskAgentId is var agent and > 0) (desk.AgentId, desk.AgentLevel) = (agent, 1);
                });
            case "hire" when desk!.AgentId != second:
                return (StudioRules.HireCost(_s, _c, _c.Agent(second)!), () => (desk.AgentId, desk.AgentLevel) = (second, 1));
            case "agentUp" when desk!.AgentLevel < second:
                return (StudioRules.AgentUpgradeCost(_s, _c, desk)!.Value, () => desk.AgentLevel++);
            default:
                return null;
        }
    }

    /// <summary>What the studio does per second as it is now, if tokens are not short.</summary>
    public static Rates RatesOf(StudioState s, TycoonConfig c, Skill skill)
    {
        var b = c.Balance;
        double features = 0, cash = 0, tokens = 0, debt = 0, merges = 0, duty = 0;
        var click = (1 + skill.SlowestClickSec) / 2.0;
        var working = s.Desks.Where(d => d.AgentId > 0).ToList();
        var load = 0.0;
        // One person at several computers walks to each ticket and gives the flow to one of them at a time.
        var approach = StudioRules.Approach(s, c);
        var running = approach.IsSolo && working.Count > 1;
        var walk = running ? approach.WalkSec : 0;
        // Twice: how long a desk waits for its player depends on how busy all of them keep the player.
        for (var pass = 0; pass < 2; pass++)
        {
            var wait = pass == 0 ? 1 : 1 / Math.Max(0.2, 1 - load * (working.Count - 1) / Math.Max(1, working.Count));
            (features, cash, tokens, debt, merges, duty, load) = (0, 0, 0, 0, 0, 0, 0);
            foreach (var desk in working)
            {
                if (Best(desk) is not { } t) continue;
                var rest = RestOf(s, c, desk.AgentId, t.Seconds, skill.RestAtPct);
                var clicks = 2 + t.Risk + t.CompactShare + 1 / rest.Tickets;
                var visit = clicks * click + walk;
                var resting = running ? RestOfAll(rest.Seconds, t.Seconds, working.Count) / rest.Tickets : rest.Seconds / rest.Tickets;
                var cycle = t.Seconds + visit * wait + resting;
                features += t.Features / cycle;
                cash += t.Cash / cycle;
                tokens += t.Tokens / cycle;
                debt += t.Debt / cycle;
                merges += 1 / cycle;
                duty += (1 - resting / cycle) / working.Count;
                load += visit / cycle;
            }
        }
        // Debt is paid off as fast as it comes; the price is the one at the threshold of the first tier.
        cash -= Math.Max(0, debt) / b.FixDebtReduction * (b.FixDebtBaseCashCost + b.DebtTiers[1].From);
        if (merges > 0 && s.Features >= b.EventMinFeatures)
        {
            var every = b.EventCooldownSec + 100.0 / b.EventTriggerChancePct / merges;
            cash += c.Events.Sum(e => e.Weight * (e.ChoiceA.CashDelta - e.ChoiceA.CostCash + e.ChoiceB.CashDelta) / 200.0) / every;
        }
        return new Rates(features, cash, tokens, StudioRules.TokensPerMin(s, c) / 60.0, duty);

        // The ticket the player takes, averaged over the context between two compacts.
        (double Seconds, double Risk, double Tokens, double Features, double Cash, double Debt, double CompactShare)? Best(DeskState desk)
        {
            (double, double, double, double, double, double, double)? best = null;
            var bestScore = 0.0;
            foreach (var ticket in c.Tickets)
            {
                if (!StudioRules.IsTicketUnlocked(s, ticket)) continue;
                var gain = StudioRules.ContextGain(s, c, desk, ticket);
                var tickets = (skill.CompactAtPct + gain - 1) / gain;
                double seconds = 0, risk = 0;
                TicketQuote quote = default;
                // The hero runs off as soon as another computer waits, so the flow covers about a quarter of the work at
                // one of them; a sloppy player keeps even less of it.
                var flow = !running ? 1 : desk == working[0] ? (1 - skill.SloppyPct / 100.0) / 4 : 0;
                for (var i = 0; i < tickets; i++)
                {
                    desk.ContextPct = i * gain;
                    quote = StudioRules.Quote(s, c, desk, ticket, 0);
                    var left = StudioRules.Quote(s, c, desk, ticket, 0, left: true);
                    seconds += (quote.DurationSec * flow + left.DurationSec * (1 - flow)) / tickets;
                    risk += (quote.RiskPct * flow + left.RiskPct * (1 - flow)) / 100.0 / tickets;
                }
                desk.ContextPct = 0;
                // What the player sees when choosing is the risk in flow.
                if (risk * 100 - approach.FlowRiskCut * (1 - flow) > skill.MaxRiskPct) continue;
                var score = Skill.Worth(ticket, quote.Pay, risk, seconds, quote.TokenCost, StudioRules.TokensPerMin(s, c) / 60.0 / working.Count);
                if (score <= bestScore) continue;
                bestScore = score;
                var yolo = skill.YoloPct / 100.0;
                var compact = b.CompactBaseTokenCost + (double)skill.CompactAtPct / b.CompactCtxDivisor;
                best = (seconds, risk, quote.TokenCost + compact / tickets,
                    ticket.FeaturesValue * (1 - risk + risk * yolo),
                    quote.Pay * (1 - risk + risk * yolo) + risk * (1 - yolo) * (StudioRules.RewritePay(c, ticket) - StudioRules.RewriteCost(c, ticket)),
                    StudioRules.DebtDelta(s, c, desk, ticket) * (1 - risk) + risk * yolo * StudioRules.YoloDebt(c, ticket),
                    1.0 / tickets);
            }
            return best;
        }
    }

    // While the hero rests, the computers finish their tickets: only one of them stands still all the time.
    // The result counts for every computer, as its share of the rest is the same for each ticket of the hero.
    private static double RestOfAll(double restSec, double ticketSec, int computers)
        => restSec + (computers - 1) * (ticketSec >= restSec ? restSec * restSec / 2 / ticketSec : restSec - ticketSec / 2);

    /// <summary>
    /// A desk works until its break or a burnout, rests, and starts again fresh. By the renewal theorem only
    /// the expected number of tickets and the expected rest of one such round matter.
    /// </summary>
    public static (double Tickets, double Seconds) RestOf(StudioState s, TycoonConfig c, int agentId, double ticketSec, int restAtPct)
    {
        var gain = Math.Max(1, StudioRules.FatigueGain(s, c, new DeskState { AgentId = agentId, DurationSec = (int)Math.Round(ticketSec) }));
        double alive = 1, tickets = 0, rest = 0;
        for (var fatigue = gain; ; fatigue = Math.Min(100, fatigue + gain))
        {
            tickets += alive;
            var burnout = alive * StudioRules.BurnoutPct(c, fatigue) / 100.0;
            rest += burnout * c.Balance.BurnoutSec;
            alive -= burnout;
            if (alive < 0.001) return (tickets, rest);
            if (fatigue >= restAtPct) return (tickets, rest + alive * c.Balance.BreakSec);
        }
    }
}
