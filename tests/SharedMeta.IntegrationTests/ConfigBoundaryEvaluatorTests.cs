using System.Collections.Generic;
using SharedMeta.Core;
using SharedMeta.Core.Transport;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// ConfigBoundaryEvaluator (per-entity force-patch compute). Pure semantics tests —
/// the OPEN-CLOSED config evolution rule is asymmetric, per config type:
/// <code>force-patch ⇔ clientCode[T] &lt; boundary(T) AND pinned[T] >= boundary(T)</code>
/// Server config classes evolve additively (new fields added, old fields kept and marked
/// deprecated). A NEW client can read OLD config bytes natively (deprecated fields handled
/// by old method paths). An OLD client CANNOT read NEW config bytes — it doesn't know about
/// fields the new structure added.
/// </summary>
public class ConfigBoundaryEvaluatorTests
{
    private static MetaConfigVersion V(int major, int minor) => new(major, minor, 0);

    private static Dictionary<string, MetaConfigVersion> At(params (string Type, MetaConfigVersion Version)[] entries)
    {
        var map = new Dictionary<string, MetaConfigVersion>();
        foreach (var (type, version) in entries) map[type] = version;
        return map;
    }

    private static Dictionary<string, MetaConfigVersion> At(MetaConfigVersion version) => At(("Cfg", version));

    private static ConfigBoundaryEntry Boundary(string configType, string minVer)
        => new() { ConfigTypeFullName = configType, MinConfigVersion = minVer };

    private static ServerMethodEntry ServerMethod(string service, params string[] configTypes)
        => new() { ServiceName = service, Alias = "X", Version = 0, ConfigTypeFullNames = configTypes, Mode = ExecutionMode.Optimistic };

    private static ServerMethodEntry ServerMethod(string service, string configType, bool patchTracking)
        => new() { ServiceName = service, Alias = "X", Version = 0, ConfigTypeFullNames = new[] { configType }, PatchTrackingAvailable = patchTracking, Mode = ExecutionMode.Optimistic };

