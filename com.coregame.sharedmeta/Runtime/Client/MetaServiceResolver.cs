using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Network;
using SharedMeta.Core.Random;

namespace SharedMeta.Client
{
    /// <summary>
    /// Default implementation of IMetaServiceResolver.
    /// Manages connections to entities and provides typed API clients.
    /// Uses INetwork-based architecture with dual-mode (Server/Optimistic) support.
    /// </summary>
    public class MetaServiceResolver : IMetaServiceResolver, ICrossEntityResolver, IDisposable
    {
        private readonly Func<string, string, Task<NetworkSubscribeResult>> _networkFactory;
        private readonly IMetaSerializer _serializer;
        private readonly IExecutionModeProvider _modeProvider;
        private readonly IDesyncDiagnostics? _diagnostics;
        private readonly Dictionary<Type, MetaServiceConfig> _serviceConfigs = new();
        // Everything keyed by state-type name lives in one entry. Three parallel dictionaries used
        // to be filled independently at registration — three places for the same key to drift, and
        // a lookup that had to hit two of them to assemble one answer.
        private readonly Dictionary<string, StateTypeEntry> _byStateTypeName = new();
        // Indexed by ServiceName ("ICounterService" etc.) so the entity-level broadcast handler
        // can look up a foreign service's EntityReplayDispatcher when no state-data was sent.
        private readonly Dictionary<string, MetaServiceConfig> _configsByServiceName = new();
        // 0.24.0+ Indexed by client-local MethodId — populated from each registered
        // MetaServiceConfig's MethodIds set. The entity-level broadcast handler routes
        // a foreign-service broadcast by looking up the owning service via this table.
        // Flat array rather than a map: ids are handed out dense from 0 in canonical sort order,
        // so the table stays the size of the method count and the inbound-broadcast path pays an
        // index instead of a hash. Swapped wholesale on grow — readers must snapshot the field.
        private MetaServiceConfig?[] _configsByMethodId = Array.Empty<MetaServiceConfig?>();
        // Keyed by (entityId, StateType) — NOT entityId alone. The server addresses entities by
        // (state type, entityId) (an Orleans grain identity), so the same entityId string is a
        // valid, independent identity across different state types (e.g. Inventory:playerId,
        // Profile:playerId, Wallet:playerId for a UserOwned convention). Outer key is entityId,
        // inner key is the connection's StateType. Use the TryGetConnection/SetConnection/
        // RemoveConnection/GetConnectionsForEntity helpers below instead of touching this directly.
        private readonly Dictionary<string, Dictionary<Type, EntityConnection>> _connections = new();
        // Subscribes in flight, same identity as _connections. An entry exists only until its
        // connection lands in _connections (or the subscribe fails / is cancelled by a disconnect).
        private readonly Dictionary<(string EntityId, Type StateType), PendingSubscribe> _pendingSubscribes = new();
        // Provider registered per TConfig type — single point of materialization for entity
        // configs at subscribe time. Replaces the pre-0.14.0 cache + downloader + URL factory +
        // bundled-factory chain. Keyed by typeof(TConfig); values are typed closures that the
        // generic Register{Try}ConfigProvider<TConfig> methods build at registration time so the
        // hot path stays reflection-free.
        private readonly Dictionary<Type, Func<MetaConfigVersion, Task<object?>>> _configProviders = new();
        // Per-TConfig cache-wipe hook, populated when a registered provider implements
        // IClearableConfigProvider (DownloadingConfigProvider / CompositeConfigProvider).
        // Invoked by ClearConfigCaches() — the client-side debug/dev command. Keyed by type so
        // re-registration replaces rather than accumulates.
        private readonly Dictionary<Type, Action> _configCacheClearHooks = new();
        // Within-session memo of resolved configs, keyed by (TConfig type, version). A config is
        // immutable per (type, version), and several entities commonly share one config type
        // (e.g. ProfileState + ExpeditionState both use ExpeditionConfig). Without this, each
        // entity subscribe re-invokes the provider — a cache-less DownloadingConfigProvider then
        // re-downloads the same bytes once per entity. This dedups across entities (and dedups
        // concurrent in-flight subscribes by sharing the Task); cleared by ClearConfigCaches.
        private readonly Dictionary<(Type, MetaConfigVersion), Task<object?>> _resolvedConfigByVersion = new();
        private readonly object _lock = new();

        /// <summary>
        /// Raised after a connection's API clients have been disposed and the connection dropped —
        /// by <see cref="DisconnectAsync(string)"/>, its per-state overload, or the
        /// <see cref="ClearAllConnections"/> that a supersede restart performs. Arguments are the
        /// entity id and the connection's state type.
        /// <para>
        /// Nothing re-subscribes on its own after a supersede restart, so this is the signal game
        /// code needs to restore its entities (and to show that the entity is unavailable while it
        /// does). Handlers run outside the resolver's lock and may call back into it.
        /// </para>
        /// </summary>
        public event Action<string, Type>? ConnectionInvalidated;

        /// <summary>
        /// Supplies un-repredicted WAL entries (strictly ascending <c>CallCounter</c> above the
        /// checkpoint's <c>AppliedCallCounter</c>) during cold offline entity hydration.
        /// Set by <see cref="MetaClient"/>.
        /// </summary>
        internal Func<string, string, long, IReadOnlyList<(ushort MethodId, ReadOnlyMemory<byte> Payload, long ServerTimeTicks)>>? ColdOfflineWalProvider { get; set; }

        // Disposes the connections and announces each one. Always called with _lock released:
        // a handler is game code and commonly re-enters the resolver to re-subscribe.
        private void DisposeAndAnnounce(List<EntityConnection> connections)
        {
            foreach (var connection in connections)
            {
                connection.Dispose();
                try { ConnectionInvalidated?.Invoke(connection.EntityId, connection.StateType); }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Warning($"[MetaServiceResolver] ConnectionInvalidated handler threw: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Creates a MetaServiceResolver.
        /// </summary>
        /// <param name="networkFactory">Factory that creates networks and returns initial state. Parameters: (entityId, stateTypeName). Returns: NetworkSubscribeResult</param>
        /// <param name="serializer">Serializer for RPC calls</param>
        /// <param name="modeProvider">Execution mode provider</param>
        /// <param name="diagnostics">Optional diagnostics handler</param>
        /// <param name="unsubscriber">Ends the server-side subscription when a connection is
        /// disconnected. Parameters: (entityId, stateTypeName) — the same pair the factory was called
        /// with. Null leaves the subscription open (a resolver without a session behind it).</param>
        public MetaServiceResolver(
            Func<string, string, Task<NetworkSubscribeResult>> networkFactory,
            IMetaSerializer serializer,
            IExecutionModeProvider modeProvider,
            IDesyncDiagnostics? diagnostics = null,
            Func<string, string, Task>? unsubscriber = null)
        {
            _networkFactory = networkFactory;
            _serializer = serializer;
            _modeProvider = modeProvider;
            _diagnostics = diagnostics;
            _unsubscriber = unsubscriber;
        }

        private readonly Func<string, string, Task>? _unsubscriber;

        // Disconnect = the player is done with the entity: dispose locally, then end the server-side
        // subscription so the entity stops broadcasting to (and the session stops reclaiming) it.
        private async Task DisconnectConnectionsAsync(List<EntityConnection> connections)
        {
            DisposeAndAnnounce(connections);
            if (_unsubscriber == null) return;
            foreach (var connection in connections)
                await _unsubscriber(connection.EntityId, StateKey(connection.StateType));
        }

        /// <summary>
        /// Register a service configuration.
        /// Called by generated code or during DI setup.
        /// </summary>
        public void RegisterService<TApiClient>(MetaServiceConfig config)
        {
            // Registration is normally done before connecting, but nothing enforces it, and the
            // registries are read from the transport thread when broadcasts arrive.
            lock (_lock) RegisterServiceLocked<TApiClient>(config);
        }

        private void RegisterServiceLocked<TApiClient>(MetaServiceConfig config)
        {
            _serviceConfigs[typeof(TApiClient)] = config;
            var stateTypeName = StateKey(config.StateType);
            if (!_byStateTypeName.TryGetValue(stateTypeName, out var entry))
                _byStateTypeName[stateTypeName] = entry = new StateTypeEntry();

            // Config is last-registered-wins; the two callbacks are first-non-null-wins. Multiple
            // services on one state emit functionally equivalent callbacks, so keeping the first
            // stops a later hand-rolled config that dropped those fields from clobbering a
            // generator-emitted one registered earlier.
            entry.Config = config;
            entry.StateContainerFactory ??= config.StateContainerFactory;
            entry.PatchApplier ??= config.PatchApplier;

            if (!string.IsNullOrEmpty(config.ServiceName))
                _configsByServiceName[config.ServiceName] = config;
            // 0.24.0+ Populate the per-MethodId reverse index used by foreign-service
            // broadcast routing. Method ids are assembly-local and unique within an assembly
            // (canonical sort of [MetaMethod] declarations); collisions across services
            // inside one assembly are a generator invariant violation.
            foreach (var methodId in config.MethodIds)
                SetConfigForMethodId(methodId, config);
        }

        private static string StateKey(Type stateType) => stateType.FullName ?? stateType.Name;

        private readonly Dictionary<string, EntityScope> _stateScopeCache = new();

        /// <summary>
        /// Returns the declared <see cref="EntityScope"/> of <paramref name="stateTypeName"/>
        /// (absent <see cref="EntityScopeAttribute"/> = <see cref="EntityScope.Private"/>), or
        /// <c>null</c> if the state type is not registered with this resolver.
        /// </summary>
        internal EntityScope? GetStateScope(string stateTypeName)
        {
            if (string.IsNullOrEmpty(stateTypeName)) return null;
            lock (_lock)
            {
                if (_stateScopeCache.TryGetValue(stateTypeName, out var cached))
                    return cached;
                if (!_byStateTypeName.TryGetValue(stateTypeName, out var entry))
                    return null;
                var attrs = entry.Config.StateType.GetCustomAttributes(typeof(EntityScopeAttribute), inherit: false);
                var scope = attrs.Length > 0 ? ((EntityScopeAttribute)attrs[0]).Scope : EntityScope.Private;
                _stateScopeCache[stateTypeName] = scope;
                return scope;
            }
        }

        // Grows the flat id table on demand. Registration is startup-only and ids are dense, so
        // the copy runs a handful of times and the table ends up the size of the method count.
        private void SetConfigForMethodId(ushort methodId, MetaServiceConfig config)
        {
            if (methodId >= _configsByMethodId.Length)
            {
                var grown = new MetaServiceConfig?[methodId + 1];
                Array.Copy(_configsByMethodId, grown, _configsByMethodId.Length);
                _configsByMethodId = grown;
            }
            _configsByMethodId[methodId] = config;
        }

        public void RegisterConfigProvider<TConfig>(IClientMetaConfigProvider<TConfig> provider) where TConfig : class
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            lock (_lock)
            {
                _configProviders[typeof(TConfig)] = BuildInvoker(provider);
                CaptureClearHookLocked<TConfig>(provider);
                // A replaced provider's instances must not keep answering for it.
                List<(Type, MetaConfigVersion)>? stale = null;
                foreach (var key in _resolvedConfigByVersion.Keys)
                    if (key.Item1 == typeof(TConfig)) (stale ??= new()).Add(key);
                if (stale != null)
                    foreach (var key in stale) _resolvedConfigByVersion.Remove(key);
            }
        }

        public void TryRegisterConfigProvider<TConfig>(IClientMetaConfigProvider<TConfig> provider) where TConfig : class
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            lock (_lock)
            {
                if (_configProviders.ContainsKey(typeof(TConfig))) return;
                _configProviders[typeof(TConfig)] = BuildInvoker(provider);
                CaptureClearHookLocked<TConfig>(provider);
            }
        }

        // Record the provider's cache-wipe entry point if it opted in. Keyed by TConfig so a
        // later Register for the same type replaces the hook rather than leaving a stale one.
        private void CaptureClearHookLocked<TConfig>(IClientMetaConfigProvider<TConfig> provider) where TConfig : class
        {
            if (provider is IClearableConfigProvider clearable)
                _configCacheClearHooks[typeof(TConfig)] = clearable.ClearCache;
            else
                _configCacheClearHooks.Remove(typeof(TConfig));
        }

        /// <summary>
        /// Debug/dev command: wipe every registered config provider's cache (e.g. the on-disk
        /// <see cref="FileConfigCache{TConfig}"/>). The next entity subscribe re-downloads the
        /// config. Handy when a config was re-published under the same version during
        /// development — the version-keyed cache would otherwise serve the stale copy.
        /// Providers without a clearable cache (e.g. <see cref="StaticConfigProvider{TConfig}"/>)
        /// are skipped.
        /// </summary>
        public void ClearConfigCaches()
        {
            Action[] hooks;
            lock (_lock)
            {
                hooks = new Action[_configCacheClearHooks.Count];
                _configCacheClearHooks.Values.CopyTo(hooks, 0);
                // Drop the within-session memo too, so a re-published same-version config is
                // re-resolved on the next subscribe rather than served from this dictionary.
                _resolvedConfigByVersion.Clear();
            }
            foreach (var hook in hooks)
            {
                try { hook(); }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Warning($"[MetaServiceResolver] ClearConfigCaches hook threw: {ex.Message}");
                }
            }
        }

