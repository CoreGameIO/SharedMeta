using MemoryPack;
using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// Up to four people who race against each other, each in their own studio. All times are server time, and
/// everything that takes time (a countdown, a vote, a pause) is computed from them: the server has no timers.
/// </summary>
[MemoryPackable(GenerateType.VersionTolerant)]
[SharedState]
[EntityScope(EntityScope.Shared)]
public partial class RoomState : ISharedState
{
    /// <summary>Made by quick match: strangers may be sent here.</summary>
    [MemoryPackOrder(0)] public bool IsPublic { get; set; }
    [MemoryPackOrder(1)] public List<RoomMember> Members { get; set; } = new();
    /// <summary>Races started in this room.</summary>
    [MemoryPackOrder(2)] public int RaceNumber { get; set; }
    /// <summary>When quick match stops waiting for more people, 0 = it does not count yet.</summary>
    [MemoryPackOrder(3)] public long StartsAt { get; set; }
    /// <summary>Of the latest race. Those who left the room since are still here.</summary>
    [MemoryPackOrder(4)] public List<RoomRacer> Racers { get; set; } = new();

    /// <summary>Who asks for a pause, empty = nobody.</summary>
    [MemoryPackOrder(5)] public string PauseAskedBy { get; set; } = "";
    [MemoryPackOrder(6)] public long PauseAskedAt { get; set; }
    /// <summary>Who agrees to the pause that was asked for, or to go on when there is one.</summary>
    [MemoryPackOrder(7)] public List<string> Agreed { get; set; } = new();
    /// <summary>The latest pause, 0 = none in this race. It ends at <see cref="PauseTo"/> even if nobody comes back.</summary>
    [MemoryPackOrder(8)] public long PauseFrom { get; set; }
    [MemoryPackOrder(9)] public long PauseTo { get; set; }
    /// <summary>Who said no to the latest request, and when.</summary>
    [MemoryPackOrder(10)] public string PauseRefusedBy { get; set; } = "";
    [MemoryPackOrder(11)] public long PauseRefusedAt { get; set; }

    public RoomMember? Member(string playerId) => Members.Find(m => m.PlayerId == playerId);
    public RoomRacer? Racer(string playerId) => Racers.Find(r => r.PlayerId == playerId);
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class RoomMember
{
    [MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    [MemoryPackOrder(1)] public int ApproachId { get; set; }
    [MemoryPackOrder(2)] public bool IsReady { get; set; }
    /// <summary>Their page calls now and then; see <see cref="RoomRules.IsAway"/>.</summary>
    [MemoryPackOrder(3)] public long SeenAt { get; set; }
}

/// <summary>What the others see of a studio in the race. It arrives with every entry of the studio's log.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class RoomRacer
{
    [MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    [MemoryPackOrder(1)] public int ApproachId { get; set; }
    /// <summary>0 while they race.</summary>
    [MemoryPackOrder(2)] public int Place { get; set; }
    [MemoryPackOrder(3)] public bool Released { get; set; }
    /// <summary>How many of <see cref="TycoonConfig.Milestones"/> they reached.</summary>
    [MemoryPackOrder(4)] public int Milestones { get; set; }
    [MemoryPackOrder(5)] public int PausesUsed { get; set; }
    /// <summary>Null until the studio does something.</summary>
    [MemoryPackOrder(6)] public StudioView? View { get; set; }
    [MemoryPackOrder(7)] public List<LogEntry> Log { get; set; } = new();
}

/// <summary>A stretch of server time that does not count for a studio: a countdown or a pause of its room.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class Hold
{
    [MemoryPackOrder(0)] public long From { get; set; }
    [MemoryPackOrder(1)] public long To { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class RoomInvite
{
    [MemoryPackOrder(0)] public string FromId { get; set; } = "";
    [MemoryPackOrder(1)] public string RoomCode { get; set; } = "";
    /// <summary>Server time.</summary>
    [MemoryPackOrder(2)] public long At { get; set; }
}

/// <summary>The rooms where quick match can still send somebody. One for all players.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
[SharedState]
[EntityScope(EntityScope.Global)]
public partial class RoomDirectoryState : ISharedState
{
    [MemoryPackOrder(0)] public List<OpenRoom> Rooms { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class OpenRoom
{
    [MemoryPackOrder(0)] public string Code { get; set; } = "";
    [MemoryPackOrder(1)] public int Seats { get; set; }
    /// <summary>Server time of the latest news from the room.</summary>
    [MemoryPackOrder(2)] public long At { get; set; }
}
