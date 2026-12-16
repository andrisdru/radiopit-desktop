using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core.Api;
using RadioPit.Core.Library;
using RadioPit.Core.Models;

namespace RadioPit.Desktop.ViewModels;

public sealed partial class LibraryViewModel(MainViewModel main) : ViewModelBase
{
    readonly Dictionary<string, StationItemViewModel> _items = new();
    public ObservableCollection<StationGroupViewModel> Groups { get; } = [];
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _heading = "All stations";
    [ObservableProperty] private string _subheading = "";
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _hasNoStationsAtAll;
    [ObservableProperty] private Playlist? _currentPlaylist;

    partial void OnFilterChanged(string value) => Rebuild(main.Host.Library.Current);

    public IEnumerable<StationItemViewModel> AllItems => _items.Values;

    public void Rebuild(LibrarySnapshot s)
    {
        var seen = new HashSet<string>();
        StationItemViewModel Item(Station st)
        {
            seen.Add(st.Id);
            if (_items.TryGetValue(st.Id, out var vm)) { if (vm.Station != st) vm.Station = st; return vm; }
            return _items[st.Id] = new StationItemViewModel(main, st);
        }

        var key = main.SelectedPlaylistKey;
        var f = Filter.Trim();
        bool Match(Station st) => f.Length == 0 || st.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
            || st.Url.Contains(f, StringComparison.OrdinalIgnoreCase);
        var groups = s.Groups();
        Groups.Clear();
        foreach (var g in groups)
        {
            if (key != "*" && (g.Id ?? "-") != key) continue;
            var list = g.Stations.Where(Match).Select(Item).ToList();
            if (list.Count > 0 || key != "*") Groups.Add(new StationGroupViewModel(key == "*" ? g.Name : "", g.Id, list));
        }
        foreach (var gone in _items.Keys.Where(k => !seen.Contains(k) && s.FindStation(k) is null).ToList()) _items.Remove(gone);

        CurrentPlaylist = key is "*" or "-" ? null : s.Playlists.FirstOrDefault(p => p.Id == key);
        Heading = key == "*" ? "All stations" : CurrentPlaylist?.Name ?? PlaylistGroup.UncategorizedName;
        var count = Groups.Sum(g => g.Stations.Count);
        Subheading = count == 1 ? "1 station" : $"{count} stations";
        if (CurrentPlaylist?.IsPublic == true) Subheading += " · shared";
        HasNoStationsAtAll = s.Stations.Count == 0;
        IsEmpty = count == 0;
        main.Player.MarkCurrent();
    }

    [RelayCommand]
    async Task AddStationAsync()
    {
        var pl = main.SelectedPlaylistKey is "*" or "-" ? null : main.SelectedPlaylistKey;
        var r = await main.EditStationAsync("Add a station", "Add station", null, pl);
        if (r is null) return;
        await main.TryAsync(async () =>
        {
            var st = await main.Host.Api.AddStationAsync(new NewStation(r.Name, r.Url, r.PlaylistId, r.IconUrl));
            main.Host.Library.Set(main.Host.Library.Current with { Stations = [.. main.Host.Library.Current.Stations.Where(x => x.Id != st.Id), st] });
            main.ShowToast($"Added {st.Name}");
        }, "add the station");
    }

    public async Task EditStationAsync(Station s)
    {
        var r = await main.EditStationAsync("Edit station", "Save", s, s.PlaylistId);
        if (r is null) return;
        var icon = r.IconUrl == s.IconUrl ? IconChange.Keep : r.IconUrl is null ? IconChange.Remove : IconChange.Set(r.IconUrl);
        await main.TryAsync(async () =>
        {
            var st = await main.Host.Api.UpdateStationAsync(s.Id, r.Name, r.Url, r.PlaylistId, icon);
            main.Host.Library.Set(main.Host.Library.Current with { Stations = [.. main.Host.Library.Current.Stations.Where(x => x.Id != st.Id), st] });
        }, "save the station");
    }

    public async Task DeleteStationAsync(Station s)
    {
        if (!await main.ConfirmAsync("Delete station?", $"“{s.Name}” will be removed from your library on all your devices.", "Delete", danger: true)) return;
        await main.TryAsync(async () =>
        {
            await main.Host.Api.DeleteStationAsync(s.Id);
            main.Host.Library.Set(main.Host.Library.Current with { Stations = main.Host.Library.Current.Stations.Where(x => x.Id != s.Id).ToList() });
        }, "delete the station");
    }

    /// <summary>Move within its playlist; sends the new contiguous orders of that group (docs: sending all is fine).</summary>
    public Task MoveAsync(Station s, int delta)
    {
        var group = main.Host.Library.Current.Groups().FirstOrDefault(g => g.Stations.Any(x => x.Id == s.Id));
        if (group is null) return Task.CompletedTask;
        var i = group.Stations.ToList().FindIndex(x => x.Id == s.Id);
        return MoveToAsync(s, i + delta);
    }

