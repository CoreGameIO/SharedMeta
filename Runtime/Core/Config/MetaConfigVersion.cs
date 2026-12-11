using System;
using MemoryPack;
using MessagePack;
using Orleans;

namespace SharedMeta.Core
{
    /// <summary>
    /// Version of a MetaConfig — three-component Major.Minor.Patch.
    ///
    /// Semantics:
    ///   Major — schema version: structural change that requires a client update and
    ///           may trigger a [MetaStateVersion] migration on entity activation.
    ///   Minor — feature version: functional change that requires a client update but
    ///           does not change the persisted state schema.
    ///   Patch — content version: config value change that can be delivered at runtime
    ///           without restarting the server or requiring a client update.
    ///
    /// Serialized as VersionTolerant so old two-field data (Major.Minor, Patch=0) is read
    /// back safely after the framework upgrade that introduced Patch.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial struct MetaConfigVersion : IComparable<MetaConfigVersion>, IComparable, IEquatable<MetaConfigVersion>
    {
        // init (not get-only): plain reflection-based JSON deserializers (System.Text.Json's
        // default JsonHubProtocol, which Unity SignalR clients get unless they explicitly opt
        // into AddMetaMessagePackProtocol()) construct via the parameterless struct ctor and set
        // properties by name — they don't know about [SerializationConstructor] (an Orleans-only
        // marker) and won't bind the (major, minor, patch) constructor. With get-only properties
        // that left every deserialized MetaConfigVersion silently at (0,0,0) regardless of what
        // was sent, since there was no setter to write the real value into. MemoryPack/MessagePack
        // are unaffected (they bind by [Id]/[Key] positional index, not JSON name/ctor matching).
        [Id(0), Key(0), MemoryPackOrder(0)] public int Major { get; set; }
        [Id(1), Key(1), MemoryPackOrder(1)] public int Minor { get; set; }
        [Id(2), Key(2), MemoryPackOrder(2)] public int Patch { get; set; }

        [SerializationConstructor]
        public MetaConfigVersion(int major, int minor, int patch = 0)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
        }

