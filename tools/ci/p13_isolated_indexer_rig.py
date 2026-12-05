"""P13 isolated indexer rig: owned disposable Prowlarr bound ONLY to the inactive colour.

Lifecycle (tools/ci/p13-isolated-indexer-rig is the entrypoint):

1. Load runtime SITE config (``--site-config``/``P13_RIG_SITE_CONFIG`` or exactly one
   Secret labelled ``acceptance.phantom-library/config=p13-isolated-indexer-rig``).
   No hostnames, keys or cluster names live in this source.
2. Resolve active/inactive roles LIVE (Ingress -> Service -> Endpoints -> Pod ->
   controller), byte-compatible with the CD lane's routing fingerprint, then bind
   the inactive pod UID, image, installed plugin DLL and loaded version to the
   CD ``verified-delivery`` attestation (the delivery key is recomputed, not trusted).
3. Snapshot production invariants: active workload, effective production
   plugin Prowlarr settings, shared Prowlarr inventory/config.
4. Take the override journal (a fixed-name Secret = mutual exclusion + crash
   recovery record), provision an owned Prowlarr Job/Service/Secret with its own
   API key, copy the shared plane's enabled credential-free upstream definitions
   (credentials never read or logged), prove the fault listener address is
   reachable from that Prowlarr, prove key/endpoint isolation from the shared
   plane, synchronously re-verify roles/active workload/inactive CD binding and
   the inactive config, then override ONLY the inactive plugin's owned fields
   (ProwlarrBaseUrl/ApiKey + a 1-minute discovery TTL) on the config re-read
   immediately before the POST. Shared health is never cleared.
5. Run the caller command with ``P13_CONFIG`` (the P13 harness contract) while a
   watchdog detects role/rollout/config drift and terminates the callback; a
   synchronous full re-verification gates success after the callback exits.
6. ``finally``: if the override was ATTEMPTED (even with a lost response), guarded
   restore of owned values only (foreign values never overwritten; unrelated
   settings preserved from the CURRENT config). Unproven restore retains the owned
   Prowlarr + journal (exit 3). Otherwise delete rig-keyed health rows only, delete
   owned resources and verify absence, re-check production invariants. Any
   cleanup failure fails the run closed.
"""
import base64
import contextlib
import datetime as dt
import hashlib
import http.server as httpserver
import ipaddress
import json
import os
import re
import secrets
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

PLUGIN_ID = "9e7a1f4c2b5d4e8f9a3b7c1d2e5f6a8b"
SITE_LABEL = "acceptance.phantom-library/config=p13-isolated-indexer-rig"
RUN_LABEL = "acceptance.phantom-library/p13-rig-run"
OWNER_LABEL = "acceptance.phantom-library/p13-rig"
JOURNAL = "p13-isolated-indexer-rig-journal"
ANN_PROVENANCE = "phantom-library.cd/provenance"
ANN_DELIVERY = "phantom-library.cd/verified-delivery"
# Fields the rig owns on the INACTIVE consumer only. The discovery TTL is owned too:
# the plugin's directory cache is keyed by URL+key (fixed for the run, and the P13
# harness requires the plugin URL to equal prowlarr_internal_url exactly), so a
# background search that populates it before the callback registers its fault would
# otherwise hide that fault for the production TTL (15 min). The plugin clamps the
# TTL to >= 1 minute, so 1 makes callback-time discovery converge within 60 s.
OWNED_FIELDS = ("ProwlarrBaseUrl", "ProwlarrApiKey", "ProwlarrIndexerDiscoveryTtlMinutes")
RIG_DISCOVERY_TTL_MINUTES = 1
# Callback contract keys owned by the launcher; site passthrough may not override them.
RESERVED = {"jellyfin_url", "jellyfin_token", "production_jellyfin_url", "production_jellyfin_token",
            "rig_server_id", "plugin_version", "prowlarr_url", "prowlarr_internal_url",
            "prowlarr_token", "fault_bind_host", "fault_advertise_host", "fault_port", "rig"}
EXIT_OK, EXIT_FAIL, EXIT_CLEANUP = 0, 1, 3


class RigError(RuntimeError):
    pass


def require(cond, msg):
    if not cond:
        raise RigError(msg)


def log(msg):
    print(f"p13-rig: {msg}", file=sys.stderr, flush=True)


def fingerprint(secret):
    """Short non-reversible tag for receipts; never the secret itself."""
    return hashlib.sha256(("p13-rig\n" + (secret or "")).encode()).hexdigest()[:12]


