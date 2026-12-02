using System.Threading.Tasks;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    // Fixture for a config publish reaching an active entity whose providers are async-backed:
    // their sync GetConfig only reads what GetConfigAsync already materialized (the shape of
    // BroadcastingConfigProvider). Private scope, so the entity runs pinned behind a live
    // subscriber — the case where subscribe-time warming was the only warming there was.

    [MetaConfig]
    [MetaConfigVersion(Client = "1.0.0", Config = "1.0.0")]
    public class AsyncRolloutPrimaryConfig
    {
        public int Payout { get; set; }
    }

    [MetaConfigVersion(Client = "1.0.0", Config = "1.0.0")]
    public class AsyncRolloutExtraConfig
    {
        public int Bonus { get; set; }
    }

    [SharedState]
    [MemoryPackable]
    public partial class AsyncRolloutState : ISharedState
    {
        [MemoryPackOrder(0)] public int Last { get; set; }
    }

    [MetaService(StateType = typeof(AsyncRolloutState))]
    [ServiceConfig(typeof(AsyncRolloutPrimaryConfig), "Config")]
    [ServiceConfig(typeof(AsyncRolloutExtraConfig), "Extra")]
    public interface IAsyncRolloutService : IMetaService
    {
        /// <summary>
        /// RPC: Payout * 100 + Bonus as the server materialized them. ServerPatch so the client
        /// applies the result instead of re-running it against its own (unpublished) config.
        /// </summary>
        [MetaMethod(Mode = ExecutionMode.ServerPatch)]
        int Record();

        /// <summary>Same read through the query path.</summary>
        [MetaMethod(Mode = ExecutionMode.Query)]
        int Peek();
    }

    // [NoMigrate] against an async-backed provider: the floor branch is one no client resolved, so
    // the sync accessor can only read it if the framework fetched it asynchronously first.

    [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
    [MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]
    public class AsyncFloorConfig
    {
        public int Major { get; set; }
        public int Minor { get; set; }
    }

    [MemoryPackable]
    [MetaStateVersion(1, "1.0", typeof(AsyncFloorConfig))]
    [MetaStateVersion(2, "2.0", typeof(AsyncFloorConfig))]
    public partial class AsyncFloorState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
    }

    [MemoryPackable]
    public partial class AsyncFloorView
    {
        [MemoryPackOrder(0)] public int Major { get; set; }
        [MemoryPackOrder(1)] public int Minor { get; set; }
        [MemoryPackOrder(2)] public int Value { get; set; }
    }

    [MetaService(StateType = typeof(AsyncFloorState))]
    [ServiceConfig(typeof(AsyncFloorConfig), "Config")]
    public interface IAsyncFloorService : IMetaService
    {
        [MetaMethod(Alias = "GetValue", Mode = ExecutionMode.Query)]
        int GetValue();

        [MetaMethod(Alias = "GetFloor", Mode = ExecutionMode.Query), NoMigrate]
        AsyncFloorView GetFloor();
    }

    [MetaServiceImpl(typeof(IAsyncFloorService), typeof(AsyncFloorState))]
    public partial class AsyncFloorService : IAsyncFloorService
    {
        public int GetValue() => State.Value;

        public AsyncFloorView GetFloor() => new AsyncFloorView { Major = Config.Major, Minor = Config.Minor, Value = State.Value };

        [MetaInit]
        public Task<int> Init(int version, int target)
        {
            State.Value = target;
            return Task.FromResult(target);
        }
    }

    [MetaServiceImpl(typeof(IAsyncRolloutService), typeof(AsyncRolloutState))]
    public partial class AsyncRolloutService : IAsyncRolloutService
    {
        public int Record()
        {
            State.Last = Config.Payout * 100 + Extra.Bonus;
            return State.Last;
        }

        public int Peek() => Config.Payout * 100 + Extra.Bonus;
    }
}
