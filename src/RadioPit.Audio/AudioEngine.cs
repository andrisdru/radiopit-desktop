using System.Runtime.InteropServices;
using System.Text;
using Sdcb.FFmpeg.Raw;
using static Sdcb.FFmpeg.Raw.ffmpeg;

namespace RadioPit.Audio;

public enum EngineEvent { Opening, Playing, Ended, Error }

/// <summary>
/// FFmpeg decoder → IAudioSink. Exclusive sinks get the source's own samples repacked to
/// left-justified int32 (exact); shared sinks get float at the device rate (swresample), with EQ.
/// One decode thread per Play(). Events are raised on the thread pool.
/// </summary>
public sealed unsafe class AudioEngine : IDisposable
{
    const int AVERROR_EOF = -541478725;
    const int AVERROR_EAGAIN = -11;
    const int AV_OPT_SEARCH_CHILDREN = 1;

    static int _initDone;

    readonly object _gate = new();
    Thread? _thread;
    volatile bool _abort;
    IAudioSink? _sink;
    NegotiatedPath? _path;
    bool _eqOn; double[] _eqGains = new double[10];
    GraphicEqualizer? _eq;
    string? _codec; int? _bitrateKbps;
    readonly AVIOInterruptCB_callback _interrupt;
    long _openDeadline;

    /// <summary>Tests only: lets file:// through the protocol whitelist.</summary>
    public bool AllowLocalFiles { get; init; }

    public event Action<EngineEvent, string?>? StateChanged;
    public event Action<NegotiatedPath>? PathNegotiated;
    public event Action<string>? IcyTitle;
    public event Action<Exception>? NegotiationFailed;

    public AudioEngine()
    {
        if (Interlocked.Exchange(ref _initDone, 1) == 0)
        {
            av_log_set_level(16); // AV_LOG_ERROR
            avformat_network_init();
        }
        _interrupt = _ => _abort || (Volatile.Read(ref _openDeadline) != 0 && Environment.TickCount64 > Volatile.Read(ref _openDeadline)) ? 1 : 0;
    }

    public NegotiatedPath? Path => _path;
    public IAudioSink? Sink => _sink;
    public static string Version => $"FFmpeg {av_version_info()}";

    public void Play(Uri uri, IAudioSink sink, bool hls = false, bool bitPerfect = false)
    {
        Stop();
        lock (_gate)
        {
            _abort = false;
            _sink = sink; _path = null; _codec = null; _bitrateKbps = null;
            sink.Failed += OnSinkFailed;
            var url = uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
            _thread = new Thread(() => Run(url, sink)) { IsBackground = true, Name = "RadioPit decoder" };
            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t; IAudioSink? s;
        lock (_gate) { _abort = true; t = _thread; s = _sink; _thread = null; _sink = null; _path = null; }
        s?.Close(); // unblocks a decoder waiting on a full ring buffer
        if (t is not null && t != Thread.CurrentThread) t.Join(5000);
        if (s is not null) { s.Failed -= OnSinkFailed; s.Dispose(); }
    }

    void OnSinkFailed(Exception e) => Post(EngineEvent.Error, e.Message);
    void Post(EngineEvent e, string? msg) => ThreadPool.QueueUserWorkItem(_ => StateChanged?.Invoke(e, msg));

    public void SetEqualizer(bool on, double[] gains)
    {
        _eqOn = on; _eqGains = gains.Length == 10 ? gains.ToArray() : new double[10];
        _eq?.Set(_eqOn, _eqGains);
    }

    public (string? Codec, int? BitrateKbps) TrackInfo() => (_codec, _bitrateKbps);

    /// <summary>Strip control chars, cap at 200 (mirrors what /api/icy-meta does).</summary>
    public static string Sanitize(string s)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 200 ? clean[..200] : clean;
    }

    /// <summary>Parses StreamTitle='…'; out of an ICY metadata block.</summary>
    public static string? ParseStreamTitle(string meta)
    {
        const string key = "StreamTitle='";
        var i = meta.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        var end = meta.IndexOf("';", i, StringComparison.Ordinal);
        if (end < 0) end = meta.LastIndexOf('\'');
        if (end < i) return null;
        var t = Sanitize(meta[i..end]);
        return t.Length == 0 ? null : t;
    }

    // ------------------------------------------------------------------ decode thread

