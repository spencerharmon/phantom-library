# P14 — stall recovery and Switch source (0.5.7.60)

## Contract

The existing `PlayerStats/Current` overlay gains `stalled`,
`mediaBitrateBitsPerSec` and up to five `suggestions` (title, seeders, sizeBytes).
Detection uses fresh gostream samples while the caller is playing and not paused:

- Buffer at/below `PlaybackStallBufferSeconds` (default 1; clamped 0–30), or
  gostream stream state `stalled`.
- Download bytes/sec × 8 below the probed BaseItem `TotalBitrate`, unless the
  torrent is complete. Unknown bitrate disables this branch; torrent size/runtime
  is NOT a media bitrate (especially for episode/season packs).
- Either unhealthy condition must persist for `PlaybackStallWindowSeconds`
  (default 12; clamped 2–120). Both settings are editable in the plugin dashboard.
- Unknown/paused/healthy observations re-arm the detector. Samples/poll gaps older
  than 15 seconds cannot accumulate a window. One event per sustained interval,
  keyed by session/item/hash/materialisation witness; bounded to 1024 active keys.

This uses the existing visible, expanded, foreground overlay polling lifecycle;
there is no background monitor when polling stops. Detection state is process-local
and expires; persisted scoring feedback survives restart and is shared by DB users.

Suggestions reuse the item's ranked cached candidates (P13 order plus playback
penalty), excluding the current hash and rejected candidates. No indexer search on
stats polling. The list is advisory: **Switch source means next best**, not forced
selection of an arbitrary row. Validation may skip an unusable suggestion.

`POST /Plugins/PhantomLibrary/PlayerStats/{itemId}/SwitchSource` takes
`{"expectedHash":"<playing v1 hash>","positionTicks":123000000}`. It requires the
caller's current user AND device playing that item, validates the hash/position,
and calls the same `PhantomSourceManager.RejectCurrentAsync` used by the existing
source actions. It does not introduce a parallel remove/materialise path.

- Existing durable materialisation-in-flight yields 409; bounded in-process
  striped guards also reject simultaneous reject/switch calls before that claim.
- A stale expected hash yields 409 `source_changed`, without rejecting the winner
  of an earlier click. Playback switches require an immutable witnessed source;
  a mutable recommendation or unbound legacy state cannot authorize a switch.
- Rejection writes `magnet_failure_cache`, preserves shared hashes, deletes only
  this item's state, then materialises the next allowed candidate.
- Shared-reference safety checks both legacy cached hashes/stub paths and the
  actual successful-source snapshots (including references at different paths
  whose recommendation caches changed). Snapshot fallback is only on destructive
  operations, not normal polling.
- 200 returns `itemId`, `sessionId`, `positionTicks`; no alternate/materialisation
  failure returns 422. The client freezes at the click's exact position, then
  sends Jellyfin's own `Sessions/{id}/Playing` PlayNow with `StartPositionTicks`.
  This reopens PlaybackInfo/new media instead of seeking the old URL. A closed
  player or changed item discards the response; duplicate clicks are coalesced.

The switch's operation identity is independent of the polling generation. Panel
collapse/expand and tab hide/show (including responses arriving while hidden or
collapsed) do not discard a successful switch or its captured position. `playing`
(buffer recovery/unpause) is not a new playback. Close/reopen, a replaced video,
`loadstart` even while hidden, or an observed item/play-session change retires the
operation; stale success, error and finally callbacks cannot affect new playback.

Failures, including a synchronous ApiClient error or rejected PlayNow command,
restore the old video only if it was playing and still belongs to that operation.
They leave an error visible on expansion/foreground even after a healthy stats
poll; blocked autoplay adds an explicit Play instruction instead of swallowing
the error. A deliberately paused player stays paused. Recovery cannot guarantee
the rejected old source is still usable; the error offers retry, not fake success.

## Persistence, scoring, metrics

No schema change: schema remains **25**, no wipe/expand/migration. Atomic SQL
UPSERT counters in existing `plugin_meta` use
`candidate-outcome/v1/<normalized-40hex>/<stall|user_switch>`. Two bounded keys
per observed candidate hash; no per-poll event rows or read-modify-write race.
Old binaries ignore these keys. Each sustained interval and accepted user switch
is counted against the witnessed playing candidate, not the availability cache.

`QualityScorer.ApplyPlaybackPenalties` uses ascending cumulative failure count as
a penalty tier, preserving quality/P13 rank within equal tiers. Fresh probes,
cached suggestions, and materialiser validation windows/winners all consume it.
Cached/fresh validation-set selection also compares penalties before original
rank. File/episode validation groups still enforce correctness before quality.
Feedback is intentionally conservative (no automatic decay/reset in this change).

Both outcomes also emit on P12 `phantom_playback_outcome_total` via the existing
OTel + Prometheus dual emitter. Only bounded flow/item_type/cause labels; no hash,
item, user, release or session labels. `stall` and `user_switch` extend the seeded
vocabulary to 40 tuples (2 flows × 2 item types × 10 causes). The existing offline
coverage/capture tools now accept/count/rank these causes. Their historical
`attempts` denominator includes these recovery events as well as attempt
completions; this is not a unique playback-session failure rate. Old 32-tuple
instances fail the new coverage check until upgraded, rather than appearing green.

## Executable proof

```sh
beehive submodule worktree exec phantom-library bee-p14-stall-switch-source -- ./scripts/tests/p14-stall-switch-source.test.sh
```

Runs .NET threshold/controller/source-manager/SQLite/scorer/materialiser regressions,
the actual injected JS in the DOM harness (107 cases: movie/episode success and
failure across toggle/hide/show, collapsed/hidden completion, close/reopen,
replaced-video/loadstart/item/session safety, old-finally/new-switch races,
409/double-click, position, sync failures, autoplay rejection and XSS), P12
coverage/capture tests, then mandatory scenario 52 with
`PHANTOM_P14_SWITCH=1`. No live-skip path. The existing isolated rig builds the
candidate plugin and patched Jellyfin; real Chromium plays both item types,
receives a mock-engine-induced sustained stall, clicks Switch, holds the real
backend's HTTP200 while collapsing/expanding the panel, then releases it and
reopens/decodes media at the returned position, verifies the new hash and stored
outcomes, and proves zero stats requests after Back. This is synthetic live
integration, not a production deployment or torrent-swarm performance claim.

The rig owns fresh databases/processes in a private network namespace. Dependencies
and receipts follow `p14-player-stats-overlay.md`. No new gostream/Jellyfin pin or
patch is needed. Delivery: install plugin 0.5.7.60 through the existing inactive
image pipeline and restart the consumer so the DLL loads; no extra operator data
repair, configuration change or wipe is required. No production flip in this task.
