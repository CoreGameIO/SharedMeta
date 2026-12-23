using System;
using System.Collections.Generic;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// Policy when an app restarts after an update (<c>ClientSignatureHash</c> or
    /// <c>ClientAppVersion</c> changed) while a persisted WAL is still non-empty.
    /// </summary>
    public enum WalVersionMismatchPolicy
    {
        /// <summary>
        /// Open a temporary headless drain session under the persisted old
        /// <c>(ClientAppVersion, MetaClientSignature, ClientInstanceId)</c>, replay raw WAL bytes
        /// without local <c>Repredict</c>, close the drain session, wipe the old WAL, and connect
        /// normally under the new version. Falls back to <see cref="Discard"/> if the server
        /// rejects the old build.
        /// </summary>
        DrainWithOldSignature = 0,

        /// <summary>
        /// Discard the persisted WAL and old checkpoints immediately, invoke
        /// <see cref="Core.Diagnostics.IOfflineSyncListener.OnWalDiscardedVersionMismatch"/>, and
        /// boot fresh from the server.
        /// </summary>
        Discard = 1,
    }

    /// <summary>
    /// Result of <see cref="MetaClient.StartOfflineFirstAsync"/> /
    /// <see cref="MetaClient.ConnectOrStartOfflineAsync"/>.
    /// </summary>
    public enum OfflineConnectResult
    {
        /// <summary>Connected to the server online.</summary>
        Online = 0,

        /// <summary>
        /// Running locally in cold offline mode over persisted checkpoints and WAL. Services can
        /// be resolved via <see cref="MetaClient.GetServiceAsync{TApiClient}"/> and new
        /// idempotent Optimistic calls append to the WAL; background reconnect probes run
        /// automatically in <see cref="ConnectionStatus.WaitingForNetwork"/>.
        /// </summary>
        Offline = 1,

        /// <summary>
        /// No compatible offline checkpoints exist on disk (e.g. first install). An online
        /// <see cref="MetaClient.ConnectAsync"/> is required before offline play is possible.
        /// </summary>
        NoOfflineCache = 2,

        /// <summary>
        /// The app binary was upgraded while a persisted WAL from the previous version is still
        /// unsynced, and <see cref="WalVersionMismatchPolicy.DrainWithOldSignature"/> is active.
        /// Connect online once so <see cref="OfflineWalDrainer"/> can flush the old WAL before
        /// resuming offline play under the new version.
        /// </summary>
        RequiresOnlineDrainForUpgrade = 3,
    }

    /// <summary>
    /// Ephemeral header written once per <see cref="ClientInstanceId"/> while the WAL is active on
    /// disk, and deleted once all WAL entries are confirmed and flushed.
    /// </summary>
    public sealed class OfflineWalHeader
    {
        public Guid ClientInstanceId { get; set; }
        public long LastCallCounter { get; set; }
        public string PlayerId { get; set; } = "";
        public string? ClientAppVersion { get; set; }
        public ulong ClientSignatureHash { get; set; }
        public byte[]? ClientSignatureBytes { get; set; }
        public long LastServerTimeTicks { get; set; }
        public long SavedUtcTicks { get; set; }
    }

    /// <summary>
    /// One idempotent Optimistic call persisted in the append-only WAL.
    /// </summary>
    public sealed class OfflineWalEntry
    {
        public long CallCounter { get; set; }
        public string EntityId { get; set; } = "";
        public string StateTypeName { get; set; } = "";
        public ushort StateTypeId { get; set; }
        public ushort MethodId { get; set; }
        public byte[] Payload { get; set; } = Array.Empty<byte>();
        public long ServerTimeTicks { get; set; }
        public string? TraceParent { get; set; }
        public long CreatedAtUtcTicks { get; set; }
        /// <summary>
        /// Ephemeral client instance id that issued this call. Redundantly stored alongside
        /// <see cref="OfflineWalHeader.ClientInstanceId"/> so even if a sudden power loss wipes an
        /// un-fsynced <c>header.bin</c>, the next boot still recovers the exact <c>ClientInstanceId</c>.
        /// </summary>
        public Guid ClientInstanceId { get; set; }

        /// <summary>The call ran on other entities too (<see cref="ExecutionMode.CrossOptimistic"/>).</summary>
        public bool IsCrossOptimistic { get; set; }

        /// <summary>
        /// The cross-entity calls it made when it ran locally. Each entity is rebuilt from its own
        /// checkpoint, and the others may be older, newer or missing: this is what tells it its part
        /// of the call. Null for a call to one entity.
        /// </summary>
        public List<OfflineWalCrossCall>? CrossCalls { get; set; }

        internal OfflineWalEntry Clone() => (OfflineWalEntry)MemberwiseClone();
    }

    /// <summary>One cross-entity call made by a saved CrossOptimistic call, with the answer it got.</summary>
    public sealed class OfflineWalCrossCall
    {
        /// <summary>See <see cref="CrossEntityLocalResult.Path"/>.</summary>
        public string Path { get; set; } = "";
        public string EntityId { get; set; } = "";
        public string StateTypeName { get; set; } = "";
        public ushort MethodId { get; set; }
        public byte[] ArgsBytes { get; set; } = Array.Empty<byte>();
        /// <summary>Empty for a void method.</summary>
        public byte[] ResultBytes { get; set; } = Array.Empty<byte>();
    }

    /// <summary>
    /// Per-entity local state snapshot persisted on disk so a cold offline launch can hydrate the
    /// entity and replay only WAL entries with <c>CallCounter &gt; AppliedCallCounter</c>.
    /// </summary>
    public sealed class OfflineEntityCheckpoint
    {
        public string EntityId { get; set; } = "";
        public string StateTypeName { get; set; } = "";
        public long EntitySequenceNumber { get; set; }
        public byte[] StateBytes { get; set; } = Array.Empty<byte>();
        public byte[]? OptimisticRandomBytes { get; set; }
        public byte[]? NamedRandomsBytes { get; set; }
        public List<ConfigVersionEntry>? ConfigVersions { get; set; }
        /// <summary>
        /// Highest <c>CallCounter</c> already reflected inside <see cref="StateBytes"/>, with every
        /// call below it, made to the entity or from another one.
        /// Cold offline start replays only WAL entries with <c>CallCounter &gt; AppliedCallCounter</c>.
        /// </summary>
        public long AppliedCallCounter { get; set; }
        /// <summary>
        /// Of a server snapshot: see <see cref="SubscriptionResult.AppliedCrossCalls"/>. Null in a
        /// checkpoint of the local copy, which never contains a part of a call.
        /// </summary>
        public AppliedCrossCalls? AppliedCrossCalls { get; set; }
        public ulong ClientSignatureHash { get; set; }
        public string? ClientAppVersion { get; set; }
        public long CapturedAtUtcTicks { get; set; }
        public long LastServerTimeTicks { get; set; }
        public long SavedUtcTicks { get; set; }
    }

    /// <summary>
    /// Persistent local storage for offline WAL frames, ephemeral client instance header, and
    /// per-entity checkpoints. Implementations should store files outside cloud backup directories
    /// and hold an exclusive lock to prevent two processes from sharing one <c>ClientInstanceId</c>.
    /// </summary>
    /// <remarks>
    /// A method that could not write or delete throws; the client repeats it later. Calls
    /// (<see cref="AppendWalEntry"/>, <see cref="RewriteWalEntries"/>, <see cref="SaveHeader"/>,
    /// <see cref="ClearWalAndHeader"/>) come one at a time, while <see cref="Flush"/> and the checkpoint
    /// methods can run at the same time as them. Without <see cref="IsAvailable"/> every method does
    /// nothing.
    /// </remarks>
    public interface IOfflineStorage : IDisposable
    {
        /// <summary>
        /// True when storage is active and exclusively locked by this process. False when degraded
        /// to in-memory-only mode (e.g. another process holds the directory lock).
        /// </summary>
        bool IsAvailable { get; }

        /// <summary>
        /// Cached player id from the most recent offline header or checkpoint metadata, or null
        /// when no offline state exists on disk.
        /// </summary>
        string? TryGetLastPlayerId();

        /// <summary>Null when there is none, or it is damaged. Throws when it cannot be read.</summary>
        OfflineWalHeader? LoadHeader(string playerId);
        /// <summary>Replaces the header; after a failure the previous one is still there.</summary>
        void SaveHeader(string playerId, OfflineWalHeader header);
        void DeleteHeader(string playerId);

        /// <summary>
        /// The saved entries, one per <see cref="OfflineWalEntry.CallCounter"/>. Throws when they cannot be
        /// read: taken for "none", the player's progress would be lost.
        /// </summary>
        List<OfflineWalEntry> LoadWalEntries(string playerId);
        /// <summary>Saves an entry. One with the same <see cref="OfflineWalEntry.CallCounter"/> is replaced.</summary>
        void AppendWalEntry(string playerId, OfflineWalEntry entry);
        /// <summary>Leaves only these entries; after a failure all the previous ones are still there.</summary>
        void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries);
        /// <summary>Deletes the entries, then the header.</summary>
        void ClearWalAndHeader(string playerId);
        long GetWalByteLength(string playerId);
        /// <param name="flushToDisk">Also waits until the device has what was written.</param>
        void Flush(bool flushToDisk);

        OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName);
        List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId);
        void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint);
        void DeleteCheckpoint(string playerId, string entityId, string stateTypeName);
        void DeleteAllCheckpoints(string playerId);
    }
}
