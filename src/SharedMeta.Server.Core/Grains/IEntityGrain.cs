using System.Collections.Generic;
using Orleans;
using Orleans.Concurrency;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Session;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Non-generic base interface for entity grains.
    /// Used for calls that don't require knowing the state type.
    /// </summary>
    public interface IEntityGrainBase : IGrainWithStringKey
    {
        /// <summary>
        /// Subscribes to this entity. Returns the current snapshot.
        /// <para>
        /// <paramref name="clientSignatureHash"/> = caller's negotiated signature hash (0 =
        /// no negotiation, no annotation). The grain resolves
        /// <see cref="ClientSignatureAnnotated"/> locally via
        /// <see cref="IClientSignatureRegistry.TryGetAnnotatedAsync"/> and refcounts
        /// force-patch contributions so subsequent dispatches activate patch tracking
        /// when needed.
        /// </para>
        /// <para>
        /// <paramref name="clientInstanceId"/> = the subscribing client process; the snapshot then
        /// carries the highest idempotent call of that process it already contains.
        /// </para>
        /// </summary>
        Task<EntitySnapshot> SubscribeAsync(string playerId, ISessionManagerReference sessionManager, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default);

        /// <summary>
        /// 0.24.0+ Client-driven reclaim path. The client claims a previously-held subscription
        /// (entity id + last-known entity sequence number) on Resume. The grain verifies its
        /// persisted state and returns one of three verdicts:
        /// <list type="bullet">
        /// <item><c>Continued</c> — sequence numbers match and the signature hash is unchanged
        /// (or the subscriber entry is gone, as after any transport disconnect). No state shipped;
        /// the grain re-registers the subscriber in full — broadcast binding, client version,
        /// force-patch contributions, config pins.</item>
        /// <item><c>Refreshed</c> — sequence gap or signature change. Behaves like a full
        /// <see cref="SubscribeAsync"/>: migration, schema gate, force-patch refcounts, snapshot.
        /// State + randoms + config version returned.</item>
        /// <item><c>Failed</c> — access policy denied or schema incompatible. Reported with
        /// <c>FailureReason</c>; client surfaces to game via IMetaSubscriptionRecoveryHandler.</item>
        /// </list>
        /// Replaces the older server-driven re-subscribe-from-persisted-state flow; subscriptions
        /// are now owned by the client (single source of truth), the entity grain is the verifier.
        /// </summary>
        Task<SubscriptionResult> ReclaimSubscriptionAsync(string playerId, ISessionManagerReference sessionManager, long lastKnownEntitySequence, string? clientVersion = null, ulong clientSignatureHash = 0, Guid clientInstanceId = default);

        /// <summary>
        /// Check-only: whether this entity applied the idempotent call keyed by
        /// (<paramref name="playerId"/>, <paramref name="clientInstanceId"/>,
        /// <paramref name="callCounter"/>) and still keeps its mark. False for a method that is not
        /// idempotent, whatever key it carries. Never executes anything — the session asks it for a
        /// resend it already dispatched once but can no longer answer from cache.
        /// </summary>
        Task<bool> IsCallAppliedAsync(string playerId, Guid clientInstanceId, ushort methodId, long callCounter);

        /// <summary>
        /// Unsubscribe from this entity.
        /// </summary>
        Task UnsubscribeAsync(string playerId);

        /// <summary>
        /// Handle an RPC call from a player.
        /// Broadcasts to ALL EXCEPT caller (caller receives direct response).
        /// </summary>
        ValueTask<EntityCallResult> HandleCallAsync(RpcCall call);

        /// <summary>
        /// Handle a call from another entity (cross-entity call).
        /// Broadcasts to ALL (including caller entity's subscribers).
        /// Returns a slim <see cref="CrossEntityCallReturn"/> — source grain only needs
        /// ResultBytes / EntitySequenceNumber / Error, not the full pre-serialized
        /// MetaOperation that <c>HandleCallAsync</c> sends to SessionManager.
        /// </summary>
        ValueTask<CrossEntityCallReturn> HandleCallFromEntityAsync(RpcCall call);

        /// <summary>
        /// Fire-and-forget cross-entity call entry. <c>[OneWay]</c> suppresses the reply
        /// envelope so the source grain dispatches and continues. Target executes the same
        /// body as <see cref="HandleCallFromEntityAsync"/>; result discarded, errors logged
        /// on target. Used for <c>[MetaMethod(Mode = ExecutionMode.Notification)]</c>.
        /// </summary>
        [OneWay]
        Task HandleCallFromEntityOneWayAsync(RpcCall call);

        /// <summary>
        /// Execute a query call (no subscription required).
        /// Read-only: no state sync, no broadcasts, no replay, no sequence number changes.
        /// </summary>
        ValueTask<QueryCallResponse> HandleQueryAsync(RpcCall call);

        /// <summary>
        /// Execute a Query method on behalf of another entity (cross-entity read).
        /// Read-only: no broadcasts, no sequence number changes, no persistence. Server-internal —
        /// same trust boundary as <see cref="HandleCallFromEntityAsync"/>, never routed from clients.
        /// </summary>
        ValueTask<QueryCallResponse> HandleQueryFromEntityAsync(RpcCall call);

        /// <summary>
        /// Execute a signal call (fire-and-forget, void return).
        /// Read-only body: no state sync, no broadcasts, no replay, no sequence number changes,
        /// no persistence. Server-side errors are logged, not propagated — the caller never
        /// sees a response (by contract). Marked <c>[OneWay]</c> so Orleans does not even send
        /// an ACK envelope back to the caller grain.
        /// </summary>
        [OneWay]
        Task HandleSignalAsync(RpcCall call);

        /// <summary>
        /// Get the current serialized state of this entity (read-only). Returns null for an entity
        /// that was never written and has no in-memory changes.
        /// <para>
        /// <c>[AlwaysInterleave]</c>: it only packs the current state, so it may run while the
        /// grain awaits inside another call — that is what lets A → B → <c>GetState(A)</c> answer
        /// instead of waiting for A's own call to finish. The reader sees A's state as of that await.
        /// </para>
        /// </summary>
        [AlwaysInterleave]
        Task<byte[]?> GetEntityStateAsync();

        /// <summary>
        /// Admin force-migrate: drives state schema up to the floor required by
        /// <paramref name="floorClientVersion"/>, with every <c>[MetaInit]</c> step bound to that
        /// version's configs. Use case: dropping support for an old config branch — iterate known
        /// entity IDs and call on each.
        /// <para>
        /// An entity with live subscribers is left alone (<see cref="ForceMigrateOutcome.SkippedActiveSubscribers"/>):
        /// they hold the state and config branch being retired. <paramref name="evenWithSubscribers"/>
        /// migrates it anyway — for an old schema that must not stay live (an exploit). Every
        /// subscription is then revoked along with the config pins: each client is told it lost the
        /// subscription and subscribes again through the full checks, so it gets the migrated state,
        /// its config versions and force-patch overlay for the new schema — or a refusal when its
        /// code cannot run it (<c>Breaking</c>).
        /// </para>
        /// </summary>
        Task<ForceMigrateOutcome> ForceMigrateToFloorAsync(string floorClientVersion, bool evenWithSubscribers = false);
    }

    /// <summary>Result of <see cref="IEntityGrainBase.ForceMigrateToFloorAsync"/>.</summary>
    [GenerateSerializer]
    public enum ForceMigrateOutcome : byte
    {
        /// <summary>The entity's schema already meets the floor.</summary>
        AlreadyAtFloor = 0,
        /// <summary>Migrated and persisted.</summary>
        Migrated = 1,
        /// <summary>Not migrated: the entity has live subscribers and the call did not ask to override.</summary>
        SkippedActiveSubscribers = 2,
    }

    /// <summary>
    /// Generic entity grain interface.
    /// Extends IEntityGrainBase with type parameter for Orleans grain registration.
    /// </summary>
    /// <typeparam name="TState">The state type for this entity.</typeparam>
    public interface IEntityGrain<TState> : IEntityGrainBase
        where TState : class, ISharedState, new()
    {
        // All methods are inherited from IEntityGrainBase.
        // This generic interface exists for Orleans grain type registration.
    }
}
