namespace RadioPit.Core;

/// <summary>Identity and well-known endpoints (docs: README "The two hosts", ch. 8 "Identify yourself").</summary>
public static class ClientInfo
{
    public const string AppName = "RadioPitDesktop";
    public static string Version { get; } =
        typeof(ClientInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    /// <summary>Sent to RadioPit, the directory and the stations: name, version and OS family only (no link, no personal details).</summary>
    public static string UserAgent => $"{AppName}/{Version} ({Platform})";

    /// <summary>The OS family, so server logs can tell the Windows build from the Linux one. Nothing more specific.</summary>
    public static string Platform =>
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Other";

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
