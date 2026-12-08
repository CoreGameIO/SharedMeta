using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Telemetry;

namespace SharedMeta.Server
{
    /// <summary>Client metrics ingest: <c>AddMetaClientMetrics</c> + <c>MapMetaClientMetrics</c>.</summary>
    public static class ClientMetricsEndpoints
    {
        /// <summary>
        /// Registers client metrics ingest on the web host's DI (the container minimal endpoints
        /// resolve from). Game metrics clients may report are declared here:
        /// <code>
        /// builder.Services.AddMetaClientMetrics(o => o.Allow(GameClientMetrics.Fps));
        /// app.MapMetaClientMetrics();
        /// </code>
        /// Export: add the <see cref="MeterClientMetricsSink.MeterName"/> meter to the OpenTelemetry
        /// pipeline. <c>service</c> / <c>method</c> are folded by <see cref="MetaTelemetryOptions"/>
        /// like server metrics, which needs the generated <c>MetaServerSignature</c> in the same DI
        /// (without it every method is <c>_unknown</c>).
        /// </summary>
        public static IServiceCollection AddMetaClientMetrics(
            this IServiceCollection services,
            Action<ClientMetricsOptions>? configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            services.AddSharedMetaTelemetry();
            // Idempotent: a repeated call configures the same options instance.
            var existing = services.FirstOrDefault(d => d.ServiceType == typeof(ClientMetricsOptions))?.ImplementationInstance
                as ClientMetricsOptions;
            var options = existing ?? new ClientMetricsOptions();
            configure?.Invoke(options);
            if (existing == null) services.AddSingleton(options);
            services.TryAddSingleton(sp => new ClientMetricsNormalizer(
                sp.GetRequiredService<ClientMetricsOptions>(),
                sp.GetService<SharedMetaTelemetry>(),
                sp.GetService<MetaServerSignature>()));
            services.TryAddSingleton(sp => new MeterClientMetricsSink(sp.GetRequiredService<ClientMetricsOptions>()));
            services.TryAddSingleton(sp => new ClientMetricsIngest(
                sp.GetRequiredService<ClientMetricsOptions>(),
                sp.GetRequiredService<ClientMetricsNormalizer>(),
                Sinks(sp),
                sp.GetService<ILoggerFactory>()));
            return services;
        }

        private static IClientMetricsSink[] Sinks(IServiceProvider sp)
        {
            var sinks = sp.GetServices<IClientMetricsSink>().ToList();
            if (sp.GetRequiredService<ClientMetricsOptions>().UseMeterSink)
                sinks.Insert(0, sp.GetRequiredService<MeterClientMetricsSink>());
            return sinks.ToArray();
        }

        /// <summary>
        /// Maps <c>POST {route}</c> taking a <see cref="ClientMetricsReport"/> serialized by the
        /// host's <see cref="IMetaSerializer"/>. Answers 202 accepted, 400 unreadable, 401 no user
        /// (unless <see cref="ClientMetricsOptions.AllowAnonymous"/>), 413 too large, 429 rate limited.
        /// Requires <see cref="AddMetaClientMetrics"/>.
        /// <para>
        /// The route adds no authorization metadata: it reads whatever user the host's
        /// authentication produced. With <see cref="ClientMetricsOptions.AllowAnonymous"/> on a host
        /// whose <c>FallbackPolicy</c> requires a user, append <c>.AllowAnonymous()</c> — and keep
        /// the bearer scheme as the default authenticate scheme, or signed-in reports arrive as
        /// anonymous.
        /// </para>
        /// </summary>
        public static IEndpointConventionBuilder MapMetaClientMetrics(
            this IEndpointRouteBuilder endpoints,
            string route = "/meta/client-metrics")
        {
            if (endpoints == null) throw new ArgumentNullException(nameof(endpoints));
            if (endpoints.ServiceProvider.GetService<ClientMetricsIngest>() == null)
                throw new InvalidOperationException("MapMetaClientMetrics needs services.AddMetaClientMetrics() on the web host.");
            return endpoints.MapPost(route, (HttpContext http, ClientMetricsIngest ingest, IMetaSerializer serializer)
                    => ingest.HandleAsync(http, serializer))
                .WithMetaTransportTelemetry(endpoints.ServiceProvider, TransportTelemetry.Http);
        }
    }

