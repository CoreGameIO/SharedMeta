using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Contracts, implementations and state may live in different namespaces, and an implementation
/// may have any name: every generator finds the impl through its [MetaServiceImpl] symbol instead
/// of assuming `{interface namespace}.{interface name without I}`.
/// </summary>
public class NamespaceLayoutGenerationTests
{
    private const string SplitLayout = GenericHeader + """
        namespace GenTest.Model
        {
            [MessagePack.MessagePackObject]
            public partial class WalletState : ISharedState { [MessagePack.Key(0)] public int Coins { get; set; } }

            [MessagePack.MessagePackObject]
            public partial class ShopState : ISharedState { [MessagePack.Key(0)] public int Sold { get; set; } }
        }

        namespace GenTest.Contracts.Economy
        {
            [MetaService(StateType = typeof(GenTest.Model.WalletState))]
            public interface IWallet : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] bool TrySpend(int amount);
                [MetaMethod(Mode = ExecutionMode.Server)] int Balance();
            }
        }

        namespace GenTest.Contracts.Store
        {
            [MetaService(StateType = typeof(GenTest.Model.ShopState))]
            public interface IShopService : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.CrossOptimistic)] Task<bool> Buy(string walletId, int price);
                [MetaMethod(Mode = ExecutionMode.Optimistic)] void Restock();
            }
        }

        namespace GenTest.Logic
        {
            [MetaServiceImpl(typeof(GenTest.Contracts.Economy.IWallet), typeof(GenTest.Model.WalletState))]
            public partial class WalletLogic : GenTest.Contracts.Economy.IWallet
            {
                public bool TrySpend(int amount)
                {
                    if (State.Coins < amount) return false;
                    State.Coins -= amount;
                    return true;
                }
                public int Balance() => State.Coins;
            }

            [MetaServiceImpl(typeof(GenTest.Contracts.Store.IShopService), typeof(GenTest.Model.ShopState),
                typeof(GenTest.Contracts.Economy.IWallet), DeepDesync = true)]
            public partial class StoreRules : GenTest.Contracts.Store.IShopService
            {
                public async Task<bool> Buy(string walletId, int price)
                {
                    if (!await GetIWallet(walletId).TrySpendAsync(price)) return false;
                    State.Sold++;
                    return true;
                }
                public void Restock() { State.Sold = 0; }
            }
        }
        """;

    [Fact]
    public void SharedAssembly_CompilesWithImplsElsewhereAndRenamed()
    {
        var result = RunShared(SplitLayout);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void ServerProject_CompilesWithImplsElsewhereAndRenamed()
    {
        var result = RunServer(SplitLayout);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void ClientSurfaces_InstantiateTheDeclaredImpl()
    {
        var result = RunShared(SplitLayout);
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var all = string.Join("\n", result.Run.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("GenTest.Logic.StoreRules", all);
        Assert.Contains("GenTest.Logic.WalletLogic", all);
        Assert.DoesNotContain("GenTest.Contracts.Store.ShopService", all);
        Assert.DoesNotContain("GenTest.Contracts.Economy.Wallet(", all);
    }
}
