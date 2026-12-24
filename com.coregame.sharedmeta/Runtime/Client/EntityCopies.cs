using System;
using System.Collections.Generic;
using System.Linq;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>The moment snapshots were asked for: what their answers are compared with.</summary>
    internal readonly struct SnapshotRequest
    {
        public SnapshotRequest(long ticket, int era, long reloadStamp)
        {
            Ticket = ticket;
            Era = era;
            ReloadStamp = reloadStamp;
        }

        /// <summary>Order of the requests. The answers can arrive in another one, and an older snapshot
        /// must not replace a newer.</summary>
        public long Ticket { get; }
        /// <summary>See <see cref="EntityCopies.Era"/>.</summary>
        public int Era { get; }
        /// <summary>The latest reload asked for until then: the snapshot serves it and all before it.</summary>
        public long ReloadStamp { get; }

        public SnapshotRequest InEra(int era) => new(Ticket, era, ReloadStamp);
    }

    /// <summary>What is known about the local copy of an entity. Lives from one snapshot to the next.</summary>
    internal sealed class EntityCopy
    {
        /// <summary>A copy made from the server's snapshot.</summary>
        public EntityCopy(SubscriptionResult snapshot, long ticket, long lastEnqueueSeq)
        {
            Ticket = ticket;
            Sequence = SnapshotSequence = snapshot.EntitySequenceNumber;
            LatestCall = LatestCallIn(snapshot.AppliedCallCounter, snapshot.AppliedCrossCalls);
            // Of the latest cross-entity call itself the snapshot can have a part, see ReplacedEntity.Contains.
            TakenAsAppliedUpTo = Math.Max(snapshot.AppliedCallCounter, (snapshot.AppliedCrossCalls?.CallCounter ?? 0) - 1);
            InstalledAtSeq = lastEnqueueSeq;
        }

        /// <summary>A copy made from the one saved on the device.</summary>
        public EntityCopy(OfflineEntityCheckpoint saved, long lastEnqueueSeq)
        {
            Sequence = SnapshotSequence = saved.EntitySequenceNumber;
            LatestCall = LatestCallIn(saved.AppliedCallCounter, saved.AppliedCrossCalls);
            InstalledAtSeq = lastEnqueueSeq;
        }

        /// <summary>
        /// Of the snapshot it was made from. 0 when no snapshot of this process is in place: a saved copy,
        /// or a snapshot that turned out to be too old before the game saw it.
        /// </summary>
        public long Ticket { get; private set; }

        /// <summary>
        /// Highest sequence applied. Claimed on Resume so the grain can answer Continued, with no state
        /// shipped, instead of Refreshed.
        /// </summary>
        public long Sequence { get; private set; }

        /// <summary>
        /// Sequence of the snapshot. A broadcast at or below it is already inside. Only snapshots set it:
        /// replies and cross-entity results may run ahead of broadcasts still in flight, so
        /// <see cref="Sequence"/> cannot serve as the filter.
        /// </summary>
        public long SnapshotSequence { get; }

        /// <summary>
        /// Calls up to this counter were not predicted on the snapshot: it has a later one, and calls run
        /// in order.
        /// </summary>
        public long TakenAsAppliedUpTo { get; }

        /// <summary>The latest call the copy contains, made to it or from another entity.</summary>
        public long LatestCall { get; private set; }

        /// <summary>
        /// The last call issued before the copy was put in place (<see cref="PendingRequest.EnqueueSeq"/>);
        /// the later ones ran on it.
        /// </summary>
        public long InstalledAtSeq { get; private set; }

        /// <summary>The latest call in a snapshot. It may lack a part of that call: predicting the call on it adds the part.</summary>
        public static long LatestCallIn(long appliedCallCounter, AppliedCrossCalls? appliedCrossCalls)
            => Math.Max(appliedCallCounter, appliedCrossCalls?.CallCounter ?? 0);

        public void Advance(long sequence) => Sequence = Math.Max(Sequence, sequence);

        /// <summary>The call was predicted on the copy.</summary>
        public void NoteCall(long callCounter) => LatestCall = Math.Max(LatestCall, callCounter);

        /// <summary>The game sees the copy from now on.</summary>
        public void PutInPlace(long lastEnqueueSeq) => InstalledAtSeq = lastEnqueueSeq;

        /// <summary>
        /// The snapshot is not put in place after all. What was learned from it stays until the reload
        /// that has to follow.
        /// </summary>
        public void Reject() => Ticket = 0;
    }

    /// <summary>
    /// The entities this client follows, what it knows about their local copies, and which of them need
    /// a new snapshot.
    /// </summary>
    /// <remarks>
    /// The key is the pair of entity id and state type: two state types can share an id, and each is a
    /// separate grain with a subscription and a sequence of its own.
    /// <para>
    /// An entity is followed while the game has it open or is opening it, or while calls kept for it are
    /// being sent. Only a followed one has a copy or a reload request here; when nobody follows it any
    /// more, both go with it.
    /// </para>
    /// <para>Nothing here waits or asks the server. Every member is called under the dispatcher's lock.</para>
    /// </remarks>
    internal sealed class EntityCopies
    {
        private readonly Dictionary<EntityKey, EntityCopy> _copies = new();

        private readonly HashSet<EntityKey> _open = new();
        // Subscribed only to send the calls kept for them; the game may have one of these open too. A
        // Resume claims them as well: the server refuses calls to an entity the session is not subscribed to.
        private readonly HashSet<EntityKey> _draining = new();
        // How many subscribes the game has in flight for each.
        private readonly Dictionary<EntityKey, int> _opening = new();

        // Entities whose local copy is known to be wrong or no longer updated, until a new snapshot is
        // installed. A Resume asks for their snapshots whatever their sequence.
        private readonly Dictionary<EntityKey, ReloadRequest> _reloads = new();
        // Reloading them again and again did not help; the next Resume still asks for their snapshots.
        private readonly HashSet<EntityKey> _reloadOnResume = new();
        private long _reloadStamp;
        private long _ticket;

        private readonly struct ReloadRequest
        {
            public ReloadRequest(long stamp, bool withLinked)
            {
                Stamp = stamp;
                WithLinked = withLinked;
            }

            // A request made while a reload is running may be about something that happened after its
            // snapshot was taken, so it is served by the next one.
            public long Stamp { get; }
            // Together with the entities that pending calls connect to it: their predictions were made
            // from each other's answers, and corrected one at a time they could go on contradicting.
            public bool WithLinked { get; }
        }

        /// <summary>
        /// Changes when the snapshots asked for until then lose their meaning: with the session, a restart
        /// or the end of this client.
        /// </summary>
        public int Era { get; private set; }

        // ---------- Who is followed

        /// <summary>The entities the game has open.</summary>
        public IReadOnlyCollection<EntityKey> Open => _open;

        public bool IsOpen(EntityKey key) => _open.Contains(key);

        public bool IsOpening(EntityKey key) => _opening.ContainsKey(key);

        /// <summary>Subscribed to send the calls kept for them.</summary>
        public IReadOnlyCollection<EntityKey> Draining => _draining;

        // An unsubscribe can cross a notice of the server; reloading would subscribe the entity again.
        public bool IsFollowed(EntityKey key) => _open.Contains(key) || _draining.Contains(key) || _opening.ContainsKey(key);

        /// <summary>The state type the game has open under the id; null with none or several.</summary>
        public string? OnlyOpenTypeOf(string entityId)
        {
            string? only = null;
            foreach (var (id, type) in _open)
            {
                if (id != entityId) continue;
                if (only != null) return null;
                only = type;
            }
            return only;
        }

        public void BeginOpening(EntityKey key)
        {
            _opening.TryGetValue(key, out var count);
            _opening[key] = count + 1;
        }

        public void EndOpening(EntityKey key)
        {
            if (--_opening[key] == 0) _opening.Remove(key);
            ForgetUnlessFollowed(key);
        }

        /// <returns>False when it is being drained already.</returns>
        public bool BeginDraining(EntityKey key) => _draining.Add(key);

        /// <returns>False when it was not being drained.</returns>
        public bool EndDraining(EntityKey key)
        {
            if (!_draining.Remove(key)) return false;
            ForgetUnlessFollowed(key);
            return true;
        }

        public void EndAllDraining()
        {
            foreach (var key in _draining.ToList()) EndDraining(key);
        }

        /// <summary>The server has no subscription for it, or will have none.</summary>
        public void Forget(EntityKey key)
        {
            _open.Remove(key);
            _draining.Remove(key);
            ForgetCopy(key);
        }

        /// <summary>The game starts over. A subscribe it has in flight still ends by itself.</summary>
        public void ForgetAll()
        {
            _open.Clear();
            _draining.Clear();
            _copies.Clear();
            _reloads.Clear();
            _reloadOnResume.Clear();
            Era++;
        }

        /// <summary>
        /// The new session subscribes every entity again. The copies stay in place until their snapshots
        /// arrive.
        /// </summary>
        public void StartSession()
        {
            EndAllDraining();
            _reloads.Clear();
            _reloadOnResume.Clear();
            Era++;
        }

        private void ForgetUnlessFollowed(EntityKey key)
        {
            if (!IsFollowed(key)) ForgetCopy(key);
        }

        private void ForgetCopy(EntityKey key)
        {
            _copies.Remove(key);
            _reloads.Remove(key);
            _reloadOnResume.Remove(key);
        }

        // ---------- Copies

        public EntityCopy? Find(EntityKey key) => _copies.TryGetValue(key, out var copy) ? copy : null;

        /// <summary>What a Resume claims: the entities followed, each with the sequence the server goes on from.</summary>
        public List<(EntityKey Key, long Sequence)> Claims()
            // No entity has the sequence -1, so the server sends a snapshot.
            => _open.Union(_draining)
                .Select(key => (key, _reloads.ContainsKey(key) || _reloadOnResume.Contains(key) ? -1 : Find(key)?.Sequence ?? 0))
                .ToList();

        public SnapshotRequest AskForSnapshots() => new(++_ticket, Era, _reloadStamp);

        /// <summary>
        /// The old copy got something that the snapshot does not have. A sequence that was higher when the
        /// snapshot was asked for already says nothing: the entity lost its last writes.
        /// </summary>
        public bool IsOvertaken(SubscriptionResult snapshot, long knownWhenAsked)
            => snapshot.Status == SubscriptionStatus.Refreshed
               && Find(EntityKey.Of(snapshot)) is { } copy
               && copy.Sequence > knownWhenAsked && copy.Sequence > snapshot.EntitySequenceNumber;

        /// <summary>
        /// A snapshot asked for later is in place and has at least as much. One asked for later can have
        /// been taken earlier: a new session asks for its entities one after another while a reload asks
        /// for one of them. The server sends no broadcast that is in a snapshot it has just taken, so what
        /// that one has more would come from nowhere else.
        /// </summary>
        public bool HasNewer(SubscriptionResult snapshot, SnapshotRequest asked)
            => Find(EntityKey.Of(snapshot)) is { } copy
               && copy.Ticket > asked.Ticket && copy.SnapshotSequence >= snapshot.EntitySequenceNumber;

        /// <summary>
        /// The server has sent a newer snapshot, but there was no copy to put it into: the game was opening
        /// the entity, with this one.
        /// </summary>
        public bool MissedNewer(SubscriptionResult snapshot, SnapshotRequest asked)
            => Find(EntityKey.Of(snapshot)) is { Ticket: > 0 } copy
               && (copy.Ticket > asked.Ticket || copy.SnapshotSequence > snapshot.EntitySequenceNumber);

        /// <summary>
        /// Replaces what was known by what comes with the snapshot, and with it serves the reloads asked
        /// for before the snapshot was.
        /// </summary>
        public EntityCopy Install(SubscriptionResult snapshot, SnapshotRequest asked, long lastEnqueueSeq)
        {
            var key = EntityKey.Of(snapshot);
            if (_reloads.TryGetValue(key, out var reload) && reload.Stamp <= asked.ReloadStamp) _reloads.Remove(key);
            _reloadOnResume.Remove(key);
            return _copies[key] = new EntityCopy(snapshot, asked.Ticket, lastEnqueueSeq);
        }

        /// <summary>False when the entity was closed since, or opened again: then it has a newer copy.</summary>
        public bool IsInstalled(SubscriptionResult snapshot, SnapshotRequest asked)
            => Find(EntityKey.Of(snapshot)) is { } copy && copy.Ticket == asked.Ticket;

        /// <summary>The game has the entity open from now on, on the copy just installed.</summary>
        public void MarkOpen(EntityKey key) => _open.Add(key);

        /// <summary>The game opens the entity from its saved copy.</summary>
        public EntityCopy OpenSaved(EntityKey key, OfflineEntityCheckpoint saved, long lastEnqueueSeq)
        {
            _open.Add(key);
            return _copies[key] = new EntityCopy(saved, lastEnqueueSeq);
        }

        // ---------- Reloads

        public bool AnyReload => _reloads.Count > 0;

        public bool NeedsReload(EntityKey key) => _reloads.ContainsKey(key);

        /// <summary>Asks for a new snapshot of the entity, unless nobody follows it.</summary>
        public void RequestReload(EntityKey key, bool withLinked)
        {
            if (!IsFollowed(key)) return;
            withLinked |= _reloads.TryGetValue(key, out var previous) && previous.WithLinked;
            _reloads[key] = new ReloadRequest(++_reloadStamp, withLinked);
        }

        public void CancelReloads(IEnumerable<EntityKey> keys)
        {
            foreach (var key in keys) _reloads.Remove(key);
        }

        /// <summary>Leaves the entities to the next Resume. Returns them.</summary>
        public List<EntityKey> LeaveReloadsToResume()
        {
            var left = _reloads.Keys.ToList();
            _reloadOnResume.UnionWith(left);
            _reloads.Clear();
            return left;
        }

        /// <summary>
        /// The entities to ask for now, with the open ones that the calls connect to them where that was
        /// asked for. Not one being opened: now there is no copy to replace.
        /// </summary>
        public List<EntityKey> ToReload(IReadOnlyCollection<PendingRequest> calls)
        {
            var group = new HashSet<EntityKey>(_reloads.Where(kv => kv.Value.WithLinked).Select(kv => kv.Key));
            bool grew = group.Count > 0;
            while (grew)
            {
                grew = false;
                foreach (var call in calls)
                {
                    if (call.CrossCalls is not { Count: > 0 } || !call.Entities.Any(group.Contains)) continue;
                    foreach (var key in call.Entities)
                        if (_open.Contains(key)) grew |= group.Add(key);
                }
            }
            group.UnionWith(_reloads.Keys);
            group.ExceptWith(_opening.Keys);
            return group.ToList();
        }
    }
}
