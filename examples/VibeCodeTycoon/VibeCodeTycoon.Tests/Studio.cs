using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Random;
using SharedMeta.Serialization.MemoryPack;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Tests;

/// <summary>The studio's logic on a state of its own, with a clock and a random the test controls.</summary>
public sealed class Studio
{
    private static readonly MemoryPackMetaSerializer Serializer = new();
    private readonly StudioService _service = new();
    private readonly MetaRandom _random;

    public const long Start = 1_800_000_000;
    public static TycoonConfig C => TycoonConfig.Bundled;
    public StudioState State { get; }
    /// <summary>Server time.</summary>
    public long Wall { get; set; } = Start;
    /// <summary>By the studio's clock.</summary>
    public long Now { get => StudioRules.Clock(State, Wall); set => Wall = value + State.PausedSec; }

    /// <summary>Every action made, with its time: what a client would keep in its journal.</summary>
    public List<(long At, string Name, Func<StudioService, ActionResult> Action, ActionResult Result)> Journal { get; } = new();

    private Studio(StudioState state, MetaRandom random)
    {
        State = state;
        _random = random;
    }

    public static Studio New(uint seed, int approachId = 3)
    {
        var studio = new Studio(new StudioState(), new MetaRandom(seed));
        studio.Run(s => s.InitStudio(0).GetAwaiter().GetResult());
        studio.Run(s => s.StartRace(approachId));
        return studio;
    }

    /// <summary>The same studio as the server has it: the client and the server draw the same randoms.</summary>
    public Studio Copy() => new(Clone(State), Clone(_random)) { Wall = Wall };

    public ActionResult Do(string name, Func<StudioService, ActionResult> action)
    {
        var result = Run(action);
        Journal.Add((Wall, name, action, result));
        return result;
    }

    /// <summary>Does it only if it works, as the page disables the buttons that would not.</summary>
    public void TryDo(string name, Func<StudioService, ActionResult> action)
    {
        if (Copy().Run(action) == ActionResult.Ok) Do(name, action);
    }

    public void Help(int helpId) => Run(s => { s.ReceiveHelp("bob", helpId); return 0; });

    public T Run<T>(Func<StudioService, T> action)
    {
        _service.Context = new ClientMetaContext<StudioState>(State, Serializer)
        {
            EntityId = "alice",
            CallerId = "alice",
            ServerTimeTicks = Wall * TimeSpan.TicksPerSecond,
            Random = _random,
            Configs = [C],
        };
        return action(_service);
    }

    private static T Clone<T>(T value) => MemoryPack.MemoryPackSerializer.Deserialize<T>(MemoryPack.MemoryPackSerializer.Serialize(value))!;
}

/// <summary>Plays a studio, one decision after another, as a player would.</summary>
public static class Bot
{
    private static TycoonConfig C => TycoonConfig.Bundled;

    /// <summary>Everything a careful player does in one second.</summary>
    public static void Play(Studio s)
    {
        for (var i = 0; i < s.State.Desks.Count; i++)
        {
            var desk = i;
            if (StudioRules.IsReady(s.State.Desks[i], s.Now)) s.Do("collect", x => x.CollectTicket(desk).Result);
            if (s.State.Desks[i].Status == DeskStatus.Hallucinated) s.Do("rewrite", x => x.ResolveHallucination(desk, HallucinationFix.Rewrite).Result);
        }
        if (StudioRules.Approach(s.State, C).IsSolo) Run(s);
        if (s.State.PendingEventId is var e and > 0) s.Do("event", x => x.ResolveEvent(e, false));
        if (StudioRules.Goal(s.State, C) is { } goal)
        {
            if (StudioRules.IsObjectiveMet(s.State, goal)) s.Do("claim", x => x.ClaimObjective(goal.Id));
            else Invest(s, goal);
        }
        for (var i = 0; i < s.State.Desks.Count; i++)
        {
            var desk = i;
            var d = s.State.Desks[i];
            if (d is not { Status: DeskStatus.Idle, AgentId: > 0 } || StudioRules.IsResting(StudioRules.Worker(s.State, C, d), s.Now) || !StudioRules.IsAttended(s.State, C, desk, s.Now)) continue;
            if (StudioRules.Worker(s.State, C, d).Fatigue >= 60 && s.Do("break", x => x.TakeBreak(desk)) == ActionResult.Ok) continue;
            if (d.ContextPct >= 75)
            {
                if (StudioRules.TokensAt(s.State, C, s.Now).Tokens < StudioRules.CompactCost(C, d)) continue;
                if (s.Do("compact", x => x.CompactContext(desk)) != ActionResult.Ok) continue;
            }
            var ticket = C.Tickets.Where(t => StudioRules.IsTicketUnlocked(s.State, t))
                .Select(t => (t.Id, Quote: StudioRules.Quote(s.State, C, d, t, s.Now)))
                .Where(t => t.Quote.RiskPct < 35 && t.Quote.TokenCost <= StudioRules.TokensAt(s.State, C, s.Now).Tokens)
                .OrderByDescending(t => t.Quote.Pay * (100 - t.Quote.RiskPct) / t.Quote.DurationSec).FirstOrDefault();
            if (ticket.Id > 0) s.Do("start", x => x.StartTicket(desk, ticket.Id));
        }
    }

