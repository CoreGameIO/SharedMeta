using System;

namespace SharedMeta.Core
{
    /// <summary>
    /// Binds a project-supplied patch adapter to a state member type the generator cannot wrap
    /// (a serialized member with a non-public setter, a ref-returning indexer, an API of its own).
    /// On the type: <c>[PatchAdapter(typeof(EnumArrayPatchAdapter&lt;,&gt;))]</c>. On the assembly, for a
    /// type the project does not own: <c>[assembly: PatchAdapter(typeof(EnumArray&lt;,&gt;), typeof(EnumArrayPatchAdapter&lt;,&gt;))]</c>.
    /// <para>
    /// The adapter derives from <see cref="Patch.PatchAdapter{T}"/>, is <c>partial</c> (the generator
    /// completes it with the constructor and conversions), and exposes the API services use, calling
    /// <c>MarkChanged()</c> on every write. An open generic adapter is closed with the member type's
    /// type arguments.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class PatchAdapterAttribute : Attribute
    {
        public Type? TargetType { get; }
        public Type AdapterType { get; }

        public PatchAdapterAttribute(Type adapterType) { AdapterType = adapterType; }

        public PatchAdapterAttribute(Type targetType, Type adapterType)
        {
            TargetType = targetType;
            AdapterType = adapterType;
        }
    }

    /// <summary>
    /// Marks a generated member that keeps code compiling but tracks coarsely: it hands a raw state
    /// object to code the generator could not follow, so the whole object is put into the patch.
    /// The SharedMeta analyzer reports each use inside patch-tracked code (SMPATCH002).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = false)]
    public sealed class PatchFallbackAttribute : Attribute
    {
        public string Reason { get; }
        public PatchFallbackAttribute(string reason) { Reason = reason; }
    }

    /// <summary>
    /// The project accepts that a state object passed to this parameter (or to any parameter of this
    /// method) travels whole in the patch. Silences SMPATCH002 at those call sites; the tracking
    /// itself is unchanged.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Method, Inherited = false)]
    public sealed class PatchWholeAttribute : Attribute
    {
    }
}
