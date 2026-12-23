using System;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Network;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client.Network
{
    /// <summary>
    /// Adapts IClientDispatcher to INetwork for a specific entity.
    /// Allows API clients to work with the dispatcher architecture.
    /// </summary>
    /// <remarks>
    /// <see cref="IDisposable"/> is declared explicitly because <see cref="INetwork"/> does not
    /// require it and the teardown path gates on <c>Network is IDisposable</c>. Without it the
    /// adapter's cleanup never ran at all: every disconnected entity left its dispatcher broadcast
    /// subscription and its <c>OnDisconnected</c> handler attached to the long-lived connection.
    /// </remarks>
    public class DispatcherNetworkAdapter : INetwork, IDisposable
    {
        private readonly IClientDispatcher _dispatcher;
        private readonly IMetaSerializer _serializer;
        private readonly string _entityId;
        private readonly string? _stateTypeName;
        private readonly Func<long> _serverTimeClock;
        private IDisposable? _broadcastSubscription;
        // Written on teardown, read from whichever thread is sending.
        private volatile bool _disposed;

        public string ClientId => _dispatcher.Connection.ConnectionId;
        public string? PlayerId { get; set; }
        public string? EntityId => _entityId;
        public long LastKnownEntitySequence => _dispatcher.GetLastKnownEntitySequence(_entityId, _stateTypeName ?? "");
        public long ServerTimeTicks => _serverTimeClock();
        public bool DeepDesyncActive => _dispatcher.DeepDesyncActive;

        public SharedMeta.Core.PlayerPermissions? Permissions => _dispatcher.Permissions;

        /// <summary>
        /// 0.22.0+ session-scoped capabilities, sourced from the parent <see cref="IClientDispatcher"/>.
        /// The dispatcher populates these after <c>SessionConnectAsync</c> completes (phase-1) or
        /// after <c>RegisterClientSignatureAsync</c> resolves (phase-2). Generated <c>*ApiClient</c>
        /// consults this object before going on the wire. Null = negotiation disabled / pending.
        /// <para>
        /// Setter is honored for test scaffolding (a unit test can inject a fake capabilities
        /// object directly on the adapter) but in production the value flows from the dispatcher.
        /// </para>
        /// </summary>
        /// <summary>
        /// 0.24.0+ Annotated signature view of the session capabilities. Setter-override pattern
        /// so unit tests can inject directly while production flow inherits from the parent
        /// dispatcher.
        /// </summary>
        public ClientSignatureAnnotated? Annotated
        {
            get => _annotatedOverride ?? _dispatcher.Annotated;
            set => _annotatedOverride = value;
        }
        private ClientSignatureAnnotated? _annotatedOverride;

        /// <summary>
        /// 0.22.0+ Per-entity capability overlay. Stored on the per-entity adapter so generated
        /// <c>*ApiClient</c> consults it at the gate alongside session-level
        /// <see cref="Capabilities"/>. <c>ClientDispatcher.SubscribeAsync</c> sets this from
        /// <c>SubscribeResponse.AugmentedCapabilities</c> when the server returned a non-null
        /// overlay; otherwise stays null (no per-entity restrictions for this session).
        /// </summary>
        public EntityAugmentedCapabilities? EntityCapabilities { get; set; }

        public event Action<NetworkBroadcast>? OnBroadcastPre;
        public event Action<NetworkBroadcast>? OnBroadcast;
        public event Action<string>? OnDisconnected;
        public event Action<NetworkStateResync>? OnStateResync;

        public DispatcherNetworkAdapter(
            IClientDispatcher dispatcher,
            IMetaSerializer serializer,
            string entityId,
            Func<long> serverTimeClock,
            string? stateTypeName = null)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _entityId = entityId ?? throw new ArgumentNullException(nameof(entityId));
            _serverTimeClock = serverTimeClock ?? throw new ArgumentNullException(nameof(serverTimeClock));
            _stateTypeName = stateTypeName;

            // Subscribe to broadcasts for this entity
            _broadcastSubscription = _dispatcher.OnBroadcast(_entityId, HandleBroadcast, _stateTypeName);

            // Forward disconnect events
            _dispatcher.Connection.OnDisconnected += HandleDisconnected;
        }

        // SessionOp.OpBytes carries the pre-serialized MetaOperation produced by the server.
        // We deserialize once and project into the in-memory NetworkBroadcast / CallResponse
        // shapes the API client expects. OpBytes is a ReadOnlyMemory<byte>.
        private MetaOperation UnpackOp(SessionOp sessionOp)
            => sessionOp.OpBytes.Length > 0 ? _serializer.Unpack<MetaOperation>(sessionOp.OpBytes) : new MetaOperation();

        // 0.24.0+ Translate server's global method index → client's local index using the
        // per-signature map shipped in ClientSignatureAnnotated.ServerToClient. When the map
        // isn't available (signature negotiation disabled / not yet completed) we fall back
        // to identity — client and server built from the same protocol surface produce
        // identical sort orders, so server's id equals client's id in that case. Returns
        // UnknownClientMethodId (sentinel) only when the explicit map says "client doesn't know".
        private ushort TranslateIncomingMethodId(ushort serverMethodId)
        {
            var annotated = Annotated;
            if (annotated == null) return serverMethodId;
            var map = annotated.ServerToClient;
            if (map == null || serverMethodId >= map.Length) return serverMethodId;
            return map[serverMethodId];
        }

        // Trigger ops name a method too; the generated trigger dispatch switches on client ids.
        // The op list is this adapter's own unpacked copy, so translating in place is safe.
        private void TranslateTriggerMethodIds(System.Collections.Generic.List<MetaOperation>? triggers)
        {
            if (triggers == null) return;
            for (int i = 0; i < triggers.Count; i++)
                triggers[i].MethodId = TranslateIncomingMethodId(triggers[i].MethodId);
        }

        // Cross-entity results are paired with the client's local records by method id, which are
        // client ids. Only the method id is rewritten; the seq bookkeeping that also reads these
        // ops keys on StateTypeId.
        private System.Collections.Generic.List<CrossEntityOperationInfo>? TranslateCrossEntityMethodIds(
            System.Collections.Generic.List<CrossEntityOperationInfo>? ops)
        {
            if (ops == null) return null;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                op.MethodId = TranslateIncomingMethodId(op.MethodId);
                ops[i] = op;
            }
            return ops;
        }

        private void RaiseStateResync(MetaOperation op)
        {
            OnStateResync?.Invoke(new NetworkStateResync
            {
                MethodId = TranslateIncomingMethodId(op.MethodId),
                Error = op.Error,
                StateBytes = op.StateBytes.ToArray(),
                OptimisticRandomBytes = op.OptimisticRandomBytes,
                NamedRandomsBytes = op.NamedRandomsBytes,
            });
        }

        // Before the caller's exception: code awaiting the failed call must already see the
        // server's state when it catches.
        private void RaiseStateResyncFromFailedCall(SessionOp sessionOp)
        {
            if (sessionOp.OpBytes.Length == 0) return;
            var op = UnpackOp(sessionOp);
            if (op.IsFailureResync) RaiseStateResync(op);
        }

        // Broadcasts of an entity that is being opened: some come before the answer with its snapshot,
        // others while its configs are loaded. Null once they are delivered as they come.
        private System.Collections.Generic.List<SessionOp>? _kept;
        private readonly object _keptLock = new();

        /// <summary>Keeps the broadcasts that come from now on until <see cref="StartDelivery"/>.</summary>
        internal void KeepBroadcasts()
        {
            lock (_keptLock) _kept ??= new System.Collections.Generic.List<SessionOp>();
        }

        /// <summary>Delivers the kept broadcasts that the entity's snapshot does not contain, and from now on every one at once.</summary>
        internal void StartDelivery()
        {
            while (true)
            {
                System.Collections.Generic.List<SessionOp> kept;
                lock (_keptLock)
                {
                    if (_kept == null) return;
                    if (_kept.Count == 0)
                    {
                        _kept = null;
                        return;
                    }
                    kept = _kept;
                    _kept = new System.Collections.Generic.List<SessionOp>();
                }
                foreach (var sessionOp in kept)
                {
                    if (InSnapshot(sessionOp)) continue;
                    try { DeliverBroadcast(sessionOp); }
                    catch (Exception ex) { SharedMeta.Core.Logging.MetaLog.Error($"[DispatcherNetworkAdapter] Broadcast of '{_entityId}' failed: {ex.Message}", ex); }
                }
            }
        }

        private void HandleBroadcast(SessionOp sessionOp)
        {
            lock (_keptLock)
            {
                if (_kept != null)
                {
                    _kept.Add(sessionOp);
                    return;
                }
            }
            DeliverBroadcast(sessionOp);
        }

        private void DeliverBroadcast(SessionOp sessionOp)
        {
            var op = UnpackOp(sessionOp);
            if (op.IsFailureResync)
            {
                RaiseStateResync(op);
                return;
            }
            // Translate server's global method index → client's local index via the
            // per-signature ServerToClientMethodIds map sent in ClientCapabilities. When the
            // server emits a method the client doesn't know (e.g. server-only), the sentinel
            // ushort.MaxValue propagates and generated dispatch ignores it.
            ushort clientMethodId = TranslateIncomingMethodId(op.MethodId);

            // Snapshot both handler lists first. `?.Invoke(new NetworkBroadcast { ... })`
            // short-circuits, so the old single-event form never built the payload when
            // nobody was listening — keep that, or every broadcast would pay four array
            // copies for an adapter with no subscribers. Locals also close the torn-read
            // window between testing a delegate and invoking it.
            var pre = OnBroadcastPre;
            var post = OnBroadcast;
            if (pre == null && post == null) return;
            TranslateTriggerMethodIds(op.Triggers);

            // One instance, raised twice: OnBroadcastPre reaches "before" observers ahead of
            // every state-application path, OnBroadcast drives the appliers and "after"
            // observers. Building it once keeps the two views of the same event identical.
            var nb = new NetworkBroadcast
            {
                MethodId = clientMethodId,
                CallerId = op.CallerId,
                ArgsBytes = op.Payload.ToArray(),
                ReplayContext = op.ReplayPayload.ToArray(),
                TriggerOperations = op.Triggers,
                ServerTimeTicks = op.ServerTimeTicks,
                RandomScrollDelta = op.RandomScrollDelta,
                NamedRandomScrollDeltas = op.NamedRandomScrollDeltas,
                PatchBytes = op.PatchBytes.IsEmpty ? null : op.PatchBytes.ToArray(),
                StateBytes = op.StateBytes.IsEmpty ? null : op.StateBytes.ToArray(),
                DeepDesyncCrc = op.DeepDesyncCrc,
                ExecutedConfigVersions = op.ExecutedConfigVersions
            };

#if SHAREDMETA_CLIENT_TELEMETRY
            long replayStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            pre?.Invoke(nb);
            post?.Invoke(nb);
#if SHAREDMETA_CLIENT_TELEMETRY
            if (SharedMeta.Client.Telemetry.SharedMetaClientMeters.ReplayDuration.Enabled)
            {
                var (service, method) = MethodNameOf(clientMethodId);
                SharedMeta.Client.Telemetry.SharedMetaClientMeters.ReplayDuration.Record(
                    (System.Diagnostics.Stopwatch.GetTimestamp() - replayStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                    new System.Collections.Generic.KeyValuePair<string, object?>("service", service),
                    new System.Collections.Generic.KeyValuePair<string, object?>("method", Telemetry?.MethodMetrics == false ? "_other" : method));
            }
#endif
        }

#if SHAREDMETA_CLIENT_TELEMETRY
        private KnownMethodEntry?[]? _methodsById;

        // Client-local method id → names, from the signature this client negotiated with.
        private (string Service, string Method) MethodNameOf(ushort clientMethodId)
        {
            var byId = _methodsById;
            if (byId == null)
            {
                var signature = _dispatcher.ClientSignature ?? ClientSignatureDefault.Value;
                var methods = signature?.KnownMethods;
                int max = -1;
                if (methods != null)
                    foreach (var m in methods) if (m.GlobalIndex > max) max = m.GlobalIndex;
                byId = new KnownMethodEntry?[max + 1];
                if (methods != null)
                    foreach (var m in methods) byId[m.GlobalIndex] = m;
                _methodsById = byId;
            }
            var entry = clientMethodId < byId.Length ? byId[clientMethodId] : null;
            return entry != null ? (entry.ServiceName, entry.Alias) : ("_unknown", "_unknown");
        }
#endif

        private void HandleDisconnected(TransportDisconnectReason reason)
        {
            OnDisconnected?.Invoke(reason.ToString());
        }

        /// <summary>
        /// Refuse to send once the connection this adapter belongs to has been torn down.
        /// <para>
        /// Disposing only detaches the broadcast subscription; the dispatcher underneath stays
        /// alive and shared. Without this guard an API client captured in a field before the
        /// teardown keeps sending successfully and silently never receives again — its state
        /// mirror freezes at the moment of the disconnect while every call still reports success.
        /// That failure is nearly untraceable, so sending is made loud instead. Reads
        /// (ServerTimeTicks, capabilities) stay available: teardown paths and logging use them.
        /// </para>
        /// </summary>
        private void ThrowIfDisposed(ushort methodId)
        {
            if (!_disposed) return;
            throw new ObjectDisposedException(
                nameof(DispatcherNetworkAdapter),
                $"Entity '{_entityId}' was disconnected, so this API client is dead (methodId {methodId}). " +
                "Re-resolve it through GetServiceAsync or hold a MetaRef<T> instead — a client " +
                "captured before the disconnect never reconnects.");
        }

        /// <summary>Observer / per-method metric settings from <c>MetaClientOptions.Telemetry</c>.</summary>
        public SharedMeta.Client.Telemetry.MetaClientTelemetryOptions? Telemetry { get; set; }

        /// <summary>Client metrics reported to the server, when the owning client has them.</summary>
        internal SharedMeta.Client.Telemetry.ClientMetrics? Metrics { get; set; }

        // Wire round trip of one call, reported once it settles. The call context was set by the
        // generated API client on this flow before the call reached the adapter.
        private async Task<SessionOp> SendTrackedAsync(RpcCall call, RpcCallFlags flags = RpcCallFlags.None, CancellationToken cancellationToken = default,
            System.Collections.Generic.IReadOnlyList<CrossEntityLocalResult>? crossCalls = null)
        {
            var context = SharedMeta.Core.Diagnostics.MetaCallContext.Current;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            SessionOp sessionOp;
            try
            {
                sessionOp = crossCalls != null
                    ? await _dispatcher.SendAsync(_entityId, call, _stateTypeName, flags, crossCalls)
                    : cancellationToken.CanBeCanceled
                        ? await _dispatcher.SendAsync(_entityId, call, _stateTypeName, flags, cancellationToken)
                        : await _dispatcher.SendAsync(_entityId, call, _stateTypeName, flags);
            }
            catch
            {
                ReportCall(context, SharedMeta.Core.Diagnostics.MetaCallOps.Rpc, start,
                    SharedMeta.Core.Diagnostics.MetaCallErrorKinds.Exception);
                throw;
            }
            ReportCall(context, SharedMeta.Core.Diagnostics.MetaCallOps.Rpc, start,
                sessionOp.HasError ? SharedMeta.Core.Diagnostics.MetaCallErrorKinds.ProviderError : null);
            return sessionOp;
        }

        private bool InSnapshot(SessionOp sessionOp)
            => _dispatcher.IsInSnapshot(_entityId, _stateTypeName ?? "", sessionOp.EntitySequenceNumber);

        private static string CallFailedMessage(SessionOp sessionOp)
        {
            var callId = SharedMeta.Core.Diagnostics.MetaCallContext.Current?.CallId;
            return string.IsNullOrEmpty(callId)
                ? $"RPC call failed: {sessionOp.ErrorMessage}"
                : $"RPC call failed: {sessionOp.ErrorMessage} (call={callId})";
        }

        private void ReportCall(SharedMeta.Core.Diagnostics.MetaCallContext? context, string op, long startTimestamp, string? errorKind)
        {
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * 1000.0
                               / System.Diagnostics.Stopwatch.Frequency;
            var result = errorKind == null
                ? SharedMeta.Core.Diagnostics.MetaCallResults.Success
                : SharedMeta.Core.Diagnostics.MetaCallResults.Error;
#if SHAREDMETA_CLIENT_TELEMETRY
            // Round-trip histogram is for calls that have a round trip — a signal's "duration"
            // is only the hand-off to the transport.
            if (op == SharedMeta.Core.Diagnostics.MetaCallOps.Rpc && SharedMeta.Client.Telemetry.SharedMetaClientMeters.RpcDuration.Enabled)
            {
                var methodTag = Telemetry?.MethodMetrics == false ? "_other" : context?.Method ?? "_unknown";
                // TagList: four tags would otherwise take the params-array overload, one array per call.
                var tags = new System.Diagnostics.TagList
                {
                    { "service", context?.Service ?? "_unknown" },
                    { "method", methodTag },
                    { "mode", context?.Mode ?? "_unknown" },
                    { "result", result },
                };
                SharedMeta.Client.Telemetry.SharedMetaClientMeters.RpcDuration.Record(elapsedMs, in tags);
            }
#endif
            var observer = Telemetry?.CallObserver;
            if (observer == null) return;
            try
            {
                observer.OnCallCompleted(new SharedMeta.Core.Diagnostics.MetaCallInfo
                {
                    CallId = context?.CallId ?? "",
                    Op = op,
                    Service = context?.Service,
                    Method = context?.Method,
                    Mode = context?.Mode,
                    EntityId = _entityId,
                    StateType = _stateTypeName,
                    Result = result,
                    ErrorKind = errorKind,
                    DurationMs = elapsedMs,
                });
            }
            catch (Exception ex)
            {
                SharedMeta.Core.Logging.MetaLog.Warning($"[Telemetry] Call observer failed: {ex.Message}");
            }
        }

        public Task<CallResponse<T>> CallAsync<T>(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
            => CallAsync<T>(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags, CancellationToken.None);

        public async Task<CallResponse<T>> CallAsync<T>(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
        {
            ThrowIfDisposed(methodId);

            // 0.24.0+ RpcCall no longer carries ServiceName/MethodName/MethodVersion — only
            // MethodId addresses the dispatch. ServiceName/methodName/methodVersion are still
            // accepted here for signature symmetry with older generated callers and used by
            // ClientDispatcher to keep RpcCallRequest's diagnostic fields populated; they
            // do not travel inside RpcCall anymore.
            var call = new RpcCall
            {
                MethodId = methodId,
                Payload = args,
                CallerId = PlayerId,
                IsCrossOptimistic = isCrossOptimistic,
                ServerTimeTicks = serverTimeTicks,
                Debug = debug
            };

            var sessionOp = await SendTrackedAsync(call, flags, cancellationToken);

            if (sessionOp.HasError)
            {
                RaiseStateResyncFromFailedCall(sessionOp);
                throw new InvalidOperationException(CallFailedMessage(sessionOp));
            }

            // Already applied: nothing ran, so there is no op to read and nothing to compare.
            if (sessionOp.AlreadyApplied)
                return new CallResponse<T> { SkipDesyncChecks = true };

            var op = UnpackOp(sessionOp);
            TranslateTriggerMethodIds(op.Triggers);
            T result = default!;
            var resultBytes = op.ResultBytes;
            if (!resultBytes.IsEmpty)
            {
                result = _serializer.Unpack<T>(resultBytes);
            }

            return new CallResponse<T>
            {
                Result = result,
                ReplayContext = op.ReplayPayload.ToArray(),
                TriggerOperations = op.Triggers,
                CrossEntityOperations = TranslateCrossEntityMethodIds(sessionOp.CrossEntityOperations),
                ServerTimeTicks = op.ServerTimeTicks,
                RandomScrollDelta = op.RandomScrollDelta,
                NamedRandomScrollDeltas = op.NamedRandomScrollDeltas,
                PatchBytes = op.PatchBytes.IsEmpty ? null : op.PatchBytes.ToArray(),
                StateBytes = op.StateBytes.IsEmpty ? null : op.StateBytes.ToArray(),
                DeepDesyncCrc = op.DeepDesyncCrc,
                ExecutedConfigVersions = op.ExecutedConfigVersions,
                ContainedInSnapshot = InSnapshot(sessionOp),
                Debug = op.Debug,
                SkipDesyncChecks = sessionOp.SkipDesyncChecks,
            };
        }

        public Task<VoidCallResponse> CallVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
            => CallVoidAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags, CancellationToken.None);

        public Task<VoidCallResponse> CallVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
            => SendVoidAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags, cancellationToken, crossCalls: null);

        public Task<VoidCallResponse> CallCrossOptimisticVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, System.Collections.Generic.IReadOnlyList<CrossEntityLocalResult> crossCalls, long serverTimeTicks, RpcCallFlags flags)
            => SendVoidAsync(methodId, args, isCrossOptimistic: true, serverTimeTicks, debug: null, flags, CancellationToken.None, crossCalls);

        private async Task<VoidCallResponse> SendVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken,
            System.Collections.Generic.IReadOnlyList<CrossEntityLocalResult>? crossCalls)
        {
            ThrowIfDisposed(methodId);

            var call = new RpcCall
            {
                MethodId = methodId,
                Payload = args,
                CallerId = PlayerId,
                IsCrossOptimistic = isCrossOptimistic,
                ServerTimeTicks = serverTimeTicks,
                Debug = debug
            };

            var sessionOp = await SendTrackedAsync(call, flags, cancellationToken, crossCalls);

            if (sessionOp.HasError)
            {
                RaiseStateResyncFromFailedCall(sessionOp);
                throw new InvalidOperationException(CallFailedMessage(sessionOp));
            }

            // Already applied: nothing ran, so there is no op to read and nothing to compare.
            if (sessionOp.AlreadyApplied)
                return new VoidCallResponse { SkipDesyncChecks = true };

            var op = UnpackOp(sessionOp);
            TranslateTriggerMethodIds(op.Triggers);
            return new VoidCallResponse
            {
                ReplayContext = op.ReplayPayload.ToArray(),
                TriggerOperations = op.Triggers,
                CrossEntityOperations = TranslateCrossEntityMethodIds(sessionOp.CrossEntityOperations),
                ServerTimeTicks = op.ServerTimeTicks,
                RandomScrollDelta = op.RandomScrollDelta,
                NamedRandomScrollDeltas = op.NamedRandomScrollDeltas,
                PatchBytes = op.PatchBytes.IsEmpty ? null : op.PatchBytes.ToArray(),
                StateBytes = op.StateBytes.IsEmpty ? null : op.StateBytes.ToArray(),
                DeepDesyncCrc = op.DeepDesyncCrc,
                ExecutedConfigVersions = op.ExecutedConfigVersions,
                ContainedInSnapshot = InSnapshot(sessionOp),
                Debug = op.Debug,
                SkipDesyncChecks = sessionOp.SkipDesyncChecks,
            };
        }

        public Task<ByteCallResponse> CallBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
            => CallBytesAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags, CancellationToken.None);

        public Task<ByteCallResponse> CallBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken)
            => SendBytesAsync(methodId, args, isCrossOptimistic, serverTimeTicks, debug, flags, cancellationToken, crossCalls: null);

        public Task<ByteCallResponse> CallCrossOptimisticBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, System.Collections.Generic.IReadOnlyList<CrossEntityLocalResult> crossCalls, long serverTimeTicks, RpcCallFlags flags)
            => SendBytesAsync(methodId, args, isCrossOptimistic: true, serverTimeTicks, debug: null, flags, CancellationToken.None, crossCalls);

        private async Task<ByteCallResponse> SendBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic, long serverTimeTicks, PayloadDebug? debug, RpcCallFlags flags, CancellationToken cancellationToken,
            System.Collections.Generic.IReadOnlyList<CrossEntityLocalResult>? crossCalls)
        {
            ThrowIfDisposed(methodId);

            var call = new RpcCall
            {
                MethodId = methodId,
                Payload = args,
                CallerId = PlayerId,
                IsCrossOptimistic = isCrossOptimistic,
                ServerTimeTicks = serverTimeTicks,
                Debug = debug
            };

            var sessionOp = await SendTrackedAsync(call, flags, cancellationToken, crossCalls);

            if (sessionOp.HasError)
            {
                RaiseStateResyncFromFailedCall(sessionOp);
                throw new InvalidOperationException(CallFailedMessage(sessionOp));
            }

            // Already applied: nothing ran, so there is no op to read and nothing to compare.
            if (sessionOp.AlreadyApplied)
                return new ByteCallResponse { SkipDesyncChecks = true };

            var op = UnpackOp(sessionOp);
            TranslateTriggerMethodIds(op.Triggers);
            return new ByteCallResponse
            {
                ResultBytes = op.ResultBytes.ToArray(),
                ReplayContext = op.ReplayPayload.ToArray(),
                TriggerOperations = op.Triggers,
                CrossEntityOperations = TranslateCrossEntityMethodIds(sessionOp.CrossEntityOperations),
                ServerTimeTicks = op.ServerTimeTicks,
                RandomScrollDelta = op.RandomScrollDelta,
                NamedRandomScrollDeltas = op.NamedRandomScrollDeltas,
                PatchBytes = op.PatchBytes.IsEmpty ? null : op.PatchBytes.ToArray(),
                StateBytes = op.StateBytes.IsEmpty ? null : op.StateBytes.ToArray(),
                DeepDesyncCrc = op.DeepDesyncCrc,
                ExecutedConfigVersions = op.ExecutedConfigVersions,
                ContainedInSnapshot = InSnapshot(sessionOp),
                Debug = op.Debug,
                SkipDesyncChecks = sessionOp.SkipDesyncChecks,
            };
        }

        /// <summary>
        /// Fire a signal through the underlying connection — no RequestId, no dispatcher tracking,
        /// no auto-retry. Completes as soon as the connection hands the message off.
        /// Server-side errors are never reported back.
        /// </summary>
        public ValueTask SendSignalAsync(ushort methodId, ReadOnlyMemory<byte> args)
        {
            ThrowIfDisposed(methodId);

            var context = SharedMeta.Core.Diagnostics.MetaCallContext.Current;
            var request = new SignalCallRequest
            {
                EntityId = _entityId,
                MethodId = methodId,
                Payload = args,
                TraceParent = _dispatcher.SupportsTraceContext ? context?.Trace.ToTraceParent() : null,
            };

            // Fire-and-forget at the dispatcher level too — we do NOT await the Task here.
            // Returning a completed ValueTask mirrors the "signal leaves immediately" contract;
            // the actual wire-send runs on the continuation scheduled by SignalCallAsync.
            // Errors from the transport layer are logged by IConnection implementations if at all.
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _ = _dispatcher.Connection.SignalCallAsync(request);
            if (Telemetry?.CallObserver != null)
                ReportCall(context, SharedMeta.Core.Diagnostics.MetaCallOps.Signal, start, null);
            return default;
        }

        public async Task<DesyncReportResponse?> SendDesyncReportAsync(DesyncReportRequest request)
        {
#if SHAREDMETA_CLIENT_TELEMETRY
            var kind = (DesyncMismatchKind)request.MismatchKind;
            var methodTag = Telemetry?.MethodMetrics == false ? "_other" : request.MethodName;
            void Count(string k) => SharedMeta.Client.Telemetry.SharedMetaClientMeters.DesyncDetected.Add(1,
                new System.Collections.Generic.KeyValuePair<string, object?>("service", request.ServiceName),
                new System.Collections.Generic.KeyValuePair<string, object?>("method", methodTag),
                new System.Collections.Generic.KeyValuePair<string, object?>("kind", k));
            if ((kind & DesyncMismatchKind.Patch) != 0 || kind == DesyncMismatchKind.None) Count("patch_crc");
            if ((kind & DesyncMismatchKind.Result) != 0) Count("result");
            if ((kind & DesyncMismatchKind.Random) != 0) Count("optimistic_random");
#endif
            var metrics = Metrics;
            if (metrics != null)
            {
                var mismatch = (DesyncMismatchKind)request.MismatchKind;
                if ((mismatch & DesyncMismatchKind.Patch) != 0 || mismatch == DesyncMismatchKind.None) metrics.OnDesync("patch_crc");
                if ((mismatch & DesyncMismatchKind.Result) != 0) metrics.OnDesync("result");
                if ((mismatch & DesyncMismatchKind.Random) != 0) metrics.OnDesync("optimistic_random");
            }
            try
            {
                SharedMeta.Core.Logging.MetaLog.Debug($"[Desync] Sending report: {request.ServiceName}.{request.MethodName} entity={request.EntityId} clientPatch={request.ClientPatchBytes?.Length ?? 0}B" +
                    (request.TraceParent != null && SharedMeta.Core.Diagnostics.MetaTraceContext.TryParse(request.TraceParent, out var t) ? $" call={t.TraceIdHex}" : ""));
                var response = await _dispatcher.Connection.SendDesyncReportAsync(request);
                SharedMeta.Core.Logging.MetaLog.Debug($"[Desync] Server response: status={response?.Status} error={response?.Error}");
                return response;
            }
            catch (Exception ex)
            {
                SharedMeta.Core.Logging.MetaLog.Error($"[Desync] SendDesyncReportAsync failed: {ex.Message}", ex);
                return null;
            }
        }

        public void SuppressBroadcasts()
        {
            _dispatcher.SuppressBroadcasts();
        }

        public void ResumeBroadcasts()
        {
            _dispatcher.ResumeBroadcasts();
        }

        public void Dispose()
        {
            _disposed = true;
            _broadcastSubscription?.Dispose();
            _broadcastSubscription = null;
            _dispatcher.Connection.OnDisconnected -= HandleDisconnected;
        }
    }

    /// <summary>
    /// Observes the send an Optimistic / CrossOptimistic call leaves running behind it.
    /// <para>
    /// Those modes apply the mutation locally and return before the wire call finishes, so a
    /// failed send cannot be thrown back at anyone. It must not vanish either: the client is then
    /// holding a mutation the server never saw, and stays wrong until it re-subscribes. Nothing
    /// observed the task's fault before, which also meant the exception surfaced later — if at all
    /// — as an UnobservedTaskException with no service or method attached.
    /// </para>
    /// </summary>
    public static class OptimisticSend
    {
        /// <summary>No-op unless <paramref name="sendTask"/> actually faulted.</summary>
        public static void ReportIfFailed(Task sendTask, string serviceName, string methodAlias)
        {
            if (sendTask == null || !sendTask.IsFaulted) return;

            // Reading Exception is also what marks the fault observed.
            var ex = sendTask.Exception?.GetBaseException();
            if (ex == null) return;

            // The continuation runs on the call's captured execution context, so the call id is still current.
            var callId = SharedMeta.Core.Diagnostics.MetaCallContext.Current?.CallId;
            SharedMeta.Core.Logging.MetaLog.Error(
                $"[Optimistic] {serviceName}.{methodAlias} applied locally but the send failed — " +
                $"this client now diverges from the server until the entity is re-subscribed: {ex.Message}" +
                (string.IsNullOrEmpty(callId) ? "" : $" (call={callId})"),
                ex);
        }

        /// <summary>
        /// Compares what nested cross-entity calls returned in the client's CrossOptimistic pass with
        /// what the server recorded for them, and reports each divergence. Returns the mismatch count.
        /// </summary>
        /// <remarks>
        /// Pairing is by order and (target entity, method id), not by index: the client records only
        /// calls it executed locally — a call to an entity it is not subscribed to returns default
        /// without a record — while the server lists every call. A local call with no server
        /// counterpart means the two sides took different branches and counts as a mismatch.
        /// Comparison is on bytes packed by the declared result type, the form the server shipped,
        /// so DTO results without a value <c>Equals</c> and null results compare correctly. Void
        /// calls have nothing to compare.
        /// </remarks>
        public static int CompareCrossEntityResults(
            string serviceName,
            string methodAlias,
            System.Collections.Generic.List<CrossEntityOperationInfo>? serverOps,
            System.Collections.Generic.List<CrossEntityLocalResult>? localResults,
            IMetaSerializer serializer,
            SharedMeta.Core.Diagnostics.IDesyncDiagnostics? diagnostics)
        {
            if (localResults == null || localResults.Count == 0) return 0;
            serverOps ??= new System.Collections.Generic.List<CrossEntityOperationInfo>();

            int mismatches = 0, s = 0;
            foreach (var local in localResults)
            {
                var match = s;
                while (match < serverOps.Count
                       && (serverOps[match].EntityId != local.EntityId || serverOps[match].MethodId != local.MethodId))
                    match++;

                if (match == serverOps.Count)
                {
                    mismatches++;
                    diagnostics?.OnCrossEntityResultMismatch(serviceName, methodAlias, local.EntityId, local.MethodId, System.Array.Empty<byte>(), local.ResultBytes);
                    SharedMeta.Core.Logging.MetaLog.Error(
                        $"[Desync] {serviceName}.{methodAlias}: cross-entity call {local.ServiceName}.{local.MethodName} on '{local.EntityId}' " +
                        "ran locally but the server made no matching call.");
                    continue;
                }

                var server = serverOps[match];
                s = match + 1;

                diagnostics?.OnCrossEntityResult(server.EntityId, server.MethodId,
                    server.ResultBytes.IsEmpty ? null : server.ResultBytes.ToArray());

                if (local.ResultType == null) continue;
                if (local.ResultBytes.AsSpan().SequenceEqual(server.ResultBytes.Span)) continue;

                mismatches++;
                var serverArray = server.ResultBytes.ToArray();
                diagnostics?.OnCrossEntityResultMismatch(serviceName, methodAlias, server.EntityId, server.MethodId, serverArray, local.ResultBytes);
                SharedMeta.Core.Logging.MetaLog.Error(
                    $"[Desync] {serviceName}.{methodAlias}: cross-entity call {local.ServiceName}.{local.MethodName} on '{local.EntityId}' " +
                    $"returned a different value locally ({local.ResultBytes.Length} bytes) than on the server ({serverArray.Length} bytes).");
            }
            return mismatches;
        }
    }
}
