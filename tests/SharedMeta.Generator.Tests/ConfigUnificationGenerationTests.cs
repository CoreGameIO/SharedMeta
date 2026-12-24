using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// <c>[ServiceConfig]</c> is the only config declaration: per-type boundaries, a state-wide set of
/// config types on the server, per-service sets on the client, and typed migration gates.
/// </summary>
public class ConfigUnificationGenerationTests
{
    private const string TwoServicesOneState = GenericHeader + """
        namespace GenTest
        {
            [MetaConfig] public class ShopCfg { public int Price { get; set; } }
            [MetaConfig]
            [MetaConfigStructureBoundary("2.0", Reason = "split")]
            public class VaultCfg { public int Capacity { get; set; } }

            [MessagePack.MessagePackObject]
            public partial class PoolState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(PoolState))]
            [ServiceConfig(typeof(ShopCfg), "Prices")]
            public interface IShop : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] int Buy();
            }

            [MetaService(StateType = typeof(PoolState))]
            [ServiceConfig(typeof(VaultCfg), "Limits")]
            public interface IVault : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] int Store();
            }

            [MetaServiceImpl(typeof(IShop), typeof(PoolState))]
            public partial class Shop : IShop { public int Buy() => Prices.Price; }

            [MetaServiceImpl(typeof(IVault), typeof(PoolState))]
            public partial class Vault : IVault { public int Store() => Limits.Capacity; }
        }
        """;

    [Fact]
    public void ServerProvider_ServesEveryConfigOfTheState()
    {
        var result = RunServer(TwoServicesOneState);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("_serviceConfigTypes = new System.Type[] { typeof(GenTest.ShopCfg), typeof(GenTest.VaultCfg) }",
            result.File("ServerMetaConfiguration.g.cs"));
    }

    [Fact]
    public void ClientRegistration_ListsOnlyTheServicesOwnConfigs()
    {
        var result = RunShared(TwoServicesOneState);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var shop = result.File("ShopServiceExtensions.g.cs");
        Assert.Contains("ServiceConfigTypes = new System.Type[] { typeof(GenTest.ShopCfg) }", shop);
        Assert.DoesNotContain("VaultCfg", shop);
        Assert.DoesNotContain("ConfigType =", shop);
    }

    [Fact]
    public void StructureBoundary_IsHarvestedFromServiceConfig()
    {
        var discovery = RunShared(TwoServicesOneState).File("GameServiceDiscovery.g.cs");

        Assert.Contains("ConfigTypeFullName = \"GenTest.VaultCfg\"", discovery);
        Assert.Contains("ConfigTypeFullNames = new string[] { \"GenTest.VaultCfg\" }", discovery);
        Assert.Contains("ConfigTypeFullNames = new string[] { \"GenTest.ShopCfg\" }", discovery);
    }

    [Fact]
    public void ReorderedServiceConfigs_KeepTheSameAccessors()
    {
        static string Source(string first, string second) => GenericHeader + $$"""
            namespace GenTest
            {
                [MetaConfig] public class ACfg { public int A { get; set; } }
                [MetaConfig] public class BCfg { public int B { get; set; } }
                [MessagePack.MessagePackObject]
                public partial class RState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(RState))]
                {{first}}
                {{second}}
                public interface IReorder : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Optimistic)] int Sum();
                }

                [MetaServiceImpl(typeof(IReorder), typeof(RState))]
                public partial class Reorder : IReorder { public int Sum() => First.A + Second.B; }
            }
            """;

        var a = "[ServiceConfig(typeof(ACfg), \"First\")]";
        var b = "[ServiceConfig(typeof(BCfg), \"Second\")]";
        foreach (var result in new[] { RunShared(Source(a, b)), RunShared(Source(b, a)) })
        {
            Assert.True(result.Errors.Count == 0, result.ErrorText);
            var client = result.File("ReorderApiClient.g.cs");
            Assert.Contains("public GenTest.ACfg First => _configs?.Get<GenTest.ACfg>()!;", client);
            Assert.Contains("public GenTest.BCfg Second => _configs?.Get<GenTest.BCfg>()!;", client);
        }
    }

