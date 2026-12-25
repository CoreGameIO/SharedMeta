using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Declarations the attributes allow either work or are refused with a message that says why, not
/// with an error inside generated code.
/// </summary>
public class DeclarationContractTests
{
    private static string Game(string state, string method = "[MetaMethod(Mode = ExecutionMode.Server)] int Get();",
        string body = "public int Get() => 0;", string extra = "") => GenericHeader + $$"""
        namespace GenTest
        {
            {{state}}

            [MetaService(StateType = typeof(RoomState))]
            public interface IRoom : IMetaService { {{method}} }

            [MetaServiceImpl(typeof(IRoom), typeof(RoomState))]
            public partial class Room : IRoom { {{body}} }

            {{extra}}
        }
        """;

    private const string PlainState = "[MessagePack.MessagePackObject] public partial class RoomState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }";

    [Theory]
    [InlineData("[Orleans.Id(1)]")]
    [InlineData("[MessagePack.Key(1)]")]
    [InlineData("[MemoryPack.MemoryPackOrder(1)]")]
    public void TrackedField_WithAnyOrdinal_Builds(string ordinal)
    {
        var result = RunServer(Game($"public partial class RoomState : ISharedState {{ [Tracked] {ordinal} private int _gold; }}",
            body: "public int Get() { PatchState.Gold += 1; return State.Gold; }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    /// <summary>MessagePack also takes names as keys; a patch cannot address such a member.</summary>
    [Fact]
    public void MemberWithANameAsItsKey_DoesNotStopTheGenerator()
    {
        const string state = """
            [MessagePack.MessagePackObject] public partial class RoomState : ISharedState
            {
                [MessagePack.Key(0)] public int V { get; set; }
                [MessagePack.Key("note")] public string Note { get; set; } = "";
            }
            """;
        var result = RunShared(Game(state));
        Assert.DoesNotContain(result.GeneratorDiagnostics, d => d.Id == "CS8785");
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void StateWithOnlyInheritedMembers_HasPatchState()
    {
        const string state = """
            public abstract class BaseState { [MessagePack.Key(0)] public int V { get; set; } }
            [MessagePack.MessagePackObject] public partial class RoomState : BaseState, ISharedState { }
            """;
        var result = RunServer(Game(state, body: "public int Get() { PatchState.V += 1; return State.V; }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void EmptyState_Builds()
    {
        var result = RunServer(Game("public partial class RoomState : ISharedState { }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    /// <summary>Without numbers a patch would be empty and its subscribers would keep the old state.</summary>
    [Fact]
    public void StateWithoutOrdinals_IsRefusedByName()
    {
        var result = RunShared(Game("public partial class RoomState : ISharedState { public int V { get; set; } }",
            "[MetaMethod(Mode = ExecutionMode.ServerPatch)] int Get();"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_STATE_ORDINALS", error.Id);
        Assert.Contains("GenTest.RoomState", error.GetMessage());
        Assert.Contains("[MemoryPackOrder(n)]", error.GetMessage());
    }

    /// <summary>Nobody asks for a patch of this state.</summary>
    [Fact]
    public void StateWithoutOrdinals_ThatIsNeverPatched_Builds()
    {
        const string state = "public partial class RoomState : ISharedState { public int V { get; set; } }";
        var result = RunShared(Game(state));
        Assert.Empty(result.GeneratorErrors);
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var optedOut = RunShared(Game(state, "[MetaMethod(Mode = ExecutionMode.Server, Version = 1)] int Get();")
            .Replace("[MetaService(StateType = typeof(RoomState))]", "[MetaService(StateType = typeof(RoomState), PatchTracking = false)]"));
        Assert.Empty(optedOut.GeneratorErrors);
        Assert.True(optedOut.Errors.Count == 0, optedOut.ErrorText);
    }

    /// <summary>What is not stored is not a part of the state, and needs no number.</summary>
    [Theory]
    [InlineData("[MessagePack.IgnoreMember] public int Cache { get; set; }")]
    [InlineData("[System.NonSerialized] public int Cache;")]
    [InlineData("[MemoryPack.MemoryPackIgnore] public int Cache { get; set; }")]
    public void StateWithNothingStored_IsEmpty(string member)
    {
        var result = RunShared(Game($"[MessagePack.MessagePackObject] public partial class RoomState : ISharedState {{ {member} }}",
            "[MetaMethod(Mode = ExecutionMode.ServerPatch)] int Get();"));
        Assert.Empty(result.GeneratorErrors);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    /// <summary>The state is in an assembly of its own, where it got a wrapper without members.</summary>
    [Fact]
    public void StateWithoutOrdinals_OfAnotherAssembly_IsRefused()
    {
        const string state = "using SharedMeta.Core; namespace GenTest { public partial class RoomState : ISharedState { public int V { get; set; } } }";
        const string service = GenericHeader + """
            namespace GenTest.Rooms
            {
                [MetaService(StateType = typeof(RoomState))]
                public interface IRoom : IMetaService { [MetaMethod(Mode = ExecutionMode.ServerPatch)] int Get(); }
                [MetaServiceImpl(typeof(IRoom), typeof(RoomState))]
                public partial class Room : IRoom { public int Get() => 0; }
            }
            """;
        var result = RunMulti(new[] { state }, consumerSource: service);
        Assert.Equal("SHMETA_STATE_ORDINALS", Assert.Single(result.GeneratorErrors).Id);
    }

    /// <summary>A project that treats warnings as errors builds with an empty state too.</summary>
    [Fact]
    public void EmptyState_BuildsWithoutWarningsOfItsOwn()
    {
        var result = RunShared(Game("public partial class RoomState : ISharedState { }"));
        Assert.DoesNotContain(result.Output.GetDiagnostics(), d => d.Id == "CS1522");
    }

    /// <summary>The names made for states that share a short name are taken by a third one, or by none.</summary>
    [Fact]
    public void StateNames_ThatCollideAfterTheyAreMadeUnique_AreKeptApart()
    {
        static string Room(string ns, string state, string service) => $$"""
            namespace {{ns}}
            {
                [MessagePack.MessagePackObject] public partial class {{state}} : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }
                [MetaService(StateType = typeof({{state}}))]
                public interface I{{service}} : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] int Size(); }
                [MetaServiceImpl(typeof(I{{service}}), typeof({{state}}))]
                public partial class {{service}} : I{{service}} { public int Size() => State.V; }
            }
            """;
        var result = RunServer(GenericHeader + Room("A", "S", "One") + Room("B", "S", "Two") + Room("C", "A_S", "Three"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var configuration = result.File("ServerMetaConfiguration.g.cs");
        // The short name still finds the state that has it, and only that one.
        Assert.Contains("\"A_S\" or \"C.A_S\"", configuration);
        Assert.DoesNotContain("\"S\"", configuration);
        Assert.DoesNotContain("\"B_S\"", configuration);
    }

    [Fact]
    public void StatesWithTheSameShortName_LiveSideBySide()
    {
        const string second = """
            }
            namespace GenTest.Arena
            {
                [MessagePack.MessagePackObject] public partial class RoomState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }
                [MetaService(StateType = typeof(RoomState))]
                public interface IArena : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] int Size(); }
                [MetaServiceImpl(typeof(IArena), typeof(RoomState))]
                public partial class ArenaImpl : IArena { public int Size() => State.V; }
            """;
        var result = RunServer(Game(PlainState, extra: second));
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        // The short name names neither of them: as a key of the discovery table it would throw there.
        var shared = RunShared(Game(PlainState, extra: second));
        Assert.Empty(shared.Errors);
        var tables = string.Join("\n", shared.Run.GeneratedTrees.Select(t => t.ToString()));
        Assert.DoesNotContain("{ \"RoomState\", typeof(", tables);
        Assert.Contains("{ \"GenTest.Arena.RoomState\", typeof(", tables);
    }

    [Theory]
    [InlineData("Sync = SyncApi.Generate", "Sync")]
    [InlineData("SkipServerOnFalse = true", "SkipServerOnFalse")]
    public void Notification_WithAClientOption_IsRefused(string option, string named)
    {
        var result = RunShared(Game(PlainState, $"[MetaMethod(Mode = ExecutionMode.Notification, {option})] void Tell();", "public void Tell() { }"));
        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_NOTIFICATION_OPTION", error.Id);
        Assert.Contains("IRoom.Tell", error.GetMessage());
        Assert.Contains(named, error.GetMessage());
    }

    /// <summary>The target entity can write such a call at once, like any other.</summary>
    [Fact]
    public void Notification_WithForcePersist_Builds()
    {
        var result = RunServer(Game(PlainState, "[MetaMethod(Mode = ExecutionMode.Notification, ForcePersist = true)] void Tell();", "public void Tell() { }"));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Empty(result.GeneratorErrors);
    }

    [Fact]
    public void NoMigrate_WithMinStateVersion_IsRefused()
    {
        var result = RunShared(Game(PlainState, "[MetaMethod(Mode = ExecutionMode.Server), NoMigrate, MinStateVersion(2)] int Get();"));
        var error = Assert.Single(result.GeneratorErrors);
        Assert.Equal("SHMETA_MIGRATION_CONFLICT", error.Id);
        Assert.Contains("IRoom.Get", error.GetMessage());
    }
}
