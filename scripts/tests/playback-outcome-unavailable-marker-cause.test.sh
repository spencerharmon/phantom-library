#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# scripts/tests/playback-outcome-unavailable-marker-cause.test.sh
#
# Definition-of-done harness (CHECKS.md `script-test`) for
# playback-outcome-unavailable-marker-cause-001 (ROI P12). Live dev evidence
# (29c2188f, day33): the Materialiser's unavailable-marker gate returned an
# UNTYPED ErrorResult("Marked unavailable until …"), so the playback-outcome
# classifier filed every negative-cache skip under the catch-all
# `plugin_host_error` — one real 0-candidate failure became
# 1×no_candidate + 5×plugin_host_error over the 24h marker TTL.
#
# Invariant: a known-unavailable negative-cache skip is never counted as an
# unclassified plugin host error.
#
# Runs REAL .NET tests (`dotnet test`, filtered to
# PlaybackOutcomeUnavailableMarkerCauseTests) that drive the actual Materialiser
# through the actual PhantomMaterialisingMediaSourceProvider.OpenMediaSource and
# observe the real `phantom_playback_outcome_total` meter, asserting:
#   * root 0-candidate attempt → exactly one no_candidate (marker written);
#     every marker-gate re-attempt → availability_abstain, ZERO plugin_host_error,
#     original failure still surfaced, no indexer search, marker row unchanged;
#   * movie AND episode marker hit → exactly one availability_abstain;
#   * classification comes from Status=Unavailable, not message text; untyped
#     ErrorResult / genuine host exceptions stay plugin_host_error (catch-all);
#   * Materialiser unit: Status=Unavailable with expiry in Error, marker untouched;
#   * consumers: API Materialise → 422, item action code "unavailable",
#     source-manager terminal failure with message kept.
# Then runs the neighbouring suites that must stay green:
#   scripts/tests/phantom-playback-outcome.test.sh,
#   scripts/tests/p13-degenerate-query-guard.test.sh,
#   the full PhantomFlowMetricsTests and PhantomMaterialisingMediaSourceProviderTests.
#
# Exit 0 = all assertions passed; non-zero otherwise.
# ---------------------------------------------------------------------------
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
TESTS_CSPROJ="$REPO_ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests/Jellyfin.Plugin.PhantomLibrary.Tests.csproj"
TEST_FILE="$REPO_ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests/PlaybackOutcomeUnavailableMarkerCauseTests.cs"
NS='Jellyfin.Plugin.PhantomLibrary.Tests'
FILTER="FullyQualifiedName~$NS.PlaybackOutcomeUnavailableMarkerCauseTests|FullyQualifiedName~$NS.PhantomFlowMetricsTests|FullyQualifiedName~$NS.PhantomMaterialisingMediaSourceProviderTests"
# Minimum number of target test cases (facts + theory rows); guards against the
# suite being silently gutted or the filter going stale.
MIN_TESTS=14

fatal() { printf 'FATAL: %s\n' "$*" >&2; exit 2; }

command -v dotnet >/dev/null 2>&1 || fatal "'dotnet' not found on PATH"
[[ -f "$TESTS_CSPROJ" ]] || fatal "test project not found: $TESTS_CSPROJ"
[[ -f "$TEST_FILE" ]]    || fatal "regression tests not found: $TEST_FILE"

if [[ ! -f "$REPO_ROOT/jellyfin/MediaBrowser.Controller/MediaBrowser.Controller.csproj" ]]; then
    echo "== initialising nested jellyfin submodule (plugin build dependency)"
    git -C "$REPO_ROOT" submodule update --init jellyfin \
        || fatal "could not initialise the jellyfin submodule required to build the plugin"
fi

LOG="$(mktemp "${TMPDIR:-/tmp}/playback-outcome-unavailable-marker-cause.XXXXXX.log")"
echo "== dotnet test --filter $FILTER"
set +e
MSBUILDDISABLENODEREUSE=1 dotnet test "$TESTS_CSPROJ" -c Release -p:UseSharedCompilation=false \
    --filter "$FILTER" --logger "console;verbosity=normal" >"$LOG" 2>&1
rc=$?
set -e
dotnet build-server shutdown >/dev/null 2>&1 || true

TARGET_RE="^[[:space:]]+(Passed|Failed) $NS\\.PlaybackOutcomeUnavailableMarkerCauseTests\\."
grep -E "$TARGET_RE" "$LOG" || true
passed="$(grep -cE "^[[:space:]]+Passed $NS\\.PlaybackOutcomeUnavailableMarkerCauseTests\\." "$LOG" || true)"
failed_all="$(grep -cE '^[[:space:]]+Failed Jellyfin\.Plugin\.PhantomLibrary\.Tests\.' "$LOG" || true)"
grep -E '(Passed|Failed)!|Total tests:|Passed:|Failed:' "$LOG" | tail -3 || true

if [[ $rc -ne 0 ]]; then
    echo "FAIL: dotnet test exited $rc — tail of $LOG:" >&2
    grep -E '^[[:space:]]+Failed ' "$LOG" >&2 || true
    tail -n 80 "$LOG" >&2
    exit 1
fi

if [[ "${passed:-0}" -lt "$MIN_TESTS" || "${failed_all:-0}" -ne 0 ]]; then
    echo "FAIL: expected >= $MIN_TESTS passing PlaybackOutcomeUnavailableMarkerCauseTests and 0 failures (passed=${passed}, failed=${failed_all})" >&2
    exit 1
fi
rm -f "$LOG"

echo "== neighbouring suite: phantom-playback-outcome"
"$HERE/phantom-playback-outcome.test.sh" || { echo "FAIL: phantom-playback-outcome.test.sh" >&2; exit 1; }
echo "== neighbouring suite: p13-degenerate-query-guard"
"$HERE/p13-degenerate-query-guard.test.sh" || { echo "FAIL: p13-degenerate-query-guard.test.sh" >&2; exit 1; }

echo "playback-outcome-unavailable-marker-cause: ${passed} unavailable-marker cause tests passed; neighbouring outcome/metrics/p13 suites green"