    void Run(string url, IAudioSink sink)
    {
        AVFormatContext* fc = null;
        AVCodecContext* cc = null;
        AVPacket* pkt = null;
        AVFrame* frame = null;
        SwrContext* swr = null;
        AVDictionary* opts = null;
        var announcedPlaying = false;
        try
        {
            Post(EngineEvent.Opening, null);
            fc = avformat_alloc_context();
            fc->interrupt_callback.callback = _interrupt;
            Volatile.Write(ref _openDeadline, Environment.TickCount64 + 15000);

            av_dict_set(&opts, "user_agent", Core.ClientInfo.UserAgent, 0);
            av_dict_set(&opts, "icy", "1", 0);
            av_dict_set(&opts, "reconnect", "1", 0);
            av_dict_set(&opts, "reconnect_streamed", "1", 0);
            av_dict_set(&opts, "reconnect_on_network_error", "1", 0);
            av_dict_set(&opts, "reconnect_delay_max", "8", 0);
            av_dict_set(&opts, "rw_timeout", "15000000", 0);
            av_dict_set(&opts, "probesize", "131072", 0);
            av_dict_set(&opts, "analyzeduration", "1500000", 0);
            // A station URL must never be able to read local files or speak other protocols.
            av_dict_set(&opts, "protocol_whitelist", AllowLocalFiles ? "file,http,https,tls,tcp,crypto" : "http,https,tls,tcp,crypto", 0);

            var ret = avformat_open_input(&fc, url, null, &opts);
            if (ret < 0) { fc = null; throw new IOException("Could not open stream: " + Err(ret)); }
            ret = avformat_find_stream_info(fc, null);
            if (ret < 0) throw new IOException("Could not read stream info: " + Err(ret));
            Volatile.Write(ref _openDeadline, 0);

            AVCodec* codec = null;
            var idx = av_find_best_stream(fc, AVMediaType.Audio, -1, -1, &codec, 0);
            if (idx < 0 || codec == null) throw new IOException("No playable audio in this stream.");
            var par = fc->streams[idx]->codecpar;
            cc = avcodec_alloc_context3(codec);
            avcodec_parameters_to_context(cc, par);
            ret = avcodec_open2(cc, codec, null);
            if (ret < 0) throw new IOException("Unsupported codec: " + Err(ret));
            _codec = NormalizeCodec(avcodec_get_name(par->codec_id));
            _bitrateKbps = par->bit_rate > 0 ? (int)(par->bit_rate / 1000) : IcyBitrate(fc);
            var rawBits = par->bits_per_raw_sample;

            pkt = av_packet_alloc();
            frame = av_frame_alloc();
            SourceFormat? src = null;
            NegotiatedPath? path = null;
            float[] fbuf = [];
            int[] ibuf = [];
            var lastIcyCheck = 0L;
            string? lastTitle = null;

            while (!_abort)
            {
                ret = av_read_frame(fc, pkt);
                if (ret == AVERROR_EOF) { Post(EngineEvent.Ended, null); break; }
                if (ret < 0) { if (_abort) break; throw new IOException("Stream interrupted: " + Err(ret)); }

                if (Environment.TickCount64 - lastIcyCheck > 1000)
                {
                    lastIcyCheck = Environment.TickCount64;
                    var t = ReadIcyTitle(fc) ?? ReadTagTitle(fc, fc->streams[idx]);
                    if (t is not null && t != lastTitle) { lastTitle = t; ThreadPool.QueueUserWorkItem(_ => IcyTitle?.Invoke(t)); }
                }

                if (pkt->stream_index != idx) { av_packet_unref(pkt); continue; }

                // Ogg chains carry each song's Vorbis comments as packet side data.
                if (pkt->side_data_elems > 0)
                {
                    var t = ReadSideDataTitle(pkt);
                    if (t is not null && t != lastTitle) { lastTitle = t; ThreadPool.QueueUserWorkItem(_ => IcyTitle?.Invoke(t)); }
                }
                ret = avcodec_send_packet(cc, pkt);
                av_packet_unref(pkt);
                if (ret < 0 && ret != AVERROR_EAGAIN) continue; // corrupt packet: skip, keep going

                while (!_abort && (ret = avcodec_receive_frame(cc, frame)) >= 0)
                {
                    var fmt = (AVSampleFormat)frame->format;
                    var ch = frame->ch_layout.nb_channels;
                    var isFloat = fmt is AVSampleFormat.Flt or AVSampleFormat.Fltp or AVSampleFormat.Dbl or AVSampleFormat.Dblp;
                    var bits = isFloat ? 0 : rawBits > 0 ? rawBits : av_get_bytes_per_sample(fmt) * 8;
                    var now = new SourceFormat(frame->sample_rate, ch, bits, isFloat, _codec ?? "?");
                    if (src is null || now with { Codec = "" } != src with { Codec = "" })
                    {
                        src = now;
                        try { path = sink.Negotiate(src); }
                        catch (Exception e) { ThreadPool.QueueUserWorkItem(_ => NegotiationFailed?.Invoke(e)); throw; }
                        lock (_gate) _path = path;
                        var p = path;
                        ThreadPool.QueueUserWorkItem(_ => PathNegotiated?.Invoke(p));
                        if (swr != null) swr_free(&swr);
                        if (!path.Exclusive) swr = CreateSwr(frame, path.Decoder);
                        _eq = path.Exclusive ? null : new GraphicEqualizer(path.Decoder.SampleRate, path.Decoder.Channels);
                        _eq?.Set(_eqOn, _eqGains);
                    }

                    if (path!.Exclusive)
                    {
                        var n = frame->nb_samples * path.Decoder.Channels;
                        if (ibuf.Length < n) ibuf = new int[n];
                        ToS32Interleaved(frame, fmt, ch, path.Decoder.Channels, ibuf);
                        sink.Write(MemoryMarshal.AsBytes(ibuf.AsSpan(0, n)));
                    }
                    else
                    {
                        var outCap = (int)((long)frame->nb_samples * path.Decoder.SampleRate / Math.Max(1, frame->sample_rate)) + 256;
                        if (fbuf.Length < outCap * path.Decoder.Channels) fbuf = new float[outCap * path.Decoder.Channels];
                        int got;
                        fixed (float* fp = fbuf)
                        {
                            var outp = (byte*)fp;
                            got = swr_convert(swr, &outp, outCap, frame->extended_data, frame->nb_samples);
                        }
                        if (got > 0)
                        {
                            var span = fbuf.AsSpan(0, got * path.Decoder.Channels);
                            _eq?.Process(span);
                            sink.Write(MemoryMarshal.AsBytes(span));
                        }
                    }
                    av_frame_unref(frame);

                    if (!announcedPlaying && sink.HasPlayed) { announcedPlaying = true; Post(EngineEvent.Playing, null); }
                }
            }
        }
        catch (Exception e) when (!_abort)
        {
            Core.Log.Warn("decoder: " + e.Message);
            Post(EngineEvent.Error, e is IOException or AudioFormatException ? e.Message : "Playback failed: " + e.Message);
        }
        catch { }
        finally
        {
            Volatile.Write(ref _openDeadline, 0);
            if (swr != null) swr_free(&swr);
            if (frame != null) av_frame_free(&frame);
            if (pkt != null) av_packet_free(&pkt);
            if (cc != null) avcodec_free_context(&cc);
            if (fc != null) avformat_close_input(&fc);
            if (opts != null) av_dict_free(&opts);
        }
    }

