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
    /// dictionary value or an array element must reach the patch (the collection travels whole).
    /// </summary>
    [MemoryPackable]
    public partial class RosterState : ISharedState
    {
        [MemoryPackOrder(0)] public Dictionary<string, RosterHero> ById { get; set; } = new();
        [MemoryPackOrder(1)] public RosterHero[] Slots { get; set; } = System.Array.Empty<RosterHero>();
        [MemoryPackOrder(2)] public int Reads { get; set; }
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
    }
}
