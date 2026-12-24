using Microsoft.AspNetCore.Builder;
using SharedMeta.Core;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Transport.HttpPolling;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Session notices over a real wire: Kestrel, the HTTP polling endpoints, JSON both ways and the
/// shipped client connection. The in-process transport hands the notice object across by reference,
/// so it cannot catch a transport that never raises the event, a poll body that drops the field, or
/// a JSON context that does not know the type. Each of those leaves a permission change applied on
/// the server while the client keeps refusing calls against the set it heard at connect.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class SessionNoticeWireTests
{
    private readonly TestClusterFixture _fixture;

    public SessionNoticeWireTests(TestClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 60_000)]
    public async Task GrantWhileConnected_ReachesClientOverHttpPolling()
    {
        await using var host = await WireHost.StartAsync(_fixture);

        var playerId = "notice_http_" + Guid.NewGuid().ToString("N");
        var connection = new HttpPollingConnection(new HttpPollingConnectionOptions
        {
            ServerUrl = host.BaseUrl + "/meta",
            ClientVersion = "1.0.0",
        });
        var setup = new TestClientSetup(connection, playerId);
        await using var _ = setup;
        await setup.ConnectAsync();

        var entityId = $"notice_http_{Guid.NewGuid():N}";
        var resolver = setup.CreateResolver();
        var api = await resolver.GetServiceAsync<CounterServiceApiClient>(entityId);
        await Assert.ThrowsAsync<MetaPermissionDeniedException>(() => api.CheatSetSumAsync(1));

        var pushed = new TaskCompletionSource<PlayerPermissions>(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.MetaClient.Dispatcher.PermissionsChanged += p => pushed.TrySetResult(p);

        await new SharedMeta.Server.Core.Permissions.GrainPlayerEntitlements(_fixture.GrainFactory)
            .GrantAsync(playerId, new[] { "Cheat" });

        var set = await pushed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(set.Has("Cheat"));

        // Admitted by the client's gate and by the server's, which adopted the same notice.
        await api.CheatSetSumAsync(55);
        Assert.Equal(55, resolver.GetState<CounterState>(entityId).Sum);
    }

    /// <summary>
    /// The server tells a restarted client that its last session is over, and the client gets it with the
    /// first poll of the new one. That poll is not the last.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task RestartOverHttpPolling_NewSessionKeepsPolling()
    {
        int connects = 0;
        await using var host = await WireHost.StartAsync(_fixture, app => app.Use(async (http, next) =>
        {
            var path = http.Request.Path.Value ?? "";
            if (path.EndsWith("/session-connect")) Interlocked.Increment(ref connects);
            if (path.EndsWith("/poll") && Volatile.Read(ref connects) < 2)
            {
                try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
                catch (OperationCanceledException) { }
                return;
            }
            await next();
        }));
        var playerId = "restart_http_" + Guid.NewGuid().ToString("N");
        await using var setup = new TestClientSetup(new HttpPollingConnection(new HttpPollingConnectionOptions
        {
            ServerUrl = host.BaseUrl + "/meta",
            ClientVersion = "1.0.0",
        }), playerId);
        await setup.ConnectAsync();
        var superseded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.MetaClient.OnSessionSuperseded += _ => superseded.TrySetResult();

        await setup.MetaClient.RestartSessionAsync();

        // Both are pushed by the server, one after the other.
        var pushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.MetaClient.Dispatcher.PermissionsChanged += _ => pushed.TrySetResult();
        await Task.Delay(500);
        Assert.False(superseded.Task.IsCompleted);
        await new SharedMeta.Server.Core.Permissions.GrainPlayerEntitlements(_fixture.GrainFactory)
            .GrantAsync(playerId, new[] { "Cheat" });
        await pushed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await using var tablet = new TestClientSetup(new SharedMeta.Debug.InProcess.InProcessServer(_fixture.CreateHandlerFactory()), playerId);
        await tablet.ConnectAsync();
        await superseded.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
