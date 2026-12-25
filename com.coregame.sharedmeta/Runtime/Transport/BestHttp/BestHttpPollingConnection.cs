#nullable enable
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BestHTTP;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SharedMeta.Core.Transport;

namespace SharedMeta.Transport.BestHttp
{
    /// <summary>
    /// Options for configuring <see cref="BestHttpPollingConnection"/>.
    /// </summary>
    public class BestHttpPollingConnectionOptions
    {
        /// <summary>Base URL of the SharedMeta HTTP polling endpoint.</summary>
        public string ServerUrl { get; set; } = "http://localhost:5100/meta";

        /// <summary>JWT access token for authenticated connections. Null for anonymous.</summary>
        public string? AccessToken { get; set; }

        /// <summary>
        /// Optional access-token provider, resolved fresh on every request. Takes precedence over
        /// <see cref="AccessToken"/> when set — pair with
        /// <see cref="SharedMeta.Client.MetaTokenManager.GetTokenAsync()"/> so a refreshed token is
        /// picked up automatically. The provider's fast path returns the cached token without a network call.
        /// </summary>
        public System.Func<System.Threading.Tasks.Task<string?>>? AccessTokenProvider { get; set; }

        /// <summary>Timeout for normal HTTP requests (seconds).</summary>
        public int RequestTimeoutSeconds { get; set; } = 30;

        /// <summary>Timeout for long-poll requests (seconds).</summary>
        public int PollTimeoutSeconds { get; set; } = 35;

        /// <summary>Initial retry delay when poll errors occur.</summary>
        public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>Maximum retry delay for exponential backoff.</summary>
        public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Client application version in "major.minor.patch" format (e.g. "1.2.3").
        /// Sent to the server during SessionConnect for compatibility checking.
        /// Null to skip version reporting.
        /// </summary>
        public string? ClientVersion { get; set; }
    }

    /// <summary>
    /// HTTP long-polling implementation of <see cref="IConnection"/> over BestHTTP's <see cref="HTTPRequest"/>,
    /// with Newtonsoft.Json. Works on all Unity platforms, WebGL included.
    /// </summary>
    public class BestHttpPollingConnection : LongPollingConnection
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            // Without it Newtonsoft writes the fields of the struct, where the server expects base64.
            Converters = { new RomByteJsonConverter() },
        };

        private readonly BestHttpPollingConnectionOptions _options;

        /// <summary>Access to connection options (URL, auth) for ext-service adapters.</summary>
        protected BestHttpPollingConnectionOptions Options => _options;

        public BestHttpPollingConnection(BestHttpPollingConnectionOptions? options = null) : base("BestHttp")
        {
            _options = options ?? new BestHttpPollingConnectionOptions();
        }

        protected override string? DefaultClientVersion => _options.ClientVersion;

        protected override (TimeSpan Initial, TimeSpan Max) RetryDelays => (_options.InitialRetryDelay, _options.MaxRetryDelay);

        protected override async Task<TResponse?> SendAsync<TResponse>(PollingRequest request, CancellationToken ct) where TResponse : class
        {
            var json = await PostRawAsync(request.Path, request.ConnectionId, request.Body,
                request.IsPoll ? _options.PollTimeoutSeconds : _options.RequestTimeoutSeconds, request.AcceptsUnauthorized, ct);
            return JsonConvert.DeserializeObject<TResponse>(json, JsonSettings);
        }

        /// <summary>For ext-service adapters: a request of their own under this connection's id.</summary>
        protected async Task<T> PostAsync<T>(string path, object? body, int timeoutSeconds = 0,
            bool allowUnauthorized = false)
            => JsonConvert.DeserializeObject<T>(await PostRawAsync(path, body, timeoutSeconds, allowUnauthorized), JsonSettings)!;

        /// <inheritdoc cref="PostAsync{T}"/>
        protected Task<string> PostRawAsync(string path, object? body, int timeoutSeconds = 0,
            bool allowUnauthorized = false)
            => PostRawAsync(path, ConnectionId, body, timeoutSeconds > 0 ? timeoutSeconds : _options.RequestTimeoutSeconds, allowUnauthorized, CancellationToken.None);

        private async Task<string> PostRawAsync(string path, string connectionId, object? body, int timeoutSeconds, bool allowUnauthorized, CancellationToken ct)
        {
            // Asked for every request: the provider returns a currently valid token, and refreshes it
            // when the last one has expired.
            var token = _options.AccessTokenProvider != null
                ? await _options.AccessTokenProvider()
                : _options.AccessToken;

            var answer = new TaskCompletionSource<string>();
            var request = new HTTPRequest(new Uri(_options.ServerUrl.TrimEnd('/') + path), HTTPMethods.Post, (req, resp) =>
            {
                if (resp == null)
                    answer.TrySetException(new System.IO.IOException($"HTTP request failed: no response (request state: {req.State})"));
                else if (IsGone(resp.StatusCode))
                    answer.TrySetException(new GoneException());
                else if (resp.IsSuccess || (allowUnauthorized && resp.StatusCode == 401))
                    answer.TrySetResult(resp.DataAsText ?? "");
                else
                    answer.TrySetException(new System.IO.IOException($"HTTP {resp.StatusCode}: {resp.Message}"));
            });
            request.Timeout = TimeSpan.FromSeconds(timeoutSeconds);

            if (body != null)
            {
                request.RawData = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body, JsonSettings));
                request.SetHeader("Content-Type", "application/json");
            }
            request.SetHeader(ConnectionIdHeader, connectionId);
            if (!string.IsNullOrEmpty(token))
                request.SetHeader("Authorization", "Bearer " + token);

            ct.ThrowIfCancellationRequested();
            HTTPManager.SendRequest(request);
            // Without it the server would hold the poll of a closed connection to its end.
            using (ct.Register(request.Abort))
                return await answer.Task;
        }
    }
}
