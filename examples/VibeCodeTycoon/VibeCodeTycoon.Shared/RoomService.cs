using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// Studios never see each other. They report to the room, and the room tells them what only it can know: when the
/// race starts and stops, who was first at a milestone, the place.
/// </summary>
[MetaServiceImpl(typeof(IRoomService), typeof(RoomState), typeof(IStudioService), typeof(IRoomDirectoryService))]
public partial class RoomService : IRoomService
{
    private const int LogSize = 500;

    private long Now => Context.ServerTimeTicks / TimeSpan.TicksPerSecond;
    private string Code => Context.EntityId!["room:".Length..];
    private RoomBalance B => Config.Rooms;

    public bool IsAuthorized(string playerId) => State.Member(playerId) != null;

    // ── Coming and going ────────────────────────────────────────────

    public ActionResult Enter(string playerId, int approachId, RoomEntry entry)
    {
        if (Config.Approach(approachId) == null) return ActionResult.NotPossible;
        var now = Now;
        if (!RoomRules.IsRacing(State, now))
            foreach (var gone in State.Members.Where(m => m.PlayerId != playerId && RoomRules.HasLostSeat(State, m, now)).ToList())
            {
                Remove(gone.PlayerId);
                GetIStudioService(gone.PlayerId).LoseRoom(Code);
            }

        if (State.Member(playerId) is { } back)
        {
            back.SeenAt = now;
            return ActionResult.Ok;
        }
        if (State.Members.Count == 0)
        {
            if (entry == RoomEntry.Join) return ActionResult.RoomGone;
            State.IsPublic = entry == RoomEntry.Quick;
        }
        else
        {
            if (entry == RoomEntry.Create) return ActionResult.NotPossible;
            if (State.Members.Count >= RoomRules.MaxPlayers) return ActionResult.RoomFull;
            // Strangers meet for their first race only. A friend may come in and wait for the next one.
            if (entry == RoomEntry.Quick && (!State.IsPublic || State.RaceNumber > 0)) return ActionResult.RoomFull;
        }

        State.Members.Add(new RoomMember { PlayerId = playerId, ApproachId = approachId, SeenAt = now });
        if (IsGathering)
        {
            if (State.Members.Count == RoomRules.MaxPlayers) StartRace();
            else if (State.Members.Count >= RoomRules.MinPlayers && State.StartsAt == 0) State.StartsAt = now + B.QuickWaitSec;
        }
        TellDirectory();
        return ActionResult.Ok;
    }

    public void Leave(string playerId)
    {
        Remove(playerId);
        // They may have been the only one who was not ready.
        if (!RoomRules.IsRacing(State, Now)) StartIfAllReady();
        TellDirectory();
    }

    private void Remove(string playerId)
    {
        if (State.Member(playerId) is not { } member) return;
        State.Members.Remove(member);
        if (State.Racer(playerId) is { Place: 0 } racer) SetPlace(racer);
        if (State.Members.Count < RoomRules.MinPlayers) State.StartsAt = 0;
        if (State.Members.Count > 0)
        {
            CountVotes();
            return;
        }
        // Nobody is left: the code is free again.
        State.RaceNumber = 0;
        State.Racers.Clear();
        ForgetPauses();
    }

    /// <summary>Quick match may still send people here.</summary>
    private bool IsGathering => State.IsPublic && State.RaceNumber == 0;

    private void TellDirectory()
    {
        if (State.IsPublic) GetIRoomDirectoryService(RoomDirectoryService.EntityId).Update(Code, IsGathering ? State.Members.Count : 0);
    }

    public void StayHere()
    {
        if (See() is null) return;
        // A room that waits long must not be forgotten.
        if (IsGathering) TellDirectory();
    }

    private RoomMember? See()
    {
        var member = State.Member(Context.CallerId!);
        if (member != null) member.SeenAt = Now;
        return member;
    }

    // ── Start ───────────────────────────────────────────────────────

    public ActionResult ChooseApproach(int approachId)
    {
        // Whoever is ready has shown their cards: the others may choose theirs by them.
        if (See() is not { IsReady: false } member || Config.Approach(approachId) == null) return ActionResult.NotPossible;
        member.ApproachId = approachId;
        return ActionResult.Ok;
    }

    public ActionResult SetReady(bool ready)
    {
        if (See() is not { } member || RoomRules.IsRacing(State, Now)) return ActionResult.NotPossible;
        member.IsReady = ready;
        if (StartIfAllReady()) TellDirectory();
        return ActionResult.Ok;
    }

    public ActionResult StartIfDue()
    {
        if (See() == null || !IsGathering || State.StartsAt == 0 || Now < State.StartsAt) return ActionResult.NotReady;
        State.StartsAt = 0;
        if (Present().Count < RoomRules.MinPlayers) return ActionResult.NotReady;
        StartRace();
        TellDirectory();
        return ActionResult.Ok;
    }

    private List<RoomMember> Present()
    {
        var now = Now;
        return State.Members.Where(m => !RoomRules.IsAway(m, now)).ToList();
    }

    private bool StartIfAllReady()
    {
        var present = Present();
        if (present.Count < RoomRules.MinPlayers || !present.All(m => m.IsReady)) return false;
        StartRace();
        return true;
    }

    private void StartRace()
    {
        // Whoever is still missing from the last race has lost it.
        foreach (var missing in State.Racers.Where(r => r.Place == 0).ToList()) SetPlace(missing);

        State.RaceNumber++;
        State.StartsAt = 0;
        ForgetPauses();
        var present = Present();
        State.Racers = present.Select(m => new RoomRacer { PlayerId = m.PlayerId, ApproachId = m.ApproachId }).ToList();
        foreach (var member in State.Members) member.IsReady = false;
        foreach (var racer in State.Racers)
            GetIStudioService(racer.PlayerId).StartRoomRace(Code, State.RaceNumber, racer.ApproachId, Now + B.StartCountdownSec);
    }

