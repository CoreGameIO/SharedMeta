using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Random;

namespace SharedMeta.Core
{
    /// <summary>
    /// Base context for executing shared meta logic.
    /// Implementations differ for Client (Replay) and Server (Real).
    /// </summary>
    public abstract class MetaContext
    {
        /// <summary>
        /// Gets the strongly-typed state of the current entity.
        /// </summary>
        public abstract object StateObject { get; }

        /// <summary>
        /// Read-only access to another entity's state.
        /// On Server: calls target entity grain ([AlwaysInterleave]), records bytes for replay.
        /// On Client (replay): reads pre-recorded bytes from replay payload.
        /// Returns null if entity doesn't exist or isn't activated.
        /// </summary>
        /// <typeparam name="TEntityState">The state type of the target entity.</typeparam>
        /// <param name="entityId">The target entity's ID.</param>
        public abstract Task<TEntityState?> GetState<TEntityState>(string entityId) where TEntityState : class, ISharedState;

        /// <summary>
        /// True if executing on the Server (authoritative), False if Client (Replay/Optimistic).
        /// </summary>
        public virtual bool IsServer => false;

        /// <summary>
        /// True if context is currently replaying from a payload (broadcast replay).
        /// Used by generated code to distinguish broadcast replay from CrossOptimistic local execution.
        /// Both have CrossEntityResolver set, but only broadcast has IsReplaying = true.
        /// </summary>
        public virtual bool IsReplaying => false;

        /// <summary>
        /// The ID of the caller making the current request.
        /// On Server: Set from transport layer (SignalR ConnectionId, Orleans caller grain, etc.)
        /// On Client: Set to the local client ID.
        /// </summary>
        public string? CallerId { get; set; }

        /// <summary>
        /// App version of the originating client for the current call. Propagated from
        /// <see cref="SharedMeta.Core.Transport.RpcCall.CallerClientVersion"/> on the server, and
        /// across cross-entity boundaries so the target entity sees the same version as the
        /// session-level call. Used by <c>ComputeSchemaCapForClient</c> to avoid premature
        /// migration when a chain of cross-entity calls activates a fresh target entity.
        /// On Client: typically null (the client knows its own version directly).
        /// </summary>
        public string? CallerClientVersion { get; set; }

        /// <summary>
        /// 0.26.6+ Client-supplied <see cref="PayloadDebug"/> for the current call (piggybacked
        /// on <c>RpcCall.Debug</c>). Read by generated server-side dispatchers when a method is
        /// annotated <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c> — they compare
        /// <see cref="PayloadDebug.PreStateCrc"/> / <see cref="PayloadDebug.PostStateCrc"/>
        /// against their own snapshots. Null = client didn't request a deep-state check.
        /// Reset to null between calls by the host (<c>MetaProviderBase.HandleCallAsync</c> /
        /// LocalBackend <c>LocalEntity.HandleCallAsync</c>).
        /// </summary>
        public PayloadDebug? ClientDebug { get; set; }

        /// <summary>
        /// True when the active call is the server-side execution of a CrossOptimistic method
        /// (i.e. the client already executed it locally and the server is verifying/replaying).
        /// Propagated across cross-entity boundaries so the target's
        /// <c>DistributeBroadcasts</c> can decide whether to exclude the originating caller:
        /// for CrossOptimistic the cross-call's effect on the target is already inlined in the
        /// outer call's replay payload, so a duplicate broadcast would double-apply on the
        /// caller's client; for other modes the caller relies on that broadcast to learn the
        /// target's state change.
        /// </summary>
        public bool IsCrossOptimistic { get; set; }

        /// <summary>
        /// The entity ID of the current entity.
        /// Used for cross-entity calls and self-identification.
        /// </summary>
        public string? EntityId { get; set; }

        /// <summary>
        /// Synchronized server time (UTC ticks) for deterministic time access.
        /// On Server: set from client's captured time (RpcCall.ServerTimeTicks).
        /// On Client: set before local execution (Optimistic) or replay (Server/Broadcast).
        /// Services access via MetaContextAccessor.Current.ServerTimeTicks.
        /// </summary>
        public long ServerTimeTicks { get; set; }

