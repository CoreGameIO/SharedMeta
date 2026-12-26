using System.Security.Cryptography;
using System.Text;
using MemoryPack;
using SharedMeta.Auth;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Server;

[MemoryPackable, GenerateSerializer]
public partial class PlayerKeyState
{
    [Id(0), MemoryPackOrder(0)] public byte[]? KeyHash { get; set; }
}

/// <summary>Who owns a player's name. The grain's key is the name.</summary>
public interface IPlayerKeyGrain : IGrainWithStringKey
{
    /// <summary>True for the owner of the name. A free name goes to the first who asks.</summary>
    Task<bool> ClaimAsync(byte[] keyHash);
    Task<bool> IsFreeAsync();
}

public sealed class PlayerKeyGrain([PersistentState("player-key", "Default")] IPersistentState<PlayerKeyState> state)
    : Grain, IPlayerKeyGrain
{
    public Task<bool> IsFreeAsync() => Task.FromResult(state.State.KeyHash == null);

    public async Task<bool> ClaimAsync(byte[] keyHash)
    {
        if (state.State.KeyHash is { } owner) return CryptographicOperations.FixedTimeEquals(owner, keyHash);
        state.State.KeyHash = keyHash;
        try
        {
            await state.WriteStateAsync();
        }
        catch
        {
            // The write may have happened all the same: the next activation reads what is stored.
            state.State.KeyHash = null;
            DeactivateOnIdle();
            throw;
        }
        return true;
    }
}

/// <summary>
/// Login without a password. Each browser makes itself a random key, and a name belongs to the key that came
/// with it first. SharedMeta's own device login gives every device a new random player id; here the id is the
/// name, because friends find each other by it.
/// </summary>
public static class PlayerKeys
{
    private const int MinKeyLength = 32, MaxKeyLength = 128;
    private const int Suggested = 3;
    private static readonly string[] Moods = ["turbo", "sleepy", "neon", "lucky", "cosmic", "async", "spicy", "zen", "retro", "mighty"];
    private static readonly string[] Heroes = ["duck", "panda", "prompt", "robot", "otter", "commit", "kernel", "raccoon", "token", "llama"];

    /// <summary>The address and the answer are those of a SharedMeta login, so its client can be used.</summary>
    public static void MapPlayerLogin(this IEndpointRouteBuilder app)
        => app.MapPost("/meta/auth/{player}/login", async (string player, LoginRequest request, IGrainFactory grains, JwtTokenService tokens) =>
        {
            if (!StudioRules.IsValidPlayerId(player) || request.DeviceId is not { Length: >= MinKeyLength and <= MaxKeyLength } key)
                return Results.BadRequest();
            // The key is long and random, so a plain hash is enough to keep it out of the stored data.
            if (!await grains.GetGrain<IPlayerKeyGrain>(player).ClaimAsync(SHA256.HashData(Encoding.UTF8.GetBytes(key))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            // No refresh token: the browser has its key, and logs in again when the token runs out.
            return Results.Ok(new LoginResponse
            {
                Token = tokens.GenerateToken(player),
                PlayerId = player,
                ExpiresAt = DateTime.UtcNow + tokens.Options.AccessTokenLifetime,
            });
        });

    /// <summary>Names nobody has yet, for the start page. They are not reserved.</summary>
    public static void MapFreeNames(this IEndpointRouteBuilder app)
        => app.MapGet("/meta/auth/free-names", async (IGrainFactory grains) =>
        {
            var free = new HashSet<string>();
            for (var tries = 0; tries < 10 * Suggested && free.Count < Suggested; tries++)
            {
                var name = $"{Random.Shared.GetItems(Moods, 1)[0]}-{Random.Shared.GetItems(Heroes, 1)[0]}-{Random.Shared.Next(10, 1000)}";
                if (await grains.GetGrain<IPlayerKeyGrain>(name).IsFreeAsync()) free.Add(name);
            }
            return free;
        });

    /// <summary>Signs the tokens. Kept with the studios: tokens given out before a restart stay valid.</summary>
    public static string SigningKey(string dataDirectory)
    {
        var file = Path.Combine(dataDirectory, "signing.key");
        if (File.Exists(file)) return File.ReadAllText(file);
        Directory.CreateDirectory(dataDirectory);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(file, key);
        return key;
    }
}
