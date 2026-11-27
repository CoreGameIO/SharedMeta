using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>SHMETA_DSC_MODE</c>: <c>[MetaMethod(DeepStateCheck = …)]</c> on a method that does not run
    /// in <c>Optimistic</c> mode.
    /// </summary>
    /// <remarks>
    /// The check compares the client's pre-/post-call state snapshot with the server's, so both sides
    /// must execute the body on the same input. Only the client's Optimistic path takes the snapshot;
    /// on any other mode the attribute is silently ignored, and a CrossOptimistic call would need a
    /// consistent snapshot across several entities, which the framework does not take.
    /// </remarks>
    public static class DeepStateCheckModeValidator
    {
        public static readonly DiagnosticDescriptor NotOptimistic = new DiagnosticDescriptor(
            id: "SHMETA_DSC_MODE",
            title: "DeepStateCheck on a non-Optimistic method",
            messageFormat: "'{0}.{1}' sets DeepStateCheck but runs {2}. DeepStateCheck is only supported on Mode = ExecutionMode.Optimistic; remove it or change the mode.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "The deep state comparison is taken only on the client's Optimistic path; on other modes the setting has no effect.");

        private const string MetaMethodAttribute = "SharedMeta.Core.MetaMethodAttribute";

        public static IEnumerable<Diagnostic> Validate(INamedTypeSymbol serviceInterface, Compilation compilation)
        {
            var surface = serviceInterface.GetMembers().OfType<IMethodSymbol>()
                .Concat(ImplDeclaredMethods.SymbolsForService(serviceInterface, compilation));

            foreach (var method in surface)
            {
                var metaMethod = method.GetAttributes()
                    .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MetaMethodAttribute);
                if (metaMethod == null) continue;

                var deepStateCheck = metaMethod.NamedArguments
                    .FirstOrDefault(a => a.Key == "DeepStateCheck").Value;
                if (deepStateCheck.IsNull || deepStateCheck.Value is not byte and not int) continue;
                if (System.Convert.ToInt32(deepStateCheck.Value) == 0) continue;

                var mode = MetaMethodFacts.EffectiveModeName(metaMethod);
                if (mode == "Optimistic") continue;

                var location = metaMethod.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                    ?? method.Locations.FirstOrDefault()
                    ?? Location.None;
                yield return Diagnostic.Create(NotOptimistic, location, serviceInterface.Name, method.Name, mode);
            }
        }
    }
}
