using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RadioPit.Core.Feedback;
using RadioPit.Core.Models;

namespace RadioPit.Core.Api;

/// <summary>REST client for api.radiopit.fm — docs ch. 1, 2, 5 (icy-meta), 6, 7.</summary>
public sealed class RadioPitApi(HttpClient http)
{
    public HttpClient Http { get; } = http;

    // ---------- ch. 1 accounts ----------

    /// <summary>Returns null-valid result on 401 (wrong key) instead of throwing.</summary>
    public async Task<ValidateResult> ValidateAsync(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync("api/auth/validate", ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            return new ValidateResult(false, null, null);
        await EnsureOk(resp, ct).ConfigureAwait(false);
        return (await resp.Content.ReadFromJsonAsync<ValidateResult>(Json.Options, ct).ConfigureAwait(false))!;
    }

    /// <summary>Create a new account. Only on an explicit user action (docs ch. 1).</summary>
    public Task<GeneratedAccount> GenerateAccountAsync(CancellationToken ct = default) =>
        Send<GeneratedAccount>(HttpMethod.Post, "api/auth/generate", null, ct);

    // ---------- ch. 2 library ----------

    public Task<List<Playlist>> GetPlaylistsAsync(CancellationToken ct = default) =>
        Send<List<Playlist>>(HttpMethod.Get, "api/playlists", null, ct);

    public Task<List<Station>> GetStationsAsync(CancellationToken ct = default) =>
        Send<List<Station>>(HttpMethod.Get, "api/stations", null, ct);

    public Task<Station> AddStationAsync(NewStation s, CancellationToken ct = default) =>
        Send<Station>(HttpMethod.Post, "api/stations", s, ct);

    /// <summary>PUT replaces name, url and playlistId — always send all three (docs ch. 2).</summary>
    public Task<Station> UpdateStationAsync(string id, string name, string url, string? playlistId,
        IconChange icon = default, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["name"] = name, ["url"] = url, ["playlistId"] = playlistId };
        if (icon.Change) body["iconUrl"] = icon.Value; // omit = keep logo, null = remove
        return Send<Station>(HttpMethod.Put, $"api/stations/{Esc(id)}", body, ct, includeNulls: true);
    }

    public Task DeleteStationAsync(string id, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Delete, $"api/stations/{Esc(id)}", null, ct);

    public Task ReorderStationsAsync(IEnumerable<OrderItem> items, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Put, "api/stations/reorder", new { items = items.ToArray() }, ct);

    public Task<Station> ReportStreamInfoAsync(string id, string codec, int bitrate, bool lossless, CancellationToken ct = default) =>
        Send<Station>(HttpMethod.Put, $"api/stations/{Esc(id)}/stream-info", new { codec, bitrate, lossless }, ct);

    public Task<Playlist> AddPlaylistAsync(string name, CancellationToken ct = default) =>
        Send<Playlist>(HttpMethod.Post, "api/playlists", new { name }, ct);

    public Task<Playlist> RenamePlaylistAsync(string id, string name, CancellationToken ct = default) =>
        Send<Playlist>(HttpMethod.Put, $"api/playlists/{Esc(id)}", new { name }, ct);

    public Task DeletePlaylistAsync(string id, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Delete, $"api/playlists/{Esc(id)}", null, ct);

    public Task ReorderPlaylistsAsync(IEnumerable<OrderItem> items, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Put, "api/playlists/reorder", new { items = items.ToArray() }, ct);

    /// <summary>Toggles isPublic (docs ch. 2 "Sharing a playlist").</summary>
    public Task<Playlist> ToggleShareAsync(string id, CancellationToken ct = default) =>
        Send<Playlist>(HttpMethod.Put, $"api/playlists/{Esc(id)}/share", null, ct);

    public Task<PublicPlaylist> GetPublicPlaylistAsync(string shareToken, CancellationToken ct = default) =>
        Send<PublicPlaylist>(HttpMethod.Get, $"api/playlists/public/{Esc(shareToken)}", null, ct);

    public Task<ImportResult> ImportPlaylistAsync(string shareToken, CancellationToken ct = default) =>
        Send<ImportResult>(HttpMethod.Post, $"api/playlists/import/{Esc(shareToken)}", null, ct);

    public static Uri ShareLink(string shareToken) => new(ClientInfo.WebBase, $"share/{Uri.EscapeDataString(shareToken)}");
    public static Uri M3uLink(string playlistToken) => new(ClientInfo.ApiBase, $"playlist/{Uri.EscapeDataString(playlistToken)}.m3u");

