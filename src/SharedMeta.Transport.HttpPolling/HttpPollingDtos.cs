using System.Runtime.CompilerServices;
using SharedMeta.Transport.HttpPolling;

[assembly: TypeForwardedTo(typeof(PollResponse))]

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// Request body for the long-poll endpoint.
    /// </summary>
    public class PollRequest
    {
        /// <summary>
        /// Piggybacked acknowledgment of last processed sequence.
        /// Avoids a separate POST /ack call in the common case.
        /// </summary>
        public long LastAcknowledgedSequence { get; set; }
    }
}
