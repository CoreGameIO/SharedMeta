using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// A method of a state object that writes is not forwarded as a plain read: the patch would miss the
/// change without a word.
/// </summary>
public class PatchReadOnlyAnalysisTests
{
    private static string Source(string method) => "using System.Linq;\n" + GenericHeader + $$"""
        namespace GenTest
        {
            [MessagePack.MessagePackObject] public partial class Hero { [MessagePack.Key(0)] public int Hp { get; set; } }

            public abstract class Pet { }
            public class Dog : Pet { public int Age; }
            public struct Box { public Hero Inner; public int Size; }
            public struct Plain { public int X; public string Name; }
            public class Holder { public Hero? Hero; public Hero? Kept { get; set; } public void Take(Hero h) { Kept = h; } }
            public class Applier { public Applier(Hero h) { h.Hp = 0; } }
            public class View { public readonly Hero Of; public View(Hero h) { Of = h; } }
            public class Beast { public int Age; public virtual void Feed() { } }
            public class Wolf : Beast { public override void Feed() { Age++; } }
            public interface IEntity { int Next { get; } int Calm { get; } void Tick() { } }
            public class Entity : IEntity, System.IDisposable
            {
                public int Hp;
                public int Next => ++Hp;
                public int Calm => Hp;
                public void Tick() => Hp = 0;
                public void Dispose() => Hp = 0;
            }
            public class Herd { public Hero Lead = new(); public IEnumerator<int> GetEnumerator() { Lead.Hp = 0; yield return 1; } }
            public class InitWriter(Hero h) { public int X = (h.Hp = 0); }
            public class LateWriter(Hero h) { public void Hurt() => h.Hp = 0; public int Hp => h.Hp; }
            public class Trap { private readonly Holder _to; public Trap(Holder to) { _to = to; } public Hero? P { set => _to.Hero = value; } }
            public class Case { private Hero? _hero; public Hero? Hero { get => _hero; set => _hero = value; } }
            public class HeroScope : System.IDisposable { public Hero? Target; public void Dispose() { if (Target != null) Target.Hp = 0; } }
            public class Tags : IEnumerable<int>
            {
                private int _reads;
                public IEnumerator<int> GetEnumerator() { _reads++; yield return 1; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            public class Counter { public int V; public static Counter operator ++(Counter c) { c.V++; return c; } }
            public class Table { public int this[Hero h] { get => 0; set => h.Hp = value; } }
            public static class HeroMoves { public static void Heal(this Hero h) { h.Hp = 100; } public static int Look(this Hero h) => h.Hp; }

            [MessagePack.MessagePackObject]
            public partial class Squad
            {
                [MessagePack.Key(0)] public Dictionary<int, Hero> Heroes { get; set; } = new();
                [MessagePack.Key(1)] public List<int>? Items { get; set; }
                [MessagePack.Key(2)] public Hero Lead { get; set; } = new();
                [MessagePack.Key(3)] public Plain Flat { get; set; }
                [MessagePack.Key(4)] public int[] Scores { get; set; } = new int[2];
                public object Any = new Dog();
                public Beast Pet = new Wolf();
                public IEntity Ent = new Entity();
                public Entity Res = new();
                public Herd Herd = new();
                public Counter Count = new();
                private static void Apply(System.Func<Hero> pick, int n) { pick().Hp = n; }
                public static Hero? Shared;
                private int _counter;
                public int NextId => ++_counter;
                public Hero First => Heroes[0];
                private static ref int Slot(int[] a, int i) => ref a[i];
                {{method}}
            }

            [MessagePack.MessagePackObject]
            public partial class PState : ISharedState { [MessagePack.Key(0)] public Squad Main { get; set; } = new(); }

            [MetaService(StateType = typeof(PState))]
            public interface IPatched : IMetaService { [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Touch(); }

            [MetaServiceImpl(typeof(IPatched), typeof(PState))]
            public partial class Patched : IPatched { public void Touch() { } }
        }
        """;

    private static string Forwarder(string method)
    {
        var result = RunShared(Source(method));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        return result.File("GenTest.PStatePatch.g.cs").Split('\n').Single(l => l.Contains(" M("));
    }

