using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Method ids are compile-time constants inside each service assembly, so two such assemblies
    /// loaded into one process must number their methods in disjoint ranges. Checked wherever a
    /// compilation sees more than one: a server, a client, or a shared assembly referencing another.
    /// </summary>
    internal static class MethodIdRangeValidator
    {
        internal const string MarkerAttribute = "SharedMeta.Core.MetaServiceAssemblyAttribute";
        internal const string RangeAttribute = "SharedMeta.Core.MetaMethodIdRangeAttribute";

        public static readonly DiagnosticDescriptor Overlap = new DiagnosticDescriptor(
            id: "SHMETA_ID_RANGE",
            title: "Service assemblies share method ids",
            messageFormat: "Method ids of '{0}' ({1}) and '{2}' ({3}) overlap. Give each service assembly its own range with [assembly: SharedMeta.Core.MetaMethodIdRange(start)].",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Each assembly with [MetaService] interfaces compiles its method ids as constants; in one process they must not collide. Ranges may change between releases — the handshake matches methods by name.");

        public static readonly DiagnosticDescriptor Overflow = new DiagnosticDescriptor(
            id: "SHMETA_ID_OVERFLOW",
            title: "Method id range exceeds the id space",
            messageFormat: "'{0}' numbers {1} methods from {2}; the last id must stay below 65535 (0xFFFF is reserved). Lower [assembly: MetaMethodIdRange].",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor SharedNamespace = new DiagnosticDescriptor(
            id: "SHMETA_SERVICE_NS",
            title: "Service assemblies share a namespace",
            messageFormat: "'{0}' and '{1}' both declare [MetaService] interfaces in namespace '{2}'. Each service assembly generates GameMethodIds, GameServiceDiscoveryBase and client aggregates per interface namespace, so the two would clash; move one assembly's interfaces to its own namespace.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        internal readonly struct Range
        {
            public readonly string Assembly;
            public readonly int First;
            public readonly int Count;
            public readonly string DiscoveryNamespace;
            public readonly IReadOnlyList<string> ServiceNamespaces;

            public Range(string assembly, int first, int count, string discoveryNamespace, IReadOnlyList<string> serviceNamespaces)
            {
                Assembly = assembly; First = first; Count = count; DiscoveryNamespace = discoveryNamespace;
                ServiceNamespaces = serviceNamespaces;
            }

            public override string ToString() => Count == 0 ? $"no methods" : $"{First}..{First + Count - 1}";
        }

        /// <summary><c>[assembly: MetaMethodIdRange(start)]</c> of the compilation, 0 without it.</summary>
        public static ushort OwnStart(Compilation compilation)
        {
            foreach (var attr in compilation.Assembly.GetAttributes())
                if (attr.AttributeClass?.ToDisplayString() == RangeAttribute
                    && attr.ConstructorArguments.Length == 1
                    && attr.ConstructorArguments[0].Value is ushort start)
                    return start;
            return 0;
        }

        /// <summary>Ranges of every referenced service assembly, from the marker the generator wrote on each.</summary>
        public static List<Range> Referenced(Compilation compilation)
        {
            var result = new List<Range>();
            foreach (var reference in compilation.References)
            {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly) continue;
                foreach (var attr in assembly.GetAttributes())
                {
                    if (attr.AttributeClass?.ToDisplayString() != MarkerAttribute) continue;
                    if (attr.ConstructorArguments.Length != 4) continue;
                    if (attr.ConstructorArguments[0].Value is ushort first
                        && attr.ConstructorArguments[1].Value is ushort count
                        && attr.ConstructorArguments[2].Value is string ns)
                    {
                        var arg = attr.ConstructorArguments[3];
                        var serviceNamespaces = arg.Kind == TypedConstantKind.Array
                            ? arg.Values.Select(v => v.Value as string).Where(v => v != null).Select(v => v!).ToList()
                            : new List<string>();
                        result.Add(new Range(assembly.Name, first, count, ns, serviceNamespaces));
                    }
                }
            }
            return result;
        }

        public static IEnumerable<Diagnostic> Check(IReadOnlyList<Range> ranges)
        {
            var ordered = ranges.Where(r => r.Count > 0).OrderBy(r => r.First).ThenBy(r => r.Assembly, System.StringComparer.Ordinal).ToList();
            foreach (var r in ordered)
                if (r.First + r.Count - 1 >= 0xFFFF)
                    yield return Diagnostic.Create(Overflow, Location.None, r.Assembly, r.Count, r.First);
            // Sorted by start, so a range overlaps an earlier one iff it starts before the furthest end so far.
            for (int i = 1, widest = 0; i < ordered.Count; i++)
            {
                var prev = ordered[widest];
                var cur = ordered[i];
                if (cur.First < prev.First + prev.Count)
                    yield return Diagnostic.Create(Overlap, Location.None, prev.Assembly, prev.ToString(), cur.Assembly, cur.ToString());
                if (cur.First + cur.Count > prev.First + prev.Count) widest = i;
            }

            var owner = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (var r in ranges.OrderBy(r => r.Assembly, System.StringComparer.Ordinal))
                foreach (var ns in r.ServiceNamespaces.Distinct())
                {
                    if (owner.TryGetValue(ns, out var other))
                    {
                        if (other != r.Assembly)
                            yield return Diagnostic.Create(SharedNamespace, Location.None, other, r.Assembly, ns);
                    }
                    else owner[ns] = r.Assembly;
                }
        }
    }
}
