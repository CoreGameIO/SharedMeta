using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Storage;
using SharedMeta.Core;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Storage;
using Xunit;

namespace SharedMeta.IntegrationTests;

[MemoryPackable(GenerateType.VersionTolerant)]
public partial class PlainFileState : ISharedState
{
    [MemoryPackOrder(0)] public int Gold { get; set; }
}

/// <summary>
/// File storage keeps grains apart on case-insensitive file systems and enforces ETags from a
/// header, not from file timestamps.
/// </summary>
public class FileGrainStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "file-storage-tests", Guid.NewGuid().ToString("N"));
    private readonly FileGrainStorage _storage;

    public FileGrainStorageTests()
    {
        var serializer = new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<Serializer>();
        _storage = new FileGrainStorage(new FileGrainStorageOptions { RootDirectory = _root, UseOrleansSerializer = true },
            serializer, null, NullLogger<FileGrainStorage>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>The first state of every tutorial: serialized for the wire, no Orleans attributes.</summary>
    [Fact]
    public async Task StateWithoutOrleansAttributes_IsSavedWithTheMetaSerializerOnly()
    {
        var saved = new GrainState<EntityGrainState<PlainFileState>> { State = new() { UserState = new PlainFileState { Gold = 7 } } };
        await Assert.ThrowsAnyAsync<Exception>(() => _storage.WriteStateAsync("s", Id("plain"), saved));

        var storage = new FileGrainStorage(new FileGrainStorageOptions { RootDirectory = _root, UseOrleansSerializer = false },
            null, new MemoryPackMetaSerializer(), NullLogger<FileGrainStorage>.Instance);
        await storage.WriteStateAsync("s", Id("plain"), saved);
        var read = new GrainState<EntityGrainState<PlainFileState>>();
        await storage.ReadStateAsync("s", Id("plain"), read);
        Assert.Equal(7, read.State.UserState.Gold);
    }

    private static GrainId Id(string key) => GrainId.Create("test", key);

    [Fact]
    public async Task GrainIdsDifferingOnlyInCase_DoNotShareAFile()
    {
        var upper = new GrainState<string> { State = "upper" };
        var lower = new GrainState<string> { State = "lower" };
        await _storage.WriteStateAsync("s", Id("Alice"), upper);
        await _storage.WriteStateAsync("s", Id("alice"), lower);

        var readUpper = new GrainState<string>();
        var readLower = new GrainState<string>();
        await _storage.ReadStateAsync("s", Id("Alice"), readUpper);
        await _storage.ReadStateAsync("s", Id("alice"), readLower);
        Assert.Equal("upper", readUpper.State);
        Assert.Equal("lower", readLower.State);
    }

    [Fact]
    public async Task ETag_ConflictsAreDetected()
    {
        var first = new GrainState<string> { State = "one" };
        await _storage.WriteStateAsync("s", Id("bob"), first);

        // A second writer that never read the record.
        await Assert.ThrowsAsync<InconsistentStateException>(
            () => _storage.WriteStateAsync("s", Id("bob"), new GrainState<string> { State = "blind" }));

        // A writer holding an outdated ETag.
        var stale = new GrainState<string> { State = "stale", ETag = first.ETag };
        await _storage.WriteStateAsync("s", Id("bob"), first);   // advances the ETag
        await Assert.ThrowsAsync<InconsistentStateException>(() => _storage.WriteStateAsync("s", Id("bob"), stale));

        // A writer whose record was deleted underneath.
        var current = new GrainState<string>();
        await _storage.ReadStateAsync("s", Id("bob"), current);
        await _storage.ClearStateAsync("s", Id("bob"), new GrainState<string> { ETag = current.ETag });
        await Assert.ThrowsAsync<InconsistentStateException>(() => _storage.WriteStateAsync("s", Id("bob"), current));
    }

    /// <summary>What every storage provider of Orleans does: no record means a new state.</summary>
    [Fact]
    public async Task ClearedOrMissingRecord_LeavesANewState()
    {
        var cleared = new GrainState<List<int>> { State = new() { 1, 2 } };
        await _storage.WriteStateAsync("s", Id("dora"), cleared);
        await _storage.ClearStateAsync("s", Id("dora"), cleared);
        Assert.Empty(cleared.State);
        Assert.False(cleared.RecordExists);

        var missing = new GrainState<List<int>> { State = new() { 3 } };
        await _storage.ReadStateAsync("s", Id("nobody"), missing);
        Assert.Empty(missing.State);
    }

    [Fact]
    public async Task ConsecutiveWrites_GetDistinctETags()
    {
        var state = new GrainState<string> { State = "a" };
        await _storage.WriteStateAsync("s", Id("carol"), state);
        var first = state.ETag;
        await _storage.WriteStateAsync("s", Id("carol"), state);
        Assert.NotEqual(first, state.ETag);
    }

    [Fact]
    public void LongAndReservedNames_StaySafe()
    {
        var encoded = FileGrainStorage.EncodeName(new string('x', 400));
        Assert.True(encoded.Length < 200);
        Assert.Equal("con", FileGrainStorage.EncodeName("con"));   // the g- prefix is added on top
        Assert.DoesNotContain(FileGrainStorage.EncodeName("a/b\\c:..\0"), c => c is '/' or '\\' or ':' or '.' or '\0');
    }
}
