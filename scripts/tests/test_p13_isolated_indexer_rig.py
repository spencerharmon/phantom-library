#!/usr/bin/env python3
"""Offline regression suite for tools/ci/p13-isolated-indexer-rig.

Drives the REAL launcher (Rig/main) against an in-memory cluster double and real
local HTTP servers standing in for Jellyfin (active + inactive, sharing a
persisted ServerId) and Prowlarr (shared + owned, key-enforcing). Callbacks are
real subprocesses. Live disposable-Prowlarr evidence is the separate live leg of
scripts/tests/p13-isolated-indexer-rig.test.sh.
"""
import base64
import contextlib
import copy
import hashlib
import http.server
import json
import os
import signal
import stat
import sys
import tempfile
import textwrap
import threading
import time
import unittest
import unittest.mock
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "..", "tools", "ci"))
import p13_isolated_indexer_rig as m  # noqa: E402

SMOKE = os.path.join(HERE, "..", "..", "tools", "ci", "p13-isolated-indexer-rig-smoke")
FIXTURE = json.load(open(os.path.join(HERE, "fixtures", "p13-rig-routing.json")))
NS, REL = "media", "phantom-library"
REPO = "registry.example.com/images/jellyfin-phantom"
IDLE_DIGEST = "sha256:" + "a" * 64
ACTIVE_IMAGE = REPO + "@sha256:" + "b" * 64
DLL = "c" * 64
VERSION, COMMIT = "0.5.7.59", "d" * 40
ADMIN, SHARED_KEY = "admin-token-x", "shared-prowlarr-key"
SERVER_ID = "e3d2eb47cbf94d2887614145b4779caf"
SHARED_IP = "192.0.2.50"


# --------------------------------------------------------------------------- HTTP doubles
class JSONServer(http.server.ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, app):
        super().__init__(("127.0.0.1", 0), Handler)
        self.app = app
        threading.Thread(target=self.serve_forever, daemon=True).start()

    @property
    def url(self):
        return f"http://127.0.0.1:{self.server_port}"


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def _do(self, method):
        n = int(self.headers.get("Content-Length") or 0)
        body = json.loads(self.rfile.read(n)) if n else None
        code, out = self.server.app.handle(method, self.path, self.headers, body)
        data = b"" if out is None else json.dumps(out).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self._do("GET")

    def do_POST(self):
        self._do("POST")

    def do_DELETE(self):
        self._do("DELETE")


class FakeJellyfin:
    """Jellyfin + Phantom plugin double. ``Sources?refresh=true`` models the real
    ProwlarrIndexerDirectory: a process-wide cache keyed by URL+key, refreshed only
    after ProwlarrIndexerDiscoveryTtlMinutes (scaled by ``minute_seconds``)."""

    def __init__(self, version, cfg):
        self.version, self.cfg, self.lock = version, cfg, threading.Lock()
        self.writes = 0
        self.fail_writes = 0          # next N POSTs fail with 500 and are NOT applied
        self.resolve = None           # plugin ProwlarrBaseUrl -> FakeProwlarr app
        self.minute_seconds = 60.0
        self.directory = None         # (key, [indexer rows], fetched_at)
        self.fetch_log = []           # names discovered per directory fetch

    def handle(self, method, path, headers, body):
        p = urllib.parse.urlsplit(path).path
        if p == "/System/Info/Public":
            return 200, {"Id": SERVER_ID}
        if headers.get("X-Emby-Token") != ADMIN:
            return 401, None
        if p == "/Plugins":
            return 200, [{"Id": m.PLUGIN_ID, "Name": "Phantom Library", "Status": "Active", "Version": self.version}]
        if p == f"/Plugins/{m.PLUGIN_ID}/Configuration":
            with self.lock:
                if method == "POST":
                    if self.fail_writes:
                        self.fail_writes -= 1
                        return 500, None
                    self.cfg = copy.deepcopy(body)
                    self.writes += 1
                    return 204, None
                return 200, copy.deepcopy(self.cfg)
        if p == "/Channels":
            return 200, {"Items": [{"Id": "ch-movies", "Name": "Phantom Movies"}]}
        if p == "/Channels/ch-movies/Items":
            return 200, {"Items": [{"Name": "Night of the Living Dead", "ProviderIds": {"Tmdb": "10331"}}]}
        if p.startswith("/Plugins/PhantomLibrary/Items/") and p.endswith("/Sources"):
            return 200, {"Candidates": self.search_sources()}
        return 404, None

    def search_sources(self):
        with self.lock:
            cfg = copy.deepcopy(self.cfg)
        url, key = cfg["ProwlarrBaseUrl"].rstrip("/"), cfg["ProwlarrApiKey"]
        app = self.resolve(url)
        ttl = cfg["ProwlarrIndexerDiscoveryTtlMinutes"] * self.minute_seconds
        now = time.monotonic()
        d = self.directory
        if d is None or d[0] != url + "\n" + key or now >= d[2] + ttl:
            rows = [r for r in app.indexers if r.get("enable")]
            self.directory = d = (url + "\n" + key, rows, now)
            self.fetch_log.append(sorted(r["name"] for r in rows))
        out = []
        for row in d[1]:
            out += app.search_indexer(row["id"], "Night of the Living Dead 1968")
        return out


