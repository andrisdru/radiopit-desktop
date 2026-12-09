namespace RadioPit.Audio;

public enum SampleKind { Int16, Int32, Int24Packed, Float32 }

/// <summary>PCM format. ValidBits &lt; container bits for e.g. 24-in-32.</summary>
public sealed record PcmFormat(int SampleRate, int Channels, SampleKind Kind, int ValidBits)
{
    public int BytesPerSample => Kind switch { SampleKind.Int16 => 2, SampleKind.Int24Packed => 3, _ => 4 };
    public int BlockAlign => BytesPerSample * Channels;
    public string Describe() => $"{SampleRate / 1000.0:0.#} kHz · {(Kind == SampleKind.Float32 ? "32-bit float" : $"{ValidBits}-bit")}";
}

/// <summary>What the decoder produces natively. Bits = 0 for lossy (float) codecs.</summary>
public sealed record SourceFormat(int SampleRate, int Channels, int Bits, bool IsFloat, string Codec)
{
    public bool IsLossless => !IsFloat && Bits > 0;
    public string Describe() => IsLossless ? $"{SampleRate / 1000.0:0.#} kHz · {Bits}-bit" : $"{SampleRate / 1000.0:0.#} kHz";
}

/// <summary>
/// Result of negotiation: what the engine must hand to Write() (Decoder) and what the device gets.
/// BitPerfect = exclusive, integer source, device depth ≥ source depth (no sample is altered).
/// </summary>
public sealed record NegotiatedPath(SourceFormat Source, PcmFormat Decoder, PcmFormat Device, bool Exclusive, bool BitPerfect, string? Note);

public sealed class AudioOutputDevice(string id, string name, bool isDefault)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public bool IsDefault { get; } = isDefault;
    public override string ToString() => Name;
}

/// <summary>
/// Audio output, fed from the decoder thread. Exclusive sinks receive left-justified Int32 at the
/// source rate; shared sinks receive Float32 at the device mix rate.
/// </summary>
public interface IAudioSink : IDisposable
{
    bool Exclusive { get; }
    /// <summary>Shared sinks: the device mix format the decoder must resample to.</summary>
    (int Rate, int Channels) SharedMixFormat { get; }
    NegotiatedPath Negotiate(SourceFormat source);
    void Write(ReadOnlySpan<byte> pcm);
    void Flush();
    void Close();
    /// <summary>0..1 software gain. Ignored by exclusive (bit-perfect) sinks.</summary>
    float Volume { get; set; }
    SampleTap Tap { get; }
    event Action<Exception>? Failed;
    bool HasPlayed { get; }
    bool TruncationDetected { get; }
    string DeviceName { get; }
}

public interface IAudioSinkFactory
{
    IReadOnlyList<AudioOutputDevice> ListDevices();
    IAudioSink Create(string? deviceId, bool bitPerfect);
}

public sealed class AudioFormatException(string message) : Exception(message);
