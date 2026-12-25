using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// How <see cref="FileOfflineStorage"/> lays its data out in bytes. Everything is kept in frames:
    /// length, CRC32, payload. The payload starts with the version of its format.
    /// </summary>
    internal static class OfflineFileFormat
    {
        private const byte HeaderVersion = 1;
        private const byte WalEntryVersion = 2;
        private const byte CheckpointVersion = 2;

        private const int FrameHeaderSize = 8;
        private const int MaxPayloadSize = 64 * 1024 * 1024;

        public static byte[] Encode(OfflineWalHeader header) => Frame(256, writer =>
        {
            writer.Write(HeaderVersion);
            writer.Write(header.ClientInstanceId.ToByteArray());
            writer.Write(header.LastCallCounter);
            writer.Write(header.PlayerId);
            WriteNullableString(writer, header.ClientAppVersion);
            writer.Write(header.ClientSignatureHash);
            WriteNullableBytes(writer, header.ClientSignatureBytes);
            writer.Write(header.LastServerTimeTicks);
            writer.Write(header.SavedUtcTicks);
        });

        public static byte[] Encode(OfflineWalEntry entry) => Frame(128 + (entry.Payload?.Length ?? 0), writer =>
        {
            writer.Write(WalEntryVersion);
            writer.Write(entry.CallCounter);
            writer.Write(entry.EntityId ?? "");
            writer.Write(entry.StateTypeName ?? "");
            writer.Write(entry.StateTypeId);
            writer.Write(entry.MethodId);
            WriteNullableBytes(writer, entry.Payload);
            writer.Write(entry.ServerTimeTicks);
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
        });

        public static byte[] Encode(OfflineEntityCheckpoint checkpoint) => Frame(256 + (checkpoint.StateBytes?.Length ?? 0), writer =>
        {
            writer.Write(CheckpointVersion);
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
            writer.Write(checkpoint.AppliedCallCounter);
            writer.Write(checkpoint.ClientSignatureHash);
            WriteNullableString(writer, checkpoint.ClientAppVersion);
            writer.Write(checkpoint.CapturedAtUtcTicks);
            writer.Write(checkpoint.LastServerTimeTicks);
            writer.Write(checkpoint.SavedUtcTicks);
            WriteAppliedCrossCalls(writer, checkpoint.AppliedCrossCalls);
        });

        /// <summary>Null when the bytes are damaged or written by a version this one does not know.</summary>
        public static OfflineWalHeader? DecodeHeader(byte[] file) => DecodeFile(file, reader =>
        {
            if (reader.ReadByte() != HeaderVersion) return null;
            return new OfflineWalHeader
            {
                ClientInstanceId = ReadGuid(reader),
                LastCallCounter = reader.ReadInt64(),
                PlayerId = reader.ReadString(),
                ClientAppVersion = ReadNullableString(reader),
                ClientSignatureHash = reader.ReadUInt64(),
                ClientSignatureBytes = ReadNullableBytes(reader),
                LastServerTimeTicks = reader.ReadInt64(),
                SavedUtcTicks = reader.ReadInt64(),
            };
        });

        /// <inheritdoc cref="DecodeHeader"/>
        public static OfflineEntityCheckpoint? DecodeCheckpoint(byte[] file) => DecodeFile(file, reader =>
        {
            if (reader.ReadByte() != CheckpointVersion) return null;
            return new OfflineEntityCheckpoint
            {
                EntityId = reader.ReadString(),
                StateTypeName = reader.ReadString(),
                EntitySequenceNumber = reader.ReadInt64(),
                StateBytes = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                OptimisticRandomBytes = ReadNullableBytes(reader),
                NamedRandomsBytes = ReadNullableBytes(reader),
                ConfigVersions = ReadConfigVersions(reader),
                AppliedCallCounter = reader.ReadInt64(),
                ClientSignatureHash = reader.ReadUInt64(),
                ClientAppVersion = ReadNullableString(reader),
                CapturedAtUtcTicks = reader.ReadInt64(),
                LastServerTimeTicks = reader.ReadInt64(),
                SavedUtcTicks = reader.ReadInt64(),
                AppliedCrossCalls = ReadAppliedCrossCalls(reader),
            };
        });

        /// <summary>The entries up to the first frame that is damaged or was written only in part.</summary>
        /// <param name="validLength">Where that frame starts; the length of the file when there is none.</param>
        public static List<OfflineWalEntry> DecodeEntries(byte[] file, out int validLength)
        {
            var entries = new List<OfflineWalEntry>();
            validLength = 0;
            while (FrameLengthAt(file, validLength) is { } length
                   && Decode(file, validLength + FrameHeaderSize, length - FrameHeaderSize, ReadEntry) is { } entry)
            {
                entries.Add(entry);
                validLength += length;
            }
            return entries;
        }

        private static OfflineWalEntry? ReadEntry(BinaryReader reader)
        {
            if (reader.ReadByte() != WalEntryVersion) return null;
            var entry = new OfflineWalEntry
            {
                CallCounter = reader.ReadInt64(),
                EntityId = reader.ReadString(),
                StateTypeName = reader.ReadString(),
                StateTypeId = reader.ReadUInt16(),
                MethodId = reader.ReadUInt16(),
                Payload = ReadNullableBytes(reader) ?? Array.Empty<byte>(),
                ServerTimeTicks = reader.ReadInt64(),
                TraceParent = ReadNullableString(reader),
                CreatedAtUtcTicks = reader.ReadInt64(),
                ClientInstanceId = ReadGuid(reader),
                IsCrossOptimistic = reader.ReadBoolean(),
            };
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
            return entry;
        }

        private static List<ConfigVersionEntry>? ReadConfigVersions(BinaryReader reader)
        {
            var count = reader.ReadInt32();
            if (count < 0) return null;
            var versions = new List<ConfigVersionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                versions.Add(new ConfigVersionEntry
                {
                    TypeKey = reader.ReadUInt64(),
                    Version = new MetaConfigVersion(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()),
                });
            }
            return versions;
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

        private static byte[] Frame(int capacity, Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream(capacity);
            using var writer = new BinaryWriter(stream, Encoding.UTF8);
            stream.Position = FrameHeaderSize;
            write(writer);
            writer.Flush();
            var frame = stream.ToArray();
            var length = frame.Length - FrameHeaderSize;
            WriteUInt32LE(frame, 0, (uint)length);
            WriteUInt32LE(frame, 4, ComputeCrc32(frame, FrameHeaderSize, length));
            return frame;
        }

        // With its own header; null when there is no whole and undamaged frame.
        private static int? FrameLengthAt(byte[] file, int offset)
        {
            if (offset + FrameHeaderSize > file.Length) return null;
            var length = ReadUInt32LE(file, offset);
            if (length == 0 || length > MaxPayloadSize || offset + FrameHeaderSize + (long)length > file.Length) return null;
            if (ComputeCrc32(file, offset + FrameHeaderSize, (int)length) != ReadUInt32LE(file, offset + 4)) return null;
            return FrameHeaderSize + (int)length;
        }

        private static T? DecodeFile<T>(byte[] file, Func<BinaryReader, T?> read) where T : class
            => FrameLengthAt(file, 0) == file.Length ? Decode(file, FrameHeaderSize, file.Length - FrameHeaderSize, read) : null;

        private static T? Decode<T>(byte[] buffer, int offset, int count, Func<BinaryReader, T?> read) where T : class
        {
            try
            {
                using var reader = new BinaryReader(new MemoryStream(buffer, offset, count), Encoding.UTF8);
                return read(reader);
            }
            catch
            {
                return null;
            }
        }

        private static Guid ReadGuid(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new EndOfStreamException();
            return new Guid(bytes);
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
