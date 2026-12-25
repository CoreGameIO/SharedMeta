using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Server.Core.Transport
{
    /// <summary>
    /// Per-silo cache and validator for the cluster-wide client-version gate.
    /// Registered as a singleton by AddMetaServices() / ConfigureMeta(). Holds the server's own
    /// version plus the effective minimum client version, refreshed from <see cref="IVersionPolicyGrain"/>
    /// every <see cref="CacheTtl"/> seconds so admin changes propagate without a silo restart.
    ///
    /// Call <see cref="ValidateAsync"/> from the connect path — it transparently refreshes the
    /// cache and returns a result object containing both the verdict and the data needed for
    /// the connect response (server version, bounds, optional error).
    ///
    /// Precedence (highest → lowest):
    ///   1. Grain override — set through <see cref="IVersionPolicyGrain"/>.
    ///   2. Static config — <see cref="MetaTransportOptions"/> (set at startup).
    ///
    /// Setting the grain value to null clears the override and falls back to static config. A bound
    /// that cannot be read bounds nobody: a mistyped setting must not lock every player out. It is
    /// logged as a warning, and an unreadable override leaves the static bound in force.
    /// </summary>
    public class ClientVersionPolicy
    {
        /// <summary>How long a grain-fetched value is considered fresh. Default: 60 seconds.</summary>
        public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

        /// <summary>How long this instance keeps what it read from the grain. <see cref="CacheTtl"/> unless set.</summary>
        public TimeSpan RefreshInterval { get; init; } = CacheTtl;

        private readonly IGrainFactory? _grainFactory;
        private readonly ILogger _logger;
        private readonly string? _staticMinClientVersion;
        private readonly string? _staticMaxClientVersion;
        private volatile string? _grainMinClientVersion;
        private volatile string? _grainMaxClientVersion;
        private long _cacheExpiryTicks;

        /// <summary>
        /// The server's current version (e.g. "1.3.0").
        /// Set once at startup — cannot change without a server restart.
        /// Sent to clients in every <c>SessionConnectResponse</c>.
        /// </summary>
        public string? ServerVersion { get; }

        /// <summary>The currently effective minimum client version.</summary>
        public string? MinClientVersion => _grainMinClientVersion ?? _staticMinClientVersion;

        /// <summary>
        /// The currently effective maximum client version. Clients with a version strictly above
        /// this are rejected with "client too new for this server."
        /// Null = no upper bound.
        /// </summary>
        public string? MaxClientVersion => _grainMaxClientVersion ?? _staticMaxClientVersion;

        public ClientVersionPolicy(
            string? serverVersion = null,
            string? minClientVersion = null,
            string? maxClientVersion = null,
            IGrainFactory? grainFactory = null,
            ILogger<ClientVersionPolicy>? logger = null)
        {
            ServerVersion = serverVersion;
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            _staticMinClientVersion = ReadableMin(minClientVersion, "MetaTransportOptions.MinClientVersion");
            _staticMaxClientVersion = ReadableMax(maxClientVersion, "MetaTransportOptions.MaxClientVersion");
            _grainFactory = grainFactory;
            // Start expired so the first ValidateAsync always fetches from the grain.
            Interlocked.Exchange(ref _cacheExpiryTicks, 0L);
        }

        /// <summary>
        /// Refreshes the grain cache when stale and validates the supplied client version against
        /// the effective min/max versions. Returns a result struct containing both the verdict
        /// and the version metadata that the caller needs to put in the connect response.
        /// </summary>
        public async Task<ClientVersionValidationResult> ValidateAsync(string? clientVersion)
        {
            await RefreshIfStaleAsync();

            var serverVersion    = ServerVersion;
            var minClientVersion = MinClientVersion;
            var maxClientVersion = MaxClientVersion;
            var error = Validate(clientVersion, minClientVersion, maxClientVersion);

            return new ClientVersionValidationResult(serverVersion, minClientVersion, maxClientVersion, error);
        }

        /// <summary>
        /// The version is below the effective minimum: no client of it is let in any more. False for a
        /// version that cannot be read. One given as <c>Major.Minor</c> is compared by these two only.
        /// </summary>
        public async Task<bool> IsRetiredAsync(string? clientVersion)
        {
            if (!MetaConfigVersion.TryParseLenient(clientVersion, out var version)) return false;
            await RefreshIfStaleAsync();
            if (!ClientVersionBound.TryReadMin(MinClientVersion, out var min)) return false;
            if (clientVersion!.Split('.').Length < 3) min = new MetaConfigVersion(min.Major, min.Minor);
            return version < min;
        }

        private async Task RefreshIfStaleAsync()
        {
            if (_grainFactory == null) return;
            if (DateTime.UtcNow.Ticks <= Interlocked.Read(ref _cacheExpiryTicks)) return;

            try
            {
                var grain = _grainFactory.GetGrain<IVersionPolicyGrain>("global");
                _grainMinClientVersion = ReadableMin(await grain.GetMinClientVersionAsync(), "the stored minimum");
                _grainMaxClientVersion = ReadableMax(await grain.GetMaxClientVersionAsync(), "the stored maximum");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Client version bounds could not be read — keeping the previous ones for {Ttl}", RefreshInterval);
                // Grain unavailable (storage not configured, silo starting up, etc.).
                // Keep existing cached value; the finally block bumps expiry so we retry
                // in RefreshInterval instead of hammering an unavailable grain.
            }
            finally
            {
                Interlocked.Exchange(ref _cacheExpiryTicks, (DateTime.UtcNow + RefreshInterval).Ticks);
            }
        }

        private string? ReadableMin(string? text, string source)
            => Readable(text, source, ClientVersionBound.TryReadMin(text, out var min) ? min : null, ClientVersionBound.RequireMin);

        private string? ReadableMax(string? text, string source)
            => Readable(text, source, ClientVersionBound.TryReadMax(text, out var max) ? max : null, ClientVersionBound.RequireMax);

        private string? Readable(string? text, string source, MetaConfigVersion? read, Func<string?, string?> require)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (read == null)
            {
                _logger.LogWarning("Client version bound '{Bound}' ({Source}) is not a version — it is ignored", text, source);
                return null;
            }
            try { require(text); }
            catch (ArgumentException ex)
            {
                _logger.LogWarning("Client version bound ({Source}) is taken as {Version}: {Problem}", source, read, ex.Message);
            }
            return text;
        }

        private static string? Validate(
            string? clientVersion,
            string? minClientVersion,
            string? maxClientVersion)
        {
            if (clientVersion == null) return null; // old client without version — allow through

            if (!MetaConfigVersion.TryParseLenient(clientVersion, out var client))
                return $"Invalid client version format: '{clientVersion}'. Expected major.minor.patch.";

            // The accepted range is [min, max] inclusive, compared with the bounds only: a server on
            // 2.0 with min 1.1 and max "2.*" legitimately accepts clients of both majors.
            if (ClientVersionBound.TryReadMin(minClientVersion, out var min) && client < min)
                return $"Client version {clientVersion} is outdated. " +
                       $"Minimum required: {minClientVersion}. Please upgrade your client.";

            if (ClientVersionBound.TryReadMax(maxClientVersion, out var max) && client > max)
                return $"Client version {clientVersion} is too new for this server " +
                       $"(maximum supported: {maxClientVersion}). Please downgrade or wait for a server update.";

            return null;
        }
    }

    /// <summary>
    /// Outcome of <see cref="ClientVersionPolicy.ValidateAsync"/>. <see cref="Error"/> is null when
    /// the client version is acceptable; otherwise it carries a human-readable rejection reason.
    /// Version metadata is always populated so the caller can echo it back to the client.
    /// </summary>
    public readonly struct ClientVersionValidationResult
    {
        public string? ServerVersion { get; }
        public string? MinClientVersion { get; }
        public string? MaxClientVersion { get; }
        public string? Error { get; }
        public bool IsAllowed => Error == null;

        public ClientVersionValidationResult(
            string? serverVersion,
            string? minClientVersion,
            string? maxClientVersion,
            string? error)
        {
            ServerVersion    = serverVersion;
            MinClientVersion = minClientVersion;
            MaxClientVersion = maxClientVersion;
            Error            = error;
        }
    }
}
