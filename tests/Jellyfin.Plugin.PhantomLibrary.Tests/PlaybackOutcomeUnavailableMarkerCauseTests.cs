using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// playback-outcome-unavailable-marker-cause-001 (ROI P12, day33 live evidence on dev
/// 29c2188f): the Materialiser's unavailable-marker gate used to return an untyped
/// <c>ErrorResult("Marked unavailable until …")</c>, which the playback-outcome classifier
/// matched against none of its keywords and filed under the catch-all
/// <c>plugin_host_error</c>. One real 0-candidate root failure therefore showed up as
/// 1×<c>no_candidate</c> + N×<c>plugin_host_error</c> over the 24h marker TTL.
///
/// Invariant: a known-unavailable negative-cache skip is never counted as an unclassified
/// plugin host error. The gate now returns a TYPED <see cref="MaterialisationStatus.Unavailable"/>
/// (marker untouched, message kept) which every consumer maps structurally:
/// playback outcome → <c>availability_abstain</c>, API → 422, item action → "unavailable".
/// </summary>
public sealed class PlaybackOutcomeUnavailableMarkerCauseTests : IDisposable
{
    private const int MovieTmdb = 1624329;
    private const int SeriesTmdb = 1624400;
    private const string Imdb = "tt1624329";
    private const string SeriesImdb = "tt1624400";

    private readonly string _dbPath;
    private readonly string _root;

