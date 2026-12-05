# P13 isolated indexer rig (`p13-isolated-indexer-rig`)

**Scope: safe rig LIFECYCLE only.** This is not P13 latency/playback acceptance
and asserts no p95/no_candidate improvement; `p13-source-search-acceptance` owns
that measurement and runs inside this rig.

## Why

Both Jellyfin colours consume the shared production Prowlarr (alias URL spellings,
identical key) and can return the same persisted `ServerId`. Registering a hung
indexer there changes production search. Colour, hostname or ServerId alone is
not isolation; role + pod UID + CD delivery attestation + a distinct Prowlarr
endpoint/key is.

## Entrypoints

| Path | Role |
|---|---|
| `tools/ci/p13-isolated-indexer-rig [--site-config F] [--receipt F] -- CMD...` | launcher; runs `CMD` with `P13_CONFIG` |
| `tools/ci/p13-isolated-indexer-rig --recover` | restore an orphaned journal + delete leftovers (after SIGKILL/host loss) |
| `tools/ci/p13_isolated_indexer_rig.py` | implementation |
| `tools/ci/p13-isolated-indexer-rig-smoke [--fail]` | independent lifecycle callback (real search, fault reach, fresh discovery) |
| `scripts/tests/p13-isolated-indexer-rig.test.sh` | DoD: offline suite + live leg |

Pending P13 harness usage (no branch dependency here):
`tools/ci/p13-isolated-indexer-rig -- ./scripts/tests/p13-source-search-live.test.sh`.

## Runtime site config (no site facts in source)

`--site-config`/`P13_RIG_SITE_CONFIG`, else **exactly one** Secret labelled
`acceptance.phantom-library/config=p13-isolated-indexer-rig`, key `site.json`.
It holds names/references, never credential values:

```json
{"namespace": "...", "release": "phantom-library", "prod_host": "...", "dev_host": "...",
 "image_repository": "registry.example.com/images/jellyfin-phantom",
 "admin_token_secret": {"name": "...", "key": "..."},
 "shared_prowlarr": {"service": "...", "port": 9696, "api_key_secret": "...",
                     "api_key_key": "...", "deployment": "..."},
 "fault_host": "<optional; default = rig pod node InternalIP if launcher-local>",
 "acceptance": {"movie_external_id": "...", "episode_external_id": "...",
                "mimir_url": "...", "metric_job": "...", "loaded_at": 0}}
```

`acceptance` is passed through to `P13_CONFIG`; it may NOT set launcher-owned keys
(`jellyfin_*`, `production_*`, `rig_server_id`, `plugin_version`, `prowlarr_*`,
`fault_*`, `rig`).

## Lifecycle

1. Roles from live Ingress→Service→Endpoints→Pod→controller; the routing
   fingerprint is byte-identical to actions `phantom-cd-routing.sh resolve`
   (fixture regression). Inactive pod must be the single Ready pod on the
   HelmRelease's attested `repo@digest`, installed DLL sha256 must equal the
   provenance attestation, and the recomputed CD delivery key (pod UID, image,
   DLL, revision, hosts, routing) must equal `phantom-library.cd/verified-delivery`;
   loaded `/Plugins` version must equal the attested revision. Waits up to
   `P13_RIG_DELIVERY_WAIT` (default 900s) for an in-flight CD delivery, then fails.
2. Snapshot invariants: active snapshot (routing, active endpoints, active
   HelmRelease generation+spec, active pods/images — the CD snapshot shape),
   production plugin `Prowlarr*`/`Indexer*` settings (key hashed), shared Prowlarr
   indexers/proxies/apps/tags/profiles/download clients/host config.
3. Journal Secret `p13-isolated-indexer-rig-journal` (create = mutex; records
   original/owned values; expiry). A live journal refuses a concurrent run; an
   expired one is recovered first.
4. Owned Job (`activeDeadlineSeconds`, TTL) + Service + key Secret (owner-ref'd to
   the Job), same digest as shared Prowlarr, own config/key. Copies enabled
   upstreams whose private fields are EMPTY (credentialed ones are skipped and
   listed; credentials are never read into the rig or logged) and credential-free
   proxies, remapping tags. Proves: owned Service ClusterIP ≠ shared, owned key
   rejected by shared Prowlarr, shared key rejected by owned, fault host reachable
   from the owned Prowlarr pod (nonce over curl).
