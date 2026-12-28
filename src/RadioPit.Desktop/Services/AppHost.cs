using RadioPit.Audio;
using RadioPit.Core;
using RadioPit.Core.Api;
using RadioPit.Core.Directory;
using RadioPit.Core.Library;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Core.Security;
using RadioPit.Core.Settings;
using RadioPit.Core.Sync;
using RadioPit.Platform.Windows;

namespace RadioPit.Desktop.Services;

/// <summary>Composition root + the glue between socket, library and player.</summary>
public sealed class AppHost : IAsyncDisposable
{
    public static string DataDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioPitDesktop");
    public static string CacheDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioPitDesktop");

    string? _key;
    readonly SettingsStore _settingsStore;
    DateTime _lastVolumeSent;
    CancellationTokenSource? _volumeDebounce;

    public AppSettings Settings { get; }
    public IKeyStore KeyStore { get; }
    public RadioPitApi Api { get; }
    public DirectoryClient Directory { get; }
    public AiSearchClient AiSearch { get; }
    public LibraryStore Library { get; }
    public RadioPitSocket Socket { get; }
    public IAudioSinkFactory Sinks { get; }
    public PlaybackController Player { get; }
    public CoverArtService CoverArt { get; }
    public HistoryWriter History { get; }
    public ImageCache Images { get; }
    public MediaControls? Media { get; }
    public string? UserId => Settings.UserId;
    public string? PlaylistToken { get; private set; }
    public bool SignedIn => _key is not null;
    public string? Key => _key;
    /// <summary>Session-only overrides from remote commands (docs ch. 4: don't persist them).</summary>
    public string? SessionOutputName { get; private set; }

    public event Action<string>? Toast;
    public event Action<string>? AccountThemeChanged;
    public CastService Cast { get; }
    public UpdateService Updates { get; } = new();

    public AppHost()
    {
        Log.Init(Path.Combine(CacheDir, "logs", "radiopit.log"));
        LegacyMigration.Run(DataDir, CacheDir, "key.bin"); // before anything reads settings or the key
        Log.Info($"{ClientInfo.UserAgent} starting, {AudioEngine.Version}");
        _settingsStore = new SettingsStore(Path.Combine(DataDir, "settings.json"));
        Settings = _settingsStore.Load();
        KeyStore = new DpapiKeyStore(Path.Combine(DataDir, "key.bin"));

        var apiHttp = Http.CreateApiClient(() => _key);
        var untrusted = Http.CreateUntrustedClient();
        Api = new RadioPitApi(apiHttp);
        Directory = new DirectoryClient(apiHttp);
        AiSearch = new AiSearchClient(apiHttp);
        Library = new LibraryStore(Api);
        CoverArt = new CoverArtService(untrusted);
        History = new HistoryWriter(Api, CoverArt) { CoverArtEnabled = Settings.CoverArt };
        Images = new ImageCache(untrusted, Path.Combine(CacheDir, "images"));
        Sinks = new WasapiSinkFactory();
        var resolver = new StreamResolver(Http.CreateUntrustedClient(TimeSpan.FromSeconds(15)));
        Player = new PlaybackController(new AudioEngine(), Sinks, resolver, Api, Settings, SaveSettings);
        Cast = new CastService(resolver, Api, untrusted, () => History.SaveHistory, () => Settings.ProxyStreams);
        try { Media = new MediaControls(); } catch (Exception e) { Log.Warn("SMTC unavailable: " + e.Message); }

        Socket = new RadioPitSocket(() => _key is not null && Settings.UserId is not null ? (_key, Settings.UserId) : null);
        Socket.LibraryChanged += (t, p) => Library.ApplyUpdate(t, p);
        Socket.Authenticated += _ => Library.ScheduleRefresh(); // re-fetch after every (re)connect (docs ch. 3)
        Socket.CommandReceived += cmd => _ = HandleCommandAsync(cmd);
        Socket.ServerError += code => { Log.Warn("socket error: " + code); if (code == "too_many_devices") Toast?.Invoke("Remote control: this account already has 10 devices online."); };
        Socket.Trace += (d, t) => { if (t is not ("PING" or "PONG")) Log.Info($"ws {d} {t}"); };
        Player.Changed += OnPlayerChanged;
        Player.TitleChanged += (st, title) => _ = OnTitleAsync(st, title);
    }

