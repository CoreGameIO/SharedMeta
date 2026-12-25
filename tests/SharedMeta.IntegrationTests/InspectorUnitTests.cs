using System.Text.Json.Nodes;
using SharedMeta.Inspector;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>Inspector pieces that need no cluster: JSON encoding, redaction, store eviction.</summary>
public class InspectorUnitTests
{
    private sealed class Account
    {
        public string Name = "ann";
        public string AuthToken = "abc";
        public Dictionary<string, int> Scores = new() { ["level"] = 3, ["secretBonus"] = 9 };
        public Dictionary<(int X, int Y), string> Cells = new() { [(1, 2)] = "tree" };
        public Dictionary<int, string> ById = new() { [7] = "seven" };
        public byte[] Blob = new byte[1000];
        public Account? Self;
    }

    [Fact]
    public void Json_RedactsMembersAndKeys_AndSurvivesAwkwardShapes()
    {
        var json = new MetaJson(new[] { "*token*", "*secret*" }, maxBinaryBytes: 16);
        var account = new Account();
        account.Self = account;

        var node = json.ToNode(account)!.AsObject();

        Assert.Equal("ann", node["Name"]!.GetValue<string>());
        Assert.Equal("***", node["AuthToken"]!.GetValue<string>());
        Assert.Equal(3, node["Scores"]!["level"]!.GetValue<int>());
        Assert.Equal("***", node["Scores"]!["secretBonus"]!.GetValue<string>());
        Assert.Equal("seven", node["ById"]!["7"]!.GetValue<string>());
        var cell = Assert.Single(node["Cells"]!.AsArray())!;
        Assert.Equal("tree", cell["Value"]!.GetValue<string>());
        Assert.Equal(1000, node["Blob"]!["_bytes"]!.GetValue<int>());
        Assert.Null(node["Self"]); // cycle ignored
    }

    [Fact]
    public void Store_EvictsOldestAndCleansEveryIndex()
    {
        var store = new InMemoryEventStore(maxEvents: 3, maxBytes: long.MaxValue);
        var events = Enumerable.Range(0, 5).Select(i => new MetaInspectorEvent
        {
            Kind = InspectorEventKinds.CallCompleted,
            EntityKey = "S:e" + (i % 2),
            CallId = "c" + i,
            CallerId = "p" + i,
            Service = "ISvc",
            Method = "M",
        }).ToList();
        store.WriteAsync(events);

        Assert.Equal(3, store.Count);
        Assert.Equal(2, store.Evicted);
        Assert.Empty(store.Query(new InspectorQuery { CallId = "c0" }));
        Assert.Empty(store.Query(new InspectorQuery { PlayerId = "p1" }));
        Assert.Equal(new[] { "c2", "c4" }, store.Query(new InspectorQuery { EntityKey = "S:e0" }).Select(e => e.CallId));
        Assert.Equal(3, store.Query(new InspectorQuery { Method = "ISvc.M" }).Count);
        Assert.Contains(store.Entities(), e => e.EntityKey == "S:e1" && e.Events == 1);
    }

    [Fact]
    public void Store_AppliesEveryFilter_AndIndexesFoldedRecipients()
    {
        var store = new InMemoryEventStore(maxEvents: 3, maxBytes: long.MaxValue);
        store.WriteAsync(new[]
        {
            new MetaInspectorEvent { Kind = InspectorEventKinds.CallCompleted, StateType = "S", EntityId = "e1", EntityKey = "S:e1", CallId = "c1", CallerId = "alice" },
            new MetaInspectorEvent { Kind = InspectorEventKinds.CallCompleted, StateType = "S", EntityId = "e1", EntityKey = "S:e1", CallId = "c2", CallerId = "bob" },
            new MetaInspectorEvent { Kind = InspectorEventKinds.BroadcastSent, StateType = "S", EntityId = "e1", EntityKey = "S:e1", CallId = "c2", TargetPlayers = new() { "carol", "dan" } },
        });

        Assert.Equal(new[] { "c1" }, store.Query(new InspectorQuery { EntityKey = "S:e1", PlayerId = "alice" }).Select(e => e.CallId));
        Assert.Single(store.Query(new InspectorQuery { CallId = "c2", PlayerId = "bob" }));
        Assert.Empty(store.Query(new InspectorQuery { CallId = "c1", EntityKey = "S:e2" }));
        Assert.Single(store.Query(new InspectorQuery { PlayerId = "dan" }));
        Assert.Empty(store.Query(new InspectorQuery { StateType = "T" }));
        Assert.Equal(3, store.Query(new InspectorQuery { StateType = "S" }).Count);

        // Evicting the broadcast must clean the recipients' index too.
        store.WriteAsync(Enumerable.Range(0, 3).Select(i => new MetaInspectorEvent { Kind = InspectorEventKinds.CallCompleted, EntityKey = "S:x" + i }).ToList());
        Assert.Empty(store.Query(new InspectorQuery { PlayerId = "dan" }));
    }

