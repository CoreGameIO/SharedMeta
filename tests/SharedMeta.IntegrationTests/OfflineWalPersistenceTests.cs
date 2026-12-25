using System.Collections.Concurrent;
using MemoryPack;
using Orleans;
using Orleans.Core.Internal;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Transport;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Unit tests for <see cref="FileOfflineStorage"/>: CRC32 framing, torn-tail recovery,
/// exclusive directory lock degradation, and ephemeral header/WAL cleanup.
/// </summary>
public class OfflineWalStorageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sm_wal_unit_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort cleanup */ }
    }

    [Fact]
    public void AppendAndLoad_RoundTripsFrames_AndTruncatesTornTail()
    {
        var playerId = "player-1";
        var instanceId = Guid.NewGuid();
        var sigBytes = new byte[] { 1, 2, 3, 4, 5 };

        using (var storage = new FileOfflineStorage(_tempDir))
        {
            Assert.True(storage.IsAvailable);
            storage.SaveHeader(playerId, new OfflineWalHeader
            {
                ClientInstanceId = instanceId,
                LastCallCounter = 1,
                PlayerId = playerId,
                ClientAppVersion = "1.0.0",
                ClientSignatureHash = 0xCAFEBABEUL,
                ClientSignatureBytes = sigBytes,
                LastServerTimeTicks = 123_456_789L,
                SavedUtcTicks = 987_654_321L,
            });

            for (int i = 1; i <= 5; i++)
            {
                storage.AppendWalEntry(playerId, new OfflineWalEntry
                {
                    CallCounter = i,
                    EntityId = "base-1",
                    StateTypeName = typeof(OfflineBaseState).FullName!,
                    StateTypeId = 3,
                    MethodId = (ushort)(10 + i),
                    Payload = new byte[] { (byte)i, (byte)(i * 2) },
                    ServerTimeTicks = 1000L + i,
                    TraceParent = i == 2 ? "00-trace-span-01" : null,
                    CreatedAtUtcTicks = DateTime.UtcNow.Ticks,
                });
            }
            storage.Flush(flushToDisk: true);
        }

        // Simulate a mid-write crash by appending torn garbage bytes to wal.bin.
        var walFiles = Directory.GetFiles(_tempDir, "wal.bin", SearchOption.AllDirectories);
        Assert.Single(walFiles);
        var validLength = new FileInfo(walFiles[0]).Length;
        using (var fs = new FileStream(walFiles[0], FileMode.Append, FileAccess.Write))
        {
            // Length prefix claiming 500 bytes, followed by only 7 garbage bytes.
            fs.Write(BitConverter.GetBytes(500u));
            fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03 });
        }
        Assert.True(new FileInfo(walFiles[0]).Length > validLength);

        using (var reopened = new FileOfflineStorage(_tempDir))
        {
            Assert.True(reopened.IsAvailable);
            Assert.Equal(playerId, reopened.TryGetLastPlayerId());

            var header = reopened.LoadHeader(playerId);
            Assert.NotNull(header);
            Assert.Equal(instanceId, header!.ClientInstanceId);
            Assert.Equal("1.0.0", header.ClientAppVersion);
            Assert.Equal(0xCAFEBABEUL, header.ClientSignatureHash);
            Assert.Equal(sigBytes, header.ClientSignatureBytes);

            var entries = reopened.LoadWalEntries(playerId);
            Assert.Equal(5, entries.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(i + 1, entries[i].CallCounter);
                Assert.Equal((ushort)(11 + i), entries[i].MethodId);
                Assert.Equal(new byte[] { (byte)(i + 1), (byte)((i + 1) * 2) }, entries[i].Payload);
            }
            Assert.Equal("00-trace-span-01", entries[1].TraceParent);
            reopened.AppendWalEntry(playerId, Entry(6));
        }
        // Behind the torn frame it could not be read.
        using var last = new FileOfflineStorage(_tempDir);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6 }, last.LoadWalEntries(playerId).Select(e => e.CallCounter));
    }

    // The disk fills up in the middle of a frame and is freed later.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppendFailsHalfway_ThrowsAndLeavesTheFileUsable(bool truncateFailsToo)
    {
        var disk = new FakeDisk();
        using (var storage = new FileOfflineStorage(_tempDir, disk.Open))
        {
            storage.AppendWalEntry("p", Entry(1));
            disk.Full = true;
            Assert.Throws<IOException>(() => storage.AppendWalEntry("p", Entry(2)));
            Assert.Equal(1, storage.LoadWalEntries("p").Single().CallCounter);
            disk.Full = false;
            if (truncateFailsToo)
            {
                disk.TruncateFails = true;
                Assert.Throws<IOException>(() => storage.AppendWalEntry("p", Entry(2)));
                disk.TruncateFails = false;
            }
            storage.AppendWalEntry("p", Entry(2));
        }
        Assert.Equal(new long[] { 1, 2 }, SavedCalls("p"));
    }

    [Fact]
    public void HeaderThatCannotBeSaved_ThrowsAndTheOldOneStays()
    {
        using var storage = new FileOfflineStorage(_tempDir);
        storage.SaveHeader("p", new OfflineWalHeader { PlayerId = "p", LastCallCounter = 1 });
        var obstacle = PutObstacle("header.bin");
        Assert.ThrowsAny<Exception>(() => storage.SaveHeader("p", new OfflineWalHeader { PlayerId = "p", LastCallCounter = 2 }));
        Directory.Delete(obstacle);
        Assert.Equal(1, storage.LoadHeader("p")!.LastCallCounter);
    }

    [Fact]
    public void Journal_CallsOfAFullDisk_AreWrittenLaterInOrder()
    {
        var disk = new FakeDisk();
        using (var storage = new FileOfflineStorage(_tempDir, disk.Open))
        {
            var (journal, append) = NewJournal(storage, () => "p");
            append(1);
            disk.Full = disk.TruncateFails = true;
            append(2);
            append(3);
            Assert.Equal(new long[] { 1 }, storage.LoadWalEntries("p").Select(e => e.CallCounter));
            Assert.Equal(new long[] { 1, 2, 3 }, journal.ReadUnsent("p").Select(e => e.CallCounter));
            disk.Full = disk.TruncateFails = false;
            append(4);
        }
        Assert.Equal(new long[] { 1, 2, 3, 4 }, SavedCalls("p"));
    }

    [Fact]
    public void Journal_CallsOfAFullDisk_StayWithTheirPlayer()
    {
        var disk = new FakeDisk();
        var player = "a";
        using (var storage = new FileOfflineStorage(_tempDir, disk.Open))
        {
            var state = new object();
            var (journal, append) = NewJournal(storage, () => player, state);
            append(1);
            disk.Full = true;
            append(2);
            lock (state) journal.ForgetLocked();
            player = "b";
            Assert.Empty(journal.ReadUnsent("b"));
            disk.Full = false;
            append(2);
            disk.Full = true;
            lock (state) journal.ForgetLocked();
            player = "a";
            append(3);
            lock (state) journal.ForgetLocked();
            player = "b";
            append(4);
            journal.Settle(4);
            journal.Flush(flushToDisk: true, deleteWhenEmpty: true);
            Assert.Empty(storage.LoadWalEntries("b"));
            disk.Full = false;
            journal.Close(keepFiles: true);
        }
        Assert.Equal(new long[] { 1, 2, 3 }, SavedCalls("a"));
        Assert.Empty(SavedCalls("b"));
    }

    // Without the header the next start does not know which build and client instance the calls belong to.
    [Theory]
    [InlineData("flush")]
    [InlineData("append")]
    [InlineData("close")]
    public void Journal_HeaderThatCouldNotBeSaved_IsWrittenLater(string by)
    {
        using (var storage = new FileOfflineStorage(_tempDir))
        {
            storage.AppendWalEntry("p", Entry(99));
            storage.RewriteWalEntries("p", Array.Empty<OfflineWalEntry>());
            var obstacle = PutObstacle("header.bin");
            var (journal, append) = NewJournal(storage, () => "p");
            append(1);
            Assert.Null(storage.LoadHeader("p"));

            Directory.Delete(obstacle);
            if (by == "flush") journal.Flush(flushToDisk: true, deleteWhenEmpty: false);
            if (by == "append") append(2);
            if (by == "close") journal.Close(keepFiles: true);
            Assert.NotNull(storage.LoadHeader("p"));
        }
        Assert.Equal(by == "append" ? new long[] { 1, 2 } : new long[] { 1 }, SavedCalls("p"));
    }

    // Read as "nothing saved", the calls would be overwritten by the next ones.
    [Fact]
    public void Journal_FileThatCannotBeRead_IsReportedAndCanBeDeleted()
    {
        using var storage = new FileOfflineStorage(_tempDir);
        storage.AppendWalEntry("p", Entry(1));
        storage.LoadWalEntries("p");
        var (journal, _) = NewJournal(storage, () => "p");
        // Only None keeps readers out on Linux too: any other value takes a shared lock there.
        using (new FileStream(WalFile(), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => journal.Load(default!));
            Assert.Empty(journal.ReadUnsent("p"));
        }
        journal.DeleteProgress("p");
        Assert.Empty(storage.LoadWalEntries("p"));
    }

    private static (OfflineJournal Journal, Action<long> Append) NewJournal(IOfflineStorage storage, Func<string> player, object? state = null)
    {
        var options = new OfflineQueueOptions { Storage = storage, StorageFlushIntervalMs = 0 };
        var journal = new OfflineJournal(state ?? new object(), () => options, () => true, player, () => new OfflineWalHeader { PlayerId = player() });
        return (journal, counter => journal.Append(() => Entry(counter)));
    }

    private string WalFile() => Directory.GetFiles(_tempDir, "wal.bin", SearchOption.AllDirectories).Single();

    private string PutObstacle(string file)
    {
        var obstacle = Path.Combine(Directory.GetDirectories(_tempDir).Single(), file + ".tmp");
        Directory.CreateDirectory(obstacle);
        return obstacle;
    }

    private long[] SavedCalls(string player)
    {
        using var reopened = new FileOfflineStorage(_tempDir);
        return reopened.LoadWalEntries(player).Select(e => e.CallCounter).ToArray();
    }

    [Fact]
    public void CrossCalls_SurviveInEntriesAndCheckpoints()
    {
        using (var storage = new FileOfflineStorage(_tempDir))
        {
            var entry = Entry(1);
            entry.IsCrossOptimistic = true;
            entry.CrossCalls = new List<OfflineWalCrossCall>
            {
                new() { Path = "0.0", EntityId = "e1", StateTypeName = "S1", MethodId = 7, ArgsBytes = [1, 2], ResultBytes = [3] },
                new() { Path = "0", EntityId = "e2", StateTypeName = "S2", MethodId = 8 },
            };
            storage.AppendWalEntry("p", entry);
            storage.AppendWalEntry("p", Entry(2));
            storage.SaveCheckpoint("p", new OfflineEntityCheckpoint
            {
                EntityId = "e2",
                StateTypeName = "S2",
                AppliedCrossCalls = new AppliedCrossCalls
                {
                    CallCounter = 5,
                    Calls = { new AppliedCrossCall { Path = "0", MethodId = 8, ArgsCrc = 77, ResultBytes = [9] } },
                },
            });
            storage.SaveCheckpoint("p", new OfflineEntityCheckpoint { EntityId = "e3", StateTypeName = "S2" });
        }

        using var reopened = new FileOfflineStorage(_tempDir);
        var entries = reopened.LoadWalEntries("p");
        Assert.True(entries[0].IsCrossOptimistic);
        Assert.Equal(
            new[] { ("0.0", "e1", "S1", 7, "0102", "03"), ("0", "e2", "S2", 8, "", "") },
            entries[0].CrossCalls!.Select(c => (c.Path, c.EntityId, c.StateTypeName, (int)c.MethodId,
                Convert.ToHexString(c.ArgsBytes), Convert.ToHexString(c.ResultBytes))));
        Assert.False(entries[1].IsCrossOptimistic);
        Assert.Null(entries[1].CrossCalls);

        var applied = reopened.LoadCheckpoint("p", "e2", "S2")!.AppliedCrossCalls!;
        Assert.Equal(5, applied.CallCounter);
        var call = Assert.Single(applied.Calls);
        Assert.Equal(("0", 8, 77u, 9), (call.Path, call.MethodId, call.ArgsCrc, call.ResultBytes[0]));
        Assert.Null(reopened.LoadCheckpoint("p", "e3", "S2")!.AppliedCrossCalls);
    }

    [Fact]
    public void EntrySavedAgain_ReplacesTheFirstOne()
    {
        using var storage = new FileOfflineStorage(_tempDir);
        for (int i = 1; i <= 3; i++) storage.AppendWalEntry("p", Entry(i));
        var again = Entry(2);
        again.EntityId = "again";
        storage.AppendWalEntry("p", again);

        var entries = storage.LoadWalEntries("p");
        Assert.Equal(new long[] { 1, 2, 3 }, entries.Select(e => e.CallCounter));
        Assert.Equal("again", entries[1].EntityId);
    }

    /// <summary>The game closes the storage while the network's threads still save calls or answers.</summary>
    [Fact(Timeout = 30_000)]
    public async Task StorageClosedWhileCallsAreBeingSaved_DoesNotThrow()
    {
        for (var round = 0; round < 30; round++)
        {
            var storage = new FileOfflineStorage(Path.Combine(_tempDir, $"r{round}"));
            var stop = false;
            var writers = Enumerable.Range(0, 6).Select(w => Task.Run(() =>
            {
                for (long i = 1; !Volatile.Read(ref stop); i++)
                {
                    storage.AppendWalEntry("p", Entry(w * 1_000_000 + i));
                    if (i % 8 == 0) storage.RewriteWalEntries("p", Array.Empty<OfflineWalEntry>());
                }
            })).ToArray();
            await Task.Delay(5);

            storage.Dispose();

            await Task.Delay(2);
            Volatile.Write(ref stop, true);
            await Task.WhenAll(writers);
        }
    }

    private static OfflineWalEntry Entry(long counter) => new()
    {
        CallCounter = counter,
        EntityId = "e",
        StateTypeName = "T",
        Payload = new byte[] { 1, 2, 3, 4 },
    };

    private sealed class FakeDisk
    {
        public bool Full;
        public bool TruncateFails;
        public Stream Open(string path)
            => new DiskStream(this, new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1));

        private sealed class DiskStream(FakeDisk disk, FileStream file) : Stream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                file.Write(buffer, offset, disk.Full ? count / 2 : count);
                if (disk.Full) throw new IOException("There is not enough space on the disk");
            }
            public override void SetLength(long value)
            {
                if (disk.TruncateFails) throw new IOException("I/O error");
                file.SetLength(value);
            }
            public override void Flush() => file.Flush();
            public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => false;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => file.Length;
            public override long Position { get => file.Position; set => file.Position = value; }
            protected override void Dispose(bool disposing) { if (disposing) file.Dispose(); base.Dispose(disposing); }
        }
    }

    [Fact]
    public void ExclusiveLock_SecondInstanceDegradesToInMemoryOnly()
    {
        using (var primary = new FileOfflineStorage(_tempDir))
        {
            Assert.True(primary.IsAvailable);

            using var secondary = new FileOfflineStorage(_tempDir);
            Assert.False(secondary.IsAvailable);
            Assert.Null(secondary.TryGetLastPlayerId());
            Assert.Empty(secondary.LoadWalEntries("p1"));
            // All write operations safely no-op when degraded.
            secondary.AppendWalEntry("p1", new OfflineWalEntry { CallCounter = 1, EntityId = "e1" });
            secondary.Flush(true);
        }

        // Once primary releases its lock, a new instance acquires it cleanly.
        using var afterRelease = new FileOfflineStorage(_tempDir);
        Assert.True(afterRelease.IsAvailable);
    }

    [Fact]
    public void ClearWalAndHeader_RemovesEphemeralHeader_AndPreservesCheckpoints()
    {
        var playerId = "player-2";
        using var storage = new FileOfflineStorage(_tempDir);
        storage.SaveHeader(playerId, new OfflineWalHeader
        {
            ClientInstanceId = Guid.NewGuid(),
            LastCallCounter = 3,
            PlayerId = playerId,
        });
        storage.AppendWalEntry(playerId, new OfflineWalEntry { CallCounter = 1, EntityId = "e1" });
        storage.SaveCheckpoint(playerId, new OfflineEntityCheckpoint
        {
            EntityId = "e1",
            StateTypeName = "TestState",
            StateBytes = new byte[] { 42 },
            AppliedCallCounter = 1,
        });

        storage.ClearWalAndHeader(playerId);

        Assert.Null(storage.LoadHeader(playerId));
        Assert.Empty(storage.LoadWalEntries(playerId));
        var cp = storage.LoadCheckpoint(playerId, "e1", "TestState");
        Assert.NotNull(cp);
        Assert.Equal(new byte[] { 42 }, cp!.StateBytes);
    }

    [Fact]
    public void TmpRecovery_RecoversHeaderWalAndCheckpoint_WhenMainFileMissing()
    {
        var playerId = "player-tmp";
        var instanceId = Guid.NewGuid();
        using (var storage = new FileOfflineStorage(_tempDir))
        {
            storage.SaveHeader(playerId, new OfflineWalHeader
            {
                ClientInstanceId = instanceId,
                LastCallCounter = 4,
                PlayerId = playerId,
                ClientAppVersion = "1.0.0",
            });
            storage.AppendWalEntry(playerId, new OfflineWalEntry { CallCounter = 4, EntityId = "e1" });
            storage.SaveCheckpoint(playerId, new OfflineEntityCheckpoint
            {
                EntityId = "e1",
                StateTypeName = "TestState",
                StateBytes = new byte[] { 7, 8, 9 },
                AppliedCallCounter = 4,
            });
            storage.Flush(true);
        }

        // Simulate crash between Delete and Move: only .tmp files remain on disk.
        foreach (var file in Directory.GetFiles(_tempDir, "*.bin", SearchOption.AllDirectories))
            File.Move(file, file + ".tmp");

        using (var recovered = new FileOfflineStorage(_tempDir))
        {
            var hdr = recovered.LoadHeader(playerId);
            Assert.NotNull(hdr);
            Assert.Equal(instanceId, hdr!.ClientInstanceId);

            var wal = recovered.LoadWalEntries(playerId);
            Assert.Single(wal);
            Assert.Equal(4, wal[0].CallCounter);

            var cp = recovered.LoadCheckpoint(playerId, "e1", "TestState");
            Assert.NotNull(cp);
            Assert.Equal(new byte[] { 7, 8, 9 }, cp!.StateBytes);
        }
    }

    [Fact]
    public void WalEntryV2_PreservesClientInstanceId_EvenIfHeaderLostOnPowerFailure()
    {
        var playerId = "player-powerloss";
        var instanceId = Guid.NewGuid();
        using (var storage = new FileOfflineStorage(_tempDir))
        {
            storage.AppendWalEntry(playerId, new OfflineWalEntry
            {
                CallCounter = 5,
                EntityId = "e1",
                StateTypeName = "TestState",
                ClientInstanceId = instanceId,
            });
            storage.Flush(true);
        }

        // No header.bin exists on disk — ClientInstanceId still round-trips from the WAL entry.
        using (var reopened = new FileOfflineStorage(_tempDir))
        {
            Assert.Null(reopened.LoadHeader(playerId));
            var entries = reopened.LoadWalEntries(playerId);
            Assert.Single(entries);
            Assert.Equal(instanceId, entries[0].ClientInstanceId);
        }
    }
}

