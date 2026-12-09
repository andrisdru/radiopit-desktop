using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace RadioPit.Desktop.Controls;

public interface ISpectrumSource { float[]? GetBars(); }

/// <summary>
/// Spectrum visualizer with the brand gradient, ~40 fps while attached and visible.
/// Modes: bars (with falling peaks), mirror, line (filled curve), circle (radial bars).
/// </summary>
public class SpectrumView : Control
{
    public static readonly StyledProperty<ISpectrumSource?> SourceProperty = AvaloniaProperty.Register<SpectrumView, ISpectrumSource?>(nameof(Source));
    public static readonly StyledProperty<int> BarsProperty = AvaloniaProperty.Register<SpectrumView, int>(nameof(Bars), 40);
    public static readonly StyledProperty<bool> MirrorProperty = AvaloniaProperty.Register<SpectrumView, bool>(nameof(Mirror));
    public static readonly StyledProperty<string> ModeProperty = AvaloniaProperty.Register<SpectrumView, string>(nameof(Mode), "bars");
    public static readonly StyledProperty<double> InnerRadiusProperty = AvaloniaProperty.Register<SpectrumView, double>(nameof(InnerRadius), 0.55);
    public ISpectrumSource? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public int Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public bool Mirror { get => GetValue(MirrorProperty); set => SetValue(MirrorProperty, value); }
    /// <summary>bars | mirror | line | circle. Anything else draws nothing.</summary>
    public string Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    /// <summary>Circle mode: where the bars start, as a fraction of the half-size.</summary>
    public double InnerRadius { get => GetValue(InnerRadiusProperty); set => SetValue(InnerRadiusProperty, value); }

    readonly DispatcherTimer _timer;
    float[] _shown = [], _peaks = [];
    static readonly GradientStops Stops = [new GradientStop(Color.Parse("#7C3AED"), 0), new GradientStop(Color.Parse("#EC4899"), 0.6), new GradientStop(Color.Parse("#F97316"), 1)];
    static readonly IBrush Brush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = Stops,
    };
    static readonly IBrush Fill = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = [new GradientStop(Color.Parse("#807C3AED"), 0), new GradientStop(Color.Parse("#80EC4899"), 0.6), new GradientStop(Color.Parse("#80F97316"), 1)],
    };
    static readonly IPen LinePen = new Pen(new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = Stops,
    }, 2.5, lineJoin: PenLineJoin.Round);
    static readonly IBrush PeakBrush = new SolidColorBrush(Color.Parse("#F4F2FA"), 0.85);

    public SpectrumView()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Render, (_, _) => Tick());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _timer.Stop(); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModeProperty) InvalidateVisual();
    }

    void Tick()
    {
        if (!IsEffectivelyVisible) return;
        var src = Source?.GetBars();
        var n = Bars;
        if (_shown.Length != n) { _shown = new float[n]; _peaks = new float[n]; }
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
            var np = nv >= _peaks[i] ? nv : Math.Max(0, _peaks[i] - 0.012f);
            if (Math.Abs(np - _peaks[i]) > 0.002f) changed = true;
            _peaks[i] = np;
        }
        if (changed) InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        // Transparent fill so the whole area takes clicks.
        ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var n = _shown.Length;
        if (n == 0) return;
        switch (Mode)
        {
            case "line": RenderLine(ctx); break;
            case "circle": RenderCircle(ctx); break;
            case "mirror": RenderBars(ctx, mirror: true, peaks: false); break;
            case "bars": RenderBars(ctx, Mirror, peaks: !Mirror && Bounds.Height >= 60); break;
        }
    }

    void RenderBars(DrawingContext ctx, bool mirror, bool peaks)
    {
        var n = _shown.Length;
        var w = Bounds.Width; var h = Bounds.Height;
        var slot = w / n; var bw = Math.Max(1.5, slot * 0.62);
        var r = Math.Min(bw / 2, 3);
        for (var i = 0; i < n; i++)
        {
            var bh = Math.Max(2, _shown[i] * h);
            var x = i * slot + (slot - bw) / 2;
            var rect = mirror ? new Rect(x, (h - bh) / 2, bw, bh) : new Rect(x, h - bh, bw, bh);
            ctx.DrawRectangle(Brush, null, new RoundedRect(rect, r));
            if (peaks && _peaks[i] > 0.02f)
                ctx.DrawRectangle(PeakBrush, null, new RoundedRect(new Rect(x, Math.Max(0, h - _peaks[i] * h - 5), bw, 2.5), 1));
        }
    }

    void RenderLine(DrawingContext ctx)
    {
        var n = _shown.Length;
        var w = Bounds.Width; var h = Bounds.Height;
        Point P(int i) => new(n == 1 ? w / 2 : i * w / (n - 1), h - 3 - _shown[i] * (h - 6));
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var lc = line.Open())
        using (var ac = area.Open())
        {
            lc.BeginFigure(P(0), false);
            ac.BeginFigure(new Point(0, h), true);
            ac.LineTo(P(0));
            for (var i = 1; i < n; i++)
            {
                // Smooth curve: control points halfway between neighbours.
                var p0 = P(i - 1); var p1 = P(i);
                var mx = (p0.X + p1.X) / 2;
                lc.CubicBezierTo(new Point(mx, p0.Y), new Point(mx, p1.Y), p1);
                ac.CubicBezierTo(new Point(mx, p0.Y), new Point(mx, p1.Y), p1);
            }
            ac.LineTo(new Point(w, h));
            lc.EndFigure(false);
            ac.EndFigure(true);
        }
        ctx.DrawGeometry(Fill, null, area);
        ctx.DrawGeometry(null, LinePen, line);
    }

    void RenderCircle(DrawingContext ctx)
    {
        var n = _shown.Length;
        var c = Bounds.Center;
        var half = Math.Min(Bounds.Width, Bounds.Height) / 2;
        var r0 = half * InnerRadius;
        var len = half - r0 - 4;
        var bw = Math.Max(2, 2 * Math.PI * r0 / n * 0.55);
        for (var i = 0; i < n; i++)
        {
            // Mirror left/right so lows sit at the top and the ring is symmetric.
            var k = i < n / 2 ? i : n - 1 - i;
            var v = _shown[Math.Min(n - 1, k * 2)];
            var a = -Math.PI / 2 + 2 * Math.PI * i / n;
            var l = Math.Max(2, v * len);
            using (ctx.PushTransform(Matrix.CreateTranslation(0, -r0 - l) * Matrix.CreateRotation(a + Math.PI / 2) * Matrix.CreateTranslation(c.X, c.Y)))
                ctx.DrawRectangle(Brush, null, new RoundedRect(new Rect(-bw / 2, 0, bw, l), bw / 2));
        }
    }
}
