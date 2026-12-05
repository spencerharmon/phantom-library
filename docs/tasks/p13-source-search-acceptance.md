# P13 source-search live acceptance

**Status: harness implemented and the live fault-search leg passes on the isolated rig; the post-delivery 24h Mimir window gates acceptance.** This is not a
plugin change, image build, production flip, or a claim that the HTTP fixtures
measure a deployed Jellyfin. The owning task must remain open until the real
fault run AND post-delivery telemetry pass.

## Entrypoints

- `scripts/tests/p13-source-search-live.test.sh` is the **live** DoD. With no
  `P13_CONFIG`/`--config` it acquires the isolated rig
  (`tools/ci/p13-isolated-indexer-rig -- python3 -B tools/rig-scenarios/p13-source-search-live.py`,
  see [p13-isolated-indexer-rig.md](p13-isolated-indexer-rig.md)): owned disposable
  Prowlarr bound only to the CD-verified INACTIVE colour, restored/deleted after.
  With `P13_CONFIG`/`--config` it runs the harness directly (the launcher's callback).
  There is no offline/pass switch.
- `python3 -B -m unittest discover -s scripts/tests -p test_p13_source_search_live.py -v`
  tests the harness with real local HTTP servers/sockets, not a Jellyfin instance.
- `--history-only` queries real Mimir without mutating a rig, but **always exits
  nonzero**, even if history passes. Never use it as the DoD.

## Runtime input / safety

The harness itself requires `--config`/`P13_CONFIG` (no shared/production
fallback). For the no-argument Check the rig launcher writes it: launcher-owned
keys (Jellyfin/Prowlarr/fault/identity) come from the rig, the rest from the
`acceptance` block of the labelled rig site Secret
(`acceptance.phantom-library/config=p13-isolated-indexer-rig`, key `site.json`).
No deployment addresses or credentials are baked into source.

Required fields:

| Field | Meaning |
|---|---|
| `jellyfin_url`, `jellyfin_token` | Inactive/isolated rig API and admin API credential |
| `production_jellyfin_url`, `production_jellyfin_token` | Read-only production identity/config API for safety checks |
| `rig_server_id`, `plugin_version` | Actual expected loaded rig identity/version from API/CD receipt |
| `prowlarr_url`, `prowlarr_internal_url`, `prowlarr_token` | Dedicated rig Prowlarr API (runner reach), URL effective in plugin, and key |
| `fault_bind_host`, `fault_advertise_host` | Local listener interface and IPv4/DNS name reachable from the rig's Prowlarr |
| `movie_external_id`, `episode_external_id` | Real metadata-backed `movie_<tmdb>` / `episode_<tmdb>_s<NN>e<NN>` items |
| `mimir_url` XOR `mimir_service` | Prometheus API base (incl. path prefix), or `{namespace, service, port, path}` reached via an owned `kubectl port-forward` (in-cluster DNS is not routable from the runner) |
| `metric_job` | Dashboard job label |
| `loaded_at` | Unix second of a verified CD load containing **all reviewed P13 leaves**; not merely image publication time |

Optional: `mimir_headers` (auth/tenant headers), `kube_context`,
`discovery_warmup_seconds` (30–600, default 150: one rig 1-min discovery TTL plus
a budget-bounded refresh), `fault_port` (default ephemeral),
`samples_per_type` (20–100, default 20), `post_end` (explicit evaluation second;
must be <=now and no more than 120 seconds old). Normally omit `post_end` so
unattended runs cannot replay a formerly passing window. `loaded_at` is the first
verified delivery of the required P13 code, not an uptime gate reset by every
subsequent identical-code rollout.

The rig and production endpoints must differ. Both configs are fetched, and the
rig must actually use the supplied dedicated Prowlarr URL/key. **Different
Jellyfin colors are not sufficient isolation.** Shared Prowlarr URL OR key is
refused before any indexer mutation, including DNS-alias URLs with the same key.
Jellyfin's persisted ServerId can be shared by both colors; it is NOT proof of
runtime pod/color identity. The launcher must resolve active/inactive roles from
live ingress, bind pod UID/image/CD provenance, and guard against role/rollout
changes while running. The harness additionally rechecks effective settings,
version and server identity after searches. It never changes Jellyfin settings
or restarts/repins either color itself.

The previously missing isolated rig is now `tools/ci/p13-isolated-indexer-rig`;
never bypass it, register a fault on the shared Prowlarr, or replace real
upstreams with fake candidates. Delivery stays on the existing CI/deploy-inactive
path; production cutover remains separately authorized.

## Measurement

1. Verify loaded plugin, expected identity and dedicated indexer boundary.
2. Start an owned HTTP Torznab listener. Capabilities respond; before arming,
   searches return one well-formed release (Prowlarr's save-time connection test
   runs even with `forceSave` and rejects an empty feed; the rig's single app
   profile is required, else HTTP 400). Never served once armed. Select Prowlarr's real **Generic
   Torznab** schema (other Torznab providers also appear in `/indexer/schema`),
   register a uniquely named enabled torrent indexer and verify it was saved.
3. Arm the listener: search connections receive **no HTTP response at all**.
   Track requests and open sockets; detect disconnects so a closed/timed-out
   connection is not falsely recorded as still hung.
4. Warm directory discovery for at most `discovery_warmup_seconds` (150). A refresh request must
   actually reach the fault listener, not merely discover an enabled row.
   The rig owns the inactive discovery TTL (1 min), so a directory populated by
   background searches before registration expires within the warmup; this
   harness never erases shared health state or changes the latency budget.
5. Interleave 20 movie and 20 episode **user API** requests to
   `GET /Plugins/PhantomLibrary/Items/{externalId}/Sources?refresh=true`.
   Time the full HTTP/JSON response with a monotonic clock. Every response must
   identify the requested item/type, contain well-formed, strictly ranked
   candidates, have at least one non-rejected candidate, and report no probe
   error. Cached-only `refresh=false` is never measured.
6. Require observed active hung-request overlap for **both** item types. The
   indexer stays enabled/hung throughout; later shared-health backoff skips are
   legitimate behavior and are not reset between samples. Record per-sample
   overlap, so this is not a claim that every sample issues a new upstream call.
7. Independently calculate movie/episode nearest-rank p95:
   `sorted(samples)[ceil(0.95*N)-1]`; both must be <=10 seconds. No averaging the
   item types, interpolation, discarded HTTP failures, or fabricated timing.
8. Remove the uniquely owned indexer in `finally`, even after HTTP/candidate/
   latency failure, SIGINT/SIGTERM, or a lost registration response. Verify it is
   absent; cleanup errors fail the run. Close the owned listener. An external
   launcher must destroy its disposable Prowlarr after SIGKILL/host loss, which
   Python cannot trap.
9. Query Mimir at one pinned evaluation second. Save exact expressions and raw
   vectors for requests/status, candidates, admitted-request latency p95,
   budget-expired buckets and indexer health. Missing/non-finite/partial data,
   wrong timestamps, HTTP errors and redirects fail closed.
10. Compare `sum(increase(phantom_playback_outcome_total{job=...,cause="no_candidate"}[1d]))`
    / all outcomes against `[1d] @ 1795651200`: **2026-11-25 00:00 to
    2026-11-26 00:00 UTC**. This matches the existing `phantom-library-live`
    dashboard's all-item/job scope. Require a full 24h after verified P13
    delivery, a nonzero baseline denominator, at least baseline post exposure,
    and a strictly lower share. Zero from an existing series is valid; absent
    series are never replaced by zero. A decrease in this job-wide ratio is
    descriptive evidence, **not causal attribution or statistical significance**;
    it can include both colors and the denominator includes recovery events.

## Receipts and honest failure

`--output` / `P13_OUTPUT` names a new receipt file. Default is a private temporary
directory under `TMPDIR`; the code checkout is not dirtied. Files are 0600 and
exclusive-create, never overwrite. Reports contain raw Prometheus data, windows,
timings, candidate counts, fault requests, cleanup and failure reason, not runtime
credentials. A failed history check still retains completed search measurements.

Insufficient history is a bounded task defer **only after active prerequisites
are ready**. A missing safe rig is buildable work, not passive convergence and
not an operator escalation. Do not mark this task reviewed/done using the offline
HTTP suite or a promising pre-delivery ratio. The hive change doc records the
observed windows, CD provenance and outstanding prerequisites.
