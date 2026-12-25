using SharedMeta.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class OfflineJournalTests
{
    private const string Player = "p1";

    private readonly object _state = new();
    private readonly RecordingStorage _storage = new();
    private readonly OfflineQueueOptions _options;
    private readonly OfflineJournal _journal;
    private long _lastCounter;
    private bool _allowed = true;

    public OfflineJournalTests()
    {
        _options = new OfflineQueueOptions { Storage = _storage, StorageFlushIntervalMs = 0 };
        _journal = new OfflineJournal(_state, () => _options, () => _allowed, () => Player,
            () => new OfflineWalHeader { PlayerId = Player, LastCallCounter = _lastCounter });
    }

    private void Append(long counter, string entity = "e1")
        => _journal.Append(() =>
        {
            _lastCounter = Math.Max(_lastCounter, counter);
            return new OfflineWalEntry { CallCounter = counter, EntityId = entity, StateTypeName = "S", ServerTimeTicks = 100 };
        });

    [Fact]
    public void FirstCall_HeaderIsSavedBeforeIt()
    {
        Append(1);
        Append(2);
        Assert.Equal(new[] { "header 1", "append 1", "append 2" }, _storage.Log);
    }

    [Fact]
    public void FailedAppend_IsRepairedByThePeriodicFlush()
    {
        Append(1);
        _storage.FailWrites = true;
        Append(2);
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
        _storage.FailWrites = false;
        Assert.Single(_storage.Entries);

        _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
        Assert.Equal(new long[] { 1, 2 }, _storage.Entries.Select(e => e.CallCounter));
    }

    [Fact]
    public void FailedHeader_IsSavedWithTheNextFlush()
    {
        _storage.FailWrites = true;
        Append(1);
        _storage.FailWrites = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
        Assert.Equal(1, _storage.Header!.LastCallCounter);
        Assert.Single(_storage.Entries);
    }

    // The file would lose the highest call number, and the next run would use it again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedHeader_NothingIsRemovedFromTheFile(bool deleteWhenEmpty)
    {
        _options.MaxWalFileBytes = 250;
        Append(1);
        Append(2);
        Append(3);
        _storage.FailHeader = true;
        _journal.Settle(3);
        _journal.Flush(flushToDisk: true, deleteWhenEmpty);
        Assert.Equal(3, _storage.Entries.Count);

        _storage.FailHeader = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty);
        Assert.Equal(3, _storage.Header!.LastCallCounter);
        Assert.Equal(new long[] { 1, 2 }, _storage.Entries.Select(e => e.CallCounter));
    }

    [Fact]
    public void FailedRewrite_IsRepeatedAndLosesNoCall()
    {
        Append(1);
        Append(2);
        _journal.Settle(1);
        _storage.FailRewrite = true;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        Append(3);
        Assert.Equal(new long[] { 1, 2, 3 }, _storage.Entries.Select(e => e.CallCounter));

        _storage.FailRewrite = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        Assert.Equal(new long[] { 2, 3 }, _storage.Entries.Select(e => e.CallCounter));
    }

    [Fact]
    public void UnwrittenCalls_SurviveForgetting()
    {
        Append(1);
        _storage.FailWrites = true;
        Append(2);
        lock (_state) _journal.ForgetLocked();
        Assert.Equal(new long[] { 1, 2 }, _journal.ReadUnsent(Player).Select(e => e.CallCounter));

        _storage.FailWrites = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        Assert.Equal(new long[] { 1, 2 }, _storage.Entries.Select(e => e.CallCounter));
    }

    [Fact]
    public void UnwrittenCall_ThatWasSettled_IsNotWritten()
    {
        Append(1);
        _storage.FailWrites = true;
        Append(2);
        Append(3);
        _journal.Settle(2);
        _storage.FailWrites = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
        Assert.Equal(new long[] { 1, 3 }, _storage.Entries.Select(e => e.CallCounter));
    }

    // The game thread makes calls and receives answers.
    [Theory(Timeout = 30_000)]
    [InlineData("sync")]
    [InlineData("checkpoint")]
    public async Task CallMadeWhileTheDiskIsBusy_DoesNotWait(string busyWith)
    {
        Append(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _storage.OnSaveCheckpoint = _storage.OnSync = () => { entered.Set(); release.Wait(); };
        var busy = Task.Run(() =>
        {
            if (busyWith == "sync") _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
            else _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" });
        });
        entered.Wait();
        try { await Task.Run(() => Append(2)).WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { release.Set(); }
        await busy;
        Assert.Equal(2, _storage.Entries.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task AnswerThatMakesTheFileTooLarge_DoesNotWaitForTheRewrite()
    {
        _options.MaxWalFileBytes = 1;
        Append(1);
        Append(2);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _storage.OnRewrite = () => { entered.Set(); release.Wait(); };
        try
        {
            await Task.Run(() => _journal.Settle(1)).WaitAsync(TimeSpan.FromSeconds(10));
            entered.Wait();
        }
        finally { release.Set(); }
        while (_storage.Entries.Count != 1) await Task.Delay(10);
        Assert.Equal(2, _storage.Entries.Single().CallCounter);
    }

    [Fact(Timeout = 30_000)]
    public async Task PeriodicFlush_StaysOffTheCallersThread()
    {
        _options.StorageFlushIntervalMs = 20;
        var synced = new TaskCompletionSource<SynchronizationContext?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.OnSync = () => synced.TrySetResult(SynchronizationContext.Current);
        var game = new GameThreadContext();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(game);
        try { Append(1); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        Assert.Null(await synced.Task);
        Assert.Equal(0, game.Posted);
        _journal.Close(keepFiles: true);
    }

    private sealed class GameThreadContext : SynchronizationContext
    {
        public int Posted;
        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref Posted);
            ThreadPool.QueueUserWorkItem(_ => { SetSynchronizationContext(this); d(state); });
        }
    }

    // What was forgotten is not what was sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Forgotten_FlushLeavesTheFilesAlone(bool deleteWhenEmpty)
    {
        _options.MaxWalFileBytes = 1;
        Append(1);
        Append(2);
        lock (_state) _journal.ForgetLocked();
        _journal.Flush(flushToDisk: true, deleteWhenEmpty);
        Assert.Equal(2, _storage.Entries.Count);
        Assert.NotNull(_storage.Header);
    }

    [Fact]
    public void ChangedCall_ReplacesTheEntryGivenToTheStorage()
    {
        Append(1);
        var written = _storage.Entries.Single();
        lock (_state) _journal.RestampLocked(1, serverTimeTicks: 200);
        _journal.UpdateCrossCalls(new[] { (1L, new List<OfflineWalCrossCall> { new() { EntityId = "e2", StateTypeName = "S", MethodId = 7 } }) });

        Assert.Equal(100, written.ServerTimeTicks);
        Assert.Null(written.CrossCalls);
        Assert.Equal(200, _storage.Entries.Last().ServerTimeTicks);
        Assert.Single(_storage.Entries.Last().CrossCalls!);
    }

    [Fact]
    public void Rewrite_SavesTheHeaderFirst()
    {
        Append(1);
        Append(2);
        Append(3);
        _journal.Settle(3);
        _storage.Log.Clear();
        _journal.Flush(flushToDisk: false, deleteWhenEmpty: true);
        Assert.Equal(new[] { "header 3", "rewrite 1,2" }, _storage.Log);
    }

    [Fact]
    public void AllSettled_FilesAreDeletedOnceAndStartedAnew()
    {
        Append(1);
        _journal.Settle(1);
        _journal.DeleteIfAllSettled();
        _journal.DeleteIfAllSettled();
        Append(2);
        Assert.Equal(new[] { "header 1", "append 1", "delete", "header 2", "append 2" }, _storage.Log);
    }

    [Fact]
    public void FailedDelete_IsRepeated()
    {
        Append(1);
        _journal.Settle(1);
        _storage.FailWrites = true;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        _storage.FailWrites = false;
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        Assert.Empty(_storage.Entries);
        Assert.Null(_storage.Header);
    }

    // The files would be taken for the server's permission to play offline.
    [Fact]
    public void ServerDoesNotAllowOfflinePlay_FilesAreDeletedAndNoneIsWritten()
    {
        Append(1);
        _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" });
        _allowed = false;

        // A call that was on its way to the storage when the server refused.
        Append(2);
        _journal.DeleteProgress(Player);
        Append(3);
        _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" });
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
        Assert.Empty(_storage.Entries);
        Assert.Null(_storage.Header);
        Assert.Null(_journal.Storage);

        _allowed = true;
        Append(4);
        Assert.Equal(4, _storage.Entries.Single().CallCounter);
    }

    /// <summary>The player has made no offline call, and the progress saved for them is still that of the lost session.</summary>
    [Fact]
    public void SessionTakenOver_CheckpointsAreDeleted_WithoutASavedCall()
    {
        _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" });
        Assert.Empty(_journal.DeleteAll());
        Assert.Contains("delete checkpoints", _storage.Log);
    }

    [Fact]
    public void Closed_WritesNothing()
    {
        Append(1);
        _journal.Close(keepFiles: true);
        _storage.Log.Clear();

        Append(2);
        _journal.Settle(1);
        _journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
        _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" });
        Assert.Empty(_journal.DeleteAll());
        Assert.Empty(_storage.Log);
        Assert.Equal(1, _storage.Entries.Single().CallCounter);
    }

    // A write that is under way when the client is disposed must be over when Close returns.
    [Fact(Timeout = 30_000)]
    public async Task Close_WaitsForACheckpointBeingWritten()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _storage.OnSaveCheckpoint = () => { entered.Set(); release.Wait(); };
        var save = Task.Run(() => _journal.SaveCheckpoint(new OfflineEntityCheckpoint { EntityId = "e1", StateTypeName = "S" }));
        entered.Wait();
        var close = Task.Run(() => _journal.Close(keepFiles: true));
        await Task.Delay(100);
        Assert.False(close.IsCompleted);
        release.Set();
        await close;
        await save;
    }

    [Fact]
    public void SettledCalls_AreSelectedByEntity()
    {
        Append(1);
        Append(2, "e2");
        Append(3);
        _journal.SettleUpTo("e1", "S", 2);
        lock (_state)
        {
            Assert.False(_journal.ContainsLocked(1));
            Assert.True(_journal.ContainsLocked(2));
            Assert.True(_journal.ContainsLocked(3));
            Assert.Equal(2, _journal.UnsettledCountLocked);
        }
    }

    private sealed class RecordingStorage : IOfflineStorage
    {
        public readonly List<string> Log = new();
        public List<OfflineWalEntry> Entries = new();
        public OfflineWalHeader? Header;
        public bool FailWrites, FailHeader, FailRewrite;
        public Action? OnSaveCheckpoint, OnSync, OnRewrite;

        private void Write(string what)
        {
            if (FailWrites) throw new IOException("disk full");
            Log.Add(what);
        }

        public bool IsAvailable => true;
        public string? TryGetLastPlayerId() => Player;
        public OfflineWalHeader? LoadHeader(string playerId) => Header;
        public void SaveHeader(string playerId, OfflineWalHeader header)
        {
            if (FailHeader) throw new IOException("disk full");
            Write($"header {header.LastCallCounter}");
            Header = header;
        }
        public void DeleteHeader(string playerId) => Header = null;
        public List<OfflineWalEntry> LoadWalEntries(string playerId) => Entries.ToList();
        public void AppendWalEntry(string playerId, OfflineWalEntry entry) { Write($"append {entry.CallCounter}"); Entries.Add(entry); }
        public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries)
        {
            OnRewrite?.Invoke();
            if (FailRewrite) throw new IOException("disk full");
            Write($"rewrite {string.Join(",", remainingEntries.Select(e => e.CallCounter))}");
            Entries = remainingEntries.ToList();
        }
        public void ClearWalAndHeader(string playerId) { Write("delete"); Entries.Clear(); Header = null; }
        public long GetWalByteLength(string playerId) => Entries.Count * 100;
        public void Flush(bool flushToDisk) { if (flushToDisk) OnSync?.Invoke(); }
        public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName) => null;
        public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId) => new();
        public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint) { OnSaveCheckpoint?.Invoke(); Write("checkpoint"); }
        public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName) { }
        public void DeleteAllCheckpoints(string playerId) => Log.Add("delete checkpoints");
        public void Dispose() { }
    }
}
