using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    // ════════════════════════════════════════════════════════════════════════════
    //  Force-patch fixture — the only service in this assembly with a version band
    //  (Version 1 over MinCompatibleVersion 0). A client signature declaring Bump at v0
    //  negotiates ForceServerPatch for it, which is how tests stand up a legacy subscriber
    //  without a second client build. OnBumped is a trigger of Bump with its own band, so a
    //  signature can force-patch the trigger alone.
    // ════════════════════════════════════════════════════════════════════════════

    [MemoryPackable]
    public partial class ForcePatchFixtureState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
        [MemoryPackOrder(1)] public int Bumps { get; set; }
        [MemoryPackOrder(2)] public int LastRoll { get; set; }
        [MemoryPackOrder(3)] public int Rolls { get; set; }
    }

    [MetaService(StateType = typeof(ForcePatchFixtureState))]
    public interface IForcePatchFixtureService : IMetaService
    {
        [MetaMethod(Alias = "Bump", Mode = ExecutionMode.Optimistic, Version = 1)]
        int Bump(int amount);

        [MetaMethod(Alias = "OnBumped", Mode = ExecutionMode.Optimistic, Version = 1)]
        void OnBumped();

        [MetaMethod(Alias = "BumpRandom", Mode = ExecutionMode.Optimistic, Version = 1)]
        int BumpRandom();

        /// <summary>Changes nothing — a force-patched subscriber must still get a (no-op) patch.</summary>
        [MetaMethod(Alias = "Touch", Mode = ExecutionMode.Optimistic, Version = 1)]
        int Touch();

        [MetaMethod(Mode = ExecutionMode.ServerReplace)]
        int BumpReplace(int amount);

        [MetaMethod(Mode = ExecutionMode.ServerPatch)]
        int BumpPatch(int amount);

        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        void OnReplaced();
    }

    /// <summary>A second service on the same state, so a client can hold this one alone.</summary>
    [MetaService(StateType = typeof(ForcePatchFixtureState))]
    public interface IForcePatchFixtureViewService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        int Roll();
    }

    [MetaServiceImpl(typeof(IForcePatchFixtureViewService), typeof(ForcePatchFixtureState))]
    public partial class ForcePatchFixtureViewService : IForcePatchFixtureViewService
    {
        public int Roll()
        {
            State.LastRoll = Context.Random!.Next(1_000_000);
            State.Rolls++;
            return State.LastRoll;
        }
    }

    [MetaServiceImpl(typeof(IForcePatchFixtureService), typeof(ForcePatchFixtureState))]
    public partial class ForcePatchFixtureService : IForcePatchFixtureService
    {
        public int Bump(int amount)
        {
            State.Value += amount;
            return State.Value;
        }

        public int BumpRandom()
        {
            State.Value += Context.Random!.Next(1, 100);
            return State.Value;
        }

        public int Touch() => State.Value;

        public int BumpReplace(int amount)
        {
            State.Value += amount;
            return State.Value;
        }

        public int BumpPatch(int amount)
        {
            State.Value += amount;
            return State.Value;
        }

        [Trigger(On = "BumpReplace")]
        public void OnReplaced()
        {
            State.Bumps++;
        }

        [Trigger(On = "Bump")]
        public void OnBumped()
        {
            State.Bumps++;
        }
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  Server-only force-patch fixture — a state with ZERO client-callable methods.
    //  Named IA0* so ApplyNotify sorts first in the assembly (GlobalIndex == 0),
    //  exercising both server-only / Notification force-patch fan-out AND the
    //  MethodId == 0 path in EntityGrain.SubscriberNeedsPatch.
    // ════════════════════════════════════════════════════════════════════════════

    [MemoryPackable]
    public partial class ServerOnlyForcePatchState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
        [MemoryPackOrder(1)] public int Notifications { get; set; }
    }

    [MetaService(StateType = typeof(ServerOnlyForcePatchState))]
    public interface IA0ServerOnlyForcePatchService : IMetaService
    {
        [MetaMethod(Alias = "ApplyNotify", Mode = ExecutionMode.Notification, Version = 1)]
        void ApplyNotify(int delta);

        [MetaMethod(Alias = "ApplyServer", Mode = ExecutionMode.Server, GenerateClientApi = false, Version = 1)]
        int ApplyServer(int delta);

        [MetaMethod(Alias = "ApplyServerPatch", Mode = ExecutionMode.ServerPatch, GenerateClientApi = false)]
        int ApplyServerPatch(int delta);
    }

    [MetaServiceImpl(typeof(IA0ServerOnlyForcePatchService), typeof(ServerOnlyForcePatchState))]
    public partial class A0ServerOnlyForcePatchService : IA0ServerOnlyForcePatchService
    {
        public void ApplyNotify(int delta)
        {
            State.Value += delta;
            State.Notifications++;
        }

        public int ApplyServer(int delta)
        {
            State.Value += delta;
            return State.Value;
        }

        public int ApplyServerPatch(int delta)
        {
            State.Value += delta;
            return State.Value;
        }
    }
}
