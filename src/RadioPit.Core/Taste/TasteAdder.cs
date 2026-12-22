using RadioPit.Core.Api;
using RadioPit.Core.Directory;
using RadioPit.Core.Library;
using RadioPit.Core.Models;

namespace RadioPit.Core.Taste;

/// <summary>
/// Saves the ticked stations: one playlist per group (an existing one of that name is reused), one station at a time.
///
/// The library is updated between awaits without <c>ConfigureAwait(false)</c> on purpose, so a caller on the UI thread stays there.
/// </summary>
public sealed class TasteAdder(RadioPitApi api, LibraryStore library)
{
    /// <summary>
    /// Returns how many stations were saved. One that fails is skipped. <paramref name="stop"/> means "add no more": it is
    /// checked between requests and never aborts one, so what the server did make is always known and no empty playlist is left.
    /// </summary>
    /// <param name="progress">(number of the station being added, how many in all)</param>
    /// <param name="saved">(the pick, the station the server made of it)</param>
    public async Task<int> AddAsync(IReadOnlyList<TasteGroup> groups, Action<int, int>? progress = null,
        Action<DirectoryStation, Station>? saved = null, CancellationToken stop = default)
    {
        var total = groups.Sum(g => g.Stations.Count);
        int added = 0, done = 0;
        foreach (var group in groups)
        {
            if (stop.IsCancellationRequested) break;
            if (group.Stations.Count == 0) continue;
            var playlistId = library.Current.Playlists.FirstOrDefault(p => p.Name == group.Name)?.Id;
            var created = false;
            if (playlistId is null)
            {
                try
                {
                    var p = await api.AddPlaylistAsync(group.Name);
                    library.Set(library.Current with { Playlists = [.. library.Current.Playlists.Where(x => x.Id != p.Id), p] });
                    playlistId = p.Id;
                    created = true;
                }
                catch (Exception e) { Log.Warn("taste: add playlist: " + e.Message); }   // the stations are still added, in no playlist
            }

            var inGroup = 0;
            foreach (var pick in group.Stations)
            {
                if (stop.IsCancellationRequested) break;
                progress?.Invoke(++done, total);
                try
                {
                    var st = await api.AddStationAsync(ToNewStation(pick, playlistId));
                    library.Set(library.Current with { Stations = [.. library.Current.Stations.Where(x => x.Id != st.Id), st] });
                    added++; inGroup++;
                    saved?.Invoke(pick, st);
                }
                catch (Exception e) { Log.Warn("taste: add station: " + e.Message); }
            }

            // Stopped, or every station failed: take the playlist made just now away again.
            if (created && inGroup == 0) await RemovePlaylistAsync(playlistId!);
        }
        return added;
    }

    async Task RemovePlaylistAsync(string id)
    {
        try
        {
            await api.DeletePlaylistAsync(id);
            library.Set(library.Current with { Playlists = library.Current.Playlists.Where(x => x.Id != id).ToList() });
        }
        catch (Exception e) { Log.Warn("taste: remove empty playlist: " + e.Message); }
    }

    /// <summary>Like adding from Discover, plus the stream info, and marked as added by the picker.</summary>
    public static NewStation ToNewStation(DirectoryStation d, string? playlistId) =>
        DirectoryClient.ToNewStation(d, playlistId) with { Lossless = IsLossless(d), AutoAdded = true };

    /// <summary>The web player's rule for calling a directory entry lossless.</summary>
    public static bool IsLossless(DirectoryStation d)
    {
        var codec = (d.Codec ?? "").Trim().ToUpperInvariant();
        var claimed = (d.Tags ?? "").ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries).Any(t => t is "lossless" or "flac");
        return codec switch
        {
            "FLAC" => true,
            "OGG" => d.Bitrate >= 700 || claimed,
            "" or "UNKNOWN" => claimed,
            _ => false,
        };
    }
}
