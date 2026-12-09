using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RadioPit.Audio;
using RadioPit.Core;

namespace RadioPit.Platform.Windows;

/// <summary>WAVE_FORMAT_EXTENSIBLE with explicit valid bits (NAudio's constructor always sets valid = container).</summary>
internal static class WaveFormatEx
{
    static readonly Guid PcmGuid = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid FloatGuid = new("00000003-0000-0010-8000-00aa00389b71");

    public static WaveFormat Create(int rate, int channels, int containerBits, int validBits, bool isFloat)
    {
        Span<byte> b = stackalloc byte[40];
        var blockAlign = (short)(channels * containerBits / 8);
        BitConverter.TryWriteBytes(b[0..], (short)-2);              // WAVE_FORMAT_EXTENSIBLE 0xFFFE
        BitConverter.TryWriteBytes(b[2..], (short)channels);
        BitConverter.TryWriteBytes(b[4..], rate);
        BitConverter.TryWriteBytes(b[8..], rate * blockAlign);
        BitConverter.TryWriteBytes(b[12..], blockAlign);
        BitConverter.TryWriteBytes(b[14..], (short)containerBits);
        BitConverter.TryWriteBytes(b[16..], (short)22);
        BitConverter.TryWriteBytes(b[18..], (short)validBits);
        BitConverter.TryWriteBytes(b[20..], channels switch { 1 => 0x4, 2 => 0x3, 4 => 0x33, 6 => 0x3F, 8 => 0x63F, _ => 0 });
        (isFloat ? FloatGuid : PcmGuid).TryWriteBytes(b[24..]);
        var mem = Marshal.AllocHGlobal(40);
        try
        {
            Marshal.Copy(b.ToArray(), 0, mem, 40);
            return WaveFormat.MarshalFromPtr(mem);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }
}

/// <summary>
/// WASAPI output. Shared mode = normal playback (float, software volume).
/// Exclusive mode = bit-perfect: device opened at the source sample rate, integer PCM, no volume,
/// no resampling. Decoder always delivers S32N in exclusive mode; we only ever drop bits that are
/// zero (checked per sample) — otherwise TruncationDetected flips and the UI stops claiming bit-perfect.
/// </summary>
public sealed class WasapiSink : IAudioSink
{
    const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);

    readonly string? _deviceId;
    readonly bool _exclusive;
    MMDevice? _device;
    AudioClient? _client;
    RingBuffer? _ring;
    Thread? _thread;
    volatile bool _stop, _paused, _started;
    NegotiatedPath? _path;
    byte[] _scratch = [];
    volatile bool _truncated, _hasPlayed;
    public float Volume { get; set; } = 1f;
    public SampleTap Tap { get; } = new();
    public event Action<Exception>? Failed;
    public bool HasPlayed => _hasPlayed;
    public bool TruncationDetected => _truncated;
    public string DeviceName => _device?.FriendlyName ?? "";

    public WasapiSink(string? deviceId, bool exclusive)
    {
        _deviceId = deviceId;
        _exclusive = exclusive;
    }

    public bool Exclusive => _exclusive;

    public (int Rate, int Channels) SharedMixFormat
    {
        get
        {
            _device ??= ResolveDevice(_deviceId);
            using var c = _device.CreateAudioClient();
            var m = c.MixFormat;
            return (m.SampleRate, m.Channels);
        }
    }

