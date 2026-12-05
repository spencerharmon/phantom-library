# P12b: materialised file recovery

Plugin 0.5.7.64; no schema change. Chosen policy: detect/correct and recover on
access, rather than pin every registration indefinitely or eagerly download the
whole missing set. Existing favourite/recent idle-eviction protection is unchanged.

## Contract

- A persisted `materialised_state` row is a registration, not a guarantee that a
  FUSE path still exists. `MaterialisedFileState` validates the resolved path at
  PlaybackInfo (including before static-source short circuits), native-open and
  materialise lookups. Both channel media-info callbacks use the same check.
- ENOENT clears only the observed tuple/path/timestamp binding via a conditional
  DELETE. A raced replacement with different binding is retained. The helper
  emits `phantom_materialised_file_corrections_total{type,origin}` on the winning
  correction only; origins are `access`, `open`, `materialise`, `reconcile`.
  A warning includes the original file, tuple and materialised timestamp.
- No gostream remove, catalogue deletion, user-data deletion, unavailable marker,
  or failed-source penalty is caused by a missing file. A loss is not evidence
  of a bad magnet. The normal native `RequiresOpening` protocol transparently
  re-materialises on play; the opener is no longer accompanied by a stale DB row.
- `PhantomLibrary.MaterialisedFiles` is a registered Jellyfin scheduled task,
  triggered at startup and every five minutes by default (dashboard-editable).
  It works with idle eviction disabled. It validates only materialised rows,
  corrects missing bindings, bumps channel data versions and refreshes affected
  items with media-info-cache invalidation. Recovery downloads wait for access.
- Permission/other IO errors are not converted into ENOENT: fail the request/task
  without mass deletion during an unhealthy FUSE mount. Normal retry/next scheduled
  run can observe recovery. A permanently unreachable gostream/indexer cannot be
  made playable by changing DB state; errors remain errors, not fake success.
- A source can disappear again after any successful stat/open. Checks are on
  access plus a five-minute sweep, not an atomic lease over the remote filesystem.
  The CAS compares existing schema's second-resolution timestamp and paths; it
  does not introduce a distributed FUSE transaction or generation column.

## Reproduction and evidence

`./scripts/tests/p12b-materialised-file-retention.test.sh` runs 18 xUnit cases
(including both media kinds, one correction/metric, no-op live rows, a sibling
replacement and periodic cache refresh), then real patched Jellyfin 10.11.9 with
this checkout's plugin and disposable PostgreSQL. Scenarios 35 and 36 perform
normal browse/native-open/play/stream/resume first, then remove the actual local
media fixture without changing the plugin DB. PlaybackInfo must correct the row,
native-open must restore a probed real source, streams must return HTTP206/4096
bytes, and favourites/resume positions/stable IDs must survive. A second loss is
corrected via the real scheduled-task REST API, then played again. The fixture
sets the user's supported `AllowEager=false` preference before favouriting so the
independent favourite worker cannot repair the file before the access assertion.
The gostream HTTP fake creates real MKV media; it does not fake Jellyfin or DB
results. Each run owns/cleans its server, DB, mocks and ports.

Both pre-change movie and episode runs failed with
`AssertionError: PlaybackInfo left a lying materialised_state row`. Candidate
0.5.7.64 passes both with `RETENTION_ACCESS_OK`, `RETENTION_PERIODIC_OK` and
`PLAYBACK_PARITY_OK backend=postgres movie=passed episode=passed`.

## Incident interpretation

Scenario 52 labels a RequiresOpening source `file_missing`; that is not direct
proof of permanent file deletion. The available incident sample recovered its
file visibility and real PlaybackInfo without new materialised timestamps after
an overlapping gostream restart. Retained mounts/state and a stale playback view
must therefore be checked before blaming warmup or deleting registrations en
masse. Deployment-specific commands, exact sample and timestamps are in the hive
change doc, not this public source repository. No gostream code change or new
service is required for this plugin correction.

## Delivery

Install the new plugin through the existing image/CD path and restart Jellyfin
so it loads 0.5.7.64. No migration, wipe, new secret or gostream image change.
The startup task then reconciles registrations; native clients recover on play.
This source/isolated-rig change is not evidence of a production deployment.
