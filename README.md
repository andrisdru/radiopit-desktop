# RadioPit Desktop

A cross-platform desktop client (Windows now, Linux next) for [RadioPit](https://radiopit.fm), first built only from the public
[client docs](https://github.com/andrisdru/radiopit-client-docs) to check that they are enough
to write a real client; later versions were also checked against the RadioPit web player and Android app. C# / .NET 11, Avalonia 12 (Linux later), FFmpeg + WASAPI audio.

- Library with playlists, live sync over WebSocket, sharing/import, drag-and-drop ordering, station info (ⓘ), and
  "Copy M3U link" - the account-wide playlist URL for VLC, Kodi or foobar2000 (library menu and playlist menu)
- Opens on the playlist you had open last time (remembered on this computer only; all stations if it no longer exists)
- Discover (RadioPit directory) searches like the web and Android: debounced, genre / country / language / quality
  (128+, 192+, 320+, lossless) filters, popular or A-Z order, endless scrolling, Browse view, remembered last search
  and **Ask AI**: describe what you want to hear in a sentence and get a few stations with a one-line reason each (the same
  feature as the web player and the Android app; shown only when the server has it on, and your sentence is sent to an AI service)
- First run: right after the app creates a new account it asks **What do you like to hear?** Tap genres or (when Ask AI
  is on) write it in your own words, which are sent to an AI service; the ticked stations become a playlist per genre
- Optional "Play through RadioPit's proxy" (off by default), automatic reconnect when a stream drops, optional autoplay on start
- **Bit-perfect** output: WASAPI exclusive at the stream's own rate and bit depth, no volume/EQ/resampling;
  a BIT-PERFECT badge only when the path really is bit-perfect
- Remote control both ways ("Playing on…"), history with cover art
- Chromecast through RadioPit's own receiver (the one the web player and the Android app use: song titles and cover art on
  the TV, history recorded by the TV), falling back to Google's Default Media Receiver; http streams go through RadioPit's https proxy
- 10-band EQ with the web player's bands and presets; smooth visualizer (shared spectrum, 16-bar mini view) and a full-screen overlay (bars, mirror, circle, waveform, line; press `F`)
- Light / dark theme, shared with the web player through the account settings
- Sleep timer, keyboard shortcuts (press `?` or F1), station logo lookup, M3U export
- **Send feedback** straight from the app. People who have used RadioPit for a while may be asked once or twice, in a small card that
  does not stop the music; "Don't ask again" is final on all their devices
- Tray: close/minimise to tray, tray menu, start with Windows, media keys (SMTC)

See [PLAN.md](PLAN.md) for the design.

## Build and run

```powershell
dotnet build RadioPit.slnx
dotnet run --project src/RadioPit.Desktop
```

## Tests

```powershell
# offline unit tests (incl. bit-perfect pipeline: PCM in == PCM out)
dotnet build tests/RadioPit.Core.Tests; tests/RadioPit.Core.Tests/bin/Debug/net11.0-windows10.0.19041.0/RadioPit.Core.Tests.exe

# LIVE contract tests against api.radiopit.fm, one per documented claim.
# Needs a key for a throw-away account in a file; skipped when absent. Creates and deletes its own objects.
$env:RADIOPIT_TEST_KEY_FILE = "$HOME\.radiopit-desktop\testkey.txt"
dotnet build tests/RadioPit.Contract.Tests; tests/RadioPit.Contract.Tests/bin/Debug/net11.0/RadioPit.Contract.Tests.exe
```

`tools/RadioPit.Probe` plays a URL headless and prints the negotiated audio path:
`RadioPit.Probe <url> [shared|exclusive] [seconds]`.

## Installer

```powershell
dotnet tool install -g vpk
pwsh build/pack.ps1 -Version 0.1.0   # → artifacts/releases: Setup.exe, portable zip
```

### Releasing an update

Installed copies check `https://radiopit.fm/desktop/releases/` on start (after ~10 s) and every 6 hours; when a newer
version is there, a card in the sidebar offers **Update and restart**. Settings → About has a manual **Check for updates**.
Nothing is checked when running from `dotnet run`.

```powershell
pwsh build/pack.ps1 -Version 0.1.1        # fetches the previous release first, so a small delta package is built too
pwsh build/publish-release.ps1 -WhatIf    # lists what would be uploaded
pwsh build/publish-release.ps1            # uploads packages first, releases.win.json last
```

The feed is a plain static folder served over HTTPS; `publish-release.ps1` uploads to it over ssh. Set
`RADIOPIT_RELEASE_HOST` (`user@host`) and `RADIOPIT_RELEASE_DIR` first, or pass `-RemoteHost` / `-RemoteDir`.
The version must go up with every release (SemVer); installs older than the first release containing the updater
have to be reinstalled once by hand.

## Licence

RadioPit Desktop is free software under the **GNU General Public License v3.0** — see [LICENSE](LICENSE).
It bundles FFmpeg (GPL-3.0) and other open-source components; their notices, licence texts and
the FFmpeg source location are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and
[licenses/](licenses/), and ship with every build.

## Using your own Chromecast receiver (forks)

`ClientInfo.CastReceiverAppId` is RadioPit's registered receiver application id (it is public, like in the web and Android
apps). If you fork and ship this client under another name, register your own receiver at the Google Cast Developer Console
and put its id there; `ClientInfo.CastDefaultReceiverAppId` (Google's Default Media Receiver) is the automatic fallback.
