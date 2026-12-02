using System;
using System.Collections.Generic;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Runtime helper used by generated <c>{State}PatchApplier</c> classes to apply a
    /// collection-field <see cref="PatchNode"/> to a target list.
    ///
    /// Phase 2 (granular list patches) — the patch is interpreted as one of:
    /// <list type="bullet">
    ///   <item>Terminal value (<see cref="PatchNode.Value"/> non-null) → full list replace</item>
    ///   <item>Structural ops in <see cref="PatchNode.StructuralOps"/> applied in order</item>
    ///   <item>Element-by-index sub-tree mutations in <see cref="PatchNode.Children"/></item>
    /// </list>
    /// All three may be present in the same patch (typically structural ops + element
    /// mutations after a sequence of mixed operations on the sender side).
    /// </summary>
    public static class CollectionPatchApplier
    {
        /// <summary>
        /// Apply a collection patch to <paramref name="list"/>.
        /// </summary>
        /// <param name="list">The target list (will be mutated in place).</param>
        /// <param name="collectionNode">The patch node representing the collection field.</param>
        /// <param name="serializer">Serializer used to unpack element bytes.</param>
        /// <param name="unpackElement">
        /// Element unpacker — generator passes a delegate specialized to <typeparamref name="T"/>
        /// to avoid boxing and to let MemoryPack pick the right formatter.
        /// </param>
        /// <param name="unpackList">
        /// Full-list unpacker for the terminal / FullReplace path. Generator passes a delegate
        /// that calls <c>serializer.Unpack&lt;List&lt;T&gt;&gt;(...)</c>.
        /// </param>
        /// <param name="applyElementSubtree">
        /// Optional callback to recursively apply an element child's sub-tree to the
        /// element at the given index. Pass null when the element type is not sub-wrappable
        /// (scalar / no <c>[Id]</c> properties) — element children won't be present in that case.
        /// </param>
        public static void Apply<T>(
            IList<T> list,
            PatchNode collectionNode,
            IMetaSerializer serializer,
            Func<byte[], T> unpackElement,
            Func<byte[], List<T>> unpackList,
            Action<T, PatchNode>? applyElementSubtree = null)
        {
            // 1. Legacy terminal-Value path → full replace via packed List<T>.
            //    Generated wrappers no longer write Value for list fields (they record
            //    a FullReplace structural op instead, so order is preserved relative to
            //    subsequent mutations). Kept here as defense-in-depth so a mixed
            //    Value+ops node still applies correctly: Value is treated as the initial
            //    state, then structural ops chain on top in submission order.
            if (collectionNode.Value is { Length: > 0 })
            {
                ReplaceListContents(list, unpackList(collectionNode.Value));
                // Fall through — continue applying any structural ops / element children.
            }

            // 2. Apply structural ops in order. Each op was recorded by the sender at the
            //    index canonical to the post-prior-ops state, so applying them sequentially
            //    on the receiver reproduces the sender's final list shape.
            if (collectionNode.StructuralOps != null)
            {
                foreach (var op in collectionNode.StructuralOps)
                {
                    if (op.Kind == PatchListOpKind.FullReplace)
                        ReplaceListContents(list, unpackList(op.ElementBytes!));
                    else
                        ApplyOp(list, op, unpackElement);
                }
            }

            ApplyElementSubtrees(list, collectionNode, applyElementSubtree);
        }

        /// <summary>
        /// Field-level form of <see cref="Apply{T}"/> for a <c>List&lt;T&gt;</c> state field, which
        /// may be null on either side. A full replace installs a list where the receiver had none
        /// and clears the field when the sender assigned null; the in-place form could do neither,
        /// and the generated applier used to skip the whole patch for a null field — leaving the
        /// receiver at null after the sender had assigned a list.
        /// </summary>
        /// <returns>The field's new value — assign it back.</returns>
        public static List<T>? ApplyToField<T>(
            List<T>? list,
            PatchNode collectionNode,
            IMetaSerializer serializer,
            Func<byte[], T> unpackElement,
            Func<byte[], List<T>?> unpackList,
            Action<T, PatchNode>? applyElementSubtree = null)
        {
            if (collectionNode.Value is { Length: > 0 })
                list = Replace(list, unpackList(collectionNode.Value));

            if (collectionNode.StructuralOps != null)
            {
                foreach (var op in collectionNode.StructuralOps)
                {
                    if (op.Kind == PatchListOpKind.FullReplace)
                    {
                        list = Replace(list, unpackList(op.ElementBytes!));
                        continue;
                    }
                    // Element ops can only follow a list the sender had; a null here means the
                    // receiver lost track of it, and an empty list is the shape those ops built on.
                    list ??= new List<T>();
                    ApplyOp(list, op, unpackElement);
                }
            }

            if (list != null)
                ApplyElementSubtrees(list, collectionNode, applyElementSubtree);
            return list;
        }

        /// <summary>
        /// Apply a dictionary-field patch: the whole dictionary (<see cref="PatchNode.Value"/>) first,
        /// then a clear (<see cref="PatchListOpKind.Clear"/> in <see cref="PatchNode.StructuralOps"/>),
        /// then entry children — removal, a new value, in-place changes of the value. The result has
        /// the sender's entries; its iteration order may differ.
        /// </summary>
        /// <returns>The field's new value — assign it back.</returns>
        public static Dictionary<TKey, TValue>? ApplyDictionaryToField<TKey, TValue>(
            Dictionary<TKey, TValue>? dict,
            PatchNode dictNode,
            IMetaSerializer serializer,
            Action<TValue, PatchNode>? applyEntrySubtree = null)
            where TKey : notnull
        {
            if (dictNode.Value != null)
                dict = serializer.Unpack<Dictionary<TKey, TValue>?>(dictNode.Value);

            if (dictNode.StructuralOps != null)
            {
                foreach (var op in dictNode.StructuralOps)
                {
                    if (op.Kind != PatchListOpKind.Clear) continue;
                    // The sender cleared a dictionary it had; a receiver that lost track starts from empty.
                    if (dict == null) dict = new Dictionary<TKey, TValue>();
                    else dict.Clear();
                }
            }

            // Entries change a dictionary the sender had; without one here there is nothing to change.
            if (dict == null || dictNode.Children == null) return dict;

            foreach (var entry in dictNode.Children)
            {
                if (entry.Key == null) continue;
                if (entry.Kind == PatchChildKind.EntryRemoved)
                {
                    dict.Remove(serializer.Unpack<TKey>(entry.Key));
                    continue;
                }
                if (entry.Kind != PatchChildKind.EntryByKey) continue;

                var key = serializer.Unpack<TKey>(entry.Key);
                if (entry.Value != null)
                    dict[key] = serializer.Unpack<TValue>(entry.Value);
                if (entry.Children != null && applyEntrySubtree != null
                    && dict.TryGetValue(key, out var value) && value != null)
                    applyEntrySubtree(value, entry);
            }
            return dict;
        }

        /// <summary>
        /// Apply an array-field patch: the whole array (<see cref="PatchNode.Value"/>) first, then element
        /// children by index — a new element (its <see cref="PatchNode.Value"/>), changes inside it.
        /// </summary>
        /// <returns>The field's new value — assign it back.</returns>
        public static T[]? ApplyArrayToField<T>(
            T[]? array,
            PatchNode arrayNode,
            IMetaSerializer serializer,
            Action<T, PatchNode>? applyElementSubtree = null)
        {
            if (arrayNode.Value != null)
                array = serializer.Unpack<T[]?>(arrayNode.Value);
            if (array == null || arrayNode.Children == null) return array;

            foreach (var element in arrayNode.Children)
            {
                if (element.Kind != PatchChildKind.ElementByIndex) continue;
                var index = element.FieldId;
                if (index < 0 || index >= array.Length) continue;
                if (element.Value != null)
                    array[index] = serializer.Unpack<T>(element.Value);
                var current = array[index];
                if (element.Children != null && applyElementSubtree != null && current != null)
                    applyElementSubtree(current, element);
            }
            return array;
        }

        /// <summary>
        /// Apply a hash-set-field patch: the whole set (<see cref="PatchNode.Value"/>) first, then a clear,
        /// then items added (<see cref="PatchChildKind.EntryByKey"/>) and removed
        /// (<see cref="PatchChildKind.EntryRemoved"/>), each item serialized in <see cref="PatchNode.Key"/>.
        /// </summary>
        /// <returns>The field's new value — assign it back.</returns>
        public static HashSet<T>? ApplyHashSetToField<T>(HashSet<T>? set, PatchNode setNode, IMetaSerializer serializer)
        {
            if (setNode.Value != null)
                set = serializer.Unpack<HashSet<T>?>(setNode.Value);

            if (setNode.StructuralOps != null)
            {
                foreach (var op in setNode.StructuralOps)
                {
                    if (op.Kind != PatchListOpKind.Clear) continue;
                    if (set == null) set = new HashSet<T>();
                    else set.Clear();
                }
            }

            if (set == null || setNode.Children == null) return set;
            foreach (var item in setNode.Children)
            {
                if (item.Key == null) continue;
                if (item.Kind == PatchChildKind.EntryByKey) set.Add(serializer.Unpack<T>(item.Key));
                else if (item.Kind == PatchChildKind.EntryRemoved) set.Remove(serializer.Unpack<T>(item.Key));
            }
            return set;
        }

        private static void ApplyOp<T>(IList<T> list, PatchListOp op, Func<byte[], T> unpackElement)
        {
            switch (op.Kind)
            {
                case PatchListOpKind.Insert:
                    list.Insert(op.Index, unpackElement(op.ElementBytes!));
                    break;
                case PatchListOpKind.RemoveAt:
                    list.RemoveAt(op.Index);
                    break;
                case PatchListOpKind.Set:
                    list[op.Index] = unpackElement(op.ElementBytes!);
                    break;
                case PatchListOpKind.Clear:
                    list.Clear();
                    break;
            }
        }

        // Element subtree mutations. The sender already shifted these children's indices in
        // lock-step with structural ops, so the FieldId is the final post-op index.
        private static void ApplyElementSubtrees<T>(IList<T> list, PatchNode collectionNode, Action<T, PatchNode>? applyElementSubtree)
        {
            if (applyElementSubtree == null || collectionNode.Children == null) return;
            foreach (var child in collectionNode.Children)
            {
                if (child.Kind != PatchChildKind.ElementByIndex) continue;
                var idx = (int)child.FieldId;
                if (idx < 0 || idx >= list.Count) continue;
                applyElementSubtree(list[idx], child);
            }
        }

        private static List<T>? Replace<T>(List<T>? target, List<T>? source)
        {
            if (source == null) return null;
            if (target == null) return new List<T>(source);
            ReplaceListContents(target, source);
            return target;
        }

        private static void ReplaceListContents<T>(IList<T> target, List<T> source)
        {
            target.Clear();
            for (int i = 0; i < source.Count; i++) target.Add(source[i]);
        }
    }
}
