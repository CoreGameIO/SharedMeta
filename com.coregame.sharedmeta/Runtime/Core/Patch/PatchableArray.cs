using System;
using System.Collections;
using System.Collections.Generic;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Wraps a T[] array with automatic change tracking for ServerPatch mode.
    /// Indexed set operations auto-mark the field as dirty when tracking is active.
    /// Arrays cannot be resized — Add/Insert/Remove throw NotSupportedException.
    /// </summary>
    public class PatchableArray<T> : IList<T>, IReadOnlyList<T>, IPatchRawView
    {
        private readonly T[] _array;
        private readonly PatchNode? _parentNode;
        private readonly int _fieldId;
        private readonly IMetaSerializer? _serializer;

        public PatchableArray(T[] array, PatchNode? parentNode, int fieldId, IMetaSerializer? serializer)
        {
            _array = array;
            _parentNode = parentNode;
            _fieldId = fieldId;
            _serializer = serializer;
            _node = PatchNode.BindField(parentNode, fieldId, serializer);
        }

        /// <summary>Explicitly mark this array as dirty.</summary>
        public void SetDirty()
        {
            MarkChanged();
        }

        /// <summary>Access the underlying array directly.</summary>
        public T[] Inner => _array;
        object? IPatchRawView.RawObject => _array;

        [global::SharedMeta.Core.PatchFallback("raw array handed to code patch tracking cannot follow; the collection travels whole")]
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull("a")]
        public static implicit operator T[]?(PatchableArray<T>? a)
        {
            if (a == null) return null;
            a.MarkChanged();
            return a._array;
        }

        // Serialized once, when the patch is finalized — not on every write.
        private void MarkChanged()
        {
            if (_parentNode != null && _serializer != null)
                PatchNode.FieldNode(ref _node, _parentNode, _fieldId).MarkTerminalDeferred(() => _serializer.Pack(_array).ToArray());
        }

        // Kept: after the field is assigned another array, this one's writes stay off the new node.
        private PatchNode? _node;

        // === Indexed access (set auto-marks dirty) ===

        public T this[int index]
        {
            get => _array[index];
            set { _array[index] = value; MarkChanged(); }
        }

        // === Read-only operations ===

        public int Count => _array.Length;
        public bool IsReadOnly => true; // IList<T> contract: can't add/remove

        public bool Contains(T item) => Array.IndexOf(_array, item) >= 0;
        public int IndexOf(T item) => Array.IndexOf(_array, item);
        public void CopyTo(T[] array, int arrayIndex) => _array.CopyTo(array, arrayIndex);

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < _array.Length; i++)
                yield return _array[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        // === Unsupported operations (arrays are fixed-size) ===

        public void Add(T item) => throw new NotSupportedException("Arrays are fixed-size.");
        public void Insert(int index, T item) => throw new NotSupportedException("Arrays are fixed-size.");
        public bool Remove(T item) => throw new NotSupportedException("Arrays are fixed-size.");
        public void RemoveAt(int index) => throw new NotSupportedException("Arrays are fixed-size.");
        public void Clear() => throw new NotSupportedException("Arrays are fixed-size.");
    }
}
