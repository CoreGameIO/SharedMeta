using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// The studio's logic, run by the client at once and by the server when the call arrives.
/// <para>
/// The two can be far apart: an action made offline at 10:05 reaches the server at 11:00, and a friend's
/// help may have changed the studio at 10:15. The server then runs the action on the changed studio with
/// the clock back at 10:05, and it must still work out. Three rules keep it so:
/// </para>
/// <list type="number">
/// <item>Elapsed time is never negative, and a friend's help does not move the owner's clocks
/// (<see cref="ReceiveHelp"/>).</item>
/// <item>Help only improves things: more tokens, less context, less debt, sooner, safer. It can turn a
/// hallucination into a clean merge; the player's later "rewrite" is then refused and costs nothing.</item>
/// <item>A method takes the same number of random draws whatever its outcome, so one ticket that ends
/// differently does not change the luck of all the later ones.</item>
/// </list>
/// The rivals of a race run this very class, see <see cref="RaceTrack"/>.
/// </summary>
[MetaServiceImpl(typeof(IStudioService), typeof(StudioState), typeof(IStudioService), typeof(ILeaderboardService), typeof(IRoomService), typeof(IRoomDirectoryService))]
public partial class StudioService : IStudioService
{
    private const int HelpLogSize = 10;
    private const int RaceLogSize = 500;
    private const int ResultsSize = 20;
    private const int InvitesSize = 3;

    private long ServerNow => Context.ServerTimeTicks / TimeSpan.TicksPerSecond;
    /// <summary>By the studio's own clock, which stands still during a pause.</summary>
    private long Now => StudioRules.Clock(State, ServerNow);
    private bool IsPaused => State.PausedAt > 0 || StudioRules.IsHeld(State, ServerNow);
    private bool IsInRoomRace => State.Race is { IsRunning: true, IsInRoom: true };
    private Balance B => Config.Balance;

    [MetaInit]
    public Task<int> InitStudio(int version)
    {
        if (version >= 1) return Task.FromResult(version);
        OpenFreshStudio();
        return Task.FromResult(1);
    }

    // Everything but what stays between races: karma, friends' helps, the race record.
    private void OpenFreshStudio()
    {
        var approach = StudioRules.Approach(State, Config);
        State.Cash = approach.StartCash ?? B.StartCash;
        State.Tokens = approach.StartTokens ?? B.StartTokens;
        State.TokensSettledAt = Now;
        State.LastEventAt = Now;
        State.TokenRemainder = 0;
        State.TechDebt = 0;
        State.Features = 0;
        State.TicketsMerged = 0;
        State.SkillBuffUntil = 0;
        State.PendingEventId = 0;
        State.TotalCompacts = 0;
        State.TotalDebtFixes = 0;
        State.ObjectivesClaimed = 0;
        State.ReleasedAt = 0;
        State.UnlockedModels = Enumerable.Range(1, approach.StartModelId).ToList();
        State.Desks.Clear();
        State.Mcps.Clear();
        State.BoostReadyAt.Clear();
        for (var i = 0; i < B.DeskUnlockCosts.Length; i++) State.Desks.Add(new DeskState());
        for (var i = 0; i < approach.StartAgentIds.Length; i++)
            State.Desks[i] = new DeskState { Status = DeskStatus.Idle, AgentId = approach.StartAgentIds[i], AgentLevel = 1, ModelId = approach.StartModelId };
        State.Hero = new HeroState();
        foreach (var mcp in Config.Mcps) State.Mcps.Add(new McpState { Level = mcp.StartLevel });
        foreach (var _ in Config.Boosts) State.BoostReadyAt.Add(0);
    }

    // ── Race ────────────────────────────────────────────────────────

    /// <summary>
    /// How many other teams already reached this milestone, or released when it is the one after the
    /// last. Set for a rival's studio only: the player's asks <see cref="RaceTrack"/>.
    /// </summary>
    internal Func<int, int>? CountTeamsAhead { get; init; }

    private int TeamsAhead(int milestone) => CountTeamsAhead?.Invoke(milestone) ?? RaceTrack.Of(State, Config, Now).TeamsAhead(milestone, Now);

    public ActionResult StartRace(int approachId)
    {
        var seed = Context.Random!.Next(int.MaxValue);
        if (State.Race.IsRunning || Config.Approach(approachId) == null) return ActionResult.NotPossible;
        OpenRace(approachId, seed);
        return ActionResult.Ok;
    }

    private void OpenRace(int approachId, int seed)
    {
        var last = State.Race;
        State.Race = new RaceState
        {
            Number = last.Number + 1,
            League = last.NextLeague,
            NextLeague = last.NextLeague,
            Seed = seed,
            StartedAt = Now,
            Wins = last.Wins,
            BestSec = last.BestSec,
            ApproachId = approachId,
        };
        OpenFreshStudio();
    }

