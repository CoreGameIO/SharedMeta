using System;
using System.Collections.Generic;
using Orleans;
using MemoryPack;
using MessagePack;

namespace SharedMeta.Core.Transport
{
    // ════════════════════════════════════════════════════════════════════════════
    //  0.22.0 / 0.24.0 client-signature & annotation wire types.
    //
    //  Purpose: let the server compute — once per distinct client build × server
    //  build pair — what methods the client may legitimately use, and which must be
    //  force-downgraded to ServerPatch. The result is a ClientSignatureAnnotated
    //  object (verdict array + id translation table) cached by SignatureHash on
    //  the server AND on the client; steady-state connects ship < 100 B.
    //
    //  Two-phase handshake:
    //   1. Client sends SessionConnectRequest with ClientSignatureHash (8 B key).
    //   2. Server checks the registry:
    //      a. Known + server-hash matches client cache → reply with Annotated populated.
    //      b. Unknown OR hashes mismatched → reply with NeedsSignatureRegistration = true;
    //         client follows up with RegisterClientSignatureRequest carrying the full
    //         MetaClientSignature. Server computes annotation, stores the signature
    //         keyed by SignatureHash, returns the annotation.
    // ════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Process-wide default client signature, kept off <see cref="MetaClientSignature"/>
    /// itself so reflection-based JSON serializers (BestHTTP LitJson enumerates public static
    /// properties) don't recurse into a self-referential static when serializing the signature.
    /// The generator publishes the assembly's compile-time
    /// <c>GameServiceDiscoveryBase.ClientSignature</c> here from <c>RegisterAllServices()</c> and,
    /// on net5+, a module initializer — so consumers don't have to wire
    /// <c>MetaClientOptions.ClientSignature</c> by hand. The client dispatcher falls back to this
    /// at connect time when the option is left null. Each loaded service assembly adds its own
    /// signature through <see cref="Add"/> and <see cref="Value"/> is their merge, whatever the
    /// load order; set the option explicitly to pin a specific one.
    /// </summary>
    public static class ClientSignatureDefault
    {
        private static readonly object _lock = new object();
        private static readonly List<MetaClientSignature> _parts = new List<MetaClientSignature>();

        /// <summary>Merge of every added signature. Read-only: pin a specific signature with
        /// <c>MetaClientOptions.ClientSignature</c>, which takes precedence.</summary>
        public static MetaClientSignature? Value { get; private set; }

        /// <summary>
        /// Adds one assembly's compile-time signature; adding the same instance again is a no-op.
        /// </summary>
        public static void Add(MetaClientSignature signature)
        {
            if (signature == null) return;
            lock (_lock)
            {
                foreach (var p in _parts)
                    if (ReferenceEquals(p, signature)) return;
                _parts.Add(signature);
                Value = MetaClientSignature.Merge(_parts.ToArray());
            }
        }
    }

