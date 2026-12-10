using SharedMeta.Core.Patch;
using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// ServerPatch writes into a dictionary value or an array element whose type has a patch wrapper.
/// They used to change only the server's state — the patch stayed empty and every client kept the
/// old value for good.
/// </summary>
[Collection(TestClusterCollection.Name)]
public class CollectionElementPatchTests
{
    private readonly TestClusterFixture _fixture;

    public CollectionElementPatchTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task ElementWrites_ThroughIndexerTryGetValuesAndArray_ReachEveryClient()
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

        // Wait on OnMutated for all 5 broadcasts so observer has finished applying every patch
        // with a proper happens-before barrier before reading ById and Slots.
        var observerContainer = observerResolver.GetStateContainer<RosterState>(entityId);
        var observerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int observerMutations = 0;
        observerContainer.OnMutated += () =>
        {
            if (Interlocked.Increment(ref observerMutations) >= 5)
                observerDone.TrySetResult();
        };

        await api.SeedAsync();
        await api.DamageAsync("a", 10);          // indexer
        await api.DamageViaTryGetAsync("b", 5);  // TryGetValue
        await api.DamageAllAsync(1);             // Values
        await api.DamageSlotAsync(0, 7);         // array element

        await observerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var resolver in new[] { callerResolver, observerResolver })
        {
            var state = resolver.GetState<RosterState>(entityId);
            Assert.Single(state.Slots);
            Assert.Equal(43, state.Slots[0].Hp);
            Assert.Equal(89, state.ById["a"].Hp);
            Assert.Equal(74, state.ById["b"].Hp);
        }
    }

    [Fact]
    public void ElementOnlyRead_LeavesTheCollectionOutOfThePatch()
    {
        var serializer = new SharedMeta.Serialization.MemoryPack.MemoryPackMetaSerializer();
        var state = new RosterState { ById = { ["a"] = new RosterHero { Hp = 100 } } };
        var root = new PatchNode(-1);
        var wrapper = new RosterStatePatchWrapper(state, root, serializer);

        var hp = wrapper.ById["a"].Hp;
        root.Prune();
        Assert.Equal(100, hp);
        Assert.Null(root.Children);

        wrapper.ById["a"].Hp = 90;
        root.Prune();
        var collection = Assert.Single(root.Children!);
        Assert.Null(collection.Value);
        var entry = Assert.Single(collection.Children!);
        Assert.Equal(PatchChildKind.EntryByKey, entry.Kind);
        Assert.Equal(90, serializer.Unpack<int>(Assert.Single(entry.Children!).Value!));
    }

    [Fact]
    public void Differ_ReportsListOpStreams()
    {
        static PatchNode WithInsert(byte element)
        {
            var root = new PatchNode(-1);
            root.GetOrCreateFieldChild(3).AddStructuralOp(new PatchListOp
            {
                Kind = PatchListOpKind.Insert,
                Index = 0,
                ElementBytes = new[] { element },
            });
            return root;
        }

        Assert.Empty(PatchNodeDiffer.Compare(WithInsert(1), WithInsert(1)));

        var modified = Assert.Single(PatchNodeDiffer.Compare(WithInsert(1), WithInsert(2)));
        Assert.Equal("3#ops", modified.FieldPath);
        Assert.Equal(PatchDiffType.Modified, modified.Type);

        var serverOnly = Assert.Single(PatchNodeDiffer.Compare(WithInsert(1), null));
        Assert.Equal(PatchDiffType.OnlyServer, serverOnly.Type);
    }

    [Fact]
    public void Differ_ComparesChangesLayeredOnAWholeValue()
    {
        // `State.Sub = x; State.Sub.Hp = …`: the sub node carries a value and a field change on top.
        static PatchNode Patch(byte hp)
        {
            var root = new PatchNode(-1);
            var sub = root.GetOrCreateFieldChild(3);
            sub.MarkTerminal(new byte[] { 1 });
            sub.MarkChildTerminal(0, new[] { hp });
            return root;
        }

        Assert.Empty(PatchNodeDiffer.Compare(Patch(5), Patch(5)));
        var diff = Assert.Single(PatchNodeDiffer.Compare(Patch(5), Patch(6)));
        Assert.Equal("3.0", diff.FieldPath);
    }
}
