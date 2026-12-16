using Avalonia.Controls;
using Avalonia.Input;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class NowPlayingView : UserControl
{
    public NowPlayingView() => InitializeComponent();

    void OnVizTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is PlayerViewModel p) p.CycleVizModeCommand.Execute(null);
    }

    void OnVizDoubleTapped(object? sender, TappedEventArgs e)
    {
        // The first click of the double-click already changed the mode: undo that, then open the full-screen visualizer.
        if (DataContext is PlayerViewModel p) p.CycleVizModeBack();
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel m) m.OpenVisualizerCommand.Execute(null);
    }
}
