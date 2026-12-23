using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Telemetry;

namespace SharedMeta.Server.Core.Transport
{
    /// <summary>
    /// Handler for meta operations on a single connection.
    /// Knows about Orleans grains and ISessionManager.
    /// Transport-agnostic - receives IBroadcastSender for sending broadcasts.
    /// </summary>
    public class MetaConnectionHandler : IMetaConnectionHandler
    {
        private readonly string _connectionId;
        private readonly IGrainFactory _grainFactory;
        private readonly IEntityGrainResolver _entityGrainResolver;
        private readonly IBroadcastSender _broadcastSender;
        private readonly ILogger _logger;
        private readonly MetaTransportOptions? _transportOptions;
        private readonly ClientVersionPolicy? _versionPolicy;
        private readonly IMetaSerializer? _serializer;
        private readonly SharedMeta.Core.Patch.IPatchSchemaRegistry? _schemaRegistry;
        /// <summary>
        /// Silo-local cache fronting the cluster's client-signature directory. Null when
        /// the host hasn't called <c>AddSharedMetaClientSignatureRegistry()</c> — in that
        /// mode every connection is treated as "negotiation disabled."
        /// </summary>
        private readonly Session.IClientSignatureRegistry? _signatureRegistry;
        /// <summary>
        /// Null when the host registered no identity source — the SessionConnect identity gate is
        /// then skipped, matching pre-0.37.1 behaviour.
        /// </summary>
        private readonly IPlayerIdentityValidator? _identityValidator;
        private volatile SessionObserver? _observer;
        // Orleans holds observers weakly, and the notice that ends the previous session is still to come.
        private SessionObserver? _previousObserver;
        private Timer? _observerRenewalTimer;
        private static readonly TimeSpan ObserverRenewalInterval = TimeSpan.FromSeconds(60);

        // Cached session-manager grain reference. PlayerId is fixed for the connection
        // lifetime, so resolving once at SessionConnect avoids the per-RPC
        // GrainFactory.GetGrain<T>(playerId) path — RuntimeTypeNameParser + TypeRewriter
        // run on every call, allocating ~6 MB/s of
        // String + Char[] under 25K RPS in profiling).
        private ISessionManager? _sessionManagerGrain;
        private ISessionManager SessionManagerGrainOrThrow =>
            _sessionManagerGrain ?? throw new InvalidOperationException(
                "Session manager grain not resolved. SessionConnect must succeed first.");

        // Per-connection cache of recent server patches keyed by (entityId, service, method).
        // Stores the most recent patch per (entity,service,method) — used for desync follow-up.
        private readonly LinkedList<CachedServerPatch> _patchCache = new();
        private readonly object _patchCacheLock = new();

        private class CachedServerPatch
        {
            public string EntityId { get; set; } = "";
            public string ServiceName { get; set; } = "";
            public string MethodName { get; set; } = "";
            public ReadOnlyMemory<byte> PatchBytes { get; set; }
        }

        public string PlayerId { get; private set; } = string.Empty;
        public Guid SessionId { get; private set; }

        // A call's answer and the grain's message can report the end of one session at the same time,
        // while the client opens the next one. Held to compare SessionId and change it in one step.
        private readonly object _sessionSync = new();
        public bool IsSessionConnected => PlayerId.Length > 0;
        /// <summary>
        /// Deep desync analysis for this connection's player. Resolved at SessionConnect and
        /// stamped on every RpcCall; can also be flipped mid-session through the debug API.
        /// <para>
        /// Flipping it under in-flight calls is safe because a CRC is only compared when both ends
        /// produced one for the same call — a call that already started built no patch tree on the
        /// client, so whatever this becomes, that call is not examined.
        /// </para>
        /// </summary>
        public bool DeepDesyncActive { get; private set; }
        private readonly Grains.DeepDesyncMode _deepDesyncMode;
        /// <summary>Client app version from SessionConnect. Passed to entity grain during subscribe
        /// so it can resolve the correct [MetaConfigVersion] branch for this client.</summary>
        private string? _clientVersion;

        /// <summary>Client process from SessionConnect; stamped on every RpcCall, never taken from it.</summary>
        private Guid _clientInstanceId;

        /// <summary>
        /// 0.24.0+ Session-scoped annotation. Populated from
        /// <see cref="Session.IClientSignatureRegistry"/> at SessionConnect (phase-1) or
        /// RegisterClientSignature (phase-2). Consulted on every RpcCall as a back-stop:
        /// even forged clients that bypassed their local <c>CapabilitiesGate</c> get rejected
        /// here via O(1) <c>Statuses[methodId]</c> lookup.
        /// </summary>
        private SharedMeta.Core.Transport.ClientSignatureAnnotated? _clientAnnotated;

        /// <summary>
        /// Negotiated signature hash for this connection. Captured from
        /// <c>SessionConnectRequest.ClientSignatureHash</c> on phase-1 (or zero if absent),
        /// and overwritten by <c>RegisterClientSignatureRequest.Signature.Hash</c> after
        /// phase-2 registration. Forwarded into every <c>SubscribeToEntityAsync</c> call so
        /// the target <c>EntityGrain</c> can resolve the caller's compatibility capabilities
        /// via <c>IClientSignatureRegistry</c> locally — replaces the 0.22.x push-the-list
        /// flow into <c>SessionManagerGrain._clientCapabilities</c>.
        /// </summary>
        private ulong _clientSignatureHash;

        // 0.24.0+ Reverse lookup MethodId → ServerMethodEntry for resolving (service, method,
        // version) from the wire's ushort identifier. Required since RpcCallRequest /
        // SignalCallRequest / QueryCallRequest no longer carry the strings. Null only when
        // host hasn't wired the signature in DI (legacy / pure-test setup).
        private readonly SharedMeta.Core.Transport.MetaServerSignature? _serverSignature;

        public MetaConnectionHandler(
            string connectionId,
            IGrainFactory grainFactory,
            IEntityGrainResolver entityGrainResolver,
            IBroadcastSender broadcastSender,
            ILogger logger,
            MetaTransportOptions? transportOptions = null,
            IMetaSerializer? serializer = null,
            SharedMeta.Core.Patch.IPatchSchemaRegistry? schemaRegistry = null,
            ClientVersionPolicy? versionPolicy = null,
            Session.IClientSignatureRegistry? signatureRegistry = null,
            SharedMeta.Core.Transport.MetaServerSignature? serverSignature = null,
            IPlayerIdentityValidator? identityValidator = null,
            Microsoft.Extensions.Options.IOptions<Grains.EntityGrainOptions>? entityGrainOptions = null,
            SharedMeta.Server.Permissions.IPlayerEntitlements? entitlements = null,
            SharedMetaTelemetry? telemetry = null)
        {
            _telemetry = telemetry ?? SharedMetaTelemetry.Default;
            _connectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
            _grainFactory = grainFactory ?? throw new ArgumentNullException(nameof(grainFactory));
            _entityGrainResolver = entityGrainResolver ?? throw new ArgumentNullException(nameof(entityGrainResolver));
            _broadcastSender = broadcastSender ?? throw new ArgumentNullException(nameof(broadcastSender));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _transportOptions = transportOptions;
            _serializer = serializer;
            _schemaRegistry = schemaRegistry;
            _versionPolicy = versionPolicy;
            _signatureRegistry = signatureRegistry;
            _serverSignature = serverSignature;
            _identityValidator = identityValidator;
            _deepDesyncMode = entityGrainOptions?.Value.DeepDesyncMode ?? Grains.DeepDesyncMode.PerPlayer;
            _maxOfflineReplayWindowCap = entityGrainOptions?.Value.MaxOfflineReplayWindowCap;
            _entitlements = entitlements;
        }

        private readonly TimeSpan? _maxOfflineReplayWindowCap;

        private readonly SharedMetaTelemetry _telemetry;

        // ── Session lifecycle telemetry ─────────────────────────────────────────
        // The active-session gauge moves once per handler: +1 when the first session binds,
        // -1 when the transport closes. The end reason is whatever explained the end first
        // (graceful / grain termination), so the transport close that always follows does not
        // overwrite it with transport_drop.
        private string _sessionIdText = "";
        private string _sessionPlayerId = "";
        private long _sessionStartTimestamp;
        private int _sessionGaugeHeld;
        private int _endReason = -1;
        // Set while a StartNew on this handler supersedes its own previous session: the grain's
        // Superseded notice for the old session is then about this handler's own restart.
        private bool _expectSelfSupersede;

        private void RecordEndReason(MetaSessionEndReason reason)
            => Interlocked.CompareExchange(ref _endReason, (int)reason, -1);

        /// <summary>
        /// Opens the transport hop. The client's trace is continued when policy allows; otherwise
        /// (or when it sent none / garbage) the scope starts a new one.
        /// </summary>
        private TelemetryScope StartScope(string spanName, string op, string? traceParent, string? entityId, long requestId,
            MethodTags? tags = null, string? stateType = null, bool propagate = false, string? playerId = null)
        {
            var options = _telemetry.Options;
            MetaTraceContext parent = default;
            if (options.AcceptClientTraceContext)
                MetaTraceContext.TryParse(traceParent, out parent);
            return TelemetryScope.Start(spanName, ActivityKind.Server, parent, _logger, options.LogScopes,
                op,
                playerId: playerId ?? (PlayerId.Length > 0 ? PlayerId : null),
                entityId: entityId,
                stateType: stateType ?? tags?.StateType,
                service: tags?.ServiceName,
                method: tags?.MethodName,
                sessionId: _sessionIdText.Length > 0 ? _sessionIdText : null,
                requestId: requestId,
                propagate: propagate);
        }

        private void ReportCall(MetaCallContext? c, string op, MethodTags tags, string result, string? errorKind, double durationMs)
        {
            if (c == null || !_telemetry.HasObservers) return;
            _telemetry.CallCompleted(new MetaCallInfo
            {
                CallId = c.CallId,
                Op = op,
                Service = tags.ServiceName,
                Method = tags.MethodName,
                Mode = tags.Mode,
                EntityId = c.EntityId,
                StateType = c.StateType,
                PlayerId = c.PlayerId,
                SessionId = c.SessionId,
                ClientVersion = _clientVersion,
                Result = result,
                ErrorKind = errorKind,
                DurationMs = durationMs,
            });
        }

