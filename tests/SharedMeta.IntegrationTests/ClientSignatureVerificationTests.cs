using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The server recomputes a registered client signature's hash from its content. The generator's
/// compile-time hash and the runtime one must agree for every shape — default range, a
/// [MetaMethodIdRange] assembly, and a merge of several assemblies — or real clients are refused.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ClientSignatureVerificationTests
{
    private readonly TestClusterFixture _fixture;

    public ClientSignatureVerificationTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact]
    public void GeneratedHashes_MatchContentHash()
    {
        var dense = GameServiceDiscoveryBase.ClientSignature;
        var ranged = global::SharedMeta.Test.SplitConfig.Services.GameServiceDiscoveryBase.ClientSignature;
        Assert.Equal(dense.SignatureHash, dense.ComputeHash());
        Assert.Equal(ranged.SignatureHash, ranged.ComputeHash());

        var merged = MetaClientSignature.Merge(dense, ranged);
        Assert.Equal(merged.SignatureHash, merged.ComputeHash());
        Assert.Equal(merged.SignatureHash, MetaClientSignature.Merge(ranged, dense).SignatureHash);
    }

    [Fact]
    public async Task Register_ContentThatDoesNotMatchTheHash_IsRefused()
    {
        var real = GameServiceDiscoveryBase.ClientSignature;
        // Same hash as the real build, one method dropped: registering it first must not decide
        // what every client of that build gets.
        var forged = new MetaClientSignature
        {
            SignatureHash = real.SignatureHash,
            KnownMethods = real.KnownMethods.Skip(1).ToList(),
            KnownStateTypes = real.KnownStateTypes,
        };
        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, GameServiceDiscoveryBase.ServerSignature);

        await Assert.ThrowsAsync<ArgumentException>(() => registry.RegisterAsync(forged));
    }

    [Fact]
    public async Task Register_SeparatorInjection_IsRefused()
    {
        // Two real methods folded into one entry whose name carries the separator: same canonical
        // string, same hash, different method table.
        var real = GameServiceDiscoveryBase.ClientSignature;
        var a = real.KnownMethods[0];
        var b = real.KnownMethods[1];
        var forged = new MetaClientSignature
        {
            KnownMethods = new List<KnownMethodEntry>
            {
                new()
                {
                    ServiceName = $"{a.ServiceName}.{a.Alias}@{a.Version}#{a.ArgHash:X16}|{b.ServiceName}",
                    Alias = b.Alias, Version = b.Version, ArgHash = b.ArgHash, GlobalIndex = 0,
                },
            },
            KnownStateTypes = new List<string> { string.Join(";", real.KnownStateTypes) },
        };
        forged.SignatureHash = forged.ComputeHash();
        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, GameServiceDiscoveryBase.ServerSignature);

        await Assert.ThrowsAsync<ArgumentException>(() => registry.RegisterAsync(forged));
    }

    [Fact]
    public async Task Register_RepeatedMethodId_IsRefused()
    {
        var real = GameServiceDiscoveryBase.ClientSignature;
        var methods = real.KnownMethods.Select(m => new KnownMethodEntry
        {
            ServiceName = m.ServiceName, Alias = m.Alias, Version = m.Version, ArgHash = m.ArgHash, GlobalIndex = 0,
        }).ToList();
        var signature = new MetaClientSignature { KnownMethods = methods, KnownStateTypes = real.KnownStateTypes };
        signature.SignatureHash = signature.ComputeHash();
        var registry = new ClientSignatureRegistry(_fixture.GrainFactory, GameServiceDiscoveryBase.ServerSignature);

        await Assert.ThrowsAsync<ArgumentException>(() => registry.RegisterAsync(signature));
    }
}
