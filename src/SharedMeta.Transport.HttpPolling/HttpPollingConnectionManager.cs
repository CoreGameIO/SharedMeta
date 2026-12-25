using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// Manages per-connection state for HTTP polling connections.
    /// Each connection is identified by a client-generated connectionId.
    /// Handles inactivity cleanup when clients stop polling.
    /// </summary>
    public class HttpPollingConnectionManager : IDisposable
    {
        private readonly IMetaConnectionHandlerFactory _handlerFactory;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<HttpPollingConnectionManager> _logger;
        private readonly ConcurrentDictionary<string, ConnectionState> _connections = new();
        private readonly Timer _cleanupTimer;
        private readonly TimeSpan _inactivityTimeout;

        public HttpPollingConnectionManager(
            IMetaConnectionHandlerFactory handlerFactory,
            ILoggerFactory loggerFactory,
            TimeSpan? inactivityTimeout = null)
        {
            _handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _logger = loggerFactory.CreateLogger<HttpPollingConnectionManager>();
            _inactivityTimeout = inactivityTimeout ?? TimeSpan.FromMinutes(2);

            // Cleanup check every 30 seconds
            _cleanupTimer = new Timer(CleanupInactive, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        /// <summary>
        /// Get or create connection state, binding it to the authenticated subject that created it.
        /// Returns null when <paramref name="subject"/> does not match the owner an existing
        /// connection was bound to — see <see cref="ConnectionState.OwnerSubject"/>.
        /// </summary>
        public ConnectionState? GetOrCreateConnection(string connectionId, string? subject)
        {
            var state = _connections.GetOrAdd(connectionId, id =>
            {
                var broadcastSender = new HttpPollingBroadcastSender();
                var handler = _handlerFactory.Create(id, broadcastSender);

                _logger.LogInformation("HTTP polling connection created: {ConnectionId} (subject={Subject})",
                    id, subject ?? "<anonymous>");

                return new ConnectionState(id, handler, broadcastSender, subject);
            });

            if (!state.MatchesOwner(subject))
            {
                _logger.LogWarning(
                    "HTTP polling connection {ConnectionId} is bound to a different subject — rejecting handshake from {Subject}",
                    connectionId, subject ?? "<anonymous>");
                return null;
            }

            return state;
        }

        /// <summary>
        /// Get existing connection or null.
        /// </summary>
        public ConnectionState? GetConnection(string connectionId)
        {
            _connections.TryGetValue(connectionId, out var state);
            return state;
        }

        /// <summary>
        /// Touch connection (update last activity timestamp).
        /// </summary>
        public void Touch(string connectionId)
        {
            if (_connections.TryGetValue(connectionId, out var state))
            {
                state.LastActivity = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Explicitly remove a connection (client disconnect).
        /// </summary>
        public Task RemoveConnectionAsync(string connectionId)
            => RemoveConnectionAsync(connectionId, MetaSessionEndReason.TransportDrop);

        private async Task RemoveConnectionAsync(string connectionId, MetaSessionEndReason reason)
        {
            if (_connections.TryRemove(connectionId, out var state))
            {
                _logger.LogInformation("HTTP polling connection removed: {ConnectionId} (player={PlayerId})",
                    connectionId, state.Handler.PlayerId);
                await state.Handler.OnDisconnectedAsync(reason);
                state.Handler.Dispose();
            }
        }

        internal void CleanupInactive(object? timerState)
        {
            var cutoff = DateTime.UtcNow - _inactivityTimeout;

            foreach (var kvp in _connections)
            {
                if (kvp.Value.LastActivity < cutoff)
                {
                    _logger.LogInformation("HTTP polling connection timed out: {ConnectionId} (player={PlayerId})",
                        kvp.Key, kvp.Value.Handler.PlayerId);
                    _ = RemoveConnectionAsync(kvp.Key, MetaSessionEndReason.InactivityTimeout);
                }
            }
        }

        /// <summary>
        /// Disconnect every open connection, notifying the session grains.
        /// Must run while the silo is still up — on host shutdown that means from
        /// <c>ApplicationStopping</c>, not from <see cref="Dispose"/>: the container is disposed
        /// after the silo has stopped, and grain calls then fail.
        /// </summary>
        public Task DisconnectAllAsync()
        {
            var removals = new List<Task>();
            foreach (var connectionId in _connections.Keys)
                removals.Add(RemoveConnectionAsync(connectionId, MetaSessionEndReason.ServerClose));
            return Task.WhenAll(removals);
        }

        public void Dispose()
        {
            _cleanupTimer.Dispose();

            // Normally empty: DisconnectAllAsync drained it on ApplicationStopping. Whatever is
            // left (manager used without MapMetaHttpPolling) gets a last-chance notify.
            foreach (var kvp in _connections)
            {
                kvp.Value.Handler.OnDisconnectedAsync(MetaSessionEndReason.ServerClose).Wait();
                kvp.Value.Handler.Dispose();
            }
            _connections.Clear();
        }
    }

    /// <summary>
    /// Per-connection state.
    /// </summary>
    public class ConnectionState
    {
        public string ConnectionId { get; }
        public IMetaConnectionHandler Handler { get; }
        internal HttpPollingBroadcastSender BroadcastSender { get; }
        public DateTime LastActivity { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// The authenticated subject ("sub" claim) that created this connection, or null when it
        /// was created anonymously. Every later request on this connection id must present the
        /// same subject.
        /// </summary>
        /// <remarks>
        /// Unlike SignalR — where the connection id is server-assigned and bound to the socket —
        /// the polling connection id is client-chosen and travels in a plain header. Without this
        /// binding it is the only per-request credential: anything that leaks one (logs, a proxy,
        /// a shared device) hands over the session, since no endpoint past the handshake looks at
        /// the token again.
        /// </remarks>
        public string? OwnerSubject { get; }

        /// <summary>
        /// True when <paramref name="subject"/> may act on this connection. An anonymously created
        /// connection accepts anyone — that deployment has no authenticated identity to protect
        /// (see <c>MetaTransportOptions.RequireAuthentication</c>).
        /// </summary>
        public bool MatchesOwner(string? subject)
            => OwnerSubject == null || string.Equals(OwnerSubject, subject, StringComparison.Ordinal);

        internal ConnectionState(string connectionId, IMetaConnectionHandler handler, HttpPollingBroadcastSender broadcastSender, string? ownerSubject = null)
        {
            ConnectionId = connectionId;
            Handler = handler;
            BroadcastSender = broadcastSender;
            OwnerSubject = ownerSubject;
        }
    }
}
