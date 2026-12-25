using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>What an earlier run left in the offline storage.</summary>
    internal sealed class SavedProgress
    {
        private readonly Func<List<OfflineEntityCheckpoint>> _loadCheckpoints;
        private List<OfflineEntityCheckpoint>? _checkpoints;

        public SavedProgress(OfflineWalHeader? header, List<OfflineWalEntry> entries, ClientBuild build,
            Func<List<OfflineEntityCheckpoint>> loadCheckpoints)
        {
            Header = header;
            Entries = entries;
            CallsFitThisBuild = entries.Count == 0 || (header != null && build.Made(header));
            _loadCheckpoints = () => loadCheckpoints().Where(build.Made).ToList();
        }

        public OfflineWalHeader? Header { get; }
        public List<OfflineWalEntry> Entries { get; }

        /// <summary>False when the calls were made by another build, which numbers methods its own way.</summary>
        public bool CallsFitThisBuild { get; }

        /// <summary>Those this build can read.</summary>
        public List<OfflineEntityCheckpoint> Checkpoints => _checkpoints ??= _loadCheckpoints();
    }

    /// <summary>
    /// The calls the server has not confirmed yet, in memory and in <see cref="IOfflineStorage"/>, and
    /// the only writer of its files. Knows nothing of sessions and of what a call does.
    /// </summary>
    /// <remarks>
    /// Works under two locks, always taken in this order. The gate covers a decision together with the
    /// file access it leads to: files are rewritten and deleted by what is in memory, so an entry must
    /// be in both or in none. The state lock is the dispatcher's own, so that a call and its entry
    /// change in one turn; methods named <c>...Locked</c> expect it held, all others must be called
    /// without it. The files are never accessed under the state lock. Checkpoints are files of their
    /// own and have a gate of their own.
    /// </remarks>
    internal sealed class OfflineJournal
    {
        private readonly object _gate = new();
        // A checkpoint is synced to the disk, and calls must not wait for that.
        private readonly object _checkpointGate = new();
        private readonly object _state;

        private readonly Func<OfflineQueueOptions?> _options;
        // The server's word. Changes under the state lock.
        private readonly Func<bool> _isAllowed;
        private readonly Func<string?> _playerId;
        // Called under the state lock.
        private readonly Func<OfflineWalHeader> _currentHeader;

        // An entry given to the storage does not change: a changed one takes its place.
        private readonly Dictionary<long, OfflineWalEntry> _unsettled = new();
        private bool _headerSaved;
        private bool _changedSinceFlush;
        // The file holds entries that are not in memory any more, or older versions of those that are.
        private bool _fileHasObsolete;
        // Not in the file yet, in order. Outlives ForgetLocked: they count as saved, and the player may
        // be another one by the time they are.
        private readonly List<(string PlayerId, OfflineWalEntry Entry)> _unwritten = new();
        private long _bytesAfterRewrite;
        private int _compacting;
        private CancellationTokenSource? _flushLoop;
        private volatile bool _closed;

        public OfflineJournal(object stateLock, Func<OfflineQueueOptions?> options, Func<bool> isAllowed, Func<string?> playerId, Func<OfflineWalHeader> currentHeader)
        {
            _state = stateLock;
            _options = options;
            _isAllowed = isAllowed;
            _playerId = playerId;
            _currentHeader = currentHeader;
        }

        /// <summary>
        /// Null when nothing can be saved: no storage, one held by another process, no player yet, or a
        /// server that does not allow offline play.
        /// </summary>
        /// <remarks>
        /// A saved copy of an entity is thus also the server's permission to play offline from it: when
        /// the server takes it back, the files are deleted and no new ones are written.
        /// </remarks>
        public IOfflineStorage? Storage
            => StorageFor(_playerId());

        private IOfflineStorage? StorageFor(string? playerId) => _isAllowed() ? StorageWithFilesOf(playerId) : null;

        private IOfflineStorage? StorageWithFilesOf(string? playerId)
            => _options()?.Storage is { IsAvailable: true } storage && !string.IsNullOrEmpty(playerId) ? storage : null;

        public int UnsettledCountLocked => _unsettled.Count;

        /// <summary>This client has written the files, so they say nothing it does not know.</summary>
        public bool IsInUseLocked => _headerSaved;

        public bool ContainsLocked(long callCounter) => _unsettled.ContainsKey(callCounter);

        /// <summary>
        /// Saves the call that <paramref name="enqueue"/>, run under the state lock, puts in the queue.
        /// It returns null when the call is not to be saved after all.
        /// </summary>
        /// <returns>False when the call was not taken; nothing will send it after a restart.</returns>
        public bool Append(Func<OfflineWalEntry?> enqueue)
        {
            var playerId = _playerId();
            var storage = StorageFor(playerId);
            lock (_gate)
            {
                OfflineWalEntry? entry;
                OfflineWalHeader? header = null;
                lock (_state)
                {
                    entry = enqueue();
                    if (entry == null || storage == null || _closed || !_isAllowed()) return false;
                    _unsettled[entry.CallCounter] = entry;
                    _unwritten.Add((playerId!, entry));
                    _changedSinceFlush = true;
                    if (!_headerSaved) header = _currentHeader();
                    _headerSaved = true;
                }
                if (header != null) TrySaveHeader(storage, playerId!, header);
                TryWriteUnwritten(storage);
            }
            StartFlushLoop();
            return true;
        }

        /// <summary>
        /// Replaces the recorded cross-entity calls where they differ. The journal must say the same as
        /// the checkpoints, or a restarted client builds copies that disagree.
        /// </summary>
        public void UpdateCrossCalls(IReadOnlyList<(long CallCounter, List<OfflineWalCrossCall> CrossCalls)> calls)
        {
            var playerId = _playerId();
            if (calls.Count == 0 || StorageFor(playerId) is not { } storage) return;
            lock (_gate)
            {
                lock (_state)
                {
                    if (_closed || !_isAllowed()) return;
                    var unwrittenBefore = _unwritten.Count;
                    foreach (var (callCounter, crossCalls) in calls)
                    {
                        if (!_unsettled.TryGetValue(callCounter, out var entry) || IsSame(entry.CrossCalls, crossCalls)) continue;
                        entry = entry.Clone();
                        entry.CrossCalls = crossCalls;
                        _unsettled[callCounter] = entry;
                        _unwritten.Add((playerId!, entry));
                    }
                    if (_unwritten.Count == unwrittenBefore) return;
                    _changedSinceFlush = true;
                    _fileHasObsolete = true;
                }
                TryWriteUnwritten(storage);
            }
        }

        // Under the gate. In the order of the calls: a file that ends early must not have a call without
        // the ones before it.
        private void TryWriteUnwritten(IOfflineStorage storage)
        {
            while (true)
            {
                (string PlayerId, OfflineWalEntry Entry) next;
                lock (_state)
                {
                    if (_unwritten.Count == 0) return;
                    next = _unwritten[0];
                }
                if (!TryWrite("save a call", () => storage.AppendWalEntry(next.PlayerId, next.Entry))) return;
                lock (_state) _unwritten.Remove(next);
            }
        }

        private void ForgetUnwrittenLocked(string? playerId) => _unwritten.RemoveAll(u => u.PlayerId == playerId);

        private bool TrySaveHeader(IOfflineStorage storage, string playerId, OfflineWalHeader header)
        {
            if (TryWrite("save the header", () => storage.SaveHeader(playerId, header))) return true;
            lock (_state) _headerSaved = false;
            return false;
        }

        // What failed is written again with the next call or flush.
        private bool TryWrite(string what, Action write)
        {
            try
            {
                write();
                return true;
            }
            catch (Exception ex)
            {
                lock (_state) _changedSinceFlush = true;
                MetaLog.Warning($"[OfflineJournal] Failed to {what}: {ex.Message}");
                return false;
            }
        }

        private static bool IsSame(List<OfflineWalCrossCall>? saved, List<OfflineWalCrossCall> calls)
        {
            if (saved == null || saved.Count != calls.Count) return false;
            for (int i = 0; i < calls.Count; i++)
            {
                OfflineWalCrossCall a = saved[i], b = calls[i];
                if (a.Path != b.Path || a.EntityId != b.EntityId || a.StateTypeName != b.StateTypeName || a.MethodId != b.MethodId
                    || !a.ArgsBytes.AsSpan().SequenceEqual(b.ArgsBytes) || !a.ResultBytes.AsSpan().SequenceEqual(b.ResultBytes))
                    return false;
            }
            return true;
        }

        /// <summary>The time the call will be sent with. Reaches the file when it is rewritten: a
        /// restarted client takes the time anew.</summary>
        public void RestampLocked(long callCounter, long serverTimeTicks)
        {
            if (!_unsettled.TryGetValue(callCounter, out var entry) || entry.ServerTimeTicks == serverTimeTicks) return;
            entry = entry.Clone();
            entry.ServerTimeTicks = serverTimeTicks;
            _unsettled[callCounter] = entry;
            _changedSinceFlush = true;
        }

        /// <summary>The server has answered the call, or never will.</summary>
        public void Settle(long callCounter)
        {
            bool allSettled;
            lock (_state)
            {
                if (!RemoveLocked(callCounter)) return;
                allSettled = _unsettled.Count == 0;
            }
            // Without the file growing for as long as the player stays online. Asked for its size while it
            // is rewritten, the storage would answer when that is done.
            if (Volatile.Read(ref _compacting) != 0) return;
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage || !IsOversized(storage.GetWalByteLength(playerId!), allSettled)) return;
            // The rewritten file has to reach the disk before it replaces the old one, and answers are
            // delivered on the game thread.
            if (Interlocked.Exchange(ref _compacting, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try { Flush(flushToDisk: false, deleteWhenEmpty: false); }
                finally { Volatile.Write(ref _compacting, 0); }
            });
        }

        /// <summary>A snapshot of the entity contains its calls up to this one.</summary>
        public void SettleUpTo(string entityId, string stateTypeName, long appliedCallCounter)
        {
            if (appliedCallCounter <= 0) return;
            lock (_state)
                foreach (var entry in _unsettled.Values.ToList())
                    if (entry.CallCounter <= appliedCallCounter && entry.EntityId == entityId && entry.StateTypeName == stateTypeName)
                        RemoveLocked(entry.CallCounter);
        }

        private IEnumerable<OfflineWalEntry> InOrderLocked() => _unsettled.Values.OrderBy(e => e.CallCounter);

        private bool RemoveLocked(long callCounter)
        {
            if (!_unsettled.Remove(callCounter)) return false;
            if (_unwritten.Count > 0)
            {
                var playerId = _playerId();
                _unwritten.RemoveAll(u => u.PlayerId == playerId && u.Entry.CallCounter == callCounter);
            }
            _changedSinceFlush = true;
            _fileHasObsolete = true;
            return true;
        }

        /// <summary>
        /// Brings the files in line with memory. A failed write is repeated by the next flush.
        /// </summary>
        /// <param name="flushToDisk">Also waits until the disk has the entries.</param>
        /// <param name="deleteWhenEmpty">
        /// With no unsettled call left, deletes the files; the next call starts them anew. False while
        /// calls come and go online: the header would be written again for each.
        /// </param>
        public void Flush(bool flushToDisk, bool deleteWhenEmpty)
        {
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage) return;

            bool sync;
            lock (_gate)
            {
                var fileBytes = storage.GetWalByteLength(playerId!);
                var delete = false;
                OfflineWalHeader? header = null;
                List<OfflineWalEntry>? remaining = null;
                lock (_state)
                {
                    // Nothing is in memory any more, which would read as "all sent".
                    if (_closed) return;
                    if (_unsettled.Count == 0 && deleteWhenEmpty && !_unwritten.Exists(u => u.PlayerId == playerId))
                    {
                        delete = HasFilesLocked();
                        ForgetLocked();
                    }
                    else
                    {
                        if (!flushToDisk && !_changedSinceFlush) return;
                        if (_fileHasObsolete && (deleteWhenEmpty || IsOversized(fileBytes, _unsettled.Count == 0)))
                            remaining = InOrderLocked().ToList();
                        // Entries that leave the file may carry the highest call counter ever used, and
                        // then only the header remembers it.
                        // With none in memory they were forgotten, and the files are the next client's to read.
                        if (remaining != null || (_unsettled.Count > 0 && (deleteWhenEmpty || !_headerSaved)))
                            header = _currentHeader();
                        _headerSaved |= header != null;
                        if (remaining != null) _fileHasObsolete = false;
                        _changedSinceFlush = false;
                    }
                    sync = flushToDisk && (_unsettled.Count > 0 || _unwritten.Count > 0);
                }

                if (delete && !TryWrite("delete the saved calls", () => storage.ClearWalAndHeader(playerId!)))
                    lock (_state) _fileHasObsolete = true;
                // First, and nothing leaves the file without it: the counter would be used again.
                var headerSaved = header == null || TrySaveHeader(storage, playerId!, header);
                if (remaining != null && !(headerSaved && TryRewrite(storage, playerId!, remaining)))
                    lock (_state) _fileHasObsolete = true;
                TryWriteUnwritten(storage);
            }

            // Outside the gate: a call made meanwhile must not wait for the disk.
            if (sync) TryWrite("sync the calls to the disk", () => storage.Flush(flushToDisk: true));
        }

        private bool TryRewrite(IOfflineStorage storage, string playerId, IReadOnlyList<OfflineWalEntry> remaining)
        {
            if (!TryWrite("rewrite the saved calls", () => storage.RewriteWalEntries(playerId, remaining))) return false;
            lock (_state) ForgetUnwrittenLocked(playerId);
            Volatile.Write(ref _bytesAfterRewrite, storage.GetWalByteLength(playerId));
            return true;
        }

        // Unsettled calls alone can exceed the limit, and rewriting the file then frees almost nothing.
        // Waiting until it doubles keeps a long drain linear instead of a full rewrite for every
        // confirmed call.
        private bool IsOversized(long fileBytes, bool allSettled)
        {
            var limit = _options()?.MaxWalFileBytes ?? 0;
            if (limit > 0 && !allSettled) limit = Math.Max(limit, 2 * Volatile.Read(ref _bytesAfterRewrite));
            return limit > 0 && fileBytes > limit;
        }

        private bool HasFilesLocked() => _headerSaved || _changedSinceFlush || _fileHasObsolete;

        /// <summary>Every call was sent: the files are not needed until the next one.</summary>
        public void DeleteIfAllSettled()
        {
            lock (_state) if (_unsettled.Count > 0 || !_headerSaved) return;
            Flush(flushToDisk: false, deleteWhenEmpty: true);
        }

        /// <summary>Forgets what is in memory. The files stay for the next <see cref="Load"/>.</summary>
        public void ForgetLocked()
        {
            _unsettled.Clear();
            _headerSaved = false;
            _changedSinceFlush = false;
            _fileHasObsolete = false;
            Volatile.Write(ref _bytesAfterRewrite, 0);
        }

        /// <summary>The session was taken over by another device. Returns the calls lost with it, in order.</summary>
        public List<OfflineWalEntry> DeleteAll()
        {
            var playerId = _playerId();
            var storage = StorageFor(playerId);
            lock (_gate)
            lock (_checkpointGate)
            {
                List<OfflineWalEntry> dropped;
                lock (_state)
                {
                    // The files may belong to the next client already.
                    if (_closed) return new List<OfflineWalEntry>();
                    dropped = InOrderLocked().ToList();
                    ForgetLocked();
                    ForgetUnwrittenLocked(playerId);
                }
                if (storage != null)
                {
                    TryWrite("delete the saved calls", () => storage.ClearWalAndHeader(playerId!));
                    // They contain the calls that are gone.
                    TryWrite("delete the checkpoints", () => storage.DeleteAllCheckpoints(playerId!));
                }
                return dropped;
            }
        }

        /// <summary>The entity will not be served to the player any more.</summary>
        public void DeleteCheckpoint(string entityId, string stateTypeName)
        {
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage) return;
            lock (_checkpointGate)
                if (!_closed) TryWrite("delete a checkpoint", () => storage.DeleteCheckpoint(playerId!, entityId, stateTypeName));
        }

        /// <summary>The unsent calls of the player: those in memory or, if this client loaded none, those in the file.</summary>
        public List<OfflineWalEntry> ReadUnsent(string playerId)
        {
            lock (_state)
                if (_unsettled.Count > 0 || _fileHasObsolete) return InOrderLocked().ToList();
            if (StorageFor(playerId) is not { } storage) return new List<OfflineWalEntry>();
            try
            {
                return ReadEntries(storage, playerId);
            }
            catch (System.IO.IOException ex)
            {
                // It can still be deleted; otherwise the player could never get rid of it.
                MetaLog.Warning($"[OfflineJournal] The saved calls cannot be read: {ex.Message}");
                return new List<OfflineWalEntry>();
            }
        }

        private List<OfflineWalEntry> ReadEntries(IOfflineStorage storage, string playerId)
        {
            var entries = new Dictionary<long, OfflineWalEntry>();
            foreach (var entry in storage.LoadWalEntries(playerId)) entries[entry.CallCounter] = entry;
            lock (_state)
                foreach (var (owner, entry) in _unwritten)
                    if (owner == playerId) entries[entry.CallCounter] = entry;
            return entries.Values.OrderBy(e => e.CallCounter).ToList();
        }

        /// <summary>Deletes the calls and checkpoints of the player, whichever build wrote them.</summary>
        /// <exception cref="System.IO.IOException">The storage could not delete them; the calls would be sent after all.</exception>
        public void DeleteProgress(string playerId)
        {
            var storage = StorageWithFilesOf(playerId);
            lock (_gate)
            lock (_checkpointGate)
            {
                lock (_state)
                {
                    ForgetLocked();
                    ForgetUnwrittenLocked(playerId);
                }
                if (storage == null) return;
                storage.ClearWalAndHeader(playerId);
                storage.DeleteAllCheckpoints(playerId);
            }
        }

        /// <summary>Null when nothing can be saved.</summary>
        /// <param name="build">The running one.</param>
        /// <exception cref="System.IO.IOException">
        /// The files cannot be read. Taken for "nothing saved", the progress in them would be lost.
        /// </exception>
        public SavedProgress? Load(ClientBuild build)
        {
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage) return null;

            OfflineWalHeader? header;
            List<OfflineWalEntry> entries;
            lock (_gate)
            {
                header = storage.LoadHeader(playerId!);
                entries = ReadEntries(storage, playerId!);
                if (header == null && entries.Count > 0)
                    header = RecoverHeader(storage, playerId!, entries, build);
            }
            return new SavedProgress(header, entries, build, () => storage.LoadAllCheckpoints(playerId!));
        }

        // A power loss can wipe a header that was not synced yet while the entries survived. They carry
        // the client instance id; the build is taken from the latest checkpoint, or is this one.
        private OfflineWalHeader? RecoverHeader(IOfflineStorage storage, string playerId, List<OfflineWalEntry> entries, ClientBuild build)
        {
            var instanceId = entries.LastOrDefault(e => e.ClientInstanceId != Guid.Empty)?.ClientInstanceId;
            var latest = storage.LoadAllCheckpoints(playerId).OrderBy(c => c.SavedUtcTicks).LastOrDefault();
            if (instanceId == null && latest == null) return null;

            OfflineWalHeader current;
            lock (_state) current = _currentHeader();
            var recovered = new OfflineWalHeader
            {
                ClientInstanceId = instanceId ?? Guid.NewGuid(),
                LastCallCounter = entries.Max(e => e.CallCounter),
                PlayerId = playerId,
                ClientAppVersion = latest != null ? latest.ClientAppVersion : build.AppVersion,
                ClientSignatureHash = latest?.ClientSignatureHash ?? build.SignatureHash,
                LastServerTimeTicks = latest?.LastServerTimeTicks ?? 0,
                SavedUtcTicks = latest?.SavedUtcTicks ?? 0,
            };
            if (!build.Made(recovered)) return recovered;

            recovered.ClientSignatureBytes = current.ClientSignatureBytes;
            TryWrite("save the recovered header", () => storage.SaveHeader(playerId, recovered));
            return recovered;
        }

        /// <summary>Takes the calls an earlier run left in the file.</summary>
        /// <param name="headerFits">The header in the file is right for this client too.</param>
        /// <param name="fileHasMore">Calls not taken here leave the file with the next flush.</param>
        public void AdoptLocked(IEnumerable<OfflineWalEntry> entries, bool headerFits, bool fileHasMore)
        {
            foreach (var entry in entries) _unsettled[entry.CallCounter] = entry;
            _headerSaved |= headerFits;
            _changedSinceFlush |= fileHasMore;
            _fileHasObsolete |= fileHasMore;
        }

        /// <summary>
        /// Leaves only these calls in the file: the ones of another build that are still to be sent. They
        /// never are in memory. After a failed write they are asked about again, which is harmless.
        /// </summary>
        public void ReplaceSaved(IReadOnlyList<OfflineWalEntry> remaining)
        {
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage) return;
            lock (_gate)
                TryRewrite(storage, playerId!, remaining);
        }

        /// <summary>Must not be called under a lock: writes to the disk and waits for it.</summary>
        public void SaveCheckpoint(OfflineEntityCheckpoint checkpoint)
        {
            var playerId = _playerId();
            if (StorageFor(playerId) is not { } storage) return;
            lock (_checkpointGate)
            {
                if (_closed || !_isAllowed()) return;
                try { storage.SaveCheckpoint(playerId!, checkpoint); }
                catch (Exception ex) { MetaLog.Warning($"[OfflineJournal] Failed to save the checkpoint of '{checkpoint.EntityId}': {ex.Message}"); }
            }
        }

        /// <summary>
        /// Writes what is left and ends all writing: when it returns, the files may be opened by the
        /// next client.
        /// </summary>
        /// <param name="keepFiles">False when another device took the session over and the files are gone.</param>
        public void Close(bool keepFiles)
        {
            lock (_gate)
            {
                if (keepFiles) Flush(flushToDisk: true, deleteWhenEmpty: true);
                lock (_checkpointGate)
                lock (_state)
                {
                    _closed = true;
                    _flushLoop?.Cancel();
                    _flushLoop?.Dispose();
                    _flushLoop = null;
                    _unsettled.Clear();
                    _unwritten.Clear();
                }
            }
        }

        private void StartFlushLoop()
        {
            if ((_options()?.StorageFlushIntervalMs ?? 0) <= 0) return;
            CancellationToken stop;
            lock (_state)
            {
                if (_closed || _flushLoop != null) return;
                _flushLoop = new CancellationTokenSource();
                stop = _flushLoop.Token;
            }
            _ = FlushLoopAsync(stop);
        }

        private async Task FlushLoopAsync(CancellationToken stop)
        {
            while (_options()?.StorageFlushIntervalMs is > 0 and var interval)
            {
                // Off the context of the caller, which is the game thread: a flush waits for the disk.
                try { await Task.Delay(interval, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                bool changed;
                lock (_state) changed = _changedSinceFlush && (_unsettled.Count > 0 || _unwritten.Count > 0);
                if (changed) Flush(flushToDisk: true, deleteWhenEmpty: false);
            }
        }
    }
}
