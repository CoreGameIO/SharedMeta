using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Auth;
using SharedMeta.IntegrationTests.Infrastructure;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>A storage error during an account operation leaves nothing that a retry cannot repair.</summary>
[Collection(TestClusterCollection.Name)]
public class AuthStorageFailureTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    private readonly IGrainFactory _grains;
    private readonly string _device = "auth-fail-" + Guid.NewGuid().ToString("N");
    private readonly string _platformKey = "steam:auth-fail-" + Guid.NewGuid().ToString("N");

    public AuthStorageFailureTests(TestClusterFixture fixture) => _grains = fixture.GrainFactory;

    private IAuthGrain Device => _grains.GetGrain<IAuthGrain>(_device);
    private IAuthGrain Platform => _grains.GetGrain<IAuthGrain>(_platformKey);
    private IAuthIndexGrain Index(string playerId) => _grains.GetGrain<IAuthIndexGrain>(playerId);
    private IRefreshTokenGrain Tokens(string playerId) => _grains.GetGrain<IRefreshTokenGrain>(playerId);

    private static async Task FailOnceAsync(IGrain grain, string stateName, Func<Task> call, bool stored = false)
    {
        CountingGrainStorage.FailWrites(grain.GetGrainId(), times: 1, stateName: stateName, stored: stored);
        try { await Assert.ThrowsAnyAsync<Exception>(call); }
        finally { CountingGrainStorage.StopFailingWrites(grain.GetGrainId()); }
    }

    private static async Task RestartAsync(IGrain grain)
    {
        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
    }

    [Fact(Timeout = 30_000)]
    public async Task FirstLogin_ThatWasNotStored_GivesAnIdThatIsStoredOnTheNextOne()
    {
        await FailOnceAsync(Device, "auth", () => Device.LoginAsync());
        Assert.Null(await Device.GetPlayerIdAsync());

        var playerId = (await Device.LoginAsync()).PlayerId;
        await RestartAsync(Device);

        Assert.Equal(playerId, (await Device.LoginAsync()).PlayerId);
        Assert.True(await Index(playerId).HasKeysAsync());
    }

    /// <summary>The store took the write and the answer was lost, as with a timeout.</summary>
    [Fact(Timeout = 30_000)]
    public async Task FirstLogin_ThatWasStoredAfterAll_KeepsItsPlayer()
    {
        await FailOnceAsync(Device, "auth", () => Device.LoginAsync(), stored: true);

        var playerId = await Device.GetPlayerIdAsync();

        Assert.NotNull(playerId);
        Assert.Equal(playerId, (await Device.LoginAsync()).PlayerId);
    }

    [Fact(Timeout = 30_000)]
    public async Task Login_AddsAKeyThatIsMissingFromTheIndex()
    {
        var playerId = (await Device.LoginAsync()).PlayerId;
        await Index(playerId).RemoveKeyAsync(_device);

        await Device.LoginAsync();

        Assert.Equal(new[] { _device }, await Index(playerId).GetKeysAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task Link_WhoseIndexWriteFailed_IsCompletedByARetry()
    {
        var playerId = (await Device.LoginAsync()).PlayerId;
        await FailOnceAsync(Index(playerId), "authIndex", () => Platform.LinkAsync(playerId));

        Assert.True((await Platform.LinkAsync(playerId)).Success);
        await RestartAsync(Index(playerId));

        Assert.Contains(_platformKey, await Index(playerId).GetKeysAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task Link_ThatWasNotStored_LeavesTheKeyFree()
    {
        var playerId = (await Device.LoginAsync()).PlayerId;

        await FailOnceAsync(Platform, "auth", () => Platform.LinkAsync(playerId));

        Assert.Null(await Platform.GetPlayerIdAsync());
    }

    public static TheoryData<bool, string> UnlinkWrites => new()
    {
        { false, "refreshTokens" }, { false, "authIndex" }, { false, "auth" },
        { true, "refreshTokens" }, { true, "authIndex" }, { true, "auth" },
    };

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(UnlinkWrites))]
    public async Task Unlink_ThatFailedAnywhere_IsCompletedByARetry(bool force, string failing)
    {
        var playerId = (await Device.LoginAsync()).PlayerId;
        await Platform.LinkAsync(playerId);
        var token = await Tokens(playerId).IssueAsync(_platformKey, Lifetime);
        IGrain grain = failing switch { "auth" => Platform, "authIndex" => Index(playerId), _ => Tokens(playerId) };

        await FailOnceAsync(grain, failing, () => UnlinkAsync(playerId, force));
        // Whatever the index still lists must work: it is what the last-key check counts.
        foreach (var key in await Index(playerId).GetKeysAsync())
            Assert.Equal(playerId, await _grains.GetGrain<IAuthGrain>(key).GetPlayerIdAsync());

        await UnlinkAsync(playerId, force);
        await RestartAsync(Platform);
        await RestartAsync(Index(playerId));
        await RestartAsync(Tokens(playerId));
        Assert.Null(await Platform.GetPlayerIdAsync());
        Assert.Equal(new[] { _device }, await Index(playerId).GetKeysAsync());
        Assert.Equal(RefreshOutcome.Invalid, (await Tokens(playerId).RotateAsync(token, Lifetime)).Outcome);
    }

    private Task UnlinkAsync(string playerId, bool force)
        => force ? Platform.ForceUnlinkAsync() : Platform.UnlinkAsync(playerId);

    [Fact(Timeout = 30_000)]
    public async Task Refresh_ThatWasNotStored_CanBeRepeated()
    {
        var tokens = Tokens("auth-fail-" + Guid.NewGuid().ToString("N"));
        var token = await tokens.IssueAsync(_device, Lifetime);

        await FailOnceAsync(tokens, "refreshTokens", () => tokens.RotateAsync(token, Lifetime));

        Assert.Equal(RefreshOutcome.Valid, (await tokens.RotateAsync(token, Lifetime)).Outcome);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("family")]
    [InlineData("key")]
    [InlineData("all")]
    public async Task Revoke_ThatWasNotStored_CanBeRepeated(string what)
    {
        var tokens = Tokens("auth-fail-" + Guid.NewGuid().ToString("N"));
        var token = await tokens.IssueAsync(_device, Lifetime);
        Task RevokeAsync() => what switch
        {
            "family" => tokens.RevokeFamilyAsync(token.Split('.')[^2]),
            "key" => tokens.RevokeByAuthKeyAsync(_device),
            _ => tokens.RevokeAllAsync(),
        };

        await FailOnceAsync(tokens, "refreshTokens", RevokeAsync);
        await RevokeAsync();
        await RestartAsync(tokens);

        Assert.Equal(RefreshOutcome.Invalid, (await tokens.RotateAsync(token, Lifetime)).Outcome);
    }
}
