using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Grains;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class ForcePatchSubscribersTests
{
    private static readonly string[] NoServices = Array.Empty<string>();
    private static readonly ushort[] NoMethods = Array.Empty<ushort>();

    private readonly ForcePatchSubscribers _subscribers = new(methodIdCapacity: 10);

    [Fact]
    public void MethodsOf_TakesServerIds_OfMethodsMarkedForThisClient()
    {
        var signature = new ClientSignatureAnnotated
        {
            // The client numbers its methods the other way round and does not know the server's method 1.
            ServerToClient = new ushort[] { 2, ClientSignatureAnnotated.UnknownClientMethodId, 1, 0 },
            Statuses = new[] { MethodStatus.Ok, MethodStatus.Rejected, MethodStatus.ForceServerPatch },
        };

        Assert.Equal(new ushort[] { 0 }, ForcePatchSubscribers.MethodsOf(signature));
        Assert.Empty(ForcePatchSubscribers.MethodsOf(null));
    }

    [Fact]
    public void NobodyNeedsAnything_AtFirst()
    {
        Assert.False(_subscribers.AnyoneNeedsMethod(0));
        Assert.False(_subscribers.AnyoneNeedsService("A"));
        Assert.False(_subscribers.NeedsPatch("p", "A", 0, null));
    }

    [Fact]
    public void Needs_LastUntilTheLastPlayerWithThemLeaves()
    {
        _subscribers.Set("p1", new ushort[] { 0, 3 }, new[] { "A" });
        _subscribers.Set("p2", new ushort[] { 3 }, new[] { "A" });

        _subscribers.Remove("p1");
        Assert.False(_subscribers.AnyoneNeedsMethod(0));
        Assert.True(_subscribers.AnyoneNeedsMethod(3));
        Assert.True(_subscribers.AnyoneNeedsService("A"));

        _subscribers.Remove("p2");
        _subscribers.Remove("p2");
        Assert.False(_subscribers.AnyoneNeedsMethod(3));
        Assert.False(_subscribers.AnyoneNeedsService("A"));
    }

    [Fact]
    public void Set_ReplacesWhatThePlayerNeededBefore()
    {
        _subscribers.Set("p", new ushort[] { 3 }, new[] { "A" });
        _subscribers.Set("p", new ushort[] { 4 }, new[] { "B" });

        Assert.False(_subscribers.AnyoneNeedsMethod(3));
        Assert.False(_subscribers.AnyoneNeedsService("A"));
        Assert.True(_subscribers.NeedsPatch("p", "other", 4, null));
        Assert.True(_subscribers.NeedsPatch("p", "B", 0, null));

        _subscribers.Set("p", NoMethods, NoServices);
        Assert.False(_subscribers.AnyoneNeedsMethod(4));
        Assert.False(_subscribers.AnyoneNeedsService("B"));
        Assert.False(_subscribers.NeedsPatch("p", "B", 4, null));
    }

    [Fact]
    public void NeedsPatch_IsAboutOnePlayer_AndCountsPatchedTriggers()
    {
        _subscribers.Set("old", new ushort[] { 5 }, NoServices);

        Assert.True(_subscribers.NeedsPatch("old", "A", 5, null));
        Assert.False(_subscribers.NeedsPatch("new", "A", 5, null));
        Assert.False(_subscribers.NeedsPatch("old", "A", 6, null));
        Assert.True(_subscribers.NeedsPatch("old", "A", 6, new ushort[] { 7, 5 }));
        Assert.False(_subscribers.NeedsPatch("old", "A", 6, new ushort[] { 7 }));
    }

    [Fact]
    public void AnyoneNeedsMethod_UnknownId_IsNo()
    {
        _subscribers.Set("p", new ushort[] { 9 }, NoServices);

        Assert.True(_subscribers.AnyoneNeedsMethod(9));
        Assert.False(_subscribers.AnyoneNeedsMethod(10));
    }
}
