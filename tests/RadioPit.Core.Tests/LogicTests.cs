using System.Text.Json;
using RadioPit.Core.Api;
using RadioPit.Core.Library;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Remote;
using RadioPit.Audio;

namespace RadioPit.Core.Tests;

public class PlaylistParserTests
{
    [Fact] public void Pls_takes_lowest_file_entry() =>
        Assert.Equal("http://a/1", PlaylistParsers.ParsePls("[playlist]\nFile2=http://a/2\nFile1=http://a/1\nNumberOfEntries=2"));
    [Fact] public void M3u_takes_first_non_comment_line() =>
        Assert.Equal("https://s/x.mp3", PlaylistParsers.ParseM3u("\uFEFF#EXTM3U\r\n#EXTINF:-1,Foo\r\nhttps://s/x.mp3\r\nhttps://s/y"));
    [Fact] public void Hls_detected_by_extension() => Assert.True(PlaylistParsers.LooksLikeHls(new Uri("https://x/live/master.m3u8?a=1"), null));
    [Fact] public void M3u8_is_not_plain_m3u() => Assert.False(PlaylistParsers.LooksLikeM3u(new Uri("https://x/a.m3u8"), "audio/mpegurl"));
    [Theory]
    [InlineData("Massive Attack - Teardrop", "Massive Attack", "Teardrop")]
    [InlineData("Just a title", null, "Just a title")]
    [InlineData("A - B - C", "A", "B - C")]
    public void Title_split_on_first_separator(string t, string? artist, string song) =>
        Assert.Equal((artist, song), PlaylistParsers.SplitTitle(t));
    [Fact] public void Proxy_url_is_encoded() =>
        Assert.Equal("https://radiopit.fm/proxy?url=http%3A%2F%2Fx%3A8000%2Fs%3Fa%3D1", StreamResolver.ProxyUrl("http://x:8000/s?a=1", false).AbsoluteUri);
    [Fact] public void Hls_proxy_url() => Assert.StartsWith("https://radiopit.fm/hls-proxy?url=", StreamResolver.ProxyUrl("https://x/a.m3u8", true).AbsoluteUri);
    [Fact] public void Itunes_term_replaces_separator_and_caps() =>
        Assert.Equal(80, CoverArtService.SearchTerm(new string('a', 50) + " - " + new string('b', 50)).Length);
    [Theory]
    [InlineData("https://is1-ssl.mzstatic.com/image/x/300x300bb.jpg", true)]
    [InlineData("http://is1-ssl.mzstatic.com/image/x.jpg", false)]
    [InlineData("https://evilmzstatic.com/x.jpg", false)]
    public void History_art_must_be_https_mzstatic(string url, bool ok) => Assert.Equal(ok, CoverArtService.IsHistoryArtUrl(url));
    [Theory]
    [InlineData("Radio Paradise", "Radio Paradise – Main Mix", false)]
    [InlineData("", "X", false)]
    [InlineData("Radio Paradise – Main Mix", "Radio Paradise – Main Mix", false)]
    [InlineData("Pink Floyd - Time", "Radio Paradise", true)]
    public void History_skips_station_names(string title, string station, bool real) =>
        Assert.Equal(real, HistoryWriter.IsRealTitle(title, station));
    [Theory]
    [InlineData("https://radiopit.fm/share/abc-123", "abc-123")]
    [InlineData("abc_123", "abc_123")]
    [InlineData("https://radiopit.fm/other", null)]
    public void Share_token_parsing(string input, string? token) => Assert.Equal(token, RadioPitApi.ParseShareToken(input));
}

public class LibraryTests
{
    static Station S(string id, string? pl, double order) => new() { Id = id, PlaylistId = pl, Name = id, Url = "https://x/" + id, Order = order };
    static Playlist P(string id, double order) => new() { Id = id, Name = id, Order = order };
    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Groups_by_playlist_with_uncategorized_for_null_and_unknown()
    {
        var snap = new LibrarySnapshot([P("b", 1), P("a", 0)], [S("s1", "a", 2), S("s2", "a", 1), S("s3", null, 0), S("s4", "gone", 5)]);
        var g = snap.Groups();
        Assert.Equal(["a", "b", PlaylistGroup.UncategorizedName], g.Select(x => x.Name));
        Assert.Equal(["s2", "s1"], g[0].Stations.Select(s => s.Id));
        Assert.Equal(["s3", "s4"], g[2].Stations.Select(s => s.Id));
    }

