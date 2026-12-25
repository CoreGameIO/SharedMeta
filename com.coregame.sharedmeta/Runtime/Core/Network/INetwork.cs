using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core.Packets;

namespace SharedMeta.Core.Network
{
    /// <summary>
    /// Network layer for RPC calls.
    /// Handles transport, packet matching, timeouts.
    /// Does NOT know about meta-logic.
    /// </summary>
    public interface INetwork
    {
        /// <summary>
        /// Unique client identifier.
        /// </summary>
        string ClientId { get; }

        /// <summary>
        /// Player ID for this client (used as CallerId for RPC calls).
        /// </summary>
        string? PlayerId { get; }

        /// <summary>
        /// Currently connected entity ID.
        /// </summary>
        string? EntityId { get; }

        /// <summary>
        /// Highest per-entity sequence number the client has applied for the network's bound
        /// entity. Claimed on Resume so the server can decide between catch-up and a full refresh.
        /// Already advanced to N by the time a response for call N resolves, so it cannot tell
        /// which state a local replay ran against.
        /// </summary>
        long LastKnownEntitySequence { get; }

        /// <summary>
        /// 0.24.0+ Annotated client signature returned by the server (verdict + id mapping).
        /// Set by <c>ClientDispatcher</c> after <c>SessionConnect</c> / phase-2
        /// <c>RegisterClientSignature</c>, or restored from <see cref="IServerAnnotationCache"/>
        /// when the cached <c>ServerSignatureHash</c> matches the server's reported one.
        /// Consumed by generated <c>*ApiClient</c> through
        /// <c>CapabilitiesGate.IsRejected(annotated, methodId)</c> /
        /// <c>CapabilitiesGate.IsForcedServerPatch(annotated, methodId)</c> — O(1) array lookup
        /// per call.
        /// </summary>
        SharedMeta.Core.Transport.ClientSignatureAnnotated? Annotated { get; set; }

        /// <summary>
        /// 0.22.0+: Per-entity capability overlay supplied by the server's
        /// <c>SubscribeResponse.AugmentedCapabilities</c>. Stored on the per-entity adapter
        /// (one INetwork per entity). Generated <c>*ApiClient</c> checks this alongside
        /// session-level <see cref="Annotated"/> at the gate — service-level rejection or
        /// force-ServerPatch can be triggered on a single entity even when the rest of the
        /// session is unrestricted (typical case: <c>[MetaConfigStructureBoundary]</c> hit
        /// for this entity's resolved config version).
        /// </summary>
        SharedMeta.Core.Transport.EntityAugmentedCapabilities? EntityCapabilities { get; set; }

        /// <summary>
        /// Approximate current server time (UTC ticks).
        /// Computed from last received server time + local elapsed delta.
        /// Used by generated code to capture time at method start.
        /// </summary>
        long ServerTimeTicks { get; }

        /// <summary>
        /// Whether the server switched deep desync analysis on for this session. Fixed for the
        /// session's lifetime — resolved at SessionConnect and never renegotiated, so a call
        /// cannot start without patch tracking and then finish believing it has a tree to compare.
        /// <para>
        /// Generated <c>*ApiClient</c> branches on this: false means the plain service runs and no
        /// patch tree is built at all, which is the whole point — a build carrying
        /// <c>[MetaServiceImpl(..., DeepDesync = true)]</c> should cost nothing while nobody is
        /// looking.
        /// </para>
        /// </summary>
        bool DeepDesyncActive { get; }

        /// <summary>
        /// Permissions the server reported for this player, or null while unknown. Generated gates
        /// on <c>[RequirePermission]</c> methods read it to refuse a call before it is sent; an
        /// unknown set passes through, because the server checks the same thing again and a client
        /// that guessed "denied" would hide a feature the host may not gate at all.
        /// </summary>
        SharedMeta.Core.PlayerPermissions? Permissions { get; }

        /// <summary>
        /// Call a method that returns a value.
        /// <para><c>methodId</c> = client's global method
        /// index from <c>GameMethodIds</c>, stamped on <c>RpcCall.MethodId</c> — the server
        /// translates it to its own server-side index via the signature mapping.</para>
        /// </summary>
        Task<CallResponse<T>> CallAsync<T>(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None);

