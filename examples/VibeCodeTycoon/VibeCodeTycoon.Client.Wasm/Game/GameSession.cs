using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Core.Transport;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Transport.SignalR;
using VibeCodeTycoon.Client.Offline;
using VibeCodeTycoon.Shared;
using VibeCodeTycoon.Shared.Client;

namespace VibeCodeTycoon.Client.Game;

public enum SessionPhase
{
    ChoosePlayer,
    Booting,
    /// <summary>Nothing to play from on this device, and the server cannot be reached.</summary>
    NeedsNetwork,
    /// <summary>Another tab holds this player's offline data.</summary>
    OtherTab,
    /// <summary>The name belongs to another browser.</summary>
    NameTaken,
    Playing,
    /// <summary>The player connected somewhere else.</summary>
    Superseded,
}

/// <summary>The keys are also those of <see cref="TycoonConfig.SyncPhrases"/>, in lower case.</summary>
public enum SyncLamp { Online, Offline, Reconnecting, Syncing, Synced, Barrier }

public sealed record Toast(long Id, string Text, bool IsProblem, DateTime Until);

/// <summary>
/// One player's connection to the game: boot from the saved data, airplane mode, saving, and what the
/// page shows about it. The game itself is <see cref="Api"/> and <see cref="State"/>.
/// </summary>
public sealed partial class GameSession : IOfflineSyncListener, IDesyncDiagnostics
{
    private const string AirplaneKey = "vct:airplane";
    private const int PumpMs = 100;
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SyncedShownFor = TimeSpan.FromSeconds(2.5);

    private readonly IJSInProcessRuntime _js;
    private readonly NavigationManager _navigation;
    private readonly Loc _loc;
    private readonly MemoryPackMetaSerializer _serializer = new();
    private readonly List<string> _log = new();
    private readonly List<Toast> _toasts = new();

    private SwitchableConnection _connection = null!;
    private MetaClient _client = null!;
    private StudioServiceQueryApi _queries = null!;
    private LeaderboardServiceQueryApi _leaderboard = null!;
    private BrowserOfflineStorage? _storage;
    private OfflineConnectResult _boot;
    private DateTime _bootedAt;
    private DateTime _nextCheckpoint;
    private DateTime _syncedUntil;
    private bool _restartCounted;
    private bool _catchingUp;
    private bool _connecting;
    private bool _studioClosed;
    private bool _mayOpenStudio;
    private bool _openingStudio;
    private int _savedMutation = -1;
    private long _nextToastId;

    public GameSession(IJSRuntime js, NavigationManager navigation, Loc loc)
    {
        _js = (IJSInProcessRuntime)js;
        _navigation = navigation;
        _loc = loc;
    }

    /// <summary>The page should be drawn again.</summary>
    public event Action? Changed;

    public string PlayerId { get; private set; } = "";
    public SessionPhase Phase { get; private set; } = SessionPhase.ChoosePlayer;
    public string? Problem { get; private set; }
    public StudioServiceApiClient? Api { get; private set; }
    public StudioState State => Api!.State;
    public TycoonConfig Config => TycoonConfig.Bundled;
    /// <summary>Server time, estimated while offline.</summary>
    public long ServerNow => _client.ServerTimeTicks / TimeSpan.TicksPerSecond;
    /// <summary>By the studio's clock, which stands still during a pause.</summary>
    public long Now => StudioRules.Clock(State, ServerNow);

    public SyncLamp Lamp { get; private set; } = SyncLamp.Offline;
    public int LampPhrase { get; private set; }
    public OfflineSyncState Sync { get; private set; }
    public bool IsAirplane => Phase != SessionPhase.ChoosePlayer && _connection is { IsOnline: false };
    /// <summary>What needs the server is available: friends, help, the benchmark.</summary>
    public bool IsOnline => _client is { IsSessionConnected: true } && _connection.IsConnected && !_catchingUp && !_studioClosed;
    public bool SavesOffline => _storage is { IsAvailable: true };
    public bool StorageFull => _storage is { HasUnwrittenData: true };
    public int SavedCalls => _storage?.CountWalEntries(PlayerId) ?? 0;
    public OfflineConnectResult Boot => _boot;
    public int OfflineRestarts { get; private set; }
    public int Desyncs { get; private set; }
    public int DroppedCalls { get; private set; }
    public IReadOnlyList<string> Log => _log;
    public IReadOnlyList<Toast> Toasts => _toasts;

    /// <summary>Helps received since the player last looked.</summary>
    public List<HelpReceived> NewHelps { get; private set; } = new();

    private RaceView? _race;
    private long _raceSeenAt = -1;
    private int _raceSeenNumber;

