using System.Collections.Generic;
using System.Linq;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Session
{
    /// <summary>
    /// Pure compute helpers for <c>[MetaConfigStructureBoundary]</c> evaluation.
    /// Stateless and side-effect-free so the logic is unit-testable independently of any
    /// Orleans grain, DI container, or live entity state.
    /// </summary>
    public static class ConfigBoundaryEvaluator
    {
        /// <summary>
        /// Decide which services on an entity need force-ServerPatch for a specific subscriber.
        /// Open-closed config evolution model: server config classes only ADD fields and mark
        /// old ones deprecated; the class never removes or restructures existing fields.
        /// Consequence — the boundary check is asymmetric:
        /// <list type="bullet">
        ///   <item><b>New client + old config bytes (clientCode &gt;= pinned):</b> client's class
        ///     contains every field the old config had (plus the new deprecated-aware ones).
        ///     Old method bodies still work against the old field subset. <b>No force-patch.</b></item>
        ///   <item><b>Old client + new config bytes (clientCode &lt; boundary &amp;&amp; pinned &gt;= boundary):</b>
        ///     client's class is missing fields the new structure adds; old method bodies
        ///     can't process the new shape. <b>Force-patch this service.</b></item>
        ///   <item><b>Same side of every boundary:</b> no force-patch.</item>
        /// </list>
        /// Formally: a boundary V triggers iff <c>clientCode.Version &lt; V &amp;&amp; pinned.Version &gt;= V</c>.
        /// Returns an empty list when no boundary triggers.
        /// </summary>
        /// <param name="boundaries">All declared structural boundaries (from
        ///   <see cref="MetaServerSignature.ConfigBoundaries"/>).</param>
        /// <param name="methods">All known server methods (from <see cref="MetaServerSignature.Methods"/>).
        ///   Used to map triggered config types back to affected service names.</param>
        /// <param name="pinned">Per config type full name: the entity's pinned/effective version
        ///   (what the server executes under).</param>
        /// <param name="clientCode">Per config type full name: the client's natural version
        ///   (resolved purely from its ClientVersion via <c>[MetaConfigVersion]</c> rules, unclamped
        ///   by the entity's pin).</param>
        /// <param name="triggeredRequirements">When given, receives one
        ///   <c>"{ConfigType} &gt;= {MinConfigVersion}"</c> per triggered boundary.</param>
        /// <remarks>A boundary on a config type missing from either map does not apply — the
        /// entity does not bind that config.</remarks>
        public static List<string> ComputeAffectedServices(
            IReadOnlyList<ConfigBoundaryEntry> boundaries,
            IReadOnlyList<ServerMethodEntry> methods,
            IReadOnlyDictionary<string, MetaConfigVersion> pinned,
            IReadOnlyDictionary<string, MetaConfigVersion> clientCode,
            List<string>? triggeredRequirements = null)
        {
            var result = ComputeAffectedServices(boundaries, methods, pinned, clientCode, out var triggered);
            foreach (var b in triggered) triggeredRequirements?.Add(RequirementOf(b));
            return result;
        }

        internal static string RequirementOf(ConfigBoundaryEntry boundary)
            => $"{boundary.ConfigTypeFullName} >= {boundary.MinConfigVersion}";

        /// <summary>For the server's log: the requirement with the developer's explanation.</summary>
        internal static string Describe(IEnumerable<ConfigBoundaryEntry> boundaries)
            => string.Join("; ", boundaries.Select(b => string.IsNullOrEmpty(b.Reason) ? RequirementOf(b) : $"{RequirementOf(b)} ({b.Reason})"));

        internal static List<string> ComputeAffectedServices(
            IReadOnlyList<ConfigBoundaryEntry> boundaries,
            IReadOnlyList<ServerMethodEntry> methods,
            IReadOnlyDictionary<string, MetaConfigVersion> pinned,
            IReadOnlyDictionary<string, MetaConfigVersion> clientCode,
            out List<ConfigBoundaryEntry> triggered)
        {
            triggered = new List<ConfigBoundaryEntry>();
            var result = new List<string>();
            if (boundaries == null || boundaries.Count == 0) return result;

            HashSet<string>? triggeredConfigs = null;
            foreach (var b in boundaries)
            {
                if (!pinned.TryGetValue(b.ConfigTypeFullName, out var pinnedVersion)
                    || !clientCode.TryGetValue(b.ConfigTypeFullName, out var clientVersion))
                    continue;

                var parts = b.MinConfigVersion.Split('.');
                if (parts.Length < 2) continue;
                if (!int.TryParse(parts[0], out var bMajor) || !int.TryParse(parts[1], out var bMinor)) continue;

                // Asymmetric trigger:
                //   - Client below the boundary (its code doesn't know the new fields).
                //   - Entity at or above the boundary (bytes contain post-boundary content).
                bool clientBelowBoundary =
                    clientVersion.Major < bMajor
                    || (clientVersion.Major == bMajor && clientVersion.Minor < bMinor);
                bool pinnedAtOrAboveBoundary =
                    pinnedVersion.Major > bMajor
                    || (pinnedVersion.Major == bMajor && pinnedVersion.Minor >= bMinor);
                if (!(clientBelowBoundary && pinnedAtOrAboveBoundary)) continue;

                triggeredConfigs ??= new HashSet<string>(System.StringComparer.Ordinal);
                triggeredConfigs.Add(b.ConfigTypeFullName);
                triggered.Add(b);
            }
            if (triggeredConfigs == null) return result;

            // Map triggered config types back to the services binding them — only through methods
            // the generator's PatchTrackingPolicy counts as force-patchable: methods with a body
            // the client executes locally or on broadcast replay (including GenerateClientApi=false
            // and Notification). A service of only Query / ServerReplace / Signal / LocalQuery
            // methods never executes against the new config shape on the client, needs no
            // force-patch, and has no patch-tracked copy to give one — it must not be mistaken for a
            // service that opted out of patch tracking and be rejected.
            var seen = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var m in methods)
            {
                if (m.Mode is not (ExecutionMode.Optimistic or ExecutionMode.Server or ExecutionMode.CrossOptimistic or ExecutionMode.Notification))
                    continue;
                bool binds = false;
                foreach (var t in m.ConfigTypeFullNames)
                    if (triggeredConfigs.Contains(t)) { binds = true; break; }
                if (!binds) continue;
                if (seen.Add(m.ServiceName)) result.Add(m.ServiceName);
            }
            return result;
        }

        /// <summary>
        /// Partition boundary-affected services by whether the server can actually produce a patch
        /// for them. A service is patch-trackable when its <c>{Impl}_PatchTracked</c> copy exists —
        /// surfaced as <see cref="ServerMethodEntry.PatchTrackingAvailable"/> on every method of a
        /// force-patch-able, opted-in service. A boundary that force-patches a service which opted
        /// out (<c>[MetaService(PatchTracking = false)]</c>) has no copy → no diff: such services
        /// land in <paramref name="rejected"/> so the caller can reject the subscription rather than
        /// ship an empty patch or let the old client replay a diverged body.
        /// </summary>
        public static void SplitByPatchTrackability(
            IReadOnlyList<string> affectedServices,
            IReadOnlyList<ServerMethodEntry> methods,
            out List<string> forcePatch,
            out List<string> rejected)
        {
            forcePatch = new List<string>();
            rejected = new List<string>();
            foreach (var svc in affectedServices)
            {
                bool trackable = false;
                foreach (var m in methods)
                {
                    if (m.ServiceName == svc && m.PatchTrackingAvailable) { trackable = true; break; }
                }
                (trackable ? forcePatch : rejected).Add(svc);
            }
        }
    }
}
