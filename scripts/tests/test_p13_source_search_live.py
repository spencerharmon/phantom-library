"""HTTP contract/negative controls for the acceptance harness, NOT live acceptance."""
import copy
import importlib.util
import json
import math
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse
import urllib.request
from unittest.mock import patch

SOURCE = Path(os.environ.get("P13_HARNESS_SOURCE", str(Path(__file__).resolve().parents[2]
              / "tools/rig-scenarios/p13-source-search-live.py")))
spec = importlib.util.spec_from_file_location("p13_live", SOURCE)
live = importlib.util.module_from_spec(spec)
spec.loader.exec_module(live)


class Fixture(live.http.server.ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self):
        super().__init__(("127.0.0.1", 0), Handler)
        self.rows = []
        self.fault_connection = None
        self.fault_url = None
        self.history_mode = "good"
        self.search_mode = "good"
        self.requests = []
        self.posts = 0
        self.fail_post_response = False
        self.fail_delete = False
        self.shared_server_id = False
        self.thread = threading.Thread(target=self.serve_forever, daemon=True)
        self.thread.start()
        url = f"http://127.0.0.1:{self.server_port}"
        now = int(time.time())
        self.config = dict(mimir_url=url, metric_job="fixture", loaded_at=now - 2 * live.WINDOW,
                           post_end=now,
                           jellyfin_url=url + "/rig", jellyfin_token="rig-token",
                           production_jellyfin_url=url + "/prod", production_jellyfin_token="prod-token",
                           rig_server_id="rig-id", plugin_version="1.2.3.4", prowlarr_url=url,
                           prowlarr_internal_url=url, prowlarr_token="rig-key",
                           fault_bind_host="127.0.0.1", fault_advertise_host="127.0.0.1",
                           movie_external_id="movie_42", episode_external_id="episode_43_s01e02")

    def close(self):
        if self.fault_connection:
            self.fault_connection.close()
        self.shutdown()
        self.server_close()
        self.thread.join(timeout=3)


