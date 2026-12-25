using System.Collections;
using System.Reflection;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.Mux;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Transport.HttpPolling;
using SharedMeta.Transport.SignalR;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>What the connections share: nothing the server answers gets lost on the way to the client.</summary>
public class MetaHubConnectionTests
{
    [Fact]
    public async Task SessionConnect_CarriesEveryFieldOfTheAnswer()
    {
        var hub = DispatchProxy.Create<IMetaHub, AnsweringHub>();
        var result = await new OverHub(hub).SessionConnectAsync("player");
        AssertCarried(((AnsweringHub)hub).Answer!, result);
    }

    [Fact]
    public async Task Subscribe_CarriesEveryFieldOfTheAnswer()
    {
        var hub = DispatchProxy.Create<IMetaHub, AnsweringHub>();
        var result = await new OverHub(hub).SubscribeAsync("entity", 1);
        AssertCarried(((AnsweringHub)hub).Answer!, result);
    }

    [Fact]
    public async Task ListsMissingInTheAnswer_AreEmpty()
    {
        var connected = await new OverHub(new Bare()).SessionConnectAsync("player");
        Assert.Empty(connected.MissedPackets);
        Assert.Empty((await new OverHub(new Bare()).SubscribeAsync("entity", 1)).StateBytes);
    }

    [Fact]
    public void VerdictForAClient_IsACopyWithTheIdInsteadOfTheName()
    {
        var verdict = (SubscriptionResult)Filled(typeof(SubscriptionResult));
        verdict.StateTypeName = "Counter";

        var copy = verdict.ForClient(7);

        Assert.NotSame(verdict, copy);
        Assert.Equal(("", (ushort)7), (copy.StateTypeName, copy.StateTypeId));
        Assert.Equal("Counter", verdict.StateTypeName);
        foreach (var property in typeof(SubscriptionResult).GetProperties().Where(p => p.Name is not ("StateTypeName" or "StateTypeId")))
            Assert.Equal(property.GetValue(verdict), property.GetValue(copy));
    }

    /// <summary>"No URL" and "the server could not say" are different faults, and the second one has a cause.</summary>
    [Fact]
    public async Task ConfigUrl_AFailingResolver_ReachesTheClientAndTheServerLog()
    {
        var request = new ConfigDownloadUrlRequest { ConfigTypeName = "Balance", ConfigMajorVersion = 1 };
        var log = new ServerLog();

        var answer = new BrokenResolver().Answer(request, log);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => new OverHub(new Bare { ConfigUrl = answer }).GetConfigDownloadUrlAsync("Balance", default));

