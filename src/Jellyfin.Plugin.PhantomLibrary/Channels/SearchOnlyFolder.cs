using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;

namespace Jellyfin.Plugin.PhantomLibrary.Channels;

/// <summary>
/// The "Not yet available" folder each phantom channel lists at its root. It is the
/// persistent Jellyfin parent for catalogued titles with no confirmed source (unprobed,
/// unavailable, below the series episode threshold, or just imported by a search):
/// core's channel refresh deletes every child of a parent that the parent's listing
/// omits, so without a real parent those titles could never exist as searchable items.
/// Keeping them under their own folder keeps them out of the main browse list and the
/// Home shelves while making them searchable and reachable from the full-page
/// "Include unavailable" view — the channel's own "unavailable" toggle.
/// </summary>
internal static class SearchOnlyFolder
{
    /// <summary>Display name of the folder tile.</summary>
    public const string Name = "Not yet available";

    /// <summary>
    /// <c>plugin_meta</c> key (shared phantom DB, so both blue/green colours agree) that turns
    /// the folder on. Off until every colour runs a build that lists the folder: an older
    /// colour's root walk would otherwise delete the folder and everything under it on each
    /// warmup, and the newer colour would recreate it — mass churn on the shared Jellyfin DB.
    /// </summary>
    public const string EnabledMetaKey = "search_only_folder_enabled";

    private static readonly TimeSpan EnabledCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PhantomDb, EnabledCache> EnabledByDb = new();

    /// <summary>Whether the folder is switched on (cached for a minute per DB).</summary>
    public static async Task<bool> IsEnabledAsync(PhantomDb db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var cache = EnabledByDb.GetOrCreateValue(db);
        if (cache.Expires > DateTimeOffset.UtcNow)
        {
            return cache.Value;
        }

        var value = string.Equals(await db.GetMetaAsync(EnabledMetaKey, ct).ConfigureAwait(false), "1", StringComparison.Ordinal);
        cache.Value = value;
        cache.Expires = DateTimeOffset.UtcNow + EnabledCacheTtl;
        return value;
    }

    /// <summary>Switches the folder on or off (shared by every colour).</summary>
    public static async Task SetEnabledAsync(PhantomDb db, bool enabled, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        await db.SetMetaAsync(EnabledMetaKey, enabled ? "1" : "0", ct).ConfigureAwait(false);
        EnabledByDb.GetOrCreateValue(db).Expires = DateTimeOffset.MinValue;
    }

    private sealed class EnabledCache
    {
        public bool Value { get; set; }

        public DateTimeOffset Expires { get; set; } = DateTimeOffset.MinValue;
    }

    private static readonly AsyncLocal<WalkContext?> Walk = new();

    /// <summary>
    /// True when <paramref name="externalId"/> is browse-visible again but its Jellyfin item is
    /// still parented under the folder (known only during the warmup's folder walk). The folder
    /// keeps listing such items so core re-parents them to the root on the following root walk
    /// instead of deleting them here — a delete would drop the item's user data.
    /// </summary>
    public static bool IsKept(string externalId)
    {
        var walk = Walk.Value;
        return walk is not null && walk.ChildIds.Contains(walk.IdOf(externalId));
    }

    /// <summary>Scopes the folder's current children for the current async flow (the warmup's folder walk).</summary>
    public static IDisposable EnterWalk(IReadOnlySet<Guid> childIds, Func<string, Guid> idOf)
    {
        var previous = Walk.Value;
        Walk.Value = new WalkContext(childIds, idOf);
        return new Restore(previous);
    }

    /// <summary>The root-level folder tile.</summary>
    public static ChannelItemInfo FolderItem(string folderId) => new()
    {
        Id = folderId,
        Name = Name,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
        Overview = "Titles Phantom Library knows about but has no confirmed source for yet. They appear in search and become playable here or in the main list once a source is found.",
    };

    private sealed record WalkContext(IReadOnlySet<Guid> ChildIds, Func<string, Guid> IdOf);

    private sealed class Restore : IDisposable
    {
        private readonly WalkContext? _previous;

        public Restore(WalkContext? previous) => _previous = previous;

        public void Dispose() => Walk.Value = _previous;
    }
}
