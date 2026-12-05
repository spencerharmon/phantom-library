#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
export MSBUILDDISABLENODEREUSE=1
RESULTS="$(mktemp -d)"
trap 'dotnet build-server shutdown >/dev/null 2>&1; rm -rf "$RESULTS"' EXIT
if [[ ! -f "$ROOT/jellyfin/Jellyfin.Data/Jellyfin.Data.csproj" ]]; then
    git -C "$ROOT" submodule update --init jellyfin
fi
dotnet test "$ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests" -m:2 -p:UseSharedCompilation=false \
    --filter 'FullyQualifiedName~MaterialisedFileStateTests|FullyQualifiedName~PhantomMaterialisingMediaSourceProviderTests' \
    --logger 'trx;LogFileName=retention.trx' --results-directory "$RESULTS"
python3 - "$RESULTS/retention.trx" <<'PY'
import sys, xml.etree.ElementTree as ET
rows = ET.parse(sys.argv[1]).findall('.//{*}UnitTestResult')
assert len(rows) == 29 and all(r.get('outcome') == 'Passed' for r in rows), [(r.get('testName'), r.get('outcome')) for r in rows]
print('RETENTION_UNIT_OK 29 passed, 0 skipped')
PY
# The isolated runner builds patched Jellyfin + this checkout's plugin, owns its
# PostgreSQL/server/mock processes and deletes only its own resources on exit.
export PHANTOM_RETENTION=1
python3 "$ROOT/tools/rig-scenarios/isolated-playback-rig.py" --backend postgres
