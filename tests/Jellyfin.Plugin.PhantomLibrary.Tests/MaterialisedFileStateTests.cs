using System.Diagnostics.Metrics;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public sealed class MaterialisedFileStateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "materialised-file-" + Guid.NewGuid());
    private readonly PhantomDb _db;

    public MaterialisedFileStateTests()
    {
        Directory.CreateDirectory(_root);
        _db = new PhantomDb(Path.Combine(_root, "phantom.db"));
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    private async Task<MaterialisedStateRow> Seed(string type, int tmdb, bool present)
    {
        var path = Path.Combine(_root, tmdb + ".mkv");
        if (present) await File.WriteAllTextAsync(path, "media");
        await _db.InsertMaterialisedStateAsync(tmdb, type, type == "movie" ? -1 : 1, type == "movie" ? -1 : 2,
            "/stub/" + tmdb, path, CancellationToken.None);
        return (await _db.GetMaterialisedStateAsync(tmdb, type, type == "movie" ? -1 : 1, type == "movie" ? -1 : 2, CancellationToken.None))!;
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task Correction_IsIdempotentAndCountedOnlyOnce(string type)
    {
        var row = await Seed(type, 987654, false);
        long count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Name == "phantom_materialised_file_corrections_total") l.EnableMeasurementEvents(i);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            // Separate from concurrent playback tests using the same static meter.
            var match = false;
            foreach (var tag in tags)
                if (tag.Key == "origin" && Equals(tag.Value, "test")) match = true;
            if (match) Interlocked.Add(ref count, value);
        });
        listener.Start();
        for (var i = 0; i < 2; i++)
            Assert.Null(await MaterialisedFileState.CheckAsync(_db, row, NullLogger.Instance, "test", CancellationToken.None));
        Assert.Equal(1, count);
        Assert.Null(await _db.GetMaterialisedStateAsync(row.TmdbId, type, row.Season, row.Episode, CancellationToken.None));
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task StaleObservation_DoesNotDeleteReplacement(string type)
    {
        var old = await Seed(type, 123, false);
        var path = Path.Combine(_root, "replacement.mkv");
        await File.WriteAllTextAsync(path, "new media");
        await _db.InsertMaterialisedStateAsync(old.TmdbId, type, old.Season, old.Episode, "/new-stub", path, CancellationToken.None);
        var live = await MaterialisedFileState.CheckAsync(_db, old, NullLogger.Instance, "test", CancellationToken.None);
        Assert.Equal(path, live!.FusePath);
        Assert.Equal(0, await _db.DeleteMaterialisedStateIfMatchesAsync(old, CancellationToken.None));
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task PeriodicTask_CorrectsLostButRetainsLive_RefreshesOnlyLost(string type)
    {
        var lost = await Seed(type, 1, false);
        var live = await Seed(type, 2, true);
        var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Loose);
        var state = new ChannelStateProvider(_db);
        var kind = type == "movie" ? ChannelStateProvider.KindMovies : ChannelStateProvider.KindShows;
        var previous = state.DataVersion(kind);
        var task = new MaterialisedFilesTask(_db, Recovery(refresh, state), NullLogger<MaterialisedFilesTask>.Instance);
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Null(await _db.GetMaterialisedStateAsync(1, type, lost.Season, lost.Episode, CancellationToken.None));
        Assert.Equal(live, await _db.GetMaterialisedStateAsync(2, type, live.Season, live.Episode, CancellationToken.None));
        Assert.NotEqual(previous, state.DataVersion(kind));
        refresh.Verify(r => r.RefreshChannelItemAsync(ChannelIds.For(kind),
            type == "movie" ? "movie_1" : "episode_1_s01e02",
            It.Is<ChannelItemRefreshOptions>(o => o.ForceUpdate && o.InvalidateMediaInfoCache && !o.ForceProbe),
            It.IsAny<CancellationToken>()), Times.Once);
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        refresh.VerifyNoOtherCalls();
        Assert.Equal(2, task.GetDefaultTriggers().Count());
    }

    private MaterialisedItemRecovery Recovery(Mock<IChannelItemRefreshManager> refresh, ChannelStateProvider? state = null)
        => new(_db, state ?? new ChannelStateProvider(_db), refresh.Object, NullLogger<MaterialisedItemRecovery>.Instance);

    private static BaseItem Item(string type, int tmdb, string? path) => type == "movie"
        ? new Movie { Id = Guid.NewGuid(), ChannelId = ChannelIds.Movies, ExternalId = ChannelItemId.ForMovie(tmdb).Encode(), Path = path }
        : new Episode { Id = Guid.NewGuid(), ChannelId = ChannelIds.Shows, ExternalId = ChannelItemId.ForEpisode(tmdb, 1, 2).Encode(), Path = path };

    private static void VerifyRefreshed(Mock<IChannelItemRefreshManager> refresh, string type, int tmdb, Func<Times> times)
        => refresh.Verify(r => r.RefreshChannelItemAsync(
                type == "movie" ? ChannelIds.Movies : ChannelIds.Shows,
                type == "movie" ? "movie_" + tmdb : "episode_" + tmdb + "_s01e02",
                It.Is<ChannelItemRefreshOptions>(o => o.ForceUpdate && o.InvalidateMediaInfoCache && !o.ForceProbe),
                It.IsAny<CancellationToken>()), times);

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task AccessRecovery_LostFile_CorrectsRowAndRebuildsStaleBaseItem(string type)
    {
        // The BaseItem still names the dead materialised file: core builds its
        // static source (id = item id) before any provider. Recovery must rebuild it.
        var row = await Seed(type, 41, false);
        var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Loose);
        var recovered = await Recovery(refresh).EnsureLiveAsync(Item(type, 41, row.FusePath), "access", CancellationToken.None);
        Assert.True(recovered);
        Assert.Null(await _db.GetMaterialisedStateAsync(41, type, row.Season, row.Episode, CancellationToken.None));
        VerifyRefreshed(refresh, type, 41, Times.Once);
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task AccessRecovery_RowAlreadyCorrected_DeadItemPathStillRebuilt(string type)
    {
        // e.g. native-open or a provider lookup already deleted the row but the
        // BaseItem was not rebuilt: the item alone must not keep the dead source.
        var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Loose);
        var dead = Path.Combine(_root, "gone.mkv");
        Assert.True(await Recovery(refresh).EnsureLiveAsync(Item(type, 42, dead), "access", CancellationToken.None));
        VerifyRefreshed(refresh, type, 42, Times.Once);
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public async Task AccessRecovery_LiveOrUnmaterialised_IsNoOp(string type)
    {
        var row = await Seed(type, 43, true);
        var refresh = new Mock<IChannelItemRefreshManager>(MockBehavior.Strict);
        var recovery = Recovery(refresh);
        Assert.False(await recovery.EnsureLiveAsync(Item(type, 43, row.FusePath), "access", CancellationToken.None));
        Assert.False(await recovery.EnsureLiveAsync(Item(type, 44, string.Empty), "access", CancellationToken.None));
        var foreign = Item(type, 45, Path.Combine(_root, "gone.mkv"));
        foreign.ChannelId = Guid.NewGuid();
        Assert.False(await recovery.EnsureLiveAsync(foreign, "access", CancellationToken.None));
        Assert.Equal(row, await _db.GetMaterialisedStateAsync(43, type, row.Season, row.Episode, CancellationToken.None));
    }

    private static MediaSourceInfo Opener(string type) => PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(
        type == "movie" ? ChannelItemId.ForMovie(1) : ChannelItemId.ForEpisode(1, 1, 2), prefixedToken: true);

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public void SelectedMaterialisedSource_MapsToSingleOpener_BothIdFormats(string type)
    {
        var itemId = Guid.NewGuid();
        var opener = Opener(type);
        Assert.Equal(opener.Id, MaterialisedItemRecovery.ReplacementSourceId(itemId, itemId.ToString("N"), new[] { opener }));
        Assert.Equal(opener.Id, MaterialisedItemRecovery.ReplacementSourceId(itemId, itemId.ToString("D"), new[] { opener }));
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("episode")]
    public void SelectedSource_UnchangedWhenPresentForeignOrAmbiguous(string type)
    {
        var itemId = Guid.NewGuid();
        var n = itemId.ToString("N");
        var opener = Opener(type);
        var real = new MediaSourceInfo { Id = n, Path = "/m/x.mkv" };
        Assert.Null(MaterialisedItemRecovery.ReplacementSourceId(itemId, n, new[] { real }));
        Assert.Null(MaterialisedItemRecovery.ReplacementSourceId(itemId, Guid.NewGuid().ToString("N"), new[] { opener }));
        Assert.Null(MaterialisedItemRecovery.ReplacementSourceId(itemId, opener.Id, new[] { opener }));
        Assert.Null(MaterialisedItemRecovery.ReplacementSourceId(itemId, null, new[] { opener }));
        Assert.Null(MaterialisedItemRecovery.ReplacementSourceId(itemId, n,
            new[] { opener, new MediaSourceInfo { Id = Guid.NewGuid().ToString("N"), Path = "/m/dead.mkv" } }));
    }

    [Fact]
    public void Filter_TargetsOnlyCorePlaybackInfoActions()
    {
        static Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor A(string c, string a) => new() { ControllerName = c, ActionName = a };
        Assert.True(PlaybackInfoRecoveryFilter.IsPlaybackInfo(A("MediaInfo", "GetPostedPlaybackInfo")));
        Assert.True(PlaybackInfoRecoveryFilter.IsPlaybackInfo(A("MediaInfo", "GetPlaybackInfo")));
        Assert.False(PlaybackInfoRecoveryFilter.IsPlaybackInfo(A("MediaInfo", "OpenLiveStream")));
        Assert.False(PlaybackInfoRecoveryFilter.IsPlaybackInfo(A("Items", "GetPlaybackInfo")));
        Assert.False(PlaybackInfoRecoveryFilter.IsPlaybackInfo(null));
    }
}