class FakeProwlarr:
    def __init__(self, key_fn, indexers=(), proxies=(), tags=()):
        self.key_fn = key_fn
        self.indexers = [copy.deepcopy(i) for i in indexers]
        self.proxies = [copy.deepcopy(p) for p in proxies]
        self.tags = [copy.deepcopy(t) for t in tags]
        self.next = 100
        self.reject_name = "Unreachable"

    def handle(self, method, path, headers, body):
        if headers.get("X-Api-Key") != self.key_fn():
            return 401, None
        p = urllib.parse.urlsplit(path).path
        coll = {"/api/v1/indexer": self.indexers, "/api/v1/indexerproxy": self.proxies, "/api/v1/tag": self.tags}
        if p == "/api/v1/system/status":
            return 200, {"version": "2.5.2"}
        if p in ("/api/v1/applications", "/api/v1/downloadclient"):
            return 200, []
        if p == "/api/v1/appprofile":
            return 200, [{"id": 1, "name": "Standard"}]
        if p == "/api/v1/config/host":
            return 200, {"apiKey": self.key_fn(), "port": 9696}
        if p == "/api/v1/indexer" and method == "POST" and body.get("implementation") == "Torznab":
            f = {x["name"]: x.get("value") for x in body["fields"]}
            # Prowlarr's save-time test: a real caps request to the indexer.
            urllib.request.urlopen(f["baseUrl"] + f["apiPath"] + "?t=caps", timeout=5).read()
        if p in coll:
            if method == "POST":
                if body.get("name") == self.reject_name:
                    return 400, [{"errorMessage": "Unable to connect to indexer"}]
                self.next += 1
                row = {**body, "id": self.next}
                coll[p].append(row)
                return 201, row
            return 200, copy.deepcopy(coll[p])
        if p == "/api/v1/search":
            return 200, [{"title": "Night of the Living Dead 1968", "indexer": "PublicOne"}]
        if p == "/api/v1/indexer/schema":
            return 200, [{"id": 0, "name": "Generic Torznab", "implementation": "Torznab", "fields": [
                field("baseUrl", ""), field("apiPath", "/api"), field("apiKey", "", "apiKey")]}]
        if p.startswith("/api/v1/indexer/") and method == "DELETE":
            ident = int(p.rsplit("/", 1)[1])
            self.indexers[:] = [r for r in self.indexers if r["id"] != ident]
            return 200, None
        return 404, None


def _search_indexer(self, ident, q):
    """Prowlarr's per-indexer Torznab proxy (what the plugin searches)."""
    row = next(r for r in self.indexers if r["id"] == ident)
    if row.get("implementation") != "Torznab":
        return []
    f = {x["name"]: x.get("value") for x in row["fields"]}
    urllib.request.urlopen(f["baseUrl"] + f["apiPath"] + "?t=search&q=" + urllib.parse.quote(q), timeout=5).read()
    return []


FakeProwlarr.search_indexer = _search_indexer


def field(name, value, privacy="normal"):
    return {"name": name, "value": value, "privacy": privacy}


SHARED_INDEXERS = [
    {"id": 1, "name": "PublicOne", "enable": True, "tags": [1], "appProfileId": 1, "added": "x",
     "fields": [field("definitionFile", "publicone")]},
    {"id": 2, "name": "LocalTorznab", "enable": True, "tags": [], "appProfileId": 1,
     "fields": [field("baseUrl", "http://indexer.example.net/torznab"), field("apiKey", None, "apiKey")]},
    {"id": 3, "name": "PrivateTracker", "enable": True, "tags": [], "appProfileId": 1,
     "fields": [field("username", "u"), field("password", "********", "password")]},
    {"id": 4, "name": "Disabled", "enable": False, "tags": [], "appProfileId": 1, "fields": []},
    {"id": 5, "name": "Unreachable", "enable": True, "tags": [1], "appProfileId": 1, "fields": [field("definitionFile", "u")]},
]
SHARED_PROXIES = [{"id": 1, "name": "Solver", "tags": [1], "fields": [field("host", "http://solver:8191/")]}]


