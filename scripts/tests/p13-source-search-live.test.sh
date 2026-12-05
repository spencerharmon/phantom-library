#!/usr/bin/env bash
# DoD for p13-source-search-acceptance. Always LIVE; the offline harness tests have a
# separate entrypoint (test_p13_source_search_live.py).
#
# With P13_CONFIG/--config: run the harness against that runtime config (this is how
# the isolated rig launcher calls back into us).
# With neither (the no-argument Check): acquire the isolated indexer rig
# (tools/ci/p13-isolated-indexer-rig: owned disposable Prowlarr bound only to the
# CD-verified INACTIVE colour, from the labelled runtime site Secret) and run the
# harness inside it. Any rig/harness/cleanup failure is non-zero.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HARNESS="$ROOT/tools/rig-scenarios/p13-source-search-live.py"
if [[ -n "${P13_CONFIG:-}" ]]; then
  exec python3 -B "$HARNESS" "$@"
fi
for arg in "$@"; do
  if [[ "$arg" == --config || "$arg" == --config=* ]]; then
    exec python3 -B "$HARNESS" "$@"
  fi
done
exec "$ROOT/tools/ci/p13-isolated-indexer-rig" -- python3 -B "$HARNESS" "$@"
