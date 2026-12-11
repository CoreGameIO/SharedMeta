using System;
using System.Collections.Generic;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Distinguishes how a <see cref="PatchNode"/>'s <see cref="PatchNode.FieldId"/>
    /// should be interpreted by the receiver.
    /// </summary>
    public enum PatchChildKind : byte
    {
        /// <summary>
        /// The child addresses a property of its parent state by serialization id
        /// (<c>[MemoryPackOrder]</c> / <c>[Id]</c> / <c>[Key]</c>). This is the default
        /// for all classical state field nodes.
        /// </summary>
        Field = 0,

        /// <summary>
        /// The child addresses an element of a list-typed parent collection by its
        /// **current index** (after all <see cref="PatchNode.StructuralOps"/> on the parent
        /// collection node have been applied). The sender is responsible for keeping
        /// element children's <see cref="PatchNode.FieldId"/> in sync with the post-op
        /// indices via <see cref="PatchNode.ShiftElementChildren"/>.
        /// </summary>
        ElementByIndex = 1,

        /// <summary>
        /// The child addresses an entry of a dictionary-typed parent by its key, serialized in
        /// <see cref="PatchNode.Key"/>. <see cref="PatchNode.Value"/>, when present, is the entry's
        /// new value (added or replaced); <see cref="PatchNode.Children"/> are in-place changes of
        /// the value, applied after it.
        /// </summary>
        EntryByKey = 2,

        /// <summary>The dictionary entry with key <see cref="PatchNode.Key"/> was removed.</summary>
        EntryRemoved = 3,
    }

    /// <summary>
    /// A node in the state diff tree.
    /// Terminal nodes contain the serialized value of a changed field.
    /// Non-terminal nodes represent partial changes (some sub-fields changed).
    /// Collection nodes additionally carry an ordered <see cref="StructuralOps"/> list
    /// describing structural mutations applied to the underlying list.
    /// Travels as <see cref="PatchCodec"/> bytes, never through the project's serializer.
    /// </summary>
    public partial class PatchNode
    {
        /// <summary>
        /// How this node's <see cref="FieldId"/> is interpreted. Defaults to
        /// <see cref="PatchChildKind.Field"/> for backward source compatibility with
        /// classical state-field nodes.
        /// </summary>
        public PatchChildKind Kind { get; set; }

        /// <summary>
        /// Field id from <c>[MemoryPackOrder(n)]</c> / <c>[Id(n)]</c> / <c>[Key(n)]</c> on
        /// the state property when <see cref="Kind"/> is <see cref="PatchChildKind.Field"/>;
        /// otherwise the current index of the addressed list element. Stored as <c>long</c>
        /// for forward compatibility with future kinds.
        /// Root node uses <see cref="FieldId"/> = -1.
        /// </summary>
        public long FieldId { get; set; }

        /// <summary>
        /// Serialized value. Non-null = terminal node (field was replaced entirely).
        /// </summary>
        public byte[]? Value { get; set; }

        /// <summary>
        /// Child patches. Non-null = non-terminal (only some sub-fields changed).
        /// For a list-typed collection field, children are element subtrees with
        /// <see cref="Kind"/> = <see cref="PatchChildKind.ElementByIndex"/>.
        /// </summary>
        public List<PatchNode>? Children { get; set; }

        /// <summary>
        /// Ordered list of structural mutations applied to a list-typed collection field.
        /// Only meaningful when this node represents a list-typed field (the receiver
        /// applies these via <see cref="CollectionPatchApplier"/> before processing
        /// element children). Null for all other node kinds.
        /// </summary>
        public List<PatchListOp>? StructuralOps { get; set; }

        /// <summary>
        /// Serialized dictionary key when <see cref="Kind"/> is <see cref="PatchChildKind.EntryByKey"/>
        /// or <see cref="PatchChildKind.EntryRemoved"/>; null for every other node.
        /// </summary>
        public byte[]? Key { get; set; }

        /// <summary>
        /// Runtime-only: produces <see cref="Key"/> at <see cref="Prune"/>. An entry node is created
        /// for every entry the tracked code reads; only the changed ones pay for packing the key.
        /// </summary>
        public Func<byte[]>? PendingKey { get; set; }

        /// <summary>
        /// Runtime-only: entry children of a dictionary node by key (a <c>Dictionary&lt;TKey, PatchNode&gt;</c>
        /// with the dictionary's comparer), so every wrapper of one dictionary finds the same node
        /// for a key. Dropped together with <see cref="Children"/>.
        /// </summary>
        public object? EntryIndex { get; set; }

        /// <summary>Runtime-only: parent node for upward propagation.</summary>
        public PatchNode? Parent { get; set; }

        /// <summary>Runtime-only: whether this node or any descendant has changes.</summary>
        public bool HasChanges { get; set; }

        /// <summary>
        /// Runtime-only: produces <see cref="Value"/> when the tree is finalized by
        /// <see cref="Prune"/>. Set by collection wrappers, whose every mutation would otherwise
        /// re-serialize the whole collection.
        /// </summary>
        public Func<byte[]>? PendingValue { get; set; }

        /// <summary>
        /// Runtime-only: <see cref="PendingValue"/> reads the member's value at <see cref="Prune"/>,
        /// whatever object it holds by then — so it is final, and nothing recorded later replaces it.
        /// A pending value that captured one object is not final: an assignment of a new object
        /// replaces it.
        /// </summary>
        public bool PendingIsFinal { get; set; }

        /// <summary>True if this node contains a serialized value (terminal).</summary>
        public bool IsTerminal => Value != null || PendingValue != null;

        public PatchNode() { }

        public PatchNode(long fieldId)
        {
            FieldId = fieldId;
        }

        public PatchNode(PatchChildKind kind, long fieldId)
        {
            Kind = kind;
            FieldId = fieldId;
        }

        /// <summary>
        /// Mark this node as terminal with the given serialized value.
        /// Clears children and propagates HasChanges up to the root.
        /// </summary>
        public void MarkTerminal(byte[] value)
        {
            if (PendingValue != null && PendingIsFinal)
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            Value = value;
            PendingValue = null;
            DropChildren();
            StructuralOps = null;
            HasChanges = true;
            PropagateChanges();
        }

        // Children and the entry index go together: an index entry pointing at a dropped child
        // would route later writes into a node that is no longer part of the patch. The dropped
        // children still stand for the same objects (the value was re-recorded whole), so a wrapper
        // holding one — at any depth below — looks its node up again before the next write; cut off
        // from the parent, a stale write cannot mark anything either.
        private void DropChildren()
        {
            if (Children != null)
                for (int i = 0; i < Children.Count; i++) OrphanSubtree(Children[i], detach: true);
            Children = null;
            EntryIndex = null;
        }

        private static void OrphanSubtree(PatchNode node, bool detach)
        {
            node.Orphaned = true;
            if (detach) node.Parent = null;
            if (node.Children == null) return;
            for (int i = 0; i < node.Children.Count; i++) OrphanSubtree(node.Children[i], detach);
        }

        /// <summary>
        /// The field was assigned a new value: a fresh child replaces the previous one, which leaves
        /// the tree. Wrappers of the previous value keep their node, so what they write afterwards —
        /// into an object no longer in the state — stays out of the patch instead of landing on
        /// the new value. A child whose final value is already deferred is kept: it covers this.
        /// </summary>
        public PatchNode AssignChild(long fieldId)
        {
            if (IsCoveredByPendingValue()) return CreateDetachedChild();
            if (Children != null)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i];
                    if (c.Kind != PatchChildKind.Field || c.FieldId != fieldId) continue;
                    if (c.PendingIsFinal) return c;
                    Children.RemoveAt(i);
                    // Stale writes under it reach nothing: no change marks, no covering ancestor.
                    c.Parent = null;
                    break;
                }
            }
            var child = new PatchNode(PatchChildKind.Field, fieldId) { Parent = this };
            (Children ??= new List<PatchNode>()).Add(child);
            return child;
        }

        /// <summary>
        /// The node a collection / adapter wrapper records into, bound when the wrapper is created
        /// (<see cref="BindField"/>) and kept, so that a field assigned a new value
        /// (<see cref="AssignChild"/>) does not hand the old wrapper the new value's node — even if
        /// the old wrapper wrote nothing before. Looked up again when the kept node left the tree
        /// with its value still current (<see cref="Orphaned"/>: pruned, re-recorded whole, or a
        /// stand-in for a covered field).
        /// </summary>
        public static PatchNode? BindField(PatchNode? parent, long fieldId, IMetaSerializer? serializer)
            => parent != null && serializer != null ? parent.GetOrCreateFieldChild(fieldId) : null;

        /// <inheritdoc cref="BindField"/>
        public static PatchNode FieldNode(ref PatchNode? cached, PatchNode parent, long fieldId)
        {
            if (cached == null || cached.Orphaned) cached = parent.GetOrCreateFieldChild(fieldId);
            return cached;
        }

        /// <summary>
        /// The node of member <paramref name="fieldId"/> holding <paramref name="value"/>, created on the
        /// first write. With an <paramref name="owner"/> the node is looked up only while the owner's
        /// member still holds this very object: a wrapper of a replaced value records nothing (null),
        /// and one whose node was dropped with its value still current (<see cref="Orphaned"/>: the
        /// owner re-recorded whole, pruned, covered) finds its node again. A kept node that is in the
        /// tree, or was taken out of it by an assignment, is used as is — writes into a replaced value
        /// land outside the tree. Without an owner, <paramref name="parent"/> is the node to use
        /// (wrappers bound to a parent node when created).
        /// </summary>
        public static PatchNode? ResolveField(ref PatchNode? cached, IPatchNodeOwner? owner, PatchNode? parent, long fieldId, object? value)
        {
            if (cached != null && !cached.Orphaned) return cached;
            if (owner != null)
            {
                if (!owner.Holds(fieldId, value)) return null;
                return cached = owner.ResolveNode()?.GetOrCreateFieldChild(fieldId);
            }
            return parent != null ? cached = parent.GetOrCreateFieldChild(fieldId) : null;
        }

        /// <summary>
        /// Element <paramref name="index"/> of the array this node stands for was assigned: it travels
        /// whole, read at <see cref="Prune"/> (final — writes into the new element afterwards are in it).
        /// A fresh node replaces the element's previous one, whose wrappers now write outside the tree.
        /// </summary>
        public void MarkElementSet(int index, Func<byte[]> produce)
        {
            if (IsCoveredByPendingValue())
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            if (Children != null)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i];
                    if (c.Kind != PatchChildKind.ElementByIndex || c.FieldId != index) continue;
                    Children.RemoveAt(i);
                    c.Detached = true;
                    c.Parent = null;
                    break;
                }
            }
            var child = new PatchNode(PatchChildKind.ElementByIndex, index)
            {
                Parent = this,
                PendingValue = produce,
                PendingIsFinal = true,
                HasChanges = true,
            };
            (Children ??= new List<PatchNode>()).Add(child);
            child.PropagateChanges();
        }

        /// <summary>
        /// ROM overload — copies the slice into an owned byte[] before storing. Patch tree
        /// is wire-serialized and may live past the source scratch's reset; .ToArray() is the
        /// minimum needed copy here (single alloc per Tracked setter, no behavioural change
        /// vs. the previous byte[]-returning Pack path).
        /// </summary>
        public void MarkTerminal(System.ReadOnlyMemory<byte> value) => MarkTerminal(value.ToArray());

        /// <summary>
        /// Get or create a Field child with the given field id. Field children are
        /// distinguished from element children by <see cref="Kind"/>.
        /// </summary>
        public PatchNode GetOrCreateFieldChild(long fieldId)
        {
            if (IsCoveredByPendingValue()) return CreateDetachedChild();
            if (Children != null)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i];
                    if (c.Kind == PatchChildKind.Field && c.FieldId == fieldId)
                        return c;
                }
            }

            var child = new PatchNode(PatchChildKind.Field, fieldId) { Parent = this };
            Children ??= new List<PatchNode>();
            Children.Add(child);
            return child;
        }

        /// <summary>
        /// Get or create an Element-by-index child for the given list index. Element
        /// children sit alongside <see cref="StructuralOps"/> on a collection field's node.
        /// </summary>
        public PatchNode GetOrCreateElementChild(int index)
        {
            if (IsCoveredByPendingValue()) return CreateDetachedChild();
            if (Children != null)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i];
                    if (c.Kind == PatchChildKind.ElementByIndex && c.FieldId == index)
                        return c;
                }
            }

            var child = new PatchNode(PatchChildKind.ElementByIndex, index) { Parent = this };
            Children ??= new List<PatchNode>();
            Children.Add(child);
            return child;
        }

        /// <summary>
        /// Remove the element-by-index child for <paramref name="index"/> if present.
        /// Used by Set/RemoveAt/etc. on the sender side to drop in-place mutations of
        /// an element that no longer exists or is being wholesale-replaced.
        /// </summary>
        public bool RemoveElementChild(int index)
        {
            if (Children == null) return false;
            for (int i = 0; i < Children.Count; i++)
            {
                var c = Children[i];
                if (c.Kind == PatchChildKind.ElementByIndex && c.FieldId == index)
                {
                    Children.RemoveAt(i);
                    c.Parent = null;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Shift the indices of all element-by-index children whose current index is at
        /// or above <paramref name="fromIndex"/> by <paramref name="delta"/>. Called by the
        /// sender immediately before recording a structural op that reshapes the list, so
        /// the children's <see cref="FieldId"/> stays canonical for the post-op state.
        /// </summary>
        public void ShiftElementChildren(int fromIndex, int delta)
        {
            if (Children == null || delta == 0) return;
            for (int i = 0; i < Children.Count; i++)
            {
                var c = Children[i];
                if (c.Kind == PatchChildKind.ElementByIndex && c.FieldId >= fromIndex)
                    c.FieldId += delta;
            }
        }

        /// <summary>
        /// Append a structural op to this collection node. Allocates the list lazily and
        /// propagates HasChanges up to the root.
        /// </summary>
        public void AddStructuralOp(PatchListOp op)
        {
            if (IsCoveredByPendingValue())
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            StructuralOps ??= new List<PatchListOp>();
            StructuralOps.Add(op);
            HasChanges = true;
            PropagateChanges();
        }

        /// <summary>
        /// Drop ALL element children AND clear the structural op list. Used by Clear /
        /// FullReplace where the entire collection state is being thrown away.
        /// </summary>
        public void ClearCollectionState()
        {
            DropChildren();
            StructuralOps = null;
        }

        /// <summary>
        /// Get or create a child node with the given field ID.
        /// Sets the Parent reference on the child.
        /// </summary>
        /// <remarks>
        /// Backwards-compat alias for <see cref="GetOrCreateFieldChild"/>. Existing
        /// callers used this method when only field children existed; element children
        /// are accessed via <see cref="GetOrCreateElementChild"/>.
        /// </remarks>
        public PatchNode GetOrCreateChild(long fieldId) => GetOrCreateFieldChild(fieldId);

        /// <summary>
        /// Get or create a child node and mark it as terminal with the given value.
        /// Used for classical field-by-id mutations.
        /// </summary>
        public void MarkChildTerminal(long fieldId, byte[] value)
        {
            var child = GetOrCreateFieldChild(fieldId);
            child.MarkTerminal(value);
        }

        public void MarkChildTerminal(long fieldId, System.ReadOnlyMemory<byte> value)
            => MarkChildTerminal(fieldId, value.ToArray());

        /// <summary>
        /// Field child of a collection whose elements are handed out as patch wrappers
        /// (<c>Dictionary&lt;K, T&gt;</c>, <c>T[]</c>). It carries the whole collection, serialized
        /// at <see cref="Prune"/>, but only becomes part of the patch once something under it
        /// changes — an element wrapper reports writes through <see cref="CreateDetachedChild"/>.
        /// </summary>
        public PatchNode GetOrCreateWholeCollectionChild(long fieldId, Func<byte[]> produce)
            => GetOrCreateFieldChild(fieldId).WithWholeDeferred(produce);

        /// <summary>
        /// This node carries its whole value, serialized at <see cref="Prune"/>, once anything under
        /// it changes (see <see cref="GetOrCreateWholeCollectionChild"/>).
        /// </summary>
        public PatchNode WithWholeDeferred(Func<byte[]> produce)
        {
            if (!PendingIsFinal) PendingValue = produce;
            return this;
        }

        /// <summary>
        /// A node that propagates its changes to this one without ever being part of the tree:
        /// what is recorded under it is discarded, the change itself is what counts.
        /// </summary>
        public PatchNode CreateDetachedChild() => new PatchNode(-1) { Parent = this, Orphaned = true };

        /// <summary>
        /// Mark a child terminal whose value is serialized once, when <see cref="Prune"/>
        /// finalizes the tree — the current contents at that point. For collections mutated many
        /// times in one call.
        /// </summary>
        public void MarkChildTerminalDeferred(long fieldId, Func<byte[]> produce)
            => GetOrCreateFieldChild(fieldId).MarkTerminalDeferred(produce);

        /// <summary>This node travels whole, serialized at <see cref="Prune"/> (unless a final value is already deferred).</summary>
        public void MarkTerminalDeferred(Func<byte[]> produce)
        {
            if (!PendingIsFinal)
            {
                Value = null;
                DropChildren();
                StructuralOps = null;
                PendingValue = produce;
            }
            HasChanges = true;
            PropagateChanges();
        }

        /// <summary>
        /// Get or create a list-typed collection child and record a wholesale replacement
        /// as a <see cref="PatchListOpKind.FullReplace"/> structural op. Drops any prior
        /// element children / structural ops on that child first, since the entire
        /// collection state is being thrown away.
        ///
        /// Used by generated collection-field setters to keep the invariant
        /// "list nodes never have <see cref="Value"/>; replacement is just another op
        /// in the <see cref="StructuralOps"/> stream" — so subsequent in-place mutations
        /// (Add, indexer Set, etc.) chain after the replacement in submission order
        /// rather than being silently dropped by an early-return on <see cref="Value"/>.
        /// </summary>
        public void MarkChildFullReplace(long fieldId, byte[] packedList)
            => GetOrCreateFieldChild(fieldId).MarkFullReplace(packedList);

        /// <summary>This list-typed node was replaced wholesale: a <see cref="PatchListOpKind.FullReplace"/> op.</summary>
        public void MarkFullReplace(byte[] packedList)
        {
            if (PendingIsFinal)
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            // A new list replaces whatever a pending value captured.
            PendingValue = null;
            ClearCollectionState();
            Value = null;
            AddStructuralOp(new PatchListOp
            {
                Kind = PatchListOpKind.FullReplace,
                ElementBytes = packedList,
            });
        }

        public void MarkFullReplace(System.ReadOnlyMemory<byte> packedList) => MarkFullReplace(packedList.ToArray());

        public void MarkChildFullReplace(long fieldId, System.ReadOnlyMemory<byte> packedList)
            => MarkChildFullReplace(fieldId, packedList.ToArray());

        /// <summary>
        /// This node or an ancestor already carries its final contents as a deferred value. Anything
        /// recorded under it afterwards would be applied on top of that final value by the receiver —
        /// replayed twice, or with a stale intermediate — so it is not recorded; the change itself
        /// still marks the covering node.
        /// </summary>
        private bool IsCoveredByPendingValue()
        {
            for (var n = this; n != null; n = n.Parent)
                if (n.PendingValue != null) return true;
            return false;
        }

        /// <summary>
        /// This node travels whole: its value is produced at <see cref="Prune"/>, and nothing is
        /// recorded under it any more. For a collection handed out raw to code the tracker cannot follow.
        /// </summary>
        public void MarkSelfTerminalDeferred(Func<byte[]> produce)
        {
            Value = null;
            DropChildren();
            StructuralOps = null;
            PendingValue = produce;
            HasChanges = true;
            PropagateChanges();
        }

        /// <summary>
        /// Every serialized field of the object this node stands for travels whole, serialized at
        /// <see cref="Prune"/>. Used when the raw object is handed to code the tracker cannot follow:
        /// whatever that code writes is in the final values.
        /// </summary>
        public void MarkFieldsWholeDeferred(long[] fieldIds, Func<long, byte[]> produce)
        {
            // Already inside a value that travels whole: it carries these fields too.
            if (IsCoveredByPendingValue())
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            for (int i = 0; i < fieldIds.Length; i++)
            {
                var id = fieldIds[i];
                MarkChildTerminalDeferred(id, () => produce(id));
                var child = GetOrCreateFieldChild(id);
                child.PendingIsFinal = child.PendingValue != null;
            }
        }

        /// <summary>
        /// Runtime-only: this node is not in its parent's children although it still stands for the
        /// current value — dropped unchanged by <see cref="Prune"/>, dropped when the parent was
        /// re-recorded whole, or a stand-in under a covered parent. A wrapper holding it looks the
        /// node up again (<see cref="FieldNode"/>).
        /// </summary>
        public bool Orphaned { get; set; }

        /// <summary>
        /// Runtime-only: an entry node replaced by a newer one for the same key. Writes through
        /// wrappers still bound to it are discarded; <see cref="Prune"/> drops it.
        /// </summary>
        public bool Detached { get; set; }

        /// <summary>
        /// Entry child for <paramref name="key"/> of the dictionary this node stands for; in-place
        /// writes into the entry's value are recorded under it. It starts unchanged, so an entry that
        /// is only read is dropped by <see cref="Prune"/>.
        /// </summary>
        public PatchNode GetOrCreateEntryChild<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key, IMetaSerializer serializer)
            where TKey : notnull
        {
            if (IsCoveredByPendingValue()) return CreateDetachedChild();
            var index = EntryIndexFor(dict);
            if (index.TryGetValue(key, out var existing))
            {
                // Read before an intermediate Prune: back into the tree.
                if (existing.Orphaned)
                {
                    existing.Orphaned = false;
                    existing.Parent = this;
                    (Children ??= new List<PatchNode>()).Add(existing);
                }
                return existing;
            }
            return AddEntryChild(index, key, serializer);
        }

        /// <summary>
        /// The entry for <paramref name="key"/> was added or replaced. Its value travels whole, read
        /// from <paramref name="dict"/> at <see cref="Prune"/>, so writes into the new value made
        /// afterwards are in it and nothing is recorded under it.
        /// </summary>
        public void MarkEntrySet<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key, IMetaSerializer serializer)
            where TKey : notnull
        {
            var entry = ReplaceEntryChild(dict, key, serializer);
            if (entry == null) return;
            entry.PendingValue = () =>
            {
                if (dict.TryGetValue(key, out var value)) return serializer.Pack(value).ToArray();
                // Removed through the raw dictionary after it was set: the entry is gone.
                entry.Kind = PatchChildKind.EntryRemoved;
                return null!;
            };
            // Reads the entry at Prune, whatever was done to it since: a SetDirty / MarkTerminal on
            // the value's wrapper must not replace it with an intermediate snapshot.
            entry.PendingIsFinal = true;
        }

        /// <summary>
        /// The dictionary this node stands for was cleared: entries recorded so far are dropped and
        /// the receiver clears its copy before applying the entries recorded afterwards.
        /// </summary>
        public void MarkCollectionCleared()
        {
            if (IsCoveredByPendingValue())
            {
                HasChanges = true;
                PropagateChanges();
                return;
            }
            // A dictionary assigned earlier in the call is emptied anyway: the receiver creates one on Clear.
            Value = null;
            DropChildren();
            StructuralOps = new List<PatchListOp> { new PatchListOp { Kind = PatchListOpKind.Clear } };
            HasChanges = true;
            PropagateChanges();
        }

        /// <summary>The entry for <paramref name="key"/> was removed.</summary>
        public void MarkEntryRemoved<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key, IMetaSerializer serializer)
            where TKey : notnull
        {
            var entry = ReplaceEntryChild(dict, key, serializer);
            if (entry != null) entry.Kind = PatchChildKind.EntryRemoved;
        }

        // A fresh node for the key. Wrappers of the previous value keep their old node, now detached:
        // they write into an object that is not the entry's value any more, and Prune drops it.
        // Null when the dictionary is covered by a deferred value, which already carries the change.
        private PatchNode? ReplaceEntryChild<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key, IMetaSerializer serializer)
            where TKey : notnull
            => ReplaceEntryChild(dict.Comparer, key, serializer);

        /// <summary>
        /// <paramref name="item"/> was added to (or removed from) the hash set this node stands for: an
        /// entry with the item as its key, <see cref="PatchChildKind.EntryByKey"/> for added and
        /// <see cref="PatchChildKind.EntryRemoved"/> for removed. The last change of an item wins.
        /// </summary>
        public void MarkSetItem<T>(HashSet<T> set, T item, IMetaSerializer serializer, bool added)
        {
            var entry = ReplaceEntryChild(set.Comparer, item, serializer);
            if (entry != null && !added) entry.Kind = PatchChildKind.EntryRemoved;
        }

        // Unconstrained TKey: a hash set's item type may be nullable; a null item never reaches here
        // (PatchableHashSet sends the whole set for it), so the index never sees a null key.
