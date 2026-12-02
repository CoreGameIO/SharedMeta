using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Utilities
{
    /// <summary>
    /// Finds the [MetaServiceImpl] / [StatelessMetaServiceImpl] class of a service interface by symbol. An implementation may
    /// have any name and live in any namespace; generated code must name the class the user wrote,
    /// not one derived from the interface name.
    /// </summary>
    internal static class ImplLocator
    {
        private const string ImplAttribute = "SharedMeta.Core.MetaServiceImplAttribute";
        private const string StatelessImplAttribute = "SharedMeta.Core.StatelessMetaServiceImplAttribute";

        private static readonly ConditionalWeakTable<Compilation, Dictionary<INamedTypeSymbol, INamedTypeSymbol>> _maps = new();

        /// <summary>
        /// The impl of <paramref name="iface"/> declared in this compilation or in a referenced
        /// assembly that references SharedMeta.Core; null when there is none.
        /// </summary>
        public static INamedTypeSymbol? Find(INamedTypeSymbol iface, Compilation? compilation)
        {
            if (compilation == null) return null;
            var map = _maps.GetValue(compilation, Build);
            return map.TryGetValue(iface.OriginalDefinition, out var impl) ? impl : null;
        }

        /// <summary>
        /// `global::`-qualified impl name for generated code. Without a located impl it falls back
        /// to `{interface namespace}.{interface name without I}`, the only shape that existed before.
        /// </summary>
        public static string FullName(INamedTypeSymbol iface, Compilation? compilation)
        {
            var impl = Find(iface, compilation);
            if (impl != null) return impl.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var ns = iface.ContainingNamespace.IsGlobalNamespace ? "" : iface.ContainingNamespace.ToDisplayString() + ".";
            return "global::" + ns + ConventionName(iface.Name);
        }

        /// <summary>Impl attribute data (DeepDesync etc.) of the located impl, or null.</summary>
        public static AttributeData? ImplAttributeData(INamedTypeSymbol iface, Compilation? compilation)
            => Find(iface, compilation)?.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ImplAttribute);

        internal static string ConventionName(string interfaceName)
            => interfaceName.Length > 1 && interfaceName[0] == 'I' && char.IsUpper(interfaceName[1])
                ? interfaceName.Substring(1)
                : interfaceName;

        private static Dictionary<INamedTypeSymbol, INamedTypeSymbol> Build(Compilation compilation)
        {
            var map = new Dictionary<INamedTypeSymbol, INamedTypeSymbol>(SymbolEqualityComparer.Default);

            // Source first: an impl declared in the project being compiled wins over a referenced one.
            Collect(compilation.Assembly.GlobalNamespace, map);
            foreach (var reference in compilation.References)
            {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly) continue;
                if (!ReferencesSharedMetaCore(assembly)) continue;
                Collect(assembly.GlobalNamespace, map);
            }
            return map;
        }

        private static bool ReferencesSharedMetaCore(IAssemblySymbol assembly)
            => assembly.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == "SharedMeta.Core"));

        private static void Collect(INamespaceSymbol ns, Dictionary<INamedTypeSymbol, INamedTypeSymbol> map)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                if (type.TypeKind != TypeKind.Class) continue;
                foreach (var attr in type.GetAttributes())
                {
                    var name = attr.AttributeClass?.ToDisplayString();
                    if (name != ImplAttribute && name != StatelessImplAttribute) continue;
                    if (attr.ConstructorArguments.Length > 0
                        && attr.ConstructorArguments[0].Value is INamedTypeSymbol iface
                        && !map.ContainsKey(iface.OriginalDefinition))
                        map[iface.OriginalDefinition] = type;
                }
            }
            foreach (var child in ns.GetNamespaceMembers())
                Collect(child, map);
        }
    }
}
