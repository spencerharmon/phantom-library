#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# tools/rig-scenarios/47-loadtime-flows.sh
#
# ROI Priority 8, item 1 — the load-time MEASUREMENT ENGINE.
#
# TIMES each of the six ROI-named channel load-time flows against the deployed
# Jellyfin stack and emits each duration as a stable, machine-readable
# Prometheus text-exposition record that `p8-mimir-pushgateway-emit`
# (scripts/phantom-loadtime-push.sh) consumes and PUSHes to the flux
# Pushgateway. This script is the MEASUREMENT ENGINE ONLY: it never touches a
# metrics endpoint, never bakes a Mimir/Pushgateway host, and never schedules
# itself — the sink is p8-mimir-pushgateway-emit and the schedule is
# p8-daily-schedule-job.
#
# The six flows (each timed for a movie AND, where applicable, an episode):
#   1. list_load        — open a library/channel list view.
#   2. sort_change      — change the sort order on a list.
#   3. info_open        — open an item's info/details page.
#   4. get_sources      — get sources for an item (source/candidate probe).
#   5. materialise      — materialise a phantom            (PRIORITY signal).
#   6. play_materialised— start playback of a materialised item (PRIORITY).
# Flows 5 and 6 are the priority signals (the ratchet hits them hardest); both
# are captured for a movie AND an episode for movie/TV parity.
#
# It REUSES the P3 Stage-5 in-cluster rig harness: the same live-vs-dryrun
# posture, color resolution, prod-safety refusal, and API endpoints proven by
# tools/ci/in-cluster-acceptance-run.sh + the 35/36 e2e scenarios. Against the
# live rig it drives the real channel/native-open flow on :18096 (never prod
# :8096); with PHANTOM_CI_DRYRUN=1 it emits a deterministic synthetic fixture
# (no cluster/network access) so the in-repo regression harness
# scripts/tests/p8-loadtime-flows.test.sh can assert record well-formedness.
#
# EMITTED RECORD FORMAT (the contract p8-mimir-pushgateway-emit consumes) —
# Prometheus text-exposition, durations in SECONDS:
#   phantom_loadtime_seconds{flow="<flow>",item_type="<movie|episode>",color="<c>"} <secs>
#   phantom_loadtime_runs_total{flow=…,item_type=…,color=…}    <run-count>
#   phantom_loadtime_errors_total{flow=…,item_type=…,color=…}  <error-count>
# (a success record carries errors_total 0; a failed flow — materialise most
# often fails today per P6 — still emits a duration record for the attempt AND
# errors_total 1, so the failure RATE is recorded, never silently dropped.)
#
# It ALSO emits a synthetic per-attempt playback-outcome fixture
# (playback-outcome-instrumentation-001).
#
# IMPORTANT (playback-outcome-real-cause-dual-emit-001): this rig NEVER calls
# the real classification (ClassifyMaterialiseFailure / PhantomFlowMetrics.
# RecordPlaybackOutcome) — DRYRUN has no server at all, and LIVE only inspects
# its own curl exit codes for the materialise/play calls, hard-coding every
# materialise-side failure to "gostream_register_fail" and every play-side
# failure to "gostream_cannot_fetch" (never availability_abstain/no_candidate/
# magnet_dead_stale, never a real distinction between them). So the two
# branches now emit DIFFERENT metric names, to make that distinction
# impossible to lose track of again:
#   - DRYRUN keeps emitting `phantom_playback_outcome_total{flow,item_type,cause}`
#     — this branch has no live server and no server-side counterpart to
#     conflict with, so reusing the real metric's name here is harmless.
#   - LIVE now emits `phantom_loadtime_rig_outcome_total{flow,item_type,cause}`
#     instead — a distinctly-named rig artifact that can never again be
#     mistaken for the real per-attempt series. The REAL series is
#     `phantom_playback_outcome_total`, emitted ONLY by
#     PhantomFlowMetrics.RecordPlaybackOutcome (OTLP AND, as of this task, a
#     dual-emitted prometheus-net counter of the identical name/labels),
#     scraped in-cluster like `phantom_availability_probes_total` — NOT
#     produced by this rig.
# cause ∈ {success, availability_abstain, no_candidate, magnet_dead_stale,
# gostream_register_fail, gostream_cannot_fetch, first_byte_timeout,
# plugin_host_error}. A success attempt carries cause="success"; a failed flow
# emits its definitive cause, never a silently-dropped failure. NO Mimir/
# Pushgateway/observe host is baked here (infra-identifier rule).
#
# Output goes to stdout AND, if PHANTOM_LOADTIME_OUT is set, to that file.
# rig `:18096`, never prod; trap-clean.
#
# Knobs (env), mirroring tools/ci/in-cluster-acceptance-run.sh:
#   PHANTOM_LOADTIME_API        base URL of the rig Jellyfin (default the rig
#                               :18096; NEVER prod :8096).
#   PHANTOM_LOADTIME_TOKEN      X-Emby-Token for the rig.
#   PHANTOM_LOADTIME_COLOR      color label for the records (default resolved,
#                               or "rig" in a dry run).
#   PHANTOM_LOADTIME_OUT        also write the exposition text to this path.
#   PHANTOM_CI_DRYRUN=1         emit the deterministic synthetic fixture
#                               instead of driving a live rig (no network).
#   PHANTOM_LOADTIME_FORCE_MATERIALISE_FAIL=1
#                               (dry run) force the materialise flow's error
#                               marker set, proving the failure path is
#                               recorded (used by the regression harness).
# Exit non-zero on a harness/protocol failure (NOT on a per-flow flow error —
# a flow error is recorded in the record, the run still succeeds).
# ---------------------------------------------------------------------------
#
# MEASUREMENT-FIDELITY NOTE (ROI P8, p8-fidelity-full-list-timing):
# list_load and sort_change do NOT time a single capped
# `GET /Channels/<ch>/Items?Limit=50` round trip. That undercounts the real
# user-perceived wait three ways: it excludes (a) the rest of the catalogue
# beyond the first page, (b) phantomBadges.js's batched badge-state
# re-resolve fan-out (POST /Plugins/PhantomLibrary/States, chunked at
# BATCH_LIMIT=400 exactly like the shim), and (c) on-screen materialisation
# of every resulting card. Both flows instead: paginate the FULL uncapped
# item list, fan the badge-state lookup out in BATCH_LIMIT-sized batches,
# then hand the full item count to a DOM-timing helper
# (tools/rig-scenarios/48-list-materialise-dom.mjs, a real — never jsdom-
# stubbed-to-a-constant — minimal-DOM card-construction pass, the same
# faithful-DOM approach phantom-kebab-mobile-dom.mjs uses) to genuinely
# time on-screen materialisation. The summed wall clock across all three
# phases is the flow's duration — the full user-perceived wait, not one
# server round trip.
set -euo pipefail

