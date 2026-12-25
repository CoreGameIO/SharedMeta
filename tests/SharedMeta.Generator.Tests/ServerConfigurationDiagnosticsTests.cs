using Microsoft.CodeAnalysis;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Service declarations that compile but would leave the server without the service, or without
/// anybody allowed to use it, are reported by the build.
/// </summary>
public class ServerConfigurationDiagnosticsTests
{
    private static string Authorized(string implBody, string extra = "", string implBase = "") => GenericHeader + $$"""
        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            public partial class RoomState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(RoomState), AccessPolicy = EntityAccessPolicy.Authorized)]
            public interface IRoom : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] int Get();
            }

            [MetaServiceImpl(typeof(IRoom), typeof(RoomState))]
            public partial class Room : {{implBase}}IRoom
            {
                public int Get() => State.V;
                {{implBody}}
            }

            {{extra}}
        }
        """;

    private const string SecondService = """
        [MetaService(StateType = typeof(RoomState))]
        public interface IChat : IMetaService
        {
            [MetaMethod(Mode = ExecutionMode.Server)] int Count();
        }

        [MetaServiceImpl(typeof(IChat), typeof(RoomState))]
        public partial class Chat : IChat
        {
            public int Count() => State.V;
            public bool IsAuthorized(string playerId) => false;
        }
        """;

    [Theory]
    [InlineData("")]
    [InlineData("public bool IsAuthorised(string playerId) => true;")]
    [InlineData("public bool IsAuthorized(int playerId) => true;")]
    [InlineData("public Task<bool> IsAuthorized(string playerId) => Task.FromResult(true);")]
    [InlineData("private bool IsAuthorized(string playerId) => true;")]
    [InlineData("public static bool IsAuthorized(string playerId) => true;")]
    public void Authorized_WithoutAUsableIsAuthorized_FailsTheBuild(string body)
    {
        var result = RunServer(Authorized(body));

        var error = Assert.Single(result.Errors);
        Assert.Equal("CS1029", error.Id);
        Assert.Contains("GenTest.RoomState", error.GetMessage());
        Assert.Contains("public bool IsAuthorized(string playerId)", error.GetMessage());
    }

    [Fact]
    public void Authorized_WithTwoDifferentIsAuthorized_FailsTheBuild()
    {
        var result = RunServer(Authorized("public bool IsAuthorized(string playerId) => true;", SecondService));

        var error = Assert.Single(result.Errors);
        Assert.Equal("CS1029", error.Id);
        Assert.Contains("GenTest.Room", error.GetMessage());
        Assert.Contains("GenTest.Chat", error.GetMessage());
    }

    [Fact]
    public void Authorized_WithOneIsAuthorized_OnAnyServiceOfTheState_IsUsed()
    {
        var own = RunServer(Authorized("public bool IsAuthorized(string playerId) => true;"));
        Assert.True(own.Errors.Count == 0, own.ErrorText);
        Assert.Contains("((GenTest.Room)GetRoom()).IsAuthorized(playerId)", own.File("ServerMetaConfiguration.g.cs"));

        var other = RunServer(Authorized("", SecondService));
        Assert.True(other.Errors.Count == 0, other.ErrorText);
        Assert.Contains("((GenTest.Chat)GetChat()).IsAuthorized(playerId)", other.File("ServerMetaConfiguration.g.cs"));
    }

    [Fact]
    public void Authorized_WithInheritedIsAuthorized_IsUsed()
    {
        var result = RunServer(Authorized("",
            "public abstract class MembersOnly { public bool IsAuthorized(string playerId) => playerId.Length > 0; }",
            "MembersOnly, "));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("((GenTest.Room)GetRoom()).IsAuthorized(playerId)", result.File("ServerMetaConfiguration.g.cs"));
    }

    private const string PlainService = GenericHeader + """
        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            public partial class PlainState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(PlainState))]
            public interface IPlain : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] int Get();
            }

            [MetaServiceImpl(typeof(IPlain), typeof(PlainState))]
            public partial class Plain : IPlain { public int Get() => State.V; }

            [MetaConfig] public class PriceCfg { public int Cost { get; set; } }
            [StatelessMetaService(typeof(PriceCfg))] public interface IPrices { int Get(); }
            [StatelessMetaServiceImpl(typeof(IPrices))] public partial class Prices : IPrices { public int Get() => Config.Cost; }
        }
        """;

    [Fact]
    public void ServiceDeclaredInTheServerProject_IsReported()
    {
        var server = RunMulti(new[] { GenericHeader }, consumerSource: PlainService, consumerKind: OutputKind.ConsoleApplication);

        var reported = server.GeneratorDiagnostics.Where(d => d.Id == "SHMETA_IMPL_IN_SERVER").ToList();
        Assert.Equal(2, reported.Count);
        Assert.All(reported, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.All(reported, d => Assert.NotEqual(Location.None, d.Location));
        Assert.Contains(reported, d => d.GetMessage().Contains("GenTest.Plain"));
        Assert.Contains(reported, d => d.GetMessage().Contains("GenTest.Prices"));
    }

    [Fact]
    public void ServiceInALibraryWithServerReferences_IsNotReported()
    {
        // The server that references the library hosts it.
        var library = RunMulti(new[] { GenericHeader }, consumerSource: PlainService);

        Assert.DoesNotContain(library.GeneratorDiagnostics, d => d.Id == "SHMETA_IMPL_IN_SERVER");
    }

    [Fact]
    public void SharedProject_GetsNoServerConfiguration_AndNoReport()
    {
        var shared = RunClientOnly(PlainService);

        Assert.True(shared.Errors.Count == 0, shared.ErrorText);
        Assert.DoesNotContain(shared.GeneratorDiagnostics, d => d.Id == "SHMETA_IMPL_IN_SERVER");
        Assert.False(shared.HasFile("ServerMetaConfiguration.g.cs"));
        Assert.False(shared.HasFile("GeneratedStatelessConfigVersionSource.g.cs"));
    }

    /// <summary>The way the guide gives for a stateless service inside another service, in every mode.</summary>
    [Fact]
    public void StatelessImpl_CreatedWithTheCallersOwnConfig_Compiles()
    {
        var shared = RunClientOnly(PlainService.Replace("[MetaService(StateType = typeof(PlainState))]", "[MetaService(StateType = typeof(PlainState))] [ServiceConfig(typeof(PriceCfg), \"Cfg\")]")
            .Replace("[MetaMethod(Mode = ExecutionMode.Server)]", "[MetaMethod(Mode = ExecutionMode.Optimistic)]")
            .Replace("=> State.V;", "=> State.V += new Prices { Config = Cfg }.Get();"));

        Assert.True(shared.Errors.Count == 0, shared.ErrorText);
        Assert.Contains("new Prices { Config = Cfg }", shared.Output.SyntaxTrees.First().ToString());
    }

    [Fact]
    public void ImplOfAServerMetaService_FailsTheBuildOfTheSharedProject()
    {
        var shared = RunClientOnly(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class BridgeState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [ServerMetaService] public interface IBridge { int Get(); }

                [MetaServiceImpl(typeof(IBridge), typeof(BridgeState))]
                public partial class Bridge : IBridge { public int Get() => 1; }
            }
            """);

        var error = Assert.Single(shared.Errors, e => e.Id == "CS1029");
        Assert.Contains("GenTest.Bridge", error.GetMessage());
    }
}
