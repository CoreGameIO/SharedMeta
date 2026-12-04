using System;
using System.Collections.Generic;
using System.Linq;

namespace SharedMeta.Core
{
    /// <summary>
    /// Declares a mapping from client app version range to a config version range on a
    /// <c>[MetaConfig]</c> class. Several attributes may be declared; their order does not matter.
    ///
    /// Pattern grammar:
    ///
    ///   Client components:  "N"   = exactly N
    ///                       "N+"  = N or higher
    ///                       "x" / "*" = any; an omitted component is "any" too ("1.2" = "1.2.*")
    ///
    ///   Config components:  "N"   = exactly N; an omitted component is 0 ("1.2" = "1.2.0")
    ///                       "x"   = the client's value in that position
    ///                       "*"   = (patch only) the latest published patch of the branch
    ///                       "N+"  = (patch only) the latest published patch, at least N
    ///
    /// Examples:
    ///   [MetaConfigVersion(Client = "1.x.*",   Config = "1.x.*")]
    ///     → client 1.3.7 gets config branch 1.3, latest available patch
    ///
    ///   [MetaConfigVersion(Client = "1.4.3",   Config = "1.4.17+")]
    ///     → client exactly 1.4.3 gets config ≥ 1.4.17, latest available
    ///
    ///   [MetaConfigVersion(Client = "2.2+.*",  Config = "2.2.*")]
    ///     → clients 2.2.*, 2.3.*, … all get config branch 2.2, latest available patch
    ///
    /// When several rules match, the most specific Client pattern wins, compared position by
    /// position from Major: exact literal > range (N+, a higher N first) > any. Two rules with
    /// the same Client pattern are a declaration error. A malformed pattern throws
    /// <see cref="FormatException"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public class MetaConfigVersionAttribute : Attribute
    {
        /// <summary>Client version pattern, e.g. "1.x.*" or "2.2+.*".</summary>
        public string Client { get; set; } = "";

        /// <summary>
        /// Config version pattern, e.g. "1.x.*" (latest patch in client branch) or "1.4.17+"
        /// (specific minimum patch, pick latest available).
        /// </summary>
        public string Config { get; set; } = "";

        // Two equivalent calling forms:
        //   [MetaConfigVersion("1.x.*", "1.x.*")]
        //   [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
        public MetaConfigVersionAttribute() { }

        public MetaConfigVersionAttribute(string client, string config)
        {
            Client = client;
            Config = config;
        }
    }

    // ─── Pattern model ──────────────────────────────────────────────────────────

    /// <summary>Kind of a single component in a version pattern.</summary>
    internal enum PatternComponentKind
    {
        Literal,    // exact int
        Capture,    // client: any value; config: the client's value in that position
        RangePlus,  // client: N or higher; config patch: latest published, at least N
        Latest,     // config patch "*": latest published
    }

    internal readonly struct PatternComponent : IEquatable<PatternComponent>
    {
        public readonly PatternComponentKind Kind;
        public readonly int Value; // Literal value or RangePlus minimum

        private PatternComponent(PatternComponentKind kind, int value) { Kind = kind; Value = value; }

        public static PatternComponent Literal(int v) => new PatternComponent(PatternComponentKind.Literal, v);
        public static PatternComponent Capture()      => new PatternComponent(PatternComponentKind.Capture, 0);
        public static PatternComponent RangePlus(int min) => new PatternComponent(PatternComponentKind.RangePlus, min);
        public static PatternComponent Latest()       => new PatternComponent(PatternComponentKind.Latest, 0);

        /// <summary>Rank within one position: literal > range > any.</summary>
        public int Rank => Kind switch
        {
            PatternComponentKind.Literal   => 2,
            PatternComponentKind.RangePlus => 1,
            _                              => 0,
        };

        public bool Equals(PatternComponent other) => Kind == other.Kind && Value == other.Value;
        public override bool Equals(object? obj) => obj is PatternComponent other && Equals(other);
        public override int GetHashCode() => ((int)Kind * 397) ^ Value;

        public override string ToString() => Kind switch
        {
            PatternComponentKind.Literal   => Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PatternComponentKind.RangePlus => Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "+",
            PatternComponentKind.Latest    => "*",
            _                              => "x",
        };

        public static PatternComponent ParseClient(string s, string pattern)
        {
            if (s == "x" || s == "*") return Capture();
            if (TryParseRange(s, out var min)) return RangePlus(min);
            if (TryParseNumber(s, out var lit)) return Literal(lit);
            throw Malformed("Client", pattern, s);
        }

        public static PatternComponent ParseConfig(string s, string pattern, int position)
        {
            if (s == "x") return Capture();
            if (TryParseNumber(s, out var lit)) return Literal(lit);
            if (position == 2)
            {
                if (s == "*") return Latest();
                if (TryParseRange(s, out var min)) return RangePlus(min);
            }
            throw Malformed("Config", pattern, s);
        }

        private static bool TryParseNumber(string s, out int value)
            => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);

