using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using RadioPit.Core.Api;
using RadioPit.Core.Models;
using RadioPit.Core.Security;

namespace RadioPit.Core.Directory;

/// <summary>One thing an Ask AI run reports, in order: any number of <see cref="AiProgress"/>, then one <see cref="AiResult"/> or <see cref="AiFailed"/>.</summary>
public abstract record AiEvent;

/// <summary>A status line while the run works ("Searching the catalogue…").</summary>
public sealed record AiProgress(string Text) : AiEvent;

/// <summary>The answer. <see cref="Message"/> is only worth showing when <see cref="Picks"/> is empty.</summary>
public sealed record AiResult(IReadOnlyList<DirectoryStation> Picks, string Message) : AiEvent;

/// <summary>The run ended without an answer; <see cref="Message"/> is fixed text, fit to show as it is.</summary>
public sealed record AiFailed(string Message) : AiEvent;

/// <summary>
/// Ask AI: a sentence in, a handful of stations out (<c>POST api/ai-search</c>). The answer is Server-Sent Events, so this reads the
/// response as a stream instead of using <see cref="RadioPitApi"/>.
///
/// Every run costs the server money, so dropping the enumerator (or cancelling the token) closes the connection: that is what makes
/// the server stop calling the model, and callers cancel on leaving the page.
///
/// Everything a pick carries that the model wrote (<see cref="DirectoryStation.AiWhy"/>, a web station's name) is untrusted: the UI
/// shows it as plain text only. The server has already checked each pick, so none of that is repeated here beyond the stream address
/// having to be a plain http(s) one.
/// </summary>
public sealed class AiSearchClient(HttpClient apiHttp)
{
    /// <summary>The server refuses anything longer, so the text box stops at the same number.</summary>
    public const int MaxQuery = 200;

    /// <summary>Which app asked, for the server's audit log. Self-reported.</summary>
    public const string ClientName = "desktop";

    // The server pings every 15 s and ends every run within 60 s: 45 s of silence is a dead connection, 90 s is more than any run takes.
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(90);

    const string NetworkError = "Could not reach the server. Check your connection and try again.";
    const string CutOffError = "The answer was cut off. Please try again.";
    const string GenericError = "AI search is not available right now. Please try again later.";
    const int MaxWhy = 300;

