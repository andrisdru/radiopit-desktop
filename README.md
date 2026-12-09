# RadioPit Desktop

A cross-platform desktop client (Windows now, Linux next) for [RadioPit](https://radiopit.fm), built only from the public
[client docs](https://github.com/andrisdru/radiopit-client-docs) to check that they are enough
to write a real client. C# / .NET 11, Avalonia 12 (Linux later), FFmpeg + WASAPI audio.

- Library with playlists, live sync over WebSocket, sharing/import, M3U link
- Discover (radio-browser directory) with genre/country/lossless filters
- **Bit-perfect** output: WASAPI exclusive at the stream's own rate and bit depth, no volume/EQ/resampling;
  a BIT-PERFECT badge only when the path really is bit-perfect
- Remote control both ways ("Playing on…"), history with cover art
- Chromecast output (Default Media Receiver; http streams go through RadioPit's https proxy)
- 10-band EQ with the web player's bands and presets; visualizer (bars, mirror, line, circle) and full screen
- Light / dark theme, shared with the web player through the account settings
- Sleep timer, keyboard shortcuts (press `?` or F1), station logo lookup, M3U export
- Tray: close/minimise to tray, tray menu, start with Windows, media keys (SMTC)

See [PLAN.md](PLAN.md) for the design and [DOCS-FINDINGS.md](DOCS-FINDINGS.md) for what we found
in the docs.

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

## Licence

RadioPit Desktop is free software under the **GNU General Public License v3.0** — see [LICENSE](LICENSE).
It bundles FFmpeg (GPL-3.0) and other open-source components; their notices, licence texts and
the FFmpeg source location are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and
[licenses/](licenses/), and ship with every build.