    [Theory]
    [InlineData("public void M() { foreach (var kv in Heroes) kv.Value.Hp = 0; }")]
    [InlineData("public void M() { foreach (var (id, hero) in Heroes) hero.Hp = id; }")]
    [InlineData("public void M() { Items ??= new List<int>(); }")]
    [InlineData("public void M() { Hero? h = null; h ??= Lead; h.Hp = 1; }")]
    [InlineData("public void M() { if (Any is Dog d) d.Age++; }")]
    [InlineData("public void M() { if (Lead is { } h) h.Hp = 1; }")]
    [InlineData("public void M() { if (Lead is var h) h.Hp = 1; }")]
    [InlineData("public void M() { switch (Any) { case Dog d: d.Age = 2; break; } }")]
    [InlineData("public void M() { var b = new Box { Inner = Lead }; b.Inner.Hp = 1; }")]
    [InlineData("public void M() { var t = (Lead, 1); t.Lead.Hp = 1; }")]
    [InlineData("public Box M() => new Box { Inner = Lead };")]
    [InlineData("public (Hero, int) M() => (Lead, 1);")]
    [InlineData("public void M() { var h = Any switch { Dog => Lead, _ => Lead }; h.Hp = 1; }")]
    [InlineData("public void M() { Ping(3); } private void Ping(int n) { if (n > 0) Pong(n - 1); Lead.Hp = n; } private void Pong(int n) { if (n > 0) Ping(n - 1); }")]
    // Nested ?. chains.
    [InlineData("public void M() { Any?.ToString()?.Trim(); Lead?.Equals(Lead)!.ToString()?.Trim(); if (Lead != null) Lead.Hp = 1; }")]
    [InlineData("public Hero? M() => Heroes?.GetValueOrDefault(1);")]
    // Views that write through to the state.
    [InlineData("public System.Span<int> M() => System.MemoryExtensions.AsSpan(Scores);")]
    [InlineData("public void M() { System.MemoryExtensions.AsSpan(Scores)[0] = 1; }")]
    // Framework calls that change an argument.
    [InlineData("public void M() { ((IDictionary<int, Hero>)Heroes).TryAdd(1, new Hero()); }")]
    [InlineData("public void M() { new List<int> { 1 }.CopyTo(Scores); }")]
    [InlineData("public void M() { new int[] { 1 }.CopyTo(Scores, 0); }")]
    // A reachable object handed to somebody else, who may write it later.
    [InlineData("public void M(List<Hero> dst) { dst.Add(Lead); }")]
    [InlineData("public void M(List<Hero> dst) { dst.AddRange(Heroes.Values); }")]
    [InlineData("public void M(Hero[] dst) { dst[0] = Lead; }")]
    [InlineData("public void M(Hero[] dst) { Heroes.Values.CopyTo(dst, 0); }")]
    [InlineData("public void M(Holder dst) { dst.Hero = Lead; }")]
    [InlineData("public void M(Holder dst) { dst.Kept = Lead; }")]
    [InlineData("public void M(Holder dst) { dst.Take(Lead); }")]
    [InlineData("public void M() { Shared = Lead; }")]
    [InlineData("public bool M(out Hero h) { h = Lead; return true; }")]
    [InlineData("public void M(Hero h) { h = Lead; h.Hp = 1; }")]
    [InlineData("public void M() { var xs = new List<Hero>(); xs.Add(Lead); xs[0].Hp = 1; }")]
    [InlineData("public void M() { var xs = new Hero[1]; xs[0] = Lead; xs[0].Hp = 1; }")]
    [InlineData("public void M() { Box b = default; b.Inner = Lead; b.Inner.Hp = 1; }")]
    [InlineData("public List<Hero> M() { var xs = new List<Hero>(); xs.Add(Lead); return xs; }")]
    [InlineData("public bool Get(out Hero h) { h = Lead; return true; } public void M() { Get(out var h); h.Hp = 1; }")]
    [InlineData("public bool Get(out Hero h) { h = Lead; return true; } public void M(Holder dst) { Get(out dst.Hero!); }")]
    // References into the state.
    [InlineData("public void M() { Slot(Scores, 0) = 1; }")]
    [InlineData("public ref int M() => ref Scores[0];")]
    [InlineData("public void M() { int d = 0; ref int r = ref d; r = ref Scores[0]; r = 1; }")]
    [InlineData("public void M(bool c) { int d = 0; (c ? ref Scores[0] : ref d) = 1; }")]
    // Code that runs without a call in sight.
    [InlineData("public int M() => NextId;")]
    [InlineData("public void M() { _ = new Applier(Lead); }")]
    [InlineData("public void M() { Pet.Feed(); }")]
    [InlineData("public List<Hero> M() => [Lead];")]
    [InlineData("public void M() { List<Hero> xs = [Lead]; xs[0].Hp = 1; }")]
    [InlineData("public bool M() { System.Func<KeyValuePair<int, Hero>, bool> p = kv => { kv.Value.Hp = 1; return true; }; return Heroes.Any(p); }")]
    [InlineData("public void M() { System.Func<Hero> f = () => Lead; f().Hp = 1; }")]
    [InlineData("public void Run() { System.Func<Hero> f = () => Lead; f().Hp = 1; } public void M() { Run(); }")]
    [InlineData("public void M() { new View(Lead).Of.Hp = 1; }")]
    [InlineData("public int M() => Ent.Next;")]
    [InlineData("public void M() { Ent.Tick(); }")]
    [InlineData("public void M() { ((System.IDisposable)Res).Dispose(); }")]
    [InlineData("public void M() { using (Res) { } }")]
    [InlineData("public void M() { using var r = Res; }")]
    [InlineData("public void M() { foreach (var i in Herd) { } }")]
    [InlineData("public void M() { _ = new InitWriter(Lead); }")]
    [InlineData("public void M() { new LateWriter(Lead).Hurt(); }")]
    [InlineData("public void M() { var c = Count; c++; }")]
    [InlineData("public void M() { var t = new Table(); t[Lead] = 1; }")]
    [InlineData("public void M() { var t = new Table(); t[Lead] += 1; }")]
    // An index counted from the end.
    [InlineData("public void M() { Items![^1] = 0; }")]
    [InlineData("public void M() { Items![^1] += 1; }")]
    [InlineData("public void M() { Scores[^1] = 0; }")]
    [InlineData("public void M() { var xs = new List<Hero> { new() }; xs[^1] = Lead; xs[0].Hp = 0; }")]
    // A function that hands out a reachable object, given to somebody else.
    [InlineData("public void M() { Apply(() => Lead, Lead.Hp); }")]
    [InlineData("public void M() { System.Action a = Lead.Heal; a(); }")]
    [InlineData("public Hero Self() { System.Func<Hero> f = Self; f().Hp = 0; return Lead; } public void M() { _ = Self(); }")]
    // Collections made of, or over, reachable objects.
    [InlineData("public List<Hero> M() => [.. Heroes.Values];")]
    [InlineData("public void M() { List<Hero> xs = [.. Heroes.Values]; xs[0].Hp = 0; }")]
    [InlineData("public void M() { var xs = new Hero[1]; Heroes.TryGetValue(1, out xs[0]!); xs[0].Hp = 0; }")]
    [InlineData("public void M() { Box b = default; Heroes.TryGetValue(1, out b.Inner!); b.Inner.Hp = 0; }")]
    [InlineData("public void M() { var xs = new Hero[1]; Heroes.Values.CopyTo(xs, 0); xs[0].Hp = 0; }")]
    [InlineData("public void M() { IDictionary<int, Hero> xs = new Dictionary<int, Hero>(); xs.TryAdd(1, Lead); xs[1].Hp = 0; }")]
    [InlineData("public void M() { var xs = new List<Hero>(); Heroes.Values.ToList().ForEach(xs.Add); xs[0].Hp = 0; }")]
    [InlineData("public void M() { var view = new System.ArraySegment<int>(Scores); ((IList<int>)view)[0] = 9; }")]
    [InlineData("public void M() { var view = new System.Collections.ObjectModel.Collection<int>(Items!); ((ICollection<int>)view).Clear(); }")]
    [InlineData("public void M() { ICollection<int> view = new System.Collections.ObjectModel.Collection<int>(Items!); view.Clear(); }")]
    [InlineData("public void M() { Heroes.Values.ToList().ForEach(h => h.Hp = 0); }")]
    [InlineData("public void M() { Heroes.Values.ToList().ForEach(HeroMoves.Heal); }")]
    [InlineData("public void M(System.Action<Hero> act) { Heroes.Values.ToList().ForEach(act); }")]
    [InlineData("public void M(System.Action<Hero> act) { var xs = new List<Hero>(); xs.Add(Lead); xs.ForEach(act); }")]
    [InlineData("public void M() { using var scope = new HeroScope(); scope.Target = Lead; }")]
    [InlineData("public void M(Holder to) { _ = new Trap(to) { P = Lead }; }")]
    // An object of an assembly without source: what its enumerator does is not known.
    [InlineData("public Microsoft.AspNetCore.Http.HeaderDictionary Marks = new(); public int M() { int n = 0; foreach (var m in Marks) n++; return n; }")]
    // Kept in a collection inside a local value.
    [InlineData("public void M() { var pair = (Heroes: new List<Hero>(), Tag: 0); pair.Heroes.Add(Lead); pair.Heroes[0].Hp = 0; }")]
    [InlineData("public struct Bag { public List<Hero> In; } public void M() { var b = default(Bag); b.In = new(); b.In.Add(Lead); b.In[0].Hp = 0; }")]
    [InlineData("public void M() { var b = new Hero[1][]; b[0] = new Hero[1]; Heroes.Values.CopyTo(b[0], 0); b[0][0].Hp = 0; }")]
    // Somebody else's function, given the objects.
    [InlineData("public void M(System.Predicate<Hero> p) { var xs = Heroes.Values.ToList(); xs.RemoveAll(p); }")]
    [InlineData("public void M(System.Comparison<Hero> c) { var xs = new List<Hero>(Heroes.Values); xs.Sort(c); }")]
    [InlineData("public bool M(System.Predicate<Hero> p) => Heroes.Values.ToList().Exists(p);")]
    [InlineData("public int M(System.Func<Hero, bool> p) => Heroes.Values.Count(p);")]
    [InlineData("public int M(System.Func<Hero, bool> p) { var q = p; return Heroes.Values.Count(q); }")]
    [InlineData("public bool M(System.Predicate<Hero> p) { System.Predicate<Hero> f = h => true; ref var r = ref f; r = p; return Heroes.Values.ToList().Exists(f); }")]
    [InlineData("public bool M(System.Predicate<Hero> p, bool c) { System.Predicate<Hero> f = h => true, g = f; ref var r = ref g; r = ref c ? ref f : ref g; r = p; return Heroes.Values.ToList().Exists(f); }")]
    [InlineData("public void M() { var own = new Hero(); ref var r = ref own; r = Heroes[1]; own.Hp = 0; }")]
    [InlineData("static void Set<T>(ref T to, T from) => to = from; public bool M(System.Predicate<Hero> p, bool c) { System.Predicate<Hero> f = h => true, g = f; Set(ref (c ? ref f : ref g), p); return Heroes.Values.ToList().Exists(f); }")]
    [InlineData("public int M(System.Func<Hero, bool>? p) => Heroes.Values.Count(p ?? (h => true));")]
    public void MethodThatWrites_MarksTheObject(string method) => Assert.Contains("MarkWholeForRawUse", Forwarder(method));

