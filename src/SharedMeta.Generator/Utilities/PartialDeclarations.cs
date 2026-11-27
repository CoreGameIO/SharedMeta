using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharedMeta.Generator.Utilities
{
    /// <summary>
    /// Members of a type across all its <c>partial</c> declarations.
    /// </summary>
    /// <remarks>
    /// A pipeline triggers on the one declaration that carries the attribute, so walking only
    /// that node's members misses whatever the author put in another part. Discovery reads the
    /// symbol and sees every member, so the two views disagreed: a method declared in the second
    /// part of a <c>[MetaService]</c> interface got a method id but no dispatcher case and no
    /// client method.
    /// </remarks>
    public static class PartialDeclarations
    {
        /// <summary>Method declarations from every part, in declaration-reference order.</summary>
        public static List<MethodDeclarationSyntax> Methods(TypeDeclarationSyntax node, INamedTypeSymbol? symbol)
            => Parts(node, symbol).SelectMany(p => p.Members.OfType<MethodDeclarationSyntax>()).ToList();

        /// <summary>Every declaration of the type; just <paramref name="node"/> when there is no symbol.</summary>
        public static List<TypeDeclarationSyntax> Parts(TypeDeclarationSyntax node, INamedTypeSymbol? symbol)
        {
            if (symbol == null || symbol.DeclaringSyntaxReferences.Length <= 1)
                return new List<TypeDeclarationSyntax> { node };

            return symbol.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .ToList();
        }
    }
}
