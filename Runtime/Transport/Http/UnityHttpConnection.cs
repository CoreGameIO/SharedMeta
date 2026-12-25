using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SharedMeta.Core.Transport;
using UnityEngine.Networking;

namespace SharedMeta.Client.Network
{
    /// <summary>
    /// Options for configuring <see cref="UnityHttpConnection"/>.
    /// </summary>
    public class UnityHttpConnectionOptions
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
    /// HTTP long-polling implementation of <see cref="IConnection"/> over <see cref="UnityWebRequest"/>,
    /// with Newtonsoft.Json. Works on all Unity platforms, WebGL included.
    /// </summary>
    public class UnityHttpConnection : LongPollingConnection
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            // Without it Newtonsoft writes the fields of the struct, where the server expects base64.
            Converters = { new RomByteJsonConverter() },
        };

        private readonly UnityHttpConnectionOptions _options;
        // UnityWebRequest can only be created on the main thread, and a call may come from another one.
        private readonly SynchronizationContext? _mainThread;

        /// <summary>Create it on the main thread.</summary>
        public UnityHttpConnection(UnityHttpConnectionOptions? options = null) : base("UnityHttp")
        {
            _options = options ?? new UnityHttpConnectionOptions();
            _mainThread = SynchronizationContext.Current;
        }

        protected override string? DefaultClientVersion => _options.ClientVersion;

        protected override (TimeSpan Initial, TimeSpan Max) RetryDelays => (_options.InitialRetryDelay, _options.MaxRetryDelay);

        protected override async Task<TResponse?> SendAsync<TResponse>(PollingRequest request, CancellationToken ct) where TResponse : class
        {
            // Here and not in the main thread's turn: it only takes CPU time.
            var body = request.Body == null ? null : Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request.Body, JsonSettings));
            var json = await OnMainThread(() => PostAsync(request, body, ct));
            return JsonConvert.DeserializeObject<TResponse>(json, JsonSettings);
        }

        private Task<string> OnMainThread(Func<Task<string>> send)
        {
            if (_mainThread == null || SynchronizationContext.Current == _mainThread) return send();

            var sent = new TaskCompletionSource<string>();
            async void Send()
            {
                try { sent.TrySetResult(await send()); }
                catch (Exception ex) { sent.TrySetException(ex); }
            }
            _mainThread.Post(_ => Send(), null);
            return sent.Task;
        }

        // Without it the server would hold the poll of a closed connection to its end.
        private void AbortOnMainThread(UnityWebRequest web, Task done)
        {
            void Abort() { if (!done.IsCompleted) web.Abort(); }
            if (_mainThread == null || SynchronizationContext.Current == _mainThread) Abort();
            else _mainThread.Post(_ => Abort(), null);
        }

        private async Task<string> PostAsync(PollingRequest request, byte[]? body, CancellationToken ct)
        {
            // Asked for every request: the provider returns a currently valid token, and refreshes it
            // when the last one has expired.
            var token = _options.AccessTokenProvider != null
                ? await _options.AccessTokenProvider()
                : _options.AccessToken;
            ct.ThrowIfCancellationRequested();

            using var web = new UnityWebRequest(_options.ServerUrl.TrimEnd('/') + request.Path, UnityWebRequest.kHttpVerbPOST)
            {
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = request.IsPoll ? _options.PollTimeoutSeconds : _options.RequestTimeoutSeconds,
            };
            if (body != null)
            {
                web.uploadHandler = new UploadHandlerRaw(body);
                web.SetRequestHeader("Content-Type", "application/json");
            }
            web.SetRequestHeader(ConnectionIdHeader, request.ConnectionId);
            if (!string.IsNullOrEmpty(token))
                web.SetRequestHeader("Authorization", "Bearer " + token);

            var done = new TaskCompletionSource<bool>();
            web.SendWebRequest().completed += _ => done.TrySetResult(true);
            using (ct.Register(() => AbortOnMainThread(web, done.Task)))
                await done.Task;

            ct.ThrowIfCancellationRequested();
            if (IsGone((int)web.responseCode)) throw new GoneException();
            // For Unity a 401 is a ProtocolError, but its body can still be read.
            if (web.result != UnityWebRequest.Result.Success && !(request.AcceptsUnauthorized && web.responseCode == 401))
                throw new System.IO.IOException($"HTTP {web.responseCode}: {web.error}");
            return web.downloadHandler.text ?? "";
        }
    }
}
