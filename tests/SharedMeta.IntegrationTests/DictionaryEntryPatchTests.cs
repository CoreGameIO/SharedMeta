using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Patch;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Dictionary changes travel per entry: a write into a value carries the written fields under the
/// entry's key, setting or removing an entry carries that entry, and only Clear / raw access ship
/// the whole dictionary. Every test replays the patch onto the state before the call and compares.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class DictionaryEntryPatchTests
{
    private readonly TestClusterFixture _fixture;
    private readonly IMetaSerializer _serializer = new MemoryPackMetaSerializer();

    public DictionaryEntryPatchTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task RemoveReplaceAndScalarEntries_ReachEveryClient()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await using var observer = new TestClientSetup(server);
        await caller.ConnectAsync();
        await observer.ConnectAsync();

        var entityId = $"roster_{Guid.NewGuid():N}";
        var callerResolver = caller.CreateResolver();
        var api = await callerResolver.GetServiceAsync<RosterServiceApiClient>(entityId);
        var observerResolver = observer.CreateResolver();
        await observerResolver.GetServiceAsync<RosterServiceApiClient>(entityId);

        // Wait on OnMutated for all 7 broadcasts rather than polling Counters:
        // !Counters.ContainsKey("y") && Counters.ContainsKey("x") is already true after call #4
        // (Count("x") #1), before calls #5-#7 even land on observer.
        var observerContainer = observerResolver.GetStateContainer<RosterState>(entityId);
        var observerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int observerMutations = 0;
        observerContainer.OnMutated += () =>
        {
            if (Interlocked.Increment(ref observerMutations) >= 7)
                observerDone.TrySetResult();
        };

        await api.SeedAsync();
        await api.DismissAsync("b");
        await api.HireAsync("c", 33);
        await api.CountAsync("x");
        await api.CountAsync("x");
        await api.CountAsync("y");
        await api.UncountAsync("y");

        await observerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var resolver in new[] { callerResolver, observerResolver })
        {
            var state = resolver.GetState<RosterState>(entityId);
            Assert.Equal(new[] { "a", "c" }, state.ById.Keys.OrderBy(k => k));
            Assert.Equal(100, state.ById["a"].Hp);
            Assert.Equal(33, state.ById["c"].Hp);
            Assert.Equal(2, state.Counters["x"]);
            Assert.False(state.Counters.ContainsKey("y"));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task DeepStateCheck_SameContentInAnotherOrder_IsNotADesync_ButOtherContentIs()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        var deep = new DeepStateRecorder();
        await using var client = new TestClientSetup(server, diagnostics: deep);
        await client.ConnectAsync();
        var entityId = $"roster_{Guid.NewGuid():N}";
        var resolver = client.CreateResolver();
        var api = await resolver.GetServiceAsync<RosterServiceApiClient>(entityId);

        await api.SeedAsync();
        await api.ShuffleAsync();
        await WaitUntilAsync(() => resolver.GetState<RosterState>(entityId).ById.ContainsKey("d"));
        // The server holds d, a; the client a, d — different serialized bytes, same content.
        Assert.Equal(new[] { "a", "d" }, resolver.GetState<RosterState>(entityId).ById.Keys);

        await api.TouchAsync();
        await Task.Delay(200);
        Assert.Empty(deep.Desyncs);

        // Control: a real difference is still caught.
        resolver.GetState<RosterState>(entityId).ById["a"].Hp = -5;
        await api.TouchAsync();
        await WaitUntilAsync(() => deep.Desyncs.Count > 0);
        Assert.Equal(SnapshotTiming.Before, Assert.Single(deep.Desyncs));
    }

    private sealed class DeepStateRecorder : IDesyncDiagnostics
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<SnapshotTiming> Queue = new();
        public List<SnapshotTiming> Desyncs => Queue.ToList();

        public void OnDeepStateDesync<TState>(string entityId, byte[] clientStateBytes, byte[] serverStateBytes,
            SnapshotTiming timing, long timestampTicks) where TState : class => Queue.Enqueue(timing);

        public void OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult) { }
        public void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) { }
        public void OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta) { }
        public Task<StateComparisonResult> CompareFullStateAsync(string entityId)
            => Task.FromResult(new StateComparisonResult { IsMatch = true });
    }

    // ---- What the patch carries ----

    [Fact]
    public void WriteIntoValue_CarriesOnlyTheWrittenField_UnderTheKey()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["a"].Hp -= 10;
        wrapper.ById["b"].Name.ToString();           // read only: no entry
        root.Prune();

        var dict = Field(root, 0);
        Assert.Null(dict.Value);
        var entry = Assert.Single(dict.Children!);
        Assert.Equal(PatchChildKind.EntryByKey, entry.Kind);
        Assert.Equal("a", _serializer.Unpack<string>(entry.Key!));
        Assert.Null(entry.Value);
        Assert.Equal(0, Assert.Single(entry.Children!).FieldId);   // Hp, not Name
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void ReplaceThenWrite_CarriesTheFinalValue_Once()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["a"] = new RosterHero { Hp = 1, Name = "a2" };
        wrapper.ById["a"].Hp = 7;
        root.Prune();

        var entry = Assert.Single(Field(root, 0).Children!);
        Assert.Null(entry.Children);
        Assert.Equal(7, _serializer.Unpack<RosterHero>(entry.Value!)!.Hp);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void WriteThenReplace_DropsTheWritesIntoTheOldValue()
    {
        var (state, before, root, wrapper) = Track();
        var old = wrapper.ById["a"];
        old.Hp = 5;
        wrapper.ById["a"] = new RosterHero { Hp = 9, Name = "new" };
        old.Hp = 6;                                   // the old object is out of the dictionary
        root.Prune();

        var entry = Assert.Single(Field(root, 0).Children!);
        Assert.Null(entry.Children);
        Assert.Equal(9, _serializer.Unpack<RosterHero>(entry.Value!)!.Hp);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void Remove_CarriesTheKeyOnly()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["a"].Hp = 1;
        wrapper.ById.Remove("a");
        wrapper.ById["b"].Hp = 2;
        root.Prune();

        var entries = Field(root, 0).Children!;
        Assert.Equal(2, entries.Count);
        var a = entries.Single(e => _serializer.Unpack<string>(e.Key!) == "a");
        Assert.Equal(PatchChildKind.EntryRemoved, a.Kind);
        Assert.Null(a.Value);
        Assert.Null(a.Children);
        var b = entries.Single(e => _serializer.Unpack<string>(e.Key!) == "b");
        Assert.Equal(PatchChildKind.EntryByKey, b.Kind);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void AddedKey_TravelsAsOneEntry()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById.Remove("a");
        wrapper.ById["b"].Hp = 2;
        wrapper.ById.Add("c", new RosterHero { Hp = 3, Name = "c" });
        wrapper.ById["c"].Name = "c2";                                  // in the entry's final value
        root.Prune();

        var dict = Field(root, 0);
        Assert.Null(dict.Value);
        Assert.Equal(3, dict.Children!.Count);
        var c = dict.Children.Single(e => _serializer.Unpack<string>(e.Key!) == "c");
        Assert.Null(c.Children);
        Assert.Equal("c2", _serializer.Unpack<RosterHero>(c.Value!)!.Name);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void Clear_TravelsAsAClear_FollowedByLaterEntries()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["a"].Hp = 1;
        wrapper.ById.Clear();
        wrapper.ById["z"] = new RosterHero { Hp = 3, Name = "z" };
        root.Prune();

        var dict = Field(root, 0);
        Assert.Null(dict.Value);
        Assert.Equal(PatchListOpKind.Clear, Assert.Single(dict.StructuralOps!).Kind);
        Assert.Equal("z", _serializer.Unpack<string>(Assert.Single(dict.Children!).Key!));
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void Clear_AfterAssigningADictionary_DoesNotShipTheAssignedOne()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById = new Dictionary<string, RosterHero> { ["n"] = new RosterHero { Hp = 4, Name = "n" } };
        wrapper.ById.Clear();
        wrapper.ById["z"] = new RosterHero { Hp = 3, Name = "z" };
        root.Prune();

        var dict = Field(root, 0);
        Assert.Null(dict.Value);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void EntriesAreOrderedByKey_NotByTheOrderTheyWereTouched()
    {
        PatchNode Patch(bool reversed)
        {
            var (_, _, root, wrapper) = Track(reversed);
            foreach (var hero in wrapper.ById.Values) hero.Hp += 1;
            wrapper.Counters["x"] = 5;
            wrapper.Counters["old"] = 6;
            root.Prune();
            return root;
        }

        // Deep desync compares the packed patches of two copies that enumerate differently.
        Assert.Equal(PatchCodec.Encode(Patch(false)), PatchCodec.Encode(Patch(true)));
    }

    [Fact]
    public void WholeDictionary_IsPackedInKeyOrder()
    {
        byte[] Whole(bool reversed)
        {
            var (_, _, root, wrapper) = Track(reversed);
            Dictionary<string, RosterHero> raw = wrapper.ById;   // whole dictionary
            raw["a"].Hp = 1;
            root.Prune();
            return Field(root, 0).Value!;
        }

        Assert.Equal(Whole(false), Whole(true));
    }

    [Fact]
    public void RawDictionary_ShipsTheWholeDictionary()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["a"].Hp = 1;
        Dictionary<string, RosterHero> raw = wrapper.ById;   // [PatchFallback]
        raw["b"].Hp = 2;                                     // untracked write: in the whole value
        root.Prune();

        var dict = Field(root, 0);
        Assert.Null(dict.Children);
        Assert.NotNull(dict.Value);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void AssignedDictionary_ThenEntryWrites_ApplyOnTopOfIt()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById = new Dictionary<string, RosterHero> { ["n"] = new RosterHero { Hp = 4, Name = "n" } };
        wrapper.ById["n"].Hp = 8;
        wrapper.ById.Remove("missing");
        root.Prune();

        var dict = Field(root, 0);
        Assert.NotNull(dict.Value);
        Assert.Single(dict.Children!);
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void ScalarDictionary_SetAndRemove_TravelPerEntry()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.Counters["x"] = 1;
        wrapper.Counters["x"] = 2;
        wrapper.Counters.Remove("old");
        root.Prune();

        var counters = Field(root, 3);
        Assert.Null(counters.Value);
        Assert.Equal(2, counters.Children!.Count);    // x = 2, old removed
        Assert.Equal(2, _serializer.Unpack<int>(counters.Children.Single(e => e.Kind == PatchChildKind.EntryByKey).Value!));
        ApplyAndCompare(state, before, root);
    }

    [Fact]
    public void EntryReadBeforeIntermediatePrune_IsFoundAgain()
    {
        var (state, before, root, wrapper) = Track();
        wrapper.ById["b"].Hp = 1;                     // keeps the dictionary node in the tree
        _ = wrapper.ById["a"].Hp;                     // read only: pruned
        root.Prune();
        Assert.Single(Field(root, 0).Children!);

        wrapper.ById["a"].Hp = 42;                    // the indexed node goes back into the tree
        root.Prune();
        Assert.Equal(2, Field(root, 0).Children!.Count);
        ApplyAndCompare(state, before, root);
    }

    // ---- Diagnostics ----

    [Fact]
    public void Differ_TellsEntriesApartByKey()
    {
        PatchNode Patch(Action<RosterStatePatchWrapper> write)
        {
            var (_, _, root, wrapper) = Track();
            write(wrapper);
            root.Prune();
            return PatchCodec.Decode(PatchCodec.Encode(root));
        }

        var server = Patch(w => { w.ById["a"].Hp = 1; w.ById["b"].Hp = 2; });
        Assert.Empty(PatchNodeDiffer.Compare(server, Patch(w => { w.ById["a"].Hp = 1; w.ById["b"].Hp = 2; })));

        var diff = Assert.Single(PatchNodeDiffer.Compare(server, Patch(w => { w.ById["a"].Hp = 1; w.ById["b"].Hp = 3; })));
        Assert.Equal(PatchDiffType.Modified, diff.Type);
        Assert.StartsWith("0.{", diff.FieldPath);

        var removed = PatchNodeDiffer.Compare(server, Patch(w => { w.ById["a"].Hp = 1; w.ById.Remove("b"); }));
        Assert.Equal(PatchDiffType.Modified, Assert.Single(removed).Type);
    }

    [Fact]
    public void Renderer_ShowsDecodedKeys()
    {
        var (_, _, root, wrapper) = Track();
        wrapper.ById["a"].Hp = 1;
        wrapper.ById.Remove("b");
        wrapper.Counters["x"] = 5;
        root.Prune();

        var json = PatchTextRenderer.ToJson(root, RosterStatePatchSchema.Instance, _serializer);
        Assert.Contains("\"a\": {", json);
        Assert.Contains("\"Hp\": 1", json);
        Assert.Contains("\"b\": \"<removed>\"", json);
        Assert.Contains("\"x\": 5", json);
    }

    [Fact]
    public void Renderer_ClearedAndRefilledDictionary_IsValidJson()
    {
        var (_, _, root, wrapper) = Track();
        wrapper.Counters.Clear();
        wrapper.Counters["x"] = 5;
        root.Prune();

        var json = PatchTextRenderer.ToJson(root, RosterStatePatchSchema.Instance, _serializer);

        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        var counters = parsed.RootElement.GetProperty("Counters");
        Assert.Equal(5, counters.GetProperty("entries").GetProperty("x").GetInt32());
        Assert.Equal(1, counters.GetProperty("ops").GetArrayLength());
    }

    // The receiver ("before") holds the same content with its dictionaries in reverse order, as a
    // client rebuilt from a snapshot may: nothing in the patch may depend on iteration order.
    private (RosterState State, RosterState Before, PatchNode Root, RosterStatePatchWrapper Wrapper) Track(bool reversed = false)
    {
        var state = new RosterState
        {
            ById =
            {
                ["a"] = new RosterHero { Hp = 100, Name = "a" },
                ["b"] = new RosterHero { Hp = 80, Name = "b" },
            },
            Counters = { ["old"] = 9, ["x"] = 0 },
        };
        if (reversed) state = Reverse(state);
        var before = Reverse(state);
        var root = new PatchNode(-1);
        return (state, before, root, new RosterStatePatchWrapper(state, root, _serializer));
    }

    private RosterState Reverse(RosterState state)
    {
        var copy = _serializer.Unpack<RosterState>(_serializer.Pack(state).ToArray())!;
        copy.ById = copy.ById.Reverse().ToDictionary(kv => kv.Key, kv => kv.Value);
        copy.Counters = copy.Counters.Reverse().ToDictionary(kv => kv.Key, kv => kv.Value);
        return copy;
    }

    // Same content: equal canonical hashes, and equal bytes once dictionaries are in key order.
    private void ApplyAndCompare(RosterState after, RosterState before, PatchNode root)
    {
        var patch = PatchCodec.Decode(PatchCodec.Encode(root));
        RosterStatePatchApplier.Apply(before, patch, _serializer);
        Assert.Equal(RosterStateCanonicalHash.Compute(after, _serializer), RosterStateCanonicalHash.Compute(before, _serializer));
        Assert.Equal(_serializer.Pack(Sorted(after)).ToArray(), _serializer.Pack(Sorted(before)).ToArray());
    }

    private RosterState Sorted(RosterState state)
    {
        var copy = _serializer.Unpack<RosterState>(_serializer.Pack(state).ToArray())!;
        copy.ById = copy.ById.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value);
        copy.Counters = copy.Counters.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value);
        return copy;
    }

    private static PatchNode Field(PatchNode node, long fieldId)
        => node.Children!.Single(c => c.Kind == PatchChildKind.Field && c.FieldId == fieldId);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }
}
