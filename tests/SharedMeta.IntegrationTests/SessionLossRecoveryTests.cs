using Orleans;
using SharedMeta.Client;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// <see cref="SessionRecoveryAction.Reconnect"/> after a lost session starts a new one and
/// re-subscribes every known entity, installing the snapshot each re-subscribe returns: anything
/// may have been written on the server while the client was away.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionLossRecoveryTests
{
    private readonly TestClusterFixture _fixture;

    public SessionLossRecoveryTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 30_000)]
    public async Task Reconnect_InstallsServerStateFromResubscribe()
    {
        var entityId = $"session_loss_{Guid.NewGuid():N}";
        var aliceId = $"alice-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        await using var alice = new TestClientSetup(server, aliceId);
        await alice.ConnectAsync();
        Dispatcher(alice).SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect);
        var aliceApi = await alice.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await aliceApi.AddValueAsync(4, 1);
        Assert.Equal(4, aliceApi.State.Sum);

        // Server loses alice's session: the grain drops it and unsubscribes her from the entity,
        // so nothing written from here on reaches her as a broadcast.
        var lostSessionId = await LoseSessionAsync(alice);

        await using var bob = new TestClientSetup(server, $"bob-{Guid.NewGuid():N}");
        await bob.ConnectAsync();
        var bobApi = await bob.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await bobApi.AddValueAsync(10, 1);
        Assert.Equal(14, bobApi.State.Sum);

        // Resume → SessionUnknown → StartNew + re-subscribe.
        await alice.MetaClient.ResumeSessionAsync();

        Assert.True(alice.MetaClient.Dispatcher.IsSessionConnected);
        Assert.NotEqual(lostSessionId, Dispatcher(alice).SessionId);
        Assert.Equal(14, aliceApi.State.Sum);
    }

    private static ClientDispatcher Dispatcher(TestClientSetup client)
        => (ClientDispatcher)client.MetaClient.Dispatcher;

    /// <summary>
    /// The server drops the client's session: the grain forgets it and unsubscribes the player,
    /// so the client's next Resume gets SessionUnknown. The real id is required — the grain
    /// ignores a disconnect for any other session as stale.
    /// </summary>
    private async Task<Guid> LoseSessionAsync(TestClientSetup client)
    {
        var sessionId = Dispatcher(client).SessionId;
        Assert.NotEqual(Guid.Empty, sessionId);
        await _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId).GracefulDisconnectAsync(sessionId);
        return sessionId;
    }

    // The new session's ordering buffer waits for RequestId 1. A client that kept numbering from
    // the lost session had every later call stashed as out-of-order and resent forever.
    [Fact(Timeout = 30_000)]
    public async Task Reconnect_NextCallCompletes()
    {
        var entityId = $"session_loss_{Guid.NewGuid():N}";
        var aliceId = $"alice-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        await using var alice = new TestClientSetup(server, aliceId);
        await alice.ConnectAsync();
        Dispatcher(alice).SessionRecoveryHandler = new FixedRecovery(SessionRecoveryAction.Reconnect);
        var aliceApi = await alice.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await aliceApi.AddValueAsync(1, 1);
        await aliceApi.AddValueAsync(2, 2);
        await aliceApi.AddValueAsync(3, 3);

        var lostSessionId = await LoseSessionAsync(alice);
        await alice.MetaClient.ResumeSessionAsync();
        Assert.True(alice.MetaClient.Dispatcher.IsSessionConnected);
        Assert.NotEqual(lostSessionId, Dispatcher(alice).SessionId);

        await aliceApi.AddValueAsync(4, 4).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(10, aliceApi.State.Sum);
        Assert.Equal(1, alice.MetaClient.Dispatcher.CurrentRequestId);
    }

    // A restart begins a new request stream. The highest id completed before it must not be
    // claimed on the next Resume: the server would skip ahead to it and refuse the new session's
    // requests below it as stale.
    [Fact(Timeout = 30_000)]
    public async Task Restart_ThenResume_DoesNotClaimOldRequestIds()
    {
        var entityId = $"session_loss_{Guid.NewGuid():N}";
        var aliceId = $"alice-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        await using var alice = new TestClientSetup(server, aliceId);
        await alice.ConnectAsync();
        var aliceApi = await alice.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await aliceApi.AddValueAsync(1, 1);
        await aliceApi.AddValueAsync(2, 2);
        await aliceApi.AddValueAsync(3, 3);

        await alice.MetaClient.RestartSessionAsync();
        Assert.Equal(0, Dispatcher(alice).LastCompletedRequestId);

        aliceApi = await alice.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await aliceApi.AddValueAsync(4, 4);

        await alice.MetaClient.ResumeSessionAsync();
        Assert.True(alice.MetaClient.Dispatcher.IsSessionConnected);

        await aliceApi.AddValueAsync(5, 5).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(15, aliceApi.State.Sum);
    }

    // A call issued while the game's recovery handler runs belongs to the lost session: the new
    // one has no subscriptions yet, and the Refreshed snapshot would overwrite its local effect.
    // It fails like the calls dropped on the loss, and the calls after recovery run normally.
    [Fact(Timeout = 30_000)]
    public async Task CallIssuedDuringRecoveryHandler_FailsAsSessionLost_NextCallCompletes()
    {
        var entityId = $"session_loss_{Guid.NewGuid():N}";
        var aliceId = $"alice-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        await using var alice = new TestClientSetup(server, aliceId);
        await alice.ConnectAsync();
        var aliceApi = await alice.CreateResolver().GetServiceAsync<CounterServiceApiClient>(entityId);
        await aliceApi.AddValueAsync(1, 1);
        await aliceApi.AddValueAsync(2, 2);

        var handler = new CallDuringRecoveryHandler(() => aliceApi.AddValueAsync(100, 3));
        Dispatcher(alice).SessionRecoveryHandler = handler;

        var lostSessionId = await LoseSessionAsync(alice);
        await alice.MetaClient.ResumeSessionAsync();
        Assert.True(alice.MetaClient.Dispatcher.IsSessionConnected);
        Assert.NotEqual(lostSessionId, Dispatcher(alice).SessionId);

        Assert.NotNull(handler.Issued);
        await Assert.ThrowsAsync<SessionLostException>(
            () => handler.Issued!.WaitAsync(TimeSpan.FromSeconds(10)));

        await aliceApi.AddValueAsync(4, 4).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(7, aliceApi.State.Sum);
    }

    private sealed class CallDuringRecoveryHandler : IMetaSessionRecoveryHandler
    {
        private readonly Func<Task> _call;
        public Task? Issued { get; private set; }

        public CallDuringRecoveryHandler(Func<Task> call) => _call = call;

        public Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info)
        {
            Issued = _call();
            return Task.FromResult(SessionRecoveryAction.Reconnect);
        }
    }
}
