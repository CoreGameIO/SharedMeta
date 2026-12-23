using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>
    /// Headless WAL drainer used when the app was upgraded (<c>ClientSignatureHash</c> or
    /// <c>ClientAppVersion</c> changed) while a persisted WAL from the previous build is still
    /// non-empty. Runs over the already-connected <see cref="IConnection"/> before
    /// <see cref="MetaClient"/> opens its normal session or exposes any entities to game code:
    /// <list type="number">
    ///   <item>Connects a temporary session under the persisted old <c>(ClientAppVersion, MetaClientSignature, ClientInstanceId)</c>.</item>
    ///   <item>Subscribes to each entity referenced in the WAL and reads <c>AppliedCallCounter</c>.</item>
    ///   <item>Sends unapplied raw WAL payloads in ascending <c>CallCounter</c> order without local <c>Repredict</c>.</item>
    ///   <item>Closes the drain session cleanly and deletes the old WAL, header, and checkpoints.</item>
    /// </list>
    /// Falls back to discarding the old WAL + notifying <see cref="IOfflineSyncListener.OnWalDiscardedVersionMismatch"/>
    /// if the server refuses the old client build
    /// (<see cref="SessionConnectFailureReason.ClientRejected"/>, e.g. below <c>MinClientVersion</c>).
    /// Any other failure keeps the WAL for the next attempt.
    /// </summary>
    internal static class OfflineWalDrainer
    {
        /// <summary>
        /// Drains (or discards on rejection/policy) an old-version WAL over an already-connected
        /// <paramref name="connection"/>. Returns <c>null</c> when completed or discarded, with the
        /// old WAL and checkpoints cleared on disk; on a transient transport or server failure
        /// returns it and leaves the WAL on disk. Settled entries are removed from
        /// <paramref name="entries"/>, so a retry with the same list continues where this one stopped.
        /// </summary>
        public static async Task<OfflineWalDrainException?> DrainAsync(
            IConnection connection,
            IMetaSerializer serializer,
            IOfflineStorage storage,
            string playerId,
            OfflineWalHeader header,
            List<OfflineWalEntry> entries,
            WalVersionMismatchPolicy policy,
            IOfflineSyncListener? listener,
            Func<Exception, bool> isNetworkError)
        {
            OfflineWalDrainException ServerFailure(string? error)
                => new(error ?? "unknown server error", entries.Count, serverResponded: true);

            if (entries.Count == 0)
            {
                storage.ClearWalAndHeader(playerId);
                storage.DeleteAllCheckpoints(playerId);
                return null;
            }

            if (policy == WalVersionMismatchPolicy.Discard)
            {
                MetaLog.Warning($"[OfflineWalDrainer] Discarding {entries.Count} WAL entries from previous build (policy=Discard).");
                storage.ClearWalAndHeader(playerId);
                storage.DeleteAllCheckpoints(playerId);
                NotifyDiscarded(listener, "WalVersionMismatchPolicy.Discard", entries.Count);
                return null;
            }

            MetaClientSignature? oldSignature = null;
            if (header.ClientSignatureBytes is { Length: > 0 })
            {
                try { oldSignature = serializer.Unpack<MetaClientSignature>(header.ClientSignatureBytes); }
                catch (Exception ex)
                {
                    MetaLog.Warning($"[OfflineWalDrainer] Failed to unpack persisted old MetaClientSignature: {ex.Message}");
                }
            }

            bool drainSessionOpened = false;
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

                if (!connect.Success)
                {
                    // Credential and account rejections say nothing about the build: they go to
                    // MetaClient.ConnectAsync's auth recovery, and the WAL stays.
                    if (connect.FailureReason is SessionConnectFailureReason.AuthenticationRequired
                        or SessionConnectFailureReason.IdentityUnknown)
                        throw new MetaSessionConnectException(connect.FailureReason, connect.Error);

                    if (SessionConnectFailure.ReasonOf(connect) != SessionConnectFailureReason.ClientRejected)
                    {
                        MetaLog.Warning($"[OfflineWalDrainer] Server could not open the drain session ({connect.Error}) — keeping old WAL for retry.");
                        return ServerFailure(connect.Error);
                    }

                    var reason = connect.Error ?? "Server rejected old build";
                    MetaLog.Warning($"[OfflineWalDrainer] Old build rejected by server ({reason}) — discarding {entries.Count} WAL entries.");
                    storage.ClearWalAndHeader(playerId);
                    storage.DeleteAllCheckpoints(playerId);
                    NotifyDiscarded(listener, reason, entries.Count);
                    return null;
                }

                drainSessionOpened = true;
                var annotated = connect.Annotated;

                if (connect.NeedsSignatureRegistration)
                {
                    if (oldSignature == null)
                    {
                        var reason = "Server requested phase-2 signature registration for old build, but no persisted MetaClientSignature was found.";
                        MetaLog.Warning($"[OfflineWalDrainer] {reason} Discarding {entries.Count} WAL entries.");
                        await SafeGracefulDisconnectAsync(connection);
                        storage.ClearWalAndHeader(playerId);
                        storage.DeleteAllCheckpoints(playerId);
                        NotifyDiscarded(listener, reason, entries.Count);
                        return null;
                    }

                    var reg = await connection.RegisterClientSignatureAsync(connect.SessionId, oldSignature);
                    if (!reg.Success)
                    {
                        // The server never refuses a signature here, it only fails to store one.
                        MetaLog.Warning($"[OfflineWalDrainer] Signature registration for the old build failed ({reg.Error}) — keeping old WAL for retry.");
                        await SafeGracefulDisconnectAsync(connection);
                        return ServerFailure(reg.Error);
                    }
                    annotated = reg.Annotated;
                }

                var ordered = entries.OrderBy(e => e.CallCounter).ToList();

                // Subscribe to every entity referenced in the old WAL using the old build's StateTypeId.
                var appliedByEntity = new Dictionary<(string EntityId, ushort StateTypeId), long>();
                var failedEntities = new HashSet<(string EntityId, ushort StateTypeId)>();
                foreach (var entry in ordered)
                {
                    var key = (entry.EntityId, entry.StateTypeId);
                    if (appliedByEntity.ContainsKey(key) || failedEntities.Contains(key)) continue;

                    var sub = await connection.SubscribeAsync(entry.EntityId, entry.StateTypeId);
                    if (!sub.Success)
                    {
                        if (sub.IsPermanentFailure || sub.FeatureRequirement != null)
                        {
                            failedEntities.Add(key);
                            MetaLog.Warning($"[OfflineWalDrainer] Old-build subscribe to '{entry.EntityId}' permanently refused ({sub.Error}) — dropping its WAL entries.");
                            continue;
                        }

                        // Transient server error (silo restart, Orleans timeout, re-handshake):
                        // abort the drain and keep the old WAL intact on disk for the next retry.
                        MetaLog.Warning($"[OfflineWalDrainer] Transient subscribe failure for '{entry.EntityId}' ({sub.Error}) — keeping old WAL for retry.");
                        await SafeGracefulDisconnectAsync(connection);
                        return ServerFailure(sub.Error);
                    }
                    appliedByEntity[key] = sub.AppliedCallCounter;
                }

                long requestId = 0;
                long lastAckSeq = 0;
                int drained = 0;
                foreach (var entry in ordered)
                {
                    var key = (entry.EntityId, entry.StateTypeId);
                    if (failedEntities.Contains(key))
                    {
                        NotifyDropped(listener, entry.EntityId, entry.MethodId, "Entity subscribe refused during upgrade drain");
                        entries.Remove(entry);
                        continue;
                    }

                    if (appliedByEntity.TryGetValue(key, out var appliedCounter) && entry.CallCounter <= appliedCounter)
                    {
                        entries.Remove(entry);
                        continue;
                    }

                    if (CapabilitiesGate.IsRejected(annotated, entry.MethodId))
                    {
                        NotifyDropped(listener, entry.EntityId, entry.MethodId, "Method rejected for old client signature");
                        entries.Remove(entry);
                        continue;
                    }

                    var response = await connection.RpcCallAsync(new RpcCallRequest
                    {
                        EntityId = entry.EntityId,
                        StateTypeId = entry.StateTypeId,
                        RequestId = ++requestId,
                        MethodId = entry.MethodId,
                        Payload = entry.Payload,
                        LastAcknowledgedSequence = lastAckSeq,
                        IsCrossOptimistic = entry.IsCrossOptimistic,
                        ServerTimeTicks = entry.ServerTimeTicks,
                        TraceParent = entry.TraceParent,
                        CallCounter = entry.CallCounter,
                        PreserveOfflineTime = entry.PreserveOfflineTime,
                    });

                    if (response.SequenceNumber > lastAckSeq)
                        lastAckSeq = response.SequenceNumber;

                    if (response.HasError)
                    {
                        if (response.ErrorKind == SessionErrorKind.Retryable
                            || response.ErrorKind == SessionErrorKind.SessionNotConnected)
                        {
                            // Transient failure: close temporary drain session and keep remaining WAL intact for the next attempt.
                            await SafeGracefulDisconnectAsync(connection);
                            return ServerFailure(response.Error);
                        }
                        NotifyDropped(listener, entry.EntityId, entry.MethodId, response.Error ?? "RPC error during upgrade drain");
                        entries.Remove(entry);
                        continue;
                    }

                    if (response.Operations != null)
                    {
                        foreach (var op in response.Operations)
                        {
                            if (op.RequestId == requestId && op.HasError)
                                NotifyDropped(listener, entry.EntityId, entry.MethodId, op.ErrorMessage ?? "Method error during upgrade drain");
                        }
                    }

                    entries.Remove(entry);
                    drained++;
                }

                MetaLog.Info($"[OfflineWalDrainer] Drained {drained}/{ordered.Count} WAL entries under old build '{header.ClientAppVersion}'.");
                await SafeGracefulDisconnectAsync(connection);
                storage.ClearWalAndHeader(playerId);
                storage.DeleteAllCheckpoints(playerId);
                return null;
            }
            catch (MetaSessionConnectException)
            {
                throw;
            }
            catch (Exception ex) when (SharedMeta.Core.Auth.AuthFailureHeuristic.LooksLikeAuthFailure(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[OfflineWalDrainer] Transient error while draining old WAL (kept on disk for retry): {ex.Message}");
                var networkError = isNetworkError(ex);
                if (drainSessionOpened)
                    await SafeGracefulDisconnectAsync(connection);
                return new OfflineWalDrainException(ex.Message, entries.Count, serverResponded: !networkError, ex);
            }
        }

        private static async Task SafeGracefulDisconnectAsync(IConnection connection)
        {
            try
            {
                if (connection.IsConnected)
                    await connection.GracefulDisconnectAsync();
            }
            catch
            {
                // Best-effort cleanup of temporary drain session.
            }
        }

        private static void NotifyDiscarded(IOfflineSyncListener? listener, string reason, int count)
        {
            try { listener?.OnWalDiscardedVersionMismatch(reason, count); }
            catch (Exception ex) { MetaLog.Error($"[OfflineWalDrainer] OnWalDiscardedVersionMismatch threw: {ex.Message}", ex); }
        }

        private static void NotifyDropped(IOfflineSyncListener? listener, string entityId, ushort methodId, string reason)
        {
            try { listener?.OnWalEntryDropped(entityId, methodId, reason); }
            catch (Exception ex) { MetaLog.Error($"[OfflineWalDrainer] OnWalEntryDropped threw: {ex.Message}", ex); }
        }
    }
}
