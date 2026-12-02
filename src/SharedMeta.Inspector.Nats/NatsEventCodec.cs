using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharedMeta.Inspector.Nats;

/// <summary>Events travel as the same camelCase JSON the tools return.</summary>
internal static class NatsEventCodec
{
    // A decoded JSON tree takes a few times its text.
    private const int TreeBytesPerJsonByte = 3;

    public static byte[] Encode(MetaInspectorEvent e) => JsonSerializer.SerializeToUtf8Bytes(e, InspectorService.EventJson);

    public static MetaInspectorEvent? Decode(ReadOnlySpan<byte> json)
    {
        var e = JsonSerializer.Deserialize<MetaInspectorEvent>(json, InspectorService.EventJson);
        if (e != null) e.ApproxBytes = 400 + json.Length * TreeBytesPerJsonByte;
        return e;
    }

    /// <summary>Same event with its payloads replaced by their size — for messages over the server's limit.</summary>
    public static MetaInspectorEvent WithoutPayloads(MetaInspectorEvent e)
    {
        var copy = e.Summary();
        // The exception text is what a failure record is for: kept, cut down only when it alone
        // could break the limit (an aggregate of many, a deep recursion).
        copy.Exception = Truncate(e.Exception, MaxExceptionChars);
        if (e.Args != null) copy.Args = Skipped(e.Args);
        if (e.ResultValue != null) copy.ResultValue = Skipped(e.ResultValue);
        if (e.State != null) copy.State = Skipped(e.State);
        return copy;
    }

    // Well under the 1 MB default max payload even as 3-byte UTF-8.
    internal const int MaxExceptionChars = 128 * 1024;

    /// <summary>Head and tail of a long text — the throw site and the outermost frames — with the cut marked.</summary>
    internal static string? Truncate(string? text, int maxChars)
    {
        if (text == null || text.Length <= maxChars) return text;
        int head = maxChars * 3 / 4, tail = maxChars - head;
        return text.Substring(0, head)
               + $"\n… [{text.Length - maxChars} characters cut to fit the broker's max message size] …\n"
               + text.Substring(text.Length - tail);
    }

    private static JsonNode Skipped(JsonNode node)
        => new JsonObject { ["_skipped_json_bytes"] = node.ToJsonString().Length, ["_reason"] = "over the broker's max message size" };
}
