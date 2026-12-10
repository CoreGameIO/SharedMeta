using System.Collections.Concurrent;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Patch;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// End-to-end verification of force-patch fan-out for server-only methods
/// (<c>ExecutionMode.Notification</c> and <c>GenerateClientApi = false</c>) on a state that has
/// ZERO client-callable methods, including a method at <c>GlobalIndex == 0</c>.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ForcePatchServerOnlyTests
{
    private const ushort ApplyNotifyId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IA0ServerOnlyForcePatchService_ApplyNotify_v1;
    private const ushort ApplyServerId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IA0ServerOnlyForcePatchService_ApplyServer_v1;
    private const ushort ApplyServerPatchId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IA0ServerOnlyForcePatchService_ApplyServerPatch_v0;

    private static readonly string StateType = typeof(ServerOnlyForcePatchState).FullName!;
    private readonly TestClusterFixture _fixture;

    public ForcePatchServerOnlyTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60_000)]
    public async Task Notification_VersionFallback_AtMethodIdZero_LegacyGetsPatch_CurrentGetsReplay()
    {
        // Guard the fixture assumption: ApplyNotify sits at GlobalIndex == 0, covering the
        // EntityGrain.SubscriberNeedsPatch methodId == 0 path at the same time.
        Assert.Equal((ushort)0, ApplyNotifyId);

        var legacyHash = await RegisterLegacySignatureAsync(ApplyNotifyId);
        var entityId = $"fp_notify_{Guid.NewGuid():N}";

        var legacyObserver = await ConnectObserverAsync(entityId, legacyHash);
        var currentObserver = await ConnectObserverAsync(entityId, 0UL);

        var api = new A0ServerOnlyForcePatchServiceServerApi(_fixture.GrainFactory, entityId);
        await api.ApplyNotifyAsync(7);

        var legacyOp = Unpack(await legacyObserver.WaitForOpAsync(TimeSpan.FromSeconds(5)));
        var currentOp = Unpack(await currentObserver.WaitForOpAsync(TimeSpan.FromSeconds(5)));

        Assert.False(legacyOp.PatchBytes.IsEmpty,
            "Legacy subscriber on a version-bumped Notification must receive a patch broadcast, not a replay.");
        Assert.True(legacyOp.ReplayPayload.IsEmpty);
        Assert.True(currentOp.PatchBytes.IsEmpty,
            "Current-version subscriber should still receive the replay broadcast.");

        // Apply the received patch to a clean state and confirm it carries the exact mutations.
        var reconstructed = new ServerOnlyForcePatchState();
        var patch = PatchCodec.Decode(legacyOp.PatchBytes.ToArray());
        ServerOnlyForcePatchStatePatchApplier.Apply(reconstructed, patch, _fixture.Serializer);
        Assert.Equal(7, reconstructed.Value);
        Assert.Equal(1, reconstructed.Notifications);
    }

    [Fact(Timeout = 60_000)]
    public async Task ServerGenerateClientApiFalse_VersionFallback_LegacyGetsPatch_CurrentGetsReplay()
    {
        var legacyHash = await RegisterLegacySignatureAsync(ApplyServerId);
        var entityId = $"fp_srvonly_{Guid.NewGuid():N}";

        var legacyObserver = await ConnectObserverAsync(entityId, legacyHash);
        var currentObserver = await ConnectObserverAsync(entityId, 0UL);

        var api = new A0ServerOnlyForcePatchServiceServerApi(_fixture.GrainFactory, entityId);
        var result = await api.ApplyServerAsync(5);
        Assert.Equal(5, result);

        var legacyOp = Unpack(await legacyObserver.WaitForOpAsync(TimeSpan.FromSeconds(5)));
        var currentOp = Unpack(await currentObserver.WaitForOpAsync(TimeSpan.FromSeconds(5)));

        Assert.False(legacyOp.PatchBytes.IsEmpty,
            "Legacy subscriber on a version-bumped GenerateClientApi=false method must receive a patch broadcast.");
        Assert.True(legacyOp.ReplayPayload.IsEmpty);
        Assert.True(currentOp.PatchBytes.IsEmpty);

        var reconstructed = new ServerOnlyForcePatchState();
        var patch = PatchCodec.Decode(legacyOp.PatchBytes.ToArray());
        ServerOnlyForcePatchStatePatchApplier.Apply(reconstructed, patch, _fixture.Serializer);
        Assert.Equal(5, reconstructed.Value);
    }

    [Fact(Timeout = 60_000)]
    public async Task ServerPatchGenerateClientApiFalse_EmitsPatch_WithoutClientCallableMethodsOnState()
    {
        var entityId = $"fp_srvpatch_{Guid.NewGuid():N}";
        var observer = await ConnectObserverAsync(entityId, 0UL);

        var api = new A0ServerOnlyForcePatchServiceServerApi(_fixture.GrainFactory, entityId);
        var result = await api.ApplyServerPatchAsync(9);
        Assert.Equal(9, result);

        var op = Unpack(await observer.WaitForOpAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ApplyServerPatchId, op.MethodId);
        Assert.False(op.PatchBytes.IsEmpty,
            "ServerPatch + GenerateClientApi=false must generate _PatchTracked and ship a non-empty patch.");

        var reconstructed = new ServerOnlyForcePatchState();
        var patch = PatchCodec.Decode(op.PatchBytes.ToArray());
        ServerOnlyForcePatchStatePatchApplier.Apply(reconstructed, patch, _fixture.Serializer);
        Assert.Equal(9, reconstructed.Value);
    }

    [Fact(Timeout = 60_000)]
    public async Task ForgedClientRpc_OnForcePatchedServerOnlyMethod_IsStillRejected()
    {
        var legacyHash = await RegisterLegacySignatureAsync(ApplyServerId);
        var entityId = $"fp_forged_{Guid.NewGuid():N}";

        var session = _fixture.GrainFactory.GetGrain<ISessionManager>($"fp-forged-{Guid.NewGuid():N}");
        var sessionId = Guid.NewGuid();
        Assert.True((await session.ConnectAsync(sessionId, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", legacyHash)).Success);
        Assert.True((await session.SubscribeToEntityAsync(sessionId, entityId, StateType, "1.0.0", legacyHash)).Success);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        global::MemoryPack.MemoryPackSerializer.Serialize(buffer, 42);
        var call = new RpcCall
        {
            MethodId = ApplyServerId,
            Payload = buffer.WrittenSpan.ToArray(),
            CallerId = "attacker",
            CallerClientVersion = "1.0.0",
        };

        var resp = await session.SendToEntityAsync(entityId, StateType, 1, call, 0, sessionId);
        var matchingOp = resp.Operations.FirstOrDefault(op => op.RequestId == 1);
        var error = resp.Error ?? matchingOp.ErrorMessage;
        Assert.NotNull(error);
        Assert.Contains("not callable", error);

        // State must be unchanged — the forged call never reached the impl.
        var grain = _fixture.GrainFactory.GetGrain<IEntityGrain<ServerOnlyForcePatchState>>(entityId);
        var stateBytes = await grain.GetEntityStateAsync();
        if (stateBytes != null)
            Assert.Equal(0, _fixture.Serializer.Unpack<ServerOnlyForcePatchState>(stateBytes)!.Value);
    }

    private async Task<CapturingObserver> ConnectObserverAsync(string entityId, ulong signatureHash)
    {
        var session = _fixture.GrainFactory.GetGrain<ISessionManager>($"fp-srvonly-obs-{Guid.NewGuid():N}");
        var sessionId = Guid.NewGuid();
        Assert.True((await session.ConnectAsync(sessionId, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", signatureHash)).Success);
        var observer = new CapturingObserver();
        await session.SetObserverAsync(sessionId, _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(observer));
        var sub = await session.SubscribeToEntityAsync(sessionId, entityId, StateType, "1.0.0", signatureHash);
        Assert.True(sub.Success, sub.Error);
        return observer;
    }

    private async Task<ulong> RegisterLegacySignatureAsync(ushort legacyMethodId)
    {
        var current = GameServiceDiscoveryBase.ClientSignature;
        var methods = current.KnownMethods.Select(m => new KnownMethodEntry
        {
            ServiceName = m.ServiceName,
            Alias = m.Alias,
            Version = m.GlobalIndex == legacyMethodId ? 0 : m.Version,
            ArgHash = m.ArgHash,
            GlobalIndex = m.GlobalIndex,
        }).ToList();

        var signature = new MetaClientSignature
        {
            ClientVersion = "1.0.0",
            KnownMethods = methods,
            KnownStateTypes = current.KnownStateTypes,
        };
        signature.SignatureHash = signature.ComputeHash();

        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, TestClusterFixture.ServerSignature);
        var annotated = await registry.RegisterAsync(signature);

        Assert.Equal(MethodStatus.ForceServerPatch, annotated.Statuses[legacyMethodId]);
        Assert.Equal(legacyMethodId, annotated.ServerToClient[legacyMethodId]);

        var c2s = await registry.TryGetClientToServerMapAsync(signature.SignatureHash);
        Assert.NotNull(c2s);
        Assert.Equal(ushort.MaxValue, c2s![legacyMethodId]);

        return signature.SignatureHash;
    }

    private MetaOperation Unpack(SessionOp op) => _fixture.Serializer.Unpack<MetaOperation>(op.OpBytes.ToArray())!;

    private class CapturingObserver : ISessionObserver
    {
        private readonly ConcurrentQueue<SessionOp> _ops = new();

        public Task OnBatch(SessionResponse response)
        {
            foreach (var op in response.Operations)
                if (!op.OpBytes.IsEmpty) _ops.Enqueue(op);
            return Task.CompletedTask;
        }

        public Task OnNotice(SessionNotice notice) => Task.CompletedTask;
        public Task OnEntityDeactivating(string entityId) => Task.CompletedTask;
        public Task OnSessionTerminated(SharedMeta.Core.Diagnostics.MetaSessionEndReason reason, string message) => Task.CompletedTask;

        public async Task<SessionOp> WaitForOpAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (_ops.TryDequeue(out var op)) return op;
                await Task.Delay(20);
            }
            throw new TimeoutException("No broadcast reached the observer.");
        }
    }
}