        // Closure built once per Register call — captures TConfig statically so the resolver's
        // hot path can call provider.GetConfigAsync without any reflection.
        private static Func<MetaConfigVersion, Task<object?>> BuildInvoker<TConfig>(IClientMetaConfigProvider<TConfig> provider) where TConfig : class
        {
            return async version => await provider.GetConfigAsync(version).ConfigureAwait(false);
        }

        private MetaServiceConfig? LookupConfigByServiceName(string serviceName)
        {
            lock (_lock) return _configsByServiceName.TryGetValue(serviceName, out var c) ? c : null;
        }

        private MetaServiceConfig? LookupConfigByMethodId(ushort methodId)
        {
            // Snapshot the field: a concurrent RegisterService swaps the array wholesale, and this
            // runs on the network thread off the inbound-broadcast path.
            var table = _configsByMethodId;
            return methodId < table.Length ? table[methodId] : null;
        }

        /// <summary>
        /// One registry row per state type — the config plus the two per-state callbacks that
        /// several services on the same state all emit.
        /// </summary>
        private sealed class StateTypeEntry
        {
            public MetaServiceConfig Config = null!;
            public Func<object, IEntityStateContainer>? StateContainerFactory;
            public Action<object, byte[], IMetaSerializer>? PatchApplier;
        }

        /// <summary>
        /// 0.20.0 client-side sibling resolution. Looks up the registered MetaServiceConfig for
        /// <paramref name="interfaceType"/> and invokes its generator-emitted
        /// <see cref="MetaServiceConfig.ClientSiblingFactory"/> with <paramref name="metaContext"/> —
        /// produces a transient impl bound to the caller's Context, no reflection. Returns null
        /// if no service is registered for the interface or if the registered config didn't
        /// emit a sibling factory (legacy services predating 0.20.0).
        /// </summary>
        public object? ResolveClientSibling(string entityId, Type interfaceType, object metaContext)
            => ((ICrossEntityResolver)this).ResolveSibling(interfaceType, metaContext);

        /// <summary>
        /// Pick the best PatchApplier for the config's state type — calling service's first,
        /// else any service registered against the same state. Lets a hand-rolled config that
        /// drops PatchApplier still benefit from a generator-emitted applier on a sibling service.
        /// </summary>
        private Action<object, byte[], IMetaSerializer>? ResolvePatchApplier(MetaServiceConfig config)
        {
            if (config.PatchApplier != null) return config.PatchApplier;
            lock (_lock) return _byStateTypeName.TryGetValue(StateKey(config.StateType), out var entry) ? entry.PatchApplier : null;
        }

        // --- Composite-key (entityId, StateType) connection store helpers -----------------
        // Callers must hold _lock for the duration of use; GetConnectionsForEntity returns a
        // snapshot copy so it's safe to enumerate even though callers hold the lock while doing so.

        private bool TryGetConnection(string entityId, Type stateType, out EntityConnection connection)
        {
            connection = null!;
            return _connections.TryGetValue(entityId, out var byType) && byType.TryGetValue(stateType, out connection!);
        }

        private void SetConnection(string entityId, Type stateType, EntityConnection connection)
        {
            if (!_connections.TryGetValue(entityId, out var byType))
            {
                byType = new Dictionary<Type, EntityConnection>();
                _connections[entityId] = byType;
            }
            byType[stateType] = connection;
        }

        private bool RemoveConnection(string entityId, Type stateType, out EntityConnection? connection)
        {
            connection = null;
            if (_connections.TryGetValue(entityId, out var byType) && byType.TryGetValue(stateType, out connection))
            {
                byType.Remove(stateType);
                if (byType.Count == 0) _connections.Remove(entityId);
                return true;
            }
            return false;
        }

        private List<EntityConnection> GetConnectionsForEntity(string entityId)
        {
            return _connections.TryGetValue(entityId, out var byType)
                ? new List<EntityConnection>(byType.Values)
                : new List<EntityConnection>();
        }

        public async Task<TApiClient> GetServiceAsync<TApiClient>(string entityId) where TApiClient : class
        {
            var config = GetConfig<TApiClient>();

            lock (_lock)
            {
                // A second, different state type sharing the same entityId is a distinct,
                // independent connection — the lookup is by exact state type.
                if (TryGetConnection(entityId, config.StateType, out var cached)
                    && cached.ApiClients.TryGetValue(typeof(TApiClient), out var existingClient))
                    return (TApiClient)existingClient;
            }

            var (connection, _) = await GetOrSubscribeConnectionAsync(entityId, config);

            // Fast path: cold offline WAL hydration or a concurrent resolve may have already
            // materialized this API client on the connection.
            lock (_lock)
            {
                if (TryGetConnection(entityId, config.StateType, out var current)
                    && ReferenceEquals(current, connection)
                    && connection.ApiClients.TryGetValue(typeof(TApiClient), out var existingAfterSubscribe))
                    return (TApiClient)existingAfterSubscribe;
            }

            // The pool may skip a type no provider is registered for when the subscribing service
            // does not declare it; a service that does declare it cannot run without it.
            if (config.ServiceConfigTypes is { Count: > 0 } declared)
                foreach (var type in declared)
                    if (connection.Configs == null || !connection.Configs.Contains(type))
                        throw NoConfigProvider(type, config.ServiceName, entityId);

            // Always built over the connection's own network, container, randoms and configs: every
            // API client on an entity must observe the same state, even after a wholesale
            // ServerReplace.
            var apiClient = (TApiClient)config.ApiClientFactory(
                connection.Network,
                _serializer,
                connection.StateContainer,
                _modeProvider,
                _diagnostics,
                this,
                connection.OptimisticRandom,
                connection.NamedRandoms,
                connection.Configs);

            lock (_lock)
            {
                // Disconnected while the client was being built — its network is already torn down.
                if (!TryGetConnection(entityId, config.StateType, out var current) || !ReferenceEquals(current, connection))
                {
                    (apiClient as IDisposable)?.Dispose();
                    throw SubscribeCancelled(entityId, config.StateType);
                }

                // Two concurrent resolves of the same client type: the first one cached wins, so
                // every caller ends up holding the one instance the cache hands out.
                if (connection.ApiClients.TryGetValue(typeof(TApiClient), out var winner))
                {
                    (apiClient as IDisposable)?.Dispose();
                    return (TApiClient)winner;
                }

                connection.ApiClients[typeof(TApiClient)] = apiClient;
                if (!string.IsNullOrEmpty(config.ServiceName))
                    connection.LocalServiceNames.Add(config.ServiceName);
                foreach (var methodId in config.MethodIds)
                    connection.LocalMethodIds.Add(methodId);
            }

            return apiClient;
        }

        /// <summary>
        /// Cached connection, or the one a subscribe already in flight produces, or a fresh
        /// subscribe. <c>Created</c> is true only for the caller whose subscribe built it.
        /// <para>
        /// Concurrent resolves of one (entityId, StateType) must share a single subscribe. Each one
        /// used to subscribe on its own; the loser disposed its network, yet the ApiClient built on
        /// that network still landed in the winner's cache — a client that threw on every call and
        /// that re-resolving handed straight back.
        /// </para>
        /// </summary>
        private async Task<(EntityConnection Connection, bool Created)> GetOrSubscribeConnectionAsync(string entityId, MetaServiceConfig config)
        {
            var key = (entityId, config.StateType);
            PendingSubscribe pending;
            bool owner = false;
            lock (_lock)
            {
                if (TryGetConnection(entityId, config.StateType, out var cached))
                    return (cached, false);

                if (!_pendingSubscribes.TryGetValue(key, out pending!))
                {
                    pending = new PendingSubscribe();
                    _pendingSubscribes[key] = pending;
                    owner = true;
                }
            }

            // Not awaited: a disconnect fails Completion at once, and the owner must not keep its
            // caller waiting for the network call the disconnect just abandoned.
            if (owner)
                _ = RunSubscribeAsync(pending, entityId, config);

            return (await pending.Completion.Task, owner);
        }

