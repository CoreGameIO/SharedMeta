using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.Mux;
using SharedMeta.Server.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class MuxHubTests
{
    public class Handler : DispatchProxy
    {
        public string Id = "";
        public List<string> Calls = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            if (method.Name == nameof(IMetaConnectionHandler.RpcCallAsync))
                return Id.EndsWith("#2")
                    ? Task.FromException<SessionResponse>(new InvalidOperationException("the second player's call fails"))
                    : Task.FromResult(new SessionResponse { SequenceNumber = 7 });
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    private sealed class Factory : IMetaConnectionHandlerFactory
    {
        public readonly List<Handler> Created = new();

        public IMetaConnectionHandler Create(string connectionId, IBroadcastSender broadcastSender)
        {
            var handler = DispatchProxy.Create<IMetaConnectionHandler, Handler>();
            ((Handler)(object)handler).Id = connectionId;
            Created.Add((Handler)(object)handler);
            return handler;
        }
    }

    private sealed class Connection : HubCallerContext
    {
        public override string ConnectionId => "c";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() { }
    }

    private sealed class NoClients : IHubCallerClients<IMuxMetaHubClient>
    {
        private static readonly IMuxMetaHubClient None = DispatchProxy.Create<IMuxMetaHubClient, Handler>();
        public IMuxMetaHubClient Caller => None;
        public IMuxMetaHubClient Others => None;
        public IMuxMetaHubClient All => None;
        public IMuxMetaHubClient OthersInGroup(string groupName) => None;
        public IMuxMetaHubClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => None;
        public IMuxMetaHubClient Client(string connectionId) => None;
        public IMuxMetaHubClient Clients(IReadOnlyList<string> connectionIds) => None;
        public IMuxMetaHubClient Group(string groupName) => None;
        public IMuxMetaHubClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => None;
        public IMuxMetaHubClient Groups(IReadOnlyList<string> groupNames) => None;
        public IMuxMetaHubClient User(string userId) => None;
        public IMuxMetaHubClient Users(IReadOnlyList<string> userIds) => None;
    }

    private static (MuxHub Hub, Factory Factory) Create()
    {
        var factory = new Factory();
        return (new MuxHub(factory, NullLogger<MuxHub>.Instance) { Context = new Connection(), Clients = new NoClients() }, factory);
    }

    /// <summary>Only this call ends the session in the metrics; the teardown of the channel does not see the player any more.</summary>
    [Fact]
    public async Task PlayerThatLeaves_IsDisconnectedOnTheServer()
    {
        var (hub, factory) = Create();
        await hub.RpcCall(1, new RpcCallRequest());

        await hub.GracefulDisconnect(1);

        Assert.Equal(new[] { "RpcCallAsync", "GracefulDisconnectAsync", "OnDisconnectedAsync", "Dispose" }, factory.Created.Single().Calls);
    }

    [Fact]
    public async Task FailingCall_DoesNotTakeTheOthersOfTheBatchWithIt()
    {
        var (hub, _) = Create();
        var request = new BatchRpcRequest();
        for (int tag = 1; tag <= 3; tag++)
            request.Entries.Add(new BatchRpcEntry { SessionTag = tag, CorrelationId = tag * 10, Request = new RpcCallRequest() });

        var response = await hub.BatchRpcCall(request);

        Assert.Equal(new[] { 10, 20, 30 }, response.Results.Select(r => r.CorrelationId));
        Assert.Equal(new long?[] { 7, null, 7 }, response.Results.Select(r => (long?)r.Response?.SequenceNumber));
    }
}
