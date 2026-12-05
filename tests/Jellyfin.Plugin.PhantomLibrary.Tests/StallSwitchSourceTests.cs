using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Jellyfin.Plugin.PhantomLibrary.Playback;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public sealed partial class PhantomLibrarySourceControllerTests
{
    private const string PlayingHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PenalisedHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string HealthyHash = "cccccccccccccccccccccccccccccccccccccccc";
    private static MaterialisedSource Snapshot(MagnetCandidate c) => new(c.Magnet, c.InfoHash, c.Size, c.Seeders, c.Indexer, c.Title);

    private async Task<(PhantomSourceManager Sources, Mock<IGostreamClient> Engine, BaseItem Item)> RecoveryFixture(PhantomDb db, bool episode, bool shared)
    {
        if (episode) await SeedSeriesAsync(db, 42); else await SeedMovieAsync(db, 42);
        var type = episode ? "episode" : "movie";
        var current = Candidate(PlayingHash, 200);
        var bad = Candidate(PenalisedHash, 150);
        var good = Candidate(HealthyHash, 100);
        await db.InsertMaterialisedStateAsync(42, type, episode ? 1 : -1, episode ? 1 : -1,
            "/stub/playing.mkv", "/fuse/playing.mkv", default, source: Snapshot(current));
        // Neither item's cache points at the playing hash. Switching MUST use
        // the immutable snapshot and shared-hash safety must see the other one.
        await db.PutCachedMagnetAsync(new MagnetCacheKey(42, episode ? "tt0000099" : "tt0000042", type, episode ? 1 : null, episode ? 1 : null, "test"),
            new MagnetCacheEntry { Magnet = good.Magnet, InfoHash = good.InfoHash, Size = good.Size, Seeders = good.Seeders,
                Indexer = good.Indexer, CachedAt = DateTimeOffset.UtcNow, Ttl = TimeSpan.FromDays(1), Source = "test" }, default);
        if (shared) await db.InsertMaterialisedStateAsync(99, type, episode ? 1 : -1, episode ? 2 : -1,
            "/stub/different.mkv", "/fuse/different.mkv", default, source: Snapshot(current));
        await db.UpsertSourceCandidatesAsync(42, type, episode ? 1 : -1, episode ? 1 : -1, "test",
            new[] { current, bad, good }, "test", TimeSpan.FromDays(1), default);
        await db.RecordCandidatePlaybackOutcomeAsync(PenalisedHash, type, "stall", default);
        var path = Path.Combine(_fuseRoot, "recovery.mkv");
        File.WriteAllText(path, "real fixture file");
        var engine = new Mock<IGostreamClient>(MockBehavior.Loose);
        engine.Setup(e => e.AddAsync(It.IsAny<GostreamAddRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GostreamAddRequest r, CancellationToken _) => new GostreamAddResult
            { Hash = r.Magnet == good.Magnet ? good.InfoHash : bad.InfoHash, StubPath = "/stub/recovery.mkv", FusePath = path, Size = good.Size });
        PhantomSourceManager sources = null!;
        BuildController(db, new[] { current, bad, good }, engine, captureSource: s => sources = s);
        BaseItem item = episode ? new Episode { ChannelId = ChannelIds.Shows, ExternalId = "episode_42_s01e01" }
            : new Movie { ChannelId = ChannelIds.Movies, ExternalId = "movie_42" };
        item.Id = Guid.NewGuid();
        item.RunTimeTicks = TimeSpan.FromHours(2).Ticks;
        item.TotalBitrate = 8000;
        return (sources, engine, item);
    }

    private static PhantomLibraryPlayerStatsController RecoveryController(PhantomDb db, PhantomSourceManager sources, IGostreamClient engine, BaseItem item, string device = "web")
    {
        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(item.Id)).Returns(item);
        var sessions = new Mock<ISessionManager>();
        var user = Guid.NewGuid();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance)
        { Id = "session", UserId = user, DeviceId = "web", FullNowPlayingItem = item };
        session.PlayState.PositionTicks = 400_000_000;
        sessions.SetupGet(s => s.Sessions).Returns(new[] { session });
        return new PhantomLibraryPlayerStatsController(
            new PlayerStatsService(lib.Object, db, engine, NullLogger<PlayerStatsService>.Instance, () => new PluginConfiguration()), sessions.Object, sources)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.ToString()), new Claim("Jellyfin-DeviceId", device) }, "test")) } },
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StallSwitch_MovieEpisode_RejectNext_SnapshotSharedSafety_ResumeAndPenalty(bool episode, bool shared)
    {
        using var db = await NewDbAsync();
        var (sources, engine, item) = await RecoveryFixture(db, episode, shared);
        var type = episode ? "episode" : "movie";
        var before = await sources.GetSourcesAsync(item.ExternalId, default);
        Assert.Equal(new[] { HealthyHash, PenalisedHash }, before!.Candidates.Where(c => !c.IsCurrent && !c.IsRejected).Select(c => c.InfoHash));
        Assert.All(before.Candidates, c => { Assert.True(c.Size > 0); Assert.True(c.Seeders > 0); });
        var observed = new List<KeyValuePair<string, object?>[]>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Name == "phantom_playback_outcome_total") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => { if (value > 0) lock (observed) observed.Add(tags.ToArray()); });
        listener.Start();
        var ctrl = RecoveryController(db, sources, engine.Object, item);
        var result = Assert.IsType<OkObjectResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 450_000_000)));
        var resume = Assert.IsType<SwitchSourceResponse>(result.Value);
        Assert.Equal(450_000_000, resume.PositionTicks); // browser position, not old session report
        Assert.Equal(item.Id, resume.ItemId);
        Assert.Equal("session", resume.SessionId);
        engine.Verify(e => e.AddAsync(It.Is<GostreamAddRequest>(r => r.Magnet == "magnet:?xt=urn:btih:" + HealthyHash), It.IsAny<CancellationToken>()), Times.Once);
        engine.Verify(e => e.RemoveAsync("/stub/playing.mkv", It.IsAny<CancellationToken>()), shared ? Times.Never() : Times.Once());
        if (shared) Assert.NotNull(await db.GetMaterialisedStateAsync(99, type, episode ? 1 : -1, episode ? 2 : -1, default));
        var failure = await db.GetMagnetFailureAsync(new MagnetFailureKey(42, episode ? "tt0000099" : "tt0000042", type, episode ? 1 : null, episode ? 1 : null, "test", "magnet:?xt=urn:btih:" + PlayingHash), default);
        Assert.Equal("operator_rejected", failure!.Reason);
        Assert.Equal(1, await db.GetCandidatePlaybackPenaltyAsync(PlayingHash, default));
        Assert.Equal("1", await db.GetMetaAsync($"candidate-outcome/v1/{PlayingHash}/user_switch", default));
        Assert.Contains(observed, t => t.Length == 3 && t.Any(p => p.Key == "cause" && Equals(p.Value, "user_switch")) && t.Any(p => p.Key == "item_type" && Equals(p.Value, type)));
        // A stale double-click cannot reject the new source or record it.
        Assert.IsType<ConflictObjectResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 450_000_000)));
        Assert.Equal(0, await db.GetCandidatePlaybackPenaltyAsync(HealthyHash, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StallSwitch_Concurrent_InFlightConflict_AndAtomicCounters(bool episode)
    {
        using var db = await NewDbAsync();
        var (sources, engine, item) = await RecoveryFixture(db, episode, false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Setup(e => e.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(async () => { entered.SetResult(); await release.Task; });
        var ctrl = RecoveryController(db, sources, engine.Object, item);
        var first = ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 123));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try { Assert.IsType<ConflictObjectResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 123))); }
        finally { release.SetResult(); }
        Assert.IsType<OkObjectResult>(await first);
        using var secondDb = new PhantomDb(_dbPath);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? db : secondDb).RecordCandidatePlaybackOutcomeAsync(PlayingHash, episode ? "episode" : "movie", "stall", default)));
        Assert.Equal(21, await db.GetCandidatePlaybackPenaltyAsync(PlayingHash, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StallSwitch_FreshProbePenalty_AndDurableInFlight(bool episode)
    {
        using var db = await NewDbAsync();
        var (sources, engine, item) = await RecoveryFixture(db, episode, false);
        using var selector = new MagnetSelector(new[] { new FakeIndexer(new[] { Candidate(PenalisedHash, 999), Candidate(HealthyHash, 2) }) },
            new QualityScorer(NullLogger<QualityScorer>.Instance), NullLogger<MagnetSelector>.Instance,
            () => new PluginConfiguration { MinSeeders = 1, MinSizeGb1080p = 1, MinSizeGb4K = 1 }, playbackDb: db);
        var probe = await selector.ProbeAsync(42, "tt0000042", episode ? "episode" : "movie", episode ? 1 : null,
            episode ? 1 : null, "Test Movie", 2020, default);
        Assert.Equal(new[] { HealthyHash, PenalisedHash }, probe.Candidates.Select(c => c.InfoHash));
        await db.UpsertMaterialiseInFlightAsync(42, episode ? "episode" : "movie", episode ? 1 : -1, episode ? 1 : -1, default);
        var ctrl = RecoveryController(db, sources, engine.Object, item);
        Assert.IsType<ConflictObjectResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 10)));
        engine.Verify(e => e.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, await db.GetCandidatePlaybackPenaltyAsync(PlayingHash, default));
    }

    [Fact]
    public async Task StallSwitch_Auth_AndMalformedInput_NoMutation()
    {
        using var db = await NewDbAsync();
        var (sources, engine, item) = await RecoveryFixture(db, false, false);
        var other = RecoveryController(db, sources, engine.Object, item, "other-device");
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await other.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, 10))).StatusCode);
        var ctrl = RecoveryController(db, sources, engine.Object, item);
        Assert.IsType<BadRequestResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest(PlayingHash, -1)));
        Assert.IsType<BadRequestResult>(await ctrl.SwitchSource(item.Id, new SwitchSourceRequest("invalid", 1)));
        engine.Verify(e => e.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, await db.GetCandidatePlaybackPenaltyAsync(PlayingHash, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StallSwitch_Stats_DetectsRecordsOnce_OffersRankedCachedCandidates(bool episode)
    {
        using var db = await NewDbAsync();
        var (sources, engine, item) = await RecoveryFixture(db, episode, false);
        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(item.Id)).Returns(item);
        var now = DateTimeOffset.UtcNow;
        engine.Setup(e => e.GetTorrentStatsAsync(PlayingHash, It.IsAny<CancellationToken>())).ReturnsAsync(() => new GostreamTorrentStats
        { Hash = PlayingHash, StreamState = "stalled", StreamSampledAt = now, TorrentSampledAt = now, BufferedAheadSeconds = 0, DownloadRateBytesPerSec = 1 });
        var service = new PlayerStatsService(lib.Object, db, engine.Object, NullLogger<PlayerStatsService>.Instance,
            () => new PluginConfiguration { SourcePickerPreset = "test", PlaybackStallWindowSeconds = 2 }, sources, () => now);
        var context = new PlayerPlaybackContext(true, "session", "source", false, 123);
        Assert.False((await service.GetAsync(item.Id, context, default)).Stalled);
        now = now.AddSeconds(2);
        var stats = await service.GetAsync(item.Id, context, default);
        Assert.True(stats.Stalled);
        Assert.Equal(new int?[] { 100, 150 }, stats.Suggestions.Select(s => s.Seeders));
        Assert.True(stats.MediaBitrateBitsPerSec > 0);
        now = now.AddSeconds(3);
        Assert.True((await service.GetAsync(item.Id, context, default)).Stalled);
        Assert.Equal("1", await db.GetMetaAsync($"candidate-outcome/v1/{PlayingHash}/stall", default));
        Assert.False((await service.GetAsync(item.Id, context with { IsPaused = true }, default)).Stalled);
        await service.GetAsync(item.Id, context, default);
        now = now.AddSeconds(2);
        await service.GetAsync(item.Id, context, default);
        Assert.Equal("2", await db.GetMetaAsync($"candidate-outcome/v1/{PlayingHash}/stall", default));
    }
}
