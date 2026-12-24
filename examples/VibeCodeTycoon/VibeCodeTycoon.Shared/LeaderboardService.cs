using MemoryPack;
using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>What it took to build the product: one release of a player or of a rival.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class RaceResult
{
    /// <summary>Empty for a rival.</summary>
    [MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    /// <summary>0 for a player.</summary>
    [MemoryPackOrder(1)] public int RivalId { get; set; }
    [MemoryPackOrder(2)] public int ApproachId { get; set; }
    [MemoryPackOrder(3)] public int League { get; set; }
    /// <summary>From the start of the race to the release. The page shows a minute as an hour of work.</summary>
    [MemoryPackOrder(4)] public int Seconds { get; set; }
    [MemoryPackOrder(5)] public int TokensSpent { get; set; }
    [MemoryPackOrder(6)] public long ReleasedAt { get; set; }

    public static RaceResult Of(StudioState studio, string playerId, int rivalId) => new()
    {
        PlayerId = playerId,
        RivalId = rivalId,
        ApproachId = studio.Race.ApproachId,
        League = studio.Race.League,
        Seconds = (int)(studio.ReleasedAt - studio.Race.StartedAt),
        TokensSpent = studio.Race.TokensSpent,
        ReleasedAt = studio.ReleasedAt,
    };

    public bool IsSameTeam(RaceResult other) => PlayerId == other.PlayerId && RivalId == other.RivalId;
}

public enum LeaderboardOrder
{
    Hours = 0,
    Tokens = 1,
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class LeaderboardRow
{
    [MemoryPackOrder(0)] public int Rank { get; set; }
    [MemoryPackOrder(1)] public RaceResult Result { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class LeaderboardView
{
    [MemoryPackOrder(0)] public List<LeaderboardRow> Top { get; set; } = new();
    /// <summary>The player's own best when it is below the top.</summary>
    [MemoryPackOrder(1)] public LeaderboardRow? Mine { get; set; }
}

/// <summary>One for all players. Each list has the best release of every team with every strategy, best first.</summary>
[MemoryPackable(GenerateType.VersionTolerant)]
[SharedState]
[EntityScope(EntityScope.Global)]
public partial class LeaderboardState : ISharedState
{
    [MemoryPackOrder(0)] public List<RaceResult> ByHours { get; set; } = new();
    [MemoryPackOrder(1)] public List<RaceResult> ByTokens { get; set; } = new();
}

/// <summary>Players only read it. The results come from their studios, on the server.</summary>
[MetaService(StateType = typeof(LeaderboardState), AccessPolicy = EntityAccessPolicy.Open)]
public interface ILeaderboardService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Notification)] void Submit(List<RaceResult> results);

    /// <param name="approachId">0 = all strategies.</param>
    /// <param name="playerId">Whose own place to add.</param>
    [MetaMethod(Mode = ExecutionMode.Query, OpenAccess = true)] LeaderboardView GetTop(LeaderboardOrder order, int approachId, string playerId);
}

[MetaServiceImpl(typeof(ILeaderboardService), typeof(LeaderboardState))]
public partial class LeaderboardService : ILeaderboardService
{
    /// <summary>The only leaderboard there is.</summary>
    public const string EntityId = "world";

    private const int Kept = 1_000;
    private const int Shown = 10;

    // The same result can come twice after a crash of the server. It is then no better than itself.
    public void Submit(List<RaceResult> results)
    {
        foreach (var result in results)
        {
            Place(State.ByHours, result, r => (r.Seconds, r.TokensSpent));
            Place(State.ByTokens, result, r => (r.TokensSpent, r.Seconds));
        }
    }

    private static void Place(List<RaceResult> list, RaceResult result, Func<RaceResult, (int, int)> cost)
    {
        var old = list.FindIndex(r => r.IsSameTeam(result) && r.ApproachId == result.ApproachId);
        if (old >= 0)
        {
            if (cost(list[old]).CompareTo(cost(result)) <= 0) return;
            list.RemoveAt(old);
        }
        var index = list.FindIndex(r => cost(r).CompareTo(cost(result)) > 0);
        list.Insert(index < 0 ? list.Count : index, result);
        if (list.Count > Kept) list.RemoveAt(Kept);
    }

    public LeaderboardView GetTop(LeaderboardOrder order, int approachId, string playerId)
    {
        var rows = (order == LeaderboardOrder.Tokens ? State.ByTokens : State.ByHours)
            .Where(r => approachId == 0 || r.ApproachId == approachId)
            .Select((r, i) => new LeaderboardRow { Rank = i + 1, Result = r })
            .ToList();
        var mine = rows.Find(r => r.Result.RivalId == 0 && r.Result.PlayerId == playerId);
        return new LeaderboardView { Top = rows.Take(Shown).ToList(), Mine = mine is { Rank: > Shown } ? mine : null };
    }
}