    /// <summary>Drag and drop: put <paramref name="s"/> where <paramref name="target"/> is, in the same playlist (other playlists are ignored).</summary>
    public Task DropOnAsync(string draggedId, Station target)
    {
        var lib = main.Host.Library.Current;
        var group = lib.Groups().FirstOrDefault(g => g.Stations.Any(x => x.Id == target.Id));
        var moved = group?.Stations.FirstOrDefault(x => x.Id == draggedId);
        if (group is null || moved is null || moved.Id == target.Id) return Task.CompletedTask;
        return MoveToAsync(moved, group.Stations.ToList().FindIndex(x => x.Id == target.Id));
    }

    async Task MoveToAsync(Station s, int j)
    {
        var group = main.Host.Library.Current.Groups().FirstOrDefault(g => g.Stations.Any(x => x.Id == s.Id));
        if (group is null) return;
        var list = group.Stations.ToList();
        var i = list.FindIndex(x => x.Id == s.Id);
        if (j < 0 || j >= list.Count || j == i) return;
        list.RemoveAt(i);
        list.Insert(j, s);
        // keep the group's existing order values, just reassign them in the new sequence
        var orders = group.Stations.Select(x => x.Order).OrderBy(o => o).ToList();
        if (orders.Distinct().Count() != orders.Count) orders = Enumerable.Range(0, list.Count).Select(k => (double)(orders.Min() + k)).ToList();
        var items = list.Select((x, k) => new OrderItem(x.Id, orders[k])).ToList();
        var map = items.ToDictionary(o => o.Id, o => o.Order);
        main.Host.Library.Set(main.Host.Library.Current with { Stations = main.Host.Library.Current.Stations.Select(x => map.TryGetValue(x.Id, out var o) ? x with { Order = o } : x).ToList() });
        await main.TryAsync(() => main.Host.Api.ReorderStationsAsync(items), "reorder");
    }

    [RelayCommand]
    async Task NewPlaylistAsync()
    {
        var name = await main.PromptAsync("New playlist", null, "Create", watermark: "Playlist name");
        if (name is null) return;
        await main.TryAsync(async () =>
        {
            var p = await main.Host.Api.AddPlaylistAsync(name);
            main.Host.Library.Set(main.Host.Library.Current with { Playlists = [.. main.Host.Library.Current.Playlists.Where(x => x.Id != p.Id), p] });
            main.SelectPlaylist(p.Id);
        }, "create the playlist");
    }

    public async Task RenamePlaylistAsync(Playlist p)
    {
        var name = await main.PromptAsync("Rename playlist", null, "Rename", p.Name);
        if (name is null || name == p.Name) return;
        await main.TryAsync(async () =>
        {
            var np = await main.Host.Api.RenamePlaylistAsync(p.Id, name);
            main.Host.Library.Set(main.Host.Library.Current with { Playlists = main.Host.Library.Current.Playlists.Select(x => x.Id == np.Id ? np : x).ToList() });
        }, "rename the playlist");
    }

    public async Task DeletePlaylistAsync(Playlist p)
    {
        if (!await main.ConfirmAsync("Delete playlist?", $"“{p.Name}” will be deleted. Its stations are kept and move to Uncategorized.", "Delete playlist", danger: true)) return;
        await main.TryAsync(async () =>
        {
            await main.Host.Api.DeletePlaylistAsync(p.Id);
            main.Host.Library.ApplyUpdate("PLAYLIST_DELETED", System.Text.Json.JsonSerializer.SerializeToElement(new { id = p.Id }));
            if (main.SelectedPlaylistKey == p.Id) main.SelectPlaylist("*");
        }, "delete the playlist");
    }

    public async Task MovePlaylistAsync(Playlist p, int delta)
    {
        var list = main.Host.Library.Current.Playlists.OrderBy(x => x.Order).ToList();
        var i = list.FindIndex(x => x.Id == p.Id); var j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        var items = list.Select((x, k) => new OrderItem(x.Id, k)).ToList();
        main.Host.Library.Set(main.Host.Library.Current with { Playlists = list.Select((x, k) => x with { Order = k }).ToList() });
        await main.TryAsync(() => main.Host.Api.ReorderPlaylistsAsync(items), "reorder playlists");
    }

    public async Task ToggleShareAsync(Playlist p)
    {
        await main.TryAsync(async () =>
        {
            var np = await main.Host.Api.ToggleShareAsync(p.Id);
            main.Host.Library.Set(main.Host.Library.Current with { Playlists = main.Host.Library.Current.Playlists.Select(x => x.Id == np.Id ? np : x).ToList() });
            if (np.IsPublic && np.ShareToken is not null) await main.CopyAsync(RadioPitApi.ShareLink(np.ShareToken).ToString(), "Playlist shared — link copied");
            else main.ShowToast("Playlist is private again");
        }, "change sharing");
    }

    public async Task CopyShareLinkAsync(Playlist p)
    {
        var cur = main.Host.Library.Current.Playlists.FirstOrDefault(x => x.Id == p.Id) ?? p;
        if (!cur.IsPublic || cur.ShareToken is null) { await ToggleShareAsync(cur); return; }
        await main.CopyAsync(RadioPitApi.ShareLink(cur.ShareToken).ToString(), "Share link copied");
    }

