using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using RadioPit.Audio;

namespace RadioPit.Desktop.Controls;

public interface ISpectrumSource
{
    /// <summary>The shared spectrum, advanced to now (cheap to call from every view in the same frame). Null when there is none.</summary>
    SpectrumEngine? GetFrame();
}

/// <summary>
/// Spectrum visualizer with the brand gradient, drawn once per display frame while it has something to animate
/// (and not at all while idle). The audio side — FFT, smoothing, peak caps — lives in <see cref="SpectrumEngine"/>
/// and is shared by every view; this control only resamples it to its own bar count and draws.
/// Modes: bars (with falling peaks), mirror, line (filled curve), circle (radial bars), wave (oscilloscope).
/// </summary>
public class SpectrumView : Control
{
    public static readonly StyledProperty<ISpectrumSource?> SourceProperty = AvaloniaProperty.Register<SpectrumView, ISpectrumSource?>(nameof(Source));
    public static readonly StyledProperty<int> BarsProperty = AvaloniaProperty.Register<SpectrumView, int>(nameof(Bars), 40);
    public static readonly StyledProperty<bool> AdaptiveProperty = AvaloniaProperty.Register<SpectrumView, bool>(nameof(Adaptive));
    public static readonly StyledProperty<bool> MirrorProperty = AvaloniaProperty.Register<SpectrumView, bool>(nameof(Mirror));
    public static readonly StyledProperty<bool> RotateProperty = AvaloniaProperty.Register<SpectrumView, bool>(nameof(Rotate));
    public static readonly StyledProperty<string> ModeProperty = AvaloniaProperty.Register<SpectrumView, string>(nameof(Mode), "bars");
    public static readonly StyledProperty<double> InnerRadiusProperty = AvaloniaProperty.Register<SpectrumView, double>(nameof(InnerRadius), 0.55);
    public ISpectrumSource? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public int Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    /// <summary>Pick the bar count from the mode and the control's width (like the web's full-screen view) instead of <see cref="Bars"/>.</summary>
    public bool Adaptive { get => GetValue(AdaptiveProperty); set => SetValue(AdaptiveProperty, value); }
    public bool Mirror { get => GetValue(MirrorProperty); set => SetValue(MirrorProperty, value); }
    /// <summary>Circle mode: turn slowly, like the web's.</summary>
    public bool Rotate { get => GetValue(RotateProperty); set => SetValue(RotateProperty, value); }
    /// <summary>bars | mirror | line | circle | wave. Anything else draws nothing.</summary>
    public string Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    /// <summary>Circle mode: where the bars start, as a fraction of the half-size.</summary>
    public double InnerRadius { get => GetValue(InnerRadiusProperty); set => SetValue(InnerRadiusProperty, value); }

    readonly DispatcherTimer _idleWatch;
    bool _running;
    long _seen = -1;
    double _lastFrame = double.NaN, _angle;
    float[] _shown = [], _peaks = [], _wave = [];
    float _waveEnv = 0.3f;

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
    static readonly IPen WavePen = new Pen(new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = Stops,
    }, 2.5, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
    static readonly IPen WaveGhostPen = new Pen(new SolidColorBrush(Color.Parse("#EC4899"), 0.22), 6, lineJoin: PenLineJoin.Round);
    static readonly IBrush PeakBrush = new SolidColorBrush(Color.Parse("#F4F2FA"), 0.85);

