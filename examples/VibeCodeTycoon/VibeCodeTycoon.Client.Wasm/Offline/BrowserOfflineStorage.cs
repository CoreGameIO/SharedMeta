using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;
using SharedMeta.Client;
using SharedMeta.Core.Logging;

namespace VibeCodeTycoon.Client.Offline;

/// <summary>
/// <see cref="IOfflineStorage"/> over the browser's <c>localStorage</c>, which is synchronous like the
/// interface and survives a tab crash without an explicit flush.
/// <para>
/// Each WAL entry, the header and each checkpoint has its own key. Setting a key is atomic, so there are
/// no torn frames to repair, and dropping confirmed calls never rewrites the ones still waiting.
/// </para>
/// <para>
/// Two tabs of one player must not share a <c>ClientInstanceId</c>. The storage is only available while
/// this tab holds a Web Lock named after the player; the browser releases it when the tab goes away,
/// also after a crash. Another tab gets <see cref="IsAvailable"/> = false and plays from memory.
/// </para>
/// </summary>
public sealed class BrowserOfflineStorage : IOfflineStorage
{
    private const string Root = "vct:offline:";
    private const string LastPlayerKey = Root + "last-player";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IJSInProcessRuntime _js;
    private readonly string _lockName;
    // Values the browser refused to store (quota). Reads see them, and every later write retries them.
    private readonly SortedDictionary<string, string> _unwritten = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool IsAvailable { get; private set; }

    /// <summary>True when some data is only in memory because the browser's storage is full.</summary>
    public bool HasUnwrittenData => _unwritten.Count > 0;

    private BrowserOfflineStorage(IJSInProcessRuntime js, string lockName, bool available)
    {
        _js = js;
        _lockName = lockName;
        IsAvailable = available;
    }

    /// <summary>Opens the storage of one player, taking the lock that keeps other tabs out.</summary>
    public static async Task<BrowserOfflineStorage> OpenAsync(IJSRuntime js, string playerId)
    {
        var lockName = Root + "lock:" + playerId;
        var acquired = await js.InvokeAsync<bool>("tycoon.acquireLock", lockName);
        return new BrowserOfflineStorage((IJSInProcessRuntime)js, lockName, acquired);
    }

    /// <summary>The number of calls in the journal, with those the server confirmed but not yet cleaned up.</summary>
    public int CountWalEntries(string playerId) => CanUse(playerId) ? Keys(WalPrefix(playerId)).Count : 0;

    /// <summary>Deletes everything stored for a player, whichever build wrote it.</summary>
    public void Wipe(string playerId)
    {
        if (!CanUse(playerId)) return;
        foreach (var key in Keys(PlayerPrefix(playerId))) Remove(key);
    }

    public string? TryGetLastPlayerId() => CanUse("-") ? Read(LastPlayerKey) : null;

    public OfflineWalHeader? LoadHeader(string playerId)
        => CanUse(playerId) ? ReadJson<OfflineWalHeader>(HeaderKey(playerId)) : null;

    public void SaveHeader(string playerId, OfflineWalHeader header)
    {
        if (!CanUse(playerId)) return;
        WriteJson(HeaderKey(playerId), header);
        RecordLastPlayer(playerId);
    }

    public void DeleteHeader(string playerId)
    {
        if (CanUse(playerId)) Remove(HeaderKey(playerId));
    }

    public List<OfflineWalEntry> LoadWalEntries(string playerId)
    {
        var entries = new List<OfflineWalEntry>();
        if (!CanUse(playerId)) return entries;
        foreach (var key in Keys(WalPrefix(playerId)))
        {
            // The calls after an unreadable one were made on top of it, so they cannot be replayed either.
            if (ReadJson<OfflineWalEntry>(key) is not { } entry) break;
            entries.Add(entry);
        }
        return entries;
    }

    public void AppendWalEntry(string playerId, OfflineWalEntry entry)
    {
        if (CanUse(playerId)) WriteJson(WalKey(playerId, entry.CallCounter), entry);
    }

