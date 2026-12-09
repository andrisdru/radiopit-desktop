namespace RadioPit.Audio;

/// <summary>
/// 10-band EQ (RBJ biquads), float interleaved, normal mode only. Never used in bit-perfect.
/// Same bands and filter shapes as the web player (low shelf, 8 peaking, high shelf; Q 1.1), so a
/// SET_EQ from another device (docs ch. 4) sounds the same here.
/// </summary>
public sealed class GraphicEqualizer
{
    public static readonly int[] BandsHz = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    /// <summary>The web player's presets, one gain (dB) per band.</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, double[]>> Presets =
    [
        new("Flat",         [ 0,  0,  0,  0,  0,  0,  0,  0,  0,  0]),
        new("Rock",         [ 4,  3,  2,  0, -1,  0,  1,  3,  4,  4]),
        new("Pop",          [-1, -1,  0,  2,  3,  3,  1,  0, -1, -1]),
        new("Jazz",         [ 3,  2,  1,  2,  0, -1,  0,  1,  2,  3]),
        new("Classical",    [ 3,  3,  2,  1, -1, -1,  0,  2,  3,  3]),
        new("Dance",        [ 4,  5,  3,  0,  1,  2,  3,  2,  1,  0]),
        new("Bass Boost",   [ 6,  5,  4,  2,  0,  0,  0,  0,  0,  0]),
        new("Treble Boost", [ 0,  0,  0,  0,  0,  0,  2,  4,  5,  6]),
        new("Vocal",        [-2, -1,  0,  2,  4,  4,  3,  1,  0, -1]),
        new("Acoustic",     [ 3,  3,  2,  0,  1,  1,  2,  3,  2,  1]),
        new("Electronic",   [ 4,  4,  1,  0, -1,  1,  0,  1,  3,  4]),
        new("Loudness",     [ 5,  4,  0,  0, -1,  0,  0,  1,  4,  5]),
    ];

    /// <summary>Name of the preset these gains match exactly, else null ("Custom").</summary>
    public static string? MatchPreset(IReadOnlyList<double> gains) =>
        Presets.FirstOrDefault(p => p.Value.Select((v, i) => Math.Abs(v - gains[i]) < 0.01).All(x => x)).Key;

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
            {
                var f0 = Math.Min(BandsHz[b], _rate * 0.45);
                f[b, c] = b == 0 ? Biquad.Shelf(_rate, f0, _gains[b], high: false)
                    : b == 9 ? Biquad.Shelf(_rate, f0, _gains[b], high: true)
                    : Biquad.Peaking(_rate, f0, 1.1, _gains[b]);
            }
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
        /// <summary>RBJ shelf with S = 1 (what Web Audio's lowshelf/highshelf use).</summary>
        public static Biquad Shelf(double fs, double f0, double gainDb, bool high)
        {
            var a = Math.Pow(10, gainDb / 40);
            var w = 2 * Math.PI * f0 / fs;
            var cos = Math.Cos(w);
            var alpha = Math.Sin(w) / 2 * Math.Sqrt(2); // S = 1
            var sq = 2 * Math.Sqrt(a) * alpha;
            double b0, b1, b2, a0, a1, a2;
            if (!high)
            {
                b0 = a * ((a + 1) - (a - 1) * cos + sq);
                b1 = 2 * a * ((a - 1) - (a + 1) * cos);
                b2 = a * ((a + 1) - (a - 1) * cos - sq);
                a0 = (a + 1) + (a - 1) * cos + sq;
                a1 = -2 * ((a - 1) + (a + 1) * cos);
                a2 = (a + 1) + (a - 1) * cos - sq;
            }
            else
            {
                b0 = a * ((a + 1) + (a - 1) * cos + sq);
                b1 = -2 * a * ((a - 1) + (a + 1) * cos);
                b2 = a * ((a + 1) + (a - 1) * cos - sq);
                a0 = (a + 1) - (a - 1) * cos + sq;
                a1 = 2 * ((a - 1) - (a + 1) * cos);
                a2 = (a + 1) - (a - 1) * cos - sq;
            }
            return new Biquad { _b0 = b0 / a0, _b1 = b1 / a0, _b2 = b2 / a0, _a1 = a1 / a0, _a2 = a2 / a0 };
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
