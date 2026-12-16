namespace RadioPit.Audio;

/// <summary>
/// Turns raw per-band targets into what is drawn: a fast rise, a slower fall and falling peak caps,
/// all driven by elapsed time so the look does not depend on how often it is called (same constants
/// as the Android app's SpectrumSmoother; the caps fall with gravity like the web's full-screen bars).
/// </summary>
public sealed class SpectrumSmoother(int bands)
{
    public const double RiseTau = 0.035, FallTau = 0.18, Gravity = 1.6, MaxDt = 0.1;
    const float SnapToZero = 0.008f;
    readonly float[] _vel = new float[bands];
    public float[] Levels { get; } = new float[bands];
    public float[] Peaks { get; } = new float[bands];

    /// <summary>Moves one step of <paramref name="dt"/> seconds toward <paramref name="target"/>. True when anything visibly changed.</summary>
    public bool Step(ReadOnlySpan<float> target, double dt)
    {
        dt = Math.Clamp(dt, 0, MaxDt);
        var kRise = (float)(1 - Math.Exp(-dt / RiseTau));
        var kFall = (float)(1 - Math.Exp(-dt / FallTau));
        var changed = false;
        for (var i = 0; i < Levels.Length; i++)
        {
            var t = i < target.Length ? Math.Clamp(target[i], 0f, 1f) : 0f;
            var cur = Levels[i];
            var nv = cur + (t - cur) * (t > cur ? kRise : kFall);
            // Below ~1 px of a tall bar: snap to rest, or the fall would crawl on forever (and never report "done").
            if (t == 0 && nv < SnapToZero) nv = 0;
            if (Math.Abs(nv - cur) > 0.0005f) changed = true;
            Levels[i] = nv;

            var peak = Peaks[i];
            float np;
            if (nv >= peak) { np = nv; _vel[i] = 0; }
            else
            {
                _vel[i] += (float)(Gravity * dt);
                np = Math.Max(nv, peak - _vel[i] * (float)dt);
            }
            if (Math.Abs(np - peak) > 0.0005f) changed = true;
            Peaks[i] = np;
        }
        return changed;
    }
}

/// <summary>
/// One spectrum for the whole window. Every visualizer view asks for the current frame; the FFT and the
/// smoothing run once per frame no matter how many views are on screen (several used to advance one
/// shared state, so the picture jumped).
/// </summary>
public sealed class SpectrumEngine
{
    public const int Bands = 64, WaveLength = 512;
    readonly SpectrumAnalyzer _analyzer = new(Bands);
    readonly SpectrumSmoother _smoother = new(Bands);
    readonly float[] _zeros = new float[Bands];
    double _last = double.NaN;

    public float[] Levels => _smoother.Levels;
    public float[] Peaks => _smoother.Peaks;
    /// <summary>Latest waveform, -1..1, <see cref="WaveLength"/> samples. Flat when nothing plays.</summary>
    public float[] Wave { get; } = new float[WaveLength];
    /// <summary>Bumped whenever the picture changed — views repaint only then.</summary>
    public long Version { get; private set; }
    /// <summary>True while audio is analysed or bars are still settling; false = nothing left to animate.</summary>
    public bool Active { get; private set; }

    /// <summary>
    /// Advances to <paramref name="nowSeconds"/>. A second call within the same frame (a few ms) is a no-op.
    /// <paramref name="tap"/> is null, or <paramref name="live"/> false, when nothing is playing here: the bars fall.
    /// </summary>
    public void Update(SampleTap? tap, bool live, double nowSeconds)
    {
        var dt = double.IsNaN(_last) ? 1.0 / 60 : nowSeconds - _last;
        if (!double.IsNaN(_last) && dt < 0.004) return;
        _last = nowSeconds;

        var analysing = live && tap is not null;
        ReadOnlySpan<float> target = _zeros;
        if (analysing)
        {
            target = _analyzer.Compute(tap!);
            var s = _analyzer.Samples;
            var stride = Math.Max(1, s.Length / WaveLength);
            for (var i = 0; i < WaveLength; i++) Wave[i] = s[Math.Min(s.Length - 1, i * stride)];
        }
        else if (Active) Array.Clear(Wave);

        var moved = _smoother.Step(target, dt);
        Active = analysing || moved;
        if (analysing || moved) Version++;
    }
}
