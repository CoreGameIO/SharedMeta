using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Wraps a Dictionary&lt;TKey, TValue&gt; with automatic change tracking for ServerPatch mode.
    /// Setting or removing a key records that entry only (its value serialized once, at the end of
    /// the call); Clear records a clear followed by the entries set afterwards. Raw access and
    /// <see cref="SetDirty"/> send the whole dictionary. Iteration order is not replicated: the
    /// receiver ends up with the same entries, not necessarily in the same order.
    /// </summary>
    public class PatchableDictionary<TKey, TValue> : IDictionary<TKey, TValue>, IReadOnlyDictionary<TKey, TValue>, IPatchRawView
        where TKey : notnull
    {
        private readonly Dictionary<TKey, TValue> _dict;
        private readonly PatchNode? _parentNode;
        private readonly IPatchNodeOwner? _owner;
        private readonly int _fieldId;
        private readonly IMetaSerializer? _serializer;

        public PatchableDictionary(Dictionary<TKey, TValue> dict, PatchNode? parentNode, int fieldId, IMetaSerializer? serializer)
        {
            _dict = dict;
            _parentNode = parentNode;
            _fieldId = fieldId;
            _serializer = serializer;
            _node = PatchNode.BindField(parentNode, fieldId, serializer);
        }

        /// <summary>Member <paramref name="fieldId"/> of the object <paramref name="owner"/> wraps; the node is created on the first write.</summary>
        public PatchableDictionary(Dictionary<TKey, TValue> dict, IPatchNodeOwner? owner, int fieldId, IMetaSerializer? serializer)
        {
            _dict = dict;
            _owner = owner;
            _fieldId = fieldId;
            _serializer = serializer;
        }

        /// <summary>Explicitly mark this collection as dirty.</summary>
        public void SetDirty()
        {
            MarkChanged();
        }

        /// <summary>Access the underlying Dictionary directly.</summary>
        public Dictionary<TKey, TValue> Inner => _dict;
        object? IPatchRawView.RawObject => _dict;

        /// <summary>Implicit conversion from Dictionary for assignment compatibility in PatchWrapper setters.</summary>
        public static implicit operator PatchableDictionary<TKey, TValue>(Dictionary<TKey, TValue> dict) => new(dict, (PatchNode?)null, 0, null);

        [global::SharedMeta.Core.PatchFallback("raw Dictionary handed to code patch tracking cannot follow; the collection travels whole")]
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull("d")]
        public static implicit operator Dictionary<TKey, TValue>?(PatchableDictionary<TKey, TValue>? d)
        {
            if (d == null) return null;
            d.MarkChanged();
            return d._dict;
        }

        // Kept: after the field is assigned another dictionary, this one's writes stay off the new node.
        private PatchNode? _node;
        private PatchNode? Node() => _serializer != null ? PatchNode.ResolveField(ref _node, _owner, _parentNode, _fieldId, _dict) : null;

        // Serialized once, when the patch is finalized — not on every write.
        private void MarkChanged() => Node()?.MarkTerminalDeferred(() => PatchCanonical.Pack(_dict, _serializer!));

        private void MarkEntrySet(TKey key) => Node()?.MarkEntrySet(_dict, key, _serializer!);

        private void MarkEntryRemoved(TKey key) => Node()?.MarkEntryRemoved(_dict, key, _serializer!);

        // === Mutating operations (auto-mark dirty) ===

        public TValue this[TKey key]
        {
            get => _dict[key];
            set { _dict[key] = value; MarkEntrySet(key); }
        }

        public void Add(TKey key, TValue value)
        {
            _dict.Add(key, value);
            MarkEntrySet(key);
        }

        public void Add(KeyValuePair<TKey, TValue> item)
        {
            ((ICollection<KeyValuePair<TKey, TValue>>)_dict).Add(item);
            MarkEntrySet(item.Key);
        }

        public bool Remove(TKey key)
        {
            var removed = _dict.Remove(key);
            if (removed) MarkEntryRemoved(key);
            return removed;
        }

        public bool Remove(KeyValuePair<TKey, TValue> item)
        {
            var removed = ((ICollection<KeyValuePair<TKey, TValue>>)_dict).Remove(item);
            if (removed) MarkEntryRemoved(item.Key);
            return removed;
        }

        public void Clear()
        {
            _dict.Clear();
            Node()?.MarkCollectionCleared();
        }

        public bool TryAdd(TKey key, TValue value)
        {
#if NETSTANDARD2_1
            if (_dict.ContainsKey(key)) return false;
            _dict.Add(key, value);
            MarkEntrySet(key);
            return true;
#else
            var added = _dict.TryAdd(key, value);
            if (added) MarkEntrySet(key);
            return added;
#endif
        }

        // === Read-only operations (no marking) ===

        public int Count => _dict.Count;
        public bool IsReadOnly => false;
        public ICollection<TKey> Keys => _dict.Keys;
        public ICollection<TValue> Values => _dict.Values;
        IEnumerable<TKey> IReadOnlyDictionary<TKey, TValue>.Keys => _dict.Keys;
        IEnumerable<TValue> IReadOnlyDictionary<TKey, TValue>.Values => _dict.Values;

        public bool ContainsKey(TKey key) => _dict.ContainsKey(key);
        public bool ContainsValue(TValue value) => _dict.ContainsValue(value);
        public bool Contains(KeyValuePair<TKey, TValue> item) => ((ICollection<KeyValuePair<TKey, TValue>>)_dict).Contains(item);

        public bool TryGetValue(TKey key,
#if !NETSTANDARD2_1
            [MaybeNullWhen(false)]
#endif
            out TValue value) => _dict.TryGetValue(key, out value!);

#if !NETSTANDARD2_1
        public TValue? GetValueOrDefault(TKey key) => _dict.GetValueOrDefault(key);
        public TValue GetValueOrDefault(TKey key, TValue defaultValue) => _dict.GetValueOrDefault(key, defaultValue);
        public int EnsureCapacity(int capacity) => _dict.EnsureCapacity(capacity);
        public void TrimExcess() => _dict.TrimExcess();
        public void TrimExcess(int capacity) => _dict.TrimExcess(capacity);
#endif

        public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex) =>
            ((ICollection<KeyValuePair<TKey, TValue>>)_dict).CopyTo(array, arrayIndex);

        public Dictionary<TKey, TValue>.Enumerator GetEnumerator() => _dict.GetEnumerator();
        IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => _dict.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _dict.GetEnumerator();
    }
}
