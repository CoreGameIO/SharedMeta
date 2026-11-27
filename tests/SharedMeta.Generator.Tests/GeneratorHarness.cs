using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Drives <see cref="SharedMetaGenerator"/> the way a real build does: a shared assembly compiled
/// from source, and optionally a server assembly that references the shared one as metadata.
/// </summary>
internal static class GeneratorHarness
{
    public const string GenericHeader = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using SharedMeta.Core;
        [assembly: MetaSerializer(SerializerType.Generic)]

        """;

    private static readonly Lazy<MetadataReference[]> s_references = new(LoadReferences);

    internal sealed record Result(
        GeneratorDriverRunResult Run,
        Compilation Output,
        ImmutableArray<Diagnostic> GeneratorDiagnostics)
    {
        public List<Diagnostic> Errors => Output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

        public string ErrorText => string.Join(Environment.NewLine, Errors.Take(20));

        public bool HasFile(string suffix)
            => Run.GeneratedTrees.Any(t => t.FilePath.EndsWith(suffix, StringComparison.Ordinal));

        public string File(string suffix)
        {
            var tree = Run.GeneratedTrees.SingleOrDefault(t => t.FilePath.EndsWith(suffix, StringComparison.Ordinal));
            if (tree == null)
                throw new InvalidOperationException($"No generated file ending with '{suffix}'. Files: "
                    + string.Join(", ", Run.GeneratedTrees.Select(t => Path.GetFileName(t.FilePath))));
            return tree.ToString();
        }
    }

    public static Result RunShared(string source, string assemblyName = "GenTest.Shared")
        => RunShared(new[] { source }, assemblyName);

    /// <summary>One syntax tree per source — what partial declarations across files look like.</summary>
    public static Result RunShared(string[] sources, string assemblyName = "GenTest.Shared")
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest), path: $"File{i}.cs")),
            s_references.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        return Drive(compilation);
    }

    /// <summary>Compiles <paramref name="sharedSource"/>, then a server project that references it.</summary>
    public static Result RunServer(string sharedSource) => RunServer(new[] { sharedSource });

    /// <summary>Compiles the shared sources, then a server project that references them.</summary>
    public static Result RunServer(string[] sharedSources)
    {
        var shared = RunShared(sharedSources);
        if (shared.Errors.Count > 0)
            throw new InvalidOperationException("Shared assembly failed to compile:" + Environment.NewLine + shared.ErrorText);

        using var stream = new MemoryStream();
        var emit = shared.Output.Emit(stream);
        if (!emit.Success)
            throw new InvalidOperationException("Shared assembly failed to emit:" + Environment.NewLine
                + string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20)));
        var image = MetadataReference.CreateFromImage(ImmutableArray.Create(stream.ToArray()));

        var server = CSharpCompilation.Create(
            "GenTest.Server",
            new[] { CSharpSyntaxTree.ParseText("namespace GenTest.Host { internal static class Anchor { } }") },
            s_references.Value.Append(image),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        return Drive(server);
    }

    private static Result Drive(Compilation compilation)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SharedMetaGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return new Result(driver.GetRunResult(), output, diagnostics);
    }

    // Everything this test process can load: the runtime, ASP.NET, and the SharedMeta assemblies
    // copied next to the test.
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