/// <summary>
/// End-to-end M3 tests: multi-restart cold offline play, strict CallCounter ordering across
/// restarts, multi-service cold Repredict, non-expiring Private marks, permanent WAL settling,
/// unjournaled checkpoint safety, and version-upgrade WAL draining.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class OfflineWalPersistenceTests : IDisposable
{
    private readonly TestClusterFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"sm_wal_e2e_{Guid.NewGuid():N}");

    public OfflineWalPersistenceTests(TestClusterFixture fixture) => _fixture = fixture;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { /* best effort cleanup */ }
    }

    private string NewStorageDir() => Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));

    /// <summary>The device's clock was set back two hours since the last call: game time waits for it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ColdOfflineStart_AfterTheClockWasSetBack_FreezesGameTime_AndSavesTheRealOffset()
    {
        var dir = NewStorageDir();
        var playerId = $"rewind-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using (var storage = new FileOfflineStorage(dir))
        {
            await using var client = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage);
            await client.ConnectAsync();
            await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await client.SaveOfflineCheckpointsAsync();
        }
        using (var storage = new FileOfflineStorage(dir))
        {
            await using var client = CreateClient(new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false }, playerId, storage);
            await client.StartOfflineFirstAsync();
            await (await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId)).RecordProgressAsync(1);
        }

        using var rewound = new FileOfflineStorage(dir);
        var call = Assert.Single(rewound.LoadWalEntries(playerId));
        call.ServerTimeTicks += TimeSpan.FromHours(2).Ticks;
        rewound.RewriteWalEntries(playerId, new[] { call });
        await using var late = CreateClient(new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false }, playerId, rewound);
        await late.StartOfflineFirstAsync();
        await late.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        await Task.Delay(50);

        Assert.Equal(call.ServerTimeTicks, late.ServerTimeTicks);
        await late.SaveOfflineCheckpointsAsync();
        var saved = Assert.Single(rewound.LoadAllCheckpoints(playerId));
        Assert.InRange(saved.LastServerTimeTicks - saved.SavedUtcTicks, -TimeSpan.TicksPerMinute, TimeSpan.TicksPerMinute);
    }

    // ── Suite 2: Multi-restart cold offline play & multi-service Repredict ──

    [Fact(Timeout = 30_000)]
    public async Task ColdOfflineMultiRestart_20CallsStrictOrder_MultiServiceRepredict_ThenReconnectSyncs()
    {
        var dir = NewStorageDir();
        var playerId = $"tycoon-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // ── Session 0 (online): subscribe, make 1 online call, pause checkpoint, kill ──
        Guid instanceIdBeforeOffline;
        using (var storage0 = new FileOfflineStorage(dir))
        {
            var conn0 = new WalControllableConnection(server.CreateConnection());
            await using var client0 = CreateClient(conn0, playerId, storage0, clientAppVersion: "1.0.0");
            await client0.ConnectAsync();

            var api0 = await client0.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api0.RecordProgressAsync(100);
            // Wait for server confirmation, then save online pause checkpoint!
            await WaitUntilAsync(() => ((ClientDispatcher)client0.Dispatcher).PendingRequestCount == 0);
            await client0.SaveOfflineCheckpointsAsync();

            // WAL & ephemeral header must be absent when nothing is pending.
            Assert.Null(storage0.LoadHeader(playerId));
            Assert.Empty(storage0.LoadWalEntries(playerId));
            instanceIdBeforeOffline = ((ClientDispatcher)client0.Dispatcher).ClientInstanceId;
        }

        // ── Process 1 (cold offline #1): StartOfflineFirstAsync, calls 1..10 across 2 services, crash (no pause checkpoint!) ──
        Guid persistedInstanceId;
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            // Omit PlayerId explicitly to verify fallback from storage.TryGetLastPlayerId()!
            await using var client1 = CreateClient(conn1, playerId: null, storage1, clientAppVersion: "1.0.0");
            Assert.Equal(playerId, client1.PlayerId);

            var boot1 = await client1.StartOfflineFirstAsync();
            Assert.Equal(OfflineConnectResult.Offline, boot1);
            Assert.True(client1.IsWaitingForNetwork);

            // Hydrated from online pause checkpoint (has CompletedBuilds == 100, NOT 0!).
            var baseApi1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            var bonusApi1 = await client1.GetServiceAsync<OfflineBaseBonusServiceApiClient>(entityId);
            Assert.Equal(100, client1.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            // Alternate 10 calls across BOTH services on OfflineBaseState.
            for (int i = 1; i <= 5; i++)
            {
                await baseApi1.RecordProgressAsync(i);     // +1,+2,+3,+4,+5 = +15
                await bonusApi1.AddBonusAsync(i * 10);     // +10,+20,+30,+40,+50 = +150
            }
            Assert.Equal(100 + 15 + 150, client1.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            persistedInstanceId = ((ClientDispatcher)client1.Dispatcher).ClientInstanceId;
            Assert.NotEqual(instanceIdBeforeOffline, persistedInstanceId);
            // Simulate abrupt kill (only buffered WAL write, NO SaveOfflineCheckpointsAsync).
            storage1.Flush(flushToDisk: false);
        }

        // ── Process 2 (cold offline #2): hydrate checkpoint + replay BOTH services' WAL on first GetServiceAsync, add calls 11..20, save local checkpoint ──
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client2 = CreateClient(conn2, playerId, storage2, clientAppVersion: "1.0.0");

            var boot2 = await client2.StartOfflineFirstAsync();
            Assert.Equal(OfflineConnectResult.Offline, boot2);
            // Restored the exact ephemeral ClientInstanceId from WAL header.
            Assert.Equal(persistedInstanceId, ((ClientDispatcher)client2.Dispatcher).ClientInstanceId);

            // Request ONLY OfflineBaseServiceApiClient (do NOT touch OfflineBaseBonusServiceApiClient yet).
            // Multi-service cold Repredict must materialize and replay BOTH services before returning!
            var baseApi2 = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            var state2 = client2.GetState<OfflineBaseState>(entityId);
            Assert.Equal(265, state2.CompletedBuilds); // 100 + 15 + 150

            // Issue calls 11..20 (these MUST run AFTER calls 1..10 on reconnect — no EnqueueSeq inversion!).
            for (int i = 11; i <= 20; i++)
                await baseApi2.RecordProgressAsync(i);

            Assert.Equal(265 + Enumerable.Range(11, 10).Sum(), client2.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            // Save local offline checkpoint (updates AppliedCallCounter while keeping all 20 WAL entries!).
            await client2.SaveOfflineCheckpointsAsync();
            Assert.Equal(20, storage2.LoadWalEntries(playerId).Count);
        }

        // ── Process 3 (cold offline #3 → reconnect): hydrate local checkpoint (no double-replay!), add call #21, then go online ──
        using (var storage3 = new FileOfflineStorage(dir))
        {
            var conn3 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client3 = CreateClient(conn3, playerId, storage3, clientAppVersion: "1.0.0");

            Assert.Equal(OfflineConnectResult.Offline, await client3.StartOfflineFirstAsync());
            var baseApi3 = await client3.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            var expectedBefore21 = 265 + Enumerable.Range(11, 10).Sum();
            Assert.Equal(expectedBefore21, client3.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            // One more call (#21) on top of local checkpoint.
            await baseApi3.RecordProgressAsync(21);
            var expectedTotal = expectedBefore21 + 21;
            Assert.Equal(expectedTotal, client3.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            // Network returns!
            conn3.NetworkAvailable = true;
            Assert.True(await client3.TryReconnectNowAsync());
            await WaitUntilAsync(() => ((ClientDispatcher)client3.Dispatcher).PendingRequestCount == 0);

            // Client and server states match 100%, in exact strict CallCounter order!
            var serverState = await ReadBaseStateAsync(entityId);
            var clientState = client3.GetState<OfflineBaseState>(entityId);
            Assert.Equal(expectedTotal, serverState.CompletedBuilds);
            Assert.Equal(expectedTotal, clientState.CompletedBuilds);

            var expectedLog = new List<string> { "prog:100" };
            for (int i = 1; i <= 5; i++)
            {
                expectedLog.Add($"prog:{i}");
                expectedLog.Add($"bonus:{i * 10}");
            }
            for (int i = 11; i <= 21; i++)
                expectedLog.Add($"prog:{i}");

            Assert.Equal(expectedLog, serverState.EventLog);
            Assert.Equal(expectedLog, clientState.EventLog);

            // Once all WAL entries settled, WAL and ephemeral header (ClientInstanceId) are gone from disk.
            Assert.Null(storage3.LoadHeader(playerId));
            Assert.Empty(storage3.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectOrStartOfflineAsync_ReturnsNoOfflineCacheWhenEmpty_AndOfflineWhenCached()
    {
        var dir = NewStorageDir();
        var playerId = $"boot-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Empty cache + offline -> NoOfflineCache.
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client = CreateClient(conn, playerId, storage);
            Assert.Equal(OfflineConnectResult.NoOfflineCache,
                await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(200)));
        }

        // Seed cache online.
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = true };
            await using var client = CreateClient(conn, playerId, storage);
            Assert.Equal(OfflineConnectResult.Online, await client.ConnectOrStartOfflineAsync());
            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api.RecordProgressAsync(7);
            await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
            await client.SaveOfflineCheckpointsAsync();
        }

        // Cached + offline -> falls back to Offline.
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client = CreateClient(conn, playerId, storage);
            Assert.Equal(OfflineConnectResult.Offline,
                await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(200)));
            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(7, client.GetState<OfflineBaseState>(entityId).CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task OnlineBoot_WithLeftoverWalOnDisk_DrainsCleanlyOnConnectAsync()
    {
        var dir = NewStorageDir();
        var playerId = $"online-drain-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Online subscribe + go offline + record 3 WAL calls + kill.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(10);
            await api1.RecordProgressAsync(20);
            await api1.RecordProgressAsync(30);
            Assert.Equal(3, storage1.LoadWalEntries(playerId).Count);
        }

        // Fresh launch calling ConnectAsync() directly (online boot).
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection());
            await using var client2 = CreateClient(conn2, playerId, storage2);
            await client2.ConnectAsync();

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(60, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:10", "prog:20", "prog:30" }, serverState.EventLog);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    // ── Suite 3: Long retention on EntityScope.Private (no duplicate apply) ──

    [Fact(Timeout = 30_000)]
    public async Task PrivateEntity_AppliedCallWithLostReply_ProcessKilled_NeverDoubleAppliedOnReconnect()
    {
        var dir = NewStorageDir();
        var playerId = $"longret-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Verify server default is non-expiring for Private entities.
        Assert.Null(new EntityGrainOptions().PrivateIdempotencyMarkRetention);

        // Process 1: subscribe online, then drop replies (call executes on server, reply is lost), kill client.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

            // Server will execute RecordProgress(42) and record CallCounter=1 in AppliedCallMarks,
            // but the response is dropped before reaching client1 -> WAL still holds CallCounter=1.
            conn1.SwallowRpcRepliesAfterServerExecution = true;
            await api1.RecordProgressAsync(42);
            await WaitForBaseStateAsync(entityId, state => state.CompletedBuilds == 42);

            // WAL still has entry #1 because client1 never got the reply.
            Assert.Single(storage1.LoadWalEntries(playerId));
        }

        // Process 2: cold offline boot + reconnect -> server reports AppliedCallCounter=1 -> zero duplicate execution!
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection());
            await using var client2 = CreateClient(conn2, playerId, storage2);
            await client2.ConnectAsync();

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(42, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:42" }, serverState.EventLog);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    // ── Suite 4: Permanent WAL settling & unjournaled checkpoint safety ──

    [Fact(Timeout = 30_000)]
    public async Task PermanentMethodError_SettlesAndDropsWalEntry_AndNotifiesListener()
    {
        var dir = NewStorageDir();
        var playerId = $"errsettle-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage, listener: listener);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);

        // Call 1 will throw permanently on the server; Call 2 succeeds.
        await api.ServerRejectIfNegativeAsync(-99);
        await api.RecordProgressAsync(5);
        Assert.Equal(2, storage.LoadWalEntries(playerId).Count);

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
        await client.FlushOfflineStorageAsync();

        // Permanent error entry was dropped and listener notified; Call 2 succeeded.
        Assert.Single(listener.Dropped);
        Assert.Equal(entityId, listener.Dropped[0].EntityId);
        Assert.Contains("-99", listener.Dropped[0].Reason);

        var serverState = await ReadBaseStateAsync(entityId);
        Assert.Equal(5, serverState.CompletedBuilds);
        Assert.Null(storage.LoadHeader(playerId));
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task PermanentSubscribeRefusal_DropsWalEntriesForRefusedEntity_AndNotifiesListener()
    {
        var dir = NewStorageDir();
        var playerId = $"subrefuse-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        // Seed checkpoint + 2 WAL entries while offline.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(1);
            await api1.RecordProgressAsync(2);
            Assert.Equal(2, storage1.LoadWalEntries(playerId).Count);
        }

        // Next boot: server permanently refuses SubscribeAsync for entityId.
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection())
            {
                RefuseSubscribeEntityId = entityId,
            };
            await using var client2 = CreateClient(conn2, playerId, storage2, listener: listener);
            await client2.ConnectAsync();

            Assert.Equal(2, listener.Dropped.Count);
            Assert.All(listener.Dropped, d => Assert.Equal(entityId, d.EntityId));
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task UnjournaledOfflineMutation_SkipsLocalCheckpointForThatEntity()
    {
        var dir = NewStorageDir();
        var playerId = $"unjournaled-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        // Confirm baseline = 1 and save clean checkpoint.
        await api.RecordProgressAsync(1);
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
        await client.SaveOfflineCheckpointsAsync();

        // Go offline and execute a NON-idempotent Optimistic call (not written to WAL).
        conn.SimulateReconnectExhausted();
        await api.NonIdempotentStepAsync(50);
        Assert.Equal(51, client.GetState<OfflineBaseState>(entityId).CompletedBuilds);

        // SaveOfflineCheckpointsAsync must skip this entity so unjournaled 51 is NOT baked into disk.
        await client.SaveOfflineCheckpointsAsync();

        var cp = storage.LoadCheckpoint(playerId, entityId, typeof(OfflineBaseState).FullName!);
        Assert.NotNull(cp);
        var unpacked = _fixture.Serializer.Unpack<OfflineBaseState>(cp!.StateBytes);
        Assert.Equal(1, unpacked.CompletedBuilds);
    }

    // ── Suite 5: App version / signature upgrade WAL drain ──

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_DrainWithOldSignature_RequiresOnlineOffline_AndDrainsCleanlyOnConnect()
    {
        var dir = NewStorageDir();
        var playerId = $"upgrade-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Build a valid V1 signature (subset of KnownMethods with its own computed hash)
        // so the server has never seen V1 and phase-2 RegisterClientSignature runs during drain!
        var baseSig = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
        var sigV1 = new MetaClientSignature
        {
            ClientVersion = "1.0.0",
            KnownStateTypes = new List<string>(baseSig.KnownStateTypes),
            KnownMethods = baseSig.KnownMethods
                .Where(m => m.ServiceName == nameof(IOfflineBaseService))
                .ToList(),
        };
        sigV1.SignatureHash = sigV1.ComputeHash();
        Assert.NotEqual(baseSig.SignatureHash, sigV1.SignatureHash);

        // 1. V1 goes online, then offline, appends 3 WAL entries, kills.
        using (var storageV1 = new FileOfflineStorage(dir))
        {
            var connV1 = new WalControllableConnection(server.CreateConnection());
            await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0", signature: sigV1);
            await clientV1.ConnectAsync();
            var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

            connV1.SimulateReconnectExhausted();
            await apiV1.RecordProgressAsync(3);
            await apiV1.RecordProgressAsync(4);
            await apiV1.RecordProgressAsync(5);
            Assert.Equal(3, storageV1.LoadWalEntries(playerId).Count);
        }

        // 2. V2 launches offline under DrainWithOldSignature -> RequiresOnlineDrainForUpgrade, WAL kept intact.
        using (var storageV2Offline = new FileOfflineStorage(dir))
        {
            var connV2Off = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var clientV2Off = CreateClient(connV2Off, playerId, storageV2Offline,
                clientAppVersion: "2.0.0",
                signature: baseSig,
                mismatchPolicy: WalVersionMismatchPolicy.DrainWithOldSignature);

            Assert.Equal(OfflineConnectResult.RequiresOnlineDrainForUpgrade,
                await clientV2Off.StartOfflineFirstAsync());
            Assert.Equal(3, storageV2Offline.LoadWalEntries(playerId).Count);
        }

        // 3. V2 launches online -> OfflineWalDrainer drains V1 WAL under (1.0.0, sigV1), wipes old WAL, connects V2!
        using (var storageV2Online = new FileOfflineStorage(dir))
        {
            var connV2 = new WalControllableConnection(server.CreateConnection());
            await using var clientV2 = CreateClient(connV2, playerId, storageV2Online,
                clientAppVersion: "2.0.0",
                signature: baseSig,
                mismatchPolicy: WalVersionMismatchPolicy.DrainWithOldSignature);

            await clientV2.ConnectAsync();
            Assert.True(clientV2.IsSessionConnected);
            // SessionConnect ran twice: once for V1 drain, once for V2 normal session.
            Assert.Equal(2, connV2.SessionConnectVersions.Count);
            Assert.Equal("1.0.0", connV2.SessionConnectVersions[0]);
            Assert.Equal("2.0.0", connV2.SessionConnectVersions[1]);
            // Old V1 WAL and header were wiped by the drainer immediately upon completion.
            Assert.Null(storageV2Online.LoadHeader(playerId));
            Assert.Empty(storageV2Online.LoadWalEntries(playerId));

            var apiV2 = await clientV2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await apiV2.RecordProgressAsync(8);
            await WaitUntilAsync(() => ((ClientDispatcher)clientV2.Dispatcher).PendingRequestCount == 0);
            await clientV2.FlushOfflineStorageAsync();

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(20, serverState.CompletedBuilds); // 3 + 4 + 5 + 8
            Assert.Equal(new[] { "prog:3", "prog:4", "prog:5", "prog:8" }, serverState.EventLog);
            Assert.Null(storageV2Online.LoadHeader(playerId));
            Assert.Empty(storageV2Online.LoadWalEntries(playerId));
        }
    }

    // A server before 0.56 sends no reason for a version refusal, only the version limits.
    [Theory(Timeout = 30_000)]
    [InlineData(SessionConnectFailureReason.ClientRejected, null)]
    [InlineData(SessionConnectFailureReason.None, "2.0.0")]
    public async Task AppUpgrade_ServerRejectsOldBuild_FallsBackToDiscardAndNotifiesListener(
        SessionConnectFailureReason reason, string? minVersion)
    {
        var dir = NewStorageDir();
        var playerId = $"upgrade-rej-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        // V1 writes 2 WAL entries offline.
        using (var storageV1 = new FileOfflineStorage(dir))
        {
            var connV1 = new WalControllableConnection(server.CreateConnection());
            await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0");
            await clientV1.ConnectAsync();
            var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await apiV1.RecordProgressAsync(1);
            await WaitUntilAsync(() => ((ClientDispatcher)clientV1.Dispatcher).PendingRequestCount == 0);
            connV1.SimulateReconnectExhausted();
            await apiV1.RecordProgressAsync(11);
            await apiV1.RecordProgressAsync(22);
        }

        // V2 connects online, server rejects old build "1.0.0" -> falls back to Discard + notifies listener.
        using (var storageV2 = new FileOfflineStorage(dir))
        {
            var connV2 = new WalControllableConnection(server.CreateConnection())
            {
                RejectClientVersion = "1.0.0",
                ClientVersionRejection = reason,
                RejectionMinVersion = minVersion,
            };
            await using var clientV2 = CreateClient(connV2, playerId, storageV2,
                clientAppVersion: "2.0.0",
                mismatchPolicy: WalVersionMismatchPolicy.DrainWithOldSignature,
                listener: listener);

            await clientV2.ConnectAsync();
            Assert.True(clientV2.IsSessionConnected);
            Assert.Single(listener.Discarded);
            Assert.Equal(2, listener.Discarded[0].Count);
            Assert.Null(storageV2.LoadHeader(playerId));
            Assert.Empty(storageV2.LoadWalEntries(playerId));

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(1, serverState.CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_ServerErrorDuringDrain_KeepsWalForTheNextConnect()
    {
        var dir = NewStorageDir();
        var playerId = $"upgrade-err-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        using (var storageV1 = new FileOfflineStorage(dir))
        {
            var connV1 = new WalControllableConnection(server.CreateConnection());
            await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0");
            await clientV1.ConnectAsync();
            var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            connV1.SimulateReconnectExhausted();
            await apiV1.RecordProgressAsync(11);
            await apiV1.RecordProgressAsync(22);
        }

        using var storageV2 = new FileOfflineStorage(dir);
        var connV2 = new WalControllableConnection(server.CreateConnection())
        {
            RejectClientVersion = "1.0.0",
            ClientVersionRejection = SessionConnectFailureReason.None,
        };
        await using var clientV2 = CreateClient(connV2, playerId, storageV2, clientAppVersion: "2.0.0", listener: listener);
        ((ClientDispatcher)clientV2.Dispatcher).OfflineOptions!.DrainAttempts = 1;

        var ex = await Assert.ThrowsAsync<OfflineWalDrainException>(() => clientV2.ConnectAsync());
        Assert.True(ex.ServerResponded);
        Assert.Equal(2, ex.UnconfirmedCalls);
        Assert.Empty(listener.Discarded);
        Assert.Equal(2, storageV2.LoadWalEntries(playerId).Count);

        connV2.RejectClientVersion = null;
        await clientV2.ConnectAsync();
        Assert.Equal(33, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Empty(storageV2.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_TemporaryServerError_IsRetriedWithinOneConnect()
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection()) { TransientFailSubscribeEntityId = entityId };
        conn.OnTransientSubscribeFailure = () => conn.TransientFailSubscribeEntityId = null;
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: "2.0.0");

        await client.ConnectAsync();

        Assert.True(client.IsSessionConnected);
        Assert.Equal(new[] { "1.0.0", "1.0.0", "2.0.0" }, conn.SessionConnectVersions);
        Assert.Equal(33, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_DrainInterrupted_SettledCallsAreNotReportedAgain()
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", -7, 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection()) { RetryableFromRequestId = 3 };
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: "2.0.0", listener: listener);
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.DrainAttempts = 1;

        var ex = await Assert.ThrowsAsync<OfflineWalDrainException>(() => client.ConnectAsync());
        Assert.Equal(1, ex.UnconfirmedCalls);
        Assert.Single(listener.Dropped);
        Assert.Single(storage.LoadWalEntries(playerId));

        conn.RetryableFromRequestId = 0;
        await client.ConnectAsync();
        Assert.Single(listener.Dropped);
        Assert.Equal(33, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    // Past MaxWalAge the server may no longer remember that it applied the call.
    [Theory(Timeout = 30_000)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AppUpgrade_CallsOlderThanMaxWalAge_AreNotSent(int expired)
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var entries = storage.LoadWalEntries(playerId);
        for (int i = 0; i < expired; i++) entries[i].CreatedAtUtcTicks = DateTime.UtcNow.AddHours(-3).Ticks;
        storage.RewriteWalEntries(playerId, entries);
        var listener = new RecordingWalListener();
        await using var client = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage,
            clientAppVersion: "2.0.0", listener: listener, maxWalAge: TimeSpan.FromHours(1));

        await client.ConnectAsync();

        Assert.Equal(new[] { expired }, listener.Expired);
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        Assert.Equal(expired == 1 ? new[] { "prog:22" } : Array.Empty<string>(), api.State.EventLog);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    // The unsent calls alone exceed the limit, so a rewrite after each confirmed call frees nothing.
    [Fact(Timeout = 30_000)]
    public async Task OversizedWal_IsNotRewrittenForEveryConfirmedCall()
    {
        var dir = NewStorageDir();
        var playerId = $"compact-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var file = new FileOfflineStorage(dir);
        using var storage = new GatedCheckpointStorage(file);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage);
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.MaxWalFileBytes = 1;
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        for (int i = 0; i < 200; i++) await api.RecordProgressAsync(1);

        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0, 15000);

        Assert.InRange(storage.RewriteCount, 0, 5);
        Assert.Equal(200, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        await client.SaveOfflineCheckpointsAsync();
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_ConnectionLostDuringDrain_IsNotRetried_AndReportedAsNetwork()
    {
        var (dir, playerId, _, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection()) { SwallowRpcRepliesAfterServerExecution = true };
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: "2.0.0");

        var ex = await Assert.ThrowsAsync<OfflineWalDrainException>(() => client.ConnectAsync());

        Assert.False(ex.ServerResponded);
        Assert.Equal(new[] { "1.0.0" }, conn.SessionConnectVersions);
        Assert.Equal(2, storage.LoadWalEntries(playerId).Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task DiscardOfflineProgress_PreviousBuildWal_NextConnectStartsWithoutIt()
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection()) { TransientFailSubscribeEntityId = entityId };
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: "2.0.0", listener: listener);
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.DrainAttempts = 1;
        await Assert.ThrowsAsync<OfflineWalDrainException>(() => client.ConnectAsync());

        Assert.Equal(2, await client.DiscardOfflineProgressAsync());

        Assert.Equal(2, listener.Dropped.Count);
        Assert.Empty(storage.LoadWalEntries(playerId));
        Assert.Empty(storage.LoadAllCheckpoints(playerId));
        conn.TransientFailSubscribeEntityId = null;
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        Assert.Equal(0, api.State.CompletedBuilds);
        await api.RecordProgressAsync(5);
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
        Assert.Equal(5, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
    }

    // The stuck WAL of the current build: the client waits with the calls loaded in memory.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardOfflineProgress_CurrentBuildWal_DropsQueueAndProbing(bool coldOfflineStart)
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection())
        {
            TransientFailSubscribeEntityId = entityId,
            NetworkAvailable = !coldOfflineStart,
        };
        await using var client = CreateClient(conn, playerId, storage, listener: listener);
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.NetworkWaitProbeIntervalMs = 30;
        OfflineBaseServiceApiClient? oldApi = null;
        if (coldOfflineStart)
        {
            Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
            oldApi = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(33, oldApi.State.CompletedBuilds);
            conn.NetworkAvailable = true;
        }
        else
        {
            await client.ConnectAsync();
        }
        Assert.True(client.IsWaitingForNetwork);
        client.Dispatcher.ProcessPendingBroadcasts();
        Assert.True(listener.States[^1].IsWaitingForNetwork);

        Assert.Equal(2, await client.DiscardOfflineProgressAsync());

        Assert.False(client.IsWaitingForNetwork);
        Assert.Equal(0, ((ClientDispatcher)client.Dispatcher).PendingRequestCount);
        client.Dispatcher.ProcessPendingBroadcasts();
        Assert.Equal(default, listener.States[^1]);
        var connects = conn.SessionConnectVersions.Count;
        await Task.Delay(150);
        Assert.Equal(connects, conn.SessionConnectVersions.Count);

        conn.TransientFailSubscribeEntityId = null;
        await client.ConnectAsync();
        Assert.True(client.IsSessionConnected);
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        Assert.NotSame(oldApi, api);
        Assert.Equal(0, api.State.CompletedBuilds);
        await api.RecordProgressAsync(5);
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
        Assert.Equal(5, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        await client.SaveOfflineCheckpointsAsync();
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task DiscardOfflineProgress_EverythingConfirmed_ReportsNothingDropped()
    {
        var playerId = $"nodrop-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var storage = new FileOfflineStorage(NewStorageDir());
        var listener = new RecordingWalListener();
        await using var client = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage, listener: listener);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        await api.RecordProgressAsync(7);
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);

        Assert.Equal(0, await client.DiscardOfflineProgressAsync());
        Assert.Empty(listener.Dropped);

        await client.ConnectAsync();
        api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        Assert.Equal(7, api.State.CompletedBuilds);
    }

    // ── The server does not allow offline play any more ──

    // The saved calls are of this build or of the previous one.
    [Theory(Timeout = 30_000)]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    public async Task OfflinePlayTurnedOff_SavedProgressIsRefused_AndTheGameStartsFromTheServerState(string appVersion)
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        using (_fixture.UseOfflineReplayWindow(TimeSpan.Zero))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage, clientAppVersion: appVersion, listener: listener);
            await client.ConnectAsync();
            Assert.Equal(new[] { 2 }, listener.Refused);
            Assert.Empty(listener.Dropped);
            Assert.Empty(listener.Discarded);
            AssertNothingSaved(storage, playerId);

            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(0, api.State.CompletedBuilds);
            await api.RecordProgressAsync(5);
            await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
            await client.SaveOfflineCheckpointsAsync();
            AssertNothingSaved(storage, playerId);
        }

        await using var offline = CreateClient(new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false }, playerId, storage);
        Assert.Equal(OfflineConnectResult.NoOfflineCache, await offline.StartOfflineFirstAsync());
        Assert.Equal(new[] { "prog:5" }, (await ReadBaseStateAsync(entityId)).EventLog);
    }

    // Without unsent calls nothing is lost, but the device must not start offline from the copies.
    [Fact(Timeout = 30_000)]
    public async Task OfflinePlayTurnedOff_SavedCopiesAloneAreDeletedSilently()
    {
        var (dir, playerId, _, server) = await SaveOfflineCallsAsync("1.0.0");
        using var storage = new FileOfflineStorage(dir);
        Assert.Single(storage.LoadAllCheckpoints(playerId));
        var listener = new RecordingWalListener();
        using var off = _fixture.UseOfflineReplayWindow(TimeSpan.Zero);
        await using var client = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage, listener: listener);
        await client.ConnectAsync();
        Assert.Empty(listener.Refused);
        AssertNothingSaved(storage, playerId);
    }

    // The game is running: it was offline while the server was turned over.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflinePlayTurnedOff_WhileTheClientIsOffline_UnsentCallsAreRefusedOnReconnect(bool coldStart)
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0");
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = !coldStart };
        await using var client = CreateClient(conn, playerId, storage, listener: listener);
        if (coldStart) Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());
        else await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        if (!coldStart)
        {
            conn.SimulateReconnectExhausted();
            await LoseSessionAsync(client);
        }
        await api.RecordProgressAsync(1);
        await api.RecordProgressAsync(2);
        Assert.Equal(3, api.State.CompletedBuilds);

        using (_fixture.UseOfflineReplayWindow(TimeSpan.Zero))
        {
            conn.NetworkAvailable = true;
            Assert.True(await client.TryReconnectNowAsync());
            Assert.Equal(new[] { 2 }, listener.Refused);
            Assert.Equal(0, ((ClientDispatcher)client.Dispatcher).PendingRequestCount);
            AssertNothingSaved(storage, playerId);

            // A lost session starts the game over.
            api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(0, api.State.CompletedBuilds);
            await api.RecordProgressAsync(5);
            await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);

            // From now on a lost session ends its unsent calls, as without the offline options.
            conn.SimulateReconnectExhausted();
            await LoseSessionAsync(client);
            await api.RecordProgressAsync(7);
            AssertNothingSaved(storage, playerId);
            conn.NetworkAvailable = true;
            Assert.True(await client.TryReconnectNowAsync());
            Assert.Equal(new[] { 2 }, listener.Refused);
            api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(5, api.State.CompletedBuilds);
            conn.SimulateReconnectExhausted();
            await LoseSessionAsync(client);
        }

        // Turned on again, it works from the next session.
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);
        await api.RecordProgressAsync(9);
        Assert.Single(storage.LoadWalEntries(playerId));
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await WaitForBaseStateAsync(entityId, state => state.EventLog.SequenceEqual(new[] { "prog:5", "prog:9" }));
    }

    // Asked for by the game itself, resending works without offline play, as before.
    [Fact(Timeout = 30_000)]
    public async Task OfflinePlayOff_ResendIdempotentSetByTheGame_StillKeepsUnsentCalls()
    {
        using var off = _fixture.UseOfflineReplayWindow(TimeSpan.Zero);
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var storage = new FileOfflineStorage(NewStorageDir());
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, $"resend-{Guid.NewGuid():N}", storage, listener: listener);
        ((ClientDispatcher)client.Dispatcher).PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent;
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        conn.SimulateReconnectExhausted();
        await LoseSessionAsync(client);
        await api.RecordProgressAsync(3);
        conn.NetworkAvailable = true;
        Assert.True(await client.TryReconnectNowAsync());
        await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
        Assert.Equal(3, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Empty(listener.Refused);
    }

    private static void AssertNothingSaved(IOfflineStorage storage, string playerId)
    {
        Assert.Null(storage.LoadHeader(playerId));
        Assert.Empty(storage.LoadWalEntries(playerId));
        Assert.Empty(storage.LoadAllCheckpoints(playerId));
    }

    // Plays offline and exits, leaving the calls and a checkpoint of the entity (0 builds) on disk.
    // A negative amount is a call that fails on the server.
    private async Task<(string Dir, string PlayerId, string EntityId, InProcessServer Server)> SaveOfflineCallsAsync(
        string appVersion, params int[] amounts)
    {
        var dir = NewStorageDir();
        var playerId = $"saved-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: appVersion);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        await client.SaveOfflineCheckpointsAsync();
        conn.SimulateReconnectExhausted();
        foreach (var amount in amounts)
        {
            if (amount < 0) await api.ServerRejectIfNegativeAsync(amount);
            else await api.RecordProgressAsync(amount);
        }
        return (dir, playerId, entityId, server);
    }

    [Fact(Timeout = 30_000)]
    public async Task AppliedCallsInWal_PlayedOnAnotherDeviceMeanwhile_AreNotRunAgain()
    {
        var dir = NewStorageDir();
        var playerId = $"twodev-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        var storageA = new FileOfflineStorage(dir);
        await using (var a = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storageA))
        {
            await a.ConnectAsync();
            var api = await a.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            for (int i = 0; i < 3; i++) await api.RecordProgressAsync(10);
            await WaitUntilAsync(() => ((ClientDispatcher)a.Dispatcher).PendingRequestCount == 0);
            storageA.Dispose();
        }

        using (var storageB = new FileOfflineStorage(NewStorageDir()))
        {
            await using var b = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storageB);
            await b.ConnectAsync();
            var api = await b.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api.RecordProgressAsync(1);
            await WaitUntilAsync(() => ((ClientDispatcher)b.Dispatcher).PendingRequestCount == 0);
        }

        using var storageA2 = new FileOfflineStorage(dir);
        Assert.Equal(3, storageA2.LoadWalEntries(playerId).Count);
        await using var a2 = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storageA2);
        await a2.ConnectAsync();
        await WaitUntilAsync(() => ((ClientDispatcher)a2.Dispatcher).PendingRequestCount == 0);
        Assert.Equal(31, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_PolicyDiscard_ClearsWalImmediatelyAndNotifiesListener()
    {
        var dir = NewStorageDir();
        var playerId = $"upgrade-disc-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        using (var storageV1 = new FileOfflineStorage(dir))
        {
            var connV1 = new WalControllableConnection(server.CreateConnection());
            await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0");
            await clientV1.ConnectAsync();
            var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await apiV1.RecordProgressAsync(1);
            await WaitUntilAsync(() => ((ClientDispatcher)clientV1.Dispatcher).PendingRequestCount == 0);
            connV1.SimulateReconnectExhausted();
            await apiV1.RecordProgressAsync(9);
        }

        using (var storageV2 = new FileOfflineStorage(dir))
        {
            var connV2 = new WalControllableConnection(server.CreateConnection());
            await using var clientV2 = CreateClient(connV2, playerId, storageV2,
                clientAppVersion: "2.0.0",
                mismatchPolicy: WalVersionMismatchPolicy.Discard,
                listener: listener);

            await clientV2.ConnectAsync();
            Assert.Single(listener.Discarded);
            Assert.Equal(1, listener.Discarded[0].Count);
            Assert.Null(storageV2.LoadHeader(playerId));
            Assert.Empty(storageV2.LoadWalEntries(playerId));
            Assert.Equal(1, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        }
    }

    // ── Review regression tests (Findings #1, #2, #6, #7, #8) ──

    [Fact(Timeout = 30_000)]
    public async Task TransientSubscribeFailure_KeepsWalIntact_AndRetriesSuccessfully()
    {
        var dir = NewStorageDir();
        var playerId = $"transsub-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(15);
            await api1.RecordProgressAsync(25);
        }

        // Attempt 1 (cold offline -> reconnect): transient subscribe error (IsPermanentFailure=false).
        // WAL MUST NOT be dropped; next retry must apply all entries cleanly!
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection())
            {
                NetworkAvailable = false,
                TransientFailSubscribeEntityId = entityId,
            };
            await using var client2 = CreateClient(conn2, playerId, storage2, listener: listener);
            Assert.Equal(OfflineConnectResult.Offline, await client2.StartOfflineFirstAsync());
            _ = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

            // Reconnect hits transient subscribe failure -> stays in WaitingForNetwork, WAL intact!
            conn2.NetworkAvailable = true;
            Assert.False(await client2.TryReconnectNowAsync());
            Assert.True(client2.IsWaitingForNetwork);
            Assert.Empty(listener.Dropped);
            Assert.Equal(2, storage2.LoadWalEntries(playerId).Count);

            // Silo recovers -> retry succeeds and drains both WAL entries!
            conn2.TransientFailSubscribeEntityId = null;
            Assert.True(await client2.TryReconnectNowAsync());
            await WaitUntilAsync(() => ((ClientDispatcher)client2.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(40, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:15", "prog:25" }, serverState.EventLog);
            Assert.Empty(listener.Dropped);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task NonPrivateEntity_ExcludedFromWalAndCheckpointsByDefault_AndRequiresMaxWalAgeWhenOptedIn()
    {
        var dirDefault = NewStorageDir();
        var dirNoMaxAge = NewStorageDir();
        var dirValidOptIn = NewStorageDir();
        var playerId = $"scope-{Guid.NewGuid():N}";
        var clanId = $"clan-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var sharedTypeName = typeof(OfflineSharedClanState).FullName!;

        // 1. Default (CheckpointStateTypes == null): Shared entity gets ZERO checkpoints and ZERO WAL entries.
        using (var storage = new FileOfflineStorage(dirDefault))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage);
            await client.ConnectAsync();
            var clan = await client.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
            conn.SimulateReconnectExhausted();
            await clan.ContributeAsync(10);
            await client.SaveOfflineCheckpointsAsync();

            Assert.Null(storage.LoadCheckpoint(playerId, clanId, sharedTypeName));
            Assert.Empty(storage.LoadWalEntries(playerId));
        }

        // 2. Explicit CheckpointStateTypes without MaxWalAge: WAL persistence refused (0 WAL entries).
        using (var storage = new FileOfflineStorage(dirNoMaxAge))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage,
                checkpointStateTypes: new HashSet<string> { sharedTypeName },
                maxWalAge: null);
            await client.ConnectAsync();
            var clan = await client.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
            conn.SimulateReconnectExhausted();
            await clan.ContributeAsync(5);
            await client.FlushOfflineStorageAsync();

            Assert.Empty(storage.LoadWalEntries(playerId));
        }

        // 3. Explicit CheckpointStateTypes WITH MaxWalAge < 2h: BOTH checkpoint and WAL entry persisted!
        using (var storage = new FileOfflineStorage(dirValidOptIn))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage,
                checkpointStateTypes: new HashSet<string> { sharedTypeName },
                maxWalAge: TimeSpan.FromMinutes(60));
            await client.ConnectAsync();
            var clan = await client.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
            conn.SimulateReconnectExhausted();
            await clan.ContributeAsync(7);
            await client.SaveOfflineCheckpointsAsync();

            Assert.NotNull(storage.LoadCheckpoint(playerId, clanId, sharedTypeName));
            Assert.Single(storage.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ColdOfflineSubscribe_RejectsStaleCheckpointFromOlderBuild()
    {
        var dir = NewStorageDir();
        var playerId = $"stalecp-{Guid.NewGuid():N}";
        var entityA = $"baseA-{Guid.NewGuid():N}";
        var entityB = $"baseB-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Seed entityB checkpoint under V1 ("1.0.0") and entityA checkpoint under V2 ("2.0.0").
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage, clientAppVersion: "1.0.0");
            await client1.ConnectAsync();
            _ = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityB);
        }
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection());
            await using var client2 = CreateClient(conn2, playerId, storage, clientAppVersion: "2.0.0");
            await client2.ConnectAsync();
            _ = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityA);
        }

        // Cold offline boot as V2: entityA opens cleanly, entityB (stale V1 checkpoint) MUST throw!
        using (var storage = new FileOfflineStorage(dir))
        {
            var connOff = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var clientOff = CreateClient(connOff, playerId, storage, clientAppVersion: "2.0.0");
            Assert.Equal(OfflineConnectResult.Offline, await clientOff.StartOfflineFirstAsync());

            _ = await clientOff.GetServiceAsync<OfflineBaseServiceApiClient>(entityA);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => clientOff.GetServiceAsync<OfflineBaseServiceApiClient>(entityB));
            Assert.Contains("different client build", ex.Message);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectOrStartOfflineAsync_CancelsSlowConnectCleanlyWithoutRacingOfflineStart()
    {
        var dir = NewStorageDir();
        var playerId = $"slowconn-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Seed offline checkpoint.
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage);
            await client.ConnectAsync();
            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api.RecordProgressAsync(9);
            await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
            await client.SaveOfflineCheckpointsAsync();
        }

        // Slow ConnectAsync (400 ms) times out at 80 ms -> falls back to Offline cleanly,
        // and the cancelled ConnectAsync MUST NOT clobber cold offline state when its delay ends!
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection())
            {
                ConnectDelayMs = 400,
                FailAfterFirstConnect = true,
            };
            await using var client = CreateClient(conn, playerId, storage);
            var result = await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(80));
            Assert.Equal(OfflineConnectResult.Offline, result);
            Assert.True(client.IsWaitingForNetwork);
            Assert.False(client.IsSessionConnected);

            // Wait past the 400 ms original connect delay: cancelled connect must not have opened a session!
            await Task.Delay(500);
            Assert.False(client.IsSessionConnected);
            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(9, client.GetState<OfflineBaseState>(entityId).CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionSuperseded_NotifiesOnWalEntryDropped_AndClearsWal()
    {
        var dir = NewStorageDir();
        var playerId = $"supersede-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage, listener: listener);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

        conn.SimulateReconnectExhausted();
        await api.RecordProgressAsync(33);
        await client.SaveOfflineCheckpointsAsync();
        Assert.NotEmpty(storage.LoadAllCheckpoints(playerId));
        // Comes last: the call is reported as lost before the checkpoints are deleted.
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnSessionSuperseded += _ => ended.TrySetResult();
        conn.ForceRpcSuperseded = true;
        conn.NetworkAvailable = true;
        _ = client.TryReconnectNowAsync();
        await ended.Task;
        // It holds the call that was just reported as lost.
        Assert.Empty(storage.LoadAllCheckpoints(playerId));

        Assert.Single(listener.Dropped);
        Assert.Equal(entityId, listener.Dropped[0].EntityId);
        Assert.Contains("superseded", listener.Dropped[0].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionTerminatedByStall_PreservesWalOnDisk_AndNextConnectDrainsIt()
    {
        var dir = NewStorageDir();
        var playerId = $"stall-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        // Process 1: online subscribe -> offline 2 WAL calls -> server terminates session with Stall (NOT superseded).
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1, listener: listener);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);

            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(12);
            await api1.RecordProgressAsync(18);

            // Simulate server terminating the session for Stall (non-superseded).
            conn1.SimulateSessionTerminated("Session terminated due to RPC ordering stall");
            Assert.Empty(listener.Dropped);
            // WAL remains on disk even after client1 is disposed!
        }

        // Process 2: fresh ConnectAsync drains the preserved WAL onto the server cleanly.
        using (var storage2 = new FileOfflineStorage(dir))
        {
            Assert.Equal(2, storage2.LoadWalEntries(playerId).Count);
            var conn2 = new WalControllableConnection(server.CreateConnection());
            await using var client2 = CreateClient(conn2, playerId, storage2, listener: listener);
            await client2.ConnectAsync();

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(30, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:12", "prog:18" }, serverState.EventLog);
            Assert.Empty(listener.Dropped);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ConnectOrStartOfflineAsync_SlowSessionConnect_DoesNotClobberColdOfflineMode()
    {
        var dir = NewStorageDir();
        var playerId = $"slowsess-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // Seed offline checkpoint.
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection());
            await using var client = CreateClient(conn, playerId, storage);
            await client.ConnectAsync();
            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api.RecordProgressAsync(14);
            await WaitUntilAsync(() => ((ClientDispatcher)client.Dispatcher).PendingRequestCount == 0);
            await client.SaveOfflineCheckpointsAsync();
        }

        // Transport ConnectAsync succeeds fast, but SessionConnectAsync stalls 400 ms while
        // ConnectOrStartOfflineAsync times out at 80 ms -> falls back cleanly to Offline, and
        // the late SessionConnect reply MUST NOT overwrite _isColdOfflineMode or IsSessionConnected!
        using (var storage = new FileOfflineStorage(dir))
        {
            var conn = new WalControllableConnection(server.CreateConnection())
            {
                SessionConnectDelayMs = 400,
                FailAfterFirstConnect = true,
            };
            await using var client = CreateClient(conn, playerId, storage);
            var result = await client.ConnectOrStartOfflineAsync(TimeSpan.FromMilliseconds(80));
            Assert.Equal(OfflineConnectResult.Offline, result);
            Assert.True(client.IsWaitingForNetwork);
            Assert.False(client.IsSessionConnected);

            // Wait well past the 400 ms delayed SessionConnectAsync completion.
            await Task.Delay(550);
            Assert.False(client.IsSessionConnected);
            Assert.True(client.IsWaitingForNetwork);

            var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(14, client.GetState<OfflineBaseState>(entityId).CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task OnlineBootWalDrain_TransientSubscribeFailure_EntersWaitingForNetworkAndRetriesCleanly()
    {
        var dir = NewStorageDir();
        var playerId = $"onlinedrain-trans-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        // Seed checkpoint + 2 WAL calls offline.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(6);
            await api1.RecordProgressAsync(9);
        }

        // Online boot via ConnectOrStartOfflineAsync hits transient subscribe failure during WAL drain:
        // transitions cleanly into WaitingForNetwork (no orphan session, no self-supersede, WAL intact),
        // serves local state offline, then drains cleanly on TryReconnectNowAsync!
        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection())
            {
                TransientFailSubscribeEntityId = entityId,
            };
            await using var client2 = CreateClient(conn2, playerId, storage2, listener: listener);
            var boot = await client2.ConnectOrStartOfflineAsync();
            Assert.Equal(OfflineConnectResult.Offline, boot);
            Assert.True(client2.IsWaitingForNetwork);
            Assert.False(client2.IsSessionConnected);
            Assert.Empty(listener.Dropped);
            Assert.Equal(2, storage2.LoadWalEntries(playerId).Count);

            // Local checkpoint + WAL still playable while waiting for silo recovery.
            _ = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(15, client2.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            // Silo recovers -> retry drains both WAL calls without self-supersede!
            conn2.TransientFailSubscribeEntityId = null;
            Assert.True(await client2.TryReconnectNowAsync());
            await WaitUntilAsync(() => ((ClientDispatcher)client2.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(15, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:6", "prog:9" }, serverState.EventLog);
            Assert.Empty(listener.Dropped);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ServerSubscribeFailureClassification_AccessDeniedIsPermanent_UnconnectedSessionAndGrainFaultAreTransient()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var vaultTypeId = TestStateTypeIds.Of<PrivateVaultState>();

        // 1. Unconnected session on real MetaConnectionHandler -> transient (IsPermanentFailure == false).
        using (var connUnbound = server.CreateConnection())
        {
            await connUnbound.ConnectAsync();
            var unboundSub = await connUnbound.SubscribeAsync("alice-vault", vaultTypeId);
            Assert.False(unboundSub.Success);
            Assert.False(unboundSub.IsPermanentFailure);
        }

        // 2. Real EntityGrain EntityAccessDeniedException (OwnerOnly entity opened by another player)
        //    through SessionManagerGrain -> MetaConnectionHandler -> permanent (IsPermanentFailure == true).
        using (var connBob = server.CreateConnection())
        {
            await connBob.ConnectAsync();
            var connect = await connBob.SessionConnectAsync(
                playerId: $"bob-{Guid.NewGuid():N}",
                sessionId: null,
                lastAcknowledgedSequence: 0,
                clientAppVersion: "1.0.0",
                clientSignatureHash: SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature.SignatureHash,
                mode: SessionConnectMode.StartNew,
                lastCompletedRequestId: 0,
                claimedSubscriptions: null,
                clientInstanceId: Guid.NewGuid());
            if (connect.NeedsSignatureRegistration)
                await connBob.RegisterClientSignatureAsync(connect.SessionId, SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature);

            var deniedSub = await connBob.SubscribeAsync($"alice-{Guid.NewGuid():N}", vaultTypeId);
            Assert.False(deniedSub.Success);
            Assert.True(deniedSub.IsPermanentFailure, deniedSub.Error);

            // 3. Any other exception out of the entity grain (here: its storage read fails on
            //    activation) -> transient, and the same subscribe succeeds once storage is back.
            var faultyEntityId = $"base-{Guid.NewGuid():N}";
            var baseTypeId = TestStateTypeIds.Of<OfflineBaseState>();
            CountingGrainStorage.FailReads(faultyEntityId);
            try
            {
                var faultSub = await connBob.SubscribeAsync(faultyEntityId, baseTypeId);
                Assert.False(faultSub.Success);
                Assert.False(faultSub.IsPermanentFailure);
            }
            finally
            {
                CountingGrainStorage.StopFailingReads(faultyEntityId);
            }
            var recoveredSub = await connBob.SubscribeAsync(faultyEntityId, baseTypeId);
            Assert.True(recoveredSub.Success, recoveredSub.Error);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task OnlineBootWalDrain_GrainStorageFaultOnServer_KeepsWal_ConnectAsyncReturnsIntoWaitingForNetwork()
    {
        var dir = NewStorageDir();
        var playerId = $"onlinedrain-grainfault-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var listener = new RecordingWalListener();

        // Seed checkpoint + 2 WAL calls offline.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(6);
            await api1.RecordProgressAsync(9);
        }

        // Next activation of the entity grain fails to read its storage.
        await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId)
            .Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
        CountingGrainStorage.FailReads(entityId);
        try
        {
            using var storage2 = new FileOfflineStorage(dir);
            var conn2 = new WalControllableConnection(server.CreateConnection());
            await using var client2 = CreateClient(conn2, playerId, storage2, listener: listener);

            // The server reports the grain fault as transient: ConnectAsync returns without an
            // exception, but with no session — the client waits for the network, WAL intact.
            await client2.ConnectAsync();
            Assert.False(client2.IsSessionConnected);
            Assert.True(client2.IsWaitingForNetwork);
            Assert.Empty(listener.Dropped);
            Assert.Equal(2, storage2.LoadWalEntries(playerId).Count);

            _ = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(15, client2.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            CountingGrainStorage.StopFailingReads(entityId);
            Assert.True(await client2.TryReconnectNowAsync());
            await WaitUntilAsync(() => ((ClientDispatcher)client2.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(15, serverState.CompletedBuilds);
            Assert.Equal(new[] { "prog:6", "prog:9" }, serverState.EventLog);
            Assert.Empty(listener.Dropped);
            Assert.Null(storage2.LoadHeader(playerId));
            Assert.Empty(storage2.LoadWalEntries(playerId));
        }
        finally
        {
            CountingGrainStorage.StopFailingReads(entityId);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ColdOfflineCleanCheckpoint_EmptyWalAtBoot_PlayOfflineAndReconnectInSameProcess_PreservesAllCalls()
    {
        var dir = NewStorageDir();
        var playerId = $"clean-cold-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // 1. Seed online checkpoint with clean empty WAL.
        using (var storage0 = new FileOfflineStorage(dir))
        {
            var conn0 = new WalControllableConnection(server.CreateConnection());
            await using var client0 = CreateClient(conn0, playerId, storage0);
            await client0.ConnectAsync();
            var api0 = await client0.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api0.RecordProgressAsync(10);
            await WaitUntilAsync(() => ((ClientDispatcher)client0.Dispatcher).PendingRequestCount == 0);
            await client0.SaveOfflineCheckpointsAsync();
            Assert.Empty(storage0.LoadWalEntries(playerId));
            Assert.Null(storage0.LoadHeader(playerId));
        }

        // 2. Cold boot offline with empty WAL, make 4 Optimistic calls + 1 unsent Server barrier,
        //    then reconnect in the SAME process (regression for _heldAcrossSession == null orphan bug).
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client1 = CreateClient(conn1, playerId, storage1);
            Assert.Equal(OfflineConnectResult.Offline, await client1.StartOfflineFirstAsync());

            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(10, client1.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            for (int i = 1; i <= 4; i++)
                await api1.RecordProgressAsync(i); // +1+2+3+4 = +10 -> 20

            var barrierTask = api1.ClaimRewardAsync();
            Assert.False(barrierTask.IsCompleted);

            conn1.NetworkAvailable = true;
            Assert.True(await client1.TryReconnectNowAsync());

            var reward = await barrierTask;
            Assert.Equal(200, reward); // 20 * 10
            await WaitUntilAsync(() => ((ClientDispatcher)client1.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            var clientState = client1.GetState<OfflineBaseState>(entityId);
            Assert.Equal(20, serverState.CompletedBuilds);
            Assert.Equal(20, clientState.CompletedBuilds);
            Assert.Equal(200, serverState.RewardClaimed);
            Assert.Equal(200, clientState.RewardClaimed);
            Assert.Equal(new[] { "prog:10", "prog:1", "prog:2", "prog:3", "prog:4", "claim:200" }, serverState.EventLog);
            Assert.Empty(storage1.LoadWalEntries(playerId));
            Assert.Null(storage1.LoadHeader(playerId));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task PowerLossMissingHeader_WithSurvivedWalV2_RecoversClientInstanceIdOfflineAndOnlineWithoutDoubleApply()
    {
        var dir = NewStorageDir();
        var playerId = $"powerloss-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        Guid originalInstanceId;
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection());
            await using var client1 = CreateClient(conn1, playerId, storage1);
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            originalInstanceId = ((ClientDispatcher)client1.Dispatcher).ClientInstanceId;

            // Call #1 executes on server, reply is lost, then offline call #2 is appended to WAL.
            conn1.SwallowRpcRepliesAfterServerExecution = true;
            await api1.RecordProgressAsync(25);
            conn1.SimulateReconnectExhausted();
            await api1.RecordProgressAsync(5);

            // Simulate power failure wiping un-fsynced header.bin while wal.bin and checkpoint survived.
            storage1.DeleteHeader(playerId);
            Assert.Null(storage1.LoadHeader(playerId));
            Assert.Equal(2, storage1.LoadWalEntries(playerId).Count);
        }

        using (var storage2 = new FileOfflineStorage(dir))
        {
            var conn2 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client2 = CreateClient(conn2, playerId, storage2);

            // Must NOT misclassify missing header.bin as RequiresOnlineDrainForUpgrade!
            Assert.Equal(OfflineConnectResult.Offline, await client2.StartOfflineFirstAsync());
            Assert.Equal(originalInstanceId, ((ClientDispatcher)client2.Dispatcher).ClientInstanceId);

            var api2 = await client2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            Assert.Equal(30, client2.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            await api2.RecordProgressAsync(7);

            conn2.NetworkAvailable = true;
            Assert.True(await client2.TryReconnectNowAsync());
            await WaitUntilAsync(() => ((ClientDispatcher)client2.Dispatcher).PendingRequestCount == 0);

            // Call #1 (25) must NOT be applied twice; total = 25 + 5 + 7 = 37.
            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(37, serverState.CompletedBuilds);
            Assert.Equal(37, client2.GetState<OfflineBaseState>(entityId).CompletedBuilds);
            Assert.Equal(new[] { "prog:25", "prog:5", "prog:7" }, serverState.EventLog);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task StartOfflineFirstAsync_WhenNetworkIsLive_ImmediateProbeAndConcurrentResolve_ConvergesToServerState()
    {
        var dir = NewStorageDir();
        var playerId = $"live-probe-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // 1. Seed checkpoint at CompletedBuilds = 10.
        using (var storage0 = new FileOfflineStorage(dir))
        {
            var conn0 = new WalControllableConnection(server.CreateConnection());
            await using var client0 = CreateClient(conn0, playerId, storage0);
            await client0.ConnectAsync();
            var api0 = await client0.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api0.RecordProgressAsync(10);
            await WaitUntilAsync(() => ((ClientDispatcher)client0.Dispatcher).PendingRequestCount == 0);
            await client0.SaveOfflineCheckpointsAsync();
        }

        // 2. Another session advances server entity to 10 + 40 = 50.
        {
            await using var other = new MetaClient(
                server.CreateConnection(),
                new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
                new MetaClientOptions
                {
                    PlayerId = playerId,
                    ClientAppVersion = "1.0.0",
                    ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
                    ImmediateMode = true,
                });
            other.Resolver.RegisterAllServices();
            await other.ConnectAsync();
            var otherApi = await other.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await otherApi.RecordProgressAsync(40);
            await WaitUntilAsync(() => ((ClientDispatcher)other.Dispatcher).PendingRequestCount == 0);
        }

        // 3. Launch with StartOfflineFirstAsync while network IS available so the immediate background
        //    probe races with GetServiceAsync + an offline/early call.
        using (var storage1 = new FileOfflineStorage(dir))
        {
            var conn1 = new WalControllableConnection(server.CreateConnection())
            {
                NetworkAvailable = true,
                SessionConnectDelayMs = 15,
            };
            await using var client1 = CreateClient(conn1, playerId, storage1);
            Assert.Equal(OfflineConnectResult.Offline, await client1.StartOfflineFirstAsync());

            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api1.RecordProgressAsync(3);

            await WaitUntilAsync(() => client1.IsSessionConnected && ((ClientDispatcher)client1.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            var clientState = client1.GetState<OfflineBaseState>(entityId);
            Assert.Equal(53, serverState.CompletedBuilds);
            Assert.Equal(53, clientState.CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ColdOfflineSubscribe_ReconnectCompletesWhileCheckpointIsBeingRead_SubscribesOnServerInstead()
    {
        var dir = NewStorageDir();
        var playerId = $"cp-race-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        // 1. Seed checkpoint at CompletedBuilds = 10.
        using (var storage0 = new FileOfflineStorage(dir))
        {
            var conn0 = new WalControllableConnection(server.CreateConnection());
            await using var client0 = CreateClient(conn0, playerId, storage0);
            await client0.ConnectAsync();
            var api0 = await client0.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await api0.RecordProgressAsync(10);
            await WaitUntilAsync(() => ((ClientDispatcher)client0.Dispatcher).PendingRequestCount == 0);
            await client0.SaveOfflineCheckpointsAsync();
        }

        // 2. Another session advances the server entity to 10 + 40 = 50, so a stale checkpoint is visible.
        {
            await using var other = new MetaClient(
                server.CreateConnection(),
                new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
                new MetaClientOptions
                {
                    PlayerId = playerId,
                    ClientAppVersion = "1.0.0",
                    ClientSignature = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
                    ImmediateMode = true,
                });
            other.Resolver.RegisterAllServices();
            await other.ConnectAsync();
            var otherApi = await other.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            await otherApi.RecordProgressAsync(40);
            await WaitUntilAsync(() => ((ClientDispatcher)other.Dispatcher).PendingRequestCount == 0);
        }

        // 3. Cold offline boot; GetServiceAsync decides to hydrate from the checkpoint, and while the
        //    checkpoint is being read a reconnect commits a session and resubscribes everything it
        //    knows — which does not include this entity yet.
        using (var fileStorage = new FileOfflineStorage(dir))
        {
            var storage1 = new GatedCheckpointStorage(fileStorage);
            var conn1 = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
            await using var client1 = CreateClient(conn1, playerId, storage1);
            Assert.Equal(OfflineConnectResult.Offline, await client1.StartOfflineFirstAsync());

            storage1.GateLoadCheckpoint = true;
            var resolveTask = Task.Run(() => client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId));
            Assert.True(storage1.LoadCheckpointEntered.Wait(TimeSpan.FromSeconds(5)));

            conn1.NetworkAvailable = true;
            Assert.True(await client1.TryReconnectNowAsync());
            Assert.True(client1.IsSessionConnected);

            storage1.ReleaseLoadCheckpoint();
            var api1 = await resolveTask;

            // The entity must come from the server (50), not from the stale checkpoint (10), and
            // be subscribed there so further calls and broadcasts work.
            Assert.Equal(50, client1.GetState<OfflineBaseState>(entityId).CompletedBuilds);

            await api1.RecordProgressAsync(3);
            await WaitUntilAsync(() => ((ClientDispatcher)client1.Dispatcher).PendingRequestCount == 0);

            var serverState = await ReadBaseStateAsync(entityId);
            Assert.Equal(53, serverState.CompletedBuilds);
            Assert.Equal(53, client1.GetState<OfflineBaseState>(entityId).CompletedBuilds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_DrainWithOldSignature_FollowedByGenuineSupersede_TerminatesNewSessionCleanly()
    {
        var dir = NewStorageDir();
        var playerId = $"upgrade-sup-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        var baseSig = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
        var sigV1 = new MetaClientSignature
        {
            ClientVersion = "1.0.0",
            KnownStateTypes = new List<string>(baseSig.KnownStateTypes),
            KnownMethods = baseSig.KnownMethods
                .Where(m => m.ServiceName == nameof(IOfflineBaseService))
                .ToList(),
        };
        sigV1.SignatureHash = sigV1.ComputeHash();

        using (var storageV1 = new FileOfflineStorage(dir))
        {
            var connV1 = new WalControllableConnection(server.CreateConnection());
            await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0", signature: sigV1);
            await clientV1.ConnectAsync();
            var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            connV1.SimulateReconnectExhausted();
            await apiV1.RecordProgressAsync(5);
        }

        using (var storageV2 = new FileOfflineStorage(dir))
        {
            var rawConnV2 = server.CreateConnection();
            var connV2 = new WalControllableConnection(rawConnV2);
            await using var clientV2 = CreateClient(connV2, playerId, storageV2, clientAppVersion: "2.0.0", signature: baseSig);
            var supersededTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            clientV2.OnSessionSuperseded += r => supersededTcs.TrySetResult(r);

            await clientV2.ConnectAsync();
            Assert.True(clientV2.IsSessionConnected);

            // Another device connects for the same playerId -> must supersede clientV2 and unbind its server handler!
            await using var otherDevice = new MetaClient(
                server.CreateConnection(),
                new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
                new MetaClientOptions
                {
                    PlayerId = playerId,
                    ClientAppVersion = "2.0.0",
                    ClientSignature = baseSig,
                    ImmediateMode = true,
                });
            otherDevice.Resolver.RegisterAllServices();
            await otherDevice.ConnectAsync();

            var reason = await supersededTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("superseded", reason, StringComparison.OrdinalIgnoreCase);
            Assert.False(clientV2.IsSessionConnected);

            // Regression check: MetaConnectionHandler must have called ReleaseSession() on supersede
            // (must NOT have been swallowed by a stale _expectSelfSupersede from OfflineWalDrainer's GracefulDisconnect).
            var queryAfterSupersede = await rawConnV2.QueryCallAsync(new QueryCallRequest
            {
                EntityId = entityId,
                MethodId = 0,
            });
            Assert.NotNull(queryAfterSupersede.Error);
            Assert.Contains("Session not connected", queryAfterSupersede.Error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_OverHttpPollingTransport_GracefulDisconnectRotatesIdWithout410Disconnect()
    {
        var dir = NewStorageDir();
        var playerId = $"http-upg-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        using var connMgr = new SharedMeta.Transport.HttpPolling.HttpPollingConnectionManager(
            _fixture.CreateHandlerFactory(), _fixture.LoggerFactory);
        builder.Services.AddSingleton(connMgr);
        await using var app = builder.Build();
        SharedMeta.Transport.HttpPolling.HttpPollingEndpoints.MapMetaHttpPolling(app, "/meta");
        await app.StartAsync();

        try
        {
            var address = app.Urls.First();
            var serverUrl = $"{address}/meta";
            var baseSig = SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature;
            var sigV1 = new MetaClientSignature
            {
                ClientVersion = "1.0.0",
                KnownStateTypes = new List<string>(baseSig.KnownStateTypes),
                KnownMethods = baseSig.KnownMethods
                    .Where(m => m.ServiceName == nameof(IOfflineBaseService))
                    .ToList(),
            };
            sigV1.SignatureHash = sigV1.ComputeHash();

            // 1. V1 records 2 offline WAL entries against an InProcess setup, then exits.
            var inProcServer = new InProcessServer(_fixture.CreateHandlerFactory());
            using (var storageV1 = new FileOfflineStorage(dir))
            {
                var connV1 = new WalControllableConnection(inProcServer.CreateConnection());
                await using var clientV1 = CreateClient(connV1, playerId, storageV1, clientAppVersion: "1.0.0", signature: sigV1);
                await clientV1.ConnectAsync();
                var apiV1 = await clientV1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
                connV1.SimulateReconnectExhausted();
                await apiV1.RecordProgressAsync(4);
                await apiV1.RecordProgressAsync(6);
            }

            // 2. V2 connects over REAL HttpPollingConnection: OfflineWalDrainer opens temporary session
            //    (starting PollLoopAsync), calls GracefulDisconnectAsync (must stop poll loop & rotate
            //    ConnectionId so /poll does not hit 410 Gone), then opens V2 session cleanly!
            using (var storageV2 = new FileOfflineStorage(dir))
            {
                using var httpConn = new SharedMeta.Transport.HttpPolling.HttpPollingConnection(
                    new SharedMeta.Transport.HttpPolling.HttpPollingConnectionOptions
                    {
                        ServerUrl = serverUrl,
                        PollTimeout = TimeSpan.FromSeconds(2),
                    });
                var unexpectedDisconnects = 0;
                httpConn.OnDisconnected += r =>
                {
                    if (r != TransportDisconnectReason.ClientRequested)
                        Interlocked.Increment(ref unexpectedDisconnects);
                };

                await using var clientV2 = CreateClient(httpConn, playerId, storageV2, clientAppVersion: "2.0.0", signature: baseSig);
                await clientV2.ConnectAsync();
                Assert.True(clientV2.IsSessionConnected);

                var apiV2 = await clientV2.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
                await apiV2.RecordProgressAsync(9);
                await WaitUntilAsync(() => ((ClientDispatcher)clientV2.Dispatcher).PendingRequestCount == 0);
                await Task.Delay(150); // allow any stray poll task to surface if not stopped

                Assert.Equal(0, Volatile.Read(ref unexpectedDisconnects));
                Assert.True(clientV2.IsSessionConnected);
                var serverState = await ReadBaseStateAsync(entityId);
                Assert.Equal(19, serverState.CompletedBuilds);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // ── Call counters across a process kill ──────────────────────────────

    // Disposing the storage first stands for the kill: nothing the client does afterwards reaches the disk.
    [Fact(Timeout = 30_000)]
    public async Task ProcessKilled_CountersOfUnjournaledCalls_AreNotReused()
    {
        var dir = NewStorageDir();
        var playerId = $"counter-{Guid.NewGuid():N}";
        var entityId = $"base-{Guid.NewGuid():N}";
        var clanId = $"clan-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());

        var storage1 = new FileOfflineStorage(dir);
        await using (var client1 = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage1))
        {
            await client1.ConnectAsync();
            var api1 = await client1.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
            for (int i = 0; i < 3; i++) await api1.RecordProgressAsync(1);
            var clan1 = await client1.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
            for (int i = 0; i < 7; i++) await clan1.ContributeAsync(1);
            await WaitUntilAsync(() => ((ClientDispatcher)client1.Dispatcher).PendingRequestCount == 0);
            storage1.Dispose();
        }

        using var storage2 = new FileOfflineStorage(dir);
        await using var client2 = CreateClient(new WalControllableConnection(server.CreateConnection()), playerId, storage2);
        await client2.ConnectAsync();
        var clan2 = await client2.GetServiceAsync<OfflineSharedClanServiceApiClient>(clanId);
        await clan2.ContributeAsync(1);
        await WaitUntilAsync(() => ((ClientDispatcher)client2.Dispatcher).PendingRequestCount == 0);

        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineSharedClanState>>(clanId).GetEntityStateAsync();
        Assert.Equal(8, _fixture.Serializer.Unpack<OfflineSharedClanState>(bytes!)!.Score);
        Assert.Equal(3, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
    }

    [Fact(Timeout = 30_000)]
    public async Task OversizedWalClearedOnline_HeaderKeepsHighestUsedCounter()
    {
        var dir = NewStorageDir();
        var playerId = $"shrink-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var storage = new FileOfflineStorage(dir);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage);
        await client.ConnectAsync();
        var dispatcher = (ClientDispatcher)client.Dispatcher;
        dispatcher.OfflineOptions!.MaxWalFileBytes = 1;

        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>($"base-{Guid.NewGuid():N}");

        for (int i = 0; i < 4; i++) await api.RecordProgressAsync(1);
        await WaitUntilAsync(() => dispatcher.PendingRequestCount == 0);

        dispatcher.Journal.Flush(flushToDisk: false, deleteWhenEmpty: false);

        Assert.Empty(storage.LoadWalEntries(playerId));
        Assert.Equal(4, storage.LoadHeader(playerId)!.LastCallCounter);
    }

    // The file held the only trace of the highest counter; the server would take a call that reuses it for a repeat.
    [Fact(Timeout = 30_000)]
    public async Task ExpiredCallsRemovedFromTheFile_HeaderKeepsTheirCounters()
    {
        var (dir, playerId, _, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22, 33);
        using var storage = new FileOfflineStorage(dir);
        var entries = storage.LoadWalEntries(playerId);
        entries[1].CreatedAtUtcTicks = entries[2].CreatedAtUtcTicks = DateTime.UtcNow.AddHours(-3).Ticks;
        storage.RewriteWalEntries(playerId, entries);
        var header = storage.LoadHeader(playerId)!;
        header.LastCallCounter = 1;
        storage.SaveHeader(playerId, header);
        var conn = new WalControllableConnection(server.CreateConnection()) { NetworkAvailable = false };
        await using var client = CreateClient(conn, playerId, storage, maxWalAge: TimeSpan.FromHours(1));

        Assert.Equal(OfflineConnectResult.Offline, await client.StartOfflineFirstAsync());

        Assert.Equal(entries[0].CallCounter, Assert.Single(storage.LoadWalEntries(playerId)).CallCounter);
        Assert.Equal(entries[2].CallCounter, storage.LoadHeader(playerId)!.LastCallCounter);
    }

    [Fact(Timeout = 30_000)]
    public async Task SaveOfflineCheckpoints_CallsReachTheDiskBeforeTheCheckpointThatShowsThem()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var file = new FileOfflineStorage(NewStorageDir());
        using var storage = new GatedCheckpointStorage(file);
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, $"order-{Guid.NewGuid():N}", storage);
        await client.ConnectAsync();
        var api = await client.GetServiceAsync<OfflineBaseServiceApiClient>($"base-{Guid.NewGuid():N}");
        conn.SimulateReconnectExhausted();
        await api.RecordProgressAsync(5);
        storage.DiskWrites.Clear();

        await client.SaveOfflineCheckpointsAsync();

        Assert.Equal(new[] { "calls", "checkpoint" }, storage.DiskWrites);
    }

    // Whoever ended the client has failed the queued calls already: nobody would settle this one.
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallAfterTheClientEnded_FailsAtOnceAndIsNotSaved(bool disposed)
    {
        var playerId = $"ended-{Guid.NewGuid():N}";
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        using var storage = new FileOfflineStorage(NewStorageDir());
        var conn = new WalControllableConnection(server.CreateConnection());
        await using var client = CreateClient(conn, playerId, storage);
        await client.ConnectAsync();
        var entityId = $"base-{Guid.NewGuid():N}";
        await client.GetServiceAsync<OfflineBaseServiceApiClient>(entityId);
        var dispatcher = (ClientDispatcher)client.Dispatcher;
        if (disposed) dispatcher.Dispose();
        else conn.SimulateSessionTerminated("Session superseded by another device");

        var call = dispatcher.SendAsync(entityId, new RpcCall { MethodId = 1, Payload = Array.Empty<byte>() }, typeof(OfflineBaseState).FullName,
            SharedMeta.Core.Network.RpcCallFlags.Optimistic | SharedMeta.Core.Network.RpcCallFlags.Idempotent);

        Assert.True(call.IsFaulted);
        Assert.IsAssignableFrom<InvalidOperationException>(call.Exception!.InnerException);
        Assert.Equal(0, dispatcher.PendingRequestCount);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    // Another device took the session while the old build's calls were being sent. It says nothing about the calls.
    [Fact(Timeout = 30_000)]
    public async Task AppUpgrade_SessionTakenOverDuringDrain_KeepsTheCalls()
    {
        var (dir, playerId, entityId, server) = await SaveOfflineCallsAsync("1.0.0", 11, 22);
        using var storage = new FileOfflineStorage(dir);
        var listener = new RecordingWalListener();
        var conn = new WalControllableConnection(server.CreateConnection()) { ForceRpcSuperseded = true };
        await using var client = CreateClient(conn, playerId, storage, clientAppVersion: "2.0.0", listener: listener);
        ((ClientDispatcher)client.Dispatcher).OfflineOptions!.DrainAttempts = 1;

        await Assert.ThrowsAsync<OfflineWalDrainException>(() => client.ConnectAsync());
        Assert.Empty(listener.Dropped);
        Assert.Equal(2, storage.LoadWalEntries(playerId).Count);

        conn.ForceRpcSuperseded = false;
        await client.ConnectAsync();
        Assert.Equal(33, (await ReadBaseStateAsync(entityId)).CompletedBuilds);
        Assert.Empty(storage.LoadWalEntries(playerId));
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static MetaClient CreateClient(
        IConnection connection,
        string? playerId,
        IOfflineStorage storage,
        string clientAppVersion = "1.0.0",
        MetaClientSignature? signature = null,
        WalVersionMismatchPolicy mismatchPolicy = WalVersionMismatchPolicy.DrainWithOldSignature,
        IOfflineSyncListener? listener = null,
        HashSet<string>? checkpointStateTypes = null,
        TimeSpan? maxWalAge = null)
    {
        var client = new MetaClient(
            connection,
            new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer(),
            new MetaClientOptions
            {
                PlayerId = playerId,
                ClientAppVersion = clientAppVersion,
                ClientSignature = signature ?? SharedMeta.Test.Meta1.GameServiceDiscoveryBase.ClientSignature,
                ImmediateMode = true,
                Offline = new OfflineQueueOptions
                {
                    HoldUnsentCallsAcrossSessionLoss = true,
                    WaitForNetworkOnExhaustedReconnect = true,
                    NetworkWaitProbeIntervalMs = 0, // deterministic manual probe in tests
                    Storage = storage,
                    VersionMismatchPolicy = mismatchPolicy,
                    StorageFlushIntervalMs = 0,
                    SyncListener = listener,
                    CheckpointStateTypes = checkpointStateTypes,
                    MaxWalAge = maxWalAge,
                },
            });
        client.Resolver.RegisterAllServices();
        return client;
    }

    private async Task LoseSessionAsync(MetaClient client)
    {
        var sessionId = ((ClientDispatcher)client.Dispatcher).SessionId;
        Assert.NotEqual(Guid.Empty, sessionId);
        await _fixture.GrainFactory.GetGrain<ISessionManager>(client.PlayerId).GracefulDisconnectAsync(sessionId);
    }

    private async Task<OfflineBaseState> ReadBaseStateAsync(string entityId)
    {
        var state = await TryReadBaseStateAsync(entityId);
        Assert.NotNull(state);
        return state!;
    }

    // Null until the first call has changed the entity.
    private async Task<OfflineBaseState?> TryReadBaseStateAsync(string entityId)
    {
        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<OfflineBaseState>>(entityId).GetEntityStateAsync();
        return bytes == null ? null : _fixture.Serializer.Unpack<OfflineBaseState>(bytes);
    }

    private Task WaitForBaseStateAsync(string entityId, Func<OfflineBaseState, bool> condition)
        => WaitUntilAsync(async () => await TryReadBaseStateAsync(entityId) is { } state && condition(state));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(15);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Async condition was not met within timeout.");
            await Task.Delay(15);
        }
    }

    private sealed class RecordingWalListener : IOfflineSyncListener
    {
        public List<OfflineSyncState> States { get; } = new();
        public List<(string Reason, int Count)> Discarded { get; } = new();
        public List<(string EntityId, ushort MethodId, string Reason)> Dropped { get; } = new();
        public List<int> Expired { get; } = new();
        public List<int> Refused { get; } = new();

        public void OnOfflineSyncStateChanged(OfflineSyncState state) => States.Add(state);
        public void OnWalDiscardedVersionMismatch(string reason, int discardedCount) => Discarded.Add((reason, discardedCount));
        public void OnWalEntryDropped(string entityId, ushort methodId, string reason) => Dropped.Add((entityId, methodId, reason));
        public void OnWalExpired(int expiredCount) => Expired.Add(expiredCount);
        public void OnOfflineProgressRefused(int callCount) => Refused.Add(callCount);
    }

    // Holds LoadCheckpoint until released, to open the window between the dispatcher's offline
    // decision and its registration of the entity.
    private sealed class GatedCheckpointStorage : IOfflineStorage
    {
        private readonly IOfflineStorage _inner;
        private readonly ManualResetEventSlim _release = new(false);

        public GatedCheckpointStorage(IOfflineStorage inner) => _inner = inner;

        public volatile bool GateLoadCheckpoint;
        public int RewriteCount;
        public List<string> DiskWrites { get; } = new();
        public ManualResetEventSlim LoadCheckpointEntered { get; } = new(false);
        public void ReleaseLoadCheckpoint() => _release.Set();

        public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName)
        {
            if (GateLoadCheckpoint)
            {
                LoadCheckpointEntered.Set();
                _release.Wait(TimeSpan.FromSeconds(10));
            }
            return _inner.LoadCheckpoint(playerId, entityId, stateTypeName);
        }

        public bool IsAvailable => _inner.IsAvailable;
        public string? TryGetLastPlayerId() => _inner.TryGetLastPlayerId();
        public OfflineWalHeader? LoadHeader(string playerId) => _inner.LoadHeader(playerId);
        public void SaveHeader(string playerId, OfflineWalHeader header) => _inner.SaveHeader(playerId, header);
        public void DeleteHeader(string playerId) => _inner.DeleteHeader(playerId);
        public List<OfflineWalEntry> LoadWalEntries(string playerId) => _inner.LoadWalEntries(playerId);
        public void AppendWalEntry(string playerId, OfflineWalEntry entry) => _inner.AppendWalEntry(playerId, entry);
        public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries)
        {
            Interlocked.Increment(ref RewriteCount);
            _inner.RewriteWalEntries(playerId, remainingEntries);
        }
        public void ClearWalAndHeader(string playerId) => _inner.ClearWalAndHeader(playerId);
        public long GetWalByteLength(string playerId) => _inner.GetWalByteLength(playerId);
        public void Flush(bool flushToDisk) { DiskWrites.Add("calls"); _inner.Flush(flushToDisk); }
        public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId) => _inner.LoadAllCheckpoints(playerId);
        public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint) { DiskWrites.Add("checkpoint"); _inner.SaveCheckpoint(playerId, checkpoint); }
        public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName) => _inner.DeleteCheckpoint(playerId, entityId, stateTypeName);
        public void DeleteAllCheckpoints(string playerId) => _inner.DeleteAllCheckpoints(playerId);
        public void Dispose() { _release.Set(); _release.Dispose(); LoadCheckpointEntered.Dispose(); }
    }

    private sealed class WalControllableConnection : IConnection
    {
        private readonly IConnection _inner;
        private volatile bool _connected;

        public WalControllableConnection(IConnection inner)
        {
            _inner = inner;
            _inner.OnBatch += r => { if (_connected) OnBatch?.Invoke(r); };
            _inner.OnNotice += n => { if (_connected) OnNotice?.Invoke(n); };
        }

        public bool NetworkAvailable = true;
        public bool SwallowRpcRepliesAfterServerExecution;
        public bool ForceRpcSuperseded;
        public long RetryableFromRequestId;
        public string? RefuseSubscribeEntityId;
        public string? TransientFailSubscribeEntityId;
        public Action? OnTransientSubscribeFailure;
        public string? RejectClientVersion;
        public SessionConnectFailureReason ClientVersionRejection = SessionConnectFailureReason.ClientRejected;
        public string? RejectionMinVersion;
        public int ConnectDelayMs;
        public int SessionConnectDelayMs;
        public bool FailAfterFirstConnect;
        private int _connectAttempts;
        public List<string?> SessionConnectVersions { get; } = new();

        public void SimulateReconnectExhausted()
        {
            NetworkAvailable = false;
            _connected = false;
            OnReconnecting?.Invoke();
            OnDisconnected?.Invoke(TransportDisconnectReason.NetworkError);
        }

        public void SimulateSessionTerminated(string reason)
        {
            _connected = false;
            _localSessionTerminated?.Invoke(reason);
        }

        public string ConnectionId => _inner.ConnectionId;
        public bool IsConnected => _connected && _inner.IsConnected;

        public async Task ConnectAsync()
        {
            var attempt = Interlocked.Increment(ref _connectAttempts);
            if (FailAfterFirstConnect && attempt > 1)
                throw new IOException("Network unreachable");
            if (ConnectDelayMs > 0)
                await Task.Delay(ConnectDelayMs);
            if (!NetworkAvailable) throw new IOException("Network unreachable");
            if (!_inner.IsConnected)
                await _inner.ConnectAsync();
            _connected = true;
        }

        public async Task DisconnectAsync()
        {
            _connected = false;
            await _inner.DisconnectAsync();
        }

        public Task GracefulDisconnectAsync() => _inner.GracefulDisconnectAsync();

        public async Task<SessionResponse> RpcCallAsync(RpcCallRequest request)
        {
            if (!NetworkAvailable || !_connected)
                throw new IOException("Transport offline");
            if (ForceRpcSuperseded)
            {
                return new SessionResponse
                {
                    Error = "Session superseded by another device",
                    ErrorKind = SessionErrorKind.SessionSuperseded,
                };
            }
            if (RetryableFromRequestId > 0 && request.RequestId >= RetryableFromRequestId)
                return new SessionResponse { Error = "silo busy", ErrorKind = SessionErrorKind.Retryable };
            var response = await _inner.RpcCallAsync(request).ConfigureAwait(false);
            if (SwallowRpcRepliesAfterServerExecution)
                throw new IOException("Simulated reply loss after server execution");
            return response;
        }

        public Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId = null, long lastAcknowledgedSequence = 0,
            string? clientAppVersion = null, ulong clientSignatureHash = 0,
            SessionConnectMode mode = SessionConnectMode.StartNew, long lastCompletedRequestId = 0,
            List<SubscriptionClaim>? claimedSubscriptions = null)
            => SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, Guid.Empty);

        public async Task<ConnectionSessionConnectResult> SessionConnectAsync(
            string playerId, Guid? sessionId, long lastAcknowledgedSequence, string? clientAppVersion,
            ulong clientSignatureHash, SessionConnectMode mode, long lastCompletedRequestId,
            List<SubscriptionClaim>? claimedSubscriptions, Guid clientInstanceId)
        {
            SessionConnectVersions.Add(clientAppVersion);
            if (SessionConnectDelayMs > 0)
                await Task.Delay(SessionConnectDelayMs);
            if (RejectClientVersion != null && string.Equals(clientAppVersion, RejectClientVersion, StringComparison.Ordinal))
            {
                return new ConnectionSessionConnectResult
                {
                    Success = false,
                    Error = $"Client version {clientAppVersion} is no longer supported.",
                    FailureReason = ClientVersionRejection,
                    MinClientVersion = RejectionMinVersion,
                };
            }
            return await _inner.SessionConnectAsync(playerId, sessionId, lastAcknowledgedSequence, clientAppVersion,
                clientSignatureHash, mode, lastCompletedRequestId, claimedSubscriptions, clientInstanceId);
        }

        public Task<RegisterClientSignatureResponse> RegisterClientSignatureAsync(Guid sessionId, MetaClientSignature signature)
            => _inner.RegisterClientSignatureAsync(sessionId, signature);

        public Task<ConnectionSubscribeResult> SubscribeAsync(string entityId, ushort stateTypeId)
        {
            if (RefuseSubscribeEntityId != null && entityId == RefuseSubscribeEntityId)
            {
                return Task.FromResult(new ConnectionSubscribeResult
                {
                    Success = false,
                    Error = "Entity deleted or access revoked",
                    IsPermanentFailure = true,
                });
            }
            if (TransientFailSubscribeEntityId != null && entityId == TransientFailSubscribeEntityId)
            {
                OnTransientSubscribeFailure?.Invoke();
                return Task.FromResult(new ConnectionSubscribeResult
                {
                    Success = false,
                    Error = "Orleans timeout — silo restarting",
                    IsPermanentFailure = false,
                });
            }
            return _inner.SubscribeAsync(entityId, stateTypeId);
        }

        public Task<bool> UnsubscribeAsync(string entityId, ushort stateTypeId) => _inner.UnsubscribeAsync(entityId, stateTypeId);
        public Task<QueryCallResponse> QueryCallAsync(QueryCallRequest request) => _inner.QueryCallAsync(request);
        public Task SignalCallAsync(SignalCallRequest request) => _inner.SignalCallAsync(request);
        public Task<bool> SetDebugOptionsAsync(DebugOptionsRequest request) => _inner.SetDebugOptionsAsync(request);
        public Task<DesyncReportResponse> SendDesyncReportAsync(DesyncReportRequest request) => _inner.SendDesyncReportAsync(request);
        public Task AcknowledgeSequenceAsync(long sequenceNumber) => _inner.AcknowledgeSequenceAsync(sequenceNumber);
        public Task<string?> GetConfigDownloadUrlAsync(string configTypeName, MetaConfigVersion version)
            => _inner.GetConfigDownloadUrlAsync(configTypeName, version);
        public void Dispose() => _inner.Dispose();

        public event Action<SessionResponse>? OnBatch;
        public event Action<SessionNotice>? OnNotice;
        private event Action<string>? _localSessionTerminated;
        public event Action<string>? OnSessionTerminated
        {
            add { _inner.OnSessionTerminated += value; _localSessionTerminated += value; }
            remove { _inner.OnSessionTerminated -= value; _localSessionTerminated -= value; }
        }
        public event Action<string>? OnRequireSessionReconnect { add => _inner.OnRequireSessionReconnect += value; remove => _inner.OnRequireSessionReconnect -= value; }
        public event Action<TransportDisconnectReason>? OnDisconnected;
        public event Action? OnReconnecting;
        public event Action? OnReconnected { add => _inner.OnReconnected += value; remove => _inner.OnReconnected -= value; }
    }
}
