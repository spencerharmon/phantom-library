using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// Root listings end with the "Not yet available" folder (SearchOnlyFolder) when it is switched
/// on. Existing channel tests assert the browse-visible titles; this helper verifies the folder
/// is last and unique when present, then strips it so those assertions hold either way.
/// </summary>
internal static class ChannelRootTestExtensions
{
    public static async Task<ChannelItemResult> GetRootItemsForTest(this IChannel channel, InternalChannelItemQuery query, CancellationToken ct)
    {
        var result = await channel.GetChannelItems(query, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(query.FolderId))
        {
            return result;
        }

        var folders = result.Items.Where(i => i.Name == SearchOnlyFolder.Name && i.Type == ChannelItemType.Folder).ToList();
        if (folders.Count == 0)
        {
            return result;
        }

        Assert.Single(folders);
        Assert.Same(folders[0], result.Items[^1]);
        var items = result.Items.Take(result.Items.Count - 1).ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }
}
