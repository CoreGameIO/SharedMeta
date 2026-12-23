namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Options for EntityGrain behavior.
/// </summary>
public class EntityGrainOptions
{
    /// <summary>
    /// How long a subscriber entry survives without activity before reactivation prunes it.
    /// Activity is the player's own calls, and every graceful deactivation stamps all subscribers
    /// as active — so this removes entries left behind by a crash, not the live subscribers of an
    /// entity that went idle.
    /// </summary>
    public TimeSpan SubscriberTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Controls when EntityGrain persists state to storage.
    /// Methods marked with [MetaMethod(ForcePersist = true)] always persist regardless of this policy.
    /// Default: EveryCall (save after every request, fully backward compatible).
    /// </summary>
    public PersistencePolicy PersistencePolicy { get; set; } = PersistencePolicy.EveryCall();

    /// <summary>
    /// Who gets deep desync detection on this silo. Default <see cref="Grains.DeepDesyncMode.PerPlayer"/>
    /// — off for everyone until a player is flagged for it.
    /// <para>
    /// This does not substitute for <c>[MetaServiceImpl(..., DeepDesync = true)]</c>. The attribute
    /// is what makes a service capable of reporting at all; this decides who the capability is
    /// turned on for. Neither one alone produces a report.
    /// </para>
    /// </summary>
    public DeepDesyncMode DeepDesyncMode { get; set; } = DeepDesyncMode.PerPlayer;

    /// <summary>
    /// Seed factory for fresh random streams. Invoked once per stream when an entity activates
    /// without persisted random bytes (first activation, or a [NamedRandom] slot that shifted
    /// position). Arguments: <c>(entityId, streamName)</c> where <c>streamName</c> is one of
    /// <c>"server"</c> / <c>"optimistic"</c> / a <c>[NamedRandom]</c> name.
    /// <para>
    /// Default (null) → deterministic <c>"{entityId}:{streamName}"</c> seed. Set to mix in
    /// non-deterministic entropy (e.g. <c>DateTime.UtcNow.Ticks</c>, <c>Random.Shared</c>) when
    /// you want fresh entities recreated under the same id (profile reset, recycled expedition
    /// id) to produce different streams.
    /// </para>
    /// <para>
    /// <b>Replay-safe:</b> the seed is consumed locally on the server and never sent over the
    /// wire — clients receive the post-seed <c>MetaRandom</c> internal state via the subscribe
    /// snapshot, so optimistic execution and replay continue to work without any seed knowledge.
    /// </para>
    /// </summary>
    public System.Func<string, string, string>? FreshRandomSeedFactory { get; set; }

    /// <summary>
    /// How long a <see cref="Core.EntityScope.Shared"/> or <see cref="Core.EntityScope.Global"/>
    /// entity remembers a player's last applied idempotent call (<c>[MetaMethod(Idempotent = true)]</c>).
    /// Default: 2 hours.
    /// </summary>
    public TimeSpan IdempotencyMarkRetention { get; set; } = TimeSpan.FromHours(2);

    /// <summary>
    /// How long an <see cref="Core.EntityScope.Private"/> entity remembers its owner's last applied
    /// idempotent call. Default <c>null</c> means no time-based expiry: a Private entity holds
    /// one owner slot with at most <see cref="AppliedCallMarks.MaxInstancesPerPlayer"/> client
    /// instances (~32 bytes each), so keeping it indefinitely prevents duplicate execution when a
    /// client replays a multi-day disk WAL after an applied-but-reply-lost crash.
    /// </summary>
    public TimeSpan? PrivateIdempotencyMarkRetention { get; set; }

    /// <summary>
    /// Players whose idempotency marks one entity keeps; the least recently active are dropped past
    /// it. Each mark is written with the entity's state on every save, so this bounds that cost on
    /// shared entities. A private entity holds one.
    /// </summary>
    public int IdempotencyMaxCallers { get; set; } = 256;

    /// <summary>
    /// Inside a client's <c>Idempotent</c> call: how long this entity asks another one again when it
    /// gives no answer (lost silo, failed state write). The entity handles nothing else meanwhile.
    /// After this the call fails, and the entities it already changed stay changed.
    /// Long enough for Orleans to notice a lost silo and place its grains elsewhere; keep it well below
    /// the Orleans response timeout (30 s), after which nobody waits for this entity's answer. The other
    /// entity is asked at least twice, even when the first answer takes longer than this to fail;
    /// <see cref="TimeSpan.Zero"/> turns the repeats off.
    /// Default: 12 seconds.
    /// </summary>
    public TimeSpan UnansweredCrossCallTimeout { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Optional cluster-wide upper bound on <c>[OfflineReplay(MaxWindowSeconds = ...)]</c>.
    /// Default <c>null</c> honors the attribute's declared window. Set to <see cref="TimeSpan.Zero"/>
    /// as an emergency kill switch to disable historical offline timestamps without rebuilding.
    /// </summary>
    public TimeSpan? MaxOfflineReplayWindowCap { get; set; }

    internal static long ComputeEffectiveOfflineWindowTicks(int attributeWindowSeconds, TimeSpan? cap)
    {
        if (attributeWindowSeconds <= 0) return 0;
        long ticks = TimeSpan.FromSeconds(attributeWindowSeconds).Ticks;
        if (cap.HasValue)
        {
            if (cap.Value <= TimeSpan.Zero) return 0;
            if (cap.Value.Ticks < ticks) ticks = cap.Value.Ticks;
        }
        return ticks;
    }
}
