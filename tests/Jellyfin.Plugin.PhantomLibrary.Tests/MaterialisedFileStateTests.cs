using System.Diagnostics.Metrics;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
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
        var task = new MaterialisedFilesTask(_db, state, refresh.Object, NullLogger<MaterialisedFilesTask>.Instance);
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
}
