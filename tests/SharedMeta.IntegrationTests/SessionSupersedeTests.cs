using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Session-bound calls carry the caller's session id. A connection that lost the session — another
/// device took it over, or its own Resume failed — must not be able to tear down or rewire the
/// session that is live now.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionSupersedeTests
{
    private const ushort BumpId = global::SharedMeta.Test.Meta1.Generated.GameMethodIds.IForcePatchFixtureService_Bump_v1;
    private static readonly string StateType = typeof(ForcePatchFixtureState).FullName!;
    private readonly TestClusterFixture _fixture;

    public SessionSupersedeTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task LateDisconnectOfSupersededConnection_LeavesNewSessionIntact()
    {
        var entityId = $"supersede_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"supersede-{Guid.NewGuid():N}");

        var deviceA = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(deviceA, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(deviceA, entityId, StateType, "1.0.0")).Success);

        var deviceB = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(deviceB, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(deviceB, entityId, StateType, "1.0.0")).Success);

        // Device A's socket closes after B took over.
        await grain.OnTransportDisconnectedAsync(deviceA);
        await grain.UnsubscribeFromEntityAsync(deviceA, entityId, StateType);
        await grain.AcknowledgeSequenceAsync(deviceA, long.MaxValue);
        Assert.False((await grain.SubscribeToEntityAsync(deviceA, entityId, StateType, "1.0.0")).Success);

        var call = await grain.SendToEntityAsync(entityId, StateType, 1, Bump(1), 0, deviceB);
        Assert.False(call.HasError, call.Error);
        Assert.DoesNotContain(call.Operations, op => op.HasError);
    }

    [Fact(Timeout = 30_000)]
    public async Task GracefulDisconnectWithoutSessionId_IsIgnored()
    {
        var entityId = $"graceful_{Guid.NewGuid():N}";
        var grain = _fixture.GrainFactory.GetGrain<ISessionManager>($"graceful-{Guid.NewGuid():N}");
        var session = Guid.NewGuid();
        Assert.True((await grain.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        Assert.True((await grain.SubscribeToEntityAsync(session, entityId, StateType, "1.0.0")).Success);

        // A connection whose Resume failed has no session id of its own.
        await grain.GracefulDisconnectAsync(Guid.Empty);

        Assert.Equal(session, await grain.GetCurrentSessionIdAsync());
        var call = await grain.SendToEntityAsync(entityId, StateType, 1, Bump(1), 0, session);
        Assert.False(call.HasError, call.Error);
    }

    private static RpcCall Bump(int value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        global::MemoryPack.MemoryPackSerializer.Serialize(buffer, value);
        return new RpcCall
        {
            MethodId = BumpId,
            Payload = buffer.WrittenSpan.ToArray(),
            CallerId = "test",
            CallerClientVersion = "1.0.0",
        };
    }
}
