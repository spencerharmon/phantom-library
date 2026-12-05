#!/usr/bin/env python3
"""p0-intent-bounded-probing gate: real PostgreSQL DB/worker tests (>4M rows),
live REST intent rig, then isolated movie/episode 35/36 parity. No skips."""
import importlib.util
import json
import os
from pathlib import Path
import platform
import shutil
import signal
import subprocess
import tempfile
import xml.etree.ElementTree as ET

REPO = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("parity", REPO / "tools/rig-scenarios/isolated-playback-rig.py")
parity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(parity)
root = Path(os.environ.get("PHANTOM_TEST_RESULTS") or tempfile.mkdtemp(prefix="p0-intent-probing-"))
root.mkdir(parents=True, exist_ok=True)
env = os.environ.copy()
# Always build THIS checkout; an ambient prebuilt plugin is not evidence.
for key in ("PHANTOM_PARITY_PLUGIN", "PHANTOM_PARITY_SERVER"):
    env.pop(key, None)
    os.environ.pop(key, None)
env.update(MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1", PHANTOM_TEST_RESULTS=str(root))
(root / "hardware.json").write_text(json.dumps({"platform": platform.platform(), "cpu_count": os.cpu_count(),
    "host_physical_memory_bytes": os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES"),
    "postgres_container_shared_memory_bytes": 256 * 1024 * 1024}, indent=2))
# Exact accounting: every selected class must run every test; nothing skipped.
EXPECTED = {"IntentBoundedProbingPostgresTests": 2, "AvailabilityClaimsPostgresTests": 2,
            "AvailabilityProbeWorkerTests": 22, "UserActivityYieldWiringTests": 11}
pg = parity.Postgres(root, env.copy())


def terminate(signum, frame):
    raise KeyboardInterrupt(f"terminated by signal {signum}")


signal.signal(signal.SIGTERM, terminate)
try:
    server, built_plugin = parity.build(root, env)
    plugin = root / "candidate"
    shutil.copytree(built_plugin, plugin)
    (root / "candidate-identity.json").write_text(json.dumps({p.name: parity.sha(p) for p in plugin.glob("*.dll")}, indent=2))
    shutil.copytree(REPO / "tests", root / "build/tests", ignore=shutil.ignore_patterns("bin", "obj"))
    pg.open()
    env["PHANTOM_TEST_POSTGRES_DSN"] = (f"Host={pg.env['PGHOST']};Port={pg.env['PGPORT']};"
        f"Username={pg.env['PGUSER']};Password={pg.env['PGPASSWORD']};Database={pg.database}")
    with (root / "dotnet-test.log").open("w") as log:
        parity.run(["dotnet", "test", root / "build/tests/Jellyfin.Plugin.PhantomLibrary.Tests/Jellyfin.Plugin.PhantomLibrary.Tests.csproj",
            "-c", "Release", "-m:2", "-p:UseSharedCompilation=false", "-p:CopyLocalLockFileAssemblies=true", "-nodeReuse:false",
            "--filter", "|".join(f"FullyQualifiedName~{c}" for c in EXPECTED),
            "--logger", "trx;LogFileName=intent.trx", "--logger", "console;verbosity=normal", "--results-directory", root],
            env=env, stdout=log, stderr=subprocess.STDOUT)
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    results = ET.parse(root / "intent.trx").findall(".//t:UnitTestResult", ns)
    for cls, count in EXPECTED.items():
        selected = [r for r in results if f".{cls}." in r.attrib["testName"] or r.attrib["testName"].startswith(cls + ".")]
        assert len(selected) == count, (cls, count, len(selected))
    assert len(results) == sum(EXPECTED.values()), len(results)
    assert all(r.attrib["outcome"] == "Passed" for r in results), [(r.attrib["testName"], r.attrib["outcome"]) for r in results]
    assert parity.sha(built_plugin / (parity.PLUGIN + ".dll")) == parity.sha(plugin / (parity.PLUGIN + ".dll")), "tests rebuilt a different candidate"
    print(f"PASS PostgreSQL intent/claims/worker + SQLite worker/yield regressions: {len(results)} passed; 0 skipped", flush=True)
    for node in ET.parse(root / "intent.trx").findall(".//t:StdOut", ns):
        print(node.text or "", flush=True)
    pg.close()
    pg = None
    env.update(PHANTOM_PARITY_SERVER=str(server), PHANTOM_PARITY_PLUGIN=str(plugin))
    # Live REST intent flows on a real server + PostgreSQL, then 35/36 parity.
    parity.run(["python3", REPO / "tools/rig-scenarios/isolated-playback-rig.py", "--backend", "postgres", "--suite", "intent"], env=env)
    parity.run(["python3", REPO / "tools/rig-scenarios/isolated-playback-rig.py", "--backend", "postgres"], env=env)
finally:
    if pg is not None:
        pg.close()
    subprocess.run(["dotnet", "build-server", "shutdown"], check=False, env=env)
    print("Evidence retained:", root, flush=True)
