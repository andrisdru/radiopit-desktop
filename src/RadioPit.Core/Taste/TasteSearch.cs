using RadioPit.Core.Directory;
using RadioPit.Core.Models;
using RadioPit.Core.Security;

namespace RadioPit.Core.Taste;

/// <summary>Stations offered under one heading; adding them makes a playlist of this name.</summary>
public sealed record TasteGroup(string Name, IReadOnlyList<DirectoryStation> Stations);

/// <summary>The answer to Find. <see cref="Status"/> is a line to show under the box, empty when there is nothing to say.</summary>
public sealed record TasteFound(IReadOnlyList<TasteGroup> Groups, string Status);

/// <summary>
/// Finds what to offer. Chips are answered by the station directory alone (no AI). Typed words also go to Ask AI, catalogue
/// only, and what it matched keeps a group of its own.
/// </summary>
public sealed class TasteSearch(DirectoryClient directory, AiSearchClient ai)
{
    public const int PerGenre = 8;      // offered under each chosen chip
    public const int PerTag = 30;       // asked of the directory, to spare for duplicates
    public const int AiMax = 16;        // asked of Ask AI for typed words
    public const string PicksPlaylist = "My Picks";

    /// <summary>
    /// Never throws for a failed search (that is an empty answer with a status); cancelling does throw.
    /// <paramref name="libraryUrls"/> are the stream addresses already saved: those are not offered again.
    /// </summary>
    public async Task<TasteFound> FindAsync(TasteRequest request, IReadOnlySet<string> libraryUrls,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        List<DirectoryStation>? matched = null;   // what Ask AI found for the typed words
        var problem = "";
        if (request.Words is { } words)
        {
            IReadOnlyList<DirectoryStation>? picks = null;
            problem = "AI search ended without an answer.";
            await foreach (var ev in ai.AskAsync(words, ct, web: false, max: AiMax).ConfigureAwait(false))
            {
                switch (ev)
                {
                    case AiProgress p: progress?.Invoke(p.Text); break;
                    case AiFailed f: problem = f.Message; break;
                    case AiResult r:
                        picks = r.Picks;
                        problem = string.IsNullOrWhiteSpace(r.Message) ? "Nothing matched. Try other words." : r.Message.Trim();
                        break;
                }
            }
            if (picks is { Count: > 0 })
            {
                matched = picks.Where(s => !InLibrary(s, libraryUrls)).ToList();
                problem = "";
                if (matched.Count == 0) { matched = null; problem = "You already have what matched."; }
            }
        }

        // Then each chip's own stations (also the fallback when Ask AI is busy, out of budget or found nothing).
        // A failure here must not lose what the AI found.
        IReadOnlyList<IReadOnlyList<DirectoryStation>> lists = [];
        if (request.Genres.Count > 0)
        {
            try { lists = await CatalogueAsync(request.Genres, libraryUrls, matched ?? [], ct).ConfigureAwait(false); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Warn("taste search: " + e.Message);
                if (matched is null) return new TasteFound([], "The station directory isn't reachable right now.");
            }
        }
        ct.ThrowIfCancellationRequested();

        var groups = request.Genres
            .Select((g, i) => new TasteGroup(g.Label, i < lists.Count ? lists[i] : []))
            .ToList();
        if (matched is not null) groups.Insert(0, new TasteGroup(PicksPlaylist, matched));
        groups.RemoveAll(g => g.Stations.Count == 0);

        var status = groups.Count == 0 ? (problem.Length > 0 ? problem : "Nothing new matched. Try other choices.")
            : problem.Length > 0 ? $"{problem} These are from your chips." : "";
        return new TasteFound(groups, status);
    }

    // One list of stations per chosen chip, most-voted first. A station goes under the first chip that finds it;
    // `have` are already on offer under another name.
    async Task<IReadOnlyList<IReadOnlyList<DirectoryStation>>> CatalogueAsync(IReadOnlyList<TasteGenre> genres,
        IReadOnlySet<string> libraryUrls, IReadOnlyList<DirectoryStation> have, CancellationToken ct)
    {
        var found = await Task.WhenAll(genres.Select(g => directory.SearchAsync(
            new DirectoryClient.Query(TagList: g.Tag, Order: "votes", Reverse: true, HideBroken: true, Limit: PerTag), ct)))
            .ConfigureAwait(false);
        var seen = have.Select(s => s.PlayUrl.Trim()).ToHashSet();
        return found.Select(list =>
        {
            var fresh = new List<DirectoryStation>();
            foreach (var s in list)
            {
                if (fresh.Count == PerGenre) break;
                var url = s.PlayUrl.Trim();
                if (string.IsNullOrWhiteSpace(s.Name) || !UrlGuard.TryParse(url, out _) || InLibrary(s, libraryUrls)) continue;
                if (seen.Add(url)) fresh.Add(s);
            }
            return (IReadOnlyList<DirectoryStation>)fresh;
        }).ToList();
    }

    static bool InLibrary(DirectoryStation s, IReadOnlySet<string> libraryUrls) =>
        libraryUrls.Contains(s.PlayUrl.Trim()) || libraryUrls.Contains(s.Url.Trim());
}
