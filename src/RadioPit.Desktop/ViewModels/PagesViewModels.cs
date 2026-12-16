using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Audio;
using RadioPit.Core;
using RadioPit.Core.Api;
using RadioPit.Core.Directory;
using RadioPit.Core.Library;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Core.Sync;
using RadioPit.Platform.Windows;

namespace RadioPit.Desktop.ViewModels;

// ======================================================================= sign in

public sealed partial class SignInViewModel(MainViewModel main) : ViewModelBase
{
    [ObservableProperty] private string _key = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;

    [RelayCommand]
    async Task SignInAsync()
    {
        if (IsBusy) return;
        IsBusy = true; Error = null;
        try
        {
            var err = await main.Host.SignInAsync(Key);
            if (err is not null) { Error = err; return; }
            Key = "";
            await main.OnSignedInAsync();
        }
        finally { IsBusy = false; }
    }

    /// <summary>docs ch. 1: only on an explicit user action, and show the key.</summary>
    [RelayCommand]
    async Task CreateAccountAsync()
    {
        if (IsBusy) return;
        if (!await main.ConfirmAsync("Create a new RadioPit account?",
            "You'll get a new, empty library with a few starter stations. If you already use RadioPit on another device, paste that key instead — otherwise you'll have two separate libraries.",
            "Create account")) return;
        IsBusy = true; Error = null;
        try
        {
            var acc = await main.Host.CreateAccountAsync();
            await main.ShowKeyAsync(acc.ApiKey, "Your new RadioPit key",
                "This key IS your account. There is no password and no way to recover a lost key. Save it somewhere safe (a password manager is ideal) — you'll need it to use this library on other devices.");
            var err = await main.Host.SignInAsync(acc.ApiKey);
            if (err is not null) { Error = err; return; }
            await main.OnSignedInAsync();
        }
        catch (RadioPitApiException e) when (e.IsRateLimited) { Error = "Too many new accounts from your network right now. Try again in an hour."; }
        catch (Exception e) { Log.Error("generate", e); Error = "Couldn't create an account. Check your connection and try again."; }
        finally { IsBusy = false; }
    }

    [RelayCommand] Task OpenWebAsync() => main.OpenLinkAsync("https://radiopit.fm");
}

// ======================================================================= discover

