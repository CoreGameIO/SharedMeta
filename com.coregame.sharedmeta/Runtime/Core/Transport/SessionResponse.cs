using System.Collections.Generic;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// Unified response from server to client.
    /// Atomic unit of delivery — the client either receives the entire response or nothing.
    ///
    /// Used for BOTH:
    /// - RPC return values (SendToEntityAsync → client): contains preceding broadcasts + RPC response
    /// - Observer pushes (OnBatch → hub → client): contains broadcasts and/or deferred responses
    ///
    /// Each SessionOp in Operations is either a broadcast (RequestId == 0) or an RPC response
    /// (RequestId > 0). Client processes all operations identically.
    /// </summary>
    // VersionTolerant so adding fields in future doesn't break in-flight clients OR readers of
    // SessionResponse instances cached in SessionManagerGrainState.PendingPackets (which round-
    // trips through MemoryPack persistence). Strict mode here means any [Id(N)] addition makes
    // pre-add persisted state files un-readable.
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer, Immutable]
    public partial class SessionResponse
    {
        /// <summary>
        /// Session-level sequence number. One per response, always incrementing per player.
        /// Used for ordering and gap detection on reconnection.
        /// 0 when the response has no operations (e.g., deferred path with no preceding broadcasts).
        /// </summary>
        [Id(0), Key(0), MemoryPackOrder(0)] public long SequenceNumber { get; set; }

        /// <summary>
        /// All operations in this batch, ordered by EntityId.
        /// Each operation is a SessionOp (broadcast or RPC response).
        /// </summary>
        [Id(1), Key(1), MemoryPackOrder(1)] public List<SessionOp> Operations { get; set; } = new();

        /// <summary>
        /// Top-level error if the request failed before any operations were produced.
        /// For per-operation errors, check individual SessionOp.Error.
        /// </summary>
        [Id(2), Key(2), MemoryPackOrder(2)] public string? Error { get; set; }

        /// <summary>
        /// Current server UTC ticks at response creation/resend.
        /// Used by client for clock synchronization. Re-stamped when resending missed packets.
        /// </summary>
        [Id(3), Key(3), MemoryPackOrder(3)] public long ServerTimeTicks { get; set; }

        /// <summary>
        /// What kind of top-level error <see cref="Error"/> is. The client decides between keeping
        /// the call for a resend, failing it, and ending the session from this — never from the text.
        /// </summary>
        [Id(4), Key(4), MemoryPackOrder(4)] public SessionErrorKind ErrorKind { get; set; }

        /// <summary>True if there was a top-level error.</summary>
        [IgnoreMember, MemoryPackIgnore] public bool HasError => Error != null;

        /// <summary>
        /// Creates an error SessionResponse.
        /// </summary>
        public static SessionResponse ForError(string error, SessionErrorKind kind = SessionErrorKind.Failed)
        {
            return new SessionResponse { Error = error, ErrorKind = kind };
        }
    }

    /// <summary>Kind of a top-level <see cref="SessionResponse"/> error.</summary>
    public enum SessionErrorKind : byte
    {
        None = 0,
        /// <summary>The call failed; retrying it unchanged will fail the same way.</summary>
        Failed = 1,
        /// <summary>
        /// No session is bound to this transport connection yet (fresh reconnect, server restart).
        /// Transient: the call is resent once the client re-runs SessionConnect.
        /// </summary>
        SessionNotConnected = 2,
        /// <summary>A newer connection took over this player's session; this one is over.</summary>
        SessionSuperseded = 3,
        /// <summary>
        /// The server could not reach the session (silo moving, call timed out). The client keeps
        /// the call and resends it: a resend of a call that did run returns the cached result.
        /// </summary>
        Retryable = 4,
    }
}