    public PlaybackOutcomeUnavailableMarkerCauseTests()
    {
        var stamp = Guid.NewGuid().ToString("N");
        _dbPath = Path.Combine(Path.GetTempPath(), "phantom-unavail-cause-" + stamp + ".db");
        _root = Path.Combine(Path.GetTempPath(), "phantom-unavail-cause-root-" + stamp);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort
        }
    }

    // ------------------------------------------------------------------
    // End-to-end: real Materialiser driven through the real
    // PhantomMaterialisingMediaSourceProvider.OpenMediaSource, reproducing the
    // day33 trace (one 0-candidate root failure, then marker-gate re-attempts).
    // ------------------------------------------------------------------

    [Fact]
    public async Task OpenMediaSource_ZeroCandidateRootThenMarkerHits_RecordsOneNoCandidateThenAvailabilityAbstain_NeverPluginHostError()
    {
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        var harness = BuildMaterialiser(db, Array.Empty<MagnetCandidate>());
        var provider = BuildProvider(db, harness.Materialiser);
        var token = "phantom:movie_" + MovieTmdb;

        using var capture = new OutcomeCapture();

        // Attempt 1: the real 0-candidate root failure. Must stay no_candidate and
        // write the 24h marker (unchanged behaviour).
        var first = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.OpenMediaSource(token, new(), CancellationToken.None));
        Assert.Contains("No source candidate validated", first.Message, StringComparison.Ordinal);
        var markerAfterRoot = await ReadMarkerRowsAsync(MovieTmdb);
        var rootRow = Assert.Single(markerAfterRoot);
        var searchesAfterRoot = harness.Indexer.SearchCount;
        Assert.True(searchesAfterRoot > 0, "the root attempt must actually search the indexer");

        // Attempts 2..6: every re-attempt during the marker TTL hits the gate.
        for (var i = 0; i < 5; i++)
        {
            var hit = await Assert.ThrowsAsync<InvalidOperationException>(
                () => provider.OpenMediaSource(token, new(), CancellationToken.None));
            // The original failure still surfaces to the caller (no lost error surface).
            Assert.Contains("Marked unavailable until", hit.Message, StringComparison.Ordinal);
        }

        var movie = capture.For(PhantomFlowMetrics.ItemTypeMovie);
        Assert.Equal(6, movie.Count);
        Assert.Equal(1, movie.Count(c => c == PhantomFlowMetrics.CauseNoCandidate));
        Assert.Equal(5, movie.Count(c => c == PhantomFlowMetrics.CauseAvailabilityAbstain));
        Assert.DoesNotContain(PhantomFlowMetrics.CausePluginHostError, movie);
        Assert.All(capture.Flows(PhantomFlowMetrics.ItemTypeMovie), f => Assert.Equal(PhantomFlowMetrics.PlaybackFlowMaterialiseThenPlay, f));

        // Gate hits never search, never touch gostream, never rewrite the marker:
        // no retry storm, no new marker write, TTL/backoff unchanged.
        Assert.Equal(searchesAfterRoot, harness.Indexer.SearchCount);
        harness.Gostream.Verify(g => g.AddAsync(It.IsAny<GostreamAddRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(markerAfterRoot, await ReadMarkerRowsAsync(MovieTmdb));
        Assert.Equal(rootRow, Assert.Single(await ReadMarkerRowsAsync(MovieTmdb)));
        Assert.False(await db.IsMaterialiseInFlightAsync(MovieTmdb, "movie", -1, -1, CancellationToken.None));
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task OpenMediaSource_ActiveMarker_RecordsExactlyOneAvailabilityAbstain_ZeroPluginHostError(string type)
    {
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        await SeedSeriesAsync(db, SeriesTmdb);
        var harness = BuildMaterialiser(db, new[] { Candidate("LIVE") });
        var provider = BuildProvider(db, harness.Materialiser);

        var (tmdb, key, token, itemType) = type == "movie"
            ? (MovieTmdb, new UnavailableKey(MovieTmdb, Imdb, "movie", null, null), "phantom:movie_" + MovieTmdb, PhantomFlowMetrics.ItemTypeMovie)
            : (SeriesTmdb, new UnavailableKey(SeriesTmdb, SeriesImdb, "episode", 1, 2), "phantom:episode_" + SeriesTmdb + "_s01e02", PhantomFlowMetrics.ItemTypeEpisode);
        await db.MarkUnavailableAsync(key, TimeSpan.FromHours(24), CancellationToken.None);
        var markerBefore = await ReadMarkerRowsAsync(tmdb);

        using var capture = new OutcomeCapture();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.OpenMediaSource(token, new(), CancellationToken.None));

        Assert.StartsWith("Marked unavailable until", ex.Message, StringComparison.Ordinal);
        var causes = capture.For(itemType);
        Assert.Equal(new[] { PhantomFlowMetrics.CauseAvailabilityAbstain }, causes);
        Assert.DoesNotContain(PhantomFlowMetrics.CausePluginHostError, capture.All());
        Assert.Equal(0, harness.Indexer.SearchCount);
        Assert.Equal(markerBefore, await ReadMarkerRowsAsync(tmdb));
    }

    // ------------------------------------------------------------------
    // Classifier: Unavailable classified structurally; other causes preserved.
    // ------------------------------------------------------------------

    [Fact]
    public async Task OpenMediaSource_UnavailableStatus_ClassifiedFromStatusNotMessage()
    {
        // A message carrying NONE of the classifier's keywords: the cause must come
        // from Status=Unavailable alone (no new message-substring matching).
        using var db = await NewDbAsync();
        var materialiser = MockOutcome(MaterialisationOutcome.UnavailableResult("skip: negative cache hit"));
        var provider = BuildProvider(db, materialiser.Object);

        using var capture = new OutcomeCapture();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.OpenMediaSource("phantom:movie_777", new(), CancellationToken.None));

        Assert.Equal("skip: negative cache hit", ex.Message);
        Assert.Equal(new[] { PhantomFlowMetrics.CauseAvailabilityAbstain }, capture.For(PhantomFlowMetrics.ItemTypeMovie));
        materialiser.Verify(
            m => m.MaterialiseAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<MaterialiseTrigger>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task OpenMediaSource_SameMarkerTextAsUntypedError_IsStillCatchAllPluginHostError()
    {
        // Proves the fix is the TYPE, not the text: the identical marker message
        // carried as an untyped Error stays plugin_host_error (catch-all preserved).
        using var db = await NewDbAsync();
        var materialiser = MockOutcome(MaterialisationOutcome.ErrorResult(
            "Marked unavailable until 2026-12-05T12:25:47.0000000+00:00; skipping movie/777 s e"));
        var provider = BuildProvider(db, materialiser.Object);

        using var capture = new OutcomeCapture();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.OpenMediaSource("phantom:movie_777", new(), CancellationToken.None));

        Assert.Equal(new[] { PhantomFlowMetrics.CausePluginHostError }, capture.For(PhantomFlowMetrics.ItemTypeMovie));
    }

    [Fact]
    public async Task OpenMediaSource_UnrelatedErrorResult_IsPluginHostError()
    {
        using var db = await NewDbAsync();
        var materialiser = MockOutcome(MaterialisationOutcome.ErrorResult("database is locked"));
        var provider = BuildProvider(db, materialiser.Object);

        using var capture = new OutcomeCapture();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.OpenMediaSource("phantom:movie_778", new(), CancellationToken.None));

        Assert.Equal("database is locked", ex.Message);
        Assert.Equal(new[] { PhantomFlowMetrics.CausePluginHostError }, capture.For(PhantomFlowMetrics.ItemTypeMovie));
    }

    [Fact]
    public async Task OpenMediaSource_GenuineHostException_IsPluginHostError()
    {
        using var db = await NewDbAsync();
        var materialiser = new Mock<IMaterialiser>(MockBehavior.Strict);
        materialiser
            .Setup(m => m.MaterialiseAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<MaterialiseTrigger>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("host blew up"));
        var provider = BuildProvider(db, materialiser.Object);

        using var capture = new OutcomeCapture();
        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.OpenMediaSource("phantom:movie_779", new(), CancellationToken.None));

        Assert.Equal(new[] { PhantomFlowMetrics.CausePluginHostError }, capture.For(PhantomFlowMetrics.ItemTypeMovie));
    }

    // ------------------------------------------------------------------
    // Materialiser unit: marker hit → typed Unavailable, expiry kept, marker unchanged.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Materialiser_MarkerHit_ReturnsTypedUnavailable_WithExpiry_MarkerUnchanged()
    {
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        var harness = BuildMaterialiser(db, new[] { Candidate("LIVE") });
        var key = new UnavailableKey(MovieTmdb, Imdb, "movie", null, null);
        await db.MarkUnavailableAsync(key, TimeSpan.FromHours(24), CancellationToken.None);
        var expiry = await db.IsMarkedUnavailableAsync(key, CancellationToken.None);
        Assert.True(expiry.HasValue);
        var before = await ReadMarkerRowsAsync(MovieTmdb);

        var outcome = await harness.Materialiser.MaterialiseAsync(MovieTmdb, "movie", null, null, MaterialiseTrigger.Play, CancellationToken.None);

        Assert.Equal(MaterialisationStatus.Unavailable, outcome.Status);
        Assert.NotNull(outcome.Error);
        Assert.Contains("Marked unavailable until " + expiry!.Value.ToString("O"), outcome.Error, StringComparison.Ordinal);
        Assert.Contains("movie/" + MovieTmdb, outcome.Error, StringComparison.Ordinal);
        Assert.Null(outcome.FusePath);
        Assert.Equal(before, await ReadMarkerRowsAsync(MovieTmdb));
        Assert.Equal(expiry, await db.IsMarkedUnavailableAsync(key, CancellationToken.None));
        Assert.Equal(0, harness.Indexer.SearchCount);
        Assert.False(await db.IsMaterialiseInFlightAsync(MovieTmdb, "movie", -1, -1, CancellationToken.None));
        Assert.Null(await db.GetMaterialisedStateAsync(MovieTmdb, "movie", -1, -1, CancellationToken.None));
    }

    [Fact]
    public async Task Materialiser_ZeroCandidates_StillUntypedErrorWithNoCandidateText()
    {
        // The real 0-candidate root failure keeps its existing shape (Error + "No source
        // candidate validated"), which the classifier files as no_candidate.
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        var harness = BuildMaterialiser(db, Array.Empty<MagnetCandidate>());

        var outcome = await harness.Materialiser.MaterialiseAsync(MovieTmdb, "movie", null, null, MaterialiseTrigger.Play, CancellationToken.None);

        Assert.Equal(MaterialisationStatus.Error, outcome.Status);
        Assert.Contains("No source candidate validated", outcome.Error, StringComparison.Ordinal);
        Assert.Single(await ReadMarkerRowsAsync(MovieTmdb));
    }

    [Fact]
    public void UnavailableResult_Factory_IsTypedAndKeepsMessage()
    {
        var outcome = MaterialisationOutcome.UnavailableResult("Marked unavailable until X");
        Assert.Equal(MaterialisationStatus.Unavailable, outcome.Status);
        Assert.Equal("Marked unavailable until X", outcome.Error);
        Assert.Null(outcome.FusePath);
        Assert.Null(outcome.StubPath);
    }

    // ------------------------------------------------------------------
    // Status consumers: API 422, item action "unavailable", source manager.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Api_Materialise_MarkerHit_Returns422WithUnavailableOutcome()
    {
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        var itemId = Guid.NewGuid();
        var harness = BuildMaterialiser(db, new[] { Candidate("LIVE") }, ChannelLibraryManager(itemId, "movie_" + MovieTmdb));
        await db.MarkUnavailableAsync(new UnavailableKey(MovieTmdb, Imdb, "movie", null, null), TimeSpan.FromHours(24), CancellationToken.None);
        var controller = BuildController(db, harness);

        var result = await controller.Materialise(itemId, MaterialiseTrigger.Manual, CancellationToken.None);

        var unprocessable = Assert.IsType<UnprocessableEntityObjectResult>(result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, unprocessable.StatusCode);
        var body = Assert.IsType<MaterialisationOutcome>(unprocessable.Value);
        Assert.Equal(MaterialisationStatus.Unavailable, body.Status);
        Assert.StartsWith("Marked unavailable until", body.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_Materialise_UntypedError_StillReturns500()
    {
        using var db = await NewDbAsync();
        var itemId = Guid.NewGuid();
        var materialiser = new Mock<IMaterialiser>(MockBehavior.Strict);
        materialiser.Setup(m => m.MaterialiseAsync(itemId, MaterialiseTrigger.Manual, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MaterialisationOutcome.ErrorResult("database is locked"));
        var controller = BuildController(db, materialiser.Object);

        var result = await controller.Materialise(itemId, MaterialiseTrigger.Manual, CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, obj.StatusCode);
    }

    [Fact]
    public async Task ItemAction_Materialise_MarkerHit_ReportsUnavailableCode_WithMessage()
    {
        using var db = await NewDbAsync();
        await SeedMovieAsync(db, MovieTmdb);
        var itemId = Guid.NewGuid();
        var (libMgr, item) = ChannelLibraryManagerWithItem(itemId, "movie_" + MovieTmdb);
        var harness = BuildMaterialiser(db, new[] { Candidate("LIVE") }, libMgr);
        await db.MarkUnavailableAsync(new UnavailableKey(MovieTmdb, Imdb, "movie", null, null), TimeSpan.FromHours(24), CancellationToken.None);
        var actions = new PhantomItemActionProvider(BuildSourceManager(db, harness), harness.Materialiser);

        var result = await actions.InvokeAsync(item, null!, PhantomItemActionProvider.MaterialiseActionId, new ItemActionRequest(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("unavailable", result.Code);
        Assert.StartsWith("Marked unavailable until", result.Message, StringComparison.Ordinal);
        Assert.True(result.RefreshItem);
    }

    [Fact]
    public void SourceManager_FromOutcome_Unavailable_IsNonRetryingFailureWithMessage()
    {
        // MaterialiseCandidate / ResetCurrent consumers: Unavailable is a terminal
        // failure (not InFlight, not Success) and keeps the human-readable reason.
        var result = PhantomSourceOperationResult.FromOutcome(
            MaterialisationOutcome.UnavailableResult("Marked unavailable until X"),
            new PhantomSourceCandidateDto
            {
                Magnet = "magnet:?xt=urn:btih:LIVE",
                InfoHash = "LIVE",
                Indexer = "test",
                Seeders = 50,
                Size = 5L * 1024 * 1024 * 1024,
                Rank = 0,
                IsCurrent = false,
                IsRejected = false,
            });

        Assert.Equal(PhantomSourceOperationStatus.Error, result.Status);
        Assert.Equal("materialise_failed", result.Code);
        Assert.Equal("Marked unavailable until X", result.Message);
        Assert.Equal(MaterialisationStatus.Unavailable, result.Outcome!.Status);
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private sealed record MaterialiserHarness(
        Materialiser Materialiser,
        Mock<IGostreamClient> Gostream,
        CountingIndexer Indexer,
        MagnetSelector Selector,
        TmdbExternalIdResolver ExternalIds,
        Mock<IChannelItemRefreshManager> Refresh,
        Mock<ILibraryManager> LibraryManager,
        PluginConfiguration Config);

    private async Task<PhantomDb> NewDbAsync()
    {
        var db = new PhantomDb(_dbPath);
        await db.SetMetaAsync("__init__", "1", CancellationToken.None);
        return db;
    }

    private static async Task SeedMovieAsync(PhantomDb db, int tmdb)
    {
        await db.UpsertTmdbMetadataAsync(new TmdbMetadataRow(
            TmdbId: tmdb, Type: "movie", Title: "Test Movie", Year: 2020,
            Overview: null, PosterUrl: null, BackdropUrl: null,
            Genres: null, OfficialRating: null, CommunityRating: null,
            OriginalTitle: null, FetchedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await db.SetImdbIdAsync(tmdb, "movie", Imdb, CancellationToken.None);
    }

    private static async Task SeedSeriesAsync(PhantomDb db, int tmdb)
    {
        await db.UpsertTmdbMetadataAsync(new TmdbMetadataRow(
            TmdbId: tmdb, Type: "series", Title: "Test Show", Year: 2020,
            Overview: null, PosterUrl: null, BackdropUrl: null,
            Genres: null, OfficialRating: null, CommunityRating: null,
            OriginalTitle: null, FetchedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await db.SetImdbIdAsync(tmdb, "series", SeriesImdb, CancellationToken.None);
    }

    private static MagnetCandidate Candidate(string hash)
        => new("magnet:?xt=urn:btih:" + hash, hash, 5L * 1024 * 1024 * 1024, 50, "test") { Title = "Test Movie 2020 1080p" };

    private MaterialiserHarness BuildMaterialiser(PhantomDb db, MagnetCandidate[] magnets, Mock<ILibraryManager>? libMgr = null)
    {
        var fusePath = Path.Combine(_root, "movie.mkv");
        File.WriteAllText(fusePath, "x");
        var gostream = new Mock<IGostreamClient>(MockBehavior.Loose);
        gostream.Setup(g => g.ValidateAsync(It.IsAny<GostreamValidateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GostreamValidateRequest req, CancellationToken _) => new GostreamValidateResult
            {
                Status = "valid",
                Hash = "abc",
                SelectedFile = new GostreamSelectedFile { Id = 0, Path = "movie.mkv", Size = 100 },
                ValidationSessionId = req.ValidationSessionId,
            });
        gostream.Setup(g => g.AddAsync(It.IsAny<GostreamAddRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GostreamAddResult { StubPath = "/stub/movie.mkv", FusePath = fusePath, Hash = "abc", Size = 100 });

        var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Loose);
        refresh.Setup(r => r.RefreshChannelItemAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ChannelItemRefreshOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cfg = new PluginConfiguration
        {
            FusePathWaitTimeoutSeconds = 1,
            FusePathPollIntervalMilliseconds = 50,
            UnavailableRetryAfterHours = 24,
            MagnetCacheTtlHours = 24,
            MaterialiseInFlightStaleMinutes = 10,
            SourcePickerPreset = "test",
            MinSeeders = 1,
            MinSizeGb1080p = 1,
            MinSizeGb4K = 1,
        };
        var indexer = new CountingIndexer(magnets);
        var selector = new MagnetSelector(
            new IIndexerClient[] { indexer },
            new QualityScorer(NullLogger<QualityScorer>.Instance),
            NullLogger<MagnetSelector>.Instance,
            () => cfg);
        var tmdb = new Mock<ITmdbClient>(MockBehavior.Strict);
        var externalIds = new TmdbExternalIdResolver(db, tmdb.Object, NullLogger<TmdbExternalIdResolver>.Instance);
        libMgr ??= new Mock<ILibraryManager>(MockBehavior.Loose);

        var materialiser = new Materialiser(
            libMgr.Object,
            db,
            gostream.Object,
            selector,
            externalIds,
            refresh.Object,
            new ChannelStateProvider(db),
            NullLogger<Materialiser>.Instance,
            () => cfg,
            new MagnetCacheBuilder(db, selector, externalIds, NullLogger<MagnetCacheBuilder>.Instance));
        return new MaterialiserHarness(materialiser, gostream, indexer, selector, externalIds, refresh, libMgr, cfg);
    }

    private PhantomMaterialisingMediaSourceProvider BuildProvider(PhantomDb db, IMaterialiser materialiser)
    {
        var encoder = new Mock<IMediaEncoder>(MockBehavior.Loose);
        encoder.Setup(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaInfo { MediaStreams = new List<MediaStream>() });
        return new PhantomMaterialisingMediaSourceProvider(
            db,
            materialiser,
            encoder.Object,
            NullLogger<PhantomMaterialisingMediaSourceProvider>.Instance,
            () => new PluginConfiguration { FusePathWaitTimeoutSeconds = 1, FusePathPollIntervalMilliseconds = 50 });
    }

    private static Mock<IMaterialiser> MockOutcome(MaterialisationOutcome outcome)
    {
        var materialiser = new Mock<IMaterialiser>(MockBehavior.Strict);
        materialiser
            .Setup(m => m.MaterialiseAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), MaterialiseTrigger.Play, It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);
        return materialiser;
    }

    private static (Mock<ILibraryManager> LibMgr, MediaBrowser.Controller.Entities.Movies.Movie Item) ChannelLibraryManagerWithItem(Guid itemId, string externalId)
    {
        // Video.SourceType consults a static IRecordingsManager; stub it so it doesn't NRE.
        var recordings = new Mock<MediaBrowser.Controller.LiveTv.IRecordingsManager>(MockBehavior.Loose);
        recordings.Setup(r => r.GetActiveRecordingInfo(It.IsAny<string>())).Returns((MediaBrowser.Controller.LiveTv.ActiveRecordingInfo?)null);
        MediaBrowser.Controller.Entities.Video.RecordingsManager = recordings.Object;

        var item = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = itemId,
            Name = "x",
            ExternalId = externalId,
            ChannelId = ChannelIds.For(ChannelStateProvider.KindMovies),
        };
        var libMgr = new Mock<ILibraryManager>(MockBehavior.Loose);
        libMgr.Setup(l => l.GetItemById(itemId)).Returns(item);
        return (libMgr, item);
    }

    private static Mock<ILibraryManager> ChannelLibraryManager(Guid itemId, string externalId)
        => ChannelLibraryManagerWithItem(itemId, externalId).LibMgr;

    private static PhantomSourceManager BuildSourceManager(PhantomDb db, MaterialiserHarness h)
        => new(db, h.Selector, h.Materialiser, h.Gostream.Object, h.ExternalIds, h.Refresh.Object, new ChannelStateProvider(db), () => h.Config);

    private static PhantomLibraryController BuildController(PhantomDb db, MaterialiserHarness h)
        => BuildController(db, h.Materialiser, BuildSourceManager(db, h), h.LibraryManager.Object);

    private static PhantomLibraryController BuildController(PhantomDb db, IMaterialiser materialiser)
    {
        var cfg = new PluginConfiguration();
        var selector = new MagnetSelector(Array.Empty<IIndexerClient>(), new QualityScorer(NullLogger<QualityScorer>.Instance), NullLogger<MagnetSelector>.Instance, () => cfg);
        var externalIds = new TmdbExternalIdResolver(db, new Mock<ITmdbClient>(MockBehavior.Strict).Object, NullLogger<TmdbExternalIdResolver>.Instance);
        var sourceManager = new PhantomSourceManager(
            db, selector, materialiser, new Mock<IGostreamClient>().Object, externalIds,
            new Mock<IChannelItemRefreshManager>().Object, new ChannelStateProvider(db), () => cfg);
        return BuildController(db, materialiser, sourceManager, new Mock<ILibraryManager>().Object);
    }

    private static PhantomLibraryController BuildController(PhantomDb db, IMaterialiser materialiser, PhantomSourceManager sourceManager, ILibraryManager libMgr)
    {
        var paths = new Mock<IApplicationPaths>(MockBehavior.Loose);
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(Path.GetTempPath());
        return new PhantomLibraryController(
            materialiser,
            new Mock<IMaterialisationQueue>(MockBehavior.Loose).Object,
            new Mock<IGostreamClient>(MockBehavior.Loose).Object,
            paths.Object,
            new Mock<IUserManager>(MockBehavior.Loose).Object,
            db,
            sourceManager,
            new Mock<IFavouriteRecommendationIngestor>(MockBehavior.Loose).Object,
            libMgr);
    }

    /// <summary>Reads every unavailable_marker row for a tmdb id verbatim (marked_at + retry_after).</summary>
    private async Task<List<string>> ReadMarkerRowsAsync(int tmdb)
    {
        var rows = new List<string>();
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tmdb_id, imdb_id, type, season, episode, marked_at, retry_after FROM unavailable_marker WHERE tmdb_id=$t ORDER BY season, episode;";
        cmd.Parameters.AddWithValue("$t", tmdb);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var cols = new object[r.FieldCount];
            r.GetValues(cols);
            rows.Add(string.Join("|", cols.Select(c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    private sealed class CountingIndexer : IIndexerClient
    {
        private readonly MagnetCandidate[] _magnets;
        private int _searchCount;

        public CountingIndexer(IEnumerable<MagnetCandidate> magnets) { _magnets = magnets.ToArray(); }

        public string Name => "counting";
        public bool IsEnabled => true;
        public int SearchCount => Volatile.Read(ref _searchCount);

        public Task<IReadOnlyList<IndexerCandidate>> SearchAsync(IndexerQuery query, CancellationToken ct)
        {
            Interlocked.Increment(ref _searchCount);
            return Task.FromResult<IReadOnlyList<IndexerCandidate>>(_magnets.Select(m => new IndexerCandidate
            {
                Title = m.Title ?? "Test Movie 2020 1080p",
                Magnet = m.Magnet,
                InfoHash = m.InfoHash,
                Size = m.Size,
                Seeders = m.Seeders,
                IndexerName = m.Indexer,
            }).ToArray());
        }
    }

    /// <summary>Captures phantom_playback_outcome_total measurements from the real meter.</summary>
    private sealed class OutcomeCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Flow, string ItemType, string Cause)> _records = new();

        public OutcomeCapture()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == PhantomFlowMetrics.MeterName && instrument.Name == "phantom_playback_outcome_total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? flow = null, itemType = null, cause = null;
                foreach (var t in tags)
                {
                    switch (t.Key)
                    {
                        case "flow": flow = t.Value as string; break;
                        case "item_type": itemType = t.Value as string; break;
                        case "cause": cause = t.Value as string; break;
                    }
                }

                lock (_records)
                {
                    for (var i = 0; i < value; i++)
                    {
                        _records.Add((flow!, itemType!, cause!));
                    }
                }
            });
            _listener.Start();
        }

        public List<string> For(string itemType)
        {
            lock (_records) { return _records.Where(r => r.ItemType == itemType).Select(r => r.Cause).ToList(); }
        }

        public List<string> Flows(string itemType)
        {
            lock (_records) { return _records.Where(r => r.ItemType == itemType).Select(r => r.Flow).ToList(); }
        }

        public List<string> All()
        {
            lock (_records) { return _records.Select(r => r.Cause).ToList(); }
        }

        public void Dispose() => _listener.Dispose();
    }
}