public sealed partial class DirectoryItemViewModel(DiscoverViewModel owner, DirectoryStation s) : ViewModelBase
{
    public DirectoryStation Station { get; } = s;
    public string Name => Station.Name.Trim();
    public string? Favicon => Station.Favicon;
    public string Detail => string.Join(" · ", new[] { Station.Country, Ui.Quality(Station.Codec, Station.Bitrate > 0 ? Station.Bitrate : null, null) }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string Tags => string.Join(", ", (Station.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(4));
    public string Votes => Station.Votes > 0 ? $"♥ {Station.Votes:N0}" : "";
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    [ObservableProperty] private bool _isAdded;

    [RelayCommand] Task Add() => owner.AddAsync(this);
    [RelayCommand] Task Preview() => owner.PreviewAsync(this);
}

public sealed partial class DiscoverViewModel(MainViewModel main) : ViewModelBase
{
    const int PageSize = 50;
    CancellationTokenSource? _debounce;
    bool _loaded;
    public ObservableCollection<DirectoryItemViewModel> Results { get; } = [];
    public ObservableCollection<DirectoryFacet> Tags { get; } = [];
    public ObservableCollection<DirectoryFacet> Countries { get; } = [];
    public ObservableCollection<PlaylistChoice> Targets { get; } = [];
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private DirectoryFacet? _tag;
    [ObservableProperty] private DirectoryFacet? _country;
    [ObservableProperty] private bool _losslessOnly;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _resultTitle = "Popular stations";
    [ObservableProperty] private PlaylistChoice? _target;
    [ObservableProperty] private string? _error;

    public async Task EnsureLoadedAsync()
    {
        RefreshTargets();
        if (_loaded) return;
        _loaded = true;
        _ = SearchAsync();
        try
        {
            var tags = await main.Host.Directory.FacetAsync("tags", 120);
            var countries = await main.Host.Directory.FacetAsync("countries", 200);
            Ui.Post(() =>
            {
                foreach (var t in tags.Where(t => t.Stationcount >= 50)) Tags.Add(t);
                foreach (var c in countries.OrderBy(c => c.Name)) Countries.Add(c);
            });
        }
        catch (Exception e) { Log.Warn("facets: " + e.Message); }
    }

    void RefreshTargets()
    {
        var keep = Target?.Id;
        Targets.Clear();
        Targets.Add(new PlaylistChoice(null, PlaylistGroup.UncategorizedName));
        foreach (var p in main.Host.Library.Current.Playlists.OrderBy(p => p.Order)) Targets.Add(new PlaylistChoice(p.Id, p.Name));
        var selected = main.SelectedPlaylistKey is "*" or "-" ? keep : main.SelectedPlaylistKey;
        Target = Targets.FirstOrDefault(t => t.Id == selected) ?? Targets[0];
    }

    // docs ch. 7: search on submit or debounce typing by ~300 ms
    partial void OnQueryChanged(string value) => Debounced();
    partial void OnTagChanged(DirectoryFacet? value) => _ = SearchAsync();
    partial void OnCountryChanged(DirectoryFacet? value) => _ = SearchAsync();
    partial void OnLosslessOnlyChanged(bool value) => _ = SearchAsync();

    void Debounced()
    {
        _debounce?.Cancel();
        var cts = _debounce = new CancellationTokenSource();
        _ = Task.Delay(350, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => _ = SearchAsync()); }, TaskScheduler.Default);
    }

    DirectoryClient.Query CurrentQuery(int offset) => new(
        Name: string.IsNullOrWhiteSpace(Query) ? null : Query.Trim(),
        Tag: LosslessOnly ? "lossless" : Tag?.Name,
        CountryCode: CountryCode(Country),
        Limit: PageSize, Offset: offset);

    static string? CountryCode(DirectoryFacet? c) => c is null ? null : c.Iso3166_1 ?? null;

