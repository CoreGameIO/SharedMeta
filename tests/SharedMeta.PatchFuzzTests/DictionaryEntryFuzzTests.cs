using System;
using System.Collections.Generic;
using System.Linq;
using SharedMeta.Core.Patch;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// Dictionaries patched per entry over a sequence of calls: the server state lives on between
/// calls (removals leave slots that later additions take), the client applies one patch per call,
/// and after every call both hold the same content. The client starts with every dictionary in
/// reverse order, as a client rebuilt from a snapshot may: nothing may depend on iteration order.
/// A small key pool makes removals, re-additions and replacements of one key frequent.
/// </summary>
public class DictionaryEntryFuzzTests
{
    private static readonly string[] Keys = { "h0", "h1", "h2", "h3", "h4", "h5" };

    public static IEnumerable<object[]> Seeds => Enumerable.Range(1, 80).Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MultiCallEntryFuzz(int seed)
    {
        var rng = new Random(seed);
        var server = SeedSimple();
        for (int i = 0; i < rng.Next(0, Keys.Length); i++)
            server.HeroesById[Keys[i]] = NewHero(i, rng);
        server.Counters["c0"] = 1;
        server.Counters["c1"] = 2;
        var client = Reversed(server);

        var calls = rng.Next(3, 10);
        for (int call = 0; call < calls; call++)
        {
            var callSeed = rng.Next();
            var serverPatch = PatchCodec.Encode(Run(server, callSeed, seqStart: 100 * (call + 1)));

            // Deep desync: the client runs the same call on its own copy — same content, other
            // iteration order — and its packed patch must be byte-equal to the server's.
            var mirror = DeepCopy(client);
            var mirrorPatch = PatchCodec.Encode(Run(mirror, callSeed, seqStart: 100 * (call + 1)));
            Assert.Equal(serverPatch, mirrorPatch);

            FuzzStatePatchApplier.Apply(client, PatchCodec.Decode(serverPatch), Serializer);
            AssertStatesEqual(server, client);
            AssertStatesEqual(mirror, client);
        }
    }

    private static PatchNode Run(FuzzState state, int callSeed, int seqStart)
    {
        var rng = new Random(callSeed);
        var seq = seqStart;
        var root = new PatchNode { FieldId = -1 };
        var w = new FuzzStatePatchWrapper(state, root, Serializer);
        var ops = rng.Next(1, 12);
        for (int i = 0; i < ops; i++)
        {
            var pick = rng.Next(6);
            if (pick == 0) CounterOp(rng, w);
            else if (pick == 1) SetAndArrayOp(rng, w, seq++);
            else HeroOp(rng, w, seq++);
        }
        root.Prune();
        return root;
    }

    // Hash set items and array elements travel one by one too.
    private static void SetAndArrayOp(Random rng, FuzzStatePatchWrapper w, int seq)
    {
        var slot = rng.Next(w.Party.Length);
        switch (rng.Next(0, 11))
        {
            case 0: w.Flags.Add(rng.Next(0, 6)); break;
            case 1: w.Flags.Remove(rng.Next(0, 6)); break;
            case 2: if (rng.Next(6) == 0) w.Flags.Clear(); break;
            case 3: if (rng.Next(6) == 0) w.Flags.UnionWith(new[] { 7, 8 }); break;
            case 4: w.Scores[rng.Next(w.Scores.Length)] = rng.Next(); break;
            case 5: if (rng.Next(6) == 0) { int[] raw = w.Scores; raw[0] += 1; } break;   // whole array
            case 6: w.Party[slot].Hp = rng.Next(1, 100); break;
            case 7: w.Party[slot].Equipment.Add(new Item { ItemId = seq, Name = $"P{seq}" }); break;
            case 8: w.Party[slot] = NewHero(seq, rng); break;
            case 9:
            {
                var old = w.Party[slot];
                w.Party[slot] = NewHero(seq, rng);
                old.Hp = -1;                                // no longer in the array
                break;
            }
            case 10:
                if (rng.Next(6) == 0) w.Party = new[] { NewHero(seq, rng), NewHero(seq + 1, rng), NewHero(seq + 2, rng) };
                break;
        }
    }

