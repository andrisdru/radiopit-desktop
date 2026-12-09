namespace RadioPit.Core.Playback;

/// <summary>.pls / .m3u link handling (docs ch. 5 "playlist links").</summary>
public static class PlaylistParsers
{
    /// <summary>First File1= (or lowest FileN=) entry.</summary>
    public static string? ParsePls(string text)
    {
        string? best = null; var bestN = int.MaxValue;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("File", StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq < 5) continue;
            if (int.TryParse(line.AsSpan(4, eq - 4), out var n) && n < bestN)
            {
                var v = line[(eq + 1)..].Trim();
                if (v.Length > 0) { best = v; bestN = n; }
            }
        }
        return best;
    }

    /// <summary>First non-comment, non-empty line.</summary>
    public static string? ParseM3u(string text) =>
        text.Split('\n').Select(l => l.Trim().TrimStart('﻿')).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));

    public static bool LooksLikeHls(Uri uri, string? contentType) =>
        uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
        || contentType is "application/vnd.apple.mpegurl" or "application/x-mpegurl";

    public static bool LooksLikePls(Uri uri, string? contentType) =>
        uri.AbsolutePath.EndsWith(".pls", StringComparison.OrdinalIgnoreCase) || contentType is "audio/x-scpls" or "audio/scpls";

    public static bool LooksLikeM3u(Uri uri, string? contentType) =>
        uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
        || (contentType is "audio/x-mpegurl" or "audio/mpegurl" && !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));

    /// <summary>"Artist - Song" split on the first " - " (docs ch. 5).</summary>
    public static (string? Artist, string Song) SplitTitle(string title)
    {
        var i = title.IndexOf(" - ", StringComparison.Ordinal);
        return i > 0 ? (title[..i].Trim(), title[(i + 3)..].Trim()) : (null, title.Trim());
    }
}
