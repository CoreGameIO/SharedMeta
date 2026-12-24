using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Reactive;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>What a request waits for before it can be sent, again after a Resume included.</summary>
    internal enum SendWait
    {
        None,
        /// <summary>The subscription of its entity in the new session. Never sent in this session.</summary>
        Resubscribe,
        /// <summary>Its turn in the ordered, windowed send that follows a reconnect.</summary>
        Turn,
    }

    /// <summary>
    /// Pending RPC request awaiting response.
    /// </summary>
    internal sealed class PendingRequest
    {
        // Settable: a call kept across a lost session is renumbered into the new one.
        public long RequestId { get; set; }
        // Monotonic across the entire ClientDispatcher lifetime; preserves relative order of both
        // idempotent Optimistic calls and unsent Server barriers across session loss.
        public long EnqueueSeq { get; set; }
        public string EntityId { get; init; } = "";
        // entityId alone doesn't uniquely identify a subscription (see SendAsync) — carried
        // through to RpcCallRequest so SessionManagerGrain can route to the right one.
        public string StateTypeName { get; init; } = "";
        // Resolved once when the call is issued, so an undeclared state type fails the call
        // instead of every resend.
        public ushort StateTypeId { get; init; }
        public ushort MethodId { get; init; }
        public ReadOnlyMemory<byte> Payload { get; init; }
        public bool IsCrossOptimistic { get; init; }
        // The cross-entity calls of a CrossOptimistic call as last predicted: each changed the local
        // copy of its own target. Null when the caller did not pass them.
        public IReadOnlyList<CrossEntityLocalResult>? CrossCalls { get; set; }
        // Entities whose copy cannot be told right or wrong before this call is answered.
        public HashSet<EntityKey>? ReloadWhenAnswered { get; set; }
        // Restamped when a call kept across a lost session is re-predicted: the resend and the
        // prediction must run under one time, and the old one may be past the server's skew clamp.
        public long ServerTimeTicks { get; set; }
        // Piggybacked debug-channel data; carries deep-state CRCs
        // for methods annotated [MetaMethod(DeepStateCheck = SnapshotTiming.X)].
        public PayloadDebug? Debug { get; set; }
        // Captured when the call is issued — resends after a reconnect keep the original call id.
        public string? TraceParent { get; init; }
        public TaskCompletionSource<SessionOp> Tcs { get; } = new();
        public DateTime CreatedAt { get; } = DateTime.UtcNow;
        // Set when the call was issued inside a replay window: its reply holds delivery until
        // the window closes.
        public ReplayWindow? Window { get; set; }

        // Plain Optimistic: the body ran locally before sending, so a snapshot installed while
        // the call is pending erased that prediction.
        public bool IsOptimistic { get; init; }
        // Idempotency key (0 = none). Kept across resends and sessions.
        public long CallCounter { get; set; }
        // Saved in the offline journal: a restarted client makes the call again.
        public bool IsJournaled { get; set; }
        public EntityKey Key => new(EntityId, StateTypeName);

        /// <summary>The entities the call changed locally.</summary>
        public IEnumerable<EntityKey> Entities
        {
            get
            {
                yield return Key;
                if (CrossCalls == null) yield break;
                foreach (var record in CrossCalls)
                    yield return new EntityKey(record.EntityId, record.StateTypeName);
            }
        }

        // Re-run on a snapshot: the values the caller's continuation captured no longer describe it.
        public bool WasRepredicted { get; set; }
        // Changed only by PendingCalls.
        public SendWait Wait { get; set; }
        // Its journal entry is not in the file yet. Sent before that and lost with the process, the call
        // would leave its counter to another one, which the server would take for a repeat.
        public bool IsBeingWritten { get; set; }
        // Set by PendingCalls.MarkSent. While false, the server of this session
        // cannot have it: its time may be restamped, and it may be cancelled or kept for another session.
        public bool SentInSession { get; set; }
        // Cancels this request while it is not sent.
        public CancellationTokenRegistration CancellationRegistration { get; set; }

        // Runs the caller's continuation: never under a lock.
        public void Fail(Exception error)
        {
            CancellationRegistration.Dispose();
            Tcs.TrySetException(error);
        }
    }

    /// <summary>Which calls may outlive the session they were made in.</summary>
    [Flags]
    internal enum KeptCalls
    {
        None = 0,
        /// <summary>Calls with a counter: the server recognises one it has run already.</summary>
        Idempotent = 1,
        /// <summary>Calls that were not sent, Server barriers included.</summary>
        Unsent = 2,
    }

    /// <summary>
    /// The calls the server has not answered yet, their order and their numbers.
    /// </summary>
    /// <remarks>
    /// A call is in one of two places: in the current session, under a request id of it, or held for the
    /// next one while a session is being recovered. The ids of a session have no holes, because the server
    /// waits for a missing one: a call leaves without an answer only when it and all the later ones were
    /// not sent. In the order of the ids the calls are also in the order they were made.
    /// <para>
    /// Nothing here waits, sends or runs a continuation. Every member is called under the dispatcher's
    /// lock, and whoever takes a call out settles it after leaving the lock.
    /// </para>
    /// </remarks>
    internal sealed class PendingCalls
    {
        // The server runs the calls of a session in RequestId order and stashes the ones that arrive
        // early; a full stash (256 by default) ends the session. Ids sent past the oldest unanswered
        // one stay well below that, so a queue of any length gets through.
        private const int SendWindow = 64;

        private readonly Dictionary<long, PendingRequest> _inSession = new();
        // Null when no recovery is under way: then a new session keeps nothing of the previous one.
        private List<PendingRequest>? _held;
        // Entities that lost a call the server may have run or that others were predicted on: the unsent
        // calls after it would run on a state without it, so they fail too.
        private readonly HashSet<EntityKey> _lostCallsOf = new();
        private readonly HashSet<PendingRequest> _scheduledRetries = new();
        // Of this session, also when that call has left since.
        private long _highestSentId;
        // While a snapshot is on its way: Optimistic calls answered meanwhile. The snapshot may have been
        // taken before the server ran them, and they are not in the session any more when the calls it
        // does not contain are predicted on it.
        private readonly List<PendingRequest> _answeredMeanwhile = new();
        private int _snapshotsOnTheWay;

        /// <summary>The highest request id given out in this session.</summary>
        public long LastRequestId { get; private set; }

        /// <summary>The highest request id of this session that got an answer.</summary>
        public long LastAnsweredRequestId { get; private set; }

        /// <summary><see cref="PendingRequest.EnqueueSeq"/> of the latest call.</summary>
        public long LastEnqueueSeq { get; private set; }

        /// <summary>The highest call counter used. Never goes back, whatever happens to the session.</summary>
        public long LastCallCounter { get; private set; }

        public int Count => _inSession.Count + (_held?.Count ?? 0);

        /// <summary>In no particular order.</summary>
        public Dictionary<long, PendingRequest>.ValueCollection InSession => _inSession.Values;

        /// <summary>Those held for the next session included, in no particular order.</summary>
        public IEnumerable<PendingRequest> All => _held == null ? _inSession.Values : _inSession.Values.Concat(_held);

        /// <summary>The calls a snapshot on its way may lack, in no particular order.</summary>
        public IEnumerable<PendingRequest> InSessionOrAnsweredMeanwhile => _inSession.Values.Concat(_answeredMeanwhile);

        public void BeginSnapshot() => _snapshotsOnTheWay++;

        public void EndSnapshot()
        {
            if (--_snapshotsOnTheWay == 0) _answeredMeanwhile.Clear();
        }

        // Request ids restart with each new session, so the id alone does not tell.
        public bool IsInSession(PendingRequest call)
            => _inSession.TryGetValue(call.RequestId, out var current) && ReferenceEquals(current, call);

        public bool IsAwaited(long requestId) => _inSession.ContainsKey(requestId);

        /// <summary>Whether the session has unanswered calls made to the entity.</summary>
        public bool HasCallsTo(EntityKey entity)
        {
            foreach (var call in _inSession.Values)
                if (call.Key == entity) return true;
            return false;
        }

        /// <summary>Gives the call its numbers and adds it to the session.</summary>
        // All numbers in one turn, so a client calling from several threads cannot send a higher call
        // counter ahead of a lower one.
        public void Enqueue(PendingRequest call, bool withCounter)
        {
            call.EnqueueSeq = ++LastEnqueueSeq;
            call.CallCounter = withCounter ? ++LastCallCounter : 0;
            AddToSession(call);
        }

        /// <summary>Adds calls of an earlier run of the game, all made before the ones already here.</summary>
        public void HoldSaved(IReadOnlyList<PendingRequest> calls)
        {
            BeginHolding();
            var first = LastEnqueueSeq + 1;
            foreach (var call in All) first = Math.Min(first, call.EnqueueSeq);
            for (int i = 0; i < calls.Count; i++) calls[i].EnqueueSeq = first - calls.Count + i;
            _held!.AddRange(calls);
        }

        /// <summary>A counter known to be used, also by a call that is not here any more.</summary>
        /// <remarks>
        /// Counters of calls that are not journaled are lost with the process while the instance id is
        /// restored with the journal; reused, they would make the server take a new call for a repeat.
        /// An entity reports only counters this client used, so its snapshot is a source too.
        /// </remarks>
        public void RaiseCallCounter(long used)
        {
            if (used > LastCallCounter) LastCallCounter = used;
        }

        /// <summary>Takes the call the server answered out; null for a repeated or late answer.</summary>
        /// <param name="ran">The answer is not an error.</param>
        public PendingRequest? TakeAnswered(long requestId, bool ran)
        {
            if (!_inSession.Remove(requestId, out var call)) return null;
            if (requestId > LastAnsweredRequestId) LastAnsweredRequestId = requestId;
            if (ran && call.IsOptimistic && _snapshotsOnTheWay > 0) _answeredMeanwhile.Add(call);
            return call;
        }

        /// <summary>Takes a call out that the server used the id of without an answer. False when it is not in the session.</summary>
        public bool Take(PendingRequest call) => IsInSession(call) && _inSession.Remove(call.RequestId);

        public List<PendingRequest> TakeSession()
        {
            var taken = _inSession.Values.OrderBy(c => c.RequestId).ToList();
            _inSession.Clear();
            return taken;
        }

        /// <summary>Takes the held calls out and ends the holding.</summary>
        public List<PendingRequest> TakeHeld()
        {
            var taken = _held ?? new List<PendingRequest>();
            _held = null;
            _lostCallsOf.Clear();
            return taken;
        }

        /// <summary>Takes every call out and starts the numbers of the session over.</summary>
        public List<PendingRequest> TakeAll()
        {
            var taken = TakeSession();
            taken.AddRange(TakeHeld());
            RestartSessionNumbers();
            return taken;
        }

        /// <summary>
        /// Removes calls that were not sent and closes the gap in the ids behind them. False, with nothing
        /// changed, when one of them is not in the session, or it or a later call was sent.
        /// </summary>
        public bool TryWithdraw(IReadOnlyCollection<PendingRequest> calls)
        {
            if (calls.Count == 0 || !calls.All(IsInSession)) return false;
            var first = calls.Min(c => c.RequestId);
            if (first <= _highestSentId) return false;

            var moved = _inSession.Values.Where(c => c.RequestId >= first).OrderBy(c => c.RequestId).ToList();
            foreach (var call in moved) _inSession.Remove(call.RequestId);
            LastRequestId = first - 1;
            foreach (var call in moved.Except(calls)) AddToSession(call);
            return true;
        }

        /// <summary>Removes a call held for the next session.</summary>
        public bool TryWithdrawHeld(PendingRequest call) => _held != null && _held.Remove(call);

        // ---------- From one session to the next

        /// <summary>From now on the calls a new session may keep are kept.</summary>
        public void BeginHolding() => _held ??= new List<PendingRequest>();

        /// <summary>The session is lost: holds the calls that may outlive it. Returns the others.</summary>
        public List<PendingRequest> HoldLost(KeptCalls keep)
        {
            if (keep == KeptCalls.None) return TakeSession();
            BeginHolding();
            var lost = new List<PendingRequest>();
            foreach (var call in TakeSession())
            {
                if (((keep & KeptCalls.Idempotent) != 0 && call.CallCounter > 0)
                    || ((keep & KeptCalls.Unsent) != 0 && !call.SentInSession && !call.Entities.Any(_lostCallsOf.Contains)))
                {
                    Hold(call);
                    continue;
                }
                lost.Add(call);
                // A CrossOptimistic call that is not sent takes its effect on the other entities away
                // with it, so the calls predicted on them fail too.
                if (call.CallCounter == 0 && (call.SentInSession || call.IsCrossOptimistic))
                    _lostCallsOf.UnionWith(call.Entities);
            }
            return lost;
        }

        /// <summary>
        /// The session is given up before its entities were subscribed: holds the calls that waited for that.
        /// </summary>
        /// <param name="unkeyed">Also those the server could not recognise if they were sent twice.</param>
        public void HoldUnsubscribed(bool unkeyed)
        {
            BeginHolding();
            foreach (var call in _inSession.Values
                         .Where(c => c.Wait == SendWait.Resubscribe && (unkeyed || c.CallCounter > 0))
                         .OrderBy(c => c.RequestId).ToList())
            {
                _inSession.Remove(call.RequestId);
                Hold(call);
            }
        }

        /// <summary>
        /// Moves the kept calls into a new session, under its lowest ids and in the order they were made.
        /// They wait there for the subscriptions of their entities. Returns the calls that end with the
        /// previous session.
        /// </summary>
        /// <param name="keep">Of the calls made since the loss: they are for the lost session too.</param>
        /// <param name="takesHeld">
        /// False when all calls end: the server could run a held one a second time, or it refuses what was
        /// done offline.
        /// </param>
        public List<PendingRequest> StartSession(KeptCalls keep, bool takesHeld)
        {
            var ended = _held == null || !takesHeld ? TakeSession() : HoldLost(keep);
            var kept = TakeHeld();
            RestartSessionNumbers();
            if (!takesHeld)
            {
                ended.AddRange(kept);
                return ended;
            }
            foreach (var call in kept.OrderBy(c => c.EnqueueSeq))
            {
                call.Wait = SendWait.Resubscribe;
                call.SentInSession = false;
                AddToSession(call);
            }
            return ended;
        }

        // ---------- Sending

        /// <summary>
        /// While older calls wait, a call waits behind them: sent ahead, it would only take a place in the
        /// server's stash. It does not wait for one that is being written to the journal: the server puts
        /// these few in order.
        /// </summary>
        /// <returns>False when the call can be sent at once.</returns>
        public bool QueueBehindOthers(PendingRequest call)
        {
            foreach (var other in _inSession.Values)
            {
                // The queue would wait for this one's answer before it sends the later ones.
                if (other.RequestId > call.RequestId) continue;
                if (other.Wait == SendWait.Resubscribe)
                {
                    call.Wait = SendWait.Resubscribe;
                    return true;
                }
                if (other.Wait == SendWait.Turn) call.Wait = SendWait.Turn;
            }
            return call.Wait == SendWait.Turn;
        }

        /// <summary>Puts the calls whose entities are subscribed now in the queue. Returns how many.</summary>
        public int QueueResubscribed() => Queue(c => c.Wait == SendWait.Resubscribe);

        /// <summary>Puts every call in the queue, sent before or not. Returns how many.</summary>
        /// <param name="allSubscribed">Also the ones that waited for a subscription.</param>
        public int QueueAll(bool allSubscribed)
            => Queue(c => allSubscribed || c.Wait != SendWait.Resubscribe);

        private int Queue(Func<PendingRequest, bool> which)
        {
            int count = 0;
            foreach (var call in _inSession.Values)
            {
                if (!which(call)) continue;
                call.Wait = SendWait.Turn;
                count++;
            }
            return count;
        }

        public bool AnyQueued
        {
            get
            {
                foreach (var call in _inSession.Values)
                    if (call.Wait == SendWait.Turn) return true;
                return false;
            }
        }

        /// <summary>Takes the turn of the next queued calls. False when none is queued.</summary>
        /// <param name="window">What has to be answered before more can go.</param>
        public bool TryTakeTurn(out List<PendingRequest> batch, out List<PendingRequest> window)
        {
            window = AnyQueued ? Window() : new List<PendingRequest>();
            batch = window.Where(c => c.Wait == SendWait.Turn).ToList();
            foreach (var call in batch) call.Wait = SendWait.None;
            return window.Count > 0;
        }

        /// <summary>Whether the call can go to the transport now.</summary>
        public bool CanSend(PendingRequest call) => IsInSession(call) && call.Wait == SendWait.None && !call.IsBeingWritten;

        /// <summary>The call goes to the transport now: from here on the server may have it.</summary>
        public void MarkSent(PendingRequest call)
        {
            call.SentInSession = true;
            _highestSentId = Math.Max(_highestSentId, call.RequestId);
        }

        /// <summary>The oldest unanswered calls, in order: as many as the server can have at once.</summary>
        public List<PendingRequest> Window()
        {
            if (_inSession.Count == 0) return new List<PendingRequest>();
            var end = _inSession.Keys.Min() + SendWindow;
            return _inSession.Values.Where(c => c.RequestId < end).OrderBy(c => c.RequestId).ToList();
        }

        /// <summary>One retry at a time for each call. False when one is scheduled or the call is gone.</summary>
        public bool TryScheduleRetry(PendingRequest call) => IsInSession(call) && _scheduledRetries.Add(call);

        public void EndRetry(PendingRequest call) => _scheduledRetries.Remove(call);

        // ---------- Ages

        /// <summary>How many calls wait for an answer and for how long, without allocating: runs every frame.</summary>
        public PendingCallAges Ages(DateTime now)
        {
            var ages = new PendingCallAges();
            foreach (var call in _inSession.Values) ages.Add(call, now);
            if (_held != null)
                foreach (var call in _held) ages.Add(call, now);
            return ages;
        }

        private void AddToSession(PendingRequest call)
        {
            call.RequestId = ++LastRequestId;
            _inSession[call.RequestId] = call;
        }

        private void Hold(PendingRequest call)
        {
            call.RequestId = 0;
            _held!.Add(call);
        }

        // An answered id left from the previous session would be claimed on the next Resume, and the
        // server would refuse the calls up to it as stale.
        private void RestartSessionNumbers()
        {
            LastRequestId = 0;
            _highestSentId = 0;
            LastAnsweredRequestId = 0;
            _answeredMeanwhile.Clear();
            _scheduledRetries.Clear();
        }
    }

    internal struct PendingCallAges
    {
        public int Blocking;
        public int Optimistic;
        public long OldestBlockingMs;
        public long OldestOptimisticMs;

        public readonly int Total => Blocking + Optimistic;
        public readonly long OldestMs => Math.Max(OldestBlockingMs, OldestOptimisticMs);

        public void Add(PendingRequest call, DateTime now)
        {
            var age = (long)(now - call.CreatedAt).TotalMilliseconds;
            if (call.IsOptimistic)
            {
                Optimistic++;
                OldestOptimisticMs = Math.Max(OldestOptimisticMs, age);
            }
            else
            {
                Blocking++;
                OldestBlockingMs = Math.Max(OldestBlockingMs, age);
            }
        }
    }
}