    // The hero goes on as soon as there is nothing to do here.
    private static void Run(Studio s)
    {
        if (s.State.Desks[s.State.Hero.Desk] is { Status: not DeskStatus.Working } || !StudioRules.IsAttended(s.State, C, s.State.Hero.Desk, s.Now)) return;
        var next = s.State.Desks.FindIndex(d => d.Status is DeskStatus.Idle or DeskStatus.Hallucinated || StudioRules.IsReady(d, s.Now));
        if (next >= 0) s.Do("run", x => x.GoTo(next));
    }

    // Buys what the goal asks for.
    private static void Invest(Studio s, ObjectiveDef goal)
    {
        var st = s.State;
        if (st.TechDebt >= 25 && st.Cash >= StudioRules.FixDebtCost(st, C)) s.Do("fix debt", x => x.FixTechDebt());
        if (goal.MinUnlockedModelId > 0 && !st.UnlockedModels.Contains(goal.MinUnlockedModelId) && st.Cash >= StudioRules.ModelCost(st, C, C.Model(goal.MinUnlockedModelId)!))
        {
            s.Do("unlock model", x => x.UnlockModel(goal.MinUnlockedModelId));
            if (st.Desks[0].Status == DeskStatus.Idle) s.Do("equip", x => x.EquipModel(0, goal.MinUnlockedModelId));
        }
        foreach (var (id, level) in new[] { (goal.ReqMcpId, goal.ReqMcpLevel), (goal.ReqMcpId2, goal.ReqMcpLevel2) })
            if (id > 0 && st.Mcps[id - 1].Level < level && StudioRules.McpUpgradeCost(st, C, id) <= st.Cash)
                s.Do("mcp", x => x.UpgradeMcp(id));
        var locked = st.Desks.FindIndex(d => d.Status == DeskStatus.Locked);
        if (StudioRules.UnlockedDesks(st) < goal.UnlockedDesksReq && StudioRules.DeskCost(st, C, locked) <= st.Cash) s.Do("desk", x => x.UnlockDesk(locked));
        var empty = st.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, AgentId: 0 });
        var agent = goal.ReqAnyAgentIds.FirstOrDefault(1);
        if (empty >= 0 && st.Cash >= StudioRules.HireCost(st, C, C.Agent(agent)!)) s.Do("hire", x => x.HireAgent(empty, agent));
        else if (empty < 0 && goal.ReqAnyAgentIds.Length > 0 && st.Desks[0].Status == DeskStatus.Idle && st.Cash >= StudioRules.HireCost(st, C, C.Agent(agent)!))
            s.Do("hire", x => x.HireAgent(0, agent));
        if (goal.TotalCompactsReq > st.TotalCompacts && st.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, ContextPct: > 0 }) is var c and >= 0)
            s.Do("compact", x => x.CompactContext(c));
        if (goal.TotalDebtFixesReq > st.TotalDebtFixes && st.TechDebt > 0 && st.Cash >= StudioRules.FixDebtCost(st, C)) s.Do("fix debt", x => x.FixTechDebt());
    }

    /// <summary>Anything the page has a button for, sensible or not.</summary>
    public static void PlayWildly(Studio s, Random random)
    {
        int desk = random.Next(5), n = random.Next(1, 7), pending = s.State.PendingEventId;
        var fix = (HallucinationFix)random.Next(2);
        var pay = random.Next(2) == 0;
        if (s.State.PausedAt > 0)
        {
            if (pay) s.TryDo("resume", x => x.ResumeRace());
            return;
        }
        switch (random.Next(16))
        {
            case 0: s.TryDo("unlock desk", x => x.UnlockDesk(desk)); break;
            case 1: s.TryDo("hire", x => x.HireAgent(desk, n)); break;
            case 2: s.TryDo("upgrade agent", x => x.UpgradeAgent(desk)); break;
            case 3: s.TryDo("unlock model", x => x.UnlockModel(n)); break;
            case 4: s.TryDo("equip", x => x.EquipModel(desk, n)); break;
            case 5: s.TryDo("mcp", x => x.UpgradeMcp(n)); break;
            case 6: s.TryDo("compact", x => x.CompactContext(desk)); break;
            case 7: s.TryDo("fix debt", x => x.FixTechDebt()); break;
            case 8: s.TryDo("boost", x => x.UseBoost(n)); break;
            case 9: s.TryDo("resolve", x => x.ResolveHallucination(desk, fix).Result); break;
            case 11: s.TryDo("break", x => x.TakeBreak(desk)); break;
            case 12: s.TryDo("run", x => x.GoTo(desk)); break;
            case 13: s.TryDo("pause", x => x.PauseRace()); break;
            case 10: s.TryDo("event", x => x.ResolveEvent(pending, pay)); break;
            default: Bot.Play(s); break;
        }
    }
}