    [Fact]
    public async Task WatchAtOff_DoesNotKeepTheInspectorActive()
    {
        await using var runtime = new InspectorRuntime();
        var gate = (SharedMeta.Server.Core.Telemetry.IMetaCallObservationGate)runtime.ServerObserver;
        runtime.UpdateCaptureSettings(s => s.WatchedEntities["e"] = InspectorLevel.Off);
        Assert.False(gate.ObservesCalls);
        runtime.UpdateCaptureSettings(s => s.WatchedEntities["e"] = InspectorLevel.Ids);
        Assert.True(gate.ObservesCalls);
    }

    private static async Task<bool> TurnsOffAsync(InspectorRuntime runtime, Action? meanwhile = null)
    {
        for (int i = 0; i < 100 && runtime.GetCaptureSettings().Level != InspectorLevel.Off; i++)
        {
            meanwhile?.Invoke();
            await Task.Delay(30);
        }
        return runtime.GetCaptureSettings().Level == InspectorLevel.Off;
    }

    private static InspectorOptions Capped(InspectorLevel level = InspectorLevel.Off) => new()
    {
        Capture = new InspectorCaptureSettings { Level = level },
        MaxGlobalCaptureDuration = TimeSpan.FromMilliseconds(300),
    };

    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_HoldsForTheConfiguredLevel()
    {
        await using var runtime = new InspectorRuntime(Capped(InspectorLevel.Full));
        Assert.True(await TurnsOffAsync(runtime));
    }

    /// <summary>A process without a cap raised the level: the shared settings carry no deadline.</summary>
    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_IsNotExtendedBySharedSettingsWithoutADeadline()
    {
        await using var runtime = new InspectorRuntime(Capped());
        var shared = new SharedSettings { Settings = { Level = InspectorLevel.Full } };
        runtime.UseControlChannel(shared);

        runtime.SetCaptureSettings(shared.Settings);
        // Every change of the shared settings arrives here, a watch added elsewhere included.
        Assert.True(await TurnsOffAsync(runtime, () => { if (shared.Updates == 0) runtime.SetCaptureSettings(shared.Settings); }));
        // Off here first, then for everybody.
        for (int i = 0; i < 100 && shared.Updates == 0; i++) await Task.Delay(20);
        Assert.Equal(InspectorLevel.Off, shared.Settings.Level);
        Assert.Equal(1, shared.Updates);
    }

    /// <summary>The shared settings come again after the cap has passed and before its timer has woken up.</summary>
    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_EndsTheSharedCaptureAlsoWhenTheSettingsArriveAtItsEnd()
    {
        for (int round = 0; round < 20; round++)
        {
            await using var runtime = new InspectorRuntime(new InspectorOptions { MaxGlobalCaptureDuration = TimeSpan.FromMilliseconds(30) });
            var shared = new SharedSettings { Settings = { Level = InspectorLevel.Full } };
            runtime.UseControlChannel(shared);
            var raised = shared.Settings;
            await Task.Run(() =>
            {
                do runtime.SetCaptureSettings(raised);
                while (runtime.GetCaptureSettings().Level != InspectorLevel.Off);
            });
            for (int i = 0; i < 100 && shared.Updates == 0; i++) await Task.Delay(10);
            Assert.Equal(InspectorLevel.Off, shared.Settings.Level);
        }
    }

