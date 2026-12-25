using System;
using System.Threading;
using System.Threading.Tasks;

namespace SharedMeta.Client.Telemetry
{
    /// <summary>
    /// Sends one HTTP POST. Returns the status code; throws on a network failure. Implementations:
    /// <see cref="HttpClientMetricsUploader"/> (.NET), <c>UnityClientMetricsUploader</c> (Unity).
    /// </summary>
    public interface IClientMetricsUploader
    {
        Task<int> UploadAsync(string url, byte[] body, string? bearerToken, CancellationToken cancellation);
    }

    /// <summary>
    /// Periodic reporting of client metrics to the server's client-metrics endpoint
    /// (<c>MetaClientOptions.Telemetry.Reporting</c>). Null there = nothing is collected or sent.
    /// </summary>
    public sealed class ClientMetricsReportingOptions
    {
        /// <summary>Absolute endpoint URL, e.g. <c>https://host/meta/client-metrics</c>.</summary>
        public string Url { get; set; } = "";

        /// <summary>
        /// Transport for the POST. Required on Unity and netstandard (<c>UnityClientMetricsUploader</c>
        /// or your own); on other .NET targets defaults to <see cref="HttpClientMetricsUploader"/>.
        /// </summary>
        public IClientMetricsUploader? Uploader { get; set; }

        /// <summary>How often a report is sent. Default 60 s.</summary>
        public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Platform name sent with every report (the server maps it to a closed set; Unity
        /// <c>Application.platform.ToString()</c> works as is). Null = <c>unknown</c>.
        /// </summary>
        public string? Platform { get; set; }

        /// <summary>
        /// Send on a background timer. Turn off where there are no threads (WebGL) and call
        /// <see cref="ClientMetrics.Tick"/> from the game loop instead.
        /// </summary>
        public bool AutoFlush { get; set; } = true;

        /// <summary>
        /// Data that could not be delivered for this long is dropped rather than kept for the next
        /// attempt. Default 10 minutes.
        /// </summary>
        public TimeSpan MaxUnsentAge { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>Timeout of one upload. Default 10 s.</summary>
        public TimeSpan UploadTimeout { get; set; } = TimeSpan.FromSeconds(10);
    }
}
