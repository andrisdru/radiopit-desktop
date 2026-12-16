using Avalonia.Controls;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class DiscoverView : UserControl
{
    public DiscoverView() => InitializeComponent();

    /// <summary>Endless scrolling: ask for the next page when the end of the list is close (the "Load more" button stays as a fallback).</summary>
    void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || DataContext is not DiscoverViewModel vm) return;
        if (sv.Extent.Height <= 0 || sv.Extent.Height - sv.Offset.Y - sv.Viewport.Height > 500) return;
        if (vm.LoadMoreCommand.CanExecute(null)) vm.LoadMoreCommand.Execute(null);
    }
}