        /// <summary>
        /// 0.20.0 (server-side only): true when the active call originated from a direct
        /// client RPC (<c>EntityGrain.HandleCallAsync</c> / <c>HandleQueryAsync</c> /
        /// <c>HandleSignalAsync</c>); false when it came in via cross-entity
        /// (<c>HandleCallFromEntityAsync</c>). Generated dispatcher cases for
        /// <c>[MetaMethod(GenerateClientApi = false)]</c> methods inline-check this flag and
        /// reject the call when true. Sibling-bypass dispatches the in-process typed caller
        /// and never reaches a dispatcher, so this flag is irrelevant to that path. On the
        /// client this property is unused and stays at its default (true).
        /// </summary>
        public bool IsClientCall { get; set; } = true;

        /// <summary>
        /// Cross-entity resolver for CrossOptimistic mode.
        /// When set, generated GetI{Service}(entityId) returns LocalEntityCaller
        /// instead of EntityReplayer, enabling local cross-entity execution.
        /// </summary>
        public ICrossEntityResolver? CrossEntityResolver { get; set; }

        /// <summary>
        /// Client, CrossOptimistic: the cross-entity calls this call (and the calls nested in it)
        /// ran locally, in completion order, for comparison with the server's. Owned by the outer
        /// call; nested target contexts share the same list. Null elsewhere.
        /// </summary>
        public List<CrossEntityLocalResult>? CrossEntityResults { get; set; }

        /// <summary>
        /// Client, CrossOptimistic: position of the cross-entity call this context runs, see
        /// <see cref="CrossEntityLocalResult.Path"/>. Null for the outer call itself.
        /// </summary>
        public string? CrossCallPath { get; set; }

        /// <summary>
        /// Client: the outer call is predicted again on newer copies of some of its entities; tells
        /// which cross-entity calls to run and which to answer from the record. Null otherwise.
        /// </summary>
        public ICrossCallReplay? CrossCallReplay { get; set; }

        private int _nextCrossCall;

