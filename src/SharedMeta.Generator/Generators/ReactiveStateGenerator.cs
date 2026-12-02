using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Info about a single [Tracked] private backing field.
    /// </summary>
    public class TrackedFieldInfo
    {
        /// <summary>Private field name (e.g. "_health").</summary>
        public string FieldName { get; set; } = "";
        /// <summary>Generated public property name (e.g. "Health").</summary>
        public string PropertyName { get; set; } = "";
        /// <summary>Field type (e.g. "int", "string").</summary>
        public string TypeFullName { get; set; } = "";
        /// <summary>Serialization key from [Key(n)] or [MemoryPackOrder(n)].</summary>
        public int SerializationKey { get; set; }
    }

    /// <summary>
    /// Info about a class containing [Tracked] fields.
    /// </summary>
    public class TrackedTypeInfo
    {
        public string TypeName { get; set; } = "";
        public string TypeFullName { get; set; } = "";
        public string Namespace { get; set; } = "";
        public List<TrackedFieldInfo> Fields { get; set; } = new();
        /// <summary>Misdeclared [Tracked] fields, emitted as build errors.</summary>
        public List<string> Errors { get; set; } = new();
        /// <summary>Prefix of this type's TrackingProperty members; the namespace is folded in when two tracked types share a name.</summary>
        public string EnumPrefix { get; set; } = "";
        /// <summary>Base ID for this type's fields in the unified TrackingProperty enum.</summary>
        public int FieldIdBase { get; set; }
    }

    /// <summary>
    /// Generates push-based tracked properties for private fields marked with [Tracked].
    /// For each [Tracked] private field, produces:
    /// - A public property with a tracking setter (records changes to ChangeTracker)
    /// - Entry in the unified TrackingProperty enum
    /// - Static subscription class per type
    /// </summary>
    public static class TrackedStateGenerator
    {
        private const int FieldsPerType = 100;

        // ============================
        // Analysis
        // ============================

        /// <summary>
        /// Analyze a class for [Tracked] private fields.
        /// </summary>
        public static TrackedTypeInfo? AnalyzeSingle(INamedTypeSymbol typeSymbol)
        {
            var info = new TrackedTypeInfo
            {
                TypeName = typeSymbol.Name,
                TypeFullName = typeSymbol.ToDisplayString(),
                Namespace = typeSymbol.ContainingNamespace.IsGlobalNamespace ? "" : typeSymbol.ContainingNamespace.ToDisplayString()
            };

            // A field that carries [Tracked] but breaks a rule is reported rather than skipped:
            // skipping compiled cleanly and left the author's subscribers silently never firing.
            foreach (var member in typeSymbol.GetMembers().OfType<IFieldSymbol>())
            {
                if (!HasTrackedAttribute(member)) continue;

                var where = $"[Tracked] field '{info.TypeFullName}.{member.Name}'";
                if (member.IsStatic)
                {
                    info.Errors.Add($"{where} is static; only instance fields of the state are tracked.");
                    continue;
                }
                if (member.DeclaredAccessibility != Accessibility.Private)
                {
                    info.Errors.Add($"{where} must be private — the generated public property is its only accessor.");
                    continue;
                }
                if (!member.Name.StartsWith("_") || member.Name.Length < 2)
                {
                    info.Errors.Add($"{where} must be named '_name'; the generated property is 'Name'.");
                    continue;
                }

                // Get serialization key from [Key(n)] / [MemoryPackOrder(n)] / [Id(n)]
                int? serKey = GetSerializationKey(member);
                if (serKey == null)
                {
                    info.Errors.Add($"{where} has no [Key(n)], [MemoryPackOrder(n)] or [Id(n)]; a tracked field must be serialized.");
                    continue;
                }

                // Derive property name: _health → Health
                var propName = char.ToUpperInvariant(member.Name[1]) + member.Name.Substring(2);

                info.Fields.Add(new TrackedFieldInfo
                {
                    FieldName = member.Name,
                    PropertyName = propName,
                    TypeFullName = member.Type.ToDisplayString(),
                    SerializationKey = serKey.Value
                });
            }

            return info.Fields.Count > 0 || info.Errors.Count > 0 ? info : null;
        }

        /// <summary>
        /// Collect all types from the pipeline, deduplicate, assign field IDs.
        /// </summary>
        public static List<TrackedTypeInfo> CollectAllTypes(ImmutableArray<TrackedTypeInfo?> roots)
        {
            var allTypes = new Dictionary<string, TrackedTypeInfo>();
            foreach (var root in roots)
            {
                if (root == null) continue;
                if (!allTypes.ContainsKey(root.TypeFullName))
                    allTypes[root.TypeFullName] = root;
            }

            var sorted = allTypes.Values.OrderBy(t => t.TypeFullName).ToList();
            var withFields = sorted.Where(t => t.Fields.Count > 0).ToList();
            for (int i = 0; i < withFields.Count; i++)
                withFields[i].FieldIdBase = i * FieldsPerType;

            // TrackingProperty is one enum for the assembly: two tracked types with the same simple
            // name in different namespaces would emit the same member names.
            var duplicateNames = new HashSet<string>(withFields.GroupBy(t => t.TypeName).Where(g => g.Count() > 1).Select(g => g.Key));
            foreach (var t in withFields)
                t.EnumPrefix = duplicateNames.Contains(t.TypeName)
                    ? new string(t.TypeFullName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray())
                    : t.TypeName;

            return sorted;
        }

        private static bool HasTrackedAttribute(IFieldSymbol field)
        {
            return field.GetAttributes().Any(a =>
                a.AttributeClass?.Name == "TrackedAttribute" &&
                a.AttributeClass.ContainingNamespace.ToDisplayString() == "SharedMeta.Core");
        }

        private static int? GetSerializationKey(IFieldSymbol field)
        {
            foreach (var attr in field.GetAttributes())
            {
                var name = attr.AttributeClass?.Name;
                var ns = attr.AttributeClass?.ContainingNamespace.ToDisplayString();

                // [Key(n)] from MessagePack
                if (name == "KeyAttribute" && ns == "MessagePack" &&
                    attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is int keyVal)
                    return keyVal;

                // [MemoryPackOrder(n)]
                if (name == "MemoryPackOrderAttribute" && ns == "MemoryPack" &&
                    attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is int orderVal)
                    return orderVal;

                // [Id(n)] from Orleans
                if (name == "IdAttribute" && ns == "Orleans" &&
                    attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is int idVal)
                    return idVal;
            }
            return null;
        }

        // ============================
        // Code Generation
        // ============================

        public static string? Generate(List<TrackedTypeInfo> allTypes)
        {
            if (allTypes.Count == 0) return null;

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using SharedMeta.Core.Reactive;");
            sb.AppendLine();

            foreach (var type in allTypes)
                foreach (var error in type.Errors)
                    sb.AppendLine($"#error SharedMeta: {error}");

            // Each type owns a block of FieldsPerType ids in the shared TrackingProperty enum; one
            // more field would take the next type's first id and two properties would collide.
            foreach (var type in allTypes.Where(t => t.Fields.Count > FieldsPerType))
                sb.AppendLine($"#error SharedMeta: '{type.TypeFullName}' has {type.Fields.Count} [Tracked] fields; at most {FieldsPerType} per type are supported. Move some into a nested [Tracked] sub-object.");

            var tracked = allTypes.Where(t => t.Fields.Count > 0).ToList();
            if (tracked.Count == 0) return sb.ToString();

            // The enum lives in the first type's namespace; every partial class is emitted into its
            // own namespace (a class cannot be completed from another one) and names the enum fully.
            var enumNs = tracked[0].Namespace;
            var enumFqn = (enumNs.Length == 0 ? "global::" : $"global::{enumNs}.") + "TrackingProperty";

            OpenNamespace(sb, enumNs);
            GenerateTrackingPropertyEnum(sb, tracked, "    ");
            CloseNamespace(sb, enumNs);

            foreach (var group in tracked.GroupBy(t => t.Namespace))
            {
                sb.AppendLine();
                OpenNamespace(sb, group.Key);
                foreach (var type in group)
                {
                    GeneratePartialClass(sb, type, "    ", enumFqn);
                    sb.AppendLine();
                    GenerateSubscriptionClass(sb, type, "    ");
                    sb.AppendLine();
                }
                CloseNamespace(sb, group.Key);
            }

            return sb.ToString();
        }

        private static void OpenNamespace(StringBuilder sb, string ns)
        {
            sb.AppendLine(ns.Length == 0 ? "// global namespace" : $"namespace {ns}");
            if (ns.Length > 0) sb.AppendLine("{");
        }

        private static void CloseNamespace(StringBuilder sb, string ns)
        {
            if (ns.Length > 0) sb.AppendLine("}");
        }

        private static void GenerateTrackingPropertyEnum(StringBuilder sb, List<TrackedTypeInfo> allTypes, string indent)
        {
            sb.AppendLine($"{indent}/// <summary>");
            sb.AppendLine($"{indent}/// Unified tracking property IDs for all [Tracked] fields.");
            sb.AppendLine($"{indent}/// </summary>");
            sb.AppendLine($"{indent}public enum TrackingProperty");
            sb.AppendLine($"{indent}{{");

            foreach (var type in allTypes)
            {
                sb.AppendLine($"{indent}    // {type.TypeName} fields (base: {type.FieldIdBase})");
                for (int i = 0; i < type.Fields.Count; i++)
                {
                    var field = type.Fields[i];
                    var enumName = $"{type.EnumPrefix}_{field.PropertyName}";
                    var value = type.FieldIdBase + i;
                    sb.AppendLine($"{indent}    {enumName} = {value},");
                }
                sb.AppendLine();
            }

            sb.AppendLine($"{indent}}}");
        }

        private static string GetChangeValueFactory(string typeFullName)
        {
            return typeFullName switch
            {
                "int" or "System.Int32" => "ChangeValue.From",
                "long" or "System.Int64" => "ChangeValue.From",
                "float" or "System.Single" => "ChangeValue.From",
                "double" or "System.Double" => "ChangeValue.From",
                "bool" or "System.Boolean" => "ChangeValue.From",
                "string" or "System.String" => "ChangeValue.From",
                _ => "ChangeValue.FromObject"
            };
        }

        private static void GeneratePartialClass(StringBuilder sb, TrackedTypeInfo type, string indent, string enumFqn)
        {
            var ii = indent + "    ";
            var iii = ii + "    ";

            sb.AppendLine($"{indent}public partial class {type.TypeName}");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{ii}/// <summary>Tracked type ID for ChangeTracker subscriptions.</summary>");
            sb.AppendLine($"{ii}public const int TrackedTypeId = {type.FieldIdBase};");
            sb.AppendLine();

            foreach (var field in type.Fields)
            {
                var enumValue = $"(int){enumFqn}.{type.EnumPrefix}_{field.PropertyName}";
                var factory = GetChangeValueFactory(field.TypeFullName);

                sb.AppendLine($"{ii}[MemoryPack.MemoryPackIgnore, MessagePack.IgnoreMember]");
                sb.AppendLine($"{ii}public {field.TypeFullName} {field.PropertyName}");
                sb.AppendLine($"{ii}{{");
                sb.AppendLine($"{iii}get => {field.FieldName};");
                sb.AppendLine($"{iii}set");
                sb.AppendLine($"{iii}{{");
                sb.AppendLine($"{iii}    if (EqualityComparer<{field.TypeFullName}>.Default.Equals({field.FieldName}, value)) return;");
                sb.AppendLine($"{iii}    var _tracker = ChangeTracker.Current;");
                sb.AppendLine($"{iii}    if (_tracker != null)");
                sb.AppendLine($"{iii}        _tracker.RecordFieldChange(this, TrackedTypeId, {enumValue}, {factory}({field.FieldName}), {factory}(value));");
                sb.AppendLine($"{iii}    {field.FieldName} = value;");
                sb.AppendLine($"{iii}}}");
                sb.AppendLine($"{ii}}}");
                sb.AppendLine();
            }

            sb.AppendLine($"{indent}}}");
        }

        private static void GenerateSubscriptionClass(StringBuilder sb, TrackedTypeInfo type, string indent)
        {
            var ii = indent + "    ";

            sb.AppendLine($"{indent}/// <summary>");
            sb.AppendLine($"{indent}/// Static type-level subscription for <see cref=\"{type.TypeName}\"/> [Tracked] field changes.");
            sb.AppendLine($"{indent}/// </summary>");
            sb.AppendLine($"{indent}public static class Tracked{type.TypeName}");
            sb.AppendLine($"{indent}{{");

            sb.AppendLine($"{ii}private static Action<ChangeTreeArgs>? _handler;");
            sb.AppendLine();

            sb.AppendLine($"{ii}/// <summary>Fires when any {type.TypeName} [Tracked] field changes during a dispatched method.</summary>");
            sb.AppendLine($"{ii}public static event Action<ChangeTreeArgs>? OnChanged;");
            sb.AppendLine();

            sb.AppendLine($"{ii}/// <summary>Register this subscription with ChangeTracker. Call once at startup.</summary>");
            sb.AppendLine($"{ii}public static void Register()");
            sb.AppendLine($"{ii}{{");
            // Idempotent: a second call would overwrite _handler and leave the first delegate
            // subscribed forever, with Unregister no longer able to reach it.
            sb.AppendLine($"{ii}    if (_handler != null) return;");
            sb.AppendLine($"{ii}    _handler = args => OnChanged?.Invoke(args);");
            sb.AppendLine($"{ii}    ChangeTracker.Subscribe({type.TypeName}.TrackedTypeId, _handler);");
            sb.AppendLine($"{ii}}}");
            sb.AppendLine();

            sb.AppendLine($"{ii}/// <summary>Unregister this subscription.</summary>");
            sb.AppendLine($"{ii}public static void Unregister()");
            sb.AppendLine($"{ii}{{");
            sb.AppendLine($"{ii}    if (_handler != null)");
            sb.AppendLine($"{ii}    {{");
            sb.AppendLine($"{ii}        ChangeTracker.Unsubscribe({type.TypeName}.TrackedTypeId, _handler);");
            sb.AppendLine($"{ii}        _handler = null;");
            sb.AppendLine($"{ii}    }}");
            sb.AppendLine($"{ii}}}");

            sb.AppendLine($"{indent}}}");
        }
    }
}
