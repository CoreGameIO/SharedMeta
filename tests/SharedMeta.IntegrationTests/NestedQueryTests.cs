using SharedMeta.Debug.InProcess;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Test.Meta1.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// A query runs outside any replay operation. <c>Context.GetState&lt;T&gt;</c> inside it still records
/// its result, which must not fail for want of an operation in progress — on a cold grain ("No
/// operation in progress") or a warm one ("Writer already completed"). Cross-entity calls from a
/// query are a build error (read-only contract).
/// </summary>
[Collection(TestClusterCollection.Name)]
public class NestedQueryTests
{
    private readonly TestClusterFixture _fixture;

    public NestedQueryTests(TestClusterFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task QueryReadingAnotherEntitysState_ReturnsIt()
    {
        var server = new InProcessServer(_fixture.CreateHandlerFactory());
        await using var client = new TestClientSetup(server, $"nq-{Guid.NewGuid():N}");
        await client.ConnectAsync();

        var target = $"nq_target_{Guid.NewGuid():N}";
        var source = $"nq_source_{Guid.NewGuid():N}";
        var targetApi = await client.CreateResolver().GetServiceAsync<CounterServiceApiClient>(target);
        await targetApi.AddValueAsync(7, 1);

        var query = new CounterServiceQueryApi(client.Connection, client.Serializer).EntityApi(source);
        Assert.Equal(7, await query.PeekOtherSumAsync(target));   // cold source grain
        Assert.Equal(7, await query.PeekOtherSumAsync(target));   // warm
    }
}
