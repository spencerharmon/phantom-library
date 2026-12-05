#!/usr/bin/env python3
"""P13 live acceptance. No fixture mode and no inferred zero for missing telemetry.

All topology/credentials come from JSON runtime config, not this source tree.
The fault listener must be reachable from a DEDICATED rig Prowlarr. It never
changes plugin settings, restarts a server, or touches a production indexer.
"""
import argparse
import contextlib
import datetime as dt
import http.server
import json
import math
import os
from pathlib import Path
import re
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

PLUGIN = "9e7a1f4c2b5d4e8f9a3b7c1d2e5f6a8b"
BASELINE_END = 1795651200  # 2026-11-26T00:00:00Z; previous UTC calendar day
WINDOW = 86400
MIN_SAMPLES = 20


class Failure(RuntimeError):
    pass


def require(condition, message):
    if not condition:
        raise Failure(message)


def stamp(value):
    return dt.datetime.fromtimestamp(value, dt.timezone.utc).isoformat()


def finite(value):
    require(not isinstance(value, bool), "boolean is not a measurement")
    try:
        number = float(value)
    except (ValueError, TypeError):
        raise Failure("invalid numeric measurement") from None
    require(math.isfinite(number) and number >= 0, "non-finite/negative measurement")
    return number


def endpoint(url):
    parsed = urllib.parse.urlsplit(url)
    require(parsed.scheme in ("http", "https") and parsed.hostname
            and not parsed.username and not parsed.password
            and not parsed.query and not parsed.fragment, "invalid runtime endpoint")
    return url.rstrip("/")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise Failure("redirect refused (auth must not leave the configured origin)")


class API:
    def __init__(self, url, headers=None):
        self.url = endpoint(url)
        self.headers = headers or {}
        self.opener = urllib.request.build_opener(NoRedirect())

    def call(self, path, method="GET", body=None, timeout=35):
        request = urllib.request.Request(self.url + path, method=method,
                                         headers={**self.headers, "Content-Type": "application/json"},
                                         data=None if body is None else json.dumps(body).encode())
        try:
            with self.opener.open(request, timeout=timeout) as response:
                data = response.read()
                require(response.status in (200, 201, 204), "unexpected HTTP success status")
                return json.loads(data) if data else None
        except urllib.error.HTTPError as error:
            # Never print response/request bodies: config APIs contain credentials.
            code = error.code
            error.close()
            raise Failure(f"HTTP {code} for {method} {urllib.parse.urlsplit(path).path}") from None
        except (OSError, ValueError) as error:
            raise Failure(f"{method} {urllib.parse.urlsplit(path).path}: {type(error).__name__}") from None


def vector(api, query, at, report, name, nonempty=True):
    payload = api.call("/api/v1/query?" + urllib.parse.urlencode({"query": query, "time": str(at)}))
    report.setdefault("queries", {})[name] = {"query": query, "time": at, "response": payload}
    require(isinstance(payload, dict) and payload.get("status") == "success" and not payload.get("warnings")
            and not payload.get("infos"), f"{name}: unsuccessful/annotated Prometheus response")
    data = payload.get("data", {})
    require(isinstance(data, dict) and data.get("resultType") == "vector" and isinstance(data.get("result"), list),
            f"{name}: expected vector")
    rows = data["result"]
    require(not nonempty or rows, f"{name}: NO DATA")
    for row in rows:
        value = row.get("value", [])
        require(len(value) == 2 and finite(value[0]) == at, f"{name}: wrong evaluation time")
        finite(value[1])
    return rows


def scalar(api, query, at, report, name):
    rows = vector(api, query, at, report, name)
    require(len(rows) == 1, f"{name}: expected one aggregate")
    return finite(rows[0]["value"][1])