#pragma warning disable CS8714
        private PatchNode? ReplaceEntryChild<TKey>(IEqualityComparer<TKey> comparer, TKey key, IMetaSerializer serializer)
        {
            if (IsCoveredByPendingValue())
            {
                HasChanges = true;
                PropagateChanges();
                return null;
            }
            var index = EntryIndexFor(comparer);
            if (index.TryGetValue(key, out var previous))
            {
                index.Remove(key);
                previous.Detached = true;
                previous.Parent = null;
            }
            var entry = AddEntryChild(index, key, serializer);
            entry.HasChanges = true;
            entry.PropagateChanges();
            return entry;
        }

        private PatchNode AddEntryChild<TKey>(Dictionary<TKey, PatchNode> index, TKey key, IMetaSerializer serializer)
        {
            var child = new PatchNode(PatchChildKind.EntryByKey, 0)
            {
                Parent = this,
                PendingKey = () => serializer.Pack(key).ToArray(),
            };
            (Children ??= new List<PatchNode>()).Add(child);
            index[key] = child;
            return child;
        }

        private Dictionary<TKey, PatchNode> EntryIndexFor<TKey, TValue>(Dictionary<TKey, TValue> dict)
            where TKey : notnull
            => EntryIndexFor(dict.Comparer);

        // Keyed with the collection's own comparer: two keys the collection treats as one share a node.
        private Dictionary<TKey, PatchNode> EntryIndexFor<TKey>(IEqualityComparer<TKey> comparer)
        {
            if (EntryIndex is Dictionary<TKey, PatchNode> index) return index;
            index = new Dictionary<TKey, PatchNode>(comparer);
            EntryIndex = index;
            return index;
        }
