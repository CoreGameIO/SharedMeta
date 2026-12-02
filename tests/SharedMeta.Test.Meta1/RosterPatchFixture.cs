using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    [MemoryPackable]
    public partial class RosterHero
    {
        [MemoryPackOrder(0)] public int Hp { get; set; }
        [MemoryPackOrder(1)] public string Name { get; set; } = "";
    }

    /// <summary>
    /// ServerPatch over collections whose elements have their own patch wrapper: writes into a
    /// dictionary value travel under the entry's key, writes into an array element ship the array.
    /// </summary>
    [MemoryPackable]
    public partial class RosterState : ISharedState
    {
        [MemoryPackOrder(0)] public Dictionary<string, RosterHero> ById { get; set; } = new();
        [MemoryPackOrder(1)] public RosterHero[] Slots { get; set; } = System.Array.Empty<RosterHero>();
        [MemoryPackOrder(2)] public int Reads { get; set; }
        [MemoryPackOrder(3)] public Dictionary<string, int> Counters { get; set; } = new();
    }

    [MetaService(StateType = typeof(RosterState))]
    public interface IRosterService : IMetaService
    {
        [MetaMethod(Alias = "Seed", Mode = ExecutionMode.ServerPatch)]
        void Seed();

        [MetaMethod(Alias = "Damage", Mode = ExecutionMode.ServerPatch)]
        void Damage(string id, int amount);

        [MetaMethod(Alias = "DamageViaTryGet", Mode = ExecutionMode.ServerPatch)]
        void DamageViaTryGet(string id, int amount);

        [MetaMethod(Alias = "DamageAll", Mode = ExecutionMode.ServerPatch)]
        void DamageAll(int amount);

        [MetaMethod(Alias = "DamageSlot", Mode = ExecutionMode.ServerPatch)]
        void DamageSlot(int index, int amount);

        [MetaMethod(Alias = "Dismiss", Mode = ExecutionMode.ServerPatch)]
        void Dismiss(string id);

        [MetaMethod(Alias = "Hire", Mode = ExecutionMode.ServerPatch)]
        void Hire(string id, int hp);

        [MetaMethod(Alias = "Count", Mode = ExecutionMode.ServerPatch)]
        void Count(string key);

        [MetaMethod(Alias = "Uncount", Mode = ExecutionMode.ServerPatch)]
        void Uncount(string key);

        [MetaMethod(Alias = "Shuffle", Mode = ExecutionMode.ServerPatch)]
        void Shuffle();

        [MetaMethod(Alias = "Touch", Mode = ExecutionMode.Optimistic, DeepStateCheck = SnapshotTiming.Both)]
        void Touch();
    }

    [MetaServiceImpl(typeof(IRosterService), typeof(RosterState))]
    public partial class RosterService : IRosterService
    {
        public void Seed()
        {
            PatchState.ById["a"] = new RosterHero { Hp = 100, Name = "a" };
            PatchState.ById["b"] = new RosterHero { Hp = 80, Name = "b" };
            PatchState.Slots = new[] { new RosterHero { Hp = 50, Name = "s0" } };
        }

        public void Damage(string id, int amount) => PatchState.ById[id].Hp -= amount;

        public void DamageViaTryGet(string id, int amount)
        {
            if (PatchState.ById.TryGetValue(id, out var hero)) hero.Hp -= amount;
        }

        public void DamageAll(int amount)
        {
            foreach (var hero in PatchState.ById.Values) hero.Hp -= amount;
        }

        public void DamageSlot(int index, int amount) => PatchState.Slots[index].Hp -= amount;

        public void Dismiss(string id) => PatchState.ById.Remove(id);

        // Replaces the entry, then edits the new value: both reach the patch as the final value.
        public void Hire(string id, int hp)
        {
            PatchState.ById[id] = new RosterHero { Hp = 1, Name = id };
            PatchState.ById[id].Hp = hp;
        }

        public void Count(string key)
        {
            PatchState.Counters.TryGetValue(key, out var n);
            PatchState.Counters[key] = n + 1;
        }

        public void Uncount(string key) => PatchState.Counters.Remove(key);

        // From {a, b}: the server ends with d, a (a and d take the freed slots in reverse); a client
        // applying the per-entry patch keeps a in place and gets a, d. Same content, other order.
        public void Shuffle()
        {
            var a = PatchState.ById["a"].Raw;
            PatchState.ById.Remove("a");
            PatchState.ById.Remove("b");
            PatchState.ById.Add("a", a);
            PatchState.ById.Add("d", new RosterHero { Hp = 4, Name = "d" });
        }

        public void Touch() => State.Reads++;
    }
}
