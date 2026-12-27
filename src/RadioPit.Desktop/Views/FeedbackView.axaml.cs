using Avalonia.Controls;
using Avalonia.Threading;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class FeedbackView : UserControl
{
    public FeedbackView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is FeedbackViewModel vm)
                vm.FocusText = () => Dispatcher.UIThread.Post(() => message.Focus(), DispatcherPriority.Loaded);
        };
    }
}