    public void SaveSettings() => _settingsStore.Save(Settings);

    // ---------------------------------------------------------- account

    /// <summary>Validate a key and sign in. Returns an error message or null.</summary>
    public async Task<string?> SignInAsync(string key, bool persist = true)
    {
        key = key.Trim();
        if (!Guid.TryParse(key, out _)) return "That doesn't look like a RadioPit key. It's a long code like 1b4e28ba-2fa1-11d2-883f-0016d3cca427.";
        var previous = _key;
        _key = key;
        try
        {
            var v = await Api.ValidateAsync();
            if (!v.Valid || v.UserId is null) { _key = previous; return "This key was not accepted. Check that you copied all of it."; }
            if (Settings.UserId != v.UserId) { Settings.UserId = v.UserId; Settings.ProxyStations.Clear(); Settings.RecentStations.Clear(); Settings.LastStationId = null; Settings.SelectedPlaylist = "*"; SaveSettings(); }
            PlaylistToken = v.PlaylistToken;
            if (persist) KeyStore.Save(key);
            await StartSessionAsync();
            return null;
        }
        catch (Exception e)
        {
            _key = previous;
            Log.Error("sign in", e);
            return "Couldn't reach RadioPit. Check your internet connection and try again.";
        }
    }

    /// <summary>Startup: use the stored key if it's still valid (docs ch. 1: validate again at start-up).</summary>
    public async Task<bool?> TryResumeAsync()
    {
        var stored = KeyStore.Load();
        if (stored is null) return false;
        _key = stored;
        try
        {
            var v = await Api.ValidateAsync();
            if (!v.Valid) { _key = null; return false; } // 401 → ask for a new key, don't retry
            Settings.UserId = v.UserId; PlaylistToken = v.PlaylistToken; SaveSettings();
        }
        catch (Exception e)
        {
            // Offline at start-up: keep the key, the socket will retry with backoff.
            Log.Warn("validate at startup failed: " + e.Message);
            if (Settings.UserId is null) { _key = null; return null; }
        }
        await StartSessionAsync();
        return true;
    }

    async Task StartSessionAsync()
    {
        await Socket.SetRegistrationAsync(Registration());
        Socket.Start();
        try { await Library.RefreshAsync(); } catch (Exception e) { Log.Warn("library: " + e.Message); }
        _ = RefreshServerSettingsAsync();
        var last = Library.Current.FindStation(Settings.LastStationId);
        if (last is not null)
        {
            Player.SelectStation(last);
            if (Settings.AutoPlayOnStart) _ = Player.PlayAsync(last);
        }
    }

    public async Task RefreshServerSettingsAsync()
    {
        try
        {
            var s = await Api.GetUserSettingsAsync();
            History.SaveHistory = s.SaveHistory ?? true;
            // The theme is account-wide, like on the web: follow it when another device changed it.
            if (s.Theme is "light" or "dark" or "system" && s.Theme != Settings.Theme)
            {
                Settings.Theme = s.Theme;
                SaveSettings();
                AccountThemeChanged?.Invoke(s.Theme);
            }
        }
        catch (Exception e) { Log.Warn("settings: " + e.Message); }
    }

    public async Task<GeneratedAccount> CreateAccountAsync()
    {
        var acc = await Api.GenerateAccountAsync();
        return acc;
    }

    public async Task SignOutAsync()
    {
        Player.Stop();
        await Socket.StopAsync();
        KeyStore.Delete();
        _key = null;
        PlaylistToken = null;
        Library.Clear();
        Settings.UserId = null; Settings.LastStationId = null; Settings.SelectedPlaylist = "*"; Settings.RecentStations.Clear(); Settings.ProxyStations.Clear();
        SaveSettings();
    }

    // ---------------------------------------------------------- remote control (docs ch. 4)

