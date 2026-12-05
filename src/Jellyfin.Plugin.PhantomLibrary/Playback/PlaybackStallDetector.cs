using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.PhantomLibrary.Configuration;

namespace Jellyfin.Plugin.PhantomLibrary.Playback;

/// <summary>One event per sustained unhealthy interval; recovery re-arms it. Unknown,
/// paused, complete, stale or discontinuous observations never accumulate a window.</summary>
public sealed class PlaybackStallDetector
{
    private sealed record Observation(DateTimeOffset Last, DateTimeOffset Since, bool Reported);
    private readonly Dictionary<string, Observation> _observations = new();
    private readonly object _gate = new();

    public (bool Stalled, bool NewStall) Observe(string key, PlayerStatsResponse stats, double? bitrate, PluginConfiguration cfg, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var expired in _observations.Where(p => now - p.Value.Last > TimeSpan.FromSeconds(15)).Select(p => p.Key).ToArray())
                _observations.Remove(expired);
            var s = stats.Stream;
            bool Fresh(DateTimeOffset? at) => at.HasValue && now - at.Value <= TimeSpan.FromSeconds(15) && at.Value <= now.AddSeconds(2);
            var complete = s?.TorrentSize > 0 && s.BytesCompleted >= s.TorrentSize;
            var underrun = Fresh(s?.StreamSampledAt) && (s!.State == "stalled" || s.BufferedAheadSeconds is >= 0 && s.BufferedAheadSeconds <= Math.Clamp(cfg.PlaybackStallBufferSeconds, 0, 30));
            var slow = !complete && Fresh(s?.TorrentSampledAt) && bitrate is > 0 && double.IsFinite(bitrate.Value)
                && s!.DownloadRateBytesPerSec is >= 0 && s.DownloadRateBytesPerSec * 8 < bitrate;
            if (!stats.Playing || stats.IsPaused != false || stats.Status != PlayerStatsStatus.Ok || !(underrun || slow))
            {
                _observations.Remove(key);
                return (false, false);
            }

            if (!_observations.TryGetValue(key, out var previous))
            {
                if (_observations.Count >= 1024) _observations.Remove(_observations.MinBy(p => p.Value.Last).Key);
                previous = new Observation(now, now, false);
            }

            var stalled = now - previous.Since >= TimeSpan.FromSeconds(Math.Clamp(cfg.PlaybackStallWindowSeconds, 2, 120));
            _observations[key] = previous with { Last = now, Reported = previous.Reported || stalled };
            return (stalled, stalled && !previous.Reported);
        }
    }
}
