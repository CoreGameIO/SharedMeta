using System;
using System.Runtime.CompilerServices;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>
    /// 0.26.6+ FNV-1a 32-bit hashing for deep-state-check CRC computation.
    /// Used by generated <c>*ApiClient</c> code (client side) and <c>MetaProviderBase</c>
    /// (server side) to fingerprint serialized state at the snapshot moment requested by
    /// <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c>.
    /// <para>
    /// FNV-1a is chosen because it's deterministic, has no dependencies, fits in a single
    /// register on every platform we target, and the 32-bit variant has acceptable
    /// collision probability for fingerprinting purposes. It's NOT cryptographic.
    /// </para>
    /// </summary>
    public static class DeepStateHashing
    {
        private const uint Fnv1aOffsetBasis = 2166136261u;
        private const uint Fnv1aPrime = 16777619u;

        /// <summary>
        /// FNV-1a 32-bit hash. Returns the well-known empty-input value
        /// (<c>2166136261</c> / <c>0x811C9DC5</c>) when <paramref name="bytes"/> is empty —
        /// safe to compare directly against another empty-input hash.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Fnv1a32(ReadOnlySpan<byte> bytes)
        {
            uint hash = Fnv1aOffsetBasis;
            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= Fnv1aPrime;
            }
            return hash;
        }

        /// <summary>
        /// 0.26.6+ Server-side deep-state-check helper — serializes <paramref name="state"/>,
        /// computes FNV-1a CRC, compares with <paramref name="clientDebug"/>'s
        /// <see cref="PayloadDebug.PreStateCrc"/>. Returns a <see cref="PayloadDebug"/> carrying
        /// the server's bytes and <see cref="SnapshotTiming.Before"/> on mismatch; null when
        /// matching OR when <paramref name="clientDebug"/> is null. This is the breakpoint-friendly
        /// surface called by generated <c>*Dispatcher.g.cs</c> for methods annotated
        /// <c>[MetaMethod(DeepStateCheck = SnapshotTiming.Before|Both)]</c>.
        /// </summary>
        public static PayloadDebug? CheckBefore<TState>(IMetaSerializer serializer, TState state, PayloadDebug? clientDebug)
            where TState : class
        {
            if (clientDebug == null) return null;
            var bytes = serializer.PackForExternalUsage(state);
            if (Fnv1a32(bytes) == clientDebug.PreStateCrc) return null;
            return new PayloadDebug { DesyncStateBytes = bytes, DesyncTiming = SnapshotTiming.Before };
        }

        /// <summary>
        /// 0.26.6+ Server-side deep-state-check helper for the <c>After</c> timing. Same
        /// contract as <see cref="CheckBefore{TState}"/>, compares against
        /// <see cref="PayloadDebug.PostStateCrc"/>. Generated dispatchers short-circuit this
        /// call when a Before-mismatch was already captured (<c>_dsDebug != null</c>) so the
        /// returned <see cref="PayloadDebug"/> is always the first failing timing.
        /// </summary>
        public static PayloadDebug? CheckAfter<TState>(IMetaSerializer serializer, TState state, PayloadDebug? clientDebug)
            where TState : class
        {
            if (clientDebug == null) return null;
            var bytes = serializer.PackForExternalUsage(state);
            if (Fnv1a32(bytes) == clientDebug.PostStateCrc) return null;
            return new PayloadDebug { DesyncStateBytes = bytes, DesyncTiming = SnapshotTiming.After };
        }

        /// <summary>
        /// <see cref="CheckBefore{TState}(IMetaSerializer, TState, PayloadDebug?)"/> against a
        /// precomputed <paramref name="stateHash"/> — the generated <c>{State}CanonicalHash</c>,
        /// which ignores dictionary / hash set iteration order. The serialized bytes are only
        /// produced on a mismatch, for the report.
        /// </summary>
        public static PayloadDebug? CheckBefore<TState>(IMetaSerializer serializer, TState state, uint stateHash, PayloadDebug? clientDebug)
            where TState : class
        {
            if (clientDebug == null || stateHash == clientDebug.PreStateCrc) return null;
            return new PayloadDebug { DesyncStateBytes = serializer.PackForExternalUsage(state), DesyncTiming = SnapshotTiming.Before };
        }

        /// <summary><see cref="CheckBefore{TState}(IMetaSerializer, TState, uint, PayloadDebug?)"/> for the <c>After</c> timing.</summary>
        public static PayloadDebug? CheckAfter<TState>(IMetaSerializer serializer, TState state, uint stateHash, PayloadDebug? clientDebug)
            where TState : class
        {
            if (clientDebug == null || stateHash == clientDebug.PostStateCrc) return null;
            return new PayloadDebug { DesyncStateBytes = serializer.PackForExternalUsage(state), DesyncTiming = SnapshotTiming.After };
        }
    }

    /// <summary>
    /// Implemented by a type the generated <c>{State}CanonicalHash</c> cannot walk (private
    /// serialized members) and whose serialized bytes depend on a dictionary or hash set iteration
    /// order: feed the content into <paramref name="hash"/> so that equal content gives an equal
    /// hash on client and server. Use <see cref="CanonicalHash.AddUnordered"/> for unordered parts.
    /// </summary>
    public interface ICanonicalHashable
    {
        void AddCanonicalHash(ref CanonicalHash hash);
    }

    /// <summary>
    /// Order-sensitive 64-bit fingerprint accumulator used by the generated <c>{State}CanonicalHash</c>.
    /// Equal content gives an equal value on every platform: floats are normalized (-0 → +0, one
    /// NaN), dictionaries and hash sets go through <see cref="UnorderedHash"/>. Not cryptographic.
    /// </summary>
    public struct CanonicalHash
    {
        private const ulong NullMark = 0x6A09E667F3BCC909UL;
        private const ulong PresentMark = 0xBB67AE8584CAA73BUL;
        private const ulong NaNBits = 0x7FF8000000000000UL;

        private ulong _state;

        public void Add(ulong value)
        {
            unchecked { _state = Mix64((_state ^ value) + 0x9E3779B97F4A7C15UL); }
        }

        public void Add(long value) => Add(unchecked((ulong)value));
        public void Add(bool value) => Add(value ? 1UL : 2UL);
        public void AddNull() => Add(NullMark);
        public void AddPresent() => Add(PresentMark);

        public void Add(float value)
        {
            if (float.IsNaN(value)) { Add(NaNBits); return; }
            if (value == 0f) value = 0f;
            Add(unchecked((ulong)(uint)BitConverter.SingleToInt32Bits(value)));
        }

        public void Add(double value)
        {
            if (double.IsNaN(value)) { Add(NaNBits); return; }
            if (value == 0d) value = 0d;
            Add(unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
        }

        public void Add(decimal value)
        {
            var bits = decimal.GetBits(value);
            for (int i = 0; i < bits.Length; i++) Add((long)bits[i]);
        }

        public void Add(string? value)
        {
            if (value == null) { AddNull(); return; }
            Add((long)value.Length);
            for (int i = 0; i < value.Length; i++) Add((ulong)value[i]);
        }

        public void Add(ReadOnlySpan<byte> bytes)
        {
            Add((long)bytes.Length);
            ulong word = 0;
            int shift = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                word |= (ulong)bytes[i] << shift;
                shift += 8;
                if (shift == 64) { Add(word); word = 0; shift = 0; }
            }
            if (shift != 0) Add(word);
        }

        public void AddBytes(byte[]? bytes)
        {
            if (bytes == null) { AddNull(); return; }
            Add(new ReadOnlySpan<byte>(bytes));
        }

        /// <summary>Close an unordered collection: its entries in any order give the same value.</summary>
        public void AddUnordered(in UnorderedHash set) => Add(set.Finish());

        public ulong Value => Mix64(_state);

        /// <summary>The 32-bit form carried in <see cref="PayloadDebug"/>.</summary>
        public uint ToUInt32()
        {
            var v = Value;
            return unchecked((uint)(v ^ (v >> 32)));
        }

        internal static ulong Mix64(ulong z)
        {
            unchecked
            {
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }
    }

    /// <summary>
    /// Commutative accumulator of entry fingerprints (one <see cref="CanonicalHash"/> per dictionary
    /// entry / set element). Sum and rotated xor of mixed entries, closed by a non-linear finish, so
    /// nested unordered collections do not merge into one sum.
    /// </summary>
    public struct UnorderedHash
    {
        private ulong _sum;
        private ulong _xor;
        private long _count;

        public void Add(in CanonicalHash entry)
        {
            unchecked
            {
                var e = CanonicalHash.Mix64(entry.Value ^ 0x3C6EF372FE94F82BUL);
                _sum += e;
                _xor ^= (e << 23) | (e >> 41);
                _count++;
            }
        }

        internal ulong Finish()
            => CanonicalHash.Mix64(0xA54FF53A5F1D36F1UL ^ _sum ^ CanonicalHash.Mix64(_xor) ^ CanonicalHash.Mix64(unchecked((ulong)_count)));
    }
}