    [RelayCommand]
    async Task ImportSharedAsync()
    {
        var input = await main.PromptAsync("Import a shared playlist", "Paste a RadioPit share link (https://radiopit.fm/share/…).", "Preview", watermark: "https://radiopit.fm/share/…");
        if (input is null) return;
        var token = RadioPitApi.ParseShareToken(input);
        if (token is null) { main.ShowToast("That isn't a RadioPit share link."); return; }
        PublicPlaylist? pub = null;
        if (!await main.TryAsync(async () => pub = await main.Host.Api.GetPublicPlaylistAsync(token), "open that playlist")) return;
        if (!await main.ConfirmAsync($"Import “{pub!.Name}”?", $"{pub.Stations.Count} stations will be copied into your library as a new playlist.", "Import")) return;
        await main.TryAsync(async () =>
        {
            var r = await main.Host.Api.ImportPlaylistAsync(token);
            await main.Host.Library.RefreshAsync();
            main.SelectPlaylist(r.Playlist.Id);
            main.ShowToast($"Imported {r.Stations.Count} stations");
        }, "import the playlist");
    }

    /// <summary>
    /// The web's "Copy Playlist URL": one read-only M3U link for the whole account (https://api.radiopit.fm/playlist/&lt;token&gt;.m3u),
    /// to open in VLC, Kodi, foobar2000 or mpv. It lists every station, not just the playlist on screen, and anyone who has the link can read the list.
    /// </summary>
    [RelayCommand]
    public Task CopyM3uLinkAsync() =>
        main.Host.PlaylistToken is { } t
            ? main.CopyAsync(RadioPitApi.M3uLink(t).ToString(), "M3U link copied — it lists all your stations; open it in VLC, Kodi, foobar2000…")
            : Task.Run(() => main.ShowToast("The M3U link isn't available yet — try again in a moment."));

    [RelayCommand] Task RefreshAsync() => main.TryAsync(() => main.Host.Library.RefreshAsync(), "refresh the library");

    [RelayCommand] void ClearFilter() => Filter = "";

    /// <summary>The stations on screen, as an extended M3U file (the web's "Export M3U").</summary>
    [RelayCommand]
    async Task ExportM3uAsync()
    {
        var list = Groups.SelectMany(g => g.Stations).Select(i => i.Station).ToList();
        if (list.Count == 0 || main.SaveTextFile is null) return;
        var sb = new System.Text.StringBuilder("#EXTM3U\n");
        foreach (var st in list)
        {
            var name = st.Name.Replace('\n', ' ').Replace('\r', ' ').Replace(",", " ");
            var logo = st.IconUrl is { Length: > 0 } l && !l.Contains('"') ? $" tvg-logo=\"{l}\"" : "";
            sb.Append("#EXTINF:-1").Append(logo).Append(',').Append(name).Append('\n').Append(st.Url.Trim()).Append('\n');
        }
        var file = string.Concat(Heading.Split(Path.GetInvalidFileNameChars())).Trim();
        try
        {
            if (await main.SaveTextFile((file.Length == 0 ? "RadioPit" : file) + ".m3u", sb.ToString()))
                main.ShowToast(list.Count == 1 ? "Exported 1 station" : $"Exported {list.Count} stations");
        }
        catch (Exception e) { Core.Log.Warn("export: " + e.Message); main.ShowToast("Couldn't save the file."); }
    }

    [ObservableProperty] private bool _isFindingLogos;

    /// <summary>Looks up a directory logo for every station on screen that has none, and saves it.</summary>
    [RelayCommand]
    async Task FindMissingLogosAsync()
    {
        if (IsFindingLogos) return;
        var missing = Groups.SelectMany(g => g.Stations).Select(i => i.Station).Where(s => string.IsNullOrWhiteSpace(s.IconUrl)).ToList();
        if (missing.Count == 0) { main.ShowToast("Every station here already has a logo."); return; }
        IsFindingLogos = true;
        var found = 0;
        try
        {
            main.ShowToast($"Looking up logos for {missing.Count} stations…");
            foreach (var s in missing)
            {
                string? logo = null;
                try { logo = await main.Host.Directory.FindLogoAsync(s.Url, s.Name); } catch (Exception e) { Core.Log.Warn("logo lookup: " + e.Message); }
                if (logo is null) continue;
                var ok = await main.TryAsync(async () =>
                {
                    var st = await main.Host.Api.UpdateStationAsync(s.Id, s.Name, s.Url, s.PlaylistId, IconChange.Set(logo));
                    main.Host.Library.Set(main.Host.Library.Current with { Stations = [.. main.Host.Library.Current.Stations.Select(x => x.Id == st.Id ? st : x)] });
                }, "save the logo");
                if (ok) found++;
            }
        }
        finally { IsFindingLogos = false; }
        var left = missing.Count - found;
        main.ShowToast(found == 0 ? "No logos found in the station directory." : $"Added {found} logo{(found == 1 ? "" : "s")}" + (left > 0 ? $" · {left} not found" : ""));
    }
}
