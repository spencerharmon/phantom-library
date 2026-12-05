using System;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Playback;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public sealed class PlaybackStallDetectorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SustainedWindow_Boundary_Recovery_Pause_Unknown_Stale_AndComplete(bool underrun)
    {
        var detector = new PlaybackStallDetector();
        var cfg = new PluginConfiguration { PlaybackStallWindowSeconds = 10, PlaybackStallBufferSeconds = 1 };
        var start = DateTimeOffset.UtcNow;
        PlayerStatsResponse Sample(int seconds) => new()
        {
            Status = "ok", Playing = true, IsPhantom = true, IsPaused = false,
            Stream = new PlayerStreamInfo
            {
                BufferedAheadSeconds = underrun ? 1 : 30,
                DownloadRateBytesPerSec = underrun ? 2000 : 999, // 7992 < 8000 bits/sec
                BytesCompleted = 5, TorrentSize = 100,
                StreamSampledAt = start.AddSeconds(seconds), TorrentSampledAt = start.AddSeconds(seconds),
            },
        };
        (bool, bool) Observe(PlayerStatsResponse value, int seconds) => detector.Observe("session/hash", value, 8000, cfg, start.AddSeconds(seconds));
        Assert.Equal((false, false), Observe(Sample(0), 0));
        Assert.Equal((false, false), Observe(Sample(9), 9));
        Assert.Equal((true, true), Observe(Sample(10), 10));
        Assert.Equal((true, false), Observe(Sample(12), 12));
        Assert.Equal((false, false), Observe(Sample(13) with { IsPaused = true }, 13));
        Assert.Equal((false, false), Observe(Sample(14), 14));
        Assert.Equal((false, false), Observe(Sample(15) with { Stream = null }, 15));
        Assert.Equal((false, false), Observe(Sample(16), 16));
        Assert.Equal((false, false), Observe(Sample(16), 40)); // stale and a polling gap
        Assert.Equal((false, false), Observe(Sample(41), 41));
        Assert.Equal((true, true), Observe(Sample(51), 51));
        var healthy = Sample(52) with { Stream = Sample(52).Stream! with { BufferedAheadSeconds = 30, DownloadRateBytesPerSec = 1000 } };
        Assert.Equal((false, false), Observe(healthy, 52)); // exact bitrate is not low
        var complete = Sample(53) with { Stream = Sample(53).Stream! with { BufferedAheadSeconds = 30, BytesCompleted = 100, DownloadRateBytesPerSec = 0 } };
        Assert.Equal((false, false), Observe(complete, 53));
        Assert.Equal((false, false), Observe(complete with { Stream = complete.Stream! with { TorrentSampledAt = start.AddHours(1) } }, 54));
    }

    [Fact]
    public void SustainedWindow_DoesNotMixSourcesOrSessions_AndClampsConfiguration()
    {
        var d = new PlaybackStallDetector();
        var now = DateTimeOffset.UtcNow;
        var cfg = new PluginConfiguration { PlaybackStallWindowSeconds = -100 };
        PlayerStatsResponse S(int s) => new() { Status = "ok", IsPhantom = true, Playing = true, IsPaused = false,
            Stream = new PlayerStreamInfo { State = "stalled", StreamSampledAt = now.AddSeconds(s) } };
        Assert.False(d.Observe("a", S(0), null, cfg, now).Stalled);
        Assert.False(d.Observe("b", S(2), null, cfg, now.AddSeconds(2)).Stalled);
        Assert.True(d.Observe("a", S(2), null, cfg, now.AddSeconds(2)).NewStall);
    }
}
