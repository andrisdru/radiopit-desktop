using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Interactivity;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class DialogView : UserControl
{
    public DialogView() => InitializeComponent();

    async void CopyKey(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is KeyDialogViewModel k && TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            await cb.SetTextAsync(k.Key);
    }
}