    /// <summary>The race as it is this second, null before the first one.</summary>
    public RaceView? Race
    {
        get
        {
            if (State.Race.Number == 0) return null;
            var at = State.Race.IsRunning ? Now : -State.Race.Number;
            if (State.Race.IsInRoom)
            {
                // The others race on after the player's release. Once the room has the next race, what was seen last stays.
                if (_race == null || _race.Teams[0].Studio != State || IsRoomOfRace || _raceSeenNumber != State.Race.Number)
                    _race = new RaceView(State, Config, Now, IsRoomOfRace ? Room : null, PlayerId);
                _raceSeenAt = long.MinValue;
                _raceSeenNumber = State.Race.Number;
                return _race;
            }
            if (_race == null || at != _raceSeenAt || _race.Teams[0].Studio != State) _race = new RaceView(State, Config, Now);
            _raceSeenAt = at;
            return _race;
        }
    }

    // ── Boot ────────────────────────────────────────────────────────

    public async Task OpenAsync(string playerId, bool withoutSaving = false)
    {
        PlayerId = playerId;
        Phase = SessionPhase.Booting;
        OfflineRestarts = ReadInt(RestartsKey);
        _storage ??= await BrowserOfflineStorage.OpenAsync(_js, playerId);
        if (!_storage.IsAvailable && !withoutSaving)
        {
            SetPhase(SessionPhase.OtherTab);
            return;
        }

        CreateClient();
        await StartAsync();
        _ = PumpAsync();
    }

    private void CreateClient()
    {
        var airplane = _js.Invoke<string?>("localStorage.getItem", AirplaneKey) == "1";
        var hub = new Uri(new Uri(_navigation.BaseUri), "meta").ToString();
        var login = BrowserLogin.For(_js, _navigation.BaseUri, PlayerId, OnNameTaken);
        _connection = new SwitchableConnection(new SignalRConnection(hub, login.GetTokenAsync), online: !airplane);
        _client = new MetaClient(_connection, _serializer, new MetaClientOptions
        {
            PlayerId = PlayerId,
            AccessTokenSource = login,
            ClientAppVersion = TycoonConfig.AppVersion,
            ClientSignature = GameServiceDiscoveryBase.ClientSignature,
            Diagnostics = this,
            Offline = new OfflineQueueOptions
            {
                Storage = _storage,
                SyncListener = this,
                NetworkWaitProbeIntervalMs = 5_000,
            },
        });
        _client.Resolver.RegisterConfigProvider<TycoonConfig>(new StaticConfigProvider<TycoonConfig>(TycoonConfig.Bundled));
        _client.Resolver.RegisterAllServices();
        _client.OnConnectionStatusChanged += OnConnectionStatus;
        _client.ConnectionInvalidated += (_, stateType) =>
        {
            // Comes for a room the player has left, too: the studio stays open then.
            if (stateType == typeof(RoomState)) _roomApi = null;
            if (stateType != typeof(StudioState)) return;
            _studioClosed = true;
            _mayOpenStudio = false;
        };
        _client.OnSessionSuperseded += _ => SetPhase(SessionPhase.Superseded);
        _queries = new StudioServiceQueryApi(_connection, _serializer);
        _leaderboard = new LeaderboardServiceQueryApi(_connection, _serializer);
    }

    // No more dialling: a page left open here would take the name as soon as it became free.
    private void OnNameTaken()
    {
        SetPhase(SessionPhase.NameTaken);
        _ = _connection.GoOfflineAsync();
    }

    /// <summary>
    /// Offline first: with saved data the studio opens at once and the network is looked for in the
    /// background. Without it the first state has to come from the server.
    /// </summary>
    private async Task StartAsync()
    {
        if (_connecting) return;
        _connecting = true;
        Problem = null;
        SetPhase(SessionPhase.Booting);
        try
        {
            _boot = await _client.StartOfflineFirstAsync();
            AddLog($"Boot: {_boot}");
            if (_boot != OfflineConnectResult.Offline)
                await _client.ConnectAsync();

            await OpenStudioAsync();
            _bootedAt = DateTime.UtcNow;
            BrowserLogin.Remember(_js, PlayerId);
            _catchingUp = !_client.IsSessionConnected;
            SetPhase(SessionPhase.Playing);
        }
        catch (Exception ex)
        {
            AddLog($"Could not start: {ex.Message}");
            if (Phase == SessionPhase.NameTaken) return;
            Problem = _boot == OfflineConnectResult.RequiresOnlineDrainForUpgrade
                ? _loc.Pick("Игра обновилась. Прогресс, сделанный офлайн, сохранён и отправится, как только появится сеть.",
                    "The game was updated. Your offline progress is safe and will be sent once there is a network.")
                : null;
            SetPhase(SessionPhase.NeedsNetwork);
        }
        finally
        {
            _connecting = false;
        }
    }

