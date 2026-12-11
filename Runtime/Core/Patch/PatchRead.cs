namespace SharedMeta.Core.Patch
{
    /// <summary>A patch-tracking view (wrapper, tracked collection, adapter) of a raw state object.</summary>
    public interface IPatchRawView
    {
        object? RawObject { get; }
    }

    /// <summary>
    /// Used by patch-tracked copies at a call whose callee only reads the argument: the raw object
    /// goes in, nothing is marked. Takes either a view or the raw object itself — the copy does not
    /// know which one an expression is — and the caller casts back to the parameter type.
    /// </summary>
    public static class PatchRead
    {
        public static object? Raw(object? value) => value is IPatchRawView view ? view.RawObject : value;
    }
}
