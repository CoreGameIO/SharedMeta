using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>SHMETA_OFFLINE_REPLAY_SCOPE</c>: <c>[OfflineReplay]</c> on a state class whose
    /// <c>[EntityScope]</c> is <c>Shared</c> or <c>Global</c>.
    /// </summary>
    /// <remarks>
    /// Historical client timestamps are only safe on single-owner <c>EntityScope.Private</c>
    /// entities. On multi-player <c>Shared</c> or <c>Global</c> entities, concurrent writers
    /// advance authoritative time while one client is offline, making historical time replay
    /// unsound.
    /// </remarks>
    public static class OfflineReplayScopeValidator
    {
        public static readonly DiagnosticDescriptor InvalidScope = new DiagnosticDescriptor(
            id: "SHMETA_OFFLINE_REPLAY_SCOPE",
            title: "[OfflineReplay] is only allowed on EntityScope.Private states",
            messageFormat: "'{0}' declares [OfflineReplay] with [EntityScope(EntityScope.{1})]. [OfflineReplay] is only supported on EntityScope.Private states; remove [OfflineReplay] or change the entity scope to Private.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Historical offline timestamps are only valid on single-owner Private entities.");

        private const string OfflineReplayAttribute = "SharedMeta.Core.OfflineReplayAttribute";
        private const string EntityScopeAttribute = "SharedMeta.Core.EntityScopeAttribute";

        public static IEnumerable<Diagnostic> Validate(INamedTypeSymbol stateType)
        {
            var offlineAttr = stateType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == OfflineReplayAttribute);
            if (offlineAttr == null) yield break;

            var scopeAttr = stateType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == EntityScopeAttribute);
            if (scopeAttr == null || scopeAttr.ConstructorArguments.Length == 0) yield break;

            var arg = scopeAttr.ConstructorArguments[0];
            if (arg.Value is not int value || arg.Type == null) yield break;

            string? disallowedScope = null;
            foreach (var field in arg.Type.GetMembers().OfType<IFieldSymbol>())
            {
                if (!field.HasConstantValue || field.ConstantValue is not int v || v != value) continue;
                if (field.Name == "Shared" || field.Name == "Global")
                {
                    disallowedScope = field.Name;
                    break;
                }
            }
            if (disallowedScope == null) yield break;

            var location = offlineAttr.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                ?? stateType.Locations.FirstOrDefault()
                ?? Location.None;
            yield return Diagnostic.Create(InvalidScope, location, stateType.Name, disallowedScope);
        }

        /// <summary>
        /// Reads <c>[OfflineReplay(MaxWindowSeconds = N)]</c> from a state type symbol.
        /// Returns 0 when absent or &lt;= 0; returns 86400 when present without explicit value.
        /// </summary>
        internal static int ReadMaxWindowSeconds(INamedTypeSymbol stateType)
        {
            var attr = stateType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == OfflineReplayAttribute);
            if (attr == null) return 0;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "MaxWindowSeconds" && !named.Value.IsNull && named.Value.Value is int secs)
                    return secs > 0 ? secs : 0;
            }
            return 86_400;
        }
    }
}
