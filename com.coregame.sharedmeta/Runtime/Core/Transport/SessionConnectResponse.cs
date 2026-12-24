using System;
using System.Collections.Generic;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// Response to session connection request.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class SessionConnectResponse
    {
        /// <summary>True if connection was successful.</summary>
        [Id(0), Key(0)] public bool Success { get; set; }

        /// <summary>Error message if connection failed.</summary>
        [Id(1), Key(1)] public string? Error { get; set; }

        /// <summary>Assigned session ID.</summary>
        [Id(2), Key(2)] public Guid SessionId { get; set; }

        /// <summary>True if this is a new session, false if resuming.</summary>
        [Id(3), Key(3)] public bool IsNewSession { get; set; }

        /// <summary>
        /// Responses missed during disconnect (for session resume).
        /// Empty for new sessions. Each response has its own SequenceNumber.
        /// </summary>
        [Id(4), Key(4)] public List<SessionResponse> MissedPackets { get; set; } = new();

        /// <summary>
        /// Current server UTC ticks for initial clock synchronization.
        /// </summary>
        [Id(6), Key(6)] public long ServerTimeTicks { get; set; }

        /// <summary>
        /// Server's current version. Populated when version checking is configured.
        /// Useful for displaying upgrade prompts on the client.
        /// </summary>
        [Id(8), Key(8)] public string? ServerVersion { get; set; }

        /// <summary>
        /// Minimum client version required by the server. Populated when the connection
        /// is rejected due to an incompatible client version.
        /// </summary>
        [Id(9), Key(9)] public string? MinClientVersion { get; set; }

        /// <summary>
        /// Maximum client version this server supports. Populated when the connection is
        /// rejected because the client is too new for this server — lets the client show
        /// "please wait for a server update" or switch to a compatible endpoint.
        /// </summary>
        [Id(10), Key(10)] public string? MaxClientVersion { get; set; }

        /// <summary>
        /// 0.22.0+: True when the server didn't find the client's
        /// <see cref="SessionConnectRequest.ClientSignatureHash"/> in its registry and
        /// needs a phase-2 follow-up. The client MUST send a
        /// <see cref="RegisterClientSignatureRequest"/> with the full signature before
        /// issuing any RPC. While this flag is set, <see cref="Annotated"/> is null and the
        /// client should treat the session as "not yet known to negotiate against."
        /// </summary>
        [Id(11), Key(11)] public bool NeedsSignatureRegistration { get; set; }

        /// <summary>
        /// 0.24.0+ Server signature hash, ALWAYS populated. Drives client cache
        /// invalidation for <see cref="ClientSignatureAnnotated"/> — the client compares
        /// to <c>cached[clientHash].ServerSignatureHash</c>; mismatch forces a phase-2
        /// re-registration even when the server already knew this clientHash.
        /// </summary>
        [Id(13), Key(13)] public ulong ServerSignatureHash { get; set; }

        /// <summary>
        /// 0.24.0+ Annotated client signature (verdict + id mapping). Populated when the
        /// server already knew this <c>ClientSignatureHash</c> AND its cached annotations
        /// are current for the reported <see cref="ServerSignatureHash"/>. Null when
        /// phase-2 is needed (<see cref="NeedsSignatureRegistration"/> true) or when the
        /// client's cache is stale (annotations will arrive in
        /// <see cref="RegisterClientSignatureResponse.Annotated"/>).
        /// </summary>
        [Id(14), Key(14)] public ClientSignatureAnnotated? Annotated { get; set; }

        /// <summary>
        /// 0.24.0+ Structured rejection reason when <see cref="Success"/> is false. Lets the
        /// client distinguish "your session is unknown, please start fresh" (recoverable —
        /// fire <c>IMetaSessionRecoveryHandler.OnSessionLostAsync</c>) from "configuration
        /// problem / hard reject". Default <see cref="SessionConnectFailureReason.None"/>
        /// when the connect succeeded.
        /// </summary>
        [Id(15), Key(15)] public SessionConnectFailureReason FailureReason { get; set; }

        /// <summary>
        /// 0.24.0+ Per-claim subscription verdicts produced by the server on Resume —
        /// answers for each <see cref="SessionConnectRequest.ClaimedSubscriptions"/> entry.
        /// <para>
        /// Replaces the older <see cref="ResubscribedEntities"/> field (server-driven
        /// resubscribe from persisted state). Subscriptions are now owned by the client:
        /// the client claims, the server verifies against entity grains and reports
        /// <c>Continued</c> (no state shipped, client keeps current view),
        /// <c>Refreshed</c> (gap detected — fresh state attached), or
        /// <c>Failed</c> (entity unreachable / permission denied — client surfaces to game).
        /// </para>
        /// <para>
        /// Null/empty when no claims were sent (StartNew connect, first-ever connect, or
        /// resume with no prior subscriptions).
        /// </para>
        /// </summary>
        [Id(16), Key(16)] public List<SubscriptionResult>? Subscriptions { get; set; }

        /// <summary>
        /// Whether deep desync analysis is on for this player for the life of this session.
        /// The client cannot work this out for itself: it knows which of its services were built
        /// with the comparison, but not what the silo decided. With this false the client skips
        /// patch tracking entirely rather than building trees nobody will compare.
        /// </summary>
        [Id(17), Key(17)] public bool DeepDesyncActive { get; set; }

        /// <summary>
        /// Account-level permissions this player holds, for the client's own gate and for hiding UI
        /// the player cannot use. Null when the host wired no entitlements store — the client then
        /// treats its set as unknown and lets the server refuse, rather than hiding everything.
        /// <para>
        /// Advisory, never the enforcement point: the server re-checks every gated call against the
        /// same store, so a client that ignores this field gains nothing.
        /// </para>
        /// </summary>
        [Id(18), Key(18)] public SharedMeta.Core.PlayerPermissions? Permissions { get; set; }

        /// <summary>
        /// The server reads <c>TraceParent</c> on call requests. The client fills that field only
        /// when this is true, so an older server is never sent bytes it does not use.
        /// </summary>
        [Id(19), Key(19)] public bool SupportsTraceContext { get; set; }

        /// <summary>
        /// The server honours <see cref="RpcCallRequest.CallCounter"/>. The client sends
        /// idempotency keys — and keeps idempotent calls across a lost session — only when true.
        /// </summary>
        [Id(20), Key(20)] public bool SupportsIdempotentCalls { get; set; }

        /// <summary>
        /// On Resume: the highest RequestId the session had applied when it built
        /// <see cref="Subscriptions"/>. Every call up to it is inside a <c>Refreshed</c> snapshot,
        /// every pending call above it is not — the client re-predicts those on the snapshot.
        /// 0 when unknown (StartNew, older server).
        /// </summary>
        [Id(21), Key(21)] public long LastDispatchedRequestId { get; set; }

        /// <summary>
        /// How old a call made offline may be to run at the time it was made. 0 = the server does not
        /// allow offline play, as every server before 0.56: a client that starts a new session then
        /// drops the calls and saved files it has from offline play.
        /// </summary>
        [Id(22), Key(22)] public long OfflineReplayWindowTicks { get; set; }

        /// <summary>
        /// The canonical shape of an authentication rejection. Both server transports answer with
        /// this, and clients synthesize it when a 401 arrives with no body (an ASP.NET
        /// authorization-middleware rejection carries none) — so the dispatcher sees one shape
        /// regardless of which layer refused the credential.
        /// </summary>
        public static SessionConnectResponse AuthenticationRequired(string error) => new()
        {
            Success = false,
            FailureReason = SessionConnectFailureReason.AuthenticationRequired,
            Error = error,
        };
    }

    /// <summary>
    /// 0.24.0+ Reason for a failed <see cref="SessionConnectResponse"/>.
    /// </summary>
    [GenerateSerializer]
    public enum SessionConnectFailureReason : byte
    {
        /// <summary>
        /// Connect succeeded; the response carries SessionId / Annotated / etc. On a failed
        /// response: the server could not complete the connect (an internal error), and the same
        /// request may succeed later.
        /// </summary>
        None = 0,
        /// <summary>
        /// <see cref="SessionConnectRequest.Mode"/> was <see cref="SessionConnectMode.Resume"/>
        /// but the server doesn't recognize <see cref="SessionConnectRequest.SessionId"/>
        /// (typical causes: the server that held the session went down, the session was ended,
        /// sessionId was forged). Client should fire its <c>IMetaSessionRecoveryHandler</c> to let
        /// the game decide the next step (by default <c>SessionRecoveryAction.Restart</c>: the game
        /// starts over in a new session).
        /// </summary>
        SessionUnknown = 1,

        /// <summary>
        /// 0.24.0+ Server matched the sessionId, but at least one entity in the client's
        /// <see cref="SessionConnectRequest.ClaimedSubscriptions"/> returned
        /// <see cref="SubscriptionStatus.Failed"/> on reclaim (access denied, schema
        /// incompatible, entity unavailable). Whole-session abort: the client cannot
        /// safely continue with partial subscriptions, so the recovery flow fires the
        /// same path as <see cref="SessionUnknown"/> — fresh session, client decides
        /// whether to re-attempt subscribes from the game side.
        /// </summary>
        SubscriptionReclaimFailed = 2,

        /// <summary>
        /// The token authenticated, but its PlayerId is unknown to the server's auth store —
        /// the account behind the token is gone (auth data wiped, environment reset, account
        /// deleted) while the token itself is still within its lifetime. Not recoverable by
        /// reconnecting: the client must discard the cached token and perform a full login,
        /// which yields a fresh PlayerId. Retrying with the same credential loops forever.
        /// </summary>
        IdentityUnknown = 3,

        /// <summary>
        /// The connection carried no usable credential where one is required — no token, an expired
        /// one, or a token the authentication middleware refused (wrong signature, wrong issuer). The
        /// classic trigger is an app resumed from the background after its access token expired:
        /// the transport re-dials with the stale token, the endpoint accepts the connection as
        /// anonymous, and the handshake lands here.
        /// <para>
        /// Recoverable, unlike <see cref="IdentityUnknown"/>: re-acquire a token (refresh keeps the
        /// same PlayerId) and re-run the handshake. Transports that read their token during the
        /// connection handshake — SignalR does — must be re-dialled for a new token to take effect.
        /// </para>
        /// </summary>
        AuthenticationRequired = 4,

        /// <summary>
        /// The server refuses this client build: its version is outside the accepted range or below
        /// the one the player last used, or it sent no signature where one is required. Retrying
        /// with the same build cannot succeed. Servers before 0.56 answer <see cref="None"/> here.
        /// </summary>
        ClientRejected = 5,
    }

    /// <summary>
    /// Info about an entity re-subscribed during session reconnect (transport DTO).
    /// <para>
    /// DEPRECATED in 0.24.0+ in favour of <see cref="SubscriptionResult"/> — server no
    /// longer drives re-subscribe from its own persisted subscription list; the client
    /// claims its known subscriptions via <see cref="SessionConnectRequest.ClaimedSubscriptions"/>
    /// and the server verifies with the entity grains. Kept on the wire for one release
    /// so older clients can still observe (server will leave it empty in new builds).
    /// </para>
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class ResubscribedEntityInfo
    {
        [Id(0), Key(0)] public string EntityId { get; set; } = "";
        [Id(1), Key(1)] public byte[] StateBytes { get; set; } = Array.Empty<byte>();
        [Id(2), Key(2)] public long EntitySequenceNumber { get; set; }
        [Id(3), Key(3)] public byte[]? OptimisticRandomBytes { get; set; }
        // Ids 4/5/7 (config version ints) and 8 (positional version list) are retired — never reuse.
        [Id(6), Key(6)] public byte[]? NamedRandomsBytes { get; set; }

        /// <summary>Resolved config versions, keyed by <see cref="SharedMeta.Core.ConfigTypeKey"/>.</summary>
        [Id(9), Key(9)] public List<ConfigVersionEntry>? ConfigVersions { get; set; }
    }

    /// <summary>
    /// 0.24.0+ Verdict on one <see cref="SubscriptionClaim"/>.
    /// </summary>
    [GenerateSerializer]
    public enum SubscriptionStatus : byte
    {
        /// <summary>Entity grain confirms the subscription and the client's
        /// <c>LastKnownEntitySequence</c> matches current — no gap, no state shipped,
        /// client keeps its local view as-is.</summary>
        Continued = 0,
        /// <summary>Entity grain confirms the subscription but there's a sequence gap, OR
        /// the grain had to re-add the subscriber from scratch. A full state snapshot is
        /// attached; the client replaces its local view.</summary>
        Refreshed = 1,
        /// <summary>Subscription could not be re-established (entity unavailable, permission
        /// denied, configuration mismatch). Client surfaces this to the game via
        /// <c>IMetaSubscriptionRecoveryHandler</c>; the game decides whether to retry,
        /// drop the entity, or fail the session.</summary>
        Failed = 2,
    }

    /// <summary>
    /// 0.24.0+ Per-claim subscription verdict returned in
    /// <see cref="SessionConnectResponse.Subscriptions"/>.
    /// <para>
    /// For <see cref="SubscriptionStatus.Refreshed"/> the state-snapshot fields are
    /// populated (<see cref="StateBytes"/>, randoms, config version). For
    /// <see cref="SubscriptionStatus.Continued"/> only <see cref="EntityId"/> /
    /// <see cref="Status"/> / <see cref="EntitySequenceNumber"/> are meaningful — state
    /// bytes are empty. For <see cref="SubscriptionStatus.Failed"/> <see cref="FailureReason"/>
    /// carries a short diagnostic; other state fields are empty.
    /// </para>
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer, Immutable]
    public partial class SubscriptionResult
    {
        [Id(0), Key(0)] public string EntityId { get; set; } = "";
        [Id(1), Key(1)] public SubscriptionStatus Status { get; set; }
        [Id(2), Key(2)] public long EntitySequenceNumber { get; set; }
        [Id(3), Key(3)] public byte[]? StateBytes { get; set; }
        [Id(4), Key(4)] public byte[]? OptimisticRandomBytes { get; set; }
        [Id(5), Key(5)] public byte[]? NamedRandomsBytes { get; set; }
        // Ids 6/7/8 (config version ints) and 10 (positional version list) are retired — never reuse.
        [Id(9), Key(9)] public string? FailureReason { get; set; }

        /// <summary>Resolved config versions, keyed by <see cref="SharedMeta.Core.ConfigTypeKey"/>.</summary>
        [Id(13), Key(13)] public List<ConfigVersionEntry>? ConfigVersions { get; set; }

        /// <summary>
        /// Server state-type id of the verdict's entity; the client translates it through
        /// <see cref="ClientSignatureAnnotated.ServerToClientStateTypes"/>. entityId alone does
        /// not identify the connection when state types share an entityId.
        /// </summary>
        [Id(11), Key(11)] public ushort StateTypeId { get; set; }

        /// <summary>
        /// The state type by name. Set by the server grains for each other, and by the client
        /// dispatcher after translating <see cref="StateTypeId"/>. Never on the wire.
        /// </summary>
        [Id(12), IgnoreMember, MemoryPackIgnore] public string StateTypeName { get; set; } = "";

        /// <summary>
        /// Per-entity capability overlay for this client, as on a subscribe. A resumed client
        /// replaces the overlay it held, so an entity that now force-patches or rejects one of its
        /// services takes effect without a resubscribe. Null when nothing applies.
        /// </summary>
        [Id(14), Key(14)] public EntityAugmentedCapabilities? AugmentedCapabilities { get; set; }

        /// <summary>
        /// Highest idempotent <c>CallCounter</c> of this client instance the entity had applied
        /// when it built the snapshot. Pending idempotent calls at or below it are inside the
        /// snapshot. 0 when none, or the entity's mark belongs to another client instance.
        /// </summary>
        [Id(15), Key(15)] public long AppliedCallCounter { get; set; }

        /// <summary>
        /// Latest client time the server accepted from this player on this entity, from any device.
        /// Calls sent with an earlier time run at this one. 0 when none, or when the server does not
        /// allow offline play.
        /// </summary>
        [Id(16), Key(16)] public long LastClientTimeTicks { get; set; }

        /// <summary>
        /// Part of a call made to another entity that this snapshot contains. Null when none, or when
        /// the server does not report it.
        /// </summary>
        [Id(17), Key(17)] public AppliedCrossCalls? AppliedCrossCalls { get; set; }

        /// <summary>A copy that names the state type by id, as clients know it, instead of by name.</summary>
        public SubscriptionResult ForClient(ushort stateTypeId)
        {
            var copy = (SubscriptionResult)MemberwiseClone();
            copy.StateTypeId = stateTypeId;
            copy.StateTypeName = "";
            return copy;
        }
    }
}
