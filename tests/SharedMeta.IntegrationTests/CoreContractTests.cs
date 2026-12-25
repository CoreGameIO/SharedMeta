using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SharedMeta.Core;
using SharedMeta.Core.Network;
using SharedMeta.Core.Transport;
using SharedMeta.Orleans.Config.Admin;
using SharedMeta.Server.Core.Config.Admin;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Small promises of public types that nothing else in the framework relies on.</summary>
public class CoreContractTests
{
    /// <summary>A generated server with another Orleans than the framework's restores two versions of it.</summary>
    [Theory]
    [InlineData("OrleansVersion", "Microsoft.Orleans.Server")]
    [InlineData("SerilogAspNetCoreVersion", "Serilog.AspNetCore")]
    [InlineData("MemoryPackVersion", "MemoryPack")]
    [InlineData("MessagePackVersion", "MessagePack")]
    public void ProjectWizard_PinsThePackageVersionsOfTheFramework(string constant, string package)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", ".."));
        var wizard = File.ReadAllText(Path.Combine(root, "com.coregame.sharedmeta", "Editor", "SharedMetaProjectWizard.cs"));
        var props = File.ReadAllText(Path.Combine(root, "Directory.Packages.props"));

        var pinned = Regex.Match(wizard, $"const string {constant} = \"([^\"]+)\"").Groups[1].Value;
        var used = Regex.Match(props, $"Include=\"{Regex.Escape(package)}\" Version=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEqual("", used);
        Assert.Equal(used, pinned);
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>These modes shape the generated code, so as an override nothing would act on them.</summary>
    [Theory]
    [InlineData(ExecutionMode.Query)]
    [InlineData(ExecutionMode.Signal)]
    [InlineData(ExecutionMode.LocalQuery)]
    [InlineData(ExecutionMode.Notification)]
    public void StructuralModes_CannotBeSetOrOverridden(ExecutionMode mode)
    {
        var provider = new ExecutionModeProvider();
        Assert.Throws<ArgumentException>(() => provider.SetMode(1, mode));

        provider.SetMode(1, ExecutionMode.ServerPatch);
        Assert.Equal(mode, provider.GetMode(1, mode));
        Assert.Equal(ExecutionMode.ServerPatch, provider.GetMode(1, ExecutionMode.Optimistic));
    }

    /// <summary>A network of one's own that knows nothing about cancellation.</summary>
    [Fact]
    public async Task CancelledCall_IsNotSent_ByANetworkWithoutCancellation()
    {
        var sent = 0;
        INetwork network = new PlainNetwork(() => sent++);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => network.CallAsync<int>(1, default, false, 0, null, RpcCallFlags.None, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => network.CallVoidAsync(1, default, false, 0, null, RpcCallFlags.None, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => network.CallBytesAsync(1, default, false, 0, null, RpcCallFlags.None, cancelled.Token));
        Assert.Equal(0, sent);

        await network.CallVoidAsync(1, default, false, 0, null, RpcCallFlags.None, CancellationToken.None);
        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClientVersionOptions_NeedNoConfiguration(bool withConfiguration)
    {
        var services = new ServiceCollection();
        if (withConfiguration)
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [ClientVersionOptions.SectionName + ":Current"] = "3.1.0" }).Build());
        services.ConfigureConfigs(_ => { });
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<ClientVersionOptions>>().Value;

        Assert.Equal(withConfiguration ? "3.1.0" : new ClientVersionOptions().Current, options.Current);
    }

    /// <summary>Only what the interface leaves no choice about.</summary>
    private sealed class PlainNetwork(Action onCall) : INetwork
    {
        public string ClientId => "plain";
        public string? PlayerId => null;
        public string? EntityId => null;
        public long LastKnownEntitySequence => 0;
        public ClientSignatureAnnotated? Annotated { get; set; }
        public EntityAugmentedCapabilities? EntityCapabilities { get; set; }
        public long ServerTimeTicks => 0;
        public bool DeepDesyncActive => false;
        public PlayerPermissions? Permissions => null;

        public Task<CallResponse<T>> CallAsync<T>(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
        {
            onCall();
            return Task.FromResult(new CallResponse<T>());
        }

        public Task<VoidCallResponse> CallVoidAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
        {
            onCall();
            return Task.FromResult(new VoidCallResponse());
        }

        public Task<ByteCallResponse> CallBytesAsync(ushort methodId, ReadOnlyMemory<byte> args, bool isCrossOptimistic = false, long serverTimeTicks = 0, PayloadDebug? debug = null, RpcCallFlags flags = RpcCallFlags.None)
        {
            onCall();
            return Task.FromResult(new ByteCallResponse());
        }

        public Task<DesyncReportResponse?> SendDesyncReportAsync(DesyncReportRequest request) => Task.FromResult<DesyncReportResponse?>(null);
        public void SuppressBroadcasts() { }
        public void ResumeBroadcasts() { }
        public event Action<NetworkBroadcast>? OnBroadcastPre { add { } remove { } }
        public event Action<NetworkBroadcast>? OnBroadcast { add { } remove { } }
        public event Action<string>? OnDisconnected { add { } remove { } }
    }
}
