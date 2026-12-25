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

        /// <summary>Errors the generator reported itself (ReportDiagnostic), not compile errors.</summary>
        public List<Diagnostic> GeneratorErrors => GeneratorDiagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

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

    /// <summary>
    /// A shared project as games have it: no reference to the server packages, unlike
    /// <see cref="RunShared(string, string)"/>, where the generator sees a server project.
    /// </summary>
    public static Result RunClientOnly(string source) => Drive(CSharpCompilation.Create(
        "GenTest.Shared",
        new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
        s_references.Value.Where(r => !Path.GetFileName(r.Display ?? "").StartsWith("SharedMeta.Server", StringComparison.Ordinal)
                                      && !Path.GetFileName(r.Display ?? "").StartsWith("SharedMeta.Orleans", StringComparison.Ordinal)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));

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

    /// <summary>
    /// Compiles each shared source as its own assembly (referencing the ones before it when
    /// <paramref name="chain"/>, otherwise independent of each other), then
    /// runs <paramref name="consumerSource"/> as a final assembly referencing all of them (a server
    /// project: the harness references SharedMeta.Server.Core everywhere).
    /// </summary>
    public static Result RunMulti(string[] sharedSources, bool chain = false, string consumerSource = "namespace GenTest.Host { internal static class Anchor { } }",
        OutputKind consumerKind = OutputKind.DynamicallyLinkedLibrary)
    {
        var images = new List<MetadataReference>();
        for (int i = 0; i < sharedSources.Length; i++)
        {
            var shared = Drive(CSharpCompilation.Create(
                $"GenTest.Shared{i}",
                new[] { CSharpSyntaxTree.ParseText(sharedSources[i], new CSharpParseOptions(LanguageVersion.Latest)) },
                chain ? s_references.Value.Concat(images) : s_references.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));
            if (shared.Errors.Count > 0 || shared.GeneratorErrors.Count > 0)
                throw new InvalidOperationException($"Shared assembly {i} failed:" + Environment.NewLine
                    + shared.ErrorText + string.Join(Environment.NewLine, shared.GeneratorErrors));
            using var stream = new MemoryStream();
            var emit = shared.Output.Emit(stream);
            if (!emit.Success)
                throw new InvalidOperationException($"Shared assembly {i} failed to emit.");
            images.Add(MetadataReference.CreateFromImage(ImmutableArray.Create(stream.ToArray())));
        }

        return Drive(CSharpCompilation.Create(
            "GenTest.Consumer",
            new[] { CSharpSyntaxTree.ParseText(consumerSource, new CSharpParseOptions(LanguageVersion.Latest)) },
            s_references.Value.Concat(images),
            new CSharpCompilationOptions(consumerKind, nullableContextOptions: NullableContextOptions.Enable)));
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