    [Fact]
    public void Updates_are_idempotent()
    {
        var snap = new LibrarySnapshot([P("a", 0)], [S("s1", "a", 0)]);
        var add = J("""{"_id":"s2","name":"n","url":"https://u","playlistId":"a","order":1,"unknownField":42}""");
        var once = snap.Apply("STATION_ADDED", add);
        var twice = once.Apply("STATION_ADDED", add);
        Assert.Equal(2, twice.Stations.Count);
        var del = J("""{"id":"s2"}""");
        Assert.Single(twice.Apply("STATION_DELETED", del).Apply("STATION_DELETED", del).Stations);
    }

    [Fact]
    public void Playlist_delete_moves_stations_to_uncategorized()
    {
        var snap = new LibrarySnapshot([P("a", 0)], [S("s1", "a", 0)]).Apply("PLAYLIST_DELETED", J("""{"id":"a"}"""));
        Assert.Empty(snap.Playlists);
        Assert.Null(snap.Stations[0].PlaylistId);
    }

    [Fact]
    public void Reorder_applies_orders()
    {
        var snap = new LibrarySnapshot([], [S("s1", null, 0), S("s2", null, 1)])
            .Apply("STATIONS_REORDERED", J("""[{"id":"s1","order":5},{"id":"s2","order":0}]"""));
        Assert.Equal(["s2", "s1"], snap.Groups()[0].Stations.Select(s => s.Id));
    }

    static readonly LibrarySnapshot Loaded = new([P("a", 0)], [S("s1", "a", 0), S("s2", null, 1)]) { IsLoaded = true };

    [Theory]
    [InlineData("*", "*")]
    [InlineData("a", "a")]
    [InlineData("-", "-")]
    [InlineData("gone", "*")]
    public void Opens_on_the_remembered_row_while_it_exists(string remembered, string shown) => Assert.Equal(shown, Loaded.RowToShow(remembered));

    [Fact]
    public void Before_the_first_load_nothing_is_hidden_and_nothing_counts_as_deleted()
    {
        // A live update that arrives ahead of the first load: its station shows, and the library still is not "loaded".
        var early = LibrarySnapshot.Empty.Apply("STATION_ADDED", J("""{"_id":"s9","name":"n","url":"https://u","order":1}"""));
        Assert.Equal("*", early.RowToShow("a"));
        Assert.False(early.IsLoaded);
    }

    [Theory]
    [InlineData("STATION_DELETED", "s1")]
    [InlineData("PLAYLIST_DELETED", "a")]
    public void A_loaded_library_stays_loaded_through_live_updates(string type, string id) =>
        Assert.True(Loaded.Apply(type, J($$"""{"id":"{{id}}"}""")).IsLoaded);

    [Fact]
    public void Deleting_the_playlist_on_show_goes_back_to_all_stations() =>
        Assert.Equal("*", Loaded.Apply("PLAYLIST_DELETED", J("""{"id":"a"}""")).RowToShow("a"));

    [Fact]
    public void Uncategorized_goes_back_to_all_stations_once_it_is_empty() =>
        Assert.Equal("*", Loaded.Apply("STATION_DELETED", J("""{"id":"s2"}""")).RowToShow("-"));

    [Fact] public void Unknown_type_is_ignored() => Assert.Same(LibrarySnapshot.Empty, LibrarySnapshot.Empty.Apply("SOMETHING_NEW", J("{}")));
}

public class RemoteTests
{
    static RemoteCommand? Parse(string json) => RemoteValidation.ParseCommand(JsonDocument.Parse(json).RootElement);
    const string Oid = "6650aa000000000000000001";

