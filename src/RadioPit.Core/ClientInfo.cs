namespace RadioPit.Core;

/// <summary>Identity and well-known endpoints (docs: README "The two hosts", ch. 8 "Identify yourself").</summary>
public static class ClientInfo
{
    public const string AppName = "RadioPitDesktop";
    public static string Version { get; } =
        typeof(ClientInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public const string ProjectUrl = "https://github.com/andrisdru/radiopit-client-docs";
    public static string UserAgent => $"{AppName}/{Version} (+{ProjectUrl})";

    public static readonly Uri ApiBase = new("https://api.radiopit.fm/");
    public static readonly Uri WebBase = new("https://radiopit.fm/");
    public static readonly Uri WebSocketUri = new("wss://api.radiopit.fm");
    public const string ApiHost = "api.radiopit.fm";

    /// <summary>
    /// RadioPit's own Chromecast receiver (https://radiopit.fm/cast-receiver.html): song titles and cover art on the
    /// TV, branding, automatic reconnect, song history written by the TV. The id is public (it is in the web player and
    /// the Android app too). **Forks:** register your own receiver in the Google Cast console and change this, so your
    /// users do not load RadioPit's page and poll RadioPit's API.
    /// </summary>
    public const string CastReceiverAppId = "CD1939E5";
    /// <summary>Google's Default Media Receiver: used when RadioPit's own receiver cannot be launched.</summary>
    public const string CastDefaultReceiverAppId = "CC1AD845";
    public static readonly Uri PrivacyPolicy = new("https://radiopit.fm/privacy/");
}
