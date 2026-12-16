using System.Text.RegularExpressions;

namespace RadioPit.Core.Playback;

public enum HlsFlavor { TransportStream, Fmp4, RawAac }

/// <summary>
/// What a Chromecast receiver can be handed for an HLS station. Port of the web player's resolveCastUrl()
/// (web/public/app.js) and the Android app's castStation(): TS-based HLS goes through /hls-proxy, fMP4/CMAF and
/// raw ADTS AAC are turned into one continuous stream by /fmp4-stream and /aac-stream. All of it runs against
/// RadioPit's own proxy, so nothing here contacts the station.
/// </summary>
public static partial class CastStreams
{
    [GeneratedRegex(@"\.m4s", RegexOptions.IgnoreCase)] private static partial Regex M4sRegex();
    [GeneratedRegex(@"\.aac", RegexOptions.IgnoreCase)] private static partial Regex AacRegex();

    /// <summary>Decide the flavour from a media playlist's text (a master playlist says nothing about its segments).</summary>
    public static HlsFlavor ClassifyHls(string mediaPlaylist)
    {
        if (mediaPlaylist.Contains("#EXT-X-MAP", StringComparison.Ordinal) || M4sRegex().IsMatch(mediaPlaylist)) return HlsFlavor.Fmp4;
        if (AacRegex().IsMatch(mediaPlaylist)) return HlsFlavor.RawAac;
        return HlsFlavor.TransportStream;
    }

    /// <summary>The first variant of a master playlist, if the text is one. Relative lines are made absolute against the web host.</summary>
    public static Uri? FirstVariant(string playlist)
    {
        if (!playlist.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal)) return null;
        var line = playlist.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        if (line is null || !Uri.TryCreate(ClientInfo.WebBase, line, out var variant)) return null;
        // hls-proxy wraps audio-only CMAF in a synthetic master; _media=1 asks for the real media playlist instead.
        if (variant.AbsolutePath == "/hls-proxy" && !variant.Query.Contains("_media=1", StringComparison.Ordinal))
            variant = new UriBuilder(variant) { Query = variant.Query.TrimStart('?') + "&_media=1" }.Uri;
        return variant.Host.Equals(ClientInfo.WebBase.Host, StringComparison.OrdinalIgnoreCase) ? variant : null;
    }

    public static Uri HlsProxy(string stationUrl) => new(ClientInfo.WebBase, "hls-proxy?url=" + Uri.EscapeDataString(stationUrl));

    /// <summary>Look at the stream through /hls-proxy and report its flavour. Any failure means plain TS HLS, like the web.</summary>
    public static async Task<HlsFlavor> DetectAsync(HttpClient http, string stationUrl, CancellationToken ct = default)
    {
        try
        {
            var text = await http.GetStringAsync(HlsProxy(stationUrl), ct).ConfigureAwait(false);
            if (FirstVariant(text) is { } variant)
            {
                try { text = await http.GetStringAsync(variant, ct).ConfigureAwait(false); } catch (HttpRequestException) { }
            }
            return ClassifyHls(text);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { return HlsFlavor.TransportStream; }
    }

    public static (Uri Url, string ContentType) ForHls(string stationUrl, HlsFlavor flavor) => flavor switch
    {
        HlsFlavor.Fmp4 => (new Uri(ClientInfo.WebBase, "fmp4-stream?url=" + Uri.EscapeDataString(stationUrl)), "audio/mp4"),
        HlsFlavor.RawAac => (new Uri(ClientInfo.WebBase, "aac-stream?url=" + Uri.EscapeDataString(stationUrl)), "audio/aac"),
        _ => (HlsProxy(stationUrl), "application/x-mpegURL"),
    };

    /// <summary>MIME type for a plain (non-HLS) stream from what the station says about its codec, then its address.</summary>
    public static string PlainContentType(string? codec, string path)
    {
        path = path.ToLowerInvariant();
        return (codec ?? "").ToUpperInvariant() switch
        {
            "FLAC" => "audio/flac",
            "AAC" or "AAC+" or "HE-AAC" => "audio/aac",
            "OGG" or "VORBIS" or "OPUS" => "audio/ogg",
            _ when path.EndsWith(".flac") => "audio/flac",
            _ when path.EndsWith(".aac") => "audio/aac",
            _ when path.EndsWith(".ogg") || path.EndsWith(".opus") => "audio/ogg",
            _ => "audio/mpeg",
        };
    }
}