def canonical(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


# ---------------------------------------------------------------------------
# jq-compatible routing fingerprint (actions scripts/phantom-cd-routing.sh)
# ---------------------------------------------------------------------------
def _jq_order(value):
    """jq total order: null < false < true < numbers < strings < arrays < objects."""
    if value is None:
        return (0,)
    if value is False:
        return (1,)
    if value is True:
        return (2,)
    if isinstance(value, (int, float)):
        return (3, value)
    if isinstance(value, str):
        return (4, value)
    if isinstance(value, list):
        return (5, [_jq_order(v) for v in value])
    keys = sorted(value)
    return (6, [_jq_order(k) for k in keys], [_jq_order(value[k]) for k in keys])


def jq_compact(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def routing_json(ingresses, endpoints, pods, prod_host, dev_host):
    def carriers(host):
        out = []
        for ing in ingresses.get("items", []):
            for rule in (ing.get("spec", {}).get("rules") or []):
                if rule.get("host") != host:
                    continue
                paths = [{"path": p.get("path"), "pathType": p.get("pathType"), "backend": p.get("backend")}
                         for p in ((rule.get("http") or {}).get("paths") or [])]
                paths.sort(key=lambda p: (_jq_order(p["path"]), _jq_order(p["pathType"])))
                out.append({"ingress": ing["metadata"]["name"], "uid": ing["metadata"].get("uid"),
                            "class": ing.get("spec", {}).get("ingressClassName"),
                            "annotations": ing["metadata"].get("annotations") or {}, "paths": paths})
        return out

    def addrs(ep, field):
        out = []
        for subset in (ep.get("subsets") or []):
            for a in (subset.get(field) or []):
                ref = a.get("targetRef") or {}
                out.append({"ip": a.get("ip"), "kind": ref.get("kind"), "name": ref.get("name"), "uid": ref.get("uid")})
        out.sort(key=lambda a: (_jq_order(a["name"]), _jq_order(a["ip"])))
        return out

    return {
        "prod": carriers(prod_host), "dev": carriers(dev_host),
        "endpoints": {c: {"ready": addrs(endpoints[c], "addresses"), "notready": addrs(endpoints[c], "notReadyAddresses")}
                      for c in ("blue", "green")},
        "pods": [{"name": p["metadata"]["name"], "uid": p["metadata"].get("uid"), "ip": p.get("status", {}).get("podIP"),
                  "instance": (p["metadata"].get("labels") or {}).get("app.kubernetes.io/instance"),
                  "component": (p["metadata"].get("labels") or {}).get("app.kubernetes.io/component"),
                  "deleting": p["metadata"].get("deletionTimestamp") is not None,
                  "owners": [{"kind": o.get("kind"), "name": o.get("name"), "uid": o.get("uid")}
                             for o in (p["metadata"].get("ownerReferences") or []) if o.get("controller") is True]}
                 for p in pods.get("items", [])],
    }


def roles_from_routing(r, rel):
    """Return (active, idle, fingerprint, active_pod) or raise; mirrors roles_from_json."""
    require(len(r["prod"]) == 1, f"apex host is carried by {len(r['prod'])} Ingress rules; expected exactly one")
    require(len(r["dev"]) == 1, f"dev host is carried by {len(r['dev'])} Ingress rules; expected exactly one")
    active = r["prod"][0]["ingress"].removeprefix(rel + "-")
    idle = r["dev"][0]["ingress"].removeprefix(rel + "-")
    require(f"{active}/{idle}" in ("blue/green", "green/blue"),
            f"routing does not name two distinct colours: apex on {active!r}, dev on {idle!r}")
    for role, colour in (("prod", active), ("dev", idle)):
        paths = r[role][0]["paths"]
        want = {"service": {"name": f"{rel}-{colour}", "port": {"number": 8096}}}
        keys = [(p["path"], p["pathType"]) for p in paths]
        require(any(p["path"] == "/" and p["pathType"] == "Prefix" for p in paths)
                and all(isinstance(p["path"], str) and p["path"].startswith("/")
                        and p["pathType"] in ("Prefix", "Exact") and p["backend"] == want for p in paths)
                and len(keys) == len(set(keys)),
                f"{role} host routing must cover / Prefix with all paths uniquely routing to {rel}-{colour}:8096")

    def ctl_ok(pod, colour):
        owners = pod["owners"]
        return len(owners) == 1 and (
            (owners[0]["kind"] == "StatefulSet" and owners[0]["name"] == f"{rel}-{colour}")
            or (owners[0]["kind"] == "ReplicaSet" and re.fullmatch(f"{re.escape(rel)}-{colour}-[a-z0-9]+", owners[0]["name"] or "")))

    for colour in (active, idle):
        for ready, field in ((True, "ready"), (False, "notready")):
            for a in r["endpoints"][colour][field]:
                matches = [p for p in r["pods"] if p["name"] == a["name"]]
                who = f"Service {rel}-{colour} endpoint {a['ip'] or '?'}"
                require(a["kind"] == "Pod", f"{who} does not target a Pod")
                if not matches:
                    require(not ready, f"{who} targets pod {a['name']}, which is not a live {rel} pod")
                    continue
                m = matches[0]
                require(m["instance"] == f"{rel}-{colour}", f"{who} resolves to another instance: cross-colour/shared backend")
                if ready:
                    require(m["component"] == "jellyfin", f"{who} is not Jellyfin")
                    require(m["uid"] == a["uid"], f"{who} uid is stale/replaced")
                    require(m["ip"] == a["ip"], f"{who} IP does not match the live pod")
                    require(not m["deleting"], f"{who} resolves to a terminating pod")
                    require(ctl_ok(m, colour), f"{who} is not controlled by {rel}-{colour}'s Jellyfin controller")
    ar = r["endpoints"][active]["ready"]
    require(len(ar) == 1, f"active Service {rel}-{active} has {len(ar)} ready endpoints; refusing to infer roles")
    p = [p for p in r["pods"] if p["name"] == ar[0]["name"]][0]
    active_pod = {"name": p["name"], "uid": p["uid"], "ip": p["ip"], "controller": p["owners"][0]}
    blob = {"prod": r["prod"], "dev": r["dev"], "active_endpoints": r["endpoints"][active], "active_pod": active_pod}
    fp = hashlib.sha256((jq_compact(blob) + "\n").encode()).hexdigest()
    return active, idle, fp, active_pod


def delivery_key(idle, repo, digest, dll, version, commit, pod, uid, dev, prod, routing):
    raw = (f"v1;idle={idle};image={repo}@{digest};dll={dll};rev={version}+{commit};pod={pod}/{uid};"
           f"dev={dev};prod={prod};routing={routing}")
    return hashlib.sha256(raw.encode()).hexdigest()  # printf | sha256sum: no newline


def parse_provenance(value):
    m = re.fullmatch(r"v1;(?P<repo>[^@;]+)@(?P<digest>sha256:[0-9a-f]{64});dll=(?P<dll>[0-9a-f]{64});"
                     r"rev=(?P<version>\d+\.\d+\.\d+\.\d+)\+(?P<commit>[0-9a-f]{40})", value or "")
    require(m, "inactive HelmRelease has no parseable CD build-provenance attestation")
    return m.groupdict()


def health_key_prefix(base_url):
    """IndexerHealthGate.Key("Prowlarr", url) without the trailing indexer id."""
    u = urllib.parse.urlsplit(base_url)
    require(u.scheme in ("http", "https") and u.hostname, "invalid Prowlarr URL")
    port = u.port or (443 if u.scheme == "https" else 80)
    default = (u.scheme == "http" and port == 80) or (u.scheme == "https" and port == 443)
    authority = f"{u.scheme}://{u.hostname}" + ("" if default else f":{port}")
    endpoint = authority.upper() + (u.path or "/").rstrip("/")
    return "Prowlarr:" + hashlib.sha256(endpoint.encode()).hexdigest().upper() + ":"


# ---------------------------------------------------------------------------
# Cluster access (real kubectl). Tests substitute an object with the same API.
# ---------------------------------------------------------------------------
class Kube:
    def __init__(self, namespace, context=None, timeout="20s"):
        self.namespace = namespace
        self.base = ["kubectl", f"--request-timeout={timeout}"] + (["--context", context] if context else [])

    def run(self, args, stdin=None, namespaced=True, check=True, timeout=120):
        cmd = self.base + (["-n", self.namespace] if namespaced else []) + list(args)
        proc = subprocess.run(cmd, input=stdin, capture_output=True, text=True, timeout=timeout)
        if check and proc.returncode != 0:
            # stderr from kubectl does not carry Secret data; keep it bounded.
            raise RigError(f"kubectl {' '.join(args[:3])} failed: {proc.stderr.strip()[:400]}")
        return proc

    def get(self, kind, name=None, selector=None, all_namespaces=False):
        args = ["get", kind] + ([name] if name else []) + (["-l", selector] if selector else []) + ["-o", "json"]
        if all_namespaces:
            return json.loads(self.run(args + ["--all-namespaces"], namespaced=False).stdout)
        return json.loads(self.run(args).stdout)

    def exists(self, kind, name):
        return self.run(["get", kind, name, "--ignore-not-found", "-o", "name"]).stdout.strip() != ""

    def apply_create(self, obj):
        return json.loads(self.run(["create", "-o", "json", "-f", "-"], stdin=json.dumps(obj)).stdout)

    def replace(self, obj):
        return json.loads(self.run(["replace", "-o", "json", "-f", "-"], stdin=json.dumps(obj)).stdout)

    def delete(self, kind, name=None, selector=None, wait=True):
        args = ["delete", kind] + ([name] if name else []) + (["-l", selector] if selector else [])
        args += ["--ignore-not-found", "--wait=" + ("true" if wait else "false"), "--cascade=foreground"]
        self.run(args, timeout=180)

    def secret_value(self, name, key):
        obj = self.get("secret", name)
        data = (obj.get("data") or {}).get(key)
        require(data, f"Secret {name} has no key {key}")
        return base64.b64decode(data).decode().strip()

    def exec(self, pod, container, argv, timeout=60):
        return self.run(["exec", pod, "-c", container, "--"] + list(argv), timeout=timeout)

    @contextlib.contextmanager
    def port_forward(self, target, remote_port):
        cmd = self.base + ["-n", self.namespace, "port-forward", "--address", "127.0.0.1", target, f":{remote_port}"]
        proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
        try:
            port, deadline = None, time.monotonic() + 30
            while port is None and time.monotonic() < deadline:
                line = proc.stdout.readline()
                if not line:
                    require(proc.poll() is None, f"port-forward to {target} exited: {proc.stderr.read()[:300]}")
                    continue
                m = re.search(r"127\.0\.0\.1:(\d+) ->", line)
                port = int(m.group(1)) if m else None
            require(port, f"port-forward to {target} did not start")
            threading.Thread(target=proc.stdout.read, daemon=True).start()
            yield f"http://127.0.0.1:{port}"
        finally:
            with contextlib.suppress(ProcessLookupError):
                os.killpg(proc.pid, signal.SIGTERM)
            with contextlib.suppress(subprocess.TimeoutExpired):
                proc.wait(timeout=10)


# ---------------------------------------------------------------------------
# HTTP helpers (no redirects; bodies never logged: config APIs carry secrets)
# ---------------------------------------------------------------------------
class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        raise RigError("redirect refused")


class HttpStatus(RigError):
    def __init__(self, code, method, path):
        super().__init__(f"HTTP {code} for {method} {path}")
        self.code = code


def http(url, method="GET", headers=None, body=None, timeout=30):
    req = urllib.request.Request(url, method=method, headers={"Content-Type": "application/json", **(headers or {})},
                                 data=None if body is None else json.dumps(body).encode())
    opener = urllib.request.build_opener(_NoRedirect())
    path = urllib.parse.urlsplit(url).path
    try:
        with opener.open(req, timeout=timeout) as resp:
            data = resp.read()
            return json.loads(data) if data.strip() else None
    except urllib.error.HTTPError as e:
        code = e.code
        e.close()
        raise HttpStatus(code, method, path) from None
    except (OSError, ValueError) as e:
        raise RigError(f"{method} {path}: {type(e).__name__}") from None


class Jellyfin:
    def __init__(self, url, token):
        self.url, self.h = url.rstrip("/"), {"X-Emby-Token": token}

    def server_id(self):
        return http(self.url + "/System/Info/Public")["Id"]

    def plugin_version(self):
        rows = [p for p in http(self.url + "/Plugins", headers=self.h) or []
                if p.get("Id") == PLUGIN_ID and p.get("Status") == "Active"]
        require(len(rows) == 1, "Phantom Library plugin is not loaded/active")
        return rows[0]["Version"]

    def config(self):
        cfg = http(self.url + f"/Plugins/{PLUGIN_ID}/Configuration", headers=self.h)
        # Only URL/key are universal: production may run an older plugin without the
        # TTL. The INACTIVE consumer's TTL presence is enforced at capture (_run).
        require(isinstance(cfg, dict) and all(f in cfg for f in ("ProwlarrBaseUrl", "ProwlarrApiKey")),
                "plugin configuration lacks Prowlarr fields")
        return cfg

    def write_config(self, cfg):
        http(self.url + f"/Plugins/{PLUGIN_ID}/Configuration", "POST", self.h, cfg)


class Prowlarr:
    def __init__(self, url, key):
        self.url, self.h = url.rstrip("/"), {"X-Api-Key": key}

    def call(self, path, method="GET", body=None, timeout=60):
        return http(self.url + path, method, self.h, body, timeout)

    def accepts(self):
        try:
            self.call("/api/v1/system/status", timeout=15)
            return True
        except HttpStatus as e:
            if e.code == 401:
                return False
            raise


def prowlarr_inventory(p):
    """Production Prowlarr invariant: definitions/config, never volatile status."""
    def strip(rows, drop=("added",)):
        return sorted(({k: v for k, v in r.items() if k not in drop} for r in rows or []), key=lambda r: r.get("id", 0))
    host = p.call("/api/v1/config/host") or {}
    host = {k: (fingerprint(v) if k in ("apiKey", "password", "passwordConfirmation") else v) for k, v in host.items()}
    inv = {"indexer": strip(p.call("/api/v1/indexer")), "indexerproxy": strip(p.call("/api/v1/indexerproxy")),
           "applications": strip(p.call("/api/v1/applications")), "tag": strip(p.call("/api/v1/tag")),
           "appprofile": strip(p.call("/api/v1/appprofile")), "downloadclient": strip(p.call("/api/v1/downloadclient")),
           "host": host}
    return {"sha256": canonical(inv), "enabled_indexers": sorted(r["name"] for r in inv["indexer"] if r.get("enable"))}


def prowlarr_settings(cfg):
    """Effective Prowlarr-plane settings of a plugin config (keys hashed)."""
    out = {}
    for k, v in sorted(cfg.items()):
        if k.startswith("Prowlarr") or k.startswith("Indexer"):
            out[k] = fingerprint(v) if k == "ProwlarrApiKey" else v
    return out


# ---------------------------------------------------------------------------
# Runtime site configuration
# ---------------------------------------------------------------------------
SITE_REQUIRED = ("namespace", "release", "prod_host", "dev_host", "image_repository",
                 "admin_token_secret", "shared_prowlarr")


def load_site(kube_factory, path):
    if path:
        with open(path) as fh:
            site = json.load(fh)
    else:
        items = kube_factory(None).get("secrets", selector=SITE_LABEL, all_namespaces=True)["items"]
        require(len(items) == 1, f"exactly one Secret labelled {SITE_LABEL} is required (or --site-config); found {len(items)}")
        site = json.loads(base64.b64decode(items[0]["data"]["site.json"], validate=True))
    for key in SITE_REQUIRED:
        require(site.get(key), f"site config lacks {key}")
    require(site["prod_host"] != site["dev_host"], "prod_host equals dev_host")
    sp = site["shared_prowlarr"]
    for key in ("service", "port", "api_key_secret", "api_key_key", "deployment"):
        require(sp.get(key), f"site shared_prowlarr lacks {key}")
    at = site["admin_token_secret"]
    require(at.get("name") and at.get("key"), "site admin_token_secret needs name/key")
    clash = RESERVED & set(site.get("acceptance") or {})
    require(not clash, f"site acceptance passthrough may not set launcher-owned keys: {sorted(clash)}")
    return site


# ---------------------------------------------------------------------------
# Rig
# ---------------------------------------------------------------------------
class Rig:
    def __init__(self, site, kube, command, timeout=1800, receipt=None, delivery_wait=600,
                 watchdog_interval=5.0, ready_timeout=300):
        self.site, self.kube, self.command = site, kube, command
        self.ns, self.rel = site["namespace"], site["release"]
        self.timeout, self.delivery_wait = timeout, delivery_wait
        self.watchdog_interval, self.ready_timeout = watchdog_interval, ready_timeout
        self.upstream_timeout = int(os.environ.get("P13_RIG_UPSTREAM_TIMEOUT", "300"))
        self.run_id = "p13rig-" + secrets.token_hex(5)
        self.rig_key = secrets.token_hex(16)
        self.svc = self.run_id
        self.owned_url = f"http://{self.svc}.{self.ns}.svc:9696"
        self.receipt_path = receipt
        self.report = {"run_id": self.run_id, "started_at": _now(), "result": "fail", "cleanup": {}, "invariants": {}}
        self.stack = contextlib.ExitStack()
        self.journal_taken = False
        # Set BEFORE the override POST is sent: a committed write whose response is
        # lost must still be reconciled (restored) and never treated as unapplied.
        self.override_attempted = False
        self.restore_proven = False
        self.restore_deadline = 180
        self.resources_created = False
        self.drift = None
        self.child = None
        self.config_dir = None

    # -- discovery -------------------------------------------------------
    def roles(self):
        k = self.kube
        ing = k.get("ingress")
        eps = {c: k.get("endpoints", f"{self.rel}-{c}") for c in ("blue", "green")}
        pods = k.get("pods", selector=f"app.kubernetes.io/name={self.rel}")
        r = routing_json(ing, eps, pods, self.site["prod_host"], self.site["dev_host"])
        active, idle, fp, active_pod = roles_from_routing(r, self.rel)
        return {"active": active, "idle": idle, "fingerprint": fp, "active_pod": active_pod, "routing": r}

    def active_snapshot(self, roles):
        k, a = self.kube, roles["active"]
        hr = k.get("helmrelease", f"{self.rel}-{a}")
        pods = k.get("pods", selector=f"app.kubernetes.io/instance={self.rel}-{a},app.kubernetes.io/component=jellyfin")
        snap = {"routing": {"prod": roles["routing"]["prod"], "dev": roles["routing"]["dev"]},
                "active_endpoints": roles["routing"]["endpoints"][a],
                "release": {"name": hr["metadata"]["name"], "generation": hr["metadata"].get("generation"), "spec": hr["spec"]},
                "pods": sorted(({"name": p["metadata"]["name"], "uid": p["metadata"]["uid"],
                                 "images": [c["image"] for c in p["spec"]["containers"]]} for p in pods["items"]),
                               key=lambda p: p["name"])}
        return canonical(snap)

    def idle_binding(self, roles):
        """Bind the inactive pod to the CD verified-delivery attestation (recomputed)."""
        k, idle = self.kube, roles["idle"]
        hr = k.get("helmrelease", f"{self.rel}-{idle}")
        ann = hr["metadata"].get("annotations") or {}
        prov = parse_provenance(ann.get(ANN_PROVENANCE))
        values = ((hr.get("spec") or {}).get("values") or {}).get("images", {}).get("jellyfin", {})
        require(prov["repo"] == self.site["image_repository"] and values.get("repository") == prov["repo"]
                and values.get("digest") == prov["digest"],
                "inactive HelmRelease pin does not match its CD provenance attestation (delivery in flight?)")
        image = f"{prov['repo']}@{prov['digest']}"
        pods = k.get("pods", selector=f"app.kubernetes.io/instance={self.rel}-{idle},app.kubernetes.io/component=jellyfin")
        ready = [p for p in pods["items"] if p["metadata"].get("deletionTimestamp") is None
                 and any(c["name"] == "jellyfin" and c["image"] == image for c in p["spec"]["containers"])
                 and any(s.get("name") == "jellyfin" and s.get("ready") is True for s in p.get("status", {}).get("containerStatuses") or [])]
        require(len(ready) == 1, f"expected exactly one Ready inactive pod on the attested image; found {len(ready)}")
        pod = ready[0]["metadata"]
        out = k.exec(pod["name"], "jellyfin", ["sh", "-c",
                     'set -- "$JELLYFIN_DATA_DIR"/plugins/Jellyfin.Plugin.PhantomLibrary*/Jellyfin.Plugin.PhantomLibrary.dll;'
                     ' [ "$#" = 1 ] && [ -f "$1" ] || exit 3; sha256sum "$1" | cut -d" " -f1']).stdout.strip()
        require(out == prov["dll"], "installed plugin DLL differs from the CD-attested build (delivery in flight?)")
        key = delivery_key(idle, prov["repo"], prov["digest"], out, prov["version"], prov["commit"], pod["name"],
                           pod["uid"], self.site["dev_host"], self.site["prod_host"], roles["fingerprint"])
        require(ann.get(ANN_DELIVERY) == key,
                "inactive pod/image/DLL/routing is not covered by the CD verified-delivery attestation")
        return {"colour": idle, "pod": pod["name"], "uid": pod["uid"], "image": image, "dll_sha256": out,
                "version": prov["version"], "commit": prov["commit"], "delivery_key": key,
                "node": ready[0]["spec"].get("nodeName")}

    def wait_binding(self):
        deadline = time.monotonic() + self.delivery_wait
        while True:
            roles = self.roles()
            try:
                return roles, self.idle_binding(roles)
            except RigError as e:
                if time.monotonic() >= deadline:
                    raise
                log(f"waiting for a verified CD delivery on the inactive colour: {e}")
                time.sleep(15)

    # -- journal (mutex + crash record) ----------------------------------
    def take_journal(self, binding, original):
        body = {"run_id": self.run_id, "colour": binding["colour"], "pod_uid": binding["uid"],
                "original": {f: original[f] for f in OWNED_FIELDS},
                "owned": self.owned_values(),
                "expires_at": int(time.time()) + self.timeout + 1800}
        obj = {"apiVersion": "v1", "kind": "Secret", "type": "Opaque",
               "metadata": {"name": JOURNAL, "namespace": self.ns, "labels": {OWNER_LABEL: "journal"}},
               "data": {"journal.json": base64.b64encode(json.dumps(body).encode()).decode()}}
        try:
            self.kube.apply_create(obj)
        except RigError as e:
            raise RigError(f"another rig holds {JOURNAL} (or a crashed run needs --recover): {e}") from None
        self.journal_taken = True

    def read_journal(self):
        if not self.kube.exists("secret", JOURNAL):
            return None
        return json.loads(base64.b64decode(self.kube.get("secret", JOURNAL)["data"]["journal.json"]))

    # -- owned Prowlarr --------------------------------------------------
    def shared_image(self):
        dep = self.kube.get("deployment", self.site["shared_prowlarr"]["deployment"])
        imgs = [c["image"] for c in dep["spec"]["template"]["spec"]["containers"]]
        require(len(imgs) == 1 and "@sha256:" in imgs[0], "shared Prowlarr image is not digest-pinned")
        return imgs[0]

    def provision(self, image):
        labels = {RUN_LABEL: self.run_id, OWNER_LABEL: "owned"}
        pod_labels = {**labels, "app.kubernetes.io/name": "p13-isolated-indexer-rig"}
        cfg = ("<Config><BindAddress>*</BindAddress><Port>9696</Port><EnableSsl>False</EnableSsl>"
               "<LaunchBrowser>False</LaunchBrowser><ApiKey>__KEY__</ApiKey><AuthenticationMethod>External</AuthenticationMethod>"
               "<AuthenticationRequired>DisabledForLocalAddresses</AuthenticationRequired><Branch>master</Branch>"
               "<LogLevel>info</LogLevel><UrlBase></UrlBase><InstanceName>" + self.run_id + "</InstanceName>"
               "<UpdateMechanism>Docker</UpdateMechanism><AnalyticsEnabled>False</AnalyticsEnabled></Config>")
        job = {"apiVersion": "batch/v1", "kind": "Job",
               "metadata": {"name": self.run_id, "namespace": self.ns, "labels": labels},
               "spec": {"backoffLimit": 0, "activeDeadlineSeconds": self.timeout + 1200, "ttlSecondsAfterFinished": 60,
                        "template": {"metadata": {"labels": pod_labels}, "spec": {
                            "restartPolicy": "Never", "automountServiceAccountToken": False,
                            "securityContext": {"fsGroup": 1000},
                            "initContainers": [{"name": "seed", "image": image, "command": ["sh", "-c",
                                "umask 077; sed \"s/__KEY__/$(cat /key/api-key)/\" > /config/config.xml <<'EOF'\n" + cfg + "\nEOF\n"
                                "chown 1000:1000 /config/config.xml"],
                                "volumeMounts": [{"name": "config", "mountPath": "/config"}, {"name": "key", "mountPath": "/key", "readOnly": True}]}],
                            "containers": [{"name": "prowlarr", "image": image,
                                            "env": [{"name": "PUID", "value": "1000"}, {"name": "PGID", "value": "1000"}, {"name": "TZ", "value": "Etc/UTC"}],
                                            "ports": [{"containerPort": 9696, "name": "http"}],
                                            "readinessProbe": {"httpGet": {"path": "/ping", "port": 9696}, "periodSeconds": 3},
                                            "resources": {"requests": {"cpu": "50m", "memory": "128Mi"}, "limits": {"cpu": "1", "memory": "512Mi"}},
                                            "volumeMounts": [{"name": "config", "mountPath": "/config"}]}],
                            "volumes": [{"name": "config", "emptyDir": {}},
                                        {"name": "key", "secret": {"secretName": self.run_id, "defaultMode": 0o400}}]}}}}
        self.resources_created = True
        created = self.kube.apply_create(job)
        owner = [{"apiVersion": "batch/v1", "kind": "Job", "name": self.run_id, "uid": created["metadata"]["uid"],
                  "controller": False, "blockOwnerDeletion": False}]
        self.kube.apply_create({"apiVersion": "v1", "kind": "Secret", "type": "Opaque",
                                "metadata": {"name": self.run_id, "namespace": self.ns, "labels": labels, "ownerReferences": owner},
                                "data": {"api-key": base64.b64encode(self.rig_key.encode()).decode()}})
        self.kube.apply_create({"apiVersion": "v1", "kind": "Service",
                                "metadata": {"name": self.svc, "namespace": self.ns, "labels": labels, "ownerReferences": owner},
                                "spec": {"selector": {RUN_LABEL: self.run_id}, "ports": [{"port": 9696, "targetPort": 9696, "name": "http"}]}})

    def rig_pod(self):
        deadline = time.monotonic() + self.ready_timeout
        while time.monotonic() < deadline:
            pods = self.kube.get("pods", selector=f"{RUN_LABEL}={self.run_id}")["items"]
            ready = [p for p in pods if any(s.get("ready") for s in p.get("status", {}).get("containerStatuses") or [])]
            failed = [p for p in pods if p.get("status", {}).get("phase") in ("Failed", "Succeeded")]
            require(not failed, "owned Prowlarr pod terminated")
            if len(ready) == 1:
                return ready[0]
            time.sleep(2)
        raise RigError("owned Prowlarr did not become Ready")

    def copy_upstreams(self, shared, rig):
        """Copy enabled, credential-free upstream definitions. Never reads/logs secrets."""
        def credential_free(row):
            return all(f.get("privacy", "normal") == "normal" or f.get("value") in (None, "")
                       for f in row.get("fields") or [])
        tags = {t["id"]: t["label"] for t in shared.call("/api/v1/tag") or []}
        rig_tags = {}

        def tag_ids(ids):
            out = []
            for i in ids or []:
                label = tags.get(i)
                if label is None:
                    continue
                if label not in rig_tags:
                    rig_tags[label] = rig.call("/api/v1/tag", "POST", {"label": label})["id"]
                out.append(rig_tags[label])
            return out

        proxies, skipped = [], []
        for px in shared.call("/api/v1/indexerproxy") or []:
            if not credential_free(px):
                skipped.append(px.get("name"))
                continue
            body = {k: v for k, v in px.items() if k != "id"}
            body["tags"] = tag_ids(px.get("tags"))
            rig.call("/api/v1/indexerproxy?forceSave=true", "POST", body, timeout=self.upstream_timeout)
            proxies.append(px.get("name"))
        profiles = rig.call("/api/v1/appprofile") or []
        require(profiles, "owned Prowlarr has no app profile")
        bodies = []
        for ix in shared.call("/api/v1/indexer") or []:
            if not ix.get("enable"):
                continue
            if not credential_free(ix):
                skipped.append(ix.get("name"))
                continue
            body = {k: v for k, v in ix.items() if k not in ("id", "added")}
            body.update(tags=tag_ids(ix.get("tags")), appProfileId=profiles[0]["id"], enable=True)
            bodies.append(body)
        # forceSave still runs Prowlarr's connection test (through a Cloudflare
        # solver proxy for tagged definitions: minutes). Post concurrently with a
        # generous bound; a lost/timed-out response is reconciled by the exact
        # inventory check below, never assumed.
        rejected, errors = [], []

        def post(body):
            try:
                rig.call("/api/v1/indexer?forceSave=true", "POST", body, timeout=self.upstream_timeout)
            except HttpStatus as e:
                # Prowlarr refuses a definition whose live connection test fails
                # from this instance (e.g. upstream/solver unavailable). Record it;
                # never fake it present.
                rejected.append(body["name"]) if e.code == 400 else errors.append(f"{body['name']}: {e}")
            except RigError as e:
                errors.append(f"{body['name']}: {e}")
        threads = [threading.Thread(target=post, args=(b,), daemon=True) for b in bodies]
        for t in threads:
            t.start()
        for t in threads:
            t.join(self.upstream_timeout + 30)
        live = sorted(r["name"] for r in rig.call("/api/v1/indexer") or [] if r.get("enable"))
        expected = sorted(b["name"] for b in bodies if b["name"] not in rejected)
        require(not errors, f"upstream copy failed: {errors}")
        require(expected and live == expected,
                f"owned Prowlarr does not hold exactly the accepted enabled upstreams (want {expected}, have {live})")
        return {"indexers": live, "proxies": proxies, "skipped_credentialed": sorted(skipped),
                "failed_connection_test": sorted(rejected)}

    def fault_host(self, binding):
        fh = self.site.get("fault_host")
        if fh:
            return fh
        node = self.kube.get("node", binding["node"]) if binding.get("node") else None
        addrs = [a["address"] for a in ((node or {}).get("status", {}).get("addresses") or []) if a.get("type") == "InternalIP"]
        for a in addrs:
            with contextlib.suppress(OSError), socket.socket() as s:
                s.bind((a, 0))
                return a
        raise RigError("no launcher-local node InternalIP; set site fault_host to an address the cluster can reach")

    def probe_fault_reach(self, host, rig_pod):
        nonce = secrets.token_hex(8)

        class H(httpserver.BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(200)
                self.end_headers()
                self.wfile.write(nonce.encode())

            def log_message(self, *_):
                pass

        srv = httpserver.ThreadingHTTPServer((host, 0), H)
        t = threading.Thread(target=srv.serve_forever, daemon=True)
        t.start()
        try:
            out = self.kube.exec(rig_pod["metadata"]["name"], "prowlarr",
                                 ["curl", "-fsS", "-m", "10", f"http://{host}:{srv.server_port}/reach"]).stdout
            require(out.strip() == nonce, "fault listener address is not reachable from the owned Prowlarr")
        finally:
            srv.shutdown()
            srv.server_close()

    def service_ip(self, host):
        """Resolve an in-cluster URL host to a ClusterIP (Service name forms or literal IP)."""
        try:
            return str(ipaddress.ip_address(host))
        except ValueError:
            pass
        parts = host.split(".")
        ns = parts[1] if len(parts) > 1 and parts[1] != "svc" else self.ns
        if len(parts) > 2 and parts[2] != "svc":
            return None
        svc = self.kube.get("service", parts[0]) if ns == self.ns else None
        return (svc or {}).get("spec", {}).get("clusterIP")

    # -- guarded config override ----------------------------------------
    def owned_values(self):
        return {"ProwlarrBaseUrl": self.owned_url, "ProwlarrApiKey": self.rig_key,
                "ProwlarrIndexerDiscoveryTtlMinutes": RIG_DISCOVERY_TTL_MINUTES}

    def override(self, jf):
        """Write ONLY the owned fields onto the CURRENT inactive config.

        The config is re-read immediately before the POST (never the copy captured
        before slow provisioning), so concurrent unrelated edits are preserved; any
        owned field that no longer equals the journaled original is foreign and the
        override is refused. ``override_attempted`` is set BEFORE sending: a write
        committed server-side whose response is lost is reconciled by cleanup.
        """
        cur = jf.config()
        changed = [f for f in OWNED_FIELDS if cur.get(f) != self.original[f]]
        require(not changed, f"inactive plugin owned settings changed since preparation ({changed}); refusing override")
        new = dict(cur)
        new.update(self.owned_values())
        self.override_attempted = True
        jf.write_config(new)
        after = jf.config()
        require(all(after.get(f) == v for f, v in self.owned_values().items()),
                "inactive plugin did not accept the owned Prowlarr override")
        require({k: v for k, v in after.items() if k not in OWNED_FIELDS}
                == {k: v for k, v in cur.items() if k not in OWNED_FIELDS},
                "override changed unrelated plugin settings (concurrent edit in the GET->POST window)")

    @staticmethod
    def guarded_restore(jf, original, owned):
        """Restore ONLY fields still holding our owned value; preserve everything else.

        Each owned field must currently equal either our owned value (restore it) or
        the original (leave it). Anything else is a foreign edit: refuse, so cleanup
        fails closed with the journal retained. Fields missing from an older journal
        are ignored.
        """
        cur = jf.config()
        fields = [f for f in OWNED_FIELDS if f in original and f in owned]
        foreign = [f for f in fields if cur.get(f) not in (owned[f], original[f])]
        require(not foreign, f"inactive plugin Prowlarr settings changed concurrently ({foreign}); "
                "refusing to overwrite foreign values")
        todo = [f for f in fields if cur.get(f) != original[f]]
        if not todo:
            return "already-original"
        new = dict(cur)
        for f in todo:
            new[f] = original[f]
        jf.write_config(new)
        after = jf.config()
        require(all(after.get(f) == original[f] for f in fields), "restore did not take effect")
        require({k: v for k, v in after.items() if k not in OWNED_FIELDS}
                == {k: v for k, v in cur.items() if k not in OWNED_FIELDS}, "restore changed unrelated settings")
        return "restored"

    def jellyfin_for(self, colour, token):
        pods = self.kube.get("pods", selector=f"app.kubernetes.io/instance={self.rel}-{colour},app.kubernetes.io/component=jellyfin")
        ready = [p for p in pods["items"] if p["metadata"].get("deletionTimestamp") is None and any(
            s.get("name") == "jellyfin" and s.get("ready") for s in p.get("status", {}).get("containerStatuses") or [])]
        require(len(ready) == 1, f"no unique Ready {colour} Jellyfin pod")
        return ready[0]

    # -- synchronous safety gate + watchdog -----------------------------
    def verify_bound(self, stage, jf, expect_owned, full=True):
        """Prove, NOW, that roles/active workload/inactive delivery+pod and the inactive
        config still match what was pinned. Called synchronously immediately before the
        override, before the callback starts and after it exits (``full``: re-exec the
        DLL hash and recompute the delivery key); the watchdog runs the cheap form."""
        pinned, binding = self.pinned, self.binding
        roles = self.roles()
        require(roles["active"] == pinned["active"] and roles["idle"] == pinned["idle"],
                f"{stage}: roles changed (active={roles['active']}, inactive={roles['idle']})")
        require(roles["fingerprint"] == pinned["fingerprint"], f"{stage}: live routing/roles changed")
        require(self.active_snapshot(roles) == pinned["active_snapshot"], f"{stage}: active workload changed")
        pod = self.jellyfin_for(binding["colour"], self.admin_token)
        require(pod["metadata"]["uid"] == binding["uid"], f"{stage}: inactive pod was replaced (rollout)")
        if full:
            now = self.idle_binding(roles)
            require(now["delivery_key"] == binding["delivery_key"] and now["uid"] == binding["uid"],
                    f"{stage}: inactive CD delivery binding changed")
            require(jf.plugin_version() == binding["version"], f"{stage}: loaded inactive plugin version changed")
        else:
            hr = self.kube.get("helmrelease", f"{self.rel}-{binding['colour']}")
            require((hr["metadata"].get("annotations") or {}).get(ANN_DELIVERY) == binding["delivery_key"],
                    f"{stage}: inactive CD delivery attestation changed")
        cfg = jf.config()
        want = self.owned_values() if expect_owned else self.original
        bad = [f for f in OWNED_FIELDS if cfg.get(f) != want[f]]
        require(not bad, f"{stage}: inactive plugin owned settings are not as expected ({bad})")

    def watchdog(self, jf, stop):
        while not stop.wait(self.watchdog_interval):
            try:
                self.verify_bound("watchdog", jf, expect_owned=True, full=False)
            except Exception as e:  # noqa: BLE001 - any failure to prove safety is drift
                self.drift = str(e)
                log(f"DRIFT: {e}; terminating callback")
                self._kill_child()
                return

    def _kill_child(self):
        child = self.child
        if child and child.poll() is None:
            with contextlib.suppress(ProcessLookupError):
                os.killpg(child.pid, signal.SIGTERM)
            try:
                child.wait(timeout=10)
            except subprocess.TimeoutExpired:
                with contextlib.suppress(ProcessLookupError):
                    os.killpg(child.pid, signal.SIGKILL)

    # -- main lifecycle --------------------------------------------------
    def execute(self):
        rc = EXIT_FAIL
        try:
            rc = self._run()
        except RigError as e:
            self.report["error"] = str(e)
            log(f"FAIL: {e}")
        except KeyboardInterrupt:
            self.report["error"] = "interrupted"
        finally:
            signal.signal(signal.SIGTERM, signal.SIG_IGN)
            signal.signal(signal.SIGINT, signal.SIG_IGN)
            cleanup_ok = self.cleanup()
            if not cleanup_ok:
                rc = EXIT_CLEANUP
                self.report["result"] = "cleanup-failed"
            elif rc != EXIT_OK:
                self.report["result"] = "fail"
            self.report["finished_at"] = _now()
            self.write_receipt()
            signal.signal(signal.SIGTERM, signal.SIG_DFL)
            signal.signal(signal.SIGINT, signal.SIG_DFL)
        print(f"RESULT: p13-isolated-indexer-rig {self.report['result']} run={self.run_id}"
              + (f" error={self.report['error']}" if self.report.get("error") else ""), flush=True)
        return rc

    def _run(self):
        k, site = self.kube, self.site
        sp = site["shared_prowlarr"]
        self.admin_token = k.secret_value(site["admin_token_secret"]["name"], site["admin_token_secret"]["key"])
        shared_key = k.secret_value(sp["api_key_secret"], sp["api_key_key"])
        stale = self.read_journal()
        if stale:
            require(stale.get("expires_at", 0) < time.time(),
                    f"journal {JOURNAL} is held by live run {stale.get('run_id')}; refusing concurrent rig")
            log(f"recovering expired journal of {stale.get('run_id')}")
            require(recover(site, k) == 0, "recovery of the expired rig journal failed")

        roles, binding = self.wait_binding()
        pinned = {"fingerprint": roles["fingerprint"], "active": roles["active"], "idle": roles["idle"],
                  "active_snapshot": self.active_snapshot(roles)}
        self.report["roles"] = {"active": roles["active"], "idle": roles["idle"], "routing_fingerprint": roles["fingerprint"],
                                "active_pod": roles["active_pod"]}
        self.report["binding"] = {k2: v for k2, v in binding.items() if k2 != "node"}

        shared_url = self.stack.enter_context(k.port_forward(f"svc/{sp['service']}", sp["port"]))
        shared = Prowlarr(shared_url, shared_key)
        active_pod = self.jellyfin_for(roles["active"], self.admin_token)
        prod_url = self.stack.enter_context(k.port_forward(f"pod/{active_pod['metadata']['name']}", 8096))
        idle_url = self.stack.enter_context(k.port_forward(f"pod/{binding['pod']}", 8096))
        prod, jf = Jellyfin(prod_url, self.admin_token), Jellyfin(idle_url, self.admin_token)
        self.jf = jf

        require(jf.plugin_version() == binding["version"], "loaded inactive plugin version is not the CD-attested revision")
        rig_server_id, prod_server_id = jf.server_id(), prod.server_id()
        prod_cfg = prod.config()
        original = jf.config()
        missing = [f for f in OWNED_FIELDS if f not in original]
        require(not missing, f"inactive plugin configuration lacks owned fields {missing} (plugin too old for the rig)")
        self.original = {f: original[f] for f in OWNED_FIELDS}
        for cfg_url in (original["ProwlarrBaseUrl"], prod_cfg["ProwlarrBaseUrl"]):
            require(not (urllib.parse.urlsplit(cfg_url).hostname or "").startswith("p13rig-"),
                    "a plugin already points at a rig Prowlarr; run --recover first")
        before = {"active_snapshot": pinned["active_snapshot"], "production_plugin_prowlarr": prowlarr_settings(prod_cfg),
                  "shared_prowlarr": prowlarr_inventory(shared)}
        self.before, self.pinned, self.binding, self.shared, self.prod = before, pinned, binding, shared, prod
        self.report["invariants"]["before"] = before
        self.report["identity"] = {"rig_server_id": rig_server_id, "production_server_id": prod_server_id,
                                   "shared_server_id": rig_server_id == prod_server_id,
                                   "identity_basis": "role+pod uid+CD delivery key (ServerId is persisted, not runtime identity)"}
        shared_ip = k.get("service", sp["service"])["spec"]["clusterIP"]
        orig_host = urllib.parse.urlsplit(original["ProwlarrBaseUrl"]).hostname or ""
        self.report["isolation"] = {
            "inactive_original_url_aliases_shared": self.service_ip(orig_host) == shared_ip,
            "inactive_original_key_is_shared": original["ProwlarrApiKey"] == shared_key,
            "production_key_is_shared": prod_cfg["ProwlarrApiKey"] == shared_key}

        self.take_journal(binding, original)
        self.provision(self.shared_image())
        rig_pod = self.rig_pod()
        rig_url = self.stack.enter_context(k.port_forward(f"pod/{rig_pod['metadata']['name']}", 9696))
        rig = Prowlarr(rig_url, self.rig_key)
        owned_ip = self.service_ip(f"{self.svc}.{self.ns}.svc")
        require(owned_ip and owned_ip != shared_ip, "owned Prowlarr URL resolves to the shared Prowlarr Service")
        require(self.rig_key not in (shared_key, prod_cfg["ProwlarrApiKey"], original["ProwlarrApiKey"]), "owned key collides")
        require(rig.accepts(), "owned Prowlarr rejected its own key")
        require(not Prowlarr(shared_url, self.rig_key).accepts(), "shared Prowlarr accepts the owned key: not isolated")
        require(not Prowlarr(rig_url, shared_key).accepts(), "owned Prowlarr accepts the shared key: not isolated")
        self.report["isolation"].update(owned_url_host=f"{self.svc}.{self.ns}.svc", owned_key_fp=fingerprint(self.rig_key),
                                        keys_cross_rejected=True)
        self.report["upstreams"] = self.copy_upstreams(shared, rig)
        fhost = self.fault_host(binding)
        self.probe_fault_reach(fhost, rig_pod)
        self.report["fault_host_reachable"] = True

        # Synchronous gate immediately before the ONLY plugin write: a role flip / host
        # swap / inactive rollout / CD re-delivery / owned-field edit during slow
        # provisioning is refused here, before any write or callback.
        self.verify_bound("before override", jf, expect_owned=False)
        self.override(jf)
        self.verify_bound("before callback", jf, expect_owned=True)
        self.report["override"] = {"colour": binding["colour"], "pod_uid": binding["uid"], "applied": True,
                                   "discovery_ttl_minutes": RIG_DISCOVERY_TTL_MINUTES}

        config = dict(site.get("acceptance") or {})
        config.update(jellyfin_url=idle_url, jellyfin_token=self.admin_token, production_jellyfin_url=prod_url,
                      production_jellyfin_token=self.admin_token, rig_server_id=rig_server_id,
                      plugin_version=binding["version"], prowlarr_url=rig_url, prowlarr_internal_url=self.owned_url,
                      prowlarr_token=self.rig_key, fault_bind_host=fhost, fault_advertise_host=fhost,
                      rig={"run_id": self.run_id, "colour": binding["colour"], "pod": binding["pod"],
                           "pod_uid": binding["uid"], "image": binding["image"], "delivery_key": binding["delivery_key"],
                           "routing_fingerprint": roles["fingerprint"], "plugin_commit": binding["commit"]})
        self.config_dir = tempfile.mkdtemp(prefix="p13-rig-")
        path = os.path.join(self.config_dir, "p13-config.json")
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as fh:
            json.dump(config, fh)
        env = {**os.environ, "P13_CONFIG": path, "P13_RIG_RUN_ID": self.run_id}
        stop = threading.Event()
        wd = threading.Thread(target=self.watchdog, args=(jf, stop), daemon=True)
        log(f"rig ready ({self.run_id}); running callback")
        self.child = subprocess.Popen(self.command, env=env, start_new_session=True)
        wd.start()
        try:
            try:
                code = self.child.wait(timeout=self.timeout)
            except subprocess.TimeoutExpired:
                self._kill_child()
                raise RigError("callback timed out") from None
        finally:
            stop.set()
            wd.join(timeout=60)
            self._kill_child()
        self.report["callback_exit"] = code
        require(self.drift is None, f"drift detected: {self.drift}")
        # Synchronous final validation: a callback that triggers drift and exits before
        # the next watchdog tick must not produce a passing receipt.
        self.verify_bound("after callback", jf, expect_owned=True)
        require(code == 0, f"callback exited {code}")
        self.report["result"] = "pass"
        return EXIT_OK

    def cleanup(self):
        c, ok = self.report["cleanup"], True

        def step(name, fn):
            nonlocal ok
            try:
                c[name] = fn() or "ok"
            except Exception as e:  # noqa: BLE001 - every cleanup failure is recorded and fails closed
                c[name] = f"FAILED: {e}"
                ok = False
                log(f"CLEANUP FAILED {name}: {e}")

        self._kill_child()
        if self.override_attempted:
            # Attempted, not "acknowledged": a committed POST whose response was lost is
            # reconciled from the effective config (restore only owned values).
            step("restore_inactive_config", self._restore_with_reconnect)
            self.restore_proven = not str(c["restore_inactive_config"]).startswith("FAILED")
        else:
            self.restore_proven = True
        if self.resources_created:
            if self.restore_proven:
                step("health_rows", lambda: self._delete_health_rows(self.binding_pod_for_cleanup()))
                step("owned_resources", self._delete_owned)
            else:
                # The inactive consumer may still point at the owned Prowlarr: never
                # delete it out from under it. Journal is retained below for --recover.
                c["health_rows"] = c["owned_resources"] = "RETAINED: inactive config restore unproven; run --recover"
        if self.journal_taken:
            if ok:
                step("journal", lambda: self.kube.delete("secret", JOURNAL))
            else:
                c["journal"] = "RETAINED for --recover"
        if self.config_dir:
            step("callback_config", lambda: _rmtree(self.config_dir))
        if hasattr(self, "before"):
            step("production_invariants", self._verify_invariants)
        step("port_forwards", lambda: self.stack.close())
        return ok

    def binding_pod_for_cleanup(self):
        return self.jellyfin_for(self.binding["colour"], self.admin_token)["metadata"]["name"]

    def _restore_with_reconnect(self):
        owned = self.owned_values()
        deadline, last, first = time.monotonic() + self.restore_deadline, None, True
        while first or time.monotonic() < deadline:
            first = False
            try:
                try:
                    return self.guarded_restore(self.jf, self.original, owned)
                except RigError as e:
                    if "changed concurrently" in str(e):
                        raise
                    last = e
                # Pod replaced/port-forward dead: reconnect to the CURRENT pod of the journaled colour.
                pod = self.jellyfin_for(self.binding["colour"], self.admin_token)
                with self.kube.port_forward(f"pod/{pod['metadata']['name']}", 8096) as url:
                    return self.guarded_restore(Jellyfin(url, self.admin_token), self.original, owned)
            except RigError as e:
                if "changed concurrently" in str(e):
                    raise
                last = e
                time.sleep(max(0.0, min(5.0, deadline - time.monotonic())))
        raise RigError(f"could not restore inactive plugin config: {last}")

    def _delete_health_rows(self, pod):
        prefix = health_key_prefix(self.owned_url)
        require(re.fullmatch(r"Prowlarr:[0-9A-F]{64}:", prefix), "bad health key prefix")
        sql = f"DELETE FROM indexer_health WHERE indexer_key LIKE '{prefix}%'"
        out = self.kube.exec(pod, "jellyfin", ["sh", "-c",
              'PGPASSWORD="$PHANTOM_POSTGRES_PASSWORD" psql -v ON_ERROR_STOP=1 -h "$PHANTOM_POSTGRES_HOST" '
              '-U "$PHANTOM_POSTGRES_USER" -d "$PHANTOM_POSTGRES_DB" -tAc "$1"', "sh", sql]).stdout.strip()
        return f"deleted rows keyed {prefix[:20]}… ({out})"

    def _delete_owned(self):
        sel = f"{RUN_LABEL}={self.run_id}"
        for kind in ("job", "service", "secret", "pod"):
            self.kube.delete(kind, selector=sel)
        deadline = time.monotonic() + 120
        while time.monotonic() < deadline:
            left = [f"{kind}:{o['metadata']['name']}" for kind in ("job", "service", "secret", "pod")
                    for o in self.kube.get(kind, selector=sel)["items"]]
            if not left:
                return "absent"
            time.sleep(2)
        raise RigError(f"owned resources still present: {left}")

    def _verify_invariants(self):
        roles = self.roles()
        after = {"active_snapshot": self.active_snapshot(roles),
                 "production_plugin_prowlarr": prowlarr_settings(self.prod.config()),
                 "shared_prowlarr": prowlarr_inventory(self.shared)}
        self.report["invariants"]["after"] = after
        require(roles["active"] == self.pinned["active"], "active role changed")
        for key in ("active_snapshot", "production_plugin_prowlarr", "shared_prowlarr"):
            require(after[key] == self.before[key], f"production invariant changed: {key}")
        self.report["invariants"]["unchanged"] = True
        return "unchanged"

    def write_receipt(self):
        path = self.receipt_path or os.path.join(tempfile.mkdtemp(prefix="p13-rig-receipt-"), "receipt.json")
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as fh:
            json.dump(self.report, fh, indent=2, default=str)
        print(f"Receipt: {path}", flush=True)


def recover(site, kube):
    """Restore an orphaned journal (after SIGKILL/host loss) and delete leftovers."""
    j = json.loads(base64.b64decode(kube.get("secret", JOURNAL)["data"]["journal.json"])) if kube.exists("secret", JOURNAL) else None
    rig = Rig(site, kube, command=[])
    rig.admin_token = kube.secret_value(site["admin_token_secret"]["name"], site["admin_token_secret"]["key"])
    rc = 0
    if j:
        pod = rig.jellyfin_for(j["colour"], rig.admin_token)
        with kube.port_forward(f"pod/{pod['metadata']['name']}", 8096) as url:
            state = Rig.guarded_restore(Jellyfin(url, rig.admin_token), j["original"], j["owned"])
        log(f"journal {j['run_id']}: {state}")
        rig.run_id, rig.owned_url = j["run_id"], j["owned"]["ProwlarrBaseUrl"]
        rig._delete_health_rows(pod["metadata"]["name"])
    leftovers = {o["metadata"]["labels"][RUN_LABEL] for kind in ("job", "service", "secret", "pod")
                 for o in kube.get(kind, selector=RUN_LABEL)["items"]}
    for run in sorted(leftovers):
        rig.run_id = run
        rig._delete_owned()
    if j:
        kube.delete("secret", JOURNAL)
    log(f"recovered; removed {len(leftovers)} orphaned run(s)")
    return rc


def _rmtree(path):
    for root, dirs, files in os.walk(path, topdown=False):
        for f in files:
            os.unlink(os.path.join(root, f))
        for d in dirs:
            os.rmdir(os.path.join(root, d))
    os.rmdir(path)


def _now():
    return dt.datetime.now(dt.timezone.utc).isoformat()


def main(argv=None, kube_factory=None):
    import argparse
    ap = argparse.ArgumentParser(prog="p13-isolated-indexer-rig", description=__doc__.split("\n")[0])
    ap.add_argument("--site-config", default=os.environ.get("P13_RIG_SITE_CONFIG"))
    ap.add_argument("--context", default=os.environ.get("P13_RIG_KUBE_CONTEXT"))
    ap.add_argument("--timeout", type=int, default=int(os.environ.get("P13_RIG_TIMEOUT", "1800")))
    ap.add_argument("--delivery-wait", type=int, default=int(os.environ.get("P13_RIG_DELIVERY_WAIT", "900")))
    ap.add_argument("--receipt", default=os.environ.get("P13_RIG_RECEIPT"))
    ap.add_argument("--recover", action="store_true", help="restore an orphaned journal and delete leftovers")
    ap.add_argument("command", nargs=argparse.REMAINDER, help="-- <acceptance command> (receives P13_CONFIG)")
    args = ap.parse_args(argv)
    kube_factory = kube_factory or (lambda ns: Kube(ns or "default", args.context))
    try:
        site = load_site(kube_factory, args.site_config)
    except (RigError, OSError, ValueError, KeyError) as e:
        print(f"RESULT: p13-isolated-indexer-rig fail error=site config: {e}", flush=True)
        return EXIT_FAIL
    kube = kube_factory(site["namespace"])
    if args.recover:
        try:
            return recover(site, kube)
        except RigError as e:
            print(f"RESULT: p13-isolated-indexer-rig recover-failed error={e}", flush=True)
            return EXIT_CLEANUP
    command = args.command[1:] if args.command[:1] == ["--"] else args.command
    if not command:
        ap.error("an acceptance command is required after --")
    rig = Rig(site, kube, command, timeout=args.timeout, receipt=args.receipt, delivery_wait=args.delivery_wait)

    def on_signal(signum, _):
        raise KeyboardInterrupt(signum)
    signal.signal(signal.SIGTERM, on_signal)
    signal.signal(signal.SIGINT, on_signal)
    return rig.execute()
