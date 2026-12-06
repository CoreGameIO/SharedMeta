using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// A Notification that returns no value gets a synchronous <c>void X(...)</c> next to
/// <c>Task XAsync(...)</c> on every cross-entity surface, so a fire-and-forget call site needs no
/// discarded Task and stops compiling once the method leaves Notification.
/// </summary>
public class NotificationSyncCallerTests
{
    private const string Target = """
        namespace GenTest
        {
            [MessagePack.MessagePackObject]
            public partial class NState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

            [MetaService(StateType = typeof(NState))]
            public interface ITarget : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Notification)] void Ping(int v);
                [MetaMethod(Mode = ExecutionMode.Notification)] Task Pong(int v);
                [MetaMethod(Mode = ExecutionMode.Notification)] ValueTask TouchAsync();
                [MetaMethod(Mode = ExecutionMode.Server)] void Bump();
            }

            [MetaServiceImpl(typeof(ITarget), typeof(NState))]
            public partial class Target : ITarget
            {
                public void Ping(int v) { State.V += v; }
                public Task Pong(int v) { State.V -= v; return Task.CompletedTask; }
                public ValueTask TouchAsync() { State.V++; return default; }
                public void Bump() { State.V++; }
            }
        }
        """;

    private static string Caller(string body) => GenericHeader + Target + $$"""
        namespace GenTest
        {
            [MetaService(StateType = typeof(NState))]
            public interface ICaller : IMetaService
            {
                [MetaMethod(Mode = ExecutionMode.Server)] void Go(string id);
            }

            [MetaServiceImpl(typeof(ICaller), typeof(NState), typeof(ITarget))]
            public partial class Caller : ICaller
            {
                public void Go(string id) { {{body}} }
            }
        }
        """;

    [Fact]
    public void SynchronousCallers_CompileOnEveryCrossEntitySurface()
    {
        var source = Caller("""
            GetITarget(id).Ping(1);
            GetITarget(id).Pong(2);
            GetITarget(id).Touch();
            """);

        var shared = RunShared(source);
        Assert.True(shared.Errors.Count == 0, shared.ErrorText);

        var helpers = shared.File("_ITarget_EntityCallerHelpers.g.cs");
        Assert.Contains("void Ping(int v);", helpers);
        Assert.Contains("void Pong(int v);", helpers);
        Assert.Contains("void Touch();", helpers);
        Assert.Contains("Task TouchAsync();", helpers);
        // Recorder, replayer, local caller and sibling implement the interface; the sibling
        // refuses a body that did not finish inside the synchronous call.
        Assert.Contains("public void Ping(int v) => _ = PingAsync(v);", helpers);
        Assert.Contains("did not complete synchronously", helpers);

        var server = RunServer(source);
        Assert.True(server.Errors.Count == 0, server.ErrorText);
        var serverApi = server.File(".TargetServerApi.g.cs");
        Assert.Contains("public void Ping(int @v) => _ = PingAsync(@v);", serverApi);
        Assert.Contains("public void Touch() => _ = TouchAsync();", serverApi);
        Assert.DoesNotContain("public void Bump(", serverApi);
    }

    [Fact]
    public void NonNotification_HasNoSynchronousCaller()
    {
        // The point of the synchronous form: once a method is not a Notification, a call site
        // that dropped its Task has to be revisited.
        var result = RunShared(Caller("GetITarget(id).Bump();"));

        Assert.Contains(result.Errors, e => e.GetMessage().Contains("Bump"));
    }

