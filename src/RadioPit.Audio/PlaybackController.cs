using RadioPit.Core;
using RadioPit.Core.Api;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Core.Security;
using RadioPit.Core.Settings;

namespace RadioPit.Audio;

public sealed record PlaybackSnapshot(
    Station? Station,
    string State,              // PlayerStates.*
    string? Error,
    string? Title,
    bool ViaProxy,
    NegotiatedPath? Path,
    string? Notice,            // e.g. "Bit-perfect unavailable…"
    string? Codec,
    int? BitrateKbps,
    bool TruncationDetected);

/// <summary>
/// Orchestrates playing a station (docs ch. 5): resolve + guard → direct → proxy fallback (remembered),
/// ICY titles (decoder first, /api/icy-meta fallback), optional stream-info report.
/// </summary>
public sealed class PlaybackController : IDisposable
{
    readonly AudioEngine _engine;
    readonly IAudioSinkFactory _sinks;
    readonly StreamResolver _resolver;
    readonly RadioPitApi _api;
    readonly IcyMetaPoller _poller;
    readonly AppSettings _settings;
    readonly Action _saveSettings;
    readonly object _gate = new();
    CancellationTokenSource? _playCts;
    int _generation;
    Station? _station;
    string _state = PlayerStates.Stopped;
    string? _error, _title, _notice, _codec;
    int? _bitrate;
    bool _viaProxy, _decoderGaveTitle;
    NegotiatedPath? _path;
    float _volume;

    public event Action<PlaybackSnapshot>? Changed;
    public event Action<Station, string>? TitleChanged;

    public PlaybackController(AudioEngine engine, IAudioSinkFactory sinks, StreamResolver resolver, RadioPitApi api,
        AppSettings settings, Action saveSettings)
    {
        _engine = engine; _sinks = sinks; _resolver = resolver; _api = api;
        _settings = settings; _saveSettings = saveSettings;
        _poller = new IcyMetaPoller(api);
        _volume = settings.Volume / 100f;
        _poller.TitleChanged += t => SetTitle(t, fromDecoder: false);
        _engine.IcyTitle += t => { _decoderGaveTitle = true; _poller.Stop(); SetTitle(t, fromDecoder: true); };
        _engine.PathNegotiated += p => { _path = p; Raise(); };
        _engine.SetEqualizer(settings.EqOn, settings.EqGains);
    }

    public AudioEngine Engine => _engine;
    public Station? Station => _station;
    public string State => _state;
    public bool IsActive => _state is PlayerStates.Playing or PlayerStates.Connecting;
    public SampleTap? Tap => _engine.Sink?.Tap;
    public int Volume => (int)Math.Round(_volume * 100);

    public PlaybackSnapshot Snapshot() => new(_station, _state, _error, _title, _viaProxy, _path, _notice, _codec, _bitrate,
        _engine.Sink?.TruncationDetected ?? false);

    public Task PlayAsync(Station station) => PlayInternalAsync(station, forceShared: false);

