#!/usr/bin/env bash
# Replays the request sequence Jellyfin for Android (ExoPlayer, direct play) sends when a user
# presses Play, against a live server:
#   1. POST /Items/{id}/PlaybackInfo?AutoOpenLiveStream=true  (opens Phantom's native-open source)
#   2. GET  /Videos/{id}/stream?static=true&MediaSourceId=X        <- Android omits LiveStreamId
#   3. GET  /Videos/{id}/stream?static=true&MediaSourceId=X&LiveStreamId=Y   (what jellyfin-web sends)
#   4. POST /Items/{id}/PlaybackInfo (no auto-open)                  <- the item's sources afterwards
# Step 2 is the one that broke on cold first play (ArgumentNullException 'mediaSource', 0.5.7.91).
# Use a COLD title (available, not yet materialised) to reproduce first-play behaviour; a second
# run on the same title exercises the already-materialised path.
#
# Usage: BASE=https://<server> KEY=<api key> USER_ID=<user id, N format> \
#        tools/client-repro/android-direct-play.sh <item id>
# Exit 0 when both stream requests return 200/206, 1 otherwise. Prints source ids at each step.
set -uo pipefail
: "${BASE:?BASE=https://<jellyfin>}" "${KEY:?KEY=<api key>}" "${USER_ID:?USER_ID=<user id>}"
ITEM="${1:?item id}"
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
H="X-Emby-Token: $KEY"
# Minimal direct-play profile: mkv/mp4 direct play, no transcoding (like ExoPlayer direct play).
PROFILE='{"DeviceProfile":{"MaxStreamingBitrate":120000000,"DirectPlayProfiles":[{"Type":"Video","Container":"mkv,mp4"}],"TranscodingProfiles":[],"ContainerProfiles":[],"CodecProfiles":[],"SubtitleProfiles":[{"Format":"srt","Method":"External"}]}}'
pi() { curl -s -m 300 -X POST -H "$H" -H 'Content-Type: application/json' -d "$PROFILE" \
    "$BASE/Items/$ITEM/PlaybackInfo?UserId=$USER_ID&AutoOpenLiveStream=$1&IsPlayback=true"; }
show() { python3 -c "import json,sys
d=json.load(open(sys.argv[1]))
for s in d.get('MediaSources',[]): print('  ',sys.argv[2],'Id',s['Id'],'LiveStreamId',s.get('LiveStreamId'),'RequiresOpening',s.get('RequiresOpening'),'Path',(s.get('Path') or '')[-60:])" "$1" "$2" 2>/dev/null || { echo "   $2: not JSON:"; head -c 300 "$1"; echo; }; }

echo "1. PlaybackInfo (auto-open)"; pi true > "$TMP/pi1.json"; show "$TMP/pi1.json" opened
SID=$(python3 -c "import json;print(json.load(open('$TMP/pi1.json'))['MediaSources'][0]['Id'])" 2>/dev/null)
LID=$(python3 -c "import json;print(json.load(open('$TMP/pi1.json'))['MediaSources'][0].get('LiveStreamId') or '')" 2>/dev/null)
[ -n "$SID" ] || { echo "no media source returned (materialise failed? check the server log)"; exit 1; }
A=$(curl -s -m 90 -o /dev/null -w '%{http_code}' -r 0-1023 -H "$H" "$BASE/Videos/$ITEM/stream?static=true&MediaSourceId=$SID")
B=$(curl -s -m 90 -o /dev/null -w '%{http_code}' -r 0-1023 -H "$H" "$BASE/Videos/$ITEM/stream?static=true&MediaSourceId=$SID&LiveStreamId=$LID")
echo "2. stream, MediaSourceId only (Android):  $A"
echo "3. stream, with LiveStreamId (web):        $B"
echo "4. PlaybackInfo afterwards"; pi false > "$TMP/pi2.json"; show "$TMP/pi2.json" after
case "$A$B" in 20[06]20[06]) echo PASS; exit 0;; *) echo FAIL; exit 1;; esac
