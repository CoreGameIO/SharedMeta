using System.Runtime.CompilerServices;
using SharedMeta.Core;
using SharedMeta.Core.Random;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// The rivals of a race. Each is a whole studio run by the same <see cref="StudioService"/> as the
/// player's, with a strategy instead of a player.
/// <para>
/// Nothing of them is stored or sent. What they do follows from the race's league and seed, the config,
/// and the moments the player reached the milestones (a prize the player took first is smaller for them).
/// So the client can show them without a network, and the server gets the same answer when the calls
/// arrive hours later.
/// </para>
/// </summary>
public sealed class RaceTrack
{
    // The server runs many studios at once: each has its own track, which lives as long as its state.
    private static readonly ConditionalWeakTable<StudioState, RaceTrack> Tracks = new();

    /// <summary>A rival that has not released by then never will: the result screen need not wait for it.</summary>
    private const int LongestRaceSec = 45 * 60;

    private readonly RaceState _race;
    private readonly TycoonConfig _config;
    private readonly List<long> _playerMilestones = new();
    private long _playedUntil;

    public IReadOnlyList<Rival> Rivals { get; }

    private RaceTrack(RaceState race, TycoonConfig config)
    {
        _race = race;
        _config = config;
        _playedUntil = race.StartedAt;
        var league = config.League(race.League)!;
        Rivals = league.RivalIds.Select((id, i) => new Rival(this, config.Rival(id)!, i, league.ReactionSec, race, config)).ToList();
    }

    /// <summary>The rivals of the studio's race as they are at <paramref name="now"/>.</summary>
    public static RaceTrack Of(StudioState studio, TycoonConfig config, long now)
    {
        if (!Tracks.TryGetValue(studio, out var track) || !track.StillHolds(studio.Race))
        {
            track = new RaceTrack(studio.Race, config);
            Tracks.AddOrUpdate(studio, track);
        }
        track.Play(studio.Race, now);
        return track;
    }

    /// <summary>The same race played to the end, to see by how much it was won or lost.</summary>
    public static RaceTrack Finished(StudioState studio, TycoonConfig config)
        => Of(studio, config, studio.Race.StartedAt + LongestRaceSec);

    /// <summary>How many rivals had reached a milestone by <paramref name="now"/>; the one after the last is the release.</summary>
    public int TeamsAhead(int milestone, long now) => Rivals.Count(r => r.ReachedAt(milestone) is { } at && at <= now);

    // A milestone the player reached before the moment played so far: the rivals did not know of it.
    private bool StillHolds(RaceState race)
    {
        if (race.Seed != _race.Seed || race.StartedAt != _race.StartedAt || race.League != _race.League) return false;
        if (race.MilestonesAt.Count < _playerMilestones.Count) return false;
        for (var i = 0; i < race.MilestonesAt.Count; i++)
        {
            if (i < _playerMilestones.Count ? race.MilestonesAt[i] != _playerMilestones[i] : race.MilestonesAt[i] < _playedUntil) return false;
        }
        return true;
    }

    private void Play(RaceState race, long until)
    {
        for (var i = _playerMilestones.Count; i < race.MilestonesAt.Count; i++) _playerMilestones.Add(race.MilestonesAt[i]);
        while (Rivals.Where(r => r.State.ReleasedAt == 0).MinBy(r => r.NextAt) is { } next && next.NextAt <= until) next.Act();
        _playedUntil = Math.Max(_playedUntil, until);
    }

    private int TeamsAheadOf(Rival rival, int milestone, long now)
        => Rivals.Count(r => r != rival && r.ReachedAt(milestone) != null)
            + (milestone < _playerMilestones.Count && _playerMilestones[milestone] < now ? 1 : 0);

    public sealed class Rival
    {
        private const int BoostEverySec = 120;

        private readonly TycoonConfig _config;
        private readonly StudioService _service;
        private readonly RivalContext _context;
        private readonly MetaRandom _mood;
        private readonly int _reactionSec;
        private int _planStep;
        private int _modelId;
        private long _boostedAt;