    async Task PlayInternalAsync(Station station, bool forceShared)
    {
        CancellationTokenSource cts;
        int gen;
        lock (_gate)
        {
            _playCts?.Cancel();
            _playCts = cts = new CancellationTokenSource();
            gen = ++_generation;
        }
        _poller.Stop();
        _station = station; _title = null; _error = null; _codec = station.Codec; _bitrate = station.Bitrate;
        _path = null; _decoderGaveTitle = false;
        if (!forceShared) _notice = null;
        _state = PlayerStates.Connecting;
        Raise();
        _settings.LastStationId = station.Id;
        _settings.PushRecent(station.Id);
        _saveSettings();

        var bitPerfect = BitPerfectActive && !forceShared;
        var useProxyFirst = _settings.ProxyStations.Contains(station.Id);
        try
        {
            ResolvedStream resolved;
            try { resolved = await _resolver.ResolveAsync(station.Url, cts.Token); }
            catch (BlockedUrlException e) { Fail(gen, e.Message); return; }
            if (cts.IsCancellationRequested) return;

            if (!useProxyFirst)
            {
                var outcome = await TryPlayAsync(resolved.Uri, resolved.IsHls, bitPerfect, gen, cts.Token);
                if (outcome == Outcome.Ok) { AfterStart(station, viaProxy: false, gen, cts.Token); return; }
                if (outcome == Outcome.Cancelled) return;
                if (outcome == Outcome.FormatRejected) { await FallbackToShared(station, gen); return; }
                Log.Info($"Direct play failed for station {station.Id}; trying proxy");
            }

            // docs: proxy as a fallback, remembered per station
            var proxyUri = StreamResolver.ProxyUrl(resolved.Uri.ToString(), resolved.IsHls);
            var viaProxy = await TryPlayAsync(proxyUri, resolved.IsHls, bitPerfect, gen, cts.Token);
            if (viaProxy == Outcome.Ok)
            {
                if (_settings.ProxyStations.Add(station.Id)) _saveSettings();
                AfterStart(station, viaProxy: true, gen, cts.Token);
                return;
            }
            if (viaProxy == Outcome.Cancelled) return;
            if (viaProxy == Outcome.FormatRejected) { await FallbackToShared(station, gen); return; }
            if (useProxyFirst && _settings.ProxyStations.Remove(station.Id)) _saveSettings(); // maybe direct works again next time
            Fail(gen, "This station isn't responding. It may be offline or have moved.");
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Error("play", e);
            Fail(gen, "Playback failed: " + e.Message);
        }
    }

    async Task FallbackToShared(Station station, int gen)
    {
        if (gen != _generation) return;
        _notice = "Bit-perfect unavailable on this device for this stream's format — playing in normal mode.";
        await PlayInternalAsync(station, forceShared: true);
    }

    enum Outcome { Ok, Failed, FormatRejected, Cancelled }

    async Task<Outcome> TryPlayAsync(Uri uri, bool hls, bool bitPerfect, int gen, CancellationToken ct)
    {
        IAudioSink sink;
        try { sink = _sinks.Create(OutputDeviceId, bitPerfect); }
        catch (Exception e) { Log.Error("sink", e); return bitPerfect ? Outcome.FormatRejected : Outcome.Failed; }
        sink.Volume = _volume;

        var done = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(EngineEvent ev, string? msg)
        {
            if (ev is EngineEvent.Error or EngineEvent.Ended) done.TrySetResult(Outcome.Failed);
        }
        void OnNeg(Exception e) => done.TrySetResult(e is AudioFormatException ? Outcome.FormatRejected : Outcome.Failed);
        _engine.StateChanged += OnState;
        _engine.NegotiationFailed += OnNeg;
        try
        {
            _engine.Play(uri, sink, hls, bitPerfect);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (!done.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                if (ct.IsCancellationRequested || gen != _generation) return Outcome.Cancelled;
                if (sink.HasPlayed) return Outcome.Ok;
                await Task.WhenAny(done.Task, Task.Delay(100, ct));
            }
            if (done.Task.IsCompleted) { var r = await done.Task; if (r != Outcome.Ok) _engine.Stop(); return r; }
            _engine.Stop();
            return Outcome.Failed;
        }
        catch (OperationCanceledException) { return Outcome.Cancelled; }
        finally
        {
            _engine.StateChanged -= OnState;
            _engine.NegotiationFailed -= OnNeg;
        }
    }

