using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// Reassembles <see cref="SessionResponse"/>s by <see cref="SessionResponse.SequenceNumber"/>
    /// and delivers them to a caller-provided sink in ascending sequence order.
    ///
    /// Thread-safety: responses may be pushed from any thread; delivery is serialised — exactly
    /// one thread delivers at a time, and a Drain call that finds another thread delivering
    /// leaves the work to it. Handlers are invoked without the lock held, so they may push or
    /// drain again; a nested drain on the delivering thread returns immediately and the outer
    /// loop picks the new work up. A handler that blocks on a reply which needs this dispatcher
    /// to deliver will therefore wait forever — handlers must not block.
    /// </summary>
    internal sealed class OrderedDispatcher
    {
        private const long StuckDeliveryWarnMs = 5000;

        private readonly object _lock = new();
        private readonly SortedDictionary<long, Entry> _pending = new();
        private long _nextExpected = 1;
        private bool _draining;
        // Work requested while another thread delivered; the owner re-checks before it lets go.
        private bool _requested;
        private bool _requestedFull;
        private long _deliveryStarted;
        private long _stuckWarnedFor;
        // Set while somebody waits for the running delivery to end.
        private TaskCompletionSource<bool>? _ended;

        private readonly Action<SessionResponse> _deliver;

        private readonly struct Entry
        {
            public readonly SessionResponse Response;
            public readonly bool IsReply;
            public readonly Task? Ready;
            public readonly long PushedTimestamp;
            public Entry(SessionResponse response, bool isReply, Task? ready, long pushedTimestamp)
            {
                Response = response;
                IsReply = isReply;
                Ready = ready;
                PushedTimestamp = pushedTimestamp;
            }
        }

        public OrderedDispatcher(Action<SessionResponse> deliver)
        {
            _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
        }

        /// <summary>
        /// Told, before delivery, how long a pure broadcast (not a reply to this client) waited
        /// here, in ms: the game loop's pump interval, a held local replay or a sequence gap.
        /// Replies are left out — they are delivered on arrival, and their wait is part of the
        /// call's round trip.
        /// </summary>
        public Action<double>? BroadcastQueueDelay { get; set; }

        /// <summary>Next sequence number the dispatcher is waiting for (== head).</summary>
        public long Head
        {
            get { lock (_lock) return _nextExpected; }
        }

        /// <summary>True when the buffer has at least one response sitting above a gap at head.</summary>
        public bool HasGap
        {
            get { lock (_lock) return _pending.Count > 0 && _pending.Keys.First() != _nextExpected; }
        }

        /// <summary>
        /// Drop all buffered responses but keep the next expected sequence. Called on
        /// transient disconnect where the session will resume — server will resend missed
        /// packets starting after <c>lastAcknowledgedSequence</c>, so we must not rewind
        /// <see cref="Head"/> or those packets would be dropped as duplicates.
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _pending.Clear();
            }
        }

        /// <summary>
        /// Drop all buffered responses and reset the next expected sequence. Called on
        /// session supersede / session restart where the server will renumber from scratch.
        /// </summary>
        public void Reset(long nextExpected = 1)
        {
            lock (_lock)
            {
                _pending.Clear();
                _nextExpected = nextExpected;
            }
        }

        /// <summary>
        /// Queue a response for ordered delivery. Responses with non-positive
        /// <see cref="SessionResponse.SequenceNumber"/> are rejected — they do not
        /// participate in ordering and must be handled by the caller directly.
        /// <paramref name="isReply"/> marks a response that answers a request this client is
        /// waiting for; a replies-only drain delivers up to the last such response.
        /// </summary>
        /// <param name="ready">When given, delivery holds at this response until it completes; the
        /// pusher drains again then.</param>
        public void Push(SessionResponse response, bool isReply, Task? ready = null)
        {
            if (response.SequenceNumber <= 0) return;

            lock (_lock)
            {
                if (response.SequenceNumber < _nextExpected) return; // already processed
                _pending.TryAdd(response.SequenceNumber, new Entry(response, isReply, ready, Stopwatch.GetTimestamp()));
            }
        }

        /// <summary>
        /// Deliver contiguous responses starting at the head, in order.
        /// <paramref name="repliesOnly"/>: stop after the last contiguous response marked as a
        /// reply — the pure broadcasts behind it wait for a full drain (the game loop).
        /// <paramref name="isHeld"/> is checked before every delivery; true stops the drain until
        /// the hold's owner drains again. Returns how many responses this call delivered (0 when
        /// another thread was delivering and took the work over).
        /// </summary>
        public int Drain(bool repliesOnly, Func<bool> isHeld)
        {
            try
            {
                return DrainCore(repliesOnly, isHeld);
            }
            finally
            {
                TaskCompletionSource<bool>? ended = null;
                lock (_lock)
                {
                    if (!_draining)
                    {
                        ended = _ended;
                        _ended = null;
                    }
                }
                ended?.TrySetResult(true);
            }
        }

        /// <summary>
        /// Completes when no response is being delivered. Hold delivery first: then none starts after
        /// that either.
        /// </summary>
        public Task WhenDeliveryEnds()
        {
            lock (_lock)
            {
                if (!_draining) return Task.CompletedTask;
                _ended ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _ended.Task;
            }
        }

        private int DrainCore(bool repliesOnly, Func<bool> isHeld)
        {
            lock (_lock)
            {
                if (_draining)
                {
                    _requested = true;
                    _requestedFull |= !repliesOnly;
                    WarnIfStuckLocked();
                    return 0;
                }
                _draining = true;
            }

            bool full = !repliesOnly;
            int delivered = 0;
            try
            {
                while (true)
                {
                    Entry next;
                    lock (_lock)
                    {
                        if (isHeld() || !TryTakeHeadLocked(full, out next))
                        {
                            // Someone asked while we delivered: their work may be ready now.
                            if (_requested && !isHeld())
                            {
                                full |= _requestedFull;
                                _requested = false;
                                _requestedFull = false;
                                continue;
                            }
                            _requested = false;
                            _requestedFull = false;
                            _draining = false;
                            _deliveryStarted = 0;
                            return delivered;
                        }
                        _deliveryStarted = Stopwatch.GetTimestamp();
                    }
                    if (!next.IsReply) ReportQueueDelay(next.PushedTimestamp);
                    _deliver(next.Response);
                    delivered++;
                }
            }
            catch
            {
                lock (_lock)
                {
                    _draining = false;
                    _deliveryStarted = 0;
                }
                throw;
            }
        }

        private bool TryTakeHeadLocked(bool full, out Entry entry)
        {
            entry = default;
            if (_pending.Count == 0) return false;
            var first = _pending.First();
            if (first.Key != _nextExpected) return false;
            if (first.Value.Ready is { IsCompleted: false }) return false;

            if (!full && !ReplyAheadLocked()) return false;

            _pending.Remove(first.Key);
            _nextExpected = first.Key + 1;
            entry = first.Value;
            return true;
        }

        private void ReportQueueDelay(long pushedTimestamp)
        {
            var observer = BroadcastQueueDelay;
            if (observer == null) return;
            try
            {
                observer((Stopwatch.GetTimestamp() - pushedTimestamp) * 1000.0 / Stopwatch.Frequency);
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[Telemetry] Broadcast queue delay observer failed: {ex.Message}");
            }
        }

        // Whether a reply sits in the contiguous run starting at the head.
        private bool ReplyAheadLocked()
        {
            long expected = _nextExpected;
            foreach (var kv in _pending)
            {
                if (kv.Key != expected) return false;
                if (kv.Value.IsReply) return true;
                expected++;
            }
            return false;
        }

        // A delivery that never returns is a handler blocking on something only this dispatcher
        // can deliver; say so once per delivery instead of hanging silently.
        private void WarnIfStuckLocked()
        {
            var started = _deliveryStarted;
            if (started == 0 || started == _stuckWarnedFor) return;
            var elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
            if (elapsedMs < StuckDeliveryWarnMs) return;
            _stuckWarnedFor = started;
            MetaLog.Error(
                $"[ClientDispatcher] A broadcast handler has been running for {elapsedMs} ms and responses are queued behind it. " +
                "Handlers must not block (Wait / Result / GetAwaiter().GetResult()) on RPCs — continue with await instead.");
        }
    }
}
