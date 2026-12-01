using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Rewrites a copied method so that state objects stay wrapped through it: the declared types
    /// of parameters, return values, locals, <c>foreach</c> / <c>out</c> variables, and the type
    /// arguments of a collection built from existing values, become the wrapper types when they
    /// name a wrapped state type. Code that then reaches into a state object writes through its
    /// wrapper and is tracked; a raw object arriving at such a parameter converts to an untracked
    /// proxy, which is right for a fresh object.
    /// <para>
    /// Only declared types change, never expressions: <c>new SessionPlayerRecord { … }</c> still
    /// builds a raw object.
    /// </para>
    /// </summary>
    internal sealed class PatchRetyper : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model;
        private readonly PatchTypeMap _map;
        private readonly bool _retypeSignature;
        private readonly bool _retypeThisParameter;
        private readonly bool _onlyWrittenParameters;
        private readonly INamedTypeSymbol? _retypedClass;
        private readonly PatchReadOnlyAnalysis? _readOnly;
        public int Replacements { get; private set; }

        public PatchRetyper(SemanticModel model, PatchTypeMap map, bool retypeSignature,
            PatchReadOnlyAnalysis? readOnly = null, bool retypeThisParameter = false, bool onlyWrittenParameters = false,
            INamedTypeSymbol? retypedClass = null)
        {
            _retypedClass = retypedClass;
            _onlyWrittenParameters = onlyWrittenParameters;
            _model = model;
            _map = map;
            _retypeSignature = retypeSignature;
            _readOnly = readOnly;
            _retypeThisParameter = retypeThisParameter;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
            // The return type only when the method can hand out state (a lookup): a method that
            // returns a fresh object keeps returning it raw.
            if (_retypeSignature && MayReturnState(node))
                visited = visited.WithReturnType(Retype(node.ReturnType, visited.ReturnType));
            return visited;
        }

        private bool MayReturnState(MethodDeclarationSyntax node)
        {
            if (_readOnly == null) return true;
            if (_model.GetDeclaredSymbol(node) is not IMethodSymbol m) return true;
            if (!m.IsStatic && !_readOnly.IsReadOnly(m, -1)) return true;
            for (int i = 0; i < m.Parameters.Length; i++)
                if (!_readOnly.IsReadOnly(m, i)) return true;
            return false;
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            var visited = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
            return visited.WithReturnType(Retype(node.ReturnType, visited.ReturnType));
        }

        public override SyntaxNode? VisitParameter(ParameterSyntax node)
        {
            var visited = (ParameterSyntax)base.VisitParameter(node)!;
            if (node.Type == null) return visited;
            // Parameters of the copied method itself only when its signature may change (not an
            // interface implementation); lambda and local-function parameters always.
            bool ownParameter = node.Parent?.Parent is MethodDeclarationSyntax;
            if (ownParameter && !_retypeSignature) return visited;
            // An overload keeps a parameter it only reads raw: retyping every state parameter makes
            // a call with one wrapper and one fresh raw object ambiguous between the two overloads.
            if (ownParameter && _onlyWrittenParameters && _readOnly != null
                && _model.GetDeclaredSymbol(node) is IParameterSymbol ps
                && ps.ContainingSymbol is IMethodSymbol owner && _readOnly.IsReadOnly(owner, ps.Ordinal))
                return visited;
            if (node.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword)
                                        || m.IsKind(SyntaxKind.ParamsKeyword)
                                        || m.IsKind(SyntaxKind.ThisKeyword) && !_retypeThisParameter))
                return visited;
            var retyped = Retype(node.Type, visited.Type!);
            // A plain collection parameter takes the tracked collection the wrapper hands out; a raw
            // collection still converts to an untracked one.
            if (ownParameter && ReferenceEquals(retyped, visited.Type))
                retyped = Retype(node.Type, visited.Type!, collectionsToo: true);
            return visited.WithType(retyped);
        }

        public override SyntaxNode? VisitVariableDeclaration(VariableDeclarationSyntax node)
        {
            var visited = (VariableDeclarationSyntax)base.VisitVariableDeclaration(node)!;
            if (node.Type.IsVar) return visited;
            // Fields of the copied class keep their types: they outlive the call.
            if (node.Parent is FieldDeclarationSyntax) return visited;
            return visited.WithType(Retype(node.Type, visited.Type));
        }

        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
        {
            var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
            if (node.Type.IsVar) return visited;
            return visited.WithType(Retype(node.Type, visited.Type));
        }

        public override SyntaxNode? VisitDeclarationExpression(DeclarationExpressionSyntax node)
        {
            var visited = (DeclarationExpressionSyntax)base.VisitDeclarationExpression(node)!;
            if (node.Type.IsVar) return visited;
            return visited.WithType(Retype(node.Type, visited.Type));
        }

        // `new List<MapLayerState>(State.Layers.Values)`: a collection built from existing values
        // holds the wrappers those values now are.
        public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            var visited = (ObjectCreationExpressionSyntax)base.VisitObjectCreationExpression(node)!;
            if (node.ArgumentList == null || node.ArgumentList.Arguments.Count == 0) return visited;
            var gn = visited.Type as GenericNameSyntax ?? (visited.Type as QualifiedNameSyntax)?.Right as GenericNameSyntax;
            var origGn = node.Type as GenericNameSyntax ?? (node.Type as QualifiedNameSyntax)?.Right as GenericNameSyntax;
            if (gn == null || origGn == null) return visited;
            var args = new List<TypeSyntax>();
            bool changed = false;
            for (int i = 0; i < gn.TypeArgumentList.Arguments.Count; i++)
            {
                var replaced = Retype(origGn.TypeArgumentList.Arguments[i], gn.TypeArgumentList.Arguments[i]);
                changed |= !ReferenceEquals(replaced, gn.TypeArgumentList.Arguments[i]);
                args.Add(replaced);
            }
            if (!changed) return visited;
            var newGn = gn.WithTypeArgumentList(SyntaxFactory.TypeArgumentList(SyntaxFactory.SeparatedList(args)));
            return visited.WithType(visited.Type is QualifiedNameSyntax q ? q.WithRight(newGn) : newGn);
        }

        /// <summary>
        /// An argument the callee only reads goes in raw: <c>(T)PatchRead.Raw(arg)</c>, whether the
        /// copy holds a wrapper or the raw object there. No marking, and no extra overload whose
        /// resolution against the original could turn ambiguous.
        /// </summary>
        public override SyntaxNode? VisitArgument(ArgumentSyntax node)
        {
            var visited = (ArgumentSyntax)base.VisitArgument(node)!;
            if (_readOnly == null || !node.RefKindKeyword.IsKind(SyntaxKind.None)) return visited;
            if (node.Expression is LiteralExpressionSyntax or LambdaExpressionSyntax or AnonymousMethodExpressionSyntax
                or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or DefaultExpressionSyntax)
                return visited;
            var (target, parameter) = ResolveParameter(node);
            if (target == null || parameter == null) return visited;
            // Methods of the class being copied change their own signatures: they take wrappers.
            if (_retypedClass != null && SymbolEqualityComparer.Default.Equals(target.ContainingType.OriginalDefinition, _retypedClass))
                return visited;
            var type = parameter.Type;
            if (type.IsValueType || PatchReadOnlyAnalysis.IsImmutable(type) || type.SpecialType == SpecialType.System_Object
                || type.TypeKind is TypeKind.Interface or TypeKind.TypeParameter or TypeKind.Dynamic or TypeKind.Error)
                return visited;
            if (!_map.IsWrapped(type) && PatchTypeMap.PlainCollectionFor(type) == null && type is not IArrayTypeSymbol
                && !IsAdapted(type))
                return visited;
            if (!_readOnly.IsReadOnly(target.OriginalDefinition, parameter.Ordinal)) return visited;

            var nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            var typeText = type.ToDisplayString(StatePatchGenerator.FqNullable);
            var expr = $"(({typeText})global::SharedMeta.Core.Patch.PatchRead.Raw({visited.Expression.WithoutTrivia()}){(nullable ? "" : "!")})";
            Replacements++;
            return visited.WithExpression(SyntaxFactory.ParseExpression(expr).WithTriviaFrom(visited.Expression));
        }

        /// <summary>
        /// A state object stored into a member (<c>dto.Position = npc.Position</c>, an object
        /// initializer) is not written through: it goes in raw. A store into a wrapped member still
        /// records through that member's setter.
        /// </summary>
        public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax node)
        {
            var visited = (AssignmentExpressionSyntax)base.VisitAssignmentExpression(node)!;
            if (_readOnly == null || !node.IsKind(SyntaxKind.SimpleAssignmentExpression)) return visited;
            if (node.Right is LiteralExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                or DefaultExpressionSyntax or LambdaExpressionSyntax)
                return visited;
            var target = _model.GetSymbolInfo(node.Left).Symbol;
            ITypeSymbol? type = target switch
            {
                IPropertySymbol p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null,
            };
            if (type == null || type.IsValueType || PatchReadOnlyAnalysis.IsImmutable(type)) return visited;
            if (!_map.IsWrapped(type) && !IsAdapted(type)) return visited;
            var nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            var typeText = type.ToDisplayString(StatePatchGenerator.FqNullable);
            var expr = $"(({typeText})global::SharedMeta.Core.Patch.PatchRead.Raw({visited.Right.WithoutTrivia()}){(nullable ? "" : "!")})";
            Replacements++;
            return visited.WithRight(SyntaxFactory.ParseExpression(expr).WithTriviaFrom(visited.Right));
        }

        // A type a [PatchAdapter] view may stand for.
        private static bool IsAdapted(ITypeSymbol type)
            => type.OriginalDefinition.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.PatchAdapterAttribute");

        private (IMethodSymbol? Target, IParameterSymbol? Parameter) ResolveParameter(ArgumentSyntax node)
        {
            if (_model.GetOperation(node) is Microsoft.CodeAnalysis.Operations.IArgumentOperation arg && arg.Parameter != null)
                return (arg.Parameter.ContainingSymbol as IMethodSymbol, arg.Parameter);
            // The call did not bind fully (a generated member such as `State` is unknown to the
            // generator): a single candidate still names the parameter.
            if (node.Parent?.Parent is not ExpressionSyntax call || node.Parent is not ArgumentListSyntax list) return (null, null);
            var info = _model.GetSymbolInfo(call);
            var count = list.Arguments.Count;
            var byArity = info.CandidateSymbols.OfType<IMethodSymbol>()
                .Where(m => m.Parameters.Length >= count && m.Parameters.Count(p => !p.IsOptional && !p.IsParams) <= count)
                .ToList();
            var candidate = info.Symbol as IMethodSymbol ?? (byArity.Count == 1 ? byArity[0] : null);
            if (candidate == null) return (null, null);
            if (node.NameColon != null)
                return (candidate, candidate.Parameters.FirstOrDefault(p => p.Name == node.NameColon.Name.Identifier.Text));
            var index = list.Arguments.IndexOf(node);
            return index < candidate.Parameters.Length ? (candidate, candidate.Parameters[index]) : (null, null);
        }

        private TypeSyntax Retype(TypeSyntax original, TypeSyntax current, bool collectionsToo = false)
        {
            var type = _model.GetTypeInfo(original).Type;
            if (type == null) return current;
            var text = collectionsToo ? PatchTypeMap.PlainCollectionFor(type) : _map.WrapperFor(type);
            if (text == null) return current;
            if (original is NullableTypeSyntax && !text.EndsWith("?")) text += "?";
            Replacements++;
            return SyntaxFactory.ParseTypeName(text).WithTriviaFrom(current);
        }
    }

    /// <summary>Wrapped state types of one state → the generated types that stand for them.</summary>
    internal sealed class PatchTypeMap
    {
        private readonly Dictionary<string, string> _wrappers = new();
        private readonly HashSet<string> _elementCollections = new();
        private readonly string _rootWrapper;

        public PatchTypeMap(PatchGenerationInfo info)
        {
            _rootWrapper = $"global::{info.RootType.Namespace}.{info.RootType.TypeName}PatchWrapper";
            _wrappers[info.RootType.TypeFullName] = _rootWrapper;
            foreach (var kv in info.WrapperNames)
                if (kv.Key != info.RootType.TypeFullName)
                    _wrappers[kv.Key] = _rootWrapper + "." + kv.Value;
            foreach (var t in new[] { info.RootType }.Concat(info.SubTypes))
                foreach (var f in t.Fields.Where(f => f.IsElementSubWrappable && f.ElementTypeFullName != null))
                    _elementCollections.Add(f.CollectionWrapperType + ":" + f.ElementTypeFullName);
            ElementNames = info.SubTypes.ToDictionary(s => s.TypeFullName, s => s.TypeName);
        }

        private Dictionary<string, string> ElementNames { get; }

        public bool IsWrapped(ITypeSymbol type) => WrapperFor(type) != null;

        public string? WrapperFor(ITypeSymbol type)
        {
            bool nullable = type.NullableAnnotation == NullableAnnotation.Annotated && !type.IsValueType;
            var bare = nullable ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : type;
            var suffix = nullable ? "?" : "";

            if (_wrappers.TryGetValue(bare.ToDisplayString(), out var w)) return w + suffix;

            // Collections of wrapped elements, as the wrappers hand them out.
            if (bare is INamedTypeSymbol named && named.IsGenericType)
            {
                var def = named.OriginalDefinition.ToDisplayString();
                if (def == "System.Collections.Generic.List<T>"
                    && TryElement(named.TypeArguments[0], "PatchableList", out var elemName))
                    return $"{_rootWrapper}.{elemName}PatchableList{suffix}";
                if (def == "System.Collections.Generic.Dictionary<TKey, TValue>"
                    && TryElement(named.TypeArguments[1], "PatchableDictionary", out var valName))
                    return $"{_rootWrapper}.{valName}PatchableDictionary<{named.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>{suffix}";
            }
            if (bare is IArrayTypeSymbol array && TryElement(array.ElementType, "PatchableArray", out var arrName))
                return $"{_rootWrapper}.{arrName}PatchableArray{suffix}";
            return null;
        }

        /// <summary><c>Dictionary&lt;K, V&gt;</c> / <c>List&lt;T&gt;</c> / <c>HashSet&lt;T&gt;</c> → their runtime Patchable* view.</summary>
        public static string? PlainCollectionFor(ITypeSymbol type)
        {
            bool nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            if (type is not INamedTypeSymbol named || !named.IsGenericType) return null;
            var suffix = nullable ? "?" : "";
            var args = string.Join(", ", named.TypeArguments.Select(a => a.ToDisplayString(StatePatchGenerator.FqNullable)));
            switch (named.OriginalDefinition.ToDisplayString())
            {
                case "System.Collections.Generic.Dictionary<TKey, TValue>": return $"global::SharedMeta.Core.Patch.PatchableDictionary<{args}>{suffix}";
                case "System.Collections.Generic.List<T>": return $"global::SharedMeta.Core.Patch.PatchableList<{args}>{suffix}";
                case "System.Collections.Generic.HashSet<T>": return $"global::SharedMeta.Core.Patch.PatchableHashSet<{args}>{suffix}";
                default: return null;
            }
        }

        private bool TryElement(ITypeSymbol element, string collection, out string name)
        {
            var e = element.NullableAnnotation == NullableAnnotation.Annotated && !element.IsValueType
                ? element.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                : element;
            var full = e.ToDisplayString();
            name = "";
            if (!_elementCollections.Contains(collection + ":" + full)) return false;
            return ElementNames.TryGetValue(full, out name!);
        }
    }
}
