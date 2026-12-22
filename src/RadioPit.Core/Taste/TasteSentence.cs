using System.Text.RegularExpressions;

namespace RadioPit.Core.Taste;

/// <summary>A genre chip: the directory tag it searches, and its label (also the name of the playlist it fills).</summary>
public sealed record TasteGenre(string Tag, string Label);

/// <summary>What one press of Find asks for. <see cref="Words"/> is null when the chips alone answer it, without AI.</summary>
public sealed record TasteRequest(string? Words, IReadOnlyList<TasteGenre> Genres);

/// <summary>
/// The "What do you like to hear?" sentence and its chips, the same rules as the web player's: tapped chips write a sentence,
/// and a sentence the user typed or changed is theirs. It is never overwritten, and it is what goes to Ask AI.
/// </summary>
public sealed class TasteSentence
{
    /// <summary>Labels become playlist names that sync across devices, so they are the web player's, character for character.</summary>
    public static readonly IReadOnlyList<TasteGenre> Genres =
    [
        new("pop", "Pop"), new("rock", "Rock"), new("jazz", "Jazz"), new("classical", "Classical"),
        new("electronic", "Electronic"), new("dance", "Dance"), new("hiphop", "Hip-hop"), new("country", "Country"),
        new("reggae", "Reggae"), new("80s", "80s"), new("90s", "90s"), new("chillout", "Chill"),
        new("lofi", "Lo-fi"), new("news", "News"),
    ];

    /// <summary>The longest sentence Ask AI takes.</summary>
    public const int MaxLength = Directory.AiSearchClient.MaxQuery;

    readonly List<TasteGenre> _picked = [];        // in tap order
    readonly HashSet<TasteGenre> _fromText = [];   // chips lit by the sentence, not by a tap
    readonly HashSet<TasteGenre> _untapped = [];   // chips the user switched off; words don't relight them
    string _built = "";                            // the sentence the chips wrote; anything else was typed

    public string Text { get; set; } = "";
    public IReadOnlyList<TasteGenre> Picked => _picked;
    public bool IsPicked(TasteGenre genre) => _picked.Contains(genre);

    public void Toggle(TasteGenre genre)
    {
        var picking = !_picked.Remove(genre);
        if (picking) _picked.Add(genre);
        _fromText.Remove(genre);
        if (picking) _untapped.Remove(genre); else _untapped.Add(genre);
        var typed = Text.Trim() != _built;          // never write over the user's own words
        _built = Build(_picked.Select(g => g.Label).ToList());
        if (!typed) Text = _built;
    }

    /// <summary>
    /// Reads the box for one press of Find. Their own words go to Ask AI (when <paramref name="aiOn"/>), and a genre they wrote
    /// lights its chip. Null when there is nothing to look for.
    /// </summary>
    public TasteRequest? Prepare(bool aiOn)
    {
        var words = Text.Trim();
        var ai = aiOn && words.Length > 0 && words != _built;
        if (ai) LightTyped(words);
        var genres = _picked.ToList();
        if (!ai && genres.Count == 0) return null;
        return new TasteRequest(ai ? Query(words, genres.Select(g => g.Label)) : null, genres);
    }

    // A genre written rather than tapped counts too: its chip lights up, so the user sees it and can take it off again.
    // A chip the words lit goes out again when the words no longer say it.
    void LightTyped(string text)
    {
        var words = Text;
        foreach (var genre in Genres)
        {
            var said = Mentions(text, genre.Label);
            if (said && !_picked.Contains(genre) && !_untapped.Contains(genre))
            {
                Toggle(genre);
                _fromText.Add(genre);
            }
            else if (!said && _fromText.Contains(genre))
            {
                Toggle(genre);
                _untapped.Remove(genre);     // not the user's doing
            }
        }
        Text = words;                        // toggling must never rewrite their sentence
    }

    /// <summary>"I want to listen to Jazz, Rock and Pop"; empty for no labels.</summary>
    public static string Build(IReadOnlyList<string> labels)
    {
        if (labels.Count == 0) return "";
        var list = labels.Count == 1 ? labels[0] : string.Join(", ", labels.Take(labels.Count - 1)) + " and " + labels[^1];
        return "I want to listen to " + list;
    }

    /// <summary>A chip tapped after the user typed is lit but not in their sentence, so it is added for Ask AI.</summary>
    public static string Query(string typed, IEnumerable<string> labels)
    {
        var missing = labels.Where(l => !Mentions(typed, l)).ToList();
        if (missing.Count == 0) return typed;
        var query = $"{typed}. Also: {string.Join(", ", missing)}";
        return query.Length > MaxLength ? query[..MaxLength] : query;
    }

    /// <summary>
    /// Whether the sentence names this chip's genre: "hip hop" and "hiphop" are Hip-hop, "chill out" is Chill,
    /// and "my country" is a place, not the music.
    /// </summary>
    public static bool Mentions(string text, string label)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var said = Regex.Replace(text, @"\b(my|the|this|that|our|your|their|any|every|which|what|home|a) (own )?country\b(?![- ]music)", " ", options);
        var word = label.Replace("-", "[- ]?") + (label == "Chill" ? "([- ]?out)?" : "");
        return Regex.IsMatch(said, $@"(^|[^\p{{L}}\p{{N}}-])({word})($|[^\p{{L}}\p{{N}}-])", options);
    }
}
