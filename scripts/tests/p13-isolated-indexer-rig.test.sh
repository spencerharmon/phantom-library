#!/usr/bin/env bash
# scripts/tests/p13-isolated-indexer-rig.test.sh — DoD for p13-isolated-indexer-rig.
#
# 1. Offline regression suite: the REAL launcher against a cluster double and real
#    local HTTP Jellyfin/Prowlarr servers (success, injected callback failure,
#    SIGTERM, timeout, role flip, inactive rollout, foreign/unrelated concurrent
#    config edits, cleanup failure fail-closed, journal mutex/recovery, shared
#    ServerId, DNS-alias URL, CD fingerprint/delivery-key byte compatibility,
#    lost-response/unapplied override POSTs, preparation-time edits and host
#    swaps refused before any write, fast-exit drift, and callback-time
#    discovery with a directory populated BEFORE the probe is registered).
# 2. Live leg: acquires the rig with NO arguments from the labelled runtime site
#    Secret, provisions a real disposable Prowlarr twice (pass + injected
#    failure) and verifies cleanup + unchanged production invariants.
# Proves rig lifecycle only — never P13 latency/playback acceptance.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
python3 -B -m unittest discover -s "$HERE" -p test_p13_isolated_indexer_rig.py -v
python3 -B "$HERE/p13_isolated_indexer_rig_live.py"