DRYRUN="${PHANTOM_CI_DRYRUN:-0}"
API="${PHANTOM_LOADTIME_API:-http://localhost:18096}"
TOK="${PHANTOM_LOADTIME_TOKEN:-testtoken00000000000000000000000}"
COLOR="${PHANTOM_LOADTIME_COLOR:-}"
OUT="${PHANTOM_LOADTIME_OUT:-}"
# Per-flow sample count (ttfb-loadtime-median-of-n-samples). Each flow is timed
# SAMPLES times and the MEDIAN duration is emitted with runs_total=SAMPLES and
# errors_total = the number of erroring samples, so single-sample cache-order
# noise no longer drives trend/guard/ratchet verdicts. Metric names/labels are
# unchanged. Env PHANTOM_LOADTIME_SAMPLES or flag --samples N (flag wins).
SAMPLES="${PHANTOM_LOADTIME_SAMPLES:-3}"
# Positive seconds (fractions allowed). List budget covers pages, badges and DOM.
REQUEST_TIMEOUT="${PHANTOM_LOADTIME_REQUEST_TIMEOUT_SECONDS:-60}"
LIST_TIMEOUT="${PHANTOM_LOADTIME_LIST_TIMEOUT_SECONDS:-120}"
# loadtime-daily-list-load-timeout: optional whole-engine wall budget (seconds).
# The caller (tools/ci/loadtime-daily-run.sh) sets it below its own hard
# `timeout` so the engine ALWAYS finishes on its own and flushes every flow's
# record: once the budget is spent, each remaining sample is recorded as an
# erroring (not-run) sample instead of being attempted. Empty = unbounded.
ENGINE_BUDGET="${PHANTOM_LOADTIME_ENGINE_BUDGET_SECONDS:-}"
# DRYRUN-only controlled timing fixture (regression harness): comma-separated
# per-sample durations / error markers, applied to EVERY flow in place of the
# synthetic duration (sample i uses element i). Ignored in LIVE mode.
SAMPLE_FIXTURE="${PHANTOM_LOADTIME_SAMPLE_FIXTURE:-}"
SAMPLE_ERRORS_FIXTURE="${PHANTOM_LOADTIME_SAMPLE_ERRORS:-}"
while [ $# -gt 0 ]; do
    case "$1" in
        --samples) SAMPLES="${2:-}"; shift 2 ;;
        --samples=*) SAMPLES="${1#--samples=}"; shift ;;
        *) printf 'FAIL: unknown argument: %s\n' "$1" >&2; exit 2 ;;
    esac
done
case "$SAMPLES" in
    ''|*[!0-9]*|0) printf 'FAIL: sample count must be a positive integer, got %q\n' "$SAMPLES" >&2; exit 2 ;;
esac
python3 - "$REQUEST_TIMEOUT" "$LIST_TIMEOUT" ${ENGINE_BUDGET:+"$ENGINE_BUDGET"} <<'PY' || exit 2
import math, sys
try:
    assert all(math.isfinite(float(v)) and float(v) > 0 for v in sys.argv[1:])
except (ValueError, AssertionError):
    sys.exit('FAIL: request/list/engine timeout seconds must be finite and positive')
PY
ENGINE_DEADLINE=""
if [ -n "$ENGINE_BUDGET" ]; then
    ENGINE_DEADLINE="$(python3 -c 'import sys,time; print(time.monotonic()+float(sys.argv[1]))' "$ENGINE_BUDGET")"
fi
# engine_expired: true (0) once the engine wall budget is spent.
engine_expired() {
    [ -n "$ENGINE_DEADLINE" ] || return 1
    python3 -c 'import sys,time; sys.exit(0 if time.monotonic() >= float(sys.argv[1]) else 1)' "$ENGINE_DEADLINE"
}

# The canonical flow-label vocabulary the emitter/ratchet/dashboard key on.
# (Order matters only for readability; the labels are the contract.)
FLOWS=(list_load sort_change info_open get_sources materialise play_materialised)

# --- full-list measurement-fidelity knobs (list_load/sort_change only) ------
# Mirrors phantomBadges.js's own BATCH_LIMIT exactly (see that file's header
# comment) so the fan-out this rig times is the SAME batching shape production
# actually does, never an invented number.
BADGE_BATCH_LIMIT=400
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DOM_MATERIALISE_JS="$HERE/48-list-materialise-dom.mjs"
# Deterministic (no network) "full uncapped catalogue" sizes for DRYRUN, large
# enough to force a multi-batch badge fan-out (> BADGE_BATCH_LIMIT) and a
# non-trivial DOM-materialise pass — proving the fix actually measures past
# the old 50-item cap instead of just relabelling the same single page.
DRYRUN_CATALOGUE_MOVIE=1200
DRYRUN_CATALOGUE_EPISODE=340

log()  { printf '# %s\n' "$*" >&2; }
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }

# --- resolve a real Jellyfin user id (ttfb-rig-info-open-userid-fix) --------
# Stock Jellyfin's UserLibraryController.GetItem(Guid? userId, Guid itemId)
# throws ArgumentException("Guid can't be empty") -> HTTP 400 when userId is
# omitted from `GET /Items/{id}`, which is exactly what the info_open flow
# below calls. Every real Jellyfin client always includes `?userId=...` on
# this route, so resolve one real user id ONCE in LIVE discovery below,
# before MOVIE_ID/SERIES_ID/EPISODE_ID resolution. DRYRUN has no live server
# (no network access at all), so use a fixed deterministic placeholder GUID —
# the assertion this backs only needs the CONSTRUCTED request URL to carry a
# non-empty userId, never an actual request.
if [ "$DRYRUN" = 1 ]; then
    USER_ID="00000000-0000-0000-0000-000000000001"
fi

