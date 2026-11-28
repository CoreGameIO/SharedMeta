using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>An OwnerOnly entity: only the player whose id is the entity id may subscribe.</summary>
    [MemoryPackable]
    public partial class PrivateVaultState : ISharedState
    {
        [MemoryPackOrder(0)] public int Coins { get; set; }
    }

    [MetaService(StateType = typeof(PrivateVaultState), AccessPolicy = EntityAccessPolicy.OwnerOnly)]
    public interface IPrivateVaultService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        int Deposit(int amount);
    }

    [MetaServiceImpl(typeof(IPrivateVaultService), typeof(PrivateVaultState))]
    public partial class PrivateVaultService : IPrivateVaultService
    {
        public int Deposit(int amount)
        {
            State.Coins += amount;
            return State.Coins;
        }
    }
}
