using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Network;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Patch;
using SharedMeta.Core.Random;
using SharedMeta.Core.Transport;
using SharedMeta.Server;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Memory;

namespace SharedMeta.Server.Core;

/// <summary>
/// Base class for generated MetaProvider implementations.
/// Provides common functionality for handling RPC calls and external events.
/// </summary>
public abstract class MetaProviderBase<TState> : IMetaProvider<TState>, SharedMeta.Server.Core.Diagnostics.IMetaCallTapTarget
    where TState : class, ISharedState, new()
{
    protected IMetaProviderContext Context { get; private set; } = null!;
    protected TState State { get; private set; } = null!;
    protected ServerMetaContext<TState>? MetaContext { get; private set; }
    protected ILogger Logger { get; private set; } = NullLogger.Instance;

    // Thin wrapper exposing ProviderCallError logging to generated code in user assemblies
    // (the underlying Log extension is internal to SharedMeta.Server.Core).
    // 0.24.0+ Keyed by ushort methodId — generated overrides log with the wire id only,
    // no name plumbing on the failure path.
    protected void LogProviderCallError(Exception ex, ushort methodId)
        => Logger.ProviderCallError(ex, methodId);

    private MetaRandom _serverRandom = null!;
    private MetaRandom _optimisticRandom = null!;
    private MetaRandom[] _namedRandoms = System.Array.Empty<MetaRandom>();
    private IMetaRandom[]? _namedRandomsView;

    // ── Pooled MetaOperation instances ─────────────────────────────────────────
    // Reused across HandleCallAsync invocations so MetaOperation does not allocate
    // per RPC. The instances live for the grain's lifetime; serialized bytes are
    // the only thing that leaves the grain. Triggers use a growing list of pooled
    // MetaOperation instances — high-water-mark across a session's worst-case
    // trigger fan-out.
    private readonly MetaOperation _pooledResponseOp = new();
    private readonly MetaOperation _pooledBroadcastOp = new();
    private readonly List<MetaOperation> _triggerOpPool = new();
    private readonly List<MetaOperation> _pooledTriggerSlice = new();   // reused holder

    private static void ResetMetaOperation(MetaOperation op)
    {
        op.MethodId = 0;
        op.Payload = null;
        op.CallerId = null;
        op.ResultBytes = null;
        op.ReplayPayload = null;
        op.PatchBytes = null;
        op.StateBytes = null;
        op.RandomScrollDelta = 0;
        op.NamedRandomScrollDeltas = null;
        op.ServerTimeTicks = 0;
        op.ExecutedConfigVersions = null;
        op.DeepDesyncCrc = null;
        op.Error = null;
        op.Debug = null;
        op.Triggers = null;
    }

    private MetaOperation RentTriggerOp(int index)
    {
        while (_triggerOpPool.Count <= index)
            _triggerOpPool.Add(new MetaOperation());
        var op = _triggerOpPool[index];
        ResetMetaOperation(op);
        return op;
    }

    // patch: true  → blank every trigger's PatchBytes (replay variant).
    // patch: false → blank ReplayPayload of the triggers that carry a patch (patch variant).
    private void StashTriggerPayloads(List<MetaOperation> triggers, bool patch)
    {
        _stashedTriggerPayloads.Clear();
        foreach (var t in triggers)
        {
            if (patch)
            {
                _stashedTriggerPayloads.Add(t.PatchBytes);
                t.PatchBytes = default;
            }
            else
            {
                _stashedTriggerPayloads.Add(t.ReplayPayload);
                if (!t.PatchBytes.IsEmpty) t.ReplayPayload = default;
            }
        }
    }

    private void RestoreTriggerPayloads(List<MetaOperation> triggers, bool patch)
    {
        for (int i = 0; i < triggers.Count; i++)
        {
            if (patch) triggers[i].PatchBytes = _stashedTriggerPayloads[i];
            else triggers[i].ReplayPayload = _stashedTriggerPayloads[i];
        }
        _stashedTriggerPayloads.Clear();
    }

    /// <summary>
    /// Framework refusals thrown before a method body runs — the entity's state is untouched.
    /// </summary>
    internal static bool IsRejection(Exception ex)
        => ex is MetaPermissionDeniedException || ex is MetaNotClientCallableException;

    // Terminal-output serialization for EntityCallResult.OpBytes / EntityBroadcast.OpBytes —
    // crosses the Orleans grain boundary, so call PackForExternalUsage which encodes "this
    // result outlives the current grain method" as an explicit method choice (no scratch).
    private static ReadOnlyMemory<byte> PackBytes(IMetaSerializer serializer, MetaOperation op)
    {
        return serializer.PackForExternalUsage(op);
    }

    private byte[]? _emptyPatchBytes;

    /// <summary>A patch root with no changes: applying it does nothing, unlike "no patch", which means replay.</summary>
    private byte[] EmptyPatchBytes => _emptyPatchBytes ??= PatchCodec.Encode(new PatchNode(-1));

    /// <summary>
    /// Service resolver for dependency injection (e.g., IRandomService).
    /// Set via constructor or before Initialize is called.
    /// </summary>
    public Func<Type, object>? ServiceResolver { get; set; }

    /// <summary>
    /// Resolver for optional infrastructure: returns null when the service is not registered,
    /// instead of throwing like <see cref="ServiceResolver"/>. Set before Initialize is called.
    /// </summary>
    public Func<Type, object?>? OptionalServiceResolver { get; set; }

    /// <summary>
    /// Handler for cross-entity calls (when a service calls another entity).
    /// Returns CrossEntityCallInfo with EntitySequenceNumber and ResultBytes.
    /// The last <c>ushort</c> argument is the server-side global <c>MethodId</c> stamped
    /// by the recorder (<c>0</c> = legacy / unknown, the target grain resolves from strings).
    /// Set via constructor or before Initialize is called.
    /// </summary>
    public EntityCallHandler? EntityCallHandler { get; set; }

    /// <summary>
    /// Handler for read-only cross-entity calls to Query methods. Null falls back to
    /// <see cref="EntityCallHandler"/> (a full call).
    /// </summary>
    public EntityCallHandler? EntityQueryHandler { get; set; }

    // Fire-and-forget cross-entity dispatch for [MetaMethod(Mode = ExecutionMode.Notification)]
    // — routes through Orleans [OneWay] so the source doesn't wait for the receiver's reply,
    // but the returned Task DOES await send-flush so the source can sequence subsequent work.
    // Same MethodId semantics as EntityCallHandler. Caller is responsible for ensuring the
    // underlying byte storage outlives the target's wire-serialization (see CallEntityOneWay
    // docstring).
    public EntityCallOneWayHandler? EntityCallOneWayHandler { get; set; }

    /// <summary>
    /// Handler for read-only cross-entity state access.
    /// Returns serialized state bytes of the target entity, or null if not found.
    /// Set via constructor or before Initialize is called.
    /// </summary>
    public EntityStateHandler? EntityStateHandler { get; set; }

    /// <summary>
    /// 0.24.0+ Server-side signature for reverse <c>MethodId → ServerMethodEntry</c> lookup.
    /// Wired by <c>EntityGrain</c> from DI. Provider uses this to populate
    /// <c>MetaOperation.ServiceName/MethodName/MethodVersion</c> on the outgoing response/broadcast
    /// (those strings are still on the wire for clients that haven't migrated) and to surface
    /// service/method names in logs and migration policy lookups now that <c>RpcCall</c> only
    /// carries the ushort id.
    /// </summary>
    public SharedMeta.Core.Transport.MetaServerSignature? ServerSignature { get; set; }

    /// <summary>
    /// Resolve a server-side MethodId to <c>(ServiceName, Alias, Version)</c>. Returns
    /// empty strings when no signature is wired — callers must tolerate that, since
    /// pre-0.24 paths still pass MethodId=0 / no-signature builds.
    /// </summary>
    protected (string ServiceName, string MethodName, int MethodVersion) ResolveMethodNames(ushort methodId)
    {
        var entry = ServerSignature?.GetMethodEntry(methodId);
        return entry == null
            ? ("", "", 0)
            : (entry.ServiceName, entry.Alias, entry.Version);
    }

    /// <summary>
    /// Handler for mid-method state persistence.
    /// Set by EntityGrain to enable Context.SaveStateAsync() from service methods.
    /// </summary>
    public Func<Task>? SaveStateHandler { get; set; }

    /// <summary>
    /// Whether some subscriber must take a method as a patch. Set by EntityGrain; asked per
    /// trigger, because triggers are known only after the triggering body ran.
    /// </summary>
    internal Func<ushort, bool>? TriggerForcePatchQuery { get; set; }

    /// <summary>
    /// Triggers of the last call that were patch-tracked only because a subscriber needs them
    /// as patches (the triggering method itself did not need it). Valid until the next call.
    /// </summary>
    internal IReadOnlyList<ushort> FanOutPatchedTriggerIds => _fanOutPatchedTriggerIds;
    private readonly List<ushort> _fanOutPatchedTriggerIds = new();
    private readonly List<ReadOnlyMemory<byte>> _stashedTriggerPayloads = new();

    /// <summary>
    /// Server-side execution mode provider. Determines per-method execution mode.
    /// Set via DI to enable runtime mode switching (e.g., switching to ServerPatch).
    /// </summary>
    public IExecutionModeProvider? ExecutionModeProvider { get; set; }

    /// <summary>
    /// Who gets deep desync detection. Set by EntityGrain from EntityGrainOptions.
    /// When a call resolves to active, the patch tree built for it is hashed (FNV-1a) and the CRC
    /// travels to the client, which compares it against the same hash of its own execution.
    /// </summary>
    public DeepDesyncMode DeepDesyncMode { get; set; } = DeepDesyncMode.PerPlayer;

    /// <summary>
    /// Whether deep desync is active for this particular call.
    /// <c>Off</c> outranks the caller's request rather than being OR-ed with it — otherwise a
    /// client could switch CRC computation back on against the operator's kill switch.
    /// </summary>
    private bool IsDeepDesyncActive(RpcCall call) => DeepDesyncMode switch
    {
        DeepDesyncMode.Off => false,
        DeepDesyncMode.Forced => true,
        _ => call.DeepDesyncActive
    };

    public virtual void Initialize(IMetaProviderContext context, TState state,
        byte[]? serverRandomBytes = null, byte[]? optimisticRandomBytes = null)
    {
        Context = context;
        State = state;
        Logger = context.Logger ?? NullLogger.Instance;
        MetaContext = new ServerMetaContext<TState>(state, context.Serializer);
        MetaContext.EntityId = context.EntityId;
        MetaContext.Log = context.Logger != null
            ? new EntityLogger(context.Logger, context.EntityId)
            : NullLogger.Instance;
        MetaContext.ServiceResolver = ServiceResolver;
        MetaContext.EntityCallHandler = EntityCallHandler;
        MetaContext.EntityQueryHandler = EntityQueryHandler;
        MetaContext.EntityCallOneWayHandler = EntityCallOneWayHandler;
        MetaContext.EntityStateHandler = EntityStateHandler;
        MetaContext.SaveStateHandler = SaveStateHandler;
        MetaContext.ServerServiceTap = CallTap as SharedMeta.Core.Diagnostics.IServerServiceCallTap;
        // Sibling-service resolver: generated cross-entity accessors detect self-targeted
        // calls and dispatch directly on the cached sibling impl — no serialization, no
        // grain RPC, no re-entrancy deadlock.
        MetaContext.SiblingServiceResolver = ResolveSiblingByType;

        // Initialize deterministic randoms. Seed string only matters for FRESH entities
        // (no persisted bytes). Once persisted, MetaRandom restores its full internal state
        // and the seed is never consulted again — and clients receive the persisted bytes
        // via SubscribeResponse, so the seed is never sent over the wire either.
        _serverRandom = DeserializeOrCreateRandom(context.Serializer, serverRandomBytes, CreateFreshRandomSeed("server"));
        _optimisticRandom = DeserializeOrCreateRandom(context.Serializer, optimisticRandomBytes, CreateFreshRandomSeed("optimistic"));

        // Initialize named randoms from descriptors (+ persisted bytes, if any)
        InitializeNamedRandoms(context);

        // Hook for subclass initialization
        OnInitialize(context.Logger);
    }

    /// <summary>
    /// Returns the seed string for a fresh random stream — invoked only when no persisted
    /// bytes exist for that stream (first activation of this entity, or a stream slot whose
    /// <see cref="NamedRandomDescriptor"/> name shifted positionally).
    /// <para>
    /// The seed is consumed locally by <c>MetaRandom.FromString</c> on the server and never
    /// transmitted to the client — once the random advances and the entity persists, the
    /// internal state (s0/s1/s2/s3 + ScrollId) is what flows over the wire on subscribe.
    /// </para>
    /// <para>
    /// Default: deterministic <c>"{entityId}:{streamName}"</c> — same entityId always
    /// produces the same stream, useful for reproducible tests. Override to mix in a
    /// non-deterministic component (e.g. <c>DateTime.UtcNow.Ticks</c>, <c>Random.Shared</c>)
    /// when you want fresh entities recreated under the same id (profile reset, generated
    /// expedition recycled) to produce different streams.
    /// </para>
    /// <para>
    /// <b>Replay safety:</b> overriding this with non-deterministic entropy is safe — the
    /// resulting random state is captured in the entity snapshot the client receives on
    /// subscribe, so client-side replay/optimistic execution sees the same advanced state
    /// the server has, without ever needing to reconstruct the seed.
    /// </para>
    /// <para>
    /// <c>[NamedRandom(Seed = "literal")]</c> bypasses this method — that attribute is the
    /// explicit "pin to a fixed seed" override.
    /// </para>
    /// </summary>
    /// <param name="streamName">
    /// <c>"server"</c> for <see cref="ServerMetaContext{TState}.ServerRandom"/>,
    /// <c>"optimistic"</c> for <see cref="MetaContext.Random"/>,
    /// or the <see cref="NamedRandomAttribute.Name"/> of a <c>[NamedRandom]</c> stream.
    /// </param>
    protected virtual string CreateFreshRandomSeed(string streamName)
        => FreshRandomSeedFactory?.Invoke(Context.EntityId, streamName)
           ?? (Context.EntityId + ":" + streamName);

    /// <summary>
    /// Optional seed factory wired by EntityGrain from
    /// <see cref="SharedMeta.Server.Core.Grains.EntityGrainOptions.FreshRandomSeedFactory"/>.
    /// Read by the default <see cref="CreateFreshRandomSeed"/> implementation; ignored when
    /// a derived class overrides that method directly.
    /// </summary>
    public System.Func<string, string, string>? FreshRandomSeedFactory { get; set; }

    private static MetaRandom DeserializeOrCreateRandom(IMetaSerializer serializer, byte[]? bytes, string seed)
    {
        if (bytes != null && bytes.Length > 0)
            return serializer.Unpack<MetaRandom>(bytes);
        return MetaRandom.FromString(seed);
    }

    /// <summary>
    /// Descriptors for named randoms declared via [NamedRandom] on the state.
    /// Overridden by the generated provider. Positional — index is stable across activations.
    /// </summary>
    protected virtual IReadOnlyList<NamedRandomDescriptor> NamedRandomDescriptors
        => System.Array.Empty<NamedRandomDescriptor>();

    private void InitializeNamedRandoms(IMetaProviderContext context)
    {
        var descriptors = NamedRandomDescriptors;
        if (descriptors.Count == 0)
        {
            _namedRandoms = System.Array.Empty<MetaRandom>();
            _namedRandomsView = null;
            return;
        }

        MetaRandom[]? persisted = null;
        var bytes = context.NamedRandomsBytes;
        if (bytes != null && bytes.Length > 0)
        {
            // Stored as positional array; treat mismatched length as a code change → reseed missing slots.
            persisted = context.Serializer.Unpack<MetaRandom[]>(bytes);
        }

        _namedRandoms = new MetaRandom[descriptors.Count];
        for (int i = 0; i < descriptors.Count; i++)
        {
            if (persisted != null && i < persisted.Length && persisted[i] != null)
            {
                _namedRandoms[i] = persisted[i];
            }
            else
            {
                var d = descriptors[i];
                // SeedOverride from [NamedRandom(Seed = "...")] is a literal pin and bypasses
                // the user hook by design — that attribute exists specifically so the user
                // can lock a stream to a fixed seed across all entities.
                var seed = d.SeedOverride ?? CreateFreshRandomSeed(d.Name);
                _namedRandoms[i] = MetaRandom.FromString(seed);
            }
        }

        _namedRandomsView = new IMetaRandom[_namedRandoms.Length];
        for (int i = 0; i < _namedRandoms.Length; i++)
            _namedRandomsView[i] = _namedRandoms[i];
    }

    // ── Named random scroll-delta pool ────────────────────────────────────
    // Both the capture-snapshot (before-image) and the compute-deltas result are
    // exactly _namedRandoms.Length longs. We pool them via a single Stack so both
    // are reclaimed and reused across calls. Snapshots are short-lived (Capture →
    // Compute) and returned synchronously inside ComputeNamedScrollDeltas; deltas
    // are long-lived (referenced from MetaOperation.NamedRandomScrollDeltas through
    // serialization) and stashed in _pendingDeltasReturns, flushed at the next
    // HandleCallAsync entry once the wire snapshot has been emitted.
    private readonly Stack<long[]> _namedScrollPool = new();
    private readonly List<long[]> _pendingDeltasReturns = new();

    private long[] RentNamedScrollArray()
    {
        return _namedScrollPool.TryPop(out var arr) ? arr : new long[_namedRandoms.Length];
    }

    private void ReturnNamedScrollArray(long[] arr)
    {
        if (arr.Length == _namedRandoms.Length) _namedScrollPool.Push(arr);
    }

    /// <summary>
    /// Return any scroll-delta arrays referenced by the previous call to the snapshot pool.
    /// Called at HandleCallAsync entry — by that point the previous call's wire frame has
    /// been serialized and shipped; the underlying arrays are no longer observed.
    /// </summary>
    private void FlushPendingNamedScrollReturns()
    {
        for (int i = 0; i < _pendingDeltasReturns.Count; i++)
            ReturnNamedScrollArray(_pendingDeltasReturns[i]);
        _pendingDeltasReturns.Clear();
    }

    // ── Intermediate scratch buffer ───────────────────────────────────────
    // Single growable byte[] used for ALL intermediate serializations within one
    // Handle*Async invocation (recorder replay, patch tree, state snapshot, per-trigger
    // replay/patch). Lifetime is provider/grain — the buffer is allocated once, grown
    // on-demand, and reused across calls. PooledPayloadRegistry is NOT involved: it stays
    // reserved exclusively for outgoing payloads that cross the grain boundary.
    //
    // Growth strategy: when a writer doesn't fit, it allocates a new byte[] and copies its
    // already-written bytes there; the pool's Buffer field is repointed. The OLD byte[]
    // is NOT explicitly freed — it stays alive through outstanding ROM references handed
    // out by earlier writers in the same call (GC reclaims it once those references fall
    // out of scope, typically at the next call's reset when the embedding response/
    // broadcast has been packed and shipped).
    private readonly ScratchBufferPool _scratchPool = new();
    // Single reusable writer for all intermediate slices within a grain call (replay tape,
    // patch tree, state snapshot, per-trigger replay/patch). Each call site does
    // _intermediateWriter.Reset() to re-arm onto the current pool tail; the previously
    // captured WrittenMemory snapshots stay valid (they're (array,start,length) value tuples).
    // Zero allocation per slice — single writer instance lives for the grain's lifetime.
    private readonly ScratchBufferWriter _intermediateWriter;

    protected MetaProviderBase()
    {
        _intermediateWriter = new ScratchBufferWriter(_scratchPool);
    }

    // ── Outgoing bytes ────────────────────────────────────────────────────
    // Filled by serialization paths inside HandleCallAsync; taken
    // by EntityGrain via TakeOutgoing* before wrapping into wire fields. Backed by GC byte[]
    // (fresh per RPC) — no refcount, no pool registry. The receiving grain holds the bytes
    // through Orleans [Immutable] share-by-reference until GC reclaims them.
    private ReadOnlyMemory<byte> _outgoingResponse;
    private ReadOnlyMemory<byte> _outgoingResult;
    private ReadOnlyMemory<byte> _outgoingBroadcastReplay;
    private ReadOnlyMemory<byte> _outgoingBroadcastPatch;

    public ReadOnlyMemory<byte> TakeOutgoingResponse()
    {
        var p = _outgoingResponse;
        _outgoingResponse = default;
        return p;
    }

    public ReadOnlyMemory<byte> TakeOutgoingResult()
    {
        var p = _outgoingResult;
        _outgoingResult = default;
        return p;
    }

    public ReadOnlyMemory<byte> TakeOutgoingBroadcastReplay()
    {
        var p = _outgoingBroadcastReplay;
        _outgoingBroadcastReplay = default;
        return p;
    }

    public ReadOnlyMemory<byte> TakeOutgoingBroadcastPatch()
    {
        var p = _outgoingBroadcastPatch;
        _outgoingBroadcastPatch = default;
        return p;
    }

    /// <summary>
    /// Snapshot current ScrollId of each named random. Returns null if no named randoms declared
    /// so callers can skip the work entirely.
    /// </summary>
    private long[]? CaptureNamedScrolls()
    {
        if (_namedRandoms.Length == 0) return null;
        var snap = RentNamedScrollArray();
        for (int i = 0; i < _namedRandoms.Length; i++)
            snap[i] = _namedRandoms[i].ScrollId;
        return snap;
    }

    /// <summary>
    /// Compute per-index deltas vs a previous snapshot. Returns null if all deltas are zero
    /// (no named random was advanced), so wire overhead stays at zero for the common case.
    /// </summary>
    private long[]? ComputeNamedScrollDeltas(long[]? before)
    {
        if (before == null || before.Length == 0) return null;
        long[]? deltas = null;
        for (int i = 0; i < before.Length; i++)
        {
            var d = _namedRandoms[i].ScrollId - before[i];
            if (d == 0) continue;
            if (deltas == null)
            {
                deltas = RentNamedScrollArray();
                // Pool arrays may carry stale data from a prior tenant — zero out so unused
                // indices don't surface as fake non-zero deltas in the wire frame.
                System.Array.Clear(deltas);
            }
            deltas[i] = d;
        }
        // Snapshot is consumed — pool it for the next Capture.
        ReturnNamedScrollArray(before);
        // Stash the deltas so the next HandleCallAsync entry reclaims it after the wire
        // snapshot has shipped (MetaOperation.NamedRandomScrollDeltas still references it
        // through serialization).
        if (deltas != null) _pendingDeltasReturns.Add(deltas);
        return deltas;
    }


    /// <summary>
    /// Override to perform additional initialization after context and state are set.
    /// </summary>
    protected virtual void OnInitialize(ILogger? logger) { }

    /// <summary>
    /// Dispatches a service method call by global method id. Implemented by generated code
    /// as a jump table on <see cref="ServerMethodEntry.GlobalIndex"/> (via
    /// <c>SharedMeta.Generated.GameMethodIds</c> constants). The version is encoded in
    /// the id, so no separate version parameter is needed.
    /// </summary>
    protected abstract ValueTask<DispatchResult> DispatchCall(ushort methodId, ReadOnlyMemory<byte> payload);

    // ── Call tap ────────────────────────────────────────────────────────────────
    // The generator routes DispatchCall / DispatchSignal / RunInitAsync through the Tap*
    // helpers only when the server project references a [MetaCallTapProvider] assembly;
    // otherwise none of this is reached. The fields below are plain assignments on paths
    // that already exist, so they cost nothing measurable when no tap is present.

    private static readonly string s_stateTypeName = typeof(TState).FullName ?? typeof(TState).Name;

    private SharedMeta.Server.Core.Diagnostics.IMetaCallTap? _callTap;

    /// <summary>Tap set by the hosting grain; null when the host registered none.</summary>
    public SharedMeta.Server.Core.Diagnostics.IMetaCallTap? CallTap
    {
        get => _callTap;
        set
        {
            _callTap = value;
            if (MetaContext != null)
                MetaContext.ServerServiceTap = value as SharedMeta.Core.Diagnostics.IServerServiceCallTap;
        }
    }

    /// <summary>True when the generated provider routes its dispatch through the tap.</summary>
    public virtual bool SupportsCallTap => false;

    /// <summary>
    /// Sets <see cref="CurrentEntitySequence"/> from the grain's persisted counter — at activation,
    /// and when a failed call rolls the counter back.
    /// </summary>
    public void SeedEntitySequence(long sequence) => CurrentEntitySequence = sequence;

    /// <summary>Kind of the dispatch about to run; set right before every <see cref="DispatchCall"/>.</summary>
    protected SharedMeta.Server.Core.Diagnostics.MetaDispatchKind DispatchKind { get; private set; }

    /// <summary>Sequence of the operation in progress, or of the last applied one between operations.</summary>
    public long CurrentEntitySequence { get; private set; }

    string SharedMeta.Server.Core.Diagnostics.IMetaCallTapTarget.EntityId => Context.EntityId;
    string SharedMeta.Server.Core.Diagnostics.IMetaCallTapTarget.StateTypeName => s_stateTypeName;
    object? SharedMeta.Server.Core.Diagnostics.IMetaCallTapTarget.TapState { get; set; }

    /// <summary>True when the tap wants this dispatch; generated code calls it before anything else.</summary>
    protected bool ShouldTap(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind kind, ushort methodId)
    {
        var tap = CallTap;
        if (tap is null || !tap.IsEnabled) return false;
        try { return tap.ShouldCapture(kind, methodId, Context.EntityId); }
        catch (Exception ex) { Logger.CallTapError(ex, "ShouldCapture", methodId); return false; }
    }

    /// <summary>
    /// Runs <paramref name="core"/> between tap Begin/End. Stays synchronous when the dispatch
    /// completes synchronously, so the sync-first dispatcher keeps its no-state-machine path.
    /// </summary>
    protected ValueTask<DispatchResult> TapDispatchCall(ushort methodId, ReadOnlyMemory<byte> payload,
        Func<ushort, ReadOnlyMemory<byte>, ValueTask<DispatchResult>> core)
    {
        var tap = CallTap!;
        var scope = TapBegin(tap, DispatchKind, methodId, payload);
        // Declined (or Begin failed): no End, and no async tail of ours around the dispatch.
        if (scope is null) return core(methodId, payload);
        ValueTask<DispatchResult> pending;
        try
        {
            pending = core(methodId, payload);
        }
        catch (Exception ex)
        {
            TapEndCall(tap, scope, methodId, default, ex);
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            // Read once and return a fresh ValueTask: a source-backed ValueTask may not be consumed twice.
            var result = pending.Result;
            TapEndCall(tap, scope, methodId, result.ResultBytes, null);
            return new ValueTask<DispatchResult>(result);
        }
        return AwaitTappedCall(tap, scope, methodId, pending);
    }

    private async ValueTask<DispatchResult> AwaitTappedCall(SharedMeta.Server.Core.Diagnostics.IMetaCallTap tap,
        object scope, ushort methodId, ValueTask<DispatchResult> pending)
    {
        DispatchResult result;
        try
        {
            result = await pending;
        }
        catch (Exception ex)
        {
            TapEndCall(tap, scope, methodId, default, ex);
            throw;
        }
        TapEndCall(tap, scope, methodId, result.ResultBytes, null);
        return result;
    }

    protected Task TapDispatchSignal(ushort methodId, ReadOnlyMemory<byte> payload,
        Func<ushort, ReadOnlyMemory<byte>, Task> core)
    {
        var tap = CallTap!;
        var scope = TapBegin(tap, SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Signal, methodId, payload);
        return scope is null ? core(methodId, payload) : RunTappedSignal(tap, scope, methodId, payload, core);
    }

    private async Task RunTappedSignal(SharedMeta.Server.Core.Diagnostics.IMetaCallTap tap, object scope,
        ushort methodId, ReadOnlyMemory<byte> payload, Func<ushort, ReadOnlyMemory<byte>, Task> core)
    {
        try
        {
            await core(methodId, payload);
        }
        catch (Exception ex)
        {
            try { tap.EndSignal(scope, ex); } catch (Exception tapEx) { Logger.CallTapError(tapEx, "EndSignal", methodId); }
            throw;
        }
        try { tap.EndSignal(scope, null); } catch (Exception tapEx) { Logger.CallTapError(tapEx, "EndSignal", methodId); }
    }

    protected Task<int> TapRunInit(int currentVersion, Func<int, Task<int>> core)
    {
        var tap = CallTap!;
        var scope = TapBegin(tap, SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Init, 0, default);
        return scope is null ? core(currentVersion) : RunTappedInit(tap, scope, currentVersion, core);
    }

    private async Task<int> RunTappedInit(SharedMeta.Server.Core.Diagnostics.IMetaCallTap tap, object scope,
        int currentVersion, Func<int, Task<int>> core)
    {
        int newVersion;
        try
        {
            newVersion = await core(currentVersion);
        }
        catch (Exception ex)
        {
            try { tap.EndInit(scope, currentVersion, currentVersion, ex); } catch (Exception tapEx) { Logger.CallTapError(tapEx, "EndInit", 0); }
            throw;
        }
        try { tap.EndInit(scope, currentVersion, newVersion, null); } catch (Exception tapEx) { Logger.CallTapError(tapEx, "EndInit", 0); }
        return newVersion;
    }

    private object? TapBegin(SharedMeta.Server.Core.Diagnostics.IMetaCallTap tap,
        SharedMeta.Server.Core.Diagnostics.MetaDispatchKind kind, ushort methodId, ReadOnlyMemory<byte> payload)
    {
        try
        {
            var call = new SharedMeta.Server.Core.Diagnostics.MetaTapCall(kind, methodId, payload,
                MetaContext?.CallerId, SharedMeta.Core.Diagnostics.MetaCallContext.Current, this);
            return tap.Begin(in call);
        }
        catch (Exception ex)
        {
            Logger.CallTapError(ex, "Begin", methodId);
            return null;
        }
    }

    private void TapEndCall(SharedMeta.Server.Core.Diagnostics.IMetaCallTap tap, object scope, ushort methodId,
        ReadOnlyMemory<byte> resultBytes, Exception? error)
    {
        try { tap.EndCall(scope, resultBytes, error); }
        catch (Exception ex) { Logger.CallTapError(ex, "EndCall", methodId); }
    }

    // The call reported during the grain call in progress, so the grain's catch does not report
    // again what the provider's own catch already did. Cleared by the grain when its call ends:
    // holding it longer would pin the payload and hide a later failure of the same instance.
    private RpcCall? _reportedCall;

    /// <summary>True when <paramref name="call"/> has already been reported through <see cref="ReportCallFailure"/>.</summary>
    public bool IsFailureReported(RpcCall call) => ReferenceEquals(_reportedCall, call);

    /// <summary>Ends the grain call's failure reporting; the hosting grain calls it when the call returns.</summary>
    public void EndFailureScope() => _reportedCall = null;

    /// <summary>
    /// Hands a failed call to the tap when it captures failures. Once per call: the innermost site
    /// reports, the grain's catch around it finds the call already reported. Never throws.
    /// </summary>
    public void ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind kind, RpcCall call,
        Exception? exception, string error, bool rejected, ushort? failedTriggerId = null)
    {
        if (ReferenceEquals(_reportedCall, call)) return;
        _reportedCall = call;
        if (CallTap is not SharedMeta.Server.Core.Diagnostics.IMetaFailureTap tap || Context == null) return;
        try
        {
            if (!tap.CapturesFailures) return;
            tap.OnFailure(new SharedMeta.Server.Core.Diagnostics.MetaTapFailure(kind, call.MethodId, call.Payload,
                call.CallerId, SharedMeta.Core.Diagnostics.MetaCallContext.Current, this, exception, error, rejected,
                failedTriggerId, CrossEntityCallScope.CurrentChain));
        }
        catch (Exception ex)
        {
            Logger.CallTapError(ex, "OnFailure", call.MethodId);
        }
    }

    /// <summary>Logs a signal the generated gate refused, and reports it as a failed call.</summary>
    protected void RefuseSignal(RpcCall call, Exception refusal)
    {
        Logger.ProviderCallError(refusal, call.MethodId);
        ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Signal, call, refusal, refusal.Message, rejected: true);
    }

    /// <summary>
    /// Resolves a sibling-service impl by interface type. Default returns null; generated
    /// providers override with a switch over services hosted on this entity's TState so
    /// self-targeted cross-entity calls dispatch directly without an Orleans hop.
    /// </summary>
    public virtual object? ResolveSiblingByType(System.Type interfaceType) => null;

    /// <summary>
    /// Dispatches a signal method call (void, fire-and-forget). Default no-op; generated
    /// code overrides with a <c>switch (methodId)</c> against <c>GameMethodIds</c> for
    /// providers that have <c>[MetaMethod(Mode = ExecutionMode.Signal)]</c> methods,
    /// routing them through <c>{Service}SignalDispatcher.Dispatch</c>.
    /// 0.24.0+ Keyed by client-local <c>MethodId</c> — no string-name plumbing.
    /// </summary>
    protected virtual Task DispatchSignal(ushort methodId, ReadOnlyMemory<byte> payload)
        => Task.CompletedTask;

    /// <summary>
    /// Create a patch wrapper for the current state. Override in generated code.
    /// </summary>
    protected virtual object? CreatePatchWrapper(PatchNode root) => null;

    /// <summary>
    /// Current state schema version as last returned by <see cref="RunInitAsync"/>.
    /// Tracked so the lazy migration check knows when the schema needs advancing.
    /// </summary>
    protected int CurrentStateSchemaVersion { get; private set; }

    /// <summary>
    /// Seeds the provider's schema version from persisted state at grain activation, BEFORE
    /// any deferred lazy-migration check runs. Without this the fresh-entity-floor rule in
    /// the generated <c>CheckAndRunLazyMigrationAsync</c> would re-run [MetaInit] on every
    /// activation, mistaking persisted state for fresh.
    /// </summary>
    public void SeedSchemaVersion(int persistedVersion)
    {
        CurrentStateSchemaVersion = persistedVersion;
        if (MetaContext != null) MetaContext.Version = persistedVersion;
    }

    /// <summary>
    /// Set to true by <see cref="CheckAndRunLazyMigrationAsync"/> when a lazy migration ran
    /// and the caller (EntityGrain) must force-persist state.
    /// Cleared by EntityGrain after it has persisted.
    /// </summary>
    public bool LazyMigrationCompleted { get; set; }

    /// <summary>New schema version after a lazy migration. Read by EntityGrain when
    /// <see cref="LazyMigrationCompleted"/> is true.</summary>
    public int LazyMigrationNewVersion { get; set; }

    /// <summary>
    /// Called at the start of <see cref="HandleCallAsync"/> to lazily apply any config-driven
    /// state schema migration that became necessary since the last activation. Returns true
    /// when migration ran and <see cref="LazyMigrationCompleted"/> / <see cref="LazyMigrationNewVersion"/>
    /// have been updated. Generated providers override this when the state declares
    /// <c>[MetaStateVersion]</c> attributes.
    /// <para>
    /// <paramref name="callerClientVersion"/> is the client app version that triggered the
    /// migration (e.g. the calling client on HandleCallAsync, the subscribing client on
    /// EntityGrain.SubscribeAsync). Required — generated migration step conditions resolve
    /// the relevant config versions from it via
    /// <see cref="IMetaConfigProvider{TConfig}.ResolveForClient"/>. Migration is always
    /// client-driven; passing null indicates "no migration available."
    /// </para>
    /// <para>
    /// <paramref name="schemaCap"/> caps the migration target — when non-null, the framework
    /// migrates only up to that schema, not beyond. Used to honour
    /// <c>[MinStateVersion(N)]</c> on the dispatched method.
    /// </para>
    /// </summary>
    protected virtual Task<bool> CheckAndRunLazyMigrationAsync(string? callerClientVersion, int? schemaCap = null)
        => Task.FromResult(false);

    /// <summary>
    /// Holds the <c>CallerClientVersion</c> of the in-flight migration so generated
    /// <c>RunInitAsync</c> step conditions can resolve config versions per-client without
    /// taking a new parameter. Set by <see cref="CheckAndRunLazyMigrationAsync"/> right
    /// before invoking <c>InitializeStateAsync</c>; restored in finally. Mirrors the
    /// <c>_migrationCap</c> pattern.
    /// </summary>
    protected string? MigrationClientVersion { get; set; }

    /// <summary>
    /// The <see cref="EntityScope"/> declared on the state class. Default is
    /// <see cref="EntityScope.Private"/>; generated providers override when the state
    /// class declares <c>[EntityScope(...)]</c>.
    /// </summary>
    public virtual EntityScope Scope => EntityScope.Private;

    /// <summary>
    /// For <see cref="EntityScope.Global"/> entities, returns the client version that should
    /// drive migration checks in <c>HandleCallAsync</c> — typically
    /// <see cref="IConfigVersionResolver.CurrentClientVersion"/>. Generated providers override
    /// this when the state declares <c>[EntityScope(Global)]</c> AND the provider has access
    /// to <see cref="IConfigVersionResolver"/> via DI. Default returns the caller's version
    /// unchanged — safe fallback for providers without a resolver.
    /// </summary>
    protected virtual string? ResolveMigrationDriverForGlobal(string? callerClientVersion) => callerClientVersion;

    // Runtime-only config-version pins (not persisted): die with grain deactivation,
    // re-establish on the next first-subscribe. Keyed by configType.FullName so
    // multi-config entities pin one version per type independently. Per-scope rules:
    //   Private — pin set on owner's subscribe, lives until deactivation.
    //   Shared  — pin set by first subscriber; joiners validated (Major.Minor match,
    //             Patch may downgrade); Major.Minor mismatch rejects.
    //   Global  — never pins; every call resolves freshly from the resolver.
    private readonly Dictionary<string, MetaConfigVersion> _activeConfigPins = new();

    /// <summary>
    /// The set of config-type → pinned-version entries currently active on this provider.
    /// Empty when the grain has no active subscribers (cold) or when the entity's scope is
    /// <see cref="EntityScope.Global"/> (never pins).
    /// </summary>
    public IReadOnlyDictionary<string, MetaConfigVersion> ActiveConfigPins => _activeConfigPins;

    /// <summary>
    /// Sets a pin for a config type. Replaces any existing pin for the same key — callers
    /// that need first-write-wins semantics should check <see cref="TryGetConfigPin"/> first.
    /// </summary>
    public void SetConfigPin(string configTypeFullName, MetaConfigVersion version)
    {
        if (string.IsNullOrEmpty(configTypeFullName))
            throw new ArgumentException("configTypeFullName must be non-empty", nameof(configTypeFullName));
        _activeConfigPins[configTypeFullName] = version;
    }

    /// <summary>
    /// Look up the pinned <see cref="MetaConfigVersion"/> for a config type.
    /// Returns <c>false</c> when no pin is set (cold grain, Global scope, or pin already
    /// cleared) — callers should fall back to per-call resolution from the client's app
    /// version (or to <see cref="IConfigVersionResolver.CurrentClientVersion"/> for
    /// server-internal callers).
    /// </summary>
    public bool TryGetConfigPin(string configTypeFullName, out MetaConfigVersion version)
    {
        if (_pinsSuspended)
        {
            version = default;
            return false;
        }
        return _activeConfigPins.TryGetValue(configTypeFullName, out version);
    }

    // An admin migration runs under the floor version it was given, not under the live session's
    // pin — that pin is exactly the old branch being retired.
    private bool _pinsSuspended;

    /// <summary>
    /// Drops all active pins. Called by EntityGrain when the last subscriber leaves — the
    /// next first-subscribe re-establishes pins, picking up any newer versions published
    /// while the entity was idle.
    /// </summary>
    public void ClearConfigPins()
    {
        _activeConfigPins.Clear();
    }

    /// <summary>
    /// Resolve and set config-version pins from a client app version. Called by EntityGrain
    /// on first subscribe for <see cref="EntityScope.Private"/> and <see cref="EntityScope.Shared"/>
    /// scopes. Generated providers override to walk their registered <c>IMetaConfigProvider&lt;&gt;</c>
    /// fields (primary + secondaries) and call <see cref="SetConfigPin"/> with the resolved
    /// <see cref="MetaConfigVersion"/> for each.
    /// <para>
    /// Default base implementation is a no-op — used by states without any config providers,
    /// where pinning is meaningless.
    /// </para>
    /// </summary>
    public virtual void EstablishConfigPinsFromClientVersion(string? clientVersion)
    {
        // Default: no config providers, no pins to set.
    }

    /// <summary>
    /// Async-warms every declared <c>[ServiceConfig]</c> provider's cache for the
    /// version(s) resolved for <paramref name="clientVersion"/> (pin-first for Private/Shared —
    /// call after <see cref="EstablishConfigPinsFromClientVersion"/> so pins are already set;
    /// <see cref="IConfigVersionResolver.CurrentClientVersion"/> for Global). Called once by
    /// <c>EntityGrain.SubscribeAsync</c> per activation.
    /// <para>
    /// Resolving a version at subscribe time does not fetch it, so the first sync <c>GetConfig</c>
    /// call (from <c>GetCachedServiceConfigsForClient</c>, invoked on every
    /// <c>HandleCallAsync</c>) could race an async-backed provider's cache and throw.
    /// This pre-populates the per-version instance cache that call reads, resolving the version
    /// the same way, so the first real call is guaranteed a cache hit instead of a cold
    /// synchronous fetch.
    /// </para>
    /// <para>
    /// Default base implementation is a no-op — used by states without any
    /// <c>[ServiceConfig]</c> providers.
    /// </para>
    /// </summary>
    public virtual System.Threading.Tasks.Task InitializeConfigsAsync(string? clientVersion)
        => System.Threading.Tasks.Task.CompletedTask;

    /// <summary>
    /// Shared scope only: validates a joining client's config versions against the pins.
    /// Returns true when every pinned config's Major.Minor matches the joiner's resolved
    /// version (Patch may differ — joiner downgrades). False = joiner on a different branch;
    /// <paramref name="reason"/> carries a human-readable diff for the rejection exception.
    /// Default returns true; generator emits an override for Shared-scope states.
    /// </summary>
    public virtual bool ValidateClientCompatibleWithPins(string? clientVersion, out string? reason)
    {
        reason = null;
        return true;
    }

    /// <summary>
    /// Returns the maximum state schema permitted for a given client (per its resolved
    /// <c>[MetaConfigVersion]</c> branch). Used to gate activation-time and lazy migration
    /// so a connecting 1.x client cannot trigger a migration to schema 2 even when the
    /// server has a newer config branch published.
    /// <para>
    /// Default returns null (uncapped) — same as before, preserving behaviour when no
    /// <c>[MetaStateVersion]</c> declarations exist. Generated providers override.
    /// </para>
    /// </summary>
    public virtual int? ComputeSchemaCapForClient(string? clientVersion) => null;

    /// <summary>
    /// Public entry point for EntityGrain to drive client-aware init/migration outside the
    /// per-call dispatch path (e.g. on Subscribe). Returns true when the schema advanced.
    /// </summary>
    public Task<bool> RunInitOrMigrateAsync(string? callerClientVersion, int? schemaCap)
        => CheckAndRunLazyMigrationAsync(callerClientVersion, schemaCap);

    /// <summary>
    /// Admin entry point — drives the standard migration pipeline against
    /// <paramref name="floorClientVersion"/> without requiring a real subscriber. Returns
    /// true when migration ran. Use case: dropping support for an old config branch, iterate
    /// known entity IDs and call on each. EntityGrain force-persists on true.
    /// </summary>
    public async Task<bool> ForceMigrateToFloorAsync(string floorClientVersion)
    {
        if (string.IsNullOrEmpty(floorClientVersion))
            throw new ArgumentException("floorClientVersion must be non-empty", nameof(floorClientVersion));
        // Uncapped — admin force-migrate runs the full migration ladder up to the floor.
        // ComputeRequiredStateSchema inside the call resolves floorClientVersion against
        // [MetaConfigVersion] rules to derive the actual schema floor.
        _pinsSuspended = true;
        try
        {
            return await CheckAndRunLazyMigrationAsync(floorClientVersion, schemaCap: null);
        }
        finally
        {
            _pinsSuspended = false;
        }
    }

    /// <summary>
    /// Per-method migration policy: returns true when the dispatched method carries
    /// <c>[NoMigrate]</c>. Generated providers override with a <c>switch (methodId)</c>
    /// against <c>GameMethodIds</c> constants; default is no skips.
    /// 0.24.0+ Keyed by client-local <c>MethodId</c> — no string-name plumbing on the hot path.
    /// </summary>
    protected virtual bool ShouldSkipMigration(ushort methodId) => false;

    /// <summary>
    /// Per-method migration policy: returns the schema cap declared via
    /// <c>[MinStateVersion(N)]</c>, or null when uncapped. Generated providers override with
    /// a <c>switch (methodId)</c> against <c>GameMethodIds</c> constants.
    /// 0.24.0+ Keyed by client-local <c>MethodId</c>.
    /// </summary>
    protected virtual int? GetMethodMinStateVersion(ushort methodId) => null;

    /// <summary>
    /// Mode declared on <c>[MetaMethod]</c>, for the modes the server computes differently
    /// (ServerPatch, ServerReplace). Generated per provider; the default provider of a runtime
    /// <see cref="IExecutionModeProvider"/> override.
    /// </summary>
    protected virtual ExecutionMode GetDeclaredExecutionMode(ushort methodId) => ExecutionMode.Optimistic;

    /// <summary>
    /// The method is <c>[MetaMethod(Idempotent = true)]</c> (or inherits it from its service): the
    /// entity skips a call whose idempotency key it already applied. Generated per provider.
    /// </summary>
    public virtual bool IsIdempotentMethod(ushort methodId) => false;

    /// <summary>
    /// Configured <c>[OfflineReplay(MaxWindowSeconds = N)]</c> on <typeparamref name="TState"/>,
    /// in seconds. 0 when historical offline replay is disabled. Generated per provider.
    /// </summary>
    public virtual int OfflineReplayWindowSeconds => 0;

    /// <summary>
    /// For <c>[NoMigrate]</c> calls: each <c>[ServiceConfig]</c> entry's config — for a config a
    /// <c>[MetaStateVersion]</c> condition names, the highest branch that does not require migration
    /// past <paramref name="stateSchema"/>; for any other, the caller's usual one. Positional,
    /// parallel to <see cref="ServiceConfigTypes"/>. Default returns empty (no entries declared).
    /// </summary>
    protected virtual object?[] GetSchemaFloorServiceConfigsForClient(int stateSchema, string? clientVersion) => System.Array.Empty<object?>();

    /// <summary>
    /// Async-fetches the <see cref="GetSchemaFloorServiceConfigsForClient"/> branches so the sync
    /// accessor reads a materialized config. Generated providers override when a method carries
    /// <c>[NoMigrate]</c>.
    /// </summary>
    protected virtual Task WarmSchemaFloorConfigsAsync(int stateSchema, string? clientVersion) => Task.CompletedTask;

    /// <summary>
    /// Resolved <see cref="MetaConfigVersion"/> for each <see cref="GetSchemaFloorServiceConfigsForClient"/>
    /// entry, same positional order. Default returns empty.
    /// </summary>
    protected virtual MetaConfigVersion[] GetSchemaFloorServiceConfigVersionsForClient(int stateSchema, string? clientVersion) => System.Array.Empty<MetaConfigVersion>();

    // Per-method validation (e.g. IsClientCallable guards for [GenerateClientApi=false]) is
    // emitted inline by the generator as a HandleCallAsync override that runs the switch then
    // calls base. Conditional: only emitted when at least one method opts out, so projects
    // with no such methods reach this entry point with zero validation overhead.
    public virtual async ValueTask<HandleCallResult> HandleCallAsync(RpcCall call, bool isClientOriginated = true, bool requirePatchForFanOut = false, long entitySequenceNumber = 0)
    {
        if (MetaContext == null || Context == null)
        {
            return new HandleCallResult { Error = "Provider not initialized" };
        }

        // Before migration: a lazy [MetaInit] run belongs to this operation.
        if (entitySequenceNumber != 0) CurrentEntitySequence = entitySequenceNumber;

        // Per-call migration policy. Two caps stack:
        //   [NoMigrate]            → skip lazy migration AND pin config to schema-floor branch.
        //   [MinStateVersion(N)]   → migrate only up to N (no further).
        //   ComputeSchemaCapForClient → migrate only up to caller's resolved config branch
        //                                (so a 1.x client doesn't trigger a 2.0 migration on
        //                                 a fresh entity it just activated).
        // Effective cap = min of the two non-null caps. Per-caller config pins then run
        // through GetCachedServiceConfigsForClient.
        // 0.24.0+ Migration-policy virtuals are keyed by the ushort MethodId. Generated
        // providers emit a switch (methodId) against GameMethodIds constants — no
        // string-name resolution on the hot path.
        bool skipMigration = ShouldSkipMigration(call.MethodId);
        int? schemaCap = null;
        // Private/Shared with an active pin lock schema to subscribe-time driver: a
        // cross-entity call from a higher-version client can't advance schema. Global
        // substitutes the resolver's CurrentClientVersion as the migration driver.
        bool pinLocksMigration = ActiveConfigPins.Count > 0 && Scope != EntityScope.Global;
        if (!skipMigration && !pinLocksMigration)
        {
            var methodCap = GetMethodMinStateVersion(call.MethodId);
            // A server-originated call migrates under the version its configs resolve under below
            // (the owner's, else the server default) — never under none, which skipped migration
            // while the configs already came from a newer branch.
            var migrationDriver = Scope == EntityScope.Global ? ResolveMigrationDriverForGlobal(call.CallerClientVersion) : EffectiveCallerVersion(call);
            var clientCap = ComputeSchemaCapForClient(migrationDriver);
            schemaCap = methodCap.HasValue && clientCap.HasValue
                ? System.Math.Min(methodCap.Value, clientCap.Value)
                : (methodCap ?? clientCap);
            await CheckAndRunLazyMigrationAsync(migrationDriver, schemaCap);
        }

        if (skipMigration)
        {
            // A config a [MetaStateVersion] gate names is capped below the entity's next threshold
            // — the call must not see a branch that would require migrating. The floor branch is
            // often one nobody subscribes under, so an async-backed provider has to fetch it before
            // the sync accessor can read it.
            var floorCaller = EffectiveCallerVersion(call);
            await WarmSchemaFloorConfigsAsync(CurrentStateSchemaVersion, floorCaller);
            // `!`: the floor accessor returns object?[] because a [ServiceConfig] slot with no
            // registered provider stays null, while MetaContext.Configs is IReadOnlyList<object>.
            // The disagreement is benign — ServiceConfigLookup.Find skips non-matching entries,
            // null included — and closing it properly would widen ICrossEntityResolver and
            // IMetaServiceResolver, a source break for a nullability annotation.
            MetaContext.Configs = GetSchemaFloorServiceConfigsForClient(CurrentStateSchemaVersion, floorCaller)!;
            MetaContext.ConfigVersions = GetSchemaFloorServiceConfigVersionsForClient(CurrentStateSchemaVersion, floorCaller);
        }
        else
        {
            // Per-call config resolution: each call computes against the config branch
            // appropriate for its caller. Cached internally so it costs O(1) per call.
            // Server-originated calls have no caller version and resolve against the entity
            // owner's — one version for every config, so a multi-config entity stays consistent.
            var callerVersion = EffectiveCallerVersion(call);

            // The sync getters below can only read an already-materialized config; an async-backed
            // provider (registry round-trip) has nothing cached for a version no one subscribed
            // under. Warm it first rather than requiring the version to have been seen before —
            // a config must be resolvable for whatever version the call runs as, not only for
            // versions that happen to be cached.
            if (string.IsNullOrEmpty(call.CallerClientVersion))
                await InitializeConfigsAsync(callerVersion);
            // Client calls too: subscribe-time warming does not survive a config publish, which
            // drops this entity's caches while it stays active.
            await WarmConfigCachesAsync(callerVersion);

            // Each [ServiceConfig] entry is independently versioned/published.
            MetaContext.Configs = GetCachedServiceConfigsForClient(callerVersion);
            MetaContext.ConfigVersions = GetCachedServiceConfigVersionsForClient(callerVersion);
        }

        // Expose current schema version on the context so service code can branch on it
        // (e.g. inside [NoMigrate] methods that must be schema-tolerant).
        MetaContext.Version = CurrentStateSchemaVersion;

        // Cross-entity calls of the method and of triggers already run. Kept outside the try: a
        // call that fails after another entity committed must still report it, or the caller's
        // session holds that entity's later broadcasts forever.
        List<CrossEntityOperationInfo>? crossEntityCalls = null;
        bool inTrigger = false;
        ushort runningTrigger = 0;

        try
        {
            MetaContext.CallerId = call.CallerId;
            // Effective, not raw: service code branching on the caller's version must see the same
            // version the configs around it were resolved against.
            MetaContext.CallerClientVersion = EffectiveCallerVersion(call);
            MetaContext.IsCrossOptimistic = call.IsCrossOptimistic;
            MetaContext.ServerTimeTicks = call.ServerTimeTicks;
            MetaContext.IsClientCall = isClientOriginated;
            MetaContext.Random = _optimisticRandom;
            MetaContext.ServerRandom = new MetaRandomRecorder(_serverRandom, MetaContext);
            MetaContext.NamedRandoms = _namedRandomsView;
            MetaContextAccessor.Current = MetaContext;

            // Reclaim arrays referenced by the previous call: named-scroll snapshots/deltas,
            // any pool-rented replay/patch buffers stashed mid-dispatch, and any outgoing
            // pool tokens that the previous call's caller forgot to take (safety net — should
            // be empty in normal flow because EntityGrain Takes everything before returning).
            FlushPendingNamedScrollReturns();
            _fanOutPatchedTriggerIds.Clear();

            // Rewind the intermediate scratch buffer for this call. Any ROMs the PREVIOUS
            // call handed out (replay/patch/state/triggers) have already been embedded into
            // the outgoing PooledPayload during PackBroadcastVariant and shipped — they
            // mustn't be re-read after this point.
            _scratchPool.Reset();
            // Same for the per-grain GrainScopedSerializer's pool used by implicit Pack(T)
            // calls (dispatcher result, patchable setters going through Context.Serializer).
            (Context.Serializer as Memory.IServerMetaSerializer)?.ResetScratch();

            // Capture optimistic random scroll position before dispatch
            var scrollIdBefore = _optimisticRandom.ScrollId;
            var namedScrollsBefore = CaptureNamedScrolls();

            // Determine server-side execution mode. 0.24.0+ keyed by methodId — no name plumbing.
            var declaredMode = GetDeclaredExecutionMode(call.MethodId);
            var executionMode = ExecutionModeProvider?.GetMode(call.MethodId, declaredMode) ?? declaredMode;

            // Activate patch tracking when ServerPatch mode is in effect, deep-desync needs
            // a CRC, OR EntityGrain signals that at least one subscriber needs the patch
            // payload (requirePatchForFanOut) — in the last case the broadcast carries BOTH
            // replay and patch; per-subscriber tailoring strips one on fan-out.
            PatchNode? patchRoot = null;
            bool isServerReplace = executionMode == ExecutionMode.ServerReplace;
            bool deepDesyncActive = IsDeepDesyncActive(call);
            if (executionMode == ExecutionMode.ServerPatch || deepDesyncActive || requirePatchForFanOut)
            {
                patchRoot = new PatchNode(-1);
                MetaContext.PatchWrapper = CreatePatchWrapper(patchRoot);
            }

            // 0.26.6+ Surface the client's PayloadDebug to the generated dispatcher so the
            // per-method DeepStateCheck wrap (emitted by ServerDispatcherGenerator) can read
            // PreStateCrc / PostStateCrc and stamp DispatchResult.Debug on mismatch. The
            // attribute-driven snapshot+compare is fully in codegen — no runtime branch here.
            MetaContext.ClientDebug = call.Debug;

            // Begin recording for replay
            MetaContext.BeginOperation();

            // Dispatch the call. The generated dispatcher emits serializer.Pack(result) via
            // Context.Serializer (GrainScopedSerializer) — result.ResultBytes is a ROM slice
            // over the per-grain scratch buffer, valid until the next Handle*Async entry.
            DispatchKind = isClientOriginated
                ? SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Rpc
                : SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.CrossEntity;
            var result = await DispatchCall(call.MethodId, call.Payload);

            // For cross-entity calls, the inner result IS the outgoing payload (the source
            // grain hands it back via CrossEntityCallReturn.ResultBytes). The dispatcher's
            // result bytes are now ROM-over-scratch (GrainScopedSerializer.Pack), which the
            // next HandleCallAsync entry would invalidate via _scratchPool.Reset(). For
            // in-silo Orleans hops PooledPayload is [Immutable] and skipped during deep-copy
            // → the receiver would read stale bytes. .ToArray() here puts the result on a
            // stable byte[] that outlives the source grain's next call.
            if (!isClientOriginated)
                _outgoingResult = result.ResultBytes.ToArray();

            // End recording. EndOperation returns ROM over the recorder writer's internal
            // pool buffer — valid only until the NEXT BeginOperation on this context (which
            // happens per-trigger inside the loop below). Copy into the per-grain scratch
            // pool so the snapshot survives until the call's outgoing ops are packed.
            var replayRom = MetaContext.EndOperation();
            ReadOnlyMemory<byte> replayPayload;
            if (!replayRom.IsEmpty)
            {
                _intermediateWriter.Reset(); var w = _intermediateWriter;
                var span = w.GetSpan(replayRom.Length);
                replayRom.Span.CopyTo(span);
                w.Advance(replayRom.Length);
                replayPayload = w.WrittenMemory;
            }
            else
            {
                replayPayload = default;
            }

            // Collect patch bytes if ServerPatch mode was active. Scratch-backed writer —
            // content is copied into the response/broadcast pool slot during
            // PackBroadcastVariant below, scratch is reset at the next call entry.
            // Deep desync CRC rides along whenever a patch tree exists at all — not only when the
            // caller is being analysed. A tree is built for ServerPatch and for fan-out too, and
            // hashing bytes that are already serialized is the only way an observing client can
            // check a broadcast produced by someone who isn't being analysed themselves.
            ReadOnlyMemory<byte> patchBytes = default;
            uint? deepDesyncCrc = null;
            if (patchRoot != null)
            {
                patchRoot.Prune();
                if (patchRoot.HasChanges)
                {
                    _intermediateWriter.Reset();
                    SharedMeta.Core.Patch.PatchCodec.Write(_intermediateWriter, patchRoot);
                    patchBytes = _intermediateWriter.WrittenMemory;
                    deepDesyncCrc = SharedMeta.Core.Patch.PatchCrc.Compute(patchBytes);
                }
                else
                {
                    deepDesyncCrc = 0; // executed, changed nothing — a real answer, not "unknown"
                    // A force-patched audience (a legacy caller's own _ServerPatch path included) runs
                    // a diverged body, so it gets a no-op patch: no patch means "run the body".
                    // Not under plain ServerPatch: there an empty tree can also mean changes the
                    // tracker did not see (sibling hops, untracked members), and every client
                    // has the same body — replay is the safe fallback.
                    if (requirePatchForFanOut)
                        patchBytes = EmptyPatchBytes;
                }
                MetaContext.PatchWrapper = null;
            }

            // Compute optimistic random scroll delta for desync detection
            var randomScrollDelta = _optimisticRandom.ScrollId - scrollIdBefore;
            var namedRandomScrollDeltas = ComputeNamedScrollDeltas(namedScrollsBefore);

            // Capture cross-entity calls made during this operation
            crossEntityCalls = MetaContext.CrossEntityCalls;

            // Populate pooled response — the originator's RPC reply shape. Carries both
            // ReplayPayload and PatchBytes when both are available; the client picks the
            // applicable form based on its own execution mode for this method.
            ResetMetaOperation(_pooledResponseOp);
            _pooledResponseOp.MethodId = call.MethodId;
            _pooledResponseOp.Payload = call.Payload;
            _pooledResponseOp.ResultBytes = result.ResultBytes;
            _pooledResponseOp.ReplayPayload = replayPayload;
            _pooledResponseOp.PatchBytes = patchBytes;
            _pooledResponseOp.RandomScrollDelta = randomScrollDelta;
            _pooledResponseOp.NamedRandomScrollDeltas = namedRandomScrollDeltas;
            _pooledResponseOp.DeepDesyncCrc = deepDesyncCrc;
            _pooledResponseOp.ServerTimeTicks = call.ServerTimeTicks;
            // 0.26.6+ Debug field carries the deep-state-check desync payload populated by the
            // generated dispatcher (DispatchResult.Debug) — null on the common path. The client's
            // ApiClient continuation reads this from MetaOperation.Debug to invoke OnDeepStateDesync.
            _pooledResponseOp.Debug = result.Debug;
            // Clear context.ClientDebug so the next call doesn't see stale data.
            MetaContext.ClientDebug = null;
            // Replay on every client materializes the config branches the server actually ran under
            // — decoupled from each client's session versions (Global scope, mid-rollout, a
            // [NoMigrate] floor). Taken from the call's context, which is exactly what ran.
            var executedConfigVersions = ToConfigVersionEntries(MetaContext.ConfigVersions);
            _pooledResponseOp.ExecutedConfigVersions = executedConfigVersions;

            // Populate pooled broadcast — the form sent to OTHER subscribers. CallerId always
            // carries the true originator so replay on every recipient attributes the op
            // correctly — Context.CallerId, trigger replay, and diagnostics all read it. This
            // matters even when the recipient IS the originator of a cross-entity call: in
            // Server-mode cross-entity the originator stays subscribed to the target (its client
            // Replayer no-op'd the call) and must replay this broadcast under the real caller id.
            //
            // Own-RPC echo suppression is NOT done by blanking CallerId. The server already
            // excludes the originator from fan-out whenever it applied the effect locally
            // (EntityGrain.DistributeBroadcasts excludePlayerId — direct calls always, cross-
            // entity when CrossOptimistic), so a recipient only ever sees broadcasts it did not
            // already apply. Blanking CallerId used to exist solely to slip cross-entity
            // broadcasts past a client-side CallerId==PlayerId filter that has been removed.
            ResetMetaOperation(_pooledBroadcastOp);
            _pooledBroadcastOp.MethodId = call.MethodId;
            _pooledBroadcastOp.Payload = call.Payload;
            _pooledBroadcastOp.CallerId = call.CallerId;
            _pooledBroadcastOp.ReplayPayload = replayPayload;
            _pooledBroadcastOp.PatchBytes = patchBytes;
            _pooledBroadcastOp.RandomScrollDelta = randomScrollDelta;
            _pooledBroadcastOp.NamedRandomScrollDeltas = namedRandomScrollDeltas;
            _pooledBroadcastOp.DeepDesyncCrc = deepDesyncCrc;
            _pooledBroadcastOp.ServerTimeTicks = call.ServerTimeTicks;
            // Same as response above — Debug intentionally null to avoid per-RPC string allocation.
            _pooledBroadcastOp.Debug = null;
            _pooledBroadcastOp.ExecutedConfigVersions = executedConfigVersions;

            // Handle triggers — populate pooled trigger ops, attach to broadcast's Triggers list.
            // 0.24.0+ TriggersToExecute carries client-local MethodIds directly (emitted by the
            // dispatcher as GameMethodIds constants). No runtime alias-to-id lookup or string
            // plumbing — DispatchCall takes the id straight through.
            bool anyTriggerForcePersist = false;
            if (result.TriggersToExecute is { Count: > 0 } triggers)
            {
                _pooledTriggerSlice.Clear();
                int triggerIndex = 0;
                foreach (var triggerMethodId in triggers)
                {
                    var triggerScrollBefore = _optimisticRandom.ScrollId;
                    var triggerNamedScrollsBefore = CaptureNamedScrolls();

                    // A subscriber that takes the triggering method as a patch cannot run the
                    // trigger bodies either; one that takes only this trigger as a patch can run
                    // the method but not the trigger. Both need the trigger's own patch.
                    bool triggerPatchForFanOut = requirePatchForFanOut;
                    if (!triggerPatchForFanOut && executionMode != ExecutionMode.ServerPatch
                        && TriggerForcePatchQuery != null && TriggerForcePatchQuery(triggerMethodId))
                    {
                        triggerPatchForFanOut = true;
                        _fanOutPatchedTriggerIds.Add(triggerMethodId);
                    }

                    PatchNode? triggerPatchRoot = null;
                    if (executionMode == ExecutionMode.ServerPatch || triggerPatchForFanOut)
                    {
                        triggerPatchRoot = new PatchNode(-1);
                        MetaContext.PatchWrapper = CreatePatchWrapper(triggerPatchRoot);
                    }

                    MetaContext.BeginOperation();
                    DispatchKind = SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Trigger;
                    inTrigger = true;
                    runningTrigger = triggerMethodId;
                    var triggerResult = await DispatchCall(triggerMethodId, default(ReadOnlyMemory<byte>));
                    anyTriggerForcePersist |= triggerResult.ForcePersist;
                    // BeginOperation started a fresh list for this trigger; its cross-entity calls
                    // belong to the RPC's result like the method's own.
                    if (MetaContext.CrossEntityCalls is { Count: > 0 } triggerCalls)
                    {
                        crossEntityCalls ??= new List<CrossEntityOperationInfo>(triggerCalls.Count);
                        crossEntityCalls.AddRange(triggerCalls);
                    }
                    inTrigger = false;
                    // triggerResult.ResultBytes is byte[]-backed (dispatcher no longer pools).
                    // Embedded into the trigger op below; GC reclaims when the op resets.

                    // Per-trigger replay payload — copy recorder's ROM into the shared
                    // scratch pool so it survives the next BeginOperation (which would Reset
                    // the recorder's pool buffer).
                    var trigRom = MetaContext.EndOperation();
                    ReadOnlyMemory<byte> triggerReplay;
                    if (!trigRom.IsEmpty)
                    {
                        _intermediateWriter.Reset(); var w = _intermediateWriter;
                        var span = w.GetSpan(trigRom.Length);
                        trigRom.Span.CopyTo(span);
                        w.Advance(trigRom.Length);
                        triggerReplay = w.WrittenMemory;
                    }
                    else
                    {
                        triggerReplay = default;
                    }

                    ReadOnlyMemory<byte> triggerPatchBytes = default;
                    if (triggerPatchRoot != null)
                    {
                        triggerPatchRoot.Prune();
                        if (triggerPatchRoot.HasChanges)
                        {
                            _intermediateWriter.Reset(); var w = _intermediateWriter;
                            SharedMeta.Core.Patch.PatchCodec.Write(w, triggerPatchRoot);
                            triggerPatchBytes = w.WrittenMemory;
                        }
                        else if (triggerPatchForFanOut && executionMode != ExecutionMode.ServerPatch)
                        {
                            // Same as the method: the force-patch audience takes a no-op patch,
                            // never the trigger body it must not run.
                            triggerPatchBytes = EmptyPatchBytes;
                        }
                        MetaContext.PatchWrapper = null;
                    }

                    var triggerScrollDelta = _optimisticRandom.ScrollId - triggerScrollBefore;
                    var triggerNamedDeltas = ComputeNamedScrollDeltas(triggerNamedScrollsBefore);

                    var triggerOp = RentTriggerOp(triggerIndex++);
                    triggerOp.MethodId = triggerMethodId;
                    triggerOp.Payload = System.Array.Empty<byte>();
                    triggerOp.CallerId = call.CallerId;
                    triggerOp.ReplayPayload = triggerReplay;
                    triggerOp.PatchBytes = triggerPatchBytes;
                    triggerOp.RandomScrollDelta = triggerScrollDelta;
                    triggerOp.NamedRandomScrollDeltas = triggerNamedDeltas;
                    triggerOp.ServerTimeTicks = call.ServerTimeTicks;
                    triggerOp.ExecutedConfigVersions = executedConfigVersions;
                    _pooledTriggerSlice.Add(triggerOp);
                }
                // Both response and broadcast carry the SAME trigger list (same object reference
                // is OK pre-serialization — neither is mutated independently). Will be cleared
                // before next call via the broadcast op's reset.
                _pooledResponseOp.Triggers = _pooledTriggerSlice;
                _pooledBroadcastOp.Triggers = _pooledTriggerSlice;
            }

            // ServerReplace: serialize full state AFTER all triggers, capturing final state.
            // Strips ReplayPayload from both response and broadcast (state replaces it on the client).
            // State is intermediate (content is copied into response/broadcast pool slots during
            // PackBroadcastVariant below) — use the ArrayPool-backed writer, NOT the registry.
            ReadOnlyMemory<byte> stateBytes = default;
            if (isServerReplace)
            {
                if (State != null)
                {
                    _intermediateWriter.Reset();
                    Context.Serializer.Pack(State, _intermediateWriter);
                    stateBytes = _intermediateWriter.WrittenMemory;
                }
                _pooledResponseOp.StateBytes = stateBytes;
                _pooledResponseOp.ReplayPayload = default;
                _pooledBroadcastOp.StateBytes = stateBytes;
                _pooledBroadcastOp.ReplayPayload = default;
            }

            // Serialize response once — only when needed for the originating client's RPC reply.
            // Cross-entity callers (isClientOriginated=false) read just ResultBytes from the
            // slim CrossEntityCallReturn; the full ResponseBytes would be ignored, so skip it.
            // Bytes are GC-managed (PackForExternalUsage). Orleans shares-by-reference on
            // in-silo hops via the [Immutable] marker on EntityCallResult / EntityBroadcast.
            ReadOnlyMemory<byte> responseBytes = default;
            if (isClientOriginated)
                responseBytes = PackBytes(Context.Serializer, _pooledResponseOp);

            // Serialize broadcast variants. Common case: one variant (replay-only). When
            // requirePatchForFanOut is on we also emit a patch-only variant for the legacy
            // subscriber population.
            ReadOnlyMemory<byte> broadcastReplayBytes = default;
            ReadOnlyMemory<byte> broadcastPatchBytes = default;

            // Trigger patches built only for the force-patch audience (not ServerPatch, where
            // every recipient takes them) are stripped from the replay variant and replace the
            // trigger replay in the patch variant.
            var fanOutTriggers = executionMode != ExecutionMode.ServerPatch
                && (requirePatchForFanOut || _fanOutPatchedTriggerIds.Count > 0)
                ? _pooledBroadcastOp.Triggers : null;
            bool anyTriggerPatch = false;
            if (fanOutTriggers != null)
                foreach (var t in fanOutTriggers)
                    if (!t.PatchBytes.IsEmpty) { anyTriggerPatch = true; break; }

            // Variant 1: the general audience. Normally the replay payload only (and state, for
            // ServerReplace which already null'd replay). Under ServerPatch the method is not
            // replayed anywhere — every subscriber takes the patch — unless the body changed
            // nothing, where an empty patch would be indistinguishable from "no patch".
            var origPatch = _pooledBroadcastOp.PatchBytes;
            var origReplayForAll = _pooledBroadcastOp.ReplayPayload;
            bool patchForAll = executionMode == ExecutionMode.ServerPatch && !origPatch.IsEmpty;
            if (patchForAll) _pooledBroadcastOp.ReplayPayload = default;
            else _pooledBroadcastOp.PatchBytes = default;
            if (anyTriggerPatch) StashTriggerPayloads(fanOutTriggers!, patch: true);
            broadcastReplayBytes = PackBytes(Context.Serializer, _pooledBroadcastOp);
            if (anyTriggerPatch) RestoreTriggerPayloads(fanOutTriggers!, patch: true);
            _pooledBroadcastOp.PatchBytes = origPatch;
            _pooledBroadcastOp.ReplayPayload = origReplayForAll;

            // Variant 2: patch-eligible audience — subscribers that must take the method or one
            // of its triggers as a patch. The method's replay is swapped for its patch only when
            // the method itself needs it; each trigger's, when that trigger has a patch.
            // A body that changed nothing still owes this audience a patch — an empty one: without
            // it the subscriber falls back to replaying the body it must not run.
            bool methodPatchVariant = requirePatchForFanOut && patchRoot != null;
            if (!patchForAll && (methodPatchVariant || anyTriggerPatch))
            {
                var origReplay = _pooledBroadcastOp.ReplayPayload;
                if (methodPatchVariant)
                {
                    _pooledBroadcastOp.ReplayPayload = default;
                    if (origPatch.IsEmpty) _pooledBroadcastOp.PatchBytes = EmptyPatchBytes;
                }
                else _pooledBroadcastOp.PatchBytes = default;
                if (anyTriggerPatch) StashTriggerPayloads(fanOutTriggers!, patch: false);
                broadcastPatchBytes = PackBytes(Context.Serializer, _pooledBroadcastOp);
                if (anyTriggerPatch) RestoreTriggerPayloads(fanOutTriggers!, patch: false);
                _pooledBroadcastOp.ReplayPayload = origReplay;
                _pooledBroadcastOp.PatchBytes = origPatch;
            }

            // Stash outgoing bytes for EntityGrain to pick up via TakeOutgoing*.
            _outgoingResponse = responseBytes;
            _outgoingBroadcastReplay = broadcastReplayBytes;
            _outgoingBroadcastPatch = broadcastPatchBytes;

            return new HandleCallResult
            {
                ResponseBytes = responseBytes,
                ResultBytes = result.ResultBytes,
                BroadcastReplayBytes = broadcastReplayBytes,
                BroadcastPatchBytes = broadcastPatchBytes,
                CrossEntityCalls = crossEntityCalls,
                ForcePersist = result.ForcePersist || anyTriggerForcePersist,
                Error = null,
            };
        }
        catch (Exception ex)
        {
            Logger.ProviderCallError(ex, call.MethodId);
            var rejected = IsRejection(ex);
            // A refusal gives its sequence number back (EntityGrain.SettleFailedCallAsync). Taken
            // back here already, so the failure record sits after the last applied operation
            // instead of sharing a number with the next one.
            if (rejected && entitySequenceNumber != 0) CurrentEntitySequence = entitySequenceNumber - 1;
            ReportCallFailure(isClientOriginated
                    ? SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Rpc
                    : SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.CrossEntity,
                call, ex, ex.Message, rejected, inTrigger ? runningTrigger : (ushort?)null);
            // Build an error-only response op so the wire payload is well-formed (client
            // dispatchers always Unpack OpBytes). Error path stays byte[]-backed (Ref=0):
            // hot path is the success branch, error allocations are not on a budget.
            ResetMetaOperation(_pooledResponseOp);
            _pooledResponseOp.MethodId = call.MethodId;
            _pooledResponseOp.Error = ex.Message;
            var errBytes = PackBytes(Context.Serializer, _pooledResponseOp);
            _outgoingResponse = errBytes;

            // Before the capture the method's own list is still the context's; a trigger that threw
            // still holds its calls there, not yet appended.
            var committed = crossEntityCalls ?? MetaContext.CrossEntityCalls;
            if (inTrigger && MetaContext.CrossEntityCalls is { Count: > 0 } triggerCalls && !ReferenceEquals(committed, triggerCalls))
            {
                committed = committed == null ? new List<CrossEntityOperationInfo>() : new List<CrossEntityOperationInfo>(committed);
                committed.AddRange(triggerCalls);
            }
            return new HandleCallResult
            {
                ResponseBytes = errBytes,
                Error = ex.Message,
                Rejected = IsRejection(ex),
                CrossEntityCalls = committed,
            };
        }
        finally
        {
            // A method or trigger that threw left its patch wrapper set; the next call would
            // otherwise run through the patch-tracked copy into a dead patch tree.
            MetaContext.PatchWrapper = null;
            MetaContext.ClientDebug = null;
            MetaContextAccessor.Current = null;
        }
    }

    /// <summary>Adds cross-entity calls a callee made in turn to the running operation's list.</summary>
    public void AppendCrossEntityCalls(List<CrossEntityOperationInfo> calls) => MetaContext?.AppendCrossEntityCalls(calls);

    /// <summary>
    /// Self-call dispatcher: a cross-entity call whose target resolves to this grain runs
    /// here instead of through Orleans (which would deadlock — EntityGrain is non-reentrant).
    /// The nested op gets its own replay buffer and <c>CrossEntityCalls</c> list but shares
    /// state, randoms, and the outer's <c>PatchWrapper</c> so the patch tree stays one-per-RPC
    /// from the client's perspective. Returns a <see cref="CrossEntityOperationInfo"/> shaped
    /// identically to the real cross-entity path so replay sees no difference.
    /// </summary>
    public async Task<CrossEntityOperationInfo> HandleNestedCallAsync(string targetEntityId, ushort methodId, byte[] argsBytes)
    {
        if (MetaContext == null)
            throw new InvalidOperationException("Provider not initialized.");

        // Push nested writer/debug/crossEntityCalls — saves outer state, starts fresh inner op.
        // Inner-call replay bytes are discarded (matches the CrossEntityCallInfo shape produced
        // by the real grain-RPC path, which also doesn't ship the target's full replay payload
        // back through the cross-entity tuple — only ResultBytes does).
        var frame = MetaContext.PushNestedOperation();

        DispatchResult result;
        var outerKind = DispatchKind;
        // Server-internal like any cross-entity hop: a GenerateClientApi = false target is reachable.
        var outerIsClientCall = MetaContext.IsClientCall;
        try
        {
            // Sibling nested call.
            DispatchKind = SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Nested;
            MetaContext.IsClientCall = false;
            result = await DispatchCall(methodId, argsBytes);
        }
        finally
        {
            MetaContext.IsClientCall = outerIsClientCall;
            DispatchKind = outerKind;
            // Always pop, even on exception, to keep outer recorder state coherent. Calls the
            // nested op made to other entities join the outer list, ahead of the self-call entry.
            MetaContext.PopNestedOperation(frame, out var nestedCrossEntityCalls);
            MetaContext.AppendCrossEntityCalls(nestedCrossEntityCalls);
        }

        return new CrossEntityOperationInfo {
            EntityId = targetEntityId,
            MethodId = methodId,
            ResultBytes = result.ResultBytes,
            EntitySequenceNumber = 0,  // self-call shares outer's sequence; no separate seq increment
            StateTypeId = ServerSignature?.StateTypeIdOfMethod(methodId) ?? ClientSignatureAnnotated.UnknownClientStateTypeId,
        };
    }

    // Per-method validation (is-a-query-method, IsClientCallable, IsOpenAccessQuery +
    // access-policy ladder) is emitted by the generator as a HandleQueryAsync override that
    // runs an inline switch before delegating to base. Generated only when the project has
    // at least one query method; base behaviour without an override rejects all calls since
    // there's nothing to dispatch.
    public virtual ValueTask<QueryCallResponse> HandleQueryAsync(RpcCall call)
        => RunQueryAsync(call, fromEntity: false);

    // Server-internal: another entity's Query call. The generated override admits only query
    // method ids — a mutating method run here would change state with no broadcast and no
    // persistence. Client access policy and [RequirePermission] are not applied: the calling
    // entity's own public method already authorized the client, same as cross-entity calls.
    public virtual ValueTask<QueryCallResponse> HandleQueryFromEntityAsync(RpcCall call)
        => new(new QueryCallResponse { Error = $"Method id {call.MethodId} is not a query method" });

    protected async ValueTask<QueryCallResponse> RunQueryAsync(RpcCall call, bool fromEntity)
    {
        if (MetaContext == null || Context == null)
            return new QueryCallResponse { Error = "Provider not initialized" };

        // 0.24.0+ Migration policy keyed by ushort MethodId — generated overrides switch on
        // GameMethodIds constants. No name plumbing on the hot path.
        bool skipMigration = ShouldSkipMigration(call.MethodId);
        int? schemaCap = null;
        // Pin locks schema for Private/Shared with an active pin; Global substitutes
        // CurrentClientVersion as the migration driver instead of the caller's own version.
        bool pinLocksMigration = ActiveConfigPins.Count > 0 && Scope != EntityScope.Global;
        // The version this query's configs resolve under (below): migration follows the same one.
        var queryDriver = Scope == EntityScope.Global
            ? ResolveMigrationDriverForGlobal(call.CallerClientVersion)
            : fromEntity ? EffectiveCallerVersion(call) : call.CallerClientVersion;
        if (!skipMigration && !pinLocksMigration)
        {
            var methodCap = GetMethodMinStateVersion(call.MethodId);
            var clientCap = ComputeSchemaCapForClient(queryDriver);
            schemaCap = methodCap.HasValue && clientCap.HasValue
                ? System.Math.Min(methodCap.Value, clientCap.Value)
                : (methodCap ?? clientCap);
        }

        // Queries don't go through HandleCallAsync, so the lazy-migration check is duplicated
        // here. EntityGrain doesn't see LazyMigrationCompleted on the query path, so we
        // persist inline via SaveStateHandler when migration ran.
        if (!skipMigration && !pinLocksMigration)
        {
            if (await CheckAndRunLazyMigrationAsync(queryDriver, schemaCap) && SaveStateHandler != null)
                await SaveStateHandler();
        }

        if (skipMigration)
        {
            var floorCaller = fromEntity ? EffectiveCallerVersion(call) : call.CallerClientVersion;
            await WarmSchemaFloorConfigsAsync(CurrentStateSchemaVersion, floorCaller);
            // `!`: the floor accessor returns object?[] because a [ServiceConfig] slot with no
            // registered provider stays null, while MetaContext.Configs is IReadOnlyList<object>.
            // The disagreement is benign — ServiceConfigLookup.Find skips non-matching entries,
            // null included — and closing it properly would widen ICrossEntityResolver and
            // IMetaServiceResolver, a source break for a nullability annotation.
            MetaContext.Configs = GetSchemaFloorServiceConfigsForClient(CurrentStateSchemaVersion, floorCaller)!;
            MetaContext.ConfigVersions = GetSchemaFloorServiceConfigVersionsForClient(CurrentStateSchemaVersion, floorCaller);
        }
        else
        {
            // A cross-entity hop with no client version behind it resolves against the entity
            // owner's, same as a cross-entity HandleCallAsync.
            var callerVersion = fromEntity ? EffectiveCallerVersion(call) : call.CallerClientVersion;
            if (fromEntity && string.IsNullOrEmpty(call.CallerClientVersion))
                await InitializeConfigsAsync(callerVersion);
            await WarmConfigCachesAsync(callerVersion);
            MetaContext.Configs = GetCachedServiceConfigsForClient(callerVersion);
            MetaContext.ConfigVersions = GetCachedServiceConfigVersionsForClient(callerVersion);
        }

        MetaContext.Version = CurrentStateSchemaVersion;

        try
        {
            // Set up minimal context for the query (read-only)
            MetaContext.CallerId = call.CallerId;
            MetaContext.CallerClientVersion = fromEntity ? EffectiveCallerVersion(call) : call.CallerClientVersion;
            // A cross-entity query runs inside the caller's operation — share its clock.
            MetaContext.ServerTimeTicks = fromEntity ? call.ServerTimeTicks : DateTime.UtcNow.Ticks;
            MetaContext.IsClientCall = !fromEntity;
            MetaContextAccessor.Current = MetaContext;
            // A query records no replay, but the recorders around cross-entity queries,
            // GetState<T> and [ServerMetaService] bridges still write — into a null writer, as for
            // a signal, instead of failing on a writer with no operation in progress.
            MetaContext.SignalMode = true;

            // Reclaim any pool buffers / outgoing tokens left over from the previous call.
            FlushPendingNamedScrollReturns();
            _scratchPool.Reset();
            (Context.Serializer as Memory.IServerMetaSerializer)?.ResetScratch();

            // Dispatch the call — same dispatcher, but no replay/random/broadcast machinery.
            // result.ResultBytes is byte[]-backed (dispatcher no longer uses PooledPayload
            // for intermediate dispatcher results); the byte[] survives the EntityGrain →
            // SessionManager grain hop normally and reaches the client.
            DispatchKind = SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Query;
            var result = await DispatchCall(call.MethodId, call.Payload);

            return new QueryCallResponse
            {
                Success = true,
                ResultBytes = result.ResultBytes
            };
        }
        catch (Exception ex)
        {
            Logger.ProviderCallError(ex, call.MethodId);
            ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Query, call, ex, ex.Message, IsRejection(ex));
            return new QueryCallResponse { Error = ex.Message };
        }
        finally
        {
            MetaContext.SignalMode = false;
            MetaContextAccessor.Current = null;
        }
    }

    // Per-method classification (IsQueryMethod / IsSignalMethod / IsOpenAccessQuery /
    // IsClientCallable) deliberately lives inline in the generator-emitted Handle*Async
    // overrides, not as virtual lookups here — each switch contains exactly the methods it
    // needs to gate, and projects without those gate flavours emit zero validation code.

    /// <summary>
    /// Handle a signal call. Dispatches the method through <see cref="DispatchSignal"/> but skips
    /// replay recording, broadcasts, random state tracking, persistence, and response generation.
    /// Bridges called from inside the signal body are wrapped by their normal Recorder, but the
    /// Recorder writes into <see cref="NullServerRecordContext"/> — real side-effects still happen,
    /// recording is a no-op.
    /// Errors are caught and logged — they do not propagate back to the client (fire-and-forget).
    /// </summary>
    // Per-method validation (is-a-signal-method, IsClientCallable, access-policy ladder) is
    // emitted by the generator as a HandleSignalAsync override that runs before base.
    // Generated only when the project has at least one signal method.
    public virtual async ValueTask HandleSignalAsync(RpcCall call)
    {
        if (MetaContext == null || Context == null)
        {
            Logger.ProviderCallError(new InvalidOperationException("Provider not initialized"), call.MethodId);
            return;
        }

        try
        {
            MetaContext.CallerId = call.CallerId;
            MetaContext.CallerClientVersion = call.CallerClientVersion;
            MetaContext.ServerTimeTicks = DateTime.UtcNow.Ticks;
            MetaContext.IsClientCall = true; // signals always come from clients
            // A signal reads [ServiceConfig] and config-aware transformers like any call: bind the
            // caller's configs, or it reads null on a cold grain and the last call's on a warm one.
            await WarmConfigCachesAsync(call.CallerClientVersion);
            MetaContext.Configs = GetCachedServiceConfigsForClient(call.CallerClientVersion);
            MetaContext.ConfigVersions = GetCachedServiceConfigVersionsForClient(call.CallerClientVersion);
            MetaContext.Version = CurrentStateSchemaVersion;
            // Enable signal mode so any bridge Recorder's Writer.Write becomes a no-op
            // (the payload produced during signal execution has no consumer).
            MetaContext.SignalMode = true;
            MetaContextAccessor.Current = MetaContext;

            // 0.24.0+ DispatchSignal keyed by methodId — generated override switches on
            // GameMethodIds constants per signal method on this provider's services.
            await DispatchSignal(call.MethodId, call.Payload);
        }
        catch (Exception ex)
        {
            // Signal is fire-and-forget by contract — log and swallow so the entity grain
            // does not see an exception that would become a transport-level error on the session.
            Logger.ProviderCallError(ex, call.MethodId);
            ReportCallFailure(SharedMeta.Server.Core.Diagnostics.MetaDispatchKind.Signal, call, ex, ex.Message, IsRejection(ex));
        }
        finally
        {
            MetaContext.SignalMode = false;
            MetaContextAccessor.Current = null;
        }
    }

    public byte[] GetStateBytes()
    {
        if (Context == null || State == null) return [];
        // Snapshot / persistence — caller owns the byte[] past the grain method.
        return Context.Serializer.PackForExternalUsage(State);
    }

    public byte[] GetServerRandomBytes()
    {
        if (Context == null) return [];
        return Context.Serializer.PackForExternalUsage(_serverRandom);
    }

    public byte[] GetOptimisticRandomBytes()
    {
        if (Context == null) return [];
        return Context.Serializer.PackForExternalUsage(_optimisticRandom);
    }

    public byte[] GetNamedRandomsBytes()
    {
        if (Context == null || _namedRandoms.Length == 0) return [];
        return Context.Serializer.PackForExternalUsage(_namedRandoms);
    }

    public async Task<int> InitializeStateAsync(int currentVersion)
    {
        if (MetaContext == null) return currentVersion;

        await BindConfigsForInitAsync();

        // Set up ServerRandom so [MetaInit] methods can use it
        MetaContext.ServerRandom = new MetaRandomRecorder(_serverRandom, MetaContext);
        MetaContext.Random = _optimisticRandom;
        MetaContext.NamedRandoms = _namedRandomsView;
        MetaContext.Version = currentVersion;
        MetaContextAccessor.Current = MetaContext;
        MetaContext.BeginOperation();

        try
        {
            var newVersion = await RunInitAsync(currentVersion);
            CurrentStateSchemaVersion = newVersion;
            MetaContext.Version = newVersion;
            return newVersion;
        }
        finally
        {
            MetaContext.EndOperation(); // discard replay payload (init is server-only)
            MetaContextAccessor.Current = null;
            MetaContext.ServerRandom = null;
        }
    }

    /// <summary>
    /// [MetaInit] reads configs through the same context as a method body, but init runs before
    /// any dispatch has set them: on a fresh entity they were null (NRE on the first
    /// <c>[ServiceConfig]</c> read), on an active one they were whatever the previous call left,
    /// possibly resolved for another client. Binds them for the version driving this init — the
    /// same resolution a dispatch under that version would see. [MetaStateVersion] steps still
    /// override per step inside <see cref="RunInitAsync"/>.
    /// </summary>
    private async Task BindConfigsForInitAsync()
    {
        var version = string.IsNullOrEmpty(MigrationClientVersion) ? OwnerClientVersion : MigrationClientVersion;
        if (!CanResolveConfigsFor(version)) return;

        await WarmConfigCachesAsync(version);
        MetaContext!.Configs = GetCachedServiceConfigsForClient(version);
        MetaContext.ConfigVersions = GetCachedServiceConfigVersionsForClient(version);
    }

    /// <summary>
    /// True when the per-call config getters can resolve for <paramref name="clientVersion"/>
    /// without throwing. Init with no resolvable version leaves the context as it is rather than
    /// failing — the entity may have no configs that init reads at all. Generated providers
    /// override when the state has any config provider; default: nothing to bind.
    /// </summary>
    protected virtual bool CanResolveConfigsFor(string? clientVersion) => false;

    /// <summary>
    /// Override in generated code to call [MetaInit] methods.
    /// ServerRandom and Config are available during this call.
    /// When the state declares [MetaStateVersion] attributes, the generated override calls
    /// each service's [MetaInit] with the config pinned to the transition version.
    /// </summary>
    protected virtual Task<int> RunInitAsync(int currentVersion)
    {
        return Task.FromResult(currentVersion);
    }

    public virtual void OnDeactivating() { }

    /// <summary>
    /// Access policy for this entity type. Default: Open.
    /// Generated providers override for OwnerOnly or Authorized.
    /// </summary>
    public virtual EntityAccessPolicy AccessPolicy => EntityAccessPolicy.Open;

    /// <summary>
    /// App version of the client this entity belongs to, supplied by <c>EntityGrain</c> from its
    /// persisted subscribers. Stands in for the caller's version on server-originated calls, which
    /// have no client behind them.
    /// </summary>
    /// <remarks>
    /// Acting on a player's entity under the server's own current version would run logic that
    /// player's build may not have, and could advance state migration past what their client can
    /// read — so the owner's version is the honest anchor. Every config the call resolves comes
    /// from this one version, which is what keeps a multi-config entity internally consistent.
    /// Null when the entity has never had a subscriber; resolution then falls back to the server
    /// default, since there is no player to be wrong about.
    /// </remarks>
    public string? OwnerClientVersion { get; set; }

    /// <summary>
    /// Version to resolve this call's configs against: the caller's own when a client is behind it
    /// (or the server API was given an explicit one), otherwise the entity owner's.
    /// </summary>
    protected string? EffectiveCallerVersion(RpcCall call)
        => string.IsNullOrEmpty(call.CallerClientVersion) ? OwnerClientVersion : call.CallerClientVersion;

    /// <summary>
    /// Per-call resolution of every <c>[ServiceConfig]</c> entry of the state, in
    /// <see cref="ServiceConfigTypes"/> order. Default returns empty (no configs declared);
    /// generated providers override this with one two-level cache per declared type
    /// (client version → resolved version → instance), each independently versioned/published.
    /// </summary>
    protected virtual object[] GetCachedServiceConfigsForClient(string? clientVersion) => System.Array.Empty<object>();

    /// <summary>
    /// Resolved <see cref="MetaConfigVersion"/> for each <see cref="GetCachedServiceConfigsForClient"/>
    /// entry, same positional order. Default returns empty.
    /// </summary>
    protected virtual MetaConfigVersion[] GetCachedServiceConfigVersionsForClient(string? clientVersion) => System.Array.Empty<MetaConfigVersion>();

    /// <summary>
    /// The state's <c>[ServiceConfig]</c> types, in the same order as every per-config array this
    /// provider returns (<see cref="GetCachedServiceConfigVersionsForClient"/>,
    /// <see cref="MetaContext{TState}.Configs"/>, …). The order is local to this process; it is
    /// turned into keyed <see cref="ConfigVersionEntry"/> lists before anything leaves it.
    /// </summary>
    public virtual System.Type[] ServiceConfigTypes => System.Type.EmptyTypes;

    /// <summary>Keys a per-config version array (in <see cref="ServiceConfigTypes"/> order) for the wire.</summary>
    public List<ConfigVersionEntry>? ToConfigVersionEntries(IReadOnlyList<MetaConfigVersion>? versions)
    {
        var types = ServiceConfigTypes;
        if (versions == null || types.Length == 0) return null;
        var count = System.Math.Min(types.Length, versions.Count);
        var entries = new List<ConfigVersionEntry>(count);
        for (int i = 0; i < count; i++)
            entries.Add(ConfigVersionEntry.For(types[i], versions[i]));
        return entries;
    }

    /// <summary>
    /// Effective versions the framework dispatches under for a subscriber, one per
    /// <c>[ServiceConfig]</c> entry in <see cref="ServiceConfigTypes"/> order. Private/Shared:
    /// the pin when pinned, else the joiner's resolved version (which becomes the pin on first
    /// subscribe). Global: <see cref="IConfigVersionResolver.CurrentClientVersion"/> resolution,
    /// ignoring the joiner's own version. Shipped on the subscribe response so the client
    /// materializes the configs the server will use.
    /// </summary>
    public virtual MetaConfigVersion[] ResolveEffectiveServiceConfigVersions(string? clientVersion)
        => GetCachedServiceConfigVersionsForClient(clientVersion);

    /// <summary>
    /// Versions a client's code was built for, one per <c>[ServiceConfig]</c> entry in
    /// <see cref="ServiceConfigTypes"/> order: resolved from its app version through each
    /// config's <c>[MetaConfigVersion]</c> rules alone — no pin, no Global substitution. Compared
    /// with <see cref="ResolveEffectiveServiceConfigVersions"/> by the structure-boundary check.
    /// </summary>
    public virtual MetaConfigVersion[] ResolveClientServiceConfigVersions(string? clientVersion)
        => System.Array.Empty<MetaConfigVersion>();

    /// <summary>Called by generated <see cref="OnDeactivating"/> overrides to drop the per-call config cache.</summary>
    protected virtual void ClearConfigCache() { }

    /// <summary>
    /// Drops the per-call config caches when any config provider's
    /// <see cref="IMetaConfigProvider{TConfig}.PublishGeneration"/> moved since the last check.
    /// Returns true when it dropped them.
    /// </summary>
    protected virtual bool DropConfigCachesIfRepublished() => false;

    /// <summary>
    /// Fills the per-call config caches for <paramref name="clientVersion"/> through
    /// <c>GetConfigAsync</c>, so the synchronous per-call getters that follow only read. Without
    /// it, an async-backed provider fails those getters for any version it has not materialized —
    /// e.g. right after a publish on a still-active entity. Cheap on a warm cache.
    /// </summary>
    public virtual Task WarmConfigCachesAsync(string? clientVersion) => Task.CompletedTask;

    /// <summary>
    /// Returns true when the client's resolved configs are high enough for the entity's
    /// current state schema: every <c>[MetaStateVersion(..., Breaking = true)]</c> condition of a
    /// reached schema step, each resolved through its own config's provider. Called by
    /// EntityGrain during SubscribeAsync — if false the subscribe is rejected so the client
    /// knows to upgrade, and <paramref name="requirement"/> names the first unmet condition
    /// (e.g. <c>"MyGame.ExpeditionConfig &gt;= 2.0"</c>).
    /// Default returns true (no schema requirements).
    /// </summary>
    public virtual bool IsClientConfigCompatible(string? callerClientVersion, out string? requirement)
    {
        requirement = null;
        return true;
    }

    /// <summary>
    /// Check if a player is authorized to subscribe to this entity.
    /// Default: Open → true, OwnerOnly → entityId == playerId, Authorized → false (must be overridden).
    /// Generated providers override for Authorized to call service.IsAuthorized(playerId).
    /// </summary>
    public virtual Task<bool> CheckAccessAsync(string playerId)
    {
        return AccessPolicy switch
        {
            EntityAccessPolicy.Open => Task.FromResult(true),
            EntityAccessPolicy.OwnerOnly or EntityAccessPolicy.UserOwned
                => Task.FromResult(Context.EntityId == playerId),
            _ => Task.FromResult(false) // Authorized without override → deny by default
        };
    }
}
