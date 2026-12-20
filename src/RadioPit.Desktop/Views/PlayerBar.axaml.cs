using Avalonia.Controls;
using Avalonia.Input;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class PlayerBar : UserControl
{
    public PlayerBar() => InitializeComponent();

    void OnInfoTapped(object? sender, TappedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel vm) vm.ToggleNowPlayingCommand.Execute(null);
    }

    // Click changes the visualizer, like the web; double-click opens the full-screen one (same as Now Playing).
    void OnSpectrumTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is PlayerViewModel p) p.CycleVizModeCommand.Execute(null);
    }

    void OnSpectrumDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is PlayerViewModel p) p.CycleVizModeBack(); // undo the second click's change
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel m) m.OpenVisualizerCommand.Execute(null);
    }
}
