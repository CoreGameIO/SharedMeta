using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>SHMETA_IDEMPOTENT_MODE</c>: <c>[MetaMethod(Idempotent = true)]</c> on a method that does not
    /// run in <c>Optimistic</c> mode.
    /// </summary>
    /// <remarks>
    /// A repeat is answered "already applied" with no result. An Optimistic caller already holds its
    /// local result; a Server-mode caller awaits one and would read the default as a failure, and a
    /// CrossOptimistic call writes target entities the mark does not cover. A service-level
    /// <c>Idempotent</c> simply skips those modes, so only an explicit method value is an error.
    /// </remarks>
    public static class IdempotentModeValidator
    {
        public static readonly DiagnosticDescriptor NotOptimistic = new DiagnosticDescriptor(
            id: "SHMETA_IDEMPOTENT_MODE",
            title: "Idempotent on a non-Optimistic method",
            messageFormat: "'{0}.{1}' sets Idempotent = true but runs {2}. Idempotent is only supported on Mode = ExecutionMode.Optimistic; remove it or change the mode.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "A repeated idempotent call is answered without a result, which only an Optimistic caller does not need.");

        private const string MetaMethodAttribute = "SharedMeta.Core.MetaMethodAttribute";

        public static IEnumerable<Diagnostic> Validate(INamedTypeSymbol serviceInterface, Compilation compilation)
        {
            var surface = serviceInterface.GetMembers().OfType<IMethodSymbol>()
                .Concat(ImplDeclaredMethods.SymbolsForService(serviceInterface, compilation));

            foreach (var method in surface)
            {
                var metaMethod = method.GetAttributes()
                    .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MetaMethodAttribute);
                if (metaMethod == null || MetaMethodFacts.NamedValue(metaMethod, "Idempotent") is not true) continue;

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
