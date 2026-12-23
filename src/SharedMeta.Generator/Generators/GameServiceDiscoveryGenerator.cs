using System.Text;
using System.Linq;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Information about a method signature for hash validation.
    /// </summary>
    public class MethodSignatureInfo
    {
        public string ServiceName { get; set; } = "";
        public string MethodAlias { get; set; } = "";
        public string SignatureString { get; set; } = "";
        public ulong SignatureHash { get; set; }
        public bool IsQuery { get; set; }
        public bool IsOpenAccess { get; set; }

        /// <summary>True if <c>[MetaMethod(Signal = true)]</c> — fire-and-forget void.</summary>
        public bool IsSignal { get; set; }

        /// <summary>
        /// True if <c>[MetaMethod(Mode = ExecutionMode.LocalQuery)]</c> — a synchronous, no-RPC read
        /// over the client's local state. It never reaches the server, so it is excluded from the
        /// server <c>DispatchCall</c> switch and the per-service dispatcher switch. Its
        /// <c>GameMethodIds</c> constant is still emitted (id-space stays stable) but unused server-side.
        /// </summary>
        public bool IsLocalQuery { get; set; }

        /// <summary>True if the method carries <c>[NoMigrate]</c>.</summary>
        public bool SkipMigration { get; set; }

        /// <summary>Schema cap declared via <c>[MinStateVersion(N)]</c>; null when uncapped.</summary>
        public int? MinStateVersion { get; set; }

        /// <summary><c>ExecutionMode</c> member name from <c>[MetaMethod(Mode = …)]</c>; null when not set.</summary>
        public string? DeclaredMode { get; set; }

        /// <summary>
        /// Permissions from <c>[RequirePermission]</c> on the method or its declaring interface —
        /// any one of them admits a client-originated call. Empty when the method is ungated, which
        /// is the default and emits no gate at all.
        /// </summary>
        public string[] RequiredPermissions { get; set; } = System.Array.Empty<string>();

        /// <summary>
        /// Mirror of <c>[MetaMethod(GenerateClientApi = ...)]</c>. Default true.
        /// When false: client API is not generated AND direct client-originated RPC is rejected
        /// at the EntityGrain entry points (HandleCallAsync / HandleQueryAsync / HandleSignalAsync)
        /// via the generated <c>IsClientCallable</c> override. Cross-entity and sibling calls
        /// remain available because they don't traverse the client-RPC boundary.
        /// </summary>
        public bool GenerateClientApi { get; set; } = true;

        /// <summary>0.22.0+: <c>[MetaMethod(Version = N)]</c>. Default 0 (legacy/unversioned).</summary>
        public int Version { get; set; }

        /// <summary>0.22.0+: <c>[MetaMethod(MinCompatibleVersion = N)]</c>. Default 0 — no
        /// compatibility floor (any client version may call this method body locally).</summary>
        public int MinCompatibleVersion { get; set; }

        /// <summary>0.22.0+: FNV-1a hash over canonical parameter-type sequence ("p1,p2,...->R").
        /// Used by the Stage 6 compute pipeline to detect signature drift even when
        /// <c>(Alias, Version)</c> happens to match. Distinct from <see cref="SignatureHash"/>,
        /// which is per-fully-qualified-method (includes service + method names).</summary>
        public ulong ArgHash { get; set; }

        /// <summary>Fully-qualified <c>[ServiceConfig]</c> classes this method's service binds.
        /// Mirrors <see cref="DiscoveredServiceInfo.ConfigTypeFullNames"/>. Used by
        /// <c>EntityGrain</c>'s per-entity boundary compute to find services affected by a
        /// <c>[MetaConfigStructureBoundary]</c> trigger.</summary>
        public List<string> ConfigTypeFullNames { get; set; } = new();

        /// <summary>0.24.2+ Service-level: the server can produce a patch for this method under
        /// force-patch (the <c>{Impl}_PatchTracked</c> copy exists). Projected from
        /// <see cref="DiscoveredServiceInfo.PatchTrackingAvailable"/>; emitted onto
        /// <c>ServerMethodEntry.PatchTrackingAvailable</c>.</summary>
        public bool PatchTrackingAvailable { get; set; }

        /// <summary>0.26.6+ <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c>.
        /// Stored as int (matches enum byte value) for codegen purposes; emitted onto
        /// <c>ServerMethodEntry.DeepStateCheck</c> as the typed enum.</summary>
        public int DeepStateCheck { get; set; }

        /// <summary>
        /// Resolved <c>MetaMetrics</c> value (method attribute, else service attribute) as int.
        /// Telemetry only — never folded into a signature hash.
        /// </summary>
        public int Metrics { get; set; }

        /// <summary>Resolved <c>Idempotent</c> (method, else service; Optimistic and CrossOptimistic only). Not hashed.</summary>
        public bool Idempotent { get; set; }
    }

    /// <summary>
    /// Information about a discovered service for the GameServiceDiscovery generator.
    /// </summary>
    public class DiscoveredServiceInfo
    {
        public string InterfaceName { get; set; } = "";
        public string InterfaceFullName { get; set; } = "";
        public string? StateTypeName { get; set; }
        public string? StateTypeFullName { get; set; }
        public string Namespace { get; set; } = "";
        public List<MethodSignatureInfo> MethodSignatures { get; set; } = new();

        /// <summary>Fully-qualified config classes bound to this service via
        /// <c>[ServiceConfig]</c>, in declaration order. Emitted onto
        /// <c>ServerMethodEntry.ConfigTypeFullNames</c> so EntityGrain can map config-boundary
        /// triggers back to affected services.</summary>
        public List<string> ConfigTypeFullNames { get; set; } = new();

        /// <summary><c>[MetaConfigStructureBoundary]</c> declarations harvested from every config
        /// class the service binds. Each entry contributes a row to
        /// <c>MetaServerSignature.ConfigBoundaries</c>.</summary>
        public List<ConfigBoundaryInfo> ConfigBoundaries { get; set; } = new();

        /// <summary>0.24.2+ Service is force-patch-able and did not opt out of patch tracking, so
        /// the server can serve a state diff for force-patch clients. See <c>PatchTrackingPolicy</c>.</summary>
        public bool PatchTrackingAvailable { get; set; }

        /// <summary>
        /// Configured <c>[OfflineReplay(MaxWindowSeconds = N)]</c> on this service's state class.
        /// 0 when absent or disabled.
        /// </summary>
        public int OfflineReplayWindowSeconds { get; set; }
    }

    /// <summary>
    /// generator-side mirror of <c>SharedMeta.Server.Core.Session.ConfigBoundaryEntry</c>.
    /// Lives in the generator project to avoid coupling generator code to the server runtime;
    /// projected into the emitted code via the standard <c>global::</c> path.
    /// </summary>
    public class ConfigBoundaryInfo
    {
        public string ConfigTypeFullName { get; set; } = "";
        public string MinConfigVersion { get; set; } = "";
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// Generates GameServiceDiscovery abstract class that provides:
    /// - Service name to state type mapping
    /// - State type name to Type resolution
    /// - Centralized service metadata for SessionManager and EntityGrain
    /// </summary>
    public static class GameServiceDiscoveryGenerator
    {
        /// <summary>
        /// Analyze a [MetaService] interface and extract info for discovery.
        /// </summary>
        public static DiscoveredServiceInfo? Analyze(INamedTypeSymbol symbol, Compilation? compilation = null)
        {
            // Check for [MetaService] attribute
            var attr = symbol.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaServiceAttribute");
            if (attr == null) return null;

            var info = new DiscoveredServiceInfo
            {
                InterfaceName = symbol.Name,
                InterfaceFullName = symbol.ToDisplayString(),
                Namespace = symbol.ContainingNamespace.ToDisplayString()
            };

            // Get state type from attribute
            var stateTypeArg = attr.NamedArguments.FirstOrDefault(a => a.Key == "StateType");
            if (stateTypeArg.Value.Value is INamedTypeSymbol stateType)
            {
                info.StateTypeName = stateType.Name;
                info.StateTypeFullName = stateType.ToDisplayString();
                info.OfflineReplayWindowSeconds = OfflineReplayScopeValidator.ReadMaxWindowSeconds(stateType);
            }

            // Harvest [MetaConfigStructureBoundary] from every config class the service binds.
            // Used for force-ServerPatch decisions when a client's resolved version of that config
            // sits below the declared structural break.
            foreach (var scAttr in symbol.GetAttributes()
                .Where(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.ServiceConfigAttribute"))
            {
                if (scAttr.ConstructorArguments.Length == 0
                    || scAttr.ConstructorArguments[0].Value is not INamedTypeSymbol configType)
                    continue;
                // The runtime compares these with Type.FullName (pins, ByConfigType), where a nested
                // config is "Outer+Inner" — the display string's "Outer.Inner" would never match.
                var configTypeName = RuntimeFullName(configType);
                if (info.ConfigTypeFullNames.Contains(configTypeName)) continue;
                info.ConfigTypeFullNames.Add(configTypeName);
                foreach (var boundary in configType.GetAttributes()
                    .Where(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaConfigStructureBoundaryAttribute"))
                {
                    var minVer = boundary.ConstructorArguments.Length > 0
                        ? boundary.ConstructorArguments[0].Value as string ?? ""
                        : "";
                    var reasonArg = boundary.NamedArguments.FirstOrDefault(a => a.Key == "Reason");
                    var reason = !reasonArg.Value.IsNull && reasonArg.Value.Value is string r ? r : "";
                    info.ConfigBoundaries.Add(new ConfigBoundaryInfo
                    {
                        ConfigTypeFullName = configTypeName,
                        MinConfigVersion = minVer,
                        Reason = reason,
                    });
                }
            }

            // Force-patch-able services get a {Impl}_PatchTracked copy (unless opted out)
            // so the server can emit a real diff under force-patch. The same flag tells negotiation
            // whether a ForceServerPatch verdict is serveable or must degrade to Reject.
            info.PatchTrackingAvailable = PatchTrackingPolicy.PatchTrackingAvailable(symbol);

            var serviceMetricsArg = attr.NamedArguments.FirstOrDefault(a => a.Key == "Metrics");
            int serviceMetrics = !serviceMetricsArg.Value.IsNull && serviceMetricsArg.Value.Value is int sm ? sm : 0;

            // Collect method signatures for hash validation. Methods whose contract is inherited
            // from a base interface are declared on the implementing class instead — they must be
            // in this list or they would get no method id, and every other generator switches on
            // ids emitted here.
            var surface = symbol.GetMembers().OfType<IMethodSymbol>().ToList();
            if (compilation != null)
                surface.AddRange(ImplDeclaredMethods.SymbolsForService(symbol, compilation));

            foreach (var member in surface)
            {
                if (member.MethodKind != MethodKind.Ordinary) continue;

                // Get method alias + 0.22.0 versioning args from [MetaMethod] attribute
                var metaMethodAttr = member.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaMethodAttribute");

                var methodAlias = member.Name;
                int methodVersion = 0;
                int minCompatibleVersion = 0;
                bool generateClientApi = true;
                int deepStateCheck = 0; // SnapshotTiming.None
                int metrics = serviceMetrics;
                string? declaredMode = null;
                if (metaMethodAttr != null)
                {
                    var aliasArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "Alias");
                    if (!aliasArg.Value.IsNull && aliasArg.Value.Value is string alias && !string.IsNullOrEmpty(alias))
                    {
                        methodAlias = alias;
                    }
                    var versionArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "Version");
                    if (!versionArg.Value.IsNull && versionArg.Value.Value is int v) methodVersion = v;
                    var minCompatArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "MinCompatibleVersion");
                    if (!minCompatArg.Value.IsNull && minCompatArg.Value.Value is int mcv) minCompatibleVersion = mcv;
                    // Resolved through the shared rule so the server signature advertises the same
                    // client-callability the dispatcher gate enforces — including modes that are
                    // server-only without an explicit flag.
                    generateClientApi = !MetaMethodFacts.IsClientApiSuppressed(member);
                    // SnapshotTiming enum value comes through as int from attribute args.
                    deepStateCheck = MetaMethodFacts.NamedInt(metaMethodAttr, "DeepStateCheck") ?? 0;
                    var metricsArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "Metrics");
                    if (!metricsArg.Value.IsNull && metricsArg.Value.Value is int mm && mm != 0) metrics = mm;

                    declaredMode = MetaMethodFacts.DeclaredModeName(metaMethodAttr);
                }

                var signatureString = SignatureHashGenerator.BuildSignatureString(info.InterfaceName, methodAlias, member);
                var signatureHash = SignatureHashGenerator.ComputeFnv1aHash(signatureString);

                // ArgHash — the wire shape of parameters + return, no service/method name. Detects
                // signature drift even when (Alias, Version) match.
                var argHash = SignatureHashGenerator.ComputeFnv1aHash(
                    SignatureHashGenerator.BuildArgShape(member, compilation));

                info.MethodSignatures.Add(new MethodSignatureInfo
                {
                    ServiceName = info.InterfaceName,
                    MethodAlias = methodAlias,
                    SignatureString = signatureString,
                    SignatureHash = signatureHash,
                    Version = methodVersion,
                    MinCompatibleVersion = minCompatibleVersion,
                    ArgHash = argHash,
                    GenerateClientApi = generateClientApi,
                    ConfigTypeFullNames = info.ConfigTypeFullNames,
                    PatchTrackingAvailable = info.PatchTrackingAvailable,
                    DeepStateCheck = deepStateCheck,
                    RequiredPermissions = MetaMethodFacts.ReadRequiredPermissions(member, symbol).Names,
                    DeclaredMode = declaredMode,
                    Metrics = metrics,
                    Idempotent = MetaMethodFacts.IsIdempotent(member, symbol),
                });
            }

            return info;
        }

        /// <summary>
        /// Generate the GameServiceDiscovery abstract class and concrete implementations.
        /// </summary>
        public static string Generate(string rootNamespace, IEnumerable<DiscoveredServiceInfo> services, ushort idStart = 0)
        {
            var serviceList = services.Where(s => s.StateTypeFullName != null).ToList();
            if (serviceList.Count == 0) return "";
            var methodCount = serviceList.SelectMany(s => s.MethodSignatures).Count();
            // Ids would wrap past 0xFFFF. SHMETA_ID_OVERFLOW already fails the build; number from 0
            // so it stays the only error instead of a cascade of duplicate ids.
            if (idStart + methodCount - 1 >= 0xFFFF) idStart = 0;

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using SharedMeta.Core;");
            sb.AppendLine();

            // Collect all unique namespaces
            var namespaces = serviceList
                .Select(s => s.Namespace)
                .Distinct()
                .OrderBy(n => n);
            foreach (var ns in namespaces)
            {
                if (ns != rootNamespace)
                {
                    sb.AppendLine($"using {ns};");
                }
            }

            // Read by assemblies that reference this one: id-range and namespace checks, and where
            // the discovery class lives.
            var markerNamespaces = string.Join(", ", serviceList.Select(s => s.Namespace).Distinct()
                .OrderBy(n => n, System.StringComparer.Ordinal).Select(n => $"\"{n}\""));
            sb.AppendLine($"[assembly: global::SharedMeta.Core.MetaServiceAssembly({idStart}, {methodCount}, \"{rootNamespace}\", {markerNamespaces})]");

            sb.AppendLine();
            sb.AppendLine($"namespace {rootNamespace}");
            sb.AppendLine("{");

            // Generate abstract base class
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Base class for game service discovery.");
            sb.AppendLine("    /// Provides service name to state type mapping and other metadata.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public abstract partial class GameServiceDiscoveryBase");
            sb.AppendLine("    {");

            // State type dictionary
            sb.AppendLine("        /// <summary>Maps service interface name to state type.</summary>");
            sb.AppendLine("        protected static readonly Dictionary<string, Type> _serviceToStateType = new()");
            sb.AppendLine("        {");
            foreach (var service in serviceList)
            {
                sb.AppendLine($"            {{ \"{service.InterfaceName}\", typeof({service.StateTypeFullName}) }},");
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // State type name to type dictionary — deduplicate by state full name so multiple
            // services on the same state don't emit duplicate dictionary entries (cctor throw).
            sb.AppendLine("        /// <summary>Maps state type name (simple or full) to Type.</summary>");
            sb.AppendLine("        protected static readonly Dictionary<string, Type> _stateTypeByName = new()");
            sb.AppendLine("        {");
            foreach (var service in serviceList.GroupBy(s => s.StateTypeFullName).Select(g => g.First()))
            {
                sb.AppendLine($"            {{ \"{service.StateTypeName}\", typeof({service.StateTypeFullName}) }},");
                if (service.StateTypeName != service.StateTypeFullName)
                {
                    sb.AppendLine($"            {{ \"{service.StateTypeFullName}\", typeof({service.StateTypeFullName}) }},");
                }
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // Service interface type dictionary
            sb.AppendLine("        /// <summary>Maps service interface name to interface type.</summary>");
            sb.AppendLine("        protected static readonly Dictionary<string, Type> _serviceInterfaceTypes = new()");
            sb.AppendLine("        {");
            foreach (var service in serviceList)
            {
                sb.AppendLine($"            {{ \"{service.InterfaceName}\", typeof({service.InterfaceFullName}) }},");
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // All state types list
            sb.AppendLine("        /// <summary>All registered state types.</summary>");
            sb.AppendLine("        public static IReadOnlyList<Type> AllStateTypes { get; } = new Type[]");
            sb.AppendLine("        {");
            var stateTypes = serviceList.Select(s => s.StateTypeFullName).Distinct().ToList();
            foreach (var stateType in stateTypes)
            {
                sb.AppendLine($"            typeof({stateType}),");
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // Methods
            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Get the state type for a service interface.");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        public static Type? GetStateTypeForService(string serviceName)");
            sb.AppendLine("        {");
            sb.AppendLine("            return _serviceToStateType.TryGetValue(serviceName, out var type) ? type : null;");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Get a state type by its name (simple or fully qualified).");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        public static Type? GetStateType(string stateTypeName)");
            sb.AppendLine("        {");
            sb.AppendLine("            return _stateTypeByName.TryGetValue(stateTypeName, out var type) ? type : null;");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Get the service interface type by name.");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        public static Type? GetServiceInterfaceType(string serviceName)");
            sb.AppendLine("        {");
            sb.AppendLine("            return _serviceInterfaceTypes.TryGetValue(serviceName, out var type) ? type : null;");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Check if a state type is registered.");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        public static bool IsKnownStateType(string stateTypeName)");
            sb.AppendLine("        {");
            sb.AppendLine("            return _stateTypeByName.ContainsKey(stateTypeName);");
            sb.AppendLine("        }");
            sb.AppendLine();

            // Emit the per-service signatures consumed by the 0.22+ negotiation flow.
            // Legacy "MethodSignatures dictionary + GetMethodSignatures()" emit was removed —
            // SessionConnectRequest no longer carries that field; the validator path was dead.
            EmitClientSignature(sb, serviceList.SelectMany(s => s.MethodSignatures).ToList(), serviceList, rootNamespace, idStart);
            sb.AppendLine("    }");

            sb.AppendLine("}");

            return sb.ToString();
        }

        /// <summary>
        /// Emits a <c>public static readonly MetaClientSignature ClientSignature</c>
        /// on <c>GameServiceDiscoveryBase</c>. The constant is what the client transmits in
        /// <c>SessionConnectRequest.ClientSignatureHash</c> (phase-1) and inside
        /// <c>RegisterClientSignatureRequest.Signature</c> (phase-2). Identical bits across
        /// every client build that ships the same set of <c>[MetaMethod]</c> declarations.
        /// </summary>
        private static void EmitClientSignature(StringBuilder sb, List<MethodSignatureInfo> allSignatures, List<DiscoveredServiceInfo> services, string rootNamespace, ushort idStart)
        {
            // Sort by (ServiceName, Alias, Version) for canonical form. Signal/query methods are
            // included — they're still part of the client's protocol surface and the server may
            // reject them too (e.g. structural break to a signal arg shape).
            var sorted = allSignatures
                .OrderBy(s => s.ServiceName, System.StringComparer.Ordinal)
                .ThenBy(s => s.MethodAlias, System.StringComparer.Ordinal)
                .ThenBy(s => s.Version)
                .ToList();

            // Must produce exactly MetaClientSignature.ComputeHash: the server recomputes it from
            // the registered content and refuses a mismatch.
            var canonicalSb = new StringBuilder();
            foreach (var s in sorted)
            {
                if (canonicalSb.Length > 0) canonicalSb.Append('|');
                canonicalSb.Append(s.ServiceName).Append('.').Append(s.MethodAlias)
                    .Append('@').Append(s.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('#').Append(s.ArgHash.ToString("X16", System.Globalization.CultureInfo.InvariantCulture));
            }
            // State types: the index is the wire id, so a different list must be a different
            // signature — otherwise the server would serve an annotation built for another mapping.
            var stateTypes = CanonicalStateTypes(services);
            canonicalSb.Append("||states=");
            foreach (var st in stateTypes)
                canonicalSb.Append(st).Append(';');
            // Ids are part of the cached annotation (id translation tables): ids other than 0..N-1
            // are listed, so a moved range is a new signature and the default range keeps its hash.
            if (idStart != 0 && sorted.Count > 0)   // no methods: no ids to differ, as at runtime
            {
                canonicalSb.Append("||ids=");
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (i > 0) canonicalSb.Append(',');
                    canonicalSb.Append((idStart + i).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            var signatureHash = SignatureHashGenerator.ComputeContentHash(canonicalSb.ToString());

            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Compile-time client signature. Stable across builds that ship the");
            sb.AppendLine("        /// same set of <c>[MetaMethod]</c> declarations under identical (Alias, Version)");
            sb.AppendLine("        /// tuples and parameter shapes. The hash drives the SessionConnect compatibility");
            sb.AppendLine("        /// handshake — see <c>SessionConnectRequest.ClientSignatureHash</c>.");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        public static readonly global::SharedMeta.Core.Transport.MetaClientSignature ClientSignature =");
            sb.AppendLine("            new global::SharedMeta.Core.Transport.MetaClientSignature");
            sb.AppendLine("            {");
            sb.AppendLine($"                SignatureHash = {SignatureHashGenerator.FormatHashLiteral(signatureHash)},");
            sb.AppendLine("                KnownMethods = new System.Collections.Generic.List<global::SharedMeta.Core.Transport.KnownMethodEntry>");
            sb.AppendLine("                {");
            // Client-side global index — stable per client build, canonical sort order.
            // Used as wire identifier in RpcCall.MethodId; server translates to its own
            // server-side index via the per-signature clientToServer map.
            ushort cIdx = idStart;
            foreach (var s in sorted)
            {
                sb.AppendLine("                    new global::SharedMeta.Core.Transport.KnownMethodEntry");
                sb.AppendLine("                    {");
                sb.AppendLine($"                        ServiceName = \"{s.ServiceName}\",");
                sb.AppendLine($"                        Alias = \"{s.MethodAlias}\",");
                sb.AppendLine($"                        Version = {s.Version},");
                sb.AppendLine($"                        ArgHash = {SignatureHashGenerator.FormatHashLiteral(s.ArgHash)},");
                sb.AppendLine($"                        GlobalIndex = {cIdx},");
                sb.AppendLine("                    },");
                cIdx++;
            }
            sb.AppendLine("                },");
            EmitStateTypeList(sb, "KnownStateTypes", "System.Collections.Generic.List<string>", stateTypes);
            sb.AppendLine("            };");
            sb.AppendLine();

            // Emit flat constants in {rootNamespace}.Generated.GameMethodIds. The
            // per-assembly namespace is required because each assembly that runs this generator
            // produces its own table (ids assigned in canonical sort order over THAT assembly's
            // [MetaMethod] declarations) — a shared SharedMeta.Generated namespace would clash
            // whenever a project references two such assemblies. Cross-assembly consumers
            // qualify the reference by the owning assembly's root namespace; same-assembly
            // generated code (signature emit + per-service dispatcher / apiclient / recorder)
            // computes the same namespace from the service interface's containing namespace.
            sb.AppendLine("    }   // close GameServiceDiscoveryBase");
            sb.AppendLine("}   // close rootNamespace");
            sb.AppendLine();

            // Emit the table into EVERY namespace that declares a service, not just the root.
            //
            // Consumers reference it as {own interface's namespace}.Generated.GameMethodIds —
            // that is what the dispatcher, api-client, query, server-api and recorder emitters all
            // compute, because a per-service emitter sees only its own interface and has no way to
            // learn which namespace the collected set happened to pick as root. Emitting one copy
            // under the first-collected namespace therefore only compiled while the whole assembly
            // lived in a single namespace; a second one produced CS0234 for whichever namespace
            // lost the race, and which one that was depended on collection order.
            //
            // The copies cannot drift: every one is written from the same canonical sort below, so
            // the constants agree by construction. They are `const`, so the duplication costs
            // nothing at runtime — the values are inlined at every use site.
            //
            // The per-assembly namespace itself is still required: each assembly running this
            // generator produces its own table (ids assigned over THAT assembly's [MetaMethod]
            // declarations), so a shared SharedMeta.Generated namespace would clash whenever a
            // project references two of them. Cross-assembly consumers keep qualifying by the
            // owning assembly's root namespace, which is one of the namespaces emitted here.
            var idNamespaces = new SortedSet<string>(System.StringComparer.Ordinal) { rootNamespace };
            foreach (var s in services)
            {
                if (!string.IsNullOrEmpty(s.Namespace)) idNamespaces.Add(s.Namespace);
            }

            foreach (var ns in idNamespaces)
            {
                sb.AppendLine($"namespace {ns}.Generated");
                sb.AppendLine("{");
                sb.AppendLine("    /// <summary>");
                sb.AppendLine("    /// Compile-time table of client-side method ids. Each constant equals the");
                sb.AppendLine("    /// method's <c>GlobalIndex</c> in the client signature's KnownMethods.");
                sb.AppendLine("    /// Generated client code passes these into <c>RpcCall.MethodId</c> on the wire.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine("    public static class GameMethodIds");
                sb.AppendLine("    {");
                ushort kIdx = idStart;
                foreach (var s in sorted)
                {
                    var safeName = SignatureHashGenerator.MakeMethodIdConstName(s.ServiceName, s.MethodAlias, s.Version);
                    sb.AppendLine($"        public const ushort {safeName} = {kIdx};");
                    kIdx++;
                }
                sb.AppendLine("    }");
                sb.AppendLine("}");
                sb.AppendLine();
            }

            // Auto-publish ClientSignature into MetaClientSignature.Default so consumers
            // don't have to wire MetaClientOptions.ClientSignature by hand (0.24 dispatch requires
            // a negotiated signature). On net5+ a ModuleInitializer publishes it at module load.
            // Unity (netstandard, no built-in ModuleInitializerAttribute, and shared asmdefs may
            // be "no engine references" so no UnityEngine either) relies on the publish emitted into
            // RegisterAllServices instead — called before ConnectAsync, and the dispatcher resolves
            // the default at connect time. Layer-neutral (SharedMeta.Core), so it also compiles into
            // the server assembly where it just sets an unused static. Explicit option still wins;
            // several service assemblies each add theirs and the default is their merge.
            sb.AppendLine("#if NET5_0_OR_GREATER");
            sb.AppendLine($"namespace {rootNamespace}.Generated");
            sb.AppendLine("{");
            sb.AppendLine("    internal static class __ClientSignatureAutoInit");
            sb.AppendLine("    {");
            sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
            sb.AppendLine("        internal static void Register()");
            sb.AppendLine($"            => global::SharedMeta.Core.Transport.ClientSignatureDefault.Add(global::{rootNamespace}.GameServiceDiscoveryBase.ClientSignature);");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine("#endif");
            sb.AppendLine();

            // Re-open rootNamespace + GameServiceDiscoveryBase so the server signature emit
            // below continues to live inside GameServiceDiscoveryBase as before.
            sb.AppendLine($"namespace {rootNamespace}");
            sb.AppendLine("{");
            sb.AppendLine("    public abstract partial class GameServiceDiscoveryBase");
            sb.AppendLine("    {");

            // Server-side mirror — same data plus MinCompatibleVersion + GenerateClientApi.
            // Lives in SharedMeta.Core.Transport (shared namespace) so the same generated
            // code compiles on client, server, and Unity — no preprocessor gating needed.
            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Server-side mirror of the same protocol surface, enriched with");
            sb.AppendLine("        /// <c>MinCompatibleVersion</c> and <c>GenerateClientApi</c> per method, plus");
            sb.AppendLine("        /// <c>[MetaConfigStructureBoundary]</c> declarations harvested from every bound");
            sb.AppendLine("        /// config class. Consumed by the Stage 6 capabilities compute pipeline.");
            sb.AppendLine("        /// </summary>");
            // Server signature hash: canonical string includes per-method server-only
            // fields (MinCompatibleVersion, GenerateClientApi, ConfigTypeFullNames) plus the
            // config-boundary tuples. Any of these changing across server builds invalidates the
            // client-side ClientSignatureAnnotated cache via SessionConnectResponse.ServerSignatureHash.
            var serverCanonicalSb = new StringBuilder();
            foreach (var s in sorted)
            {
                if (serverCanonicalSb.Length > 0) serverCanonicalSb.Append('|');
                serverCanonicalSb.Append(s.ServiceName).Append('.').Append(s.MethodAlias)
                    .Append('@').Append(s.Version)
                    .Append('#').Append(s.ArgHash.ToString("X16"))
                    .Append('!').Append(s.MinCompatibleVersion)
                    .Append('?').Append(s.GenerateClientApi ? '1' : '0')
                    .Append('~').Append(string.Join(",", s.ConfigTypeFullNames))
                    .Append('^').Append(s.PatchTrackingAvailable ? '1' : '0');
            }
            // Boundary tuples folded in after method list, sorted same as we emit them below.
            var serverBoundariesForHash = services
                .SelectMany(s => s.ConfigBoundaries)
                .GroupBy(b => (b.ConfigTypeFullName, b.MinConfigVersion))
                .Select(g => g.First())
                .OrderBy(b => b.ConfigTypeFullName, System.StringComparer.Ordinal)
                .ThenBy(b => b.MinConfigVersion, System.StringComparer.Ordinal)
                .ToList();
            serverCanonicalSb.Append("||boundaries=");
            foreach (var b in serverBoundariesForHash)
                serverCanonicalSb.Append(b.ConfigTypeFullName).Append('@').Append(b.MinConfigVersion).Append(';');
            // State-type ids are part of the annotation (ServerToClientStateTypes).
            serverCanonicalSb.Append("||states=");
            foreach (var st in stateTypes)
                serverCanonicalSb.Append(st).Append(';');
            if (idStart != 0) serverCanonicalSb.Append("||idstart=").Append(idStart);
            var serverSignatureHash = SignatureHashGenerator.ComputeFnv1aHash(serverCanonicalSb.ToString());

            sb.AppendLine("        public static readonly global::SharedMeta.Core.Transport.MetaServerSignature ServerSignature =");
            sb.AppendLine("            new global::SharedMeta.Core.Transport.MetaServerSignature");
            sb.AppendLine("            {");
            sb.AppendLine($"                SignatureHash = {SignatureHashGenerator.FormatHashLiteral(serverSignatureHash)},");
            sb.AppendLine("                Methods = new System.Collections.Generic.List<global::SharedMeta.Core.Transport.ServerMethodEntry>");
            sb.AppendLine("                {");
            // State type per service, so a server-side holder of a bare methodId can address the
            // owning entity. Deliberately NOT folded into serverSignatureHash: it says nothing
            // about what a client may call, so folding it in would invalidate every cached
            // annotation for a purely server-internal lookup.
            var stateTypeByService = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (var svc in services)
            {
                if (!string.IsNullOrEmpty(svc.InterfaceName) && !string.IsNullOrEmpty(svc.StateTypeFullName))
                    stateTypeByService[svc.InterfaceName] = svc.StateTypeFullName!;
            }
            // Global index assigned in canonical sort order — stable per server build.
            // Used as the server-side dispatch key (jump table on ushort) and as the
            // wire identifier after capability negotiation translates client local ids.
            ushort gIdx = idStart;
            foreach (var s in sorted)
            {
                sb.AppendLine("                    new global::SharedMeta.Core.Transport.ServerMethodEntry");
                sb.AppendLine("                    {");
                sb.AppendLine($"                        ServiceName = \"{s.ServiceName}\",");
                sb.AppendLine($"                        StateTypeName = \"{(stateTypeByService.TryGetValue(s.ServiceName, out var stFqn) ? stFqn : "")}\",");
                sb.AppendLine($"                        Alias = \"{s.MethodAlias}\",");
                sb.AppendLine($"                        Version = {s.Version},");
                sb.AppendLine($"                        MinCompatibleVersion = {s.MinCompatibleVersion},");
                sb.AppendLine($"                        ArgHash = {SignatureHashGenerator.FormatHashLiteral(s.ArgHash)},");
                sb.AppendLine($"                        GenerateClientApi = {(s.GenerateClientApi ? "true" : "false")},");
                if (s.ConfigTypeFullNames.Count > 0)
                    sb.AppendLine($"                        ConfigTypeFullNames = new string[] {{ {string.Join(", ", s.ConfigTypeFullNames.Select(t => "\"" + t + "\""))} }},");
                sb.AppendLine($"                        PatchTrackingAvailable = {(s.PatchTrackingAvailable ? "true" : "false")},");
                sb.AppendLine($"                        DeepStateCheck = (global::SharedMeta.Core.SnapshotTiming){s.DeepStateCheck},");
                // Mode, Metrics and Idempotent are server-side policy/telemetry: deliberately absent from serverCanonicalSb.
                sb.AppendLine($"                        Mode = global::SharedMeta.Core.ExecutionMode.{s.DeclaredMode ?? "Optimistic"},");
                if (s.Idempotent)
                    sb.AppendLine("                        Idempotent = true,");
                if (s.Metrics != 0)
                    sb.AppendLine($"                        Metrics = (global::SharedMeta.Core.MetaMetrics){s.Metrics},");
                if (s.RequiredPermissions.Length > 0)
                {
                    var permNames = string.Join(", ", s.RequiredPermissions.Select(p => "\"" + p + "\""));
                    sb.AppendLine($"                        RequiredPermissions = new string[] {{ {permNames} }},");
                }
                sb.AppendLine($"                        GlobalIndex = {gIdx},");
                sb.AppendLine("                    },");
                gIdx++;
            }
            sb.AppendLine("                },");

            // Collapse boundary entries to (ConfigTypeFullName, MinConfigVersion, Reason) tuples.
            // Same config may appear in multiple services — emit each unique tuple once.
            var uniqueBoundaries = services
                .SelectMany(s => s.ConfigBoundaries)
                .GroupBy(b => (b.ConfigTypeFullName, b.MinConfigVersion))
                .Select(g => g.First())
                .OrderBy(b => b.ConfigTypeFullName, System.StringComparer.Ordinal)
                .ThenBy(b => b.MinConfigVersion, System.StringComparer.Ordinal)
                .ToList();
            sb.AppendLine("                ConfigBoundaries = new System.Collections.Generic.List<global::SharedMeta.Core.Transport.ConfigBoundaryEntry>");
            sb.AppendLine("                {");
            foreach (var b in uniqueBoundaries)
            {
                sb.AppendLine("                    new global::SharedMeta.Core.Transport.ConfigBoundaryEntry");
                sb.AppendLine("                    {");
                sb.AppendLine($"                        ConfigTypeFullName = \"{b.ConfigTypeFullName}\",");
                sb.AppendLine($"                        MinConfigVersion = \"{b.MinConfigVersion}\",");
                sb.AppendLine($"                        Reason = {EscapeLiteral(b.Reason)},");
                sb.AppendLine("                    },");
            }
            sb.AppendLine("                },");
            EmitStateTypeList(sb, "StateTypes", "string[]", stateTypes);
            var offlineWindows = services
                .Where(s => !string.IsNullOrEmpty(s.StateTypeFullName) && s.OfflineReplayWindowSeconds > 0)
                .GroupBy(s => s.StateTypeFullName!, System.StringComparer.Ordinal)
                .OrderBy(g => g.Key, System.StringComparer.Ordinal)
                .Select(g => (StateType: g.Key, Seconds: g.First().OfflineReplayWindowSeconds))
                .ToList();
            if (offlineWindows.Count > 0)
            {
                sb.AppendLine("                OfflineReplayWindows = new System.Collections.Generic.Dictionary<string, int>(System.StringComparer.Ordinal)");
                sb.AppendLine("                {");
                foreach (var (st, secs) in offlineWindows)
                    sb.AppendLine($"                    [\"{st}\"] = {secs},");
                sb.AppendLine("                },");
            }
            sb.AppendLine("            };");
        }

        /// <summary>
        /// State types the services are bound to, full name, ordinal order. The position is the
        /// state-type id on the wire, identically on client and server signatures of one build.
        /// </summary>
        private static List<string> CanonicalStateTypes(List<DiscoveredServiceInfo> services)
            => services
                .Select(s => s.StateTypeFullName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .Distinct(System.StringComparer.Ordinal)
                .OrderBy(n => n, System.StringComparer.Ordinal)
                .ToList();

        private static void EmitStateTypeList(StringBuilder sb, string property, string collectionType, List<string> stateTypes)
        {
            sb.AppendLine($"                {property} = new {collectionType}");
            sb.AppendLine("                {");
            foreach (var st in stateTypes)
                sb.AppendLine($"                    \"{st}\",");
            sb.AppendLine("                },");
        }

        /// <summary>Escape a string for safe embedding as a C# string literal.</summary>
        /// <summary>The name <c>Type.FullName</c> reports for a non-generic type: nested types joined by '+'.</summary>
        internal static string RuntimeFullName(INamedTypeSymbol type)
        {
            var name = type.MetadataName;
            for (var outer = type.ContainingType; outer != null; outer = outer.ContainingType)
                name = outer.MetadataName + "+" + name;
            var ns = type.ContainingNamespace;
            return ns == null || ns.IsGlobalNamespace ? name : ns.ToDisplayString() + "." + name;
        }

        private static string EscapeLiteral(string s)
        {
            if (s == null) return "\"\"";
            var escaped = s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
            return "\"" + escaped + "\"";
        }

        // Const-name builder lives on SignatureHashGenerator so other generators can produce
        // matching identifiers against GameMethodIds. See SignatureHashGenerator.MakeMethodIdConstName.
        private static string MakeSafeConstName(string serviceName, string methodAlias, int version)
            => SignatureHashGenerator.MakeMethodIdConstName(serviceName, methodAlias, version);
    }
}
