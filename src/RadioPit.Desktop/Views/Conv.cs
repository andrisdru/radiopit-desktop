using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public static class Conv
{
    public static readonly IValueConverter PageIs = new FuncValueConverter<Page, string, bool>((p, s) => p.ToString() == s);
    public static readonly IValueConverter ConnectedBrush = new FuncValueConverter<bool, IBrush>(b => b ? Brushes.LimeGreen : Brushes.Orange);
    public static readonly IValueConverter ShareHeader = new FuncValueConverter<bool, string>(p => p ? "Stop sharing" : "Share publicly");
    public static readonly IValueConverter FirstLetter = new FuncValueConverter<string?, string>(s => string.IsNullOrWhiteSpace(s) ? "" : s.Trim()[..1].ToUpperInvariant());
}

public static class Conv2
{
    public static readonly IValueConverter ErrorBrush = new FuncValueConverter<bool, IBrush?>(e => e ? new SolidColorBrush(Color.Parse("#EF4444")) : null);
    public static readonly IValueConverter AccentIf = new FuncValueConverter<bool, object?>(b => b ? new SolidColorBrush(Color.Parse("#EC4899")) : Avalonia.AvaloniaProperty.UnsetValue);
    public static readonly IValueConverter VolumeTip = new FuncValueConverter<bool, string>(b => b ? "Volume" : "Volume is fixed in bit-perfect mode — use your amplifier or DAC");
}

public static class Conv3
{
    public static readonly IValueConverter TargetBorder = new FuncValueConverter<bool, IBrush?>(b => b ? new SolidColorBrush(Color.Parse("#EC4899")) : null);
}