@contextlib.contextmanager
def mimir_endpoint(config):
    """Yield the Prometheus API base. ``mimir_url`` is used as-is; ``mimir_service``
    ({namespace, service, port, path}) is reached through an owned kubectl
    port-forward (in-cluster Service DNS is not routable from the runner)."""
    url, svc = config.get("mimir_url"), config.get("mimir_service")
    require(bool(url) != bool(svc), "exactly one of mimir_url / mimir_service is required")
    if url:
        yield url
        return
    require(isinstance(svc, dict) and all(isinstance(svc.get(k), str) and svc[k] for k in ("namespace", "service"))
            and type(svc.get("port")) is int and 0 < svc["port"] < 65536, "invalid mimir_service")
    path = svc.get("path", "")
    require(path == "" or re.fullmatch(r"(/[A-Za-z0-9._\-]+)+", path), "invalid mimir_service path")
    cmd = ["kubectl", "--request-timeout=20s"] + (["--context", config["kube_context"]] if config.get("kube_context") else [])
    cmd += ["-n", svc["namespace"], "port-forward", "--address", "127.0.0.1", "svc/" + svc["service"], f":{svc['port']}"]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
    try:
        port, deadline = None, time.monotonic() + 30
        while port is None and time.monotonic() < deadline:
            line = proc.stdout.readline()
            if not line:
                require(proc.poll() is None, "Mimir port-forward exited before it was ready")
                continue
            found = re.search(r"127\.0\.0\.1:(\d+) ->", line)
            port = int(found.group(1)) if found else None
        require(port, "Mimir port-forward did not start")
        threading.Thread(target=proc.stdout.read, daemon=True).start()
        yield f"http://127.0.0.1:{port}{path}"
    finally:
        with contextlib.suppress(ProcessLookupError):
            os.killpg(proc.pid, signal.SIGTERM)
        with contextlib.suppress(subprocess.TimeoutExpired):
            proc.wait(timeout=10)
        proc.stdout.close()
        proc.stderr.close()


def history(config, report, now=None):
    """Same job-wide ratio/window as phantom-library-live; NOT causal attribution."""
    with mimir_endpoint(config) as url:
        return _history(config, report, url, now)


def _history(config, report, mimir_url, now=None):
    now = int(time.time()) if now is None else now
    end = int(config.get("post_end", now))
    loaded = int(config["loaded_at"])
    require(0 < loaded <= end <= now, "invalid/future delivery or evaluation time")
    require(now - end <= 120, "post evaluation is stale; measure the current window")
    job = config["metric_job"]
    require(isinstance(job, str) and job, "metric_job is required")
    selector = "job=" + json.dumps(job)
    api = API(mimir_url, config.get("mimir_headers"))
    report["windows"] = {"baseline": [stamp(BASELINE_END - WINDOW), stamp(BASELINE_END)],
                         "post": [stamp(end - WINDOW), stamp(end)], "loaded_at": stamp(loaded)}
    values = {}
    for name, at in (("baseline", BASELINE_END), ("post", end)):
        values[name] = {}
        for kind, extra in (("attempts", ""), ("no_candidate", ',cause="no_candidate"')):
            q = f"sum(increase(phantom_playback_outcome_total{{{selector}{extra}}}[1d] @ {at}))"
            values[name][kind] = scalar(api, q, end, report, f"{name}_{kind}")
        attempts = values[name]["attempts"]
        failures = values[name]["no_candidate"]
        require(failures <= attempts, f"{name}: failures exceed attempts")
        values[name]["share"] = failures / attempts if attempts > 0 else None
    report["playback"] = values
    # Query P13 instruments even on an immature post window; retain diagnostics,
    # but these observations can never turn incomplete playback history into PASS.
    metrics = {
        "requests": f"sum by (indexer,status) (increase(phantom_indexer_requests_total{{{selector}}}[1d]))",
        "candidates": f"sum by (indexer) (increase(phantom_indexer_candidates_total{{{selector}}}[1d]))",
        "budget": f"sum by (item_type,le) (increase(phantom_indexer_search_budget_expired_candidates_bucket{{{selector}}}[1d]))",
        "health": f"sum by (status) (increase(phantom_indexer_health_total{{{selector}}}[1d]))",
        "indexer_p95_ms": 'histogram_quantile(0.95, sum by (le,indexer) (rate('
            f'phantom_indexer_request_duration_ms_bucket{{{selector},status!~"abstain|skip_.*"}}[1d])) '
            f'and on (indexer) (sum by (indexer) (rate(phantom_indexer_request_duration_ms_count'
            f'{{{selector},status!~"abstain|skip_.*"}}[1d])) > 0))',
    }
    for name, query in metrics.items():
        vector(api, query, end, report, name)
    require(end - WINDOW >= loaded, "INSUFFICIENT HISTORY: full post-deploy 24h window has not elapsed")
    require(values["baseline"]["attempts"] > 0, "baseline: zero attempts")
    # Six attempts is the observed baseline size, not a significance claim.
    # Require at least as much post exposure; never accept an idle zero/zero window.
    require(values["post"]["attempts"] >= values["baseline"]["attempts"],
            "INSUFFICIENT HISTORY: fewer post-deploy attempts than baseline")
    require(values["post"]["share"] < values["baseline"]["share"],
            "no_candidate share did not decrease")


def p95(samples):
    require(len(samples) >= MIN_SAMPLES, "at least 20 real samples per item type required")
    numbers = sorted(finite(s) for s in samples)
    return numbers[math.ceil(.95 * len(numbers)) - 1]  # nearest-rank, no interpolation


