using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Server.Permissions;
using SharedMeta.Test.Meta1.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// 0.24.0 end-to-end annotated-signature handshake. Verifies that the client receives a
/// populated <see cref="ClientSignatureAnnotated"/> after <c>SessionConnect</c>, the hashes
/// match the wired client signature and the server's reported hash, and the per-method
/// translation arrays are correctly sized for the test cluster's surface.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class AnnotatedSignatureHandshakeTests
{
    private readonly TestClusterFixture _fixture;

    public AnnotatedSignatureHandshakeTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionConnect_PopulatesAnnotation_WithMatchingHashesAndArrays()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);

        // First connect on this clientHash triggers phase-2; the dispatcher applies the
        // annotation regardless of whether it arrived in phase-1 (warm-restart cache hit)
        // or in phase-2 (cold start). Either way it must be populated when ConnectAsync
        // returns success.
        await client.ConnectAsync();

        var annotated = client.MetaClient.Dispatcher.Annotated;
        Assert.NotNull(annotated);

        // ClientSignatureHash echoes the wired client signature unchanged.
        var sig = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
        Assert.Equal(sig.SignatureHash, annotated!.ClientSignatureHash);

        // ServerSignatureHash is non-zero (server signature was wired in the test cluster
        // via TestClusterFixture.CreateHandlerFactory).
        Assert.NotEqual(0UL, annotated.ServerSignatureHash);

        // Statuses length matches the client's known-method count (dense generator emit).
        Assert.Equal(sig.KnownMethods.Count, annotated.Statuses.Length);

        // ServerToClient is indexed by server method id: sized by the highest id, which here
        // belongs to the silo's second service assembly (ids from 1000).
        Assert.Equal(TestClusterFixture.ServerSignature.MethodIdCapacity, annotated.ServerToClient.Length);
    }

    /// <summary>A client that reloads an entity on a connection that has just returned.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SubscribeWhileTheHandshakeGoesOn_IsNotRefusedForGood()
    {
        var signature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, TestClusterFixture.ServerSignature);
        var entitlements = new SlowEntitlements();
        await registry.RegisterAsync(signature);
        var handler = new MetaConnectionHandler("conn", _fixture.GrainFactory, new GeneratedEntityGrainResolver(),
            new NoBroadcasts(), NullLogger.Instance, signatureRegistry: registry, serverSignature: TestClusterFixture.ServerSignature, entitlements: entitlements);
        var player = $"handshake-{Guid.NewGuid():N}";
        var stateType = (ushort)signature.KnownStateTypes.IndexOf(typeof(SharedMeta.Test.Meta1.SplitBagState).FullName!);

        var handshake = handler.SessionConnectAsync(new SessionConnectRequest
        {
            PlayerId = player,
            ClientVersion = "1.0.0",
            Mode = SessionConnectMode.StartNew,
            ClientSignatureHash = signature.SignatureHash,
        });
        await entitlements.Asked.Task;
        var meanwhile = await handler.SubscribeAsync(new SubscribeRequest { EntityId = player, StateTypeId = stateType });
        entitlements.Answer.SetResult();

        Assert.True((await handshake).Success);
        Assert.True(meanwhile.Success, meanwhile.Error);
        var unknownType = await handler.SubscribeAsync(new SubscribeRequest { EntityId = player, StateTypeId = (ushort)signature.KnownStateTypes.Count });
        Assert.True(unknownType.IsPermanentFailure);
    }

    [Fact(Timeout = 60_000)]
    public async Task SubscribeBeforeTheSignatureIsRegistered_IsNotRefusedForGood()
    {
        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, TestClusterFixture.ServerSignature);
        var handler = new MetaConnectionHandler("conn", _fixture.GrainFactory, new GeneratedEntityGrainResolver(),
            new NoBroadcasts(), NullLogger.Instance, signatureRegistry: registry, serverSignature: TestClusterFixture.ServerSignature);
        var player = $"handshake-{Guid.NewGuid():N}";

        var connected = await handler.SessionConnectAsync(new SessionConnectRequest
        {
            PlayerId = player,
            ClientVersion = "1.0.0",
            Mode = SessionConnectMode.StartNew,
            ClientSignatureHash = 0xDEAD_0001,
        });
        var refused = await handler.SubscribeAsync(new SubscribeRequest { EntityId = player, StateTypeId = 0 });

        Assert.True(connected.NeedsSignatureRegistration);
        Assert.False(refused.Success);
        Assert.False(refused.IsPermanentFailure);
    }

    /// <summary>Holds the handshake back after the session is open.</summary>
    private sealed class SlowEntitlements : IPlayerEntitlements
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<PlayerPermissions> GetAsync(string playerId)
        {
            Asked.TrySetResult();
            await Answer.Task;
            return new PlayerPermissions();
        }

        public ValueTask GrantAsync(string playerId, IReadOnlyList<string> permissions) => default;
        public ValueTask RevokeAsync(string playerId, IReadOnlyList<string> permissions) => default;
        public ValueTask SetAsync(string playerId, IReadOnlyList<string> permissions) => default;
    }

    private sealed class NoBroadcasts : IBroadcastSender
    {
        public void SendBroadcast(SessionResponse message) { }
        public void SendNotice(SessionNotice notice) { }
        public void SendSessionTerminated(string reason) { }
        public void SendEntityDeactivating(string entityId) { }
        public void SendRequireSessionReconnect(string reason) { }
        public void Reset() { }
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionConnect_NoForcePatchVerdicts_WhenSidesShareSurface()
    {
        // Test.Meta1 client and server are built from the same shared assembly — no
        // method declares MinCompatibleVersion > clientCode, so the annotation must not
        // carry any ForceServerPatch entries. Rejected entries ARE expected for server-only
        // methods (GenerateClientApi=false used by Notification-mode broadcasts).
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);
        await client.ConnectAsync();

        var annotated = client.MetaClient.Dispatcher.Annotated;
        Assert.NotNull(annotated);
        Assert.DoesNotContain(MethodStatus.ForceServerPatch, annotated!.Statuses);
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionConnect_ServerToClient_IdentityMappingWhenSidesMatch()
    {
        // Same-source case: server's GlobalIndex == client's GlobalIndex for every Test.Meta1
        // method, so ServerToClient[id] == id. The silo's second service assembly is unknown to
        // this client (it sends the Test.Meta1 signature only), and every other id is a gap.
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);
        await client.ConnectAsync();

        var annotated = client.MetaClient.Dispatcher.Annotated;
        Assert.NotNull(annotated);
        var map = annotated!.ServerToClient;
        var meta1Ids = new HashSet<ushort>(SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ServerSignature.Methods.Select(m => m.GlobalIndex));
        for (ushort i = 0; i < map.Length; i++)
            Assert.Equal(meta1Ids.Contains(i) ? i : ClientSignatureAnnotated.UnknownClientMethodId, map[i]);
    }

    [Fact(Timeout = 60_000)]
    public async Task SessionConnect_AnnotationRoundTripsThroughWire_WithinExpectedSize()
    {
        // Wire-size regression: after the annotated handshake, the serialized form of the
        // annotation must be a small multiple of method count, not pathological. Asserts
        // the byte-cost is bounded by a generous ceiling tuned to Test.Meta1's surface
        // (~50 methods today, headroom for growth in the test surface).
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server);
        await client.ConnectAsync();

        var annotated = client.MetaClient.Dispatcher.Annotated;
        Assert.NotNull(annotated);

        // Re-serialize through the test serializer to measure the on-wire footprint of
        // the annotation alone (the SessionConnectResponse envelope adds session/version
        // metadata — measured separately if needed).
        var bytes = client.Serializer.Pack(annotated!);
        // Each method contributes ~3 bytes (1 status + 2 ServerToClient) plus 16 B hashes
        // plus list framing. 4 KB ceiling = ~1000 methods budget; well above Test.Meta1.
        Assert.True(bytes.Length < 4096,
            $"Annotation wire size {bytes.Length} B exceeds the 4 KB regression ceiling for the Test.Meta1 surface.");
    }
}
