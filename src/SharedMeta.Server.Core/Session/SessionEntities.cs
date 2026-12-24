using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Server.Core.Session;

/// <param name="ClientVersion">With the hash, what the entity needs to register the player again.</param>
internal readonly record struct EntitySubscription(
    string EntityId, string StateTypeName, IEntityGrainBase Grain, string? ClientVersion, ulong ClientSignatureHash);

/// <summary>An answer that waits for changes made to its entity before the call.</summary>
internal readonly record struct HeldAnswer(long RequestId, RpcCall Call, EntityCallResult Result);

internal enum BroadcastPlace { Next, Ahead, Repeated }

/// <summary>
/// The entities the client of one session follows, and the order in which it hears of their changes:
/// by the entity's own sequence numbers, without a gap, broadcasts and answers alike.
/// </summary>
/// <remarks>
/// Every method that can move an entity on appends all that is due to the given list, so between two
/// calls nothing is held that could go out. An entity is addressed by its id and its state type: one id
/// is often used for several state types, the player's own id above all.
/// </remarks>
internal sealed class SessionEntities
{
    private sealed class Entity
    {
        public required string Id { get; init; }
        public required ushort StateTypeId { get; init; }
        // Null until the first snapshot arrives.
        public EntitySubscription? Subscription;
        public long KnownSequence;
        // Null for a number taken by a cross-entity call the client learns of from the answer to its
        // own: nothing to send, but the ones behind it must not wait for it.
        public readonly SortedDictionary<long, EntityBroadcast?> Held = new();
        public List<HeldAnswer>? Answers;
        // Until the snapshot is here nobody knows which broadcasts it contains, so all are held.
        public int SnapshotsAsked;
    }

    private readonly Dictionary<(string EntityId, string StateTypeName), Entity> _entities = new();
    private readonly Func<string, ushort> _stateTypeId;
    private int _heldAnswers;

    public SessionEntities(Func<string, ushort> stateTypeId) => _stateTypeId = stateTypeId;

    public IEnumerable<EntitySubscription> Subscriptions
        => _entities.Values.Where(e => e.Subscription != null).Select(e => e.Subscription!.Value);

    public bool TryGetSubscription(string entityId, string stateTypeName, out EntitySubscription subscription)
    {
        var found = Find(entityId, stateTypeName)?.Subscription;
        subscription = found.GetValueOrDefault();
        return found != null;
    }

    /// <summary>The state type followed under this id, when there is exactly one.</summary>
    public string? OnlyStateTypeOf(string entityId)
    {
        string? only = null;
        foreach (var subscription in Subscriptions)
        {
            if (subscription.EntityId != entityId) continue;
            if (only != null) return null;
            only = subscription.StateTypeName;
        }
        return only;
    }

    /// <summary>The entity starts to send before its snapshot arrives, so one asked for counts.</summary>
    public bool IsFollowed(string entityId, string stateTypeName) => Find(entityId, stateTypeName) != null;

    public long KnownSequence(string entityId, string stateTypeName) => Find(entityId, stateTypeName)?.KnownSequence ?? 0;

    public bool IsAnswerHeld(long requestId)
        => _heldAnswers > 0 && _entities.Values.Any(e => e.Answers != null && e.Answers.Exists(a => a.RequestId == requestId));

    // ── Snapshots ────────────────────────────────────────────────────────

    /// <summary>Pair with <see cref="AdoptSnapshot"/> or <see cref="AbandonSnapshot"/>.</summary>
    public void AskForSnapshot(string entityId, string stateTypeName)
    {
        if (Find(entityId, stateTypeName) is not { } entity)
            _entities[(entityId, stateTypeName)] = entity = new Entity { Id = entityId, StateTypeId = _stateTypeId(stateTypeName) };
        entity.SnapshotsAsked++;
    }

    public void AbandonSnapshot(string entityId, string stateTypeName, List<SessionOp> due)
    {
        if (Find(entityId, stateTypeName) is not { } entity) return;
        entity.SnapshotsAsked--;
        if (entity.SnapshotsAsked > 0) return;
        if (entity.Subscription == null) _entities.Remove((entityId, stateTypeName));
        else Release(entity, due);
    }

    public void AdoptSnapshot(in EntitySubscription subscription, long sequence, List<SessionOp> due)
    {
        if (Find(subscription.EntityId, subscription.StateTypeName) is not { } entity) return;
        entity.SnapshotsAsked--;
        entity.Subscription = subscription;
        // Never back: a later snapshot of the entity may have moved it on already.
        entity.KnownSequence = Math.Max(entity.KnownSequence, sequence);
        Release(entity, due);
    }

    // ── Changes ──────────────────────────────────────────────────────────

    public BroadcastPlace TakeBroadcast(string entityId, string stateTypeName, EntityBroadcast broadcast, long sequence, List<SessionOp> due)
    {
        if (Find(entityId, stateTypeName) is not { } entity || sequence <= entity.KnownSequence)
            return BroadcastPlace.Repeated;
        if (entity.SnapshotsAsked > 0 || sequence > entity.KnownSequence + 1)
        {
            entity.Held[sequence] = broadcast;
            return BroadcastPlace.Ahead;
        }
        entity.KnownSequence = sequence;
        due.Add(ToOp(entity, broadcast, sequence));
        Release(entity, due);
        return BroadcastPlace.Next;
    }

