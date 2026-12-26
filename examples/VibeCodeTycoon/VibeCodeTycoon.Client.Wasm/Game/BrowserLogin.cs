using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.JSInterop;
using SharedMeta.Client;
using SharedMeta.Core.Auth;

namespace VibeCodeTycoon.Client.Game;

/// <summary>
/// Logs a player in with this browser's secret key. The key is made once and proves on every login that the
/// name belongs to this browser. It never leaves it except for the login itself.
/// </summary>
public static class BrowserLogin
{
    private const string KeyName = "vct:key";
    private const string OwnNames = "vct:names";

    /// <param name="onRefused">The name belongs to another browser.</param>
    public static MetaTokenManager For(IJSInProcessRuntime js, string baseUri, string playerId, Action onRefused)
        => new(new MetaAuthClient($"{baseUri}meta/auth/{playerId}"), new InMemoryTokens(), async (auth, cancellation) =>
        {
            try
            {
                return await auth.LoginAsync(Key(js), cancellation);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                onRefused();
                throw;
            }
        });

    /// <summary>The names this browser has played with.</summary>
    public static List<string> Names(IJSInProcessRuntime js)
        => js.Invoke<string?>("localStorage.getItem", OwnNames) is { Length: > 0 } json ? JsonSerializer.Deserialize<List<string>>(json)! : [];

    public static void Remember(IJSInProcessRuntime js, string playerId)
    {
        var names = Names(js);
        if (names.Contains(playerId)) return;
        js.InvokeVoid("localStorage.setItem", OwnNames, JsonSerializer.Serialize(names.Append(playerId)));
    }

    /// <summary>Names nobody has yet. Empty without the server: only it knows.</summary>
    public static async Task<List<string>> FreeNamesAsync(string baseUri)
    {
        try
        {
            using var http = new HttpClient();
            return await http.GetFromJsonAsync<List<string>>($"{baseUri}meta/auth/free-names") ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return [];
        }
    }

    private static string Key(IJSInProcessRuntime js)
    {
        if (js.Invoke<string?>("localStorage.getItem", KeyName) is { Length: > 0 } saved) return saved;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        js.InvokeVoid("localStorage.setItem", KeyName, key);
        return key;
    }

    /// <summary>A token lives as long as the page: with the key at hand there is nothing to gain from saving it.</summary>
    private sealed class InMemoryTokens : ITokenStorage
    {
        private CachedToken? _token;
        public CachedToken? Load() => _token;
        public void Save(CachedToken token) => _token = token;
        public void Clear() => _token = null;
    }
}
