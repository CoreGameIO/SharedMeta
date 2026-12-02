using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using SharedMeta.Core;
using SharedMeta.Server.Core.Config;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Config admin contract: what crosses the grain boundary, what drift does by default.</summary>
public class ConfigAdminContractTests
{
    private sealed class DriftConfig { }

    [Fact]
    public void DriftException_SurvivesOrleansSerialization()
    {
        // Thrown by IConfigAdminGrain.UploadAsync to an external cluster client.
        var serializer = new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<Serializer>();
        Exception original = new ConfigContentDriftException(typeof(DriftConfig), new MetaConfigVersion(1, 2, 3), 10, 12);

        var copy = Assert.IsType<ConfigContentDriftException>(serializer.Deserialize<Exception>(serializer.SerializeToArray(original)));

        Assert.Equal(typeof(DriftConfig).FullName, copy.ConfigTypeName);
        Assert.Equal(new MetaConfigVersion(1, 2, 3), copy.Version);
        Assert.Equal((10, 12), (copy.ExistingBytesLength, copy.NewBytesLength));
        Assert.Equal(original.Message, copy.Message);
    }

    [Fact]
    public async Task PublishIfChanged_RefusesDrift_ByDefault()
    {
        var registry = new MemoryRegistry();
        var version = new MetaConfigVersion(1, 0, 0);
        Assert.Equal(ConfigPublishOutcome.PublishedNew, await registry.PublishIfChangedAsync<DriftConfig>(version, new byte[] { 1 }));
        Assert.Equal(ConfigPublishOutcome.Unchanged, await registry.PublishIfChangedAsync<DriftConfig>(version, new byte[] { 1 }));
        await Assert.ThrowsAsync<ConfigContentDriftException>(() => registry.PublishIfChangedAsync<DriftConfig>(version, new byte[] { 2 }));
        Assert.Equal(ConfigPublishOutcome.OverwrittenAfterDrift,
            await registry.PublishIfChangedAsync<DriftConfig>(version, new byte[] { 2 }, failOnDrift: false));
    }

    private sealed class MemoryRegistry : IConfigRegistry
    {
        private readonly Dictionary<(Type, MetaConfigVersion), byte[]> _bytes = new();
        public Task<byte[]?> GetAsync(Type configType, MetaConfigVersion version)
            => Task.FromResult(_bytes.TryGetValue((configType, version), out var b) ? b : null);
        public Task<IReadOnlyList<MetaConfigVersion>> ListVersionsAsync(Type configType)
            => Task.FromResult<IReadOnlyList<MetaConfigVersion>>(_bytes.Keys.Where(k => k.Item1 == configType).Select(k => k.Item2).OrderBy(v => v).ToList());
        public Task PublishAsync(Type configType, MetaConfigVersion version, byte[] configBytes)
        {
            _bytes[(configType, version)] = configBytes;
            return Task.CompletedTask;
        }
        public Task UnpublishAsync(Type configType, MetaConfigVersion version)
        {
            _bytes.Remove((configType, version));
            return Task.CompletedTask;
        }
    }
}