    [Fact]
    public void CanonicalHash_IgnoresIterationOrder_AndSeesContent()
    {
        var state = SeedWithHeroes(2, itemsPerHero: 1);
        for (int i = 0; i < 4; i++) state.HeroesById[Keys[i]] = NewHero(i, new Random(i));
        state.Counters["a"] = 1;
        state.Counters["b"] = 2;
        state.Flags.UnionWith(new[] { 3, 1, 2 });
        var hash = FuzzStateCanonicalHash.Compute(state, Serializer);

        Assert.Equal(hash, FuzzStateCanonicalHash.Compute(Reversed(state), Serializer));
        Assert.NotEqual(Serializer.Pack(state).ToArray(), Serializer.Pack(Reversed(state)).ToArray());

        var changed = DeepCopy(state);
        changed.HeroesById[Keys[2]].Equipment.Add(new Item { ItemId = 1 });
        Assert.NotEqual(hash, FuzzStateCanonicalHash.Compute(changed, Serializer));

        // Swapping values between keys changes the content: entries hash key and value together.
        var swapped = DeepCopy(state);
        (swapped.Counters["a"], swapped.Counters["b"]) = (swapped.Counters["b"], swapped.Counters["a"]);
        Assert.NotEqual(hash, FuzzStateCanonicalHash.Compute(swapped, Serializer));

        // Order inside a list is content.
        var reordered = DeepCopy(state);
        reordered.Heroes.Reverse();
        Assert.NotEqual(hash, FuzzStateCanonicalHash.Compute(reordered, Serializer));
    }

    private static void HeroOp(Random rng, FuzzStatePatchWrapper w, int seq)
    {
        var key = Keys[rng.Next(Keys.Length)];
        var dict = w.HeroesById;
        var exists = dict.ContainsKey(key);
        switch (rng.Next(0, 14))
        {
            case 0: if (exists) dict[key].Hp = rng.Next(1, 1000); break;
            case 1:
                if (exists)
                {
                    var hero = dict[key];
                    if (hero.Stats != null && rng.Next(2) == 0) hero.Stats.Agility = rng.Next(1, 50);
                    else hero.Stats = new Stats { Hp = rng.Next(1, 100) };
                }
                break;
            case 2:
                if (exists)
                {
                    var equipment = dict[key].Equipment;
                    if (equipment.Count > 0 && rng.Next(2) == 0) equipment[rng.Next(equipment.Count)].Power = rng.Next(1, 99);
                    else equipment.Add(new Item { ItemId = seq, Name = $"It{seq}", Power = 1 });
                }
                break;
            case 3: if (exists) dict[key].SkillIds.Add(seq); break;
            case 4: if (exists) dict[key] = NewHero(seq, rng); break;          // replace existing
            case 5: if (!exists) dict[key] = NewHero(seq, rng); break;         // add through the indexer
            case 6: if (!exists) dict.Add(key, NewHero(seq, rng)); break;
            case 7: dict.Remove(key); break;
            case 8: if (rng.Next(6) == 0) dict.Clear(); break;
            case 9:
                if (rng.Next(6) == 0)
                    w.HeroesById = new Dictionary<string, Hero> { [key] = NewHero(seq, rng) };
                break;
            case 10:
                if (exists && rng.Next(3) == 0)
                {
                    Dictionary<string, Hero> raw = w.HeroesById;   // whole dictionary from here on
                    raw[key].Exp += 5;
                }
                break;
            case 11:
                if (exists)
                {
                    var old = dict[key];
                    dict[key] = NewHero(seq, rng);
                    old.Hp = -1;                                  // no longer in the dictionary
                }
                break;
            case 12:
                foreach (var hero in dict.Values) hero.Exp += 1;
                break;
            case 13:
                if (dict.TryGetValue(key, out var found)) found.Level += 1;
                break;
        }
    }

    private static void CounterOp(Random rng, FuzzStatePatchWrapper w)
    {
        var key = "c" + rng.Next(0, 4);
        switch (rng.Next(0, 4))
        {
            case 0: if (w.Counters.ContainsKey(key)) w.Counters[key] = rng.Next(); break;
            case 1: w.Counters[key] = rng.Next(); break;
            case 2: w.Counters.Remove(key); break;
            case 3: w.Counters.TryAdd(key, rng.Next()); break;
        }
    }

    private static Hero NewHero(int id, Random rng) => new()
    {
        Id = id,
        Name = $"H{id}",
        Hp = rng.Next(1, 200),
        Stats = rng.Next(2) == 0 ? null : new Stats { Hp = 10, Mp = 5 },
    };
}
