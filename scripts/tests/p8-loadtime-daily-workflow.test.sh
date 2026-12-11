#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# scripts/tests/p8-loadtime-daily-workflow.test.sh
#
# In-repo regression harness for .gitea/workflows/phantom-loadtime-daily.yaml
# and tools/ci/loadtime-daily-run.sh (ROI Priority 8, item 3 — the daily
# schedule job), mirroring in-cluster-acceptance-rig.test.sh's shape.
#
# Guards against the workflow/script silently rotting:
#   - the workflow file exists and PARSES as valid YAML.
#   - it fires on a `schedule:` cron trigger (a DAILY cadence, not just
#     workflow_dispatch) AND runs on the SELF-HOSTED Gitea Actions runner,
#     never `ubuntu-latest`.
#   - it declares `container:` with a pinned, CONCRETE .NET SDK image tag.
#   - it delegates to the SHARED tools/ci/loadtime-daily-run.sh rather than a
#     hand-rolled copy of the steps.
#   - it sources every host/token/endpoint from secrets/vars — never a baked
#     infra identifier in the tracked YAML.
#   - the shared script itself: valid bash syntax; refuses when the dev host
#     equals the prod host (prod-safety guard); resolves color from the live
#     Ingress rather than a hardcoded name; measures the DEPLOYED stack over
#     the resolved inactive Service (never a standalone rig or prod baked as
#     the daily target); delegates to the P8/1 measurement engine, the P8/2
#     Pushgateway emitter, and the P8/5 ratcheting regression guard rather
#     than reimplementing any of them; performs mandatory build/test process
#     cleanup via a trap; and a toolchain-agnostic DRY RUN
#     (PHANTOM_CI_DRYRUN=1) exits 0 with no cluster/network access and never
#     mutates the real thresholds registry from a synthetic fixture.
#
# This test does NOT need kubectl, cluster access, or a running rig — it
# needs bash, python3 + PyYAML, dotnet, and Helm. Missing tools are failures.
# Exit 0 = all assertions passed; non-zero on the first failure.
# ---------------------------------------------------------------------------

set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
WORKFLOW="$REPO_ROOT/.gitea/workflows/phantom-loadtime-daily.yaml"
DAILY_SCRIPT="$REPO_ROOT/tools/ci/loadtime-daily-run.sh"
ENGINE="$REPO_ROOT/tools/rig-scenarios/47-loadtime-flows.sh"
PUSH_SCRIPT="$REPO_ROOT/scripts/phantom-loadtime-push.sh"
GUARD_SCRIPT="$REPO_ROOT/tools/perf/loadtime-guard.sh"
THRESHOLDS="$REPO_ROOT/tools/perf/loadtime-thresholds.json"

pass_count=0
fail_count=0

ok()   { printf '  \033[32mPASS\033[0m %s\n' "$*"; pass_count=$((pass_count+1)); }
bad()  { printf '  \033[31mFAIL\033[0m %s\n' "$*"; fail_count=$((fail_count+1)); }
head_() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fatal() { printf '\033[31mFATAL: %s\033[0m\n' "$*" >&2; exit 2; }

assert_stage_payloads() {
    python3 - "$1" "$2" "${3:-dry}" <<'PY'
import re
import sys

with open(sys.argv[1]) as f:
    output = f.read()
if sys.argv[3] == 'live':
    payloads = re.findall(
        r'^PUT \S+/metrics/job/phantom-loadtime-daily-run\n'
        r'((?:phantom_loadtime_.*\n)+)--', output, re.MULTILINE)
else:
    payloads = re.findall(
        r'^    \[stage-metric dry-run\] PUT \S+/metrics/job/phantom-loadtime-daily-run\n'
        r'((?:    phantom_loadtime_.*\n)+)', output, re.MULTILINE)
assert len(payloads) == 3, f"expected three stage PUTs, got {len(payloads)}"
run_start = None
for index in (2, 1, 0):
    payload = payloads[index]
    lines = [line for line in payload.splitlines() if 'phantom_loadtime_daily_' in line]
    samples = dict(line.strip().split() for line in lines)
    stages = ('measure', 'push', 'guard')[:index + 1]
    expected = {'phantom_loadtime_daily_run_start_timestamp_seconds'}
    for stage in stages:
        for metric in ('exit_code', 'seconds'):
            key = f'phantom_loadtime_daily_stage_{metric}{{stage="{stage}"}}'
            expected.add(key)
            assert key in samples, f"PUT {index + 1} lost {key}"
            value = int(samples[key])
            if metric == 'seconds':
                assert value >= 0, f"negative duration: {key}"
            else:
                allowed = {int(v) for v in sys.argv[2].split(',')} if stage == 'guard' else {0}
                assert value in allowed, f"unexpected exit code: {key} {value}"
    assert set(samples) == expected, f"PUT {index + 1} has missing or unexpected samples"
    assert len(lines) == len(expected), "duplicate samples"
    if index < 2 or sys.argv[2] == '2':
        assert 'phantom_loadtime_guard_' not in payload, 'breaches emitted without a valid guard result'
    timestamp = int(samples['phantom_loadtime_daily_run_start_timestamp_seconds'])
    assert timestamp > 0, "run start must be an epoch timestamp"
    if run_start is None:
        run_start = timestamp
    assert timestamp == run_start, "run start changed between stage PUTs"
PY
}

assert_breach_payload() {
    python3 - "$1" "$2" "$3" "${4:-dry}" <<'PY'
import re, sys
output = open(sys.argv[1]).read()
if sys.argv[4] == 'live':
    payloads = re.findall(r'^PUT \S+/metrics/job/phantom-loadtime-daily-run\n'
                          r'((?:phantom_loadtime_.*\n)+)--', output, re.M)
else:
    payloads = re.findall(
        r'^    \[stage-metric dry-run\] PUT \S+/metrics/job/phantom-loadtime-daily-run\n'
        r'((?:    phantom_loadtime_.*\n)+)', output, re.M)
assert len(payloads) == 3, 'expected three retained-group PUTs'
# Model Pushgateway PUT replacement, including a previous run's stale breach.
retained = {'phantom_loadtime_guard_breach{flow="list_load",item_type="movie"}': '1'}
for payload in payloads:
    lines = payload.splitlines()
    retained = dict(line.strip().split() for line in lines)
    assert len(retained) == len(lines), 'duplicate samples'
actual = {k: float(v) for k, v in retained.items() if k.startswith('phantom_loadtime_guard_')}
expected = {}
if sys.argv[3] == 'A-breach':
    labels = f'{{flow="list_load",item_type="{sys.argv[2]}"}}'
    expected = {'phantom_loadtime_guard_breach' + labels: 1,
                'phantom_loadtime_guard_observed_seconds' + labels: 2,
                'phantom_loadtime_guard_ceiling_seconds' + labels: 1}
assert actual == expected, (actual, expected)
assert int(retained['phantom_loadtime_daily_stage_exit_code{stage="guard"}']) == (3 if expected else 0)
PY
}

[[ -f "$WORKFLOW" ]]      || fatal "workflow not found: $WORKFLOW"
[[ -f "$DAILY_SCRIPT" ]]  || fatal "shared daily script not found: $DAILY_SCRIPT"
[[ -x "$DAILY_SCRIPT" ]]  || fatal "shared daily script not executable: $DAILY_SCRIPT"
[[ -f "$ENGINE" ]]        || fatal "measurement engine not found: $ENGINE"
[[ -f "$PUSH_SCRIPT" ]]   || fatal "push emitter not found: $PUSH_SCRIPT"
[[ -f "$GUARD_SCRIPT" ]]  || fatal "regression guard not found: $GUARD_SCRIPT"
[[ -f "$THRESHOLDS" ]]    || fatal "thresholds registry not found: $THRESHOLDS"

head_ "required integration dependencies (no silent skips)"
for tool in python3 dotnet helm git; do
    command -v "$tool" >/dev/null 2>&1 || fatal "$tool is required for daily workflow integration coverage"
done
python3 -c 'import yaml' || fatal "PyYAML is required; structural grep is not YAML validation"

head_ "OIDC gate: real HTTP redirect and resolved Service measurement"
if python3 "$HERE/loadtime-oidc-path.test.py"; then
    ok "LIVE daily Service path bypasses interactive gate for both item types"
else
    bad "LIVE daily OIDC measurement path"
fi
if python3 "$HERE/loadtime-daily-verify.test.py"; then
    ok "post-merge receipt rejects stale, mismatched and empty measurement evidence"
else
    bad "post-merge measurement receipt"
fi

head_ "YAML parse"
if python3 - "$WORKFLOW" <<'PY'
import sys
import yaml
with open(sys.argv[1]) as f:
    try:
        yaml.safe_load(f)
    except Exception as e:
        print(f"YAML parse error: {e}", file=sys.stderr)
        sys.exit(1)
sys.exit(0)
PY
then
    ok "$WORKFLOW parses as valid YAML (PyYAML)"
else
    bad "$WORKFLOW is not valid YAML"
fi

head_ "fires on a DAILY schedule (cron), not just workflow_dispatch"
if grep -qE '^\s*schedule:\s*$' "$WORKFLOW" && grep -qE "^\s*-\s*cron:\s*'.+'" "$WORKFLOW"; then
    ok "workflow declares an 'on: schedule:' cron trigger"
else
    bad "workflow is missing a scheduled cron trigger"
fi
if grep -qE '^\s*workflow_dispatch:\s*$' "$WORKFLOW"; then
    ok "workflow also allows a manual workflow_dispatch trigger"
else
    bad "workflow does not allow workflow_dispatch (manual re-run)"
fi

head_ "self-hosted runner via k8s (not the ubuntu-latest alias)"
if grep -qE '^\s*runs-on:\s*\[k8s\]\s*$' "$WORKFLOW"; then
    ok "workflow declares runs-on: [k8s]"
else
    bad "workflow does not select the Gitea Actions runner's k8s label"
fi
if grep -qE '^\s*runs-on:\s*ubuntu-latest\s*$' "$WORKFLOW"; then
    bad "workflow declares runs-on: ubuntu-latest (must be the self-hosted runner)"
else
    ok "workflow does not fall back to ubuntu-latest"
fi

head_ "not gated on a Zuul/Nodepool node label"
if grep -qiE '^\s*nodeset:' "$WORKFLOW"; then
    bad "workflow references a Zuul-style nodeset: (Nodepool is retired for this tenant)"
else
    ok "workflow carries no Zuul/Nodepool nodeset: indirection"
fi

head_ "containerized (pinned toolchain, not host-tool dependence)"
if grep -qE '^\s*container:\s*$' "$WORKFLOW"; then
    ok "workflow declares a container: block"
else
    bad "workflow does not declare container: (would depend on host-installed tools)"
fi

head_ "pinned, concrete SDK image tag"
IMAGE_LINE="$(grep -E '^\s*image:\s*mcr\.microsoft\.com/dotnet/sdk:' "$WORKFLOW" || true)"
if [ -z "$IMAGE_LINE" ]; then
    bad "no mcr.microsoft.com/dotnet/sdk image: line found"
else
    TAG="$(printf '%s' "$IMAGE_LINE" | sed -n 's/.*dotnet\/sdk:\([^[:space:]]*\).*/\1/p')"
    if [ -z "$TAG" ] || [ "$TAG" = "latest" ]; then
        bad "SDK image tag is missing or floating 'latest': '$TAG'"
    elif printf '%s' "$TAG" | grep -qE '^[0-9]+\.[0-9]+$'; then
        bad "SDK image tag '$TAG' is a floating major.minor tag, not a concrete pin"
    else
        ok "SDK image pinned to concrete tag: $TAG"
    fi
fi

head_ "kubeconfig sourced from a provisioned secret (never an inline/plaintext cluster identifier)"
if grep -qE 'secrets\.PHANTOM_INCLUSTER_KUBECONFIG_B64' "$WORKFLOW"; then
    ok "workflow sources the kubeconfig from secrets.PHANTOM_INCLUSTER_KUBECONFIG_B64"
else
    bad "workflow does not source a kubeconfig secret"
fi

head_ "every host/token/endpoint sourced from secrets/vars (never a baked infra identifier)"
if grep -qE 'vars\.PHANTOM_INCLUSTER_DEV_HOST' "$WORKFLOW" \
    && grep -qE 'secrets\.PHANTOM_INCLUSTER_ADMIN_TOKEN' "$WORKFLOW" \
    && grep -qE 'vars\.PHANTOM_PUSHGATEWAY_URL' "$WORKFLOW"; then
    ok "workflow sources dev host / admin token / Pushgateway URL from secrets/vars"
else
    bad "workflow is missing a secrets/vars source for dev host / admin token / Pushgateway URL"
fi
if grep -qE '(https?://)?[a-zA-Z0-9.-]+\.(polyfam\.studio|spencerharmon\.com)' "$WORKFLOW"; then
    bad "workflow bakes a real site-specific hostname (infra-identifier rule violation)"
else
    ok "workflow does not bake a real site-specific hostname"
fi

head_ "delegates to the shared tools/ci/loadtime-daily-run.sh (no drift, no hand-rolled steps)"
if grep -qE 'tools/ci/loadtime-daily-run\.sh' "$WORKFLOW"; then
    ok "workflow invokes tools/ci/loadtime-daily-run.sh"
else
    bad "workflow does not invoke the shared tools/ci/loadtime-daily-run.sh"
fi

head_ "shared script: valid bash syntax"
if bash -n "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT passes bash -n syntax check"
else
    bad "$DAILY_SCRIPT has a bash syntax error"
fi

head_ "shared script: prod-safety guard (refuses dev-host == prod-host)"
if grep -qE 'DEV_HOST.*=.*PROD_HOST' "$DAILY_SCRIPT" && grep -q 'refusing to measure' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT refuses when the dev host equals the prod host"
else
    bad "$DAILY_SCRIPT is missing an explicit dev==prod host refusal"
fi

head_ "shared script: resolves color LIVE from the Ingress (never hardcoded)"
if grep -q 'resolve_color' "$DAILY_SCRIPT" && grep -q 'get ingress' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT resolves the dev color from the live Ingress"
else
    bad "$DAILY_SCRIPT does not resolve color from the live Ingress"
fi

head_ "shared script: measures the resolved DEPLOYED Service, not the interactive gate"
if grep -qF 'API="http://phantom-library-$COLOR.$NAMESPACE.svc"' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT targets the resolved color Service"
else
    bad "$DAILY_SCRIPT does not target the resolved color Service"
fi
if grep -vE '^\s*#' "$DAILY_SCRIPT" | grep -qE ':18096|:8096'; then
    bad "$DAILY_SCRIPT bakes a rig/prod port reference outside comments — the daily job must never target a standalone rig instance"
else
    ok "$DAILY_SCRIPT does not bake a :18096/:8096 port reference outside comments"
fi

head_ "shared script: reuses the P8/1 measurement engine, P8/2 emitter, P8/5 guard (never reimplements them)"
if grep -q 'rig-scenarios/47-loadtime-flows.sh' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT invokes the shared measurement engine (47-loadtime-flows.sh)"
else
    bad "$DAILY_SCRIPT does not invoke the shared measurement engine"
fi
if grep -q 'phantom-loadtime-push.sh' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT invokes the shared Pushgateway emitter (phantom-loadtime-push.sh)"
else
    bad "$DAILY_SCRIPT does not invoke the shared Pushgateway emitter"
fi
if grep -q 'loadtime-guard.sh' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT invokes the shared ratcheting regression guard (loadtime-guard.sh)"
else
    bad "$DAILY_SCRIPT does not invoke the shared ratcheting regression guard"
fi

head_ "shared script: never --apply's the real thresholds registry from a dry-run synthetic fixture"
if grep -qE 'guard_args=\(--color "\$COLOR" --no-file\)' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT routes the dry-run guard call through --no-file (detect-only)"
else
    bad "$DAILY_SCRIPT does not guarantee --no-file on a dry-run guard call"
fi

head_ "shared script: mandatory build/test process cleanup trap"
if grep -q 'lib-cleanup.sh' "$DAILY_SCRIPT" && grep -q 'phantom_ci_cleanup_dotnet' "$DAILY_SCRIPT" \
    && grep -qE 'trap teardown EXIT' "$DAILY_SCRIPT" \
    && grep -q "trap 'exit 130' INT" "$DAILY_SCRIPT" \
    && grep -q "trap 'exit 143' TERM" "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT sources tools/ci/lib-cleanup.sh and traps EXIT/INT/TERM"
else
    bad "$DAILY_SCRIPT is missing the mandatory build/test process cleanup trap"
fi

head_ "toolchain-agnostic dry run of the shared daily script"
initial_evidence="$(mktemp -d -t p8-daily-evidence.XXXXXX)"
before_thresholds_sha="$(sha256sum "$THRESHOLDS" | awk '{print $1}')"
if PHANTOM_LOADTIME_EVIDENCE_DIR="$initial_evidence" PHANTOM_CI_DRYRUN=1 PHANTOM_CI_PKILL=0 PHANTOM_REPO_ROOT="$REPO_ROOT" bash "$DAILY_SCRIPT" \
    >/tmp/p8-loadtime-daily-dryrun.$$.log 2>&1; then
    ok "PHANTOM_CI_DRYRUN=1 tools/ci/loadtime-daily-run.sh exits 0"
else
    bad "dry run of tools/ci/loadtime-daily-run.sh failed; see /tmp/p8-loadtime-daily-dryrun.$$.log"
    sed 's/^/    /' /tmp/p8-loadtime-daily-dryrun.$$.log >&2 || true
fi
after_thresholds_sha="$(sha256sum "$THRESHOLDS" | awk '{print $1}')"
if [ "$before_thresholds_sha" = "$after_thresholds_sha" ]; then
    ok "dry run left tools/perf/loadtime-thresholds.json byte-identical (no synthetic-fixture contamination)"
else
    bad "dry run MUTATED tools/perf/loadtime-thresholds.json — a dry-run synthetic fixture must never seed/tighten the real thresholds registry"
fi
if assert_stage_payloads "/tmp/p8-loadtime-daily-dryrun.$$.log" "0,3"; then
    ok "dry-run PUTs retain all completed stages and one stable run-start timestamp"
else
    bad "dry-run PUTs lost stage outcomes or run-start timestamp"
fi
rm -f "/tmp/p8-loadtime-daily-dryrun.$$.log"

head_ "shared script: pushes a durable per-stage outcome metric (ttfb-loadtime-daily-stage-outcome-metric)"
if grep -q 'record_stage' "$DAILY_SCRIPT" && grep -q 'record_stage measure' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT records a stage-outcome push call site for stage=measure"
else
    bad "$DAILY_SCRIPT is missing a stage-outcome push call site for stage=measure"
fi
if grep -q 'record_stage push' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT records a stage-outcome push call site for stage=push"
else
    bad "$DAILY_SCRIPT is missing a stage-outcome push call site for stage=push"
fi
if grep -q 'record_stage guard' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT records a stage-outcome push call site for stage=guard"
else
    bad "$DAILY_SCRIPT is missing a stage-outcome push call site for stage=guard"