    public ActionResult GiveUpRace()
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (!State.Race.IsRunning) return ActionResult.NotPossible;
        if (State.Race.IsInRoom)
        {
            if (State.Race.EndedAt > 0) return ActionResult.NotPossible;
            State.Race.EndedAt = Now;
            Log(LogKind.GiveUp, Pace());
            return ActionResult.Ok;
        }
        FinishRace(Config.League(State.Race.League)!.RivalIds.Length + 1);
        return ActionResult.Ok;
    }

    /// <summary>The rivals follow the studio's clock, so they stop too.</summary>
    public ActionResult PauseRace()
    {
        if (!State.Race.IsRunning || State.Race.IsInRoom || IsPaused) return ActionResult.NotPossible;
        State.PausedAt = ServerNow;
        return ActionResult.Ok;
    }

    public ActionResult ResumeRace()
    {
        if (State.PausedAt == 0) return ActionResult.NotPossible;
        State.PausedSec += Math.Max(0, ServerNow - State.PausedAt);
        State.PausedAt = 0;
        return ActionResult.Ok;
    }

    private void FinishRace(int place)
    {
        var race = State.Race;
        var league = Config.League(race.League)!;
        race.Place = place;
        race.EndedAt = Now;
        if (State.ReleasedAt > 0) State.Karma += B.PlaceKarma[Math.Min(place, B.PlaceKarma.Length) - 1];
        race.NextLeague = Math.Clamp(race.League + (place <= league.PromotePlace ? 1 : place >= league.DemotePlace ? -1 : 0), 1, Config.Leagues.Count);
        if (place != 1) return;
        var seconds = (int)(race.EndedAt - race.StartedAt);
        race.Wins++;
        race.BestSec = race.BestSec == 0 ? seconds : Math.Min(race.BestSec, seconds);
    }

    /// <summary>
    /// Keeps the release for the player and, on the server, sends it to the leaderboard with those of
    /// the rivals. A release made offline gets there when its call does.
    /// </summary>
    private void PublishResults()
    {
        var mine = RaceResult.Of(State, Context.EntityId!, 0);
        State.Results.Add(mine);
        if (State.Results.Count > ResultsSize) State.Results.RemoveAt(0);
        if (!Context.IsServer) return;
        if (State.Race.IsInRoom)
        {
            GetILeaderboardService(LeaderboardService.EntityId).Submit([mine]);
            return;
        }
        var rivals = RaceTrack.Finished(State, Config).Rivals.Where(r => r.State.ReleasedAt > 0).Select(r => RaceResult.Of(r.State, "", r.Def.Id));
        GetILeaderboardService(LeaderboardService.EntityId).Submit([mine, .. rivals]);
    }

    private void ReachMilestones()
    {
        var race = State.Race;
        while (race.IsRunning && race.MilestonesAt.Count < Config.Milestones.Count)
        {
            var index = race.MilestonesAt.Count;
            var milestone = Config.Milestones[index];
            if (State.Features < milestone.Features) return;
            if (race.IsInRoom)
            {
                // Only the room knows who was first: the rest of the prize comes with ReachRoomMilestone.
                race.MilestonesAt.Add(Now);
                State.Cash += milestone.LaterCash;
                continue;
            }
            var ahead = TeamsAhead(index);
            race.MilestonesAt.Add(Now);
            State.Cash += ahead == 0 ? milestone.FirstCash : milestone.LaterCash;
            Log(LogKind.Milestone, Pace(), index, ahead);
        }
    }

    // Only a race is logged, so outside of it the speed is not needed either.
    private int Pace() => State.Race.IsRunning ? StudioRules.Pace(State, Config, Now) : 0;

    private void Log(LogKind kind, int paceBefore, int arg = 0, int arg2 = 0)
    {
        var race = State.Race;
        if (!race.IsRunning) return;
        var entry = new LogEntry
        {
            At = (int)Math.Max(0, Now - race.StartedAt),
            Kind = kind,
            Arg = arg,
            Arg2 = arg2,
            Features = State.Features,
            PaceBefore = paceBefore,
            PaceAfter = kind == LogKind.Merge ? paceBefore : Pace(),
        };
        if (race.Log.Count < RaceLogSize) race.Log.Add(entry);
        if (race.IsInRoom && Context.IsServer) GetIRoomService(RoomRules.EntityId(race.RoomCode)).Report(Context.EntityId!, race.RoomRace, GetView(), entry);
    }

    // ── Tickets ─────────────────────────────────────────────────────

    public ActionResult StartTicket(int desk, int ticketId)
    {
        var roll = Context.Random!.Next(100);
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { Status: DeskStatus.Idle, AgentId: > 0 } d) return ActionResult.NotPossible;
        if (!IsAttended(desk) || StudioRules.IsResting(d, Now)) return ActionResult.NotReady;
        if (Config.Ticket(ticketId) is not { } ticket || !StudioRules.IsTicketUnlocked(State, ticket)) return ActionResult.NotPossible;

        var now = Now;
        var quote = StudioRules.Quote(State, Config, d, ticket, now);
        if (!TrySpendTokens(quote.TokenCost)) return ActionResult.NotEnoughTokens;

        d.Status = DeskStatus.Working;
        d.TicketId = ticketId;
        d.StartedAt = now;
        d.DurationSec = quote.DurationSec;
        d.RiskPct = quote.RiskPct;
        d.Roll = roll;
        d.Reviewed = false;
        d.Unwatched = false;
        return ActionResult.Ok;
    }

    public TicketOutcome CollectTicket(int desk)
    {
        var eventRoll = Context.Random!.Next(100);
        var eventPick = Context.Random!.Next(100);
        var burnoutRoll = Context.Random!.Next(100);
        if (IsPaused) return Failed(ActionResult.NotPossible);
        if (Desk(desk) is not { Status: DeskStatus.Working } d) return Failed(ActionResult.NotPossible);
        if (!IsAttended(desk) || !StudioRules.IsReady(d, Now)) return Failed(ActionResult.NotReady);

        // A ticket a friend reviewed is collected twice, but the work was done once.
        var worked = !d.Reviewed;
        var outcome = Collect(d);
        outcome.BurntOut = worked && Tire(d, desk, burnoutRoll);
        // Whatever the outcome: events then come at the same moments here and on the server.
        outcome.EventId = MaybeStartEvent(eventRoll, eventPick);
        return outcome;
    }

    /// <summary>True when it was too much.</summary>
    private bool Tire(DeskState d, int desk, int roll)
    {
        var worker = StudioRules.Worker(State, Config, d);
        worker.Fatigue = Math.Min(100, worker.Fatigue + StudioRules.FatigueGain(State, Config, d));
        if (roll >= StudioRules.BurnoutPct(Config, worker.Fatigue)) return false;
        Rest(worker, desk, LogKind.Burnout, B.BurnoutSec);
        return true;
    }

    private void Rest(IWorker worker, int desk, LogKind kind, int seconds)
    {
        var pace = Pace();
        worker.Fatigue = 0;
        worker.RestUntil = Now + seconds;
        worker.BurntOut = kind == LogKind.Burnout;
        Log(kind, pace, desk);
    }

    private TicketOutcome Collect(DeskState d)
    {
        if (d.Roll >= d.RiskPct) return MergeClean(d);
        AddContext(d, StudioRules.ContextGain(State, Config, d, Config.Ticket(d.TicketId)!) + B.HalExtraCtx);
        d.Status = DeskStatus.Hallucinated;
        return new TicketOutcome { Hallucinated = true };
    }

    public TicketOutcome ResolveHallucination(int desk, HallucinationFix fix)
    {
        if (IsPaused) return Failed(ActionResult.NotPossible);
        if (Desk(desk) is not { } d) return Failed(ActionResult.NotPossible);
        // A friend reviewed the ticket while this player was offline and rewriting it: they get the better deal.
        var reviewed = d is { Status: DeskStatus.Working, Reviewed: true };
        if (!reviewed && d.Status != DeskStatus.Hallucinated) return Failed(ActionResult.NotPossible);
        if (!IsAttended(desk)) return Failed(ActionResult.NotReady);
        if (reviewed) return MergeClean(d);

        if (fix == HallucinationFix.Rewrite) return Rewrite(d);
        var ticket = Config.Ticket(d.TicketId)!;
        var pace = Pace();
        var pay = StudioRules.CleanPay(State, Config, d, ticket);
        AddDebt(StudioRules.YoloDebt(Config, ticket));
        return Finish(d, ticket, pay, ticket.FeaturesValue, LogKind.ShipYolo, pace);
    }

    // Clean, but the work is lost. Paid from the ticket's own money, so an empty wallet does not block the desk.
    private TicketOutcome Rewrite(DeskState d)
    {
        var ticket = Config.Ticket(d.TicketId)!;
        return Finish(d, ticket, StudioRules.RewritePay(Config, ticket) - StudioRules.RewriteCost(Config, ticket), 0, LogKind.Rewrite, Pace());
    }

    private TicketOutcome MergeClean(DeskState d)
    {
        var ticket = Config.Ticket(d.TicketId)!;
        var pay = StudioRules.CleanPay(State, Config, d, ticket);
        if (!d.Reviewed) AddContext(d, StudioRules.ContextGain(State, Config, d, ticket));
        var tier = StudioRules.TierIndex(B.DebtTiers, State.TechDebt);
        var debt = Math.Clamp(State.TechDebt + StudioRules.DebtDelta(State, Config, d, ticket), 0, B.TechDebtMax);
        var newTier = StudioRules.TierIndex(B.DebtTiers, debt);
        if (newTier <= tier)
        {
            State.TechDebt = debt;
            return Finish(d, ticket, pay, ticket.FeaturesValue, LogKind.Merge);
        }
        var pace = Pace();
        State.TechDebt = debt;
        Log(LogKind.DebtTier, pace, newTier);
        return Finish(d, ticket, pay, ticket.FeaturesValue, LogKind.Merge);
    }

    private TicketOutcome Finish(DeskState d, TicketDef ticket, long pay, int features, LogKind kind, int paceBefore = 0)
    {
        State.Cash += pay;
        State.Features += features;
        State.TicketsMerged++;
        d.Status = DeskStatus.Idle;
        d.TicketId = 0;
        d.Reviewed = false;
        Log(kind, paceBefore, ticket.Id);
        ReachMilestones();
        PayGoals();
        return new TicketOutcome { Cash = pay, Features = features };
    }

    // ── Growth ──────────────────────────────────────────────────────

    public ActionResult UnlockDesk(int desk)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { Status: DeskStatus.Locked } d) return ActionResult.NotPossible;
        if (StudioRules.DeskCost(State, Config, desk) is not { } cost) return ActionResult.NotPossible;
        if (!TrySpendCash(cost)) return ActionResult.NotEnoughCash;
        var pace = Pace();
        SettleTokens();
        var agentId = StudioRules.Approach(State, Config).DeskAgentId;
        (d.Status, d.ModelId, d.AgentId, d.AgentLevel) = (DeskStatus.Idle, State.UnlockedModels.Max(), agentId, agentId > 0 ? 1 : 0);
        Log(LogKind.Desk, pace, desk);
        PayGoals();
        return ActionResult.Ok;
    }

    public ActionResult HireAgent(int desk, int agentId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { Status: DeskStatus.Idle } d || d.AgentId == agentId) return ActionResult.NotPossible;
        if (Config.Agent(agentId) is not { } agent || !StudioRules.Approach(State, Config).AgentIds.Contains(agentId)) return ActionResult.NotPossible;
        if (!IsAttended(desk)) return ActionResult.NotReady;
        if (!TrySpendCash(StudioRules.HireCost(State, Config, agent))) return ActionResult.NotEnoughCash;
        var pace = Pace();
        d.AgentId = agentId;
        d.AgentLevel = 1;
        d.Fatigue = 0;
        d.RestUntil = 0;
        Log(LogKind.Hire, pace, desk, agentId);
        PayGoals();
        return ActionResult.Ok;
    }

    public ActionResult UpgradeAgent(int desk)
    {
        if (IsPaused) return ActionResult.NotPossible;
        // At work too: the ticket in progress keeps its time and risk.
        if (Desk(desk) is not { AgentId: > 0 } d) return ActionResult.NotPossible;
        if (StudioRules.AgentUpgradeCost(State, Config, d) is not { } cost) return ActionResult.NotPossible;
        if (!IsAttended(desk)) return ActionResult.NotReady;
        if (!TrySpendCash(cost)) return ActionResult.NotEnoughCash;
        var pace = Pace();
        d.AgentLevel++;
        Log(LogKind.AgentUp, pace, desk, d.AgentLevel);
        return ActionResult.Ok;
    }

    public ActionResult UnlockModel(int modelId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Config.Model(modelId) is not { } model || State.UnlockedModels.Contains(modelId)) return ActionResult.NotPossible;
        if (!TrySpendCash(StudioRules.ModelCost(State, Config, model))) return ActionResult.NotEnoughCash;
        var pace = Pace();
        var best = State.UnlockedModels.Max();
        State.UnlockedModels.Add(modelId);
        // Desks with the best model so far move on to the new one.
        if (modelId > best)
        {
            foreach (var d in State.Desks)
                if (d.ModelId == best) d.ModelId = modelId;
            Log(LogKind.Model, pace, -1, modelId);
        }
        PayGoals();
        return ActionResult.Ok;
    }

    public ActionResult EquipModel(int desk, int modelId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { Status: DeskStatus.Idle } d || !State.UnlockedModels.Contains(modelId)) return ActionResult.NotPossible;
        if (d.ModelId == modelId) return ActionResult.Ok;
        if (!IsAttended(desk)) return ActionResult.NotReady;
        var pace = Pace();
        d.ModelId = modelId;
        Log(LogKind.Model, pace, desk, modelId);
        return ActionResult.Ok;
    }

    public ActionResult UpgradeMcp(int mcpId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (StudioRules.McpUpgradeCost(State, Config, mcpId) is not { } cost) return ActionResult.NotPossible;
        if (!TrySpendCash(cost)) return ActionResult.NotEnoughCash;
        var pace = Pace();
        SettleTokens();
        State.Mcps[mcpId - 1].Level++;
        Log(LogKind.Mcp, pace, mcpId, State.Mcps[mcpId - 1].Level);
        PayGoals();
        return ActionResult.Ok;
    }

    // ── Maintenance ─────────────────────────────────────────────────

    public ActionResult CompactContext(int desk)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { Status: DeskStatus.Idle, ContextPct: > 0 } d) return ActionResult.NotPossible;
        if (!IsAttended(desk)) return ActionResult.NotReady;
        if (!TrySpendTokens(StudioRules.CompactCost(Config, d))) return ActionResult.NotEnoughTokens;
        var pace = Pace();
        d.ContextPct = 0;
        State.TotalCompacts++;
        Log(LogKind.Compact, pace, desk);
        PayGoals();
        return ActionResult.Ok;
    }

    public ActionResult TakeBreak(int desk)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Desk(desk) is not { } d) return ActionResult.NotPossible;
        var worker = StudioRules.Worker(State, Config, d);
        // The computers of a solo studio go on without their hero.
        if (worker == d && d.Status != DeskStatus.Idle) return ActionResult.NotPossible;
        if (worker.Fatigue == 0 || StudioRules.IsResting(worker, Now)) return ActionResult.NotPossible;
        BreakFlow();
        Rest(worker, desk, LogKind.Break, B.BreakSec);
        return ActionResult.Ok;
    }

    public ActionResult GoTo(int desk)
    {
        if (IsPaused) return ActionResult.NotPossible;
        var hero = State.Hero;
        var approach = StudioRules.Approach(State, Config);
        if (!approach.IsSolo || hero.Desk == desk || Desk(desk) is null or { Status: DeskStatus.Locked }) return ActionResult.NotPossible;
        if (!IsAttended(hero.Desk)) return ActionResult.NotReady;
        BreakFlow();
        hero.Desk = desk;
        hero.ArrivesAt = Now + approach.WalkSec;
        return ActionResult.Ok;
    }

    // Coming back does not restore it: the next ticket starts with a new one.
    private void BreakFlow()
    {
        if (!StudioRules.Approach(State, Config).IsSolo || Desk(State.Hero.Desk) is not { } d || !StudioRules.IsInFlow(d, Now)) return;
        var (seconds, risk) = StudioRules.CostOfLeaving(State, Config, d, Now);
        d.DurationSec += seconds;
        d.RiskPct += risk;
        d.Unwatched = true;
    }

    public ActionResult FixTechDebt()
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (State.TechDebt == 0) return ActionResult.NotPossible;
        if (!TrySpendCash(StudioRules.FixDebtCost(State, Config))) return ActionResult.NotEnoughCash;
        var pace = Pace();
        AddDebt(-B.FixDebtReduction);
        State.TotalDebtFixes++;
        Log(LogKind.FixDebt, pace);
        PayGoals();
        return ActionResult.Ok;
    }

    public ActionResult UseBoost(int boostId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (Config.Boost(boostId) is not { } boost) return ActionResult.NotPossible;
        var now = Now;
        if (now < State.BoostReadyAt[boostId - 1]) return ActionResult.NotReady;
        if (!TrySpendCash(boost.CostCash)) return ActionResult.NotEnoughCash;

        var pace = Pace();
        State.BoostReadyAt[boostId - 1] = now + boost.CooldownSec;
        SettleTokens();
        AddTokens(boost.TokensGain);
        ExtendSkillBuff(boost.SkillBuffAddSec);
        AddDebt(-boost.DebtReduce);
        if (boost.ClearStalledMcps) ClearStalls();
        State.Hero.Fatigue = Math.Max(0, State.Hero.Fatigue - boost.FatigueReduce);
        foreach (var d in State.Desks)
        {
            if (d.Status == DeskStatus.Idle) AddContext(d, -boost.IdleCtxReduce);
            d.Fatigue = Math.Max(0, d.Fatigue - boost.FatigueReduce);
            CutRemaining(d, boost.RemainingReducePct);
        }
        if (boost.FinishFastestDesk
            && State.Desks.Where(d => d.Status == DeskStatus.Working && !StudioRules.IsReady(d, now))
                .MinBy(d => StudioRules.RemainingSec(d, now)) is { } fastest)
            CutRemaining(fastest, 100);
        Log(LogKind.Boost, pace, boostId);
        PayGoals();
        return ActionResult.Ok;
    }

    // ── Random events ───────────────────────────────────────────────

    private int MaybeStartEvent(int roll, int pick)
    {
        if (State.PendingEventId != 0 || State.Features < B.EventMinFeatures) return 0;
        if (Now < State.LastEventAt + B.EventCooldownSec || roll >= B.EventTriggerChancePct) return 0;
        foreach (var e in Config.Events)
        {
            pick -= e.Weight;
            if (pick >= 0) continue;
            State.PendingEventId = e.Id;
            return e.Id;
        }
        return 0;
    }

    public ActionResult ResolveEvent(int eventId, bool payForIt)
    {
        var stallRoll = Context.Random!.Next(1000);
        if (IsPaused) return ActionResult.NotPossible;
        if (State.PendingEventId != eventId || Config.Event(eventId) is not { } e) return ActionResult.NotPossible;

        var choice = payForIt ? e.ChoiceA : e.ChoiceB;
        if (State.Cash < choice.CostCash) return ActionResult.NotEnoughCash;
        if (!TrySpendTokens(choice.CostTokens)) return ActionResult.NotEnoughTokens;

        var pace = Pace();
        State.Cash += choice.CashDelta - choice.CostCash;
        AddTokens(choice.TokensDelta);
        AddDebt(choice.DebtDelta);
        foreach (var d in State.Desks)
            if (d.Status != DeskStatus.Locked) AddContext(d, choice.AllDesksCtxDelta);

        if (choice.StallMcpId > 0) Stall(State.Mcps[choice.StallMcpId - 1], choice.StallSec);
        if (choice.StallRandomConnectedMcpCount > 0)
        {
            var connected = State.Mcps.Where(m => m.Level > 0).ToList();
            if (connected.Count > 0) Stall(connected[stallRoll % connected.Count], choice.StallSec);
        }

        State.PendingEventId = 0;
        State.LastEventAt = Now;
        Log(LogKind.Event, pace, eventId, payForIt ? 1 : 0);
        return ActionResult.Ok;
    }

    // ── Goals ───────────────────────────────────────────────────────

    public ActionResult ClaimObjective(int objectiveId)
    {
        if (IsPaused) return ActionResult.NotPossible;
        if (StudioRules.Goal(State, Config) is not { } o || o.Id != objectiveId) return ActionResult.NotPossible;
        if (IsInRoomRace && State.Race.EndedAt > 0) return ActionResult.NotPossible;
        if (!StudioRules.IsObjectiveMet(State, o)) return ActionResult.NotReady;

        Pay(o);
        if (!o.IsEndGoal) return ActionResult.Ok;
        State.ReleasedAt = Now;
        if (!State.Race.IsRunning) return ActionResult.Ok;
        if (State.Race.IsInRoom)
        {
            State.Race.EndedAt = Now;
            PublishResults();
            return ActionResult.Ok;
        }
        FinishRace(1 + TeamsAhead(Config.Milestones.Count));
        // A race started before there were strategies did not count its tokens.
        if (CountTeamsAhead == null && State.Race.ApproachId > 0) PublishResults();
        return ActionResult.Ok;
    }

    private void Pay(ObjectiveDef goal)
    {
        State.ObjectivesClaimed = goal.Id;
        State.Cash += goal.RewardCash;
        SettleTokens();
        AddTokens(goal.RewardTokens);
        Log(goal.IsEndGoal ? LogKind.Release : LogKind.Objective, Pace(), goal.Id);
    }

    // After everything that can bring a goal closer: money for a goal must not wait for a click.
    private void PayGoals()
    {
        while (StudioRules.Goal(State, Config) is { IsEndGoal: false } goal && StudioRules.IsObjectiveMet(State, goal)) Pay(goal);
    }

    // ── Friends ─────────────────────────────────────────────────────

    public StudioView GetView()
    {
        var now = Now;
        return new StudioView
        {
            PlayerId = Context.EntityId!,
            Now = now,
            Cash = State.Cash,
            Tokens = StudioRules.TokensAt(State, Config, now).Tokens,
            TokenCap = StudioRules.TokenCap(State, Config),
            TechDebt = State.TechDebt,
            Features = State.Features,
            TicketsMerged = State.TicketsMerged,
            Released = State.ReleasedAt > 0,
            IsPaused = IsPaused,
            IsInRoomRace = IsInRoomRace,
            Hero = State.Hero,
            ApproachId = State.Race.ApproachId,
            TokensSpent = State.Race.TokensSpent,
            SkillBuffUntil = State.SkillBuffUntil,
            Mcps = State.Mcps,
            // Without the roll: it tells how the ticket will end.
            Desks = State.Desks.Select(d => new DeskState
            {
                Status = d.Status,
                AgentId = d.AgentId,
                AgentLevel = d.AgentLevel,
                ModelId = d.ModelId,
                ContextPct = d.ContextPct,
                TicketId = d.TicketId,
                StartedAt = d.StartedAt,
                DurationSec = d.DurationSec,
                RiskPct = d.RiskPct,
                Reviewed = d.Reviewed,
                Fatigue = d.Fatigue,
                RestUntil = d.RestUntil,
                BurntOut = d.BurntOut,
            }).ToList(),
        };
    }

    public ActionResult HelpFriend(string friendId, int helpId)
    {
        var self = Context.EntityId!;
        if (!StudioRules.IsValidPlayerId(friendId) || friendId == self || IsInRoomRace || Config.Help(helpId) is not { } help)
            return ActionResult.NotPossible;

        var now = ServerNow;
        if (StudioRules.HelpsLeft(State, help, friendId, now) <= 0) return ActionResult.LimitReached;
        if (State.HelpDay != StudioRules.DayOf(now))
        {
            State.HelpDay = StudioRules.DayOf(now);
            State.HelpsGivenToday.Clear();
        }
        State.HelpsGivenToday.Add(new HelpGiven { FriendId = friendId, HelpId = helpId });
        State.Karma += help.HelperKarma;
        SettleTokens();
        AddTokens(help.HelperTokens);

        // The friend may be offline: their studio takes the help on the server and they find it when they return.
        GetIStudioService(friendId).ReceiveHelp(self, helpId);
        return ActionResult.Ok;
    }

    public void ReceiveHelp(string fromId, int helpId)
    {
        // People race on equal terms, whoever their friends are.
        if (IsInRoomRace || Config.Help(helpId) is not { } help) return;
        var now = Now;
        var pace = Pace();

        // Tokens are not settled here. That would move TokensSettledAt to now, and offline actions made
        // before now but not received yet would get no tokens for the time between them.
        AddTokens(help.TargetTokensGain);
        ExtendSkillBuff(help.SkillBuffAddSec);
        AddDebt(-help.DebtReduce);
        if (help.ClearStalledMcps && !ClearStalls()) AddTokens(help.BonusTokensIfNoStall);
        foreach (var d in State.Desks)
        {
            if (d.Status != DeskStatus.Locked) AddContext(d, -help.AllDesksCtxReduce);
            if (!help.ClearsHallucination) CutRemaining(d, help.RemainingReducePct);
        }
        if (help.ClearsHallucination) Review(help, now);

        Log(LogKind.Help, pace, helpId);
        State.HelpsReceived++;
        State.HelpLog.Add(new HelpReceived { FromId = fromId, HelpId = helpId, At = ServerNow });
        if (State.HelpLog.Count > HelpLogSize) State.HelpLog.RemoveAt(0);
    }

    // One desk: a hallucination first, then the longest work in progress, then a finished ticket.
    private void Review(HelpDef help, long now)
    {
        if (State.Desks.Find(d => d.Status == DeskStatus.Hallucinated) is { } broken)
        {
            broken.Status = DeskStatus.Working;
            broken.Reviewed = true;
            broken.RiskPct = 0;
            return;
        }
        var target = State.Desks.Where(d => d.Status == DeskStatus.Working).MaxBy(d => StudioRules.RemainingSec(d, now));
        if (target == null) return;
        if (StudioRules.IsReady(target, now))
        {
            if (help.ZeroesDoneHal) target.RiskPct = 0;
            return;
        }
        CutRemaining(target, help.RemainingReducePct);
        target.RiskPct = Math.Max(0, target.RiskPct - help.HalCutPct);
    }

    public BenchmarkOutcome RunBenchmark()
    {
        if (IsInRoomRace) return new BenchmarkOutcome { Result = ActionResult.NotPossible };
        if (State.Karma < B.BenchmarkKarmaCost) return new BenchmarkOutcome { Result = ActionResult.NotEnoughKarma };
        State.Karma -= B.BenchmarkKarmaCost;

        var roll = Context.ServerRandom!.Next(100);
        var index = 0;
        while (index < Config.BenchmarkPrizes.Count - 1 && roll >= Config.BenchmarkPrizes[index].ChancePct)
            roll -= Config.BenchmarkPrizes[index++].ChancePct;

        var prize = Config.BenchmarkPrizes[index];
        var unlocked = prize.ModelId > 0 && !State.UnlockedModels.Contains(prize.ModelId);
        if (unlocked) State.UnlockedModels.Add(prize.ModelId);
        else State.Cash += prize.DuplicateCash;
        State.Cash += prize.Cash;
        SettleTokens();
        AddTokens(prize.Tokens);
        AddDebt(-prize.DebtReduce);
        ExtendSkillBuff(prize.SkillBuffSec);
        return new BenchmarkOutcome { PrizeIndex = index, ModelUnlocked = unlocked };
    }

    // ── Rooms ───────────────────────────────────────────────────────

    public async Task<ActionResult> CreateRoom(int approachId)
    {
        var code = RoomRules.NewCode(Context.ServerRandom!);
        await LeaveRoom();
        return await EnterRoom(code, approachId, RoomEntry.Create);
    }

    public async Task<ActionResult> JoinRoom(string code, int approachId)
    {
        if (!RoomRules.IsValidCode(code)) return ActionResult.RoomGone;
        if (code != State.RoomCode) await LeaveRoom();
        return await EnterRoom(code, approachId, RoomEntry.Join);
    }

    public async Task<ActionResult> QuickMatch(int approachId)
    {
        await LeaveRoom();
        var directory = GetIRoomDirectoryService(RoomDirectoryService.EntityId);
        var code = "";
        // The room may have filled up or started since the directory heard of it.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            code = await directory.FindRoomAsync(code);
            if (await EnterRoom(code, approachId, RoomEntry.Quick) == ActionResult.Ok) return ActionResult.Ok;
        }
        return ActionResult.RoomFull;
    }

    private async Task<ActionResult> EnterRoom(string code, int approachId, RoomEntry entry)
    {
        var result = await GetIRoomService(RoomRules.EntityId(code)).EnterAsync(Context.EntityId!, approachId, entry);
        if (result == ActionResult.Ok) State.RoomCode = code;
        if (result is ActionResult.Ok or ActionResult.RoomGone) State.Invites.RemoveAll(i => i.RoomCode == code);
        return result;
    }

    public async Task<ActionResult> LeaveRoom()
    {
        if (State.RoomCode == "") return ActionResult.NotPossible;
        var room = State.RoomCode;
        State.RoomCode = "";
        await GetIRoomService(RoomRules.EntityId(room)).LeaveAsync(Context.EntityId!);
        return ActionResult.Ok;
    }

    public ActionResult InviteFriend(string friendId)
    {
        if (State.RoomCode == "" || !StudioRules.IsValidPlayerId(friendId) || friendId == Context.EntityId) return ActionResult.NotPossible;
        GetIStudioService(friendId).ReceiveInvite(Context.EntityId!, State.RoomCode);
        return ActionResult.Ok;
    }

    // One from each friend, or somebody could fill the page with them.
    public void ReceiveInvite(string fromId, string roomCode)
    {
        if (roomCode == State.RoomCode) return;
        State.Invites.RemoveAll(i => i.FromId == fromId || i.RoomCode == roomCode);
        State.Invites.Add(new RoomInvite { FromId = fromId, RoomCode = roomCode, At = ServerNow });
        if (State.Invites.Count > InvitesSize) State.Invites.RemoveAt(0);
    }

    public ActionResult ForgetInvite(string roomCode)
        => State.Invites.RemoveAll(i => i.RoomCode == roomCode) > 0 ? ActionResult.Ok : ActionResult.NotPossible;

    public void LoseRoom(string roomCode)
    {
        if (State.RoomCode == roomCode) State.RoomCode = "";
    }

    public void StartRoomRace(string roomCode, int roomRace, int approachId, long startsAt)
    {
        if (State.RoomCode != roomCode) return;
        ResumeRace();
        EndHolds();
        var now = ServerNow;
        foreach (var hold in State.Holds) State.PausedSec += hold.To - hold.From;
        State.Holds.Clear();
        State.Holds.Add(new Hold { From = Math.Min(now, startsAt), To = startsAt });
        OpenRace(approachId, 0);
        State.Race.RoomCode = roomCode;
        State.Race.RoomRace = roomRace;
    }

    public void SetRoomPause(string roomCode, int roomRace, long from, long to)
    {
        if (!IsRoomRace(roomCode, roomRace)) return;
        State.Holds.RemoveAll(h => h.From == from);
        State.Holds.Add(new Hold { From = from, To = to });
    }

    public void ReachRoomMilestone(string roomCode, int roomRace, int milestone, int ahead)
    {
        if (!IsRoomRace(roomCode, roomRace)) return;
        var prize = Config.Milestones[milestone];
        if (ahead == 0) State.Cash += prize.FirstCash - prize.LaterCash;
        Log(LogKind.Milestone, Pace(), milestone, ahead);
    }

    public void FinishRoomRace(string roomCode, int roomRace, int place)
    {
        if (!IsRoomRace(roomCode, roomRace)) return;
        var race = State.Race;
        if (race.EndedAt == 0) race.EndedAt = Now;
        race.Place = place;
        if (State.ReleasedAt > 0) State.Karma += B.PlaceKarma[Math.Min(place, B.PlaceKarma.Length) - 1];
        // The others may be on a pause still.
        EndHolds();
    }

    private bool IsRoomRace(string roomCode, int roomRace) => IsInRoomRace && State.Race.RoomCode == roomCode && State.Race.RoomRace == roomRace;

    private void EndHolds()
    {
        var now = ServerNow;
        State.Holds.RemoveAll(h => h.From >= now);
        foreach (var hold in State.Holds) hold.To = Math.Min(hold.To, now);
    }

    // ── Helpers ─────────────────────────────────────────────────────

    private DeskState? Desk(int index) => index >= 0 && index < State.Desks.Count ? State.Desks[index] : null;
    private bool IsAttended(int desk) => StudioRules.IsAttended(State, Config, desk, Now);
    private static TicketOutcome Failed(ActionResult result) => new() { Result = result };

    private bool TrySpendCash(int cost)
    {
        if (State.Cash < cost) return false;
        State.Cash -= cost;
        return true;
    }

    private bool TrySpendTokens(int cost)
    {
        SettleTokens();
        if (State.Tokens < cost) return false;
        State.Tokens -= cost;
        State.Race.TokensSpent += cost;
        return true;
    }

    private void SettleTokens()
    {
        (State.Tokens, State.TokenRemainder) = StudioRules.TokensAt(State, Config, Now);
        State.TokensSettledAt = Math.Max(State.TokensSettledAt, Now);
    }

    private void AddTokens(int amount)
        => State.Tokens = Math.Clamp(State.Tokens + amount, 0, StudioRules.TokenCap(State, Config));

    private void AddDebt(int amount) => State.TechDebt = Math.Clamp(State.TechDebt + amount, 0, B.TechDebtMax);
    private void AddContext(DeskState d, int amount) => d.ContextPct = Math.Clamp(d.ContextPct + amount, 0, B.CtxMaxPct);

    private void ExtendSkillBuff(int seconds)
    {
        if (seconds > 0) State.SkillBuffUntil = Math.Max(Now, State.SkillBuffUntil) + seconds;
    }

    private void Stall(McpState mcp, int seconds)
    {
        if (mcp.Level > 0) mcp.StalledUntil = Now + seconds;
    }

    private bool ClearStalls()
    {
        var any = false;
        foreach (var mcp in State.Mcps)
        {
            any |= StudioRules.IsStalled(mcp, Now);
            mcp.StalledUntil = 0;
        }
        return any;
    }

    private void CutRemaining(DeskState d, int percent)
    {
        if (d.Status == DeskStatus.Working) d.DurationSec -= StudioRules.RemainingSec(d, Now) * percent / 100;
    }
}
