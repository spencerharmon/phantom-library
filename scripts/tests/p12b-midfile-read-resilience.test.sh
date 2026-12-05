#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# scripts/tests/p12b-midfile-read-resilience.test.sh
#
# Definition-of-done harness (CHECKS.md `script-test`) for
# p12b-midfile-read-resilience (ROI P12b outcome 2). Live scenario-52 evidence:
# materialised movie (Yojimbo) AND episode (Euphoria S01E01) served the cached
# 1 MiB head, then the middle range failed as an UNTYPED HTTP 500 "Error
# processing request." after ~42 s (gostream FUSE read ETIMEDOUT -> Jellyfin
# ExceptionMiddleware), with no candidate switch.
#
# Invariant: a mid-file read of a materialised item either succeeds (switching
# to another viable candidate when the swarm is dead) or yields a typed
# playback-outcome cause, never an untyped 500/reset while a viable
# alternative exists.
#
# Runs REAL .NET tests (MidfileReadResilienceTests): a real Kestrel host with
# Jellyfin's REAL ExceptionMiddleware + FileStreamResponseHelpers static
# PhysicalFileResult over real files, a fault injector failing the demanded
# middle range like gostream FUSE (ETIMEDOUT), a scripted gostream
# `last_read_outcome` (gostream:phantom-midfile-seek-read-contract), and the
# REAL PhantomDb / PhantomSourceManager / Materialiser candidate path —
# movie AND episode:
#   * red baseline (no filter): untyped 500, Content-Length mismatch;
#   * no_progress + byte-identical alternate -> 206 same offset from new source;
#   * no_progress + different encoding -> switch, typed 409 reopen, stale URL
#     fenced (never spliced), reopened stream plays the new candidate;
#   * no_progress, no alternate -> typed 503, current source kept;
#   * progressing_slow -> same-source retry succeeds byte-exact / past budget
#     typed 503 + Retry-After, never a switch;
#   * unknown/stale/other-range/old-image evidence -> never a switch;
#   * failure after bytes were sent -> recorded midfile_truncated, next range
#     already recovered; non-Phantom items untouched; plugin DI wiring;
#   * gostream client parses 200 / typed-404 / plain-404 / 5xx.
# Then the neighbouring suites that must stay green: PhantomLibrarySourceController
# (RejectCurrent machinery), PlayerStatsOverlay, PhantomFlowMetrics, GostreamClient,
# and scripts/tests/phantom-playback-outcome.test.sh.
#
# Exit 0 = all assertions passed; non-zero otherwise.
# ---------------------------------------------------------------------------
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
TESTS_CSPROJ="$REPO_ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests/Jellyfin.Plugin.PhantomLibrary.Tests.csproj"
TEST_FILE="$REPO_ROOT/tests/Jellyfin.Plugin.PhantomLibrary.Tests/MidfileReadResilienceTests.cs"
NS='Jellyfin.Plugin.PhantomLibrary.Tests'
FILTER="FullyQualifiedName~$NS.MidfileReadResilienceTests|FullyQualifiedName~$NS.PhantomLibrarySourceControllerTests|FullyQualifiedName~$NS.PlayerStatsOverlayTests|FullyQualifiedName~$NS.PhantomFlowMetricsTests|FullyQualifiedName~$NS.GostreamClientTests"
# Minimum MidfileReadResilienceTests cases (facts + theory rows); guards against
# the suite being silently gutted or the filter going stale.
MIN_TESTS=28

fatal() { printf 'FATAL: %s\n' "$*" >&2; exit 2; }

command -v dotnet >/dev/null 2>&1 || fatal "'dotnet' not found on PATH"
[[ -f "$TESTS_CSPROJ" ]] || fatal "test project not found: $TESTS_CSPROJ"
[[ -f "$TEST_FILE" ]]    || fatal "regression tests not found: $TEST_FILE"

if [[ ! -f "$REPO_ROOT/jellyfin/Jellyfin.Api/Jellyfin.Api.csproj" ]]; then
    echo "== initialising nested jellyfin submodule (plugin build dependency)"
    git -C "$REPO_ROOT" submodule update --init jellyfin \
        || fatal "could not initialise the jellyfin submodule required to build the plugin"
fi

LOG="$(mktemp "${TMPDIR:-/tmp}/p12b-midfile-read-resilience.XXXXXX.log")"
echo "== dotnet test --filter $FILTER"
set +e
MSBUILDDISABLENODEREUSE=1 dotnet test "$TESTS_CSPROJ" -c Release -p:UseSharedCompilation=false \
    --filter "$FILTER" --logger "console;verbosity=normal" >"$LOG" 2>&1
rc=$?
set -e
dotnet build-server shutdown >/dev/null 2>&1 || true

grep -E "^[[:space:]]+(Passed|Failed) $NS\\.MidfileReadResilienceTests\\." "$LOG" || true
passed="$(grep -cE "^[[:space:]]+Passed $NS\\.MidfileReadResilienceTests\\." "$LOG" || true)"
failed_all="$(grep -cE '^[[:space:]]+Failed Jellyfin\.Plugin\.PhantomLibrary\.Tests\.' "$LOG" || true)"
grep -E 'Total tests:|Passed:|Failed:' "$LOG" | tail -3 || true

if [[ $rc -ne 0 ]]; then
    echo "FAIL: dotnet test exited $rc — tail of $LOG:" >&2
    grep -E '^[[:space:]]+Failed ' "$LOG" >&2 || true
    tail -n 80 "$LOG" >&2
    exit 1
fi

if [[ "${passed:-0}" -lt "$MIN_TESTS" || "${failed_all:-0}" -ne 0 ]]; then
    echo "FAIL: expected >= $MIN_TESTS passing MidfileReadResilienceTests and 0 failures (passed=${passed}, failed=${failed_all})" >&2
    exit 1
fi
rm -f "$LOG"

echo "== neighbouring suite: phantom-playback-outcome"
"$HERE/phantom-playback-outcome.test.sh" || { echo "FAIL: phantom-playback-outcome.test.sh" >&2; exit 1; }

echo "p12b-midfile-read-resilience: ${passed} mid-file read resilience tests passed; neighbouring source/stats/metrics/client/outcome suites green"
