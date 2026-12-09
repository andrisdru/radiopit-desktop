# RadioPit client docs — findings from building RadioPit Desktop

Things noticed while building a Windows client using only
https://github.com/andrisdru/radiopit-client-docs. Each item says what the
docs say, what the API actually did, and a suggestion.

## Mismatches between docs and API

1. **`/api/icy-meta` returns all-null for the README's own example URL.**
   `GET /api/icy-meta?url=https%3A%2F%2Fstream.radioparadise.com%2Fmp3-192`
   → `{"title":null,"stationName":null,"bitrate":null,"format":null}`
   (repeated several times, 2026-12-09), even though the stream sends
   `icy-metaint: 16000` and a non-empty `StreamTitle` (verified with our own
   decoder). The same call for `…/mellow-192` works:
   `{"title":"The Smashing Pumpkins - To Sheila","stationName":"Radio Paradise: Mellow Mix (192k mp3)","bitrate":192,"format":"MP3"}`.
   Possibly a cached failure on the server for that URL.
   *Suggestion:* check the server-side cache; document what an all-null
   answer means (no metadata vs. fetch failed) and how long it is cached.

2. **`bitrate` type.** The README example shows `"bitrate":"192"` (a string);
   the API returns a number (`"bitrate":192`).
   *Suggestion:* show a number in the example, or state that clients must
   accept both.

## Gaps (docs are silent or ambiguous)

3. **Device `kind` for a desktop app with a UI.** The remote-control chapter
   lists kinds, but a desktop player with its own window is none of them;
   we registered as `"headless"`. *Suggestion:* add a `"desktop"` kind, or
   say which existing kind desktop apps should use.

4. **History `source` for third-party clients.** No documented value fits a
   third-party client, so we leave the field out.
   *Suggestion:* say "omit it" or list an allowed value.

5. **Lossless streams without ICY titles.** Radio Paradise FLAC streams
   (Ogg) start with an empty `StreamTitle` and carry song titles only as Ogg
   chain comments at song changes. Worth a sentence in chapter 5: "for Ogg
   streams, read the Vorbis comments of each new chain".

6. **Redirects after the URL guard.** Chapter 5 says to check every redirect
   against the private-address block list, but common audio libraries
   (FFmpeg, libVLC) follow redirects internally. *Suggestion:* recommend
   resolving redirects yourself with a guarded HTTP probe first, and say
   that a library's own redirects are a residual risk.

7. **The web player ignores commands while it is controlling another
   device.** With the web's "Playing on" set to the Windows app, `PLAY` and
   `SET_STATION` sent to the web were relayed (no `ERROR`), but nothing
   happened; with "This browser" selected, the same `SET_STATION` played at
   once. Chapter 4 says a player obeys commands and doesn't mention this.
   *Suggestion:* either document it ("a device that is currently a
   controller ignores commands") or make the web obey; and in that state the
   web could register `canPlay: false` so other devices don't offer it as a
   target.

## Verified working end to end (Windows app ↔ official web player)

- Library sync both ways: station added on Windows appeared on the web in
  under 3 s; playlist created on the web appeared on Windows immediately;
  playlist deleted on Windows disappeared from the web.
- Remote control both ways: the web started a station on the Windows app
  (`SET_STATION`), the Windows app started and stopped playback in the
  browser; each side showed the other's live state, including the Windows
  app's output device and bit-perfect mode on the web.
- History written by Windows (`POST` + art `PATCH`) shows on the web.

## Small observations (no change needed)

- `GET /api/auth/validate` without a key → 400; with a wrong key → 401
  `{"valid":false}` — matches the docs.
- WebSocket `AUTH_OK` arrives without a `payload` field — fine, but a client
  that assumes every message has `payload` will break (ours did, briefly).
- Directory logos are often `.webp`; clients need a WebP-capable decoder.
- Directory search `name=paradise radio` ranks "Amiga Paradise Radio" above
  Radio Paradise — expected for a name search, but note that results are
  not relevance-ranked.
