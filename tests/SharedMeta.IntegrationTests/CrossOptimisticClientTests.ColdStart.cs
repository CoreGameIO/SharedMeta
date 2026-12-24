using Orleans;
using SharedMeta.Client;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The process ends with CrossOptimistic calls not confirmed. The next one has only the journal and one
/// checkpoint per entity, written at different moments.
/// </summary>
public partial class CrossOptimisticClientTests : IDisposable
{
    private readonly string _storageDir = Path.Combine(Path.GetTempPath(), $"sm_cross_{Guid.NewGuid():N}");
    private readonly string _playerId = $"alice-{Guid.NewGuid():N}";

    public void Dispose()
    {
        try { if (Directory.Exists(_storageDir)) Directory.Delete(_storageDir, recursive: true); }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Every combination of older and newer checkpoints, the entities opened in different orders: each
    /// copy shows every saved call once. So does the server after the next connect.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData("bwl")]
    [InlineData("lwb")]
    [InlineData("wbl")]
    public async Task ColdStart_CheckpointsOfDifferentMoments(string order)
    {
        for (int newer = 0; newer < 8; newer++)
        {
            using var game = new CrossOptimisticClientTests(_fixture);
            await game.StartWithCheckpointsAsync(newer, order);
        }
    }

    private async Task StartWithCheckpointsAsync(int newer, string order)
    {
        OfflineEntityCheckpoint[] first, second;
        await using (var alice = await StartAsync(gold: 100))
        {
            await alice.Client.SaveOfflineCheckpointsAsync();
            first = Checkpoints(alice);
            alice.Connection.SimulateReconnectExhausted();
            Assert.True(await alice.Bag.BuyAsync(_walletId, 30));
            await alice.Wallet.EarnAsync(5);
            await alice.Ledger.NoteAsync(1);
            Assert.True(await alice.Bag.BuyCountedAsync(_walletId, 10));

            await alice.Client.SaveOfflineCheckpointsAsync();
            second = Checkpoints(alice);
            Assert.Equal(2, await alice.Bag.BuyTwoAsync(_walletId, 11, 20));
            Assert.False(await alice.Bag.BuyIfRichAsync(_walletId, 1000));
            await alice.Bag.PutAsync(7);
            for (int i = 0; i < 3; i++) alice.Storage!.SaveCheckpoint(_playerId, (newer & 1 << i) != 0 ? second[i] : first[i]);
            await alice.KillAsync();
        }

        await using (var alice = await StartAsync(online: false, open: order))
        {
            AssertCopies(alice);
            Assert.True(await alice.Bag.BuyAsync(_walletId, 3));
            AssertCopies(alice, 3);
            await alice.KillAsync();
        }

        await using (var alice = await StartAsync(online: false, open: string.Concat(order.Reverse())))
        {
            AssertCopies(alice, 3);
            await alice.ReconnectAsync();
            AssertCopies(alice, 3);
            await alice.SettledAsync();
            AssertCopies(alice, 3);
            await AssertCopiesAsync(alice);
        }

        static void AssertCopies(Player player, params int[] later)
        {
            Assert.Equal(new[] { 30, 10, 11, 20, 7 }.Concat(later), player.Bag.State.Items);
            Assert.Equal(1, player.Bag.State.Refused);
            Assert.Equal(new[] { 100, -30, 5, -10, 1000, -11, -20 }.Concat(later.Select(p => -p)), player.Wallet.State.Log);
            Assert.Equal(new[] { 30, -1, 10, 1000, 11, 20 }.Concat(later), player.Ledger.State.Entries);
        }
    }

    /// <summary>
    /// The game opens only one of the entities, so nothing on the client shows that another one was
    /// changed elsewhere and the calls end differently. The copy must still end equal to the server's.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("b", false)]
    [InlineData("b", true)]
    [InlineData("w", false)]
    [InlineData("w", true)]
    [InlineData("l", false)]
    [InlineData("l", true)]
    public async Task ColdStart_OnlyOneEntityIsOpened(string open, bool changedElsewhere)
    {
        await using (var alice = await StartAsync(gold: 100))
        {
            await alice.Client.SaveOfflineCheckpointsAsync();
            alice.Connection.SimulateReconnectExhausted();
            await alice.Bag.BuyAsync(_walletId, 80);
            await alice.Bag.BuyNextAsync(_walletId);
            await alice.KillAsync();
        }

        await using var restarted = await StartAsync(online: false, open: open);
        if (open == "b") Assert.Equal(new[] { 80, 2 }, restarted.Bag.State.Items);
        if (open == "w") Assert.Equal(new[] { 100, -80, -2 }, restarted.Wallet.State.Log);
        if (open == "l") Assert.Equal(new[] { 80, 2 }, restarted.Ledger.State.Entries);

        if (changedElsewhere)
        {
            await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -50);
            await CallAsOtherAsync(BagGrain, Ids.ISplitBagService_Put_v0, 5);
        }
        await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        await WaitForAsync(async () => open switch
        {
            "b" => (await StateAsync(BagGrain)).Items.SequenceEqual(restarted.Bag.State.Items)
                   && (await StateAsync(BagGrain)).Refused == restarted.Bag.State.Refused,
            "w" => (await StateAsync(WalletGrain)).Log.SequenceEqual(restarted.Wallet.State.Log),
            _ => (await StateAsync(LedgerGrain)).Entries.SequenceEqual(restarted.Ledger.State.Entries),
        });

        await restarted.OpenAsync("bwl");
        await AssertCopiesAsync(restarted);
        Assert.Equal(changedElsewhere ? new[] { 5, 2 } : new[] { 80, 2 }, restarted.Bag.State.Items);
    }

