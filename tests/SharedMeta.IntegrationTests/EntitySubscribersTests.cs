using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Orleans;
using Orleans.Core.Internal;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Server.Core.Session;
using SharedMeta.Server.Core.Telemetry;
using SharedMeta.Test.Meta1;
using Xunit;
using Ids = SharedMeta.Test.Meta1.Generated.GameMethodIds;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// What an entity keeps of its subscribers when registering one fails, and how it counts them. The
/// entity is Shared: its first subscriber pins the config version, and calls of everybody run under it
/// while anyone is subscribed.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class EntitySubscribersTests : IDisposable
{
    private readonly TestClusterFixture _fixture;
    private readonly string _entityId = $"subscribers_{Guid.NewGuid():N}";
    private readonly string _older = $"older_{Guid.NewGuid():N}";
    private readonly string _newer = $"newer_{Guid.NewGuid():N}";
    // Nobody registers it, so the silo asks the directory grain every time.
    private readonly ulong _signatureHash = (ulong)Random.Shared.NextInt64(1, long.MaxValue);

    // The entity goes no further than the server.
    private readonly IDisposable _serverOnTheNewerVersion;

    public EntitySubscribersTests(TestClusterFixture fixture)
        => (_fixture, _serverOnTheNewerVersion) = (fixture, fixture.UseCurrentClientVersion("2.0.0"));

    public void Dispose() => _serverOnTheNewerVersion.Dispose();

    private IEntityGrain<SharedScopeState> Entity => _fixture.GrainFactory.GetGrain<IEntityGrain<SharedScopeState>>(_entityId);

    [Fact(Timeout = 60_000)]
    public async Task SignatureCannotBeRead_PlayerIsNotRegistered_AndPinsNothing()
    {
        using (FailSignatureReads())
            await Assert.ThrowsAsync<TimeoutException>(() => SubscribeAsync(_older, "1.0.0", _signatureHash));

        Assert.False(await IsSubscribedAsync(_older, "1.0.0"));
        Assert.Equal("2.0.0", await SubscribeAsync(_newer, "2.0.0"));
    }

    [Fact(Timeout = 60_000)]
    public async Task SignatureCannotBeRead_OtherSubscribersKeepTheirPin()
    {
        await SubscribeAsync(_newer, "2.0.0");
        using (FailSignatureReads())
            await Assert.ThrowsAsync<TimeoutException>(() => SubscribeAsync(_newer + "2", "2.0.0", _signatureHash));

        Assert.True(await IsSubscribedAsync(_newer, "2.0.0"));
        Assert.Equal("2.0.0", await SubscribeAsync(_older, "1.0.0"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ReclaimFails_PinsNothing()
    {
        using (FailSignatureReads())
        {
            var reclaimed = await Entity.ReclaimSubscriptionAsync(_older, Session(_older), 0, "1.0.0", _signatureHash);
            Assert.Equal(SubscriptionStatus.Failed, reclaimed.Status);
        }

        Assert.Equal("2.0.0", await SubscribeAsync(_newer, "2.0.0"));
    }

    [Fact(Timeout = 60_000)]
    public async Task SubscriberCannotBeRestored_ItIsForgottenForGood()
    {
        await SubscribeAsync(_older, "1.0.0", _signatureHash);
        await DeactivateAsync();

        using (FailSignatureReads())
            await Entity.GetEntityStateAsync();
        await DeactivateAsync();

        Assert.False(await IsSubscribedAsync(_older, "1.0.0"));
    }

    [Fact(Timeout = 60_000)]
    public async Task SubscriberCannotBeRestored_ItsPinDoesNotHoldForTheNext()
    {
        await SubscribeAsync(_older, "1.0.0", _signatureHash);
        await DeactivateAsync();

        using (FailSignatureReads())
            await Entity.GetEntityStateAsync();

        Assert.Equal("2.0.0", await SubscribeAsync(_newer, "2.0.0"));
    }

    [Fact(Timeout = 60_000)]
    public async Task Gauge_CountsEverySubscriberOnce()
    {
        using var gauge = new SubscriberGauge(nameof(SharedScopeState));

        await SubscribeAsync(_older, "1.0.0");
        await SubscribeAsync(_older, "1.0.0");
        await SubscribeAsync(_older + "2", "1.0.0");
        Assert.Equal(new long[] { 1, 1 }, gauge.Changes);

        await Entity.UnsubscribeAsync(_older);
        await Entity.UnsubscribeAsync(_older);
        Assert.Equal(new long[] { 1, 1, -1 }, gauge.Changes);

        await DeactivateAsync();
        Assert.Equal(new long[] { 1, 1, -1, -1 }, gauge.Changes);

        await Entity.GetEntityStateAsync();
        Assert.Equal(new long[] { 1, 1, -1, -1, 1 }, gauge.Changes);
    }

    /// <summary>The config version the entity runs under from here on.</summary>
    private async Task<string> SubscribeAsync(string playerId, string clientVersion, ulong signatureHash = 0)
    {
        var snapshot = await Entity.SubscribeAsync(playerId, Session(playerId), clientVersion, signatureHash);
        return Assert.Single(snapshot.ConfigVersions!).Version.ToString();
    }

    private ISessionManagerReference Session(string playerId) => _fixture.GrainFactory.GetGrain<ISessionManagerReference>(playerId);

    private async Task<bool> IsSubscribedAsync(string playerId, string clientVersion)
    {
        var result = await Entity.HandleCallAsync(new RpcCall
        {
            MethodId = Ids.ISharedScopeService_RecordConfig_v0,
            CallerId = playerId,
            CallerClientVersion = clientVersion,
        });
        return !result.CallerNotSubscribed;
    }

    private IDisposable FailSignatureReads()
        => LostAnswerFilter.Before(
            _fixture.GrainFactory.GetGrain<IClientSignatureManagerGrain>("global").GetGrainId(),
            nameof(IClientSignatureManagerGrain.IsKnownAsync),
            call => (ulong)call.Request.GetArgument(0)! == _signatureHash
                ? throw new TimeoutException("Injected: the signature directory does not answer")
                : Task.CompletedTask);

    private async Task DeactivateAsync()
    {
        await Entity.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        // Only schedules it.
        await Task.Delay(200);
    }

    private sealed class SubscriberGauge : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<long> _changes = new();

        public SubscriberGauge(string stateType)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SharedMetaMeters.MeterName && instrument.Name == "sharedmeta.entity.subscribers.active")
                    listener.EnableMeasurementEvents(instrument);
            };
            void Add(long change, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                if (change == 0) return;
                foreach (var tag in tags)
                    if (tag.Key == "state_type" && Equals(tag.Value, stateType)) _changes.Enqueue(change);
            }
            _listener.SetMeasurementEventCallback<int>((_, change, tags, _) => Add(change, tags));
            _listener.SetMeasurementEventCallback<long>((_, change, tags, _) => Add(change, tags));
            _listener.Start();
        }

        public long[] Changes => _changes.ToArray();

        public void Dispose() => _listener.Dispose();
    }
}
