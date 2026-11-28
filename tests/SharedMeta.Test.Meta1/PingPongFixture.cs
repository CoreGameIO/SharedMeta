using System.Threading.Tasks;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>Two entities calling each other: cross-entity cycles and reads of a waiting caller.</summary>
    [MemoryPackable]
    public partial class PingPongState : ISharedState
    {
        [MemoryPackOrder(0)] public int Hits { get; set; }
    }

    [MetaService(StateType = typeof(PingPongState))]
    public interface IPingPongService : IMetaService
    {
        /// <summary>Calls <paramref name="other"/> back and forth <paramref name="depth"/> times.</summary>
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<int> Ping(string other, int depth);

        /// <summary>Asks <paramref name="other"/> to read this entity's state while this call waits.</summary>
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<int> AskToReadMe(string other);

        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<int> ReadHits(string entityId);
    }

    [MetaServiceImpl(typeof(IPingPongService), typeof(PingPongState), typeof(IPingPongService))]
    public partial class PingPongService : IPingPongService
    {
        public async Task<int> Ping(string other, int depth)
        {
            State.Hits++;
            if (depth <= 0) return State.Hits;
            return await GetIPingPongService(other).PingAsync(Context.EntityId!, depth - 1);
        }

        public async Task<int> AskToReadMe(string other)
        {
            State.Hits = 42;
            return await GetIPingPongService(other).ReadHitsAsync(Context.EntityId!);
        }

        public async Task<int> ReadHits(string entityId)
            => (await Context.GetState<PingPongState>(entityId))?.Hits ?? -1;
    }
}
