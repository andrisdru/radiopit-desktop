using RadioPit.Core.Playback;
using RadioPit.Core.Security;
using Xunit;

namespace RadioPit.Core.Tests;

public class ProxyAndReconnectTests
{
    /// <summary>A handler that fails the test if anything is sent: proxy mode must not contact the station.</summary>
    sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("proxy mode must not contact the station: " + request.RequestUri);
        }
    }

    static (StreamResolver R, NoNetwork H) Resolver()
    {
        var h = new NoNetwork();
        return (new StreamResolver(new HttpClient(h)), h);
    }

    [Theory]
    [InlineData("http://stream.example.org:8000/live", false)]
    [InlineData("https://example.org/radio.pls", false)]
    [InlineData("https://example.org/hls/master.m3u8", true)]
    [InlineData("https://example.org/hls/master.m3u8?token=abc", true)]
    public void ResolveForProxy_never_touches_the_network_and_detects_hls_by_address(string url, bool hls)
    {
        var (r, h) = Resolver();
        var res = r.ResolveForProxy(url);
        Assert.True(res.ViaProxy);
        Assert.Equal(hls, res.IsHls);
        Assert.Equal(new Uri(url), res.Uri);
        Assert.Equal(0, h.Calls);
    }

    [Theory]
    [InlineData("ftp://example.org/stream")]
    [InlineData("file:///c:/secret.mp3")]
    [InlineData("not a url")]
    [InlineData("")]
    public void ResolveForProxy_refuses_other_schemes_and_junk(string url)
    {
        var (r, _) = Resolver();
        Assert.Throws<BlockedUrlException>(() => r.ResolveForProxy(url));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000/")]
    [InlineData("http://localhost/stream")]
    [InlineData("http://192.168.1.10:8000/live")]
    [InlineData("http://10.0.0.5/live")]
    [InlineData("http://169.254.1.1/")]
    [InlineData("http://[::1]/live")]
    [InlineData("http://[fd00::1]/live")]
    public void ResolveForProxy_still_refuses_private_literal_addresses(string url)
    {
        var (r, _) = Resolver();
        Assert.Throws<BlockedUrlException>(() => r.ResolveForProxy(url));
    }

    [Fact]
    public void CheckLiteral_allows_public_addresses_and_host_names_without_resolving_them()
    {
        Assert.Null(UrlGuard.CheckLiteral(new Uri("http://8.8.8.8/stream")));
        Assert.Null(UrlGuard.CheckLiteral(new Uri("https://this-name-does-not-resolve.invalid/live"))); // no DNS here
    }

    [Fact]
    public void ProxyUrl_uses_the_right_endpoint_and_escapes_the_address()
    {
        var plain = StreamResolver.ProxyUrl("http://a.example/x?y=1&z=2", hls: false);
        Assert.Equal("radiopit.fm", plain.Host);
        Assert.Equal("/proxy", plain.AbsolutePath);
        Assert.Contains("url=http%3A%2F%2Fa.example%2Fx%3Fy%3D1%26z%3D2", plain.Query);
        Assert.Equal("/hls-proxy", StreamResolver.ProxyUrl("https://a.example/m.m3u8", hls: true).AbsolutePath);
    }

    [Fact]
    public void Reconnect_delays_grow_then_repeat_the_last_one()
    {
        var secs = Enumerable.Range(0, 8).Select(i => (int)ReconnectPolicy.DelayFor(i).TotalSeconds).ToArray();
        Assert.Equal([2, 4, 8, 15, 20, 20, 20, 20], secs);
        Assert.Equal(TimeSpan.FromSeconds(2), ReconnectPolicy.DelayFor(-5)); // never throws
    }

    [Fact]
    public void Reconnect_gives_up_after_ten_minutes_only()
    {
        var start = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(ReconnectPolicy.ShouldGiveUp(start, start.AddMinutes(9).AddSeconds(59)));
        Assert.True(ReconnectPolicy.ShouldGiveUp(start, start.AddMinutes(10)));
    }
}
