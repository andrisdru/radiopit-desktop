using System.Buffers.Binary;
using RadioPit.Audio;

namespace RadioPit.Core.Tests;

/// <summary>
/// Proves the decode path is bit-perfect: random-noise PCM (worst case for any DSP) goes through
/// the FFmpeg engine exactly as a stream does in bit-perfect mode (exclusive sink,
/// no volume, no EQ), and every captured sample must equal the source sample exactly.
/// </summary>
public class BitPerfectPipelineTests
{
    sealed class CaptureSink : IAudioSink
    {
        public readonly MemoryStream Data = new();
        public NegotiatedPath? Path;
        public bool Exclusive => true;
        public (int Rate, int Channels) SharedMixFormat => (48000, 2);
        public NegotiatedPath Negotiate(SourceFormat s)
        {
            var dec = new PcmFormat(s.SampleRate, s.Channels, SampleKind.Int32, 32);
            return Path = new NegotiatedPath(s, dec, dec, true, s.IsLossless, null);
        }
        public void Write(ReadOnlySpan<byte> pcm) { lock (Data) Data.Write(pcm); HasPlayed = true; }
        public void Flush() { } public void Close() { }
        public float Volume { get; set; } = 0.3f; // must be ignored
        public SampleTap Tap { get; } = new();
        public event Action<Exception>? Failed { add { } remove { } }
        public bool HasPlayed { get; private set; }
        public bool TruncationDetected => false;
        public string DeviceName => "capture";
        public void Dispose() { }
    }

    static (string Path, int[] Expected) MakeWav(int rate, int channels, int bits, double seconds, int seed)
    {
        var rnd = new Random(seed);
        var frames = (int)(rate * seconds);
        var bps = bits / 8;
        var data = new byte[frames * channels * bps];
        var expected = new int[frames * channels];
        for (var i = 0; i < expected.Length; i++)
        {
            int v = bits == 16 ? rnd.Next(short.MinValue, short.MaxValue + 1) : rnd.Next(-(1 << 23), 1 << 23);
            if (bits == 16) BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)v);
            else { data[i * 3] = (byte)v; data[i * 3 + 1] = (byte)(v >> 8); data[i * 3 + 2] = (byte)(v >> 16); }
            expected[i] = v << (32 - bits); // what S32N must contain
        }
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"radiopit-bp-{rate}-{bits}-{Guid.NewGuid():N}.wav");
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate);
        w.Write(rate * channels * bps); w.Write((short)(channels * bps)); w.Write((short)bits);
        w.Write("data"u8); w.Write(data.Length); w.Write(data);
        return (path, expected);
    }

    [Theory]
    [InlineData(44100, 16)]
    [InlineData(96000, 24)]
    [InlineData(48000, 24)]
    public async Task Pcm_survives_the_pipeline_bit_for_bit(int rate, int bits)
    {
        var (path, expected) = MakeWav(rate, 2, bits, 3.0, seed: rate + bits);
        try
        {
            using var engine = new AudioEngine { AllowLocalFiles = true };
            engine.SetEqualizer(true, [12, 12, 12, 12, 12, 12, 12, 12, 12, 12]); // must NOT be applied in bit-perfect mode
            var sink = new CaptureSink();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += (e, _) => { if (e is EngineEvent.Ended or EngineEvent.Error) ended.TrySetResult(); };
            engine.Play(new Uri(path), sink, hls: false, bitPerfect: true);
            var finished = await Task.WhenAny(ended.Task, Task.Delay(30000)) == ended.Task;
            engine.Stop();

            Assert.True(finished, "playback did not finish");
            Assert.NotNull(sink.Path);
            Assert.Equal(rate, sink.Path!.Decoder.SampleRate);
            Assert.Equal(bits, sink.Path.Source.Bits);
            Assert.True(sink.Path.Source.IsLossless);
            int[] got;
            lock (sink.Data) got = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(sink.Data.ToArray()).ToArray();

            // Leading silence (decoder pre-roll) is allowed; after that, samples must match exactly.
            var start = Array.FindIndex(got, v => v != 0);
            Assert.True(start >= 0, "no audio captured");
            var n = Math.Min(got.Length - start, expected.Length);
            Assert.True(n > expected.Length * 0.95, $"only {n} of {expected.Length} samples captured");
            var mismatches = 0; var firstBad = -1;
            for (var i = 0; i < n; i++)
                if (got[start + i] != expected[i]) { mismatches++; if (firstBad < 0) firstBad = i; }
            Assert.True(mismatches == 0, $"{mismatches} samples differ (first at {firstBad}: got {(firstBad >= 0 ? got[start + firstBad] : 0)}, expected {(firstBad >= 0 ? expected[firstBad] : 0)})");
        }
        finally { File.Delete(path); }
    }
}
