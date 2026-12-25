using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedMeta.Core.Transport
{
    /// <summary>
    /// The calls of a connection, for any transport that can offer the server's methods as an
    /// <see cref="IMetaHub"/>. What is left to the transport is its lifecycle and the events.
    /// </summary>
    public abstract class MetaHubConnection : IConnection
    {
        public abstract string ConnectionId { get; }
        public abstract bool IsConnected { get; }

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        public event Action<string>? OnSessionTerminated;
        public event Action<string>? OnRequireSessionReconnect;
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected;

        public abstract Task ConnectAsync();
        public abstract Task DisconnectAsync();
        public abstract Task GracefulDisconnectAsync();
        public abstract void Dispose();

        /// <summary>The server's methods. Throws <see cref="InvalidOperationException"/> when not connected.</summary>
        protected abstract IMetaHub RequireHub();

        /// <summary>Sent with the handshake when the caller names no version.</summary>
        protected virtual string? DefaultClientVersion => null;

        protected void RaiseBatch(SessionResponse message)
        {
            if (message.Operations is { Count: > 0 }) OnBatch?.Invoke(message);
        }

        protected void RaiseNotice(SessionNotice notice) => OnNotice?.Invoke(notice);
        protected void RaiseSessionTerminated(string reason) => OnSessionTerminated?.Invoke(reason);
        protected void RaiseRequireSessionReconnect(string reason) => OnRequireSessionReconnect?.Invoke(reason);
        protected void RaiseDisconnected(TransportDisconnectReason reason) => OnDisconnected?.Invoke(reason);
        protected void RaiseReconnecting() => OnReconnecting?.Invoke();
        protected void RaiseReconnected() => OnReconnected?.Invoke();

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0, string? clientAppVersion = null, ulong clientSignatureHash = 0, SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0, List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion, clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public async Task<ConnectionSessionConnectResult> SessionConnectAsync(string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion, ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId, List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        {
            return ToResult(await RequireHub().SessionConnect(new SessionConnectRequest
            {
                PlayerId = playerId,
                SessionId = sessionId,
                LastAcknowledgedSequence = lastAcknowledgedSequence,
                ClientVersion = clientAppVersion ?? DefaultClientVersion,
                ClientSignatureHash = clientSignatureHash,
                Mode = mode,
                LastCompletedRequestId = lastCompletedRequestId,
                ClaimedSubscriptions = claimedSubscriptions,
                ClientInstanceId = clientInstanceId,
            }).ConfigureAwait(false));
        }

        public async Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => await RequireHub().RegisterClientSignature(new RegisterClientSignatureRequest { SessionId = sessionId, Signature = signature }).ConfigureAwait(false);

        public async Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
            => ToResult(await RequireHub().Subscribe(new SubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId }).ConfigureAwait(false));

        public async Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId)
            => (await RequireHub().Unsubscribe(new UnsubscribeRequest { EntityId = entityId, StateTypeId = stateTypeId }).ConfigureAwait(false)).Success;

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
            => await RequireHub().RpcCall(request).ConfigureAwait(false);

        public async Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request)
            => await RequireHub().QueryCall(request).ConfigureAwait(false);

        // Not async, to throw at once when there is no connection: the task of a signal is seldom awaited.
        public Task SignalCallAsync(SignalCallRequest request) => RequireHub().SignalCall(request);

        public async Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request)
            => (await RequireHub().SetDebugOptions(request).ConfigureAwait(false)).Success;

        public async Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request)
            => await RequireHub().SendDesyncReport(request).ConfigureAwait(false);

        public async Task AcknowledgeSequenceAsync(long sequenceNumber)
            => await RequireHub().AcknowledgeSequence(new AcknowledgeRequest { SequenceNumber = sequenceNumber }).ConfigureAwait(false);

        public async Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
        {
            var response = await RequireHub().GetConfigDownloadUrl(new ConfigDownloadUrlRequest
            {
                ConfigTypeName = configTypeName,
                ConfigMajorVersion = version.Major,
                ConfigMinorVersion = version.Minor,
                ConfigPatchVersion = version.Patch,
            }).ConfigureAwait(false);
            if (!response.Success)
                throw new InvalidOperationException($"The server could not resolve the download URL of config {configTypeName} {version}: {response.Error}");
            return response.DownloadUrl;
        }

        public async Task<ResolveStatelessConfigVersionResponse> ResolveStatelessConfigVersionAsync(string configTypeName, string clientAppVersion)
            => await RequireHub().ResolveStatelessConfigVersion(new ResolveStatelessConfigVersionRequest { ConfigTypeName = configTypeName, ClientAppVersion = clientAppVersion }).ConfigureAwait(false);

        // JSON readers set a list to null when the server left it out, whatever the property's default.
        private static ConnectionSessionConnectResult ToResult(SessionConnectResponse response) => new ConnectionSessionConnectResult
        {
            Success = response.Success,
            Error = response.Error,
            SessionId = response.SessionId,
            IsNewSession = response.IsNewSession,
            MissedPackets = response.MissedPackets ?? new List<SessionResponse>(),
            ServerTimeTicks = response.ServerTimeTicks,
            Subscriptions = response.Subscriptions,
            ServerVersion = response.ServerVersion,
            MinClientVersion = response.MinClientVersion,
            MaxClientVersion = response.MaxClientVersion,
            NeedsSignatureRegistration = response.NeedsSignatureRegistration,
            ServerSignatureHash = response.ServerSignatureHash,
            Annotated = response.Annotated,
            FailureReason = response.FailureReason,
            DeepDesyncActive = response.DeepDesyncActive,
            SupportsTraceContext = response.SupportsTraceContext,
            SupportsIdempotentCalls = response.SupportsIdempotentCalls,
            LastDispatchedRequestId = response.LastDispatchedRequestId,
            OfflineReplayWindowTicks = response.OfflineReplayWindowTicks,
            Permissions = response.Permissions,
        };

        private static ConnectionSubscribeResult ToResult(SubscribeResponse response) => new ConnectionSubscribeResult
        {
            Success = response.Success,
            Error = response.Error,
            StateBytes = response.StateBytes ?? Array.Empty<byte>(),
            OptimisticRandomBytes = response.OptimisticRandomBytes,
            NamedRandomsBytes = response.NamedRandomsBytes,
            ConfigVersions = response.ConfigVersions,
            EntitySequenceNumber = response.EntitySequenceNumber,
            FeatureRequirement = response.FeatureRequirement,
            AugmentedCapabilities = response.AugmentedCapabilities,
            AppliedCallCounter = response.AppliedCallCounter,
            LastDispatchedRequestId = response.LastDispatchedRequestId,
            LastClientTimeTicks = response.LastClientTimeTicks,
            AppliedCrossCalls = response.AppliedCrossCalls,
            IsPermanentFailure = response.IsPermanentFailure,
        };
    }
}
