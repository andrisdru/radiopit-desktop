using System.Net;
using System.Text;
using RadioPit.Core.Api;
using RadioPit.Core.Feedback;
using Xunit;

namespace RadioPit.Core.Tests;

/// <summary>The feedback card: when the app may ask, and what it sends. Whom to ask is the server's decision. All offline.</summary>
public class FeedbackTests
{
    sealed class Server : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public Func<string, HttpResponseMessage> Reply { get; set; } = c =>
            c.StartsWith("GET") ? Json(HttpStatusCode.OK, """{"show":true,"title":"Hi","text":"What is missing?"}""")
            : c.Contains("/prompt") ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : Json(HttpStatusCode.Created, """{"ok":true}""");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var call = $"{r.Method} {r.RequestUri!.PathAndQuery} {(r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct))}".Trim();
            Calls.Add(call);
            return Reply(call);
        }
    }

    static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static FeedbackPrompter Make(Server s) => new(new RadioPitApi(new HttpClient(s) { BaseAddress = new Uri("https://api.example.test/") }));
    static TimeSpan Sec(int s) => TimeSpan.FromSeconds(s);

    [Fact]
    public async Task Asks_after_three_minutes_once_and_tells_the_server_first()
    {
        var s = new Server(); var p = Make(s);
        Assert.Null(await p.ListenedAsync(Sec(170), true));
        Assert.Empty(s.Calls);
        var q = await p.ListenedAsync(Sec(10), true);
        Assert.Equal(new FeedbackPrompt(true, "Hi", "What is missing?"), q);
        Assert.Equal(["GET /api/feedback/prompt?app=desktop", """POST /api/feedback/prompt {"answer":"shown"}"""], s.Calls);
        Assert.Null(await p.ListenedAsync(Sec(9000), true));
        Assert.Equal(2, s.Calls.Count);
    }

    [Fact]
    public async Task Waits_while_the_screen_is_taken()
    {
        var s = new Server(); var p = Make(s);
        Assert.Null(await p.ListenedAsync(Sec(600), false));
        Assert.Empty(s.Calls);
        Assert.NotNull(await p.ListenedAsync(Sec(10), true));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"show":false}""")]
    [InlineData(HttpStatusCode.OK, """{"show":true}""")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.BadGateway, "<html>")]
    public async Task No_card_when_the_server_says_no_or_cannot_say(HttpStatusCode code, string body)
    {
        var s = new Server { Reply = _ => Json(code, body) }; var p = Make(s);
        Assert.Null(await p.ListenedAsync(Sec(180), true));
        Assert.Single(s.Calls);
    }

    [Fact]
    public async Task No_card_when_shown_cannot_be_saved()
    {
        var s = new Server(); var ok = s.Reply;
        s.Reply = c => c.StartsWith("POST") ? Json(HttpStatusCode.InternalServerError, "{}") : ok(c);
        Assert.Null(await Make(s).ListenedAsync(Sec(180), true));
    }

    [Fact]
    public async Task Sends_the_message_and_does_not_ask_afterwards()
    {
        var s = new Server(); var p = Make(s);
        Assert.Null(await p.SendAsync("More jazz", " me@example.org ", fromCard: false));
        var body = Assert.Single(s.Calls);
        Assert.Contains("\"text\":\"More jazz\"", body);
        Assert.Contains("\"email\":\"me@example.org\"", body);
        Assert.Contains("\"app\":\"desktop\"", body);
        Assert.Contains($"\"version\":\"{ClientInfo.Version}\"", body);
        Assert.Contains("\"via\":\"menu\"", body);
        Assert.Null(await p.ListenedAsync(Sec(900), true));
        Assert.Single(s.Calls);
    }

    [Fact]
    public async Task Says_what_went_wrong()
    {
        var s = new Server(); var p = Make(s);
        Assert.Equal("Write a few words first.", await p.SendAsync("  ", "", true));
        Assert.Empty(s.Calls);
        s.Reply = _ => Json(HttpStatusCode.TooManyRequests, """{"error":"Try again tomorrow."}""");
        Assert.Equal("Try again tomorrow.", await p.SendAsync("Hi", "", true));
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.InternalServerError })
        {
            s.Reply = _ => Json(code, """{"error":"internal detail"}""");
            Assert.Equal(FeedbackPrompter.SendFailed, await p.SendAsync("Hi", "", true));
        }
        s.Reply = _ => throw new HttpRequestException("offline");
        Assert.Equal(FeedbackPrompter.SendFailed, await p.SendAsync("Hi", "", true));
    }

    [Fact]
    public async Task Never_and_signing_out()
    {
        var s = new Server(); var p = Make(s);
        await p.NeverAsync();
        Assert.Equal("""POST /api/feedback/prompt {"answer":"never"}""", Assert.Single(s.Calls));
        await p.ListenedAsync(Sec(180), true);
        p.Reset();
        Assert.Null(await p.ListenedAsync(Sec(170), true));
        Assert.NotNull(await p.ListenedAsync(Sec(10), true));
    }
}
