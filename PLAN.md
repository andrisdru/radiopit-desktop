# RadioPit desktop client — build & test plan

Goal: build a desktop RadioPit client **using only the public docs**
(https://github.com/andrisdru/radiopit-client-docs) and the live service, to prove
the docs are sufficient — and record every place where docs and server disagree
or the docs leave a gap.

Target now: **Windows**. Architecture keeps Linux (and macOS) possible later.

---

## 1. Stack

| Concern | Choice | Why |
|---|---|---|
| Language / runtime | C# / .NET 11 (SDK 11.0.101) | Cross-platform, mature HTTP/WebSocket/JSON in the BCL |
| UI | Avalonia 12 + Fluent2 theme, MVVM via CommunityToolkit.Mvvm | One UI for Windows/Linux/macOS |
| Audio | FFmpeg 7.1 via Sdcb.FFmpeg (decode) + NAudio.Wasapi (output) | FFmpeg handles MP3/AAC/Ogg/Opus/FLAC, HLS, ICY. *Changed from LibVLC:* VLC 3's `amem` only outputs S16N, so 24-bit sources could not be bit-perfect |
| HTTP | `HttpClient` with own redirect handler | Docs require: key never sent cross-host on redirect; URL guard on every hop |
| WebSocket | `System.Net.WebSockets.ClientWebSocket` | Plain WS, JSON text frames (ch. 3) |
| JSON | System.Text.Json, tolerant (ignore unknown, nullable optional) | Docs: new fields appear over time |
| Tray | Avalonia `TrayIcon` | Built in, cross-platform |
| Tests | xUnit + FluentAssertions; Avalonia.Headless for VM/UI tests | |
| Packaging (Win) | Velopack (installer + auto-update), portable zip | |

### Audio pipeline (normal + bit-perfect)

```
FFmpeg (demux + decode on our own thread; ICY + Ogg chain titles)
   └─► IAudioSink (WasapiSink)
        ├─ shared     swresample → device mix rate, float; own 10-band biquad EQ, volume, visualizer tap
        └─ exclusive  bit-perfect: samples kept as left-justified int32 at the source rate, repacked to the
                      device container (16 / 24-in-32 / 24 / 32); no volume / EQ / resampling / dither;
                      truncation check; DEVICE_STATE mode=bitperfect only when really bit-perfect
```
- Output device picker (also obeys remote `SET_OUTPUT`), remote `SET_MODE`, `SET_EQ`.
- If the device refuses the source format in exclusive mode → state `error` + clear message
  (never silently resample while claiming bit-perfect).
- Verified by test: random-noise WAVs (44.1/16, 48/24, 96/24) through the engine come out bit-identical.
- Verified live: Radio Paradise FLAC → Realtek in exclusive mode at 44.1 kHz/16-bit, bitperfect=True.
- Linux later: ALSA `hw:` sink for bit-perfect.

### Look & feel
- Fluent theme, dark/light follows system, Mica window backdrop on Windows 11, accent colour.
- Sidebar (Library / Discover / History / Devices / Settings + playlists), station card grid
  with logos, bottom now-playing bar (cover art, title, codec/bitrate badge, BIT-PERFECT badge,
  volume, visualizer, "Playing on…" device picker), full now-playing view with blurred art.
- **Tray**: close/minimise to tray (setting), tray menu (show, play/stop, recent stations,
  bit-perfect toggle, quit), tooltip with current song, start minimised option.

## 2. Solution layout

```
RadioPit.sln
├─ src/
│  ├─ RadioPit.Core/            net10.0 — NO platform deps (this is what "tests the docs")
│  │   ├─ Api/                  RadioPitApi (auth, stations, playlists, settings, sharing, history)
│  │   ├─ Directory/            radio-browser-compatible /json client
│  │   ├─ Sync/                 LiveSyncClient: WS connect, AUTH, backoff+jitter, library events
│  │   ├─ Remote/               DEVICE_HELLO, PING/PONG, DEVICES, DEVICE_STATE, COMMAND (player + controller)
│  │   ├─ Playback/             IAudioPlayer abstraction, IcyMetaPoller, PLS/M3U resolver, proxy fallback logic
│  │   ├─ Security/             UrlGuard (http/https only, block loopback/RFC1918/link-local/CGNAT/ULA, per redirect)
│  │   ├─ Art/                  iTunes cover-art lookup (switchable off)
│  │   └─ Models/               Station, Playlist, HistoryEntry, Device, messages
│  ├─ RadioPit.Audio/           FFmpeg engine, EQ, ring buffer, spectrum, PlaybackController
│  ├─ RadioPit.Platform.Windows/ DPAPI key store, SMTC media keys, autostart
│  ├─ RadioPit.Platform.Linux/  (later) libsecret/0600 file, MPRIS
│  └─ RadioPit.Desktop/         Avalonia app: views, view-models, tray
└─ tests/
   ├─ RadioPit.Core.Tests/      unit tests, offline (fake HTTP handler, in-process fake WS server)
   ├─ RadioPit.Contract.Tests/  LIVE tests vs api.radiopit.fm — one test per documented claim
   └─ RadioPit.Desktop.Tests/   Avalonia.Headless view-model / UI tests
```

Platform-specific services (`IKeyStore`, `IMediaKeys`, `IAutostart`) are interfaces
in Core, injected at startup → Linux port = new Platform project + system FFmpeg + an ALSA `hw:` sink.

## 3. Features, mapped to the docs

| Doc chapter | Feature in the app |
|---|---|
| 1 Accounts | Paste-key sign-in, validate at startup, 401 → ask for new key; optional "create account" (explicit button, shows key); sign-out = forget key + close WS |
| 2 Library | Playlists + stations tree with "Uncategorized"; add/edit/delete/move/reorder (drag & drop); playlist create/rename/delete/reorder; share toggle + copy link; import by share link; show M3U link |
| 3 Live sync | WS with AUTH, debounced (1 s) re-fetch on any library message, reconnect w/ backoff 1 s→60 s + jitter, re-fetch after reconnect |
| 4 Remote control | Player role (`kind: headless`, persistent deviceId, name "RadioPit Desktop (HOSTNAME)"), obey PLAY/PAUSE/SET_VOLUME/SET_STATION; controller role ("Playing on…" panel); setting to disable incoming control (`canPlay:false`) |
| 5 Playback | Direct play first → proxy/hls-proxy fallback, remembered per station; ICY / Ogg-comment title from FFmpeg, else `/api/icy-meta` every 15 s (stop after 3 empties); cover art via iTunes (toggle); logos with placeholder; optional stream-info report |
| 6 History | Read list; write on title change if `saveHistory`; PATCH art; clear (with confirm) |
| 7 Directory | Search (submit/300 ms debounce, limit+offset paging), tag/country/language filters (cached daily), add result to library |
| 8 Good client | `User-Agent: RadioPitDesktop/x.y (+repo url)`; key via DPAPI, never logged; plain-text rendering of all third-party strings; privacy note in About |

## 4. Phases

**Phase 0 — Setup (½ day)**
- Install: .NET 11 SDK (winget), FFmpeg comes from NuGet (Sdcb.FFmpeg.runtime.windows-x64).
- `git init`, solution skeleton, CI-able `dotnet test`.
- Test account: create one via `POST /api/auth/generate` **once**, add a custom station
  so it isn't purged after 2 months. Key stored in user-secrets / env `RADIOPIT_TEST_KEY`, never committed.

**Phase 1 — Core API + contract tests (docs ch. 1, 2, 7)**
- Implement `RadioPitApi`, models, redirect-safe handler.
- Write `RadioPit.Contract.Tests`: each test quotes the doc sentence it checks
  (status codes, response shapes, PUT-replaces semantics, playlist delete → stations
  uncategorized, reorder, share toggle keeps token, import, M3U format, settings 400 on bad values,
  directory multi-word search, `byurl`, `lossless` tag).
- First discrepancy log entries come out of this phase.

**Phase 2 — Minimal player (ch. 5)**
- Avalonia shell: sign-in, library tree, play/stop, volume, now-playing.
- FFmpeg player, UrlGuard pre-resolution of redirects, PLS/M3U resolver, proxy fallback,
  icy-meta poller, iTunes art.
- ⇒ First usable app.

**Phase 3 — Live sync + remote control (ch. 3, 4)**
- LiveSyncClient + RemoteControl; "Playing on…" panel; incoming-control toggle.
- Offline tests with an in-process fake WS server (reconnect, `registered:false` re-hello,
  bad params ignored, unknown types ignored).

**Phase 4 — Editing, directory, history, sharing (ch. 2, 6, 7)**
- Full library editing incl. drag-drop reorder, directory search UI, history view/writes.

**Phase 5 — Windows polish**
- Tray (minimize to tray, play/stop, recent stations), SMTC media keys + overlay,
  start with Windows, single instance, Velopack installer.

**Phase 6 — Verification & report**
- Run the full test matrix (below), then write `DOCS-FINDINGS.md` and (with your OK)
  turn findings into issues/PR on radiopit-client-docs, plus a PR adding this client to the README.

## 5. Testing strategy

1. **Unit tests (offline)** — library grouping, idempotent event apply, UrlGuard (IPv4/IPv6
   private ranges, redirects, `file:` etc.), PLS/M3U parsing, title splitting, backoff timing,
   DEVICE_STATE validation, command validation, history write rules (skip empty/station-name titles).
2. **Contract tests (live, opt-in)** — run only when `RADIOPIT_TEST_KEY` is set; clean up what they
   create; gentle on the server (sequential, no loops). These are the core "does the doc match
   the server" evidence.
3. **Cross-client end-to-end** — the strongest proof that the docs are enough:
   - Open the official web player (radiopit.fm) with the test key via Playwright.
   - Add/rename/delete/reorder in the web player → app updates live, and vice versa.
   - Web player "Playing on…" shows the Windows app → control it (station, volume, pause).
   - App as controller → drives the web player.
   - History rows written by the app appear in the web player.
4. **Desktop UI tests** — Avalonia.Headless for view-models; a manual/automated smoke run of the
   real window via Windows UI automation (screenshots for the record).
5. **Resilience checks** — kill network / sleep laptop → reconnect + re-fetch; dead station →
   error state, no tight retry; stream on port 8000 → direct, then proxy fallback.
6. **Security checklist (ch. 8)** — key not in logs/URLs; redirect to other host drops header
   (tested with a local redirecting test server); private-address station URLs refused;
   HTML-looking titles rendered as text.

## 6. Open questions / things to verify early (possible doc gaps)

- History `source`: no value for third-party clients — rows will show as `web`.
- `/api/auth/validate` 401 body `{valid:false}` vs general 401 `{error}` — check actual.
- Does the server answer WebSocket-level ping frames (for sync-only clients)?
- `PING` before `DEVICE_HELLO` — answered with `registered:false`?
- `kind` only allows `web|android|headless` — is a desktop app with UI still "headless"?
- UrlGuard vs FFmpeg following redirects itself: we pre-resolve redirects and hand FFmpeg the
  final URL; residual risk noted in DOCS-FINDINGS.md.
- `icy-meta` `bitrate`: README shows a string, API returns a number (see DOCS-FINDINGS.md).
