using System.Net.Http.Json;
using System.Text.Json;
using RadioPit.Core.Api;

namespace RadioPit.Core.Playback;

/// <summary>
/// Song title from the API (docs ch. 5 "Now playing"): poll every 15 s while playing,
/// stop after three empty answers. Used when the decoder doesn't expose ICY titles
/// (proxy, or the stream has none in-band).
/// </summary>
public sealed class IcyMetaPoller(RadioPitApi api)
{
    CancellationTokenSource? _cts;
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);
    public event Action<string>? TitleChanged;
    public event Action<string?, string?>? StreamInfo; // bitrate, format
    public bool Running => _cts is not null;

    public void Start(string streamUrl)
    {
        Stop();
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            var empties = 0;
            string? last = null;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var m = await api.GetIcyMetaAsync(streamUrl, cts.Token).ConfigureAwait(false);
                    if (m.Bitrate is not null || m.Format is not null) StreamInfo?.Invoke(m.Bitrate, m.Format);
                    if (string.IsNullOrWhiteSpace(m.Title)) { if (++empties >= 3) break; }
                    else
                    {
                        empties = 0;
                        if (m.Title != last) { last = m.Title; TitleChanged?.Invoke(m.Title!); }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (RadioPitApiException e) when (e.Status == System.Net.HttpStatusCode.Forbidden) { break; } // Blocked target
                catch { if (++empties >= 3) break; }
                try { await Task.Delay(Interval, cts.Token).ConfigureAwait(false); } catch { break; }
            }
        });
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }
}

/// <summary>Cover art from the iTunes Search API (docs ch. 5 "Cover art"). User can switch it off.</summary>
public sealed class CoverArtService(HttpClient untrusted)
{
    readonly Dictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static string SearchTerm(string title)
    {
        var t = title.Replace(" - ", " ").Trim();
        return t.Length > 80 ? t[..80] : t;
    }

    public async Task<string?> FindAsync(string title, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        lock (_cache) if (_cache.TryGetValue(title, out var hit)) return hit;
        string? art = null;
        try
        {
            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(SearchTerm(title))}&media=music&limit=1";
            var doc = await untrusted.GetFromJsonAsync<JsonElement>(url, ct).ConfigureAwait(false);
            if (doc.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 0
                && r[0].TryGetProperty("artworkUrl100", out var a) && a.GetString() is { } s)
                art = s.Replace("100x100bb", "300x300bb");
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        lock (_cache) { if (_cache.Count > 500) _cache.Clear(); _cache[title] = art; }
        return art;
    }

    /// <summary>History accepts only https on *.mzstatic.com (docs ch. 6).</summary>
    public static bool IsHistoryArtUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
        && (u.Host.Equals("mzstatic.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Writes history rows on title change if the account allows it (docs ch. 6).</summary>
public sealed class HistoryWriter(RadioPitApi api, CoverArtService art)
{
    string? _lastKey;
    public bool SaveHistory { get; set; } = true;
    public bool CoverArtEnabled { get; set; } = true;
    public event Action? Written;

    public static bool IsRealTitle(string? title, string stationName)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var t = title.Trim();
        if (t.Length < 2 || t == "-" ) return false;
        if (t.Equals(stationName.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        // Station names often repeat as "Station - slogan" between songs
        var n = stationName.Split(['–', '-', '|'], 2)[0].Trim();
        if (n.Length >= 4 && t.StartsWith(n, StringComparison.OrdinalIgnoreCase) && !t.Contains(" - ")) return false;
        return true;
    }

    public async Task<string?> OnTitleAsync(string? stationId, string stationName, string stationUrl, string title, CancellationToken ct = default)
    {
        string? artUrl = null;
        var artTask = CoverArtEnabled ? art.FindAsync(title, ct) : Task.FromResult<string?>(null);
        if (SaveHistory && IsRealTitle(title, stationName))
        {
            var key = stationUrl + "\n" + title;
            if (key != _lastKey)
            {
                _lastKey = key;
                try
                {
                    var entry = await api.AddHistoryAsync(stationId, stationName, stationUrl, title, ct).ConfigureAwait(false);
                    artUrl = await artTask.ConfigureAwait(false);
                    if (artUrl is not null && CoverArtService.IsHistoryArtUrl(artUrl) && string.IsNullOrEmpty(entry.ArtworkUrl))
                        await api.SetHistoryArtAsync(entry.Id, artUrl, ct).ConfigureAwait(false);
                    Written?.Invoke();
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
        }
        return artUrl ?? await artTask.ConfigureAwait(false);
    }
}
