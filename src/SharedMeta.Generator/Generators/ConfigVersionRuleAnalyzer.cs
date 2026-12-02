using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>[MetaConfigVersion]</c> rules are parsed at runtime, on the first config resolution —
    /// a malformed pattern or two rules sharing a Client pattern would otherwise surface only when
    /// a client connects. The same grammar is checked here at build time:
    /// <list type="bullet">
    ///   <item>SMCFG001 — a component the grammar does not allow (Client: N, N+, x, *; Config: N, x,
    ///     and in the patch also * and N+);</item>
    ///   <item>SMCFG002 — two rules with the same Client pattern (omitted components count as "any"),
    ///     which a matching client would resolve to an arbitrary one of.</item>
    /// </list>
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class ConfigVersionRuleAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "SharedMeta.Config";
        private const string AttributeName = "SharedMeta.Core.MetaConfigVersionAttribute";

        public static readonly DiagnosticDescriptor MalformedPattern = new(
            "SMCFG001",
            "Malformed [MetaConfigVersion] pattern",
            "{0}.{1} pattern '{2}': {3}",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor DuplicateClientPattern = new(
            "SMCFG002",
            "Two [MetaConfigVersion] rules with the same Client pattern",
            "{0}: Client pattern '{1}' is declared by more than one rule; a client matching it would get an arbitrary one",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
            => ImmutableArray.Create(MalformedPattern, DuplicateClientPattern);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSymbolAction(AnalyzeType, SymbolKind.NamedType);
        }

        private static void AnalyzeType(SymbolAnalysisContext context)
        {
            var type = (INamedTypeSymbol)context.Symbol;
            var rules = type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == AttributeName).ToList();
            if (rules.Count == 0) return;

            var seen = new Dictionary<string, AttributeData>();
            foreach (var rule in rules)
            {
                var location = rule.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                    ?? type.Locations.FirstOrDefault() ?? Location.None;
                var client = Argument(rule, 0, "Client");
                var config = Argument(rule, 1, "Config");

                var clientParts = Parse(client, isConfig: false, out var clientError);
                if (clientError != null)
                    context.ReportDiagnostic(Diagnostic.Create(MalformedPattern, location, type.Name, "Client", client, clientError));
                Parse(config, isConfig: true, out var configError);
                if (configError != null)
                    context.ReportDiagnostic(Diagnostic.Create(MalformedPattern, location, type.Name, "Config", config, configError));

                if (clientParts == null) continue;
                var normalized = string.Join(".", clientParts);
                if (seen.ContainsKey(normalized))
                    context.ReportDiagnostic(Diagnostic.Create(DuplicateClientPattern, location, type.Name, normalized));
                else
                    seen[normalized] = rule;
            }
        }

        private static string Argument(AttributeData attribute, int position, string name)
        {
            foreach (var named in attribute.NamedArguments)
                if (named.Key == name && named.Value.Value is string s) return s;
            return attribute.ConstructorArguments.Length > position && attribute.ConstructorArguments[position].Value is string c
                ? c : "";
        }

        // Normalized components ("x" for any) or null with an error. Mirrors the runtime grammar in
        // MetaConfigVersionPolicy — the generator cannot reference the runtime assembly.
        private static string[]? Parse(string pattern, bool isConfig, out string? error)
        {
            error = null;
            var parts = (pattern ?? "").Split('.');
            if (string.IsNullOrWhiteSpace(pattern) || parts.Length > 3)
            {
                error = "expected one to three dot-separated components";
                return null;
            }

            var result = new string[3];
            for (int i = 0; i < 3; i++)
            {
                if (i >= parts.Length)
                {
                    result[i] = isConfig ? "0" : "x";
                    continue;
                }
                var s = parts[i].Trim();
                bool number = IsNumber(s);
                bool range = s.Length > 1 && s[s.Length - 1] == '+' && IsNumber(s.Substring(0, s.Length - 1));
                bool valid = isConfig
                    ? number || s == "x" || (i == 2 && (s == "*" || range))
                    : number || range || s == "x" || s == "*";
                if (!valid)
                {
                    error = isConfig
                        ? $"component '{s}' is not valid there; use N or x (the patch may also be * or N+)"
                        : $"component '{s}' is not valid there; use N, N+, x or *";
                    return null;
                }
                result[i] = s == "*" && !isConfig ? "x"
                    : number ? TrimZeros(s)
                    : range ? TrimZeros(s.Substring(0, s.Length - 1)) + "+"
                    : s;
            }
            return result;
        }

        private static string TrimZeros(string digits)
        {
            var trimmed = digits.TrimStart('0');
            return trimmed.Length == 0 ? "0" : trimmed;
        }

        // Digits that also fit an int: the runtime parser rejects an overflowing component.
        private static bool IsNumber(string s)
            => s.Length > 0 && s.All(c => c >= '0' && c <= '9')
               && int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
    }
}
