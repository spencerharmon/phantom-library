#!/usr/bin/env bash
# The DoD is always live; offline harness tests deliberately have a separate entrypoint.
set -euo pipefail
exec python3 -B "$(dirname "${BASH_SOURCE[0]}")/../../tools/rig-scenarios/p13-source-search-live.py" "$@"
