using System;

namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Base of a project-supplied patch adapter (see <see cref="PatchAdapterAttribute"/>): a view of
    /// a state member that records writes made through it. A write marks the whole member, which
    /// travels as one terminal serialized when the patch is finalized.
    /// </summary>
    public abstract class PatchAdapter<T> : IPatchRawView where T : class
    {
        private readonly PatchNode? _parentNode;
        private readonly IPatchNodeOwner? _owner;
        private readonly int _fieldId;
        private readonly IMetaSerializer? _serializer;

        protected PatchAdapter(T raw, PatchNode? parentNode, int fieldId, IMetaSerializer? serializer)
        {
            Raw = raw;
            _parentNode = parentNode;
            _fieldId = fieldId;
            _serializer = serializer;
            _node = PatchNode.BindField(parentNode, fieldId, serializer);
        }

        /// <summary>Member <paramref name="fieldId"/> of the object <paramref name="owner"/> wraps; the node is created on the first write.</summary>
        protected PatchAdapter(T raw, IPatchNodeOwner? owner, int fieldId, IMetaSerializer? serializer)
        {
            Raw = raw;
            _owner = owner;
            _fieldId = fieldId;
            _serializer = serializer;
        }

        /// <summary>The adapted object. Writes made directly on it are not tracked.</summary>
        protected T Raw { get; }

        /// <summary>The adapted object, for code outside the adapter.</summary>
        public T Inner => Raw;
        object? IPatchRawView.RawObject => Raw;

        /// <summary>True when writes reach a patch.</summary>
        public bool IsTracking => (_parentNode != null || _owner != null) && _serializer != null;

        /// <summary>Record that the member changed. Serialized once, when the patch is finalized.</summary>
        protected void MarkChanged()
        {
            if (_serializer == null) return;
            var raw = Raw;
            var serializer = _serializer;
            PatchNode.ResolveField(ref _node, _owner, _parentNode, _fieldId, raw)?.MarkTerminalDeferred(() => serializer.Pack(raw).ToArray());
        }

        // Kept: after the member is assigned another object, this adapter's writes stay off the new node.
        private PatchNode? _node;

        /// <summary>Hands out the raw object for code the adapter does not cover; the member travels whole.</summary>
        public T MarkWholeAndGetRaw()
        {
            MarkChanged();
            return Raw;
        }
    }
}
