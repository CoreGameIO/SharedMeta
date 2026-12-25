using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedMeta.Core.Logging;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// How packet loss is simulated. Depends on the underlying transport.
    /// </summary>
    public enum PacketLossMode
    {
        /// <summary>
        /// Full connection drop — fires <see cref="DebugConnectionWrapper.SimulateDisconnect"/>.
        /// Realistic for SignalR/WebSocket/TCP where the connection is all-or-nothing.
        /// </summary>
        ConnectionDrop,

        /// <summary>
        /// Individual request hangs: its Task never completes (until the wrapper is disposed).
        /// Realistic for HTTP polling where each request is independent.
        /// Triggers client-side timeout detection and auto-retry but does NOT break other requests.
        /// </summary>
        RequestHang,
    }

    /// <summary>
    /// Settings for network simulation. All properties are mutable at runtime
    /// so debug UI can adjust them live.
    /// </summary>
    public class DebugConnectionSettings
    {
        /// <summary>Minimum added latency in milliseconds. Default: 0.</summary>
        public int MinLatencyMs { get; set; }

        /// <summary>Maximum added latency in milliseconds. Default: 0.</summary>
        public int MaxLatencyMs { get; set; }

        /// <summary>Probability (0-100) that an RPC request is "lost". Default: 0.</summary>
        public float PacketLossPercent { get; set; }

        /// <summary>
        /// How packet loss behaves. Default: <see cref="PacketLossMode.ConnectionDrop"/>.
        /// Use <see cref="PacketLossMode.RequestHang"/> for HTTP polling transport.
        /// </summary>
        public PacketLossMode LossMode { get; set; } = PacketLossMode.ConnectionDrop;

        /// <summary>Whether simulation is active. When false, all calls pass through unmodified. Default: true.</summary>
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// Wraps any <see cref="IConnection"/> to simulate network problems:
    /// added latency, packet loss, and manual disconnect.
    /// Use for testing client-side connection health UI and retry behavior.
    ///
    /// <para>
    /// Packet loss behavior depends on <see cref="DebugConnectionSettings.LossMode"/>:
    /// <list type="bullet">
    /// <item><see cref="PacketLossMode.ConnectionDrop"/> — full disconnect, realistic for SignalR/TCP</item>
    /// <item><see cref="PacketLossMode.RequestHang"/> — individual request hangs, realistic for HTTP polling</item>
    /// </list>
    /// </para>
    /// </summary>
    public class DebugConnectionWrapper : IConnection
    {
        private readonly IConnection _inner;
        private readonly System.Random _rng = new();

        // When true, suppress inner connection events (during SimulateTemporaryDisconnectAsync)
        private volatile bool _suppressInnerEvents;

        // The end of the real connection after a simulated drop; null while there was none.
        private volatile Task? _drop;

        private bool Muted => _suppressInnerEvents || _drop != null;

        // After a drop the real connection may take a moment to close; nothing gets through it meanwhile.
        private IConnection Live => _drop == null ? _inner : throw new InvalidOperationException("Not connected");

        /// <summary>Network simulation settings. Mutable at runtime.</summary>
        public DebugConnectionSettings Settings { get; }

        public DebugConnectionWrapper(IConnection inner, DebugConnectionSettings? settings = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            Settings = settings ?? new DebugConnectionSettings();

            // Forward all events from inner connection (unless suppressed during simulated reconnect)
            _inner.OnBatch += response => { if (!Muted) OnBatch?.Invoke(response); };
            _inner.OnNotice += notice => { if (!Muted) OnNotice?.Invoke(notice); };
            _inner.OnSessionTerminated += reason => { if (!Muted) OnSessionTerminated?.Invoke(reason); };
            _inner.OnRequireSessionReconnect += reason => { if (!Muted) OnRequireSessionReconnect?.Invoke(reason); };
            _inner.OnDisconnected += reason => { if (!Muted) OnDisconnected?.Invoke(reason); };
            _inner.OnReconnecting += () => { if (!Muted) OnReconnecting?.Invoke(); };
            _inner.OnReconnected += () => { if (!Muted) OnReconnected?.Invoke(); };
        }

        // --- IConnection properties ---

        public string ConnectionId => _inner.ConnectionId;
        public bool IsConnected => _drop == null && _inner.IsConnected;

        // --- IConnection events ---

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated;
        public event Action<string>? OnRequireSessionReconnect;
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected;

        // --- Pass-through methods (no simulation) ---

        public async Task ConnectAsync()
        {
            if (_drop is { } drop)
            {
                await drop;
                _drop = null;
            }
            await _inner.ConnectAsync();
        }

        public Task DisconnectAsync() => _drop ?? _inner.DisconnectAsync();
        public Task GracefulDisconnectAsync() => _drop ?? _inner.GracefulDisconnectAsync();

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0, string? clientAppVersion = null, ulong clientSignatureHash = 0, SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0, List<SubscriptionClaim>? claimedSubscriptions = null)
            => Live.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions);

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
            => Live.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId);

        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => Live.RegisterClientSignatureAsync(sessionId, signature);

        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => Live.SubscribeAsync(entityId, stateTypeId);

        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => Live.UnsubscribeAsync(entityId, stateTypeId);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => Live.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => Live.SetDebugOptionsAsync(request);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => Live.SendDesyncReportAsync(request);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version) => Live.GetConfigDownloadUrlAsync(configTypeName, version);

        // --- Simulated methods ---

        // Cancelled on Dispose, releasing requests held by RequestHang.
        private readonly CancellationTokenSource _disposed = new();

        // Loss and latency in front of one request. A lost request either hangs (RequestHang) or
        // drops the connection (ConnectionDrop).
        private async Task SimulateRequestAsync(string what)
        {
            if (RollLoss())
            {
                if (Settings.LossMode == PacketLossMode.RequestHang)
                {
                    MetaLog.Debug($"[DebugConnection] Simulating a hung {what}");
                    await Task.Delay(Timeout.Infinite, _disposed.Token);
                }
                MetaLog.Debug($"[DebugConnection] Simulating connection drop ({what})");
                SimulateDisconnect();
                throw new InvalidOperationException("Simulated connection drop");
            }
            await AddLatencyAsync(what);
        }

        private bool RollLoss()
        {
            if (Settings.PacketLossPercent <= 0) return false;
            lock (_rng) return _rng.NextDouble() * 100.0 < Settings.PacketLossPercent;
        }

        private async Task AddLatencyAsync(string what)
        {
            var min = Settings.MinLatencyMs;
            var max = Settings.MaxLatencyMs;
            int delay;
            lock (_rng) delay = max > min ? _rng.Next(min, max + 1) : min;
            if (delay <= 0) return;
            MetaLog.Debug($"[DebugConnection] Adding {delay}ms latency to {what}");
            await Task.Delay(delay);
        }

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            if (Settings.Enabled)
                await SimulateRequestAsync($"request {request.RequestId}");
            return await Live.RpcCallAsync(request);
        }

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
        {
            if (Settings.Enabled)
                await SimulateRequestAsync("query");
            return await Live.QueryCallAsync(request);
        }

        public async Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion)
        {
            if (Settings.Enabled)
                await SimulateRequestAsync("stateless config resolve");
            return await Live.ResolveStatelessConfigVersionAsync(configTypeName, clientAppVersion);
        }

        public async Task SignalCallAsync(SignalCallRequest request)
        {
            if (Settings.Enabled)
            {
                // A lost signal vanishes: there is no answer to miss and no retry.
                if (RollLoss())
                {
                    MetaLog.Debug("[DebugConnection] Simulating lost signal");
                    return;
                }
                await AddLatencyAsync("signal");
            }
            await Live.SignalCallAsync(request);
        }

        // --- Debug controls ---

        /// <summary>
        /// Simulate a permanent connection drop: closes the real connection, so the server ends its side
        /// too, and fires <see cref="OnDisconnected"/>. <see cref="ConnectAsync"/> opens a new one.
        /// Use <see cref="SimulateTemporaryDisconnectAsync"/> for metro-style reconnect testing.
        /// </summary>
        public void SimulateDisconnect()
        {
            MetaLog.Debug("[DebugConnection] Simulating permanent disconnect");
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_rng)
            {
                if (_drop != null) return;
                _drop = closed.Task;
            }
            _ = CloseInnerAsync(closed);
            OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError);
        }

        private async Task CloseInnerAsync(TaskCompletionSource<bool> closed)
        {
            try { await _inner.DisconnectAsync().ConfigureAwait(false); }
            catch (Exception ex) { MetaLog.Debug($"[DebugConnection] Closing the dropped connection failed (ok): {ex.Message}"); }
            closed.SetResult(true);
        }

        /// <summary>
        /// Simulate a temporary connection loss (metro/tunnel scenario).
        /// Performs a real disconnect→reconnect cycle on the inner connection:
        /// <list type="number">
        /// <item>Fires <see cref="OnReconnecting"/></item>
        /// <item>Disconnects inner connection (server sees <c>OnDisconnectedAsync</c>, saves subscriptions)</item>
        /// <item>Waits <paramref name="durationMs"/> (simulated outage)</item>
        /// <item>Reconnects inner connection</item>
        /// <item>Fires <see cref="OnReconnected"/> → <c>ClientDispatcher</c> re-establishes session,
        ///   server returns missed packets and re-subscribes entities</item>
        /// </list>
        /// </summary>
        /// <param name="durationMs">How long the "outage" lasts before reconnecting. Default: 3000ms.</param>
        public async Task SimulateTemporaryDisconnectAsync(int durationMs = 3000)
        {
            MetaLog.Debug($"[DebugConnection] Simulating temporary disconnect ({durationMs}ms)");

            // Suppress inner events so the real disconnect/reconnect doesn't
            // fire OnDisconnected (which would be a permanent drop to ClientDispatcher).
            // We control the event flow: OnReconnecting → wait → OnReconnected.
            _suppressInnerEvents = true;
            try
            {
                OnReconnecting?.Invoke();

                // Real disconnect — server sees OnDisconnectedAsync, saves subscriptions
                try { await _inner.DisconnectAsync(); }
                catch (Exception ex) { MetaLog.Debug($"[DebugConnection] Disconnect during simulation: {ex.Message}"); }

                await Task.Delay(durationMs);

                // Real reconnect — new transport connection, new connectionId on server
                MetaLog.Debug("[DebugConnection] Reconnecting inner transport...");
                await _inner.ConnectAsync();
            }
            finally
            {
                // A failed reconnect must not leave the inner connection muted for good.
                _suppressInnerEvents = false;
            }

            // ClientDispatcher will call ConnectSessionAsync → server resumes session,
            // returns missed packets and re-subscribes entities
            MetaLog.Debug("[DebugConnection] Inner reconnected, firing OnReconnected");
            OnReconnected?.Invoke();
        }

        public void Dispose()
        {
            _disposed.Cancel();
            _inner.Dispose();
        }
    }
}
