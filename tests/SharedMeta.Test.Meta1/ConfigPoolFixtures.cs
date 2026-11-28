using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    // Two services on one state, each binding a config the other does not. A client holding only
    // one service's API must still replay the other service's broadcasts under that service's
    // config — the configs of an entity are a pool over its whole state, not over the service
    // that opened the connection.

    [MetaConfigVersion(Client = "1.x.*", Config = "1.0.0")]
    [MetaConfigVersion(Client = "2.x.*", Config = "2.0.0")]
    public class PoolShopConfig
    {
        public int Price { get; set; }
    }

    [MetaConfigVersion(Client = "1.x.*", Config = "1.0.0")]
    [MetaConfigVersion(Client = "2.x.*", Config = "2.0.0")]
    public class PoolVaultConfig
    {
        public int Capacity { get; set; }
    }

    [SharedState]
    [MemoryPackable]
    public partial class ConfigPoolState : ISharedState
    {
        [MemoryPackOrder(0)] public int LastPrice { get; set; }
        [MemoryPackOrder(1)] public int LastCapacity { get; set; }
    }

    [MetaService(StateType = typeof(ConfigPoolState))]
    [ServiceConfig(typeof(PoolShopConfig), "Shop")]
    public interface IPoolShopService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        int Buy();

        [MetaMethod(Mode = ExecutionMode.Query)]
        int GetLastPrice();
    }

    [MetaServiceImpl(typeof(IPoolShopService), typeof(ConfigPoolState))]
    public partial class PoolShopService : IPoolShopService
    {
        public int Buy()
        {
            State.LastPrice = Shop.Price;
            return Shop.Price;
        }

        public int GetLastPrice() => State.LastPrice;
    }

    [MetaService(StateType = typeof(ConfigPoolState))]
    [ServiceConfig(typeof(PoolVaultConfig), "Vault")]
    public interface IPoolVaultService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        int Store();

        [MetaMethod(Mode = ExecutionMode.Query)]
        int GetLastCapacity();
    }

    [MetaServiceImpl(typeof(IPoolVaultService), typeof(ConfigPoolState))]
    public partial class PoolVaultService : IPoolVaultService
    {
        public int Store()
        {
            State.LastCapacity = Vault.Capacity;
            return Vault.Capacity;
        }

        public int GetLastCapacity() => State.LastCapacity;
    }
}
