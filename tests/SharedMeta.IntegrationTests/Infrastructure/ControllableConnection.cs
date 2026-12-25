using SharedMeta.Core;
using SharedMeta.Core.Network;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>
/// Controllable wrapper over an <see cref="IConnection"/> that can simulate:
/// transport reconnect exhaustion, offline network outages, per-RPC drops, and 401 auth errors.
/// </summary>
internal sealed class ControllableConnection : IConnection
{
    private readonly InProcessServer _server;
    private volatile IConnection _inner;
    private int _rpcSendCount;
    private volatile bool _connected;

    public ControllableConnection(InProcessServer server)
    {
        _server = server;
        _inner = CreateInner();
    }

    // The server sees every return of the network as another connection, and what it still sends to the
    // one before reaches nobody.
    private IConnection CreateInner()
    {
        var inner = _server.CreateConnection();
        bool IsCurrent() => _connected && ReferenceEquals(inner, _inner);
        inner.OnBatch += r => { if (IsCurrent() && !HoldPushes) OnBatch?.Invoke(r); };
        inner.OnNotice += n => { if (IsCurrent()) OnNotice?.Invoke(n); };
        inner.OnSessionTerminated += async reason =>
        {
            if (BeforeSessionEnd is { } before) await before().ConfigureAwait(false);
            if (IsCurrent()) OnSessionTerminated?.Invoke(reason);
        };
        inner.OnRequireSessionReconnect += reason => { if (IsCurrent()) OnRequireSessionReconnect?.Invoke(reason); };
        return inner;
    }

    public bool NetworkAvailable = true;
    public bool DropRpcCalls;

    /// <summary>The server runs every call and its answer never arrives.</summary>
    public bool LoseAnswers;

    /// <summary>What the server sends on its own never arrives.</summary>
    public bool HoldPushes;

    /// <summary>Awaited before a subscribe answer is handed to the client: its snapshot is taken already.</summary>
    public Func<string, ushort, Task>? BeforeSubscribeAnswer;

    /// <summary>Awaited before an answer is handed to the client: the server ran the call already.</summary>
    public Func<RpcCallRequest, Task>? BeforeRpcAnswer;

    /// <summary>
    /// Awaited before the client is told that its session is over. With polling the notice comes on its
    /// own way, after the answers it was sent before.
    /// </summary>
    public Func<Task>? BeforeSessionEnd;

    /// <summary>Awaited before the answer to a handshake is handed to the client.</summary>
    public Func<Task>? BeforeSessionAnswer;

    /// <summary>Awaited while the transport connects.</summary>
    public Func<Task>? BeforeConnected;

