using MemoryPack;
using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

public enum ActionResult
{
    Ok = 0,
    /// <summary>The desk, ticket, model... is not in a state that allows this.</summary>
    NotPossible = 1,
    NotEnoughCash = 2,
    NotEnoughTokens = 3,
    NotReady = 4,
    /// <summary>This friend already got this help today.</summary>
    LimitReached = 5,
    NotEnoughKarma = 6,
    RoomFull = 7,
    /// <summary>Nobody is in a room with this code.</summary>
    RoomGone = 8,
}

public enum HallucinationFix
{
    Rewrite = 0,
    ShipAnyway = 1,
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class TicketOutcome
{
    [MemoryPackOrder(0)] public ActionResult Result { get; set; }
    [MemoryPackOrder(1)] public bool Hallucinated { get; set; }
    [MemoryPackOrder(2)] public long Cash { get; set; }
    [MemoryPackOrder(3)] public int Features { get; set; }
    [MemoryPackOrder(4)] public int EventId { get; set; }
    [MemoryPackOrder(5)] public bool BurntOut { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class BenchmarkOutcome
{
    [MemoryPackOrder(0)] public ActionResult Result { get; set; }
    /// <summary>Index into <see cref="TycoonConfig.BenchmarkPrizes"/>.</summary>
    [MemoryPackOrder(1)] public int PrizeIndex { get; set; }
    [MemoryPackOrder(2)] public bool ModelUnlocked { get; set; }
}

/// <summary>
/// The studio has three kinds of methods:
/// <list type="bullet">
/// <item>the game loop: <c>Optimistic</c> and idempotent, so it works offline, is saved in the WAL and
/// is applied by the server exactly once after a reconnect;</item>
/// <item>what needs other players or a secret random (<c>Query</c>, <c>Server</c>): online only;</item>
/// <item>notifications, which the studio of a friend or a room sends to this one.</item>
/// </list>
/// </summary>
[MetaService(StateType = typeof(StudioState), AccessPolicy = EntityAccessPolicy.UserOwned, Idempotent = true)]
[ServiceConfig(typeof(TycoonConfig), "Config")]
public interface IStudioService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult StartTicket(int desk, int ticketId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] TicketOutcome CollectTicket(int desk);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] TicketOutcome ResolveHallucination(int desk, HallucinationFix fix);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult UnlockDesk(int desk);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult HireAgent(int desk, int agentId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult UpgradeAgent(int desk);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult UnlockModel(int modelId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult EquipModel(int desk, int modelId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult UpgradeMcp(int mcpId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult CompactContext(int desk);
    /// <summary>
    /// The hero of a solo studio runs to another computer. Whatever is done at a desk needs the hero to
    /// have arrived. Leaving a ticket in progress breaks its flow.
    /// </summary>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult GoTo(int desk);
    /// <summary>A short rest now instead of a long burnout later. In a solo studio the hero rests, whatever the desk, and the flow breaks.</summary>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult TakeBreak(int desk);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult FixTechDebt();
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult UseBoost(int boostId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult ResolveEvent(int eventId, bool payForIt);
    /// <summary>Only the release waits for this: the other goals pay by themselves.</summary>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult ClaimObjective(int objectiveId);

    /// <summary>
    /// Opens a fresh studio and starts a race against the rivals of the player's league. They are
    /// computed on each side from the same seed, so a race works without a network as well.
    /// </summary>
    /// <param name="approachId">The strategy, for the whole race.</param>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult StartRace(int approachId);
    /// <summary>Ends the race with the last place, in a room with the last one that is free.</summary>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult GiveUpRace();
    /// <summary>Stops the clock of the studio and its rivals. Nothing can be done in the race until <see cref="ResumeRace"/>. In a room there is a vote instead, <see cref="IRoomService.AskPause"/>.</summary>
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult PauseRace();
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult ResumeRace();

    /// <summary>A visit: anyone may look at any studio, nobody subscribes to it.</summary>
    [MetaMethod(Mode = ExecutionMode.Query, OpenAccess = true)] StudioView GetView();

    /// <summary>Helps a friend, online or not, and rewards the helper.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult HelpFriend(string friendId, int helpId);

    /// <summary>A loot box. The server's random keeps the prize secret until it is won.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] BenchmarkOutcome RunBenchmark();

    [MetaMethod(Mode = ExecutionMode.Notification)] void ReceiveHelp(string fromId, int helpId);

    // ── Rooms, see IRoomService ──

    /// <summary>Opens a room for friends and enters it. Its code is then in <see cref="StudioState.RoomCode"/>.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] Task<ActionResult> CreateRoom(int approachId);
    [MetaMethod(Mode = ExecutionMode.Server)] Task<ActionResult> JoinRoom(string code, int approachId);
    /// <summary>Into a room with strangers.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] Task<ActionResult> QuickMatch(int approachId);
    /// <summary>In the middle of a race this gives it up.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] Task<ActionResult> LeaveRoom();
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult InviteFriend(string friendId);
    [MetaMethod(Mode = ExecutionMode.Optimistic)] ActionResult ForgetInvite(string roomCode);

    [MetaMethod(Mode = ExecutionMode.Notification)] void ReceiveInvite(string fromId, string roomCode);
    /// <summary>The room gave the seat of a player who was silent for long to somebody else.</summary>
    [MetaMethod(Mode = ExecutionMode.Notification)] void LoseRoom(string roomCode);
    /// <summary>Opens a fresh studio, whatever the player was doing. It stands still until <paramref name="startsAt"/>.</summary>
    [MetaMethod(Mode = ExecutionMode.Notification)] void StartRoomRace(string roomCode, int roomRace, int approachId, long startsAt);
    [MetaMethod(Mode = ExecutionMode.Notification)] void SetRoomPause(string roomCode, int roomRace, long from, long to);
    /// <param name="ahead">How many reached it earlier.</param>
    [MetaMethod(Mode = ExecutionMode.Notification)] void ReachRoomMilestone(string roomCode, int roomRace, int milestone, int ahead);
    [MetaMethod(Mode = ExecutionMode.Notification)] void FinishRoomRace(string roomCode, int roomRace, int place);
}
