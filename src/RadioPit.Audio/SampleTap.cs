using System.Buffers.Binary;
using System.Numerics;

namespace RadioPit.Audio;

/// <summary>Keeps the last N mono samples that went to the device, for the visualizer. Read-only tap: never alters audio.</summary>
public sealed class SampleTap
{
    const int Size = 4096;
    readonly float[] _ring = new float[Size];
    int _pos;
    public int SampleRate { get; set; } = 48000;

    public void Push(ReadOnlySpan<byte> pcm, PcmFormat fmt)
    {
        var frames = pcm.Length / fmt.BlockAlign;
        var step = Math.Max(1, frames / 2048); // cheap: never process more than ~2k frames per buffer
        lock (_ring)
        {
            for (var f = 0; f < frames; f += step)
            {
                var off = f * fmt.BlockAlign;
                float sum = 0;
                for (var c = 0; c < fmt.Channels; c++)
                {
                    var s = pcm[(off + c * fmt.BytesPerSample)..];
                    sum += fmt.Kind switch
                    {
                        SampleKind.Float32 => BinaryPrimitives.ReadSingleLittleEndian(s),
                        SampleKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                        SampleKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                        _ => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
                    };
                }
                _ring[_pos] = sum / fmt.Channels;
                _pos = (_pos + 1) % Size;
            }
            SampleRate = fmt.SampleRate / step;
        }
    }

    public void Clear() { lock (_ring) Array.Clear(_ring); }

    public void CopyLatest(Span<float> dest)
    {
        lock (_ring)
        {
            var start = (_pos - dest.Length + Size) % Size;
            for (var i = 0; i < dest.Length; i++) dest[i] = _ring[(start + i) % Size];
        }
    }
}

/// <summary>
/// Log-spaced spectrum levels (0..1) from a SampleTap: Hann window + radix-2 FFT, mean magnitude per
/// band (interpolated where a band is narrower than one FFT bin), a gentle tilt so highs are visible,
/// and a power curve like the web's. Raw — no smoothing here; <see cref="SpectrumSmoother"/> does that,
/// once, over time.
/// </summary>
public sealed class SpectrumAnalyzer(int bands = 64, int fftSize = 2048)
{
    const double FloorDb = -70, TiltDbPerOctave = 2.5, Curve = 1.35;
    readonly float[] _samples = new float[fftSize];
    readonly Complex[] _fft = new Complex[fftSize];
    readonly double[] _mag = new double[fftSize / 2 + 2];
    readonly float[] _levels = new float[bands];
    readonly float[] _window = Enumerable.Range(0, fftSize).Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1)))).ToArray();
    public int BandCount => bands;
    /// <summary>The mono samples the last <see cref="Compute"/> analysed (oldest first) — for waveform drawing.</summary>
    public ReadOnlySpan<float> Samples => _samples;

    public float[] Compute(SampleTap tap)
    {
        tap.CopyLatest(_samples);
        for (var i = 0; i < fftSize; i++) _fft[i] = new Complex(_samples[i] * _window[i], 0);
        Fft(_fft);
        for (var i = 0; i < _mag.Length - 1; i++) _mag[i] = _fft[Math.Min(i, fftSize - 1)].Magnitude;
        _mag[^1] = _mag[^2];
        var rate = Math.Max(8000, tap.SampleRate);
        double fMin = 60, fMax = Math.Min(14000, rate / 2.1);
        for (var b = 0; b < bands; b++)
        {
            var f0 = fMin * Math.Pow(fMax / fMin, (double)b / bands);
            var f1 = fMin * Math.Pow(fMax / fMin, (double)(b + 1) / bands);
            var fc = Math.Sqrt(f0 * f1);
            double p0 = f0 * fftSize / rate, p1 = f1 * fftSize / rate;
            double mag;
            if (p1 - p0 < 1.5)
            {
                // Narrower than a bin: read between the two nearest bins instead of repeating one.
                var pc = Math.Clamp((p0 + p1) / 2, 1, fftSize / 2 - 1);
                var lo = (int)pc; var fr = pc - lo;
                mag = _mag[lo] * (1 - fr) + _mag[lo + 1] * fr;
            }
            else
            {
                int i0 = Math.Clamp((int)Math.Ceiling(p0), 1, fftSize / 2 - 1), i1 = Math.Clamp((int)Math.Floor(p1), i0, fftSize / 2 - 1);
                double sum = 0;
                for (var i = i0; i <= i1; i++) sum += _mag[i];
                mag = sum / (i1 - i0 + 1);
            }
            var db = 20 * Math.Log10(mag / (fftSize / 4.0) + 1e-9) + TiltDbPerOctave * Math.Log2(fc / 1000);
            var v = Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
            _levels[b] = (float)Math.Pow(v, Curve);
        }
        return _levels;
    }

    static void Fft(Complex[] a)
    {
        int n = a.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var ang = -2 * Math.PI / len;
            var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (var i = 0; i < n; i += len)
            {
                Complex w = 1;
                for (var j = 0; j < len / 2; j++)
                {
                    var u = a[i + j]; var v = a[i + j + len / 2] * w;
                    a[i + j] = u + v; a[i + j + len / 2] = u - v;
                    w *= wl;
                }
            }
        }
    }
}
