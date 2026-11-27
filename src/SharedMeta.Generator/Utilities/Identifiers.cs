using Microsoft.CodeAnalysis.CSharp;

namespace SharedMeta.Generator.Utilities
{
    /// <summary>Identifiers taken from symbols, made safe to print back into source.</summary>
    public static class Identifiers
    {
        /// <summary>
        /// A symbol's name is the bare identifier: a parameter declared <c>@event</c> reports
        /// <c>event</c>. Printed as-is it is a keyword and the generated file does not parse.
        /// </summary>
        public static string Escape(string name)
            => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.AwaitKeyword
                ? "@" + name
                : name;
    }
}
