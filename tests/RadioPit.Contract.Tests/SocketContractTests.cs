using System.Text.Json.Nodes;
using static RadioPit.Contract.Tests.Live;

namespace RadioPit.Contract.Tests;

/// <summary>Chapters 3 (live sync) and 4 (remote control), spoken in raw JSON.</summary>
public class SocketContractTests
{
    static string NewDeviceId() => "ct" + Guid.NewGuid().ToString("N")[..14];

    [Fact] // "AUTH → AUTH_OK { protocol: 1 }" (top level)
    public async Task Auth_ok_carries_protocol_1()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        var m = await ws.AuthAsync(Key, await UserId());
        Assert.Equal("AUTH_OK", RawSocket.Type(m));
        Assert.Equal(1, m["protocol"]!.GetValue<int>());
    }

    [Fact] // ch. 3: an unknown key must not get a working session
    public async Task Wrong_key_is_refused()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        var m = await ws.AuthAsync(Guid.NewGuid().ToString(), await UserId());
        var refused = RawSocket.Type(m) == "AUTH_FAILED" || m["protocol"] is null;
        Assert.True(refused, "wrong key got AUTH_OK with protocol");
    }

    [Fact] // STATION_ADDED / _UPDATED carry the station; STATION_DELETED carries { id }
    public async Task Library_events_follow_rest_changes()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        Assert.Equal("AUTH_OK", RawSocket.Type(await ws.AuthAsync(Key, await UserId())));
        using var c = Client();
        var st = await AddStation(c, Tag("ws"));
        var id = Id(st);
        try
        {
            var added = await ws.WaitAsync(m => RawSocket.Type(m) == "STATION_ADDED" && m["payload"]?["_id"]?.GetValue<string>() == id);
            Assert.Equal(st["name"]!.GetValue<string>(), added["payload"]!["name"]!.GetValue<string>());

            await c.PutAsync($"api/stations/{id}", System.Net.Http.Json.JsonContent.Create(new { name = st["name"]!.GetValue<string>() + "u", url = st["url"]!.GetValue<string>(), playlistId = (string?)null }));
            await ws.WaitAsync(m => RawSocket.Type(m) == "STATION_UPDATED" && m["payload"]?["_id"]?.GetValue<string>() == id);
        }
        finally { await c.DeleteAsync($"api/stations/{id}"); }
        await ws.WaitAsync(m => RawSocket.Type(m) == "STATION_DELETED" && m["payload"]?["id"]?.GetValue<string>() == id);
    }

    [Fact] // PLAYLIST_ADDED / PLAYLIST_DELETED { id }
    public async Task Playlist_events()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        Assert.Equal("AUTH_OK", RawSocket.Type(await ws.AuthAsync(Key, await UserId())));
        using var c = Client();
        var pl = await AddPlaylist(c, Tag("wsp"));
        try { await ws.WaitAsync(m => RawSocket.Type(m) == "PLAYLIST_ADDED" && m["payload"]?["_id"]?.GetValue<string>() == Id(pl)); }
        finally { await c.DeleteAsync($"api/playlists/{Id(pl)}"); }
        await ws.WaitAsync(m => RawSocket.Type(m) == "PLAYLIST_DELETED" && m["payload"]?["id"]?.GetValue<string>() == Id(pl));
    }

    [Fact] // PING before DEVICE_HELLO → PONG { registered: false }; after → true
    public async Task Pong_reports_registration()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        await ws.AuthAsync(Key, await UserId());
        await ws.SendAsync(new { type = "PING" });
        var p1 = await ws.WaitAsync(m => RawSocket.Type(m) == "PONG");
        Assert.False(p1["payload"]!["registered"]!.GetValue<bool>());

        await ws.SendAsync(new { type = "DEVICE_HELLO", payload = new { deviceId = NewDeviceId(), name = "Contract test", kind = "headless", canPlay = false } });
        await ws.WaitAsync(m => RawSocket.Type(m) == "DEVICES");
        await ws.SendAsync(new { type = "PING" });
        var p2 = await ws.WaitAsync(m => RawSocket.Type(m) == "PONG");
        Assert.True(p2["payload"]!["registered"]!.GetValue<bool>());
    }

    [Fact] // two devices: DEVICES lists both; DEVICE_STATE relayed with deviceId; COMMAND relayed with from
    public async Task Devices_state_and_commands_are_relayed()
    {
        RequireKey();
        var uid = await UserId();
        string idA = NewDeviceId(), idB = NewDeviceId();
        await using var a = await RawSocket.ConnectAsync();
        await using var b = await RawSocket.ConnectAsync();
        await a.AuthAsync(Key, uid);
        await b.AuthAsync(Key, uid);
        await a.SendAsync(new { type = "DEVICE_HELLO", payload = new { deviceId = idA, name = "Contract A", kind = "headless", canPlay = true } });
        await b.SendAsync(new { type = "DEVICE_HELLO", payload = new { deviceId = idB, name = "Contract B", kind = "headless", canPlay = false } });

        var list = await a.WaitAsync(m => RawSocket.Type(m) == "DEVICES" && m["payload"]!.AsArray().Any(d => d!["deviceId"]!.GetValue<string>() == idB));
        Assert.Contains(list["payload"]!.AsArray(), d => d!["deviceId"]!.GetValue<string>() == idA);

        await a.SendAsync(new { type = "DEVICE_STATE", payload = new { state = "stopped", volume = 42 } });
        var st = await b.WaitAsync(m => RawSocket.Type(m) == "DEVICE_STATE" && m["payload"]?["deviceId"]?.GetValue<string>() == idA);
        Assert.Equal(42, st["payload"]!["volume"]!.GetValue<int>());

        await b.SendAsync(new { type = "COMMAND", payload = new { to = idA, action = "SET_VOLUME", @params = new { volume = 30 } } });
        var cmd = await a.WaitAsync(m => RawSocket.Type(m) == "COMMAND");
        Assert.Equal(idB, cmd["payload"]!["from"]!.GetValue<string>());
        Assert.Equal("SET_VOLUME", cmd["payload"]!["action"]!.GetValue<string>());
        Assert.Equal(30, cmd["payload"]!["params"]!["volume"]!.GetValue<int>());

        // "to must be a deviceId … with canPlay: true" → B cannot be targeted
        await a.SendAsync(new { type = "COMMAND", payload = new { to = idB, action = "PLAY", @params = new { } } });
        var err = await a.WaitAsync(m => RawSocket.Type(m) == "ERROR");
        Assert.Equal("unknown_target", err["payload"]!["code"]!.GetValue<string>());

        await b.SendAsync(new { type = "COMMAND", payload = new { to = idA, action = "SELF_DESTRUCT", @params = new { } } });
        var bad = await b.WaitAsync(m => RawSocket.Type(m) == "ERROR");
        Assert.Equal("bad_command", bad["payload"]!["code"]!.GetValue<string>());
        Assert.True(await a.NoneWithinAsync(m => RawSocket.Type(m) == "COMMAND", 2), "bad command was relayed");
    }

    [Fact] // COMMAND before DEVICE_HELLO → ERROR not_registered
    public async Task Command_before_hello_is_not_registered()
    {
        RequireKey();
        await using var ws = await RawSocket.ConnectAsync();
        await ws.AuthAsync(Key, await UserId());
        await ws.SendAsync(new { type = "COMMAND", payload = new { to = "nobody00000000", action = "PLAY", @params = new { } } });
        var err = await ws.WaitAsync(m => RawSocket.Type(m) == "ERROR");
        Assert.Equal("not_registered", err["payload"]!["code"]!.GetValue<string>());
    }

    [Fact] // "The whole payload is dropped if any field breaks its rule"
    public async Task Invalid_device_state_is_dropped()
    {
        RequireKey();
        var uid = await UserId();
        string idA = NewDeviceId(), idB = NewDeviceId();
        await using var a = await RawSocket.ConnectAsync();
        await using var b = await RawSocket.ConnectAsync();
        await a.AuthAsync(Key, uid); await b.AuthAsync(Key, uid);
        await a.SendAsync(new { type = "DEVICE_HELLO", payload = new { deviceId = idA, name = "Contract A", kind = "headless", canPlay = true } });
        await b.SendAsync(new { type = "DEVICE_HELLO", payload = new { deviceId = idB, name = "Contract B", kind = "headless", canPlay = false } });
        await b.WaitAsync(m => RawSocket.Type(m) == "DEVICES" && m["payload"]!.AsArray().Any(d => d!["deviceId"]!.GetValue<string>() == idA));

        await a.SendAsync(new { type = "DEVICE_STATE", payload = new { state = "dancing", volume = 50 } });
        Assert.True(await b.NoneWithinAsync(m => RawSocket.Type(m) == "DEVICE_STATE" && m["payload"]?["deviceId"]?.GetValue<string>() == idA, 3));
    }
}
