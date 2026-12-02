using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Several assemblies with [MetaService] interfaces in one process: each numbers its methods from
/// its [MetaMethodIdRange] start, an overlap fails the build, and the server merges their signatures.
/// </summary>
public class MethodIdRangeGenerationTests
{
    private static string Assembly(string ns, string range) => GenericHeader + range + $$"""

        namespace {{ns}}
        {
            [MessagePack.MessagePackObject]
            public partial class {{ns.Replace(".", "")}}State : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof({{ns.Replace(".", "")}}State))]
            public interface I{{ns.Replace(".", "")}}Service : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] int Get();
                [MetaMethod(Mode = ExecutionMode.Optimistic)] void Bump();
            }

            [MetaServiceImpl(typeof(I{{ns.Replace(".", "")}}Service), typeof({{ns.Replace(".", "")}}State))]
            public partial class {{ns.Replace(".", "")}}Service : I{{ns.Replace(".", "")}}Service
            {
                public int Get() => State.V;
                public void Bump() { State.V++; }
            }
        }
        """;

    [Fact]
    public void Range_OffsetsEveryIdAndIsRecordedOnTheAssembly()
    {
        var result = RunShared(Assembly("Alpha", "[assembly: MetaMethodIdRange(1000)]"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var discovery = result.File("GameServiceDiscovery.g.cs");
        Assert.Contains("public const ushort IAlphaService_Bump_v0 = 1000;", discovery);
        Assert.Contains("public const ushort IAlphaService_Get_v0 = 1001;", discovery);
        Assert.Contains("GlobalIndex = 1001,", discovery);
        Assert.Contains("[assembly: global::SharedMeta.Core.MetaServiceAssembly(1000, 2, \"Alpha\", \"Alpha\")]", discovery);
    }

    [Fact]
    public void NoRange_StartsAtZero_AndKeepsTheHash()
    {
        var withoutRange = RunShared(Assembly("Alpha", "")).File("GameServiceDiscovery.g.cs");
        var atZero = RunShared(Assembly("Alpha", "[assembly: MetaMethodIdRange(0)]")).File("GameServiceDiscovery.g.cs");

        Assert.Contains("public const ushort IAlphaService_Bump_v0 = 0;", withoutRange);
        Assert.Equal(withoutRange, atZero);
    }

    [Fact]
    public void MovingTheRange_ChangesTheSignatureHashes()
    {
        static string Hashes(string discovery) => string.Join("|", discovery.Split('\n')
            .Where(l => l.Contains("SignatureHash ="))
            .Select(l => l.Trim()));

        var a = Hashes(RunShared(Assembly("Alpha", "")).File("GameServiceDiscovery.g.cs"));
        var b = Hashes(RunShared(Assembly("Alpha", "[assembly: MetaMethodIdRange(500)]")).File("GameServiceDiscovery.g.cs"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void TwoAssembliesWithoutRanges_FailWithIdRange()
    {
        var result = RunMulti(new[] { Assembly("Alpha", ""), Assembly("Beta", "") });

        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_ID_RANGE", error.Id);
        Assert.Contains("GenTest.Shared0", error.GetMessage());
        Assert.Contains("GenTest.Shared1", error.GetMessage());
    }

    [Fact]
    public void SharedAssemblyReferencingAnother_ChecksAgainstIt()
    {
        // The second assembly is compiled against the first: its own build already sees the clash.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RunMulti(new[] { Assembly("Alpha", ""), Assembly("Beta", "[assembly: MetaMethodIdRange(1)]") }, chain: true));
        Assert.Contains("SHMETA_ID_RANGE", ex.Message);
    }

    [Fact]
    public void DisjointRanges_ServerMergesBothSignatures()
    {
        var result = RunMulti(new[] { Assembly("Alpha", ""), Assembly("Beta", "[assembly: MetaMethodIdRange(100)]") });

        Assert.Empty(result.GeneratorErrors);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("MetaServerSignature.Merge(global::Alpha.GameServiceDiscoveryBase.ServerSignature, global::Beta.GameServiceDiscoveryBase.ServerSignature)",
            result.File("ServerMetaConfiguration.g.cs"));
    }

    [Fact]
    public void RangePastTheIdSpace_FailsWithOverflowOnly()
    {
        var result = RunShared(Assembly("Alpha", "[assembly: MetaMethodIdRange(65534)]"));
        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_ID_OVERFLOW", error.Id);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void TwoAssembliesInOneNamespace_FailWithServiceNamespace()
    {
        var second = GenericHeader + "[assembly: MetaMethodIdRange(100)]" + """

            namespace Alpha
            {
                [MessagePack.MessagePackObject]
                public partial class OtherState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(OtherState))]
                public interface IOtherService : IMetaService { [MetaMethod(Mode = ExecutionMode.Optimistic)] void Bump(); }

                [MetaServiceImpl(typeof(IOtherService), typeof(OtherState))]
                public partial class OtherService : IOtherService { public void Bump() { State.V++; } }
            }
            """;
        var result = RunMulti(new[] { Assembly("Alpha", ""), second });

        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_SERVICE_NS", error.Id);
        Assert.Contains("'Alpha'", error.GetMessage());
    }

    [Fact]
    public void ServicesOfOneStateFromTwoAssemblies_UseTheirOwnIdTables()
    {
        // Beta adds a service over Alpha's state: the provider's gates name each method's id
        // through its own interface namespace.
        var beta = GenericHeader + "[assembly: MetaMethodIdRange(100)]" + """

            namespace Beta
            {
                [MetaService(StateType = typeof(Alpha.AlphaState))]
                public interface IBetaExtra : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Signal)] void Ping(int x);
                    [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Patch();
                }

                [MetaServiceImpl(typeof(IBetaExtra), typeof(Alpha.AlphaState))]
                public partial class BetaExtra : IBetaExtra
                {
                    public void Ping(int x) { }
                    public void Patch() { State.V++; }
                }
            }
            """;
        var result = RunMulti(new[] { Assembly("Alpha", ""), beta }, chain: true);

        Assert.Empty(result.GeneratorErrors);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var config = result.File("ServerMetaConfiguration.g.cs");
        Assert.Contains("global::Beta.Generated.GameMethodIds.IBetaExtra_Ping_v0", config);
        Assert.Contains("global::Beta.Generated.GameMethodIds.IBetaExtra_Patch_v0 => global::SharedMeta.Core.ExecutionMode.ServerPatch", config);
    }
}
