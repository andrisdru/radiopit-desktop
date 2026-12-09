using RadioPit.Audio;
using Xunit;

namespace RadioPit.Core.Tests;

public class EqualizerTests
{
    [Fact]
    public void Bands_match_the_web_player() =>
        Assert.Equal([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000], GraphicEqualizer.BandsHz);

    [Fact]
    public void Presets_have_ten_bands_within_range_and_are_recognised()
    {
        Assert.Equal(12, GraphicEqualizer.Presets.Count);
        foreach (var (name, gains) in GraphicEqualizer.Presets)
        {
            Assert.Equal(10, gains.Length);
            Assert.All(gains, g => Assert.InRange(g, -12, 12));
            Assert.Equal(name, GraphicEqualizer.MatchPreset(gains));
        }
        Assert.Null(GraphicEqualizer.MatchPreset([1, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    static double RmsGain(int[] gainsAt, double hz)
    {
        const int rate = 48000;
        var eq = new GraphicEqualizer(rate, 1);
        var gains = new double[10];
        foreach (var b in gainsAt) gains[b] = 12;
        eq.Set(true, gains);
        var buf = new float[rate];
        for (var i = 0; i < buf.Length; i++) buf[i] = (float)(0.1 * Math.Sin(2 * Math.PI * hz * i / rate));
        var before = Rms(buf.AsSpan(rate / 2));
        eq.Process(buf);
        return 20 * Math.Log10(Rms(buf.AsSpan(rate / 2)) / before);
        static double Rms(ReadOnlySpan<float> s) { double a = 0; foreach (var x in s) a += x * x; return Math.Sqrt(a / s.Length); }
    }

    [Fact]
    public void Low_shelf_lifts_deep_bass_more_than_mids() =>
        Assert.True(RmsGain([0], 20) - RmsGain([0], 1000) > 8);

    [Fact]
    public void High_shelf_lifts_top_end_more_than_mids() =>
        Assert.True(RmsGain([9], 20000) - RmsGain([9], 1000) > 8);
}
