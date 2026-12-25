using System.Collections;

namespace SharedMeta.Core
{
    /// <summary>
    /// Marks a loop over a dictionary or hash set whose result does not depend on the iteration
    /// order. That order differs between client and server copies of the same content, so logic run
    /// on both sides must not depend on it; the marker states that this loop does not (SMORDER002 is
    /// not reported for it, SMORDER003 checks the loop body instead).
    /// </summary>
    public static class UnorderedExtensions
    {
        /// <summary>The same collection, unchanged — a statement for the reader and the analyzer.</summary>
        public static T Unordered<T>(this T source) where T : IEnumerable => source;
    }
}