class Handler(live.http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def reply(self, data, status=200):
        data = json.dumps(data).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_DELETE(self):
        if self.server.fail_delete:
            self.reply({}, 500)
        else:
            self.server.rows = []
            self.reply(None)

    def do_POST(self):
        row = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if row.get("appProfileId") != 7:  # Prowlarr's validation: an app profile is required
            self.reply([{"propertyName": "AppProfileId"}], 400)
            return
        row["id"] = 19
        self.server.rows.append(row)
        self.server.posts += 1
        self.server.fault_url = next(f["value"] for f in row["fields"] if f["name"] == "baseUrl")
        self.reply(row, 500 if self.server.fail_post_response else 201)

    def do_GET(self):
        f = self.server
        p = urllib.parse.urlsplit(self.path)
        q = urllib.parse.parse_qs(p.query)
        f.requests.append(self.path)
        if p.path == "/api/v1/query":
            expr = q["query"][0]
            value = 10
            if "phantom_playback_outcome_total" in expr:
                baseline = f"@ {live.BASELINE_END}" in expr
                value = (6 if baseline else 12) if 'cause="no_candidate"' not in expr else (2 if baseline else 1)
                if f.history_mode == "zero" and not baseline:
                    value = 0
                if f.history_mode == "worse" and not baseline and 'cause="no_candidate"' in expr:
                    value = 5
            if f.history_mode == "nan":
                value = "NaN"
            result = [{"metric": {}, "value": [float(q["time"][0]), str(value)]}]
            if f.history_mode == "absent":
                result = []
            if f.history_mode == "wrong_time":
                result[0]["value"][0] -= 1
            payload = {"status": "success", "data": {"resultType": "vector", "result": result}}
            if f.history_mode == "warning":
                payload["warnings"] = ["partial data"]
            self.reply(payload)
        elif p.path.endswith("/System/Info/Public"):
            self.reply({"Id": "rig-id" if p.path.startswith("/rig/") or f.shared_server_id else "prod-id"})
        elif p.path.endswith("/Plugins"):
            self.reply([{"Name": "Phantom Library", "Version": "1.2.3.4", "Status": "Active"}])
        elif p.path.endswith("/Configuration"):
            prod = p.path.startswith("/prod/")
            shared = f.search_mode == "shared"
            self.reply({"ProwlarrBaseUrl": "http://production.example.com" if prod and not shared else f.config["prowlarr_internal_url"],
                        "ProwlarrApiKey": "prod-key" if prod and not shared else "rig-key",
                        "IndexerSearchBudgetMs": 10000, "ProwlarrIndexerDiscoveryTtlMinutes": 15})
        elif p.path == "/api/v1/indexer/schema":
            self.reply([{"name": name, "implementation": "Torznab", "fields": [{"name": "baseUrl"},
                         {"name": "apiPath"}, {"name": "apiKey"}]} for name in ("Other Provider", "Generic Torznab")])
        elif p.path == "/api/v1/appprofile":
            self.reply([{"id": 7, "name": "Standard"}])
        elif p.path == "/api/v1/indexer":
            self.reply(f.rows)
        elif p.path == "/api/v1/indexer/19":
            self.reply(f.rows[0])
        elif p.path.endswith("/Sources"):
            if f.fault_connection is None and f.search_mode != "no-fault":
                url = urllib.parse.urlsplit(f.fault_url)
                f.fault_connection = socket.create_connection((url.hostname, url.port))
                f.fault_connection.sendall(f"GET {url.path}/api?t=search&q=fixture HTTP/1.1\r\nHost: rig\r\n\r\n".encode())
                time.sleep(.02)  # let the actual fault handler accept the socket
            ident = urllib.parse.unquote(p.path.split("/")[-2])
            payload = {"ExternalId": ident, "Type": "episode" if ident.startswith("episode_") else "movie",
                       "Candidates": [{"Rank": 1, "InfoHash": "a" * 40, "Magnet": "magnet:?xt=urn:btih:" + "a" * 40,
                                       "IsRejected": False}]}
            if f.search_mode == "empty":
                payload["Candidates"] = []
            self.reply(payload)
        else:
            self.reply({}, 404)


class HarnessTests(unittest.TestCase):
    def setUp(self):
        self.fixture = Fixture()
        self.addCleanup(self.fixture.close)

    def test_http_history_and_full_fault_search_cleanup(self):
        report = {}
        live.history(self.fixture.config, report)
        live.search(self.fixture.config, report)
        self.assertEqual(1, self.fixture.posts)
        self.assertEqual([], self.fixture.rows)
        self.assertTrue(report["fault_indexer_removed"])
        self.assertEqual(2 / 6, report["playback"]["baseline"]["share"])
        self.assertEqual(1 / 12, report["playback"]["post"]["share"])
        for kind in ("movie", "episode"):
            self.assertEqual(20, len(report["samples"][kind]))
            self.assertLess(report["p95_seconds"][kind], 10)
            self.assertTrue(any(s["hung_overlap"] for s in report["samples"][kind]))
        sources = [p for p in self.fixture.requests if "/Sources?" in p]
        self.assertEqual(41, len(sources))  # one discovery warmup + 20 movie + 20 episode
        self.assertTrue(all("refresh=true" in p for p in sources))

    def test_p95_nearest_rank_and_real_threshold(self):
        self.assertEqual(19, live.p95(list(range(1, 21))))
        self.assertEqual(1, live.p95([1] * 19 + [30]))
        self.assertGreater(live.p95([1] * 18 + [11, 12]), 10)
        for values in ([1] * 19, [math.nan] * 20, [-1] * 20):
            with self.assertRaises(live.Failure):
                live.p95(values)

    def test_missing_zero_nan_warnings_wrong_time_regression_fail_closed(self):
        for mode in ("absent", "zero", "nan", "warning", "wrong_time", "worse"):
            with self.subTest(mode=mode):
                self.fixture.history_mode = mode
                with self.assertRaises(live.Failure):
                    live.history(self.fixture.config, {})

    def test_immature_window_even_when_ratio_improves(self):
        config = dict(self.fixture.config, loaded_at=self.fixture.config["post_end"] - 3600)
        report = {}
        with self.assertRaisesRegex(live.Failure, "24h window"):
            live.history(config, report)
        self.assertEqual(1 / 12, report["playback"]["post"]["share"])
        self.assertIn("health", report["queries"])

    def test_production_and_shared_prowlarr_refused_before_mutation(self):
        for mode in ("shared", "wrong-id", "wrong-version"):
            with self.subTest(mode=mode):
                config = dict(self.fixture.config)
                self.fixture.search_mode = mode
                if mode == "wrong-id":
                    config["rig_server_id"] = "prod-id"
                if mode == "wrong-version":
                    config["plugin_version"] = "0.0.0.0"
                with self.assertRaises(live.Failure):
                    live.search(config, {})
                self.assertEqual(0, self.fixture.posts)

    def test_shared_persisted_server_id_is_not_runtime_identity(self):
        self.fixture.shared_server_id = True
        live.rig_preflight(self.fixture.config, {})
        with self.assertRaisesRegex(live.Failure, "production fault injection"):
            live.rig_preflight(dict(self.fixture.config,
                                   production_jellyfin_url=self.fixture.config["jellyfin_url"]), {})
        self.assertEqual(0, self.fixture.posts)

    def test_cleanup_on_empty_response_and_lost_post_reply(self):
        self.fixture.search_mode = "empty"
        with self.assertRaisesRegex(live.Failure, "no ranked"):
            live.search(self.fixture.config, {})
        self.assertEqual([], self.fixture.rows)
        self.fixture.search_mode = "good"
        self.fixture.fail_post_response = True
        with self.assertRaisesRegex(live.Failure, "HTTP 500"):
            live.search(self.fixture.config, {})
        self.assertEqual([], self.fixture.rows)

    def test_no_discovery_and_slow_p95_refused_with_cleanup(self):
        self.fixture.search_mode = "no-fault"
        with patch.object(live.time, "monotonic", side_effect=[0, 0, 151]):
            with self.assertRaisesRegex(live.Failure, "fault never reached"):
                live.search(self.fixture.config, {})
        self.assertEqual([], self.fixture.rows)
        self.fixture.search_mode = "good"
        with patch.object(live, "p95", return_value=10.001):
            with self.assertRaisesRegex(live.Failure, "p95 exceeds"):
                live.search(self.fixture.config, {})
        self.assertEqual([], self.fixture.rows)

    def test_stale_window_cannot_reuse_a_past_improvement(self):
        with self.assertRaisesRegex(live.Failure, "stale"):
            live.history(dict(self.fixture.config, post_end=int(time.time()) - 121), {})

    def test_cleanup_failure_is_fatal_not_swallowed(self):
        self.fixture.fail_delete = True
        with self.assertRaisesRegex(live.Failure, "HTTP 500"):
            live.search(self.fixture.config, {})
        self.assertEqual(1, len(self.fixture.rows))

    def test_interrupt_cleans_owned_indexer(self):
        api = live.API(self.fixture.config["prowlarr_url"])
        with self.assertRaisesRegex(live.Failure, "interrupted"):
            with live.registered_indexer(api, "http://127.0.0.1:1234/fault", {}):
                live.interrupted(15, None)
        self.assertEqual([], self.fixture.rows)

    def test_candidate_failures(self):
        good = dict(ExternalId="movie_42", Type="movie", Candidates=[dict(Rank=1, InfoHash="a" * 40,
                    Magnet="magnet:?xt=urn:btih:" + "a" * 40, IsRejected=False)])
        self.assertEqual(1, live.candidates(good, "movie", "movie_42"))
        for change in ("empty", "rank", "reject", "hash", "identity", "error"):
            payload = copy.deepcopy(good)
            if change == "empty": payload["Candidates"] = []
            if change == "rank": payload["Candidates"] *= 2
            if change == "reject": payload["Candidates"][0]["IsRejected"] = True
            if change == "hash": payload["Candidates"][0]["InfoHash"] = "broken"
            if change == "identity": payload["Type"] = "episode"
            if change == "error": payload["ProbeErrorKind"] = "timeout"
            with self.subTest(change=change), self.assertRaises(live.Failure):
                live.candidates(payload, "movie", "movie_42")

    def test_fault_really_never_answers_and_detects_disconnect(self):
        with live.fault_listener(self.fixture.config) as (fault, url):
            self.assertIn(b"<caps>", urllib.request.urlopen(url + "/api?t=caps", timeout=1).read())
            # Pre-arm connection test gets a non-empty, well-formed feed (Prowlarr rejects empty).
            feed = urllib.request.urlopen(url + "/api?t=search", timeout=1).read()
            self.assertEqual(1, feed.count(b"<item>"))
            self.assertIn(b"magnet:?xt=urn:btih:", feed)
            fault.armed = True
            parsed = urllib.parse.urlsplit(url)
            conn = socket.create_connection((parsed.hostname, parsed.port))
            conn.sendall(f"GET {parsed.path}/api?t=search HTTP/1.1\r\nHost: rig\r\n\r\n".encode())
            conn.settimeout(.1)
            with self.assertRaises(socket.timeout):
                conn.recv(1)
            self.assertEqual(1, fault.snapshot()["active"])
            conn.close()
            until = time.monotonic() + 1
            while fault.snapshot()["active"] and time.monotonic() < until:
                time.sleep(.01)
            self.assertEqual(0, fault.snapshot()["active"])

    def test_history_only_can_never_pass_and_receipt_cannot_be_overwritten(self):
        with tempfile.TemporaryDirectory() as tmp:
            cfg = Path(tmp) / "config.json"
            cfg.write_text(json.dumps(self.fixture.config))
            evidence = Path(tmp) / "evidence.json"
            args = ["--config", str(cfg), "--output", str(evidence), "--history-only"]
            self.assertEqual(1, live.main(args))
            receipt = json.loads(evidence.read_text())
            self.assertFalse(receipt["accepted"])
            self.assertNotIn("rig-token", evidence.read_text())
            self.assertEqual(0o600, evidence.stat().st_mode & 0o777)
            with self.assertRaises(FileExistsError):
                live.main(args)

    def test_mimir_service_is_reached_through_owned_port_forward(self):
        port = self.fixture.server_port
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "kubectl.log"
            fake = Path(tmp) / "kubectl"
            # Real executable double: prints kubectl's readiness line for the fixture port
            # and stays alive until the harness terminates its process group.
            fake.write_text(f"#!{sys.executable}\nimport sys, time\n"
                            f"open({str(log)!r}, 'a').write(' '.join(sys.argv[1:]) + '\\n')\n"
                            f"print('Forwarding from 127.0.0.1:{port} -> 8080', flush=True)\n"
                            "time.sleep(60)\n")
            fake.chmod(0o755)
            config = dict(self.fixture.config)
            del config["mimir_url"]
            config["mimir_service"] = {"namespace": "monitoring", "service": "mimir", "port": 8080, "path": ""}
            report = {}
            with patch.dict(os.environ, {"PATH": f"{tmp}:{os.environ['PATH']}"}):
                live.history(config, report)
            self.assertEqual(1 / 12, report["playback"]["post"]["share"])
            args = log.read_text()
            self.assertIn("-n monitoring port-forward --address 127.0.0.1 svc/mimir :8080", args)
            for bad in ({"namespace": "monitoring", "service": "mimir", "port": "8080"},
                        {"namespace": "monitoring", "service": "mimir", "port": 8080, "path": "/x?y"}):
                with self.subTest(bad=bad), self.assertRaisesRegex(live.Failure, "invalid mimir_service"):
                    live.history(dict(config, mimir_service=bad), {})
        with self.assertRaisesRegex(live.Failure, "exactly one of mimir_url"):
            live.history(dict(self.fixture.config, mimir_service={"namespace": "m"}), {})

    def test_config_is_required_no_shared_fallback(self):
        with self.assertRaisesRegex(live.Failure, "isolated indexer rig"):
            live.configuration(None)

    def test_discovery_warmup_is_bounded(self):
        for bad in (10, 601):
            with self.subTest(bad=bad), self.assertRaisesRegex(live.Failure, "discovery_warmup_seconds"):
                live.search(dict(self.fixture.config, discovery_warmup_seconds=bad), {})
        self.assertEqual([], self.fixture.rows)

    def test_wrapper_with_config_runs_harness_not_launcher(self):
        wrapper = Path(__file__).resolve().parent / "p13-source-search-live.test.sh"
        with tempfile.TemporaryDirectory() as tmp:
            cfg = Path(tmp) / "config.json"
            cfg.write_text(json.dumps(self.fixture.config))
            out = Path(tmp) / "evidence.json"
            proc = subprocess.run([str(wrapper), "--history-only", "--output", str(out)], capture_output=True,
                                  text=True, timeout=60, env={**os.environ, "P13_CONFIG": str(cfg)})
            self.assertEqual(1, proc.returncode)
            self.assertIn("history-only is diagnostic", proc.stdout)
            self.assertFalse(json.loads(out.read_text())["accepted"])

    def test_redirect_rejected(self):
        with self.assertRaisesRegex(live.Failure, "redirect refused"):
            live.NoRedirect().redirect_request(None, None, 302, "Found", {}, "http://example.com")


if __name__ == "__main__":
    unittest.main()
