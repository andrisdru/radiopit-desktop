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

    void OnSpectrumTapped(object? sender, TappedEventArgs e) => OnInfoTapped(sender, e);
}
