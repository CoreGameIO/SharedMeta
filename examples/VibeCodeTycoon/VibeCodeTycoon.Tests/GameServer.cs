using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Hosting;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Transport;
using VibeCodeTycoon.Shared;
using VibeCodeTycoon.Shared.Client;
using VibeCodeTycoon.Shared.Server;
using Xunit;

namespace VibeCodeTycoon.Tests;

/// <summary>The real server without a network. Its rooms do everything in a few seconds.</summary>
public sealed class GameServer : IAsyncLifetime
{
    private IHost _host = null!;
    private InProcessServer _connections = null!;

    public static TycoonConfig C { get; } = FastRooms();
    public IGrainFactory Grains => _host.Services.GetRequiredService<IGrainFactory>();

    // A copy: the other tests read the bundled one at the same time.
    private static TycoonConfig FastRooms()
    {
        var config = new TycoonConfig();
        foreach (var p in typeof(TycoonConfig).GetProperties().Where(p => p.CanWrite)) p.SetValue(config, p.GetValue(TycoonConfig.Bundled));
        config.Rooms = new RoomBalance { QuickWaitSec = 2, StartCountdownSec = 1, PauseLeadSec = 1, PauseAnswerSec = 3, PauseMaxSec = 60, PausesPerPlayer = 2 };
        return config;
    }

    public async Task InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering(siloPort: 11961, gatewayPort: 30961)
                .AddMemoryGrainStorage("Default")
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());
                    services.Configure<EntityGrainOptions>(o => o.OfflineReplayWindow = TimeSpan.FromHours(24));
                    services.ConfigureMeta(svc => svc.AddSingleton<IMetaConfigProvider<TycoonConfig>>(new Provider()));
                }))
            .Build();
        await _host.StartAsync();
        _connections = new InProcessServer(_host.Services.GetRequiredService<IMetaConnectionHandlerFactory>());
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    public async Task<Person> ConnectAsync(string playerId)
    {
        var person = new Person(playerId, _connections.CreateConnection());
        await person.OpenAsync();
        return person;
    }

    private sealed class Provider : IMetaConfigProvider<TycoonConfig>
    {
        public TycoonConfig GetConfig(MetaConfigVersion version) => C;
        public string? GetDownloadUrl(MetaConfigVersion version) => null;
    }
}

/// <summary>A player with the production client.</summary>
public sealed class Person(string id, IConnection connection) : IDesyncDiagnostics, IAsyncDisposable
{
    private MetaClient _client = null!;

    public string Id => id;
    public StudioServiceApiClient Studio { get; private set; } = null!;
    public RoomServiceApiClient Room { get; private set; } = null!;
    public StudioState State => Studio.State;
    public RoomRacer Racer => Room.State.Racer(id)!;
    public long ServerNow => _client.ServerTimeTicks / TimeSpan.TicksPerSecond;
    public long Now => StudioRules.Clock(State, ServerNow);
    public List<string> Desyncs { get; } = new();

    public async Task OpenAsync()
    {
        _client = new MetaClient(connection, new MemoryPackMetaSerializer(), new MetaClientOptions
        {
            PlayerId = id,
            ClientAppVersion = TycoonConfig.AppVersion,
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = true,
            Diagnostics = this,
        });
        _client.Resolver.RegisterConfigProvider<TycoonConfig>(new StaticConfigProvider<TycoonConfig>(GameServer.C));
        _client.Resolver.RegisterAllServices();
        await _client.ConnectAsync();
        Studio = await _client.GetStudioServiceAsync();
    }

    public async Task EnterAsync(string code)
    {
        Assert.Equal(ActionResult.Ok, await Studio.JoinRoomAsync(code, 3));
        await OpenRoomAsync();
    }

    public async Task OpenRoomAsync() => Room = await _client.GetRoomServiceAsync(RoomRules.EntityId(State.RoomCode));
    public Task<RoomServiceApiClient> OpenRoomAsync(string code) => _client.GetRoomServiceAsync(RoomRules.EntityId(code));

    public async Task UntilAsync(Func<bool> done, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (done()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"{id}: {what} did not happen");
    }

    /// <summary>Merges small tickets, whatever comes of them, until the studio has this many features.</summary>
    public async Task WorkAsync(int features)
    {
        while (State.Features < features)
        {
            if (State.PendingEventId is var e and > 0) await Studio.ResolveEventAsync(e, false);
            var desk = State.Desks[0];
            if (desk.Status == DeskStatus.Idle) await Studio.StartTicketAsync(0, 1);
            else if (desk.Status == DeskStatus.Hallucinated) await Studio.ResolveHallucinationAsync(0, HallucinationFix.ShipAnyway);
            else if (StudioRules.IsReady(desk, Now)) await Studio.CollectTicketAsync(0);
            await Task.Delay(100);
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    void IDesyncDiagnostics.OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult) => Desyncs.Add(methodName);
    void IDesyncDiagnostics.OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) { }
    Task<StateComparisonResult> IDesyncDiagnostics.CompareFullStateAsync(string entityId) => throw new NotSupportedException();
    void IDesyncDiagnostics.OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta) => Desyncs.Add(methodName + " random");
}
