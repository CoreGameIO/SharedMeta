using SharedMeta.Client;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.SplitConfig.Models;
using SharedMeta.Test.SplitConfig.Services.Client;
using SharedMeta.Test.SplitConfig.Services.DependencyInjection;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The test silo hosts two service assemblies: SharedMeta.Test.Meta1 (ids from 0) and
/// SharedMeta.Test.SplitConfig.Services (ids from 1000, [assembly: MetaMethodIdRange]). One
/// connection with the merged client signature calls into both.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class MultiAssemblyServiceTests
{
    private readonly TestClusterFixture _fixture;

    public MultiAssemblyServiceTests(TestClusterFixture fixture) => _fixture = fixture;

    private static readonly MetaClientSignature MergedClientSignature = MetaClientSignature.Merge(
        SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
        SharedMeta.Test.SplitConfig.Services.GameServiceDiscoveryBase.ClientSignature);

    [Fact]
    public void Signatures_KeepEachAssemblysIds()
    {
        var split = Assert.Single(TestClusterFixture.ServerSignature.Methods, m => m.ServiceName == "ISplitConsumerService");
        Assert.Equal(SharedMeta.Test.SplitConfig.Services.Generated.GameMethodIds.ISplitConsumerService_Bump_v0, split.GlobalIndex);
        Assert.True(split.GlobalIndex >= 1000);

        var counter = TestClusterFixture.ServerSignature.ResolveMethodId("ICounterService", "Add", 0);
        Assert.Equal(SharedMeta.Test.Meta1.Generated.GameMethodIds.ICounterService_Add_v0, counter);
        Assert.Contains(typeof(SplitConsumerState).FullName!, TestClusterFixture.ServerSignature.StateTypes);
    }

    [Fact(Timeout = 30_000)]
    public async Task OneConnection_CallsServicesOfBothAssemblies()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, $"multi_{Guid.NewGuid():N}", clientSignature: MergedClientSignature);
        client.MetaClient.Resolver.AddSplitConsumerServiceServices();
        client.MetaClient.Resolver.RegisterConfigProvider(new StaticConfigProvider<SplitConsumerConfig>(new SplitConsumerConfig()));
        await client.ConnectAsync();
        var resolver = client.CreateResolver();

        var counter = await resolver.GetServiceAsync<CounterServiceApiClient>($"counter_{Guid.NewGuid():N}");
        var split = await resolver.GetServiceAsync<SplitConsumerServiceApiClient>($"split_{Guid.NewGuid():N}");

        await counter.AddValueAsync(5, 1);
        Assert.Equal(1, await split.BumpAsync());
        Assert.Equal(2, await split.BumpAsync());
        await counter.AddValueAsync(2, 2);

        Assert.Equal(7L, counter.State.Sum);
        Assert.Equal(2, split.State.Counter);
        Assert.Empty(client.DetectedIssues);
    }

    [Fact]
    public void ClientDefault_MergesEveryRegisteredAssembly()
    {
        // Both assemblies' module initializers have run by now; the default is their merge.
        var merged = ClientSignatureDefault.Value!;
        Assert.Contains(merged.KnownMethods, m => m.ServiceName == "ISplitConsumerService");
        Assert.Contains(merged.KnownMethods, m => m.ServiceName == "ICounterService");
    }
}
