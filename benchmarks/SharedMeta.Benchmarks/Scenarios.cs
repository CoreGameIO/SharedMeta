using SharedMeta.Core;

namespace SharedMeta.Benchmarks
{
    public enum ScenarioKind
    {
        /// <summary>One field of one player.</summary>
        Point,
        /// <summary>Xp, an inventory entry and Stats.Hp of 8 players.</summary>
        Several,
        /// <summary>Stats.Hp of every player.</summary>
        Sweep,
        /// <summary>An NPC and a loot drop added, the oldest of each removed.</summary>
        AddRemove,
    }

    /// <summary>
    /// The call of a scenario as it travels: arguments packed with the project's serializer (what an
    /// Optimistic call sends), unpacked and executed against the raw state or, under ServerPatch,
    /// against the patch wrapper.
    /// </summary>
    public sealed class Scenario
    {
        private readonly ScenarioKind _kind;
        private readonly string[] _several;

        public Scenario(ScenarioKind kind, BenchState state)
        {
            _kind = kind;
            var count = Math.Min(8, state.Players.Count);
            _several = Enumerable.Range(0, count).Select(i => StateFactory.PlayerId(i * Math.Max(1, state.Players.Count / count))).ToArray();
        }

        public byte[] PackArgs(IMetaSerializer serializer)
        {
            using var w = serializer.CreateWriter();
            switch (_kind)
            {
                case ScenarioKind.Point: w.Write(StateFactory.PlayerId(0)); w.Write(5L); break;
                case ScenarioKind.Several: w.Write(_several); w.Write(1007); break;
                case ScenarioKind.Sweep: w.Write(1); break;
                case ScenarioKind.AddRemove: w.Write(42); break;
            }
            return w.Complete().ToArray();
        }

        public void RunRaw(BenchState state, IPayloadReader args)
        {
            switch (_kind)
            {
                case ScenarioKind.Point: BenchLogic.Point(state, args.Read<string>(), args.Read<long>()); break;
                case ScenarioKind.Several: BenchLogic.Several(state, args.Read<string[]>(), args.Read<int>()); break;
                case ScenarioKind.Sweep: BenchLogic.Sweep(state, args.Read<int>()); break;
                case ScenarioKind.AddRemove: BenchLogic.AddRemove(state, args.Read<int>()); break;
            }
        }

        public void RunTracked(BenchStatePatchWrapper state, IPayloadReader args)
        {
            switch (_kind)
            {
                case ScenarioKind.Point: BenchLogic.Point(state, args.Read<string>(), args.Read<long>()); break;
                case ScenarioKind.Several: BenchLogic.Several(state, args.Read<string[]>(), args.Read<int>()); break;
                case ScenarioKind.Sweep: BenchLogic.Sweep(state, args.Read<int>()); break;
                case ScenarioKind.AddRemove: BenchLogic.AddRemove(state, args.Read<int>()); break;
            }
        }
    }
}
