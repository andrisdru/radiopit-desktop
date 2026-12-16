using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

/// <summary>
/// The web's full-screen visualizer: click the picture to change the mode, double-click (or F11) for the window's
/// full screen, Esc to leave. The buttons and the mouse cursor fade out after 3 idle seconds while music plays.
/// </summary>
public partial class VisualizerOverlay : UserControl
{
    static readonly TimeSpan IdleHide = TimeSpan.FromSeconds(3), ToastTime = TimeSpan.FromMilliseconds(1600);
    readonly DispatcherTimer _hide = new() { Interval = IdleHide };
    readonly DispatcherTimer _toast = new() { Interval = ToastTime };
    PlayerViewModel? _vm;

    public VisualizerOverlay()
    {
        InitializeComponent();
        _hide.Tick += (_, _) => HideChrome();
        _toast.Tick += (_, _) => { _toast.Stop(); ModeToast.Opacity = 0; };
        PointerMoved += (_, _) => Wake();
        PointerPressed += (_, _) => Wake();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) Wake(); else { _hide.Stop(); _toast.Stop(); ModeToast.Opacity = 0; Root.Cursor = null; }
        };
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
            _vm = DataContext as PlayerViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        };
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.FullVizMode) && IsVisible) ShowToast(_vm!.FullVizModeName + "  ·  click to change");
        else if (e.PropertyName == nameof(PlayerViewModel.IsPlaying) && IsVisible) Wake();
    }

    void ShowToast(string text)
    {
        ModeToastText.Text = text;
        ModeToast.Opacity = 1;
        _toast.Stop(); _toast.Start();
    }

    /// <summary>Show the buttons and the cursor, and start the idle countdown again.</summary>
    public void Wake()
    {
        Controls.Opacity = 1;
        Controls.IsHitTestVisible = true;
        Root.Cursor = null;
        _hide.Stop(); _hide.Start();
    }

    void HideChrome()
    {
        _hide.Stop();
        if (_vm is not { IsPlaying: true }) return; // nothing to look at: keep the way out visible
        Controls.Opacity = 0;
        Controls.IsHitTestVisible = false;
        Root.Cursor = new Cursor(StandardCursorType.None);
    }

    MainViewModel? Main => TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;

    void OnVizTapped(object? sender, TappedEventArgs e) { _vm?.CycleFullVizModeCommand.Execute(null); Wake(); }

    void OnVizDoubleTapped(object? sender, TappedEventArgs e)
    {
        // The first click of the double-click already changed the mode: undo that, then go full screen.
        _vm?.CycleFullVizModeBack();
        Main?.ToggleVisualizerFullScreen();
    }

    void OnFullScreenClick(object? sender, RoutedEventArgs e) => Main?.ToggleVisualizerFullScreen();
    void OnCloseClick(object? sender, RoutedEventArgs e) => Main?.CloseVisualizer();
}