    /// <summary>
    /// Full description of what a client build knows about the server protocol.
    /// Sent in <see cref="RegisterClientSignatureRequest"/> when the server doesn't
    /// recognize the client's <see cref="SignatureHash"/>. The generator emits a
    /// constant <c>MetaClientSignature</c> populated from compile-time discovery
    /// of every <c>[MetaMethod]</c> the client's <c>[MetaService]</c> interfaces
    /// declare.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class MetaClientSignature
    {
        /// <summary>
        /// <see cref="ComputeHash()"/> of this signature's content. Stable across builds with the
        /// same protocol surface. The registry key on the server, which recomputes it on
        /// registration and refuses a mismatch.
        /// </summary>
        [Id(0), Key(0), MemoryPackOrder(0)] public ulong SignatureHash { get; set; }

        /// <summary>
        /// Client application version string ("Major.Minor.Patch"). Optional; used by
        /// the server to enrich diagnostic logs when a signature is unknown.
        /// </summary>
        [Id(1), Key(1), MemoryPackOrder(1)] public string? ClientVersion { get; set; }

        /// <summary>
        /// Every <c>[MetaMethod]</c> the client knows. Sorted by
        /// <c>(ServiceName, Alias, Version)</c> so the canonical form is stable.
        /// </summary>
        [Id(2), Key(2), MemoryPackOrder(2)] public List<KnownMethodEntry> KnownMethods { get; set; } = new();

        /// <summary>
        /// Every state type the client's services are bound to, by full name, sorted ordinally.
        /// The index is the client's state-type id — what it puts on the wire wherever a state
        /// type is named (subscribe, RPC, claims). The server translates by name, the same way it
        /// translates method ids.
        /// </summary>
        [Id(3), Key(3), MemoryPackOrder(3)] public List<string> KnownStateTypes { get; set; } = new();

        /// <summary>
        /// One signature over several service assemblies: methods keep the ids their assembly
        /// assigned (ranges must not overlap), state types are unioned by name. Order-independent;
        /// a single part is returned as is.
        /// </summary>
        public static MetaClientSignature Merge(params MetaClientSignature[] parts)
        {
            if (parts == null || parts.Length == 0) return new MetaClientSignature();
            if (parts.Length == 1) return parts[0];

            var methods = new List<KnownMethodEntry>();
            var byId = new Dictionary<ushort, KnownMethodEntry>();
            var byKey = new HashSet<(string, string, int)>();
            var states = new SortedSet<string>(StringComparer.Ordinal);
            string? clientVersion = null;
            foreach (var part in parts)
            {
                foreach (var m in part.KnownMethods)
                {
                    if (byId.TryGetValue(m.GlobalIndex, out var other))
                        throw new InvalidOperationException(
                            $"Method id {m.GlobalIndex} is used by both {other.ServiceName}.{other.Alias} and {m.ServiceName}.{m.Alias}: " +
                            "give each service assembly its own [assembly: MetaMethodIdRange(start)].");
                    if (!byKey.Add((m.ServiceName, m.Alias, m.Version)))
                        throw new InvalidOperationException(
                            $"{m.ServiceName}.{m.Alias}@{m.Version} is declared by more than one service assembly.");
                    byId[m.GlobalIndex] = m;
                    methods.Add(m);
                }
                foreach (var s in part.KnownStateTypes) states.Add(s);
                if (!string.IsNullOrEmpty(part.ClientVersion))
                {
                    if (clientVersion != null && clientVersion != part.ClientVersion)
                        throw new InvalidOperationException(
                            $"Client signatures to merge carry different ClientVersion values ('{clientVersion}' and '{part.ClientVersion}').");
                    clientVersion = part.ClientVersion;
                }
            }
            methods.Sort(CompareCanonical);
            var stateList = new List<string>(states);

            return new MetaClientSignature
            {
                SignatureHash = ComputeHash(methods, stateList),
                ClientVersion = clientVersion,
                KnownMethods = methods,
                KnownStateTypes = stateList,
            };
        }

        /// <summary>
        /// The signature hash, computed from its content alone so the server can verify what a
        /// client registers: the registry is keyed by hash and cluster-wide, so a hash that did not
        /// follow from the content would let one client pin a wrong method table for every client
        /// of that build. SHA-256 (first 8 bytes, little-endian) rather than FNV — a keyed store
        /// needs a hash nobody can steer to someone else's value.
        /// <para>
        /// Canonical form: methods sorted by (service, alias, version) as
        /// <c>Service.Alias@Version#ARGHASH</c> joined by <c>|</c>, then <c>||states=</c> and each
        /// state type followed by <c>;</c> in list order (the index is the wire id). When the ids
        /// are not 0..N-1 in that order (several service assemblies, a
        /// <c>[MetaMethodIdRange]</c>), <c>||ids=</c> and the ids in sorted order follow — the ids
        /// are part of the id translation tables cached under the hash. The generator emits the
        /// same string for its compile-time signature.
        /// </para>
        /// </summary>
        public static ulong ComputeHash(IReadOnlyList<KnownMethodEntry> methods, IReadOnlyList<string> stateTypes)
        {
            var sorted = new List<KnownMethodEntry>(methods);
            sorted.Sort(CompareCanonical);

            var sb = new System.Text.StringBuilder();
            bool dense = true;
            for (int i = 0; i < sorted.Count; i++)
            {
                var m = sorted[i];
                if (i > 0) sb.Append('|');
                sb.Append(m.ServiceName).Append('.').Append(m.Alias)
                    .Append('@').Append(m.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('#').Append(m.ArgHash.ToString("X16", System.Globalization.CultureInfo.InvariantCulture));
                if (m.GlobalIndex != i) dense = false;
            }
            sb.Append("||states=");
            foreach (var st in stateTypes) sb.Append(st).Append(';');
            if (!dense)
            {
                sb.Append("||ids=");
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(sorted[i].GlobalIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            byte[] digest;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                digest = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
            ulong hash = 0;
            for (int i = 7; i >= 0; i--) hash = (hash << 8) | digest[i];
            return hash;
        }

        /// <summary><see cref="ComputeHash"/> over this signature's own content.</summary>
        public ulong ComputeHash() => ComputeHash(KnownMethods, KnownStateTypes);

        private static int CompareCanonical(KnownMethodEntry a, KnownMethodEntry b)
        {
            var c = string.CompareOrdinal(a.ServiceName, b.ServiceName);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Alias, b.Alias);
            return c != 0 ? c : a.Version.CompareTo(b.Version);
        }
    }

    /// <summary>
    /// One entry in <see cref="MetaClientSignature.KnownMethods"/>.
    /// Identifies a method the client believes it can call and the argument-shape
    /// hash it expects to serialize, so the server can detect signature drift
    /// (Case 4: parameter list changed) without ambiguity.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class KnownMethodEntry
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public string ServiceName { get; set; } = "";
        [Id(1), Key(1), MemoryPackOrder(1)] public string Alias { get; set; } = "";

        /// <summary>
        /// <c>[MetaMethod(Version = N)]</c>. Zero for legacy/unversioned method
        /// declarations. Matched like any other version: exactly, else to the highest version
        /// with the same arguments, as a server patch.
        /// </summary>
        [Id(2), Key(2), MemoryPackOrder(2)] public int Version { get; set; }

        /// <summary>
        /// FNV-1a hash over the canonical parameter-type sequence ("p1,p2,...->R").
        /// Distinct from <c>SignatureHashGenerator.ComputeMethodHash</c> (which also
        /// includes service/method names): this is JUST the shape of the arg tuple
        /// so the server can spot incompatible parameter changes even when the
        /// alias/version pair is unchanged.
        /// </summary>
        [Id(3), Key(3), MemoryPackOrder(3)] public ulong ArgHash { get; set; }

        /// <summary>
        /// Client-side global method index. Stable per client build — assigned by the
        /// client signature codegen in canonical order over all <c>[MetaMethod]</c>
        /// declarations the client knows about. Used as the dispatch key client-side
        /// and as the wire identifier sent in <c>RpcCall.MethodId</c>. The server
        /// translates incoming client ids to its own indices via the per-signature
        /// <c>clientToServer</c> map built in <c>IClientSignatureRegistry.RegisterAsync</c>.
        /// Each <c>(Service, Alias, Version)</c> tuple gets its own index.
        /// </summary>
        [Id(4), Key(4), MemoryPackOrder(4)] public ushort GlobalIndex { get; set; }
    }

    /// <summary>
    /// 0.22.0+ Per-entity capability deltas on top of session-level <see cref="ClientSignatureAnnotated"/>.
    /// Returned by <c>EntityGrain.SubscribeAsync</c> via <c>SubscribeResponse.AugmentedCapabilities</c>.
    /// <para>
    /// Session-level caps describe what's stable per build (method versioning, arg-hash drift).
    /// Per-entity caps describe what's specific to ONE entity's resolved config version —
    /// notably <c>[MetaConfigStructureBoundary]</c> effects that depend on the entity's pinned
    /// config branch (Private/Shared) or the server's <c>CurrentClientVersion</c> resolution
    /// (Global). Two entities of the same state type can sit on different config branches and
    /// produce different per-entity verdicts for the same client.
    /// </para>
    /// <para>
    /// Combines with <see cref="ClientSignatureAnnotated"/> at dispatch / broadcast / gate time —
    /// EntityGrain refcounts these alongside session-level force-patch methods, the client's
    /// generated <c>*ApiClient</c> consults them at the gate for per-entity rejection /
    /// forced-ServerPatch decisions.
    /// </para>
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class EntityAugmentedCapabilities
    {
        /// <summary>Services on this entity the client cannot invoke at all. Per-entity equivalent
        /// of session-level <c>RejectedMethods</c> but at service granularity. The gate throws
        /// <see cref="IncompatibleFeatureException"/> locally when a call's ServiceName hits this
        /// list; server back-stop rejects forged calls that bypassed the gate.</summary>
        [Id(0), Key(0), MemoryPackOrder(0)] public List<string> RejectedServices { get; set; } = new();

        /// <summary>Services on this entity that must execute as ServerPatch. Combined with
        /// session-level <c>ForceServerPatchServices</c>/<c>ForceServerPatchMethods</c> at
        /// dispatch (EntityGrain activates patch tracking) and at broadcast fan-out
        /// (SessionManagerGrain tailors per subscriber).</summary>
        [Id(1), Key(1), MemoryPackOrder(1)] public List<string> ForceServerPatchServices { get; set; } = new();
    }

    /// <summary>
    /// Phase-2 request: client sends its full <see cref="MetaClientSignature"/>
    /// when the server replies to phase-1 with
    /// <c>SessionConnectResponse.NeedsSignatureRegistration = true</c>. The
    /// response carries the freshly-computed capabilities for this signature.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class RegisterClientSignatureRequest
    {
        /// <summary>Session this registration is being attached to.</summary>
        [Id(0), Key(0)] public Guid SessionId { get; set; }

        /// <summary>Full client signature, including every known method.</summary>
        [Id(1), Key(1)] public MetaClientSignature Signature { get; set; } = new();
    }

    /// <summary>
    /// Phase-2 response: the server's annotated verdict for the just-registered signature.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class RegisterClientSignatureResponse
    {
        [Id(0), Key(0)] public bool Success { get; set; }
        [Id(1), Key(1)] public string? Error { get; set; }

        /// <summary>0.24.0+ Annotated form of the registered signature — verdict + id mapping.
        /// Null when the host hasn't wired an <c>IClientSignatureRegistry</c> (no negotiation).</summary>
        [Id(2), Key(2)] public ClientSignatureAnnotated? Annotated { get; set; }
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  Annotated signature. Server computes once per (clientHash, serverHash) pair;
    //  ships verdict + id mapping as flat arrays. Client caches by clientHash;
    //  invalidates on serverHash mismatch.
    // ════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Per-method verdict written into <see cref="ClientSignatureAnnotated.Statuses"/>.
    /// Consulted by <c>CapabilitiesGate</c> on every outgoing RPC.
    /// </summary>
    [GenerateSerializer]
    public enum MethodStatus : byte
    {
        /// <summary>Default — method exists on both sides with matching signature; call proceeds normally.</summary>
        Ok = 0,
        /// <summary>Method body diverged or service config-boundary changed; execute as ServerPatch.</summary>
        ForceServerPatch = 1,
        /// <summary>Method removed / arg-shape mismatch / below MinCompatibleVersion; client must not call.</summary>
        Rejected = 2,
    }

    /// <summary>
    /// Server's verdict + id-mapping shipped to the client. Deterministic output of
    /// <c>(MetaClientSignature.SignatureHash, MetaServerSignature.SignatureHash)</c>.
    /// <para>
    /// <b>Cache key</b> on the client is <see cref="ClientSignatureHash"/>; entry is invalidated
    /// when the server's reported <see cref="ServerSignatureHash"/> diverges from the cached one.
    /// On a steady-state connect (both hashes unchanged), the client supplies its hash, the
    /// server confirms its hash, the cached annotation is reused — phase-2 is skipped entirely.
    /// </para>
    /// <para>
    /// <b>Wire arithmetic</b> on a 1000-method surface: HIT ≈ &lt; 100 B (only hashes on the
    /// wire), MISS ≈ 3 KB (full annotation) cached forever for that hash pair.
    /// </para>
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class ClientSignatureAnnotated
    {
        /// <summary>Identity of the client signature this annotation was computed against.</summary>
        [Id(0), Key(0), MemoryPackOrder(0)] public ulong ClientSignatureHash { get; set; }

        /// <summary>Identity of the server signature this annotation was computed against.
        /// Carried by the entry so the client can detect cache staleness when the server
        /// returns a different hash on a later connect.</summary>
        [Id(1), Key(1), MemoryPackOrder(1)] public ulong ServerSignatureHash { get; set; }

        /// <summary>
        /// server method id → client method id translation. Indexed by
        /// <c>serverMethodId</c> (= server's <c>GlobalIndex</c>); length =
        /// server's highest method id + 1. Value <see cref="UnknownClientMethodId"/>
        /// (0xFFFF) means "client doesn't know this method" — used for
        /// server-only methods or methods the client retired. Client uses this on
        /// inbound broadcasts to translate the server's id into its own dispatch
        /// table id.
        /// </summary>
        [Id(2), Key(2), MemoryPackOrder(2)] public ushort[] ServerToClient { get; set; } = System.Array.Empty<ushort>();

        /// <summary>
        /// Per-method verdict indexed by client method id (= client's
        /// <c>GlobalIndex</c>); length = client's highest method id + 1. Consulted by
        /// <c>CapabilitiesGate</c> at every RPC: O(1) array index replaces the old
        /// <c>HashSet&lt;MethodIdentity&gt;</c> lookup over four parallel lists.
        /// <c>ForceServerPatchServices</c> (service-level) is folded in here per
        /// method at compute time — there is no separate service-level wire flag.
        /// </summary>
        [Id(3), Key(3), MemoryPackOrder(3)] public MethodStatus[] Statuses { get; set; } = System.Array.Empty<MethodStatus>();

        /// <summary>
        /// Server state-type id → client state-type id, indexed by the server's id; length = the
        /// server's state-type count. <see cref="UnknownClientStateTypeId"/> where the client has
        /// no such state type. Applied to every state-type id the server sends (ops, verdicts).
        /// </summary>
        [Id(4), Key(4), MemoryPackOrder(4)] public ushort[] ServerToClientStateTypes { get; set; } = System.Array.Empty<ushort>();

        /// <summary>Sentinel value in <see cref="ServerToClient"/> for "client does not know this server method".</summary>
        public const ushort UnknownClientMethodId = 0xFFFF;

        /// <summary>Sentinel in <see cref="ServerToClientStateTypes"/>, and on the wire for "no state type".</summary>
        public const ushort UnknownClientStateTypeId = 0xFFFF;
    }
}
