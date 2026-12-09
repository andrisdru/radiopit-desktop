using RadioPit.Core;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using Sharpcaster;
using Sharpcaster.Models;
using Sharpcaster.Models.Media;

namespace RadioPit.Desktop.Services;

public sealed record CastDevice(string Name, string? Model, ChromecastReceiver Receiver)
{
    public string Id => Receiver.DeviceUri.ToString();
}

/// <summary>
/// Chromecast output through Google's Default Media Receiver (the web player's own receiver app is
/// for radiopit.fm only — docs ch. 4/5). The TV fetches the stream itself; plain-http streams go
/// through RadioPit's https proxy (docs ch. 5), because the receiver page is served over https.
/// </summary>
public sealed class CastService(StreamResolver resolver) : IAsyncDisposable
{
    const string DefaultMediaReceiver = "CC1AD845";
    readonly SemaphoreSlim _gate = new(1, 1);
    ChromecastClient? _client;

    public CastDevice? Device { get; private set; }
    public Station? Station { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool IsConnected => _client is not null && Device is not null;

    /// <summary>Raised on any change (connect, load, stop, disconnect). Not on the UI thread.</summary>
    public event Action? Changed;

    public static async Task<IReadOnlyList<CastDevice>> DiscoverAsync(TimeSpan timeout)
    {
        try
        {
            using var locator = new ChromecastLocator();
            var found = await locator.FindReceiversAsync(timeout).ConfigureAwait(false);
            return found
                .GroupBy(r => r.DeviceUri.ToString())
                .Select(g => g.First())
                .Select(r => new CastDevice(string.IsNullOrWhiteSpace(r.Name) ? "Chromecast" : r.Name, r.Model, r))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception e)
        {
            Log.Warn("cast discovery: " + e.Message);
            return [];
        }
    }

    public async Task ConnectAsync(CastDevice device)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync(stopApp: false).ConfigureAwait(false);
            var client = new ChromecastClient();
            await client.ConnectChromecast(device.Receiver).ConfigureAwait(false);
            await client.LaunchApplicationAsync(DefaultMediaReceiver, false).ConfigureAwait(false);
            client.Disconnected += (_, _) => OnLost();
            _client = client;
            Device = device;
            Log.Info($"cast: connected to {device.Model ?? "device"}");
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public async Task PlayAsync(Station station, CancellationToken ct = default)
    {
        var (url, contentType) = await CastUrlAsync(station, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = _client ?? throw new InvalidOperationException("Not connected to a Chromecast.");
            var media = new Media
            {
                ContentUrl = url,
                ContentId = url,
                ContentType = contentType,
                StreamType = StreamType.Live,
                Metadata = new MediaMetadata
                {
                    MetadataType = MetadataType.Music,
                    Title = station.Name,
                    SubTitle = "RadioPit",
                    Images = Uri.TryCreate(station.IconUrl, UriKind.Absolute, out var icon) && icon.Scheme == "https"
                        ? [new Image { Url = icon.ToString() }] : [],
                },
            };
            await client.MediaChannel.LoadAsync(media).ConfigureAwait(false);
            Station = station;
            IsPlaying = true;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public async Task StopPlaybackAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is { } c) { try { await c.MediaChannel.StopAsync().ConfigureAwait(false); } catch (Exception e) { Log.Warn("cast stop: " + e.Message); } }
            IsPlaying = false;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>0–100, the TV's own volume.</summary>
    public async Task SetVolumeAsync(int volume)
    {
        if (_client is not { } c) return;
        try { await c.ReceiverChannel.SetVolume(Math.Clamp(volume, 0, 100) / 100.0).ConfigureAwait(false); }
        catch (Exception e) { Log.Warn("cast volume: " + e.Message); }
    }

    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DisconnectCoreAsync(stopApp: true).ConfigureAwait(false); }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    async Task DisconnectCoreAsync(bool stopApp)
    {
        var c = _client;
        _client = null; Device = null; Station = null; IsPlaying = false;
        if (c is null) return;
        try { if (stopApp) await c.ReceiverChannel.StopApplication().ConfigureAwait(false); } catch { }
        try { await c.DisconnectAsync().ConfigureAwait(false); } catch { }
    }

    void OnLost()
    {
        if (_client is null) return;
        Log.Info("cast: connection lost");
        _client = null; Device = null; Station = null; IsPlaying = false;
        Changed?.Invoke();
    }

    /// <summary>What the TV should open: playlists unwrapped and guarded (StreamResolver), http → RadioPit's https proxy.</summary>
    async Task<(string Url, string ContentType)> CastUrlAsync(Station station, CancellationToken ct)
    {
        var r = await resolver.ResolveAsync(station.Url, ct).ConfigureAwait(false);
        var uri = r.Uri.Scheme == Uri.UriSchemeHttps ? r.Uri : StreamResolver.ProxyUrl(r.Uri.ToString(), r.IsHls);
        if (r.IsHls) return (uri.ToString(), "application/x-mpegURL");
        var codec = (station.Codec ?? "").ToUpperInvariant();
        var path = r.Uri.AbsolutePath.ToLowerInvariant();
        var type = codec switch
        {
            "FLAC" => "audio/flac",
            "AAC" or "AAC+" or "HE-AAC" => "audio/aac",
            "OGG" or "VORBIS" or "OPUS" => "audio/ogg",
            _ when path.EndsWith(".flac") => "audio/flac",
            _ when path.EndsWith(".aac") => "audio/aac",
            _ when path.EndsWith(".ogg") || path.EndsWith(".opus") => "audio/ogg",
            _ => "audio/mpeg",
        };
        return (uri.ToString(), type);
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }
}
