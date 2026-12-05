#!/usr/bin/env python3
"""p0-intent-bounded-probing: live rig, REAL PostgreSQL + loaded candidate DLL.

Flows are the real REST surfaces: discovery scheduled task, channel browse,
search-sync, details/source refresh (dormant movie open), series folder open
(dormant series open), plugin configuration (policy change). The worker is the
REAL hosted AvailabilityProbeWorker driven one awaited TickAsync at a time by
the test-only loopback control (no replacement worker, probe or DB).
"""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys

spec = importlib.util.spec_from_file_location("playback_scenarios", Path(__file__).with_name("playback-scenarios.py"))
rig = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rig)

DORMANT = 2147483647
ALPHA, BRAVO, CHARLIE = 99000001, 99000002, 99000003
DELTA, ECHO = 99100001, 99100002
PLUGIN_ID = "9e7a1f4c-2b5d-4e8f-9a3b-7c1d2e5f6a8b"


def rows(where):
    return json.loads(rig.DB.query("SELECT COALESCE(json_agg(a ORDER BY type,tmdb_id,season,episode),'[]') FROM "
                                   "(SELECT tmdb_id,type,season,episode,status,checked_at,next_check_at,priority,"
                                   "probe_generation,probe_policy_hash,lease_owner FROM availability_items WHERE " + where + ") a;"))


def one(tmdb, kind, season=-1, episode=-1):
    found = rows(f"tmdb_id={tmdb} AND type='{kind}' AND season={season} AND episode={episode}")
    assert len(found) == 1, (tmdb, kind, season, episode, found)
    return found[0]


def counts(label):
    result = {}
    for kind in ("movie", "episode"):
        line = rig.DB.query(f"""SELECT COUNT(*),
            SUM(CASE WHEN next_check_at>={DORMANT} THEN 1 ELSE 0 END),
            SUM(CASE WHEN next_check_at<{DORMANT} THEN 1 ELSE 0 END),
            SUM(CASE WHEN next_check_at<{DORMANT} AND checked_at IS NULL AND priority<100 THEN 1 ELSE 0 END),
            SUM(CASE WHEN priority>=100 THEN 1 ELSE 0 END)
            FROM availability_items WHERE type='{kind}';""")
        total, dormant, eligible, outstanding, user = [int(x or 0) for x in line.split("|")]
        result[kind] = dict(total=total, dormant=dormant, eligible=eligible, outstanding_background=outstanding, user=user)
    print(f"COUNTS {label} {json.dumps(result, sort_keys=True)}", flush=True)
    return result


def channel(name):
    return next(x["Id"] for x in rig.api("/Channels")["Items"] if x["Name"] == name)


def browse(channel_id, user, folder=None):
    path = f"/Channels/{channel_id}/Items?Fields={rig.FIELDS}&Limit=200&UserId={user}"
    return rig.items(path + ("&FolderId=" + folder if folder else ""))


def tmdb_ids(items):
    return {x.get("ProviderIds", {}).get("Tmdb") for x in items}


def tick():
    result = rig.api("/Rig/Availability/Tick", post=True)
    print("TICK", result, flush=True)
    return result


