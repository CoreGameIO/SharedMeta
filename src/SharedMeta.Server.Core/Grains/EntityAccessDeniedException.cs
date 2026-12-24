using System;
using Orleans;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Thrown when a player is denied access to an entity during subscription.
    /// Caught by SessionManagerGrain and converted to an error response.
    /// </summary>
    /// <remarks>
    /// <see cref="GenerateSerializerAttribute"/> keeps the exception type when EntityGrain and
    /// SessionManagerGrain run on different silos. Without it Orleans replaces the throw with a
    /// codec error, the <c>catch (EntityAccessDeniedException)</c> never matches, and the denial is
    /// reported as a transient failure, so an offline client keeps retrying a WAL it can never send.
    /// </remarks>
    [GenerateSerializer]
    public class EntityAccessDeniedException : Exception
    {
        public EntityAccessDeniedException(string message) : base(message) { }

        /// <summary>Used by the Orleans serializer on the receiving side.</summary>
        protected EntityAccessDeniedException() : base() { }
    }
}