    /// <summary>Accepts a share link (https://radiopit.fm/share/TOKEN) or a bare token.</summary>
    public static string? ParseShareToken(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        input = input.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var u))
        {
            var seg = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var i = Array.IndexOf(seg, "share");
            return i >= 0 && i + 1 < seg.Length ? Uri.UnescapeDataString(seg[i + 1]) : null;
        }
        return input.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? input : null;
    }

    /// <summary>For a Chromecast session: the TV records song titles itself with this ticket (valid for a day; only adds history rows).</summary>
    public Task<CastTicket> CreateCastTicketAsync(CancellationToken ct = default) =>
        Send<CastTicket>(HttpMethod.Post, "api/history/cast-ticket", new { }, ct);

    public Task<string> GetM3uAsync(string playlistToken, CancellationToken ct = default) =>
        Http.GetStringAsync($"playlist/{Esc(playlistToken)}", ct);

    public Task<UserSettings> GetUserSettingsAsync(CancellationToken ct = default) =>
        Send<UserSettings>(HttpMethod.Get, "api/user/settings", null, ct);

    public Task<UserSettings> UpdateUserSettingsAsync(UserSettings changes, CancellationToken ct = default) =>
        Send<UserSettings>(HttpMethod.Put, "api/user/settings", changes, ct);

    // ---------- ch. 5 now playing ----------

    public Task<IcyMeta> GetIcyMetaAsync(string streamUrl, CancellationToken ct = default) =>
        Send<IcyMeta>(HttpMethod.Get, $"api/icy-meta?url={Uri.EscapeDataString(streamUrl)}", null, ct);

    // ---------- ch. 6 history ----------

    public Task<List<HistoryEntry>> GetHistoryAsync(CancellationToken ct = default) =>
        Send<List<HistoryEntry>>(HttpMethod.Get, "api/history", null, ct);

    /// <summary>source is left out: there is no value for third-party clients yet (docs ch. 6).</summary>
    public Task<HistoryEntry> AddHistoryAsync(string? stationId, string stationName, string stationUrl, string title, CancellationToken ct = default) =>
        Send<HistoryEntry>(HttpMethod.Post, "api/history", new { stationId, stationName, stationUrl, title }, ct);

    public Task<HistoryEntry> SetHistoryArtAsync(string id, string artworkUrl, CancellationToken ct = default) =>
        Send<HistoryEntry>(HttpMethod.Patch, $"api/history/{Esc(id)}/art", new { artworkUrl }, ct);

    public Task ClearHistoryAsync(CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Delete, "api/history", null, ct);

    // ---------- feedback to the makers of RadioPit (this app's own; not part of the client docs) ----------

    public Task<FeedbackPrompt> GetFeedbackPromptAsync(CancellationToken ct = default) =>
        Send<FeedbackPrompt>(HttpMethod.Get, "api/feedback/prompt?app=desktop", null, ct);

    /// <param name="answer">"shown" when the card appears, "never" for "Don't ask again".</param>
    public Task AnswerFeedbackPromptAsync(string answer, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Post, "api/feedback/prompt", new { answer }, ct);

    public Task SendFeedbackAsync(string text, string? email, string via, CancellationToken ct = default) =>
        Send<JsonElement>(HttpMethod.Post, "api/feedback", new { text, email, app = "desktop", version = ClientInfo.Version, via }, ct);

    // ---------- plumbing ----------

    static string Esc(string s) => Uri.EscapeDataString(s);

    async Task<T> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct, bool includeNulls = false)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            var opts = includeNulls
                ? new JsonSerializerOptions(Json.Options) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never }
                : Json.Options;
            req.Content = JsonContent.Create(body, body.GetType(), options: opts);
        }
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureOk(resp, ct).ConfigureAwait(false);
        if (typeof(T) == typeof(JsonElement) && (resp.StatusCode == HttpStatusCode.NoContent || resp.Content.Headers.ContentLength == 0)) return default!;
        return (await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct).ConfigureAwait(false))!;
    }

    internal static async Task EnsureOk(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        string? error = null;
        try
        {
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json.Options, ct).ConfigureAwait(false);
            if (doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("error", out var e)) error = e.GetString();
        }
        catch { /* not JSON */ }
        throw new RadioPitApiException(resp.StatusCode, error);
    }
}

/// <summary>POST /api/stations body (docs ch. 2, 7).</summary>
/// <param name="AutoAdded">Set only for stations the first-run genre picker adds; left out of every other request.</param>
public sealed record NewStation(string Name, string Url, string? PlaylistId = null, string? IconUrl = null,
    string? Codec = null, int? Bitrate = null, bool? Lossless = null, bool? AutoAdded = null);

/// <summary>Distinguishes "leave iconUrl out" from "send null".</summary>
public readonly record struct IconChange(bool Change, string? Value)
{
    public static IconChange Keep => default;
    public static IconChange Remove => new(true, null);
    public static IconChange Set(string url) => new(true, url);
}
