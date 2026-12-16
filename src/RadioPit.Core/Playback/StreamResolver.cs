using RadioPit.Core.Security;

namespace RadioPit.Core.Playback;

public sealed record ResolvedStream(Uri Uri, bool IsHls, bool ViaProxy, string? Note = null);

/// <summary>
/// Turns a station url into something the decoder can open: guard checks on the URL and on every
/// redirect, .pls/.m3u unwrapped, HLS detected. Also builds the RadioPit proxy fallback URLs (docs ch. 5).
/// </summary>
public sealed class StreamResolver(HttpClient untrusted)
{
    public static Uri ProxyUrl(string streamUrl, bool hls) =>
        new(ClientInfo.WebBase, (hls ? "hls-proxy?url=" : "proxy?url=") + Uri.EscapeDataString(streamUrl));

    /// <summary>
    /// "Play through proxy": nothing is contacted from this PC, so the station never sees the listener's address.
    /// Only the scheme and a literal IP are checked here; RadioPit's /proxy unwraps .pls/.m3u, follows redirects
    /// and refuses private addresses itself. HLS is recognised by its address only (.m3u8).
    /// </summary>
    public ResolvedStream ResolveForProxy(string url)
    {
        if (!UrlGuard.TryParse(url, out var uri))
            throw new BlockedUrlException("This station's address is not an http or https link.");
        var blocked = UrlGuard.CheckLiteral(uri);
        if (blocked is not null) throw new BlockedUrlException(blocked);
        return new ResolvedStream(uri, PlaylistParsers.LooksLikeHls(uri, null), ViaProxy: true);
    }

    public async Task<ResolvedStream> ResolveAsync(string url, CancellationToken ct)
    {
        if (!UrlGuard.TryParse(url, out var uri))
            throw new BlockedUrlException("This station's address is not an http or https link.");

        for (var depth = 0; depth < 3; depth++)
        {
            var blocked = await UrlGuard.CheckAsync(uri, ct).ConfigureAwait(false);
            if (blocked is not null) throw new BlockedUrlException(blocked);

            if (PlaylistParsers.LooksLikeHls(uri, null)) return new ResolvedStream(uri, true, false);

            // Probe: follow redirects ourselves (each hop guarded), read headers only.
            HttpResponseMessage resp;
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(8));
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("Icy-MetaData", "0");
                resp = await untrusted.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            }
            catch (BlockedUrlException) { throw; }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // e.g. "ICY 200 OK" status lines .NET cannot parse, or a refused port.
                // Let the decoder try the (already guarded) URL; proxy fallback covers the rest.
                return new ResolvedStream(uri, false, false, "probe failed");
            }

            using (resp)
            {
                var final = resp.RequestMessage?.RequestUri ?? uri;
                var ctype = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (final != uri)
                {
                    var b2 = await UrlGuard.CheckAsync(final, ct).ConfigureAwait(false);
                    if (b2 is not null) throw new BlockedUrlException(b2);
                }
                if (PlaylistParsers.LooksLikeHls(final, ctype)) return new ResolvedStream(final, true, false);

                var isPls = PlaylistParsers.LooksLikePls(final, ctype);
                var isM3u = !isPls && PlaylistParsers.LooksLikeM3u(final, ctype);
                if (!isPls && !isM3u) return new ResolvedStream(final, false, false);

                var text = await ReadSmallAsync(resp, 64 * 1024, ct).ConfigureAwait(false);
                if (isM3u && text.Contains("#EXT-X-", StringComparison.Ordinal)) return new ResolvedStream(final, true, false);
                var inner = isPls ? PlaylistParsers.ParsePls(text) : PlaylistParsers.ParseM3u(text);
                if (inner is null || !Uri.TryCreate(final, inner, out var next) || !UrlGuard.IsAllowedScheme(next))
                    throw new BlockedUrlException("The station's playlist file has no playable address.");
                uri = next;
            }
        }
        throw new BlockedUrlException("Too many nested playlist files.");
    }

    static async Task<string> ReadSmallAsync(HttpResponseMessage resp, int max, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[max];
        var total = 0;
        int n;
        while (total < max && (n = await s.ReadAsync(buf.AsMemory(total, max - total), ct).ConfigureAwait(false)) > 0) total += n;
        return System.Text.Encoding.UTF8.GetString(buf, 0, total);
    }
}