5. **Synchronous gate** (`verify_bound("before override")`): re-resolve roles
   (active/inactive colours + fingerprint), active snapshot, inactive pod UID,
   full CD binding (DLL exec + recomputed delivery key), loaded plugin version,
   and that the inactive owned fields still equal the journaled originals. A
   blue↔green swap, rollout, re-delivery or owned-field edit during the slow
   provisioning is refused here, BEFORE any plugin write or callback.
6. Override ONLY the inactive pod's owned fields `ProwlarrBaseUrl`,
   `ProwlarrApiKey`, `ProwlarrIndexerDiscoveryTtlMinutes=1` (port-forward to that
   exact pod). The config is **re-read immediately before the POST** and only the
   owned fields are replaced, so unrelated edits made during preparation are
   preserved. `override_attempted` is set BEFORE the POST: a write committed
   server-side whose response is lost is reconciled by cleanup, never treated as
   unapplied. Post-write read verifies owned values and unrelated fields.
   **Why the TTL is owned:** the plugin's `ProwlarrIndexerDirectory` is keyed by
   URL+key, which is fixed for the run (the P13 harness requires the plugin URL to
   equal `prowlarr_internal_url`). Any background search on the inactive pod can
   populate it before the callback registers its fault, hiding the fault for the
   production TTL (15 min) — the observed live miss. The plugin clamps the TTL to
   ≥1 min, so 1 bounds callback-time discovery to ~60 s plus a refresh; the
   harness's 90 s bounded warmup and the smoke's 2-min warmup cover it. Shared
   health is never cleared.
7. `verify_bound("before callback")` (owned values effective), then the callback
   with `P13_CONFIG` (0600 temp file). Watchdog every 5s (cheap form: roles,
   active snapshot, inactive pod UID, delivery annotation, owned values). Drift →
   SIGTERM/SIGKILL the callback group, run fails. After the callback exits, a
   **synchronous full `verify_bound("after callback")`** runs before success is
   accepted, so drift caused just before a fast exit cannot pass.
8. Cleanup (always; SIGINT/SIGTERM trapped): if the override was ATTEMPTED,
   guarded restore against the CURRENT config — each owned field must equal our
   owned value (restored) or the original (left); anything else is foreign and is
   never overwritten. Reconnects to the current pod of the journaled colour for
   up to 180 s. **If restore is not proven, the owned Prowlarr, its health rows
   and the journal are RETAINED** (the inactive consumer may still point at it)
   and the run exits 3; `--recover` finishes it. Otherwise deletes only
   `indexer_health` rows keyed by the owned URL (`IndexerHealthGate.Key` prefix),
   deletes owned resources and verifies absence, removes the journal, re-checks
   invariants. Any failure → exit 3 `cleanup-failed`.

Exit: 0 pass, 1 fail (cleanup clean), 3 cleanup failed. Receipt (0600, no
secrets): roles, binding, isolation facts, upstreams, invariants before/after,
cleanup steps.

## Known limits

- Jellyfin plugin config POST has no compare-and-swap: a concurrent edit landing
  in the single GET→POST round trip of override/restore (milliseconds; the GET is
  immediately before the POST) cannot be excluded; the post-write read detects
  owned-field and unrelated-field divergence and fails. Likewise a role swap in
  the window between `verify_bound("before override")` and the POST is detected
  by `verify_bound("before callback")` and the final invariant check, not
  prevented.
- Production may run an older plugin without `ProwlarrIndexerDiscoveryTtlMinutes`;
  only the INACTIVE consumer must have it (refused before mutation otherwise).
- Prowlarr runs its live connection test even with `forceSave`; definitions whose test fails from the owned instance (e.g. Cloudflare-solver timeouts) are reported in `failed_connection_test`, never faked present. At least one real upstream must be accepted.
- The live smoke issues real `refresh=true` source searches on the inactive
  colour (as any dev-host user would): one BEFORE registering its probe (so the
  directory is deliberately pre-populated), then a bounded warmup loop until the
  probe receives a plugin search (requests carrying `q`/`imdbid`; Prowlarr's own
  caps/test/RSS requests do not count). Candidate rows are written through the
  normal plugin path.
- A pod restart during the run is drift (fail) even if the PVC keeps the override;
  restore reconnects to the current pod of the journaled colour.
- After SIGKILL, the Job deadline deletes the Prowlarr; the plugin override stays
  until `--recover` or journal expiry (next run auto-recovers).
