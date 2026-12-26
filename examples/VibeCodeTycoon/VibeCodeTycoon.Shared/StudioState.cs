using MemoryPack;
using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// One player's studio. All times are whole seconds of its own clock, see <see cref="StudioRules.Clock"/>.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant)]
[SharedState]
[EntityScope(EntityScope.Private)]
public partial class StudioState : ISharedState
{
    [MemoryPackOrder(0)] public long Cash { get; set; }
    [MemoryPackOrder(1)] public int Tokens { get; set; }
    /// <summary>Tokens regenerate per minute; this is the part of the next one, in 1/60.</summary>
    [MemoryPackOrder(2)] public int TokenRemainder { get; set; }
    [MemoryPackOrder(3)] public long TokensSettledAt { get; set; }
    [MemoryPackOrder(4)] public int TechDebt { get; set; }
    [MemoryPackOrder(5)] public int Features { get; set; }
    [MemoryPackOrder(6)] public int Karma { get; set; }
    [MemoryPackOrder(7)] public List<DeskState> Desks { get; set; } = new();
    /// <summary>By MCP id, the first one at index 0.</summary>
    [MemoryPackOrder(8)] public List<McpState> Mcps { get; set; } = new();
    [MemoryPackOrder(9)] public List<int> UnlockedModels { get; set; } = new();
    [MemoryPackOrder(10)] public long SkillBuffUntil { get; set; }
    /// <summary>By boost id, the first one at index 0.</summary>
    [MemoryPackOrder(11)] public List<long> BoostReadyAt { get; set; } = new();
    /// <summary>The random event waiting for a decision, 0 = none.</summary>
    [MemoryPackOrder(12)] public int PendingEventId { get; set; }
    [MemoryPackOrder(13)] public long LastEventAt { get; set; }
    [MemoryPackOrder(14)] public int TotalCompacts { get; set; }
    [MemoryPackOrder(15)] public int TotalDebtFixes { get; set; }
    [MemoryPackOrder(16)] public int TicketsMerged { get; set; }
    [MemoryPackOrder(17)] public int ObjectivesClaimed { get; set; }
    /// <summary>When the player shipped Release 1.0, 0 = not yet.</summary>
    [MemoryPackOrder(18)] public long ReleasedAt { get; set; }
    /// <summary>UTC day number <see cref="HelpsGivenToday"/> belongs to.</summary>
    [MemoryPackOrder(19)] public long HelpDay { get; set; }
    [MemoryPackOrder(20)] public List<HelpGiven> HelpsGivenToday { get; set; } = new();
    [MemoryPackOrder(21)] public int HelpsReceived { get; set; }
    /// <summary>The latest helps from friends, newest last.</summary>
    [MemoryPackOrder(22)] public List<HelpReceived> HelpLog { get; set; } = new();
    // A studio saved before there were races has no such field: it then keeps the empty one.
    [MemoryPackOrder(23), SuppressDefaultInitialization] public RaceState Race { get; set; } = new();
    /// <summary>The player's latest releases, newest last. They are here without a network too.</summary>
    [MemoryPackOrder(24), SuppressDefaultInitialization] public List<RaceResult> Results { get; set; } = new();
    /// <summary>The one person of a solo studio. Not used by the others.</summary>
    [MemoryPackOrder(25), SuppressDefaultInitialization] public HeroState Hero { get; set; } = new();
    /// <summary>Server time of the pause that is on now, 0 = none.</summary>
    [MemoryPackOrder(26)] public long PausedAt { get; set; }
    /// <summary>Length of all the pauses that ended.</summary>
    [MemoryPackOrder(27)] public long PausedSec { get; set; }
    /// <summary>The room the player is in, empty = none.</summary>
    [MemoryPackOrder(28), SuppressDefaultInitialization] public string RoomCode { get; set; } = "";
    /// <summary>
    /// Countdowns and pauses of the race in the room. Each is kept with its beginning, which can be in the future:
    /// the clock is then right for any moment, also for that of a call that arrives late.
    /// </summary>
    [MemoryPackOrder(29), SuppressDefaultInitialization] public List<Hold> Holds { get; set; } = new();
    [MemoryPackOrder(30), SuppressDefaultInitialization] public List<RoomInvite> Invites { get; set; } = new();
}

/// <summary>
/// Whoever gets tired from the work at a desk: the agent who sits there, or the one person of a solo
/// studio. See <see cref="StudioRules.Worker"/>.
/// </summary>
public interface IWorker
{
    /// <summary>0..100, grows with work.</summary>
    int Fatigue { get; set; }
    /// <summary>No work before this.</summary>
    long RestUntil { get; set; }
    /// <summary>Whether the latest rest was a burnout and not a break.</summary>
    bool BurntOut { get; set; }
}