        /// <summary>
        /// Strict form for input that names a version to publish or fetch (admin API, download
        /// endpoints): exactly <c>M.m</c> or <c>M.m.p</c> of non-negative integers. <see cref="Parse"/>
        /// is lenient — anything unreadable becomes 0.0.0 — which is right for client app versions
        /// and wrong for "publish this as …".
        /// </summary>
        public static bool TryParse(string? s, out MetaConfigVersion version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s!.Trim().Split('.');
            if (parts.Length < 2 || parts.Length > 3) return false;
            var values = new int[3];
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) return false;
                foreach (var c in parts[i]) if (c < '0' || c > '9') return false;
                if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out values[i]))
                    return false;
            }
            version = new MetaConfigVersion(values[0], values[1], values[2]);
            return true;
        }

        /// <summary>Parse "Major.Minor" or "Major.Minor.Patch". Returns default on failure.</summary>
        public static MetaConfigVersion Parse(string? s)
            => TryParseLenient(s, out var version) ? version : default;

        /// <summary>
        /// The <see cref="Parse"/> rules (an unreadable patch reads as 0, anything after it is
        /// ignored), but reporting failure — so a real 0.0.0 is not mistaken for unreadable input.
        /// </summary>
        public static bool TryParseLenient(string? s, out MetaConfigVersion version)
        {
            version = default;
            if (string.IsNullOrEmpty(s)) return false;
            var parts = s!.Split('.');
            if (parts.Length < 2) return false;
            if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
                return false;
            var patch = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
            version = new MetaConfigVersion(major, minor, patch);
            return true;
        }

        /// <summary>
        /// Canonical 3-component representation <c>"Major.Minor.Patch"</c>. Always includes
        /// the patch component even when it's <c>0</c> — keeps logs / diagnostics unambiguous
        /// (a bare <c>"0.1"</c> in an error message is indistinguishable from a 2-component
        /// short-form, but the framework's version space is always 3 components).
        /// <see cref="Parse"/> still accepts both <c>"M.m"</c> and <c>"M.m.p"</c> input for
        /// backward compatibility with user-typed config strings.
        /// </summary>
        public override string ToString() => $"{Major}.{Minor}.{Patch}";

        /// <summary>
        /// 0.27.0+ Two-component branch key <c>"Major.Minor"</c> — the grouping unit used by
        /// admin UIs (config overview, version pickers) and by <c>[MetaConfigVersion]</c>
        /// branch rules. Equivalent to <c>$"{Major}.{Minor}"</c>; provided as a method
        /// for symmetry with <see cref="ToString"/> and to anchor the convention in one
        /// place so projects don't reinvent it.
        /// </summary>
        public string GetBranchKey() => $"{Major}.{Minor}";

        public bool Equals(MetaConfigVersion other) =>
            Major == other.Major && Minor == other.Minor && Patch == other.Patch;
        public override bool Equals(object? obj) => obj is MetaConfigVersion other && Equals(other);
        public override int GetHashCode() => ((Major * 397) ^ Minor) * 397 ^ Patch;

        public static bool operator ==(MetaConfigVersion left, MetaConfigVersion right) => left.Equals(right);
        public static bool operator !=(MetaConfigVersion left, MetaConfigVersion right) => !left.Equals(right);

        /// <summary>Lexicographic ordering: Major, then Minor, then Patch.</summary>
        public static bool operator <(MetaConfigVersion l, MetaConfigVersion r) =>
            l.Major < r.Major || (l.Major == r.Major && (l.Minor < r.Minor || (l.Minor == r.Minor && l.Patch < r.Patch)));
        public static bool operator >(MetaConfigVersion l, MetaConfigVersion r) => r < l;
        public static bool operator <=(MetaConfigVersion l, MetaConfigVersion r) => !(l > r);
        public static bool operator >=(MetaConfigVersion l, MetaConfigVersion r) => !(l < r);

        /// <summary>
        /// 0.27.0+ <see cref="IComparable{T}"/> impl so <c>Comparer&lt;MetaConfigVersion&gt;.Default</c>
        /// works for LINQ <c>OrderBy</c> / <c>SortedSet</c> / etc. Same lexicographic ordering as the
        /// <c>&lt;</c>/<c>&gt;</c> operators above.
        /// </summary>
        public int CompareTo(MetaConfigVersion other)
        {
            var c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            return Patch.CompareTo(other.Patch);
        }

        /// <summary>Non-generic <see cref="IComparable"/> shim. Throws on a type mismatch as the BCL convention requires.</summary>
        public int CompareTo(object? obj)
        {
            if (obj is null) return 1;
            if (obj is MetaConfigVersion other) return CompareTo(other);
            throw new ArgumentException($"Cannot compare MetaConfigVersion to {obj.GetType().FullName}", nameof(obj));
        }
    }

    /// <summary>
    /// One config type's version on the wire: <see cref="TypeKey"/> = <see cref="ConfigTypeKey.Of(Type)"/>.
    /// </summary>
    /// <remarks>
    /// Config versions travel as a keyed list, never by position: the sender's and the receiver's
    /// config sets may differ (another service on the same state, a newer build with an added or
    /// reordered <c>[ServiceConfig]</c>), and a positional list then silently hands one config the
    /// version of another. Unknown keys are ignored by the receiver.
    /// </remarks>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial struct ConfigVersionEntry : IEquatable<ConfigVersionEntry>
    {
        // Settable for the same reason as MetaConfigVersion: reflection-based JSON binders.
        [Id(0), Key(0), MemoryPackOrder(0)] public ulong TypeKey { get; set; }
        [Id(1), Key(1), MemoryPackOrder(1)] public MetaConfigVersion Version { get; set; }

        [SerializationConstructor]
        public ConfigVersionEntry(ulong typeKey, MetaConfigVersion version)
        {
            TypeKey = typeKey;
            Version = version;
        }

        public static ConfigVersionEntry For(Type configType, MetaConfigVersion version)
            => new ConfigVersionEntry(ConfigTypeKey.Of(configType), version);

        public bool Equals(ConfigVersionEntry other) => TypeKey == other.TypeKey && Version == other.Version;
        public override bool Equals(object? obj) => obj is ConfigVersionEntry other && Equals(other);
        public override int GetHashCode() => TypeKey.GetHashCode() * 397 ^ Version.GetHashCode();
        public override string ToString() => $"{TypeKey:X16}@{Version}";
    }

    /// <summary>
    /// Stable wire identity of a config type: FNV-1a 64 over <see cref="Type.FullName"/>.
    /// </summary>
    /// <remarks>
    /// Computed from the runtime <see cref="Type"/> on both sides — never from generated text,
    /// since compile-time and reflection spell nested types differently (<c>.</c> vs <c>+</c>).
    /// </remarks>
    public static class ConfigTypeKey
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, ulong> Cache = new();

        public static ulong Of(Type configType) => Cache.GetOrAdd(configType, t => Hash(t.FullName ?? t.Name));

        public static ulong Of<TConfig>() => Holder<TConfig>.Key;

        /// <summary>The version recorded for <paramref name="configType"/>, or null when the list has none.</summary>
        public static MetaConfigVersion? Find(System.Collections.Generic.IReadOnlyList<ConfigVersionEntry>? entries, Type configType)
        {
            if (entries == null || entries.Count == 0) return null;
            var key = Of(configType);
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].TypeKey == key) return entries[i].Version;
            return null;
        }

        private static class Holder<TConfig>
        {
            public static readonly ulong Key = Of(typeof(TConfig));
        }

        private static ulong Hash(string text)
        {
            ulong hash = 0xcbf29ce484222325;
            foreach (var c in text)
            {
                hash ^= c;
                hash *= 0x00000100000001B3;
            }
            return hash;
        }
    }
}
