using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static RadioPit.Contract.Tests.Live;

namespace RadioPit.Contract.Tests;

/// <summary>Chapter 1 — accounts and keys.</summary>
public class AccountTests
{
    [Fact] // "400 { error: API key required } — no header at all"
    public async Task Validate_without_key_is_400()
    {
        using var c = Client(withKey: false);
        var r = await c.GetAsync("api/auth/validate");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact] // "401 { valid: false }"
    public async Task Validate_with_unknown_key_is_401_valid_false()
    {
        using var c = Client(withKey: false);
        c.DefaultRequestHeaders.Add("x-api-key", Guid.NewGuid().ToString());
        var j = await Json(await c.GetAsync("api/auth/validate"), HttpStatusCode.Unauthorized);
        Assert.False(j["valid"]!.GetValue<bool>());
    }

    [Fact] // "200 { valid: true, userId, playlistToken }"
    public async Task Validate_with_key_returns_user_and_playlist_token()
    {
        RequireKey();
        using var c = Client();
        var j = await Json(await c.GetAsync("api/auth/validate"));
        Assert.True(j["valid"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(j["userId"]?.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(j["playlistToken"]?.GetValue<string>()));
    }

    [Fact] // ch. 2 errors: "401 — no key, or an unknown one" (library endpoints)
    public async Task Library_without_key_is_401()
    {
        using var c = Client(withKey: false);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("api/stations")).StatusCode);
    }
}

/// <summary>Chapter 2 — library. Every test creates its own objects and deletes them.</summary>
public class LibraryTests
{
    [Fact] // "GET /api/stations, /api/playlists — sorted by order"
    public async Task Lists_are_sorted_by_order()
    {
        RequireKey();
        using var c = Client();
        foreach (var path in new[] { "api/stations", "api/playlists" })
        {
            var arr = (await Json(await c.GetAsync(path))).AsArray();
            var orders = arr.Select(n => n!["order"]!.GetValue<double>()).ToList();
            Assert.Equal(orders.OrderBy(o => o), orders);
        }
    }

