using System.Text;
using MemoryPack;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Orleans;
using Orleans.Serialization;
using Orleans.Storage;
using SharedMeta.Core.Packets;
using SharedMeta.IntegrationTests.Infrastructure;
using SharedMeta.Server.Core.Grains;
using SharedMeta.Test.Meta1.SecondNamespace;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>The marks are written by whatever serializer the host's grain storage uses.</summary>
[Collection(TestClusterCollection.Name)]
public class AppliedCallMarksStorageTests
{
    private readonly IServiceProvider _services;

    public AppliedCallMarksStorageTests(TestClusterFixture fixture) => _services = fixture.Cluster.Client.ServiceProvider;

    [Theory]
    [InlineData("memorypack")]
    [InlineData("messagepack")]
    [InlineData("orleans")]
    [InlineData("json")]
    public void EverythingComesBack(string storage)
    {
        var marks = new AppliedCallMarks();
        var now = DateTime.UtcNow.Ticks;
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        marks.Record("p1", first, 10, now, null, 256, clientTimeTicks: now - 5);
        marks.Record("p1", second, 4, now, null, 256);
        marks.RecordClientTime("p2", now - 7, now, null, 256);
        var nested = new CrossEntityOperationInfo { EntityId = "ledger", StateTypeId = 3, MethodId = 9, EntitySequenceNumber = 12, ResultBytes = new byte[] { 7, 8 } };
        marks.RecordCrossCall("p1", second, 5, new CrossCallAnswer
        {
            Path = "0", MethodId = 7, ArgsCrc = uint.MaxValue, EntitySequence = 5, ResultBytes = [1],
            Nested = [NestedCallAnswer.From(nested)], MissingTargetSequences = MissingSequences.AnswerLost,
        }, now, null, 256);
        marks.RecordCrossCall("p1", second, 5, new CrossCallAnswer { Path = "1", MethodId = 8 }, now, null, 256);

        var restored = RoundTrip(storage, marks);

        Assert.Equal(["p1", "p2"], restored.Players.Keys.Order());
        Assert.Equal(2, restored.Players["p1"].Instances.Count);
        Assert.Equal(10, restored.AppliedCounter("p1", first, now, null));
        Assert.Equal(4, restored.AppliedCounter("p1", second, now, null));
        Assert.Equal(0, restored.AppliedCounter("p1", first, now + 1, TimeSpan.Zero));
        Assert.Equal(now - 5, restored.LastClientTimeTicks("p1"));
        Assert.Equal(now - 7, restored.LastClientTimeTicks("p2"));

        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat,
            restored.FindCrossCall("p1", second, 5, "0", 7, uint.MaxValue, now, null, out var answer));
        Assert.Equal(5, answer!.EntitySequence);
        Assert.Equal([1], answer.ResultBytes);
        Assert.Equal(MissingSequences.AnswerLost, answer.MissingTargetSequences);
        var operation = Assert.Single(answer.Nested!).ToOperation();
        Assert.Equal(("ledger", (ushort)3, (ushort)9, 12L),
            (operation.EntityId, operation.StateTypeId, operation.MethodId, operation.EntitySequenceNumber));
        Assert.Equal([7, 8], operation.ResultBytes.ToArray());

        Assert.Equal(AppliedCallMarks.CrossCallMatch.Repeat, restored.FindCrossCall("p1", second, 5, "1", 8, 0, now, null, out answer));
        Assert.Null(answer!.Nested);
        Assert.Empty(answer.ResultBytes);
    }

    /// <summary>The record as 0.55 wrote it: the state comes back, the marks start empty.</summary>
    [Theory]
    [InlineData("memorypack")]
    [InlineData("messagepack")]
    [InlineData("orleans")]
    [InlineData("json")]
    public void RecordWithPackedMarks_KeepsItsState(string storage)
    {
        var packedMarks = Enumerable.Range(0, 500).Select(i => (byte)i).ToArray();
        byte[] bytes;
        if (storage == "json")
        {
            var json = Write(storage, new EntityGrainState<OutpostState>
            {
                UserState = new OutpostState { Supplies = 5 }, EntitySequenceNumber = 9, Version = 3,
                ServerRandomBytes = [3], OptimisticRandomBytes = [4, 4], NamedRandomsBytes = [7, 7, 7],
            });
            var record = JObject.Parse(Encoding.UTF8.GetString(json));
            record.Remove("AppliedCallMarks");
            record["AppliedCallMarksBytes"] = packedMarks;
            bytes = Encoding.UTF8.GetBytes(record.ToString());
        }
        else
        {
            bytes = Write(storage, new EntityRecordWithPackedMarks
            {
                UserState = new OutpostState { Supplies = 5 }, EntitySequenceNumber = 9, Version = 3,
                ServerRandomBytes = [3], OptimisticRandomBytes = [4, 4], NamedRandomsBytes = [7, 7, 7], AppliedCallMarksBytes = packedMarks,
            });
        }

        var restored = Read<EntityGrainState<OutpostState>>(storage, bytes);

        Assert.Equal((5, 9L, 3), (restored.UserState.Supplies, restored.EntitySequenceNumber, restored.Version));
        Assert.Equal([3], restored.ServerRandomBytes!);
        Assert.Equal([4, 4], restored.OptimisticRandomBytes!);
        Assert.Equal([7, 7, 7], restored.NamedRandomsBytes!);
        Assert.Null(restored.AppliedCallMarks);
    }

    private T RoundTrip<T>(string storage, T value) => Read<T>(storage, Write(storage, value));

    private byte[] Write<T>(string storage, T value) => storage switch
    {
        "memorypack" => MemoryPackSerializer.Serialize(value),
        "messagepack" => MessagePackSerializer.Serialize(value),
        "orleans" => _services.GetRequiredService<Serializer>().SerializeToArray(value),
        _ => Json.Serialize(value).ToArray(),
    };

    private T Read<T>(string storage, byte[] bytes) => storage switch
    {
        "memorypack" => MemoryPackSerializer.Deserialize<T>(bytes)!,
        "messagepack" => MessagePackSerializer.Deserialize<T>(bytes),
        "orleans" => _services.GetRequiredService<Serializer>().Deserialize<T>(bytes),
        _ => Json.Deserialize<T>(new BinaryData(bytes)),
    };

    private JsonGrainStorageSerializer Json => new(ActivatorUtilities.CreateInstance<OrleansJsonSerializer>(_services));
}

[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class EntityRecordWithPackedMarks
{
    [Id(0), Key(0), MemoryPackOrder(0)] public OutpostState UserState { get; set; } = new();
    [Id(1), Key(1), MemoryPackOrder(1)] public long EntitySequenceNumber { get; set; }
    [Id(3), Key(3), MemoryPackOrder(3)] public byte[]? ServerRandomBytes { get; set; }
    [Id(4), Key(4), MemoryPackOrder(4)] public byte[]? OptimisticRandomBytes { get; set; }
    [Id(5), Key(5), MemoryPackOrder(5)] public int Version { get; set; }
    [Id(7), Key(7), MemoryPackOrder(7)] public byte[]? NamedRandomsBytes { get; set; }
    [Id(8), Key(8), MemoryPackOrder(8)] public byte[]? AppliedCallMarksBytes { get; set; }
}
