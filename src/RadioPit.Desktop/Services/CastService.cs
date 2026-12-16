using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RadioPit.Core;
using RadioPit.Core.Api;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Core.Security;
using Sharpcaster;
using Sharpcaster.Channels;
using Sharpcaster.Models;
using Sharpcaster.Models.Media;

namespace RadioPit.Desktop.Services;

public sealed record CastDevice(string Name, string? Model, ChromecastReceiver Receiver)
{
    public string Id => Receiver.DeviceUri.ToString();
}

/// <summary>
/// Chromecast output through RadioPit's own receiver (<see cref="ClientInfo.CastReceiverAppId"/>, the same page the
/// web player and the Android app cast to): it shows the song title and cover art on the TV, reconnects a dropped
/// stream itself, and — with a history ticket — records the songs for the account. If that receiver cannot be
/// launched (not published, no internet on the TV) Google's Default Media Receiver is used instead. The TV fetches the
/// stream itself; plain-http streams go through RadioPit's https proxy because the receiver page is served over https.
/// </summary>
public sealed class CastService(StreamResolver resolver, RadioPitApi api, HttpClient web, Func<bool> saveHistory, Func<bool> proxyAll) : IAsyncDisposable
{
    readonly SemaphoreSlim _gate = new(1, 1);
    ChromecastClient? _client;
    int _requestId = 90_000; // far from Sharpcaster's own counter, so a raw LOAD never collides with one of its requests

