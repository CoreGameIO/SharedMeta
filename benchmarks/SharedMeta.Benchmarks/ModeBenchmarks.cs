using BenchmarkDotNet.Attributes;
using SharedMeta.Core;
using SharedMeta.Core.Patch;

namespace SharedMeta.Benchmarks
{
    /// <summary>
    /// One call, per execution mode, split into the server's and a receiving client's work:
    /// <list type="table">
    ///   <item><term>Optimistic</term><description>server: unpack arguments, run. Client: the
    ///     same (the caller runs it locally, observers replay the arguments). Packet: the arguments.</description></item>
    ///   <item><term>Patch</term><description>server: unpack arguments, run patch-tracked, Prune,
    ///     encode. Client: decode, apply. Packet: the patch.</description></item>
    ///   <item><term>FullState</term><description>server: unpack arguments, run, serialize the state.
    ///     Client: deserialize it. Packet: the whole state.</description></item>
    /// </list>
    /// Server-side states live across iterations, as they do in a grain: every call changes them
    /// further. Client benchmarks receive a packet produced once in setup. Packet sizes: <c>--sizes</c>.
    /// </summary>
    [MemoryDiagnoser]
    public class ModeBenchmarks
    {
        [Params(1_000, 10_000, 100_000, 1_000_000)]
        public int StateBytes;

        [Params(SerializerKind.MemoryPack, SerializerKind.MessagePack)]
        public SerializerKind Serializer;

        [Params(ScenarioKind.Point, ScenarioKind.Several, ScenarioKind.Sweep, ScenarioKind.AddRemove)]
        public ScenarioKind Scenario;

        private IMetaSerializer _serializer = null!;
        private Scenario _scenario = null!;
        private BenchState _server = null!;
        private BenchState _client = null!;
        private byte[] _args = null!;
        private byte[] _patch = null!;
        private byte[] _state = null!;

        [GlobalSetup]
        public void Setup()
        {
            _serializer = StateFactory.Serializer(Serializer);
            var template = StateFactory.BuildForSize(StateBytes);
            _scenario = new Scenario(Scenario, template);
            _server = Clone(template);
            _client = Clone(template);
            _args = _scenario.PackArgs(_serializer);

            // The packets a client receives for one call.
            var scratch = Clone(template);
            var root = new PatchNode(-1);
            using (var args = _serializer.CreateReader(_args))
                _scenario.RunTracked(new BenchStatePatchWrapper(scratch, root, _serializer), args);
            root.Prune();
            _patch = PatchCodec.Encode(root);
            _state = _serializer.Pack(scratch).ToArray();
        }

        private BenchState Clone(BenchState state) => _serializer.Unpack<BenchState>(_serializer.Pack(state).ToArray());

        // ---- Optimistic ----

        [Benchmark]
        public void Optimistic_Server()
        {
            using var args = _serializer.CreateReader(_args);
            _scenario.RunRaw(_server, args);
        }

        [Benchmark]
        public void Optimistic_Client()
        {
            using var args = _serializer.CreateReader(_args);
            _scenario.RunRaw(_client, args);
        }

        // ---- ServerPatch ----

        [Benchmark]
        public int Patch_Server()
        {
            using var args = _serializer.CreateReader(_args);
            var root = new PatchNode(-1);
            _scenario.RunTracked(new BenchStatePatchWrapper(_server, root, _serializer), args);
            root.Prune();
            return PatchCodec.Encode(root).Length;
        }

        [Benchmark]
        public void Patch_Client()
        {
            BenchStatePatchApplier.Apply(_client, PatchCodec.Decode(_patch), _serializer);
        }

        // ---- Full state (ServerReplace) ----

        [Benchmark]
        public int FullState_Server()
        {
            using var args = _serializer.CreateReader(_args);
            _scenario.RunRaw(_server, args);
            return _serializer.Pack(_server).Length;
        }

        [Benchmark]
        public BenchState FullState_Client() => _serializer.Unpack<BenchState>(_state);
    }
}
