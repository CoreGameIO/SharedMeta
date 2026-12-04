using MemoryPack;
using MessagePack;
using Orleans;

namespace SharedMeta.Core.Framework
{
    /// <summary>
    /// Request to join matchmaking.
    /// </summary>
    [MemoryPackable, MessagePackObject]
    [GenerateSerializer]
    public partial class MatchRequest
    {
        /// <summary>
        /// Desired number of players in the match.
        /// </summary>
        [Id(0), Key(0)] public int PlayerCount { get; set; } = 2;

        /// <summary>
        /// Game mode identifier (e.g., "bingo", "runner").
        /// </summary>
        [Id(1), Key(1)] public string GameMode { get; set; } = "default";

        /// <summary>
        /// Optional skill rating. The reference lobby matches the oldest waiting player with the
        /// closest-rated others; without ratings it matches in arrival order.
        /// </summary>
        [Id(2), Key(2)] public int? SkillRating { get; set; }

        /// <summary>
        /// Maximum wait time in seconds (0 = unlimited). Past it the player is dropped from the queue
        /// with <see cref="MatchCancelReason.Timeout"/>.
        /// </summary>
        [Id(3), Key(3)] public int MaxWaitSeconds { get; set; } = 60;
    }
}