    private async Task OpenStudioAsync()
    {
        _studioClosed = false;
        var api = await _client.GetStudioServiceAsync();
        api.OnServiceError += (_, ex) => ReportError(ex);
        api.OnStateMutated += () => Changed?.Invoke();
        Api = api;
        _savedMutation = -1; // the count starts again with each client
        FindNewHelps();
    }

    private void OnConnectionStatus(ConnectionStatus status, string? detail)
    {
        AddLog($"{status} {detail}");
        if (status == ConnectionStatus.WaitingForNetwork || (status == ConnectionStatus.Connected && detail == "Session restarted"))
            _mayOpenStudio = true;
    }

    /// <summary>
    /// A server that was restarted does not know the session any more. The client then starts a new one
    /// with nothing open in it: the studio is opened again, from the server or, without a network, from
    /// the saved data. Until then the page shows the last state it had.
    /// </summary>
    private async Task ReopenStudioAsync()
    {
        _openingStudio = true;
        try
        {
            await OpenStudioAsync();
        }
        catch (Exception ex)
        {
            AddLog($"Could not open the studio again: {ex.Message}");
            _studioClosed = true;
            await Task.Delay(1_000);
        }
        finally
        {
            _openingStudio = false;
        }
    }

    // The client delivers server messages, health checks and listener calls from here.
    private async Task PumpAsync()
    {
        for (var tick = 0; Phase != SessionPhase.Superseded; tick++)
        {
            try
            {
                _client.Dispatcher.ProcessPendingBroadcasts();
                if (Phase == SessionPhase.Playing) Update();
                // Timers on the page move even when nothing happens.
                if (tick % 5 == 0) Changed?.Invoke();
            }
            catch (Exception ex)
            {
                ReportError(ex);
            }
            await Task.Delay(PumpMs);
        }
    }

    private void Update()
    {
        var now = DateTime.UtcNow;
        _toasts.RemoveAll(t => t.Until < now);
        if (_studioClosed && _mayOpenStudio && !_openingStudio) _ = ReopenStudioAsync();
        UpdateLamp(now);
        FindNewHelps();
        KeepRoom(now);

        if (!_restartCounted && _boot == OfflineConnectResult.Offline)
        {
            if (_client.IsSessionConnected) _restartCounted = true;
            else if (IsAirplane || now - _bootedAt > TimeSpan.FromSeconds(3))
            {
                _restartCounted = true;
                OfflineRestarts++;
                _js.InvokeVoid("localStorage.setItem", RestartsKey, OfflineRestarts.ToString());
            }
        }

        if (now >= _nextCheckpoint && Api!.MutationCount != _savedMutation) Save();
    }

    private void UpdateLamp(DateTime now)
    {
        SyncLamp lamp;
        if (!_client.IsSessionConnected || !_connection.IsConnected || _studioClosed || _openingStudio)
        {
            _catchingUp = true;
            lamp = Sync.HasBlockingBarrier ? SyncLamp.Barrier
                : IsAirplane || _client.IsWaitingForNetwork ? SyncLamp.Offline
                : SyncLamp.Reconnecting;
        }
        else if (_catchingUp && Sync.TotalPendingCount > 0)
        {
            lamp = SyncLamp.Syncing;
        }
        else
        {
            if (_catchingUp)
            {
                _catchingUp = false;
                _syncedUntil = now + SyncedShownFor;
                Save();
            }
            lamp = now < _syncedUntil ? SyncLamp.Synced : SyncLamp.Online;
        }

        if (lamp == Lamp) return;
        Lamp = lamp;
        LampPhrase++;
        Changed?.Invoke();
    }

    // ── Playing ─────────────────────────────────────────────────────

    /// <summary>
    /// Runs one action of the game loop. It is applied here at once, network or not; the call is
    /// saved and reaches the server when it can.
    /// </summary>
    public async Task<bool> DoAsync(Func<StudioServiceApiClient, Task<ActionResult>> action)
    {
        if (_studioClosed || _openingStudio)
        {
            Say(_loc.Pick("Секунду, возвращаемся на сервер", "One moment, getting back to the server"), isProblem: true);
            return false;
        }
        try
        {
            var result = await action(Api!);
            if (result != ActionResult.Ok) Say(_loc.Error(result), isProblem: true);
            return result == ActionResult.Ok;
        }
        catch (Exception ex)
        {
            ReportError(ex);
            return false;
        }
    }

