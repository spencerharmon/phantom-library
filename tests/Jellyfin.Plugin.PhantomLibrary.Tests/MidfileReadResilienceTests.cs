using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Helpers;
using Jellyfin.Api.Middleware;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Playback;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// p12b-midfile-read-resilience (ROI P12b outcome 2) red-before/green-after
/// regression, movie AND episode, against a controllable fixture:
/// a REAL Kestrel host on loopback running Jellyfin's REAL
/// <see cref="ExceptionMiddleware"/> and REAL
/// <see cref="FileStreamResponseHelpers.GetStaticFileResult"/> (PhysicalFileResult,
/// range processing, SendFileAsync) over real files, with a fault injector that
/// makes the demanded mid-file read fail exactly like gostream FUSE does
/// (IOException "Connection timed out" = ETIMEDOUT, gostream
/// docs/read-range-contract.md), a scripted gostream <c>last_read_outcome</c>, and
/// the REAL PhantomDb / PhantomSourceManager / Materialiser candidate path.
/// Without the plugin filter the mid-file request is the live scenario-52 shape:
/// untyped HTTP 500 "Error processing request.".
/// </summary>
public sealed class MidfileReadResilienceTests : IAsyncLifetime
{
    private const int MovieTmdb = 81001;
    private const int SeriesTmdb = 81002;
    private const int FileSize = 24 * 1024 * 1024;
    private const long MidOffset = 12L * 1024 * 1024;
    private const string CurrentHash = "1111111111111111111111111111111111111111";
    private const string AltHash = "2222222222222222222222222222222222222222";
    private static readonly Guid MovieItemId = Guid.Parse("5d1f1c2a-0000-4000-8000-00000000a001");
    private static readonly Guid EpisodeItemId = Guid.Parse("5d1f1c2a-0000-4000-8000-00000000a002");
    private static readonly Guid LibraryItemId = Guid.Parse("5d1f1c2a-0000-4000-8000-00000000a003");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p12b-midfile-" + Guid.NewGuid().ToString("N"));
    private string _dbPath = string.Empty;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "phantom.db");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best-effort
        }

        return Task.CompletedTask;
    }

    public static TheoryData<string> Kinds => new() { "movie", "episode" };

    // ---------------------------------------------------------------- red baseline

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Baseline_WithoutFilter_MidfileReadIsUntyped500(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: false, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        // The live scenario-52 shape: untyped 500, Jellyfin's plain-text error body written
        // into a response whose Content-Length the PhysicalFileResult already set to the
        // range length (live log: "Content-Length mismatch: too few bytes written (25 of
        // 1048576)") — so the client sees either that text or a premature end.
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        Assert.False(resp.Headers.Contains(MidfileReadResilienceFilter.CauseHeader));
        Assert.Equal(65536, resp.Content.Headers.ContentLength);
        try
        {
            Assert.StartsWith("Error processing request.", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        catch (HttpRequestException)
        {
            // premature end of the 25-of-65536 body
        }
    }

    // ---------------------------------------------------------------- green behaviour

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task HeadAndHealthyMiddle_PassThroughByteExact(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different);

        using var head = await rig.GetRangeAsync(0, 1048575);
        using var mid = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.PartialContent, head.StatusCode);
        Assert.Equal(rig.Current.AsSpan(0, 1048576).ToArray(), await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.PartialContent, mid.StatusCode);
        Assert.Equal(rig.Current.AsSpan((int)MidOffset, 65536).ToArray(), await mid.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, rig.Gostream.LookupCount);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DeadSwarm_ByteIdenticalAlternate_ServesSameOffsetFromNewCandidate(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Identical);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        rig.Gostream.Script(CurrentHash, "no_progress");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal($"bytes {MidOffset}-{MidOffset + 65535}/{FileSize}", resp.Content.Headers.GetValues("Content-Range").Single());
        Assert.Equal(rig.Alt.AsSpan((int)MidOffset, 65536).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        await rig.AssertSwitchedAsync();
        Assert.Equal("midfile_no_progress", (await rig.CurrentFailureAsync())?.Reason);

        // A later range from the player's stale URL (old path) keeps resuming on the new source.
        using var later = await rig.GetRangeAsync(MidOffset + 65536, 65535);
        Assert.Equal(HttpStatusCode.PartialContent, later.StatusCode);
        Assert.Equal(rig.Alt.AsSpan((int)MidOffset + 65536, 65536).ToArray(), await later.Content.ReadAsByteArrayAsync());
        Assert.True(await rig.Outcomes.WaitForAsync(rig.ItemType, MidfileReadRecoveryService.CauseRecoveredSwitched, 1));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DeadSwarm_DifferentEncodingAlternate_SwitchesAndAsksReopenNeverSplices(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        rig.Gostream.Script(CurrentHash, "no_progress");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal("midfile_source_switched", resp.Headers.GetValues(MidfileReadResilienceFilter.CauseHeader).Single());
        var body = await rig.BodyAsync(resp);
        Assert.Equal("midfile_source_switched", body.Cause);
        Assert.Equal("no_progress", body.EngineCause);
        Assert.True(body.Reopen);
        Assert.Equal(MidOffset, body.RangeStart);
        await rig.AssertSwitchedAsync();

        // The stale URL is fenced: never another file's bytes at the old offset.
        using var stale = await rig.GetRangeAsync(MidOffset + 65536, 65535);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // Reopen (PlaybackInfo now resolves the new FUSE path): same offset plays from the new candidate.
        rig.ReopenOnto(rig.AltPath);
        using var reopened = await rig.GetRangeAsync(MidOffset, 65535);
        Assert.Equal(HttpStatusCode.PartialContent, reopened.StatusCode);
        Assert.Equal(rig.Alt.AsSpan((int)MidOffset, 65536).ToArray(), await reopened.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DeadSwarm_NoAlternate_TypedNoAlternateAndCurrentKept(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.None);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        rig.Gostream.Script(CurrentHash, "no_progress");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("midfile_no_alternate", resp.Headers.GetValues(MidfileReadResilienceFilter.CauseHeader).Single());
        Assert.NotNull(resp.Headers.RetryAfter);
        var body = await rig.BodyAsync(resp);
        Assert.True(body.Retryable);
        Assert.False(body.Reopen);
        await rig.AssertNotSwitchedAsync();
        Assert.Null(await rig.CurrentFailureAsync());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task SlowButProgressing_RetriedOnSameSource_SucceedsByteExactWithoutSwitch(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset, times: 1);
        rig.Gostream.Script(CurrentHash, "progressing_slow");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal(rig.Current.AsSpan((int)MidOffset, 65536).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        await rig.AssertNotSwitchedAsync();
        Assert.True(await rig.Outcomes.WaitForAsync(rig.ItemType, MidfileReadRecoveryService.CauseRecovered, 1));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task SlowPastBudget_Typed503RetryAfter_NoSwitch(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different, retryBudgetSeconds: 0);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        rig.Gostream.Script(CurrentHash, "progressing_slow");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("midfile_slow", resp.Headers.GetValues(MidfileReadResilienceFilter.CauseHeader).Single());
        Assert.Equal(TimeSpan.FromSeconds(5), resp.Headers.RetryAfter?.Delta);
        Assert.Equal("progressing_slow", (await rig.BodyAsync(resp)).EngineCause);
        await rig.AssertNotSwitchedAsync();
    }

    [Theory]
    [InlineData("movie", "absent")]
    [InlineData("episode", "absent")]
    [InlineData("movie", "stale")]
    [InlineData("episode", "other_range")]
    [InlineData("movie", "contract_unavailable")]
    public async Task UnknownEngineEvidence_NeverSwitches_TypedUnknownAfterOneRetry(string kind, string evidence)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        switch (evidence)
        {
            case "stale":
                rig.Gostream.Script(CurrentHash, "no_progress", observedAt: DateTimeOffset.UtcNow.AddMinutes(-5));
                break;
            case "other_range":
                // Another handle's demand, outside the readahead tolerance of this range.
                rig.Gostream.Script(CurrentHash, "no_progress", offset: MidOffset + MidfileReadRecoveryService.OffsetToleranceBytes + 1);
                break;
            case "contract_unavailable":
                rig.Gostream.ContractUnavailable = true;
                break;
        }

        using var resp = await rig.GetRangeAsync(MidOffset, 65535);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("midfile_unknown", resp.Headers.GetValues(MidfileReadResilienceFilter.CauseHeader).Single());
        Assert.Null((await rig.BodyAsync(resp)).EngineCause);
        Assert.Equal(2, rig.Faults.Hits(rig.CurrentPath));
        await rig.AssertNotSwitchedAsync();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task FailureAfterResponseStarted_RecordedTruncated_NextRangeGetsRecoveredSource(string kind)
    {
        await using var rig = await Rig.StartAsync(this, kind, withFilter: true, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset, partialBytes: 4096);
        rig.Gostream.Script(CurrentHash, "no_progress");
        var before = rig.Outcomes.Count(rig.ItemType, MidfileReadRecoveryService.CauseTruncated);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var resp = await rig.GetRangeAsync(MidOffset, 65535);
            await resp.Content.ReadAsByteArrayAsync();
        });

        await rig.AssertSwitchedAsync();
        Assert.True(await rig.Outcomes.WaitForAsync(rig.ItemType, MidfileReadRecoveryService.CauseTruncated, before + 1));
        using var next = await rig.GetRangeAsync(MidOffset, 65535);
        Assert.Equal(HttpStatusCode.Conflict, next.StatusCode);
        Assert.True((await rig.BodyAsync(next)).Reopen);
    }

    [Fact]
    public async Task NonPhantomLibraryItem_IsUntouched()
    {
        await using var rig = await Rig.StartAsync(this, "movie", withFilter: true, alternate: AltContent.Different);
        rig.Faults.Fail(rig.CurrentPath, MidOffset);
        rig.Gostream.Script(CurrentHash, "no_progress");

        using var resp = await rig.GetRangeAsync(MidOffset, 65535, LibraryItemId);

        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        Assert.Equal(0, rig.Gostream.LookupCount);
        await rig.AssertNotSwitchedAsync();
    }

    // ---------------------------------------------------------------- wiring + client contract

    [Fact]
    public void PluginRegistrator_AddsFilterToJellyfinMvcOptions()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, new Mock<IServerApplicationHost>().Object);
        Assert.Contains(services, d => d.ServiceType == typeof(MidfileReadRecoveryService));
        Assert.Contains(services, d => d.ServiceType == typeof(MidfileReadResilienceFilter));
        var setup = services.Single(d => d.ServiceType == typeof(IConfigureOptions<MvcOptions>)
                                         && d.ImplementationType == typeof(MidfileReadResilienceMvcSetup));
        var options = new MvcOptions();
        ((IConfigureOptions<MvcOptions>)Activator.CreateInstance(setup.ImplementationType!)!).Configure(options);
        var filter = Assert.IsType<Microsoft.AspNetCore.Mvc.ServiceFilterAttribute>(Assert.Single(options.Filters));
        Assert.Equal(typeof(MidfileReadResilienceFilter), filter.ServiceType);
    }

    [Theory]
    [InlineData(200, "{\"hash\":\"h\",\"last_read_outcome\":{\"cause\":\"no_progress\",\"file_id\":2,\"offset\":3145851,\"length\":65536,\"bytes\":0,\"observed_at\":\"2026-01-01T00:00:00Z\"}}", "Answered", true, "no_progress")]
    [InlineData(404, "{\"error\":\"torrent_not_found\",\"last_read_outcome\":{\"cause\":\"not_loaded\",\"offset\":0,\"observed_at\":\"2026-01-01T00:00:00Z\"}}", "Answered", false, "not_loaded")]
    [InlineData(200, "{\"hash\":\"h\",\"last_read_outcome\":null}", "Answered", true, null)]
    [InlineData(404, "404 page not found", "ContractUnavailable", false, null)]
    [InlineData(500, "boom", "Unreachable", false, null)]
    public async Task GostreamClient_LastReadOutcome_ParsesTypedContract(int status, string body, string availability, bool loaded, string? cause)
    {
        var handler = new StaticHandler((HttpStatusCode)status, body);
        using var http = new HttpClient(handler);
        var client = new GostreamClient(http, NullLogger<GostreamClient>.Instance, () => "http://gs.test:9080", () => "tok");

        var lookup = await client.GetLastReadOutcomeAsync(CurrentHash, CancellationToken.None);

        Assert.Equal(Enum.Parse<GostreamReadOutcomeAvailability>(availability), lookup.Availability);
        Assert.Equal(loaded, lookup.TorrentLoaded);
        Assert.Equal(cause, lookup.Outcome?.Cause);
        Assert.Equal("/api/library/stats", handler.LastUri!.AbsolutePath);
        Assert.Equal("tok", handler.LastToken);
        if (cause == "no_progress")
        {
            Assert.Equal(3145851, lookup.Outcome!.Offset);
            Assert.Equal(2, lookup.Outcome.FileId);
        }
    }

    // ================================================================= fixture

    internal enum AltContent
    {
        None,
        Identical,
        Different,
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;
        private readonly PhantomDb _db;
        private readonly Mock<ILibraryManager> _lib;

        private Rig(WebApplication app, HttpClient http, PhantomDb db, Mock<ILibraryManager> lib)
        {
            _app = app;
            _http = http;
            _db = db;
            _lib = lib;
        }

        public string Kind { get; private init; } = "movie";
        public string ItemType => Kind;
        public Guid ItemId { get; private init; }
        public string CurrentPath { get; private init; } = string.Empty;
        public string AltPath { get; private init; } = string.Empty;
        public byte[] Current { get; private init; } = Array.Empty<byte>();
        public byte[] Alt { get; private init; } = Array.Empty<byte>();
        public FaultInjector Faults { get; private init; } = new();
        public ScriptedGostream Gostream { get; private init; } = null!;
        public Mock<IGostreamClient> GostreamMock { get; private init; } = null!;
        public OutcomeListener Outcomes { get; private init; } = null!;

        private int Tmdb => Kind == "movie" ? MovieTmdb : SeriesTmdb;
        private int? Season => Kind == "movie" ? null : 1;
        private int? Episode => Kind == "movie" ? null : 2;
        private string Imdb => Kind == "movie" ? "tt8100100" : "tt8100200";

        public static async Task<Rig> StartAsync(
            MidfileReadResilienceTests owner, string kind, bool withFilter, AltContent alternate, int retryBudgetSeconds = 20)
        {
            var dir = Path.Combine(owner._root, kind + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var currentPath = Path.Combine(dir, "current.mkv");
            var altPath = Path.Combine(dir, "alt.mkv");
            var current = Pattern(1);
            var alt = alternate == AltContent.Identical ? current.ToArray() : Pattern(7);
            await File.WriteAllBytesAsync(currentPath, current);

            var cfg = new PluginConfiguration
            {
                SourcePickerPreset = "test",
                MinSeeders = 1,
                MinSizeGb1080p = 0,
                MinSizeGb4K = 0,
                FusePathWaitTimeoutSeconds = 2,
                FusePathPollIntervalMilliseconds = 50,
                MagnetCacheTtlHours = 24,
                UnavailableRetryAfterHours = 24,
                MidfileReadRecoveryEnabled = true,
                MidfileReadRetryBudgetSeconds = retryBudgetSeconds,
                MidfileDeadSourceRetryHours = 6,
                GostreamMoviesRoot = string.Empty,
                GostreamShowsRoot = string.Empty,
            };

            var db = new PhantomDb(Path.Combine(dir, "phantom.db"));
            var isMovie = kind == "movie";
            var tmdb = isMovie ? MovieTmdb : SeriesTmdb;
            int? season = isMovie ? null : 1;
            int? episode = isMovie ? null : 2;
            var imdb = isMovie ? "tt8100100" : "tt8100200";
            await db.UpsertTmdbMetadataAsync(new TmdbMetadataRow(
                tmdb, isMovie ? "movie" : "series", isMovie ? "Rig Movie" : "Rig Show", 2020,
                null, null, null, null, null, null, null, DateTimeOffset.UtcNow), CancellationToken.None);
            await db.SetImdbIdAsync(tmdb, isMovie ? "movie" : "series", imdb, CancellationToken.None);

            var currentCandidate = new MagnetCandidate("magnet:?xt=urn:btih:" + CurrentHash + "&dn=Current", CurrentHash, FileSize, 50, "rig");
            var altCandidate = new MagnetCandidate("magnet:?xt=urn:btih:" + AltHash + "&dn=Alt", AltHash, FileSize, 40, "rig");
            var (sSentinel, eSentinel) = ChannelItemId.ToSentinels(season, episode);
            await db.InsertMaterialisedStateAsync(
                tmdb, kind, sSentinel, eSentinel, "/stub/current.mkv", currentPath, CancellationToken.None,
                source: new MaterialisedSource(currentCandidate.Magnet, CurrentHash, FileSize, 50, "rig", "Current"));

            var gostreamMock = new Mock<IGostreamClient>(MockBehavior.Loose);
            var scripted = new ScriptedGostream();
            gostreamMock.Setup(g => g.GetLastReadOutcomeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((h, _) => Task.FromResult(scripted.Lookup(h)));
            gostreamMock.Setup(g => g.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            gostreamMock.Setup(g => g.ValidateAsync(It.IsAny<GostreamValidateRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((GostreamValidateRequest req, CancellationToken _) => new GostreamValidateResult
                {
                    Status = "valid",
                    Hash = AltHash,
                    SelectedFile = new GostreamSelectedFile { Id = 1, Path = "alt.mkv", Size = FileSize },
                    ValidationSessionId = req.ValidationSessionId,
                });
            gostreamMock.Setup(g => g.AddAsync(It.IsAny<GostreamAddRequest>(), It.IsAny<CancellationToken>()))
                .Returns<GostreamAddRequest, CancellationToken>(async (req, _) =>
                {
                    Assert.Contains(AltHash, req.Magnet, StringComparison.Ordinal);
                    await File.WriteAllBytesAsync(altPath, alt);
                    return new GostreamAddResult { StubPath = "/stub/alt.mkv", FusePath = altPath, Hash = AltHash, Size = FileSize };
                });

            var indexerCandidates = alternate == AltContent.None
                ? new[] { currentCandidate }
                : new[] { currentCandidate, altCandidate };
            var scorer = new QualityScorer(NullLogger<QualityScorer>.Instance);
            var selector = new MagnetSelector(
                new IIndexerClient[] { new FakeIndexer(indexerCandidates) }, scorer, NullLogger<MagnetSelector>.Instance, () => cfg);
            var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Loose);
            refresh.Setup(r => r.RefreshChannelItemAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ChannelItemRefreshOptions>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var externalIds = new TmdbExternalIdResolver(db, new Mock<ITmdbClient>(MockBehavior.Strict).Object, NullLogger<TmdbExternalIdResolver>.Instance);
            var lib = new Mock<ILibraryManager>(MockBehavior.Loose);
            var materialiser = new Materialiser(
                lib.Object, db, gostreamMock.Object, selector, externalIds, refresh.Object, new ChannelStateProvider(db),
                NullLogger<Materialiser>.Instance, () => cfg);
            var sources = new PhantomSourceManager(
                db, selector, materialiser, gostreamMock.Object, externalIds, refresh.Object, new ChannelStateProvider(db), () => cfg);

            var itemId = isMovie ? MovieItemId : EpisodeItemId;
            BaseItem item = isMovie
                ? new Movie { Id = itemId, Name = "Rig Movie", ExternalId = "movie_" + tmdb, ChannelId = ChannelIds.Movies, Path = currentPath }
                : new Episode { Id = itemId, Name = "Rig Episode", ExternalId = $"episode_{tmdb}_s1e2", ChannelId = ChannelIds.Shows, Path = currentPath };
            lib.Setup(l => l.GetItemById(itemId)).Returns(item);
            lib.Setup(l => l.GetItemById(LibraryItemId)).Returns(new Movie { Id = LibraryItemId, Name = "Library", Path = currentPath });

            var recovery = new MidfileReadRecoveryService(lib.Object, sources, gostreamMock.Object, NullLogger<MidfileReadRecoveryService>.Instance, () => cfg);
            var faults = new FaultInjector();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, ContentRootPath = dir });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(lib.Object);
            builder.Services.AddSingleton(new Mock<IServerConfigurationManager>(MockBehavior.Loose).Object);
            builder.Services.AddControllers().ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Clear();
                m.ApplicationParts.Add(new AssemblyPart(typeof(MidfileRigStreamController).Assembly));
                m.FeatureProviders.Add(new OnlyRigController());
            });
            if (withFilter)
            {
                // Exactly the plugin's registration (PluginServiceRegistrator), with the rig's service instance.
                builder.Services.AddSingleton(recovery);
                builder.Services.AddSingleton<MidfileReadResilienceFilter>();
                builder.Services.AddSingleton<IConfigureOptions<MvcOptions>, MidfileReadResilienceMvcSetup>();
            }

            var app = builder.Build();
            app.UseMiddleware<ExceptionMiddleware>();
            app.Use(async (ctx, next) =>
            {
                var original = ctx.Features.Get<IHttpResponseBodyFeature>()!;
                ctx.Features.Set<IHttpResponseBodyFeature>(new FaultingBodyFeature(original, faults));
                await next(ctx);
            });
            app.MapControllers();
            await app.StartAsync();
            var address = app.Urls.First();
            var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
            var rig = new Rig(app, http, db, lib)
            {
                Kind = kind,
                ItemId = itemId,
                CurrentPath = currentPath,
                AltPath = altPath,
                Current = current,
                Alt = alt,
                Faults = faults,
                Gostream = scripted,
                GostreamMock = gostreamMock,
                Outcomes = new OutcomeListener(),
            };
            return rig;
        }

        public Task<HttpResponseMessage> GetRangeAsync(long from, long length, Guid? itemId = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"/Videos/{(itemId ?? ItemId):N}/stream?static=true");
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, from + length);
            return _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        }

        public async Task<MidfileReadOutcomeBody> BodyAsync(HttpResponseMessage resp)
            => JsonSerializer.Deserialize<MidfileReadOutcomeBody>(await resp.Content.ReadAsStringAsync())!;

        /// <summary>The player re-opened: PlaybackInfo / BaseItem now carries the new FUSE path.</summary>
        public void ReopenOnto(string path)
        {
            var item = _lib.Object.GetItemById(ItemId)!;
            item.Path = path;
        }

        public async Task AssertSwitchedAsync()
        {
            var (s, e) = ChannelItemId.ToSentinels(Season, Episode);
            var row = await _db.GetMaterialisedStateAsync(Tmdb, Kind, s, e, CancellationToken.None);
            Assert.NotNull(row);
            Assert.Equal(AltPath, row!.FusePath);
            GostreamMock.Verify(g => g.RemoveAsync("/stub/current.mkv", It.IsAny<CancellationToken>()), Times.Once);
        }

        public async Task AssertNotSwitchedAsync()
        {
            var (s, e) = ChannelItemId.ToSentinels(Season, Episode);
            var row = await _db.GetMaterialisedStateAsync(Tmdb, Kind, s, e, CancellationToken.None);
            Assert.NotNull(row);
            Assert.Equal(CurrentPath, row!.FusePath);
            GostreamMock.Verify(g => g.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            GostreamMock.Verify(g => g.AddAsync(It.IsAny<GostreamAddRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        public Task<MagnetFailureEntry?> CurrentFailureAsync()
            => _db.GetMagnetFailureAsync(
                new MagnetFailureKey(Tmdb, Imdb, Kind, Season, Episode, "test", "magnet:?xt=urn:btih:" + CurrentHash + "&dn=Current"),
                CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            Outcomes.Dispose();
            _http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            _db.Dispose();
        }

        private static byte[] Pattern(int seed)
        {
            var bytes = new byte[FileSize];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)((i * 31 + seed * 17 + (i >> 12)) & 0xFF);
            }

            return bytes;
        }
    }

    /// <summary>Makes a SendFileAsync over a configured path fail like a gostream FUSE ETIMEDOUT.</summary>
    internal sealed class FaultInjector
    {
        private readonly ConcurrentDictionary<string, Fault> _faults = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.Ordinal);

        public void Fail(string path, long fromOffset, int times = int.MaxValue, int partialBytes = 0)
            => _faults[path] = new Fault(fromOffset, partialBytes) { Remaining = times };

        public int Hits(string path) => _hits.TryGetValue(path, out var n) ? n : 0;

        public bool ShouldFail(string path, long offset, out int partialBytes)
        {
            partialBytes = 0;
            if (!_faults.TryGetValue(path, out var fault) || offset < fault.FromOffset)
            {
                return false;
            }

            _hits.AddOrUpdate(path, 1, (_, n) => n + 1);
            if (Interlocked.Decrement(ref fault.Remaining) < 0)
            {
                return false;
            }

            partialBytes = fault.PartialBytes;
            return true;
        }

        private sealed class Fault
        {
            public Fault(long fromOffset, int partialBytes)
            {
                FromOffset = fromOffset;
                PartialBytes = partialBytes;
            }

            public long FromOffset { get; }

            public int PartialBytes { get; }

#pragma warning disable SA1401
            public int Remaining;
#pragma warning restore SA1401
        }
    }

    private sealed class FaultingBodyFeature : IHttpResponseBodyFeature
    {
        private readonly IHttpResponseBodyFeature _inner;
        private readonly FaultInjector _faults;

        public FaultingBodyFeature(IHttpResponseBodyFeature inner, FaultInjector faults)
        {
            _inner = inner;
            _faults = faults;
        }

        public Stream Stream => _inner.Stream;

        public PipeWriter Writer => _inner.Writer;

        public void DisableBuffering() => _inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

        public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            if (_faults.ShouldFail(path, offset, out var partial))
            {
                if (partial > 0)
                {
                    await _inner.SendFileAsync(path, offset, partial, cancellationToken);
                    await _inner.Stream.FlushAsync(cancellationToken);
                }

                // What .NET surfaces for a FUSE read answered with ETIMEDOUT (gostream no_progress /
                // progressing_slow), after the engine's bounded budget.
                throw new IOException("Connection timed out : '" + path + "'", 110);
            }

            await _inner.SendFileAsync(path, offset, count, cancellationToken);
        }

        public Task CompleteAsync() => _inner.CompleteAsync();
    }

    /// <summary>Scripted gostream <c>last_read_outcome</c> for the read-range contract.</summary>
    internal sealed class ScriptedGostream
    {
        private readonly ConcurrentDictionary<string, (string Cause, DateTimeOffset? At, long? Offset)> _script = new(StringComparer.OrdinalIgnoreCase);
        private int _lookups;

        public bool ContractUnavailable { get; set; }

        public int LookupCount => Volatile.Read(ref _lookups);

        public void Script(string hash, string cause, DateTimeOffset? observedAt = null, long? offset = null)
            => _script[hash] = (cause, observedAt, offset);

        public GostreamReadOutcomeLookup Lookup(string hash)
        {
            Interlocked.Increment(ref _lookups);
            if (ContractUnavailable)
            {
                return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.ContractUnavailable, false, null);
            }

            if (!_script.TryGetValue(hash, out var s))
            {
                return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.Answered, true, null);
            }

            return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.Answered, true, new GostreamReadOutcome
            {
                Cause = s.Cause,
                FileId = 1,
                Offset = s.Offset ?? MidOffset,
                Length = 65536,
                Bytes = 0,
                ObservedAt = s.At ?? DateTimeOffset.UtcNow,
            });
        }
    }

    /// <summary>Counts <c>phantom_midfile_read_outcome_total</c> measurements.</summary>
    internal sealed class OutcomeListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);

        public OutcomeListener()
        {
            _listener.InstrumentPublished = (inst, l) =>
            {
                if (inst.Name == "phantom_midfile_read_outcome_total")
                {
                    l.EnableMeasurementEvents(inst);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? itemType = null, cause = null;
                foreach (var t in tags)
                {
                    if (t.Key == "item_type") itemType = t.Value as string;
                    if (t.Key == "cause") cause = t.Value as string;
                }

                _counts.AddOrUpdate(itemType + "/" + cause, value, (_, n) => n + value);
            });
            _listener.Start();
        }

        public long Count(string itemType, string cause) => _counts.TryGetValue(itemType + "/" + cause, out var n) ? n : 0;

        /// <summary>The filter records after the body is sent; poll briefly.</summary>
        public async Task<bool> WaitForAsync(string itemType, string cause, long atLeast)
        {
            for (var i = 0; i < 100; i++)
            {
                if (Count(itemType, cause) >= atLeast)
                {
                    return true;
                }

                await Task.Delay(50);
            }

            return false;
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FakeIndexer : IIndexerClient
    {
        private readonly MagnetCandidate[] _magnets;

        public FakeIndexer(IEnumerable<MagnetCandidate> magnets) => _magnets = magnets.ToArray();

        public string Name => "fake";

        public bool IsEnabled => true;

        public Task<IReadOnlyList<IndexerCandidate>> SearchAsync(IndexerQuery query, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<IndexerCandidate>>(_magnets.Select(m => new IndexerCandidate
            {
                Title = "Rig Release 1080p",
                Magnet = m.Magnet,
                InfoHash = m.InfoHash,
                Size = m.Size,
                Seeders = m.Seeders,
                IndexerName = m.Indexer,
            }).ToArray());
    }

    private sealed class StaticHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StaticHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public Uri? LastUri { get; private set; }

        public string? LastToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastToken = request.Headers.TryGetValues("X-Gostream-Token", out var v) ? v.Single() : null;
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8) });
        }
    }

    private sealed class OnlyRigController : Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider
    {
        protected override bool IsController(System.Reflection.TypeInfo typeInfo)
            => typeInfo.AsType() == typeof(MidfileRigStreamController);
    }
}

/// <summary>
/// Rig stand-in for Jellyfin's VideosController static branch: resolves the item's
/// current path (BaseItem.Path, i.e. what PlaybackInfo / the stream state resolve)
/// and returns Jellyfin's own <see cref="FileStreamResponseHelpers.GetStaticFileResult"/>.
/// </summary>
[ApiController]
public sealed class MidfileRigStreamController : ControllerBase
{
    private readonly ILibraryManager _lib;

    public MidfileRigStreamController(ILibraryManager lib) => _lib = lib;

    [HttpGet("Videos/{itemId}/stream")]
    public ActionResult Stream([FromRoute] Guid itemId, [FromQuery] bool? @static)
    {
        var item = _lib.GetItemById(itemId);
        if (item is null || @static != true)
        {
            return NotFound();
        }

        return FileStreamResponseHelpers.GetStaticFileResult(item.Path, "video/x-matroska");
    }
}
