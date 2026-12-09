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
    public static readonly Uri PrivacyPolicy = new("https://radiopit.fm/privacy/");
}
