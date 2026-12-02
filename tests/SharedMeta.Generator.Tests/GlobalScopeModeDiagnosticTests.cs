using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharedMeta.Generator;
using Xunit;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// <c>SHMETA_OPT_GLOBAL</c>: Optimistic / CrossOptimistic on a service over an
/// <c>[EntityScope(Global)]</c> state that declares a config fails the build, unless the method
/// opts out with <c>AllowOptimisticOnGlobal = true</c>.
/// </summary>
public class GlobalScopeModeDiagnosticTests
{
    private const string Id = "SHMETA_OPT_GLOBAL";

    private static string Source(string scope, string serviceConfig, string methods) => $$"""
        using SharedMeta.Core;

        [assembly: MetaSerializer(SerializerType.Generic)]

        namespace GenTest
        {
            public class ScopeConfig { public int Value { get; set; } }

            [MessagePack.MessagePackObject]
            {{scope}}
            public partial class ScopeState : ISharedState
            {
                [MessagePack.Key(0)] public int Value { get; set; }
            }

            [MetaService(StateType = typeof(ScopeState))]
            {{serviceConfig}}
            public interface IScopeService : IMetaService
            {
        {{methods}}
            }
        }
        """;

    private const string Global = "[EntityScope(EntityScope.Global)]";
    private const string WithConfig = "[ServiceConfig(typeof(ScopeConfig), \"Cfg\")]";

    [Fact]
    public void DefaultMode_OnGlobalWithConfig_IsAnError()
    {
        var diagnostics = Run(Source(Global, WithConfig, "[MetaMethod] void Bump();"));

        var d = Assert.Single(diagnostics, x => x.Id == Id);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("IScopeService.Bump", d.GetMessage());
        Assert.Contains("Optimistic", d.GetMessage());
    }

    [Fact]
    public void ExplicitOptimisticAndCrossOptimistic_AreErrors_ServerModesAreNot()
    {
        var diagnostics = Run(Source(Global, WithConfig, """
                    [MetaMethod(Mode = ExecutionMode.Optimistic)] void A();
                    [MetaMethod(Mode = ExecutionMode.CrossOptimistic)] void B();
                    [MetaMethod(Mode = ExecutionMode.Server)] void C();
                    [MetaMethod(Mode = ExecutionMode.ServerPatch)] void D();
                    [MetaMethod(Mode = ExecutionMode.Query)] int E();
            """));

        var flagged = diagnostics.Where(x => x.Id == Id).Select(x => x.GetMessage()).ToList();
        Assert.Equal(2, flagged.Count);
        Assert.Contains(flagged, m => m.Contains("IScopeService.A"));
        Assert.Contains(flagged, m => m.Contains("IScopeService.B") && m.Contains("CrossOptimistic"));
    }

    [Fact]
    public void LegacyQueryAndSignalFlags_AreNotFlagged()
    {
        var diagnostics = Run(Source(Global, WithConfig, """
            #pragma warning disable CS0618
                    [MetaMethod(Query = true)] int Peek();
                    [MetaMethod(Signal = true)] void Ping();
            #pragma warning restore CS0618
            """));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
    }

    [Fact]
    public void AllowOptimisticOnGlobal_SilencesTheMethod()
    {
        var diagnostics = Run(Source(Global, WithConfig, """
                    [MetaMethod(AllowOptimisticOnGlobal = true)] void Bump();
            """));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
    }

    [Fact]
    public void GlobalWithoutConfig_IsNotFlagged()
    {
        var diagnostics = Run(Source(Global, "", "[MetaMethod] void Bump();"));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[EntityScope(EntityScope.Private)]")]
    [InlineData("[EntityScope(EntityScope.Shared)]")]
    public void NonGlobalScopes_AreNotFlagged(string scope)
    {
        var diagnostics = Run(Source(scope, WithConfig, "[MetaMethod] void Bump();"));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
    }

    private static List<Diagnostic> Run(string source)
    {
        var compilation = CSharpCompilation.Create(
            "GenTest.Shared",
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SharedMetaGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var generatorDiagnostics);
        return generatorDiagnostics.ToList();
    }

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        foreach (var path in tpa.Split(Path.PathSeparator))
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) paths.Add(path);
        foreach (var path in Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.StartsWith("SharedMeta.Generator", StringComparison.Ordinal)) continue;
            paths.Add(path);
        }
        return paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    });
}