        private static bool OwnOpFailed(SessionResponse response, long requestId)
        {
            var ops = response.Operations;
            if (ops == null) return false;
            for (int i = 0; i < ops.Count; i++)
                if (ops[i].RequestId == requestId && ops[i].HasError) return true;
            return false;
        }

        /// <summary>
        /// Analytics record for a call refused before its scope opened (session / signature /
        /// capability gates) — built only when someone observes.
        /// </summary>
        private void ReportRejected(string op, string? traceParent, string? entityId, long requestId, MethodTags tags,
            in ServerRpcTotalMeasurement measurement)
        {
            if (!_telemetry.HasObservers) return;
            MetaTraceContext trace = default;
            if (_telemetry.Options.AcceptClientTraceContext) MetaTraceContext.TryParse(traceParent, out trace);
            if (!trace.IsValid) trace = MetaTraceContext.CreateRandom();
            var context = new MetaCallContext(trace, op, PlayerId.Length > 0 ? PlayerId : null, entityId,
                tags.StateType, tags.ServiceName, tags.MethodName, _sessionIdText.Length > 0 ? _sessionIdText : null, requestId);
            ReportCall(context, op, tags, measurement.Result, measurement.ErrorKind, measurement.ElapsedMs);
        }

        private static string ErrorKindOf(SessionErrorKind kind) => kind switch
        {
            SessionErrorKind.SessionNotConnected => MetaCallErrorKinds.SessionNotConnected,
            SessionErrorKind.SessionSuperseded => MetaCallErrorKinds.SessionSuperseded,
            _ => MetaCallErrorKinds.ProviderError,
        };

        // Same store the server's own gate reads. Resolving the client's copy from the grain
        // directly would be one line shorter and would quietly ignore a host that registered its
        // own account-backed implementation — two answers to one question.
        private readonly SharedMeta.Server.Permissions.IPlayerEntitlements? _entitlements;

        /// <summary>
        /// Permissions reported to the client for this connection, or null when the host wired no
        /// entitlements store. Null reaches the client as "unknown", where its gate passes through
        /// and the server's gate decides — never as "holds nothing", which would hide UI a host
        /// without a store still means to show.
        /// </summary>
        public PlayerPermissions? Permissions { get; private set; }

        // Stamped onto every outgoing RpcCall so a gated method needs no read of its own. Resolved
        // once when the session connects and replaced by the push that also updates the client, so
        // the two never disagree about what this session may do.
        private string[]? _permissionNames;

        /// <param name="fromPush">A mid-session push: pushes can overtake each other, so one older
        /// than the held set is dropped (a late Grant after a Revoke must not restore the right). A
        /// SessionConnect read is authoritative — the connection may now belong to another player,
        /// or the record was recreated at generation 0.</param>
        private void AdoptPermissions(PlayerPermissions? permissions, bool fromPush = false)
        {
            if (fromPush && permissions != null && Permissions != null && permissions.Generation < Permissions.Generation)
                return;
            Permissions = permissions;
            _permissionNames = permissions?.Names;
        }

        /// <summary>
        /// Deep desync verdict for the freshly connected player. Only PerPlayer consults the
        /// player's grain — Off and Forced answer from the silo mode alone, so the common
        /// production configurations cost no extra grain call on login.
        /// </summary>
        private async Task<bool> ResolveDeepDesyncActiveAsync()
        {
            switch (_deepDesyncMode)
            {
                case Grains.DeepDesyncMode.Off:
                    return false;
                case Grains.DeepDesyncMode.Forced:
                    return true;
                default:
                    return await _grainFactory.GetGrain<Grains.IDesyncReportGrain>(PlayerId)
                        .IsAnalysisEnabledAsync();
            }
        }

        /// <summary>
        /// Resolve a server-side <see cref="ushort"/> MethodId to its <c>(ServiceName, Alias, Version)</c>
        /// triple via the registered <see cref="MetaServerSignature"/>. Returns <c>(null, null, 0)</c>
        /// when no signature is wired or the id is unknown — callers fall back to a methodId-only
        /// diagnostic string.
        /// </summary>
        private (string? Service, string? Method, int Version) ResolveServerMethodEntry(ushort serverMethodId)
        {
            var entry = _serverSignature?.GetMethodEntry(serverMethodId);
            if (entry == null) return (null, null, 0);
            return (entry.ServiceName, entry.Alias, entry.Version);
        }

        // State types cross the wire as ids — the client's on the way in, the server's on the way
        // out — and stay names inside the server. These are the only translation points.

        // Per-connection copy of the registry's table for the negotiated signature: the RPC path
        // resolves a state type on every call and should not pay an async hop for it.
        private string?[]? _clientStateTypeNames;
        private ulong _clientStateTypeNamesHash;

        /// <summary>Client state-type id → name this server knows; null when unresolvable.</summary>
        private ValueTask<string?> ResolveClientStateTypeAsync(ushort clientStateTypeId, ulong signatureHash)
        {
            if (signatureHash == 0 || _signatureRegistry == null) return new ValueTask<string?>((string?)null);
            var names = _clientStateTypeNames;
            if (names != null && _clientStateTypeNamesHash == signatureHash)
                return new ValueTask<string?>(clientStateTypeId < names.Length ? names[clientStateTypeId] : null);
            return ResolveClientStateTypeSlowAsync(clientStateTypeId, signatureHash);
        }

        private async ValueTask<string?> ResolveClientStateTypeSlowAsync(ushort clientStateTypeId, ulong signatureHash)
        {
            var names = await _signatureRegistry!.TryGetClientStateTypeNamesAsync(signatureHash);
            if (names == null) return null;
            _clientStateTypeNames = names;
            _clientStateTypeNamesHash = signatureHash;
            return clientStateTypeId < names.Length ? names[clientStateTypeId] : null;
        }

        /// <summary>
        /// Stamps each claim with its resolved state-type name for the session grain. An
        /// unresolvable claim keeps an empty name, which the grain answers with a Failed verdict
        /// — the same outcome as a claim for a state type the server doesn't have.
        /// </summary>
        private async Task<List<SubscriptionClaim>?> ResolveClaimsAsync(List<SubscriptionClaim>? claims, ulong signatureHash)
        {
            if (claims == null) return null;
            foreach (var claim in claims)
                claim.StateTypeName = await ResolveClientStateTypeAsync(claim.StateTypeId, signatureHash) ?? "";
            return claims;
        }

        /// <summary>Wire copies of the grain's verdicts: server state-type id in, name out.</summary>
        private List<SubscriptionResult>? ToWireVerdicts(List<SubscriptionResult>? verdicts)
        {
            if (verdicts == null) return null;
            var wire = new List<SubscriptionResult>(verdicts.Count);
            foreach (var v in verdicts)
            {
                wire.Add(new SubscriptionResult
                {
                    EntityId = v.EntityId,
                    Status = v.Status,
                    EntitySequenceNumber = v.EntitySequenceNumber,
                    StateBytes = v.StateBytes,
                    OptimisticRandomBytes = v.OptimisticRandomBytes,
                    NamedRandomsBytes = v.NamedRandomsBytes,
                    FailureReason = v.FailureReason,
                    ConfigVersions = v.ConfigVersions,
                    StateTypeId = _serverSignature?.StateTypeIdOrUnknown(v.StateTypeName)
                                  ?? ClientSignatureAnnotated.UnknownClientStateTypeId,
                    AugmentedCapabilities = v.AugmentedCapabilities,
                    AppliedCallCounter = v.AppliedCallCounter,
                    OfflineTimeWindowTicks = v.OfflineTimeWindowTicks,
                    LastClientTimeTicks = v.LastClientTimeTicks,
                    AppliedCrossCalls = v.AppliedCrossCalls,
                });
            }
            return wire;
        }

        #region IMetaConnectionHandler

