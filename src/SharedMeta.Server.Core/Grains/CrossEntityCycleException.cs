using System;
using System.Collections.Generic;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Thrown by a cross-entity call whose target is already waiting further up the same call
    /// chain (A → B → A). Entity grains run one call at a time, so the call could only complete
    /// after the call waiting for it — it is refused at once instead of blocking both entities
    /// until the grain call timeout.
    /// </summary>
    public sealed class CrossEntityCycleException : InvalidOperationException
    {
        public CrossEntityCycleException(string message) : base(message) => Cycle = Array.Empty<string>();

        public CrossEntityCycleException(string message, IReadOnlyList<string> cycle) : base(message) => Cycle = cycle;

        /// <summary>
        /// The refused path, outermost entity first, ending with the target that closes the cycle.
        /// Entries are <see cref="CrossEntityCallScope.Key"/> keys (<c>StateTypeFullName|entityId</c>).
        /// </summary>
        public IReadOnlyList<string> Cycle { get; }
    }
}
