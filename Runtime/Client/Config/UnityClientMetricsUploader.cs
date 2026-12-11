#if UNITY_2018_1_OR_NEWER
using System;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Client.Telemetry;
using UnityEngine;
using UnityEngine.Networking;

namespace SharedMeta.Client
{
    /// <summary>
    /// <see cref="IClientMetricsUploader"/> over <see cref="UnityWebRequest"/> — pass it as
    /// <c>ClientMetricsReportingOptions.Uploader</c> on Unity, where <c>HttpClient</c> is not reliable
    /// on every platform (WebGL, IL2CPP).
    /// <para>
    /// Lives in the <c>SharedMeta.Client.Config</c> asmdef with the config downloader, so projects on
    /// SignalR / BestHTTP transports need nothing from the HTTP-polling asmdef.
    /// </para>
    /// <para>
    /// <c>UnityWebRequest</c> must be created on the main thread, and reports are sent from a timer
    /// thread, so the request is posted to the main-thread context captured at startup.
    /// </para>
    /// </summary>
    public sealed class UnityClientMetricsUploader : IClientMetricsUploader
    {
        private static SynchronizationContext? _mainThreadContext;

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void CaptureMainThreadContext() => _mainThreadContext = SynchronizationContext.Current;

        public Task<int> UploadAsync(string url, byte[] body, string? bearerToken, CancellationToken cancellation)
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Run()
            {
                UnityWebRequest? request = null;
                CancellationTokenRegistration registration = default;
                // Main thread only: set when the request is disposed, so a queued abort skips it.
                bool done = false;
                try
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(cancellation);
                        return;
                    }
                    request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
                    {
                        uploadHandler = new UploadHandlerRaw(body) { contentType = "application/octet-stream" },
                        downloadHandler = new DownloadHandlerBuffer(),
                    };
                    if (!string.IsNullOrEmpty(bearerToken))
                        request.SetRequestHeader("Authorization", "Bearer " + bearerToken);

                    var sent = request;
                    var operation = sent.SendWebRequest();
                    // Registered after the send: a token already cancelled aborts a started request.
                    registration = cancellation.Register(() => Post(() =>
                    {
                        if (done) return;
                        try { sent.Abort(); } catch { /* already finished */ }
                    }));
                    var reg = registration;
                    operation.completed += _ =>
                    {
                        done = true;
                        reg.Dispose();
                        // A response code of 0 means no HTTP answer (DNS, connection, abort).
                        long code = sent.responseCode;
                        sent.Dispose();
                        if (code == 0)
                        {
                            if (cancellation.IsCancellationRequested) tcs.TrySetCanceled(cancellation);
                            else tcs.TrySetException(new Exception("Client metrics upload failed: no HTTP response."));
                        }
                        else
                        {
                            tcs.TrySetResult((int)code);
                        }
                    };
                }
                catch (Exception ex)
                {
                    done = true;
                    registration.Dispose();
                    request?.Dispose();
                    tcs.TrySetException(ex);
                }
            }

            Post(Run);
            return tcs.Task;
        }

        private static void Post(Action action)
        {
            if (_mainThreadContext == null || _mainThreadContext == SynchronizationContext.Current)
                action();
            else
                _mainThreadContext.Post(_ => action(), null);
        }
    }
}
#endif
