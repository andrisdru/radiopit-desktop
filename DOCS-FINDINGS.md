# RadioPit client docs — findings from building RadioPit Desktop

Things noticed while building a desktop client using only
https://github.com/andrisdru/radiopit-client-docs (at commit `749e071`), then
checked against the live API.

**Status:** items 1–5 were fixed in the guide in commit `0c1475b` (2026-12-09).

## Docs say something the API does not do

1. **`/api/icy-meta` `bitrate` is a number, not a string.**
   Chapter 5 ("`bitrate` — from `icy-br`, as a **string**") and the README
   example (`"bitrate":"192"`) both say string; the live API returns
   `"bitrate":192`. A strictly typed client that follows the docs
   fails to parse the response.
   *Fix:* say "a number (kbit/s), may be `null`", and update the README example.
   Covered by contract test `Icy_meta_bitrate_is_a_number`.

## Gaps — the docs are silent or ambiguous

2. **Device `kind` for a desktop app that has its own UI.** Chapter 4 says
   "Desktop and box players *without a RadioPit UI of their own* should use
   `headless`". The server only accepts `web`, `android`, `headless`, so a
   desktop app *with* a UI has no other choice.
   *Fix:* say "anything that is not the official web or Android app uses
   `headless`", or add a `desktop` kind on the server.

3. **`/api/icy-meta` never has a title for Ogg/FLAC streams.** The server
   only reads ICY metadata, and Ogg/FLAC streams carry their tags in-band, so for
   e.g. Radio Paradise FLAC it returns `stationName`, `bitrate` and `format`,
   but `title` stays `null` forever.
   *Fix:* add to chapter 5: "Ogg and FLAC streams carry titles in-band (Vorbis
   comments at each new chain); this endpoint cannot see them — read them from
   your decoder."

4. **Redirects followed by the audio library.** Chapter 5 says to apply the
   private-address check "for each redirect it follows", but audio libraries
   (FFmpeg, libVLC, ExoPlayer) follow redirects internally where a client
   cannot check them.
   *Fix:* recommend resolving redirects with your own guarded HTTP request
   first, handing the library the final URL, and accept the remaining risk.

5. **The web player ignores commands while it is controlling another
   device**, yet the tab keeps announcing `canPlay: true`, so other
   devices still offer it as a target and their `PLAY` / `SET_STATION` are
   relayed and silently dropped. Chapter 4 says players obey commands.
   *Fix (docs):* "a device that is currently controlling another one ignores
   incoming commands". *Better (web):* send `DEVICE_HELLO` with
   `canPlay: false` while controlling, and `true` again afterwards.

## Withdrawn (my mistakes; the docs were right)

- *"`/api/icy-meta` returns all-null for the README example."* The docs
  already say "the first answer is often all `null`". My manual checks were
  more than 5 minutes apart, and the server stops watching a stream after
  5 idle minutes, so each one was a first answer.
- *"No documented history `source` for third-party clients."* Chapter 6 says
  "There is no value for third-party clients yet, so leave it out."

## Verified working end to end (desktop app ↔ official web player)

- Library sync both ways: station added on the desktop appeared on the web in
  under 3 s; playlist created on the web appeared on the desktop immediately;
  playlist deleted on the desktop disappeared from the web.
- Remote control both ways: the web started a station on the desktop app
  (`SET_STATION`), the desktop app started and stopped playback in the
  browser; each side showed the other's live state, including the desktop
  app's output device and bit-perfect mode on the web.
- History written by the desktop app (`POST` + art `PATCH`) shows on the web.
- 37 live contract tests, one per documented claim, all pass
  (`tests/RadioPit.Contract.Tests`).

## Small observations (no change needed)

- `AUTH_OK` has no `payload` field — correct per the docs, but a client that
  assumes every message has `payload` breaks (ours did, briefly).
- Directory logos are often `.webp`; clients need a WebP-capable decoder.
