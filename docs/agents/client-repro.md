# Reproducing client-specific playback failures

Unit tests and the browser rig (`tools/rig-scenarios/`) exercise jellyfin-web. Real users also play
through **Jellyfin for Android** (ExoPlayer, direct play) and **Jellyfin for Xbox** (jellyfin-uwp:
jellyfin-web in a WebView plus native app hooks). Both have broken in ways jellyfin-web never shows.
Reproduce a client report with the harness for that client BEFORE fixing, and re-run it after.

## 0. Find what the client actually did (server side)

Every failed playback request is logged as `ClientError server_observed: <route> returned <status>
to <client> (<device>)` and counted in `phantom_client_errors_total{source="server_observed"}`
(`PlaybackErrorObserver`). Web/Xbox clients also post their own JS / media errors (`ClientError
client_report …`, `source="client_report"`). Start from those lines: they name the client, device,
route (`video_stream`, `playback_info`, `live_stream_open`, `hls`, `audio_stream`) and status. The
exception behind a status is the `ExceptionMiddleware` ERROR at the same timestamp, with its stack on
the following lines.

Activity-log entries (`Playback stopped reported by app "Jellyfin for Android" … Stopped at "0" ms`)
confirm the client gave up.

## 1. Jellyfin for Android — `tools/client-repro/android-direct-play.sh`

No emulator needed: the failure modes live in the HTTP sequence, which the script replays exactly.
ExoPlayer direct play does `PlaybackInfo` (auto-opening the live stream), then requests
`/Videos/{id}/stream?static=true&MediaSourceId=X` **without `LiveStreamId`** — unlike jellyfin-web.
Jellyfin then resolves `X` against the item's *current* sources, so a source id that only exists on
the opened live stream fails (`ArgumentNullException: mediaSource` → HTTP 400). That was the
0.5.7.91 cold-first-play bug (fixed 0.5.7.92: the native-open source reports the item id).

```bash
BASE=https://<dev server> KEY=<api key> USER_ID=<user id> \
  tools/client-repro/android-direct-play.sh <item id>
```

- Use a **cold** title (available, never materialised) for first-play bugs — pick one from
  `availability_items` (`status='available'`) with no `materialised_state` row, and map
  `movie_<tmdb>` / `episode_<tmdb>_sNNeNN` to its item via `BaseItems.ExternalId`. Re-running on the
  same title then tests the already-materialised path. Movie AND episode (parity rule).
- PASS = both stream requests 200/206. The printout shows the opened source id vs the item's
  sources afterwards — they must match.
- A title that fails in step 1 failed materialise (no validated candidate etc.) — a different bug;
  pick another title.
- Running it materialises the title on the shared gostream — normal user-equivalent load.

## 2. Jellyfin for Xbox — `tools/client-repro/xbox-webview.mjs`

The Xbox app is jellyfin-web inside a WebView, plus two app-injected globals that change playback:
`UwpNativeVideoPlayer` (claims every URL, ahead of jellyfin-web's players) and
`UwpXboxHdmiSetupPlugin` (pre-play intercept that calls `getItem(item.Id)` and rejects on a null
Id). The harness runs the server's real jellyfin-web in headless Chromium with an Xbox user agent,
a 1080p TV viewport, and stubs of both globals installed before the page loads; it records every
stub call, page exception and ClientErrors post. It also catches Xbox-scale performance problems
(full-page shelves) when combined with CDP's `Performance.getMetrics`.

```bash
chromium --headless=new --no-sandbox --disable-gpu --remote-debugging-port=9337 \
  --user-data-dir="$(mktemp -d)" about:blank &
WS=$(curl -s localhost:9337/json/list | python3 -c "import json,sys;print([t for t in json.load(sys.stdin) if t['type']=='page'][0]['webSocketDebuggerUrl'])")
node tools/client-repro/xbox-webview.mjs "$WS" https://<dev server> <user> <password> \
  '#/details?id=<item>' my-scenario.js /path/to/outdir
pkill -f 'remote-debugging-port=9337'
```

`my-scenario.js` is page JavaScript evaluated after load (e.g. click the Trailer button and return
`window.__xbox.calls`). Expected for a trailer today: `canPlayUrl` is asked about the YouTube URL and
the plugin's patch declines it (`stubs {"nativePlayerPatched":true,"interceptPatched":true}`), and
`intercept` is skipped for the Id-less trailer item.

Limits: stubs model the app's *behaviour*, not the console media pipeline (codec support, HDR/HDMI
mode). A bug that only shows in the native player itself still needs the real console; capture its
server-side `ClientError` lines first.

## Test users and keys

Both harnesses need an API key (and the Xbox one a user/password). Create throwaway ones — insert a
row into Jellyfin's `ApiKeys`, `POST /Users/New`, set a password — and delete both afterwards
(also any `plugin_meta` `shelf_pins:<user>` rows a test created). Site-specific commands (which DB,
which pod) belong in the deployment's operator notes, not this repo.
