using System;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>When an entity writes its state under each <see cref="PersistencePolicy"/>.</summary>
public class EntityWriteScheduleTests
{
    private readonly TestClock _clock = new();
    private readonly EntityWriteSchedule _writes;

    public EntityWriteScheduleTests() => _writes = new EntityWriteSchedule(_clock);

    private bool Call(PersistencePolicy policy, bool force = false) => _writes.CallCompleted(policy, ref force);

    [Fact]
    public void EveryCall_IsWrittenEachTime()
    {
        Assert.True(Call(PersistencePolicy.EveryCall()));
        _writes.Written();
        Assert.True(Call(PersistencePolicy.EveryCall()));
    }

    [Fact]
    public void EveryNRequests_CountsFromTheLastWrite()
    {
        var policy = PersistencePolicy.EveryNRequests(3);
        Assert.False(Call(policy));
        Assert.False(Call(policy));
        Assert.True(Call(policy));

        _writes.Written();

        Assert.False(_writes.IsDirty);
        Assert.False(Call(policy));
        Assert.True(_writes.IsDirty);
    }

    [Fact]
    public void EveryNMinutes_CountsFromTheLastWrite()
    {
        var policy = PersistencePolicy.EveryNMinutes(5);
        _clock.Now += TimeSpan.FromMinutes(4);
        Assert.False(Call(policy));
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(Call(policy));

        _writes.Written();

        _clock.Now += TimeSpan.FromMinutes(4);
        Assert.False(Call(policy));
    }

    [Fact]
    public void RequestsOrTime_TakesWhicheverComesFirst()
    {
        var policy = PersistencePolicy.RequestsOrTime(2, 5);
        Assert.False(Call(policy));
        Assert.True(Call(policy));

        _writes.Written();

        _clock.Now += TimeSpan.FromMinutes(5);
        Assert.True(Call(policy));
    }

    [Fact]
    public void OnDeactivationOnly_WritesOnlyWhenForced()
    {
        var policy = PersistencePolicy.OnDeactivationOnly();
        Assert.False(Call(policy));
        Assert.True(_writes.IsDirty);
        Assert.True(Call(policy, force: true));
    }

    /// <summary>The write failed, or the call that migrated did: the next call makes up for it.</summary>
    [Fact]
    public void WhatIsOwed_IsWrittenByTheNextCall_WhateverThePolicy()
    {
        var policy = PersistencePolicy.OnDeactivationOnly();
        _writes.Owe();
        Assert.True(_writes.IsDirty);
        Assert.True(Call(policy));
        Assert.True(Call(policy));
        _writes.Written();
        Assert.False(Call(policy));

        _writes.Migrated();
        Assert.False(_writes.IsOwed);
        Assert.True(Call(policy));
        _writes.Written();
        Assert.False(Call(policy));
    }
}
