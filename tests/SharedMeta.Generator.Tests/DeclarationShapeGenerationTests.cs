using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// Declaration shapes the generator must accept as written: partial types across files, a state
/// that gets ISharedState from its base class, and types that share a short name.
/// </summary>
public class DeclarationShapeGenerationTests
{
    [Fact]
    public void PartialServiceInterface_MethodsInEveryPartAreDispatched()
    {
        var result = RunShared(new[]
        {
            GenericHeader + """
                namespace GenTest
                {
                    [MessagePack.MessagePackObject]
                    public partial class PState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                    [MetaService(StateType = typeof(PState))]
                    public partial interface IParts : IMetaService
                    {
                        [MetaMethod(Mode = ExecutionMode.Server)] int First();
                    }
                }
                """,
            """
                using SharedMeta.Core;
                namespace GenTest
                {
                    public partial interface IParts
                    {
                        [MetaMethod(Mode = ExecutionMode.Server)] int Second();
                    }
                }
                """,
            """
                namespace GenTest
                {
                    [SharedMeta.Core.MetaServiceImpl(typeof(IParts), typeof(PState))]
                    public partial class Parts : IParts
                    {
                        public int First() => State.V;
                        public int Second() => State.V + 1;
                    }
                }
                """,
        });

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("IParts_Second_v0", result.File("IPartsDispatcher.g.cs"));
        Assert.Contains("SecondAsync(", result.File("PartsApiClient.g.cs"));
    }

    [Fact]
    public void PartialImpl_PatchTrackedCopy_CopiesEveryPart()
    {
        var result = RunShared(new[]
        {
            GenericHeader + """
                namespace GenTest
                {
                    [MessagePack.MessagePackObject]
                    public partial class DState : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }

                    [MetaService(StateType = typeof(DState))]
                    public interface IDeep : IMetaService
                    {
                        [MetaMethod(Mode = ExecutionMode.Optimistic)] void A();
                        [MetaMethod(Mode = ExecutionMode.Optimistic)] void B();
                    }

                    [MetaServiceImpl(typeof(IDeep), typeof(DState), DeepDesync = true)]
                    public partial class Deep : IDeep
                    {
                        public void A() { State.V++; }
                    }
                }
                """,
            """
                namespace GenTest
                {
                    public partial class Deep
                    {
                        public void B() { State.V += 2; }
                    }
                }
                """,
        });

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.Contains("public void B()", result.File("Deep_PatchTracked.g.cs"));
    }

    [Fact]
    public void PartialState_DeclaringISharedStateTwice_GeneratesOnce_AndBaseClassStatesAreFound()
    {
        var result = RunShared(new[]
        {
            GenericHeader + """
                namespace GenTest
                {
                    [MessagePack.MessagePackObject]
                    public partial class Twice : ISharedState { [MessagePack.Key(0)] public int A { get; set; } }

                    public abstract class StateBase : ISharedState { }

                    [MessagePack.MessagePackObject]
                    public partial class Derived : StateBase { [MessagePack.Key(0)] public int C { get; set; } }
                }
                """,
            """
                namespace GenTest
                {
                    public partial class Twice : SharedMeta.Core.ISharedState { [MessagePack.Key(1)] public int B { get; set; } }
                }
                """,
        });

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.True(result.HasFile("TwicePatch.g.cs"));
        Assert.True(result.HasFile("DerivedPatch.g.cs"));
    }

    [Fact]
    public void ServicesWithTheSameShortName_InDifferentNamespaces_DoNotAbortTheGenerator()
    {
        var result = RunShared(GenericHeader + """
            namespace GenTest.A
            {
                [MessagePack.MessagePackObject]
                public partial class S : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }
                [MetaService(StateType = typeof(S))]
                public interface IThing : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] int Get(); }
                [MetaServiceImpl(typeof(IThing), typeof(S))]
                public partial class Thing : IThing { public int Get() => State.V; }
            }
            namespace GenTest.B
            {
                [MessagePack.MessagePackObject]
                public partial class S : ISharedState { [MessagePack.Key(0)] public int V { get; set; } }
                [MetaService(StateType = typeof(S))]
                public interface IThing : IMetaService { [MetaMethod(Mode = ExecutionMode.Server)] int Get(); }
                [MetaServiceImpl(typeof(IThing), typeof(S))]
                public partial class Thing : IThing { public int Get() => State.V; }
            }
            """);

        Assert.DoesNotContain(result.GeneratorDiagnostics, d => d.Id == "CS8785");
        Assert.True(result.HasFile("GenTest.A.IThingDispatcher.g.cs"));
        Assert.True(result.HasFile("GenTest.B.IThingDispatcher.g.cs"));
    }

    [Fact]
    public void StatelessConfigs_WithTheSameShortName_BuildTheServerVersionSource()
    {
        var result = RunServer(GenericHeader + """
            namespace GenTest.A
            {
                [MetaConfig] public class PricingConfig { public int Cost { get; set; } }
                [StatelessMetaService(typeof(PricingConfig))] public interface IPriceA { int Get(); }
                [StatelessMetaServiceImpl(typeof(IPriceA))] public partial class PriceA : IPriceA { public int Get() => Config.Cost; }
            }
            namespace GenTest.B
            {
                [MetaConfig] public class PricingConfig { public int Cost { get; set; } }
                [StatelessMetaService(typeof(PricingConfig))] public interface IPriceB { int Get(); }
                [StatelessMetaServiceImpl(typeof(IPriceB))] public partial class PriceB : IPriceB { public int Get() => Config.Cost; }
            }
            """);

        Assert.True(result.Errors.Count == 0, result.ErrorText);
        var source = result.File("GeneratedStatelessConfigVersionSource.g.cs");
        Assert.Contains("_n == typeof(GenTest.A.PricingConfig).FullName:", source);
        Assert.Contains("_n == typeof(GenTest.B.PricingConfig).FullName:", source);
        Assert.DoesNotContain("\"PricingConfig\"", source);   // the ambiguous short name routes nowhere
    }
}
