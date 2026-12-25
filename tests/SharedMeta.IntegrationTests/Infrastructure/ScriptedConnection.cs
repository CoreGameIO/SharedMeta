using System.Collections.Concurrent;
using SharedMeta.Core.Transport;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>Connection with no server behind it: every answer and push is scripted by the test.</summary>
internal sealed class ScriptedConnection : IConnection
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SessionResponse>> _rpcs = new();

    public ClientSignatureAnnotated? Annotated { get; init; }
    public ConnectionSessionConnectResult? NextConnect { get; set; }
    public ConnectionSubscribeResult? NextSubscribe { get; set; }
    public ConcurrentBag<long> Acks { get; } = new();
    public TaskCompletionSource AckSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int RequireReconnectHandlers => _requireReconnect?.GetInvocationList().Length ?? 0;

    public void Push(SessionResponse response) => OnBatch?.Invoke(response);

    public void CompleteRpc(long requestId, SessionResponse response) => Rpc(requestId).TrySetResult(response);

    private TaskCompletionSource<SessionResponse> Rpc(long requestId)
        => _rpcs.GetOrAdd(requestId, _ => new TaskCompletionSource<SessionResponse>());

    /// <summary>How many times each request id was sent (first send plus resends).</summary>
    public ConcurrentDictionary<long, int> Sends { get; } = new();

    /// <summary>Requests that answer at once with this response instead of waiting for CompleteRpc.</summary>
    public Func<RpcCallRequest, SessionResponse?>? AnswerImmediately { get; set; }

    /// <summary>The next send throws, as a request that failed on the wire.</summary>
    public bool FailNextSend { get; set; }

    public Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
    {
        Sends.AddOrUpdate(request.RequestId, 1, (_, n) => n + 1);
        if (FailNextSend)
        {
            FailNextSend = false;
            return Task.FromException<SessionResponse>(new System.Net.Http.HttpRequestException("scripted send failure"));
        }
        if (AnswerImmediately?.Invoke(request) is { } answer) return Task.FromResult(answer);
        return Rpc(request.RequestId).Task;
    }

    public ResolveStatelessConfigVersionResponse? StatelessAnswer { get; set; }

    public Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion)
        => Task.FromResult(StatelessAnswer ?? throw new InvalidOperationException("no scripted stateless answer"));

    public bool FailConnect { get; set; }

    public void RaiseReconnected() => OnReconnectedHandlers?.Invoke();

    public Task<ConnectionSessionConnectResult> SessionConnectAsync(
        string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
        string? clientAppVersion = null, ulong clientSignatureHash = 0,
        SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
        List<SubscriptionClaim>? claimedSubscriptions = null)
    {
        BeforeConnectAnswer?.Invoke();
        return Task.FromResult(ConnectQueue.TryDequeue(out var queued) ? queued
            : NextConnect ?? throw new InvalidOperationException("no scripted connect"));
    }

    /// <summary>What the server sends before its answer to SessionConnect is taken.</summary>
    public Action? BeforeConnectAnswer { get; set; }

    /// <summary>Answers for the next SessionConnect calls, in order; NextConnect once empty.</summary>
    public ConcurrentQueue<ConnectionSessionConnectResult> ConnectQueue { get; } = new();

    /// <summary>Answers subscribes instead of <see cref="NextSubscribe"/>.</summary>
    public Func<string, Task<ConnectionSubscribeResult>>? AnswerSubscribe { get; set; }

    public void Notify(SessionNotice notice) => OnNotice?.Invoke(notice);

    public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
        => AnswerSubscribe != null ? AnswerSubscribe(entityId) : Task.FromResult(NextSubscribe ?? throw new InvalidOperationException("no scripted subscribe"));

    public Task AcknowledgeSequenceAsync(long sequenceNumber)
    {
        Acks.Add(sequenceNumber);
        AckSent.TrySetResult();
        return Task.CompletedTask;
    }

    public string ConnectionId => "scripted";
    public bool IsConnected { get; set; } = true;
    public Task ConnectAsync() => FailConnect
        ? Task.FromException(new InvalidOperationException("scripted connect failure"))
        : Task.CompletedTask;
    public int Disconnects { get; private set; }
    public bool FailDisconnect { get; set; }
    public Task DisconnectAsync()
    {
        Disconnects++;
        return FailDisconnect ? Task.FromException(new IOException("scripted disconnect failure")) : Task.CompletedTask;
    }
    public Task GracefulDisconnectAsync() => Task.CompletedTask;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
    public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => Task.FromResult(true);
    public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => throw new NotSupportedException();
    public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => Task.FromResult(false);
    public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => throw new NotSupportedException();
    public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, SharedMeta.Core.MetaConfigVersion version) => Task.FromResult<string?>(null);

    private Action<string>? _requireReconnect;
    public event Action<SessionResponse>? OnBatch;
    public event Action<SessionNotice>? OnNotice;
    public event Action<string>? OnSessionTerminated { add { } remove { } }
    public event Action<string>? OnRequireSessionReconnect
    {
        add => _requireReconnect += value;
        remove => _requireReconnect -= value;
    }
    public event Action<TransportDisconnectReason>? OnDisconnected;
    /// <summary>The connection ends; the test sets <see cref="IsConnected"/> itself if it matters.</summary>
    public void Disconnect(TransportDisconnectReason reason) => OnDisconnected?.Invoke(reason);
    public event Action? OnReconnecting { add { } remove { } }
    private Action? OnReconnectedHandlers;
    public event Action? OnReconnected
    {
        add => OnReconnectedHandlers += value;
        remove => OnReconnectedHandlers -= value;
    }
}
