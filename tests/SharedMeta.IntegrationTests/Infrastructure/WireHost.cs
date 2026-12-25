using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedMeta.Debug.Mux;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Transport.HttpPolling;
using SharedMeta.Transport.SignalR;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>
/// The test cluster behind a real web server: HTTP polling at <c>/meta</c>, SignalR at <c>/meta-hub</c>
/// and the multiplexed SignalR at <c>/meta-mux</c>.
/// </summary>
internal sealed class WireHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string BaseUrl { get; }

    private WireHost(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public static async Task<WireHost> StartAsync(TestClusterFixture fixture, Action<WebApplication>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(fixture.CreateHandlerFactory());
        builder.Services.AddSingleton(sp => new HttpPollingConnectionManager(
            sp.GetRequiredService<IMetaConnectionHandlerFactory>(), fixture.LoggerFactory));
        // Resolved by the endpoints as an optional service; left unregistered, minimal APIs would
        // bind it from the request body instead.
        builder.Services.AddSingleton(new MetaTransportOptions());
        builder.Services.AddSignalR();
        services?.Invoke(builder.Services);

        var app = builder.Build();
        configure?.Invoke(app);
        app.MapMetaHttpPolling("/meta");
        app.MapHub<MetaHub>("/meta-hub");
        app.MapMetaMuxHub("/meta-mux");
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new WireHost(app, address.TrimEnd('/'));
    }

    /// <summary>The server is told to stop, and still answers: as long as the rest of its shutdown takes.</summary>
    public void BeginStopping() => _app.Lifetime.StopApplication();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
