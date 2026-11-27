using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// The read-only contract for <c>Query</c> / <c>LocalQuery</c> bodies: what is rejected, and the
/// names that must not be mistaken for violations.
/// </summary>
public class ReadOnlyMethodValidatorTests
{
    private static string Source(string interfaceMethods, string implMembers, string deps = "") => GenericHeader + $$"""
        namespace GenTest
        {
            [ServerMetaService]
            public interface IDiceService : IMetaService { int Next(int max); }

            [MessagePack.MessagePackObject]
            [NamedRandom("Combat")]
            public partial class RoState : ISharedState
            {
                [MessagePack.Key(0)] public int Count { get; set; }
            }

            [MetaService(StateType = typeof(RoState))]
            public interface IRo : IMetaService
            {
        {{interfaceMethods}}
            }

            [MetaServiceImpl(typeof(IRo), typeof(RoState){{deps}})]
            public partial class Ro : IRo
            {
        {{implMembers}}
            }
        }
        """;

    private static List<string> Violations(string source)
        => RunShared(source).Errors.Select(e => e.GetMessage()).Where(m => m.Contains("Mode = ExecutionMode.")).ToList();

    [Theory]
    [InlineData("State.Count++;")]
    [InlineData("++State.Count;")]
    [InlineData("State.Count--;")]
    [InlineData("--State.Count;")]
    public void IncrementAndDecrement_OfState_AreRejected(string statement)
    {
        var violations = Violations(Source(
            "[MetaMethod(Mode = ExecutionMode.Query)] int Peek();",
            $"public int Peek() {{ {statement} return State.Count; }}"));

        Assert.Contains(violations, v => v.Contains("Ro.Peek") && v.Contains("increment/decrement"));
    }

    [Fact]
    public void IncrementOfALocal_IsAllowed()
    {
        var violations = Violations(Source(
            "[MetaMethod(Mode = ExecutionMode.LocalQuery)] int Peek();",
            "public int Peek() { var n = State.Count; n++; return n; }"));

        Assert.Empty(violations);
    }

    [Fact]
    public void LegacyQueryFlag_IsValidated()
    {
        var violations = Violations(Source(
            "#pragma warning disable CS0618\n[MetaMethod(Query = true)] int Peek();\n#pragma warning restore CS0618",
            "public int Peek() { State.Count = 1; return 1; }"));

        Assert.Contains(violations, v => v.Contains("Ro.Peek") && v.Contains("direct assignment"));
    }

    [Fact]
    public void DeclaredNamedRandom_IsRejected_ButALocalEndingInRandom_IsNot()
    {
        var flagged = Violations(Source(
            "[MetaMethod(Mode = ExecutionMode.Query)] int Peek();",
            "public int Peek() => CombatRandom.Next(6);"));
        Assert.Contains(flagged, v => v.Contains("CombatRandom"));

        var clean = Violations(Source(
            "[MetaMethod(Mode = ExecutionMode.Query)] string Peek(bool allowRandom);",
            "public string Peek(bool allowRandom) => allowRandom.ToString();"));
        Assert.Empty(clean);
    }

    [Fact]
    public void ServerMetaServiceDependency_IsRejected()
    {
        var violations = Violations(Source(
            "[MetaMethod(Mode = ExecutionMode.Query)] int Peek();",
            "public int Peek() => DiceService.Next(6);",
            deps: ", typeof(IDiceService)"));

        Assert.Contains(violations, v => v.Contains("server service 'DiceService'"));
    }
}
