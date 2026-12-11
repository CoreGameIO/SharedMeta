using System;
using System.Buffers;
using System.Collections.Generic;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Wire form of a <see cref="PatchNode"/> tree, independent of the project's serializer: the user
    /// data inside a patch (values, keys, list elements) is already packed by the
    /// <see cref="IMetaSerializer"/>, and the tree around it is a framework envelope. One format for
    /// MemoryPack and MessagePack projects alike, and compact — a field change costs a few bytes of
    /// framing instead of a fixed object layout per node.
    /// <para>
    /// Layout: one format byte (<see cref="FormatV1"/>), then the root node. A node is a header byte
    /// — bits 0-2 kind (7 = escape: the kind follows as a byte), bit 3 field id, bit 4 value, bit 5
    /// key, bit 6 children, bit 7 extras — followed by the parts present, in that order: field id as
    /// a zigzag varint; value and key as varint length + bytes; children as varint count + nodes;
    /// extras as varint block length + flags byte + content (flag 0x01: structural ops). A reader
    /// skips extras it does not know by the block length, so later formats can add node data
    /// without breaking older readers.
    /// </para>
    /// </summary>
    public static class PatchCodec
    {
        /// <summary>'P' in the high nibble, format version 1 in the low.</summary>
        public const byte FormatV1 = 0x51;

        private const int KindMask = 0x07;
        private const int KindEscape = 0x07;
        private const int HasFieldId = 0x08;
        private const int HasValue = 0x10;
        private const int HasKey = 0x20;
        private const int HasChildren = 0x40;
        private const int HasExtras = 0x80;
        private const int ExtraOps = 0x01;

        // Patches from clients (desync reports) are untrusted: bound the nesting a reader follows.
        private const int MaxDepth = 256;

        /// <summary>The encoded patch.</summary>
        public static byte[] Encode(PatchNode root)
        {
            var bytes = new byte[1 + Measure(root)];
            bytes[0] = FormatV1;
            var at = 1;
            WriteNode(bytes, ref at, root);
            return bytes;
        }

        /// <summary>Encode into <paramref name="writer"/>.</summary>
        public static void Write(IBufferWriter<byte> writer, PatchNode root)
        {
            var size = 1 + Measure(root);
            var span = writer.GetSpan(size).Slice(0, size);
            span[0] = FormatV1;
            var at = 1;
            WriteNode(span, ref at, root);
            writer.Advance(size);
        }

        public static PatchNode Decode(byte[] data) => Decode(new ReadOnlySpan<byte>(data));

        public static PatchNode Decode(ReadOnlyMemory<byte> data) => Decode(data.Span);

        public static PatchNode Decode(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0 || data[0] != FormatV1)
                throw new FormatException(data.Length == 0
                    ? "Empty patch."
                    : $"Unknown patch format 0x{data[0]:x2} (this build reads 0x{FormatV1:x2}).");
            var at = 1;
            var root = ReadNode(data, ref at, 0);
            if (at != data.Length) throw new FormatException("Trailing bytes after the patch.");
            return root;
        }

        // ---- Encoding ----

        private static int Measure(PatchNode node)
        {
            var size = 1;
            if ((int)node.Kind >= KindEscape) size++;
            if (node.FieldId != 0) size += VarSize(ZigZag(node.FieldId));
            if (node.Value != null) size += VarSize((ulong)node.Value.Length) + node.Value.Length;
            if (node.Key != null) size += VarSize((ulong)node.Key.Length) + node.Key.Length;
            if (node.Children is { Count: > 0 } children)
            {
                size += VarSize((ulong)children.Count);
                foreach (var child in children) size += Measure(child);
            }
            if (node.StructuralOps is { Count: > 0 })
            {
                var block = MeasureExtras(node);
                size += VarSize((ulong)block) + block;
            }
            return size;
        }

        private static int MeasureExtras(PatchNode node)
        {
            var ops = node.StructuralOps!;
            var size = 1 + VarSize((ulong)ops.Count);
            foreach (var op in ops)
            {
                size++;
                if (HasIndex(op.Kind)) size += VarSize((ulong)op.Index);
                if (HasElement(op.Kind))
                {
                    var length = op.ElementBytes == null ? 0 : op.ElementBytes.Length + 1;
                    size += VarSize((ulong)length) + (op.ElementBytes?.Length ?? 0);
                }
            }
            return size;
        }

        private static void WriteNode(Span<byte> span, ref int at, PatchNode node)
        {
            var kind = (int)node.Kind;
            var header = kind >= KindEscape ? KindEscape : kind;
            if (node.FieldId != 0) header |= HasFieldId;
            if (node.Value != null) header |= HasValue;
            if (node.Key != null) header |= HasKey;
            if (node.Children is { Count: > 0 }) header |= HasChildren;
            if (node.StructuralOps is { Count: > 0 }) header |= HasExtras;

            span[at++] = (byte)header;
            if (kind >= KindEscape) span[at++] = (byte)kind;
            if (node.FieldId != 0) WriteVar(span, ref at, ZigZag(node.FieldId));
            if (node.Value != null) WriteBytes(span, ref at, node.Value);
            if (node.Key != null) WriteBytes(span, ref at, node.Key);
            if (node.Children is { Count: > 0 } children)
            {
                WriteVar(span, ref at, (ulong)children.Count);
                foreach (var child in children) WriteNode(span, ref at, child);
            }
            if (node.StructuralOps is { Count: > 0 } ops)
            {
                WriteVar(span, ref at, (ulong)MeasureExtras(node));
                span[at++] = ExtraOps;
                WriteVar(span, ref at, (ulong)ops.Count);
                foreach (var op in ops)
                {
                    span[at++] = (byte)op.Kind;
                    if (HasIndex(op.Kind)) WriteVar(span, ref at, (ulong)op.Index);
                    if (HasElement(op.Kind))
                    {
                        // Length + 1, so that 0 is a null element (distinct from an empty one).
                        if (op.ElementBytes == null) WriteVar(span, ref at, 0);
                        else
                        {
                            WriteVar(span, ref at, (ulong)op.ElementBytes.Length + 1);
                            op.ElementBytes.CopyTo(span.Slice(at));
                            at += op.ElementBytes.Length;
                        }
                    }
                }
            }
        }

        private static void WriteBytes(Span<byte> span, ref int at, byte[] bytes)
        {
            WriteVar(span, ref at, (ulong)bytes.Length);
            bytes.CopyTo(span.Slice(at));
            at += bytes.Length;
        }

        // ---- Decoding ----

        private static PatchNode ReadNode(ReadOnlySpan<byte> data, ref int at, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("Patch nested too deeply.");
            var header = ReadByte(data, ref at);
            var kind = header & KindMask;
            if (kind == KindEscape) kind = ReadByte(data, ref at);
            var node = new PatchNode { Kind = (PatchChildKind)kind };
            if ((header & HasFieldId) != 0) node.FieldId = UnZigZag(ReadVar(data, ref at));
            if ((header & HasValue) != 0) node.Value = ReadBytes(data, ref at);
            if ((header & HasKey) != 0) node.Key = ReadBytes(data, ref at);
            if ((header & HasChildren) != 0)
            {
                var count = ReadCount(data, ref at);
                var children = new List<PatchNode>(count);
                for (int i = 0; i < count; i++)
                {
                    var child = ReadNode(data, ref at, depth + 1);
                    child.Parent = node;
                    children.Add(child);
                }
                node.Children = children;
            }
            if ((header & HasExtras) != 0)
            {
                // Read only from the block's own slice: nothing in it can reach the next node.
                var length = ReadCount(data, ref at);
                var block = data.Slice(at, length);
                at += length;
                var blockAt = 0;
                var flags = ReadByte(block, ref blockAt);
                if ((flags & ExtraOps) != 0) node.StructuralOps = ReadOps(block, ref blockAt);
                // The rest of the block: extras of a later format, not this reader's business.
            }
            return node;
        }

        private static List<PatchListOp> ReadOps(ReadOnlySpan<byte> block, ref int at)
        {
            var count = ReadCount(block, ref at);
            var ops = new List<PatchListOp>(count);
            for (int i = 0; i < count; i++)
            {
                var op = new PatchListOp { Kind = (PatchListOpKind)ReadByte(block, ref at) };
                if (HasIndex(op.Kind))
                {
                    var index = ReadVar(block, ref at);
                    if (index > int.MaxValue) throw new FormatException("Patch op index out of range.");
                    op.Index = (int)index;
                }
                if (HasElement(op.Kind))
                {
                    var length = ReadVar(block, ref at);
                    if (length > 0)
                    {
                        var n = length - 1;
                        if (n > (ulong)(block.Length - at)) throw new FormatException("Patch op element runs past its block.");
                        op.ElementBytes = block.Slice(at, (int)n).ToArray();
                        at += (int)n;
                    }
                }
                ops.Add(op);
            }
            return ops;
        }

        private static byte[] ReadBytes(ReadOnlySpan<byte> data, ref int at)
        {
            var length = ReadCount(data, ref at);
            var bytes = data.Slice(at, length).ToArray();
            at += length;
            return bytes;
        }

        // A count or length: never more than what is left, so a forged length cannot allocate.
        private static int ReadCount(ReadOnlySpan<byte> data, ref int at)
        {
            var value = ReadVar(data, ref at);
            if (value > (ulong)(data.Length - at)) throw new FormatException("Patch length exceeds the data.");
            return (int)value;
        }

        private static byte ReadByte(ReadOnlySpan<byte> data, ref int at)
        {
            if (at >= data.Length) throw new FormatException("Truncated patch.");
            return data[at++];
        }

        // ---- Varints ----

        private static bool HasIndex(PatchListOpKind kind)
            => kind == PatchListOpKind.Insert || kind == PatchListOpKind.RemoveAt || kind == PatchListOpKind.Set;

        private static bool HasElement(PatchListOpKind kind)
            => kind == PatchListOpKind.Insert || kind == PatchListOpKind.Set || kind == PatchListOpKind.FullReplace;

        private static ulong ZigZag(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));
        private static long UnZigZag(ulong value) => unchecked((long)(value >> 1) ^ -(long)(value & 1));

        private static int VarSize(ulong value)
        {
            var size = 1;
            while (value >= 0x80) { value >>= 7; size++; }
            return size;
        }

        private static void WriteVar(Span<byte> span, ref int at, ulong value)
        {
            while (value >= 0x80)
            {
                span[at++] = (byte)(value | 0x80);
                value >>= 7;
            }
            span[at++] = (byte)value;
        }

        private static ulong ReadVar(ReadOnlySpan<byte> data, ref int at)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                var b = ReadByte(data, ref at);
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
            throw new FormatException("Malformed varint in patch.");
        }
    }
}