    /// <summary>
    /// Pong rests on Ping being read-only while Ping is still being looked at; asked about on its own
    /// afterwards, it must not answer from that assumption.
    /// </summary>
    [Fact]
    public void MutualRecursion_DoesNotKeepAnAssumption()
    {
        var result = RunShared(Source(
            "public void Ping(int n) { if (n > 0) Pong(n - 1); Lead.Hp = n; } public void Pong(int n) { if (n > 0) Ping(n - 1); } public void M() { Pong(3); }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var lines = result.File("GenTest.PStatePatch.g.cs").Split('\n');
        foreach (var name in new[] { " M(", " Ping(", " Pong(" })
            Assert.Contains("MarkWholeForRawUse", lines.Single(l => l.Contains(name)));
    }

    /// <summary>Each of the three rests on the others; whichever is asked first, all of them write.</summary>
    [Theory]
    [InlineData(" A(")]
    [InlineData(" B(")]
    [InlineData(" C(")]
    public void MutualRecursion_AResultThatRefutesTheAssumption_IsTakenIntoAccount(string name)
    {
        var result = RunShared(Source(
            "public void A() { _ = B(); } public Hero B() { C(); return Lead; } public void C() { System.Func<Hero> f = B; f().Hp = 0; A(); } public void M() { }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("MarkWholeForRawUse", result.File("GenTest.PStatePatch.g.cs").Split('\n').Single(l => l.Contains(name)));
    }

    /// <summary>Whoever has the list may write the hero, and the patch would not know.</summary>
    [Fact]
    public void ParameterStoredInAnotherParameter_IsNotTakenAsAWrapper()
    {
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(List<Hero> dst, Hero h) { dst.Add(h); }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var xs = new Dictionary<int, List<Hero>> { [0] = new() }; xs[0].Add(h); foreach (var x in xs[0]) x.Hp = 0; }"));
        Assert.Contains("GenTest.Squad @other", Forwarder("public void M(Squad other) { var xs = new Hero[1]; other.Heroes.Values.ToList().CopyTo(0, xs, 0, 1); xs[0].Hp = 0; }"));
        Assert.Contains("HeroPatchWrapper @h", Forwarder("public int M(Hero h) => h.Hp;"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero[] dst, Hero h) { dst[^1] = h; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var pair = (Heroes: new List<Hero>(), Tag: 0); pair.Heroes.Add(h); pair.Heroes[0].Hp = 0; }"));
        Assert.Contains("GenTest.Squad @other", Forwarder("public void M(Squad other) { var b = new Hero[1][]; b[0] = new Hero[1]; other.Heroes.Values.CopyTo(b[0], 0); b[0][0].Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var s = new Stack<List<Hero>>(); s.Push(new List<Hero>()); s.Peek().Add(h); s.Peek()[0].Hp = 0; }"));
        // The same object under two names.
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var s = new List<Hero>(); ref var r = ref s; s.Add(h); s[0].Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var o = new List<Hero>(); var s = new List<Hero>(); ref var r = ref o; r = ref s; r.Add(h); s[0].Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var s = new List<Hero>[1]; s[0] = new List<Hero>(); ref var r = ref s[0]; r.Add(h); s[0][0].Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var s = new Hero[1]; ref var r = ref s[0]; r = h; s[0].Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("sealed class Slots { readonly Hero[] _s = new Hero[1]; public ref Hero At(int i) => ref _s[i]; } public void M(Hero h) { var s = new Slots(); s.At(0) = h; s.At(0).Hp = 0; }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero h) { var s = new System.Span<Hero>(new Hero[1]); ref var r = ref s; s[0] = h; s[0].Hp = 0; }"));
        // A collection inside the caller's collection is as plain as that one, whatever it is reached through.
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(List<List<Hero>> b, Hero h) { b[0].Add(h); }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(List<List<Hero>> b, Hero h) { var first = b[0]; first.Add(h); }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(List<List<Hero>> b, Hero h) { foreach (var each in b) each.Add(h); }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(List<List<Hero>> b, Hero h) { b.First().Add(h); }"));
        Assert.Contains("GenTest.Hero @h", Forwarder("public void M(Hero[][] b, Hero h) { b[0][0] = h; }"));
        Assert.Contains("HeroPatchWrapper @h", Forwarder("public void M(Hero h) { Lead = h; }"));
        Assert.Contains("HeroPatchWrapper @h", Forwarder("public void M(Squad other, Hero h) { other.Lead = h; other.Heroes.Add(1, h); }"));
    }

    [Fact]
    public async Task DeeplyNestedStructs_AreAnswered()
    {
        var types = "public struct L0 { public int A, B; }" + string.Concat(Enumerable.Range(1, 40).Select(i => $" public struct L{i} {{ public L{i - 1} A, B; }}"));
        var run = Task.Run(() => Forwarder($"{types} private L40 _deep = default; public L40 M() => _deep;"));
        Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30))) == run, "the analysis takes exponential time");
        Assert.DoesNotContain("MarkWholeForRawUse", await run);
    }

    [Theory]
    [InlineData("public int M() => Ent.Calm;")]
    [InlineData("public int M() { int n = 0; foreach (var h in Heroes.Values.Where(h => h.Hp > 0)) n += h.Hp; return n; }")]
    [InlineData("public System.Collections.ObjectModel.ReadOnlyCollection<int> Fixed = new(new int[1]); public int M() { int n = 0; foreach (var i in Fixed) n += i; return n; }")]
    [InlineData("public int M() => new LateWriter(Lead).Hp;")]
    [InlineData("public int M() { System.Func<int> f = Lead.Look; return f(); }")]
    [InlineData("public int M() => Items![^1];")]
    [InlineData("public int M() => Heroes.Values.ToList()[^1].Hp;")]
    [InlineData("public List<int> M() => [.. Items!];")]
    [InlineData("public int M() { var xs = new Hero[Heroes.Count]; Heroes.Values.CopyTo(xs, 0); return xs.Length; }")]
    [InlineData("public int M() { IDictionary<int, Hero> xs = new Dictionary<int, Hero>(); foreach (var (id, h) in Heroes) xs.TryAdd(id, h); return xs.Count; }")]
    [InlineData("public int M(bool big) { var xs = big ? new List<Hero>(16) : new List<Hero>(); xs.Add(Lead); return xs.Count; }")]
    [InlineData("public int M() { var xs = new List<Hero>(); Heroes.Values.ToList().ForEach(xs.Add); return xs.Count; }")]
    [InlineData("public int M() { int n = 0; Heroes.Values.ToList().ForEach(h => n += h.Hp); return n; }")]
    [InlineData("public int M() => new Case { Hero = Lead }.Hero!.Hp;")]
    [InlineData("private Hero? Seek(int n) => n > 0 ? Seek(n - 1) : Lead; public int M() => Seek(3)!.Hp;")]
    [InlineData("public int M() { int n = 0; foreach (var kv in Heroes) n += kv.Value.Hp; return n; }")]
    [InlineData("public int M() { int n = 0; foreach (var (id, hero) in Heroes) n += hero.Hp + id; return n; }")]
    [InlineData("public int M() => Lead is { Hp: > 0 } h ? h.Hp : 0;")]
    [InlineData("public Plain M() => Flat;")]
    [InlineData("public int M() { List<int>? copy = null; copy ??= new List<int>(); copy.Add(1); return copy.Count; }")]
    [InlineData("public int M(int n = 2) => n > 0 ? M(n - 1) : Lead.Hp;")]
    [InlineData("public int M() => Lead?.Hp ?? 0;")]
    [InlineData("public int M() => Items?.ToArray()?.Length ?? 0;")]
    [InlineData("public int M() => First.Hp;")]
    [InlineData("private Hero Pick(int i) => Heroes[i]; public int M() => Pick(1).Hp;")]
    [InlineData("public int M() { var xs = new List<Hero>(); foreach (var h in Heroes.Values) if (h.Hp > 0) xs.Add(h); return xs.Count; }")]
    [InlineData("public int M() { var xs = new Hero[1]; xs[0] = Lead; return xs[0].Hp; }")]
    [InlineData("public int M() => new View(Lead).Of.Hp;")]
    [InlineData("public void M(List<int> dst) { dst.AddRange(Scores); }")]
    [InlineData("public int M() => Heroes.Values.Where(h => h.Hp > 0).Sum(h => h.Hp);")]
    [InlineData("public int M() { System.Func<Hero, bool> p = h => h.Hp > 0; return Heroes.Values.Count(p); }")]
    [InlineData("public bool M(string prefix) => Flat.Name.StartsWith(prefix) && Flat.Name.Trim().Length > 0;")]
    [InlineData("public int M(System.Func<int, bool> p) => Items!.Count(p);")]
    [InlineData("public int M() { System.Predicate<Hero> p = h => h.Hp > 0; return Heroes.Values.ToList().FindAll(p).Count; }")]
    [InlineData("public int M(bool all) { System.Func<Hero, bool> p = all ? h => true : h => h.Hp > 0; return Heroes.Values.Count(p); }")]
    [InlineData("public int M() { int n = 0; System.Action<Hero> add = h => n += h.Hp; Heroes.Values.ToList().ForEach(add); return n; }")]
    public void MethodThatReads_StaysExact(string method) => Assert.DoesNotContain("MarkWholeForRawUse", Forwarder(method));
}