        public RivalDef Def { get; }
        public StudioState State { get; } = new();
        internal long NextAt { get; private set; }

        private RivalStrategy Strategy => Def.Strategy;

        internal Rival(RaceTrack track, RivalDef def, int index, int reactionSec, RaceState race, TycoonConfig config)
        {
            Def = def;
            _config = config;
            _reactionSec = reactionSec;
            var seed = (uint)race.Seed + (uint)def.Id * 7919;
            _mood = new MetaRandom(~seed);
            _context = new RivalContext(State) { Random = new MetaRandom(seed), Configs = [config] };
            _service = new StudioService
            {
                Context = _context,
                CountTeamsAhead = milestone => track.TeamsAheadOf(this, milestone, NextAt),
            };
            State.Race.NextLeague = race.League;
            NextAt = race.StartedAt;
            SetClock();
            _service.StartRace(def.ApproachId);
            _modelId = Approach.StartModelId;
            // They do not all move in the same second.
            NextAt += 1 + index;
        }

        internal long? ReachedAt(int milestone)
            => milestone < State.Race.MilestonesAt.Count ? State.Race.MilestonesAt[milestone]
                : milestone == _config.Milestones.Count && State.ReleasedAt > 0 ? State.ReleasedAt
                : null;

        private void SetClock() => _context.ServerTimeTicks = NextAt * TimeSpan.TicksPerSecond;

        /// <summary>Everything the studio does in one look at its desks.</summary>
        internal void Act()
        {
            SetClock();
            Collect();
            DecideEvent();
            if (Goal is { IsEndGoal: true } release) _service.ClaimObjective(release.Id);
            if (State.ReleasedAt > 0) return;
            Maintain();
            while (BuyNext()) { }
            Boost();
            for (var desk = 0; desk < State.Desks.Count; desk++) StartWork(desk);
            var ran = NextComputer() is { } next && StudioRules.IsLeavingWorthIt(State, _config, NextAt) && _service.GoTo(next) == ActionResult.Ok;
            NextAt += (ran ? Approach.WalkSec : Math.Max(1, _reactionSec)) + _mood.Next(1 + _reactionSec / 2);
        }

        private ApproachDef Approach => StudioRules.Approach(State, _config);

        /// <summary>The computer that waits for the hero the longest, null when there is none.</summary>
        private int? NextComputer()
        {
            if (!Approach.IsSolo || !StudioRules.IsAttended(State, _config, State.Hero.Desk, NextAt)) return null;
            int? next = null;
            long waitsSince = 0;
            for (var i = 0; i < State.Desks.Count; i++)
            {
                var desk = State.Desks[i];
                if (i == State.Hero.Desk || desk.AgentId == 0) continue;
                var idle = desk.Status == DeskStatus.Idle && CanAffordATicket(desk);
                if (!idle && !StudioRules.IsReady(desk, NextAt)) continue;
                var since = desk.StartedAt + desk.DurationSec;
                if (next == null || since < waitsSince) (next, waitsSince) = (i, since);
            }
            return next;
        }

        private bool CanAffordATicket(DeskState desk)
        {
            var tokens = Tokens;
            return _config.Tickets.Any(t => StudioRules.IsTicketUnlocked(State, t) && StudioRules.Quote(State, _config, desk, t, NextAt).TokenCost <= tokens);
        }

        private int Tokens => StudioRules.TokensAt(State, _config, NextAt).Tokens;
        private ObjectiveDef? Goal => StudioRules.Goal(State, _config);
        private bool NearTheEnd => State.Features >= _config.Release.FeaturesReq * 3 / 4;

        private void Collect()
        {
            for (var desk = 0; desk < State.Desks.Count; desk++)
            {
                if (StudioRules.IsReady(State.Desks[desk], NextAt)) _service.CollectTicket(desk);
                if (State.Desks[desk].Status == DeskStatus.Hallucinated)
                    _service.ResolveHallucination(desk, Strategy.ShipHallucinations && !NearTheEnd ? HallucinationFix.ShipAnyway : HallucinationFix.Rewrite);
            }
        }