    /// <summary>
    /// The price depends on the bag, which another device changed. The wallet accepts either price, so
    /// the answers do not show the difference: the call between the open entity and the bag has it.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("b")]
    [InlineData("w")]
    [InlineData("l")]
    [InlineData("bl")]
    [InlineData("wl")]
    public async Task ColdStart_ServerPassesOtherArgumentsThroughAClosedEntity(string open)
    {
        await using (var alice = await StartAsync(gold: 100))
        {
            await alice.Client.SaveOfflineCheckpointsAsync();
            alice.Connection.SimulateReconnectExhausted();
            Assert.True(await alice.Bag.BuyNextAsync(_walletId));
            await alice.KillAsync();
        }

        await using var restarted = await StartAsync(online: false, open: open);
        await CallAsOtherAsync(BagGrain, Ids.ISplitBagService_Put_v0, 5);
        await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        if (open.Contains('b')) await WaitForAsync(() => restarted.Bag.State.Items.SequenceEqual(new[] { 5, 2 }));
        if (open.Contains('w')) await WaitForAsync(() => restarted.Wallet.State.Log.SequenceEqual(new[] { 100, -2 }));
        if (open.Contains('l')) await WaitForAsync(() => restarted.Ledger.State.Entries.SequenceEqual(new[] { 2 }));

        await restarted.OpenAsync("bwl");
        await AssertCopiesAsync(restarted);
    }

    /// <summary>
    /// The wallet was not open when the player bought, so the client showed a refusal. After a restart
    /// the player sees the same, whatever is opened first, until the server answers.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bwl")]
    [InlineData("wlb")]
    [InlineData("b")]
    public async Task ColdStart_CallMadeWhileItsTargetWasClosed(string order)
    {
        await using (var alice = await StartAsync(gold: 100))
        {
            await alice.Client.SaveOfflineCheckpointsAsync();
            await alice.KillAsync();
        }
        await using (var alice = await StartAsync(online: false, open: "b"))
        {
            Assert.False(await alice.Bag.BuyAsync(_walletId, 30));
            await alice.KillAsync();
        }

        await using var restarted = await StartAsync(online: false, open: order);
        Assert.Empty(restarted.Bag.State.Items);
        Assert.Equal(1, restarted.Bag.State.Refused);
        if (order != "b")
        {
            Assert.Equal(new[] { 100 }, restarted.Wallet.State.Log);
            Assert.Empty(restarted.Ledger.State.Entries);
        }

        await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        await WaitForAsync(() => restarted.Bag.State.Items.SequenceEqual(new[] { 30 }) && restarted.Bag.State.Refused == 0);
        await restarted.OpenAsync("bwl");
        await AssertCopiesAsync(restarted);
    }

