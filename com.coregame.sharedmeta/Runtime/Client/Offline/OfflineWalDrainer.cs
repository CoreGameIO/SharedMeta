using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Auth;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>What became of the calls given to <see cref="OfflineWalDrainer"/>.</summary>
    internal sealed class OfflineDrainResult
    {
        public OfflineDrainResult(IEnumerable<OfflineWalEntry> calls) => Unsent = calls.OrderBy(e => e.CallCounter).ToList();

        /// <summary>Calls without an answer, in order.</summary>
        public List<OfflineWalEntry> Unsent { get; }

        /// <summary>Calls the server refused.</summary>
        public List<(OfflineWalEntry Call, string Reason)> Dropped { get; } = new();

        /// <summary>Set when the server does not serve the old build, so <see cref="Unsent"/> can never be sent.</summary>
        public string? BuildRejection { get; set; }

        /// <summary>The server does not allow offline play, so <see cref="Unsent"/> will never be taken.</summary>
        public bool OfflineRefused { get; set; }

        /// <summary>Set when the attempt broke off: <see cref="Unsent"/> has to be kept.</summary>
        public Exception? Failure { get; set; }
    }

    /// <summary>
    /// Sends the calls saved by a previous build of the app, in a session of their own opened under that
    /// build's version, signature and client instance id. Nothing is predicted locally: this build may
    /// not have the methods. Only talks to the server; what follows from the result is the caller's.
    /// </summary>
    internal static class OfflineWalDrainer
    {
        /// <summary>Uses the connected <paramref name="connection"/> and leaves it without a session. Does not throw.</summary>
        public static async Task<OfflineDrainResult> DrainAsync(
            IConnection connection,
            IMetaSerializer serializer,
            string playerId,
            OfflineWalHeader header,
            IReadOnlyList<OfflineWalEntry> calls,
            Func<Exception, bool> isNetworkError)
        {
            var result = new OfflineDrainResult(calls);
            bool sessionOpened = false;
            try
            {
                var connect = await connection.SessionConnectAsync(
                    playerId,
                    sessionId: null,
                    lastAcknowledgedSequence: 0,
                    clientAppVersion: header.ClientAppVersion,
                    clientSignatureHash: header.ClientSignatureHash,
                    mode: SessionConnectMode.StartNew,
                    lastCompletedRequestId: 0,
                    claimedSubscriptions: null,
                    clientInstanceId: header.ClientInstanceId);
                sessionOpened = connect.Success;

                result.OfflineRefused = connect.Success && connect.OfflineReplayWindowTicks == 0;
                if (!result.OfflineRefused)
                {
                    var capabilities = await AcceptBuildAsync(connection, serializer, header, connect, result);
                    if (result.BuildRejection == null)
                        await SendAsync(connection, capabilities, result);
                }
            }
            catch (Exception ex)
            {
                result.Failure = ex is OfflineWalDrainException or MetaSessionConnectException || AuthFailureHeuristic.LooksLikeAuthFailure(ex)
                    ? ex
                    : new OfflineWalDrainException(ex.Message, result.Unsent.Count, serverResponded: !isNetworkError(ex), ex);
            }

            if (sessionOpened)
            {
                try { if (connection.IsConnected) await connection.GracefulDisconnectAsync(); }
                catch { /* the server ends the session by itself */ }
            }
            return result;
        }

        private static async Task<ClientSignatureAnnotated?> AcceptBuildAsync(IConnection connection, IMetaSerializer serializer,
            OfflineWalHeader header, ConnectionSessionConnectResult connect, OfflineDrainResult result)
        {
            if (!connect.Success)
            {
                // Credential and account rejections say nothing about the build: they go to
                // MetaClient.ConnectAsync's auth recovery.
                if (connect.FailureReason is SessionConnectFailureReason.AuthenticationRequired
                    or SessionConnectFailureReason.IdentityUnknown)
                    throw new MetaSessionConnectException(connect.FailureReason, connect.Error);
                if (SessionConnectFailure.ReasonOf(connect) != SessionConnectFailureReason.ClientRejected)
                    throw ServerFailure(connect.Error, result);

                result.BuildRejection = connect.Error ?? "Server rejected old build";
                return null;
            }
            if (!connect.NeedsSignatureRegistration) return connect.Annotated;

            if (UnpackSignature(serializer, header) is not { } signature)
            {
                result.BuildRejection = "Server requested phase-2 signature registration for old build, but no persisted MetaClientSignature was found.";
                return null;
            }
            var registration = await connection.RegisterClientSignatureAsync(connect.SessionId, signature);
            // The server never refuses a signature here, it only fails to store one.
            if (!registration.Success) throw ServerFailure(registration.Error, result);
            return registration.Annotated;
        }

        private static MetaClientSignature? UnpackSignature(IMetaSerializer serializer, OfflineWalHeader header)
        {
            if (header.ClientSignatureBytes is not { Length: > 0 }) return null;
            try { return serializer.Unpack<MetaClientSignature>(header.ClientSignatureBytes); }
            catch (Exception ex)
            {
                MetaLog.Warning($"[OfflineWalDrainer] Failed to unpack the saved MetaClientSignature: {ex.Message}");
                return null;
            }
        }

        private static async Task SendAsync(IConnection connection, ClientSignatureAnnotated? capabilities, OfflineDrainResult result)
        {
            // Null for an entity the server refuses to open.
            var appliedUpTo = new Dictionary<(string EntityId, ushort StateTypeId), long?>();
            foreach (var call in result.Unsent)
            {
                var key = (call.EntityId, call.StateTypeId);
                if (appliedUpTo.ContainsKey(key)) continue;

                var subscription = await connection.SubscribeAsync(call.EntityId, call.StateTypeId);
                if (subscription.Success)
                    appliedUpTo[key] = subscription.AppliedCallCounter;
                else if (subscription.IsPermanentFailure || subscription.FeatureRequirement != null)
                    appliedUpTo[key] = null;
                else
                    throw ServerFailure(subscription.Error, result);
            }

            long requestId = 0;
            long acknowledged = 0;
            foreach (var call in result.Unsent.ToList())
            {
                string? refusal = null;
                if (appliedUpTo[(call.EntityId, call.StateTypeId)] is not { } applied)
                    refusal = "Entity subscribe refused during upgrade drain";
                else if (call.CallCounter > applied)
                {
                    if (CapabilitiesGate.IsRejected(capabilities, call.MethodId))
                        refusal = "Method rejected for old client signature";
                    else
                    {
                        var response = await connection.RpcCallAsync(ToRequest(call, ++requestId, acknowledged));
                        acknowledged = Math.Max(acknowledged, response.SequenceNumber);
                        // These are about the session, not about the call.
                        if (response.HasError && response.ErrorKind is SessionErrorKind.Retryable
                                or SessionErrorKind.SessionNotConnected or SessionErrorKind.SessionSuperseded)
                            throw ServerFailure(response.Error, result);
                        refusal = RefusalIn(response, requestId);
                    }
                }

                result.Unsent.Remove(call);
                if (refusal != null) result.Dropped.Add((call, refusal));
            }
        }

        private static RpcCallRequest ToRequest(OfflineWalEntry call, long requestId, long acknowledged) => new()
        {
            EntityId = call.EntityId,
            StateTypeId = call.StateTypeId,
            RequestId = requestId,
            MethodId = call.MethodId,
            Payload = call.Payload,
            LastAcknowledgedSequence = acknowledged,
            IsCrossOptimistic = call.IsCrossOptimistic,
            ServerTimeTicks = call.ServerTimeTicks,
            TraceParent = call.TraceParent,
            CallCounter = call.CallCounter,
        };

        private static string? RefusalIn(SessionResponse response, long requestId)
        {
            if (response.HasError) return response.Error ?? "RPC error during upgrade drain";
            if (response.Operations != null)
                foreach (var op in response.Operations)
                    if (op.RequestId == requestId && op.HasError) return op.ErrorMessage ?? "Method error during upgrade drain";
            return null;
        }

        private static OfflineWalDrainException ServerFailure(string? error, OfflineDrainResult result)
            => new(error ?? "unknown server error", result.Unsent.Count, serverResponded: true);
    }
}
