using Microsoft.CodeAnalysis;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Per-mode contracts of the generated client and server surface: which members exist, which gates
/// they carry, and which declarations are refused.
/// </summary>
public class ModeContractGenerationTests
{
    private static string Service(string methods, string impl) => GenericHeader + $$"""
        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            public partial class MState : ISharedState
            {
                [MessagePack.Key(0)] public int Value { get; set; }
            }

            [MetaService(StateType = typeof(MState))]
            public interface IModes : IMetaService
            {
        {{methods}}
            }

            [MetaServiceImpl(typeof(IModes), typeof(MState))]
            public partial class Modes : IModes
            {
        {{impl}}
            }
        }
        """;

    [Fact]
    public void AsyncQuery_HasNoApiClientMember_AndCompiles()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Query)] Task<int> Peek();",
            "public Task<int> Peek() => Task.FromResult(State.Value);"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        // The removed wrapper unwrapped Task<int> to a synchronous `public int Peek()`.
        Assert.DoesNotContain("public int Peek(", result.File("ModesApiClient.g.cs"));
        Assert.Contains("PeekAsync(", result.File("ModesQueryApi.g.cs"));
    }

    [Fact]
    public void Signal_IsGatedOnTheClient_AndAbsentFromTheServerApi()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Signal)] void Ping(int x);\n[MetaMethod(Mode = ExecutionMode.Server)] int Get();",
            "public void Ping(int x) { }\npublic int Get() => State.Value;"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var client = result.File("ModesApiClient.g.cs");
        var signal = client.Substring(client.IndexOf("public void PingSignal(", StringComparison.Ordinal));
        signal = signal.Substring(0, signal.IndexOf("\n        }", StringComparison.Ordinal));
        Assert.Contains("CapabilitiesGate.IsRejected", signal);

        var serverApi = result.File("ModesServerApi.g.cs");
        Assert.DoesNotContain("PingAsync", serverApi);
        Assert.Contains("GetAsync", serverApi);
    }

    [Fact]
    public void SyncOverload_RefusesForcedServerPatch()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Optimistic, Sync = SyncApi.Generate)] int Bump();",
            "public int Bump() => ++State.Value;"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var client = result.File("ModesApiClient.g.cs");
        var sync = client.Substring(client.IndexOf("public int BumpSync(", StringComparison.Ordinal));
        sync = sync.Substring(0, sync.IndexOf("BumpSync_Optimistic(", StringComparison.Ordinal));
        Assert.Contains("CapabilitiesGate.IsForcedServerPatch", sync);
        Assert.Contains("the server requires ServerPatch", sync);
    }

    [Fact]
    public void DeepStateCheck_OnParameterlessMethod_IsCheckedOnTheServer()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Optimistic, DeepStateCheck = SnapshotTiming.Both)] void Bump();",
            "public void Bump() { State.Value++; }"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);

        var dispatcher = result.File("IModesDispatcher.g.cs");
        Assert.Contains("DeepStateHashing.CheckBefore", dispatcher);
        Assert.Contains("DeepStateHashing.CheckAfter", dispatcher);
        Assert.Contains("MStateCanonicalHash.Compute", dispatcher);
    }

    [Theory]
    [InlineData("Server")]
    [InlineData("CrossOptimistic")]
    [InlineData("ServerPatch")]
    public void DeepStateCheck_OutsideOptimistic_IsAnError(string mode)
    {
        var result = RunShared(Service(
            $"[MetaMethod(Mode = ExecutionMode.{mode}, DeepStateCheck = SnapshotTiming.After)] void Bump();",
            "public void Bump() { State.Value++; }"));

        var d = Assert.Single(result.GeneratorDiagnostics, x => x.Id == "SHMETA_DSC_MODE");
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains(mode, d.GetMessage());
    }

    [Fact]
    public void MethodWithoutMode_RunsOptimistic_OnTheClient()
    {
        var result = RunShared(Service(
            "[MetaMethod(SkipServerOnFalse = true, Sync = SyncApi.Generate)] bool Bump();",
            "public bool Bump() => ++State.Value > 0;"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var client = result.File("ModesApiClient.g.cs");
        Assert.Contains("ExecutionMode.Optimistic);", client);
        Assert.DoesNotContain("ExecutionMode.Server);", client);
        Assert.Contains("public bool BumpSync(", client);
    }

    [Fact]
    public void UsingStaticModesAndConstants_ReadTheSameAsQualifiedOnes()
    {
        var result = RunShared("""
            using System.Threading.Tasks;
            using SharedMeta.Core;
            using static SharedMeta.Core.ExecutionMode;
            [assembly: MetaSerializer(SerializerType.Generic)]
            namespace GenTest
            {
                public static class Flags { public const bool ServerOnly = false; }

                [MessagePack.MessagePackObject]
                public partial class MState : ISharedState { [MessagePack.Key(0)] public int Value { get; set; } }

                [MetaService(StateType = typeof(MState))]
                public interface IModes : IMetaService
                {
                    [MetaMethod(Mode = Signal)] void Ping(int x);
                    [MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = Flags.ServerOnly)] int Admin();
                }

                [MetaServiceImpl(typeof(IModes), typeof(MState))]
                public partial class Modes : IModes { public void Ping(int x) { } public int Admin() => 1; }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var client = result.File("ModesApiClient.g.cs");
        Assert.Contains("public void PingSignal(", client);
        Assert.DoesNotContain("PingAsync(", client);
        Assert.DoesNotContain("public Task<int> AdminAsync(", client);

        var dispatcher = result.File("IModesDispatcher.g.cs");
        var admin = dispatcher.Substring(dispatcher.IndexOf("IModes_Admin_v0:", StringComparison.Ordinal));
        Assert.Contains("if (context.IsClientCall)", admin.Substring(0, admin.IndexOf("service.Admin()", StringComparison.Ordinal)));
        Assert.Contains("IModesSignalDispatcher", dispatcher);
    }

    [Theory]
    [InlineData("Server")]
    [InlineData("ServerPatch")]
    [InlineData("ServerReplace")]
    public void Idempotent_WhereTheClientDoesNotPredict_IsAnError(string mode)
    {
        var result = RunShared(Service(
            $"[MetaMethod(Mode = ExecutionMode.{mode}, Idempotent = true)] void Bump();",
            "public void Bump() { State.Value++; }"));

        var d = Assert.Single(result.GeneratorDiagnostics, x => x.Id == "SHMETA_IDEMPOTENT_MODE");
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains(mode, d.GetMessage());
    }

    [Fact]
    public void Idempotent_OnCrossOptimistic_IsAccepted()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.CrossOptimistic, Idempotent = true)] void Bump();",
            "public void Bump() { State.Value++; }"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.DoesNotContain(result.GeneratorDiagnostics, x => x.Id == "SHMETA_IDEMPOTENT_MODE");
    }

    [Fact]
    public void Idempotent_OnOptimistic_KeysTheCallAndRepredicts()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Optimistic, Idempotent = true)] void Bump();",
            "public void Bump() { State.Value++; }"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.DoesNotContain(result.GeneratorDiagnostics, x => x.Id == "SHMETA_IDEMPOTENT_MODE");
        var client = result.File("ModesApiClient.g.cs");
        Assert.Contains("RpcCallFlags.Optimistic | global::SharedMeta.Core.Network.RpcCallFlags.Idempotent", client);
        Assert.Contains("IRepredictingApiClient.Repredict(", client);
        Assert.Contains("!t.Result.SkipDesyncChecks", client);
    }

    [Fact]
    public void DeepStateCheck_OnDefaultMode_IsAccepted()
    {
        var result = RunShared(Service(
            "[MetaMethod(DeepStateCheck = SnapshotTiming.Before)] void Bump();",
            "public void Bump() { State.Value++; }"));

        Assert.DoesNotContain(result.GeneratorDiagnostics, x => x.Id == "SHMETA_DSC_MODE");
    }

    [Fact]
    public void TrackedRegister_IsIdempotent()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class TState : ISharedState
                {
                    [MessagePack.Key(0), Tracked] private int _hp;
                }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("if (_handler != null) return;", result.File("ChangeTracking.g.cs"));
    }

    [Fact]
    public void TrackedTypes_InSeveralNamespaces_WithSharedSimpleNames_Compile()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest.Combat
            {
                [MessagePack.MessagePackObject]
                public partial class BattleState : ISharedState { [MessagePack.Key(0), Tracked] private int _hp; }
                [MessagePack.MessagePackObject]
                public partial class Stats { [MessagePack.Key(0), Tracked] private int _power; }
            }
            namespace GenTest.Inventory
            {
                [MessagePack.MessagePackObject]
                public partial class BagState : ISharedState { [MessagePack.Key(0), Tracked] private int _slots; }
                [MessagePack.MessagePackObject]
                public partial class Stats { [MessagePack.Key(0), Tracked] private int _weight; }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Theory]
    [InlineData("[MessagePack.Key(0), Tracked] public int _hp;", "must be private")]
    [InlineData("[MessagePack.Key(0), Tracked] private int hp;", "must be named '_name'")]
    [InlineData("[Tracked] private int _hp;", "has no [Key(n)]")]
    public void MisdeclaredTrackedField_IsAnError(string field, string expected)
    {
        var result = RunShared(GenericHeader + $$"""
            namespace GenTest
            {
                [MessagePack.MessagePackObject(AllowPrivate = true)]
                public partial class TState : ISharedState { {{field}} }
            }
            """);

        Assert.Contains(result.Errors, e => e.GetMessage().Contains(expected));
    }

    [Fact]
    public void GenericArgumentWriter_IsDisposed()
    {
        var result = RunShared(Service(
            "[MetaMethod(Mode = ExecutionMode.Server)] int Add(int a, int b);\n[MetaMethod(Mode = ExecutionMode.Query)] int Peek(int a);",
            "public int Add(int a, int b) => State.Value += a + b;\npublic int Peek(int a) => State.Value + a;"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("using (var writer = _serializer.CreateWriter())", result.File("ModesApiClient.g.cs"));
        Assert.Contains("using var payloadWriter = _serializer.CreateWriter();", result.File("ModesQueryApi.g.cs"));
    }
}
