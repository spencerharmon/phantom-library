#!/usr/bin/env python3
"""Important-items QA (integration scenario 52): favourites, in-progress and materialised items.

Phantom items users care about have been "falling off the map": when Jellyfin deletes a
channel BaseItem it detaches that item's user data (favourite, resume point) onto its
PLACEHOLDER item, and nothing re-attaches it when the item is re-created. This job finds
every such item and proves each one is still usable, every run:

  favourite / in_progress (from Jellyfin's UserData, read-only):
    attached      - user data points at a live item; GET /Users/{u}/Items/{id} must be 200
    detached      - user data sits on the PLACEHOLDER item (the item was deleted)
                    -> resolve the live item from the user-data key; with QA_HEAL=1 re-create it
                       (browse its series/season) and re-favourite it through the API
    unresolvable  - key is not a Phantom channel key (reported, never guessed)
  materialised (from Phantom's materialised_state, read-only):
    item exists; POST PlaybackInfo must return the materialised FILE source (a source that
    RequiresOpening means the gostream file is gone and play would re-materialise:
    state=file_missing); then 1 MiB reads at the START and the MIDDLE of that source must
    complete (state=stream_failed otherwise). The MIDDLE read is opt-in (QA_MIDDLE_READ=1): it
    plants a gostream resume anchor that breaks the user's next play from the start.

Read-only on both databases; the only writes are Jellyfin API calls when QA_HEAL=1.
Results: JSON report on stdout (every failing item named), Prometheus metrics pushed to
PHANTOM_PUSHGATEWAY_URL (phantom_important_qa_*), exit 1 only if the job could not run.

Env: JELLYFIN_TARGETS ("name=http://host:8096,..."; first target is used for healing),
JELLYFIN_TOKEN (admin API key), JELLYFIN_DB_DSN / PHANTOM_DB_DSN (libpq DSNs, read-only use),
QA_HEAL (0|1), QA_MIDDLE_READ (0|1, default 0 — see check_materialised), QA_STREAM_TIMEOUT_S (60),
QA_READ_BYTES (1048576), PHANTOM_PUSHGATEWAY_URL,
QA_PUSH_JOB (phantom-important-qa). `--selftest` checks key resolution/id derivation offline.
"""
import hashlib
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request
import uuid

MOVIES_CHANNEL = "Phantom Movies"
SHOWS_CHANNEL = "Phantom Shows"
TYPES = {
    "movie": ("MediaBrowser.Controller.Entities.Movies.Movie", MOVIES_CHANNEL),
    "series": ("MediaBrowser.Controller.Entities.TV.Series", SHOWS_CHANNEL),
    "season": ("MediaBrowser.Controller.Entities.TV.Season", SHOWS_CHANNEL),
    "episode": ("MediaBrowser.Controller.Entities.TV.Episode", SHOWS_CHANNEL),
}
GUID = r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"


def log(msg):
    print(f"[important-qa] {msg}", file=sys.stderr, flush=True)


# ---------------------------------------------------------------- id derivation
def channel_key(kind, tmdb, season=None, episode=None):
    if kind == "movie":
        return f"movie_{tmdb}"
    if kind == "series":
        return f"series_{tmdb}"
    if kind == "season":
        return f"season_{tmdb}_s{season:02d}"
    return f"episode_{tmdb}_s{season:02d}e{episode:02d}"


def item_id(kind, key):
    """Jellyfin's deterministic channel item id: MD5(UTF-16LE(type + externalId + channel + "16"))
    as a .NET Guid (case-sensitive keys: EnableCaseSensitiveItemIds is on)."""
    type_name, channel = TYPES[kind]
    digest = hashlib.md5((type_name + key + channel + "16").encode("utf-16-le")).digest()
    return uuid.UUID(bytes_le=digest).hex