    [Theory]
    [InlineData(ExecutionMode.Query, true)]
    [InlineData(ExecutionMode.Query, false)]
    [InlineData(ExecutionMode.LocalQuery, true)]
    [InlineData(ExecutionMode.ServerReplace, true)]
    [InlineData(ExecutionMode.ServerReplace, false)]
    [InlineData(ExecutionMode.Signal, true)]
    [InlineData(ExecutionMode.Signal, false)]
    public void ServiceWithoutAClientRunBody_IsNotAffected(ExecutionMode mode, bool clientApi)
    {
        // Such a service has no patch-tracked copy (PatchTrackingAvailable = false); counting it as
        // affected would reject the subscription as if it had opted out of patch tracking.
        var method = new ServerMethodEntry
        {
            ServiceName = "IReads", Alias = "X", ConfigTypeFullNames = new[] { "Cfg" },
            Mode = mode, GenerateClientApi = clientApi,
        };
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { method },
            pinned: At(V(2, 0)), clientCode: At(V(1, 0)));
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(ExecutionMode.Optimistic, false)]
    [InlineData(ExecutionMode.Server, false)]
    [InlineData(ExecutionMode.CrossOptimistic, false)]
    [InlineData(ExecutionMode.Notification, false)]
    public void ServerOnlyAndNotificationMethods_AreAffectedByConfigBoundary(ExecutionMode mode, bool clientApi)
    {
        // Subscribers replay broadcasts of GenerateClientApi=false and Notification methods locally,
        // so crossing a config structure boundary must force-patch these services too.
        var method = new ServerMethodEntry
        {
            ServiceName = "IServerOnly", Alias = "X", ConfigTypeFullNames = new[] { "Cfg" },
            Mode = mode, GenerateClientApi = clientApi,
        };
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { method },
            pinned: At(V(2, 0)), clientCode: At(V(1, 0)));
        Assert.Equal(new[] { "IServerOnly" }, result);
    }

    private static List<string> Compute(
        ConfigBoundaryEntry[] boundaries, ServerMethodEntry[] methods,
        Dictionary<string, MetaConfigVersion> pinned, Dictionary<string, MetaConfigVersion> clientCode,
        List<string>? requirements = null)
        => SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.ComputeAffectedServices(
            boundaries, methods, pinned, clientCode, requirements);

    [Fact]
    public void EntityAndClientBothOnOldConfig_NoForcePatch()
    {
        // Entity pinned 1.0, client code-version 1.0. Neither side of the 2.0 boundary —
        // direct execution OK.
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(1, 0)), clientCode: At(V(1, 0)));
        Assert.Empty(result);
    }

    [Fact]
    public void EntityOldClientNew_NoForcePatch()
    {
        // Entity pinned 1.0 (old config bytes), client code-version 2.0 (NEW schema). Under
        // open-closed evolution, the new client KNOWS the old schema is a strict subset of its
        // new class — deprecated fields are present in code, just unused by old methods. The
        // new client can natively replay the old method body against 1.0 bytes; no patch needed.
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(1, 0)), clientCode: At(V(2, 0)));
        Assert.Empty(result);
    }

    [Fact]
    public void EntityNewClientOld_ForcePatch()
    {
        // Entity pinned 2.0 (NEW bytes), client code-version 1.0 (OLD schema). Client's
        // config class is missing the new fields entirely — it cannot deserialize the 2.0
        // bytes correctly. Force-patch: client applies the state diff and never tries to
        // interpret 2.0 structure. The asymmetric "only old-on-new" case.
        var requirements = new List<string>();
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(2, 0)), clientCode: At(V(1, 0)), requirements);
        Assert.Equal(new[] { "IService" }, result);
        Assert.Equal(new[] { "Cfg >= 2.0" }, requirements);
    }

    [Fact]
    public void TriggeredBoundary_IsDescribedWithItsReason()
    {
        var boundary = new ConfigBoundaryEntry { ConfigTypeFullName = "Cfg", MinConfigVersion = "2.0", Reason = "Difficulty was split" };
        SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.ComputeAffectedServices(
            new[] { boundary, Boundary("Cfg", "1.5"), Boundary("Cfg", "3.0") }, new[] { ServerMethod("IService", "Cfg") },
            At(V(2, 0)), At(V(1, 0)), out var triggered);

        Assert.Equal("Cfg >= 2.0 (Difficulty was split); Cfg >= 1.5", SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.Describe(triggered));
    }

    [Fact]
    public void EntityAndClientBothOnNewConfig_NoForcePatch()
    {
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(2, 0)), clientCode: At(V(2, 0)));
        Assert.Empty(result);
    }

    [Fact]
    public void MultipleBoundariesAcrossMultipleConfigs()
    {
        // CfgA boundary at 2.0; CfgB boundary at 3.0. Client at 1.0 (below both), entity
        // pinned at 2.5. Only CfgA's boundary triggers (clientCode 1.0 < 2.0 <= pinned 2.5).
        // CfgB's boundary at 3.0 does NOT trigger (pinned 2.5 < 3.0).
        var result = Compute(
            new[] { Boundary("CfgA", "2.0"), Boundary("CfgB", "3.0") },
            new[] { ServerMethod("IA", "CfgA"), ServerMethod("IB", "CfgB") },
            pinned: At(("CfgA", V(2, 5)), ("CfgB", V(2, 5))),
            clientCode: At(("CfgA", V(1, 0)), ("CfgB", V(1, 0))));
        Assert.Equal(new[] { "IA" }, result);
    }

    [Fact]
    public void EachConfigTypeIsJudgedAgainstItsOwnVersions()
    {
        // Same boundary number on both types, but only CfgB actually sits across it: the
        // client is behind on CfgB and current on CfgA. A single shared version (the old
        // primary-only model) would have force-patched both services or neither.
        var result = Compute(
            new[] { Boundary("CfgA", "2.0"), Boundary("CfgB", "2.0") },
            new[] { ServerMethod("IA", "CfgA"), ServerMethod("IB", "CfgB") },
            pinned: At(("CfgA", V(2, 0)), ("CfgB", V(2, 0))),
            clientCode: At(("CfgA", V(2, 0)), ("CfgB", V(1, 0))));
        Assert.Equal(new[] { "IB" }, result);
    }

    [Fact]
    public void ServiceBindingSeveralConfigs_IsAffectedByAnyOfThem()
    {
        var result = Compute(
            new[] { Boundary("CfgB", "2.0") },
            new[] { ServerMethod("IShop", "CfgA", "CfgB"), ServerMethod("IOther", "CfgA") },
            pinned: At(("CfgA", V(1, 0)), ("CfgB", V(2, 0))),
            clientCode: At(("CfgA", V(1, 0)), ("CfgB", V(1, 0))));
        Assert.Equal(new[] { "IShop" }, result);
    }

    [Fact]
    public void BoundaryOnConfigTheEntityDoesNotBind_DoesNotApply()
    {
        var result = Compute(
            new[] { Boundary("Elsewhere", "2.0") },
            new[] { ServerMethod("IService", "Elsewhere") },
            pinned: At(V(2, 0)), clientCode: At(V(1, 0)));
        Assert.Empty(result);
    }

    [Fact]
    public void FarOlderClient_StillForcePatch()
    {
        // Distance doesn't matter; presence of any crossed boundary is what counts.
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(3, 5)), clientCode: At(V(1, 0)));
        Assert.Equal(new[] { "IService" }, result);
    }

    [Fact]
    public void ClientExactlyAtBoundary_NoForcePatch()
    {
        // Client code-version EXACTLY at the boundary (2.0). Client knows the new schema
        // (built against >= 2.0). No boundary in (2.0, 3.0] in this test → no force-patch.
        var result = Compute(new[] { Boundary("Cfg", "2.0") }, new[] { ServerMethod("IService", "Cfg") },
            pinned: At(V(3, 0)), clientCode: At(V(2, 0)));
        Assert.Empty(result);
    }

    // ── SplitByPatchTrackability: boundary force-patch is only serveable when the service has
    //    a patch-tracking copy; an opted-out service must be rejected, not empty-patched. ──

    [Fact]
    public void Split_PatchTrackableService_GoesToForcePatch()
    {
        SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.SplitByPatchTrackability(
            new[] { "IService" },
            new[] { ServerMethod("IService", "Cfg", patchTracking: true) },
            out var forcePatch, out var rejected);
        Assert.Equal(new[] { "IService" }, forcePatch);
        Assert.Empty(rejected);
    }

    [Fact]
    public void Split_OptedOutService_GoesToRejected()
    {
        // PatchTracking = false → no {Impl}_PatchTracked copy → can't ship a diff → reject.
        SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.SplitByPatchTrackability(
            new[] { "IService" },
            new[] { ServerMethod("IService", "Cfg", patchTracking: false) },
            out var forcePatch, out var rejected);
        Assert.Empty(forcePatch);
        Assert.Equal(new[] { "IService" }, rejected);
    }

    [Fact]
    public void Split_MixedServices_PartitionedByTrackability()
    {
        SharedMeta.Server.Core.Session.ConfigBoundaryEvaluator.SplitByPatchTrackability(
            new[] { "ITrackable", "IOptedOut" },
            new[]
            {
                ServerMethod("ITrackable", "Cfg", patchTracking: true),
                ServerMethod("IOptedOut", "Cfg", patchTracking: false),
            },
            out var forcePatch, out var rejected);
        Assert.Equal(new[] { "ITrackable" }, forcePatch);
        Assert.Equal(new[] { "IOptedOut" }, rejected);
    }
}
