"""Loss/recovery of important files through real PlaybackInfo, not repository-only proof."""
from pathlib import Path
import time


def verify(p, item, kind, channel, folder, real, where):
    # Isolate access recovery from favourite's fire-and-forget eager materialise;
    # otherwise that independent worker can repair the loss before our assertion.
    p.api("/Plugins/PhantomLibrary/User/Prefs",
          {"ProtectFavourites": True, "ShowPhantoms": True, "AllowEager": False}, user=True)
    p.api(f"/Users/{p.USER}/Items/{p.guid(item)}/UserData",
          {"PlaybackPositionTicks": 10000000, "Played": False, "IsFavorite": True}, user=True)
    before = p.api(f"/Users/{p.USER}/Items/{p.guid(item)}", user=True)["UserData"]
    # A gostream loss is independent of the plugin DB: remove only the real fixture.
    Path(real["Path"]).unlink()
    assert p.DB.query("SELECT COUNT(*) FROM materialised_state WHERE " + where) == "1"
    p.api(f"/Items/{p.guid(item)}/PlaybackInfo")
    assert p.DB.query("SELECT COUNT(*) FROM materialised_state WHERE " + where) == "0", "PlaybackInfo left a lying materialised_state row"
    recovered = p.playback(item, kind, auto=True)
    assert Path(recovered["Path"]).is_file()
    p.stream(item, "recovered-" + kind)
    assert p.DB.query("SELECT COUNT(*) FROM materialised_state WHERE " + where) == "1"
    after = p.api(f"/Users/{p.USER}/Items/{p.guid(item)}", user=True)["UserData"]
    assert after["IsFavorite"] and after["PlaybackPositionTicks"] == before["PlaybackPositionTicks"], (before, after)
    print("RETENTION_ACCESS_OK", kind, item["Id"], flush=True)
    # Periodic correction runs even with eviction disabled. Trigger the registered
    # scheduled task through Jellyfin (exactly the timer's production code path).
    Path(recovered["Path"]).unlink()
    task = next(t for t in p.api("/ScheduledTasks") if t["Key"] == "PhantomLibrary.MaterialisedFiles")
    previous = task.get("LastExecutionResult")
    p.api("/ScheduledTasks/Running/" + task["Id"], post=True)
    for _ in range(60):
        current = next(t for t in p.api("/ScheduledTasks") if t["Id"] == task["Id"])
        result = current.get("LastExecutionResult")
        if current["State"] == "Idle" and result and result != previous:
            assert result["Status"] == "Completed", result
            break
        time.sleep(1)
    else:
        raise AssertionError("materialised-file reconcile did not finish")
    assert p.DB.query("SELECT COUNT(*) FROM materialised_state WHERE " + where) == "0"
    p.playback(item, kind, auto=True)
    p.stream(item, "reconciled-" + kind)
    after = p.api(f"/Users/{p.USER}/Items/{p.guid(item)}", user=True)["UserData"]
    assert after["IsFavorite"] and after["PlaybackPositionTicks"] == before["PlaybackPositionTicks"]
    print("RETENTION_PERIODIC_OK", kind, flush=True)
