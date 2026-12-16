using RadioPit.Core;
using Velopack;

namespace RadioPit.Desktop.Services;

/// <summary>
/// Looks for a newer RadioPit Desktop on radiopit.fm and installs it (Velopack). Does nothing when the app was not
/// started from an installed copy (dotnet run, a plain build folder), so development never shows an update banner.
/// Every failure is logged and swallowed: a missing network or feed must never get in the way of listening to radio.
/// </summary>
public sealed class UpdateService
{
    /// <summary>Folder on the RadioPit server that holds releases.win.json and the packages (build/publish-release.ps1 fills it).</summary>
    public const string FeedUrl = "https://radiopit.fm/desktop/releases/";

    readonly UpdateManager? _manager;
    UpdateInfo? _pending;

    public UpdateService()
    {
        try { _manager = new UpdateManager(FeedUrl); }
        catch (Exception e) { Log.Warn("updates: " + e.Message); }
    }

    /// <summary>True when this copy can update itself.</summary>
    public bool IsSupported => _manager?.IsInstalled == true;

    /// <summary>Version found by the last check that is newer than the running one, or null.</summary>
    public string? AvailableVersion => _pending?.TargetFullRelease.Version.ToString();

    /// <summary>Asks the server. Returns the newer version, or null when up to date, unsupported or unreachable.</summary>
    public async Task<string?> CheckAsync()
    {
        if (!IsSupported) return null;
        try
        {
            var info = await _manager!.CheckForUpdatesAsync();
            if (info is not null) _pending = info;
            return info?.TargetFullRelease.Version.ToString();
        }
        catch (Exception e)
        {
            Log.Warn("update check failed: " + e.Message);
            return null;
        }
    }

    /// <summary>
    /// Downloads the update found by <see cref="CheckAsync"/> (progress 0–100). On success the update is staged: call
    /// <see cref="ApplyOnExit"/> and then quit the app. Returns false if the download failed.
    /// </summary>
    public async Task<bool> DownloadAsync(Action<int> progress)
    {
        if (_manager is null || _pending is null) return false;
        try
        {
            await _manager.DownloadUpdatesAsync(_pending, progress);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("update download failed: " + e.Message);
            return false;
        }
    }

    /// <summary>
    /// Tells the updater to wait for this process to end, install the downloaded version and start it again. The
    /// caller must then shut the app down the normal way (audio released, tray icon removed, single-instance mutex freed).
    /// </summary>
    public bool ApplyOnExit()
    {
        if (_manager is null || _pending is null) return false;
        try
        {
            _manager.WaitExitThenApplyUpdates(_pending.TargetFullRelease, silent: false, restart: true);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("update apply", e);
            return false;
        }
    }
}
