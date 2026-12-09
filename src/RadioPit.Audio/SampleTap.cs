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

/// <summary>Log-spaced spectrum bars from a SampleTap (radix-2 FFT, Hann window, smoothed).</summary>
public sealed class SpectrumAnalyzer(int bars = 48, int fftSize = 2048)
{
    readonly float[] _samples = new float[fftSize];
    readonly Complex[] _fft = new Complex[fftSize];
    readonly float[] _bars = new float[bars];
    readonly float[] _window = Enumerable.Range(0, fftSize).Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1)))).ToArray();
    public int BarCount => bars;

    public float[] Compute(SampleTap tap)
    {
        tap.CopyLatest(_samples);
        for (var i = 0; i < fftSize; i++) _fft[i] = new Complex(_samples[i] * _window[i], 0);
        Fft(_fft);
        var rate = Math.Max(8000, tap.SampleRate);
        double fMin = 40, fMax = Math.Min(16000, rate / 2.0);
        for (var b = 0; b < bars; b++)
        {
            var f0 = fMin * Math.Pow(fMax / fMin, (double)b / bars);
            var f1 = fMin * Math.Pow(fMax / fMin, (double)(b + 1) / bars);
            int i0 = Math.Clamp((int)(f0 * fftSize / rate), 1, fftSize / 2 - 1);
            int i1 = Math.Clamp((int)(f1 * fftSize / rate), i0 + 1, fftSize / 2);
            double mag = 0;
            for (var i = i0; i < i1; i++) mag = Math.Max(mag, _fft[i].Magnitude);
            var db = 20 * Math.Log10(mag / (fftSize / 4.0) + 1e-9);
            var v = (float)Math.Clamp((db + 60) / 60, 0, 1);
            _bars[b] = v > _bars[b] ? v : _bars[b] * 0.82f + v * 0.18f; // fast attack, slow decay
        }
        return _bars;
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
