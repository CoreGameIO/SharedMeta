using System.Collections.Generic;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// A nullable list may be null on the sender, the receiver, or both. The applier used to skip the
/// whole patch for a null receiver field, and reading a null list through the wrapper threw.
/// </summary>
public class NullableListTests
{
    [Fact]
    public void AssigningAList_ToANullField_Converges()
        => AssertRoundtrip(SeedSimple(), w => w.SetOptionalTags(new List<string> { "a", "b" }));

    [Fact]
    public void AddingThroughTheWrapper_ToANullField_MaterializesAndConverges()
    {
        var seed = SeedSimple();
        AssertRoundtrip(seed, w =>
        {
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
        AssertRoundtrip(seed, w => w.SetOptionalTags(null));
        Assert.Null(seed.OptionalTags);
    }

    [Fact]
    public void ElementWrappableList_NullField_AddAndMutate_Converges()
        => AssertRoundtrip(SeedSimple(), w =>
        {
            w.OptionalHeroes.Add(new Hero { Id = 7, Name = "Seven", Stats = new Stats { Hp = 1 } });
            w.OptionalHeroes[0].Level = 3;
        });
}