fi
if grep -qE 'phantom_loadtime_daily_stage_exit_code\{stage=' "$DAILY_SCRIPT" \
    && grep -qE 'phantom_loadtime_daily_stage_seconds\{stage=' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT emits phantom_loadtime_daily_stage_exit_code/seconds{stage=...}"
else
    bad "$DAILY_SCRIPT does not emit the stage-outcome metric families"
fi
if grep -qE 'job/\$\{?STAGE_PUSH_JOB\}?' "$DAILY_SCRIPT" \
    && grep -qE 'STAGE_PUSH_JOB="phantom-loadtime-daily-run"' "$DAILY_SCRIPT"; then
    ok "$DAILY_SCRIPT pushes the stage-outcome metric under a DISTINCT job=phantom-loadtime-daily-run group"
else
    bad "$DAILY_SCRIPT does not push the stage-outcome metric under its own distinct job group"
fi

head_ "shared script: a forced stage=guard failure pushes its outcome BEFORE the wrapper's own non-zero exit (no live cluster needed)"
rc=0
PHANTOM_LOADTIME_EVIDENCE_DIR="$initial_evidence" PHANTOM_CI_DRYRUN=1 PHANTOM_CI_PKILL=0 PHANTOM_REPO_ROOT="$REPO_ROOT" PHANTOM_CI_FORCE_GUARD_FAIL=1 \
    bash "$DAILY_SCRIPT" >/tmp/p8-loadtime-daily-guardfail.$$.log 2>&1 || rc=$?
if [ "$rc" = 0 ]; then
    bad "daily script did NOT fail when PHANTOM_CI_FORCE_GUARD_FAIL=1 forced a stage=guard failure"
else
    if grep -qE 'stage-metric dry-run.*job/phantom-loadtime-daily-run' /tmp/p8-loadtime-daily-guardfail.$$.log \
        && grep -A2 'stage="guard"' /tmp/p8-loadtime-daily-guardfail.$$.log | grep -qE 'phantom_loadtime_daily_stage_exit_code\{stage="guard"\} [1-9][0-9]*'; then
        ok "daily script pushed a non-zero stage=\"guard\" exit-code outcome before its own non-zero exit ($rc)"
    else
        bad "daily script exited non-zero ($rc) but did not push a non-zero stage=\"guard\" outcome metric first"
    fi
fi
if assert_stage_payloads "/tmp/p8-loadtime-daily-guardfail.$$.log" "2"; then
    ok "forced guard failure retains measure+push successes and guard exit=2 in the final PUT"
else
    bad "forced guard failure lost earlier stages or failed guard outcome in the final PUT"
fi
rm -f "/tmp/p8-loadtime-daily-guardfail.$$.log"

head_ "prod-safety self-test: dry run REFUSES when dev host equals prod host"
if PHANTOM_LOADTIME_EVIDENCE_DIR="$initial_evidence" PHANTOM_CI_DRYRUN=1 PHANTOM_CI_PKILL=0 PHANTOM_REPO_ROOT="$REPO_ROOT" \
    PHANTOM_INCLUSTER_DEV_HOST=example.com PHANTOM_INCLUSTER_PROD_HOST=example.com \
    bash "$DAILY_SCRIPT" >/tmp/p8-loadtime-daily-guard.$$.log 2>&1; then
    bad "daily script did NOT refuse when dev host equals prod host (prod-safety guard broken)"
else
    if grep -q 'refusing to measure' /tmp/p8-loadtime-daily-guard.$$.log; then
        ok "daily script refuses when dev host equals prod host"
    else
        bad "daily script exited non-zero but not via the expected prod-safety refusal"
    fi
fi
rm -f "/tmp/p8-loadtime-daily-guard.$$.log"
rm -rf "$initial_evidence"

# ---------------------------------------------------------------------------
# same-batch behavioral integration (ttfb-loadtime-daily-same-batch-guard)
#
# Executes the REAL wrapper, guard, converter and ratchet (dotnet) inside a
# scratch repo root whose only substitutions are: a COUNTING engine fixture
# that returns batch A on call 1 and batch B on call 2 (opposite threshold
# outcomes), scratch thresholds, and fake kubectl/curl/beehive on PATH that
# record what was resolved/pushed/filed. Required — never silently skipped.
# ---------------------------------------------------------------------------
head_ "same-batch: daily wrapper guards the exact batch it pushed (real guard + converter + ratchet)"
SB="$(mktemp -d -t p8-same-batch.XXXXXX)"
trap 'chmod -R u+rwX "$SB"; rm -rf "$SB"' EXIT
sb_root="$SB/root"; sb_bin="$SB/bin"
mkdir -p "$sb_root/tools/ci" "$sb_root/tools/perf" "$sb_root/tools/rig-scenarios" "$sb_root/scripts" "$sb_bin"
ln -s "$DAILY_SCRIPT" "$sb_root/tools/ci/loadtime-daily-run.sh"
ln -s "$REPO_ROOT/tools/ci/lib-cleanup.sh" "$sb_root/tools/ci/lib-cleanup.sh"
if [ -f "$REPO_ROOT/tools/ci/loadtime-daily-state.py" ]; then
    cp "$REPO_ROOT/tools/ci/loadtime-daily-state.py" "$sb_root/tools/ci/"
else
    bad "durable state helper tools/ci/loadtime-daily-state.py is missing"
fi
if [ -f "$REPO_ROOT/tools/ci/loadtime-evidence.py" ]; then
    cp "$REPO_ROOT/tools/ci/loadtime-evidence.py" "$sb_root/tools/ci/"
else
    bad "retained evidence helper tools/ci/loadtime-evidence.py is missing"
