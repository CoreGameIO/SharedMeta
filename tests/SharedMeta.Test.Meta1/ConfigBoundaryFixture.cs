using System.Threading.Tasks;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>
    /// A [ServiceConfig] with a structure boundary at 2.0: a client whose code predates it cannot
    /// run bodies against a 2.x config, so on an entity pinned at 2.x its calls are force-patched.
    /// <see cref="Step"/> echoes the config Major × 10, so a body run under the wrong config shows.
    /// </summary>
    [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
    [MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]
    [MetaConfigStructureBoundary("2.0", Reason = "test boundary")]
    public class BoundaryConfig
    {
        public int Step { get; set; }
    }

    [SharedState]
    [EntityScope(EntityScope.Shared)]
    [MemoryPackable]
    public partial class BoundaryState : ISharedState
    {
        [MemoryPackOrder(0)] public int Value { get; set; }
    }

    [MetaService(StateType = typeof(BoundaryState))]
    [ServiceConfig(typeof(BoundaryConfig), "Config")]
    public interface IBoundaryService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Optimistic)]
        void Bump();
    }

    [MetaServiceImpl(typeof(IBoundaryService), typeof(BoundaryState))]
    public partial class BoundaryService : IBoundaryService
    {
        public void Bump() => State.Value += Config.Step;
    }
}
