using System;
using SharedMeta.Core.Diagnostics;

namespace SharedMeta.Client
{
    /// <summary>
    /// Opt-in configuration for queueing Optimistic calls and holding unsent Server barriers
    /// while offline. Leaving <see cref="MetaClientOptions.Offline"/> <c>null</c> preserves
    /// standard online-only behavior.
    /// </summary>
    public sealed class OfflineQueueOptions
    {
        /// <summary>
        /// When false (default), <see cref="IConnectionHealthListener"/> only counts blocking
        /// (non-Optimistic) calls toward <see cref="ConnectionHealthStatus.Slow"/> and
        /// <see cref="ConnectionHealthStatus.Unresponsive"/>. Background Optimistic calls
        /// accumulated offline do not trigger connection-issue dialogs.
        /// </summary>
        public bool CountOptimisticInBlockingHealth { get; set; } = false;

        /// <summary>
        /// When true (default), calls issued while <c>!IsSessionConnected</c> are not pushed into
        /// a dead transport and unsent calls (including Server barriers) are preserved across
        /// session loss alongside idempotent Optimistic calls. Automatically enables
        /// <see cref="PendingOnSessionLost.ResendIdempotent"/> unless explicitly overridden on
        /// <see cref="MetaClientOptions.PendingOnSessionLost"/>.
        /// </summary>
        public bool HoldUnsentCallsAcrossSessionLoss { get; set; } = true;

        /// <summary>
        /// Soft/hard cap on the number of queued pending calls on the client. 0 = unlimited.
        /// Default: 2000.
        /// </summary>
        public int MaxQueuedCalls { get; set; } = 2000;

        /// <summary>
        /// When true, issuing a new non-Optimistic (blocking) call once <see cref="MaxQueuedCalls"/>
        /// is reached fails the returned task with <see cref="OfflineQueueFullException"/> (in
        /// addition to notifying <see cref="IOfflineSyncListener.OnQueueLimitReached"/>). Optimistic
        /// calls already executed locally before queueing, so they always notify the listener and
        /// remain queued rather than throwing and desyncing local state. Default: false.
        /// </summary>
        public bool RejectWhenQueueFull { get; set; } = false;

        /// <summary>
        /// When true (default), exhausting transport reconnect attempts transitions into
        /// <see cref="Core.Transport.ConnectionStatus.WaitingForNetwork"/> with periodic probing
        /// instead of stopping at terminal <see cref="Core.Transport.ConnectionStatus.Failed"/>.
        /// </summary>
        public bool WaitForNetworkOnExhaustedReconnect { get; set; } = true;

        /// <summary>
        /// Interval (in ms) between background reconnect probes while in
        /// <see cref="Core.Transport.ConnectionStatus.WaitingForNetwork"/>. Set to 0 to disable
        /// background probing and rely solely on explicit <see cref="MetaClient.TryReconnectNowAsync"/>
        /// calls. Default: 15,000 ms.
        /// </summary>
        public int NetworkWaitProbeIntervalMs { get; set; } = 15_000;

        /// <summary>
        /// Optional UI listener notified on the game-loop thread from
        /// <c>ProcessPendingBroadcasts()</c> when offline queue counts or network-wait state change.
        /// </summary>
        public IOfflineSyncListener? SyncListener { get; set; }
    }

    /// <summary>
    /// Thrown when <see cref="OfflineQueueOptions.MaxQueuedCalls"/> is reached and
    /// <see cref="OfflineQueueOptions.RejectWhenQueueFull"/> is enabled.
    /// </summary>
    public sealed class OfflineQueueFullException : InvalidOperationException
    {
        public int QueuedCount { get; }
        public int MaxQueuedCalls { get; }

        public OfflineQueueFullException(int queuedCount, int maxQueuedCalls)
            : base($"Offline queue limit reached ({queuedCount}/{maxQueuedCalls}).")
        {
            QueuedCount = queuedCount;
            MaxQueuedCalls = maxQueuedCalls;
        }
    }
}
