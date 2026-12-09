using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Input;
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
                Width = vm.Host.Settings.WindowWidth; Height = vm.Host.Settings.WindowHeight;
            }
        };
        Closing += (_, _) =>
        {
            if (DataContext is MainViewModel vm && WindowState == WindowState.Normal)
            { vm.Host.Settings.WindowWidth = Width; vm.Host.Settings.WindowHeight = Height; vm.Host.SaveSettings(); }
        };
        KeyDown += OnKeyDown;
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (e.Key == Key.Escape)
        {
            if (vm.Dialog is not null) { vm.Dialog.Cancel(); e.Handled = true; }
            else if (vm.ShowNowPlaying) { vm.ShowNowPlaying = false; e.Handled = true; }
        }
        else if (e.Key == Key.Space && vm.Dialog is null && FocusManager?.GetFocusedElement() is not TextBox)
        {
            vm.Player.TogglePlayCommand.Execute(null);
            e.Handled = true;
        }
    }
}