        /// <summary>
        /// The same with a token. By default it only keeps an already cancelled call from being sent;
        /// an implementation that can stop waiting for the answer overrides it.
        /// </summary>
        Task<CallResponse<T>> CallAsync<T>(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled<CallResponse<T>>(cancellationToken) : CallAsync<T>(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags);

        /// <summary>
        /// Call a void method. See <see cref="CallAsync{T}"/> for the parameter contract.
        /// <paramref name="debug"/>: optional <see cref="PayloadDebug"/> stamped onto
        /// <c>RpcCall.Debug</c> — generated <c>*ApiClient</c> uses it to ship deep-state
        /// CRCs (<c>PreStateCrc</c>/<c>PostStateCrc</c>) for
        /// <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c> methods.
        /// </summary>
        Task<VoidCallResponse> CallVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None);

        /// <inheritdoc cref="CallAsync{T}(ushort, ReadOnlyMemory{byte}, bool, long, PayloadDebug?, RpcCallFlags, CancellationToken)"/>
        Task<VoidCallResponse> CallVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled<VoidCallResponse>(cancellationToken) : CallVoidAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags);

        /// <summary>
        /// Call a method and get raw bytes result (for serializer-specific deserialization).
        /// See <see cref="CallAsync{T}"/> for the parameter contract.
        /// </summary>
        Task<ByteCallResponse> CallBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None);

        /// <inheritdoc cref="CallAsync{T}(ushort, ReadOnlyMemory{byte}, bool, long, PayloadDebug?, RpcCallFlags, CancellationToken)"/>
        Task<ByteCallResponse> CallBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled<ByteCallResponse>(cancellationToken) : CallBytesAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags);

        /// <summary>
        /// Sends a call that already ran locally on several entities. <paramref name="crossCalls"/>:
        /// the cross-entity calls it made, kept with the pending call to predict it again when one of
        /// those entities gets a new copy.
        /// </summary>
        Task<VoidCallResponse> CallCrossOptimisticVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, IReadOnlyList<CrossEntityLocalResult> crossCalls, long serverTimeTicks, RpcCallFlags flags)
            => CallVoidAsync(methodId, args, isCrossOptimistic: true, serverTimeTicks, flags: flags);

        /// <inheritdoc cref="CallCrossOptimisticVoidAsync"/>
        Task<ByteCallResponse> CallCrossOptimisticBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, IReadOnlyList<CrossEntityLocalResult> crossCalls, long serverTimeTicks, RpcCallFlags flags)
            => CallBytesAsync(methodId, args, isCrossOptimistic: true, serverTimeTicks, flags: flags);

        /// <summary>
        /// Send a desync follow-up report (deep desync detection).
        /// Returns null if the underlying transport does not support reporting.
        /// </summary>
        Task<SharedMeta.Core.Transport.DesyncReportResponse?> SendDesyncReportAsync(SharedMeta.Core.Transport.DesyncReportRequest request);

        /// <summary>
        /// Fire a signal — a one-way RPC that produces no response on the wire and bypasses
        /// the RequestId / auto-retry / connection-health machinery. The server routes the call
        /// to the target entity's <c>HandleSignalAsync</c>, which executes read-only, skipping
        /// sequence increments, broadcasts, and persistence. Server-side errors are logged but
        /// never propagate back — callers must treat this as pure fire-and-forget.
        /// Typical use: heartbeat, telemetry ping, bridge-driven notification.
        /// Transports are expected to resolve the returned <see cref="ValueTask"/> as soon as
        /// the message is handed off to the wire; it does NOT represent server execution.
        /// Default implementation throws — transports that do not support signals must opt in.
        /// </summary>
        ValueTask SendSignalAsync(ushort methodId, ReadOnlyMemory<byte> args)
            => throw new System.NotSupportedException(
                "This transport does not support fire-and-forget signals. Use a MetaMethod without [Signal] or switch to a transport that supports signals (InProcess, SignalR, HttpPolling).");

        /// <summary>
        /// Open a replay window for the call about to be sent from this flow. Must be paired with
        /// ResumeBroadcasts() on the same flow. Once the call's reply is delivered, nothing the
        /// server sequenced after it is applied until the window closes, so the local replay of
        /// the reply happens in server order (which would otherwise cause desyncs).
        /// </summary>
        void SuppressBroadcasts();

        /// <summary>
        /// Close the replay window opened by SuppressBroadcasts() and continue delivery.
        /// </summary>
        void ResumeBroadcasts();

        /// <summary>
        /// Raised for the same broadcast as <see cref="OnBroadcast"/>, but strictly before it —
        /// and therefore before any handler has applied the broadcast to local state.
        /// </summary>
        /// <remarks>
        /// Exists so a "before" observer means the same thing in every execution mode. Ordering
        /// within <see cref="OnBroadcast"/> cannot give that: its subscribers run in subscription
        /// order, and the entity-level handler — which applies <c>StateBytes</c> and
        /// <c>PatchBytes</c> — is wired when the connection is created, ahead of any API client.
        /// A pre-hook raised from an API client would therefore see pre-change state for a
        /// replayed body but post-change state under <c>ServerPatch</c> / <c>ServerReplace</c>.
        /// </remarks>
        event Action<NetworkBroadcast>? OnBroadcastPre;

        /// <summary>
        /// Broadcasts from server (other players' actions).
        /// </summary>
        event Action<NetworkBroadcast>? OnBroadcast;

        /// <summary>
        /// Connection lost.
        /// </summary>
        event Action<string>? OnDisconnected;

        /// <summary>
        /// A method failed on the server; this carries the entity's resulting state, to install
        /// in place of the local one. Raised for the caller's own failed call (before its awaiting
        /// code sees the exception) and for other players' failed calls. Not a broadcast: no
        /// method replays and no replay event fires.
        /// </summary>
        event Action<NetworkStateResync>? OnStateResync { add { } remove { } }
    }

    /// <summary>
    /// The entity's state and random positions after a method threw on the server.
    /// </summary>
    public class NetworkStateResync
    {
        /// <summary>Client-local id of the method that failed.</summary>
        public ushort MethodId { get; set; }

        /// <summary>The server's error message.</summary>
        public string? Error { get; set; }

        public byte[] StateBytes { get; set; } = Array.Empty<byte>();
        public byte[]? OptimisticRandomBytes { get; set; }
        public byte[]? NamedRandomsBytes { get; set; }
    }

    /// <summary>
    /// Broadcast message from server.
    /// </summary>
    public class NetworkBroadcast
    {
        /// <summary>
        /// 0.24.0+ Client's local global method index (already translated from server's id
        /// via <c>ClientSignatureAnnotated.ServerToClient</c>). Generated broadcast handlers
        /// dispatch on this against <c>GameMethodIds</c> constants
        /// — a jump table on <c>ushort</c> instead of string-pair matching. <c>ushort.MaxValue</c>
        /// when the server emitted a method the client doesn't know — handler ignores.
        /// </summary>
        public ushort MethodId { get; set; }

        /// <summary>Caller who initiated this action.</summary>
        public string? CallerId { get; set; }

        /// <summary>Serialized arguments.</summary>
        public byte[] ArgsBytes { get; set; } = Array.Empty<byte>();

        /// <summary>Server-side replay context for deterministic local execution.</summary>
        public byte[] ReplayContext { get; set; } = Array.Empty<byte>();

        /// <summary>Triggered operations executed after the main call (if any).</summary>
        public List<MetaOperation>? TriggerOperations { get; set; }

        /// <summary>Server time (UTC ticks) for deterministic replay.</summary>
        public long ServerTimeTicks { get; set; }

        /// <summary>Delta of optimistic random ScrollId during this call (for desync detection).</summary>
        public long RandomScrollDelta { get; set; }

        /// <summary>Serialized state diff patch for ServerPatch mode.</summary>
        public byte[]? PatchBytes { get; set; }

        /// <summary>Full serialized state for ServerReplace mode.</summary>
        public byte[]? StateBytes { get; set; }

        /// <summary>Per-index scroll deltas for [NamedRandom] streams (positional). Null when none advanced.</summary>
        public long[]? NamedRandomScrollDeltas { get; set; }

        /// <summary>
        /// FNV-1a hash of the server's patch for the call that produced this broadcast. Present
        /// whenever the server happened to build a patch tree, which is not the same as "this
        /// observer is being analysed" — null simply means there is nothing to check against, and
        /// the replay proceeds unverified.
        /// </summary>
        public uint? DeepDesyncCrc { get; set; }

        /// <summary>
        /// The config versions the call executed under on the server, one keyed entry per config type
        /// of the entity's state. The client replays the broadcast under configs at these versions, so
        /// a subscriber on another version (or a mid-session rollout) replays what the server ran.
        /// </summary>
        public List<ConfigVersionEntry>? ExecutedConfigVersions { get; set; }
    }
}
