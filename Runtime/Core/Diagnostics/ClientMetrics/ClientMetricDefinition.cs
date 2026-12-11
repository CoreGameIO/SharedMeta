using System;
using System.Collections.Generic;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>Kind of a client-reported metric.</summary>
    public enum ClientMetricKind
    {
        /// <summary>Counts per fixed bucket plus a sum; merged across clients by addition.</summary>
        Histogram = 0,

        /// <summary>A monotonic count.</summary>
        Counter = 1,
    }

    /// <summary>
    /// One tag of a client metric and the values it may take. Client strings become metric labels
    /// only through this: a value outside <see cref="AllowedValues"/>, or past <see cref="MaxValues"/>
    /// distinct values, is folded into <see cref="Other"/>.
    /// </summary>
    public sealed class ClientMetricTag
    {
        /// <summary>Value every out-of-policy tag value is folded into.</summary>
        public const string Other = "_other";

        /// <summary>Longest tag value kept; longer values are folded.</summary>
        public const int MaxValueLength = 64;

        private ClientMetricTag(string key, string[]? allowedValues, int maxValues)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Tag key is empty.", nameof(key));
            Key = key;
            AllowedValues = allowedValues;
            MaxValues = maxValues;
        }

        public string Key { get; }

        /// <summary>The closed set of values, or null when any value is accepted up to <see cref="MaxValues"/>.</summary>
        public IReadOnlyList<string>? AllowedValues { get; }

        /// <summary>Distinct values kept per tag when <see cref="AllowedValues"/> is null.</summary>
        public int MaxValues { get; }

        /// <summary>Any value, the first <paramref name="maxValues"/> distinct ones kept.</summary>
        public static ClientMetricTag Free(string key, int maxValues = 32)
        {
            if (maxValues < 1) throw new ArgumentOutOfRangeException(nameof(maxValues));
            return new ClientMetricTag(key, null, maxValues);
        }

        /// <summary>Exactly these values.</summary>
        public static ClientMetricTag OneOf(string key, params string[] values)
        {
            if (values == null || values.Length == 0) throw new ArgumentException("No values.", nameof(values));
            return new ClientMetricTag(key, (string[])values.Clone(), values.Length);
        }

        /// <summary>True when <paramref name="value"/> is in <see cref="AllowedValues"/> (always true for a free tag).</summary>
        public bool IsAllowed(string value)
        {
            if (AllowedValues == null) return true;
            foreach (var v in AllowedValues)
                if (string.Equals(v, value, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>
        /// True when <paramref name="value"/> has a control character. Such values are folded: they
        /// make unreadable labels and could forge series keys joined by a separator character.
        /// </summary>
        public static bool HasControlChars(string value)
        {
            foreach (var c in value)
                if (char.IsControl(c)) return true;
            return false;
        }
    }

    /// <summary>
    /// Declaration of a metric clients report. Declared once in code both sides reference: the
    /// server registers it as allowed (<c>AddMetaClientMetrics</c>), the client records into it.
    /// The server drops anything not declared, so this is also the allowlist.
    /// </summary>
    public sealed class ClientMetricDefinition
    {
        /// <summary>Most tags a metric may have.</summary>
        public const int MaxTags = 4;

        /// <summary>Tag keys the server adds itself; a definition may not use them.</summary>
        public static readonly IReadOnlyList<string> ReservedTagKeys = new[] { "platform", "client_version", "le", "mode" };

        private readonly ClientMetricTag[] _tags;

        public ClientMetricDefinition(string name, ClientMetricKind kind, double[]? bounds, params ClientMetricTag[] tags)
        {
            ValidateName(name);
            Name = name;
            Kind = kind;
            if (kind == ClientMetricKind.Histogram)
            {
                ClientMetricBuckets.Validate(bounds!, name);
                Bounds = (double[])bounds!.Clone();
                BoundsHash = ClientMetricBuckets.BoundsHash(Bounds);
            }
            else if (bounds != null)
            {
                throw new ArgumentException($"Client metric '{name}': a counter has no bounds.", nameof(bounds));
            }

            _tags = tags ?? Array.Empty<ClientMetricTag>();
            if (_tags.Length > MaxTags)
                throw new ArgumentException($"Client metric '{name}': {_tags.Length} tags, at most {MaxTags}.", nameof(tags));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in _tags)
            {
                if (t == null) throw new ArgumentException($"Client metric '{name}': null tag.", nameof(tags));
                if (!seen.Add(t.Key))
                    throw new ArgumentException($"Client metric '{name}': tag '{t.Key}' declared twice.", nameof(tags));
                foreach (var reserved in ReservedTagKeys)
                    if (t.Key == reserved)
                        throw new ArgumentException($"Client metric '{name}': tag '{t.Key}' is reserved.", nameof(tags));
            }
        }

        public static ClientMetricDefinition Histogram(string name, double[] bounds, params ClientMetricTag[] tags)
            => new ClientMetricDefinition(name, ClientMetricKind.Histogram, bounds, tags);

        public static ClientMetricDefinition Counter(string name, params ClientMetricTag[] tags)
            => new ClientMetricDefinition(name, ClientMetricKind.Counter, null, tags);

        /// <summary>Metric name, lower-case dotted (<c>game.fps</c>).</summary>
        public string Name { get; }

        public ClientMetricKind Kind { get; }

        /// <summary>Histogram bucket bounds; null for a counter.</summary>
        public double[]? Bounds { get; }

        /// <summary><see cref="ClientMetricBuckets.BoundsHash"/> of <see cref="Bounds"/>; 0 for a counter.</summary>
        public uint BoundsHash { get; }

        /// <summary>Tags in wire order: a series sends its values in this order.</summary>
        public IReadOnlyList<ClientMetricTag> Tags => _tags;

        /// <summary>
        /// The metric has <c>service</c> and <c>method</c> tags naming a meta method. The server
        /// resolves them through its own method table: methods without their own metric series fold
        /// into <c>_other</c>, unknown names into <c>_unknown</c>, and the method's mode is added.
        /// </summary>
        public bool PerMethod
        {
            get => _perMethod;
            init
            {
                if (value && (TagIndex("service") < 0 || TagIndex("method") < 0))
                    throw new ArgumentException($"Client metric '{Name}': PerMethod needs 'service' and 'method' tags.");
                _perMethod = value;
            }
        }

        private readonly bool _perMethod;

        /// <summary>The server adds <c>platform</c> and <c>client_version</c> on export.</summary>
        public bool SegmentByClient { get; init; }

        /// <summary>Accepted from clients that have not logged in (connect problems happen before a token exists).</summary>
        public bool AllowAnonymous { get; init; }

        /// <summary>Unit, for export metadata (<c>ms</c>, <c>{frame}</c>).</summary>
        public string? Unit { get; init; }

        public string? Description { get; init; }

        /// <summary>Index of the tag named <paramref name="key"/>, or -1.</summary>
        public int TagIndex(string key)
        {
            for (int i = 0; i < _tags.Length; i++)
                if (_tags[i].Key == key) return i;
            return -1;
        }

        private static void ValidateName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64)
                throw new ArgumentException($"Client metric name '{name}' must be 1–64 characters.", nameof(name));
            foreach (var c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_';
                if (!ok)
                    throw new ArgumentException($"Client metric name '{name}': only a–z, 0–9, '.', '_' are allowed.", nameof(name));
            }
        }
    }
}
