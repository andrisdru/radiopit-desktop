using System.Net.Http.Json;
using System.Text;
using RadioPit.Core.Models;

namespace RadioPit.Core.Directory;

/// <summary>Station directory, radio-browser compatible, under /json (docs ch. 7). No key.</summary>
public sealed class DirectoryClient(HttpClient apiHttp)
{
    readonly Dictionary<string, (DateTime At, List<DirectoryFacet> Items)> _facetCache = new();

    public sealed record Query(string? Name = null, string? Tag = null, string? CountryCode = null,
        string? Language = null, string? Codec = null, int? BitrateMin = null, string Order = "votes",
        bool Reverse = true, bool HideBroken = true, int Limit = 50, int Offset = 0, string? TagList = null);

    public Task<List<DirectoryStation>> SearchAsync(Query q, CancellationToken ct = default)
    {
        var sb = new StringBuilder("json/stations/search?");
        void Add(string k, object? v) { if (v is not null && v.ToString() != "") sb.Append(k).Append('=').Append(Uri.EscapeDataString(v.ToString()!)).Append('&'); }
        Add("name", q.Name); Add("tag", q.Tag); Add("tagList", q.TagList); Add("countrycode", q.CountryCode); Add("language", q.Language);
        Add("codec", q.Codec); Add("bitrateMin", q.BitrateMin);
        Add("order", q.Order); Add("reverse", q.Reverse ? "true" : "false"); Add("hidebroken", q.HideBroken ? "true" : "false");
        Add("limit", Math.Clamp(q.Limit, 1, 100)); Add("offset", Math.Max(0, q.Offset));
        return Get<List<DirectoryStation>>(sb.ToString().TrimEnd('&'), ct);
    }

    public Task<List<DirectoryStation>> TopVoteAsync(int n = 50, CancellationToken ct = default) =>
        Get<List<DirectoryStation>>($"json/stations/topvote/{n}", ct);

    public Task<List<DirectoryStation>> ByTagExactAsync(string tag, CancellationToken ct = default) =>
        Get<List<DirectoryStation>>($"json/stations/bytagexact/{Uri.EscapeDataString(tag)}", ct);

    public Task<List<DirectoryStation>> ByUrlAsync(string url, CancellationToken ct = default) =>
        Get<List<DirectoryStation>>($"json/stations/byurl?url={Uri.EscapeDataString(url)}", ct);

    /// <summary>
    /// A logo for a station: the directory entry with the same stream address, else one with the same
    /// name. Only http(s) links; https preferred. Null when nothing fits.
    /// </summary>
    public async Task<string?> FindLogoAsync(string streamUrl, string? name, CancellationToken ct = default)
    {
        static string? Pick(IEnumerable<DirectoryStation> list) => list
            .Select(d => d.Favicon?.Trim())
            .Where(f => Security.UrlGuard.TryParse(f, out _))
            .OrderByDescending(f => f!.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        if (Security.UrlGuard.TryParse(streamUrl, out var u))
        {
            // The directory often lists the same stream under the other scheme.
            var other = new UriBuilder(u) { Scheme = u.Scheme == "https" ? "http" : "https", Port = u.IsDefaultPort ? -1 : u.Port }.Uri;
            foreach (var candidate in new[] { u, other })
            {
                var byUrl = await ByUrlAsync(candidate.ToString(), ct).ConfigureAwait(false);
                if (Pick(byUrl) is { } f) return f;
            }
        }
        if (!string.IsNullOrWhiteSpace(name) && name.Trim().Length >= 3)
        {
            var n = name.Trim();
            var byName = await SearchAsync(new Query(Name: n, Limit: 30), ct).ConfigureAwait(false);
            if (Pick(byName.Where(d => string.Equals(d.Name.Trim(), n, StringComparison.OrdinalIgnoreCase))) is { } exact) return exact;
            if (Pick(byName.Where(d => d.Name.Trim().StartsWith(n, StringComparison.OrdinalIgnoreCase))) is { } prefix) return prefix;
        }
        return null;
    }

    /// <summary>
    /// tags / countries / languages — cached for a day (docs ch. 7 "Please"). With <paramref name="filter"/> the server narrows
    /// the list to names containing it (json/tags/jazz), which is how a rare tag is found beyond the top <paramref name="limit"/>.
    /// </summary>
    public async Task<List<DirectoryFacet>> FacetAsync(string kind, int limit = 300, string? filter = null, CancellationToken ct = default)
    {
        filter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        var key = $"{kind}|{limit}|{filter?.ToLowerInvariant()}";
        lock (_facetCache)
            if (_facetCache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromDays(1)) return c.Items;
        var path = filter is null ? $"json/{kind}" : $"json/{kind}/{Uri.EscapeDataString(filter)}";
        var items = await Get<List<DirectoryFacet>>($"{path}?order=stationcount&reverse=true&hidebroken=true&limit={limit}", ct).ConfigureAwait(false);
        lock (_facetCache) _facetCache[key] = (DateTime.UtcNow, items);
        return items;
    }

    readonly Dictionary<string, DirectoryStation?> _lookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The directory entry for a stream address (the station's own details panel): the entry with the same address, or with the
    /// same address under the other scheme. Null when the directory does not know the stream. Remembered for the session.
    /// </summary>
    public async Task<DirectoryStation?> LookupAsync(string streamUrl, CancellationToken ct = default)
    {
        lock (_lookups) if (_lookups.TryGetValue(streamUrl, out var hit)) return hit;
        DirectoryStation? found = null;
        if (Security.UrlGuard.TryParse(streamUrl, out var u))
        {
            var other = new UriBuilder(u) { Scheme = u.Scheme == "https" ? "http" : "https", Port = u.IsDefaultPort ? -1 : u.Port }.Uri;
            foreach (var candidate in new[] { u, other })
            {
                var list = await ByUrlAsync(candidate.ToString(), ct).ConfigureAwait(false);
                found = list.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Name));
                if (found is not null) break;
            }
        }
        lock (_lookups) _lookups[streamUrl] = found;
        return found;
    }

    async Task<T> Get<T>(string path, CancellationToken ct)
    {
        using var resp = await apiHttp.GetAsync(path, ct).ConfigureAwait(false);
        await Api.RadioPitApi.EnsureOk(resp, ct).ConfigureAwait(false);
        return (await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct).ConfigureAwait(false))!;
    }

    public static Api.NewStation ToNewStation(DirectoryStation d, string? playlistId) =>
        new(d.Name.Trim(), d.PlayUrl.Trim(),
            playlistId,
            string.IsNullOrWhiteSpace(d.Favicon) ? null : d.Favicon,
            string.IsNullOrWhiteSpace(d.Codec) ? null : d.Codec.ToUpperInvariant(),
            d.Bitrate > 0 ? d.Bitrate : null);
}