    [Fact]
    public void SiblingSynchronousCall_RefusesSuspendedBody_AndRethrowsSynchronousFailure()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class SState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(SState))]
                public interface ISelf : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Notification)] Task Slow(int v);
                    [MetaMethod(Mode = ExecutionMode.Notification)] ValueTask Boom(int v);
                    [MetaMethod(Mode = ExecutionMode.Notification)] Task Faulted(int v);
                    [MetaMethod(Mode = ExecutionMode.Notification)] Task Quick(int v);
                }

                [MetaServiceImpl(typeof(ISelf), typeof(SState))]
                public partial class Self : ISelf
                {
                    public int Quicks;
                    // Never completes. Task.Yield would race: its continuation can finish on the
                    // thread pool before the caller checks IsCompleted.
                    private readonly TaskCompletionSource _never = new();
                    public async Task Slow(int v) { await _never.Task; }
                    // Both return an already-faulted awaitable instead of throwing from the call,
                    // so only the caller's GetResult() can surface the failure.
                    #pragma warning disable CS1998
                    public async ValueTask Boom(int v) { throw new System.ArgumentException("boom"); }
                    #pragma warning restore CS1998
                    public Task Faulted(int v) => Task.FromException(new System.FormatException("faulted"));
                    public Task Quick(int v) { Quicks += v; return Task.CompletedTask; }
                }

                [MetaService(StateType = typeof(SState))]
                public interface IUser : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] void Go(string id); }

                [MetaServiceImpl(typeof(IUser), typeof(SState), typeof(ISelf))]
                public partial class User : IUser { public void Go(string id) => GetISelf(id).Quick(1); }
            }
            """);
        Assert.True(result.Errors.Count == 0, result.ErrorText);

        using var image = new MemoryStream();
        Assert.True(result.Output.Emit(image).Success);
        var assembly = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(image.ToArray()));
        var impl = Activator.CreateInstance(assembly.GetType("GenTest.Self")!)!;
        var sibling = Activator.CreateInstance(assembly.GetType("GenTest.SelfSiblingCaller")!, impl)!;

        object? Call(string name) => sibling.GetType().GetMethod(name, new[] { typeof(int) })!.Invoke(sibling, new object[] { 2 });

        Call("Quick");
        Assert.Equal(2, (int)impl.GetType().GetField("Quicks")!.GetValue(impl)!);

        var suspended = Assert.Throws<System.Reflection.TargetInvocationException>(() => Call("Slow"));
        Assert.IsType<InvalidOperationException>(suspended.InnerException);

        var failed = Assert.Throws<System.Reflection.TargetInvocationException>(() => Call("Boom"));
        Assert.IsType<ArgumentException>(failed.InnerException);

        var faulted = Assert.Throws<System.Reflection.TargetInvocationException>(() => Call("Faulted"));
        Assert.IsType<FormatException>(faulted.InnerException);
    }

    [Fact]
    public void OverloadsUnderAliases_AreNotAClash()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class OState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(OState))]
                public interface IOver : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Notification)] void Notify(int v);
                    [MetaMethod(Mode = ExecutionMode.Notification, Alias = "NotifyStr")] void Notify(string v);
                }

                [MetaServiceImpl(typeof(IOver), typeof(OState))]
                public partial class Over : IOver
                {
                    public void Notify(int v) { State.V = v; }
                    public void Notify(string v) { State.V = v.Length; }
                }

                [MetaService(StateType = typeof(OState))]
                public interface IUser : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] void Go(string id); }

                [MetaServiceImpl(typeof(IUser), typeof(OState), typeof(IOver))]
                public partial class User : IUser { public void Go(string id) { GetIOver(id).Notify(1); GetIOver(id).Notify("x"); } }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
    }

    [Fact]
    public void StateAwareTransformer_BlocksTheSynchronousCallerToo()
    {
        static string Source(string callerBody) => GenericHeader + $$"""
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
                    [MetaMethod(Mode = ExecutionMode.Notification)] void Push(Item item);
                }

                [MetaServiceImpl(typeof(ITarget), typeof(TState))]
                public partial class Target : ITarget { public void Push(Item item) { State.V = item.Id; } }

                [MessagePack.MessagePackObject]
                public partial class CallerState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(CallerState))]
                public interface ICaller : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] void Go(string id); }

                [MetaServiceImpl(typeof(ICaller), typeof(CallerState), typeof(ITarget))]
                public partial class Caller : ICaller { public void Go(string id) { {{callerBody}} } }
            }
            """;

        // Generated code alone compiles, ServerApi included (its synchronous member calls the
        // equally obsolete XAsync).
        Assert.True(RunServer(Source("")).Errors.Count == 0);

        var called = RunShared(Source("GetITarget(id).Push(new Item());"));
        Assert.Contains(called.Errors, e => e.Id == "CS0619" && e.GetMessage().Contains("cannot box against another entity's state"));
    }

    [Fact]
    public void SynchronousName_ClashingWithAnotherCaller_IsACompileError()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class CState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                [MetaService(StateType = typeof(CState))]
                public interface IClash : IMetaService
                {
                    // Generates FooAsync(int)...
                    [MetaMethod(Mode = ExecutionMode.Server)] void Foo(int v);
                    // ...which the synchronous form of this one would also be.
                    [MetaMethod(Mode = ExecutionMode.Notification)] void FooAsyncAsync(int v);
                }

                [MetaServiceImpl(typeof(IClash), typeof(CState))]
                public partial class Clash : IClash
                {
                    public void Foo(int v) { State.V = v; }
                    public void FooAsyncAsync(int v) { State.V = -v; }
                }

                [MetaService(StateType = typeof(CState))]
                public interface IUser : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] Task Go(string id); }

                [MetaServiceImpl(typeof(IUser), typeof(CState), typeof(IClash))]
                public partial class User : IUser { public Task Go(string id) => GetIClash(id).FooAsync(1); }
            }
            """);

        Assert.Contains(result.Errors, e => e.GetMessage().Contains("FooAsyncAsync") && e.GetMessage().Contains("clashes"));
    }
}
