#!/usr/bin/env python3
"""Live leg: real disposable Prowlarr against the cluster named by the labelled
runtime site Secret (no arguments). Runs the launcher twice with the independent
smoke callback — once passing, once with an injected callback failure — and
asserts from the receipts AND fresh cluster reads that owned resources are gone,
the inactive config is restored, and production invariants are unchanged.
"""
import json
import os
import subprocess
import sys
import tempfile

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
LAUNCHER = os.path.join(ROOT, "tools", "ci", "p13-isolated-indexer-rig")
SMOKE = os.path.join(ROOT, "tools", "ci", "p13-isolated-indexer-rig-smoke")
sys.path.insert(0, os.path.join(ROOT, "tools", "ci"))
import p13_isolated_indexer_rig as m  # noqa: E402


def run(case, extra, want_rc):
    receipt = os.path.join(tempfile.mkdtemp(prefix="p13-rig-live-"), "receipt.json")
    proc = subprocess.run([LAUNCHER, "--receipt", receipt, "--", SMOKE] + extra, timeout=3600)
    rep = json.load(open(receipt))
    print(f"live[{case}]: rc={proc.returncode} result={rep['result']} run={rep['run_id']} receipt={receipt}", flush=True)
    m.require(proc.returncode == want_rc, f"{case}: launcher exit {proc.returncode}, wanted {want_rc}: {rep.get('error')}")
    c = rep["cleanup"]
    for step in ("restore_inactive_config", "health_rows", "owned_resources", "journal", "production_invariants"):
        m.require(step in c and not str(c[step]).startswith("FAILED"), f"{case}: cleanup step {step}: {c.get(step)}")
    m.require(c["restore_inactive_config"] == "restored", f"{case}: inactive config not restored")
    m.require(rep["invariants"].get("unchanged") is True
              and rep["invariants"]["before"] == rep["invariants"]["after"], f"{case}: production invariants changed")
    m.require(rep["identity"]["identity_basis"].startswith("role+pod uid"), f"{case}: identity not pod/CD bound")
    return rep


def main():
    ok = run("success", [], 0)
    failed = run("injected-callback-failure", ["--fail"], 1)
    m.require(failed["callback_exit"] == 1, "failure case did not fail in the callback")
    # Independent post-hoc reads (not the launcher's own bookkeeping).
    site = m.load_site(lambda ns: m.Kube(ns or "default"), None)
    kube = m.Kube(site["namespace"])
    for kind in ("job", "service", "secret", "pod"):
        left = kube.get(kind, selector=m.RUN_LABEL)["items"]
        m.require(not left, f"owned {kind} left behind: {[o['metadata']['name'] for o in left]}")
    m.require(not kube.exists("secret", m.JOURNAL), "rig journal left behind")
    for rep in (ok, failed):
        print(f"live: {rep['run_id']} upstreams={rep['upstreams']['indexers']} "
              f"skipped_credentialed={rep['upstreams']['skipped_credentialed']} "
              f"shared_server_id={rep['identity']['shared_server_id']} "
              f"alias_url={rep['isolation']['inactive_original_url_aliases_shared']} "
              f"active_snapshot={rep['invariants']['after']['active_snapshot'][:16]} "
              f"shared_prowlarr={rep['invariants']['after']['shared_prowlarr']['sha256'][:16]}", flush=True)
    print("live: PASS (rig lifecycle only; not P13 latency/playback acceptance)")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except m.RigError as e:
        print(f"live: FAIL: {e}")
        sys.exit(1)