    public CastDevice? Device { get; private set; }
    public Station? Station { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool IsConnected => _client is not null && Device is not null;
    /// <summary>The receiver app that is running on the TV (RadioPit's or Google's default).</summary>
    public string? ReceiverAppId { get; private set; }
    public bool UsesRadioPitReceiver => ReceiverAppId == ClientInfo.CastReceiverAppId;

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
            ReceiverAppId = await LaunchReceiverAsync(client).ConfigureAwait(false);
            client.Disconnected += (_, _) => OnLost();
            _client = client;
            Device = device;
            Log.Info($"cast: connected to {device.Model ?? "device"}, receiver {ReceiverAppId}");
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>RadioPit's receiver first; Google's default one when that fails to start. Returns the app id that runs.</summary>
    static async Task<string> LaunchReceiverAsync(ChromecastClient client)
    {
        foreach (var appId in new[] { ClientInfo.CastReceiverAppId, ClientInfo.CastDefaultReceiverAppId })
        {
            try
            {
                var status = await client.LaunchApplicationAsync(appId, false).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (status?.Application?.AppId == appId || client.ChromecastStatus?.Application?.AppId == appId) return appId;
                Log.Warn($"cast: launching {appId} did not start it");
            }
            catch (Exception e) { Log.Warn($"cast: launching {appId} failed: {e.Message}"); }
        }
        throw new InvalidOperationException("The Chromecast could not start a receiver app.");
    }

    public async Task PlayAsync(Station station, CancellationToken ct = default)
    {
        var (url, contentType) = await PlanAsync(station, ct).ConfigureAwait(false);
        var history = UsesRadioPitReceiver && saveHistory() ? await HistoryBlockAsync(station, ct).ConfigureAwait(false) : null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = _client ?? throw new InvalidOperationException("Not connected to a Chromecast.");
            var icon = Uri.TryCreate(station.IconUrl, UriKind.Absolute, out var u) && u.Scheme == "https" ? u.ToString() : null;
            var loaded = false;
            if (history is not null)
            {
                try { await LoadWithHistoryAsync(client, url.ToString(), contentType, station.Name, icon, history).ConfigureAwait(false); loaded = true; }
                catch (Exception e) { Log.Warn("cast: load with history ticket failed, loading without: " + e.Message); }
            }
            if (!loaded)
            {
                var media = new Media
                {
                    ContentUrl = url.ToString(),
                    ContentId = url.ToString(),
                    ContentType = contentType,
                    StreamType = StreamType.Live,
                    Metadata = new MediaMetadata
                    {
                        MetadataType = MetadataType.Music,
                        Title = station.Name,
                        SubTitle = "RadioPit",
                        Images = icon is null ? [] : [new Image { Url = icon }],
                    },
                };
                await client.MediaChannel.LoadAsync(media).ConfigureAwait(false);
            }
            Station = station;
            IsPlaying = true;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>
    /// The receiver reads the history ticket from the LOAD *request's* customData (media.customData would be echoed to every
    /// sender that joins the session). Sharpcaster's public LoadAsync cannot set it, so this sends the same LOAD message
    /// itself, through a MediaChannel subclass that can reach the protected send method. Throws when the TV answers with an error.
    /// </summary>
    async Task LoadWithHistoryAsync(ChromecastClient client, string url, string contentType, string name, string? icon, JsonObject history)
    {
        var app = client.ChromecastStatus?.Application ?? throw new InvalidOperationException("No receiver session.");
        var metadata = new JsonObject { ["metadataType"] = 3, ["title"] = name, ["subtitle"] = "RadioPit" };
        if (icon is not null) metadata["images"] = new JsonArray(new JsonObject { ["url"] = icon });
        var id = Interlocked.Increment(ref _requestId);
        var load = new JsonObject
        {
            ["type"] = "LOAD",
            ["requestId"] = id,
            ["sessionId"] = app.SessionId,
            ["media"] = new JsonObject { ["contentId"] = url, ["contentUrl"] = url, ["streamType"] = "LIVE", ["contentType"] = contentType, ["metadata"] = metadata },
            ["autoplay"] = true,
            ["customData"] = new JsonObject { ["history"] = history },
        };
        var channel = new RawMediaChannel(NullLogger.Instance) { Client = client };
        var reply = await channel.SendRaw(id, load.ToJsonString(), app.TransportId).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var type = JsonNode.Parse(reply)?["type"]?.GetValue<string>();
        if (type is "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST" or "INVALID_PLAYER_STATE") throw new InvalidOperationException("The TV answered " + type);
    }

    sealed class RawMediaChannel(ILogger logger) : MediaChannel(logger)
    {
        public Task<string> SendRaw(int requestId, string json, string destinationId) => SendAsync(requestId, json, destinationId);
    }

    /// <summary>
    /// A fresh ticket per cast (the TV then gets the whole day), in the shape the receiver expects. Null when it cannot be had
    /// within a few seconds — the cast starts either way, just without history from the TV.
    /// </summary>
    async Task<JsonObject?> HistoryBlockAsync(Station station, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var t = await api.CreateCastTicketAsync(cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(t.Ticket)) return null;
            return new JsonObject
            {
                ["ticket"] = t.Ticket,
                ["stationId"] = RemoteValidation.IsObjectId(station.Id) ? station.Id : null,
                ["stationName"] = station.Name,
                ["stationUrl"] = station.Url,
            };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warn("cast ticket: " + e.Message);
            return null;
        }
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
        _client = null; Device = null; Station = null; IsPlaying = false; ReceiverAppId = null;
        if (c is null) return;
        try { if (stopApp) await c.ReceiverChannel.StopApplication().ConfigureAwait(false); } catch { }
        try { await c.DisconnectAsync().ConfigureAwait(false); } catch { }
    }

    void OnLost()
    {
        if (_client is null) return;
        Log.Info("cast: connection lost");
        _client = null; Device = null; Station = null; IsPlaying = false; ReceiverAppId = null;
        Changed?.Invoke();
    }

    /// <summary>
    /// What the TV should open. Playlists are unwrapped and guarded (StreamResolver) — unless "Play through proxy" is on, then the
    /// station is never contacted from this PC. HLS goes to /hls-proxy, /fmp4-stream or /aac-stream by what the stream really is
    /// (as in the web player and the Android app). Plain http streams, or every plain stream with the proxy setting, go through /proxy.
    /// </summary>
    async Task<(Uri Url, string ContentType)> PlanAsync(Station station, CancellationToken ct)
    {
        var viaProxy = proxyAll();
        var r = viaProxy ? resolver.ResolveForProxy(station.Url) : await resolver.ResolveAsync(station.Url, ct).ConfigureAwait(false);
        if (r.IsHls)
        {
            // Hand the receiver the station's own master playlist (not a resolved variant, which may carry a token that expires).
            var hlsUrl = UrlGuard.TryParse(station.Url, out var su) && PlaylistParsers.LooksLikeHls(su, null) ? station.Url : r.Uri.ToString();
            return CastStreams.ForHls(hlsUrl, await CastStreams.DetectAsync(web, hlsUrl, ct).ConfigureAwait(false));
        }
        var uri = viaProxy || r.Uri.Scheme != Uri.UriSchemeHttps ? StreamResolver.ProxyUrl(r.Uri.ToString(), hls: false) : r.Uri;
        return (uri, CastStreams.PlainContentType(station.Codec, r.Uri.AbsolutePath));
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }
}