    [Fact]
    public void MetaStateVersionWithoutConfigType_IsAnError()
    {
        var result = RunServer(GenericHeader + """
            namespace GenTest
            {
                [MetaConfig] public class GateCfg { public int V { get; set; } }
                [MessagePack.MessagePackObject]
                [MetaStateVersion(2, "2.0", null)]
                public partial class GState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(GState))]
                [ServiceConfig(typeof(GateCfg), "Gate")]
                public interface IGated : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] int Get();
                }

                [MetaServiceImpl(typeof(IGated), typeof(GState))]
                public partial class Gated : IGated
                {
                    [MetaInit] public Task<int> Init(int version) => Task.FromResult(2);
                    public int Get() => State.V;
                }
            }
            """);

        Assert.Contains(result.Errors, e => e.GetMessage().Contains("names no config type"));
    }

    [Fact]
    public void GlobalStateWithoutConfig_CompilesOnTheServer()
    {
        var result = RunServer(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                [EntityScope(EntityScope.Global)]
                public partial class BoardState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(BoardState))]
                public interface IBoard : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] int Get();
                }

                [MetaServiceImpl(typeof(IBoard), typeof(BoardState))]
                public partial class Board : IBoard { public int Get() => State.V; }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    private static string GatedService(string init) => GenericHeader + $$"""
        namespace GenTest
        {
            [MetaConfig] public class GateCfg { public int V { get; set; } }
            [MessagePack.MessagePackObject]
            [MetaStateVersion(2, "2.0", typeof(GateCfg))]
            public partial class GState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(GState))]
            [ServiceConfig(typeof(GateCfg), "Gate")]
            public interface IGated : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] int Get();
            }

            [MetaServiceImpl(typeof(IGated), typeof(GState))]
            public partial class Gated : IGated
            {
                {{init}}
                public int Get() => State.V;
            }
        }
        """;

    [Theory]
    [InlineData("", "none of its services has a [MetaInit]")]
    [InlineData("[MetaInit] public Task<int> A(int v) => Task.FromResult(v); [MetaInit] public Task<int> B(int v) => Task.FromResult(v);", "a service has one [MetaInit] method")]
    [InlineData("[MetaInit] public Task<int> Init(string v) => Task.FromResult(1);", "must be an instance method 'Task<int> Init(int version)'")]
    [InlineData("[MetaInit] public int Init(int v) => v;", "must be an instance method 'Task<int> Init(int version)'")]
    public void InvalidMetaInitSetup_IsAnError(string init, string message)
    {
        var result = RunServer(GatedService(init));
        Assert.Contains(result.Errors, e => e.GetMessage().Contains(message));
    }

    private const string NestedAndStatelessSource = """
        namespace GenTest
        {
            public static class Feature
            {
                [MetaConfig, MetaConfigStructureBoundary("2.0")]
                public class Cfg { public int V { get; set; } }
            }

            [MetaConfig] public class PricingCfg { public int Cost { get; set; } }
            [StatelessMetaService(typeof(PricingCfg))] public interface IPricing { int Get(); }
            [StatelessMetaServiceImpl(typeof(IPricing))] public partial class Pricing : IPricing { public int Get() => Config.Cost; }

            [MessagePack.MessagePackObject]
            public partial class NState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(NState))]
            [ServiceConfig(typeof(Feature.Cfg), "Cfg")]
            public interface INested : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] int Get();
            }

            [MetaServiceImpl(typeof(INested), typeof(NState))]
            public partial class Nested : INested { public int Get() => Cfg.V; }
        }
        """;

    [Fact]
    public void NestedConfig_IsNamedAsTypeFullName_WhereTheRuntimeComparesNames()
    {
        // Clients send typeof(T).FullName ("Outer+Inner"); the display string is "Outer.Inner".
        var shared = RunShared(GenericHeader + NestedAndStatelessSource);
        Assert.True(shared.Errors.Count == 0, shared.ErrorText);
        var generated = string.Join("\n", shared.Run.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("ConfigTypeFullName = \"GenTest.Feature+Cfg\"", generated);
        Assert.DoesNotContain("\"GenTest.Feature.Cfg\"", generated);

        var server = RunServer(GenericHeader + NestedAndStatelessSource);
        Assert.True(server.Errors.Count == 0, server.ErrorText);
        var config = server.File("ServerMetaConfiguration.g.cs");
        Assert.Contains("_n == typeof(GenTest.Feature.Cfg).FullName", config);
    }

    [Fact]
    public void StatelessClientExtension_AsksForTheNestedConfigByTypeFullName()
    {
        var shared = RunShared(GenericHeader + """
            namespace GenTest
            {
                public static class Shop
                {
                    [MetaConfig] public class PriceCfg { public int Cost { get; set; } }
                }
                [StatelessMetaService(typeof(Shop.PriceCfg))] public interface IPrices { int Get(); }
                [StatelessMetaServiceImpl(typeof(IPrices))] public partial class Prices : IPrices { public int Get() => Config.Cost; }
            }
            """);
        Assert.True(shared.Errors.Count == 0, shared.ErrorText);
        var generated = string.Join("\n", shared.Run.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("ResolveStatelessConfigVersionAsync(typeof(GenTest.Shop.PriceCfg).FullName!", generated);
        Assert.DoesNotContain("ResolveStatelessConfigVersionAsync(\"GenTest.Shop.PriceCfg\"", generated);
    }

    [Fact]
    public void StatelessOnlyConfig_IsServedAndCatalogued()
    {
        var server = RunServer(GenericHeader + NestedAndStatelessSource);
        Assert.True(server.Errors.Count == 0, server.ErrorText);
        var config = server.File("ServerMetaConfiguration.g.cs");
        Assert.Contains("_n == typeof(GenTest.PricingCfg).FullName", config);   // byte source / download URL
        Assert.Contains("HandleAsync<GenTest.PricingCfg>", config);              // catalog
        Assert.Contains("OwnerStateType = null", config);
    }

    [Fact]
    public void GateOnlyConfig_IsResolvedThroughItsOwnProvider()
    {
        // MigCfg gates schema 2 but no service binds it: its provider exists only to answer which
        // version a client resolves.
        var result = RunServer(GenericHeader + """
            namespace GenTest
            {
                [MetaConfig] public class BoundCfg { public int V { get; set; } }
                [MetaConfig] public class MigCfg { public int V { get; set; } }
                [MessagePack.MessagePackObject]
                [MetaStateVersion(2, "2.0", typeof(MigCfg))]
                public partial class MState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(MState))]
                [ServiceConfig(typeof(BoundCfg), "Bound")]
                public interface IMig : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] int Get();
                }

                [MetaServiceImpl(typeof(IMig), typeof(MState))]
                public partial class Mig : IMig
                {
                    [MetaInit] public Task<int> Init(int version, int target) => Task.FromResult(target);
                    public int Get() => State.V;
                }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var config = result.File("ServerMetaConfiguration.g.cs");
        Assert.Contains("IMetaConfigProvider<GenTest.MigCfg>? _configProvider_GenTest_MigCfg;", config);
        Assert.Contains("_configProvider_GenTest_MigCfg!.ResolveForClient(callerClientVersion, _configVersionPolicyResolver_GenTest_MigCfg)", config);
        Assert.Contains("MetaConfigVersionResolver? _configVersionPolicyResolver_GenTest_MigCfg", config);
        Assert.Contains("MetaConfigVersionResolver.ForType(typeof(GenTest.MigCfg))", config);
        // A gate-only type is not a context config.
        Assert.Contains("_serviceConfigTypes = new System.Type[] { typeof(GenTest.BoundCfg) }", config);
    }
}
