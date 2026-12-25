using System;
using System.Collections.Generic;

namespace SharedMeta.Core
{
    /// <summary>
    /// One pending CrossOptimistic call being predicted again after newer copies of some of its
    /// entities were installed. An entity that kept its copy still has the call's effect, so the
    /// call must not run on it a second time.
    /// </summary>
    public interface ICrossCallReplay
    {
        /// <summary>Null: the outer call's own body runs. Otherwise only the cross-entity call at this position does.</summary>
        string? Path { get; }

        /// <summary>Receives the record of every call this prediction consists of.</summary>
        List<CrossEntityLocalResult> Results { get; }

        /// <summary>
        /// Asked before the cross-entity call at <paramref name="path"/> runs. True: do not run it,
        /// it returned <paramref name="resultBytes"/>; empty for a method with a result means that the
        /// answer is not known, and the caller gets the default value. False: run it.
        /// </summary>
        bool TryGetResult(string path, string entityId, string stateTypeName, ushort methodId,
            byte[] argsBytes, out ReadOnlyMemory<byte> resultBytes);
    }
}
