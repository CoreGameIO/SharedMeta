using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// A transformer that cannot work is a build error, not a silent fallback to the raw value or a
/// cast that fails on every call.
/// </summary>
public class TransformerDeclarationErrorTests
{
    private static string Source(string parameter, string extraTypes = "") => GenericHeader + $$"""
        namespace GenTest
        {
            [MessagePack.MessagePackObject] public partial class Item { [MessagePack.Key(0)] public int Id { get; set; } }
            [MessagePack.MessagePackObject] public partial class Other { [MessagePack.Key(0)] public int Id { get; set; } }

            [MessagePack.MessagePackObject]
            public partial class TState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }
            [MessagePack.MessagePackObject]
            public partial class ElsewhereState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            {{extraTypes}}

            [MetaService(StateType = typeof(TState))]
            public interface ITransforming : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] void Use({{parameter}});
            }

            [MetaServiceImpl(typeof(ITransforming), typeof(TState))]
            public partial class Transforming : ITransforming { public void Use({{parameter}}) { } }
        }
        """;

    [Fact]
    public void ExplicitTransformer_ThatIsNoTransformer_IsAnError()
    {
        var result = RunShared(Source("[Transform(typeof(NotATransformer))] Item item", "public class NotATransformer { }"));
        Assert.Contains(result.Errors, e => e.GetMessage().Contains("names no usable transformer"));
    }

    [Fact]
    public void ExplicitTransformer_ForAnotherType_IsAnError()
    {
        var result = RunShared(Source("[Transform(typeof(OtherTransformer))] Item item", """
            [Transformer(NoAutoRegister = true)]
            public class OtherTransformer : IArgumentTransformer<Other, int>
            {
                public int Box(Other value) => value.Id;
                public Other Unbox(int value) => new Other { Id = value };
            }
            """));
        Assert.Contains(result.Errors, e => e.GetMessage().Contains("transforms GenTest.Other, but the parameter is GenTest.Item"));
    }

    [Fact]
    public void StateTransformer_OnPathsWithoutTheEntitysState_FailsWhereCalled()
    {
        // The query proxy has no state; a cross-entity caller has another entity's. Both are
        // marked so a call site fails to compile — the declaration itself and the ApiClient build.
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject] public partial class Item { [MessagePack.Key(0)] public int Id { get; set; } }
                [MessagePack.MessagePackObject]
                public partial class TState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [Transformer]
                public class ItemTransformer : IStateArgumentTransformer<Item, int, TState>
                {
                    public int Box(Item value, TState state) => value.Id;
                    public Item Unbox(int value, TState state) => new Item { Id = value };
                }

                [MetaService(StateType = typeof(TState))]
                public interface ITarget : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Query)] int Peek(Item item);
                    [MetaMethod(Mode = ExecutionMode.Server)] void Use(Item item);
                }

                [MetaServiceImpl(typeof(ITarget), typeof(TState))]
                public partial class Target : ITarget { public int Peek(Item item) => item.Id; public void Use(Item item) { } }

                [MessagePack.MessagePackObject]
                public partial class CallerState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(CallerState))]
                public interface ICaller : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] Task Go(); }

                [MetaServiceImpl(typeof(ICaller), typeof(CallerState), typeof(ITarget))]
                public partial class Caller : ICaller { public Task Go() => Task.CompletedTask; }
            }
            """);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var generated = string.Join("\n", result.Run.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("Peek: parameter 'item' uses transformer GenTest.ItemTransformer, which needs the entity's state or config", generated);
        Assert.Contains("Use: parameter 'item' uses state-aware transformer GenTest.ItemTransformer, which cannot box against another entity's state", generated);

        // Server code reaches the entity through ServerApi with no state of the target at hand.
        var serverApi = result.File("TargetServerApi.g.cs");
        Assert.Contains("Use: parameter 'item' uses state-aware transformer GenTest.ItemTransformer, which cannot box against the target entity's state from server code", serverApi);
    }

    [Fact]
    public void StateTransformer_ForAnotherState_IsAnError()
    {
        var result = RunShared(Source("Item item", """
            [Transformer]
            public class ItemTransformer : IStateArgumentTransformer<Item, int, ElsewhereState>
            {
                public int Box(Item value, ElsewhereState state) => value.Id;
                public Item Unbox(int value, ElsewhereState state) => new Item { Id = value };
            }
            """));
        Assert.Contains(result.Errors, e => e.GetMessage().Contains("works on GenTest.ElsewhereState, but ITransforming is bound to GenTest.TState"));
    }
}
