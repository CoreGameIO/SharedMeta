#if !NETSTANDARD2_1 && !UNITY_5_3_OR_NEWER
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace SharedMeta.Core.Auth
{
    /// <summary>
    /// Default <see cref="IMetaAuthProvider"/> that talks to a real auth HTTP endpoint
    /// via <see cref="HttpClient"/>. Used automatically by <c>MetaAuth</c> on non-Unity .NET
    /// targets when no custom provider is set.
    /// </summary>
    public class HttpMetaAuthProvider : IMetaAuthProvider
    {
        // One client for all calls: an HttpClient per call leaves a socket in TIME_WAIT each time,
        // which many clients logging in (bots, load tests) run out of. The bearer token goes on
        // the request, not on the shared client.
        private readonly HttpClient _http;

        public HttpMetaAuthProvider() : this(SharedHttp) { }

        public HttpMetaAuthProvider(HttpClient http)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
        }

        private static readonly HttpClient SharedHttp = new();

        public Task<MetaLoginResult> LoginAsync(
            string authUrl, string deviceId, CancellationToken cancellation)
            => PostForResultAsync(authUrl, new { DeviceId = deviceId }, null, "Login", cancellation);

        public Task<MetaLoginResult> LoginWithPlatformAsync(
            string authUrl, string platform, string platformToken, CancellationToken cancellation)
            => PostForResultAsync(authUrl, new { Platform = platform, PlatformToken = platformToken }, null, "Platform login", cancellation);

        public Task<MetaLoginResult> RefreshAsync(
            string authUrl, string refreshToken, CancellationToken cancellation)
            => PostForResultAsync(authUrl, new { RefreshToken = refreshToken }, null, "Refresh", cancellation);

        public async Task<bool> LinkAsync(
            string authUrl, string platform, string platformToken, string accessToken, CancellationToken cancellation)
        {
            using var response = await PostAsync(authUrl, new { Platform = platform, PlatformToken = platformToken }, accessToken, cancellation);
            return response.IsSuccessStatusCode;
        }

        public async Task<bool> UnlinkAsync(
            string authUrl, string authKey, string accessToken, CancellationToken cancellation)
        {
            using var response = await PostAsync(authUrl, new { AuthKey = authKey }, accessToken, cancellation);
            return response.IsSuccessStatusCode;
        }

        public async Task<bool> ResetDeviceAsync(
            string authUrl, string deviceId, string accessToken, CancellationToken cancellation)
        {
            using var response = await PostAsync(authUrl, new { DeviceId = deviceId }, accessToken, cancellation);
            return response.IsSuccessStatusCode;
        }

        private async Task<MetaLoginResult> PostForResultAsync<TBody>(
            string authUrl, TBody body, string? accessToken, string what, CancellationToken cancellation)
        {
            using var response = await PostAsync(authUrl, body, accessToken, cancellation);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<MetaLoginResult>(cancellationToken: cancellation);
            return result ?? throw new InvalidOperationException($"{what} returned null response");
        }

        private async Task<HttpResponseMessage> PostAsync<TBody>(string authUrl, TBody body, string? accessToken, CancellationToken cancellation)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, authUrl) { Content = JsonContent.Create(body) };
            if (accessToken != null)
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            return await _http.SendAsync(request, cancellation).ConfigureAwait(false);
        }
    }
}
#endif
