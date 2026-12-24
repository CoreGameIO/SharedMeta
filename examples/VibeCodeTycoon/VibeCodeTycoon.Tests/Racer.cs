using SharedMeta.Client;
using SharedMeta.Core.Random;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Tests;

/// <param name="SlowestClickSec">Clicks take from one second to this many.</param>
/// <param name="SloppyPct">So many percent of the choices are random instead of good.</param>
/// <param name="Plan">A good order of purchases, written as in the strategies of the rivals. Without one the player buys what gives the most speed for its price right now.</param>
/// <param name="YoloPct">So many percent of the hallucinations are shipped anyway.</param>
/// <param name="RestAtPct">Sends a desk for a break at this fatigue.</param>
/// <param name="ShopEverySec">Thinks of purchases only this often.</param>
/// <param name="ListensPct">Without a plan: so many percent of the purchases are what <see cref="Adviser"/> says, whatever <paramref name="SloppyPct"/>.</param>
public sealed record Skill(int SlowestClickSec = 3, int SloppyPct = 30, int MaxRiskPct = 35, int YoloPct = 30, string[]? Plan = null,
    int ApproachId = 3, int RestAtPct = 60, int CompactAtPct = 60, int ShopEverySec = 0, int ListensPct = 0)
{
    /// <summary>
    /// What a ticket is worth per second. It takes its work, or the regeneration of its tokens when that is
    /// longer: without tokens to spare a big ticket is worth the wait.
    /// </summary>
    public static double Worth(TicketDef ticket, double pay, double risk, double seconds, double tokenCost, double tokensPerSecOfADesk)
        => (ticket.FeaturesValue * 200 + pay) * (1 - risk) / Math.Max(seconds, tokenCost / tokensPerSecOfADesk);

    /// <summary>Four kinds of players. The newcomer has no plan and rests only when a desk is about to drop.</summary>
    public static Skill Expert(int approachId) => new(1, 0, Plan: BestPlans[approachId - 1], ApproachId: approachId, RestAtPct: 48);
    public static Skill Good(int approachId) => new(2, 10, Plan: DecentPlans[approachId - 1], ApproachId: approachId, RestAtPct: 50);
    public static Skill Average(int approachId) => new(3, 30, Plan: DecentPlans[approachId - 1], ApproachId: approachId, RestAtPct: 60);
    public static Skill Newcomer(int approachId) => new(3, 30, ApproachId: approachId, RestAtPct: 80);
    /// <summary>
    /// The first race of a real player: slow clicks, tickets above the model, money that lies unspent for a
    /// minute, no breaks. Then the same one, who reads what the adviser says every other time.
    /// </summary>
    public static Skill FirstTimer(int approachId) => new(10, 50, 40, 50, ApproachId: approachId, RestAtPct: 101, CompactAtPct: 90, ShopEverySec: 75);
    public static Skill Listener(int approachId) => FirstTimer(approachId) with { ListensPct = 50, RestAtPct = 70, ShopEverySec = 20 };

    // By strategy, in the order of their ids: what a sensible player would think of.
    private static readonly string[][] DecentPlans =
    [
        [ // solo
            "mcp:2:1", "desk:2", "model:4", "hire:2:7", "agentUp:1:2", "mcp:4:1", "mcp:3:1", "hire:1:6", "agentUp:2:2", "agentUp:1:2", "mcp:4:2", "mcp:6:1", "desk:3", "hire:3:8", "agentUp:3:2", "agentUp:1:3", "mcp:4:3", "mcp:6:2",
        ],
        [ // team
            "model:2", "desk:2", "hire:2:3", "mcp:2:1", "mcp:3:1", "mcp:4:1", "desk:3", "hire:3:2", "mcp:2:2", "mcp:4:2", "mcp:6:1",
            "agentUp:2:2", "agentUp:3:2", "model:4", "mcp:6:2", "mcp:5:1", "agentUp:1:2", "mcp:4:3",
        ],
        [ // balanced
            "model:2", "mcp:2:1", "desk:2", "hire:2:2", "mcp:3:1", "mcp:4:1", "model:3", "mcp:2:2", "desk:3", "hire:3:3", "mcp:5:1",
            "mcp:4:2", "mcp:6:1", "model:4", "mcp:6:2", "agentUp:1:2", "agentUp:2:2", "mcp:4:3",
        ],
        [ // blitz
            "model:2", "mcp:2:1", "mcp:4:1", "desk:3", "hire:3:1", "model:3", "mcp:3:1", "mcp:4:2", "mcp:6:1", "desk:4", "hire:4:3",
            "mcp:6:2", "model:4", "mcp:4:3", "mcp:5:1", "agentUp:1:2", "agentUp:2:2",
        ],
    ];

    // The strongest ones a random search over the model came up with.
    private static readonly string[][] BestPlans =
    [
        [ // solo
            "desk:2", "mcp:2:1", "model:4", "mcp:4:1", "agentUp:2:2", "hire:1:6", "agentUp:1:3", "mcp:6:1", "mcp:4:2", "agentUp:2:4", "mcp:4:3", "mcp:3:1", "agentUp:1:5", "mcp:3:3", "mcp:1:4",
        ],
        [ // team
            "model:2", "mcp:2:1", "desk:2", "hire:2:1", "agentUp:1:2", "agentUp:2:3", "mcp:4:1", "model:4", "mcp:6:1", "desk:3", "hire:3:3",
            "hire:3:1", "agentUp:3:3", "mcp:3:2", "mcp:2:2", "mcp:1:3", "agentUp:2:4", "mcp:4:3", "agentUp:1:4", "mcp:4:4", "agentUp:3:4",
            "mcp:2:3", "agentUp:1:5",
        ],
        [ // balanced
            "model:2", "mcp:2:1", "agentUp:1:2", "desk:2", "hire:2:1", "agentUp:2:2", "mcp:4:1", "model:4", "mcp:6:1", "agentUp:2:3",
            "agentUp:1:4", "mcp:4:4", "mcp:3:2", "desk:3", "hire:3:4", "mcp:2:4", "mcp:1:3", "agentUp:3:4", "agentUp:2:5",
        ],
        [ // blitz
            "model:2", "mcp:2:1", "agentUp:2:2", "agentUp:1:2", "mcp:4:1", "model:4", "mcp:6:1", "mcp:3:1", "desk:3", "hire:3:4",
            "agentUp:3:2", "mcp:4:4", "mcp:1:4", "mcp:2:4", "mcp:3:3", "agentUp:3:4", "hire:2:3", "mcp:3:4",
        ],
    ];
}

