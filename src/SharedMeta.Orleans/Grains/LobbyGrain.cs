using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using SharedMeta.Core.Framework;

namespace SharedMeta.Orleans.Grains
{
    /// <summary>
    /// Reference matchmaking lobby: one grain per game mode (grain key = game mode name).
    /// <list type="bullet">
    /// <item>Players wait in arrival order, grouped by the player count they asked for. A group
    /// that reaches its count forms a match; with skill ratings the oldest waiting player is matched
    /// with the closest-rated others.</item>
    /// <item><see cref="MatchRequest.MaxWaitSeconds"/> &gt; 0 drops a player after that long with
    /// <see cref="MatchCancelReason.Timeout"/>; <c>OnMatchmakingUpdate</c> tells the players still
    /// waiting in a group when it changes.</item>
    /// <item>The queue lives in memory. The grain stays active while anyone waits, so only a silo
    /// failure loses it — then players get no callback and the game re-requests. Persist the queue in
    /// your own lobby if that matters.</item>
    /// </list>
    /// Callbacks to players never run inside the request that caused them: the requesting entity is
    /// waiting on this grain, and a call back into it would wait for itself.
    /// </summary>
    public class LobbyGrain : Grain, ILobbyGrain
    {
        /// <summary>Largest match the reference lobby forms.</summary>
        public const int MaxPlayersPerMatch = 64;

        private static readonly TimeSpan TimeoutCheckInterval = TimeSpan.FromSeconds(1);

        private readonly List<LobbyWaitingPlayer> _waitingPlayers = new();
        private readonly ILobbyListenerServerApi? _players;
        private readonly ILogger<LobbyGrain> _logger;
        private IGrainTimer? _timeoutTimer;

        /// <param name="players">
        /// Null when no meta service inherits <c>ILobbyListener</c> — matches still form and are
        /// reported, but nothing is delivered. Failing activation instead would break hosts that
        /// register the lobby without using it.
        /// </param>
        public LobbyGrain(ILogger<LobbyGrain> logger, ILobbyListenerServerApi? players = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _players = players;
        }

        public override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _logger.LobbyActivated(this.GetPrimaryKeyString());
            return base.OnActivateAsync(cancellationToken);
        }

