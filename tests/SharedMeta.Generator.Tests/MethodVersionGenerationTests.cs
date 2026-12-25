using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>Alias and Version of a method mean the same to the client and the server generators.</summary>
public class MethodVersionGenerationTests
{
    private static string Source(string methods, string body) => GenericHeader + $$"""
        namespace GenTest
        {
            public static class Versions { public const int Buy = 1; public const string BuyAlias = "Purchase"; }

            [MessagePack.MessagePackObject]
            public partial class VState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(VState))]
            public interface IShop : IMetaService
            {
                {{methods}}
            }

            [MetaServiceImpl(typeof(IShop), typeof(VState))]
            public partial class Shop : IShop
            {
                {{body}}
            }
        }
        """;

    [Theory]
    [InlineData("Alias = Versions.BuyAlias, Version = Versions.Buy", "IShop_Purchase_v1")]
    [InlineData("Alias = nameof(Buy), Version = 1 + 1", "IShop_Buy_v2")]
    [InlineData("Alias = \"\"", "IShop_Buy_v0")]
    public void ConstantsInTheAttribute_AreReadByEveryGenerator(string args, string id)
    {
        foreach (var mode in new[] { "Optimistic", "CrossOptimistic", "Server", "ServerPatch", "ServerReplace" })
        {
            var source = Source($"[MetaMethod(Mode = ExecutionMode.{mode}, {args})] void Buy();", "public void Buy() => State.V++;");
            var result = RunShared(source);
            Assert.True(result.Errors.Count == 0, mode + ": " + result.ErrorText);
            var client = string.Join("\n", result.Run.GeneratedTrees.Where(t => t.FilePath.Contains("ApiClient")).Select(t => t.ToString()));
            Assert.Contains("GameMethodIds." + id, client);
        }
    }

    [Fact]
    public void EveryVersionOfAnAlias_HasAReplayCase()
    {
        var result = RunShared(Source(
            "[MetaMethod(Alias = \"Buy\")] void Buy(); [MetaMethod(Alias = \"Buy\", Version = 1)] void BuyMany(int count);",
            "public void Buy() => State.V++; public void BuyMany(int count) => State.V += count;"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.DoesNotContain(result.Output.GetDiagnostics(), d => d.Id == "CS1030");
        var all = string.Join("\n", result.Run.GeneratedTrees.Select(t => t.ToString()));
        var at = all.IndexOf("EntityReplayDispatcher = ", StringComparison.Ordinal);
        Assert.True(at >= 0);
        var replay = all.Substring(at, all.IndexOf("EndReplay", at, StringComparison.Ordinal) - at);
        Assert.Contains("svc.Buy()", replay);
        Assert.Contains("svc.BuyMany(count)", replay);
    }
}