def candidates(payload, kind, external_id):
    require(isinstance(payload, dict), "search did not return an object")
    # Jellyfin API serialization is PascalCase. Do not silently accept another wire contract.
    require(payload.get("Type") == kind and payload.get("ExternalId") == external_id,
            "search response identity/type mismatch")
    require(not payload.get("ProbeErrorKind"), "source probe reported an error")
    rows = payload.get("Candidates")
    require(isinstance(rows, list) and rows, "search returned no ranked candidates")
    ranks = [row.get("Rank") for row in rows]
    require(all(type(rank) is int and rank > 0 for rank in ranks)
            and ranks == sorted(set(ranks)), "candidate ranks not strictly increasing")
    require(all(re.fullmatch(r"[0-9a-fA-F]{40}", row.get("InfoHash", ""))
                and row.get("Magnet", "").startswith("magnet:?") for row in rows),
            "invalid candidate hash/magnet")
    require(any(row.get("IsRejected") is False for row in rows), "all candidates rejected")
    return len(rows)


CAPS = b'''<?xml version="1.0" encoding="UTF-8"?>
<caps><server version="1.0" title="P13 fault rig"/><limits max="100" default="100"/>
<searching><search available="yes" supportedParams="q"/>
<tv-search available="yes" supportedParams="q,season,ep"/>
<movie-search available="yes" supportedParams="q,imdbid"/></searching>
<categories><category id="2000" name="Movies"/><category id="5000" name="TV"/></categories></caps>'''
# Pre-arm registration answer. Prowlarr's Torznab connection test (run even with
# forceSave) rejects an empty feed, so registration sees one well-formed release.
# It is never served once armed, so it can never become a measured candidate.
REGISTRATION = (b'<?xml version="1.0" encoding="UTF-8"?><rss version="2.0" '
                b'xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel><title>P13 fault rig</title>'
                b'<item><title>P13 fault rig registration probe 2026 1080p</title>'
                b'<guid>p13-fault-rig-registration</guid><pubDate>Thu, 26 Nov 2026 00:00:00 +0000</pubDate>'
                b'<size>1048576</size><link>magnet:?xt=urn:btih:00000000000000000000000000000000000000f1</link>'
                b'<enclosure url="magnet:?xt=urn:btih:00000000000000000000000000000000000000f1" length="1048576" '
                b'type="application/x-bittorrent"/><torznab:attr name="seeders" value="1"/>'
                b'<torznab:attr name="category" value="2000"/></item></channel></rss>')


class FaultServer(http.server.ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, address):
        super().__init__(address, FaultHandler)
        self.armed = False
        self.stop = threading.Event()
        self.lock = threading.Lock()
        self.requests = []
        self.active = 0
        self.prefix = "/" + uuid.uuid4().hex

    def snapshot(self):
        with self.lock:
            return {"active": self.active, "requests": list(self.requests)}


class FaultHandler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass  # URLs can contain Prowlarr's apikey

    def do_GET(self):
        server = self.server
        path = urllib.parse.urlsplit(self.path)
        if not path.path.startswith(server.prefix + "/"):
            self.send_error(404)
            return
        query = urllib.parse.parse_qs(path.query)
        kind = query.get("t", [""])[0]
        if kind == "caps":
            data = CAPS
        elif server.armed:
            with server.lock:
                server.active += 1
                server.requests.append({"started": time.time(), "operation": kind})
            self.connection.settimeout(.25)
            try:
                # No status line or body is sent. Detect client disconnect rather
                # than pretending an already timed-out upstream remains hung.
                while not server.stop.is_set():
                    try:
                        if not self.connection.recv(1):
                            break
                    except socket.timeout:
                        continue
                    except OSError:
                        break
            finally:
                with server.lock:
                    server.active -= 1
            return
        else:
            data = REGISTRATION  # registration/test before arming; never used in measurement
        self.send_response(200)
        self.send_header("Content-Type", "application/xml")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


@contextlib.contextmanager
def fault_listener(config):
    server = FaultServer((config["fault_bind_host"], int(config.get("fault_port", 0))))
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        host = config["fault_advertise_host"]
        require(re.fullmatch(r"[A-Za-z0-9.\-]+", host), "invalid fault_advertise_host (IPv4/DNS)")
        yield server, f"http://{host}:{server.server_port}{server.prefix}"
    finally:
        server.stop.set()
        server.shutdown()
        server.server_close()
        thread.join(timeout=3)