    [Fact] // "POST needs name and url (400 otherwise)"
    public async Task Add_station_without_url_is_400()
    {
        RequireKey();
        using var c = Client();
        var r = await c.PostAsJsonAsync("api/stations", new { name = Tag("nourl") });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact] // "Unknown or foreign ids get 404"
    public async Task Unknown_ids_are_404()
    {
        RequireKey();
        using var c = Client();
        const string bogus = "000000000000000000000000";
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync($"api/stations/{bogus}", new { name = "x", url = "https://example.com/", playlistId = (string?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.DeleteAsync($"api/stations/{bogus}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync($"api/playlists/{bogus}", new { name = "x" })).StatusCode);
    }

    [Fact] // station lifecycle: 201 + station, added at the end; PUT 200; stream-info 200; DELETE
    public async Task Station_lifecycle()
    {
        RequireKey();
        using var c = Client();
        var name = Tag("st");
        var st = await AddStation(c, name);
        var id = Id(st);
        try
        {
            Assert.Equal(name, st["name"]!.GetValue<string>());
            var all = (await Json(await c.GetAsync("api/stations"))).AsArray();
            Assert.Equal(id, Id(all[^1]!)); // "Added at the end"

            var upd = await Json(await c.PutAsJsonAsync($"api/stations/{id}", new { name = name + "-2", url = "https://stream.radioparadise.com/mp3-192", playlistId = (string?)null }));
            Assert.Equal(name + "-2", upd["name"]!.GetValue<string>());

            var si = await Json(await c.PutAsJsonAsync($"api/stations/{id}/stream-info", new { codec = "MP3", bitrate = 192, lossless = false }));
            Assert.Equal(id, Id(si));
        }
        finally
        {
            var del = await c.DeleteAsync($"api/stations/{id}");
            Assert.True(del.IsSuccessStatusCode, $"cleanup DELETE → {(int)del.StatusCode}");
        }
        Assert.DoesNotContain((await Json(await c.GetAsync("api/stations"))).AsArray(), n => Id(n!) == id);
    }

    [Fact] // "DELETE /api/playlists/:id — its stations are not deleted; they move to Uncategorized"
    public async Task Deleting_a_playlist_moves_its_stations_to_uncategorized()
    {
        RequireKey();
        using var c = Client();
        var pl = await AddPlaylist(c, Tag("pl"));
        var st = await AddStation(c, Tag("st"), Id(pl));
        try
        {
            Assert.Equal(Id(pl), st["playlistId"]!.GetValue<string>());
            var del = await Json(await c.DeleteAsync($"api/playlists/{Id(pl)}"));
            Assert.True(del["success"]!.GetValue<bool>());
            var again = (await Json(await c.GetAsync("api/stations"))).AsArray().Single(n => Id(n!) == Id(st))!;
            Assert.Null(again["playlistId"]?.GetValue<string>());
        }
        finally { await c.DeleteAsync($"api/stations/{Id(st)}"); await c.DeleteAsync($"api/playlists/{Id(pl)}"); }
    }

    [Fact] // reorder: "{ success: true }", and GET reflects the new order
    public async Task Reorder_stations()
    {
        RequireKey();
        using var c = Client();
        var a = await AddStation(c, Tag("a"));
        var b = await AddStation(c, Tag("b"));
        try
        {
            var aOrder = a["order"]!.GetValue<double>();
            var bOrder = b["order"]!.GetValue<double>();
            var r = await Json(await c.PutAsJsonAsync("api/stations/reorder", new { items = new[] { new { id = Id(a), order = bOrder }, new { id = Id(b), order = aOrder } } }));
            Assert.True(r["success"]!.GetValue<bool>());
            var ids = (await Json(await c.GetAsync("api/stations"))).AsArray().Select(n => Id(n!)).ToList();
            Assert.True(ids.IndexOf(Id(b)) < ids.IndexOf(Id(a)), "b should now come before a");
        }
        finally { await c.DeleteAsync($"api/stations/{Id(a)}"); await c.DeleteAsync($"api/stations/{Id(b)}"); }
    }

    [Fact] // sharing: toggle; token stable across off/on; public GET; 404 when not public; import 201
    public async Task Share_public_view_and_import()
    {
        RequireKey();
        using var c = Client();
        using var anon = Client(withKey: false);
        var pl = await AddPlaylist(c, Tag("share"));
        var st = await AddStation(c, Tag("st"), Id(pl));
        string? importedPl = null; List<string> importedSt = [];
        try
        {
            var on = await Json(await c.PutAsync($"api/playlists/{Id(pl)}/share", null));
            Assert.True(on["isPublic"]!.GetValue<bool>());
            var token = on["shareToken"]!.GetValue<string>();

            var pub = await Json(await anon.GetAsync($"api/playlists/public/{token}"));
            Assert.Equal(Id(pl), Id(pub));
            Assert.Single(pub["stations"]!.AsArray());

            var off = await Json(await c.PutAsync($"api/playlists/{Id(pl)}/share", null));
            Assert.False(off["isPublic"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"api/playlists/public/{token}")).StatusCode);

            var on2 = await Json(await c.PutAsync($"api/playlists/{Id(pl)}/share", null));
            Assert.Equal(token, on2["shareToken"]!.GetValue<string>()); // "stays the same"

            var imp = await Json(await c.PostAsync($"api/playlists/import/{token}", null), HttpStatusCode.Created);
            importedPl = Id(imp["playlist"]!);
            importedSt = imp["stations"]!.AsArray().Select(n => Id(n!)).ToList();
            Assert.NotEqual(Id(pl), importedPl);
            Assert.Single(importedSt);
        }
        finally
        {
            foreach (var s in importedSt) await c.DeleteAsync($"api/stations/{s}");
            if (importedPl is not null) await c.DeleteAsync($"api/playlists/{importedPl}");
            await c.DeleteAsync($"api/stations/{Id(st)}");
            await c.DeleteAsync($"api/playlists/{Id(pl)}");
        }
    }

    [Fact] // "GET /playlist/:playlistToken[.m3u] → M3U of all stations", no key
    public async Task M3u_lists_all_stations()
    {
        RequireKey();
        using var c = Client();
        var token = (await Json(await c.GetAsync("api/auth/validate")))["playlistToken"]!.GetValue<string>();
        var urls = (await Json(await c.GetAsync("api/stations"))).AsArray().Select(n => n!["url"]!.GetValue<string>()).ToList();
        using var anon = Client(withKey: false);
        foreach (var path in new[] { $"playlist/{token}", $"playlist/{token}.m3u" })
        {
            var r = await anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var m3u = await r.Content.ReadAsStringAsync();
            Assert.StartsWith("#EXTM3U", m3u.TrimStart('﻿'));
            foreach (var u in urls) Assert.Contains(u, m3u);
        }
    }

    [Fact] // settings: "{ vizMode, theme, saveHistory }"; PUT any subset; bad types 400
    public async Task User_settings_round_trip()
    {
        RequireKey();
        using var c = Client();
        var s = await Json(await c.GetAsync("api/user/settings"));
        Assert.NotNull(s["vizMode"]); Assert.NotNull(s["theme"]); Assert.NotNull(s["saveHistory"]);
        var save = s["saveHistory"]!.GetValue<bool>();

        var bad = await c.PutAsJsonAsync("api/user/settings", new { saveHistory = "yes" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // PUT the same value back (subset) — must succeed and change nothing.
        var r = await c.PutAsJsonAsync("api/user/settings", new { saveHistory = save });
        Assert.True(r.IsSuccessStatusCode, $"PUT settings → {(int)r.StatusCode}");
        Assert.Equal(save, (await Json(await c.GetAsync("api/user/settings")))["saveHistory"]!.GetValue<bool>());
    }
}

/// <summary>Chapter 5 — playback helpers.</summary>
public class PlaybackTests
{
    [Fact] // "GET /api/icy-meta?url= → { title, stationName, bitrate, format }. No key needed."
    public async Task Icy_meta_shape_without_key()
    {
        using var c = Client(withKey: false);
        var j = await Json(await c.GetAsync("api/icy-meta?url=" + Uri.EscapeDataString("https://stream.radioparadise.com/mellow-192")));
        var o = j.AsObject();
        foreach (var k in new[] { "title", "stationName", "bitrate", "format" }) Assert.True(o.ContainsKey(k), $"missing {k}");
    }

    [Fact] // "The server starts watching a stream on its first request, so the first answer is often all null"
    public async Task Icy_meta_has_a_title_once_the_server_watches_the_stream()
    {
        using var c = Client(withKey: false);
        var url = "api/icy-meta?url=" + Uri.EscapeDataString("https://stream.radioparadise.com/mp3-192");
        string? title = null;
        for (var i = 0; i < 4 && string.IsNullOrEmpty(title); i++)
        {
            if (i > 0) await Task.Delay(3000);
            title = (await Json(await c.GetAsync(url)))["title"]?.GetValue<string>();
        }
        Assert.False(string.IsNullOrEmpty(title), "no title after 4 polls");
    }

    [Fact] // docs ch. 5 say bitrate is "a string" — the API sends a number (DOCS-FINDINGS #1)
    public async Task Icy_meta_bitrate_is_a_number()
    {
        using var c = Client(withKey: false);
        var url = "api/icy-meta?url=" + Uri.EscapeDataString("https://stream.radioparadise.com/mp3-192");
        JsonNode? br = null;
        for (var i = 0; i < 4 && br is null; i++)
        {
            if (i > 0) await Task.Delay(3000);
            br = (await Json(await c.GetAsync(url)))["bitrate"];
        }
        Assert.NotNull(br);
        Assert.Equal(System.Text.Json.JsonValueKind.Number, br!.GetValueKind());
    }

    [Fact] // "https://radiopit.fm/proxy?url= — stream relay"
    public async Task Proxy_relays_audio()
    {
        using var c = Client(withKey: false, web: true);
        using var req = new HttpRequestMessage(HttpMethod.Get, "proxy?url=" + Uri.EscapeDataString("https://stream.radioparadise.com/mp3-128"));
        using var r = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith("audio/", r.Content.Headers.ContentType?.MediaType ?? "");
        await using var s = await r.Content.ReadAsStreamAsync();
        var buf = new byte[4096];
        Assert.True(await s.ReadAtLeastAsync(buf, 1024, throwOnEndOfStream: false) >= 1024);
    }

    [Fact] // ch. 5 security: the proxy must not reach private addresses
    public async Task Proxy_refuses_private_targets()
    {
        using var c = Client(withKey: false, web: true);
        var r = await c.GetAsync("proxy?url=" + Uri.EscapeDataString("http://127.0.0.1/"));
        Assert.False(r.IsSuccessStatusCode, $"proxy to loopback → {(int)r.StatusCode}");
    }
}

/// <summary>Chapter 6 — history.</summary>
public class HistoryTests
{
    [Fact] // POST 201 (or 200 refresh), newest first; title/stationName/stationUrl required; art only *.mzstatic.com
    public async Task Add_read_and_art_rules()
    {
        RequireKey();
        using var c = Client();
        var missing = await c.PostAsJsonAsync("api/history", new { stationName = "x", stationUrl = "https://example.com/" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var title = "RadioPitDesktop contract test - " + DateTime.UtcNow.ToString("HHmmss");
        var r = await c.PostAsJsonAsync("api/history", new { stationName = "Contract test", stationUrl = "https://stream.radioparadise.com/mp3-128", title });
        Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, $"POST history → {(int)r.StatusCode}");
        var entry = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        var id = Id(entry);

        var list = (await Json(await c.GetAsync("api/history"))).AsArray();
        Assert.True(list.Count <= 200);
        Assert.Equal(id, Id(list[0]!)); // newest first

        var badArt = await c.PatchAsJsonAsync($"api/history/{id}/art", new { artworkUrl = "https://evil.example.com/a.jpg" });
        Assert.Equal(HttpStatusCode.BadRequest, badArt.StatusCode);
        var goodArt = await c.PatchAsJsonAsync($"api/history/{id}/art", new { artworkUrl = "https://is1-ssl.mzstatic.com/image/thumb/Music/x/600x600bb.jpg" });
        Assert.True(goodArt.IsSuccessStatusCode, $"PATCH art (mzstatic) → {(int)goodArt.StatusCode}");
    }
}

/// <summary>Chapter 7 — directory (radio-browser compatible).</summary>
public class DirectoryTests
{
    [Theory]
    [InlineData("json/stations/topvote/5")]
    [InlineData("json/stations/topclick/5")]
    [InlineData("json/stations/search?name=paradise&limit=5")]
    [InlineData("json/stations/bytag/jazz?limit=5")]
    [InlineData("json/stations/bycountryexact/Germany?limit=5")]
    public async Task Station_endpoints_return_radio_browser_records(string path)
    {
        using var c = Client(withKey: false);
        var arr = (await Json(await c.GetAsync(path))).AsArray();
        Assert.NotEmpty(arr);
        foreach (var n in arr)
        {
            Assert.False(string.IsNullOrEmpty(n!["stationuuid"]?.GetValue<string>()));
            Assert.NotNull(n["url_resolved"] ?? n["url"]);
        }
    }

    [Fact]
    public async Task Byuuid_and_byurl_find_the_same_station()
    {
        using var c = Client(withKey: false);
        var first = (await Json(await c.GetAsync("json/stations/topvote/1"))).AsArray()[0]!;
        var uuid = first["stationuuid"]!.GetValue<string>();
        var byUuid = (await Json(await c.GetAsync($"json/stations/byuuid/{uuid}"))).AsArray();
        Assert.Equal(uuid, byUuid.Single()!["stationuuid"]!.GetValue<string>());
        var url = first["url"]!.GetValue<string>();
        var byUrl = (await Json(await c.GetAsync("json/stations/byurl?url=" + Uri.EscapeDataString(url)))).AsArray();
        Assert.Contains(byUrl, n => n!["stationuuid"]!.GetValue<string>() == uuid);
    }

    [Theory]
    [InlineData("json/tags?limit=5")]
    [InlineData("json/countries?limit=5")]
    [InlineData("json/languages?limit=5")]
    public async Task Facets_have_name_and_count(string path)
    {
        using var c = Client(withKey: false);
        var arr = (await Json(await c.GetAsync(path))).AsArray();
        Assert.NotEmpty(arr);
        Assert.All(arr, n => { Assert.NotNull(n!["name"]); Assert.NotNull(n["stationcount"]); });
    }

    [Fact]
    public async Task Stats()
    {
        using var c = Client(withKey: false);
        var j = await Json(await c.GetAsync("json/stats"));
        Assert.True(j["stations"]!.GetValue<int>() > 1000);
    }
}
