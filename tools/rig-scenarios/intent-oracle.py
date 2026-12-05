#!/usr/bin/env python3
"""p0-intent-bounded-probing: controlled external Torrentio for the live intent rig.

Real HTTP the candidate's real TorrentioClient calls. Every rig title answers
with one high-confidence 1080p stream; every request is appended to a JSONL log
so the scenario can prove which titles the worker reached and in which order.
Not a worker, scheduler or DB writer.
"""
import hashlib
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

TITLES = {
    "tt99000001": "Phantom.Rig.Alpha.2024",
    "tt99000002": "Phantom.Rig.Bravo.2024",
    "tt99000003": "Phantom.Rig.Charlie.2024",
    # tmdb-mock maps every non-fixture movie id to tt9900000{id%10}.
    "tt99100001": "Phantom.Rig.Delta",
    "tt99100002": "Phantom.Rig.Echo",
}
LOG = os.environ["PHANTOM_RIG_ORACLE_LOG"]


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        status, body = 404, {"error": "unexpected oracle request", "path": self.path}
        if self.path == "/health":
            status, body = 200, {"ready": True}
        elif self.path.startswith("/stream/") and self.path.endswith(".json"):
            kind, ident = self.path[len("/stream/"):-len(".json")].split("/", 1)
            parts = ident.split(":")
            title = TITLES.get(parts[0])
            if title and kind in ("movie", "series"):
                if kind == "series" and len(parts) == 3:
                    title += f".S{int(parts[1]):02d}E{int(parts[2]):02d}"
                info_hash = hashlib.sha1(self.path.encode()).hexdigest()
                status, body = 200, {"streams": [{"name": "Torrentio 1080p", "infoHash": info_hash,
                                                  "title": title + ".1080p.WEB-DL.x264\n👤 100 💾 8 GB"}]}
                with open(LOG, "a") as log:
                    log.write(json.dumps({"path": self.path, "info_hash": info_hash}) + "\n")
        raw = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", int(os.environ["PHANTOM_RIG_ORACLE_PORT"])), Handler).serve_forever()