def resolve_key(key, series_by_id):
    """Map a user-data key to (kind, tmdb, season, episode) or None. series_by_id: series item
    id (hex) -> tmdb, for keys built from a series' item id."""
    m = re.fullmatch(r"movie_(\d+)", key)
    if m:
        return ("movie", int(m.group(1)), None, None)
    m = re.fullmatch(r"series_(\d+)", key)
    if m:
        # Jellyfin derives season/episode user-data keys from the series key + "%03d" season
        # (+ "%03d" episode), e.g. series_296756001004 = series 296756, S01E04.
        digits = m.group(1)
        known = set(series_by_id.values())
        if int(digits) in known or not known:
            return ("series", int(digits), None, None)
        if len(digits) > 6 and int(digits[:-6]) in known:
            return ("episode", int(digits[:-6]), int(digits[-6:-3]), int(digits[-3:]))
        if len(digits) > 3 and int(digits[:-3]) in known:
            return ("season", int(digits[:-3]), int(digits[-3:]), None)
        return None
    m = re.fullmatch(r"season_(\d+)_s(\d+)", key)
    if m:
        return ("season", int(m.group(1)), int(m.group(2)), None)
    m = re.fullmatch(r"episode_(\d+)_s(\d+)e(\d+)", key)
    if m:
        return ("episode", int(m.group(1)), int(m.group(2)), int(m.group(3)))
    m = re.fullmatch(rf"({GUID})(\d{{3}})?(\d{{3}})?", key)
    if m:
        sid = m.group(1).replace("-", "")
        if sid in series_by_id:
            tmdb = series_by_id[sid]
            if m.group(3):
                return ("episode", tmdb, int(m.group(2)), int(m.group(3)))
            if m.group(2):
                return ("season", tmdb, int(m.group(2)), None)
            return ("series", tmdb, None, None)
    return None


# ---------------------------------------------------------------- jellyfin api
class Jellyfin:
    def __init__(self, base, token):
        self.base, self.token = base.rstrip("/"), token
        self.last_error = None

    def call(self, method, path, body=None, headers=None, timeout=60, raw=False, limit=None):
        req = urllib.request.Request(self.base + path, method=method,
                                     data=None if body is None else json.dumps(body).encode(),
                                     headers={"X-Emby-Token": self.token, "Content-Type": "application/json",
                                              **(headers or {})})
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                data = r.read(limit) if limit else r.read()
                return r.status, (data if raw else (json.loads(data) if data else None))
        except urllib.error.HTTPError as e:
            return e.code, None
        except (urllib.error.URLError, OSError, ValueError) as e:
            # A reset/timeout mid-request is a QA finding (e.g. a stream dying), never a crash.
            self.last_error = f"{type(e).__name__}: {e}"
            return 0, None

    def item(self, user, iid):
        return self.call("GET", f"/Users/{user}/Items/{iid}")

    def read_range(self, iid, source_id, start, length, timeout):
        t0 = time.time()
        st, data = self.call("GET", f"/Videos/{iid}/stream?static=true&MediaSourceId={source_id}", raw=True, timeout=timeout,
                             headers={"Range": f"bytes={start}-{start + length - 1}"}, limit=length)
        return st, (len(data) if data else 0), time.time() - t0


# ---------------------------------------------------------------- checks
def check_user_items(jf, jdb, pdb, heal):
    """Favourites and in-progress items, attached or detached."""
    with pdb.cursor() as c:
        c.execute("select tmdb_id from tmdb_metadata where type='series'")
        series_by_id = {item_id("series", channel_key("series", t)): t for (t,) in c.fetchall()}
    with jdb.cursor() as c:
        c.execute('''select ud."UserId"::text, ud."CustomDataKey", ud."IsFavorite",
                            coalesce(ud."PlaybackPositionTicks",0), b."Type", replace(b."Id"::text,'-',''), b."Name"
                       from "UserData" ud join "BaseItems" b on b."Id" = ud."ItemId"
                      where ud."IsFavorite" or coalesce(ud."PlaybackPositionTicks",0) > 0''')
        rows = c.fetchall()
    results = []
    for user, key, fav, ticks, btype, bid, name in rows:
        kind_label = "favorite" if fav else "in_progress"
        rec = {"kind": kind_label, "user": user, "key": key}
        if btype != "PLACEHOLDER":
            st, _ = jf.item(user.replace("-", ""), bid)
            rec.update(item=name, id=bid, state="ok" if st == 200 else "missing", http=st)
            results.append(rec)
            continue
        target = resolve_key(key, series_by_id)
        if target is None:
            rec.update(state="unresolvable")
            results.append(rec)
            continue
        kind, tmdb, s, e = target
        iid = item_id(kind, channel_key(kind, tmdb, s, e))
        uhex = user.replace("-", "")
        rec.update(id=iid, target=channel_key(kind, tmdb, s, e))
        st, body = jf.item(uhex, iid)
        if st == 404 and heal and kind in ("season", "episode"):
            # Seasons/episodes are only (re)created when their parent is browsed.
            jf.call("GET", f"/Users/{uhex}/Items?ParentId={item_id('series', channel_key('series', tmdb))}")
            if kind == "episode":
                jf.call("GET", f"/Users/{uhex}/Items?ParentId={item_id('season', channel_key('season', tmdb, s))}")
            st, body = jf.item(uhex, iid)
        if st != 200:
            rec.update(state="detached", http=st)
            results.append(rec)
            continue
        live = (body or {}).get("UserData") or {}
        rec["item"] = (body or {}).get("Name")
        # The detached PLACEHOLDER row stays behind after a re-attach; it is resolved once the
        # live item carries the same intent (favourite / a resume point).
        if (fav and live.get("IsFavorite")) or (not fav and (live.get("PlaybackPositionTicks") or 0) > 0):
            rec["state"] = "reattached"
        elif heal and fav:
            hst, _ = jf.call("POST", f"/UserFavoriteItems/{iid}?userId={uhex}")
            rec.update(state="healed" if hst == 200 else "detached", http=hst)
        elif heal:
            hst, _ = jf.call("POST", f"/UserItems/{iid}/UserData?userId={uhex}", body={"PlaybackPositionTicks": ticks})
            rec.update(state="healed" if hst == 200 else "detached", http=hst)
        else:
            rec["state"] = "detached"
        results.append(rec)
    return results