        private void DecideEvent()
        {
            if (State.PendingEventId is not (var id and > 0)) return;
            if (!Strategy.PayForEvents || _service.ResolveEvent(id, true) != ActionResult.Ok) _service.ResolveEvent(id, false);
        }

        private void Maintain()
        {
            var mustFix = Goal is { } goal && State.Features >= goal.FeaturesReq
                && (State.TechDebt > goal.MaxTechDebt || State.TotalDebtFixes < goal.TotalDebtFixesReq);
            // Even a careless studio pays its debts before the release, which would not go out otherwise.
            var bearable = Math.Min(Strategy.FixDebtAt - 1, mustFix || NearTheEnd ? _config.Release.MaxTechDebt : _config.Balance.TechDebtMax);
            while (State.TechDebt > bearable && _service.FixTechDebt() == ActionResult.Ok) { }
            if (mustFix && State.TotalDebtFixes < Goal!.TotalDebtFixesReq) _service.FixTechDebt();
        }

        // Its own plan first; near the end, or with nothing planned, what the next goal asks for.
        private bool BuyNext()
        {
            if (_planStep < Strategy.Plan.Length && !NearTheEnd)
            {
                if (!Buy(Strategy.Plan[_planStep])) return false;
                _planStep++;
                return true;
            }
            return Goal is { } goal && BuyFor(goal);
        }

        /// <summary>True when the studio has it now, bought or not.</summary>
        private bool Buy(string item)
        {
            var parts = item.Split(':');
            int first = int.Parse(parts[1]), second = parts.Length > 2 ? int.Parse(parts[2]) : 0;
            var desk = first - 1;
            switch (parts[0])
            {
                case "model":
                    if (!State.UnlockedModels.Contains(first) && _service.UnlockModel(first) != ActionResult.Ok) return false;
                    _modelId = first;
                    return true;
                case "mcp":
                    return State.Mcps[first - 1].Level >= second || (_service.UpgradeMcp(first) == ActionResult.Ok && State.Mcps[first - 1].Level >= second);
                case "desk":
                    return State.Desks[desk].Status != DeskStatus.Locked || _service.UnlockDesk(desk) == ActionResult.Ok;
                case "hire":
                    return State.Desks[desk].AgentId == second || _service.HireAgent(desk, second) == ActionResult.Ok;
                case "agentUp":
                    return State.Desks[desk].AgentLevel >= second || (_service.UpgradeAgent(desk) == ActionResult.Ok && State.Desks[desk].AgentLevel >= second);
                default:
                    throw new InvalidOperationException($"{Def.Key}: unknown plan item '{item}'.");
            }
        }

