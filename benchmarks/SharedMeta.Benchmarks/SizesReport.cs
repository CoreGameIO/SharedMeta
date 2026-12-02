using System.Text;
using SharedMeta.Core.Patch;

namespace SharedMeta.Benchmarks
{
    /// <summary>
    /// Packet bytes per call — arguments (Optimistic), patch (ServerPatch), whole state (FullState) —
    /// for every size, serializer and scenario. Also checks that each mode is right: the raw and the
    /// patch-tracked run give the same state, and a client applying the patch ends up equal to the
    /// server (canonical hash: content, not dictionary order).
    /// </summary>
    public static class SizesReport
    {
        private static readonly int[] Sizes = { 1_000, 10_000, 100_000, 1_000_000 };

        public static int Run()
        {
            var sb = new StringBuilder();
            sb.AppendLine("| State | Serializer | Scenario | Players | State bytes | Optimistic (args) | Patch | Patch / State |");
            sb.AppendLine("|---|---|---|---:|---:|---:|---:|---:|");
            var failures = 0;

            foreach (var size in Sizes)
            {
                var template = StateFactory.BuildForSize(size);
                foreach (var kind in new[] { SerializerKind.MemoryPack, SerializerKind.MessagePack })
                {
                    var serializer = StateFactory.Serializer(kind);
                    foreach (ScenarioKind scenarioKind in Enum.GetValues(typeof(ScenarioKind)))
                    {
                        var scenario = new Scenario(scenarioKind, template);
                        var args = scenario.PackArgs(serializer);

                        var raw = serializer.Unpack<BenchState>(serializer.Pack(template).ToArray());
                        using (var reader = serializer.CreateReader(args)) scenario.RunRaw(raw, reader);

                        var tracked = serializer.Unpack<BenchState>(serializer.Pack(template).ToArray());
                        var root = new PatchNode(-1);
                        using (var reader = serializer.CreateReader(args))
                            scenario.RunTracked(new BenchStatePatchWrapper(tracked, root, serializer), reader);
                        root.Prune();
                        var patch = PatchCodec.Encode(root);

                        var client = serializer.Unpack<BenchState>(serializer.Pack(template).ToArray());
                        BenchStatePatchApplier.Apply(client, PatchCodec.Decode(patch), serializer);

                        var stateBytes = serializer.Pack(raw).Length;
                        var hashRaw = BenchStateCanonicalHash.Compute(raw, serializer);
                        if (hashRaw != BenchStateCanonicalHash.Compute(tracked, serializer)
                            || hashRaw != BenchStateCanonicalHash.Compute(client, serializer))
                        {
                            failures++;
                            Console.Error.WriteLine($"MISMATCH: {size} {kind} {scenarioKind}");
                        }

                        sb.AppendLine($"| {Label(size)} | {kind} | {scenarioKind} | {template.Players.Count} | {stateBytes:N0} | {args.Length:N0} | {patch.Length:N0} | {100.0 * patch.Length / stateBytes:0.##}% |");
                    }
                }
            }

            Console.WriteLine(sb.ToString());
            Console.WriteLine(failures == 0
                ? "Check: every mode reaches the same state."
                : $"Check FAILED: {failures} mismatch(es).");
            return failures == 0 ? 0 : 1;
        }

        private static string Label(int bytes) => bytes switch
        {
            >= 1_000_000 => $"{bytes / 1_000_000} MB",
            >= 1_000 => $"{bytes / 1_000} KB",
            _ => $"{bytes} B",
        };
    }
}
