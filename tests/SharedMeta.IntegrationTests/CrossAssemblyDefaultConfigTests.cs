using SharedMeta.Test.SplitConfig.Models;
using SharedMeta.Test.SplitConfig.Services.DependencyInjection;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A <c>[ServiceConfig]</c> whose config type lives in a referenced assembly (the Models /
/// Services project split) reaches the generated <c>MetaServiceConfig</c>.
/// </summary>
public class CrossAssemblyDefaultConfigTests
{
    [Fact]
    public void ServiceConfig_FromReferencedAssembly_IsDeclared()
    {
        var config = SplitConsumerServiceServiceExtensions.GetSplitConsumerServiceServiceConfig();

        Assert.NotNull(config.ServiceConfigTypes);
        Assert.Contains(typeof(SplitConsumerConfig), config.ServiceConfigTypes!);
    }
}
