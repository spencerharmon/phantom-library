using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Channels;

/// <summary>
/// "Phantom Shows" channel — hierarchical Series → Season → Episode
/// folder navigation backed by:
///   1. discovery_cache (type="series") + materialised_state (type
///      ="episode", projected to distinct series tmdb_ids) for the
///      top-level series listing,
///   2. ITmdbClient.GetSeriesAsync for season counts,
///   3. ITmdbClient.GetSeasonAsync + tmdb_episode_cache for the
///      per-episode display metadata,
///   4. materialised_state for FUSE-path resolution vs native opening source.
///
/// Same single-id-per-logical-item discipline as PhantomMoviesChannel
/// (plan §3.3 + critic round 3 BLOCKER 1): series_&lt;tmdb&gt; folders,
/// season_&lt;tmdb&gt;_s&lt;NN&gt; folders, episode_&lt;tmdb&gt;_s&lt;NN&gt;e&lt;NN&gt;
/// media items, stable across the phantom → materialised transition so
/// UserData survives.
///
/// Stage 5.1 implementation per <c>docs/plans/channel-handoff.md</c>.
///
/// Per-user visibility (REQ-M14-PER-USER Surface 3): every browse path
/// (top-level series list, series → seasons, season → episodes, and their
/// orphan/external-file equivalents) filters by the querying
/// <see cref="InternalChannelItemQuery.UserId"/>'s hidden set. Hiding is
/// title-level — a hidden series short-circuits its seasons/episodes browse
/// entirely, matching <c>PhantomDb.IsEpisodeVisibleAsync(userId,…)</c>'s own
/// "episode visible iff parent series is both server-visible and not hidden"
/// contract, so there is no separate per-episode hide call needed here.
/// <see cref="IHasCacheKey"/> partitions Jellyfin's on-disk channel-item cache
/// per user (see <see cref="PhantomMoviesChannel"/> for why).
/// </summary>
public sealed partial class PhantomShowsChannel
    : IChannel, IChannelItemRefresh, ISupportsMediaProbe, IHasCacheKey
{
    private const string OrphanSeriesPrefix = "orphanseries_";
    private const string OrphanSeasonPrefix = "orphanseason_";
    private const string OrphanEpisodePrefix = "orphanepisode_";
    private const string DataVersionSalt = "rich-season-v2";
    private static readonly string[] ExternalTags = { "external" };

    [GeneratedRegex(@"[sS](?<season>\d{1,3})[eE](?<episode>\d{1,4})")]
    private static partial Regex EpisodeNumberRegex();

    private readonly PhantomDb _db;
    private readonly ITmdbClient _tmdb;
    private readonly SplashSourceProvider _splashSource;
    private readonly ChannelStateProvider _state;
    private readonly GostreamFilesystemEnumerator _enumerator;
    private readonly Dictionary<string, int> _gostreamSeriesTmdbByPath = new(StringComparer.Ordinal);
    private readonly IMediaEncoder? _mediaEncoder;
    private readonly ILogger<PhantomShowsChannel> _logger;
    private readonly Func<string?> _languageProvider;
    private readonly Func<PluginConfiguration> _configProvider;

    /// <summary>
    /// Test seam (p10-netflix-style-rows): overrides the configuration source so
    /// tests can toggle <see cref="PluginConfiguration.CuratedRowsEnabled"/>
    /// without a live <c>Plugin.Instance</c>. Unlike the movies channel the base
    /// field must stay <c>readonly</c> for its language-provider callers, so the
    /// override is a separate nullable field consulted first.
    /// </summary>
    private Func<PluginConfiguration>? _configProviderOverride;

    internal void SetConfigurationProviderForTests(Func<PluginConfiguration> provider)
        => _configProviderOverride = provider ?? throw new ArgumentNullException(nameof(provider));

    private PluginConfiguration CurrentConfiguration()
        => (_configProviderOverride ?? _configProvider)();

    public PhantomShowsChannel(
        PhantomDb db,
        ITmdbClient tmdb,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        GostreamFilesystemEnumerator enumerator,
        ILogger<PhantomShowsChannel> logger)
        : this(db, tmdb, splashSource, state, enumerator, null, logger,
               () => Plugin.Instance?.Configuration?.DiscoveryLanguage)
    {
    }

    public PhantomShowsChannel(
        PhantomDb db,
        ITmdbClient tmdb,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        GostreamFilesystemEnumerator enumerator,
        IMediaEncoder mediaEncoder,
        ILogger<PhantomShowsChannel> logger)
        : this(db, tmdb, splashSource, state, enumerator, mediaEncoder, logger,
               () => Plugin.Instance?.Configuration?.DiscoveryLanguage)
    {
    }

    internal PhantomShowsChannel(
        PhantomDb db,
        ITmdbClient tmdb,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        GostreamFilesystemEnumerator enumerator,
        ILogger<PhantomShowsChannel> logger,
        Func<string?> languageProvider)
        : this(db, tmdb, splashSource, state, enumerator, null, logger, languageProvider)
    {
    }

    internal PhantomShowsChannel(
        PhantomDb db,
        ITmdbClient tmdb,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        GostreamFilesystemEnumerator enumerator,
        IMediaEncoder? mediaEncoder,
        ILogger<PhantomShowsChannel> logger,
        Func<string?> languageProvider)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _tmdb = tmdb ?? throw new ArgumentNullException(nameof(tmdb));
        _splashSource = splashSource ?? throw new ArgumentNullException(nameof(splashSource));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _mediaEncoder = mediaEncoder;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _languageProvider = languageProvider ?? throw new ArgumentNullException(nameof(languageProvider));
        _configProvider = () => Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    /// <inheritdoc />
    public string Name => ChannelIds.ShowsName;

    /// <inheritdoc />
    public string Description => "Phantom Library — TV discovery + on-demand materialise via gostream.";

    /// <inheritdoc />
    public string DataVersion => _state.DataVersion(ChannelStateProvider.KindShows) + ":fs:" + _enumerator.ShowsVersion() + ":" + DataVersionSalt;

    /// <summary>
    /// Partitions Jellyfin's on-disk channel-item cache by requesting user —
    /// see <see cref="PhantomMoviesChannel.GetCacheKey"/> for the full rationale
    /// (REQ-M14-PER-USER Surface 3 cache cross-contamination fix).
    /// </summary>
    public string? GetCacheKey(string? userId) => ChannelWarmupScope.CacheKeyFor(userId);

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures()
    {
        return new InternalChannelFeatures
        {
            ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Episode },
            MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
            DefaultSortFields = new List<ChannelItemSortField>(ChannelSortHelper.SupportedSortFields),
            SupportsSortOrderToggle = true,
        };
    }

    /// <inheritdoc />
    public bool IsEnabledFor(string userId) => true;

    /// <summary>
    /// Sentinel <see cref="InternalChannelItemQuery.FolderId"/> for the
    /// search/BaseItem emission path (p6-search-list-surface-split): unlike
    /// the browse LIST root (empty <c>FolderId</c>, filtered to series with
    /// &gt;= <c>SeriesMinAvailableEpisodes</c> available/materialised
    /// episodes), this folder emits the FULL series catalogue — including
    /// series with too few (or zero) available episodes — so a periodic
    /// sync (see <c>DiscoveryRefreshTask</c>) can walk it and let Jellyfin's
    /// channel manager persist every catalogued series as a real, globally-
    /// searchable BaseItem. It is never linked to from the UI.
    /// </summary>
    public const string SearchSyncFolderId = "__search_sync_shows__";

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var userId = query.UserId;

        if (string.Equals(query.FolderId, SearchSyncFolderId, StringComparison.Ordinal))
        {
            return await GetSearchOnlyItemsAsync(userId, cancellationToken).ConfigureAwait(false);
        }

        // restore-latest-row-and-drop-folders: Guid.Empty + no FolderId is
        // exactly the shape core's ChannelManager.RefreshLatestChannelItems
        // issues to populate the Home "Latest in Phantom Shows" row (see
        // GetLatestMedia below) — it never sets InternalItemsQuery.User, so the
        // query reaching us has UserId=Guid.Empty; a real interactive Home/
        // browse load always carries the authenticated user's id. Category
        // FOLDERS are gone (curated-row tiles are now Home shelves only, via
        // PhantomLibraryShelvesController/BuildShelfRowsAsync). Unlike movies,
        // series items are inherently ChannelItemType.Folder (the whole point
        // of series -> season -> episode navigation), so core's per-folder
        // recursion would deep-enumerate every visible series's seasons/
        // episodes on every Home load. Route this shape to a flat, bounded,
        // Media-typed (never Folder) episode list instead — nothing in it is a
        // Folder, so core never recurses into it.
        // ttfb-warmup-userless-root-churn: warmup gets the full series root.
        // 2026-12-05: the userless root always returns the full series root (see the note in
        // PhantomMoviesChannel.GetChannelItems): a latest-episodes subset made core's
        // GetChannelItemsInternal delete every series BaseItem (~11k live) and their seasons.

        if (string.IsNullOrEmpty(query.FolderId))
        {
            var flat = await BuildTopLevelSeriesItemsAsync(userId, cancellationToken).ConfigureAwait(false);

            // p10-relevance-sort: default blended order comes from the DB query;
            // an explicit sort re-sorts the whole list.
            ChannelSortHelper.ApplyExplicitSort(flat, query.SortBy, query.SortDescending);

            // "Not yet available" folder: always listed (last) so core keeps it and its series.
            if (await SearchOnlyFolder.IsEnabledAsync(_db, cancellationToken).ConfigureAwait(false))
            {
                flat.Add(SearchOnlyFolder.FolderItem(SearchSyncFolderId));
            }

            // home-shelves-web-shim: the channel root is ALWAYS the flat series
            // list now. Curated categories are surfaced as Netflix-style titled
            // horizontal shelves on the Home screen (phantomShelves.js +
            // PhantomLibraryShelvesController), not as clickable folder tiles.
            return new ChannelItemResult { Items = flat, TotalRecordCount = flat.Count };
        }

        if (TryParseOrphanSeriesId(query.FolderId, out var orphanSeriesHash))
        {
            return await GetOrphanSeasonsAsync(userId, orphanSeriesHash, cancellationToken).ConfigureAwait(false);
        }

        if (TryParseOrphanSeasonId(query.FolderId, out var orphanSeasonSeriesHash, out var orphanSeason))
        {
            return await GetOrphanEpisodesAsync(userId, orphanSeasonSeriesHash, orphanSeason, cancellationToken).ConfigureAwait(false);
        }

        if (!ChannelItemId.TryParse(query.FolderId, out var parsed))
        {
            return EmptyResult();
        }

        return parsed.Kind switch
        {
            ChannelItemId.KindSeries =>
                await GetSeasonsForSeriesAsync(userId, parsed.TmdbId!.Value, cancellationToken).ConfigureAwait(false),
            ChannelItemId.KindSeason =>
                await GetEpisodesForSeasonAsync(userId, parsed.TmdbId!.Value, parsed.Season!.Value, cancellationToken).ConfigureAwait(false),
            _ => EmptyResult(),
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (TryParseOrphanEpisodeId(id, out var orphanEpisodeHash))
        {
            var orphan = await _enumerator.LookupOrphanEpisodeByHashAsync(orphanEpisodeHash, cancellationToken).ConfigureAwait(false);
            return orphan is null ? Array.Empty<MediaSourceInfo>() : new[] { await FuseMediaSourceAsync(orphan.Path, cancellationToken, probe: true).ConfigureAwait(false) };
        }

        if (!ChannelItemId.TryParse(id, out var parsed))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        if (parsed.Kind != ChannelItemId.KindEpisode)
        {
            // Series/season folders carry no playable MediaSource; any
            // other kind is foreign to this channel.
            return Array.Empty<MediaSourceInfo>();
        }

        var state = await _db.GetMaterialisedStateAsync(
            parsed.TmdbId!.Value, "episode", parsed.Season!.Value, parsed.Episode!.Value,
            cancellationToken).ConfigureAwait(false);

        if (state is null)
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var path = GostreamPathResolver.ResolveEpisodePath(state.FusePath);
        return File.Exists(path)
            ? new[] { await FuseMediaSourceAsync(path, cancellationToken, probe: true).ConfigureAwait(false) }
            : Array.Empty<MediaSourceInfo>();
    }

    // NOT ISupportsLatestMedia (2026-12-05) — see the note in PhantomMoviesChannel: core's latest
    // refresh deletes every channel item missing from the bounded root result.
    // History: restore-latest-row-and-drop-folders re-added ISupportsLatestMedia —
    // see the matching (fuller) note in PhantomMoviesChannel. Series folders
    // are no longer reachable from the Guid.Empty/no-FolderId root query core's
    // RefreshLatestChannelItems issues (it now hits the flat, bounded,
    // Media-only BuildLatestEpisodeItemsAsync fast-path above), so the
    // per-folder recursion that used to deep-enumerate every series's
    // seasons/episodes on every Home load no longer triggers.
    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
        => await BuildLatestEpisodeItemsAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        return Task.FromResult(new DynamicImageResponse { HasImage = false });
    }

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <inheritdoc />
    public async Task<ChannelItemInfo> GetChannelItemAsync(string channelItemExternalId, CancellationToken cancellationToken)
    {
        if (TryParseOrphanEpisodeId(channelItemExternalId, out var orphanEpisodeHash))
        {
            var orphan = await _enumerator.LookupOrphanEpisodeByHashAsync(orphanEpisodeHash, cancellationToken).ConfigureAwait(false);
            return orphan is null ? null! : await BuildOrphanEpisodeItemAsync(orphan, cancellationToken).ConfigureAwait(false) ?? null!;
        }

        if (TryParseOrphanSeriesId(channelItemExternalId, out var orphanSeriesHash))
        {
            var series = await FindOrphanSeriesAsync(orphanSeriesHash, cancellationToken).ConfigureAwait(false);
            return series is null ? null! : BuildOrphanSeriesItem(series);
        }

        if (TryParseOrphanSeasonId(channelItemExternalId, out var orphanSeasonSeriesHash, out var orphanSeason))
        {
            var series = await FindOrphanSeriesAsync(orphanSeasonSeriesHash, cancellationToken).ConfigureAwait(false);
            var season = series?.Seasons.FirstOrDefault(s => s.SeasonNumber == orphanSeason);
            return series is null || season is null ? null! : BuildOrphanSeasonItem(series, season);
        }

        // Critic round 3 IMPORTANT 5 fix: explicit per-kind branching so
        // the patched RefreshChannelItemAsync post-flight refresh
        // resolves the exact external id the materialiser asked about,
        // instead of falling back to root paging (which only emits
        // series-level folders). Without this branch, an episode's
        // post-flight refresh silently no-ops, BaseItem.Path stays at
        // splash, and the user plays splash post-materialise.
        if (!ChannelItemId.TryParse(channelItemExternalId, out var parsed))
        {
            return null!;
        }

        switch (parsed.Kind)
        {
            case ChannelItemId.KindSeries:
                {
                    var item = await BuildSeriesItemAsync(parsed.TmdbId!.Value, cancellationToken).ConfigureAwait(false);
                    return item ?? null!;
                }

            case ChannelItemId.KindSeason:
                {
                    var item = await BuildSeasonItemAsync(parsed.TmdbId!.Value, parsed.Season!.Value, cancellationToken).ConfigureAwait(false);
                    return item ?? null!;
                }

            case ChannelItemId.KindEpisode:
                {
                    var materialised = await _db.GetMaterialisedStateAsync(
                        parsed.TmdbId!.Value, "episode", parsed.Season!.Value, parsed.Episode!.Value,
                        cancellationToken).ConfigureAwait(false);
                    var item = await BuildEpisodeItemAsync(
                        parsed.TmdbId.Value, parsed.Season.Value, parsed.Episode.Value,
                        materialised, cancellationToken).ConfigureAwait(false);
                    return item ?? null!;
                }

            default:
                return null!;
        }
    }

    private int SeriesMinAvailableEpisodes()
        => Math.Max(1, _configProvider().SeriesMinAvailableEpisodes);

    /// <summary>
    /// True iff <paramref name="userId"/> is a real caller (not
    /// <see cref="Guid.Empty"/>) and has hidden this series tmdb id
    /// (REQ-M14-PER-USER Surface 3). <see cref="Guid.Empty"/> — no user context,
    /// e.g. a system/background caller — never filters. Hiding is title-level:
    /// this single series-level check is sufficient to hide the series's
    /// seasons and episodes too (every browse method that reaches a season or
    /// episode listing calls this, or the per-user <c>IsSeriesVisibleAsync</c>
    /// overload composing the identical check, first).
    /// </summary>
    private Task<bool> IsHiddenForUserAsync(Guid userId, int seriesTmdbId, CancellationToken ct)
        => userId == Guid.Empty
            ? Task.FromResult(false)
            : _db.IsItemHiddenAsync(userId, seriesTmdbId, "series", ct);

    // ----------------------------------------------------------------
    // Browse paths
    // ----------------------------------------------------------------

    private async Task<List<ChannelItemInfo>> BuildTopLevelSeriesItemsAsync(Guid userId, CancellationToken ct)
    {
        using var flowScope = PhantomFlowMetrics.Time(PhantomFlowMetrics.FlowListView, _db.Backend);
        var seen = new HashSet<int>();
        var items = new List<ChannelItemInfo>();

        // Visible series are derived from available episode phantoms plus
        // materialised episodes. Raw discovery-only series stay hidden until
        // the availability worker finds at least one playable episode. A real
        // (non-empty) userId additionally subtracts that user's hidden set
        // (REQ-M14-PER-USER Surface 3).
        var visible = userId == Guid.Empty
            ? await _db.ListVisibleSeriesRowsAsync(SeriesMinAvailableEpisodes(), CurrentConfiguration().DeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false)
            : await _db.ListVisibleSeriesRowsAsync(userId, SeriesMinAvailableEpisodes(), CurrentConfiguration().DeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);
        foreach (var row in visible)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(row.Metadata.TmdbId))
            {
                continue;
            }

            items.Add(BuildSeriesItemFromMetadata(row.Metadata));
        }

        IReadOnlyList<GostreamSeriesEntry> orphanSeries;
        try
        {
            orphanSeries = await _enumerator.EnumerateSeriesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orphan TV enumeration failed; skipping gostream-only TV series this tick");
            orphanSeries = Array.Empty<GostreamSeriesEntry>();
        }

        var eligibleSeries = orphanSeries
            .Where(series => series.Seasons.Count > 0 && series.Seasons.Any(s => s.Episodes.Count > 0))
            .ToList();

        // ttfb-shows-root-bulk-enrichment: resolve the common (already
        // catalogued) case with a page-size-independent number of round
        // trips — one bulk path->tmdb lookup, one bulk metadata fetch and one
        // hidden-set fetch — instead of 2-3 sequential round trips PER series
        // directory. Uncached directories fall back to the per-series
        // title/year resolution (cold path, unchanged behaviour).
        var prefetched = await PrefetchEnrichedGostreamSeriesAsync(eligibleSeries, ct).ConfigureAwait(false);
        HashSet<int>? hiddenSeries = null;

        foreach (var series in eligibleSeries)
        {
            ct.ThrowIfCancellationRequested();

            EnrichedGostreamSeries? enriched;
            if (prefetched.TryGetValue(series.DirectoryPath, out var hit))
            {
                enriched = hit;
            }
            else
            {
                enriched = await TryResolveEnrichedGostreamSeriesAsync(series, ct).ConfigureAwait(false);
            }

            if (enriched is not null)
            {
                if (seen.Contains(enriched.TmdbId))
                {
                    continue;
                }

                // A hidden series must disappear even when it is backed by a
                // real gostream directory — the visible-series query above
                // already excluded it from `seen`, so without this check the
                // external resolution would leak it straight back in here.
                // One hidden-set fetch per browse, membership checked in memory.
                hiddenSeries ??= new HashSet<int>(
                    await _db.ListHiddenTmdbIdsAsync(userId, "series", ct).ConfigureAwait(false));
                if (hiddenSeries.Contains(enriched.TmdbId))
                {
                    continue;
                }

                items.Add(BuildExternalSeriesItemFromMetadata(enriched.Metadata));
                seen.Add(enriched.TmdbId);
                continue;
            }

            items.Add(BuildOrphanSeriesItem(series));
        }

        // p10-relevance-sort: default order is materialised/available-first +
        // relevance_score + recency from ListVisibleSeriesRowsAsync, with
        // orphan-only series appended after it. The caller applies any explicit
        // sort and/or p10-netflix-style-rows categorisation on top.
        return items;
    }

    /// <summary>
    /// Cap on the number of items <see cref="BuildLatestEpisodeItemsAsync"/> /
    /// <see cref="GetLatestMedia"/> return — keeps the Home "Latest in Phantom
    /// Shows" row bounded even if the materialised set grows large.
    /// </summary>
    private const int LatestItemLimit = 20;

    /// <summary>
    /// restore-latest-row-and-drop-folders: the O(recent) fast-path body for
    /// the Shows channel. Reads only <c>materialised_state</c> (type=episode,
    /// already ordered by <c>materialised_at DESC</c> — see
    /// <see cref="PhantomDb.ListMaterialisedStateAsync"/>), bounded by
    /// <see cref="LatestItemLimit"/> — never the full series catalogue scan
    /// <see cref="BuildTopLevelSeriesItemsAsync"/> does (gostream orphan
    /// enumeration + per-series TMDB lookups). Every returned item is a plain
    /// <see cref="ChannelItemType.Media"/> episode (via the existing
    /// <see cref="BuildEpisodeItemAsync"/> builder) — never a Folder — so core's
    /// per-folder recursion in RefreshLatestChannelItems has nothing to recurse
    /// into.
    /// </summary>
    private async Task<List<ChannelItemInfo>> BuildLatestEpisodeItemsAsync(CancellationToken ct)
    {
        using var flowScope = PhantomFlowMetrics.Time(PhantomFlowMetrics.FlowEpisodeListing, _db.Backend);
        var recent = await _db.ListMaterialisedStateAsync("episode", ct).ConfigureAwait(false);
        var items = new List<ChannelItemInfo>();
        foreach (var state in recent.Take(LatestItemLimit))
        {
            ct.ThrowIfCancellationRequested();
            var item = await BuildEpisodeItemAsync(state.TmdbId, state.Season, state.Episode, state, ct).ConfigureAwait(false);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        flowScope.ItemCount = items.Count;
        return items;
    }

    /// <summary>
    /// p10-netflix-style-rows: categorise the built top-level series folders
    /// into curated rows. Bounded — derived purely from the already-pruned,
    /// relevance-ordered series list (no O(catalogue) DB scan), capped per row
    /// by config. Series items are folders; their own fields (DateCreated =
    /// fetched_at, CommunityRating, Genres, phantom tag) drive classification.
    /// </summary>
    private static IReadOnlyList<CuratedRow> BuildCuratedRows(
        List<ChannelItemInfo> seriesItems,
        Configuration.PluginConfiguration config)
        => BuildCuratedRows(seriesItems, config, config.CuratedRowSize);

    private static IReadOnlyList<CuratedRow> BuildCuratedRows(
        List<ChannelItemInfo> seriesItems,
        Configuration.PluginConfiguration config,
        int rowSize)
    {
        var candidates = new List<RowCandidate>(seriesItems.Count);
        foreach (var item in seriesItems)
        {
            candidates.Add(CuratedRows.Classify(item));
        }

        return CuratedRows.Build(
            candidates,
            new CuratedRowConfig(rowSize, config.CuratedGenreRowMinItems, DateTime.UtcNow));
    }

    /// <summary>
    /// home-shelves-web-shim: build the curated rows for the Home-screen
    /// shelves surface (served by <c>PhantomLibraryShelvesController</c> and
    /// rendered by the injected <c>phantomShelves.js</c>). Reuses the exact
    /// bounded top-level-series build and tested <see cref="CuratedRows"/>
    /// categorisation the old folder view used, so shelves stay O(recent)/
    /// O(row-size). Each member is a <c>series_&lt;tmdb&gt;</c> item; the
    /// controller maps it to its navigable Jellyfin Series guid.
    /// </summary>
    internal Task<IReadOnlyList<CuratedRow>> BuildShelfRowsAsync(Guid userId, CancellationToken cancellationToken)
        => BuildShelfRowsAsync(userId, CurrentConfiguration().CuratedRowSize, includeUnavailable: false, Array.Empty<Library.ProviderCollectionSnapshot>(), cancellationToken);

    /// <summary>
    /// TV counterpart of <see cref="PhantomMoviesChannel"/>'s overload: explicit row size,
    /// optional unavailable/unprobed series (full-page toggle only), plus one row per
    /// streaming service / network. Members are <c>series_&lt;tmdb&gt;</c> items.
    /// </summary>
    internal async Task<IReadOnlyList<CuratedRow>> BuildShelfRowsAsync(
        Guid userId,
        int rowSize,
        bool includeUnavailable,
        IReadOnlyList<Library.ProviderCollectionSnapshot> collections,
        CancellationToken cancellationToken)
    {
        var config = CurrentConfiguration();
        var flat = await BuildTopLevelSeriesItemsAsync(userId, cancellationToken).ConfigureAwait(false);
        if (includeUnavailable)
        {
            var hidden = await _db.ListHiddenTmdbIdsAsync(userId, "series", cancellationToken).ConfigureAwait(false);
            var emitted = new HashSet<string>(flat.Select(i => i.Id), StringComparer.Ordinal);
            var all = await GetSearchSyncItemsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in all.Items)
            {
                if (ChannelItemId.TryParse(item.Id, out var parsed) && parsed.TmdbId is int tmdb && hidden.Contains(tmdb))
                {
                    continue;
                }

                if (emitted.Add(item.Id))
                {
                    // Not in the browse-visible set: no confirmed playable episodes yet.
                    item.Tags = new List<string> { "phantom", "unavailable" };
                    flat.Add(item);
                }
            }
        }

        var rows = BuildCuratedRows(flat, config, rowSize);
        rows = await SwarmHealthRows.AppendHealthiestAsync(rows, flat, _db, "episode", config, rowSize, cancellationToken).ConfigureAwait(false);
        return rows.Concat(CuratedRows.BuildCollectionRows(flat, collections, isSeries: true, rowSize)).ToList();
    }

    /// <summary>
    /// TV counterpart of the movie channel's "Not yet available" folder: catalogued series
    /// not in the browse-visible root (unprobed, unavailable, below
    /// <see cref="SeriesMinAvailableEpisodes"/>, or search-imported), plus visible ones the
    /// warmup is moving back (<see cref="SearchOnlyFolder.IsKept"/>), minus the user's hidden.
    /// </summary>
    private async Task<ChannelItemResult> GetSearchOnlyItemsAsync(Guid userId, CancellationToken ct)
    {
        var visible = new HashSet<string>(
            (await BuildTopLevelSeriesItemsAsync(userId, ct).ConfigureAwait(false)).Select(i => i.Id),
            StringComparer.Ordinal);
        var hidden = userId == Guid.Empty
            ? (IReadOnlyCollection<int>)Array.Empty<int>()
            : await _db.ListHiddenTmdbIdsAsync(userId, "series", ct).ConfigureAwait(false);
        var all = await GetSearchSyncItemsAsync(ct).ConfigureAwait(false);
        var items = all.Items
            .Where(i => !visible.Contains(i.Id) || SearchOnlyFolder.IsKept(i.Id))
            .Where(i => !(ChannelItemId.TryParse(i.Id, out var parsed) && parsed.TmdbId is int tmdb && hidden.Contains(tmdb)))
            .ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>
    /// The search/BaseItem emission path (p6-search-list-surface-split):
    /// every discovered series, including those below
    /// <see cref="SeriesMinAvailableEpisodes"/> that the browse LIST root
    /// (<see cref="GetTopLevelSeriesAsync"/>) filters out. Tagged as
    /// "external" only for the (rare) case of a query result racing an
    /// external gostream directory; the normal case is a plain phantom
    /// series item — the badge overlay resolves its state live from
    /// materialise/availability state, not from a tag baked in here.
    /// </summary>
    private async Task<ChannelItemResult> GetSearchSyncItemsAsync(CancellationToken ct)
    {
        var items = new List<ChannelItemInfo>();
        var seen = new HashSet<int>();
        foreach (var row in await _db.ListAllSeriesRowsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(row.Metadata.TmdbId))
            {
                continue;
            }

            items.Add(BuildSeriesItemFromMetadata(row.Metadata));
        }

        return new ChannelItemResult
        {
            Items = items,
            TotalRecordCount = items.Count,
        };
    }

    private async Task<ChannelItemResult> GetSeasonsForSeriesAsync(Guid userId, int seriesTmdb, CancellationToken ct)
    {
        using var flowScope = PhantomFlowMetrics.Time(PhantomFlowMetrics.FlowSeasonListing, _db.Backend);
        // Title-level hide short-circuits the whole seasons browse for this
        // series (REQ-M14-PER-USER Surface 3). This must happen BEFORE the
        // visible-seasons/external-seasons union below: unlike the top-level
        // series list, `ListVisibleSeasonsAsync` and the external-file season
        // scan below are not themselves user-filtered, so without this early
        // return a hidden series's seasons would still leak through if this
        // folder is reached directly (e.g. a stale client-side id).
        if (await IsHiddenForUserAsync(userId, seriesTmdb, ct).ConfigureAwait(false))
        {
            return EmptyResult();
        }

        var visibleSeasons = await _db.ListVisibleSeasonsAsync(seriesTmdb, ct).ConfigureAwait(false);
        var externalSeries = await FindExternalSeriesByTmdbAsync(seriesTmdb, ct).ConfigureAwait(false);
        var externalSeasonNumbers = await ListExternalSeasonNumbersAsync(externalSeries, ct).ConfigureAwait(false);
        var seasonNumbers = visibleSeasons.Select(s => s.Season).Concat(externalSeasonNumbers).ToHashSet();
        var seriesVisible = userId == Guid.Empty
            ? await _db.IsSeriesVisibleAsync(seriesTmdb, SeriesMinAvailableEpisodes(), ct).ConfigureAwait(false)
            : await _db.IsSeriesVisibleAsync(userId, seriesTmdb, SeriesMinAvailableEpisodes(), ct).ConfigureAwait(false);
        if (seriesVisible)
        {
            var details = await SafeGetSeriesAsync(seriesTmdb, ct).ConfigureAwait(false);
            if (details is not null)
            {
                for (var seasonNumber = 1; seasonNumber <= details.NumberOfSeasons; seasonNumber++)
                {
                    seasonNumbers.Add(seasonNumber);
                }
            }
        }

        var items = new List<ChannelItemInfo>(seasonNumbers.Count);
        var emitted = new HashSet<int>();
        foreach (var seasonNumber in seasonNumbers.Order())
        {
            if (emitted.Contains(seasonNumber))
            {
                continue;
            }

            var external = externalSeries.FirstOrDefault(e => e.Series.Seasons.Any(s => s.SeasonNumber == seasonNumber));
            if (external is not null)
            {
                var seasonEntry = external.Series.Seasons.FirstOrDefault(s => s.SeasonNumber == seasonNumber)
                    ?? new GostreamSeasonEntry(seasonNumber, Array.Empty<GostreamFileEntry>());
                items.Add(await BuildExternalSeasonItemAsync(external.Metadata, seasonEntry, ct).ConfigureAwait(false));
            }
            else
            {
                var built = await BuildSeasonItemAsync(seriesTmdb, seasonNumber, ct).ConfigureAwait(false);
                if (built is null)
                {
                    continue;
                }

                items.Add(built);
            }

            emitted.Add(seasonNumber);
        }

        return new ChannelItemResult
        {
            Items = items,
            TotalRecordCount = items.Count,
        };
    }

    private async Task<ChannelItemResult> GetEpisodesForSeasonAsync(Guid userId, int seriesTmdb, int season, CancellationToken ct)
    {
        using var flowScope = PhantomFlowMetrics.Time(PhantomFlowMetrics.FlowEpisodeListing, _db.Backend);
        // Title-level hide short-circuits the whole episodes browse for this
        // series (REQ-M14-PER-USER Surface 3) — before any TMDB/cache work, for
        // the same completeness reason as GetSeasonsForSeriesAsync: the known-
        // episode rows and external-file episodes below are not themselves
        // user-filtered.
        if (await IsHiddenForUserAsync(userId, seriesTmdb, ct).ConfigureAwait(false))
        {
            return EmptyResult();
        }

        // Re-fetch the season from TMDB on browse so newly aired episodes
        // appear, but fall back to tmdb_episode_cache when TMDB is down or
        // rate-limiting. A transient season fetch failure must not make an
        // already-known season appear empty.
        var seasonDetails = await SafeGetSeasonAsync(seriesTmdb, season, ct).ConfigureAwait(false);

        var seriesMeta = await _db.GetTmdbMetadataAsync(seriesTmdb, "series", ct).ConfigureAwait(false);
        var seriesName = seriesMeta?.Title;

        var rows = new List<TmdbEpisodeRow>(seasonDetails?.Episodes.Count ?? 0);
        if (seasonDetails is not null && seasonDetails.Episodes.Count > 0)
        {
            // Upsert all episodes into tmdb_episode_cache and collect the
            // canonical row shape for use below.
            foreach (var e in seasonDetails.Episodes)
            {
                if (e.EpisodeNumber <= 0)
                {
                    continue;
                }

                var title = string.IsNullOrWhiteSpace(e.Name)
                    ? $"Episode {e.EpisodeNumber}"
                    : e.Name;
                var row = new TmdbEpisodeRow(
                    SeriesTmdbId: seriesTmdb,
                    Season: season,
                    Episode: e.EpisodeNumber,
                    Title: title,
                    Overview: e.Overview,
                    StillUrl: BuildImageUrl(e.StillPath),
                    AirDate: e.AirDate,
                    RuntimeMinutes: e.Runtime,
                    FetchedAt: DateTimeOffset.UtcNow);
                rows.Add(row);
            }

            // ttfb-list-load-episode-render-profile: one batched upsert for the
            // whole season instead of one DB round trip per episode.
            await _db.UpsertTmdbEpisodesAsync(rows, ct).ConfigureAwait(false);
        }
        else
        {
            rows.AddRange(await _db.ListEpisodesForSeasonAsync(seriesTmdb, season, ct).ConfigureAwait(false));
        }

        var externalSeries = await FindExternalSeriesByTmdbAsync(seriesTmdb, ct).ConfigureAwait(false);
        var externalEpisodes = externalSeries
            .SelectMany(e => e.Series.Seasons.Where(s => s.SeasonNumber == season).SelectMany(s => s.Episodes))
            .ToList();
        var externalByEpisode = SelectExternalEpisodeVariants(externalEpisodes)
            .Select(e => (Entry: e, Parsed: TryParseEpisodeNumber(Path.GetFileNameWithoutExtension(e.Path), out _, out var episodeNumber), Episode: episodeNumber))
            .Where(e => e.Parsed)
            .GroupBy(e => e.Episode)
            .ToDictionary(g => g.Key, g => g.First().Entry);
        var hasExternalSeries = externalSeries.Count > 0;
        // p6-search-list-surface-split: season-detail always emits the FULL
        // known-episode grid (Available/Unknown/Unavailable, per
        // BuildEpisodeItemFromRowAsync's live materialise/availability
        // lookup) regardless of whether the series clears
        // SeriesMinAvailableEpisodes to appear in the top-level browse LIST
        // (GetTopLevelSeriesAsync). A series being list-hidden for too few
        // available episodes must not also blank out its season/episode
        // detail view for a user who reached it via search or a direct
        // link — only an explicit per-user hide (checked above, before this
        // method does any other work) may do that.
        var externalSeriesName = hasExternalSeries ? externalSeries[0].Metadata.Title : null;
        var items = new List<ChannelItemInfo>(rows.Count + externalEpisodes.Count);
        var emittedEpisodes = new HashSet<int>();
        // ttfb-list-load-episode-render-profile: one season-keyed query for
        // every materialised episode instead of one lookup per episode row.
        var materialisedByEpisode = await _db.ListMaterialisedEpisodesForSeasonAsync(seriesTmdb, season, ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();

            if (externalByEpisode.TryGetValue(row.Episode, out var externalEpisode))
            {
                items.Add(await BuildExternalEpisodeItemFromRowAsync(row, externalEpisode, seriesName ?? externalSeriesName, ct).ConfigureAwait(false));
            }
            else
            {
                materialisedByEpisode.TryGetValue(row.Episode, out var materialised);
                items.Add(await BuildEpisodeItemFromRowAsync(row, materialised, seriesName, ct).ConfigureAwait(false));
            }

            emittedEpisodes.Add(row.Episode);
        }

        foreach (var externalEpisode in SelectExternalEpisodeVariants(externalEpisodes))
        {
            var hasEpisodeNumber = TryParseEpisodeNumber(Path.GetFileNameWithoutExtension(externalEpisode.Path), out _, out var episodeNumber);
            if (hasEpisodeNumber && emittedEpisodes.Contains(episodeNumber))
            {
                continue;
            }

            items.Add(await BuildOrphanEpisodeItemAsync(externalEpisode, ct).ConfigureAwait(false));
            if (hasEpisodeNumber)
            {
                emittedEpisodes.Add(episodeNumber);
            }
        }

        return new ChannelItemResult
        {
            Items = items,
            TotalRecordCount = items.Count,
        };
    }

    private async Task<ChannelItemResult> GetOrphanSeasonsAsync(Guid userId, string seriesHash, CancellationToken ct)
    {
        var series = await FindOrphanSeriesAsync(seriesHash, ct).ConfigureAwait(false);
        if (series is null)
        {
            return EmptyResult();
        }

        var enriched = await TryResolveEnrichedGostreamSeriesAsync(series, ct).ConfigureAwait(false);
        if (enriched is not null)
        {
            // The gostream directory has since resolved to a tmdb id (it was
            // still unresolved, hence orphan-prefixed, when the caller's stale
            // folder id was first minted) — apply the same title-level hide
            // guard as the normal series_<tmdb> path for parity.
            if (await IsHiddenForUserAsync(userId, enriched.TmdbId, ct).ConfigureAwait(false))
            {
                return EmptyResult();
            }

            var seasonNumbers = await ListExternalSeasonNumbersAsync(new[] { enriched }, ct).ConfigureAwait(false);
            var enrichedItems = new List<ChannelItemInfo>();
            foreach (var seasonNumber in seasonNumbers.Order())
            {
                enrichedItems.Add(await BuildExternalSeasonItemAsync(
                    enriched.Metadata,
                    series.Seasons.FirstOrDefault(s => s.SeasonNumber == seasonNumber)
                        ?? new GostreamSeasonEntry(seasonNumber, Array.Empty<GostreamFileEntry>()),
                    ct).ConfigureAwait(false));
            }

            return new ChannelItemResult { Items = enrichedItems, TotalRecordCount = enrichedItems.Count };
        }

        var items = series.Seasons
            .Where(s => s.Episodes.Count > 0)
            .OrderBy(s => s.SeasonNumber)
            .Select(s => BuildOrphanSeasonItem(series, s))
            .ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private async Task<ChannelItemResult> GetOrphanEpisodesAsync(Guid userId, string seriesHash, int seasonNumber, CancellationToken ct)
    {
        var series = await FindOrphanSeriesAsync(seriesHash, ct).ConfigureAwait(false);
        var season = series?.Seasons.FirstOrDefault(s => s.SeasonNumber == seasonNumber);
        if (series is null || season is null)
        {
            return EmptyResult();
        }

        var enriched = await TryResolveEnrichedGostreamSeriesAsync(series, ct).ConfigureAwait(false);
        if (enriched is not null)
        {
            return await GetEpisodesForSeasonAsync(userId, enriched.TmdbId, seasonNumber, ct).ConfigureAwait(false);
        }

        var items = new List<ChannelItemInfo>();
        foreach (var episode in SelectExternalEpisodeVariants(season.Episodes))
        {
            items.Add(await BuildOrphanEpisodeItemAsync(episode, ct).ConfigureAwait(false));
        }

        items = items
            .OrderBy(i => i.IndexNumber ?? int.MaxValue)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private async Task<GostreamSeriesEntry?> FindOrphanSeriesAsync(string seriesHash, CancellationToken ct)
    {
        foreach (var series in await _enumerator.EnumerateSeriesAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var id = ChannelItemId.ForOrphanPath(series.DirectoryPath);
            if (string.Equals(id.OrphanHash, seriesHash, StringComparison.Ordinal))
            {
                return series;
            }
        }

        return null;
    }

    private sealed record EnrichedGostreamSeries(int TmdbId, TmdbMetadataRow Metadata, GostreamSeriesEntry Series);

    private async Task<HashSet<int>> ListExternalSeasonNumbersAsync(IReadOnlyList<EnrichedGostreamSeries> externalSeries, CancellationToken ct)
    {
        var seasons = externalSeries
            .SelectMany(e => e.Series.Seasons)
            .Where(s => s.Episodes.Count > 0)
            .Select(s => s.SeasonNumber)
            .ToHashSet();
        foreach (var external in externalSeries)
        {
            var details = await SafeGetSeriesAsync(external.TmdbId, ct).ConfigureAwait(false);
            if (details is null)
            {
                continue;
            }

            for (var season = 1; season <= details.NumberOfSeasons; season++)
            {
                seasons.Add(season);
            }
        }

        return seasons;
    }

    private async Task<IReadOnlyList<EnrichedGostreamSeries>> FindExternalSeriesByTmdbAsync(int tmdbId, CancellationToken ct)
    {
        var matches = new List<EnrichedGostreamSeries>();
        foreach (var series in await _enumerator.EnumerateSeriesAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var enriched = await TryResolveEnrichedGostreamSeriesAsync(series, ct).ConfigureAwait(false);
            if (enriched is not null && enriched.TmdbId == tmdbId)
            {
                matches.Add(enriched);
            }
        }

        return matches;
    }

    /// <summary>
    /// ttfb-shows-root-bulk-enrichment: bulk form of
    /// <see cref="TryResolveEnrichedGostreamSeriesAsync"/> for every series
    /// directory whose path->tmdb mapping is already known (in-memory or
    /// persisted). Returns directoryPath -> enriched-or-null (null = cached
    /// id with no metadata row, same as the per-series path). Directories
    /// absent from the result have no cached mapping (or an unparseable
    /// name) and must go through the per-series resolver.
    /// </summary>
    private async Task<Dictionary<string, EnrichedGostreamSeries?>> PrefetchEnrichedGostreamSeriesAsync(
        IReadOnlyList<GostreamSeriesEntry> seriesList,
        CancellationToken ct)
    {
        var result = new Dictionary<string, EnrichedGostreamSeries?>(StringComparer.Ordinal);
        var tmdbByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var unknownPaths = new List<string>();
        foreach (var series in seriesList)
        {
            var (title, _) = ParseSeriesDirectoryName(Path.GetFileName(series.DirectoryPath));
            if (string.IsNullOrWhiteSpace(title) || tmdbByPath.ContainsKey(series.DirectoryPath))
            {
                continue;
            }

            int tmdbId;
            lock (_gostreamSeriesTmdbByPath)
            {
                _gostreamSeriesTmdbByPath.TryGetValue(series.DirectoryPath, out tmdbId);
            }

            if (tmdbId != 0)
            {
                tmdbByPath[series.DirectoryPath] = tmdbId;
            }
            else if (!unknownPaths.Contains(series.DirectoryPath, StringComparer.Ordinal))
            {
                unknownPaths.Add(series.DirectoryPath);
            }
        }

        if (unknownPaths.Count > 0)
        {
            var persisted = await _db.GetGostreamPathTmdbsAsync(unknownPaths, "series", ct).ConfigureAwait(false);
            foreach (var (path, tmdbId) in persisted)
            {
                if (tmdbId == 0)
                {
                    continue;
                }

                tmdbByPath[path] = tmdbId;
                lock (_gostreamSeriesTmdbByPath)
                {
                    _gostreamSeriesTmdbByPath[path] = tmdbId;
                }
            }
        }

        if (tmdbByPath.Count == 0)
        {
            return result;
        }

        var metadata = await _db.GetTmdbMetadataBatchAsync(tmdbByPath.Values.Distinct().ToList(), "series", ct).ConfigureAwait(false);
        foreach (var series in seriesList)
        {
            if (result.ContainsKey(series.DirectoryPath)
                || !tmdbByPath.TryGetValue(series.DirectoryPath, out var tmdbId))
            {
                continue;
            }

            result[series.DirectoryPath] = metadata.TryGetValue(tmdbId, out var meta)
                ? new EnrichedGostreamSeries(tmdbId, meta, series)
                : null;
        }

        return result;
    }

    private async Task<EnrichedGostreamSeries?> TryResolveEnrichedGostreamSeriesAsync(GostreamSeriesEntry series, CancellationToken ct)
    {
        var (title, year) = ParseSeriesDirectoryName(Path.GetFileName(series.DirectoryPath));
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        int tmdbId;
        lock (_gostreamSeriesTmdbByPath)
        {
            _gostreamSeriesTmdbByPath.TryGetValue(series.DirectoryPath, out tmdbId);
        }

        if (tmdbId == 0)
        {
            var persisted = await _db.GetGostreamPathTmdbAsync(series.DirectoryPath, "series", ct).ConfigureAwait(false);
            if (persisted is { } cached && cached != 0)
            {
                tmdbId = cached;
                lock (_gostreamSeriesTmdbByPath)
                {
                    _gostreamSeriesTmdbByPath[series.DirectoryPath] = tmdbId;
                }
            }
        }

        TmdbMetadataRow? metadata = null;
        if (tmdbId != 0)
        {
            metadata = await _db.GetTmdbMetadataAsync(tmdbId, "series", ct).ConfigureAwait(false);
        }
        else
        {
            metadata = await _db.FindTmdbMetadataByTitleYearAsync("series", title, year, ct).ConfigureAwait(false);
            if (metadata is null)
            {
                return null;
            }

            tmdbId = metadata.TmdbId;
            await _db.UpsertGostreamPathTmdbAsync(series.DirectoryPath, "series", tmdbId, ct).ConfigureAwait(false);
            lock (_gostreamSeriesTmdbByPath)
            {
                _gostreamSeriesTmdbByPath[series.DirectoryPath] = tmdbId;
            }
        }

        return metadata is null ? null : new EnrichedGostreamSeries(tmdbId, metadata, series);
    }

    private static TmdbMetadataRow MapSeriesDetails(TmdbSeriesDetails details)
    {
        return new TmdbMetadataRow(
            details.Id,
            "series",
            details.Name,
            ParseYear(details.FirstAirDate),
            details.Overview,
            BuildImageUrl(details.PosterPath),
            BuildImageUrl(details.BackdropPath),
            details.Genres,
            null,
            details.VoteAverage,
            details.OriginalName,
            DateTimeOffset.UtcNow);
    }

    // ----------------------------------------------------------------
    // Per-item builders (shared between browse + refresh paths)
    // ----------------------------------------------------------------

    private async Task<ChannelItemInfo?> BuildSeriesItemAsync(int seriesTmdb, CancellationToken ct)
    {
        var meta = await _db.GetTmdbMetadataAsync(seriesTmdb, "series", ct).ConfigureAwait(false);
        if (meta is null)
        {
            // Cold-cache miss; DiscoveryRefreshTask warms next tick.
            _logger.LogDebug("Skipping series tmdb={Tmdb} (no metadata row yet)", seriesTmdb);
            return null;
        }

        return BuildSeriesItemFromMetadata(meta);
    }

    private static ChannelItemInfo BuildSeriesItemFromMetadata(TmdbMetadataRow meta)
    {
        var id = ChannelItemId.ForSeries(meta.TmdbId).Encode();
        var item = new ChannelItemInfo
        {
            Id = id,
            Name = meta.Title,
            OriginalTitle = meta.OriginalTitle,
            Overview = meta.Overview,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Series,
            ImageUrl = meta.PosterUrl,
            ProductionYear = meta.Year,
            PremiereDate = meta.Year is { } y ? new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            // p10-relevance-sort: "Recently added" sort proxy — when this
            // title first entered the plugin's own catalogue.
            DateCreated = meta.FetchedAt.UtcDateTime,
            CommunityRating = meta.CommunityRating is { } cr ? (float)cr : null,
            OfficialRating = meta.OfficialRating,
            Tags = new List<string>(),
        };

        if (meta.Genres is { Length: > 0 })
        {
            item.Genres = meta.Genres.ToList();
        }

        item.ProviderIds["Tmdb"] = meta.TmdbId.ToString(CultureInfo.InvariantCulture);
        return item;
    }

    private async Task<ChannelItemInfo?> BuildSeasonItemAsync(int seriesTmdb, int season, CancellationToken ct)
    {
        var seriesMeta = await _db.GetTmdbMetadataAsync(seriesTmdb, "series", ct).ConfigureAwait(false);
        var details = await SafeGetSeasonAsync(seriesTmdb, season, ct).ConfigureAwait(false);
        if (details is not null)
        {
            await UpsertSeasonEpisodeRowsAsync(details, ct).ConfigureAwait(false);
        }

        var summary = await _db.GetSeasonAvailabilitySummaryAsync(seriesTmdb, season, ct).ConfigureAwait(false);
        return BuildSeasonItemCore(seriesTmdb, season, seriesMeta, details, summary, tags: Array.Empty<string>());
    }

    private async Task<ChannelItemInfo> BuildExternalSeasonItemAsync(TmdbMetadataRow meta, GostreamSeasonEntry season, CancellationToken ct)
    {
        var details = await SafeGetSeasonAsync(meta.TmdbId, season.SeasonNumber, ct).ConfigureAwait(false);
        if (details is not null)
        {
            await UpsertSeasonEpisodeRowsAsync(details, ct).ConfigureAwait(false);
        }

        var summary = await _db.GetSeasonAvailabilitySummaryAsync(meta.TmdbId, season.SeasonNumber, ct).ConfigureAwait(false);
        if (season.Episodes.Count > 0 && season.Episodes.Count > summary.PlayableCount)
        {
            var playable = season.Episodes.Count;
            var unknown = Math.Max(0, summary.KnownCount - playable - summary.UnavailableCount);
            summary = summary with { PlayableCount = playable, UnknownCount = unknown };
        }

        return BuildSeasonItemCore(meta.TmdbId, season.SeasonNumber, meta, details, summary, tags: ExternalTags);
    }

    private static ChannelItemInfo BuildSeasonItemCore(
        int seriesTmdb,
        int season,
        TmdbMetadataRow? seriesMeta,
        TmdbSeasonDetails? details,
        SeasonAvailabilitySummary summary,
        IReadOnlyList<string> tags)
    {
        var id = ChannelItemId.ForSeason(seriesTmdb, season).Encode();
        var name = !string.IsNullOrWhiteSpace(details?.Name)
            ? details!.Name!
            : "Season " + season.ToString(CultureInfo.InvariantCulture);
        var overviewParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(details?.Overview))
        {
            overviewParts.Add(details!.Overview!);
        }

        var counts = FormatSeasonSummary(summary);
        if (!string.IsNullOrWhiteSpace(counts))
        {
            overviewParts.Add(counts);
        }
        else if (!string.IsNullOrWhiteSpace(seriesMeta?.Overview))
        {
            overviewParts.Add(seriesMeta!.Overview!);
        }

        var premiere = ParseSeasonAirDate(details?.AirDate);
        return new ChannelItemInfo
        {
            Id = id,
            Name = name,
            SeriesName = seriesMeta?.Title,
            Overview = overviewParts.Count == 0 ? null : string.Join("\n\n", overviewParts),
            IndexNumber = season,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Season,
            ImageUrl = BuildImageUrl(details?.PosterPath) ?? seriesMeta?.PosterUrl,
            PremiereDate = premiere,
            ProductionYear = premiere?.Year ?? seriesMeta?.Year,
            Tags = tags.ToList(),
        };
    }

    private static string FormatSeasonSummary(SeasonAvailabilitySummary summary)
    {
        if (summary.KnownCount <= 0 && summary.PlayableCount <= 0 && summary.UnavailableCount <= 0)
        {
            return string.Empty;
        }

        var known = summary.KnownCount > 0 ? summary.KnownCount : summary.PlayableCount + summary.UnknownCount + summary.UnavailableCount;
        var parts = new List<string> { known.ToString(CultureInfo.InvariantCulture) + (known == 1 ? " episode" : " episodes") };
        if (summary.PlayableCount > 0)
        {
            parts.Add(summary.PlayableCount.ToString(CultureInfo.InvariantCulture) + " available/materialised");
        }

        if (summary.UnknownCount > 0)
        {
            parts.Add(summary.UnknownCount.ToString(CultureInfo.InvariantCulture) + " unknown");
        }

        if (summary.UnavailableCount > 0)
        {
            parts.Add(summary.UnavailableCount.ToString(CultureInfo.InvariantCulture) + " unavailable");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Build an episode ChannelItemInfo. <paramref name="materialised"/>
    /// when non-null gives a real FUSE MediaSource; null produces a
    /// native opening MediaSource and a <c>phantom</c> tag. The episode row is
    /// fetched from <c>tmdb_episode_cache</c>; if the cache is cold,
    /// the per-season TMDB call warms the cache for this and all
    /// sibling episodes before retrying the read.
    /// </summary>
    private async Task<ChannelItemInfo?> BuildEpisodeItemAsync(
        int seriesTmdb, int season, int episode,
        MaterialisedStateRow? materialised, CancellationToken ct)
    {
        var seriesMeta = await _db.GetTmdbMetadataAsync(seriesTmdb, "series", ct).ConfigureAwait(false);
        // We don't hard-require seriesMeta here: even without a series-
        // level metadata row, the episode itself can be rebuilt from
        // tmdb_episode_cache + a TMDB season fetch as fallback. The
        // post-flight refresh path must not silently no-op on a cold
        // series_metadata cache (critic IMPORTANT 5).
        var row = await _db.GetTmdbEpisodeAsync(seriesTmdb, season, episode, ct).ConfigureAwait(false);
        if (row is null)
        {
            // Warm the whole season; this also populates sibling rows
            // so a subsequent autopilot prefetch refresh doesn't re-hit
            // TMDB per episode.
            await WarmSeasonCacheAsync(seriesTmdb, season, ct).ConfigureAwait(false);
            row = await _db.GetTmdbEpisodeAsync(seriesTmdb, season, episode, ct).ConfigureAwait(false);
        }

        if (row is null)
        {
            _logger.LogDebug(
                "Episode metadata unavailable for tmdb={Tmdb} s{Season}e{Episode}; skipping",
                seriesTmdb, season, episode);
            return null;
        }

        return await BuildEpisodeItemFromRowAsync(row, materialised, seriesMeta?.Title, ct).ConfigureAwait(false);
    }

    private async Task<ChannelItemInfo> BuildEpisodeItemFromRowAsync(
        TmdbEpisodeRow row, MaterialisedStateRow? materialised, string? seriesName, CancellationToken ct)
    {
        var id = ChannelItemId.ForEpisode(row.SeriesTmdbId, row.Season, row.Episode).Encode();
        MediaSourceInfo source;
        var tags = new List<string>();
        if (materialised is not null)
        {
            var materialisedPath = GostreamPathResolver.ResolveEpisodePath(materialised.FusePath);
            if (File.Exists(materialisedPath))
            {
                source = await FuseMediaSourceAsync(materialisedPath, ct).ConfigureAwait(false);
            }
            else
            {
                source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(
                    ChannelItemId.ForEpisode(row.SeriesTmdbId, row.Season, row.Episode),
                    prefixedToken: true);
                tags.Add("phantom");
            }
        }
        else
        {
            source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(
                ChannelItemId.ForEpisode(row.SeriesTmdbId, row.Season, row.Episode),
                prefixedToken: true);
            tags.Add("phantom");
        }

        DateTime? premiere = null;
        if (!string.IsNullOrWhiteSpace(row.AirDate)
            && DateTime.TryParse(row.AirDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedAir))
        {
            premiere = DateTime.SpecifyKind(parsedAir, DateTimeKind.Utc);
        }

        var item = new ChannelItemInfo
        {
            Id = id,
            Name = row.Title,
            Overview = row.Overview,
            ImageUrl = row.StillUrl,
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Episode,
            MediaType = ChannelMediaType.Video,
            ParentIndexNumber = row.Season,
            IndexNumber = row.Episode,
            SeriesName = seriesName,
            PremiereDate = premiere,
            Tags = tags,
            MediaSources = new List<MediaSourceInfo> { source },
        };

        if (row.RuntimeMinutes is { } rt && rt > 0)
        {
            item.RunTimeTicks = TimeSpan.FromMinutes(rt).Ticks;
        }

        item.ProviderIds["Tmdb"] = row.SeriesTmdbId.ToString(CultureInfo.InvariantCulture);
        return item;
    }

    private static ChannelItemInfo BuildExternalSeriesItemFromMetadata(TmdbMetadataRow meta)
    {
        var item = BuildSeriesItemFromMetadata(meta);
        item.Tags = new List<string> { "external" };
        return item;
    }

    private async Task<ChannelItemInfo> BuildExternalEpisodeItemFromRowAsync(
        TmdbEpisodeRow row,
        GostreamFileEntry externalEpisode,
        string? seriesName,
        CancellationToken ct)
    {
        var item = await BuildEpisodeItemFromRowAsync(row, null, seriesName, ct).ConfigureAwait(false);
        item.Tags = new List<string> { "external" };
        item.MediaSources = new List<MediaSourceInfo> { await FuseMediaSourceAsync(externalEpisode.Path, ct).ConfigureAwait(false) };
        return item;
    }

    private static ChannelItemInfo BuildOrphanSeriesItem(GostreamSeriesEntry series)
    {
        var (title, year) = ParseSeriesDirectoryName(Path.GetFileName(series.DirectoryPath));
        return new ChannelItemInfo
        {
            Id = OrphanSeriesPrefix + ChannelItemId.ForOrphanPath(series.DirectoryPath).OrphanHash,
            Name = title,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            ProductionYear = year,
            PremiereDate = year is { } y ? new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            Tags = new List<string> { "external" },
        };
    }

    private static ChannelItemInfo BuildOrphanSeasonItem(GostreamSeriesEntry series, GostreamSeasonEntry season)
    {
        var (title, _) = ParseSeriesDirectoryName(Path.GetFileName(series.DirectoryPath));
        var hash = ChannelItemId.ForOrphanPath(series.DirectoryPath).OrphanHash;
        return new ChannelItemInfo
        {
            Id = $"{OrphanSeasonPrefix}{hash}_s{season.SeasonNumber:00}",
            Name = "Season " + season.SeasonNumber.ToString(CultureInfo.InvariantCulture),
            SeriesName = title,
            IndexNumber = season.SeasonNumber,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            Tags = new List<string> { "external" },
        };
    }

    private static List<GostreamFileEntry> SelectExternalEpisodeVariants(IReadOnlyList<GostreamFileEntry> episodes)
        => episodes
            .GroupBy(EpisodeVariantKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(e => ScoreVariantPath(e.Path)).ThenBy(e => e.Path, StringComparer.Ordinal).First())
            .ToList();

    private static string EpisodeVariantKey(GostreamFileEntry episode)
    {
        var fileName = Path.GetFileNameWithoutExtension(episode.Path);
        return TryParseEpisodeNumber(fileName, out var season, out var episodeNumber)
            ? $"s{season:00}e{episodeNumber:00}"
            : "path:" + episode.Path;
    }

    private static int ScoreVariantPath(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var score = 0;
        if (name.Contains("2160p", StringComparison.OrdinalIgnoreCase) || name.Contains("4k", StringComparison.OrdinalIgnoreCase)) score += 100;
        if (name.Contains("1080p", StringComparison.OrdinalIgnoreCase)) score += 50;
        if (name.Contains("remux", StringComparison.OrdinalIgnoreCase)) score += 30;
        if (name.Contains("dv", StringComparison.OrdinalIgnoreCase)) score += 12;
        if (name.Contains("hdr", StringComparison.OrdinalIgnoreCase)) score += 8;
        if (name.Contains("atmos", StringComparison.OrdinalIgnoreCase)) score += 6;
        if (name.Contains("5.1", StringComparison.OrdinalIgnoreCase)) score += 3;
        return score;
    }

    private async Task<ChannelItemInfo> BuildOrphanEpisodeItemAsync(GostreamFileEntry episode, CancellationToken ct)
    {
        var fileName = Path.GetFileNameWithoutExtension(episode.Path);
        var hasEpisodeNumber = TryParseEpisodeNumber(fileName, out var season, out var episodeNumber);
        if (!hasEpisodeNumber)
        {
            var seasonDirName = Directory.GetParent(episode.Path)?.Name ?? string.Empty;
            if (!TryParseSeasonNumberFromText(seasonDirName, out season))
            {
                season = 0;
            }
        }

        var seriesDir = Directory.GetParent(Directory.GetParent(episode.Path)!.FullName)!.FullName;
        var (seriesName, _) = ParseSeriesDirectoryName(Path.GetFileName(seriesDir));
        var name = HumanizeFileName(fileName);
        return new ChannelItemInfo
        {
            Id = OrphanEpisodePrefix + ChannelItemId.ForOrphanPath(episode.Path).OrphanHash,
            Name = name,
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Episode,
            MediaType = ChannelMediaType.Video,
            ParentIndexNumber = season > 0 ? season : null,
            IndexNumber = hasEpisodeNumber ? episodeNumber : null,
            SeriesName = seriesName,
            Tags = new List<string> { "external" },
            MediaSources = new List<MediaSourceInfo> { await FuseMediaSourceAsync(episode.Path, ct).ConfigureAwait(false) },
        };
    }

    private static (string Title, int? Year) ParseSeriesDirectoryName(string dirName)
    {
        var title = dirName.Replace('_', ' ').Trim();
        int? year = null;
        var open = title.LastIndexOf('(');
        var close = title.LastIndexOf(')');
        if (open >= 0 && close > open && int.TryParse(title.AsSpan(open + 1, close - open - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYear))
        {
            year = parsedYear;
            title = title[..open].Trim();
        }

        return (string.IsNullOrWhiteSpace(title) ? dirName : title, year);
    }

    private static string HumanizeFileName(string fileName)
    {
        var withoutHash = fileName;
        var lastUnderscore = withoutHash.LastIndexOf('_');
        if (lastUnderscore > 0 && lastUnderscore + 1 < withoutHash.Length)
        {
            var suffix = withoutHash[(lastUnderscore + 1)..];
            if (suffix.Length is >= 7 and <= 16 && suffix.All(Uri.IsHexDigit))
            {
                withoutHash = withoutHash[..lastUnderscore];
            }
        }

        return withoutHash.Replace('_', ' ').Trim();
    }

    private static bool TryParseSeasonNumberFromText(string text, out int season)
    {
        season = 0;
        var s = text.Trim().Replace('.', ' ').Replace('_', ' ');
        if (s.StartsWith("Season ", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(s.AsSpan("Season ".Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out season);
        }

        if (s.StartsWith("Season", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(s.AsSpan("Season".Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out season);
        }

        return s.Length > 1
            && (s[0] == 'S' || s[0] == 's')
            && int.TryParse(s.AsSpan(1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out season);
    }

    private static bool TryParseEpisodeNumber(string fileName, out int season, out int episode)
    {
        season = 0;
        episode = 0;
        var match = EpisodeNumberRegex().Match(fileName);
        return match.Success
            && int.TryParse(match.Groups["season"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out season)
            && int.TryParse(match.Groups["episode"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out episode);
    }

    private static bool TryParseOrphanSeriesId(string? id, out string hash)
    {
        hash = string.Empty;
        if (string.IsNullOrWhiteSpace(id) || !id.StartsWith(OrphanSeriesPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        hash = id[OrphanSeriesPrefix.Length..];
        return hash.Length > 0 && hash.All(Uri.IsHexDigit);
    }

    private static bool TryParseOrphanSeasonId(string? id, out string hash, out int season)
    {
        hash = string.Empty;
        season = 0;
        if (string.IsNullOrWhiteSpace(id) || !id.StartsWith(OrphanSeasonPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = id[OrphanSeasonPrefix.Length..];
        var sep = rest.LastIndexOf("_s", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        hash = rest[..sep];
        return hash.Length > 0
            && hash.All(Uri.IsHexDigit)
            && int.TryParse(rest[(sep + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out season);
    }

    private static bool TryParseOrphanEpisodeId(string? id, out string hash)
    {
        hash = string.Empty;
        if (string.IsNullOrWhiteSpace(id) || !id.StartsWith(OrphanEpisodePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        hash = id[OrphanEpisodePrefix.Length..];
        return hash.Length > 0 && hash.All(Uri.IsHexDigit);
    }

    // ----------------------------------------------------------------
    // helpers
    // ----------------------------------------------------------------

    private async Task WarmSeasonCacheAsync(int seriesTmdb, int season, CancellationToken ct)
    {
        var seasonDetails = await SafeGetSeasonAsync(seriesTmdb, season, ct).ConfigureAwait(false);
        if (seasonDetails is not null)
        {
            await UpsertSeasonEpisodeRowsAsync(seasonDetails, ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertSeasonEpisodeRowsAsync(TmdbSeasonDetails seasonDetails, CancellationToken ct)
    {
        var batch = new List<TmdbEpisodeRow>(seasonDetails.Episodes.Count);
        foreach (var e in seasonDetails.Episodes)
        {
            if (e.EpisodeNumber <= 0)
            {
                continue;
            }

            var title = string.IsNullOrWhiteSpace(e.Name)
                ? $"Episode {e.EpisodeNumber}"
                : e.Name;
            batch.Add(
                new TmdbEpisodeRow(
                    SeriesTmdbId: seasonDetails.SeriesTmdbId,
                    Season: seasonDetails.SeasonNumber,
                    Episode: e.EpisodeNumber,
                    Title: title,
                    Overview: e.Overview,
                    StillUrl: BuildImageUrl(e.StillPath),
                    AirDate: e.AirDate,
                    RuntimeMinutes: e.Runtime,
                    FetchedAt: DateTimeOffset.UtcNow));
        }

        await _db.UpsertTmdbEpisodesAsync(batch, ct).ConfigureAwait(false);
    }

    private async Task<Clients.Models.TmdbSeriesDetails?> SafeGetSeriesAsync(int seriesTmdb, CancellationToken ct)
    {
        try
        {
            return await _tmdb.GetSeriesAsync(seriesTmdb, _languageProvider(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetSeriesAsync failed for tmdb={Tmdb}; treating as cold cache", seriesTmdb);
            return null;
        }
    }

    private async Task<Clients.Models.TmdbSeasonDetails?> SafeGetSeasonAsync(int seriesTmdb, int season, CancellationToken ct)
    {
        try
        {
            return await _tmdb.GetSeasonAsync(seriesTmdb, season, _languageProvider(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetSeasonAsync failed for tmdb={Tmdb} season={Season}", seriesTmdb, season);
            return null;
        }
    }

    private static ChannelItemResult EmptyResult() => new()
    {
        Items = Array.Empty<ChannelItemInfo>(),
        TotalRecordCount = 0,
    };

    private static int? ParseYear(string? date)
        => !string.IsNullOrWhiteSpace(date) && date.Length >= 4 && int.TryParse(date[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null;

    private static DateTime? ParseSeasonAirDate(string? date)
        => !string.IsNullOrWhiteSpace(date)
           && DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : null;

    private static string? BuildImageUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // Matches DiscoveryRefreshTask.BuildImageUrl: w500 is the
        // Jellyfin TMDB provider's poster/still default.
        var prefixed = path.StartsWith('/') ? path : "/" + path;
        return "https://image.tmdb.org/t/p/w500" + prefixed;
    }

    private Task<MediaSourceInfo> FuseMediaSourceAsync(string path, CancellationToken ct, bool probe = false)
        => probe
            ? PhantomMediaSourceBuilder.CreateFileMediaSourceAsync(path, _mediaEncoder, _logger, ct)
            : Task.FromResult(PhantomMediaSourceBuilder.CreateFileMediaSource(path));
}
