using System;
using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    [MemoryPackable]
    [EntityScope(EntityScope.Private)]
    [OfflineReplay(MaxWindowSeconds = 86_400)]
    public partial class OfflineBaseState : ISharedState
    {
        [MemoryPackOrder(0)] public long BuildStartedAtTicks { get; set; }
        [MemoryPackOrder(1)] public long BuildDurationTicks { get; set; }
        [MemoryPackOrder(2)] public int CompletedBuilds { get; set; }
        [MemoryPackOrder(3)] public int RewardClaimed { get; set; }
        [MemoryPackOrder(4)] public int GiftsReceived { get; set; }
        [MemoryPackOrder(5)] public long LastGiftTicks { get; set; }
        [MemoryPackOrder(6)] public long LastClientCallTicks { get; set; }
        [MemoryPackOrder(7)] public List<string> EventLog { get; set; } = new();
        [MemoryPackOrder(8)] public long LastServerBarrierTicks { get; set; }
    }

    [MetaService(StateType = typeof(OfflineBaseState), Idempotent = true)]
    public interface IOfflineBaseService : IMetaService
    {
        [MetaMethod(Alias = "StartBuild", Mode = ExecutionMode.Optimistic)]
        void StartBuild(long durationTicks);

        [MetaMethod(Alias = "CollectBuild", Mode = ExecutionMode.Optimistic)]
        bool CollectBuild();

        [MetaMethod(Alias = "RecordProgress", Mode = ExecutionMode.Optimistic)]
        void RecordProgress(int amount);

        [MetaMethod(Alias = "NonIdempotentStep", Mode = ExecutionMode.Optimistic, Idempotent = false)]
        void NonIdempotentStep(int amount);

        [MetaMethod(Alias = "ClaimReward", Mode = ExecutionMode.Server)]
        int ClaimReward();

        [MetaMethod(Alias = "ReceiveServerGift", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        void ReceiveServerGift(int amount);
    }

    [MetaServiceImpl(typeof(IOfflineBaseService), typeof(OfflineBaseState))]
    public partial class OfflineBaseService : IOfflineBaseService
    {
        public void StartBuild(long durationTicks)
        {
            State.BuildStartedAtTicks = Context.ServerTimeTicks;
            State.BuildDurationTicks = durationTicks;
            State.LastClientCallTicks = Context.ServerTimeTicks;
            State.EventLog.Add("start");
        }

        public bool CollectBuild()
        {
            State.LastClientCallTicks = Context.ServerTimeTicks;
            // Guard against negative elapsed deltas (e.g. if a server event timestamp is newer).
            var elapsed = Math.Max(0L, Context.ServerTimeTicks - State.BuildStartedAtTicks);
            if (State.BuildStartedAtTicks > 0 && elapsed >= State.BuildDurationTicks)
            {
                State.CompletedBuilds++;
                State.BuildStartedAtTicks = 0;
                State.BuildDurationTicks = 0;
                State.EventLog.Add("collect");
                return true;
            }
            State.EventLog.Add("not_ready");
            return false;
        }

        public void RecordProgress(int amount)
        {
            State.CompletedBuilds += amount;
            State.LastClientCallTicks = Context.ServerTimeTicks;
            State.EventLog.Add($"prog:{amount}");
        }

        public void NonIdempotentStep(int amount)
        {
            State.CompletedBuilds += amount;
            State.LastClientCallTicks = Context.ServerTimeTicks;
            State.EventLog.Add($"plain:{amount}");
        }

        public int ClaimReward()
        {
            State.LastServerBarrierTicks = Context.ServerTimeTicks;
            State.RewardClaimed += State.CompletedBuilds * 10;
            State.EventLog.Add($"claim:{State.RewardClaimed}");
            return State.RewardClaimed;
        }

        public void ReceiveServerGift(int amount)
        {
            State.GiftsReceived += amount;
            State.LastGiftTicks = Context.ServerTimeTicks;
            State.EventLog.Add($"gift:{amount}");
        }
    }
}
