using System.Buffers;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Server.Permissions;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Server;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// One connection of the server: which failures leave a request to be sent again, and what the
/// connection remembers of a player.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class MetaConnectionHandlerTests
{
    private readonly TestClusterFixture _fixture;
    private readonly string _playerId = $"handler_{Guid.NewGuid():N}";
    private readonly string _entityId = $"handler_entity_{Guid.NewGuid():N}";
    private readonly HeldEntitlements _entitlements = new();
    private readonly ClientSignatureRegistry _registry;
    private readonly MetaConnectionHandler _handler;

    public MetaConnectionHandlerTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
        _registry = new ClientSignatureRegistry(fixture.GrainFactory, TestClusterFixture.ServerSignature);
        _handler = new MetaConnectionHandler("conn", fixture.GrainFactory, new GeneratedEntityGrainResolver(),
            new NoBroadcasts(), NullLogger.Instance, signatureRegistry: _registry,
            serverSignature: TestClusterFixture.ServerSignature, entitlements: _entitlements);
    }

    /// <summary>
    /// The call was sent on a new connection before the client's signature reached the server. Refused
    /// for good, it would be lost although the server only has to learn the signature.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SignatureNotRegisteredYet_CallIsKept_AndRunsAfterwards()
    {
        var signature = UnknownSignature();
        var connected = await ConnectAsync(_playerId, signature.SignatureHash);
        Assert.True(connected.NeedsSignatureRegistration);

        var early = await SendAsync(1);
        Assert.Equal(SessionErrorKind.Retryable, early.ErrorKind);

        var registered = await _handler.RegisterClientSignatureAsync(new RegisterClientSignatureRequest { SessionId = connected.SessionId, Signature = signature });
        Assert.True(registered.Success, registered.Error);
        await SubscribeAsync();
        AssertRan(await SendAsync(1));
    }

    /// <summary>The session's grain could not load its state, which Orleans reports by an exception of its own.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SessionFailsWithAnOrleansException_CallIsKept_AndRunsAfterwards()
    {
        await ConnectAsync(_playerId, await KnownSignatureAsync());
        await SubscribeAsync();

        using (LostAnswerFilter.Before(_fixture.GrainFactory.GetGrain<ISessionManager>(_playerId).GetGrainId(),
                   nameof(ISessionManager.SendToEntityAsync), _ => throw new OrleansException("Injected: storage is down")))
            Assert.Equal(SessionErrorKind.Retryable, (await SendAsync(1)).ErrorKind);

        AssertRan(await SendAsync(1));
    }

    [Fact(Timeout = 60_000)]
    public async Task RefusalDoesNotReachTheSession_CallIsKept()
    {
        await ConnectAsync(_playerId, await KnownSignatureAsync());
        await SubscribeAsync();
        var session = _fixture.GrainFactory.GetGrain<ISessionManager>(_playerId).GetGrainId();

        using (LostAnswerFilter.Before(session, nameof(ISessionManager.SendToEntityAsync), _ => throw new InvalidOperationException("Injected")))
        using (LostAnswerFilter.Before(session, nameof(ISessionManager.RejectRequestAsync), _ => throw new OrleansException("Injected: storage is down")))
            Assert.Equal(SessionErrorKind.Retryable, (await SendAsync(1)).ErrorKind);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnotherPlayerOnTheConnection_DoesNotInheritPermissions()
    {
        var signature = await KnownSignatureAsync();
        _entitlements.Of[_playerId] = new PlayerPermissions { Names = new[] { "Cheat" }, Generation = 7 };
        await ConnectAsync(_playerId, signature);
        Assert.True(_handler.Permissions!.Has("Cheat"));

        var other = _playerId + "_other";
        var asked = _entitlements.Hold(other);
        var handshake = ConnectAsync(other, signature);
        await asked;

        Assert.Equal(other, _handler.PlayerId);
        Assert.Null(_handler.Permissions);

        _entitlements.Release();
        await handshake;
        Assert.Empty(_handler.Permissions!.Names);
    }

    /// <summary>The player's own rights stay in force while the session is resumed.</summary>
    [Fact(Timeout = 60_000)]
    public async Task SamePlayerConnectsAgain_KeepsPermissionsMeanwhile()
    {
        var signature = await KnownSignatureAsync();
        _entitlements.Of[_playerId] = new PlayerPermissions { Names = new[] { "Cheat" } };
        await ConnectAsync(_playerId, signature);

        var asked = _entitlements.Hold(_playerId);
        var handshake = ConnectAsync(_playerId, signature);
        await asked;

        Assert.True(_handler.Permissions!.Has("Cheat"));
        _entitlements.Release();
        await handshake;
    }

    private async Task<SessionConnectResponse> ConnectAsync(string playerId, ulong signatureHash)
    {
        var connected = await _handler.SessionConnectAsync(new SessionConnectRequest
        {
            PlayerId = playerId,
            ClientVersion = "1.0.0",
            Mode = SessionConnectMode.StartNew,
            ClientSignatureHash = signatureHash,
        });
        Assert.True(connected.Success, connected.Error);
        return connected;
    }

    private async Task SubscribeAsync()
    {
        var subscribed = await _handler.SubscribeAsync(new SubscribeRequest { EntityId = _entityId, StateTypeId = TestStateTypeIds.Of<IdempotentState>() });
        Assert.True(subscribed.Success, subscribed.Error);
    }

    private Task<SessionResponse> SendAsync(long requestId)
    {
        var payload = new ArrayBufferWriter<byte>();
        MemoryPackSerializer.Serialize(payload, 1);
        return _handler.RpcCallAsync(new RpcCallRequest
        {
            EntityId = _entityId,
            StateTypeId = TestStateTypeIds.Of<IdempotentState>(),
            RequestId = requestId,
            MethodId = Ids.IIdempotentService_AddPlain_v0,
            Payload = payload.WrittenSpan.ToArray(),
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        });
    }

    private static void AssertRan(SessionResponse response)
    {
        Assert.Null(response.Error);
        var answer = Assert.Single(response.Operations, op => op.RequestId == 1);
        Assert.Null(answer.ErrorMessage);
        Assert.False(answer.OpBytes.IsEmpty);
    }

    private async Task<ulong> KnownSignatureAsync()
    {
        var signature = GameServiceDiscoveryBase.ClientSignature;
        await _registry.RegisterAsync(signature);
        return signature.SignatureHash;
    }

    /// <summary>This build's signature with one more method, so that no server has seen it.</summary>
    private static MetaClientSignature UnknownSignature()
    {
        var current = GameServiceDiscoveryBase.ClientSignature;
        var signature = new MetaClientSignature
        {
            ClientVersion = "1.0.0",
            KnownMethods = current.KnownMethods.Append(new KnownMethodEntry
            {
                ServiceName = "IGone",
                Alias = "Gone" + Guid.NewGuid().ToString("N"),
                GlobalIndex = (ushort)(current.KnownMethods.Max(m => m.GlobalIndex) + 1),
            }).ToList(),
            KnownStateTypes = current.KnownStateTypes,
        };
        signature.SignatureHash = signature.ComputeHash();
        return signature;
    }

    /// <summary>Permissions by player; the read of one of them can be held back.</summary>
    private sealed class HeldEntitlements : IPlayerEntitlements
    {
        public Dictionary<string, PlayerPermissions> Of { get; } = new();

        private string? _heldPlayer;
        private TaskCompletionSource _asked = new();
        private TaskCompletionSource _answer = new();

        /// <summary>Completes when the player's permissions are asked for; the answer waits for <see cref="Release"/>.</summary>
        public Task Hold(string playerId)
        {
            _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _heldPlayer = playerId;
            return _asked.Task;
        }

        public void Release() => _answer.SetResult();

        public async ValueTask<PlayerPermissions> GetAsync(string playerId)
        {
            if (playerId == _heldPlayer)
            {
                _asked.SetResult();
                await _answer.Task;
            }
            return Of.GetValueOrDefault(playerId) ?? new PlayerPermissions();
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
}