    private int _errand;

    /// <summary>
    /// The hero of a solo studio runs to a computer. False when they cannot, or when another click sent
    /// them elsewhere before they were there. In other studios nobody has to run.
    /// </summary>
    public async Task<bool> RunToAsync(int desk)
    {
        var errand = ++_errand;
        while (errand == _errand)
        {
            if (StudioRules.IsAttended(State, Config, desk, Now)) return true;
            if (StudioRules.IsResting(State.Hero, Now))
            {
                Say(_loc.Ui(State.Hero.BurntOut ? "heroBurnout" : "heroResting"), isProblem: true);
                return false;
            }
            if (Now >= State.Hero.ArrivesAt && !await DoAsync(api => api.GoToAsync(desk))) return false;
            await Task.Delay(PumpMs);
        }
        return false;
    }

    /// <summary>One click for something done at a desk: in a solo studio the hero runs there first.</summary>
    public async Task<bool> DoAtDeskAsync(int desk, Func<StudioServiceApiClient, Task<ActionResult>> action)
        => await RunToAsync(desk) && await DoAsync(action);

    public async Task<TicketOutcome?> FinishTicketAsync(int desk, Func<StudioServiceApiClient, Task<TicketOutcome>> action)
    {
        TicketOutcome? outcome = null;
        await DoAtDeskAsync(desk, async api => (outcome = await action(api)).Result);
        if (outcome is not { Result: ActionResult.Ok }) return null;
        if (!outcome.Hallucinated)
            Say($"{(outcome.Cash < 0 ? "-" : "+")}${_loc.Num(Math.Abs(outcome.Cash))}  +{outcome.Features} {_loc.Ui("resFeatures")}");
        if (outcome.BurntOut) Say($"{_loc.Ui("stateBurnout")} {_loc.Phrase(Config.BurnoutPhrases, Now)}", isProblem: true);
        return outcome;
    }