/// <summary>
/// A person in a race: one click at a time, each taking a while, and purchases chosen by what they add
/// to the speed for their price. Stands in for playtests when the balance changes.
/// </summary>
public sealed class Racer
{
    private readonly TycoonConfig _config;
    private readonly StudioService _service;
    private readonly ClientMetaContext<StudioState> _context;
    private readonly Random _whim;
    private readonly Skill _skill;

    public StudioState State { get; } = new();
    public long Now { get; private set; } = 1_800_000_000;

    public Racer(TycoonConfig config, int seed, int league, Skill skill)
    {
        _skill = skill;
        _config = config;
        _whim = new Random(seed);
        _context = new ClientMetaContext<StudioState>(State, null!) { Random = new MetaRandom((uint)seed), Configs = [config] };
        _service = new StudioService { Context = _context };
        _context.ServerTimeTicks = Now * TimeSpan.TicksPerSecond;
        State.Race.NextLeague = league;
        _service.StartRace(skill.ApproachId);
    }

    public int Seconds => (int)((State.Race.EndedAt == 0 ? Now : State.Race.EndedAt) - State.Race.StartedAt);
    private bool Chance(int percent) => _whim.Next(100) < percent;

    /// <summary>Plays to the release, or gives up after an hour.</summary>
    public void Play(Action<Racer>? watch = null)
    {
        while (State.Race.IsRunning)
        {
            if (Seconds > 3600) { _service.GiveUpRace(); return; }
            // One click, or a second of waiting for something to happen. The page needs no click of its own for a
            // run: it is part of what is done on arrival.
            var ranTo = State.Hero.Desk;
            Now += Click() && State.Hero.Desk == ranTo ? 1 + _whim.Next(_skill.SlowestClickSec) : 1;
            _context.ServerTimeTicks = Now * TimeSpan.TicksPerSecond;
            watch?.Invoke(this);
        }
    }