        public async Task<SessionConnectResponse> SessionConnectAsync(SessionConnectRequest request)
        {
            // Bracket the whole handshake (version-gate, sig lookup, session create/resume).
            // The measurement struct records duration + result tag + active-session gauge bump
            // on Dispose; result defaults to "rejected" so an early-return path is tagged
            // correctly without an explicit MarkResult call.
            using var __t = StartScope(SharedMetaActivities.SpanSessionConnect, MetaCallOps.SessionConnect, null, null, 0,
                playerId: string.IsNullOrEmpty(request.PlayerId) ? null : request.PlayerId);
            using var __sc = SessionConnectMeasurement.Start(__t.Activity);
            SessionConnectResponse? __scResponse = null;
            try
            {
                if (string.IsNullOrEmpty(request.PlayerId))
                {
                    return new SessionConnectResponse { Success = false, Error = "PlayerId is required" };
                }

                // Identity gate. A stateless JWT keeps authenticating a PlayerId whose account no
                // longer exists (auth store wiped / account deleted) until the token expires, and
                // every downstream grain — version grain, session manager, entity — would then
                // materialise state for a player nobody can ever log in as again. Must run before
                // those, since they all persist on first touch. Only meaningful when the PlayerId
                // is claim-derived: with RequireAuthentication off it's whatever the client sent.
                if (_identityValidator != null
                    && _transportOptions?.RequireAuthentication == true
                    && _transportOptions.ValidatePlayerIdentity)
                {
                    var identityKnown = await _identityValidator.ExistsAsync(request.PlayerId);
                    if (!identityKnown)
                    {
                        _logger.LogWarning(
                            "[Handler] Authentication rejected — PlayerId {PlayerId} carries a valid token but is unknown to the auth store",
                            request.PlayerId);
                        return new SessionConnectResponse
                        {
                            Success = false,
                            FailureReason = SessionConnectFailureReason.IdentityUnknown,
                            // Wording matters: client-side auth-failure detection commonly keys off
                            // "Authentication" / "Unauthorized" in the message, and this rejection
                            // must route to a full re-login rather than a plain connect retry.
                            Error = $"Authentication rejected: player '{request.PlayerId}' is not known to this server. " +
                                    "The token outlived its account — discard the cached token and log in again.",
                        };
                    }
                }

                // 0.24.0+ Optionally reject Hash=0 (legacy / opt-out clients). Hosts that have
                // moved every supported client to a generated ClientSignature flip this on so
                // the wire packets carry MethodId without needing string-fallback resolution
                // on every cross-grain hop.
                if (_transportOptions?.RequireClientSignature == true && request.ClientSignatureHash == 0)
                {
                    return new SessionConnectResponse
                    {
                        Success = false,
                        FailureReason = SessionConnectFailureReason.ClientRejected,
                        Error = "ClientSignature is required (server rejects Hash=0). Wire the generated " +
                                "MetaClientSignature on MetaClientOptions.ClientSignature."
                    };
                }

                // Version gate — policy encapsulates TTL caching, grain refresh, and parsing.
                if (_versionPolicy != null)
                {
                    var versionResult = await _versionPolicy.ValidateAsync(request.ClientVersion);
                    _logger.LogTrace(
                        "[Handler] SessionConnect version check player={PlayerId} client={ClientVersion} server={ServerVersion} min={MinClientVersion} allowed={Allowed} error={Error}",
                        request.PlayerId,
                        request.ClientVersion ?? "<null>",
                        versionResult.ServerVersion ?? "<null>",
                        versionResult.MinClientVersion ?? "<null>",
                        versionResult.IsAllowed,
                        versionResult.Error ?? "<none>");
                    if (!versionResult.IsAllowed)
                    {
                        _logger.LogWarning("[Handler] Version rejected for {PlayerId}: {Error}",
                            request.PlayerId, versionResult.Error);
                        return new SessionConnectResponse
                        {
                            Success = false,
                            FailureReason = SessionConnectFailureReason.ClientRejected,
                            Error = versionResult.Error,
                            ServerVersion = versionResult.ServerVersion,
                            MinClientVersion = versionResult.MinClientVersion,
                            MaxClientVersion = versionResult.MaxClientVersion
                        };
                    }
                }
                else
                {
                    _logger.LogWarning(
                        "[Handler] SessionConnect: ClientVersionPolicy is null — version gate is OFF. " +
                        "Check that ConfigureMeta() / AddMetaServices() was called so the policy gets registered.");
                }

                // Per-player version gate: reject downgrade by Major or Minor.
                // Patch-only changes are allowed (patch = content update, no schema impact).
                if (!string.IsNullOrEmpty(request.ClientVersion) && !string.IsNullOrEmpty(request.PlayerId))
                {
                    var versionGrain = _grainFactory.GetGrain<IPlayerVersionGrain>(request.PlayerId);
                    var versionCheck = await versionGrain.RecordClientVersionAsync(request.ClientVersion);
                    if (!versionCheck.Accepted)
                    {
                        _logger.LogWarning(
                            "[Handler] Player version downgrade rejected: PlayerId={PlayerId} client={ClientVersion} max={MaxVersion}",
                            request.PlayerId, request.ClientVersion, versionCheck.MaxVersion);
                        return new SessionConnectResponse
                        {
                            Success = false,
                            FailureReason = SessionConnectFailureReason.ClientRejected,
                            Error = $"Your profile was last used on a newer client version " +
                                    $"({versionCheck.MaxVersion}). Please upgrade your app to continue.",
                            MinClientVersion = versionCheck.MaxVersion
                        };
                    }
                }

                PlayerId = request.PlayerId;
                _clientVersion = request.ClientVersion; // stored for per-client config resolution at subscribe time
                _clientInstanceId = request.ClientInstanceId;

                // Cache the session-manager grain reference for the lifetime of this connection.
                // Subsequent RPCs reuse it via SessionManagerGrainOrThrow without going through
                // GrainFactory.GetGrain (which reparses the grain type name on every call).
                var grain = _grainFactory.GetGrain<ISessionManager>(request.PlayerId);
                _sessionManagerGrain = grain;

                // 0.24.0+ Honor explicit SessionConnectMode. StartNew → allocate a fresh
                // SessionId (handler-side, grain doesn't synthesize ids). Resume → forward
                // the client-supplied SessionId for grain-side match; on mismatch the grain
                // returns SessionUnknown, which we propagate as wire FailureReason so the
                // client fires its IMetaSessionRecoveryHandler.
                Guid effectiveSessionId = request.Mode == SessionConnectMode.StartNew
                    ? Guid.NewGuid()
                    : request.SessionId ?? Guid.Empty;
                var previousSessionId = SessionId;
                var previousSessionText = _sessionIdText;
                var previousSessionStart = _sessionStartTimestamp;
                if (request.Mode == SessionConnectMode.StartNew && previousSessionId != Guid.Empty && previousSessionId != effectiveSessionId)
                    _expectSelfSupersede = true;

                // The grain attaches the observer inside ConnectAsync, so broadcasts can reach this
                // handler before the call returns: turn away the previous session's messages and drop
                // its queue first. A session keeps its observer (attaching the same one is idempotent).
                var observer = _observer;
                if (observer == null || observer.SessionId != effectiveSessionId)
                {
                    _previousObserver = observer;
                    _observer = observer = new SessionObserver(this, effectiveSessionId);
                    observer.Reference = _grainFactory.CreateObjectReference<ISessionObserver>(observer);
                }
                _broadcastSender.Reset();
                var result = await grain.ConnectAsync(
                    effectiveSessionId,
                    request.LastAcknowledgedSequence,
                    request.Mode,
                    request.LastCompletedRequestId,
                    await ResolveClaimsAsync(request.ClaimedSubscriptions, request.ClientSignatureHash),
                    request.ClientVersion,
                    request.ClientSignatureHash,
                    observer.Reference,
                    request.ClientInstanceId);

                if (result.Success)
                {
                    var restarted = previousSessionText.Length > 0 && result.SessionId.ToString() != previousSessionText;
                    if (restarted)
                    {
                        var recordedPrev = Volatile.Read(ref _endReason);
                        var prevReason = recordedPrev >= 0 ? (MetaSessionEndReason)recordedPrev : MetaSessionEndReason.Superseded;
                        _telemetry.SessionEnded(_sessionPlayerId.Length > 0 ? _sessionPlayerId : request.PlayerId, previousSessionText, prevReason,
                            Stopwatch.GetElapsedTime(previousSessionStart).TotalMilliseconds);
                    }

                    lock (_sessionSync) SessionId = result.SessionId;
                    _sessionIdText = result.SessionId.ToString();
                    // Kept apart from PlayerId: a failed reconnect on this connection clears
                    // PlayerId, but the session that later ends still belongs to this player.
                    _sessionPlayerId = request.PlayerId;
                    // A reason recorded so far is that of a previous session, or of this one, which goes on.
                    Volatile.Write(ref _endReason, -1);
                    if (restarted || previousSessionText.Length == 0)
                    {
                        _sessionStartTimestamp = Stopwatch.GetTimestamp();
                        _telemetry.SessionStarted(request.PlayerId, _sessionIdText, request.ClientVersion,
                            resumed: !result.IsNewSession);
                    }

                    // Start periodic observer renewal to keep subscription alive
                    _observerRenewalTimer?.Dispose();
                    _observerRenewalTimer = new Timer(
                        _ => _ = RenewObserverAsync(),
                        null,
                        ObserverRenewalInterval,
                        ObserverRenewalInterval);

                    DeepDesyncActive = await ResolveDeepDesyncActiveAsync();
                    AdoptPermissions(_entitlements == null
                        ? null
                        : await _entitlements.GetAsync(PlayerId));
                }
                else
                {
                    ReleaseSession();
                    DeepDesyncActive = false;
                    _expectSelfSupersede = false;
                }

                _logger.HandlerSessionConnect(request.PlayerId, result.Success, result.IsNewSession);

                // Compatibility negotiation: non-zero ClientSignatureHash means the client
                // opted in. Registry lookup is silo-cache-first → cluster directory on miss.
                // Unknown signature ships NeedsSignatureRegistration so the client follows up
                // with phase-2 (RegisterClientSignature). Hash == 0 = legacy / opted-out =
                // no capabilities attached (server treats client as fully compatible).
                bool needsSignatureRegistration = false;
                ClientSignatureAnnotated? annotated = null;
                var serverSignatureHash = _signatureRegistry?.ServerSignatureHash ?? 0UL;
                if (request.ClientSignatureHash != 0 && _signatureRegistry != null && result.Success)
                {
                    annotated = await _signatureRegistry.TryGetAnnotatedAsync(request.ClientSignatureHash);
                    needsSignatureRegistration = annotated == null;
                    if (annotated != null)
                    {
                        var (rej, fp) = CountStatuses(annotated.Statuses);
                        _logger.HandshakeAnnotationFromCache(request.PlayerId, request.ClientSignatureHash, serverSignatureHash, annotated.Statuses.Length, rej, fp);
                    }
                    else
                    {
                        _logger.HandshakeNeedsRegistration(request.PlayerId, request.ClientSignatureHash, serverSignatureHash);
                    }
                }
                // Stash for the per-RPC back-stop. Null annotation (negotiation disabled, or
                // pending phase-2) means the back-stop runs in pass-through mode.
                _clientAnnotated = annotated;

                // Stash the hash for forwarding through SubscribeToEntityAsync. EntityGrain
                // resolves its own capabilities from IClientSignatureRegistry — no caps blob
                // pushed into SessionManagerGrain.
                _clientSignatureHash = request.ClientSignatureHash;

                __scResponse = new SessionConnectResponse
                {
                    Success = result.Success,
                    Error = result.Error,
                    SessionId = result.SessionId,
                    IsNewSession = result.IsNewSession,
                    MissedPackets = result.MissedPackets,
                    ServerTimeTicks = result.ServerTimeTicks,
                    ServerVersion = _versionPolicy?.ServerVersion ?? _transportOptions?.ServerVersion,
                    NeedsSignatureRegistration = needsSignatureRegistration,
                    ServerSignatureHash = serverSignatureHash,
                    Annotated = annotated,
                    FailureReason = result.FailureReason,
                    DeepDesyncActive = DeepDesyncActive,
                    Permissions = Permissions,
                    Subscriptions = ToWireVerdicts(result.Subscriptions),
                    SupportsTraceContext = true,
                    // Only with an instance id: a transport that did not forward one leaves every
                    // call unkeyed, and the client must not count on resends being recognised.
                    SupportsIdempotentCalls = request.ClientInstanceId != Guid.Empty,
                    SupportsPersistentOfflineWal = true,
                    LastDispatchedRequestId = result.LastDispatchedRequestId,
                };
                return __scResponse;
            }
            catch (Exception ex)
            {
                _logger.HandlerSessionConnectError(ex);
                ReleaseSession();
                __scResponse = new SessionConnectResponse { Success = false, Error = ex.Message };
                return __scResponse;
            }
            finally
            {
                var success = __scResponse?.Success == true;
                // The gauge counts handlers with a bound session, not handshakes: a second
                // SessionConnect on the same connection must not add another +1.
                if (success && Interlocked.Exchange(ref _sessionGaugeHeld, 1) == 1)
                    __sc.MarkResult("success_rebind");
                else
                    __sc.MarkResult(success ? "success"
                        : __scResponse?.NeedsSignatureRegistration == true ? "needs_signature_registration"
                        : "rejected");
            }
        }

