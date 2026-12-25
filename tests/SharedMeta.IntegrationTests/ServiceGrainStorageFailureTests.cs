using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A change that was not stored is not in force either, and repeating the call stores it.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ServiceGrainStorageFailureTests
{
    private readonly IGrainFactory _grains;
    private readonly string _key = "svc-fail-" + Guid.NewGuid().ToString("N");

    public ServiceGrainStorageFailureTests(TestClusterFixture fixture) => _grains = fixture.GrainFactory;

    /// <summary>
    /// Fails the first write of <paramref name="change"/>, repeats it, and reads the value after each
    /// of them and after a restart.
    /// </summary>
    private static async Task AssertRepeatableAsync<T>(IGrain grain, string stateName, Func<Task> change, Func<Task<T>> read, T before, T after)
    {
        CountingGrainStorage.FailWrites(grain.GetGrainId(), times: 1, stateName: stateName);
        try { await Assert.ThrowsAnyAsync<Exception>(change); }
        finally { CountingGrainStorage.StopFailingWrites(grain.GetGrainId()); }
        Assert.Equal(before, await read());

        await change();
        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
        Assert.Equal(after, await read());
    }

    [Fact(Timeout = 30_000)]
    public Task Grant()
    {
        var grain = _grains.GetGrain<IPlayerEntitlementsGrain>(_key);
        return AssertRepeatableAsync(grain, "playerEntitlements",
            () => grain.GrantAsync(new List<string> { "gm" }),
            async () => { var p = await grain.GetAsync(); return (string.Join(",", p.Names), p.Generation); },
            before: ("", 0), after: ("gm", 1));
    }

    [Fact(Timeout = 30_000)]
    public async Task Revoke()
    {
        var grain = _grains.GetGrain<IPlayerEntitlementsGrain>(_key);
        await grain.SetAsync(new List<string> { "gm", "tester" });
        await AssertRepeatableAsync(grain, "playerEntitlements",
            () => grain.RevokeAsync(new List<string> { "gm" }),
            async () => { var p = await grain.GetAsync(); return (string.Join(",", p.Names), p.Generation); },
            before: ("gm,tester", 1), after: ("tester", 2));
    }

    [Fact(Timeout = 30_000)]
    public async Task ClientVersionBounds()
    {
        var grain = _grains.GetGrain<IVersionPolicyGrain>(_key);
        await AssertRepeatableAsync(grain, "versionPolicy",
            () => grain.SetMinClientVersionAsync("1.2.0"), grain.GetMinClientVersionAsync, before: null, after: "1.2.0");
        await AssertRepeatableAsync(grain, "versionPolicy",
            () => grain.SetMaxClientVersionAsync("2.*"), grain.GetMaxClientVersionAsync, before: null, after: "2.*");
    }

    /// <summary>A write can fail after the storage has taken it: the next call answers from what is stored.</summary>
    [Fact(Timeout = 30_000)]
    public async Task WriteThatFailedAfterItWasStored()
    {
        var grain = _grains.GetGrain<IVersionPolicyGrain>(_key + "-stored");
        CountingGrainStorage.FailWrites(grain.GetGrainId(), times: 1, stateName: "versionPolicy", stored: true);
        try { await Assert.ThrowsAnyAsync<Exception>(() => grain.SetMinClientVersionAsync("1.2.0")); }
        finally { CountingGrainStorage.StopFailingWrites(grain.GetGrainId()); }

        Assert.Equal("1.2.0", await grain.GetMinClientVersionAsync());
    }

    [Fact(Timeout = 30_000)]
    public Task CurrentClientVersion()
    {
        var grain = _grains.GetGrain<ICurrentClientVersionGrain>(Random.Shared.NextInt64(1_000, long.MaxValue));
        return AssertRepeatableAsync(grain, "currentClientVersion",
            () => grain.SetAsync("1.2.0", "tester"), grain.GetAsync, before: null, after: "1.2.0");
    }

    [Fact(Timeout = 30_000)]
    public Task PlayerVersion()
    {
        var grain = _grains.GetGrain<IPlayerVersionGrain>(_key);
        return AssertRepeatableAsync(grain, "playerVersion",
            () => grain.RecordClientVersionAsync("2.1.0"), grain.GetMaxClientVersionAsync, before: null, after: "2.1.0");
    }

    /// <summary>The entities of the player run under it, so the patch counts too; the gate compares Major.Minor only.</summary>
    [Fact(Timeout = 30_000)]
    public async Task PlayerVersion_KeepsTheHighestPatchOfTheHighestBranch()
    {
        var grain = _grains.GetGrain<IPlayerVersionGrain>(_key);

        foreach (var (version, accepted, kept) in new[]
        {
            ("2.1.3", true, "2.1.3"), ("2.1.1", true, "2.1.3"), ("2.1.10", true, "2.1.10"),
            ("2.0.99", false, "2.1.10"), ("2.2.0", true, "2.2.0"), ("dev", true, "2.2.0"),
        })
        {
            Assert.Equal(accepted, (await grain.RecordClientVersionAsync(version)).Accepted);
            Assert.Equal(kept, await grain.GetMaxClientVersionAsync());
        }
    }

    [Fact(Timeout = 30_000)]
    public Task ClientSignature()
    {
        const ulong hash = 77;
        var grain = _grains.GetGrain<IClientSignatureGrain>(Random.Shared.NextInt64(1_000, long.MaxValue));
        return AssertRepeatableAsync(grain, "clientSignature",
            () => grain.SetAsync(new MetaClientSignature { SignatureHash = hash }), grain.ExistsAsync, before: false, after: true);
    }

    [Fact(Timeout = 30_000)]
    public Task ClientSignatureDirectory()
    {
        const ulong hash = 78;
        var grain = _grains.GetGrain<IClientSignatureManagerGrain>(_key);
        return AssertRepeatableAsync(grain, "clientSignatureManager",
            () => grain.RegisterAsync(hash), () => grain.IsKnownAsync(hash), before: false, after: true);
    }

    [Fact(Timeout = 30_000)]
    public async Task DesyncReports()
    {
        var grain = _grains.GetGrain<IDesyncReportGrain>(_key);
        await AssertRepeatableAsync(grain, "desyncReport",
            () => grain.SetAnalysisEnabledAsync(true), grain.IsAnalysisEnabledAsync, before: false, after: true);
        await AssertRepeatableAsync(grain, "desyncReport",
            () => grain.StoreReportAsync(new DeepDesyncReport()), async () => (await grain.GetRecentAsync(10)).Count, before: 0, after: 1);
        await AssertRepeatableAsync(grain, "desyncReport",
            grain.ClearAsync, async () => (await grain.GetRecentAsync(10)).Count, before: 1, after: 0);
    }
}
