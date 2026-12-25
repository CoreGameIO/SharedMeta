using System.Threading.Tasks;
using MemoryPack;
using MessagePack;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Server.Core.Grains
{
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
    public partial class VersionPolicyGrainState
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public string? MinClientVersion { get; set; }
        [Id(1), Key(1), MemoryPackOrder(1)] public string? MaxClientVersion { get; set; }
    }

    /// <summary>
    /// Implementation of <see cref="IVersionPolicyGrain"/>.
    /// One instance per cluster (key "global"). State persisted to the "Default" storage provider.
    /// </summary>
    public class VersionPolicyGrain : Grain, IVersionPolicyGrain
    {
        private readonly IPersistentState<VersionPolicyGrainState> _state;

        public VersionPolicyGrain(
            [PersistentState("versionPolicy", "Default")] IPersistentState<VersionPolicyGrainState> state)
        {
            _state = state;
        }

        public Task<string?> GetMinClientVersionAsync()
            => Task.FromResult(_state.State.MinClientVersion);

        public async Task SetMinClientVersionAsync(string? version)
        {
            var next = ClientVersionBound.RequireMin(version);
            var previous = _state.State.MinClientVersion;
            _state.State.MinClientVersion = next;
            await _state.WriteOrUndoAsync(this, () => _state.State.MinClientVersion = previous);
        }

        public Task<string?> GetMaxClientVersionAsync()
            => Task.FromResult(_state.State.MaxClientVersion);

        public async Task SetMaxClientVersionAsync(string? version)
        {
            var next = ClientVersionBound.RequireMax(version);
            var previous = _state.State.MaxClientVersion;
            _state.State.MaxClientVersion = next;
            await _state.WriteOrUndoAsync(this, () => _state.State.MaxClientVersion = previous);
        }
    }
}
