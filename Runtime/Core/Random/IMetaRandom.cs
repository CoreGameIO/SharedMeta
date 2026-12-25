namespace SharedMeta.Core.Random
{
    /// <summary>
    /// Deterministic random number generator interface.
    /// Used by services via Context.Random (optimistic) and Context.ServerRandom (server-only).
    /// </summary>
    public interface IMetaRandom
    {
        /// <summary>
        /// Returns a non-negative random integer less than max.
        /// </summary>
        int Next(int max);

        /// <summary>
        /// Returns a random integer in [min, max).
        /// </summary>
        int Next(int min, int max);

        /// <summary>
        /// Returns a random float in [0.0, 1.0).
        /// </summary>
        float NextFloat();

        /// <summary>
        /// Number of Next/NextFloat calls made since creation or last state load.
        /// Used for desync detection between client and server.
        /// <para>
        /// Do not use the value of <c>Context.ServerRandom</c> in shared code: the server counts over
        /// the life of the entity, a replaying client from the start of the call. The other streams
        /// have the same value on both sides.
        /// </para>
        /// </summary>
        long ScrollId { get; }
    }
}
