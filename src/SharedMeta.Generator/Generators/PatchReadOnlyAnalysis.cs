using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
    /// <c>foreach</c> and pattern variables and <c>out</c> arguments of calls on it.
    /// </summary>
    internal sealed class PatchReadOnlyAnalysis
    {
        /// <summary>What a method does with the objects reachable from its root.</summary>
        [System.Flags]
        private enum Effect
        {
            None = 0,
            /// <summary>Hands one to the caller, which goes on following it.</summary>
            Returns = 1,
            /// <summary>Stores one in an object it was given: whoever holds that object may write later.</summary>
            Keeps = 2,
            /// <summary>Changes one, or loses track of one.</summary>
            Writes = 4,
            /// <summary>Stores one in the object the method belongs to.</summary>
            Holds = 8,
        }

        private readonly Compilation _compilation;
        private readonly Dictionary<(IMethodSymbol, int), Effect> _cache = new(new KeyComparer());
        // Being analyzed right now, with the depth at which each was entered.
        private readonly Dictionary<(IMethodSymbol, int), int> _inProgress = new(new KeyComparer());
        // What a recursive call is taken to do until its own answer is known. Only ever grows, and never
        // beyond the truth, so it is kept between rounds.
        private readonly Dictionary<(IMethodSymbol, int), Effect> _assumed = new(new KeyComparer());
        // Answers that rest on an assumption about a method still in progress; that method's depth.
        private readonly Dictionary<(IMethodSymbol, int), (int Depth, Effect Effect)> _provisional = new(new KeyComparer());
        private readonly List<(IMethodSymbol, int)> _provisionalOrder = new();
        // The outermost method in progress whose answer the current analysis has assumed.
        private int _assumedDepth = int.MaxValue;
        private Dictionary<IMethodSymbol, List<IMethodSymbol>>? _overrides;

        public PatchReadOnlyAnalysis(Compilation compilation) { _compilation = compilation; }

        /// <summary><paramref name="root"/> = -1 for <c>this</c>, otherwise the parameter ordinal.</summary>
        public bool IsReadOnly(IMethodSymbol method, int root)
        {
            var effect = EffectOn(method, root);
            // An argument stored in the object itself or in another one is recorded there, when that one is tracked.
            return root == -1 ? effect == Effect.None : (effect & ~(Effect.Holds | Effect.Keeps)) == Effect.None;
        }

        private Effect EffectOn(IMethodSymbol method, int root)
        {
            method = method.OriginalDefinition;
            var key = (method, root);
            if (_cache.TryGetValue(key, out var known)) return known;
            if (_inProgress.TryGetValue(key, out var entered))
            {
                _assumedDepth = System.Math.Min(_assumedDepth, entered);
                if (!_assumed.TryGetValue(key, out var assumed)) _assumed[key] = assumed = Effect.None;
                return assumed;
            }
            if (_provisional.TryGetValue(key, out var provisional))
            {
                _assumedDepth = System.Math.Min(_assumedDepth, provisional.Depth);
                return provisional.Effect;
            }

            var depth = _inProgress.Count;
            var outerAssumed = _assumedDepth;
            var firstProvisional = _provisionalOrder.Count;
            Effect result;
            while (true)
            {
                _assumedDepth = int.MaxValue;
                _inProgress[key] = depth;
                try { result = Analyze(method, root); }
                finally { _inProgress.Remove(key); }
                if ((result & Effect.Writes) != 0 || !_assumed.TryGetValue(key, out var assumed) || (result & ~assumed) == 0) break;
                // The answer is more than the recursive calls were taken to do: again, with what is known now.
                _assumed[key] = assumed | result;
                DropProvisional(firstProvisional, keep: false);
            }

            bool writes = (result & Effect.Writes) != 0;
            var restsOn = writes ? int.MaxValue : _assumedDepth;
            _assumedDepth = System.Math.Min(outerAssumed, restsOn >= depth ? int.MaxValue : restsOn);
            if (restsOn < depth)
            {
                _provisional[key] = (restsOn, result);
                _provisionalOrder.Add(key);
                return result;
            }
            DropProvisional(firstProvisional, keep: !writes);
            _cache[key] = result;
            return result;
        }

        private void DropProvisional(int from, bool keep)
        {
            for (int i = from; i < _provisionalOrder.Count; i++)
            {
                if (keep) _cache[_provisionalOrder[i]] = _provisional[_provisionalOrder[i]].Effect;
                _provisional.Remove(_provisionalOrder[i]);
            }
            _provisionalOrder.RemoveRange(from, _provisionalOrder.Count - from);
        }

        private Effect Analyze(IMethodSymbol method, int root)
        {
            var effect = AnalyzeOwnBody(method, root);
            if (!method.IsVirtual && !method.IsAbstract && !method.IsOverride) return effect;
            foreach (var other in OverridesOf(method))
            {
                if ((effect & Effect.Writes) != 0) break;
                effect |= EffectOn(other, root);
            }
            return effect;
        }

        private Effect AnalyzeOwnBody(IMethodSymbol method, int root)
        {
            bool getter = method.MethodKind == MethodKind.PropertyGet;
            if (method.IsAbstract || method.IsExtern) return getter ? Effect.None : KnownEffect(method, root);
            var decl = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
            if (decl == null)
                return getter || method.IsImplicitlyDeclared && method.MethodKind == MethodKind.Constructor
                    ? Effect.None
                    : KnownEffect(method, root);

            SyntaxNode? body;
            switch (decl)
            {
                case MethodDeclarationSyntax m: body = (SyntaxNode?)m.Body ?? m.ExpressionBody; break;
                case OperatorDeclarationSyntax o: body = (SyntaxNode?)o.Body ?? o.ExpressionBody; break;
                case ConversionOperatorDeclarationSyntax o: body = (SyntaxNode?)o.Body ?? o.ExpressionBody; break;
                case ArrowExpressionClauseSyntax e: body = e; break;
                case LocalFunctionStatementSyntax lf: body = (SyntaxNode?)lf.Body ?? lf.ExpressionBody; break;
                case ConstructorDeclarationSyntax: body = decl; break;
                case AccessorDeclarationSyntax a:
                    body = (SyntaxNode?)a.Body ?? a.ExpressionBody;
                    if (body == null) return getter ? Effect.None : root == -1 ? Effect.Writes : Effect.Holds;
                    break;
                case ParameterSyntax: // a positional member of a record
                    return getter ? Effect.None : root == -1 ? Effect.Writes : Effect.Holds;
                case TypeDeclarationSyntax type:
                    return AnalyzePrimaryConstructor(type, method, root);
                default: body = null; break;
            }
            if (body == null) return Effect.Writes;

            var op = _compilation.GetSemanticModel(decl.SyntaxTree).GetOperation(body);
            return op == null ? Effect.Writes : new Walker(this, method, root).Run(op);
        }

        // Its body is the initializers of the type; a parameter used in a method is reached through the object.
        private Effect AnalyzePrimaryConstructor(TypeDeclarationSyntax type, IMethodSymbol constructor, int root)
        {
            if (type.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() == true) return Effect.Writes;
            var effect = Effect.None;
            foreach (var part in constructor.ContainingType.DeclaringSyntaxReferences)
            {
                if (part.GetSyntax() is not TypeDeclarationSyntax declaration) continue;
                var model = _compilation.GetSemanticModel(declaration.SyntaxTree);
                foreach (var member in declaration.Members)
                {
                    var values = member switch
                    {
                        PropertyDeclarationSyntax { Initializer: { } value } => new[] { value },
                        BaseFieldDeclarationSyntax fields => fields.Declaration.Variables.Where(v => v.Initializer != null).Select(v => v.Initializer!),
                        _ => Enumerable.Empty<EqualsValueClauseSyntax>(),
                    };
                    foreach (var value in values)
                        effect |= model.GetOperation(value) is { } op ? new Walker(this, constructor, root).Run(op) : Effect.Writes;
                }
            }
            return effect;
        }

        // A call on a base type or an interface runs the method of whatever object is there.
        private IEnumerable<IMethodSymbol> OverridesOf(IMethodSymbol method)
        {
            if (_overrides == null)
            {
                _overrides = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
                var pending = new Stack<INamespaceOrTypeSymbol>();
                pending.Push(_compilation.Assembly.GlobalNamespace);
                void Add(IMethodSymbol called, IMethodSymbol run)
                {
                    if (!_overrides!.TryGetValue(called.OriginalDefinition, out var list))
                        _overrides[called.OriginalDefinition] = list = new List<IMethodSymbol>();
                    if (!list.Contains(run, SymbolEqualityComparer.Default)) list.Add(run);
                }
                while (pending.Count > 0)
                    foreach (var member in pending.Pop().GetMembers())
                    {
                        if (member is INamespaceOrTypeSymbol container) pending.Push(container);
                        if (member is IMethodSymbol { OverriddenMethod: { } overridden } found) Add(overridden, found);
                        if (member is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type) continue;
                        // Not of the collection interfaces: one collection of the game would speak for every list.
                        foreach (var called in type.AllInterfaces.Where(i => i.ContainingNamespace?.ToDisplayString().StartsWith("System.Collections") != true)
                                     .SelectMany(i => i.GetMembers()).OfType<IMethodSymbol>())
                            if (type.FindImplementationForInterfaceMember(called) is IMethodSymbol { DeclaringSyntaxReferences.Length: > 0 } run
                                && !SymbolEqualityComparer.Default.Equals(run.OriginalDefinition, called.OriginalDefinition))
                                Add(called, run.OriginalDefinition);
                    }
            }
            // What every type overrides (ToString, Equals) is taken as reading only.
            return method.ContainingType.SpecialType != SpecialType.System_Object && _overrides.TryGetValue(method, out var known)
                ? known
                : Enumerable.Empty<IMethodSymbol>();
        }

        // Framework methods with no source.
        private static Effect KnownEffect(IMethodSymbol method, int root)
        {
            var type = method.ContainingType;
            if (root == -1)
                return type != null && IsImmutable(type) && LeavesReceiver(method) || IsReadOnlyCollectionApi(method)
                    ? Effect.None
                    : Effect.Writes;
            if (root >= method.Parameters.Length) return Effect.Writes;
            var p = method.Parameters[root];
            if (p.RefKind != RefKind.None && p.RefKind != RefKind.In) return Effect.Writes;
            if (IsImmutable(p.Type)) return Effect.None;
            var ns = type?.ContainingNamespace?.ToDisplayString() ?? "";
            // The new object is followed as holding what its constructor was given.
            if (method.MethodKind == MethodKind.Constructor)
                return ns == "System" || ns.StartsWith("System.") ? Effect.None : Effect.Writes;
            if (method.Name == "CopyTo") return method.IsExtensionMethod && root == 0 ? Effect.None : Effect.Writes;
            if (IsReadOnlyCollectionApi(method) || IsEnumerationOnly(method)) return Effect.None;
            if (ns != "System.Collections.Generic") return Effect.Writes;
            if (type!.IsStatic) return root > 0 ? Effect.Holds : method.Name == "AsReadOnly" ? Effect.None : Effect.Writes;
            return method.Name is "Remove" or "ExceptWith" or "IntersectWith" ? Effect.None : Effect.Holds;
        }

        // A struct's method can write the fields of the variable it is called on.
        private static bool LeavesReceiver(IMethodSymbol method)
            => !method.ContainingType.IsValueType || method.ContainingType.TypeKind == TypeKind.Enum
               || method.IsReadOnly || method.ContainingType.IsReadOnly
               || method.ContainingNamespace?.ToDisplayString() == "System";

        // Instance methods of BCL collections that only read.
        private static readonly HashSet<string> ReadOnlyCollectionMethods = new()
        {
            "ContainsKey", "ContainsValue", "Contains", "TryGetValue", "IndexOf", "LastIndexOf",
            "Exists", "Find", "FindIndex", "FindLast", "FindAll", "TrueForAll", "GetEnumerator",
            "ToArray", "CopyTo", "GetValueOrDefault", "BinarySearch", "Equals", "GetHashCode", "ToString",
            "IsSubsetOf", "IsSupersetOf", "Overlaps", "SetEquals", "Deconstruct", "MoveNext", "Dispose",
        };

        private static bool IsReadOnlyCollectionApi(IMethodSymbol method)
        {
            var ns = method.ContainingType?.ContainingNamespace?.ToDisplayString();
            if (ns != "System.Collections.Generic" && ns != "System.Linq" && ns != "System") return false;
            if (method.ContainingType?.Name == "Enumerable") return true; // LINQ reads its source
            if (method.Name == "Dispose") return ns == "System.Collections.Generic"; // an enumerator
            return ReadOnlyCollectionMethods.Contains(method.Name);
        }

        // string.Join / string.Concat / Math.* etc. take a sequence or a value and only read it.
        private static bool IsEnumerationOnly(IMethodSymbol method)
        {
            var type = method.ContainingType?.ToDisplayString();
            return type == "string" || type == "System.String" || type == "System.Math"
                || type == "System.Linq.Enumerable" || type == "System.Array" && method.Name == "IndexOf";
        }

        internal static bool IsImmutable(ITypeSymbol type) => IsImmutable(type, null);

        private static bool IsImmutable(ITypeSymbol type, Dictionary<ITypeSymbol, bool>? known)
        {
            if (type.SpecialType == SpecialType.System_String) return true;
            if (type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Delegate) return true;
            // A write lands on the copy, unless the copy shares a mutable object with the original.
            if (type is not INamedTypeSymbol { IsValueType: true } value) return false;
            if (value.SpecialType != SpecialType.None && value.SpecialType != SpecialType.System_Nullable_T) return true;
            known ??= new Dictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
            if (known.TryGetValue(value, out var answer)) return answer;
            // A generic struct nested in itself has no end of types: the code is still being typed.
            if (known.Count > 256) return false;
            known[value] = false; // a struct that contains itself
            // A span points into the memory it was made from.
            if (value.IsRefLikeType)
                answer = value.Name == "ReadOnlySpan" && value.ContainingNamespace?.ToDisplayString() == "System"
                         && value.TypeArguments.Length == 1 && IsImmutable(value.TypeArguments[0], known);
            else
                answer = value.GetMembers().OfType<IFieldSymbol>().All(f => f.IsStatic || IsImmutable(f.Type, known));
            return known[value] = answer;
        }

        private sealed class Walker
        {
            private readonly PatchReadOnlyAnalysis _owner;
            private readonly IMethodSymbol _method;
            private readonly int _root;
            private readonly HashSet<ISymbol> _aliases = new(SymbolEqualityComparer.Default);
            // Locals that only ever hold an object created here: changing that object itself is no write.
            private readonly HashSet<ISymbol> _created = new(SymbolEqualityComparer.Default);
            // Those of them that hold an array or a framework collection, which owns its elements.
            private readonly HashSet<ISymbol> _collections = new(SymbolEqualityComparer.Default);
            // Locals that hold a part of a collection the caller passed in, or are also set or read under
            // another name. What is stored in them cannot be followed.
            private readonly HashSet<ISymbol> _passed = new(SymbolEqualityComparer.Default);
            // What each delegate local is assigned; null when it is also set in a way not followed.
            private readonly Dictionary<ISymbol, List<IOperation>?> _functions = new(SymbolEqualityComparer.Default);

            public Walker(PatchReadOnlyAnalysis owner, IMethodSymbol method, int root)
            {
                _owner = owner;
                _method = method;
                _root = root;
            }

            public Effect Run(IOperation body)
            {
                // Generators see the compilation without generated members: in a service body
                // `State` / `Context` do not bind. Unbound code may be anything — for `this`, a write.
                if (_root == -1 && body.DescendantsAndSelf().Any(o => o is IInvalidOperation))
                    return Effect.Writes;
                CollectCreated(body);
                // Aliases first, to a fixed point: a local can be assigned from another alias later in the body.
                bool grew;
                do
                {
                    grew = false;
                    foreach (var op in body.DescendantsAndSelf())
                        grew |= CollectAlias(op) | CollectPassed(op);
                } while (grew);

                var effect = Effect.None;
                foreach (var op in body.DescendantsAndSelf())
                {
                    effect |= EffectOf(op);
                    if ((effect & Effect.Writes) != 0) return Effect.Writes;
                }
                return effect;
            }

            private void CollectCreated(IOperation body)
            {
                var other = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                var wrappers = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                void Function(ILocalSymbol local, IOperation? value)
                {
                    if (local.Type.TypeKind != TypeKind.Delegate) return;
                    if (value == null) _functions[local] = null;
                    else if (!_functions.TryGetValue(local, out var values)) _functions[local] = new List<IOperation> { value };
                    else values?.Add(value);
                }
                void Assigned(ILocalSymbol local, IOperation value)
                {
                    Function(local, value);
                    Holds(local, value);
                }
                void Holds(ISymbol local, IOperation value)
                {
                    while (value is IParenthesizedOperation or IConversionOperation { OperatorMethod: null }) value = Unwrapped(value);
                    if (value is IConditionalOperation { WhenFalse: { } otherwise } choice)
                    {
                        Holds(local, choice.WhenTrue);
                        Holds(local, otherwise);
                    }
                    else if (value is IObjectCreationOperation or IArrayCreationOperation || value.Syntax.GetType().Name == "CollectionExpressionSyntax")
                    {
                        _created.Add(local);
                        (value is IObjectCreationOperation && !(value.Type is INamedTypeSymbol { TypeKind: TypeKind.Class } type && IsCollection(type))
                            ? wrappers : _collections).Add(local);
                    }
                    else if (value is not (ILiteralOperation or IDefaultValueOperation))
                        other.Add(local);
                }
                void SetElsewhere(ILocalSymbol local)
                {
                    other.Add(local);
                    Function(local, null);
                }
                // Set through the reference from now on.
                void Referred(IOperation value)
                {
                    foreach (var local in ReferredLocals(value))
                    {
                        SetElsewhere(local);
                        // A struct is a variable of this method all the same.
                        if (!local.Type.IsValueType || local.Type.IsRefLikeType) _passed.Add(local);
                    }
                }
                static IOperation Unwrapped(IOperation op) => op is IConversionOperation c ? c.Operand : ((IParenthesizedOperation)op).Operand;
                foreach (var op in body.DescendantsAndSelf())
                    switch (op)
                    {
                        case IVariableDeclaratorOperation { Initializer: { } init } d:
                            Assigned(d.Symbol, init.Value);
                            if (d.Symbol.IsRef) Referred(init.Value);
                            break;
                        case ISimpleAssignmentOperation { Target: ILocalReferenceOperation l } a:
                            Assigned(l.Local, a.Value);
                            if (a.IsRef) Referred(a.Value);
                            break;
                        case ICoalesceAssignmentOperation { Target: ILocalReferenceOperation l } a: Assigned(l.Local, a.Value); break;
                        case IArgumentOperation { Parameter.RefKind: RefKind.Ref } arg: Referred(arg.Value); break;
                        case IArgumentOperation { Parameter.RefKind: RefKind.Out } arg:
                            foreach (var local in ReferredLocals(arg.Value)) SetElsewhere(local);
                            break;
                        case ICompoundAssignmentOperation { Target: ILocalReferenceOperation l } a: Function(l.Local, a.Value); break;
                    }
                _created.ExceptWith(other);
                _collections.ExceptWith(other);
                _collections.ExceptWith(wrappers);
            }

            // The variables `ref x` or `ref (c ? ref x : ref y)` refers to.
            private static IEnumerable<ILocalSymbol> ReferredLocals(IOperation value) => Unwrap(value) switch
            {
                ILocalReferenceOperation l => new[] { l.Local },
                IDeclarationExpressionOperation d => ReferredLocals(d.Expression),
                IConditionalOperation { WhenFalse: { } otherwise } c => ReferredLocals(c.WhenTrue).Concat(ReferredLocals(otherwise)),
                _ => Enumerable.Empty<ILocalSymbol>(),
            };

            // `ref own`, `ref own[0]`: what is stored through the reference is read under the other name.
            private bool RefersToOwn(IOperation value) => ReferredLocals(value).Any() || Holder(value) != null;

            private bool CollectPassed(IOperation op) => op switch
            {
                IVariableDeclaratorOperation { Initializer: { } init } d
                    => (IsPassed(init.Value) || d.Symbol.IsRef && RefersToOwn(init.Value)) && _passed.Add(d.Symbol),
                ISimpleAssignmentOperation { Target: ILocalReferenceOperation l } a
                    => (IsPassed(a.Value) || a.IsRef && RefersToOwn(a.Value)) && _passed.Add(l.Local),
                IForEachLoopOperation f when IsPassed(f.Collection) => f.Locals.Aggregate(false, (added, local) => _passed.Add(local) | added),
                _ => false,
            };

            // The caller's collection, or whatever is taken from it.
            private bool IsPassed(IOperation op)
            {
                while (true)
                {
                    op = Unwrap(op);
                    switch (op)
                    {
                        case IParameterReferenceOperation { Parameter.Type: { } type }: return type is IArrayTypeSymbol || IsCollection(type);
                        case ILocalReferenceOperation l: return _passed.Contains(l.Local);
                        case IMemberReferenceOperation { Instance: { } instance }: op = instance; continue;
                        case IArrayElementReferenceOperation e: op = e.ArrayReference; continue;
                        case IImplicitIndexerReferenceOperation e: op = e.Instance; continue;
                        // Not of a copy: `heroes.ToList()` is a collection of this method.
                        case IInvocationOperation inv when Receiver(inv) is { } source && !(CreatesCollection(inv.TargetMethod)): op = source; continue;
                        default: return false;
                    }
                }
            }

            private static bool CreatesCollection(IMethodSymbol method)
                => method.DeclaringSyntaxReferences.Length == 0 && method.Name is "ToList" or "ToArray" or "ToDictionary" or "ToHashSet" or "GetRange" or "FindAll";

            private static ILocalSymbol? LocalOf(IOperation op) => op switch
            {
                ILocalReferenceOperation l => l.Local,
                IDeclarationExpressionOperation { Expression: ILocalReferenceOperation l } => l.Local,
                _ => null,
            };

            private bool CollectAlias(IOperation op)
            {
                switch (op)
                {
                    case IVariableDeclaratorOperation d when d.Initializer != null:
                        return Reaches(d.Initializer.Value) && (d.Symbol.IsRef || !IsImmutable(d.Symbol.Type)) && _aliases.Add(d.Symbol);
                    case ISimpleAssignmentOperation a:
                        return CollectStored(a.Target, a.Value);
                    case ICoalesceAssignmentOperation c:
                        return CollectStored(c.Target, c.Value);
                    case IInvocationOperation inv when CopyDestination(inv) is { } copied && Holder(copied) is { } own:
                        return CopiesReachable(inv) && _aliases.Add(own);
                    case IInvocationOperation inv when Receiver(inv) is { } container && Holder(container) is { } own:
                        return inv.Arguments.Any(a => EscapesMutable(a.Value)) && _aliases.Add(own);
                    // `heroes.ForEach(kept.Add)`
                    case IMethodReferenceOperation { Instance: { } container } m when Holder(container) is { } own:
                        return m.Method.Parameters.Any(p => !IsImmutable(p.Type)) && _aliases.Add(own);
                    case IIsPatternOperation p when Reaches(p.Value):
                        return CollectPatternVariables(p.Pattern);
                    case ISwitchOperation s when Reaches(s.Value):
                    {
                        bool added = false;
                        foreach (var clause in s.Cases.SelectMany(c => c.Clauses).OfType<IPatternCaseClauseOperation>())
                            added |= CollectPatternVariables(clause.Pattern);
                        return added;
                    }
                    case ISwitchExpressionOperation s when Reaches(s.Value):
                    {
                        bool added = false;
                        foreach (var arm in s.Arms) added |= CollectPatternVariables(arm.Pattern);
                        return added;
                    }
                    case IForEachLoopOperation f when Reaches(f.Collection):
                    {
                        bool added = false;
                        var loopLocals = f.Locals.Concat(f.LoopControlVariable.DescendantsAndSelf()
                            .OfType<IVariableDeclaratorOperation>().Select(d => d.Symbol))
                            .Concat(f.LoopControlVariable.DescendantsAndSelf()
                            .OfType<ILocalReferenceOperation>().Select(l => l.Local));
                        foreach (var local in loopLocals)
                            if (local.IsRef || !IsImmutable(local.Type)) added |= _aliases.Add(local);
                        return added;
                    }
                    case IArgumentOperation arg when arg.Parameter?.RefKind is RefKind.Out or RefKind.Ref && CallReaches(arg.Parent):
                        if (IsImmutable(arg.Parameter.Type)) return false;
                    {
                        var locals = ReferredLocals(arg.Value).ToList();
                        return locals.Count > 0
                            ? locals.Aggregate(false, (added, local) => _aliases.Add(local) | added)
                            : CollectHolder(Unwrap(arg.Value));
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

            // The variable holds what was stored in it, or in the object only it refers to.
            private bool CollectStored(IOperation target, IOperation value)
            {
                target = Unwrap(target);
                if (target is ILocalReferenceOperation l)
                    return Reaches(value) && (l.Local.IsRef || !IsImmutable(l.Local.Type)) && _aliases.Add(l.Local);
                return EscapesMutable(value) && CollectHolder(target);
            }

            private bool CollectHolder(IOperation target) => target switch
            {
                IParameterReferenceOperation p => _aliases.Add(p.Parameter),
                IMemberReferenceOperation { Instance: { } container } => Holder(container) is { } own && _aliases.Add(own),
                IArrayElementReferenceOperation e => Holder(e.ArrayReference) is { } own && _aliases.Add(own),
                IImplicitIndexerReferenceOperation e => Holder(e.Instance) is { } own && _aliases.Add(own),
                // `own.Slot(0) = hero`
                IInvocationOperation inv when Receiver(inv) is { } container => Holder(container) is { } own && _aliases.Add(own),
                _ => false,
            };

            // `lanes[0].Add(hero)`, `lanes.Peek().Add(hero)`: the object is reached from `lanes` as well.
            private ILocalSymbol? Holder(IOperation container)
            {
                if (OwnLocal(container) is { } own) return own;
                var op = Unwrap(container);
                while (true)
                    switch (op)
                    {
                        case IMemberReferenceOperation { Instance: { } instance }: op = Unwrap(instance); continue;
                        case IArrayElementReferenceOperation e: op = Unwrap(e.ArrayReference); continue;
                        case IImplicitIndexerReferenceOperation e: op = Unwrap(e.Instance); continue;
                        case IInvocationOperation inv when Receiver(inv) is { } source: op = Unwrap(source); continue;
                        default: return OwnLocal(op);
                    }
            }

            // What an extension method is called on, or the object of any other call.
            private static IOperation? Receiver(IInvocationOperation inv)
                => inv.Instance ?? (inv.TargetMethod.IsExtensionMethod ? inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value : null);

            // The array a framework collection copies its elements to.
            private static IOperation? CopyDestination(IInvocationOperation inv)
                => inv.TargetMethod is { Name: "CopyTo", DeclaringSyntaxReferences.Length: 0 }
                    ? (inv.Instance == null
                        ? inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 1)
                        : inv.Arguments.FirstOrDefault(a => a.Parameter?.Type is IArrayTypeSymbol) ?? inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0))?.Value
                    : null;

            private bool CopiesReachable(IInvocationOperation inv)
                => (inv.Instance ?? inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value) is { } source && Reaches(source) && HoldsMutable(source);

            private bool CallReaches(IOperation? call) => call is IInvocationOperation or IObjectCreationOperation && Reaches(call);

            // The variables a pattern declares hold the matched value or a part of it.
            private bool CollectPatternVariables(IPatternOperation pattern)
            {
                bool added = false;
                foreach (var name in pattern.Syntax.DescendantNodesAndSelf().OfType<SingleVariableDesignationSyntax>())
                    if (pattern.SemanticModel?.GetDeclaredSymbol(name) is ILocalSymbol local && !IsImmutable(local.Type))
                        added |= _aliases.Add(local);
                return added;
            }

            // A lambda kept in a variable may be called with anything.
            private bool LambdaOverReachable(IAnonymousFunctionOperation fn) => CallTaking(fn) is not { } inv || CallHasReach(inv);

            private bool CallHasReach(IInvocationOperation inv)
                => inv.Instance != null && Reaches(inv.Instance) || inv.Arguments.Any(a => Reaches(a.Value));

            private static IInvocationOperation? CallTaking(IAnonymousFunctionOperation fn)
            {
                var parent = fn.Parent;
                while (parent is IDelegateCreationOperation or IConversionOperation) parent = parent.Parent;
                return parent is IArgumentOperation { Parent: IInvocationOperation inv } ? inv : null;
            }

            /// <summary>
            /// The local, when changing the object it holds changes nothing else: a struct's copy, or an
            /// object created here.
            /// </summary>
            private ILocalSymbol? OwnLocal(IOperation op)
                => Unwrap(op) is ILocalReferenceOperation { Local: { IsRef: false } local }
                   && (local.Type.IsValueType && !local.Type.IsRefLikeType || _created.Contains(local))
                    ? local
                    : null;

            /// <summary>
            /// The local, when it holds an array or a framework collection created here. A view (a segment, a
            /// read-only wrapper) is created here as well, but writes through it land in what it was made from.
            /// </summary>
            private ILocalSymbol? OwnCollection(IOperation op) => OwnLocal(op) is { } own && _collections.Contains(own) ? own : null;

            // A parameter of a primary constructor used in a method is a hidden field of the object.
            private bool IsCaptured(IParameterSymbol p)
                => p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                   && !SymbolEqualityComparer.Default.Equals(constructor, _method);

            private Effect EffectOf(IOperation op)
            {
                switch (op)
                {
                    case ISimpleAssignmentOperation a:
                        if (IsRootedTarget(a.Target)) return Effect.Writes;
                        return a.IsRef || !EscapesMutable(a.Value) ? Effect.None : StoreEffect(a.Target);
                    case ICompoundAssignmentOperation c:
                        return IsRootedTarget(c.Target) ? Effect.Writes
                            : c.OperatorMethod == null ? Effect.None : OperandEffect(c.OperatorMethod, c.Target, c.Value);
                    case ICoalesceAssignmentOperation c:
                        if (IsRootedTarget(c.Target)) return Effect.Writes;
                        return EscapesMutable(c.Value) ? StoreEffect(c.Target) : Effect.None;
                    case IIncrementOrDecrementOperation inc:
                        return IsRootedTarget(inc.Target) ? Effect.Writes
                            : inc.OperatorMethod == null ? Effect.None : OperandEffect(inc.OperatorMethod, inc.Target);
                    case IDeconstructionAssignmentOperation:
                        return Effect.Writes;
                    case IInvocationOperation inv:
                        return InvocationEffect(inv);
                    case IObjectCreationOperation { Constructor: { } constructor } created:
                        return ArgumentsEffect(constructor, null, created.Arguments);
                    case IPropertyReferenceOperation p:
                        return PropertyEffect(p);
                    case IMethodReferenceOperation m:
                        return MethodGroupEffect(m);
                    case IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { GetMethod: { } getter } } e:
                        return Reaches(e.Instance) ? ReceiverEffect(getter, e.Instance) : Effect.None;
                    case IForEachLoopOperation f:
                        return EnumerationEffect(f);
                    case IUsingOperation u:
                        return DisposalEffect(u.Resources);
                    case IUsingDeclarationOperation u:
                        return DisposalEffect(u.DeclarationGroup);
                    case IBinaryOperation { OperatorMethod: { } method } b:
                        return OperandEffect(method, b.LeftOperand, b.RightOperand);
                    case IUnaryOperation { OperatorMethod: { } method } u:
                        return OperandEffect(method, u.Operand);
                    case IConversionOperation { OperatorMethod: { } method } c:
                        return OperandEffect(method, c.Operand);
                    case IReturnOperation { ReturnedValue: { } returned }:
                        return ReturnEffect(op, returned);
                    case IAddressOfOperation a:
                        return Reaches(a.Reference) ? Effect.Writes : Effect.None;
                    case IDynamicInvocationOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation:
                        return op.ChildOperations.Any(Reaches) ? Effect.Writes : Effect.None;
                }
                return Effect.None;
            }

            // A reachable object is stored here.
            private Effect StoreEffect(IOperation target)
            {
                target = Unwrap(target);
                switch (target)
                {
                    case IDiscardOperation:
                        return Effect.None;
                    case ILocalReferenceOperation l:
                        return l.Local.IsRef ? KeptIn(l) : Effect.None;
                    case IParameterReferenceOperation p:
                        return IsCaptured(p.Parameter) ? Effect.Holds : p.Parameter.RefKind is RefKind.Ref or RefKind.Out ? Effect.Returns : Effect.None;
                    case IArrayElementReferenceOperation e:
                        return OwnLocal(e.ArrayReference) != null ? Effect.None : KeptIn(e.ArrayReference);
                    case IImplicitIndexerReferenceOperation e:
                        return OwnCollection(e.Instance) != null ? Effect.None : KeptIn(e.Instance);
                    case IMemberReferenceOperation { Instance: null }:
                        return Effect.Writes; // static: anybody may take it from there
                    case IMemberReferenceOperation m:
                    {
                        var setter = (m as IPropertyReferenceOperation)?.Property.SetMethod;
                        var stored = setter == null ? Effect.Holds : _owner.EffectOn(setter, setter.Parameters.Length - 1) & ~Effect.Returns;
                        return stored == Effect.Holds ? HeldBy(m.Instance!) : stored;
                    }
                }
                return KeptIn(target);
            }

            // The object now holds a reachable one. An object created here is followed as such.
            private Effect HeldBy(IOperation holder)
            {
                if (Unwrap(holder) is IInstanceReferenceOperation self)
                    return self.ReferenceKind == InstanceReferenceKind.ImplicitReceiver || _method.MethodKind == MethodKind.Constructor
                        ? Effect.None
                        : Effect.Holds;
                return OwnLocal(holder) != null ? Effect.None : KeptIn(holder);
            }

            // A collection the caller passed in is a plain one, and so is all it holds: what is written
            // through it later is seen by nobody.
            private Effect KeptIn(IOperation holder) => IsPassed(holder) ? Effect.Writes : Effect.Keeps;

            private Effect EnumerationEffect(IForEachLoopOperation f)
            {
                if (!Reaches(f.Collection)) return Effect.None;
                if (f.Syntax is not CommonForEachStatementSyntax syntax || f.SemanticModel is not { } model) return Effect.Writes;
                if (model.GetForEachStatementInfo(syntax).GetEnumeratorMethod is not { } start) return Effect.None;
                if (start.OriginalDefinition.DeclaringSyntaxReferences.Length == 0 && IsSystem(start.ContainingNamespace)) return Effect.None;
                return _owner.EffectOn(start.ReducedFrom ?? start, start.IsExtensionMethod ? 0 : -1) & ~Effect.Returns;
            }

            private static bool IsSystem(INamespaceSymbol? ns)
                => ns?.ToDisplayString() is { } name && (name == "System" || name.StartsWith("System.", System.StringComparison.Ordinal));

            // Leaving the block disposes what it holds.
            private Effect DisposalEffect(IOperation resources)
            {
                var variables = resources.DescendantsAndSelf().OfType<IVariableDeclaratorOperation>().ToList();
                bool writes = variables.Count == 0
                    ? Reaches(resources) && !IsCollection(Unwrap(resources).Type)
                    : variables.Any(d => (_aliases.Contains(d.Symbol) || Reaches(d.Initializer?.Value)) && !IsCollection(d.Symbol.Type));
                return writes ? Effect.Writes : Effect.None;
            }

            private Effect ReturnEffect(IOperation op, IOperation returned)
            {
                var from = op.Parent;
                while (from != null && from is not (IAnonymousFunctionOperation or ILocalFunctionOperation)) from = from.Parent;
                var function = (from as IAnonymousFunctionOperation)?.Symbol ?? (from as ILocalFunctionOperation)?.Symbol ?? _method;
                if (!(function.ReturnsByRef ? Reaches(returned) : EscapesMutable(returned))) return Effect.None;
                if (from == null) return Effect.Returns;
                // `Heroes.Select(h => h.Weapon)`: the result of the call is followed anyway. Any other
                // nested function hands the object to a place that is not.
                return from is IAnonymousFunctionOperation fn && CallTaking(fn) is { } inv && CallHasReach(inv) && IsFrameworkQuery(inv.TargetMethod)
                    ? Effect.None
                    : Effect.Writes;
            }

            private static bool IsFrameworkQuery(IMethodSymbol method)
                => method.ContainingNamespace?.ToDisplayString() is "System.Linq" or "System.Collections.Generic"
                   || method.ContainingType?.SpecialType == SpecialType.System_Array;

            private Effect InvocationEffect(IInvocationOperation inv)
            {
                var target = inv.TargetMethod;
                // `heroes.Exists(match)`: the library hands the elements to a function that comes from elsewhere.
                if (target.DeclaringSyntaxReferences.Length == 0 && inv.Arguments.Any(MayWriteWhatItIsGiven) && CallHasReach(inv)) return Effect.Writes;
                var effect = Effect.None;
                if (inv.Instance != null && Reaches(inv.Instance)
                    && !IsCollectionForEach(target) && !(OwnCollection(inv.Instance) != null && IsCollection(target.ContainingType)))
                    effect |= ReceiverEffect(target, inv.Instance);
                effect |= ArgumentsEffect(target, inv.Instance, inv.Arguments);
                // The copy goes to an array somebody else may hold.
                if (CopyDestination(inv) is { } copied && CopiesReachable(inv) && OwnCollection(copied) == null)
                    effect |= KeptIn(copied);
                return effect;
            }

            // `list.ForEach(h => …)` does what the function does, and that one is looked at where it stands.
            private static bool IsCollectionForEach(IMethodSymbol method) => method.Name == "ForEach" && IsCollection(method.ContainingType);

            private bool MayWriteWhatItIsGiven(IArgumentOperation arg)
                => arg.Value.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } && invoke.Parameters.Any(p => !IsImmutable(p.Type))
                   && !IsKnownFunction(arg.Value, new HashSet<ISymbol>(SymbolEqualityComparer.Default));

            // A function written in this method, or named here: it is judged where it stands.
            private bool IsKnownFunction(IOperation value, HashSet<ISymbol> visited)
            {
                value = Unwrap(value);
                switch (value)
                {
                    case IAnonymousFunctionOperation or IMethodReferenceOperation or IDefaultValueOperation or ILiteralOperation: return true;
                    case IDelegateCreationOperation d: return IsKnownFunction(d.Target, visited);
                    case IConditionalOperation { WhenFalse: { } otherwise } c: return IsKnownFunction(c.WhenTrue, visited) && IsKnownFunction(otherwise, visited);
                    case ICoalesceOperation c: return IsKnownFunction(c.Value, visited) && IsKnownFunction(c.WhenNull, visited);
                    case ILocalReferenceOperation l:
                        return !visited.Add(l.Local) || _functions.TryGetValue(l.Local, out var values) && values != null && values.All(v => IsKnownFunction(v, visited));
                    default: return false;
                }
            }

            // What a call hands out is followed by the caller itself.
            private Effect ReceiverEffect(IMethodSymbol method, IOperation instance)
                => IsImmutable(instance.Type!) && !(instance.Type!.IsValueType && IsVariable(instance))
                    ? Effect.None
                    : _owner.EffectOn(method, -1) & ~Effect.Returns;

            private Effect ArgumentsEffect(IMethodSymbol target, IOperation? instance, IEnumerable<IArgumentOperation> arguments)
            {
                var effect = Effect.None;
                var extended = target.IsExtensionMethod ? arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value : null;
                foreach (var arg in arguments)
                {
                    if (arg.Parameter == null)
                    {
                        if (Reaches(arg.Value)) return Effect.Writes;
                        continue;
                    }
                    if (arg.Parameter.RefKind is RefKind.Ref or RefKind.Out)
                    {
                        if (IsRootedTarget(arg.Value)) return Effect.Writes;
                        if (!IsImmutable(arg.Parameter.Type) && LocalOf(arg.Value) == null && CallReaches(arg.Parent))
                            effect |= StoreEffect(arg.Value);
                    }
                    if (!Reaches(arg.Value)) continue;
                    // `own.TryAdd(id, hero)`, `CopyTo(own)`: the collection changed is the one created here.
                    if (OwnCollection(arg.Value) != null && IsFrameworkTarget(target, arg.Parameter)) continue;
                    if (arg.Value.Type != null && IsImmutable(arg.Value.Type) && arg.Parameter.RefKind == RefKind.None) continue;
                    var ordinal = target.IsExtensionMethod && target.ReducedFrom != null
                        ? arg.Parameter.Ordinal + 1
                        : arg.Parameter.Ordinal;
                    var argument = _owner.EffectOn(target.ReducedFrom ?? target, ordinal) & ~Effect.Returns;
                    if (argument != Effect.None && (argument & Effect.Writes) == 0 && KeptHarmlessly(target, instance ?? extended, arg))
                        argument = Effect.None;
                    if ((argument & Effect.Holds) != 0)
                        argument = argument & ~Effect.Holds | ((instance ?? extended) is { } holder ? HeldBy(holder) : Effect.Keeps);
                    effect |= argument;
                }
                return effect;
            }

            private static bool IsFrameworkTarget(IMethodSymbol method, IParameterSymbol p)
                => method.DeclaringSyntaxReferences.Length == 0
                   && (method.Name == "CopyTo" ? p.Type is IArrayTypeSymbol : method.IsExtensionMethod && p.Ordinal == 0 && IsCollection(method.ContainingType));

            private bool KeptHarmlessly(IMethodSymbol target, IOperation? instance, IArgumentOperation arg)
            {
                if (instance != null && OwnCollection(instance) != null && IsCollection(target.ContainingType)) return true;
                // AddRange, UnionWith: the elements are taken over, not the sequence.
                return IsCollection(target.ContainingType)
                       && arg.Parameter!.Type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                       && !HoldsMutable(arg.Value);
            }

            private static bool IsCollection(ITypeSymbol? type)
                => type?.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic";

            // Whether the elements of the sequence can be changed through a reference to them.
            private static bool HoldsMutable(IOperation sequence)
            {
                var type = Unwrap(sequence).Type;
                if (type is IArrayTypeSymbol array) return !IsImmutable(array.ElementType);
                if (type is not INamedTypeSymbol named || !(IsCollection(named) || named.ContainingNamespace?.ToDisplayString() == "System.Linq"))
                    return type == null || !IsImmutable(type);
                bool any = false;
                for (INamedTypeSymbol? t = named; t != null; t = t.ContainingType)
                    foreach (var element in t.TypeArguments)
                    {
                        if (!IsImmutable(element)) return true;
                        any = true;
                    }
                return !any;
            }

            private Effect PropertyEffect(IPropertyReferenceOperation p)
            {
                bool assigned = p.Parent is IAssignmentOperation a && ReferenceEquals(a.Target, p)
                                || p.Parent is IIncrementOrDecrementOperation i && ReferenceEquals(i.Target, p);
                bool read = !assigned || p.Parent is not ISimpleAssignmentOperation;
                var effect = Effect.None;
                if (read && p.Property.GetMethod is { } getter && p.Instance != null && Reaches(p.Instance))
                    effect |= ReceiverEffect(getter, p.Instance);
                if (p.Arguments.Length == 0) return effect;
                if (read && p.Property.GetMethod is { DeclaringSyntaxReferences.Length: > 0 } get) effect |= ArgumentsEffect(get, p.Instance, p.Arguments);
                if (assigned && !p.Property.ReturnsByRef)
                    effect |= p.Property.SetMethod is { } set ? ArgumentsEffect(set, p.Instance, p.Arguments) : Effect.Writes;
                return effect;
            }

            private Effect OperandEffect(IMethodSymbol method, params IOperation[] operands)
            {
                var effect = Effect.None;
                for (int i = 0; i < operands.Length && i < method.Parameters.Length; i++)
                    if (EscapesMutable(operands[i])) effect |= _owner.EffectOn(method, i) & ~Effect.Returns;
                return effect;
            }

            // A struct held in a field, an array or a ref local is changed in place by its own method;
            // anywhere else the method works on a copy.
            private static bool IsVariable(IOperation op) => Unwrap(op) switch
            {
                IFieldReferenceOperation or IArrayElementReferenceOperation => true,
                IPropertyReferenceOperation p => p.Property.ReturnsByRef,
                IInvocationOperation i => i.TargetMethod.ReturnsByRef,
                ILocalReferenceOperation l => l.Local.IsRef,
                _ => false,
            };

            // `Heroes.Find(Heal)`: whoever takes the delegate may call it with objects reached from the root.
            private Effect MethodGroupEffect(IMethodReferenceOperation m)
            {
                if (m.Parent is not IDelegateCreationOperation) return Effect.None;
                var method = m.Method.ReducedFrom ?? m.Method;
                bool extension = method.IsExtensionMethod && m.Instance != null;
                bool own = m.Instance != null && OwnCollection(m.Instance) != null && IsCollection(method.ContainingType);
                if (m.Instance != null && !own && Reaches(m.Instance) && _owner.EffectOn(method, extension ? 0 : -1) != Effect.None) return Effect.Writes;
                foreach (var p in method.Parameters)
                {
                    if (extension && p.Ordinal == 0 || IsImmutable(p.Type)) continue;
                    var effect = _owner.EffectOn(method, p.Ordinal);
                    if ((own ? effect & ~Effect.Holds : effect) != Effect.None) return Effect.Writes;
                }
                return Effect.None;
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
                    case ILocalReferenceOperation l:
                        // Reassigning a local writes no state, unless it is a ref into it.
                        return l.Local.IsRef && _aliases.Contains(l.Local);
                    case IParameterReferenceOperation p:
                        return _root == -1 && IsCaptured(p.Parameter);
                    case IMemberReferenceOperation m:
                        return m.Instance != null && Reaches(m.Instance) && !(OwnLocal(m.Instance) != null && IsPlainMember(m));
                    case IImplicitIndexerReferenceOperation e:
                        return Reaches(e.Instance) && OwnCollection(e.Instance) == null;
                    case IArrayElementReferenceOperation ae:
                        return Reaches(ae.ArrayReference) && OwnLocal(ae.ArrayReference) == null;
                    case IInvocationOperation inv:
                        // ref-returning call: the write lands in whatever it returned
                        return inv.TargetMethod.ReturnsByRef && Reaches(inv);
                    case IConditionalOperation c:
                        return IsRootedTarget(c.WhenTrue) || c.WhenFalse != null && IsRootedTarget(c.WhenFalse);
                }
                return false;
            }

            // Assigning it changes the object it belongs to and runs no other code.
            private bool IsPlainMember(IMemberReferenceOperation m) => m switch
            {
                IFieldReferenceOperation => true,
                IPropertyReferenceOperation { Property: { ReturnsByRef: false } property } =>
                    IsCollection(property.ContainingType) && OwnCollection(m.Instance!) != null
                    || property.SetMethod?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is AccessorDeclarationSyntax { Body: null, ExpressionBody: null },
                _ => false,
            };

            /// <summary>The value is the root, or reached from it.</summary>
            private bool Reaches(IOperation? op)
            {
                op = op == null ? null : Unwrap(op);
                while (op != null)
                {
                    switch (op)
                    {
                        case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } self:
                            return InitializedObjectReaches(self);
                        case IInstanceReferenceOperation:
                            return _root == -1;
                        case IParameterReferenceOperation p:
                            if (_aliases.Contains(p.Parameter) || _root == -1 && IsCaptured(p.Parameter)) return true;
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
                        case IImplicitIndexerReferenceOperation e:
                            op = Unwrap(e.Instance);
                            continue;
                        case IInvocationOperation inv:
                            // A call on a reachable receiver hands out reachable objects (indexers,
                            // lookups, LINQ over it). A call with a reachable argument may return it.
                            return CallHasReach(inv);
                        case IObjectCreationOperation oc:
                            // `new List<T>(state.Values)`: the new collection holds reachable objects.
                            foreach (var a in oc.Arguments)
                                if (Reaches(a.Value)) return true;
                            return oc.Initializer != null && InitializerReaches(oc.Initializer);
                        case IWithOperation w:
                            // A copy shares every object its original refers to.
                            return Reaches(w.Operand) || InitializerReaches(w.Initializer);
                        case IArrayCreationOperation ac:
                            return ac.Initializer != null && ac.Initializer.ElementValues.Any(Reaches);
                        case IAnonymousObjectCreationOperation an:
                            return an.Initializers.OfType<ISimpleAssignmentOperation>().Any(a => Reaches(a.Value));
                        case ISwitchExpressionOperation s:
                            return s.Arms.Any(a => Reaches(a.Value));
                        case ISimpleAssignmentOperation a:
                            op = Unwrap(a.Value);
                            continue;
                        case IConditionalOperation c:
                            return Reaches(c.WhenTrue) || Reaches(c.WhenFalse);
                        case IAnonymousFunctionOperation or IDelegateCreationOperation:
                            return false; // what it returns is judged where it returns it
                        case ITupleOperation t:
                            return t.Elements.Any(Reaches);
                        default:
                            // `[.. source]`: only the elements are taken over.
                            if (op.Syntax.GetType().Name == "SpreadElementSyntax") return op.ChildOperations.Any(o => Reaches(o) && HoldsMutable(o));
                            // Anything else that yields an object may yield one of its parts.
                            return op.Type != null && !IsImmutable(op.Type) && op.ChildOperations.Any(Reaches);
                    }
                }
                return false;
            }

            private bool InitializerReaches(IObjectOrCollectionInitializerOperation initializer)
            {
                foreach (var part in initializer.Initializers)
                {
                    if (part switch
                        {
                            ISimpleAssignmentOperation a => Reaches(a.Value),
                            IMemberInitializerOperation m => InitializerReaches(m.Initializer),
                            IInvocationOperation add => add.Arguments.Any(a => Reaches(a.Value)),
                            _ => true,
                        })
                        return true;
                }
                return false;
            }

            // The receiver inside `new T(...) { ... }` is a new object; only what its constructor was
            // given can lead back to the root.
            private bool InitializedObjectReaches(IOperation receiver)
            {
                var parent = receiver.Parent;
                while (parent != null && parent is not (IObjectCreationOperation or IWithOperation or IAnonymousObjectCreationOperation))
                    parent = parent.Parent;
                return parent is not IObjectCreationOperation created
                    ? parent == null
                    : created.Arguments.Any(a => Reaches(a.Value));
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
                        {
                            // In `a?.b?.c` the receiver of `.b` sits in the left part of the inner access;
                            // the access it belongs to is the one it is on the right side of.
                            IOperation from = op;
                            var access = op.Parent;
                            while (access != null && !(access is IConditionalAccessOperation candidate && !ReferenceEquals(candidate.Operation, from)))
                            {
                                from = access;
                                access = access.Parent;
                            }
                            if (access is not IConditionalAccessOperation found) return op;
                            op = found.Operation;
                            continue;
                        }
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