    [Fact] public void Device_id_rules() { Assert.True(RemoteValidation.IsDeviceId(RemoteValidation.NewDeviceId())); Assert.False(RemoteValidation.IsDeviceId("short")); Assert.False(RemoteValidation.IsDeviceId("has space in it!")); }
    [Fact] public void Name_capped_at_40() => Assert.True(RemoteValidation.DeviceName("RadioPit Desktop", new string('h', 60)).Length <= 40);

    [Fact] public void Valid_commands_parse()
    {
        Assert.IsType<RemoteCommand.Play>(Parse("""{"from":"x","action":"PLAY","params":{}}"""));
        Assert.Equal(40, Assert.IsType<RemoteCommand.SetVolume>(Parse("""{"action":"SET_VOLUME","params":{"volume":40}}""")).Volume);
        Assert.Equal(Oid, Assert.IsType<RemoteCommand.SetStation>(Parse("{\"action\":\"SET_STATION\",\"params\":{\"stationId\":\"" + Oid + "\"}}")).StationId);
        Assert.True(Assert.IsType<RemoteCommand.SetMode>(Parse("""{"action":"SET_MODE","params":{"mode":"bitperfect"}}""")).BitPerfect);
        var eq = Assert.IsType<RemoteCommand.SetEq>(Parse("""{"action":"SET_EQ","params":{"gains":[1,2,3,4,5,6,7,8,9,-12],"on":false}}"""));
        Assert.False(eq.On);
    }

    [Theory]
    [InlineData("""{"action":"SET_VOLUME","params":{"volume":101}}""")]
    [InlineData("""{"action":"SET_VOLUME","params":{"volume":"50"}}""")]
    [InlineData("""{"action":"SET_STATION","params":{"stationId":"../../etc"}}""")]
    [InlineData("""{"action":"SET_EQ","params":{"gains":[1,2,3],"on":true}}""")]
    [InlineData("""{"action":"SET_EQ","params":{"gains":[1,2,3,4,5,6,7,8,9,13],"on":true}}""")]
    [InlineData("""{"action":"SET_MODE","params":{"mode":"loud"}}""")]
    [InlineData("""{"action":"FORMAT_DISK","params":{}}""")]
    [InlineData("""{"params":{}}""")]
    [InlineData("""[]""")]
    public void Invalid_or_unknown_commands_are_ignored(string json) => Assert.Null(Parse(json));

    [Fact] public void State_is_sanitized_before_sending()
    {
        var s = new DeviceState { State = "dancing", StationId = "bad", Volume = 150, Output = new string('o', 200), Mode = "x", DeviceId = "me" }.Sanitized();
        Assert.Equal("error", s.State); Assert.Null(s.StationId); Assert.Equal(100, s.Volume);
        Assert.Equal(120, s.Output!.Length); Assert.Null(s.Mode); Assert.Null(s.DeviceId);
    }
}

public class RingBufferTests
{
    [Fact] public void Wraps_and_preserves_order()
    {
        var r = new RingBuffer(8);
        Assert.True(r.Write([1, 2, 3, 4, 5, 6]));
        var buf = new byte[4]; Assert.Equal(4, r.Read(buf));
        Assert.True(r.Write([7, 8, 9, 10, 11, 12]));
        var all = new byte[16]; var n = r.Read(all);
        Assert.Equal(new byte[] { 5, 6, 7, 8, 9, 10, 11, 12 }, all[..n]);
    }
    [Fact] public void Writer_times_out_when_full() => Assert.False(new RingBuffer(2).Write([1, 2, 3], timeoutMs: 50));
}

public class IcyParsingTests
{
    [Theory]
    [InlineData("StreamTitle='Massive Attack - Teardrop';StreamUrl='';", "Massive Attack - Teardrop")]
    [InlineData("StreamTitle='It''s - x';", "It''s - x")]
    [InlineData("StreamTitle='';", null)]
    [InlineData("nothing", null)]
    public void Parses_stream_title(string meta, string? title) => Assert.Equal(title, AudioEngine.ParseStreamTitle(meta));
    [Fact] public void Sanitize_strips_control_chars_and_caps() =>
        Assert.Equal(200, AudioEngine.Sanitize("a\u0001b" + new string('x', 300)).Length);
}
