using System;
using System.Collections.Generic;
using SharedMeta.Core.Patch;
using SharedMeta.Serialization.MessagePack;
using Xunit;
using static SharedMeta.PatchFuzzTests.PatchRoundtrip;

namespace SharedMeta.PatchFuzzTests;

/// <summary>
/// The patch wire format: every node part survives, later extensions are skipped by an older
/// reader, malformed input is refused, and the format does not depend on the project's serializer.
/// (Every fuzz test also goes through it: the roundtrip harness encodes and decodes each patch.)
/// </summary>
public class PatchCodecTests
{
    [Fact]
    public void EveryNodePart_Survives()
    {
        var root = new PatchNode(-1);
        root.GetOrCreateFieldChild(long.MaxValue).MarkTerminal(new byte[] { 1, 2, 3 });
        root.GetOrCreateFieldChild(2).MarkTerminal(Array.Empty<byte>());         // empty, not null
        var list = root.GetOrCreateFieldChild(3);
        list.AddStructuralOp(new PatchListOp { Kind = PatchListOpKind.FullReplace, ElementBytes = new byte[] { 9 } });
        list.AddStructuralOp(new PatchListOp { Kind = PatchListOpKind.Insert, Index = 300, ElementBytes = new byte[] { 7, 7 } });
        list.AddStructuralOp(new PatchListOp { Kind = PatchListOpKind.RemoveAt, Index = 0 });
        list.AddStructuralOp(new PatchListOp { Kind = PatchListOpKind.Set, Index = 1, ElementBytes = null });
        list.AddStructuralOp(new PatchListOp { Kind = PatchListOpKind.Clear });
        list.GetOrCreateElementChild(5).MarkChildTerminal(1, new byte[] { 4 });
        var dict = root.GetOrCreateFieldChild(4);
        dict.Children = new List<PatchNode>
        {
            new(PatchChildKind.EntryByKey, 0) { Key = new byte[] { 0xAA }, Value = new byte[] { 1 } },
            new(PatchChildKind.EntryRemoved, 0) { Key = new byte[] { 0xBB } },
            new((PatchChildKind)42, -7) { Value = new byte[] { 5 } },                  // a kind from a later format
        };

        var bytes = PatchCodec.Encode(root);
        var back = PatchCodec.Decode(bytes);

        Assert.Equal(bytes, PatchCodec.Encode(back));
        Assert.Equal(-1, back.FieldId);
        Assert.Equal(new byte[] { 1, 2, 3 }, back.Children![0].Value);
        Assert.Equal(long.MaxValue, back.Children[0].FieldId);
        Assert.NotNull(back.Children[1].Value);
        Assert.Empty(back.Children[1].Value!);
        var ops = back.Children[2].StructuralOps!;
        Assert.Equal(5, ops.Count);
        Assert.Equal(300, ops[1].Index);
        Assert.Null(ops[3].ElementBytes);
        Assert.Equal(PatchChildKind.ElementByIndex, back.Children[2].Children![0].Kind);
        var entries = back.Children[3].Children!;
        Assert.Equal(new byte[] { 0xBB }, entries[1].Key);
        Assert.Equal((PatchChildKind)42, entries[2].Kind);
        Assert.Equal(-7, entries[2].FieldId);
    }

    [Fact]
    public void UnknownExtras_AreSkipped()
    {
        // Root with a field child whose extras block carries a flag this reader does not know.
        var bytes = new byte[]
        {
            PatchCodec.FormatV1,
            0x08 | 0x40, 0x01,              // root: field id (zigzag -1 = 1), children
            0x01,                           // one child
            0x08 | 0x10 | 0x80, 0x06,       // field 3, value, extras
            0x01, 0x2A,                     // value [42]
            0x03, 0x02, 0xDE, 0xAD,         // extras: 3 bytes, unknown flag 0x02, payload
        };

        var root = PatchCodec.Decode(bytes);
        var child = Assert.Single(root.Children!);
        Assert.Equal(3, child.FieldId);
        Assert.Equal(new byte[] { 42 }, child.Value);
        Assert.Null(child.StructuralOps);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x00, 0x00 })]                     // not this format
    [InlineData(new byte[] { PatchCodec.FormatV1 })]             // no root
    [InlineData(new byte[] { PatchCodec.FormatV1, 0x10, 0x7F })] // value longer than the data
    [InlineData(new byte[] { PatchCodec.FormatV1, 0x00, 0x00 })] // trailing bytes
    [InlineData(new byte[] { PatchCodec.FormatV1, 0x80, 0x00, 0x00 })] // empty extras block: its flags byte is not its own
    [InlineData(new byte[] { PatchCodec.FormatV1, 0x80, 0x08, 0x01, 0x01, 0x01, 0x80, 0x80, 0x80, 0x80, 0x10 })] // op index 2^32
    [InlineData(new byte[] { PatchCodec.FormatV1, 0x80, 0x0D, 0x01, 0x01, 0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 })] // element length 2^64-1
    public void MalformedInput_IsRefused(byte[] bytes)
        => Assert.Throws<FormatException>(() => PatchCodec.Decode(bytes));

    [Fact]
    public void FieldChange_CostsAFewBytes()
    {
        var root = new PatchNode(-1);
        root.MarkChildTerminal(3, Serializer.Pack(1234));
        // format + root header + id + count + child header + id + value length + 4 value bytes
        Assert.True(PatchCodec.Encode(root).Length <= 12, $"{PatchCodec.Encode(root).Length} bytes");
    }

    /// <summary>
    /// The patch envelope used to go through the project's serializer, and MessagePack had no
    /// formatter for it: ServerPatch failed outright on MessagePack projects.
    /// </summary>
    [Fact]
    public void MessagePackProject_RoundTripsAPatch()
    {
        var messagePack = new MessagePackMetaSerializer();
        var original = SeedWithNumbers(1, 2, 3);
        var copy = DeepCopy(original);
        var root = new PatchNode(-1);
        var w = new FuzzStatePatchWrapper(original, root, messagePack);
        w.Counter = 77;
        w.Name = "mp";
        w.Numbers.Add(4);
        w.Numbers.RemoveAt(0);
        w.Counters["k"] = 5;
        root.Prune();

        FuzzStatePatchApplier.Apply(copy, PatchCodec.Decode(PatchCodec.Encode(root)), messagePack);

        AssertStatesEqual(original, copy);
    }
}
