using System.Net;
using System.Text;
using System.Text.Json;
using RadioPit.Audio;
using RadioPit.Core.Api;
using RadioPit.Core.Directory;
using RadioPit.Core.Library;
using RadioPit.Core.Models;
using RadioPit.Core.Playback;
using RadioPit.Core.Settings;
using RadioPit.Core.Taste;
using RadioPit.Platform.Windows;
using Xunit;

namespace RadioPit.Core.Tests;

/// <summary>The "What do you like to hear?" picker: the sentence, the chips, the search and the saving. All offline.</summary>
public class TasteTests
{
    // ------------------------------------------------------------------ a stand-in API and directory

    sealed record Sent(HttpMethod Method, string Path, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }

    sealed class Server : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];
        /// <summary>The Ask AI event stream it answers with.</summary>
        public string Ai { get; set; } = Result(("ai-pick", "because"));
        public bool DirectoryDown { get; set; }
        /// <summary>Requests to fail, by method, path and body.</summary>
        public Func<Sent, bool> Fails { get; set; } = _ => false;
        public Action<Sent>? OnRequest { get; set; }
        int _ids;

        public IEnumerable<Sent> To(HttpMethod method, string path) => Requests.Where(r => r.Method == method && r.Path.StartsWith(path, StringComparison.Ordinal));
        public List<Sent> Searches => To(HttpMethod.Get, "/json/stations/search").ToList();
        public List<Sent> AiCalls => To(HttpMethod.Post, "/api/ai-search").ToList();
        public List<Sent> StationPosts => To(HttpMethod.Post, "/api/stations").ToList();
        public List<Sent> PlaylistPosts => To(HttpMethod.Post, "/api/playlists").ToList();
        public List<Sent> Deletes => Requests.Where(r => r.Method == HttpMethod.Delete).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sent = new Sent(request.Method, request.RequestUri!.PathAndQuery,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            Requests.Add(sent);
            OnRequest?.Invoke(sent);
            if (Fails(sent)) return Reply("""{"error":"no"}""", HttpStatusCode.InternalServerError);
            if (sent.Path.StartsWith("/json/stations/search", StringComparison.Ordinal))
            {
                if (DirectoryDown) return Reply("{}", HttpStatusCode.BadGateway);
                var tag = sent.Path.Split("tagList=")[1].Split('&')[0];
                return Reply(JsonSerializer.Serialize(new[] { Entry(tag + "-one"), Entry(tag + "-two"), Entry("shared") }));
            }
            if (sent.Path == "/api/ai-search") return Reply(Ai, type: "text/event-stream");
            if (sent.Method == HttpMethod.Post)
            {
                var body = JsonSerializer.Deserialize<Dictionary<string, object?>>(sent.Body)!;
                body["_id"] = $"id{++_ids}";
                return Reply(JsonSerializer.Serialize(body), HttpStatusCode.Created);
            }
            return Reply("{}");
        }

        static HttpResponseMessage Reply(string body, HttpStatusCode code = HttpStatusCode.OK, string type = "application/json") =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, type) };

        static object Entry(string name) => new { stationuuid = name, name, url = Url(name), url_resolved = Url(name), codec = "MP3", bitrate = 128, favicon = "" };
    }

    static string Url(string name) => "https://s.test/" + name;

    static string Result(params (string Name, string Why)[] picks) =>
        "event: result\ndata: " + JsonSerializer.Serialize(new { picks = picks.Select(p => new { name = p.Name, url = Url(p.Name), ai_why = p.Why }) }) + "\n\n";

    const string Busy = "event: error\ndata: {\"error\":\"AI search is busy.\"}\n\n";

    static HttpClient Client(Server server) => new(server) { BaseAddress = new Uri("https://api.example.test/") };
    static TasteSearch Search(Server server) => new(new DirectoryClient(Client(server)), new AiSearchClient(Client(server)));

    static readonly IReadOnlySet<string> Nothing = new HashSet<string>();
    static TasteGenre Genre(string label) => TasteSentence.Genres.Single(g => g.Label == label);

    static TasteSentence Tapped(params string[] labels)
    {
        var s = new TasteSentence();
        foreach (var l in labels) s.Toggle(Genre(l));
        return s;
    }

    static Task<TasteFound> Find(Server server, TasteSentence sentence, IReadOnlySet<string>? have = null) =>
        Search(server).FindAsync(sentence.Prepare(aiOn: true)!, have ?? Nothing);

    static string[] Names(TasteGroup g) => g.Stations.Select(s => s.Name).ToArray();

    // ------------------------------------------------------------------ the sentence and the chips

    [Fact]
    public void The_chips_are_the_web_players_labels_and_tags()
    {
        Assert.Equal("Pop,Rock,Jazz,Classical,Electronic,Dance,Hip-hop,Country,Reggae,80s,90s,Chill,Lo-fi,News",
            string.Join(",", TasteSentence.Genres.Select(g => g.Label)));
        Assert.Equal("pop,rock,jazz,classical,electronic,dance,hiphop,country,reggae,80s,90s,chillout,lofi,news",
            string.Join(",", TasteSentence.Genres.Select(g => g.Tag)));
        Assert.Equal("My Picks", TasteSearch.PicksPlaylist);
    }

    [Fact]
    public void Chips_write_the_sentence_in_tap_order()
    {
        var s = Tapped("Jazz");
        Assert.Equal("I want to listen to Jazz", s.Text);
        s.Toggle(Genre("Rock"));
        Assert.Equal("I want to listen to Jazz and Rock", s.Text);
        s.Toggle(Genre("Pop"));
        Assert.Equal("I want to listen to Jazz, Rock and Pop", s.Text);
        s.Toggle(Genre("Rock"));
        Assert.Equal("I want to listen to Jazz and Pop", s.Text);
        s.Toggle(Genre("Jazz"));
        s.Toggle(Genre("Pop"));
        Assert.Equal("", s.Text);
        Assert.Null(s.Prepare(aiOn: true));
    }

    [Fact]
    public void A_chip_tapped_later_does_not_overwrite_typed_words()
    {
        var s = new TasteSentence { Text = "only my words" };
        s.Toggle(Genre("Jazz"));
        Assert.Equal("only my words", s.Text);
        Assert.True(s.IsPicked(Genre("Jazz")));
    }

    [Fact]
    public void Only_words_the_user_typed_go_to_Ask_AI_and_only_when_it_is_on()
    {
        Assert.Null(Tapped("Jazz").Prepare(aiOn: true)!.Words);
        Assert.Equal("calm evenings", new TasteSentence { Text = "  calm evenings " }.Prepare(aiOn: true)!.Words);
        Assert.Null(new TasteSentence { Text = "calm evenings" }.Prepare(aiOn: false));
    }

    [Fact]
    public void A_chip_tapped_after_typing_still_reaches_Ask_AI()
    {
        var s = new TasteSentence { Text = "jazz from Latvia" };
        s.Toggle(Genre("Jazz"));
        s.Toggle(Genre("Rock"));
        Assert.Equal("jazz from Latvia. Also: Rock", s.Prepare(aiOn: true)!.Words);
        Assert.Equal(TasteSentence.MaxLength, TasteSentence.Query(new string('x', 195), ["Rock"]).Length);
    }

    [Fact]
    public void A_typed_genre_lights_its_chip_without_rewriting_the_sentence()
    {
        var s = new TasteSentence { Text = "some Rock and popular things from Latvia" };
        var request = s.Prepare(aiOn: true)!;
        Assert.Equal(["Rock"], request.Genres.Select(g => g.Label));
        Assert.True(s.IsPicked(Genre("Rock")));
        Assert.Equal("some Rock and popular things from Latvia", s.Text);
    }

    [Fact]
    public void A_chip_switched_off_stays_off_although_the_words_still_name_it()
    {
        var s = new TasteSentence { Text = "rock and jazz" };
        s.Prepare(aiOn: true);
        s.Toggle(Genre("Rock"));
        Assert.Equal(["Jazz"], s.Prepare(aiOn: true)!.Genres.Select(g => g.Label));
    }

    [Fact]
    public void A_genre_rewritten_out_of_the_sentence_is_dropped()
    {
        var s = new TasteSentence { Text = "some rock" };
        s.Prepare(aiOn: true);
        s.Text = "jazz from Latvia";
        var request = s.Prepare(aiOn: true)!;
        Assert.Equal("jazz from Latvia", request.Words);
        Assert.Equal(["Jazz"], request.Genres.Select(g => g.Label));
        Assert.Equal("jazz from Latvia", s.Text);
    }

    [Theory]
    [InlineData("hip hop and lofi", "Hip-hop", true)]
    [InlineData("hip hop and lofi", "Lo-fi", true)]
    [InlineData("HIPHOP", "Hip-hop", true)]
    [InlineData("lo-fi beats", "Lo-fi", true)]
    [InlineData("chillout evenings", "Chill", true)]
    [InlineData("chill out", "Chill", true)]
    [InlineData("some country", "Country", true)]
    [InlineData("the country music", "Country", true)]
    [InlineData("hits of the 80s.", "80s", true)]
    [InlineData("best stations from my country", "Country", false)]
    [InlineData("popular things", "Pop", false)]
    [InlineData("rockabilly", "Rock", false)]
    [InlineData("k-pop", "Pop", false)]
    [InlineData("éjazz", "Jazz", false)]
    public void Genre_words(string text, string label, bool heard) => Assert.Equal(heard, TasteSentence.Mentions(text, label));

    // ------------------------------------------------------------------ finding

    [Fact]
    public async Task Chips_alone_are_answered_from_the_directory_without_AI()
    {
        var server = new Server();
        var found = await Find(server, Tapped("Jazz", "Rock"));

        Assert.Empty(server.AiCalls);
        Assert.Equal(2, server.Searches.Count);
        foreach (var part in new[] { "tagList=jazz", "order=votes", "reverse=true", "hidebroken=true", "limit=30" })
            Assert.Contains(part, server.Searches[0].Path);
        Assert.Equal(["Jazz", "Rock"], found.Groups.Select(g => g.Name));
        Assert.Equal(["jazz-one", "jazz-two", "shared"], Names(found.Groups[0]));
        Assert.Equal(["rock-one", "rock-two"], Names(found.Groups[1]));     // 'shared' is offered under one chip only
        Assert.Equal("", found.Status);
    }

    [Fact]
    public async Task A_genre_offers_at_most_eight_and_skips_what_is_saved()
    {
        var handler = new Many();
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.test/") };
        var search = new TasteSearch(new DirectoryClient(client), new AiSearchClient(client));
        var found = await search.FindAsync(Tapped("Pop").Prepare(false)!, new HashSet<string> { Url("n0") });
        Assert.Equal(TasteSearch.PerGenre, found.Groups[0].Stations.Count);
        Assert.Equal("n1", found.Groups[0].Stations[0].Name);
    }

    sealed class Many : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(Enumerable.Range(0, 30).Select(i => new { name = $"n{i}", url = Url($"n{i}") })),
                    Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task Typed_words_go_to_Ask_AI_in_the_catalogue_only_and_keep_a_group_of_their_own()
    {
        var server = new Server { Ai = Result(("lv-rock", "why"), ("lv-talk", "why")) };
        var found = await Find(server, new TasteSentence { Text = "some Rock from Latvia" });

        var body = Assert.Single(server.AiCalls).Json;
        Assert.Equal("some Rock from Latvia", body.GetProperty("query").GetString());
        Assert.Equal("desktop", body.GetProperty("client").GetString());
        Assert.False(body.GetProperty("web").GetBoolean());
        Assert.Equal(16, body.GetProperty("max").GetInt32());
        Assert.Equal(["My Picks", "Rock"], found.Groups.Select(g => g.Name));
        Assert.Equal(["lv-rock", "lv-talk"], Names(found.Groups[0]));
        Assert.Equal(["rock-one", "rock-two", "shared"], Names(found.Groups[1]));
    }

    [Fact]
    public async Task Discovers_Ask_AI_still_sends_neither_web_nor_max()
    {
        var server = new Server();
        await foreach (var _ in new AiSearchClient(Client(server)).AskAsync("calm jazz")) { }
        var body = Assert.Single(server.AiCalls).Json;
        Assert.Equal(["query", "client"], body.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Ask_AI_refusing_falls_back_to_the_chips()
    {
        var server = new Server { Ai = Busy };
        var sentence = Tapped("Jazz");
        sentence.Text = "something slow";
        var found = await Find(server, sentence);
        Assert.Equal(["Jazz"], found.Groups.Select(g => g.Name));
        Assert.Equal("AI search is busy. These are from your chips.", found.Status);
    }

    [Fact]
    public async Task Ask_AI_refusing_with_no_chips_says_why()
    {
        var server = new Server { Ai = Busy };
        var found = await Find(server, new TasteSentence { Text = "something slow" });
        Assert.Empty(found.Groups);
        Assert.Empty(server.Searches);
        Assert.Equal("AI search is busy.", found.Status);
    }

    [Fact]
    public async Task An_AI_pick_already_in_the_library_is_not_offered_again()
    {
        var found = await Find(new Server(), new TasteSentence { Text = "something" }, new HashSet<string> { Url("ai-pick") });
        Assert.Empty(found.Groups);
        Assert.Equal("You already have what matched.", found.Status);
    }

    [Fact]
    public async Task A_directory_failure_keeps_what_the_AI_found()
    {
        var server = new Server { DirectoryDown = true };
        var found = await Find(server, new TasteSentence { Text = "jazz at night" });
        Assert.Equal(["My Picks"], found.Groups.Select(g => g.Name));

        var chipsOnly = await Find(server, Tapped("Jazz"));
        Assert.Empty(chipsOnly.Groups);
        Assert.Contains("directory", chipsOnly.Status);
    }

    [Fact]
    public async Task A_dismissed_search_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Search(new Server()).FindAsync(Tapped("Jazz").Prepare(true)!, Nothing, ct: cts.Token));
    }

    // ------------------------------------------------------------------ adding

    static DirectoryStation Pick(string name, string codec = "mp3", int bitrate = 128, string? tags = null, string? favicon = "") =>
        new() { Name = name, Url = Url(name + "-raw"), UrlResolved = Url(name), Codec = codec, Bitrate = bitrate, Tags = tags, Favicon = favicon };

    static TasteGroup Group(string name, params string[] stations) => new(name, stations.Select(s => Pick(s)).ToList());

    static (TasteAdder Adder, LibraryStore Library) Adder(Server server)
    {
        var api = new RadioPitApi(Client(server));
        var library = new LibraryStore(api);
        return (new TasteAdder(api, library), library);
    }

    static string?[] InPlaylist(Server server, LibraryStore library, string name)
    {
        var id = library.Current.Playlists.Single(p => p.Name == name).Id;
        return server.StationPosts.Select(r => r.Json).Where(b => b.GetProperty("playlistId").GetString() == id)
            .Select(b => b.GetProperty("name").GetString()).ToArray();
    }

    [Fact]
    public async Task Each_group_becomes_a_playlist_holding_its_own_stations()
    {
        var server = new Server();
        var (adder, library) = Adder(server);
        var steps = new List<string>();
        var saved = new List<string>();
        var added = await adder.AddAsync([Group("My Picks", "a"), Group("Hip-hop", "b", "c")],
            (n, total) => steps.Add($"{n}/{total}"), (pick, st) => saved.Add($"{pick.Name}={st.Name}"));

        Assert.Equal(3, added);
        Assert.Equal(["My Picks", "Hip-hop"], server.PlaylistPosts.Select(r => r.Json.GetProperty("name").GetString()));
        Assert.Equal(["a"], InPlaylist(server, library, "My Picks"));
        Assert.Equal(["b", "c"], InPlaylist(server, library, "Hip-hop"));
        Assert.Equal(["1/3", "2/3", "3/3"], steps);
        Assert.Equal(["a=a", "b=b", "c=c"], saved);
        Assert.Equal(3, library.Current.Stations.Count);
        Assert.Empty(server.Deletes);
    }

    [Fact]
    public async Task A_station_is_saved_with_its_stream_info_and_marked_as_auto_added()
    {
        var server = new Server();
        var (adder, _) = Adder(server);
        await adder.AddAsync([new TasteGroup("Jazz", [Pick("hifi", codec: "flac", bitrate: 900, favicon: "https://s.test/logo.png"), Pick("plain")])]);

        var hifi = server.StationPosts[0].Json;
        Assert.Equal(Url("hifi"), hifi.GetProperty("url").GetString());                 // the resolved address
        Assert.Equal("https://s.test/logo.png", hifi.GetProperty("iconUrl").GetString());
        Assert.Equal("FLAC", hifi.GetProperty("codec").GetString());
        Assert.Equal(900, hifi.GetProperty("bitrate").GetInt32());
        Assert.True(hifi.GetProperty("lossless").GetBoolean());
        Assert.True(hifi.GetProperty("autoAdded").GetBoolean());
        var plain = server.StationPosts[1].Json;
        Assert.False(plain.GetProperty("lossless").GetBoolean());
        Assert.True(plain.GetProperty("autoAdded").GetBoolean());
        Assert.False(plain.TryGetProperty("iconUrl", out _));
    }

    [Fact]
    public async Task No_other_station_request_sends_autoAdded()
    {
        var server = new Server();
        var api = new RadioPitApi(Client(server));
        await api.AddStationAsync(new NewStation("Typed in", Url("x")));
        await api.AddStationAsync(DirectoryClient.ToNewStation(Pick("from-discover"), null));
        Assert.All(server.StationPosts, r => Assert.False(r.Json.TryGetProperty("autoAdded", out _)));
    }

    [Theory]
    [InlineData("FLAC", 0, null, true)]
    [InlineData("OGG", 800, null, true)]
    [InlineData("OGG", 128, "jazz, FLAC", true)]
    [InlineData("OGG", 128, "jazz", false)]
    [InlineData("", 0, "lossless", true)]
    [InlineData("UNKNOWN", 0, null, false)]
    [InlineData("MP3", 320, "lossless", false)]
    public void Lossless_follows_the_web_player(string codec, int bitrate, string? tags, bool lossless) =>
        Assert.Equal(lossless, TasteAdder.IsLossless(Pick("x", codec, bitrate, tags)));

    [Fact]
    public async Task A_playlist_of_the_same_name_is_reused()
    {
        var server = new Server();
        var (adder, library) = Adder(server);
        library.Set(new LibrarySnapshot([new Playlist { Id = "old", Name = "Jazz" }], []));
        await adder.AddAsync([Group("Jazz", "a")]);
        Assert.Empty(server.PlaylistPosts);
        Assert.Equal("old", server.StationPosts[0].Json.GetProperty("playlistId").GetString());
    }

    [Fact]
    public async Task One_failed_station_does_not_lose_the_rest()
    {
        var server = new Server { Fails = r => r.Body.Contains("\"name\":\"b\"") };
        var (adder, library) = Adder(server);
        Assert.Equal(2, await adder.AddAsync([Group("Jazz", "a", "b", "c")]));
        Assert.Equal(["a", "c"], library.Current.Stations.Select(s => s.Name));
        Assert.Empty(server.Deletes);
    }

    [Fact]
    public async Task A_failed_playlist_still_saves_the_stations()
    {
        var server = new Server { Fails = r => r.Path == "/api/playlists" };
        var (adder, _) = Adder(server);
        Assert.Equal(1, await adder.AddAsync([Group("Jazz", "a")]));
        Assert.False(server.StationPosts[0].Json.TryGetProperty("playlistId", out _));
    }

    [Fact]
    public async Task A_new_playlist_that_got_no_station_is_removed_but_an_old_one_is_kept()
    {
        var server = new Server { Fails = r => r.Path == "/api/stations" };
        var (adder, library) = Adder(server);
        library.Set(new LibrarySnapshot([new Playlist { Id = "old", Name = "Jazz" }], []));
        Assert.Equal(0, await adder.AddAsync([Group("Jazz", "a"), Group("Rock", "b")]));
        Assert.Equal("/api/playlists/id1", Assert.Single(server.Deletes).Path);
        Assert.Equal(["Jazz"], library.Current.Playlists.Select(p => p.Name));
    }

    [Fact]
    public async Task Dismissed_while_a_playlist_is_being_made_leaves_no_empty_playlist()
    {
        using var cts = new CancellationTokenSource();
        var server = new Server { OnRequest = r => { if (r.Path == "/api/playlists") cts.Cancel(); } };
        var (adder, library) = Adder(server);
        Assert.Equal(0, await adder.AddAsync([Group("Jazz", "a"), Group("Rock", "b")], stop: cts.Token));
        Assert.Single(server.PlaylistPosts);
        Assert.Empty(server.StationPosts);
        Assert.Single(server.Deletes);
        Assert.Empty(library.Current.Playlists);
    }

    [Fact]
    public async Task Dismissed_between_stations_adds_no_more_and_keeps_what_is_saved()
    {
        using var cts = new CancellationTokenSource();
        var server = new Server { OnRequest = r => { if (r.Path == "/api/stations") cts.Cancel(); } };
        var (adder, library) = Adder(server);
        Assert.Equal(1, await adder.AddAsync([Group("Jazz", "a", "b"), Group("Rock", "c")], stop: cts.Token));
        Assert.Single(server.StationPosts);
        Assert.Single(server.PlaylistPosts);
        Assert.Empty(server.Deletes);
        Assert.Single(library.Current.Stations);
    }

    // ------------------------------------------------------------------ the first station plays before it is saved

    [Fact]
    public void The_player_takes_on_the_saved_identity_of_the_station_it_started()
    {
        var settings = new AppSettings { LastStationId = "temp", RecentStations = ["temp", "other"] };
        var api = new RadioPitApi(Client(new Server()));
        using var player = new PlaybackController(new AudioEngine(), new WasapiSinkFactory(),
            new StreamResolver(new HttpClient()), api, settings, () => { });
        var unsaved = new Station { Id = "temp", Name = "A", Url = Url("a") };
        player.SelectStation(unsaved);

        player.Adopt(unsaved, new Station { Id = "saved", Name = "A", Url = Url("a") });

        Assert.Equal("saved", player.Station!.Id);
        Assert.Equal("saved", settings.LastStationId);
        Assert.Equal(["saved", "other"], settings.RecentStations);

        player.Adopt(unsaved, new Station { Id = "late", Url = Url("a") });   // something else is selected by now
        Assert.Equal("saved", player.Station!.Id);
    }
}