# --------------------------------------------------------------------------- cluster double
class FakeKube:
    def __init__(self, control):
        self.control = control
        self.objs = {}
        self.exec_log = []
        self.fail_delete = False
        fx = FIXTURE
        self.ingress = copy.deepcopy(fx["ingress"])
        self.endpoints = copy.deepcopy(fx["endpoints"])
        self.pods = []
        for p in copy.deepcopy(fx["pods"]["items"]):
            inst = p["metadata"]["labels"].get("app.kubernetes.io/instance", "")
            comp = p["metadata"]["labels"].get("app.kubernetes.io/component")
            image = REPO + "@" + IDLE_DIGEST if inst.endswith("green") else (ACTIVE_IMAGE if comp == "jellyfin" else "nginx")
            p["spec"] = {"containers": [{"name": "jellyfin" if comp == "jellyfin" else "splash", "image": image}],
                         "nodeName": "node-a"}
            p["status"]["containerStatuses"] = [{"name": p["spec"]["containers"][0]["name"], "ready": True}]
            self.pods.append(p)
        self.idle_pod = next(p for p in self.pods if p["metadata"]["labels"].get("app.kubernetes.io/instance") == f"{REL}-green"
                             and p["metadata"]["labels"].get("app.kubernetes.io/component") == "jellyfin")
        self.active_pod = next(p for p in self.pods if p["metadata"]["labels"].get("app.kubernetes.io/instance") == f"{REL}-blue"
                               and p["metadata"]["labels"].get("app.kubernetes.io/component") == "jellyfin")
        base_cfg = {"ProwlarrBaseUrl": "http://prowlarr:9696", "ProwlarrApiKey": SHARED_KEY,
                    "IndexerSearchBudgetMs": 10000, "ProwlarrIndexerDiscoveryTtlMinutes": 15, "Unrelated": "keep"}
        idle_cfg = dict(base_cfg, ProwlarrBaseUrl="http://prowlarr.media.svc:9696/")  # DNS-alias spelling, same key
        # Production may run an OLDER plugin: no discovery-TTL field (as observed live).
        active_cfg = {k: v for k, v in base_cfg.items() if k != "ProwlarrIndexerDiscoveryTtlMinutes"}
        self.jf_active = FakeJellyfin("0.5.4.0", active_cfg)
        self.jf_idle = FakeJellyfin(VERSION, idle_cfg)
        self.srv_active, self.srv_idle = JSONServer(self.jf_active), JSONServer(self.jf_idle)
        self.shared = FakeProwlarr(lambda: SHARED_KEY, SHARED_INDEXERS, SHARED_PROXIES, [{"id": 1, "label": "flaresolverr"}])
        self.srv_shared = JSONServer(self.shared)
        self.rig_servers = {}
        self.rig_apps = {}
        self.jf_idle.resolve = self.resolve_prowlarr
        self.services = {"prowlarr": SHARED_IP}
        self.owned_ip_override = None
        self.secrets = {"admin": {"token": ADMIN}, "prowlarr-apikey": {"ProwlarrApiKey": SHARED_KEY}}
        self.attest()

    # attestation exactly as the CD lane would write it
    def attest(self, delivery=None, routing=None):
        r = m.routing_json(self.ingress, self.endpoints, {"items": self.pods}, FIXTURE["prod_host"], FIXTURE["dev_host"])
        _, _, fp, _ = m.roles_from_routing(r, REL)
        key = m.delivery_key("green", REPO, IDLE_DIGEST, DLL, VERSION, COMMIT, self.idle_pod["metadata"]["name"],
                             self.idle_pod["metadata"]["uid"], FIXTURE["dev_host"], FIXTURE["prod_host"], routing or fp)
        self.hr = {
            "blue": {"metadata": {"name": f"{REL}-blue", "generation": 7, "annotations": {}}, "spec": {"values": {"x": 1}}},
            "green": {"metadata": {"name": f"{REL}-green", "generation": 9, "annotations": {
                m.ANN_PROVENANCE: f"v1;{REPO}@{IDLE_DIGEST};dll={DLL};rev={VERSION}+{COMMIT}",
                m.ANN_DELIVERY: delivery or key}},
                "spec": {"values": {"images": {"jellyfin": {"repository": REPO, "digest": IDLE_DIGEST}}}}}}

    def _controls(self):
        c = self.control
        if os.path.exists(os.path.join(c, "flip")):
            for ing in self.ingress["items"]:
                for rule in ing["spec"]["rules"]:
                    if rule["host"] == FIXTURE["dev_host"]:
                        rule["host"] = "moved.example.com"
        if os.path.exists(os.path.join(c, "replace-pod")) and not getattr(self, "_replaced", False):
            self._replaced = True
            new_uid = "00000000-0000-0000-0000-000000000000"
            for sub in self.endpoints["green"].get("subsets") or []:
                for a in sub.get("addresses") or []:
                    if a["targetRef"]["uid"] == self.idle_pod["metadata"]["uid"]:
                        a["targetRef"]["uid"] = new_uid
            self.idle_pod["metadata"]["uid"] = new_uid

    @staticmethod
    def _match(labels, selector):
        for term in (selector or "").split(","):
            if not term:
                continue
            if "=" in term:
                k, v = term.split("=", 1)
                if labels.get(k) != v:
                    return False
            elif term not in labels:
                return False
        return True

    def _owned(self, kind):
        return [o for (k, _), o in self.objs.items() if k == kind]

    def get(self, kind, name=None, selector=None, all_namespaces=False):
        self._controls()
        if kind == "ingress":
            return copy.deepcopy(self.ingress)
        if kind == "endpoints":
            return copy.deepcopy(self.endpoints[name.rsplit("-", 1)[1]])
        if kind == "helmrelease":
            return copy.deepcopy(self.hr[name.rsplit("-", 1)[1]])
        if kind == "deployment":
            return {"spec": {"template": {"spec": {"containers": [{"image": "ghcr.example/prowlarr@sha256:" + "e" * 64}]}}}}
        if kind == "service" and name:
            if name in self.services:
                return {"spec": {"clusterIP": self.services[name]}}
            if ("service", name) in self.objs:
                return {"spec": {"clusterIP": self.owned_ip_override or "192.0.2.77"}}
            raise m.RigError(f"service {name} not found")
        if kind == "secret" and name:
            if ("secret", name) in self.objs:
                return copy.deepcopy(self.objs[("secret", name)])
            raise m.RigError("not found")
        if kind == "pods":
            items = [p for p in self.pods + self._owned("pod") if self._match(p["metadata"].get("labels", {}), selector)]
            return {"items": copy.deepcopy(items)}
        if kind in ("job", "service", "secret", "pod"):
            return {"items": [o for o in self._owned(kind) if self._match(o["metadata"].get("labels", {}), selector)]}
        raise m.RigError(f"unexpected get {kind}")

    def exists(self, kind, name):
        return (kind, name) in self.objs

    def apply_create(self, obj):
        kind, name = obj["kind"].lower(), obj["metadata"]["name"]
        if (kind, name) in self.objs:
            raise m.RigError(f"AlreadyExists {kind}/{name}")
        obj = copy.deepcopy(obj)
        obj["metadata"]["uid"] = "uid-" + name
        self.objs[(kind, name)] = obj
        if kind == "job":
            labels = obj["spec"]["template"]["metadata"]["labels"]
            pod = {"metadata": {"name": name + "-pod", "uid": "pod-" + name, "labels": labels},
                   "status": {"phase": "Running", "containerStatuses": [{"name": "prowlarr", "ready": True}]}}
            self.objs[("pod", name + "-pod")] = pod
            run = labels[m.RUN_LABEL]
            self.rig_apps[run] = FakeProwlarr(lambda r=run: self._rig_key(r))
            self.rig_servers[run] = JSONServer(self.rig_apps[run])
        return obj

    def resolve_prowlarr(self, url):
        host = urllib.parse.urlsplit(url).hostname or ""
        run = host.split(".")[0]
        if run in self.rig_apps and ("service", run) in self.objs:
            return self.rig_apps[run]
        if host.split(".")[0] == "prowlarr":
            return self.shared
        raise m.RigError(f"plugin Prowlarr URL does not resolve: {url}")

    def swap_hosts(self):
        """A VALID blue<->green promotion: apex and dev hosts trade Ingresses."""
        for ing in self.ingress["items"]:
            for rule in ing["spec"]["rules"]:
                if rule["host"] == FIXTURE["prod_host"]:
                    rule["host"] = "__dev__"
                elif rule["host"] == FIXTURE["dev_host"]:
                    rule["host"] = FIXTURE["prod_host"]
        for ing in self.ingress["items"]:
            for rule in ing["spec"]["rules"]:
                if rule["host"] == "__dev__":
                    rule["host"] = FIXTURE["dev_host"]

    def _rig_key(self, run):
        sec = self.objs.get(("secret", run))
        return base64.b64decode(sec["data"]["api-key"]).decode() if sec else "unset"

    def delete(self, kind, name=None, selector=None, wait=True):
        if self.fail_delete and kind == "job":
            raise m.RigError("simulated API failure deleting owned job")
        for key in list(self.objs):
            o = self.objs[key]
            if key[0] == kind and (name is None or key[1] == name) and (
                    selector is None or self._match(o["metadata"].get("labels", {}), selector)):
                del self.objs[key]

    def secret_value(self, name, key):
        return {"phantom-loadtime-token": self.secrets["admin"]["token"], "prowlarr-apikey": SHARED_KEY}[name]

    def exec(self, pod, container, argv, timeout=60):
        self.exec_log.append((pod, container, argv))

        class R:
            stdout = ""
        r = R()
        if container == "jellyfin" and "sha256sum" in argv[-1]:
            r.stdout = DLL + "\n"
        elif container == "jellyfin" and "psql" in argv[2]:
            r.stdout = "DELETE 0"
        elif container == "prowlarr" and argv[0] == "curl":
            import urllib.request
            r.stdout = urllib.request.urlopen(argv[-1], timeout=5).read().decode()
        else:
            raise m.RigError(f"unexpected exec {argv}")
        return r

    @contextlib.contextmanager
    def port_forward(self, target, port):
        kind, name = target.split("/", 1)
        if target == "svc/prowlarr":
            yield self.srv_shared.url
        elif name == self.active_pod["metadata"]["name"]:
            yield self.srv_active.url
        elif name == self.idle_pod["metadata"]["name"]:
            yield self.srv_idle.url
        elif name.endswith("-pod") and name[:-4] in self.rig_servers:
            yield self.rig_servers[name[:-4]].url
        else:
            raise m.RigError(f"no port-forward target {target}")


