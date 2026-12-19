using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharedMeta.Generator;
using Xunit;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Compile-time validation and codegen emission for <c>[OfflineReplay]</c>:
/// <list type="bullet">
///   <item><c>SHMETA_OFFLINE_REPLAY_SCOPE</c> error on <c>EntityScope.Shared</c> and <c>EntityScope.Global</c>.</item>
///   <item>Allowed on <c>EntityScope.Private</c> (explicit or default).</item>
///   <item><c>MetaServerSignature.OfflineReplayWindows</c> populated with the configured window.</item>
/// </list>
/// </summary>
public class OfflineReplayDiagnosticTests
{
    private const string Id = "SHMETA_OFFLINE_REPLAY_SCOPE";

    private static string Source(string scopeAttr, string offlineAttr) => $$"""
        using SharedMeta.Core;

        [assembly: MetaSerializer(SerializerType.Generic)]

        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            {{scopeAttr}}
            {{offlineAttr}}
            public partial class BaseState : ISharedState
            {
                [MessagePack.Key(0)] public int Value { get; set; }
            }

            [MetaService(StateType = typeof(BaseState), Idempotent = true)]
            public interface IBaseService : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] void Tick();
            }
        }
        """;

    [Theory]
    [InlineData("[EntityScope(EntityScope.Shared)]", "Shared")]
    [InlineData("[EntityScope(EntityScope.Global)]", "Global")]
    public void OfflineReplay_OnSharedOrGlobalScope_IsCompileError(string scopeAttr, string expectedScope)
    {
        var (diagnostics, _) = Run(Source(scopeAttr, "[OfflineReplay(MaxWindowSeconds = 3600)]"));

        var d = Assert.Single(diagnostics, x => x.Id == Id);
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains("BaseState", d.GetMessage());
        Assert.Contains(expectedScope, d.GetMessage());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[EntityScope(EntityScope.Private)]")]
    public void OfflineReplay_OnPrivateOrDefaultScope_Succeeds_AndEmitsSignatureWindow(string scopeAttr)
    {
        var (diagnostics, generatedSources) = Run(Source(scopeAttr, "[OfflineReplay(MaxWindowSeconds = 7200)]"));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
        var discovery = Assert.Single(generatedSources, s => s.Contains("ServerSignature"));
        Assert.Contains("OfflineReplayWindows", discovery);
        Assert.Contains("[\"GenTest.BaseState\"] = 7200", discovery);
    }

    [Fact]
    public void OfflineReplay_DefaultWindow_Emits86400()
    {
        var (diagnostics, generatedSources) = Run(Source("[EntityScope(EntityScope.Private)]", "[OfflineReplay]"));

        Assert.DoesNotContain(diagnostics, x => x.Id == Id);
        var discovery = Assert.Single(generatedSources, s => s.Contains("ServerSignature"));
        Assert.Contains("[\"GenTest.BaseState\"] = 86400", discovery);
    }

    private static (List<Diagnostic> Diagnostics, List<string> Sources) Run(string source)
    {
        var compilation = CSharpCompilation.Create(
            "GenTest.Shared",
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SharedMetaGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        var result = driver.GetRunResult();
        var sources = result.GeneratedTrees.Select(t => t.GetText().ToString()).ToList();
        return (diagnostics.ToList(), sources);
    }

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var refs = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            refs.Add(MetadataReference.CreateFromFile(path));

        foreach (var asm in new[] { typeof(SharedMeta.Core.MetaServiceAttribute).Assembly, typeof(MessagePack.MessagePackObjectAttribute).Assembly })
            if (!string.IsNullOrEmpty(asm.Location))
                refs.Add(MetadataReference.CreateFromFile(asm.Location));

        return refs.ToArray();
    });
}
