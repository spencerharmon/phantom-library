using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// Restores the channel BaseItem behind a lost materialised file.
///
/// Correcting <c>materialised_state</c> is not enough: Jellyfin's
/// <c>BaseItem.GetMediaSources</c> builds a static source from the persisted
/// <c>BaseItem.Path</c> (id = <c>item.Id:N</c>) BEFORE any
/// <c>IMediaSourceProvider</c> runs, and providers can only add sources.
/// A stale BaseItem therefore keeps advertising the dead file. Recovery
/// re-runs the targeted channel refresh, which rebuilds the item from the
/// corrected DB state as a Phantom item whose only static source is the
/// native-open opener. Shared by PlaybackInfo (before core computes sources)
/// and the periodic reconcile task.
/// </summary>
public sealed class MaterialisedItemRecovery
{
    private const string OpenTokenMarker = "phantom:";

    private readonly PhantomDb _db;
    private readonly ChannelStateProvider _state;
    private readonly IChannelItemRefreshManager _refresh;
    private readonly ILogger<MaterialisedItemRecovery> _logger;

    public MaterialisedItemRecovery(
        PhantomDb db,
        ChannelStateProvider state,
        IChannelItemRefreshManager refresh,
        ILogger<MaterialisedItemRecovery> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Ensure <paramref name="item"/> never advertises a missing materialised
    /// file. Returns true when it corrected state and/or rebuilt the item.
    /// Only Phantom movie/episode channel items are considered.
    /// </summary>
    public async Task<bool> EnsureLiveAsync(BaseItem item, string origin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!ChannelIds.IsPhantom(item.ChannelId)
            || !ChannelItemId.TryParse(item.ExternalId, out var parsed)
            || parsed.Kind is not (ChannelItemId.KindMovie or ChannelItemId.KindEpisode))
        {
            return false;
        }

        var movie = parsed.Kind == ChannelItemId.KindMovie;
        var stored = await _db.GetMaterialisedStateAsync(
            parsed.TmdbId!.Value,
            movie ? "movie" : "episode",
            movie ? ChannelItemId.Sentinel : parsed.Season!.Value,
            movie ? ChannelItemId.Sentinel : parsed.Episode!.Value,
            ct).ConfigureAwait(false);
        var live = await MaterialisedFileState.CheckAsync(_db, stored, _logger, origin, ct).ConfigureAwait(false);
        var corrected = stored is not null && live is null;

        // The BaseItem itself may still name a dead file even when the row was
        // already corrected elsewhere (open path, an earlier access, a raced
        // replacement binding). Only an absolute path that is gone counts;
        // the empty path of a Phantom opener item is the healthy unmaterialised state.
        var itemPath = item.Path;
        var deadPath = !string.IsNullOrEmpty(itemPath) && Path.IsPathRooted(itemPath) && !File.Exists(itemPath);
        if (!corrected && !deadPath)
        {
            return false;
        }

        await RefreshAsync(movie, parsed, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "[MaterialisedFiles] rebuilt {ExternalId} (item {ItemId}) after lost file {Path}; origin={Origin} correctedRow={Corrected}",
            item.ExternalId, item.Id, itemPath, origin, corrected);
        return true;
    }

    /// <summary>Rebuild the channel item for a corrected registration row.</summary>
    public Task RefreshAsync(MaterialisedStateRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var movie = row.Type == "movie";
        var id = movie ? ChannelItemId.ForMovie(row.TmdbId) : ChannelItemId.ForEpisode(row.TmdbId, row.Season, row.Episode);
        return RefreshAsync(movie, id, ct);
    }

    private async Task RefreshAsync(bool movie, ChannelItemId id, CancellationToken ct)
    {
        var kind = movie ? ChannelStateProvider.KindMovies : ChannelStateProvider.KindShows;
        _state.BumpDataVersion(kind);
        await _refresh.RefreshChannelItemAsync(ChannelIds.For(kind), id.Encode(), new ChannelItemRefreshOptions
        {
            ForceUpdate = true,
            ForceProbe = false,
            InvalidateMediaInfoCache = true,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The item's single logical version keeps its identity across file loss.
    /// A client that selected the materialised source (id == <c>item.Id</c>, as
    /// produced by core's <c>GetVersionInfo</c>) before the loss must get the
    /// opener that replaced it, not core's empty MediaSourceId filter result.
    /// Returns the replacement source id, or null when the selection is
    /// unchanged (a still-present source, a foreign id, or not exactly one opener).
    /// </summary>
    public static string? ReplacementSourceId(Guid itemId, string? requested, IReadOnlyList<MediaSourceInfo> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(requested)
            || !Guid.TryParse(requested, out var requestedId)
            || requestedId != itemId
            || current.Any(s => string.Equals(s.Id, requested, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var openers = current
            .Where(s => s.RequiresOpening && (s.OpenToken ?? string.Empty).Contains(OpenTokenMarker, StringComparison.Ordinal))
            .ToList();
        return openers.Count == 1 && current.Count == 1 ? openers[0].Id : null;
    }
}
