using System;
using System.Collections.Generic;
using System.Linq;
using SharedMeta.Core.Patch;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// Nodes are created by writes, not reads; hash sets and arrays travel item by item; a wrapper
/// obtained before its parent was re-recorded whole keeps writing into the current object, and one
/// whose object was replaced since writes nothing.
/// </summary>
public class LazyNodeTests
{
    private static FuzzState Seed()
    {
        var s = SeedWithHeroes(2, itemsPerHero: 1);
        s.HeroesById["a"] = new Hero { Id = 7, Stats = new Stats { Hp = 3 } };
        s.RequiredProfile.Stats = new Stats { Hp = 1 };
        s.Flags.UnionWith(new[] { 1, 2 });
        return s;
    }

    [Fact]
    public void Reads_CreateNoNodes()
    {
        var root = new PatchNode(-1);
        var w = new FuzzStatePatchWrapper(Seed(), root, Serializer);

        foreach (var hero in w.HeroesById.Values) _ = hero.Stats?.Hp + hero.Equipment.Count;
        foreach (var member in w.Party) _ = member.Equipment.Count + member.SkillIds.Count;
        _ = w.RequiredProfile.Stats!.Hp + w.RequiredProfile.Achievements.Count;
        _ = w.Counters.Count + w.Flags.Count + w.Scores[0];

        Assert.Null(root.Children);   // not even before Prune
    }

    [Fact]
    public void AWrite_CreatesOnlyItsOwnPath()
    {
        var root = new PatchNode(-1);
        var w = new FuzzStatePatchWrapper(Seed(), root, Serializer);
        foreach (var hero in w.HeroesById.Values) _ = hero.Hp;
        w.HeroesById["a"].Stats!.Hp = 9;

        var byId = Assert.Single(root.Children!);
        var entry = Assert.Single(byId.Children!);
        var stats = Assert.Single(entry.Children!);
        Assert.Single(stats.Children!);
    }

    [Fact]
    public void HashSet_TravelsItemByItem()
    {
        var root = Track(Seed(), w =>
        {
            w.Flags.Add(5);
            w.Flags.Remove(1);
            w.Flags.Add(6);
            w.Flags.Remove(6);       // added and removed: the last change wins
        });

        var flags = root.Children!.Single(c => c.FieldId == 13);
        Assert.Null(flags.Value);
        var items = flags.Children!.Select(c => (Serializer.Unpack<int>(c.Key!), c.Kind)).OrderBy(x => x.Item1).ToList();
        Assert.Equal(new[] { (1, PatchChildKind.EntryRemoved), (5, PatchChildKind.EntryByKey), (6, PatchChildKind.EntryRemoved) }, items);
    }

    [Fact]
    public void HashSet_ClearThenAdd_IsAClearAndOneItem()
    {
        var root = Track(Seed(), w => { w.Flags.Clear(); w.Flags.Add(9); });
        var flags = root.Children!.Single(c => c.FieldId == 13);
        Assert.Equal(PatchListOpKind.Clear, Assert.Single(flags.StructuralOps!).Kind);
        Assert.Single(flags.Children!);
    }

    [Fact]
    public void Array_TravelsElementByElement()
    {
        var root = Track(Seed(), w =>
        {
            w.Scores[2] = 40;
            w.Party[1].Hp = 55;
            w.Party[2] = new Hero { Id = 99 };
        });

        var scores = root.Children!.Single(c => c.FieldId == 19);
        Assert.Null(scores.Value);
        Assert.Equal(40, Serializer.Unpack<int>(Assert.Single(scores.Children!).Value!));
        var party = root.Children!.Single(c => c.FieldId == 20);
        Assert.Null(party.Value);
        Assert.Equal(new long[] { 1, 2 }, party.Children!.Select(c => c.FieldId));
        Assert.Null(party.Children[0].Value);          // a field change inside element 1
        Assert.NotNull(party.Children[1].Value);       // element 2 replaced
    }

    [Fact]
    public void ParentRecordedWhole_EarlierSubWrapperWrites_Arrive()
        => AssertRoundtrip(Seed(), w =>
        {
            var stats = w.RequiredProfile.Stats!;
            w.RequiredProfile.SetDirty();
            stats.Hp = 77;
        });

    [Fact]
    public void AncestorTwoLevelsUpRecordedWhole_EarlierWrapperWithANode_Arrives()
        => AssertRoundtrip(Seed(), w =>
        {
            var stats = w.RequiredProfile.Stats!;
            stats.Hp = 10;                 // the wrapper has its node now
            w.SetDirty();                  // two levels above it
            stats.Hp = 77;
        });

    [Fact]
    public void ListElementRecordedWhole_KeepsWritesBeforeAndAfter()
        => AssertRoundtrip(Seed(), w =>
        {
            var hero = w.Heroes[0];
            hero.Hp = 3;
            hero.SetDirty();
            hero.Level = 9;
        });

    [Fact]
    public void Renderer_ShowsArrayElementsAssignedWhole()
    {
        var root = Track(Seed(), w => { w.Scores[2] = 40; w.Party[1].Hp = 55; });
        var json = PatchTextRenderer.ToJson(root, FuzzStatePatchSchema.Instance, Serializer);
        Assert.Contains("\"[2]\": 40", json);
        Assert.Contains("\"Hp\": 55", json);
    }

    [Fact]
    public void ParentRecordedWhole_ThenFieldAssigned_EarlierWrapperWritesAreDropped()
        => AssertRoundtrip(Seed(), w =>
        {
            var stats = w.RequiredProfile.Stats!;
            w.RequiredProfile.SetDirty();
            w.RequiredProfile.Stats = new Stats { Hp = 5 };
            stats.Hp = 99;
        });

    [Fact]
    public void ArrayElement_AssignedAnew_OldWrapperWritesAreDropped()
        => AssertRoundtrip(Seed(), w =>
        {
            var old = w.Party[0];
            w.Party[0] = new Hero { Id = 9 };
            old.Hp = 1;
            w.Party[0].Level = 4;
        });

    [Fact]
    public void DictionaryValue_ReplacedBeforeTheFirstWrite_OldWrapperWritesAreDropped()
        => AssertRoundtrip(Seed(), w =>
        {
            var old = w.HeroesById["a"];              // read only: no node yet
            w.HeroesById["a"] = new Hero { Id = 8 };
            old.Hp = 1;
        });

    private static PatchNode Track(FuzzState state, Action<FuzzStatePatchWrapper> mutate)
    {
        var copy = DeepCopy(state);
        var root = new PatchNode(-1);
        mutate(new FuzzStatePatchWrapper(state, root, Serializer));
        root.Prune();
        FuzzStatePatchApplier.Apply(copy, PatchCodec.Decode(PatchCodec.Encode(root)), Serializer);
        AssertStatesEqual(state, copy);
        return root;
    }
}
