using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using RadioPit.Core;
using RadioPit.Core.Remote;
using RadioPit.Desktop.Services;
using RadioPit.Desktop.ViewModels;
using RadioPit.Desktop.Views;
using Avalonia.VisualTree;

namespace RadioPit.Desktop;

public partial class App : Application
{
    public static AppHost? Host { get; private set; }
    public static ImageCache? Images => Host?.Images;
    MainViewModel? _vm;
    MainWindow? _window;
    TrayIcon? _tray;
    bool _quitting, _trayHintShown;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public static void ApplyTheme(string theme)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Host = new AppHost();
            ApplyTheme(Host.Settings.Theme);
            _vm = new MainViewModel(Host) { QuitAction = QuitAsync };
            _window = new MainWindow { DataContext = _vm };
            _vm.IsDarkTheme = ActualThemeVariant == ThemeVariant.Dark;
            ActualThemeVariantChanged += (_, _) => _vm.IsDarkTheme = ActualThemeVariant == ThemeVariant.Dark;
            _window.Closing += OnWindowClosing;
            _window.PropertyChanged += (_, e) =>
            {
                if (e.Property == Window.WindowStateProperty && _window.WindowState == WindowState.Minimized && Host.Settings.MinimizeToTray)
                    HideToTray();
            };
            CreateTray();
            Program.ActivationRequested += () => Avalonia.Threading.Dispatcher.UIThread.Post(ShowWindow);

            var startHidden = Program.StartMinimized || Host.Settings.StartMinimized;
            if (!startHidden) _window.Show();
            _ = _vm.InitializeAsync();
            desktop.ShutdownRequested += (_, _) => _quitting = true;
        }
        base.OnFrameworkInitializationCompleted();
    }

    void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_quitting) return;
        if (Host!.Settings.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray?.SetValue(TrayIcon.ToolTipTextProperty, "RadioPit is still running — right-click to quit");
            }
            return;
        }
        e.Cancel = true;
        _ = QuitAsync();
    }

    public void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public async Task QuitAsync()
    {
        _quitting = true;
        try { _tray?.Dispose(); } catch { }
        try { if (Host is not null) await Host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    // ------------------------------------------------------------------ tray

    void CreateTray()
    {
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(new Bitmap(AssetLoader.Open(new Uri("avares://RadioPit/Assets/icon-64.png")))),
            ToolTipText = "RadioPit",
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowWindow();
        RebuildTrayMenu();
        TrayIcon.SetIcons(this, [_tray]);
        Host!.Player.Changed += _ => Avalonia.Threading.Dispatcher.UIThread.Post(RebuildTrayMenu);
        Host.Library.Changed += _ => Avalonia.Threading.Dispatcher.UIThread.Post(RebuildTrayMenu);
    }

    void RebuildTrayMenu()
    {
        if (_tray is null || Host is null || _vm is null) return;
        var p = _vm.Player;
        var tip = Host.Player.IsActive ? p.TrayText : "RadioPit";
        _tray.ToolTipText = tip.Length > 120 ? tip[..120] : tip;

        var menu = new NativeMenu();
        var show = new NativeMenuItem("Show RadioPit");
        show.Click += (_, _) => ShowWindow();
        menu.Add(show);
        menu.Add(new NativeMenuItemSeparator());

        if (Host.Player.Station is { } cur)
        {
            var now = new NativeMenuItem((Host.Player.IsActive ? "▶  " : "") + Trim(cur.Name, 40)) { IsEnabled = false };
            menu.Add(now);
        }
        var toggle = new NativeMenuItem(Host.Player.IsActive ? "Stop" : "Play");
        toggle.Click += (_, _) => p.TogglePlayCommand.Execute(null);
        menu.Add(toggle);
        var next = new NativeMenuItem("Next station");
        next.Click += (_, _) => p.NextCommand.Execute(null);
        menu.Add(next);

        var recent = Host.Settings.RecentStations.Select(id => Host.Library.Current.FindStation(id)).Where(s => s is not null).Take(6).ToList();
        if (recent.Count > 0)
        {
            var sub = new NativeMenu();
            foreach (var s in recent)
            {
                var item = new NativeMenuItem(Trim(s!.Name, 40));
                item.Click += (_, _) => _ = Host.Player.PlayAsync(s);
                sub.Add(item);
            }
            menu.Add(new NativeMenuItem("Recent stations") { Menu = sub });
        }
        menu.Add(new NativeMenuItemSeparator());
        var bp = new NativeMenuItem("Bit-perfect output") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = Host.Player.BitPerfectActive };
        bp.Click += (_, _) => p.ToggleBitPerfectCommand.Execute(null);
        menu.Add(bp);
        var remote = new NativeMenuItem("Allow remote control") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = Host.Settings.AllowRemoteControl };
        remote.Click += (_, _) => _vm.Devices.AllowRemoteControl = !_vm.Devices.AllowRemoteControl;
        menu.Add(remote);
        menu.Add(new NativeMenuItemSeparator());
        var quit = new NativeMenuItem("Quit RadioPit");
        quit.Click += (_, _) => _ = QuitAsync();
        menu.Add(quit);
        _tray.Menu = menu;
    }

    static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    void HideToTray()
    {
        if (_window is null) return;
        // A tooltip that is open when the window hides would otherwise stay on screen.
        foreach (var c in _window.GetVisualDescendants().OfType<Control>())
            if (ToolTip.GetIsOpen(c)) ToolTip.SetIsOpen(c, false);
        _window.Hide();
    }
}
