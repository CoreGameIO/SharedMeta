using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// SMPATCH002: patch-tracked code uses a [PatchFallback] member — a state object reaches code
    /// the tracker cannot follow, so the whole object goes into the patch. Reported only inside
    /// patch-tracked copies (the <c>_PatchTracked</c> service copies and generated helper copies),
    /// where <c>#line</c> maps the location back to the code the user wrote.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class PatchFallbackAnalyzer : DiagnosticAnalyzer
    {
        public static readonly DiagnosticDescriptor CoarseTracking = new(
            "SMPATCH002",
            "State object travels whole in the patch",
            "{0}: {1}. {2}.",
            "SharedMeta.Patch",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(CoarseTracking);

        public override void Initialize(AnalysisContext context)
        {
            // The copies are generated code: analyzed and reported deliberately.
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeConversion, OperationKind.Conversion);
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzePropertyReference, OperationKind.PropertyReference);
        }

        private static void AnalyzeConversion(OperationAnalysisContext ctx)
        {
            var conv = (IConversionOperation)ctx.Operation;
            var op = conv.OperatorMethod;
            if (op == null || !InTrackedCopy(ctx.ContainingSymbol)) return;
            var reason = FallbackReason(op);
            if (reason == null) return;
            if (AcceptedWhole(conv)) return;
            Report(ctx, conv.Syntax, reason, Hint(conv));
        }

        private static void AnalyzeInvocation(OperationAnalysisContext ctx)
        {
            var inv = (IInvocationOperation)ctx.Operation;
            if (!InTrackedCopy(ctx.ContainingSymbol)) return;
            var reason = FallbackReason(inv.TargetMethod);
            if (reason == null) return;
            Report(ctx, inv.Syntax, reason,
                $"Declare a tracked '{inv.TargetMethod.Name}' on the partial {inv.TargetMethod.ContainingType.Name}, or make it read-only");
        }

        private static void AnalyzePropertyReference(OperationAnalysisContext ctx)
        {
            var pr = (IPropertyReferenceOperation)ctx.Operation;
            if (!InTrackedCopy(ctx.ContainingSymbol)) return;
            var reason = FallbackReason(pr.Property);
            if (reason == null) return;
            Report(ctx, pr.Syntax, reason,
                $"Declare '{pr.Property.Name}' on the partial {pr.Property.ContainingType.Name}");
        }

        private static void Report(OperationAnalysisContext ctx, SyntaxNode syntax, string reason, string hint)
        {
            var where = syntax.ToString();
            if (where.Length > 80) where = where.Substring(0, 77) + "...";
            ctx.ReportDiagnostic(Diagnostic.Create(CoarseTracking, syntax.GetLocation(), where, reason, hint));
        }

        // The callee the raw object is handed to, for the hint.
        private static string Hint(IConversionOperation conv)
        {
            var parent = conv.Parent;
            if (parent is IArgumentOperation { Parent: IInvocationOperation inv })
            {
                var target = inv.TargetMethod;
                var type = target.ContainingType;
                bool partialHere = type.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax t
                    && t.Modifiers.Any(m => m.Text == "partial"));
                if (type.DeclaringSyntaxReferences.Length == 0)
                    return $"'{type.Name}.{target.Name}' is in another assembly: mark the parameter [PatchWhole] if whole is acceptable";
                if (!partialHere && target.IsStatic)
                    return $"Make '{type.Name}' partial for a tracked copy of '{target.Name}', or mark its parameter [PatchWhole]";
                return $"Add a '{target.Name}' overload taking the wrapper, or mark its parameter [PatchWhole]";
            }
            return "Keep the value wrapped (declare it with var), or accept it whole";
        }

        // [PatchWhole] on the receiving parameter or its method: the project chose whole.
        private static bool AcceptedWhole(IConversionOperation conv)
        {
            if (conv.Parent is not IArgumentOperation { Parameter: { } p } arg) return false;
            if (HasAttr(p, "SharedMeta.Core.PatchWholeAttribute")) return true;
            return p.ContainingSymbol is IMethodSymbol m && HasAttr(m, "SharedMeta.Core.PatchWholeAttribute");
        }

        private static bool InTrackedCopy(ISymbol? symbol)
        {
            for (var s = symbol; s != null; s = s.ContainingSymbol)
            {
                if (s is INamedTypeSymbol t && t.Name.EndsWith("_PatchTracked")) return true;
                if (s is IMethodSymbol m && m.GetAttributes().Any(a =>
                        a.AttributeClass?.ToDisplayString() == "System.CodeDom.Compiler.GeneratedCodeAttribute"
                        && a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Value as string == "SharedMeta.PatchCopy"))
                    return true;
            }
            return false;
        }

        private static string? FallbackReason(ISymbol symbol)
        {
            foreach (var a in symbol.GetAttributes())
                if (a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.PatchFallbackAttribute")
                    return a.ConstructorArguments.Length > 0 ? a.ConstructorArguments[0].Value as string ?? "coarse" : "coarse";
            return null;
        }

        private static bool HasAttr(ISymbol s, string name)
            => s.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);
    }
}
