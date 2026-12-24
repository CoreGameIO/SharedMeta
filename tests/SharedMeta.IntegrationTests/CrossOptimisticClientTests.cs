using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// CrossOptimistic calls of a real client. It runs the call on its own copies of all the entities, so
/// at rest each copy must equal the server's state.
/// </summary>
[Collection(TestClusterCollection.Name)]
public partial class CrossOptimisticClientTests
{
    private readonly TestClusterFixture _fixture;
    private readonly string _bagId = $"split_bag_{Guid.NewGuid():N}";
    private readonly string _walletId = $"split_wallet_{Guid.NewGuid():N}";

    public CrossOptimisticClientTests(TestClusterFixture fixture) => _fixture = fixture;

    private IEntityGrain<SplitBagState> BagGrain => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitBagState>>(_bagId);
    private IEntityGrain<SplitWalletState> WalletGrain => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitWalletState>>(_walletId);
    private IEntityGrain<SplitLedgerState> LedgerGrain => _fixture.GrainFactory.GetGrain<IEntityGrain<SplitLedgerState>>(_walletId);

    /// <summary>
    /// The game closed the wallet while the purchase waited, and the wallet's answer turned out to be
    /// another one. The bag, still open, was computed from the old answer.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TargetClosedBeforeTheAnswer_CallerIsCorrected()
    {
        const string call = nameof(IEntityGrainBase.HandleCallAsync);
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.SimulateReconnectExhausted();
        Assert.False(await alice.Bag.BuyIfRichAsync(_walletId, 1000));
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), call);
        try
        {
            await alice.LoseSessionAsync();
            await alice.ReconnectAsync();
            await alice.Dispatcher.UnsubscribeAsync(_walletId, typeof(SplitWalletState).FullName!);
            await alice.Dispatcher.UnsubscribeAsync(_walletId, typeof(SplitLedgerState).FullName!);
            await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5000);
        }
        finally
        {
            LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), call);
        }

        await alice.SettledAsync();
        await WaitForAsync(() => alice.Bag.State.Items.SequenceEqual(new[] { 1000 }) && alice.Bag.State.Refused == 0);
        Assert.Equal(new[] { 1000 }, (await StateAsync(BagGrain)).Items);
    }

    /// <summary>
    /// Every purchase of a long offline session is refused, as another device emptied the wallet. The
    /// game has only the bag open, so each answer is a surprise.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task EveryAnswerOfALongQueueDiffers_CallerIsCorrected()
    {
        await using var alice = await OpenAsync(gold: 1000);
        alice.Connection.SimulateReconnectExhausted();
        for (int i = 0; i < 150; i++) Assert.True(await alice.Bag.BuyAsync(_walletId, 1));
        await alice.Dispatcher.UnsubscribeAsync(_walletId, typeof(SplitWalletState).FullName!);
        await alice.Dispatcher.UnsubscribeAsync(_walletId, typeof(SplitLedgerState).FullName!);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -1000);
        await alice.LoseSessionAsync();
        await alice.ReconnectAsync();

        await alice.SettledAsync();
        await WaitForAsync(() => alice.Bag.State.Items.Count == 0 && alice.Bag.State.Refused == 150);
        Assert.Equal(150, (await StateAsync(BagGrain)).Refused);
        Assert.Empty(alice.Issues);
    }

    /// <summary>
    /// The client does not run a Notification itself, so it needs the wallet's broadcast like any other
    /// subscriber. Left out of it, its next call to the wallet would wait for that number forever.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NotificationFromACall_ReachesItsOwnClient()
    {
        await using var alice = await OpenAsync();

        await alice.Bag.PutAsync(30);
        await alice.Bag.SellAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);

        await alice.SettledAsync();
        // The income may arrive before or after the player's own call ran, so only the sums are compared.
        await WaitForAsync(() => alice.Wallet.State.Gold == 35);
        Assert.Equal(35, (await StateAsync(WalletGrain)).Gold);
        Assert.Empty(alice.Bag.State.Items);
        Assert.Empty(alice.Issues);
    }

    // ── Offline ──────────────────────────────────────────────────────────

    /// <summary>
    /// Purchases made offline, between direct calls to the same entities. After a lost session the
    /// snapshots contain none of them; after a resumed one the client keeps its copies.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallsMadeOffline_ReachEveryEntityOnceAndInOrder(bool loseSession)
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.SimulateReconnectExhausted();

        Assert.True(await alice.Bag.BuyAsync(_walletId, 30));
        await alice.Wallet.EarnAsync(5);
        await alice.Ledger.NoteAsync(1);
        Assert.Equal(2, await alice.Bag.BuyTwoAsync(_walletId, 10, 20));
        Assert.False(await alice.Bag.BuyIfRichAsync(_walletId, 1000));
        await alice.Bag.PutAsync(7);
        AssertCopies();

        if (loseSession) await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        AssertCopies();
        await alice.SettledAsync();

        AssertCopies();
        await AssertCopiesAsync(alice);

        void AssertCopies()
        {
            Assert.Equal(new[] { 30, 10, 20, 7 }, alice.Bag.State.Items);
            Assert.Equal(1, alice.Bag.State.Refused);
            Assert.Equal(new[] { 100, -30, 5, -10, -20 }, alice.Wallet.State.Log);
            Assert.Equal(new[] { 30, -1, 10, 20 }, alice.Ledger.State.Entries);
        }
    }

    /// <summary>The server ran the call; its answer is lost, then the session. The call is sent again.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnswerLost_CallIsSentAgainAndAppliedOnce(bool loseSession)
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.LoseAnswers = true;
        await alice.Bag.BuyAsync(_walletId, 30);
        await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 1);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyAsync(_walletId, 20);

        if (loseSession) await alice.LoseSessionAsync();
        alice.Connection.LoseAnswers = false;
        await alice.ReconnectAsync();
        Assert.Equal(new[] { 100, -30, -20 }, alice.Wallet.State.Log);
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 30, 20 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, -20 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30, 20 }, alice.Ledger.State.Entries);
    }

    /// <summary>
    /// The gold was spent elsewhere meanwhile, so a purchase the client already shows is refused. With
    /// the session kept only the wallet comes back changed, and the bag still has to lose the item.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WalletChangedElsewhere_PurchaseIsTakenBack(bool loseSession)
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.SimulateReconnectExhausted();
        Assert.True(await alice.Bag.BuyAsync(_walletId, 80));
        await alice.Bag.PutAsync(7);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -50);

        if (loseSession) await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        await WaitForAsync(() => alice.Bag.State.Refused == 1);
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 7 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -50 }, alice.Wallet.State.Log);
        Assert.Empty(alice.Ledger.State.Entries);
    }

    /// <summary>
    /// One entity comes back changed and the purchase still ends the same. Its other half stays where it
    /// is: applied again it would be charged twice, and the entities need no reload.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bag")]
    [InlineData("wallet")]
    [InlineData("ledger")]
    public async Task OneEntityChangedElsewhere_OthersKeepTheirPart(string changed)
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Bag.BuyTwoAsync(_walletId, 10, 20);
        if (changed == "bag") await CallAsOtherAsync(BagGrain, Ids.ISplitBagService_Put_v0, 5);
        else if (changed == "wallet") await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 5);
        else await CallAsOtherAsync(LedgerGrain, Ids.ISplitLedgerService_Note_v0, 5);
        var subscribes = alice.Connection.Subscribes.Count;

        await alice.ReconnectAsync();
        Assert.Equal(changed == "bag" ? new[] { 5, 30, 10, 20 } : new[] { 30, 10, 20 }, alice.Bag.State.Items);
        Assert.Equal(changed == "wallet" ? new[] { 100, 5, -30, -10, -20 } : new[] { 100, -30, -10, -20 }, alice.Wallet.State.Log);
        Assert.Equal(changed == "ledger" ? new[] { -5, 30, 10, 20 } : new[] { 30, 10, 20 }, alice.Ledger.State.Entries);
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(subscribes, alice.Connection.Subscribes.Count);
    }

    /// <summary>
    /// The server stopped halfway: the wallet and the ledger wrote their part, the bag did not. The
    /// snapshots show the same half, and the client has to add only the missing one.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallAppliedInPart_ClientAddsOnlyTheMissingPart(bool loseSession)
    {
        await using var alice = await OpenAsync(gold: 100);
        await StopBeforeTheBagWritesAsync(alice, () => alice.Bag.BuyAsync(_walletId, 30));
        Assert.Equal(new[] { 100, -30 }, (await StateAsync(WalletGrain)).Log);
        Assert.Empty((await StateAsync(BagGrain)).Items);

        if (loseSession) await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30 }, alice.Ledger.State.Entries);
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, -30 }, alice.Wallet.State.Log);
    }

    /// <summary>
    /// The same stop, but the wallet had refused what the client had counted on. The repeated call gets
    /// the wallet's first answer, even though there is enough gold by then; so must the client.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallAppliedInPart_ClientUsesTheAnswerTheServerGave()
    {
        await using var alice = await OpenAsync(gold: 100);
        // Unknown to the client: its copy of the wallet gets the news after its own call.
        alice.Connection.HoldPushes = true;
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -90);
        await StopBeforeTheBagWritesAsync(alice, () => alice.Bag.BuyAsync(_walletId, 30));
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, 500);
        alice.Connection.HoldPushes = false;

        await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        Assert.Empty(alice.Bag.State.Items);
        Assert.Equal(1, alice.Bag.State.Refused);
        await alice.SettledAsync();

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 100, -90, 500 }, alice.Wallet.State.Log);
    }

    // ── A reload while online ────────────────────────────────────────────

    /// <summary>
    /// The server asks to load one entity again while purchases wait for their answers. The new copy
    /// must contain them, and the other entities must not get them twice.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bag", true)]
    [InlineData("wallet", true)]
    [InlineData("ledger", true)]
    [InlineData("bag", false)]
    [InlineData("wallet", false)]
    [InlineData("ledger", false)]
    public async Task EntityReloadedWhileCallsWait_CopyContainsThem(string reloaded, bool idempotent)
    {
        await using var alice = await OpenAsync(gold: 100);
        // Held at the bag: the wallet's snapshot must be taken before the purchase reaches it.
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        alice.Connection.DropRpcCalls = !idempotent;
        await (idempotent ? alice.Bag.BuyAsync(_walletId, 30) : alice.Bag.BuyPlainAsync(_walletId, 30));
        await alice.Wallet.EarnAsync(5);
        var subscribes = alice.Connection.Subscribes.Count;

        alice.Connection.Push(Lost(reloaded));
        await WaitForAsync(() => alice.Connection.Subscribes.Count > subscribes);
        await Task.Delay(200);

        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, 5 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30 }, alice.Ledger.State.Entries);
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        if (!idempotent)
        {
            alice.Connection.DropRpcCalls = false;
            alice.Connection.SimulateReconnectExhausted();
            await alice.ReconnectAsync();
        }
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The snapshot is taken, then a purchase is made and answered, and only then the snapshot arrives.
    /// The purchase is neither in it nor among the waiting calls.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bag")]
    [InlineData("wallet")]
    [InlineData("ledger")]
    public async Task CallAnsweredDuringAReload_KeepsItsEffect(string reloaded)
    {
        await using var alice = await OpenAsync(gold: 100);
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.Connection.BeforeSubscribeAnswer = async (_, _) =>
        {
            snapshotTaken.TrySetResult();
            await deliver.Task;
        };

        alice.Connection.Push(Lost(reloaded));
        await snapshotTaken.Task;
        await alice.Bag.BuyAsync(_walletId, 30);
        await alice.Wallet.EarnAsync(5);
        await alice.Bag.PutAsync(7);
        await alice.SettledAsync();
        deliver.SetResult();
        await Task.Delay(300);

        await AssertCopiesAsync(alice);
        Assert.Equal(new[] { 30, 7 }, alice.Bag.State.Items);
        await alice.Bag.BuyAsync(_walletId, 10);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// A trigger of the wallet runs in the same call, and what it does belongs to the prediction too:
    /// the server leaves the caller out of the wallet's broadcast.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggerOfTheCalledEntity_IsPredictedAndSurvivesOffline(bool loseSession)
    {
        await using var alice = await OpenAsync(gold: 100);

        Assert.True(await alice.Bag.BuyCountedAsync(_walletId, 30));
        Assert.Equal(new[] { 100, -30, 1000 }, alice.Wallet.State.Log);
        Assert.Equal(new[] { 30, 1000 }, alice.Ledger.State.Entries);
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);

        alice.Connection.SimulateReconnectExhausted();
        await alice.Wallet.EarnAsync(5);
        Assert.True(await alice.Bag.BuyCountedAsync(_walletId, 10));
        // Spends everything: the trigger's condition no longer holds.
        Assert.True(await alice.Bag.BuyCountedAsync(_walletId, 65));
        if (loseSession) await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        await alice.SettledAsync();

        Assert.Equal(new[] { 100, -30, 1000, 5, -10, 1000, -65 }, (await StateAsync(WalletGrain)).Log);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The answer of a purchase that cannot be sent twice is lost with the session. What was called
    /// after it was decided on a wallet that may be wrong, so it is dropped, on every entity the
    /// purchase touched and only there.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task UnknownPurchaseLostWithTheSession_LaterCallsToItsEntitiesAreDropped()
    {
        await using var alice = await OpenAsync(gold: 100);
        alice.Connection.LoseAnswers = true;
        Assert.True(await alice.Bag.BuyPlainAsync(_walletId, 30));
        await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 1);
        alice.Connection.SimulateReconnectExhausted();
        alice.Connection.LoseAnswers = false;

        await alice.Wallet.EarnPlainAsync(5);
        await alice.Wallet.EarnAsync(7);
        await alice.LoseSessionAsync();
        await alice.ReconnectAsync();
        await alice.SettledAsync();

        // The idempotent call does not depend on the lost one being known.
        Assert.Equal(new[] { 100, -30, 7 }, (await StateAsync(WalletGrain)).Log);
        await AssertCopiesAsync(alice);
    }

    /// <summary>
    /// The transport reports a lost subscription on its own thread. Replacing the state and running
    /// the waiting calls again there would race with the game.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public Task ReloadStartedByTheNetwork_ChangesStatesOnTheGameThread() => GameThread.RunAsync(async () =>
    {
        await using var alice = await OpenAsync(gold: 100, immediateMode: false);
        var gameThread = Environment.CurrentManagedThreadId;
        LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.Bag.BuyAsync(_walletId, 30);
        var changedOn = new System.Collections.Concurrent.ConcurrentQueue<int>();
        alice.Bag.OnStateMutated += () => changedOn.Enqueue(Environment.CurrentManagedThreadId);
        alice.Bag.OnStateRefreshed += _ => changedOn.Enqueue(Environment.CurrentManagedThreadId);

        await Task.Run(() => alice.Connection.Push(Lost("bag")));
        await WaitForAsync(() => changedOn.Count >= 2);

        Assert.All(changedOn, thread => Assert.Equal(gameThread, thread));
        Assert.Equal(new[] { 30 }, alice.Bag.State.Items);
        LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallAsync));
        await alice.SettledAsync();
        await AssertCopiesAsync(alice);
    });

    // ── Helpers ──────────────────────────────────────────────────────────

    private sealed class Player : IAsyncDisposable
    {
        public required ControllableConnection Connection { get; init; }
        public required MetaClient Client { get; init; }
        public required List<string> Issues { get; init; }
        public required ISessionManager Session { get; init; }
        public required IOfflineStorage? Storage { get; init; }
        public required string BagId { get; init; }
        public required string WalletId { get; init; }
        public SplitBagServiceApiClient Bag { get; private set; } = null!;
        public SplitWalletServiceApiClient Wallet { get; private set; } = null!;
        public SplitLedgerServiceApiClient Ledger { get; private set; } = null!;

        private bool _killed;

        public ClientDispatcher Dispatcher => (ClientDispatcher)Client.Dispatcher;

        public Task SettledAsync() => WaitForAsync(() => Dispatcher.PendingRequestCount == 0);

        public Task LoseSessionAsync() => Session.GracefulDisconnectAsync(Dispatcher.SessionId);

        public async Task ReconnectAsync()
        {
            Connection.NetworkAvailable = true;
            Assert.True(await Client.TryReconnectNowAsync());
        }

        /// <summary>Opens the entities named by their first letters, in that order.</summary>
        public async Task OpenAsync(string entities)
        {
            foreach (var entity in entities)
            {
                if (entity == 'b') Bag = await Client.GetServiceAsync<SplitBagServiceApiClient>(BagId);
                if (entity == 'w') Wallet = await Client.GetServiceAsync<SplitWalletServiceApiClient>(WalletId);
                if (entity == 'l') Ledger = await Client.GetServiceAsync<SplitLedgerServiceApiClient>(WalletId);
            }
        }

        /// <summary>Nothing the client does from now on reaches the disk.</summary>
        public async Task KillAsync()
        {
            _killed = true;
            Storage!.Dispose();
            await Client.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_killed) return;
            await Client.DisposeAsync();
            Storage?.Dispose();
        }
    }

    private async Task<Player> OpenAsync(int gold = 0, bool immediateMode = true, string open = "bwl", IOfflineStorage? storage = null,
        bool online = true, string appVersion = "1.0.0", Action<OfflineQueueOptions>? configure = null,
        SessionRecoveryAction? recovery = SessionRecoveryAction.Reconnect, bool offlineQueue = true,
        IMetaSessionRecoveryHandler? recoveryHandler = null)
    {
        var connection = new ControllableConnection(new InProcessServer(_fixture.CreateHandlerFactory()))
        {
            NetworkAvailable = online,
        };
        var issues = new List<string>();
        var offline = new OfflineQueueOptions { NetworkWaitProbeIntervalMs = 0, Storage = storage, StorageFlushIntervalMs = 0 };
        configure?.Invoke(offline);
        var client = new MetaClient(connection, _fixture.Serializer, new MetaClientOptions
        {
            PlayerId = _playerId,
            ClientAppVersion = appVersion,
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            ImmediateMode = immediateMode,
            Diagnostics = new RecordingDesyncDiagnostics(issues),
            Offline = offlineQueue ? offline : null,
            SessionRecoveryHandler = recoveryHandler ?? (recovery is { } action ? new FixedRecovery(action) : null),
        });
        client.Resolver.RegisterAllServices();
        if (online) await client.ConnectAsync();
        else Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        var player = new Player
        {
            Connection = connection,
            Client = client,
            Issues = issues,
            Session = _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId),
            Storage = storage,
            BagId = _bagId,
            WalletId = _walletId,
        };
        await player.OpenAsync(open);
        if (gold > 0)
        {
            await player.Wallet.EarnAsync(gold);
            await player.SettledAsync();
        }
        return player;
    }

    /// <summary>At rest the client shows what the server has, and it noticed no divergence on the way.</summary>
    private async Task AssertCopiesAsync(Player player)
    {
        var bag = await StateAsync(BagGrain);
        Assert.Equal(bag.Items, player.Bag.State.Items);
        Assert.Equal(bag.Refused, player.Bag.State.Refused);
        Assert.Equal((await StateAsync(WalletGrain)).Log, player.Wallet.State.Log);
        Assert.Equal((await StateAsync(WalletGrain)).Gold, player.Wallet.State.Gold);
        Assert.Equal((await StateAsync(LedgerGrain)).Entries, player.Ledger.State.Entries);
        Assert.Empty(player.Issues);
    }

    /// <summary>The call changes the wallet and the ledger, then the bag's server goes down.</summary>
    private async Task StopBeforeTheBagWritesAsync(Player player, Func<Task> call)
    {
        var bag = BagGrain.GetGrainId();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CountingGrainStorage.FailWrites(bag);
        try
        {
            using (LostAnswerFilter.Before(LedgerGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallFromEntityAsync), _ => { asked.TrySetResult(); return Task.CompletedTask; }))
            using (LostAnswerFilter.Before(WalletGrain.GetGrainId(), nameof(IEntityGrainBase.HandleCallFromEntityAsync), _ => { asked.TrySetResult(); return Task.CompletedTask; }))
            {
                await call();
                await asked.Task;
            }
            await Task.Delay(300);
            player.Connection.SimulateReconnectExhausted();
            await player.Session.OnTransportDisconnectedAsync(((ClientDispatcher)player.Client.Dispatcher).SessionId);
            await BagGrain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
            await Task.Delay(200);
        }
        finally
        {
            CountingGrainStorage.StopFailingWrites(bag);
        }
    }

    private async Task CallAsOtherAsync(IEntityGrainBase grain, ushort methodId, int amount)
        => Assert.Null((await grain.HandleCallAsync(new RpcCall
        {
            MethodId = methodId,
            Payload = MemoryPack.MemoryPackSerializer.Serialize(amount),
            CallerId = "other",
            CallerClientVersion = "1.0.0",
            ServerTimeTicks = DateTime.UtcNow.Ticks,
        })).Error);

    private SessionNotice Lost(string entity) => new()
    {
        SubscriptionLost = entity switch
        {
            "bag" => new SubscriptionLostNotice { EntityId = _bagId, StateTypeId = TestStateTypeIds.Of<SplitBagState>() },
            "wallet" => new SubscriptionLostNotice { EntityId = _walletId, StateTypeId = TestStateTypeIds.Of<SplitWalletState>() },
            _ => new SubscriptionLostNotice { EntityId = _walletId, StateTypeId = TestStateTypeIds.Of<SplitLedgerState>() },
        },
    };

    private async Task<TState> StateAsync<TState>(IEntityGrain<TState> grain) where TState : class, ISharedState, new()
    {
        var bytes = await grain.GetEntityStateAsync();
        return bytes is { Length: > 0 } ? _fixture.Serializer.Unpack<TState>(bytes)! : new TState();
    }

    private static Task WaitForAsync(Func<bool> condition) => WaitForAsync(() => Task.FromResult(condition()));

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in 15s.");
            await Task.Delay(20);
        }
    }
}