fi
ln -s "$GUARD_SCRIPT" "$sb_root/tools/perf/loadtime-guard.sh"
ln -s "$REPO_ROOT/tools/perf/loadtime-expo-to-measurements.py" "$sb_root/tools/perf/loadtime-expo-to-measurements.py"
# Real ratchet sources, copied (not symlinked) so its bin/obj build in scratch
# and never alias the repo's own build outputs through a symlinked path.
mkdir -p "$sb_root/tools/perf/ratchet-guard"
cp "$REPO_ROOT"/tools/perf/ratchet-guard/*.cs "$REPO_ROOT"/tools/perf/ratchet-guard/*.csproj "$sb_root/tools/perf/ratchet-guard/"
ln -s "$PUSH_SCRIPT" "$sb_root/scripts/phantom-loadtime-push.sh"
SB_SEED="$sb_root/tools/perf/loadtime-thresholds.json"
mkdir -p "$SB/state"
SB_THR="$SB/state/loadtime-thresholds.json"
# Counting engine fixture: SB_CASE=<backend>:<A-breach|A-pass>. The named
# backend's list_load is 2.0s (breach of 1000ms) in one batch and 0.5s
# (improvement -> ratchet to 525ms) in the other; the other backend is a
# steady 0.95s (no change) in both batches.
cat > "$sb_root/tools/rig-scenarios/47-loadtime-flows.sh" <<'ENG'
#!/usr/bin/env bash
set -euo pipefail
n=$(( $(cat "$SB_COUNT" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$SB_COUNT"
backend="${SB_CASE%%:*}"; mode="${SB_CASE#*:}"
if [ "$n" = 1 ]; then batch=A; else batch=B; fi
if [ "$mode" = durable ]; then [ "$batch" = A ] && v="$SB_VALUE" || v=9.0
elif [ "$mode" = A-breach ]; then [ "$batch" = A ] && v=2.0 || v=0.5
else [ "$batch" = A ] && v=0.5 || v=2.0; fi
for b in movie episode; do
  val=0.95; [ "$mode" = durable ] && val=1.0; [ "$b" = "$backend" ] && val=$v
  for flow in list_load sort_change info_open get_sources materialise play_materialised; do
    seconds=1.0; [ "$flow" = list_load ] && seconds="$val"
    printf 'phantom_loadtime_seconds{flow="%s",item_type="%s",color="%s"} %s\n' "$flow" "$b" "${PHANTOM_LOADTIME_COLOR:-green}" "$seconds"
    printf 'phantom_loadtime_runs_total{flow="%s",item_type="%s",color="%s"} 1\n' "$flow" "$b" "${PHANTOM_LOADTIME_COLOR:-green}"
    printf 'phantom_loadtime_errors_total{flow="%s",item_type="%s",color="%s"} 0\n' "$flow" "$b" "${PHANTOM_LOADTIME_COLOR:-green}"
  done
done
ENG
cat > "$sb_bin/kubectl" <<'K'
#!/usr/bin/env bash
# ttfb-loadtime-kubectl-incluster-config: mimic kubectl v1.31 in-cluster —
# any client-config override without a kubeconfig drops in-cluster creds.
case " $* " in *" --request-timeout"*) case " $* " in *" --kubeconfig"*) ;; *) exit 1 ;; esac ;; esac
case "$*" in *'.backend.service'*) echo 'phantom-library-green:8096'; exit 0 ;; esac
case "$*" in *phantom-library-green*) echo "$SB_DEV_HOST" ;; esac
K
cat > "$sb_bin/curl" <<'C'
#!/usr/bin/env bash
url="${@: -1}"; data=""
for ((i=1;i<=$#;i++)); do [ "${!i}" = --data-binary ] && { j=$((i+1)); data="${!j}"; }; done
{ echo "PUT $url"; if [ "$data" = @- ]; then cat; else cat "${data#@}"; fi; echo "--"; } >> "$SB_CURL_LOG"
C
cat > "$sb_bin/beehive" <<'B'
#!/usr/bin/env bash
echo "$*" >> "$SB_BEEHIVE_LOG"
if [ "$1 $2" = 'task add' ]; then
  for ((i=1;i<=$#;i++)); do
    if [ "${!i}" = --body-file ]; then j=$((i+1)); cat "${!j}" >> "$SB_BEEHIVE_LOG.body"; fi
  done
fi
B
chmod +x "$sb_root/tools/rig-scenarios/47-loadtime-flows.sh" "$sb_bin"/*

sb_reset() {
    cat > "$SB_SEED" <<'T'
{
  "improvement_margin_ratio": 0.1,
  "ratchet_headroom_ratio": 0.05,
  "scenarios": [
    { "flow": "list_load", "backend": "movie", "quantile": "single", "threshold_ms": 1000 },
    { "flow": "list_load", "backend": "episode", "quantile": "single", "threshold_ms": 1000 }
  ]
}
T
    cp "$SB_SEED" "$SB_THR"
    rm -f "$SB/count" "$SB/curl.log" "$SB/beehive.log" "$SB/beehive.log.body"; : > "$SB/curl.log"; : > "$SB/beehive.log"
}
sb_thr() { python3 -c 'import json,sys; print([s["threshold_ms"] for s in json.load(open(sys.argv[1]))["scenarios"] if s["backend"]==sys.argv[2]][0])' "$SB_THR" "$1"; }
sb_run() { # sb_run <case> <dryrun 0|1> -> sets sb_rc, log in $SB/out.log
    sb_rc=0
    env PATH="$sb_bin:$PATH" PHANTOM_REPO_ROOT="$sb_root" PHANTOM_CI_DRYRUN="$2" PHANTOM_CI_PKILL=0 \
        PHANTOM_LOADTIME_THRESHOLDS_PATH="$SB_THR" \
        PHANTOM_LOADTIME_EVIDENCE_DIR="$SB/evidence" \
        SB_VALUE="${SB_VALUE:-1.0}" \
        SB_CASE="$1" SB_COUNT="$SB/count" SB_CURL_LOG="$SB/curl.log" SB_BEEHIVE_LOG="$SB/beehive.log" \
        SB_DEV_HOST=dev.example.com PHANTOM_INCLUSTER_DEV_HOST=dev.example.com \
        PHANTOM_INCLUSTER_PROD_HOST=example.com PHANTOM_INCLUSTER_ADMIN_TOKEN=tok \
        PHANTOM_PUSHGATEWAY_URL=http://pushgateway.example.com:9091 \
        bash "$sb_root/tools/ci/loadtime-daily-run.sh" > "$SB/out.log" 2>&1 || sb_rc=$?
}
sb_check() { # sb_check <label> <cond-cmd...>
    local label="$1"; shift
    if "$@"; then ok "$label"; else bad "$label"; sed 's/^/      /' "$SB/out.log" | tail -40 >&2; fi
}
sb_guard_stage() { # final stage-outcome PUT's guard exit code
    python3 - "$1" <<'PY'
import re,sys
t=open(sys.argv[1]).read()
m=re.findall(r'phantom_loadtime_daily_stage_exit_code\{stage="guard"\} (\d+)',t)
print(m[-1] if m else "missing")
PY
}

for backend in movie episode; do
  for mode in A-breach A-pass; do
    c="$backend:$mode"
    if [ "$mode" = A-breach ]; then a_val=2.0; want_guard=3; want_thr=1000; else a_val=0.5; want_guard=0; want_thr=525; fi
    # ---- live ----
    sb_reset; sb_run "$c" 0
    sb_check "[$c live] wrapper exits 0 (got $sb_rc)" test "$sb_rc" = 0
    sb_check "[$c live] engine invoked exactly once" test "$(cat "$SB/count" 2>/dev/null)" = 1
    sb_check "[$c live] Pushgateway received batch A ($backend=$a_val)" \
        grep -q "phantom_loadtime_seconds{flow=\"list_load\",item_type=\"$backend\",color=\"green\"} $a_val\$" "$SB/curl.log"
    sb_check "[$c live] stage=guard outcome is A-based ($want_guard)" test "$(sb_guard_stage "$SB/curl.log")" = "$want_guard"
    sb_check "[$c live] all three PUTs retain cumulative stages" assert_stage_payloads "$SB/curl.log" "$want_guard" live
    sb_check "[$c live] retained PUT contains exact breach gauges or clears stale breaches" \
        assert_breach_payload "$SB/curl.log" "$backend" "$mode" live
    sb_check "[$c live] $backend threshold written from A (${want_thr}ms)" test "$(sb_thr "$backend")" = "$want_thr"
    other=episode; [ "$backend" = episode ] && other=movie
    sb_check "[$c live] $other threshold unchanged (1000ms)" test "$(sb_thr "$other")" = 1000
    if [ "$mode" = A-breach ]; then
        sb_check "[$c live] breach filed via beehive task add (live filing preserved)" \
            grep -q "^task add phantom-library p8-daily-perf-regression-.*$backend" "$SB/beehive.log"
    else
        sb_check "[$c live] pass filed nothing" test ! -s "$SB/beehive.log"
    fi
    # ---- dry-run ----
    sb_reset; before="$(sha256sum "$SB_THR" | awk '{print $1}')"; sb_run "$c" 1
    sb_check "[$c dry-run] wrapper exits 0 (got $sb_rc)" test "$sb_rc" = 0
    sb_check "[$c dry-run] engine invoked exactly once" test "$(cat "$SB/count" 2>/dev/null)" = 1
    sb_check "[$c dry-run] pushed (dry-run) batch A ($backend=$a_val)" \
        grep -q "phantom_loadtime_seconds{flow=\"list_load\",item_type=\"$backend\",color=\"green\"} $a_val\$" "$SB/out.log"
    sb_check "[$c dry-run] stage=guard outcome is A-based ($want_guard)" test "$(sb_guard_stage "$SB/out.log")" = "$want_guard"
    sb_check "[$c dry-run] retained PUT contains exact breach gauges or clears stale breaches" \
        assert_breach_payload "$SB/out.log" "$backend" "$mode"
    sb_check "[$c dry-run] thresholds byte-identical, nothing filed/curl'd" \
        test "$before" = "$(sha256sum "$SB_THR" | awk '{print $1}')" -a ! -s "$SB/beehive.log" -a ! -s "$SB/curl.log"
  done
done

head_ "guard --exposition: supplied-input preservation and error handling"
sb_guard() { sb_rc=0; env PATH="$sb_bin:$PATH" PHANTOM_REPO_ROOT="$sb_root" SB_CASE="$SB_CASE_G" SB_COUNT="$SB/count" \
    SB_BEEHIVE_LOG="$SB/beehive.log" bash "$sb_root/tools/perf/loadtime-guard.sh" "$@" > "$SB/out.log" 2>&1 || sb_rc=$?; }
# sb_expo <file> "<flow> <item_type> <seconds> <runs> <errors>"... writes a
# well-formed batch (duration + matching runs/errors counters per tuple).
sb_expo() {
    local out="$1" t flow it sec runs errs; shift; : > "$out"
    for t in "$@"; do
        read -r flow it sec runs errs <<<"$t"
        printf 'phantom_loadtime_seconds{flow="%s",item_type="%s",color="green"} %s\n' "$flow" "$it" "$sec" >> "$out"
        printf 'phantom_loadtime_runs_total{flow="%s",item_type="%s",color="green"} %s\n' "$flow" "$it" "$runs" >> "$out"
        printf 'phantom_loadtime_errors_total{flow="%s",item_type="%s",color="green"} %s\n' "$flow" "$it" "$errs" >> "$out"
    done
}
sb_reset; SB_CASE_G=movie:A-breach
sb_expo "$SB/in.expo" "list_load movie 2.0 1 0" "list_load episode 0.95 1 0"
in_sha="$(sha256sum "$SB/in.expo" | awk '{print $1}')"
sb_guard --exposition "$SB/in.expo" --no-file --breach-out "$SB/breaches.json"
sb_check "supplied breach exposition -> exit 3 without invoking the engine" test "$sb_rc" = 3 -a ! -e "$SB/count"
sb_check "supplied exposition file preserved byte-identical" test -f "$SB/in.expo" -a "$in_sha" = "$(sha256sum "$SB/in.expo" | awk '{print $1}')"
sb_check "--breach-out survives --no-file with exact ratchet decision" python3 - "$SB/breaches.json" <<'PY'
import json, sys
plan = json.load(open(sys.argv[1]))
assert plan['breach_count'] == len(plan['entries']) == 1
entry = plan['entries'][0]
assert (entry['scenario'], entry['measured_ms'], entry['threshold_ms']) == ('list_load:movie:single', 2000, 1000)
PY
sb_expo "$SB/pass.expo" "list_load movie 0.5 1 0"
sb_guard --exposition "$SB/pass.expo" --no-file --breach-out "$SB/breaches.json"
sb_check "passing guard replaces the previous breach output with an empty plan" test "$sb_rc" = 0
sb_check "--breach-out contains no stale entries after success" python3 - "$SB/breaches.json" <<'PY'
import json, sys
assert json.load(open(sys.argv[1])) == {'breach_count': 0, 'entries': []}
PY
sb_guard --exposition "$SB/missing.expo" --no-file
sb_check "missing --exposition file -> exit 2" test "$sb_rc" = 2
: > "$SB/empty.expo"; sb_guard --exposition "$SB/empty.expo" --no-file
sb_check "empty --exposition file -> exit 2" test "$sb_rc" = 2
echo 'garbage line' > "$SB/bad.expo"; sb_guard --exposition "$SB/bad.expo" --no-file
sb_check "malformed --exposition file -> exit 2" test "$sb_rc" = 2
echo 'phantom_other_metric 1' > "$SB/none.expo"; sb_guard --exposition "$SB/none.expo" --no-file
sb_check "--exposition with no load-time measurements -> exit 2" test "$sb_rc" = 2
sb_check "no engine invocation across all --exposition runs" test ! -e "$SB/count"

# --- error-aware eligibility (ttfb-loadtime-error-aware-ratchet) ----------
# Real converter + real C# ratchet with --apply against scratch state. Each
# case starts from positive 1000ms list ceilings (sb_reset) unless noted.
head_ "error-aware ratchet: erroring tuples never seed/tighten/reset/loosen ceilings"
sb_thr_sha() { sha256sum "$SB_THR" | awk '{print $1}'; }
sb_reset
sb_expo "$SB/e.expo" "list_load movie 0.2 3 2" "list_load episode 0.95 3 0"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file
sb_check "[positive-duration errors] guard exit 0, movie 1000ms NOT tightened to 210ms" \
    test "$sb_rc" = 0 -a "$(sb_thr movie)" = 1000 -a "$(sb_thr episode)" = 1000
sb_check "[positive-duration errors] tuple reported INELIGIBLE with its counters" \
    grep -q 'INELIGIBLE list_load:movie:single errors=2/3' "$SB/out.log"
sb_reset
sb_expo "$SB/e.expo" "list_load movie 0.000000 3 3" "list_load episode 0.95 3 0"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file
sb_check "[engine-budget skips, median 0] movie ceiling stays 1000ms (never zeroed)" \
    test "$sb_rc" = 0 -a "$(sb_thr movie)" = 1000
sb_reset
sb_expo "$SB/e.expo" "list_load movie 0.000000 3 3" "list_load episode 0.5 3 0"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file --breach-out "$SB/breaches.json"
sb_check "[mixed] eligible episode ratchets 1000->525ms, ineligible movie untouched" \
    test "$sb_rc" = 0 -a "$(sb_thr episode)" = 525 -a "$(sb_thr movie)" = 1000
sb_reset
sb_expo "$SB/e.expo" "list_load movie 3.0 3 1" "list_load episode 2.5 3 1"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file --breach-out "$SB/breaches.json"
sb_check "[erroring slow] erroring above-ceiling tuples neither breach nor loosen" \
    test "$sb_rc" = 0 -a "$(sb_thr movie)" = 1000 -a "$(sb_thr episode)" = 1000
sb_reset; before="$(sb_thr_sha)"
sb_expo "$SB/e.expo" "list_load movie 0.000000 3 3" "list_load episode 0.1 3 1"
echo stale > "$SB/breaches.json"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file --breach-out "$SB/breaches.json"
sb_check "[all ineligible] explicit NO ELIGIBLE TUPLES, exit 0, state byte-identical, ratchet not run" \
    test "$sb_rc" = 0 -a "$before" = "$(sb_thr_sha)" -a "$(grep -c 'NO ELIGIBLE TUPLES' "$SB/out.log")" = 1 \
    -a "$(grep -c 'phantom ratcheting regression guard' "$SB/out.log")" = 0
sb_check "[all ineligible] empty breach plan replaces stale output" \
    test "$(cat "$SB/breaches.json")" = '{"breach_count":0,"entries":[]}'
sb_reset
python3 - "$SB_THR" <<'PY'
import json, sys
t = json.load(open(sys.argv[1]))
for s in t['scenarios']: s['threshold_ms'] = 0
json.dump(t, open(sys.argv[1], 'w'))
PY
sb_expo "$SB/e.expo" "list_load movie 0.4 3 0" "list_load episode 0.2 3 1"
sb_guard --exposition "$SB/e.expo" --thresholds "$SB_THR" --apply --no-file
sb_check "[initial seeding] healthy zero-ceiling tuple seeds 420ms; erroring one stays unseeded (0)" \
    test "$sb_rc" = 0 -a "$(sb_thr movie)" = 420 -a "$(sb_thr episode)" = 0
for bad in missing-runs missing-errors errors-gt-runs zero-runs fractional-runs orphan-counter duplicate-seconds; do
    sb_reset; before="$(sb_thr_sha)"
    case "$bad" in
        missing-runs) sb_expo "$SB/v.expo" "list_load movie 0.5 1 0"; sed -i '/runs_total/d' "$SB/v.expo" ;;
        missing-errors) sb_expo "$SB/v.expo" "list_load movie 0.5 1 0"; sed -i '/errors_total/d' "$SB/v.expo" ;;
        errors-gt-runs) sb_expo "$SB/v.expo" "list_load movie 0.5 1 2" ;;
        zero-runs) sb_expo "$SB/v.expo" "list_load movie 0.5 0 0" ;;
        fractional-runs) sb_expo "$SB/v.expo" "list_load movie 0.5 1.5 0" ;;
        orphan-counter) sb_expo "$SB/v.expo" "list_load movie 0.5 1 0"
            printf 'phantom_loadtime_errors_total{flow="info_open",item_type="movie",color="green"} 1\n' >> "$SB/v.expo" ;;
        duplicate-seconds) sb_expo "$SB/v.expo" "list_load movie 0.5 1 0" "list_load movie 0.4 1 0" ;;
    esac
    sb_guard --exposition "$SB/v.expo" --thresholds "$SB_THR" --apply --no-file
    sb_check "[fail-closed $bad] mismatched run/error data -> exit 2, state untouched" \
        test "$sb_rc" = 2 -a "$before" = "$(sb_thr_sha)"
done

sb_reset; sb_guard --no-file
sb_check "standalone guard (no --exposition) still measures: engine once, A-breach -> exit 3" \
    test "$sb_rc" = 3 -a "$(cat "$SB/count" 2>/dev/null)" = 1

# Each scheduled run starts with a new source tree, build outputs, fixture
# counter and transport logs. Only the configured PVC JSON survives runs.
head_ "durable thresholds: rendered claim mount drives three fresh daily checkouts"
TEST_TMP="$SB"
trap 'chmod -R u+rwX "$TEST_TMP"; rm -rf "$TEST_TMP"' EXIT
fixture_engine="$sb_root/tools/rig-scenarios/47-loadtime-flows.sh"
fixture_bin="$sb_bin"
durable_mount="$TEST_TMP/thresholds-pvc"
mkdir -p "$durable_mount"
durable_path="$durable_mount/loadtime-thresholds.json"
chart="$REPO_ROOT/deploy/helm/phantom-library"
if helm template durable "$chart" --set loadtimeDaily.enabled=true \
    --set loadtimeDaily.activeDeadlineSeconds=5400 \
    --set-string loadtimeDaily.thresholds.existingClaim=daily-thresholds-test \
    --set-string "loadtimeDaily.thresholds.mountPath=$durable_mount" > "$TEST_TMP/chart.yaml"; then
    if python3 - "$TEST_TMP/chart.yaml" "$durable_mount" "$durable_path" "$chart/values.yaml" <<'PY'
import sys, yaml
assert yaml.safe_load(open(sys.argv[4]))['loadtimeDaily']['thresholds']['mountPath'] == '/var/lib/phantom-loadtime'
docs = list(yaml.safe_load_all(open(sys.argv[1])))
jobs = [d for d in docs if d and d.get('kind') == 'CronJob'
        and d['metadata']['name'].endswith('-loadtime-daily')]
assert len(jobs) == 1, 'expected one daily CronJob'
pod = jobs[0]['spec']['jobTemplate']['spec']['template']['spec']
container = next(c for c in pod['containers'] if c['name'] == 'loadtime-daily')
deadline = jobs[0]['spec']['jobTemplate']['spec']['activeDeadlineSeconds']
assert deadline == 5400
assert {'name': 'PHANTOM_LOADTIME_ACTIVE_DEADLINE_SECONDS', 'value': str(deadline)} in container['env']
env = [e for e in container['env'] if e['name'] == 'PHANTOM_LOADTIME_THRESHOLDS_PATH']
assert env == [{'name': 'PHANTOM_LOADTIME_THRESHOLDS_PATH', 'value': sys.argv[3]}], env
mounts = [m for m in container['volumeMounts'] if m['name'] == 'thresholds-state']
assert len(mounts) == 1 and mounts[0]['mountPath'] == sys.argv[2], mounts
assert not mounts[0].get('readOnly', False) and 'subPath' not in mounts[0], mounts
volumes = [v for v in pod['volumes'] if v['name'] == 'thresholds-state']
assert volumes == [{'name': 'thresholds-state', 'persistentVolumeClaim':
                    {'claimName': 'daily-thresholds-test'}}], volumes
assert all(m['name'] != 'thresholds-state' for c in pod.get('initContainers', [])
           for m in c.get('volumeMounts', [])), 'checkout must not touch durable state'
PY
    then ok "rendered PVC, writable mount and env use the exact integration state path"
    else bad "rendered daily CronJob does not wire the configured durable state path"; fi
else
    bad "Helm rendering failed for durable thresholds integration"
fi

durable_checkout() {
    SB="$TEST_TMP/durable/$1"
    sb_root="$SB/root"; sb_bin="$SB/bin"
    mkdir -p "$sb_root/tools/ci" "$sb_root/tools/perf/ratchet-guard" \
        "$sb_root/tools/rig-scenarios" "$sb_root/scripts" "$sb_bin" "$SB/tmp"
    cp "$DAILY_SCRIPT" "$REPO_ROOT/tools/ci/lib-cleanup.sh" "$sb_root/tools/ci/"
    if [ -f "$REPO_ROOT/tools/ci/loadtime-daily-state.py" ]; then
        cp "$REPO_ROOT/tools/ci/loadtime-daily-state.py" "$sb_root/tools/ci/"
    fi
    if [ -f "$REPO_ROOT/tools/ci/loadtime-evidence.py" ]; then
        cp "$REPO_ROOT/tools/ci/loadtime-evidence.py" "$sb_root/tools/ci/"
    fi
    cp "$GUARD_SCRIPT" "$REPO_ROOT/tools/perf/loadtime-expo-to-measurements.py" "$THRESHOLDS" "$sb_root/tools/perf/"
    cp "$REPO_ROOT"/tools/perf/ratchet-guard/*.cs "$REPO_ROOT"/tools/perf/ratchet-guard/*.csproj "$sb_root/tools/perf/ratchet-guard/"
    cp "$PUSH_SCRIPT" "$sb_root/scripts/"
    cp "$fixture_engine" "$sb_root/tools/rig-scenarios/47-loadtime-flows.sh"
    cp "$fixture_bin"/* "$sb_bin/"
    : > "$SB/curl.log"; : > "$SB/beehive.log"
    SB_THR="$durable_path"
    # Keep all per-invocation temp files separate, not just the checkout.
    export TMPDIR="$SB/tmp"
}

durable_registry() {
    python3 - "$SB_THR" "$THRESHOLDS" "$1" "$2" <<'PY'
import json, sys
state = json.load(open(sys.argv[1]))
seed = json.load(open(sys.argv[2]))
expected = seed
assert len(expected['scenarios']) == 12, 'shipped registry must cover six flows x movie/episode'
for scenario in expected['scenarios']:
    if scenario['flow'] == 'list_load':
        scenario['threshold_ms'] = float(sys.argv[3]) if scenario['backend'] == sys.argv[4] else 1050
    else:
        scenario['threshold_ms'] = 1020 if scenario['flow'] in ('materialise', 'play_materialised') else 1050
def canonical(value):
    scenarios = [{k: v for k, v in s.items() if v is not None} for s in value['scenarios']]
    return {**value, 'scenarios': sorted(scenarios, key=lambda s: (s['flow'], s['backend'], s['quantile']))}
assert canonical(state) == canonical(expected), (state, expected)
PY
}

durable_batch() {
    python3 - "$SB/curl.log" "$1" "$2" <<'PY'
import re, sys
output = open(sys.argv[1]).read()
payloads = re.findall(r'^PUT \S+/metrics/job/phantom-loadtime\n(.*?)^--$', output, re.M | re.S)
assert len(payloads) == 1, f'expected exactly one measurement PUT, got {len(payloads)}'
records = re.findall(r'^phantom_loadtime_seconds\{flow="list_load",item_type="(movie|episode)",color="green"\} ([0-9.]+)$', payloads[0], re.M)
expected = {'movie': 1.0, 'episode': 1.0}
expected[sys.argv[2]] = float(sys.argv[3])
assert len(records) == 2 and {k: float(v) for k, v in records} == expected, records
PY
}

durable_filing() {
    python3 - "$SB/beehive.log" "$1" <<'PY'
import pathlib, shlex, sys
lines = [shlex.split(line) for line in pathlib.Path(sys.argv[1]).read_text().splitlines()]
backend = sys.argv[2]
if backend == 'none':
    assert not lines, lines
else:
    task = f'p8-daily-perf-regression-list-load-{backend}-single'
    assert len(lines) == 2, lines
    assert lines[0][:4] == ['task', 'add', 'phantom-library', task], lines
    assert lines[1] == ['task', 'block', 'phantom-library', 'p8-daily-regression-guard', '--on', task], lines
    body = pathlib.Path(sys.argv[1] + '.body').read_text()
    assert '800' in body and '525' in body and backend in body, body
PY
}

for backend in movie episode; do
    rm -f "$durable_path"
    for run in 1 2 3; do
        durable_checkout "$backend/$run"
        case "$run" in
            1) SB_VALUE=1.0; want_thr=1050; want_guard=0 ;;
            2) SB_VALUE=0.5; want_thr=525; want_guard=0
               # An open reader of the old inode must never observe a partial
               # rewrite; a hard link preserves that inode for a deterministic check.
               if [ -f "$SB_THR" ]; then
                   cp "$SB_THR" "$SB/before.json"
                   ln "$SB_THR" "$SB/old-inode.json"
               fi ;;
            3) SB_VALUE=0.8; want_thr=525; want_guard=3
               if [ -f "$SB_THR" ]; then cp "$SB_THR" "$SB/before.json"; fi ;;
        esac
        sb_run "$backend:durable" 0
        label="[$backend fresh checkout $run, ${SB_VALUE}s]"
        sb_check "$label wrapper exits 0" test "$sb_rc" = 0
        sb_check "$label measures once, never remeasures for guard" test "$(cat "$SB/count" 2>/dev/null)" = 1
        sb_check "$label publishes exactly the guarded batch" durable_batch "$backend" "$SB_VALUE"
        sb_check "$label cumulative stage PUTs end with guard=$want_guard" assert_stage_payloads "$SB/curl.log" "$want_guard" live
        sb_check "$label durable 12-scenario registry preserves independent ceilings and metadata" durable_registry "$want_thr" "$backend"
        sb_check "$label shipped seed remains byte-identical" cmp -s "$THRESHOLDS" "$sb_root/tools/perf/loadtime-thresholds.json"
        if [ "$run" = 2 ]; then
            sb_check "$label atomic replacement leaves the old inode byte-identical" cmp -s "$SB/before.json" "$SB/old-inode.json"
        fi
        if [ "$run" = 3 ]; then
            sb_check "$label breach never loosens/replaces durable JSON" cmp -s "$SB/before.json" "$SB_THR"
            sb_check "$label files and blocks only the breached backend with observed/ceiling evidence" durable_filing "$backend"
        else
            sb_check "$label initialization/improvement files nothing" durable_filing none
        fi
    done
    durable_checkout "$backend/dry-existing"
    SB_VALUE=0.8
    if [ -f "$SB_THR" ]; then cp "$SB_THR" "$SB/before.json"; fi
    chmod 444 "$SB_THR"
    chmod 555 "$durable_mount"
    sb_run "$backend:durable" 1
    chmod 755 "$durable_mount"
    chmod 644 "$SB_THR"
    sb_check "[$backend dry existing] reads read-only durable 525ms ceiling, reports breach without failing wrapper" test "$sb_rc" = 0 -a "$(sb_guard_stage "$SB/out.log")" = 3
    sb_check "[$backend dry existing] state byte-identical" cmp -s "$SB/before.json" "$SB_THR"
    sb_check "[$backend dry existing] cumulative simulated stages retain breach" assert_stage_payloads "$SB/out.log" 3
    sb_check "[$backend dry existing] no publication or filing" test ! -s "$SB/curl.log" -a ! -s "$SB/beehive.log"
    durable_checkout "$backend/dry-improvement"
    SB_VALUE=0.25
    if [ -f "$SB_THR" ]; then cp "$SB_THR" "$SB/before.json"; fi
    sb_run "$backend:durable" 1
    sb_check "[$backend dry improvement] successful detect-only guard" test "$sb_rc" = 0 -a "$(sb_guard_stage "$SB/out.log")" = 0
    sb_check "[$backend dry improvement] never persists tighter synthetic ceilings" cmp -s "$SB/before.json" "$SB_THR"
    sb_check "[$backend dry improvement] no publication or filing" test ! -s "$SB/curl.log" -a ! -s "$SB/beehive.log"
done

durable_checkout dry-absent
rm -f "$durable_path" "$durable_path.lock"
SB_VALUE=0.5; sb_run movie:durable 1
sb_check "[dry absent] uses seed without creating durable JSON" test "$sb_rc" = 0 -a ! -e "$SB_THR"
sb_check "[dry absent] creates no lock sidecar" test ! -e "$SB_THR.lock"
sb_check "[dry absent] no publication or filing" test ! -s "$SB/curl.log" -a ! -s "$SB/beehive.log"
sb_check "[dry absent] seed unchanged" cmp -s "$THRESHOLDS" "$sb_root/tools/perf/loadtime-thresholds.json"

durable_checkout dry-corrupt
printf '{broken json\n' > "$SB_THR"
cp "$SB_THR" "$SB/before.json"
SB_VALUE=0.5; sb_run movie:durable 1
sb_check "[dry corrupt] wrapper fails with guard=2" test "$sb_rc" != 0 -a "$(sb_guard_stage "$SB/out.log")" = 2
sb_check "[dry corrupt] existing bytes unchanged" cmp -s "$SB/before.json" "$SB_THR"
sb_check "[dry corrupt] no publication or filing" test ! -s "$SB/curl.log" -a ! -s "$SB/beehive.log"

durable_checkout busy-lock
command -v flock >/dev/null 2>&1 || fatal "flock is required for busy daily state lock coverage"
cp "$THRESHOLDS" "$SB_THR"
cp "$SB_THR" "$SB/before.json"
# The harness owns the lock; closing its descriptor in the wrapper prevents
# inheritance. Shell exit also releases it if this fixture fails early.
exec 9> "$SB_THR.lock"
flock -n 9 || fatal "could not acquire fixture threshold lock"
SB_VALUE=0.5; sb_run movie:durable 0 9>&-
flock -u 9
exec 9>&-
sb_check "[busy lock] wrapper fails with published guard=2" test "$sb_rc" != 0 -a "$(sb_guard_stage "$SB/curl.log")" = 2
sb_check "[busy lock] cumulative stage outcomes retain lock failure" assert_stage_payloads "$SB/curl.log" 2 live
sb_check "[busy lock] existing bytes unchanged" cmp -s "$SB/before.json" "$SB_THR"
sb_check "[busy lock] no regression filing" test ! -s "$SB/beehive.log"

head_ "durable state errors: visible guard=2, wrapper failure, no false breach filing"
for invalid in corrupt missing-scenarios missing-entry missing-threshold duplicate negative unwritable-file unwritable-parent absent-parent relative in-checkout unset; do
    durable_checkout "invalid-$invalid"
    mkdir -p "$SB/state"
    SB_THR="$SB/state/thresholds.json"
    cp "$THRESHOLDS" "$SB_THR"
    case "$invalid" in
        corrupt) printf '{broken json\n' > "$SB_THR" ;;
        missing-scenarios|missing-entry|missing-threshold|duplicate|negative)
            python3 - "$SB_THR" "$invalid" <<'PY'
import json, sys
path, case = sys.argv[1:]
state = json.load(open(path))
if case == 'missing-scenarios': del state['scenarios']
elif case == 'missing-entry': state['scenarios'].pop()
elif case == 'missing-threshold': del state['scenarios'][0]['threshold_ms']
elif case == 'duplicate': state['scenarios'].append(state['scenarios'][0].copy())
elif case == 'negative': state['scenarios'][0]['threshold_ms'] = -1
with open(path, 'w') as f: json.dump(state, f)
PY
            ;;
        unwritable-file) chmod 444 "$SB_THR" ;;
        unwritable-parent) chmod 555 "$SB/state" ;;
        absent-parent) SB_THR="$SB/nonexistent/thresholds.json" ;;
        relative) SB_THR=relative-thresholds.json ;;
        in-checkout) SB_THR="$sb_root/tools/perf/loadtime-thresholds.json" ;;
        unset) SB_THR="" ;;
    esac
    if [ -f "$SB_THR" ]; then cp "$SB_THR" "$SB/before.json"; fi
    SB_VALUE=0.5; sb_run movie:durable 0
    sb_check "[$invalid] wrapper fails visibly" test "$sb_rc" != 0
    sb_check "[$invalid] guard outcome 2 published before failure" test "$(sb_guard_stage "$SB/curl.log")" = 2
    sb_check "[$invalid] diagnostic identifies threshold/state failure" python3 - "$SB/out.log" <<'PY'
import re, sys
lines = open(sys.argv[1]).read().splitlines()
assert any(re.search(r'(threshold|state)', line, re.I) and
           re.search(r'(^|[\s:])(error|invalid|fail|cannot|required|refusing|not writable|must)([\s:]|$)', line, re.I)
           for line in lines), 'missing actionable threshold/state error'
PY
    sb_check "[$invalid] tool failure never files regression tasks" test ! -s "$SB/beehive.log"
    if [ -f "$SB/before.json" ]; then
        sb_check "[$invalid] rejected state is not reset to seed" cmp -s "$SB/before.json" "$SB_THR"
    else
        rejected_path="$SB_THR"
        [ "$invalid" = relative ] && rejected_path="$sb_root/$SB_THR"
        sb_check "[$invalid] invalid path creates no state" test ! -e "$rejected_path"
    fi
    chmod u+rwx "$SB/state"
done

# Unlike the counting fixtures above, this runs the LIVE 47 engine, emitter,
# converter and guard unchanged. Only network/cluster/process cleanup and task
# filing boundaries are intercepted. Git belongs to the synthetic checkout.
head_ "retained evidence: real LIVE engine through the daily wrapper"
unset TMPDIR
if python3 - "$REPO_ROOT" "$TEST_TMP/retained" <<'PY'
import json, math, os, pathlib, re, shlex, shutil, statistics, subprocess, sys, time

source, tmp = map(pathlib.Path, sys.argv[1:])
tmp.mkdir()
bin_dir = tmp / 'bin'
bin_dir.mkdir()
root = tmp / 'checkout'
state = tmp / 'state'
state.mkdir()
thresholds = state / 'thresholds.json'
evidence = state / 'loadtime-evidence'
ids = dict(Movie='2' * 32, Series='3' * 32, Season='4' * 32, Episode='5' * 32)
flows = ('list_load', 'sort_change', 'info_open', 'get_sources', 'materialise', 'play_materialised')
secrets = ('token-DO-NOT-RETAIN', 'signed-DO-NOT-RETAIN', 'body-DO-NOT-RETAIN',
           'stderr-DO-NOT-RETAIN', 'https://media.example.net/stream', 'https://dev.example.com')

(bin_dir / 'curl').write_text(r'''#!/usr/bin/env python3
import json, os, pathlib, sys
from urllib.parse import parse_qs, urlsplit
args = sys.argv[1:]
url = next(a for a in args if a.startswith(('http://', 'https://')))
p = urlsplit(url)
q = parse_qs(p.query)
mode = os.environ.get('EVIDENCE_FAULT', '')
method = args[args.index('-X') + 1] if '-X' in args else 'GET'
data = args[args.index('-d') + 1] if '-d' in args else ''
entry = dict(method=method, path=p.path, query=q)
code, http, stage = 0, '200', ''
ids = dict(Movie='2'*32, Series='3'*32, Season='4'*32, Episode='5'*32)
body = {'secret': 'body-DO-NOT-RETAIN',
        'url': 'https://media.example.net/stream?signature=signed-DO-NOT-RETAIN'}
if '/metrics/job/' in p.path:
    assert method == 'PUT', args
    payload = args[args.index('--data-binary') + 1]
    entry['payload'] = sys.stdin.read() if payload == '@-' else pathlib.Path(payload[1:]).read_text()
    if mode == 'push' and p.path.endswith('/phantom-loadtime'):
        code, http = 22, '503'
elif p.path == '/Users':
    stage = 'User'
    body = [{'Id': '1'*32}]
elif p.path == '/Channels':
    stage = 'Channels'
    body = {'Items': [{'Name': 'Phantom Movies', 'Id': 'movies'},
                      {'Name': 'Phantom Shows', 'Id': 'shows'}]}
elif p.path.startswith('/Channels/'):
    if q.get('Limit') in (['1'], ['5'], ['20']):
        stage = 'Movie' if '/movies/' in p.path else {
            ids['Series']: 'Season', ids['Season']: 'Episode'
        }.get(q.get('FolderId', [''])[0], 'Series')
        body = {'Items': [{'Id': ids[stage], 'Type': stage}]}
        if stage == 'Episode' and mode.startswith('select:'):
            body['Items'] = [{'Id': i, 'Type': 'Episode'} for i in ('6'*32, ids['Episode'], '7'*32)]
    else:
        channel = p.path.split('/')[2]
        body = {'Items': [{'Id': channel + '-card'}], 'TotalRecordCount': 1}
        # ttfb-loadtime-error-aware-ratchet: the FIRST list request of the
        # named channel times out (curl 28) once; later requests are healthy.
        # slowlist:<channel> makes that channel's healthy list pages slower.
        kind_, _, arg_ = mode.partition(':')
        trip = pathlib.Path(os.environ['EVIDENCE_REQUESTS'] + '.tripped')
        if kind_ == 'listtimeout' and channel == arg_ and not trip.exists():
            trip.write_text('1')
            code, http = 28, '000'
        if kind_ == 'slowlist' and channel == arg_:
            import time; time.sleep(0.05)
        if mode == 'requests' and channel == 'movies' and 'SortOrder' not in q:
            code, http = 22, '500'
elif p.path == '/Plugins/PhantomLibrary/States':
    if ids['Episode'] in json.loads(data)['ids']:
        stage = 'Availability'
    body = {i: 'StaleReprobePending' if mode == 'dead-episodes' else 'Phantom'
            for i in json.loads(data)['ids']}
    if stage and mode.startswith('select:'):
        body = {'6'*32: 'Unavailable', ids['Episode']: mode.partition(':')[2], '7'*32: 'Materialised'}
    if mode == 'requests' and 'shows-card' in data:
        code, http = 28, '000'
elif p.path.startswith(('/Items/', '/Videos/')):
    if mode == 'requests':
        code, http = (22, '404') if p.path.split('/')[2].replace('-', '') == ids['Movie'] else (28, '000')
else:
    raise SystemExit('unexpected test URL: ' + url)
fault_type, _, fault = mode.partition(':')
if stage and fault_type.lower() == stage.lower():
    if fault == 'http': code, http = 22, '503'
    elif fault == 'timeout': code, http = 28, '000'
    elif fault == 'timeout-headers': code, http = 28, '200'
    elif fault == 'wrong-shape': body = {} if stage == 'User' else []
    elif fault == 'null-body': body = None
    elif fault == 'scalar-body': body = 'body-DO-NOT-RETAIN'
    elif stage == 'Availability':
        if fault == 'empty': body = {}
        elif fault == 'missing-state': body = {'unrelated-id': 'Phantom'}
        elif fault.startswith('state-'):
            body = {ids['Episode']: {'unavailable': 'Unavailable', 'stale': 'StaleReprobePending',
                    'unknown': 'NotAState', 'null': None, 'number': 7, 'bool': True,
                    'list': [], 'object': {}}[fault[6:]]}
    elif fault == 'items-object': body['Items'] = {}
    elif fault == 'items-null': body['Items'] = None
    elif fault == 'items-string': body['Items'] = 'body-DO-NOT-RETAIN'
    elif fault == 'missing-items': del body['Items']
    elif fault == 'empty':
        if stage == 'User': body = []
        else: body['Items'] = []
    elif fault == 'non-object-item':
        if stage == 'User': body = [None]
        else: body['Items'] = [None]
    elif stage in ('User', 'Channels'):
        item = body[0] if stage == 'User' else body['Items'][1]
        if fault == 'missing-id': del item['Id']
        elif fault == 'null-id': item['Id'] = None
        elif fault == 'numeric-id': item['Id'] = 123
        elif fault == 'bool-id': item['Id'] = True
        elif fault == 'empty-id': item['Id'] = ''
        elif fault == 'oversized-id': item['Id'] = 'x' * 257
        elif fault == 'unsafe-id': item['Id'] = 'bad?signature=signed-DO-NOT-RETAIN'
        elif fault == 'missing-channel': body['Items'].pop()
    elif fault == 'wrong-type': body['Items'][0]['Type'] = 'Season' if stage == 'Episode' else 'Episode'
    elif fault == 'missing-type': del body['Items'][0]['Type']
    elif fault == 'null-type': body['Items'][0]['Type'] = None
    elif fault == 'numeric-type': body['Items'][0]['Type'] = 123
    elif fault == 'missing-id': del body['Items'][0]['Id']
    elif fault == 'null-id': body['Items'][0]['Id'] = None
    elif fault == 'numeric-id': body['Items'][0]['Id'] = 123
    elif fault == 'bool-id': body['Items'][0]['Id'] = True
    elif fault == 'empty-id': body['Items'][0]['Id'] = ''
    elif fault == 'oversized-id': body['Items'][0]['Id'] = 'x' * 257
    elif fault == 'unsafe-id': body['Items'][0]['Id'] = 'bad?signature=signed-DO-NOT-RETAIN'
    # Unknown response fields and stderr must never be copied into evidence.
    if isinstance(body, dict) and body: body['secret'] = 'body-DO-NOT-RETAIN'
    elif isinstance(body, list) and body and isinstance(body[0], dict):
        body[0]['secret'] = 'body-DO-NOT-RETAIN'
    print('stderr-DO-NOT-RETAIN https://media.example.net/stream?signature=signed-DO-NOT-RETAIN', file=sys.stderr)
text = ('{broken body-DO-NOT-RETAIN https://media.example.net/stream'
        if stage and fault_type.lower() == stage.lower() and fault == 'malformed' else json.dumps(body))
if '/metrics/job/' in p.path:
    text = ''  # Pushgateway PUT returns no discovery response body.
entry.update(discovery_kind=stage.lower(), curl_exit_code=code, http_status=http)
with open(os.environ['EVIDENCE_REQUESTS'], 'a') as log:
    log.write(json.dumps(entry) + '\n')
# Observe the actual active file BEFORE any engine discovery request returns.
if p.path == '/Users':
    active = list(pathlib.Path(os.environ['EVIDENCE_EXPECT_DIR']).glob('.run-*.partial.json'))
    with open(os.environ['EVIDENCE_ACTIVE'], 'w') as log:
        json.dump([{'name': f.name, 'manifest': json.loads(f.read_text())} for f in active], log)
if mode == 'storage-loss' and stage == 'Episode':
    pathlib.Path(os.environ['EVIDENCE_EXPECT_DIR']).chmod(0o555)
if '-o' in args:
    pathlib.Path(args[args.index('-o') + 1]).write_text(text)
else:
    sys.stdout.write(text)
if '-w' in args:
    sys.stdout.write(http)
sys.exit(code)
''')
(bin_dir / 'kubectl').write_text('''#!/usr/bin/env bash
printf '%s\n' "$*" >> "$EVIDENCE_KUBE"
case "${EVIDENCE_FAULT:-}" in
    color) printf '%s\n' 'error: https://kube.example.com secret-stderr-DO-NOT-RETAIN' >&2; exit 1 ;;
    hang) exec sleep 300 ;;
    nohost) exit 0 ;;
esac
# ttfb-loadtime-kubectl-incluster-config: mimic kubectl v1.31 in-cluster —
# any client-config override without a kubeconfig drops in-cluster creds.
case " $* " in *" --request-timeout"*) case " $* " in *" --kubeconfig"*) ;; *) exit 1 ;; esac ;; esac
case "$*" in *'.backend.service'*) printf '%s\\n' 'phantom-library-green:8096'; exit 0 ;; esac
case "$*" in *phantom-library-green*) printf '%s\n' dev.example.com ;; esac
''')
(bin_dir / 'beehive').write_text('''#!/usr/bin/env bash
printf '%s\n' "$*" >> "$EVIDENCE_FILING"
''')
for path in bin_dir.iterdir():
    path.chmod(0o755)

def checkout(label):
    if root.exists():
        shutil.rmtree(root)
    for rel in ('tools/ci/loadtime-daily-run.sh', 'tools/ci/loadtime-daily-state.py',
                'tools/ci/loadtime-evidence.py', 'tools/rig-scenarios/47-loadtime-flows.sh',
                'tools/rig-scenarios/48-list-materialise-dom.mjs',
                'tools/perf/loadtime-guard.sh', 'tools/perf/loadtime-expo-to-measurements.py',
                'tools/perf/loadtime-thresholds.json', 'scripts/phantom-loadtime-push.sh'):
        dest = root / rel
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source / rel, dest)
    ratchet = root / 'tools/perf/ratchet-guard'
    ratchet.mkdir()
    for path in (source / 'tools/perf/ratchet-guard').iterdir():
        if path.suffix in ('.cs', '.csproj'):
            shutil.copy2(path, ratchet / path.name)
    (root / 'tools/ci/lib-cleanup.sh').write_text('''phantom_ci_cleanup_dotnet() {
    printf '%s\\n' "$*" >> "$EVIDENCE_CLEANUP"
}
''')
    (root / 'fixture-version').write_text(label)
    git_env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL='/dev/null',
                   GIT_AUTHOR_NAME='Fixture', GIT_AUTHOR_EMAIL='fixture@example.com',
                   GIT_COMMITTER_NAME='Fixture', GIT_COMMITTER_EMAIL='fixture@example.com')
    for args in (('init', '-q'), ('add', '.'), ('-c', 'core.hooksPath=/dev/null', 'commit', '-qm', label)):
        subprocess.run(['git', '-C', str(root), *args], env=git_env, check=True, capture_output=True)
    return subprocess.check_output(['git', '-C', str(root), 'rev-parse', 'HEAD'], text=True).strip()

def seed():
    shutil.copy2(source / 'tools/perf/loadtime-thresholds.json', thresholds)

base_env = {k: v for k, v in os.environ.items() if not k.startswith(('PHANTOM_', 'SB_', 'GIT_'))}
base_env.update(PATH=str(bin_dir) + os.pathsep + os.environ['PATH'],
                PHANTOM_REPO_ROOT=str(root), PHANTOM_CI_DRYRUN='0', PHANTOM_CI_PKILL='0',
                PHANTOM_LOADTIME_THRESHOLDS_PATH=str(thresholds), PHANTOM_LOADTIME_SAMPLES='2',
                PHANTOM_INCLUSTER_DEV_HOST='dev.example.com', PHANTOM_INCLUSTER_PROD_HOST='example.com',
                PHANTOM_INCLUSTER_ADMIN_TOKEN=secrets[0],
                PHANTOM_PUSHGATEWAY_URL='http://pushgateway.example.com:9091',
                PHANTOM_LOADTIME_KUBE_BACKOFF_SECONDS='0',
                MSBUILDDISABLENODEREUSE='1', DOTNET_CLI_USE_MSBUILD_SERVER='0')

def run(name, fault='', directory=None, audit=None, wall=120, **overrides):
    directory = evidence if directory is None else directory
    logs = tmp / name
    logs.mkdir()
    scratch = logs / 'scratch'
    scratch.mkdir()
    before = set(directory.glob('run-*.json'))
    env = dict(base_env, EVIDENCE_FAULT=fault, EVIDENCE_EXPECT_DIR=str(directory),
               EVIDENCE_REQUESTS=str(logs / 'requests'), EVIDENCE_ACTIVE=str(logs / 'active'),
               EVIDENCE_KUBE=str(logs / 'kube'), EVIDENCE_FILING=str(logs / 'filing'),
               EVIDENCE_CLEANUP=str(logs / 'cleanup'), TMPDIR=str(scratch), **overrides)
    started = int(time.time())
    # audit: an observer of the engine's scratch (started before the engine
    # creates its WORK_DIR, stopped after the wrapper exits).
    if audit is not None:
        audit.start(scratch)
    try:
        result = subprocess.run(['bash', str(root / 'tools/ci/loadtime-daily-run.sh')],
                                env=env, text=True, capture_output=True, timeout=wall)
    finally:
        if audit is not None:
            audit.stop()
    (logs / 'output').write_text(result.stdout + result.stderr)
    fresh = set(directory.glob('run-*.json')) - before
    if overrides.get('PHANTOM_CI_DRYRUN') == '1':
        assert not fresh, 'dry run wrote durable evidence'
        assert not (logs / 'requests').exists(), 'dry run accessed network'
        return result, None, None, [], logs
    assert len(fresh) == 1, (name, 'expected one finalized manifest', fresh, result.stdout, result.stderr)
    path, = fresh
    manifest = json.loads(path.read_text())
    assert re.fullmatch(r'run-[0-9a-f]{32}\.json', path.name), path
    assert manifest['version'] == 1
    assert manifest['attempt_id'] == path.name[4:-5]
    assert type(manifest['run_start']) is int and started <= manifest['run_start'] <= int(time.time())
    assert manifest['checkout_sha'] == sha, (name, manifest)
    assert type(manifest['exit_code']) is int and manifest['exit_code'] == result.returncode
    assert manifest['status'] == ('complete' if result.returncode == 0 else 'failed'), manifest
    assert manifest['color'] == ('unknown' if fault in ('color', 'hang', 'nohost') else 'green'), manifest
    if ':' not in fault and fault not in ('color', 'hang', 'nohost', 'dead-episodes'):
        assert 'discovery_failure' not in manifest, manifest
    assert isinstance(manifest['targets'], dict) and isinstance(manifest['failures'], list)
    for failure in manifest['failures']:
        assert type(failure['sample_index']) is int and failure['sample_index'] > 0, failure
        assert type(failure['curl_exit_code']) is int, failure
        assert re.fullmatch(r'[0-9]{3}', failure['http_status']), failure
    assert not (directory / ('.' + path.stem + '.partial.json')).exists(), 'active file not finalized'
    for stage, outcome in manifest['stages'].items():
        assert stage in ('discovery', 'measure', 'push', 'guard'), stage
        assert set(outcome) == {'exit_code', 'start', 'seconds'}, outcome
        assert all(type(v) is int for v in outcome.values()), outcome
        assert started <= outcome['start'] <= int(time.time()) and outcome['seconds'] >= 0, outcome
    for secret in secrets:
        assert secret not in path.read_text(), (name, 'secret in retained manifest')
    assert (logs / 'cleanup').read_text().splitlines() in (['0'], ['1']), 'cleanup not called once'
    assert not list(scratch.glob('loadtime-daily-*')), (name, 'wrapper scratch leaked')
    # The real guard also builds here; MSBuild/NuGet scratch is not engine state.
    assert not list(scratch.glob('tmp.*')), (name, 'engine scratch leaked', list(scratch.iterdir()))
    requests = [json.loads(s) for s in (logs / 'requests').read_text().splitlines()] if (logs / 'requests').exists() else []
    if (logs / 'active').exists():
        active = json.loads((logs / 'active').read_text())
        current, = [a for a in active if a['manifest']['attempt_id'] == manifest['attempt_id']]
        assert current['name'] == f'.run-{manifest["attempt_id"]}.partial.json'
        assert current['manifest']['status'] == 'running' and current['manifest']['targets'] == {}, current
        assert current['manifest']['checkout_sha'] == sha
    return result, manifest, path, requests, logs

def stages(manifest, expected):
    assert set(manifest['stages']) == set(expected), manifest
    for stage, code in expected.items():
        assert manifest['stages'][stage]['exit_code'] == code, manifest

sha = checkout('first executing checkout')
seed()
result, first, first_path, requests, logs = run('first', 'requests')
assert result.returncode == 0, (result.stdout, result.stderr)
assert first['targets'] == ids, first
stages(first, dict(discovery=0, measure=0, push=0, guard=0))
expected_failures = []
for item_type, target, code, http in (('movie', ids['Movie'], 22, '404'), ('episode', ids['Episode'], 28, '000')):
    for flow in flows[2:]:
        for sample in (1, 2):
            expected_failures.append(dict(flow=flow, item_type=item_type, sample_index=sample,
                target=target, curl_exit_code=code, http_status=http,
                response='http' if code == 22 else 'transport/no-response', stage='request'))
for flow, item_type, channel, stage, code, http in (
        ('list_load', 'movie', 'movies', 'page_fetch', 22, '500'),
        ('list_load', 'episode', 'shows', 'badge_states', 28, '000'),
        ('sort_change', 'episode', 'shows', 'badge_states', 28, '000')):
    # loadtime-daily-list-load-timeout: a timed-out (curl 28) list sample fails
    # the flow's remaining samples fast (recorded as errors, not re-attempted).
    for sample in ((1,) if code == 28 else (1, 2)):
        expected_failures.append(dict(flow=flow, item_type=item_type, sample_index=sample,
            target=channel, curl_exit_code=code, http_status=http,
            response='http' if code == 22 else 'transport/no-response', stage=stage))
canonical = lambda items: sorted(json.dumps(i, sort_keys=True) for i in items)
assert canonical(first['failures']) == canonical(expected_failures), first['failures']
payload, = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime')]
samples = {}
browse_first = {}
for line in payload.splitlines():
    if line and not line.startswith('#'):
        key, value = line.split()
        # ttfb-loadtime-browse-stage-durations: the additive browse-stage
        # families are asserted separately; every pre-existing family is
        # still held to the exact unchanged key set below.
        target = browse_first if key.startswith('phantom_loadtime_browse_stage_') else samples
        assert key not in target, ('duplicate metric', key)
        target[key] = float(value)
# Failed-population decomposition: the movie list_load page_fetch failure
# leaves badge/DOM explicitly unreached (never a successful zero), the
# Shows-root badge timeout leaves DOM unreached and the fast-failed second
# sample is counted as skipped, all under scope="shows_root".
for flow, item_type, scope, stage, status, count in (
        ('list_load', 'movie', 'movies_root', 'channel_items', 'failed', 2),
        ('list_load', 'movie', 'movies_root', 'badge_states', 'unreached', 2),
        ('list_load', 'movie', 'movies_root', 'dom_materialise', 'unreached', 2),
        ('list_load', 'episode', 'shows_root', 'badge_states', 'failed', 1),
        ('list_load', 'episode', 'shows_root', 'dom_materialise', 'unreached', 1),
        ('list_load', 'episode', 'shows_root', 'total', 'skipped', 1),
        ('sort_change', 'movie', 'movies_root', 'dom_materialise', 'ok', 2)):
    outcome = 'success' if (flow, item_type) == ('sort_change', 'movie') else 'failed'
    key = (f'phantom_loadtime_browse_stage_samples_total{{flow="{flow}",item_type="{item_type}",scope="{scope}",'
           f'stage="{stage}",outcome="{outcome}",status="{status}",color="green"}}')
    assert browse_first.get(key) == count, (key, browse_first)
assert not any('stage="badge_states",outcome="failed"' in k and 'movies_root' in k and 'seconds_sum' in k
               and 'list_load' in k for k in browse_first), 'unreached stage reported seconds'
assert len(first['browse_samples']) == 8, first['browse_samples']
expected_keys = set()
for item_type in ('movie', 'episode'):
    for flow in flows:
        for metric in ('seconds', 'runs_total', 'errors_total'):
            key = f'phantom_loadtime_{metric}{{flow="{flow}",item_type="{item_type}",color="green"}}'
            expected_keys.add(key)
            assert key in samples and math.isfinite(samples[key]) and samples[key] >= 0, key
            if metric == 'runs_total': assert samples[key] == 2, key
            if metric == 'errors_total': assert samples[key] == (0 if (flow, item_type) == ('sort_change', 'movie') else 2), key
    key = f'phantom_loadtime_rig_outcome_total{{flow="materialise_then_play",item_type="{item_type}",cause="gostream_register_fail"}}'
    expected_keys.add(key)
    assert samples[key] == 1, key
for flow, item_type, stage, http in (('list_load', 'movie', 'page_fetch', '500'),
        ('list_load', 'episode', 'badge_states', '000'), ('sort_change', 'episode', 'badge_states', '000')):
    key = f'phantom_loadtime_list_errors_total{{flow="{flow}",item_type="{item_type}",stage="{stage}",http_code="{http}"}}'
    expected_keys.add(key)
    assert samples[key] == (1 if http == '000' else 2), key
assert set(samples) == expected_keys, ('metric names/labels changed', set(samples) ^ expected_keys)
stage_puts = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime-daily-run')]
assert len(stage_puts) == 3, stage_puts
for index, payload in enumerate(stage_puts, 1):
    actual = dict(line.split() for line in payload.splitlines())
    expected = {'phantom_loadtime_daily_run_start_timestamp_seconds'}
    for stage in ('measure', 'push', 'guard')[:index]:
        for metric in ('exit_code', 'seconds'):
            key = f'phantom_loadtime_daily_stage_{metric}{{stage="{stage}"}}'
            expected.add(key)
            assert int(actual[key]) == first['stages'][stage][metric], (key, actual, first)
    assert set(actual) == expected, ('stage metric contract changed', actual)
    assert int(actual['phantom_loadtime_daily_run_start_timestamp_seconds']) == first['run_start']
print('EVIDENCE PASS: LIVE movie HTTP404/curl22 vs episode timeout28/000, list attribution, 1-based samples, unchanged metrics')
# ttfb-loadtime-error-aware-ratchet: every erroring tuple above stayed
# unseeded; only the one all-success tuple (sort_change:movie) seeded.
seeded = {(s['flow'], s['backend']): s['threshold_ms'] for s in json.load(open(thresholds))['scenarios']}
assert seeded[('sort_change', 'movie')] > 0, seeded
assert all(v == 0 for k, v in seeded.items() if k != ('sort_change', 'movie')), ('erroring tuple seeded', seeded)
print('EVIDENCE PASS: positive-duration erroring tuples never seed; healthy zero-ceiling tuple seeds')

first_bytes = first_path.read_bytes()
old_sha = sha
shutil.rmtree(root)
assert first_path.read_bytes() == first_bytes, 'evidence died with executing checkout'
sha = checkout('second executing checkout')
assert sha != old_sha
seed()
result, second, second_path, requests, logs = run('second', 'Series:empty')
assert result.returncode != 0 and second['targets'] == {'Movie': ids['Movie']}, second
assert second['attempt_id'] != first['attempt_id'] and second['failures'] == [], second
assert second['discovery_failure'] == {'reason': 'no-playable-episode', 'exit_code': 1}, second
assert first_path.read_bytes() == first_bytes and second_path != first_path
assert not any(r['path'].startswith(('/Items/', '/Videos/')) for r in requests), requests
print('EVIDENCE PASS: checkout deletion/recreation preserves prior artifact/SHA; partial discovery has no stale targets')

for selection in ('', 'Phantom', 'Materialised'):
    seed()
    result, manifest, _, requests, logs = run('success-' + (selection or 'daily'),
                                             'select:' + selection if selection else '')
    assert result.returncode == 0 and manifest['targets'] == ids and manifest['failures'] == [], manifest
    assert 'discovery_failure' not in manifest, manifest
    stages(manifest, dict(discovery=0, measure=0, push=0, guard=0))
    payload, = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime')]
    records = [line.split() for line in payload.splitlines()
               if line and not line.startswith(('#', 'phantom_loadtime_browse_stage_'))]
    samples = dict(records)
    assert len(samples) == len(records), 'duplicate successful flow metrics'
    medians = re.findall(r'flow=(\w+) item_type=(\w+) median_s=([\d.]+) runs=2 errors=0 samples=\[([^]]+)\]',
                         (logs / 'output').read_text())
    assert len(medians) == 12, medians
    assert {(f, it) for f, it, _, _ in medians} == {(f, it) for f in flows for it in ('movie', 'episode')}
    expected_keys = set()
    for flow, item_type, median, durations in medians:
        values = [float(v) for v in durations.split()]
        assert len(values) == 2 and all(math.isfinite(v) and v >= 0 for v in values), values
        assert median == f'{statistics.median(values):.6f}', (median, values)
        for metric, value in (('seconds', float(median)), ('runs_total', 2), ('errors_total', 0)):
            key = f'phantom_loadtime_{metric}{{flow="{flow}",item_type="{item_type}",color="green"}}'
            expected_keys.add(key)
            assert float(samples[key]) == value, (key, samples)
    for item_type in ('movie', 'episode'):
        key = f'phantom_loadtime_rig_outcome_total{{flow="materialise_then_play",item_type="{item_type}",cause="success"}}'
        expected_keys.add(key)
        assert samples[key] == '1', samples
    assert set(samples) == expected_keys, samples
    if selection:
        timed = [r for r in requests if r['path'].startswith(('/Items/', '/Videos/'))]
        assert len(timed) == 16, timed
        assert all(r['path'].split('/')[2].replace('-', '') in (ids['Movie'], ids['Episode']) for r in timed), timed
print('EVIDENCE PASS: successful LIVE daily batch keeps all 12 medians/runs/errors; first eligible Phantom/Materialised episode wins')

# --- error-aware durable ratchet (ttfb-loadtime-error-aware-ratchet) --------
# Complete 12-scenario registry with a POSITIVE list ceiling for the target
# backend. Run 1 (N=3): the first real list request times out and the engine
# itself skips the remaining two samples (median 0, runs 3, errors 3). Run 2
# (no reseed): a healthy slower batch must breach the ORIGINAL ceiling.
LIST_CEILING = 1.0
for item_type, channel in (('movie', 'movies'), ('episode', 'shows')):
    registry = json.load(open(source / 'tools/perf/loadtime-thresholds.json'))
    assert len(registry['scenarios']) == 12
    for s in registry['scenarios']:
        # Huge headroom keeps other tuples' ratchets far above timing noise.
        s['ratchet_headroom_ratio'] = 1000
        s['threshold_ms'] = LIST_CEILING if (s['flow'], s['backend']) == ('list_load', item_type) else 1e9
    thresholds.write_text(json.dumps(registry, indent=2) + '\n')
    ceiling = lambda: [s['threshold_ms'] for s in json.load(open(thresholds))['scenarios']
                       if (s['flow'], s['backend']) == ('list_load', item_type)][0]
    result, manifest, _, requests, logs = run(f'error-aware-{item_type}-timeout', f'listtimeout:{channel}',
                                             PHANTOM_LOADTIME_SAMPLES='3')
    out = (logs / 'output').read_text()
    assert result.returncode == 0, out
    stages(manifest, dict(discovery=0, measure=0, push=0, guard=0))
    assert re.search(rf'flow=list_load item_type={item_type} sample=2 skipped', out), out
    assert re.search(rf'flow=list_load item_type={item_type} sample=3 skipped', out), out
    payload, = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime')]
    pushed = dict(l.split() for l in payload.splitlines() if l and not l.startswith('#'))
    lbl = f'{{flow="list_load",item_type="{item_type}",color="green"}}'
    assert float(pushed['phantom_loadtime_seconds' + lbl]) == 0, pushed
    assert pushed['phantom_loadtime_runs_total' + lbl] == '3' and pushed['phantom_loadtime_errors_total' + lbl] == '3', pushed
    assert len([k for k in pushed if k.startswith('phantom_loadtime_seconds{')]) == 12, 'batch not published complete'
    attempted = [f for f in manifest['failures'] if (f['flow'], f['item_type']) == ('list_load', item_type)]
    assert len(attempted) == 1 and attempted[0]['sample_index'] == 1 and attempted[0]['curl_exit_code'] == 28 \
        and attempted[0]['http_status'] == '000', manifest['failures']
    assert f'INELIGIBLE list_load:{item_type}:single errors=3/3' in out, out
    assert ceiling() == LIST_CEILING, ('erroring batch moved the ceiling', ceiling())
    result, manifest, _, requests, logs = run(f'error-aware-{item_type}-slow', f'slowlist:{channel}',
                                             PHANTOM_LOADTIME_SAMPLES='3')
    out = (logs / 'output').read_text()
    assert result.returncode == 0, out  # a breach is reported, not a wrapper failure
    assert manifest['stages']['guard']['exit_code'] == 3, manifest
    payload, = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime')]
    pushed = dict(l.split() for l in payload.splitlines() if l and not l.startswith('#'))
    assert pushed['phantom_loadtime_errors_total' + lbl] == '0', pushed
    observed = float(pushed['phantom_loadtime_seconds' + lbl])
    assert observed * 1000 > LIST_CEILING, observed
    final_stage = [r['payload'] for r in requests if r['path'].endswith('/phantom-loadtime-daily-run')][-1]
    blbl = f'{{flow="list_load",item_type="{item_type}"}}'
    metrics = dict(l.split() for l in final_stage.splitlines() if l)
    assert metrics['phantom_loadtime_guard_breach' + blbl] == '1', metrics
    assert float(metrics['phantom_loadtime_guard_ceiling_seconds' + blbl]) == LIST_CEILING / 1000, metrics
    assert abs(float(metrics['phantom_loadtime_guard_observed_seconds' + blbl]) - observed) < 1e-9, \
        ('guard did not evaluate the published batch', metrics, observed)
    assert ceiling() == LIST_CEILING, ('breach reset or loosened the ceiling', ceiling())
print('EVIDENCE PASS: movie+episode timeout+2 skips published with failure evidence, ceiling unchanged; healthy slower batch breaches ORIGINAL ceiling')

discovery_errors = []
discovery_cases = 0
for kind in ('user', 'channels', 'movie', 'series', 'season', 'episode', 'availability'):
    faults = ['http', 'timeout', 'timeout-headers', 'malformed', 'wrong-shape', 'null-body', 'scalar-body', 'empty']
    if kind != 'availability':
        faults += ['non-object-item', 'missing-id', 'null-id', 'numeric-id', 'bool-id', 'empty-id', 'unsafe-id', 'oversized-id']
        if kind != 'user': faults += ['items-object', 'items-null', 'items-string', 'missing-items']
        if kind not in ('user', 'channels'): faults += ['wrong-type', 'missing-type', 'null-type', 'numeric-type']
        if kind == 'channels': faults += ['missing-channel']
    else:
        faults += ['missing-state'] + ['state-' + state for state in
            ('unavailable', 'stale', 'unknown', 'null', 'number', 'bool', 'list', 'object')]
    for fault in faults:
        discovery_cases += 1
        name = f'discovery-{kind}-{fault}'
        no_playable = (kind in ('series', 'season', 'episode') and fault == 'empty' or
                      kind == 'availability' and (fault in ('empty', 'missing-state') or fault.startswith('state-')))
        code, http = {'http': (22, '503'), 'timeout': (28, '000'),
                      'timeout-headers': (28, '200')}.get(fault, (0, '200'))
        expected_failure = ({'reason': 'no-playable-episode', 'exit_code': 1} if no_playable else
            dict(reason=kind + ('-request-failed' if code else '-invalid-response'),
                 curl_exit_code=code, http_status=http))
        prefix = {'user': 0, 'channels': 0, 'movie': 0, 'series': 1,
                  'season': 2, 'episode': 3, 'availability': 3}[kind]
        try:
            result, manifest, _, requests, logs = run(name, f'{kind}:{fault}')
            assert result.returncode != 0, 'discovery failure returned success'
            assert manifest['targets'] == dict(list(ids.items())[:prefix]), manifest
            assert manifest['failures'] == [], manifest
            stages(manifest, dict(discovery=1, measure=1))
            discovery_requests = [r for r in requests if r['discovery_kind']]
            assert [r['discovery_kind'] for r in discovery_requests] == list(
                ('user', 'channels', 'movie', 'series', 'season', 'episode', 'availability')
            )[:len(discovery_requests)], discovery_requests
            assert discovery_requests[-1]['discovery_kind'] == kind, discovery_requests
            assert (discovery_requests[-1]['curl_exit_code'], discovery_requests[-1]['http_status']) == (code, http), discovery_requests
            assert not any(r['path'].startswith(('/Items/', '/Videos/')) or
                           r['query'].get('Limit') == ['200'] or r['path'].endswith('/phantom-loadtime')
                           for r in requests), requests
            assert not re.search(r'median_s=|sample_s=|^phantom_loadtime_seconds\{',
                                 result.stdout + result.stderr, re.M), 'timing started after failed discovery'
            assert not (logs / 'filing').exists(), 'discovery failure filed a performance regression'
            for secret in secrets[:5]:
                assert secret not in result.stdout + result.stderr, 'discovery response/stderr leaked'
            actual = manifest.get('discovery_failure')
            assert actual == expected_failure, f'discovery_failure expected {expected_failure!r}, got {actual!r}'
            if not no_playable:
                assert type(actual['curl_exit_code']) is int and re.fullmatch(r'[0-9]{3}', actual['http_status']), actual
            print(f'EVIDENCE PASS: {name}')
        except AssertionError as exc:
            discovery_errors.append(f'{name}: {exc}')
            print(f'EVIDENCE FAIL: {name}: {exc}', file=sys.stderr)
print(f'EVIDENCE discovery matrix: {discovery_cases - len(discovery_errors)} passed, {len(discovery_errors)} failed')

result, manifest, _, requests, _ = run('dead-episodes', 'dead-episodes')
assert result.returncode != 0, result
assert manifest['discovery_failure'] == {'reason': 'no-playable-episode', 'exit_code': 1}, manifest
assert manifest['stages']['discovery']['exit_code'] != 0, manifest
assert 'push' not in manifest['stages'] and 'guard' not in manifest['stages'], manifest
assert not any(r['path'].startswith(('/Items/', '/Videos/')) or r['query'].get('Limit') == ['200']
               or r['path'].endswith('/phantom-loadtime') for r in requests), requests
print('EVIDENCE PASS: no playable episode retains reason and failed stages; no timing or successful batch push')

result, manifest, _, requests, _ = run('color-failure', 'color')
assert result.returncode != 0 and manifest['targets'] == {} and not requests, manifest
assert manifest['stages']['discovery']['exit_code'] != 0, manifest
# ttfb-loadtime-discovery-failure-attribution: enumerated, sanitized reason.
assert manifest['discovery_failure'] == dict(reason='kube-lookup-error', kubectl_exit_code=1), manifest
assert 'FAIL: discovery reason=kube-lookup-error kubectl_exit=1' in result.stdout, result.stdout
assert 'DO-NOT-RETAIN' not in json.dumps(manifest) and 'kube.example.com' not in json.dumps(manifest)
kube_calls = (tmp / 'color-failure' / 'kube').read_text().splitlines()
assert len(kube_calls) == 6 and not any('--request-timeout' in c for c in kube_calls), kube_calls
hang_start = time.time()
result, manifest, _, requests, _ = run('hang-failure', 'hang', PHANTOM_LOADTIME_KUBE_TIMEOUT_SECONDS='1',
                                       PHANTOM_LOADTIME_KUBE_ATTEMPTS='2')
assert time.time() - hang_start < 60, 'hung kubectl lookup was not bounded'
assert result.returncode != 0 and manifest['targets'] == {} and not requests, manifest
assert manifest['discovery_failure'] == dict(reason='kube-lookup-timeout', kubectl_exit_code=124), manifest
assert 'FAIL: discovery reason=kube-lookup-timeout kubectl_exit=124' in result.stdout, result.stdout
assert len((tmp / 'hang-failure' / 'kube').read_text().splitlines()) == 4
result, manifest, _, requests, _ = run('nohost-failure', 'nohost')
assert result.returncode != 0 and manifest['targets'] == {} and not requests, manifest
assert manifest['discovery_failure'] == dict(reason='host-not-found', kubectl_exit_code=0), manifest
assert 'FAIL: discovery reason=host-not-found kubectl_exit=0' in result.stdout, result.stdout
print('EVIDENCE PASS: discovery lookup-error/timeout/host-not-found are bounded and attributed in the manifest + stdout')
result, manifest, _, _, _ = run('measure-failure', PHANTOM_LOADTIME_SAMPLES='invalid')
assert result.returncode != 0 and manifest['targets'] == {}, manifest
assert manifest['stages']['measure']['exit_code'] == 2, manifest
assert 'push' not in manifest['stages'] and 'guard' not in manifest['stages'], manifest
seed()
result, manifest, _, _, _ = run('push-failure', 'push')
assert result.returncode != 0 and manifest['targets'] == ids, manifest
assert manifest['stages']['measure']['exit_code'] == 0 and manifest['stages']['push']['exit_code'] != 0, manifest
assert 'guard' not in manifest['stages'], manifest
thresholds.write_text('{broken registry')
result, manifest, _, _, logs = run('guard-failure')
assert result.returncode != 0, manifest
stages(manifest, dict(discovery=0, measure=0, push=0, guard=2))
assert thresholds.read_text() == '{broken registry' and not (logs / 'filing').exists()
print('EVIDENCE PASS: color/discovery, measure, real emitter transport, real guard failures finalize with stage outcomes')

shutil.rmtree(root / '.git')
sha = 'unavailable'
result, manifest, _, _, _ = run('checkout-sha-unavailable', PHANTOM_LOADTIME_SAMPLES='invalid')
assert result.returncode != 0 and manifest['checkout_sha'] == 'unavailable', manifest

# A source archive nested inside someone else's checkout must not inherit HEAD.
(tmp / 'unrelated-file').write_text('unrelated enclosing repository')
for args in (('init', '-q'), ('add', 'unrelated-file'),
             ('-c', 'core.hooksPath=/dev/null', '-c', 'user.name=Fixture',
              '-c', 'user.email=fixture@example.com', 'commit', '-qm', 'unrelated repository')):
    subprocess.run(['git', '-C', str(tmp), *args], env=base_env, check=True, capture_output=True)
unrelated_sha = subprocess.check_output(['git', '-C', str(tmp), 'rev-parse', 'HEAD'],
                                        env=base_env, text=True).strip()
assert re.fullmatch(r'[0-9a-f]{40}|[0-9a-f]{64}', unrelated_sha)
result, manifest, _, _, _ = run('nested-archive-sha-unavailable', PHANTOM_LOADTIME_SAMPLES='invalid')
assert result.returncode != 0 and manifest['checkout_sha'] == 'unavailable', manifest
git_overrides = dict(GIT_DIR=str(tmp / '.git'), GIT_WORK_TREE=str(root), GIT_COMMON_DIR=str(tmp / '.git'))
result, manifest, _, _, _ = run('archive-git-overrides', PHANTOM_LOADTIME_SAMPLES='invalid', **git_overrides)
assert result.returncode != 0 and manifest['checkout_sha'] == 'unavailable', manifest
sha = checkout('restored executing checkout')
assert sha != unrelated_sha
result, manifest, _, _, _ = run('checkout-git-overrides', PHANTOM_LOADTIME_SAMPLES='invalid', **git_overrides)
assert result.returncode != 0 and manifest['checkout_sha'] == sha, manifest
checkout_root = root
root = tmp / 'linked-checkout'
subprocess.run(['git', '-C', str(checkout_root), 'worktree', 'add', '--detach', str(root), 'HEAD'],
               env=base_env, check=True, capture_output=True)
assert (root / '.git').is_file(), 'fixture must exercise worktree gitfile discovery'
result, manifest, _, _, _ = run('linked-checkout-sha', PHANTOM_REPO_ROOT=str(root),
                               PHANTOM_LOADTIME_SAMPLES='invalid')
assert result.returncode != 0 and manifest['checkout_sha'] == sha, manifest
root = checkout_root
print('EVIDENCE PASS: nested source archives record unavailable; genuine checkouts keep exact SHA despite inherited Git overrides')
print('EVIDENCE PASS: linked worktree gitfile resolves its exact checkout SHA')

seed()
# Populate the configured directory with finalized artifacts, a peer's partial,
# and its retention lock; dry mode must not even rewrite identical contents.
partial = evidence / ('.run-' + 'b' * 32 + '.partial.json')
partial.write_text(json.dumps(dict(first, status='running', attempt_id='b' * 32)))
assert list(evidence.glob('run-*.json')) and (evidence / '.retention.lock').exists()
def snapshot(directory):
    return {p.name: (p.read_bytes(), p.stat().st_ino, p.stat().st_mtime_ns, p.stat().st_mode)
            for p in directory.iterdir() if p.is_file()} if directory.exists() else None

for absent in (False, True):
    explicit = tmp / 'dry-absent' if absent else evidence
    if absent: thresholds.unlink()
    lock = pathlib.Path(str(thresholds) + '.lock')
    if absent:
        if lock.exists(): lock.unlink()
    else:
        lock.write_text('existing threshold lock')
    retained_before = snapshot(explicit)
    state_before = snapshot(state)
    result, manifest, _, requests, logs = run('dry-run-' + str(absent), directory=explicit,
        PHANTOM_CI_DRYRUN='1', PHANTOM_LOADTIME_EVIDENCE_DIR=str(explicit))
    assert result.returncode == 0 and manifest is None, (result.stdout, result.stderr)
    assert not requests and not (logs / 'kube').exists() and not (logs / 'filing').exists()
    assert snapshot(state) == state_before, 'dry-run changed registry or threshold lock'
    assert snapshot(explicit) == retained_before, 'dry-run changed configured evidence artifacts/partials/lock'
    assert (root / 'tools/perf/loadtime-thresholds.json').read_bytes() == (source / 'tools/perf/loadtime-thresholds.json').read_bytes()
print('EVIDENCE PASS: dry-run preserves configured artifacts, partials, locks and registry; absent storage stays absent; no cluster/network/filing')

# Fast real-wrapper failures exercise pruning without replacing the engine.
retained = tmp / 'bounded'
retained.mkdir()
partial = retained / ('.run-' + 'a' * 32 + '.partial.json')
partial.write_text(json.dumps(dict(first, status='running', attempt_id='a' * 32)))
partial_bytes = partial.read_bytes()
unrelated = retained / 'operator-notes.json'
unrelated.write_text('leave unrelated files alone')
for index in range(35):
    attempt = f'{index:032x}'
    path = retained / f'run-{attempt}.json'
    path.write_text(json.dumps(dict(first, attempt_id=attempt, run_start=index + 1)))
    os.utime(path, (index + 1, index + 1))
result, manifest, latest, _, _ = run('default-retention', directory=retained,
    PHANTOM_LOADTIME_EVIDENCE_DIR=str(retained), PHANTOM_LOADTIME_SAMPLES='invalid')
assert result.returncode != 0 and len(list(retained.glob('run-*.json'))) == 32
assert latest.exists() and not (retained / ('run-' + '0' * 32 + '.json')).exists()
for index in range(3):
    result, manifest, latest, _, _ = run(f'bounded-{index}', directory=retained,
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(retained), PHANTOM_LOADTIME_EVIDENCE_KEEP='2',
        PHANTOM_LOADTIME_SAMPLES='invalid')
    assert len(list(retained.glob('run-*.json'))) == 2 and latest.exists()
    assert partial.read_bytes() == partial_bytes and unrelated.read_text() == 'leave unrelated files alone'
print('EVIDENCE PASS: default32/configured2 retention bounds completed files, preserves partial/unrelated files')

for invalid in ('0', '-1', 'nope', '1.5'):
    logs = tmp / ('keep-invalid-' + invalid)
    logs.mkdir()
    before = {p.name: p.read_bytes() for p in retained.iterdir()}
    result = subprocess.run(['bash', str(root / 'tools/ci/loadtime-daily-run.sh')], env=dict(base_env,
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(retained), PHANTOM_LOADTIME_EVIDENCE_KEEP=invalid,
        EVIDENCE_CLEANUP=str(logs / 'cleanup'), EVIDENCE_KUBE=str(logs / 'kube'),
        EVIDENCE_REQUESTS=str(logs / 'requests')), text=True, capture_output=True, timeout=30)
    assert result.returncode != 0 and not (logs / 'requests').exists() and not (logs / 'kube').exists(), invalid
    assert {p.name: p.read_bytes() for p in retained.iterdir()} == before, invalid
    assert re.search(r'(evidence|keep|retention)', result.stdout + result.stderr, re.I), result

blocked = tmp / 'unwritable'
blocked.mkdir()
blocked.chmod(0o555)
try:
    result = subprocess.run(['bash', str(root / 'tools/ci/loadtime-daily-run.sh')], env=dict(base_env,
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(blocked), EVIDENCE_CLEANUP=str(tmp / 'blocked-cleanup'),
        EVIDENCE_KUBE=str(tmp / 'blocked-kube'), EVIDENCE_REQUESTS=str(tmp / 'blocked-requests')),
        text=True, capture_output=True, timeout=30)
    assert result.returncode != 0, 'unwritable evidence storage silently accepted'
    assert not list(blocked.iterdir()) and not (tmp / 'blocked-requests').exists() and not (tmp / 'blocked-kube').exists()
    assert re.search(r'evidence', result.stdout + result.stderr, re.I), result
finally:
    blocked.chmod(0o755)
print('EVIDENCE PASS: invalid retention/unwritable storage fail before discovery, never prune or publish')

seed()
interrupted = tmp / 'storage-loss'
interrupted.mkdir()
try:
    result = subprocess.run(['bash', str(root / 'tools/ci/loadtime-daily-run.sh')], env=dict(base_env,
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(interrupted), EVIDENCE_FAULT='storage-loss',
        EVIDENCE_EXPECT_DIR=str(interrupted), EVIDENCE_ACTIVE=str(tmp / 'loss-active'),
        EVIDENCE_CLEANUP=str(tmp / 'loss-cleanup'), EVIDENCE_KUBE=str(tmp / 'loss-kube'),
        EVIDENCE_REQUESTS=str(tmp / 'loss-requests')), text=True, capture_output=True, timeout=30)
    assert result.returncode != 0 and 'evidence' in result.stderr
    assert not list(interrupted.glob('run-*.json')), 'storage failure reported a completed manifest'
    active, = interrupted.glob('.run-*.partial.json')
    partial = json.loads(active.read_text())
    assert partial['status'] == 'running' and partial['targets'] == {k: ids[k] for k in ('Movie', 'Series', 'Season')}
    assert thresholds.read_bytes() == (source / 'tools/perf/loadtime-thresholds.json').read_bytes()
finally:
    interrupted.chmod(0o755)
print('EVIDENCE PASS: mid-discovery storage loss fails visibly, retains readable prefix, never completes or ratchets')
# --- ttfb-loadtime-browse-stage-durations ------------------------------------
# The REAL daily wrapper -> REAL LIVE engine -> REAL publisher, but every HTTP
# request goes through the genuine curl binary to a delayed local HTTP fixture
# (a shim only rewrites the in-cluster Service / Pushgateway hosts to
# 127.0.0.1). Each phase gets its own isolated delay so the measured component
# accounting is checked against wall-clock cost the fixture really imposed.
import http.server, threading
from urllib.parse import parse_qs, urlsplit
browse_dir = tmp / 'browse'
browse_dir.mkdir()
browse_bin = browse_dir / 'bin'
browse_bin.mkdir()
real_curl = shutil.which('curl', path=os.pathsep.join(
    d for d in os.environ['PATH'].split(os.pathsep) if pathlib.Path(d) != bin_dir))
real_node = shutil.which('node')
assert real_curl and real_node, 'browse stage fixture needs real curl and node'
PAGE_DELAY, BADGE_DELAY, DOM_DELAY, REQUEST_TIMEOUT = 0.4, 0.5, 0.8, 1.5
# (channel, sorted) -> per-sample fixture behaviour, sample numbers are 1-based.
# Run A (stage timing): every sample serves 450 ids = 3 pages of 200 and 2
# badge batches of 400 (+ partial 50).
plan_a = {
    ('movies', False): {1: dict(page=PAGE_DELAY), 2: dict(badge=BADGE_DELAY), 3: dict()},  # 3 => DOM delay
    ('movies', True): {1: dict(page=0.1, badge=0.2), 2: dict(page_error_at=400), 3: dict()},
    ('shows', False): {1: dict(badge_timeout=True)},
    ('shows', True): {1: dict(page=0.2), 2: dict(page=0.2), 3: dict(page=0.2)},
}
# DOM-materialise invocations in engine order: movie list_load 1..3, movie
# sort_change 1 and 3 (2 fails a late page), Shows-root sort_change 1..3.
dom_delays_a = [0, 0, DOM_DELAY, 0.3, 0, 0, 0, 0]
state_ = dict(ctx=None, ctx_key=None, plan=None, sample={}, puts=[], badges=[], order=[], requests=[])
lock_ = threading.Lock()
hang_ = threading.Event()

def spec_ids(channel, sorted_, sample, spec):
    """The exact ordered ids the fixture serves for one browse sample.
    Untagged specs keep the 450-id run-A population; tagged specs carry a
    per-sample distinct population and the sort flow is DESCENDING, so a
    payload that reused another sample's/flow's ids or reordered them fails."""
    n = spec.get('items', 450)
    tag = spec.get('tag')
    if tag is None:
        return [f'{channel}-{i:04d}' for i in range(n)]
    order = range(n - 1, -1, -1) if sorted_ else range(n)
    return [f'{channel}-{tag}-{"d" if sorted_ else "a"}{sample}-{i:05d}' for i in order]

class Fixture(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def reply(self, body, code=200):
        data = json.dumps(body).encode() if not isinstance(body, bytes) else body
        try:
            self.send_response(code)
            self.send_header('Content-Length', str(len(data)))
            self.end_headers()
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass
    def do_PUT(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0))).decode()
        with lock_:
            state_['puts'].append((self.path, body))
        self.reply(b'')
    def do_POST(self):
        with lock_:
            state_['requests'].append(('POST', self.path))
        body = json.loads(self.rfile.read(int(self.headers.get('Content-Length', 0))) or b'{}')
        p = urlsplit(self.path)
        if p.path == '/Plugins/PhantomLibrary/States':
            got = body.get('ids', [])
            if got and all(i.startswith(('movies-', 'shows-')) for i in got):
                with lock_:
                    key = state_['ctx_key']
                    state_['badges'].append((key, list(got)))
                    state_['order'].append((key, 'badge', len(got)))
                    nth = sum(1 for k, _ in state_['badges'] if k == key)
                    spec = state_['ctx']
                if spec.get('badge_timeout'):
                    time.sleep(REQUEST_TIMEOUT + 1.5)
                if spec.get('badge_hang_at') == nth:
                    # Outlives the sample's remaining LIST deadline: the engine
                    # must abandon it at that deadline (curl 28), not later.
                    hang_.wait(spec['hang_seconds'])
                time.sleep(spec.get('badge', 0))
                if spec.get('badge_error_at') == nth:
                    return self.reply({'error': 'late badge'}, 500)
                return self.reply({i: 'Phantom' for i in got})
            return self.reply({i: 'Phantom' for i in got})
        self.reply({'MediaSources': []})
    def do_GET(self):
        with lock_:
            state_['requests'].append(('GET', self.path))
        p = urlsplit(self.path)
        q = parse_qs(p.query)
        if p.path == '/Users':
            return self.reply([{'Id': '1' * 32}])
        if p.path == '/Channels':
            return self.reply({'Items': [{'Name': 'Phantom Movies', 'Id': 'movies'},
                                         {'Name': 'Phantom Shows', 'Id': 'shows'}]})
        if p.path.startswith('/Channels/'):
            channel = p.path.split('/')[2]
            limit = q.get('Limit', [''])[0]
            if limit in ('1', '5', '20'):
                kind = 'Movie' if channel == 'movies' else {
                    ids['Series']: 'Season', ids['Season']: 'Episode'}.get(q.get('FolderId', [''])[0], 'Series')
                return self.reply({'Items': [{'Id': ids[kind], 'Type': kind}]})
            assert limit == '200' and q.get('userId') == ['1' * 32], self.path
            if 'SortBy' in q:
                assert q['SortBy'] == ['SortName'] and q.get('SortOrder') == ['Descending'], self.path
            else:
                assert 'SortOrder' not in q, self.path
            start = int(q['StartIndex'][0])
            key = (channel, 'SortBy' in q)
            with lock_:
                if start == 0:
                    state_['sample'][key] = state_['sample'].get(key, 0) + 1
                    state_['ctx'] = state_['plan'][key][state_['sample'][key]]
                    state_['ctx_key'] = key + (state_['sample'][key],)
                spec = state_['ctx']
                state_['order'].append((state_['ctx_key'], 'page', start))
                served = spec_ids(*state_['ctx_key'], spec)
            time.sleep(spec.get('page', 0))
            if spec.get('page_error_at') == start:
                return self.reply({'error': 'late page'}, 500)
            items = [{'Id': i} for i in served[start:start + 200]]
            if spec.get('missing_id_at') == start and items:
                del items[len(items) // 2]['Id']  # counted, but no extractable id
            return self.reply({'Items': items, 'TotalRecordCount': len(served)})
        self.reply(b'\0' * 64)
server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Fixture)
threading.Thread(target=server.serve_forever, daemon=True).start()
(browse_bin / 'curl').write_text(f'''#!/usr/bin/env bash
args=()
for a in "$@"; do
    if [[ "$a" =~ ^http://phantom-library-green\\.[a-z0-9-]+\\.svc:8096(.*)$ ]] ||
       [[ "$a" =~ ^http://pushgateway\\.example\\.com:9091(.*)$ ]]; then
        a="http://127.0.0.1:{server.server_address[1]}${{BASH_REMATCH[1]}}"
    fi
    args+=("$a")
done
exec {real_curl} "${{args[@]}}"
''')
# Fixture shims are /bin/sh, NOT Python: every engine python3 launch (budget,
# elapsed, parse, accounting) and every DOM launch passes through them, so a
# Python shim started a SECOND interpreter inside measured intervals/residual
# (~25ms each, far more on a loaded host). The sh shims record the same facts.
# dom-delays holds one delay per line, in DOM invocation order.
(browse_bin / 'node').write_text(f'''#!/bin/sh
n=0
[ -f {shlex.quote(str(browse_dir / 'dom-count'))} ] && read -r n < {shlex.quote(str(browse_dir / 'dom-count'))}
n=$((n + 1))
printf '%s\\n' "$n" > {shlex.quote(str(browse_dir / 'dom-count'))}
script=$1; shift
printf '%s\\n' "$*" >> {shlex.quote(str(browse_dir / 'dom-args'))}
delay=$(sed -n "${{n}}p" {shlex.quote(str(browse_dir / 'dom-delays'))})
case "$delay" in ''|0|0.0) ;; *) sleep "$delay" ;; esac
exec {shlex.quote(real_node)} "$script" "$@"
''')
# Parse-count probe (ttfb-loadtime-page-parse-residual): a python3 shim that
# records every interpreter launch handed a downloaded page file, so the
# test proves O(1) parses per fetched page (it was 3/page before).
(browse_bin / 'python3').write_text(f'''#!/bin/sh
pages=
for a in "$@"; do
    case "${{a##*/}}" in page.*) pages="${{pages:+$pages }}$a" ;; esac
