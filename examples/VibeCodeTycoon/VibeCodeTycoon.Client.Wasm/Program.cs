using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using VibeCodeTycoon.Client;
using VibeCodeTycoon.Client.Game;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddSingleton<Loc>();
builder.Services.AddSingleton<GameSession>();
await builder.Build().RunAsync();
