using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// Dependency-free file-backed <see cref="IOfflineStorage"/> for .NET and Unity
    /// (<c>netstandard2.1</c>).
    /// <para>
    /// <b>Write model:</b> keeps <c>wal.bin</c> open and appends CRC32-framed entries via plain
    /// <c>write()</c> (OS page cache survives process / OOM kills with microsecond overhead). An
    /// entry that could not be written (disk full) is kept in memory and written before the next one;
    /// a header that could not be written is retried with the next entry or flush.
    /// <see cref="Flush"/> with <c>flushToDisk: true</c> runs <c>fsync</c> on app pause
    /// / quit / periodic flush. Headers and checkpoints are written atomically via <c>.tmp</c> +
    /// move.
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
        private const byte HeaderFormatVersion = 1;
        private const byte WalEntryFormatVersion = 3;
        private const byte CheckpointFormatVersion = 2;

        private readonly object _ioLock = new();
        // Coordinates fast concurrent readers (AppendWalEntry + unlocked Flush(true) fsync)
        // against file-lifecycle writers (RewriteWalEntries, ClearWalAndHeader, LoadWalEntries, Dispose)
        // so background fsync never stalls AppendWalEntry on the game thread and never collides
        // with file replacement/deletion on Windows.
        private readonly ReaderWriterLockSlim _walLifecycleLock = new(LockRecursionPolicy.NoRecursion);
        private readonly string _rootDir;
        private FileStream? _lockStream;
        private readonly Func<string, Stream> _openWal;
        private Stream? _walStream;
        private string? _walStreamPlayerId;
        // Loading stops at the first broken frame, so a frame appended after one is lost.
        private (string PlayerId, long ValidLength)? _tornWal;
        private readonly List<byte[]> _unwrittenFrames = new();
        private string? _unwrittenPlayerId;
        private string? _lastRecordedPlayerId;
        private string? _dirtyHeaderPlayerId;
        private (string PlayerId, byte[] Payload)? _unwrittenHeader;
        private bool _disposed;

        /// <inheritdoc />
        public bool IsAvailable { get; private set; }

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
                IsAvailable = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                IsAvailable = false;
                MetaLog.Warning(
                    $"[FileOfflineStorage] Could not acquire exclusive lock on '{_rootDir}' ({ex.Message}). " +
                    "Another process may be using this offline storage directory; degrading to in-memory-only mode.");
            }
        }

        public string? TryGetLastPlayerId()
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed) return null;
                try
                {
                    var path = Path.Combine(_rootDir, "last_player.txt");
                    EnsureRecoveredFromTmp(path);
                    if (!File.Exists(path)) return null;
                    var id = File.ReadAllText(path, Encoding.UTF8).Trim();
                    return string.IsNullOrEmpty(id) ? null : id;
                }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[FileOfflineStorage] Failed to read last player id: {ex.Message}");
                    return null;
                }
            }
        }

        public OfflineWalHeader? LoadHeader(string playerId)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return null;
                var path = HeaderPath(playerId);
                byte[] payload;
                try
                {
                    if (_unwrittenHeader is { } unwritten && unwritten.PlayerId == playerId)
                    {
                        payload = unwritten.Payload;
                    }
                    else
                    {
                        EnsureRecoveredFromTmp(path);
                        if (!File.Exists(path)) return null;
                        if (!TryVerifyChecksummedBlob(File.ReadAllBytes(path), out payload))
                        {
                            MetaLog.Warning($"[FileOfflineStorage] Corrupt header at '{path}' — ignoring.");
                            return null;
                        }
                    }
                    using var reader = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
                    var ver = reader.ReadByte();
                    if (ver != HeaderFormatVersion) return null;
                    var guidBytes = reader.ReadBytes(16);
                    if (guidBytes.Length != 16) return null;
                    return new OfflineWalHeader
                    {
                        ClientInstanceId = new Guid(guidBytes),
                        LastCallCounter = reader.ReadInt64(),
                        PlayerId = reader.ReadString(),
                        ClientAppVersion = ReadNullableString(reader),
                        ClientSignatureHash = reader.ReadUInt64(),
                        ClientSignatureBytes = ReadNullableBytes(reader),
                        LastServerTimeTicks = reader.ReadInt64(),
                        SavedUtcTicks = reader.ReadInt64(),
                    };
                }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[FileOfflineStorage] Failed to load header '{path}': {ex.Message}");
                    return null;
                }
            }
        }

        public void SaveHeader(string playerId, OfflineWalHeader header)
        {
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId) || header == null) return;
                    try
                    {
                        using var ms = new MemoryStream(256);
                        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                        {
                            writer.Write(HeaderFormatVersion);
                            writer.Write(header.ClientInstanceId.ToByteArray());
                            writer.Write(header.LastCallCounter);
                            writer.Write(header.PlayerId ?? playerId);
                            WriteNullableString(writer, header.ClientAppVersion);
                            writer.Write(header.ClientSignatureHash);
                            WriteNullableBytes(writer, header.ClientSignatureBytes);
                            writer.Write(header.LastServerTimeTicks);
                            writer.Write(header.SavedUtcTicks);
                        }
                        _unwrittenHeader = (playerId, ms.ToArray());
                        WriteUnwrittenHeaderLocked();
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[FileOfflineStorage] Failed to save header: {ex.Message}");
                    }
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
        }

        public void DeleteHeader(string playerId)
        {
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return;
                    ForgetHeaderLocked(playerId);
                    TryDeleteFileWithTmp(HeaderPath(playerId));
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
        }

        public List<OfflineWalEntry> LoadWalEntries(string playerId)
        {
            var result = new List<OfflineWalEntry>();
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return result;
                    CloseWalStreamLocked();
                    var path = WalPath(playerId);
                    EnsureRecoveredFromTmp(path);
                    if (!File.Exists(path))
                    {
                        AddUnwrittenEntriesLocked(playerId, result);
                        return WithoutReplaced(result);
                    }

                    long validOffset = 0;
                    try
                    {
                        var bytes = File.ReadAllBytes(path);
                        int offset = 0;
                        while (offset + 8 <= bytes.Length)
                        {
                            uint len = ReadUInt32LE(bytes, offset);
                            uint expectedCrc = ReadUInt32LE(bytes, offset + 4);
                            if (len == 0 || len > 64 * 1024 * 1024 || offset + 8 + (long)len > bytes.Length)
                            {
                                // Torn tail frame from crash — stop and truncate tail below.
                                MetaLog.Warning($"[FileOfflineStorage] Truncating incomplete WAL tail at offset {offset} (declared len={len}).");
                                break;
                            }
                            uint actualCrc = ComputeCrc32(bytes, offset + 8, (int)len);
                            if (actualCrc != expectedCrc)
                            {
                                MetaLog.Warning($"[FileOfflineStorage] CRC mismatch in WAL at offset {offset} — truncating tail.");
                                break;
                            }

                            var entry = DecodeWalEntry(bytes, offset + 8, (int)len);
                            if (entry == null)
                            {
                                MetaLog.Warning($"[FileOfflineStorage] Unknown/corrupt WAL entry at offset {offset} — truncating tail.");
                                break;
                            }

                            result.Add(entry);
                            offset += 8 + (int)len;
                            validOffset = offset;
                        }

                        if (validOffset < bytes.Length)
                        {
                            _tornWal = (playerId, validOffset);
                            using var trunc = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                            trunc.SetLength(validOffset);
                        }
                        if (_tornWal?.PlayerId == playerId) _tornWal = null;
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[FileOfflineStorage] Error reading WAL '{path}': {ex.Message}");
                    }
                    AddUnwrittenEntriesLocked(playerId, result);
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
            return WithoutReplaced(result);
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
            _walLifecycleLock.EnterReadLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId) || entry == null) return;
                    try
                    {
                        if (_unwrittenPlayerId != playerId)
                        {
                            _unwrittenFrames.Clear();
                            _unwrittenPlayerId = playerId;
                        }
                        _unwrittenFrames.Add(BuildFrame(EncodeWalEntry(entry)));
                        WriteUnwrittenFramesLocked();
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[FileOfflineStorage] Failed to append WAL entry (counter={entry.CallCounter}): {ex.Message}");
                    }
                    TryWriteUnwrittenHeaderLocked();
                }
            }
            finally
            {
                _walLifecycleLock.ExitReadLock();
            }
        }

        public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries)
        {
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return;
                    try
                    {
                        CloseWalStreamLocked();
                        var path = WalPath(playerId);
                        if (remainingEntries == null || remainingEntries.Count == 0)
                        {
                            TryDeleteFileWithTmp(path);
                            ForgetUnwrittenLocked(playerId);
                            return;
                        }

                        EnsurePlayerDir(playerId);
                        var tmp = path + ".tmp";
                        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            for (int i = 0; i < remainingEntries.Count; i++)
                            {
                                var frame = BuildFrame(EncodeWalEntry(remainingEntries[i]));
                                fs.Write(frame, 0, frame.Length);
                            }
                            fs.Flush(flushToDisk: true);
                        }
                        ReplaceFile(tmp, path);
                        ForgetUnwrittenLocked(playerId);
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[FileOfflineStorage] Failed to rewrite WAL: {ex.Message}");
                    }
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
        }

        public void ClearWalAndHeader(string playerId)
        {
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return;
                    CloseWalStreamLocked();
                    ForgetHeaderLocked(playerId);
                    TryDeleteFileWithTmp(WalPath(playerId));
                    ForgetUnwrittenLocked(playerId);
                    TryDeleteFileWithTmp(HeaderPath(playerId));
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
        }

        public long GetWalByteLength(string playerId)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return 0;
                if (_walStream != null && _walStreamPlayerId == playerId)
                    return _walStream.Length;
                var path = WalPath(playerId);
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            }
        }

        public void Flush(bool flushToDisk)
        {
            _walLifecycleLock.EnterReadLock();
            try
            {
                string? walPathToFsync = null;
                string? headerPathToFsync = null;
                lock (_ioLock)
                {
                    if (!IsAvailable || _disposed) return;
                    TryWriteUnwrittenFramesLocked();
                    TryWriteUnwrittenHeaderLocked();
                    try
                    {
                        if (flushToDisk)
                        {
                            if (_walStream != null && _walStreamPlayerId != null)
                                walPathToFsync = WalPath(_walStreamPlayerId);
                            if (_dirtyHeaderPlayerId != null)
                            {
                                headerPathToFsync = HeaderPath(_dirtyHeaderPlayerId);
                                _dirtyHeaderPlayerId = null;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        MetaLog.Warning($"[FileOfflineStorage] Flush failed: {ex.Message}");
                    }
                }

                // Run fsync outside _ioLock (under _walLifecycleLock read lock) so background
                // periodic flushes never stall AppendWalEntry on the game thread.
                if (walPathToFsync != null)
                    FsyncExistingFile(walPathToFsync);
                if (headerPathToFsync != null)
                    FsyncExistingFile(headerPathToFsync);
            }
            finally
            {
                _walLifecycleLock.ExitReadLock();
            }
        }

        public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId) || string.IsNullOrEmpty(entityId))
                    return null;
                return LoadCheckpointFileLocked(CheckpointPath(playerId, entityId, stateTypeName ?? ""));
            }
        }

        public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId)
        {
            var list = new List<OfflineEntityCheckpoint>();
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return list;
                var dir = PlayerDir(playerId);
                if (!Directory.Exists(dir)) return list;
                foreach (var tmpFile in Directory.GetFiles(dir, "cp_*.bin.tmp"))
                {
                    var target = tmpFile.Substring(0, tmpFile.Length - 4);
                    EnsureRecoveredFromTmp(target);
                }
                foreach (var file in Directory.GetFiles(dir, "cp_*.bin"))
                {
                    var cp = LoadCheckpointFileLocked(file);
                    if (cp != null) list.Add(cp);
                }
            }
            return list;
        }

        public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId) || checkpoint == null) return;
                try
                {
                    EnsurePlayerDir(playerId);
                    using var ms = new MemoryStream(256 + (checkpoint.StateBytes?.Length ?? 0));
                    using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(CheckpointFormatVersion);
                        writer.Write(checkpoint.EntityId);
                        writer.Write(checkpoint.StateTypeName);
                        writer.Write(checkpoint.EntitySequenceNumber);
                        WriteNullableBytes(writer, checkpoint.StateBytes);
                        WriteNullableBytes(writer, checkpoint.OptimisticRandomBytes);
                        WriteNullableBytes(writer, checkpoint.NamedRandomsBytes);
                        if (checkpoint.ConfigVersions == null)
                        {
                            writer.Write(-1);
                        }
                        else
                        {
                            writer.Write(checkpoint.ConfigVersions.Count);
                            foreach (var cv in checkpoint.ConfigVersions)
                            {
                                writer.Write(cv.TypeKey);
                                writer.Write(cv.Version.Major);
                                writer.Write(cv.Version.Minor);
                                writer.Write(cv.Version.Patch);
                            }
                        }
                        writer.Write(checkpoint.OfflineTimeWindowTicks);
                        writer.Write(checkpoint.AppliedCallCounter);
                        writer.Write(checkpoint.ClientSignatureHash);
                        WriteNullableString(writer, checkpoint.ClientAppVersion);
                        writer.Write(checkpoint.CapturedAtUtcTicks);
                        writer.Write(checkpoint.LastServerTimeTicks);
                        writer.Write(checkpoint.SavedUtcTicks);
                        WriteAppliedCrossCalls(writer, checkpoint.AppliedCrossCalls);
                    }
                    WriteAtomicChecksummed(CheckpointPath(playerId, checkpoint.EntityId, checkpoint.StateTypeName), ms.ToArray(), flushToDisk: true);
                    RecordLastPlayerLocked(playerId);
                }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[FileOfflineStorage] Failed to save checkpoint for '{checkpoint.EntityId}': {ex.Message}");
                }
            }
        }

        public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return;
                TryDeleteFileWithTmp(CheckpointPath(playerId, entityId, stateTypeName ?? ""));
            }
        }

        public void DeleteAllCheckpoints(string playerId)
        {
            lock (_ioLock)
            {
                if (!IsAvailable || _disposed || string.IsNullOrEmpty(playerId)) return;
                var dir = PlayerDir(playerId);
                if (!Directory.Exists(dir)) return;
                foreach (var file in Directory.GetFiles(dir, "cp_*.bin"))
                    TryDeleteFileWithTmp(file);
                foreach (var tmp in Directory.GetFiles(dir, "cp_*.bin.tmp"))
                    TryDeleteFile(tmp);
            }
        }

        public void Dispose()
        {
            _walLifecycleLock.EnterWriteLock();
            try
            {
                lock (_ioLock)
                {
                    if (_disposed) return;
                    if (IsAvailable)
                    {
                        TryWriteUnwrittenFramesLocked();
                        TryWriteUnwrittenHeaderLocked();
                    }
                    _disposed = true;
                    CloseWalStreamLocked();
                    try { _lockStream?.Dispose(); } catch { /* ignore */ }
                    _lockStream = null;
                    IsAvailable = false;
                }
            }
            finally
            {
                _walLifecycleLock.ExitWriteLock();
            }
            // The lock itself is not disposed: that throws while another thread waits for it, and one
            // that comes later has to find _disposed.
        }

        // ── Internals ────────────────────────────────────────────────────

        private OfflineEntityCheckpoint? LoadCheckpointFileLocked(string path)
        {
            EnsureRecoveredFromTmp(path);
            if (!File.Exists(path)) return null;
            try
            {
                var raw = File.ReadAllBytes(path);
                if (!TryVerifyChecksummedBlob(raw, out var payload))
                {
                    MetaLog.Warning($"[FileOfflineStorage] Corrupt checkpoint at '{path}' — ignoring.");
                    return null;
                }
                using var reader = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
                var ver = reader.ReadByte();
                if (ver != 1 && ver != CheckpointFormatVersion) return null;
                var entityId = reader.ReadString();
                var stateTypeName = reader.ReadString();
                var seq = reader.ReadInt64();
                var stateBytes = ReadNullableBytes(reader) ?? Array.Empty<byte>();
                var optRand = ReadNullableBytes(reader);
                var namedRand = ReadNullableBytes(reader);
                var cfgCount = reader.ReadInt32();
                List<ConfigVersionEntry>? configs = null;
                if (cfgCount >= 0)
                {
                    configs = new List<ConfigVersionEntry>(cfgCount);
                    for (int i = 0; i < cfgCount; i++)
                    {
                        var typeKey = reader.ReadUInt64();
                        var major = reader.ReadInt32();
                        var minor = reader.ReadInt32();
                        var patch = reader.ReadInt32();
                        configs.Add(new ConfigVersionEntry
                        {
                            TypeKey = typeKey,
                            Version = new MetaConfigVersion(major, minor, patch),
                        });
                    }
                }
                return new OfflineEntityCheckpoint
                {
                    EntityId = entityId,
                    StateTypeName = stateTypeName,
                    EntitySequenceNumber = seq,
                    StateBytes = stateBytes,
                    OptimisticRandomBytes = optRand,
                    NamedRandomsBytes = namedRand,
                    ConfigVersions = configs,
                    OfflineTimeWindowTicks = reader.ReadInt64(),
                    AppliedCallCounter = reader.ReadInt64(),
                    ClientSignatureHash = reader.ReadUInt64(),
                    ClientAppVersion = ReadNullableString(reader),
                    CapturedAtUtcTicks = reader.ReadInt64(),
                    LastServerTimeTicks = reader.ReadInt64(),
                    SavedUtcTicks = reader.ReadInt64(),
                    AppliedCrossCalls = ver >= 2 ? ReadAppliedCrossCalls(reader) : null,
                };
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[FileOfflineStorage] Failed to load checkpoint '{path}': {ex.Message}");
                return null;
            }
        }

        // Unbuffered: a buffer would keep the bytes of a failed write and put them into the file later.
        // Not FileMode.Append: that mode does not allow cutting off a torn frame.
        private static Stream OpenWalFile(string path)
            => new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);

        private Stream GetOrOpenWalStreamLocked(string playerId)
        {
            if (_walStream == null || _walStreamPlayerId != playerId)
            {
                CloseWalStreamLocked();
                EnsurePlayerDir(playerId);
                var path = WalPath(playerId);
                EnsureRecoveredFromTmp(path);
                _walStream = _openWal(path);
                _walStreamPlayerId = playerId;
                _walStream.Seek(0, SeekOrigin.End);
            }
            if (_tornWal is { } torn && torn.PlayerId == playerId)
            {
                _walStream.SetLength(torn.ValidLength);
                _walStream.Seek(0, SeekOrigin.End);
                _tornWal = null;
            }
            return _walStream;
        }

        // Throws when a frame cannot be written; it and the ones after it stay queued.
        private void WriteUnwrittenFramesLocked()
        {
            var playerId = _unwrittenPlayerId!;
            int written = 0;
            try
            {
                while (written < _unwrittenFrames.Count)
                {
                    var stream = GetOrOpenWalStreamLocked(playerId);
                    var frame = _unwrittenFrames[written];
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
                        throw;
                    }
                    written++;
                }
            }
            catch
            {
                // Cut the partial frame off now if the disk allows it, otherwise before the next write.
                try { if (_walStream != null) GetOrOpenWalStreamLocked(playerId); }
                catch { CloseWalStreamLocked(); }
                throw;
            }
            finally
            {
                _unwrittenFrames.RemoveRange(0, written);
            }
        }

        private void TryWriteUnwrittenFramesLocked()
        {
            if (_unwrittenFrames.Count == 0) return;
            try { WriteUnwrittenFramesLocked(); }
            catch (Exception ex)
            {
                MetaLog.Warning($"[FileOfflineStorage] {_unwrittenFrames.Count} WAL entries still not written: {ex.Message}");
            }
        }

        private void WriteUnwrittenHeaderLocked()
        {
            if (_unwrittenHeader is not { } header) return;
            EnsurePlayerDir(header.PlayerId);
            // Write buffered (OS page cache survives process / OOM kills without stalling
            // the game thread on fsync); Flush(flushToDisk: true) fsyncs for power-loss safety.
            WriteAtomicChecksummed(HeaderPath(header.PlayerId), header.Payload, flushToDisk: false);
            _dirtyHeaderPlayerId = header.PlayerId;
            RecordLastPlayerLocked(header.PlayerId);
            _unwrittenHeader = null;
        }

        // Silent: the failed save was logged, and this runs with every entry until the disk recovers.
        private void TryWriteUnwrittenHeaderLocked()
        {
            try { WriteUnwrittenHeaderLocked(); }
            catch { /* kept for the next attempt */ }
        }

        private void ForgetHeaderLocked(string playerId)
        {
            if (_dirtyHeaderPlayerId == playerId) _dirtyHeaderPlayerId = null;
            if (_unwrittenHeader?.PlayerId == playerId) _unwrittenHeader = null;
        }

        private void AddUnwrittenEntriesLocked(string playerId, List<OfflineWalEntry> entries)
        {
            if (_unwrittenPlayerId != playerId) return;
            foreach (var frame in _unwrittenFrames)
                if (DecodeWalEntry(frame, 8, frame.Length - 8) is { } entry)
                    entries.Add(entry);
        }

        private void ForgetUnwrittenLocked(string playerId)
        {
            if (_unwrittenPlayerId == playerId) _unwrittenFrames.Clear();
            if (_tornWal?.PlayerId == playerId) _tornWal = null;
        }

        private void CloseWalStreamLocked()
        {
            if (_walStream != null)
            {
                try { _walStream.Dispose(); } catch { /* ignore */ }
                _walStream = null;
                _walStreamPlayerId = null;
            }
        }

        private void EnsurePlayerDir(string playerId)
            => Directory.CreateDirectory(PlayerDir(playerId));

        private string PlayerDir(string playerId)
            => Path.Combine(_rootDir, $"p_{Fnv1a64(playerId):x16}");

        private string HeaderPath(string playerId) => Path.Combine(PlayerDir(playerId), "header.bin");
        private string WalPath(string playerId) => Path.Combine(PlayerDir(playerId), "wal.bin");
        private string CheckpointPath(string playerId, string entityId, string stateTypeName)
            => Path.Combine(PlayerDir(playerId), $"cp_{Fnv1a64(entityId + "|" + stateTypeName):x16}.bin");

        private void RecordLastPlayerLocked(string playerId)
        {
            if (string.Equals(_lastRecordedPlayerId, playerId, StringComparison.Ordinal))
                return;
            var path = Path.Combine(_rootDir, "last_player.txt");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, playerId, Encoding.UTF8);
            ReplaceFile(tmp, path);
            _lastRecordedPlayerId = playerId;
        }

        private static byte[] EncodeWalEntry(OfflineWalEntry entry)
        {
            using var ms = new MemoryStream(128 + (entry.Payload?.Length ?? 0));
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(WalEntryFormatVersion);
                writer.Write(entry.CallCounter);
                writer.Write(entry.EntityId ?? "");
                writer.Write(entry.StateTypeName ?? "");
                writer.Write(entry.StateTypeId);
                writer.Write(entry.MethodId);
                WriteNullableBytes(writer, entry.Payload);
                writer.Write(entry.ServerTimeTicks);
                writer.Write(entry.PreserveOfflineTime);
                WriteNullableString(writer, entry.TraceParent);
                writer.Write(entry.CreatedAtUtcTicks);
                writer.Write(entry.ClientInstanceId.ToByteArray());
                writer.Write(entry.IsCrossOptimistic);
                writer.Write(entry.CrossCalls?.Count ?? -1);
                if (entry.CrossCalls != null)
                {
                    foreach (var call in entry.CrossCalls)
                    {
                        writer.Write(call.Path);
                        writer.Write(call.EntityId);
                        writer.Write(call.StateTypeName);
                        writer.Write(call.MethodId);
                        WriteNullableBytes(writer, call.ArgsBytes);
                        WriteNullableBytes(writer, call.ResultBytes);
                    }
                }
            }
            return ms.ToArray();
        }

        private static OfflineWalEntry? DecodeWalEntry(byte[] buffer, int offset, int count)
        {
            try
            {
                using var reader = new BinaryReader(new MemoryStream(buffer, offset, count), Encoding.UTF8);
                var ver = reader.ReadByte();
                if (ver < 1 || ver > WalEntryFormatVersion) return null;
                var entry = new OfflineWalEntry
                {
                    CallCounter = reader.ReadInt64(),
                    EntityId = reader.ReadString(),
                    StateTypeName = reader.ReadString(),
                    StateTypeId = reader.ReadUInt16(),
                    MethodId = reader.ReadUInt16(),
                    Payload = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                    ServerTimeTicks = reader.ReadInt64(),
                    PreserveOfflineTime = reader.ReadBoolean(),
                    TraceParent = ReadNullableString(reader),
                    CreatedAtUtcTicks = reader.ReadInt64(),
                };
                if (ver >= 2)
                {
                    var guidBytes = reader.ReadBytes(16);
                    if (guidBytes.Length != 16) return null;
                    entry.ClientInstanceId = new Guid(guidBytes);
                }
                if (ver >= 3)
                {
                    entry.IsCrossOptimistic = reader.ReadBoolean();
                    var calls = reader.ReadInt32();
                    if (calls >= 0) entry.CrossCalls = new List<OfflineWalCrossCall>();
                    for (int i = 0; i < calls; i++)
                    {
                        entry.CrossCalls!.Add(new OfflineWalCrossCall
                        {
                            Path = reader.ReadString(),
                            EntityId = reader.ReadString(),
                            StateTypeName = reader.ReadString(),
                            MethodId = reader.ReadUInt16(),
                            ArgsBytes = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                            ResultBytes = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                        });
                    }
                }
                return entry;
            }
            catch
            {
                return null;
            }
        }

        private static void WriteAppliedCrossCalls(BinaryWriter writer, AppliedCrossCalls? applied)
        {
            writer.Write(applied != null);
            if (applied == null) return;
            writer.Write(applied.CallCounter);
            writer.Write(applied.Calls.Count);
            foreach (var call in applied.Calls)
            {
                writer.Write(call.Path);
                writer.Write(call.MethodId);
                writer.Write(call.ArgsCrc);
                WriteNullableBytes(writer, call.ResultBytes);
            }
        }

        private static AppliedCrossCalls? ReadAppliedCrossCalls(BinaryReader reader)
        {
            if (!reader.ReadBoolean()) return null;
            var applied = new AppliedCrossCalls { CallCounter = reader.ReadInt64() };
            for (int left = reader.ReadInt32(); left > 0; left--)
            {
                applied.Calls.Add(new AppliedCrossCall
                {
                    Path = reader.ReadString(),
                    MethodId = reader.ReadUInt16(),
                    ArgsCrc = reader.ReadUInt32(),
                    ResultBytes = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                });
            }
            return applied;
        }

        private static byte[] BuildFrame(byte[] payload)
        {
            var frame = new byte[8 + payload.Length];
            WriteUInt32LE(frame, 0, (uint)payload.Length);
            WriteUInt32LE(frame, 4, ComputeCrc32(payload, 0, payload.Length));
            Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);
            return frame;
        }

        private static void WriteAtomicChecksummed(string path, byte[] payload, bool flushToDisk)
        {
            var blob = BuildFrame(payload);
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(blob, 0, blob.Length);
                fs.Flush(flushToDisk: flushToDisk);
            }
            ReplaceFile(tmp, path);
        }

        private static bool TryVerifyChecksummedBlob(byte[] raw, out byte[] payload)
        {
            payload = Array.Empty<byte>();
            if (raw.Length < 8) return false;
            uint len = ReadUInt32LE(raw, 0);
            uint expectedCrc = ReadUInt32LE(raw, 4);
            if (raw.Length != 8 + (long)len) return false;
            if (ComputeCrc32(raw, 8, (int)len) != expectedCrc) return false;
            payload = new byte[len];
            Buffer.BlockCopy(raw, 8, payload, 0, (int)len);
            return true;
        }

        private static void ReplaceFile(string tmpPath, string targetPath)
        {
            if (File.Exists(targetPath))
            {
                try
                {
                    // Atomic replace on Windows (ReplaceFileW) and POSIX (rename(2)).
                    File.Replace(tmpPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    return;
                }
                catch (PlatformNotSupportedException)
                {
                    // Fallback for platforms without File.Replace support.
                }
                File.Delete(targetPath);
            }
            File.Move(tmpPath, targetPath);
        }

        private static void EnsureRecoveredFromTmp(string targetPath)
        {
            var tmpPath = targetPath + ".tmp";
            if (!File.Exists(tmpPath)) return;
            try
            {
                if (!File.Exists(targetPath))
                    File.Move(tmpPath, targetPath);
                else
                    File.Delete(tmpPath);
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[FileOfflineStorage] Failed to recover '{tmpPath}': {ex.Message}");
            }
        }

        private static void FsyncExistingFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                fs.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[FileOfflineStorage] Background fsync failed for '{path}': {ex.Message}");
            }
        }

        private static void TryDeleteFileWithTmp(string path)
        {
            TryDeleteFile(path);
            TryDeleteFile(path + ".tmp");
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { MetaLog.Warning($"[FileOfflineStorage] Failed to delete '{path}': {ex.Message}"); }
        }

        private static void WriteNullableString(BinaryWriter w, string? s)
        {
            if (s == null) { w.Write(false); }
            else { w.Write(true); w.Write(s); }
        }

        private static string? ReadNullableString(BinaryReader r)
            => r.ReadBoolean() ? r.ReadString() : null;

        private static void WriteNullableBytes(BinaryWriter w, byte[]? b)
        {
            if (b == null) { w.Write(-1); }
            else { w.Write(b.Length); if (b.Length > 0) w.Write(b); }
        }

        private static byte[]? ReadNullableBytes(BinaryReader r)
        {
            var len = r.ReadInt32();
            if (len < 0) return null;
            if (len == 0) return Array.Empty<byte>();
            var bytes = r.ReadBytes(len);
            if (bytes.Length != len) throw new EndOfStreamException();
            return bytes;
        }

        private static void WriteUInt32LE(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static uint ReadUInt32LE(byte[] buf, int offset)
            => (uint)(buf[offset]
                | (buf[offset + 1] << 8)
                | (buf[offset + 2] << 16)
                | (buf[offset + 3] << 24));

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

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }

        private static uint ComputeCrc32(byte[] data, int offset, int count)
        {
            uint crc = 0xFFFFFFFFu;
            int end = offset + count;
            for (int i = offset; i < end; i++)
                crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }
    }
}