done
[ -z "$pages" ] || printf '%s\\n' "$pages" >> {shlex.quote(str(browse_dir / 'page-parses'))}
exec {shlex.quote(sys.executable)} "$@"
''')
for path in browse_bin.iterdir():
    path.chmod(0o755)

# --- Clock audit (ttfb-loadtime-clock-capability-cache) ---------------------
# BASH_ENV instruments ONLY the real engine, not the wrapper/publisher/guard.
# Shell functions survive $(...) (unlike cache assignments there). Log every
# actual date invocation / Python wall-clock read with the engine PID, caller
# PID and subshell depth; GNU calls delegate unchanged to the real tools.
# No source extraction, helper-only loop, fake timestamps or speed threshold.
# Keep the instrumentation out of measured intervals: the engine unsets
# BASH_ENV so its own bash children (curl shim, emitter) never re-source this
# file, and the trace is ONE append fd opened before timing, inherited by
# every $(...) child (a builtin printf per read, no per-read open/close).
clock_env = browse_dir / 'clock-env.sh'
clock_env.write_text(r'''case "$0" in */47-loadtime-flows.sh)
    unset BASH_ENV
    exec {CLOCK_TRACE_FD}>>"$CLOCK_TRACE"
    date() {
        printf 'date\t%s\t%s\t%s\t%s\t%s\n' "$$" "$BASHPID" "$BASH_SUBSHELL" "${FUNCNAME[1]:-main}" "$*" >&"$CLOCK_TRACE_FD"
        case "$CLOCK_MODE:$1" in
            unsupported:+%N) printf 'N\n'; return ;;
            unsupported:+%s.%N) command date +%s.N; return ;;
            probe-fail:+%s.%N|nano-fail:+%N) return 1 ;;
            read-fail:+%s.%N)
                if [ "${FUNCNAME[1]:-}" = now_s ]; then
                    printf 'clock fixture: date read failed\n' >&2; return 1
                fi ;;
        esac
        command date "$@"
    }
    python3() {
        if [ "${FUNCNAME[1]:-}" = now_s ]; then
            printf 'python\t%s\t%s\t%s\t%s\t%s\n' "$$" "$BASHPID" "$BASH_SUBSHELL" "${FUNCNAME[1]}" "$*" >&"$CLOCK_TRACE_FD"
        fi
        command python3 "$@"
    }
