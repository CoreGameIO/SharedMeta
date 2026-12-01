using SharedMeta.Core;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Serialization.MessagePack;

namespace SharedMeta.Benchmarks
{
    public enum SerializerKind { MemoryPack, MessagePack }

    public static class StateFactory
    {
        public static IMetaSerializer Serializer(SerializerKind kind) => kind switch
        {
            SerializerKind.MemoryPack => new MemoryPackMetaSerializer(),
            _ => new MessagePackMetaSerializer(),
        };

        private static readonly IMetaSerializer Sizing = new MemoryPackMetaSerializer();

        /// <summary>
        /// A state whose MemoryPack size is as close to <paramref name="targetBytes"/> as whole
        /// players allow (the size is linear in the number of players: each brings 3 NPCs and 2 loot drops).
        /// </summary>
        public static BenchState BuildForSize(int targetBytes)
        {
            var one = Sizing.Pack(Build(1)).Length;
            var two = Sizing.Pack(Build(2)).Length;
            var perPlayer = Math.Max(1, two - one);
            var players = Math.Max(1, (int)Math.Round((targetBytes - (one - perPlayer)) / (double)perPlayer));
            return Build(players);
        }

        /// <summary>Deterministic content: the same arguments build the same state.</summary>
        public static BenchState Build(int players)
        {
            var rng = new Random(players);
            var state = new BenchState { Name = "bench-map", Tick = 1 };
            for (int i = 0; i < players; i++)
                state.Players[PlayerId(i)] = Player(i, rng);

            var npcs = Math.Max(3, players * 3);
            for (int i = 0; i < npcs; i++)
                state.Npcs[i] = new Npc { Type = rng.Next(50), Hp = 100 + rng.Next(900), ZoneId = $"zone-{i % 7}", Position = new Vec2 { X = rng.Next(1000), Y = rng.Next(1000) } };
            state.NextNpcId = npcs;
            state.OldestNpcId = 0;

            var loot = Math.Max(4, players * 2);
            for (int i = 0; i < loot; i++)
                state.Loot.Add(new LootDrop { Id = i, ItemId = 1000 + rng.Next(200), Count = 1 + rng.Next(5), Position = new Vec2 { X = rng.Next(1000), Y = rng.Next(1000) } });

            for (int i = 0; i < state.Leaderboard.Length; i++) state.Leaderboard[i] = rng.Next(100_000);
            return state;
        }

        public static string PlayerId(int i) => $"player-{i:D5}";

        private static PlayerRecord Player(int i, Random rng)
        {
            var p = new PlayerRecord
            {
                Name = $"Player {i}",
                Level = 1 + rng.Next(60),
                Xp = rng.Next(1_000_000),
                Gold = rng.Next(100_000),
                Position = new Vec2 { X = rng.Next(1000), Y = rng.Next(1000) },
                Stats = new Stats { Hp = 500 + rng.Next(500), Mp = 200 + rng.Next(200), Attack = 10 + rng.Next(90), Defense = 10 + rng.Next(90), CritPermille = rng.Next(300) },
            };
            for (int k = 0; k < 20; k++) p.Inventory[1000 + k * 7] = 1 + rng.Next(99);
            for (int k = 0; k < 6; k++)
                p.Equipment.Add(new Item { Id = 5000 + k, Kind = (ItemKind)(k % 5), Power = rng.Next(500), Durability = 100, Tags = new List<string> { "epic", $"set-{k}" } });
            for (int k = 0; k < 5; k++) p.Quests.Add(new Quest { Id = 300 + k, Step = rng.Next(10), Done = k % 2 == 0 });
            for (int k = 0; k < 5; k++) p.Buffs.Add(rng.Next(64));
            for (int k = 0; k < p.Skills.Length; k++) p.Skills[k] = rng.Next(20);
            return p;
        }
    }
}
