using Microsoft.JSInterop;
using VibeCodeTycoon.Shared;
using VibeCodeTycoon.Shared.Client;

namespace VibeCodeTycoon.Client.Game;

/// <summary>
/// The room the player is in. <see cref="StudioState.RoomCode"/> says which one; the page follows it: opens the room,
/// closes it, opens it again after a lost connection.
/// </summary>
public sealed partial class GameSession
{
    private RoomServiceApiClient? _roomApi;
    private RoomState? _lastRoom;
    private string _roomCode = "";
    /// <summary>Of <see cref="_lastRoom"/>, also after the player has left it.</summary>
    private string _seenCode = "";
    private bool _roomBusy;
    private DateTime _nextRoomTry;
    private DateTime _nextHeartbeat;
    private DateTime _nextStart;

    // Asked every time: after a lost connection the client puts a new state in the place of the old one.
    private RoomState? SeenRoom => _roomApi != null ? _lastRoom = _roomApi.State : _lastRoom;
    /// <summary>As it was last seen, null while it is not known.</summary>
    public RoomState? Room => _roomCode == State.RoomCode || State.RoomCode == "" ? SeenRoom : null;
    public bool IsInRoom => State.RoomCode != "";
    public bool IsInRoomRace => State.Race is { IsRunning: true, IsInRoom: true };
    /// <summary>The room still has the player's race and not the next one.</summary>
    private bool IsRoomOfRace => SeenRoom is { } room && _seenCode == State.Race.RoomCode && room.RaceNumber == State.Race.RoomRace && room.Racer(PlayerId) != null;

    /// <summary>The countdown or pause that is on now.</summary>
    public Hold? Hold => State.Holds.Find(h => h.From <= ServerNow && ServerNow < h.To);

    /// <summary>The code in the address of the page: somebody sent a link.</summary>
    public string? InvitedTo
    {
        get
        {
            var code = new Uri(_navigation.Uri).Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("room="))?["room=".Length..].ToLowerInvariant();
            return RoomRules.IsValidCode(code) ? code : null;
        }
    }

    public string RoomLink => $"{_navigation.BaseUri}?room={State.RoomCode}";

    /// <summary>The link was used or refused: a reload must not ask again.</summary>
    public void ForgetLink()
    {
        if (InvitedTo != null) _navigation.NavigateTo($"{_navigation.BaseUri}?player={PlayerId}", forceLoad: false, replace: true);
    }

    private void KeepRoom(DateTime now)
    {
        if (!IsOnline || _roomBusy) return;
        if (_roomCode != State.RoomCode || (_roomApi == null && IsInRoom))
        {
            if (now >= _nextRoomTry) _ = FollowRoomAsync(State.RoomCode);
            return;
        }
        if (_roomApi == null) return;
        if (now >= _nextHeartbeat)
        {
            _nextHeartbeat = now.AddSeconds(RoomRules.HeartbeatSec);
            _ = QuietlyAsync(api => api.StayHereAsync());
        }
        if (_roomApi.State.StartsAt is var startsAt and > 0 && ServerNow >= startsAt && now >= _nextStart)
        {
            _nextStart = now.AddSeconds(2);
            _ = QuietlyAsync(api => api.StartIfDueAsync());
        }
    }

    private async Task FollowRoomAsync(string code)
    {
        _roomBusy = true;
        try
        {
            if (_roomApi != null && _roomCode != code)
            {
                _lastRoom = _roomApi.State;
                _roomApi = null;
                await _client.Resolver.DisconnectAsync<RoomState>(RoomRules.EntityId(_roomCode));
            }
            // Without a room the last one stays: the result of its race is shown from it.
            if (code != "")
            {
                var api = await _client.GetRoomServiceAsync(RoomRules.EntityId(code));
                api.OnStateMutated += () => Changed?.Invoke();
                (_roomApi, _seenCode) = (api, code);
                _nextHeartbeat = default;
            }
            _roomCode = code;
        }
        catch (Exception ex)
        {
            AddLog($"Room {code}: {ex.Message}");
            _nextRoomTry = DateTime.UtcNow.AddSeconds(2);
        }
        finally
        {
            _roomBusy = false;
            Changed?.Invoke();
        }
    }

    private async Task QuietlyAsync(Func<RoomServiceApiClient, Task> call)
    {
        try
        {
            await call(_roomApi!);
        }
        catch (Exception ex)
        {
            AddLog($"Room: {ex.Message}");
        }
    }

    /// <summary>Coming, going and inviting: the player's own studio does that.</summary>
    public async Task<bool> AskStudioAsync(Func<StudioServiceApiClient, Task<ActionResult>> call)
        => await AskServerAsync(async () => (object)await call(Api!)) is ActionResult result && await DoAsync(_ => Task.FromResult(result));

    public async Task<bool> AskRoomAsync(Func<RoomServiceApiClient, Task<ActionResult>> call)
    {
        if (_roomApi is not { } room) return false;
        return await AskServerAsync(async () => (object)await call(room)) is ActionResult result && await DoAsync(_ => Task.FromResult(result));
    }

    public async Task CopyRoomLinkAsync()
    {
        try
        {
            await _js.InvokeVoidAsync("navigator.clipboard.writeText", RoomLink);
            Say(_loc.Ui("roomCopied"));
        }
        catch (JSException)
        {
            Say(RoomLink); // browsers allow the clipboard on secure pages only
        }
    }
}
