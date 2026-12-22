using System.Net;
using System.Text;
using System.Text.Json;
using RadioPit.Core.Directory;
using Xunit;

namespace RadioPit.Core.Tests;

/// <summary>Ask AI: the event stream, the picks, the refusals. All offline - a real run costs the server money.</summary>
public class AiSearchClientTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return reply(request);
        }
    }

    static AiSearchClient Make(Fake fake) => new(new HttpClient(fake) { BaseAddress = new Uri("https://api.example.test/") });

    static HttpResponseMessage Sse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static async Task<List<AiEvent>> Collect(AiSearchClient c, string q = "calm jazz", CancellationToken ct = default)
    {
        var list = new List<AiEvent>();
        await foreach (var e in c.AskAsync(q, ct)) list.Add(e);
        return list;
    }

    const string Answer =
        ": ping\n\n" +
        "event: progress\ndata: {\"text\":\"Thinking…\"}\n\n" +
        "event: progress\ndata: {\"text\":\"Searching the catalogue…\"}\n\n" +
        "event: result\ndata: {\"picks\":[" +
        "{\"stationuuid\":\"u1\",\"name\":\"Jazz FM\",\"url\":\"http://a.test/j\",\"url_resolved\":\"https://a.test/j\",\"bitrate\":128,\"codec\":\"MP3\",\"ai_source\":\"catalogue\",\"ai_why\":\"Smooth and slow.\"}," +
        "{\"name\":\"Web Jazz\",\"url\":\"https://b.test/stream\",\"url_resolved\":\"https://b.test/stream\",\"ai_source\":\"web\",\"ai_why\":\"Found on the station's own site.\"}" +
        "],\"message\":\"\",\"finish\":\"results\"}\n\n";

    [Fact]
    public async Task A_run_gives_progress_then_the_picks()
    {
        var c = Make(new Fake(_ => Sse(Answer)));
        var events = await Collect(c);

        Assert.Equal(["Thinking…", "Searching the catalogue…"], events.OfType<AiProgress>().Select(p => p.Text));
        var result = Assert.IsType<AiResult>(events[^1]);
        Assert.Equal(2, result.Picks.Count);
        Assert.Equal("Jazz FM", result.Picks[0].Name);
        Assert.Equal("u1", result.Picks[0].Stationuuid);
        Assert.False(result.Picks[0].FromWeb);
        Assert.Equal("Smooth and slow.", result.Picks[0].AiWhy);
        Assert.True(result.Picks[1].FromWeb);
        Assert.Equal("web:https://b.test/stream", result.Picks[1].Stationuuid);   // a web pick has no directory id
    }

    [Fact]
    public async Task The_request_is_a_post_with_the_query_and_the_client_name_and_asks_for_an_uncompressed_event_stream()
    {
        var fake = new Fake(_ => Sse(Answer));
        await Collect(Make(fake), "  upbeat 80s hits  ");

        var req = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/ai-search", req.RequestUri!.AbsolutePath);
        Assert.Contains("text/event-stream", req.Headers.Accept.ToString());
        Assert.DoesNotContain("application/json", req.Headers.Accept.ToString());
        Assert.Contains("identity", req.Headers.GetValues("Accept-Encoding"));
        using var body = JsonDocument.Parse(fake.Bodies[0]);
        Assert.Equal("upbeat 80s hits", body.RootElement.GetProperty("query").GetString());   // trimmed
        Assert.Equal("desktop", body.RootElement.GetProperty("client").GetString());
    }

    [Fact]
    public async Task A_query_longer_than_the_servers_limit_is_cut_and_an_empty_one_is_not_sent()
    {
        var fake = new Fake(_ => Sse(Answer));
        var c = Make(fake);
        await Collect(c, new string('x', 500));
        using var body = JsonDocument.Parse(fake.Bodies[0]);
        Assert.Equal(AiSearchClient.MaxQuery, body.RootElement.GetProperty("query").GetString()!.Length);

        var events = await Collect(c, "   ");
        Assert.IsType<AiFailed>(Assert.Single(events));
        Assert.Single(fake.Requests);                                                           // nothing went out for the blank one
    }

    [Fact]
    public async Task A_refusal_before_the_stream_shows_the_servers_own_fixed_text()
    {
        var c = Make(new Fake(_ => Json((HttpStatusCode)429, """{"error":"A few searches in a row is the limit. Wait a minute and try again.","code":"burst"}""")));
        var failed = Assert.IsType<AiFailed>(Assert.Single(await Collect(c)));
        Assert.Equal("A few searches in a row is the limit. Wait a minute and try again.", failed.Message);
    }

    [Fact]
    public async Task A_refusal_without_a_readable_body_gets_our_own_text()
    {
        var c = Make(new Fake(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("nope") }));
        var failed = Assert.IsType<AiFailed>(Assert.Single(await Collect(c)));
        Assert.Contains("Sign in again", failed.Message);

        var c2 = Make(new Fake(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") }));
        Assert.Contains("not available", Assert.IsType<AiFailed>(Assert.Single(await Collect(c2))).Message);
    }

    [Fact]
    public async Task An_error_event_ends_the_run_with_its_fixed_text()
    {
        var c = Make(new Fake(_ => Sse("event: progress\ndata: {\"text\":\"Thinking…\"}\n\nevent: error\ndata: {\"error\":\"AI search failed, try the normal search\"}\n\n")));
        var events = await Collect(c);
        Assert.IsType<AiProgress>(events[0]);
        Assert.Equal("AI search failed, try the normal search", Assert.IsType<AiFailed>(events[1]).Message);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task A_stream_that_ends_without_an_answer_is_cut_off()
    {
        var c = Make(new Fake(_ => Sse("event: progress\ndata: {\"text\":\"Thinking…\"}\n\n")));
        var events = await Collect(c);
        Assert.Contains("cut off", Assert.IsType<AiFailed>(events[^1]).Message);
    }

    [Fact]
    public async Task A_network_failure_is_a_failed_event_not_an_exception()
    {
        var c = Make(new Fake(_ => throw new HttpRequestException("down")));
        Assert.Contains("Could not reach", Assert.IsType<AiFailed>(Assert.Single(await Collect(c))).Message);
    }

    [Fact]
    public async Task Cancelling_stops_the_run_with_a_cancellation_not_a_failed_event()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var c = Make(new Fake(_ => Sse(Answer)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collect(c, ct: cts.Token));
    }

    [Fact]
    public void Picks_without_a_usable_stream_or_name_are_dropped_and_the_why_is_capped()
    {
        var json = JsonDocument.Parse("""
        {"picks":[
          {"stationuuid":"a","name":"No stream","url":"","url_resolved":""},
          {"stationuuid":"b","name":"Not http","url":"file:///c:/x.mp3","url_resolved":"file:///c:/x.mp3"},
          {"stationuuid":"c","name":"Local","url":"ftp://x.test/a","url_resolved":null},
          {"stationuuid":"d","name":"","url":"https://ok.test/a"},
          {"stationuuid":"e","name":"Fine","url":"https://ok.test/a","ai_why":"%WHY%"}
        ]}
        """.Replace("%WHY%", new string('w', 900))).RootElement;

        var picks = AiSearchClient.ParsePicks(json);
        var only = Assert.Single(picks);
        Assert.Equal("Fine", only.Name);
        Assert.Equal(300, only.AiWhy!.Length);
    }

    [Fact]
    public void One_broken_pick_costs_that_pick_not_the_answer()
    {
        var json = JsonDocument.Parse("""{"picks":[{"name":"Bad","url":"https://x.test/a","bitrate":"fast"},{"stationuuid":"z","name":"Good","url":"https://ok.test/a"}]}""").RootElement;
        Assert.Equal(["Good"], AiSearchClient.ParsePicks(json).Select(p => p.Name));
    }

    [Fact]
    public void The_parser_ignores_comments_unknown_events_and_bad_json()
    {
        var p = new AiSearchClient.SseParser();
        Assert.Null(p.Feed(": ping"));
        Assert.Null(p.Feed(""));
        p.Feed("event: whatever"); p.Feed("data: {}");
        Assert.Null(p.Feed(""));
        p.Feed("event: progress"); p.Feed("data: not json");
        Assert.Null(p.Feed(""));
        p.Feed("event: progress"); p.Feed("data: {\"text\":\"ok\"}");
        Assert.Equal("ok", Assert.IsType<AiProgress>(p.Feed("")).Text);
    }

    [Fact]
    public async Task Status_is_kept_once_answered_and_a_failed_check_is_asked_again()
    {
        var calls = 0;
        var c = Make(new Fake(_ => ++calls == 1 ? Json(HttpStatusCode.InternalServerError, "{}") : Json(HttpStatusCode.OK, """{"enabled":true}""")));
        Assert.Null(await c.IsEnabledAsync());          // failed: not kept
        Assert.True(await c.IsEnabledAsync());
        Assert.True(await c.IsEnabledAsync());          // kept
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Status_off_is_false_and_unreachable_is_unknown()
    {
        Assert.False(await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"enabled":false}"""))).IsEnabledAsync());
        Assert.Null(await Make(new Fake(_ => throw new HttpRequestException("down"))).IsEnabledAsync());
    }
}
