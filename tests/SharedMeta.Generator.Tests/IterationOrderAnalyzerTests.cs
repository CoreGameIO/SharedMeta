using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SharedMeta.Generator.Generators;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// SMORDER001-003: client-run code (Optimistic / Server / CrossOptimistic and what it calls) must not
/// depend on the iteration order of a dictionary or hash set that comes from state.
/// </summary>
public class IterationOrderAnalyzerTests
{
    private static string Service(string mode, string methods, string body, string helpers = "") => GenericHeader + $$"""
        namespace GenTest
        {
            using System.Linq;

            [MessagePack.MessagePackObject]
            public partial class OState : ISharedState
            {
                [MessagePack.Key(0)] public Dictionary<string, int> Items { get; set; } = new();
                [MessagePack.Key(1)] public Dictionary<string, double> Weights { get; set; } = new();
                [MessagePack.Key(2)] public int Total { get; set; }
                [MessagePack.Key(3)] public double Score { get; set; }
                [MessagePack.Key(4)] public Dictionary<string, Unit> Units { get; set; } = new();
            }

            [MessagePack.MessagePackObject]
            public partial class Unit
            {
                [MessagePack.Key(0)] public double Cooldown { get; set; }
                [MessagePack.Key(1)] public List<int> Buffs { get; set; } = new();
            }

            [MetaService(StateType = typeof(OState))]
            public interface IOrdered : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.{{mode}})] {{methods}}
            }

            [MetaServiceImpl(typeof(IOrdered), typeof(OState))]
            public partial class Ordered : IOrdered
            {
        {{body}}
            }

            public static class Helpers
            {
        {{helpers}}
            }
        }
        """;

    private static List<string> Run(string source)
    {
        var result = RunShared(source);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        return result.Output
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new IterationOrderAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().Result
            .Where(d => d.Id.StartsWith("SMORDER"))
            .Select(d => d.Id + " " + d.GetMessage())
            .ToList();
    }

    [Fact]
    public void LoopOverStateDictionary_InOptimisticCode_IsReported()
    {
        var found = Run(Service("Optimistic", "void Touch();",
            "public void Touch() { foreach (var kv in State.Items) State.Total += kv.Value; }"));
        var d = Assert.Single(found);
        Assert.StartsWith("SMORDER002", d);
        Assert.Contains("State.Items", d);
        Assert.Contains("IOrdered.Touch, Optimistic", d);
    }

    [Theory]
    [InlineData("foreach (var kv in State.Items.Unordered()) State.Total += kv.Value;")]          // stated
    [InlineData("foreach (var kv in State.Items.OrderBy(k => k.Key)) State.Total += kv.Value;")]  // ordered
    public void UnorderedMarkerOrOrdering_IsNotReported(string loop)
        => Assert.Empty(Run(Service("Optimistic", "void Touch();", $"public void Touch() {{ {loop} }}")));

    [Fact]
    public void ServerPatchCode_RunsOnlyOnTheServer_AndIsNotReported()
        => Assert.Empty(Run(Service("ServerPatch", "void Touch();",
            "public void Touch() { foreach (var kv in State.Items) State.Total += kv.Value; }")));

    [Fact]
    public void MethodArgument_IsTheSameOnBothSides_AndIsNotReported()
        => Assert.Empty(Run(Service("Optimistic", "void Grant(Dictionary<string, int> grants);",
            "public void Grant(Dictionary<string, int> grants) { foreach (var kv in grants) State.Total += kv.Value; Helpers.Add(grants); }",
            "public static int Add(IReadOnlyDictionary<string, int> source) { int n = 0; foreach (var kv in source) n += kv.Value; return n; }")));

    [Fact]
    public void HelperHandedState_IsReported_InTheHelper()
    {
        var found = Run(Service("Server", "void Touch();",
            "public void Touch() { State.Total = Helpers.Add(State.Items); }",
            "public static int Add(IReadOnlyDictionary<string, int> source) { int n = 0; foreach (var kv in source) n += kv.Value; return n; }"));
        var d = Assert.Single(found);
        Assert.Contains("'source'", d);
        Assert.Contains("IOrdered.Touch, Server", d);
    }

