namespace SharedMeta.Core.Patch
{
    /// <summary>
    /// Interface for generated PatchWrapper classes.
    /// Provides access to the underlying PatchNode for CRC computation in deep desync detection.
    /// </summary>
    public interface IPatchWrapper
    {
        /// <summary>The underlying PatchNode tree. Null when tracking is not active.</summary>
        PatchNode? Node { get; }

        /// <summary>Whether patch tracking is currently active.</summary>
        bool IsTracking { get; }
    }

    /// <summary>
    /// The wrapper of an object that holds other tracked members — a sub-object, a collection, an
    /// adapter. Their nodes are created on their first write, not when they are read: a wrapper
    /// asks its owner for the owner's node and adds its own under it.
    /// </summary>
    public interface IPatchNodeOwner
    {
        /// <summary>The owner's node, created on demand; null when untracked or no longer in the state.</summary>
        PatchNode? ResolveNode();

        /// <summary>
        /// The owner's member <paramref name="fieldId"/> holds exactly <paramref name="value"/>. A
        /// wrapper whose object was replaced (the member assigned anew) stops recording: what it
        /// writes goes to an object that is no longer state.
        /// </summary>
        bool Holds(long fieldId, object? value);
    }
}