        private static bool TryParseRange(string s, out int min)
        {
            min = 0;
            return s.Length > 1 && s[s.Length - 1] == '+' && TryParseNumber(s.Substring(0, s.Length - 1), out min);
        }

        private static FormatException Malformed(string side, string pattern, string component)
            => new FormatException(
                $"[MetaConfigVersion] {side} pattern '{pattern}': component '{component}' is not valid there. " +
                (side == "Client"
                    ? "Use N, N+, x or *."
                    : "Use N or x; the patch may also be * (latest) or N+ (latest, at least N)."));
    }

    // ─── Single rule ────────────────────────────────────────────────────────────

    /// <summary>
    /// A parsed <see cref="MetaConfigVersionAttribute"/> rule. Immutable; created once at
    /// startup by <see cref="MetaConfigVersionResolver"/>.
    /// </summary>
    internal sealed class ConfigVersionRule
    {
        public readonly PatternComponent[] ClientParts;  // [major, minor, patch]
        public readonly PatternComponent[] ConfigParts;  // [major, minor, patch]
        public readonly string RawClient;
        public readonly string RawConfig;

        public ConfigVersionRule(string client, string config)
        {
            RawClient = client;
            RawConfig  = config;
            ClientParts = ParseTriple(client, "Client", (s, i) => PatternComponent.ParseClient(s, client), PatternComponent.Capture());
            ConfigParts = ParseTriple(config, "Config", (s, i) => PatternComponent.ParseConfig(s, config, i), PatternComponent.Literal(0));
        }

        private static PatternComponent[] ParseTriple(
            string pattern, string side,
            Func<string, int, PatternComponent> parseComponent,
            PatternComponent omitted)
        {
            var parts = (pattern ?? "").Split('.');
            if (string.IsNullOrWhiteSpace(pattern) || parts.Length > 3)
                throw new FormatException($"[MetaConfigVersion] {side} pattern '{pattern}' must have one to three dot-separated components.");
            var result = new PatternComponent[3];
            for (int i = 0; i < 3; i++)
                result[i] = i < parts.Length ? parseComponent(parts[i].Trim(), i) : omitted;
            return result;
        }

        /// <summary>
        /// Orders rules by how specifically their Client pattern names a version: position by
        /// position from Major, a literal before a range before "any", a higher range minimum
        /// first. Positive when this rule is more specific than <paramref name="other"/>.
        /// </summary>
        public int CompareSpecificity(ConfigVersionRule other)
        {
            for (int i = 0; i < 3; i++)
            {
                var a = ClientParts[i];
                var b = other.ClientParts[i];
                if (a.Rank != b.Rank) return a.Rank.CompareTo(b.Rank);
                if (a.Kind == PatternComponentKind.RangePlus && a.Value != b.Value) return a.Value.CompareTo(b.Value);
            }
            return 0;
        }

        /// <summary>The Client pattern with omitted components filled in, for duplicate detection.</summary>
        public string NormalizedClient => string.Join(".", ClientParts.Select(p => p.ToString()));

        /// <summary>
        /// Try to match <paramref name="clientVersion"/> against this rule's Client pattern.
        /// Returns true and populates <paramref name="captures"/> (indexed by position) on match.
        /// </summary>
        public bool TryMatch(MetaConfigVersion clientVersion, out int[] captures)
        {
            var cv = new[] { clientVersion.Major, clientVersion.Minor, clientVersion.Patch };
            captures = cv;

            for (int i = 0; i < 3; i++)
            {
                var comp = ClientParts[i];
                switch (comp.Kind)
                {
                    case PatternComponentKind.Literal:
                        if (cv[i] != comp.Value) return false;
                        break;
                    case PatternComponentKind.RangePlus:
                        if (cv[i] < comp.Value) return false;
                        break;
                }
            }
            return true;
        }

        /// <summary>The config version request for a matched client.</summary>
        public ConfigVersionRequest ResolveConfigRequest(int[] captures)
        {
            int Get(PatternComponent comp, int capturedValue)
                => comp.Kind == PatternComponentKind.Capture ? capturedValue : comp.Value;

            var patch = ConfigParts[2];
            bool patchIsLatest = patch.Kind is PatternComponentKind.Latest or PatternComponentKind.RangePlus;
            return new ConfigVersionRequest(
                Get(ConfigParts[0], captures[0]),
                Get(ConfigParts[1], captures[1]),
                patch.Kind == PatternComponentKind.Latest ? 0 : Get(patch, captures[2]),
                patchIsLatest);
        }
    }

    // ─── Resolver ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Runtime resolver that evaluates <see cref="MetaConfigVersionAttribute"/> rules declared
    /// on a config class to map a connecting client's app version to the correct config version.
    /// </summary>
    public sealed class MetaConfigVersionResolver
    {
        private readonly List<ConfigVersionRule> _rules;

        /// <exception cref="FormatException">A pattern is malformed.</exception>
        /// <exception cref="InvalidOperationException">Two rules declare the same Client pattern.</exception>
        public MetaConfigVersionResolver(IEnumerable<MetaConfigVersionAttribute> attributes)
        {
            var rules = attributes.Select(a => new ConfigVersionRule(a.Client, a.Config)).ToList();

            // A client matching two rules of equal specificity would get whichever came first —
            // and attribute order is not guaranteed by reflection. Equal specificity with an
            // overlap means the very same Client pattern (differing literals never both match).
            var duplicate = rules.GroupBy(r => r.NormalizedClient).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                throw new InvalidOperationException(
                    $"[MetaConfigVersion] Client pattern '{duplicate.Key}' is declared by more than one rule " +
                    $"({string.Join(", ", duplicate.Select(r => $"'{r.RawClient}' → '{r.RawConfig}'"))}); " +
                    "a client matching it would get an arbitrary one.");

            rules.Sort((a, b) => b.CompareSpecificity(a)); // most specific first
            _rules = rules;
        }

        /// <summary>
        /// Create a resolver from all <see cref="MetaConfigVersionAttribute"/>s declared on
        /// <typeparamref name="TConfig"/>. Returns null if no attributes are declared.
        /// </summary>
        public static MetaConfigVersionResolver? ForType<TConfig>()
            => ForType(typeof(TConfig));

        public static MetaConfigVersionResolver? ForType(Type configType)
        {
            var attrs = (MetaConfigVersionAttribute[])configType
                .GetCustomAttributes(typeof(MetaConfigVersionAttribute), inherit: false);
            if (attrs.Length == 0) return null;
            return new MetaConfigVersionResolver(attrs);
        }

        /// <summary>
        /// Resolve the config version request for a given client app version: which config
        /// branch, and which patch (exact, or the latest one at least <see cref="ConfigVersionRequest.PatchMin"/>).
        /// Returns null when the client version does not parse or no rule matches.
        /// </summary>
        public ConfigVersionRequest? Resolve(string? clientAppVersion)
        {
            if (!MetaConfigVersion.TryParseLenient(clientAppVersion, out var cv)) return null;

            foreach (var rule in _rules)
            {
                if (rule.TryMatch(cv, out var captures))
                    return rule.ResolveConfigRequest(captures);
            }
            return null;
        }
    }

    /// <summary>
    /// Describes which config version branch to fetch for a specific client app version.
    /// Produced by <see cref="MetaConfigVersionResolver.Resolve"/>.
    /// </summary>
    public sealed class ConfigVersionRequest
    {
        /// <summary>Required config Major.</summary>
        public int Major { get; }
        /// <summary>Required config Minor.</summary>
        public int Minor { get; }
        /// <summary>
        /// The exact patch, or — when <see cref="PatchIsLatest"/> — the lowest acceptable one
        /// (0 for "*").
        /// </summary>
        public int PatchMin { get; }
        /// <summary>
        /// True when the pattern asks for the latest published patch ("*" or "N+") — resolved via
        /// <c>IMetaConfigProvider.ResolveLatestMatching</c>.
        /// </summary>
        public bool PatchIsLatest { get; }

        public ConfigVersionRequest(int major, int minor, int patchMin, bool patchIsLatest)
        {
            Major        = major;
            Minor        = minor;
            PatchMin     = patchMin;
            PatchIsLatest = patchIsLatest;
        }

        public override string ToString() =>
            !PatchIsLatest ? $"{Major}.{Minor}.{PatchMin}"
            : PatchMin > 0 ? $"{Major}.{Minor}.{PatchMin}+"
            : $"{Major}.{Minor}.latest";
    }
}
