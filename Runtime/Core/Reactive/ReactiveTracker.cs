using System;
using System.Collections.Generic;
using System.Threading;
using SharedMeta.Core.Logging;

namespace SharedMeta.Core.Reactive
{
    /// <summary>
    /// Push-based change tracker for [Tracked] state fields.
    /// Set via AsyncLocal on client before method execution, null on server (zero overhead).
    /// Changes are recorded as a tree of <see cref="ChangeNode"/> structs in a pooled list.
    /// After method completes, <see cref="FlushAndNotify"/> walks the tree and dispatches
    /// to type-level subscribers.
    /// </summary>
    public class ChangeTracker
    {
        private static readonly AsyncLocal<ChangeTracker?> _current = new();

        /// <summary>
        /// Current tracker for this async context. Null on server.
        /// Generated property setters use null-conditional: ChangeTracker.Current?.RecordFieldChange(...)
        /// </summary>
        public static ChangeTracker? Current
        {
            get => _current.Value;
            set => _current.Value = value;
        }

        private static readonly Stack<ChangeTracker> _trackerPool = new();
        private static readonly object _poolLock = new();

        private List<ChangeNode> _nodes = null!;
        private readonly List<int> _rootIndices = new();
        // The tracker this one replaced as Current (a replay inside a tracked call); restored on
        // flush / discard so the outer call keeps recording.
        private ChangeTracker? _previous;

        // Subscriber registry: rootTypeId -> Action<ChangeTreeArgs>. UI code subscribes on the
        // main thread while a drain may flush on another, so access is locked; the delegate is
        // read under the lock and invoked outside it.
        private static readonly Dictionary<int, Action<ChangeTreeArgs>> _subscribers = new();
        private static readonly object _subscribersLock = new();

        /// <summary>
        /// Register a type-level subscriber for changes to a specific root type.
        /// </summary>
        public static void Subscribe(int rootTypeId, Action<ChangeTreeArgs> handler)
        {
            lock (_subscribersLock)
            {
                if (_subscribers.TryGetValue(rootTypeId, out var existing))
                    _subscribers[rootTypeId] = existing + handler;
                else
                    _subscribers[rootTypeId] = handler;
            }
        }

        /// <summary>
        /// Unregister a type-level subscriber.
        /// </summary>
        public static void Unsubscribe(int rootTypeId, Action<ChangeTreeArgs> handler)
        {
            lock (_subscribersLock)
            {
                if (_subscribers.TryGetValue(rootTypeId, out var existing))
                {
                    var updated = (Action<ChangeTreeArgs>?)Delegate.Remove(existing, handler);
                    if (updated == null)
                        _subscribers.Remove(rootTypeId);
                    else
                        _subscribers[rootTypeId] = updated;
                }
            }
        }

        /// <summary>
        /// Rent a tracker from the pool (or create new). Sets it as Current.
        /// </summary>
        public static ChangeTracker Activate()
        {
            ChangeTracker tracker;
            lock (_poolLock)
            {
                tracker = _trackerPool.Count > 0 ? _trackerPool.Pop() : new ChangeTracker();
            }
            tracker._nodes = ListPool<ChangeNode>.Rent();
            tracker._rootIndices.Clear();
            tracker._previous = Current;
            Current = tracker;
            return tracker;
        }

        /// <summary>
        /// Create a root node for a tracked entity instance.
        /// Returns the node index for use as parentNodeIndex in wrapper views.
        /// </summary>
        public int RecordRoot(object root, int rootTypeId)
        {
            var index = _nodes.Count;
            _nodes.Add(new ChangeNode
            {
                Field = -1,
                CollectionIndex = -1,
                FirstChildIndex = -1,
                LastChildIndex = -1,
                NextSiblingIndex = -1,
                ChildCount = 0,
                Root = root,
                RootTypeId = rootTypeId
            });
            _rootIndices.Add(index);
            return index;
        }

        /// <summary>
        /// Add a branch node (nested object or collection traversal).
        /// Returns the new node index for use as parentNodeIndex in child wrapper views.
        /// </summary>
        public int RecordBranch(int parentNodeIndex, int field, int collectionIndex = -1)
        {
            var index = _nodes.Count;
            _nodes.Add(new ChangeNode
            {
                Field = field,
                CollectionIndex = collectionIndex,
                FirstChildIndex = -1,
                LastChildIndex = -1,
                NextSiblingIndex = -1,
                ChildCount = 0
            });
            AddChild(parentNodeIndex, index);
            return index;
        }

        /// <summary>
        /// Record a field change from a generated property setter.
        /// Lazily creates a root node for the state instance if needed.
        /// </summary>
        public void RecordFieldChange(object stateInstance, int typeId, int field, ChangeValue oldValue, ChangeValue newValue)
        {
            // Find or create root for this state instance
            int rootIndex = -1;
            for (int i = 0; i < _rootIndices.Count; i++)
            {
                if (ReferenceEquals(_nodes[_rootIndices[i]].Root, stateInstance))
                {
                    rootIndex = _rootIndices[i];
                    break;
                }
            }
            if (rootIndex == -1)
                rootIndex = RecordRoot(stateInstance, typeId);

            RecordLeaf(rootIndex, field, oldValue, newValue);
        }

