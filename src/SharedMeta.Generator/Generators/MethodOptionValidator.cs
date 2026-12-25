using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>Method options that contradict each other, one of which would silently not apply.</summary>
    /// <remarks>
    /// <c>SHMETA_NOTIFICATION_OPTION</c>: options of the client's method on a <c>Notification</c>,
    /// which no client can call. <c>SHMETA_MIGRATION_CONFLICT</c>: <c>[NoMigrate]</c> together with
    /// <c>[MinStateVersion]</c>.
    /// </remarks>
    public static class MethodOptionValidator
    {
        public static readonly DiagnosticDescriptor NotificationOption = new DiagnosticDescriptor(
            id: "SHMETA_NOTIFICATION_OPTION",
            title: "Client option on a Notification",
            messageFormat: "'{0}.{1}' has Mode = ExecutionMode.Notification and sets {2}. Clients cannot call a Notification, so the option would do nothing; remove it or change the mode.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MigrationConflict = new DiagnosticDescriptor(
            id: "SHMETA_MIGRATION_CONFLICT",
            title: "[NoMigrate] together with [MinStateVersion]",
            messageFormat: "'{0}.{1}' has both [NoMigrate] and [MinStateVersion]. The first forbids the migration that the second asks for; keep one.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static IEnumerable<Diagnostic> Validate(INamedTypeSymbol serviceInterface, Compilation compilation)
        {
            var surface = serviceInterface.GetMembers().OfType<IMethodSymbol>()
                .Concat(ImplDeclaredMethods.SymbolsForService(serviceInterface, compilation));

            foreach (var method in surface)
            {
                var noMigrate = Attribute(method, "SharedMeta.Core.NoMigrateAttribute");
                if (noMigrate != null && Attribute(method, "SharedMeta.Core.MinStateVersionAttribute") != null)
                    yield return Diagnostic.Create(MigrationConflict, LocationOf(noMigrate, method), serviceInterface.Name, method.Name);

                var metaMethod = Attribute(method, "SharedMeta.Core.MetaMethodAttribute");
                if (metaMethod == null || MetaMethodFacts.EffectiveModeName(metaMethod) != "Notification") continue;

                var options = new List<string>();
                if (MetaMethodFacts.NamedValue(metaMethod, "Sync") is int sync && sync != 0) options.Add("Sync");
                if (MetaMethodFacts.NamedValue(metaMethod, "SkipServerOnFalse") is true) options.Add("SkipServerOnFalse");
                if (options.Count > 0)
                    yield return Diagnostic.Create(NotificationOption, LocationOf(metaMethod, method),
                        serviceInterface.Name, method.Name, string.Join(" and ", options));
            }
        }

        private static AttributeData? Attribute(IMethodSymbol method, string name)
            => method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name);

        private static Location LocationOf(AttributeData attribute, IMethodSymbol method)
            => attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
               ?? method.Locations.FirstOrDefault()
               ?? Location.None;
    }
}
