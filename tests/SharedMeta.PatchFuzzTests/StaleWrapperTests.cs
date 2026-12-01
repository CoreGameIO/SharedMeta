using System.Collections.Generic;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// A wrapper obtained before its field was assigned a new value keeps writing into the previous
/// object, which is no longer in the state: those writes must stay out of the patch instead of
/// being applied to the new value on the receiver. And a wrapper obtained before its parent was
/// re-recorded whole (SetDirty) still writes into the current object: those writes must reach it.
/// </summary>
public class StaleWrapperTests
{
    [Fact]
    public void Dictionary_AssignedAnew_OldWrapperWritesAreDropped()
        => AssertRoundtrip(SeedWithCounters(("a", 1)), w =>
        {
            var old = w.Counters;
            w.Counters = new Dictionary<string, int> { ["n"] = 1 };
            old["x"] = 5;
            old.Remove("a");
            old.Clear();
        });

    [Fact]
    public void WrappedDictionary_AssignedAnew_OldWrappersWritesAreDropped()
    {
        var seed = SeedSimple();
        seed.HeroesById["a"] = new Hero { Id = 1, Hp = 10 };
        AssertRoundtrip(seed, w =>
        {
            var old = w.HeroesById;
            var hero = w.HeroesById["a"];
            w.HeroesById = new Dictionary<string, Hero> { ["a"] = new Hero { Id = 2, Hp = 20 } };
            hero.Hp = 99;
            old["b"] = new Hero { Id = 3 };
            w.HeroesById["a"].Level = 7;   // the new value's own wrapper: recorded
        });
    }

    [Fact]
    public void List_AssignedAnew_OldWrapperOpsAreDropped()
        => AssertRoundtrip(SeedWithNumbers(1, 2, 3), w =>
        {
            var old = w.Numbers;
            w.Numbers = new List<int> { 9 };
            old.Add(7);
            old.RemoveAt(0);
            w.Numbers.Add(10);
        });

    [Fact]
    public void WrappedList_AssignedAnew_OldWrappersWritesAreDropped()
        => AssertRoundtrip(SeedWithHeroes(2), w =>
        {
            var old = w.Heroes;
            var first = w.Heroes[0];
            w.Heroes = new List<Hero> { new Hero { Id = 50 } };
            first.Hp = 1;
            old.Add(new Hero { Id = 60 });
        });

    [Fact]
    public void HashSet_AssignedAnew_OldWrapperWritesAreDropped()
        => AssertRoundtrip(SeedWithFlags(1, 2), w =>
        {
            var old = w.Flags;
            w.Flags = new HashSet<int> { 5 };
            old.Add(9);
        });

    [Fact]
    public void SubObject_AssignedAnew_OldWrapperWritesAreDropped()
        => AssertRoundtrip(SeedSimple(), w =>
        {
            var old = w.RequiredProfile;
            var achievements = w.RequiredProfile.Achievements;
            w.RequiredProfile = new Profile { DisplayName = "new", Level = 3 };
            old.Level = 99;
            achievements.Add("lost");
            w.RequiredProfile.Achievements.Add("kept");
        });

    [Fact]
    public void ParentRecordedWhole_LaterWritesThroughAnEarlierWrapper_Arrive()
        => AssertRoundtrip(SeedSimple(), w =>
        {
            var achievements = w.RequiredProfile.Achievements;
            w.RequiredProfile.SetDirty();
            achievements.Add("late");
        });
}