    public DeviceRegistration Registration() => new(
        Settings.DeviceId,
        RemoteValidation.DeviceName("RadioPit Desktop", Environment.MachineName),
        "headless", // docs: desktop players without a RadioPit UI of their own… we have one, but "web"/"android" would be wrong
        Settings.AllowRemoteControl);

    public Task UpdateRegistrationAsync() => Socket.SetRegistrationAsync(Registration());

    async Task HandleCommandAsync(RemoteCommand cmd)
    {
        Log.Info($"remote command {cmd.GetType().Name}");
        try
        {
            switch (cmd)
            {
                case RemoteCommand.Play:
                    var st = Player.Station ?? Library.Current.Groups().SelectMany(g => g.Stations).FirstOrDefault();
                    if (st is not null) await Player.PlayAsync(st);
                    break;
                case RemoteCommand.Pause:
                    Player.Stop();
                    break;
                case RemoteCommand.SetVolume v:
                    Player.SetVolume(v.Volume, persist: false);
                    break;
                case RemoteCommand.SetStation s:
                    var station = Library.Current.FindStation(s.StationId);
                    if (station is null) { await Socket.SendStateAsync(CurrentState() with { State = PlayerStates.Error }); break; }
                    await Player.PlayAsync(station);
                    break;
                case RemoteCommand.SetEq eq:
                    Player.SetEqualizer(eq.On, eq.Gains, persist: false);
                    break;
                case RemoteCommand.SetMode m:
                    await Player.SetBitPerfectAsync(m.BitPerfect, persist: false);
                    break;
                case RemoteCommand.SetOutput o:
                    var dev = Sinks.ListDevices().FirstOrDefault(d => d.Name.Equals(o.Output, StringComparison.OrdinalIgnoreCase));
                    if (dev is not null) { SessionOutputName = dev.Name; await Player.SetOutputDeviceAsync(dev.Id, persist: false); }
                    break;
            }
        }
        catch (Exception e) { Log.Error("remote command", e); }
        await Socket.SendStateAsync(CurrentState());
    }

    public DeviceState CurrentState()
    {
        var snap = Player.Snapshot();
        var exclusive = snap.Path?.Exclusive ?? (Player.BitPerfectActive);
        return new DeviceState
        {
            State = snap.State,
            StationId = snap.Station?.Id,
            Volume = exclusive ? 100 : Player.Volume,
            Output = Player.Engine.Sink?.DeviceName is { Length: > 0 } n ? n : Sinks.ListDevices().FirstOrDefault(d => d.Id == Settings.OutputDeviceId || (Settings.OutputDeviceId is null && d.IsDefault))?.Name,
            Mode = exclusive ? OutputModes.BitPerfect : OutputModes.Normal,
        };
    }

    string? _lastSentState;
    void OnPlayerChanged(PlaybackSnapshot s)
    {
        var state = CurrentState();
        var sig = $"{state.State}|{state.StationId}|{state.Output}|{state.Mode}";
        var volOnly = sig == _lastSentState;
        _lastSentState = sig;
        if (!volOnly) { _ = Socket.SendStateAsync(state); return; }
        // Volume drags: at most one update per 100 ms, trailing edge guaranteed.
        if (DateTime.UtcNow - _lastVolumeSent > TimeSpan.FromMilliseconds(100))
        {
            _lastVolumeSent = DateTime.UtcNow;
            _ = Socket.SendStateAsync(state);
        }
        _volumeDebounce?.Cancel();
        var cts = _volumeDebounce = new CancellationTokenSource();
        _ = Task.Delay(150, cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = Socket.SendStateAsync(CurrentState()); }, TaskScheduler.Default);
    }

    async Task OnTitleAsync(Station st, string title)
    {
        var art = await History.OnTitleAsync(RemoteValidation.IsObjectId(st.Id) ? st.Id : null, st.Name, st.Url, title);
        CurrentArtUrl = art;
        ArtChanged?.Invoke(art);
    }

    public string? CurrentArtUrl { get; private set; }
    public event Action<string?>? ArtChanged;

    public async ValueTask DisposeAsync()
    {
        await Cast.DisposeAsync();
        Player.Dispose();
        await Socket.DisposeAsync();
        Media?.Dispose();
    }
}
