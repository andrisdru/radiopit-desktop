using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace RadioPit.Desktop.Controls;

public interface ISpectrumSource { float[]? GetBars(); }

/// <summary>Rounded spectrum bars with the brand gradient, ~40 fps while attached and visible.</summary>
public class SpectrumView : Control
{
    public static readonly StyledProperty<ISpectrumSource?> SourceProperty = AvaloniaProperty.Register<SpectrumView, ISpectrumSource?>(nameof(Source));
    public static readonly StyledProperty<int> BarsProperty = AvaloniaProperty.Register<SpectrumView, int>(nameof(Bars), 40);
    public static readonly StyledProperty<bool> MirrorProperty = AvaloniaProperty.Register<SpectrumView, bool>(nameof(Mirror));
    public ISpectrumSource? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public int Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public bool Mirror { get => GetValue(MirrorProperty); set => SetValue(MirrorProperty, value); }

    readonly DispatcherTimer _timer;
    float[] _shown = [];
    static readonly IBrush Brush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#7C3AED"), 0), new GradientStop(Color.Parse("#EC4899"), 0.6), new GradientStop(Color.Parse("#F97316"), 1) },
    };

    public SpectrumView()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Render, (_, _) => Tick());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _timer.Stop(); }

    void Tick()
    {
        if (!IsEffectivelyVisible) return;
        var src = Source?.GetBars();
        var n = Bars;
        if (_shown.Length != n) _shown = new float[n];
        var changed = false;
        for (var i = 0; i < n; i++)
        {
            float target = 0;
            if (src is { Length: > 0 })
            {
                var a = i * src.Length / n; var b = Math.Max(a + 1, (i + 1) * src.Length / n);
                for (var k = a; k < b && k < src.Length; k++) target = Math.Max(target, src[k]);
            }
            var nv = target > _shown[i] ? target : _shown[i] * 0.88f;
            if (Math.Abs(nv - _shown[i]) > 0.002f) changed = true;
            _shown[i] = nv;
        }
        if (changed) InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        var n = _shown.Length;
        if (n == 0) return;
        var w = Bounds.Width; var h = Bounds.Height;
        var slot = w / n; var bw = Math.Max(1.5, slot * 0.62);
        var r = Math.Min(bw / 2, 3);
        for (var i = 0; i < n; i++)
        {
            var bh = Math.Max(2, _shown[i] * h);
            var x = i * slot + (slot - bw) / 2;
            var rect = Mirror ? new Rect(x, (h - bh) / 2, bw, bh) : new Rect(x, h - bh, bw, bh);
            ctx.DrawRectangle(Brush, null, new RoundedRect(rect, r));
        }
    }
}
