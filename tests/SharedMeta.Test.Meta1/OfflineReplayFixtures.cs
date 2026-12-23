using System;
using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    [MemoryPackable]
    [EntityScope(EntityScope.Private)]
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

        [MetaMethod(Alias = "ServerRejectIfNegative", Mode = ExecutionMode.Optimistic)]
        void ServerRejectIfNegative(int code);
    }

    /// <summary>
    /// Second service on <see cref="OfflineBaseState"/> used to verify multi-service cold offline
    /// WAL re-prediction when only the first service's API client is requested after restart.
    /// </summary>
    [MetaService(StateType = typeof(OfflineBaseState), Idempotent = true)]
    public interface IOfflineBaseBonusService : IMetaService
    {
        [MetaMethod(Alias = "AddBonus", Mode = ExecutionMode.Optimistic)]
        void AddBonus(int bonus);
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

        public void ServerRejectIfNegative(int code)
        {
            if (Context.IsServer && code < 0)
                throw new InvalidOperationException($"Permanent server error for code {code}");
            State.CompletedBuilds += 1;
            State.EventLog.Add($"srvchk:{code}");
        }
    }

    [MetaServiceImpl(typeof(IOfflineBaseBonusService), typeof(OfflineBaseState))]
    public partial class OfflineBaseBonusService : IOfflineBaseBonusService
    {
        public void AddBonus(int bonus)
        {
            State.CompletedBuilds += bonus;
            State.EventLog.Add($"bonus:{bonus}");
        }
    }

    /// <summary>
    /// <see cref="EntityScope.Shared"/> state with an idempotent Optimistic method — used to verify
    /// that non-Private entities are excluded from persistent WAL/checkpoints by default and require
    /// an explicit <c>MaxWalAge</c> below server mark retention when opted in.
    /// </summary>
    [MemoryPackable]
    [EntityScope(EntityScope.Shared)]
    public partial class OfflineSharedClanState : ISharedState
    {
        [MemoryPackOrder(0)] public int Score { get; set; }
        [MemoryPackOrder(1)] public long LastContributionTicks { get; set; }
        [MemoryPackOrder(2)] public int Visits { get; set; }
    }

    [MetaService(StateType = typeof(OfflineSharedClanState), Idempotent = true)]
    public interface IOfflineSharedClanService : IMetaService
    {
        [MetaMethod(Alias = "Contribute", Mode = ExecutionMode.Optimistic)]
        void Contribute(int amount);

        [MetaMethod(Alias = "Visit", Mode = ExecutionMode.Optimistic, Idempotent = false)]
        void Visit();
    }

    [MetaServiceImpl(typeof(IOfflineSharedClanService), typeof(OfflineSharedClanState))]
    public partial class OfflineSharedClanService : IOfflineSharedClanService
    {
        public void Contribute(int amount)
        {
            State.Score += amount;
            State.LastContributionTicks = Context.ServerTimeTicks;
        }

        public void Visit() => State.Visits++;
    }
}
