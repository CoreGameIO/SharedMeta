using System.Reflection;
using Microsoft.Extensions.Logging;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Which client versions the connect gate lets through.</summary>
public class ClientVersionPolicyTests
{
    [Theory]
    [InlineData("1.2.0", null, "1.1.9", false)]
    [InlineData("1.2.0", null, "1.2.0", true)]
    [InlineData("1.2", null, "1.1.9", false)]
    [InlineData(null, "2.3.4", "2.3.4", true)]
    [InlineData(null, "2.3.4", "2.3.5", false)]
    [InlineData(null, "2.3.4", "2.2.9", true)]
    [InlineData(null, "2.3.*", "2.3.99", true)]
    [InlineData(null, "2.3.*", "2.4.0", false)]
    [InlineData(null, "2.3.x", "2.3.99", true)]
    [InlineData(null, "2.3.x", "2.4.0", false)]
    [InlineData(null, "2.3", "2.3.99", true)]
    [InlineData(null, "2.3", "2.4.0", false)]
    [InlineData(null, "2.*", "2.99.99", true)]
    [InlineData(null, "2.*", "3.0.0", false)]
    [InlineData(null, "2.x", "3.0.0", false)]
    [InlineData(null, "2.x.*", "3.0.0", false)]
    [InlineData(null, "2.X", "3.0.0", false)]
    // The server's own version bounds nobody.
    [InlineData("1.1.0", "2.0.*", "1.1.0", true)]
    public async Task Bounds(string? min, string? max, string client, bool allowed)
    {
        var policy = new ClientVersionPolicy("2.0.0", min, max);
        Assert.Equal(allowed, (await policy.ValidateAsync(client)).IsAllowed);
    }

    /// <summary>A retired version protects no entity from a migration.</summary>
    [Theory]
    [InlineData("1.2.0", "1.1.9", true)]
    [InlineData("1.2.0", "1.2.0", false)]
    [InlineData("1.2.5", "1.2.4", true)]
    // The player's record can be from before the patch was kept.
    [InlineData("1.2.5", "1.2", false)]
    [InlineData("1.2.5", "1.1", true)]
    [InlineData(null, "0.1.0", false)]
    [InlineData("1.2.0", "dev", false)]
    [InlineData("1.2.0", null, false)]
    public async Task IsRetired(string? min, string? client, bool retired)
        => Assert.Equal(retired, await new ClientVersionPolicy("2.0.0", min).IsRetiredAsync(client));

    [Fact]
    public async Task IsRetired_FollowsTheStoredMinimum()
        => Assert.True(await new ClientVersionPolicy("2.0.0", grainFactory: StoredPolicy.Factory(min: "1.2.0", max: null)).IsRetiredAsync("1.1.0"));

    [Fact]
    public async Task UnreadableOverride_LeavesTheStaticBoundInForce()
    {
        var policy = new ClientVersionPolicy("2.0.0", "1.2.0", "2.0.*", StoredPolicy.Factory(min: "2,0", max: "latest"));

        var tooOld = await policy.ValidateAsync("1.1.0");
        Assert.False(tooOld.IsAllowed);
        Assert.Equal(("1.2.0", "2.0.*"), (tooOld.MinClientVersion, tooOld.MaxClientVersion));
        Assert.False((await policy.ValidateAsync("2.1.0")).IsAllowed);
        Assert.True((await policy.ValidateAsync("1.2.0")).IsAllowed);
    }

    // The bound stays in force, but not the way it is written.
    [Theory]
    [InlineData(null, "2.3.o", "2.3.2147483647")]
    [InlineData(null, "2.*.1", "2.2147483647.2147483647")]
    [InlineData("1.2.o", null, "1.2.0")]
    [InlineData("2,0", null, "ignored")]
    [InlineData("1.2.0", "2.*", null)]
    public void MistypedBound_IsLogged(string? min, string? max, string? expected)
    {
        var log = new LogLines();
        _ = new ClientVersionPolicy("2.0.0", min, max, logger: log);
        if (expected == null) Assert.Empty(log.Lines);
        else Assert.Contains(expected, Assert.Single(log.Lines));
    }

    private sealed class LogLines : ILogger<ClientVersionPolicy>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    /// <summary>A policy grain with values stored before the setters checked them.</summary>
    private class StoredPolicy : DispatchProxy
    {
        private object? _result;

        public static IGrainFactory Factory(string? min, string? max)
            => Proxy<IGrainFactory>(Proxy<IVersionPolicyGrain>(new Stored(min, max)));

        private sealed record Stored(string? Min, string? Max);

        private static T Proxy<T>(object result) where T : class
        {
            var proxy = Create<T, StoredPolicy>();
            ((StoredPolicy)(object)proxy)._result = result;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _result is Stored stored
            ? Task.FromResult(method!.Name.Contains("Min", StringComparison.Ordinal) ? stored.Min : stored.Max)
            : _result;
    }
}
