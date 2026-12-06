using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Utilities
{
    /// <summary>
    /// The synchronous caller emitted next to <c>XAsync</c> for a <c>Mode = Notification</c> method
    /// that returns no value: <c>void X(...)</c>. A call site written against it stops compiling when
    /// the method leaves Notification, where a discarded <c>XAsync</c> Task would silently become an
    /// unawaited request/response call.
    /// </summary>
    internal static class NotificationSync
    {
        private const string MetaMethodAttribute = "SharedMeta.Core.MetaMethodAttribute";

        public static bool IsNotification(IMethodSymbol method)
        {
            var attr = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MetaMethodAttribute);
            return MetaMethodFacts.ModeName(attr) == "Notification";
        }

        /// <summary>The declared name without its <c>Async</c> suffix.</summary>
        public static string Name(string sourceName)
            => sourceName.Length > 5 && sourceName.EndsWith("Async")
                ? sourceName.Substring(0, sourceName.Length - 5)
                : sourceName;

        /// <summary>
        /// The synchronous caller name for <paramref name="method"/>, or null when it gets none
        /// (not a Notification, or one returning a value, which is already a compile error).
        /// <paramref name="collides"/> is set when that name with the same parameter list is
        /// already taken on the generated surface, where every method appears as <c>XAsync</c>
        /// and every other Notification also as its synchronous name.
        /// </summary>
        public static string? For(IMethodSymbol method, IReadOnlyList<IMethodSymbol> surface, out bool collides)
        {
            collides = false;
            if (!IsNotification(method) || !ReturnsNothing(method.ReturnType)) return null;

            var name = Name(method.Name);
            var key = ParameterKey(method);
            foreach (var other in surface)
            {
                if (other.MethodKind != MethodKind.Ordinary || ParameterKey(other) != key) continue;
                if (AsyncName(other.Name) == name
                    || (!SymbolEqualityComparer.Default.Equals(other, method)
                        && IsNotification(other) && ReturnsNothing(other.ReturnType) && Name(other.Name) == name))
                {
                    collides = true;
                    break;
                }
            }
            return name;
        }

        public static string CollisionError(string interfaceFqn, string methodName, string syncName)
            => $"#error SharedMeta: '{interfaceFqn}.{methodName}' is a Notification whose synchronous caller '{syncName}' clashes with another generated caller of the same parameters. Rename the method (keep the wire name with [MetaMethod(Alias = \"{methodName}\")]).";

        private static string AsyncName(string sourceName)
            => sourceName.EndsWith("Async") ? sourceName : sourceName + "Async";

        private static bool ReturnsNothing(ITypeSymbol returnType)
        {
            if (returnType.SpecialType == SpecialType.System_Void) return true;
            return Awaitables.TryUnwrap(returnType, out var result, out _) && result == null;
        }

        private static string ParameterKey(IMethodSymbol method)
            => string.Join(",", method.Parameters.Select(p => p.RefKind + " " + p.Type.ToDisplayString()));
    }
}
