using System.Text.Json;
using RadioPit.Core.Remote;

namespace RadioPit.Core.Settings;

/// <summary>Local, per-machine preferences. The key is NOT stored here (see IKeyStore).</summary>
public sealed class AppSettings
{
    public string DeviceId { get; set; } = RemoteValidation.NewDeviceId();
    public string? UserId { get; set; }
    public string? LastStationId { get; set; }
    /// <summary>The sidebar row shown last ("*" = all stations, "-" = Uncategorized, otherwise a playlist id); the app opens on it.</summary>
    public string SelectedPlaylist { get; set; } = "*";
    public int Volume { get; set; } = 80;
    public bool BitPerfect { get; set; }
    public string? OutputDeviceId { get; set; }
    public bool EqOn { get; set; }
    public double[] EqGains { get; set; } = new double[10];
    /// <summary>2 = the web player's bands (31 Hz–16 kHz). Older gains were for other bands and are reset.</summary>
    public int EqLayout { get; set; }
    public bool AllowRemoteControl { get; set; } = true;
    public bool CoverArt { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public bool StartMinimized { get; set; }
    public bool StartWithWindows { get; set; }
    public bool ReportStreamInfo { get; set; } = true;
    public string Theme { get; set; } = "dark"; // system | dark | light (account-wide; the server defaults to dark)
    public string VizMode { get; set; } = "bars"; // bars | mirror | line | circle | off (the band in Now Playing)
    /// <summary>The full-screen visualizer: bars | mirror | circle | wave | line. Local only, like the web (the account setting only knows bars, line, off).</summary>
    public string FullVizMode { get; set; } = "bars";
    public bool ShowVisualizer { get; set; } = true;
    /// <summary>Play every station through RadioPit's proxy (/proxy, /hls-proxy). Off by default, like Android's "Play through proxy".</summary>
    public bool ProxyStreams { get; set; }
    /// <summary>Start playing the last station when the app starts (otherwise it is only selected).</summary>
    public bool AutoPlayOnStart { get; set; }
    // Discover: the last search is remembered, like the web (filters as "Name|code" so the pickers can show them before the lists load).
    public string DiscoverQuery { get; set; } = "";
    public string? DiscoverTag { get; set; }
    public string? DiscoverCountry { get; set; }
    public string? DiscoverLanguage { get; set; }
    /// <summary>0 = any, 128 / 192 / 320 = at least that many kbps, -1 = lossless.</summary>
    public int DiscoverQuality { get; set; }
    /// <summary>popular | az</summary>
    public string DiscoverSort { get; set; } = "popular";
    public HashSet<string> ProxyStations { get; set; } = [];
    public List<string> RecentStations { get; set; } = [];
    public double WindowWidth { get; set; } = 1180;
    public double WindowHeight { get; set; } = 760;

    public void PushRecent(string stationId)
    {
        RecentStations.Remove(stationId);
        RecentStations.Insert(0, stationId);
        if (RecentStations.Count > 8) RecentStations.RemoveRange(8, RecentStations.Count - 8);
    }
}

public sealed class SettingsStore(string path)
{
    readonly object _gate = new();
    public string Path { get; } = path;

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), Json.Options);
                if (s is not null)
                {
                    if (!RemoteValidation.IsDeviceId(s.DeviceId)) s.DeviceId = RemoteValidation.NewDeviceId();
                    if (s.EqGains is not { Length: 10 } || s.EqLayout < 2) { s.EqGains = new double[10]; s.EqLayout = 2; }
                    return s;
                }
            }
        }
        catch { /* corrupt file → defaults */ }
        var fresh = new AppSettings();
        Save(fresh);
        return fresh;
    }

    public void Save(AppSettings s)
    {
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
            File.Move(tmp, Path, overwrite: true);
        }
    }
}

/// <summary>Where the account key lives — platform specific (DPAPI on Windows, libsecret/0600 on Linux).</summary>
public interface IKeyStore
{
    string? Load();
    void Save(string key);
    void Delete();
}
