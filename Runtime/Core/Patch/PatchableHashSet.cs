using System;
using System.Collections;
using System.Collections.Generic;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Wraps a HashSet&lt;T&gt; with automatic change tracking for ServerPatch mode. Adding or removing
    /// an item records that item only (an entry keyed by the serialized item); Clear records a clear
    /// followed by the items added afterwards. Bulk operations, raw access and <see cref="SetDirty"/>
    /// send the whole set. Iteration order is not replicated.
    /// </summary>
    public class PatchableHashSet<T> : ISet<T>, IReadOnlyCollection<T>, IPatchRawView
    {
        private readonly HashSet<T> _set;
        private readonly PatchNode? _parentNode;
        private readonly IPatchNodeOwner? _owner;
        private readonly int _fieldId;
        private readonly IMetaSerializer? _serializer;

        public PatchableHashSet(HashSet<T> set, PatchNode? parentNode, int fieldId, IMetaSerializer? serializer)
        {
            _set = set;
            _parentNode = parentNode;
            _fieldId = fieldId;
            _serializer = serializer;
            _node = PatchNode.BindField(parentNode, fieldId, serializer);
        }

        /// <summary>Member <paramref name="fieldId"/> of the object <paramref name="owner"/> wraps; the node is created on the first write.</summary>
        public PatchableHashSet(HashSet<T> set, IPatchNodeOwner? owner, int fieldId, IMetaSerializer? serializer)
        {
            _set = set;
            _owner = owner;
            _fieldId = fieldId;
            _serializer = serializer;
        }

        /// <summary>Explicitly mark this collection as dirty.</summary>
        public void SetDirty()
        {
            MarkChanged();
        }

        /// <summary>Access the underlying HashSet directly.</summary>
        public HashSet<T> Inner => _set;
        object? IPatchRawView.RawObject => _set;

        /// <summary>Implicit conversion from HashSet for assignment compatibility in PatchWrapper setters.</summary>
        public static implicit operator PatchableHashSet<T>(HashSet<T> set) => new(set, (PatchNode?)null, 0, null);

        [global::SharedMeta.Core.PatchFallback("raw HashSet handed to code patch tracking cannot follow; the collection travels whole")]
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull("s")]
        public static implicit operator HashSet<T>?(PatchableHashSet<T>? s)
        {
            if (s == null) return null;
            s.MarkChanged();
            return s._set;
        }

        // Kept: after the field is assigned another set, this one's writes stay off the new node.
        private PatchNode? _node;
        private PatchNode? Node() => _serializer != null ? PatchNode.ResolveField(ref _node, _owner, _parentNode, _fieldId, _set) : null;

        // Serialized once, when the patch is finalized — not on every write.
        private void MarkChanged() => Node()?.MarkTerminalDeferred(() => PatchCanonical.Pack(_set, _serializer!));

        private void MarkItem(T item, bool added)
        {
            var node = Node();
            if (node == null) return;
            // A null item cannot key an entry: the set travels whole.
            if (item == null) node.MarkTerminalDeferred(() => PatchCanonical.Pack(_set, _serializer!));
            else node.MarkSetItem(_set, item, _serializer!, added);
        }

        // === Mutating operations (auto-mark dirty) ===

        public bool Add(T item)
        {
            var added = _set.Add(item);
            if (added) MarkItem(item, added: true);
            return added;
        }

        void ICollection<T>.Add(T item) => Add(item);

        public bool Remove(T item)
        {
            var removed = _set.Remove(item);
            if (removed) MarkItem(item, added: false);
            return removed;
        }

        public void Clear()
        {
            _set.Clear();
            Node()?.MarkCollectionCleared();
        }

        public void UnionWith(IEnumerable<T> other)
        {
            _set.UnionWith(other);
            MarkChanged();
        }

        public void IntersectWith(IEnumerable<T> other)
        {
            _set.IntersectWith(other);
            MarkChanged();
        }

        public void ExceptWith(IEnumerable<T> other)
        {
            _set.ExceptWith(other);
            MarkChanged();
        }

        public void SymmetricExceptWith(IEnumerable<T> other)
        {
            _set.SymmetricExceptWith(other);
            MarkChanged();
        }

        public int RemoveWhere(Predicate<T> match)
        {
            var removed = _set.RemoveWhere(match);
            if (removed > 0) MarkChanged();
            return removed;
        }

        // === Read-only operations (no marking) ===

        public int Count => _set.Count;
        public bool IsReadOnly => false;

        public bool Contains(T item) => _set.Contains(item);
        public bool IsSubsetOf(IEnumerable<T> other) => _set.IsSubsetOf(other);
        public bool IsSupersetOf(IEnumerable<T> other) => _set.IsSupersetOf(other);
        public bool IsProperSupersetOf(IEnumerable<T> other) => _set.IsProperSupersetOf(other);
        public bool IsProperSubsetOf(IEnumerable<T> other) => _set.IsProperSubsetOf(other);
        public bool Overlaps(IEnumerable<T> other) => _set.Overlaps(other);
        public bool SetEquals(IEnumerable<T> other) => _set.SetEquals(other);
        public void CopyTo(T[] array, int arrayIndex) => _set.CopyTo(array, arrayIndex);
        public void TrimExcess() => _set.TrimExcess();
#if !NETSTANDARD2_1
        public int EnsureCapacity(int capacity) => _set.EnsureCapacity(capacity);
#endif

        public HashSet<T>.Enumerator GetEnumerator() => _set.GetEnumerator();
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => _set.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _set.GetEnumerator();
    }
}
