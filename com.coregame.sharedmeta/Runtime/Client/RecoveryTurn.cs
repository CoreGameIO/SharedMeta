namespace SharedMeta.Client
{
    internal enum RecoveryRequest
    {
        None,
        /// <summary>The server has no session for this connection.</summary>
        Resume,
        /// <summary>The network is back, and the running attempt may belong to the connection before.</summary>
        Dial,
    }

    /// <summary>
    /// The right to open a session, for the first connect as well as for a recovery. One attempt at a
    /// time has it: two would replace each other's sessions. What asks for another attempt meanwhile
    /// is remembered for the end of the turn. Every member is called under the dispatcher's lock.
    /// </summary>
    internal sealed class RecoveryTurn
    {
        private long _lastTurn;
        private RecoveryRequest _request;
        private bool _lostConnection;

        /// <summary>The turn that is running; 0 with none.</summary>
        public long Current { get; private set; }

        public bool IsTaken => Current != 0;

        /// <summary>
        /// Another device took the player over during this turn. It must not open a session any more:
        /// that would take the player back.
        /// </summary>
        public bool IsRevoked { get; private set; }

        /// <returns>The turn, or 0 while another is running.</returns>
        public long TryBegin(RecoveryRequest request = RecoveryRequest.None)
        {
            if (IsTaken)
            {
                // Without a drop the running attempt is as good as the one asked for. A game that
                // answers every failure with a new attempt would otherwise dial without a pause.
                if (request == RecoveryRequest.Dial && !_lostConnection) return 0;
                if (request > _request) _request = request;
                return 0;
            }
            _request = RecoveryRequest.None;
            _lostConnection = false;
            return Current = ++_lastTurn;
        }

        /// <summary>
        /// Ends the turn and tells what was asked for during it. Does nothing for a turn that has ended
        /// already, as one given up because its attempt hangs.
        /// </summary>
        public RecoveryRequest End(long turn)
        {
            if (turn != Current) return RecoveryRequest.None;
            Current = 0;
            IsRevoked = false;
            return _request;
        }

        public void NoteLostConnection() => _lostConnection = true;

        public void Revoke() => IsRevoked = IsTaken;
    }
}
