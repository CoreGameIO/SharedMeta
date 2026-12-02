using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Session;
using SharedMeta.Test.Meta1;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// The Resume claim list comes from the client. A claim whose sequence matches the entity's takes
/// the cheap Continued path, which must still apply the entity's access policy.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class ReclaimAccessTests
{
    private static readonly string StateType = typeof(PrivateVaultState).FullName!;
    private readonly TestClusterFixture _fixture;

    public ReclaimAccessTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 60_000)]
    public async Task Resume_ClaimOnAnotherPlayersOwnerOnlyEntity_Fails()
    {
        var ownerId = $"vault-owner-{Guid.NewGuid():N}";
        var owner = _fixture.GrainFactory.GetGrain<ISessionManager>(ownerId);
        var ownerSession = Guid.NewGuid();
        Assert.True((await owner.ConnectAsync(ownerSession, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        var subscribed = await owner.SubscribeToEntityAsync(ownerSession, ownerId, StateType, "1.0.0");
        Assert.True(subscribed.Success, subscribed.Error);

        var attackerId = $"vault-attacker-{Guid.NewGuid():N}";
        var attacker = _fixture.GrainFactory.GetGrain<ISessionManager>(attackerId);
        var attackerSession = Guid.NewGuid();
        Assert.True((await attacker.ConnectAsync(attackerSession, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);

        // A full subscribe is refused...
        Assert.False((await attacker.SubscribeToEntityAsync(attackerSession, ownerId, StateType, "1.0.0")).Success);

        // ...and so is a Resume claiming the entity at its current sequence.
        var claims = new List<SubscriptionClaim>
        {
            new() { EntityId = ownerId, StateTypeName = StateType, LastKnownEntitySequence = subscribed.EntitySequenceNumber },
        };
        var resume = await attacker.ConnectAsync(attackerSession, 0, SessionConnectMode.Resume, 0, claims, "1.0.0", 0UL);

        Assert.False(resume.Success);
        Assert.Equal(SessionConnectFailureReason.SubscriptionReclaimFailed, resume.FailureReason);
        Assert.Equal(SubscriptionStatus.Failed, Assert.Single(resume.Subscriptions!).Status);
    }

    [Fact(Timeout = 60_000)]
    public async Task Resume_OwnerReclaimAtSameSequence_StaysContinued()
    {
        var ownerId = $"vault-owner-{Guid.NewGuid():N}";
        var owner = _fixture.GrainFactory.GetGrain<ISessionManager>(ownerId);
        var session = Guid.NewGuid();
        Assert.True((await owner.ConnectAsync(session, 0, SessionConnectMode.StartNew, 0, null, "1.0.0", 0UL)).Success);
        var subscribed = await owner.SubscribeToEntityAsync(session, ownerId, StateType, "1.0.0");
        Assert.True(subscribed.Success, subscribed.Error);

        var claims = new List<SubscriptionClaim>
        {
            new() { EntityId = ownerId, StateTypeName = StateType, LastKnownEntitySequence = subscribed.EntitySequenceNumber },
        };
        var resume = await owner.ConnectAsync(session, 0, SessionConnectMode.Resume, 0, claims, "1.0.0", 0UL);

        Assert.True(resume.Success, resume.Error);
        Assert.Equal(SubscriptionStatus.Continued, Assert.Single(resume.Subscriptions!).Status);
    }
}