    static SwrContext* CreateSwr(AVFrame* frame, PcmFormat outFmt)
    {
        SwrContext* swr = null;
        AVChannelLayout outL, inL;
        av_channel_layout_default(&outL, outFmt.Channels);
        if (frame->ch_layout.order == AVChannelOrder.Unspec) av_channel_layout_default(&inL, frame->ch_layout.nb_channels);
        else inL = frame->ch_layout;
        var r = swr_alloc_set_opts2(&swr, &outL, AVSampleFormat.Flt, outFmt.SampleRate, &inL, (AVSampleFormat)frame->format, frame->sample_rate, 0, null);
        if (r < 0 || swr_init(swr) < 0) throw new IOException("Could not set up the resampler.");
        return swr;
    }

    /// <summary>Exact repack to interleaved left-justified int32. Mono → stereo by duplication.</summary>
    static void ToS32Interleaved(AVFrame* f, AVSampleFormat fmt, int srcCh, int dstCh, int[] dst)
    {
        var n = f->nb_samples;
        var planar = av_sample_fmt_is_planar(fmt) != 0;
        for (var i = 0; i < n; i++)
            for (var c = 0; c < dstCh; c++)
            {
                var sc = Math.Min(c, srcCh - 1);
                byte* plane = planar ? f->extended_data[sc] : f->extended_data[0];
                var k = planar ? i : i * srcCh + sc;
                int v;
                switch (fmt)
                {
                    case AVSampleFormat.S16 or AVSampleFormat.S16p: v = ((short*)plane)[k] << 16; break;
                    case AVSampleFormat.S32 or AVSampleFormat.S32p: v = ((int*)plane)[k]; break;
                    case AVSampleFormat.U8 or AVSampleFormat.U8p: v = (plane[k] - 128) << 24; break;
                    case AVSampleFormat.Flt or AVSampleFormat.Fltp: v = F2I(((float*)plane)[k]); break;
                    case AVSampleFormat.Dbl or AVSampleFormat.Dblp: v = F2I(((double*)plane)[k]); break;
                    default: v = (int)(((long*)plane)[k] >> 32); break;
                }
                dst[i * dstCh + c] = v;
            }
    }

