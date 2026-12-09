using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RadioPit.Core;

namespace RadioPit.Contract.Tests;

/// <summary>
/// Shared plumbing for LIVE tests against api.radiopit.fm. The key is read from the file named by
/// RADIOPIT_TEST_KEY_FILE (default %USERPROFILE%\.radiopit-desktop\testkey.txt) and is never printed.
/// Tests are skipped when no key is available, so the suite is safe to run anywhere.
/// </summary>
public static class Live
{
    static readonly Lazy<string?> _key = new(() =>
    {
        var path = Environment.GetEnvironmentVariable("RADIOPIT_TEST_KEY_FILE")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".radiopit-desktop", "testkey.txt");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    });

    public static string Key => _key.Value ?? throw new InvalidOperationException("no key");
    public static void RequireKey() { if (_key.Value is null) Assert.Skip("No RadioPit test key (set RADIOPIT_TEST_KEY_FILE)."); }

    /// <summary>A unique, recognisable prefix so leftovers from a crashed run are easy to spot.</summary>
    public static string Tag(string what) => $"zz-contract-{what}-{Guid.NewGuid():N}"[..32];

    public static HttpClient Client(bool withKey = true, bool web = false)
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = web ? ClientInfo.WebBase : ClientInfo.ApiBase, Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(ClientInfo.UserAgent + " contract-tests");
        if (withKey) c.DefaultRequestHeaders.Add("x-api-key", Key);
        return c;
    }

    public static async Task<JsonNode> Json(HttpResponseMessage r, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == expect, $"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath} → {(int)r.StatusCode}, expected {(int)expect}. Body: {Trunc(body)}");
        return JsonNode.Parse(body)!;
    }

    public static string Trunc(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public static async Task<string> UserId()
    {
        using var c = Client();
        var v = await Json(await c.GetAsync("api/auth/validate"));
        return v["userId"]!.GetValue<string>();
    }

    public static async Task<JsonNode> AddStation(HttpClient c, string name, string? playlistId = null) =>
        await Json(await c.PostAsJsonAsync("api/stations", new { name, url = "https://stream.radioparadise.com/mp3-128", playlistId }), HttpStatusCode.Created);

    public static async Task<JsonNode> AddPlaylist(HttpClient c, string name) =>
        await Json(await c.PostAsJsonAsync("api/playlists", new { name }), HttpStatusCode.Created);

    public static string Id(JsonNode n) => n["_id"]!.GetValue<string>();
}

/// <summary>Minimal raw WebSocket client — deliberately independent of RadioPitSocket.</summary>
public sealed class RawSocket : IAsyncDisposable
{
    readonly ClientWebSocket _ws = new();
    readonly List<JsonNode> _inbox = [];
    readonly SemaphoreSlim _signal = new(0);
    readonly CancellationTokenSource _cts = new();
    Task? _reader;

    public static async Task<RawSocket> ConnectAsync()
    {
        var s = new RawSocket();
        s._ws.Options.SetRequestHeader("User-Agent", ClientInfo.UserAgent + " contract-tests");
        await s._ws.ConnectAsync(ClientInfo.WebSocketUri, CancellationToken.None);
        s._reader = s.ReadLoop();
        return s;
    }

    public Task SendAsync(object msg) =>
        _ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg)), WebSocketMessageType.Text, true, CancellationToken.None);

    public async Task<JsonNode> AuthAsync(string apiKey, string userId)
    {
        await SendAsync(new { type = "AUTH", apiKey, userId });
        return await WaitAsync(m => Type(m) is "AUTH_OK" or "AUTH_FAILED");
    }

    public static string? Type(JsonNode m) => m["type"]?.GetValue<string>();

    /// <summary>Waits for (and consumes) the first message matching <paramref name="match"/>.</summary>
    public async Task<JsonNode> WaitAsync(Func<JsonNode, bool> match, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            lock (_inbox)
            {
                var i = _inbox.FindIndex(m => match(m));
                if (i >= 0) { var m = _inbox[i]; _inbox.RemoveAt(i); return m; }
            }
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || !await _signal.WaitAsync(left))
            {
                string seen; lock (_inbox) seen = string.Join(", ", _inbox.Select(Type));
                throw new TimeoutException($"No matching message within {seconds}s. Seen: [{seen}]");
            }
        }
    }

    public async Task<bool> NoneWithinAsync(Func<JsonNode, bool> match, int seconds)
    {
        try { await WaitAsync(match, seconds); return false; } catch (TimeoutException) { return true; }
    }

    async Task ReadLoop()
    {
        var buf = new byte[64 * 1024];
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do { r = await _ws.ReceiveAsync(buf, _cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var node = JsonNode.Parse(ms.ToArray());
                if (node is null) continue;
                lock (_inbox) _inbox.Add(node);
                _signal.Release();
            }
        }
        catch { /* closed */ }
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        _cts.Cancel();
        if (_reader is not null) try { await _reader; } catch { }
        _ws.Dispose();
    }
}
