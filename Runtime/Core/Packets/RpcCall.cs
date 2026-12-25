using System;
using MemoryPack;
using MessagePack;
using Orleans;

namespace SharedMeta.Core
{
    /// <summary>
    /// Unified RPC call structure for both requests and responses.
    /// Payload contains serialized arguments (request) or result + replay data (response).
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer, Immutable]
    public partial class RpcCall
    {
        /// <summary>
        /// Method identifier. Client→server hops carry the client's global index
        /// (translated to server's by <c>MetaConnectionHandler</c> via the per-signature
        /// clientToServer map). Server↔server (cross-entity) hops carry the server's global
        /// index directly.
        /// </summary>
        [Id(0), Key(0)] public ushort MethodId { get; set; }

        [Id(1), Key(1), MemoryPackAllowSerialize] public ReadOnlyMemory<byte> Payload { get; set; }

        [Id(2), Key(2)] public PayloadDebug? Debug { get; set; }

        /// <summary>
        /// ID of the caller making this request.
        /// Set by the transport layer (client ID, connection ID, etc.)
        /// </summary>
        [Id(3), Key(3)] public string? CallerId { get; set; }

        /// <summary>
        /// Server-side replay context for deterministic client execution.
        /// Only set for incoming broadcasts, null for outgoing calls.
        /// </summary>
        [Id(4), Key(4), MemoryPackAllowSerialize] public ReadOnlyMemory<byte> ReplayPayload { get; set; }

        /// <summary>
        /// When true, SessionManager suppresses cross-entity broadcasts for the caller
        /// (they were already applied locally in CrossOptimistic mode).
        /// </summary>
        [Id(5), Key(5)] public bool IsCrossOptimistic { get; set; }

        /// <summary>
        /// Server time (UTC ticks) captured at method start for deterministic execution.
        /// Set by client before optimistic execution, sent with request, used in MetaContext on server.
        /// Carried in broadcasts for replay on other clients.
        /// </summary>
        [Id(6), Key(6)] public long ServerTimeTicks { get; set; }

        /// <summary>
        /// Deep desync analysis is on for the calling player. Resolved once when the session
        /// connects — under PerPlayer mode from the player's server-side flag, otherwise from the
        /// silo mode itself. Not a client request: a client cannot set this against an Off silo.
        /// </summary>
        [Id(7), Key(7)] public bool DeepDesyncActive { get; set; }

        /// <summary>
        /// Caller's client app version (e.g. "1.4.3"). Populated by the transport handler on
        /// the server from the connection's stored client version. Used by the entity grain
        /// to resolve the per-caller branch of each config via <c>[MetaConfigVersion]</c> rules
        /// and bind those configs for the duration of the call,
        /// keeping client-side optimistic execution and server-side computation in sync.
        /// </summary>
        [Id(8), Key(8)] public string? CallerClientVersion { get; set; }

        /// <summary>
        /// Permissions the caller holds, stamped by the transport handler from the set it resolved
        /// when the session connected. Null for a player holding none, which is the normal case —
        /// the field then costs nothing on the wire.
        /// </summary>
        /// <remarks>
        /// Server-set, exactly like <see cref="CallerId"/> and <see cref="DeepDesyncActive"/>: the
        /// handler overwrites whatever arrived, so a forged packet cannot grant itself anything.
        /// <para>
        /// Carried on the call rather than read per gate so a cheat or admin method costs no extra
        /// grain hop. The handler's copy is refreshed by the same push that updates the client, so a
        /// change lands mid-session; if that push is lost, the session keeps its old rights until it
        /// reconnects.
        /// </para>
        /// </remarks>
        [Id(9), Key(9)] public string[]? CallerPermissions { get; set; }

        /// <summary>
        /// W3C <c>traceparent</c> of the hop that sent this call — the call id travels inside the
        /// message the call already is, instead of in Orleans <c>RequestContext</c> (which copies a
        /// dictionary per set and rides on every grain message). Server-set by the transport
        /// handler and by cross-entity dispatch; null for calls with no trace (the receiver starts one).
        /// </summary>
        [Id(10), Key(10)] public string? TraceParent { get; set; }

        /// <summary>
        /// Entities whose calls are waiting on this one, outermost first, each as
        /// <c>"{state type full name}|{entity id}"</c>. Server-set on cross-entity hops. An entity
        /// grain handles one call at a time, so calling back into any of them would wait for its
        /// own caller: the sender refuses the call instead of blocking both until the timeout.
        /// Null for calls from a client or from server code outside an entity call.
        /// </summary>
        [Id(11), Key(11)] public string[]? CallChain { get; set; }

        /// <summary>
        /// Client process that sent the call — server-set by the transport handler from the
        /// session's connect request, like <see cref="CallerId"/>. With <see cref="CallCounter"/>
        /// it keys the entity's applied-call mark for idempotent methods.
        /// </summary>
        [Id(12), Key(12)] public Guid ClientInstanceId { get; set; }

        /// <summary>Idempotency key from the client; 0 = not idempotent.</summary>
        [Id(13), Key(13)] public long CallCounter { get; set; }

        /// <summary>
        /// Set on a cross-entity hop made inside a client's idempotent call: the hop's place in that
        /// call's tree of calls (<c>1</c>, <c>1.0</c>). <see cref="ClientInstanceId"/> and
        /// <see cref="CallCounter"/> then name the client's call, and the three together let the
        /// target answer a repeat without running it. Server-set; null everywhere else.
        /// </summary>
        [Id(14), Key(14)] public string? CrossCallPath { get; set; }

        /// <summary>What server code allowed for its own call. Never set on a call of a client or of another entity.</summary>
        [Id(15), Key(15)] public ServerCallOptions Options { get; set; }
    }

    /// <summary>Options of a call made by server code (<c>GetServerApi</c>).</summary>
    [Flags]
    public enum ServerCallOptions : byte
    {
        None = 0,

        /// <summary>
        /// <see cref="RpcCall.CallerClientVersion"/> was chosen by the calling code: the entity runs the
        /// call under it, whatever its own version is, unless somebody is subscribed.
        /// </summary>
        ExplicitVersion = 1,

        /// <summary>
        /// When the method needs a newer state schema (<see cref="MinStateVersionAttribute"/>) than the
        /// entity's version reaches, the entity migrates to the server's current version, though its
        /// players have not updated.
        /// </summary>
        AllowForcedMigration = 2,
    }
}
