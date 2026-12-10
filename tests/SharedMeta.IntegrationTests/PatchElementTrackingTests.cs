using SharedMeta.Core;
using SharedMeta.Core.Patch;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Writes into state objects through a helper (tracked copy), a project adapter, a forwarded method
/// of the object and a non-partial helper (raw fallback). The observer receives only the patch, so
/// every change must be in it; the wrapper-level tests check what the patch carries.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class PatchElementTrackingTests
{
    private readonly TestClusterFixture _fixture;
    private readonly IMetaSerializer _serializer = new MemoryPackMetaSerializer();

    public PatchElementTrackingTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task ServerPatch_EachKindOfWrite_ReachesObserver()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var caller = new TestClientSetup(server);
        await using var observer = new TestClientSetup(server);
        await caller.ConnectAsync();
        await observer.ConnectAsync();

        var entityId = $"records_{Guid.NewGuid():N}";
        var callerResolver = caller.CreateResolver();
        var api = await callerResolver.GetServiceAsync<RecordsServiceApiClient>(entityId);
        var observerResolver = observer.CreateResolver();
        await observerResolver.GetServiceAsync<RecordsServiceApiClient>(entityId);

        // Wait on OnMutated for all 7 patches rather than polling Records["a"].Xp:
        // WorkAsync updates Records["a"] (Xp before Note) and State.Total in one patch,
        // so polling Xp == 3 can observe the state mid-patch before Note and Total apply.
        var observerContainer = observerResolver.GetStateContainer<RecordsState>(entityId);
        var observerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int observerMutations = 0;
        observerContainer.OnMutated += () =>
        {
            if (Interlocked.Increment(ref observerMutations) >= 7)
                observerDone.TrySetResult();
        };

        await api.MainGrantAsync(150, 7);   // tracked helper copy
        await api.MainGemAsync();           // adapter
        await api.MainXpAsync(3);           // forwarded method of the record
        await api.MainNoteAsync("hello");   // non-partial helper: raw fallback
        await api.MainTotalAsync();         // read-only helper: raw, unmarked

        await api.AddRecordAsync("a");
        await api.WorkAsync("a", gold: 150, ore: 7, xp: 3, note: "rich");

        await observerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var resolver in new[] { callerResolver, observerResolver })
        {
            var state = resolver.GetState<RecordsState>(entityId);
            var main = state.Main;
            Assert.Equal(150, main.Gold);
            Assert.Equal(7, main.Bag[BagItem.Ore]);
            Assert.Equal(1, main.Bag[BagItem.Gem]);
            Assert.Equal(3, main.Xp);
            Assert.Equal("hello", main.Note);

            var record = state.Records["a"];
            Assert.Equal(150, record.Gold);
            Assert.Equal(3, record.Xp);
            Assert.Equal("rich", record.Note);
            Assert.Equal(150, state.Total); // Work: Sum over Records
        }
    }

    // ---- What the patch carries ----

    [Fact]
    public void TrackedHelperCopy_RecordsOnlyTheFieldsItWrites()
    {
        var (state, root, wrapper) = Track();
        RecordHelpers.Grant(wrapper.Main, 5, 2);     // resolves to the generated wrapper overload
        root.Prune();

        var main = Child(root, 2);
        Assert.Equal(new long[] { 0, 2 }, main.Children!.Select(c => c.FieldId).OrderBy(i => i));  // Gold, Bag
        ApplyAndCompare(state, root);
    }

    [Fact]
    public void Adapter_RecordsTheAdaptedMemberOnly()
    {
        var (state, root, wrapper) = Track();
        wrapper.Main.Bag[BagItem.Fuel] += 4;
        root.Prune();

        var main = Child(root, 2);
        Assert.Equal(2, Assert.Single(main.Children!).FieldId);
        ApplyAndCompare(state, root);
    }

    [Fact]
    public void ForwardedReadOnlyMethod_MarksNothing()
    {
        var (_, root, wrapper) = Track();
        Assert.False(wrapper.Main.IsRich());
        root.Prune();
        Assert.False(root.HasChanges);
    }

    [Fact]
    public void RawFallback_ShipsEveryFieldOfTheObject_WithFinalValues()
    {
        var (state, root, wrapper) = Track();
        TrackedRecord raw = wrapper.Main;            // [PatchFallback] conversion
        raw.Note = "later";                          // written after the conversion: still in the patch
        raw.Bag[BagItem.Ore] = 9;
        root.Prune();

        var main = Child(root, 2);
        Assert.Equal(new long[] { 0, 1, 2, 3 }, main.Children!.Select(c => c.FieldId).OrderBy(i => i));
        ApplyAndCompare(state, root);
    }

    [Fact]
    public void WriteUnderWholeMarkedObject_IsNotRecordedTwice()
    {
        var (state, root, wrapper) = Track();
        TrackedRecord raw = wrapper.Main;            // whole, deferred
        wrapper.Main.Gold = 7;                       // would otherwise add a child on top of the final value
        raw.Gold = 8;                                // final value: 8
        root.Prune();

        var gold = Child(Child(root, 2), 0);
        Assert.Null(gold.Children);
        ApplyAndCompare(state, root);
        Assert.Equal(8, state.Main.Gold);
    }

    private (RecordsState State, PatchNode Root, RecordsStatePatchWrapper Wrapper) Track()
    {
        var state = new RecordsState();
        state.Main.Gold = 1;
        var root = new PatchNode { FieldId = -1 };
        return (state, root, new RecordsStatePatchWrapper(state, root, _serializer));
    }

    private void ApplyAndCompare(RecordsState original, PatchNode root)
    {
        // The receiver starts from the state before the call: replay the patch onto a fresh copy of it.
        var before = new RecordsState();
        before.Main.Gold = 1;
        var patch = PatchCodec.Decode(PatchCodec.Encode(root));
        RecordsStatePatchApplier.Apply(before, patch, _serializer);
        Assert.Equal(_serializer.Pack(original).ToArray(), _serializer.Pack(before).ToArray());
    }

    private static PatchNode Child(PatchNode node, long fieldId)
        => node.Children!.Single(c => c.Kind == PatchChildKind.Field && c.FieldId == fieldId);
}
