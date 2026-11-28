using System.Collections.Concurrent;
using Orleans;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A subscriber whose build has a diverged body is served the method as a patch. When the server's
/// body changed nothing, the patch is empty — and must still be sent as a patch: an absent patch
/// means "replay", and replaying the diverged local body is exactly what the force-patch forbids.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ForcePatchNoChangeTests
{
    private const ushort TouchId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IForcePatchFixtureService_Touch_v1;
    private static readonly string StateType = typeof(ForcePatchFixtureState).FullName!;
    private readonly TestClusterFixture _fixture;

    public ForcePatchNoChangeTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 60_000)]
    public async Task NoChangeBody_LegacySubscriberGetsAnEmptyPatchNotTheReplay()
    {
        var legacyHash = await RegisterLegacySignatureAsync();
        var entityId = $"fp_nochange_{Guid.NewGuid():N}";

        var legacy = _fixture.GrainFactory.GetGrain<ISessionManager>($"fp-nochange-legacy-{Guid.NewGuid():N}");
        var legacySession = Guid.NewGuid();
        Assert.True((await legacy.ConnectAsync(legacySession, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", legacyHash)).Success);
        var observer = new CapturingObserver();
        await legacy.SetObserverAsync(legacySession, _fixture.GrainFactory.CreateObjectReference<ISessionObserver>(observer));
        Assert.True((await legacy.SubscribeToEntityAsync(legacySession, entityId, StateType, "1.0.0", legacyHash)).Success);

        var writer = _fixture.GrainFactory.GetGrain<ISessionManager>($"fp-nochange-writer-{Guid.NewGuid():N}");
        var writerSession = Guid.NewGuid();
        Assert.True((await writer.ConnectAsync(writerSession, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await writer.SubscribeToEntityAsync(writerSession, entityId, StateType, "1.0.0")).Success);

        var call = new RpcCall { MethodId = TouchId, Payload = Array.Empty<byte>(), CallerId = "test", CallerClientVersion = "1.0.0" };
        Assert.False((await writer.SendToEntityAsync(entityId, StateType, 1, call, 0, writerSession)).HasError);

        var op = _fixture.Serializer.Unpack<MetaOperation>((await observer.WaitForOpAsync(TimeSpan.FromSeconds(5))).OpBytes.ToArray())!;
        Assert.False(op.PatchBytes.IsEmpty, "The legacy subscriber received the replay variant of a body it must not run.");
        Assert.True(op.ReplayPayload.IsEmpty);
    }

    [Fact(Timeout = 60_000)]
    public async Task NoChangeBody_LegacyCallerGetsAnEmptyPatchInItsResponse()
    {
        var legacyHash = await RegisterLegacySignatureAsync();
        var entityId = $"fp_nochange_self_{Guid.NewGuid():N}";

        var legacy = _fixture.GrainFactory.GetGrain<ISessionManager>($"fp-nochange-self-{Guid.NewGuid():N}");
        var session = Guid.NewGuid();
        Assert.True((await legacy.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", legacyHash)).Success);
        Assert.True((await legacy.SubscribeToEntityAsync(session, entityId, StateType, "1.0.0", legacyHash)).Success);

        // The legacy client's gate sends Touch down its _ServerPatch path; with no patch in the
        // response it would run its own diverged body.
        var call = new RpcCall { MethodId = TouchId, Payload = Array.Empty<byte>(), CallerId = "test", CallerClientVersion = "1.0.0" };
        var resp = await legacy.SendToEntityAsync(entityId, StateType, 1, call, 0, session);
        var own = resp.Operations.Single(o => o.RequestId == 1);
        var op = _fixture.Serializer.Unpack<MetaOperation>(own.OpBytes.ToArray())!;
        Assert.False(op.PatchBytes.IsEmpty);
    }

    private async Task<ulong> RegisterLegacySignatureAsync()
    {
        var current = GameServiceDiscoveryBase.ClientSignature;
        var methods = current.KnownMethods.Select(m => new KnownMethodEntry
        {
            ServiceName = m.ServiceName,
            Alias = m.Alias,
            Version = m.GlobalIndex == TouchId ? 0 : m.Version,
            ArgHash = m.ArgHash,
            GlobalIndex = m.GlobalIndex,
        }).ToList();
        var signature = new MetaClientSignature { ClientVersion = "1.0.0", KnownMethods = methods, KnownStateTypes = current.KnownStateTypes };
        signature.SignatureHash = signature.ComputeHash();

        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, TestClusterFixture.ServerSignature);
        var annotated = await registry.RegisterAsync(signature);
        Assert.Equal(MethodStatus.ForceServerPatch, annotated.Statuses[TouchId]);
        return signature.SignatureHash;
    }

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
