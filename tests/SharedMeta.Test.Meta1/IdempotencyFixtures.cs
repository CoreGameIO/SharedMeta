using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    [MemoryPackable]
    public partial class IdempotentState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
        // Order-sensitive: a call applied twice, skipped, or applied out of order shows here.
        [MemoryPackOrder(1)] public List<int> Log { get; set; } = new();
        [MemoryPackOrder(2)] public int LastRoll { get; set; }
    }

    /// <summary>
    /// Idempotent calls: the service opts every Optimistic method in, one method opts back out,
    /// and a Server-mode method is unaffected by the service-level setting.
    /// </summary>
    [MetaService(StateType = typeof(IdempotentState), Idempotent = true)]
    public interface IIdempotentService : IMetaService
    {
        [MetaMethod(Alias = "Add", Mode = ExecutionMode.Optimistic)]
        void Add(int amount);

        [MetaMethod(Alias = "AddPlain", Mode = ExecutionMode.Optimistic, Idempotent = false)]
        void AddPlain(int amount);

        [MetaMethod(Alias = "Roll", Mode = ExecutionMode.Optimistic)]
        int Roll(int max);

        [MetaMethod(Alias = "AddOnServer", Mode = ExecutionMode.Server)]
        void AddOnServer(int amount);

        /// <summary>Trigger of Roll: a re-predicted Roll must run it locally too.</summary>
        [MetaMethod(Alias = "OnRolled", Mode = ExecutionMode.Server)]
        void OnRolled();
    }

    [MetaServiceImpl(typeof(IIdempotentService), typeof(IdempotentState))]
    public partial class IdempotentService : IIdempotentService
    {
        public void Add(int amount)
        {
            State.Value += amount;
            State.Log.Add(amount);
        }

        public void AddPlain(int amount)
        {
            State.Value += amount;
            State.Log.Add(amount);
        }

        public int Roll(int max)
        {
            State.LastRoll = Context.Random!.Next(max);
            State.Log.Add(-State.LastRoll);
            return State.LastRoll;
        }

        public void AddOnServer(int amount)
        {
            State.Value += amount;
            State.Log.Add(amount);
        }

        [Trigger(On = "Roll")]
        public void OnRolled() => State.Log.Add(7777);
    }
}
