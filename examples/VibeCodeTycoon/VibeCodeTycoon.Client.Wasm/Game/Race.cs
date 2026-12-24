using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Game;

/// <summary>One of the four studios of a race; <see cref="Rival"/> is null for the player's own.</summary>
public sealed record Team(RivalDef? Rival, StudioState Studio, string Color)
{
    public bool IsPlayer => Rival == null;
    public string Key => Rival?.Key ?? "you";
    public List<LogEntry> Log => Studio.Race.Log;
    /// <summary>Seconds from the start to the release, null when there was none.</summary>
    public int? ReleasedAfter => Log.Find(e => e.Kind == LogKind.Release)?.At;
    public int FeaturesAt(int second) => Log.FindLast(e => e.At <= second)?.Features ?? 0;

    public static bool IsDecision(LogEntry e) => e.Kind is not (LogKind.Merge or LogKind.Objective or LogKind.Milestone or LogKind.Release or LogKind.Break);
    // Compacting and paying debts only give back what was lost before, so they are never the best.
    public LogEntry? BestDecision => Log.Where(e => IsDecision(e) && ChangePct(e) >= 5 && e.Kind is not (LogKind.Compact or LogKind.FixDebt)).MaxBy(e => e.PaceAfter - e.PaceBefore);
    public LogEntry? WorstDecision => Log.Where(e => IsDecision(e) && ChangePct(e) <= -5).MinBy(e => e.PaceAfter - e.PaceBefore);

    /// <summary>What a decision did to the speed of the studio.</summary>
    public static int ChangePct(LogEntry e) => e.PaceBefore > 0 ? (e.PaceAfter - e.PaceBefore) * 100 / e.PaceBefore : 0;
}

/// <summary>What the page shows of the race. The rivals come from <see cref="RaceTrack"/>, network or not.</summary>
public sealed class RaceView
{
    private const string PlayerColor = "#1E242B";

    /// <summary>The player first, then the rivals in the order of their league.</summary>
    public IReadOnlyList<Team> Teams { get; }
    public LeagueDef League { get; }
    public int Seconds { get; }

    public RaceView(StudioState studio, TycoonConfig config, long now)
    {
        var race = studio.Race;
        League = config.League(race.League)!;
        Seconds = (int)Math.Max(0, (race.IsRunning ? now : race.EndedAt) - race.StartedAt);
        // After the race the rivals finish theirs, to show by how much it was won or lost.
        var track = race.IsRunning ? RaceTrack.Of(studio, config, now) : RaceTrack.Finished(studio, config);
        Teams = track.Rivals.Select(r => new Team(r.Def, r.State, r.Def.Color)).Prepend(new Team(null, studio, PlayerColor)).ToList();
    }

    /// <summary>Those who released, in that order, then the rest by features. A tie goes to the rival.</summary>
    public IEnumerable<Team> Standings => Teams
        .OrderBy(t => t.ReleasedAfter ?? int.MaxValue).ThenBy(t => t.ReleasedAfter != null && t.IsPlayer).ThenByDescending(t => t.Studio.Features);
}
