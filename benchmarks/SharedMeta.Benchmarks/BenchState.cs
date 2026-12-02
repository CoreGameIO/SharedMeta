using MemoryPack;
using MessagePack;
using SharedMeta.Core;

namespace SharedMeta.Benchmarks
{
    // A "rich meta" state: players with stats, inventory, equipment, quests, buffs and skills; a world
    // with NPCs, loot and a leaderboard. Every type carries both MemoryPack and MessagePack ids, so
    // the same state runs under both serializers. Sizes are reached by the number of players / NPCs.

    public enum ItemKind : byte { Weapon, Armor, Ring, Potion, Material }

    [MemoryPackable]
    [MessagePackObject]
    public partial struct Vec2
    {
        [MemoryPackOrder(0), Key(0)] public float X;
        [MemoryPackOrder(1), Key(1)] public float Y;
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class Stats
    {
        [MemoryPackOrder(0), Key(0)] public int Hp { get; set; }
        [MemoryPackOrder(1), Key(1)] public int Mp { get; set; }
        [MemoryPackOrder(2), Key(2)] public int Attack { get; set; }
        [MemoryPackOrder(3), Key(3)] public int Defense { get; set; }
        [MemoryPackOrder(4), Key(4)] public int CritPermille { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class Item
    {
        [MemoryPackOrder(0), Key(0)] public int Id { get; set; }
        [MemoryPackOrder(1), Key(1)] public ItemKind Kind { get; set; }
        [MemoryPackOrder(2), Key(2)] public int Power { get; set; }
        [MemoryPackOrder(3), Key(3)] public int Durability { get; set; }
        [MemoryPackOrder(4), Key(4)] public List<string> Tags { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class Quest
    {
        [MemoryPackOrder(0), Key(0)] public int Id { get; set; }
        [MemoryPackOrder(1), Key(1)] public int Step { get; set; }
        [MemoryPackOrder(2), Key(2)] public bool Done { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class PlayerRecord
    {
        [MemoryPackOrder(0), Key(0)] public string Name { get; set; } = "";
        [MemoryPackOrder(1), Key(1)] public int Level { get; set; }
        [MemoryPackOrder(2), Key(2)] public long Xp { get; set; }
        [MemoryPackOrder(3), Key(3)] public long Gold { get; set; }
        [MemoryPackOrder(4), Key(4)] public Vec2 Position { get; set; }
        [MemoryPackOrder(5), Key(5)] public Stats Stats { get; set; } = new();
        [MemoryPackOrder(6), Key(6)] public Dictionary<int, int> Inventory { get; set; } = new();
        [MemoryPackOrder(7), Key(7)] public List<Item> Equipment { get; set; } = new();
        [MemoryPackOrder(8), Key(8)] public List<Quest> Quests { get; set; } = new();
        [MemoryPackOrder(9), Key(9)] public HashSet<int> Buffs { get; set; } = new();
        [MemoryPackOrder(10), Key(10)] public int[] Skills { get; set; } = new int[16];
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class Npc
    {
        [MemoryPackOrder(0), Key(0)] public int Type { get; set; }
        [MemoryPackOrder(1), Key(1)] public int Hp { get; set; }
        [MemoryPackOrder(2), Key(2)] public Vec2 Position { get; set; }
        [MemoryPackOrder(3), Key(3)] public string ZoneId { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class LootDrop
    {
        [MemoryPackOrder(0), Key(0)] public long Id { get; set; }
        [MemoryPackOrder(1), Key(1)] public int ItemId { get; set; }
        [MemoryPackOrder(2), Key(2)] public int Count { get; set; }
        [MemoryPackOrder(3), Key(3)] public Vec2 Position { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    [MessagePackObject]
    public partial class BenchState : ISharedState
    {
        [MemoryPackOrder(0), Key(0)] public string Name { get; set; } = "";
        [MemoryPackOrder(1), Key(1)] public long Tick { get; set; }
        [MemoryPackOrder(2), Key(2)] public Dictionary<string, PlayerRecord> Players { get; set; } = new();
        [MemoryPackOrder(3), Key(3)] public Dictionary<long, Npc> Npcs { get; set; } = new();
        [MemoryPackOrder(4), Key(4)] public List<LootDrop> Loot { get; set; } = new();
        [MemoryPackOrder(5), Key(5)] public int[] Leaderboard { get; set; } = new int[100];
        [MemoryPackOrder(6), Key(6)] public long NextNpcId { get; set; }
        [MemoryPackOrder(7), Key(7)] public long OldestNpcId { get; set; }
    }

    /// <summary>
    /// The scenarios, written once against the raw state. The generator emits overloads taking
    /// <c>BenchStatePatchWrapper</c> (the class is partial and the state is patched by a
    /// ServerPatch service): the same code, patch-tracked.
    /// </summary>
    public static partial class BenchLogic
    {
        /// <summary>One field of one player.</summary>
        public static void Point(BenchState state, string playerId, long gold)
        {
            state.Players[playerId].Gold += gold;
        }

        /// <summary>A few fields, a dictionary entry and a sub-object of several players.</summary>
        public static void Several(BenchState state, string[] playerIds, int itemId)
        {
            foreach (var id in playerIds)
            {
                var player = state.Players[id];
                player.Xp += 10;
                player.Inventory.TryGetValue(itemId, out var count);
                player.Inventory[itemId] = count + 1;
                player.Stats.Hp -= 3;
            }
        }

        /// <summary>Every player changes: regeneration tick.</summary>
        public static void Sweep(BenchState state, int regen)
        {
            foreach (var player in state.Players.Values.Unordered())
                player.Stats.Hp += regen;
            state.Tick++;
        }

        /// <summary>An NPC spawns and the oldest despawns; a loot drop appears and the oldest goes.</summary>
        public static void AddRemove(BenchState state, int npcType)
        {
            var id = state.NextNpcId++;
            state.Npcs[id] = new Npc { Type = npcType, Hp = 100, ZoneId = "zone-1", Position = new Vec2 { X = id, Y = -id } };
            state.Npcs.Remove(state.OldestNpcId++);
            state.Loot.Add(new LootDrop { Id = id, ItemId = npcType, Count = 1 });
            state.Loot.RemoveAt(0);
        }
    }

    [MetaService(StateType = typeof(BenchState))]
    public interface IBenchService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Point(string playerId, long gold);
        [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Several(string[] playerIds, int itemId);
        [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Sweep(int regen);
        [MetaMethod(Mode = ExecutionMode.ServerPatch)] void AddRemove(int npcType);
    }

    [MetaServiceImpl(typeof(IBenchService), typeof(BenchState))]
    public partial class BenchService : IBenchService
    {
        public void Point(string playerId, long gold) => BenchLogic.Point(State, playerId, gold);
        public void Several(string[] playerIds, int itemId) => BenchLogic.Several(State, playerIds, itemId);
        public void Sweep(int regen) => BenchLogic.Sweep(State, regen);
        public void AddRemove(int npcType) => BenchLogic.AddRemove(State, npcType);
    }
}
