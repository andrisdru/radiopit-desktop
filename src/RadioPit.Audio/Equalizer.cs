namespace RadioPit.Audio;

/// <summary>10-band peaking EQ (RBJ biquads), float interleaved, normal mode only. Never used in bit-perfect.</summary>
public sealed class GraphicEqualizer
{
    public static readonly int[] BandsHz = [60, 170, 310, 600, 1000, 3000, 6000, 12000, 14000, 16000];
    readonly int _rate, _channels;
    double[] _gains = new double[10];
    bool _on;
    Biquad[,]? _filters; // [band, channel]
    float _preamp = 1f;

    public GraphicEqualizer(int sampleRate, int channels) { _rate = sampleRate; _channels = channels; }

    public void Set(bool on, double[] gains)
    {
        _on = on && gains.Any(g => Math.Abs(g) > 0.05);
        _gains = gains.Select(g => Math.Clamp(g, -12, 12)).ToArray();
        if (!_on) { _filters = null; return; }
        var f = new Biquad[10, _channels];
        for (var b = 0; b < 10; b++)
            for (var c = 0; c < _channels; c++)
                f[b, c] = Biquad.Peaking(_rate, Math.Min(BandsHz[b], _rate * 0.45), 1.1, _gains[b]);
        var maxBoost = _gains.Max();
        _preamp = maxBoost > 0 ? (float)Math.Pow(10, -maxBoost / 20 * 0.7) : 1f;
        _filters = f;
    }

    public void Process(Span<float> interleaved)
    {
        var f = _filters;
        if (f is null) return;
        var frames = interleaved.Length / _channels;
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < _channels; c++)
            {
                double x = interleaved[i * _channels + c] * _preamp;
                for (var b = 0; b < 10; b++) x = f[b, c].Process(x);
                interleaved[i * _channels + c] = (float)x;
            }
    }

    sealed class Biquad
    {
        double _b0, _b1, _b2, _a1, _a2, _z1, _z2;
        public static Biquad Peaking(double fs, double f0, double q, double gainDb)
        {
            var a = Math.Pow(10, gainDb / 40);
            var w = 2 * Math.PI * f0 / fs;
            var alpha = Math.Sin(w) / (2 * q);
            var cos = Math.Cos(w);
            var a0 = 1 + alpha / a;
            return new Biquad
            {
                _b0 = (1 + alpha * a) / a0, _b1 = -2 * cos / a0, _b2 = (1 - alpha * a) / a0,
                _a1 = -2 * cos / a0, _a2 = (1 - alpha / a) / a0,
            };
        }
        public double Process(double x)
        {
            var y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }
}