def main():
    backend = rig.DB.assert_backend()
    assert backend["backend"] == "postgres", backend
    user = next(u["Id"] for u in rig.api("/Users") if u["Name"] == "a")
    policy = rig.api("/Rig/Availability/Policy")
    assert policy["Enabled"] is False and policy["Ticks"] == 0, policy
    config_path = f"/Plugins/{PLUGIN_ID}/Configuration"
    config = rig.api(config_path)
    budget = config["AvailabilityBackgroundBudgetPerType"]
    open_n = config["AvailabilitySeriesOpenEpisodes"]
    assert budget == 1 and open_n == 3, (budget, open_n)
    # Completion order of REAL worker writes (observer only; never alters NEW/OLD).
    rig.DB.execute("""
        CREATE TABLE rig_intent_completions (seq BIGSERIAL PRIMARY KEY, tmdb_id INT, type TEXT, season INT, episode INT, priority INT, status TEXT);
        CREATE FUNCTION rig_intent_observe() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF NEW.checked_at IS DISTINCT FROM OLD.checked_at AND NEW.checked_at IS NOT NULL THEN
            INSERT INTO rig_intent_completions(tmdb_id,type,season,episode,priority,status)
            VALUES (NEW.tmdb_id,NEW.type,NEW.season,NEW.episode,OLD.priority,NEW.status);
          END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER rig_intent_observer AFTER UPDATE ON availability_items
        FOR EACH ROW EXECUTE FUNCTION rig_intent_observe();
    """)

    # ---- 1. Real discovery producer under budget 1/type --------------------
    rig.discovery("movie")
    before = counts("after-discovery")
    movies = rows("type='movie'")
    assert {r["tmdb_id"] for r in movies} == {ALPHA, BRAVO, CHARLIE}, movies
    admitted = [r for r in movies if r["next_check_at"] < DORMANT]
    dormant = [r for r in movies if r["next_check_at"] >= DORMANT]
    assert len(admitted) == budget and admitted[0]["priority"] == 1 and admitted[0]["checked_at"] is None, movies
    assert len(dormant) == 3 - budget and all(r["priority"] == 0 and r["checked_at"] is None for r in dormant), movies
    assert before["movie"]["outstanding_background"] == budget, before
    assert int(rig.DB.query(f"SELECT COUNT(*) FROM series_expansion_state WHERE series_tmdb_id IN ({DELTA},{ECHO});")) == 2
    assert rows("type='episode'") == [], "episodes must not exist before expansion"
    first = admitted[0]["tmdb_id"]
    # Bravo also has a real gostream file (external visibility); open a purely
    # phantom dormant title so visibility recovery is attributable to probing.
    opened_movie = next(r["tmdb_id"] for r in dormant if r["tmdb_id"] != BRAVO)
    print(f"DISCOVERY budget={budget}: admitted movie {first}, dormant {[r['tmdb_id'] for r in dormant]}", flush=True)
    # Rediscovery (catalogue growth/re-sighting without interest) admits nothing.
    rig.discovery("movie")
    assert counts("after-rediscovery")["movie"] == before["movie"], "re-sighting grew the eligible backlog"
    print("REDISCOVERY eligible unchanged (budget full)", flush=True)

    # ---- 2. Unprobed/dormant titles: not browse-listed, still searchable ----
    movies_ch, shows_ch = channel("Phantom Movies"), channel("Phantom Shows")
    assert str(opened_movie) not in tmdb_ids(browse(movies_ch, user))
    # Search keys off the catalogue (tmdb_metadata), never availability: the
    # loaded channels' search-sync emission still lists every dormant/unexpanded
    # title, and the details/source view (REST) still resolves them.
    sync = rig.api("/Rig/Availability/SearchSync")
    assert {f"movie_{ALPHA}", f"movie_{BRAVO}", f"movie_{CHARLIE}"} <= set(sync["Movies"]), sync
    assert {f"series_{DELTA}", f"series_{ECHO}"} <= set(sync["Series"]), sync
    details = rig.api(f"/Plugins/PhantomLibrary/Items/movie_{opened_movie}/Sources")
    assert details is not None and one(opened_movie, "movie")["priority"] == 0, details  # passive view: no promotion
    episode_details = rig.api(f"/Plugins/PhantomLibrary/Items/episode_{ECHO}_s01e01/Sources")
    assert episode_details is not None, "unexpanded series episode not resolvable"
    print(f"SEARCHABLE dormant movie {opened_movie} via channel search-sync emission + REST details view; unexpanded series episode details resolve; passive view does not promote", flush=True)

    # ---- 3. Background phase (real worker, no user): budget-bounded ---------
    visible_series = None
    for _ in range(8):
        tick()
        avail = rows("type='episode' AND status='available'")
        if avail:
            visible_series = avail[0]["tmdb_id"]
            break
    assert visible_series in (DELTA, ECHO), "background never produced a playable series"
    other_series = ECHO if visible_series == DELTA else DELTA
    series_rows = rows(f"type='episode' AND tmdb_id={visible_series}")
    assert len(series_rows) == 8, series_rows
    assert sum(1 for r in series_rows if r["next_check_at"] < DORMANT) == 1, series_rows  # one representative
    assert counts("after-background")["episode"]["outstanding_background"] <= budget
    print(f"BACKGROUND series {visible_series}: representative probed available, other 7 episodes dormant; outstanding <= budget", flush=True)
    # A second producer wave (favourite recommendations) re-fills the movie budget.
    rig.api(f"/Plugins/PhantomLibrary/Recommendations/Ingest?tmdbId={ALPHA}&type=movie", post=True)
    background_due = rows(f"type='movie' AND priority=1 AND checked_at IS NULL AND next_check_at<{DORMANT}")
    assert len(background_due) == budget, background_due
    background_movie = background_due[0]["tmdb_id"]
    print(f"PRODUCER recommendations admitted background movie {background_movie} (budget {budget}); rest dormant", flush=True)

    # ---- 4. User opens a dormant movie (details/source refresh) -------------
    rig.api(f"/Plugins/PhantomLibrary/Items/movie_{opened_movie}/Sources?refresh=true")
    m = one(opened_movie, "movie")
    assert m["priority"] == 100 and m["next_check_at"] < DORMANT and m["checked_at"] is None, m
    print(f"MOVIE_OPEN {opened_movie}: dormant -> user priority, due now", flush=True)

    # ---- 5. User opens the series (real channel series-folder browse) -------
    listed = browse(shows_ch, user)
    series_item = next(x for x in listed if x.get("ProviderIds", {}).get("Tmdb") == str(visible_series))
    browse(shows_ch, user, series_item["Id"])
    promoted = rows(f"type='episode' AND tmdb_id={visible_series} AND priority=100")
    assert len(promoted) == open_n, promoted
    newly_due = [r for r in promoted if r["checked_at"] is None]
    assert len(newly_due) == open_n - 1 and all(r["next_check_at"] < DORMANT for r in newly_due), promoted
    assert sum(1 for r in rows(f"type='episode' AND tmdb_id={visible_series}") if r["next_check_at"] >= DORMANT) == 8 - open_n
    # A userless (core refresh) enumeration of another series is NOT intent.
    print(f"SERIES_OPEN {visible_series}: {open_n} episodes promoted (fresh one keeps TTL), {8 - open_n} stay dormant", flush=True)

    # ---- 6. Real worker: admission + completion ahead of background --------
    for _ in range(8):
        tick()
        left = rows(f"priority=100 AND checked_at IS NULL")
        if not left and one(background_movie, "movie")["checked_at"] is not None:
            break
    completions = json.loads(rig.DB.query("SELECT COALESCE(json_agg(c ORDER BY seq),'[]') FROM rig_intent_completions c;"))
    (rig.OUT / "intent-completions.json").write_text(json.dumps(completions, indent=2))
    assert rows("priority=100 AND checked_at IS NULL") == [], "user rows not completed"
    assert one(opened_movie, "movie")["status"] == "available"
    assert all(r["status"] == "available" for r in rows(f"type='episode' AND tmdb_id={visible_series} AND priority=100"))
    cut = max(i for i, c in enumerate(completions) if c["tmdb_id"] == visible_series and c["season"] == 1 and c["episode"] == 1)

    def pos(pred):
        return [i for i, c in enumerate(completions) if i > cut and pred(c)]
    user_movie = pos(lambda c: c["type"] == "movie" and c["tmdb_id"] == opened_movie)
    bg_movie = pos(lambda c: c["type"] == "movie" and c["priority"] < 100)
    user_eps = pos(lambda c: c["type"] == "episode" and c["priority"] == 100)
    bg_eps = pos(lambda c: c["type"] == "episode" and c["priority"] < 100)
    assert len(user_movie) == 1 and bg_movie and user_movie[0] < min(bg_movie), completions
    assert len(user_eps) == open_n - 1 and (not bg_eps or max(user_eps) < min(bg_eps)), completions
    oracle = [json.loads(line) for line in Path(os.environ["PHANTOM_RIG_ORACLE_LOG"]).read_text().splitlines()]
    (rig.OUT / "intent-oracle-requests.json").write_text(json.dumps(oracle, indent=2))
    print(f"ADMISSION completions={[(c['type'], c['tmdb_id'], c['season'], c['episode'], c['priority']) for c in completions]}; "
          f"opened movie + {open_n - 1} opened episodes completed before background movie {background_movie}/episodes", flush=True)

    # ---- Visibility recovery through REST browse ----------------------------
    assert str(opened_movie) in tmdb_ids(browse(movies_ch, user)), "opened movie not restored to browse"
    season = next(x for x in browse(shows_ch, user, series_item["Id"]) if x["Name"] == "Season 1")
    episodes = browse(shows_ch, user, season["Id"])
    assert {1, 2, 3} <= {e.get("IndexNumber") for e in episodes if e["Type"] == "Episode"}, episodes
    print(f"VISIBILITY movie {opened_movie} listed via REST browse; series {visible_series} S1 E1-E3 reachable", flush=True)
    after_admission = counts("after-admission")

    # ---- 7. Policy change through REST config: bounded, dormant untouched ---
    dormant_before = {(r["tmdb_id"], r["type"], r["season"], r["episode"]): r for r in rows(f"next_check_at>={DORMANT}")}
    eligible_before = rows(f"next_check_at<{DORMANT}")
    old_hash = rig.api("/Rig/Availability/Policy")["Hash"]
    config = rig.api(config_path)
    config["MinSeeders"] = int(config["MinSeeders"]) + 1
    rig.api(config_path, config)
    new_hash = rig.api("/Rig/Availability/Policy")["Hash"]
    assert new_hash != old_hash
    tick()
    dormant_after = {(r["tmdb_id"], r["type"], r["season"], r["episode"]): r for r in rows(f"next_check_at>={DORMANT}")}
    assert dormant_after.keys() == dormant_before.keys(), "policy change altered the dormant set"
    assert all(dormant_after[k]["probe_generation"] == v["probe_generation"] for k, v in dormant_before.items()), "dormant row re-probed"
    stale = rows(f"next_check_at<{DORMANT} AND probe_policy_hash IS DISTINCT FROM '{new_hash}' AND checked_at IS NOT NULL")
    now = int(rig.DB.query("SELECT extract(epoch FROM now())::bigint;"))
    assert all(r["next_check_at"] <= now for r in stale), ("stale-policy eligible row not invalidated", stale)
    invalidated = len([r for r in eligible_before if r["checked_at"] is not None])
    print(f"POLICY {old_hash[:12]}->{new_hash[:12]}: invalidated<= {invalidated} eligible checked rows; dormant {len(dormant_before)} untouched", flush=True)
    final = counts("after-policy-change")
    (rig.OUT / "intent-counts.json").write_text(json.dumps({"after_discovery": before, "after_admission": after_admission,
                                                            "after_policy_change": final}, indent=2))
    receipt = rig.DB.assert_backend()
    receipt.update(scenario="intent", result="passed")
    (rig.OUT / "result.json").write_text(json.dumps(receipt, indent=2))


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        print(error.stderr, file=sys.stderr)
        raise
