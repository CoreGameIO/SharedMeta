using SharedMeta.Core;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class EntityConfigSetTests
{
    private sealed class Config { }

    private static readonly List<ConfigVersionEntry> Executed = new() { ConfigVersionEntry.For(typeof(Config), new MetaConfigVersion(2, 0)) };

    /// <summary>
    /// The entity runs under another version by now. A response asks for its config while the subscription
    /// is refreshed on another thread, which asks the set for its versions and holds what the fetch needs.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFetch_DoesNotKeepOthersFromTheSet(bool fromReplay)
    {
        EntityConfigSet set = null!;
        var askedMeanwhile = false;
        var fetched = new Config();
        set = new EntityConfigSet(new[] { new ResolvedConfig(typeof(Config), new MetaConfigVersion(1, 0), new Config()) },
            (_, _) =>
            {
                askedMeanwhile = Task.Run(() => set.Matches(Executed)).Wait(TimeSpan.FromSeconds(2));
                return Task.FromResult<object?>(fetched);
            });

        if (fromReplay) set.ForExecuted(Executed);
        else await (set.Prefetch(Executed) ?? Task.CompletedTask);

        Assert.True(askedMeanwhile);
        Assert.Same(fetched, Assert.Single(set.ForExecuted(Executed)));
    }

    [Fact]
    public async Task AFailedFetch_IsTriedAgain()
    {
        var attempts = 0;
        var set = new EntityConfigSet(new[] { new ResolvedConfig(typeof(Config), new MetaConfigVersion(1, 0), new Config()) },
            (_, _) => ++attempts == 1 ? throw new InvalidOperationException("offline") : Task.FromResult<object?>(new Config()));

        await set.Prefetch(Executed)!;
        await set.Prefetch(Executed)!;

        Assert.Equal(2, attempts);
        Assert.Null(set.Prefetch(Executed));
    }
}