    [RelayCommand]
    public async Task SearchAsync()
    {
        _debounce?.Cancel();
        IsBusy = true; Error = null;
        try
        {
            var q = CurrentQuery(0);
            List<DirectoryStation> res;
            if (q.Name is null && q.Tag is null && q.CountryCode is null)
            {
                res = await main.Host.Directory.TopVoteAsync(PageSize);
                ResultTitle = "Popular stations";
            }
            else
            {
                res = await main.Host.Directory.SearchAsync(q);
                ResultTitle = res.Count == 0 ? "No stations found" : "Results";
            }
            Results.Clear();
            Add(res);
            HasMore = res.Count == PageSize && !(q.Name is null && q.Tag is null && q.CountryCode is null);
        }
        catch (Exception e) { Log.Warn("search: " + e.Message); Error = "The station directory isn't reachable right now."; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    async Task LoadMoreAsync()
    {
        if (IsBusy || !HasMore) return;
        IsBusy = true;
        try
        {
            var res = await main.Host.Directory.SearchAsync(CurrentQuery(Results.Count));
            Add(res);
            HasMore = res.Count == PageSize;
        }
        catch (Exception e) { Log.Warn("more: " + e.Message); }
        finally { IsBusy = false; }
    }

    void Add(IEnumerable<DirectoryStation> items)
    {
        var have = main.Host.Library.Current.Stations.Select(s => s.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in items)
            Results.Add(new DirectoryItemViewModel(this, s) { IsAdded = have.Contains(s.PlayUrl) || have.Contains(s.Url) });
    }

    public async Task AddAsync(DirectoryItemViewModel item)
    {
        if (item.IsAdded) return;
        await main.TryAsync(async () =>
        {
            var st = await main.Host.Api.AddStationAsync(DirectoryClient.ToNewStation(item.Station, Target?.Id));
            main.Host.Library.Set(main.Host.Library.Current with { Stations = [.. main.Host.Library.Current.Stations.Where(x => x.Id != st.Id), st] });
            item.IsAdded = true;
            main.ShowToast($"Added {st.Name} to {Target?.Name ?? PlaylistGroup.UncategorizedName}");
        }, "add the station");
    }

    /// <summary>Listen before adding: a temporary station that is not in the library.</summary>
    public Task PreviewAsync(DirectoryItemViewModel item) =>
        main.Host.Player.PlayAsync(new Station
        {
            Id = "preview-" + item.Station.Stationuuid, Name = item.Name, Url = item.Station.PlayUrl, IconUrl = item.Station.Favicon,
            Codec = item.Station.Codec, Bitrate = item.Station.Bitrate > 0 ? item.Station.Bitrate : null,
        });
}

// ======================================================================= history

public sealed partial class HistoryItemViewModel(MainViewModel main, HistoryEntry e) : ViewModelBase
{
    public HistoryEntry Entry { get; } = e;
    public string Song => PlaylistParsers.SplitTitle(Entry.Title).Song;
    public string? Artist => PlaylistParsers.SplitTitle(Entry.Title).Artist;
    public string Station => Entry.StationName;
    public string When => Ui.Ago(Entry.PlayedAt);
    public string? ArtUrl => Entry.ArtworkUrl;
    public bool CanPlay => main.Host.Library.Current.FindStation(Entry.StationId) is not null;
    [RelayCommand] Task Play() => main.Host.Library.Current.FindStation(Entry.StationId) is { } s ? main.PlayStationAsync(s) : Task.CompletedTask;
    [RelayCommand] Task Copy() => main.CopyAsync(Entry.Title, "Song title copied");
}

public sealed partial class HistoryViewModel(MainViewModel main) : ViewModelBase
{
    public ObservableCollection<HistoryItemViewModel> Items { get; } = [];
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _saveHistory = true;
    bool _loadingSetting;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            var s = await main.Host.Api.GetUserSettingsAsync();
            _loadingSetting = true; SaveHistory = s.SaveHistory ?? true; _loadingSetting = false;
            main.Host.History.SaveHistory = SaveHistory;
            var list = await main.Host.Api.GetHistoryAsync();
            Items.Clear();
            foreach (var e in list) Items.Add(new HistoryItemViewModel(main, e));
            IsEmpty = Items.Count == 0;
        }
        catch (Exception e) { Log.Warn("history: " + e.Message); main.ShowToast("Couldn't load your history."); }
        finally { IsBusy = false; _loadingSetting = false; }
    }

    partial void OnSaveHistoryChanged(bool value)
    {
        if (_loadingSetting) return;
        main.Host.History.SaveHistory = value;
        _ = main.TryAsync(() => main.Host.Api.UpdateUserSettingsAsync(new UserSettings { SaveHistory = value }), "change the history setting");
    }

    [RelayCommand]
    async Task ClearAsync()
    {
        if (!await main.ConfirmAsync("Clear listening history?", "This deletes your “recently heard” list on all your devices.", "Clear history", danger: true)) return;
        if (await main.TryAsync(() => main.Host.Api.ClearHistoryAsync(), "clear history")) { Items.Clear(); IsEmpty = true; }
    }
}

// ======================================================================= devices