    /// <summary>Runs something only the server can do. Null when it could not.</summary>
    public async Task<T?> AskServerAsync<T>(Func<Task<T>> call) where T : class
    {
        if (!IsOnline)
        {
            Say(_loc.Phrase(Config.SyncPhrases["barrier"], LampPhrase), isProblem: true);
            return null;
        }
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            ReportError(ex);
            return null;
        }
    }

    public Task<StudioView?> VisitAsync(string friendId) => AskServerAsync(() => _queries.EntityApi(friendId).GetViewAsync());

    /// <summary>Null when the server cannot be asked now. Silent: the page asks again by itself.</summary>
    /// <param name="league">0 = all leagues, with the rivals.</param>
    public async Task<LeaderboardView?> GetLeaderboardAsync(int league, LeaderboardOrder order, int approachId)
    {
        if (!IsOnline) return null;
        try
        {
            var board = _leaderboard.EntityApi(LeaderboardService.EntityId);
            return await (league == 0 ? board.GetTopAsync(order, approachId, PlayerId) : board.GetLeagueTopAsync(league, order, approachId, PlayerId));
        }
        catch (Exception ex)
        {
            AddLog($"Leaderboard: {ex.Message}");
            return null;
        }
    }

    public Task<BenchmarkOutcome?> RunBenchmarkAsync() => AskServerAsync(() => Api!.RunBenchmarkAsync());

    public async Task<bool> HelpAsync(string friendId, int helpId)
        => await AskServerAsync(async () => (object)await Api!.HelpFriendAsync(friendId, helpId)) is ActionResult result
            && await DoAsync(_ => Task.FromResult(result));

    // ── Network and saved data ──────────────────────────────────────

    public async Task SetAirplaneAsync(bool on)
    {
        _js.InvokeVoid("localStorage.setItem", AirplaneKey, on ? "1" : "0");
        AddLog(on ? "Airplane mode on" : "Airplane mode off");
        if (on)
        {
            await _connection.GoOfflineAsync();
            return;
        }
        _connection.GoOnline();
        await FindNetworkAsync();
    }

    public async Task FindNetworkAsync()
    {
        if (Phase == SessionPhase.NeedsNetwork) await StartAsync();
        else if (Phase == SessionPhase.Playing && !_client.IsSessionConnected) await _client.TryReconnectNowAsync();
    }

    /// <summary>Saves the state to start from next time. Synchronous, for the moment the page goes away.</summary>
    public void Save()
    {
        if (Api == null || Phase != SessionPhase.Playing || _studioClosed || _openingStudio) return;
        _nextCheckpoint = DateTime.UtcNow + CheckpointInterval;
        _savedMutation = Api.MutationCount;
        _ = _client.SaveOfflineCheckpointsAsync();
    }

    /// <summary>Forgets everything stored on this device, with the actions the server has not seen.</summary>
    public async Task ResetLocalDataAsync()
    {
        Phase = SessionPhase.Booting; // no more saving
        try
        {
            await _client.DiscardOfflineProgressAsync();
        }
        catch (Exception ex)
        {
            AddLog(ex.Message);
        }
        _storage?.Wipe(PlayerId);
        _js.InvokeVoid("localStorage.removeItem", RestartsKey);
        Reload();
    }

    public void Reload() => _navigation.NavigateTo(_navigation.Uri, forceLoad: true);

    public void SwitchPlayer(string? playerId)
    {
        Save();
        var room = InvitedTo is { } code ? "&room=" + code : "";
        _navigation.NavigateTo($"{_navigation.BaseUri}?{(playerId == null ? "choose" : "player=" + playerId)}{room}", forceLoad: true);
    }

    // ── Friends list and helps ──────────────────────────────────────

    public List<string> Friends()
        => _js.Invoke<string?>("localStorage.getItem", FriendsKey) is { } json && JsonSerializer.Deserialize<List<string>>(json) is { } saved
            ? saved
            : new[] { "alice", "bob", "carol" }.Where(id => id != PlayerId).ToList();

    public void SaveFriends(List<string> friends) => _js.InvokeVoid("localStorage.setItem", FriendsKey, JsonSerializer.Serialize(friends));

    private void FindNewHelps()
    {
        var unseen = Math.Min(State.HelpsReceived - ReadSeenHelps(), State.HelpLog.Count);
        if (unseen != NewHelps.Count) NewHelps = unseen > 0 ? State.HelpLog.TakeLast(unseen).ToList() : new();
    }

    public void MarkHelpsSeen()
    {
        _seenHelps = State.HelpsReceived;
        _js.InvokeVoid("localStorage.setItem", SeenHelpsKey, _seenHelps.ToString());
        NewHelps = new();
    }

    private int _seenHelps = -1;
    private int ReadSeenHelps() => _seenHelps >= 0 ? _seenHelps : _seenHelps = ReadInt(SeenHelpsKey);

    private string FriendsKey => "vct:friends:" + PlayerId;
    private string SeenHelpsKey => "vct:helps-seen:" + PlayerId;
    private string RestartsKey => "vct:offline-restarts:" + PlayerId;
    private int ReadInt(string key) => int.TryParse(_js.Invoke<string?>("localStorage.getItem", key), out var value) ? value : 0;

    // ── Messages ────────────────────────────────────────────────────

    public void Say(string text, bool isProblem = false)
    {
        _toasts.Add(new Toast(_nextToastId++, text, isProblem, DateTime.UtcNow.AddSeconds(isProblem ? 3.5 : 2.5)));
        if (_toasts.Count > 4) _toasts.RemoveAt(0);
        Changed?.Invoke();
    }

    private void ReportError(Exception ex)
    {
        AddLog($"{ex.GetType().Name}: {ex.Message}");
        Say(_loc.Pick("Что-то сломалось: ", "Something broke: ") + ex.Message, isProblem: true);
    }

    private void AddLog(string line)
    {
        _log.Add($"{DateTime.Now:HH:mm:ss} {line}");
        if (_log.Count > 60) _log.RemoveAt(0);
    }

    private void SetPhase(SessionPhase phase)
    {
        Phase = phase;
        Changed?.Invoke();
    }

    // ── SharedMeta listeners ────────────────────────────────────────

    void IOfflineSyncListener.OnOfflineSyncStateChanged(OfflineSyncState state) => Sync = state;

    void IOfflineSyncListener.OnWalEntryDropped(string entityId, ushort methodId, string reason)
    {
        DroppedCalls++;
        AddLog($"Saved call {methodId} dropped: {reason}");
    }

    void IOfflineSyncListener.OnWalDiscardedVersionMismatch(string reason, int discardedCount)
    {
        DroppedCalls += discardedCount;
        AddLog($"{discardedCount} saved calls of another version dropped: {reason}");
    }

    void IDesyncDiagnostics.OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult)
        => AddDesync($"{methodName}: result differs");

    void IDesyncDiagnostics.OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) { }

    Task<StateComparisonResult> IDesyncDiagnostics.CompareFullStateAsync(string entityId) => throw new NotSupportedException();

    void IDesyncDiagnostics.OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta)
        => AddDesync($"{methodName}: random draws differ, server {serverDelta}, here {localDelta}");

    private void AddDesync(string what)
    {
        Desyncs++;
        AddLog("DESYNC " + what);
    }
}
