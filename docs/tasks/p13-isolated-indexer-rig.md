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
5. Override ONLY the inactive pod's `ProwlarrBaseUrl`/`ProwlarrApiKey` (via a
   port-forward to that exact pod), verify all other settings unchanged. A new
   URL+key is a new `ProwlarrIndexerDirectory` cache key → the first search does
   fresh discovery; the TTL and shared health are untouched. The launcher issues
   no search, so the callback must register its fault before its first refresh.
6. Callback with `P13_CONFIG` (0600 temp file). Watchdog every 5s: routing
   fingerprint, active snapshot, inactive pod UID/Ready, owned override still
   effective. Drift → SIGTERM/SIGKILL the callback group, run fails.
7. Cleanup (always; SIGINT/SIGTERM trapped): guarded restore — only if BOTH owned
   values are still effective, writes originals into the CURRENT config
   (concurrent unrelated edits preserved); foreign values are never overwritten
   (fail, journal retained). Deletes only `indexer_health` rows keyed by the
   owned URL (`IndexerHealthGate.Key` prefix), deletes owned resources and
   verifies absence, removes the journal, re-checks invariants. Any failure →
   exit 3 `cleanup-failed`.

Exit: 0 pass, 1 fail (cleanup clean), 3 cleanup failed. Receipt (0600, no
secrets): roles, binding, isolation facts, upstreams, invariants before/after,
cleanup steps.

## Known limits

- Jellyfin plugin config POST has no compare-and-swap: a concurrent edit landing
  in the single GET→POST round trip of override/restore cannot be excluded; the
  post-write read detects owned-field and unrelated-field divergence and fails.
- Prowlarr runs its live connection test even with `forceSave`; definitions whose test fails from the owned instance (e.g. Cloudflare-solver timeouts) are reported in `failed_connection_test`, never faked present. At least one real upstream must be accepted.
- The live smoke issues one real `refresh=true` source search on the inactive
  colour (as any dev-host user would), which writes candidate rows through the
  normal plugin path.
- A pod restart during the run is drift (fail) even if the PVC keeps the override;
  restore reconnects to the current pod of the journaled colour.
- After SIGKILL, the Job deadline deletes the Prowlarr; the plugin override stays
  until `--recover` or journal expiry (next run auto-recovers).