    public void RewriteWalEntries(string playerId, IReadOnlyList<OfflineWalEntry> remainingEntries)
    {
        if (!CanUse(playerId)) return;
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in remainingEntries)
        {
            var key = WalKey(playerId, entry.CallCounter);
            keep.Add(key);
            WriteJson(key, entry);
        }
        foreach (var key in Keys(WalPrefix(playerId)))
            if (!keep.Contains(key)) Remove(key);
    }

    public void ClearWalAndHeader(string playerId)
    {
        if (!CanUse(playerId)) return;
        foreach (var key in Keys(WalPrefix(playerId))) Remove(key);
        Remove(HeaderKey(playerId));
    }

    public long GetWalByteLength(string playerId)
    {
        if (!CanUse(playerId)) return 0;
        long length = 0;
        foreach (var key in Keys(WalPrefix(playerId))) length += Read(key)?.Length ?? 0;
        return length;
    }

    public void Flush(bool flushToDisk)
    {
        if (CanUse("-")) RetryUnwritten();
    }

    public OfflineEntityCheckpoint? LoadCheckpoint(string playerId, string entityId, string stateTypeName)
        => CanUse(playerId) ? ReadJson<OfflineEntityCheckpoint>(CheckpointKey(playerId, entityId, stateTypeName)) : null;

    public List<OfflineEntityCheckpoint> LoadAllCheckpoints(string playerId)
    {
        var checkpoints = new List<OfflineEntityCheckpoint>();
        if (!CanUse(playerId)) return checkpoints;
        foreach (var key in Keys(CheckpointPrefix(playerId)))
            if (ReadJson<OfflineEntityCheckpoint>(key) is { } checkpoint) checkpoints.Add(checkpoint);
        return checkpoints;
    }

    public void SaveCheckpoint(string playerId, OfflineEntityCheckpoint checkpoint)
    {
        if (!CanUse(playerId)) return;
        WriteJson(CheckpointKey(playerId, checkpoint.EntityId, checkpoint.StateTypeName), checkpoint);
        RecordLastPlayer(playerId);
    }

    public void DeleteCheckpoint(string playerId, string entityId, string stateTypeName)
    {
        if (CanUse(playerId)) Remove(CheckpointKey(playerId, entityId, stateTypeName));
    }

    public void DeleteAllCheckpoints(string playerId)
    {
        if (!CanUse(playerId)) return;
        foreach (var key in Keys(CheckpointPrefix(playerId))) Remove(key);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (IsAvailable)
        {
            RetryUnwritten();
            _js.InvokeVoid("tycoon.releaseLock", _lockName);
        }
        _disposed = true;
        IsAvailable = false;
    }

    private bool CanUse(string playerId) => IsAvailable && !_disposed && !string.IsNullOrEmpty(playerId);

    // The player id is escaped so that one player's prefix can never be the beginning of another's.
    private static string PlayerPrefix(string playerId) => $"{Root}p:{Uri.EscapeDataString(playerId)}:";
    private static string HeaderKey(string playerId) => PlayerPrefix(playerId) + "header";
    private static string WalPrefix(string playerId) => PlayerPrefix(playerId) + "wal:";
    // Fixed width: ordinal key order is call order.
    private static string WalKey(string playerId, long counter)
        => WalPrefix(playerId) + counter.ToString("D19", CultureInfo.InvariantCulture);
    private static string CheckpointPrefix(string playerId) => PlayerPrefix(playerId) + "cp:";
    private static string CheckpointKey(string playerId, string entityId, string stateTypeName)
        => $"{CheckpointPrefix(playerId)}{Uri.EscapeDataString(entityId)}:{stateTypeName}";

    private void RecordLastPlayer(string playerId)
    {
        if (Read(LastPlayerKey) != playerId) Write(LastPlayerKey, playerId);
    }

    private SortedSet<string> Keys(string prefix)
    {
        var keys = new SortedSet<string>(_js.Invoke<string[]>("tycoon.keys", prefix), StringComparer.Ordinal);
        foreach (var key in _unwritten.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal)) keys.Add(key);
        return keys;
    }

    private T? ReadJson<T>(string key) where T : class
    {
        if (Read(key) is not { } text) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (JsonException ex)
        {
            MetaLog.Warning($"[BrowserOfflineStorage] Unreadable value under '{key}': {ex.Message}");
            return null;
        }
    }

    private void WriteJson<T>(string key, T value) => Write(key, JsonSerializer.Serialize(value, Json));

    private string? Read(string key)
        => _unwritten.TryGetValue(key, out var value) ? value : _js.Invoke<string?>("localStorage.getItem", key);

    private void Write(string key, string value)
    {
        _unwritten[key] = value;
        RetryUnwritten();
    }

    private void Remove(string key)
    {
        _unwritten.Remove(key);
        _js.InvokeVoid("localStorage.removeItem", key);
    }

    private void RetryUnwritten()
    {
        // A call must never be stored without the ones before it: after a crash it would be replayed on
        // a state it was not made on.
        var walBlocked = false;
        foreach (var (key, value) in _unwritten.ToArray())
        {
            var isWal = key.Contains(":wal:", StringComparison.Ordinal);
            if (isWal && walBlocked) continue;
            try
            {
                _js.InvokeVoid("localStorage.setItem", key, value);
                _unwritten.Remove(key);
            }
            catch (JSException ex)
            {
                walBlocked |= isWal;
                MetaLog.Warning($"[BrowserOfflineStorage] Could not store '{key}', kept in memory: {ex.Message}");
            }
        }
    }
}