    public static MMDevice ResolveDevice(string? id)
    {
        using var en = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(id))
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                if (d.ID == id) return d;
        return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    public NegotiatedPath Negotiate(SourceFormat source)
    {
        CloseClient();
        _device ??= ResolveDevice(_deviceId);
        var client = _device.CreateAudioClient();
        try
        {
            NegotiatedPath path;
            WaveFormat devFmt;
            if (_exclusive)
            {
                (path, devFmt) = NegotiateExclusive(client, source);
                client = InitExclusive(client, devFmt);
            }
            else
            {
                var mix = client.MixFormat;
                var fmt = new PcmFormat(mix.SampleRate, mix.Channels, SampleKind.Float32, 32);
                devFmt = WaveFormatEx.Create(mix.SampleRate, mix.Channels, 32, 32, isFloat: true);
                client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                    2_000_000, 0, devFmt, Guid.Empty);
                var note = mix.SampleRate != source.SampleRate ? $"resampled {source.SampleRate / 1000.0:0.#} → {mix.SampleRate / 1000.0:0.#} kHz" : null;
                path = new NegotiatedPath(source, fmt, fmt, Exclusive: false, BitPerfect: false, note);
            }
            _client = client;
            _path = path;
            _ring = new RingBuffer(path.Decoder.SampleRate * path.Decoder.BlockAlign); // 1 s
            _scratch = new byte[path.Decoder.SampleRate * path.Decoder.BlockAlign / 2];
            Tap.SampleRate = path.Device.SampleRate;
            _stop = false; _paused = false; _started = false;
            _thread = new Thread(RenderLoop) { IsBackground = true, Name = "RadioPit WASAPI", Priority = ThreadPriority.Highest };
            _thread.Start();
            return path;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    (NegotiatedPath, WaveFormat) NegotiateExclusive(AudioClient client, SourceFormat src)
    {
        // Decoder always hands us left-justified int32 at the source rate; we repack losslessly.
        var need = src.IsLossless ? src.Bits : 24;
        (int C, int V, SampleKind K)[] all = [(16, 16, SampleKind.Int16), (32, 24, SampleKind.Int32), (24, 24, SampleKind.Int24Packed), (32, 32, SampleKind.Int32)];
        // Prefer the smallest container that holds the source depth, then larger ones, then (lossy) smaller.
        var ordered = all.Where(x => x.V >= need).OrderBy(x => x.V).ThenByDescending(x => x.C)
            .Concat(all.Where(x => x.V < need).OrderByDescending(x => x.V)).ToArray();
        foreach (var ch in new[] { src.Channels, 2 }.Distinct())
            foreach (var (c, v, k) in ordered)
            {
                var wf = WaveFormatEx.Create(src.SampleRate, ch, c, v, isFloat: false);
                bool ok;
                try { ok = client.IsFormatSupported(AudioClientShareMode.Exclusive, wf); }
                catch (COMException) { ok = false; }
                if (!ok) continue;
                var decoder = new PcmFormat(src.SampleRate, ch, SampleKind.Int32, 32);
                var device = new PcmFormat(src.SampleRate, ch, k, v);
                var bitPerfect = src.IsLossless && v >= src.Bits;
                var note = !src.IsLossless ? "lossy source — decoded samples sent untouched"
                    : v < src.Bits ? $"device limited to {v}-bit (source {src.Bits}-bit)"
                    : ch != src.Channels ? $"mono duplicated to {ch} channels" : null;
                return (new NegotiatedPath(src, decoder, device, Exclusive: true, BitPerfect: bitPerfect, note), wf);
            }
        throw new AudioFormatException(
            $"{_device?.FriendlyName ?? "The output device"} can't play {src.SampleRate / 1000.0:0.#} kHz in exclusive mode.");
    }

    AudioClient InitExclusive(AudioClient client, WaveFormat fmt)
    {
        long period = Math.Max(client.DefaultDevicePeriod, 200_000); // ≥20 ms, managed-code friendly
        try
        {
            client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, fmt, Guid.Empty);
            return client;
        }
        catch (COMException e) when (e.HResult == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
        {
            var frames = client.BufferSize;
            client.Dispose();
            period = (long)(10_000_000.0 * frames / fmt.SampleRate + 0.5);
            var c2 = _device!.CreateAudioClient();
            c2.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, fmt, Guid.Empty);
            return c2;
        }
        catch (COMException e)
        {
            client.Dispose();
            throw new AudioFormatException($"Exclusive mode refused by {_device?.FriendlyName} (0x{e.HResult:X8}). Another app may be using it exclusively.");
        }
    }

    void RenderLoop()
    {
        var client = _client!;
        using var evt = new EventWaitHandle(false, EventResetMode.AutoReset);
        try
        {
            client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
            var bufferFrames = client.BufferSize;
            var render = client.AudioRenderClient;
            Fill(render, bufferFrames); // pre-roll (required before Start in exclusive mode)
            client.Start(); _started = true;
            while (!_stop)
            {
                if (!evt.WaitOne(500)) continue;
                if (_stop) break;
                if (_paused) continue;
                var frames = _exclusive ? bufferFrames : bufferFrames - client.CurrentPadding;
                if (frames > 0) Fill(render, frames);
            }
        }
        catch (Exception e) when (!_stop)
        {
            Log.Error("WASAPI render", e);
            Failed?.Invoke(e is COMException { HResult: AUDCLNT_E_DEVICE_INVALIDATED }
                ? new Exception("The audio device was disconnected, or another app took exclusive control of it.") : e);
        }
        catch { }
        finally
        {
            try { if (_started) client.Stop(); } catch { }
        }
    }

