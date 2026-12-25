using System;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// What an entity has in memory that its store does not have yet, and whether it is time to write it
/// under the <see cref="PersistencePolicy"/>. It does not write by itself.
/// </summary>
internal sealed class EntityWriteSchedule
{
    private readonly TimeProvider _clock;
    private DateTimeOffset _writtenAt;
    private bool _migrated;

    public EntityWriteSchedule(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _writtenAt = _clock.GetUtcNow();
    }

    /// <summary>The state differs from the stored one.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>
    /// A write was due and has not succeeded yet. The effect of the call and its mark are in memory
    /// then, so a repeat is answered without running, and the write has to be finished first.
    /// </summary>
    public bool IsOwed { get; private set; }

    /// <summary>A migration ran for a call that failed: the store still has the state from before it.</summary>
    public bool HasUnwrittenMigration => _migrated;

    public int CallsSinceWrite { get; private set; }

    public void Changed() => IsDirty = true;

    /// <summary>
    /// A migration ran. If its call fails, nothing is written for it; the next successful call writes it
    /// at once, whatever the policy.
    /// </summary>
    public void Migrated() => _migrated = true;

    /// <summary>The state has to be written now, whatever the policy; if that fails, with the next chance.</summary>
    public void Owe()
    {
        IsOwed = true;
        IsDirty = true;
    }

    /// <summary>Counts a call that changed the state. Returns true when it must be written now.</summary>
    public bool CallCompleted(PersistencePolicy policy, ref bool force)
    {
        force |= _migrated | IsOwed;
        CallsSinceWrite++;
        IsDirty = true;
        return force || IsDue(policy);
    }

    public void Written()
    {
        _migrated = false;
        IsOwed = false;
        IsDirty = false;
        CallsSinceWrite = 0;
        _writtenAt = _clock.GetUtcNow();
    }

    private bool IsDue(PersistencePolicy policy) => policy.Mode switch
    {
        PersistenceMode.EveryNRequests => EnoughCalls(policy),
        PersistenceMode.EveryNMinutes => EnoughTime(policy),
        PersistenceMode.RequestsOrTime => EnoughCalls(policy) || EnoughTime(policy),
        PersistenceMode.OnDeactivationOnly => false,
        // Also the safe answer for an unknown mode.
        _ => true,
    };

    private bool EnoughCalls(PersistencePolicy policy) => CallsSinceWrite >= policy.RequestInterval;

    private bool EnoughTime(PersistencePolicy policy)
        => (_clock.GetUtcNow() - _writtenAt).TotalMinutes >= policy.TimeIntervalMinutes;
}
