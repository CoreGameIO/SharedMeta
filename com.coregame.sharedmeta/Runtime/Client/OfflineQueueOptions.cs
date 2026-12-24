using System;
using SharedMeta.Core.Diagnostics;

namespace SharedMeta.Client
{
    /// <summary>
    /// Opt-in configuration for queueing Optimistic calls and holding unsent Server barriers
    /// while offline. Leaving <see cref="MetaClientOptions.Offline"/> <c>null</c> preserves
    /// standard online-only behavior.
    /// </summary>
    /// <remarks>
    /// The server has to allow offline play (<c>EntityGrainOptions.OfflineReplayWindow</c>). While it does
    /// not, <see cref="HoldUnsentCallsAcrossSessionLoss"/> and <see cref="Storage"/> have no effect.
    /// </remarks>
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

        /// <summary>
        /// Optional persistent storage (e.g. <see cref="FileOfflineStorage"/>) for durable WAL
        /// frames and per-entity checkpoints across process restarts and cold offline launches.
        /// Default: <c>null</c> (in-memory only).
        /// </summary>
        public IOfflineStorage? Storage { get; set; }

        /// <summary>
        /// Strategy when the app restarts after an update (<c>ClientSignatureHash</c> or
        /// <c>ClientAppVersion</c> changed) while a persisted WAL from the previous build is still
        /// non-empty. Default: <see cref="WalVersionMismatchPolicy.DrainWithOldSignature"/>.
        /// </summary>
        public WalVersionMismatchPolicy VersionMismatchPolicy { get; set; } = WalVersionMismatchPolicy.DrainWithOldSignature;

        /// <summary>
        /// How many times one <see cref="MetaClient.ConnectAsync()"/> tries to send the previous
        /// build's WAL when the server answers with a temporary error. A lost connection is not
        /// retried here. When every attempt fails, <c>ConnectAsync</c> throws
        /// <see cref="OfflineWalDrainException"/> and the WAL stays on disk. Default: 3.
        /// </summary>
        public int DrainAttempts { get; set; } = 3;

        /// <summary>
        /// Optional maximum age of persisted WAL entries loaded at startup. Entries older than
        /// this are dropped via <see cref="IOfflineSyncListener.OnWalExpired"/>. Default:
        /// <c>null</c> (no client-side expiry — safe for <c>EntityScope.Private</c> entities whose
        /// server idempotency marks do not expire by age).
        /// <para>
        /// <b>Required for non-<c>Private</c> entities:</b> if you explicitly opt a
        /// <c>Shared</c> or <c>Global</c> state type into <see cref="CheckpointStateTypes"/>,
        /// you must set <see cref="MaxWalAge"/> strictly smaller than the server's
        /// <c>EntityGrainOptions.IdempotencyMarkRetention</c> (default 2 h; see
        /// <see cref="ServerNonPrivateMarkRetention"/>) or WAL persistence for that non-Private
        /// state is refused to prevent duplicate execution.
        /// </para>
        /// </summary>
        public TimeSpan? MaxWalAge { get; set; }

        /// <summary>
        /// Expected server <c>EntityGrainOptions.IdempotencyMarkRetention</c> for non-<c>Private</c>
        /// (<c>Shared</c> / <c>Global</c>) entities. Used to validate <see cref="MaxWalAge"/> when
        /// a non-<c>Private</c> state type is explicitly opted into <see cref="CheckpointStateTypes"/>.
        /// Default: 2 hours (matches server default). A server with <c>OfflineReplayWindow</c> set keeps the
        /// marks at least for that window plus an hour, so this can be raised to it.
        /// </summary>
        public TimeSpan ServerNonPrivateMarkRetention { get; set; } = TimeSpan.FromHours(2);

        /// <summary>
        /// Interval (in ms) for periodic background <c>fsync</c> of dirty WAL data (protects
        /// against sudden device power loss without stalling per-call writes). Does not delete
        /// the WAL header while online (header cleanup runs on explicit
        /// <see cref="MetaClient.FlushOfflineStorageAsync"/> /
        /// <see cref="MetaClient.SaveOfflineCheckpointsAsync"/> / <see cref="MetaClient.DisposeAsync"/>).
        /// Set to 0 to disable the timer. Default: 30,000 ms.
        /// </summary>
        public int StorageFlushIntervalMs { get; set; } = 30_000;

        /// <summary>
        /// Soft size threshold (in bytes) for lazy compaction/truncation of <c>wal.bin</c> while
        /// online. Default: 256 KB.
        /// </summary>
        public long MaxWalFileBytes { get; set; } = 256 * 1024;

        /// <summary>
        /// Optional filter of state type full names (<c>typeof(TState).FullName</c>) to persist
        /// (WAL and checkpoints).
        /// <para>
        /// When <c>null</c> (default), <b>only <see cref="EntityScope.Private"/></b> entities are
        /// persisted to WAL and checkpoints; <see cref="EntityScope.Shared"/> and
        /// <see cref="EntityScope.Global"/> entities stay in-memory only.
        /// </para>
        /// <para>
        /// Including a <c>Shared</c> or <c>Global</c> state type explicitly opts it in; WAL
        /// persistence for non-<c>Private</c> states additionally requires <see cref="MaxWalAge"/>
        /// to be set strictly less than <see cref="ServerNonPrivateMarkRetention"/>.
        /// </para>
        /// </summary>
        public System.Collections.Generic.HashSet<string>? CheckpointStateTypes { get; set; }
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

    /// <summary>
    /// Thrown by <see cref="MetaClient.ConnectAsync()"/> when the offline progress saved on the
    /// device could not be sent. The progress is kept: call <c>ConnectAsync</c> again to retry, or
    /// <see cref="MetaClient.DiscardOfflineProgressAsync"/> first to continue without it.
    /// </summary>
    public sealed class OfflineWalDrainException : System.IO.IOException
    {
        /// <summary>
        /// True when the server answered and failed: retrying helps only once the server recovers.
        /// False when the connection was lost, which says nothing about the saved progress.
        /// </summary>
        public bool ServerResponded { get; }

        /// <summary>
        /// Saved calls the server has not confirmed. Can include calls it already applied when the
        /// failure came before the server reported them.
        /// </summary>
        public int UnconfirmedCalls { get; }

        public OfflineWalDrainException(string reason, int unconfirmedCalls, bool serverResponded, Exception? inner = null)
            : base($"Offline progress was not sent ({unconfirmedCalls} call(s) kept on the device): {reason}", inner)
        {
            UnconfirmedCalls = unconfirmedCalls;
            ServerResponded = serverResponded;
        }
    }
}
