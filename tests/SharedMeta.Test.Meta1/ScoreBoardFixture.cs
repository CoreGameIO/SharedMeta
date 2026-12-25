using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    // Calls whose order shows in the state, a trigger that needs the caller, two versions of one
    // alias, and a second service on the same state so a client can hold that one alone.

    [MemoryPackable]
    public partial class ScoreBoardState : ISharedState
    {
        [MemoryPackOrder(0)] public List<int> Log { get; set; } = new();
        [MemoryPackOrder(1)] public List<string> CountedFor { get; set; } = new();
        [MemoryPackOrder(2)] public int LastRoll { get; set; }
    }

    [MetaService(StateType = typeof(ScoreBoardState))]
    public interface IScoreBoardService : IMetaService
    {
        [MetaMethod(Alias = "Score", Mode = ExecutionMode.Optimistic, Sync = SyncApi.Generate)]
        int Score(int points);

        [MetaMethod(Alias = "ScoreCross", Mode = ExecutionMode.CrossOptimistic)]
        void ScoreCross(int points);

        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        void OnScored();

        [MetaMethod(Alias = "Award", Mode = ExecutionMode.Optimistic)]
        void Award(int points);

        [MetaMethod(Alias = "Award", Mode = ExecutionMode.Optimistic, Version = 1)]
        void AwardWithBonus(int points, int bonus);

        [MetaMethod(Mode = ExecutionMode.LocalQuery)]
        int EntryCount();

        [MetaMethod(Mode = ExecutionMode.Query)]
        bool IsQueryCrossOptimistic();

        [MetaMethod(Mode = ExecutionMode.Signal)]
        void NoteCrossOptimistic();
    }

    [MetaServiceImpl(typeof(IScoreBoardService), typeof(ScoreBoardState))]
    public partial class ScoreBoardService : IScoreBoardService
    {
        /// <summary>What the last signal read, by entity. Signals leave no trace in the state.</summary>
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> SignalSaw = new();

        /// <summary>Whether a query or a signal had a random stream at hand, by "kind:entity".</summary>
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> SawRandom = new();

        // Written as a pattern: naming the streams in a query is a compile error.
        private bool HasRandom => Context is { Random: not null } or { ServerRandom: not null } or { NamedRandoms: not null };

        public int Score(int points)
        {
            State.LastRoll = Context.Random!.Next(1_000_000);
            State.Log.Add(points);
            return State.Log.Count;
        }

        public void ScoreCross(int points) => State.Log.Add(points);

        [Trigger(On = "Score")]
        public void OnScored() => State.CountedFor.Add(Context.CallerId!);

        public void Award(int points) => State.Log.Add(points);

        public void AwardWithBonus(int points, int bonus) => State.Log.Add(points + bonus);

        public int EntryCount() => State.Log.Count;

        public bool IsQueryCrossOptimistic()
        {
            SawRandom["query:" + Context.EntityId] = HasRandom;
            return Context.IsCrossOptimistic;
        }

        public void NoteCrossOptimistic()
        {
            SawRandom["signal:" + Context.EntityId] = HasRandom;
            SignalSaw[Context.EntityId!] = Context.IsCrossOptimistic;
        }
    }

    [MetaService(StateType = typeof(ScoreBoardState))]
    public interface IScoreBoardViewService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        void Look();
    }

    [MetaServiceImpl(typeof(IScoreBoardViewService), typeof(ScoreBoardState))]
    public partial class ScoreBoardViewService : IScoreBoardViewService
    {
        public void Look() { }
    }
}
