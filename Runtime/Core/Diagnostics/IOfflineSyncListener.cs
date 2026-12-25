using System;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>
    /// Snapshot of client-side offline queue and reconnect state delivered to
    /// <see cref="IOfflineSyncListener"/> on the game-loop thread.
    /// </summary>
    public readonly struct OfflineSyncState : IEquatable<OfflineSyncState>
    {
        /// <summary>Number of pending background Optimistic calls waiting to sync.</summary>
        public int OptimisticPendingCount { get; init; }

        /// <summary>
        /// Number of pending blocking (non-Optimistic, e.g. Server / ServerPatch / ServerReplace)
        /// calls waiting for connectivity and server completion.
        /// </summary>
        public int BlockingPendingCount { get; init; }

        /// <summary>
        /// True when transport reconnect retries were exhausted and the client is sleeping in
        /// <see cref="Transport.ConnectionStatus.WaitingForNetwork"/> while probing for network recovery.
        /// </summary>
        public bool IsWaitingForNetwork { get; init; }

        /// <summary>Total number of pending calls (Optimistic + blocking).</summary>
        public int TotalPendingCount => OptimisticPendingCount + BlockingPendingCount;

        /// <summary>True when at least one blocking Server-mode barrier call is waiting.</summary>
        public bool HasBlockingBarrier => BlockingPendingCount > 0;

        public bool Equals(OfflineSyncState other)
            => OptimisticPendingCount == other.OptimisticPendingCount
               && BlockingPendingCount == other.BlockingPendingCount
               && IsWaitingForNetwork == other.IsWaitingForNetwork;

        public override bool Equals(object? obj)
            => obj is OfflineSyncState other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(OptimisticPendingCount, BlockingPendingCount, IsWaitingForNetwork);

        public static bool operator ==(OfflineSyncState left, OfflineSyncState right) => left.Equals(right);
        public static bool operator !=(OfflineSyncState left, OfflineSyncState right) => !left.Equals(right);
    }

    /// <summary>
    /// Listener for client-side offline queue state. Invoked from
    /// <c>ProcessPendingBroadcasts()</c> on the game-loop thread whenever counts or
    /// network-wait state change, so UI badges and barrier modals can update directly.
    /// </summary>
    public interface IOfflineSyncListener
    {
        /// <summary>
        /// Called when <see cref="OfflineSyncState"/> changes (e.g. Optimistic calls queued,
        /// blocking Server barrier entered, WaitingForNetwork entered/exited, queue drained).
        /// </summary>
        void OnOfflineSyncStateChanged(OfflineSyncState state);

        /// <summary>
        /// Called when a new call hits <c>OfflineQueueOptions.MaxQueuedCalls</c>.
        /// May be invoked on the calling thread of <c>SendAsync</c>.
        /// </summary>
        void OnQueueLimitReached(int queuedCount, int maxQueuedCalls) { }

        /// <summary>
        /// Called when a persisted WAL from an older app build could not be drained (or
        /// <c>WalVersionMismatchPolicy.Discard</c> is configured) and was discarded.
        /// </summary>
        void OnWalDiscardedVersionMismatch(string reason, int discardedCount) { }

        /// <summary>
        /// Called when a persisted WAL entry was permanently dropped (business error from the
        /// server, rejected method on upgrade drain, permanent entity subscribe refusal, or
        /// <c>MetaClient.DiscardOfflineProgressAsync</c>).
        /// </summary>
        void OnWalEntryDropped(string entityId, ushort methodId, string reason) { }

        /// <summary>
        /// Called when a new session starts on a server that does not allow offline play
        /// (<c>EntityGrainOptions.OfflineReplayWindow</c>): the calls made offline and not sent yet are
        /// dropped, and the game goes on from the server's state.
        /// </summary>
        void OnOfflineProgressRefused(int callCount) { }

        /// <summary>
        /// Called when persisted WAL entries older than <c>OfflineQueueOptions.MaxWalAge</c>
        /// were dropped on startup.
        /// </summary>
        void OnWalExpired(int expiredCount) { }
    }
}