def check_materialised(jf, pdb, user, timeout, nbytes):
    with pdb.cursor() as c:
        c.execute("select tmdb_id, type, season, episode from materialised_state")
        rows = c.fetchall()
    results = []
    for tmdb, typ, s, e in rows:
        kind = "movie" if typ == "movie" else "episode"
        key = channel_key(kind, tmdb, s, e)
        iid = item_id(kind, key)
        rec = {"kind": "materialised", "target": key, "id": iid}
        st, body = jf.item(user, iid)
        if st != 200:
            rec.update(state="missing", http=st)
            results.append(rec)
            continue
        rec["item"] = body.get("Name")
        if body.get("SeriesName"):
            rec["item"] = f'{body["SeriesName"]} S{s:02d}E{e:02d}'
        st, pi = jf.call("POST", f"/Items/{iid}/PlaybackInfo?userId={user}", body={}, timeout=timeout)
        sources = (pi or {}).get("MediaSources") or []
        if st != 200 or not sources:
            rec.update(state="play_failed", http=st)
            results.append(rec)
            continue
        src = sources[0]
        rec["source"] = src.get("Path")
        if src.get("RequiresOpening") or src.get("IsRemote") and not src.get("Path"):
            rec["state"] = "file_missing"
            results.append(rec)
            continue
        size = src.get("Size") or 0
        reads = {}
        # QA_MIDDLE_READ=1 also reads the middle of the file. Default OFF: gostream persists the
        # furthest read offset per file as its resume anchor (monotonic playback_states.last_seek_off),
        # so a probe read at 50% made the user's next play pre-fetch from the middle while the player
        # read from 0 (Yojimbo EIO, 2026-12-05). Re-enable once gostream ignores probe reads.
        positions = [("start", 0)]
        if os.environ.get("QA_MIDDLE_READ", "0") == "1":
            positions.append(("middle", max(0, size // 2)))
        for label, start in positions:
            jf.last_error = None
            rst, got, secs = jf.read_range(iid, src.get("Id", ""), start, nbytes, timeout)
            reads[label] = {"http": rst, "bytes": got, "seconds": round(secs, 2)}
            if jf.last_error:
                reads[label]["error"] = jf.last_error
        rec["reads"] = reads
        ok = all(r["http"] in (200, 206) and r["bytes"] >= nbytes for r in reads.values())
        rec["state"] = "ok" if ok else "stream_failed"
        results.append(rec)
    return results


# ---------------------------------------------------------------- reporting
def exposition(results, run_ts, duration):
    from collections import Counter
    c = Counter((r["target_name"], r["kind"], r["state"]) for r in results)
    lines = ["# HELP phantom_important_qa_items Important items by QA target, kind and state.",
             "# TYPE phantom_important_qa_items gauge"]
    for (tgt, kind, state), n in sorted(c.items()):
        lines.append(f'phantom_important_qa_items{{target="{tgt}",kind="{kind}",state="{state}"}} {n}')
    reads = [rd["seconds"] for r in results for rd in r.get("reads", {}).values() if rd["bytes"]]
    lines += ["# HELP phantom_important_qa_read_seconds_max Slowest successful 1 MiB stream read.",
              "# TYPE phantom_important_qa_read_seconds_max gauge",
              f"phantom_important_qa_read_seconds_max {max(reads) if reads else 0}",
              "# HELP phantom_important_qa_last_run_timestamp_seconds Unix time the QA run finished.",
              "# TYPE phantom_important_qa_last_run_timestamp_seconds gauge",
              f"phantom_important_qa_last_run_timestamp_seconds {run_ts}",
              "# HELP phantom_important_qa_run_duration_seconds Wall time of the QA run.",
              "# TYPE phantom_important_qa_run_duration_seconds gauge",
              f"phantom_important_qa_run_duration_seconds {duration}"]
    return "\n".join(lines) + "\n"


def selftest():
    assert channel_key("episode", 82452, 1, 2) == "episode_82452_s01e02"
    # Verified live: tmdb 5854 "Family Plot" -> 0903165df23fc50a294a540d4b760c68; season_105_s01 -> 6b14bddf...
    assert item_id("movie", "movie_5854") == "0903165df23fc50a294a540d4b760c68"
    assert item_id("season", "season_105_s01") == "6b14bddf23d2890c1053ea63caa7426b"
    sid = item_id("series", "series_105")
    sg = str(uuid.UUID(sid))
    sb = {sid: 105}
    assert resolve_key("series_105", sb) == ("series", 105, None, None)
    assert resolve_key("series_105001", sb) == ("season", 105, 1, None)
    assert resolve_key("series_105001004", sb) == ("episode", 105, 1, 4)
    assert resolve_key("series_999001004", sb) is None
    assert resolve_key("episode_2085_s01e01", sb) == ("episode", 2085, 1, 1)
    assert resolve_key("season_105_s01", sb) == ("season", 105, 1, None)
    assert resolve_key(sg, sb) == ("series", 105, None, None)
    assert resolve_key(sg + "001", sb) == ("season", 105, 1, None)
    assert resolve_key(sg + "001004", sb) == ("episode", 105, 1, 4)
    assert resolve_key("tt0098904", sb) is None and resolve_key("123-unknown", sb) is None
    assert resolve_key(str(uuid.uuid4()), sb) is None
    body = exposition([{"target_name": "green", "kind": "favorite", "state": "detached"},
                       {"target_name": "green", "kind": "materialised", "state": "ok",
                        "reads": {"start": {"seconds": 1.5, "bytes": 10}}}], 1, 2)
    assert 'phantom_important_qa_items{target="green",kind="favorite",state="detached"} 1' in body
    assert "phantom_important_qa_read_seconds_max 1.5" in body
    print("selftest ok")


def main():
    if "--selftest" in sys.argv:
        selftest()
        return 0
    import psycopg

    targets = [t.split("=", 1) for t in os.environ["JELLYFIN_TARGETS"].split(",") if "=" in t]
    token = os.environ["JELLYFIN_TOKEN"]
    heal = os.environ.get("QA_HEAL", "0") == "1"
    timeout = int(os.environ.get("QA_STREAM_TIMEOUT_S", "60"))
    nbytes = int(os.environ.get("QA_READ_BYTES", str(1 << 20)))
    start = time.time()
    results = []
    with psycopg.connect(os.environ["JELLYFIN_DB_DSN"]) as jdb, psycopg.connect(os.environ["PHANTOM_DB_DSN"]) as pdb:
        jdb.read_only = pdb.read_only = True
        with jdb.cursor() as c:
            c.execute('select replace("Id"::text,\'-\',\'\') from "Users" order by "Username" limit 1')
            probe_user = c.fetchone()[0]
        for n, (name, url) in enumerate(targets):
            jf = Jellyfin(url, token)
            st = 0
            for _attempt in range(5):
                st, _ = jf.call("GET", "/System/Info/Public", timeout=30)
                if st == 200:
                    break
                time.sleep(10)
            if st != 200:
                log(f"target {name} unreachable (HTTP {st}); skipped")
                continue
            batch = check_user_items(jf, jdb, pdb, heal and n == 0)
            batch += check_materialised(jf, pdb, probe_user, timeout, nbytes)
            for r in batch:
                r["target_name"] = name
                if r["state"] not in ("ok", "healed", "reattached"):
                    log(f"{name}: {r['kind']} {r.get('item') or r.get('target') or r['key']} -> {r['state']}")
            results += batch
    if not results:
        log("nothing measured (no reachable target)")
        return 1
    duration = time.time() - start
    print(json.dumps({"results": results}, indent=1, default=str))
    url = os.environ.get("PHANTOM_PUSHGATEWAY_URL")
    if url:
        req = urllib.request.Request(url.rstrip("/") + "/metrics/job/" + os.environ.get("QA_PUSH_JOB", "phantom-important-qa"),
                                     data=exposition(results, time.time(), duration).encode(), method="PUT",
                                     headers={"Content-Type": "text/plain; version=0.0.4"})
        urllib.request.urlopen(req, timeout=30).read()
        log("pushed metrics")
    return 0


if __name__ == "__main__":
    sys.exit(main())