        public async Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(RegisterClientSignatureRequest request)
        {
            // Phase 2 belongs to the connection that received NeedsSignatureRegistration in phase 1:
            // the registry is cluster-wide, so an unauthenticated or foreign caller must not be
            // able to write into it.
            if (request?.Signature == null)
                return new RegisterClientSignatureResponse { Success = false, Error = "Signature is required." };
            if (!IsSessionConnected || SessionId == Guid.Empty || request.SessionId != SessionId)
            {
                _logger.LogWarning(
                    "[Handler] RegisterClientSignature refused — request={RequestSessionId} handler={HandlerSessionId}",
                    request.SessionId, SessionId);
                return new RegisterClientSignatureResponse { Success = false, Error = "SessionConnect must succeed on this connection first." };
            }

            if (_signatureRegistry == null)
            {
                // Host hasn't wired the registry. Fall through to default no-op capabilities so
                // a client that opted in still gets a coherent reply (and won't retry forever
                // because of an exception bubble).
                return new RegisterClientSignatureResponse
                {
                    Success = true,
                    Annotated = null,
                };
            }

            try
            {
                var annotated = await _signatureRegistry.RegisterAsync(request.Signature);
                _clientAnnotated = annotated;
                // Update the cached signature hash so subsequent SubscribeToEntityAsync calls
                // forward the freshly-registered hash to EntityGrain.
                _clientSignatureHash = request.Signature.SignatureHash;
                var (rej, fp) = CountStatuses(annotated.Statuses);
                int serverOnly = CountServerOnly(annotated.ServerToClient);
                _logger.HandshakeSignatureRegistered(PlayerId ?? "<unknown>",
                    request.Signature.SignatureHash, request.Signature.KnownMethods.Count,
                    annotated.ServerSignatureHash, rej, fp, serverOnly);
                return new RegisterClientSignatureResponse
                {
                    Success = true,
                    Annotated = annotated,
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[Handler] RegisterClientSignature failed for hash {Hash}",
                    request.Signature.SignatureHash);
                return new RegisterClientSignatureResponse
                {
                    Success = false,
                    Error = ex.Message,
                    Annotated = null,
                };
            }
        }

        public async Task<SubscribeResponse> SubscribeAsync(SubscribeRequest request)
        {
            try
            {
                if (!TryEnsureSessionConnected("Subscribe"))
                    return new SubscribeResponse { Success = false, Error = "Session not connected — please re-handshake.", IsPermanentFailure = false };

                if (string.IsNullOrEmpty(request.EntityId))
                {
                    return new SubscribeResponse { Success = false, Error = "EntityId is required", IsPermanentFailure = true };
                }

                var stateTypeName = await ResolveClientStateTypeAsync(request.StateTypeId, _clientSignatureHash);
                if (stateTypeName == null)
                {
                    return new SubscribeResponse { Success = false, Error = $"State type id {request.StateTypeId} is unknown to this server for the client's signature", IsPermanentFailure = true };
                }

                var grain = SessionManagerGrainOrThrow;
                // Subscribe has no RpcCall to carry the trace — the request context does (rare op).
                using var __t = StartScope(SharedMetaActivities.SpanServerSubscribe, MetaCallOps.Subscribe,
                    null, request.EntityId, 0, stateType: stateTypeName, propagate: true);
                var sessionId = SessionId;
                var result = await grain.SubscribeToEntityAsync(sessionId, request.EntityId, stateTypeName, _clientVersion, _clientSignatureHash, _clientInstanceId);
                if (result.SessionNotConnected) OnSessionNotFound(sessionId, result.Error!);
                __t.Activity?.SetTag(SharedMetaActivities.TagResult, result.Success ? MetaCallResults.Success : MetaCallResults.Error);

                _logger.HandlerSubscribe(PlayerId!, request.EntityId, result.Success);

                return new SubscribeResponse
                {
                    Success = result.Success,
                    Error = result.Error,
                    // ROM → byte[] on the wire boundary (SubscribeResponse.StateBytes stays
                    // byte[] for client compatibility; flipping to ROM is a separate Unity-side
                    // change). The pool-rented buffer behind `result.StateBytes` is released
                    // by the producing EntityGrain at its next HandleCallAsync entry.
                    StateBytes = result.StateBytes.IsEmpty ? Array.Empty<byte>() : result.StateBytes.ToArray(),
                    EntitySequenceNumber = result.EntitySequenceNumber,
                    OptimisticRandomBytes = result.OptimisticRandomBytes,
                    NamedRandomsBytes = result.NamedRandomsBytes,
                    ConfigVersions = result.ConfigVersions,
                    FeatureRequirement = result.FeatureRequirement,
                    AugmentedCapabilities = result.AugmentedCapabilities,
                    AppliedCallCounter = result.AppliedCallCounter,
                    LastDispatchedRequestId = result.LastDispatchedRequestId,
                    OfflineTimeWindowTicks = result.OfflineTimeWindowTicks,
                    LastClientTimeTicks = result.LastClientTimeTicks,
                    AppliedCrossCalls = result.AppliedCrossCalls,
                    IsPermanentFailure = result.IsPermanentFailure || result.FeatureRequirement != null,
                };
            }
            catch (Exception ex)
            {
                _logger.HandlerSubscribeError(ex);
                return new SubscribeResponse { Success = false, Error = ex.Message, IsPermanentFailure = false };
            }
        }

        public async Task<UnsubscribeResponse> UnsubscribeAsync(UnsubscribeRequest request)
        {
            try
            {
                if (!TryEnsureSessionConnected("Unsubscribe"))
                    return new UnsubscribeResponse { Success = false, Error = "Session not connected — please re-handshake." };

                if (!string.IsNullOrEmpty(request.EntityId))
                {
                    var stateTypeName = await ResolveClientStateTypeAsync(request.StateTypeId, _clientSignatureHash);
                    if (stateTypeName == null)
                        return new UnsubscribeResponse { Success = false, Error = $"State type id {request.StateTypeId} is unknown to this server for the client's signature" };
                    var grain = SessionManagerGrainOrThrow;
                    using var __t = StartScope(SharedMetaActivities.SpanServerUnsubscribe, MetaCallOps.Unsubscribe,
                        null, request.EntityId, 0, stateType: stateTypeName, propagate: true);
                    await grain.UnsubscribeFromEntityAsync(SessionId, request.EntityId, stateTypeName);
                }

                _logger.HandlerUnsubscribe(PlayerId!, request.EntityId);

                return new UnsubscribeResponse { Success = true };
            }
            catch (Exception ex)
            {
                _logger.HandlerUnsubscribeError(ex);
                return new UnsubscribeResponse { Success = false, Error = ex.Message };
            }
        }

