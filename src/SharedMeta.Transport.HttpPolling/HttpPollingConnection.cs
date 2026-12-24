using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// HTTP long-polling implementation of <see cref="IConnection"/> over <see cref="HttpClient"/>.
    /// </summary>
    public class HttpPollingConnection : LongPollingConnection
    {
        private static readonly JsonSerializerOptions JsonOptions = MetaJsonContext.Default.Options;

        private readonly HttpPollingConnectionOptions _options;
        private readonly HttpClient _httpClient;
        private readonly HttpClient _pollClient;

        public HttpPollingConnection(HttpPollingConnectionOptions options, HttpClient? httpClient = null) : base("HttpPoll")
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _httpClient = httpClient ?? new HttpClient { Timeout = options.RequestTimeout };
            _pollClient = new HttpClient { Timeout = options.PollTimeout + TimeSpan.FromSeconds(5) };
        }

        protected override string? DefaultClientVersion => _options.ClientVersion;

        protected override (TimeSpan Initial, TimeSpan Max) RetryDelays => (_options.InitialRetryDelay, _options.MaxRetryDelay);

        protected override void RunPolling(Func<Task> loop) => _ = Task.Run(loop);

        protected override async Task<TResponse?> SendAsync<TResponse>(PollingRequest request, CancellationToken ct) where TResponse : class
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, _options.ServerUrl.TrimEnd('/') + request.Path);
            message.Headers.Add(ConnectionIdHeader, request.ConnectionId);

            // Asked for every request: the provider returns a currently valid token, and refreshes it
            // when the last one has expired.
            var token = _options.AccessTokenProvider != null
                ? await _options.AccessTokenProvider().ConfigureAwait(false)
                : _options.AccessToken;
            if (!string.IsNullOrEmpty(token))
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            if (request.Body != null)
            {
                message.Content = new ByteArrayContent(
                    JsonSerializer.SerializeToUtf8Bytes(request.Body, JsonOptions.GetTypeInfo(request.Body.GetType())));
                message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
            }

            using var response = await (request.IsPoll ? _pollClient : _httpClient).SendAsync(message, ct);
            if (response.StatusCode == HttpStatusCode.Gone) throw new GoneException();
            if (!(request.AcceptsUnauthorized && response.StatusCode == HttpStatusCode.Unauthorized))
                response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsByteArrayAsync(ct);
            return json.AsSpan().Trim(" \t\r\n"u8).IsEmpty
                ? null
                : (TResponse?)JsonSerializer.Deserialize(json, JsonOptions.GetTypeInfo(typeof(TResponse)));
        }

        public override void Dispose()
        {
            base.Dispose();
            _httpClient.Dispose();
            _pollClient.Dispose();
        }
    }
}
