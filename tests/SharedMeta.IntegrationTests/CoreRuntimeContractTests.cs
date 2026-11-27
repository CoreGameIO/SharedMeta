using SharedMeta.Core;
using SharedMeta.Core.Random;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Plain runtime contracts of SharedMeta.Core that need no cluster: broadcast-replay awaitable
/// validation and the deterministic PRNG's range arithmetic.
/// </summary>
public class CoreRuntimeContractTests
{
    // ── BroadcastValidator ──────────────────────────────────────────────────

    private static async Task FailingTask() { await Task.CompletedTask; throw new InvalidOperationException("task"); }
    private static async ValueTask FailingValueTask() { await Task.CompletedTask; throw new InvalidOperationException("vt"); }
    private static async ValueTask<int> FailingValueTaskOfT() { await Task.CompletedTask; throw new InvalidOperationException("vt-t"); }
    private static async Task<int> FailingTaskOfT() { await Task.CompletedTask; throw new InvalidOperationException("task-t"); }

    [Fact]
    public void EnsureSyncCompletion_FaultedAwaitable_Rethrows()
    {
        Assert.Equal("task", Assert.Throws<InvalidOperationException>(
            () => BroadcastValidator.EnsureSyncCompletion(FailingTask(), "S", "M")).Message);
        Assert.Equal("task-t", Assert.Throws<InvalidOperationException>(
            () => BroadcastValidator.EnsureSyncCompletion(FailingTaskOfT(), "S", "M")).Message);
        Assert.Equal("vt", Assert.Throws<InvalidOperationException>(
            () => BroadcastValidator.EnsureSyncCompletion(FailingValueTask(), "S", "M")).Message);
        Assert.Equal("vt-t", Assert.Throws<InvalidOperationException>(
            () => BroadcastValidator.EnsureSyncCompletion(FailingValueTaskOfT(), "S", "M")).Message);
    }

    [Fact]
    public void EnsureSyncCompletion_CompletedAndIncomplete_DoNotThrow()
    {
        BroadcastValidator.EnsureSyncCompletion(Task.CompletedTask, "S", "M");
        BroadcastValidator.EnsureSyncCompletion(default(ValueTask), "S", "M");
        BroadcastValidator.EnsureSyncCompletion(new ValueTask<int>(1), "S", "M");

        // Incomplete stays a logged error, not an exception — the body may still finish later.
        var pending = new TaskCompletionSource();
        BroadcastValidator.EnsureSyncCompletion(pending.Task, "S", "M");
        pending.SetResult();
    }

    // ── MetaRandom ──────────────────────────────────────────────────────────

    [Fact]
    public void NextMinMax_MatchesLegacyFormula_ForNarrowRanges()
    {
        var a = new MetaRandom(12345u);
        var b = new MetaRandom(12345u);
        (int min, int max)[] ranges = { (0, 1), (-5, 100), (10, 20), (-1000, -1), (int.MinValue, int.MinValue + 7), (0, int.MaxValue) };

        for (int i = 0; i < 2000; i++)
        {
            var (min, max) = ranges[i % ranges.Length];
            Assert.Equal(min + b.Next(max - min), a.Next(min, max));
        }
        Assert.Equal(b.ScrollId, a.ScrollId);
        Assert.Equal((b.S0, b.S1, b.S2, b.S3), (a.S0, a.S1, a.S2, a.S3));
    }

    [Theory]
    [InlineData(int.MinValue, int.MaxValue)]
    [InlineData(-10, int.MaxValue)]
    [InlineData(int.MinValue, 0)]
    [InlineData(int.MinValue, 1)]
    public void NextMinMax_WideRange_StaysInRange(int min, int max)
    {
        var r = new MetaRandom(7u);
        for (int i = 0; i < 2000; i++)
        {
            var v = r.Next(min, max);
            Assert.InRange(v, min, max - 1);
        }
        Assert.Equal(2000, r.ScrollId);
    }

    [Fact]
    public void Skip_Negative_Throws_AndLeavesStateUntouched()
    {
        var r = new MetaRandom(1u);
        var before = (r.S0, r.S1, r.S2, r.S3, r.ScrollId);
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Skip(-1));
        Assert.Equal(before, (r.S0, r.S1, r.S2, r.S3, r.ScrollId));
    }
}