    unsafe void Fill(AudioRenderClient render, int frames)
    {
        var path = _path!;
        var dec = path.Decoder; var dev = path.Device;
        var decBytes = frames * dec.BlockAlign;
        if (_scratch.Length < decBytes) _scratch = new byte[decBytes];
        var got = _ring!.Read(_scratch.AsSpan(0, decBytes));
        var gotFrames = got / dec.BlockAlign;
        if (gotFrames > 0) _hasPlayed = true;

        var ptr = render.GetBuffer(frames);
        var dst = new Span<byte>((void*)ptr, frames * dev.BlockAlign);
        var src = _scratch.AsSpan(0, gotFrames * dec.BlockAlign);
        Convert(src, dst, dec, dev, gotFrames);
        dst[(gotFrames * dev.BlockAlign)..].Clear(); // underrun → silence
        if (gotFrames > 0) Tap.Push(src, dec); // pre-volume, so the visualizer does not shrink with volume
        render.ReleaseBuffer(frames, AudioClientBufferFlags.None);
    }

    void Convert(ReadOnlySpan<byte> src, Span<byte> dst, PcmFormat dec, PcmFormat dev, int frames)
    {
        var samples = frames * dec.Channels;
        if (!_exclusive)
        {
            // Shared mode: float in, float out, software volume.
            var vol = Math.Clamp(Volume, 0f, 1f);
            var s = MemoryMarshal.Cast<byte, float>(src[..(samples * 4)]);
            var d = MemoryMarshal.Cast<byte, float>(dst[..(samples * 4)]);
            if (vol >= 0.9999f) s.CopyTo(d);
            else for (var i = 0; i < samples; i++) d[i] = s[i] * vol * vol; // perceptual-ish curve
            return;
        }

        // Exclusive: left-justified int32 in. No volume, no dither — only lossless repacking;
        // if a dropped low bit is ever non-zero we stop claiming bit-perfect.
        ReadOnlySpan<int> inS = MemoryMarshal.Cast<byte, int>(src[..(samples * 4)]);
        long or = 0;
        foreach (var v in inS) or |= (uint)v & 0xFFFF;

        switch (dev.Kind)
        {
            case SampleKind.Int32:
                MemoryMarshal.AsBytes(inS).CopyTo(dst);
                if (dev.ValidBits == 24 && (or & 0xFF) != 0) _truncated = true; // device ignores the low byte
                break;
            case SampleKind.Int24Packed:
                if ((or & 0xFF) != 0) _truncated = true;
                for (var i = 0; i < samples; i++)
                {
                    var v = inS[i];
                    dst[i * 3] = (byte)(v >> 8); dst[i * 3 + 1] = (byte)(v >> 16); dst[i * 3 + 2] = (byte)(v >> 24);
                }
                break;
            case SampleKind.Int16:
                if ((or & 0xFFFF) != 0) _truncated = true;
                for (var i = 0; i < samples; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(i * 2)..], (short)(inS[i] >> 16));
                break;
        }
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        var ring = _ring;
        if (ring is null || _stop) return;
        ring.Write(pcm, timeoutMs: 3000);
    }

    public void Pause() { _paused = true; try { if (_started) _client?.Stop(); } catch { } }
    public void Resume() { _paused = false; try { if (_started) _client?.Start(); } catch { } }
    public void Flush() => _ring?.Clear();
    public void Drain() => _ring?.WaitEmpty(2000);

    public void Close() => CloseClient();

    void CloseClient()
    {
        _stop = true;
        _ring?.Close();
        var t = _thread;
        if (t is not null && t != Thread.CurrentThread) t.Join(2000);
        _thread = null;
        try { _client?.Dispose(); } catch { }
        _client = null;
        _started = false;
    }

    public void Dispose()
    {
        CloseClient();
        try { _device?.Dispose(); } catch { }
        _device = null;
        Tap.Clear();
    }
}

public sealed class WasapiSinkFactory : IAudioSinkFactory
{
    public IReadOnlyList<AudioOutputDevice> ListDevices()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            string? def = null;
            try { def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Select(d => new AudioOutputDevice(d.ID, d.FriendlyName, d.ID == def))
                .OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
        }
        catch (Exception e) { Log.Error("list devices", e); return []; }
    }

    public IAudioSink Create(string? deviceId, bool bitPerfect) => new WasapiSink(deviceId, bitPerfect);
}
