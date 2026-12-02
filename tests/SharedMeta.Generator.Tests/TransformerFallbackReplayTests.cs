using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// ServerPatch and ServerReplace replay the body locally when the server sends no patch or state —
/// for ServerPatch the normal outcome when the body changed no tracked field. That replay has to
/// see the argument the server unboxed, not the caller's object.
/// </summary>
public class TransformerFallbackReplayTests
{
    private const string Source = GenericHeader + """
        namespace GenTest
        {
            [MessagePack.MessagePackObject] public partial class Item { [MessagePack.Key(0)] public int Id { get; set; } }

            [Transformer]
            public class ItemTransformer : IArgumentTransformer<Item, int>
            {
                public int Box(Item value) => value.Id;
                public Item Unbox(int value) => new Item { Id = value };
            }

            [MessagePack.MessagePackObject]
            public partial class TState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(TState))]
            public interface ITransforming : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.ServerPatch)] void Patch(Item item);
                [MetaMethod(Mode = ExecutionMode.ServerReplace)] void Replace(Item item);
            }

            [MetaServiceImpl(typeof(ITransforming), typeof(TState))]
            public partial class Transforming : ITransforming
            {
                public void Patch(Item item) => State.V = item.Id;
                public void Replace(Item item) => State.V = item.Id;
            }
        }
        """;

    [Theory]
    [InlineData("// Fallback: server didn't generate patch")]
    [InlineData("// Fallback: server didn't send StateBytes")]
    public void FallbackReplay_UnboxesTheWireArgument(string fallbackMarker)
    {
        var result = RunShared(Source);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var generated = string.Join("\n", result.Run.GeneratedTrees.Select(t => t.ToString()));

        var at = generated.IndexOf(fallbackMarker, StringComparison.Ordinal);
        Assert.True(at >= 0, "fallback branch not generated");
        var branch = generated.Substring(at, generated.IndexOf("ClearContext();", at, StringComparison.Ordinal) - at);
        Assert.Contains("SetContext(", branch);
        Assert.Contains("item = ", branch);
        Assert.True(branch.IndexOf("item = ", StringComparison.Ordinal) > branch.IndexOf("SetContext(", StringComparison.Ordinal),
            "the argument must be unboxed under the executed context:\n" + branch);
    }
}
