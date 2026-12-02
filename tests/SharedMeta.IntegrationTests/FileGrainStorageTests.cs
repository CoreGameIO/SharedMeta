using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Storage;
using SharedMeta.Server.Core.Storage;
using Xunit;

namespace SharedMeta.IntegrationTests;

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