    [Fact]
    public void PositionalQueries_AndFloatingSums_AreReported()
    {
        var found = Run(Service("Optimistic", "void Touch();", """
                public void Touch()
                {
                    State.Total = State.Items.Values.First();
                    State.Total += State.Items.OrderBy(k => k.Key).First().Value;   // ordered: fine
                    State.Score = State.Weights.Values.Sum();
                    State.Total += State.Items.Values.Sum();                          // integer sum: fine
                }
            """));
        Assert.Equal(2, found.Count);
        Assert.All(found, d => Assert.StartsWith("SMORDER001", d));
        Assert.Contains(found, d => d.Contains("'First'"));
        Assert.Contains(found, d => d.Contains("'Sum'"));
    }

    [Fact]
    public void UnorderedLoop_ChangingOnlyTheCurrentElement_IsNotReported()
        => Assert.Empty(Run(Service("Optimistic", "void Tick(double dt);", """
                public void Tick(double dt)
                {
                    foreach (var kv in State.Units.Unordered())
                    {
                        kv.Value.Cooldown -= dt;
                        kv.Value.Buffs.Add(1);
                        var unit = kv.Value;
                        unit.Cooldown += 0.5;
                        double local = 0;
                        local += unit.Cooldown;
                    }
                }
            """)));

    [Fact]
    public void UnorderedLoop_OverAMethodArgument_IsNotChecked()
        => Assert.Empty(Run(Service("Optimistic", "void Grant(Dictionary<string, double> weights);", """
                public void Grant(Dictionary<string, double> weights)
                {
                    foreach (var kv in weights.Unordered()) State.Score += kv.Value;
                }
            """)));

    [Fact]
    public void MethodsOfAContract_DeclaredOnTheImpl_AreEntries()
    {
        // A framework contract (another assembly) implemented by the service: its methods carry
        // [MetaMethod] on the impl.
        var source = Service("ServerPatch", "void Other();", """
                public void Other() { }
                [MetaMethod(Alias = "OnMatchFound", Mode = ExecutionMode.Server, GenerateClientApi = false)]
                public void OnMatchFound(SharedMeta.Core.Framework.MatchFoundEvent @event) { foreach (var kv in State.Items) State.Total += kv.Value; }
                [MetaMethod(Alias = "OnMatchCancelled", Mode = ExecutionMode.ServerPatch, GenerateClientApi = false)]
                public void OnMatchCancelled(SharedMeta.Core.Framework.MatchCancelledEvent @event) { }
                [MetaMethod(Alias = "OnMatchmakingUpdate", Mode = ExecutionMode.ServerPatch, GenerateClientApi = false)]
                public void OnMatchmakingUpdate(SharedMeta.Core.Framework.MatchmakingUpdateEvent @event) { }
            """).Replace("public interface IOrdered : IMetaService", "public interface IOrdered : IMetaService, SharedMeta.Core.Framework.ILobbyListener");
        var d = Assert.Single(Run(source));
        Assert.Contains("IOrdered.OnMatchFound, Server", d);
    }

    [Fact]
    public void UnorderedLoop_ThatDependsOnTheOrder_IsReported()
    {
        var found = Run(Service("Optimistic", "void Touch();", """
                public void Touch()
                {
                    var picked = new List<string>();
                    foreach (var kv in State.Weights.Unordered())
                    {
                        State.Score += kv.Value;
                        picked.Add(kv.Key);
                        if (Context.Random.Next(2) == 0) State.Total++;
                    }
                }
            """));
        Assert.Equal(3, found.Count);
        Assert.All(found, d => Assert.StartsWith("SMORDER003", d));
        Assert.Contains(found, d => d.Contains("floating-point"));
        Assert.Contains(found, d => d.Contains("appends"));
        Assert.Contains(found, d => d.Contains("random"));
    }
}
