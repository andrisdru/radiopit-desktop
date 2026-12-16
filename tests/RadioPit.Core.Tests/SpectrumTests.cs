using System.Runtime.InteropServices;
using RadioPit.Audio;
using Xunit;

namespace RadioPit.Core.Tests;

public class SpectrumTests
{
    const double Frame = 1.0 / 60;

    static float[] Const(int n, float v) => Enumerable.Repeat(v, n).ToArray();

    [Fact]
    public void Smoother_rises_fast_and_falls_slowly()
    {
        var s = new SpectrumSmoother(4);
        var full = Const(4, 1f);
        for (var i = 0; i < 6; i++) s.Step(full, Frame); // ~100 ms
        Assert.True(s.Levels[0] > 0.9f, $"rise too slow: {s.Levels[0]}");

        var rest = s.Levels[0];
        for (var i = 0; i < 6; i++) s.Step(Const(4, 0f), Frame); // ~100 ms down
        Assert.True(s.Levels[0] < rest, "must fall");
        Assert.True(s.Levels[0] > 0.4f, $"fall too fast: {s.Levels[0]}"); // tau 0.18 s → still ~0.57 after 0.1 s
    }

    [Fact]
    public void Smoother_result_does_not_depend_on_the_frame_rate()
    {
        var a = new SpectrumSmoother(1); var b = new SpectrumSmoother(1);
        var step = new[] { 1f };
        for (var i = 0; i < 6; i++) a.Step(step, 1.0 / 60);   // 100 ms at 60 fps
        for (var i = 0; i < 12; i++) b.Step(step, 1.0 / 120); // 100 ms at 120 fps
        Assert.Equal(a.Levels[0], b.Levels[0], 3);
    }

    [Fact]
    public void Peak_caps_stick_to_the_bar_then_fall_with_gravity_and_never_below_it()
    {
        var s = new SpectrumSmoother(1);
        for (var i = 0; i < 30; i++) s.Step([1f], Frame);
        Assert.Equal(s.Levels[0], s.Peaks[0], 3);

        var prevGap = 0f;
        for (var i = 0; i < 20; i++)
        {
            s.Step([0f], Frame);
            Assert.True(s.Peaks[0] >= s.Levels[0]);
            var gap = s.Peaks[0] - s.Levels[0];
            if (i > 3) Assert.True(gap >= 0 && gap >= prevGap - 0.2f);
            prevGap = gap;
        }
        Assert.True(s.Peaks[0] < 1f, "cap must have started to fall");
    }

    [Fact]
    public void A_long_stall_is_clamped_instead_of_jumping()
    {
        var s = new SpectrumSmoother(1);
        s.Step([1f], 5.0); // as if the window was frozen for 5 s
        Assert.InRange(s.Levels[0], 0.9f, 1f); // clamped to MaxDt, still a normal fast rise
        s.Step([0f], 5.0);
        Assert.True(s.Levels[0] > 0.3f, "fall must also be clamped to MaxDt");
    }

    [Fact]
    public void Silence_settles_to_exactly_zero_and_reports_no_change()
    {
        var s = new SpectrumSmoother(3);
        s.Step(Const(3, 0.8f), Frame);
        var changed = true;
        for (var i = 0; i < 600 && changed; i++) changed = s.Step(Const(3, 0f), Frame);
        Assert.False(changed, "should come to rest within 10 s");
        Assert.All(s.Levels, v => Assert.Equal(0f, v));
        Assert.All(s.Peaks, v => Assert.Equal(0f, v));
    }

    static SampleTap Sine(double hz, int rate = 48000, int frames = 4096, double amp = 0.5)
    {
        var tap = new SampleTap { SampleRate = rate };
        var fmt = new PcmFormat(rate, 1, SampleKind.Float32, 32);
        var data = new float[frames];
        for (var i = 0; i < frames; i++) data[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / rate));
        tap.Push(MemoryMarshal.AsBytes(data.AsSpan()), fmt);
        return tap;
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(8000)]
    public void Analyzer_puts_a_tone_in_the_band_that_contains_it(int hz)
    {
        var an = new SpectrumAnalyzer(64);
        var levels = an.Compute(Sine(hz));
        var loudest = Array.IndexOf(levels, levels.Max());
        double fMin = 60, fMax = 14000;
        var expected = Math.Log(hz / fMin) / Math.Log(fMax / fMin) * 64;
        Assert.InRange(loudest, expected - 2, expected + 2);
        Assert.True(levels[loudest] > 0.5f, $"a 0.5-amplitude tone should be clearly visible, got {levels[loudest]}");
    }

    [Fact]
    public void Analyzer_levels_are_in_range_and_silence_is_flat()
    {
        var an = new SpectrumAnalyzer(64);
        var silence = an.Compute(new SampleTap());
        Assert.All(silence, v => Assert.Equal(0f, v));
        var loud = an.Compute(Sine(440, amp: 1.0));
        Assert.All(loud, v => Assert.InRange(v, 0f, 1f));
    }

    [Fact]
    public void Analyzer_has_no_repeated_flat_runs_in_the_low_bands()
    {
        // 60 Hz sits at bin 2.5: bands narrower than a bin must interpolate, not repeat one value.
        var an = new SpectrumAnalyzer(64);
        var levels = an.Compute(Sine(80));
        var distinct = levels.Take(12).Select(v => Math.Round(v, 4)).Distinct().Count();
        Assert.True(distinct >= 8, $"low bands look blocky ({distinct} distinct values of 12)");
    }

    [Fact]
    public void Engine_updates_once_per_frame_no_matter_how_many_views_ask()
    {
        var e = new SpectrumEngine();
        var tap = Sine(440);
        e.Update(tap, true, 10.000);
        var v1 = e.Version; var level = e.Levels.Max();
        e.Update(tap, true, 10.001); // second view, same frame
        e.Update(tap, true, 10.002); // third view
        Assert.Equal(v1, e.Version);
        Assert.Equal(level, e.Levels.Max());
        e.Update(tap, true, 10.017); // next frame
        Assert.True(e.Version > v1);
    }

    [Fact]
    public void Engine_goes_inactive_after_playback_stops()
    {
        var e = new SpectrumEngine();
        var tap = Sine(440);
        var t = 1.0;
        for (var i = 0; i < 20; i++) { e.Update(tap, true, t); t += Frame; }
        Assert.True(e.Active);
        Assert.Contains(e.Wave, w => Math.Abs(w) > 0.1f);

        for (var i = 0; i < 900 && e.Active; i++) { e.Update(null, false, t); t += Frame; }
        Assert.False(e.Active);
        Assert.All(e.Levels, v => Assert.Equal(0f, v));
        Assert.All(e.Wave, w => Assert.Equal(0f, w));
        var version = e.Version;
        e.Update(null, false, t + 1);
        Assert.Equal(version, e.Version); // idle: nothing to repaint
    }
}