        /// <summary>
        /// Client, CrossOptimistic: position of the next cross-entity call made from this context.
        /// Every call takes one, also those not run locally: the server counts them all.
        /// </summary>
        public string NextCrossCallPath()
        {
            var ordinal = (_nextCrossCall++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return CrossCallPath == null ? ordinal : CrossCallPath + "." + ordinal;
        }

        /// <summary>
        /// Optimistic deterministic random. Runs identically on client and server.
        /// Access via Context.Random.Next(100) in service implementations.
        /// </summary>
        public IMetaRandom? Random { get; set; }

        /// <summary>
        /// Server-only random. On server: generates real values (recorded to replay payload).
        /// On client: reads pre-recorded values from replay payload.
        /// Access via Context.ServerRandom.Next(100) in service implementations.
        /// </summary>
        public IMetaRandom? ServerRandom { get; set; }

        /// <summary>
        /// Named deterministic randoms declared via <see cref="NamedRandomAttribute"/> on the entity state.
        /// Positional: index corresponds to attribute declaration order on the state class.
        /// Generated context properties access this list by literal index (e.g. Context.NamedRandoms[0]).
        /// Semantics mirror <see cref="Random"/> (same algorithm and seed on server and client).
        /// Null or empty when the state has no [NamedRandom] attributes.
        /// </summary>
        public IReadOnlyList<IMetaRandom>? NamedRandoms { get; set; }

        /// <summary>
        /// Logger for meta methods. On server: the grain's ILogger, prefixed with the entity id.
        /// On client: <see cref="MetaLog.Logger"/>.
        /// </summary>
        public ILogger Log { get; set; } = NullLogger.Instance;

        /// <summary>
        /// Identity of the call being executed — call id (W3C trace id), caller, entity, method —
        /// for attaching to business / analytics events. The same call id is in the log scope of
        /// <see cref="Log"/>. Null outside a call.
        /// </summary>
        public Diagnostics.MetaCallContext? Call => Diagnostics.MetaCallContext.Current;

        /// <summary>
        /// State schema version of the current entity, as recorded by <c>[MetaInit]</c>.
        /// Set by the framework before each call/init dispatch. <c>0</c> until the entity has
        /// completed its first init. During a migration step, reflects the version <em>before</em>
        /// the step runs (i.e. the source version for the <c>[MetaInit]</c> being dispatched).
        /// </summary>
        public int Version { get; set; }

        /// <summary>
        /// Configs declared via <see cref="ServiceConfigAttribute"/>, resolved synchronously in
        /// every execution mode. Null or empty when no service on this entity declares any.
        /// <list type="bullet">
        ///   <item>During a regular call: the per-caller resolved versions (per <c>[MetaConfigVersion]</c> rules).</item>
        ///   <item>During a <c>[MetaInit]</c> / <c>[MetaStateVersion]</c> step: the triggering client's resolved versions — steps are not pinned to their threshold config.</item>
        ///   <item>During a <c>[NoMigrate]</c> call: the floor versions matching the entity's persisted state schema.</item>
        /// </list>
        /// <para>
        /// The list is per ENTITY, not per service: several services can share one state, and this
        /// holds the union of their declarations, deduplicated by type. Read it through
        /// <see cref="GetServiceConfig{TConfig}"/> — a service's own declaration order is not this
        /// list's order, so a service-local index would address another service's config.
        /// </para>
        /// </summary>
        public IReadOnlyList<object>? Configs { get; set; }

        /// <summary>
        /// The <see cref="Configs"/> entry of type <typeparamref name="TConfig"/>.
        /// </summary>
        public TConfig? GetServiceConfig<TConfig>() where TConfig : class
            => ServiceConfigLookup.Find<TConfig>(Configs);

        /// <summary>
        /// Resolved <see cref="MetaConfigVersion"/> for each entry in <see cref="Configs"/>,
        /// same positional order.
        /// </summary>
        public IReadOnlyList<MetaConfigVersion>? ConfigVersions { get; set; }

        /// <summary>
        /// Force-persist the current entity state mid-method.
        /// On server: persists state to storage immediately.
        /// On client: no-op (returns completed task).
        /// Use for pseudo-transactional patterns where state must be saved before continuing.
        /// </summary>
        public virtual Task SaveStateAsync() => Task.CompletedTask;

        /// <summary>
        /// Patch wrapper for ServerPatch mode. Non-null when patch tracking is active.
        /// The actual type is generated (e.g., GameStatePatchWrapper).
        /// </summary>
        public object? PatchWrapper { get; set; }

        /// <summary>
        /// True when patch tracking is active (ServerPatch mode).
        /// </summary>
        public bool IsPatchTracking => PatchWrapper != null;

        /// <summary>
        /// Serializer for PatchState wrappers and general use.
        /// </summary>
        public abstract IMetaSerializer MetaSerializer { get; }

        // ============================================
        // Logging Convenience Methods
        // ============================================

        // Message templates ("{Name}" placeholders), structured on the server. The IsEnabled guard
        // skips the args-state allocation the logger extensions would make for a disabled level.

        public void LogDebug(string template, params object?[] args)
        {
            if (Log.IsEnabled(LogLevel.Debug)) Log.LogDebug(template, args);
        }

        public void LogInfo(string template, params object?[] args)
        {
            if (Log.IsEnabled(LogLevel.Information)) Log.LogInformation(template, args);
        }

        public void LogWarning(string template, params object?[] args)
        {
            if (Log.IsEnabled(LogLevel.Warning)) Log.LogWarning(template, args);
        }

        public void LogError(string template, params object?[] args)
        {
            if (Log.IsEnabled(LogLevel.Error)) Log.LogError(template, args);
        }

        public void LogError(Exception exception, string template, params object?[] args)
        {
            if (Log.IsEnabled(LogLevel.Error)) Log.LogError(exception, template, args);
        }

        // ============================================
        // Service Caching Helpers (used by generated code)
        // ============================================
        
        /// <summary>
        /// Try to get a cached service wrapper.
        /// </summary>
        public abstract bool TryGetCached(Type key, out object? value);
        
        /// <summary>
        /// Cache a service wrapper.
        /// </summary>
        public abstract void CacheService(Type key, object wrapper);
        
        /// <summary>
        /// Resolve a service implementation (server only).
        /// </summary>
        public abstract TService ResolveService<TService>() where TService : class;


        /// <summary>
        /// 0.20.0: Resolve a sibling-service impl instance hosted on the same entity (same
        /// <c>TState</c>, same grain). Wired by <c>EntityGrain.OnActivateAsync</c> to point
        /// at the provider's lazy <c>Get{Name}()</c> getters. Used by generated cross-entity
        /// accessors when the target entity id matches this entity — the call is dispatched
        /// directly on the cached sibling instance with typed args, skipping the cross-entity
        /// serialization+grain-RPC path entirely.
        /// </summary>
        public Func<Type, object?>? SiblingServiceResolver { get; set; }
    }

