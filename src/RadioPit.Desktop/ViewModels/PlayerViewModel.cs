using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Audio;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Desktop.Controls;

namespace RadioPit.Desktop.ViewModels;

/// <summary>
/// The player bar and now-playing view. Drives either this PC or — as a remote-control
/// "controller" (docs ch. 4) — another device of the account.
/// </summary>
public sealed partial class PlayerViewModel : ViewModelBase, ISpectrumSource
{
    readonly MainViewModel _main;
    readonly SpectrumEngine _spectrum = new();
    PlaybackSnapshot _snap;
    DateTime _lastRemoteVolume;
    bool _suppressVolume;

    [ObservableProperty] private string? _stationName;
    [ObservableProperty] private string? _title;
    [ObservableProperty] private string? _artist;
    [ObservableProperty] private string? _song;
    [ObservableProperty] private string? _logoUrl;
    [ObservableProperty] private string? _coverUrl;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private bool _isError;
    /// <summary>The stream dropped and is being retried automatically (shows "Retry now").</summary>
    [ObservableProperty] private bool _isReconnecting;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private string? _qualityText;
    [ObservableProperty] private string? _formatText;
    [ObservableProperty] private string? _badgeText;
    [ObservableProperty] private string? _badgeTip;
    [ObservableProperty] private bool _isBitPerfect;
    /// <summary>The selected output mode (the chip); IsBitPerfect is what the current path actually achieves (the badge).</summary>
    [ObservableProperty] private bool _bitPerfectMode;
    [ObservableProperty] private bool _viaProxy;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private int _volume;
    [ObservableProperty] private bool _volumeEnabled = true;
    [ObservableProperty] private bool _hasStation;
    [ObservableProperty] private string _targetName = "This PC";
    [ObservableProperty] private bool _isRemoteTarget;
    [ObservableProperty] private string? _remoteTargetId;

    // ------------------------------------------------------------ visualizer

    static readonly string[] VizModes = ["bars", "mirror", "line", "circle", "off"];
    [ObservableProperty] private string _vizMode = "bars";
    public string VizModeName => VizMode switch { "mirror" => "Mirror", "line" => "Line", "circle" => "Circle", "off" => "Off", _ => "Bars" };
    public bool VizInBand => VizMode is "bars" or "mirror" or "line";
    public bool VizCircle => VizMode == "circle";
    partial void OnVizModeChanged(string value)
    {
        OnPropertyChanged(nameof(VizModeName)); OnPropertyChanged(nameof(VizInBand)); OnPropertyChanged(nameof(VizCircle));
        if (_main.Host.Settings.VizMode != value) { _main.Host.Settings.VizMode = value; _main.Host.SaveSettings(); }
    }
    [RelayCommand] void CycleVizMode() => VizMode = VizModes[(Array.IndexOf(VizModes, VizMode) + 1) % VizModes.Length];
    public void CycleVizModeBack() => VizMode = VizModes[(Array.IndexOf(VizModes, VizMode) + VizModes.Length - 1) % VizModes.Length];

    // The full-screen visualizer has its own mode (like the web's rp_viz_mode): the account setting only knows bars | line | off.
    static readonly string[] FullVizModes = ["bars", "mirror", "circle", "wave", "line"];
    [ObservableProperty] private string _fullVizMode = "bars";
    public string FullVizModeName => FullVizMode switch { "mirror" => "Mirror", "circle" => "Circle", "wave" => "Waveform", "line" => "Line", _ => "Bars" };
    partial void OnFullVizModeChanged(string value)
    {
        OnPropertyChanged(nameof(FullVizModeName));
        if (_main.Host.Settings.FullVizMode != value) { _main.Host.Settings.FullVizMode = value; _main.Host.SaveSettings(); }
    }
    [RelayCommand] void CycleFullVizMode() => FullVizMode = FullVizModes[(Array.IndexOf(FullVizModes, FullVizMode) + 1) % FullVizModes.Length];
    public void CycleFullVizModeBack() => FullVizMode = FullVizModes[(Array.IndexOf(FullVizModes, FullVizMode) + FullVizModes.Length - 1) % FullVizModes.Length];