;; esac
''')

def check_clock(label, mode, exp, samples, engine_expiry=False):
    rows = [l.split('\t') for l in (browse_dir / 'clock-trace').read_text().splitlines()]
    assert len({r[1] for r in rows}) == 1, (label, 'not one engine', rows)
    dates = [r for r in rows if r[0] == 'date']
    hi = [r for r in dates if r[5] == '+%s.%N']
    nano = [r for r in dates if r[5] == '+%N']
    py = [r for r in rows if r[0] == 'python']
    attempted = [e for e in exp if e['outcome'] != 'skipped']
    # start/end for each sample, request and reached DOM; eight other flows.
    reads = sum(2 * (1 + len(e['pages']) + len(e['chunks']) + (e['dom'] is not None)) for e in attempted)
    reads += 0 if engine_expiry else 2 * 8 * samples
    expected = (reads + 1, 1, 0) if mode == 'gnu' else (1, 0 if mode == 'probe-fail' else 1, reads)
    counts = (len(hi), len(nano), len(py))
    assert counts == expected, (label, 'clock date-hi/date-N/python counts', counts, 'expected', expected)
    # The high-resolution capability probe runs in the parent BEFORE discovery
    # or timing. Caching inside now_s's command substitution fails this too.
    assert rows[0] == hi[0] and hi[0][1] == hi[0][2] and hi[0][3] == '0', (label, rows[:3])
    assert len(dates) == len(hi) + len(nano) + 1, (label, 'unexpected engine date calls', dates)
    assert [r[5] for r in dates if r not in hi + nano] == ['+%s']  # discovery start
    clocks = hi[1:] if mode == 'gnu' else py
    assert all(r[1] != r[2] and int(r[3]) > 0 and r[4] == 'now_s' for r in clocks), (label, clocks)
    assert any(int(r[3]) >= 2 for r in clocks), (label, 'missed elapsed -> $(now_s) children')
    print(f'EVIDENCE CLOCK: {label} backend={mode} reads={reads} date_hi={len(hi)} date_N={len(nano)} python={len(py)} (one parent selection)')
    return reads, len(hi) + len(nano) - (reads if mode == 'gnu' else 0)

# --- ID-file traversal audit (ttfb-loadtime-badge-payload-preparation) -------
# A kernel inotify observer on the engine's scratch WORK_DIR records every
# open/close of each per-sample ids.* file (and payloads.* scratch), from ANY
# process -- python3, bash read/mapfile, cat... -- so the test counts the
# actual complete reads (open + close-without-write) of each sample's id file,
# per pathname, not interpreter launches or a global total.
import ctypes, ctypes.util, select, struct
IN_CREATE, IN_OPEN, IN_CLOSE_WRITE, IN_CLOSE_NOWRITE, IN_DELETE = 0x100, 0x20, 0x8, 0x10, 0x200
IN_Q_OVERFLOW, IN_ISDIR = 0x4000, 0x40000000
libc_ = ctypes.CDLL(ctypes.util.find_library('c'), use_errno=True)
class IdsAudit:
    def start(self, scratch):
        self.fd = libc_.inotify_init1(os.O_NONBLOCK)
        assert self.fd >= 0, ctypes.get_errno()
        self.dirs, self.live, self.records, self.overflow, self.late = {}, {}, [], False, []
        self._watch(scratch, IN_CREATE)
        self.done = threading.Event()
        self.thread = threading.Thread(target=self._loop, daemon=True)
        self.thread.start()
    def _watch(self, path, mask):
        wd = libc_.inotify_add_watch(self.fd, str(path).encode(), mask)
        if wd >= 0:
            self.dirs[wd] = pathlib.Path(path)
            # Anything already present was created before the observer saw it.
            self.late += [p.name for p in pathlib.Path(path).glob('ids.*')]
    def _drain(self):
        while True:
            try:
                buf = os.read(self.fd, 65536)
            except BlockingIOError:
                return
            off = 0
            while off < len(buf):
                wd, mask, _, ln = struct.unpack_from('iIII', buf, off)
                name = buf[off + 16:off + 16 + ln].split(b'\0', 1)[0].decode()
                off += 16 + ln
                if mask & IN_Q_OVERFLOW:
                    self.overflow = True
                    continue
                parent = self.dirs.get(wd)
                if parent is None:
                    continue
                if mask & IN_ISDIR and mask & IN_CREATE and name.startswith('tmp.'):
                    self._watch(parent / name, IN_CREATE | IN_OPEN | IN_CLOSE_WRITE | IN_CLOSE_NOWRITE | IN_DELETE)
                    continue
                if not name.startswith(('ids.', 'payloads.')):
                    continue
                path = str(parent / name)
                if mask & IN_CREATE:
                    rec = dict(path=path, events=[])
                    self.records.append(rec)
                    self.live[path] = rec
                rec = self.live.get(path)
                if rec is None:
                    self.late.append(name)
                    continue
                for bit, label in ((IN_OPEN, 'open'), (IN_CLOSE_WRITE, 'write'),
                                   (IN_CLOSE_NOWRITE, 'read'), (IN_DELETE, 'delete')):
                    if mask & bit:
                        rec['events'].append(label)
                if mask & IN_DELETE:
                    del self.live[path]
    def _loop(self):
        while not self.done.is_set():
            select.select([self.fd], [], [], 0.05)
            self._drain()
    def stop(self):
        self.done.set()
        self.thread.join()
        self._drain()
        os.close(self.fd)

def browse_expectations(plan, samples, engine_expiry=False):
    """Engine-order expected per-sample behaviour derived from the fixture plan."""
    exp = []
    spent = False
    for item_type, channel in (('movie', 'movies'), ('episode', 'shows')):
        for flow, sorted_ in (('list_load', False), ('sort_change', True)):
            timed_out = False
            for sample in range(1, samples + 1):
                key = (flow, item_type, sample)
                if timed_out or spent:
                    exp.append(dict(key=key, outcome='skipped'))
                    continue
                spec = plan[channel, sorted_][sample]
                served = spec_ids(channel, sorted_, sample, spec)
                starts = []
                for start in range(0, max(len(served), 1), 200):
                    starts.append(start)
                    if start == spec.get('page_error_at'):
                        break
                page_fail = spec.get('page_error_at') in starts
                parsed = starts[:-1] if page_fail else starts
                # Every parsed page appends its ids EXCEPT one whose id list
                # cannot be extracted (an item without Id).
                appends = len(parsed) - (spec.get('missing_id_at') in parsed)
                e = dict(key=key, ctx=(channel, sorted_, sample), served=served, pages=starts,
                         appends=appends, chunks=[], dom=None, failure=None, timed_out=False)
                if page_fail:
                    e.update(outcome='failed', channel='failed', badge='unreached', reads=0,
                             failure=('page_fetch', '500', 22))
                elif 'missing_id_at' in spec:
                    # ONE preparation traversal finds fewer ids than items:
                    # visible failure, no badge request, no DOM.
                    e.update(outcome='failed', channel='ok', badge='failed', reads=1,
                             failure=('badge_states', '000', 1))
                elif not served:
                    e.update(outcome='success', channel='ok', badge='skipped', reads=0, dom=0)
                else:
                    chunks = [served[o:o + 400] for o in range(0, len(served), 400)]
                    stop = spec.get('badge_error_at') or spec.get('badge_hang_at') or (
                        1 if spec.get('badge_timeout') else None)
                    e.update(channel='ok', reads=1, chunks=chunks[:stop] if stop else chunks)
                    if stop is None:
                        e.update(outcome='success', badge='ok', dom=len(served))
                    elif spec.get('badge_error_at'):
                        e.update(outcome='failed', badge='failed', failure=('badge_states', '500', 22))
                    else:
                        e.update(outcome='failed', badge='failed', failure=('badge_states', '000', 28),
                                 timed_out=True)
                        timed_out = True
                        spent = engine_expiry
                exp.append(e)
    return exp

def check_browse(label, plan, samples, manifest, audit, dom_args, expected_flow_errors, engine_expiry=False):
    """Shared retained/published browse invariants for one LIVE run."""
    exp = browse_expectations(plan, samples, engine_expiry)
    attempted = [e for e in exp if e['outcome'] != 'skipped']
    browse = {(b['flow'], b['item_type'], b['sample_index']): b for b in manifest['browse_samples']}
    assert len(browse) == len(manifest['browse_samples']) == len(exp), (label, manifest['browse_samples'])
    # Exact ordered payloads: each attempted sample sends ITS ids in server
    # order, partitioned 400/400/.../partial, and nothing else.
    badge_by = {}
    for k, got_ids in state_['badges']:
        badge_by.setdefault(k, []).append(got_ids)
    assert set(badge_by) == {e['ctx'] for e in attempted if e['chunks']}, (label, sorted(badge_by))
    for e in attempted:
        assert badge_by.get(e['ctx'], []) == e['chunks'], (label, e['key'], [len(x) for x in badge_by.get(e['ctx'], [])])
    # Exact request ordering per sample: its pages in order, then its badge
    # batches serially; nothing after a failed page/batch within the sample.
    order = [o for o in state_['order'] if o[0] is not None]
    blocks = []
    for ctx, kind, n in order:
        if not blocks or blocks[-1][0] != ctx:
            blocks.append((ctx, []))
        blocks[-1][1].append((kind, n))
    assert [b[0] for b in blocks] == [e['ctx'] for e in attempted], (label, [b[0] for b in blocks])
    for (ctx, seq), e in zip(blocks, attempted):
        assert seq == [('page', s) for s in e['pages']] + [('badge', len(c)) for c in e['chunks']], (label, e['key'], seq)
    # DOM totals: one materialisation per sample that reached it, with exactly
    # its item count (0 for an empty list); none after any failure.
    assert dom_args == [str(e['dom']) for e in attempted if e['dom'] is not None], (label, dom_args)
    # One parser per successfully fetched page (ttfb-loadtime-page-parse-residual).
    launches = (browse_dir / 'page-parses').read_text().splitlines()
    assert all(len(l.split()) == 1 for l in launches), launches
    assert len(set(launches)) == len(launches), launches
    assert len(launches) == sum(len(e['pages']) - (e['channel'] == 'failed') for e in attempted), (label, len(launches))
    # ID preparation: per sample pathname, exactly ONE complete traversal of
    # the id file for a nonempty sample that reached the badge stage -- never
    # one per badge batch -- and none for empty lists or late-page failures.
    assert not audit.overflow and not audit.late, (label, 'audit missed events', audit.late)
    id_recs = [r for r in audit.records if pathlib.Path(r['path']).name.startswith('ids.')]
    assert len(id_recs) == len(attempted), (label, len(id_recs), len(attempted))
    for rec, e in zip(id_recs, attempted):
        want = ['open', 'write'] * (1 + e['appends']) + ['open', 'read'] * e['reads'] + ['delete']
        assert rec['events'] == want, (label, e['key'], 'id-file traversal', rec['events'].count('read'),
                                       'reads, expected', e['reads'], rec['events'])
    # Bounded scratch: the one prepared-payload file per traversal is deleted.
    pay_recs = [r for r in audit.records if pathlib.Path(r['path']).name.startswith('payloads.')]
    assert len(pay_recs) == sum(e['reads'] for e in attempted), (label, pay_recs)
    assert all(r['events'][-1] == 'delete' and r['events'].count('delete') == 1 for r in pay_recs), pay_recs
    # Retained per-sample evidence: stage statuses, page/batch counts and the
    # additive per-sample reconciliation.
    components = ('channel_items', 'badge_states', 'dom_materialise')
    for e in exp:
        b = browse[e['key']]
        assert b['scope'] == {'movie': 'movies_root', 'episode': 'shows_root'}[e['key'][1]], b
        if e['outcome'] == 'skipped':
            assert b['outcome'] == 'skipped' and b['total_seconds'] is None and all(
                s['status'] == 'skipped' and s['seconds'] is None for s in b['stages'].values()), (label, b)
            continue
        assert b['outcome'] == e['outcome'], (label, e['key'], b)
        st = b['stages']
        assert st['channel_items']['status'] == e['channel'] and st['channel_items']['pages'] == len(e['pages']), (label, b)
        assert st['badge_states']['status'] == e['badge'] and st['badge_states']['batches'] == len(e['chunks']), (label, b)
        assert st['dom_materialise']['status'] == ('ok' if e['dom'] is not None else 'unreached'), (label, b)
        for s in st.values():
            assert (s['seconds'] is None) == (s['status'] in ('unreached', 'skipped')), (label, b)
        if e['failure'] and e['failure'][2] == 1:
            assert st['badge_states']['seconds'] == 0, (label, 'preparation is not a badge request', b)
        measured = sum(st[c]['seconds'] or 0 for c in components)
        assert st['residual']['seconds'] >= 0, b
        assert abs(b['total_seconds'] - measured - st['residual']['seconds']) <= 1e-5, (label, b)
    failures = sorted((f['flow'], f['item_type'], f['sample_index'], f['stage'], f['http_status'], f['curl_exit_code'])
                      for f in manifest['failures'] if f['flow'] in ('list_load', 'sort_change'))
    assert failures == sorted(e['key'] + e['failure'] for e in attempted if e['failure']), (label, manifest['failures'])
    assert not [f for f in manifest['failures'] if f['flow'] not in ('list_load', 'sort_change')], manifest['failures']
    # Publication: the complete 12-tuple batch with exact runs/errors, list
    # error attribution, and browse-stage families matching retained evidence.
    payload, = [b for p_, b in state_['puts'] if p_.endswith('/phantom-loadtime')]
    pub = dict(line.split() for line in payload.splitlines() if line and not line.startswith('#'))
    for flow in flows:
        for item_type in ('movie', 'episode'):
            lbl = f'{{flow="{flow}",item_type="{item_type}",color="green"}}'
            assert pub[f'phantom_loadtime_runs_total{lbl}'] == str(samples), (label, flow, item_type)
            assert pub[f'phantom_loadtime_errors_total{lbl}'] == str(expected_flow_errors.get((flow, item_type), 0)), \
                (label, flow, item_type, pub[f'phantom_loadtime_errors_total{lbl}'])
            seconds = float(pub[f'phantom_loadtime_seconds{lbl}'])
            assert math.isfinite(seconds) and seconds >= 0, (label, flow, item_type)
    assert len([k for k in pub if k.startswith('phantom_loadtime_seconds{')]) == 12, (label, 'batch not complete')
    # All twelve published medians/runs/errors reconcile to the engine's raw
    # sample log, INCLUDING zero-duration skips; browse samples additionally
    # reconcile to the retained manifest (never median-of-stage-medians).
    logged = re.findall(r'flow=(\w+) item_type=(\w+) median_s=([0-9.]+) runs=(\d+) errors=(\d+) samples=\[([^\]]+)\]', state_['output'])
    assert len(logged) == 12 and len({(r[0], r[1]) for r in logged}) == 12, (label, logged)
    for flow, item_type, med, runs, errors, raw in logged:
        ds = [float(d) for d in raw.split()]
        assert len(ds) == samples and all(math.isfinite(d) and d >= 0 for d in ds), (label, raw)
        lbl = f'{{flow="{flow}",item_type="{item_type}",color="green"}}'
        assert pub[f'phantom_loadtime_seconds{lbl}'] == med == f'{statistics.median(ds):.6f}', (label, flow, raw)
        assert pub[f'phantom_loadtime_runs_total{lbl}'] == runs, (label, flow, runs)
        assert pub[f'phantom_loadtime_errors_total{lbl}'] == errors, (label, flow, errors)
        if flow in ('list_load', 'sort_change'):
            assert ds == [browse[flow, item_type, s]['total_seconds'] or 0 for s in range(1, samples + 1)], (label, flow, raw)
            assert all(d > 0 for d, e in zip(ds, [e for e in exp if e['key'][:2] == (flow, item_type)])
                       if e['outcome'] != 'skipped'), (label, raw)
        else:
            assert all(d == 0 if engine_expiry else d > 0 for d in ds), (label, flow, raw)
    # The genuine guard still seeds only healthy series. Failed/skipped flows
    # cannot ratchet from a short failure or a zero median.
    ceilings = json.loads(thresholds.read_text())['scenarios']
    for c in ceilings:
        failed = expected_flow_errors.get((c['flow'], c['backend']), 0)
        assert (c['threshold_ms'] == 0) if failed else (c['threshold_ms'] > 0), (label, c, failed)
    list_errs = {}
    for e in attempted:
        if e['failure']:
            k = (e['key'][0], e['key'][1], e['failure'][0], e['failure'][1])
            list_errs[k] = list_errs.get(k, 0) + 1
    pub_errs = {k: v for k, v in pub.items() if k.startswith('phantom_loadtime_list_errors_total{')}
    assert pub_errs == {f'phantom_loadtime_list_errors_total{{flow="{f}",item_type="{it}",stage="{s}",http_code="{h}"}}': str(v)
                        for (f, it, s, h), v in list_errs.items()}, (label, pub_errs, list_errs)
    expected_sums, expected_counts = {}, {}
    for (flow, item_type, _), b in browse.items():
        outcome = 'success' if b['outcome'] == 'success' else 'failed'
        for stage, s in list(b['stages'].items()) + [('total', dict(status=b['stages']['residual']['status'], seconds=b['total_seconds']))]:
            labels = f'flow="{flow}",item_type="{item_type}",scope="{b["scope"]}",stage="{stage}",outcome="{outcome}"'
            ck = f'phantom_loadtime_browse_stage_samples_total{{{labels},status="{s["status"]}",color="green"}}'
            expected_counts[ck] = expected_counts.get(ck, 0) + 1
            if s['seconds'] is not None:
                sk = f'phantom_loadtime_browse_stage_seconds_sum{{{labels},color="green"}}'
                expected_sums[sk] = expected_sums.get(sk, 0.0) + s['seconds']
    browse_records = {k: v for k, v in pub.items() if k.startswith('phantom_loadtime_browse_stage_')}
    assert set(browse_records) == set(expected_sums) | set(expected_counts), (label, set(browse_records) ^ (set(expected_sums) | set(expected_counts)))
    for k, v in expected_counts.items():
        assert int(browse_records[k]) == v, (label, k, browse_records[k], v)
    for k, v in expected_sums.items():
        assert abs(float(browse_records[k]) - v) <= 1e-5 * 4, (label, k, browse_records[k], v)
    # Population sums ARE additive: stage sums reconcile to the total sum.
    for flow in ('list_load', 'sort_change'):
        for item_type, scope in (('movie', 'movies_root'), ('episode', 'shows_root')):
            for outcome in ('success', 'failed'):
                labels = f'flow="{flow}",item_type="{item_type}",scope="{scope}",stage="%s",outcome="{outcome}",color="green"'
                total = browse_records.get('phantom_loadtime_browse_stage_seconds_sum{' + labels % 'total' + '}')
                if total is None:
                    continue
                parts = sum(float(browse_records.get('phantom_loadtime_browse_stage_seconds_sum{' + labels % st + '}', 0))
                            for st in components + ('residual',))
                assert abs(float(total) - parts) <= 1e-5 * 12, (label, flow, item_type, outcome, total, parts)
    assert not any('episode_nav' in k or 'scope="episode' in k for k in browse_records), 'Shows-root mislabelled'
    return browse, exp

def browse_run(name, plan, dom_delays, samples, **overrides):
    with lock_:
        state_.update(ctx=None, ctx_key=None, plan=plan, sample={}, puts=[], badges=[], order=[], requests=[])
    for f in ('dom-count', 'dom-args', 'page-parses', 'clock-trace'):
        (browse_dir / f).unlink(missing_ok=True)
    (browse_dir / 'dom-delays').write_text(''.join(f'{d}\n' for d in dom_delays))
    seed()
    audit = IdsAudit()
    result, manifest, _, _, logs = run(name, directory=browse_dir / 'evidence', audit=audit,
        PATH=str(browse_bin) + os.pathsep + base_env['PATH'],
        PHANTOM_REPO_ROOT=str(root),
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(browse_dir / 'evidence'),
        BASH_ENV=str(clock_env), CLOCK_TRACE=str(browse_dir / 'clock-trace'),
        CLOCK_MODE=overrides.pop('CLOCK_MODE', 'gnu'),
        PHANTOM_LOADTIME_SAMPLES=str(samples), **overrides)
    assert result.returncode == 0, (result.stdout, result.stderr)
    stages(manifest, dict(discovery=0, measure=0, push=0, guard=manifest['stages']['guard']['exit_code']))
    assert manifest['stages']['guard']['exit_code'] in (0, 3), manifest  # 3 = reported breach, not a failure
    dom_args = (browse_dir / 'dom-args').read_text().splitlines() if (browse_dir / 'dom-args').exists() else []
    assert (int((browse_dir / 'dom-count').read_text()) if dom_args else 0) == len(dom_args)
    state_['output'] = (logs / 'output').read_text()
    return manifest, audit, dom_args, logs

root = tmp / 'browse-checkout'
sha = checkout('browse stage fixture')
try:
    # --- run A: isolated/mixed stage timing over 450-id samples -------------
    manifest, audit, dom_args, _ = browse_run('browse-stages', plan_a, dom_delays_a, 3,
        PHANTOM_LOADTIME_REQUEST_TIMEOUT_SECONDS=str(REQUEST_TIMEOUT))
    assert len(dom_args) == len(dom_delays_a), dom_args
    browse, exp = check_browse('A', plan_a, 3, manifest, audit, dom_args,
                               {('list_load', 'episode'): 3, ('sort_change', 'movie'): 1})
    check_clock('A', 'gnu', exp, 3)
    components = ('channel_items', 'badge_states', 'dom_materialise')
    for b in browse.values():
        if b['outcome'] != 'skipped':
            assert 0 <= b['stages']['residual']['seconds'] < 1.5, b
        if b['outcome'] == 'success':
            assert b['stages']['channel_items']['pages'] == 3 and b['stages']['badge_states']['batches'] == 2, b
    sec = lambda key, stage: browse[key]['stages'][stage]['seconds']
    # Each phase must include the delay actually imposed in THAT sample.
    # Do not subtract a separate undelayed sample: process scheduling / node
    # startup there is unrelated noise, not part of this sample's delay.
    # Exact per-sample and published additive accounting above also prevents
    # moving these costs into residual or double-charging another component.
    # Per-sample misattribution guard: every OTHER component of the SAME
    # sample served only undelayed requests (2 badge batches / 3 pages / one
    # DOM launch), so it must stay below ONE delayed unit of the delayed
    # stage; charging even a single delayed request to the wrong component
    # fails, independently of any other sample's noise.
    unit = dict(channel_items=PAGE_DELAY, badge_states=BADGE_DELAY, dom_materialise=DOM_DELAY)
    for key, stage, added in ((('list_load', 'movie', 1), 'channel_items', 3 * PAGE_DELAY),
                              (('list_load', 'movie', 2), 'badge_states', 2 * BADGE_DELAY),
                              (('list_load', 'movie', 3), 'dom_materialise', DOM_DELAY)):
        assert sec(key, stage) >= added, (key, stage, browse[key])
        for other in components:
            if other != stage:
                assert sec(key, other) < unit[stage], (key, other, 'misattributed delay', browse[key])
    # Mixed costs in one sample.
    mixed = ('sort_change', 'movie', 1)
    for stage, added in (('channel_items', 0.3), ('badge_states', 0.4), ('dom_materialise', 0.3)):
        assert sec(mixed, stage) >= added, (stage, browse[mixed])
    # Badge timeout on the Shows-root list: badge failed at the request budget,
    # DOM unreached, remaining samples explicitly skipped (fail-fast preserved).
    to = browse['list_load', 'episode', 1]
    assert REQUEST_TIMEOUT - 0.05 <= to['stages']['badge_states']['seconds'] < REQUEST_TIMEOUT + 1.0, to
    print('EVIDENCE PASS: LIVE browse stages over real HTTP: isolated page/badge/DOM delays, mixed costs, late-page error, badge timeout+skips reconcile per sample and in the published PUT')

    # --- run B: badge payload preparation (ttfb-loadtime-badge-payload-preparation)
    # Both roots, list AND sort, distinct per-sample populations: empty, small
    # single-page, exact-400, multi-page/multi-batch with partial final batch,
    # late-page failure, unextractable-id preparation failure, late badge
    # failure, and LIST-deadline exhaustion mid fan-out (+ fail-fast skip).
    LIST_DEADLINE = 15.0
    plan_b = {
        ('movies', False): {1: dict(tag='b', items=0), 2: dict(tag='b', items=3),
                            3: dict(tag='b', items=1203), 4: dict(tag='b', items=650, missing_id_at=400)},
        ('movies', True): {1: dict(tag='b', items=400), 2: dict(tag='b', items=1601),
                           3: dict(tag='b', items=650, page_error_at=600), 4: dict(tag='b', items=801, badge_error_at=2)},
        ('shows', False): {1: dict(tag='b', items=2), 2: dict(tag='b', items=999),
                           3: dict(tag='b', items=650, page_error_at=400), 4: dict(tag='b', items=0)},
        ('shows', True): {1: dict(tag='b', items=1201), 2: dict(tag='b', items=17),
                          3: dict(tag='b', items=900, badge_hang_at=2, hang_seconds=LIST_DEADLINE + 25),
                          4: dict(tag='b', items=5)},
    }
    manifest, audit, dom_args, logs = browse_run('browse-payloads', plan_b, [], 4,
        PHANTOM_LOADTIME_REQUEST_TIMEOUT_SECONDS='30',
        PHANTOM_LOADTIME_LIST_TIMEOUT_SECONDS=str(LIST_DEADLINE), wall=900)
    browse, exp = check_browse('B', plan_b, 4, manifest, audit, dom_args,
        {('list_load', 'movie'): 1, ('sort_change', 'movie'): 2, ('list_load', 'episode'): 1,
         ('sort_change', 'episode'): 2})
    check_clock('B', 'gnu', exp, 4)
    out = (logs / 'output').read_text()
    assert 'flow=list_load item_type=movie badge payload preparation failed rc=1' in out, out
    assert '# badge payload preparation: 450 ids for 650 items' in out, out
    # Deadline exhaustion: the hung 2nd batch is abandoned at the sample's
    # LIST deadline (well inside the 30s request timeout); no 3rd batch, no
    # DOM, and the flow's last sample is skipped.
    dl = browse['sort_change', 'episode', 3]
    assert LIST_DEADLINE - 0.5 <= dl['total_seconds'] < LIST_DEADLINE + 5, dl
    assert dl['stages']['badge_states']['batches'] == 2 and dl['stages']['dom_materialise']['status'] == 'unreached', dl
    assert browse['sort_change', 'episode', 4]['outcome'] == 'skipped', browse['sort_change', 'episode', 4]
    covered = {(e['key'][0], e['key'][1]) for e in exp if e['outcome'] == 'success' and len(e['chunks']) >= 3
               and len(e['chunks'][-1]) < 400}
    assert covered == {(f, it) for f in ('list_load', 'sort_change') for it in ('movie', 'episode')}, covered
    print('EVIDENCE PASS: badge payloads prepared by ONE id-file traversal per sample (not per batch): exact ordered 400-partitions and DOM totals for both roots, list+sort, small/empty/multi-batch; late page/badge, prep error and deadline send nothing further; 12-tuple and stage reconciliation')
    # Repeat the late-page/badge/preparation/list-deadline cases on the Python
    # fallback too: it must preserve failure attribution and fail-fast skips.
    manifest, audit, dom_args, logs = browse_run('browse-payloads-python', plan_b, [], 4,
        CLOCK_MODE='unsupported', PHANTOM_LOADTIME_REQUEST_TIMEOUT_SECONDS='30',
        PHANTOM_LOADTIME_LIST_TIMEOUT_SECONDS=str(LIST_DEADLINE), wall=900)
    browse, exp = check_browse('B-python', plan_b, 4, manifest, audit, dom_args,
        {('list_load', 'movie'): 1, ('sort_change', 'movie'): 2, ('list_load', 'episode'): 1,
         ('sort_change', 'episode'): 2})
    check_clock('B-python', 'unsupported', exp, 4)
    dl = browse['sort_change', 'episode', 3]
    assert LIST_DEADLINE - 0.5 <= dl['total_seconds'] < LIST_DEADLINE + 5, dl

    # --- Clock backend matrix: same real wrapper/HTTP/DOM/publisher/guard ----
    # Both list+sort roots at small and larger multi-page/multi-batch sizes;
    # increase sample count as well, so caching per sample cannot pass.
    for mode in ('gnu', 'unsupported', 'probe-fail', 'nano-fail'):
        counts = []
        for size, samples in ((3, 1), (803, 2)):
            plan = {(ch, sort): {s: dict(tag=mode, items=size + (ch == 'shows'), page=0.03, badge=0.04)
                                for s in range(1, samples + 1)}
                    for ch in ('movies', 'shows') for sort in (False, True)}
            label = f'clock-{mode}-{size}'
            manifest, audit, dom_args, logs = browse_run(label, plan, [0.1] * (4 * samples), samples, CLOCK_MODE=mode)
            browse, exp = check_browse(label, plan, samples, manifest, audit, dom_args, {})
            counts.append(check_clock(label, mode, exp, samples))
            # Absolute lower bounds from deliberately delayed work, not a
            # flaky before/after speed threshold. Python fallback must measure
            # actual elapsed wall time too, not just return finite constants.
            for b in browse.values():
                st = b['stages']
                assert st['channel_items']['seconds'] >= 0.03 * st['channel_items']['pages'], (label, b)
                assert st['badge_states']['seconds'] >= 0.04 * st['badge_states']['batches'], (label, b)
                assert st['dom_materialise']['seconds'] >= 0.1, (label, b)
        assert counts[1][0] > counts[0][0] and counts[1][1] == counts[0][1], (mode, counts)

    # Actual engine monotonic expiry during HTTP, not a fake clock or helper
    # test. The first list's second badge outlives the ENGINE deadline; all
    # remaining samples AND flows must skip without HTTP or DOM work.
    for mode in ('gnu', 'unsupported'):
        label = f'clock-engine-expiry-{mode}'
        plan = {('movies', False): {1: dict(tag='expiry', items=900, badge_hang_at=2, hang_seconds=45)}}
        manifest, audit, dom_args, logs = browse_run(label, plan, [], 3, CLOCK_MODE=mode,
            # Wrapper derives the 15s inner budget from this 30s hard wall.
            PHANTOM_LOADTIME_MEASURE_TIMEOUT_SECONDS='30', PHANTOM_LOADTIME_LIST_TIMEOUT_SECONDS='30',
            PHANTOM_LOADTIME_REQUEST_TIMEOUT_SECONDS='30')
        browse, exp = check_browse(label, plan, 3, manifest, audit, dom_args,
                                  {(f, it): 3 for f in flows for it in ('movie', 'episode')}, engine_expiry=True)
        check_clock(label, mode, exp, 3, engine_expiry=True)
        assert len(state_['requests']) == 7 + 5 + 2, (label, state_['requests'])  # discovery + pages + badges
        assert not any(urlsplit(p).path.startswith(('/Items/', '/Videos/')) for _, p in state_['requests']), state_['requests']
        assert not dom_args and sum(b['outcome'] == 'skipped' for b in browse.values()) == 11, (label, browse)
        assert manifest['stages']['guard']['exit_code'] == 0, manifest

    # A selected GNU clock that later fails must remain a visible harness
    # failure, never a fabricated timestamp or silent per-read re-selection.
    with lock_:
        state_.update(puts=[], requests=[], badges=[], order=[])
    seed()
    (browse_dir / 'clock-trace').unlink()
    result, manifest, _, _, logs = run('clock-read-failure', directory=browse_dir / 'evidence',
        PATH=str(browse_bin) + os.pathsep + base_env['PATH'], PHANTOM_REPO_ROOT=str(root),
        PHANTOM_LOADTIME_EVIDENCE_DIR=str(browse_dir / 'evidence'), BASH_ENV=str(clock_env),
        CLOCK_TRACE=str(browse_dir / 'clock-trace'), CLOCK_MODE='read-fail')
    assert result.returncode != 0 and 'clock fixture: date read failed' in result.stderr, result
    stages(manifest, dict(discovery=0, measure=1))
    assert not manifest.get('browse_samples') and not state_['badges'], manifest
    assert not any(p.endswith('/phantom-loadtime') for p, _ in state_['puts']), state_['puts']
    print('EVIDENCE PASS: cached GNU/Python clocks across child substitutions: bounded parent probes independent of pages/batches/samples; delayed HTTP/DOM, exact 12 medians/runs/errors, payloads and stage populations; engine expiry sends no later requests/DOM; clock failure stays visible; real guard unchanged')
finally:
    hang_.set()
    server.shutdown()
assert not discovery_errors, f'{len(discovery_errors)}/{discovery_cases} discovery fixtures failed (see EVIDENCE FAIL above)'
print(f'EVIDENCE PASS: {discovery_cases} discovery fixtures retain exact sanitized reasons/status, validated prefix, no timing/push, and clean scratch')
PY
then
    ok "retained run evidence through real daily wrapper/engine/emitter/guard"
else
    bad "retained run evidence integration"
fi

printf '\n%d passed, %d failed\n' "$pass_count" "$fail_count"
[ "$fail_count" -eq 0 ]