    /// <summary>The server ran the calls, the player never saw the answers. They are sent again.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledBeforeTheAnswer_CallsAreAppliedOnce(bool startOffline)
    {
        await using (var alice = await StartAsync(gold: 100))
        {
            alice.Connection.LoseAnswers = true;
            await alice.Bag.BuyAsync(_walletId, 30);
            await alice.Bag.BuyCountedAsync(_walletId, 20);
            await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 2);
            await alice.KillAsync();
        }

        await using var restarted = await StartAsync(online: !startOffline);
        if (startOffline) await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        await AssertCopiesAsync(restarted);
        Assert.Equal(new[] { 30, 20 }, restarted.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, -20, 1000 }, restarted.Wallet.State.Log);
    }

    /// <summary>
    /// The checkpoints are snapshots of a server that stopped in the middle of the purchase: the wallet's
    /// contains it, the bag's does not.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bwl")]
    [InlineData("lwb")]
    public async Task ColdStart_CheckpointsContainAPartOfACall(string order)
    {
        const string call = nameof(IEntityGrainBase.HandleCallAsync);
        await using (var alice = await StartAsync(gold: 100))
        {
            await StopBeforeTheBagWritesAsync(alice, () => alice.Bag.BuyAsync(_walletId, 30));
            LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), call);
            await alice.LoseSessionAsync();
            await alice.ReconnectAsync();
            await alice.KillAsync();
            LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), call);
        }

        await using var restarted = await StartAsync(online: false, open: order);
        AssertCopies();
        await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        AssertCopies();
        await AssertCopiesAsync(restarted);

        void AssertCopies()
        {
            Assert.Equal(new[] { 30 }, restarted.Bag.State.Items);
            Assert.Equal(new[] { 100, -30 }, restarted.Wallet.State.Log);
            Assert.Equal(new[] { 30 }, restarted.Ledger.State.Entries);
        }
    }

    /// <summary>
    /// After a reconnect the purchase turned out too expensive, and the client shows it as refused. The
    /// new checkpoints say the same, and so must the journal.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("bwl")]
    [InlineData("lwb")]
    public async Task ColdStart_CallThatChangedItsOutcomeBeforeTheKill(string order)
    {
        const string call = nameof(IEntityGrainBase.HandleCallAsync);
        await using (var alice = await StartAsync(gold: 100))
        {
            alice.Connection.SimulateReconnectExhausted();
            Assert.True(await alice.Bag.BuyAsync(_walletId, 80));
            await alice.Bag.PutAsync(7);
            await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, -50);
            LostAnswerFilter.RefuseCalls(BagGrain.GetGrainId(), call);
            await alice.LoseSessionAsync();
            await alice.ReconnectAsync();
            AssertCopies(alice);
            await alice.KillAsync();
            LostAnswerFilter.StopRefusingCalls(BagGrain.GetGrainId(), call);
        }

        await using var restarted = await StartAsync(online: false, open: order);
        AssertCopies(restarted);
        await restarted.ReconnectAsync();
        await restarted.SettledAsync();
        AssertCopies(restarted);
        await AssertCopiesAsync(restarted);

        static void AssertCopies(Player player)
        {
            Assert.Equal(new[] { 7 }, player.Bag.State.Items);
            Assert.Equal(1, player.Bag.State.Refused);
            Assert.Equal(new[] { 100, -50 }, player.Wallet.State.Log);
            Assert.Empty(player.Ledger.State.Entries);
        }
    }

    /// <summary>The new build sends the calls of the old one, also a purchase the server has already run.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AppUpgraded_CallsOfTheOldBuildReachEveryEntityOnce()
    {
        await using (var alice = await StartAsync(gold: 100))
        {
            alice.Connection.LoseAnswers = true;
            await alice.Bag.BuyAsync(_walletId, 30);
            await WaitForAsync(async () => (await StateAsync(BagGrain)).Items.Count == 1);
            alice.Connection.SimulateReconnectExhausted();
            await alice.Bag.BuyAsync(_walletId, 20);
            await alice.Wallet.EarnAsync(5);
            await alice.Bag.BuyCountedAsync(_walletId, 10);
            await alice.KillAsync();
        }

        await using var upgraded = await StartAsync(appVersion: "2.0.0");
        await AssertCopiesAsync(upgraded);
        Assert.Equal(new[] { 30, 20, 10 }, upgraded.Bag.State.Items);
        Assert.Equal(new[] { 100, -30, -20, 5, -10, 1000 }, upgraded.Wallet.State.Log);
        Assert.Equal(new[] { 30, 20, 10, 1000 }, upgraded.Ledger.State.Entries);
        Assert.Empty(upgraded.Storage!.LoadWalEntries(_playerId));
        // The bag's snapshot has the first purchase, so three calls are sent.
        Assert.Equal(new[] { true, false, true }, upgraded.Connection.Calls.Select(c => c.IsCrossOptimistic));
    }

    /// <summary>
    /// A shared entity forgets applied calls after a while. Sent later than that, the call would change
    /// it twice, so it is saved only when saved calls expire earlier.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallToASharedEntity_IsSavedOnlyWhenItExpiresInTime(bool expires)
    {
        var clanId = $"clan-{Guid.NewGuid():N}";
        await using var alice = await StartAsync(gold: 100, configure: o => o.MaxWalAge = expires ? TimeSpan.FromMinutes(60) : null);
        await alice.Client.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
        await alice.Client.SaveOfflineCheckpointsAsync();
        alice.Connection.SimulateReconnectExhausted();
        await alice.Bag.DonateAsync(clanId, 10);
        await alice.Client.SaveOfflineCheckpointsAsync();

        Assert.Equal(expires ? 1 : 0, alice.Storage!.LoadWalEntries(_playerId).Count);
        // The donation nobody would send after a restart must not be in the saved bag.
        Assert.Equal(expires ? new[] { 10 } : Array.Empty<int>(), SavedBag(alice).Items);
    }

    /// <summary>A purchase that is not journaled is in none of the saved copies.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CallThatIsNotIdempotent_KeepsTheCheckpointsOfAllItsEntities()
    {
        await using var alice = await StartAsync(gold: 100);
        await alice.Client.SaveOfflineCheckpointsAsync();
        var before = Checkpoints(alice);
        alice.Connection.SimulateReconnectExhausted();
        Assert.True(await alice.Bag.BuyPlainAsync(_walletId, 30));
        await alice.Client.SaveOfflineCheckpointsAsync();

        Assert.Equal(before.Select(c => c.StateBytes), Checkpoints(alice).Select(c => c.StateBytes));
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private Task<Player> StartAsync(int gold = 0, bool online = true, string open = "bwl", string appVersion = "1.0.0",
        Action<OfflineQueueOptions>? configure = null, bool immediateMode = true)
        => OpenAsync(gold, immediateMode, open, new FileOfflineStorage(_storageDir), online, appVersion, configure);

    private OfflineEntityCheckpoint[] Checkpoints(Player player) => new[]
    {
        player.Storage!.LoadCheckpoint(_playerId, _bagId, typeof(SplitBagState).FullName!)!,
        player.Storage!.LoadCheckpoint(_playerId, _walletId, typeof(SplitWalletState).FullName!)!,
        player.Storage!.LoadCheckpoint(_playerId, _walletId, typeof(SplitLedgerState).FullName!)!,
    };

    private SplitBagState SavedBag(Player player) => _fixture.Serializer.Unpack<SplitBagState>(Checkpoints(player)[0].StateBytes)!;
}
