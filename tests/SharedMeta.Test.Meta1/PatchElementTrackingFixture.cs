using System.Collections.Generic;
using MemoryPack;
using SharedMeta.Core;
using SharedMeta.Core.Patch;

namespace SharedMeta.Test.Meta1
{
    public enum BagItem { Ore, Gem, Fuel }

    /// <summary>Enum-indexed array with a ref indexer and a private setter: opaque to patch tracking.</summary>
    [MemoryPackable]
    [PatchAdapter(typeof(BagPatchAdapter<,>))]
    public sealed partial class Bag<TKey, TValue> where TKey : struct, System.Enum
    {
        [MemoryPackOrder(0)] public TValue[] Values { get; private set; }

        public Bag() => Values = new TValue[System.Enum.GetValues(typeof(TKey)).Length];

        [MemoryPackConstructor]
        public Bag(TValue[] values) => Values = values ?? new TValue[System.Enum.GetValues(typeof(TKey)).Length];

        public ref TValue this[TKey key] => ref Values[System.Convert.ToInt32(key)];
    }

    /// <summary>Project-supplied adapter: a get/set indexer, so `bag[k] += x` records the write.</summary>
    public sealed partial class BagPatchAdapter<TKey, TValue> : PatchAdapter<Bag<TKey, TValue>>
        where TKey : struct, System.Enum
    {
        public TValue this[TKey key]
        {
            get => Raw[key];
            set { Raw[key] = value; MarkChanged(); }
        }
    }

    [MemoryPackable]
    public partial class TrackedRecord
    {
        [MemoryPackOrder(0)] public long Gold { get; set; }
        [MemoryPackOrder(1)] public int Xp { get; set; }
        [MemoryPackOrder(2)] public Bag<BagItem, long> Bag { get; set; } = new();
        [MemoryPackOrder(3)] public string Note { get; set; } = "";

        /// <summary>A method of the record: patch-tracked code reaches it through a forwarder.</summary>
        public void AddXp(int amount) => Xp += amount;

        /// <summary>Read-only: forwarded without marking.</summary>
        public bool IsRich() => Gold > 100;
    }

    [MemoryPackable]
    public partial class RecordsState : ISharedState
    {
        [MemoryPackOrder(0)] public Dictionary<string, TrackedRecord> Records { get; set; } = new();
        [MemoryPackOrder(1)] public long Total { get; set; }
        [MemoryPackOrder(2)] public TrackedRecord Main { get; set; } = new();
    }

    /// <summary>Partial: gets tracked copies of the helpers that write state.</summary>
    public static partial class RecordHelpers
    {
        public static void Grant(TrackedRecord record, long gold, long ore)
        {
            record.Gold += gold;
            record.Bag[BagItem.Ore] += ore;
        }

        public static long Sum(RecordsState state)
        {
            long sum = 0;
            foreach (var r in state.Records.Values) sum += r.Gold;
            return sum;
        }
    }

    /// <summary>Not partial: tracked code hands it the raw record, which then travels whole.</summary>
    public static class UntrackedHelpers
    {
        public static void Annotate(TrackedRecord record, string note) => record.Note = note;
    }

    [MetaService(StateType = typeof(RecordsState))]
    public interface IRecordsService : IMetaService
    {
        [MetaMethod(Alias = "AddRecord", Mode = ExecutionMode.ServerPatch)]
        void AddRecord(string id);

        [MetaMethod(Alias = "Work", Mode = ExecutionMode.ServerPatch)]
        void Work(string id, long gold, long ore, int xp, string note);

        // One kind of write each, on a sub-object (field-level tracking, nothing else ships along).
        [MetaMethod(Alias = "MainGrant", Mode = ExecutionMode.ServerPatch)]
        void MainGrant(long gold, long ore);

        [MetaMethod(Alias = "MainGem", Mode = ExecutionMode.ServerPatch)]
        void MainGem();

        [MetaMethod(Alias = "MainXp", Mode = ExecutionMode.ServerPatch)]
        void MainXp(int xp);

        [MetaMethod(Alias = "MainNote", Mode = ExecutionMode.ServerPatch)]
        void MainNote(string note);

        [MetaMethod(Alias = "MainTotal", Mode = ExecutionMode.ServerPatch)]
        void MainTotal();
    }

    [MetaServiceImpl(typeof(IRecordsService), typeof(RecordsState))]
    public partial class RecordsService : IRecordsService
    {
        public void AddRecord(string id) => State.Records[id] = new TrackedRecord();

        public void Work(string id, long gold, long ore, int xp, string note)
        {
            if (!State.Records.TryGetValue(id, out var record)) return;
            RecordHelpers.Grant(record, gold, ore);       // tracked copy
            record.Bag[BagItem.Gem] += 1;                 // adapter
            record.AddXp(xp);                             // forwarder (whole record)
            if (record.IsRich()) UntrackedHelpers.Annotate(record, note); // raw fallback (whole record)
            State.Total = RecordHelpers.Sum(State);       // read-only: raw, unmarked
        }

        public void MainGrant(long gold, long ore) => RecordHelpers.Grant(State.Main, gold, ore);
        public void MainGem() => State.Main.Bag[BagItem.Gem] += 1;
        public void MainXp(int xp) => State.Main.AddXp(xp);
        public void MainNote(string note) => UntrackedHelpers.Annotate(State.Main, note);
        public void MainTotal() => State.Total = RecordHelpers.Sum(State) + State.Main.Gold;
    }
}
