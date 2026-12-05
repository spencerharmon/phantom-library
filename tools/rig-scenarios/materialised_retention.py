"""Loss/recovery of important files through real PlaybackInfo, not repository-only proof.

Each loss removes only the real media fixture (gostream-side loss) and keeps the
plugin row. Three independent losses per kind:
  1. first access is plain PlaybackInfo: exactly ONE valid opener, no dead file
     alternative, row corrected; then unselected AutoOpen recovers.
  2. first access is AutoOpen WITH the previously advertised real MediaSourceId
     (core filters by it before AutoOpen): must re-materialise, not return the
     dead file or NoCompatibleStream.
  3. periodic reconcile (registered scheduled task): row corrected AND BaseItem
     rebuilt to a single opener; selected-ID AutoOpen recovers again.
"""
from pathlib import Path
import time
import urllib.request


def rows(p, where):
    return p.DB.query("SELECT COUNT(*) FROM materialised_state WHERE " + where)


def user_data(p, item):
    detail = p.api(f"/Users/{p.USER}/Items/{p.guid(item)}", user=True)
    assert p.guid(detail) == p.guid(item), (detail["Id"], item["Id"])  # stable item ID
    return detail["UserData"]


def single_opener(p, item, kind, label):
    info = p.api(f"/Items/{p.guid(item)}/PlaybackInfo")
    sources = info.get("MediaSources") or []
    # No dead file alternative beside the opener, in any order.
    assert len(sources) == 1, (label, sources)
    assert not any(s.get("Path") for s in sources), (label, sources)
    return p.source(info, opening=True, kind=kind)


def selected_autoopen(p, item, kind, selected):
    path = f"/Items/{p.guid(item)}/PlaybackInfo?AutoOpenLiveStream=true&MediaSourceId={selected}"
    info = p.api(path, {"AutoOpenLiveStream": True, "MediaSourceId": selected})
    src = p.source(info, kind=kind)  # exactly one, not RequiresOpening, probed (>=1 stream), gostream File
    assert src.get("OpenToken") in (None, ""), src
    assert Path(src["Path"]).is_file(), ("recovered path is not a live file", src)
    return src


def stream_selected(p, item, selected, label):
    # The source the client selected before the loss streams real bytes again.
    url = p.API + f"/Videos/{p.guid(item)}/stream.mkv?static=true&MediaSourceId={selected}"
    request = urllib.request.Request(url, headers={"X-Emby-Token": p.TOKEN, "Range": "bytes=0-4095"})
    with urllib.request.urlopen(request, timeout=20) as response:
        assert response.status in (200, 206), response.status
        data = response.read(4096)
    assert len(data) == 4096 and data[:4] == b"\x1a\x45\xdf\xa3", (label, len(data), data[:4])  # EBML/MKV
    (p.OUT / (label + ".bin")).write_bytes(data)
    print(f"STREAM {label} http={response.status} bytes={len(data)} source={selected}", flush=True)


def restored_selected_source(p, item, kind, selected):
    # After re-materialisation the previously advertised id is a real file again.
    for _ in range(30):
        info = p.api(f"/Items/{p.guid(item)}/PlaybackInfo?MediaSourceId={selected}", {"MediaSourceId": selected})
        sources = info.get("MediaSources") or []
        if len(sources) == 1 and not sources[0].get("RequiresOpening") and (sources[0].get("MediaStreams") or []):
            break
        time.sleep(1)
    src = p.source(info, kind=kind)
    assert src["Id"] == selected and Path(src["Path"]).is_file(), src
    return src


def run_reconcile(p):
    task = next(t for t in p.api("/ScheduledTasks") if t["Key"] == "PhantomLibrary.MaterialisedFiles")
    previous = task.get("LastExecutionResult")
    p.api("/ScheduledTasks/Running/" + task["Id"], post=True)
    for _ in range(60):
        current = next(t for t in p.api("/ScheduledTasks") if t["Id"] == task["Id"])
        result = current.get("LastExecutionResult")
        if current["State"] == "Idle" and result and result != previous:
            assert result["Status"] == "Completed", result
            return
        time.sleep(1)
    raise AssertionError("materialised-file reconcile did not finish")


def verify(p, item, kind, channel, folder, real, where):
    selected = real["Id"]
    # Isolate access recovery from favourite's fire-and-forget eager materialise;
    # otherwise that independent worker can repair the loss before our assertion.
    p.api("/Plugins/PhantomLibrary/User/Prefs",
          {"ProtectFavourites": True, "ShowPhantoms": True, "AllowEager": False}, user=True)
    p.api(f"/Users/{p.USER}/Items/{p.guid(item)}/UserData",
          {"PlaybackPositionTicks": 10000000, "Played": False, "IsFavorite": True}, user=True)
    before = user_data(p, item)

    def preserved():
        after = user_data(p, item)
        assert after["IsFavorite"] and after["PlaybackPositionTicks"] == before["PlaybackPositionTicks"], (before, after)

    # 1. Unselected: the first, non-AutoOpen response after loss is one opener.
    Path(real["Path"]).unlink()
    assert rows(p, where) == "1"
    single_opener(p, item, kind, "access-first-response")
    assert rows(p, where) == "0", "PlaybackInfo left a lying materialised_state row"
    recovered = p.playback(item, kind, auto=True)
    assert Path(recovered["Path"]).is_file()
    p.stream(item, "recovered-" + kind)
    assert rows(p, where) == "1"
    restored_selected_source(p, item, kind, selected)
    preserved()
    print("RETENTION_ACCESS_OK", kind, item["Id"], flush=True)

    # 2. Selected: the FIRST access after loss carries the old real MediaSourceId.
    current = restored_selected_source(p, item, kind, selected)
    Path(current["Path"]).unlink()
    assert rows(p, where) == "1"
    selected_autoopen(p, item, kind, selected)
    assert rows(p, where) == "1", "selected-source recovery did not restore materialised_state"
    restored = restored_selected_source(p, item, kind, selected)
    stream_selected(p, item, selected, "selected-recovered-" + kind)
    preserved()
    print("RETENTION_SELECTED_OK", kind, selected, flush=True)

    # 3. Periodic correction runs even with eviction disabled. Trigger the registered
    # scheduled task through Jellyfin (exactly the timer's production code path).
    Path(restored["Path"]).unlink()
    run_reconcile(p)
    assert rows(p, where) == "0"
    single_opener(p, item, kind, "reconciled-first-response")
    selected_autoopen(p, item, kind, selected)
    assert rows(p, where) == "1"
    restored_selected_source(p, item, kind, selected)
    stream_selected(p, item, selected, "reconciled-" + kind)
    preserved()
    print("RETENTION_PERIODIC_OK", kind, flush=True)