def rig_preflight(config, report):
    rig = API(config["jellyfin_url"], {"X-Emby-Token": config["jellyfin_token"]})
    prod = API(config["production_jellyfin_url"], {"X-Emby-Token": config["production_jellyfin_token"]})
    identity = rig.call("/System/Info/Public")["Id"]
    require(identity == config["rig_server_id"], "rig server identity changed")
    production_id = prod.call("/System/Info/Public")["Id"]
    require(rig.url != prod.url, "refusing production fault injection")
    # Blue/green can share Jellyfin's persisted server ID. Runtime role/Pod UID
    # attestation belongs to the rig launcher; distinct effective Prowlarr settings
    # below are still mandatory and catch aliases to the same Jellyfin process.
    plugins = rig.call("/Plugins")
    require(any(p.get("Name") == "Phantom Library" and p.get("Version") == config["plugin_version"]
                and p.get("Status") == "Active" for p in plugins), "expected plugin is not loaded/active")
    rig_config = rig.call(f"/Plugins/{PLUGIN}/Configuration")
    prod_config = prod.call(f"/Plugins/{PLUGIN}/Configuration")
    # A separate Jellyfin color alone is NOT isolation: both can use one Prowlarr.
    require(endpoint(rig_config["ProwlarrBaseUrl"]) == endpoint(config["prowlarr_internal_url"]),
            "rig does not use the specified Prowlarr")
    require(endpoint(rig_config["ProwlarrBaseUrl"]) != endpoint(prod_config["ProwlarrBaseUrl"])
            and rig_config["ProwlarrApiKey"] != prod_config["ProwlarrApiKey"],
            "refusing fault injection into shared production Prowlarr; use a dedicated rig")
    require(rig_config["ProwlarrApiKey"] == config["prowlarr_token"], "rig Prowlarr key mismatch")
    require(500 <= rig_config["IndexerSearchBudgetMs"] <= 10000, "search budget exceeds acceptance target")
    report["rig"] = {"server_id": identity, "production_server_id": production_id,
                     "plugin_version": config["plugin_version"],
                     "search_budget_ms": rig_config["IndexerSearchBudgetMs"],
                     "discovery_ttl_minutes": rig_config["ProwlarrIndexerDiscoveryTtlMinutes"]}
    return rig


@contextlib.contextmanager
def registered_indexer(api, fault_url, report):
    name = "p13-hung-" + uuid.uuid4().hex
    schemas = api.call("/api/v1/indexer/schema")
    schemas = [s for s in schemas if s.get("implementation") == "Torznab"
               and s.get("name") == "Generic Torznab"]
    require(len(schemas) == 1, "Prowlarr has no unambiguous Torznab schema")
    schema = schemas[0]
    schema.pop("id", None)
    # Prowlarr refuses an indexer without an app profile (HTTP 400). The rig's owned
    # Prowlarr has exactly its default profile; ambiguity is refused, not guessed.
    profiles = api.call("/api/v1/appprofile")
    require(isinstance(profiles, list) and len(profiles) == 1 and type(profiles[0].get("id")) is int,
            "Prowlarr has no unambiguous app profile")
    schema.update(name=name, enable=True, priority=50, tags=[], appProfileId=profiles[0]["id"])
    fields = {f["name"]: f for f in schema["fields"]}
    require("baseUrl" in fields, "Torznab schema has no baseUrl")
    fields["baseUrl"]["value"] = fault_url
    if "apiPath" in fields:
        fields["apiPath"]["value"] = "/api"
    if "apiKey" in fields:
        fields["apiKey"]["value"] = uuid.uuid4().hex
    # Cleanup by unique owned name even if POST succeeded but its response was lost.
    try:
        row = api.call("/api/v1/indexer?forceSave=true", "POST", schema)
        ident = row["id"]
        require(type(ident) is int and ident > 0, "invalid registered indexer ID")
        saved = api.call(f"/api/v1/indexer/{ident}")
        require(saved.get("enable") is True and saved.get("name") == name,
                "fault indexer was not enabled")
        report["fault_indexer"] = {"id": ident, "name": name}
        yield ident
    finally:
        for row in api.call("/api/v1/indexer"):
            if row.get("name") == name:
                api.call(f'/api/v1/indexer/{row["id"]}', "DELETE")
        require(not any(row.get("name") == name for row in api.call("/api/v1/indexer")),
                "fault indexer cleanup failed")
        report["fault_indexer_removed"] = True