    static int F2I(double x)
    {
        var v = Math.Round(x * 2147483648.0);
        return v >= int.MaxValue ? int.MaxValue : v <= int.MinValue ? int.MinValue : (int)v;
    }

    static string? ReadIcyTitle(AVFormatContext* fc)
    {
        if (fc->pb == null) return null;
        byte* val = null;
        if (av_opt_get(fc->pb, "icy_metadata_packet", AV_OPT_SEARCH_CHILDREN, &val) < 0 || val == null) return null;
        try
        {
            var s = Utf8OrLatin1(val);
            return string.IsNullOrEmpty(s) ? null : ParseStreamTitle(s);
        }
        finally { av_free(val); }
    }

    /// <summary>In-band tags: Ogg (Vorbis/FLAC comments, updated on every new chain) and similar containers.</summary>
    static string? ReadTagTitle(AVFormatContext* fc, AVStream* st)
    {
        if (fc->iformat == null || Marshal.PtrToStringAnsi((IntPtr)fc->iformat->name) is not { } fmt || !fmt.Contains("ogg")) return null;
        return TitleFrom(st->metadata, fc->metadata);
    }

    static string? ReadSideDataTitle(AVPacket* pkt)
    {
        ulong size = 0;
        var data = av_packet_get_side_data(pkt, AVPacketSideDataType.MetadataUpdate, &size);
        if (data == null || size == 0) return null;
        AVDictionary* d = null;
        try
        {
            if (av_packet_unpack_dictionary(data, size, &d) < 0) return null;
            return TitleFrom(d, null);
        }
        finally { av_dict_free(&d); }
    }

    static string? TitleFrom(AVDictionary* a, AVDictionary* b)
    {
        string? Get(AVDictionary* d, string key)
        {
            if (d == null) return null;
            var e = av_dict_get(d, key, null, 0); // case-insensitive by default
            return e == null || e->value == null ? null : Sanitize(Utf8OrLatin1(e->value));
        }
        var title = Get(a, "title") ?? Get(b, "title");
        if (string.IsNullOrWhiteSpace(title)) return null;
        var artist = Get(a, "artist") ?? Get(b, "artist");
        return string.IsNullOrWhiteSpace(artist) ? title : $"{artist} - {title}";
    }

    static int? IcyBitrate(AVFormatContext* fc)
    {
        if (fc->pb == null) return null;
        byte* val = null;
        if (av_opt_get(fc->pb, "icy_metadata_headers", AV_OPT_SEARCH_CHILDREN, &val) < 0 || val == null) return null;
        try
        {
            foreach (var line in (Marshal.PtrToStringAnsi((IntPtr)val) ?? "").Split('\n'))
                if (line.StartsWith("icy-br:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[7..].Split(',')[0].Trim(), out var br) && br is > 0 and < 10000) return br;
            return null;
        }
        finally { av_free(val); }
    }

    /// <summary>ICY titles are usually UTF-8 but old servers send Latin-1.</summary>
    static string Utf8OrLatin1(byte* p)
    {
        var len = 0; while (p[len] != 0 && len < 8192) len++;
        var bytes = new ReadOnlySpan<byte>(p, len);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    static string NormalizeCodec(string? name) => name switch
    {
        "mp3" or "mp3float" => "MP3",
        "aac" or "aac_latm" => "AAC",
        "vorbis" => "OGG",
        "opus" => "OPUS",
        "flac" => "FLAC",
        null => "?",
        _ => name.ToUpperInvariant(),
    };

    static string Err(int code)
    {
        var buf = stackalloc byte[256];
        av_strerror(code, buf, 256);
        return Marshal.PtrToStringAnsi((IntPtr)buf) ?? code.ToString();
    }

    public void Dispose() => Stop();
}
