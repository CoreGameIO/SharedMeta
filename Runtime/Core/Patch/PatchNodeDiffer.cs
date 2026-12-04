using System;
using System.Collections.Generic;
using System.Linq;
using MemoryPack;
using MessagePack;
using Orleans;

namespace SharedMeta.Core.Patch
{
    public enum PatchDiffType
    {
        Modified,    // Both have the field but values differ
        OnlyServer,  // Server changed this field, client didn't
        OnlyClient   // Client changed this field, server didn't
    }

    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class PatchDiffEntry
    {
        /// <summary>Field path as dot-separated field IDs, e.g. "3.1.0".</summary>
        [Id(0), Key(0)] public string FieldPath { get; set; } = "";
        [Id(1), Key(1)] public byte[]? ServerValue { get; set; }
        [Id(2), Key(2)] public byte[]? ClientValue { get; set; }
        [Id(3), Key(3)] public PatchDiffType Type { get; set; }
    }

    /// <summary>
    /// Compares two PatchNode trees field-by-field and returns a list of differences.
    /// Used for deep desync reporting.
    /// </summary>
    public static class PatchNodeDiffer
    {
        public static List<PatchDiffEntry> Compare(PatchNode? server, PatchNode? client)
        {
            var results = new List<PatchDiffEntry>();
            CompareRecursive(server, client, "", results);
            return results;
        }

        private static void CompareRecursive(PatchNode? server, PatchNode? client, string path, List<PatchDiffEntry> results)
        {
            if (server == null && client == null) return;

            // One side has no node at all
            if (server == null)
            {
                CollectAll(client!, path, PatchDiffType.OnlyClient, results);
                return;
            }
            if (client == null)
            {
                CollectAll(server, path, PatchDiffType.OnlyServer, results);
                return;
            }

            // A list's Insert / RemoveAt / Set / Clear / FullReplace travel as the node's op stream,
            // not as Value or Children; the streams must match too.
            CompareOps(server, client, path, results);

            // A removed entry on one side and a changed one on the other: same slot, different outcome.
            if (server.Kind != client.Kind)
            {
                results.Add(new PatchDiffEntry
                {
                    FieldPath = path,
                    ServerValue = server.Value,
                    ClientValue = client.Value,
                    Type = PatchDiffType.Modified
                });
                return;
            }

            // The whole value (one side may have none: it changed fields instead), then the changes
            // layered on top of it — a node can carry both (`State.Sub = x; State.Sub.Hp = 10`), and
            // a divergence in either must be reported.
            var valuesEqual = server.Value == null
                ? client.Value == null
                : client.Value != null && server.Value.AsSpan().SequenceEqual(client.Value);
            if (!valuesEqual)
            {
                results.Add(new PatchDiffEntry
                {
                    FieldPath = path,
                    ServerValue = server.Value,
                    ClientValue = client.Value,
                    Type = PatchDiffType.Modified
                });
            }

            // Both have children — recurse by child label: field id, [index] or {key}. Field,
            // element and entry children of one collection node must not collide.
            var serverChildren = server.Children ?? new List<PatchNode>();
            var clientChildren = client.Children ?? new List<PatchNode>();

            var serverMap = serverChildren.ToDictionary(ChildLabel);
            var clientMap = clientChildren.ToDictionary(ChildLabel);

            var allKeys = new HashSet<string>(serverMap.Keys);
            allKeys.UnionWith(clientMap.Keys);

            foreach (var label in allKeys)
            {
                var childPath = string.IsNullOrEmpty(path) ? label : $"{path}.{label}";
                serverMap.TryGetValue(label, out var sChild);
                clientMap.TryGetValue(label, out var cChild);
                CompareRecursive(sChild, cChild, childPath, results);
            }
        }

        // An entry's label is its serialized key in hex: both sides pack keys with one serializer.
        private static string ChildLabel(PatchNode node) => node.Kind switch
        {
            PatchChildKind.ElementByIndex => "[" + node.FieldId + "]",
            PatchChildKind.EntryByKey => "{" + ToHex(node.Key) + "}",
            PatchChildKind.EntryRemoved => "{" + ToHex(node.Key) + "}",
            _ => node.FieldId.ToString(),
        };

        private static string ToHex(byte[]? bytes)
        {
            if (bytes == null) return "";
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private const string OpsSuffix = "#ops";

        private static void CompareOps(PatchNode server, PatchNode client, string path, List<PatchDiffEntry> results)
        {
            bool serverHas = server.StructuralOps is { Count: > 0 };
            bool clientHas = client.StructuralOps is { Count: > 0 };
            if (!serverHas && !clientHas) return;

            var serverOps = serverHas ? EncodeOps(server.StructuralOps!) : null;
            var clientOps = clientHas ? EncodeOps(client.StructuralOps!) : null;
            if (serverOps != null && clientOps != null && serverOps.AsSpan().SequenceEqual(clientOps)) return;

            results.Add(new PatchDiffEntry
            {
                FieldPath = path + OpsSuffix,
                ServerValue = serverOps,
                ClientValue = clientOps,
                Type = serverOps == null ? PatchDiffType.OnlyClient
                    : clientOps == null ? PatchDiffType.OnlyServer
                    : PatchDiffType.Modified,
            });
        }

        // Canonical bytes of an op stream — kind, index, element length, element — so two streams
        // compare by content without a serializer.
        private static byte[] EncodeOps(List<PatchListOp> ops)
        {
            int size = 0;
            foreach (var op in ops) size += 1 + 4 + 4 + (op.ElementBytes?.Length ?? 0);
            var bytes = new byte[size];
            int at = 0;
            foreach (var op in ops)
            {
                bytes[at++] = (byte)op.Kind;
                WriteInt(bytes, ref at, op.Index);
                var element = op.ElementBytes;
                WriteInt(bytes, ref at, element?.Length ?? -1);
                if (element == null) continue;
                Buffer.BlockCopy(element, 0, bytes, at, element.Length);
                at += element.Length;
            }
            return bytes;
        }

        private static void WriteInt(byte[] bytes, ref int at, int value)
        {
            bytes[at++] = (byte)value;
            bytes[at++] = (byte)(value >> 8);
            bytes[at++] = (byte)(value >> 16);
            bytes[at++] = (byte)(value >> 24);
        }

        private static void CollectAll(PatchNode node, string path, PatchDiffType type, List<PatchDiffEntry> results)
        {
            var nodePath = string.IsNullOrEmpty(path) ? ChildLabel(node) : path;

            if (node.StructuralOps is { Count: > 0 } ops)
            {
                var encoded = EncodeOps(ops);
                results.Add(new PatchDiffEntry
                {
                    FieldPath = nodePath + OpsSuffix,
                    ServerValue = type == PatchDiffType.OnlyServer ? encoded : null,
                    ClientValue = type == PatchDiffType.OnlyClient ? encoded : null,
                    Type = type
                });
            }

            if (node.Value != null)
            {
                results.Add(new PatchDiffEntry
                {
                    FieldPath = nodePath,
                    ServerValue = type == PatchDiffType.OnlyServer ? node.Value : null,
                    ClientValue = type == PatchDiffType.OnlyClient ? node.Value : null,
                    Type = type
                });
            }

            if (node.Children != null)
            {
                foreach (var child in node.Children)
                {
                    var childPath = $"{nodePath}.{ChildLabel(child)}";
                    CollectAll(child, childPath, type, results);
                }
            }
        }
    }
}
