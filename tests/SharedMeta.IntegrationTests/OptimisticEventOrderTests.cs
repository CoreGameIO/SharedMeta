using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A state handler may call the service again. The call that raised the event ran first, so it also
/// has to reach the server first, with its own triggers and nothing of the nested call in its checks.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class OptimisticEventOrderTests
{
    private readonly TestClusterFixture _fixture;

    public OptimisticEventOrderTests(TestClusterFixture fixture) => _fixture = fixture;

    private async Task<(TestClientSetup Client, ScoreBoardServiceApiClient Api, string EntityId)> OpenAsync(string? entityId = null)
    {
        entityId ??= $"score_{Guid.NewGuid():N}";
        var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), $"player-{Guid.NewGuid():N}");
        await client.ConnectAsync();
        return (client, await client.CreateResolver().GetServiceAsync<ScoreBoardServiceApiClient>(entityId), entityId);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("async")]
    [InlineData("sync")]
    [InlineData("cross")]
    public async Task CallFromAStateHandler_ReachesTheServerAfterTheCallThatRaisedIt(string kind)
    {
        var (client, api, entityId) = await OpenAsync();
        await using var _ = client;
        async Task CallAsync(int points)
        {
            switch (kind)
            {
                case "async": await api.ScoreAsync(points); break;
                case "sync": api.ScoreSync(points); break;
                default: await api.ScoreCrossAsync(points); break;
            }
        }

        Task? nested = null;
        var raised = false;
        api.OnStateMutated += () =>
        {
            // The nested call raises the event too, before it returns.
            if (raised) return;
            raised = true;
            nested = CallAsync(20);
        };
        await CallAsync(10);
        Assert.NotNull(nested);
        await nested!;
        await SettledAsync(client);

        var server = await ServerStateAsync(entityId, client.Serializer);
        Assert.Equal(new[] { 10, 20 }, api.State.Log);
        Assert.Equal(api.State.Log, server.Log);
        Assert.Equal(api.State.LastRoll, server.LastRoll);
        Assert.Equal(server.CountedFor, api.State.CountedFor);
        Assert.Empty(client.DetectedIssues);
    }

    [Fact(Timeout = 30_000)]
    public async Task LocalQueryFromAStateHandler_LeavesTheTriggersTheirCaller()
    {
        var (client, api, entityId) = await OpenAsync();
        await using var _ = client;
        var seen = 0;
        api.OnStateMutated += () => seen = api.EntryCountSync();

        await api.ScoreAsync(10);
        await SettledAsync(client);

        Assert.Equal(1, seen);
        Assert.Equal(new[] { client.PlayerId }, api.State.CountedFor);
        Assert.Equal(api.State.CountedFor, (await ServerStateAsync(entityId, client.Serializer)).CountedFor);
    }

    /// <summary>The call has been sent by then, so its caller gets the result, not the handler's exception.</summary>
    [Fact(Timeout = 30_000)]
    public async Task StateHandlerThatThrows_DoesNotFailTheCall()
    {
        var (client, api, entityId) = await OpenAsync();
        await using var _ = client;
        api.OnStateMutated += () => throw new InvalidOperationException("UI");

        Assert.Equal(1, await api.ScoreAsync(10));
        Assert.Equal(2, api.ScoreSync(20));
        await SettledAsync(client);

        Assert.Equal(new[] { 10, 20 }, (await ServerStateAsync(entityId, client.Serializer)).Log);
    }

    /// <summary>This client holds only the view service, so the entity-level replay applies the calls.</summary>
    [Fact(Timeout = 30_000)]
    public async Task EveryVersionOfAForeignMethod_IsReplayed()
    {
        var (bob, bobApi, entityId) = await OpenAsync();
        await using var _ = bob;
        await using var alice = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), $"player-{Guid.NewGuid():N}");
        await alice.ConnectAsync();
        var view = await alice.CreateResolver().GetServiceAsync<ScoreBoardViewServiceApiClient>(entityId);

        await bobApi.AwardAsync(1);
        await bobApi.AwardWithBonusAsync(10, 5);
        await bobApi.AwardAsync(2);

        await WaitForAsync(() => view.MutationCount >= 3);
        Assert.Equal(new[] { 1, 15, 2 }, view.State.Log);
    }

    [Fact(Timeout = 30_000)]
    public async Task QueryAndSignalAfterACrossOptimisticCall_AreNotCrossOptimistic()
    {
        var (client, api, entityId) = await OpenAsync();
        await using var _ = client;
        var query = new ScoreBoardServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        await api.ScoreCrossAsync(10);
        await SettledAsync(client);

        Assert.False(await query.IsQueryCrossOptimisticAsync());
        api.NoteCrossOptimisticSignal();
        await WaitForAsync(() => ScoreBoardService.SignalSaw.ContainsKey(entityId));
        Assert.False(ScoreBoardService.SignalSaw[entityId]);
    }

    /// <summary>
    /// A stream advanced by a query or a signal would run ahead of the clients, who are told nothing.
    /// On a cold entity there never was one; after a call the last call's used to be left.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task QueryAndSignalAfterACall_HaveNoRandomStreams()
    {
        var (client, api, entityId) = await OpenAsync();
        await using var _ = client;
        var query = new ScoreBoardServiceQueryApi(client.Connection, client.Serializer).EntityApi(entityId);

        await api.ScoreAsync(1);
        await SettledAsync(client);

        await query.IsQueryCrossOptimisticAsync();
        Assert.False(ScoreBoardService.SawRandom["query:" + entityId]);
        api.NoteCrossOptimisticSignal();
        await WaitForAsync(() => ScoreBoardService.SawRandom.ContainsKey("signal:" + entityId));
        Assert.False(ScoreBoardService.SawRandom["signal:" + entityId]);

        await api.ScoreAsync(2);
        await SettledAsync(client);
        Assert.Equal(api.State.LastRoll, (await ServerStateAsync(entityId, client.Serializer)).LastRoll);
    }

    private async Task<ScoreBoardState> ServerStateAsync(string entityId, IMetaSerializer serializer)
        => serializer.Unpack<ScoreBoardState>(await _fixture.GrainFactory.GetGrain<IEntityGrain<ScoreBoardState>>(entityId).GetEntityStateAsync())!;

    private static Task SettledAsync(TestClientSetup client)
        => WaitForAsync(() => ((ClientDispatcher)client.MetaClient.Dispatcher).PendingRequestCount == 0);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached in 5s.");
            await Task.Delay(20);
        }
    }
}
