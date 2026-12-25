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
        private readonly bool _ownsHttpClient;

        /// <param name="httpClient">
        /// Sends every request, the polls too; for a proxy, certificates or a test server. It stays the
        /// caller's: <see cref="Dispose"/> leaves it alone. The timeouts of <paramref name="options"/>
        /// apply, and its own <see cref="HttpClient.Timeout"/> when that is shorter: keep it above
        /// <see cref="HttpPollingConnectionOptions.PollTimeout"/>.
        /// </param>
        public HttpPollingConnection(HttpPollingConnectionOptions options, HttpClient? httpClient = null) : base("HttpPoll")
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _ownsHttpClient = httpClient == null;
            _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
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

            var limit = !request.IsPoll ? _options.RequestTimeout
                : _options.PollTimeout == Timeout.InfiniteTimeSpan ? _options.PollTimeout
                : _options.PollTimeout + TimeSpan.FromSeconds(5);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            try
            {
                using var response = await _httpClient.SendAsync(message, timeout.Token);
                if (IsGone((int)response.StatusCode)) throw new GoneException();
                if (!(request.AcceptsUnauthorized && response.StatusCode == HttpStatusCode.Unauthorized))
                    response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                return json.AsSpan().Trim(" \t\r\n"u8).IsEmpty
                    ? null
                    : (TResponse?)JsonSerializer.Deserialize(json, JsonOptions.GetTypeInfo(typeof(TResponse)));
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TaskCanceledException($"No answer to {request.Path} within {limit.TotalSeconds:0.#} s.", new TimeoutException(ex.Message, ex));
            }
        }

        public override void Dispose()
        {
            base.Dispose();
            if (_ownsHttpClient) _httpClient.Dispose();
        }
    }
}