        // Never throws: the outcome lands in pending.Completion, which every joined caller awaits.
        private async Task RunSubscribeAsync(PendingSubscribe pending, string entityId, MetaServiceConfig config)
        {
            var key = (entityId, config.StateType);
            EntityConnection connection;
            try
            {
                connection = await CreateConnectionAsync(entityId, config, pending);
            }
            catch (Exception ex)
            {
                // Dropping the entry lets the next resolve retry instead of replaying the failure.
                lock (_lock) RemovePendingIfCurrent(key, pending);
                pending.Completion.TrySetException(ex);
                return;
            }

            bool landed;
            bool unsubscribe = false;
            lock (_lock)
            {
                landed = RemovePendingIfCurrent(key, pending);
                if (landed)
                {
                    SetConnection(entityId, config.StateType, connection);
                }
                else
                {
                    // A disconnect dropped this subscribe mid-flight and already failed its waiters.
                    // Skip the unsubscribe if the entity was resolved again meanwhile — it would end
                    // the server-side subscription the new resolve depends on.
                    unsubscribe = pending.UnsubscribeOnCancel
                        && !_pendingSubscribes.ContainsKey(key)
                        && !TryGetConnection(entityId, config.StateType, out _);
                }
            }

            if (landed)
            {
                pending.Completion.TrySetResult(connection);
                return;
            }

            // Never cached, so nobody else holds it.
            connection.Dispose();
            if (unsubscribe && _unsubscriber != null)
            {
                try { await _unsubscriber(entityId, StateKey(config.StateType)); }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Warning($"[MetaServiceResolver] Unsubscribe of cancelled subscribe to '{entityId}' failed: {ex.Message}");
                }
            }
        }

        // Caller holds _lock.
        private bool RemovePendingIfCurrent((string, Type) key, PendingSubscribe pending)
        {
            if (!_pendingSubscribes.TryGetValue(key, out var current) || !ReferenceEquals(current, pending))
                return false;
            _pendingSubscribes.Remove(key);
            return true;
        }

        // Caller holds _lock. Fails the waiters now; the subscribe's owner tears the connection down
        // once its network call returns.
        private void CancelPending((string EntityId, Type StateType) key, PendingSubscribe pending, bool unsubscribe)
        {
            pending.UnsubscribeOnCancel = unsubscribe;
            pending.Completion.TrySetException(SubscribeCancelled(key.EntityId, key.StateType));
        }

        private static OperationCanceledException SubscribeCancelled(string entityId, Type stateType) =>
            new OperationCanceledException(
                $"Entity '{entityId}' ({stateType.Name}) was disconnected while it was being subscribed.");

        private async Task<EntityConnection> CreateConnectionAsync(string entityId, MetaServiceConfig config, PendingSubscribe? pending = null)
        {
            var subResult = await _networkFactory(entityId, StateKey(config.StateType));
            if (subResult.IsOfflineCheckpoint && pending != null)
                pending.IsOfflineCheckpoint = true;

            object initialState;
            if (subResult.StateBytes != null && subResult.StateBytes.Length > 0)
            {
                initialState = _serializer.Unpack(config.StateType, subResult.StateBytes)
                    ?? throw new InvalidOperationException($"Failed to deserialize state of type '{config.StateType.Name}'");
            }
            else
            {
                initialState = Activator.CreateInstance(config.StateType)
                    ?? throw new InvalidOperationException($"Failed to create state of type '{config.StateType.Name}'");
            }

            var stateContainer = CreateContainer(config, initialState);

            // Deserialize optimistic random, or create from entityId seed
            MetaRandom? optimisticRandom = subResult.OptimisticRandomBytes is { Length: > 0 } orBytes
                ? _serializer.Unpack<MetaRandom>(orBytes)
                : MetaRandom.FromString(entityId + ":optimistic");

            // Null when state has no [NamedRandom] declarations
            MetaRandom[]? namedRandoms = subResult.NamedRandomsBytes is { Length: > 0 } nrBytes
                ? _serializer.Unpack<MetaRandom[]>(nrBytes)
                : null;

            var configTypes = StateConfigTypes(config.StateType);
            EntityConfigSet? configs = configTypes.Count == 0
                ? null
                : new EntityConfigSet(
                    await ResolveEntityConfigsAsync(configTypes, subResult.ConfigVersions, entityId, config),
                    (type, version) => ResolveConfigByTypeAsync(type, version));

            var connection = new EntityConnection
            {
                EntityId = entityId,
                Network = subResult.Network,
                StateType = config.StateType,
                StateContainer = stateContainer,
                OptimisticRandom = optimisticRandom,
                NamedRandoms = namedRandoms,
                Configs = configs,
            };

            // Entity-level broadcast handler: applies state-data (StateBytes / PatchBytes) to the
            // shared container regardless of which service the broadcast came from. This is what
            // lets a client that subscribed to only one of several services on the entity still
            // receive every state update.
            connection.SubscribeBroadcasts(_serializer, ResolvePatchApplier(config), LookupConfigByMethodId, this, InstallStateResync, SharesEntityId);

            if (subResult.IsOfflineCheckpoint)
            {
                var walCalls = subResult.ColdOfflineWalCalls
                    ?? ColdOfflineWalProvider?.Invoke(entityId, StateKey(config.StateType), subResult.OfflineCheckpointAppliedCallCounter);
                if (walCalls is { Count: > 0 })
                {
                    ReplayColdOfflineWal(connection, walCalls);
                }
            }

            return connection;
        }

        // Materializes every registered API client for connection.StateType so a multi-service
        // entity can Repredict all of its persisted WAL calls in strict CallCounter order before
        // the connection is exposed to game code.
        private void ReplayColdOfflineWal(
            EntityConnection connection,
            IReadOnlyList<(ushort MethodId, ReadOnlyMemory<byte> Payload, long ServerTimeTicks)> walCalls)
        {
            List<(Type ApiClientType, MetaServiceConfig Config)> stateServices;
            lock (_lock)
            {
                stateServices = new List<(Type, MetaServiceConfig)>();
                foreach (var kv in _serviceConfigs)
                {
                    if (kv.Value.StateType == connection.StateType)
                        stateServices.Add((kv.Key, kv.Value));
                }
            }

            var repredictors = new List<Core.Network.IRepredictingApiClient>(stateServices.Count);
            foreach (var (apiClientType, serviceConfig) in stateServices)
            {
                if (serviceConfig.ServiceConfigTypes is { Count: > 0 } declared)
                {
                    bool missingConfig = false;
                    foreach (var t in declared)
                    {
                        if (connection.Configs == null || !connection.Configs.Contains(t))
                        {
                            missingConfig = true;
                            break;
                        }
                    }
                    if (missingConfig) continue;
                }

                var apiClient = serviceConfig.ApiClientFactory(
                    connection.Network,
                    _serializer,
                    connection.StateContainer,
                    _modeProvider,
                    _diagnostics,
                    this,
                    connection.OptimisticRandom,
                    connection.NamedRandoms,
                    connection.Configs);

                connection.ApiClients[apiClientType] = apiClient;
                if (!string.IsNullOrEmpty(serviceConfig.ServiceName))
                    connection.LocalServiceNames.Add(serviceConfig.ServiceName);
                foreach (var methodId in serviceConfig.MethodIds)
                    connection.LocalMethodIds.Add(methodId);
                if (apiClient is Core.Network.IRepredictingApiClient repredicting)
                    repredictors.Add(repredicting);
            }

            Core.Logging.MetaLog.Info(
                $"[MetaServiceResolver] Replaying {walCalls.Count} persisted WAL call(s) on offline checkpoint of {connection.EntityId} ({connection.StateType.Name})");
            foreach (var (methodId, payload, serverTimeTicks) in walCalls)
            {
                bool handled = false;
                foreach (var client in repredictors)
                {
                    try
                    {
                        if (client.Repredict(methodId, payload, serverTimeTicks))
                        {
                            handled = true;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Core.Logging.MetaLog.Error(
                            $"[MetaServiceResolver] Cold offline WAL replay of methodId={methodId} on {connection.EntityId} threw: {ex.Message}", ex);
                        handled = true;
                        break;
                    }
                }
                if (!handled)
                {
                    Core.Logging.MetaLog.Warning(
                        $"[MetaServiceResolver] No API client of {connection.EntityId} ({connection.StateType.Name}) handled cold offline WAL methodId={methodId}");
                }
            }
        }

        /// <summary>
        /// Captures local state checkpoints for all currently subscribed entities eligible under
        /// <paramref name="eligibilityCheck"/>. Used by <see cref="MetaClient.SaveOfflineCheckpointsAsync"/>.
        /// </summary>
        internal List<OfflineEntityCheckpoint> CaptureLocalCheckpoints(
            Func<string, string, (bool Eligible, long AppliedCallCounter, long EntitySeq, long OfflineWindowTicks)> eligibilityCheck,
            ulong clientSignatureHash,
            string? clientAppVersion,
            long serverTimeTicks)
        {
            List<EntityConnection> snapshot;
            lock (_lock)
            {
                snapshot = new List<EntityConnection>(_connections.Count);
                foreach (var byType in _connections.Values)
                {
                    foreach (var connection in byType.Values)
                        snapshot.Add(connection);
                }
            }

            var result = new List<OfflineEntityCheckpoint>(snapshot.Count);
            var utcNowTicks = DateTime.UtcNow.Ticks;
            foreach (var connection in snapshot)
            {
                var stateTypeName = StateKey(connection.StateType);
                var info = eligibilityCheck(connection.EntityId, stateTypeName);
                if (!info.Eligible) continue;

                try
                {
                    var stateObj = connection.StateContainer.State;
                    var stateBytes = _serializer.Pack(connection.StateType, stateObj).ToArray();
                    byte[]? optimisticRandomBytes = connection.OptimisticRandom != null
                        ? _serializer.Pack(connection.OptimisticRandom).ToArray()
                        : null;
                    byte[]? namedRandomsBytes = connection.NamedRandoms != null
                        ? _serializer.Pack(connection.NamedRandoms).ToArray()
                        : null;

                    List<ConfigVersionEntry>? configVersions = null;
                    if (connection.Configs is { Entries.Count: > 0 } cfg)
                    {
                        var entries = cfg.Entries;
                        configVersions = new List<ConfigVersionEntry>(entries.Count);
                        for (int i = 0; i < entries.Count; i++)
                            configVersions.Add(ConfigVersionEntry.For(entries[i].Type, entries[i].Version));
                    }

                    result.Add(new OfflineEntityCheckpoint
                    {
                        EntityId = connection.EntityId,
                        StateTypeName = stateTypeName,
                        EntitySequenceNumber = info.EntitySeq,
                        StateBytes = stateBytes,
                        OptimisticRandomBytes = optimisticRandomBytes,
                        NamedRandomsBytes = namedRandomsBytes,
                        ConfigVersions = configVersions,
                        OfflineTimeWindowTicks = info.OfflineWindowTicks,
                        AppliedCallCounter = info.AppliedCallCounter,
                        ClientSignatureHash = clientSignatureHash,
                        ClientAppVersion = clientAppVersion,
                        CapturedAtUtcTicks = utcNowTicks,
                        LastServerTimeTicks = serverTimeTicks,
                        SavedUtcTicks = utcNowTicks,
                    });
                }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Error(
                        $"[MetaServiceResolver] Failed to capture offline checkpoint for '{connection.EntityId}' ({stateTypeName}): {ex.Message}", ex);
                }
            }

            return result;
        }

