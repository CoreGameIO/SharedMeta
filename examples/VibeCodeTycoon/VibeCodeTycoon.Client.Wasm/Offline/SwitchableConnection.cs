using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace VibeCodeTycoon.Client.Offline;

/// <summary>
/// A transport with an "airplane mode" switch. While it is off the client sees exactly what a lost
/// network looks like: the connection drops, and every attempt to dial again fails.
/// </summary>
public sealed class SwitchableConnection : IConnection
{
    private readonly IConnection _inner;
    private bool _connected;

    public bool IsOnline { get; private set; }

    public SwitchableConnection(IConnection inner, bool online)
    {
        _inner = inner;
        IsOnline = online;
        _inner.OnBatch += r => { if (_connected) OnBatch?.Invoke(r); };
        _inner.OnNotice += n => { if (_connected) OnNotice?.Invoke(n); };
        _inner.OnSessionTerminated += r => { if (_connected) OnSessionTerminated?.Invoke(r); };
        _inner.OnRequireSessionReconnect += r => { if (_connected) OnRequireSessionReconnect?.Invoke(r); };
        _inner.OnReconnecting += () => { if (_connected) OnReconnecting?.Invoke(); };
        _inner.OnReconnected += () => { if (_connected) OnReconnected?.Invoke(); };
        _inner.OnDisconnected += reason =>
        {
            if (!_connected) return;
            _connected = false;
            OnDisconnected?.Invoke(reason);
        };
    }

    public string ConnectionId => _inner.ConnectionId;
    public bool IsConnected => _connected && _inner.IsConnected;

    /// <summary>Allows dialling again. The client connects on its next probe or on TryReconnectNowAsync.</summary>
    public void GoOnline() => IsOnline = true;

    /// <summary>Drops the connection and refuses new ones until <see cref="GoOnline"/>.</summary>
    public Task GoOfflineAsync()
    {
        IsOnline = false;
        return DropAsync();
    }

    /// <summary>Drops the connection as a network failure would; dialling again is still allowed.</summary>
    public async Task DropAsync()
    {
        if (!_connected) return;
        _connected = false;
        OnReconnecting?.Invoke();
        OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError);
        await _inner.DisconnectAsync();
    }

    public async Task ConnectAsync()
    {
        ThrowIfSwitchedOff();
        await _inner.ConnectAsync();
        if (!IsOnline)
        {
            await _inner.DisconnectAsync();
            ThrowIfSwitchedOff();
        }
        _connected = true;
    }

    public Task DisconnectAsync()
    {
        _connected = false;
        return _inner.DisconnectAsync();
    }

    public Task GracefulDisconnectAsync() => _connected ? _inner.GracefulDisconnectAsync() : Task.CompletedTask;

    public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0, string? clientAppVersion = null, ulong clientSignatureHash = 0, SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0, List<SubscriptionClaim>? claimedSubscriptions = null)
        => Live.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions);

    public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        => Live.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId);

    public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
        => Live.RegisterClientSignatureAsync(sessionId, signature);

    public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId) => Live.SubscribeAsync(entityId, stateTypeId);
    public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => Live.UnsubscribeAsync(entityId, stateTypeId);
    public Task<SessionResponse> RpcCallAsync(RpcCallRequest request) => Live.RpcCallAsync(request);
    public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => Live.QueryCallAsync(request);
    public Task SignalCallAsync(SignalCallRequest request) => Live.SignalCallAsync(request);
    public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => Live.SetDebugOptionsAsync(request);
    public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => Live.SendDesyncReportAsync(request);
    public Task AcknowledgeSequenceAsync(long sequenceNumber) => Live.AcknowledgeSequenceAsync(sequenceNumber);
    public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version) => Live.GetConfigDownloadUrlAsync(configTypeName, version);
    public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion) => Live.ResolveStatelessConfigVersionAsync(configTypeName, clientAppVersion);

    public event Action<SessionResponse>? OnBatch;
    public event Action<SessionNotice>? OnNotice;
    public event Action<string>? OnSessionTerminated;
    public event Action<string>? OnRequireSessionReconnect;
    public event Action<TransportDisconnectReason>? OnDisconnected;
    public event Action? OnReconnecting;
    public event Action? OnReconnected;

    public void Dispose()
    {
        _connected = false;
        _inner.Dispose();
    }

    private IConnection Live => _connected ? _inner : throw new IOException("The network is unavailable.");

    private void ThrowIfSwitchedOff()
    {
        if (!IsOnline) throw new IOException("Airplane mode is on.");
    }
}
