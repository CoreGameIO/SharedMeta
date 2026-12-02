using System;
using System.Threading;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// The entity call the current flow is running inside, for server code that calls entities
    /// from within it — a <c>[ServerMetaService]</c> awaited by a meta method that calls an entity
    /// through a generated <c>ServerApi</c>. Entity grains handle one call at a time, so such a call
    /// back into an entity already waiting further up deadlocks until the grain call timeout. The
    /// generated <c>ServerApi</c> reads the chain here, refuses a call into an entity on it, and
    /// passes the chain on so the target's own cross-entity calls are checked against it too.
    /// </summary>
    public static class CrossEntityCallScope
    {
        private static readonly AsyncLocal<Frame?> _current = new();

        /// <summary>
        /// One entity call. A new frame per call, deactivated when it ends: work the call started
        /// without awaiting keeps a reference to it but no longer sees it as waiting.
        /// </summary>
        public sealed class Frame : IDisposable
        {
            internal Frame(string[] chain) => Chain = chain;

            /// <summary>The entities waiting on this flow, outermost first, ending with the running one.</summary>
            public string[] Chain { get; }

            internal bool Active { get; private set; } = true;

            public void Dispose() => Active = false;
        }

        /// <summary>Chain key of one entity: state type full name and entity id.</summary>
        public static string Key(string stateTypeName, string entityId) => stateTypeName + "|" + entityId;

        /// <summary>
        /// Enter an entity call: <paramref name="incoming"/> is the chain the call arrived with (null
        /// when nothing waits on it), <paramref name="selfKey"/> the running entity. Dispose at exit.
        /// </summary>
        public static Frame Enter(string[]? incoming, string selfKey)
        {
            var chain = new string[(incoming?.Length ?? 0) + 1];
            incoming?.CopyTo(chain, 0);
            chain[chain.Length - 1] = selfKey;
            var frame = new Frame(chain);
            _current.Value = frame;
            return frame;
        }

        /// <summary>
        /// The chain for a call from server code into an entity, or null outside an entity call.
        /// Throws <see cref="CrossEntityCycleException"/> when the target is on the chain — it is
        /// waiting for this flow and cannot take the call.
        /// </summary>
        public static string[]? ChainFor(string targetStateTypeName, string targetEntityId)
        {
            var frame = _current.Value;
            if (frame == null || !frame.Active) return null;

            var targetKey = Key(targetStateTypeName, targetEntityId);
            foreach (var key in frame.Chain)
                if (key == targetKey)
                    throw new CrossEntityCycleException(
                        $"Cross-entity call cycle through server code: {string.Join(" → ", frame.Chain)} → {targetKey}. " +
                        "The target is waiting for this call; restructure so the server code does not call back.",
                        Append(frame.Chain, targetKey));
            return frame.Chain;
        }

        /// <summary>
        /// Entities waiting on the current flow, outermost first, ending with the running one; null
        /// outside an entity call.
        /// </summary>
        public static string[]? CurrentChain
        {
            get
            {
                var frame = _current.Value;
                return frame is { Active: true } ? frame.Chain : null;
            }
        }

        internal static string[] Append(string[]? chain, string key)
        {
            var result = new string[(chain?.Length ?? 0) + 1];
            chain?.CopyTo(result, 0);
            result[result.Length - 1] = key;
            return result;
        }
    }
}
