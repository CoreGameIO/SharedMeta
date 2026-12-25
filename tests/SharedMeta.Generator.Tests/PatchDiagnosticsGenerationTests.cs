using Microsoft.CodeAnalysis;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Patch wrappers see inherited state members, and state members whose in-place changes the patch
/// cannot see are reported — only for states some service can patch.
/// </summary>
public class PatchDiagnosticsGenerationTests
{
    private static string State(string types, string members, string mode) => GenericHeader + $$"""
        namespace GenTest
        {
        {{types}}
            [MessagePack.MessagePackObject]
            public partial class PState : ISharedState
            {
        {{members}}
            }

            [MetaService(StateType = typeof(PState))]
            public interface IPatched : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.{{mode}})] void Touch();
            }

            [MetaServiceImpl(typeof(IPatched), typeof(PState))]
            public partial class Patched : IPatched
            {
                public void Touch() { }
            }
        }
        """;

    [Fact]
    public void InheritedMembers_AreTracked()
    {
        var result = RunShared(State("""
                public abstract class RecordBase { [MessagePack.Key(0)] public long Gold { get; set; } }
                [MessagePack.MessagePackObject] public partial class Record : RecordBase { [MessagePack.Key(1)] public int Xp { get; set; } }
            """, """
                [MessagePack.Key(0)] public Record Main { get; set; } = new();
            """, "ServerPatch"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var wrapper = result.File("GenTest.PStatePatch.g.cs");
        Assert.Contains("_state.Gold", wrapper);
        Assert.Contains("_state.Xp", wrapper);
    }

    [Fact]
    public void CollectionOfCollections_IsReported_WhenTheStateIsPatched()
    {
        const string members = """
                [MessagePack.Key(0)] public List<List<int>> Hands { get; set; } = new();
                [MessagePack.Key(1)] public Dictionary<string, int[]> Slots { get; set; } = new();
            """;
        var patched = RunShared(State("", members, "ServerPatch"));
        Assert.True(patched.Errors.Count == 0, patched.ErrorText);
        var reported = patched.GeneratorDiagnostics.Where(d => d.Id == "SMPATCH003").ToList();
        Assert.Equal(2, reported.Count);
        Assert.All(reported, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Contains(reported, d => d.GetMessage().Contains("Hands"));

        // No service can patch this state: nothing to warn about.
        var optimistic = RunShared(State("", members, "Optimistic"));
        Assert.DoesNotContain(optimistic.GeneratorDiagnostics, d => d.Id == "SMPATCH003");
    }

    [Fact]
    public void AbstractElementsAndStructsSharingAReference_AreReported()
    {
        var result = RunShared(State("""
                public interface IAbility { }
                public struct Slot { [MessagePack.Key(0)] public List<int> Items; }
            """, """
                [MessagePack.Key(0)] public List<IAbility> Abilities { get; set; } = new();
                [MessagePack.Key(1)] public Slot Main { get; set; }
                [MessagePack.Key(2)] public System.Collections.Generic.Queue<int> Pending { get; set; } = new();
            """, "ServerPatch"));

        var messages = result.GeneratorDiagnostics.Where(d => d.Id == "SMPATCH003").Select(d => d.GetMessage()).ToList();
        Assert.Contains(messages, m => m.Contains("Abilities") && m.Contains("interface"));
        Assert.Contains(messages, m => m.Contains("Main") && m.Contains("Items"));
        Assert.Contains(messages, m => m.Contains("Pending") && m.Contains("Queue"));
    }

    /// <summary>The generated property of a tracked field hands out the raw object.</summary>
    [Fact]
    public void MutableTrackedFields_AreReported()
    {
        const string types = """
                [MessagePack.MessagePackObject] public partial class Item { [MessagePack.Key(0)] public int Id { get; set; } }
                public struct Pouch { [MessagePack.Key(0)] public List<int> Coins; }
            """;
        const string members = """
                [Tracked, MessagePack.Key(0)] private List<int> _bag = new();
                [Tracked, MessagePack.Key(1)] private Item _best = new();
                [Tracked, MessagePack.Key(2)] private int _gold;
                [Tracked, MessagePack.Key(3)] private string _name = "";
                [Tracked, MessagePack.Key(4)] private int? _level;
                [Tracked, MessagePack.Key(5)] private byte[] _blob = new byte[0];
                [Tracked, MessagePack.Key(6)] private Pouch? _pouch;
            """;
        var messages = RunShared(State(types, members, "ServerPatch")).GeneratorDiagnostics
            .Where(d => d.Id == "SMPATCH003").Select(d => d.GetMessage()).ToList();

        Assert.Equal(3, messages.Count);
        Assert.Contains(messages, m => m.Contains("_pouch") && m.Contains("Coins"));
        Assert.Contains(messages, m => m.Contains("_bag"));
        Assert.Contains(messages, m => m.Contains("_best"));
        Assert.DoesNotContain(RunShared(State(types, members, "Optimistic")).GeneratorDiagnostics, d => d.Id == "SMPATCH003");
    }
}