    // ── Race ────────────────────────────────────────────────────────

    public void Report(string playerId, int raceNumber, StudioView view, LogEntry entry)
    {
        if (raceNumber != State.RaceNumber || State.Racer(playerId) is not { } racer) return;
        racer.View = view;
        if (racer.Log.Count < LogSize) racer.Log.Add(entry);

        while (racer.Milestones < Config.Milestones.Count && entry.Features >= Config.Milestones[racer.Milestones].Features)
        {
            var index = racer.Milestones++;
            GetIStudioService(playerId).ReachRoomMilestone(Code, raceNumber, index, State.Racers.Count(r => r != racer && r.Milestones > index));
        }
        if (racer.Place > 0 || entry.Kind is not (LogKind.Release or LogKind.GiveUp)) return;
        racer.Released = entry.Kind == LogKind.Release;
        SetPlace(racer);
        CountVotes();
    }

    // Releases fill the places from the first one, everybody else from the last one.
    private void SetPlace(RoomRacer racer)
    {
        racer.Place = racer.Released
            ? State.Racers.Count(r => r.Released)
            : State.Racers.Count - State.Racers.Count(r => r is { Place: > 0, Released: false });
        GetIStudioService(racer.PlayerId).FinishRoomRace(Code, State.RaceNumber, racer.Place);
    }

    // ── Pause ───────────────────────────────────────────────────────

    public ActionResult AskPause()
    {
        See();
        var now = Now;
        if (State.Racer(Context.CallerId!) is not { Place: 0 } racer || RoomRules.IsPauseSet(State, now) || RoomRules.IsPauseAsked(State, Config, now)) return ActionResult.NotPossible;
        if (RoomRules.PausesLeft(racer, Config) == 0) return ActionResult.LimitReached;
        racer.PausesUsed++;
        State.PauseAskedBy = racer.PlayerId;
        State.PauseAskedAt = now;
        State.PauseRefusedBy = "";
        State.Agreed = [racer.PlayerId];
        CountVotes();
        return ActionResult.Ok;
    }

    public ActionResult AnswerPause(bool agree)
    {
        See();
        if (State.Racer(Context.CallerId!) is not { Place: 0 } racer || !RoomRules.IsPauseAsked(State, Config, Now)) return ActionResult.NotPossible;
        if (agree)
        {
            Agree(racer);
            return ActionResult.Ok;
        }
        State.PauseAskedBy = "";
        State.PauseRefusedBy = racer.PlayerId;
        State.PauseRefusedAt = Now;
        return ActionResult.Ok;
    }

    public ActionResult GoOn()
    {
        See();
        if (State.Racer(Context.CallerId!) is not { Place: 0 } racer || !RoomRules.IsPauseSet(State, Now)) return ActionResult.NotPossible;
        Agree(racer);
        return ActionResult.Ok;
    }

    private void Agree(RoomRacer racer)
    {
        if (!State.Agreed.Contains(racer.PlayerId)) State.Agreed.Add(racer.PlayerId);
        CountVotes();
    }

    // Also when somebody leaves or releases: they may have been the last one the others waited for.
    private void CountVotes()
    {
        var now = Now;
        var voters = State.Racers.Where(r => RoomRules.HasVote(State, r, now)).ToList();
        if (voters.Count == 0 || !voters.All(r => State.Agreed.Contains(r.PlayerId))) return;
        // A little later than now: a click made before the news arrives must still count on both sides.
        var soon = now + B.PauseLeadSec;
        if (RoomRules.IsPauseAsked(State, Config, now))
        {
            State.PauseAskedBy = "";
            (State.PauseFrom, State.PauseTo) = (soon, soon + B.PauseMaxSec);
        }
        else if (RoomRules.IsPauseSet(State, now)) State.PauseTo = Math.Min(State.PauseTo, Math.Max(State.PauseFrom, soon));
        else return;
        State.Agreed.Clear();
        foreach (var racer in State.Racers.Where(r => r.Place == 0))
            GetIStudioService(racer.PlayerId).SetRoomPause(Code, State.RaceNumber, State.PauseFrom, State.PauseTo);
    }

    private void ForgetPauses()
    {
        State.PauseAskedBy = State.PauseRefusedBy = "";
        State.PauseFrom = State.PauseTo = 0;
        State.Agreed.Clear();
    }
}

[MetaServiceImpl(typeof(IRoomDirectoryService), typeof(RoomDirectoryState))]
public partial class RoomDirectoryService : IRoomDirectoryService
{
    /// <summary>The only directory there is.</summary>
    public const string EntityId = "rooms";

    private const int ForgottenAfterSec = 3 * RoomRules.AwaySec;

    private long Now => Context.ServerTimeTicks / TimeSpan.TicksPerSecond;

    public string FindRoom(string refusedCode)
    {
        State.Rooms.RemoveAll(r => r.Code == refusedCode || Now - r.At > ForgottenAfterSec);
        // The fullest first: people meet sooner.
        var room = State.Rooms.Where(r => r.Seats < RoomRules.MaxPlayers).MaxBy(r => r.Seats);
        if (room == null) State.Rooms.Add(room = new OpenRoom { Code = RoomRules.NewCode(Context.ServerRandom!), At = Now });
        room.Seats++; // until the room tells how many there are
        return room.Code;
    }

    public void Update(string code, int seats)
    {
        State.Rooms.RemoveAll(r => r.Code == code);
        if (seats > 0) State.Rooms.Add(new OpenRoom { Code = code, Seats = seats, At = Now });
    }
}
