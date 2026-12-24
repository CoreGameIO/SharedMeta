using SharedMeta.Client.Network;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Packets;
using SharedMeta.Serialization.MemoryPack;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// CrossOptimistic compares what nested cross-entity calls returned locally with what the server
/// recorded. The comparison used to be an empty loop: a divergent nested result was never reported.
/// </summary>
public class CrossEntityResultComparisonTests
{
    private static readonly IMetaSerializer Serializer = new MemoryPackMetaSerializer();

    private sealed class Recorder : IDesyncDiagnostics
    {
        public readonly List<(string Target, byte[] Server, byte[] Local)> Mismatches = new();
        public int ResultsSeen;

        public void OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult) { }
        public void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) => ResultsSeen++;
        public void OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta) { }
        public void OnCrossEntityResultMismatch(string serviceName, string methodName, string targetEntityId,
            ushort serverMethodId, byte[] serverResultBytes, byte[] localResultBytes)
            => Mismatches.Add((targetEntityId, serverResultBytes, localResultBytes));
        public Task<StateComparisonResult> CompareFullStateAsync(string entityId) => Task.FromResult(new StateComparisonResult());
    }

    private static CrossEntityOperationInfo Server(string entityId, object? result, ushort methodId = 1) => new()
    {
        EntityId = entityId,
        MethodId = methodId,
        ResultBytes = result == null ? ReadOnlyMemory<byte>.Empty : Serializer.Pack(result.GetType(), result).ToArray(),
    };

    private static CrossEntityOperationInfo ServerTyped<T>(string entityId, T? result, ushort methodId = 1) where T : class => new()
    {
        EntityId = entityId,
        MethodId = methodId,
        ResultBytes = Serializer.Pack(typeof(T), result!).ToArray(),
    };

    private static CrossEntityLocalResult Local(string entityId, object? result, ushort methodId = 1)
        => Local(entityId, result?.GetType(), result, methodId);

    private static CrossEntityLocalResult LocalTyped<T>(string entityId, T? result, ushort methodId = 1) where T : class
        => Local(entityId, typeof(T), result, methodId);

    private static CrossEntityLocalResult Local(string entityId, Type? resultType, object? result, ushort methodId) => new()
    {
        EntityId = entityId,
        MethodId = methodId,
        ServiceName = "IWallet",
        MethodName = "TrySpend",
        ResultType = resultType,
        Result = result,
        ResultBytes = resultType == null ? Array.Empty<byte>() : Serializer.Pack(resultType, result!).ToArray(),
    };

    [Fact]
    public void MatchingResults_ReportNoMismatch()
    {
        var diagnostics = new Recorder();
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { Server("w1", true), Server("w2", 42) },
            new() { Local("w1", true), Local("w2", 42) },
            Serializer, diagnostics);

        Assert.Equal(0, mismatches);
        Assert.Empty(diagnostics.Mismatches);
        Assert.Equal(2, diagnostics.ResultsSeen);
    }

    [Fact]
    public void DivergentResult_IsReported()
    {
        var diagnostics = new Recorder();
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { Server("w1", false) },
            new() { Local("w1", true) },
            Serializer, diagnostics);

        Assert.Equal(1, mismatches);
        Assert.Equal("w1", Assert.Single(diagnostics.Mismatches).Target);
    }

    [Fact]
    public void CallsTheClientDidNotRunLocally_AreSkipped_NotMisaligned()
    {
        // The server made three calls; the client was not subscribed to "other" and recorded only two.
        var diagnostics = new Recorder();
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { Server("w1", 10), Server("other", 999), Server("w2", 20) },
            new() { Local("w1", 10), Local("w2", 20) },
            Serializer, diagnostics);

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void VoidCalls_HaveNothingToCompare()
    {
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { Server("w1", null) },
            new() { Local("w1", null) },
            Serializer, null);

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void NullLocalResult_OfANonVoidMethod_IsComparedByDeclaredType()
    {
        var diagnostics = new Recorder();
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { ServerTyped<string>("w1", "found") },
            new() { LocalTyped<string>("w1", null) },
            Serializer, diagnostics);

        Assert.Equal(1, mismatches);
        Assert.Equal("w1", Assert.Single(diagnostics.Mismatches).Target);
    }

    [Fact]
    public void NullOnBothSides_OfANonVoidMethod_Matches()
    {
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { ServerTyped<string>("w1", null) },
            new() { LocalTyped<string>("w1", null) },
            Serializer, null);

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void SameEntity_DifferentMethods_PairByMethodId()
    {
        // The server's list has a method-2 call on w1 the client has no record of; the client's
        // method-1 result must pair with the server's method-1 result, not with method 2's.
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            new() { Server("w1", 999, methodId: 2), Server("w1", 10, methodId: 1) },
            new() { Local("w1", 10, methodId: 1) },
            Serializer, null);

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void LocalCallWithoutAServerCounterpart_IsAMismatch()
    {
        var diagnostics = new Recorder();
        var mismatches = OptimisticSend.CompareCrossEntityResults("IShop", "Buy",
            null,
            new() { Local("w1", 10) },
            Serializer, diagnostics);

        Assert.Equal(1, mismatches);
        Assert.Empty(Assert.Single(diagnostics.Mismatches).Server);
    }
}
