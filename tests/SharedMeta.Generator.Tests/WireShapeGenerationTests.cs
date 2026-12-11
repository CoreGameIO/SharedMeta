using System.Text.RegularExpressions;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Return shells and argument encodings that must not change what goes on the wire or whether the
/// generated code compiles: ValueTask vs Task, fully-qualified bridge signatures, transformed
/// arguments in foreign-service replay, and the signature hash that guards all of it.
/// </summary>
public class WireShapeGenerationTests
{
    [Fact]
    public void ValueTaskMethods_CompileOnEveryCrossEntitySurface()
    {
        const string source = GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class VState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(VState))]
                public interface ITarget : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] ValueTask<int> Get();
                    [MetaMethod(Mode = ExecutionMode.Server)] ValueTask Bump();
                    [MetaMethod(Mode = ExecutionMode.Notification)] ValueTask Ping();
                    [MetaMethod(Mode = ExecutionMode.Query)] ValueTask<int> Peek();
                }

                [MetaServiceImpl(typeof(ITarget), typeof(VState))]
                public partial class Target : ITarget
                {
                    public ValueTask<int> Get() => new(State.V);
                    public ValueTask Bump() { State.V++; return default; }
                    public ValueTask Ping() { State.V++; return default; }
                    public ValueTask<int> Peek() => new(State.V);
                }

                [MetaService(StateType = typeof(VState))]
                public interface ICaller : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] Task<int> Call(string id);
                }

                [MetaServiceImpl(typeof(ICaller), typeof(VState), typeof(ITarget))]
                public partial class Caller : ICaller
                {
                    public async Task<int> Call(string id)
                    {
                        await GetITarget(id).BumpAsync();
                        await GetITarget(id).PingAsync();
                        return await GetITarget(id).GetAsync();
                    }
                }
            }
            """;

        var shared = RunShared(source);
        Assert.True(shared.Errors.Count == 0, shared.ErrorText);
        Assert.Contains("Task<int> PeekAsync(", shared.File("TargetQueryApi.g.cs"));

        var server = RunServer(source);
        Assert.True(server.Errors.Count == 0, server.ErrorText);
    }

    [Fact]
    public void KeywordParameterNames_SurviveEveryCrossEntitySurface()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class KState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(KState))]
                public interface IKey : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Server)] void Handle(int @event, string @class);
                    [MetaMethod(Mode = ExecutionMode.Query)] int Peek(int @event);
                }

                [MetaServiceImpl(typeof(IKey), typeof(KState))]
                public partial class Key : IKey
                {
                    public void Handle(int @event, string @class) { State.V = @event; }
                    public int Peek(int @event) => State.V + @event;
                }

                [MetaService(StateType = typeof(KState))]
                public interface IUser : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] Task Go(string id); }

                [MetaServiceImpl(typeof(IUser), typeof(KState), typeof(IKey))]
                public partial class User : IUser { public Task Go(string id) => GetIKey(id).HandleAsync(1, "x"); }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void ServerMetaServiceBridge_WithForeignNamespaceTypes_Compiles()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest.Dto { public class Item { public int Id { get; set; } } }

            namespace GenTest
            {
                using GenTest.Dto;

                [ServerMetaService]
                public interface IBridge : IMetaService
                {
                    List<int> Ids();
                    Task<Item> Fetch(int id);
                    System.Threading.Tasks.Task<int> Count();
                    ValueTask<Item?> Find(string name);
                    ValueTask Touch();
                }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var recorder = result.File("BridgeRecorder.g.cs");
        Assert.Contains("global::System.Collections.Generic.List<int> Ids(", recorder);
        Assert.Contains("__AwaitValueTaskResultAsync<global::GenTest.Dto.Item?>(_real.Find(", recorder);
    }

    [Fact]
    public void ServerMetaServiceBridge_EdgeCaseSignatures_Compile()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [ServerMetaService]
                public interface IComplexBridge
                {
                    int Echo(int result);
                    void Notify(string result);
                    System.Threading.Tasks.Task<bool> RecordAsync(int result);
                    System.Threading.Tasks.ValueTask<int> ComputeAsync(in int result);
                    System.Threading.Tasks.Task TouchWithSpanAsync(System.ReadOnlySpan<byte> data);
                    System.Threading.Tasks.Task<bool> TryLoadAsync(string key, out int value);
                    bool TryRead(string key, out int value);
                    T Identity<T>(T result) where T : class;
                }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var recorder = result.File("ComplexBridgeRecorder.g.cs");
        Assert.Contains("public T Identity<T>(T @result) where T : class", recorder);
        Assert.Contains("public global::System.Threading.Tasks.Task TouchWithSpanAsync(global::System.ReadOnlySpan<byte> @data)", recorder);
        Assert.Contains("Task.FromException", recorder);
        Assert.Contains("MetaCallContext.Current = __prevCtx;", recorder);
    }

    private const string TransformSource = GenericHeader + """
        namespace GenTest
        {
            public class Coord { public int X { get; set; } public int Y { get; set; } }

            [Transformer]
            public class CoordTransformer : IArgumentTransformer<Coord, int>
            {
                public int Box(Coord value) => value.X * 1000 + value.Y;
                public Coord Unbox(int value) => new Coord { X = value / 1000, Y = value % 1000 };
            }

            [MessagePack.MessagePackObject]
            public partial class TState : ISharedState { [MessagePack.Key(0)] public int Last { get; set; } }

            [MetaService(StateType = typeof(TState))]
            public interface IBoard : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Optimistic)] void Place(PARAM c, int note);
            }

            [MetaServiceImpl(typeof(IBoard), typeof(TState))]
            public partial class Board : IBoard
            {
                public void Place(PARAM c, int note) { State.Last = c.X + note; }
            }
        }
        """;

    [Fact]
    public void ForeignServiceReplay_UnboxesTransformedArguments()
    {
        var result = RunShared(TransformSource.Replace("PARAM", "Coord"));

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var extensions = result.File("BoardServiceExtensions.g.cs");
        Assert.Contains("var __wire_c = rdr.Read<int>()", extensions);
        Assert.Contains("MetaTransformer<", extensions);
        Assert.Contains(".Unbox(__wire_c", extensions);
        Assert.DoesNotContain("rdr.Read<Coord>()", extensions);
    }

    [Fact]
    public void ClientSignatureHash_TracksTheWireShape()
    {
        string Hash(string source) => Regex.Match(
            RunShared(source).File("GameServiceDiscovery.g.cs"),
            @"SignatureHash = (0x[0-9A-F]+UL)").Groups[1].Value;

        var transformed = Hash(TransformSource.Replace("PARAM", "Coord"));
        var skipped = Hash(TransformSource.Replace("PARAM c", "[SkipTransform] Coord c").Replace("PARAM", "Coord"));
        Assert.NotEqual(transformed, skipped);

        const string shellSource = GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class SState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(SState))]
                public interface IShell : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] SHELL<int> Get(); }

                [MetaServiceImpl(typeof(IShell), typeof(SState))]
                public partial class Shell : IShell { public SHELL<int> Get() => new(State.V); }
            }
            """;
        Assert.Equal(Hash(shellSource.Replace("SHELL", "ValueTask")), Hash(shellSource.Replace("SHELL", "Task")));
    }
}