        // Whether another state type is connected under the same entityId.
        private bool SharesEntityId(EntityConnection connection)
        {
            lock (_lock)
                return _connections.TryGetValue(connection.EntityId, out var byType) && byType.Count > 1;
        }

        public Task DisconnectAsync(string entityId)
        {
            // Disconnects every state-type connection sharing this entityId (was: the single
            // flat entry). Back-compat: identical behavior to before when only one exists.
            List<EntityConnection>? connections = null;
            lock (_lock)
            {
                if (_connections.TryGetValue(entityId, out var byType))
                {
                    connections = new List<EntityConnection>(byType.Values);
                    _connections.Remove(entityId);
                }

                if (_pendingSubscribes.Count > 0)
                {
                    foreach (var pending in new List<KeyValuePair<(string EntityId, Type StateType), PendingSubscribe>>(_pendingSubscribes))
                    {
                        if (pending.Key.EntityId != entityId) continue;
                        _pendingSubscribes.Remove(pending.Key);
                        CancelPending(pending.Key, pending.Value, unsubscribe: true);
                    }
                }
            }

            return connections != null ? DisconnectConnectionsAsync(connections) : Task.CompletedTask;
        }

        /// <summary>
        /// Disconnects only the connection for <typeparamref name="TState"/> under
        /// <paramref name="entityId"/>, leaving any other state-type connections sharing the
        /// same entityId (e.g. Inventory/Profile/Wallet all keyed by playerId) intact.
        /// </summary>
        public Task DisconnectAsync<TState>(string entityId) where TState : class, ISharedState
        {
            EntityConnection? connection;
            lock (_lock)
            {
                RemoveConnection(entityId, typeof(TState), out connection);

                var key = (entityId, typeof(TState));
                if (_pendingSubscribes.TryGetValue(key, out var pending))
                {
                    _pendingSubscribes.Remove(key);
                    CancelPending(key, pending, unsubscribe: true);
                }
            }

            return connection != null
                ? DisconnectConnectionsAsync(new List<EntityConnection> { connection })
                : Task.CompletedTask;
        }

        public TState GetState<TState>(string entityId) where TState : class, ISharedState
        {
            lock (_lock)
            {
                if (TryGetConnection(entityId, typeof(TState), out var connection))
                {
                    return (TState)connection.StateContainer.State;
                }
            }

            throw new InvalidOperationException($"Not connected to entity '{entityId}' with state type '{typeof(TState).Name}'");
        }

        /// <summary>
        /// Non-throwing counterpart of <see cref="GetState{TState}"/>: false when the entity isn't
        /// subscribed, instead of an exception.
        /// <para>
        /// Anything polling state on a loop needs this. The connection can disappear between two
        /// reads — a disconnect, or the session restart after a supersede — and a per-tick caller
        /// forced to guard with a separate liveness check either duplicates the lookup or races it.
        /// An empty id reads as a miss too, so a poller running before login is safe.
        /// </para>
        /// </summary>
        public bool TryGetState<TState>(string entityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TState? state)
            where TState : class, ISharedState
        {
            if (!string.IsNullOrEmpty(entityId))
            {
                lock (_lock)
                {
                    if (TryGetConnection(entityId, typeof(TState), out var connection))
                    {
                        state = (TState)connection.StateContainer.State;
                        return true;
                    }
                }
            }

            state = null;
            return false;
        }

        /// <summary>
        /// Synchronous, allocation-free accessor for an already-resolved API client. Returns true
        /// and the cached <typeparamref name="TApiClient"/> when the entity is subscribed AND that
        /// client type has been created (by a prior <see cref="GetServiceAsync{TApiClient}"/> call);
        /// otherwise returns false. Unlike <see cref="GetServiceAsync{TApiClient}"/> this never
        /// subscribes, never creates the client, and never allocates a Task — the hot path is a lock
        /// plus two dictionary lookups. Use it on frame-critical paths where the entity is known to
        /// be subscribed; fall back to <see cref="GetServiceAsync{TApiClient}"/> for the first call.
        /// </summary>
        public bool TryGetService<TApiClient>(string entityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TApiClient? api) where TApiClient : class
        {
            // Unregistered TApiClient is a caller bug elsewhere, not a "not subscribed yet"
            // condition — but TryGetService's contract is "never throws", so degrade to false
            // rather than escalate via GetConfig<TApiClient>()'s throw.
            lock (_lock)
            {
                if (_serviceConfigs.TryGetValue(typeof(TApiClient), out var config)
                    && TryGetConnection(entityId, config.StateType, out var connection)
                    && connection.ApiClients.TryGetValue(typeof(TApiClient), out var existing))
                {
                    api = (TApiClient)existing;
                    return true;
                }
            }

            api = null;
            return false;
        }

        /// <summary>
        /// Returns the shared state container for an entity, exposing the joint
        /// <see cref="EntityStateContainer{TState}.MutationCount"/> /
        /// <see cref="EntityStateContainer{TState}.OnMutated"/> surface even when no
        /// API client for the entity has been requested yet (or when only one of
        /// several services on the entity has been resolved).
        /// </summary>
        public EntityStateContainer<TState> GetStateContainer<TState>(string entityId) where TState : class, ISharedState
        {
            lock (_lock)
            {
                if (TryGetConnection(entityId, typeof(TState), out var connection))
                {
                    if (connection.StateContainer is EntityStateContainer<TState> typed)
                        return typed;
                    throw new InvalidOperationException(
                        $"Entity '{entityId}' state container is of type '{connection.StateType.Name}', not '{typeof(TState).Name}'.");
                }
            }
            throw new InvalidOperationException($"Not connected to entity '{entityId}' with state type '{typeof(TState).Name}'");
        }

        /// <summary>
        /// Look up a config by type across every connection sharing <paramref name="entityId"/>
        /// (e.g. Inventory/Profile/Wallet all keyed by the same playerId). Returns null when no
        /// connection under this entityId exposes <typeparamref name="TConfig"/>. Throws if two
        /// or more do — use <see cref="GetEntityConfig{TState, TConfig}"/> to disambiguate that
        /// rare case.
        /// </summary>
        public TConfig? GetEntityConfig<TConfig>(string entityId) where TConfig : class
        {
            lock (_lock)
            {
                TConfig? match = null;
                int matchCount = 0;
                foreach (var connection in GetConnectionsForEntity(entityId))
                {
                    var found = FindConfig<TConfig>(connection);
                    if (found != null)
                    {
                        match = found;
                        matchCount++;
                    }
                }

                if (matchCount > 1)
                {
                    throw new InvalidOperationException(
                        $"Ambiguous GetEntityConfig<{typeof(TConfig).Name}>('{entityId}') — {matchCount} connections " +
                        $"under this entityId expose {typeof(TConfig).Name}. Use " +
                        $"GetEntityConfig<TState, {typeof(TConfig).Name}>('{entityId}') to disambiguate.");
                }

                return match;
            }
        }

        /// <summary>
        /// Disambiguating overload of <see cref="GetEntityConfig{TConfig}"/> for the rare case
        /// where two different state types sharing an entityId both expose the same config type.
        /// </summary>
        public TConfig? GetEntityConfig<TState, TConfig>(string entityId)
            where TState : class, ISharedState
            where TConfig : class
        {
            lock (_lock)
            {
                if (TryGetConnection(entityId, typeof(TState), out var connection))
                    return FindConfig<TConfig>(connection);
            }
            return null;
        }

        private static TConfig? FindConfig<TConfig>(EntityConnection connection) where TConfig : class
            => connection.Configs?.Get<TConfig>();

        /// <summary>
        /// Materialize <typeparamref name="TConfig"/> at <paramref name="version"/> with no entity
        /// involved — used by <c>[StatelessMetaService]</c> client resolution. Shares the same
        /// registered provider + per-(type, version) memoization as entity subscribe.
        /// </summary>
        public async Task<TConfig?> ResolveConfigAsync<TConfig>(MetaConfigVersion version) where TConfig : class
        {
            Func<MetaConfigVersion, Task<object?>>? invoker;
            lock (_lock) _configProviders.TryGetValue(typeof(TConfig), out invoker);
            if (invoker == null)
            {
                throw new InvalidOperationException(
                    $"[SharedMeta] No IClientMetaConfigProvider<{typeof(TConfig).Name}> registered. " +
                    $"Register before resolving a StatelessMetaService bound to this config:\n\n" +
                    $"    resolver.RegisterConfigProvider<{typeof(TConfig).Name}>(\n" +
                    $"        new StaticConfigProvider<{typeof(TConfig).Name}>(yourLoadedConfig));");
            }

            var key = (typeof(TConfig), version);
            Task<object?> task;
            lock (_lock)
            {
                if (!_resolvedConfigByVersion.TryGetValue(key, out task!))
                {
                    task = invoker(version);
                    _resolvedConfigByVersion[key] = task;
                }
            }

            var result = await AwaitConfigEvictingOnFailure(key, task).ConfigureAwait(false);
            return result as TConfig;
        }