    /// <summary>
    /// A cross-entity call inside a CrossOptimistic one took this number. The client applies it with the
    /// answer to its own call, so the entity does not send it. Others may have changed the entity just
    /// before, and their broadcasts are still on the way.
    /// </summary>
    public void TakeCrossCall(string entityId, string stateTypeName, long sequence, List<SessionOp> due)
    {
        if (Find(entityId, stateTypeName) is not { } entity || sequence <= entity.KnownSequence) return;
        entity.Held[sequence] = null;
        Release(entity, due);
    }

    /// <summary>Only for a followed entity: there is nowhere else to keep the answer.</summary>
    /// <returns>False when the answer has to wait for earlier changes.</returns>
    public bool TakeAnswer(string entityId, string stateTypeName, in HeldAnswer answer, List<SessionOp> due)
    {
        var entity = _entities[(entityId, stateTypeName)];
        (entity.Answers ??= new List<HeldAnswer>(1)).Add(answer);
        _heldAnswers++;
        Release(entity, due);
        return entity.KnownSequence >= answer.Result.EntitySequenceNumber;
    }

    // Each step can make the next one possible.
    private void Release(Entity entity, List<SessionOp> due)
    {
        if (entity.SnapshotsAsked > 0) return;
        bool moved;
        do
        {
            moved = false;
            while (TryFirst(entity.Held, out var sequence, out var broadcast) && sequence <= entity.KnownSequence + 1)
            {
                entity.Held.Remove(sequence);
                if (sequence <= entity.KnownSequence) continue;
                entity.KnownSequence = sequence;
                if (broadcast != null) due.Add(ToOp(entity, broadcast, sequence));
            }
            // In the order of arrival: answers released together keep the order of their requests.
            for (int i = 0; entity.Answers != null && i < entity.Answers.Count; i++)
            {
                var answer = entity.Answers[i];
                if (answer.Result.EntitySequenceNumber > entity.KnownSequence + 1) continue;
                entity.Answers.RemoveAt(i--);
                _heldAnswers--;
                moved |= answer.Result.EntitySequenceNumber > entity.KnownSequence;
                entity.KnownSequence = Math.Max(entity.KnownSequence, answer.Result.EntitySequenceNumber);
                due.Add(ToOp(entity, answer));
            }
        } while (moved);
    }

    // The enumerator of the dictionary itself is a struct; LINQ would allocate one for each step.
    private static bool TryFirst(SortedDictionary<long, EntityBroadcast?> held, out long sequence, out EntityBroadcast? broadcast)
    {
        sequence = 0;
        broadcast = null;
        if (held.Count == 0) return false;
        using var e = held.GetEnumerator();
        if (!e.MoveNext()) return false;
        (sequence, broadcast) = (e.Current.Key, e.Current.Value);
        return true;
    }

    // ── Leaving ──────────────────────────────────────────────────────────

    /// <param name="unanswered">Answers that were still waiting; the client waits for something in their place.</param>
    public bool Remove(string entityId, string stateTypeName, out EntitySubscription subscription, out IReadOnlyList<HeldAnswer> unanswered)
    {
        unanswered = Array.Empty<HeldAnswer>();
        if (!TryGetSubscription(entityId, stateTypeName, out subscription)) return false;
        _entities.Remove((entityId, stateTypeName), out var entity);
        if (entity!.Answers is { Count: > 0 } answers)
        {
            unanswered = answers;
            _heldAnswers -= answers.Count;
        }
        return true;
    }

    /// <summary>Forgets every entity and returns the subscriptions to end.</summary>
    public List<EntitySubscription> RemoveAll()
    {
        var subscriptions = Subscriptions.ToList();
        _entities.Clear();
        _heldAnswers = 0;
        return subscriptions;
    }

    private Entity? Find(string entityId, string stateTypeName) => _entities.GetValueOrDefault((entityId, stateTypeName));

    private static SessionOp ToOp(Entity entity, EntityBroadcast broadcast, long sequence) => new()
    {
        EntityId = entity.Id,
        OpBytes = broadcast.OpBytes,
        EntitySequenceNumber = sequence,
        StateTypeId = entity.StateTypeId,
    };

    private static SessionOp ToOp(Entity entity, in HeldAnswer answer) => ToOp(entity.Id, entity.StateTypeId, answer);

    public static SessionOp ToOp(string entityId, ushort stateTypeId, in HeldAnswer answer) => new()
    {
        EntityId = entityId,
        RequestId = answer.RequestId,
        OpBytes = answer.Result.OpBytes,
        Error = answer.Result.Error,
        CrossEntityOperations = answer.Result.CrossEntityCalls,
        EntitySequenceNumber = answer.Result.EntitySequenceNumber,
        StateTypeId = stateTypeId,
    };
}
