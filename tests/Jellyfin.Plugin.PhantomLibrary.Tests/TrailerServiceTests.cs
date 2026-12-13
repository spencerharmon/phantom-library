using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public class TrailerServiceTests
{
    private static TmdbVideo V(string key, string type = "Trailer", string lang = "en", bool official = true, string site = "YouTube", int size = 1080)
        => new(key, site, type, official, key, lang, size, "2024-01-01T00:00:00.000Z");

    [Fact]
    public void Pick_PrefersOfficialTrailerInConfiguredLanguage_ThenEnglish()
    {
        var videos = new[]
        {
            V("teaserEn", "Teaser"),
            V("unofficialDe", lang: "de", official: false),
            V("trailerEn"),
            V("trailerDe", lang: "de"),
            V("vimeoDe", lang: "de", site: "Vimeo"),
        };

        Assert.Equal("trailerDe", TrailerService.Pick(videos, "de-DE")!.YouTubeKey);
        Assert.Equal("trailerEn", TrailerService.Pick(videos, null)!.YouTubeKey);
    }

    [Fact]
    public void Pick_FallsBackToTeaser_OnlyWhenNoTrailer_AndIgnoresClipsAndNonYouTube()
    {
        Assert.Equal("teaser", TrailerService.Pick(new[] { V("clip", "Clip"), V("teaser", "Teaser"), V("vimeo", site: "Vimeo") }, "en")!.YouTubeKey);
        Assert.Null(TrailerService.Pick(new[] { V("clip", "Clip"), V("featurette", "Featurette"), V("vimeo", site: "Vimeo") }, "en"));
        Assert.Null(TrailerService.Pick(Array.Empty<TmdbVideo>(), "en"));
    }

    [Fact]
    public void Pick_RejectsUnsafeYouTubeKeys()
    {
        Assert.Null(TrailerService.Pick(new[] { V("abc\"><script>"), V("a/b") }, "en"));
    }

    [Fact]
    public void ResolveTarget_PhantomChannelItems()
    {
        Assert.Equal((false, 11), TrailerService.ResolveTarget(new Movie { ExternalId = "movie_11", ChannelId = ChannelIds.Movies }));
        Assert.Equal((true, 22), TrailerService.ResolveTarget(new Series { ExternalId = "series_22", ChannelId = ChannelIds.Shows }));
        Assert.Equal((true, 22), TrailerService.ResolveTarget(new Season { ExternalId = "season_22_s01", ChannelId = ChannelIds.Shows }));
        Assert.Null(TrailerService.ResolveTarget(new Episode { ExternalId = "episode_22_s01e01", ChannelId = ChannelIds.Shows }));
        Assert.Null(TrailerService.ResolveTarget(new Movie { ExternalId = "orphan_0123456789abcdef", ChannelId = ChannelIds.Movies }));
        Assert.Null(TrailerService.ResolveTarget(null));
    }

    [Fact]
    public void ResolveTarget_LibraryItemsUseTmdbProviderId()
    {
        var movie = new Movie();
        movie.SetProviderId(MetadataProvider.Tmdb, "33");
        Assert.Equal((false, 33), TrailerService.ResolveTarget(movie));

        var series = new Series();
        series.SetProviderId(MetadataProvider.Tmdb, "44");
        Assert.Equal((true, 44), TrailerService.ResolveTarget(series));

        Assert.Null(TrailerService.ResolveTarget(new Movie()));
    }

    [Fact]
    public async Task GetForItem_CachesHitsAndMisses_AndRetriesErrorsAfterShortTtl()
    {
        var hitId = Guid.NewGuid();
        var missId = Guid.NewGuid();
        var errId = Guid.NewGuid();
        var lib = new Mock<ILibraryManager>(MockBehavior.Loose);
        lib.Setup(l => l.GetItemById(hitId)).Returns(new Movie { Id = hitId, ExternalId = "movie_1", ChannelId = ChannelIds.Movies });
        lib.Setup(l => l.GetItemById(missId)).Returns(new Movie { Id = missId, ExternalId = "movie_2", ChannelId = ChannelIds.Movies });
        lib.Setup(l => l.GetItemById(errId)).Returns(new Series { Id = errId, ExternalId = "series_3", ChannelId = ChannelIds.Shows });

        var tmdb = new Mock<ITmdbClient>(MockBehavior.Strict);
        tmdb.Setup(t => t.GetVideosAsync(false, 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { V("hitKey") });
        tmdb.Setup(t => t.GetVideosAsync(false, 2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TmdbVideo>());
        tmdb.Setup(t => t.GetVideosAsync(true, 3, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var svc = new TrailerService(lib.Object, tmdb.Object, NullLogger<TrailerService>.Instance, () => null, () => now);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("hitKey", (await svc.GetForItemAsync(hitId, CancellationToken.None))!.YouTubeKey);
            Assert.Null(await svc.GetForItemAsync(missId, CancellationToken.None));
            Assert.Null(await svc.GetForItemAsync(errId, CancellationToken.None));
        }

        tmdb.Verify(t => t.GetVideosAsync(false, 1, null, It.IsAny<CancellationToken>()), Times.Once);
        tmdb.Verify(t => t.GetVideosAsync(false, 2, null, It.IsAny<CancellationToken>()), Times.Once);
        tmdb.Verify(t => t.GetVideosAsync(true, 3, null, It.IsAny<CancellationToken>()), Times.Once);

        now += TrailerService.ErrorTtl + TimeSpan.FromSeconds(1);
        await svc.GetForItemAsync(errId, CancellationToken.None);
        await svc.GetForItemAsync(missId, CancellationToken.None);
        tmdb.Verify(t => t.GetVideosAsync(true, 3, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        tmdb.Verify(t => t.GetVideosAsync(false, 2, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetForItem_UnknownOrEpisodeItem_NeverCallsTmdb()
    {
        var episodeId = Guid.NewGuid();
        var lib = new Mock<ILibraryManager>(MockBehavior.Loose);
        lib.Setup(l => l.GetItemById(episodeId)).Returns(new Episode { ExternalId = "episode_5_s01e01", ChannelId = ChannelIds.Shows });
        var tmdb = new Mock<ITmdbClient>(MockBehavior.Strict);
        var svc = new TrailerService(lib.Object, tmdb.Object, NullLogger<TrailerService>.Instance, () => null, () => DateTimeOffset.UtcNow);

        Assert.Null(await svc.GetForItemAsync(episodeId, CancellationToken.None));
        Assert.Null(await svc.GetForItemAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task TmdbClient_GetVideos_CallsVideosEndpoint_AndMapsResults()
    {
        var handler = new RecordingHandler("""
            {"id":1,"results":[
              {"iso_639_1":"en","iso_3166_1":"US","name":"Official Trailer","key":"dQw4w9WgXcQ","site":"YouTube","size":1080,"type":"Trailer","official":true,"published_at":"2024-01-01T00:00:00.000Z","id":"x"},
              {"iso_639_1":"en","name":"no key","site":"YouTube","type":"Trailer","official":true}
            ]}
            """);
        var keys = new Mock<ITmdbApiKeyProvider>();
        keys.Setup(k => k.GetApiKey()).Returns("k");
        keys.Setup(k => k.GetBaseUrl()).Returns("https://tmdb.example.com/3");
        var client = new TmdbClient(new HttpClient(handler), keys.Object);

        var videos = await client.GetVideosAsync(true, 1399, "de-DE", CancellationToken.None);

        var v = Assert.Single(videos);
        Assert.Equal(new TmdbVideo("dQw4w9WgXcQ", "YouTube", "Trailer", true, "Official Trailer", "en", 1080, "2024-01-01T00:00:00.000Z"), v);
        Assert.StartsWith("https://tmdb.example.com/3/tv/1399/videos?", handler.LastUri!.ToString(), StringComparison.Ordinal);
        Assert.Contains("include_video_language=de%2Cen%2Cnull", handler.LastUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Controller_ReturnsKeyOnly_OrUnavailable()
    {
        var hitId = Guid.NewGuid();
        var lib = new Mock<ILibraryManager>(MockBehavior.Loose);
        lib.Setup(l => l.GetItemById(hitId)).Returns(new Movie { ExternalId = "movie_7", ChannelId = ChannelIds.Movies });
        var tmdb = new Mock<ITmdbClient>();
        tmdb.Setup(t => t.GetVideosAsync(false, 7, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { V("key7") });
        var controller = new PhantomLibraryTrailerController(new TrailerService(lib.Object, tmdb.Object, NullLogger<TrailerService>.Instance, () => null, () => DateTimeOffset.UtcNow))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var hit = Assert.IsType<TrailerResponse>(Assert.IsType<OkObjectResult>((await controller.ForItem(hitId)).Result).Value);
        Assert.Equal(new TrailerResponse(true, "key7", "key7"), hit);
        var miss = Assert.IsType<TrailerResponse>(Assert.IsType<OkObjectResult>((await controller.ForItem(Guid.NewGuid())).Result).Value);
        Assert.False(miss.Available);
        Assert.Null(miss.YouTubeKey);
    }

    [Fact]
    public void Script_IsEmbedded_ServedAnonymously_AndBootstrappedByBadges()
    {
        var asm = typeof(Plugin).Assembly;
        using var stream = asm.GetManifestResourceStream(PhantomLibraryTrailerController.ScriptResource);
        Assert.NotNull(stream);
        var js = new System.IO.StreamReader(stream!).ReadToEnd();
        Assert.Contains("__phantomTrailerLoaded", js, StringComparison.Ordinal);

        using var badges = asm.GetManifestResourceStream("Jellyfin.Plugin.PhantomLibrary.Configuration.phantomBadges.js");
        Assert.Contains("trailer.js", new System.IO.StreamReader(badges!).ReadToEnd(), StringComparison.Ordinal);

        var controller = new PhantomLibraryTrailerController(new TrailerService(new Mock<ILibraryManager>().Object, new Mock<ITmdbClient>().Object, NullLogger<TrailerService>.Instance, () => null, () => DateTimeOffset.UtcNow))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        Assert.IsType<FileStreamResult>(controller.TrailerScript());
    }

    [Fact]
    public async Task GetForItem_SkipsTrailersYouTubeWontEmbed_AndHidesButtonWhenNoneEmbed()
    {
        var oneOk = Guid.NewGuid();
        var noneOk = Guid.NewGuid();
        var lib = new Mock<ILibraryManager>(MockBehavior.Loose);
        lib.Setup(l => l.GetItemById(oneOk)).Returns(new Movie { ExternalId = "movie_1", ChannelId = ChannelIds.Movies });
        lib.Setup(l => l.GetItemById(noneOk)).Returns(new Movie { ExternalId = "movie_2", ChannelId = ChannelIds.Movies });
        var tmdb = new Mock<ITmdbClient>();
        tmdb.Setup(t => t.GetVideosAsync(false, 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { V("blocked"), V("teaserOk", "Teaser") });
        tmdb.Setup(t => t.GetVideosAsync(false, 2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { V("blocked"), V("removed", "Teaser") });
        var checkedKeys = new List<string>();
        Task<bool> Embeddable(string key, CancellationToken _)
        {
            checkedKeys.Add(key);
            return Task.FromResult(key == "teaserOk");
        }

        var svc = new TrailerService(lib.Object, tmdb.Object, NullLogger<TrailerService>.Instance, () => null, () => DateTimeOffset.UtcNow, Embeddable);

        Assert.Equal("teaserOk", (await svc.GetForItemAsync(oneOk, CancellationToken.None))!.YouTubeKey);
        Assert.Null(await svc.GetForItemAsync(noneOk, CancellationToken.None));
        Assert.Equal(new[] { "blocked", "teaserOk", "blocked", "removed" }, checkedKeys);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task EmbedChecker_MapsOEmbedStatus(HttpStatusCode status, bool expected)
    {
        var handler = new StatusHandler(status);
        var checker = new YouTubeEmbedChecker(new HttpClient(handler), NullLogger<YouTubeEmbedChecker>.Instance);

        Assert.Equal(expected, await checker.IsEmbeddableAsync("dQw4w9WgXcQ", CancellationToken.None));
        Assert.Equal(expected, await checker.IsEmbeddableAsync("dQw4w9WgXcQ", CancellationToken.None));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(
            "https://www.youtube.com/oembed?format=json&url=https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3DdQw4w9WgXcQ",
            handler.LastUri!.AbsoluteUri);
    }

    [Fact]
    public async Task EmbedChecker_NetworkFailure_AssumesEmbeddable()
    {
        var checker = new YouTubeEmbedChecker(new HttpClient(new ThrowingHandler()), NullLogger<YouTubeEmbedChecker>.Instance);
        Assert.True(await checker.IsEmbeddableAsync("abc", CancellationToken.None));
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        public StatusHandler(HttpStatusCode status) => _status = status;

        public int Calls { get; private set; }

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(_status));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("offline");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _body;

        public RecordingHandler(string body) => _body = body;

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