        /// <summary>
        /// 0.20.3: snapshot every currently subscribed entity for debug inspection. Use to
        /// answer "which entities is this client tracking, which config branch got pinned,
        /// which services are wired locally?" — the kind of question that comes up when a
        /// desync or NRE deep in user code needs context. Snapshot is taken at call time
        /// and is not kept live; do not branch production logic on the returned records
        /// (use <see cref="GetState{TState}"/> + state container <c>OnMutated</c> for that).
        /// </summary>
        public IReadOnlyList<SubscribedEntityInfo> GetSubscribedEntities()
        {
            lock (_lock)
            {
                var result = new List<SubscribedEntityInfo>(_connections.Count);
                foreach (var (entityId, byType) in _connections)
                {
                    foreach (var connection in byType.Values)
                    {
                        result.Add(new SubscribedEntityInfo
                        {
                            EntityId = entityId,
                            StateType = connection.StateType,
                            Configs = connection.Configs?.Entries ?? Array.Empty<ResolvedConfig>(),
                            ServiceNames = new List<string>(connection.LocalServiceNames),
                            State = connection.StateContainer.State,
                        });
                    }
                }
                return result;
            }
        }

        /// <summary>
        /// 0.20.3: convenience one-liner for logs / status panels. Produces a multi-line
        /// summary of <see cref="GetSubscribedEntities"/>:
        /// <code>
        /// alice (ProfileState, ExpeditionConfig@2.0, [IProfileService])
        /// expedition-alice-1 (ExpeditionState, ExpeditionConfig@2.0, [IExpeditionService])
        /// </code>
        /// Format is debug-only and may change; do not parse.
        /// </summary>
        public string DescribeSubscriptions()
        {
            var snapshot = GetSubscribedEntities();
            if (snapshot.Count == 0) return "(no subscribed entities)";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < snapshot.Count; i++)
            {
                var e = snapshot[i];
                var configPart = e.Configs.Count > 0
                    ? string.Join(", ", e.Configs)
                    : "no config";
                var services = e.ServiceNames.Count == 0
                    ? "(no local API clients)"
                    : "[" + string.Join(", ", e.ServiceNames) + "]";
                sb.Append(e.EntityId).Append(" (").Append(e.StateType.Name)
                  .Append(", ").Append(configPart).Append(", ").Append(services).Append(')');
                if (i < snapshot.Count - 1) sb.AppendLine();
            }
            return sb.ToString();
        }

        void ICrossEntityResolver.PrepareTargetContext(string entityId, string stateTypeName, MetaContext context)
        {
            lock (_lock)
            {
                if (!_byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    || !TryGetConnection(entityId, entry.Config.StateType, out var connection))
                    return;
                context.Configs = connection.Configs?.Current;
                context.Random = connection.OptimisticRandom;
                context.NamedRandoms = connection.NamedRandoms;
            }
            context.SiblingServiceResolver = type => ((ICrossEntityResolver)this).ResolveSibling(type, context);
        }

        void ICrossEntityResolver.NotifyEntitiesMutated(IReadOnlyList<CrossEntityLocalResult> calls)
        {
            if (calls.Count == 0) return;
            var containers = new List<IEntityStateContainer>(calls.Count);
            lock (_lock)
            {
                foreach (var call in calls)
                {
                    if (!_byStateTypeName.TryGetValue(call.StateTypeName, out var entry)
                        || !TryGetConnection(call.EntityId, entry.Config.StateType, out var connection))
                        continue;
                    if (!containers.Contains(connection.StateContainer))
                        containers.Add(connection.StateContainer);
                }
            }
            // Outside the lock: OnMutated reaches game code.
            foreach (var container in containers)
                container.NotifyMutated();
        }

        private MetaServiceConfig GetConfig<TApiClient>()
        {
            MetaServiceConfig? config;
            lock (_lock) _serviceConfigs.TryGetValue(typeof(TApiClient), out config);
            if (config == null)
            {
                throw new InvalidOperationException(
                    $"Service '{typeof(TApiClient).Name}' not registered. " +
                    $"Call RegisterService<{typeof(TApiClient).Name}>() first.");
            }
            return config;
        }

        private IEntityStateContainer CreateContainer(MetaServiceConfig config, object initialState)
        {
            // Prefer the calling service's factory; fall back to any other service registered
            // for the same state type. All such factories are functionally equivalent (they all
            // wrap the state in the same EntityStateContainer<TState>), so picking any non-null
            // one works. No reflection fallback — strictly typed lambdas, AOT-safe.
            var factory = config.StateContainerFactory;
            if (factory == null)
                lock (_lock)
                    if (_byStateTypeName.TryGetValue(StateKey(config.StateType), out var entry))
                        factory = entry.StateContainerFactory;
            return factory!(initialState);
        }

        #region ICrossEntityResolver

        bool ICrossEntityResolver.IsSubscribed(string entityId, string stateTypeName)
        {
            lock (_lock)
            {
                return _byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    && TryGetConnection(entityId, entry.Config.StateType, out _);
            }
        }

        async Task ICrossEntityResolver.EnsureSubscribedAsync(string entityId, string stateTypeName)
        {
            StateTypeEntry? stateEntry;
            lock (_lock) _byStateTypeName.TryGetValue(stateTypeName, out stateEntry);
            if (stateEntry == null)
                throw new InvalidOperationException($"No service config registered for state type '{stateTypeName}'");
            // No API client is built here, so the service's methods stay unowned: their broadcasts
            // replay through the entity handler until GetServiceAsync registers a client for them.
            await GetOrSubscribeConnectionAsync(entityId, stateEntry.Config);
        }

        object ICrossEntityResolver.GetEntityState(string entityId, string stateTypeName)
        {
            lock (_lock)
            {
                if (_byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    && TryGetConnection(entityId, entry.Config.StateType, out var connection))
                    return connection.StateContainer.State;
            }
            throw new InvalidOperationException($"Not connected to entity '{entityId}' with state type '{stateTypeName}'. Call EnsureSubscribedAsync first.");
        }

        void ICrossEntityResolver.UpdateCachedState(string entityId, string stateTypeName, object newState)
        {
            EntityConnection? connection;
            lock (_lock)
            {
                if (!_byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    || !TryGetConnection(entityId, entry.Config.StateType, out connection))
                    return;
            }
            // Outside the lock: the replace fires OnMutated into game code.
            connection.StateContainer.ReplaceObject(newState);
        }

        IMetaSerializer ICrossEntityResolver.Serializer => _serializer;

        object? ICrossEntityResolver.ResolveSibling(System.Type interfaceType, object metaContext)
        {
            // Look up by interface name — _configsByServiceName is the only registry keyed by
            // interface (the others are by ApiClient type or state type).
            MetaServiceConfig? config;
            lock (_lock) _configsByServiceName.TryGetValue(interfaceType.Name, out config);
            return config?.ClientSiblingFactory?.Invoke(metaContext);
        }

        #endregion

        /// <summary>
        /// 0.24.0+ Apply per-entity subscription verdicts produced by the server on Resume.
        /// <list type="bullet">
        /// <item><see cref="Core.Transport.SubscriptionStatus.Continued"/> — no state shipped,
        /// nothing to do; the local view is already current.</item>
        /// <item><see cref="Core.Transport.SubscriptionStatus.Refreshed"/> — full snapshot
        /// attached; replace the container's state, update optimistic / named randoms, and
        /// fire StateRefresher hooks on every registered API client.</item>
        /// <item><see cref="Core.Transport.SubscriptionStatus.Failed"/> — not applied here;
        /// reaches this method only if SessionManagerGrain didn't abort the Resume (it should
        /// have, but defensive). Logged and skipped; game-level recovery handles it.</item>
        /// </list>
        /// </summary>
        /// <remarks>
        /// Installs the snapshots without waiting for configs a Refreshed verdict moved to; the
        /// session's Resume path uses <see cref="ApplySubscriptionVerdictsAsync"/>, which does wait.
        /// </remarks>
        public void ApplySubscriptionVerdicts(List<Core.Transport.SubscriptionResult> verdicts)
        {
            var (refreshed, _) = CollectVerdicts(verdicts);
            InstallRefreshed(refreshed);
        }

        /// <summary>
        /// <see cref="ApplySubscriptionVerdicts"/>, but a Refreshed verdict's configs are materialized
        /// before its snapshot is installed — so the snapshot, the missed packets replayed on top of it
        /// and the game code its events reach all see the configs the server ran under.
        /// </summary>
        public async Task ApplySubscriptionVerdictsAsync(List<Core.Transport.SubscriptionResult> verdicts)
        {
            // If a background reconnect finishes while an entity is mid-hydration from a local
            // offline checkpoint (awaiting cached config loading), let that local hydration land
            // in _connections first so the server's Refreshed snapshot and subsequent Repredict
            // apply on top of it rather than racing and leaving stale offline state installed.
            List<Task>? inFlightOfflineHydrations = null;
            lock (_lock)
            {
                if (_pendingSubscribes.Count > 0)
                {
                    foreach (var v in verdicts)
                    {
                        if (v.Status == Core.Transport.SubscriptionStatus.Failed
                            || string.IsNullOrEmpty(v.StateTypeName)
                            || !_byStateTypeName.TryGetValue(v.StateTypeName, out var stateEntry))
                            continue;
                        if (_pendingSubscribes.TryGetValue((v.EntityId, stateEntry.Config.StateType), out var pendingSub)
                            && pendingSub.IsOfflineCheckpoint)
                        {
                            (inFlightOfflineHydrations ??= new List<Task>()).Add(pendingSub.Completion.Task);
                        }
                    }
                }
            }
            if (inFlightOfflineHydrations != null)
            {
                try { await Task.WhenAll(inFlightOfflineHydrations); }
                catch { /* hydration fault is observed by its own GetServiceAsync caller */ }
            }

            var (refreshed, configRefreshes) = CollectVerdicts(verdicts);
            // No ConfigureAwait(false): the install raises game events, which belong on the
            // caller's context.
            if (configRefreshes.Count > 0) await Task.WhenAll(configRefreshes);
            InstallRefreshed(refreshed);
        }

        /// <summary>
        /// Starts downloading the configs <paramref name="op"/> executed under (its own and its
        /// triggers') that the entity's connection has not materialized. Null when none are
        /// missing; otherwise a task that never faults. The session dispatcher holds delivery from
        /// this op on until it completes, so the op's replay runs under the server's configs.
        /// </summary>
        /// <param name="stateTypeName">The op's state type, or null when unknown — then every
        /// connection under the entity id is considered.</param>
        public Task? PrefetchExecutedConfigs(Core.Transport.SessionOp op, string? stateTypeName)
        {
            if (op.OpBytes.Length == 0 || string.IsNullOrEmpty(op.EntityId)) return null;

            List<EntityConfigSet>? sets = null;
            lock (_lock)
            {
                if (!_connections.TryGetValue(op.EntityId, out var byType)) return null;
                Type? stateType = stateTypeName != null && _byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    ? entry.Config?.StateType
                    : null;
                foreach (var pair in byType)
                {
                    if (pair.Value.Configs == null) continue;
                    if (stateType != null && pair.Key != stateType) continue;
                    (sets ??= new List<EntityConfigSet>()).Add(pair.Value.Configs);
                }
            }
            // Entities without configs pay nothing, not even the unpack.
            if (sets == null) return null;

            Core.Packets.MetaOperation meta;
            try
            {
                meta = _serializer.Unpack<Core.Packets.MetaOperation>(op.OpBytes);
            }
            catch (Exception ex)
            {
                Core.Logging.MetaLog.Error($"[MetaServiceResolver] Op for entity '{op.EntityId}' could not be read for config prefetch: {ex.Message}", ex);
                return null;
            }

            List<Task>? pending = null;
            foreach (var configs in sets)
            {
                Add(configs.Prefetch(meta.ExecutedConfigVersions));
                if (meta.Triggers == null) continue;
                foreach (var trigger in meta.Triggers) Add(configs.Prefetch(trigger.ExecutedConfigVersions));
            }
            if (pending == null) return null;
            return pending.Count == 1 ? pending[0] : Task.WhenAll(pending);

            void Add(Task? task)
            {
                if (task is { IsCompleted: false }) (pending ??= new List<Task>()).Add(task);
            }
        }

        private (List<(EntityConnection Connection, Core.Transport.SubscriptionResult Verdict)> Refreshed, List<Task> ConfigRefreshes)
            CollectVerdicts(List<Core.Transport.SubscriptionResult> verdicts)
        {
            var refreshed = new List<(EntityConnection Connection, Core.Transport.SubscriptionResult Verdict)>();
            var configRefreshes = new List<Task>();
            lock (_lock)
            {
                foreach (var v in verdicts)
                {
                    if (v.Status == Core.Transport.SubscriptionStatus.Failed)
                        continue; // defensive — Resume should have aborted upstream

                    // StateTypeName disambiguates verdicts when two state types share an
                    // entityId (e.g. Inventory/Profile/Wallet keyed by playerId) — without it a
                    // verdict couldn't be correlated back to the right connection on Resume.
                    if (string.IsNullOrEmpty(v.StateTypeName)
                        || !_byStateTypeName.TryGetValue(v.StateTypeName, out var stateEntry)
                        || !TryGetConnection(v.EntityId, stateEntry.Config.StateType, out var connection))
                        continue;

                    // The per-entity overlay is recomputed on every reclaim: a config boundary
                    // crossed while the client was away force-patches or rejects services now.
                    connection.Network.EntityCapabilities = v.AugmentedCapabilities;

                    if (v.Status == Core.Transport.SubscriptionStatus.Continued)
                        continue; // server confirmed our state view; nothing else to apply

                    if (v.StateBytes is not { Length: > 0 })
                        continue; // Refreshed without bytes — malformed, skip

                    refreshed.Add((connection, v));
                    var refresh = RefreshConfigs(connection, v.ConfigVersions);
                    if (refresh != null) configRefreshes.Add(refresh);
                }
            }
            return (refreshed, configRefreshes);
        }

        // Caller does not hold _lock: installing raises OnStateMutated / OnStateRefreshed in game code.
        private void InstallRefreshed(List<(EntityConnection Connection, Core.Transport.SubscriptionResult Verdict)> refreshed)
        {
            foreach (var (connection, v) in refreshed)
            {
                // Diagnostic: Refreshed verdict ships fresh server-side state that overwrites
                // ANY local optimistic mutations. Logs the moment of state replacement so a
                // visible "state rollback on reconnect" can be traced to the exact verdict.
                Core.Logging.MetaLog.Info(
                    $"[MetaServiceResolver] State REPLACED for entity {v.EntityId} via Refreshed verdict — seq={v.EntitySequenceNumber}, stateBytes={v.StateBytes!.Length}");
                InstallSnapshot(connection, v.StateBytes!, v.OptimisticRandomBytes, v.NamedRandomsBytes);
            }
        }

        // Caller holds _lock. A refreshed subscription can come back at other config versions (a
        // rollout while the client was away); the new instances replace the pool once they are
        // materialized. Null when the configs already match. The task never faults.
        private Task? RefreshConfigs(EntityConnection connection, IReadOnlyList<ConfigVersionEntry>? versions)
        {
            var configs = connection.Configs;
            if (configs == null || versions == null || configs.Matches(versions)) return null;

            var types = new List<Type>(configs.Entries.Count);
            foreach (var e in configs.Entries) types.Add(e.Type);
            return RefreshConfigsAsync(connection.EntityId, configs, types, versions);
        }

        private async Task RefreshConfigsAsync(string entityId, EntityConfigSet configs, List<Type> types, IReadOnlyList<ConfigVersionEntry> versions)
        {
            try
            {
                var entries = new ResolvedConfig[types.Count];
                for (int i = 0; i < types.Count; i++)
                {
                    var version = ConfigTypeKey.Find(versions, types[i]) ?? default;
                    var instance = await ResolveConfigByTypeAsync(types[i], version).ConfigureAwait(false)
                        ?? throw new InvalidOperationException(
                            $"[SharedMeta] IClientMetaConfigProvider<{types[i].Name}> returned null for entity '{entityId}'.");
                    entries[i] = new ResolvedConfig(types[i], version, instance);
                }
                configs.Replace(entries);
                Core.Logging.MetaLog.Info(
                    $"[MetaServiceResolver] Entity '{entityId}' configs refreshed: {string.Join(", ", (IEnumerable<ResolvedConfig>)entries)}");
            }
            catch (Exception ex)
            {
                Core.Logging.MetaLog.Error(
                    $"[MetaServiceResolver] Entity '{entityId}' config refresh failed; keeping the previous configs: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Re-runs a pending Optimistic call on the entity's current state through the API client
        /// that owns the method. False when no client of the entity knows it (the client that made
        /// the call was released).
        /// </summary>
        public bool Repredict(string entityId, string stateTypeName, ushort methodId, ReadOnlyMemory<byte> argsBytes, long serverTimeTicks)
        {
            EntityConnection? connection;
            List<Core.Network.IRepredictingApiClient> clients;
            lock (_lock)
            {
                if (!_byStateTypeName.TryGetValue(stateTypeName, out var entry)
                    || !TryGetConnection(entityId, entry.Config.StateType, out connection))
                    return false;
                clients = new List<Core.Network.IRepredictingApiClient>(connection.ApiClients.Count);
                foreach (var apiClient in connection.ApiClients.Values)
                    if (apiClient is Core.Network.IRepredictingApiClient repredicting)
                        clients.Add(repredicting);
            }
            // Outside the lock: the body raises state events into game code.
            foreach (var client in clients)
                if (client.Repredict(methodId, argsBytes, serverTimeTicks))
                    return true;

            // On-demand materialization for multi-service states: a persisted WAL entry may belong
            // to a sibling service whose API client has not yet been requested in this process
            // (e.g. cold boot hydrated from a local checkpoint, then reconnect Refreshed snapshot).
            Type? apiClientType = null;
            MetaServiceConfig? owningConfig = null;
            lock (_lock)
            {
                if (!TryGetConnection(entityId, connection.StateType, out var current) || !ReferenceEquals(current, connection))
                    return false;
                owningConfig = LookupConfigByMethodId(methodId);
                if (owningConfig == null || owningConfig.StateType != connection.StateType)
                    return false;
                if (owningConfig.ServiceConfigTypes is { Count: > 0 } declared)
                {
                    foreach (var t in declared)
                        if (connection.Configs == null || !connection.Configs.Contains(t))
                            return false;
                }
                foreach (var kv in _serviceConfigs)
                {
                    if (ReferenceEquals(kv.Value, owningConfig))
                    {
                        apiClientType = kv.Key;
                        break;
                    }
                }
                if (apiClientType == null || connection.ApiClients.ContainsKey(apiClientType))
                    return false;
            }

            var created = owningConfig.ApiClientFactory(
                connection.Network,
                _serializer,
                connection.StateContainer,
                _modeProvider,
                _diagnostics,
                this,
                connection.OptimisticRandom,
                connection.NamedRandoms,
                connection.Configs);

            object effectiveClient;
            lock (_lock)
            {
                if (!TryGetConnection(entityId, connection.StateType, out var current) || !ReferenceEquals(current, connection))
                {
                    (created as IDisposable)?.Dispose();
                    return false;
                }
                if (connection.ApiClients.TryGetValue(apiClientType, out var winner))
                {
                    (created as IDisposable)?.Dispose();
                    effectiveClient = winner;
                }
                else
                {
                    connection.ApiClients[apiClientType] = created;
                    if (!string.IsNullOrEmpty(owningConfig.ServiceName))
                        connection.LocalServiceNames.Add(owningConfig.ServiceName);
                    foreach (var mid in owningConfig.MethodIds)
                        connection.LocalMethodIds.Add(mid);
                    effectiveClient = created;
                }
            }

            return effectiveClient is Core.Network.IRepredictingApiClient onDemand
                && onDemand.Repredict(methodId, argsBytes, serverTimeTicks);
        }

        /// <summary>
        /// The server's state (and random positions) replace the local ones, whatever this client
        /// predicted or replayed — after a method failed there, or an administrator migrated it.
        /// </summary>
        private void InstallStateResync(EntityConnection connection, Core.Network.NetworkStateResync resync)
        {
            Core.Logging.MetaLog.Warning(
                $"[MetaServiceResolver] Entity '{connection.EntityId}': installing the server's state " +
                $"(methodId={resync.MethodId}: {resync.Error}).");
            InstallSnapshot(connection, resync.StateBytes, resync.OptimisticRandomBytes, resync.NamedRandomsBytes);
        }

        // Caller does not hold _lock: the container replace and OnStateRefreshed reach game code.
        // Every client gets the new randoms (and loses its error) before the one replace fires
        // OnMutated, so a handler calling back into any client already finds it current.
        private void InstallSnapshot(EntityConnection connection, byte[] stateBytes, byte[]? optimisticRandomBytes, byte[]? namedRandomsBytes)
        {
            var newState = _serializer.Unpack(connection.StateType, stateBytes);
            if (newState == null) return;

            List<IRefreshableApiClient> clients;
            MetaRandom? random;
            MetaRandom[]? namedRandoms;
            lock (_lock)
            {
                if (optimisticRandomBytes is { Length: > 0 })
                    connection.OptimisticRandom = _serializer.Unpack<MetaRandom>(optimisticRandomBytes);
                if (namedRandomsBytes is { Length: > 0 })
                    connection.NamedRandoms = _serializer.Unpack<MetaRandom[]>(namedRandomsBytes);
                random = connection.OptimisticRandom;
                namedRandoms = connection.NamedRandoms;
                clients = new List<IRefreshableApiClient>(connection.ApiClients.Count);
                foreach (var apiClient in connection.ApiClients.Values)
                    if (apiClient is IRefreshableApiClient refreshable)
                        clients.Add(refreshable);
            }

            foreach (var client in clients)
                client.AdoptSnapshotRandoms(random, namedRandoms);
            connection.StateContainer.ReplaceObject(newState);
            foreach (var client in clients)
            {
                try { client.RaiseStateRefreshed(); }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Error($"[MetaServiceResolver] OnStateRefreshed handler threw: {ex.Message}", ex);
                }
            }
        }

        /// <summary>
        /// Clear all cached entity connections. Used for session restart after supersede.
        /// Disposes both API clients and network adapters to clean up broadcast subscriptions.
        /// </summary>
        public void ClearAllConnections() => ClearAllConnections(announce: true);

        // announce:false on teardown only — a ConnectionInvalidated handler typically re-subscribes,
        // and resurrecting connections on a resolver that is going away would leak them.
        private void ClearAllConnections(bool announce)
        {
            List<EntityConnection> dropped;
            lock (_lock)
            {
                dropped = new List<EntityConnection>();
                foreach (var byType in _connections.Values)
                {
                    foreach (var connection in byType.Values)
                        dropped.Add(connection);
                }
                _connections.Clear();

                // The session these subscribes went out on is gone — no unsubscribe to send.
                foreach (var pending in _pendingSubscribes)
                    CancelPending(pending.Key, pending.Value, unsubscribe: false);
                _pendingSubscribes.Clear();
            }

            if (announce)
            {
                DisposeAndAnnounce(dropped);
            }
            else
            {
                foreach (var connection in dropped)
                    connection.Dispose();
            }
        }

        /// <summary>
        /// <see cref="MetaServiceConfig.ServiceConfigTypes"/> over every registered service of
        /// <paramref name="stateType"/>, deduplicated, in registration order. One pool per entity:
        /// a sibling's broadcast replays here under configs the subscribing service never declared.
        /// </summary>
        private List<Type> StateConfigTypes(Type stateType)
        {
            var types = new List<Type>();
            lock (_lock)
            {
                foreach (var service in _serviceConfigs.Values)
                {
                    if (service.StateType != stateType || service.ServiceConfigTypes == null) continue;
                    foreach (var type in service.ServiceConfigTypes)
                        if (!types.Contains(type)) types.Add(type);
                }
            }
            return types;
        }

        /// <summary>
        /// Materialize every config type of the entity at the version the server resolved for it,
        /// matched by type key. A type without a registered provider fails the subscribe when the
        /// subscribing service declares it; otherwise it is left out with a warning, and resolving
        /// a service that declares it fails then.
        /// </summary>
        private async Task<ResolvedConfig[]> ResolveEntityConfigsAsync(
            List<Type> types, IReadOnlyList<ConfigVersionEntry>? versions, string entityId, MetaServiceConfig subscriber)
        {
            var entries = new List<ResolvedConfig>(types.Count);
            foreach (var type in types)
            {
                bool hasProvider;
                lock (_lock) hasProvider = _configProviders.ContainsKey(type);
                if (!hasProvider)
                {
                    if (subscriber.ServiceConfigTypes != null && subscriber.ServiceConfigTypes.Contains(type))
                        throw NoConfigProvider(type, subscriber.ServiceName, entityId);
                    Core.Logging.MetaLog.Warning(
                        $"[MetaServiceResolver] No IClientMetaConfigProvider<{type.Name}> registered; entity '{entityId}' " +
                        $"({subscriber.StateType.Name}) is subscribed without it — services declaring it cannot be resolved here.");
                    continue;
                }

                var version = ConfigTypeKey.Find(versions, type) ?? default;
                var instance = await ResolveConfigByTypeAsync(type, version).ConfigureAwait(false)
                    ?? throw new InvalidOperationException(
                        $"[SharedMeta] IClientMetaConfigProvider<{type.Name}> returned null for entity '{entityId}'.");
                entries.Add(new ResolvedConfig(type, version, instance));
            }
            return entries.ToArray();
        }

        private static InvalidOperationException NoConfigProvider(Type configType, string serviceName, string entityId) =>
            new InvalidOperationException(
                $"[SharedMeta] No IClientMetaConfigProvider<{configType.Name}> registered " +
                $"for service '{serviceName}' on entity '{entityId}'. Register before subscribing:\n\n" +
                $"    resolver.RegisterConfigProvider<{configType.Name}>(\n" +
                $"        new StaticConfigProvider<{configType.Name}>(yourLoadedConfig));\n\n" +
                $"or for server-driven configs (recommended for real servers):\n\n" +
                $"    client.RegisterDownloadingConfigProvider<{configType.Name}>(UnityConfigDownloader.DownloadAsync);\n\n" +
                $"or explicitly:\n\n" +
                $"    resolver.RegisterConfigProvider<{configType.Name}>(\n" +
                $"        new DownloadingConfigProvider<{configType.Name}>(\n" +
                $"            urlResolver: client.ConfigDownloadUrlResolver,\n" +
                $"            downloader:  UnityConfigDownloader.DownloadAsync,\n" +
                $"            serializer:  client.Serializer));");

        /// <summary>
        /// Resolve-and-memoize core: the registered provider materializes the type at the version;
        /// the provider owns caching, downloading and fallback.
        /// </summary>
        private Task<object?> ResolveConfigByTypeAsync(Type configType, MetaConfigVersion version)
        {
            Func<MetaConfigVersion, Task<object?>>? invoker;
            lock (_lock)
            {
                if (!_configProviders.TryGetValue(configType, out invoker))
                    return Task.FromException<object?>(new InvalidOperationException(
                        $"[SharedMeta] No IClientMetaConfigProvider<{configType.Name}> registered."));
            }

            // Memoize per (TConfig, version): share one provider invocation across every entity
            // that uses this config at this version, and across concurrent in-flight subscribes.
            var key = (configType, version);
            Task<object?> task;
            lock (_lock)
            {
                if (!_resolvedConfigByVersion.TryGetValue(key, out task!))
                {
                    task = invoker(version);
                    _resolvedConfigByVersion[key] = task;
                }
            }
            return AwaitConfigEvictingOnFailure(key, task);
        }

        // Evict a failed resolution so a transient download error doesn't poison the memo —
        // the next subscribe retries instead of replaying the cached failed Task.
        private async Task<object?> AwaitConfigEvictingOnFailure((Type, MetaConfigVersion) key, Task<object?> task)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            catch
            {
                lock (_lock)
                {
                    if (_resolvedConfigByVersion.TryGetValue(key, out var current) && ReferenceEquals(current, task))
                        _resolvedConfigByVersion.Remove(key);
                }
                throw;
            }
        }

        public void Dispose()
        {
            ClearAllConnections(announce: false);
        }

        private sealed class PendingSubscribe
        {
            // Continuations run asynchronously: the completion is set under _lock on cancel, and a
            // waiter resuming inline there would run game code inside the resolver's lock.
            public readonly TaskCompletionSource<EntityConnection> Completion =
                new TaskCompletionSource<EntityConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            // DisconnectAsync ends the server-side subscription too; a session restart has none left to end.
            public bool UnsubscribeOnCancel;
            // True once _networkFactory returned a local offline checkpoint (no wire await pending).
            public volatile bool IsOfflineCheckpoint;
        }

        private class EntityConnection : IDisposable
        {
            public string EntityId { get; init; } = "";
            public INetwork Network { get; init; } = null!;
            public Type StateType { get; init; } = null!;
            public IEntityStateContainer StateContainer { get; init; } = null!;
            public MetaRandom? OptimisticRandom { get; set; }
            public MetaRandom[]? NamedRandoms { get; set; }
            /// <summary>
            /// Every config of the entity's state, shared by all its API clients and replays.
            /// Null when no service of the state declares a config.
            /// </summary>
            public EntityConfigSet? Configs { get; init; }
            public Dictionary<Type, object> ApiClients { get; } = new();
            // 0.24.0+ Client-local method ids whose owning ApiClient is registered locally —
            // entity handler skips EntityReplayDispatcher for these to avoid double-application
            // (the matching ApiClient's own DispatchServiceBroadcast already replays the method).
            // Populated from each registered MetaServiceConfig's MethodIds set.
            public HashSet<ushort> LocalMethodIds { get; } = new();
            // 0.24.0+ Service names retained for the debug/snapshot surface (GetSubscribedEntities).
            // Not used for routing — that's MethodId-based now.
            public HashSet<string> LocalServiceNames { get; } = new();

            private Action<NetworkBroadcast>? _broadcastHandler;
            private Action<Core.Network.NetworkStateResync>? _stateResyncHandler;
            private IMetaSerializer? _serializer;
            private Action<object, byte[], IMetaSerializer>? _patchApplier;
            private Func<ushort, MetaServiceConfig?>? _configByMethodId;
            private ICrossEntityResolver? _crossEntityResolver;
            private Func<EntityConnection, bool>? _sharesEntityId;

            /// <summary>
            /// Registers a single entity-level handler that applies state mutations to the
            /// shared container before any API client's own broadcast handler runs. Three
            /// paths in priority order:
            /// <list type="number">
            ///   <item>StateBytes (ServerReplace) → wholesale container replace.</item>
            ///   <item>PatchBytes (ServerPatch) → apply patch in place via PatchApplier.</item>
            ///   <item>Pure replay (Optimistic / Server / CrossOptimistic) → look up the
            ///   broadcast's service config and run its <see cref="MetaServiceConfig.EntityReplayDispatcher"/>
            ///   to spin up the impl class on the fly and replay the method on the shared state.
            ///   Without this third path, broadcasts from services the receiver doesn't
            ///   subscribe to (e.g. SocialService.SendGift while the client only holds
            ///   ProfileServiceApiClient) would silently disappear.</item>
            /// </list>
            /// </summary>
            public void SubscribeBroadcasts(
                IMetaSerializer serializer,
                Action<object, byte[], IMetaSerializer>? patchApplier,
                Func<ushort, MetaServiceConfig?> configByMethodId,
                ICrossEntityResolver? crossEntityResolver,
                Action<EntityConnection, Core.Network.NetworkStateResync> installStateResync,
                Func<EntityConnection, bool> sharesEntityId)
            {
                _serializer = serializer;
                _patchApplier = patchApplier;
                _configByMethodId = configByMethodId;
                _crossEntityResolver = crossEntityResolver;
                _sharesEntityId = sharesEntityId;
                _broadcastHandler = HandleEntityBroadcast;
                Network.OnBroadcast += _broadcastHandler;
                _stateResyncHandler = resync => installStateResync(this, resync);
                Network.OnStateResync += _stateResyncHandler;
            }

            private void HandleEntityBroadcast(NetworkBroadcast broadcast)
            {
                // No own-RPC echo filter here. The server excludes the originator from fan-out
                // whenever it already applied the effect locally (EntityGrain.DistributeBroadcasts
                // excludePlayerId — direct calls always, cross-entity when CrossOptimistic), so a
                // received broadcast is never a duplicate of a local application. A CallerId==
                // PlayerId check would additionally be wrong: it drops legitimate Server-mode
                // cross-entity broadcasts the originator IS meant to replay (its Replayer no-op'd
                // the call), and it misfires when two roles share one PlayerId (host-mode
                // server+client on a single MetaClient).

                // Ownership guard: when two state types share this entityId (e.g. Inventory/
                // Profile/Wallet keyed by playerId), ClientDispatcher delivers every broadcast
                // for the entityId to every registered connection's handler. Skip if this
                // broadcast's owning service targets a different state type — mirrors the check
                // already applied further down for pure-replay broadcasts. An unresolvable MethodId
                // (owningConfig null — e.g. an older client that doesn't know a newer server
                // method) still applies when the dispatcher routed by state type (it has the
                // server's state-type map) or this is the only state type under the entityId;
                // otherwise there is no telling whose state bytes these are.
                var owningConfig = _configByMethodId?.Invoke(broadcast.MethodId);
                if (owningConfig != null && owningConfig.StateType != StateType) return;
                if (owningConfig == null
                    && Network.Annotated?.ServerToClientStateTypes is not { Length: > 0 }
                    && _sharesEntityId?.Invoke(this) == true)
                {
                    Core.Logging.MetaLog.Warning(
                        $"[MetaServiceResolver] Broadcast methodId={broadcast.MethodId} on '{EntityId}' names no known service and several state types share the id; not applied to {StateType.Name}.");
                    return;
                }

                // EntityConnection owns state replacement, patch application, and their random
                // skips for every broadcast (owned or unowned) — advancing randoms BEFORE mutating
                // state so any synchronous OnMutated / ChangeTracker handler already sees them in
                // step. A locally registered ApiClient still owns its own trigger replay and
                // per-method events; for anything else (unowned service or unknown method), this
                // handler applies trigger ops too.
                bool ownedLocally = LocalMethodIds.Contains(broadcast.MethodId);

                if (broadcast.StateBytes is { Length: > 0 } sb)
                {
                    var newState = _serializer!.Unpack(StateType, sb);
                    SkipRandoms(broadcast.RandomScrollDelta, broadcast.NamedRandomScrollDeltas);
                    // The replaced state already includes the triggers' effects.
                    if (broadcast.TriggerOperations != null)
                        foreach (var t in broadcast.TriggerOperations)
                            SkipRandoms(t.RandomScrollDelta, t.NamedRandomScrollDeltas);
                    if (newState != null)
                    {
                        // Diagnostic: ServerReplace broadcast ships fresh state that overwrites
                        // local optimistic mutations. Logs when this happens so reconnect-time
                        // state rollback can be traced to the exact broadcast.
                        Core.Logging.MetaLog.Info(
                            $"[MetaServiceResolver] State REPLACED for entity {EntityId} via ServerReplace broadcast — methodId={broadcast.MethodId}, stateBytes={sb.Length}");
                        StateContainer.ReplaceObject(newState);
                    }
                    return;
                }

                if (broadcast.PatchBytes is { Length: > 0 } pb)
                {
                    SkipRandoms(broadcast.RandomScrollDelta, broadcast.NamedRandomScrollDeltas);
                    ApplyPatch(pb);
                    if (!ownedLocally)
                        ApplyTriggerOperations(broadcast);
                    return;
                }

                // No state-data — pure replay broadcast (Optimistic / Server / CrossOptimistic).
                // 0.24.0+ Routing is MethodId-based: if the broadcast's MethodId belongs to a
                // service whose ApiClient is registered locally, that client's own
                // DispatchServiceBroadcast will replay the method (per-method events fire,
                // _service field is reused). Skip here to avoid double-application.
                if (ownedLocally) return;

                // Foreign service — look up its config by MethodId and use the
                // EntityReplayDispatcher to instantiate the impl class on the fly and
                // invoke the method against our state. Closes the gap pre-0.14.0 where
                // foreign-service Optimistic / Server broadcasts were silently dropped
                // by the per-ApiClient filter.
                // owningConfig already resolved above and passed the state-type ownership guard.
                var foreignConfig = owningConfig;
                if (foreignConfig?.EntityReplayDispatcher == null) return;

                try
                {
                    // The body replays under the configs it executed under on the server, which
                    // differ from this session's after a rollout or for a mixed-version caller.
                    foreignConfig.EntityReplayDispatcher(
                        StateContainer.State,
                        EntityId,
                        broadcast.MethodId,
                        broadcast.ArgsBytes ?? Array.Empty<byte>(),
                        broadcast.ReplayContext ?? Array.Empty<byte>(),
                        broadcast.CallerId,
                        broadcast.ServerTimeTicks,
                        _serializer!,
                        OptimisticRandom,
                        NamedRandoms,
                        _crossEntityResolver,
                        Configs?.ForExecuted(broadcast.ExecutedConfigVersions));
                    StateContainer.NotifyMutated();
                    ApplyTriggerOperations(broadcast);
                }
                catch (Exception ex)
                {
                    Core.Logging.MetaLog.Error(
                        $"[EntityReplay] methodId={broadcast.MethodId} on entity '{EntityId}' failed: {ex.Message}",
                        ex);
                }
            }

            private void ApplyPatch(byte[] patchBytes)
            {
                if (_patchApplier == null) return;
                // ChangeTracker has to be active or [Tracked] field setters touched
                // by the patch applier won't notify subscribers — UIs wired to
                // Tracked{State}.OnChanged would silently miss ServerPatch broadcasts.
                var tracker = SharedMeta.Core.Reactive.ChangeTracker.Activate();
                try
                {
                    _patchApplier(StateContainer.State, patchBytes, _serializer!);
                    tracker.FlushAndNotify();
                }
                catch
                {
                    tracker.Discard();
                    throw;
                }
                StateContainer.NotifyMutated();
            }

            private void SkipRandoms(long delta, long[]? namedDeltas)
            {
                if (delta > 0) OptimisticRandom?.Skip(delta);
                if (namedDeltas == null || NamedRandoms == null) return;
                var limit = Math.Min(namedDeltas.Length, NamedRandoms.Length);
                for (int i = 0; i < limit; i++)
                    if (namedDeltas[i] > 0) NamedRandoms[i].Skip(namedDeltas[i]);
            }

            // Trigger ops of a broadcast no local ApiClient handles: patch when the server sent
            // one (the random stream then skips), otherwise replay through the trigger's own
            // service, which advances the random itself.
            private void ApplyTriggerOperations(NetworkBroadcast broadcast)
            {
                if (broadcast.TriggerOperations == null) return;
                foreach (var t in broadcast.TriggerOperations)
                {
                    if (!t.PatchBytes.IsEmpty)
                    {
                        SkipRandoms(t.RandomScrollDelta, t.NamedRandomScrollDeltas);
                        ApplyPatch(t.PatchBytes.ToArray());
                        continue;
                    }
                    var triggerConfig = _configByMethodId?.Invoke(t.MethodId);
                    if (triggerConfig?.EntityReplayDispatcher == null || triggerConfig.StateType != StateType)
                    {
                        Core.Logging.MetaLog.Warning(
                            $"[EntityReplay] trigger methodId={t.MethodId} on entity '{EntityId}' has no patch and no replayer here; skipped.");
                        SkipRandoms(t.RandomScrollDelta, t.NamedRandomScrollDeltas);
                        continue;
                    }
                    triggerConfig.EntityReplayDispatcher(
                        StateContainer.State,
                        EntityId,
                        t.MethodId,
                        Array.Empty<byte>(),
                        t.ReplayPayload.IsEmpty ? Array.Empty<byte>() : t.ReplayPayload.ToArray(),
                        broadcast.CallerId,
                        broadcast.ServerTimeTicks,
                        _serializer!,
                        OptimisticRandom,
                        NamedRandoms,
                        _crossEntityResolver,
                        Configs?.ForExecuted(t.ExecutedConfigVersions));
                    StateContainer.NotifyMutated();
                }
            }

            public void Dispose()
            {
                if (_broadcastHandler != null && Network != null)
                {
                    try { Network.OnBroadcast -= _broadcastHandler; } catch { }
                    _broadcastHandler = null;
                }
                if (_stateResyncHandler != null && Network != null)
                {
                    try { Network.OnStateResync -= _stateResyncHandler; } catch { }
                    _stateResyncHandler = null;
                }
                foreach (var apiClient in ApiClients.Values)
                {
                    if (apiClient is IDisposable disposable)
                    {
                        try { disposable.Dispose(); } catch { }
                    }
                }
                ApiClients.Clear();
                if (Network is IDisposable networkDisposable)
                {
                    try { networkDisposable.Dispose(); } catch { }
                }
            }
        }
    }
}
