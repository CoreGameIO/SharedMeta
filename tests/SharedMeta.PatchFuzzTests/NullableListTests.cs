using System.Collections.Generic;
using SharedMeta.Core.Patch;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// A nullable collection may be null on the sender, the receiver, or both. The wrapper must read
/// exactly what the raw state holds: the same method body runs against the raw state in Optimistic
/// and against the wrapper in ServerPatch / DeepDesync, so a null field reads as null, branches the
/// same way, and a pure read records no patch.
/// </summary>
public class NullableListTests
{
    [Fact]
    public void AssigningAList_ToANullField_Converges()
        => AssertRoundtrip(SeedSimple(), w => w.SetOptionalTags(new List<string> { "a", "b" }));

    [Fact]
    public void ReadingANullField_ReadsNull_AndRecordsNothing()
    {
        var seed = SeedSimple();
        var root = new PatchNode { FieldId = -1 };
        var w = new FuzzStatePatchWrapper(seed, root, Serializer);

        Assert.Null(w.OptionalTags);
        Assert.Null(w.OptionalHeroes);
        Assert.Null(w.OptionalCounters);
        Assert.Null(w.OptionalFlags);
        Assert.Equal(0, w.OptionalTags?.Count ?? 0);

        root.Prune();
        Assert.Null(seed.OptionalTags);
        Assert.Null(seed.OptionalHeroes);
        Assert.Null(seed.OptionalCounters);
        Assert.Null(seed.OptionalFlags);
        Assert.True(root.Children == null || root.Children.Count == 0);
    }

    [Fact]
    public void LazyInitThroughTheWrapper_ThenAdd_Converges()
    {
        var seed = SeedSimple();
        AssertRoundtrip(seed, w =>
        {
            w.OptionalTags ??= new List<string>();
            w.OptionalTags.Add("first");
            w.OptionalTags.Add("second");
        });
        Assert.Equal(new[] { "first", "second" }, seed.OptionalTags);
    }

    [Fact]
    public void AssigningNull_ToAPopulatedField_Converges()
    {
        var seed = SeedSimple();
        seed.OptionalTags = new List<string> { "x" };
        AssertRoundtrip(seed, w => w.OptionalTags = null);
        Assert.Null(seed.OptionalTags);
    }

    [Fact]
    public void ElementWrappableList_NullField_AssignAddAndMutate_Converges()
        => AssertRoundtrip(SeedSimple(), w =>
        {
            w.OptionalHeroes = new List<Hero>();
            w.OptionalHeroes!.Add(new Hero { Id = 7, Name = "Seven", Stats = new Stats { Hp = 1 } });
            w.OptionalHeroes[0].Level = 3;
        });

    [Fact]
    public void NullableDictionaryAndSet_AssignThenMutate_Converges()
        => AssertRoundtrip(SeedSimple(), w =>
        {
            w.OptionalCounters = new Dictionary<string, int>();
            w.OptionalCounters!["a"] = 1;
            w.OptionalFlags = new HashSet<int>();
            w.OptionalFlags!.Add(5);
        });

    [Fact]
    public void NullableDictionary_PopulatedToNull_Converges()
    {
        var seed = SeedSimple();
        seed.OptionalCounters = new Dictionary<string, int> { ["k"] = 2 };
        AssertRoundtrip(seed, w => w.OptionalCounters = null);
        Assert.Null(seed.OptionalCounters);
    }
}
