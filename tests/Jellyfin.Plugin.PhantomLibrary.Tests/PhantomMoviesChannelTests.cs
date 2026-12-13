using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public class PhantomMoviesChannelTests : IDisposable
{
    // restore-latest-row-and-drop-folders: Guid.Empty + no FolderId is now
    // the reserved O(recent) latest-refresh-root fast-path shape (see
    // GetChannelItems_LatestRefreshRootQuery below and GetLatestMedia). Every
    // test in this file that exercises the NORMAL flat-browse behaviour uses
    // this fixed real user id instead of the default (Guid.Empty) query so it
    // is unambiguously routed to the full BuildFlatMovieItemsAsync path.
    private static readonly Guid TestUserId = Guid.NewGuid();

    private readonly string _dbPath;
    private readonly string _moviesRoot;
    private readonly string _showsRoot;
    private readonly string _splashHome;
    private readonly PhantomDb _db;
    private readonly ChannelStateProvider _state;
    private readonly GostreamFilesystemEnumerator _enumerator;
    private readonly SplashSourceProvider _splash;
    private readonly Mock<ITmdbClient> _tmdb;
    private readonly PhantomMoviesChannel _channel;

    public PhantomMoviesChannelTests()
    {
        var stamp = Guid.NewGuid().ToString("N");
        _dbPath = Path.Combine(Path.GetTempPath(), "phantom-mc-tests-" + stamp + ".db");
        _moviesRoot = Path.Combine(Path.GetTempPath(), "phantom-mc-movies-" + stamp);
        _showsRoot = Path.Combine(Path.GetTempPath(), "phantom-mc-shows-" + stamp);
        _splashHome = Path.Combine(Path.GetTempPath(), "phantom-mc-splash-" + stamp);
        Directory.CreateDirectory(_moviesRoot);
        Directory.CreateDirectory(_showsRoot);
        Directory.CreateDirectory(_splashHome);

        _db = new PhantomDb(_dbPath);
        _state = new ChannelStateProvider(_db);
        _enumerator = new GostreamFilesystemEnumerator(_db, NullLogger<GostreamFilesystemEnumerator>.Instance)
        {
            MoviesRootOverride = _moviesRoot,
            ShowsRootOverride = _showsRoot,
        };
        _splash = new SplashSourceProvider(MockPaths(_splashHome));
        _tmdb = new Mock<ITmdbClient>(MockBehavior.Loose);
        _channel = new PhantomMoviesChannel(
            _db, _enumerator, _splash, _state, _tmdb.Object,
            NullLogger<PhantomMoviesChannel>.Instance);
        // Existing tests assert the flat leaf list; the curated-row surface
        // (p10-netflix-style-rows) has its own dedicated tests, so disable it here.
        _channel.SetConfigurationProviderForTests(() => new Configuration.PluginConfiguration { CuratedRowsEnabled = false });
    }

    public void Dispose()
    {
        GostreamFilesystemEnumerator.ResetForTests();
        _db.Dispose();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (Directory.Exists(_moviesRoot)) Directory.Delete(_moviesRoot, true); } catch { }
        try { if (Directory.Exists(_showsRoot)) Directory.Delete(_showsRoot, true); } catch { }
        try { if (Directory.Exists(_splashHome)) Directory.Delete(_splashHome, true); } catch { }
    }

    private static void AssertOpeningSource(MediaSourceInfo src, string externalId)
    {
        Assert.Equal(string.Empty, src.Path);
        Assert.True(src.RequiresOpening);
        Assert.StartsWith(PhantomMaterialisingMediaSourceProvider.ProviderPrefix + "phantom:" + externalId, src.OpenToken, StringComparison.Ordinal);
        Assert.True(Guid.TryParse(src.Id, out _));
    }

    private async Task SeedMetaAsync(int tmdb, string title, int? runtimeMinutes = 95)
    {
        await _db.UpsertTmdbMetadataAsync(
            new TmdbMetadataRow(tmdb, "movie", title, 2020, "Overview " + tmdb,
                "https://image.tmdb.org/t/p/w500/p.jpg",
                "https://image.tmdb.org/t/p/w500/b.jpg",
                new[] { "Drama" }, null, 7.5, title, DateTimeOffset.UtcNow, runtimeMinutes),
            CancellationToken.None);
    }

    private async Task SeedAvailableMovieAsync(int tmdb)
    {
        await _db.SetMetaAsync("__test_schema__", "1", CancellationToken.None);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"INSERT OR REPLACE INTO availability_items
            (tmdb_id,type,season,episode,status,checked_at,next_check_at)
            VALUES ($tmdb,'movie',-1,-1,'available',$now,$next);";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        cmd.Parameters.AddWithValue("$tmdb", tmdb);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task SeedUnavailableMovieAsync(int tmdb)
    {
        await _db.SetMetaAsync("__test_schema__", "1", CancellationToken.None);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"INSERT OR REPLACE INTO availability_items
            (tmdb_id,type,season,episode,status,checked_at,next_check_at)
            VALUES ($tmdb,'movie',-1,-1,'unavailable',$now,$next);";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        cmd.Parameters.AddWithValue("$tmdb", tmdb);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    [Fact]
    public async Task GetChannelItems_AllEmpty_ReturnsEmpty()
    {
        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalRecordCount);
    }

    [Fact]
    public async Task GetChannelItems_DiscoveryOnly_EmitsAsPhantomWithOpeningSource()
    {
        await SeedMetaAsync(101, "Discovery Movie");
        await SeedAvailableMovieAsync(101);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Single(result.Items);
        var item = result.Items[0];
        Assert.Equal("movie_101", item.Id);
        Assert.Equal("Discovery Movie", item.Name);
        Assert.Equal(TimeSpan.FromMinutes(95).Ticks, item.RunTimeTicks);
        Assert.Contains("phantom", item.Tags);
        var src = Assert.Single(item.MediaSources);
        AssertOpeningSource(src, "movie_101");
    }

    [Fact]
    public async Task GetChannelItems_MaterialisedOnly_EmitsAsRealWithFusePath()
    {
        await SeedMetaAsync(202, "Materialised Movie");
        var fusePath = Path.Combine(_moviesRoot, "x.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(202, "movie", -1, -1, "/stub/x.mkv", fusePath, CancellationToken.None);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Single(result.Items);
        var item = result.Items[0];
        Assert.Equal("movie_202", item.Id);
        Assert.DoesNotContain("phantom", item.Tags);
        Assert.Equal(TimeSpan.FromMinutes(95).Ticks, item.RunTimeTicks);
        Assert.Equal(fusePath, item.MediaSources[0].Path);
        Assert.True(Guid.TryParse(item.MediaSources[0].Id, out _));
        Assert.Equal("202", item.ProviderIds["Tmdb"]);
    }

    [Fact]
    public async Task GetChannelItems_RootBrowse_DoesNotProbeMaterialisedMovieFiles()
    {
        // Regression guard for 2026-06-25 root-list timeout: browse must
        // not FFprobe every materialised file while building the channel
        // root. Audio stream probing belongs to playback/media-info for the
        // selected item only.
        var expectedPaths = new List<string>();
        for (var tmdb = 203; tmdb <= 205; tmdb++)
        {
            await SeedMetaAsync(tmdb, "Browse Movie " + tmdb);
            var fusePath = Path.Combine(_moviesRoot, $"browse-{tmdb}.mkv");
            File.WriteAllText(fusePath, string.Empty);
            expectedPaths.Add(fusePath);
            await _db.InsertMaterialisedStateAsync(tmdb, "movie", -1, -1, $"/stub/browse-{tmdb}.mkv", fusePath, CancellationToken.None);
        }

        var encoder = new Mock<IMediaEncoder>(MockBehavior.Strict);
        var channel = new PhantomMoviesChannel(
            _db, _enumerator, _splash, _state, _tmdb.Object, encoder.Object,
            NullLogger<PhantomMoviesChannel>.Instance);
        channel.SetConfigurationProviderForTests(() => new Configuration.PluginConfiguration { CuratedRowsEnabled = false });

        var result = await channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Equal(3, result.Items.Count);
        Assert.Equal(
            expectedPaths.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            result.Items.Select(i => i.MediaSources[0].Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        encoder.Verify(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetChannelItems_MaterialisedOnlyWithMissingFile_EmitsOpeningSource()
    {
        await SeedMetaAsync(202, "Materialised Movie");
        await _db.InsertMaterialisedStateAsync(202, "movie", -1, -1, "/stub/x.mkv", Path.Combine(_moviesRoot, "missing-x.mkv"), CancellationToken.None);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("movie_202", item.Id);
        Assert.Contains("phantom", item.Tags);
        AssertOpeningSource(item.MediaSources[0], "movie_202");
    }

    [Fact]
    public async Task GetChannelItems_MaterialisedAndDiscoveryForSameTmdb_EmitsOnce_MaterialisedWins()
    {
        // Critical regression test for plan §3.3 + critic round 3 BLOCKER 1:
        // when a tmdb appears in BOTH materialised_state and discovery_cache,
        // the channel must emit a single item (materialised wins) and the
        // id must remain "movie_<tmdb>" (no phantom_/real_ prefix).
        await SeedMetaAsync(42, "Forty Two");
        await _db.UpsertDiscoveryCacheAsync(42, "movie", CancellationToken.None);
        var fusePath = Path.Combine(_moviesRoot, "42.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(42, "movie", -1, -1, "/stub", fusePath, CancellationToken.None);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("movie_42", item.Id);
        Assert.Equal(fusePath, item.MediaSources[0].Path);
        Assert.DoesNotContain("phantom", item.Tags);
    }

    [Fact]
    public async Task GetChannelItems_IdStableAcrossPhantomToMaterialiseTransition()
    {
        // Plan §3.3 + critic round 3 BLOCKER 1: emit tmdb=99 as phantom,
        // then materialise it, then re-query. The id stays "movie_99"
        // both times so Jellyfin's BaseItem hash and any UserData
        // (favourites, watched) is preserved across the transition.
        await SeedMetaAsync(99, "Stable Id Movie");
        await SeedAvailableMovieAsync(99);

        var before = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        var beforeId = before.Items.Single().Id;

        var fusePath = Path.Combine(_moviesRoot, "99.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(99, "movie", -1, -1, "/stub", fusePath, CancellationToken.None);

        var after = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        var afterId = after.Items.Single().Id;

        Assert.Equal("movie_99", beforeId);
        Assert.Equal("movie_99", afterId);
    }

    [Fact]
    public async Task GetChannelItems_GostreamFileWithTmdbSearchHit_EmitsAsMaterialisedMovieWithMetadata()
    {
        var path = Path.Combine(_moviesRoot, "Some_Movie_2026_1080p_abcd1234.mkv");
        File.WriteAllText(path, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Some Movie", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TmdbSearchHit(4242, "Some Movie", "Some Movie", "hit", null, null, "2026-01-01", 8.1, 10),
            });
        _tmdb.Setup(t => t.GetMovieAsync(4242, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbMovieDetails(4242, "Some Movie", "Some Movie", "overview", "/poster.jpg", null,
                "2026-01-01", 8.1, 10, 100, new[] { "Drama" }, "Released", null, "tt4242", null, null));

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("movie_4242", item.Id);
        Assert.Equal("Some Movie", item.Name);
        Assert.Contains("external", item.Tags);
        Assert.DoesNotContain("phantom", item.Tags);
        Assert.Equal("4242", item.ProviderIds["Tmdb"]);
        Assert.Equal(path, item.MediaSources[0].Path);
        Assert.True(Guid.TryParse(item.MediaSources[0].Id, out _));
        Assert.Equal(2026, item.ProductionYear);
        Assert.Equal(TimeSpan.FromMinutes(100).Ticks, item.RunTimeTicks);
    }

    [Fact]
    public async Task GetChannelItems_GostreamVariantsWithSameTmdb_EmitOneMovieWithBestSource_NoOrphans()
    {
        var dv = Path.Combine(_moviesRoot, "Apex_2026_2160p_DV_Atmos_7cf0a865.mkv");
        var hdr = Path.Combine(_moviesRoot, "Apex_2026_2160p_HDR_26bcf71f.mkv");
        File.WriteAllText(dv, string.Empty);
        File.WriteAllText(hdr, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Apex", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TmdbSearchHit(1318447, "Apex", "Apex", "hit", null, null, "2026-01-01", 8.1, 10),
            });
        _tmdb.Setup(t => t.GetMovieAsync(1318447, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbMovieDetails(1318447, "Apex", "Apex", "overview", "/poster.jpg", null,
                "2026-01-01", 8.1, 10, 100, new[] { "Action" }, "Released", null, "tt1318447", null, null));

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("movie_1318447", item.Id);
        Assert.Equal("Apex", item.Name);
        Assert.Contains("external", item.Tags);
        var source = Assert.Single(item.MediaSources);
        Assert.Equal(dv, source.Path);
    }

    [Fact]
    public async Task GetChannelItems_MaterialisedAndGostreamVariantsForSameTmdb_EmitsOneMovie_MaterialisedSourceWins()
    {
        await SeedMetaAsync(1318447, "Apex");
        var materialised = Path.Combine(_moviesRoot, "Apex_2026_2160p_DV_Atmos_7cf0a865.mkv");
        var hdr = Path.Combine(_moviesRoot, "Apex_2026_2160p_HDR_26bcf71f.mkv");
        File.WriteAllText(materialised, string.Empty);
        File.WriteAllText(hdr, string.Empty);
        await _db.InsertMaterialisedStateAsync(1318447, "movie", -1, -1, "/stub", materialised, CancellationToken.None);
        _tmdb.Setup(t => t.SearchMoviesAsync("Apex", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TmdbSearchHit(1318447, "Apex", "Apex", "hit", null, null, "2026-01-01", 8.1, 10),
            });

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("movie_1318447", item.Id);
        var source = Assert.Single(item.MediaSources);
        Assert.Equal(materialised, source.Path);
        Assert.DoesNotContain("external", item.Tags);
        Assert.DoesNotContain("phantom", item.Tags);
    }

    [Fact]
    public async Task GetChannelItems_GostreamFileWithSameTmdbAsDiscovery_GostreamRealSourceWins()
    {
        await SeedMetaAsync(4243, "Discovery Copy");
        await _db.UpsertDiscoveryCacheAsync(4243, "movie", CancellationToken.None);
        var path = Path.Combine(_moviesRoot, "Discovery_Copy_2020_1080p_abcd1234.mkv");
        File.WriteAllText(path, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Discovery Copy", 2020, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TmdbSearchHit(4243, "Discovery Copy", "Discovery Copy", "hit", null, null, "2020-01-01", 8.1, 10),
            });

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items, i => i.Id == "movie_4243");
        Assert.Equal(path, item.MediaSources[0].Path);
        Assert.True(Guid.TryParse(item.MediaSources[0].Id, out _));
        Assert.DoesNotContain("phantom", item.Tags);
        Assert.Contains("external", item.Tags);
    }

    [Fact]
    public async Task GetChannelItems_UnresolvableGostreamFile_FallsBackToOrphanWithRawFilename()
    {
        var orphanPath = Path.Combine(_moviesRoot, "Some Unknown Movie.mkv");
        File.WriteAllText(orphanPath, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Some Unknown Movie", null, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TmdbSearchHit>());

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.StartsWith("orphan_", item.Id, StringComparison.Ordinal);
        Assert.Equal("Some Unknown Movie", item.Name);
        Assert.Contains("external", item.Tags);
        Assert.Equal(orphanPath, item.MediaSources[0].Path);
        Assert.True(Guid.TryParse(item.MediaSources[0].Id, out _));
    }

    [Fact]
    public async Task GetChannelItems_GostreamPathTmdbPersisted_SecondColdChannel_DoesNotResearchTmdb()
    {
        var path = Path.Combine(_moviesRoot, "Apex_2026_2160p_DV_Atmos_7cf0a865.mkv");
        File.WriteAllText(path, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Apex", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TmdbSearchHit(1318447, "Apex", "Apex", "hit", null, null, "2026-01-01", 8.1, 10) });
        _tmdb.Setup(t => t.GetMovieAsync(1318447, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbMovieDetails(1318447, "Apex", "Apex", "overview", "/poster.jpg", null,
                "2026-01-01", 8.1, 10, 100, new[] { "Action" }, "Released", null, "tt1318447", null, null));

        var first = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.Equal("movie_1318447", Assert.Single(first.Items).Id);
        _tmdb.Verify(t => t.SearchMoviesAsync("Apex", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        // Cold restart: new channel + new in-memory dict; bust the enumerator's
        // static walk cache. Resolution must come from the persisted path->tmdb
        // cache, not a fresh TMDB search.
        GostreamFilesystemEnumerator.ResetForTests();
        var cold = new PhantomMoviesChannel(_db, _enumerator, _splash, _state, _tmdb.Object,
            NullLogger<PhantomMoviesChannel>.Instance);
        cold.SetConfigurationProviderForTests(() => new Configuration.PluginConfiguration { CuratedRowsEnabled = false });
        var second = await cold.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.Equal("movie_1318447", Assert.Single(second.Items).Id);
        _tmdb.Verify(t => t.SearchMoviesAsync("Apex", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// ttfb-list-load-movie-render-profile: reproduces the profiled
    /// list_load{item_type="movie"} cost shape — a large number of gostream
    /// orphan files whose (path→tmdb) mapping and tmdb metadata are ALREADY
    /// cached (the steady-state case after the first discovery tick, which is
    /// what the daily Mimir sample measures). Before the fix, each file paid
    /// its own <c>GetGostreamPathTmdbAsync</c> + <c>GetTmdbMetadataAsync</c>
    /// DB round trip (a fresh connection each) — O(N) connections for N
    /// files. After the fix, the whole browse resolves the cached set with
    /// exactly two batched round trips regardless of N. This test FAILS
    /// against the pre-fix implementation (connections scale with file count)
    /// and PASSES after it (connections stay O(1) — a small constant
    /// independent of N).
    /// </summary>
    [Fact]
    public async Task GetChannelItems_ManyCachedGostreamOrphans_ResolvesWithBoundedDbRoundTrips()
    {
        const int FileCount = 60;
        for (var i = 0; i < FileCount; i++)
        {
            var tmdbId = 900000 + i;
            var path = Path.Combine(_moviesRoot, $"Cached Movie {i}_2021_1080p_deadbeef{i:D2}.mkv");
            File.WriteAllText(path, string.Empty);
            await _db.UpsertGostreamPathTmdbAsync(path, "movie", tmdbId, CancellationToken.None);
            await SeedMetaAsync(tmdbId, $"Cached Movie {i}");
        }

        GostreamFilesystemEnumerator.ResetForTests();
        _db.ResetConnectionsOpenedForTests();

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Equal(FileCount, result.Items.Count);
        // No orphan should have needed a TMDB network round trip — every
        // path/tmdb-id/metadata triple was already cached.
        _tmdb.Verify(t => t.SearchMoviesAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _tmdb.Verify(t => t.GetMovieAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        // The regression assertion: DB round trips must stay a small constant,
        // never scale linearly with FileCount. Pre-fix this was
        // 2 * FileCount (=120) at minimum, one pair per orphan file. A
        // generous bound well below FileCount proves the batched path is
        // exercised, not the old per-item loop.
        Assert.True(
            _db.ConnectionsOpenedForTests < FileCount,
            $"Expected O(1)/O(batches) DB round trips for {FileCount} cached orphans, " +
            $"but observed {_db.ConnectionsOpenedForTests} connections opened — " +
            "looks like the per-item DB round-trip path regressed.");
    }

    [Fact]
    public async Task GetChannelItems_FolderIdSet_ReturnsEmpty()
    {
        await SeedMetaAsync(1, "A");
        await _db.UpsertDiscoveryCacheAsync(1, "movie", CancellationToken.None);

        var q = new InternalChannelItemQuery { FolderId = "some-folder-id" };
        var result = await _channel.GetRootItemsForTest(q, CancellationToken.None);

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task GetChannelItems_DiscoveryWithNoMetadata_Skipped()
    {
        // Cold-cache miss: discovery row exists but tmdb_metadata doesn't yet.
        // Channel should skip the item silently (next DiscoveryRefreshTask
        // warms it).
        await SeedAvailableMovieAsync(777);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Empty(result.Items);
    }

    // ----------------------------------------------------------------
    // Per-user visibility (REQ-M14-PER-USER Surface 3)
    // ----------------------------------------------------------------

    [Fact]
    public async Task GetChannelItems_HiddenForUser_OmittedForHider_ButVisibleForOtherUserAndAnonymous()
    {
        await SeedMetaAsync(550, "Fight Club");
        await SeedAvailableMovieAsync(550);
        var hider = Guid.NewGuid();
        var other = Guid.NewGuid();
        await _db.AddHiddenItemAsync(hider, 550, "movie", CancellationToken.None);

        var hiderResult = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = hider }, CancellationToken.None);
        var otherResult = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = other }, CancellationToken.None);
        var anonymousResult = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Empty(hiderResult.Items);
        Assert.Single(otherResult.Items);
        Assert.Equal("movie_550", otherResult.Items[0].Id);
        Assert.Single(anonymousResult.Items);
    }

    [Fact]
    public async Task GetChannelItems_HiddenForUser_ThenUnhidden_ReappearsForThatUser()
    {
        await SeedMetaAsync(550, "Fight Club");
        await SeedAvailableMovieAsync(550);
        var userId = Guid.NewGuid();
        await _db.AddHiddenItemAsync(userId, 550, "movie", CancellationToken.None);
        Assert.Empty((await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = userId }, CancellationToken.None)).Items);

        await _db.RemoveHiddenItemAsync(userId, 550, "movie", CancellationToken.None);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = userId }, CancellationToken.None);
        Assert.Single(result.Items);
    }

    [Fact]
    public async Task GetChannelItems_HiddenForUser_AlsoOmitsRealGostreamVariant_NoLeak()
    {
        // Regression coverage for the arbitration-required cache/visibility fix:
        // a hidden movie must disappear even when a real on-disk gostream file
        // also resolves to the same tmdb id (step 2 of GetChannelItems, which
        // runs independently of the `visible` catalogue step 1 that the hidden
        // filter was originally applied to).
        await SeedMetaAsync(4242, "Some Movie");
        await SeedAvailableMovieAsync(4242);
        var path = Path.Combine(_moviesRoot, "Some_Movie_2026_1080p_abcd1234.mkv");
        File.WriteAllText(path, string.Empty);
        _tmdb.Setup(t => t.SearchMoviesAsync("Some Movie", 2026, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TmdbSearchHit(4242, "Some Movie", "Some Movie", "hit", null, null, "2026-01-01", 8.1, 10),
            });
        var hider = Guid.NewGuid();
        await _db.AddHiddenItemAsync(hider, 4242, "movie", CancellationToken.None);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = hider }, CancellationToken.None);

        Assert.Empty(result.Items);
    }

    [Fact]
    public void GetCacheKey_EchoesUserId_ForPerUserCachePartitioning()
    {
        // REQ-M14-PER-USER Surface 3: Jellyfin's on-disk channel-item cache is
        // otherwise channel+folder+DataVersion keyed with no user component
        // (ChannelManager.GetChannelDataCachePath), so without this, one
        // user's hidden-filtered result could be served to another.
        Assert.Equal("abc-user-id", _channel.GetCacheKey("abc-user-id"));
        Assert.Null(_channel.GetCacheKey(null));
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_Materialised_ReturnsFusePath()
    {
        await SeedMetaAsync(50, "Fifty");
        var fusePath = Path.Combine(_moviesRoot, "50.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(50, "movie", -1, -1, "/stub", fusePath, CancellationToken.None);

        var got = await _channel.GetChannelItemMediaInfo("movie_50", CancellationToken.None);
        var src = Assert.Single(got);
        Assert.Equal(fusePath, src.Path);
        Assert.True(Guid.TryParse(src.Id, out _));
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_Materialised_ProbesAudioStreams()
    {
        await SeedMetaAsync(51, "Fifty One");
        var fusePath = Path.Combine(_moviesRoot, "51.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(51, "movie", -1, -1, "/stub", fusePath, CancellationToken.None);
        var encoder = new Mock<IMediaEncoder>(MockBehavior.Loose);
        encoder.Setup(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaInfo
            {
                MediaStreams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Video, IsDefault = true },
                    new() { Index = 1, Type = MediaStreamType.Audio, Language = "pol", IsDefault = true },
                    new() { Index = 2, Type = MediaStreamType.Audio, Language = "eng" },
                },
            });
        var channel = new PhantomMoviesChannel(
            _db, _enumerator, _splash, _state, _tmdb.Object, encoder.Object,
            NullLogger<PhantomMoviesChannel>.Instance);
        channel.SetConfigurationProviderForTests(() => new Configuration.PluginConfiguration { CuratedRowsEnabled = false });

        var got = await channel.GetChannelItemMediaInfo("movie_51", CancellationToken.None);

        var src = Assert.Single(got);
        Assert.Equal(new[] { 1, 2 }, src.MediaStreams.Where(s => s.Type == MediaStreamType.Audio).Select(s => s.Index));
        Assert.Equal(1, src.DefaultAudioStreamIndex);
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_MaterialisedWithMissingFile_ReturnsEmpty()
    {
        await SeedMetaAsync(50, "Fifty");
        await _db.InsertMaterialisedStateAsync(50, "movie", -1, -1, "/stub", Path.Combine(_moviesRoot, "missing-50.mkv"), CancellationToken.None);

        var got = await _channel.GetChannelItemMediaInfo("movie_50", CancellationToken.None);

        Assert.Empty(got);
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_Phantom_ReturnsEmpty()
    {
        var got = await _channel.GetChannelItemMediaInfo("movie_60", CancellationToken.None);
        Assert.Empty(got);
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_UnknownId_ReturnsEmpty()
    {
        var got = await _channel.GetChannelItemMediaInfo("garbage_id", CancellationToken.None);
        Assert.Empty(got);
    }

    [Fact]
    public async Task GetChannelItemAsync_Materialised_ReturnsItemNotNull()
    {
        await SeedMetaAsync(70, "Seventy");
        var fusePath = Path.Combine(_moviesRoot, "70.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(70, "movie", -1, -1, "/s", fusePath, CancellationToken.None);

        var item = await _channel.GetChannelItemAsync("movie_70", CancellationToken.None);
        Assert.NotNull(item);
        Assert.Equal("movie_70", item.Id);
        Assert.DoesNotContain("phantom", item.Tags);
    }

    [Fact]
    public async Task GetChannelItemAsync_MaterialisedWithMissingFile_ReturnsOpeningSource()
    {
        await SeedMetaAsync(70, "Seventy");
        await _db.InsertMaterialisedStateAsync(70, "movie", -1, -1, "/s", Path.Combine(_moviesRoot, "missing-70.mkv"), CancellationToken.None);

        var item = await _channel.GetChannelItemAsync("movie_70", CancellationToken.None);

        Assert.NotNull(item);
        Assert.Equal("movie_70", item.Id);
        Assert.Contains("phantom", item.Tags);
        AssertOpeningSource(item.MediaSources[0], "movie_70");
    }

    [Fact]
    public void Channel_IsNotISupportsLatestMedia()
    {
        // 2026-12-05: core's RefreshLatestChannelItems (run for every ISupportsLatestMedia channel on
        // each Home load) deletes every channel BaseItem missing from the bounded latest-only root
        // result — it wiped ~29k phantom items live. The marker must stay off.
        Assert.DoesNotContain(
            typeof(MediaBrowser.Controller.Channels.ISupportsLatestMedia),
            _channel.GetType().GetInterfaces());
    }

    [Fact]
    public async Task GetChannelItems_UserlessRootQuery_ReturnsFullCatalogue_NeverLatestOnlySubset()
    {
        // 2026-12-05: core's GetChannelItemsInternal deletes every channel BaseItem missing from a
        // userless root result, so that result must be the full catalogue (materialised AND
        // available-only phantoms), never a latest-only subset.
        await SeedMetaAsync(202, "Materialised Movie");
        var fusePath = Path.Combine(_moviesRoot, "202.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(202, "movie", -1, -1, "/stub/202.mkv", fusePath, CancellationToken.None);

        await SeedMetaAsync(203, "Available Only Movie");
        await SeedAvailableMovieAsync(203);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery(), CancellationToken.None);

        Assert.Contains(result.Items, i => i.Id == "movie_202");
        Assert.Contains(result.Items, i => i.Id == "movie_203");
    }

    [Fact]
    public async Task GetChannelItems_ChannelBaseItemWarmupScope_ReturnsFullCatalogueNotLatestOnly()
    {
        // ttfb-warmup-userless-root-churn: the warmup worker's userless root
        // browse must persist the FULL catalogue; the latest-only subset made
        // core delete every other channel BaseItem each tick.
        await SeedMetaAsync(202, "Materialised Movie");
        var fusePath = Path.Combine(_moviesRoot, "202.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(202, "movie", -1, -1, "/stub/202.mkv", fusePath, CancellationToken.None);

        await SeedMetaAsync(203, "Available Only Movie");
        await SeedAvailableMovieAsync(203);

        ChannelItemResult result;
        using (ChannelWarmupScope.Enter())
        {
            Assert.Equal(ChannelWarmupScope.CacheKey, _channel.GetCacheKey(string.Empty));
            result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery(), CancellationToken.None);
        }

        var ids = result.Items.Select(i => i.Id).ToList();
        Assert.Contains("movie_202", ids);
        Assert.Contains("movie_203", ids);

        // 2026-12-05: outside the scope the userless root is ALSO the full catalogue — a
        // latest-only subset made core delete every other channel BaseItem.
        Assert.Equal(string.Empty, _channel.GetCacheKey(string.Empty));
        var userless = await _channel.GetRootItemsForTest(new InternalChannelItemQuery(), CancellationToken.None);
        Assert.Equal(ids.OrderBy(i => i), userless.Items.Select(i => i.Id).OrderBy(i => i));
    }

    [Fact]
    public async Task GetLatestMedia_ReturnsMaterialisedItems()
    {
        await SeedMetaAsync(202, "Materialised Movie");
        var fusePath = Path.Combine(_moviesRoot, "202.mkv");
        File.WriteAllText(fusePath, string.Empty);
        await _db.InsertMaterialisedStateAsync(202, "movie", -1, -1, "/stub/202.mkv", fusePath, CancellationToken.None);

        var items = (await _channel.GetLatestMedia(new ChannelLatestMediaSearch(), CancellationToken.None)).ToList();

        var item = Assert.Single(items);
        Assert.Equal("movie_202", item.Id);
    }

    // ------------------------------------------------------------
    // p6-search-list-surface-split: browse LIST vs search/BaseItem set
    // ------------------------------------------------------------

    [Fact]
    public async Task GetChannelItems_RootList_ExcludesUnavailablePhantom()
    {
        await SeedMetaAsync(301, "Never Materialised Movie");
        await SeedUnavailableMovieAsync(301);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task GetChannelItems_NotYetAvailableFolder_HoldsOnlyTitlesMissingFromTheRoot_BadgedUnavailable()
    {
        await SeedMetaAsync(301, "Never Materialised Movie");
        await SeedUnavailableMovieAsync(301);
        await SeedMetaAsync(302, "Available Movie");
        await SeedAvailableMovieAsync(302);

        var folder = await _channel.GetRootItemsForTest(
            new InternalChannelItemQuery { FolderId = PhantomMoviesChannel.SearchSyncFolderId },
            CancellationToken.None);

        // Disjoint from the root, so core never ping-pongs an item between the two parents.
        var unavailable = Assert.Single(folder.Items);
        Assert.Equal("movie_301", unavailable.Id);
        Assert.Contains("unavailable", unavailable.Tags);

        // And the root browse LIST must still exclude the unavailable one —
        // confirming the two emission paths are genuinely split.
        var rootResult = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.DoesNotContain(rootResult.Items, i => i.Id == "movie_301");
        Assert.Contains(rootResult.Items, i => i.Id == "movie_302");

        // During the warmup's folder walk, a now-available title still parented under the
        // folder stays listed there so core re-parents it on the root walk instead of deleting it.
        var parentedInFolder = Guid.NewGuid();
        using (SearchOnlyFolder.EnterWalk(new HashSet<Guid> { parentedInFolder }, ext => ext == "movie_302" ? parentedInFolder : Guid.NewGuid()))
        {
            var walk = await _channel.GetRootItemsForTest(
                new InternalChannelItemQuery { FolderId = PhantomMoviesChannel.SearchSyncFolderId },
                CancellationToken.None);
            Assert.Equal(new[] { "movie_301", "movie_302" }, walk.Items.Select(i => i.Id).OrderBy(i => i, StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task Root_ListsNotYetAvailableFolderLast_OnlyWhenSwitchedOn()
    {
        await SeedMetaAsync(550, "Fight Club");
        await SeedAvailableMovieAsync(550);

        var off = await _channel.GetChannelItems(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.DoesNotContain(off.Items, i => i.Type == ChannelItemType.Folder);

        await SearchOnlyFolder.SetEnabledAsync(_db, true, CancellationToken.None);
        var on = await _channel.GetChannelItems(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);
        Assert.Equal(new[] { "movie_550", PhantomMoviesChannel.SearchSyncFolderId }, on.Items.Select(i => i.Id));
        Assert.Equal(SearchOnlyFolder.Name, on.Items[^1].Name);
        Assert.Equal(ChannelItemType.Folder, on.Items[^1].Type);
    }

    [Fact]
    public async Task GetChannelItems_CuratedRowsEnabledConfig_HasNoEffect_RootStaysFlat()
    {
        // restore-latest-row-and-drop-folders: category-folder emission was
        // removed outright (operator-rejected UX vanilla jellyfin-web cannot
        // render as shelves) — the now-inert CuratedRowsEnabled config flag
        // must not resurrect folder tiles at the root.
        _channel.SetConfigurationProviderForTests(() => new PluginConfiguration { CuratedRowsEnabled = true });
        await SeedMetaAsync(550, "Fight Club");
        await SeedAvailableMovieAsync(550);

        var result = await _channel.GetRootItemsForTest(new InternalChannelItemQuery { UserId = TestUserId }, CancellationToken.None);

        var movie = Assert.Single(result.Items);
        Assert.Equal("movie_550", movie.Id);
        Assert.Equal(ChannelItemType.Media, movie.Type);
    }

    private static IApplicationPaths MockPaths(string root)
    {
        var mock = new Mock<IApplicationPaths>();
        mock.SetupGet(p => p.PluginConfigurationsPath).Returns(root);
        mock.SetupGet(p => p.DataPath).Returns(root);
        mock.SetupGet(p => p.CachePath).Returns(root);
        mock.SetupGet(p => p.TempDirectory).Returns(root);
        mock.SetupGet(p => p.ProgramDataPath).Returns(root);
        return mock.Object;
    }
}
