using System;

namespace SharedMeta.Core.Network
{
    /// <summary>
    /// How a generated API client issued a call — what the dispatcher may do with it while it is
    /// pending. Client-side only; nothing here goes on the wire except the idempotency key it enables.
    /// </summary>
    [Flags]
    public enum RpcCallFlags
    {
        None = 0,

        /// <summary>
        /// The body already ran locally (plain Optimistic). A state snapshot installed while the call
        /// is pending erased that prediction, so the dispatcher re-runs it on the snapshot.
        /// </summary>
        Optimistic = 1,

        /// <summary>
        /// <c>[MetaMethod(Idempotent = true)]</c>: the call carries a key that survives sessions, and the
        /// entity applies it at most once.
        /// </summary>
        Idempotent = 2,
    }

    /// <summary>
    /// A generated API client's side of re-predicting a pending Optimistic call after a snapshot
    /// replaced the state its first prediction ran on.
    /// </summary>
    public interface IRepredictingApiClient
    {
        /// <summary>
        /// Runs the body of <paramref name="methodId"/> (with its local triggers) on the current state,
        /// with arguments read from the call's wire payload. Returns false when the method is not one
        /// of this client's Optimistic methods. Raises no replay events: it is the client's own call.
        /// </summary>
        /// <param name="methodId">Client method id.</param>
        /// <param name="argsBytes">Arguments in wire form.</param>
        /// <param name="serverTimeTicks">Time the call was made at.</param>
        /// <param name="crossCalls">
        /// Set for a CrossOptimistic call and for a cross-entity call made inside one. In the second
        /// case the method may be one the client cannot call directly.
        /// </param>
        bool Repredict(ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks, ICrossCallReplay? crossCalls = null);
    }
}
