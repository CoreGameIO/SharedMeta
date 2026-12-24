using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SharedMeta.Client
{
    /// <summary>
    /// What became of the client's session: whether there is one, whether its connection stands, whether
    /// another device has the player, and what a session that has to replace a lost one must subscribe.
    /// Every member is called under the dispatcher's lock.
    /// </summary>
    internal sealed class SessionLifecycle
    {
        internal const string TakenOverMeanwhile = "Another device took the player over while the session was being opened.";
        private static readonly TimeSpan OwnNoticeLimit = TimeSpan.FromSeconds(30);

        private List<EntityKey>? _owed;
        private int _drops;
        private int _returns;
        // The connection the server was last asked for a session on; it may have opened one there even
        // if the client never got the answer. Null when the server has none for sure.
        private string? _askedOn;
        // Notices about this client's own replaced sessions that may still come.
        private int _ownNotices;
        private DateTime _ownNoticeDeadline;

        /// <summary>The session, also while its connection is down; empty when there is none.</summary>
        public Guid Id { get; private set; }

        public bool IsConnected { get; private set; }

        /// <summary>Another device has the player. Only the game may connect again.</summary>
        public bool IsTakenOver { get; private set; }

        /// <summary>How often the server said that this connection has no session.</summary>
        public int EndsByServer { get; private set; }

        /// <summary>The entities the next new session has to subscribe; null when no such session is owed.</summary>
        public IReadOnlyList<EntityKey>? Owed => _owed;

        /// <summary>There is a session to resume, or a new one is owed for a lost one.</summary>
        public bool CanRecover => Id != Guid.Empty || _owed != null;

        /// <summary>What the connection was like when the server was asked for a session.</summary>
        internal readonly struct Opening
        {
            public readonly int Drops;
            public readonly int Returns;
            public readonly bool WasTakenOver;

            public Opening(int drops, int returns, bool wasTakenOver)
            {
                Drops = drops;
                Returns = returns;
                WasTakenOver = wasTakenOver;
            }
        }

        /// <param name="id">The session to resume; empty for a new one.</param>
        public Opening BeginOpening(Guid id, bool isNew, string connectionId)
        {
            Id = id;
            // Replacing a session of this very connection, the server tells the connection that it was
            // taken over, once for each. After a lost answer the next one can begin before the notice
            // of the first has come. Any further notice is about another device.
            if (isNew)
            {
                var stillDue = DateTime.UtcNow < _ownNoticeDeadline ? _ownNotices : 0;
                _ownNotices = _askedOn == connectionId ? stillDue + 1 : 0;
                _ownNoticeDeadline = DateTime.MaxValue;
            }
            _askedOn = connectionId;
            return new Opening(_drops, _returns, IsTakenOver);
        }

        /// <summary>Throws when the session the server has just opened is of no use any more.</summary>
        /// <param name="endsWhenAnswered"><see cref="EndsByServer"/> when the answer arrived.</param>
        public void EnsureUsable(Opening opening, int endsWhenAnswered, bool transportConnected)
        {
            if (IsTakenOver && !opening.WasTakenOver) throw new InvalidOperationException(TakenOverMeanwhile);
            // The session is bound to a connection that is gone. Taken for connected, the client would
            // stop waiting for the network and never dial again.
            if (opening.Returns != _returns || (opening.Drops != _drops && !transportConnected))
                throw new IOException("The connection dropped while the session was being opened.");
            // With no session before it, nothing would recover this one.
            if (endsWhenAnswered != EndsByServer && !CanRecover)
                throw new IOException("The server ended the session while it was being opened.");
        }

        /// <param name="endsWhenAnswered"><see cref="EndsByServer"/> when the answer arrived.</param>
        public void Opened(Guid id, bool isNew, int endsWhenAnswered)
        {
            Id = id;
            // Ended by the server right after it was opened: the recovery asked for then is next.
            IsConnected = endsWhenAnswered == EndsByServer;
            IsTakenOver = false;
            if (isNew) _owed = null;
            if (_ownNotices > 0) _ownNoticeDeadline = DateTime.UtcNow + OwnNoticeLimit;
        }

        public void Refused() => IsConnected = false;

        /// <summary>The transport lost the network and tries to get back by itself.</summary>
        public void ConnectionInterrupted()
        {
            IsConnected = false;
            _drops++;
        }

        /// <summary>The transport is back by itself. The session is not bound to the connection yet.</summary>
        public void ConnectionReturned() => _returns++;

        public void ConnectionClosed()
        {
            ConnectionInterrupted();
            // The notice about our own previous session goes to the connection that had it. An
            // interrupted one can still get it: a polling transport comes back as the same connection.
            _ownNotices = 0;
            _askedOn = null;
        }

        /// <returns>Whether there is anything to recover.</returns>
        public bool EndedByServer()
        {
            EndsByServer++;
            if (!CanRecover) return false;
            IsConnected = false;
            return true;
        }

        /// <summary>The server does not have the session any more.</summary>
        /// <returns>The lost session.</returns>
        public Guid Lost()
        {
            var lost = Id;
            Id = Guid.Empty;
            IsConnected = false;
            _askedOn = null;
            return lost;
        }

        /// <summary>A new session is owed, and it has to subscribe these entities.</summary>
        public void Owe(IEnumerable<EntityKey> entities) => _owed = entities.ToList();

        /// <summary>Adds to what the owed session has to subscribe, and makes one owed if none is.</summary>
        public void OweAlso(EntityKey entity)
        {
            _owed ??= new List<EntityKey>();
            if (!_owed.Contains(entity)) _owed.Add(entity);
        }

        public void OweNothing() => _owed = null;

        /// <returns>False when this is not news, or is about the session this client has replaced itself.</returns>
        public bool TryTakeOver(out bool ownNotice)
        {
            ownNotice = false;
            if (IsTakenOver) return false;
            if (_ownNotices > 0 && DateTime.UtcNow < _ownNoticeDeadline)
            {
                _ownNotices--;
                ownNotice = true;
                return false;
            }
            _ownNotices = 0;
            IsTakenOver = true;
            IsConnected = false;
            _askedOn = null;
            _owed = null;
            return true;
        }

        /// <summary>Forgets the session, for the game to start a new one.</summary>
        public void Reset()
        {
            Id = Guid.Empty;
            IsConnected = false;
            IsTakenOver = false;
            _owed = null;
        }
    }
}
