using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>
/// <c>PatchTrackingPolicy</c> must generate <c>{Impl}_PatchTracked</c> and advertise
/// <c>PatchTrackingAvailable = true</c> for server-only (<c>GenerateClientApi = false</c>) and
/// <c>Notification</c> services too — subscribers replay their broadcasts locally, so version
/// fallbacks, config boundaries, and <c>ServerPatch</c> all rely on the tracked copy.
/// </summary>
public class PatchTrackingPolicyGenerationTests
{
    private static string SingleMethodService(string methodAttr, string serviceExtraAttrs = "", string extraTypes = "") => GenericHeader + $$"""
        namespace GenTest
        {
        {{extraTypes}}
            [MessagePack.MessagePackObject]
            public partial class SState : ISharedState
            {
                [MessagePack.Key(0)] public int Value { get; set; }
            }

            [MetaService(StateType = typeof(SState))]
            {{serviceExtraAttrs}}
            public interface IServerOnlySvc : IMetaService
            {
                {{methodAttr}}
                void Apply(int delta);
            }

            [MetaServiceImpl(typeof(IServerOnlySvc), typeof(SState))]
            public partial class ServerOnlySvc : IServerOnlySvc
            {
                public void Apply(int delta)
                {
                    State.Value += delta;
                }
            }
        }
        """;

    [Theory]
    [InlineData("[MetaMethod(Mode = ExecutionMode.ServerPatch, GenerateClientApi = false)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Notification, Version = 1)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false, Version = 1)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Optimistic, GenerateClientApi = false, Version = 1)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.CrossOptimistic, GenerateClientApi = false, Version = 1)]")]
    public void ServerOnlyAndNotification_GeneratePatchTrackedCopy_AndAdvertiseAvailable(string methodAttr)
    {
        var result = RunShared(SingleMethodService(methodAttr));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.True(result.HasFile("ServerOnlySvc_PatchTracked.g.cs"),
            "Expected _PatchTracked copy for server-only / Notification method.");

        var discovery = result.File("GameServiceDiscovery.g.cs");
        Assert.Contains("PatchTrackingAvailable = true", discovery);
    }

    [Theory]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Notification)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]")]
    public void ServerOnlyAndNotification_WithConfigBoundary_GeneratePatchTrackedCopy(string methodAttr)
    {
        const string configType = """
            [MetaConfig]
            [MetaConfigStructureBoundary("2.0")]
            public class BoundaryCfg { }
            """;

        var result = RunShared(SingleMethodService(
            methodAttr,
            serviceExtraAttrs: "[ServiceConfig(typeof(BoundaryCfg), \"Cfg\")]",
            extraTypes: configType));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.True(result.HasFile("ServerOnlySvc_PatchTracked.g.cs"));

        var discovery = result.File("GameServiceDiscovery.g.cs");
        Assert.Contains("PatchTrackingAvailable = true", discovery);
    }

    [Fact]
    public void Notification_OptedOutWithPatchTrackingFalse_DoesNotGenerateCopy()
    {
        var source = GenericHeader + """
            namespace GenTest
            {
                [MessagePack.MessagePackObject]
                public partial class SState : ISharedState
                {
                    [MessagePack.Key(0)] public int Value { get; set; }
                }

                [MetaService(StateType = typeof(SState), PatchTracking = false)]
                public interface IServerOnlySvc : IMetaService
                {
                    [MetaMethod(Mode = ExecutionMode.Notification, Version = 1)]
                    void Apply(int delta);
                }

                [MetaServiceImpl(typeof(IServerOnlySvc), typeof(SState))]
                public partial class ServerOnlySvc : IServerOnlySvc
                {
                    public void Apply(int delta) { State.Value += delta; }
                }
            }
            """;

        var result = RunShared(source);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.False(result.HasFile("ServerOnlySvc_PatchTracked.g.cs"));
        var discovery = result.File("GameServiceDiscovery.g.cs");
        Assert.Contains("PatchTrackingAvailable = false", discovery);
    }

    [Theory]
    [InlineData("[MetaMethod(Mode = ExecutionMode.ServerReplace, GenerateClientApi = false, Version = 1)]")]
    [InlineData("[MetaMethod(Mode = ExecutionMode.Signal, GenerateClientApi = false, Version = 1)]")]
    public void NonReplayingServerOnlyModes_DoNotGeneratePatchTrackedCopy(string methodAttr)
    {
        var result = RunShared(SingleMethodService(methodAttr));
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        Assert.False(result.HasFile("ServerOnlySvc_PatchTracked.g.cs"));
        var discovery = result.File("GameServiceDiscovery.g.cs");
        Assert.Contains("PatchTrackingAvailable = false", discovery);
    }
}
