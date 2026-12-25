using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Transport;
using System.Reflection;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A simulated drop is a drop for both sides: the server ends the connection, the client has to open
/// another one. Otherwise a reconnect test passes without touching either path.
/// </summary>
public class SimulatedDropTests
{
    /// <summary>Counts what the server side of the connections was told.</summary>
    public class Handlers : DispatchProxy
    {
        public int Ended;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IMetaConnectionHandler.OnDisconnectedAsync)) Interlocked.Increment(ref Ended);
            if (method.Name == nameof(IMetaConnectionHandler.RpcCallAsync)) return Task.FromResult(new SessionResponse());
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    private sealed class Factory : IMetaConnectionHandlerFactory
    {
        public readonly List<Handlers> Created = new();
        public IBroadcastSender? Sender;

        public IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender)
        {
            Sender = broadcastSender;
            var handler = DispatchProxy.Create<IMetaConnectionHandler, Handlers>();
            Created.Add((Handlers)(object)handler);
            return handler;
        }
    }

    private static async Task<bool> SoonAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        return condition();
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InProcess_RandomDrop_EndsTheConnectionOnTheServer(bool onCall)
    {
        var factory = new Factory();
        var server = new InProcessServer(factory);
        var connection = server.CreateConnection();
        var dropped = 0;
        connection.OnDisconnected += _ => dropped++;
        await connection.ConnectAsync();

        server.FailureSettings.DisconnectProbability = 1;
        if (onCall) await Assert.ThrowsAnyAsync<Exception>(() => connection.RpcCallAsync(new RpcCallRequest()));
        else factory.Sender!.SendBroadcast(new SessionResponse());
        server.FailureSettings.DisconnectProbability = 0;

        Assert.False(connection.IsConnected);
        Assert.Equal(1, dropped);
        Assert.True(await SoonAsync(() => factory.Created[0].Ended == 1), "the server still holds the connection");
        await connection.ConnectAsync();
        await connection.RpcCallAsync(new RpcCallRequest());
        Assert.Single(server.GetActiveConnections());
        Assert.Equal(0, factory.Created[1].Ended);
    }

    /// <summary>The client may connect again right in the handler of the drop.</summary>
    [Fact(Timeout = 30_000)]
    public async Task InProcess_ReconnectInsideTheDropHandler_KeepsTheNewConnection()
    {
        var factory = new Factory();
        var server = new InProcessServer(factory);
        var connection = server.CreateConnection();
        await connection.ConnectAsync();
        connection.OnDisconnected += _ => connection.ConnectAsync().GetAwaiter().GetResult();

        await server.ForceDisconnectAsync(connection.ConnectionId);

        Assert.True(connection.IsConnected);
        await connection.RpcCallAsync(new RpcCallRequest());
        Assert.Equal(1, factory.Created[0].Ended);
        Assert.Equal(0, factory.Created[1].Ended);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DebugWrapper_Drop_ClosesTheRealConnection(bool byPacketLoss)
    {
        var factory = new Factory();
        var server = new InProcessServer(factory);
        using var connection = new DebugConnectionWrapper(server.CreateConnection());
        int dropped = 0, received = 0;
        connection.OnDisconnected += _ => dropped++;
        connection.OnNotice += _ => received++;
        await connection.ConnectAsync();

        if (byPacketLoss)
        {
            connection.Settings.PacketLossPercent = 100;
            await Assert.ThrowsAnyAsync<Exception>(() => connection.RpcCallAsync(new RpcCallRequest()));
            connection.Settings.PacketLossPercent = 0;
        }
        else connection.SimulateDisconnect();

        Assert.False(connection.IsConnected);
        Assert.Equal(1, dropped);
        factory.Sender!.SendNotice(new SessionNotice());
        Assert.Equal(0, received);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.RpcCallAsync(new RpcCallRequest()));
        Assert.True(await SoonAsync(() => factory.Created[0].Ended == 1), "the server still holds the connection");

        await connection.ConnectAsync();

        Assert.True(connection.IsConnected);
        await connection.RpcCallAsync(new RpcCallRequest());
        factory.Sender!.SendNotice(new SessionNotice());
        Assert.Equal(1, received);
        Assert.Equal(1, dropped);
    }
}