/// <summary>Runs from one computer to another: they work alone, but everything else needs a hand.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class HeroState : IWorker
{
    /// <summary>Where the hero is, or runs to until <see cref="ArrivesAt"/>.</summary>
    [MemoryPackOrder(0)] public int Desk { get; set; }
    [MemoryPackOrder(1)] public long ArrivesAt { get; set; }
    [MemoryPackOrder(2)] public int Fatigue { get; set; }
    [MemoryPackOrder(3)] public long RestUntil { get; set; }
    [MemoryPackOrder(4)] public bool BurntOut { get; set; }
}

public enum DeskStatus
{
    Locked = 0,
    Idle = 1,
    /// <summary>A ticket is in progress, or finished and waiting to be collected: see <see cref="StudioRules.IsReady"/>.</summary>
    Working = 2,
    Hallucinated = 3,
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class DeskState : IWorker
{
    [MemoryPackOrder(0)] public DeskStatus Status { get; set; }
    /// <summary>Who works here, in a solo studio which computer. 0 = empty seat.</summary>
    [MemoryPackOrder(1)] public int AgentId { get; set; }
    [MemoryPackOrder(2)] public int AgentLevel { get; set; }
    [MemoryPackOrder(3)] public int ModelId { get; set; }
    [MemoryPackOrder(4)] public int ContextPct { get; set; }
    [MemoryPackOrder(5)] public int TicketId { get; set; }
    [MemoryPackOrder(6)] public long StartedAt { get; set; }
    [MemoryPackOrder(7)] public int DurationSec { get; set; }
    /// <summary>Hallucination chance, fixed at the start; a friend's review can lower it.</summary>
    [MemoryPackOrder(8)] public int RiskPct { get; set; }
    /// <summary>
    /// 0..99, drawn at the start: the ticket hallucinates when it is below <see cref="RiskPct"/>.
    /// </summary>
    [MemoryPackOrder(9)] public int Roll { get; set; }
    /// <summary>The ticket was collected once already as a hallucination and a friend's review fixed it.</summary>
    [MemoryPackOrder(10)] public bool Reviewed { get; set; }
    [MemoryPackOrder(11)] public int Fatigue { get; set; }
    [MemoryPackOrder(12)] public long RestUntil { get; set; }
    [MemoryPackOrder(13)] public bool BurntOut { get; set; }
    /// <summary>
    /// The hero left the ticket in progress or took a break, and the flow is gone: <see cref="DurationSec"/> and
    /// <see cref="RiskPct"/> went up for that.
    /// </summary>
    [MemoryPackOrder(14)] public bool Unwatched { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class McpState
{
    /// <summary>0 = not connected.</summary>
    [MemoryPackOrder(0)] public int Level { get; set; }
    [MemoryPackOrder(1)] public long StalledUntil { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class HelpGiven
{
    [MemoryPackOrder(0)] public string FriendId { get; set; } = "";
    [MemoryPackOrder(1)] public int HelpId { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class HelpReceived
{
    [MemoryPackOrder(0)] public string FromId { get; set; } = "";
    [MemoryPackOrder(1)] public int HelpId { get; set; }
    /// <summary>Server time.</summary>
    [MemoryPackOrder(2)] public long At { get; set; }
}

/// <summary>
/// A race to Release 1.0. The rivals are not stored: they follow from <see cref="League"/>,
/// <see cref="Seed"/> and the player's milestones, see <see cref="RaceTrack"/>.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class RaceState
{
    /// <summary>Races started so far, 0 = none yet.</summary>
    [MemoryPackOrder(0)] public int Number { get; set; }
    [MemoryPackOrder(1)] public int League { get; set; } = 1;
    [MemoryPackOrder(2)] public int Seed { get; set; }
    [MemoryPackOrder(3)] public long StartedAt { get; set; }
    /// <summary>0 while the race goes on.</summary>
    [MemoryPackOrder(4)] public int Place { get; set; }
    [MemoryPackOrder(5)] public long EndedAt { get; set; }
    /// <summary>When this studio reached each of <see cref="TycoonConfig.Milestones"/>.</summary>
    [MemoryPackOrder(6)] public List<long> MilestonesAt { get; set; } = new();
    /// <summary>Everything the studio did in this race, oldest first.</summary>
    [MemoryPackOrder(7)] public List<LogEntry> Log { get; set; } = new();
    [MemoryPackOrder(8)] public int NextLeague { get; set; } = 1;
    [MemoryPackOrder(9)] public int Wins { get; set; }
    /// <summary>The fastest release that won a race, 0 = none yet.</summary>
    [MemoryPackOrder(10)] public int BestSec { get; set; }
    /// <summary>Strategy of this race, 0 = started before there were any.</summary>
    [MemoryPackOrder(11)] public int ApproachId { get; set; }
    [MemoryPackOrder(12)] public int TokensSpent { get; set; }
    /// <summary>The room this race is run in, empty = against the rivals of the league.</summary>
    [MemoryPackOrder(13), SuppressDefaultInitialization] public string RoomCode { get; set; } = "";
    /// <summary><see cref="RoomState.RaceNumber"/>.</summary>
    [MemoryPackOrder(14)] public int RoomRace { get; set; }

    /// <summary>In a room the race goes on until the room gives the place, a moment after <see cref="EndedAt"/>.</summary>
    [MemoryPackIgnore] public bool IsRunning => Number > 0 && Place == 0;
    [MemoryPackIgnore] public bool IsInRoom => RoomCode != "";
}

/// <summary>What <see cref="LogEntry.Arg"/> and <see cref="LogEntry.Arg2"/> mean is told for each kind.</summary>
public enum LogKind
{
    /// <summary>Ticket.</summary>
    Merge = 0,
    /// <summary>Desk.</summary>
    Desk = 1,
    /// <summary>Desk, agent.</summary>
    Hire = 2,
    /// <summary>Desk, level.</summary>
    AgentUp = 3,
    /// <summary>Desk or -1 for all, model.</summary>
    Model = 4,
    /// <summary>MCP, level.</summary>
    Mcp = 5,
    FixDebt = 6,
    /// <summary>Ticket.</summary>
    ShipYolo = 7,
    /// <summary>Ticket.</summary>
    Rewrite = 8,
    /// <summary>Desk.</summary>
    Compact = 9,
    /// <summary>Boost.</summary>
    Boost = 10,
    /// <summary>Event, 1 = paid for the good choice.</summary>
    Event = 11,
    /// <summary>Help.</summary>
    Help = 12,
    /// <summary>Objective.</summary>
    Objective = 13,
    /// <summary>Milestone index, teams that were faster.</summary>
    Milestone = 14,
    Release = 15,
    /// <summary>New tier: not a decision, but the price of many.</summary>
    DebtTier = 16,
    /// <summary>Desk.</summary>
    Break = 17,
    /// <summary>Desk. Not a decision either.</summary>
    Burnout = 18,
    /// <summary>Only in a room.</summary>
    GiveUp = 19,
}

/// <summary>One thing a studio did, with its speed before and after (<see cref="StudioRules.Pace"/>).</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class LogEntry
{
    /// <summary>Seconds since the start of the race.</summary>
    [MemoryPackOrder(0)] public int At { get; set; }
    [MemoryPackOrder(1)] public LogKind Kind { get; set; }
    [MemoryPackOrder(2)] public int Arg { get; set; }
    [MemoryPackOrder(3)] public int Arg2 { get; set; }
    /// <summary>Features the studio had after it.</summary>
    [MemoryPackOrder(4)] public int Features { get; set; }
    [MemoryPackOrder(5)] public int PaceBefore { get; set; }
    [MemoryPackOrder(6)] public int PaceAfter { get; set; }
}

/// <summary>What a friend sees when visiting a studio, and the others in a room all the time.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class StudioView
{
    [MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    /// <summary>By the clock of this studio.</summary>
    [MemoryPackOrder(1)] public long Now { get; set; }
    [MemoryPackOrder(2)] public long Cash { get; set; }
    [MemoryPackOrder(3)] public int Tokens { get; set; }
    [MemoryPackOrder(4)] public int TokenCap { get; set; }
    [MemoryPackOrder(5)] public int TechDebt { get; set; }
    [MemoryPackOrder(6)] public int Features { get; set; }
    [MemoryPackOrder(7)] public List<DeskState> Desks { get; set; } = new();
    [MemoryPackOrder(8)] public List<McpState> Mcps { get; set; } = new();
    [MemoryPackOrder(9)] public int TicketsMerged { get; set; }
    [MemoryPackOrder(10)] public bool Released { get; set; }
    [MemoryPackOrder(11)] public long SkillBuffUntil { get; set; }
    [MemoryPackOrder(12)] public bool IsPaused { get; set; }
    /// <summary>Races against people, where help is not allowed.</summary>
    [MemoryPackOrder(13)] public bool IsInRoomRace { get; set; }
    [MemoryPackOrder(14), SuppressDefaultInitialization] public HeroState Hero { get; set; } = new();
    [MemoryPackOrder(15)] public int ApproachId { get; set; }
    [MemoryPackOrder(16)] public int TokensSpent { get; set; }
}
