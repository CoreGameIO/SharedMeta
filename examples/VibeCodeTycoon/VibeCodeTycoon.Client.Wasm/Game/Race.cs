using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Game;

/// <summary>
/// One of the studios of a race: the player's own, that of a <see cref="Rival"/>, or in a room that of another
/// <see cref="Person"/>.
/// </summary>
/// <param name="Now">By the clock of this studio.</param>
public sealed record Team(RivalDef? Rival, StudioState Studio, string Color, long Now = 0)
{
    public string? Person { get; init; }
    /// <summary>Picks the picture of a person, from 1.</summary>
    public int Seat { get; init; }
    public bool IsPlayer => Rival == null && Person == null;
    public string Key => Rival?.Key ?? (Person != null ? "@" + Person : "you");
    public bool GaveUp => Studio.Race is { Place: > 0 } && ReleasedAfter == null;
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
    /// <summary>Null in a room.</summary>
    public LeagueDef? League { get; }
    public int Seconds { get; }

    public RaceView(StudioState studio, TycoonConfig config, long now)
    {
        var race = studio.Race;
        League = config.League(race.League)!;
        Seconds = (int)Math.Max(0, (race.EndedAt == 0 ? now : race.EndedAt) - race.StartedAt);
        // After the race the rivals finish theirs, to show by how much it was won or lost.
        var track = race.IsRunning ? RaceTrack.Of(studio, config, now) : RaceTrack.Finished(studio, config);
        Teams = track.Rivals.Select(r => new Team(r.Def, r.State, r.Def.Color, now)).Prepend(new Team(null, studio, PlayerColor, now)).ToList();
    }

    /// <summary>A race with people. What is known of the others comes from the room.</summary>
    /// <param name="room">Null when it is not known: without a network after a reload.</param>
    public RaceView(StudioState studio, TycoonConfig config, long now, RoomState? room, string playerId)
    {
        var race = studio.Race;
        Seconds = (int)Math.Max(0, (race.EndedAt == 0 ? now : race.EndedAt) - race.StartedAt);
        var colors = config.Rooms.PlayerColors;
        // The race goes on for the others when this studio is done.
        var sinceStart = now - race.StartedAt;
        Teams = (room?.Racers ?? []).Where(r => r.PlayerId != playerId)
            .Select((r, i) => new Team(null, StudioOf(r), colors[i % colors.Length], ClockOf(r, sinceStart)) { Person = r.PlayerId, Seat = i + 1 })
            .Prepend(new Team(null, studio, PlayerColor, now)).ToList();
    }

    // All studios of a room started together and stop together, so their races are at the same second.
    private static long ClockOf(RoomRacer racer, long sinceStart)
        => racer is { View: { } view, Log.Count: > 0 } ? view.Now - racer.Log[^1].At + sinceStart : sinceStart;

    private static StudioState StudioOf(RoomRacer racer)
    {
        var view = racer.View ?? new StudioView();
        return new StudioState
        {
            Cash = view.Cash,
            Tokens = view.Tokens,
            TechDebt = view.TechDebt,
            Features = view.Features,
            Desks = view.Desks,
            Mcps = view.Mcps,
            SkillBuffUntil = view.SkillBuffUntil,
            Hero = view.Hero,
            Race = new RaceState { Number = 1, ApproachId = racer.ApproachId, TokensSpent = view.TokensSpent, Log = racer.Log, Place = racer.Place },
        };
    }

    /// <summary>Those who released, in that order, then the rest by features. A tie goes to the rival.</summary>
    public IEnumerable<Team> Standings => League == null ? RoomStandings : Teams
        .OrderBy(t => t.ReleasedAfter ?? int.MaxValue).ThenBy(t => t.ReleasedAfter != null && t.IsPlayer).ThenByDescending(t => t.Studio.Features);

    // The room gives the places, by its own order of events.
    private IEnumerable<Team> RoomStandings => Teams
        .OrderBy(t => t.GaveUp ? 2 : t.Studio.Race.Place > 0 ? 0 : 1).ThenBy(t => t.Studio.Race.Place).ThenByDescending(t => t.Studio.Features);
}
