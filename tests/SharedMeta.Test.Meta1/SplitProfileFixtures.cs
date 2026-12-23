using System.Collections.Generic;
using System.Threading.Tasks;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    // One player's data split across three entities: a purchase in the bag spends from the wallet,
    // and the wallet writes the ledger. The logs are order-sensitive: a part applied twice, skipped
    // or applied out of order shows in them.

    [MemoryPackable]
    [EntityScope(EntityScope.Private)]
    [OfflineReplay(MaxWindowSeconds = 86_400)]
    public partial class SplitBagState : ISharedState
    {
        [MemoryPackOrder(0)] public List<int> Items { get; set; } = new();
        [MemoryPackOrder(1)] public int Refused { get; set; }
        [MemoryPackOrder(2)] public long LastBuyTicks { get; set; }
    }

    [MemoryPackable]
    public partial class SplitWalletState : ISharedState
    {
        [MemoryPackOrder(0)] public int Gold { get; set; }
        [MemoryPackOrder(1)] public List<int> Log { get; set; } = new();
    }

    [MemoryPackable]
    public partial class SplitLedgerState : ISharedState
    {
        [MemoryPackOrder(0)] public List<int> Entries { get; set; } = new();
    }

    [MetaService(StateType = typeof(SplitBagState), Idempotent = true)]
    public interface ISplitBagService : IMetaService
    {
        /// <summary>Spends from the wallet, then keeps the item.</summary>
        [MetaMethod(Alias = "Buy", Mode = ExecutionMode.CrossOptimistic)]
        Task<bool> Buy(string walletId, int price);

        /// <summary>Reads the wallet first and decides on what it read.</summary>
        [MetaMethod(Alias = "BuyIfRich", Mode = ExecutionMode.CrossOptimistic)]
        Task<bool> BuyIfRich(string walletId, int price);

        /// <summary>Two hops to the same wallet in one call.</summary>
        [MetaMethod(Alias = "BuyTwo", Mode = ExecutionMode.CrossOptimistic)]
        Task<int> BuyTwo(string walletId, int first, int second);

        [MetaMethod(Alias = "BuyPlain", Mode = ExecutionMode.CrossOptimistic, Idempotent = false)]
        Task<bool> BuyPlain(string walletId, int price);

        /// <summary>Buys even when the wallet could not write the ledger.</summary>
        [MetaMethod(Alias = "BuyUnrecorded", Mode = ExecutionMode.CrossOptimistic)]
        Task BuyUnrecorded(string walletId, int price);

        /// <summary>Tells the wallet and does not wait for it.</summary>
        [MetaMethod(Alias = "Sell", Mode = ExecutionMode.CrossOptimistic)]
        Task Sell(string walletId, int price);

        /// <summary>The wallet counts such a purchase in a trigger, which writes the ledger too.</summary>
        [MetaMethod(Alias = "BuyCounted", Mode = ExecutionMode.CrossOptimistic)]
        Task<bool> BuyCounted(string walletId, int price);

        /// <summary>The price depends on what is in the bag.</summary>
        [MetaMethod(Alias = "BuyNext", Mode = ExecutionMode.CrossOptimistic)]
        Task<bool> BuyNext(string walletId);

        /// <summary>Changes an entity of many players.</summary>
        [MetaMethod(Alias = "Donate", Mode = ExecutionMode.CrossOptimistic)]
        Task Donate(string clanId, int amount);

        [MetaMethod(Alias = "Put", Mode = ExecutionMode.Optimistic)]
        void Put(int item);
    }

    [MetaServiceImpl(typeof(ISplitBagService), typeof(SplitBagState), typeof(ISplitWalletService), typeof(IOfflineSharedClanService))]
    public partial class SplitBagService : ISplitBagService
    {
        public async Task<bool> Buy(string walletId, int price)
        {
            State.LastBuyTicks = Context.ServerTimeTicks;
            var paid = await GetISplitWalletService(walletId).TrySpendAsync(price);
            if (paid) State.Items.Add(price);
            else State.Refused++;
            return paid;
        }

        public async Task<bool> BuyIfRich(string walletId, int price)
        {
            if (await GetISplitWalletService(walletId).GetGoldAsync() < price)
            {
                State.Refused++;
                return false;
            }
            return await Buy(walletId, price);
        }

        public async Task<int> BuyTwo(string walletId, int first, int second)
        {
            var bought = 0;
            if (await Buy(walletId, first)) bought++;
            if (await Buy(walletId, second)) bought++;
            return bought;
        }

        public Task<bool> BuyPlain(string walletId, int price) => Buy(walletId, price);

        public async Task BuyUnrecorded(string walletId, int price)
        {
            await GetISplitWalletService(walletId).SpendUnrecordedAsync(price);
            State.Items.Add(price);
        }

        public async Task Sell(string walletId, int price)
        {
            State.Items.Remove(price);
            await GetISplitWalletService(walletId).ReceiveAsync(price);
        }

        public async Task<bool> BuyCounted(string walletId, int price)
        {
            var paid = await GetISplitWalletService(walletId).SpendCountedAsync(price);
            if (paid) State.Items.Add(price);
            return paid;
        }

        public Task<bool> BuyNext(string walletId) => Buy(walletId, State.Items.Count + 1);

        public async Task Donate(string clanId, int amount)
        {
            await GetIOfflineSharedClanService(clanId).ContributeAsync(amount);
            State.Items.Add(amount);
        }

        public void Put(int item) => State.Items.Add(item);
    }

    [MetaService(StateType = typeof(SplitWalletState), Idempotent = true)]
    public interface ISplitWalletService : IMetaService
    {
        [MetaMethod(Alias = "Earn", Mode = ExecutionMode.Optimistic)]
        void Earn(int amount);

        [MetaMethod(Alias = "EarnPlain", Mode = ExecutionMode.Optimistic, Idempotent = false)]
        void EarnPlain(int amount);

        [MetaMethod(Alias = "Grant", Mode = ExecutionMode.Server)]
        void Grant(int amount);

        [MetaMethod(Alias = "GetGold", Mode = ExecutionMode.Query)]
        int GetGold();

        [MetaMethod(Alias = "TrySpend", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        Task<bool> TrySpend(int amount);

        [MetaMethod(Alias = "SpendUnrecorded", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        Task SpendUnrecorded(int amount);

        [MetaMethod(Alias = "SpendCounted", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        Task<bool> SpendCounted(int amount);

        bool HasGoldLeft();

        [Trigger(On = "SpendCounted", Condition = "HasGoldLeft")]
        Task CountSpending();

        [MetaMethod(Alias = "Receive", Mode = ExecutionMode.Notification)]
        void Receive(int amount);
    }

    [MetaServiceImpl(typeof(ISplitWalletService), typeof(SplitWalletState), typeof(ISplitLedgerService))]
    public partial class SplitWalletService : ISplitWalletService
    {
        public void Earn(int amount)
        {
            State.Gold += amount;
            State.Log.Add(amount);
        }

        public void Receive(int amount) => Earn(amount);

        public void EarnPlain(int amount) => Earn(amount);

        public void Grant(int amount) => Earn(amount);

        public int GetGold() => State.Gold;

        public async Task<bool> TrySpend(int amount)
        {
            if (State.Gold < amount) return false;
            State.Gold -= amount;
            State.Log.Add(-amount);
            await GetISplitLedgerService(Context.EntityId!).AppendAsync(amount);
            return true;
        }

        public Task<bool> SpendCounted(int amount) => TrySpend(amount);

        public bool HasGoldLeft() => State.Gold > 0;

        public async Task CountSpending()
        {
            if (State.Gold == 7777) throw new System.InvalidOperationException("Unlucky");
            State.Log.Add(1000);
            await GetISplitLedgerService(Context.EntityId!).AppendAsync(1000);
        }

        public async Task SpendUnrecorded(int amount)
        {
            State.Gold -= amount;
            State.Log.Add(-amount);
            try { await GetISplitLedgerService(Context.EntityId!).AppendAsync(amount); }
            catch (System.Exception) { State.Log.Add(0); }
        }
    }

    [MetaService(StateType = typeof(SplitLedgerState), Idempotent = true)]
    public interface ISplitLedgerService : IMetaService
    {
        [MetaMethod(Alias = "Append", Mode = ExecutionMode.Server, GenerateClientApi = false)]
        void Append(int amount);

        [MetaMethod(Alias = "Note", Mode = ExecutionMode.Optimistic)]
        void Note(int value);
    }

    [MetaServiceImpl(typeof(ISplitLedgerService), typeof(SplitLedgerState))]
    public partial class SplitLedgerService : ISplitLedgerService
    {
        public void Append(int amount) => State.Entries.Add(amount);
        public void Note(int value) => State.Entries.Add(-value);
    }
}
