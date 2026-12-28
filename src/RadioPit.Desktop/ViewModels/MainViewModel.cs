using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core;
using RadioPit.Core.Library;
using RadioPit.Core.Models;
using RadioPit.Core.Sync;
using RadioPit.Desktop.Services;

namespace RadioPit.Desktop.ViewModels;

public sealed partial class MainViewModel : ViewModelBase
{
    public AppHost Host { get; }
    public LibraryViewModel Library { get; }
    public PlayerViewModel Player { get; }
    public DiscoverViewModel Discover { get; }
    public HistoryViewModel History { get; }
    public DevicesViewModel Devices { get; }
    public SettingsViewModel Settings { get; }
    public SignInViewModel SignIn { get; }
    public FeedbackViewModel Feedback { get; }
    public ObservableCollection<PlaylistItemViewModel> Playlists { get; } = [];

    [ObservableProperty] private bool _isStarting = true;
    [ObservableProperty] private bool _isSignedIn;
    [ObservableProperty] private Page _page = Page.Library;
    [ObservableProperty] private ViewModelBase? _pageViewModel;
    [ObservableProperty] private DialogViewModel? _dialog;
    [ObservableProperty] private string? _toast;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMiniVisualizer))] private bool _showNowPlaying;
    [ObservableProperty] private string _connectionText = "Offline";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _selectedPlaylistKey = "*";
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private bool _isFullScreen;

    // ---------------------------------------------------- app updates (Velopack, feed on radiopit.fm)

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUpdateCard))] private string? _updateVersion;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUpdateCard))] private bool _updateDismissed;
    [ObservableProperty] private bool _isUpdating;
    [ObservableProperty] private int _updateProgress;
    [ObservableProperty] private string _updateStatus = "";
    public bool ShowUpdateCard => UpdateVersion is not null && (!UpdateDismissed || IsUpdating);
    public string UpdateTitle => UpdateVersion is null ? "" : $"Version {UpdateVersion} is available";
    /// <summary>Set by the app: shuts RadioPit down the normal way (audio released, tray icon removed).</summary>
    public Func<Task>? QuitAction { get; set; }

    partial void OnUpdateVersionChanged(string? value) => OnPropertyChanged(nameof(UpdateTitle));
    partial void OnIsUpdatingChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateCard));

    [RelayCommand] void DismissUpdate() => UpdateDismissed = true;

    /// <summary>Asks the server for a newer version and shows the sidebar card if there is one. Returns the version or null.</summary>
    public async Task<string?> CheckForUpdateAsync()
    {
        if (IsUpdating) return UpdateVersion;
        var v = await Host.Updates.CheckAsync();
        if (v is not null && v != UpdateVersion) { UpdateVersion = v; UpdateDismissed = false; }
        return v;
    }

    /// <summary>First check shortly after start, then every few hours: the app often stays open in the tray for days.</summary>
    async Task UpdateLoopAsync()
    {
        if (!Host.Updates.IsSupported) return;
        await Task.Delay(TimeSpan.FromSeconds(10));
        while (true)
        {
            await CheckForUpdateAsync();
            await Task.Delay(TimeSpan.FromHours(6));
        }
    }

    [RelayCommand]
    async Task InstallUpdateAsync()
    {
        if (IsUpdating || UpdateVersion is null) return;
        IsUpdating = true; UpdateProgress = 0; UpdateStatus = "Downloading…";
        if (!await Host.Updates.DownloadAsync(p => Ui.Post(() => UpdateProgress = p)))
        {
            IsUpdating = false;
            ShowToast("Couldn't download the update. Check your connection and try again.");
            return;
        }
        UpdateProgress = 100; UpdateStatus = "Restarting…";
        if (QuitAction is null || !Host.Updates.ApplyOnExit())
        {
            IsUpdating = false;
            ShowToast("Couldn't start the update. Please try again.");
            return;
        }
        // The updater waits for this process to end, installs, and starts the new version.
        await QuitAction();
    }
    /// <summary>Set by the window.</summary>
    public Action? ToggleFullScreenAction { get; set; }
    [RelayCommand] void ToggleFullScreen() => ToggleFullScreenAction?.Invoke();

    // ---------------------------------------------------- full-screen visualizer (the web's #viz-overlay)

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMiniVisualizer))] private bool _showVisualizer;
    /// <summary>The small bars in the player bar rest while a big visualizer is open: Now Playing or the full-screen one.</summary>
    public bool ShowMiniVisualizer => !ShowNowPlaying && !ShowVisualizer;
    bool _fullScreenFromViz;
    [RelayCommand] void OpenVisualizer() { ShowNowPlaying = false; ShowVisualizer = true; }
    [RelayCommand] public void CloseVisualizer() => ShowVisualizer = false;
    [RelayCommand] void ToggleVisualizer() { if (ShowVisualizer) CloseVisualizer(); else OpenVisualizer(); }

    /// <summary>Window full screen from inside the visualizer; closing the visualizer then leaves full screen again.</summary>
    public void ToggleVisualizerFullScreen()
    {
        var entering = !IsFullScreen;
        ToggleFullScreenAction?.Invoke();
        _fullScreenFromViz = entering;
    }

    partial void OnShowVisualizerChanged(bool value)
    {
        RadioPit.Platform.Windows.PowerRequest.KeepDisplayOn(value);
        if (!value && _fullScreenFromViz && IsFullScreen) ToggleFullScreenAction?.Invoke();
        if (!value) _fullScreenFromViz = false;
    }
    public bool ShowSignIn => !IsSignedIn && !IsStarting;
    partial void OnIsSignedInChanged(bool value) => OnPropertyChanged(nameof(ShowSignIn));
    partial void OnIsStartingChanged(bool value) => OnPropertyChanged(nameof(ShowSignIn));

    /// <summary>Set by the view: clipboard + launcher live on the TopLevel.</summary>
    public Func<string, Task>? SetClipboard { get; set; }
    public Func<Uri, Task>? OpenUri { get; set; }
    /// <summary>(suggested file name, content) → saved? Set by the view (save dialog).</summary>
    public Func<string, string, Task<bool>>? SaveTextFile { get; set; }

    public MainViewModel(AppHost host)
    {
        Host = host;
        Library = new LibraryViewModel(this);
        Player = new PlayerViewModel(this);
        Discover = new DiscoverViewModel(this);
        History = new HistoryViewModel(this);
        Devices = new DevicesViewModel(this);
        Settings = new SettingsViewModel(this);
        SignIn = new SignInViewModel(this);
        Feedback = new FeedbackViewModel(this);
        PageViewModel = Library;

        host.Library.Changed += s => Ui.Post(() => { RebuildPlaylists(s); Library.Rebuild(s); Player.Refresh(); });
        host.Library.RefreshFailed += e => Log.Warn("library refresh: " + e.Message);
        host.Socket.StatusChanged += s => Ui.Post(() => UpdateConnection(s));
        host.Toast += m => Ui.Post(() => ShowToast(m));
        host.AccountThemeChanged += t => Ui.Post(() => { App.ApplyTheme(t); Settings.Reload(); });
    }

    public async Task InitializeAsync()
    {
        try
        {
            var r = await Host.TryResumeAsync();
            IsSignedIn = r != false;
            if (r is null) ShowToast("You're offline — RadioPit will reconnect automatically.");
        }
        catch (Exception e) { Log.Error("init", e); }
        finally { IsStarting = false; }
        _ = UpdateLoopAsync();
        _ = Feedback.RunAsync();
    }

    void UpdateConnection(SocketStatus s)
    {
        IsConnected = s == SocketStatus.Connected;
        ConnectionText = s switch
        {
            SocketStatus.Connected => "Live sync on",
            SocketStatus.Connecting => "Connecting…",
            SocketStatus.AuthFailed => "Key not accepted",
            _ => "Offline — retrying",
        };
    }

    partial void OnPageChanged(Page value)
    {
        ShowNowPlaying = false;
        ShowVisualizer = false;
        if (value != Page.Discover) Discover.Ai.Cancel();   // a run nobody is waiting for must not keep costing money
        PageViewModel = value switch
        {
            Page.Discover => Discover,
            Page.History => History,
            Page.Devices => Devices,
            Page.Settings => Settings,
            _ => Library,
        };
        if (value == Page.Discover) _ = Discover.EnsureLoadedAsync();
        if (value == Page.History) _ = History.RefreshAsync();
        if (value == Page.Devices && !Devices.CastSearched) _ = Devices.FindCastDevicesAsync();
        if (value == Page.Settings) Settings.Reload();
    }

    [RelayCommand] void Navigate(Page p) { Page = p; }

    /// <summary>Flip between light and dark, like the web's moon button. Account-wide (docs reference: user settings).</summary>
    [RelayCommand]
    void ToggleTheme() => SetTheme(IsDarkTheme ? "light" : "dark");

    public void SetTheme(string theme)
    {
        if (Host.Settings.Theme == theme) return;
        Host.Settings.Theme = theme;
        Host.SaveSettings();
        App.ApplyTheme(theme);
        Settings.Reload();
        if (IsSignedIn) _ = TryAsync(() => Host.Api.UpdateUserSettingsAsync(new UserSettings { Theme = theme }), "save the theme");
    }
    [RelayCommand] void ToggleNowPlaying() => ShowNowPlaying = !ShowNowPlaying;

    /// <summary>The next start opens on this row (on this computer only).</summary>
    void RememberPlaylist(string key)
    {
        if (Host.Settings.SelectedPlaylist == key) return;
        Host.Settings.SelectedPlaylist = key;
        Host.SaveSettings();
    }

    public void SelectPlaylist(string key)
    {
        SelectedPlaylistKey = key;
        RememberPlaylist(key);
        foreach (var p in Playlists) p.IsSelected = p.Key == key;
        Page = Page.Library;
        Library.Rebuild(Host.Library.Current);
    }

    void RebuildPlaylists(LibrarySnapshot s)
    {
        Playlists.Clear();
        Playlists.Add(new PlaylistItemViewModel(this, null, s.Stations.Count, isAll: true));
        foreach (var g in s.Groups())
            Playlists.Add(new PlaylistItemViewModel(this, g.Playlist, g.Stations.Count));
        SelectedPlaylistKey = s.RowToShow(Host.Settings.SelectedPlaylist);
        if (s.IsLoaded) RememberPlaylist(SelectedPlaylistKey); // deleted meanwhile; a library that is not here yet cannot say so
        foreach (var p in Playlists) p.IsSelected = p.Key == SelectedPlaylistKey;
    }

    public Task PlayStationAsync(Station s) => Player.PlayAsync(s);

    public async Task OnSignedInAsync()
    {
        IsSignedIn = true;
        Page = Page.Library;
        SelectPlaylist("*");
        await Task.CompletedTask;
    }

    public async Task SignOutAsync()
    {
        ShowVisualizer = false;
        await Host.SignOutAsync();
        Discover.Ai.Reset();
        Feedback.OnSignedOut();
        Playlists.Clear();
        SelectedPlaylistKey = "*";
        Library.Rebuild(LibrarySnapshot.Empty);
        Devices.Clear();
        Player.Refresh();
        IsSignedIn = false;
    }

    // ---------------------------------------------------- toasts & dialogs

    CancellationTokenSource? _toastCts;
    public void ShowToast(string message)
    {
        Toast = message;
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        _ = Task.Delay(4500, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => Toast = null); }, TaskScheduler.Default);
    }

    [RelayCommand] void DismissToast() => Toast = null;

    public async Task<bool> ConfirmAsync(string title, string message, string confirm, bool danger = false)
    {
        var d = new ConfirmDialogViewModel { Title = title, Message = message, ConfirmText = confirm, IsDanger = danger };
        Dialog = d;
        try { return await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    public async Task<string?> PromptAsync(string title, string? message, string confirm, string initial = "", string? watermark = null)
    {
        var d = new PromptDialogViewModel { Title = title, Message = message, ConfirmText = confirm, Text = initial, Watermark = watermark };
        Dialog = d;
        try { return await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    public async Task<StationEdit?> EditStationAsync(string title, string confirm, Station? s, string? playlistId)
    {
        var choices = new List<PlaylistChoice> { new(null, PlaylistGroup.UncategorizedName) };
        choices.AddRange(Host.Library.Current.Playlists.OrderBy(p => p.Order).Select(p => new PlaylistChoice(p.Id, p.Name)));
        var d = new StationDialogViewModel
        {
            Title = title, ConfirmText = confirm, Playlists = choices,
            FindLogo = (url, name) => Host.Directory.FindLogoAsync(url, name),
            Name = s?.Name ?? "", Url = s?.Url ?? "", IconUrl = s?.IconUrl ?? "",
        };
        d.Playlist = choices.FirstOrDefault(c => c.Id == (s?.PlaylistId ?? playlistId)) ?? choices[0];
        Dialog = d;
        try { return await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    [RelayCommand]
    public async Task ShowShortcutsAsync()
    {
        if (Dialog is not null) return;
        var d = new ShortcutsDialogViewModel { Title = "Keyboard shortcuts", ConfirmText = "Got it", ShowCancel = false };
        Dialog = d;
        try { await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    /// <summary>The ⓘ panel. <paramref name="known"/> is a directory entry we already have (a Discover row); otherwise the stream address is looked up.</summary>
    public async Task ShowStationInfoAsync(string name, string url, string? icon, string? codec, int? bitrate, bool? lossless, DirectoryStation? known = null)
    {
        if (Dialog is not null) return;
        var d = new StationInfoDialogViewModel(this, name, url, icon, codec, bitrate, lossless);
        Dialog = d;
        _ = d.LoadAsync(known);
        try { await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    /// <summary>"What do you like to hear?", for a brand-new account (see <see cref="TasteDialogViewModel"/>).</summary>
    public async Task ShowTasteBuilderAsync()
    {
        var d = new TasteDialogViewModel(this) { Title = "What do you like to hear?" };
        Dialog = d;
        _ = d.CheckAiAsync();
        try { await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    public async Task ShowKeyAsync(string key, string title, string message)
    {
        var d = new KeyDialogViewModel { Title = title, Message = message, Key = key, ConfirmText = "I've saved it", ShowCancel = false };
        Dialog = d;
        try { await d.Result.Task; } finally { if (Dialog == d) Dialog = null; }
    }

    public async Task CopyAsync(string text, string toast)
    {
        if (SetClipboard is null) return;
        await SetClipboard(text);
        ShowToast(toast);
    }

    [RelayCommand]
    public async Task OpenLinkAsync(string url)
    {
        if (OpenUri is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http") await OpenUri(u);
    }

    /// <summary>Runs an API action, turning failures into a friendly toast.</summary>
    public async Task<bool> TryAsync(Func<Task> action, string what)
    {
        try { await action(); return true; }
        catch (Core.Api.RadioPitApiException e) when (e.IsUnauthorized) { ShowToast("Your key is no longer accepted. Please sign in again."); return false; }
        catch (Core.Api.RadioPitApiException e) { Log.Warn($"{what}: {e.Message}"); ShowToast($"Couldn't {what}: {e.Error ?? e.Status.ToString()}"); return false; }
        catch (Exception e) { Log.Warn($"{what}: {e.Message}"); ShowToast($"Couldn't {what}. Check your connection."); return false; }
    }
}