    private readonly System.Collections.Concurrent.ConcurrentQueue<RpcCallRequest> _calls = new();
    public IReadOnlyList<RpcCallRequest> Calls => _calls.ToArray();
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string EntityId, ushort StateTypeId)> _subscribes = new();
    public IReadOnlyList<(string EntityId, ushort StateTypeId)> Subscribes => _subscribes.ToArray();
    public string? UnavailableEntityId;

    /// <summary>The server refuses this one for good.</summary>
    public string? RefusedEntityId;

    public bool RejectConnectWith401;
    public ConnectionSessionConnectResult? ForcedSessionConnectResult;
    public bool StartNewFailsOnly;
    private int _sessionConnectCount;
    public int RpcSendCount => Volatile.Read(ref _rpcSendCount);
    public int SessionConnectCount => Volatile.Read(ref _sessionConnectCount);

    public void SimulateReconnectExhausted()
    {
        NetworkAvailable = false;
        _connected = false;
        OnReconnecting?.Invoke();
        OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError);
    }

    /// <summary>The transport lost the network, but still has a connection to send over, as polling does.</summary>
    public void SimulateInterruption() => OnReconnecting?.Invoke();

    public void SimulateClose()
    {
        _connected = false;
        OnDisconnected?.Invoke(TransportDisconnectReason.ServerDisconnect);
    }

    /// <summary>The transport drops and comes back by itself; what the server bound to it before is gone.</summary>
    public async Task SimulateDropAndReturnAsync()
    {
        _connected = false;
        OnReconnecting?.Invoke();
        await ConnectAsync();
        OnReconnected?.Invoke();
    }

    /// <summary>Answers the next call instead of the server, which does not get it.</summary>
    public Func<Task<SessionResponse>>? AnswerNextRpc { get; set; }

    public string ConnectionId => _inner.ConnectionId;
    public bool IsConnected => _connected && _inner.IsConnected;

    public async Task ConnectAsync()
    {
        if (!NetworkAvailable) throw new IOException("Network unreachable");
        if (RejectConnectWith401) throw new HttpRequestException("401 Unauthorized");
        if (_connected) return;
        if (BeforeConnected is { } before) await before().ConfigureAwait(false);
        if (_inner.IsConnected) _inner = CreateInner();
        await _inner.ConnectAsync();
        _connected = true;
    }

    public async Task DisconnectAsync()
    {
        _connected = false;
        await _inner.DisconnectAsync();
    }

    public Task GracefulDisconnectAsync() => _inner.GracefulDisconnectAsync();

    public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
    {
        Interlocked.Increment(ref _rpcSendCount);
        if (!NetworkAvailable || DropRpcCalls || !_connected)
            throw new IOException("Transport offline");
        _calls.Enqueue(request);
        if (AnswerNextRpc is { } answerNext)
        {
            AnswerNextRpc = null;
            return await answerNext().ConfigureAwait(false);
        }
        var lost = LoseAnswers;
        var answer = await _inner.RpcCallAsync(request).ConfigureAwait(false);
        if (lost || LoseAnswers) throw new IOException("Answer lost");
        if (BeforeRpcAnswer is { } before) await before(request).ConfigureAwait(false);
        return answer;
    }

    /// <summary>Delivers a notice as if the server had sent it.</summary>
    public void Push(SessionNotice notice) => OnNotice?.Invoke(notice);

    /// <summary>Tells the client that its session is over as if the server had.</summary>
    public void PushSessionEnd(string reason) => OnSessionTerminated?.Invoke(reason);

    public Task<ConnectionSessionConnectResult> SessionConnectAsync(
        string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
        string? clientAppVersion = null, ulong clientSignatureHash = 0,
        SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
        List<SubscriptionClaim>? claimedSubscriptions = null)
        => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
            clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

    public async Task<ConnectionSessionConnectResult> SessionConnectAsync(
        string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion,
        ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId,
        List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
    {
        Interlocked.Increment(ref _sessionConnectCount);
        if (ForcedSessionConnectResult != null && (!StartNewFailsOnly || mode == SessionConnectMode.StartNew))
            return ForcedSessionConnectResult;
        ThrowIfOffline();
        // A network does not need the game thread to bring the answer.
        var answer = await Task.Run(() => _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
            clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId)).ConfigureAwait(false);
        if (BeforeSessionAnswer is { } before) await before().ConfigureAwait(false);
        return answer;
    }

    // Like the real transports, which refuse to send anything over a connection that is gone.
    private void ThrowIfOffline()
    {
        if (!_connected) throw new IOException("Transport offline");
    }

    public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
        => _inner.RegisterClientSignatureAsync(sessionId, signature);
    public async Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
    {
        if (entityId == UnavailableEntityId)
            return new ConnectionSubscribeResult { Success = false, Error = "State failed to load" };
        if (entityId == RefusedEntityId)
            return new ConnectionSubscribeResult { Success = false, Error = "Access revoked", IsPermanentFailure = true };
        ThrowIfOffline();
        _subscribes.Enqueue((entityId, stateTypeId));
        var answer = await _inner.SubscribeAsync(entityId, stateTypeId);
        if (BeforeSubscribeAnswer is { } before) await before(entityId, stateTypeId);
        return answer;
    }
    public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => _inner.UnsubscribeAsync(entityId, stateTypeId);
    public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => _inner.QueryCallAsync(request);
    public Task SignalCallAsync(SignalCallRequest request) => _inner.SignalCallAsync(request);
    public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => _inner.SetDebugOptionsAsync(request);
    public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => _inner.SendDesyncReportAsync(request);
    public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
    public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
        => _inner.GetConfigDownloadUrlAsync(configTypeName, version);
    public void Dispose() => _inner.Dispose();

    public event Action<SessionResponse>? OnBatch;
    public event Action<SessionNotice>? OnNotice;
    public event Action<string>? OnSessionTerminated;
    public event Action<string>? OnRequireSessionReconnect;
    public event Action<TransportDisconnectReason>? OnDisconnected;
    public event Action? OnReconnecting;
    public event Action? OnReconnected;
}
