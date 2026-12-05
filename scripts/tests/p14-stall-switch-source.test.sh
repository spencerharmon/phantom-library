#!/usr/bin/env bash
# Real .NET regression tests plus the actual player shim in a DOM rig.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
if [[ ! -f "$ROOT/jellyfin/MediaBrowser.Controller/MediaBrowser.Controller.csproj" ]]; then
    if [[ -n "${SUBMODULE_WORKTREE:-}" ]]; then
        beehive submodule git submodule update --init jellyfin
    else
        git -C "$ROOT" submodule update --init jellyfin
    fi
fi
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 PYTHONDONTWRITEBYTECODE=1
trap 'dotnet build-server shutdown >/dev/null 2>&1' EXIT
WORK="$(mktemp -d "${TMPDIR:-/tmp}/p14-switch.XXXXXX")"
dotnet test "$ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests/Jellyfin.Plugin.PhantomLibrary.Tests.csproj" \
    -p:UseSharedCompilation=false --filter 'FullyQualifiedName~StallSwitch|FullyQualifiedName~PlaybackStallDetectorTests|FullyQualifiedName~PhantomLibrarySourceControllerTests|FullyQualifiedName~PlayerStatsOverlayTests|FullyQualifiedName~PhantomFlowMetricsTests|FullyQualifiedName~MagnetSelectorTests|FullyQualifiedName~QualityScorerTests|FullyQualifiedName~MaterialiserTests' \
    --logger 'console;verbosity=normal' --logger 'trx;LogFileName=switch.trx' --results-directory "$WORK"
python3 - "$WORK/switch.trx" <<'PY'
import sys, xml.etree.ElementTree as ET
rows = ET.parse(sys.argv[1]).findall('.//{*}UnitTestResult')
assert rows and all(r.get('outcome') == 'Passed' for r in rows), 'missing, failed or skipped tests'
for name in ['SustainedWindow', 'StallSwitch_MovieEpisode', 'StallSwitch_Concurrent', 'StallSwitch_Auth', 'StallSwitch_Stats']:
    assert any(name in r.get('testName', '') for r in rows), name + ' did not run'
print(f'{len(rows)} .NET tests passed; no skips')
PY
node "$ROOT/tools/rig-scenarios/phantom-player-stats-overlay-dom.mjs" --stall-switch
"$ROOT/scripts/tests/phantom-playback-outcome-coverage.test.sh"
"$ROOT/scripts/tests/phantom-playback-outcome-capture.test.sh"
PHANTOM_P14_SWITCH=1 "$ROOT/tools/rig-scenarios/52-player-stats-overlay.sh"
