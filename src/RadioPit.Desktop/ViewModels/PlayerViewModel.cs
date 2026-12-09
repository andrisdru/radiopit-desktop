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
    readonly SpectrumAnalyzer _analyzer = new(40);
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

    public PlayerViewModel(MainViewModel main)
    {
        _main = main;
        _snap = main.Host.Player.Snapshot();
        _volume = main.Host.Player.Volume;
        main.Host.Player.Changed += s => Ui.Post(() => { _snap = s; Refresh(); });
        main.Host.ArtChanged += _ => Ui.Post(Refresh);
        if (main.Host.Media is { } m)
        {
            m.PlayPressed += () => Ui.Post(() => _ = TogglePlayAsync());
            m.PausePressed += () => Ui.Post(() => Stop());
            m.NextPressed += () => Ui.Post(() => _ = NextAsync());
            m.PreviousPressed += () => Ui.Post(() => _ = PreviousAsync());
        }
    }

    public float[]? GetBars()
    {
        if (IsRemoteTarget || !IsPlaying) return null;
        var tap = _main.Host.Player.Tap;
        return tap is null ? null : _analyzer.Compute(tap);
    }

    // ------------------------------------------------------------ state

    public void Refresh()
    {
        if (IsRemoteTarget) { RefreshRemote(); return; }
        var s = _snap;
        var st = s.Station;
        HasStation = st is not null;
        StationName = st?.Name;
        LogoUrl = st?.IconUrl;
        IsPlaying = s.State == PlayerStates.Playing;
        IsConnecting = s.State == PlayerStates.Connecting;
        IsError = s.State == PlayerStates.Error;
        Title = s.Title;
        var (artist, song) = s.Title is null ? (null, null) : PlaylistParsers.SplitTitle(s.Title);
        Artist = artist; Song = s.Title is null ? null : song;
        CoverUrl = IsPlaying && s.Title is not null && _main.Host.Settings.CoverArt ? _main.Host.CurrentArtUrl : null;
        ViaProxy = s.ViaProxy && IsPlaying;
        Notice = s.Notice;
        StatusText = s.State switch
        {
            PlayerStates.Connecting => "Connecting…",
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
        var id = IsRemoteTarget ? _remoteState?.StationId : _snap.Station?.Id;
        var active = IsRemoteTarget ? _remoteState?.State : _snap.State;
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
        if (_main.Host.Player.IsActive) { _main.Host.Player.Stop(); return; }
        var st = _snap.Station ?? _main.Library.AllItems.Select(i => i.Station).OrderBy(x => x.Order).FirstOrDefault();
        if (st is not null) await _main.Host.Player.PlayAsync(st);
    }

    [RelayCommand] void Stop() { if (!IsRemoteTarget) _main.Host.Player.Stop(); else _ = TogglePlayAsync(); }
    [RelayCommand] Task NextAsync() => StepAsync(+1);
    [RelayCommand] Task PreviousAsync() => StepAsync(-1);

    Task StepAsync(int d)
    {
        var list = _main.Host.Library.Current.Groups().SelectMany(g => g.Stations).ToList();
        if (list.Count == 0) return Task.CompletedTask;
        var curId = IsRemoteTarget ? _remoteState?.StationId : _snap.Station?.Id;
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

    [RelayCommand] Task CopyTitleAsync() => Title is null ? Task.CompletedTask : _main.CopyAsync(Title, "Song title copied");

    // ------------------------------------------------------------ remote target (controller role)

    DeviceState? _remoteState;

    public void ControlRemote(DeviceInfo? device)
    {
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
        IsError = _remoteState?.State == PlayerStates.Error;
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

    [RelayCommand] void ControlThisPc() => ControlRemote(null);
}
