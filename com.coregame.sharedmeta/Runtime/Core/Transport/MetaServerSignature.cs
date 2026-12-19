using System.Collections.Generic;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// Server-side mirror of <see cref="MetaClientSignature"/>: the full set of methods the
    /// server exposes plus the per-method compatibility metadata needed to compute
    /// <see cref="ClientSignatureAnnotated"/> for an incoming client signature.
    /// <para>
    /// Emitted as a generated <c>public static readonly</c> singleton on
    /// <c>GameServiceDiscoveryBase</c> by the source generator. Plain C# class — never goes
    /// on the wire — but lives in the shared transport namespace so the same codegen output
    /// compiles on client, server, and any host that pulls in <c>SharedMeta.Core</c>.
    /// </para>
    /// <para>
    /// Lookup tables (<c>id → entry</c>, <c>(svc, alias, ver) → id</c>) are built eagerly
    /// inside the <c>Methods</c> init setter so consumers see an O(1) ready object and never
    /// race on first-use construction.
    /// </para>
    /// </summary>
    public sealed class MetaServerSignature
    {
        private readonly IReadOnlyList<ServerMethodEntry> _methods = System.Array.Empty<ServerMethodEntry>();
        private readonly Dictionary<(string, string, int), ushort> _idLookup = new();
        private readonly ServerMethodEntry?[] _idToEntry = System.Array.Empty<ServerMethodEntry?>();

        /// <summary>Sorted (by <c>ServiceName</c>, <c>Alias</c>, <c>Version</c>) so the
        /// compute pipeline can binary-merge against the client's sorted KnownMethods.</summary>
        public IReadOnlyList<ServerMethodEntry> Methods
        {
            get => _methods;
            init
            {
                _methods = value ?? System.Array.Empty<ServerMethodEntry>();
                // Eager build of both lookup tables — every RPC pays one read on hot paths
                // (dispatch + telemetry), so the per-build cost is acceptable here. Setter
                // is invoked once at startup inside the generated GameServiceDiscoveryBase
                // static initializer; the object never sees Methods reassignment.
                _idLookup = new Dictionary<(string, string, int), ushort>(_methods.Count);
                int max = -1;
                foreach (var m in _methods)
                {
                    _idLookup[(m.ServiceName, m.Alias, m.Version)] = m.GlobalIndex;
                    if (m.GlobalIndex > max) max = m.GlobalIndex;
                }
                _idToEntry = new ServerMethodEntry?[max + 1];
                foreach (var m in _methods)
                    _idToEntry[m.GlobalIndex] = m;
            }
        }

        /// <summary>
        /// Resolves <c>(ServiceName, Alias, Version)</c> → server's <see cref="ServerMethodEntry.GlobalIndex"/>.
        /// Returns <c>null</c> when the method isn't registered (rejected / typo / version drift).
        /// </summary>
        public ushort? ResolveMethodId(string serviceName, string alias, int version)
            => _idLookup.TryGetValue((serviceName, alias, version), out var id) ? id : null;

        /// <summary>
        /// Reverse lookup: server's <c>MethodId</c> → <see cref="ServerMethodEntry"/>. Used by
        /// server-side logging / telemetry to resolve a friendly name from the wire identifier
        /// when string fields are no longer present on the call packet. Returns <c>null</c>
        /// when the id is outside the registered range (legacy / id=0 / drift).
        /// </summary>
        public ServerMethodEntry? GetMethodEntry(ushort methodId)
            => methodId < _idToEntry.Length ? _idToEntry[methodId] : null;

        /// <summary>
        /// Highest method id + 1 — the length of any table indexed by method id. Not
        /// <c>Methods.Count</c>: with several service assemblies the ids are sparse.
        /// </summary>
        public int MethodIdCapacity => _idToEntry.Length;

        /// <summary>
        /// One signature over several service assemblies. Method ids are kept as each assembly
        /// assigned them (their ranges must not overlap — the build checks it); state types are
        /// unioned by name. The result does not depend on the order of <paramref name="parts"/>.
        /// A single part is returned as is.
        /// </summary>
        public static MetaServerSignature Merge(params MetaServerSignature[] parts)
        {
            if (parts == null || parts.Length == 0) return new MetaServerSignature();
            if (parts.Length == 1) return parts[0];

            var methods = new List<ServerMethodEntry>();
            var byId = new Dictionary<ushort, ServerMethodEntry>();
            var byKey = new HashSet<(string, string, int)>();
            foreach (var part in parts)
                foreach (var m in part.Methods)
                {
                    if (byId.TryGetValue(m.GlobalIndex, out var other))
                        throw new System.InvalidOperationException(
                            $"Method id {m.GlobalIndex} is used by both {other.ServiceName}.{other.Alias} and {m.ServiceName}.{m.Alias}: " +
                            "give each service assembly its own [assembly: MetaMethodIdRange(start)].");
                    if (!byKey.Add((m.ServiceName, m.Alias, m.Version)))
                        throw new System.InvalidOperationException(
                            $"{m.ServiceName}.{m.Alias}@{m.Version} is declared by more than one service assembly.");
                    byId[m.GlobalIndex] = m;
                    methods.Add(m);
                }
            methods.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.ServiceName, b.ServiceName);
                if (c != 0) return c;
                c = string.CompareOrdinal(a.Alias, b.Alias);
                return c != 0 ? c : a.Version.CompareTo(b.Version);
            });

            var states = new SortedSet<string>(System.StringComparer.Ordinal);
            var boundaries = new List<ConfigBoundaryEntry>();
            var seenBoundaries = new HashSet<(string, string)>();
            var offlineWindows = new Dictionary<string, int>(System.StringComparer.Ordinal);
            var hashes = new List<ulong>();
            foreach (var part in parts)
            {
                foreach (var s in part.StateTypes) states.Add(s);
                foreach (var b in part.ConfigBoundaries)
                    if (seenBoundaries.Add((b.ConfigTypeFullName, b.MinConfigVersion))) boundaries.Add(b);
                foreach (var kv in part.OfflineReplayWindows)
                    if (kv.Value > 0) offlineWindows[kv.Key] = kv.Value;
                hashes.Add(part.SignatureHash);
            }
            boundaries.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.ConfigTypeFullName, b.ConfigTypeFullName);
                return c != 0 ? c : string.CompareOrdinal(a.MinConfigVersion, b.MinConfigVersion);
            });

            return new MetaServerSignature
            {
                Methods = methods,
                StateTypes = new List<string>(states),
                ConfigBoundaries = boundaries,
                OfflineReplayWindows = offlineWindows,
                SignatureHash = SignatureHashes.Combine(hashes),
            };
        }

        private readonly IReadOnlyList<string> _stateTypes = System.Array.Empty<string>();
        private readonly Dictionary<string, ushort> _stateTypeIds = new();

        /// <summary>
        /// Every state type the server's services are bound to, by full name, sorted ordinally.
        /// The index is the server's state-type id, sent on the wire wherever a state type is named
        /// server → client; clients translate it through
        /// <see cref="ClientSignatureAnnotated.ServerToClientStateTypes"/>.
        /// </summary>
        public IReadOnlyList<string> StateTypes
        {
            get => _stateTypes;
            init
            {
                _stateTypes = value ?? System.Array.Empty<string>();
                _stateTypeIds = new Dictionary<string, ushort>(_stateTypes.Count);
                for (int i = 0; i < _stateTypes.Count; i++)
                    _stateTypeIds[_stateTypes[i]] = (ushort)i;
            }
        }

        /// <summary>Server state-type id for a full name; null when this server has no such state type.</summary>
        public ushort? ResolveStateTypeId(string stateTypeName)
            => _stateTypeIds.TryGetValue(stateTypeName, out var id) ? id : null;

        /// <summary>
        /// Server state-type id for a full name, or <see cref="ClientSignatureAnnotated.UnknownClientStateTypeId"/>
        /// — the form every wire field takes.
        /// </summary>
        public ushort StateTypeIdOrUnknown(string? stateTypeName)
            => stateTypeName != null && _stateTypeIds.TryGetValue(stateTypeName, out var id)
                ? id
                : ClientSignatureAnnotated.UnknownClientStateTypeId;

        /// <summary>Server state-type id of the service owning a method; unknown sentinel when none.</summary>
        public ushort StateTypeIdOfMethod(ushort methodId)
            => StateTypeIdOrUnknown(GetMethodEntry(methodId)?.StateTypeName);

        private static readonly Dictionary<string, int> EmptyOfflineWindows = new();
        private readonly IReadOnlyDictionary<string, int> _offlineReplayWindows = EmptyOfflineWindows;

        /// <summary>
        /// Per-state-type <c>[OfflineReplay(MaxWindowSeconds = N)]</c> values (only states with N &gt; 0).
        /// Server-side time validation policy; not folded into <see cref="SignatureHash"/>.
        /// </summary>
        public IReadOnlyDictionary<string, int> OfflineReplayWindows
        {
            get => _offlineReplayWindows;
            init => _offlineReplayWindows = value ?? EmptyOfflineWindows;
        }

        /// <summary>
        /// Configured <c>[OfflineReplay]</c> window in seconds for <paramref name="stateTypeName"/>,
        /// or 0 when not enabled.
        /// </summary>
        public int GetOfflineReplayWindowSeconds(string? stateTypeName)
            => stateTypeName != null && _offlineReplayWindows.TryGetValue(stateTypeName, out var s) && s > 0 ? s : 0;

        /// <summary>
        /// <c>[MetaConfigStructureBoundary]</c> declarations harvested from every
        /// <c>[MetaConfig]</c> class. Drives per-subscriber boundary compute on the server.
        /// Empty when no config declares breakpoints.
        /// </summary>
        public IReadOnlyList<ConfigBoundaryEntry> ConfigBoundaries { get; init; } = new List<ConfigBoundaryEntry>();

        /// <summary>
        /// 0.24.0+ FNV-1a over the canonical server-surface string. Distinct from the client
        /// signature hash because it folds in server-only fields that influence the verdict
        /// (<see cref="ServerMethodEntry.MinCompatibleVersion"/>,
        /// <see cref="ServerMethodEntry.GenerateClientApi"/>,
        /// <see cref="ServerMethodEntry.ConfigTypeFullNames"/>,
        /// <see cref="ServerMethodEntry.PatchTrackingAvailable"/>, plus
        /// <see cref="ConfigBoundaries"/>). Any server-side change that should invalidate
        /// previously-shipped <c>ClientSignatureAnnotated</c> entries MUST contribute to this
        /// hash, otherwise client caches stay stale. Emitted as a compile-time constant by
        /// <c>GameServiceDiscoveryGenerator</c>; defaults to 0 for synthetic test instances
        /// (the hash field is only load-bearing in the wire/cache flow).
        /// </summary>
        public ulong SignatureHash { get; init; }
    }

    /// <summary>Order-independent combination of per-assembly signature hashes.</summary>
    internal static class SignatureHashes
    {
        public static ulong Combine(List<ulong> hashes)
        {
            hashes.Sort();
            ulong h = 14695981039346656037UL;
            foreach (var part in hashes)
                for (int i = 0; i < 8; i++)
                {
                    h ^= (byte)(part >> (i * 8));
                    h *= 1099511628211UL;
                }
            return h;
        }
    }

    /// <summary>
    /// One structural boundary declared on a config class via
    /// <c>[MetaConfigStructureBoundary("X.Y", Reason)]</c>. The compute pipeline reads
    /// these when deciding whether a client's resolved config version sits below a
    /// structural break — if so, every service bound to <see cref="ConfigTypeFullName"/>
    /// is added to <c>ForceServerPatchServices</c> for that session.
    /// </summary>
    public sealed class ConfigBoundaryEntry
    {
        /// <summary>Fully-qualified name of the annotated config class.</summary>
        public string ConfigTypeFullName { get; init; } = "";

        /// <summary>Major.Minor breakpoint. Clients below this version need force-patch.</summary>
        public string MinConfigVersion { get; init; } = "";

        /// <summary>Developer-facing rationale (diagnostic only).</summary>
        public string Reason { get; init; } = "";
    }

    /// <summary>
    /// One server-side method declaration. Carries the version-compatibility floor needed
    /// to decide whether an older client may still call the method optimistically.
    /// </summary>
    public sealed class ServerMethodEntry
    {
        public string ServiceName { get; init; } = "";
        public string Alias { get; init; } = "";

        /// <summary>
        /// FQN of the state the owning service is bound to — the second half of an entity's
        /// identity, since the same entityId is a valid, independent entity under a different
        /// state type. Lets a server-side holder of a bare <c>methodId</c> (a cross-entity call
        /// result, which carries no state type) address the right entity. Empty when the
        /// service declares no state.
        /// </summary>
        public string StateTypeName { get; init; } = "";

        /// <summary><c>[MetaMethod(Version = N)]</c>. Zero for legacy/unversioned.</summary>
        public int Version { get; init; }

        /// <summary>Server-side global method index. Stable per server build — assigned in
        /// canonical sort order. Used as the dispatch key on the server (jump-table on ushort)
        /// and as the wire identifier after capability negotiation translates the client's
        /// local id into the server's id. Each <c>(Service, Alias, Version)</c> tuple gets
        /// its own index — version is encoded into the index, not a separate field.</summary>
        public ushort GlobalIndex { get; init; }

        /// <summary>
        /// <c>[MetaMethod(MinCompatibleVersion = N)]</c>. Lowest client method-version the
        /// server will still serve for this method via the version-fallback path. A client
        /// whose version isn't declared on the server falls back to the highest arg-compatible
        /// entry: <c>Version &gt;= MinCompatibleVersion</c> → <c>ForceServerPatch</c>;
        /// <c>Version &lt; MinCompatibleVersion</c> → <c>Rejected</c>. Does NOT gate exact-version
        /// matches (those run locally regardless). Default <c>0</c> = never blocks.
        /// </summary>
        public int MinCompatibleVersion { get; init; }

        /// <summary>FNV-1a hash of canonical parameter-type sequence — used to detect
        /// signature drift (Case 4) even when alias/version match.</summary>
        public ulong ArgHash { get; init; }

        /// <summary>Mirror of <c>[MetaMethod(GenerateClientApi = false)]</c> (implied by
        /// <c>Notification</c>). Clients can never originate the method, but still replay its
        /// broadcasts: an older client version of it is force-patched on broadcasts, never routed
        /// as a call.</summary>
        public bool GenerateClientApi { get; init; } = true;

        /// <summary>
        /// FQNs of the <c>[ServiceConfig]</c> classes this method's service binds. Empty when
        /// none.
        /// </summary>
        public IReadOnlyList<string> ConfigTypeFullNames { get; init; } = System.Array.Empty<string>();

        /// <summary>
        /// True when the server can produce a state diff for this method under force-patch — i.e.
        /// the service's <c>{Impl}_PatchTracked</c> copy is generated (service is force-patch-able
        /// and did not opt out via <c>[MetaService(PatchTracking = false)]</c>). When false, a
        /// client that would otherwise resolve to <see cref="MethodStatus.ForceServerPatch"/> via
        /// the version-fallback path is instead <see cref="MethodStatus.Rejected"/> — the server
        /// has no safe way to serve the diverged body. Folds into the server signature hash so an
        /// opt-out flip invalidates cached annotations.
        /// </summary>
        public bool PatchTrackingAvailable { get; init; }

        /// <summary>
        /// 0.26.6+ Mirror of <c>[MetaMethod(DeepStateCheck = SnapshotTiming.X)]</c>. Drives the
        /// per-method opt-in deep state comparison: server reads this entry by methodId and
        /// runs pre / post / both snapshot CRC checks only when this is non-<c>None</c>.
        /// Unannotated methods stay at <see cref="SharedMeta.Core.SnapshotTiming.None"/> and
        /// pay zero overhead on the dispatch path.
        /// </summary>
        public SharedMeta.Core.SnapshotTiming DeepStateCheck { get; init; }

        /// <summary>
        /// Mirror of <c>[RequirePermission]</c> — permissions any one of which admits a
        /// client-originated call. Empty for the ungated majority.
        /// </summary>
        /// <remarks>
        /// Here rather than only in the generated provider so a backend that does not run
        /// <c>MetaProviderBase</c> can enforce the same gate from the same table — the local backend
        /// reads this entry by methodId exactly as it reads <see cref="DeepStateCheck"/>.
        /// <para>
        /// Deliberately NOT folded into the server signature hash: a permission rename changes who
        /// may call a method, not whether a client's build can, so invalidating every cached
        /// annotation would cost a full re-handshake for every player and tell them nothing.
        /// </para>
        /// </remarks>
        public string[] RequiredPermissions { get; init; } = System.Array.Empty<string>();

        /// <summary>
        /// Declared <c>[MetaMethod(Mode = …)]</c>. Telemetry tag only — dispatch never reads it.
        /// Not folded into the server signature hash (the mode is already part of the client's
        /// compiled surface; telemetry must not invalidate cached annotations).
        /// </summary>
        public SharedMeta.Core.ExecutionMode Mode { get; init; }

        /// <summary>
        /// Resolved <c>[MetaMethod(Metrics)]</c>, falling back to <c>[MetaService(Metrics)]</c>.
        /// Read by the server's method telemetry table; not folded into the signature hash.
        /// </summary>
        public SharedMeta.Core.MetaMetrics Metrics { get; init; }

        /// <summary>
        /// Resolved <c>[MetaMethod(Idempotent = true)]</c> (or inherited from <c>[MetaService]</c>).
        /// Server-side dispatch policy metadata (gates <c>[OfflineReplay]</c> historical timestamps
        /// in <c>MetaConnectionHandler</c>); not folded into the signature hash.
        /// </summary>
        public bool Idempotent { get; init; }
    }
}