public sealed partial class RemoteDeviceViewModel(DevicesViewModel owner, DeviceInfo d) : ViewModelBase
{
    [ObservableProperty] private DeviceInfo _device = d;
    [ObservableProperty] private bool _isTarget;
    public string Name => Device.Name;
    public string KindGlyph => Device.Kind switch { "android" => "📱", "web" => "🌐", _ => "🖥" };
    public bool CanPlay => Device.CanPlay;
    public string StateText => Device.State?.State switch
    {
        PlayerStates.Playing => "Playing",
        PlayerStates.Connecting => "Connecting…",
        PlayerStates.Error => "Error",
        PlayerStates.Paused or PlayerStates.Stopped => "Stopped",
        _ => Device.CanPlay ? "Idle" : "Remote only",
    };
    public bool IsPlaying => Device.State?.State == PlayerStates.Playing;
    public string Subtitle => StationName is { Length: > 0 } n ? $"{StateText} · {n}" : StateText;
    public string? StationName => owner.StationName(Device.State?.StationId);
    public string? Output => Device.State?.Output;
    public bool IsBitPerfect => Device.State?.Mode == OutputModes.BitPerfect;
    public int Volume => Device.State?.Volume ?? 0;

    partial void OnDeviceChanged(DeviceInfo value)
    {
        foreach (var p in new[] { nameof(Name), nameof(KindGlyph), nameof(CanPlay), nameof(StateText), nameof(Subtitle), nameof(IsPlaying), nameof(StationName), nameof(Output), nameof(IsBitPerfect), nameof(Volume) })
            OnPropertyChanged(p);
    }

    [RelayCommand]
    Task PlayPause()
    {
        if (IsPlaying) return owner.Send(this, Actions.Pause, null);
        // A device with nothing loaded: hand it the station this PC played last, rather than
        // leaving the choice to it (PLAY would start its first library station — docs ch. 4).
        if (Device.State?.StationId is null && owner.LocalStationId is { } sid)
            return owner.Send(this, Actions.SetStation, new { stationId = sid });
        return owner.Send(this, Actions.Play, null);
    }
    [RelayCommand] void Control() => owner.Control(this);
}

public sealed partial class CastDeviceViewModel(DevicesViewModel owner, Services.CastDevice device) : ViewModelBase
{
    public Services.CastDevice Device { get; } = device;
    public string Name => Device.Name;
    public string Subtitle => Device.Model is { Length: > 0 } m ? $"Chromecast · {m}" : "Chromecast";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;
    [RelayCommand] Task CastAsync() => owner.CastTo(this);
}

public sealed partial class DevicesViewModel : ViewModelBase
{
    readonly MainViewModel _main;
    public ObservableCollection<RemoteDeviceViewModel> Devices { get; } = [];
    [ObservableProperty] private bool _allowRemoteControl;
    [ObservableProperty] private string _thisDeviceName;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _remoteAvailable;

