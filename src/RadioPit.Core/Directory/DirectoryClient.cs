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
        bool Reverse = true, bool HideBroken = true, int Limit = 50, int Offset = 0);

    public Task<List<DirectoryStation>> SearchAsync(Query q, CancellationToken ct = default)
    {
        var sb = new StringBuilder("json/stations/search?");
        void Add(string k, object? v) { if (v is not null && v.ToString() != "") sb.Append(k).Append('=').Append(Uri.EscapeDataString(v.ToString()!)).Append('&'); }
        Add("name", q.Name); Add("tag", q.Tag); Add("countrycode", q.CountryCode); Add("language", q.Language);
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

    /// <summary>tags / countries / languages — cached for a day (docs ch. 7 "Please").</summary>
    public async Task<List<DirectoryFacet>> FacetAsync(string kind, int limit = 300, CancellationToken ct = default)
    {
        lock (_facetCache)
            if (_facetCache.TryGetValue(kind, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromDays(1)) return c.Items;
        var items = await Get<List<DirectoryFacet>>($"json/{kind}?order=stationcount&reverse=true&hidebroken=true&limit={limit}", ct).ConfigureAwait(false);
        lock (_facetCache) _facetCache[kind] = (DateTime.UtcNow, items);
        return items;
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
