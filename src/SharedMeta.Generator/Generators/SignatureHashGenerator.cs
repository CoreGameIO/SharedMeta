using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Utility for generating method signature hashes.
    /// Used to validate that client and server have compatible method signatures.
    /// </summary>
    public static class SignatureHashGenerator
    {
        /// <summary>
        /// Compute a signature hash for a method.
        /// Format: {ServiceName}.{MethodAlias}({ParamType1},{ParamType2},...)->{ReturnType}
        /// </summary>
        public static ulong ComputeMethodHash(string serviceName, string methodAlias, IMethodSymbol method)
        {
            var signature = BuildSignatureString(serviceName, methodAlias, method);
            return ComputeFnv1aHash(signature);
        }

        /// <summary>
        /// Build canonical signature string for a method.
        /// </summary>
        public static string BuildSignatureString(string serviceName, string methodAlias, IMethodSymbol method)
        {
            var sb = new StringBuilder();
            sb.Append(serviceName);
            sb.Append('.');
            sb.Append(methodAlias);
            sb.Append('(');

            var paramTypes = method.Parameters.Select(p => GetCanonicalTypeName(p.Type));
            sb.Append(string.Join(",", paramTypes));

            sb.Append(")->");
            sb.Append(GetCanonicalTypeName(method.ReturnType));

            return sb.ToString();
        }

        /// <summary>
        /// Parameter + return shape as it travels on the wire, for <c>ArgHash</c>. A transformed
        /// parameter contributes its boxed type and its transformer: a different transformer, or
        /// adding / removing <c>[Transform]</c> / <c>[SkipTransform]</c>, changes the encoding even
        /// when the declared C# type stays the same, and both sides must then agree it is a new shape.
        /// </summary>
        public static string BuildArgShape(IMethodSymbol method, Compilation? compilation)
        {
            var transforms = Utilities.TransformerAnalysis.Analyze(method.Parameters, compilation);
            var parts = method.Parameters.Select((p, i) =>
                transforms[i].Transformed
                    ? $"{transforms[i].SimpleType}~{transforms[i].TransformerType}"
                    : GetCanonicalTypeName(p.Type));
            return string.Join(",", parts) + "->" + GetCanonicalTypeName(method.ReturnType);
        }

        /// <summary>
        /// Get canonical type name for hashing.
        /// Simplifies generic types and uses short names for common types.
        /// </summary>
        public static string GetCanonicalTypeName(ITypeSymbol type)
        {
            // Awaitable shells: Task and ValueTask carry the same wire shape, so both hash as Task —
            // switching between them is a source refactor, not a protocol change.
            if (Utilities.Awaitables.TryUnwrap(type, out var awaited, out _))
                return awaited == null ? "Task" : $"Task<{GetCanonicalTypeName(awaited)}>";

            if (type is INamedTypeSymbol namedType)
            {

                // A nullable reference annotation is not on the wire: hash the type without it, or
                // annotating a parameter reads as signature drift. Nullable<T> is a distinct wire
                // shape and keeps its marker.
                if (namedType.NullableAnnotation == NullableAnnotation.Annotated)
                {
                    var nonNullable = namedType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                    return namedType.IsReferenceType
                        ? GetCanonicalTypeName(nonNullable)
                        : GetCanonicalTypeName(nonNullable) + "?";
                }

                // Handle generic types
                if (namedType.IsGenericType && namedType.TypeArguments.Length > 0)
                {
                    var baseName = namedType.ConstructedFrom.ToDisplayString();
                    var genericIdx = baseName.IndexOf('<');
                    if (genericIdx > 0)
                        baseName = baseName.Substring(0, genericIdx);

                    var args = namedType.TypeArguments.Select(GetCanonicalTypeName);
                    return $"{baseName}<{string.Join(",", args)}>";
                }
            }

            // Handle array types
            if (type is IArrayTypeSymbol arraySymbol)
            {
                return GetCanonicalTypeName(arraySymbol.ElementType) + "[]";
            }

            // Use simplified names for common types
            var displayName = type.ToDisplayString();
            return SimplifyTypeName(displayName);
        }

        /// <summary>
        /// Simplify common type names for consistency.
        /// </summary>
        private static string SimplifyTypeName(string typeName)
        {
            return typeName switch
            {
                "System.String" => "string",
                "System.Int32" => "int",
                "System.Int64" => "long",
                "System.Int16" => "short",
                "System.Byte" => "byte",
                "System.Boolean" => "bool",
                "System.Single" => "float",
                "System.Double" => "double",
                "System.Decimal" => "decimal",
                "System.Char" => "char",
                "System.Void" => "void",
                "System.Object" => "object",
                _ => typeName
            };
        }

        /// <summary>
        /// Compute FNV-1a 64-bit hash.
        /// Fast, non-cryptographic hash with good distribution.
        /// </summary>
        public static ulong ComputeFnv1aHash(string input)
        {
            const ulong FnvPrime = 0x00000100000001B3;
            const ulong FnvOffsetBasis = 0xcbf29ce484222325;

            var hash = FnvOffsetBasis;
            foreach (var c in input)
            {
                hash ^= c;
                hash *= FnvPrime;
            }
            return hash;
        }

        /// <summary>
        /// First 8 bytes (little-endian) of SHA-256 over the UTF-8 string — the client signature
        /// hash, identical to <c>MetaClientSignature.ComputeHash</c> at runtime.
        /// </summary>
        public static ulong ComputeContentHash(string input)
        {
            byte[] digest;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                digest = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
            ulong hash = 0;
            for (int i = 7; i >= 0; i--) hash = (hash << 8) | digest[i];
            return hash;
        }

        /// <summary>
        /// Format hash as hex string for generated code.
        /// </summary>
        public static string FormatHashLiteral(ulong hash)
        {
            return $"0x{hash:X16}UL";
        }

        /// <summary>
        /// Build a valid C# identifier from a <c>(ServiceName, MethodAlias, Version)</c> tuple.
        /// Used as the const name in <c>GameMethodIds</c> emitted by
        /// <c>GameServiceDiscoveryGenerator</c> and consumed by client / dispatcher generators.
        /// Replaces any non-identifier characters with '_' so service / alias names that
        /// contain dots or other punctuation still produce valid C#.
        /// </summary>
        public static string MakeMethodIdConstName(string serviceName, string methodAlias, int version)
        {
            var sb = new System.Text.StringBuilder(serviceName.Length + methodAlias.Length + 8);
            foreach (var ch in serviceName) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            sb.Append('_');
            foreach (var ch in methodAlias) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            sb.Append("_v").Append(version);
            return sb.ToString();
        }
    }
}
