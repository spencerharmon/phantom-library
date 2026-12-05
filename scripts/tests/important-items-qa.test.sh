#!/usr/bin/env bash
# Offline regression test for the important-items QA job
# (tools/rig-scenarios/52-important-items-qa.py): Jellyfin channel item-id derivation (checked
# against live ids), user-data key resolution (incl. composite series+season+episode keys) and
# the Pushgateway exposition. The live job runs hourly in-cluster (flux phantom-important-qa).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
script="$here/../../tools/rig-scenarios/52-important-items-qa.py"
python3 -m py_compile "$script"
python3 "$script" --selftest
echo "PASS important-items-qa"
