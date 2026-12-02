using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Logic that runs on the client as well as the server must not depend on the iteration order of
    /// a dictionary or hash set: that order is the history of insertions and removals, and client
    /// and server copies of the same content differ in it (snapshots, per-entry patches). Checked in
    /// the methods of Optimistic, Server (the client replays the body) and CrossOptimistic services
    /// and in everything they call within the compilation:
    /// <list type="bullet">
    ///   <item>SMORDER001 — a positional or materializing LINQ call (First, ElementAt, Take, ToList…)
    ///     on a dictionary / hash set without an OrderBy before it;</item>
    ///   <item>SMORDER002 — a foreach over a dictionary / hash set: sort it, or state with
    ///     <c>.Unordered()</c> that the loop does not depend on the order;</item>
    ///   <item>SMORDER003 — a loop marked <c>.Unordered()</c> whose body does depend on it: draws a
    ///     random number, accumulates a floating-point value, appends to an ordered list.</item>
    /// </list>
    /// Only collections that come from state are reported: a member of a state type (or of a type a
    /// state holds), a local initialized from one, or a parameter some call hands state to. Method
    /// arguments and configs are deserialized from the same bytes on both sides — same order.
    /// Reported at the end of the compilation, when the methods reachable from such services are known.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class IterationOrderAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "SharedMeta.Determinism";

        public static readonly DiagnosticDescriptor PositionalOnUnordered = new(
            "SMORDER001",
            "Positional query over a dictionary or hash set",
            "'{0}' over '{1}' depends on its iteration order, which differs between client and server; order it first (OrderBy) — this code runs on the client too ({2})",
            Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
            customTags: WellKnownDiagnosticTags.CompilationEnd);

        public static readonly DiagnosticDescriptor UnorderedLoop = new(
            "SMORDER002",
            "Loop over a dictionary or hash set in client-run code",
            "The loop over '{0}' runs in an iteration order that differs between client and server; if the result depends on it, loop over an ordered sequence (OrderBy), otherwise write '.Unordered()' — this code runs on the client too ({1})",
            Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
            customTags: WellKnownDiagnosticTags.CompilationEnd);

        public static readonly DiagnosticDescriptor OrderDependentBody = new(
            "SMORDER003",
            "Loop marked .Unordered() depends on the iteration order",
            "The loop over '{0}' is marked .Unordered() but {1}, which depends on the iteration order — client and server can end up different ({2})",
            Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
            customTags: WellKnownDiagnosticTags.CompilationEnd);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
            => ImmutableArray.Create(PositionalOnUnordered, UnorderedLoop, OrderDependentBody);

        // ExecutionMode values that run the method body on the client: Optimistic, Server, CrossOptimistic.
        private static readonly HashSet<int> ClientRunModes = new() { 1, 2, 3 };

        private static readonly HashSet<string> OrderSensitive = new()
        {
            "First", "FirstOrDefault", "Last", "LastOrDefault", "ElementAt", "ElementAtOrDefault",
            "Take", "Skip", "TakeWhile", "SkipWhile", "TakeLast", "SkipLast",
            "ToList", "ToArray", "Aggregate", "Zip", "SequenceEqual", "Reverse",
            "MinBy", "MaxBy",   // on a tie, the first one met wins
        };

        // Keep the order of their source: an OrderBy before them still orders the result.
        private static readonly HashSet<string> OrderPreserving = new()
        {
            "Where", "Select", "SelectMany", "Cast", "OfType", "Distinct", "AsEnumerable", "DefaultIfEmpty",
        };

        private static readonly HashSet<string> Ordering = new()
        {
            "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
        };

        private sealed class Finding
        {
            // The id, not the descriptor: a report must name one of the static SupportedDiagnostics
            // descriptors directly (RS1005).
            public string RuleId = "";
            public Location Location = Location.None;
            public string[] Args = System.Array.Empty<string>();
            // The collection is this parameter: reported only if some call hands it state (an RPC
            // argument, deserialized from the same bytes on both sides, is in the same order).
            public IParameterSymbol? FromParameter;
        }

        // An unordered collection passed to a parameter of a method in this compilation.
        private sealed class Flow
        {
            public IParameterSymbol Target = null!;
            public bool FromState;
            public IParameterSymbol? FromParameter;
        }

        private sealed class MethodFacts
        {
            public readonly List<Finding> Findings = new();
            public readonly List<Flow> Flows = new();
            public readonly HashSet<IMethodSymbol> Callees = new(SymbolEqualityComparer.Default);
        }

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                var methods = new ConcurrentDictionary<IMethodSymbol, MethodFacts>(SymbolEqualityComparer.Default);
                var randomType = start.Compilation.GetTypeByMetadataName("SharedMeta.Core.Random.IMetaRandom");
                var stateTypes = StateTypes(start.Compilation);
                if (stateTypes.Count == 0) return;

                start.RegisterOperationBlockAction(block =>
                {
                    if (block.OwningSymbol is not IMethodSymbol method) return;
                    var facts = new MethodFacts();
                    var scope = new Scope(method.OriginalDefinition, stateTypes, randomType);
                    foreach (var root in block.OperationBlocks)
                        Collect(root, facts, scope);
                    methods[method.OriginalDefinition] = facts;
                });

                start.RegisterCompilationEndAction(end =>
                {
                    var entries = ClientRunEntries(end.Compilation);
                    if (entries.Count == 0) return;
                    var stateParameters = StateParameters(methods.Values);
                    // Breadth-first from each entry: a method is reported once, for the first entry reaching it.
                    var reachedBy = new Dictionary<IMethodSymbol, string>(SymbolEqualityComparer.Default);
                    var queue = new Queue<IMethodSymbol>();
                    foreach (var (method, label) in entries)
                        if (!reachedBy.ContainsKey(method)) { reachedBy[method] = label; queue.Enqueue(method); }
                    while (queue.Count > 0)
                    {
                        var method = queue.Dequeue();
                        if (!methods.TryGetValue(method, out var facts)) continue;
                        foreach (var callee in facts.Callees)
                            if (!reachedBy.ContainsKey(callee)) { reachedBy[callee] = reachedBy[method]; queue.Enqueue(callee); }
                    }
                    foreach (var pair in reachedBy)
                    {
                        if (!methods.TryGetValue(pair.Key, out var facts)) continue;
                        foreach (var f in facts.Findings)
                        {
                            if (f.FromParameter != null && !stateParameters.Contains(f.FromParameter)) continue;
                            var args = f.Args.Concat(new[] { pair.Value }).ToArray();
                            end.ReportDiagnostic(f.RuleId switch
                            {
                                "SMORDER001" => Diagnostic.Create(PositionalOnUnordered, f.Location, args),
                                "SMORDER002" => Diagnostic.Create(UnorderedLoop, f.Location, args),
                                _ => Diagnostic.Create(OrderDependentBody, f.Location, args),
                            });
                        }
                    }
                });
            });
        }

        // Parameters some call hands state to — directly, or through a caller's parameter that is state.
        private static HashSet<IParameterSymbol> StateParameters(IEnumerable<MethodFacts> methods)
        {
            var flows = methods.SelectMany(m => m.Flows).ToList();
            var result = new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var flow in flows)
                {
                    var isState = flow.FromState || flow.FromParameter != null && result.Contains(flow.FromParameter);
                    if (isState && result.Add(flow.Target)) changed = true;
                }
            }
            return result;
        }

        // ---- Per method ----

        private sealed class Scope
        {
            public readonly IMethodSymbol Method;
            public readonly HashSet<ITypeSymbol> StateTypes;
            public readonly INamedTypeSymbol? RandomType;

            public Scope(IMethodSymbol method, HashSet<ITypeSymbol> stateTypes, INamedTypeSymbol? randomType)
            {
                Method = method;
                StateTypes = stateTypes;
                RandomType = randomType;
            }
        }

        private static void Collect(IOperation root, MethodFacts facts, Scope scope)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                switch (op)
                {
                    case IInvocationOperation inv:
                        facts.Callees.Add(inv.TargetMethod.OriginalDefinition);
                        CheckPositional(inv, facts, scope);
                        RecordFlows(inv, facts, scope);
                        break;
                    case IPropertyReferenceOperation prop when prop.Property.GetMethod != null:
                        facts.Callees.Add(prop.Property.GetMethod.OriginalDefinition);
                        break;
                    case IMethodReferenceOperation mref:
                        facts.Callees.Add(mref.Method.OriginalDefinition);
                        break;
                    case IForEachLoopOperation loop:
                        CheckLoop(loop, facts, scope);
                        break;
                }
            }
        }

        private enum Origin { None, State, Parameter }

        /// <summary>
        /// Where an unordered collection comes from. Only state can differ in order between client and
        /// server: a member of a state type (or of a type reachable from one), a local initialized from
        /// one, or a parameter of a helper (handed state by its caller). Method arguments of a service
        /// entry, configs and locals built in the method are the same on both sides.
        /// </summary>
        private static Origin OriginOf(IOperation op, Scope scope, out IParameterSymbol? parameter, int depth = 0)
        {
            parameter = null;
            op = Unwrap(op);
            // dict.Keys / dict.Values: the dictionary decides.
            if (op is IPropertyReferenceOperation view && view.Property.Name is "Keys" or "Values"
                && view.Instance?.Type != null && IsUnordered(view.Instance.Type))
                return OriginOf(view.Instance, scope, out parameter, depth);
            switch (op)
            {
                case IPropertyReferenceOperation prop:
                    return scope.StateTypes.Contains(prop.Property.ContainingType.OriginalDefinition) ? Origin.State : Origin.None;
                case IFieldReferenceOperation field:
                    return scope.StateTypes.Contains(field.Field.ContainingType.OriginalDefinition) ? Origin.State : Origin.None;
                case IParameterReferenceOperation p:
                    parameter = p.Parameter.OriginalDefinition;
                    return Origin.Parameter;
                case ILocalReferenceOperation local when depth < 2 && op.SemanticModel != null:
                    foreach (var reference in local.Local.DeclaringSyntaxReferences)
                    {
                        if (reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Initializer: { } init }) continue;
                        if (op.SemanticModel.GetOperation(init.Value) is { } value)
                            return OriginOf(value, scope, out parameter, depth + 1);
                    }
                    return Origin.None;
                default:
                    return Origin.None;
            }
        }

        private static Finding? StateFinding(IOperation collection, Scope scope, DiagnosticDescriptor rule, Location location, string[] args)
        {
            var origin = OriginOf(collection, scope, out var parameter);
            if (origin == Origin.None) return null;
            return new Finding { RuleId = rule.Id, Location = location, Args = args, FromParameter = parameter };
        }

        // Unordered collections handed to methods of this compilation: whether the callee's parameter
        // receives state, at the end of the compilation.
        private static void RecordFlows(IInvocationOperation inv, MethodFacts facts, Scope scope)
        {
            if (inv.TargetMethod.DeclaringSyntaxReferences.Length == 0) return;
            foreach (var arg in inv.Arguments)
            {
                if (arg.Parameter == null || arg.Value.Type == null || !IsUnordered(Unwrap(arg.Value).Type ?? arg.Value.Type)) continue;
                var origin = OriginOf(arg.Value, scope, out var parameter);
                if (origin == Origin.None) continue;
                facts.Flows.Add(new Flow
                {
                    Target = arg.Parameter.OriginalDefinition,
                    FromState = origin == Origin.State,
                    FromParameter = parameter,
                });
            }
        }

        private static void CheckPositional(IInvocationOperation inv, MethodFacts facts, Scope scope)
        {
            var method = inv.TargetMethod;
            if (!IsEnumerable(method.ContainingType)) return;
            // A floating-point sum rounds differently in another order.
            var floatingSum = method.Name is "Sum" or "Average" && IsFloating(NonNullable(inv.Type));
            if (!OrderSensitive.Contains(method.Name) && !floatingSum) return;
            var source = inv.Arguments.Length > 0 ? Unwrap(inv.Arguments[0].Value) : null;
            while (source is IInvocationOperation previous && IsEnumerable(previous.TargetMethod.ContainingType))
            {
                if (Ordering.Contains(previous.TargetMethod.Name)) return;
                if (!OrderPreserving.Contains(previous.TargetMethod.Name) || previous.Arguments.Length == 0) return;
                source = Unwrap(previous.Arguments[0].Value);
            }
            if (source?.Type == null || !IsUnordered(source.Type)) return;
            var finding = StateFinding(source, scope, PositionalOnUnordered, inv.Syntax.GetLocation(),
                new[] { method.Name, source.Syntax.ToString() });
            if (finding != null) facts.Findings.Add(finding);
        }

        private static void CheckLoop(IForEachLoopOperation loop, MethodFacts facts, Scope scope)
        {
            var collection = Unwrap(loop.Collection);
            if (collection is IInvocationOperation marker && marker.TargetMethod.Name == "Unordered"
                && marker.TargetMethod.ContainingType?.ToDisplayString() == "SharedMeta.Core.UnorderedExtensions")
            {
                var marked = marker.Arguments.Length > 0 ? Unwrap(marker.Arguments[0].Value) : null;
                // Same filter as the other rules: only a collection from state differs in order.
                if (marked == null || OriginOf(marked, scope, out var parameter) == Origin.None) return;
                var name = marked.Syntax.ToString();
                foreach (var (why, where) in OrderDependence(loop, scope.RandomType))
                    facts.Findings.Add(new Finding { RuleId = OrderDependentBody.Id, Location = where, Args = new[] { name, why }, FromParameter = parameter });
                return;
            }
            if (collection.Type == null || !IsUnordered(collection.Type)) return;
            var finding = StateFinding(collection, scope, UnorderedLoop, collection.Syntax.GetLocation(),
                new[] { collection.Syntax.ToString() });
            if (finding != null) facts.Findings.Add(finding);
        }

        // ---- State types ----

        /// <summary>Every type of the compilation's states and of what they hold, through serialized members.</summary>
        private static HashSet<ITypeSymbol> StateTypes(Compilation compilation)
        {
            var result = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            var sharedState = compilation.GetTypeByMetadataName("SharedMeta.Core.ISharedState");
            if (sharedState == null) return result;
            var queue = new Queue<ITypeSymbol>();
            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
                if (type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, sharedState)))
                    queue.Enqueue(type);
            while (queue.Count > 0)
            {
                var type = queue.Dequeue();
                if (type is IArrayTypeSymbol array) { queue.Enqueue(array.ElementType); continue; }
                if (type is not INamedTypeSymbol named) continue;
                if (named.IsGenericType && !named.IsDefinition)
                    foreach (var arg in named.TypeArguments) queue.Enqueue(arg);
                var def = named.OriginalDefinition;
                if (def.SpecialType != SpecialType.None || def.ContainingNamespace?.ToDisplayString().StartsWith("System") == true) continue;
                if (!result.Add(def)) continue;
                foreach (var member in StatePatchGenerator.MembersWithBases(named))
                {
                    if (member.IsStatic || StatePatchGenerator.FindIdAttribute(member) == null) continue;
                    var memberType = member switch { IPropertySymbol p => p.Type, IFieldSymbol f => f.Type, _ => null };
                    if (memberType != null) queue.Enqueue(memberType);
                }
            }
            return result;
        }

        // What in the body of a loop makes its result depend on the order of iteration.
        private static IEnumerable<(string Why, Location Where)> OrderDependence(IForEachLoopOperation loop, INamedTypeSymbol? randomType)
        {
            var body = loop.Body;
            foreach (var op in body.DescendantsAndSelf())
            {
                switch (op)
                {
                    // Not break / return: "the first match" of a unique key is order-independent, and
                    // .Unordered() is the author's statement that the match is unique.
                    case IInvocationOperation inv when randomType != null && IsRandom(inv.TargetMethod.ContainingType, randomType):
                        yield return ("it draws a random number in it", inv.Syntax.GetLocation());
                        break;
                    case ICompoundAssignmentOperation acc when IsFloating(acc.Target.Type) && !PerIteration(acc.Target, loop):
                        yield return ("it accumulates a floating-point value (the rounding follows the order)", acc.Syntax.GetLocation());
                        break;
                    case IInvocationOperation add when IsOrderedAppend(add) && !PerIteration(add.Instance, loop):
                        yield return ($"it appends to an ordered collection ({add.TargetMethod.Name})", add.Syntax.GetLocation());
                        break;
                }
            }
        }

        private static bool IsRandom(INamedTypeSymbol? type, INamedTypeSymbol randomType)
            => type != null && (SymbolEqualityComparer.Default.Equals(type, randomType)
                                || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, randomType)));

        private static bool IsFloating(ITypeSymbol? type)
            => type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;

        private static ITypeSymbol? NonNullable(ITypeSymbol? type)
            => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : type;

        private static bool IsOrderedAppend(IInvocationOperation inv)
        {
            if (inv.TargetMethod.Name is not ("Add" or "AddRange" or "Insert" or "Enqueue" or "Push")) return false;
            var def = inv.TargetMethod.ContainingType?.OriginalDefinition.ToDisplayString();
            return def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.Queue<T>"
                or "System.Collections.Generic.Stack<T>" or "SharedMeta.Core.Patch.PatchableList<T>"
                || inv.TargetMethod.ContainingType?.Name.EndsWith("PatchableList") == true;
        }

        /// <summary>
        /// The write stays within one iteration, so its result cannot depend on the order: it goes to
        /// a local declared in the loop body, or into the current element itself (a member chain
        /// rooted at the loop variable — <c>npc.Cooldown -= dt</c>, <c>npc.Buffs.Add(x)</c>), or into
        /// an object the body created or reached from the loop variable (<c>var p = kv.Value</c>).
        /// </summary>
        private static bool PerIteration(IOperation? target, IForEachLoopOperation loop, int depth = 0)
        {
            if (target == null) return false;
            var op = Unwrap(target);
            var throughMember = false;
            while (op is IMemberReferenceOperation { Instance: { } instance })
            {
                op = Unwrap(instance);
                throughMember = true;
            }
            if (op is IObjectCreationOperation) return true;
            if (op is not ILocalReferenceOperation local) return false;
            if (loop.Locals.Contains(local.Local, SymbolEqualityComparer.Default)) return true;

            var span = loop.Body.Syntax.Span;
            foreach (var reference in local.Local.DeclaringSyntaxReferences)
            {
                if (!span.Contains(reference.Span)) continue;
                // The local itself is per iteration; an object it points to is only if it came from the element.
                if (!throughMember) return true;
                if (depth < 2 && reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Initializer: { } init }
                    && op.SemanticModel?.GetOperation(init.Value) is { } value)
                    return PerIteration(value, loop, depth + 1);
                return false;
            }
            return false;
        }

        // ---- Types ----

        private static IOperation Unwrap(IOperation op)
        {
            while (op is IConversionOperation conv) op = conv.Operand;
            return op;
        }

        private static bool IsEnumerable(INamedTypeSymbol? type)
            => type?.ToDisplayString() == "System.Linq.Enumerable";

        private static bool IsUnordered(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || !named.IsGenericType && named.ContainingType == null) return false;
            var def = named.OriginalDefinition.ToDisplayString();
            // Interfaces too: a helper often takes IReadOnlyDictionary; where it came from decides.
            return def is "System.Collections.Generic.Dictionary<TKey, TValue>"
                or "System.Collections.Generic.HashSet<T>"
                or "System.Collections.Generic.Dictionary<TKey, TValue>.KeyCollection"
                or "System.Collections.Generic.Dictionary<TKey, TValue>.ValueCollection"
                or "System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>"
                or "System.Collections.Generic.IDictionary<TKey, TValue>"
                or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"
                or "System.Collections.Generic.ISet<T>"
                or "System.Collections.Generic.IReadOnlySet<T>";
        }

        // ---- Entries ----

        private static List<(IMethodSymbol Method, string Label)> ClientRunEntries(Compilation compilation)
        {
            var result = new List<(IMethodSymbol, string)>();
            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            {
                var impl = type.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaServiceImplAttribute");
                if (impl == null || impl.ConstructorArguments.Length == 0
                    || impl.ConstructorArguments[0].Value is not INamedTypeSymbol iface) continue;
                // The service surface: the interface, the interfaces it extends, and [MetaMethod]
                // methods declared on the impl.
                var surface = iface.GetMembers().OfType<IMethodSymbol>()
                    .Concat(iface.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()))
                    .Concat(SharedMeta.Generator.Utilities.ImplDeclaredMethods.SymbolsForService(iface, compilation));
                foreach (var m in surface)
                {
                    if (m.MethodKind != MethodKind.Ordinary) continue;
                    var body = m.ContainingType.TypeKind == TypeKind.Interface
                        ? type.FindImplementationForInterfaceMember(m) as IMethodSymbol
                        : m;
                    if (body == null) continue;
                    // A contract method carries its [MetaMethod] on the impl, not on the interface.
                    var mode = ModeOf(HasMetaMethod(m) || !HasMetaMethod(body) ? m : body);
                    if (mode == null) continue;
                    result.Add((body.OriginalDefinition, $"{iface.Name}.{m.Name}, {mode}"));
                }
            }
            return result;
        }

        private static bool HasMetaMethod(IMethodSymbol method)
            => method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaMethodAttribute");

        private static string? ModeOf(IMethodSymbol method)
        {
            var attr = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaMethodAttribute");
            var mode = 1; // a method without [MetaMethod] / Mode is Optimistic
            if (attr != null)
            {
                foreach (var arg in attr.NamedArguments)
                {
                    if (arg.Key == "Mode" && arg.Value.Value is int m) mode = m;
                    if ((arg.Key == "Query" || arg.Key == "Signal") && arg.Value.Value is true) return null;
                }
            }
            if (!ClientRunModes.Contains(mode)) return null;
            return mode switch { 1 => "Optimistic", 2 => "Server", _ => "CrossOptimistic" };
        }

        private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
        {
            foreach (var t in ns.GetTypeMembers())
            {
                yield return t;
                foreach (var nested in t.GetTypeMembers()) yield return nested;
            }
            foreach (var child in ns.GetNamespaceMembers())
                foreach (var t in AllTypes(child)) yield return t;
        }
    }
}
