using Orleans.Configuration;
using SharedMeta.Auth;
using SharedMeta.Core;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Storage;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Transport.SignalR;
using VibeCodeTycoon.Server;
using VibeCodeTycoon.Shared;
using VibeCodeTycoon.Shared.Server;

// dotnet run [-- port]: serves the game, the browser client and the SignalR hub on one address.
var port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 5200;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://localhost:{port}");
// Development only by default: without it a plain `dotnet run -c Release` would not find the client's files.
builder.WebHost.UseStaticWebAssets();

var serializer = new MemoryPackMetaSerializer();
builder.Services.AddSingleton<IMetaSerializer>(serializer);

// The balance is compiled into the shared assembly, so the client has it without a network too.
var config = new BundledConfigProvider();
builder.Services.AddSingleton<IMetaConfigProvider<TycoonConfig>>(config);

builder.Services.AddSingleton(new MetaTransportOptions
{
    ServerVersion = TycoonConfig.AppVersion,
    MinClientVersion = "1.0.0",
    MaxClientVersion = "1.x.*",
    RequireAuthentication = true,
    // This check asks SharedMeta's own login, which this server does not use. A token is only given out for a
    // name that has an owner.
    ValidatePlayerIdentity = false,
});
var data = Path.Combine(builder.Environment.ContentRootPath, "data");
builder.Services.AddMetaAuth(o => o.SecretKey = PlayerKeys.SigningKey(data));

builder.Host.UseOrleans(silo => silo
    .UseLocalhostClustering(siloPort: 11111 + port - 5000, gatewayPort: 30000 + port - 5000)
    .Configure<ClusterOptions>(o =>
    {
        o.ClusterId = "vibecode-tycoon";
        o.ServiceId = "vibecode-tycoon";
    })
    .AddFileGrainStorage("Default", o =>
    {
        o.RootDirectory = data;
        o.UseOrleansSerializer = false;
    })
    .ConfigureServices(services =>
    {
        services.AddSingleton<IMetaSerializer>(serializer);
        // Calls made offline run at the time they were made, up to a day later: a ticket started at
        // 10:05 and collected at 10:06 stays collected.
        services.Configure<EntityGrainOptions>(o => o.OfflineReplayWindow = TimeSpan.FromHours(24));
        services.ConfigureMeta(svc => svc.AddSingleton<IMetaConfigProvider<TycoonConfig>>(config));
    }));

builder.Services.AddSignalR();
// Only for a client served from another address, e.g. `dotnet watch` in the client project.
builder.Services.AddCors(o => o.AddDefaultPolicy(policy => policy
    .SetIsOriginAllowed(origin => new Uri(origin).IsLoopback)
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

var app = builder.Build();

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();
app.MapHub<MetaHub>("/meta");
app.MapPlayerLogin();
app.MapFreeNames();
app.MapFallbackToFile("index.html");

app.Logger.LogInformation("VibeCode Tycoon: http://localhost:{Port}  (friends: ?player=alice, ?player=bob)", port);
await app.RunAsync();

sealed class BundledConfigProvider : IMetaConfigProvider<TycoonConfig>
{
    public TycoonConfig GetConfig(MetaConfigVersion version) => TycoonConfig.Bundled;
    public string? GetDownloadUrl(MetaConfigVersion version) => null;
}
