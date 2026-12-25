using System.Text;
using System.Linq;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using SharedMeta.Generator.Utilities;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// Information about a [MetaServiceImpl] class for server configuration.
    /// </summary>
    public class ServiceImplInfo
    {
        public string InterfaceName { get; set; } = "";
        public string InterfaceFullName { get; set; } = "";
        public string ImplClassName { get; set; } = "";
        public string ImplClassFullName { get; set; } = "";
        /// <summary>Name for generated classes: the short one, or one made of the full name when it is not unique.</summary>
        public string StateTypeName { get; set; } = "";
        /// <summary>Several states have this short name, so it finds none of them.</summary>
        public bool SharesStateTypeName { get; set; }
        public string StateTypeFullName { get; set; } = "";
        public string Namespace { get; set; } = "";
        /// <summary>Namespace of the service interface — where its <c>{Base}ServerApi</c> is emitted.</summary>
        public string InterfaceNamespace { get; set; } = "";
        /// <summary>
        /// Every <c>[MetaServiceContract]</c> this service inherits. Drives the generated
        /// implementation of each contract's mirror, which is what lets framework code reach the
        /// service without naming it.
        /// </summary>
        public List<INamedTypeSymbol> Contracts { get; set; } = new();
        public List<string> ServerDependencies { get; set; } = new();
        public List<MethodSignatureInfo> MethodSignatures { get; set; } = new();
        public int AccessPolicy { get; set; } // 0=Open, 1=Authorized, 2=OwnerOnly
        /// <summary>
        /// The type that declares the impl's usable <c>IsAuthorized(string)</c> — the impl itself or
        /// a base class. Null when there is none.
        /// </summary>
        public string? IsAuthorizedDeclaredIn { get; set; }
        /// <summary>The type that declares the impl's usable <c>GetOwnerPlayerId()</c>, found like the one above.</summary>
        public string? OwnerDeclaredIn { get; set; }
        /// <summary>The impl has a <c>GetOwnerPlayerId()</c> that the entity cannot ask.</summary>
        public bool OwnerMethodUnusable { get; set; }
        public string? MetaInitMethodName { get; set; }
        /// <summary>
        /// Number of parameters on the <c>[MetaInit]</c> method.
        /// 1 = legacy <c>Init(int version)</c>; 2 = <c>Init(int version, int target)</c>.
        /// Generator emits the matching call shape.
        /// </summary>
        public int MetaInitParameterCount { get; set; } = 1;
        /// <summary>
        /// Full type names of [ServiceConfig] entries declared on the service
        /// interface, in declaration order — each independently versioned/published.
        /// </summary>
        public List<string> ServiceConfigTypeFullNames { get; set; } = new();
        /// <summary>True if [MetaServiceImpl(DeepDesync = true)].</summary>
        public bool DeepDesync { get; set; }

        /// <summary>0.24.2+ True when the <c>{Impl}_PatchTracked</c> copy is generated — either
        /// DeepDesync requested it or the service is force-patch-able and opted in. Drives the
        /// dispatch fork and the lazy getter. See <c>PatchTrackingPolicy</c>.</summary>
        public bool GeneratePatchTrackedCopy { get; set; }

        /// <summary>
        /// Named randoms declared via [NamedRandom] on the state class, in attribute declaration order.
        /// </summary>
        public List<NamedRandomDeclaration> NamedRandoms { get; set; } = new();

        /// <summary>
        /// Migration conditions declared via [MetaStateVersion] on the state class, sorted by StateVersion.
        /// Multiple conditions with the same StateVersion form an AND gate.
        /// </summary>
        public List<MigrationCondition> MigrationConditions { get; set; } = new();

        /// <summary>
        /// <c>[MetaStateVersion]</c> declarations on the state the generator could not read — a
        /// missing config type or a malformed version. Each becomes an <c>#error</c>: dropping one
        /// silently would leave its schema step ungated.
        /// </summary>
        public List<string> InvalidMigrationDeclarations { get; set; } = new();

        /// <summary>
        /// <c>EntityScope</c> declared via <c>[EntityScope(EntityScope.X)]</c> on the state
        /// class, defaulting to <c>Private</c> (enum value 0) when absent. Drives per-scope
        /// runtime pin behaviour in EntityGrain (Phases 5-7).
        /// </summary>
        public int EntityScopeValue { get; set; } = 0; // 0=Private, 1=Shared, 2=Global

        /// <summary>
        /// True when the impl class carries <c>[MetaServiceImpl]</c> but its declared service interface
        /// is marked <c>[ServerMetaService]</c> (and NOT <c>[MetaService]</c>) — a category error that
        /// would otherwise produce a confusing CS0103 on the non-existent dispatcher type.
        /// When true, the generator emits a <c>#error</c> naming the class and skips dispatcher-map
        /// emission for this entry.
        /// </summary>
        public bool HasInvalidServerMetaServiceCombo { get; set; }
    }

    /// <summary>
    /// Captured [NamedRandom] declaration for codegen emission.
    /// </summary>
    public class NamedRandomDeclaration
    {
        public string Name { get; set; } = "";
        public string? SeedOverride { get; set; }
    }

    /// <summary>
    /// A single condition declared by <c>[MetaStateVersion(stateVersion, "Major.Minor", typeof(ConfigType))]</c>.
    /// Multiple conditions with the same <see cref="StateVersion"/> form an AND gate.
    /// </summary>
    public class MigrationCondition
    {
        /// <summary>Target state schema version.</summary>
        public int StateVersion { get; set; }
        /// <summary>Minimum config Major component.</summary>
        public int Major { get; set; }
        /// <summary>Minimum config Minor component.</summary>
        public int Minor { get; set; }
        /// <summary>Config type full name whose resolved version the condition reads.</summary>
        public string ConfigTypeFullName { get; set; } = "";
        /// <summary>Safe identifier suffix for field names (e.g. "MyGame_ExpeditionConfig").</summary>
        public string ConfigTypeIdent { get; set; } = "";
        /// <summary>
        /// <c>true</c> when <c>[MetaStateVersion(..., Breaking = true)]</c> — state
        /// shape changed in a way old clients cannot deserialize. Generator emits a strict
        /// <c>IsClientConfigCompatible</c> gate only for these. Non-breaking schema bumps
        /// (default <c>Breaking = false</c>) allow old clients to subscribe and rely on
        /// MemoryPack <c>VersionTolerant</c> / MessagePack key-based deserialization to
        /// tolerate the extra fields.
        /// </summary>
        public bool Breaking { get; set; }
    }

    /// <summary>
    /// Generates server-side meta configuration code:
    /// 1. GameServiceDiscovery - concrete implementation with dispatchers
    /// 2. Generated{State}MetaProvider - complete MetaProvider per state type
    /// 3. Generated{State}MetaProviderFactory - factory per state type
    /// 4. MetaServiceCollectionExtensions - ConfigureMeta() extension method
    ///
    /// This removes all meta configuration from Program.cs - just call:
    ///   services.ConfigureMeta();
    /// </summary>
    public static class ServerMetaConfigurationGenerator
    {
        /// <summary>
        /// Analyze a [MetaServiceImpl] class and extract info.
        /// </summary>
        public static ServiceImplInfo? Analyze(INamedTypeSymbol symbol, Compilation compilation)
        {
            // Check for [MetaServiceImpl] attribute
            var attr = symbol.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaServiceImplAttribute");
            if (attr == null) return null;

            // Get constructor arguments: (serviceInterface, stateType, params dependencies)
            if (attr.ConstructorArguments.Length < 2) return null;

            var serviceInterfaceArg = attr.ConstructorArguments[0];
            var stateTypeArg = attr.ConstructorArguments[1];

            var serviceInterface = serviceInterfaceArg.Value as INamedTypeSymbol;
            var stateType = stateTypeArg.Value as INamedTypeSymbol;

            if (serviceInterface == null || stateType == null) return null;

            var info = new ServiceImplInfo
            {
                InterfaceName = serviceInterface.Name,
                InterfaceFullName = serviceInterface.ToDisplayString(),
                ImplClassName = symbol.Name,
                ImplClassFullName = symbol.ToDisplayString(),
                StateTypeName = stateType.Name,
                StateTypeFullName = stateType.ToDisplayString(),
                Namespace = symbol.ContainingNamespace.ToDisplayString(),
                InterfaceNamespace = serviceInterface.ContainingNamespace.ToDisplayString(),
                Contracts = MetaServiceContractApiGenerator.ContractsOf(serviceInterface)
            };

            var metaServiceAttr = serviceInterface.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaServiceAttribute");

            // Detect the category error: [MetaServiceImpl(iface, stateType)] on a class whose
            // iface is [ServerMetaService] (a bridge) rather than [MetaService] (an entity service).
            // [ServerMetaService] services must be plain POCOs registered in DI — pairing them with
            // [MetaServiceImpl] + a state type is a semantic mismatch (bridge has no shared state,
            // no dispatcher, no subscribe). Flagging here lets Generate() emit a clear #error in
            // ServerMetaConfiguration.g.cs instead of the misleading downstream CS0103 on the
            // non-existent {Iface}Dispatcher type.
            if (metaServiceAttr == null)
            {
                var hasServerMetaService = serviceInterface.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.ServerMetaServiceAttribute");
                if (hasServerMetaService)
                {
                    info.HasInvalidServerMetaServiceCombo = true;
                    // Skip the rest of Analyze — downstream reads (SubscriberInterfaces, AccessPolicy,
                    // ConfigType, MethodSignatures, etc.) all look for [MetaService] which is absent.
                    // Returning the half-populated info is enough for the diagnostic path.
                    return info;
                }
            }
            // Read AccessPolicy from [MetaService] attribute
            if (metaServiceAttr != null)
            {
                var accessPolicyArg = metaServiceAttr.NamedArguments.FirstOrDefault(a => a.Key == "AccessPolicy");
                if (!accessPolicyArg.Value.IsNull && accessPolicyArg.Value.Value is int policyValue)
                {
                    info.AccessPolicy = policyValue;
                }
            }

            if (metaServiceAttr != null)
            {
                // [ServiceConfig] entries — repeatable, on the service interface.
                foreach (var scAttr in serviceInterface.GetAttributes()
                    .Where(a => a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.ServiceConfigAttribute"))
                {
                    if (scAttr.ConstructorArguments.Length > 0 && scAttr.ConstructorArguments[0].Value is INamedTypeSymbol scType)
                    {
                        info.ServiceConfigTypeFullNames.Add(scType.ToDisplayString());
                    }
                }
            }

            info.IsAuthorizedDeclaredIn = FindIsAuthorized(symbol)?.ContainingType.ToDisplayString();
            var ownerMethod = FindGetOwnerPlayerId(symbol);
            if (ownerMethod != null)
            {
                info.OwnerMethodUnusable = ownerMethod.DeclaredAccessibility != Accessibility.Public || ownerMethod.IsStatic
                    || ownerMethod.IsGenericMethod || ownerMethod.ReturnType.SpecialType != SpecialType.System_String;
                if (!info.OwnerMethodUnusable) info.OwnerDeclaredIn = ownerMethod.ContainingType.ToDisplayString();
            }

            // [MetaInit]: one per service, Task<int> Init(int version) or Init(int version, int target).
            // Anything else would surface as a raw compile error inside the generated provider.
            var metaInitMethods = symbol.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(m => m.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaInitAttribute"))
                .ToList();
            if (metaInitMethods.Count > 1)
            {
                info.InvalidMigrationDeclarations.Add(
                    $"'{symbol.ToDisplayString()}' declares [MetaInit] on {string.Join(", ", metaInitMethods.Select(m => m.Name))}; a service has one [MetaInit] method.");
            }
            else if (metaInitMethods.Count == 1)
            {
                var init = metaInitMethods[0];
                bool intParams = init.Parameters.Length is 1 or 2
                    && init.Parameters.All(p => p.Type.SpecialType == SpecialType.System_Int32);
                bool returnsTaskOfInt = init.ReturnType is INamedTypeSymbol { IsGenericType: true } rt
                    && rt.ConstructedFrom.ToDisplayString() == "System.Threading.Tasks.Task<TResult>"
                    && rt.TypeArguments[0].SpecialType == SpecialType.System_Int32;
                if (!intParams || !returnsTaskOfInt || init.IsStatic)
                {
                    info.InvalidMigrationDeclarations.Add(
                        $"[MetaInit] '{symbol.Name}.{init.Name}' must be an instance method 'Task<int> {init.Name}(int version)' or 'Task<int> {init.Name}(int version, int target)'.");
                }
                else
                {
                    info.MetaInitMethodName = init.Name;
                    info.MetaInitParameterCount = init.Parameters.Length;
                }
            }

            // Check for DeepDesync = true
            var deepDesyncArg = attr.NamedArguments.FirstOrDefault(a => a.Key == "DeepDesync");
            info.DeepDesync = !deepDesyncArg.Value.IsNull && deepDesyncArg.Value.Value is true;

            // Per-STATE decision (must match PatchTrackedClassGenerator's gate exactly so
            // the dispatch fork / sibling resolver never reference a copy that wasn't emitted):
            // the copy exists for every service on a state if any sibling on that state needs patch
            // tracking. Both generators call StateNeedsPatchCopy with the same state symbol.
            info.GeneratePatchTrackedCopy = info.DeepDesync || PatchTrackingPolicy.StateNeedsPatchCopy(stateType);

            // Collect [NamedRandom] attributes from the state type (positional — declaration order matters)
            foreach (var stateAttr in stateType.GetAttributes())
            {
                if (stateAttr.AttributeClass?.ToDisplayString() != "SharedMeta.Core.NamedRandomAttribute")
                    continue;
                if (stateAttr.ConstructorArguments.Length == 0) continue;
                if (stateAttr.ConstructorArguments[0].Value is not string name || string.IsNullOrEmpty(name))
                    continue;

                string? seedOverride = null;
                var seedArg = stateAttr.NamedArguments.FirstOrDefault(a => a.Key == "Seed");
                if (!seedArg.Value.IsNull && seedArg.Value.Value is string seedStr && !string.IsNullOrEmpty(seedStr))
                    seedOverride = seedStr;

                info.NamedRandoms.Add(new NamedRandomDeclaration { Name = name, SeedOverride = seedOverride });
            }

            // Collect [MetaStateVersion] attributes from the state class (migration breakpoints)
            foreach (var stateAttr in stateType.GetAttributes())
            {
                if (stateAttr.AttributeClass?.ToDisplayString() != "SharedMeta.Core.MetaStateVersionAttribute")
                    continue;
                if (stateAttr.ConstructorArguments.Length < 2) continue;

                if (stateAttr.ConstructorArguments[0].Value is not int stateVer) continue;
                if (stateAttr.ConstructorArguments[1].Value is not string verStr) continue;

                var configTypeSymbol = stateAttr.ConstructorArguments.Length > 2
                    ? stateAttr.ConstructorArguments[2].Value as INamedTypeSymbol
                    : null;
                if (configTypeSymbol == null)
                {
                    info.InvalidMigrationDeclarations.Add(
                        $"[MetaStateVersion({stateVer}, \"{verStr}\")] on '{stateType.ToDisplayString()}' names no config type. Pass the [MetaConfig] type whose version gates this step: [MetaStateVersion({stateVer}, \"{verStr}\", typeof(TConfig))].");
                    continue;
                }

                var parts = verStr.Split('.');
                if (parts.Length < 2 ||
                    !int.TryParse(parts[0], out var major) ||
                    !int.TryParse(parts[1], out var minor))
                {
                    info.InvalidMigrationDeclarations.Add(
                        $"[MetaStateVersion({stateVer}, \"{verStr}\", ...)] on '{stateType.ToDisplayString()}' has a version that is not \"Major.Minor\".");
                    continue;
                }

                var configTypeFull = configTypeSymbol.ToDisplayString();
                var configTypeIdent = new string(configTypeFull.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

                // Breaking named-arg drives the IsClientConfigCompatible gate.
                // Default false = old clients still subscribe; true = reject with FeatureRequirement.
                var breakingArg = stateAttr.NamedArguments.FirstOrDefault(a => a.Key == "Breaking");
                var breaking = !breakingArg.Value.IsNull && breakingArg.Value.Value is bool b && b;

                info.MigrationConditions.Add(new MigrationCondition
                {
                    StateVersion  = stateVer,
                    Major         = major,
                    Minor         = minor,
                    ConfigTypeFullName = configTypeFull,
                    ConfigTypeIdent    = configTypeIdent,
                    Breaking      = breaking,
                });
            }
            // Sort by ascending StateVersion so the generator emits steps in order
            info.MigrationConditions.Sort((a, b) => a.StateVersion.CompareTo(b.StateVersion));

            // [EntityScope(EntityScope.X)] on the state class — 0.21.0 Phase 4. Default
            // (no attribute) is Private (0). Aggregated per-state at the end of Analyze
            // so multiple services on the same state share the same scope.
            foreach (var stateAttr in stateType.GetAttributes())
            {
                if (stateAttr.AttributeClass?.ToDisplayString() != "SharedMeta.Core.EntityScopeAttribute")
                    continue;
                if (stateAttr.ConstructorArguments.Length == 0) continue;
                if (stateAttr.ConstructorArguments[0].Value is int scopeVal)
                    info.EntityScopeValue = scopeVal;
                break; // single-attribute usage
            }

            // Get server dependencies from constructor arguments (params Type[])
            if (attr.ConstructorArguments.Length > 2)
            {
                var depsArg = attr.ConstructorArguments[2];
                if (!depsArg.IsNull && depsArg.Values.Length > 0)
                {
                    foreach (var dep in depsArg.Values)
                    {
                        if (dep.Value is INamedTypeSymbol depSymbol)
                        {
                            // Check if it's a server service ([ServerMetaService] attribute)
                            if (depSymbol.GetAttributes().Any(a =>
                                a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.ServerMetaServiceAttribute"))
                            {
                                info.ServerDependencies.Add(depSymbol.ToDisplayString());
                            }
                        }
                    }
                }
            }

            // The service's full method surface. Impl-declared methods are part of it: without
            // them the provider's methodId switch has no case and the call fails at dispatch with
            // "Unknown method id", even though every other generator emitted the method.
            var surface = serviceInterface.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(m => m.MethodKind == MethodKind.Ordinary)
                .ToList();
            surface.AddRange(ImplDeclaredMethods.SymbolsForService(serviceInterface, compilation));

            // Collect method signatures for validation
            foreach (var member in surface)
            {

                // Get method alias from [MetaMethod] attribute
                var metaMethodAttr = member.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MetaMethodAttribute");

                var methodAlias = MetaMethodFacts.Alias(metaMethodAttr, member.Name);

                // Read Query, Signal (both new Mode-based and legacy bool forms) and OpenAccess.
                // Canonical form is Mode = ExecutionMode.Query | Signal; legacy bools are kept for
                // back-compat (marked [Obsolete] on the attribute itself).
                bool isQuery = false;
                bool isOpenAccess = false;
                bool isSignal = false;
                bool isLocalQuery = false;
                string? declaredMode = null;
                if (metaMethodAttr != null)
                {
                    // The same reading as the server signature's: the two decide together which
                    // channel a client may call the method through.
                    declaredMode = MetaMethodFacts.DeclaredModeName(metaMethodAttr);
                    isLocalQuery = declaredMode == "LocalQuery";
                    isQuery = declaredMode == "Query";
                    isSignal = declaredMode == "Signal";

                    var openAccessArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "OpenAccess");
                    isOpenAccess = !openAccessArg.Value.IsNull && openAccessArg.Value.Value is true;
                }

                // GenerateClientApi defaults to true; only false explicitly opts out of client RPC.
                bool generateClientApi = true;
                // Must match the GameMethodIds constant names, I{Svc}_{Alias}_v{Version}.
                int methodVersion = MetaMethodFacts.Version(metaMethodAttr);
                if (metaMethodAttr != null)
                {
                    var genApiArg = metaMethodAttr.NamedArguments.FirstOrDefault(a => a.Key == "GenerateClientApi");
                    if (!genApiArg.Value.IsNull && genApiArg.Value.Value is false)
                        generateClientApi = false;
                }

                // Per-method migration policy:
                //   [NoMigrate]            → SkipMigration = true
                //   [MinStateVersion(N)]   → MinStateVersion = N
                bool skipMigration = member.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.NoMigrateAttribute");
                int? minStateVersion = null;
                var minStateAttr = member.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.ToDisplayString() == "SharedMeta.Core.MinStateVersionAttribute");
                if (minStateAttr != null && minStateAttr.ConstructorArguments.Length > 0
                    && minStateAttr.ConstructorArguments[0].Value is int msv)
                {
                    minStateVersion = msv;
                }

                info.MethodSignatures.Add(new MethodSignatureInfo
                {
                    ServiceName = info.InterfaceName,
                    MethodAlias = methodAlias,
                    Version = methodVersion,
                    IsQuery = isQuery,
                    IsOpenAccess = isOpenAccess,
                    IsSignal = isSignal,
                    IsLocalQuery = isLocalQuery,
                    SkipMigration = skipMigration,
                    MinStateVersion = minStateVersion,
                    GenerateClientApi = generateClientApi,
                    RequiredPermissions = MetaMethodFacts.ReadRequiredPermissions(member, serviceInterface).Names,
                    DeclaredMode = declaredMode,
                    Idempotent = MetaMethodFacts.IsIdempotent(member, serviceInterface),
                });
            }

            return info;
        }

        /// <summary>
        /// <c>public bool IsAuthorized(string)</c> as the generated access check calls it: on an
        /// instance of the impl, so an inherited one counts.
        /// </summary>
        private static IMethodSymbol? FindIsAuthorized(INamedTypeSymbol impl)
        {
            for (INamedTypeSymbol? type = impl; type != null; type = type.BaseType)
            {
                var method = type.GetMembers("IsAuthorized").OfType<IMethodSymbol>().FirstOrDefault(m =>
                    m.DeclaredAccessibility == Accessibility.Public && !m.IsStatic && !m.IsGenericMethod
                    && m.Parameters.Length == 1
                    && m.Parameters[0].Type.SpecialType == SpecialType.System_String
                    && m.Parameters[0].RefKind == RefKind.None
                    && m.ReturnType.SpecialType == SpecialType.System_Boolean);
                if (method != null) return method;
            }
            return null;
        }

        /// <summary>
        /// The nearest <c>GetOwnerPlayerId</c> without parameters, whatever its shape: one that hides a
        /// usable method of a base class counts, and so does an explicit interface implementation.
        /// </summary>
        private static IMethodSymbol? FindGetOwnerPlayerId(INamedTypeSymbol impl)
        {
            for (INamedTypeSymbol? type = impl; type != null; type = type.BaseType)
            {
                var methods = type.GetMembers().OfType<IMethodSymbol>().Where(m => m.Parameters.Length == 0).ToList();
                var method = methods.FirstOrDefault(m => m.Name == "GetOwnerPlayerId")
                    ?? methods.FirstOrDefault(m => m.Name.EndsWith(".GetOwnerPlayerId", System.StringComparison.Ordinal));
                if (method != null) return method;
            }
            return null;
        }

        /// <summary>The service that names the owner of a Private state's entities; other scopes have none.</summary>
        private static List<ServiceImplInfo> OwnerRulesOf(List<ServiceImplInfo> services)
            => services.Any(s => s.EntityScopeValue != 0)
                ? new List<ServiceImplInfo>()
                : services.Where(s => s.OwnerDeclaredIn != null).GroupBy(s => s.OwnerDeclaredIn).Select(g => g.First()).ToList();

        private static void EmitOwnerErrors(StringBuilder sb, Dictionary<string, List<ServiceImplInfo>> byStateType)
        {
            foreach (var state in byStateType)
            {
                // The owner of an OwnerOnly or UserOwned entity is its id, and only a Private one has any.
                if (state.Value.All(s => s.EntityScopeValue == 0 && s.AccessPolicy <= AuthorizedPolicy))
                    foreach (var service in state.Value.Where(s => s.OwnerMethodUnusable))
                        sb.AppendLine($"#error SharedMeta: '{service.ImplClassFullName}' has a GetOwnerPlayerId that cannot name the owner of the entity. It has to be 'public string? GetOwnerPlayerId()', an instance method without parameters. Rename it if it means something else.");
                var rules = OwnerRulesOf(state.Value);
                if (rules.Count < 2) continue;
                var impls = string.Join(", ", rules.Select(s => $"'{s.ImplClassFullName}'"));
                sb.AppendLine($"#error SharedMeta: '{state.Key}' has several different GetOwnerPlayerId methods ({impls}). An entity has one owner, so only one of them would be asked. Keep one.");
            }
        }

        /// <summary>
        /// An <c>Authorized</c> state is closed to everybody without <c>IsAuthorized</c>, and only one
        /// is asked: a second, stricter rule would silently not apply. Checked where all services of
        /// the state are visible, in the server project.
        /// </summary>
        private static void EmitAuthorizationErrors(StringBuilder sb, Dictionary<string, List<ServiceImplInfo>> byStateType)
        {
            foreach (var state in byStateType)
            {
                if (state.Value.Max(s => s.AccessPolicy) != AuthorizedPolicy) continue;

                var rules = state.Value.Where(s => s.IsAuthorizedDeclaredIn != null)
                    .GroupBy(s => s.IsAuthorizedDeclaredIn)
                    .Select(g => g.First())
                    .ToList();
                if (rules.Count == 0)
                {
                    var impls = string.Join(", ", state.Value.Select(s => $"'{s.ImplClassFullName}'"));
                    sb.AppendLine($"#error SharedMeta: '{state.Key}' has AccessPolicy = EntityAccessPolicy.Authorized, but no service of the state defines 'public bool IsAuthorized(string playerId)', so nobody could subscribe. Define it in one of {impls}.");
                }
                else if (rules.Count > 1)
                {
                    var impls = string.Join(", ", rules.Select(s => $"'{s.ImplClassFullName}'"));
                    sb.AppendLine($"#error SharedMeta: '{state.Key}' has AccessPolicy = EntityAccessPolicy.Authorized and several different IsAuthorized methods ({impls}). Access is decided once per state, so only one of them would be asked. Keep one.");
                }
            }
        }

        private const int AuthorizedPolicy = 1;

        /// <summary>
        /// A file with an <c>#error</c> for an impl class whose attributes contradict each other, or
        /// null. For the project that declares the class, which need not be the server project.
        /// </summary>
        public static string? DeclarationError(INamedTypeSymbol impl, Compilation compilation)
        {
            var info = Analyze(impl, compilation);
            if (info is not { HasInvalidServerMetaServiceCombo: true }) return null;
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            EmitServerMetaServiceComboErrors(sb, new List<ServiceImplInfo> { info });
            return sb.ToString();
        }

        /// <summary>
        /// Emit one <c>#error</c> directive per misconfigured impl class.
        /// Directives are placed before any <c>using</c> / <c>namespace</c> so Roslyn
        /// surfaces them reliably as CS1029 with the author's message, naming both the impl class
        /// and the interface that carries the conflicting attributes.
        /// </summary>
        private static void EmitServerMetaServiceComboErrors(StringBuilder sb, List<ServiceImplInfo> invalidServices)
        {
            if (invalidServices.Count == 0) return;
            foreach (var bad in invalidServices)
            {
                sb.AppendLine($"#error SharedMeta: '{bad.ImplClassFullName}' carries [MetaServiceImpl] but its service interface '{bad.InterfaceFullName}' is marked [ServerMetaService]. These attributes are mutually exclusive — [ServerMetaService] declares a bridge (no state, no dispatcher, no subscribe) and its impl must be a plain class registered in DI. Either drop [MetaServiceImpl] from the class and register it in DI, or replace [ServerMetaService] with [MetaService(StateType = ..., AccessPolicy = ...)] on the interface. See GUIDE.md §6.5.");
            }
        }

        /// <summary>
        /// Generate all server-side configuration code for Server projects.
        /// </summary>
        /// <param name="discoveryNamespaces">Namespaces of the GameServiceDiscoveryBase of every service
        /// assembly (an interface namespace, not an impl's); their server signatures are merged.
        /// Defaults to <paramref name="rootNamespace"/>.</param>
        /// <param name="statelessConfigTypes">Config types of <c>[StatelessMetaService]</c>s: they get
        /// the same provider registration, byte source, download URL and catalog entry as state configs.</param>
        public static string? GenerateForServerProject(string rootNamespace, IEnumerable<ServiceImplInfo> serviceImpls, bool hasOrleansConfig = true,
            bool emitCallTap = false, IReadOnlyList<string>? discoveryNamespaces = null, IReadOnlyList<string>? statelessConfigTypes = null)
        {
            var allServices = serviceImpls.Where(s => s != null).ToList();
            if (allServices.Count == 0) return null;
            var stateless = statelessConfigTypes ?? System.Array.Empty<string>();

            // Split off misconfigured entries. They are emitted as #error directives at the top of the
            // generated file and excluded from the rest of the pipeline to suppress follow-on errors
            // (missing dispatcher type, missing state type, etc.) that would otherwise drown the real diagnostic.
            var invalidServices = allServices.Where(s => s.HasInvalidServerMetaServiceCombo).ToList();
            var services = allServices.Where(s => !s.HasInvalidServerMetaServiceCombo).ToList();

            // Group by state type
            var byStateType = services
                .GroupBy(s => s.StateTypeFullName)
                .ToDictionary(g => g.Key, g => g.ToList());

            var classNames = new HashSet<string>(byStateType.Values.Select(s => s[0].StateTypeName));
            foreach (var sameName in byStateType.Values.GroupBy(s => s[0].StateTypeName).Where(g => g.Count() > 1).ToList())
                foreach (var state in sameName.OrderBy(s => s[0].StateTypeFullName, System.StringComparer.Ordinal))
                {
                    var unique = state[0].StateTypeFullName.Replace("global::", "").Replace('.', '_');
                    while (!classNames.Add(unique)) unique += "_";
                    foreach (var service in state)
                    {
                        service.StateTypeName = unique;
                        service.SharesStateTypeName = true;
                    }
                }

            // Collect all unique server dependencies
            var allServerDeps = services
                .SelectMany(s => s.ServerDependencies)
                .Distinct()
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("// Server-side meta configuration - generated directly in Server project.");
            EmitServerMetaServiceComboErrors(sb, invalidServices);
            EmitAuthorizationErrors(sb, byStateType);
            EmitOwnerErrors(sb, byStateType);
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Linq;");
            sb.AppendLine("using System.Threading.Tasks;");
            sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
            sb.AppendLine("using SharedMeta.Core;");
            sb.AppendLine("using SharedMeta.Core.Transport;");
            sb.AppendLine("using SharedMeta.Server;");
            sb.AppendLine("using SharedMeta.Server.Core;");
            sb.AppendLine("using SharedMeta.Server.Core.Grains;");
            sb.AppendLine("using Microsoft.Extensions.Logging;");

            // Collect all unique namespaces
            // Interfaces, dispatchers ({iface ns}.Server) and impls are referenced by short name.
            var namespaces = services
                .SelectMany(s => new[] { s.Namespace, s.InterfaceNamespace })
                .Distinct()
                .OrderBy(n => n)
                .ToList();
            foreach (var ns in namespaces)
            {
                sb.AppendLine($"using {ns};");
            }
            // Add Server namespace for dispatchers
            foreach (var ns in namespaces.Where(n => !n.EndsWith(".Server")))
            {
                sb.AppendLine($"using {ns}.Server;");
            }

            sb.AppendLine();
            sb.AppendLine($"namespace {rootNamespace}.Server");
            sb.AppendLine("{");

            // MetaProvider for each state type
            foreach (var kvp in byStateType)
            {
                int providerStart = sb.Length;
                GenerateMetaProvider(sb, kvp.Key, kvp.Value, allServerDeps);
                if (emitCallTap) CallTapEmitter.Apply(sb, providerStart);
                sb.AppendLine();
                GenerateMetaProviderFactory(sb, kvp.Key, kvp.Value.First().StateTypeName);
                sb.AppendLine();
            }

            // 3. Generate EntityGrainResolver
            GenerateEntityGrainResolver(sb, byStateType);
            sb.AppendLine();

            // 3b. Generate ConfigDownloadUrlResolver
            GenerateConfigDownloadUrlResolver(sb, byStateType, stateless);
            sb.AppendLine();

            // 3c. Generate IConfigByteSource (0.26.2+): non-generic byte source paired with
            //     app.MapMetaConfigDownload() (no generic) — auto-routes by config type name.
            GenerateConfigByteSource(sb, byStateType, stateless);
            sb.AppendLine();

            // 3d. Generate the [MetaServiceContract] → service binding, when any service has one
            GenerateContractApis(sb, services);

            // 4. Generate ConfigureMeta extension method
            GenerateConfigureMetaExtension(sb, byStateType, allServerDeps, DiscoveryOrRoot(discoveryNamespaces, rootNamespace), hasOrleansConfig, emitCallTap, stateless);
            sb.AppendLine();

            sb.AppendLine("}");
            return sb.ToString();
        }

        private static void GenerateMetaProvider(
            StringBuilder sb,
            string stateTypeFullName,
            List<ServiceImplInfo> services,
            List<string> allServerDeps)
        {
            var stateTypeName = services.First().StateTypeName;
            var className = $"Generated{stateTypeName}MetaProvider";

            sb.AppendLine($"    /// <summary>");
            sb.AppendLine($"    /// Generated MetaProvider for {stateTypeName}.");
            sb.AppendLine($"    /// Inherits common functionality from MetaProviderBase, only implements dispatch logic.");
            sb.AppendLine($"    /// </summary>");
            sb.AppendLine($"    public sealed class {className} : MetaProviderBase<{stateTypeFullName}>");
            sb.AppendLine("    {");

            // Cached service instances
            sb.AppendLine("        // Cached service instances");
            foreach (var service in services)
            {
                var fieldName = GetFieldName(service.InterfaceName);
                sb.AppendLine($"        private {service.InterfaceName}? {fieldName};");
            }
            sb.AppendLine();

            // Constructor
            sb.AppendLine($"        public {className}(");
            sb.AppendLine("            Func<Type, object>? serviceResolver = null,");
            sb.AppendLine("            global::SharedMeta.Server.EntityCallHandler? entityCallHandler = null)");
            sb.AppendLine("        {");
            sb.AppendLine("            ServiceResolver = serviceResolver;");
            sb.AppendLine("            EntityCallHandler = entityCallHandler;");
            sb.AppendLine("        }");
            sb.AppendLine();

            // Phase 4: EntityScope override — emitted only when the state declares
            // a non-Private scope (Private is the base default, no override needed).
            // All services on the same state share the scope; take the first.
            var stateScope = services.Select(s => s.EntityScopeValue).FirstOrDefault();
            if (stateScope != 0)
            {
                var scopeName = stateScope == 1 ? "Shared" : stateScope == 2 ? "Global" : "Private";
                sb.AppendLine($"        public override SharedMeta.Core.EntityScope Scope => SharedMeta.Core.EntityScope.{scopeName};");
                sb.AppendLine();
            }

            // NamedRandomDescriptors override — union of [NamedRandom] attributes across services sharing this state.
            // Since multiple services may share the same state, use any service's collected list (should be identical).
            var namedRandoms = services
                .Select(s => s.NamedRandoms)
                .FirstOrDefault(nr => nr.Count > 0);
            if (namedRandoms is { Count: > 0 })
            {
                sb.AppendLine("        private static readonly SharedMeta.Core.Random.NamedRandomDescriptor[] _namedRandomDescriptors = new[]");
                sb.AppendLine("        {");
                foreach (var nr in namedRandoms)
                {
                    var seedArg = nr.SeedOverride != null ? $"\"{nr.SeedOverride}\"" : "null";
                    sb.AppendLine($"            new SharedMeta.Core.Random.NamedRandomDescriptor(\"{nr.Name}\", {seedArg}),");
                }
                sb.AppendLine("        };");
                sb.AppendLine();
                sb.AppendLine("        protected override IReadOnlyList<SharedMeta.Core.Random.NamedRandomDescriptor> NamedRandomDescriptors => _namedRandomDescriptors;");
                sb.AppendLine();
            }

            // Override OnDeactivating to clear service cache
            sb.AppendLine("        public override void OnDeactivating()");
            sb.AppendLine("        {");
            foreach (var service in services)
            {
                var fieldName = GetFieldName(service.InterfaceName);
                sb.AppendLine($"            {fieldName} = null;");
            }
            // Clear per-call config cache (cleared anyway on grain teardown, explicit for clarity).
            sb.AppendLine("            ClearConfigCache();");
            sb.AppendLine("        }");
            sb.AppendLine();

            foreach (var invalid in services.SelectMany(s => s.InvalidMigrationDeclarations).Distinct())
                sb.AppendLine($"#error SharedMeta: {invalid}");

            // Collect all migration conditions (dedup across services sharing the same state).
            var allMigConds = services
                .SelectMany(s => s.MigrationConditions)
                .GroupBy(c => $"{c.StateVersion}:{c.ConfigTypeFullName}")
                .Select(g => g.First())
                .OrderBy(c => c.StateVersion)
                .ToList();

            // Schema steps are run by [MetaInit]; without one the steps never run, the Breaking gate
            // is never emitted, and every client counts as compatible — all of it silently.
            bool anyInitDeclared = services.Any(s => s.MetaInitMethodName != null)
                || services.Any(s => s.InvalidMigrationDeclarations.Any(e => e.Contains("[MetaInit]")));
            if (allMigConds.Count > 0 && !anyInitDeclared)
                sb.AppendLine($"#error SharedMeta: '{stateTypeFullName}' declares [MetaStateVersion] but none of its services has a [MetaInit] method to run the schema steps.");

            // [ServiceConfig] entries — aggregated across every [MetaServiceImpl] sharing this
            // state, deduped by type (first-seen order): Context.Configs is one shared list per
            // entity, not per-service. Each is independently versioned/published.
            var serviceConfigTypes = services
                .SelectMany(s => s.ServiceConfigTypeFullNames)
                .Distinct()
                .Select(t => (ConfigType: t, Ident: new string(t.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray())))
                .ToList();
            var serviceConfigTypeNames = new HashSet<string>(serviceConfigTypes.Select(sc => sc.ConfigType));

            // Gate-only config types: named by a [MetaStateVersion] condition but bound by no
            // service of the state. Their provider only answers which version a client resolves.
            var secondaryProviders = allMigConds
                .Where(c => !serviceConfigTypeNames.Contains(c.ConfigTypeFullName))
                .GroupBy(c => c.ConfigTypeFullName)
                .Select(g => (ConfigType: g.Key, Ident: g.First().ConfigTypeIdent))
                .ToList();

            // Provider field a migration condition resolves its config version through.
            string ConditionProvider(MigrationCondition c) => serviceConfigTypeNames.Contains(c.ConfigTypeFullName)
                ? $"_serviceConfigProvider_{c.ConfigTypeIdent}"
                : $"_configProvider_{c.ConfigTypeIdent}";
            // Its cached [MetaConfigVersion] rules, so a gate check does not look them up per call.
            string ConditionPolicy(MigrationCondition c) => serviceConfigTypeNames.Contains(c.ConfigTypeFullName)
                ? $"_serviceConfigVersionPolicyResolver_{c.ConfigTypeIdent}"
                : $"_configVersionPolicyResolver_{c.ConfigTypeIdent}";

            bool hasAnyConfigProvider = secondaryProviders.Count > 0 || serviceConfigTypes.Count > 0;

            // _configVersionResolver backs Global resolution, server-originated calls and the
            // per-entity version hook — needed whenever ANY config provider exists.
            if (hasAnyConfigProvider)
            {
                sb.AppendLine($"        private SharedMeta.Server.Core.IConfigVersionResolver? _configVersionResolver;");
            }
            foreach (var sec in secondaryProviders)
            {
                sb.AppendLine($"        private SharedMeta.Server.Core.IMetaConfigProvider<{sec.ConfigType}>? _configProvider_{sec.Ident};");
                sb.AppendLine($"        private static readonly SharedMeta.Core.MetaConfigVersionResolver? _configVersionPolicyResolver_{sec.Ident}");
                sb.AppendLine($"            = SharedMeta.Core.MetaConfigVersionResolver.ForType(typeof({sec.ConfigType}));");
            }
            foreach (var sc in serviceConfigTypes)
            {
                sb.AppendLine($"        private SharedMeta.Server.Core.IMetaConfigProvider<{sc.ConfigType}>? _serviceConfigProvider_{sc.Ident};");
                sb.AppendLine($"        private static readonly SharedMeta.Core.MetaConfigVersionResolver? _serviceConfigVersionPolicyResolver_{sc.Ident}");
                sb.AppendLine($"            = SharedMeta.Core.MetaConfigVersionResolver.ForType(typeof({sc.ConfigType}));");
                // Two caches, neither keyed by anything a pin can change: the client's own version
                // (pin-free, so a pin set or cleared later cannot leave a stale entry behind) and the
                // instance per resolved version (so the instance and the version stamped into
                // ExecutedConfigVersions are one lookup and cannot disagree).
                sb.AppendLine($"        private readonly System.Collections.Generic.Dictionary<string, SharedMeta.Core.MetaConfigVersion> _serviceConfigVersionByClient_{sc.Ident} = new System.Collections.Generic.Dictionary<string, SharedMeta.Core.MetaConfigVersion>();");
                sb.AppendLine($"        private readonly System.Collections.Generic.Dictionary<SharedMeta.Core.MetaConfigVersion, {sc.ConfigType}> _serviceConfigByVersion_{sc.Ident} = new System.Collections.Generic.Dictionary<SharedMeta.Core.MetaConfigVersion, {sc.ConfigType}>();");
            }
            if (serviceConfigTypes.Count > 0)
            {
                // Same order as every per-config array below; keyed before anything leaves the process.
                sb.AppendLine($"        private static readonly System.Type[] _serviceConfigTypes = new System.Type[] {{ {string.Join(", ", serviceConfigTypes.Select(sc => $"typeof({sc.ConfigType})"))} }};");
                sb.AppendLine("        public override System.Type[] ServiceConfigTypes => _serviceConfigTypes;");
            }

            if (hasAnyConfigProvider)
            {
                // Every config resolution funnels its incoming version through this. A
                // server-originated call (admin action, framework grain, timer) carries no
                // CallerClientVersion, and providers reject a missing version outright — each
                // resolution site that forgot to substitute was its own latent
                // "clientAppVersion is required" crash.
                sb.AppendLine();
                sb.AppendLine("        private string? EffectiveClientVersion(string? clientVersion)");
                sb.AppendLine("            => string.IsNullOrEmpty(clientVersion) ? _configVersionResolver?.CurrentClientVersion : clientVersion;");

                // Guard for binding configs before [MetaInit]: the sync getters throw when no
                // version resolves. Global resolves only through the server's CurrentClientVersion.
                sb.AppendLine();
                sb.AppendLine("        protected override bool CanResolveConfigsFor(string? clientVersion)");
                sb.AppendLine(stateScope == 2
                    ? "            => !string.IsNullOrEmpty(_configVersionResolver?.CurrentClientVersion);"
                    : "            => !string.IsNullOrEmpty(EffectiveClientVersion(clientVersion));");

                // A Global state migrates by the server's version, not the caller's. Without a config
                // there is nothing to gate a schema step on, so the base default is enough.
                if (stateScope == 2)
                {
                    sb.AppendLine();
                    sb.AppendLine("        protected override string? ResolveMigrationDriverForGlobal(string? callerClientVersion)");
                    sb.AppendLine("            => _configVersionResolver?.CurrentClientVersion ?? callerClientVersion;");
                }

                sb.AppendLine();
                sb.AppendLine("        protected override void OnInitialize(Microsoft.Extensions.Logging.ILogger? logger)");
                sb.AppendLine("        {");
                sb.AppendLine("            if (ServiceResolver != null)");
                sb.AppendLine("            {");
                // IConfigVersionResolver is optional server-wide infrastructure (Global-scope
                // client-version substitution) — most projects never register it, so its absence
                // is a normal configuration, not a fault. Resolved without throwing: a caught
                // exception per entity activation cost a stack trace in the log every time.
                // The try/catch path remains for hosts that construct the factory with only a
                // throwing ServiceResolver.
                sb.AppendLine("                if (OptionalServiceResolver != null)");
                sb.AppendLine("                    _configVersionResolver = OptionalServiceResolver(typeof(SharedMeta.Server.Core.IConfigVersionResolver)) as SharedMeta.Server.Core.IConfigVersionResolver;");
                sb.AppendLine("                else");
                sb.AppendLine("                {");
                sb.AppendLine("                    try { _configVersionResolver = ServiceResolver(typeof(SharedMeta.Server.Core.IConfigVersionResolver)) as SharedMeta.Server.Core.IConfigVersionResolver; }");
                sb.AppendLine("                    catch (Exception) { /* not registered — server-originated calls fall back to the entity owner's version */ }");
                sb.AppendLine("                }");
                // Secondary/[ServiceConfig] providers are NOT optional — the state declared them,
                // so a missing DI registration is a real misconfiguration. Previously caught and
                // discarded silently: the field stayed null, GetCachedServiceConfigVersionsForClient
                // skipped it and returned default(0,0,0) for that slot with no visible error anywhere
                // — a config-version resolution failure that looked identical to a legitimate
                // unmatched [MetaConfigVersion] rule. Logging here surfaces the real cause instead.
                foreach (var sec in secondaryProviders)
                {
                    sb.AppendLine($"                try {{ _configProvider_{sec.Ident} = ServiceResolver(typeof(SharedMeta.Server.Core.IMetaConfigProvider<{sec.ConfigType}>)) as SharedMeta.Server.Core.IMetaConfigProvider<{sec.ConfigType}>; }}");
                    sb.AppendLine($"                catch (System.Exception ex) {{ logger?.LogError(ex, \"[{{StateType}}] Failed to resolve IMetaConfigProvider<{sec.ConfigType}> from DI — config version for this type will silently default to 0.0.0. Register it in ConfigureMeta.\", \"{stateTypeFullName}\"); }}");
                }
                foreach (var sc in serviceConfigTypes)
                {
                    sb.AppendLine($"                try {{ _serviceConfigProvider_{sc.Ident} = ServiceResolver(typeof(SharedMeta.Server.Core.IMetaConfigProvider<{sc.ConfigType}>)) as SharedMeta.Server.Core.IMetaConfigProvider<{sc.ConfigType}>; }}");
                    sb.AppendLine($"                catch (System.Exception ex) {{ logger?.LogError(ex, \"[{{StateType}}] Failed to resolve IMetaConfigProvider<{sc.ConfigType}> from DI — config version for this type will silently default to 0.0.0. Register it in ConfigureMeta.\", \"{stateTypeFullName}\"); }}");
                }
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();

                // Private/Shared default version of each [ServiceConfig] entry: the client's
                // [MetaConfigVersion] branch, passed through the host's per-entity hook
                // (IConfigVersionResolver.ResolveVersion — A/B tests, staged rollouts). Global never
                // takes it: every observer of a Global entity must see the same branch.
                if (stateScope != 2)
                {
                    foreach (var sc in serviceConfigTypes)
                    {
                        sb.AppendLine($"        private SharedMeta.Core.MetaConfigVersion ResolveDefaultVersion_{sc.Ident}(string? clientVersion)");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            var _v = _serviceConfigProvider_{sc.Ident}!.ResolveForClient(clientVersion, _serviceConfigVersionPolicyResolver_{sc.Ident});");
                        sb.AppendLine($"            return _configVersionResolver?.ResolveVersion(typeof({sc.ConfigType}).FullName!, \"{stateTypeFullName}\", Context.EntityId, _v) ?? _v;");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                }

                // EstablishConfigPinsFromClientVersion override — resolves the client's version of
                // each registered IMetaConfigProvider<> and pins it. Called from
                // EntityGrain.SubscribeAsync for Private (and Shared) scopes; Global never reaches here.
                sb.AppendLine("        public override void EstablishConfigPinsFromClientVersion(string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            clientVersion = EffectiveClientVersion(clientVersion);");
                foreach (var sec in secondaryProviders)
                {
                    sb.AppendLine($"            if (_configProvider_{sec.Ident} != null)");
                    sb.AppendLine("            {");
                    sb.AppendLine($"                var _sv = _configProvider_{sec.Ident}.ResolveForClient(clientVersion, _configVersionPolicyResolver_{sec.Ident});");
                    sb.AppendLine($"                SetConfigPin(typeof({sec.ConfigType}).FullName!, _sv);");
                    sb.AppendLine("            }");
                }
                // The pin dictionary is keyed by config type full name.
                foreach (var sc in serviceConfigTypes)
                {
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null)");
                    sb.AppendLine("            {");
                    sb.AppendLine(stateScope != 2
                        ? $"                var _scv = ResolveDefaultVersion_{sc.Ident}(clientVersion);"
                        : $"                var _scv = _serviceConfigProvider_{sc.Ident}.ResolveForClient(clientVersion, _serviceConfigVersionPolicyResolver_{sc.Ident});");
                    sb.AppendLine($"                SetConfigPin(typeof({sc.ConfigType}).FullName!, _scv);");
                    sb.AppendLine("            }");
                }
                sb.AppendLine("        }");
                sb.AppendLine();

                // ValidateClientCompatibleWithPins is now permissive on shared-scope
                // cross-version subscriptions. Open-Closed config evolution + boundary-driven
                // force-patch (see [MetaConfigStructureBoundary] + EntityGrain.ComputePerEntityCapabilities)
                // handle compatibility:
                //   • joiner.Version > pin.Version → newer client has all old code paths;
                //     runs native on the older-pinned data (additive fields default to zero).
                //   • joiner.Version < pin.Version, no boundary in range → old code paths still
                //     valid on new data (additive evolution); native execution.
                //   • joiner.Version < pin.Version, boundary declared → ComputePerEntityCapabilities
                //     emits ForceServerPatchServices for the affected services; broadcasts to this
                //     subscriber are tailored to PatchBytes by BroadcastTailor.
                // The supported version range is enforced upstream at the transport level
                // (MetaTransportOptions.MinClientVersion / MaxClientVersion). The pre-0.22.0
                // strict reject was redundant once boundary-driven force-patch landed.
                if (stateScope == 1) // EntityScope.Shared
                {
                    sb.AppendLine("        public override bool ValidateClientCompatibleWithPins(string? clientVersion, out string? reason)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            // permissive — Open-Closed + boundary force-patch handles cross-version subscribe.");
                    sb.AppendLine("            reason = null;");
                    sb.AppendLine("            return true;");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }
            }

            if (hasAnyConfigProvider)
            {
                sb.AppendLine("        protected override void ClearConfigCache()");
                sb.AppendLine("        {");
                foreach (var sc in serviceConfigTypes)
                {
                    sb.AppendLine($"            _serviceConfigVersionByClient_{sc.Ident}.Clear();");
                    sb.AppendLine($"            _serviceConfigByVersion_{sc.Ident}.Clear();");
                }
                sb.AppendLine("        }");
                sb.AppendLine();

                // Live-rollout invalidation. The caches below key a materialized config by client
                // version and used to be dropped only at OnDeactivating, so an admin publish
                // reached the provider (which drops its own entry) and stopped there: the next
                // call hit this dictionary and returned the pre-publish instance, and GetConfig
                // was never reached. An entity that stayed active never saw a rollout.
                //
                // Comparing the provider's publish generation is enough because the providers are
                // silo singletons shared by every grain, so one bump is visible to all of them on
                // their next call. Scope-dependent: a Private/Shared entity holding a config-version
                // pin still resolves to its pinned version afterwards — that freeze is the
                // documented contract for a live session and is intentionally unaffected. Global
                // entities never pin, which is where the rollout was actually being lost.
                sb.AppendLine("        private int _seenConfigPublishGeneration;");
                sb.AppendLine();
                sb.AppendLine("        protected override bool DropConfigCachesIfRepublished()");
                sb.AppendLine("        {");
                sb.AppendLine("            int gen = 0;");
                foreach (var sc in serviceConfigTypes)
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null) gen += _serviceConfigProvider_{sc.Ident}.PublishGeneration;");
                sb.AppendLine("            if (gen == _seenConfigPublishGeneration) return false;");
                sb.AppendLine("            _seenConfigPublishGeneration = gen;");
                sb.AppendLine("            ClearConfigCache();");
                sb.AppendLine("            return true;");
                sb.AppendLine("        }");
                sb.AppendLine();

                // Async counterpart of the sync per-call getters: same invalidation, same
                // (scope, pin, client) resolution and the same cache keys, but materialized through
                // GetConfigAsync. The sync getters can only read what an async-backed provider
                // already holds — after a publish dropped the grain cache, or for a version never
                // warmed on this silo, they would throw on every call of a still-active entity.
                bool warmAwaits = serviceConfigTypes.Count > 0;
                sb.AppendLine($"        public override {(warmAwaits ? "async " : "")}System.Threading.Tasks.Task WarmConfigCachesAsync(string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            DropConfigCachesIfRepublished();");
                if (!warmAwaits)
                    sb.AppendLine("            return System.Threading.Tasks.Task.CompletedTask;");
                if (serviceConfigTypes.Count > 0)
                    sb.AppendLine("            await InitializeConfigsAsync(clientVersion);");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            if (serviceConfigTypes.Count > 0)
            {
                // The one place a [ServiceConfig] version is decided for a call. The instance getter,
                // the version stamp and the async pre-warm all go through it, so the config a call
                // runs under and the version recorded for its replay cannot diverge. False: nothing to
                // resolve against (no pin, no caller version, no server CurrentClientVersion).
                foreach (var sc in serviceConfigTypes)
                {
                    sb.AppendLine($"        private bool TryResolveServiceConfigVersion_{sc.Ident}(string? clientVersion, out SharedMeta.Core.MetaConfigVersion version)");
                    sb.AppendLine("        {");
                    if (stateScope == 2) // EntityScope.Global: every observer sees the server's branch
                    {
                        sb.AppendLine("            var _client = _configVersionResolver?.CurrentClientVersion;");
                    }
                    else
                    {
                        sb.AppendLine($"            if (TryGetConfigPin(typeof({sc.ConfigType}).FullName!, out version)) return true;");
                        sb.AppendLine("            var _client = EffectiveClientVersion(clientVersion);");
                    }
                    sb.AppendLine("            if (string.IsNullOrEmpty(_client)) { version = default; return false; }");
                    sb.AppendLine($"            if (!_serviceConfigVersionByClient_{sc.Ident}.TryGetValue(_client!, out version))");
                    sb.AppendLine("            {");
                    sb.AppendLine(stateScope == 2
                        ? $"                version = _serviceConfigProvider_{sc.Ident}!.ResolveForClient(_client, _serviceConfigVersionPolicyResolver_{sc.Ident});"
                        : $"                version = ResolveDefaultVersion_{sc.Ident}(_client);");
                    sb.AppendLine($"                _serviceConfigVersionByClient_{sc.Ident}[_client!] = version;");
                    sb.AppendLine("            }");
                    sb.AppendLine("            return true;");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }

                // Async pre-warm (Subscribe, and before every call through WarmConfigCachesAsync):
                // fetches through GetConfigAsync what the sync getter below would otherwise read cold
                // from an async-backed provider (BroadcastingConfigProvider et al.).
                sb.AppendLine("        public override async System.Threading.Tasks.Task InitializeConfigsAsync(string? clientVersion)");
                sb.AppendLine("        {");
                foreach (var sc in serviceConfigTypes)
                {
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null");
                    sb.AppendLine($"                && TryResolveServiceConfigVersion_{sc.Ident}(clientVersion, out var _v_{sc.Ident})");
                    sb.AppendLine($"                && !_serviceConfigByVersion_{sc.Ident}.ContainsKey(_v_{sc.Ident}))");
                    sb.AppendLine($"                _serviceConfigByVersion_{sc.Ident}[_v_{sc.Ident}] = await _serviceConfigProvider_{sc.Ident}.GetConfigAsync(_v_{sc.Ident});");
                }
                sb.AppendLine("        }");
                sb.AppendLine();

                string coldCallError = stateScope == 2
                    ? $"\"[EntityScope(Global)] state '{stateTypeFullName}' requires IConfigVersionResolver.CurrentClientVersion. \" + \"Register IConfigVersionResolver in DI and ensure CurrentClientVersion is non-empty.\""
                    : $"\"Cold call into '{stateTypeFullName}' without CallerClientVersion and no IConfigVersionResolver.CurrentClientVersion configured. \" + \"Register IConfigVersionResolver in DI or pass CallerClientVersion explicitly from the calling code.\"";
                sb.AppendLine("        protected override object[] GetCachedServiceConfigsForClient(string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            DropConfigCachesIfRepublished();");
                sb.AppendLine($"            var _result = new object[{serviceConfigTypes.Count}];");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null)");
                    sb.AppendLine("            {");
                    sb.AppendLine($"                if (!TryResolveServiceConfigVersion_{sc.Ident}(clientVersion, out var _v))");
                    sb.AppendLine($"                    throw new System.InvalidOperationException({coldCallError});");
                    sb.AppendLine($"                if (!_serviceConfigByVersion_{sc.Ident}.TryGetValue(_v, out var _cached))");
                    sb.AppendLine("                {");
                    sb.AppendLine($"                    _cached = _serviceConfigProvider_{sc.Ident}.GetConfig(_v);");
                    sb.AppendLine($"                    _serviceConfigByVersion_{sc.Ident}[_v] = _cached;");
                    sb.AppendLine("                }");
                    sb.AppendLine($"                _result[{i}] = _cached;");
                    sb.AppendLine("            }");
                }
                sb.AppendLine("            return _result;");
                sb.AppendLine("        }");
                sb.AppendLine();

                sb.AppendLine("        protected override SharedMeta.Core.MetaConfigVersion[] GetCachedServiceConfigVersionsForClient(string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine($"            var _result = new SharedMeta.Core.MetaConfigVersion[{serviceConfigTypes.Count}];");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null && TryResolveServiceConfigVersion_{sc.Ident}(clientVersion, out var _v{i}))");
                    sb.AppendLine($"                _result[{i}] = _v{i};");
                }
                sb.AppendLine("            return _result;");
                sb.AppendLine("        }");
                sb.AppendLine();

                // The client's natural versions: [MetaConfigVersion] rules alone, no pin, no hook,
                // no Global substitution — what its code was built to read.
                sb.AppendLine("        public override SharedMeta.Core.MetaConfigVersion[] ResolveClientServiceConfigVersions(string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            clientVersion = EffectiveClientVersion(clientVersion);");
                sb.AppendLine($"            var _result = new SharedMeta.Core.MetaConfigVersion[{serviceConfigTypes.Count}];");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null)");
                    sb.AppendLine($"                _result[{i}] = _serviceConfigProvider_{sc.Ident}.ResolveForClient(clientVersion, _serviceConfigVersionPolicyResolver_{sc.Ident});");
                }
                sb.AppendLine("            return _result;");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // Implement abstract DispatchCall — 0.22.0+: methodVersion routes (Alias, Version) tuples
            // to the matching declared body. Legacy/unversioned callers pass methodVersion=0 and the
            // generated dispatcher routes them to the lowest-versioned implementation under the alias.
            // Non-async: dispatchers return ValueTask<DispatchResult> directly, sync-completed
            // for sync-eligible methods. Removing `async` from this override skips the state-machine
            // box at the DispatchCall layer.
            // Switch on global ushort method id. Each method's case routes to its
            // owning service's dispatcher; the dispatcher's inner switch then finds the
            // specific impl by the same id. Jump table on ushort lowers to a computed branch.
            sb.AppendLine("        protected override System.Threading.Tasks.ValueTask<DispatchResult> DispatchCall(ushort methodId, System.ReadOnlyMemory<byte> payload)");
            sb.AppendLine("        {");
            sb.AppendLine("            return methodId switch");
            sb.AppendLine("            {");
            foreach (var service in services)
            {
                var baseName = GetBaseName(service.InterfaceName);
                // Queries route through DispatchCall (MetaProviderBase.RunQueryAsync calls
                // DispatchCall(call.MethodId, ...)), so they must have cases here. Signals are
                // routed by the separate {Service}SignalDispatcher (see DispatchSignal override)
                // and stay out of the main DispatchCall switch. LocalQuery methods never reach the
                // server (the client runs them synchronously over local state), so they are excluded
                // here and from the per-service dispatcher switch — no server dispatch case at all.
                foreach (var ms in service.MethodSignatures.Where(m => !m.IsSignal && !m.IsLocalQuery))
                {
                    var idConst = "global::" + service.InterfaceNamespace + ".Generated.GameMethodIds." + SignatureHashGenerator.MakeMethodIdConstName(ms.ServiceName, ms.MethodAlias, ms.Version);
                    if (service.GeneratePatchTrackedCopy)
                    {
                        sb.AppendLine($"                {idConst} => MetaContext!.PatchWrapper != null");
                        sb.AppendLine($"                    ? {service.InterfaceName}Dispatcher.Dispatch(Get{baseName}PatchTracked(), methodId, payload, Context.Serializer)");
                        sb.AppendLine($"                    : {service.InterfaceName}Dispatcher.Dispatch(Get{baseName}(), methodId, payload, Context.Serializer),");
                    }
                    else
                    {
                        sb.AppendLine($"                {idConst} => {service.InterfaceName}Dispatcher.Dispatch(Get{baseName}(), methodId, payload, Context.Serializer),");
                    }
                }
            }
            sb.AppendLine("                _ => throw new InvalidOperationException($\"Unknown method id: {methodId}\")");
            sb.AppendLine("            };");
            sb.AppendLine("        }");

            sb.AppendLine();

            // Access policy override
            var maxPolicy = services.Select(s => s.AccessPolicy).DefaultIfEmpty(0).Max();
            if (maxPolicy > 0)
            {
                var policyName = maxPolicy switch { 3 => "UserOwned", 2 => "OwnerOnly", 1 => "Authorized", _ => "Open" };
                sb.AppendLine($"        public override SharedMeta.Core.EntityAccessPolicy AccessPolicy => SharedMeta.Core.EntityAccessPolicy.{policyName};");
                sb.AppendLine();

                // For Authorized: generate CheckAccessAsync that calls service.IsAuthorized(playerId)
                if (maxPolicy == AuthorizedPolicy)
                {
                    var authService = services.FirstOrDefault(s => s.IsAuthorizedDeclaredIn != null);
                    if (authService != null)
                    {
                        var authBaseName = GetBaseName(authService.InterfaceName);
                        sb.AppendLine("        public override System.Threading.Tasks.Task<bool> CheckAccessAsync(string playerId)");
                        sb.AppendLine("        {");
                        sb.AppendLine("            SharedMeta.Core.MetaContextAccessor.Current = MetaContext;");
                        sb.AppendLine("            try");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                return System.Threading.Tasks.Task.FromResult((({authService.ImplClassFullName})Get{authBaseName}()).IsAuthorized(playerId));");
                        sb.AppendLine("            }");
                        sb.AppendLine("            finally");
                        sb.AppendLine("            {");
                        sb.AppendLine("                SharedMeta.Core.MetaContextAccessor.Current = null;");
                        sb.AppendLine("            }");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                }
            }

            if (OwnerRulesOf(services).FirstOrDefault() is { } ownerService)
            {
                sb.AppendLine("        public override bool NamesOwner => true;");
                sb.AppendLine();
                sb.AppendLine("        public override string? GetOwnerPlayerId()");
                sb.AppendLine("        {");
                sb.AppendLine("            SharedMeta.Core.MetaContextAccessor.Current = MetaContext;");
                sb.AppendLine("            try");
                sb.AppendLine("            {");
                sb.AppendLine($"                return (({ownerService.ImplClassFullName})Get{GetBaseName(ownerService.InterfaceName)}()).GetOwnerPlayerId();");
                sb.AppendLine("            }");
                sb.AppendLine("            finally");
                sb.AppendLine("            {");
                sb.AppendLine("                SharedMeta.Core.MetaContextAccessor.Current = null;");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }

            sb.AppendLine();
            sb.AppendLine("        protected override object? CreatePatchWrapper(SharedMeta.Core.Patch.PatchNode root)");
            sb.AppendLine("        {");
            sb.AppendLine($"            return new {stateTypeFullName}PatchWrapper(State, root, Context.Serializer);");
            sb.AppendLine("        }");
            sb.AppendLine();

            // validation lives where it's natural to live.
            //   * GenerateClientApi=false  → inline `if (context.IsClientCall) throw ...` in
            //                                 each affected method's case in the generated
            //                                 service Dispatcher / SignalDispatcher.
            //   * is-query / is-signal     → inline switch in the HandleQueryAsync /
            //                                 HandleSignalAsync override below — overrides are
            //                                 emitted only when there is at least one method
            //                                 of that kind to register.
            //   * AccessPolicy ladder      → ditto, only when AccessPolicy != Open.
            // Projects with no Query / no Signal / no GenerateClientApi=false methods
            // generate zero validation code for those gates.
            var allQueryMethods = services
                .SelectMany(s => s.MethodSignatures)
                .Where(m => m.IsQuery)
                .ToList();
            var openAccessMethods = allQueryMethods.Where(m => m.IsOpenAccess).ToList();
            var allSignalMethods = services
                .SelectMany(s => s.MethodSignatures.Select(m => new { Impl = s, Sig = m }))
                .Where(x => x.Sig.IsSignal)
                .ToList();

            // [RequirePermission] gates. The caller's set rides on the call (stamped by the
            // transport handler from what it resolved at SessionConnect), so the check is a string
            // comparison — no read of the entitlements store, no grain hop, nothing to await.
            // It sits in this override rather than the per-case dispatcher because here it runs
            // before any argument is deserialized, so a refused call touches nothing.
            string PermissionFieldName(MethodSignatureInfo m) =>
                "_perm_" + SignatureHashGenerator.MakeMethodIdConstName(m.ServiceName, m.MethodAlias, m.Version);
            string MethodIdConst(MethodSignatureInfo m) => MethodIdConstFor(services, m);

            var gatedMethods = services
                .SelectMany(s => s.MethodSignatures)
                .Where(m => m.RequiredPermissions.Length > 0)
                .GroupBy(PermissionFieldName)
                .Select(g => g.First())
                .OrderBy(PermissionFieldName, System.StringComparer.Ordinal)
                .ToList();
            var gatedCallMethods = gatedMethods.Where(m => !m.IsQuery && !m.IsSignal && !m.IsLocalQuery).ToList();
            var gatedQueryMethods = gatedMethods.Where(m => m.IsQuery).ToList();
            var gatedSignalMethods = gatedMethods.Where(m => m.IsSignal).ToList();

            if (gatedMethods.Count > 0)
            {
                sb.AppendLine("        // One static name set per gated method — a gate that allocated its argument");
                sb.AppendLine("        // array per call would cost more than the check it feeds.");
                foreach (var m in gatedMethods)
                {
                    var names = string.Join(", ", m.RequiredPermissions.Select(p => "\"" + p + "\""));
                    sb.AppendLine($"        private static readonly string[] {PermissionFieldName(m)} = new string[] {{ {names} }};");
                }
                sb.AppendLine();
            }

            if (gatedCallMethods.Count > 0)
            {
                sb.AppendLine("        public override async System.Threading.Tasks.ValueTask<HandleCallResult> HandleCallAsync(RpcCall call, bool isClientOriginated = true, bool requirePatchForFanOut = false, long entitySequenceNumber = 0)");
                sb.AppendLine("        {");
                sb.AppendLine("            // Client-originated only: a cross-entity or server-side caller is already inside");
                sb.AppendLine("            // the trust boundary and carries no player to attribute permissions to.");
                sb.AppendLine("            if (isClientOriginated)");
                sb.AppendLine("            {");
                sb.AppendLine("                switch (call.MethodId)");
                sb.AppendLine("                {");
                foreach (var m in gatedCallMethods)
                {
                    sb.AppendLine($"                    case {MethodIdConst(m)}:");
                    sb.AppendLine($"                        global::SharedMeta.Core.PermissionGate.EnsureHeld(call.CallerPermissions, {PermissionFieldName(m)}, \"{m.ServiceName}\", \"{m.MethodAlias}\");");
                    sb.AppendLine("                        break;");
                }
                sb.AppendLine("                }");
                sb.AppendLine("            }");
                sb.AppendLine();
                sb.AppendLine("            return await base.HandleCallAsync(call, isClientOriginated, requirePatchForFanOut, entitySequenceNumber);");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // HandleQueryAsync override — emitted only when at least one query method exists; the
            // base refuses every call. Inline-validates: (1) is-a-query-method, (2) access-policy
            // ladder (only when AccessPolicy != Open). The GenerateClientApi=false gate per query
            // method lives inside the per-case dispatcher switch.
            if (allQueryMethods.Count > 0)
            {
                sb.AppendLine("        public override async System.Threading.Tasks.ValueTask<QueryCallResponse> HandleQueryAsync(RpcCall call)");
                sb.AppendLine("        {");
                sb.AppendLine("            bool isQuery = call.MethodId switch");
                sb.AppendLine("            {");
                foreach (var m in allQueryMethods)
                    sb.AppendLine($"                {MethodIdConst(m)} => true,");
                sb.AppendLine("                _ => false");
                sb.AppendLine("            };");
                sb.AppendLine("            if (!isQuery)");
                sb.AppendLine("                return new QueryCallResponse { Error = $\"Method id {call.MethodId} is not a query method\" };");
                sb.AppendLine();

                if (maxPolicy > 0)
                {
                    if (openAccessMethods.Count > 0)
                    {
                        sb.AppendLine("            bool isOpenAccess = call.MethodId switch");
                        sb.AppendLine("            {");
                        foreach (var m in openAccessMethods)
                            sb.AppendLine($"                {MethodIdConst(m)} => true,");
                        sb.AppendLine("                _ => false");
                        sb.AppendLine("            };");
                        sb.AppendLine("            if (!isOpenAccess && AccessPolicy != SharedMeta.Core.EntityAccessPolicy.Open)");
                    }
                    else
                    {
                        sb.AppendLine("            if (AccessPolicy != SharedMeta.Core.EntityAccessPolicy.Open)");
                    }
                    sb.AppendLine("            {");
                    sb.AppendLine("                bool allowed;");
                    sb.AppendLine("                if (AccessPolicy is SharedMeta.Core.EntityAccessPolicy.OwnerOnly or SharedMeta.Core.EntityAccessPolicy.UserOwned)");
                    sb.AppendLine("                    allowed = MetaContext!.EntityId == call.CallerId;");
                    sb.AppendLine("                else");
                    sb.AppendLine("                    allowed = await CheckAccessAsync(call.CallerId ?? \"\");");
                    sb.AppendLine("                if (!allowed)");
                    sb.AppendLine("                    return new QueryCallResponse { Error = $\"Access denied for query on entity '{MetaContext!.EntityId}'\" };");
                    sb.AppendLine("            }");
                    sb.AppendLine();
                }

                // After the access-policy ladder on purpose: that check is local, this one reads the
                // player's entitlements, so a caller who fails the cheap gate never triggers the read.
                if (gatedQueryMethods.Count > 0)
                {
                    sb.AppendLine("            switch (call.MethodId)");
                    sb.AppendLine("            {");
                    foreach (var m in gatedQueryMethods)
                    {
                        sb.AppendLine($"                case {MethodIdConst(m)}:");
                        sb.AppendLine($"                    global::SharedMeta.Core.PermissionGate.EnsureHeld(call.CallerPermissions, {PermissionFieldName(m)}, \"{m.ServiceName}\", \"{m.MethodAlias}\");");
                        sb.AppendLine("                    break;");
                    }
                    sb.AppendLine("            }");
                    sb.AppendLine();
                }

                sb.AppendLine("            return await RunQueryAsync(call, fromEntity: false);");
                sb.AppendLine("        }");
                sb.AppendLine();

                // Cross-entity entry: only the is-query gate. Access policy and permissions are
                // client-boundary checks; the calling entity already passed them.
                sb.AppendLine("        public override System.Threading.Tasks.ValueTask<QueryCallResponse> HandleQueryFromEntityAsync(RpcCall call)");
                sb.AppendLine("        {");
                sb.AppendLine("            bool isQuery = call.MethodId switch");
                sb.AppendLine("            {");
                foreach (var m in allQueryMethods)
                    sb.AppendLine($"                {MethodIdConst(m)} => true,");
                sb.AppendLine("                _ => false");
                sb.AppendLine("            };");
                sb.AppendLine("            if (!isQuery)");
                sb.AppendLine("                return new System.Threading.Tasks.ValueTask<QueryCallResponse>(new QueryCallResponse { Error = $\"Method id {call.MethodId} is not a query method\" });");
                sb.AppendLine("            return RunQueryAsync(call, fromEntity: true);");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // HandleSignalAsync override — emitted only when at least one signal method exists.
            // Inline-validates: (1) is-a-signal-method, (2) access-policy ladder (only when
            // AccessPolicy != Open). The GenerateClientApi=false gate per signal method lives
            // inside the per-case SignalDispatcher switch and is reached after delegation to base.
            if (allSignalMethods.Count > 0)
            {
                sb.AppendLine("        public override async System.Threading.Tasks.ValueTask HandleSignalAsync(RpcCall call)");
                sb.AppendLine("        {");
                sb.AppendLine("            bool isSignal = call.MethodId switch");
                sb.AppendLine("            {");
                foreach (var x in allSignalMethods)
                    sb.AppendLine($"                {MethodIdConst(x.Sig)} => true,");
                sb.AppendLine("                _ => false");
                sb.AppendLine("            };");
                sb.AppendLine("            if (!isSignal)");
                sb.AppendLine("            {");
                sb.AppendLine("                RefuseSignal(call, new System.InvalidOperationException($\"Method id {call.MethodId} is not a signal method\"));");
                sb.AppendLine("                return;");
                sb.AppendLine("            }");
                sb.AppendLine();

                if (maxPolicy > 0)
                {
                    sb.AppendLine("            if (AccessPolicy != SharedMeta.Core.EntityAccessPolicy.Open)");
                    sb.AppendLine("            {");
                    sb.AppendLine("                bool allowed;");
                    sb.AppendLine("                if (AccessPolicy is SharedMeta.Core.EntityAccessPolicy.OwnerOnly or SharedMeta.Core.EntityAccessPolicy.UserOwned)");
                    sb.AppendLine("                    allowed = MetaContext!.EntityId == call.CallerId;");
                    sb.AppendLine("                else");
                    sb.AppendLine("                    allowed = await CheckAccessAsync(call.CallerId ?? \"\");");
                    sb.AppendLine("                if (!allowed)");
                    sb.AppendLine("                {");
                    sb.AppendLine("                    RefuseSignal(call, new System.UnauthorizedAccessException($\"Access denied for signal id {call.MethodId} from caller '{call.CallerId}' on entity '{MetaContext!.EntityId}'\"));");
                    sb.AppendLine("                    return;");
                    sb.AppendLine("                }");
                    sb.AppendLine("            }");
                    sb.AppendLine();
                }

                // A signal has no response channel, so a denial is logged and dropped like every
                // other signal-side failure rather than thrown at a caller that cannot hear it.
                if (gatedSignalMethods.Count > 0)
                {
                    sb.AppendLine("            switch (call.MethodId)");
                    sb.AppendLine("            {");
                    foreach (var m in gatedSignalMethods)
                    {
                        sb.AppendLine($"                case {MethodIdConst(m)}:");
                        sb.AppendLine("                    try");
                        sb.AppendLine("                    {");
                        sb.AppendLine($"                        global::SharedMeta.Core.PermissionGate.EnsureHeld(call.CallerPermissions, {PermissionFieldName(m)}, \"{m.ServiceName}\", \"{m.MethodAlias}\");");
                        sb.AppendLine("                    }");
                        sb.AppendLine("                    catch (global::SharedMeta.Core.MetaPermissionDeniedException __denied)");
                        sb.AppendLine("                    {");
                        sb.AppendLine("                        RefuseSignal(call, __denied);");
                        sb.AppendLine("                        return;");
                        sb.AppendLine("                    }");
                        sb.AppendLine("                    break;");
                    }
                    sb.AppendLine("            }");
                    sb.AppendLine();
                }

                sb.AppendLine("            await base.HandleSignalAsync(call);");
                sb.AppendLine("        }");
                sb.AppendLine();

                // DispatchSignal is keyed by ushort methodId. Every signal method id
                // routes to its owning service's SignalDispatcher (which itself switches on
                // methodId). Two nested O(1) switches — no string-name plumbing on the hot path.
                sb.AppendLine("        protected override async Task DispatchSignal(ushort methodId, System.ReadOnlyMemory<byte> payload)");
                sb.AppendLine("        {");
                sb.AppendLine("            switch (methodId)");
                sb.AppendLine("            {");
                foreach (var x in allSignalMethods)
                {
                    var baseName = GetBaseName(x.Impl.InterfaceName);
                    sb.AppendLine($"                case {MethodIdConst(x.Sig)}:");
                    sb.AppendLine($"                    await {x.Impl.InterfaceName}SignalDispatcher.Dispatch(Get{baseName}(), methodId, payload, Context.Serializer);");
                    sb.AppendLine("                    break;");
                }
                sb.AppendLine("                default: throw new MissingMethodException($\"Signal methodId {methodId} not found\");");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // InitializeStateAsync / migration override (if any service has [MetaInit])
            var servicesWithInit = services.Where(s => s.MetaInitMethodName != null).ToList();
            if (servicesWithInit.Count > 0)
            {
                // Group migration conditions by target state schema version (AND semantics per group).
                var migStepGroups = allMigConds
                    .GroupBy(c => c.StateVersion)
                    .OrderBy(g => g.Key)
                    .ToList();

                bool hasMigration = migStepGroups.Count > 0;

                sb.AppendLine("        protected override async System.Threading.Tasks.Task<int> RunInitAsync(int currentVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            var maxVersion = currentVersion;");
                // The schema the entity arrived at: a service outside the steps judges by it, not by
                // what the stepped services have already advanced currentVersion to.
                sb.AppendLine("            var initialVersion = currentVersion;");

                if (hasMigration)
                {
                    // Services whose [MetaInit] is not tied to any [MetaStateVersion] condition
                    // keep their own version-counter logic and run once at the end.
                    // A service is tied to the steps when it binds a config some condition names.
                    // When the conditions name only gate configs no service binds, the steps are
                    // the state's as a whole and every [MetaInit] takes them.
                    var handledConfigTypes = new HashSet<string>(allMigConds.Select(c => c.ConfigTypeFullName));
                    var uncoveredServices = servicesWithInit
                        .Where(s => !s.ServiceConfigTypeFullNames.Any(t => handledConfigTypes.Contains(t)))
                        .ToList();
                    if (uncoveredServices.Count == servicesWithInit.Count)
                        uncoveredServices.Clear();
                    var steppedServices = servicesWithInit.Except(uncoveredServices).ToList();

                    // Every step runs under the configs MetaProviderBase bound for the client
                    // driving this init — never a historical branch: old branches get retired,
                    // and their data references content the current code no longer has.
                    //
                    // Fresh entity: one [MetaInit] call per service, targeting the highest schema
                    // this client allows (_migrationCap), so init can build the current shape
                    // directly. The per-step blocks below only run for schemas init stopped short
                    // of — persisted entities climb them one at a time.
                    if (steppedServices.Count > 0)
                    {
                        sb.AppendLine("            if (currentVersion < 1 && 1 <= _migrationCap)");
                        sb.AppendLine("            {");
                        foreach (var svc in steppedServices)
                        {
                            var baseName = GetBaseName(svc.InterfaceName);
                            var initArgs = svc.MetaInitParameterCount == 2 ? "currentVersion, _migrationCap" : "currentVersion";
                            sb.AppendLine("                MetaContext!.Version = currentVersion;");
                            sb.AppendLine($"                maxVersion = System.Math.Max(maxVersion, await (({svc.ImplClassFullName})Get{baseName}()).{svc.MetaInitMethodName}({initArgs}));");
                        }
                        sb.AppendLine("                currentVersion = maxVersion;");
                        sb.AppendLine("            }");
                    }

                    // Persisted entities: one step per schema above currentVersion, in order.
                    foreach (var group in migStepGroups)
                    {
                        var targetSchema = group.Key;
                        var conds = group.ToList();

                        // Build null-guard: all providers referenced in this group must be non-null.
                        var providerGuards = new List<string>();
                        foreach (var field in conds.Select(ConditionProvider).Distinct())
                            providerGuards.Add($"{field} != null");

                        // int.MaxValue (default) means uncapped, so the && comparison is a no-op.
                        var capGuard = $"{targetSchema} <= _migrationCap";
                        var guardExpr = providerGuards.Count > 0
                            ? $"currentVersion < {targetSchema} && {capGuard} && {string.Join(" && ", providerGuards)}"
                            : $"currentVersion < {targetSchema} && {capGuard}";

                        // The guard is the only gate: _migrationCap comes from
                        // ComputeRequiredStateSchema(MigrationClientVersion), which already applied
                        // this group's AND-conditions to the caller's resolved configs.
                        // One call per service, even when several conditions of the group name the
                        // same service — a second call at the same currentVersion would re-apply
                        // the step.
                        var stepServices = conds
                            .Select(cond => steppedServices.FirstOrDefault(s =>
                                s.ServiceConfigTypeFullNames.Contains(cond.ConfigTypeFullName)))
                            .Where(s => s != null)
                            .Select(s => s!)
                            .Distinct()
                            .ToList();
                        if (stepServices.Count == 0)
                            stepServices = steppedServices;

                        sb.AppendLine($"            if ({guardExpr})");
                        sb.AppendLine("            {");
                        foreach (var svc in stepServices)
                        {
                            var baseName = GetBaseName(svc!.InterfaceName);
                            var initArgs = svc.MetaInitParameterCount == 2
                                ? $"currentVersion, {targetSchema}"
                                : "currentVersion";
                            sb.AppendLine("                MetaContext!.Version = currentVersion;");
                            sb.AppendLine($"                maxVersion = System.Math.Max(maxVersion, await (({svc.ImplClassFullName})Get{baseName}()).{svc.MetaInitMethodName}({initArgs}));");
                        }
                        sb.AppendLine("            }");

                        // After successful step, currentVersion tracks progress for next step guard.
                        sb.AppendLine("            currentVersion = maxVersion;");
                    }

                    foreach (var svc in uncoveredServices)
                    {
                        var baseName = GetBaseName(svc.InterfaceName);
                        // Uncovered services have no [MetaStateVersion] entries → target defaults to 1.
                        var initArgs = svc.MetaInitParameterCount == 2 ? "initialVersion, 1" : "initialVersion";
                        sb.AppendLine($"            MetaContext!.Version = initialVersion;");
                        sb.AppendLine($"            maxVersion = System.Math.Max(maxVersion, await (({svc.ImplClassFullName})Get{baseName}()).{svc.MetaInitMethodName}({initArgs}));");
                    }
                }
                else
                {
                    // No migration conditions — simple legacy path (version-counter only).
                    foreach (var service in servicesWithInit)
                    {
                        var baseName = GetBaseName(service.InterfaceName);
                        // No [MetaStateVersion] declared → target = 1 for two-arg form.
                        var initArgs = service.MetaInitParameterCount == 2 ? "currentVersion, 1" : "currentVersion";
                        sb.AppendLine($"            MetaContext!.Version = currentVersion;");
                        sb.AppendLine($"            maxVersion = System.Math.Max(maxVersion, await (({service.ImplClassFullName})Get{baseName}()).{service.MetaInitMethodName}({initArgs}));");
                    }
                }

                sb.AppendLine("            return maxVersion;");
                sb.AppendLine("        }");
                sb.AppendLine();

                // Emit ComputeRequiredStateSchema + CheckAndRunLazyMigrationAsync only when
                // migration conditions are declared — otherwise the base-class no-op suffices.
                if (hasMigration)
                {
                    // ComputeRequiredStateSchema — generated lookup. 0.21.0: each AND-condition
                    // resolves the relevant config version from the *caller's* client version via
                    // ResolveForClient (per-config [MetaConfigVersion] rules), not from a server-
                    // wide CurrentVersion. callerClientVersion comes from the call's
                    // RpcCall.CallerClientVersion (or from SubscribeRequest.ClientVersion at
                    // Subscribe time). Null/empty → no migration available (returns 0).
                    sb.AppendLine("        private int ComputeRequiredStateSchema(string? callerClientVersion)");
                    sb.AppendLine("        {");
                    // Same substitution as the config getters: a server-originated call resolves its
                    // configs under CurrentClientVersion, so it must migrate under it too.
                    sb.AppendLine("            callerClientVersion = EffectiveClientVersion(callerClientVersion);");
                    sb.AppendLine("            if (string.IsNullOrEmpty(callerClientVersion)) return 0;");
                    sb.AppendLine("            int required = 0;");
                    foreach (var group in migStepGroups)
                    {
                        var targetSchema = group.Key;
                        var conds = group.ToList();

                        var nullGuards = new List<string>();
                        foreach (var field in conds.Select(ConditionProvider).Distinct())
                            nullGuards.Add($"{field} != null");

                        var nullGuardExpr = nullGuards.Count > 0
                            ? "if (" + string.Join(" && ", nullGuards) + ")"
                            : "";

                        if (nullGuardExpr.Length > 0) sb.AppendLine($"            {nullGuardExpr}");
                        sb.AppendLine("            {");

                        for (int ci = 0; ci < conds.Count; ci++)
                        {
                            var cond = conds[ci];
                            sb.AppendLine($"                var _rcv{ci} = {ConditionProvider(cond)}!.ResolveForClient(callerClientVersion, {ConditionPolicy(cond)});");
                            sb.AppendLine($"                bool _rok{ci} = _rcv{ci}.Major > {cond.Major} || (_rcv{ci}.Major == {cond.Major} && _rcv{ci}.Minor >= {cond.Minor});");
                        }

                        var allOk = string.Join(" && ", Enumerable.Range(0, conds.Count).Select(i => $"_rok{i}"));
                        sb.AppendLine($"                if ({allOk}) required = System.Math.Max(required, {targetSchema});");
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine("            return required;");
                    sb.AppendLine("        }");
                    sb.AppendLine();

                    // _migrationCap is honoured by RunInitAsync's per-step guards. int.MaxValue
                    // means uncapped (default).
                    sb.AppendLine("        private int _migrationCap = int.MaxValue;");
                    sb.AppendLine();

                    // CheckAndRunLazyMigrationAsync — 0.21.0: callerClientVersion drives both
                    // ComputeRequiredStateSchema (which AND-conditions are satisfied for this
                    // client) and the per-step config resolves used by RunInitAsync's
                    // ResolveForClient calls (via the MigrationClientVersion field set below).
                    sb.AppendLine("        protected override async System.Threading.Tasks.Task<bool> CheckAndRunLazyMigrationAsync(string? callerClientVersion, int? schemaCap = null)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            var required = ComputeRequiredStateSchema(callerClientVersion);");
                    sb.AppendLine("            if (schemaCap.HasValue) required = System.Math.Min(required, schemaCap.Value);");
                    // Fresh-entity floor: schema 1 base init runs unconditionally on first
                    // interaction ONLY when there's no explicit [MetaStateVersion(1, …)] gate.
                    // When schema 1 is gated, the user wants config to control whether base
                    // init runs at all — respect their declaration.
                    if (!migStepGroups.Any(g => g.Key == 1))
                    {
                        sb.AppendLine("            if (CurrentStateSchemaVersion == 0 && (!schemaCap.HasValue || schemaCap.Value >= 1))");
                        sb.AppendLine("                required = System.Math.Max(required, 1);");
                    }
                    sb.AppendLine("            if (required <= CurrentStateSchemaVersion) return false;");
                    sb.AppendLine("            var before = CurrentStateSchemaVersion;");
                    sb.AppendLine("            var prevCap = _migrationCap;");
                    sb.AppendLine("            var prevMigClient = MigrationClientVersion;");
                    sb.AppendLine("            // cap migration at the AND-gate-adjusted `required`, not the outer");
                    sb.AppendLine("            // method/client schemaCap. Otherwise a multi-config [MetaStateVersion] step");
                    sb.AppendLine("            // whose primary config satisfies the threshold but secondary doesn't would");
                    sb.AppendLine("            // still run (the per-step outer guard only checks _migrationCap, not the");
                    sb.AppendLine("            // AND-conditions resolved against caller's client version).");
                    sb.AppendLine("            _migrationCap = required;");
                    sb.AppendLine("            MigrationClientVersion = callerClientVersion;");
                    sb.AppendLine("            try");
                    sb.AppendLine("            {");
                    sb.AppendLine("                await InitializeStateAsync(CurrentStateSchemaVersion);");
                    sb.AppendLine("            }");
                    sb.AppendLine("            finally { _migrationCap = prevCap; MigrationClientVersion = prevMigClient; }");
                    sb.AppendLine("            if (CurrentStateSchemaVersion > before)");
                    sb.AppendLine("            {");
                    sb.AppendLine("                LazyMigrationNewVersion = CurrentStateSchemaVersion;");
                    sb.AppendLine("                LazyMigrationCompleted = true;");
                    sb.AppendLine("                return true;");
                    sb.AppendLine("            }");
                    sb.AppendLine("            return false;");
                    sb.AppendLine("        }");
                    sb.AppendLine();

                    // IsClientConfigCompatible — per-entity gate: checks that the client's
                    // resolved config version covers the entity's current state schema.
                    // only Breaking = true schema steps reject. Non-breaking schemas
                    // allow old clients to subscribe (MemoryPack VersionTolerant tolerates
                    // additive fields). Reason: most schema bumps are additive; explicit
                    // Breaking opt-in surfaces real structural breaks as user-actionable
                    // "update required" notifications instead of silent fail-loud on every bump.
                    // Each condition resolves and checks its OWN config type's version — the
                    // AND-gate covers every declared type.
                    sb.AppendLine("        public override bool IsClientConfigCompatible(string? callerClientVersion, out string? requirement)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            requirement = null;");
                    sb.AppendLine("            int schema = CurrentStateSchemaVersion;");
                    sb.AppendLine("            if (schema <= 0) return true;");
                    sb.AppendLine("            callerClientVersion = EffectiveClientVersion(callerClientVersion);");

                    foreach (var group in migStepGroups)
                    {
                        var targetSchema = group.Key;
                        var conds = group.ToList();
                        // gate this schema step only when ANY of its conditions is Breaking.
                        // If all conditions in the group are non-breaking, the schema bump is
                        // backward-compatible — emit nothing for that step.
                        if (!conds.Any(c => c.Breaking)) continue;

                        sb.AppendLine($"            // Schema {targetSchema} gate — BREAKING; rejects old clients");
                        sb.AppendLine($"            if (schema >= {targetSchema})");
                        sb.AppendLine("            {");
                        for (int ci = 0; ci < conds.Count; ci++)
                        {
                            var cond = conds[ci];
                            var provider = ConditionProvider(cond);
                            sb.AppendLine($"                if ({provider} != null)");
                            sb.AppendLine("                {");
                            sb.AppendLine($"                    var _rc{ci} = {provider}.ResolveForClient(callerClientVersion, {ConditionPolicy(cond)});");
                            sb.AppendLine($"                    bool _gc{ci} = _rc{ci}.Major > {cond.Major} || (_rc{ci}.Major == {cond.Major} && _rc{ci}.Minor >= {cond.Minor});");
                            sb.AppendLine($"                    if (!_gc{ci}) {{ requirement = typeof({cond.ConfigTypeFullName}).FullName + \" >= {cond.Major}.{cond.Minor}\"; return false; }}");
                            sb.AppendLine("                }");
                        }
                        sb.AppendLine("            }");
                    }

                    sb.AppendLine("            return true;");
                    sb.AppendLine("        }");
                    sb.AppendLine();

                    // ComputeSchemaCapForClient — caps init/migration to what the connecting
                    // client's resolved config branch supports. Used by EntityGrain.SubscribeAsync
                    // and MetaProviderBase.HandleCallAsync to prevent premature migration
                    // (a 1.x client triggering a 2.0 schema jump on a fresh entity).
                    // every declared type's threshold must be met for the cap to advance
                    // to that schema — not just the primary's (mirrors ComputeRequiredStateSchema's
                    // AND-gate, which already did this).
                    // Cap baseline: 1 when schema 1 is implicit base init (no explicit
                    // [MetaStateVersion(1, …)]); 0 when schema 1 is gated, because in that case
                    // running base init below the gate would contradict the user's declaration.
                    bool hasExplicitSchemaOneCap = migStepGroups.Any(g => g.Key == 1);
                    int capBaseline = hasExplicitSchemaOneCap ? 0 : 1;

                    sb.AppendLine("        public override int? ComputeSchemaCapForClient(string? clientVersion)");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            int cap = {capBaseline};");
                    sb.AppendLine("            clientVersion = EffectiveClientVersion(clientVersion);");
                    int capGroupIdx = 0;
                    foreach (var grp in migStepGroups)
                    {
                        var conds = grp.ToList();
                        var checkParts = new List<string>();
                        sb.AppendLine("            {");
                        for (int ci = 0; ci < conds.Count; ci++)
                        {
                            var cond = conds[ci];
                            var provider = ConditionProvider(cond);
                            var flag = $"_cap{capGroupIdx}_{ci}";
                            sb.AppendLine($"                bool {flag} = false;");
                            sb.AppendLine($"                if ({provider} != null)");
                            sb.AppendLine("                {");
                            sb.AppendLine($"                    var _crv{capGroupIdx}_{ci} = {provider}.ResolveForClient(clientVersion, {ConditionPolicy(cond)});");
                            sb.AppendLine($"                    {flag} = _crv{capGroupIdx}_{ci}.Major > {cond.Major} || (_crv{capGroupIdx}_{ci}.Major == {cond.Major} && _crv{capGroupIdx}_{ci}.Minor >= {cond.Minor});");
                            sb.AppendLine("                }");
                            checkParts.Add(flag);
                        }
                        var combined = string.Join(" && ", checkParts);
                        sb.AppendLine($"                if ({combined}) cap = System.Math.Max(cap, {grp.Key});");
                        sb.AppendLine("            }");
                        capGroupIdx++;
                    }
                    sb.AppendLine("            return cap;");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }
                else
                {
                    // Non-migration path: services have [MetaInit] but the state has no
                    // [MetaStateVersion] declarations. Emit a minimal CheckAndRunLazyMigrationAsync
                    // so SubscribeAsync/HandleCallAsync still trigger first-time init for fresh
                    // entities (since OnActivateAsync no longer drives it). 0.21.0 signature
                    // includes callerClientVersion for consistency, though it's unused here
                    // (no per-step config resolves without [MetaStateVersion] declarations).
                    sb.AppendLine("        protected override async System.Threading.Tasks.Task<bool> CheckAndRunLazyMigrationAsync(string? callerClientVersion, int? schemaCap = null)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            if (CurrentStateSchemaVersion > 0) return false;");
                    sb.AppendLine("            if (schemaCap.HasValue && schemaCap.Value < 1) return false;");
                    sb.AppendLine("            var before = CurrentStateSchemaVersion;");
                    sb.AppendLine("            var prevMigClient = MigrationClientVersion;");
                    sb.AppendLine("            MigrationClientVersion = callerClientVersion;");
                    sb.AppendLine("            try { await InitializeStateAsync(CurrentStateSchemaVersion); }");
                    sb.AppendLine("            finally { MigrationClientVersion = prevMigClient; }");
                    sb.AppendLine("            if (CurrentStateSchemaVersion > before)");
                    sb.AppendLine("            {");
                    sb.AppendLine("                LazyMigrationNewVersion = CurrentStateSchemaVersion;");
                    sb.AppendLine("                LazyMigrationCompleted = true;");
                    sb.AppendLine("                return true;");
                    sb.AppendLine("            }");
                    sb.AppendLine("            return false;");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }
            }

            // Per-method migration policy overrides — only emitted if any [MetaMethod] in this
            // provider's services carries [NoMigrate] or [MinStateVersion(N)].
            var allSkipMigrationMethods = services
                .SelectMany(s => s.MethodSignatures.Where(m => m.SkipMigration).Select(m => m))
                .ToList();
            var allMinStateMethods = services
                .SelectMany(s => s.MethodSignatures.Where(m => m.MinStateVersion.HasValue).Select(m => m))
                .ToList();

            if (allSkipMigrationMethods.Count > 0)
            {
                // Keyed by client-local MethodId. Generator emits GameMethodIds constants
                // per declared [NoMigrate] method — the provider's hot path consumes ushort
                // ids only, no name plumbing.
                sb.AppendLine("        protected override bool ShouldSkipMigration(ushort methodId)");
                sb.AppendLine("        {");
                sb.AppendLine("            return methodId switch");
                sb.AppendLine("            {");
                foreach (var m in allSkipMigrationMethods)
                    sb.AppendLine($"                {MethodIdConstFor(services, m)} => true,");
                sb.AppendLine("                _ => false");
                sb.AppendLine("            };");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            if (allMinStateMethods.Count > 0)
            {
                sb.AppendLine("        protected override int? GetMethodMinStateVersion(ushort methodId)");
                sb.AppendLine("        {");
                sb.AppendLine("            return methodId switch");
                sb.AppendLine("            {");
                foreach (var m in allMinStateMethods)
                    sb.AppendLine($"                {MethodIdConstFor(services, m)} => {m.MinStateVersion!.Value},");
                sb.AppendLine("                _ => null");
                sb.AppendLine("            };");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // Declared server-computed modes. Every other mode runs the same way on the server, so
            // only these two need a case; the rest fall to Optimistic.
            var serverComputedMethods = services
                .SelectMany(s => s.MethodSignatures)
                .Where(m => m.DeclaredMode == "ServerPatch" || m.DeclaredMode == "ServerReplace")
                .ToList();
            if (serverComputedMethods.Count > 0)
            {
                sb.AppendLine("        protected override global::SharedMeta.Core.ExecutionMode GetDeclaredExecutionMode(ushort methodId)");
                sb.AppendLine("        {");
                sb.AppendLine("            return methodId switch");
                sb.AppendLine("            {");
                foreach (var m in serverComputedMethods)
                    sb.AppendLine($"                {MethodIdConstFor(services, m)} => global::SharedMeta.Core.ExecutionMode.{m.DeclaredMode},");
                sb.AppendLine("                _ => global::SharedMeta.Core.ExecutionMode.Optimistic");
                sb.AppendLine("            };");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            var idempotentMethods = services
                .SelectMany(s => s.MethodSignatures)
                .Where(m => m.Idempotent)
                .ToList();
            if (idempotentMethods.Count > 0)
            {
                sb.AppendLine("        public override bool IsIdempotentMethod(ushort methodId)");
                sb.AppendLine("        {");
                sb.AppendLine("            return methodId switch");
                sb.AppendLine("            {");
                foreach (var m in idempotentMethods)
                    sb.AppendLine($"                {MethodIdConstFor(services, m)} => true,");
                sb.AppendLine("                _ => false");
                sb.AppendLine("            };");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // [NoMigrate] calls see, per [ServiceConfig] entry a [MetaStateVersion] condition names,
            // the highest branch that does not require migrating past the entity's schema: the
            // caller's own version when it is below the entity's next threshold for that config,
            // else the newest published below that threshold, else the latest patch of the current
            // schema's threshold branch. Entries no condition names do not gate the schema and get
            // the caller's usual version.
            if (allSkipMigrationMethods.Count > 0 && serviceConfigTypes.Count > 0)
            {
                string coldFloorError = $"\"[NoMigrate] call into '{stateTypeFullName}' without CallerClientVersion and no IConfigVersionResolver.CurrentClientVersion configured.\"";
                sb.AppendLine("        protected override SharedMeta.Core.MetaConfigVersion[] GetSchemaFloorServiceConfigVersionsForClient(int stateSchema, string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine($"            var _result = new SharedMeta.Core.MetaConfigVersion[{serviceConfigTypes.Count}];");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    var thresholds = allMigConds
                        .Where(c => c.ConfigTypeFullName == sc.ConfigType)
                        .GroupBy(c => c.StateVersion)
                        .OrderBy(g => g.Key)
                        .Select(g => (Schema: g.Key, g.First().Major, g.First().Minor))
                        .ToList();
                    var provider = $"_serviceConfigProvider_{sc.Ident}";
                    sb.AppendLine($"            if ({provider} != null)");
                    sb.AppendLine("            {");
                    if (thresholds.Count == 0)
                    {
                        sb.AppendLine($"                if (!TryResolveServiceConfigVersion_{sc.Ident}(clientVersion, out var _v{i}))");
                        sb.AppendLine($"                    throw new System.InvalidOperationException({coldFloorError});");
                        sb.AppendLine($"                _result[{i}] = _v{i};");
                    }
                    else
                    {
                        sb.AppendLine($"                SharedMeta.Core.MetaConfigVersion? _next{i} = stateSchema switch");
                        sb.AppendLine("                {");
                        foreach (var t in thresholds)
                            sb.AppendLine($"                    < {t.Schema} => new SharedMeta.Core.MetaConfigVersion({t.Major}, {t.Minor}, 0),");
                        sb.AppendLine("                    _ => null");
                        sb.AppendLine("                };");
                        sb.AppendLine($"                if (TryResolveServiceConfigVersion_{sc.Ident}(clientVersion, out var _caller{i}) && (_next{i} == null || _caller{i} < _next{i}.Value))");
                        sb.AppendLine($"                    _result[{i}] = _caller{i};");
                        sb.AppendLine($"                else if (_next{i} != null && {provider}.TryResolveLatestBelow(_next{i}.Value, out var _below{i}))");
                        sb.AppendLine($"                    _result[{i}] = _below{i};");
                        sb.AppendLine("                else");
                        sb.AppendLine($"                    _result[{i}] = stateSchema switch");
                        sb.AppendLine("                    {");
                        foreach (var t in Enumerable.Reverse(thresholds))
                            sb.AppendLine($"                        >= {t.Schema} => {provider}.ResolveLatestMatching({t.Major}, {t.Minor}),");
                        sb.AppendLine("                        _ => throw new System.InvalidOperationException(");
                        sb.AppendLine($"                            $\"[NoMigrate] call into '{stateTypeFullName}' at schema {{stateSchema}}: no {sc.ConfigType} version below {{_next{i}}} is known to run it under. \" +");
                        sb.AppendLine("                            \"The provider does not list its published versions (IMetaConfigProvider.TryResolveLatestBelow) and the caller's own version would require migration.\")");
                        sb.AppendLine("                    };");
                    }
                    sb.AppendLine("            }");
                }
                sb.AppendLine("            return _result;");
                sb.AppendLine("        }");
                sb.AppendLine();

                sb.AppendLine("        protected override object?[] GetSchemaFloorServiceConfigsForClient(int stateSchema, string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            var _versions = GetSchemaFloorServiceConfigVersionsForClient(stateSchema, clientVersion);");
                sb.AppendLine($"            var _result = new object?[{serviceConfigTypes.Count}];");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null)");
                    sb.AppendLine("            {");
                    sb.AppendLine($"                if (!_serviceConfigByVersion_{sc.Ident}.TryGetValue(_versions[{i}], out var _c{i}))");
                    sb.AppendLine($"                    _serviceConfigByVersion_{sc.Ident}[_versions[{i}]] = _c{i} = _serviceConfigProvider_{sc.Ident}.GetConfig(_versions[{i}]);");
                    sb.AppendLine($"                _result[{i}] = _c{i};");
                    sb.AppendLine("            }");
                }
                sb.AppendLine("            return _result;");
                sb.AppendLine("        }");
                sb.AppendLine();

                // The floor branch is typically one no live client resolves to, so an async-backed
                // provider has never materialized it.
                sb.AppendLine("        protected override async System.Threading.Tasks.Task WarmSchemaFloorConfigsAsync(int stateSchema, string? clientVersion)");
                sb.AppendLine("        {");
                sb.AppendLine("            DropConfigCachesIfRepublished();");
                sb.AppendLine("            var _versions = GetSchemaFloorServiceConfigVersionsForClient(stateSchema, clientVersion);");
                for (int i = 0; i < serviceConfigTypes.Count; i++)
                {
                    var sc = serviceConfigTypes[i];
                    sb.AppendLine($"            if (_serviceConfigProvider_{sc.Ident} != null && !_serviceConfigByVersion_{sc.Ident}.ContainsKey(_versions[{i}]))");
                    sb.AppendLine($"                _serviceConfigByVersion_{sc.Ident}[_versions[{i}]] = await _serviceConfigProvider_{sc.Ident}.GetConfigAsync(_versions[{i}]);");
                }
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // Service getter methods.
            // lazy creation now ALSO sets the service's instance Context property so
            // it doesn't have to look it up via MetaContextAccessor on every member access.
            // Each [MetaServiceImpl] partial declares `public MetaContext<TState> Context { get; internal set; }`.
            sb.AppendLine("        // Service getters");
            foreach (var service in services)
            {
                var baseName = GetBaseName(service.InterfaceName);
                var fieldName = GetFieldName(service.InterfaceName);
                sb.AppendLine($"        private {service.InterfaceName} Get{baseName}() => {fieldName} ??= new {service.ImplClassFullName}() {{ Context = MetaContext! }};");
                if (service.GeneratePatchTrackedCopy)
                {
                    var ptFieldName = fieldName + "PT";
                    sb.AppendLine($"        private {service.ImplClassFullName}_PatchTracked? {ptFieldName};");
                    sb.AppendLine($"        private {service.InterfaceName} Get{baseName}PatchTracked() => {ptFieldName} ??= new {service.ImplClassFullName}_PatchTracked() {{ Context = MetaContext! }};");
                }
            }

            // Sibling-resolver override. Returns the cached impl instance for any
            // service hosted on this provider's TState — null for any other interface.
            // The instance is wired into MetaContext.SiblingServiceResolver in
            // MetaProviderBase.Initialize, so cross-entity getters can short-circuit
            // self-targeted calls into typed sibling invocations (no serialization).
            sb.AppendLine();
            sb.AppendLine("        public override object? ResolveSiblingByType(System.Type interfaceType)");
            sb.AppendLine("        {");
            foreach (var service in services)
            {
                var baseName = GetBaseName(service.InterfaceName);
                if (service.GeneratePatchTrackedCopy)
                {
                    // When patch tracking is active (force-patch / ServerPatch / deep desync), hand
                    // out the sibling's PatchTracked copy so its mutations to the shared state route
                    // through the wrapper and land in the diff — otherwise a sibling call from a
                    // force-patched method would write the raw state and go missing from the patch.
                    sb.AppendLine($"            if (interfaceType == typeof({service.InterfaceName})) return MetaContext!.PatchWrapper != null ? Get{baseName}PatchTracked() : Get{baseName}();");
                }
                else
                {
                    sb.AppendLine($"            if (interfaceType == typeof({service.InterfaceName})) return Get{baseName}();");
                }
            }
            sb.AppendLine("            return null;");
            sb.AppendLine("        }");

            sb.AppendLine("    }");
        }

        private static void GenerateMetaProviderFactory(StringBuilder sb, string stateTypeFullName, string stateTypeName)
        {
            var providerName = $"Generated{stateTypeName}MetaProvider";
            var factoryName = $"Generated{stateTypeName}MetaProviderFactory";

            sb.AppendLine($"    /// <summary>");
            sb.AppendLine($"    /// Factory for {providerName}.");
            sb.AppendLine($"    /// </summary>");
            sb.AppendLine($"    public sealed class {factoryName} : IMetaProviderFactory<{stateTypeFullName}>");
            sb.AppendLine("    {");
            sb.AppendLine("        private readonly Func<Type, object>? _serviceResolver;");
            sb.AppendLine("        private readonly global::SharedMeta.Server.EntityCallHandler? _entityCallHandler;");
            sb.AppendLine("        private readonly Func<Type, object?>? _optionalServiceResolver;");
            sb.AppendLine();
            sb.AppendLine($"        public {factoryName}(");
            sb.AppendLine("            Func<Type, object>? serviceResolver = null,");
            sb.AppendLine("            global::SharedMeta.Server.EntityCallHandler? entityCallHandler = null,");
            sb.AppendLine("            Func<Type, object?>? optionalServiceResolver = null)");
            sb.AppendLine("        {");
            sb.AppendLine("            _serviceResolver = serviceResolver;");
            sb.AppendLine("            _entityCallHandler = entityCallHandler;");
            sb.AppendLine("            _optionalServiceResolver = optionalServiceResolver;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        public IMetaProvider<{stateTypeFullName}> Create()");
            sb.AppendLine("        {");
            // The factory deliberately activates nothing: [MetaServiceImpl(DeepDesync = true)] only
            // generates the supporting infrastructure, and who the analysis is on for is decided by
            // EntityGrainOptions.DeepDesyncMode, applied by EntityGrain on activation.
            sb.AppendLine($"            return new {providerName}(_serviceResolver, _entityCallHandler) {{ OptionalServiceResolver = _optionalServiceResolver }};");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        /// <summary>
        /// Implements each <c>[MetaServiceContract]</c>'s mirror against the service that inherits
        /// it, so code which cannot name the game's service — a framework grain delivering into a
        /// player's entity — can still make a typed, awaited call.
        /// </summary>
        /// <remarks>
        /// One instance serves every entity: the id is a call argument, so consumers inject this
        /// once and keep it. Each call constructs the per-entity <c>{Service}ServerApi</c>, which
        /// is a grain reference and a couple of fields.
        /// </remarks>
        private static void GenerateContractApis(StringBuilder sb, List<ServiceImplInfo> services)
        {
            var bindings = services
                .SelectMany(s => s.Contracts.Select(c => (Contract: c, Service: s)))
                .ToList();
            if (bindings.Count == 0) return;

            foreach (var group in bindings.GroupBy(b => b.Contract.ToDisplayString()))
            {
                if (group.Count() > 1)
                {
                    var names = string.Join(", ", group.Select(b => b.Service.InterfaceFullName));
                    sb.AppendLine($"#error SharedMeta: {group.Key} is inherited by more than one meta service ({names}). A contract resolves to one service — keep it on one, or implement the contract API yourself.");
                    sb.AppendLine();
                    return;
                }
            }

            foreach (var (contract, service) in bindings)
            {
                var apiName = MetaServiceContractApiGenerator.ApiNameFor(contract);
                var apiFqn = MetaServiceContractApiGenerator.ApiFqnFor(contract);
                var className = "Generated" + apiName.Substring(1);
                var extensions = $"global::{service.InterfaceNamespace}.Server.{GetBaseName(service.InterfaceName)}ServerApiExtensions";
                var serviceFqn = $"global::{service.InterfaceFullName}";

                sb.AppendLine("    /// <summary>");
                sb.AppendLine($"    /// Routes {contract.Name} calls to {service.InterfaceName}.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    public sealed class {className} : {apiFqn}");
                sb.AppendLine("    {");
                sb.AppendLine("        private readonly global::SharedMeta.Server.Core.IMetaServerApiFactory _factory;");
                sb.AppendLine();
                sb.AppendLine($"        public {className}(global::SharedMeta.Server.Core.IMetaServerApiFactory factory)");
                sb.AppendLine("            => _factory = factory;");

                foreach (var member in MetaServiceContractApiGenerator.MembersOf(contract))
                {
                    var name = MetaServiceContractApiGenerator.MirrorMethodName(member);
                    var returnType = MetaServiceContractApiGenerator.MirrorReturnType(member.ReturnType);
                    var declared = member.Parameters.Select(prm => $"{prm.Type.ToDisplayString()} @{prm.Name}");
                    var parameters = string.Join(", ", new[] { "string entityId" }.Concat(declared));
                    var arguments = string.Join(", ", member.Parameters.Select(prm => "@" + prm.Name));

                    sb.AppendLine();
                    sb.AppendLine($"        public {returnType} {name}({parameters})");
                    sb.AppendLine($"            => {extensions}.GetServerApi<{serviceFqn}>(_factory, entityId).{name}({arguments});");
                }

                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        /// <summary>
        /// The method's <c>GameMethodIds</c> constant, qualified by its own interface's namespace:
        /// services of one state may come from different service assemblies, each with its own table.
        /// </summary>
        private static string MethodIdConstFor(List<ServiceImplInfo> services, MethodSignatureInfo m)
        {
            var owner = services.FirstOrDefault(s => s.MethodSignatures.Any(x => ReferenceEquals(x, m)));
            return "global::" + (owner?.InterfaceNamespace ?? "") + ".Generated.GameMethodIds." +
                SignatureHashGenerator.MakeMethodIdConstName(m.ServiceName, m.MethodAlias, m.Version);
        }

        private static IReadOnlyList<string> DiscoveryOrRoot(IReadOnlyList<string>? discoveryNamespaces, string rootNamespace)
            => discoveryNamespaces != null && discoveryNamespaces.Count > 0 ? discoveryNamespaces : new[] { rootNamespace };

        private static void GenerateConfigureMetaExtension(
            StringBuilder sb,
            Dictionary<string, List<ServiceImplInfo>> byStateType,
            List<string> serverDeps,
            IReadOnlyList<string> discoveryNamespaces,
            bool hasOrleansConfig,
            bool emitCallTap,
            IReadOnlyList<string> statelessConfigTypes)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Extension methods for configuring meta services.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static class MetaServiceCollectionExtensions");
            sb.AppendLine("    {");
            sb.AppendLine("        /// <summary>");
            sb.AppendLine("        /// Register all meta services and provider factories.");
            sb.AppendLine("        /// Call this from your Orleans silo configuration.");
            sb.AppendLine("        /// </summary>");
            sb.AppendLine("        /// <param name=\"services\">The service collection.</param>");
            sb.AppendLine("        /// <param name=\"configureServices\">Optional callback to configure server services (IRandomService, etc).</param>");
            sb.AppendLine("        public static IServiceCollection ConfigureMeta(");
            sb.AppendLine("            this IServiceCollection services,");
            sb.AppendLine("            Action<IServiceCollection>? configureServices = null)");
            sb.AppendLine("        {");
            sb.AppendLine("            // Configure server-side services (e.g., IRandomService)");
            sb.AppendLine("            configureServices?.Invoke(services);");
            sb.AppendLine();
            sb.AppendLine("            // Populate DispatchResult.True/False/Int/Void cache at host startup —");
            sb.AppendLine("            // hosted service ctor resolves IMetaSerializer and calls InitializeCache");
            sb.AppendLine("            // before any grain activation can dispatch a method.");
            sb.AppendLine("            services.AddHostedService<global::SharedMeta.Server.Core.DispatchResultCacheInitializer>();");
            sb.AppendLine();
            // Which services can report is a compile-time fact — pass the names, not a count, so the
            // startup line can say what is covered rather than only complaining when nothing is.
            var deepDesyncServices = byStateType.Values
                .SelectMany(impls => impls)
                .Where(impl => impl.DeepDesync)
                .Select(impl => impl.InterfaceName)
                .Distinct()
                .OrderBy(n => n, System.StringComparer.Ordinal)
                .ToList();
            var deepDesyncNames = string.Join(", ", deepDesyncServices.Select(n => $"\"{n}\""));
            sb.AppendLine($"            services.AddHostedService(sp => new global::SharedMeta.Server.Core.DeepDesyncStartupReport(new string[] {{ {deepDesyncNames} }}, sp.GetService<Microsoft.Extensions.Options.IOptions<global::SharedMeta.Server.Core.Grains.EntityGrainOptions>>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<global::SharedMeta.Server.Core.DeepDesyncStartupReport>>()));");
            sb.AppendLine();
            sb.AppendLine("            // Register provider factories for each state type");
            sb.AppendLine("            // Note: entityCallHandler is null here - set by Orleans grain when needed for cross-entity calls");

            foreach (var kvp in byStateType)
            {
                var stateTypeName = kvp.Value.First().StateTypeName;
                var stateTypeFullName = kvp.Key;
                var factoryName = $"Generated{stateTypeName}MetaProviderFactory";

                sb.AppendLine($"            services.AddSingleton<IMetaProviderFactory<{stateTypeFullName}>>(sp =>");
                sb.AppendLine($"                new {factoryName}(");
                sb.AppendLine("                    t => sp.GetRequiredService(t),");
                sb.AppendLine("                    entityCallHandler: null,");
                sb.AppendLine("                    optionalServiceResolver: t => sp.GetService(t)));");
                sb.AppendLine();
            }

            sb.AppendLine("            // Register entity grain resolver");
            sb.AppendLine("            services.AddSingleton<SharedMeta.Server.Core.Grains.IEntityGrainResolver>(GeneratedEntityGrainResolver.Instance);");
            sb.AppendLine();
            if (emitCallTap)
            {
                sb.AppendLine("            // Method table and argument codecs for the referenced call tap.");
                sb.AppendLine($"            services.AddSingleton<SharedMeta.Server.Core.Diagnostics.IMetaMethodDescriptors>({MetaMethodDescriptorGenerator.ClassName}.Instance);");
                sb.AppendLine();
            }
            sb.AppendLine("            // DI handle for the generated {Service}ServerApi accessors, so callers never have to");
            sb.AppendLine("            // resolve and pass a serializer that DI already holds.");
            sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
            sb.AppendLine("                .TryAddSingleton<SharedMeta.Server.Core.IMetaServerApiFactory, SharedMeta.Server.Core.MetaServerApiFactory>(services);");
            sb.AppendLine();
            sb.AppendLine("            // Permission store for [RequirePermission]. TryAdd so a host that registered its own");
            sb.AppendLine("            // account-backed implementation keeps it; otherwise permissions work unwired.");
            sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
            sb.AppendLine("                .TryAddSingleton<SharedMeta.Server.Permissions.IPlayerEntitlements, SharedMeta.Server.Core.Permissions.GrainPlayerEntitlements>(services);");
            sb.AppendLine();

            var contractBindings = byStateType.Values.SelectMany(v => v)
                .SelectMany(s => s.Contracts)
                .GroupBy(c => c.ToDisplayString())
                .Select(g => g.First())
                .ToList();
            if (contractBindings.Count > 0)
            {
                sb.AppendLine("            // Lets framework code reach a game service by contract, without naming it.");
                foreach (var contract in contractBindings)
                {
                    var apiName = MetaServiceContractApiGenerator.ApiNameFor(contract);
                    var apiFqn = MetaServiceContractApiGenerator.ApiFqnFor(contract);
                    sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
                    sb.AppendLine($"                .TryAddSingleton<{apiFqn}, Generated{apiName.Substring(1)}>(services);");
                }
                sb.AppendLine();
            }

            sb.AppendLine("            // Register the generated MetaServerSignature singleton so EntityGrain can");
            sb.AppendLine("            // resolve server-side method ids for the wire MetaOperation.MethodId field, and");
            sb.AppendLine("            // ClientSignatureRegistry can compute per-client capability + method-id maps.");
            var signatureExpr = discoveryNamespaces.Count == 1
                ? $"global::{discoveryNamespaces[0]}.GameServiceDiscoveryBase.ServerSignature"
                : "SharedMeta.Core.Transport.MetaServerSignature.Merge("
                    + string.Join(", ", discoveryNamespaces.Select(n => $"global::{n}.GameServiceDiscoveryBase.ServerSignature")) + ")";
            sb.AppendLine($"            services.AddSingleton<SharedMeta.Core.Transport.MetaServerSignature>({signatureExpr});");
            sb.AppendLine();
            sb.AppendLine("            // Per-silo client-signature registry — idempotent (TryAddSingleton).");
            sb.AppendLine("            SharedMeta.Server.Core.Session.ClientSignatureRegistryExtensions.AddSharedMetaClientSignatureRegistry(services);");
            sb.AppendLine();
            sb.AppendLine("            // Subscriber records: host-chosen store, falling back to \"Default\" when none is registered.");
            sb.AppendLine("            SharedMeta.Server.Core.Grains.EntitySubscriptionStorage.AddSharedMetaSubscriptionStorage(services);");
            sb.AppendLine();
            sb.AppendLine("            // Session resume records: host-chosen store, falling back to \"Default\" when none is registered.");
            sb.AppendLine("            SharedMeta.Server.Core.Session.SessionStorage.AddSharedMetaSessionStorage(services);");
            sb.AppendLine();
            sb.AppendLine("            // Register config download URL resolver as fallback only — TryAdd lets a host-side");
            sb.AppendLine("            // AddSingleton<IConfigDownloadUrlResolver>(...) win without RemoveAll/ordering tricks. The");
            sb.AppendLine("            // default GeneratedConfigDownloadUrlResolver delegates to IMetaConfigProvider<T>.GetDownloadUrl");
            sb.AppendLine("            // which defaults to null; hosts that serve real download URLs ship their own resolver.");
            sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
            sb.AppendLine("                .TryAddSingleton<SharedMeta.Server.Core.IConfigDownloadUrlResolver>(services, sp => new GeneratedConfigDownloadUrlResolver(sp));");
            sb.AppendLine();
            sb.AppendLine("            // Register IConfigByteSource — non-generic source that materializes config bytes");
            sb.AppendLine("            // for any stateTypeName declared in this assembly. Used by app.MapMetaConfigDownload() to");
            sb.AppendLine("            // serve all configs from a single endpoint.");
            sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
            sb.AppendLine("                .TryAddSingleton<SharedMeta.Server.Core.IConfigByteSource>(services, sp => new GeneratedConfigByteSource(sp));");
            sb.AppendLine();
            sb.AppendLine("            // Register IConfigCatalog — typed dispatcher (one HandleAsync<TConfig> per");
            sb.AppendLine("            // [MetaConfig]) consumed by the admin grain and bootstrap hosted service.");
            sb.AppendLine("            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions");
            sb.AppendLine("                .TryAddSingleton<SharedMeta.Server.Core.Config.Admin.IConfigCatalog, GeneratedConfigCatalog>(services);");
            sb.AppendLine();
            // Auto-register IConfigRegistry façade + a BroadcastingConfigProvider<T>
            // per discovered [MetaConfig] type. Replaces per-type AddSharedMetaConfigProvider<T>()
            // boilerplate that previously lived in user Program.cs. Emitted only when the host
            // references SharedMeta.Orleans — pure SharedMeta.Server.Core hosts (tests, alt
            // backends) skip the Orleans wiring.
            if (hasOrleansConfig)
            {
                // Every type a provider of the state resolves — a missing registration makes
                // ServiceResolver(typeof(IMetaConfigProvider<T>)) throw in the generated
                // OnInitialize(), leaving that config's version at default(0,0,0).
                var configTypesForRegistration = byStateType.Values
                    .SelectMany(StateConfigTypes)
                    .Concat(statelessConfigTypes)
                    .Distinct()
                    .ToList();
                if (configTypesForRegistration.Count > 0)
                {
                    sb.AppendLine("            // Auto-registered IConfigRegistry façade + BroadcastingConfigProvider<T> per [MetaConfig].");
                    sb.AppendLine("            SharedMeta.Orleans.Config.ConfigVersioningExtensions.AddSharedMetaConfigVersioning(services);");
                    foreach (var configFullName in configTypesForRegistration)
                    {
                        sb.AppendLine($"            SharedMeta.Orleans.Config.ConfigVersioningExtensions.AddSharedMetaConfigProvider<{configFullName}>(services);");
                    }
                    sb.AppendLine();
                }
            }
            sb.AppendLine("            // Register patch schema registry (used by diagnostic / desync paths to render PatchNode trees as readable JSON)");
            sb.AppendLine("            services.AddSingleton<SharedMeta.Core.Patch.IPatchSchemaRegistry>(sp =>");
            sb.AppendLine("            {");
            sb.AppendLine("                var byState = new System.Collections.Generic.Dictionary<string, SharedMeta.Core.Patch.IPatchSchema>");
            sb.AppendLine("                {");
            foreach (var kvp in byStateType)
            {
                var stateTypeFullName = kvp.Key;
                sb.AppendLine($"                    [\"{stateTypeFullName}\"] = {stateTypeFullName}PatchSchema.Instance,");
            }
            sb.AppendLine("                };");
            sb.AppendLine("                var byService = new System.Collections.Generic.Dictionary<string, SharedMeta.Core.Patch.IPatchSchema>");
            sb.AppendLine("                {");
            foreach (var kvp in byStateType)
            {
                var stateTypeFullName = kvp.Key;
                foreach (var svc in kvp.Value)
                {
                    sb.AppendLine($"                    [\"{svc.InterfaceName}\"] = {stateTypeFullName}PatchSchema.Instance,");
                }
            }
            sb.AppendLine("                };");
            sb.AppendLine("                return new SharedMeta.Core.Patch.PatchSchemaRegistry(byState, byService);");
            sb.AppendLine("            });");
            sb.AppendLine();
            sb.AppendLine("            // Register ClientVersionPolicy (runtime-mutable version gate)");
            sb.AppendLine("            // Initialized from MetaTransportOptions; update MinClientVersion at runtime without restart.");
            sb.AppendLine("            if (!services.Any(s => s.ServiceType == typeof(SharedMeta.Server.Core.Transport.ClientVersionPolicy)))");
            sb.AppendLine("            {");
            sb.AppendLine("                services.AddSingleton(sp =>");
            sb.AppendLine("                {");
            sb.AppendLine("                    var opts = sp.GetService<SharedMeta.Server.Core.Transport.MetaTransportOptions>();");
            sb.AppendLine("                    var grainFactory = sp.GetService<Orleans.IGrainFactory>();");
            sb.AppendLine("                    return new SharedMeta.Server.Core.Transport.ClientVersionPolicy(opts?.ServerVersion, opts?.MinClientVersion, opts?.MaxClientVersion, grainFactory, sp.GetService<Microsoft.Extensions.Logging.ILogger<SharedMeta.Server.Core.Transport.ClientVersionPolicy>>());");
            sb.AppendLine("                });");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            // Register MetaConnectionHandlerFactory with signature validator + transport options + serializer + schema registry + version policy + client signature registry + server signature + player identity validator");
            sb.AppendLine("            services.AddSingleton<SharedMeta.Server.Core.Transport.IMetaConnectionHandlerFactory>(sp =>");
            sb.AppendLine("                new SharedMeta.Server.Core.Transport.MetaConnectionHandlerFactory(");
            sb.AppendLine("                    sp.GetRequiredService<Orleans.IGrainFactory>(),");
            sb.AppendLine("                    sp.GetRequiredService<SharedMeta.Server.Core.Grains.IEntityGrainResolver>(),");
            sb.AppendLine("                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Core.Transport.MetaTransportOptions>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Core.IMetaSerializer>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Core.Patch.IPatchSchemaRegistry>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Core.Transport.ClientVersionPolicy>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Core.Session.IClientSignatureRegistry>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Core.Transport.MetaServerSignature>(),");
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Core.Transport.IPlayerIdentityValidator>(),");
            // Deep desync activation is decided at session connect, so the handler needs the same
            // options the entity grains read. Constructed by hand here, so it must be passed
            // explicitly — an omitted optional argument would silently leave every silo on the
            // default mode no matter what the host configured.
            sb.AppendLine("                    sp.GetService<Microsoft.Extensions.Options.IOptions<SharedMeta.Server.Core.Grains.EntityGrainOptions>>(),");
            // Same trap, and the one [RequirePermission] rides on: the handler resolves the caller's
            // set once at SessionConnect and stamps it on every RpcCall. Omitted, the store above is
            // registered and written by admin tooling but never read — the connect answer carries no
            // permissions, so the client's set stays unknown and every gated call is refused with
            // nothing to show for the grant.
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Permissions.IPlayerEntitlements>(),");
            // Telemetry options + observers. Hand-built factory again: omitted, the handler would
            // run on default telemetry options whatever the host configured.
            sb.AppendLine("                    sp.GetService<SharedMeta.Server.Core.Telemetry.SharedMetaTelemetry>()));");
            sb.AppendLine();
            sb.AppendLine("            // Observability: options (MetaTelemetryOptions) + SharedMetaTelemetry singleton. Idempotent;");
            sb.AppendLine("            // hosts configure through services.AddSharedMetaTelemetry(o => ...) or Configure<MetaTelemetryOptions>.");
            sb.AppendLine("            SharedMeta.Server.Core.Telemetry.TelemetryServiceCollectionExtensions.AddSharedMetaTelemetry(services);");
            sb.AppendLine();

            sb.AppendLine("            return services;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        private static string GetBaseName(string interfaceName)
        {
            if (interfaceName.StartsWith("I") && interfaceName.Length > 1 && char.IsUpper(interfaceName[1]))
            {
                return interfaceName.Substring(1);
            }
            return interfaceName;
        }

        private static string GetFieldName(string interfaceName)
        {
            var baseName = GetBaseName(interfaceName);
            return "_" + char.ToLower(baseName[0]) + baseName.Substring(1);
        }

        /// <summary>
        /// Generate compile-time entity grain resolver.
        /// Replaces runtime reflection (FindStateType + MakeGenericType) with a generated switch.
        /// </summary>
        private static void GenerateEntityGrainResolver(
            StringBuilder sb,
            Dictionary<string, List<ServiceImplInfo>> byStateType)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Generated entity grain resolver.");
            sb.AppendLine("    /// Resolves state type names to IEntityGrain references using compile-time switch.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public sealed class GeneratedEntityGrainResolver : SharedMeta.Server.Core.Grains.IEntityGrainResolver");
            sb.AppendLine("    {");
            sb.AppendLine("        public static readonly GeneratedEntityGrainResolver Instance = new();");
            sb.AppendLine();
            sb.AppendLine("        public IEntityGrainBase? GetEntityGrain(Orleans.IGrainFactory grainFactory, string stateTypeName, string entityId)");
            sb.AppendLine("        {");
            sb.AppendLine("            return stateTypeName switch");
            sb.AppendLine("            {");

            foreach (var kvp in byStateType)
            {
                var stateTypeFullName = kvp.Key;
                var state = kvp.Value.First();
                sb.AppendLine(state.SharesStateTypeName
                    ? $"                \"{stateTypeFullName}\""
                    : $"                \"{state.StateTypeName}\" or \"{stateTypeFullName}\"");
                sb.AppendLine($"                    => grainFactory.GetGrain<IEntityGrain<{stateTypeFullName}>>(entityId),");
            }

            sb.AppendLine("                _ => null");
            sb.AppendLine("            };");
            sb.AppendLine("        }");
            sb.AppendLine();

            // Generate GetEntityGrainByService (for cross-entity calls by service name)
            sb.AppendLine("        public IEntityGrainBase? GetEntityGrainByService(Orleans.IGrainFactory grainFactory, string serviceName, string entityId)");
            sb.AppendLine("        {");
            sb.AppendLine("            return serviceName switch");
            sb.AppendLine("            {");

            foreach (var kvp in byStateType)
            {
                var stateTypeFullName = kvp.Key;
                foreach (var service in kvp.Value)
                {
                    sb.AppendLine($"                \"{service.InterfaceName}\" => grainFactory.GetGrain<IEntityGrain<{stateTypeFullName}>>(entityId),");
                }
            }

            sb.AppendLine("                _ => null");
            sb.AppendLine("            };");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        /// <summary>
        /// Every config type a state's providers resolve: each <c>[ServiceConfig]</c> entry across
        /// the services sharing the state, then each type a <c>[MetaStateVersion]</c> gate names —
        /// a gate-only type still needs a registered, published provider to answer which version a
        /// client resolves. Deduped, first-seen order.
        /// </summary>
        private static List<string> StateConfigTypes(List<ServiceImplInfo> services)
        {
            var result = new List<string>();
            foreach (var t in services.SelectMany(s => s.ServiceConfigTypeFullNames)
                         .Concat(services.SelectMany(s => s.MigrationConditions).Select(c => c.ConfigTypeFullName)))
            {
                if (!result.Contains(t)) result.Add(t);
            }
            return result;
        }

        /// <summary>
        /// One row per (state, configType) pair a state exposes (see <see cref="StateConfigTypes"/>).
        /// Feeds <see cref="GenerateConfigByteSource"/> / <see cref="GenerateConfigDownloadUrlResolver"/>
        /// and the config catalog.
        /// </summary>
        /// <remarks>
        /// A config only a <c>[StatelessMetaService]</c> uses has no state: its row carries a null
        /// state, and the catalog lists it without an owner.
        /// </remarks>
        private static List<(string? StateTypeFullName, string? StateTypeName, string ConfigTypeFullName)> CollectStateConfigPairs(
            Dictionary<string, List<ServiceImplInfo>> byStateType, IReadOnlyList<string> statelessConfigTypes)
        {
            var result = new List<(string?, string?, string)>();
            foreach (var kvp in byStateType)
            {
                var stateTypeName = kvp.Value.First().StateTypeName;
                foreach (var configType in StateConfigTypes(kvp.Value))
                    result.Add((kvp.Key, stateTypeName, configType));
            }
            foreach (var configType in statelessConfigTypes)
                if (!result.Any(r => r.Item3 == configType))
                    result.Add((null, null, configType));
            return result;
        }

        private static HashSet<string/*ConfigTypeFullName*/> CollectConfigs(
            Dictionary<string, List<ServiceImplInfo>> byStateType, IReadOnlyList<string> statelessConfigTypes)
            => new HashSet<string>(byStateType.Values.SelectMany(StateConfigTypes).Concat(statelessConfigTypes));

        // Field identifier is per CONFIG TYPE (not per state) — several states commonly share
        // one config type (e.g. a SessionConfig used by many services), and DI resolves the
        // same IMetaConfigProvider<TConfig> singleton either way, so one field/one GetService
        // call covers every (state, configType) pair naming that type.
        private static string ConfigFieldIdent(string configTypeFullName)
            => "_config_" + new string(configTypeFullName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

        /// <summary>
        /// Generate IConfigByteSource implementation — non-generic,
        /// auto-routes (configTypeName, version) to the right
        /// IMetaConfigProvider&lt;TConfig&gt; using the same state→config map as
        /// GeneratedConfigDownloadUrlResolver, serializes via the supplied IMetaSerializer.
        /// </summary>
        private static void GenerateConfigByteSource(
            StringBuilder sb,
            Dictionary<string, List<ServiceImplInfo>> byStateType,
            IReadOnlyList<string> statelessConfigTypes)
        {
            var stateConfigPairs = CollectStateConfigPairs(byStateType, statelessConfigTypes);
            var distinctConfigTypes = stateConfigPairs.Select(p => p.ConfigTypeFullName).Distinct().ToList();

            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Generated non-generic config byte source. Pair with app.MapMetaConfigDownload()");
            sb.AppendLine("    /// (no generic parameter) to serve all configs from a single endpoint, routed by");
            sb.AppendLine("    /// configTypeName (Type.FullName) at request time.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public sealed class GeneratedConfigByteSource : SharedMeta.Server.Core.IConfigByteSource");
            sb.AppendLine("    {");

            if (distinctConfigTypes.Count > 0)
            {
                foreach (var configType in distinctConfigTypes)
                {
                    sb.AppendLine($"        private readonly SharedMeta.Server.Core.IMetaConfigProvider<{configType}>? {ConfigFieldIdent(configType)};");
                }
                sb.AppendLine();

                sb.AppendLine("        public GeneratedConfigByteSource(System.IServiceProvider sp)");
                sb.AppendLine("        {");
                foreach (var configType in distinctConfigTypes)
                {
                    sb.AppendLine($"            {ConfigFieldIdent(configType)} = sp.GetService<SharedMeta.Server.Core.IMetaConfigProvider<{configType}>>();");
                }
                sb.AppendLine("        }");
                sb.AppendLine();

                sb.AppendLine("        public byte[]? GetBytes(SharedMeta.Core.IMetaSerializer serializer, string configTypeName, SharedMeta.Core.MetaConfigVersion version)");
                sb.AppendLine("        {");
                sb.AppendLine("            switch (configTypeName)");
                sb.AppendLine("            {");

                // Matched against Type.FullName, which is what clients send: a nested config is
                // "Outer+Inner" there, "Outer.Inner" in the symbol's display string.
                foreach (var configTypeFullName in distinctConfigTypes)
                {
                    var fieldName = ConfigFieldIdent(configTypeFullName);
                    sb.AppendLine($"                case var _n when _n == typeof({configTypeFullName}).FullName:");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    if ({fieldName} == null) return null;");
                    sb.AppendLine($"                    var cfg = {fieldName}.GetConfig(version);");
                    sb.AppendLine($"                    return cfg == null ? null : serializer.PackForExternalUsage(cfg);");
                    sb.AppendLine($"                }}");
                }

                sb.AppendLine("                default: return null;");
                sb.AppendLine("            }");
                sb.AppendLine("    }");

                sb.AppendLine("        public async Task<byte[]?> GetBytesAsync(SharedMeta.Core.IMetaSerializer serializer, string configTypeName, SharedMeta.Core.MetaConfigVersion version)");
                sb.AppendLine("        {");
                sb.AppendLine("            switch (configTypeName)");
                sb.AppendLine("            {");

                foreach (var configTypeFullName in distinctConfigTypes)
                {
                    var fieldName = ConfigFieldIdent(configTypeFullName);
                    sb.AppendLine($"                case var _n when _n == typeof({configTypeFullName}).FullName:");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    if ({fieldName} == null) return null;");
                    sb.AppendLine($"                    var cfg = await {fieldName}.GetConfigAsync(version);");
                    sb.AppendLine($"                    return cfg == null ? null : serializer.PackForExternalUsage(cfg);");
                    sb.AppendLine($"                }}");
                }

                sb.AppendLine("                default: return null;");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }
            else
            {
                sb.AppendLine("        public GeneratedConfigByteSource(System.IServiceProvider sp) { }");
                sb.AppendLine();
                sb.AppendLine("        public byte[]? GetBytes(SharedMeta.Core.IMetaSerializer serializer, string configTypeName, SharedMeta.Core.MetaConfigVersion version) => null;");
                sb.AppendLine("        public Task<byte[]?> GetBytesAsync(SharedMeta.Core.IMetaSerializer serializer, string configTypeName, SharedMeta.Core.MetaConfigVersion version) => Task.FromResult<byte[]?>(null);");
            }

            sb.AppendLine("    }");

            // Generated IConfigCatalog — typed dispatcher used by the admin grain and
            // bootstrap hosted service. Closes TConfig at compile time per [MetaConfig] type;
            // framework callers invoke HandleAsync<TConfig> through IConfigCatalogHandler.
            // The catalog is per [MetaConfig] TYPE, but stateConfigPairs holds one record per
            // (state, configType) pair. Dedup by ConfigTypeFullName so N states/services sharing
            // one config type don't produce duplicate catalog rows — ConfigAdminGrain.ListConfigsAsync
            // would otherwise show N sections for the same config and ForEachAsync would warm the
            // same provider N times. OwnerStateType takes the first pair's state (optional
            // metadata only — dispatch is by HandleAsync<TConfig>, not by state).
            GenerateConfigCatalog(sb, stateConfigPairs
                .GroupBy(e => e.ConfigTypeFullName)
                .Select(g => g.First())
                .Select(e => (e.ConfigTypeFullName, e.StateTypeFullName))
                .ToList());
        }

        /// <summary>
        /// Emits <c>GeneratedConfigCatalog : IConfigCatalog</c> with one
        /// <c>HandleAsync&lt;TConfig&gt;</c> dispatch per <c>[MetaConfig]</c> type. Replaces
        /// the runtime <c>IConfigByteSource.Configs</c> list — framework code consumes the
        /// catalog through the visitor interface without ever touching <c>System.Type</c>.
        /// </summary>
        private static void GenerateConfigCatalog(StringBuilder sb, List<(string ConfigTypeFullName, string? StateTypeFullName)> entries)
        {
            sb.AppendLine();
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Generated typed dispatcher over every [MetaConfig] in this assembly.");
            sb.AppendLine("    /// Closes TConfig at the compile-time callback sites — bootstrap + admin grain");
            sb.AppendLine("    /// iterate without reflection or Type arguments.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public sealed class GeneratedConfigCatalog : SharedMeta.Server.Core.Config.Admin.IConfigCatalog");
            sb.AppendLine("    {");
            sb.AppendLine("        private static readonly System.Collections.Generic.IReadOnlyList<SharedMeta.Server.Core.Config.Admin.ConfigCatalogEntry> _entries = new SharedMeta.Server.Core.Config.Admin.ConfigCatalogEntry[]");
            sb.AppendLine("        {");
            foreach (var e in entries)
            {
                sb.AppendLine("            new SharedMeta.Server.Core.Config.Admin.ConfigCatalogEntry");
                sb.AppendLine("            {");
                sb.AppendLine($"                FullName = typeof({e.ConfigTypeFullName}).FullName!,");
                sb.AppendLine($"                DisplayName = typeof({e.ConfigTypeFullName}).Name,");
                sb.AppendLine(e.StateTypeFullName == null
                    ? "                OwnerStateType = null,"
                    : $"                OwnerStateType = typeof({e.StateTypeFullName}),");
                sb.AppendLine("            },");
            }
            sb.AppendLine("        };");
            sb.AppendLine();
            sb.AppendLine("        public System.Collections.Generic.IReadOnlyList<SharedMeta.Server.Core.Config.Admin.ConfigCatalogEntry> Entries => _entries;");
            sb.AppendLine();
            sb.AppendLine("        public async System.Threading.Tasks.Task ForEachAsync(");
            sb.AppendLine("            SharedMeta.Server.Core.Config.Admin.IConfigCatalogHandler handler,");
            sb.AppendLine("            System.Threading.CancellationToken cancellationToken = default)");
            sb.AppendLine("        {");
            foreach (var e in entries)
            {
                sb.AppendLine($"            await handler.HandleAsync<{e.ConfigTypeFullName}>(typeof({e.ConfigTypeFullName}).FullName!, typeof({e.ConfigTypeFullName}).Name, cancellationToken);");
            }
            if (entries.Count == 0)
                sb.AppendLine("            await System.Threading.Tasks.Task.CompletedTask;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public async System.Threading.Tasks.Task<bool> TryDispatchAsync(");
            sb.AppendLine("            string name,");
            sb.AppendLine("            SharedMeta.Server.Core.Config.Admin.IConfigCatalogHandler handler,");
            sb.AppendLine("            System.Threading.CancellationToken cancellationToken = default)");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (name)");
            sb.AppendLine("            {");
            foreach (var e in entries)
            {
                sb.AppendLine($"                case var n when n == typeof({e.ConfigTypeFullName}).FullName || n == typeof({e.ConfigTypeFullName}).Name:");
                sb.AppendLine($"                    await handler.HandleAsync<{e.ConfigTypeFullName}>(typeof({e.ConfigTypeFullName}).FullName!, typeof({e.ConfigTypeFullName}).Name, cancellationToken);");
                sb.AppendLine("                    return true;");
            }
            sb.AppendLine("                default: return false;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        /// <summary>
        /// Generate IConfigDownloadUrlResolver implementation.
        /// Resolves config download URLs via IMetaConfigProvider instances from DI.
        /// </summary>
        private static void GenerateConfigDownloadUrlResolver(
            StringBuilder sb,
            Dictionary<string, List<ServiceImplInfo>> byStateType,
            IReadOnlyList<string> statelessConfigTypes)
        {
            var distinctConfigTypes = CollectConfigs(byStateType, statelessConfigTypes);

            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Generated config download URL resolver.");
            sb.AppendLine("    /// Resolves download URLs via IMetaConfigProvider instances from DI, routed by");
            sb.AppendLine("    /// configTypeName (Type.FullName).");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public sealed class GeneratedConfigDownloadUrlResolver : SharedMeta.Server.Core.IConfigDownloadUrlResolver");
            sb.AppendLine("    {");

            if (distinctConfigTypes.Count > 0)
            {
                // Fields for each config provider — one per distinct config TYPE (not per
                // state); several states commonly share a config type.
                foreach (var configType in distinctConfigTypes)
                {
                    sb.AppendLine($"        private readonly SharedMeta.Server.Core.IMetaConfigProvider<{configType}>? {ConfigFieldIdent(configType)};");
                }
                sb.AppendLine();

                // Constructor
                sb.AppendLine("        public GeneratedConfigDownloadUrlResolver(System.IServiceProvider sp)");
                sb.AppendLine("        {");
                foreach (var configType in distinctConfigTypes)
                {
                    sb.AppendLine($"            {ConfigFieldIdent(configType)} = sp.GetService<SharedMeta.Server.Core.IMetaConfigProvider<{configType}>>();");
                }
                sb.AppendLine("        }");
                sb.AppendLine();

                // GetDownloadUrl
                sb.AppendLine("        public string? GetDownloadUrl(string configTypeName, SharedMeta.Core.MetaConfigVersion version)");
                sb.AppendLine("        {");
                sb.AppendLine("            return configTypeName switch");
                sb.AppendLine("            {");

                foreach (var configTypeFullName in distinctConfigTypes) {
                    var fieldName = ConfigFieldIdent(configTypeFullName);
                    sb.AppendLine($"                var _n when _n == typeof({configTypeFullName}).FullName => {fieldName}?.GetDownloadUrl(version),");
                }

                sb.AppendLine("                _ => null");
                sb.AppendLine("            };");
                sb.AppendLine("        }");
            }
            else
            {
                // No config providers — return null always
                sb.AppendLine("        public GeneratedConfigDownloadUrlResolver(System.IServiceProvider sp) { }");
                sb.AppendLine();
                sb.AppendLine("        public string? GetDownloadUrl(string configTypeName, SharedMeta.Core.MetaConfigVersion version) => null;");
            }

            sb.AppendLine("    }");
        }

    }
}
