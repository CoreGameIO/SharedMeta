using System.Collections.Generic;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>
    /// Second service targeting CounterState — exists to test the multi-service-on-entity
    /// scenario added in 0.14.0. The framework lets several services share one state, and
    /// every API client subscribed to the entity must see every state mutation regardless
    /// of which service triggered it. CounterServiceTests exercise this through the pair
    /// ICounterService + ICounterAuxService.
    /// </summary>
    [MetaService(StateType = typeof(CounterState))]
    [ServiceConfig(typeof(CounterConfig), "Config")]
    public interface ICounterAuxService : IMetaService
    {
        /// <summary>
        /// Server-mode mutation. Broadcast carries only replay-context (no state-data) —
        /// the receiver's entity-level handler must use this service's
        /// <see cref="MetaServiceConfig.EntityReplayDispatcher"/> to spin up a
        /// <see cref="CounterAuxService"/> instance and re-run the method against the
        /// shared state. That's how a client holding only <see cref="ICounterService"/>'s
        /// ApiClient still sees mutations originating from this foreign service.
        /// </summary>
        [MetaMethod(Alias = "AuxAdd", Mode = ExecutionMode.Server)]
        int AuxAdd(int value);

        /// <summary>
        /// Adds through the ICounterService sibling, plus the entity id's length — a foreign-service
        /// replay needs both the sibling resolver and the entity id to land on the server's state.
        /// </summary>
        [MetaMethod(Alias = "AuxViaSibling", Mode = ExecutionMode.Server)]
        int AuxViaSibling(int value);

        /// <summary>
        /// Optimistic-mode mutation — used to verify local-execution bumps go through
        /// the shared <c>EntityStateContainer</c> too (not just broadcasts).
        /// </summary>
        [MetaMethod(Alias = "AuxBumpReactive", Mode = ExecutionMode.Optimistic)]
        void AuxBumpReactive();

        // ============================================
        // 0.20.0 sibling-execution test methods
        // ============================================

        /// <summary>Mutates [Tracked] ReactiveCounter — invoked from sibling to test ChangeTracker.</summary>
        [MetaMethod(Alias = "MutateTracked", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        void MutateTracked(int delta);

        /// <summary>Draws from Combat NamedRandom — invoked from sibling to test random scrolls.</summary>
        [MetaMethod(Alias = "DrawNamedCombat", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        int DrawNamedCombat(int max);

        /// <summary>Calls back to ICounterService.AddClamped via sibling-bypass — recursive sibling.</summary>
        [MetaMethod(Alias = "CallBackToCounter", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        Task<int> CallBackToCounter(int value);

        /// <summary>Calls cross-entity to a different entity — verifies sibling+cross-entity composition.</summary>
        [MetaMethod(Alias = "AuxAddViaOther", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        Task<int> AuxAddViaOther(string otherEntityId, int value);

        /// <summary>Throws InvalidOperationException AFTER a partial state mutation. Sibling-call
        /// edge case: outer must observe the throw and decide rollback/cleanup; framework's
        /// PatchWrapper / ChangeTracker shouldn't leak corrupt state into a broadcast.</summary>
        [MetaMethod(Alias = "AuxThrowAfterMutate", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        int AuxThrowAfterMutate(int value);

        /// <summary>Returns a copy of state.Operations (a list of complex MemoryPackable objects).
        /// SiblingCaller must pass-through the typed return value preserving the list contents.</summary>
        [MetaMethod(Alias = "AuxSnapshotOps", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        System.Collections.Generic.List<CounterOperation> AuxSnapshotOps();

        /// <summary>Draws from Context.ServerRandom — sibling's random advance must be recorded
        /// on server and replayed identically on client (otherwise random scroll delta diverges).</summary>
        [MetaMethod(Alias = "AuxDrawServerRandom", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        int AuxDrawServerRandom(int max);

        /// <summary>Mutates the passed-in CounterOperation in place. Used to verify sibling-bypass
        /// passes objects BY REFERENCE — the caller observes the mutation. If any serialization
        /// boundary were involved, the sibling would receive a deserialized copy and the caller's
        /// instance would stay untouched. This is also the reason argument transformers don't
        /// apply to sibling-bypass: transformers are part of the serialization Box/Unbox cycle,
        /// which is skipped entirely on the typed in-process call path.</summary>
        [MetaMethod(Alias = "AuxMutateOpInPlace", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        void AuxMutateOpInPlace(CounterOperation op);

        /// <summary>
        /// Takes a collection written the way a game would write it — <c>List&lt;T&gt;</c>, not
        /// <c>System.Collections.Generic.List&lt;T&gt;</c>.
        ///
        /// This exists to be compiled, not called. Generated code copies a parameter's type from the
        /// interface verbatim, so an unqualified name only resolves if the generated file happens to
        /// have the same usings the interface did. Every other collection in these tests is spelled
        /// out in full, which is why a missing using in one emitter went unnoticed until a game hit
        /// it. Server mode, so the replay dispatcher renders this signature too.
        /// </summary>
        [MetaMethod(Alias = "AuxSumUnqualified", Mode = ExecutionMode.Server)]
        int AuxSumUnqualified(List<int> values);

        // ============================================
        // ValueTask coverage
        // ============================================
        //
        // These exist to be compiled and called. The client, server-API, contract and desync
        // emitters all learned ValueTask; the server dispatcher classified return types by
        // string and knew only "Task" / "Task<". A ValueTask method therefore took the
        // "synchronous T" branch: the body was never awaited and the ValueTask struct itself
        // was handed to PackForExternalUsage. No test declared one, so nothing caught it.
        //
        // Both shapes are needed — the void-ish and generic branches emit separately — and both
        // must survive a genuine suspension, which is the path that reaches the async tail.

        /// <summary>ValueTask-returning mutation. Must be awaited by the server dispatcher.</summary>
        [MetaMethod(Alias = "AuxValueTaskAdd", Mode = ExecutionMode.Server)]
        ValueTask AuxValueTaskAdd(int value);

        /// <summary>ValueTask&lt;T&gt;-returning mutation; the result must be the awaited value,
        /// not a serialized ValueTask.</summary>
        [MetaMethod(Alias = "AuxValueTaskAddReturning", Mode = ExecutionMode.Server)]
        ValueTask<int> AuxValueTaskAddReturning(int value);

        /// <summary>Suspends before mutating, so dispatch cannot take the sync-completion fast
        /// path and has to go through the async tail — where the ValueTask is converted.</summary>
        [MetaMethod(Alias = "AuxValueTaskSuspend", Mode = ExecutionMode.Server)]
        ValueTask<int> AuxValueTaskSuspend(int value);
    }
}
