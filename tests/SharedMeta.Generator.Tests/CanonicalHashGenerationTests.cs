using Microsoft.CodeAnalysis;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// The generated <c>{State}CanonicalHash</c>: deep state checks use it on both sides, it walks base
/// classes, and a member hashed through order-dependent bytes is reported.
/// </summary>
public class CanonicalHashGenerationTests
{
    private static string State(string types, string members) => GenericHeader + $$"""
        namespace GenTest
        {
        {{types}}
            [MessagePack.MessagePackObject]
            public partial class HState : ISharedState
            {
        {{members}}
            }

            [MetaService(StateType = typeof(HState))]
            public interface IHashed : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic, DeepStateCheck = SnapshotTiming.Both)] void Bump();
            }

            [MetaServiceImpl(typeof(IHashed), typeof(HState))]
            public partial class Hashed : IHashed
            {
                public void Bump() { State.Value++; }
            }
        }
        """;

    [Fact]
    public void DeepStateCheck_ComparesTheCanonicalHash_OnBothSides()
    {
        var result = RunShared(State("", """
                [MessagePack.Key(0)] public int Value { get; set; }
                [MessagePack.Key(1)] public Dictionary<string, int> Counts { get; set; } = new();
            """));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("GenTest.HStateCanonicalHash.Compute", result.File("IHashedDispatcher.g.cs"));
        Assert.Contains("GenTest.HStateCanonicalHash.Compute", result.File("HashedApiClient.g.cs"));
        var hash = result.File("GenTest.HStateCanonicalHash.g.cs");
        Assert.Contains("UnorderedHash", hash);   // the dictionary
    }

    [Fact]
    public void BaseClassMembers_AreHashed()
    {
        var result = RunShared(State("""
                public abstract class RecordBase { [MessagePack.Key(0)] public long Gold { get; set; } }
                [MessagePack.MessagePackObject] public partial class Record : RecordBase { [MessagePack.Key(1)] public int Xp { get; set; } }
            """, """
                [MessagePack.Key(0)] public int Value { get; set; }
                [MessagePack.Key(1)] public Record Main { get; set; } = new();
            """));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var hash = result.File("GenTest.HStateCanonicalHash.g.cs");
        Assert.Contains("v.Gold", hash);
        Assert.Contains("v.Xp", hash);
    }

    [Fact]
    public void UnreadableMemberHoldingADictionary_IsReported_AndICanonicalHashableSilencesIt()
    {
        const string opaque = """
                [MessagePack.MessagePackObject]
                public class Ledger { [MessagePack.Key(0)] private Dictionary<string, long> _entries = new(); }
            """;
        var reported = RunShared(State(opaque, """
                [MessagePack.Key(0)] public int Value { get; set; }
                [MessagePack.Key(1)] public Ledger Book { get; set; } = new();
            """));

        Assert.True(reported.Errors.Count == 0, reported.ErrorText);
        var d = Assert.Single(reported.GeneratorDiagnostics, x => x.Id == "SMHASH001");

        // A runtime cache that is not serialized is not in the bytes: nothing to report.
        var cacheOnly = RunShared(State("""
                [MessagePack.MessagePackObject]
                public class Ledger
                {
                    [MessagePack.Key(0)] private long _total;
                    [MessagePack.IgnoreMember] private Dictionary<string, long> _cache = new();
                }
            """, """
                [MessagePack.Key(0)] public int Value { get; set; }
                [MessagePack.Key(1)] public Ledger Book { get; set; } = new();
            """));
        Assert.DoesNotContain(cacheOnly.GeneratorDiagnostics, x => x.Id == "SMHASH001");
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.Contains("Book", d.GetMessage());

        const string hashable = """
                [MessagePack.MessagePackObject]
                public class Ledger : SharedMeta.Core.Diagnostics.ICanonicalHashable
                {
                    [MessagePack.Key(0)] private Dictionary<string, long> _entries = new();
                    public void AddCanonicalHash(ref SharedMeta.Core.Diagnostics.CanonicalHash hash)
                    {
                        var set = new SharedMeta.Core.Diagnostics.UnorderedHash();
                        foreach (var e in _entries)
                        {
                            var x = new SharedMeta.Core.Diagnostics.CanonicalHash();
                            x.Add(e.Key);
                            x.Add(e.Value);
                            set.Add(x);
                        }
                        hash.AddUnordered(set);
                    }
                }
            """;
        var silenced = RunShared(State(hashable, """
                [MessagePack.Key(0)] public int Value { get; set; }
                [MessagePack.Key(1)] public Ledger Book { get; set; } = new();
            """));

        Assert.True(silenced.Errors.Count == 0, silenced.ErrorText);
        Assert.DoesNotContain(silenced.GeneratorDiagnostics, x => x.Id == "SMHASH001");
        Assert.Contains("AddCanonicalHash(ref h)", silenced.File("GenTest.HStateCanonicalHash.g.cs"));
    }
}