    public DevicesViewModel(MainViewModel main)
    {
        _main = main;
        _allowRemoteControl = main.Host.Settings.AllowRemoteControl;
        _thisDeviceName = main.Host.Registration().Name;
        main.Host.Socket.DevicesChanged += list => Ui.Post(() => Update(list));
        main.Host.Socket.RemoteStateChanged += st => Ui.Post(() => OnState(st));
        main.Host.Socket.StatusChanged += s => Ui.Post(() => RemoteAvailable = main.Host.Socket.RemoteAvailable);
        main.Player.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PlayerViewModel.IsCasting)) UpdateCastState(); };
    }

    public string? StationName(string? id) => _main.Host.Library.Current.FindStation(id)?.Name;

    // ---------------------------------------------------------------- Chromecast

    public ObservableCollection<CastDeviceViewModel> CastDevices { get; } = [];
    [ObservableProperty] private bool _isFindingCast;
    [ObservableProperty] private bool _castSearched;
    public bool NoCastDevices => CastSearched && !IsFindingCast && CastDevices.Count == 0;
    public bool IsCasting => _main.Player.IsCasting;
    public string? CastingTo => _main.Player.IsCasting ? _main.Host.Cast.Device?.Name : null;
    partial void OnIsFindingCastChanged(bool value) => OnPropertyChanged(nameof(NoCastDevices));

    [RelayCommand]
    public async Task FindCastDevicesAsync()
    {
        if (IsFindingCast) return;
        IsFindingCast = true;
        try
        {
            var found = await Services.CastService.DiscoverAsync(TimeSpan.FromSeconds(4));
            CastDevices.Clear();
            foreach (var d in found) CastDevices.Add(new CastDeviceViewModel(this, d));
            UpdateCastState();
        }
        finally { IsFindingCast = false; CastSearched = true; OnPropertyChanged(nameof(NoCastDevices)); }
    }

    public async Task CastTo(CastDeviceViewModel d)
    {
        if (d.IsActive) { await _main.Player.EndCastAsync(resumeHere: true); }
        else
        {
            foreach (var x in Devices) x.IsTarget = false;
            d.IsBusy = true;
            try { await _main.Player.StartCastAsync(d.Device); } finally { d.IsBusy = false; }
        }
        UpdateCastState();
    }

    public void UpdateCastState()
    {
        var id = _main.Player.IsCasting ? _main.Host.Cast.Device?.Id : null;
        foreach (var c in CastDevices) c.IsActive = c.Device.Id == id;
        OnPropertyChanged(nameof(IsCasting)); OnPropertyChanged(nameof(CastingTo));
    }

    void Update(IReadOnlyList<DeviceInfo> list)
    {
        var target = _main.Player.RemoteTargetId;
        Devices.Clear();
        foreach (var d in list.OrderByDescending(d => d.CanPlay).ThenBy(d => d.Name))
            Devices.Add(new RemoteDeviceViewModel(this, d) { IsTarget = d.DeviceId == target });
        IsEmpty = Devices.Count == 0;
        if (target is not null && list.All(d => d.DeviceId != target))
        {
            _main.Player.ControlRemote(null);
            _main.ShowToast("The device you were controlling went offline.");
        }
    }

    void OnState(DeviceState st)
    {
        var vm = Devices.FirstOrDefault(d => d.Device.DeviceId == st.DeviceId);
        if (vm is not null) vm.Device = vm.Device with { State = st };
        _main.Player.OnRemoteState(st);
    }

    public string? LocalStationId => _main.Host.Player.Station?.Id is { Length: > 0 } id ? id : null;

    public Task Send(RemoteDeviceViewModel d, string action, object? p) =>
        _main.Host.Socket.SendCommandAsync(d.Device.DeviceId, action, p);

    public void Control(RemoteDeviceViewModel d)
    {
        var becomeTarget = !d.IsTarget;
        foreach (var x in Devices) x.IsTarget = false;
        d.IsTarget = becomeTarget;
        _main.Player.ControlRemote(becomeTarget ? d.Device : null);
        _main.ShowToast(becomeTarget ? $"Now controlling {d.Name}" : "Controlling this PC");
    }

    partial void OnAllowRemoteControlChanged(bool value)
    {
        _main.Host.Settings.AllowRemoteControl = value;
        _main.Host.SaveSettings();
        _ = _main.Host.UpdateRegistrationAsync(); // canPlay:false = invisible to other devices (docs ch. 4)
    }

    public void Clear() { Devices.Clear(); IsEmpty = true; }
}

// ======================================================================= settings

public sealed partial class EqBandViewModel(SettingsViewModel owner, int index, string label) : ViewModelBase
{
    public string Label { get; } = label;
    [ObservableProperty] private double _gain;
    public string GainText => $"{Gain:+0;-0;0}";
    partial void OnGainChanged(double value) { OnPropertyChanged(nameof(GainText)); owner.OnEqChanged(index, value); }
}

public sealed partial class SettingsViewModel : ViewModelBase
{
    readonly MainViewModel _main;
    bool _loading;
    public ObservableCollection<AudioOutputDevice> Outputs { get; } = [];
    public List<EqBandViewModel> EqBands { get; }
    public string[] Themes { get; } = ["System", "Dark", "Light"];
    public string[] EqPresets { get; } = [.. GraphicEqualizer.Presets.Select(p => p.Key), "Custom"];
    [ObservableProperty] private string _eqPreset = "Flat";
    bool _applyingPreset;

