using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MemoryPack;
using MessagePack;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Server.Core.Grains;

namespace SharedMeta.Auth
{
    /// <summary>
    /// Persistent state for auth grain.
    /// Stores the mapping from auth key (grain key) to PlayerId.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class AuthGrainState
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public string? PlayerId { get; set; }
        [Id(1), Key(1), MemoryPackOrder(1)] public DateTime CreatedAt { get; set; }
    }

    /// <summary>
    /// Authentication grain. Grain key = auth key (device ID or "platform:platformUserId").
    /// On first login, generates a new PlayerId and persists it.
    /// On subsequent logins, returns the existing PlayerId.
    /// Link/Unlink allow associating multiple auth keys with one player.
    /// </summary>
    public class AuthGrain : Grain, IAuthGrain
    {
        private readonly IPersistentState<AuthGrainState> _state;
        private readonly IGrainFactory _grainFactory;

        public AuthGrain(
            [PersistentState("auth", "Default")] IPersistentState<AuthGrainState> state,
            IGrainFactory grainFactory)
        {
            _state = state;
            _grainFactory = grainFactory;
        }

        public async Task<AuthLoginResult> LoginAsync()
        {
            if (_state.State.PlayerId != null)
            {
                // The write of the index may have failed when the key was linked. A player without a
                // key in the index does not exist for the session check.
                await Index(_state.State.PlayerId).AddKeyAsync(this.GetPrimaryKeyString());
                return new AuthLoginResult
                {
                    PlayerId = _state.State.PlayerId,
                    IsNewPlayer = false
                };
            }

            var playerId = GeneratePlayerId();
            await StoreAsync(playerId, DateTime.UtcNow);
            await Index(playerId).AddKeyAsync(this.GetPrimaryKeyString());

            return new AuthLoginResult
            {
                PlayerId = playerId,
                IsNewPlayer = true
            };
        }

        public async Task<AuthLinkResult> LinkAsync(string playerId)
        {
            if (_state.State.PlayerId != null)
            {
                if (_state.State.PlayerId == playerId)
                {
                    await Index(playerId).AddKeyAsync(this.GetPrimaryKeyString());
                    return new AuthLinkResult { Success = true };
                }

                return new AuthLinkResult
                {
                    Success = false,
                    Error = "Already linked to a different player",
                    ExistingPlayerId = _state.State.PlayerId
                };
            }

            await StoreAsync(playerId, DateTime.UtcNow);
            await Index(playerId).AddKeyAsync(this.GetPrimaryKeyString());

            return new AuthLinkResult { Success = true };
        }

        public async Task<bool> UnlinkAsync(string playerId)
        {
            if (_state.State.PlayerId != playerId)
                return false;

            // The key itself goes last. Until then the call can be repeated, and a key listed in the
            // index always works, so a player is never left with only dead keys there.
            var authKey = this.GetPrimaryKeyString();
            await _grainFactory.GetGrain<IRefreshTokenGrain>(playerId).RevokeByAuthKeyAsync(authKey);
            await Index(playerId).RemoveKeyAsync(authKey);
            await StoreAsync(null, _state.State.CreatedAt);
            return true;
        }

        public Task<string?> GetPlayerIdAsync()
        {
            return Task.FromResult(_state.State.PlayerId);
        }

        public async Task<string?> ForceUnlinkAsync()
        {
            var playerId = _state.State.PlayerId;
            if (playerId == null)
                return null;

            await UnlinkAsync(playerId);
            return playerId;
        }

        private IAuthIndexGrain Index(string playerId) => _grainFactory.GetGrain<IAuthIndexGrain>(playerId);

        private Task StoreAsync(string? playerId, DateTime createdAt)
        {
            var (oldPlayerId, oldCreatedAt) = (_state.State.PlayerId, _state.State.CreatedAt);
            (_state.State.PlayerId, _state.State.CreatedAt) = (playerId, createdAt);
            return _state.WriteOrUndoAsync(this,
                () => (_state.State.PlayerId, _state.State.CreatedAt) = (oldPlayerId, oldCreatedAt));
        }

        /// <summary>
        /// Mint a PlayerId for a first-time login.
        /// </summary>
        /// <remarks>
        /// 128 bits, cryptographically sourced. A collision here is not a cosmetic id clash: the
        /// second login persists the same PlayerId, both devices resolve the same UserOwned
        /// entities and every downstream grain keyed by that id serves one merged account, with no
        /// error anywhere to notice it by.
        ///
        /// The previous form took 8 hex chars of a GUID and appended the date, which is 32 bits per
        /// calendar day — ~1% chance of a merge at 10K new players/day, ~25% at 50K. The date
        /// suffix narrowed the birthday window but bought no entropy.
        /// </remarks>
        private static string GeneratePlayerId()
        {
            Span<byte> bytes = stackalloc byte[16];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }

    /// <summary>
    /// Persistent state for auth index grain.
    /// </summary>
    [MemoryPackable, MessagePackObject, GenerateSerializer]
    public partial class AuthIndexGrainState
    {
        [Id(0), Key(0), MemoryPackOrder(0)] public List<string> AuthKeys { get; set; } = new();
    }

    /// <summary>
    /// Index grain: tracks all auth keys linked to a PlayerId.
    /// Grain key = PlayerId.
    /// </summary>
    public class AuthIndexGrain : Grain, IAuthIndexGrain
    {
        private readonly IPersistentState<AuthIndexGrainState> _state;

        public AuthIndexGrain(
            [PersistentState("authIndex", "Default")] IPersistentState<AuthIndexGrainState> state)
        {
            _state = state;
        }

        public async Task AddKeyAsync(string authKey)
        {
            var keys = _state.State.AuthKeys;
            if (keys.Contains(authKey)) return;
            keys.Add(authKey);
            await _state.WriteOrUndoAsync(this, () => keys.Remove(authKey));
        }

        public async Task RemoveKeyAsync(string authKey)
        {
            var keys = _state.State.AuthKeys;
            var at = keys.IndexOf(authKey);
            if (at < 0) return;
            keys.RemoveAt(at);
            await _state.WriteOrUndoAsync(this, () => keys.Insert(at, authKey));
        }

        public Task<List<string>> GetKeysAsync()
        {
            return Task.FromResult(new List<string>(_state.State.AuthKeys));
        }

        public Task<bool> HasKeysAsync()
        {
            return Task.FromResult(_state.State.AuthKeys.Count > 0);
        }
    }
}