    /// <summary>Request handling behind <c>MapMetaClientMetrics</c>.</summary>
    public sealed class ClientMetricsIngest : IDisposable
    {
        private readonly ClientMetricsOptions _options;
        private readonly ClientMetricsNormalizer _normalizer;
        private readonly IClientMetricsSink[] _sinks;
        private readonly ILogger _logger;
        private readonly PartitionedRateLimiter<string> _limiter;

        public ClientMetricsIngest(ClientMetricsOptions options, ClientMetricsNormalizer normalizer,
            IEnumerable<IClientMetricsSink> sinks, ILoggerFactory? loggerFactory = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _normalizer = normalizer ?? throw new ArgumentNullException(nameof(normalizer));
            _sinks = sinks?.ToArray() ?? Array.Empty<IClientMetricsSink>();
            _logger = loggerFactory?.CreateLogger("SharedMeta.ClientMetrics") ?? NullLogger.Instance;
            _limiter = PartitionedRateLimiter.Create<string, string>(key =>
            {
                bool anonymous = key.StartsWith("a:", StringComparison.Ordinal);
                return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = Math.Max(1, anonymous ? options.AnonymousBurst : options.ReportBurst),
                    TokensPerPeriod = 1,
                    ReplenishmentPeriod = anonymous ? options.AnonymousReplenishPeriod : options.ReportReplenishPeriod,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });
        }

        public async Task<IResult> HandleAsync(HttpContext http, IMetaSerializer serializer)
        {
            string? playerId = null;
            if (http.User?.Identity?.IsAuthenticated == true)
            {
                playerId = http.User.FindFirst("sub")?.Value ?? http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(playerId)) return Outcome(StatusCodes.Status401Unauthorized, "unauthorized");
            }
            else if (!_options.AllowAnonymous)
            {
                return Outcome(StatusCodes.Status401Unauthorized, "unauthorized");
            }

            if (http.Request.ContentLength > _options.MaxBodyBytes)
                return Outcome(StatusCodes.Status413PayloadTooLarge, "too_large");

            var key = playerId != null ? "p:" + playerId : "a:" + (http.Connection.RemoteIpAddress ?? IPAddress.None);
            using (var lease = _limiter.AttemptAcquire(key))
            {
                if (!lease.IsAcquired) return Outcome(StatusCodes.Status429TooManyRequests, "rate_limited");
            }

            var body = await ReadBodyAsync(http.Request, _options.MaxBodyBytes, http.RequestAborted);
            if (body == null) return Outcome(StatusCodes.Status413PayloadTooLarge, "too_large");

            ClientMetricsReport report;
            try
            {
                report = serializer.Unpack<ClientMetricsReport>(body);
                if (report == null) return Outcome(StatusCodes.Status400BadRequest, "bad_request");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unreadable client metrics report");
                return Outcome(StatusCodes.Status400BadRequest, "bad_request");
            }

            var batch = _normalizer.Normalize(report, playerId);
            foreach (var sink in _sinks)
            {
                try { sink.Write(batch); }
                catch (Exception ex) { _logger.LogWarning(ex, "Client metrics sink {Sink} failed", sink.GetType().Name); }
            }
            return Outcome(StatusCodes.Status202Accepted, "accepted");
        }

        private static IResult Outcome(int status, string result)
        {
            SharedMetaMeters.ClientMetricsReports.Add(1, new KeyValuePair<string, object?>("result", result));
            return Results.StatusCode(status);
        }

        // Null when the body exceeds the limit (Content-Length may be absent or wrong).
        private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken aborted)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, 0, chunk.Length, aborted)) > 0)
            {
                if (buffer.Length + read > limit) return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        public void Dispose() => _limiter.Dispose();
    }
}