    private int _step;

    /// <summary>Null when there is nothing left in the plan.</summary>
    private bool? BuyPlanned()
    {
        while (_step < _skill.Plan!.Length)
        {
            var item = _skill.Plan[_step].Split(':').Skip(1).Select(int.Parse).ToArray();
            var desk = item[0] <= State.Desks.Count ? State.Desks[item[0] - 1] : State.Desks[0];
            var (has, buy) = _skill.Plan[_step].Split(':')[0] switch
            {
                "model" => (State.UnlockedModels.Contains(item[0]), (Func<ActionResult>)(() => _service.UnlockModel(item[0]))),
                "mcp" => (State.Mcps[item[0] - 1].Level >= item[1], () => _service.UpgradeMcp(item[0])),
                "desk" => (desk.Status != DeskStatus.Locked, () => _service.UnlockDesk(item[0] - 1)),
                "hire" => (desk.AgentId == item[1], () => _service.HireAgent(item[0] - 1, item[1])),
                _ => (desk.AgentLevel >= item[1], () => _service.UpgradeAgent(item[0] - 1)),
            };
            if (!has) return Ok(buy());
            _step++;
        }
        return null;
    }

    private static bool Ok(ActionResult result) => result == ActionResult.Ok;

    private bool IsSolo => StudioRules.Approach(State, _config).IsSolo;
    private bool IsAttended(int desk) => StudioRules.IsAttended(State, _config, desk, Now);
    private IWorker Worker(DeskState desk) => StudioRules.Worker(State, _config, desk);

    private bool Click()
    {
        var goal = StudioRules.Goal(State, _config);
        if (goal != null && Ok(_service.ClaimObjective(goal.Id))) return true;
        if (State.PendingEventId is var e and > 0) return Ok(_service.ResolveEvent(e, Chance(60))) || Ok(_service.ResolveEvent(e, false));
        for (var i = 0; i < State.Desks.Count; i++)
        {
            if (!IsAttended(i)) continue;
            if (State.Desks[i].Status == DeskStatus.Hallucinated)
                return Ok(_service.ResolveHallucination(i, Chance(_skill.YoloPct) ? HallucinationFix.ShipAnyway : HallucinationFix.Rewrite).Result);
            if (StudioRules.IsReady(State.Desks[i], Now)) return Ok(_service.CollectTicket(i).Result);
        }
        var needsClean = goal is { MaxTechDebt: < 100 } && State.Features >= goal.FeaturesReq && State.TechDebt > goal.MaxTechDebt;
        if ((State.TechDebt >= 25 || needsClean) && Ok(_service.FixTechDebt())) return true;
        if (Spend(goal)) return true;
        for (var i = 0; i < State.Desks.Count; i++)
            if (State.Desks[i] is { Status: DeskStatus.Idle, AgentId: > 0 } && IsAttended(i) && Work(i)) return true;
        return IsSolo && Run();
    }

    // To the computer that waits the longest. A sloppy player does not care for the flow, and nobody leaves
    // for the last seconds of a ticket.
    private bool Run()
    {
        var here = State.Hero.Desk;
        if (!IsAttended(here)) return false;
        if (State.Desks[here].Status == DeskStatus.Working && StudioRules.RemainingSec(State.Desks[here], Now) <= StudioRules.Approach(State, _config).WalkSec) return false;
        if (State.Desks[here].StartedAt % 100 >= _skill.SloppyPct && !StudioRules.IsLeavingWorthIt(State, _config, Now)) return false;
        var tokens = StudioRules.TokensAt(State, _config, Now).Tokens;
        var waiting = State.Desks.Select((desk, i) => (desk, i))
            .Where(x => x.i != here && (StudioRules.IsReady(x.desk, Now) || x.desk.Status == DeskStatus.Hallucinated
                || (x.desk.Status == DeskStatus.Idle && tokens >= _config.Tickets.Where(t => StudioRules.IsTicketUnlocked(State, t)).Min(t => StudioRules.Quote(State, _config, x.desk, t, Now).TokenCost))))
            .OrderBy(x => x.desk.StartedAt + x.desk.DurationSec).ToList();
        return waiting.Count > 0 && Ok(_service.GoTo(waiting[0].i));
    }

