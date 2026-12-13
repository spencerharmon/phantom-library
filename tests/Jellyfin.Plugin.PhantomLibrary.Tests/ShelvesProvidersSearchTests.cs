using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using Jellyfin.Plugin.PhantomLibrary.Search;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// Streaming-service / network shelves, per-user rotation, full-page shelf keys and the
/// user-driven TMDB import on search.
/// </summary>
public sealed class ShelvesProvidersSearchTests : IDisposable
{
    private readonly string _dbPath;
    private readonly PhantomDb _db;

    public ShelvesProvidersSearchTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "phantom-shelves-providers-" + Guid.NewGuid().ToString("N") + ".db");
        _db = new PhantomDb(_dbPath);
        _db.SetMetaAsync("__init__", "1", CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    private static TmdbSearchHit Hit(int id, string title)
        => new(id, title, title, "overview", "/p" + id + ".jpg", null, "2020-01-01", 7.0, 100);

    private static ProviderCollectionSnapshot Snapshot(string kind, int id, string name, int[] movies, int[] series)
        => new(new ProviderCollectionDefinition(kind, id, name), movies, series, DateTimeOffset.UtcNow);

    private static ChannelItemInfo Movie(int tmdb) => new() { Id = "movie_" + tmdb, Name = "M" + tmdb, Type = ChannelItemType.Media };

    private static ChannelItemInfo Series(int tmdb) => new() { Id = "series_" + tmdb, Name = "S" + tmdb, Type = ChannelItemType.Folder };

    // ---------------------------------------------------------------- collections

    [Fact]
    public void Parse_BlankSpec_UsesVerifiedDefaults_IncludingMubiAndNetworks()
    {
        var defs = ProviderCollections.Parse("  ");
        Assert.Contains(defs, d => d.Kind == "provider" && d.TmdbId == 11 && d.Name == "MUBI");
        Assert.Contains(defs, d => d.Kind == "provider" && d.TmdbId == 8 && d.Name == "Netflix");
        var hbo = Assert.Single(defs, d => d.Kind == "network" && d.TmdbId == 49);
        Assert.False(hbo.HasMovies);
        Assert.Equal("coll_network_49", hbo.Key);
        Assert.Equal(defs.Count, defs.Select(d => d.Key).Distinct().Count());
    }

    [Fact]
    public void Parse_CustomSpec_SkipsCommentsMalformedAndDuplicates()
    {
        var defs = ProviderCollections.Parse("""
            # my services
            provider 11 MUBI
            PROVIDER 11 MUBI again
            network 49 HBO Originals
            bogus 1 X
            provider notanumber Y
            provider 0 Zero
            """);
        Assert.Equal(new[] { ("provider", 11, "MUBI"), ("network", 49, "HBO Originals") }, defs.Select(d => (d.Kind, d.TmdbId, d.Name)));
    }

    [Fact]
    public void BuildCollectionRows_OrdersByCollectionRank_CapsAndKeepsMovieTvParity()
    {
        var mubi = Snapshot("provider", 11, "MUBI", movies: new[] { 30, 10, 20 }, series: new[] { 7 });
        var hbo = Snapshot("network", 49, "HBO", movies: Array.Empty<int>(), series: new[] { 8, 7 });
        var movies = new List<ChannelItemInfo> { Movie(10), Movie(20), Movie(30), Movie(99), new() { Id = "orphan_abc", Name = "o", Type = ChannelItemType.Media } };
        var series = new List<ChannelItemInfo> { Series(7), Series(8), Series(9) };

        var movieRows = CuratedRows.BuildCollectionRows(movies, new[] { mubi, hbo }, isSeries: false, rowSize: 2);
        var movieRow = Assert.Single(movieRows);
        Assert.Equal("coll_provider_11", movieRow.Key);
        Assert.Equal("MUBI", movieRow.Title);
        Assert.Equal(new[] { "movie_30", "movie_10" }, movieRow.Items.Select(i => i.Id));

        var tvRows = CuratedRows.BuildCollectionRows(series, new[] { mubi, hbo }, isSeries: true, rowSize: 10);
        Assert.Equal(new[] { "coll_provider_11", "coll_network_49" }, tvRows.Select(r => r.Key));
        Assert.Equal(new[] { "series_8", "series_7" }, tvRows[1].Items.Select(i => i.Id));
    }

    // ---------------------------------------------------------------- rotation

    private static ShelfItem Item(string id) => new() { Id = id, Name = id, Type = "Movie" };

    private static RailCandidate Rail(string category, string title, string mediaType = "Movie")
        => new(category + "::" + (mediaType == "Movie" ? "movie" : "tv"), category, title, mediaType, new List<ShelfItem> { Item(category) });

    private static readonly IReadOnlyDictionary<string, int> Order = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [CuratedRows.KeyAvailableNow] = 0,
    };

    [Fact]
    public void Select_WatchedServiceOutranksUnwatchedServices_AndCapIsEnforced()
    {
        var rails = new List<RailCandidate>
        {
            Rail(CuratedRows.KeyAvailableNow, "Available now"),
            Rail("coll_provider_8", "Netflix"),
            Rail("coll_provider_11", "MUBI"),
            Rail("coll_provider_258", "Criterion Channel"),
            Rail("coll_network_49", "HBO", "Series"),
            Rail(CuratedRows.GenreKeyPrefix + "drama", "Drama"),
        };
        var profile = new TasteProfile(new Dictionary<string, double>(), 1.0, 0.0, 10)
        {
            CollectionWeights = new Dictionary<string, double> { ["coll_provider_11"] = 1.0 },
        };

        var picked = HomeRailSelector.Select(rails, profile, maxRails: 4, Order, maxCollectionRails: 1, rotationSeed: null);

        var collectionRails = picked.Where(r => r.Category.StartsWith("coll_", StringComparison.Ordinal)).ToList();
        Assert.Equal("coll_provider_11", Assert.Single(collectionRails).Category);
        Assert.Contains(picked, r => r.Category == CuratedRows.KeyAvailableNow);
        // Collections display after genres.
        Assert.True(picked.ToList().FindIndex(r => r.Category.StartsWith("coll_", StringComparison.Ordinal))
            > picked.ToList().FindIndex(r => r.Category.StartsWith(CuratedRows.GenreKeyPrefix, StringComparison.Ordinal)));
    }

    [Fact]
    public void Select_RotationSeed_IsStableWithinADay_AndRotatesEqualRailsAcrossDays()
    {
        var rails = Enumerable.Range(0, 20).Select(i => Rail(CuratedRows.GenreKeyPrefix + "g" + i, "G" + i)).ToList();
        var profile = TasteProfile.Empty;
        string Pick(int? seed) => string.Join(",", HomeRailSelector.Select(rails, profile, 5, Order, int.MaxValue, seed).Select(r => r.Key).OrderBy(k => k, StringComparer.Ordinal));

        var user = Guid.NewGuid();
        var day1 = PhantomLibraryShelvesController.RotationSeed(user, new DateTime(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc));
        var day1Later = PhantomLibraryShelvesController.RotationSeed(user, new DateTime(2026, 12, 13, 23, 0, 0, DateTimeKind.Utc));
        Assert.Equal(day1, day1Later);
        Assert.Equal(Pick(day1), Pick(day1Later));

        var distinct = Enumerable.Range(0, 10)
            .Select(d => Pick(PhantomLibraryShelvesController.RotationSeed(user, new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc).AddDays(d))))
            .Distinct()
            .Count();
        Assert.True(distinct > 1, "equal-affinity rails should rotate across days");

        // No seed: exactly the legacy deterministic order (first five by index).
        Assert.Equal(Pick(null), string.Join(",", rails.Take(5).Select(r => r.Key).OrderBy(k => k, StringComparer.Ordinal)));
    }

    [Fact]
    public void Select_TemperatureSampling_FavoursAffinity_ButStillExplores()
    {
        var rails = Enumerable.Range(0, 10).Select(i => Rail(CuratedRows.GenreKeyPrefix + "g" + i, "G" + i)).ToList();
        var profile = new TasteProfile(new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["G7"] = 1.0 }, 1, 0, 5);
        var picks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var seed = 0; seed < 400; seed++)
        {
            var chosen = Assert.Single(HomeRailSelector.Select(rails, profile, 1, Order, new RotationOptions(RotationSeed: seed, MinInterestRails: 1)));
            picks[chosen.Title] = picks.TryGetValue(chosen.Title, out var c) ? c + 1 : 1;
        }

        // exp(1.3/.35) vs 9 x exp(.3/.35): the favourite genre wins ~2/3 of draws, others the rest.
        Assert.InRange(picks["G7"], 200, 330);
        Assert.True(picks.Count >= 6, "unfamiliar genres should still be drawn sometimes");

        // Lower temperature = more exploitation.
        var cold = Enumerable.Range(0, 400).Count(seed =>
            HomeRailSelector.Select(rails, profile, 1, Order, new RotationOptions(RotationSeed: seed, Temperature: 0.1, MinInterestRails: 1)).Single().Title == "G7");
        Assert.True(cold > picks["G7"]);
    }

    [Fact]
    public void Select_PinsAlwaysShow_SpotlightsLeaveRoomForInterests()
    {
        var rails = new List<RailCandidate>
        {
            Rail(CuratedRows.KeyAvailableNow, "Available now"),
            Rail(CuratedRows.KeyAvailableNow, "Available now", "Series"),
            Rail(CuratedRows.KeyForYou, "For you"),
            Rail(CuratedRows.KeyTrending, "Trending"),
            Rail(CuratedRows.KeyPopular, "Popular"),
            Rail(CuratedRows.GenreKeyPrefix + "crime", "Crime"),
            Rail(CuratedRows.GenreKeyPrefix + "drama", "Drama"),
            Rail("coll_provider_11", "MUBI"),
        };
        var options = new RotationOptions(
            MaxCollectionRails: 0,                  // even with collections capped to zero...
            RotationSeed: 42,
            MinInterestRails: 2,
            PinnedKeys: new HashSet<string>(StringComparer.Ordinal) { "coll_provider_11::movie" });

        var picked = HomeRailSelector.Select(rails, TasteProfile.Empty, 5, Order, options);

        Assert.Equal(5, picked.Count);
        Assert.Equal("coll_provider_11::movie", picked[0].Key);            // ...a pin is kept, shown first
        Assert.Equal(2, picked.Count(r => r.Category.StartsWith(CuratedRows.GenreKeyPrefix, StringComparison.Ordinal)));
        Assert.Equal(2, picked.Count(r => r.Category is CuratedRows.KeyAvailableNow or CuratedRows.KeyForYou or CuratedRows.KeyTrending or CuratedRows.KeyPopular));
    }

    [Fact]
    public void RotationSeed_IsStableWithinAPeriod_AndChangesAcrossPeriods()
    {
        var user = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 13, 0, 30, 0, DateTimeKind.Utc);
        Assert.Equal(PhantomLibraryShelvesController.RotationSeed(user, t0, 12), PhantomLibraryShelvesController.RotationSeed(user, t0.AddHours(11), 12));
        Assert.NotEqual(PhantomLibraryShelvesController.RotationSeed(user, t0, 12), PhantomLibraryShelvesController.RotationSeed(user, t0.AddHours(12), 12));
        Assert.NotEqual(PhantomLibraryShelvesController.RotationSeed(user, t0, 12), PhantomLibraryShelvesController.RotationSeed(Guid.NewGuid(), t0, 12));
    }

    [Fact]
    public async Task PinStore_PinsUnpinsPerUser_InPluginMeta()
    {
        var store = new ShelfPinStore(_db);
        var honey = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.Empty(await store.GetAsync(honey, CancellationToken.None));

        await store.SetAsync(honey, "coll_provider_11::movie", true, CancellationToken.None);
        await store.SetAsync(honey, "genre_crime::tv", true, CancellationToken.None);
        await store.SetAsync(honey, "coll_provider_11::movie", true, CancellationToken.None);   // idempotent
        Assert.Equal(new[] { "coll_provider_11::movie", "genre_crime::tv" }, await store.GetAsync(honey, CancellationToken.None));
        Assert.Empty(await store.GetAsync(other, CancellationToken.None));

        await store.SetAsync(honey, "genre_crime::tv", false, CancellationToken.None);
        Assert.Equal(new[] { "coll_provider_11::movie" }, await store.GetAsync(honey, CancellationToken.None));
    }

    [Fact]
    public void HitMapper_ResolvesMovieAndSeriesGenres()
    {
        var movie = TmdbHitMapper.MapSearchHitToMetadata(Hit(1, "M") with { GenreIds = new[] { 80, 18 } }, "movie");
        Assert.Equal(new[] { "Crime", "Drama" }, movie.Genres);
        var series = TmdbHitMapper.MapSearchHitToMetadata(Hit(2, "S") with { GenreIds = new[] { 80, 10765, 999999 } }, "series");
        Assert.Equal(new[] { "Crime", "Sci-Fi & Fantasy" }, series.Genres);
        Assert.Null(TmdbHitMapper.MapSearchHitToMetadata(Hit(3, "N"), "series").Genres);
    }

    [Fact]
    public async Task GenreBackfill_FillsOnlyMissing_SeriesFromDetails_AndSkipsTitlesTmdbHasNoGenresFor()
    {
        await _db.UpsertCatalogueHitsAsync(new[]
        {
            TmdbHitMapper.MapSearchHitToMetadata(Hit(10, "No genres yet"), "series"),
            TmdbHitMapper.MapSearchHitToMetadata(Hit(11, "TMDB has none"), "series"),
            TmdbHitMapper.MapSearchHitToMetadata(Hit(12, "Already has") with { GenreIds = new[] { 35 } }, "series"),
        }, 2, DateTimeOffset.UtcNow, CancellationToken.None);
        var tmdb = new Mock<ITmdbClient>();
        tmdb.Setup(t => t.GetSeriesAsync(10, null, It.IsAny<CancellationToken>())).ReturnsAsync(SeriesDetails(10, "Crime", "Drama"));
        tmdb.Setup(t => t.GetSeriesAsync(11, null, It.IsAny<CancellationToken>())).ReturnsAsync(SeriesDetails(11));
        var worker = new GenreBackfillWorker(tmdb.Object, _db, NullLogger<GenreBackfillWorker>.Instance, () => new PluginConfiguration(), TimeSpan.Zero, TimeSpan.Zero);

        Assert.Equal(1, await worker.RunBatchAsync("series", CancellationToken.None));
        Assert.Equal(new[] { "Crime", "Drama" }, (await _db.GetTmdbMetadataAsync(10, "series", CancellationToken.None))!.Genres);
        Assert.Equal(new[] { "Comedy" }, (await _db.GetTmdbMetadataAsync(12, "series", CancellationToken.None))!.Genres);
        tmdb.Verify(t => t.GetSeriesAsync(12, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        // Second pass: nothing left to fill, and the genre-less title is not looked up again.
        Assert.Equal(0, await worker.RunBatchAsync("series", CancellationToken.None));
        tmdb.Verify(t => t.GetSeriesAsync(11, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static TmdbSeriesDetails SeriesDetails(int id, params string[] genres)
        => new(id, "S" + id, null, null, null, null, "2020-01-01", 7, 10, genres, "Returning Series", 1, 1, Array.Empty<string>(), null);

    [Theory]
    [InlineData("coll_provider_11::movie", "coll_provider_11", false, true)]
    [InlineData("genre_drama::tv", "genre_drama", true, true)]
    [InlineData("genre_drama", "", false, false)]
    [InlineData("genre_drama::music", "", false, false)]
    [InlineData("::tv", "", false, false)]
    public void TryParseRailKey(string key, string category, bool isSeries, bool ok)
    {
        Assert.Equal(ok, PhantomLibraryShelvesController.TryParseRailKey(key, out var c, out var s));
        if (ok)
        {
            Assert.Equal(category, c);
            Assert.Equal(isSeries, s);
        }
    }

    // ---------------------------------------------------------------- TMDB discover

    [Fact]
    public async Task DiscoverCollectionPage_Provider_UsesWatchProviderRegionAndMonetisation()
    {
        var handler = new JsonHandler("""{"page":2,"total_pages":27,"results":[{"id":1276031,"title":"Witches","original_title":"Witches","release_date":"2024-06-09"}]}""");
        var client = NewClient(handler);

        var page = await client.DiscoverCollectionPageAsync(false, "provider", 11, "us", 2, null, CancellationToken.None);

        Assert.Equal(27, page.TotalPages);
        Assert.Equal(1276031, Assert.Single(page.Hits).Id);
        var url = handler.LastUri!.ToString();
        Assert.StartsWith("https://tmdb.example.com/3/discover/movie?", url, StringComparison.Ordinal);
        Assert.Contains("with_watch_providers=11", url, StringComparison.Ordinal);
        Assert.Contains("watch_region=US", url, StringComparison.Ordinal);
        Assert.Contains("with_watch_monetization_types=flatrate|free|ads", url, StringComparison.Ordinal);
        Assert.Contains("page=2", url, StringComparison.Ordinal);
        Assert.Contains("sort_by=popularity.desc", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscoverCollectionPage_Network_IsTvOnly()
    {
        var handler = new JsonHandler("""{"page":1,"total_pages":14,"results":[{"id":1399,"name":"Game of Thrones"}]}""");
        var client = NewClient(handler);

        var movies = await client.DiscoverCollectionPageAsync(false, "network", 49, "US", 1, null, CancellationToken.None);
        Assert.Empty(movies.Hits);
        Assert.Null(handler.LastUri);

        var tv = await client.DiscoverCollectionPageAsync(true, "network", 49, "US", 1, null, CancellationToken.None);
        Assert.Equal("Game of Thrones", Assert.Single(tv.Hits).Title);
        Assert.Contains("/discover/tv?", handler.LastUri!.ToString(), StringComparison.Ordinal);
        Assert.Contains("with_networks=49", handler.LastUri!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("watch_region", handler.LastUri!.ToString(), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- refresher

    [Fact]
    public async Task Refresher_PagesToTheEnd_RecordsOrderedMembership_AndCataloguesTitles()
    {
        var tmdb = new Mock<ITmdbClient>(MockBehavior.Strict);
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(false, "provider", 11, "US", 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbDiscoverPage(new[] { Hit(3, "C"), Hit(1, "A") }, 2));
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(false, "provider", 11, "US", 2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbDiscoverPage(new[] { Hit(2, "B"), Hit(1, "A dup") }, 2));
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(true, "provider", 11, "US", 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbDiscoverPage(new[] { Hit(50, "Show") }, 1));
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(true, "network", 49, "US", 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbDiscoverPage(new[] { Hit(60, "HBO Show") }, 1));

        var store = new ProviderCollectionStore();
        var cfg = new PluginConfiguration { ProviderCollectionsSpec = "provider 11 MUBI\nnetwork 49 HBO" };
        var refresher = new ProviderCollectionRefresher(tmdb.Object, _db, store, NullLogger<ProviderCollectionRefresher>.Instance, () => cfg, TimeSpan.Zero, TimeSpan.Zero);

        await refresher.RefreshAllAsync(CancellationToken.None);

        Assert.True(store.TryGet("coll_provider_11", out var mubi));
        Assert.Equal(new[] { 3, 1, 2 }, mubi.MovieIds);
        Assert.Equal(new[] { 50 }, mubi.SeriesIds);
        Assert.Equal(0, mubi.RankOf(false, 3));
        Assert.Null(mubi.RankOf(true, 3));
        Assert.True(store.TryGet("coll_network_49", out var hbo));
        Assert.Empty(hbo.MovieIds);
        Assert.Equal(3, await _db.CountCatalogueItemsAsync("movie", ProviderCollections.SourceProviderCollection, CancellationToken.None));
        Assert.Equal(2, await _db.CountCatalogueItemsAsync("series", ProviderCollections.SourceProviderCollection, CancellationToken.None));

        // A removed collection disappears on the next refresh.
        cfg.ProviderCollectionsSpec = "provider 11 MUBI";
        await refresher.RefreshAllAsync(CancellationToken.None);
        Assert.False(store.TryGet("coll_network_49", out _));
    }

    [Fact]
    public async Task Refresher_OneFailingCollection_KeepsOthers()
    {
        var tmdb = new Mock<ITmdbClient>();
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(It.IsAny<bool>(), "provider", 8, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        tmdb.Setup(t => t.DiscoverCollectionPageAsync(It.IsAny<bool>(), "provider", 11, It.IsAny<string>(), 1, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TmdbDiscoverPage(new[] { Hit(1, "A") }, 1));
        var store = new ProviderCollectionStore();
        var cfg = new PluginConfiguration { ProviderCollectionsSpec = "provider 8 Netflix\nprovider 11 MUBI" };
        var refresher = new ProviderCollectionRefresher(tmdb.Object, _db, store, NullLogger<ProviderCollectionRefresher>.Instance, () => cfg, TimeSpan.Zero, TimeSpan.Zero);

        await refresher.RefreshAllAsync(CancellationToken.None);

        Assert.False(store.TryGet("coll_provider_8", out _));
        Assert.True(store.TryGet("coll_provider_11", out _));
    }

    // ---------------------------------------------------------------- search import

    [Theory]
    [InlineData("  Witches  ", "WITCHES")]
    [InlineData("mr  T  pity", "MR T PITY")]
    [InlineData("ab", null)]
    [InlineData("   ", null)]
    [InlineData("!!!", null)]
    public void NormaliseTerm(string raw, string? expected)
        => Assert.Equal(expected, SearchImportService.NormaliseTerm(raw));

    private (SearchImportService Service, Mock<ITmdbClient> Tmdb, Mock<IChannelItemRefreshManager> Refresh) NewImport(PluginConfiguration? cfg = null)
    {
        var tmdb = new Mock<ITmdbClient>();
        var refresh = new Mock<IChannelItemRefreshManager>();
        var config = cfg ?? new PluginConfiguration();
        var svc = new SearchImportService(tmdb.Object, _db, refresh.Object, new ChannelStateProvider(_db), NullLogger<SearchImportService>.Instance, () => config, () => DateTimeOffset.UtcNow);
        return (svc, tmdb, refresh);
    }

    [Fact]
    public async Task Import_WritesOnlyUnknownTitles_AndCreatesTheirItemsForMoviesAndSeries()
    {
        await _db.UpsertCatalogueHitsAsync(new[] { TmdbHitMapper.MapSearchHitToMetadata(Hit(100, "Known"), "movie") }, 2, DateTimeOffset.UtcNow, CancellationToken.None);
        var (svc, tmdb, refresh) = NewImport();
        tmdb.Setup(t => t.SearchMoviesAsync("WITCHES", null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Hit(100, "Known"), Hit(1276031, "Witches") });
        tmdb.Setup(t => t.SearchSeriesAsync("WITCHES", null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Hit(777, "Witches Show") });

        var result = (await svc.ImportAsync("Witches", TimeSpan.FromSeconds(10), CancellationToken.None))!;

        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.AlreadyKnown);
        Assert.NotNull(await _db.GetTmdbMetadataAsync(1276031, "movie", CancellationToken.None));
        Assert.NotNull(await _db.GetTmdbMetadataAsync(777, "series", CancellationToken.None));
        Assert.Equal(1, await _db.CountCatalogueItemsAsync("movie", SearchImportService.SourceUserSearch, CancellationToken.None));
        Assert.Equal(1, await _db.CountCatalogueItemsAsync("series", SearchImportService.SourceUserSearch, CancellationToken.None));
        refresh.Verify(r => r.RefreshChannelItemAsync(ChannelIds.Movies, "movie_1276031", It.Is<ChannelItemRefreshOptions>(o => o.ForceUpdate), It.IsAny<CancellationToken>()), Times.Once);
        refresh.Verify(r => r.RefreshChannelItemAsync(ChannelIds.Shows, "series_777", It.Is<ChannelItemRefreshOptions>(o => o.ForceUpdate), It.IsAny<CancellationToken>()), Times.Once);
        // The already-catalogued hit is not re-catalogued, but its Jellyfin item is still ensured
        // (this test has no library manager, so every hit counts as missing).
        Assert.Equal(1, await _db.CountCatalogueItemsAsync("movie", 2, CancellationToken.None));
        refresh.Verify(r => r.RefreshChannelItemAsync(ChannelIds.Movies, "movie_100", It.IsAny<ChannelItemRefreshOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Import_ConcurrentSameTerm_SharesOneTmdbSearch_AndDisabledDoesNothing()
    {
        var (svc, tmdb, _) = NewImport();
        var gate = new TaskCompletionSource<IReadOnlyList<TmdbSearchHit>>();
        tmdb.Setup(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).Returns(gate.Task);
        tmdb.Setup(t => t.SearchSeriesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TmdbSearchHit>());

        var a = svc.ImportAsync("Witches", TimeSpan.FromSeconds(5), CancellationToken.None);
        var b = svc.ImportAsync(" witches ", TimeSpan.FromSeconds(5), CancellationToken.None);
        gate.SetResult(new[] { Hit(5, "Witches") });
        var results = await Task.WhenAll(a, b);

        Assert.All(results, r => Assert.Equal(1, r!.Imported));
        tmdb.Verify(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>()), Times.Once);

        var (off, offTmdb, _) = NewImport(new PluginConfiguration { SearchImportEnabled = false });
        Assert.Null(await off.ImportAsync("Witches", TimeSpan.FromSeconds(1), CancellationToken.None));
        offTmdb.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Import_SlowTmdb_ReturnsAfterTheWait_ButFinishesInBackground()
    {
        var (svc, tmdb, refresh) = NewImport();
        var gate = new TaskCompletionSource<IReadOnlyList<TmdbSearchHit>>();
        tmdb.Setup(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).Returns(gate.Task);
        tmdb.Setup(t => t.SearchSeriesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TmdbSearchHit>());

        Assert.Null(await svc.ImportAsync("slow title", TimeSpan.FromMilliseconds(50), CancellationToken.None));
        gate.SetResult(new[] { Hit(9, "Slow Title") });

        for (var i = 0; i < 100 && await _db.GetTmdbMetadataAsync(9, "movie", CancellationToken.None) is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.NotNull(await _db.GetTmdbMetadataAsync(9, "movie", CancellationToken.None));
    }

    [Fact]
    public async Task Import_EverySearch_RecreatesMissingItems_ForAlreadyCatalogedHits()
    {
        // The Witches regression: catalogued on the first search, its Jellyfin item later removed
        // by core's channel refresh; later searches must recreate it, not skip it as "known".
        var tmdb = new Mock<ITmdbClient>();
        tmdb.Setup(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Hit(1276031, "Witches") });
        tmdb.Setup(t => t.SearchSeriesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TmdbSearchHit>());
        var refresh = new Mock<IChannelItemRefreshManager>();
        var library = new Mock<MediaBrowser.Controller.Library.ILibraryManager>();
        var itemId = Guid.NewGuid();
        library.Setup(l => l.GetNewItemId("movie_1276031" + ChannelIds.MoviesName + "16", typeof(MediaBrowser.Controller.Entities.Movies.Movie))).Returns(itemId);
        MediaBrowser.Controller.Entities.BaseItem? existing = null;
        library.Setup(l => l.GetItemById(itemId)).Returns(() => existing);
        var svc = new SearchImportService(tmdb.Object, _db, refresh.Object, new ChannelStateProvider(_db), NullLogger<SearchImportService>.Instance, () => new PluginConfiguration(), () => DateTimeOffset.UtcNow, library.Object);

        await svc.ImportAsync("witches", TimeSpan.FromSeconds(5), CancellationToken.None);   // imports + creates
        existing = new MediaBrowser.Controller.Entities.Movies.Movie { Id = itemId };
        await svc.ImportAsync("witches", TimeSpan.FromSeconds(5), CancellationToken.None);   // item present: nothing to do
        existing = null;                                                                        // removed by a channel refresh
        await svc.ImportAsync("witches", TimeSpan.FromSeconds(5), CancellationToken.None);   // recreated

        refresh.Verify(r => r.RefreshChannelItemAsync(ChannelIds.Movies, "movie_1276031", It.IsAny<ChannelItemRefreshOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        tmdb.Verify(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("GET", "/Users/8eb11ac199394621896c31d5cba4951c/Items", "searchTerm=witches", true, "witches")]
    [InlineData("GET", "/Items", "SearchTerm=witches&IncludeItemTypes=Movie", true, "witches")]
    [InlineData("GET", "/Search/Hints", "searchTerm=witches", true, "witches")]
    [InlineData("GET", "/Items", "searchTerm=witches", false, null)]
    [InlineData("POST", "/Items", "searchTerm=witches", true, null)]
    [InlineData("GET", "/Items/abc/Similar", "searchTerm=witches", true, null)]
    [InlineData("GET", "/Items", "ParentId=1", true, null)]
    public void Middleware_DetectsOnlyAuthenticatedSearches(string method, string path, string query, bool auth, string? expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString("?" + query);
        if (auth)
        {
            ctx.Request.Headers["Authorization"] = "MediaBrowser Token=\"x\"";
        }

        Assert.Equal(expected, SearchImportMiddleware.SearchTermOf(ctx.Request));
    }

    [Fact]
    public async Task Middleware_ImportsBeforeTheSearchRuns()
    {
        var (svc, tmdb, _) = NewImport();
        tmdb.Setup(t => t.SearchMoviesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Hit(42, "Answer") });
        tmdb.Setup(t => t.SearchSeriesAsync(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TmdbSearchHit>());
        var catalogued = false;
        var mw = new SearchImportMiddleware(
            async _ => catalogued = await _db.GetTmdbMetadataAsync(42, "movie", CancellationToken.None) is not null,
            svc,
            () => new PluginConfiguration());
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/Items";
        ctx.Request.QueryString = new QueryString("?searchTerm=answer");
        ctx.Request.Headers["X-Emby-Token"] = "x";

        await mw.InvokeAsync(ctx);

        Assert.True(catalogued);
    }

    // ---------------------------------------------------------------- helpers

    private static TmdbClient NewClient(HttpMessageHandler handler)
    {
        var keys = new Mock<ITmdbApiKeyProvider>();
        keys.Setup(k => k.GetApiKey()).Returns("k");
        keys.Setup(k => k.GetBaseUrl()).Returns("https://tmdb.example.com/3");
        return new TmdbClient(new HttpClient(handler), keys.Object);
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        private readonly string _body;

        public JsonHandler(string body) => _body = body;

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
        }
    }
}
