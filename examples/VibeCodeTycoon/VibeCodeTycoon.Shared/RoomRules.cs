using SharedMeta.Core;
using SharedMeta.Core.Random;

namespace VibeCodeTycoon.Shared;

/// <summary>Questions about a room that its service and the page both ask. Times are server time.</summary>
public static class RoomRules
{
    public const int MinPlayers = 2;
    public const int MaxPlayers = 4;
    /// <summary>The page calls <see cref="IRoomService.StayHere"/> this often. Browsers slow a hidden page down to once a minute.</summary>
    public const int HeartbeatSec = 20;
    /// <summary>Silent for longer than this: nobody waits for their vote.</summary>
    public const int AwaySec = 80;
    /// <summary>Silent for longer than this, a stranger gives the seat up. A friend may have gone to send the link.</summary>
    private const int FriendSeatSec = 15 * 60;

    private const string Letters = "abcdefghjkmnpqrstuvwxyz23456789"; // none that look alike
    private const int CodeLength = 5;

    /// <summary>The entity of a room. A colon cannot be in a player id.</summary>
    public static string EntityId(string code) => "room:" + code;
    public static bool IsValidCode(string? code) => code is { Length: CodeLength } && code.All(Letters.Contains);
    public static string NewCode(IMetaRandom random)
    {
        var code = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++) code[i] = Letters[random.Next(Letters.Length)];
        return new string(code);
    }

    public static bool IsAway(RoomMember m, long now) => now - m.SeenAt > AwaySec;
    public static bool HasLostSeat(RoomState room, RoomMember m, long now) => now - m.SeenAt > (room.IsPublic ? AwaySec : FriendSeatSec);

    /// <summary>Races on and is here to be asked.</summary>
    public static bool HasVote(RoomState room, RoomRacer racer, long now)
        => racer.Place == 0 && room.Member(racer.PlayerId) is { } member && !IsAway(member, now);

    /// <summary>A race whose last racers went away does not keep the others from the next one.</summary>
    public static bool IsRacing(RoomState room, long now) => room.Racers.Any(r => HasVote(room, r, now));

    public static bool IsPauseAsked(RoomState room, TycoonConfig c, long now)
        => room.PauseAskedBy != "" && now - room.PauseAskedAt <= c.Rooms.PauseAnswerSec;

    /// <summary>A pause is on, or about to begin.</summary>
    public static bool IsPauseSet(RoomState room, long now) => now < room.PauseTo;

    public static int PausesLeft(RoomRacer racer, TycoonConfig c)
        => c.Rooms.PausesPerPlayer == 0 ? int.MaxValue : Math.Max(0, c.Rooms.PausesPerPlayer - racer.PausesUsed);
}