SITE = {"namespace": NS, "release": REL, "prod_host": FIXTURE["prod_host"], "dev_host": FIXTURE["dev_host"],
        "image_repository": REPO, "admin_token_secret": {"name": "phantom-loadtime-token", "key": "admin-token"},
        "shared_prowlarr": {"service": "prowlarr", "port": 9696, "api_key_secret": "prowlarr-apikey",
                            "api_key_key": "ProwlarrApiKey", "deployment": "prowlarr"},
        "fault_host": "127.0.0.1", "acceptance": {"movie_external_id": "movie_1", "metric_job": "job-a"}}

CALLBACK = textwrap.dedent('''
    import json, os, signal, sys, time, urllib.request
    mode, ctl = sys.argv[1], os.environ["P13_TEST_CONTROL"]
    path = os.environ["P13_CONFIG"]
    cfg = json.load(open(path))
    json.dump({"mode": oct(os.stat(path).st_mode & 0o777), "cfg": cfg}, open(os.path.join(ctl, "seen.json"), "w"))
    def call(url, method="GET", body=None, headers=None):
        req = urllib.request.Request(url, method=method, data=None if body is None else json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json", **(headers or {})})
        with urllib.request.urlopen(req, timeout=10) as r:
            d = r.read()
            return json.loads(d) if d else None
    h = {"X-Emby-Token": cfg["jellyfin_token"]}
    jcfg = call(cfg["jellyfin_url"] + "/Plugins/9e7a1f4c2b5d4e8f9a3b7c1d2e5f6a8b/Configuration", headers=h)
    assert jcfg["ProwlarrBaseUrl"] == cfg["prowlarr_internal_url"] and jcfg["ProwlarrApiKey"] == cfg["prowlarr_token"]
    assert call(cfg["prowlarr_url"] + "/api/v1/indexer", headers={"X-Api-Key": cfg["prowlarr_token"]})
    if mode == "ok":
        sys.exit(0)
    if mode == "fail":
        sys.exit(7)
    if mode == "unrelated":
        jcfg["Unrelated"] = "operator-changed"
        call(cfg["jellyfin_url"] + "/Plugins/9e7a1f4c2b5d4e8f9a3b7c1d2e5f6a8b/Configuration", "POST", jcfg, h)
        sys.exit(0)
    if mode == "foreign":
        jcfg["ProwlarrBaseUrl"] = "http://someone-else:9696"
        call(cfg["jellyfin_url"] + "/Plugins/9e7a1f4c2b5d4e8f9a3b7c1d2e5f6a8b/Configuration", "POST", jcfg, h)
    if mode == "mutate-shared":
        url = os.environ["P13_TEST_SHARED_URL"] + "/api/v1/indexer/1"
        call(url, "DELETE", headers={"X-Api-Key": os.environ["P13_TEST_SHARED_KEY"]})
        sys.exit(0)
    if mode == "replace-pod-exit":
        open(os.path.join(ctl, "replace-pod"), "w").close()
        sys.exit(0)
    if mode in ("flip", "replace-pod"):
        open(os.path.join(ctl, mode), "w").close()
    if mode == "sigterm":
        os.kill(int(os.environ["P13_TEST_LAUNCHER_PID"]), signal.SIGTERM)
    time.sleep(30)
    sys.exit(0)
''')


class RigTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="p13-rig-test-")
        self.kube = FakeKube(self.tmp)
        self.cb = os.path.join(self.tmp, "cb.py")
        with open(self.cb, "w") as fh:
            fh.write(CALLBACK)
        os.environ["P13_TEST_CONTROL"] = self.tmp
        os.environ["P13_TEST_LAUNCHER_PID"] = str(os.getpid())
        os.environ["P13_TEST_SHARED_URL"] = self.kube.srv_shared.url
        os.environ["P13_TEST_SHARED_KEY"] = SHARED_KEY
        self.orig_idle = copy.deepcopy(self.kube.jf_idle.cfg)
        self.orig_active = copy.deepcopy(self.kube.jf_active.cfg)

    def run_rig(self, mode, site=None, **kw):
        receipt = os.path.join(self.tmp, f"receipt-{mode}-{time.monotonic_ns()}.json")
        command = kw.get("command") or [sys.executable, self.cb, mode]
        rig = m.Rig(site or SITE, self.kube, command, timeout=kw.get("timeout", 20),
                    receipt=receipt, delivery_wait=0, watchdog_interval=kw.get("watchdog_interval", 0.2), ready_timeout=5)
        rig.restore_deadline = kw.get("restore_deadline", 5)
        old = signal.signal(signal.SIGTERM, lambda s, f: (_ for _ in ()).throw(KeyboardInterrupt(s)))
        try:
            rc = rig.execute()
        finally:
            signal.signal(signal.SIGTERM, old)
        self.assertEqual(stat.S_IMODE(os.stat(receipt).st_mode), 0o600)
        with open(receipt) as fh:
            text = fh.read()
        for secret in (ADMIN, SHARED_KEY, rig.rig_key):
            self.assertNotIn(secret, text, "receipt leaked a credential")
        return rc, json.loads(text), rig

    def assert_clean(self, rig):
        self.assertEqual([k for k in self.kube.objs if k[0] != "secret" or k[1] != m.JOURNAL], [], "owned resources left")
        self.assertNotIn(("secret", m.JOURNAL), self.kube.objs)
        self.assertEqual(self.kube.jf_active.cfg, self.orig_active, "production plugin config changed")
        self.assertEqual(self.kube.jf_active.writes, 0, "production plugin config was written")
        self.assertEqual(self.kube.shared.indexers, SHARED_INDEXERS, "shared Prowlarr inventory changed")
        self.assertFalse(os.path.exists(rig.config_dir or "/nonexistent"), "callback config not removed")

    # ---- lifecycle -------------------------------------------------------
    def test_success_binds_only_inactive_and_restores(self):
        rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 0, rep)
        self.assertEqual(rep["result"], "pass")
        with open(os.path.join(self.tmp, "seen.json")) as fh:
            seen = json.load(fh)
        self.assertEqual(seen["mode"], "0o600")
        cfg = seen["cfg"]
        self.assertEqual(cfg["prowlarr_internal_url"], f"http://{rig.run_id}.{NS}.svc:9696")
        self.assertEqual(cfg["plugin_version"], VERSION)
        self.assertEqual(cfg["rig_server_id"], SERVER_ID)
        self.assertEqual(cfg["fault_bind_host"], "127.0.0.1")
        self.assertEqual(cfg["movie_external_id"], "movie_1")  # site passthrough reaches the harness contract
        self.assertEqual(cfg["rig"]["pod_uid"], self.kube.idle_pod["metadata"]["uid"])
        self.assertNotEqual(cfg["prowlarr_token"], SHARED_KEY)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle, "inactive config not restored exactly")
        self.assertEqual(rep["upstreams"]["indexers"], ["LocalTorznab", "PublicOne"])
        self.assertEqual(rep["upstreams"]["skipped_credentialed"], ["PrivateTracker"])
        self.assertEqual(rep["upstreams"]["failed_connection_test"], ["Unreachable"])
        self.assertTrue(rep["invariants"]["unchanged"])
        self.assertTrue(rep["identity"]["shared_server_id"])  # shared persisted ServerId accepted
        self.assertTrue(rep["isolation"]["inactive_original_url_aliases_shared"])  # alias URL detected
        self.assertTrue(rep["isolation"]["inactive_original_key_is_shared"])
        self.assertTrue(rep["isolation"]["keys_cross_rejected"])
        psql = [a for a in self.kube.exec_log if "psql" in a[2][2]]
        self.assertEqual(len(psql), 1)
        self.assertIn(m.health_key_prefix(cfg["prowlarr_internal_url"]), psql[0][2][-1])
        self.assert_clean(rig)

    def test_failing_callback_cleans_up_and_fails(self):
        rc, rep, rig = self.run_rig("fail")
        self.assertEqual(rc, 1)
        self.assertEqual(rep["callback_exit"], 7)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assertTrue(rep["invariants"]["unchanged"])
        self.assert_clean(rig)

    def test_concurrent_unrelated_change_is_preserved(self):
        rc, rep, rig = self.run_rig("unrelated")
        self.assertEqual(rc, 0, rep)
        want = dict(self.orig_idle, Unrelated="operator-changed")
        self.assertEqual(self.kube.jf_idle.cfg, want)
        self.assert_clean(rig)

    def test_foreign_owned_field_change_is_not_overwritten_and_fails_closed(self):
        rc, rep, rig = self.run_rig("foreign")
        self.assertEqual(rc, m.EXIT_CLEANUP)
        self.assertEqual(rep["result"], "cleanup-failed")
        self.assertIn("changed concurrently", rep["cleanup"]["restore_inactive_config"])
        self.assertEqual(self.kube.jf_idle.cfg["ProwlarrBaseUrl"], "http://someone-else:9696")
        self.assertIn(("secret", m.JOURNAL), self.kube.objs, "journal must be retained for --recover")

    def test_role_flip_during_run_is_drift(self):
        rc, rep, rig = self.run_rig("flip")
        self.assertNotEqual(rc, 0)
        self.assertIn("drift", rep["error"])
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle, "owned values must still be restored")

    def test_inactive_rollout_during_run_is_drift(self):
        rc, rep, rig = self.run_rig("replace-pod")
        self.assertEqual(rc, 1)
        self.assertIn("replaced", rep["error"])
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)

    def test_sigterm_cleans_up(self):
        rc, rep, rig = self.run_rig("sigterm")
        self.assertEqual(rc, 1)
        self.assertEqual(rep["error"], "interrupted")
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assert_clean(rig)

    def test_callback_timeout_cleans_up(self):
        rc, rep, rig = self.run_rig("foreverish-flip-free", timeout=2)
        self.assertEqual(rc, 1)
        self.assertIn("timed out", rep["error"])
        self.assert_clean(rig)

    def test_cleanup_failure_fails_closed_even_after_success(self):
        self.kube.fail_delete = True
        rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, m.EXIT_CLEANUP)
        self.assertEqual(rep["result"], "cleanup-failed")
        self.assertIn("FAILED", rep["cleanup"]["owned_resources"])
        self.assertIn(("secret", m.JOURNAL), self.kube.objs)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)

    def test_production_inventory_change_fails_closed(self):
        rc, rep, rig = self.run_rig("mutate-shared")
        self.assertEqual(rc, m.EXIT_CLEANUP)
        self.assertIn("shared_prowlarr", rep["cleanup"]["production_invariants"])
        self.assertNotEqual(rep["invariants"]["before"]["shared_prowlarr"], rep["invariants"]["after"]["shared_prowlarr"])

    # ---- review rework: ambiguous writes, preparation-time edits/drift -----
    def callback_ran(self):
        return os.path.exists(os.path.join(self.tmp, "seen.json"))

    def owned_writes(self, rig):
        return [w for w in self.posts if w.get("ProwlarrApiKey") == rig.rig_key]

    def record_posts(self):
        self.posts = []
        orig = m.Jellyfin.write_config

        def spy(jf, cfg):
            self.posts.append(copy.deepcopy(cfg))
            return orig(jf, cfg)
        return unittest.mock.patch.object(m.Jellyfin, "write_config", spy)

    def test_committed_override_with_lost_response_is_restored(self):
        orig, calls = m.Jellyfin.write_config, []

        def commit_then_disconnect(jf, cfg):
            calls.append(1)
            orig(jf, cfg)
            if len(calls) == 1:
                raise m.RigError("POST /Plugins/x/Configuration: ConnectionResetError")
        with unittest.mock.patch.object(m.Jellyfin, "write_config", commit_then_disconnect):
            rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 1, rep)
        self.assertIn("ConnectionResetError", rep["error"])
        self.assertFalse(self.callback_ran(), "callback must not run after an unproven override")
        self.assertEqual(rep["cleanup"]["restore_inactive_config"], "restored")
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle, "committed override stranded on the inactive consumer")
        self.assert_clean(rig)

    def test_committed_override_unrestorable_retains_journal_and_owned_prowlarr(self):
        orig, calls = m.Jellyfin.write_config, []

        def commit_then_disconnect(jf, cfg):
            calls.append(1)
            orig(jf, cfg)
            if len(calls) == 1:
                self.kube.jf_idle.fail_writes = 100  # every restore attempt is refused, unapplied
                raise m.RigError("POST /Plugins/x/Configuration: ConnectionResetError")
        with unittest.mock.patch.object(m.Jellyfin, "write_config", commit_then_disconnect):
            rc, rep, rig = self.run_rig("ok", restore_deadline=0.5)
        self.assertEqual(rc, m.EXIT_CLEANUP, rep)
        self.assertEqual(rep["result"], "cleanup-failed")
        self.assertTrue(rep["cleanup"]["restore_inactive_config"].startswith("FAILED"))
        self.assertFalse(self.callback_ran())
        self.assertEqual(self.kube.jf_idle.cfg["ProwlarrBaseUrl"], rig.owned_url)
        self.assertIn(("secret", m.JOURNAL), self.kube.objs, "journal must be retained for --recover")
        self.assertIn(("job", rig.run_id), self.kube.objs, "owned Prowlarr deleted under a still-bound consumer")
        self.assertTrue(rep["cleanup"]["owned_resources"].startswith("RETAINED"))
        # --recover then restores and removes everything once the consumer accepts writes.
        self.kube.jf_idle.fail_writes = 0
        self.assertEqual(m.recover(SITE, self.kube), 0)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assertEqual(self.kube.objs, {})

    def test_unapplied_override_post_fails_without_restore_write(self):
        self.kube.jf_idle.fail_writes = 1
        with self.record_posts():
            rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 1, rep)
        self.assertIn("HTTP 500", rep["error"])
        self.assertFalse(self.callback_ran())
        self.assertEqual(rep["cleanup"]["restore_inactive_config"], "already-original")
        self.assertEqual(len(self.posts), 1, "no restore write is needed for an unapplied POST")
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assert_clean(rig)

    def _during_preparation(self, fn):
        orig = m.Rig.copy_upstreams

        def wrapped(rig, shared, owned):
            out = orig(rig, shared, owned)
            fn()
            return out
        return unittest.mock.patch.object(m.Rig, "copy_upstreams", wrapped)

    def test_preparation_time_unrelated_edit_is_preserved(self):
        def edit():
            self.kube.jf_idle.cfg["Unrelated"] = "operator-edited-during-preparation"
        with self._during_preparation(edit):
            rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 0, rep)
        self.assertEqual(self.kube.jf_idle.cfg, dict(self.orig_idle, Unrelated="operator-edited-during-preparation"))
        self.assert_clean(rig)

    def test_preparation_time_owned_field_edit_refuses_override(self):
        def edit():
            self.kube.jf_idle.cfg["ProwlarrApiKey"] = "operator-rotated-key"
        with self._during_preparation(edit):
            rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 1, rep)
        self.assertIn("before override", rep["error"])
        self.assertEqual(self.kube.jf_idle.writes, 0)
        self.assertFalse(self.callback_ran())
        self.assertEqual(self.kube.jf_idle.cfg["ProwlarrApiKey"], "operator-rotated-key")
        self.assert_clean(rig)

    def test_valid_host_swap_during_preparation_refused_before_any_write(self):
        with self._during_preparation(self.kube.swap_hosts):
            rc, rep, rig = self.run_rig("ok")
        self.assertNotEqual(rc, 0, rep)
        self.assertIn("before override: roles changed (active=green, inactive=blue)", rep["error"])
        self.assertEqual(self.kube.jf_idle.writes + self.kube.jf_active.writes, 0, "plugin written after a role swap")
        self.assertFalse(self.callback_ran(), "callback ran after a role swap")
        self.assertNotIn("restore_inactive_config", rep["cleanup"])
        self.assertEqual([k for k in self.kube.objs if k[0] != "secret" or k[1] != m.JOURNAL], [])

    def test_inactive_rollout_then_fast_callback_exit_is_not_a_pass(self):
        rc, rep, rig = self.run_rig("replace-pod-exit", watchdog_interval=30)
        self.assertEqual(rc, 1, rep)
        self.assertEqual(rep["callback_exit"], 0)
        self.assertIn("after callback: inactive pod was replaced", rep["error"])
        self.assertEqual(rep["result"], "fail")
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assert_clean(rig)

    def test_inactive_plugin_without_ttl_field_refused_before_mutation(self):
        del self.kube.jf_idle.cfg["ProwlarrIndexerDiscoveryTtlMinutes"]
        rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 1, rep)
        self.assertIn("lacks owned fields", rep["error"])
        self.assertEqual(self.kube.jf_idle.writes, 0)
        self.assertFalse(self.callback_ran())

    # ---- callback-time discovery (real smoke callback, plugin directory model) --
    def run_smoke(self, minute, **env):
        self.kube.jf_idle.minute_seconds = minute
        site = dict(SITE, fault_host="127.0.0.1")
        keys = {"P13_SMOKE_MINUTE_SECONDS": str(minute), "P13_SMOKE_SLACK_SECONDS": "1", **env}
        with unittest.mock.patch.dict(os.environ, keys):
            return self.run_rig("smoke", site=site, command=[sys.executable, SMOKE], timeout=60)

    def test_discovery_populated_before_probe_registration_still_reaches_probe(self):
        rc, rep, rig = self.run_smoke(1.0)
        self.assertEqual(rc, 0, rep)
        log = self.kube.jf_idle.fetch_log
        self.assertGreaterEqual(len(log), 2, log)
        self.assertFalse(any(n.startswith("p13-rig-smoke-") for n in log[0]), "first fetch must precede registration")
        self.assertTrue(any(n.startswith("p13-rig-smoke-") for n in log[-1]), "probe never discovered")
        self.assertEqual(rep["override"]["discovery_ttl_minutes"], 1)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle, "owned TTL not restored")
        self.assert_clean(rig)

    def test_production_discovery_ttl_would_hide_probe(self):
        # Negative control: without the owned short TTL the pre-populated directory
        # hides the probe for the whole bounded warmup, so the callback fails.
        real = m.Rig.owned_values
        with unittest.mock.patch.object(m.Rig, "owned_values",
                                        lambda rig: {**real(rig), "ProwlarrIndexerDiscoveryTtlMinutes": 15}):
            rc, rep, rig = self.run_smoke(0.5, P13_SMOKE_MAX_TTL="15")
        self.assertEqual(rc, 1, rep)
        self.assertEqual(rep["callback_exit"], 1)
        self.assertEqual(len(self.kube.jf_idle.fetch_log), 1, "directory must not have refreshed")
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assert_clean(rig)

    # ---- preflight refusals (no mutation) ---------------------------------
    def assert_untouched(self):
        self.assertEqual(self.kube.objs, {})
        self.assertEqual(self.kube.jf_idle.writes + self.kube.jf_active.writes, 0)

    def test_unattested_delivery_refused_before_mutation(self):
        self.kube.attest(delivery="0" * 64)
        rc, rep, _ = self.run_rig("ok")
        self.assertEqual(rc, 1)
        self.assertIn("verified-delivery", rep["error"])
        self.assert_untouched()

    def test_routing_changed_since_attestation_refused(self):
        self.kube.attest(routing="f" * 64)
        rc, rep, _ = self.run_rig("ok")
        self.assertEqual(rc, 1)
        self.assert_untouched()

    def test_wrong_loaded_plugin_version_refused(self):
        self.kube.jf_idle.version = "0.5.7.58"
        rc, rep, _ = self.run_rig("ok")
        self.assertIn("CD-attested revision", rep["error"])
        self.assert_untouched()

    def test_owned_url_aliasing_shared_service_refused_before_override(self):
        self.kube.owned_ip_override = SHARED_IP
        rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 1)
        self.assertIn("resolves to the shared Prowlarr", rep["error"])
        self.assertEqual(self.kube.jf_idle.writes, 0)
        self.assert_clean(rig)

    def test_live_journal_blocks_concurrent_rig(self):
        self.kube.objs[("secret", m.JOURNAL)] = {"metadata": {"name": m.JOURNAL, "labels": {}}, "data": {
            "journal.json": base64.b64encode(json.dumps({"run_id": "p13rig-other", "expires_at": time.time() + 999}).encode()).decode()}}
        rc, rep, _ = self.run_rig("ok")
        self.assertEqual(rc, 1)
        self.assertIn("refusing concurrent rig", rep["error"])
        self.assertEqual(self.kube.jf_idle.writes, 0)

    def test_expired_journal_is_recovered_then_run(self):
        dead = "p13rig-dead000001"
        owned = {"ProwlarrBaseUrl": f"http://{dead}.{NS}.svc:9696", "ProwlarrApiKey": "dead-key"}
        self.kube.jf_idle.cfg.update(owned)
        self.kube.objs[("secret", m.JOURNAL)] = {"metadata": {"name": m.JOURNAL, "labels": {}}, "data": {
            "journal.json": base64.b64encode(json.dumps({
                "run_id": dead, "colour": "green", "expires_at": time.time() - 1,
                "original": {f: self.orig_idle[f] for f in m.OWNED_FIELDS}, "owned": owned}).encode()).decode()}}
        self.kube.objs[("service", dead)] = {"metadata": {"name": dead, "labels": {m.RUN_LABEL: dead}}}
        rc, rep, rig = self.run_rig("ok")
        self.assertEqual(rc, 0, rep)
        self.assertEqual(self.kube.jf_idle.cfg, self.orig_idle)
        self.assert_clean(rig)

    def test_reserved_passthrough_key_refused(self):
        site = dict(SITE, acceptance={"prowlarr_url": "http://prowlarr:9696"})
        path = os.path.join(self.tmp, "site.json")
        with open(path, "w") as fh:
            json.dump(site, fh)
        with self.assertRaises(m.RigError):
            m.load_site(lambda ns: self.kube, path)

    # ---- byte compatibility with CD and plugin formulas -------------------
    def test_routing_fingerprint_matches_cd_script(self):
        r = m.routing_json(FIXTURE["ingress"], FIXTURE["endpoints"], FIXTURE["pods"], FIXTURE["prod_host"], FIXTURE["dev_host"])
        active, idle, fp, _ = m.roles_from_routing(r, REL)
        self.assertEqual((active, idle), ("blue", "green"))
        self.assertEqual(fp, FIXTURE["expected_cd_fingerprint"])

    def test_cross_colour_backend_refused(self):
        fx = copy.deepcopy(FIXTURE)
        fx["endpoints"]["green"] = copy.deepcopy(fx["endpoints"]["blue"])
        r = m.routing_json(fx["ingress"], fx["endpoints"], fx["pods"], fx["prod_host"], fx["dev_host"])
        with self.assertRaises(m.RigError):
            m.roles_from_routing(r, REL)

    def test_delivery_key_matches_printf_sha256sum(self):
        args = ("green", REPO, IDLE_DIGEST, DLL, VERSION, COMMIT, "pod-0", "uid-1", "dev.example.com", "example.com", "f" * 64)
        raw = ("v1;idle=%s;image=%s@%s;dll=%s;rev=%s+%s;pod=%s/%s;dev=%s;prod=%s;routing=%s" % args).encode()
        self.assertEqual(m.delivery_key(*args), hashlib.sha256(raw).hexdigest())

    def test_health_key_prefix_matches_plugin_formula(self):
        # Observed live row prefix for the shared Prowlarr URL (IndexerHealthGate.Key).
        self.assertTrue(m.health_key_prefix("http://prowlarr:9696").startswith("Prowlarr:C366C2E4718"))
        self.assertEqual(m.health_key_prefix("http://prowlarr:9696/"), m.health_key_prefix("http://prowlarr:9696"))
        self.assertNotEqual(m.health_key_prefix("http://p13rig-x.media.svc:9696"), m.health_key_prefix("http://prowlarr:9696"))


if __name__ == "__main__":
    unittest.main()