    [ObservableProperty] private AudioOutputDevice? _output;
    [ObservableProperty] private bool _bitPerfect;
    [ObservableProperty] private bool _proxyStreams;
    [ObservableProperty] private bool _autoPlayOnStart;
    [ObservableProperty] private bool _eqOn;
    [ObservableProperty] private bool _coverArt;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _reportStreamInfo;
    [ObservableProperty] private bool _showVisualizer;
    [ObservableProperty] private string _theme = "System";
    [ObservableProperty] private bool _keyRevealed;
    [ObservableProperty] private bool _saveHistory = true;

    public string MaskedKey => _main.Host.Key is { } k ? (KeyRevealed ? k : k[..4] + "••••-••••-••••-••••-••••••••" + k[^4..]) : "";
    public string? M3uLink => _main.Host.PlaylistToken is { } t ? RadioPitApi.M3uLink(t).ToString() : null;
    public string VersionText => $"RadioPit Desktop {ClientInfo.Version} · {AudioEngine.Version} · .NET {Environment.Version}";
    public string DeviceName => _main.Host.Registration().Name;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        EqBands = GraphicEqualizer.BandsHz.Select((hz, i) => new EqBandViewModel(this, i, hz >= 1000 ? $"{hz / 1000}k" : $"{hz}")).ToList();
        Reload();
    }

    public void Reload()
    {
        _loading = true;
        var s = _main.Host.Settings;
        Outputs.Clear();
        Outputs.Add(new AudioOutputDevice("", "System default", false));
        foreach (var d in _main.Host.Sinks.ListDevices()) Outputs.Add(d);
        Output = Outputs.FirstOrDefault(o => o.Id == (s.OutputDeviceId ?? "")) ?? Outputs[0];
        ProxyStreams = s.ProxyStreams; AutoPlayOnStart = s.AutoPlayOnStart;
        BitPerfect = s.BitPerfect; EqOn = s.EqOn; CoverArt = s.CoverArt; CloseToTray = s.CloseToTray;
        MinimizeToTray = s.MinimizeToTray; StartMinimized = s.StartMinimized; ReportStreamInfo = s.ReportStreamInfo;
        ShowVisualizer = s.ShowVisualizer;
        StartWithWindows = Autostart.IsEnabled();
        Theme = s.Theme switch { "dark" => "Dark", "light" => "Light", _ => "System" };
        for (var i = 0; i < 10; i++) EqBands[i].Gain = s.EqGains[i];
        EqPreset = GraphicEqualizer.MatchPreset(s.EqGains) ?? "Custom";
        SaveHistory = _main.Host.History.SaveHistory;
        KeyRevealed = false;
        OnPropertyChanged(nameof(MaskedKey)); OnPropertyChanged(nameof(M3uLink));
        _loading = false;
    }

    void Save() { if (!_loading) _main.Host.SaveSettings(); }

    partial void OnOutputChanged(AudioOutputDevice? value)
    {
        if (_loading || value is null) return;
        _ = _main.Host.Player.SetOutputDeviceAsync(value.Id == "" ? null : value.Id);
    }
    partial void OnBitPerfectChanged(bool value) { if (!_loading) _ = _main.Host.Player.SetBitPerfectAsync(value); }
    partial void OnProxyStreamsChanged(bool value)
    {
        if (_loading) return;
        _main.Host.Settings.ProxyStreams = value;
        Save();
        // A stream that is already playing would stay direct (or stay proxied): restart it so the choice applies at once.
        var p = _main.Host.Player;
        if (p.IsActive && p.Station is { } st) _ = p.PlayAsync(st);
    }
    partial void OnAutoPlayOnStartChanged(bool value) { _main.Host.Settings.AutoPlayOnStart = value; Save(); }
    partial void OnEqOnChanged(bool value) { if (!_loading) ApplyEq(); }
    public void OnEqChanged(int i, double v)
    {
        if (_loading || _applyingPreset) return;
        ApplyEq();
        var match = GraphicEqualizer.MatchPreset(EqBands.Select(b => Math.Round(b.Gain)).ToArray()) ?? "Custom";
        if (match != EqPreset) { _applyingPreset = true; EqPreset = match; _applyingPreset = false; }
    }
    void ApplyEq() => _main.Host.Player.SetEqualizer(EqOn, EqBands.Select(b => Math.Round(b.Gain)).ToArray(), persist: true);
    [RelayCommand] void ResetEq() => EqPreset = "Flat";
    partial void OnEqPresetChanged(string value)
    {
        if (_loading || _applyingPreset) return;
        var p = GraphicEqualizer.Presets.FirstOrDefault(x => x.Key == value).Value;
        if (p is null) return; // "Custom": keep the sliders
        _applyingPreset = true;
        for (var i = 0; i < 10; i++) EqBands[i].Gain = p[i];
        _applyingPreset = false;
        if (!EqOn && value != "Flat") EqOn = true; else ApplyEq();
    }

    partial void OnCoverArtChanged(bool value) { _main.Host.Settings.CoverArt = value; _main.Host.History.CoverArtEnabled = value; Save(); }
    partial void OnCloseToTrayChanged(bool value) { _main.Host.Settings.CloseToTray = value; Save(); }
    partial void OnMinimizeToTrayChanged(bool value) { _main.Host.Settings.MinimizeToTray = value; Save(); }
    partial void OnStartMinimizedChanged(bool value) { _main.Host.Settings.StartMinimized = value; Save(); }
    partial void OnReportStreamInfoChanged(bool value) { _main.Host.Settings.ReportStreamInfo = value; Save(); }
    partial void OnShowVisualizerChanged(bool value) { _main.Host.Settings.ShowVisualizer = value; Save(); }
    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_loading) return;
        try { Autostart.Set(value, Environment.ProcessPath!); }
        catch (Exception e) { Log.Warn("autostart: " + e.Message); _main.ShowToast("Couldn't change the startup setting."); }
    }
    partial void OnThemeChanged(string value) { if (!_loading) _main.SetTheme(value.ToLowerInvariant()); }
    partial void OnSaveHistoryChanged(bool value)
    {
        if (_loading) return;
        _main.Host.History.SaveHistory = value;
        _ = _main.TryAsync(() => _main.Host.Api.UpdateUserSettingsAsync(new UserSettings { SaveHistory = value }), "change the history setting");
    }
    partial void OnKeyRevealedChanged(bool value) => OnPropertyChanged(nameof(MaskedKey));

    [RelayCommand] void ToggleReveal() => KeyRevealed = !KeyRevealed;
    [RelayCommand] Task CopyKeyAsync() => _main.Host.Key is { } k ? _main.CopyAsync(k, "Key copied — paste it into RadioPit on another device") : Task.CompletedTask;
    [RelayCommand] Task CopyM3uAsync() => M3uLink is { } l ? _main.CopyAsync(l, "M3U link copied — open it in VLC, foobar2000, Kodi…") : Task.CompletedTask;
    [RelayCommand]
    async Task SignOutAsync()
    {
        if (!await _main.ConfirmAsync("Sign out?", "RadioPit forgets your key on this PC. Your library stays on the server — make sure you have your key saved before signing out.", "Sign out", danger: true)) return;
        await _main.SignOutAsync();
    }
    [RelayCommand]
    void OpenLicenses()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        try { System.Diagnostics.Process.Start("explorer.exe", File.Exists(file) ? $"/select,\"{file}\"" : AppContext.BaseDirectory); } catch { }
    }

    [RelayCommand] void OpenLogs() { try { System.Diagnostics.Process.Start("explorer.exe", Path.Combine(Services.AppHost.CacheDir, "logs")); } catch { } }
}