    /// <summary>
    /// Whether this server has Ask AI switched on; null when it could not be asked. Needs no account. Kept for the session once
    /// answered, a failed check is not kept so the next call retries.
    /// </summary>
    public async Task<bool?> IsEnabledAsync(CancellationToken ct = default)
    {
        if (_enabled is { } known) return known;
        try
        {
            using var resp = await apiHttp.GetAsync("api/ai-search/status", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json.Options, ct).ConfigureAwait(false);
            var on = doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
            _enabled = on;
            return on;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
    bool? _enabled;

    /// <summary>Runs one search. Never throws for a failed run: that is an <see cref="AiFailed"/> event. Cancelling stops the call.</summary>
    /// <param name="web">false keeps the search in the station catalogue; null leaves it to the server.</param>
    /// <param name="max">How many picks to ask for; null leaves it to the server.</param>
    public async IAsyncEnumerable<AiEvent> AskAsync(string query, [EnumeratorCancellation] CancellationToken ct = default,
        bool? web = null, int? max = null)
    {
        query = (query ?? "").Trim();
        if (query.Length > MaxQuery) query = query[..MaxQuery];
        if (query.Length == 0) { yield return new AiFailed("Type what you would like to hear first."); yield break; }

        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TotalTimeout);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        idle.CancelAfter(IdleTimeout);

        using var req = new HttpRequestMessage(HttpMethod.Post, "api/ai-search")
        {
            Content = JsonContent.Create(new { query, client = ClientName, web, max }, options: Json.Options),   // nulls are left out
        };
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        // No gzip: a compressing proxy may hold events back until its buffer fills, and these are a few hundred bytes each.
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");

        HttpResponseMessage? resp = null;
        AiFailed? early = null;
        try
        {
            resp = await apiHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) early = new AiFailed(await RefusalAsync(resp, idle.Token).ConfigureAwait(false));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            early = new AiFailed(NetworkError);
        }
        if (early is not null) { resp?.Dispose(); yield return early; yield break; }

        using (resp)
        {
            Stream? body = null;
            try { body = await resp!.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
            }
            if (body is null) { yield return new AiFailed(NetworkError); yield break; }

            using var reader = new StreamReader(body, Encoding.UTF8);
            var parser = new SseParser();
            var ended = false;
            string? failure = null;
            while (!ended)
            {
                string? line = null;
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(IdleTimeout);          // every line that arrives gives the silence timer a fresh 45 s
                }
                catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
                {
                    ct.ThrowIfCancellationRequested();
                    failure = total.IsCancellationRequested || idle.IsCancellationRequested ? CutOffError : NetworkError;
                }
                if (failure is not null) break;
                if (line is null) break;                     // the stream ended
                var ev = parser.Feed(line);
                if (ev is null) continue;
                if (ev is AiResult or AiFailed) ended = true;
                yield return ev;
            }
            if (!ended) yield return new AiFailed(failure ?? CutOffError);
        }
    }

    /// <summary>A refusal before the stream starts is JSON <c>{ error, code }</c> whose <c>error</c> is the server's own fixed text.</summary>
    static async Task<string> RefusalAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string? text = null;
        try
        {
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json.Options, ct).ConfigureAwait(false);
            if (doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("error", out var e)) text = FixedText(e);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* not JSON */ }
        return text ?? (resp.StatusCode == HttpStatusCode.Unauthorized ? "Your account could not be checked. Sign in again and try once more." : GenericError);
    }

    static string? FixedText(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        var s = e.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s.Length > 200 ? s[..200] : s;
    }

    /// <summary>Builds events from SSE lines one at a time (a blank line ends an event). Public so it can be tested without a network.</summary>
    public sealed class SseParser
    {
        string _event = "";
        readonly StringBuilder _data = new();

        /// <summary>Feeds one line; returns the event that line completed, or null.</summary>
        public AiEvent? Feed(string line)
        {
            if (line.Length == 0)
            {
                var ev = Dispatch(_event, _data.ToString());
                _event = ""; _data.Clear();
                return ev;
            }
            if (line[0] == ':') return null;                       // the 15 s keep-alive comment
            if (line.StartsWith("event:", StringComparison.Ordinal)) _event = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (_data.Length > 0) _data.Append('\n');
                _data.Append(line[5..].Trim());
            }
            return null;
        }

        static AiEvent? Dispatch(string name, string data)
        {
            if (name.Length == 0 || data.Length == 0) return null;
            JsonElement json;
            try { json = JsonDocument.Parse(data).RootElement.Clone(); }
            catch (JsonException) { return null; }
            if (json.ValueKind != JsonValueKind.Object) return null;
            switch (name)
            {
                case "progress":
                    return json.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } text
                        ? new AiProgress(text.Length > 200 ? text[..200] : text) : null;
                case "result":
                    var message = json.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                    return new AiResult(ParsePicks(json), message);
                case "error":
                    return new AiFailed(json.TryGetProperty("error", out var e) ? FixedText(e) ?? GenericError : GenericError);
            }
            return null;
        }
    }

    /// <summary>
    /// The picks of a result. A pick with no usable stream address is dropped; one broken pick costs that pick, not the answer.
    /// A pick found on the web has no directory id, so it gets a stand-in made from its stream address.
    /// </summary>
    public static List<DirectoryStation> ParsePicks(JsonElement result)
    {
        var picks = new List<DirectoryStation>();
        if (!result.TryGetProperty("picks", out var arr) || arr.ValueKind != JsonValueKind.Array) return picks;
        foreach (var el in arr.EnumerateArray())
        {
            try
            {
                var pick = el.Deserialize<DirectoryStation>(Json.Options);
                if (pick is null || string.IsNullOrWhiteSpace(pick.Name)) continue;
                var stream = pick.PlayUrl.Trim();
                if (!UrlGuard.TryParse(stream, out _)) continue;
                var why = pick.AiWhy?.Trim();
                picks.Add(pick with
                {
                    Stationuuid = pick.Stationuuid.Length > 0 ? pick.Stationuuid : "web:" + stream,
                    AiWhy = string.IsNullOrEmpty(why) ? null : why.Length > MaxWhy ? why[..MaxWhy] : why,
                });
            }
            catch (JsonException) { /* skip this pick */ }
        }
        return picks;
    }
}
