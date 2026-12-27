using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Page = RadioPit.Desktop.ViewModels.Page;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.SetClipboard = async text => { if (Clipboard is { } cb) await cb.SetTextAsync(text); };
                vm.OpenUri = async uri => { await Launcher.LaunchUriAsync(uri); };
                vm.ToggleFullScreenAction = ToggleFullScreen;
                vm.Feedback.IsWindowVisible = () => IsVisible && WindowState != WindowState.Minimized;
                vm.SaveTextFile = async (name, content) =>
                {
                    var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = "Export playlist", SuggestedFileName = name, DefaultExtension = "m3u",
                        FileTypeChoices = [new Avalonia.Platform.Storage.FilePickerFileType("M3U playlist") { Patterns = ["*.m3u", "*.m3u8"] }],
                    });
                    if (file is null) return false;
                    await using var stream = await file.OpenWriteAsync();
                    await using var w = new System.IO.StreamWriter(stream, new System.Text.UTF8Encoding(false));
                    await w.WriteAsync(content);
                    return true;
                };
                Width = vm.Host.Settings.WindowWidth; Height = vm.Host.Settings.WindowHeight;
            }
        };
        Closing += (_, _) =>
        {
            if (DataContext is MainViewModel vm && WindowState == WindowState.Normal)
            { vm.Host.Settings.WindowWidth = Width; vm.Host.Settings.WindowHeight = Height; vm.Host.SaveSettings(); }
        };
        // Tunnel: lists and scroll viewers would otherwise eat the arrow keys and Space first.
        AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && DataContext is MainViewModel m) m.IsFullScreen = WindowState == WindowState.FullScreen;
        };
    }

    WindowState _beforeFullScreen = WindowState.Normal;

    public void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen) WindowState = _beforeFullScreen;
        else { _beforeFullScreen = WindowState; WindowState = WindowState.FullScreen; }
    }

    /// <summary>Focus the search box of the current page (Library or Discover); other pages go to Library.</summary>
    public void FocusSearch()
    {
        if (DataContext is not MainViewModel vm) return;
        vm.ShowNowPlaying = false;
        if (vm.Page is not (Page.Library or Page.Discover)) vm.Page = Page.Library;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var box = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Classes.Contains("search") && t.IsEffectivelyVisible);
            box?.Focus();
            box?.SelectAll();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsSignedIn) return;
        var focused = FocusManager?.GetFocusedElement();
        // The feedback card keeps its keys: Space on its Send button must not stop the radio.
        var typing = focused is TextBox || (focused as Avalonia.Visual)?.FindAncestorOfType<FeedbackView>() is not null;

        if (e.Key == Key.Escape)
        {
            if (vm.Dialog is not null) { vm.Dialog.Cancel(); e.Handled = true; }
            else if (vm.ShowVisualizer) { vm.CloseVisualizer(); e.Handled = true; }
            else if (vm.Feedback.IsOpen) { vm.Feedback.Close(); e.Handled = true; }
            else if (WindowState == WindowState.FullScreen) { ToggleFullScreen(); e.Handled = true; }
            else if (vm.ShowNowPlaying) { vm.ShowNowPlaying = false; e.Handled = true; }
            else if (typing && focused is TextBox { Classes: var cls } tb && cls.Contains("search"))
            {
                if (string.IsNullOrEmpty(tb.Text)) Focus(); else tb.Text = "";
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.F11)
        {
            if (vm.ShowVisualizer) vm.ToggleVisualizerFullScreen(); else ToggleFullScreen();
            e.Handled = true; return;
        }
        if (vm.Dialog is not null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.F) { FocusSearch(); e.Handled = true; return; }
        if (typing || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        // Sliders and combo boxes keep their own arrow keys.
        var arrowsTaken = focused is Slider or ComboBox;

        var p = vm.Player;
        switch (e.Key)
        {
            case Key.Space: p.TogglePlayCommand.Execute(null); break;
            case Key.S: p.StopCommand.Execute(null); break;
            case Key.N: p.NextCommand.Execute(null); break;
            case Key.P: p.PreviousCommand.Execute(null); break;
            case Key.M: p.ToggleMuteCommand.Execute(null); break;
            case Key.T: p.CycleSleepCommand.Execute(null); break;
            case Key.V when vm.ShowVisualizer: vm.CloseVisualizer(); break;
            case Key.V: vm.ToggleNowPlayingCommand.Execute(null); break;
            case Key.F: vm.ToggleVisualizerCommand.Execute(null); break;
            case Key.Left when vm.ShowVisualizer: p.CycleFullVizModeBack(); break;
            case Key.Right when vm.ShowVisualizer: p.CycleFullVizModeCommand.Execute(null); break;
            case Key.A: vm.Page = Page.Library; vm.ShowNowPlaying = false; vm.Library.AddStationCommand.Execute(null); break;
            case Key.Up when !arrowsTaken: p.StepVolume(+5); break;
            case Key.Down when !arrowsTaken: p.StepVolume(-5); break;
            case Key.Oem2 when e.KeyModifiers == KeyModifiers.None: FocusSearch(); break;      // '/'
            case Key.Oem2 when e.KeyModifiers == KeyModifiers.Shift: _ = vm.ShowShortcutsAsync(); break; // '?'
            case Key.F1: _ = vm.ShowShortcutsAsync(); break;
            default: return;
        }
        e.Handled = true;
    }
}
