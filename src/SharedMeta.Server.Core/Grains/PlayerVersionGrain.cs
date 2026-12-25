using System.Threading.Tasks;
using MemoryPack;
using MessagePack;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Core;

namespace SharedMeta.Server.Core.Grains
{
    [MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
    public partial class PlayerVersionGrainState
    {
        /// <summary>Major component of the highest client version ever connected. -1 = no history.</summary>
        [Id(0), Key(0), MemoryPackOrder(0)] public int MaxMajor { get; set; } = -1;
        /// <summary>Minor component of the highest client version ever connected.</summary>
        [Id(1), Key(1), MemoryPackOrder(1)] public int MaxMinor { get; set; }
        /// <summary>Highest patch of that minor version. Null on records written before the patch was kept.</summary>
        [Id(2), Key(2), MemoryPackOrder(2)] public int? MaxPatch { get; set; }
    }

    /// <summary>
    /// Default implementation of the version-history gate consulted by
    /// <see cref="SharedMeta.Server.Core.Transport.MetaConnectionHandler"/> on connect.
    /// Lives next to its interface in Server.Core so every host that wires the connection
    /// handler picks it up automatically — no extra package reference required.
    /// </summary>
    public class PlayerVersionGrain : Grain, IPlayerVersionGrain
    {
        private readonly IPersistentState<PlayerVersionGrainState> _state;

        public PlayerVersionGrain(
            [PersistentState("playerVersion", "Default")] IPersistentState<PlayerVersionGrainState> state)
        {
            _state = state;
        }

        public Task<string?> GetMaxClientVersionAsync()
        {
            var s = _state.State;
            return Task.FromResult<string?>(s.MaxMajor < 0 ? null
                : s.MaxPatch is { } patch ? $"{s.MaxMajor}.{s.MaxMinor}.{patch}"
                : $"{s.MaxMajor}.{s.MaxMinor}");
        }

        public async Task<ClientVersionRecordResult> RecordClientVersionAsync(string clientVersion)
        {
            if (!MetaConfigVersion.TryParseLenient(clientVersion, out var client))
                return new ClientVersionRecordResult { Accepted = true };

            var s = _state.State;
            var byBranch = (client.Major, client.Minor).CompareTo((s.MaxMajor, s.MaxMinor));
            if (byBranch < 0)
                return new ClientVersionRecordResult { Accepted = false, MaxVersion = $"{s.MaxMajor}.{s.MaxMinor}" };

            if (byBranch > 0 || s.MaxPatch == null || client.Patch > s.MaxPatch)
            {
                var before = (s.MaxMajor, s.MaxMinor, s.MaxPatch);
                (s.MaxMajor, s.MaxMinor, s.MaxPatch) = (client.Major, client.Minor, client.Patch);
                await _state.WriteOrUndoAsync(this, () => (_state.State.MaxMajor, _state.State.MaxMinor, _state.State.MaxPatch) = before);
            }

            return new ClientVersionRecordResult { Accepted = true, MaxVersion = client.GetBranchKey() };
        }
    }
}
