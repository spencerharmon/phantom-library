# P12b — mid-file read resilience (materialised items)

## Root cause (live, scenario 52, 2026-12-05)

Movie + episode heads (1 MiB, cached by gostream DiskWarmup) answered 206; the
middle range answered **HTTP 500 "Error processing request." after ~42 s**.
Path: Jellyfin `VideosController` static branch → `PhysicalFileResult`
(SendFileAsync) → gostream FUSE read of an uncached middle range → engine budget
expires (no / slow demanded-piece progress) → `IOException` → Jellyfin
`ExceptionMiddleware` → untyped 500 (log: `Content-Length mismatch: too few
bytes written (25 of 1048576)`). Engine-side fixes (seek priority at the
file-relative offset, one bounded 45 s / 12 s-idle budget, cancellation, typed
errno, `last_read_outcome`) are gostream:phantom-midfile-seek-read-contract
(DONE). The plugin had no hook: a plugin middleware sits OUTSIDE
ExceptionMiddleware and only sees the finished 500.

## Mechanism

`Playback/MidfileReadRecovery.Filter.cs` — global MVC **result filter**
(`IConfigureOptions<MvcOptions>`, registered by `PluginServiceRegistrator`),
active only for a `PhysicalFileResult` with route `itemId` that resolves to a
materialised Phantom movie/episode with a known playing hash, non-HEAD. It sees
the exception before ExceptionMiddleware. `Playback/MidfileReadRecovery.cs`
decides:

| gostream `last_read_outcome` (fresh, ±8 MiB of range start) | Action |
|---|---|
| `no_progress` | `PhantomSourceManager.FailoverPlayingSourceAsync` (expected-hash guarded; cached P13 ranking, P13 search if none; failure reason `midfile_no_progress`, `MidfileDeadSourceRetryHours`). Byte-identical replacement (same length + first 64 KiB) → 206 same range from new file; else **409 `midfile_source_switched`**, `reopen=true`. No alternate → **503 `midfile_no_alternate`**, current kept. Switch failed → 503 `midfile_switch_failed`. |
| `progressing_slow`/`busy`/`metadata_pending`/`deadline`/`cancelled` | retry once on same source if elapsed < `MidfileReadRetryBudgetSeconds` (20) → `recovered`; else **503 `midfile_slow`** + Retry-After. Never a switch. |
| `not_loaded`/`file_missing` (or FileNotFound) | retry once, else 503 `midfile_unloaded`. |
| `io_error` | retry once, else 503 `midfile_io_error`. |
| `invalid_range` | 416 `midfile_invalid_range`. |
| none / stale / other range / old image (plain 404) / unreachable | retry once, else **503 `midfile_unknown`**. Unknown is never "dead". |

Response already started (bytes sent): status is fixed; decision still runs
(switch happens for the player's next range), cause `midfile_truncated`, the
connection resets. After a switch, a later request on the OLD path (stale
player URL) is served from the byte-identical replacement, or answered 409
until the player reopens (PlaybackInfo → new path). Switch records expire 15 min.

Typed body: `{"cause","engineCause","retryable","reopen","rangeStart","itemId"}`
plus header `X-Phantom-Playback-Outcome`. No hashes, paths or upstream text.

Metric: `phantom_midfile_read_outcome_total{item_type,cause}` (OTLP + Prometheus,
seeded at zero, 2 × 11 series). Deliberately NOT new causes on P12
`phantom_playback_outcome_total`: that counter is one-per-attempt with a pinned
seeded vocabulary checked by coverage tooling, and a range-level read event is
not an attempt.

Config: `MidfileReadRecoveryEnabled` (true), `MidfileReadRetryBudgetSeconds`
(20, 0–120), `MidfileDeadSourceRetryHours` (6, 1–168). No schema change.

## Limits

- Typed causes need the gostream image with `/api/library/stats`
  `last_read_outcome`; older images → `midfile_unknown` (retry, no switch).
- A non-identical switch cannot be resumed transparently at a byte offset; the
  client must reopen at the same playback POSITION (409 `reopen`). Web resume on
  that signal belongs with P14 stall-switch (`PlayNow` + `StartPositionTicks`).
- Transcoding / HLS reads (ffmpeg) are out of scope; this covers static direct
  play/stream and Download.

## Proof

`./scripts/tests/p12b-midfile-read-resilience.test.sh` — `MidfileReadResilienceTests`
(28 cases, movie AND episode) on a real Kestrel host with Jellyfin's real
ExceptionMiddleware + FileStreamResponseHelpers, a FUSE-ETIMEDOUT fault injector,
scripted `last_read_outcome`, and the real PhantomDb/SourceManager/Materialiser.