        private async Task<SessionResponse> RejectRequestAsync(RpcCallRequest request, string? stateType, string error)
        {
            var sessionId = SessionId;
            var response = await SessionManagerGrainOrThrow.RejectRequestAsync(sessionId, request.RequestId,
                request.EntityId ?? "", stateType ?? "", error, request.LastAcknowledgedSequence);
            if (response.ErrorKind == SessionErrorKind.SessionNotConnected) OnSessionNotFound(sessionId, response.Error!);
            return response;
        }

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            // End-to-end server-side timing, tagged by the server-resolved method once the
            // client id is translated. Diff against RpcDuration surfaces queue / hop overhead.
            using var __m = ServerRpcTotalMeasurement.Start();
            MethodTags tags = MethodTags.UnknownMethod;
            MetaCallContext? __ctx = null;
            try
            {
                if (!TryEnsureSessionConnected("RpcCall"))
                {
                    __m.MarkRejected(MetaCallErrorKinds.SessionNotConnected);
                    return SessionResponse.ForError("Session not connected — please re-handshake.", SessionErrorKind.SessionNotConnected);
                }

                // Refusals below still pass through the session in the request's ordering turn.
                Task<SessionResponse> Refuse(string error, string? stateType = null)
                    => RejectRequestAsync(request, stateType, error);

                if (string.IsNullOrEmpty(request.EntityId))
                {
                    __m.MarkBadRequest();
                    return await Refuse("EntityId is required");
                }

                // 0.24.0+ Translate client's MethodId → server's via per-signature mapping.
                // MethodId=0 is a real client id (alphabetical-first slot in the per-assembly
                // GameMethodIds table) so we must always run translation — no special-case
                // bypass for 0. Sentinel ushort.MaxValue in the map means the signature
                // flagged this method as not callable by this client (e.g. GenerateClientApi
                // = false, ArgHash mismatch, unknown to server). When the client never
                // negotiated a signature (_clientSignatureHash=0) calls are rejected — the
                // wire no longer carries enough info to dispatch without the per-signature map.
                ushort serverMethodId;
                if (_clientSignatureHash == 0 || _signatureRegistry == null)
                {
                    __m.MarkRejected();
                    MetricEvents.Compat.MethodRejected(tags, "not_negotiated");
                    return await Refuse(
                        "Cannot dispatch RPC: client signature not negotiated. Call RegisterClientSignatureAsync first.");
                }
                {
                    var c2s = await _signatureRegistry.TryGetClientToServerMapAsync(_clientSignatureHash);
                    if (c2s == null || request.MethodId >= c2s.Length)
                    {
                        __m.MarkRejected();
                        MetricEvents.Compat.MethodRejected(tags, "out_of_range");
                        return await Refuse(
                            $"Method id {request.MethodId} is out of range for client signature.");
                    }
                    var mapped = c2s[request.MethodId];
                    if (mapped == ushort.MaxValue)
                    {
                        __m.MarkRejected();
                        MetricEvents.Compat.MethodRejected(tags, "not_callable");
                        return await Refuse(
                            $"Method id {request.MethodId} is not callable by this client.");
                    }
                    serverMethodId = mapped;
                }

                tags = _telemetry.GetTags(_serverSignature, serverMethodId);
                __m.SetMethod(tags);

                // Resolve once for capabilities back-stop + patch cache key. Returns (null,
                // null, 0) when signature isn't wired.
                var (resolvedService, resolvedMethod, resolvedVersion) = ResolveServerMethodEntry(serverMethodId);

                // Server-side back-stop: even if the client bypassed its local CapabilitiesGate,
                // we enforce rejection here from the cached annotation. Lookup is O(1) — the
                // wire's clientMethodId indexes directly into the Statuses array. Force-ServerPatch
                // is intentionally NOT enforced server-side — the server executes whatever the
                // client declared, since downgrading the mode mid-flight would change semantics
                // for a well-behaved client that already complied at the gate.
                if (SharedMeta.Core.Transport.CapabilitiesGate.IsRejected(_clientAnnotated, request.MethodId))
                {
                    __m.MarkRejected();
                    MetricEvents.Compat.MethodRejected(tags, "rejected");
                    return await Refuse(
                        $"Method '{resolvedService}.{resolvedMethod}' (v{resolvedVersion}) is rejected for this client signature.");
                }

                var stateTypeName = await ResolveClientStateTypeAsync(request.StateTypeId, _clientSignatureHash);
                if (stateTypeName == null)
                {
                    __m.MarkRejected();
                    return await Refuse(
                        $"State type id {request.StateTypeId} is unknown to this server for the client's signature.");
                }

                var effectiveCallCounter = _clientInstanceId == Guid.Empty ? 0 : request.CallCounter;
                // Only methods the client runs itself, and only Idempotent ones, may use an entity's
                // [OfflineReplay] historical time window; Server barriers and non-idempotent methods stay
                // strictly bounded by MaxClientTimeSkew regardless of client-supplied flags.
                var methodEntry = _serverSignature?.GetMethodEntry(serverMethodId);
                var isOfflineTimeEligible = methodEntry != null
                    && methodEntry.Mode is SharedMeta.Core.ExecutionMode.Optimistic or SharedMeta.Core.ExecutionMode.CrossOptimistic
                    && methodEntry.Idempotent;
                var allowOfflineWindow = isOfflineTimeEligible
                    && (request.PreserveOfflineTime || effectiveCallCounter > 0);
                var call = new RpcCall
                {
                    MethodId = serverMethodId,
                    CallerId = PlayerId,
                    CallerClientVersion = _clientVersion,
                    Payload = request.Payload,
                    IsCrossOptimistic = request.IsCrossOptimistic,
                    ServerTimeTicks = ClampClientTime(request.ServerTimeTicks, serverMethodId, stateTypeName, allowOfflineWindow),
                    DeepDesyncActive = DeepDesyncActive,
                    CallerPermissions = _permissionNames,
                    Debug = request.Debug,  // 0.26.6+ piggybacked PayloadDebug (deep-state CRCs)
                    ClientInstanceId = _clientInstanceId,
                    CallCounter = effectiveCallCounter,
                    PreserveOfflineTime = isOfflineTimeEligible && request.PreserveOfflineTime,
                };

                var grain = SessionManagerGrainOrThrow;

                using var __t = StartScope(SharedMetaActivities.SpanServerRpc, MetaCallOps.Rpc,
                    request.TraceParent, request.EntityId, request.RequestId, tags);
                __ctx = __t.Context;
                call.TraceParent = __ctx.Trace.ToTraceParent();

                var sessionId = SessionId;
                var response = await grain.SendToEntityAsync(
                    request.EntityId,
                    stateTypeName,
                    request.RequestId,
                    call,
                    request.LastAcknowledgedSequence,
                    sessionId).ConfigureAwait(false);
                if (response.ErrorKind == SessionErrorKind.SessionNotConnected) OnSessionNotFound(sessionId, response.Error!);

                if (response.Error != null)
                {
                    __m.MarkError(ErrorKindOf(response.ErrorKind));
                    __t.Activity?.SetStatus(ActivityStatusCode.Error);
                }
                else if (OwnOpFailed(response, request.RequestId))
                {
                    // A method that threw / was refused comes back as an error op inside a
                    // successful session response, not as SessionResponse.Error.
                    __m.MarkError(MetaCallErrorKinds.ProviderError);
                    __t.Activity?.SetStatus(ActivityStatusCode.Error);
                }
                __t.Activity?.SetTag(SharedMetaActivities.TagResult, __m.Result);
                ReportCall(__ctx, MetaCallOps.Rpc, tags, __m.Result, __m.ErrorKind, __m.ElapsedMs);

                // Cache server patch for desync reporting (if enabled). OpBytes is the
                // pre-serialized MetaOperation; we deserialize lazily only for this
                // diagnostic path — production has DesyncReporting off.
                // The request already ran: a diagnostic failure here must not turn its response
                // into an error.
                if (_transportOptions?.DesyncReportingEnabled == true && response.Operations != null && _serializer != null
                    && resolvedService != null && resolvedMethod != null)
                {
                    try
                    {
                        foreach (var op in response.Operations)
                        {
                            if (op.RequestId == request.RequestId && op.OpBytes.Length > 0)
                            {
                                var meta = _serializer.Unpack<MetaOperation>(op.OpBytes);
                                if (meta != null && !meta.PatchBytes.IsEmpty)
                                {
                                    CachePatch(request.EntityId, resolvedService, resolvedMethod, meta.PatchBytes);
                                }
                                break;
                            }
                        }
                    }
                    catch (Exception cacheEx)
                    {
                        _logger.LogDebug(cacheEx, "[Handler] Desync patch cache skipped for request {RequestId}", request.RequestId);
                    }
                }

                return response;
            }
            catch (Exception ex)
            {
                __m.MarkError();
                _logger.HandlerRpcCallError(ex);
                ReportCall(__ctx, MetaCallOps.Rpc, tags, __m.Result, __m.ErrorKind, __m.ElapsedMs);
                // The session could not be reached: the client must keep the request and resend
                // it (a resend of one that did run returns the cached result). A final error here
                // would drop an id the session may never have seen and stall the ones after it.
                if (IsTransient(ex))
                    return SessionResponse.ForError(ex.Message, SessionErrorKind.Retryable);
                // Anything else failed before or around the session hop: let the id take its turn
                // as a refusal (a resend of an id that did run finds the cache or Stale).
                if (IsSessionConnected)
                {
                    try
                    {
                        return await RejectRequestAsync(request, null, ex.Message);
                    }
                    catch (Exception rejectEx) when (IsTransient(rejectEx))
                    {
                        return SessionResponse.ForError(ex.Message, SessionErrorKind.Retryable);
                    }
                    catch { /* fall through */ }
                }
                return SessionResponse.ForError(ex.Message, SessionErrorKind.Failed);
            }
            finally
            {
                // Refused before the scope opened (session / signature / capability gates):
                // observers still see the call, so rejection rates show up in analytics.
                if (__ctx == null && __m.Result != MetaCallResults.Success)
                    ReportRejected(MetaCallOps.Rpc, request.TraceParent, request.EntityId, request.RequestId, tags, __m);
            }
        }

