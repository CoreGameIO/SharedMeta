using MemoryPack;
using MessagePack;
using Orleans;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Per player, the highest idempotent call an entity applied from each of the player's recent
/// client instances: one slot keyed by the server-set caller id, holding a call counter per instance.
/// </summary>
/// <remarks>
/// One number per instance is enough because a client's calls to one entity are applied in counter
/// order — the session's ordering buffer serialises them, and a resend after a lost session replays
/// the queue in counter order. Several instances are kept because a client with a persisted offline
/// queue resends under its old instance id after a restart, possibly after the player has played on
/// another device. The instance id is client-supplied, so their number is bounded per player and a
/// client can evict only its own player's marks.
/// <para>
/// An idempotent call that reaches other entities changes each of them in a separate write, so a
/// crash can leave a target changed and the called entity not. The target therefore also keeps what
/// the instance's latest such call got from it, and a repeat gets the same answers without running
/// anything. The latest call is enough: a session finishes one call on every entity before it starts
/// the next.
/// </para>
/// </remarks>
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public sealed partial class AppliedCallMarks
{
    /// <summary>Client instances remembered per player; the least recently active is dropped past it.</summary>
    public const int MaxInstancesPerPlayer = 8;

    /// <summary>By the server-set caller id.</summary>
    [Id(0), Key(0), MemoryPackOrder(0)] public Dictionary<string, PlayerCallMarks> Players { get; set; } = new();

    public enum CrossCallMatch
    {
        /// <summary>Not answered yet: run it.</summary>
        None,
        /// <summary>Answered before: return the recorded result.</summary>
        Repeat,
        /// <summary>The same place in the call tree asked something else the first time.</summary>
        Diverged,
    }

    /// <summary>The call was applied here and its mark is still kept.</summary>
    public bool IsApplied(string playerId, Guid clientInstanceId, long counter, long nowTicks, TimeSpan? retention)
        => counter > 0 && AppliedCounter(playerId, clientInstanceId, nowTicks, retention) >= counter;

    /// <summary>
    /// Highest applied counter of this client instance, or 0 (none, expired, unknown instance).
    /// When <paramref name="retention"/> is <c>null</c>, marks do not expire by age (used for
    /// single-owner <c>EntityScope.Private</c> entities).
    /// </summary>
    public long AppliedCounter(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
        => clientInstanceId == Guid.Empty ? 0 : FindLive(playerId, clientInstanceId, nowTicks, retention)?.HighestCounter ?? 0;

    /// <summary>
    /// Highest effective <c>ServerTimeTicks</c> of client-originated calls by this player, or 0
    /// when none has been recorded. Shared by all the player's instances so a new instance id cannot
    /// rewind time backwards.
    /// </summary>
    public long LastClientTimeTicks(string playerId)
        => Players.TryGetValue(playerId, out var player) ? player.LastClientTimeTicks : 0;

    /// <summary>
    /// Records an applied call. A new instance id (restarted client, another device) counts from
    /// its own zero and leaves the marks of the player's other recent instances in place.
    /// </summary>
    public void Record(
        string playerId,
        Guid clientInstanceId,
        long counter,
        long nowTicks,
        TimeSpan? retention,
        int maxCallers,
        long clientTimeTicks = 0)
        => RecordInstance(playerId, clientInstanceId, counter, nowTicks, retention, maxCallers, clientTimeTicks);

    private ClientInstanceMark RecordInstance(
        string playerId, Guid clientInstanceId, long counter, long nowTicks, TimeSpan? retention, int maxCallers,
        long clientTimeTicks)
    {
        if (!Players.TryGetValue(playerId, out var player))
            Players[playerId] = player = new PlayerCallMarks();

        var instance = Find(player, clientInstanceId);
        if (instance != null)
        {
            // An expired mark is reported to the client as none, so the client may count from there
            // again: brought back to life, it would pass new calls for applied ones.
            if (IsExpired(instance.LastAppliedTicks, nowTicks, retention))
            {
                instance.HighestCounter = 0;
                instance.CrossCalls = null;
            }
            if (counter > instance.HighestCounter) instance.HighestCounter = counter;
            instance.LastAppliedTicks = nowTicks;
            RemoveExpired(player.Instances, nowTicks, retention);
        }
        else
        {
            RemoveExpired(player.Instances, nowTicks, retention);
            if (player.Instances.Count >= MaxInstancesPerPlayer)
                player.Instances.RemoveAt(LeastRecentlyActive(player.Instances));
            instance = new ClientInstanceMark
            {
                Id = clientInstanceId,
                HighestCounter = counter,
                LastAppliedTicks = nowTicks,
            };
            player.Instances.Add(instance);
        }

        player.LastAppliedTicks = nowTicks;
        if (clientTimeTicks > player.LastClientTimeTicks) player.LastClientTimeTicks = clientTimeTicks;
        EvictPastTheCap(nowTicks, retention, maxCallers);
        return instance;
    }

    /// <summary>
    /// Looks up the answer this entity already gave at <paramref name="path"/> inside the player's
    /// idempotent call <paramref name="outerCounter"/>.
    /// </summary>
    public CrossCallMatch FindCrossCall(
        string playerId, Guid clientInstanceId, long outerCounter, string path, ushort methodId, uint argsCrc,
        long nowTicks, TimeSpan? retention, out CrossCallAnswer? answer)
    {
        answer = FindLive(playerId, clientInstanceId, nowTicks, retention)?.CrossCalls is { } kept && kept.OuterCounter == outerCounter
            ? kept.Answers.Find(a => a.Path == path)
            : null;
        if (answer == null) return CrossCallMatch.None;
        return answer.MethodId == methodId && answer.ArgsCrc == argsCrc ? CrossCallMatch.Repeat : CrossCallMatch.Diverged;
    }

    /// <summary>
    /// The answers this entity gave inside the client instance's latest idempotent call that reached
    /// it from another entity, or null (none, expired, unknown instance).
    /// </summary>
    public AppliedCrossCalls? LatestCrossCalls(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
    {
        if (FindLive(playerId, clientInstanceId, nowTicks, retention)?.CrossCalls is not { } kept) return null;
        return new AppliedCrossCalls
        {
            CallCounter = kept.OuterCounter,
            Calls = kept.Answers.ConvertAll(a => new AppliedCrossCall
            {
                Path = a.Path,
                MethodId = a.MethodId,
                ArgsCrc = a.ArgsCrc,
                // A copy: inside one silo Orleans hands an [Immutable] answer over as it is.
                ResultBytes = a.ResultBytes.ToArray(),
            }),
        };
    }

    /// <summary>
    /// Keeps the answer given inside the player's idempotent call <paramref name="outerCounter"/>,
    /// dropping those of the instance's earlier calls. An answer to an older call than the kept one
    /// (a one-way call that arrived late) is not kept.
    /// </summary>
    public void RecordCrossCall(
        string playerId, Guid clientInstanceId, long outerCounter, CrossCallAnswer answer,
        long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (FindLive(playerId, clientInstanceId, nowTicks, retention)?.CrossCalls is { } kept && kept.OuterCounter > outerCounter) return;

        // Counter 0 adds the instance without claiming that a direct call was applied.
        var instance = RecordInstance(playerId, clientInstanceId, 0, nowTicks, retention, maxCallers, clientTimeTicks: 0);
        if (instance.CrossCalls == null || instance.CrossCalls.OuterCounter != outerCounter)
            instance.CrossCalls = new CrossCallAnswers { OuterCounter = outerCounter };
        instance.CrossCalls.Answers.RemoveAll(a => a.Path == answer.Path);
        instance.CrossCalls.Answers.Add(answer);
    }

    /// <summary>
    /// Advances the player's latest client time for a call that is not idempotent, without altering
    /// their idempotency counters.
    /// </summary>
    public void RecordClientTime(string playerId, long clientTimeTicks, long nowTicks, TimeSpan? retention, int maxCallers)
    {
        if (clientTimeTicks <= 0) return;
        if (Players.TryGetValue(playerId, out var player))
        {
            // LastAppliedTicks stays: past the cap, players with older idempotent calls go first, and this
            // one must not push out a player whose call can still be repeated.
            if (clientTimeTicks > player.LastClientTimeTicks) player.LastClientTimeTicks = clientTimeTicks;
            return;
        }

        Players[playerId] = new PlayerCallMarks { LastClientTimeTicks = clientTimeTicks, LastAppliedTicks = nowTicks };
        EvictPastTheCap(nowTicks, retention, maxCallers);
    }

    private ClientInstanceMark? FindLive(string playerId, Guid clientInstanceId, long nowTicks, TimeSpan? retention)
        => Players.TryGetValue(playerId, out var player) && Find(player, clientInstanceId) is { } instance
           && !IsExpired(instance.LastAppliedTicks, nowTicks, retention)
            ? instance
            : null;

    private static ClientInstanceMark? Find(PlayerCallMarks player, Guid clientInstanceId)
    {
        foreach (var instance in player.Instances)
            if (instance.Id == clientInstanceId) return instance;
        return null;
    }

    // A loop, not RemoveAll: its lambda would allocate on every idempotent call.
    private static void RemoveExpired(List<ClientInstanceMark> instances, long nowTicks, TimeSpan? retention)
    {
        for (int i = instances.Count - 1; i >= 0; i--)
            if (IsExpired(instances[i].LastAppliedTicks, nowTicks, retention)) instances.RemoveAt(i);
    }

    private static int LeastRecentlyActive(List<ClientInstanceMark> instances)
    {
        var oldest = 0;
        for (int i = 1; i < instances.Count; i++)
            if (instances[i].LastAppliedTicks < instances[oldest].LastAppliedTicks) oldest = i;
        return oldest;
    }

    private static bool IsExpired(long lastAppliedTicks, long nowTicks, TimeSpan? retention)
        => retention.HasValue && nowTicks - lastAppliedTicks > retention.Value.Ticks;

    // Scans only past the cap: a hot shared entity is called often.
    private void EvictPastTheCap(long nowTicks, TimeSpan? retention, int maxCallers)
    {
        maxCallers = Math.Max(1, maxCallers);
        if (Players.Count <= maxCallers) return;
        if (retention.HasValue)
        {
            foreach (var playerId in Players
                         .Where(kv => IsExpired(kv.Value.LastAppliedTicks, nowTicks, retention))
                         .Select(kv => kv.Key).ToList())
                Players.Remove(playerId);
        }

        var excess = Players.Count - maxCallers;
        if (excess <= 0) return;
        foreach (var playerId in Players.OrderBy(kv => kv.Value.LastAppliedTicks).Take(excess).Select(kv => kv.Key).ToList())
            Players.Remove(playerId);
    }
}
