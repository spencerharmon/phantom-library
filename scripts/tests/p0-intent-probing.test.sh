#!/usr/bin/env bash
# p0-intent-bounded-probing: real PostgreSQL DB/worker (>4M-row catalogue growth,
# eviction, admission ordering, policy change, aging), live REST browse/search/
# series-open/movie-open intent rig, then movie/episode 35/36 parity. No skips.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
exec python3 "$ROOT/tools/rig-scenarios/p0-intent-probing-rig.py"