def search(config, report):
    rig = rig_preflight(config, report)
    prowlarr = API(config["prowlarr_url"], {"X-Api-Key": config["prowlarr_token"]})
    count = int(config.get("samples_per_type", MIN_SAMPLES))
    require(MIN_SAMPLES <= count <= 100, "samples_per_type must be 20..100")
    ids = {kind: config[kind + "_external_id"] for kind in ("movie", "episode")}
    require(re.fullmatch(r"movie_[1-9]\d*", ids["movie"])
            and re.fullmatch(r"episode_[1-9]\d*_s\d+e\d+", ids["episode"]), "invalid item external IDs")
    report["samples"] = {kind: [] for kind in ids}
    witnessed = {kind: False for kind in ids}
    with fault_listener(config) as (fault, url), registered_indexer(prowlarr, url, report):
        fault.armed = True
        # Discovery is cached. A bounded warmup proves this indexer was discovered,
        # not just enabled in Prowlarr. Do not clear health state or tune production.
        # The isolated rig owns a 1-minute discovery TTL; the bound covers one full
        # TTL expiry plus a budget-bounded refresh search, never an unbounded wait.
        warmup = int(config.get("discovery_warmup_seconds", 150))
        require(30 <= warmup <= 600, "discovery_warmup_seconds must be 30..600")
        report["discovery_warmup_seconds"] = warmup
        deadline = time.monotonic() + warmup
        while not fault.snapshot()["requests"]:
            before = time.monotonic()
            rig.call("/Plugins/PhantomLibrary/Items/" + urllib.parse.quote(ids["movie"], safe="")
                     + "/Sources?refresh=true")
            require(time.monotonic() < deadline, "fault never reached: discovery cache must refresh on the rig")
            if not fault.snapshot()["requests"]:
                time.sleep(max(0, 1 - (time.monotonic() - before)))
        for _ in range(count):
            for kind, ident in ids.items():
                before_fault = fault.snapshot()
                started = time.monotonic()
                payload = rig.call("/Plugins/PhantomLibrary/Items/" + urllib.parse.quote(ident, safe="")
                                   + "/Sources?refresh=true")
                elapsed = time.monotonic() - started
                after_fault = fault.snapshot()
                n = candidates(payload, kind, ident)
                overlap = before_fault["active"] > 0 or after_fault["active"] > 0
                witnessed[kind] |= overlap
                report["samples"][kind].append({"seconds": elapsed, "candidates": n,
                                                "hung_overlap": overlap, "external_id": ident})
        report["fault"] = fault.snapshot()
        report["p95_seconds"] = {kind: p95([s["seconds"] for s in samples])
                                 for kind, samples in report["samples"].items()}
        require(all(witnessed.values()), "no live hung-request overlap witnessed for both item types")
        require(all(value <= 10 for value in report["p95_seconds"].values()), "source-search p95 exceeds 10 seconds")
        # Verify the target identity/loaded version/safety boundary did not change mid-run.
        rig_preflight(config, report)


def configuration(path):
    # The no-argument DoD (scripts/tests/p13-source-search-live.test.sh) acquires the
    # isolated rig via tools/ci/p13-isolated-indexer-rig, which supplies P13_CONFIG.
    # There is deliberately no fallback to shared/production endpoints.
    require(path, "P13_CONFIG/--config is required; run scripts/tests/p13-source-search-live.test.sh, "
                  "which acquires the isolated indexer rig")
    return json.loads(Path(path).read_text())


def interrupted(signum, _):
    raise Failure(f"interrupted by signal {signum}; cleaning owned fault indexer")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", default=os.environ.get("P13_CONFIG"))
    parser.add_argument("--output", default=os.environ.get("P13_OUTPUT"))
    parser.add_argument("--history-only", action="store_true", help="diagnostic only; NEVER exits zero")
    args = parser.parse_args(argv)
    report = {"started_at": stamp(time.time()), "accepted": False}
    result = 1
    try:
        config = configuration(args.config)
        if args.history_only:
            history(config, report)
            raise Failure("history-only is diagnostic, not full acceptance")
        search(config, report)
        history(config, report)
        report["accepted"] = True
        result = 0
    except (Failure, KeyError, ValueError, TypeError, subprocess.SubprocessError) as error:
        # KeyError prints just the missing key; APIs never expose secret bodies.
        report["error"] = str(error)
    finally:
        report["finished_at"] = stamp(time.time())
        path = Path(args.output) if args.output else Path(tempfile.mkdtemp(prefix="p13-acceptance-")) / "evidence.json"
        # Evidence is private and append-only per invocation; don't overwrite a prior receipt.
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as stream:
            json.dump(report, stream, indent=2)
            stream.write("\n")
    print(("PASS" if result == 0 else "FAIL") + ": " + report.get("error", "P13 live acceptance"))
    print("Evidence: " + str(path))
    return result


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGINT, interrupted)
    sys.exit(main())
