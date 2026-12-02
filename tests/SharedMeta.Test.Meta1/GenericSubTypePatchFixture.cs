using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>A generic sub-object type used with different type arguments in one state.</summary>
    [MemoryPackable]
    public partial class Slot<TKey, TValue>
    {
        [MemoryPackOrder(0)] public TKey Key { get; set; } = default!;
        [MemoryPackOrder(1)] public TValue Value { get; set; } = default!;
    }

    /// <summary>
    /// ServerPatch over two closings of one generic type (and a list of a third): the generated
    /// wrappers, appliers and schemas must not collide on the open type's name.
    /// </summary>
    [MemoryPackable]
    public partial class GenericSlotsState : ISharedState
    {
        [MemoryPackOrder(0)] public Slot<string, long> Gold { get; set; } = new();
        [MemoryPackOrder(1)] public Slot<int, int> Charges { get; set; } = new();
        [MemoryPackOrder(2)] public List<Slot<string, string>> Labels { get; set; } = new();
        [MemoryPackOrder(3)] public SlotArray<SlotResource, long> Resources { get; set; } = new();
        [MemoryPackOrder(4)] public SlotArray<SlotConsumable, int> Consumables { get; set; } = new();
    }

    public enum SlotResource { Gold, Wood }
    public enum SlotConsumable { Potion, Scroll, Bomb }

    /// <summary>
    /// Shape of an enum-indexed array: generic, the one serialized member has a private setter and
    /// is filled through a [MemoryPackConstructor].
    /// </summary>
    [MemoryPackable]
    public sealed partial class SlotArray<TKey, TValue> where TKey : struct, System.Enum
    {
        [MemoryPackOrder(0)] public TValue[] Values { get; private set; }

        public SlotArray() => Values = new TValue[System.Enum.GetValues(typeof(TKey)).Length];

        [MemoryPackConstructor]
        public SlotArray(TValue[] values) => Values = values ?? new TValue[System.Enum.GetValues(typeof(TKey)).Length];

        public ref TValue this[TKey key] => ref Values[System.Convert.ToInt32(key)];
    }

    /// <summary>A second state using one of the same closings: schema classes are namespace-level.</summary>
    [MemoryPackable]
    public partial class OtherSlotsState : ISharedState
    {
        [MemoryPackOrder(0)] public Slot<int, int> Charges { get; set; } = new();
    }

    [MetaService(StateType = typeof(OtherSlotsState))]
    public interface IOtherSlotsService : IMetaService
    {
        [MetaMethod(Alias = "Charge", Mode = ExecutionMode.ServerPatch)]
        void Charge(int amount);
    }

    [MetaServiceImpl(typeof(IOtherSlotsService), typeof(OtherSlotsState))]
    public partial class OtherSlotsService : IOtherSlotsService
    {
        public void Charge(int amount) => PatchState.Charges.Value += amount;
    }

    [MetaService(StateType = typeof(GenericSlotsState))]
    public interface IGenericSlotsService : IMetaService
    {
        [MetaMethod(Alias = "Fill", Mode = ExecutionMode.ServerPatch)]
        void Fill(long gold, int charges, string label);
    }

    [MetaServiceImpl(typeof(IGenericSlotsService), typeof(GenericSlotsState))]
    public partial class GenericSlotsService : IGenericSlotsService
    {
        public void Fill(long gold, int charges, string label)
        {
            PatchState.Gold.Value += gold;
            PatchState.Charges.Value += charges;
            PatchState.Labels.Add(new Slot<string, string> { Key = "k", Value = label });
            if (PatchState.Labels.Count > 1) PatchState.Labels[0].Value = label + "!";
        }
    }
}
