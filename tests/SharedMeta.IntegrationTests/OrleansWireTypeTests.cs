using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using SharedMeta.Core;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// Inter-silo copies go through the Orleans serializer with every SharedMeta assembly loaded;
/// guards against a converter or surrogate that drops fields of a wire type.
/// </summary>
public class OrleansWireTypeTests
{
    private static Serializer CreateSerializer()
    {
        var services = new ServiceCollection();
        services.AddSerializer(b =>
        {
            b.AddAssembly(typeof(RpcCall).Assembly);
            b.AddAssembly(typeof(SharedMeta.Server.Core.Grains.IEntityGrainBase).Assembly);
            b.AddAssembly(typeof(SharedMeta.Orleans.Grains.LobbyGrain).Assembly);
        });
        return services.BuildServiceProvider().GetRequiredService<Serializer>();
    }

    [Fact]
    public void RpcCall_RoundTripsEveryField()
    {
        var call = new RpcCall
        {
            MethodId = 1234,
            Payload = new byte[] { 1, 2, 3 },
            Debug = new PayloadDebug { PayloadItemInfo = new() { "a" } },
            CallerId = "caller",
            ReplayPayload = new byte[] { 9, 8 },
            IsCrossOptimistic = true,
            ServerTimeTicks = 638_000_000_000_000_000,
            DeepDesyncActive = true,
            CallerClientVersion = "1.2.3",
            CallerPermissions = new[] { "admin" },
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ClientInstanceId = Guid.NewGuid(),
            CallCounter = 17,
            CrossCallPath = "1.0",
        };

        var serializer = CreateSerializer();
        var copy = serializer.Deserialize<RpcCall>(serializer.SerializeToArray(call));

        Assert.Equal(call.MethodId, copy.MethodId);
        Assert.Equal(call.Payload.ToArray(), copy.Payload.ToArray());
        Assert.Equal(new[] { "a" }, copy.Debug?.PayloadItemInfo);
        Assert.Equal(call.CallerId, copy.CallerId);
        Assert.Equal(call.ReplayPayload.ToArray(), copy.ReplayPayload.ToArray());
        Assert.True(copy.IsCrossOptimistic);
        Assert.Equal(call.ServerTimeTicks, copy.ServerTimeTicks);
        Assert.True(copy.DeepDesyncActive);
        Assert.Equal(call.CallerClientVersion, copy.CallerClientVersion);
        Assert.Equal(call.CallerPermissions, copy.CallerPermissions);
        Assert.Equal(call.TraceParent, copy.TraceParent);
        Assert.Equal(call.ClientInstanceId, copy.ClientInstanceId);
        Assert.Equal(call.CallCounter, copy.CallCounter);
        Assert.Equal(call.CrossCallPath, copy.CrossCallPath);
    }
}
