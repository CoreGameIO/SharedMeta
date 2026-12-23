using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// What the server has for one polling connection, until a poll takes it. Each message is taken once.
    /// </summary>
    internal class HttpPollingBroadcastSender : IBroadcastSender
    {
        private readonly object _lock = new();
        private readonly List<Action<PollResponse>> _queue = new();
        // The place of the queue's head among all the messages there have been.
        private long _taken;
        private int _handshakes;
        private Guid _session;
        private TaskCompletionSource _changed = NewSignal();

        public void SendBroadcast(SessionResponse message) => Enqueue(r => (r.Broadcasts ??= new()).Add(message));
        public void SendNotice(SessionNotice notice) => Enqueue(r => (r.Notices ??= new()).Add(notice));
        public void SendSessionTerminated(string reason) => Enqueue(r => r.SessionTerminated = reason);
        public void SendEntityDeactivating(string entityId) => Enqueue(r => (r.DeactivatingEntities ??= new()).Add(entityId));

        /// <summary>
        /// Takes everything there is, or waits for something. Empty after the timeout, or when another
        /// session replaces the one the poll is for.
        /// </summary>
        /// <param name="session">Null when the client does not say it: the current one.</param>
        public async Task<PollResponse> WaitForMessagesAsync(Guid? session, TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var wasCurrent = false;
            while (true)
            {
                Task changed;
                lock (_lock)
                {
                    session ??= _session;
                    // The client would drop what is meant for its new session. One that did not hear of
                    // it goes on polling, so a poll that comes too late has to wait like any other.
                    var isCurrent = session == _session;
                    if (wasCurrent && !isCurrent) return new PollResponse();
                    wasCurrent = isCurrent;
                    if (isCurrent && _queue.Count > 0 && _handshakes == 0 && !cts.IsCancellationRequested) return Take();
                    changed = _changed.Task;
                }

                try { await changed.WaitAsync(cts.Token); }
                catch (OperationCanceledException) { return new PollResponse(); }
            }
        }

        /// <summary>
        /// Until the handshake ends it is not known whose the messages are, so no poll gets any.
        /// </summary>
        /// <returns>For <see cref="EndHandshake"/>.</returns>
        public long BeginHandshake()
        {
            lock (_lock)
            {
                _handshakes++;
                return _taken + _queue.Count;
            }
        }

        /// <param name="begun">What <see cref="BeginHandshake"/> returned.</param>
        /// <param name="opened">The session the connection has now; null when the handshake failed.</param>
        public void EndHandshake(long begun, Guid? opened)
        {
            lock (_lock)
            {
                _handshakes--;
                if (opened is { } session && session != _session)
                {
                    _session = session;
                    // Messages of the session before.
                    var old = (int)Math.Max(0, begun - _taken);
                    _queue.RemoveRange(0, old);
                    _taken += old;
                }
                Signal();
            }
        }

        private void Enqueue(Action<PollResponse> addTo)
        {
            lock (_lock)
            {
                _queue.Add(addTo);
                Signal();
            }
        }

        private PollResponse Take()
        {
            var response = new PollResponse();
            foreach (var addTo in _queue) addTo(response);
            _taken += _queue.Count;
            _queue.Clear();
            return response;
        }

        private void Signal()
        {
            _changed.SetResult();
            _changed = NewSignal();
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