    private bool Work(int index)
    {
        var desk = State.Desks[index];
        var worker = Worker(desk);
        if (StudioRules.IsResting(worker, Now)) return false;
        if (worker.Fatigue >= _skill.RestAtPct) return Ok(_service.TakeBreak(index));
        if (desk.ContextPct >= _skill.CompactAtPct && Ok(_service.CompactContext(index))) return true;
        var model = State.UnlockedModels.Max();
        if (desk.ModelId != model) return Ok(_service.EquipModel(index, model));
        var tokens = StudioRules.TokensAt(State, _config, Now).Tokens;
        var regenerated = StudioRules.TokensPerMin(State, _config) / 60.0 / State.Desks.Count(d => d.AgentId > 0);
        var tickets = _config.Tickets.Where(t => StudioRules.IsTicketUnlocked(State, t))
            .Select(t => (t, q: StudioRules.Quote(State, _config, desk, t, Now)))
            .Where(x => x.q.RiskPct <= _skill.MaxRiskPct)
            .OrderByDescending(x => Skill.Worth(x.t, x.q.Pay, x.q.RiskPct / 100.0, x.q.DurationSec, x.q.TokenCost, regenerated))
            .ToList();
        if (tickets.Count == 0) return false;
        var choice = tickets[Chance(_skill.SloppyPct) ? _whim.Next(tickets.Count) : 0];
        return choice.q.TokenCost <= tokens && Ok(_service.StartTicket(index, choice.t.Id));
    }

    private long _shopsAt;

    private bool Spend(ObjectiveDef? goal)
    {
        if (Now < _shopsAt) return false;
        if (_skill.Plan != null && !Chance(_skill.SloppyPct) && BuyPlanned() is { } bought) return bought;
        var used = State.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, ContextPct: > 0 });
        if (goal?.TotalCompactsReq > State.TotalCompacts && used >= 0 && IsAttended(used)) return Ok(_service.CompactContext(used));
        if (goal?.TotalDebtFixesReq > State.TotalDebtFixes && State.TechDebt > 0 && Ok(_service.FixTechDebt())) return true;

        var pace = Adviser.Pace(State, _config, Now);
        var offers = Adviser.Offers(State, _config, Now).Where(o => o.Cost > 0).ToList();
        // A choice of the moment is a cheap one that does not look harmful.
        var whims = offers.Where(o => o.Cost <= State.Cash && (o.GoalWorth > 0 || o.Pace >= pace)).ToList();
        var onAWhim = !Chance(_skill.ListensPct) && Chance(_skill.SloppyPct) && whims.Count > 0;
        if ((onAWhim ? whims[_whim.Next(whims.Count)] : Adviser.Best(offers, pace)) is not { } choice || !Ok(Buy(choice))) return false;
        _shopsAt = Now + _skill.ShopEverySec;
        return true;
    }

    private ActionResult Buy(Offer offer) => offer.Kind switch
    {
        LogKind.Mcp => _service.UpgradeMcp(offer.Arg),
        LogKind.Model => _service.UnlockModel(offer.Arg2),
        LogKind.Desk => State.Cash >= offer.Cost ? _service.UnlockDesk(offer.Arg) : ActionResult.NotEnoughCash,
        LogKind.Hire => _service.HireAgent(offer.Arg, offer.Arg2),
        _ => _service.UpgradeAgent(offer.Arg),
    };
}
