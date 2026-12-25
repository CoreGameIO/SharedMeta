using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Orleans.Config;
using Xunit;

namespace SharedMeta.IntegrationTests
{
    /// <summary>Who the directory of config versions still tells about a publish.</summary>
    public class ConfigDirectoryGrainTests
    {
        private static readonly TimeSpan Renewal = BroadcastingConfigProvider<object>.RenewInterval;

        private readonly TestClock _clock = new();
        private readonly ConfigDirectoryGrain _grain;

        public ConfigDirectoryGrainTests()
            => _grain = new ConfigDirectoryGrain(new MemoryState(), NullLogger<ConfigDirectoryGrain>.Instance) { Clock = _clock };

        /// <summary>A silo that was killed never unsubscribes, and a call to it reports no error.</summary>
        [Fact]
        public async Task ObserverThatNoLongerRenews_IsForgotten()
        {
            var gone = new Observer();
            var alive = new Observer();
            await _grain.SubscribeAsync(gone);
            await _grain.SubscribeAsync(alive);

            for (var i = 0; i < 10; i++)
            {
                _clock.Now += Renewal;
                await _grain.SubscribeAsync(alive);
            }
            await _grain.RecordPublishAsync(new MetaConfigVersion(1, 0, 1));

            Assert.Empty(gone.Published);
            Assert.Single(alive.Published);
        }

        [Fact]
        public async Task ObserverThatMissedARenewal_IsStillTold()
        {
            var observer = new Observer();
            await _grain.SubscribeAsync(observer);

            _clock.Now += Renewal * 3;
            await _grain.RecordPublishAsync(new MetaConfigVersion(1, 0, 1));

            Assert.Single(observer.Published);
        }

        [Fact]
        public async Task ObserverThatComesBack_IsToldAgain()
        {
            var observer = new Observer();
            await _grain.SubscribeAsync(observer);
            _clock.Now += Renewal * 20;
            await _grain.RecordPublishAsync(new MetaConfigVersion(1, 0, 1));

            await _grain.SubscribeAsync(observer);
            await _grain.RecordPublishAsync(new MetaConfigVersion(1, 0, 2));

            Assert.Equal(new[] { new MetaConfigVersion(1, 0, 2) }, observer.Published);
        }

        private sealed class Observer : IConfigUpdateObserver
        {
            public readonly List<MetaConfigVersion> Published = new();
            public Task OnConfigPublished(MetaConfigVersion version) { Published.Add(version); return Task.CompletedTask; }
            public Task OnConfigUnpublished(MetaConfigVersion version) => Task.CompletedTask;
        }

        private sealed class MemoryState : IPersistentState<ConfigDirectoryGrainState>
        {
            public ConfigDirectoryGrainState State { get; set; } = new();
            public string? Etag => null;
            public bool RecordExists => true;
            public Task ClearStateAsync() => Task.CompletedTask;
            public Task WriteStateAsync() => Task.CompletedTask;
            public Task ReadStateAsync() => Task.CompletedTask;
        }
    }
}
