#if !NETSTANDARD2_1 && !UNITY_5_3_OR_NEWER
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace SharedMeta.Client.Telemetry
{
    /// <summary><see cref="IClientMetricsUploader"/> over <see cref="HttpClient"/>, for .NET clients.</summary>
    public sealed class HttpClientMetricsUploader : IClientMetricsUploader
    {
        private static readonly HttpClient SharedClient = new HttpClient();
        private readonly HttpClient _client;

        /// <param name="client">Client to send with; null = one process-wide instance.</param>
        public HttpClientMetricsUploader(HttpClient? client = null) => _client = client ?? SharedClient;

        public async Task<int> UploadAsync(string url, byte[] body, string? bearerToken, CancellationToken cancellation)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            if (!string.IsNullOrEmpty(bearerToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await _client.SendAsync(request, cancellation).ConfigureAwait(false);
            return (int)response.StatusCode;
        }
    }
}
#endif
