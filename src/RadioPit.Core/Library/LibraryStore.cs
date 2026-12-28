using System.Text.Json;
using RadioPit.Core.Api;
using RadioPit.Core.Models;

namespace RadioPit.Core.Library;

public sealed record PlaylistGroup(Playlist? Playlist, IReadOnlyList<Station> Stations)
{
    public const string UncategorizedName = "Uncategorized";
    public string Name => Playlist?.Name ?? UncategorizedName;
    public string? Id => Playlist?.Id;
}

public sealed record LibrarySnapshot(IReadOnlyList<Playlist> Playlists, IReadOnlyList<Station> Stations)
{
    public static readonly LibrarySnapshot Empty = new([], []);

    /// <summary>The server has sent this library. Before that a missing playlist means "not here yet", not "deleted":
    /// a socket update can arrive ahead of the first load, and offline there is no load at all.</summary>
    public bool IsLoaded { get; init; }

    /// <summary>The sidebar row to show ("*" = all stations, "-" = Uncategorized, otherwise a playlist id):
    /// <paramref name="key"/> if it is here, otherwise all stations, so a missing playlist hides nothing.</summary>
    public string RowToShow(string key) => Groups().Any(g => (g.Id ?? "-") == key) ? key : "*";

    /// <summary>docs ch. 2 "Reading": group by playlistId; null/unknown → Uncategorized; sort by order.</summary>
    public IReadOnlyList<PlaylistGroup> Groups()
    {
        var known = Playlists.Select(p => p.Id).ToHashSet();
        var groups = Playlists.OrderBy(p => p.Order)
            .Select(p => new PlaylistGroup(p, Stations.Where(s => s.PlaylistId == p.Id).OrderBy(s => s.Order).ToList()))
            .ToList();
        var rest = Stations.Where(s => s.PlaylistId is null || !known.Contains(s.PlaylistId)).OrderBy(s => s.Order).ToList();
        if (rest.Count > 0) groups.Add(new PlaylistGroup(null, rest));
        return groups;
    }

    public Station? FindStation(string? id) => id is null ? null : Stations.FirstOrDefault(s => s.Id == id);

    /// <summary>Apply a WebSocket update in place, idempotently (docs ch. 3).</summary>
    public LibrarySnapshot Apply(string type, JsonElement payload)
    {
        try
        {
            switch (type)
            {
                case "STATION_ADDED" or "STATION_UPDATED":
                    var s = payload.Deserialize<Station>(Json.Options);
                    return s is null ? this : this with { Stations = Stations.Where(x => x.Id != s.Id).Append(s).ToList() };
                case "STATION_DELETED":
                    var sid = payload.GetProperty("id").GetString();
                    return this with { Stations = Stations.Where(x => x.Id != sid).ToList() };
                case "STATIONS_REORDERED":
                    var so = payload.Deserialize<List<OrderItem>>(Json.Options)!.ToDictionary(o => o.Id, o => o.Order);
                    return this with { Stations = Stations.Select(x => so.TryGetValue(x.Id, out var o) ? x with { Order = o } : x).ToList() };
                case "PLAYLIST_ADDED" or "PLAYLIST_UPDATED":
                    var p = payload.Deserialize<Playlist>(Json.Options);
                    return p is null ? this : this with { Playlists = Playlists.Where(x => x.Id != p.Id).Append(p).ToList() };
                case "PLAYLIST_DELETED":
                    var pid = payload.GetProperty("id").GetString();
                    return this with
                    {
                        Playlists = Playlists.Where(x => x.Id != pid).ToList(),
                        Stations = Stations.Select(x => x.PlaylistId == pid ? x with { PlaylistId = null } : x).ToList(),
                    };
                case "PLAYLISTS_REORDERED":
                    var po = payload.Deserialize<List<OrderItem>>(Json.Options)!.ToDictionary(o => o.Id, o => o.Order);
                    return this with { Playlists = Playlists.Select(x => po.TryGetValue(x.Id, out var o) ? x with { Order = o } : x).ToList() };
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return this;
    }
}

/// <summary>
/// Holds the library. Applies socket updates immediately and also schedules a debounced
/// re-fetch (docs ch. 3 "Simplest correct approach"), so we are both snappy and correct.
/// </summary>
public sealed class LibraryStore(RadioPitApi api)
{
    readonly object _gate = new();
    CancellationTokenSource? _debounce;
    public LibrarySnapshot Current { get; private set; } = LibrarySnapshot.Empty;
    public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(1);
    public event Action<LibrarySnapshot>? Changed;
    public event Action<Exception>? RefreshFailed;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var pl = api.GetPlaylistsAsync(ct);
        var st = api.GetStationsAsync(ct);
        await Task.WhenAll(pl, st).ConfigureAwait(false);
        Set(new LibrarySnapshot(pl.Result, st.Result) { IsLoaded = true });
    }

    public void ApplyUpdate(string type, JsonElement payload)
    {
        Set(Current.Apply(type, payload));
        ScheduleRefresh();
    }

    public void ScheduleRefresh()
    {
        CancellationTokenSource cts;
        lock (_gate) { _debounce?.Cancel(); _debounce = cts = new CancellationTokenSource(); }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Debounce, cts.Token).ConfigureAwait(false);
                await RefreshAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { RefreshFailed?.Invoke(ex); }
        });
    }

    public void Set(LibrarySnapshot s)
    {
        Current = s;
        Changed?.Invoke(s);
    }

    public void Clear() => Set(LibrarySnapshot.Empty);
}