    public PlayerViewModel(MainViewModel main)
    {
        _main = main;
        _vizMode = Array.IndexOf(VizModes, main.Host.Settings.VizMode) >= 0 ? main.Host.Settings.VizMode : "bars";
        _fullVizMode = Array.IndexOf(FullVizModes, main.Host.Settings.FullVizMode) >= 0 ? main.Host.Settings.FullVizMode : "bars";
        _snap = main.Host.Player.Snapshot();
        _volume = main.Host.Player.Volume;
        main.Host.Player.Changed += s => Ui.Post(() => { _snap = s; Refresh(); });
        main.Host.ArtChanged += _ => Ui.Post(Refresh);
        main.Host.Cast.Changed += () => Ui.Post(OnCastChanged);
        if (main.Host.Media is { } m)
        {
            m.PlayPressed += () => Ui.Post(() => _ = TogglePlayAsync());
            m.PausePressed += () => Ui.Post(() => Stop());
            m.NextPressed += () => Ui.Post(() => _ = NextAsync());
            m.PreviousPressed += () => Ui.Post(() => _ = PreviousAsync());
        }
    }

    /// <summary>One shared spectrum for every visualizer view (player bar, Now Playing, full screen).</summary>
    public SpectrumEngine? GetFrame()
    {
        var live = !IsRemoteTarget && !IsCasting && IsPlaying;
        _spectrum.Update(live ? _main.Host.Player.Tap : null, live, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        return _spectrum;
    }

    /// <summary>Why the visualizer is flat, when it is not simply because nothing plays.</summary>
    public string? VizNote => IsRemoteTarget ? $"Audio is playing on {TargetName}" : IsCasting ? $"Audio is playing on {TargetName}" : null;

    // ------------------------------------------------------------ state

    public void Refresh()
    {
        if (IsRemoteTarget) { RefreshRemote(); return; }
        if (IsCasting) { RefreshCast(); return; }
        var s = _snap;
        var st = s.Station;
        HasStation = st is not null;
        StationName = st?.Name;
        LogoUrl = st?.IconUrl;
        IsPlaying = s.State == PlayerStates.Playing;
        IsConnecting = s.State == PlayerStates.Connecting;
        IsError = s.State == PlayerStates.Error;
        IsReconnecting = s.Reconnecting && IsConnecting;
        Title = s.Title;
        var (artist, song) = s.Title is null ? (null, null) : PlaylistParsers.SplitTitle(s.Title);
        Artist = artist; Song = s.Title is null ? null : song;
        CoverUrl = IsPlaying && s.Title is not null && _main.Host.Settings.CoverArt ? _main.Host.CurrentArtUrl : null;
        ViaProxy = s.ViaProxy && IsPlaying;
        Notice = s.Notice;
        StatusText = s.State switch
        {
            PlayerStates.Connecting => s.Reconnecting ? "Reconnecting…" : "Connecting…",
            PlayerStates.Error => s.Error,
            PlayerStates.Playing when s.Title is null => "Live",
            PlayerStates.Stopped when st is not null => "Stopped",
            _ => null,
        };
        QualityText = IsPlaying ? Ui.Quality(s.Codec, s.BitrateKbps, s.Path?.Source.IsLossless) : st is null ? null : Ui.Quality(st.Codec, st.Bitrate, st.Lossless);
        if (s.Path is { } p && IsPlaying)
        {
            FormatText = p.Source.Describe();
            IsBitPerfect = p.BitPerfect && !s.TruncationDetected;
            BadgeText = p.Exclusive ? (IsBitPerfect ? "BIT-PERFECT" : "EXCLUSIVE") : null;
            BadgeTip = p.Exclusive
                ? $"Exclusive output at {p.Device.Describe()} — no volume, EQ or resampling." + (p.Note is null ? "" : $"\n{p.Note}")
                : null;
        }
        else { FormatText = null; IsBitPerfect = false; BadgeText = _main.Host.Player.BitPerfectActive && IsConnecting ? "BIT-PERFECT" : null; BadgeTip = null; }

        BitPerfectMode = _main.Host.Player.BitPerfectActive;
        var exclusive = s.Path?.Exclusive ?? _main.Host.Player.BitPerfectActive;
        VolumeEnabled = !exclusive;
        _suppressVolume = true; Volume = exclusive ? 100 : _main.Host.Player.Volume; _suppressVolume = false;
        TargetName = "This PC";
        MarkCurrent();
        _main.Host.Media?.Update(IsPlaying, IsConnecting, Song ?? StationName, Artist ?? (Title is null ? null : StationName), SafeArt(CoverUrl ?? LogoUrl));
        TrayText = IsPlaying ? $"{Title ?? StationName}" : st is null ? "RadioPit" : $"{st.Name} (stopped)";
        OnPropertyChanged(nameof(TrayText));
    }

    public string TrayText { get; private set; } = "RadioPit";
    public string Headline => Song ?? StationName ?? "Nothing playing";
    partial void OnSongChanged(string? value) => OnPropertyChanged(nameof(Headline));
    partial void OnStationNameChanged(string? value) => OnPropertyChanged(nameof(Headline));

    /// <summary>Let Windows fetch only art from hosts we trust (iTunes CDN, RadioPit's logo copies).</summary>
    static string? SafeArt(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https"
        && (u.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase) || u.Host == Core.ClientInfo.ApiHost) ? url : null;

    public void MarkCurrent()
    {
        OnPropertyChanged(nameof(VizNote));
        var id = IsRemoteTarget ? _remoteState?.StationId : IsCasting ? _castStation?.Id : _snap.Station?.Id;
        var active = IsRemoteTarget ? _remoteState?.State : IsCasting ? (_main.Host.Cast.IsPlaying ? PlayerStates.Playing : PlayerStates.Stopped) : _snap.State;
        foreach (var it in _main.Library.AllItems)
        {
            var cur = it.Station.Id == id;
            it.IsCurrent = cur;
            it.IsPlaying = cur && active == PlayerStates.Playing;
            it.IsConnecting = cur && active == PlayerStates.Connecting;
        }
    }

    partial void OnVolumeChanged(int value)
    {
        if (_suppressVolume) return;
        if (IsRemoteTarget && RemoteTargetId is not null)
        {
            if (DateTime.UtcNow - _lastRemoteVolume < TimeSpan.FromMilliseconds(100)) return;
            _lastRemoteVolume = DateTime.UtcNow;
            _ = _main.Host.Socket.SendCommandAsync(RemoteTargetId, Actions.SetVolume, new { volume = value });
            return;
        }
        if (IsCasting)
        {
            _castVolume = value;
            if (_castVolumeTask is null || _castVolumeTask.IsCompleted) _castVolumeTask = SendCastVolumeAsync();
            return;
        }
        _main.Host.Player.SetVolume(value, persist: true);
    }

    // ------------------------------------------------------------ commands

    public async Task PlayAsync(Station s)
    {
        if (IsRemoteTarget && RemoteTargetId is not null)
        {
            await _main.Host.Socket.SendCommandAsync(RemoteTargetId, Actions.SetStation, new { stationId = s.Id });
            return;
        }
        if (IsCasting) { await CastStationAsync(s); return; }
        await _main.Host.Player.PlayAsync(s);
    }

    [RelayCommand]
    async Task TogglePlayAsync()
    {
        if (IsRemoteTarget && RemoteTargetId is not null)
        {
            var playing = _remoteState?.State is PlayerStates.Playing or PlayerStates.Connecting;
            await _main.Host.Socket.SendCommandAsync(RemoteTargetId, playing ? Actions.Pause : Actions.Play);
            return;
        }
        if (IsCasting)
        {
            if (_main.Host.Cast.IsPlaying) { await _main.Host.Cast.StopPlaybackAsync(); return; }
            var cs = _castStation ?? _snap.Station ?? _main.Library.AllItems.Select(i => i.Station).OrderBy(x => x.Order).FirstOrDefault();
            if (cs is not null) await CastStationAsync(cs);
            return;
        }
        if (_main.Host.Player.IsActive) { _main.Host.Player.Stop(); return; }
        var st = _snap.Station ?? _main.Library.AllItems.Select(i => i.Station).OrderBy(x => x.Order).FirstOrDefault();
        if (st is not null) await _main.Host.Player.PlayAsync(st);
    }

    [RelayCommand]
    void Stop()
    {
        if (IsCasting) { _ = _main.Host.Cast.StopPlaybackAsync(); return; }
        if (!IsRemoteTarget) _main.Host.Player.Stop(); else _ = TogglePlayAsync();
    }
    /// <summary>"Retry now" while a dropped stream is being retried: skip the wait.</summary>
    [RelayCommand] void RetryNow() => _main.Host.Player.RetryNow();
    [RelayCommand] Task NextAsync() => StepAsync(+1);
    [RelayCommand] Task PreviousAsync() => StepAsync(-1);

    Task StepAsync(int d)
    {
        var list = _main.Host.Library.Current.Groups().SelectMany(g => g.Stations).ToList();
        if (list.Count == 0) return Task.CompletedTask;
        var curId = IsRemoteTarget ? _remoteState?.StationId : IsCasting ? _castStation?.Id : _snap.Station?.Id;
        var i = list.FindIndex(s => s.Id == curId);
        var next = list[((i < 0 ? 0 : i + d) % list.Count + list.Count) % list.Count];
        return PlayAsync(next);
    }

    [RelayCommand]
    async Task ToggleBitPerfectAsync()
    {
        if (IsRemoteTarget && RemoteTargetId is not null)
        {
            var bp = _remoteState?.Mode == OutputModes.BitPerfect;
            await _main.Host.Socket.SendCommandAsync(RemoteTargetId, Actions.SetMode, new { mode = bp ? OutputModes.Normal : OutputModes.BitPerfect });
            return;
        }
        await _main.Host.Player.SetBitPerfectAsync(!_main.Host.Player.BitPerfectActive);
        _main.Settings.Reload();
    }

    // ------------------------------------------------------------ volume keys

    int _beforeMute = 80;
    public bool IsMuted => Volume == 0;
    partial void OnVolumeChanged(int oldValue, int newValue) => OnPropertyChanged(nameof(IsMuted));

    public void StepVolume(int delta) { if (VolumeEnabled) Volume = Math.Clamp(Volume + delta, 0, 100); }

    [RelayCommand]
    void ToggleMute()
    {
        if (!VolumeEnabled) return;
        if (Volume > 0) { _beforeMute = Volume; Volume = 0; }
        else Volume = _beforeMute > 0 ? _beforeMute : 80;
    }

    // ------------------------------------------------------------ sleep timer (off → 15 → 30 → 45 → 60 → 90 min; the web has 15/30/60)

    static readonly int[] SleepPresets = [0, 15, 30, 45, 60, 90];
    static readonly TimeSpan SleepFade = TimeSpan.FromSeconds(20);
    int _sleepIdx;
    DateTime? _sleepEnd;
    Avalonia.Threading.DispatcherTimer? _sleepTimer;
    int? _fadeFrom;

    [ObservableProperty] private bool _isSleepOn;
    [ObservableProperty] private string _sleepText = "Sleep";

    [RelayCommand]
    void CycleSleep()
    {
        _sleepIdx = (_sleepIdx + 1) % SleepPresets.Length;
        var min = SleepPresets[_sleepIdx];
        EndFade(restore: true);
        if (min == 0) { CancelSleep(); _main.ShowToast("Sleep timer off"); return; }
        _sleepEnd = DateTime.UtcNow.AddMinutes(min);
        _sleepTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), Avalonia.Threading.DispatcherPriority.Background, (_, _) => SleepTick());
        _sleepTimer.Start();
        IsSleepOn = true;
        SleepTick();
        _main.ShowToast($"RadioPit will fade out and stop in {min} minutes");
    }

    void CancelSleep()
    {
        _sleepTimer?.Stop();
        _sleepEnd = null; _sleepIdx = 0;
        IsSleepOn = false; SleepText = "Sleep";
    }

    void SleepTick()
    {
        if (_sleepEnd is not { } end) return;
        var left = end - DateTime.UtcNow;
        SleepText = left.TotalSeconds <= 0 ? "0:00" : left.TotalMinutes >= 1 ? $"{(int)Math.Ceiling(left.TotalMinutes)} min" : $"0:{left.Seconds:00}";
        if (left <= SleepFade && left > TimeSpan.Zero && VolumeEnabled && !IsRemoteTarget)
        {
            // Fade this PC's output without touching the saved volume.
            _fadeFrom ??= _main.Host.Player.Volume;
            var v = (int)Math.Round(_fadeFrom.Value * (left.TotalSeconds / SleepFade.TotalSeconds));
            _main.Host.Player.SetVolume(v, persist: false);
        }
        if (left > TimeSpan.Zero) return;
        CancelSleep();
        if (IsRemoteTarget && RemoteTargetId is not null)
        {
            if (_remoteState?.State is PlayerStates.Playing or PlayerStates.Connecting)
                _ = _main.Host.Socket.SendCommandAsync(RemoteTargetId, Actions.Pause);
        }
        else _main.Host.Player.Stop();
        EndFade(restore: true);
        _main.ShowToast("Sleep timer: playback stopped");
    }

    void EndFade(bool restore)
    {
        if (_fadeFrom is not { } v) return;
        _fadeFrom = null;
        if (restore) _main.Host.Player.SetVolume(v, persist: false);
    }

    [RelayCommand] Task CopyTitleAsync() => Title is null ? Task.CompletedTask : _main.CopyAsync(Title, "Song title copied");

    // ------------------------------------------------------------ remote target (controller role)

    DeviceState? _remoteState;

    public void ControlRemote(DeviceInfo? device)
    {
        if (device is not null && IsCasting) _ = EndCastAsync(resumeHere: false);
        if (device is null || !device.CanPlay) { IsRemoteTarget = false; RemoteTargetId = null; _remoteState = null; Refresh(); return; }
        IsRemoteTarget = true;
        RemoteTargetId = device.DeviceId;
        TargetName = device.Name;
        _remoteState = device.State;
        RefreshRemote();
    }

    public void OnRemoteState(DeviceState st)
    {
        if (!IsRemoteTarget || st.DeviceId != RemoteTargetId) return;
        _remoteState = st;
        RefreshRemote();
    }

    void RefreshRemote()
    {
        var st = _main.Host.Library.Current.FindStation(_remoteState?.StationId);
        HasStation = st is not null;
        StationName = st?.Name ?? (_remoteState is null ? "Nothing playing" : null);
        LogoUrl = st?.IconUrl;
        CoverUrl = null; Title = null; Artist = null; Song = null;
        IsPlaying = _remoteState?.State == PlayerStates.Playing;
        IsConnecting = _remoteState?.State == PlayerStates.Connecting;
        IsError = _remoteState?.State == PlayerStates.Error; IsReconnecting = false;
        StatusText = $"on {TargetName}" + (_remoteState?.Output is { } o ? $" · {o}" : "");
        QualityText = st is null ? null : Ui.Quality(st.Codec, st.Bitrate, st.Lossless);
        FormatText = null; ViaProxy = false; Notice = null;
        IsBitPerfect = BitPerfectMode = _remoteState?.Mode == OutputModes.BitPerfect;
        BadgeText = IsBitPerfect ? "BIT-PERFECT" : null;
        BadgeTip = IsBitPerfect ? "That device plays bit-perfect: volume and EQ are fixed." : null;
        VolumeEnabled = !IsBitPerfect; // docs ch. 4: grey out volume and EQ for bitperfect targets
        _suppressVolume = true; Volume = _remoteState?.Volume ?? 0; _suppressVolume = false;
        MarkCurrent();
    }

    [RelayCommand] void ControlThisPc() { if (IsCasting) _ = EndCastAsync(resumeHere: true); else ControlRemote(null); }

    // ------------------------------------------------------------ Chromecast target

    [ObservableProperty] private bool _isCasting;
    Station? _castStation;
    int _castVolume;
    Task? _castVolumeTask;

    public async Task StartCastAsync(Services.CastDevice device)
    {
        if (IsRemoteTarget) ControlRemote(null);
        var station = _snap.Station ?? _castStation;
        try
        {
            TargetName = device.Name; StatusText = $"Connecting to {device.Name}…"; IsConnecting = true;
            await _main.Host.Cast.ConnectAsync(device);
            IsCasting = true;
            _main.ShowToast($"Casting to {device.Name}");
            if (station is not null) await CastStationAsync(station);
            else Refresh();
        }
        catch (Exception e)
        {
            Core.Log.Warn("cast connect: " + e.Message);
            IsCasting = false; IsConnecting = false;
            _main.ShowToast($"Couldn't connect to {device.Name}.");
            Refresh();
        }
    }

    [RelayCommand] Task StopCastAsync() => EndCastAsync(resumeHere: true);

    public async Task EndCastAsync(bool resumeHere)
    {
        var resume = resumeHere && _main.Host.Cast.IsPlaying ? _castStation : null;
        await _main.Host.Cast.DisconnectAsync();
        IsCasting = false;
        _castStation = null;
        Refresh();
        if (resume is not null) await _main.Host.Player.PlayAsync(resume); // the music moves back to this PC
    }

    async Task CastStationAsync(Station s)
    {
        _main.Host.Player.Stop(); // one device making sound
        _castStation = s;
        IsConnecting = true; StatusText = $"Starting on {TargetName}…";
        try
        {
            await _main.Host.Cast.PlayAsync(s);
            _main.Host.Settings.PushRecent(s.Id);
            _main.Host.Settings.LastStationId = s.Id;
            _main.Host.SaveSettings();
        }
        catch (Core.Security.BlockedUrlException e) { _main.ShowToast(e.Message); }
        catch (Exception e) { Core.Log.Warn("cast load: " + e.Message); _main.ShowToast($"{TargetName} couldn't play this station."); }
        finally { IsConnecting = false; Refresh(); }
    }

    async Task SendCastVolumeAsync()
    {
        int sent;
        do { sent = _castVolume; await _main.Host.Cast.SetVolumeAsync(sent); } while (sent != _castVolume);
    }

    void OnCastChanged()
    {
        if (IsCasting && !_main.Host.Cast.IsConnected)
        {
            IsCasting = false;
            _main.ShowToast("The Chromecast connection ended.");
        }
        Refresh();
    }

    void RefreshCast()
    {
        var cast = _main.Host.Cast;
        var st = _castStation;
        HasStation = st is not null;
        StationName = st?.Name;
        LogoUrl = st?.IconUrl;
        CoverUrl = null; Title = null; Artist = null; Song = null;
        IsPlaying = cast.IsPlaying;
        IsError = false; IsReconnecting = false;
        TargetName = cast.Device?.Name ?? "Chromecast";
        StatusText = IsConnecting ? StatusText : $"on {TargetName} (Chromecast)";
        QualityText = st is null ? null : Ui.Quality(st.Codec, st.Bitrate, st.Lossless);
        FormatText = null; ViaProxy = false; Notice = null;
        IsBitPerfect = false; BitPerfectMode = false; BadgeText = "CAST"; BadgeTip = "Playing on a Chromecast: the TV or speaker fetches the stream itself.";
        VolumeEnabled = true;
        MarkCurrent();
        TrayText = IsPlaying ? $"{StationName} on {TargetName}" : "RadioPit";
        OnPropertyChanged(nameof(TrayText));
    }
}
