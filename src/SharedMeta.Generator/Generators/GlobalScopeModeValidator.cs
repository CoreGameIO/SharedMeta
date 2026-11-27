using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>SHMETA_OPT_GLOBAL</c>: an <c>Optimistic</c> / <c>CrossOptimistic</c> method on a service
    /// over an <c>[EntityScope(Global)]</c> state that declares a config.
    /// </summary>
    /// <remarks>
    /// A Global entity never pins a config version: the server runs every call under
    /// <c>IConfigVersionResolver.CurrentClientVersion</c>, while the client's local pass runs under
    /// its own resolved version. A config-reading body therefore desyncs whenever the two differ.
    /// <c>Optimistic</c> is the <c>[MetaMethod]</c> default, so the usual trigger is a missing
    /// <c>Mode</c>. Services without a declared config are not flagged — their bodies have no
    /// typed config accessor to read; <c>AllowOptimisticOnGlobal = true</c> silences a method whose
    /// body is known not to depend on config.
    /// </remarks>
    public static class GlobalScopeModeValidator
    {
        public static readonly DiagnosticDescriptor OptimisticOnGlobal = new DiagnosticDescriptor(
            id: "SHMETA_OPT_GLOBAL",
            title: "Optimistic method on a Global entity with config",
            messageFormat: "'{0}.{1}' runs {2} on '{3}', an [EntityScope(Global)] state, and the service declares a config. "
                + "The server executes Global calls under its current config version, so a client on another version desyncs. "
                + "Use Mode = Server / ServerPatch / ServerReplace, or set [MetaMethod(AllowOptimisticOnGlobal = true)] if the body does not read config.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Optimistic and CrossOptimistic run the body on the client under the client's config version; "
                + "Global entities run it on the server under the server's current version.");

        private const string MetaServiceAttribute = "SharedMeta.Core.MetaServiceAttribute";
        private const string MetaMethodAttribute = "SharedMeta.Core.MetaMethodAttribute";
        private const string ServiceConfigAttribute = "SharedMeta.Core.ServiceConfigAttribute";
        private const string EntityScopeAttribute = "SharedMeta.Core.EntityScopeAttribute";

        public static IEnumerable<Diagnostic> Validate(INamedTypeSymbol serviceInterface, Compilation compilation)
        {
            var service = serviceInterface.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MetaServiceAttribute);
            if (service == null) yield break;

            var stateType = NamedArgument(service, "StateType") as INamedTypeSymbol;
            if (stateType == null || !IsGlobal(stateType)) yield break;
            if (!DeclaresConfig(serviceInterface, service)) yield break;

            // Same surface every other generator assigns ids to: interface members plus contract
            // methods whose [MetaMethod] sits on the impl class.
            var surface = serviceInterface.GetMembers().OfType<IMethodSymbol>()
                .Concat(ImplDeclaredMethods.SymbolsForService(serviceInterface, compilation));

            foreach (var method in surface)
            {
                var metaMethod = method.GetAttributes()
                    .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MetaMethodAttribute);
                if (metaMethod == null) continue;

                var mode = MetaMethodFacts.EffectiveModeName(metaMethod);
                if (mode != "Optimistic" && mode != "CrossOptimistic") continue;
                if (NamedArgument(metaMethod, "AllowOptimisticOnGlobal") is true) continue;

                var location = metaMethod.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                    ?? method.Locations.FirstOrDefault()
                    ?? Location.None;
                yield return Diagnostic.Create(OptimisticOnGlobal, location,
                    serviceInterface.Name, method.Name, mode, stateType.Name);
            }
        }

        private static bool IsGlobal(INamedTypeSymbol stateType)
        {
            var scope = stateType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == EntityScopeAttribute);
            if (scope == null || scope.ConstructorArguments.Length == 0) return false;

            // Resolved through the enum type by member name, never by ordinal.
            var arg = scope.ConstructorArguments[0];
            if (arg.Value is not int value || arg.Type == null) return false;
            return arg.Type.GetMembers().OfType<IFieldSymbol>()
                .Any(f => f.Name == "Global" && f.HasConstantValue && f.ConstantValue is int v && v == value);
        }

        private static bool DeclaresConfig(INamedTypeSymbol serviceInterface, AttributeData service)
        {
            if (serviceInterface.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ServiceConfigAttribute))
                return true;
            // Legacy primary config (obsolete but functional).
            if (NamedArgument(service, "ConfigType") is ITypeSymbol) return true;
            return NamedArgument(service, "DefaultConfig") is true;
        }

        private static object? NamedArgument(AttributeData attribute, string name)
        {
            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == name && !named.Value.IsNull) return named.Value.Value;
            }
            return null;
        }
    }
}