    public SpectrumView()
    {
        // While idle (nothing playing, bars at rest) there is no per-frame work at all; this wakes the loop up.
        _idleWatch = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => { if (!_running) Kick(); });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _idleWatch.Start(); Kick(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _idleWatch.Stop(); _running = false; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModeProperty || change.Property == BarsProperty || change.Property == AdaptiveProperty) { _seen = -1; InvalidateVisual(); }
        if (change.Property == SourceProperty) Kick();
    }

    /// <summary>Start the frame loop if it is not running and there is something to show.</summary>
    void Kick()
    {
        if (_running || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } top) return;
        if (Source?.GetFrame() is not { Active: true }) return;
        _running = true;
        _lastFrame = double.NaN;
        top.RequestAnimationFrame(OnFrame);
    }

    void OnFrame(TimeSpan _)
    {
        if (!_running) return;
        if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } top) { _running = false; return; }
        var frame = Source?.GetFrame();
        if (frame is null || !frame.Active) { Sync(frame); InvalidateVisual(); _running = false; return; }
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var dt = double.IsNaN(_lastFrame) ? 0 : Math.Min(0.1, now - _lastFrame);
        _lastFrame = now;
        if (Rotate) _angle = (_angle + 0.18 * dt) % (2 * Math.PI);
        if (frame.Version != _seen || Rotate) { Sync(frame); InvalidateVisual(); }
        top.RequestAnimationFrame(OnFrame);
    }

    int EffectiveBars()
    {
        var n = Adaptive ? Mode switch
        {
            "circle" => 80,
            "line" => 48,
            _ => (int)Math.Clamp(Bounds.Width / 10, 16, 64),
        } : Bars;
        return Math.Max(2, n);
    }

    /// <summary>Copy the shared frame into this view's own bar count.</summary>
    void Sync(SpectrumEngine? f)
    {
        if (f is null) { _seen = -1; Array.Clear(_shown); Array.Clear(_peaks); return; }
        _seen = f.Version;
        var n = EffectiveBars();
        if (Mode == "circle") n = Math.Max(1, n / 2); // the ring is mirrored left/right, so half as many distinct bars
        if (_shown.Length != n) { _shown = new float[n]; _peaks = new float[n]; }
        Resample(f.Levels, _shown);
        Resample(f.Peaks, _peaks);
        if (Mode == "wave")
        {
            if (_wave.Length != f.Wave.Length) _wave = new float[f.Wave.Length];
            var peak = 0f;
            for (var i = 0; i < _wave.Length; i++)
            {
                var v = f.Wave[i];
                _wave[i] = _wave[i] * 0.35f + v * 0.65f; // a touch of smoothing: no flicker, no lag
                peak = Math.Max(peak, Math.Abs(_wave[i]));
            }
            // Slow auto-gain so a quiet track still draws a readable line.
            _waveEnv = peak > _waveEnv ? peak : _waveEnv * 0.995f + peak * 0.005f;
        }
    }

    /// <summary>Average when there are fewer bars than bands, linear interpolation when there are more.</summary>
    internal static void Resample(float[] src, float[] dst)
    {
        var n = dst.Length; var len = src.Length;
        if (len == 0) { Array.Clear(dst); return; }
        for (var i = 0; i < n; i++)
        {
            double a = (double)i * len / n, b = (double)(i + 1) * len / n;
            if (b - a >= 1)
            {
                double sum = 0, tot = 0;
                for (var k = (int)a; k < Math.Min(len, (int)Math.Ceiling(b)); k++)
                {
                    var w = Math.Min(b, k + 1) - Math.Max(a, k);
                    if (w <= 0) continue;
                    sum += src[k] * w; tot += w;
                }
                dst[i] = tot > 0 ? (float)(sum / tot) : 0;
            }
            else
            {
                var c = (a + b) / 2 - 0.5;
                var lo = Math.Clamp((int)Math.Floor(c), 0, len - 1); var hi = Math.Min(len - 1, lo + 1);
                var fr = (float)Math.Clamp(c - lo, 0, 1);
                dst[i] = src[lo] * (1 - fr) + src[hi] * fr;
            }
        }
    }

    public override void Render(DrawingContext ctx)
    {
        // Transparent fill so the whole area takes clicks.
        ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (_shown.Length == 0) return;
        switch (Mode)
        {
            case "line": RenderLine(ctx); break;
            case "circle": RenderCircle(ctx); break;
            case "wave": RenderWave(ctx); break;
            case "mirror": RenderBars(ctx, mirror: true, peaks: Bounds.Height >= 60); break;
            case "bars": RenderBars(ctx, Mirror, peaks: Bounds.Height >= 60); break;
        }
    }

    void RenderBars(DrawingContext ctx, bool mirror, bool peaks)
    {
        var n = _shown.Length;
        var w = Bounds.Width; var h = Bounds.Height;
        var slot = w / n; var bw = Math.Max(1.5, slot * 0.7);
        var r = Math.Min(bw / 2, 3);
        var capH = Math.Clamp(h / 90, 2.5, 4);
        for (var i = 0; i < n; i++)
        {
            var bh = Math.Max(2, _shown[i] * (mirror ? h - 2 * capH - 2 : h - capH - 2));
            var x = i * slot + (slot - bw) / 2;
            var rect = mirror ? new Rect(x, (h - bh) / 2, bw, bh) : new Rect(x, h - bh, bw, bh);
            ctx.DrawRectangle(Brush, null, new RoundedRect(rect, r));
            if (!peaks || _peaks[i] <= 0.02f) continue;
            var ph = Math.Max(2, _peaks[i] * (mirror ? h - 2 * capH - 2 : h - capH - 2));
            if (mirror)
            {
                ctx.DrawRectangle(PeakBrush, null, new RoundedRect(new Rect(x, (h - ph) / 2 - capH - 1, bw, capH), 1));
                ctx.DrawRectangle(PeakBrush, null, new RoundedRect(new Rect(x, (h + ph) / 2 + 1, bw, capH), 1));
            }
            else
                ctx.DrawRectangle(PeakBrush, null, new RoundedRect(new Rect(x, Math.Max(0, h - ph - capH - 1), bw, capH), 1));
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
        var half = _shown.Length; var n = half * 2;
        // Our own middle. Bounds.Center is in the parent's coordinates, so it moves the ring by the control's margin.
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var size = Math.Min(Bounds.Width, Bounds.Height) / 2;
        var r0 = size * InnerRadius;
        var len = size - r0 - 4;
        var bw = Math.Max(2, 2 * Math.PI * r0 / n * 0.55);
        for (var i = 0; i < n; i++)
        {
            // Mirror left/right so lows sit at the top and the ring is symmetric.
            var k = i < half ? i : n - 1 - i;
            var v = _shown[k];
            var a = -Math.PI / 2 + 2 * Math.PI * i / n + _angle;
            var l = Math.Max(2, v * len);
            using (ctx.PushTransform(Matrix.CreateTranslation(0, -r0 - l) * Matrix.CreateRotation(a + Math.PI / 2) * Matrix.CreateTranslation(c.X, c.Y)))
                ctx.DrawRectangle(Brush, null, new RoundedRect(new Rect(-bw / 2, 0, bw, l), bw / 2));
        }
    }

    void RenderWave(DrawingContext ctx)
    {
        var n = _wave.Length;
        if (n < 2) return;
        var w = Bounds.Width; var h = Bounds.Height;
        var gain = Math.Min(8f, 0.9f / Math.Max(_waveEnv, 0.12f)); // never boost silence into noise
        Point P(int i) => new(i * w / (n - 1), h / 2 - Math.Clamp(_wave[i] * gain, -1, 1) * h * 0.42);
        var g = new StreamGeometry();
        using (var gc = g.Open())
        {
            gc.BeginFigure(P(0), false);
            for (var i = 1; i < n; i++) gc.LineTo(P(i));
            gc.EndFigure(false);
        }
        ctx.DrawGeometry(null, WaveGhostPen, g);
        ctx.DrawGeometry(null, WavePen, g);
    }
}
