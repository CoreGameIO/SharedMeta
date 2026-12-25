using System;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>Client metrics the framework records and every <c>AddMetaClientMetrics</c> server accepts.</summary>
    public static class SharedMetaClientMetricDefinitions
    {
        public const string OpRpc = "rpc";
        public const string OpQuery = "query";
        public const string OpSignal = "signal";

        public const string ConnectCold = "cold";
        public const string ConnectReconnect = "reconnect";
        public const string ConnectSuccess = "success";
        public const string ConnectFailed = "failed";

        /// <summary>
        /// Round trip of an RPC or Query as the client saw it (send → server → reply). Rate is the
        /// count of this histogram. The server folds <c>service</c> / <c>method</c> through its method table.
        /// </summary>
        public static readonly ClientMetricDefinition CallDuration = new ClientMetricDefinition(
            "sharedmeta.client.call.duration", ClientMetricKind.Histogram, ClientMetricBuckets.LatencyMs,
            ClientMetricTag.OneOf("op", OpRpc, OpQuery),
            ClientMetricTag.Free("service", 256),
            ClientMetricTag.Free("method", 1024),
            ClientMetricTag.OneOf("result", MetaCallResults.Success, MetaCallResults.Error))
        {
            PerMethod = true,
            Unit = "ms",
            Description = "RPC / Query round trip observed on clients",
        };

        /// <summary>Signals sent (fire-and-forget: no round trip to time).</summary>
        public static readonly ClientMetricDefinition SignalCount = new ClientMetricDefinition(
            "sharedmeta.client.signal.count", ClientMetricKind.Counter, null,
            ClientMetricTag.Free("service", 256),
            ClientMetricTag.Free("method", 1024))
        {
            PerMethod = true,
            Unit = "{signal}",
            Description = "Signals sent by clients",
        };

        /// <summary>Failed calls by kind — per platform and version, not per method.</summary>
        public static readonly ClientMetricDefinition CallErrors = new ClientMetricDefinition(
            "sharedmeta.client.call.errors", ClientMetricKind.Counter, null,
            ClientMetricTag.OneOf("op", OpRpc, OpQuery, OpSignal),
            ClientMetricTag.OneOf("error_kind",
                MetaCallErrorKinds.Rejected, MetaCallErrorKinds.PermissionDenied, MetaCallErrorKinds.NotSubscribed,
                MetaCallErrorKinds.SessionNotConnected, MetaCallErrorKinds.SessionSuperseded,
                MetaCallErrorKinds.BadRequest, MetaCallErrorKinds.Exception, MetaCallErrorKinds.ProviderError))
        {
            SegmentByClient = true,
            Unit = "{error}",
            Description = "Failed client calls",
        };

        /// <summary>Transport connect + session handshake, cold start or background reconnect.</summary>
        public static readonly ClientMetricDefinition ConnectDuration = new ClientMetricDefinition(
            "sharedmeta.client.connect.duration", ClientMetricKind.Histogram, ClientMetricBuckets.LatencyMs,
            ClientMetricTag.OneOf("kind", ConnectCold, ConnectReconnect),
            ClientMetricTag.OneOf("result", ConnectSuccess, ConnectFailed))
        {
            SegmentByClient = true,
            AllowAnonymous = true,
            Unit = "ms",
            Description = "Client connect duration",
        };

        /// <summary>Connection state transitions seen by the client.</summary>
        public static readonly ClientMetricDefinition ConnectionTransition = new ClientMetricDefinition(
            "sharedmeta.client.connection.transition", ClientMetricKind.Counter, null,
            ClientMetricTag.OneOf("from", ConnectionStates()),
            ClientMetricTag.OneOf("to", ConnectionStates()))
        {
            SegmentByClient = true,
            AllowAnonymous = true,
            Unit = "{transition}",
            Description = "Client connection state transitions",
        };

        /// <summary>Desyncs detected by client-side validation.</summary>
        public static readonly ClientMetricDefinition Desync = new ClientMetricDefinition(
            "sharedmeta.client.desync", ClientMetricKind.Counter, null,
            ClientMetricTag.OneOf("kind", "result", "patch_crc", "optimistic_random", "named_random"))
        {
            SegmentByClient = true,
            Unit = "{desync}",
            Description = "Desyncs detected on clients",
        };

        /// <summary>
        /// How long a server broadcast waited on the client before it was applied — mostly the game
        /// loop's pump interval, so it splits by platform and version. Measured on the client's own
        /// clock: server and client clocks never meet in it.
        /// </summary>
        public static readonly ClientMetricDefinition BroadcastQueueDelay = new ClientMetricDefinition(
            "sharedmeta.client.broadcast.queue_delay", ClientMetricKind.Histogram, ClientMetricBuckets.LatencyMs)
        {
            SegmentByClient = true,
            Unit = "ms",
            Description = "Time a server broadcast waited on clients before it was applied",
        };

        /// <summary>All built-ins, in a stable order.</summary>
        public static ClientMetricDefinition[] All => new[]
        {
            CallDuration, SignalCount, CallErrors, ConnectDuration, ConnectionTransition, Desync, BroadcastQueueDelay,
        };

        private static string[] ConnectionStates()
            => new[] { "disconnected", "connecting", "connected", "reconnecting", "reconnected", "waiting_for_network", "failed" };
    }

    /// <summary>Normalization of the client-identifying labels, shared by client and server.</summary>
    public static class ClientMetricLabels
    {
        public const string Unknown = "unknown";

        /// <summary>A known value past a per-host limit (e.g. too many client versions).</summary>
        public const string Other = "other";

        public const string Ios = "ios";
        public const string Android = "android";
        public const string Windows = "windows";
        public const string MacOs = "macos";
        public const string Linux = "linux";
        public const string WebGl = "webgl";
        public const string Console = "console";
        public const string OtherPlatform = Other;

        /// <summary>
        /// Platform name → one of a closed set. Accepts the framework's own names and Unity
        /// <c>RuntimePlatform</c> names (<c>IPhonePlayer</c>, <c>WindowsEditor</c>, <c>PS5</c> …).
        /// </summary>
        public static string NormalizePlatform(string? platform)
        {
            if (string.IsNullOrEmpty(platform)) return Unknown;
            var p = platform!.Trim().ToLowerInvariant();
            if (p == Ios || p.StartsWith("iphone", StringComparison.Ordinal) || p == "ipados" || p == "tvos") return Ios;
            if (p.StartsWith("android", StringComparison.Ordinal)) return Android;
            if (p.StartsWith("windows", StringComparison.Ordinal) || p == "win" || p == "uwp" || p == "wsaplayer") return Windows;
            if (p == MacOs || p.StartsWith("osx", StringComparison.Ordinal) || p == "mac") return MacOs;
            if (p.StartsWith("linux", StringComparison.Ordinal)) return Linux;
            if (p.StartsWith("webgl", StringComparison.Ordinal) || p == "web" || p == "browser") return WebGl;
            if (p == Console || p.StartsWith("ps", StringComparison.Ordinal) || p.StartsWith("xbox", StringComparison.Ordinal)
                || p.StartsWith("gamecore", StringComparison.Ordinal) || p == "switch") return Console;
            return OtherPlatform;
        }

        /// <summary><c>"1.4.3-beta"</c> → <c>"1.4"</c>; anything without a leading <c>major.minor</c> → <see cref="Unknown"/>.</summary>
        public static string NormalizeVersion(string? version)
        {
            if (string.IsNullOrEmpty(version)) return Unknown;
            var v = version!.Trim();
            int i = 0;
            if (i < v.Length && (v[i] == 'v' || v[i] == 'V')) i++;
            int majorStart = i;
            while (i < v.Length && IsAsciiDigit(v[i])) i++;
            int majorLen = i - majorStart;
            if (majorLen == 0 || majorLen > 6 || i >= v.Length || v[i] != '.') return Unknown;
            i++;
            int minorStart = i;
            while (i < v.Length && IsAsciiDigit(v[i])) i++;
            int minorLen = i - minorStart;
            if (minorLen == 0 || minorLen > 6) return Unknown;
            return int.Parse(v.Substring(majorStart, majorLen), System.Globalization.CultureInfo.InvariantCulture)
                   + "." + int.Parse(v.Substring(minorStart, minorLen), System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';
    }
}