# --- prod-safety guard: refuse to measure against the production port -------
# Standalone rigs still refuse :8096. Only the daily wrapper's exact resolved
# inactive Service may use that port; this is not a general allow-prod switch.
case "$API" in
    *:8096|*:8096/*)
        if [[ "$API" != "${PHANTOM_LOADTIME_RESOLVED_SERVICE:-}" ||
              ! "$API" =~ ^http://phantom-library-(blue|green)\.[a-z0-9-]+\.svc:8096$ ||
              "$API" != "http://phantom-library-$COLOR.${PHANTOM_INCLUSTER_NAMESPACE:-phantom-library}.svc:8096" ]]; then
            fail "PHANTOM_LOADTIME_API points at :8096 (production) — refusing; use the daily wrapper for a resolved inactive Service."
        fi ;;
esac

# --- portable high-resolution wall clock (seconds, float) -------------------
# Select ONCE in the parent, before any timed work. Assigning a cache inside
# now_s would lose it at every $(now_s)/$(elapsed ...) command substitution.
# Keep GNU nanoseconds and the Python wall-clock fallback; monotonic budgets
# are independent. Only capability probes are suppressed, never clock errors.
WALL_CLOCK_BACKEND=python3
if date +%s.%N >/dev/null 2>&1 && clock_ns="$(date +%N 2>/dev/null)" && [ "$clock_ns" != "N" ]; then
    WALL_CLOCK_BACKEND=date
fi
unset clock_ns
readonly WALL_CLOCK_BACKEND
now_s() {
    if [ "$WALL_CLOCK_BACKEND" = date ]; then
        date +%s.%N
    else
        python3 -c 'import time; print(f"{time.time():.6f}")'
    fi
}
# elapsed <start> -> seconds with 6 decimals
elapsed() {
    python3 -c 'import sys; print(f"{max(0.0, float(sys.argv[2]) - float(sys.argv[1])):.6f}")' "$1" "$(now_s)"
}

# --- badge-state fan-out + on-screen materialisation ------------------------
# The full-list fidelity fix's shared tail: given the TOTAL item count the
# list view will render, walk it through the SAME badge-batching shape
# phantomBadges.js uses (BADGE_BATCH_LIMIT-sized chunks) and then genuinely
# time on-screen DOM materialisation for all of them. `batch_runner` performs
# one unit of work per batch (a real network POST in LIVE mode, or a no-op in
# DRYRUN — the DOM cost is what DRYRUN actually measures) so this function
# stays identical between the two modes.
# badge_fanout_and_materialise <item_count> <batch_runner_fn>
# Browse stage decomposition (ttfb-loadtime-browse-stage-durations): the DOM
# tail's own elapsed time and outcome are exported in LAST_DOM_S /
# LAST_DOM_STATUS (unreached|ok|failed) so the LIVE sample can account for it.
LAST_DOM_S=""
LAST_DOM_STATUS=unreached
badge_fanout_and_materialise() {
    local total="$1" batch_runner="$2"
    local i=0 dom_start dom_rc=0
    LAST_DOM_S=""; LAST_DOM_STATUS=unreached
    while [ "$i" -lt "$total" ]; do
        "$batch_runner" "$i" "$BADGE_BATCH_LIMIT" || return 1
        i=$((i + BADGE_BATCH_LIMIT))
    done
    dom_start="$(now_s)"
    _dom_materialise "$total" || dom_rc=$?
    LAST_DOM_S="$(elapsed "$dom_start")"
    if [ "$dom_rc" = 0 ]; then LAST_DOM_STATUS=ok; else LAST_DOM_STATUS=failed; fi
    return "$dom_rc"
}
_dom_materialise() {
    local total="$1"
    if command -v node >/dev/null 2>&1 && [ -f "$DOM_MATERIALISE_JS" ]; then
        if [ "$DRYRUN" = 1 ]; then
            node "$DOM_MATERIALISE_JS" "$total" >/dev/null 2>&1
        else
            list_request_budget || return 124
            timeout --kill-after=1 "$request_budget" node "$DOM_MATERIALISE_JS" "$total" >/dev/null 2>&1
        fi
    else
        # node unavailable: fall back to a real (if cruder) per-item CPU cost
        # so the measurement still reflects O(item_count) materialisation
        # work rather than silently skipping it.
        local -a bound=()
        if [ "$DRYRUN" != 1 ]; then
            list_request_budget || return 124
            bound=(timeout --kill-after=1 "$request_budget")
        fi
        "${bound[@]}" python3 -c "
for _ in range(int(${total})):
    str(_) + 'x'
" >/dev/null 2>&1
    fi
}

# --- record emission --------------------------------------------------------
# emit_record <flow> <item_type> <duration_s> <runs> <errors>
_records=""
emit_record() {
    local flow="$1" item_type="$2" dur="$3" runs="$4" errors="$5"
    local block
    block="$(cat <<EOF
phantom_loadtime_seconds{flow="$flow",item_type="$item_type",color="$COLOR"} $dur
phantom_loadtime_runs_total{flow="$flow",item_type="$item_type",color="$COLOR"} $runs
phantom_loadtime_errors_total{flow="$flow",item_type="$item_type",color="$COLOR"} $errors
EOF
)"
    _records="${_records}${block}
"
}

# --- list/sort failure attribution (ttfb-loadtime-list-error-stage-attribution)
# Every erroring list_load/sort_change sample adds EXACTLY ONE increment to
# phantom_loadtime_list_errors_total{flow,item_type,stage,http_code}
# (stage: page_fetch | badge_states; http_code: curl %{http_code}, 000 =
# transport/timeout). Success samples add none. Emitted in the same batch as
# phantom_loadtime_errors_total; the push validator ignores this family.
# http_code_of <curl -w output> -> 3-digit code (000 when absent/garbled)
http_code_of() {
    local c="${1:-}"
    c="${c: -3}"
    if [[ "$c" =~ ^[0-9]{3}$ ]]; then printf '%s' "$c"; else printf '000'; fi
}
declare -A _list_err_counts=()
_list_err_order=""
list_error_add() {
    local key="flow=\"$1\",item_type=\"$2\",stage=\"$3\",http_code=\"$4\""
    if [ -z "${_list_err_counts[$key]:-}" ]; then
        _list_err_counts[$key]=0
        _list_err_order="${_list_err_order}${key}
"
    fi
    _list_err_counts[$key]=$(( _list_err_counts[$key] + 1 ))
}
list_error_records() {
    local key
    while IFS= read -r key; do
        [ -n "$key" ] || continue
        printf 'phantom_loadtime_list_errors_total{%s} %s\n' "$key" "${_list_err_counts[$key]}"
    done <<<"$_list_err_order"
}

# --- browse stage decomposition (ttfb-loadtime-browse-stage-durations) -----
# Every ATTEMPTED (or skipped) LIVE list_load/sort_change sample appends one
# row per stage: channel_items | badge_states | dom_materialise | residual |
# total, each with status ok|failed|unreached|skipped. Only ok/failed stages
# carry measured seconds; unreached/skipped are explicit, never zeroes. Per
# sample, total == channel_items + badge_states + dom_materialise + residual
# (residual = harness overhead: JSON parsing, id slicing, budget checks,
# temp files), to 6-decimal rounding (tolerance 1e-5 s). Aggregates are SUMS
# and COUNTS split by sample outcome (success|failed) — sums are additive per
# population; independently aggregated medians are NOT.
# scope labels the actual browse surface: movies_root | shows_root (the
# Shows channel ROOT list, NOT episode navigation, despite item_type=episode).
_browse_rows=""
browse_row() { _browse_rows="${_browse_rows}$*
"; }
browse_records() {
    [ -n "$_browse_rows" ] || return 0
    python3 - "$COLOR" 3<<<"$_browse_rows" <<'PY'
import os, sys
color = sys.argv[1]
sums, counts, order = {}, {}, []
for line in os.fdopen(3):
    if not line.strip():
        continue
    flow, item, scope, outcome, stage, status, secs = line.split()
    base = f'flow="{flow}",item_type="{item}",scope="{scope}",stage="{stage}",outcome="{outcome}"'
    ckey = (base, status)
    if ckey not in counts:
        counts[ckey] = 0
        order.append(ckey)
    counts[ckey] += 1
    if status in ("ok", "failed"):
        sums[base] = sums.get(base, 0.0) + float(secs)
print("# HELP phantom_loadtime_browse_stage_seconds_sum Summed measured seconds of a LIVE list_load/sort_change stage (channel_items|badge_states|dom_materialise|residual|total) over attempted samples, split by sample outcome. Sums are additive within one outcome population; medians are not.")
print("# TYPE phantom_loadtime_browse_stage_seconds_sum counter")
for base in dict.fromkeys(b for b, _ in order):
    if base in sums:
        print(f'phantom_loadtime_browse_stage_seconds_sum{{{base},color="{color}"}} {sums[base]:.6f}')
print("# HELP phantom_loadtime_browse_stage_samples_total LIVE list_load/sort_change samples per stage, outcome and stage status (ok|failed measured; unreached|skipped carry no seconds).")
print("# TYPE phantom_loadtime_browse_stage_samples_total counter")
for base, status in order:
    print(f'phantom_loadtime_browse_stage_samples_total{{{base},status="{status}",color="{color}"}} {counts[base, status]}')
PY
}
# browse_account <flow> <item_type> <scope> <sample> <outcome> <total_s>
#   <channel_status> <channel_s> <pages> <badge_status> <badge_s> <batches>
#   <dom_status> <dom_s>
# Computes residual, appends stage rows, retains the per-sample evidence.
browse_account() {
    local acct
    acct="$(python3 - "$@" <<'PY'
import sys
flow, item, scope, sample, outcome, total, cst, cs, pages, bst, bs, batches, dst, ds = sys.argv[1:]
total = float(total)
comp = {"channel_items": (cst, cs), "badge_states": (bst, bs), "dom_materialise": (dst, ds)}
measured = sum(round(float(v), 6) for st, v in comp.values() if st in ("ok", "failed"))
residual = round(total - measured, 6)
if residual < -1e-5:
    sys.exit("component sum exceeds sample total")
residual = max(residual, 0.0)
rst = "ok" if outcome == "success" else "failed"
for stage, (st, v) in list(comp.items()) + [("residual", (rst, residual)), ("total", (rst, total))]:
    secs = f"{float(v):.6f}" if st in ("ok", "failed") else "-"
    print(f"{flow} {item} {scope} {outcome} {stage} {st} {secs}")
print(f"RESIDUAL {residual:.6f}")
PY
)" || { log "flow=$1 item_type=$2 browse accounting failed"; return 1; }
    local residual
    residual="$(sed -n 's/^RESIDUAL //p' <<<"$acct")"
    browse_row "$(grep -v '^RESIDUAL ' <<<"$acct")"
    log "flow=$1 item_type=$2 scope=$3 sample=$4 outcome=$5 total_s=$6 channel_items=$7:${8:--} pages=$9 badge_states=${10}:${11:--} batches=${12} dom_materialise=${13}:${14:--} residual_s=$residual"
    evidence browse-sample "$1" "$2" "$3" "$4" "$5" "$6" "$7" "${8:--}" "$9" "${10}" "${11:--}" "${12}" "${13}" "${14:--}" "$residual"
}

# --- N-sample aggregation (median duration, summed errors) ------------------
# sample_reset; sample_add <dur> <err> (x N); sample_emit <flow> <item_type>
# Emits ONE record per flow: the median of the sample durations (mean of the
# two middle values for even N), runs_total = sample count, errors_total =
# summed error markers. Sets SAMPLE_ERRORS_TOTAL for callers.
_sample_durs=""
_sample_errs=0
_sample_n=0
SAMPLE_ERRORS_TOTAL=0
sample_reset() { _sample_durs=""; _sample_errs=0; _sample_n=0; }
sample_add() {
    _sample_durs="${_sample_durs} $1"
    _sample_errs=$((_sample_errs + $2))
    _sample_n=$((_sample_n + 1))
}
sample_emit() {
    local flow="$1" item_type="$2" med
    # shellcheck disable=SC2086
    med="$(python3 -c 'import sys, statistics; print(f"{statistics.median(float(x) for x in sys.argv[1:]):.6f}")' $_sample_durs)"
    emit_record "$flow" "$item_type" "$med" "$_sample_n" "$_sample_errs"
    SAMPLE_ERRORS_TOTAL="$_sample_errs"
    log "flow=$flow item_type=$item_type median_s=$med runs=$_sample_n errors=$_sample_errs samples=[${_sample_durs# }]"
}
# fixture_at <csv> <index> -> element (empty if csv empty / short)
fixture_at() {
    local csv="$1" idx="$2"
    [ -n "$csv" ] || return 0
    local -a parts
    IFS=, read -r -a parts <<<"$csv"
    printf '%s' "${parts[$idx]:-}" | tr -d ' '
}

# --- playback-outcome emission (playback-outcome-instrumentation-001, renamed
# for the LIVE branch by playback-outcome-real-cause-dual-emit-001) ----------
# Alongside the load-time record above, a materialise/get_sources/play flow
# ALSO emits exactly one synthetic per-attempt playback-outcome record: a
# success carries cause="success"; a failed flow emits its definitive cause,
# never a silently-dropped failure. `flow` here is the playback flow
# vocabulary the C# PhantomFlowMetrics.RecordPlaybackOutcome tags
# (materialise_then_play vs play_already_materialised), NOT the load-time flow
# label. This is a RIG ARTIFACT, not the real per-attempt series — see the
# metric-name note above the DRYRUN/LIVE split: the metric name defaults to
# the real series' name (`phantom_playback_outcome_total`, harmless in DRYRUN
# which has no server-side counterpart) but the LIVE call site below passes
# `phantom_loadtime_rig_outcome_total` explicitly so it is never conflated
# with the real per-attempt series that PhantomFlowMetrics.RecordPlaybackOutcome
# now dual-emits (OTLP + prometheus-net) from the live plugin.
PLAYBACK_FLOWS=(materialise_then_play play_already_materialised)
PLAYBACK_CAUSES=(success availability_abstain no_candidate magnet_dead_stale \
    gostream_register_fail gostream_cannot_fetch first_byte_timeout plugin_host_error)
_outcome_records=""
_outcome_metric_names=""
# emit_playback_outcome <flow> <item_type> <cause> [metric_name]
emit_playback_outcome() {
    local flow="$1" item_type="$2" cause="$3" metric="${4:-phantom_playback_outcome_total}"
    _outcome_records="${_outcome_records}${metric}{flow=\"$flow\",item_type=\"$item_type\",cause=\"$cause\"} 1
"
    case " $_outcome_metric_names " in
        *" $metric "*) ;;
        *) _outcome_metric_names="$_outcome_metric_names $metric" ;;
    esac
}

flush_records() {
    local header outcome_header metric
    header="$(cat <<'EOF'
# HELP phantom_loadtime_seconds Wall-clock duration of a phantom-library channel load-time flow, in seconds.
# TYPE phantom_loadtime_seconds gauge
# HELP phantom_loadtime_runs_total Number of runs of a flow in this measurement batch.
# TYPE phantom_loadtime_runs_total counter
# HELP phantom_loadtime_errors_total Number of runs of a flow that returned an error in this batch.
# TYPE phantom_loadtime_errors_total counter
# HELP phantom_loadtime_list_errors_total Erroring list_load/sort_change samples attributed to the failing stage (page_fetch|badge_states) and curl HTTP status (000 = transport/timeout).
# TYPE phantom_loadtime_list_errors_total counter
EOF
)"
    outcome_header=""
    for metric in $_outcome_metric_names; do
        case "$metric" in
            phantom_playback_outcome_total)
                outcome_header="${outcome_header}# HELP phantom_playback_outcome_total Definitive per-attempt phantom playback outcome, split by flow/item_type/cause.
# TYPE phantom_playback_outcome_total counter
"
                ;;
            phantom_loadtime_rig_outcome_total)
                outcome_header="${outcome_header}# HELP phantom_loadtime_rig_outcome_total Synthetic rig-derived (NOT real per-attempt) playback outcome classification from this LIVE loadtime rig run's curl exit codes, split by flow/item_type/cause. NOT phantom_playback_outcome_total.
# TYPE phantom_loadtime_rig_outcome_total counter
"
                ;;
        esac
    done
    # Assemble the exposition with an EXPLICIT newline between every segment so
    # no two segments ever concatenate onto one line, regardless of whether
    # $outcome_header / $_outcome_records is empty. Command substitution strips
    # $header's trailing newline (and $outcome_header carries its own trailing
    # newline per emitted TYPE line), so joining with printf '%s\n' segments —
    # skipping empty ones — is the only shape that stays Prometheus-text valid
    # for the empty, single-outcome-metric, and both-outcome-metric cases.
    _emit_exposition() {
        # $header always present; the record/outcome blobs already carry their
        # own trailing newlines, so strip only when appending to avoid blank
        # lines while still guaranteeing a separator after the header block.
        printf '%s\n' "$header"
        [ -n "$outcome_header" ] && printf '%s' "$outcome_header"
        [ -n "$_records" ] && printf '%s' "$_records"
        list_error_records
        browse_records
        [ -n "$_outcome_records" ] && printf '%s' "$_outcome_records"
    }
    _emit_exposition
    if [ -n "$OUT" ]; then
        _emit_exposition > "$OUT"
        log "wrote exposition to $OUT"
    fi
}

# ===========================================================================
# DRY RUN — deterministic synthetic fixture, no network. list_load/sort_change
# are GENUINELY TIMED (full-catalogue pagination simulation + real badge-batch
# fan-out + real DOM materialisation via 48-list-materialise-dom.mjs) rather
# than a hand-typed constant — this is the fidelity fix under test, and a
# hardcoded number would silently re-introduce the exact bug this task fixes.
# The other four flows (unaffected by this task) keep plausible fixed
# fixture durations, and (when asked) a forced materialise error so the
# failure path is provably recorded.
# ===========================================================================
if [ "$DRYRUN" = 1 ]; then
    [ -n "$COLOR" ] || COLOR="rig"
    log "DRYRUN synthetic load-time fixture (color=$COLOR); no cluster/network access"
    # deterministic fixture seconds for the flows this task does NOT touch.
    declare -A DUR_MOVIE=(
        [info_open]=0.140000
        [get_sources]=0.320000 [materialise]=4.500000 [play_materialised]=1.250000
    )
    declare -A DUR_EPISODE=(
        [info_open]=0.160000
        [get_sources]=0.350000 [materialise]=5.100000 [play_materialised]=1.400000
    )
    # no-op batch runner: DRYRUN has no network, so the badge-batch cost here
    # is the (real, timed) DOM-materialise pass only — LIVE mode below adds
    # the genuine POST round trips on top of the same shared helper.
    dryrun_batch_runner() { :; }
    force_mat_fail="${PHANTOM_LOADTIME_FORCE_MATERIALISE_FAIL:-0}"
    for it in movie episode; do
        if [ "$it" = movie ]; then catalogue="$DRYRUN_CATALOGUE_MOVIE"; else catalogue="$DRYRUN_CATALOGUE_EPISODE"; fi
        for flow in "${FLOWS[@]}"; do
          sample_reset
          for ((s = 0; s < SAMPLES; s++)); do
            errors=0
            case "$flow" in
                list_load)
                    start="$(now_s)"
                    badge_fanout_and_materialise "$catalogue" dryrun_batch_runner
                    dur="$(elapsed "$start")"
                    ;;
                sort_change)
                    # a sort change re-renders the same full (uncapped) list
                    # under a new order and re-resolves badges for it again —
                    # same full-catalogue + fan-out + materialise cost as
                    # list_load, timed independently (never copied/derived).
                    start="$(now_s)"
                    badge_fanout_and_materialise "$catalogue" dryrun_batch_runner
                    dur="$(elapsed "$start")"
                    ;;
                info_open)
                    if [ "$it" = movie ]; then dur="${DUR_MOVIE[$flow]}"; else dur="${DUR_EPISODE[$flow]}"; fi
                    # No live server in DRYRUN; log the CONSTRUCTED request URL
                    # (ttfb-rig-info-open-userid-fix) so the in-repo harness can
                    # assert a non-empty userId query param without a network call.
                    info_open_url="$API/Items/dryrun-\$id?userId=$USER_ID"
                    log "flow=info_open item_type=$it constructed_url=$info_open_url"
                    ;;
                *)
                    if [ "$it" = movie ]; then dur="${DUR_MOVIE[$flow]}"; else dur="${DUR_EPISODE[$flow]}"; fi
                    if [ "$flow" = materialise ] && [ "$force_mat_fail" = 1 ]; then
                        errors=1
                    fi
                    ;;
            esac
            fx="$(fixture_at "$SAMPLE_FIXTURE" "$s")"
            [ -z "$fx" ] || dur="$fx"
            fe="$(fixture_at "$SAMPLE_ERRORS_FIXTURE" "$s")"
            [ -z "$fe" ] || errors="$fe"
            sample_add "$dur" "$errors"
          done
          sample_emit "$flow" "$it"
        done
        # --- definitive per-attempt playback outcome, movie AND episode -------
        # Every playback flow records exactly one definitive cause. In DRYRUN the
        # already-materialised flow is a clean success; the materialise-then-play
        # flow is a success UNLESS a failure cause is forced (proving a failed
        # flow emits its definitive cause, never a silently-dropped success).
        emit_playback_outcome play_already_materialised "$it" success
        force_cause="${PHANTOM_LOADTIME_FORCE_PLAYBACK_FAIL_CAUSE:-}"
        if [ "$force_mat_fail" = 1 ] && [ -z "$force_cause" ]; then
            force_cause=gostream_register_fail
        fi
        if [ -n "$force_cause" ]; then
            emit_playback_outcome materialise_then_play "$it" "$force_cause"
        else
            emit_playback_outcome materialise_then_play "$it" success
        fi
    done
    flush_records
    exit 0
fi

# ===========================================================================
# LIVE — drive the real rig on :18096 and TIME each flow. Reuses the same
# endpoints exercised by tools/rig-scenarios/35 & 36 and the Stage-5 harness.
# ===========================================================================
[ -n "$COLOR" ] || COLOR="rig"
log "live load-time measurement against $API (color=$COLOR); standalone rig or resolved inactive Service, never prod"

api()      { curl -sS --fail --max-time "$REQUEST_TIMEOUT" -H "X-Emby-Token: $TOK" "$@"; }
json_post(){ curl -sS --fail --max-time "$REQUEST_TIMEOUT" -X POST -H "X-Emby-Token: $TOK" -H 'Content-Type: application/json' "$@"; }
hyphen()   { python3 - "$1" <<'PY'
import sys
s=sys.argv[1]; print(f'{s[:8]}-{s[8:12]}-{s[12:16]}-{s[16:20]}-{s[20:]}')
PY
}

# Install cleanup before creating scratch files or starting fallible discovery.
WORK_DIR=""
DISCOVERY_START="$(date +%s)"
DISCOVERY_DONE=0
evidence() {
    [ -n "${PHANTOM_LOADTIME_EVIDENCE_FILE:-}" ] || return 0
    python3 "$HERE/../ci/loadtime-evidence.py" "$1" "$PHANTOM_LOADTIME_EVIDENCE_FILE" "${@:2}"
}
cleanup() {
    local ec=$?
    if [ "$DISCOVERY_DONE" = 0 ]; then
        evidence stage discovery "$ec" "$DISCOVERY_START" || ec=1
    fi
    [ -z "$WORK_DIR" ] || rm -rf "$WORK_DIR"
    exit "$ec"
}
trap cleanup EXIT
WORK_DIR="$(mktemp -d)"

# Keep the body only in trap-cleaned scratch; status is independent of parsing.
# In particular curl 28 can still carry HTTP headers, so do not replace them.
discovery_fail() {
    evidence discovery-failure "$1" "$2" "$DISCOVERY_HTTP" || fail "cannot retain discovery failure"
    fail "discovery reason=$1 curl_exit=$2 http_status=$DISCOVERY_HTTP"
}
discovery_request() {
    local kind="$1" rc=0; shift
    DISCOVERY_HTTP="$("$@" -o "$WORK_DIR/discovery.json" -w '%{http_code}' 2>/dev/null)" || rc=$?
    DISCOVERY_HTTP="$(http_code_of "$DISCOVERY_HTTP")"
    [ "$rc" = 0 ] || discovery_fail "$kind-request-failed" "$rc"
    # Never follow auth redirects with the API token or retain Location/state.
    # A 3xx is curl success but not a Jellyfin discovery response.
    case "$DISCOVERY_HTTP" in 3??) discovery_fail "$kind-redirect-gate" 0 ;; esac
}

# Parse discovery only, never playback bodies. Reject malformed IDs rather than
# allowing null/containers/query delimiters to become successful timing targets.
discovery_id() {
    python3 -c '
import json, re, sys
expected, name, limit = sys.argv[1:]
try:
    data = json.load(sys.stdin)
    items = data if expected == "User" else data["Items"]
    if not isinstance(items, list) or (not items and not limit):
        raise ValueError()
    selected = items[:int(limit)] if limit else [next(i for i in items if i.get("Name") == name) if name else items[0]]
    ids = []
    for item in selected:
        if expected not in ("User", "Channel") and item.get("Type") != expected:
            raise ValueError()
        item_id = item["Id"]
        if not isinstance(item_id, str) or not re.fullmatch(r"[A-Za-z0-9-]{1,256}", item_id):
            raise ValueError()
        ids.append(item_id)
    if ids:
        print("\n".join(ids))
except (ValueError, KeyError, TypeError, AttributeError, StopIteration):
    sys.exit(1)
' "$1" "${2:-}" "${3:-}"
}

discovery_request user api "$API/Users"
USER_ID="$(discovery_id User < "$WORK_DIR/discovery.json")" || discovery_fail user-invalid-response 0
discovery_request channels api "$API/Channels?userId=$USER_ID"
CH_MOVIES="$(discovery_id Channel 'Phantom Movies' < "$WORK_DIR/discovery.json")" || discovery_fail channels-invalid-response 0
CH_SHOWS="$(discovery_id Channel 'Phantom Shows' < "$WORK_DIR/discovery.json")" || discovery_fail channels-invalid-response 0

# time_flow <flow> <item_type> <curl-cmd...>
# Runs the command, times it, and emits a record; a non-zero command marks the
# error but never aborts the batch (a flow error is DATA, not a harness fault).
# Sets the global LAST_FLOW_ERRORS to this flow's error marker so the caller can
# derive the definitive playback outcome for the materialise/play flows.
LAST_FLOW_ERRORS=0
LAST_LIST_TIMEOUT=0
time_flow() {
    local flow="$1" item_type="$2"; shift 2
    local start errors=0 dur s code rc
    sample_reset
    for ((s = 0; s < SAMPLES; s++)); do
        if engine_expired; then
            sample_add 0 1
            log "flow=$flow item_type=$item_type sample=$((s + 1)) skipped (engine budget spent)"
            continue
        fi
        start="$(now_s)"
        if code="$("$@" -o /dev/null -w '%{http_code}' 2>/dev/null)"; then rc=0; errors=0; else rc=$?; errors=1; fi
        dur="$(elapsed "$start")"
        sample_add "$dur" "$errors"
        if [ "$errors" = 1 ]; then
            [ "$rc" != 28 ] || code=000
            evidence failure "$flow" "$item_type" "$((s + 1))" "$id" "$rc" "$(http_code_of "$code")" request
        fi
    done
    sample_emit "$flow" "$item_type"
    if [ "$SAMPLE_ERRORS_TOTAL" -gt 0 ]; then LAST_FLOW_ERRORS=1; else LAST_FLOW_ERRORS=0; fi
}

# --- pick a movie + an episode to drive -------------------------------------
discovery_request movie api "$API/Channels/$CH_MOVIES/Items?Limit=1&Fields=ProviderIds&userId=$USER_ID"
MOVIE_ID="$(discovery_id Movie < "$WORK_DIR/discovery.json")" || discovery_fail movie-invalid-response 0
log "target type=Movie id=$MOVIE_ID"
evidence target Movie "$MOVIE_ID"
# Bounded, user-scoped traversal: at most 5 series x 5 seasons x 20 episodes.
# States is the existing badge contract, not a playback probe. Phantom means
# not known dead/stale, not guaranteed playable; actual playback stays measured.
discovery_request series api "$API/Channels/$CH_SHOWS/Items?Limit=5&userId=$USER_ID"
SERIES_IDS="$(discovery_id Series '' 5 < "$WORK_DIR/discovery.json")" || discovery_fail series-invalid-response 0
EPISODE_ID=""
while IFS= read -r SERIES_ID; do
    [ -n "$SERIES_ID" ] || continue
    log "target type=Series id=$SERIES_ID"
    evidence target Series "$SERIES_ID"
    discovery_request season api "$API/Channels/$CH_SHOWS/Items?Limit=5&userId=$USER_ID&FolderId=$SERIES_ID"
    SEASON_IDS="$(discovery_id Season '' 5 < "$WORK_DIR/discovery.json")" || discovery_fail season-invalid-response 0
    while IFS= read -r SEASON_ID; do
        [ -n "$SEASON_ID" ] || continue
        log "target type=Season id=$SEASON_ID"
        evidence target Season "$SEASON_ID"
        discovery_request episode api "$API/Channels/$CH_SHOWS/Items?Limit=20&userId=$USER_ID&FolderId=$SEASON_ID"
        EPISODE_IDS="$(discovery_id Episode '' 20 < "$WORK_DIR/discovery.json")" || discovery_fail episode-invalid-response 0
        [ -n "$EPISODE_IDS" ] || continue
        payload="$(printf '%s' "$EPISODE_IDS" | python3 -c 'import json,sys; print(json.dumps({"ids": sys.stdin.read().splitlines()}))')"
        discovery_request availability json_post -d "$payload" "$API/Plugins/PhantomLibrary/States"
        EPISODE_ID="$(python3 -c '
import json, sys
try:
    states = json.load(sys.stdin)
    if not isinstance(states, dict):
        raise ValueError()
    for item in sys.argv[1].splitlines():
        state = states.get(item)
        if state in ("Phantom", "Materialised"):
            print(item)
            break
        print("# episode discovery skipped id=" + item + " (not an eligible availability state)", file=sys.stderr)
except (ValueError, TypeError):
    sys.exit(1)
' "$EPISODE_IDS" < "$WORK_DIR/discovery.json")" || discovery_fail availability-invalid-response 0
        [ -z "$EPISODE_ID" ] || break 2
    done <<<"$SEASON_IDS"
done <<<"$SERIES_IDS"
if [ -z "$EPISODE_ID" ]; then
    evidence discovery-failure no-playable-episode 1
    fail "no-playable-episode within discovery bound (5 series x 5 seasons x 20 episodes)"
fi
log "target type=Episode id=$EPISODE_ID"
evidence target Episode "$EPISODE_ID"
evidence stage discovery 0 "$DISCOVERY_START"
DISCOVERY_DONE=1

# Root list/sort pages carry the SAME resolved userId as discovery on every
# page (incl. descending sort + pagination): an unscoped channel request returns
# latest-media results, not the interactive user catalogue. Series/season/episode
# navigation is still not timed.
# Playback flows still judge curl status, not MediaSources or stream-body validity.

# time_full_list_flow <flow> <item_type> <channel> <sort_qs>
# The fidelity fix: paginate the FULL uncapped item list (no Limit=50 cap),
# fan the badge-state lookup out in real BADGE_BATCH_LIMIT-sized POST batches
# against /Plugins/PhantomLibrary/States (exactly phantomBadges.js's own
# batching), then hand the total count to the DOM-materialise helper. The
# summed wall clock across fetch + fan-out + materialise is the flow's
# duration — full user-perceived load, not one capped round trip.
list_request_budget() {
    # Bash dynamic scope: deadline/request_budget belong to _full_list_sample.
    request_budget="$(python3 - "$deadline" "$REQUEST_TIMEOUT" <<'PY'
import sys, time
remaining = float(sys.argv[1]) - time.monotonic()
if remaining <= 0:
    sys.exit(1)
print(min(remaining, float(sys.argv[2])))
PY
)"
}
# prepare_badge_payloads <ids_file> <expected_count>
# ONE linear traversal of the sample's accumulated ids file: partitions the
# ordered ids into BADGE_BATCH_LIMIT-sized {"ids": [...]} request bodies
# (partial final batch included) and loads them, in order, into the caller's
# badge_payloads array (bash dynamic scope, like list_request_budget). The id
# count must equal the paginated item count: a page whose ids could not be
# extracted fails preparation visibly instead of shipping short/empty batches.
prepare_badge_payloads() {
    local ids_file="$1" expected="$2" out rc=0
    out="$(mktemp "$WORK_DIR/payloads.XXXXXX")"
    python3 - "$ids_file" "$expected" "$BADGE_BATCH_LIMIT" "$out" <<'PY' || rc=$?
import json, sys
ids_path, expected, limit, out_path = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
with open(ids_path) as fh:
    ids = [line.strip() for line in fh if line.strip()]
if len(ids) != expected:
    sys.exit(f"# badge payload preparation: {len(ids)} ids for {expected} items")
with open(out_path, "w") as fh:
    for off in range(0, len(ids), limit):
        fh.write(json.dumps({"ids": ids[off:off + limit]}) + "\n")
PY
    if [ "$rc" = 0 ]; then
        mapfile -t badge_payloads < "$out" || rc=$?
    fi
    rm -f "$out"
    if [ "$rc" = 0 ] && [ "${#badge_payloads[@]}" -ne $(((expected + BADGE_BATCH_LIMIT - 1) / BADGE_BATCH_LIMIT)) ]; then
        rc=1
    fi
    [ "$rc" = 0 ] || badge_payloads=()
    return "$rc"
}
_full_list_sample() {
    local flow="$1" item_type="$2" ch="$3" sort_qs="$4"
    local start errors=0 dur total=0 start_index=0 page=200
    # Attribution of a failed sample (ttfb-loadtime-list-error-stage-attribution):
    # the FIRST failing stage + its HTTP status (000 = transport/timeout).
    local fail_stage="" fail_code="" fail_rc=0
    local all_ids_file
    # Per-stage accounting (ttfb-loadtime-browse-stage-durations): durations
    # are space-separated per-request elapsed lists, summed once at the end.
    local ch_status=ok ch_durs="" pages=0 bd_status=unreached bd_durs="" batches=0 t0
    all_ids_file="$(mktemp "$WORK_DIR/ids.XXXXXX")"
    start="$(now_s)"
    local deadline request_budget
    deadline="$(python3 -c '
import sys, time
d = time.monotonic() + float(sys.argv[1])
if sys.argv[2]:
    d = min(d, float(sys.argv[2]))
print(d)' "$LIST_TIMEOUT" "$ENGINE_DEADLINE")"
    while :; do
        if ! list_request_budget; then
            errors=1; fail_stage=page_fetch; fail_code=000; fail_rc=28; ch_status=failed; break
        fi
        local page_json page_file
        page_file="$(mktemp "$WORK_DIR/page.XXXXXX")"
        local code
        t0="$(now_s)"; pages=$((pages + 1))
        if code="$(api --max-time "$request_budget" "$API/Channels/$ch/Items?Limit=$page&StartIndex=$start_index&userId=$USER_ID${sort_qs}" -o "$page_file" -w '%{http_code}' 2>/dev/null)"; then
            ch_durs="$ch_durs $(elapsed "$t0")"
        else
            fail_rc=$?
            ch_durs="$ch_durs $(elapsed "$t0")"; ch_status=failed
            errors=1; fail_stage=page_fetch; fail_code="$(http_code_of "$code")"
            [ "$fail_rc" != 28 ] || fail_code=000
            rm -f "$page_file"; break
        fi
        local got total_records
        # Parse each page ONCE (ttfb-loadtime-page-parse-residual): count,
        # TotalRecordCount and ids come from a single interpreter, not three.
        # Failure semantics match the old per-field calls: unparseable => 0/0
        # and no ids; a bad id list skips the ids but keeps the counts.
        local parsed
        parsed="$(python3 -c '
import json, sys
try:
    d = json.load(open(sys.argv[1]))
except Exception:
    print("0 0"); sys.exit(0)
def field(f):
    try: return str(f())
    except Exception: return "0"
print(field(lambda: len(d.get("Items", []))), field(lambda: d.get("TotalRecordCount", 0)))
try:
    ids = "\n".join(i["Id"] for i in d.get("Items", []))
except Exception:
    sys.exit(0)
with open(sys.argv[2], "a") as fh:
    fh.write(ids + "\n")
' "$page_file" "$all_ids_file" 2>/dev/null || echo "0 0")"
        read -r got total_records <<<"$parsed"
        rm -f "$page_file"
        total=$((total + got))
        start_index=$((start_index + page))
        if ! list_request_budget; then
            errors=1; fail_stage=page_fetch; fail_code=000; fail_rc=28; ch_status=failed; break
        fi
        if [ "$got" -eq 0 ] || [ "$start_index" -ge "$total_records" ]; then break; fi
    done
    # Badge payload preparation (ttfb-loadtime-badge-payload-preparation): the
    # accumulated ids file is traversed ONCE per successful nonempty sample and
    # partitioned into the ordered BADGE_BATCH_LIMIT-sized request bodies
    # (partial final batch included), which the runner then sends serially.
    # Previously every batch relaunched python3 and re-read the WHOLE file to
    # slice one chunk (O(N*batches)). Preparation sits between budget checks,
    # so its wall time is charged to this sample's list/engine deadline.
    local -a badge_payloads=()
    live_batch_runner() {
        local off="$1" lim="$2"
        local idx=$((off / lim))
        # The fan-out walks exactly the prepared partition; anything else is an
        # engine defect, never an invented (empty) payload.
        if [ $((idx * lim)) -ne "$off" ] || [ "$idx" -ge "${#badge_payloads[@]}" ]; then
            log "flow=$flow item_type=$item_type badge batch offset=$off has no prepared payload"
            return 1
        fi
        local bcode
        if ! list_request_budget; then
            errors=1; fail_stage=badge_states; fail_code=000; fail_rc=28; bd_status=failed; return 1
        fi
        t0="$(now_s)"; batches=$((batches + 1))
        if bcode="$(json_post --max-time "$request_budget" -d "${badge_payloads[$idx]}" -o /dev/null -w '%{http_code}' "$API/Plugins/PhantomLibrary/States" 2>/dev/null)"; then
            bd_durs="$bd_durs $(elapsed "$t0")"
        else
            local rc=$?
            bd_durs="$bd_durs $(elapsed "$t0")"; bd_status=failed
            if [ "$errors" -eq 0 ]; then
                fail_rc="$rc"
                fail_stage=badge_states; fail_code="$(http_code_of "$bcode")"
                [ "$rc" != 28 ] || fail_code=000
            fi
            errors=1
            return 1
        fi
    }
    LAST_DOM_S=""; LAST_DOM_STATUS=unreached
    if [ "$errors" = 0 ] && [ "$total" -gt 0 ]; then
        local prep_rc=0
        prepare_badge_payloads "$all_ids_file" "$total" || prep_rc=$?
        if [ "$prep_rc" != 0 ]; then
            # Visible preparation failure: the badge stage failed before any
            # request (batches=0, zero request time); nothing is sent and the
            # DOM tail stays unreached. Not a timeout, so no fail-fast skip.
            errors=1; fail_stage=badge_states; fail_code=000; fail_rc="$prep_rc"; bd_status=failed
            log "flow=$flow item_type=$item_type badge payload preparation failed rc=$prep_rc"
        fi
    fi
    if [ "$errors" = 0 ]; then
        # Zero items => no badge request is made: explicit skip, not a zero.
        if [ "$total" -gt 0 ]; then bd_status=ok; else bd_status=skipped; fi
        if badge_fanout_and_materialise "$total" live_batch_runner; then
            if ! list_request_budget; then
                errors=1; fail_stage=badge_states; fail_code=000; fail_rc=28
            fi
        else
            local rc=$?
            # The DOM tail shares the badge-stage budget/attribution vocabulary.
            if [ "$errors" = 0 ]; then
                errors=1; fail_stage=badge_states; fail_code=000; fail_rc="$rc"
                if [ "$rc" = 124 ] || [ "$rc" = 137 ]; then fail_rc=28; fi
            fi
        fi
    fi
    rm -f "$all_ids_file"
    badge_payloads=()
    dur="$(elapsed "$start")"
    sample_add "$dur" "$errors"
    log "flow=$flow item_type=$item_type sample_s=$dur errors=$errors items=$total"
    browse_account "$flow" "$item_type" "$(browse_scope "$item_type")" "$((s + 1))" \
        "$([ "$errors" = 0 ] && echo success || echo failed)" "$dur" \
        "$ch_status" "$(sum_durs $ch_durs)" "$pages" \
        "$bd_status" "$( [ "$bd_status" = ok ] || [ "$bd_status" = failed ] && sum_durs $bd_durs)" "$batches" \
        "$LAST_DOM_STATUS" "$LAST_DOM_S"
    if [ "$errors" -eq 1 ]; then
        list_error_add "$flow" "$item_type" "$fail_stage" "$fail_code"
        [ "$fail_rc" != 28 ] || LAST_LIST_TIMEOUT=1
        evidence failure "$flow" "$item_type" "$((s + 1))" "$ch" "$fail_rc" "$fail_code" "$fail_stage"
        log "flow=$flow item_type=$item_type list_error stage=$fail_stage http_code=$fail_code"
    fi
}
# A list sample that exhausted its budget (page_fetch/badge_states http 000)
# proves the remaining samples of that flow would burn the same budget again,
# so they are recorded as erroring not-run samples (fail fast) rather than
# re-attempted: 3 samples x 4 list flows x LIST_TIMEOUT would otherwise exceed
# the engine's wall budget and lose the whole batch.
sum_durs() { python3 -c 'import sys; print(f"{sum(float(x) for x in sys.argv[1:]):.6f}")' "$@"; }
browse_scope() { if [ "$1" = movie ]; then echo movies_root; else echo shows_root; fi; }
browse_skip() {
    local stage
    for stage in channel_items badge_states dom_materialise residual total; do
        browse_row "$1 $2 $(browse_scope "$2") failed $stage skipped -"
    done
    evidence browse-sample "$1" "$2" "$(browse_scope "$2")" "$3" skipped - skipped - 0 skipped - 0 skipped - -
}
time_full_list_flow() {
    local s timed_out=0
    sample_reset
    for ((s = 0; s < SAMPLES; s++)); do
        if [ "$timed_out" = 1 ] || engine_expired; then
            browse_skip "$1" "$2" "$((s + 1))"
            sample_add 0 1
            log "flow=$1 item_type=$2 sample=$((s + 1)) skipped (prior sample timed out or engine budget spent)"
            continue
        fi
        LAST_LIST_TIMEOUT=0
        _full_list_sample "$@"
        [ "$LAST_LIST_TIMEOUT" = 0 ] || timed_out=1
    done
    sample_emit "$1" "$2"
}

# --- the six flows, movie + episode -----------------------------------------
for spec in "movie:$CH_MOVIES:$MOVIE_ID" "episode:$CH_SHOWS:$EPISODE_ID"; do
    IFS=: read -r it ch id <<<"$spec"
    time_full_list_flow list_load   "$it" "$ch" ""
    time_full_list_flow sort_change "$it" "$ch" "&SortBy=SortName&SortOrder=Descending"
    log "flow=info_open item_type=$it constructed_url=$API/Items/$id?userId=$USER_ID"
    time_flow info_open        "$it" api "$API/Items/$id?userId=$USER_ID"
    time_flow get_sources      "$it" api "$API/Items/$id/PlaybackInfo"
    gid="$(hyphen "$id")"
    time_flow materialise      "$it" json_post -d '{"AutoOpenLiveStream":true}' "$API/Items/$gid/PlaybackInfo?AutoOpenLiveStream=true"
    mat_errors="$LAST_FLOW_ERRORS"
    time_flow play_materialised "$it" curl -sS --fail -L --max-time 30 -H "X-Emby-Token: $TOK" -H 'Range: bytes=0-4095' -o /dev/null "$API/Videos/$gid/stream.mkv?static=true"
    play_errors="$LAST_FLOW_ERRORS"

    # --- synthetic rig-derived playback outcome (movie AND episode) ----------
    # This driver exercises a fresh materialise-then-play attempt but ONLY ever
    # inspects its own curl exit codes -- it never calls the real per-attempt
    # classification (ClassifyMaterialiseFailure / PhantomFlowMetrics.
    # RecordPlaybackOutcome), so it can only produce a coarse two-cause
    # approximation, never the real availability_abstain/no_candidate/
    # magnet_dead_stale/first_byte_timeout/plugin_host_error causes. Emitted
    # under the DISTINCT `phantom_loadtime_rig_outcome_total` metric name
    # (playback-outcome-real-cause-dual-emit-001) so it is never mistaken for
    # the real `phantom_playback_outcome_total` series the live plugin now
    # dual-emits (OTLP + prometheus-net) from the real call site.
    if [ "$mat_errors" = 1 ]; then
        emit_playback_outcome materialise_then_play "$it" gostream_register_fail phantom_loadtime_rig_outcome_total
    elif [ "$play_errors" = 1 ]; then
        emit_playback_outcome materialise_then_play "$it" gostream_cannot_fetch phantom_loadtime_rig_outcome_total
    else
        emit_playback_outcome materialise_then_play "$it" success phantom_loadtime_rig_outcome_total
    fi
done

flush_records
log "load-time measurement batch complete"