#pragma warning restore CS8714

        /// <summary>
        /// Walk up the Parent chain setting HasChanges = true.
        /// Stops early if a parent already has HasChanges set.
        /// </summary>
        public void PropagateChanges()
        {
            var p = Parent;
            while (p != null && !p.HasChanges)
            {
                p.HasChanges = true;
                p = p.Parent;
            }
        }

        /// <summary>
        /// Post-execution: recursively remove branches that have no changes and serialize deferred
        /// terminals (<see cref="PendingValue"/>). After pruning, only nodes with actual changes
        /// remain, each with its final value. Must run before the tree is packed.
        /// </summary>
        public void Prune()
        {
            if (PendingKey != null)
            {
                Key = PendingKey();
                PendingKey = null;
            }
            if (PendingValue != null)
            {
                Value = PendingValue();
                PendingValue = null;
            }

            if (Children == null) return;

            for (int i = Children.Count - 1; i >= 0; i--)
            {
                var child = Children[i];
                if (child.Detached)
                {
                    Children.RemoveAt(i);
                }
                else if (!child.HasChanges)
                {
                    // The whole unchanged subtree leaves; wrappers holding any node of it find theirs again.
                    OrphanSubtree(child, detach: false);
                    Children.RemoveAt(i);
                }
                else
                {
                    child.Prune();
                }
            }

            if (Children.Count == 0)
                Children = null;
            else if (Children.Count > 1)
                Children.Sort(CanonicalOrder);
        }

        /// <summary>
        /// Children in an order that depends only on what they address — not on the order the code
        /// touched them. A loop over a dictionary visits entries in its iteration order, which differs
        /// between a server dictionary with removals and a client copy rebuilt from a snapshot; deep
        /// desync compares the packed patch of both sides, so the order must not leak into it. One
        /// node per field, index and key: applying them in any order gives the same state.
        /// </summary>
        private static readonly Comparison<PatchNode> CanonicalOrder = (a, b) =>
        {
            int c = KindGroup(a.Kind).CompareTo(KindGroup(b.Kind));
            if (c != 0) return c;
            c = a.FieldId.CompareTo(b.FieldId);
            if (c != 0) return c;
            return CompareBytes(a.Key, b.Key);
        };

        // Removal and change of one key are one slot: entries of both kinds sort by key together.
        private static int KindGroup(PatchChildKind kind) => kind == PatchChildKind.EntryRemoved ? (int)PatchChildKind.EntryByKey : (int)kind;

        internal static int CompareBytes(byte[]? a, byte[]? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
                if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            return a.Length.CompareTo(b.Length);
        }
    }

    /// <summary>
    /// Serialized form of a whole dictionary / hash set that does not depend on its iteration order:
    /// entries sorted by their serialized key. Deep desync compares the packed patch of client and
    /// server, whose copies of one collection may enumerate differently; the receiver gets the same
    /// content either way. Used only where a collection travels whole.
    /// </summary>
    public static class PatchCanonical
    {
        public static byte[] Pack<TKey, TValue>(Dictionary<TKey, TValue>? dict, IMetaSerializer serializer)
            where TKey : notnull
        {
            if (dict == null || dict.Count < 2) return serializer.Pack(dict).ToArray();
            var keys = SortedKeys(dict.Keys, dict.Count, serializer);
            var sorted = new Dictionary<TKey, TValue>(dict.Count, dict.Comparer);
            foreach (var key in keys) sorted.Add(key, dict[key]);
            return serializer.Pack(sorted).ToArray();
        }

        public static byte[] Pack<T>(HashSet<T>? set, IMetaSerializer serializer)
        {
            if (set == null || set.Count < 2) return serializer.Pack(set).ToArray();
            var sorted = new HashSet<T>(set.Comparer);
            foreach (var item in SortedKeys(set, set.Count, serializer)) sorted.Add(item);
            return serializer.Pack(sorted).ToArray();
        }

        private static T[] SortedKeys<T>(IEnumerable<T> source, int count, IMetaSerializer serializer)
        {
            var keys = new T[count];
            int i = 0;
            foreach (var key in source) keys[i++] = key;
            var natural = Order<T>.Comparer;
            if (natural != null)
            {
                Array.Sort(keys, natural);
                return keys;
            }
            // Any other key type: by its serialized bytes, the same on both sides.
            var packed = new byte[count][];
            for (int k = 0; k < count; k++) packed[k] = serializer.Pack(keys[k]).ToArray();
            Array.Sort(packed, keys, ByBytes);
            return keys;
        }

        private static readonly IComparer<byte[]> ByBytes = Comparer<byte[]>.Create(PatchNode.CompareBytes);

        // A machine-independent order without serializing: ordinal for strings (never the current
        // culture), value order for primitives and enums.
        private static class Order<T>
        {
            public static readonly IComparer<T>? Comparer = Create();

            private static IComparer<T>? Create()
            {
                var type = typeof(T);
                if (type == typeof(string)) return (IComparer<T>)(object)StringComparer.Ordinal;
                if (type.IsPrimitive || type.IsEnum) return Comparer<T>.Default;
                return null;
            }
        }
    }
}
