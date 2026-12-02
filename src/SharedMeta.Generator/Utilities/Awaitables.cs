using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Utilities
{
    /// <summary>
    /// Recognises the awaitable shells a meta method may return — <c>Task</c>, <c>Task&lt;T&gt;</c>,
    /// <c>ValueTask</c>, <c>ValueTask&lt;T&gt;</c> — by symbol, so spelling (<c>Task&lt;int&gt;</c> vs
    /// <c>System.Threading.Tasks.Task&lt;int&gt;</c>) and the Task/ValueTask choice never change how a
    /// method is generated. The wire shape of all four is the unwrapped result.
    /// </summary>
    public static class Awaitables
    {
        /// <summary>
        /// True for the four awaitable shells. <paramref name="result"/> is the awaited value type,
        /// or null for the non-generic forms; <paramref name="isValueTask"/> tells the caller whether
        /// <c>.AsTask()</c> is needed to hand the value on as a <c>Task</c>.
        /// </summary>
        public static bool TryUnwrap(ITypeSymbol type, out ITypeSymbol? result, out bool isValueTask)
        {
            result = null;
            isValueTask = false;
            if (type is not INamedTypeSymbol named) return false;
            if (named.Name != "Task" && named.Name != "ValueTask") return false;
            if (named.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks") return false;
            if (named.TypeArguments.Length > 1) return false;

            isValueTask = named.Name == "ValueTask";
            result = named.TypeArguments.Length == 1 ? named.TypeArguments[0] : null;
            return true;
        }

        /// <summary>The awaited value type for an awaitable, the type itself otherwise.</summary>
        public static ITypeSymbol Unwrap(ITypeSymbol type)
            => TryUnwrap(type, out var result, out _) && result != null ? result : type;

        /// <summary><c>Task</c> / <c>Task&lt;T&gt;</c> spelled for generated code.</summary>
        public static string TaskOf(string? resultType)
            => resultType == null ? "System.Threading.Tasks.Task" : $"System.Threading.Tasks.Task<{resultType}>";
    }
}