        Assert.Contains("the storage key is wrong", error.Message);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(log.Exceptions));
        Assert.Null(await new OverHub(new Bare { ConfigUrl = ((IConfigDownloadUrlResolver?)null).Answer(request) }).GetConfigDownloadUrlAsync("Balance", default));
    }

    private sealed class BrokenResolver : IConfigDownloadUrlResolver
    {
        public string? GetDownloadUrl(string configTypeName, SharedMeta.Core.MetaConfigVersion version)
            => throw new UnauthorizedAccessException("the storage key is wrong");
    }

    private sealed class ServerLog : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<Exception?> Exceptions = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Exceptions.Add(exception);
    }

    /// <summary>A default in the contract answers without asking the server, or says that it cannot.</summary>
    [Fact]
    public void EveryHub_ImplementsTheMethodsThatHaveADefault()
    {
        var assemblies = new[] { typeof(IMetaHub), typeof(HttpPollingConnection), typeof(MetaHub), typeof(MetaHubProxy), typeof(MuxConnection) }
            .Select(t => t.Assembly).Distinct();
        var hubs = assemblies.SelectMany(a => a.GetTypes()).Where(t => t.IsClass && !t.IsAbstract && typeof(IMetaHub).IsAssignableFrom(t)).ToList();
        Assert.Equal(5, hubs.Count);

        foreach (var hub in hubs)
        {
            var map = hub.GetInterfaceMap(typeof(IMetaHub));
            for (var i = 0; i < map.InterfaceMethods.Length; i++)
                Assert.False(map.TargetMethods[i] is not { } target || target.DeclaringType == typeof(IMetaHub),
                    $"{hub} does not implement {map.InterfaceMethods[i].Name}");
        }
    }

    private static void AssertCarried(object answer, object result)
    {
        var onResult = result.GetType().GetProperties().ToDictionary(p => p.Name);
        foreach (var property in answer.GetType().GetProperties().Where(p => p.CanWrite))
        {
            Assert.True(onResult.TryGetValue(property.Name, out var target), $"{result.GetType().Name} has no {property.Name}");
            Assert.True(Equals(property.GetValue(answer), target!.GetValue(result)), $"{property.Name} is not carried over");
        }
    }

    /// <summary>An object with a value other than the default in every property.</summary>
    private static object Filled(Type type)
    {
        var filled = Activator.CreateInstance(type)!;
        foreach (var property in type.GetProperties().Where(p => p.CanWrite))
        {
            var t = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            property.SetValue(filled,
                t == typeof(string) ? property.Name
                : t == typeof(bool) ? true
                : t == typeof(Guid) ? Guid.NewGuid()
                : t.IsEnum ? Enum.GetValues(t).Cast<object>().Last()
                : t.IsPrimitive ? Convert.ChangeType(42, t)
                : t.IsArray ? Array.CreateInstance(t.GetElementType()!, 1)
                : typeof(IList).IsAssignableFrom(t) ? Activator.CreateInstance(t)
                : System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t));
        }
        return filled;
    }

    public class AnsweringHub : DispatchProxy
    {
        public object? Answer;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var type = method!.ReturnType.GetGenericArguments()[0];
            Answer = Filled(type);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type).Invoke(null, new[] { Answer });
        }
    }

    private sealed class OverHub(IMetaHub hub) : MetaHubConnection
    {
        public override string ConnectionId => "";
        public override bool IsConnected => true;
        public override Task ConnectAsync() => Task.CompletedTask;
        public override Task DisconnectAsync() => Task.CompletedTask;
        public override Task GracefulDisconnectAsync() => Task.CompletedTask;
        public override void Dispose() { }
        protected override IMetaHub RequireHub() => hub;
    }

    /// <summary>Answers with what a JSON reader makes of lists that are not there.</summary>
    private sealed class Bare : IMetaHub
    {
        public Task<SessionConnectResponse> SessionConnect(SessionConnectRequest request) => Task.FromResult(new SessionConnectResponse { MissedPackets = null! });
        public Task<SubscribeResponse> Subscribe(SubscribeRequest request) => Task.FromResult(new SubscribeResponse { StateBytes = null! });
        public Task<UnsubscribeResponse> Unsubscribe(UnsubscribeRequest request) => throw new NotSupportedException();
        public Task<SessionResponse> RpcCall(RpcCallRequest request) => throw new NotSupportedException();
        public Task<QueryCallResponse> QueryCall(QueryCallRequest request) => throw new NotSupportedException();
        public Task SignalCall(SignalCallRequest request) => throw new NotSupportedException();
        public Task<AcknowledgeResponse> AcknowledgeSequence(AcknowledgeRequest request) => throw new NotSupportedException();
        public ConfigDownloadUrlResponse? ConfigUrl;
        public Task<ConfigDownloadUrlResponse> GetConfigDownloadUrl(ConfigDownloadUrlRequest request) => Task.FromResult(ConfigUrl!);
        public Task<DebugOptionsResponse> SetDebugOptions(DebugOptionsRequest request) => throw new NotSupportedException();
        public Task<DesyncReportResponse> SendDesyncReport(DesyncReportRequest request) => throw new NotSupportedException();
        public Task GracefulDisconnect() => throw new NotSupportedException();
    }
}