    /// <summary>
    /// Typed wrapper for convenience.
    /// </summary>
    /// <typeparam name="TState">The state type.</typeparam>
    public abstract class MetaContext<TState> : MetaContext
    {
        public TState State => (TState)StateObject;
    }

    /// <summary>
    /// Interface for server-side recording context.
    /// Used by generated Recorder wrappers.
    /// </summary>
    public interface IServerRecordContext
    {
        IMetaSerializer Serializer { get; }

        /// <summary>
        /// Active payload writer for current operation.
        /// </summary>
        IPayloadWriter Writer { get; }

        /// <summary>
        /// Whether debug info should be recorded.
        /// </summary>
        bool DebugEnabled { get; }

        /// <summary>
        /// Add debug info for current write operation.
        /// </summary>
        void WriteDebugInfo(string info);

        /// <summary>
        /// Start recording a new operation.
        /// </summary>
        void BeginOperation();

        /// <summary>
        /// Complete recording and return the payload as ROM over the writer's internal buffer.
        /// ROM lifetime: valid until the NEXT <see cref="BeginOperation"/> on this context.
        /// </summary>
        ReadOnlyMemory<byte> EndOperation();

        /// <summary>
        /// Return a pool-friendly <see cref="IPayloadWriter"/> for packing cross-entity args.
        /// Implementations reuse a cached instance via <see cref="IPayloadWriter.Reset"/> —
        /// no allocation per call. The returned writer's <see cref="IPayloadWriter.Complete"/>
        /// ROM is valid until the NEXT call to <c>AcquireWriter</c> on this context.
        /// <para>
        /// Default implementation returns a fresh transient writer per call (no pooling). It's
        /// the safe fallback for non-server contexts; <see cref="IPayloadWriter.Dispose"/> on
        /// the returned writer is needed only for transients — pooled implementations make
        /// Dispose a no-op.
        /// </para>
        /// </summary>
        IPayloadWriter AcquireWriter() => Serializer.CreateWriter();

        /// <summary>
        /// Get current debug info and reset.
        /// </summary>
        PayloadDebug? GetAndClearDebug();

        /// <summary>
        /// The entity ID of the current entity.
        /// </summary>
        string? EntityId { get; }

        /// <summary>
        /// Call a method on another entity asynchronously.
        /// Used by generated EntityCaller interfaces for cross-entity communication.
        /// <para>
        /// Args are placed into the target's <c>RpcCall.Payload</c> (<see cref="ReadOnlyMemory{T}"/>).
        /// <c>RpcCall</c> itself is class-level <c>[Immutable]</c>, so Orleans skips the in-silo
        /// defensive deep-copy for the entire DTO — passing scratch-pool slices is safe. The
        /// caller awaits this call so the underlying buffer stays valid until the target returns;
        /// for fire-and-forget see <see cref="CallEntityOneWay"/>.
        /// </para>
        /// </summary>
        /// <param name="targetEntityId">The ID of the target entity.</param>
        /// <param name="methodId">0.24.0+ Server-side global method index from <c>GameMethodIds</c>.
        /// Generated recorders stamp it directly so the target grain doesn't have to resolve
        /// from the string fields. <c>0</c> means legacy path / not provided.</param>
        /// <param name="argsBytes">Serialized method arguments.</param>
        /// <returns>Serialized result bytes (empty for void methods).</returns>
        Task<byte[]> CallEntityAsync(string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes);

