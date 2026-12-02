using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Wrapper overloads of static helpers in <c>partial</c> classes, so a patch-tracked service can
    /// hand a helper its state wrappers and keep the patch exact:
    /// <list type="bullet">
    ///   <item>a helper that only reads the state it is given gets a pass-through overload — the raw
    ///     objects go in, nothing is marked;</item>
    ///   <item>any other helper gets a tracked copy: its body with the state types retyped to the
    ///     wrappers (<see cref="PatchRetyper"/>), so its writes are recorded.</item>
    /// </list>
    /// Overload resolution picks the wrapper overload in tracked code and the original everywhere else.
    /// A helper in a class that is not partial cannot get an overload; tracked code then converts the
    /// wrapper to the raw object, which puts the object whole into the patch (SMPATCH002).
    /// <para>
    /// Only for states that are patch-tracked at all: a tracked copy is code the user did not write,
    /// and it is not emitted where nothing calls it.
    /// </para>
    /// </summary>
    internal static class PatchHelperCopyGenerator
    {
        private sealed class HelperFile
        {
            public string Hint = "";
            public string Header = "";
            public string Footer = "";
            public readonly List<string> Members = new();

            public string Render(List<(int Start, int End, int Index)>? spans = null)
            {
                var sb = new StringBuilder(Header);
                for (int i = 0; i < Members.Count; i++)
                {
                    sb.AppendLine();
                    int start = sb.Length;
                    sb.Append(Members[i]);
                    spans?.Add((start, sb.Length, i));
                }
                sb.Append(Footer);
                return sb.ToString();
            }
        }

        public static IEnumerable<(string Hint, string Source)> Generate(Compilation compilation, IReadOnlyList<PatchGenerationInfo> states)
        {
            var maps = new List<PatchTypeMap>();
            var trackedStates = new List<PatchGenerationInfo>();
            foreach (var state in states)
            {
                var symbol = compilation.GetTypeByMetadataName(state.RootType.TypeFullName);
                if (symbol == null || !PatchTrackingPolicy.StateNeedsPatchCopy(symbol)) continue;
                maps.Add(new PatchTypeMap(state));
                trackedStates.Add(state);
            }
            if (maps.Count == 0) return System.Array.Empty<(string, string)>();

            var readOnly = new PatchReadOnlyAnalysis(compilation);
            var files = new List<HelperFile>();

            foreach (var tree in compilation.SyntaxTrees)
            {
                if (tree.FilePath.EndsWith(".g.cs")) continue;
                var root = tree.GetRoot();
                SemanticModel? model = null;
                foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (!cls.Modifiers.Any(SyntaxKind.PartialKeyword)) continue;
                    if (cls.Parent is not BaseNamespaceDeclarationSyntax and not CompilationUnitSyntax) continue; // top-level only
                    var helperMethods = cls.Members.OfType<MethodDeclarationSyntax>()
                        .Where(m => m.Modifiers.Any(SyntaxKind.StaticKeyword) && (m.Body != null || m.ExpressionBody != null))
                        .ToList();
                    if (helperMethods.Count == 0) continue;

                    model ??= compilation.GetSemanticModel(tree);
                    if (model.GetDeclaredSymbol(cls) is not INamedTypeSymbol clsSymbol) continue;
                    if (clsSymbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaServiceImplAttribute"))
                        continue;

                    var file = new HelperFile();
                    foreach (var map in maps)
                    {
                        foreach (var method in helperMethods)
                        {
                            if (model.GetDeclaredSymbol(method) is not IMethodSymbol ms) continue;
                            var wrappedParams = ms.Parameters.Where(p => p.RefKind == RefKind.None && map.IsWrapped(p.Type)).ToList();
                            if (wrappedParams.Count == 0) continue;
                            // The wrapper overload must not collide with an existing one.
                            if (HasWrapperOverload(clsSymbol, ms, map)) continue;
                            // A helper that only reads its state needs no overload: tracked callers
                            // hand it the raw objects (PatchRetyper.VisitArgument).
                            if (wrappedParams.All(p => readOnly.IsReadOnly(ms, p.Ordinal))) continue;
                            file.Members.Add(TrackedCopy(method, model, map, readOnly));
                        }
                    }
                    if (file.Members.Count == 0) continue;

                    var header = new StringBuilder();
                    header.AppendLine("// <auto-generated/>");
                    header.AppendLine("#nullable enable");
                    header.AppendLine("#pragma warning disable CS1591");
                    foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => u.ToString()).Distinct())
                        header.AppendLine(u);
                    var ns = clsSymbol.ContainingNamespace.IsGlobalNamespace ? null : clsSymbol.ContainingNamespace.ToDisplayString();
                    if (ns != null) { header.AppendLine($"namespace {ns}"); header.AppendLine("{"); }
                    var staticMod = cls.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static " : "";
                    var typeParams = cls.TypeParameterList?.ToString() ?? "";
                    header.AppendLine($"    {staticMod}partial class {cls.Identifier.Text}{typeParams}");
                    header.AppendLine("    {");
                    file.Header = header.ToString();
                    file.Footer = "    }\n" + (ns != null ? "}\n" : "");
                    file.Hint = $"{clsSymbol.ToDisplayString().Replace('<', '_').Replace('>', '_')}.PatchHelpers.g.cs";
                    files.Add(file);
                }
            }

            DropCopiesThatDoNotCompile(compilation, trackedStates, files);
            return files.Where(f => f.Members.Count > 0).Select(f => (f.Hint, f.Render())).ToList();
        }

        /// <summary>
        /// A tracked copy is code the user did not write: one that does not compile (a raw object and
        /// a wrapper mixed in <c>?:</c>, an API the wrapper lacks) must not break their build. The
        /// copies are compiled together with the wrappers; a copy with an error is dropped, and its
        /// callers fall back to converting the wrapper (SMPATCH002).
        /// </summary>
        private static void DropCopiesThatDoNotCompile(Compilation compilation, List<PatchGenerationInfo> states, List<HelperFile> files)
        {
            if (files.Count == 0) return;
            var options = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
            var support = new List<SyntaxTree>();
            var adapters = new HashSet<string>();
            foreach (var state in states)
            {
                var src = StatePatchGenerator.Generate(state);
                if (src != null) support.Add(CSharpSyntaxTree.ParseText(src, options));
                foreach (var a in state.Adapters)
                    if (adapters.Add(a.FullName))
                        support.Add(CSharpSyntaxTree.ParseText(StatePatchGenerator.GenerateAdapterCompletion(a), options));
            }

            for (int round = 0; round < 4; round++)
            {
                var candidates = new List<(SyntaxTree Tree, HelperFile File, List<(int Start, int End, int Index)> Spans)>();
                foreach (var f in files.Where(f => f.Members.Count > 0))
                {
                    var spans = new List<(int Start, int End, int Index)>();
                    candidates.Add((CSharpSyntaxTree.ParseText(f.Render(spans), options), f, spans));
                }
                if (candidates.Count == 0) return;
                var trial = compilation.AddSyntaxTrees(support.Concat(candidates.Select(c => c.Tree)));

                bool dropped = false;
                foreach (var (tree, file, spans) in candidates)
                {
                    var bad = new HashSet<int>();
                    foreach (var d in trial.GetSemanticModel(tree).GetDiagnostics())
                    {
                        if (d.Severity != DiagnosticSeverity.Error) continue;
                        var pos = d.Location.SourceSpan.Start;
                        foreach (var (start, end, index) in spans)
                            if (pos >= start && pos < end) bad.Add(index);
                    }
                    if (bad.Count == 0) continue;
                    var keep = file.Members.Where((_, i) => !bad.Contains(i)).ToList();
                    file.Members.Clear();
                    file.Members.AddRange(keep);
                    dropped = true;
                }
                if (!dropped) return;
            }
        }

        private static bool HasWrapperOverload(INamedTypeSymbol cls, IMethodSymbol ms, PatchTypeMap map)
        {
            foreach (var other in cls.GetMembers(ms.Name).OfType<IMethodSymbol>())
            {
                if (SymbolEqualityComparer.Default.Equals(other, ms) || other.Parameters.Length != ms.Parameters.Length) continue;
                bool same = true;
                for (int i = 0; i < ms.Parameters.Length && same; i++)
                {
                    var expected = map.WrapperFor(ms.Parameters[i].Type) ?? ms.Parameters[i].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    same = other.Parameters[i].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == expected.TrimEnd('?');
                }
                if (same) return true;
            }
            return false;
        }

        // A helper that only reads its state arguments: the raw objects pass through, nothing is marked.
        private static string PassThrough(IMethodSymbol ms, PatchTypeMap map)
        {
            var parameters = new List<string>();
            var args = new List<string>();
            foreach (var p in ms.Parameters)
            {
                var wrapper = p.RefKind == RefKind.None ? map.WrapperFor(p.Type) : null;
                var type = wrapper ?? p.Type.ToDisplayString(StatePatchGenerator.FqNullable);
                var mod = p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => p.IsParams ? "params " : "" };
                var thisMod = ms.IsExtensionMethod && p.Ordinal == 0 ? "this " : "";
                var def = p.HasExplicitDefaultValue ? " = " + DefaultText(p) : "";
                parameters.Add($"{thisMod}{mod}{type} @{p.Name}{def}");
                var argMod = p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
                args.Add(argMod + (wrapper == null ? "@" + p.Name : wrapper.EndsWith("?") ? $"@{p.Name}?.Raw" : $"@{p.Name}.Raw"));
            }
            var ret = ms.ReturnsVoid ? "void" : ms.ReturnType.ToDisplayString(StatePatchGenerator.FqNullable);
            var access = SyntaxFacts.GetText(ms.DeclaredAccessibility == Accessibility.NotApplicable ? Accessibility.Private : ms.DeclaredAccessibility);
            var call = $"{ms.Name}({string.Join(", ", args)})";
            return $"        /// <summary>Reads its state arguments only: they pass through raw, unmarked.</summary>\n"
                 + $"        {access} static {ret} {ms.Name}({string.Join(", ", parameters)}) => {call};\n";
        }

        private static string TrackedCopy(MethodDeclarationSyntax method, SemanticModel model, PatchTypeMap map, PatchReadOnlyAnalysis readOnly)
        {
            var rewriter = new PatchRetyper(model, map, retypeSignature: true, readOnly, retypeThisParameter: true, onlyWrittenParameters: true);
            var emitted = (MethodDeclarationSyntax)rewriter.Visit(method);
            emitted = emitted.WithAttributeLists(SyntaxFactory.List<AttributeListSyntax>()).WithoutLeadingTrivia();
            var firstToken = method.Modifiers.Count > 0 ? method.Modifiers[0] : method.ReturnType.GetFirstToken();
            var line = firstToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var path = method.SyntaxTree.FilePath.Replace("\\", "\\\\");
            var sb = new StringBuilder();
            sb.AppendLine("        [global::System.CodeDom.Compiler.GeneratedCode(\"SharedMeta.PatchCopy\", \"1\")]");
            sb.AppendLine($"#line {line} \"{path}\"");
            sb.AppendLine("        " + emitted.ToFullString().Trim());
            sb.AppendLine("#line default");
            return sb.ToString();
        }

        private static string DefaultText(IParameterSymbol p)
        {
            var syntax = p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as ParameterSyntax;
            return syntax?.Default?.Value.ToString() ?? "default";
        }
    }
}
