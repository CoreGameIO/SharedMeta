using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Decides whether a method body can change a state object reachable from one root — <c>this</c>
    /// or one parameter. Conservative: anything it cannot follow counts as a write.
    /// <para>
    /// Patch tracking needs the answer to hand a raw object to code without marking it: a read-only
    /// helper keeps the patch exact for free, every other one needs a tracked copy or marks the
    /// object whole.
    /// </para>
    /// The root's reach is followed through member chains, element access, locals assigned from it,
    /// <c>foreach</c> variables and <c>out</c> arguments of calls on it. A write through any of them,
    /// passing one to a method that is not itself read-only for that argument, or returning or
    /// storing one elsewhere, is a write.
    /// </summary>
    internal sealed class PatchReadOnlyAnalysis
    {
        private readonly Compilation _compilation;
        private readonly Dictionary<(IMethodSymbol, int), bool> _cache = new(new KeyComparer());
        private readonly HashSet<(IMethodSymbol, int)> _inProgress = new(new KeyComparer());

        public PatchReadOnlyAnalysis(Compilation compilation) { _compilation = compilation; }

        /// <summary><paramref name="root"/> = -1 for <c>this</c>, otherwise the parameter ordinal.</summary>
        public bool IsReadOnly(IMethodSymbol method, int root)
        {
            method = method.OriginalDefinition;
            var key = (method, root);
            if (_cache.TryGetValue(key, out var known)) return known;
            // Recursion: assume read-only while analyzing; a real write elsewhere still decides.
            if (!_inProgress.Add(key)) return true;
            bool result;
            try { result = Analyze(method, root); }
            finally { _inProgress.Remove(key); }
            _cache[key] = result;
            return result;
        }

        private bool Analyze(IMethodSymbol method, int root)
        {
            if (method.IsAbstract || method.IsExtern) return false;
            var decl = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
            if (decl == null) return KnownReadOnly(method, root);

            SyntaxNode? body = decl switch
            {
                MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
                AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
                ArrowExpressionClauseSyntax e => e,
                LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
                _ => null,
            };
            if (body == null) return false;

            var model = _compilation.GetSemanticModel(decl.SyntaxTree);
            var op = model.GetOperation(body);
            if (op == null) return false;

            var walker = new Walker(this, method, root);
            return walker.Run(op);
        }

        // Framework methods with no source: read-only only when nothing mutable can be reached.
        private static bool KnownReadOnly(IMethodSymbol method, int root)
        {
            if (root == -1)
                return method.ContainingType != null && IsImmutable(method.ContainingType)
                    || IsReadOnlyCollectionApi(method);
            if (root >= method.Parameters.Length) return false;
            var p = method.Parameters[root];
            if (p.RefKind != RefKind.None && p.RefKind != RefKind.In) return false;
            // A BCL collection stores what it is given (Add, Insert, indexer set): no write through it.
            var ns = method.ContainingType?.ContainingNamespace?.ToDisplayString();
            if (ns == "System.Collections.Generic") return true;
            return IsImmutable(p.Type) || IsReadOnlyCollectionApi(method) || IsEnumerationOnly(method);
        }

        // Instance methods of BCL collections that only read.
        private static readonly HashSet<string> ReadOnlyCollectionMethods = new()
        {
            "ContainsKey", "ContainsValue", "Contains", "TryGetValue", "IndexOf", "LastIndexOf",
            "Exists", "Find", "FindIndex", "FindLast", "FindAll", "TrueForAll", "GetEnumerator",
            "ToArray", "CopyTo", "GetValueOrDefault", "BinarySearch", "Equals", "GetHashCode", "ToString",
            "IsSubsetOf", "IsSupersetOf", "Overlaps", "SetEquals",
        };

        private static bool IsReadOnlyCollectionApi(IMethodSymbol method)
        {
            var ns = method.ContainingType?.ContainingNamespace?.ToDisplayString();
            if (ns != "System.Collections.Generic" && ns != "System.Linq" && ns != "System") return false;
            if (method.ContainingType?.Name == "Enumerable") return true; // LINQ reads its source
            return ReadOnlyCollectionMethods.Contains(method.Name);
        }

        // string.Join / string.Concat / Math.* etc. take a sequence or a value and only read it.
        private static bool IsEnumerationOnly(IMethodSymbol method)
        {
            var type = method.ContainingType?.ToDisplayString();
            return type == "string" || type == "System.String" || type == "System.Math"
                || type == "System.Linq.Enumerable" || type == "System.Array" && method.Name == "IndexOf";
        }

        internal static bool IsImmutable(ITypeSymbol type)
        {
            if (type.SpecialType == SpecialType.System_String) return true;
            if (type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Delegate) return true;
            if (type.IsValueType) return true; // copies — a write lands on the copy
            return false;
        }

        private sealed class Walker
        {
            private readonly PatchReadOnlyAnalysis _owner;
            private readonly IMethodSymbol _method;
            private readonly int _root;
            private readonly HashSet<ISymbol> _aliases = new(SymbolEqualityComparer.Default);

            public Walker(PatchReadOnlyAnalysis owner, IMethodSymbol method, int root)
            {
                _owner = owner;
                _method = method;
                _root = root;
            }

            public bool Run(IOperation body)
            {
                // Generators see the compilation without generated members: in a service body
                // `State` / `Context` do not bind. Unbound code may be anything — for `this`, a write.
                if (_root == -1 && body.DescendantsAndSelf().Any(o => o is IInvalidOperation))
                    return false;
                // Aliases first, to a fixed point: a local can be assigned from another alias later in the body.
                bool grew;
                do
                {
                    grew = false;
                    foreach (var op in body.DescendantsAndSelf())
                        grew |= CollectAlias(op);
                } while (grew);

                foreach (var op in body.DescendantsAndSelf())
                    if (IsWrite(op)) return false;
                return true;
            }

            private bool CollectAlias(IOperation op)
            {
                switch (op)
                {
                    case IVariableDeclaratorOperation d when d.Initializer != null:
                        return Reaches(d.Initializer.Value) && !IsImmutable(d.Symbol.Type) && _aliases.Add(d.Symbol);
                    case ISimpleAssignmentOperation a when a.Target is ILocalReferenceOperation l:
                        return Reaches(a.Value) && !IsImmutable(l.Local.Type) && _aliases.Add(l.Local);
                    case IForEachLoopOperation f when Reaches(f.Collection):
                    {
                        bool added = false;
                        var loopLocals = f.Locals.Concat(f.LoopControlVariable.DescendantsAndSelf()
                            .OfType<IVariableDeclaratorOperation>().Select(d => d.Symbol))
                            .Concat(f.LoopControlVariable.DescendantsAndSelf()
                            .OfType<ILocalReferenceOperation>().Select(l => l.Local));
                        foreach (var local in loopLocals)
                            if (!IsImmutable(local.Type)) added |= _aliases.Add(local);
                        return added;
                    }
                    case IArgumentOperation arg when arg.Parameter?.RefKind == RefKind.Out
                                                     && arg.Parent is IInvocationOperation inv
                                                     && inv.Instance != null && Reaches(inv.Instance):
                    {
                        var target = arg.Value switch
                        {
                            ILocalReferenceOperation l => (ISymbol)l.Local,
                            IDeclarationExpressionOperation { Expression: ILocalReferenceOperation l2 } => l2.Local,
                            _ => null,
                        };
                        return target is ILocalSymbol ls && !IsImmutable(ls.Type) && _aliases.Add(ls);
                    }
                    case IAnonymousFunctionOperation fn when LambdaOverReachable(fn):
                    {
                        // `list.ForEach(p => p.Hp = 0)`, `Where(p => …)`: the lambda's parameters
                        // receive objects reached from the root.
                        bool added = false;
                        foreach (var p in fn.Symbol.Parameters)
                            if (!IsImmutable(p.Type)) added |= _aliases.Add(p);
                        return added;
                    }
                }
                return false;
            }

            private bool LambdaOverReachable(IAnonymousFunctionOperation fn)
            {
                var parent = fn.Parent;
                while (parent is IDelegateCreationOperation or IConversionOperation) parent = parent.Parent;
                if (parent is not IArgumentOperation { Parent: IInvocationOperation inv }) return false;
                if (inv.Instance != null && Reaches(inv.Instance)) return true;
                foreach (var a in inv.Arguments)
                    if (Reaches(a.Value)) return true;
                return false;
            }

            private bool IsWrite(IOperation op)
            {
                switch (op)
                {
                    case ISimpleAssignmentOperation a:
                        // Storing a reachable object elsewhere is not a write through it: the store
                        // is tracked where it lands. Locals that hold it are followed as aliases.
                        return IsRootedTarget(a.Target);
                    case ICompoundAssignmentOperation c:
                        return IsRootedTarget(c.Target);
                    case IIncrementOrDecrementOperation inc:
                        return IsRootedTarget(inc.Target);
                    case IDeconstructionAssignmentOperation:
                        return true;
                    case IInvocationOperation inv:
                        return InvocationWrites(inv);
                    case IReturnOperation r when r.ReturnedValue != null:
                        return EscapesMutable(r.ReturnedValue);
                    case IArgumentOperation arg when arg.Parameter != null
                                                     && arg.Parameter.RefKind is RefKind.Ref or RefKind.Out
                                                     && IsRootedTarget(arg.Value):
                        return true;
                }
                return false;
            }

            private bool InvocationWrites(IInvocationOperation inv)
            {
                var target = inv.TargetMethod;
                if (inv.Instance != null && Reaches(inv.Instance) && !IsImmutable(inv.Instance.Type!))
                {
                    if (!_owner.IsReadOnly(target, -1)) return true;
                }
                foreach (var arg in inv.Arguments)
                {
                    if (arg.Parameter == null) return Reaches(arg.Value);
                    if (!Reaches(arg.Value)) continue;
                    if (arg.Value.Type != null && IsImmutable(arg.Value.Type) && arg.Parameter.RefKind == RefKind.None) continue;
                    var ordinal = target.IsExtensionMethod && target.ReducedFrom != null
                        ? arg.Parameter.Ordinal + 1
                        : arg.Parameter.Ordinal;
                    var analyzed = target.ReducedFrom ?? target;
                    if (!_owner.IsReadOnly(analyzed, ordinal)) return true;
                }
                return false;
            }

            private bool EscapesMutable(IOperation value)
            {
                value = Unwrap(value);
                return value.Type != null && !IsImmutable(value.Type) && Reaches(value);
            }

            private bool IsRootedTarget(IOperation target)
            {
                target = Unwrap(target);
                switch (target)
                {
                    case ILocalReferenceOperation:
                    case IParameterReferenceOperation:
                        return false; // reassigning a local or a parameter writes no state
                    case IMemberReferenceOperation m:
                        return m.Instance != null && Reaches(m.Instance);
                    case IArrayElementReferenceOperation ae:
                        return Reaches(ae.ArrayReference);
                    case IInvocationOperation inv:
                        // ref-returning call: the write lands in whatever it returned
                        return inv.TargetMethod.ReturnsByRef && inv.Instance != null && Reaches(inv.Instance);
                }
                return false;
            }

            /// <summary>The value is the root, or reached from it.</summary>
            private bool Reaches(IOperation? op)
            {
                op = op == null ? null : Unwrap(op);
                while (op != null)
                {
                    switch (op)
                    {
                        case IInstanceReferenceOperation:
                            return _root == -1;
                        case IParameterReferenceOperation p:
                            if (_aliases.Contains(p.Parameter)) return true;
                            return p.Parameter.Ordinal == _root && SymbolEqualityComparer.Default.Equals(p.Parameter.ContainingSymbol, _method);
                        case ILocalReferenceOperation l:
                            return _aliases.Contains(l.Local);
                        case IMemberReferenceOperation m:
                            if (m.Instance == null) return false;
                            op = Unwrap(m.Instance);
                            continue;
                        case IArrayElementReferenceOperation ae:
                            op = Unwrap(ae.ArrayReference);
                            continue;
                        case IInvocationOperation inv:
                            // A call on a reachable receiver hands out reachable objects (indexers,
                            // lookups, LINQ over it). A call with a reachable argument may return it.
                            if (inv.Instance != null && Reaches(inv.Instance)) return true;
                            foreach (var a in inv.Arguments)
                                if (Reaches(a.Value)) return true;
                            return false;
                        case IObjectCreationOperation oc:
                            // `new List<T>(state.Values)`: the new collection holds reachable objects.
                            foreach (var a in oc.Arguments)
                                if (Reaches(a.Value)) return true;
                            return false;
                        case IConditionalOperation c:
                            return Reaches(c.WhenTrue) || Reaches(c.WhenFalse);
                        case ICoalesceOperation co:
                            return Reaches(co.Value) || Reaches(co.WhenNull);
                        default:
                            return false;
                    }
                }
                return false;
            }

            private static IOperation Unwrap(IOperation op)
            {
                while (true)
                {
                    switch (op)
                    {
                        case IConversionOperation c: op = c.Operand; continue;
                        case IParenthesizedOperation p: op = p.Operand; continue;
                        case IConditionalAccessInstanceOperation:
                            var ca = op.Parent;
                            while (ca != null && ca is not IConditionalAccessOperation) ca = ca.Parent;
                            if (ca is IConditionalAccessOperation cao) { op = cao.Operation; continue; }
                            return op;
                        case IConditionalAccessOperation cao2: op = cao2.WhenNotNull; continue;
                        default: return op;
                    }
                }
            }
        }

        private sealed class KeyComparer : IEqualityComparer<(IMethodSymbol, int)>
        {
            public bool Equals((IMethodSymbol, int) x, (IMethodSymbol, int) y)
                => x.Item2 == y.Item2 && SymbolEqualityComparer.Default.Equals(x.Item1, y.Item1);
            public int GetHashCode((IMethodSymbol, int) obj)
                => SymbolEqualityComparer.Default.GetHashCode(obj.Item1) * 31 + obj.Item2;
        }
    }
}
