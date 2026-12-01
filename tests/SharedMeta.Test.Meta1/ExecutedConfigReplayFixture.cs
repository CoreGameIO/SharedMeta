using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>
    /// A Global entity whose config follows the server's current client version (1.0 → 1.1): after
    /// the server moves on, calls run under a config version the session never materialized.
    /// <see cref="Step"/> is (Minor + 1) × 10, so a replay under the session's config shows.
    /// </summary>
    [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
    public class ExecutedReplayConfig
    {
        public int Step { get; set; }
    }

    [SharedState]
    [EntityScope(EntityScope.Global)]
    [MemoryPackable]
    public partial class ExecutedReplayState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
    }

    [MetaService(StateType = typeof(ExecutedReplayState))]
    [ServiceConfig(typeof(ExecutedReplayConfig), "Config")]
    public interface IExecutedReplayService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Server)]
        void Add();
    }

    [MetaServiceImpl(typeof(IExecutedReplayService), typeof(ExecutedReplayState))]
    public partial class ExecutedReplayService : IExecutedReplayService
    {
        public void Add() => State.Value += Config.Step;
    }
}