        /// <summary>
        /// Add a leaf node (actual field value change). A field written again under the same parent
        /// updates its existing leaf, so the leaf always reads "value before the call → value now".
        /// </summary>
        public void RecordLeaf(int parentNodeIndex, int field, ChangeValue oldValue, ChangeValue newValue)
        {
            for (int i = _nodes[parentNodeIndex].FirstChildIndex; i >= 0; i = _nodes[i].NextSiblingIndex)
            {
                var existing = _nodes[i];
                if (existing.Field != field || existing.ChildCount != 0 || existing.CollectionIndex != -1) continue;
                existing.NewValue = newValue;
                _nodes[i] = existing;
                return;
            }

            var index = _nodes.Count;
            _nodes.Add(new ChangeNode
            {
                Field = field,
                CollectionIndex = -1,
                OldValue = oldValue,
                NewValue = newValue,
                FirstChildIndex = -1,
                LastChildIndex = -1,
                NextSiblingIndex = -1,
                ChildCount = 0
            });
            AddChild(parentNodeIndex, index);
        }

        private void AddChild(int parentIndex, int childIndex)
        {
            var parent = _nodes[parentIndex];
            if (parent.ChildCount == 0)
            {
                parent.FirstChildIndex = childIndex;
            }
            else
            {
                var last = _nodes[parent.LastChildIndex];
                last.NextSiblingIndex = childIndex;
                _nodes[parent.LastChildIndex] = last;
            }
            parent.LastChildIndex = childIndex;
            parent.ChildCount++;
            _nodes[parentIndex] = parent;
        }

        /// <summary>
        /// Walk the change tree, group by root, invoke type-level subscribers, then clean up.
        /// The tracker is detached before any subscriber runs — a subscriber that mutates tracked
        /// state records into the enclosing tracker (or none), never into the list being read —
        /// and a subscriber that throws is logged without keeping the others from running.
        /// </summary>
        public void FlushAndNotify()
        {
            var nodes = _nodes;
            var roots = _rootIndices.ToArray();
            Detach();
            ReturnToPool();
            if (roots.Length > 0 && StateEvents.AreHeld) NotifyLater(nodes, roots);
            else Notify(nodes, roots);
        }

        private static void NotifyLater(List<ChangeNode> nodes, int[] roots)
            => StateEvents.Raise(null, () => Notify(nodes, roots));

        private static void Notify(List<ChangeNode> nodes, int[] roots)
        {
            try
            {
                foreach (var rootIndex in roots)
                {
                    var rootNode = nodes[rootIndex];
                    if (rootNode.ChildCount == 0) continue; // no changes recorded

                    Action<ChangeTreeArgs>? handler;
                    lock (_subscribersLock) _subscribers.TryGetValue(rootNode.RootTypeId, out handler);
                    if (handler == null) continue;

                    var args = new ChangeTreeArgs
                    {
                        Root = rootNode.Root!,
                        RootTypeId = rootNode.RootTypeId,
                        Nodes = nodes,
                        RootNodeIndex = rootIndex
                    };
                    foreach (Action<ChangeTreeArgs> subscriber in handler.GetInvocationList())
                    {
                        try { subscriber(args); }
                        catch (Exception ex)
                        {
                            MetaLog.Error($"[ChangeTracker] A change subscriber threw: {ex.Message}", ex);
                        }
                    }
                }
            }
            finally
            {
                ListPool<ChangeNode>.Return(nodes);
            }
        }

        /// <summary>
        /// Discard all recorded changes without notifying. Used on error paths.
        /// </summary>
        public void Discard()
        {
            var nodes = _nodes;
            Detach();
            ListPool<ChangeNode>.Return(nodes);
            ReturnToPool();
        }

        private void Detach()
        {
            _nodes = null!;
            _rootIndices.Clear();
            if (ReferenceEquals(Current, this)) Current = _previous;
            _previous = null;
        }

        private void ReturnToPool()
        {
            lock (_poolLock)
            {
                _trackerPool.Push(this);
            }
        }

        /// <summary>
        /// Whether any changes have been recorded.
        /// </summary>
        public bool HasChanges => _nodes != null && _nodes.Count > 0;
    }

    /// <summary>
    /// Arguments passed to type-level change subscribers.
    /// Contains reference to the change tree (pooled list of struct nodes).
    /// Valid only during the callback — do not store references.
    /// </summary>
    public struct ChangeTreeArgs
    {
        /// <summary>The root object instance that was changed.</summary>
        public object Root;

        /// <summary>Type ID of the root object.</summary>
        public int RootTypeId;

        /// <summary>Pooled flat list of nodes forming the change tree. Do not store.</summary>
        public List<ChangeNode> Nodes;

        /// <summary>Index of the root node for this instance in <see cref="Nodes"/>.</summary>
        public int RootNodeIndex;

        /// <summary>
        /// Check if a specific field was changed anywhere in the tree.
        /// </summary>
        public bool HasChange(int field) => Find(RootNodeIndex, field, leafOnly: false) >= 0;

        /// <summary>
        /// Find a leaf node by field ID. Returns null if not found. A field written several times
        /// in one call has one leaf: the value before the call and the value after the last write.
        /// </summary>
        public ChangeNode? FindLeaf(int field)
        {
            var index = Find(RootNodeIndex, field, leafOnly: true);
            return index >= 0 ? Nodes[index] : null;
        }

        private int Find(int nodeIndex, int field, bool leafOnly)
        {
            var node = Nodes[nodeIndex];
            if (node.Field == field && (!leafOnly || node.IsLeaf)) return nodeIndex;
            for (int child = node.FirstChildIndex; child >= 0; child = Nodes[child].NextSiblingIndex)
            {
                var found = Find(child, field, leafOnly);
                if (found >= 0) return found;
            }
            return -1;
        }
    }
}
