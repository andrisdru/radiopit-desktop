using System.Net;
using RadioPit.Core.Playback;
using Xunit;

namespace RadioPit.Core.Tests;

public class CastStreamsTests
{
    [Fact]
    public void Fmp4_is_recognised_by_the_map_tag_or_m4s_segments()
    {
        Assert.Equal(HlsFlavor.Fmp4, CastStreams.ClassifyHls("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:4,\nseg1.mp4"));
        Assert.Equal(HlsFlavor.Fmp4, CastStreams.ClassifyHls("#EXTM3U\n#EXTINF:4,\nseg1.M4S"));
    }

    [Fact]
    public void Raw_aac_segments_and_transport_streams_are_told_apart()
    {
        Assert.Equal(HlsFlavor.RawAac, CastStreams.ClassifyHls("#EXTM3U\n#EXTINF:10,\nchunk_1.aac"));
        Assert.Equal(HlsFlavor.TransportStream, CastStreams.ClassifyHls("#EXTM3U\n#EXTINF:10,\nseg_1.ts"));
        Assert.Equal(HlsFlavor.TransportStream, CastStreams.ClassifyHls(""));
    }

    [Fact]
    public void ForHls_picks_the_endpoint_and_mime_type_the_web_player_uses()
    {
        var (ts, tsType) = CastStreams.ForHls("https://x.example/live.m3u8", HlsFlavor.TransportStream);
        Assert.Equal("/hls-proxy", ts.AbsolutePath); Assert.Equal("application/x-mpegURL", tsType);
        var (f, fType) = CastStreams.ForHls("https://x.example/live.m3u8", HlsFlavor.Fmp4);
        Assert.Equal("/fmp4-stream", f.AbsolutePath); Assert.Equal("audio/mp4", fType);
        var (a, aType) = CastStreams.ForHls("https://x.example/live.m3u8?t=1&u=2", HlsFlavor.RawAac);
        Assert.Equal("/aac-stream", a.AbsolutePath); Assert.Equal("audio/aac", aType);
        Assert.Contains("url=https%3A%2F%2Fx.example%2Flive.m3u8%3Ft%3D1%26u%3D2", a.Query);
    }

    [Fact]
    public void FirstVariant_follows_a_master_playlist_and_asks_hls_proxy_for_the_real_media_playlist()
    {
        var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=64000\nhttps://radiopit.fm/hls-proxy?url=https%3A%2F%2Fx%2Fa.m3u8\n";
        var v = CastStreams.FirstVariant(master)!;
        Assert.Equal("/hls-proxy", v.AbsolutePath);
        Assert.Contains("_media=1", v.Query);

        // already asking for it: not added twice; relative lines are made absolute against the web host
        var rel = CastStreams.FirstVariant("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n/hls-proxy?url=a&_media=1\n")!;
        Assert.Equal("radiopit.fm", rel.Host);
        Assert.Equal(1, rel.Query.Split("_media=1").Length - 1);

        Assert.Null(CastStreams.FirstVariant("#EXTM3U\n#EXTINF:4,\nseg.ts")); // a media playlist is not a master
    }

    [Fact]
    public void FirstVariant_never_leaves_radiopit()
    {
        // The proxy rewrites every variant to itself; anything else would make us fetch an arbitrary host.
        Assert.Null(CastStreams.FirstVariant("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhttps://evil.example/a.m3u8\n"));
    }

    sealed class Canned(Func<Uri, string?> reply) : HttpMessageHandler
    {
        public readonly List<Uri> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request.RequestUri!);
            var body = reply(request.RequestUri!);
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.BadGateway) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Detect_goes_master_then_media_playlist_through_the_proxy_only()
    {
        var h = new Canned(u => u.Query.Contains("_media=1")
            ? "#EXTM3U\n#EXT-X-MAP:URI=\"i.mp4\"\n#EXTINF:4,\ns.m4s"
            : "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhttps://radiopit.fm/hls-proxy?url=https%3A%2F%2Fs%2Fa.m3u8\n");
        var flavor = await CastStreams.DetectAsync(new HttpClient(h), "https://s.example/master.m3u8");
        Assert.Equal(HlsFlavor.Fmp4, flavor);
        Assert.Equal(2, h.Seen.Count);
        Assert.All(h.Seen, u => Assert.Equal("radiopit.fm", u.Host)); // the station itself is never contacted
    }

    [Fact]
    public async Task Detect_falls_back_to_transport_stream_when_the_proxy_fails()
    {
        var flavor = await CastStreams.DetectAsync(new HttpClient(new Canned(_ => null)), "https://s.example/master.m3u8");
        Assert.Equal(HlsFlavor.TransportStream, flavor);
    }

    [Theory]
    [InlineData("FLAC", "/x", "audio/flac")]
    [InlineData("aac+", "/x", "audio/aac")]
    [InlineData("OGG", "/x", "audio/ogg")]
    [InlineData(null, "/live/stream.AAC", "audio/aac")]
    [InlineData(null, "/radio.opus", "audio/ogg")]
    [InlineData("MP3", "/x", "audio/mpeg")]
    [InlineData(null, "/stream", "audio/mpeg")]
    public void Plain_streams_get_a_mime_type_from_codec_then_address(string? codec, string path, string expected) =>
        Assert.Equal(expected, CastStreams.PlainContentType(codec, path));
}
