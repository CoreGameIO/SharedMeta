using SharedMeta.Client;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>One attempt at a time opens a session, whoever starts it.</summary>
[Collection(TestClusterCollection.Name)]
public class ConnectRaceTests
{
    private readonly TestClusterFixture _fixture;

    public ConnectRaceTests(TestClusterFixture fixture) => _fixture = fixture;

    private ControllableConnection Connection() => new(new InProcessServer(_fixture.CreateHandlerFactory()));

    private static MetaClient Client(ControllableConnection connection)
    {
        var client = new MetaClient(connection, new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(), new MetaClientOptions
        {
            PlayerId = $"race-{Guid.NewGuid():N}",
            ClientAppVersion = "1.0.0",
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = true,
            Offline = new OfflineQueueOptions { NetworkWaitProbeIntervalMs = 0 },
        });
        client.Resolver.RegisterAllServices();
        return client;
    }

    private static async Task PlayAsync(MetaClient client)
    {
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>($"base-{Guid.NewGuid():N}");
        await api.RecordProgressAsync(1);
        for (int i = 0; i < 200 && ((ClientDispatcher)client.Dispatcher).PendingRequestCount > 0; i++) await Task.Delay(25);
        Assert.Equal(0, ((ClientDispatcher)client.Dispatcher).PendingRequestCount);
        Assert.True(client.IsSessionConnected);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectionDropsAndReturnsDuringTheFirstConnect_NoOtherSessionIsOpenedMeanwhile()
    {
        var connection = Connection();
        await using var client = Client(connection);
        connection.BeforeSessionAnswer = async () =>
        {
            connection.BeforeSessionAnswer = null;
            await connection.SimulateDropAndReturnAsync();
            await Task.Delay(300);
        };

        await Assert.ThrowsAsync<IOException>(() => client.ConnectAsync());
        await Task.Delay(300);
        Assert.Equal(1, connection.SessionConnectCount);
        Assert.False(client.IsSessionConnected);

        await client.ConnectAsync();
        Assert.Equal(2, connection.SessionConnectCount);
        await PlayAsync(client);
    }

    [Fact(Timeout = 30_000)]
    public async Task TwoConnectsAtOnce_ShareOneSession()
    {
        var connection = Connection();
        await using var client = Client(connection);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.BeforeSessionAnswer = () => answer.Task;

        var first = client.ConnectAsync();
        var second = client.ConnectAsync();
        await Task.Delay(200);
        answer.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, connection.SessionConnectCount);
        await PlayAsync(client);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedConnectHangs_WhatItBringsLaterIsRefused(bool answersDuringTheNextConnect)
    {
        var connection = Connection();
        await using var client = Client(connection);
        client.AbandonedConnectLimit = TimeSpan.FromMilliseconds(300);
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.BeforeSessionAnswer = () =>
        {
            connection.BeforeSessionAnswer = () => next.Task;
            return hanging.Task;
        };
        await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(80));

        var connecting = client.ConnectAsync();
        for (int i = 0; i < 200 && connection.SessionConnectCount < 2; i++) await Task.Delay(25);
        if (answersDuringTheNextConnect)
        {
            hanging.SetResult();
            await Task.Delay(200);
        }
        next.SetResult();
        await connecting;
        hanging.TrySetResult();
        await Task.Delay(200);

        Assert.Equal(2, connection.SessionConnectCount);
        await PlayAsync(client);
    }

    [Fact(Timeout = 30_000)]
    public async Task TakenOverWhileDialling_PlayerIsNotTakenBack()
    {
        var connection = Connection();
        await using var client = Client(connection);
        await client.ConnectAsync();
        var superseded = 0;
        client.OnSessionSuperseded += _ => superseded++;
        connection.SimulateReconnectExhausted();
        connection.NetworkAvailable = true;
        var statuses = new List<ConnectionStatus>();
        client.OnConnectionStatusChanged += (status, _) => statuses.Add(status);
        connection.BeforeConnected = () =>
        {
            connection.BeforeConnected = null;
            connection.PushSessionEnd("Session superseded by new connection");
            return Task.CompletedTask;
        };

        Assert.False(await client.TryReconnectNowAsync());
        Assert.Equal(1, connection.SessionConnectCount);
        Assert.Equal(1, superseded);
        Assert.Empty(statuses);

        // The player wants to go on here.
        await client.RestartSessionAsync();
        await PlayAsync(client);
    }

    [Fact(Timeout = 30_000)]
    public async Task RestartAfterALostAnswer_OwnSessionIsNotTakenForAnotherDevice()
    {
        var connection = Connection();
        await using var client = Client(connection);
        await client.ConnectAsync();
        var superseded = 0;
        client.OnSessionSuperseded += _ => superseded++;

        connection.BeforeSessionAnswer = () =>
        {
            connection.BeforeSessionAnswer = null;
            throw new IOException("Answer lost");
        };
        await Assert.ThrowsAsync<IOException>(() => client.RestartSessionAsync());
        await client.RestartSessionAsync();

        await PlayAsync(client);
        Assert.Equal(0, superseded);
    }
}
