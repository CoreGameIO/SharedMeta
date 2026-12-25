using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Storage;
using SharedMeta.Core;

namespace SharedMeta.Server.Core.Storage
{
    /// <summary>
    /// Simple file-based grain storage provider.
    ///
    /// Serialization is selected by <see cref="FileGrainStorageOptions.UseOrleansSerializer"/>:
    /// when true (default), Orleans <see cref="Serializer"/> is used so any grain state type
    /// with <c>[GenerateSerializer]</c> works — same shape as Azure Tables / Redis / ADO.NET
    /// providers. When false, the framework <see cref="IMetaSerializer"/> (MemoryPack /
    /// MessagePack) is used, which requires the corresponding transport attributes on the
    /// grain state type.
    ///
    /// <para>File layout: <c>{RootDirectory}/s-{encoded stateName}/g-{encoded grainId}.bin</c>.
    /// Names are encoded so that two grain ids differing only in case — distinct grains in
    /// Orleans — never share a file on a case-insensitive file system (Windows, macOS): anything
    /// outside <c>[a-z0-9_-]</c> becomes <c>%XX</c> (UTF-8), overlong names end in a hash, and the
    /// <c>g-</c> prefix keeps names clear of reserved device names.</para>
    ///
    /// <para>Each file starts with a header carrying the ETag (random per write), so optimistic
    /// concurrency does not depend on file timestamps.</para>
    /// </summary>
    public class FileGrainStorage : IGrainStorage
    {
        private static readonly byte[] Magic = { (byte)'S', (byte)'M', (byte)'F', (byte)'S', 1 };
        private const int HeaderLength = 5 + 16;
        private const int MaxEncodedNameLength = 150;

        private readonly FileGrainStorageOptions _options;
        private readonly IMetaSerializer? _metaSerializer;
        private readonly Serializer? _orleansSerializer;
        private readonly ILogger<FileGrainStorage> _logger;

        // Fixed stripe set: one lock per file without a per-grain object that is never freed.
        private readonly SemaphoreSlim[] _locks;
        private int _legacyWarningLogged;

        private static readonly char[] LegacyInvalidChars = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

        public FileGrainStorage(
            FileGrainStorageOptions options,
            Serializer? orleansSerializer,
            IMetaSerializer? metaSerializer,
            ILogger<FileGrainStorage> logger)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            if (_options.UseOrleansSerializer)
            {
                _orleansSerializer = orleansSerializer
                    ?? throw new InvalidOperationException(
                        "FileGrainStorage is configured with UseOrleansSerializer=true but no Orleans Serializer is registered.");
            }
            else
            {
                _metaSerializer = metaSerializer
                    ?? throw new InvalidOperationException(
                        "FileGrainStorage is configured with UseOrleansSerializer=false but no IMetaSerializer is registered.");
            }

            _locks = new SemaphoreSlim[256];
            for (int i = 0; i < _locks.Length; i++) _locks[i] = new SemaphoreSlim(1, 1);
        }

        public async Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            var filePath = GetFilePath(stateName, grainId);
            var semaphore = GetLock(filePath);
            await semaphore.WaitAsync();
            try
            {
                if (!File.Exists(filePath))
                {
                    WarnIfLegacyFile(stateName, grainId);
                    SetNoRecord(grainState);
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(filePath);
                var etag = ReadETag(bytes, filePath);
                grainState.State = Deserialize<T>(new ReadOnlyMemory<byte>(bytes, HeaderLength, bytes.Length - HeaderLength));
                grainState.RecordExists = true;
                grainState.ETag = etag;

                _logger.LogDebug("Read grain state {StateName}/{GrainId} from {Path}",
                    stateName, grainId, filePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to read grain state {StateName}/{GrainId} from {Path}",
                    stateName, grainId, filePath);
                throw;
            }
            finally
            {
                semaphore.Release();
            }
        }

