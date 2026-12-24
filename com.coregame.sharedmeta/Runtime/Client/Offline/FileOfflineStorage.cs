using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// Dependency-free file-backed <see cref="IOfflineStorage"/> for .NET and Unity
    /// (<c>netstandard2.1</c>).
    /// <para>
    /// <b>Write model:</b> keeps <c>wal.bin</c> open and appends CRC32-framed entries via plain
    /// <c>write()</c> (OS page cache survives process / OOM kills with microsecond overhead).
    /// <see cref="Flush"/> with <c>flushToDisk: true</c> runs <c>fsync</c> on app pause
    /// / quit / periodic flush. Headers and checkpoints are written atomically via <c>.tmp</c> +
    /// move. What could not be written (disk full) throws; the client writes it again later.
    /// </para>
    /// <para>
    /// <b>Process isolation:</b> holds an exclusive lock on <c>storage.lock</c> via
    /// <c>FileShare.None</c>. If another process already owns the directory (e.g. Unity Editor +
    /// standalone build), logs a warning and sets <see cref="IsAvailable"/> to <c>false</c> so the
    /// client degrades safely to in-memory-only mode. Note: on some Unix/macOS Unity Mono runtimes
    /// advisory file sharing locks may not be enforced across processes; avoid sharing one storage
    /// directory between two simultaneous desktop builds on macOS/Linux.
    /// </para>
    /// <para>
    /// <b>WebGL:</b> not supported (synchronous <c>FileStream</c> writes do not persist across
    /// page reloads without <c>FS.syncfs</c>).
    /// </para>
    /// </summary>
    public sealed class FileOfflineStorage : IOfflineStorage
    {
        // Taken in this order. The game thread appends entries, so an append needs _walLock alone, and
        // neither a sync of wal.bin nor a checkpoint holds it. Whoever syncs wal.bin or header.bin,
        // replaces or deletes them has _syncLock: on Windows a file that is open for a sync cannot
        // always be replaced.
        private readonly object _syncLock = new();
        private readonly object _checkpointLock = new();
        private readonly object _walLock = new();
        private readonly object _lastPlayerLock = new();

        private readonly string _rootDir;
        private readonly Func<string, Stream> _openWal;
        private FileStream? _lockStream;
        private volatile bool _isAvailable;

        // Under _walLock.
        private Stream? _walStream;
        private string? _walStreamPlayerId;
        private string? _unsyncedWalPlayerId;
        // A frame was written only in part. Reading stops there, so what follows it would be lost.
        private (string PlayerId, long ValidLength)? _tornWal;

        // Under _syncLock.
        private string? _unsyncedHeaderPlayerId;

        // Under _lastPlayerLock.
        private string? _recordedPlayerId;

        /// <inheritdoc />
        public bool IsAvailable => _isAvailable;

        /// <summary>Root directory used by this storage instance.</summary>
        public string RootDirectory => _rootDir;

        public FileOfflineStorage(string rootDirectory) : this(rootDirectory, OpenWalFile)
        {
        }

        internal FileOfflineStorage(string rootDirectory, Func<string, Stream> openWal)
        {
            _openWal = openWal;
            if (string.IsNullOrWhiteSpace(rootDirectory))
                throw new ArgumentException("Offline storage directory is required.", nameof(rootDirectory));

            _rootDir = rootDirectory;
            try
            {
                Directory.CreateDirectory(_rootDir);
                var lockPath = Path.Combine(_rootDir, "storage.lock");
                _lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _isAvailable = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MetaLog.Warning(
                    $"[FileOfflineStorage] Could not acquire exclusive lock on '{_rootDir}' ({ex.Message}). " +
                    "Another process may be using this offline storage directory; degrading to in-memory-only mode.");
            }
        }

        // Dispose takes every lock, so under any of them the answer stays true.
        private bool CanUse(string? playerId) => _isAvailable && !string.IsNullOrEmpty(playerId);

        public string? TryGetLastPlayerId()
        {
            lock (_lastPlayerLock)
            {
                if (!_isAvailable) return null;
                try
                {
                    var bytes = ReadFile(LastPlayerPath);
                    var id = bytes == null ? "" : Encoding.UTF8.GetString(bytes).Trim('\uFEFF', ' ', '\r', '\n');
                    return id.Length == 0 ? null : id;
                }
                catch (IOException ex)
                {
                    MetaLog.Warning($"[FileOfflineStorage] Failed to read last player id: {ex.Message}");
                    return null;
                }
            }
        }

        // ── Calls ────────────────────────────────────────────────────────

        public OfflineWalHeader? LoadHeader(string playerId)
        {
            lock (_syncLock)
            {
                if (!CanUse(playerId)) return null;
                var path = HeaderPath(playerId);
                if (ReadFile(path) is not { } file) return null;
                var header = OfflineFileFormat.DecodeHeader(file);
                if (header == null) MetaLog.Warning($"[FileOfflineStorage] Corrupt header at '{path}' — ignoring.");
                return header;
            }
        }

        public void SaveHeader(string playerId, OfflineWalHeader header)
        {
            lock (_syncLock)
            {
                if (!CanUse(playerId)) return;
                // Not synced here: the game thread does not wait for the disk, and an entry names its
                // client instance too, should a power loss wipe the header.
                WriteAtomic(HeaderPath(playerId), new[] { OfflineFileFormat.Encode(header) }, flushToDisk: false);
                _unsyncedHeaderPlayerId = playerId;
            }
            RecordLastPlayer(playerId);
        }

        public void DeleteHeader(string playerId)
        {
            lock (_syncLock)
            {
                if (!CanUse(playerId)) return;
                DeleteFile(HeaderPath(playerId));
            }
        }

        public List<OfflineWalEntry> LoadWalEntries(string playerId)
        {
            lock (_syncLock)
            lock (_walLock)
            {
                if (!CanUse(playerId)) return new List<OfflineWalEntry>();
                CloseWalLocked();
                var path = WalPath(playerId);
                if (ReadFile(path) is not { } file) return new List<OfflineWalEntry>();

                var entries = OfflineFileFormat.DecodeEntries(file, out var validLength);
                if (validLength < file.Length)
                {
                    MetaLog.Warning($"[FileOfflineStorage] '{path}' is readable up to {validLength} of {file.Length} bytes — the rest is dropped.");
                    _tornWal = (playerId, validLength);
                }
                return WithoutReplaced(entries);
            }
        }

        // An entry saved again is appended, the old one stays in the file until it is rewritten.
        private static List<OfflineWalEntry> WithoutReplaced(List<OfflineWalEntry> entries)
        {
            var indexOf = new Dictionary<long, int>(entries.Count);
            var latest = new List<OfflineWalEntry>(entries.Count);
            foreach (var entry in entries)
            {
                if (indexOf.TryGetValue(entry.CallCounter, out var index))
                {
                    latest[index] = entry;
                    continue;
                }
                indexOf[entry.CallCounter] = latest.Count;
                latest.Add(entry);
            }
            return latest;
        }

        public void AppendWalEntry(string playerId, OfflineWalEntry entry)
        {
            var frame = OfflineFileFormat.Encode(entry);
            lock (_walLock)
            {
                if (!CanUse(playerId)) return;
                var stream = OpenWalLocked(playerId);
                var validLength = stream.Position;
                try
                {
                    // Into the OS page cache: survives OS kill / OOM without blocking the game thread on fsync.
                    stream.Write(frame, 0, frame.Length);
                    stream.Flush();
                }
                catch
                {
                    _tornWal = (playerId, validLength);
                    CloseWalLocked();
                    throw;
                }
                _unsyncedWalPlayerId = playerId;
            }
        }

        public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries)
        {
            var frames = new List<byte[]>(remainingEntries.Count);
            foreach (var entry in remainingEntries) frames.Add(OfflineFileFormat.Encode(entry));

            lock (_syncLock)
            lock (_walLock)
            {
                if (!CanUse(playerId)) return;
                CloseWalLocked();
                if (frames.Count > 0) WriteAtomic(WalPath(playerId), frames, flushToDisk: true);
                else DeleteFile(WalPath(playerId));
                ForgetWalLocked(playerId);
            }
        }

        public void ClearWalAndHeader(string playerId)
        {
            lock (_syncLock)
            {
                if (!CanUse(playerId)) return;
                lock (_walLock)
                {
                    CloseWalLocked();
                    DeleteFile(WalPath(playerId));
                    ForgetWalLocked(playerId);
                }
                // Last: entries without their header do not say which build made them.
                DeleteFile(HeaderPath(playerId));
            }
        }

        public long GetWalByteLength(string playerId)
        {
            lock (_walLock)
            {
                if (!CanUse(playerId)) return 0;
                if (_walStream != null && _walStreamPlayerId == playerId) return _walStream.Length;
                var file = new FileInfo(WalPath(playerId));
                return file.Exists ? file.Length : 0;
            }
        }

        public void Flush(bool flushToDisk)
        {
            // Without it there is nothing to do: an append leaves nothing in the memory of this process.
            if (!flushToDisk) return;
            lock (_syncLock)
            {
                if (!_isAvailable) return;
                string? walOf;
                lock (_walLock)
                {
                    walOf = _unsyncedWalPlayerId;
                    _unsyncedWalPlayerId = null;
                }
                try
                {
                    if (walOf != null) SyncFile(WalPath(walOf));
                }
                catch
                {
                    lock (_walLock) _unsyncedWalPlayerId ??= walOf;
                    throw;
                }
                if (_unsyncedHeaderPlayerId != null) SyncFile(HeaderPath(_unsyncedHeaderPlayerId));
                _unsyncedHeaderPlayerId = null;
            }
        }

        // ── Checkpoints ──────────────────────────────────────────────────

        public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName)
        {
            lock (_checkpointLock)
            {
                if (!CanUse(playerId) || string.IsNullOrEmpty(entityId)) return null;
                return LoadCheckpointLocked(CheckpointPath(playerId, entityId, stateTypeName));
            }
        }

        public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId)
        {
            var checkpoints = new List<OfflineEntityCheckpoint>();
            lock (_checkpointLock)
            {
                if (!CanUse(playerId)) return checkpoints;
                foreach (var path in CheckpointPaths(playerId))
                    if (LoadCheckpointLocked(path) is { } checkpoint)
                        checkpoints.Add(checkpoint);
            }
            return checkpoints;
        }

        // One that cannot be read is only a copy of what the server has.
        private static OfflineEntityCheckpoint? LoadCheckpointLocked(string path)
        {
            try
            {
                if (ReadFile(path) is not { } file) return null;
                var checkpoint = OfflineFileFormat.DecodeCheckpoint(file);
                if (checkpoint == null) MetaLog.Warning($"[FileOfflineStorage] Corrupt checkpoint at '{path}' — ignoring.");
                return checkpoint;
            }
            catch (IOException ex)
            {
                MetaLog.Warning($"[FileOfflineStorage] Failed to load checkpoint '{path}': {ex.Message}");
                return null;
            }
        }

        public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint)
        {
            var frame = OfflineFileFormat.Encode(checkpoint);
            lock (_checkpointLock)
            {
                if (!CanUse(playerId)) return;
                WriteAtomic(CheckpointPath(playerId, checkpoint.EntityId, checkpoint.StateTypeName), new[] { frame }, flushToDisk: true);
            }
            RecordLastPlayer(playerId);
        }

        public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName)
        {
            lock (_checkpointLock)
            {
                if (!CanUse(playerId)) return;
                DeleteFile(CheckpointPath(playerId, entityId, stateTypeName));
            }
        }

        public void DeleteAllCheckpoints(string playerId)
        {
            lock (_checkpointLock)
            {
                if (!CanUse(playerId)) return;
                foreach (var path in CheckpointPaths(playerId)) DeleteFile(path);
            }
        }

        public void Dispose()
        {
            lock (_syncLock)
            lock (_checkpointLock)
            lock (_walLock)
            lock (_lastPlayerLock)
            {
                if (!_isAvailable) return;
                _isAvailable = false;
                CloseWalLocked();
                try { _lockStream?.Dispose(); } catch { /* ignore */ }
                _lockStream = null;
            }
        }

        // ── wal.bin ──────────────────────────────────────────────────────

        // Unbuffered: a buffer would keep the bytes of a failed write and put them into the file later.
        // Not FileMode.Append: that mode does not allow cutting off a torn frame.
        private static Stream OpenWalFile(string path)
            => new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);

        private Stream OpenWalLocked(string playerId)
        {
            if (_walStream != null && _walStreamPlayerId == playerId) return _walStream;

            CloseWalLocked();
            var path = WalPath(playerId);
            Directory.CreateDirectory(PlayerDir(playerId));
            RecoverFromTemporary(path);
            var stream = _openWal(path);
            try
            {
                if (_tornWal is { } torn && torn.PlayerId == playerId)
                {
                    stream.SetLength(torn.ValidLength);
                    _tornWal = null;
                }
                stream.Seek(0, SeekOrigin.End);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            _walStream = stream;
            _walStreamPlayerId = playerId;
            return stream;
        }

        private void CloseWalLocked()
        {
            try { _walStream?.Dispose(); } catch { /* ignore */ }
            _walStream = null;
            _walStreamPlayerId = null;
        }

        private void ForgetWalLocked(string playerId)
        {
            if (_tornWal?.PlayerId == playerId) _tornWal = null;
            if (_unsyncedWalPlayerId == playerId) _unsyncedWalPlayerId = null;
        }

        // ── Files ────────────────────────────────────────────────────────

        private string LastPlayerPath => Path.Combine(_rootDir, "last_player.txt");
        private string PlayerDir(string playerId) => Path.Combine(_rootDir, $"p_{Fnv1a64(playerId):x16}");
        private string HeaderPath(string playerId) => Path.Combine(PlayerDir(playerId), "header.bin");
        private string WalPath(string playerId) => Path.Combine(PlayerDir(playerId), "wal.bin");
        private string CheckpointPath(string playerId, string entityId, string? stateTypeName)
            => Path.Combine(PlayerDir(playerId), $"cp_{Fnv1a64(entityId + "|" + stateTypeName):x16}.bin");

        // Those of which a kill left only the temporary file too.
        private IEnumerable<string> CheckpointPaths(string playerId)
        {
            var dir = PlayerDir(playerId);
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            if (!Directory.Exists(dir)) return paths;
            foreach (var path in Directory.GetFiles(dir, "cp_*.bin")) paths.Add(path);
            foreach (var path in Directory.GetFiles(dir, "cp_*.bin.tmp")) paths.Add(path.Substring(0, path.Length - ".tmp".Length));
            return paths;
        }

        // The game asks for it before it logs in; nothing else depends on it.
        private void RecordLastPlayer(string playerId)
        {
            lock (_lastPlayerLock)
            {
                if (!CanUse(playerId) || _recordedPlayerId == playerId) return;
                try
                {
                    WriteAtomic(LastPlayerPath, new[] { Encoding.UTF8.GetBytes(playerId) }, flushToDisk: false);
                    _recordedPlayerId = playerId;
                }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[FileOfflineStorage] Failed to save last player id: {ex.Message}");
                }
            }
        }

        /// <summary>Null when there is no such file.</summary>
        /// <exception cref="IOException">The file is there and cannot be read.</exception>
        private static byte[]? ReadFile(string path)
        {
            try
            {
                RecoverFromTemporary(path);
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(ex.Message, ex);
            }
        }

        private static void WriteAtomic(string path, IReadOnlyList<byte[]> content, bool flushToDisk)
        {
            var temporary = path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                using var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
                foreach (var part in content) stream.Write(part, 0, part.Length);
                stream.Flush(flushToDisk);
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }

            if (File.Exists(path))
            {
                try
                {
                    // Atomic replace on Windows (ReplaceFileW) and POSIX (rename(2)).
                    File.Replace(temporary, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    return;
                }
                catch (PlatformNotSupportedException)
                {
                    File.Delete(path);
                }
            }
            File.Move(temporary, path);
        }

        // After a kill between the deletion and the move above only the temporary file is left. Next to
        // the file it is one that was never put in place, and may be cut off.
        private static void RecoverFromTemporary(string path)
        {
            var temporary = path + ".tmp";
            if (!File.Exists(temporary)) return;
            if (!File.Exists(path)) File.Move(temporary, path);
            else TryDelete(temporary);
        }

        private static void SyncFile(string path)
        {
            if (!File.Exists(path)) return;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Flush(flushToDisk: true);
        }

        /// <exception cref="IOException">The file is still there.</exception>
        private static void DeleteFile(string path)
        {
            try
            {
                // First: alone it would be taken for the file.
                if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(ex.Message, ex);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { MetaLog.Warning($"[FileOfflineStorage] Failed to delete '{path}': {ex.Message}"); }
        }

        private static ulong Fnv1a64(string text)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                hash ^= (byte)(c & 0xFF);
                hash *= 1099511628211UL;
                hash ^= (byte)(c >> 8);
                hash *= 1099511628211UL;
            }
            return hash;
        }
    }
}
