using System.Threading.Tasks;
using MemoryPack;
using MessagePack;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Orleans.Config
{
    /// <summary>
    /// Persisted state for <see cref="ConfigStoreGrain"/>. One blob per (configType, version)
    /// grain. Null <see cref="Bytes"/> means the version was cleared (or never set).
    /// </summary>
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
    public partial class ConfigStoreGrainState
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public byte[]? Bytes { get; set; }
    }

    /// <summary>
    /// Grain implementation of <see cref="IConfigStoreGrain"/>. Backed by Orleans persistent
    /// state under the <c>"ConfigStore"</c> state name and <c>"Default"</c> storage provider —
    /// the host application configures which Orleans storage provider backs the
    /// <c>"Default"</c> name (in-memory for tests, Azure Tables / Redis / Postgres for
    /// production). Single-version-per-grain keeps the persistence write paths small and
    /// avoids contention when admin tools publish multiple versions concurrently.
    /// </summary>
    public class ConfigStoreGrain : Grain, IConfigStoreGrain
    {
        private readonly IPersistentState<ConfigStoreGrainState> _state;

        public ConfigStoreGrain(
            [PersistentState("ConfigStore", "Default")] IPersistentState<ConfigStoreGrainState> state)
        {
            _state = state;
        }

        public Task<byte[]?> GetAsync() => Task.FromResult(_state.State.Bytes);

        public Task SetAsync(byte[] bytes) => StoreAsync(bytes);

        public Task ClearAsync() => StoreAsync(null);

        private Task StoreAsync(byte[]? bytes)
        {
            var previous = _state.State.Bytes;
            _state.State.Bytes = bytes;
            return _state.WriteOrUndoAsync(this, () => _state.State.Bytes = previous);
        }
    }
}
