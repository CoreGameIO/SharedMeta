using SharedMeta.Client;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Background-reconnect auth recovery: an access token that expires while the app is suspended must
/// be re-acquired and the handshake retried, rather than dead-ending the reconnect. Before 0.37.2
/// the recovery hook was wired only to the cold-connect path.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ReconnectAuthRecoveryTests
{
    private readonly TestClusterFixture _fixture;

    public ReconnectAuthRecoveryTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// Passes everything through to a real in-process connection, but can script the next
    /// SessionConnect to fail — either with a structured reason (0.37.2+ servers) or by throwing
    /// (pre-0.37.2 servers, and transports that raise a 401 client-side).
    /// </summary>
    private sealed class ScriptedAuthConnection : IConnection
    {
        private readonly IConnection _inner;
        private SessionConnectFailureReason? _nextFailure;
        private string? _nextThrow;

        public ScriptedAuthConnection(IConnection inner) => _inner = inner;

        public int SessionConnectCalls { get; private set; }
        public int RedialCount { get; private set; }

        public void FailNextWith(SessionConnectFailureReason reason) => _nextFailure = reason;
        public void ThrowOnNext(string message) => _nextThrow = message;

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
        {
            SessionConnectCalls++;

            if (_nextThrow is { } message)
            {
                _nextThrow = null;
                throw new InvalidOperationException(message);
            }

            if (_nextFailure is { } reason)
            {
                _nextFailure = null;
                return Task.FromResult(new ConnectionSessionConnectResult
                {
                    Success = false,
                    Error = reason == SessionConnectFailureReason.AuthenticationRequired
                        ? "Authentication is required: the connection presented no valid access token."
                        : $"rejected: {reason}",
                    FailureReason = reason,
                });
            }

            return _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence,
                clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions);
        }

        public Task ConnectAsync()
        {
            RedialCount++;
            return _inner.ConnectAsync();
        }

        public string ConnectionId => _inner.ConnectionId;
        public bool IsConnected => _inner.IsConnected;
        public void Dispose() => _inner.Dispose();
        public Task DisconnectAsync() => _inner.DisconnectAsync();
        public Task GracefulDisconnectAsync() => _inner.GracefulDisconnectAsync();
        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => _inner.RegisterClientSignatureAsync(sessionId, signature);
        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => _inner.SubscribeAsync(entityId, stateTypeId);
        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => _inner.UnsubscribeAsync(entityId, stateTypeId);
        public Task<SessionResponse> RpcCallAsync(RpcCallRequest request) => _inner.RpcCallAsync(request);
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => _inner.QueryCallAsync(request);
        public Task SignalCallAsync(SignalCallRequest request) => _inner.SignalCallAsync(request);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => _inner.SetDebugOptionsAsync(request);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
            => _inner.SendDesyncReportAsync(request);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, SharedMeta.Core.MetaConfigVersion version)
            => _inner.GetConfigDownloadUrlAsync(configTypeName, version);

        public event Action<SessionResponse>? OnBatch
        {
            add => _inner.OnBatch += value;
            remove => _inner.OnBatch -= value;
        }
        public event Action<SessionNotice>? OnNotice
        {
            add => _inner.OnNotice += value;
            remove => _inner.OnNotice -= value;
        }
        public event Action<string>? OnSessionTerminated
        {
            add => _inner.OnSessionTerminated += value;
            remove => _inner.OnSessionTerminated -= value;
        }
        public event Action<string>? OnRequireSessionReconnect
        {
            add { _inner.OnRequireSessionReconnect += value; _requireReconnect += value; }
            remove { _inner.OnRequireSessionReconnect -= value; _requireReconnect -= value; }
        }
        private Action<string>? _requireReconnect;
        public void RequireReconnect() => _requireReconnect?.Invoke("test");
        public event Action<TransportDisconnectReason>? OnDisconnected
        {
            add { _inner.OnDisconnected += value; _disconnected += value; }
            remove { _inner.OnDisconnected -= value; _disconnected -= value; }
        }
        private Action<TransportDisconnectReason>? _disconnected;
        public void Lose()
        {
            _inner.DisconnectAsync().GetAwaiter().GetResult();
            _disconnected?.Invoke(TransportDisconnectReason.NetworkError);
        }
        public event Action? OnReconnecting
        {
            add => _inner.OnReconnecting += value;
            remove => _inner.OnReconnecting -= value;
        }
        public event Action? OnReconnected
        {
            add => _inner.OnReconnected += value;
            remove => _inner.OnReconnected -= value;
        }
    }

    private async Task<(MetaClient Client, ScriptedAuthConnection Conn, List<string> Reauths)>
        ConnectAsync(string playerId, bool reacquireSucceeds = true, bool withHandler = true)
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ScriptedAuthConnection(server.CreateConnection());
        var reauths = new List<string>();

        var options = new MetaClientOptions
        {
            PlayerId = playerId,
            ClientAppVersion = "1.0.0",
            ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
        };
        if (withHandler)
        {
            options.OnConnectAuthFailedAsync = ex =>
            {
                reauths.Add(ex.Message);
                return Task.FromResult(reacquireSucceeds);
            };
        }

        // No service registration — these tests exercise the handshake/recovery path only.
        var client = new MetaClient(conn, new MemoryPackMetaSerializer(), options);
        await client.ConnectAsync();
        return (client, conn, reauths);
    }

    [Fact(Timeout = 60_000)]
    public async Task AuthenticationRequired_OnReconnect_ReacquiresAndRetries()
    {
        var (client, conn, reauths) = await ConnectAsync("reauth-" + Guid.NewGuid().ToString("N")[..8]);
        var redialsBefore = conn.RedialCount;

        conn.FailNextWith(SessionConnectFailureReason.AuthenticationRequired);
        await client.ResumeSessionAsync();

        Assert.Single(reauths);
        Assert.Contains("Authentication", reauths[0]);
        // SignalR reads its token during the handshake, so recovery must re-dial the transport —
        // invalidating the token source alone would retry with the same refused credential.
        Assert.Equal(redialsBefore + 1, conn.RedialCount);
        Assert.True(client.Dispatcher.IsSessionConnected);
    }

    [Fact(Timeout = 60_000)]
    public async Task LegacyThrownAuthError_IsTreatedAsAuthenticationRequired()
    {
        // Pre-0.37.2 servers threw HubException("Authentication is required") instead of answering.
        var (client, conn, reauths) = await ConnectAsync("legacy-" + Guid.NewGuid().ToString("N")[..8]);

        conn.ThrowOnNext("An unexpected error occurred invoking 'SessionConnect' on the server. " +
                         "HubException: Authentication is required");
        await client.ResumeSessionAsync();

        Assert.Single(reauths);
        Assert.True(client.Dispatcher.IsSessionConnected);
    }

    [Fact(Timeout = 60_000)]
    public async Task ReacquireDeclined_DoesNotRetry()
    {
        var (client, conn, reauths) = await ConnectAsync(
            "declined-" + Guid.NewGuid().ToString("N")[..8], reacquireSucceeds: false);
        var callsBefore = conn.SessionConnectCalls;

        conn.FailNextWith(SessionConnectFailureReason.AuthenticationRequired);
        await client.ResumeSessionAsync();

        Assert.Single(reauths);
        // Exactly one handshake attempt: the rejected one. No retry after a declined re-acquire.
        Assert.Equal(callsBefore + 1, conn.SessionConnectCalls);
        Assert.False(client.Dispatcher.IsSessionConnected);
    }

    [Fact(Timeout = 60_000)]
    public async Task NoRecoveryHandler_FailsWithoutLooping()
    {
        var (client, conn, reauths) = await ConnectAsync(
            "nohandler-" + Guid.NewGuid().ToString("N")[..8], withHandler: false);
        var callsBefore = conn.SessionConnectCalls;

        conn.FailNextWith(SessionConnectFailureReason.AuthenticationRequired);
        await client.ResumeSessionAsync();

        Assert.Empty(reauths);
        Assert.Equal(callsBefore + 1, conn.SessionConnectCalls);
        Assert.False(client.Dispatcher.IsSessionConnected);
    }

    [Fact(Timeout = 60_000)]
    public async Task IdentityUnknown_IsNotRetried()
    {
        // The account is gone, not the credential. Re-acquiring would produce a different PlayerId,
        // which the live session cannot adopt — every subscription is keyed to the old one.
        var (client, conn, reauths) = await ConnectAsync("ghost-" + Guid.NewGuid().ToString("N")[..8]);
        var callsBefore = conn.SessionConnectCalls;
        ConnectionStatus? lastStatus = null;
        client.OnConnectionStatusChanged += (s, _) => lastStatus = s;

        conn.FailNextWith(SessionConnectFailureReason.IdentityUnknown);
        await client.ResumeSessionAsync();

        Assert.Empty(reauths);
        Assert.Equal(callsBefore + 1, conn.SessionConnectCalls);
        Assert.Equal(ConnectionStatus.Failed, lastStatus);
    }

    private sealed class CountingTokenSource : SharedMeta.Core.Auth.IAccessTokenSource
    {
        public int Invalidations { get; private set; }
        public string? PlayerId { get; init; }
        public Task<string?> GetTokenAsync(CancellationToken cancellation = default) => Task.FromResult<string?>("token");
        public void Invalidate() => Invalidations++;
    }

    private (MetaClient Client, ScriptedAuthConnection Conn) CreateUnconnected(
        string playerId, SharedMeta.Core.Auth.IAccessTokenSource? tokenSource = null)
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var conn = new ScriptedAuthConnection(server.CreateConnection());
        var client = new MetaClient(conn, new MemoryPackMetaSerializer(), new MetaClientOptions
        {
            PlayerId = playerId,
            ClientAppVersion = "1.0.0",
            ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
            AccessTokenSource = tokenSource,
        });
        return (client, conn);
    }

    [Fact(Timeout = 60_000)]
    public async Task ColdConnect_Rejection_CarriesFailureReason()
    {
        // The game routes "account gone → clear token, log in again" on this reason; before it was
        // only in the message text of a plain InvalidOperationException.
        var (client, conn) = CreateUnconnected("cold-ghost-" + Guid.NewGuid().ToString("N")[..8]);
        conn.FailNextWith(SessionConnectFailureReason.IdentityUnknown);

        var ex = await Assert.ThrowsAsync<MetaSessionConnectException>(() => client.ConnectAsync());

        Assert.Equal(SessionConnectFailureReason.IdentityUnknown, ex.FailureReason);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }

    internal static readonly AsyncLocal<bool> CountTransitionsHere = new();

    [Fact(Timeout = 60_000)]
    public async Task Reconnect_IsRecordedAsTransitions()
    {
        using var listener = ListenToTransitions(out var transitions);
        CountTransitionsHere.Value = true;
        var (_, conn, _) = await ConnectAsync("transitions-" + Guid.NewGuid().ToString("N")[..8]);

        conn.RequireReconnect();
        while (transitions.Count < 4) await Task.Delay(20);

        Assert.Equal(("disconnected", "connecting"), transitions.First());
        Assert.Contains(transitions, t => t is { From: "connected", To: "reconnecting" });
        Assert.Equal("connected", transitions.Last().To);
        Assert.All(transitions.Zip(transitions.Skip(1)), pair => Assert.Equal(pair.First.To, pair.Second.From));
    }

    [Fact(Timeout = 60_000)]
    public async Task ColdConnect_Rejection_RecordsOneFailedTransition()
    {
        // A rejected SessionConnect recorded connecting → failed twice: once before the throw and
        // again in the catch that rethrows it.
        using var listener = ListenToTransitions(out var transitions);

        var (client, conn) = CreateUnconnected("cold-failcount-" + Guid.NewGuid().ToString("N")[..8]);
        conn.FailNextWith(SessionConnectFailureReason.IdentityUnknown);
        CountTransitionsHere.Value = true;

        await Assert.ThrowsAsync<MetaSessionConnectException>(() => client.ConnectAsync());

        // The connection that did open is closed again on the way, which is a part of the failure.
        Assert.Equal(new (string?, string?)[] { ("disconnected", "connecting"), ("connecting", "failed") }, transitions);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConnectionLostWhileConnectedIsReported_IsRecorded()
    {
        using var listener = ListenToTransitions(out var transitions);
        var (client, conn) = CreateUnconnected("lost-at-connect-" + Guid.NewGuid().ToString("N")[..8]);
        CountTransitionsHere.Value = true;
        client.OnConnectionStatusChanged += (status, _) =>
        {
            if (status == ConnectionStatus.Connected) conn.Lose();
        };

        await client.ConnectAsync();

        Assert.Equal(
            new (string?, string?)[] { ("disconnected", "connecting"), ("connecting", "connected"), ("connected", "disconnected") },
            transitions);
    }

    internal static System.Diagnostics.Metrics.MeterListener ListenToTransitions(
        out System.Collections.Concurrent.ConcurrentQueue<(string? From, string? To)> seen)
    {
        var transitions = seen = new();
        var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == SharedMeta.Client.Telemetry.SharedMetaClientMeters.MeterName
                && i.Name == "sharedmeta.client.connection.state.transition")
                l.EnableMeasurementEvents(i);
        };
        // The meter is process-wide; the AsyncLocal keeps other tests' connects out of the count.
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!CountTransitionsHere.Value) return;
            string? from = null, to = null;
            foreach (var t in tags)
            {
                if (t.Key == "from") from = t.Value as string;
                else if (t.Key == "to") to = t.Value as string;
            }
            transitions.Enqueue((from, to));
        });
        listener.Start();
        return listener;
    }

    [Fact(Timeout = 60_000)]
    public async Task ColdConnect_IdentityUnknown_DefaultRecoveryDoesNotRetry()
    {
        // Re-acquiring for the same PlayerId can't revive a deleted account, and a fresh login would
        // change the PlayerId under a client built for the old one — the caller must rebuild instead.
        var tokens = new CountingTokenSource { PlayerId = "p" };
        var (client, conn) = CreateUnconnected("cold-noretry-" + Guid.NewGuid().ToString("N")[..8], tokens);
        conn.FailNextWith(SessionConnectFailureReason.IdentityUnknown);

        await Assert.ThrowsAsync<MetaSessionConnectException>(() => client.ConnectAsync());

        Assert.Equal(0, tokens.Invalidations);
        Assert.Equal(1, conn.SessionConnectCalls);
    }

    [Fact(Timeout = 60_000)]
    public async Task ColdConnect_AuthenticationRequired_DefaultRecoveryRetriesOnce()
    {
        var tokens = new CountingTokenSource { PlayerId = "p" };
        var (client, conn) = CreateUnconnected("cold-retry-" + Guid.NewGuid().ToString("N")[..8], tokens);
        conn.FailNextWith(SessionConnectFailureReason.AuthenticationRequired);

        await client.ConnectAsync();

        Assert.Equal(1, tokens.Invalidations);
        Assert.Equal(2, conn.SessionConnectCalls);
        Assert.True(client.IsSessionConnected);
    }
}