    /// <summary>The level was raised with a deadline of its own, later than the cap of this process allows.</summary>
    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_IsNotExtendedByALaterSharedDeadline()
    {
        await using var runtime = new InspectorRuntime(Capped());
        var asked = DateTime.UtcNow.AddMinutes(15);
        var shared = new SharedSettings { Settings = { Level = InspectorLevel.Full, GlobalLevelExpiresAtUtc = asked } };
        runtime.UseControlChannel(shared);
        runtime.SetCaptureSettings(shared.Settings);
        var ends = runtime.GetCaptureSettings().GlobalLevelExpiresAtUtc;
        Assert.True(ends < asked);

        // A watch added elsewhere brings the same capture again.
        await Task.Delay(50);
        runtime.SetCaptureSettings(shared.Settings);
        Assert.Equal(ends, runtime.GetCaptureSettings().GlobalLevelExpiresAtUtc);

        Assert.True(await TurnsOffAsync(runtime));
        for (int i = 0; i < 100 && shared.Updates == 0; i++) await Task.Delay(20);
        Assert.Equal(InspectorLevel.Off, shared.Settings.Level);
        await Task.Delay(100);
        Assert.Equal(InspectorLevel.Off, runtime.GetCaptureSettings().Level);

        // Raised again, it runs again.
        runtime.SetCaptureSettings(new InspectorCaptureSettings { Level = InspectorLevel.Full });
        Assert.Equal(InspectorLevel.Full, runtime.GetCaptureSettings().Level);
    }

    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_HoldsWhileTheSharedSettingsCannotBeWritten()
    {
        await using var runtime = new InspectorRuntime(Capped());
        var shared = new SharedSettings { Settings = { Level = InspectorLevel.Full, GlobalLevelExpiresAtUtc = DateTime.UtcNow.AddMinutes(15) }, Unreachable = true };
        runtime.UseControlChannel(shared);
        runtime.SetCaptureSettings(shared.Settings);

        Assert.True(await TurnsOffAsync(runtime));
        Assert.Equal(InspectorLevel.Full, shared.Settings.Level);
        runtime.UpdateCaptureSettings(s => s.BroadcastPerSubscriber = true);

        shared.Unreachable = false;
        for (int i = 0; i < 200 && shared.Settings.Level != InspectorLevel.Off; i++) await Task.Delay(30);
        Assert.Equal(InspectorLevel.Off, shared.Settings.Level);
    }

    /// <summary>A silo that hears of the renewal late must not end the capture for everybody.</summary>
    [Fact(Timeout = 30_000)]
    public async Task CaptureCap_LeavesACaptureRenewedElsewhere()
    {
        await using var runtime = new InspectorRuntime(Capped());
        var shared = new SharedSettings
        {
            Settings = { Level = InspectorLevel.Full, GlobalLevelExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(100) },
        };
        runtime.UseControlChannel(shared);
        runtime.SetCaptureSettings(shared.Settings);
        shared.Settings.GlobalLevelExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);

        for (int i = 0; i < 100 && shared.Updates == 0; i++) await Task.Delay(20);
        Assert.Equal(1, shared.Updates);
        Assert.Equal(InspectorLevel.Full, shared.Settings.Level);
    }

    private sealed class SharedSettings : IInspectorControlChannel
    {
        public InspectorCaptureSettings Settings = new();
        public volatile bool Unreachable;
        public volatile int Updates;

        public Task<InspectorCaptureSettings> UpdateAsync(Action<InspectorCaptureSettings> change, CancellationToken cancellationToken)
        {
            if (Unreachable) throw new IOException("the broker is away");
            var next = Settings.Clone();
            change(next);
            Settings = next;
            Updates++;
            return Task.FromResult(next.Clone());
        }

        public Task WatchAsync(Action<InspectorCaptureSettings> apply, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void Path_SelectsIntoState()
    {
        var state = JsonNode.Parse("{\"Inventory\":{\"Items\":[{\"Count\":4}]}}");
        Assert.Equal(4, InspectorService.Select(state, "inventory.items[0].count")!.GetValue<int>());
        Assert.Null(InspectorService.Select(state, "Inventory.Items[3]"));
    }
}
