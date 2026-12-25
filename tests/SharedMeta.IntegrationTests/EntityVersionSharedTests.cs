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
using SharedMeta.Test.Meta1.Generated;
using SharedMeta.Test.Meta1.Server;
using SharedMeta.Test.Server;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A release is being rolled out, and a clan has members on both builds. The clan waits for the members
/// who are online on an allowed old build, and moves on as soon as nobody holds it. Schema 2 needs client
/// 2.0 and cannot be read by 1.x.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class EntityVersionSharedTests
{
    private readonly TestClusterFixture _fixture;

    public EntityVersionSharedTests(TestClusterFixture fixture) => _fixture = fixture;

    // ── Somebody is there ───────────────────────────────────────────────────────

    [Fact(Timeout = 60_000)]
    public async Task UpdatedMemberJoins_WhileAnOldOneIsOnline_TheClanStays()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var old = await ConnectAsync("1.0.0");
        var oldApi = await OpenAsync(old, clan);
        await using var updated = await ConnectAsync("2.0.0");
        var updatedApi = await OpenAsync(updated, clan);

        Assert.Equal("1.0", await updatedApi.PostAsync());
        Assert.Equal("1.0", await oldApi.PostAsync());
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>A clan that always has somebody online: it must not wait for the moment when all have left.</summary>
    [Fact(Timeout = 60_000)]
    public async Task LastOldMemberLeaves_TheClanMovesOnForThoseOnline_AndTheOldOneIsToldToUpdate()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var old = await ConnectAsync("1.0.0");
        await OpenAsync(old, clan);
        await using var first = await ConnectAsync("2.0.0");
        await using var second = await ConnectAsync("2.0.0");
        await OpenAsync(first, clan);
        await OpenAsync(second, clan);

        await old.DisposeAsync();

        await WaitUntilAsync(() => StateOrNull(first, clan)?.Schema == 2 && StateOrNull(second, clan)?.Schema == 2);
        Assert.Equal("2.0", await RetryAsync(async () => await (await OpenAsync(first, clan)).PostAsync()));
        await WaitUntilAsync(() => StateOrNull(second, clan)?.Posts == 1);

        await using var back = await ConnectAsync("1.0.0", old.PlayerId);
        var refused = await Assert.ThrowsAsync<IncompatibleFeatureException>(() => OpenAsync(back, clan));
        Assert.Contains("Update the client", refused.Requirement.Reason);
    }

    /// <summary>
    /// The store does not answer at the moment the clan moves on. Those online go on with the new state,
    /// and it is stored as soon as the store is back.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task LastOldMemberLeaves_WhileTheStoreIsDown_TheClanMovesOn_AndIsStoredLater()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var old = await ConnectAsync("1.0.0");
        await (await OpenAsync(old, clan)).PostAsync();
        await using var updated = await ConnectAsync("2.0.0");
        await OpenAsync(updated, clan);

        CountingGrainStorage.FailWrites(Clan(clan).GetGrainId(), times: 1);
        await old.DisposeAsync();

        await WaitUntilAsync(() => StateOrNull(updated, clan)?.Schema == 2);
        Assert.Equal("2.0", await RetryAsync(async () => await (await OpenAsync(updated, clan)).PostAsync()));
        await DeactivateAsync(clan);
        Assert.Equal(2, await SchemaAsync(clan));
        Assert.Equal("2.0", await PostAsServerAsync(clan));
        await WaitUntilAsync(() => StateOrNull(updated, clan) is { Posts: 3, Schema: 2 });
    }

    /// <summary>
    /// The step is not Breaking, so nobody is shut out: the match moves on when the old member leaves, and
    /// takes them back later. It does not go back to their version.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OldMemberComesBack_AfterAStepItsBuildCanSkip_IsLetIn()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var match = Id("match-");
        var old = await ConnectAsync("1.0.0");
        await old.CreateResolver().GetServiceAsync<SharedMigrationServiceApiClient>(match);
        await using var updated = await ConnectAsync("2.0.0");
        await updated.CreateResolver().GetServiceAsync<SharedMigrationServiceApiClient>(match);
        Assert.Equal(1, MatchSchemaOrNull(updated, match));

        await old.DisposeAsync();
        await WaitUntilAsync(() => MatchSchemaOrNull(updated, match) == 2);

        await using var back = await ConnectAsync("1.0.0", old.PlayerId);
        await back.CreateResolver().GetServiceAsync<SharedMigrationServiceApiClient>(match);
        Assert.Equal(2, MatchSchemaOrNull(back, match));
        Assert.Equal(2, MatchSchemaOrNull(updated, match));
        Assert.Empty(back.DetectedIssues);
    }

    /// <summary>Not every old build is the same: the clan goes as far as the oldest one online.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OldestMemberLeaves_TheClanMovesToTheNextOldest()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var oldest = await ConnectAsync("1.0.0");
        await OpenAsync(oldest, clan);
        await using var middle = await ConnectAsync("1.5.0");
        await using var updated = await ConnectAsync("2.0.0");
        await OpenAsync(middle, clan);
        await OpenAsync(updated, clan);

        await oldest.DisposeAsync();

        await WaitUntilAsync(async () => await PostAsServerAsync(clan) == "1.5");
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>
    /// The clan has moved to 1.5 and told everybody to reload. The first one back is on 2.0: it must not
    /// take the clan further before the one on 1.5 had time to come back.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AfterAMove_TheFirstOneBackDoesNotShutOutTheNext()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var (oldest, middle, updated) = (Id("oldest-"), Id("middle-"), Id("updated-"));
        await Clan(clan).SubscribeAsync(oldest, Session(oldest), "1.0.0");
        await Clan(clan).SubscribeAsync(middle, Session(middle), "1.5.0");
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");

        await Clan(clan).UnsubscribeAsync(oldest);
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");
        var back = await Clan(clan).SubscribeAsync(middle, Session(middle), "1.5.0");

        Assert.Equal(new MetaConfigVersion(1, 5), Assert.Single(back.ConfigVersions!).Version);
        Assert.Equal(1, await SchemaAsync(clan));

        // Nobody else is waited for now.
        await Clan(clan).UnsubscribeAsync(middle);
        Assert.Equal(2, await SchemaAsync(clan));
    }

    /// <summary>
    /// After the same move the updated one closes the clan's screen instead of coming back, and a newcomer
    /// opens it. The one on 1.5 is still on the way.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AfterAMove_OneLeavesInsteadOfComingBack_TheNextIsStillWaitedFor()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var (oldest, middle, updated, newcomer) = (Id("oldest-"), Id("middle-"), Id("updated-"), Id("newcomer-"));
        await Clan(clan).SubscribeAsync(oldest, Session(oldest), "1.0.0");
        await Clan(clan).SubscribeAsync(middle, Session(middle), "1.5.0");
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");

        await Clan(clan).UnsubscribeAsync(oldest);
        await Clan(clan).UnsubscribeAsync(updated);
        await Clan(clan).SubscribeAsync(newcomer, Session(newcomer), "2.0.0");
        var back = await Clan(clan).SubscribeAsync(middle, Session(middle), "1.5.0");

        Assert.Equal(new MetaConfigVersion(1, 5), Assert.Single(back.ConfigVersions!).Version);
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>
    /// After a move the clan waits for a member, who comes back with an old phone and is told to update.
    /// Nobody is waited for then, and the clan goes on for the one who is there.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AfterAMove_TheOneWaitedForIsRefused_TheClanMovesOn()
    {
        using var current = _fixture.UseCurrentClientVersion("2.5.0");
        var clan = Id("clan-");
        var (oldest, middle, updated) = (Id("oldest-"), Id("middle-"), Id("updated-"));
        await Clan(clan).SubscribeAsync(oldest, Session(oldest), "1.0.0");
        await Clan(clan).SubscribeAsync(middle, Session(middle), "2.0.0");
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.5.0");
        await Clan(clan).UnsubscribeAsync(oldest);
        var held = await Clan(clan).SubscribeAsync(updated, Session(updated), "2.5.0");
        Assert.Equal(new MetaConfigVersion(2, 0), Assert.Single(held.ConfigVersions!).Version);

        var refused = await Clan(clan).ReclaimSubscriptionAsync(middle, Session(middle), 0, "1.0.0");

        Assert.Equal(SubscriptionStatus.Failed, refused.Status);
        Assert.Equal("2.5", await PostAsServerAsync(clan));
    }

    /// <summary>A member lost the connection for good during one move. It does not hold the clan at the next.</summary>
    [Fact(Timeout = 60_000)]
    public async Task MemberWhoNeverCameBackFromAMove_DoesNotHoldALaterOne()
    {
        using var current = _fixture.UseCurrentClientVersion("1.9.0");
        var before = EntityGrain<ClanState>.ReturnTime;
        EntityGrain<ClanState>.ReturnTime = TimeSpan.FromSeconds(1);
        try
        {
            var clan = Id("clan-");
            Task<EntitySnapshot> Join(string player, string version) => Clan(clan).SubscribeAsync(player, Session(player), version);
            var (first, stays, lost, next, last) = (Id("first-"), Id("stays-"), Id("lost-"), Id("next-"), Id("last-"));
            await Join(first, "1.0.0");
            await Join(stays, "1.2.0");
            await Join(lost, "1.2.0");
            await Clan(clan).UnsubscribeAsync(first);
            await Join(stays, "1.2.0");
            await Task.Delay(1200);

            await Join(next, "1.5.0");
            await Clan(clan).UnsubscribeAsync(stays);
            await Join(next, "1.5.0");
            await Join(last, "1.9.0");
            await Clan(clan).UnsubscribeAsync(next);

            Assert.Equal("1.9", await PostAsServerAsync(clan));
        }
        finally { EntityGrain<ClanState>.ReturnTime = before; }
    }

    /// <summary>
    /// The clan moved on, but the store did not take it. Who opens the clan next gets a state that is
    /// stored: a crash after that takes nothing back from them.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ClanOpened_AfterAMoveThatWasNotStored_IsStoredFirst()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var (old, updated) = (Id("old-"), Id("updated-"));
        await Clan(clan).SubscribeAsync(old, Session(old), "1.0.0");
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");
        CountingGrainStorage.FailWrites(Clan(clan).GetGrainId(), times: 1);
        await Clan(clan).UnsubscribeAsync(old);

        var opened = await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");
        Assert.Equal(2, _fixture.Serializer.Unpack<ClanState>(opened.StateBytes)!.Schema);

        CountingGrainStorage.FailWrites(Clan(clan).GetGrainId());
        try { await DeactivateAsync(clan); }
        finally { CountingGrainStorage.StopFailingWrites(Clan(clan).GetGrainId()); }
        Assert.Equal(2, await SchemaAsync(clan));
    }

    /// <summary>
    /// A server without a current version, and a client that names none: nothing tells the configs to use.
    /// The refusal leaves the clan as it was for the others.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task MemberWithoutAVersion_OnAServerWithoutOne_IsRefused_AndDoesNotHoldTheClan()
    {
        using var none = _fixture.UseCurrentClientVersion("");
        var clan = Id("clan-");
        var (nameless, updated) = (Id("nameless-"), Id("updated-"));
        await Assert.ThrowsAnyAsync<Exception>(() => Clan(clan).SubscribeAsync(nameless, Session(nameless), null));

        var opened = await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");

        Assert.Equal(new MetaConfigVersion(2, 0), Assert.Single(opened.ConfigVersions!).Version);
    }

    /// <summary>The minimum was raised while a retired client was still online. It does not hold the clan.</summary>
    [Fact(Timeout = 60_000)]
    public async Task RetiredMemberOnline_DoesNotHoldTheClan()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var retired = await ConnectAsync("1.0.0");
        await OpenAsync(retired, clan);
        await using var minimum = await _fixture.UseMinClientVersionAsync("2.0.0");

        await using var updated = await ConnectAsync("2.0.0");
        Assert.Equal("2.0", await (await OpenAsync(updated, clan)).PostAsync());
        Assert.Equal(2, await SchemaAsync(clan));
    }

    /// <summary>Everybody had updated before the server switched to the release.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ServerMovesToTheRelease_WhileUpdatedMembersAreOnline_TheNextJoinTakesTheClanAlong()
    {
        var clan = Id("clan-");
        await using var first = await ConnectAsync("2.0.0");
        Assert.Equal("1.0", await (await OpenAsync(first, clan)).PostAsync());

        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        await using var second = await ConnectAsync("2.0.0");
        Assert.Equal("2.0", await (await OpenAsync(second, clan)).PostAsync());

        await WaitUntilAsync(() => StateOrNull(first, clan) is { Schema: 2, Posts: 2 });
    }

    /// <summary>A build newer than the release the server is on (a tester's) does not take the clan there.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ClientNewerThanTheServersVersion_DoesNotTakeTheClanAhead()
    {
        var clan = Id("clan-");
        await using var tester = await ConnectAsync("2.0.0");

        Assert.Equal("1.0", await (await OpenAsync(tester, clan)).PostAsync());
        Assert.Equal(1, await SchemaAsync(clan));
        Assert.Empty(tester.DetectedIssues);
    }

    /// <summary>Only retired clients are left in the clan: they do not hold it either.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OnlyRetiredMembersAreOnline_TheClanMovesToTheServersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("1.5.0");
        var clan = Id("clan-");
        await using var stays = await ConnectAsync("1.0.0");
        var leaves = await ConnectAsync("1.0.0");
        await OpenAsync(stays, clan);
        await OpenAsync(leaves, clan);
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");

        await leaves.DisposeAsync();

        await WaitUntilAsync(async () => await PostAsServerAsync(clan) == "1.5");
        // The step between the two is one the old build can read, so the member stays.
        Assert.Equal("1.5", await RetryAsync(async () => await (await OpenAsync(stays, clan)).PostAsync()));
    }

    /// <summary>The same when the clan is empty: a retired client does not open it under its own version.</summary>
    [Fact(Timeout = 60_000)]
    public async Task RetiredMemberOpensAnEmptyClan_ItRunsUnderTheServersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("1.5.0");
        var clan = Id("clan-");
        await using var retired = await ConnectAsync("1.0.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");

        Assert.Equal("1.5", await (await OpenAsync(retired, clan)).PostAsync());
    }

    /// <summary>
    /// A clan left by its last allowed member moves off the retired version. The retired client that is
    /// still there does not come back; a member on an allowed build must not wait for it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task RetiredMemberMovedOff_IsNotWaitedFor()
    {
        using var current = _fixture.UseCurrentClientVersion("1.9.0");
        var clan = Id("clan-");
        var (leaves, retired, allowed) = (Id("leaves-"), Id("retired-"), Id("allowed-"));
        await Clan(clan).SubscribeAsync(leaves, Session(leaves), "1.0.0");
        await Clan(clan).SubscribeAsync(retired, Session(retired), "1.0.0");
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.2.0");
        await Clan(clan).UnsubscribeAsync(leaves);

        var opened = await Clan(clan).SubscribeAsync(allowed, Session(allowed), "1.5.0");

        Assert.Equal(new MetaConfigVersion(1, 5), Assert.Single(opened.ConfigVersions!).Version);
    }

    /// <summary>
    /// The clan moved on, but the store did not take the record of its version and members. After a
    /// restart it goes on where it was, not under the version it has left.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ClanMovedOn_WhenItsRecordWasNotStored_ItIsStoredLater()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        var (old, updated) = (Id("old-"), Id("updated-"));
        await Clan(clan).SubscribeAsync(old, Session(old), "1.0.0");
        await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");
        // The first write is that of the member who leaves.
        CountingGrainStorage.FailWrites(Clan(clan).GetGrainId(), skip: 1, times: 1, stateName: "entitySubscribers");
        await Clan(clan).UnsubscribeAsync(old);
        Assert.Equal(2, await SchemaAsync(clan));

        await DeactivateAsync(clan);

        Assert.Equal("2.0", await PostAsServerAsync(clan));
    }

    // ── Nobody is there ─────────────────────────────────────────────────────────

    /// <summary>
    /// The clan ran under 1.0 for its old member; an updated one left last. Neither a server call nor a
    /// look at the clan moves it: its members have not updated.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallToAnEmptyClan_RunsUnderTheVersionItLastRanUnder(bool reactivated)
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        if (reactivated) await DeactivateAsync(clan);

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        await using var updated = await ConnectAsync("2.0.0");
        Assert.Equal(1, await new ClanServiceQueryApi(updated.Connection, updated.Serializer).EntityApi(clan).GetSchemaAsync());
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>
    /// A player on the old build founds a clan and has not opened it yet. A server job and a player on the
    /// new build reach it first: the founder must still be able to open it.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClanFoundedByAnOldClient_IsNotMigratedBeforeTheFounderOpensIt(bool reactivated)
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var founder = await ConnectAsync("1.0.0");
        var land = await founder.CreateResolver().GetServiceAsync<HomesteadServiceApiClient>(Id("land-"));
        Assert.Equal("1.0", await land.FoundClanAsync(clan));
        if (reactivated) await DeactivateAsync(clan);

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        await using var updated = await ConnectAsync("2.0.0");
        Assert.Equal(1, await new ClanServiceQueryApi(updated.Connection, updated.Serializer).EntityApi(clan).GetSchemaAsync());

        Assert.Equal("1.0", await (await OpenAsync(founder, clan)).PostAsync());
    }

    /// <summary>
    /// The same while the store does not take the record of the version at first. It is written with the
    /// next call, and the founder is protected after a restart as well.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ClanFoundedByAnOldClient_WhenTheVersionWasNotStored_ItIsStoredWithTheNextCall()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var founder = await ConnectAsync("1.0.0");
        var land = await founder.CreateResolver().GetServiceAsync<HomesteadServiceApiClient>(Id("land-"));
        CountingGrainStorage.FailWrites(Clan(clan).GetGrainId(), times: 1, stateName: "entitySubscribers");
        await land.FoundClanAsync(clan);
        Assert.Equal("1.0", await PostAsServerAsync(clan));

        await DeactivateAsync(clan);

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        Assert.Equal("1.0", await (await OpenAsync(founder, clan)).PostAsync());
    }

    /// <summary>
    /// A server job calls a method of the new release, and the method fails. Nothing of that is stored, so
    /// after a restart the clan is where its members left it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NewFeature_ThatFailedOnAnEmptyClan_LeavesTheStoredVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IClanService>(clan).EndWarAsync());

        await DeactivateAsync(clan);

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>
    /// The first call of an old client saves the state in the middle and fails after that. The entity
    /// exists then, and it is one of that client's version.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task CallOfAnOldClient_ThatSavedTheStateAndFailed_DecidesTheVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var id = Id("room-");
        var entity = _fixture.GrainFactory.GetGrain<IEntityGrain<ServiceConfigSharedScopeState>>(id);
        var failed = await entity.HandleCallAsync(new RpcCall
        {
            MethodId = GameMethodIds.IServiceConfigSharedScopeService_RecordConfigAndFail_v0,
            CallerId = Id("old-"),
            CallerClientVersion = "1.0.0",
        });
        Assert.Contains("after the state was saved", failed.Error);

        await _fixture.GrainFactory.GetServerApi<IServiceConfigSharedScopeService>(id).RecordConfigAsync();

        var state = _fixture.Serializer.Unpack<ServiceConfigSharedScopeState>((await entity.GetEntityStateAsync())!)!;
        Assert.Equal([1, 1], state.ConfigsSeen.Select(c => c.Major));
    }

    /// <summary>A look at an id nobody has created founds nothing: it does not decide the version.</summary>
    [Fact(Timeout = 60_000)]
    public async Task LookOfAnOldClient_AtAnEntityThatDoesNotExist_LeavesNoVersionBehind()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var id = Id("room-");
        await using var old = await ConnectAsync("1.0.0");
        var query = new ServiceConfigSharedScopeServiceQueryApi(old.Connection, old.Serializer).EntityApi(id);
        await query.GetLastConfigAsync();

        await _fixture.GrainFactory.GetServerApi<IServiceConfigSharedScopeService>(id).RecordConfigAsync();

        Assert.Equal(2, (await query.GetLastConfigAsync()).Major);
    }

    /// <summary>A player without the right asks an empty clan for something of the new release. The refusal moves nothing.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NewFeature_RefusedForLackOfPermission_DoesNotMoveAnEmptyClan()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        await using var updated = await ConnectAsync("2.0.0");

        await Assert.ThrowsAnyAsync<Exception>(() => new ClanServiceQueryApi(updated.Connection, updated.Serializer).EntityApi(clan).GetWarsAsync());

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        Assert.Equal(1, await SchemaAsync(clan));
    }

    /// <summary>Only server code knows this one: there is no client to wait for, and it follows the releases.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ClanKnownToServerCodeOnly_FollowsTheServersVersion()
    {
        var clan = Id("clan-");
        Assert.Equal("1.0", await PostAsServerAsync(clan));

        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        Assert.Equal("2.0", await PostAsServerAsync(clan));
        Assert.Equal(2, await SchemaAsync(clan));
    }

    [Fact(Timeout = 60_000)]
    public async Task CallToAnEmptyClan_WhoseVersionIsRetired_MigratesToTheServersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        await using var minimum = await _fixture.UseMinClientVersionAsync("1.1");

        Assert.Equal("2.0", await PostAsServerAsync(clan));
        Assert.Equal(2, await SchemaAsync(clan));
    }

    [Fact(Timeout = 60_000)]
    public async Task UpdatedMemberJoinsAnEmptyClan_ItMovesOn()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();

        await using var updated = await ConnectAsync("2.0.0");
        Assert.Equal("2.0", await (await OpenAsync(updated, clan)).PostAsync());
        Assert.Equal(2, await SchemaAsync(clan));
    }

    /// <summary>A method of the new release called by the server, e.g. by a season job.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NewFeature_OnAnEmptyClan_MigratesIt()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();

        Assert.Equal("2.0 schema 2", await _fixture.GrainFactory.GetServerApi<IClanService>(clan).StartWarAsync());
        Assert.Equal(2, await SchemaAsync(clan));
    }

    [Fact(Timeout = 60_000)]
    public async Task NewFeature_WhileAnOldMemberIsOnline_IsRefusedAndChangesNothing()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var old = await ConnectAsync("1.0.0");
        var oldApi = await OpenAsync(old, clan);
        await using var updated = await ConnectAsync("2.0.0");
        var updatedApi = await OpenAsync(updated, clan);

        var fromServer = await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IClanService>(clan).StartWarAsync());
        var fromClient = await Assert.ThrowsAnyAsync<Exception>(() => updatedApi.StartWarAsync());

        Assert.Contains("needs state schema 2", fromServer.Message);
        Assert.Contains("needs state schema 2", fromClient.Message);
        // The refusals took no number the others would wait for.
        await updatedApi.PostAsync();
        await oldApi.PostAsync();
        await WaitUntilAsync(() => StateOrNull(updated, clan) is { Posts: 2, Wars: 0, Schema: 1 });
    }

    /// <summary>The record of a refused call sits after the last applied one, not on the number of the next.</summary>
    [Fact(Timeout = 60_000)]
    public async Task RefusedNewFeature_IsRecordedAfterTheLastAppliedCall()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var old = await ConnectAsync("1.0.0");
        await (await OpenAsync(old, clan)).PostAsync();
        var applied = (await Clan(clan).SubscribeAsync(Id("probe-"), Session(Id("probe-")), "1.0.0")).CurrentSequenceNumber;
        using var tap = RecordingCallTap.Instance.Arm(clan);

        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<IClanService>(clan).StartWarAsync());

        var refused = Assert.Single(RecordingCallTap.Instance.Failures);
        Assert.True(refused.Rejected);
        Assert.Equal(applied, refused.Sequence);
    }

    /// <summary>A Global entity is created for the server's version, also by the call of an old client.</summary>
    [Fact(Timeout = 60_000)]
    public async Task GlobalEntityWithoutConfigs_CreatedByAnOldClient_IsInitializedForTheServersVersion()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var id = Id("global-");
        await using var old = await ConnectAsync("1.0.0");

        await new PlainGlobalServiceQueryApi(old.Connection, old.Serializer).EntityApi(id).GetVersionAsync();

        var bytes = await _fixture.GrainFactory.GetGrain<IEntityGrain<PlainGlobalState>>(id).GetEntityStateAsync();
        Assert.Equal("2.0.0", _fixture.Serializer.Unpack<PlainGlobalState>(bytes!)!.InitRanFor);
    }

    /// <summary>An administrator does not wait for the old members: they are told to update, the others reload.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NewFeature_ForcedWhileAnOldMemberIsOnline_MovesTheClanAndShutsTheOldOneOut()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var old = await ConnectAsync("1.0.0");
        await OpenAsync(old, clan);
        await using var updated = await ConnectAsync("2.0.0");
        await OpenAsync(updated, clan);

        Assert.Equal("2.0 schema 2", await _fixture.GrainFactory.GetServerApi<IClanService>(clan, allowForcedMigration: true).StartWarAsync());

        await WaitUntilAsync(() => StateOrNull(updated, clan) is { Schema: 2, Wars: 1 });
        await WaitUntilAsync(() => !old.MetaClient.Dispatcher.IsSubscribed(clan));
        await Assert.ThrowsAsync<IncompatibleFeatureException>(() => OpenAsync(old, clan));
        Assert.Equal("2.0", await RetryAsync(async () => await (await OpenAsync(updated, clan)).PostAsync()));
    }

    /// <summary>Allowed to force, but the method runs on what is there: nobody is disturbed.</summary>
    [Fact(Timeout = 60_000)]
    public async Task OrdinaryCall_ThatMayForce_LeavesTheClanWhereItIs()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = Id("clan-");
        await using var old = await ConnectAsync("1.0.0");
        await OpenAsync(old, clan);

        Assert.Equal("1.0", await _fixture.GrainFactory.GetServerApi<IClanService>(clan, allowForcedMigration: true).PostAsync());

        Assert.Equal(1, await SchemaAsync(clan));
        Assert.True(old.MetaClient.Dispatcher.IsSubscribed(clan));
    }

    // ── A restart, a lost connection ────────────────────────────────────────────

    /// <summary>
    /// The entity comes back with both members. Whichever is restored first, it runs under the version it
    /// ran under before.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task Reactivation_WithMembersOfBothBuilds_KeepsTheVersion()
    {
        var clan = Id("clan-");
        await using var updated = await ConnectAsync("2.0.0");
        await using var old = await ConnectAsync("1.0.0");
        // The updated one is first in the record. The server is on 1.0 still.
        await OpenAsync(updated, clan);
        await OpenAsync(old, clan);
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        Assert.Equal("1.0", await PostAsServerAsync(clan));

        await DeactivateAsync(clan);

        Assert.Equal("1.0", await PostAsServerAsync(clan));
        Assert.Equal(1, await SchemaAsync(clan));
        await WaitUntilAsync(() => StateOrNull(updated, clan)?.Posts == 2 && StateOrNull(old, clan)?.Posts == 2);
    }

    /// <summary>
    /// The connection of an old client dropped. While it was away the empty clan was opened by an updated
    /// one, without a call. The state is the same, so no snapshot is sent, but the configs are others.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ResumeWithoutASnapshot_TellsTheConfigsTheClanRunsUnder()
    {
        using var current = _fixture.UseCurrentClientVersion("1.5.0");
        var clan = Id("clan-");
        var (a, b) = (Id("a-"), Id("b-"));
        var sequence = (await Clan(clan).SubscribeAsync(a, Session(a), "1.0.0")).CurrentSequenceNumber;
        await Clan(clan).UnsubscribeAsync(a);
        await Clan(clan).SubscribeAsync(b, Session(b), "1.5.0");

        var resumed = await Clan(clan).ReclaimSubscriptionAsync(a, Session(a), sequence, "1.0.0");

        Assert.Equal(SubscriptionStatus.Continued, resumed.Status);
        Assert.Equal(new MetaConfigVersion(1, 5), Assert.Single(resumed.ConfigVersions!).Version);
    }

    /// <summary>[MetaInit] calls other entities under the version it migrates for, not the previous call's.</summary>
    [Fact(Timeout = 60_000)]
    public async Task Migration_SeesTheVersionItRunsFor()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        await PostAsServerAsync(clan);

        await using var updated = await ConnectAsync("2.0.0");
        await OpenAsync(updated, clan);

        Assert.Equal(["1.0.0", "2.0.0"], updated.CreateResolver().GetState<ClanState>(clan).InitRanFor);
    }

    /// <summary>
    /// An administrator migrates a clan right after an old client looked at it. [MetaInit] asks a player's
    /// profile, and that must not run under the version of the client who only looked.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ForcedMigration_DoesNotPassOnTheVersionOfThePreviousCaller()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var clan = await ClanOfAMixedSessionAsync();
        await _fixture.GrainFactory.GetServerApi<IClanService>(clan).SetAllyAsync(Id("ally-"));
        await using var old = await ConnectAsync("1.0.0");
        Assert.Equal(1, await new ClanServiceQueryApi(old.Connection, old.Serializer).EntityApi(clan).GetSchemaAsync());

        Assert.Equal(ForceMigrateOutcome.Migrated, await Clan(clan).ForceMigrateToFloorAsync("2.0.0"));

        Assert.Equal("2.0", _fixture.Serializer.Unpack<ClanState>((await Clan(clan).GetEntityStateAsync())!)!.AllyBranch);
    }

    /// <summary>
    /// The release is published for one of the two configs only. Who opens the entity is refused, and that
    /// attempt must not leave the first config pinned for the calls that follow.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task OpeningRefused_BecauseOneConfigIsMissing_PinsNothing()
    {
        var id = Id("shop-");
        var entity = _fixture.GrainFactory.GetGrain<IEntityGrain<SymmetricConfigState>>(id);
        var player = Id("p-");
        TestSymmetricFixtureVaultConfigProvider.Unpublished = true;
        try { await Assert.ThrowsAnyAsync<Exception>(() => entity.SubscribeAsync(player, Session(player), "1.0.0")); }
        finally { TestSymmetricFixtureVaultConfigProvider.Unpublished = false; }

        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        Assert.Equal(2, await _fixture.GrainFactory.GetServerApi<ISymmetricConfigService>(id).ReadBothAsync());
    }

    /// <summary>
    /// The same while the player already has the entity open, e.g. after a reconnect. It stays as it was
    /// for them: somebody on another build does not open it under their own version next to them.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ReopeningRefused_BecauseAConfigIsMissing_KeepsTheEntityUnderItsPlayer()
    {
        using var current = _fixture.UseCurrentClientVersion("2.0.0");
        var id = Id("shop-");
        var entity = _fixture.GrainFactory.GetGrain<IEntityGrain<SymmetricConfigState>>(id);
        var (player, visitor) = (Id("p-"), Id("visitor-"));
        await entity.SubscribeAsync(player, Session(player), "1.0.0");
        TestSymmetricFixtureVaultConfigProvider.Unpublished = true;
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => _fixture.GrainFactory.GetServerApi<ISymmetricConfigService>(id).ReadBothAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => entity.SubscribeAsync(player, Session(player), "1.0.0"));
        }
        finally { TestSymmetricFixtureVaultConfigProvider.Unpublished = false; }

        await entity.SubscribeAsync(visitor, Session(visitor), "2.0.0");

        Assert.Equal(1, await _fixture.GrainFactory.GetServerApi<ISymmetricConfigService>(id).ReadBothAsync());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static string Id(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private async Task<TestClientSetup> ConnectAsync(string version, string? playerId = null)
    {
        var client = new TestClientSetup(new InProcessServer(_fixture.CreateHandlerFactory()), playerId ?? Id("p-"), clientAppVersion: version);
        await client.ConnectAsync();
        return client;
    }

    private static Task<ClanServiceApiClient> OpenAsync(TestClientSetup client, string clan)
        => client.CreateResolver().GetServiceAsync<ClanServiceApiClient>(clan);

    private IEntityGrain<ClanState> Clan(string id) => _fixture.GrainFactory.GetGrain<IEntityGrain<ClanState>>(id);
    private ISessionManagerReference Session(string playerId) => _fixture.GrainFactory.GetGrain<ISessionManagerReference>(playerId);

    /// <summary>A clan nobody is in: it ran under 1.0, and a 2.0 member left last.</summary>
    private async Task<string> ClanOfAMixedSessionAsync()
    {
        var clan = Id("clan-");
        var (old, updated) = (Id("old-"), Id("updated-"));
        // At once, so that the clan has no time to move on between the two.
        await Clan(clan).SubscribeAsync(old, Session(old), "1.0.0");
        using (_fixture.UseCurrentClientVersion("1.0.0"))
        {
            await Clan(clan).SubscribeAsync(updated, Session(updated), "2.0.0");
            await Clan(clan).UnsubscribeAsync(old);
            await Clan(clan).UnsubscribeAsync(updated);
        }
        return clan;
    }

    private async Task<int> SchemaAsync(string clan)
        => _fixture.Serializer.Unpack<ClanState>((await Clan(clan).GetEntityStateAsync())!)!.Schema;

    private async Task DeactivateAsync(string clan)
    {
        await Clan(clan).Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
    }

    private Task<string> PostAsServerAsync(string clan) => _fixture.GrainFactory.GetServerApi<IClanService>(clan).PostAsync();

    // The entity is dropped and opened again while its subscription moves.
    private static ClanState? StateOrNull(TestClientSetup client, string clan)
    {
        try { return client.CreateResolver().GetState<ClanState>(clan); }
        catch (InvalidOperationException) { return null; }
    }

    private static int? MatchSchemaOrNull(TestClientSetup client, string match)
    {
        try { return client.CreateResolver().GetState<SharedMigrationState>(match).Value; }
        catch (InvalidOperationException) { return null; }
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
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
