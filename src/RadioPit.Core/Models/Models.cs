using System.Text.Json.Serialization;

namespace RadioPit.Core.Models;

// docs ch. 2 "Objects". Unknown fields are ignored; optional ones are nullable.

public sealed record Station
{
    [JsonPropertyName("_id")] public string Id { get; init; } = "";
    public string? PlaylistId { get; init; }
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public string? IconUrl { get; init; }
    public double Order { get; init; }
    public string? Codec { get; init; }
    public int? Bitrate { get; init; }
    public bool? Lossless { get; init; }
    public string? StreamInfoSource { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

public sealed record Playlist
{
    [JsonPropertyName("_id")] public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public double Order { get; init; }
    public bool IsPublic { get; init; }
    public string? ShareToken { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

public sealed record ValidateResult(bool Valid, string? UserId, string? PlaylistToken);

public sealed record GeneratedAccount(string ApiKey, string UserId, string PlaylistToken);

public sealed record UserSettings
{
    public string? VizMode { get; init; }
    public string? Theme { get; init; }
    public bool? SaveHistory { get; init; }
}

public sealed record HistoryEntry
{
    [JsonPropertyName("_id")] public string Id { get; init; } = "";
    public string? StationId { get; init; }
    public string StationName { get; init; } = "";
    public string StationUrl { get; init; } = "";
    public string Title { get; init; } = "";
    public string? ArtworkUrl { get; init; }
    public string? Source { get; init; }
    public DateTimeOffset PlayedAt { get; init; }
}

public sealed record IcyMeta(string? Title, string? StationName, string? Bitrate, string? Format);

public sealed record PublicPlaylist
{
    [JsonPropertyName("_id")] public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public List<Station> Stations { get; init; } = [];
}

public sealed record ImportResult(Playlist Playlist, List<Station> Stations);

public sealed record OrderItem(string Id, double Order);

/// <summary>radio-browser station record (docs ch. 7). Only the fields we use.</summary>
public sealed record DirectoryStation
{
    public string Stationuuid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    [JsonPropertyName("url_resolved")] public string? UrlResolved { get; init; }
    public string? Homepage { get; init; }
    public string? Favicon { get; init; }
    public string? Tags { get; init; }
    public string? Country { get; init; }
    public string? Countrycode { get; init; }
    public string? Language { get; init; }
    public int Votes { get; init; }
    public string? Codec { get; init; }
    public int Bitrate { get; init; }
    public int Hls { get; init; }
    public int Lastcheckok { get; init; }
    public int Clickcount { get; init; }
    /// <summary>Ask AI only (null elsewhere): the model's one-line reason for this pick. Untrusted text, show it as plain text.</summary>
    [JsonPropertyName("ai_why")] public string? AiWhy { get; init; }
    /// <summary>Ask AI only: "catalogue" or "web" (a stream found off-catalogue, which the server's probe has checked).</summary>
    [JsonPropertyName("ai_source")] public string? AiSource { get; init; }
    public bool FromWeb => string.Equals(AiSource, "web", StringComparison.OrdinalIgnoreCase);

    public string PlayUrl => string.IsNullOrWhiteSpace(UrlResolved) ? Url : UrlResolved!;
}

public sealed record DirectoryFacet
{
    public string Name { get; init; } = "";
    public int Stationcount { get; init; }
    [JsonPropertyName("iso_3166_1")] public string? Iso3166_1 { get; init; }
    public override string ToString() => Name;
}

/// <summary>POST /api/history/cast-ticket: lets the Chromecast receiver write song history by itself for a day.</summary>
public sealed record CastTicket(string Ticket, DateTimeOffset ExpiresAt);