    void AfterStart(Station station, bool viaProxy, int gen, CancellationToken ct)
    {
        if (gen != _generation) return;
        _viaProxy = viaProxy;
        _state = PlayerStates.Playing;
        Raise();
        _engine.StateChanged += WatchWhilePlaying;

        // Titles: through the proxy ICY metadata is stripped → poll the API right away;
        // direct → give the decoder 8 s to produce one first.
        _ = Task.Run(async () =>
        {
            try
            {
                if (!viaProxy) await Task.Delay(8000, ct);
                if (gen == _generation && !_decoderGaveTitle && _state == PlayerStates.Playing) _poller.Start(station.Url);
                await Task.Delay(viaProxy ? 2000 : 2000, ct);
                UpdateTrackInfo(station, gen);
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    void WatchWhilePlaying(EngineEvent ev, string? msg)
    {
        if (ev is EngineEvent.Error or EngineEvent.Ended && _state == PlayerStates.Playing)
        {
            _engine.StateChanged -= WatchWhilePlaying;
            var gen = _generation;
            Fail(gen, msg ?? "The stream ended.");
        }
    }

    void UpdateTrackInfo(Station station, int gen)
    {
        if (gen != _generation) return;
        var (codec, br) = _engine.TrackInfo();
        if (codec is not null) _codec = codec;
        if (br is > 0) _bitrate = br;
        Raise();
        // docs ch. 2 "Reporting stream info": optional; only when both are reliable and different.
        if (!_settings.ReportStreamInfo || codec is null || br is not > 0) return;
        if (codec is not ("MP3" or "AAC" or "OGG" or "OPUS" or "FLAC")) return;
        if (string.Equals(station.Codec, codec, StringComparison.OrdinalIgnoreCase) && station.Bitrate == br) return;
        if (!RemoteValidation.IsObjectId(station.Id)) return;
        _ = Task.Run(async () =>
        {
            try { await _api.ReportStreamInfoAsync(station.Id, codec, br.Value, codec == "FLAC"); }
            catch (Exception e) { Log.Warn("stream-info report failed: " + e.Message); }
        });
    }

    void SetTitle(string title, bool fromDecoder)
    {
        var st = _station;
        if (st is null || _state is not (PlayerStates.Playing or PlayerStates.Connecting) || title == _title) return;
        _title = title;
        Raise();
        TitleChanged?.Invoke(st, title);
    }

    void Fail(int gen, string message)
    {
        if (gen != _generation) return;
        _engine.StateChanged -= WatchWhilePlaying;
        _poller.Stop();
        _engine.Stop();
        _state = PlayerStates.Error;
        _error = message;
        Raise();
    }

    public void Stop()
    {
        lock (_gate) { _playCts?.Cancel(); _playCts = null; _generation++; }
        _engine.StateChanged -= WatchWhilePlaying;
        _poller.Stop();
        _engine.Stop();
        _state = PlayerStates.Stopped;
        _title = null; _error = null; _path = null;
        Raise();
    }

    public Task ToggleAsync()
    {
        if (IsActive) { Stop(); return Task.CompletedTask; }
        return _station is not null ? PlayAsync(_station) : Task.CompletedTask;
    }

    /// <summary>Session volume (remote SET_VOLUME) or persisted (local slider).</summary>
    public void SetVolume(int volume, bool persist)
    {
        _volume = Math.Clamp(volume, 0, 100) / 100f;
        if (_engine.Sink is { } s) s.Volume = _volume;
        if (persist) { _settings.Volume = Volume; _saveSettings(); }
        Raise();
    }

    public void SetEqualizer(bool on, double[] gains, bool persist)
    {
        _engine.SetEqualizer(on, gains);
        if (persist) { _settings.EqOn = on; _settings.EqGains = gains.ToArray(); _saveSettings(); }
        Raise();
    }

    /// <summary>Switching mode/device restarts the stream so the new output is opened cleanly.</summary>
    bool? _sessionBitPerfect;
    string? _sessionDevice; bool _sessionDeviceSet;

    /// <summary>Effective mode: a remote SET_MODE overrides the saved setting for this session only.</summary>
    public bool BitPerfectActive => _sessionBitPerfect ?? _settings.BitPerfect;
    public string? OutputDeviceId => _sessionDeviceSet ? _sessionDevice : _settings.OutputDeviceId;

    public async Task SetBitPerfectAsync(bool on, bool persist = true)
    {
        if (persist) { _settings.BitPerfect = on; _sessionBitPerfect = null; _saveSettings(); }
        else _sessionBitPerfect = on;
        _notice = null;
        if (IsActive && _station is not null) await PlayAsync(_station); else Raise();
    }

    public async Task SetOutputDeviceAsync(string? deviceId, bool persist = true)
    {
        if (persist) { _settings.OutputDeviceId = deviceId; _sessionDeviceSet = false; _saveSettings(); }
        else { _sessionDevice = deviceId; _sessionDeviceSet = true; }
        if (IsActive && _station is not null) await PlayAsync(_station); else Raise();
    }

    public void SelectStation(Station s) { if (!IsActive) { _station = s; Raise(); } }

    void Raise() => Changed?.Invoke(Snapshot());

    public void Dispose()
    {
        Stop();
        _engine.Dispose();
    }
}

