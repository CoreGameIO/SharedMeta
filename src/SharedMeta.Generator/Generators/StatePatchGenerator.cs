using System.Text;
using System.Linq;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    public enum PatchFieldKind
    {
        Terminal,
        Collection,
        SubWrappable,
        // A member type with a project-supplied [PatchAdapter]: the wrapper hands out the adapter,
        // the member travels as one terminal.
        Adapted
    }

    /// <summary>A partial [PatchAdapter] class the generator completes (constructor, conversions).</summary>
    public class PatchAdapterCompletion
    {
        public string Namespace { get; set; } = "";
        /// <summary>Declaration header, e.g. <c>EnumArrayPatchAdapter&lt;TKey, TValue&gt;</c>.</summary>
        public string Declaration { get; set; } = "";
        public string SimpleName { get; set; } = "";
        /// <summary>The adapted type as seen inside the adapter (open form).</summary>
        public string AdaptedType { get; set; } = "";
        public string FullName { get; set; } = "";
    }

    public class PatchFieldInfo
    {
        public string Name { get; set; } = "";
        public int FieldId { get; set; }
        public string TypeFullName { get; set; } = "";
        public PatchFieldKind Kind { get; set; }
        public bool IsNullable { get; set; }
        // Collection
        public string? CollectionWrapperType { get; set; }
        public string? CollectionBaseType { get; set; }
        public string? ElementTypeFullName { get; set; }
        public string? KeyTypeFullName { get; set; }
        public string? ValueTypeFullName { get; set; }
        // Sub-wrappable
        public string? SubTypeName { get; set; }
        public string? SubTypeFullName { get; set; }
        // Tracked (backing-field approach)
        public bool IsTracked { get; set; }
        // Element sub-wrappable: a List<T> where T itself has [Id] properties
        // (so the element gets its own PatchWrapper). Phase 1 supports List<T> only.
        public bool IsElementSubWrappable { get; set; }
        public string? ElementSubTypeName { get; set; }
        // Adapted
        public string? AdapterTypeFullName { get; set; }
        /// <summary>The adapter has a constructor taking an <c>IPatchNodeOwner</c> (lazy node).</summary>
        public bool AdapterTakesOwner { get; set; }
    }

    public class PatchTypeInfo
    {
        public string TypeName { get; set; } = "";
        public string TypeFullName { get; set; } = "";
        public string Namespace { get; set; } = "";
        public List<PatchFieldInfo> Fields { get; set; } = new();
        /// <summary>
        /// Generated members that forward the rest of the type's public API to the raw object, so code
        /// written against the type compiles against its wrapper. Rendered at analysis time (they need
        /// symbols); one entry per member, without indentation.
        /// </summary>
        public List<string> Forwarders { get; set; } = new();
    }

    public class PatchGenerationInfo
    {
        public PatchTypeInfo RootType { get; set; } = null!;
        public List<PatchTypeInfo> SubTypes { get; set; } = new();
        public List<Diagnostic> Diagnostics { get; set; } = new();
        public List<PatchAdapterCompletion> Adapters { get; set; } = new();
        /// <summary>Wrapped type full name → wrapper class name (nested in the root wrapper).</summary>
        public Dictionary<string, string> WrapperNames { get; set; } = new();
        /// <summary>Source of <c>{State}CanonicalHash</c> (deep state checks), or null.</summary>
        public string? CanonicalHashSource { get; set; }
        /// <summary>
        /// Some service on the state can run under patch tracking (ServerPatch, force-patch, DeepDesync).
        /// Patch diagnostics (SMPATCH*) are reported only then: elsewhere no patch is ever built.
        /// </summary>
        public bool PatchTracked { get; set; }
    }

    /// <summary>
    /// Generates PatchWrapper and PatchApplier classes for ISharedState types.
    /// PatchWrapper tracks field-level changes via PatchNode tree.
    /// PatchApplier applies a PatchNode diff to state on the client.
    /// </summary>
    public static class StatePatchGenerator
    {
        // ============================
        // Analysis
        // ============================

        // Fully qualified, with nullable reference annotations: forwarders must keep `string?` parameters.
        internal static readonly SymbolDisplayFormat FqNullable = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        public static readonly DiagnosticDescriptor OpaqueMember = new(
            "SMPATCH001",
            "State member is opaque to patch tracking",
            "'{0}.{1}' has type '{2}', which patch tracking cannot see into ({3}); changes made inside it are not in the patch. Add [PatchAdapter] for the type, or replace it whole.",
            "SharedMeta.Patch",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UntrackedInPlace = new(
            "SMPATCH003",
            "In-place changes of a state member are not tracked",
            "'{0}.{1}': {2}. Changes made in place are not in the patch: assign a new value instead (x = …, x[k] = …), or use a type with [MemoryPackOrder] / [Key] / [Id] members, which gets a patch wrapper.",
            "SharedMeta.Patch",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        // Analysis state of one Analyze call. Analyze runs synchronously on one thread, so the
        // recursive helpers reach it without threading it through every signature.
        [System.ThreadStatic] private static AnalysisContext? _ctx;

        private sealed class AnalysisContext
        {
            public Compilation Compilation = null!;
            public PatchReadOnlyAnalysis ReadOnly = null!;
            public PatchGenerationInfo Info = null!;
            public readonly List<(PatchTypeInfo Info, INamedTypeSymbol Symbol)> Types = new();
            public readonly HashSet<string> Adapters = new();
        }

        public static PatchGenerationInfo? Analyze(INamedTypeSymbol stateSymbol, Compilation compilation)
        {
            var visited = new HashSet<string>();
            var subTypes = new List<PatchTypeInfo>();
            var result = new PatchGenerationInfo();
            var previous = _ctx;
            _ctx = new AnalysisContext
            {
                Compilation = compilation,
                ReadOnly = new PatchReadOnlyAnalysis(compilation),
                Info = result,
            };
            try
            {
                var rootInfo = AnalyzeType(stateSymbol, subTypes, visited);
                // An empty state still has a wrapper and an applier: the code of its services names them.
                if (rootInfo == null || rootInfo.Fields.Count == 0 && (stateSymbol.IsAbstract || stateSymbol.IsGenericType)) return null;

                result.RootType = rootInfo;
                result.SubTypes = subTypes;
                foreach (var (info, _) in _ctx.Types)
                    result.WrapperNames[info.TypeFullName] = info.TypeName + "PatchWrapper";
                // Second pass: forwarders need the full set of wrapped types (a parameter of a wrapped
                // type accepts its wrapper).
                foreach (var (info, symbol) in _ctx.Types)
                    if (info == rootInfo || subTypes.Contains(info))
                        info.Forwarders.AddRange(BuildForwarders(symbol, info, result.WrapperNames));
                return result;
            }
            finally
            {
                _ctx = previous;
            }
        }

        private static PatchTypeInfo? AnalyzeType(
            INamedTypeSymbol typeSymbol, List<PatchTypeInfo> subTypes, HashSet<string> visited)
        {
            var fullName = typeSymbol.ToDisplayString();
            if (visited.Contains(fullName)) return null;
            visited.Add(fullName);

            var info = new PatchTypeInfo
            {
                TypeName = GeneratedName(typeSymbol),
                TypeFullName = fullName,
                Namespace = typeSymbol.ContainingNamespace.ToDisplayString()
            };

            foreach (var member in MembersWithBases(typeSymbol).OfType<IPropertySymbol>())
            {
                if (!IsPatchedProperty(member)) continue;
                var fieldId = OrdinalOf(member)!.Value;
                var fieldInfo = AnalyzeField(member, fieldId, subTypes, visited);
                info.Fields.Add(fieldInfo);
            }

            // Also check private fields with [Tracked] attribute — these have generated public properties
            foreach (var member in MembersWithBases(typeSymbol).OfType<IFieldSymbol>())
            {
                if (!IsPatchedField(member)) continue;
                var fieldId = OrdinalOf(member)!.Value;

                if (SharedState(member.Type) is { } shared)
                    ReportUntracked(member, $"its generated property hands out {shared} raw");

                // Derive generated property name: _health → Health
                var propName = char.ToUpperInvariant(member.Name[1]) + member.Name.Substring(2);

                info.Fields.Add(new PatchFieldInfo
                {
                    Name = propName,
                    FieldId = fieldId,
                    TypeFullName = member.Type.ToDisplayString(),
                    Kind = PatchFieldKind.Terminal,
                    IsTracked = true // marks for ChangeTracker integration in PatchApplier
                });
            }

            _ctx?.Types.Add((info, typeSymbol));
            return info;
        }

        /// <summary>
        /// Members of the type and of its base classes, most derived first. Serialized members
        /// inherited from a base class are state like any other: skipping them lost every write to
        /// them. A property or field hidden by a derived member of the same name, and a method
        /// hidden by one with the same signature, are skipped.
        /// </summary>
        internal static IEnumerable<ISymbol> MembersWithBases(INamedTypeSymbol type)
        {
            var seen = new HashSet<string>();
            for (var t = type; t != null && t.SpecialType != SpecialType.System_Object && t.SpecialType != SpecialType.System_ValueType; t = t.BaseType)
            {
                foreach (var member in t.GetMembers())
                {
                    var key = member is IMethodSymbol m
                        ? m.Name + "(" + string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString())) + ")"
                        : member.Name;
                    if (seen.Add(key)) yield return member;
                }
            }
        }

        // ---- Adapters ----

        private static INamedTypeSymbol? FindAdapter(INamedTypeSymbol memberType)
        {
            const string attr = "SharedMeta.Core.PatchAdapterAttribute";
            INamedTypeSymbol? adapter = null;
            foreach (var a in memberType.OriginalDefinition.GetAttributes())
                if (a.AttributeClass?.ToDisplayString() == attr && a.ConstructorArguments.Length == 1)
                    adapter = a.ConstructorArguments[0].Value as INamedTypeSymbol;
            if (adapter == null && _ctx != null)
            {
                foreach (var a in _ctx.Compilation.Assembly.GetAttributes())
                {
                    if (a.AttributeClass?.ToDisplayString() != attr || a.ConstructorArguments.Length != 2) continue;
                    if (a.ConstructorArguments[0].Value is INamedTypeSymbol target
                        && SymbolEqualityComparer.Default.Equals(target.OriginalDefinition, memberType.OriginalDefinition))
                        adapter = a.ConstructorArguments[1].Value as INamedTypeSymbol;
                }
            }
            if (adapter == null) return null;

            var open = adapter.OriginalDefinition;
            if (_ctx != null) RecordAdapterCompletion(open);
            if (open.TypeParameters.Length == 0) return open;
            if (open.TypeParameters.Length != memberType.TypeArguments.Length) return null;
            return open.Construct(memberType.TypeArguments.ToArray());
        }

        private static void RecordAdapterCompletion(INamedTypeSymbol open)
        {
            var full = open.ToDisplayString();
            if (!_ctx!.Adapters.Add(full)) return;
            // Only a partial adapter declared in this compilation can be completed.
            if (!IsPartialInSource(open)) return;
            var baseAdapter = open.BaseType;
            while (baseAdapter != null && baseAdapter.OriginalDefinition.ToDisplayString() != "SharedMeta.Core.Patch.PatchAdapter<T>")
                baseAdapter = baseAdapter.BaseType;
            if (baseAdapter == null) return;

            var typeParams = open.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", open.TypeParameters.Select(t => t.Name)) + ">";
            _ctx.Info.Adapters.Add(new PatchAdapterCompletion
            {
                Namespace = open.ContainingNamespace.ToDisplayString(),
                SimpleName = open.Name,
                Declaration = open.Name + typeParams,
                AdaptedType = baseAdapter.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                FullName = full,
            });
        }

        private static bool IsPartialInSource(INamedTypeSymbol type)
            => type.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax c
                && c.Modifiers.Any(m => m.Text == "partial"));

        private static void ReportOpaque(IPropertySymbol prop, ITypeSymbol type, string why)
        {
            if (_ctx == null) return;
            var location = prop.Locations.FirstOrDefault() ?? Location.None;
            _ctx.Info.Diagnostics.Add(Diagnostic.Create(OpaqueMember, location,
                prop.ContainingType.Name, prop.Name, type.ToDisplayString(), why));
        }

        private static string? OpaqueReason(INamedTypeSymbol type)
        {
            foreach (var member in MembersWithBases(type))
            {
                if (member.IsStatic || member is not IPropertySymbol p) continue;
                if (p.IsIndexer && p.ReturnsByRef && p.DeclaredAccessibility == Accessibility.Public)
                    return "it hands out storage through a ref indexer";
                if (FindIdAttribute(p) == null || HasMemoryPackIgnore(p)) continue;
                if (p.SetMethod == null || p.SetMethod.DeclaredAccessibility != Accessibility.Public)
                    return $"serialized member '{p.Name}' has no public setter";
            }
            return null;
        }

        // ---- Forwarders ----

        // Members every wrapper declares itself; a state member with one of these names is not forwarded.
        private static readonly HashSet<string> WrapperOwnMembers = new()
        {
            "Raw", "IsTracking", "Node", "SetDirty", "MarkWholeForRawUse",
        };

        /// <summary>
        /// The rest of the type's public instance API, forwarded to the raw object so that code written
        /// against the type compiles against its wrapper:
        /// <list type="bullet">
        ///   <item>members that cannot change serialized state — not serialized ([MemoryPackIgnore] /
        ///     no order), or methods found read-only — forward as they are;</item>
        ///   <item>any other method marks the whole object first ([PatchFallback], reported at the call
        ///     site) — or is covered by a method the project declares on the partial wrapper.</item>
        /// </list>
        /// A parameter of a wrapped type that the method only reads also accepts the wrapper.
        /// </summary>
        private static IEnumerable<string> BuildForwarders(
            INamedTypeSymbol type, PatchTypeInfo info, Dictionary<string, string> wrapperNames)
        {
            var fieldNames = new HashSet<string>(info.Fields.Select(f => f.Name));
            var taken = new HashSet<string>(fieldNames.Concat(info.Fields.Select(f => "Set" + f.Name)));
            var wrapperName = info.TypeName + "PatchWrapper";
            var userDeclared = UserDeclaredWrapperMembers(wrapperName);

            foreach (var member in MembersWithBases(type))
            {
                if (member.IsStatic || member.IsImplicitlyDeclared) continue;
                if (member.DeclaredAccessibility != Accessibility.Public) continue;
                if (WrapperOwnMembers.Contains(member.Name) || taken.Contains(member.Name)) continue;

                if (member is IPropertySymbol prop && !prop.IsIndexer)
                {
                    if (userDeclared.Contains(prop.Name)) continue;
                    var text = ForwardProperty(prop);
                    if (text != null) { taken.Add(prop.Name); yield return text; }
                }
                else if (member is IMethodSymbol m && m.MethodKind == MethodKind.Ordinary && !m.IsGenericMethod && !m.IsOverride)
                {
                    var signatureKey = m.Name + "(" + string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString())) + ")";
                    if (userDeclared.Contains(m.Name) || userDeclared.Contains(signatureKey)) continue;
                    yield return ForwardMethod(m, wrapperNames);
                }
            }
        }

        // Members of the project's own partial part of a wrapper: those are not generated.
        private static HashSet<string> UserDeclaredWrapperMembers(string wrapperName)
        {
            var result = new HashSet<string>();
            if (_ctx == null) return result;
            foreach (var tree in _ctx.Compilation.SyntaxTrees)
            {
                foreach (var cls in tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>())
                {
                    if (cls.Identifier.Text != wrapperName) continue;
                    foreach (var mem in cls.Members)
                    {
                        switch (mem)
                        {
                            case Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax md:
                                result.Add(md.Identifier.Text);
                                break;
                            case Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pd:
                                result.Add(pd.Identifier.Text);
                                break;
                        }
                    }
                }
            }
            return result;
        }

        private static string? ForwardProperty(IPropertySymbol prop)
        {
            if (prop.ReturnsByRef || prop.GetMethod == null) return null;
            var type = prop.Type.ToDisplayString(FqNullable);
            bool serialized = FindIdAttribute(prop) != null && !HasMemoryPackIgnore(prop);
            bool isAuto = prop.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pd
                && pd.AccessorList != null && pd.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null));

            // A computed getter that hands out serialized state lets the caller write past the wrapper.
            bool getterSafe = isAuto && !serialized
                || PatchReadOnlyAnalysis.IsImmutable(prop.Type)
                || _ctx != null && _ctx.ReadOnly.IsReadOnly(prop.GetMethod, -1);
            var sb = new StringBuilder();
            if (!getterSafe)
                sb.Append("[global::SharedMeta.Core.PatchFallback(\"getter hands out state the wrapper cannot track\")] ");
            sb.Append($"public {type} {prop.Name}");
            bool hasSetter = prop.SetMethod != null && prop.SetMethod.DeclaredAccessibility == Accessibility.Public;
            if (!hasSetter)
            {
                sb.Append(getterSafe ? $" => _state.{prop.Name};" : $" {{ get {{ MarkWholeForRawUse(); return _state.{prop.Name}; }} }}");
                return sb.ToString();
            }
            var get = getterSafe ? $"get => _state.{prop.Name};" : $"get {{ MarkWholeForRawUse(); return _state.{prop.Name}; }}";
            // Not serialized: a write changes nothing a patch carries. Serialized members with a
            // public setter are fields of the wrapper, never forwarded.
            sb.Append($" {{ {get} set => _state.{prop.Name} = value; }}");
            return sb.ToString();
        }

        private static string ForwardMethod(IMethodSymbol m, Dictionary<string, string> wrapperNames)
        {
            bool readOnly = _ctx != null && _ctx.ReadOnly.IsReadOnly(m, -1);
            var parameters = new List<string>();
            var arguments = new List<string>();
            foreach (var p in m.Parameters)
            {
                var mod = p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    _ => p.IsParams ? "params " : "",
                };
                var pType = p.Type.ToDisplayString(FqNullable);
                var arg = p.Name;
                // A parameter of a wrapped type the method only reads takes the wrapper as well
                // (its raw → wrapper conversion keeps raw callers compiling), and is passed on unmarked.
                if (p.RefKind == RefKind.None && !p.IsParams
                    && wrapperNames.TryGetValue(StripNullable(p.Type).ToDisplayString(), out var pw)
                    && _ctx != null && _ctx.ReadOnly.IsReadOnly(m, p.Ordinal))
                {
                    var nullable = p.Type.NullableAnnotation == NullableAnnotation.Annotated ? "?" : "";
                    pType = pw + nullable;
                    arg = nullable.Length > 0 ? $"{p.Name}?.Raw" : $"{p.Name}.Raw";
                }
                var def = p.HasExplicitDefaultValue ? " = " + FormatDefault(p) : "";
                parameters.Add($"{mod}{pType} @{p.Name}{def}");
                arguments.Add((p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" }) + "@" + arg);
            }
            var ret = m.ReturnsVoid ? "void" : m.ReturnType.ToDisplayString(FqNullable);
            var call = $"_state.{m.Name}({string.Join(", ", arguments)})";
            var body = m.ReturnsVoid ? call + ";" : "return " + call + ";";
            var attr = readOnly ? "" : $"[global::SharedMeta.Core.PatchFallback(\"{m.ContainingType.Name}.{m.Name} may write state the wrapper cannot follow; the object travels whole\")] ";
            var mark = readOnly ? "" : "MarkWholeForRawUse(); ";
            return $"{attr}public {ret} {m.Name}({string.Join(", ", parameters)}) {{ {mark}{body} }}";
        }

        private static string FormatDefault(IParameterSymbol p)
        {
            var v = p.ExplicitDefaultValue;
            if (v == null) return "default";
            if (p.Type.TypeKind == TypeKind.Enum)
                return $"({p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){System.Convert.ToInt64(v)}";
            return v switch
            {
                string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                bool b => b ? "true" : "false",
                char c => "'" + c + "'",
                float f => f.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f",
                double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "d",
                decimal dm => dm.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m",
                long l => l + "L",
                ulong ul => ul + "UL",
                uint ui => ui + "U",
                _ => System.Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "default",
            };
        }

        private static PatchFieldInfo AnalyzeField(
            IPropertySymbol prop, int fieldId, List<PatchTypeInfo> subTypes, HashSet<string> visited)
        {
            var propType = prop.Type;
            var field = new PatchFieldInfo
            {
                Name = prop.Name,
                FieldId = fieldId,
                TypeFullName = propType.ToDisplayString()
            };

            // Determine nullability and strip nullable wrapper
            var nonNullType = propType;
            if (propType is INamedTypeSymbol nullableVT &&
                nullableVT.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                field.IsNullable = true;
                nonNullType = nullableVT.TypeArguments[0];
            }
            else if (propType.NullableAnnotation == NullableAnnotation.Annotated)
            {
                field.IsNullable = true;
                // For reference types, the nullable annotation is part of the symbol's
                // display string (`Card?` vs `Card`). When the same nested type appears
                // both as `Card?` and `Card` in different parents, our dedupe logic
                // (keyed on full type name) would treat them as two distinct types and
                // emit two competing PatchWrappers in the same nested scope. Strip the
                // annotation here so all downstream logic sees one canonical type.
                nonNullType = nonNullType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            }

            // Array (but not byte[])
            if (nonNullType is IArrayTypeSymbol arrayType)
            {
                if (arrayType.ElementType.SpecialType == SpecialType.System_Byte)
                {
                    field.Kind = PatchFieldKind.Terminal;
                    return field;
                }
                field.Kind = PatchFieldKind.Collection;
                field.CollectionWrapperType = "PatchableArray";
                field.CollectionBaseType = arrayType.ElementType.ToDisplayString() + "[]";
                field.ElementTypeFullName = arrayType.ElementType.ToDisplayString();
                var arrayElem = StripNullable(arrayType.ElementType);
                TryMakeElementSubWrappable(prop, field, arrayElem, subTypes, visited);
                CheckRawElements(prop, field, arrayElem);
                // Sub-type lookups key on the canonical (unannotated) name.
                if (field.IsElementSubWrappable) field.ElementTypeFullName = arrayElem.ToDisplayString();
                return field;
            }

            if (nonNullType is INamedTypeSymbol named)
            {
                var origDef = named.OriginalDefinition.ToDisplayString();

                if (origDef == "System.Collections.Generic.List<T>")
                {
                    field.Kind = PatchFieldKind.Collection;
                    field.CollectionWrapperType = "PatchableList";
                    // Normalize the element type's nullable annotation (see notes on the
                    // reference-type branch above) so List<Card?> and List<Card> resolve
                    // to the same canonical CardPatchWrapper.
                    var elemTypeArg = named.TypeArguments[0];
                    if (elemTypeArg.NullableAnnotation == NullableAnnotation.Annotated)
                        elemTypeArg = elemTypeArg.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                    field.CollectionBaseType = $"System.Collections.Generic.List<{elemTypeArg.ToDisplayString()}>";
                    field.ElementTypeFullName = elemTypeArg.ToDisplayString();

                    // Element sub-wrappable: if the element type itself has [Id]/[MemoryPackOrder]/[Key]
                    // properties, we generate a specialized PatchableList that wraps each element in its
                    // own PatchWrapper. Mutations through the wrapper write into a per-element subtree.
                    TryMakeElementSubWrappable(prop, field, elemTypeArg, subTypes, visited);
                    CheckRawElements(prop, field, elemTypeArg);
                    return field;
                }

                if (origDef == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    field.Kind = PatchFieldKind.Collection;
                    field.CollectionWrapperType = "PatchableDictionary";
                    field.CollectionBaseType = $"System.Collections.Generic.Dictionary<{named.TypeArguments[0].ToDisplayString()}, {named.TypeArguments[1].ToDisplayString()}>";
                    field.KeyTypeFullName = named.TypeArguments[0].ToDisplayString();
                    field.ValueTypeFullName = named.TypeArguments[1].ToDisplayString();
                    // A value type with its own PatchWrapper: the generated dictionary hands out
                    // wrappers, so a write into a value reaches the patch under the entry's key.
                    var valueType = StripNullable(named.TypeArguments[1]);
                    TryMakeElementSubWrappable(prop, field, valueType, subTypes, visited);
                    if (field.IsElementSubWrappable) field.ElementTypeFullName = valueType.ToDisplayString();
                    CheckRawElements(prop, field, valueType);
                    return field;
                }

                if (origDef == "System.Collections.Generic.HashSet<T>")
                {
                    field.Kind = PatchFieldKind.Collection;
                    field.CollectionWrapperType = "PatchableHashSet";
                    field.CollectionBaseType = $"System.Collections.Generic.HashSet<{named.TypeArguments[0].ToDisplayString()}>";
                    field.ElementTypeFullName = named.TypeArguments[0].ToDisplayString();
                    CheckRawElements(prop, field, named.TypeArguments[0]);
                    return field;
                }

                if (IsMutableCollection(named))
                {
                    ReportUntracked(prop, $"its type '{named.ToDisplayString()}' is a collection patch tracking has no wrapper for, so it is handed out raw");
                    field.Kind = PatchFieldKind.Terminal;
                    return field;
                }

                if (!named.IsValueType && named.SpecialType != SpecialType.System_String)
                {
                    var adapter = FindAdapter(named);
                    if (adapter != null)
                    {
                        field.Kind = PatchFieldKind.Adapted;
                        field.AdapterTypeFullName = adapter.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        // A partial adapter gets the owner constructor generated; a hand-written one may declare it.
                        field.AdapterTakesOwner = IsPartialInSource(adapter.OriginalDefinition)
                            || adapter.Constructors.Any(c => c.Parameters.Length == 4 && c.Parameters[1].Type.Name == "IPatchNodeOwner");
                        return field;
                    }
                    var why = OpaqueReason(named);
                    if (why != null)
                    {
                        ReportOpaque(prop, named, why);
                        field.Kind = PatchFieldKind.Terminal;
                        return field;
                    }
                }

                // Value types → terminal
                if (named.IsValueType)
                {
                    var shared = SharedReferenceMember(named);
                    if (shared != null)
                        ReportUntracked(prop, $"struct '{named.ToDisplayString()}' holds '{shared}', a mutable reference that every copy shares");
                    field.Kind = PatchFieldKind.Terminal;
                    return field;
                }

                // String → terminal
                if (named.SpecialType == SpecialType.System_String)
                {
                    field.Kind = PatchFieldKind.Terminal;
                    return field;
                }

                // Check for [Id] properties → sub-wrappable
                if (HasIdProperties(named))
                {
                    field.Kind = PatchFieldKind.SubWrappable;
                    field.SubTypeName = GeneratedName(named);
                    field.SubTypeFullName = named.ToDisplayString();
                    // Recursively analyze sub-type
                    var subInfo = AnalyzeType(named, subTypes, visited);
                    if (subInfo != null && subInfo.Fields.Count > 0)
                        subTypes.Add(subInfo);
                    return field;
                }

                if (named.TypeKind == TypeKind.Interface || named.IsAbstract)
                    ReportUntracked(prop, $"its type '{named.ToDisplayString()}' is {(named.TypeKind == TypeKind.Interface ? "an interface" : "abstract")} with no serialized members of its own, so the object is handed out without a patch wrapper");
            }

            field.Kind = PatchFieldKind.Terminal;
            return field;
        }

        /// <summary>
        /// A collection whose elements are handed out raw although code can change them in place:
        /// elements that are collections themselves, abstract / interface elements, structs sharing a
        /// mutable reference. Writing <c>x[k].Add(…)</c> changes the server's state only.
        /// </summary>
        private static void CheckRawElements(IPropertySymbol prop, PatchFieldInfo field, ITypeSymbol element)
        {
            if (field.IsElementSubWrappable) return;
            element = StripNullable(element);
            if (element is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                element = nullable.TypeArguments[0];
            if (element.SpecialType == SpecialType.System_String) return;

            string? why = null;
            if (IsMutableCollection(element))
                why = $"its elements are collections ('{element.ToDisplayString()}')";
            else if (element.TypeKind == TypeKind.Interface || element.TypeKind == TypeKind.Class && element.IsAbstract)
                why = $"its elements are '{element.ToDisplayString()}' ({(element.TypeKind == TypeKind.Interface ? "an interface" : "abstract")}), handed out without a patch wrapper";
            else if (element.IsValueType && element is INamedTypeSymbol s && SharedReferenceMember(s) is { } shared)
                why = $"its elements are struct '{element.ToDisplayString()}', which holds '{shared}', a mutable reference that every copy shares";
            if (why != null) ReportUntracked(prop, why);
        }

        private static bool IsMutableCollection(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol) return true;
            if (type is not INamedTypeSymbol named || !named.IsGenericType) return false;
            return named.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.List<T>"
                or "System.Collections.Generic.Dictionary<TKey, TValue>"
                or "System.Collections.Generic.HashSet<T>"
                or "System.Collections.Generic.SortedDictionary<TKey, TValue>"
                or "System.Collections.Generic.Queue<T>"
                or "System.Collections.Generic.Stack<T>";
        }

        // A serialized member of a struct whose value is a mutable reference — a collection or an
        // object with its own serialized members: a copy of the struct still writes into it.
        private static string? SharedReferenceMember(INamedTypeSymbol type)
        {
            if (type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum) return null;
            if (type.ContainingNamespace?.ToDisplayString().StartsWith("System") == true) return null;
            foreach (var member in MembersWithBases(type))
            {
                if (member.IsStatic || FindIdAttribute(member) == null || HasMemoryPackIgnore(member)) continue;
                var memberType = member switch { IPropertySymbol p => p.Type, IFieldSymbol f => f.Type, _ => null };
                if (memberType == null || memberType.IsValueType || memberType.SpecialType == SpecialType.System_String) continue;
                if (IsMutableCollection(memberType)
                    || memberType is INamedTypeSymbol n && n.TypeKind == TypeKind.Class && MembersWithBases(n).Any(m => !m.IsStatic && FindIdAttribute(m) != null))
                    return member.Name;
            }
            return null;
        }

        private static void ReportUntracked(ISymbol member, string why)
        {
            if (_ctx == null) return;
            var location = member.Locations.FirstOrDefault() ?? Location.None;
            _ctx.Info.Diagnostics.Add(Diagnostic.Create(UntrackedInPlace, location, member.ContainingType.Name, member.Name, why));
        }

        // What code holding a value of this type could change in place, or null when a write needs an
        // assignment.
        private static string? SharedState(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }) return null;
            if (IsMutableCollection(type)) return $"the collection '{type.ToDisplayString()}'";
            if (type is not INamedTypeSymbol named || named.SpecialType == SpecialType.System_String) return null;
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return SharedState(named.TypeArguments[0]);
            if (named.IsValueType)
                return SharedReferenceMember(named) is { } member
                    ? $"struct '{named.ToDisplayString()}' with '{member}', a mutable reference that every copy shares,"
                    : null;
            return named.TypeKind is TypeKind.Class or TypeKind.Interface ? $"the object '{named.ToDisplayString()}'" : null;
        }

        /// <summary>
        /// Find a serialization ordinal attribute on a property.
        /// Checks (in order): Orleans [Id(n)], MessagePack [Key(n)], MemoryPack [MemoryPackOrder(n)].
        /// A MessagePack key that is a name is no ordinal: a patch addresses members by number.
        /// </summary>
        internal static AttributeData? FindIdAttribute(ISymbol symbol)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                var name = attr.AttributeClass?.Name;
                var ns = attr.AttributeClass?.ContainingNamespace.ToDisplayString();
                var isOrdinal = name == "IdAttribute" && ns == "Orleans"
                                || name == "KeyAttribute" && ns == "MessagePack"
                                || name == "MemoryPackOrderAttribute" && ns == "MemoryPack";

                // The name goes first: TypedConstant.Value throws for an array argument, and the
                // compiler itself puts such an attribute, Nullable(byte[]), on members read from metadata.
                if (isOrdinal && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int or uint)
                    return attr;
            }
            return null;
        }

        /// <summary>The number of a serialized member; null when it has none.</summary>
        internal static int? OrdinalOf(ISymbol member) => FindIdAttribute(member)?.ConstructorArguments[0].Value switch
        {
            int i => i,
            uint u => (int)u,
            _ => null,
        };

        // Tells the projects that reference the state that its wrapper follows nothing.
        private const string NoFieldsMarker = "__NoFields";

        /// <summary>
        /// Whether the state has a member a patch can address. For a state from another assembly its
        /// wrapper is asked for, its private [Tracked] fields are not visible from here.
        /// </summary>
        internal static bool HasPatchedMembers(INamedTypeSymbol state, Compilation compilation)
        {
            if (MembersWithBases(state).Any(IsPatchedProperty) || MembersWithBases(state).Any(IsPatchedField)) return true;
            var ns = state.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
            return compilation.GetTypeByMetadataName(ns + GeneratedName(state) + "PatchWrapper") is { } wrapper
                   && wrapper.GetMembers(NoFieldsMarker).IsEmpty;
        }

        /// <summary>The type has data members, and none of them has a number.</summary>
        internal static bool LacksOrdinals(INamedTypeSymbol type)
        {
            var data = MembersWithBases(type).Where(m => !m.IsStatic && !CanonicalHashGenerator.IsNotSerialized(m) && m
                is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsIndexer: false, GetMethod: not null, SetMethod: not null }
                or IFieldSymbol { DeclaredAccessibility: Accessibility.Public, IsReadOnly: false, IsConst: false }).ToList();
            return data.Count > 0 && data.All(m => OrdinalOf(m) == null);
        }

        private static bool IsPatchedProperty(ISymbol member)
            => member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsStatic: false, GetMethod: not null, SetMethod: not null }
               && OrdinalOf(member) != null && !HasMemoryPackIgnore(member);

        private static bool IsPatchedField(ISymbol member)
            => member is IFieldSymbol { DeclaredAccessibility: Accessibility.Private, IsStatic: false } field
               && field.Name.Length > 1 && field.Name[0] == '_'
               && OrdinalOf(member) != null
               && field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.TrackedAttribute");

        internal static bool HasMemoryPackIgnore(ISymbol prop)
        {
            return prop.GetAttributes().Any(a =>
                a.AttributeClass?.Name == "MemoryPackIgnoreAttribute");
        }

        /// <summary>
        /// Identifier stem for the generated wrapper / applier / schema of a type. A generic type
        /// contributes its type arguments (<c>EnumArray&lt;ResourceId, long&gt;</c> →
        /// <c>EnumArrayOfResourceIdAndInt64</c>): two closings of one generic type in the same
        /// state are distinct types and need distinct generated classes.
        /// </summary>
        internal static string GeneratedName(ITypeSymbol type)
        {
            switch (type)
            {
                case IArrayTypeSymbol array:
                    return "ArrayOf" + GeneratedName(array.ElementType);
                case INamedTypeSymbol named when named.IsGenericType:
                    var args = new List<string>(named.TypeArguments.Length);
                    foreach (var arg in named.TypeArguments)
                        args.Add(GeneratedName(arg));
                    return named.Name + "Of" + string.Join("And", args);
                default:
                    return type.Name.Length > 0 ? type.Name : "T";
            }
        }

        private static ITypeSymbol StripNullable(ITypeSymbol type)
            => type.NullableAnnotation == NullableAnnotation.Annotated && !type.IsValueType
                ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                : type;

        // An element (list / array element, dictionary value) of a reference type with its own
        // [Id] / [Key] / [MemoryPackOrder] members gets a PatchWrapper; the collection then hands
        // out wrappers instead of raw elements.
        private static void TryMakeElementSubWrappable(
            IPropertySymbol prop, PatchFieldInfo field, ITypeSymbol elementTypeSymbol, List<PatchTypeInfo> subTypes, HashSet<string> visited)
        {
            if (elementTypeSymbol is not INamedTypeSymbol elementType
                || elementType.IsValueType
                || elementType.SpecialType == SpecialType.System_String)
                return;
            if (!HasIdProperties(elementType))
            {
                var why = OpaqueReason(elementType);
                if (why != null) ReportOpaque(prop, elementType, "its elements: " + why);
                return;
            }

            field.IsElementSubWrappable = true;
            field.ElementSubTypeName = GeneratedName(elementType);
            // Recursively analyze the element type so its PatchTypeInfo exists when the
            // specialized collection class is generated.
            var elemInfo = AnalyzeType(elementType, subTypes, visited);
            if (elemInfo != null && elemInfo.Fields.Count > 0)
                subTypes.Add(elemInfo);
        }

        private static bool HasIdProperties(INamedTypeSymbol type)
        {
            if (IsOpaque(type)) return false;
            return MembersWithBases(type).OfType<IPropertySymbol>().Any(p =>
                p.DeclaredAccessibility == Accessibility.Public &&
                !p.IsStatic &&
                p.GetMethod != null && p.SetMethod != null &&
                FindIdAttribute(p) != null &&
                !HasMemoryPackIgnore(p));
        }

        /// <summary>
        /// A type whose serialized members cannot all be written from outside — a serialized
        /// property with a non-public setter, or a ref-returning indexer that hands out storage.
        /// A generated wrapper could neither assign those members nor see writes made through
        /// the ref, so such a type is never wrapped: it is a terminal, or goes through a
        /// project-supplied [PatchAdapter].
        /// </summary>
        internal static bool IsOpaque(INamedTypeSymbol type)
        {
            foreach (var member in MembersWithBases(type))
            {
                if (member.IsStatic || member is not IPropertySymbol p) continue;
                if (p.IsIndexer && p.ReturnsByRef && p.DeclaredAccessibility == Accessibility.Public)
                    return true;
                if (FindIdAttribute(p) == null || HasMemoryPackIgnore(p)) continue;
                if (p.SetMethod == null || p.SetMethod.DeclaredAccessibility != Accessibility.Public)
                    return true;
            }
            return false;
        }

        // ============================
        // Code Generation
        // ============================

        public static string? Generate(PatchGenerationInfo info)
        {
            var sb = new StringBuilder();

            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#pragma warning disable CS8602 // Dereference of a possibly null reference");
            sb.AppendLine("#pragma warning disable CS1522 // Empty switch block: a type without members");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using SharedMeta.Core;");
            sb.AppendLine("using SharedMeta.Core.Patch;");
            sb.AppendLine();

            // Add usings for sub-type namespaces if different from root
            var targetNs = info.RootType.Namespace;
            var extraNamespaces = info.SubTypes
                .Select(s => s.Namespace)
                .Where(ns => ns != targetNs)
                .Distinct()
                .OrderBy(ns => ns);
            foreach (var ns in extraNamespaces)
                sb.AppendLine($"using {ns};");

            sb.AppendLine($"namespace {targetNs}");
            sb.AppendLine("{");

            // Generate root wrapper (sub-wrappers are nested inside)
            GenerateWrapper(sb, info.RootType, info.SubTypes, "    ");

            sb.AppendLine();

            // Generate root applier (sub-appliers are private methods)
            GenerateApplier(sb, info.RootType, info.SubTypes, "    ");

            sb.AppendLine("}");
            return sb.ToString();
        }

        // ---- Wrapper Generation ----

        /// <summary>
        /// The root wrapper, with every other wrapper of this state and every element collection
        /// class nested directly inside it, once each. A type reached along two paths (the same
        /// sub-object under two parents) gets ONE wrapper: code that takes that type — a helper, a
        /// method parameter — can then take its wrapper whatever path it came from.
        /// </summary>
        private static void GenerateWrapper(
            StringBuilder sb, PatchTypeInfo typeInfo, List<PatchTypeInfo> subTypes, string indent)
        {
            var ii = indent + "    ";
            GenerateWrapperClass(sb, typeInfo, indent, close: false);

            var allTypes = new List<PatchTypeInfo> { typeInfo };
            allTypes.AddRange(subTypes);

            var generatedWrappers = new HashSet<string> { typeInfo.TypeFullName };
            foreach (var sub in subTypes)
            {
                if (!generatedWrappers.Add(sub.TypeFullName)) continue;
                sb.AppendLine();
                GenerateWrapperClass(sb, sub, ii, close: true);
            }

            var generatedCollectionClasses = new HashSet<string>();
            foreach (var owner in allTypes)
            {
                foreach (var field in owner.Fields.Where(f => f.IsElementSubWrappable))
                {
                    if (field.ElementTypeFullName == null) continue;
                    if (!generatedCollectionClasses.Add(field.CollectionWrapperType + ":" + field.ElementTypeFullName))
                        continue;
                    var elemInfo = subTypes.FirstOrDefault(s => s.TypeFullName == field.ElementTypeFullName);
                    if (elemInfo == null) continue;

                    sb.AppendLine();
                    switch (field.CollectionWrapperType)
                    {
                        case "PatchableList": GenerateElementListClass(sb, field, elemInfo, ii); break;
                        case "PatchableDictionary": GenerateElementDictionaryClass(sb, field, ii); break;
                        case "PatchableArray": GenerateElementArrayClass(sb, field, ii); break;
                    }
                }
            }

            sb.AppendLine($"{indent}}}");
        }

        private static void GenerateWrapperClass(StringBuilder sb, PatchTypeInfo typeInfo, string indent, bool close)
        {
            var wrapperName = typeInfo.TypeName + "PatchWrapper";
            var stateType = typeInfo.TypeFullName;
            var ii = indent + "    "; // inner indent

            sb.AppendLine($"{indent}/// <summary>");
            sb.AppendLine($"{indent}/// Patch-tracking wrapper for {typeInfo.TypeName}. Partial: a project may declare members");
            sb.AppendLine($"{indent}/// here (a tracked version of a method); the generator then does not emit its own.");
            sb.AppendLine($"{indent}/// </summary>");
            sb.AppendLine($"{indent}public partial class {wrapperName} : SharedMeta.Core.Patch.IPatchWrapper, SharedMeta.Core.Patch.IPatchRawView, SharedMeta.Core.Patch.IPatchNodeOwner");
            sb.AppendLine($"{indent}{{");

            // Fields
            if (typeInfo.Fields.Count == 0)
            {
                sb.AppendLine($"{ii}[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]");
                sb.AppendLine($"{ii}public const bool {NoFieldsMarker} = true;");
            }
            sb.AppendLine($"{ii}private readonly {stateType} _state;");
            sb.AppendLine($"{ii}private PatchNode? _node;");
            sb.AppendLine($"{ii}private readonly SharedMeta.Core.Patch.IPatchNodeOwner? _owner;");
            sb.AppendLine($"{ii}private readonly long _ownerField;");
            sb.AppendLine($"{ii}private readonly IMetaSerializer _serializer;");
            sb.AppendLine();

            // Constructors: with a node (root, list element) or lazily under an owner.
            sb.AppendLine($"{ii}public {wrapperName}({stateType} state, PatchNode? node, IMetaSerializer serializer)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    _state = state;");
            sb.AppendLine($"{ii}    _node = node;");
            sb.AppendLine($"{ii}    _serializer = serializer;");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>Member <paramref name=\"ownerField\"/> of the object <paramref name=\"owner\"/> wraps; the node is created on the first write.</summary>");
            sb.AppendLine($"{ii}public {wrapperName}({stateType} state, SharedMeta.Core.Patch.IPatchNodeOwner? owner, long ownerField, IMetaSerializer serializer)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    _state = state;");
            sb.AppendLine($"{ii}    _owner = owner;");
            sb.AppendLine($"{ii}    _ownerField = ownerField;");
            sb.AppendLine($"{ii}    _serializer = serializer;");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();

            // Node resolution: reads create no nodes; the first write does, if the object is still
            // where this wrapper found it (a wrapper of a replaced object records nothing).
            sb.AppendLine($"{ii}/// <summary>The node kept for this object (set by a subclass that resolves it itself).</summary>");
            sb.AppendLine($"{ii}protected PatchNode? __NodeCache {{ get => _node; set => _node = value; }}");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>This object's node, created on demand; null when untracked or no longer in the state.</summary>");
            sb.AppendLine($"{ii}protected virtual PatchNode? __ResolveNode()");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (_node != null && !_node.Orphaned) return _node;");
            sb.AppendLine($"{ii}    if (_owner == null) return _node;");
            sb.AppendLine($"{ii}    if (!_owner.Holds(_ownerField, _state)) return null;");
            sb.AppendLine($"{ii}    return _node = _owner.ResolveNode()?.GetOrCreateFieldChild(_ownerField);");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();
            sb.AppendLine($"{ii}PatchNode? SharedMeta.Core.Patch.IPatchNodeOwner.ResolveNode() => __ResolveNode();");
            sb.AppendLine();
            sb.AppendLine($"{ii}bool SharedMeta.Core.Patch.IPatchNodeOwner.Holds(long fieldId, object? value)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    switch (fieldId)");
            sb.AppendLine($"{ii}    {{");
            foreach (var f in typeInfo.Fields.Where(f => f.Kind != PatchFieldKind.Terminal))
                sb.AppendLine($"{ii}        case {f.FieldId}: return ReferenceEquals(_state.{f.Name}, value);");
            sb.AppendLine($"{ii}        default: return false;");
            sb.AppendLine($"{ii}    }}");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();

            // raw → wrapper: an untracked proxy (no node). Lets code that builds a fresh object hand it
            // where a wrapper is expected; such an object reaches the patch through the member it is
            // stored into. NotNullIfNotNull takes a string literal: nameof(parameter) in an attribute
            // on the same method needs C# 11.
            sb.AppendLine($"{ii}[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"state\")]");
            sb.AppendLine($"{ii}public static implicit operator {wrapperName}?({stateType}? state)");
            sb.AppendLine($"{ii}    => state == null ? null : new {wrapperName}(state, null, null!);");
            sb.AppendLine();

            // wrapper → raw: code the generator cannot follow gets the raw object, and every serialized
            // field of it travels whole (final values, serialized at Prune). Reported at the call site.
            sb.AppendLine($"{ii}[global::SharedMeta.Core.PatchFallback(\"raw {typeInfo.TypeName} handed to code patch tracking cannot follow; the object travels whole\")]");
            sb.AppendLine($"{ii}[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"wrapper\")]");
            sb.AppendLine($"{ii}public static implicit operator {stateType}?({wrapperName}? wrapper)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (wrapper == null) return null;");
            sb.AppendLine($"{ii}    wrapper.MarkWholeForRawUse();");
            sb.AppendLine($"{ii}    return wrapper._state;");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();

            // Raw, IsTracking, SetDirty
            sb.AppendLine($"{ii}/// <summary>Access the underlying {typeInfo.TypeName} directly (writes through it are not tracked).</summary>");
            sb.AppendLine($"{ii}public {stateType} Raw => _state;");
            sb.AppendLine($"{ii}object? SharedMeta.Core.Patch.IPatchRawView.RawObject => _state;");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>True when patch tracking is active.</summary>");
            sb.AppendLine($"{ii}public bool IsTracking => _serializer != null && (_node != null || _owner != null || __ResolvesItself);");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>A subclass resolves the node itself (an element of a dictionary or array).</summary>");
            sb.AppendLine($"{ii}protected virtual bool __ResolvesItself => false;");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>The underlying PatchNode tree (for CRC computation in deep desync detection).</summary>");
            sb.AppendLine($"{ii}public PatchNode? Node => __ResolveNode();");
            sb.AppendLine();
            // Field by field, final values: a terminal on this node would be ignored where it is the
            // root or a list element, and a snapshot taken now would miss writes made after it.
            sb.AppendLine($"{ii}/// <summary>Mark the entire {typeInfo.TypeName} as dirty: every field travels whole, as it is at the end of the call.</summary>");
            sb.AppendLine($"{ii}public void SetDirty()");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (_serializer != null) __ResolveNode()?.MarkFieldsWholeDeferred(__fieldIds, __PackField);");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();

            // Whole-object marking, field by field: a terminal on this node itself would not apply to
            // a list element or the root, while field terminals apply everywhere.
            var ids = string.Join(", ", typeInfo.Fields.Select(f => f.FieldId + "L"));
            sb.AppendLine($"{ii}private static readonly long[] __fieldIds = new long[] {{ {ids} }};");
            sb.AppendLine();
            sb.AppendLine($"{ii}private byte[] __PackField(long id)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    switch (id)");
            sb.AppendLine($"{ii}    {{");
            foreach (var f in typeInfo.Fields)
            {
                var canonical = f.Kind == PatchFieldKind.Collection && f.CollectionWrapperType is "PatchableDictionary" or "PatchableHashSet";
                sb.AppendLine(canonical
                    ? $"{ii}        case {f.FieldId}: return global::SharedMeta.Core.Patch.PatchCanonical.Pack(_state.{f.Name}, _serializer);"
                    : $"{ii}        case {f.FieldId}: return _serializer.Pack(_state.{f.Name}).ToArray();");
            }
            sb.AppendLine($"{ii}        default: throw new System.ArgumentOutOfRangeException(nameof(id));");
            sb.AppendLine($"{ii}    }}");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>The raw object is about to be used where writes cannot be seen: it travels whole.</summary>");
            sb.AppendLine($"{ii}public void MarkWholeForRawUse()");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    var node = _serializer == null ? null : __ResolveNode();");
            sb.AppendLine($"{ii}    if (node == null) return;");
            sb.AppendLine($"{ii}    node.MarkFieldsWholeDeferred(__fieldIds, __PackField);");
            foreach (var f in typeInfo.Fields.Where(f => f.Kind != PatchFieldKind.Terminal))
                sb.AppendLine($"{ii}    _{char.ToLower(f.Name[0])}{f.Name.Substring(1)} = null;");
            sb.AppendLine($"{ii}}}");

            // Properties
            foreach (var field in typeInfo.Fields)
            {
                sb.AppendLine();
                switch (field.Kind)
                {
                    case PatchFieldKind.Terminal:
                        GenerateTerminalProp(sb, field, ii);
                        break;
                    case PatchFieldKind.Collection:
                        GenerateCollectionProp(sb, field, ii);
                        break;
                    case PatchFieldKind.SubWrappable:
                        GenerateSubWrappableProp(sb, field, ii);
                        break;
                    case PatchFieldKind.Adapted:
                        GenerateAdaptedProp(sb, field, ii);
                        break;
                }
            }

            if (typeInfo.Forwarders.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"{ii}// ---- {typeInfo.TypeName} API forwarded to the raw object ----");
                foreach (var fwd in typeInfo.Forwarders)
                    sb.AppendLine($"{ii}{fwd}");
            }

            if (close) sb.AppendLine($"{indent}}}");
        }

        private static void GenerateAdaptedProp(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            var adapter = field.AdapterTypeFullName!;
            var fieldVar = "_" + char.ToLower(field.Name[0]) + field.Name.Substring(1);
            var nullable = field.IsNullable ? "?" : "";
            sb.AppendLine($"{ii}/// <summary>[Id({field.FieldId})] {field.Name} — through its [PatchAdapter].</summary>");
            sb.AppendLine($"{ii}private {adapter}? {fieldVar};");
            sb.AppendLine($"{ii}public {adapter}{nullable} {field.Name}");
            sb.AppendLine($"{ii}{{");
            // Re-created when raw code replaced the member: the adapter must view the current object.
            // A hand-written adapter without an owner constructor is bound to the node when created.
            var where = field.AdapterTakesOwner ? "(SharedMeta.Core.Patch.IPatchNodeOwner)this" : "__ResolveNode()";
            sb.AppendLine($"{ii}    get => _state.{field.Name} == null ? null{(field.IsNullable ? "" : "!")} : ({fieldVar} != null && ReferenceEquals({fieldVar}.Inner, _state.{field.Name}) ? {fieldVar} : ({fieldVar} = new {adapter}(_state.{field.Name}, {where}, {field.FieldId}, _serializer)));");
            sb.AppendLine($"{ii}    set {{ _state.{field.Name} = value?.Inner!; __ResolveNode()?.AssignChild({field.FieldId}).MarkTerminal(_serializer.Pack(_state.{field.Name})); {fieldVar} = null; }}");
            sb.AppendLine($"{ii}}}");
        }

        /// <summary>Generated completion of a partial [PatchAdapter] class.</summary>
        public static string GenerateAdapterCompletion(PatchAdapterCompletion a)
        {
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine($"namespace {a.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"    partial class {a.Declaration}");
            sb.AppendLine("    {");
            sb.AppendLine($"        public {a.SimpleName}({a.AdaptedType} raw, global::SharedMeta.Core.Patch.PatchNode? parentNode, int fieldId, global::SharedMeta.Core.IMetaSerializer? serializer)");
            sb.AppendLine("            : base(raw, parentNode, fieldId, serializer) { }");
            sb.AppendLine();
            sb.AppendLine($"        public {a.SimpleName}({a.AdaptedType} raw, global::SharedMeta.Core.Patch.IPatchNodeOwner? owner, int fieldId, global::SharedMeta.Core.IMetaSerializer? serializer)");
            sb.AppendLine("            : base(raw, owner, fieldId, serializer) { }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>An untracked view, for assigning a fresh object through a wrapper.</summary>");
            sb.AppendLine("        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"raw\")]");
            sb.AppendLine($"        public static implicit operator {a.Declaration}?({a.AdaptedType}? raw)");
            sb.AppendLine($"            => raw == null ? null : new {a.Declaration}(raw, (global::SharedMeta.Core.Patch.PatchNode?)null, 0, null);");
            sb.AppendLine();
            sb.AppendLine($"        [global::SharedMeta.Core.PatchFallback(\"raw {a.SimpleName} target handed to code the adapter does not cover; the member travels whole\")]");
            sb.AppendLine("        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"adapter\")]");
            sb.AppendLine($"        public static implicit operator {a.AdaptedType}?({a.Declaration}? adapter)");
            sb.AppendLine("            => adapter?.MarkWholeAndGetRaw();");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        /// <summary>
        /// Generate a specialized PatchableList class for a List&lt;T&gt; field whose element
        /// type T has its own PatchWrapper. Indexer / enumerator return TPatchWrapper bound
        /// to a per-element subtree of the patch tree (an element-by-index child of the
        /// collection node), so element-level mutations write into <c>{field}/[index]/{member}</c>
        /// rather than dumping the whole list as a terminal blob.
        ///
        /// Phase 2 (granular list patches): structural ops are recorded as
        /// <see cref="PatchListOp"/> entries on the collection node's <c>StructuralOps</c>
        /// list, and Insert/RemoveAt also shift the indices of any pending element children
        /// so they remain canonical for the post-op state.
        /// </summary>
        private static void GenerateElementListClass(
            StringBuilder sb, PatchFieldInfo field, PatchTypeInfo elemInfo, string ii)
        {
            var className = field.ElementSubTypeName + "PatchableList";
            var elemType = field.ElementTypeFullName!;
            var elemWrapper = field.ElementSubTypeName + "PatchWrapper";
            var listType = $"System.Collections.Generic.List<{elemType}>";
            var inner = ii + "    ";

            sb.AppendLine($"{ii}/// <summary>");
            sb.AppendLine($"{ii}/// Specialized PatchableList for List&lt;{field.ElementSubTypeName}&gt;.");
            sb.AppendLine($"{ii}/// Hands out {elemWrapper} elements bound to per-element subtree nodes,");
            sb.AppendLine($"{ii}/// records structural mutations as PatchListOp entries on the collection node.");
            sb.AppendLine($"{ii}/// </summary>");
            sb.AppendLine($"{ii}public class {className}");
            sb.AppendLine($"{ii}    : System.Collections.Generic.IList<{elemWrapper}>,");
            sb.AppendLine($"{ii}      System.Collections.Generic.IReadOnlyList<{elemWrapper}>, SharedMeta.Core.Patch.IPatchRawView");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{inner}private readonly {listType} _list;");
            sb.AppendLine($"{inner}private readonly SharedMeta.Core.Patch.IPatchNodeOwner? _owner;");
            sb.AppendLine($"{inner}private readonly long _fieldId;");
            sb.AppendLine($"{inner}private readonly IMetaSerializer? _serializer;");
            sb.AppendLine();
            sb.AppendLine($"{inner}public {className}({listType} list, SharedMeta.Core.Patch.IPatchNodeOwner? owner, long fieldId, IMetaSerializer? serializer)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _list = list;");
            sb.AppendLine($"{inner}    _owner = owner;");
            sb.AppendLine($"{inner}    _fieldId = fieldId;");
            sb.AppendLine($"{inner}    _serializer = serializer;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}// The list's node, created on the first op; null once the field holds another list.");
            sb.AppendLine($"{inner}private PatchNode? _node;");
            sb.AppendLine($"{inner}private PatchNode? _collectionNode => _serializer == null ? null : PatchNode.ResolveField(ref _node, _owner, null, _fieldId, _list);");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Access the underlying List directly.</summary>");
            sb.AppendLine($"{inner}public {listType} Inner => _list;");
            sb.AppendLine($"{inner}object? SharedMeta.Core.Patch.IPatchRawView.RawObject => _list;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Implicit conversion from raw List for setter compatibility on the parent wrapper.</summary>");
            sb.AppendLine($"{inner}public static implicit operator {className}({listType} list) => new {className}(list, null, 0, null);");
            sb.AppendLine($"{inner}[global::SharedMeta.Core.PatchFallback(\"raw collection handed to code patch tracking cannot follow; the collection travels whole\")]");
            sb.AppendLine($"{inner}[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"l\")]");
            sb.AppendLine($"{inner}public static implicit operator {listType}?({className}? l)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (l == null) return null;");
            sb.AppendLine($"{inner}    if (l.TrackingEnabled) {{ var list = l._list; var s = l._serializer!; l._collectionNode?.MarkSelfTerminalDeferred(() => s.Pack(list).ToArray()); }}");
            sb.AppendLine($"{inner}    return l._list;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public int Count => _list.Count;");
            sb.AppendLine($"{inner}public bool IsReadOnly => false;");
            sb.AppendLine();
            sb.AppendLine($"{inner}private bool TrackingEnabled => _owner != null && _serializer != null;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>");
            sb.AppendLine($"{inner}/// Indexer get returns a wrapper bound to the per-element subtree node so");
            sb.AppendLine($"{inner}/// mutations through it (<c>list[5].Field = X</c>) flow into the patch.");
            sb.AppendLine($"{inner}/// Indexer set records a Set structural op and drops any in-place mutations");
            sb.AppendLine($"{inner}/// previously recorded for that index (the element is being wholesale-replaced).");
            sb.AppendLine($"{inner}/// </summary>");
            sb.AppendLine($"{inner}public {elemWrapper} this[int index]");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    get => new {elemWrapper}(_list[index], _collectionNode?.GetOrCreateElementChild(index), _serializer!);");
            sb.AppendLine($"{inner}    set");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _list[index] = value.Raw;");
            sb.AppendLine($"{inner}        if (TrackingEnabled)");
            sb.AppendLine($"{inner}        {{");
            sb.AppendLine($"{inner}            _collectionNode?.RemoveElementChild(index);");
            sb.AppendLine($"{inner}            _collectionNode?.AddStructuralOp(new SharedMeta.Core.Patch.PatchListOp");
            sb.AppendLine($"{inner}            {{");
            sb.AppendLine($"{inner}                Kind = SharedMeta.Core.Patch.PatchListOpKind.Set,");
            sb.AppendLine($"{inner}                Index = index,");
            sb.AppendLine($"{inner}                ElementBytes = _serializer!.Pack(value.Raw).ToArray(),");
            sb.AppendLine($"{inner}            }});");
            sb.AppendLine($"{inner}        }}");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public void Add({elemWrapper} item)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _list.Add(item.Raw);");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collectionNode?.AddStructuralOp(new SharedMeta.Core.Patch.PatchListOp");
            sb.AppendLine($"{inner}        {{");
            sb.AppendLine($"{inner}            Kind = SharedMeta.Core.Patch.PatchListOpKind.Insert,");
            sb.AppendLine($"{inner}            Index = _list.Count - 1,");
            sb.AppendLine($"{inner}            ElementBytes = _serializer!.Pack(item.Raw).ToArray(),");
            sb.AppendLine($"{inner}        }});");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public void Insert(int index, {elemWrapper} item)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}        _collectionNode?.ShiftElementChildren(fromIndex: index, delta: +1);");
            sb.AppendLine($"{inner}    _list.Insert(index, item.Raw);");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collectionNode?.AddStructuralOp(new SharedMeta.Core.Patch.PatchListOp");
            sb.AppendLine($"{inner}        {{");
            sb.AppendLine($"{inner}            Kind = SharedMeta.Core.Patch.PatchListOpKind.Insert,");
            sb.AppendLine($"{inner}            Index = index,");
            sb.AppendLine($"{inner}            ElementBytes = _serializer!.Pack(item.Raw).ToArray(),");
            sb.AppendLine($"{inner}        }});");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public bool Remove({elemWrapper} item)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    var idx = _list.IndexOf(item.Raw);");
            sb.AppendLine($"{inner}    if (idx < 0) return false;");
            sb.AppendLine($"{inner}    RemoveAt(idx);");
            sb.AppendLine($"{inner}    return true;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public void RemoveAt(int index)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collectionNode?.RemoveElementChild(index);");
            sb.AppendLine($"{inner}        _collectionNode?.ShiftElementChildren(fromIndex: index + 1, delta: -1);");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}    _list.RemoveAt(index);");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collectionNode?.AddStructuralOp(new SharedMeta.Core.Patch.PatchListOp");
            sb.AppendLine($"{inner}        {{");
            sb.AppendLine($"{inner}            Kind = SharedMeta.Core.Patch.PatchListOpKind.RemoveAt,");
            sb.AppendLine($"{inner}            Index = index,");
            sb.AppendLine($"{inner}        }});");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public void Clear()");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _list.Clear();");
            sb.AppendLine($"{inner}    if (TrackingEnabled)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collectionNode?.ClearCollectionState();");
            sb.AppendLine($"{inner}        _collectionNode?.AddStructuralOp(new SharedMeta.Core.Patch.PatchListOp");
            sb.AppendLine($"{inner}        {{");
            sb.AppendLine($"{inner}            Kind = SharedMeta.Core.Patch.PatchListOpKind.Clear,");
            sb.AppendLine($"{inner}        }});");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            // List<T> query / bulk API with wrapper predicates. Bulk reshaping travels as one
            // deferred FullReplace — no per-element op log to keep consistent.
            sb.AppendLine($"{inner}public bool Exists(System.Predicate<{elemWrapper}> match) {{ for (int i = 0; i < _list.Count; i++) if (match(this[i])) return true; return false; }}");
            sb.AppendLine($"{inner}public {elemWrapper}? Find(System.Predicate<{elemWrapper}> match) {{ for (int i = 0; i < _list.Count; i++) {{ var w = this[i]; if (match(w)) return w; }} return null; }}");
            sb.AppendLine($"{inner}public int FindIndex(System.Predicate<{elemWrapper}> match) {{ for (int i = 0; i < _list.Count; i++) if (match(this[i])) return i; return -1; }}");
            sb.AppendLine($"{inner}public int RemoveAll(System.Predicate<{elemWrapper}> match)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    int removed = _list.RemoveAll(e => match(new {elemWrapper}(e, null, null!)));");
            sb.AppendLine($"{inner}    if (removed > 0 && TrackingEnabled) {{ var list = _list; var s = _serializer!; _collectionNode?.MarkSelfTerminalDeferred(() => s.Pack(list).ToArray()); }}");
            sb.AppendLine($"{inner}    return removed;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}public void Sort(System.Comparison<{elemWrapper}> comparison)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _list.Sort((a, b) => comparison(new {elemWrapper}(a, null, null!), new {elemWrapper}(b, null, null!)));");
            sb.AppendLine($"{inner}    if (TrackingEnabled) {{ var list = _list; var s = _serializer!; _collectionNode?.MarkSelfTerminalDeferred(() => s.Pack(list).ToArray()); }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}public bool Contains({elemWrapper} item) => _list.Contains(item.Raw);");
            sb.AppendLine($"{inner}public int IndexOf({elemWrapper} item) => _list.IndexOf(item.Raw);");
            sb.AppendLine($"{inner}public void CopyTo({elemWrapper}[] array, int arrayIndex)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    for (int i = 0; i < _list.Count; i++) array[arrayIndex + i] = this[i];");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public System.Collections.Generic.IEnumerator<{elemWrapper}> GetEnumerator()");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    for (int i = 0; i < _list.Count; i++) yield return this[i];");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();");
            sb.AppendLine($"{ii}}}");
        }

        /// <summary>
        /// Members shared by the dictionary and array classes whose elements have a PatchWrapper. The
        /// collection's node is created on the first write, under the owner's node, and only while
        /// the owner's member still holds this collection. An element wrapper is a subclass that
        /// resolves its own node (entry by key / element by index) on its first write, and only while
        /// the collection still holds that element there: a read creates nothing, and a wrapper of a
        /// replaced or removed element records nothing.
        /// </summary>
        private static void EmitElementCollectionPlumbing(StringBuilder sb, string inner, string className, string rawField)
        {
            sb.AppendLine($"{inner}private readonly SharedMeta.Core.Patch.IPatchNodeOwner? _owner;");
            sb.AppendLine($"{inner}private readonly long _fieldId;");
            sb.AppendLine($"{inner}private readonly IMetaSerializer? _serializer;");
            sb.AppendLine();
            sb.AppendLine($"{inner}private bool TrackingEnabled => _owner != null && _serializer != null;");
            sb.AppendLine();
            sb.AppendLine($"{inner}// The collection's node, created on the first write; null once the field holds another collection.");
            sb.AppendLine($"{inner}private PatchNode? _node;");
            sb.AppendLine($"{inner}private PatchNode? CollectionNode => TrackingEnabled ? PatchNode.ResolveField(ref _node, _owner, null, _fieldId, {rawField}) : null;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Explicitly mark the whole collection as changed.</summary>");
            sb.AppendLine($"{inner}public void SetDirty() => MarkChanged();");
        }

        // A subclass of the element wrapper that resolves its node through the collection.
        private static void EmitElementWrapperSubclass(StringBuilder sb, string inner, string name, string elemWrapper,
            string elemType, string ownerType, string positionType, string resolveCall)
        {
            sb.AppendLine($"{inner}private sealed class {name} : {elemWrapper}");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    private readonly {ownerType} _collection;");
            sb.AppendLine($"{inner}    private readonly {positionType} _position;");
            sb.AppendLine();
            sb.AppendLine($"{inner}    public {name}({elemType} raw, {ownerType} collection, {positionType} position, IMetaSerializer serializer)");
            sb.AppendLine($"{inner}        : base(raw, (PatchNode?)null, serializer)");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _collection = collection;");
            sb.AppendLine($"{inner}        _position = position;");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine();
            sb.AppendLine($"{inner}    protected override bool __ResolvesItself => true;");
            sb.AppendLine();
            sb.AppendLine($"{inner}    protected override PatchNode? __ResolveNode()");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        var cached = __NodeCache;");
            sb.AppendLine($"{inner}        if (cached != null && !cached.Orphaned) return cached;");
            sb.AppendLine($"{inner}        return __NodeCache = _collection.{resolveCall}(_position, Raw);");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
        }

        private static void GenerateElementDictionaryClass(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            var className = field.ElementSubTypeName + "PatchableDictionary";
            var elemType = field.ElementTypeFullName!;
            var elemWrapper = field.ElementSubTypeName + "PatchWrapper";
            var dictType = $"System.Collections.Generic.Dictionary<TKey, {elemType}>";
            var pair = $"System.Collections.Generic.KeyValuePair<TKey, {elemWrapper}>";
            var inner = ii + "    ";

            sb.AppendLine($"{ii}/// <summary>");
            sb.AppendLine($"{ii}/// Dictionary of {field.ElementSubTypeName} values that hands out {elemWrapper}s. Changes travel");
            sb.AppendLine($"{ii}/// per entry: a write into a value records the changed fields under the entry's key, setting or");
            sb.AppendLine($"{ii}/// removing a key records that entry, Clear records a clear. Raw access sends the whole dictionary.");
            sb.AppendLine($"{ii}/// Reading values creates nothing in the patch.");
            sb.AppendLine($"{ii}/// </summary>");
            sb.AppendLine($"{ii}public class {className}<TKey> : System.Collections.Generic.IEnumerable<{pair}>, SharedMeta.Core.Patch.IPatchRawView where TKey : notnull");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{inner}private readonly {dictType} _dict;");
            EmitElementCollectionPlumbing(sb, inner, className, "_dict");
            sb.AppendLine();
            sb.AppendLine($"{inner}public {className}({dictType} dict, SharedMeta.Core.Patch.IPatchNodeOwner? owner, long fieldId, IMetaSerializer? serializer)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _dict = dict;");
            sb.AppendLine($"{inner}    _owner = owner;");
            sb.AppendLine($"{inner}    _fieldId = fieldId;");
            sb.AppendLine($"{inner}    _serializer = serializer;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Access the underlying Dictionary directly (writes through it are not tracked).</summary>");
            sb.AppendLine($"{inner}public {dictType} Inner => _dict;");
            sb.AppendLine($"{inner}object? SharedMeta.Core.Patch.IPatchRawView.RawObject => _dict;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Implicit conversion from raw Dictionary for setter compatibility on the parent wrapper.</summary>");
            sb.AppendLine($"{inner}public static implicit operator {className}<TKey>({dictType} dict) => new {className}<TKey>(dict, null, 0, null);");
            sb.AppendLine($"{inner}[global::SharedMeta.Core.PatchFallback(\"raw collection handed to code patch tracking cannot follow; the collection travels whole\")]");
            sb.AppendLine($"{inner}[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"d\")]");
            sb.AppendLine($"{inner}public static implicit operator {dictType}?({className}<TKey>? d) {{ if (d == null) return null; d.MarkChanged(); return d._dict; }}");
            sb.AppendLine();
            sb.AppendLine($"{inner}private void MarkChanged() => CollectionNode?.MarkTerminalDeferred(() => global::SharedMeta.Core.Patch.PatchCanonical.Pack(_dict, _serializer!));");
            sb.AppendLine($"{inner}private void MarkEntrySet(TKey key) => CollectionNode?.MarkEntrySet(_dict, key, _serializer!);");
            sb.AppendLine($"{inner}private void MarkEntryRemoved(TKey key) => CollectionNode?.MarkEntryRemoved(_dict, key, _serializer!);");
            sb.AppendLine();
            sb.AppendLine($"{inner}// The entry's node, for a value wrapper's first write: only while the key still holds that value.");
            sb.AppendLine($"{inner}private PatchNode? ResolveEntryNode(TKey key, {elemType} raw)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (!_dict.TryGetValue(key, out var current) || !ReferenceEquals(current, raw)) return null;");
            sb.AppendLine($"{inner}    return CollectionNode?.GetOrCreateEntryChild(_dict, key, _serializer!);");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            EmitElementWrapperSubclass(sb, inner, "Entry", elemWrapper, elemType, $"{className}<TKey>", "TKey", "ResolveEntryNode");
            sb.AppendLine();
            sb.AppendLine($"{inner}private {elemWrapper} Wrap(TKey key, {elemType}? element)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (element == null) return null!;");
            sb.AppendLine($"{inner}    if (!TrackingEnabled) return new {elemWrapper}(element, (PatchNode?)null, null!);");
            sb.AppendLine($"{inner}    return new Entry(element, this, key, _serializer!);");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public {elemWrapper} this[TKey key]");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    get => Wrap(key, _dict[key]);");
            sb.AppendLine($"{inner}    set {{ _dict[key] = value?.Raw!; MarkEntrySet(key); }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public void Add(TKey key, {elemWrapper} value) {{ _dict.Add(key, value?.Raw!); MarkEntrySet(key); }}");
            sb.AppendLine($"{inner}public bool TryAdd(TKey key, {elemWrapper} value)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (_dict.ContainsKey(key)) return false;");
            sb.AppendLine($"{inner}    _dict.Add(key, value?.Raw!);");
            sb.AppendLine($"{inner}    MarkEntrySet(key);");
            sb.AppendLine($"{inner}    return true;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}public bool Remove(TKey key) {{ var removed = _dict.Remove(key); if (removed) MarkEntryRemoved(key); return removed; }}");
            sb.AppendLine($"{inner}public void Clear() {{ _dict.Clear(); CollectionNode?.MarkCollectionCleared(); }}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public int Count => _dict.Count;");
            sb.AppendLine($"{inner}public bool ContainsKey(TKey key) => _dict.ContainsKey(key);");
            sb.AppendLine($"{inner}public System.Collections.Generic.IEnumerable<TKey> Keys => _dict.Keys;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Values as wrappers: a write into one reaches the patch.</summary>");
            sb.AppendLine($"{inner}public System.Collections.Generic.IEnumerable<{elemWrapper}> Values");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    get {{ foreach (var entry in _dict) yield return Wrap(entry.Key, entry.Value); }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public bool TryGetValue(TKey key, out {elemWrapper} value)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (_dict.TryGetValue(key, out var raw)) {{ value = Wrap(key, raw); return true; }}");
            sb.AppendLine($"{inner}    value = null!;");
            sb.AppendLine($"{inner}    return false;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public System.Collections.Generic.IEnumerator<{pair}> GetEnumerator()");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    foreach (var entry in _dict) yield return new {pair}(entry.Key, Wrap(entry.Key, entry.Value));");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();");
            sb.AppendLine($"{ii}}}");
        }

        private static void GenerateElementArrayClass(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            var className = field.ElementSubTypeName + "PatchableArray";
            var elemType = field.ElementTypeFullName!;
            var elemWrapper = field.ElementSubTypeName + "PatchWrapper";
            var arrayType = field.CollectionBaseType!;
            var inner = ii + "    ";

            sb.AppendLine($"{ii}/// <summary>");
            sb.AppendLine($"{ii}/// Array of {field.ElementSubTypeName} that hands out {elemWrapper}s. Changes travel per element:");
            sb.AppendLine($"{ii}/// a write into an element records the changed fields under its index, assigning an element");
            sb.AppendLine($"{ii}/// records that element. Raw access sends the whole array. Reading creates nothing in the patch.");
            sb.AppendLine($"{ii}/// </summary>");
            sb.AppendLine($"{ii}public class {className} : System.Collections.Generic.IEnumerable<{elemWrapper}>, SharedMeta.Core.Patch.IPatchRawView");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{inner}private readonly {arrayType} _array;");
            EmitElementCollectionPlumbing(sb, inner, className, "_array");
            sb.AppendLine();
            sb.AppendLine($"{inner}public {className}({arrayType} array, SharedMeta.Core.Patch.IPatchNodeOwner? owner, long fieldId, IMetaSerializer? serializer)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    _array = array;");
            sb.AppendLine($"{inner}    _owner = owner;");
            sb.AppendLine($"{inner}    _fieldId = fieldId;");
            sb.AppendLine($"{inner}    _serializer = serializer;");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Access the underlying array directly (writes through it are not tracked).</summary>");
            sb.AppendLine($"{inner}public {arrayType} Inner => _array;");
            sb.AppendLine($"{inner}object? SharedMeta.Core.Patch.IPatchRawView.RawObject => _array;");
            sb.AppendLine();
            sb.AppendLine($"{inner}/// <summary>Implicit conversion from a raw array for setter compatibility on the parent wrapper.</summary>");
            sb.AppendLine($"{inner}public static implicit operator {className}({arrayType} array) => new {className}(array, null, 0, null);");
            sb.AppendLine($"{inner}[global::SharedMeta.Core.PatchFallback(\"raw collection handed to code patch tracking cannot follow; the collection travels whole\")]");
            sb.AppendLine($"{inner}[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"a\")]");
            sb.AppendLine($"{inner}public static implicit operator {arrayType}?({className}? a) {{ if (a == null) return null; a.MarkChanged(); return a._array; }}");
            sb.AppendLine();
            sb.AppendLine($"{inner}private void MarkChanged() => CollectionNode?.MarkTerminalDeferred(() => _serializer!.Pack(_array).ToArray());");
            sb.AppendLine();
            sb.AppendLine($"{inner}// The element's node, for its wrapper's first write: only while the index still holds that element.");
            sb.AppendLine($"{inner}private PatchNode? ResolveElementNode(int index, {elemType} raw)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    if (index >= _array.Length || !ReferenceEquals(_array[index], raw)) return null;");
            sb.AppendLine($"{inner}    return CollectionNode?.GetOrCreateElementChild(index);");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            EmitElementWrapperSubclass(sb, inner, "Slot", elemWrapper, elemType, className, "int", "ResolveElementNode");
            sb.AppendLine();
            sb.AppendLine($"{inner}private {elemWrapper} Wrap(int index)");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    var element = _array[index];");
            sb.AppendLine($"{inner}    if (element == null) return null!;");
            sb.AppendLine($"{inner}    if (!TrackingEnabled) return new {elemWrapper}(element, (PatchNode?)null, null!);");
            sb.AppendLine($"{inner}    return new Slot(element, this, index, _serializer!);");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public {elemWrapper} this[int index]");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    get => Wrap(index);");
            sb.AppendLine($"{inner}    set");
            sb.AppendLine($"{inner}    {{");
            sb.AppendLine($"{inner}        _array[index] = value?.Raw!;");
            sb.AppendLine($"{inner}        var array = _array;");
            sb.AppendLine($"{inner}        var serializer = _serializer;");
            sb.AppendLine($"{inner}        CollectionNode?.MarkElementSet(index, () => serializer!.Pack(array[index]).ToArray());");
            sb.AppendLine($"{inner}    }}");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine();
            sb.AppendLine($"{inner}public int Length => _array.Length;");
            sb.AppendLine($"{inner}public int Count => _array.Length;");
            sb.AppendLine();
            sb.AppendLine($"{inner}public System.Collections.Generic.IEnumerator<{elemWrapper}> GetEnumerator()");
            sb.AppendLine($"{inner}{{");
            sb.AppendLine($"{inner}    for (int i = 0; i < _array.Length; i++) yield return Wrap(i);");
            sb.AppendLine($"{inner}}}");
            sb.AppendLine($"{inner}System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();");
            sb.AppendLine($"{ii}}}");
        }

        private static void GenerateTerminalProp(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            {
                sb.AppendLine($"{ii}/// <summary>[Id({field.FieldId})] {field.Name}</summary>");
                sb.AppendLine($"{ii}public {field.TypeFullName} {field.Name}");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{ii}    get => _state.{field.Name};");
                sb.AppendLine($"{ii}    set {{ _state.{field.Name} = value; __ResolveNode()?.MarkChildTerminal({field.FieldId}, _serializer.Pack(value)); }}");
                sb.AppendLine($"{ii}}}");
            }
        }

        /// <summary>
        /// The wrapper reads exactly what the raw state holds: a null collection reads as null and
        /// records nothing. The same method body runs against the raw state in Optimistic and
        /// against this wrapper in ServerPatch / DeepDesync, so `State.X == null` and `State.X?.…`
        /// must branch the same way on both, and a pure read must not ship a patch.
        /// </summary>
        private static string NullPreservingGet(PatchFieldInfo field, string fieldVar, string construct)
            => $"_state.{field.Name} == null ? null{(field.IsNullable ? "" : "!")} : ({fieldVar} ??= {construct})";

        private static string InnerOf(PatchFieldInfo field) => field.IsNullable ? "value?.Inner" : "value?.Inner!";

        private static void GenerateCollectionProp(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            var fieldVar = "_" + char.ToLower(field.Name[0]) + field.Name.Substring(1);
            var nullableSuffix = field.IsNullable ? "?" : "";
            string patchableType;

            // Element-sub-wrappable List<T>: use a specialized list class that hands
            // out element-level PatchWrappers and tracks mutations into per-element
            // sub-trees of the patch.
            if (field.IsElementSubWrappable && field.CollectionWrapperType == "PatchableList")
            {
                var elementWrapper = field.ElementSubTypeName + "PatchWrapper";
                var listClassName = field.ElementSubTypeName + "PatchableList";

                sb.AppendLine($"{ii}/// <summary>[Id({field.FieldId})] {field.Name} — element-level patch tracking via {elementWrapper}.</summary>");
                sb.AppendLine($"{ii}private {listClassName}? {fieldVar};");
                sb.AppendLine($"{ii}public {listClassName}{nullableSuffix} {field.Name}");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{ii}    get => {NullPreservingGet(field, fieldVar, $"new {listClassName}(_state.{field.Name}, this, {field.FieldId}, _serializer)")};");
                // Setter records a FullReplace structural op rather than a terminal Value.
                // Keeps the invariant: list nodes never have Value; subsequent in-place
                // mutations (Add, indexer Set, etc.) chain in submission order with the
                // replacement instead of being silently dropped by the receiver.
                sb.AppendLine($"{ii}    set {{ _state.{field.Name} = {InnerOf(field)}; __ResolveNode()?.AssignChild({field.FieldId}).MarkFullReplace(_serializer.Pack(_state.{field.Name})); {fieldVar} = null; }}");
                sb.AppendLine($"{ii}}}");
                sb.AppendLine();
                sb.AppendLine($"{ii}/// <summary>Replace the entire {field.Name} collection.</summary>");
                sb.AppendLine($"{ii}public void Set{field.Name}({field.CollectionBaseType}{(field.IsNullable ? "?" : "")} value)");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{ii}    _state.{field.Name} = value{(field.IsNullable ? "" : "!")};");
                sb.AppendLine($"{ii}    __ResolveNode()?.AssignChild({field.FieldId}).MarkFullReplace(_serializer.Pack(value));");
                sb.AppendLine($"{ii}    {fieldVar} = null;");
                sb.AppendLine($"{ii}}}");
                return;
            }

            if (field.IsElementSubWrappable && field.CollectionWrapperType == "PatchableDictionary")
                patchableType = $"{field.ElementSubTypeName}PatchableDictionary<{field.KeyTypeFullName}>";
            else if (field.IsElementSubWrappable && field.CollectionWrapperType == "PatchableArray")
                patchableType = $"{field.ElementSubTypeName}PatchableArray";
            else switch (field.CollectionWrapperType)
            {
                case "PatchableList":
                    patchableType = $"PatchableList<{field.ElementTypeFullName}>";
                    break;
                case "PatchableDictionary":
                    patchableType = $"PatchableDictionary<{field.KeyTypeFullName}, {field.ValueTypeFullName}>";
                    break;
                case "PatchableHashSet":
                    patchableType = $"PatchableHashSet<{field.ElementTypeFullName}>";
                    break;
                case "PatchableArray":
                    patchableType = $"PatchableArray<{field.ElementTypeFullName}>";
                    break;
                default:
                    return;
            }

            // PatchableList uses op-based replacement (FullReplace structural op) so
            // subsequent mutations chain in order; the others record the new value as the node's
            // Value, with later per-entry changes layered on top. AssignChild: a fresh node, so a
            // wrapper of the previous collection cannot record onto the new one.
            var replaceCall = field.CollectionWrapperType == "PatchableList"
                ? "MarkFullReplace"
                : "MarkTerminal";
            // Dictionaries and sets travel in key order: deep desync compares the packed patch, and the
            // two sides' copies may enumerate differently.
            string PackOf(string value) => field.CollectionWrapperType is "PatchableDictionary" or "PatchableHashSet"
                ? $"global::SharedMeta.Core.Patch.PatchCanonical.Pack({value}, _serializer)"
                : $"_serializer.Pack({value})";

            sb.AppendLine($"{ii}/// <summary>[Id({field.FieldId})] {field.Name} — auto-tracks mutations.</summary>");
            sb.AppendLine($"{ii}private {patchableType}? {fieldVar};");
            sb.AppendLine($"{ii}public {patchableType}{nullableSuffix} {field.Name}");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    get => {NullPreservingGet(field, fieldVar, $"new {patchableType}(_state.{field.Name}, this, {field.FieldId}, _serializer)")};");
            sb.AppendLine($"{ii}    set {{ _state.{field.Name} = {InnerOf(field)}; __ResolveNode()?.AssignChild({field.FieldId}).{replaceCall}({PackOf($"_state.{field.Name}")}); {fieldVar} = null; }}");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>Replace the entire {field.Name} collection.</summary>");
            sb.AppendLine($"{ii}public void Set{field.Name}({field.CollectionBaseType}{(field.IsNullable ? "?" : "")} value)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    _state.{field.Name} = value{(field.IsNullable ? "" : "!")};");
            sb.AppendLine($"{ii}    __ResolveNode()?.AssignChild({field.FieldId}).{replaceCall}({PackOf("value")});");
            sb.AppendLine($"{ii}    {fieldVar} = null;");
            sb.AppendLine($"{ii}}}");
        }

        private static void GenerateSubWrappableProp(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            var subWrapper = field.SubTypeName + "PatchWrapper";
            var fieldVar = "_" + char.ToLower(field.Name[0]) + field.Name.Substring(1);

            sb.AppendLine($"{ii}/// <summary>[Id({field.FieldId})] {field.Name} — sub-wrapper for granular tracking.</summary>");
            sb.AppendLine($"{ii}private {subWrapper}? {fieldVar};");

            // Both getter AND setter are emitted so user code can write the natural
            // form `wrapper.Field = new SubType { ... }`. The implicit operator on
            // the sub-wrapper class converts the raw object into an untracked wrapper,
            // and the setter extracts .Raw and writes a terminal Value on the field's
            // patch node. Subsequent in-place mutations through the same wrapper after
            // the assignment add Field-children on top of that Value, and the generated
            // applier handles the Value+Children pair (Value is unpacked first, then
            // the children mutations are layered on top in submission order).
            if (field.IsNullable)
            {
                sb.AppendLine($"{ii}public {subWrapper}? {field.Name}");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{ii}    get");
                sb.AppendLine($"{ii}    {{");
                sb.AppendLine($"{ii}        if (_state.{field.Name} == null) return null;");
                sb.AppendLine($"{ii}        return {fieldVar} ??= new {subWrapper}(");
                sb.AppendLine($"{ii}            _state.{field.Name}, this, {field.FieldId}, _serializer);");
                sb.AppendLine($"{ii}    }}");
                sb.AppendLine($"{ii}    set");
                sb.AppendLine($"{ii}    {{");
                sb.AppendLine($"{ii}        _state.{field.Name} = value?.Raw;");
                sb.AppendLine($"{ii}        __ResolveNode()?.AssignChild({field.FieldId}).MarkTerminal(_serializer.Pack(_state.{field.Name}));");
                sb.AppendLine($"{ii}        {fieldVar} = null;");
                sb.AppendLine($"{ii}    }}");
                sb.AppendLine($"{ii}}}");
            }
            else
            {
                sb.AppendLine($"{ii}public {subWrapper} {field.Name}");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{ii}    get => {fieldVar} ??= new {subWrapper}(");
                sb.AppendLine($"{ii}        _state.{field.Name}, this, {field.FieldId}, _serializer);");
                sb.AppendLine($"{ii}    set");
                sb.AppendLine($"{ii}    {{");
                sb.AppendLine($"{ii}        _state.{field.Name} = value.Raw;");
                sb.AppendLine($"{ii}        __ResolveNode()?.AssignChild({field.FieldId}).MarkTerminal(_serializer.Pack(value.Raw));");
                sb.AppendLine($"{ii}        {fieldVar} = null;");
                sb.AppendLine($"{ii}    }}");
                sb.AppendLine($"{ii}}}");
            }

            sb.AppendLine();
            sb.AppendLine($"{ii}/// <summary>Replace the entire {field.Name} object.</summary>");
            sb.AppendLine($"{ii}public void Set{field.Name}({field.TypeFullName} value)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    _state.{field.Name} = value;");
            sb.AppendLine($"{ii}    __ResolveNode()?.AssignChild({field.FieldId}).MarkTerminal(_serializer.Pack(value));");
            sb.AppendLine($"{ii}    {fieldVar} = null;");
            sb.AppendLine($"{ii}}}");
        }

        // ---- Applier Generation ----

        private static void GenerateApplier(
            StringBuilder sb, PatchTypeInfo typeInfo, List<PatchTypeInfo> subTypes, string indent)
        {
            var applierName = typeInfo.TypeName + "PatchApplier";
            var stateType = typeInfo.TypeFullName;
            var ii = indent + "    ";

            sb.AppendLine($"{indent}/// <summary>");
            sb.AppendLine($"{indent}/// Applies a PatchNode diff to {typeInfo.TypeName}.");
            sb.AppendLine($"{indent}/// </summary>");
            sb.AppendLine($"{indent}public static class {applierName}");
            sb.AppendLine($"{indent}{{");

            // Main Apply method
            sb.AppendLine($"{ii}public static void Apply({stateType} state, PatchNode patch, IMetaSerializer serializer)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (patch.Children == null) return;");

            sb.AppendLine($"{ii}    foreach (var child in patch.Children)");
            sb.AppendLine($"{ii}    {{");
            sb.AppendLine($"{ii}        switch (child.FieldId)");
            sb.AppendLine($"{ii}        {{");

            foreach (var field in typeInfo.Fields)
                EmitFieldApplyCase(sb, field, ii);

            sb.AppendLine($"{ii}        }}");
            sb.AppendLine($"{ii}    }}");
            sb.AppendLine($"{ii}}}");

            // Private methods for sub-type applying (deduplicated). This includes both
            // SubWrappable child fields AND element types of IsElementSubWrappable lists,
            // because both cases need a per-type Apply{Name} method to recurse into.
            var generated = new HashSet<string>();
            GenerateSubAppliers(sb, typeInfo, subTypes, generated, ii);

            sb.AppendLine($"{indent}}}");
        }

        /// <summary>
        /// Emit the switch case for a single patch-tree field. Shared between the root
        /// Apply method and per-sub-type Apply{Name} methods so the same field shapes
        /// (terminal / sub-wrappable / element-sub-wrappable list) are handled identically
        /// at every depth of the patch tree.
        /// </summary>
        private static void EmitFieldApplyCase(StringBuilder sb, PatchFieldInfo field, string ii)
        {
            sb.AppendLine($"{ii}            case {field.FieldId}: // {field.Name}");

            if (field.IsTracked)
            {
                // [Tracked] backing field — use generated property setter which handles change tracking
                sb.AppendLine($"{ii}                if (child.IsTerminal)");
                sb.AppendLine($"{ii}                    state.{field.Name} = serializer.Unpack<{field.TypeFullName}>(child.Value!);");
            }
            else if (field.IsElementSubWrappable && field.CollectionWrapperType == "PatchableList")
            {
                // List<TElement> with element-sub-wrappable elements: structural ops +
                // per-element subtree mutations. Field-level form: a null list on either side
                // is a value the patch can carry, not a reason to skip it.
                var suppress = field.IsNullable ? "" : "!";
                sb.AppendLine($"{ii}                state.{field.Name} = SharedMeta.Core.Patch.CollectionPatchApplier.ApplyToField<{field.ElementTypeFullName}>(");
                sb.AppendLine($"{ii}                    state.{field.Name},");
                sb.AppendLine($"{ii}                    child,");
                sb.AppendLine($"{ii}                    serializer,");
                sb.AppendLine($"{ii}                    unpackElement: bytes => serializer.Unpack<{field.ElementTypeFullName}>(bytes)!,");
                sb.AppendLine($"{ii}                    unpackList: bytes => serializer.Unpack<{field.CollectionBaseType}?>(bytes),");
                sb.AppendLine($"{ii}                    applyElementSubtree: (elem, subtree) => Apply{field.ElementSubTypeName}(elem, subtree, serializer)){suppress};");
            }
            else if (field.Kind == PatchFieldKind.Collection && field.CollectionWrapperType == "PatchableList")
            {
                // List<TElement> where TElement is a primitive / value-type / non-sub-wrappable
                // class: structural ops without element subtree recursion.
                var suppress = field.IsNullable ? "" : "!";
                sb.AppendLine($"{ii}                state.{field.Name} = SharedMeta.Core.Patch.CollectionPatchApplier.ApplyToField<{field.ElementTypeFullName}>(");
                sb.AppendLine($"{ii}                    state.{field.Name},");
                sb.AppendLine($"{ii}                    child,");
                sb.AppendLine($"{ii}                    serializer,");
                sb.AppendLine($"{ii}                    unpackElement: bytes => serializer.Unpack<{field.ElementTypeFullName}>(bytes)!,");
                sb.AppendLine($"{ii}                    unpackList: bytes => serializer.Unpack<{field.CollectionBaseType}?>(bytes)){suppress};");
            }
            else if (field.Kind == PatchFieldKind.Collection && field.CollectionWrapperType == "PatchableDictionary")
            {
                // Whole dictionary, then entries by key (removal / new value / in-place changes).
                var suppress = field.IsNullable ? "" : "!";
                var entrySubtree = field.IsElementSubWrappable
                    ? $", applyEntrySubtree: (value, subtree) => Apply{field.ElementSubTypeName}(value!, subtree, serializer)"
                    : "";
                sb.AppendLine($"{ii}                state.{field.Name} = SharedMeta.Core.Patch.CollectionPatchApplier.ApplyDictionaryToField<{field.KeyTypeFullName}, {field.ValueTypeFullName}>(");
                sb.AppendLine($"{ii}                    state.{field.Name}, child, serializer{entrySubtree}){suppress};");
            }
            else if (field.Kind == PatchFieldKind.Collection && field.CollectionWrapperType == "PatchableArray")
            {
                // Whole array, then elements by index (new element / changes inside it).
                var suppress = field.IsNullable ? "" : "!";
                var elementSubtree = field.IsElementSubWrappable
                    ? $", applyElementSubtree: (element, subtree) => Apply{field.ElementSubTypeName}(element!, subtree, serializer)"
                    : "";
                sb.AppendLine($"{ii}                state.{field.Name} = SharedMeta.Core.Patch.CollectionPatchApplier.ApplyArrayToField<{field.ElementTypeFullName}>(");
                sb.AppendLine($"{ii}                    state.{field.Name}, child, serializer{elementSubtree}){suppress};");
            }
            else if (field.Kind == PatchFieldKind.Collection && field.CollectionWrapperType == "PatchableHashSet")
            {
                // Whole set, then a clear, then items added / removed.
                var suppress = field.IsNullable ? "" : "!";
                sb.AppendLine($"{ii}                state.{field.Name} = SharedMeta.Core.Patch.CollectionPatchApplier.ApplyHashSetToField<{field.ElementTypeFullName}>(");
                sb.AppendLine($"{ii}                    state.{field.Name}, child, serializer){suppress};");
            }
            else if (field.Kind == PatchFieldKind.SubWrappable)
            {
                // Value-then-Children: a SetX call writes a snapshot of the new sub-object,
                // and any subsequent in-place mutations through the wrapper add Field
                // children to the same node. Apply Value first (replacing the sub-object),
                // then recurse into Children to layer on the later mutations in order.
                sb.AppendLine($"{ii}                if (child.IsTerminal)");
                sb.AppendLine($"{ii}                    state.{field.Name} = serializer.Unpack<{field.TypeFullName}>(child.Value!);");
                if (field.IsNullable)
                    sb.AppendLine($"{ii}                if (state.{field.Name} != null && child.Children != null)");
                else
                    sb.AppendLine($"{ii}                if (child.Children != null)");
                sb.AppendLine($"{ii}                    Apply{field.SubTypeName}(state.{field.Name}!, child, serializer);");
            }
            else
            {
                sb.AppendLine($"{ii}                if (child.IsTerminal)");
                sb.AppendLine($"{ii}                    state.{field.Name} = serializer.Unpack<{field.TypeFullName}>(child.Value!);");
            }

            sb.AppendLine($"{ii}                break;");
        }

        private static void GenerateSubAppliers(
            StringBuilder sb, PatchTypeInfo typeInfo, List<PatchTypeInfo> subTypes,
            HashSet<string> generated, string ii)
        {
            // SubWrappable child fields → emit Apply{SubTypeName}
            foreach (var field in typeInfo.Fields.Where(f => f.Kind == PatchFieldKind.SubWrappable))
            {
                if (field.SubTypeFullName == null) continue;
                EmitSubApplier(sb, field.SubTypeFullName, subTypes, generated, ii);
            }

            // Element types of element-sub-wrappable lists → emit Apply{ElementName} too,
            // because the parent's switch case calls Apply{ElementName}(list[idx], elemChild, ...)
            foreach (var field in typeInfo.Fields.Where(f => f.IsElementSubWrappable))
            {
                if (field.ElementTypeFullName == null) continue;
                EmitSubApplier(sb, field.ElementTypeFullName, subTypes, generated, ii);
            }
        }

        /// <summary>
        /// Emit an Apply{TypeName}(state, patch, serializer) method for the given sub-type
        /// and recurse into its own sub-types. Idempotent — adds the type to <paramref name="generated"/>
        /// to dedupe across sibling fields that reference the same nested type.
        /// </summary>
        private static void EmitSubApplier(
            StringBuilder sb, string subTypeFullName, List<PatchTypeInfo> subTypes,
            HashSet<string> generated, string ii)
        {
            if (generated.Contains(subTypeFullName)) return;
            generated.Add(subTypeFullName);

            var subInfo = subTypes.FirstOrDefault(s => s.TypeFullName == subTypeFullName);
            if (subInfo == null) return;

            sb.AppendLine();
            sb.AppendLine($"{ii}private static void Apply{subInfo.TypeName}({subInfo.TypeFullName} state, PatchNode patch, IMetaSerializer serializer)");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (patch.Children == null) return;");
            sb.AppendLine($"{ii}    foreach (var child in patch.Children)");
            sb.AppendLine($"{ii}    {{");
            sb.AppendLine($"{ii}        switch (child.FieldId)");
            sb.AppendLine($"{ii}        {{");

            foreach (var subField in subInfo.Fields)
                EmitFieldApplyCase(sb, subField, ii);

            sb.AppendLine($"{ii}        }}");
            sb.AppendLine($"{ii}    }}");
            sb.AppendLine($"{ii}}}");

            // Recursively generate sub-appliers for this sub-type's own nested types
            GenerateSubAppliers(sb, subInfo, subTypes, generated, ii);
        }
    }
}
