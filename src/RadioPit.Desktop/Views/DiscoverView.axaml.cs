using Avalonia.Controls;
using Avalonia.Interactivity;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class DiscoverView : UserControl
{
    public DiscoverView() => InitializeComponent();

    void ClearFilters(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DiscoverViewModel vm) return;
        vm.Tag = null; vm.Country = null; vm.LosslessOnly = false; vm.Query = "";
    }
}
