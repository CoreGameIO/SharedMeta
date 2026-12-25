using Orleans.Core.Internal;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Orleans.Config;
using SharedMeta.Server.Core.Config;
using SharedMeta.Server.Core.Config.Admin;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>The admin grain on a real silo: what it refuses, and what a retry repairs after a storage error.</summary>
[Collection(TestClusterCollection.Name)]
public class ConfigAdminGrainTests
{
    private static readonly string Name = typeof(PricingConfig).FullName!;
    private static int _nextMinor;

    private readonly TestClusterFixture _fixture;
    // The cluster is shared: every test publishes into its own branch.
    private readonly MetaConfigVersion _version = new(40, Interlocked.Increment(ref _nextMinor), 0);

    public ConfigAdminGrainTests(TestClusterFixture fixture) => _fixture = fixture;

    private IGrainFactory Grains => _fixture.GrainFactory;
    private IConfigAdminGrain Admin => Grains.GetGrain<IConfigAdminGrain>(0);
    private IConfigDirectoryGrain Directory => Grains.GetGrain<IConfigDirectoryGrain>(Name);
    private IConfigMetadataGrain Metadata => Grains.GetGrain<IConfigMetadataGrain>(Name);
    private byte[] Bytes(int cost) => _fixture.Serializer.Pack(new PricingConfig { BaseCost = cost }).ToArray();

    private Task<ConfigOverview> UploadAsync(byte[] bytes, string by = "tester")
        => Admin.UploadAsync(Name, _version.ToString(), bytes, "upload", by);

    private static async Task FailOnceAsync(IGrain grain, string stateName, Func<Task> call)
    {
        CountingGrainStorage.FailWrites(grain.GetGrainId(), times: 1, stateName: stateName);
        try { await Assert.ThrowsAnyAsync<Exception>(call); }
        finally { CountingGrainStorage.StopFailingWrites(grain.GetGrainId()); }
    }

    private static async Task RestartAsync(IGrain grain)
    {
        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await Task.Delay(200);
    }

    public static TheoryData<byte[]> UnreadableBytes => new() { Array.Empty<byte>(), new byte[] { 255 }, new byte[] { 200, 1, 2 } };

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(UnreadableBytes))]
    public async Task Upload_OfBytesThatAreNotTheConfig_IsRefused(byte[] bytes)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => UploadAsync(bytes));

        Assert.DoesNotContain(_version, await Directory.ListVersionsAsync());
        Assert.Null(await new GrainConfigRegistry(Grains).GetAsync(typeof(PricingConfig), _version));
    }

    [Fact(Timeout = 30_000)]
    public async Task Upload_WhoseVersionWasNotListed_IsCompletedByARetry()
    {
        await FailOnceAsync(Directory, "ConfigDirectory", () => UploadAsync(Bytes(1)));

        await UploadAsync(Bytes(1));
        await RestartAsync(Directory);

        Assert.Contains(_version, await Directory.ListVersionsAsync());
        Assert.NotNull(await Metadata.GetAsync(_version.ToString()));
    }

    [Fact(Timeout = 30_000)]
    public async Task Upload_WhoseBytesWereNotStored_CanBeCorrected()
    {
        var store = Grains.GetGrain<IConfigStoreGrain>($"{Name}::{_version}");
        await FailOnceAsync(store, "ConfigStore", () => UploadAsync(Bytes(1)));

        await UploadAsync(Bytes(2));

        Assert.Equal(Bytes(2), await Admin.DownloadAsync(Name, _version.ToString()));
    }

    [Fact(Timeout = 30_000)]
    public async Task Upload_WhoseAuditFailed_IsRecordedByARetry_AndKeptAfterwards()
    {
        await FailOnceAsync(Metadata, "ConfigMetadata", () => UploadAsync(Bytes(1), "first"));

        await UploadAsync(Bytes(1), "second");
        await UploadAsync(Bytes(1), "third");
        await RestartAsync(Metadata);

        Assert.Equal("second", (await Metadata.GetAsync(_version.ToString()))!.PublishedBy);
    }

    [Fact(Timeout = 30_000)]
    public async Task Unpublish_ThatWasNotStored_CanBeRepeated()
    {
        await UploadAsync(Bytes(1));
        await FailOnceAsync(Directory, "ConfigDirectory", () => Admin.UnpublishAsync(Name, _version.ToString(), "tester"));

        await Admin.UnpublishAsync(Name, _version.ToString(), "tester");
        await RestartAsync(Directory);

        Assert.DoesNotContain(_version, await Directory.ListVersionsAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task BranchHold_ThatWasNotStored_CanBeRepeated()
    {
        var branch = _version.GetBranchKey();
        await FailOnceAsync(Metadata, "ConfigMetadata", () => Admin.SetBranchHoldAsync(Name, branch, true, "tester"));

        await Admin.SetBranchHoldAsync(Name, branch, true, "tester");
        await RestartAsync(Metadata);

        Assert.True(await Metadata.IsBranchHeldAsync(branch));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("2")]
    [InlineData("2,0")]
    [InlineData("abc")]
    [InlineData("2.*")]
    public async Task MinClientVersion_ThatCannotBeRead_IsRefused(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Admin.SetMinClientVersionAsync(version, "tester"));
        Assert.NotEqual(version, (await Admin.GetClientVersionsAsync()).Min);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("2")]
    [InlineData("2,0")]
    [InlineData("*.1")]
    [InlineData("2.*.1")]
    [InlineData("2.1.beta")]
    public async Task MaxClientVersion_ThatCannotBeRead_IsRefused(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Admin.SetMaxClientVersionAsync(version, "tester"));
        Assert.NotEqual(version, (await Admin.GetClientVersionsAsync()).Max);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("2")]
    [InlineData("abc")]
    public async Task CurrentClientVersion_ThatCannotBeRead_IsRefused(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Admin.SetCurrentClientVersionAsync(version, "tester"));
        Assert.NotEqual(version, (await Admin.GetClientVersionsAsync()).Current);
    }
}