        /// <summary>The grain hop failed without an answer from the session — safe to resend.</summary>
        private static bool IsTransient(Exception ex) => IdempotentGrainCall.IsTransient(ex);

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
        {
            MetaCallContext? __ctx = null;
            var tags = MethodTags.UnknownMethod;
            var start = Stopwatch.GetTimestamp();
            try
            {
                if (!TryEnsureSessionConnected("QueryCall"))
                    return new QueryCallResponse { Error = "Session not connected — please re-handshake." };

                if (string.IsNullOrEmpty(request.EntityId))
                    return new QueryCallResponse { Error = "EntityId is required" };

                // 0.24.0+ Translate client's MethodId → server's via per-signature mapping.
                // MethodId=0 is a real id, not a sentinel — translate unconditionally.
                if (_clientSignatureHash == 0 || _signatureRegistry == null)
                    return new QueryCallResponse { Error = "Cannot dispatch query: client signature not negotiated." };
                ushort serverMethodId;
                {
                    var c2s = await _signatureRegistry.TryGetClientToServerMapAsync(_clientSignatureHash);
                    if (c2s == null || request.MethodId >= c2s.Length)
                        return new QueryCallResponse { Error = $"Query method id {request.MethodId} is out of range for client signature." };
                    var mapped = c2s[request.MethodId];
                    if (mapped == ushort.MaxValue)
                        return new QueryCallResponse { Error = $"Query method id {request.MethodId} is not callable by this client." };
                    serverMethodId = mapped;
                }

                // Resolve service name for grain routing (`QueryEntityAsync` keys by it).
                var (resolvedService, _, _) = ResolveServerMethodEntry(serverMethodId);
                if (resolvedService == null)
                    return new QueryCallResponse { Error = $"Query method id {request.MethodId} is unknown on this server." };

                var call = new RpcCall
                {
                    MethodId = serverMethodId,
                    CallerId = PlayerId,
                    CallerClientVersion = _clientVersion,
                    Payload = request.Payload,
                    ServerTimeTicks = DateTime.UtcNow.Ticks,
                    CallerPermissions = _permissionNames
                };

                tags = _telemetry.GetTags(_serverSignature, serverMethodId);
                using var __t = StartScope(SharedMetaActivities.SpanServerQuery, MetaCallOps.Query,
                    request.TraceParent, request.EntityId, 0, tags);
                __ctx = __t.Context;
                call.TraceParent = __t.Context.Trace.ToTraceParent();
                // Straight to the entity, not through the session grain: a query does not wait
                // behind this player's RPCs or an ordering stall. The session check, method-id
                // translation and caller stamping happened above; access policy and
                // [RequirePermission] run in the entity's provider.
                var entityGrain = _entityGrainResolver.GetEntityGrainByService(_grainFactory, resolvedService, request.EntityId);
                var response = entityGrain == null
                    ? new QueryCallResponse { Error = $"Cannot resolve entity for service '{resolvedService}'" }
                    : await entityGrain.HandleQueryAsync(call);
                var failed = response.Error != null;
                if (failed) __t.Activity?.SetStatus(ActivityStatusCode.Error);
                ReportCall(__t.Context, MetaCallOps.Query, tags,
                    failed ? MetaCallResults.Error : MetaCallResults.Success,
                    failed ? MetaCallErrorKinds.ProviderError : null,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                return response;
            }
            catch (Exception ex)
            {
                _logger.HandlerRpcCallError(ex);
                ReportCall(__ctx, MetaCallOps.Query, tags, MetaCallResults.Error, MetaCallErrorKinds.Exception,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                return new QueryCallResponse { Error = ex.Message };
            }
        }

        public async Task SignalCallAsync(SignalCallRequest request)
        {
            // Signal is fire-and-forget: validation errors are logged, never surfaced to caller.
            MetaCallContext? __ctx = null;
            var tags = MethodTags.UnknownMethod;
            var start = Stopwatch.GetTimestamp();
            try
            {
                if (!TryEnsureSessionConnected("SignalCall")) return;

                if (string.IsNullOrEmpty(request.EntityId))
                {
                    _logger.LogWarning("[Handler] Signal rejected — missing EntityId");
                    return;
                }

                // 0.24.0+ Translate client's MethodId → server's via per-signature mapping.
                // MethodId=0 is a real id, not a sentinel — translate unconditionally.
                if (_clientSignatureHash == 0 || _signatureRegistry == null)
                {
                    _logger.LogWarning("[Handler] Signal rejected — client signature not negotiated");
                    return;
                }
                ushort serverMethodId;
                {
                    var c2s = await _signatureRegistry.TryGetClientToServerMapAsync(_clientSignatureHash);
                    if (c2s == null || request.MethodId >= c2s.Length)
                    {
                        _logger.LogWarning("[Handler] Signal rejected — method id {MethodId} out of range for client signature", request.MethodId);
                        return;
                    }
                    var mapped = c2s[request.MethodId];
                    if (mapped == ushort.MaxValue)
                    {
                        _logger.LogWarning("[Handler] Signal rejected — method id {MethodId} not callable by this client", request.MethodId);
                        return;
                    }
                    serverMethodId = mapped;
                }

                // Resolve service name for grain routing (`SignalEntityAsync` keys by it).
                var (resolvedService, _, _) = ResolveServerMethodEntry(serverMethodId);
                if (resolvedService == null)
                {
                    _logger.LogWarning("[Handler] Signal rejected — method id {MethodId} unknown on this server", request.MethodId);
                    return;
                }

                var call = new RpcCall
                {
                    MethodId = serverMethodId,
                    CallerId = PlayerId,
                    CallerClientVersion = _clientVersion,
                    Payload = request.Payload,
                    ServerTimeTicks = DateTime.UtcNow.Ticks,
                    CallerPermissions = _permissionNames
                };

                tags = _telemetry.GetTags(_serverSignature, serverMethodId);
                using var __t = StartScope(SharedMetaActivities.SpanServerSignal, MetaCallOps.Signal,
                    request.TraceParent, request.EntityId, 0, tags);
                __ctx = __t.Context;
                call.TraceParent = __t.Context.Trace.ToTraceParent();
                // Straight to the entity, as for queries.
                var entityGrain = _entityGrainResolver.GetEntityGrainByService(_grainFactory, resolvedService, request.EntityId);
                if (entityGrain == null)
                    _logger.LogWarning("[Handler] Signal on unresolved entity '{ServiceName}/{EntityId}' — dropped",
                        resolvedService, request.EntityId);
                else
                    await entityGrain.HandleSignalAsync(call);
                ReportCall(__t.Context, MetaCallOps.Signal, tags, MetaCallResults.Success, null,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            catch (Exception ex)
            {
                _logger.HandlerRpcCallError(ex);
                ReportCall(__ctx, MetaCallOps.Signal, tags, MetaCallResults.Error, MetaCallErrorKinds.Exception,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                // No error propagation — fire-and-forget contract.
            }
        }

        public async Task<AcknowledgeResponse> AcknowledgeSequenceAsync(AcknowledgeRequest request)
        {
            try
            {
                if (!TryEnsureSessionConnected("AcknowledgeSequence"))
                    return new AcknowledgeResponse { Success = false, Error = "Session not connected — please re-handshake." };

                var grain = SessionManagerGrainOrThrow;
                await grain.AcknowledgeSequenceAsync(SessionId, request.SequenceNumber);

                return new AcknowledgeResponse { Success = true };
            }
            catch (Exception ex)
            {
                _logger.HandlerAcknowledgeError(ex);
                return new AcknowledgeResponse { Success = false, Error = ex.Message };
            }
        }

        public async Task<DebugOptionsResponse> SetDebugOptionsAsync(DebugOptionsRequest request)
        {
            // Fail closed: a host that never registered MetaTransportOptions has not opted in.
            if (_transportOptions?.AllowDebugApi != true)
            {
                return new DebugOptionsResponse
                {
                    Success = false,
                    Error = "Debug API disabled (MetaTransportOptions.AllowDebugApi)."
                };
            }

            if (_deepDesyncMode == Grains.DeepDesyncMode.Off)
            {
                return new DebugOptionsResponse
                {
                    Success = false,
                    Error = "Deep desync analysis is Off on this silo and cannot be enabled per player."
                };
            }

            if (PlayerId.Length == 0)
            {
                return new DebugOptionsResponse
                {
                    Success = false,
                    Error = "SessionConnect must succeed before debug options can be set."
                };
            }

            // Forced ignores the per-player flag, so "off for me" is not something this silo can
            // honour. Refused rather than accepted-and-ignored: the caller's next question is
            // whether analysis is running, and a success here would answer it wrongly.
            if (_deepDesyncMode == Grains.DeepDesyncMode.Forced && !request.DeepDesyncEnabled)
            {
                return new DebugOptionsResponse
                {
                    Success = false,
                    Error = "Deep desync analysis is Forced on this silo and cannot be disabled per player."
                };
            }

            // Stored against the player, not the connection: admin tooling writes the same field,
            // and the value has to outlive this connection to be useful for an investigation.
            await _grainFactory.GetGrain<Grains.IDesyncReportGrain>(PlayerId)
                .SetAnalysisEnabledAsync(request.DeepDesyncEnabled);

            // Applied to the live session, not merely stored. Safe mid-flight because a CRC is only
            // ever compared when BOTH sides produced one for the same call: a call already running
            // built no patch tree on the client, so it skips whatever arrives, and a call starting
            // after this point gets a tree on both ends. Nothing in between is examined.
            DeepDesyncActive = request.DeepDesyncEnabled;

            _logger.LogDebug("[Handler] Deep desync analysis {Status} for {PlayerId} (mode {Mode})",
                request.DeepDesyncEnabled ? "enabled" : "disabled", PlayerId, _deepDesyncMode);

            return new DebugOptionsResponse { Success = true };
        }

        public async Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
        {
            // Counted before the reporting switch: production runs with DesyncReportingEnabled
            // off, and the desync rate is exactly what it needs to see. Tags come from the
            // server table — the client's service/method strings never reach a metric.
            var desyncTags = _telemetry.GetTable(_serverSignature).Find(request.ServiceName, request.MethodName);
            if (IsSessionConnected)
                MetricEvents.Desync.Reported(desyncTags, (DesyncMismatchKind)request.MismatchKind);

            using var __t = StartScope(SharedMetaActivities.SpanServerDesyncReport, MetaCallOps.Desync,
                request.TraceParent, request.EntityId, 0, desyncTags);
            _logger.LogDebug("[Handler] SendDesyncReport kind={Kind} entity={Entity} {Service}.{Method} from {Player}",
                (DesyncMismatchKind)request.MismatchKind, request.EntityId, request.ServiceName, request.MethodName, PlayerId);
            try
            {
                if (_transportOptions?.DesyncReportingEnabled != true)
                    return new DesyncReportResponse { Status = "disabled" };

                if (!TryEnsureSessionConnected("DesyncReport"))
                    return new DesyncReportResponse { Status = "rejected", Error = "Session not connected — please re-handshake." };

                var kind = (DesyncMismatchKind)request.MismatchKind;
                // Backwards compat: legacy clients that only set ClientPatchBytes had no MismatchKind.
                if (kind == DesyncMismatchKind.None && request.ClientPatchBytes is { Length: > 0 })
                    kind = DesyncMismatchKind.Patch;

                var report = new SharedMeta.Core.Diagnostics.DeepDesyncReport
                {
                    PlayerId = PlayerId,
                    EntityId = request.EntityId,
                    ServiceName = request.ServiceName,
                    MethodName = request.MethodName,
                    Timestamp = DateTime.UtcNow,
                    ArgsBytes = request.ArgsBytes,
                    MismatchKind = (int)kind,
                    // The client's trace id when it sent one, so the stored report points at the
                    // original call's logs; a server-generated id otherwise.
                    CallId = __t.Context.CallId,
                };
                int diffCount = 0;
                var textParts = new List<string>();

                // ── Patch mismatch ────────────────────────────────────────
                if ((kind & DesyncMismatchKind.Patch) != 0)
                {
                    if (_serializer == null)
                        return new DesyncReportResponse { Status = "error", Error = "Serializer not configured" };

                    var cachedServerPatch = LookupPatch(request.EntityId, request.ServiceName, request.MethodName);

                    // Either side may legitimately be empty: if one party mutated state and
                    // the other didn't, that IS the divergence we want to report.
                    SharedMeta.Core.Patch.PatchNode? serverNode = null;
                    SharedMeta.Core.Patch.PatchNode? clientNode = null;
                    if (!cachedServerPatch.IsEmpty)
                        serverNode = SharedMeta.Core.Patch.PatchCodec.Decode(cachedServerPatch);
                    if (request.ClientPatchBytes is { Length: > 0 })
                        clientNode = SharedMeta.Core.Patch.PatchCodec.Decode(request.ClientPatchBytes);

                    if (serverNode == null && clientNode == null)
                    {
                        _logger.LogWarning("[Handler] Desync report: empty patches on both sides for {EntityId}.{Service}.{Method}",
                            request.EntityId, request.ServiceName, request.MethodName);
                        return new DesyncReportResponse { Status = "empty-patches" };
                    }

                    // One side without a patch is itself the difference: everything the other changed.
                    var diffEntries = SharedMeta.Core.Patch.PatchNodeDiffer.Compare(serverNode, clientNode);

                    // Cold path (desync report): copy to byte[] for PatchCrc.Compute which still
                    // takes byte[]?. Keeping the cache as ROM avoids the copy on the happy path.
                    report.ServerPatchCrc = cachedServerPatch.IsEmpty ? 0u : SharedMeta.Core.Patch.PatchCrc.Compute(cachedServerPatch.ToArray());
                    report.ClientPatchCrc = request.ClientPatchBytes is { Length: > 0 } ? SharedMeta.Core.Patch.PatchCrc.Compute(request.ClientPatchBytes) : 0u;
                    report.ServerPatchBytes = cachedServerPatch.IsEmpty ? null : cachedServerPatch.ToArray();
                    report.ClientPatchBytes = request.ClientPatchBytes;
                    report.Diff = diffEntries;
                    diffCount = diffEntries.Count;

                    // Prefer schema-based JSON rendering when a schema is registered for this service.
                    var schema = _schemaRegistry?.GetByServiceName(request.ServiceName);
                    if (schema != null)
                    {
                        var jsonDiff = SharedMeta.Core.Patch.PatchTextRenderer.DiffToJson(serverNode, clientNode, schema, _serializer);
                        textParts.Add("PATCH:\n" + jsonDiff);
                    }
                    else
                    {
                        textParts.Add($"PATCH: {BuildTextDiff(diffEntries)}");
                    }
                }

                // ── Result mismatch ───────────────────────────────────────
                if ((kind & DesyncMismatchKind.Result) != 0)
                {
                    report.ServerResultBytes = request.ServerResultBytes;
                    report.LocalResultBytes = request.LocalResultBytes;
                    textParts.Add($"RESULT: server={(request.ServerResultBytes == null ? "null" : BitConverter.ToString(request.ServerResultBytes))} local={(request.LocalResultBytes == null ? "null" : BitConverter.ToString(request.LocalResultBytes))}");
                }

                // ── Random mismatch ───────────────────────────────────────
                if ((kind & DesyncMismatchKind.Random) != 0)
                {
                    report.ServerRandomDelta = request.ServerRandomDelta;
                    report.LocalRandomDelta = request.LocalRandomDelta;
                    textParts.Add($"RANDOM: server={request.ServerRandomDelta} local={request.LocalRandomDelta}");
                }

                report.TextDiff = string.Join("\n", textParts);

                var grain = _grainFactory.GetGrain<IDesyncReportGrain>(PlayerId);
                await grain.StoreReportAsync(report);

                LogDesync(report, diffCount);

                return new DesyncReportResponse { Status = "stored" };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Handler] SendDesyncReportAsync error");
                return new DesyncReportResponse { Status = "error", Error = ex.Message };
            }
        }

        private void CachePatch(string entityId, string serviceName, string methodName, ReadOnlyMemory<byte> patchBytes)
        {
            var cacheSize = _transportOptions?.DesyncReportPatchCacheSize ?? 16;
            lock (_patchCacheLock)
            {
                // Remove existing entry for same (entity, service, method) — keep only newest
                var node = _patchCache.First;
                while (node != null)
                {
                    var next = node.Next;
                    if (node.Value.EntityId == entityId
                        && node.Value.ServiceName == serviceName
                        && node.Value.MethodName == methodName)
                    {
                        _patchCache.Remove(node);
                    }
                    node = next;
                }
                _patchCache.AddLast(new CachedServerPatch
                {
                    EntityId = entityId,
                    ServiceName = serviceName,
                    MethodName = methodName,
                    PatchBytes = patchBytes
                });
                while (_patchCache.Count > cacheSize)
                    _patchCache.RemoveFirst();
            }
        }

        private ReadOnlyMemory<byte> LookupPatch(string entityId, string serviceName, string methodName)
        {
            lock (_patchCacheLock)
            {
                for (var node = _patchCache.Last; node != null; node = node.Previous)
                {
                    if (node.Value.EntityId == entityId
                        && node.Value.ServiceName == serviceName
                        && node.Value.MethodName == methodName)
                        return node.Value.PatchBytes;
                }
            }
            return default;
        }

        private void LogDesync(SharedMeta.Core.Diagnostics.DeepDesyncReport report, int diffCount)
        {
            var level = _transportOptions?.DesyncLogLevel ?? DesyncLogLevel.Warning;
            if (level == DesyncLogLevel.None) return;

            var kind = (DesyncMismatchKind)report.MismatchKind;
            switch (level)
            {
                case DesyncLogLevel.Warning:
                    _logger.LogWarning("[Desync] {Player} {Service}.{Method} kind={Kind} (patchDiffs={DiffCount})",
                        report.PlayerId, report.ServiceName, report.MethodName, kind, diffCount);
                    break;
                case DesyncLogLevel.Information:
                    _logger.LogInformation("[Desync] {Player} {Entity}/{Service}.{Method} kind={Kind}; patchDiffs={DiffCount} serverPatch={ServerLen}B clientPatch={ClientLen}B",
                        report.PlayerId, report.EntityId, report.ServiceName, report.MethodName, kind, diffCount,
                        report.ServerPatchBytes?.Length ?? 0, report.ClientPatchBytes?.Length ?? 0);
                    break;
                case DesyncLogLevel.Debug:
                    _logger.LogInformation("[Desync] {Player} {Entity}/{Service}.{Method} kind={Kind}\n{TextDiff}",
                        report.PlayerId, report.EntityId, report.ServiceName, report.MethodName, kind,
                        report.TextDiff);
                    break;
            }
        }

        private static string BuildTextDiff(List<SharedMeta.Core.Patch.PatchDiffEntry> entries)
        {
            if (entries.Count == 0) return "(no field-level differences detected)";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                sb.Append("field ").Append(e.FieldPath).Append(": ").Append(e.Type);
                if (e.ServerValue != null) sb.Append(" server=").Append(BitConverter.ToString(e.ServerValue));
                if (e.ClientValue != null) sb.Append(" client=").Append(BitConverter.ToString(e.ClientValue));
                if (i < entries.Count - 1) sb.AppendLine();
            }
            return sb.ToString();
        }

        public async Task GracefulDisconnectAsync()
        {
            _observerRenewalTimer?.Dispose();
            _observerRenewalTimer = null;

            if (IsSessionConnected) RecordEndReason(MetaSessionEndReason.Graceful);

            // A connection whose SessionConnect failed has no session of its own to close.
            if (IsSessionConnected && SessionId != Guid.Empty)
            {
                _logger.HandlerGracefulDisconnect(_connectionId, PlayerId);

                try
                {
                    var grain = SessionManagerGrainOrThrow;
                    // The grain ignores a SessionId that is no longer current (late teardown of a
                    // superseded connection).
                    await grain.GracefulDisconnectAsync(SessionId);
                }
                catch (Exception ex)
                {
                    _logger.HandlerGracefulDisconnectError(ex);
                }
                finally
                {
                    // Unbind handler session state so a follow-up SessionConnectAsync on this same
                    // transport connection (e.g. after OfflineWalDrainer or transient-subscribe
                    // rollback) does not falsely arm _expectSelfSupersede or dispatch stray calls.
                    ReleaseSession();
                }
            }
        }

        public async Task OnDisconnectedAsync()
        {
            _observerRenewalTimer?.Dispose();
            _observerRenewalTimer = null;

            // Symmetric to the single +1 taken when this handler first bound a session — also
            // when a later reconnect on this connection failed and cleared PlayerId.
            if (Interlocked.Exchange(ref _sessionGaugeHeld, 0) == 1)
            {
                var recorded = Volatile.Read(ref _endReason);
                var reason = recorded >= 0 ? (MetaSessionEndReason)recorded : MetaSessionEndReason.TransportDrop;
                MetricEvents.Session.Terminated(reason);
                if (_sessionIdText.Length > 0)
                    _telemetry.SessionEnded(_sessionPlayerId, _sessionIdText, reason,
                        Stopwatch.GetElapsedTime(_sessionStartTimestamp).TotalMilliseconds);
            }

            // PlayerId is initialised to string.Empty — a transport-level disconnect that
            // happens before SessionConnect (e.g. handshake failure, immediate close) leaves
            // it empty and there's nothing to clean up at the grain level.
            if (!IsSessionConnected) return;

            _logger.HandlerDisconnected(_connectionId, PlayerId);

            try
            {
                var grain = SessionManagerGrainOrThrow;
                await grain.OnTransportDisconnectedAsync(SessionId, _observer?.Reference);
            }
            catch (Exception ex)
            {
                _logger.ErrorClearingObserver(ex);
            }
        }

        private async Task RenewObserverAsync()
        {
            var observer = _observer?.Reference;
            if (!IsSessionConnected || observer == null) return;
            try
            {
                var grain = SessionManagerGrainOrThrow;
                await grain.SetObserverAsync(SessionId, observer);
            }
            catch (Exception ex)
            {
                _logger.ObserverRenewalFailed(ex);
            }
        }

        #endregion

        #region Messages of the session grain

        /// <summary>
        /// Receives the grain's messages about one session. They carry no session id and can arrive when
        /// the connection already has the next session, which they must not reach.
        /// </summary>
        private sealed class SessionObserver : ISessionObserver
        {
            private readonly MetaConnectionHandler _handler;

            public SessionObserver(MetaConnectionHandler handler, Guid sessionId)
            {
                _handler = handler;
                SessionId = sessionId;
            }

            public Guid SessionId { get; }
            public ISessionObserver? Reference { get; set; }

            private bool IsCurrent => ReferenceEquals(_handler._observer, this);

            public Task OnBatch(SessionResponse response)
            {
                if (IsCurrent) _handler.OnBatch(response);
                return Task.CompletedTask;
            }

            public Task OnNotice(SessionNotice notice)
            {
                if (IsCurrent) _handler.OnNotice(notice);
                return Task.CompletedTask;
            }

            public Task OnEntityDeactivating(string entityId)
            {
                if (IsCurrent) _handler._broadcastSender.SendEntityDeactivating(entityId);
                return Task.CompletedTask;
            }

            public Task OnSessionTerminated(MetaSessionEndReason reason, string message)
            {
                if (IsCurrent) _handler.OnSessionTerminated(SessionId, reason, message);
                else if (reason == MetaSessionEndReason.Superseded) _handler.OnPreviousSessionSuperseded(message);
                return Task.CompletedTask;
            }
        }

        private void OnBatch(SessionResponse response)
        {
            _logger.ObserverOnBatch(PlayerId, response.SequenceNumber, response.Operations.Count);
            _broadcastSender.SendBroadcast(response);
        }

        private void OnNotice(SessionNotice notice)
        {
            // The same message updates this connection's own copy and the client's. Adopting it here
            // is what makes a mid-session grant or revocation take effect without a reconnect —
            // every call stamped after this point carries the new set.
            if (notice.Permissions != null)
                AdoptPermissions(notice.Permissions, fromPush: true);

            _broadcastSender.SendNotice(notice);
        }

        private void OnSessionTerminated(Guid sessionId, MetaSessionEndReason reason, string message)
        {
            if (reason != MetaSessionEndReason.Superseded)
            {
                EndSession(sessionId, reason, message);
                return;
            }
            RecordEndReason(reason);
            ReleaseSession();
            _broadcastSender.SendSessionTerminated(message);
        }

        // The client restarted its session on this connection. It waits for this notice, to tell it from
        // one about another device.
        private void OnPreviousSessionSuperseded(string message)
        {
            if (!_expectSelfSupersede) return;
            _expectSelfSupersede = false;
            _broadcastSender.SendSessionTerminated(message);
        }

        private void OnSessionNotFound(Guid sessionId, string message)
            => EndSession(sessionId, MetaSessionEndReason.Lost, message);

        // The client connects again: its Resume tells whether the session can go on.
        private void EndSession(Guid sessionId, MetaSessionEndReason reason, string message)
        {
            lock (_sessionSync)
            {
                // Told already, or the client has connected again on this connection meanwhile.
                if (sessionId == Guid.Empty || SessionId != sessionId) return;
                RecordEndReason(reason);
                ReleaseSession();
            }
            _broadcastSender.SendRequireSessionReconnect(message);
        }

        /// <summary>
        /// The session went on without this connection (superseded, terminated, failed connect):
        /// unbind it. Queries and signals go straight to entity grains, so a still-bound handler
        /// would keep serving them under permissions no revocation can reach any more. Telemetry
        /// keeps its own copies (<c>_sessionPlayerId</c>, <c>_sessionIdText</c>).
        /// </summary>
        private void ReleaseSession()
        {
            _observerRenewalTimer?.Dispose();
            _observerRenewalTimer = null;
            PlayerId = string.Empty;
            SessionId = Guid.Empty;
            AdoptPermissions(null);
        }

        #endregion

        // 0.24.0+ Structured "session not connected" check. Returns true when the handler
        // is bound; otherwise pushes the recovery prompt to the client and returns false so
        // the caller bails out gracefully. Replaces the older throw-then-log-ERR flow which
        // produced operator-noise spam during server restarts (every in-flight RPC/Signal
        // landed on the unbound handler and logged ERR; now they all early-return one INFO
        // line each, and the client recovers off the single push notification).
        /// <summary>
        /// Bound an RPC's client-supplied instant to the silo clock.
        /// </summary>
        /// <remarks>
        /// The value is attacker-controlled: it has to ride the wire so the optimistic client and
        /// the authoritative server compute the same cooldown/timer/regeneration from one instant,
        /// and a modified client can therefore set it to any future it likes. An honest client
        /// derives it from the last server sync plus elapsed local time — never from its own wall
        /// clock — so it stays within round-trip latency of the silo and never reaches the window.
        ///
        /// Clamped rather than rejected: a clock hiccup should not turn into a failed purchase, and
        /// the client's optimistic result diverging from the server's is exactly what the desync
        /// channel already reports.
        /// </remarks>
        private long ClampClientTime(long clientTicks, ushort serverMethodId, string? stateTypeName, bool allowOfflineWindow)
        {
            var skew = _transportOptions?.MaxClientTimeSkew ?? MetaTransportOptions.DefaultMaxClientTimeSkew;
            if (skew <= TimeSpan.Zero) return clientTicks;

            var now = DateTime.UtcNow.Ticks;
            // No time was sent. Read as an old time, it would run an offline-replay call at the start
            // of the window.
            if (clientTicks <= 0) return now;
            var delta = clientTicks - now;

            if (allowOfflineWindow && _serverSignature != null)
            {
                var offlineWindowSeconds = _serverSignature.GetOfflineReplayWindowSeconds(stateTypeName);
                var offlineWindowTicks = Grains.EntityGrainOptions.ComputeEffectiveOfflineWindowTicks(
                    offlineWindowSeconds, _maxOfflineReplayWindowCap);
                if (offlineWindowTicks > 0)
                {
                    // Historical offline timestamps may trail silo time up to offlineWindowTicks,
                    // while future timestamps remain strictly bounded by MaxClientTimeSkew. The skew
                    // extends the window too: the client moves older calls to the start of the window
                    // before sending them, and the window moves on while they travel.
                    if (delta <= skew.Ticks && -delta <= offlineWindowTicks + skew.Ticks)
                        return clientTicks;

                    var reportedWindowSeconds = delta > 0 ? skew.TotalSeconds : TimeSpan.FromTicks(offlineWindowTicks).TotalSeconds;
                    _logger.ClientTimeClamped(
                        PlayerId ?? _connectionId, serverMethodId,
                        TimeSpan.FromTicks(delta).TotalSeconds, reportedWindowSeconds);
                    // Not "now" for an old call: later calls cannot run before it, so all of them
                    // would lose the time that passed between them.
                    return delta > 0 ? now : now - offlineWindowTicks;
                }
            }

            if (Math.Abs(delta) <= skew.Ticks) return clientTicks;

            _logger.ClientTimeClamped(
                PlayerId ?? _connectionId, serverMethodId,
                TimeSpan.FromTicks(delta).TotalSeconds, skew.TotalSeconds);
            return now;
        }

        private bool TryEnsureSessionConnected(string operation)
        {
            if (IsSessionConnected) return true;
            _broadcastSender.SendRequireSessionReconnect(
                "Server-side session handler is unbound — re-run SessionConnect to recover.");
            _logger.HandshakeSessionRecoveryPrompted(_connectionId, operation);
            return false;
        }

        public void Dispose()
        {
            _observerRenewalTimer?.Dispose();
            _observerRenewalTimer = null;
            // Remaining cleanup is handled by OnDisconnectedAsync which is called from MetaHub.OnDisconnectedAsync
        }

        // 0.24.0+ Handshake-tracing helpers: small status-array scans so the log
        // messages can quote concrete numbers ("0 rejected, 3 force-patch") without
        // each call site doing its own LINQ.
        private static (int rejected, int forcePatch) CountStatuses(MethodStatus[] statuses)
        {
            int rej = 0, fp = 0;
            for (int i = 0; i < statuses.Length; i++)
            {
                if (statuses[i] == MethodStatus.Rejected) rej++;
                else if (statuses[i] == MethodStatus.ForceServerPatch) fp++;
            }
            return (rej, fp);
        }

        private static int CountServerOnly(ushort[] serverToClient)
        {
            int n = 0;
            for (int i = 0; i < serverToClient.Length; i++)
                if (serverToClient[i] == ClientSignatureAnnotated.UnknownClientMethodId) n++;
            return n;
        }
    }

    /// <summary>
    /// Factory for creating MetaConnectionHandler instances.
    /// </summary>
    public class MetaConnectionHandlerFactory : IMetaConnectionHandlerFactory
    {
        private readonly IGrainFactory _grainFactory;
        private readonly IEntityGrainResolver _entityGrainResolver;
        private readonly ILoggerFactory _loggerFactory;
        private readonly SharedMeta.Core.Transport.MetaServerSignature? _serverSignature;
        private readonly MetaTransportOptions? _transportOptions;
        private readonly IMetaSerializer? _serializer;
        private readonly SharedMeta.Core.Patch.IPatchSchemaRegistry? _schemaRegistry;
        private readonly ClientVersionPolicy? _versionPolicy;
        private readonly Session.IClientSignatureRegistry? _signatureRegistry;
        private readonly IPlayerIdentityValidator? _identityValidator;
        private readonly Microsoft.Extensions.Options.IOptions<Grains.EntityGrainOptions>? _entityGrainOptions;
        private readonly SharedMeta.Server.Permissions.IPlayerEntitlements? _entitlements;
        private readonly SharedMetaTelemetry? _telemetry;

        public MetaConnectionHandlerFactory(
            IGrainFactory grainFactory,
            IEntityGrainResolver entityGrainResolver,
            ILoggerFactory loggerFactory,
            MetaTransportOptions? transportOptions = null,
            IMetaSerializer? serializer = null,
            SharedMeta.Core.Patch.IPatchSchemaRegistry? schemaRegistry = null,
            ClientVersionPolicy? versionPolicy = null,
            Session.IClientSignatureRegistry? signatureRegistry = null,
            SharedMeta.Core.Transport.MetaServerSignature? serverSignature = null,
            IPlayerIdentityValidator? identityValidator = null,
            Microsoft.Extensions.Options.IOptions<Grains.EntityGrainOptions>? entityGrainOptions = null,
            SharedMeta.Server.Permissions.IPlayerEntitlements? entitlements = null,
            SharedMetaTelemetry? telemetry = null)
        {
            _telemetry = telemetry;
            _grainFactory = grainFactory ?? throw new ArgumentNullException(nameof(grainFactory));
            _entityGrainResolver = entityGrainResolver ?? throw new ArgumentNullException(nameof(entityGrainResolver));
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _entityGrainOptions = entityGrainOptions;
            _transportOptions = transportOptions;
            _serializer = serializer;
            _schemaRegistry = schemaRegistry;
            _versionPolicy = versionPolicy;
            _signatureRegistry = signatureRegistry;
            _serverSignature = serverSignature;
            _identityValidator = identityValidator;
            _entitlements = entitlements;
        }

        public IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender)
        {
            var logger = _loggerFactory.CreateLogger<MetaConnectionHandler>();
            return new MetaConnectionHandler(connectionId, _grainFactory, _entityGrainResolver, broadcastSender, logger,
                _transportOptions, _serializer, _schemaRegistry, _versionPolicy, _signatureRegistry, _serverSignature,
                _identityValidator, _entityGrainOptions, _entitlements, _telemetry);
        }
    }
}
