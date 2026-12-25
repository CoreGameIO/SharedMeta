using Orleans;
using Orleans.Core.Internal;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using SharedMeta.Test.Meta1.Server;
using SharedMeta.Test.Server;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A release is being rolled out, and an entity that belongs to one player is reached by others. Its
/// client version is the owner's: it moves on when the owner updates, or when the owner's version is
/// retired. Schema 2 of both states needs client 2.0 and cannot be read by 1.x, so a migration at the
/// wrong moment shuts the owner out of their own entity.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class EntityVersionOwnedTests
{
    private readonly TestClusterFixture _fixture;

    public EntityVersionOwnedTests(TestClusterFixture fixture) => _fixture = fixture;

    // ── The profile of an offline player: the entity id is the player id ────────

    [Fact(Timeout = 60_000)]
    public async Task Gift_FromAPlayerOnANewerBuild_LeavesTheProfileOnItsOwnersVersion()
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");

        var sender = Id("sender-");
        await using var client = await ConnectAsync(sender, "2.0.0");
        var branch = await (await OpenProfileAsync(client, sender)).AskConfigBranchAsync(owner);

        Assert.Equal("1.0", branch);
        Assert.Equal(1, await ProfileSchemaAsync(owner));
        await PlayAsync(owner, "1.0.0");
    }

    [Fact(Timeout = 60_000)]
    public async Task LookAtTheProfile_FromANewerBuild_DoesNotMigrateIt()
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");

        await using var stranger = await ConnectAsync(Id("stranger-"), "2.0.0");
        Assert.Equal(1, await new ServiceConfigMigrationServiceQueryApi(stranger.Connection, stranger.Serializer).EntityApi(owner).GetValueAsync());

        Assert.Equal(1, await ProfileSchemaAsync(owner));
        await PlayAsync(owner, "1.0.0");
    }

    [Fact(Timeout = 60_000)]
    public async Task ServerCall_AfterAVisitorOnANewerBuildLeftLast_RunsUnderTheOwnersVersion()
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "0.5.0");
        await PlayAsync(Id("visitor-"), "1.3.0", owner);

        Assert.Equal("0.5", await ProfileApi(owner).GetConfigBranchAsync());
        Assert.Equal(0, await ProfileSchemaAsync(owner));
    }

    /// <summary>The player updated and logged in, but has not opened this entity yet.</summary>
    [Fact(Timeout = 60_000)]
    public async Task Gift_AfterTheOwnerUpdated_RunsUnderTheNewVersion()
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");
        await using (await ConnectAsync(owner, "2.0.0")) { }

        Assert.Equal("2.0", await ProfileApi(Id("sender-")).AskConfigBranchAsync(owner));
        Assert.Equal(2, await ProfileSchemaAsync(owner));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gift_ToAPlayerWhoseVersionIsRetired_MigratesToTheServersVersion(bool reachedWhileAllowed)
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");
        // The activation has the owner's version from this call.
        if (reachedWhileAllowed) Assert.Equal("1.0", await ProfileApi(owner).GetConfigBranchAsync());

        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");

        Assert.Equal("2.0", await ProfileApi(owner).GetConfigBranchAsync());
        Assert.Equal(2, await ProfileSchemaAsync(owner));
        await PlayAsync(owner, "2.0.0");
    }

    /// <summary>
    /// The silo has not heard of 2.0 yet: neither its config nor the new current version. The owner
    /// already plays it, so the server's old version must not take over.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerCall_WhenThisSiloIsBehindTheOwnersVersion_FailsInsteadOfFallingBack()
    {
        var owner = Id("owner-");
        await using (await ConnectAsync(owner, "2.0.0")) { }

        TestServiceConfigMigrationConfigProvider.Missing = new MetaConfigVersion(2, 0, 0);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => ProfileApi(owner).GetConfigBranchAsync());
        }
        finally { TestServiceConfigMigrationConfigProvider.Missing = null; }

        Assert.Equal("2.0", await ProfileApi(owner).GetConfigBranchAsync());
    }

    // ── The land of a player, with an id of its own ─────────────────────────────

    [Fact(Timeout = 60_000)]
    public async Task Visit_FromANewerBuild_LeavesTheLandOnItsOwnersVersion()
    {
        var (owner, land) = await SettleAsync("1.0.0");

        await using (var friend = await ConnectAsync(Id("friend-"), "2.0.0"))
        {
            Assert.Equal("1.0", await (await OpenLandAsync(friend, land)).HelpHarvestAsync());
            Assert.Equal(1, friend.CreateResolver().GetState<HomesteadState>(land).Schema);
            Assert.Empty(friend.DetectedIssues);
        }

        await using var home = await ConnectAsync(owner, "1.0.0");
        Assert.Equal("1.0", await (await OpenLandAsync(home, land)).HelpHarvestAsync());
    }

    [Fact(Timeout = 60_000)]
    public async Task ServerCall_ForTheLandOfAnOfflinePlayer_RunsUnderTheOwnersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var (_, land) = await SettleAsync("1.0.0");

        Assert.Equal("1.0", await _fixture.GrainFactory.GetServerApi<IHomesteadService>(land).HelpHarvestAsync());
        Assert.Equal(1, await LandSchemaAsync(land));
    }

    /// <summary>
    /// A friend is on the land under the owner's old version when the owner comes back updated. The
    /// owner gets the new version at once, not after the friend has left; the friend reloads and stays.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerComesBackUpdated_WhileAFriendIsThere_TheLandMovesToTheNewVersion()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var friend = await ConnectAsync(Id("friend-"), "2.0.0");
        var visit = await OpenLandAsync(friend, land);
        Assert.Equal("1.0", await visit.HelpHarvestAsync());

        await using var home = await ConnectAsync(owner, "2.0.0");
        Assert.Equal("2.0", await (await OpenLandAsync(home, land)).HelpHarvestAsync());
        Assert.Equal(2, home.CreateResolver().GetState<HomesteadState>(land).Schema);

        await WaitUntilAsync(() => StateOrNull(friend, land)?.Schema == 2);
        Assert.Equal("2.0", await RetryAsync(async () => await (await OpenLandAsync(friend, land)).HelpHarvestAsync()));
    }

    /// <summary>
    /// The same while the store does not answer. The owner's first attempt fails; the next one finds the
    /// land migrated once, with nothing lost, and the friend is not left with the old state.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerComesBackUpdated_WhileTheStoreIsDown_TheNextAttemptSucceeds()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var friend = await ConnectAsync(Id("friend-"), "2.0.0");
        await (await OpenLandAsync(friend, land)).HelpHarvestAsync();
        await using var home = await ConnectAsync(owner, "2.0.0");

        CountingGrainStorage.FailWrites(Land(land).GetGrainId(), times: 1);
        await Assert.ThrowsAnyAsync<Exception>(() => OpenLandAsync(home, land));

        Assert.Equal("2.0", await (await OpenLandAsync(home, land)).HelpHarvestAsync());
        await WaitUntilAsync(() => StateOrNull(friend, land) is { Schema: 2, Harvest: 2 });
        await Land(land).Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
        Assert.Equal(2, await LandSchemaAsync(land));
    }

    /// <summary>The friend's build cannot read what the owner has updated to: only the friend has to update.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerComesBackUpdated_WhileAFriendOnTheOldBuildIsThere_TheFriendIsToldToUpdate()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var friend = await ConnectAsync(Id("friend-"), "1.0.0");
        await OpenLandAsync(friend, land);

        await using var home = await ConnectAsync(owner, "2.0.0");
        Assert.Equal("2.0", await (await OpenLandAsync(home, land)).HelpHarvestAsync());

        await WaitUntilAsync(() => !friend.MetaClient.Dispatcher.IsSubscribed(land));
        await Assert.ThrowsAsync<IncompatibleFeatureException>(() => OpenLandAsync(friend, land));
    }

    /// <summary>The same when the owner's client resumes its subscription instead of opening the land anew.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerResumesUpdated_WhileAFriendIsThere_GetsTheMigratedState()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var friend = await ConnectAsync(Id("friend-"), "2.0.0");
        await OpenLandAsync(friend, land);
        await using (await ConnectAsync(owner, "2.0.0")) { }

        var grain = Land(land);
        var session = _fixture.GrainFactory.GetGrain<ISessionManagerReference>(owner);
        var sequence = (await grain.SubscribeAsync(Id("probe-"), session, "2.0.0")).CurrentSequenceNumber;
        var resumed = await grain.ReclaimSubscriptionAsync(owner, session, sequence, "2.0.0");

        Assert.Equal(SubscriptionStatus.Refreshed, resumed.Status);
        Assert.Equal(2, _fixture.Serializer.Unpack<HomesteadState>(resumed.StateBytes!)!.Schema);
        Assert.Equal(new MetaConfigVersion(2, 0), Assert.Single(resumed.ConfigVersions!).Version);
    }

    /// <summary>
    /// A land was set up for a player who has not logged in yet. Which client they will come with is
    /// not known: it is the one distributed now, not that of the first visitor.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("1.0.0", "1.0")]
    [InlineData("2.0.0", "2.0")]
    public async Task Visit_ToAPlayerWhoHasNeverLoggedIn_RunsUnderTheServersVersion(string serverVersion, string branch)
    {
        using var current = _fixture.UseCurrentClientVersion(serverVersion);
        var (owner, land) = (Id("owner-"), Id("land-"));
        await _fixture.GrainFactory.GetServerApi<IHomesteadService>(land).ClaimAsync(owner);

        await using (var friend = await ConnectAsync(Id("friend-"), "2.0.0"))
            Assert.Equal(branch, await (await OpenLandAsync(friend, land)).HelpHarvestAsync());

        await using var home = await ConnectAsync(owner, serverVersion);
        Assert.Equal(branch, await (await OpenLandAsync(home, land)).HelpHarvestAsync());
    }

    /// <summary>
    /// The player is on the land with an old phone, and goes on with an updated tablet. The land follows
    /// the tablet, and the phone is asked to update instead of being let in to a state it cannot read.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerWithTwoDevices_TheUpdatedOneTakesTheLand_AndTheOldOneIsAskedToUpdate()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var phone = await ConnectAsync(owner, "1.0.0");
        await (await OpenLandAsync(phone, land)).HelpHarvestAsync();

        await using var tablet = await ConnectAsync(owner, "2.0.0");
        Assert.Equal("2.0", await (await OpenLandAsync(tablet, land)).HelpHarvestAsync());

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(owner, "1.0.0"));
        Assert.Contains("upgrade your app", refused.Message);
        // The attempt did not disturb the tablet, and nothing done on the phone is lost.
        Assert.Equal("2.0", await (await OpenLandAsync(tablet, land)).HelpHarvestAsync());
        Assert.Equal(3, tablet.CreateResolver().GetState<HomesteadState>(land).Harvest);
    }

    /// <summary>
    /// The minimum was raised while the owner was playing. A friend has opened the land under the server's
    /// version; the owner, still connected with the retired build, must not take it back to that build.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerStillOnlineWithARetiredBuild_TheLandRunsUnderTheServersVersion(bool friendIsThere)
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var home = await ConnectAsync(owner, "1.0.0");
        using var current = _fixture.UseCurrentClientVersion("1.5.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");
        await using var friend = await ConnectAsync(Id("friend-"), "1.5.0");
        if (friendIsThere) Assert.Equal("1.5", await (await OpenLandAsync(friend, land)).HelpHarvestAsync());

        Assert.Equal("1.5", await (await OpenLandAsync(home, land)).HelpHarvestAsync());

        if (friendIsThere) Assert.True(friend.MetaClient.Dispatcher.IsSubscribed(land));
    }

    /// <summary>The same when the new version cannot be read by the retired build: the owner is asked to update.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OwnerStillOnlineWithARetiredBuild_ThatCannotReadTheNewState_IsAskedToUpdate()
    {
        var (owner, land) = await SettleAsync("1.0.0");
        await using var home = await ConnectAsync(owner, "1.0.0");
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("2.0.0");

        await Assert.ThrowsAsync<IncompatibleFeatureException>(() => OpenLandAsync(home, land));

        Assert.Equal(2, await LandSchemaAsync(land));
        await using var updated = await ConnectAsync(owner, "2.0.0");
        Assert.Equal("2.0", await (await OpenLandAsync(updated, land)).HelpHarvestAsync());
    }

    // ── A method that needs the new schema ──────────────────────────────────────

    [Fact(Timeout = 60_000)]
    public async Task NewFeature_OnThePlayerWhoHasNotUpdated_IsRefusedAndChangesNothing()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");
        var sender = Id("sender-");
        await using var client = await ConnectAsync(sender, "2.0.0");
        var svc = await OpenProfileAsync(client, sender);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => svc.UseNewFeatureOfAsync(owner));

        Assert.Contains("needs state schema 2", ex.Message);
        Assert.Equal(1, await ProfileSchemaAsync(owner));
        await PlayAsync(owner, "1.0.0");
    }

    [Fact(Timeout = 60_000)]
    public async Task NewFeature_OnThePlayerWhoHasUpdated_Runs()
    {
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");
        await using (await ConnectAsync(owner, "2.0.0")) { }

        Assert.Equal(2, await ProfileApi(Id("sender-")).UseNewFeatureOfAsync(owner));
    }

    /// <summary>An administrator repairs something with a method of the new release. The player has to update then.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewFeature_ForcedOnThePlayerWhoHasNotUpdated_MigratesAndAsksThemToUpdate(bool online)
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var owner = Id("owner-");
        await PlayAsync(owner, "1.0.0");
        await using (var client = await ConnectAsync(owner, "1.0.0"))
        {
            if (online) await OpenProfileAsync(client, owner);

            Assert.Equal(2, await _fixture.GrainFactory.GetServerApi<IServiceConfigMigrationService>(owner, allowForcedMigration: true).UseNewFeatureAsync());

            Assert.Equal(2, await ProfileSchemaAsync(owner));
            await WaitUntilAsync(() => !client.MetaClient.Dispatcher.IsSubscribed(owner));
            await Assert.ThrowsAsync<IncompatibleFeatureException>(() => OpenProfileAsync(client, owner));
        }
        // Nobody can play it under 1.0 any more.
        Assert.Equal("2.0", await ProfileApi(owner).GetConfigBranchAsync());
        await PlayAsync(owner, "2.0.0");
    }

    /// <summary>
    /// An administrator uses a method of the new release on the stall of an offline player, while a visitor
    /// on a retired build is there. The method runs under the release it came with.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NewFeature_Forced_WhileOnlyARetiredVisitorIsThere_RunsUnderTheServersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var (owner, visitor, stall) = (Id("owner-"), Id("visitor-"), Id("stall-"));
        await using (await ConnectAsync(owner, "1.5.0")) { }
        await _fixture.GrainFactory.GetServerApi<IMarketStallService>(stall, "1.5.0").ClaimAsync(owner);
        await _fixture.GrainFactory.GetGrain<IEntityGrain<MarketStallState>>(stall)
            .SubscribeAsync(visitor, _fixture.GrainFactory.GetGrain<ISessionManagerReference>(visitor), "1.0.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");

        Assert.Equal("2.0", await _fixture.GrainFactory.GetServerApi<IMarketStallService>(stall, allowForcedMigration: true).AuditAsync());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static string Id(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private async Task<TestClientSetup> ConnectAsync(string playerId, string version)
    {
        var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), playerId, clientAppVersion: version);
        client.MetaClient.Resolver.RegisterConfigProvider(
            new VersionEchoConfigProvider<ServiceConfigMigrationConfig>(v => new ServiceConfigMigrationConfig { Major = v.Major, Minor = v.Minor }));
        await client.ConnectAsync();
        return client;
    }

    private static Task<ServiceConfigMigrationServiceApiClient> OpenProfileAsync(TestClientSetup client, string playerId)
        => client.CreateResolver().GetServiceAsync<ServiceConfigMigrationServiceApiClient>(playerId);

    private static Task<HomesteadServiceApiClient> OpenLandAsync(TestClientSetup client, string land)
        => client.CreateResolver().GetServiceAsync<HomesteadServiceApiClient>(land);

    private IEntityGrain<ServiceConfigMigrationState> Profile(string id) => _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigMigrationState>>(id);
    private IEntityGrain<HomesteadState> Land(string id) => _fixture.GrainFactory.GetGrain<IEntityGrain<HomesteadState>>(id);

    private ServiceConfigMigrationServiceServerApi ProfileApi(string id) => _fixture.GrainFactory.GetServerApi<IServiceConfigMigrationService>(id);

    /// <summary>The player logs in, opens the profile (their own by default) and leaves. Fails when it is refused.</summary>
    private async Task PlayAsync(string playerId, string version, string? profile = null)
    {
        await using (var client = await ConnectAsync(playerId, version)) await OpenProfileAsync(client, profile ?? playerId);
        await Profile(profile ?? playerId).UnsubscribeAsync(playerId);
    }

    /// <summary>A player with a land of their own, both offline afterwards.</summary>
    private async Task<(string Owner, string Land)> SettleAsync(string version)
    {
        var (owner, land) = (Id("owner-"), Id("land-"));
        await using (var client = await ConnectAsync(owner, version))
            await (await OpenLandAsync(client, land)).ClaimAsync(owner);
        await Land(land).UnsubscribeAsync(owner);
        return (owner, land);
    }

    private async Task<int> ProfileSchemaAsync(string id)
        => _fixture.Serializer.Unpack<ServiceConfigMigrationState>((await Profile(id).GetEntityStateAsync())!)!.Value;

    private async Task<int> LandSchemaAsync(string id)
        => _fixture.Serializer.Unpack<HomesteadState>((await Land(id).GetEntityStateAsync())!)!.Schema;

    // The entity is dropped and opened again while its subscription moves.
    private static HomesteadState? StateOrNull(TestClientSetup client, string land)
    {
        try { return client.CreateResolver().GetState<HomesteadState>(land); }
        catch (InvalidOperationException) { return null; }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(20);
        }
    }

    // A call sent while the client reopens the entity is refused.
    private static async Task<T> RetryAsync<T>(Func<Task<T>> call)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await call(); }
            catch (InvalidOperationException) when (attempt < 50) { await Task.Delay(50); }
        }
    }
}
