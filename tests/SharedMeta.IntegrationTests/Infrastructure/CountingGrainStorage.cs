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
    private readonly IGrainStorage _inner;

    public CountingGrainStorage(IGrainStorage inner) => _inner = inner;

    public static int WriteCount(GrainId grainId, string stateName)
        => Writes.TryGetValue((grainId, stateName), out var count) ? count : 0;

    /// <summary>Every read for a grain whose key contains <paramref name="keyFragment"/> throws
    /// <see cref="IOException"/> until <see cref="StopFailingReads"/>. Only a fresh activation reads,
    /// so deactivate the grain first.</summary>
    public static void FailReads(string keyFragment) => FailingReadKeys[keyFragment] = 0;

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
        return _inner.ReadStateAsync(stateName, grainId, grainState);
    }

    public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        await _inner.WriteStateAsync(stateName, grainId, grainState);
        Writes.AddOrUpdate((grainId, stateName), 1, (_, count) => count + 1);
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        => _inner.ClearStateAsync(stateName, grainId, grainState);
}
