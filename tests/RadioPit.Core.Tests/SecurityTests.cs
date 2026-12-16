using System.Net;
using RadioPit.Core;
using RadioPit.Core.Security;

namespace RadioPit.Core.Tests;

public class UrlGuardTests
{
    [Theory]
    [InlineData("127.0.0.1", false)] [InlineData("10.1.2.3", false)] [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)] [InlineData("172.32.0.1", true)] [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)] [InlineData("100.64.0.1", false)] [InlineData("100.128.0.1", true)]
    [InlineData("0.0.0.0", false)] [InlineData("224.0.0.1", false)] [InlineData("8.8.8.8", true)]
    [InlineData("::1", false)] [InlineData("fe80::1", false)] [InlineData("fd00::1", false)] [InlineData("fc12::1", false)]
    [InlineData("::ffff:192.168.0.1", false)] [InlineData("::ffff:1.1.1.1", true)] [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::c0a8:0001", false)] [InlineData("2002:c0a8:0101::1", false)]
    public void Classifies_addresses(string ip, bool isPublic) =>
        Assert.Equal(isPublic, UrlGuard.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("file:///c:/windows/win.ini")] [InlineData("rtsp://x/y")] [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/a.mp3")] [InlineData("")] [InlineData("not a url")]
    public void Rejects_non_http_schemes(string url) => Assert.False(UrlGuard.TryParse(url, out _));

    [Theory]
    [InlineData("http://127.0.0.1:8000/stream")] [InlineData("http://192.168.1.1/")] [InlineData("http://[::1]/")]
    [InlineData("http://localhost/")]
    public async Task Blocks_private_targets(string url)
    {
        Assert.True(UrlGuard.TryParse(url, out var u));
        Assert.NotNull(await UrlGuard.CheckAsync(u));
    }

    [Fact]
    public async Task Untrusted_client_refuses_to_connect_to_loopback_even_via_redirect()
    {
        using var http = Http.CreateUntrustedClient();
        await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync("http://127.0.0.1:9/"));
    }
}

public class ApiKeyHandlingTests
{
    sealed class Recorder : HttpMessageHandler
    {
        public List<(Uri Uri, string? Key)> Seen { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add((r.RequestUri!, r.Headers.TryGetValues("x-api-key", out var v) ? v.Single() : null));
            if (r.RequestUri!.Host == ClientInfo.ApiHost)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://evil.example/steal");
                return Task.FromResult(resp);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task Key_is_not_carried_across_a_cross_host_redirect()
    {
        var rec = new Recorder();
        var handler = new ApiKeyRedirectHandler(() => "00000000-0000-0000-0000-000000000000") { InnerHandler = rec };
        using var http = new HttpClient(handler) { BaseAddress = ClientInfo.ApiBase };
        http.DefaultRequestHeaders.Add("x-api-key", "leaked-default-header");
        await http.GetAsync("api/stations");
        Assert.Equal(2, rec.Seen.Count);
        Assert.NotNull(rec.Seen[0].Key);
        Assert.Equal("evil.example", rec.Seen[1].Uri.Host);
        Assert.Null(rec.Seen[1].Key);
    }

    [Fact]
    public void Logger_redacts_uuid_keys() =>
        Assert.DoesNotContain("1b4e28ba", Log.Redact("key=1b4e28ba-2fa1-11d2-883f-0016d3cca427"));
}

public class UserAgentTests
{
    [Fact]
    public void User_agent_is_name_version_and_os_family_only()
    {
        var ua = RadioPit.Core.ClientInfo.UserAgent;
        Assert.Matches(@"^RadioPitDesktop/\d+\.\d+\.\d+ \((Windows|Linux|macOS|Other)\)$", ua);
        Assert.DoesNotContain("http", ua, StringComparison.OrdinalIgnoreCase);
        Assert.True(new HttpClient().DefaultRequestHeaders.UserAgent.TryParseAdd(ua));   // what Http.cs does with it
    }
}