        /// <summary>
        /// Read-only cross-entity call, used by generated EntityCaller wrappers for
        /// <c>[MetaMethod(Mode = ExecutionMode.Query)]</c> targets. The target runs the method
        /// without advancing its entity sequence, broadcasting to its subscribers or persisting.
        /// The result is recorded into the caller's replay exactly as with
        /// <see cref="CallEntityAsync"/>, so client-side replay is unchanged.
        /// <para>
        /// Default implementation falls back to <see cref="CallEntityAsync"/>: a full call, which
        /// returns the same result but costs the target a broadcast and a sequence advance.
        /// </para>
        /// </summary>
        Task<byte[]> QueryEntityAsync(string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes)
            => CallEntityAsync(targetEntityId, methodId, argsBytes);

        /// <summary>
        /// 0.22.0+: Fire-and-forget cross-entity call. Used by generated EntityCaller wrappers
        /// for methods marked <c>[MetaMethod(Mode = ExecutionMode.Notification)]</c>. Dispatches
        /// the target grain via an Orleans <c>[OneWay]</c> invocation; the returned Task completes
        /// on send-flush (when the call lands in the target silo's task pool), NOT on receiver
        /// completion. Callers may <c>await</c> to sequence subsequent local work after the
        /// dispatch. No result is recorded into the replay payload — the client-side replayer
        /// for the same call site consumes nothing.
        /// <para>
        /// <b>Lifetime contract:</b> the receiver runs after the source returns (the awaited Task
        /// finishes on send-flush, not on receive), so the underlying bytes MUST outlive the
        /// target's wire-serialization. Callers passing scratch-backed ROM must <c>.ToArray()</c>
        /// before handing it in — for GC-managed <c>byte[]</c> (e.g. <c>MemoryPackSerializer.Serialize</c>
        /// output), the byte[] is already independent and can be passed as-is.
        /// </para>
        /// <para>
        /// Default implementation throws — implementations that don't support OneWay (e.g.
        /// <see cref="NullServerRecordContext"/>) can remain on the default.
        /// </para>
        /// </summary>
        Task CallEntityOneWay(string targetEntityId, ushort methodId, ReadOnlyMemory<byte> argsBytes)
            => throw new NotSupportedException(
                "This IServerRecordContext does not support OneWay cross-entity calls.");

        /// <summary>
        /// Return a per-context-cached <see cref="System.Buffers.IBufferWriter{T}"/> for packing
        /// multi-parameter cross-entity args. Implementations are expected to clear the writer
        /// before returning so the caller starts at offset 0. Avoids the per-call
        /// <c>new ArrayBufferWriter&lt;byte&gt;()</c> allocation in generated EntityRecorder
        /// methods with more than one parameter.
        /// <para>
        /// Default implementation returns a fresh <see cref="System.Buffers.ArrayBufferWriter{T}"/>
        /// — implementations that want zero-alloc cross-entity dispatch should override with a
        /// cleared cached instance. Generated EntityRecorder code calls this; user code should not.
        /// </para>
        /// </summary>
        System.Buffers.IBufferWriter<byte> AcquireArgsBufferWriter()
            => new System.Buffers.ArrayBufferWriter<byte>();

        /// <summary>
        /// Optional diagnostic tap for <c>[ServerMetaService]</c> Recorder wrappers.
        /// Null when no inspector / tracer is attached, keeping the fast path allocation-free.
        /// </summary>
        Diagnostics.IServerServiceCallTap? ServerServiceTap => null;
    }

    /// <summary>
    /// Interface for client-side replay context.
    /// Used by generated Replayer wrappers.
    /// </summary>
    public interface IClientReplayContext
    {
        IMetaSerializer Serializer { get; }
        
        /// <summary>
        /// Active payload reader for current replay.
        /// </summary>
        IPayloadReader Reader { get; }
    }
}