        private bool BuyFor(ObjectiveDef goal)
        {
            if (goal.MinUnlockedModelId > 0 && !State.UnlockedModels.Any(id => id >= goal.MinUnlockedModelId)) return Buy($"model:{goal.MinUnlockedModelId}");
            if (goal.ReqMcpId > 0 && State.Mcps[goal.ReqMcpId - 1].Level < goal.ReqMcpLevel) return _service.UpgradeMcp(goal.ReqMcpId) == ActionResult.Ok;
            if (goal.ReqMcpId2 > 0 && State.Mcps[goal.ReqMcpId2 - 1].Level < goal.ReqMcpLevel2) return _service.UpgradeMcp(goal.ReqMcpId2) == ActionResult.Ok;
            var empty = State.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, AgentId: 0 });
            if (empty >= 0) return _service.HireAgent(empty, 1) == ActionResult.Ok;
            if (StudioRules.UnlockedDesks(State) < goal.UnlockedDesksReq) return _service.UnlockDesk(State.Desks.FindIndex(d => d.Status == DeskStatus.Locked)) == ActionResult.Ok;
            if (goal.ReqAnyAgentIds.Length > 0 && !State.Desks.Any(d => goal.ReqAnyAgentIds.Contains(d.AgentId)))
            {
                var idle = State.Desks.FindLastIndex(d => d.Status == DeskStatus.Idle);
                return idle >= 0 && _service.HireAgent(idle, goal.ReqAnyAgentIds[0]) == ActionResult.Ok;
            }
            if (goal.TotalCompactsReq > State.TotalCompacts)
            {
                var used = State.Desks.FindIndex(d => d is { Status: DeskStatus.Idle, ContextPct: > 0 });
                return used >= 0 && _service.CompactContext(used) == ActionResult.Ok;
            }
            return false;
        }

        // Only from spare money and not all the time, or there is never enough for the next big purchase.
        private void Boost()
        {
            if (NextAt - _boostedAt < BoostEverySec) return;
            foreach (var id in Strategy.Boosts)
            {
                var boost = _config.Boost(id)!;
                if (NextAt < State.BoostReadyAt[id - 1] || State.Cash < boost.CostCash * 2) continue;
                if (boost.TokensGain > 0 && Tokens > StudioRules.TokenCap(State, _config) / 3) continue;
                if (boost.DebtReduce > 0 && State.TechDebt < boost.DebtReduce) continue;
                if (_service.UseBoost(id) == ActionResult.Ok) _boostedAt = NextAt;
            }
        }

        private void StartWork(int index)
        {
            var desk = State.Desks[index];
            var worker = StudioRules.Worker(State, _config, desk);
            if (desk is not { Status: DeskStatus.Idle, AgentId: > 0 } || StudioRules.IsResting(worker, NextAt) || !StudioRules.IsAttended(State, _config, index, NextAt)) return;
            if (desk.ModelId != _modelId) _service.EquipModel(index, _modelId);
            if (worker.Fatigue >= Strategy.RestAtPct && _service.TakeBreak(index) == ActionResult.Ok) return;
            if (desk.ContextPct >= Strategy.CompactAtPct && _service.CompactContext(index) != ActionResult.Ok) return;

            TicketDef? best = null, safest = null;
            int bestScore = 0, leastRisk = 0, tokens = Tokens, desks = State.Desks.Count(d => d.AgentId > 0);
            foreach (var ticket in _config.Tickets)
            {
                if (!StudioRules.IsTicketUnlocked(State, ticket)) continue;
                var quote = StudioRules.Quote(State, _config, desk, ticket, NextAt);
                if (quote.TokenCost <= tokens && (safest == null || quote.RiskPct < leastRisk)) (safest, leastRisk) = (ticket, quote.RiskPct);
                // When its tokens regenerate slower than it is done, they set the pace: then a big ticket is worth waiting for.
                var score = Score(ticket, quote, Math.Max(quote.DurationSec, quote.TokenCost * desks * 60 / StudioRules.TokensPerMin(State, _config)));
                if (quote.RiskPct <= Strategy.MaxRiskPct && score > bestScore) (best, bestScore) = (ticket, score);
            }
            if ((best ?? safest) is { } chosen) _service.StartTicket(index, chosen.Id);
        }

        private int Score(TicketDef ticket, TicketQuote quote, int seconds)
        {
            var clean = 100 - quote.RiskPct;
            return Strategy.TicketFocus switch
            {
                TicketFocus.Cash => quote.Pay * 10 * clean / seconds,
                TicketFocus.Safe => ticket.FeaturesValue * 10 * clean * clean / seconds,
                _ => ticket.FeaturesValue * 1000 * (Strategy.ShipHallucinations ? 100 : clean) / seconds,
            };
        }
    }

    private sealed class RivalContext(StudioState state) : MetaContext<StudioState>
    {
        public override object StateObject => state;
        public override IMetaSerializer MetaSerializer => throw Unused();
        public override Task<T?> GetState<T>(string entityId) where T : class => throw Unused();
        public override bool TryGetCached(Type key, out object? value) => throw Unused();
        public override void CacheService(Type key, object wrapper) => throw Unused();
        public override T ResolveService<T>() => throw Unused();

        private static InvalidOperationException Unused() => new("A rival's studio only plays the game loop.");
    }
}
