using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharedMeta.Generator;
using Xunit;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Foreign-service replay (the entity-level dispatcher in <c>*ServiceExtensions.g.cs</c>) must route
/// every awaitable return through <c>BroadcastValidator.EnsureSyncCompletion</c> — result-bearing
/// <c>Task&lt;T&gt;</c> / <c>ValueTask&lt;T&gt;</c> and bare <c>ValueTask</c> used to be discarded with
/// <c>_ = svc.M()</c>, losing both the incomplete-awaitable check and any exception the body stored
/// in the task.
/// </summary>
public class ReplayAwaitableGenerationTests
{
    private const string Source = """
        using System.Threading.Tasks;
        using SharedMeta.Core;

        [assembly: MetaSerializer(SerializerType.Generic)]

        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            public partial class AwState : ISharedState
            {
                [MessagePack.Key(0)] public int Value { get; set; }
            }

            [MetaService(StateType = typeof(AwState))]
            public interface IAwService : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] void SyncVoid();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] int SyncResult();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] Task AwaitTask();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] Task<int> AwaitTaskResult();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] ValueTask AwaitValueTask();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] ValueTask<int> AwaitValueTaskResult();
            }

            [MetaServiceImpl(typeof(IAwService), typeof(AwState))]
            public partial class AwService : IAwService
            {
                public void SyncVoid() { State.Value++; }
                public int SyncResult() => ++State.Value;
                public async Task AwaitTask() { State.Value++; await Task.CompletedTask; }
                public async Task<int> AwaitTaskResult() { await Task.CompletedTask; return ++State.Value; }
                public async ValueTask AwaitValueTask() { State.Value++; await Task.CompletedTask; }
                public async ValueTask<int> AwaitValueTaskResult() { await Task.CompletedTask; return ++State.Value; }
            }
        }
        """;

    [Fact]
    public void ForeignReplay_ValidatesEveryAwaitable_AndCompiles()
    {
        var compilation = CSharpCompilation.Create(
            "GenTest.Shared",
            new[] { CSharpSyntaxTree.ParseText(Source, new CSharpParseOptions(LanguageVersion.Latest)) },
            LoadReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SharedMetaGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Take(20)));

        var tree = driver.GetRunResult().GeneratedTrees
            .SingleOrDefault(t => t.FilePath.EndsWith("AwServiceServiceExtensions.g.cs", StringComparison.Ordinal));
        Assert.NotNull(tree);
        var text = tree!.ToString();

        foreach (var name in new[] { "AwaitTask", "AwaitTaskResult", "AwaitValueTask", "AwaitValueTaskResult" })
        {
            Assert.Contains($"BroadcastValidator.EnsureSyncCompletion(svc.{name}()", text);
            Assert.DoesNotContain($"_ = svc.{name}()", text);
        }

        Assert.Contains("svc.SyncVoid();", text);
        Assert.Contains("_ = svc.SyncResult();", text);
    }

    private static MetadataReference[] LoadReferences()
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
    }
}
