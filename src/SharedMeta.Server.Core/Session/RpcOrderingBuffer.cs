using System;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// Fixed-capacity ring buffer that holds out-of-order RPC payloads keyed by their
    /// monotonically increasing <c>RequestId</c>. Used by <see cref="SessionManagerGrain"/>
    /// to defer execution of requests that arrived ahead of their predecessors until the
    /// gap is filled.
    ///
    /// <para>
    /// Indexing is O(1) — the slot for <c>requestId = LastDispatchedRequestId + 1 + offset</c>
    /// lives at <c>(_head + offset) % Capacity</c>. Both insertion and head dequeue are
    /// constant-time, and the buffer never allocates after construction.
    /// </para>
    ///
    /// <para>
    /// Not thread-safe — designed for use inside a single Orleans grain activation, which
    /// already provides single-threaded access.
    /// </para>
    /// </summary>
    /// <typeparam name="T">
    /// Payload type. Typically a small DTO carrying the original RPC call and any
    /// per-request metadata the caller needs to replay later.
    /// </typeparam>
    public sealed class RpcOrderingBuffer<T>
    {
        private struct Slot
        {
            public bool HasValue;
            public long RequestId;
            public T Payload;
        }

        private readonly Slot[] _slots;
        private int _head;
        private int _count;
        private long _lastDispatchedRequestId;

        /// <summary>
        /// Total ring capacity. Calls beyond <see cref="LastDispatchedRequestId"/> + Capacity
        /// cannot be stashed and will return <see cref="StashResult.Overflow"/>.
        /// </summary>
        public int Capacity => _slots.Length;

        /// <summary>Number of currently parked calls.</summary>
        public int Count => _count;

        /// <summary>True when no calls are parked.</summary>
        public bool IsEmpty => _count == 0;

        /// <summary>The highest <c>RequestId</c> that has been dispatched (drained or processed in-order).</summary>
        public long LastDispatchedRequestId => _lastDispatchedRequestId;

        /// <summary>The next <c>RequestId</c> the buffer is willing to dispatch in-line.</summary>
        public long NextExpectedRequestId => _lastDispatchedRequestId + 1;

        public RpcOrderingBuffer(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive");
            _slots = new Slot[capacity];
        }

        /// <summary>
        /// Classify <paramref name="requestId"/> against the current dispatch baseline.
        /// Pure query — does not mutate state.
        /// </summary>
        public RequestPosition Classify(long requestId)
        {
            if (requestId <= _lastDispatchedRequestId) return RequestPosition.Stale;
            if (requestId == _lastDispatchedRequestId + 1) return RequestPosition.NextExpected;
            return RequestPosition.OutOfOrder;
        }

        /// <summary>
        /// Park a call: one that arrived ahead of its predecessors, or the next expected one when it
        /// ran without an answer and has to run again before anything else.
        /// </summary>
        public StashResult TryStash(long requestId, T payload)
        {
            long offset = requestId - (_lastDispatchedRequestId + 1);
            if (offset < 0)
                return StashResult.Stale;
            if (offset >= _slots.Length)
                return StashResult.Overflow;

            int slotIndex = (_head + (int)offset) % _slots.Length;
            ref var slot = ref _slots[slotIndex];
            if (slot.HasValue && slot.RequestId == requestId)
                return StashResult.Duplicate;

            slot.HasValue = true;
            slot.RequestId = requestId;
            slot.Payload = payload;
            _count++;
            return StashResult.Stashed;
        }

        /// <summary>The parked call that is next in order, left in place. False when that id is missing.</summary>
        public bool TryPeekNext(out T payload)
        {
            ref var slot = ref _slots[_head];
            var ready = _count > 0 && slot.HasValue && slot.RequestId == _lastDispatchedRequestId + 1;
            payload = ready ? slot.Payload : default!;
            return ready;
        }

        /// <summary>
        /// If the head slot holds the next expected <c>RequestId</c>, pop it and advance
        /// both the head and <see cref="LastDispatchedRequestId"/>. Returns false if the
        /// head is empty (gap not yet filled) or the buffer is empty.
        /// </summary>
        public bool TryDequeueNext(out long requestId, out T payload)
        {
            if (_count == 0)
            {
                requestId = 0;
                payload = default!;
                return false;
            }

            ref var slot = ref _slots[_head];
            if (!slot.HasValue || slot.RequestId != _lastDispatchedRequestId + 1)
            {
                requestId = 0;
                payload = default!;
                return false;
            }

            requestId = slot.RequestId;
            payload = slot.Payload;

            slot.HasValue = false;
            slot.RequestId = 0;
            slot.Payload = default!;
            _count--;
            _head = (_head + 1) % _slots.Length;
            _lastDispatchedRequestId = requestId;
            return true;
        }

        /// <summary>
        /// Mark <paramref name="requestId"/> as dispatched in-line (not via the stash) and
        /// advance the head past its conceptual slot. The caller must have observed that
        /// <see cref="Classify"/> returned <see cref="RequestPosition.NextExpected"/> for
        /// this <paramref name="requestId"/>; mismatched calls are silently ignored to
        /// keep the buffer self-consistent under unexpected control flow.
        /// </summary>
        public void MarkDispatchedInOrder(long requestId)
        {
            if (requestId != _lastDispatchedRequestId + 1)
                return;

            _lastDispatchedRequestId = requestId;
            _head = (_head + 1) % _slots.Length;
            // The slot at the old head was conceptually the home of this requestId, but
            // since the call arrived in-order it was never populated — nothing to clear.
        }

        /// <summary>
        /// Drop all parked calls and reset the dispatch baseline to zero. Used when the
        /// containing session is reset (supersede / disconnect / hard terminate).
        /// </summary>
        public void Reset()
        {
            ClearSlots();
            _lastDispatchedRequestId = 0;
        }

        /// <summary>Drop all parked calls; the next expected id stays the same.</summary>
        public void DropParked() => ClearSlots();

        /// <summary>
        /// 0.24.0+ Restore the dispatch baseline after persistent-state rehydration. Used by
        /// <c>SessionManagerGrain.OnActivateAsync</c> to pick up where the previous activation
        /// left off — without this, the buffer starts at 0 and any incoming RPC with id
        /// greater than 0 would be classified as <see cref="RequestPosition.OutOfOrder"/>
        /// (stash-and-wait), even though the client has long since moved past that point.
        /// <para>
        /// Also honours an externally-reported "client says it's seen results up to X" via the
        /// Resume-side <c>SessionConnectRequest.LastCompletedRequestId</c> — the grain takes
        /// the max of persisted and reported to skip over a gap where the server lost some
        /// responses that the client did receive (idempotency cache eviction or crash before
        /// persistence write).
        /// </para>
        /// <para>
        /// Idempotent: only advances forward — passing a smaller value than current is a no-op
        /// so concurrent callers can race without rewind.
        /// </para>
        /// </summary>
        public void AdvanceLastDispatched(long requestId)
        {
            // A value this close to the top would overflow lastDispatched + 1 + capacity; no real
            // client gets there, so it is a malformed report and is ignored.
            if (requestId <= _lastDispatchedRequestId || requestId > MaxRequestId - _slots.Length) return;

            // Parked calls at or below the new baseline are ones the client reports complete: drop
            // them, and move the head with the baseline so later ids still map to their slots.
            long steps = requestId - _lastDispatchedRequestId;
            if (_count > 0)
            {
                if (steps >= _slots.Length)
                {
                    ClearSlots();
                }
                else
                {
                    for (long i = 0; i < steps; i++)
                    {
                        ref var slot = ref _slots[_head];
                        if (slot.HasValue)
                        {
                            slot.HasValue = false;
                            slot.RequestId = 0;
                            slot.Payload = default!;
                            _count--;
                        }
                        _head = (_head + 1) % _slots.Length;
                    }
                }
            }
            _lastDispatchedRequestId = requestId;
        }

        /// <summary>Largest request id the buffer accepts; see <see cref="AdvanceLastDispatched"/>.</summary>
        public const long MaxRequestId = long.MaxValue / 2;

        private void ClearSlots()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                _slots[i].HasValue = false;
                _slots[i].Payload = default!;
                _slots[i].RequestId = 0;
            }
            _head = 0;
            _count = 0;
        }
    }

    /// <summary>
    /// Position of a <c>RequestId</c> relative to the buffer's dispatch baseline.
    /// </summary>
    public enum RequestPosition
    {
        /// <summary>Already dispatched (resend / late duplicate).</summary>
        Stale,

        /// <summary>Exactly the next expected request — safe to process in-line.</summary>
        NextExpected,

        /// <summary>Future request — must be stashed until predecessors arrive.</summary>
        OutOfOrder,
    }

    /// <summary>
    /// Outcome of <see cref="RpcOrderingBuffer{T}.TryStash"/>.
    /// </summary>
    public enum StashResult
    {
        /// <summary>The call was successfully parked.</summary>
        Stashed,

        /// <summary>An entry with the same <c>RequestId</c> was already parked. Caller may log.</summary>
        Duplicate,

        /// <summary>
        /// The call's offset from <c>NextExpectedRequestId</c> exceeds capacity. The buffer
        /// has not been mutated; the caller should treat this as a fatal stall and terminate
        /// the session.
        /// </summary>
        Overflow,

        /// <summary>
        /// The call is older than <c>LastDispatchedRequestId</c> (resend / duplicate that
        /// missed the idempotency cache). The buffer has not been mutated.
        /// </summary>
        Stale,
    }
}