        public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            var filePath = GetFilePath(stateName, grainId);
            var semaphore = GetLock(filePath);
            await semaphore.WaitAsync();
            try
            {
                await CheckETagAsync(filePath, grainState.ETag, stateName, grainId);

                var dir = Path.GetDirectoryName(filePath)!;
                Directory.CreateDirectory(dir);

                var etagBytes = Guid.NewGuid().ToByteArray();
                var payload = Serialize(grainState.State);
                var bytes = new byte[HeaderLength + payload.Length];
                Magic.CopyTo(bytes, 0);
                etagBytes.CopyTo(bytes, Magic.Length);
                payload.CopyTo(bytes, HeaderLength);

                var tempPath = filePath + ".tmp";
                await File.WriteAllBytesAsync(tempPath, bytes);
                File.Move(tempPath, filePath, overwrite: true);

                grainState.RecordExists = true;
                grainState.ETag = ToETag(etagBytes);

                _logger.LogDebug("Wrote grain state {StateName}/{GrainId} to {Path}",
                    stateName, grainId, filePath);
            }
            catch (InconsistentStateException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write grain state {StateName}/{GrainId} to {Path}",
                    stateName, grainId, filePath);
                throw;
            }
            finally
            {
                semaphore.Release();
            }
        }

        public async Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            var filePath = GetFilePath(stateName, grainId);
            var semaphore = GetLock(filePath);
            await semaphore.WaitAsync();
            try
            {
                await CheckETagAsync(filePath, grainState.ETag, stateName, grainId);
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    _logger.LogDebug("Cleared grain state {StateName}/{GrainId} at {Path}",
                        stateName, grainId, filePath);
                }

                SetNoRecord(grainState);
            }
            finally
            {
                semaphore.Release();
            }
        }

        // Orleans leaves this to the provider: a grain that goes on after clearing its state must not see,
        // and store again, the old values.
        private static void SetNoRecord<T>(IGrainState<T> grainState)
        {
            grainState.State = typeof(T).IsValueType || typeof(T).GetConstructor(Type.EmptyTypes) != null
                ? Activator.CreateInstance<T>()
                : default!;
            grainState.RecordExists = false;
            grainState.ETag = null;
        }

        /// <summary>
        /// The caller's ETag must describe what is on disk: null for "no record", the header's ETag
        /// otherwise. Covers a write over a record the caller never read and a write after the
        /// record was deleted underneath, not only a changed one.
        /// </summary>
        private async Task CheckETagAsync(string filePath, string? expected, string stateName, GrainId grainId)
        {
            string? current = null;
            if (File.Exists(filePath))
            {
                var header = new byte[HeaderLength];
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int read = 0;
                    while (read < HeaderLength)
                    {
                        int n = await stream.ReadAsync(header, read, HeaderLength - read);
                        if (n == 0) break;
                        read += n;
                    }
                    current = read == HeaderLength ? ReadETag(header, filePath) : null;
                }
            }

            if (current != expected)
                throw new InconsistentStateException(
                    $"ETag mismatch for {stateName}/{grainId}: stored={current ?? "<none>"}, expected={expected ?? "<none>"}",
                    expected, current);
        }

        private static string ReadETag(byte[] bytes, string filePath)
        {
            if (bytes.Length < HeaderLength || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException(
                    $"'{filePath}' is not a FileGrainStorage file of this version. The format changed in 0.50.0 " +
                    "(ETag header, encoded names): delete the storage directory for development data, or rewrite " +
                    "the records — see the FileGrainStorage section of the guide.");
            var etag = new byte[16];
            Array.Copy(bytes, Magic.Length, etag, 0, 16);
            return ToETag(etag);
        }

        private static string ToETag(byte[] etagBytes) => new Guid(etagBytes).ToString("N");

        private byte[] Serialize<T>(T value)
        {
            return _orleansSerializer is not null
                ? _orleansSerializer.SerializeToArray(value)
                : _metaSerializer!.Pack(value).ToArray();
        }

        private T Deserialize<T>(ReadOnlyMemory<byte> bytes)
        {
            return _orleansSerializer is not null
                ? _orleansSerializer.Deserialize<T>(bytes)
                : _metaSerializer!.Unpack<T>(bytes);
        }

        private string GetFilePath(string stateName, GrainId grainId)
            => Path.Combine(_options.RootDirectory, "s-" + EncodeName(stateName), "g-" + EncodeName(grainId.ToString()) + ".bin");

        /// <summary>
        /// Case-preserving, file-system-safe, bounded: lowercase letters, digits, '_' and '-' stay;
        /// everything else (upper case included) becomes %XX of its UTF-8 bytes. Public for
        /// migration tooling that has to locate a record's file.
        /// </summary>
        public static string EncodeName(string input)
        {
            var sb = new StringBuilder(input.Length);
            foreach (var b in Encoding.UTF8.GetBytes(input))
            {
                char c = (char)b;
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('%').Append(((int)b).ToString("X2"));
            }
            if (sb.Length <= MaxEncodedNameLength) return sb.ToString();

            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            var hex = new StringBuilder(32);
            for (int i = 0; i < 16; i++) hex.Append(hash[i].ToString("x2"));
            return sb.ToString(0, 100) + "~" + hex;
        }

        private void WarnIfLegacyFile(string stateName, GrainId grainId)
        {
            if (Volatile.Read(ref _legacyWarningLogged) == 1) return;
            var legacyId = grainId.ToString();
            foreach (var c in LegacyInvalidChars) legacyId = legacyId.Replace(c, '+');
            var legacyPath = Path.Combine(_options.RootDirectory, stateName, legacyId + ".bin");
            if (!File.Exists(legacyPath) || Interlocked.Exchange(ref _legacyWarningLogged, 1) == 1) return;
            _logger.LogWarning(
                "FileGrainStorage: found a record in the pre-0.50.0 layout ({Path}); it is not read. The format " +
                "changed (encoded names, ETag header). Delete '{Root}' for development data, or rewrite the records " +
                "with the old and new provider side by side — see the FileGrainStorage section of the guide.",
                legacyPath, _options.RootDirectory);
        }

        private SemaphoreSlim GetLock(string filePath)
        {
            uint hash = 2166136261;
            foreach (var c in filePath) hash = (hash ^ c) * 16777619;
            return _locks[hash % (uint)_locks.Length];
        }
    }
}
