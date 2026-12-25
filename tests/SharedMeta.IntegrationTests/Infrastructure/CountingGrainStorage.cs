using System.Collections.Concurrent;
using Orleans.Runtime;
using Orleans.Storage;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>
/// Pass-through over the silo's memory store that counts writes per grain, so a test can tell
/// whether a call wrote the entity's state. It can also fail reads for chosen grains, which makes
/// their next activation throw — a storage outage as the server sees it.
/// </summary>
public sealed class CountingGrainStorage : IGrainStorage
{
    private static readonly ConcurrentDictionary<(GrainId, string), int> Writes = new();
    private static readonly ConcurrentDictionary<string, byte> FailingReadKeys = new();
    private static readonly ConcurrentDictionary<GrainId, WriteFailure> FailingWrites = new();
    private static readonly ConcurrentDictionary<GrainId, byte> ConflictingWrites = new();
    private readonly IGrainStorage _inner;

    private sealed class WriteFailure
    {
        public int Skip;
        public int Remaining;
        public string StateName = "entity";
        public bool Stored;
    }

    public CountingGrainStorage(IGrainStorage inner) => _inner = inner;

    public static int WriteCount(GrainId grainId, string stateName)
        => Writes.TryGetValue((grainId, stateName), out var count) ? count : 0;

    /// <summary>Every read for a grain whose key contains <paramref name="keyFragment"/> throws
    /// <see cref="IOException"/> until <see cref="StopFailingReads"/>. Only a fresh activation reads,
    /// so deactivate the grain first.</summary>
    public static void FailReads(string keyFragment) => FailingReadKeys[keyFragment] = 0;

    /// <summary>
    /// The grain's writes of that state throw <see cref="IOException"/>: after <paramref name="skip"/>
    /// successful ones, <paramref name="times"/> in a row, or until <see cref="StopFailingWrites"/>.
    /// With <paramref name="stored"/> the store takes the write and only the answer is lost.
    /// Deactivate the grain while they fail and it comes back as after a crash before the write.
    /// </summary>
    public static void FailWrites(GrainId grainId, int skip = 0, int times = int.MaxValue, string stateName = "entity", bool stored = false)
        => FailingWrites[grainId] = new WriteFailure { Skip = skip, Remaining = times, StateName = stateName, Stored = stored };

    /// <summary>
    /// The grain's entity state writes fail as if someone else had written the record: with a conflict,
    /// until an activation reads it again.
    /// </summary>
    public static void ConflictUntilReload(GrainId grainId) => ConflictingWrites[grainId] = 0;

    public static void StopFailingWrites(GrainId grainId) => FailingWrites.TryRemove(grainId, out _);

    public static void StopFailingReads(string keyFragment) => FailingReadKeys.TryRemove(keyFragment, out _);

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (!FailingReadKeys.IsEmpty)
        {
            var key = grainId.Key.ToString();
            foreach (var fragment in FailingReadKeys.Keys)
            {
                if (key != null && key.Contains(fragment, StringComparison.Ordinal))
                    return Task.FromException(new IOException($"Injected storage read failure for {grainId} ({stateName})"));
            }
        }
        if (stateName == "entity") ConflictingWrites.TryRemove(grainId, out _);
        return _inner.ReadStateAsync(stateName, grainId, grainState);
    }

    public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (FailingWrites.TryGetValue(grainId, out var failure) && failure.StateName == stateName)
        {
            // A grain writes one state at a time.
            if (failure.Skip > 0) failure.Skip--;
            else if (failure.Remaining > 0)
            {
                failure.Remaining--;
                if (failure.Stored) await _inner.WriteStateAsync(stateName, grainId, grainState);
                throw new IOException($"Injected storage write failure for {grainId}");
            }
        }
        if (stateName == "entity" && ConflictingWrites.ContainsKey(grainId))
            throw new InconsistentStateException($"Injected write conflict for {grainId}", "stored", grainState.ETag);
        await _inner.WriteStateAsync(stateName, grainId, grainState);
        Writes.AddOrUpdate((grainId, stateName), 1, (_, count) => count + 1);
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        => _inner.ClearStateAsync(stateName, grainId, grainState);
}
