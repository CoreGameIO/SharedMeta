using System.Collections.Concurrent;
using SharedMeta.Client;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

public partial class CrossOptimisticClientTests
{
    public enum Trouble
    {
        /// <summary>Entities are reloaded and calls wait on the server.</summary>
        Reloads,
        /// <summary>Also answers get lost, and the player goes offline, with or without losing the session.</summary>
        Failures,
        /// <summary>Also the wallet changes on the server, while the player is offline or has no calls waiting.</summary>
        OutsideChanges,
        /// <summary><see cref="Failures"/>, and the process is killed and started again without a network.</summary>
        Restarts,
        /// <summary>All of it.</summary>
        RestartsAndOutsideChanges,
    }

    /// <summary>
    /// Random calls and troubles with random pauses, on one game thread, while the network uses its own.
    /// Whatever the order, at rest the copies equal the server's states and no divergence is reported.
    /// After a lost session half of the games keep their API clients, the others start over.
    /// The seed in a failure repeats the steps, not the timing.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(Trouble.Reloads)]
    [InlineData(Trouble.Failures)]
    [InlineData(Trouble.OutsideChanges)]
    [InlineData(Trouble.Restarts)]
    [InlineData(Trouble.RestartsAndOutsideChanges)]
    public async Task RandomSequence_CopiesEndEqualToTheServer(Trouble trouble)
    {
        const int workers = 6, runsPerWorker = 12;
        var failures = new ConcurrentQueue<string>();
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < runsPerWorker && failures.IsEmpty; i++)
            {
                var seed = Random.Shared.Next();
                var log = new ConcurrentQueue<string>();
                try
                {
                    using var player = new CrossOptimisticClientTests(_fixture);
                    await GameThread.RunAsync(() => player.PlayAsync(new Random(seed), trouble, log)).WaitAsync(TimeSpan.FromSeconds(40));
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"seed {seed}: {ex}\n{string.Join("\n", log)}");
                }
            }
        })));
        Assert.True(failures.IsEmpty, string.Join("\n\n", failures));
    }

    private async Task PlayAsync(Random random, Trouble trouble, ConcurrentQueue<string> log)
    {
        void Say(string step) => log.Enqueue($"{DateTime.UtcNow:ss.fff} {step}");

        var restarts = trouble is Trouble.Restarts or Trouble.RestartsAndOutsideChanges;
        var outsideChanges = trouble is Trouble.OutsideChanges or Trouble.RestartsAndOutsideChanges;
        var steps = Enumerable.Range(0, trouble == Trouble.Reloads ? 12 : 16)
            .Concat(outsideChanges ? [16, 17, 18] : Array.Empty<int>())
            .Concat(restarts ? [19, 20, 20] : Array.Empty<int>())
            .ToArray();

        var bag = BagGrain.GetGrainId();
        var wallet = WalletGrain.GetGrainId();
        const string call = nameof(IEntityGrainBase.HandleCallAsync);
        const string hop = nameof(IEntityGrainBase.HandleCallFromEntityAsync);
        // Used by the network's threads too.
        var pauses = new Random(random.Next());
        Task PauseAsync(int min, int max)
        {
            int ms;
            lock (pauses) ms = pauses.Next(min, max);
            return ms > 0 ? Task.Delay(ms) : Task.CompletedTask;
        }

        Player alice = null!;
        var startsOver = random.Next(2) == 0;
        // The game's API clients are gone, and it has not opened the entities again yet.
        var dropped = false;
        var offline = false;
        // Every change made since is in the journal.
        var saved = false;
        var stopFrames = new CancellationTokenSource();
        async Task StartAsync(bool online, string open)
        {
            alice = await OpenAsync(online ? 100 : 0, immediateMode: false, open, restarts ? new FileOfflineStorage(_storageDir) : null, online,
                recovery: startsOver ? null : SessionRecoveryAction.Reconnect);
            dropped = false;
            if (startsOver) alice.Client.ConnectionInvalidated += (_, _) => dropped = true;
            ((ClientDispatcher)alice.Client.Dispatcher).DiagnosticsLog = Say;
            alice.Client.OnConnectionStatusChanged += (status, detail) => Say($"{status}: {detail}");
            stopFrames = new CancellationTokenSource();
            _ = RunFramesAsync(alice.Client, stopFrames.Token);
            alice.Connection.BeforeSubscribeAnswer = (_, _) => PauseAsync(-10, 30);
            alice.Connection.BeforeRpcAnswer = _ => PauseAsync(-20, 15);
        }
        async Task RestartAsync()
        {
            if (outsideChanges && !offline) await FinishCallsAsync();
            var before = saved ? Describe(alice) : null;
            Say($"> kill{(saved ? " (saved)" : "")}");
            stopFrames.Cancel();
            await alice.KillAsync();

            var order = string.Concat("bwl".OrderBy(_ => random.Next()));
            var first = random.Next(1, 4);
            Say($"> start, open {order[..first]}");
            await StartAsync(online: false, order[..first]);
            offline = true;
            if (first < 3 && random.Next(3) == 0) await ReconnectAsync();
            await OpenRestAsync(order[first..]);
            if (offline && before != null) Assert.Equal(before, Describe(alice));
            else saved = false;
        }
        async Task ReconnectAsync()
        {
            Say("> reconnect");
            alice.Connection.NetworkAvailable = true;
            await alice.Client.TryReconnectNowAsync();
            await WaitForAsync(() => alice.Client.IsSessionConnected);
            offline = saved = false;
        }
        // The session may end, or the client start over, while an entity is being opened; a game opens
        // it again then.
        async Task OpenRestAsync(string entities)
        {
            foreach (var entity in entities)
                for (var tries = 0; ; tries++)
                    try
                    {
                        await alice.OpenAsync(entity.ToString());
                        break;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException && !offline && tries < 5)
                    {
                        Say($"> open {entity} again: {ex.Message}");
                        await WaitForAsync(() => alice.Client.IsSessionConnected);
                    }
        }
        async Task OpenDroppedAsync()
        {
            while (dropped && !offline)
            {
                await WaitForAsync(() => alice.Client.IsSessionConnected);
                Say("> open all again");
                dropped = false;
                await OpenRestAsync("bwl");
            }
        }
        async Task StepAsync(int step, int amount)
        {
            switch (step)
            {
                case 0: Say($"> Buy {amount}"); await alice.Bag.BuyAsync(_walletId, amount); break;
                case 1: Say($"> BuyIfRich {amount}"); await alice.Bag.BuyIfRichAsync(_walletId, amount); break;
                case 2: Say($"> BuyTwo {amount}"); await alice.Bag.BuyTwoAsync(_walletId, amount, 5); break;
                case 3: Say($"> BuyCounted {amount}"); await alice.Bag.BuyCountedAsync(_walletId, amount); break;
                case 4: Say($"> Earn {amount}"); await alice.Wallet.EarnAsync(amount); break;
                case 5: Say($"> Put {amount}"); await alice.Bag.PutAsync(amount); break;
                case 6: Say($"> Note {amount}"); await alice.Ledger.NoteAsync(amount); break;
                case 7 or 8 or 9:
                    var lost = step == 7 ? "bag" : step == 8 ? "wallet" : "ledger";
                    Say($"> lost {lost}");
                    _ = Task.Run(() => alice.Connection.Push(Lost(lost)));
                    break;
                case 10: Say("> hold the bag"); LostAnswerFilter.RefuseCalls(bag, call); break;
                case 11: Say("> release the bag"); LostAnswerFilter.StopRefusingCalls(bag, call); break;
                case 12: Say("> lose the wallet's answer"); LostAnswerFilter.LoseAnswers(wallet, hop); break;
                case 13: Say("> lose the bag's answer"); LostAnswerFilter.LoseAnswers(bag, call); break;
                case 14 when !offline:
                    if (outsideChanges) await FinishCallsAsync();
                    Say("> offline");
                    offline = true;
                    alice.Connection.SimulateReconnectExhausted();
                    break;
                case 15 when offline:
                    if (random.Next(2) == 0)
                    {
                        Say("> lose the session");
                        await alice.LoseSessionAsync();
                    }
                    await ReconnectAsync();
                    break;
                case 16 or 17 or 18:
                    var change = amount * (random.Next(2) == 0 ? 2 : -2);
                    if (!offline) await FinishCallsAsync();
                    await OpenDroppedAsync();
                    int Seen() => alice.Wallet.State.Log.Count(c => c == change);
                    var seen = Seen();
                    if (!offline && random.Next(2) == 0)
                    {
                        Say("> lost wallet");
                        _ = Task.Run(() => alice.Connection.Push(Lost("wallet")));
                        await PauseAsync(-5, 15);
                    }
                    Say($"> outside change {change}");
                    await CallAsOtherAsync(WalletGrain, Ids.ISplitWalletService_Earn_v0, change);
                    if (!offline)
                        await WaitForAsync(async () =>
                        {
                            await OpenDroppedAsync();
                            return Seen() > seen;
                        });
                    break;
                case 19 when offline:
                    Say("> save");
                    await alice.Client.SaveOfflineCheckpointsAsync();
                    saved = !dropped;
                    break;
                case 20: await RestartAsync(); break;
            }
        }
        // Two writers at once are not what CrossOptimistic is for: calls the server still runs would meet
        // the outside change in another order than the client did.
        async Task FinishCallsAsync()
        {
            LostAnswerFilter.StopRefusingCalls(bag, call);
            await alice.SettledAsync();
        }

        Say(startsOver ? "> starts over after a lost session" : "> keeps its clients after a lost session");
        await StartAsync(online: true, "bwl");
        for (int left = random.Next(6, 18); left > 0; left--)
        {
            await OpenDroppedAsync();
            try { await StepAsync(steps[random.Next(steps.Length)], amount: random.Next(1, 40)); }
            catch (ObjectDisposedException) when (dropped) { Say("> the call failed, its client is gone"); }
            if (random.Next(3) == 0) await Task.Delay(random.Next(1, 40));
        }

        Say("> end");
        LostAnswerFilter.StopRefusingCalls(bag, call);
        if (offline) await ReconnectAsync();
        await alice.SettledAsync();
        // A reload may still be running after the last answer.
        try
        {
            await WaitForAsync(async () =>
            {
                await OpenDroppedAsync();
                return alice.Issues.Count > 0 || await CopiesEqualAsync(alice);
            });
        }
        catch (TimeoutException) { /* the comparison says what differs */ }
        await AssertCopiesAsync(alice);
        stopFrames.Cancel();
        await alice.DisposeAsync();
    }

    private static string Describe(Player player)
        => $"bag {string.Join(" ", player.Bag.State.Items)}, refused {player.Bag.State.Refused}; " +
           $"wallet {string.Join(" ", player.Wallet.State.Log)}, gold {player.Wallet.State.Gold}; " +
           $"ledger {string.Join(" ", player.Ledger.State.Entries)}";

    private async Task<bool> CopiesEqualAsync(Player player)
    {
        try
        {
            await AssertCopiesAsync(player);
            return true;
        }
        catch (Xunit.Sdk.XunitException)
        {
            return false;
        }
    }

    private static async Task RunFramesAsync(MetaClient client, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            client.Dispatcher.ProcessPendingBroadcasts();
            await Task.Delay(5);
        }
    }

    /// <summary>One thread that runs everything posted to it, like the main thread of a game engine.</summary>
    private sealed class GameThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = new();

        // A frame can still be waiting when the game is over.
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { _posted.Add((d, state)); }
            catch (InvalidOperationException) { }
        }

        public override SynchronizationContext CreateCopy() => this;

        public static Task RunAsync(Func<Task> game)
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                var context = new GameThread();
                SetSynchronizationContext(context);
                var running = game();
                running.ContinueWith(_ => context._posted.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in context._posted.GetConsumingEnumerable()) callback(state);
                if (running.IsFaulted) finished.SetException(running.Exception!.InnerExceptions);
                else if (running.IsCanceled) finished.SetCanceled();
                else finished.SetResult();
            }) { IsBackground = true, Name = "game" }.Start();
            return finished.Task;
        }
    }
}
