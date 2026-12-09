using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioPit.Core.Remote;

// docs ch. 4 — remote control

public static class PlayerStates
{
    public const string Playing = "playing", Paused = "paused", Stopped = "stopped", Connecting = "connecting", Error = "error";
    public static readonly string[] All = [Playing, Paused, Stopped, Connecting, Error];
}

public static class OutputModes
{
    public const string Normal = "normal", BitPerfect = "bitperfect";
}

public static class Actions
{
    public const string Play = "PLAY", Pause = "PAUSE", SetVolume = "SET_VOLUME", SetStation = "SET_STATION",
        SetEq = "SET_EQ", SetMode = "SET_MODE", SetOutput = "SET_OUTPUT";
}

public sealed record DeviceState
{
    public string State { get; init; } = PlayerStates.Stopped;
    public string? StationId { get; init; }
    public int? Volume { get; init; }
    public string? Output { get; init; }
    public string? Mode { get; init; }
    /// <summary>Only on incoming DEVICE_STATE.</summary>
    public string? DeviceId { get; init; }

    /// <summary>"The whole payload is dropped if any field breaks its rule, so validate before sending."</summary>
    public DeviceState Sanitized() => this with
    {
        State = PlayerStates.All.Contains(State) ? State : PlayerStates.Error,
        StationId = StationId is not null && RemoteValidation.IsObjectId(StationId) ? StationId : null,
        Volume = Volume is { } v ? Math.Clamp(v, 0, 100) : null,
        Output = string.IsNullOrEmpty(Output) ? null : Output.Length > 120 ? Output[..120] : Output,
        Mode = Mode is OutputModes.Normal or OutputModes.BitPerfect ? Mode : null,
        DeviceId = null,
    };
}

public sealed record DeviceInfo
{
    public string DeviceId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public bool CanPlay { get; init; }
    public DeviceState? State { get; init; }
}

/// <summary>A validated incoming command. Anything invalid never becomes one of these.</summary>
public abstract record RemoteCommand(string From)
{
    public sealed record Play(string From) : RemoteCommand(From);
    public sealed record Pause(string From) : RemoteCommand(From);
    public sealed record SetVolume(string From, int Volume) : RemoteCommand(From);
    public sealed record SetStation(string From, string StationId) : RemoteCommand(From);
    public sealed record SetEq(string From, double[] Gains, bool On) : RemoteCommand(From);
    public sealed record SetMode(string From, bool BitPerfect) : RemoteCommand(From);
    public sealed record SetOutput(string From, string Output) : RemoteCommand(From);
}

public static partial class RemoteValidation
{
    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")] private static partial Regex DeviceIdRx();
    [GeneratedRegex("^[0-9a-fA-F]{24}$")] private static partial Regex ObjectIdRx();

    public static bool IsDeviceId(string? s) => s is not null && DeviceIdRx().IsMatch(s);
    public static bool IsObjectId(string? s) => s is not null && ObjectIdRx().IsMatch(s);

    public static string NewDeviceId()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(20, 0, (span, _) =>
        {
            Span<byte> rnd = stackalloc byte[span.Length];
            System.Security.Cryptography.RandomNumberGenerator.Fill(rnd);
            for (var i = 0; i < span.Length; i++) span[i] = alphabet[rnd[i] % alphabet.Length];
        });
    }

    /// <summary>Device name: 1–40 chars.</summary>
    public static string DeviceName(string app, string host)
    {
        var name = $"{app} ({host})";
        return name.Length <= 40 ? name : name[..40];
    }

    /// <summary>"Check them again yourself — the sender is another client." Returns null to ignore.</summary>
    public static RemoteCommand? ParseCommand(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        var from = payload.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString()! : "";
        if (!payload.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String) return null;
        payload.TryGetProperty("params", out var p);
        bool HasObj() => p.ValueKind == JsonValueKind.Object;

        switch (a.GetString())
        {
            case Actions.Play: return new RemoteCommand.Play(from);
            case Actions.Pause: return new RemoteCommand.Pause(from);
            case Actions.SetVolume:
                if (HasObj() && p.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number
                    && v.TryGetDouble(out var vol) && vol is >= 0 and <= 100 && !double.IsNaN(vol))
                    return new RemoteCommand.SetVolume(from, (int)Math.Round(vol));
                return null;
            case Actions.SetStation:
                if (HasObj() && p.TryGetProperty("stationId", out var s) && s.ValueKind == JsonValueKind.String && IsObjectId(s.GetString()))
                    return new RemoteCommand.SetStation(from, s.GetString()!);
                return null;
            case Actions.SetEq:
                if (!HasObj() || !p.TryGetProperty("gains", out var g) || g.ValueKind != JsonValueKind.Array || g.GetArrayLength() != 10) return null;
                var gains = new double[10];
                var i = 0;
                foreach (var e in g.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var d) || double.IsNaN(d) || d < -12 || d > 12) return null;
                    gains[i++] = d;
                }
                var on = !p.TryGetProperty("on", out var o) || o.ValueKind != JsonValueKind.False;
                return new RemoteCommand.SetEq(from, gains, on);
            case Actions.SetMode:
                if (HasObj() && p.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String
                    && m.GetString() is OutputModes.Normal or OutputModes.BitPerfect)
                    return new RemoteCommand.SetMode(from, m.GetString() == OutputModes.BitPerfect);
                return null;
            case Actions.SetOutput:
                if (HasObj() && p.TryGetProperty("output", out var op) && op.ValueKind == JsonValueKind.String
                    && op.GetString() is { Length: > 0 and <= 120 } outName)
                    return new RemoteCommand.SetOutput(from, outName);
                return null;
            default: return null; // "Ignore actions you do not support or recognise."
        }
    }
}
