using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// Warmup walk order for the "Not yet available" folder: folder before root (so titles that
/// lose their source are re-parented, not deleted), root then folder on the first run (the
/// root walk creates the folder), and the keep scope active only during the folder walk.
/// </summary>
public class NotYetAvailableFolderWarmupTests
{
    private static readonly Guid MovieFolderId = Guid.NewGuid();
    private static readonly Guid ShowFolderId = Guid.NewGuid();

    private static (Mock<ILibraryManager> Lib, Dictionary<Guid, BaseItem?> Items) Library(bool foldersExist)
    {
        var lib = new Mock<ILibraryManager>();
        var items = new Dictionary<Guid, BaseItem?>
        {
            [MovieFolderId] = foldersExist ? new Folder { Id = MovieFolderId } : null,
            [ShowFolderId] = foldersExist ? new Folder { Id = ShowFolderId } : null,
        };
        lib.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>()))
            .Returns<string, Type>((key, type) =>
                key == PhantomMoviesChannel.SearchSyncFolderId + ChannelIds.MoviesName + "16" && type == typeof(Folder) ? MovieFolderId
                : key == PhantomShowsChannel.SearchSyncFolderId + ChannelIds.ShowsName + "16" && type == typeof(Folder) ? ShowFolderId
                : key == "movie_7" + ChannelIds.MoviesName + "16" ? new Guid("00000000-0000-0000-0000-000000000007")
                : Guid.NewGuid());
        lib.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns<Guid>(id => items.TryGetValue(id, out var i) ? i : null);
        lib.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.ParentId == MovieFolderId)))
            .Returns(new List<Guid> { new Guid("00000000-0000-0000-0000-000000000007") });
        lib.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.ParentId == ShowFolderId))).Returns(new List<Guid>());
        return (lib, items);
    }

    [Fact]
    public async Task ExistingFolder_IsWalkedBeforeTheRoot_WithKeepScopeOnlyDuringTheFolderWalk()
    {
        var (lib, _) = Library(foldersExist: true);
        var calls = new List<(Guid Channel, Guid Parent, bool KeptMovie7)>();
        var cm = new Mock<IChannelManager>();
        cm.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns<InternalItemsQuery, IProgress<double>, CancellationToken>((q, _, _) =>
            {
                calls.Add((q.ChannelIds[0], q.ParentId, SearchOnlyFolder.IsKept("movie_7")));
                return Task.FromResult(new QueryResult<BaseItem>(Array.Empty<BaseItem>()));
            });
        var worker = new ChannelBaseItemWarmupWorker(cm.Object, NullLogger<ChannelBaseItemWarmupWorker>.Instance, () => new PluginConfiguration(), lib.Object);

        await worker.WarmAsync(CancellationToken.None);

        Assert.Equal(
            new[]
            {
                (ChannelIds.Movies, MovieFolderId, true),
                (ChannelIds.Movies, Guid.Empty, false),
                (ChannelIds.Shows, ShowFolderId, false),
                (ChannelIds.Shows, Guid.Empty, false),
            },
            calls);
        Assert.False(SearchOnlyFolder.IsKept("movie_7"));
    }

    [Fact]
    public async Task FirstRun_RootWalkCreatesTheFolder_ThenTheFolderIsWalked()
    {
        var (lib, items) = Library(foldersExist: false);
        var calls = new List<(Guid Channel, Guid Parent)>();
        var cm = new Mock<IChannelManager>();
        cm.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns<InternalItemsQuery, IProgress<double>, CancellationToken>((q, _, _) =>
            {
                calls.Add((q.ChannelIds[0], q.ParentId));
                if (q.ParentId == Guid.Empty)
                {
                    // Core persisting the root listing creates the folder item.
                    var folderId = q.ChannelIds[0] == ChannelIds.Movies ? MovieFolderId : ShowFolderId;
                    items[folderId] = new Folder { Id = folderId };
                }

                return Task.FromResult(new QueryResult<BaseItem>(Array.Empty<BaseItem>()));
            });
        var worker = new ChannelBaseItemWarmupWorker(cm.Object, NullLogger<ChannelBaseItemWarmupWorker>.Instance, () => new PluginConfiguration(), lib.Object);

        await worker.WarmAsync(CancellationToken.None);

        Assert.Equal(
            new[]
            {
                (ChannelIds.Movies, Guid.Empty),
                (ChannelIds.Movies, MovieFolderId),
                (ChannelIds.Shows, Guid.Empty),
                (ChannelIds.Shows, ShowFolderId),
            },
            calls);
    }

    [Fact]
    public async Task SwitchedOff_OnlyRootsAreWalked_ExactlyAsBefore()
    {
        var (lib, _) = Library(foldersExist: true);
        var parents = new List<Guid>();
        var cm = new Mock<IChannelManager>();
        cm.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns<InternalItemsQuery, IProgress<double>, CancellationToken>((q, _, _) =>
            {
                parents.Add(q.ParentId);
                return Task.FromResult(new QueryResult<BaseItem>(Array.Empty<BaseItem>()));
            });
        var worker = new ChannelBaseItemWarmupWorker(
            cm.Object, NullLogger<ChannelBaseItemWarmupWorker>.Instance, () => new PluginConfiguration(), lib.Object, _ => Task.FromResult(false));

        await worker.WarmAsync(CancellationToken.None);

        Assert.Equal(new[] { Guid.Empty, Guid.Empty }, parents);
    }
}