        public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            _timeoutTimer?.Dispose();
            return base.OnDeactivateAsync(reason, cancellationToken);
        }

        public Task<LobbyMatchRequestResult> RequestMatchAsync(string profileEntityId, string playerId, MatchRequest request)
        {
            var gameMode = this.GetPrimaryKeyString();

            if (request == null || request.PlayerCount < 2 || request.PlayerCount > MaxPlayersPerMatch)
                return Task.FromResult(Refused($"Player count must be between 2 and {MaxPlayersPerMatch}."));
            if (request.MaxWaitSeconds < 0)
                return Task.FromResult(Refused("MaxWaitSeconds must not be negative."));
            if (_waitingPlayers.Any(p => p.ProfileEntityId == profileEntityId))
                return Task.FromResult(Refused("Already in matchmaking queue"));

            var entry = new LobbyWaitingPlayer
            {
                ProfileEntityId = profileEntityId,
                PlayerId = playerId,
                PlayerCount = request.PlayerCount,
                GameMode = gameMode,
                SkillRating = request.SkillRating,
                MaxWaitSeconds = request.MaxWaitSeconds,
                EnqueuedAtUtcTicks = DateTime.UtcNow.Ticks,
            };
            _waitingPlayers.Add(entry);
            _logger.PlayerJoinedQueue(playerId, profileEntityId, gameMode, _waitingPlayers.Count, request.PlayerCount);

            var matches = FormMatches(request.PlayerCount);
            var stillWaiting = _waitingPlayers.Contains(entry);
            var result = new LobbyMatchRequestResult
            {
                Success = true,
                QueuePosition = stillWaiting ? PositionInGroup(entry) : 0,
                EstimatedWaitSeconds = stillWaiting ? EstimateWaitTime(request.PlayerCount) : 0,
            };

            UpdateTimer();
            // After the response: the requester is waiting on this grain right now.
            Enqueue(() => DeliverAsync(matches, updateGroup: request.PlayerCount));
            return Task.FromResult(result);
        }

        public Task<bool> CancelMatchAsync(string profileEntityId)
        {
            var player = _waitingPlayers.FirstOrDefault(p => p.ProfileEntityId == profileEntityId);
            if (player == null)
                return Task.FromResult(false);

            _waitingPlayers.Remove(player);
            _logger.PlayerLeftQueue(player.PlayerId, this.GetPrimaryKeyString());
            UpdateTimer();

            // The caller asked and gets the answer here; no OnMatchCancelled back into it — that
            // entity is waiting on this call. The rest of its group hears the queue changed.
            Enqueue(() => DeliverAsync(null, updateGroup: player.PlayerCount));
            return Task.FromResult(true);
        }

        public Task<int> GetQueueLengthAsync() => Task.FromResult(_waitingPlayers.Count);

        private static LobbyMatchRequestResult Refused(string error) => new() { Success = false, Error = error };

        /// <summary>Forms every complete match of one group; removes its players from the queue.</summary>
        private List<(string MatchId, List<LobbyWaitingPlayer> Players)> FormMatches(int playerCount)
        {
            var gameMode = this.GetPrimaryKeyString();
            var formed = new List<(string, List<LobbyWaitingPlayer>)>();
            _logger.TryFormMatch(_waitingPlayers.Count, gameMode);

            while (true)
            {
                var group = _waitingPlayers.Where(p => p.PlayerCount == playerCount).ToList();   // arrival order
                _logger.MatchGroup(playerCount, group.Count);
                if (group.Count < playerCount) break;

                // The oldest waiting player anchors the match; with ratings, the closest-rated
                // others join it, otherwise the next in arrival order.
                var anchor = group[0];
                var others = group.Skip(1);
                if (anchor.SkillRating.HasValue)
                    others = others.OrderBy(p => p.SkillRating.HasValue ? Math.Abs(p.SkillRating.Value - anchor.SkillRating.Value) : int.MaxValue);
                var matchPlayers = new List<LobbyWaitingPlayer> { anchor };
                matchPlayers.AddRange(others.Take(playerCount - 1));

                foreach (var p in matchPlayers) _waitingPlayers.Remove(p);
                var matchId = $"match-{Guid.NewGuid():N}";
                _logger.MatchFormed(matchId, matchPlayers.Count);
                formed.Add((matchId, matchPlayers));
            }
            return formed;
        }

        private async Task DeliverAsync(List<(string MatchId, List<LobbyWaitingPlayer> Players)>? matches, int updateGroup)
        {
            var gameMode = this.GetPrimaryKeyString();
            if (matches != null)
            {
                foreach (var (matchId, players) in matches)
                {
                    var playerIds = players.Select(p => p.PlayerId).ToList();
                    for (int i = 0; i < players.Count; i++)
                    {
                        var e = new MatchFoundEvent { MatchId = matchId, PlayerIds = playerIds, GameMode = gameMode, PlayerSlot = i };
                        await NotifyAsync(players[i].ProfileEntityId, nameof(MatchFoundEvent), p => p.OnMatchFoundAsync(players[i].ProfileEntityId, e));
                    }
                }
            }
            await NotifyGroupUpdateAsync(updateGroup);
        }

        private async Task NotifyGroupUpdateAsync(int playerCount)
        {
            var group = _waitingPlayers.Where(p => p.PlayerCount == playerCount).ToList();
            var update = new MatchmakingUpdateEvent
            {
                PlayersInQueue = group.Count,
                EstimatedWaitSeconds = EstimateWaitTime(playerCount),
                Status = MatchmakingStatus.Searching,
            };
            foreach (var p in group)
                await NotifyAsync(p.ProfileEntityId, nameof(MatchmakingUpdateEvent), l => l.OnMatchmakingUpdateAsync(p.ProfileEntityId, update));
        }

        private async Task NotifyAsync(string profileEntityId, string what, Func<ILobbyListenerServerApi, Task> call)
        {
            if (_players == null)
            {
                _logger.LobbyListenerMissing(profileEntityId, what);
                return;
            }
            try
            {
                await call(_players);
                _logger.PlayerNotified(profileEntityId, what);
            }
            catch (Exception ex)
            {
                // Contained on purpose: one player's entity rejecting the call must not abort the
                // notifications of the others.
                _logger.ErrorNotifyingPlayer(ex, profileEntityId, what);
            }
        }

        /// <summary>
        /// Runs while anyone waits, with a limit or without: it is also what keeps the grain, and the
        /// queue in its memory, from being collected as idle.
        /// </summary>
        private void UpdateTimer()
        {
            bool needed = _waitingPlayers.Count > 0;
            if (needed && _timeoutTimer == null)
            {
                _timeoutTimer = this.RegisterGrainTimer(ProcessTimeoutsAsync, new GrainTimerCreationOptions
                {
                    DueTime = TimeoutCheckInterval,
                    Period = TimeoutCheckInterval,
                    KeepAlive = true,
                });
            }
            else if (!needed && _timeoutTimer != null)
            {
                _timeoutTimer.Dispose();
                _timeoutTimer = null;
            }
        }

        private Task ProcessTimeoutsAsync(CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow.Ticks;
            var expired = _waitingPlayers
                .Where(p => p.MaxWaitSeconds > 0 && now - p.EnqueuedAtUtcTicks >= TimeSpan.FromSeconds(p.MaxWaitSeconds).Ticks)
                .ToList();
            if (expired.Count == 0) return Task.CompletedTask;

            foreach (var p in expired) _waitingPlayers.Remove(p);
            UpdateTimer();

            Enqueue(async () =>
            {
                var cancelled = new MatchCancelledEvent { Reason = MatchCancelReason.Timeout, Message = "No match within the wait limit." };
                foreach (var p in expired)
                    await NotifyAsync(p.ProfileEntityId, nameof(MatchCancelledEvent), l => l.OnMatchCancelledAsync(p.ProfileEntityId, cancelled));
                foreach (var group in expired.Select(p => p.PlayerCount).Distinct())
                    await NotifyGroupUpdateAsync(group);
            });
            return Task.CompletedTask;
        }

        // Deliveries run one after another in the order the queue changed: a fire-and-forget each
        // would let an older OnMatchmakingUpdate land after a newer OnMatchFound / cancel.
        private Task _deliveries = Task.CompletedTask;

        private void Enqueue(Func<Task> delivery) => _deliveries = RunAfterAsync(_deliveries, delivery);

        private static async Task RunAfterAsync(Task previous, Func<Task> delivery)
        {
            try { await previous; } catch { /* each delivery logs its own failures */ }
            await delivery();
        }

        private int PositionInGroup(LobbyWaitingPlayer entry)
            => _waitingPlayers.Where(p => p.PlayerCount == entry.PlayerCount).ToList().IndexOf(entry) + 1;

        private int EstimateWaitTime(int playerCount)
        {
            var needed = playerCount - _waitingPlayers.Count(p => p.PlayerCount == playerCount);
            return needed <= 0 ? 5 : needed * 15; // rough: 15 seconds per missing player
        }
    }
}
