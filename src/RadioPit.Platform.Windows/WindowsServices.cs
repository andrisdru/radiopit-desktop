using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using RadioPit.Core;
using RadioPit.Core.Settings;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace RadioPit.Platform.Windows;

/// <summary>Key encrypted with DPAPI (CurrentUser scope) — only this Windows user can decrypt it (docs ch. 1, ch. 8).</summary>
public sealed class DpapiKeyStore(string path) : IKeyStore
{
    internal static readonly byte[] Entropy = "RadioPitDesktop.key.v1"u8.ToArray();

    public string? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) { Log.Warn("key load failed: " + e.GetType().Name); return null; }
    }

    public void Save(string key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
    }

    public void Delete() { try { File.Delete(path); } catch { } }
}

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string Name = "RadioPitDesktop";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string;
    }

    public static void Set(bool enabled, string exePath)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) k.SetValue(Name, $"\"{exePath}\" --minimized");
        else k.DeleteValue(Name, false);
    }
}

/// <summary>
/// One-time move from the app's old name "RadioPitWin" (≤ 0.1): settings folder, the DPAPI-encrypted
/// key (re-encrypted with the new entropy), the autostart entry, and the old cache folder.
/// Safe to call on every start; it does nothing once migrated.
/// </summary>
public static class LegacyMigration
{
    const string OldName = "RadioPitWin";
    static readonly byte[] OldEntropy = "RadioPitWin.key.v1"u8.ToArray();

    public static void Run(string dataDir, string cacheDir, string keyFileName)
    {
        var oldData = Path.Combine(Path.GetDirectoryName(dataDir)!, OldName);
        if (Directory.Exists(oldData) && !Directory.Exists(dataDir))
        {
            try
            {
                Directory.Move(oldData, dataDir);
                var key = Path.Combine(dataDir, keyFileName);
                if (File.Exists(key))
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(key), OldEntropy, DataProtectionScope.CurrentUser);
                    try { File.WriteAllBytes(key, ProtectedData.Protect(plain, DpapiKeyStore.Entropy, DataProtectionScope.CurrentUser)); }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
                Log.Info("migrated settings from " + OldName);
            }
            catch (Exception e) { Log.Warn("settings migration failed: " + e.GetType().Name); }
        }

        try
        {
            const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var k = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (k?.GetValue(OldName) is string)
            {
                k.DeleteValue(OldName, false);
                if (Environment.ProcessPath is { } exe) Autostart.Set(true, exe);
            }
        }
        catch (Exception e) { Log.Warn("autostart migration failed: " + e.GetType().Name); }

        // Old logs/image cache. Leave it alone if an old installer put the app itself there.
        var oldCache = Path.Combine(Path.GetDirectoryName(cacheDir)!, OldName);
        if (Directory.Exists(oldCache) && !Directory.Exists(Path.Combine(oldCache, "current")))
            try { Directory.Delete(oldCache, recursive: true); } catch { }
    }
}

/// <summary>
/// Media keys + the Windows media overlay (System Media Transport Controls). Uses a muted
/// Windows.Media.Playback.MediaPlayer purely as the SMTC host — audio itself goes through our pipeline.
/// </summary>
public sealed class MediaControls : IDisposable
{
    readonly MediaPlayer _host = new();
    readonly SystemMediaTransportControls _smtc;
    public event Action? PlayPressed, PausePressed, NextPressed, PreviousPressed;

    public MediaControls()
    {
        _host.CommandManager.IsEnabled = false;
        _smtc = _host.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = _smtc.IsPauseEnabled = _smtc.IsStopEnabled = true;
        _smtc.IsNextEnabled = _smtc.IsPreviousEnabled = true;
        _smtc.ButtonPressed += (_, e) =>
        {
            switch (e.Button)
            {
                case SystemMediaTransportControlsButton.Play: PlayPressed?.Invoke(); break;
                case SystemMediaTransportControlsButton.Pause or SystemMediaTransportControlsButton.Stop: PausePressed?.Invoke(); break;
                case SystemMediaTransportControlsButton.Next: NextPressed?.Invoke(); break;
                case SystemMediaTransportControlsButton.Previous: PreviousPressed?.Invoke(); break;
            }
        };
    }

    public void Update(bool playing, bool active, string? title, string? artist, string? artUrl)
    {
        try
        {
            _smtc.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : active ? MediaPlaybackStatus.Changing : MediaPlaybackStatus.Stopped;
            var u = _smtc.DisplayUpdater;
            u.Type = MediaPlaybackType.Music;
            u.MusicProperties.Title = title ?? "";
            u.MusicProperties.Artist = artist ?? "";
            u.MusicProperties.AlbumTitle = "RadioPit";
            u.Thumbnail = Uri.TryCreate(artUrl, UriKind.Absolute, out var art) && art.Scheme == Uri.UriSchemeHttps
                ? RandomAccessStreamReference.CreateFromUri(art) : null;
            u.Update();
        }
        catch (Exception e) { Log.Warn("SMTC update: " + e.Message); }
    }

    public void Dispose() { try { _smtc.IsEnabled = false; _host.Dispose(); } catch { } }
}
