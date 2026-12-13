using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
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
/// "Phantom Movies" channel — flat channel that emits a union of:
///   1. materialised_state movies (real FUSE-backed MediaSources),
///   2. discovery_cache movies (phantom items, MediaSource = native opening source),
///   3. orphan files on the gostream FUSE mount (raw filename).
///
/// Dedup: materialised wins over phantom for the same tmdb_id.
/// (Plan §3.3 + critic round 3 BLOCKER 1.) The id stays the same
/// across the phantom → materialised transition so UserData
/// (favourites, watched, playback position) is preserved.
///
/// Per-user visibility (REQ-M14-PER-USER Surface 3): <see cref="GetChannelItems"/>
/// filters the visible catalogue — and any gostream-file variant matching the
/// same tmdb id — by the querying <see cref="InternalChannelItemQuery.UserId"/>'s
/// hidden set, so a title a user hides never leaks back in via a real on-disk
/// file. <see cref="IHasCacheKey"/> partitions Jellyfin's on-disk channel-item
/// cache per user (it is otherwise channel+folder+DataVersion keyed, not
/// per-user — see <c>docs/plans/channel-architecture.md</c>), so one user's
/// filtered result is never served to another.
/// </summary>
public sealed class PhantomMoviesChannel
    : IChannel, IChannelItemRefresh, ISupportsMediaProbe, IHasCacheKey
{
    private readonly PhantomDb _db;
    private readonly GostreamFilesystemEnumerator _enumerator;
    private readonly SplashSourceProvider _splashSource;
    private readonly ChannelStateProvider _state;
    private readonly ITmdbClient _tmdbClient;
    private readonly IMediaEncoder? _mediaEncoder;
    private readonly ILogger<PhantomMoviesChannel> _logger;
    private Func<Configuration.PluginConfiguration> _configProvider;
    private readonly Dictionary<string, int> _gostreamMovieTmdbByPath = new(StringComparer.Ordinal);

    /// <summary>
    /// Test seam (p10-netflix-style-rows): overrides the configuration source so
    /// tests can toggle <see cref="Configuration.PluginConfiguration.CuratedRowsEnabled"/>
    /// without a live <c>Plugin.Instance</c>.
    /// </summary>
    internal void SetConfigurationProviderForTests(Func<Configuration.PluginConfiguration> provider)
        => _configProvider = provider ?? throw new ArgumentNullException(nameof(provider));

    public PhantomMoviesChannel(
        PhantomDb db,
        GostreamFilesystemEnumerator enumerator,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        ITmdbClient tmdbClient,
        ILogger<PhantomMoviesChannel> logger)
        : this(db, enumerator, splashSource, state, tmdbClient, null, logger)
    {
    }

    public PhantomMoviesChannel(
        PhantomDb db,
        GostreamFilesystemEnumerator enumerator,
        SplashSourceProvider splashSource,
        ChannelStateProvider state,
        ITmdbClient tmdbClient,
        IMediaEncoder? mediaEncoder,
        ILogger<PhantomMoviesChannel> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _splashSource = splashSource ?? throw new ArgumentNullException(nameof(splashSource));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _tmdbClient = tmdbClient ?? throw new ArgumentNullException(nameof(tmdbClient));
        _mediaEncoder = mediaEncoder;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configProvider = () => Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
    }

    /// <inheritdoc />
    public string Name => ChannelIds.MoviesName;

    /// <inheritdoc />
    public string Description => "Phantom Library — movie discovery + on-demand materialise via gostream.";

    /// <inheritdoc />
    public string DataVersion => _state.DataVersion(ChannelStateProvider.KindMovies) + ":fs:" + _enumerator.MoviesVersion();

    /// <summary>
    /// Partitions Jellyfin's on-disk channel-item cache
    /// (<c>ChannelManager.GetChannelDataCachePath</c>) by requesting user, on
    /// top of the existing <see cref="DataVersion"/> partition. Required for
    /// per-user visibility (REQ-M14-PER-USER Surface 3): that cache is keyed by
    /// channel + folder + <see cref="DataVersion"/> only, with no user
    /// component unless the channel implements this interface — so without it,
    /// one user's hidden-filtered browse result would be served verbatim to the
    /// next user who happens to hit the same folder before the cache entry
    /// expires (eval Surface 3's "cache cross-contamination" risk).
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
            ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Movie },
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
    /// the browse LIST (empty <c>FolderId</c>, filtered to materialised/
    /// available movies only), this folder emits the FULL movie catalogue —
    /// including unavailable/unknown phantoms — so a periodic sync (see
    /// <c>DiscoveryRefreshTask</c>) can walk it and let Jellyfin's channel
    /// manager persist every catalogued movie as a real, globally-searchable
    /// BaseItem, badged accordingly by the existing badge overlay. It is
    /// never linked to from the UI, so it never appears as a browsable
    /// folder to a user.
    /// </summary>
    public const string SearchSyncFolderId = "__search_sync_movies__";

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (string.Equals(query.FolderId, SearchSyncFolderId, StringComparison.Ordinal))
        {
            return await GetSearchOnlyItemsAsync(query.UserId, cancellationToken).ConfigureAwait(false);
        }

        // restore-latest-row-and-drop-folders: category FOLDERS are gone.
        // Previously CuratedRowsEnabled emitted/handled clickable curated-row
        // category FOLDER tiles here (opening one re-derived that row's
        // members). Vanilla jellyfin-web renders such a tile as a plain folder,
        // never a Netflix-style horizontal shelf — pure operator-rejected UX.
        // The curated categories now surface ONLY as Home-screen shelves via
        // PhantomLibraryShelvesController (BuildShelfRowsAsync); the channel
        // itself is flat with no folder navigation.
        if (!string.IsNullOrEmpty(query.FolderId))
        {
            return new ChannelItemResult
            {
                Items = Array.Empty<ChannelItemInfo>(),
                TotalRecordCount = 0,
            };
        }

        // restore-latest-row-and-drop-folders: Guid.Empty + no FolderId is
        // exactly the shape core's ChannelManager.RefreshLatestChannelItems
        // issues to populate the Home "Latest in Phantom Movies" row (see
        // GetLatestMedia below) — it never sets InternalItemsQuery.User, so the
        // InternalChannelItemQuery reaching us has UserId=Guid.Empty; a real
        // interactive Home/browse load always carries the authenticated user's
        // id. Keep this path O(recent): a bounded materialised_state read, never
        // the full orphan-enumerating, TMDB-calling BuildFlatMovieItemsAsync
        // build — that O(catalogue) cost on every Home load, for every client,
        // is exactly what forced ISupportsLatestMedia off in the first place.
        // ttfb-warmup-userless-root-churn: the warmup worker's userless root
        // browse must persist the FULL catalogue (flat build, Guid.Empty = no
        // hidden subtraction), never the latest-only subset that makes core
        // delete every other channel BaseItem.
        // 2026-12-05: NO bounded latest-only answer for the userless root any more. Every
        // userless root query (core's latest refresh, the "Refresh Channels" task) goes through
        // GetChannelItemsInternal, which DELETES each existing channel BaseItem missing from the
        // result — a latest-only subset wiped ~18k phantom movies live. The userless root always
        // returns the full catalogue (exactly what the warmup scope already did).

        var flatItems = await BuildFlatMovieItemsAsync(query.UserId, cancellationToken).ConfigureAwait(false);

        // p10-relevance-sort: the list is already in the default blended
        // (materialised/available-first, then relevance_score, then
        // recency) order; an explicit query.SortBy request re-sorts the whole
        // thing (see ChannelSortHelper for the field-mapping rationale).
        ChannelSortHelper.ApplyExplicitSort(flatItems, query.SortBy, query.SortDescending);

        // The "Not yet available" folder is always listed (last) so core never deletes it,
        // and with it every catalogued title that has no confirmed source yet.
        if (await SearchOnlyFolder.IsEnabledAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            flatItems.Add(SearchOnlyFolder.FolderItem(SearchSyncFolderId));
        }

        // home-shelves-web-shim: the channel root is ALWAYS the flat list now.
        // The curated categories are no longer surfaced as clickable
        // ChannelItemType.Folder tiles inside the channel grid (the operator
        // rejected the folder UX); they are presented as Netflix-style titled
        // horizontal shelves on the Home screen by phantomShelves.js, fed by
        // PhantomLibraryShelvesController (which calls BuildShelfRowsAsync).
        return new ChannelItemResult
        {
            Items = flatItems,
            TotalRecordCount = flatItems.Count,
        };
    }

    /// <summary>
    /// home-shelves-web-shim: build the curated rows for the Home-screen
    /// shelves surface (served by <c>PhantomLibraryShelvesController</c> and
    /// rendered by the injected <c>phantomShelves.js</c>). Reuses the exact
    /// bounded, pruned, relevance-ordered flat build and the tested
    /// <see cref="CuratedRows"/> categorisation the old folder view used, so the
    /// shelves inherit O(recent)/O(row-size) boundedness (never an O(catalogue)
    /// Home-load scan). The controller maps each member to its navigable Jellyfin
    /// item guid.
    /// </summary>
    internal Task<IReadOnlyList<CuratedRow>> BuildShelfRowsAsync(Guid userId, CancellationToken cancellationToken)
        => BuildShelfRowsAsync(userId, _configProvider().CuratedRowSize, includeUnavailable: false, Array.Empty<Library.ProviderCollectionSnapshot>(), cancellationToken);

    /// <summary>
    /// Shelf rows with an explicit per-row size (the full-page shelf view passes
    /// <see cref="int.MaxValue"/>), optionally over the whole catalogue including unavailable
    /// / unprobed titles (the full-page "Include unavailable" toggle; Home never does), plus
    /// one row per streaming service / network in <paramref name="collections"/>.
    /// </summary>
    internal async Task<IReadOnlyList<CuratedRow>> BuildShelfRowsAsync(
        Guid userId,
        int rowSize,
        bool includeUnavailable,
        IReadOnlyList<Library.ProviderCollectionSnapshot> collections,
        CancellationToken cancellationToken)
    {
        var config = _configProvider();
        var items = await BuildFlatMovieItemsAsync(userId, cancellationToken).ConfigureAwait(false);
        if (includeUnavailable)
        {
            var hidden = await _db.ListHiddenTmdbIdsAsync(userId, "movie", cancellationToken).ConfigureAwait(false);
            var emitted = new HashSet<string>(items.Select(i => i.Id), StringComparer.Ordinal);
            var all = await GetSearchSyncItemsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in all.Items)
            {
                if (ChannelItemId.TryParse(item.Id, out var parsed) && parsed.TmdbId is int tmdb && hidden.Contains(tmdb))
                {
                    continue;
                }

                if (emitted.Add(item.Id))
                {
                    items.Add(item);
                }
            }
        }

        var rows = BuildCuratedRows(items, config, rowSize);
        rows = await SwarmHealthRows.AppendHealthiestAsync(rows, items, _db, "movie", config, rowSize, cancellationToken).ConfigureAwait(false);
        var leaves = items.Where(i => i.Type == ChannelItemType.Media).ToList();
        return rows.Concat(CuratedRows.BuildCollectionRows(leaves, collections, isSeries: false, rowSize)).ToList();
    }

    /// <summary>
    /// Cap on the number of items <see cref="BuildLatestMovieItemsAsync"/> /
    /// <see cref="GetLatestMedia"/> return — keeps the Home "Latest in Phantom
    /// Movies" row bounded even if the materialised set grows large.
    /// </summary>
    private const int LatestItemLimit = 20;

    /// <summary>
    /// restore-latest-row-and-drop-folders: the O(recent) fast-path body.
    /// Reads only <c>materialised_state</c> (already indexed/ordered by
    /// <c>materialised_at DESC</c> — see <see cref="PhantomDb.ListMaterialisedStateAsync"/>)
    /// and the already-cached <c>tmdb_metadata</c> row per hit — no gostream
    /// FUSE-mount orphan enumeration, no TMDB network calls. Bounded by
    /// <see cref="LatestItemLimit"/> regardless of catalogue size. Every
    /// returned item is <see cref="ChannelItemType.Media"/> (never a Folder),
    /// so core's per-folder recursion in RefreshLatestChannelItems has nothing
    /// to recurse into.
    /// </summary>
    private async Task<List<ChannelItemInfo>> BuildLatestMovieItemsAsync(CancellationToken ct)
    {
        using var flowScope = PhantomFlowMetrics.Time(PhantomFlowMetrics.FlowMaterialisedListing, _db.Backend);
        var recent = await _db.ListMaterialisedStateAsync("movie", ct).ConfigureAwait(false);
        var items = new List<ChannelItemInfo>();
        foreach (var state in recent.Take(LatestItemLimit))
        {
            ct.ThrowIfCancellationRequested();
            var meta = await _db.GetTmdbMetadataAsync(state.TmdbId, "movie", ct).ConfigureAwait(false);
            if (meta is null)
            {
                continue;
            }

            var materialisedPath = GostreamPathResolver.ResolveMoviePath(state.FusePath);
            var sources = new List<MediaSourceInfo>();
            var tags = new List<string>();
            if (File.Exists(materialisedPath))
            {
                sources.Add(await FuseMediaSourceAsync(materialisedPath, ct).ConfigureAwait(false));
            }
            else
            {
                sources.Add(PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(state.TmdbId), prefixedToken: true));
                tags.Add("phantom");
            }

            items.Add(BuildMovieItemFromMetadata(meta, sources, tags));
        }

        flowScope.ItemCount = items.Count;
        return items;
    }

    /// <summary>
    /// p10-netflix-style-rows: categorise the built flat list into curated rows.
    /// Bounded — operates purely over the already-pruned, relevance-ordered flat
    /// list (never an O(catalogue) DB scan) and caps each row via config.
    /// </summary>
    private static IReadOnlyList<CuratedRow> BuildCuratedRows(
        List<ChannelItemInfo> flatItems,
        Configuration.PluginConfiguration config)
        => BuildCuratedRows(flatItems, config, config.CuratedRowSize);

    private static IReadOnlyList<CuratedRow> BuildCuratedRows(
        List<ChannelItemInfo> flatItems,
        Configuration.PluginConfiguration config,
        int rowSize)
    {
        var candidates = new List<RowCandidate>(flatItems.Count);
        foreach (var item in flatItems)
        {
            // Only true leaf movie items are row members; orphan-folder items
            // (if any) are skipped from rows.
            if (item.Type != ChannelItemType.Media)
            {
                continue;
            }

            candidates.Add(CuratedRows.Classify(item));
        }

        return CuratedRows.Build(
            candidates,
            new CuratedRowConfig(rowSize, config.CuratedGenreRowMinItems, DateTime.UtcNow));
    }

    /// <summary>
    /// Build the flat, pruned, relevance-ordered movie browse list (the legacy
    /// single-list body). Curated rows are derived from this exact list, so
    /// pruning (p10-prune-nonplayable-browse) and default ordering
    /// (p10-relevance-sort) are inherited by every row.
    /// </summary>
    private async Task<List<ChannelItemInfo>> BuildFlatMovieItemsAsync(Guid userId, CancellationToken cancellationToken)
    {
        // P5 baseline: time the list-view load. Guid.Empty is the
        // materialised-only enumeration path (system/refresh callers); a real
        // user id is the interactive list-view load.
        using var flowScope = PhantomFlowMetrics.Time(
            userId == Guid.Empty
                ? PhantomFlowMetrics.FlowMaterialisedListing
                : PhantomFlowMetrics.FlowListView,
            _db.Backend);

        var items = new List<ChannelItemInfo>();
        var emittedTmdbs = new HashSet<int>();

        IReadOnlyList<GostreamFileEntry> orphans;
        try
        {
            orphans = await _enumerator.EnumerateOrphanMoviesAsync(emittedTmdbs, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orphan enumeration failed; skipping orphans this tick");
            orphans = Array.Empty<GostreamFileEntry>();
        }

        var unresolvedOrphans = new List<GostreamFileEntry>();
        var variantsByTmdb = new Dictionary<int, List<MediaSourceInfo>>();
        var metadataByTmdb = new Dictionary<int, TmdbMetadataRow>();

        // ttfb-list-load-movie-render-profile: batch-resolve the common
        // (already-catalogued) case in TWO round trips total instead of up
        // to 2*N sequential DB round trips (one gostream_path_tmdb lookup +
        // one tmdb_metadata lookup PER orphan file). This is the dominant
        // per-item DB-round-trip cost profiled for the movie list_load flow
        // (432.6s baseline) — the TV/episode equivalent
        // (TryResolveEnrichedGostreamSeriesAsync) already amortises this over
        // one lookup per SERIES DIRECTORY rather than per file, which is why
        // list_load{episode} (66.2s) was never affected. Only a path with no
        // cached mapping, or a cached tmdb id missing its metadata row, falls
        // through to the existing per-file resolution path below (TMDB search
        // and/or a single-row DB fetch) — behaviourally identical to before,
        // just no longer paying a full round trip per file for data already
        // on hand.
        var orphanPaths = orphans.Select(o => o.Path).ToList();
        var cachedPathTmdbs = orphanPaths.Count == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : await _db.GetGostreamPathTmdbsAsync(orphanPaths, "movie", cancellationToken).ConfigureAwait(false);
        var neededTmdbIds = cachedPathTmdbs.Values.Distinct().ToList();
        var batchedMetadata = neededTmdbIds.Count == 0
            ? new Dictionary<int, TmdbMetadataRow>()
            : await _db.GetTmdbMetadataBatchAsync(neededTmdbIds, "movie", cancellationToken).ConfigureAwait(false);

        foreach (var o in orphans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnrichedGostreamMovie? enriched = null;
            if (cachedPathTmdbs.TryGetValue(o.Path, out var cachedTmdbId)
                && batchedMetadata.TryGetValue(cachedTmdbId, out var cachedMeta))
            {
                var cachedSource = await FuseMediaSourceAsync(o.Path, cancellationToken).ConfigureAwait(false);
                enriched = new EnrichedGostreamMovie(cachedTmdbId, cachedMeta, cachedSource);
                // Keep the in-memory per-path cache warm too, so a later hit
                // in the same process (e.g. GetChannelItemMediaInfo) short-
                // circuits without even the batched query.
                lock (_gostreamMovieTmdbByPath)
                {
                    _gostreamMovieTmdbByPath[o.Path] = cachedTmdbId;
                }
            }
            else
            {
                enriched = await TryResolveEnrichedGostreamMovieAsync(o.Path, cancellationToken).ConfigureAwait(false);
            }

            if (enriched is null)
            {
                unresolvedOrphans.Add(o);
                continue;
            }

            if (!variantsByTmdb.TryGetValue(enriched.TmdbId, out var sources))
            {
                sources = new List<MediaSourceInfo>();
                variantsByTmdb[enriched.TmdbId] = sources;
                metadataByTmdb[enriched.TmdbId] = enriched.Metadata;
            }

            if (!sources.Any(s => string.Equals(s.Path, enriched.Source.Path, StringComparison.Ordinal)))
            {
                sources.Add(enriched.Source);
            }
        }

        // --- 1. Visible catalogue movies. Materialised rows are always visible;
        // unmaterialised phantoms are visible only after availability probing
        // found a viable candidate. A real (non-empty) query.UserId additionally
        // subtracts that user's hidden set (REQ-M14-PER-USER Surface 3); Guid.Empty
        // (system/anonymous callers, e.g. GetLatestMedia's materialised-only path)
        // gets the server-wide list unchanged. ---
        var visible = userId == Guid.Empty
            ? await _db.ListVisibleMovieRowsAsync(_configProvider().DeadSwarmBrowsePruneThreshold, cancellationToken).ConfigureAwait(false)
            : await _db.ListVisibleMovieRowsAsync(userId, _configProvider().DeadSwarmBrowsePruneThreshold, cancellationToken).ConfigureAwait(false);
        foreach (var row in visible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            variantsByTmdb.TryGetValue(row.Metadata.TmdbId, out var variants);
            var sources = new List<MediaSourceInfo>();
            var tags = new List<string>();
            if (row.Materialised is not null)
            {
                var materialisedPath = GostreamPathResolver.ResolveMoviePath(row.Materialised.FusePath);
                if (File.Exists(materialisedPath))
                {
                    sources.Add(await FuseMediaSourceAsync(materialisedPath, cancellationToken).ConfigureAwait(false));
                }
                else
                {
                    sources.Add(PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true));
                    tags.Add("phantom");
                }
            }
            else if (variants is { Count: > 0 })
            {
                sources.Add(SelectDefaultVariant(variants));
                tags.Add("external");
            }
            else
            {
                sources.Add(PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true));
                tags.Add("phantom");
            }

            items.Add(BuildMovieItemFromMetadata(row.Metadata, sources, tags));
            emittedTmdbs.Add(row.Metadata.TmdbId);
        }

        // --- 2. Gostream files with TMDB hits (real media; outrank unprobed discovery phantoms). Group variants by TMDB. ---
        // ttfb-list-load-movie-render-profile: fetch the user's hidden-tmdb
        // set ONCE (a single round trip) rather than once per candidate item
        // — this loop previously called IsHiddenForUserAsync per variant
        // group, another O(catalogue) per-item DB round-trip contributor to
        // the profiled movie list_load cost.
        var hiddenTmdbIds = await _db.ListHiddenTmdbIdsAsync(userId, "movie", cancellationToken).ConfigureAwait(false);
        foreach (var kvp in variantsByTmdb.OrderBy(k => metadataByTmdb[k.Key].Title, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (emittedTmdbs.Contains(kvp.Key))
            {
                continue;
            }

            // A hidden movie must disappear even when a real gostream file
            // backs it — step 1 already excluded it from `visible`/`emittedTmdbs`,
            // so without this check the on-disk variant would leak it straight
            // back in here.
            if (hiddenTmdbIds.Contains(kvp.Key))
            {
                continue;
            }

            var item = BuildMovieItemFromMetadata(metadataByTmdb[kvp.Key], new[] { SelectDefaultVariant(kvp.Value) }, tags: new List<string> { "external" });
            items.Add(item);
            emittedTmdbs.Add(kvp.Key);
        }

        // --- 3. Raw orphan fallback for files that could not be enriched. ---
        foreach (var o in unresolvedOrphans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(await BuildOrphanMovieItemAsync(o, cancellationToken).ConfigureAwait(false));
        }

        flowScope.ItemCount = items.Count;
        // p10-relevance-sort: the list is already in the default blended
        // (materialised/available-first, then relevance_score, then
        // recency) order from step 1's DB query, with steps 2/3 appended
        // after it. The caller applies any explicit query.SortBy re-sort and/or
        // the p10-netflix-style-rows categorisation on top of this order.
        return items;
    }

    /// <summary>
    /// Members of the "Not yet available" folder (<see cref="SearchOnlyFolder"/>): every
    /// catalogued movie that is not in the browse-visible root, plus visible ones the warmup
    /// is moving back to the root (<see cref="SearchOnlyFolder.IsKept"/>), minus the user's
    /// hidden titles. Disjoint from the root otherwise, so core never ping-pongs parents.
    /// </summary>
    private async Task<ChannelItemResult> GetSearchOnlyItemsAsync(Guid userId, CancellationToken ct)
    {
        var visible = new HashSet<string>(
            (await BuildFlatMovieItemsAsync(userId, ct).ConfigureAwait(false)).Select(i => i.Id),
            StringComparer.Ordinal);
        var hidden = userId == Guid.Empty
            ? (IReadOnlyCollection<int>)Array.Empty<int>()
            : await _db.ListHiddenTmdbIdsAsync(userId, "movie", ct).ConfigureAwait(false);
        var all = await GetSearchSyncItemsAsync(ct).ConfigureAwait(false);
        var items = all.Items
            .Where(i => !visible.Contains(i.Id) || SearchOnlyFolder.IsKept(i.Id))
            .Where(i => !(ChannelItemId.TryParse(i.Id, out var parsed) && parsed.TmdbId is int tmdb && hidden.Contains(tmdb)))
            .ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>
    /// The search/BaseItem emission path (p6-search-list-surface-split):
    /// every discovered movie, including unavailable/unknown phantoms the
    /// browse LIST above filters out. Tags each item so the badge overlay
    /// (<c>PhantomLibraryBadgesController</c>) — which already computes
    /// Phantom/Materialising/Materialised/Unavailable live from
    /// materialise/availability state — resolves it correctly wherever it
    /// surfaces (e.g. global search results), without changing what the
    /// interactive Movies channel root shows.
    /// </summary>
    private async Task<ChannelItemResult> GetSearchSyncItemsAsync(CancellationToken cancellationToken)
    {
        var items = new List<ChannelItemInfo>();
        var all = await _db.ListAllMovieRowsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in all)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tags = new List<string>();
            MediaSourceInfo source;
            if (row.Materialised is not null)
            {
                var materialisedPath = GostreamPathResolver.ResolveMoviePath(row.Materialised.FusePath);
                if (File.Exists(materialisedPath))
                {
                    source = await FuseMediaSourceAsync(materialisedPath, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true);
                    tags.Add("phantom");
                }
            }
            else if (row.Availability?.Status == "available")
            {
                source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true);
                tags.Add("phantom");
            }
            else if (row.Availability?.Status == "unavailable")
            {
                source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true);
                tags.Add("phantom");
                tags.Add("unavailable");
            }
            else
            {
                // Never probed yet — Unknown.
                source = PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(row.Metadata.TmdbId), prefixedToken: true);
                tags.Add("phantom");
                tags.Add("unknown");
            }

            items.Add(BuildMovieItemFromMetadata(row.Metadata, new[] { source }, tags));
        }

        return new ChannelItemResult
        {
            Items = items,
            TotalRecordCount = items.Count,
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!ChannelItemId.TryParse(id, out var parsed))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        switch (parsed.Kind)
        {
            case ChannelItemId.KindMovie:
                {
                    var state = await _db.GetMaterialisedStateAsync(
                        parsed.TmdbId!.Value, "movie", -1, -1, cancellationToken).ConfigureAwait(false);
                    if (state is not null)
                    {
                        var path = GostreamPathResolver.ResolveMoviePath(state.FusePath);
                        if (File.Exists(path))
                        {
                            return new[] { await FuseMediaSourceAsync(path, cancellationToken, probe: true).ConfigureAwait(false) };
                        }
                    }

                    return Array.Empty<MediaSourceInfo>();
                }

            case ChannelItemId.KindOrphan:
                {
                    var orphan = await _enumerator.LookupOrphanByHashAsync(
                        parsed.OrphanHash!, cancellationToken).ConfigureAwait(false);
                    if (orphan is null)
                    {
                        return Array.Empty<MediaSourceInfo>();
                    }

                    return new[] { await FuseMediaSourceAsync(orphan.Path, cancellationToken, probe: true).ConfigureAwait(false) };
                }

            default:
                return Array.Empty<MediaSourceInfo>();
        }
    }

    // NOT ISupportsLatestMedia (2026-12-05): core's GetLatestChannelItemsInternal runs
    // RefreshLatestChannelItems -> GetChannelItemsInternal for every ISupportsLatestMedia channel on
    // each Home load, and that path DELETES every existing channel BaseItem missing from the
    // (deliberately bounded, latest-only) root result. Observed live: one Home load removed ~18k
    // movies + ~11k series (and their seasons/episodes) within seconds, breaking open detail pages
    // and playback until warmup rebuilt them. The Home shelves (phantomShelves.js) replace the
    // "Latest in Phantom ..." row. GetLatestMedia stays as a plain method for direct callers.
    // History: restore-latest-row-and-drop-folders re-added ISupportsLatestMedia.
    // It was dropped 2026-06-28 because core's RefreshLatestChannelItems
    // (ChannelManager.cs) uses `is ISupportsLatestMedia` only as a marker to
    // pick channels to refresh, then deep-enumerates them via GetChannelItems
    // (recursing into every folder found at the root) — which on production-
    // shaped data hung the Home screen. That enumeration is now safe: (1) the
    // channel is flat (no folder tiles to recurse into — see the top of
    // GetChannelItems above) and (2) the root query it issues (UserId=
    // Guid.Empty, FolderId=null) hits the O(recent) BuildLatestMovieItemsAsync
    // fast-path above instead of the full catalogue build. GetLatestMedia
    // itself is implemented too (a future/patched core or another consumer
    // reasonably expects a real ISupportsLatestMedia to answer it) using the
    // exact same bounded, Media-only query.
    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
        => await BuildLatestMovieItemsAsync(cancellationToken).ConfigureAwait(false);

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
        if (!ChannelItemId.TryParse(channelItemExternalId, out var parsed))
        {
            return null!;
        }

        switch (parsed.Kind)
        {
            case ChannelItemId.KindMovie:
                {
                    var state = await _db.GetMaterialisedStateAsync(
                        parsed.TmdbId!.Value, "movie", -1, -1, cancellationToken).ConfigureAwait(false);
                    var built = await BuildMovieItemAsync(parsed.TmdbId!.Value, state, variants: null, cancellationToken).ConfigureAwait(false);
                    return built!;
                }

            case ChannelItemId.KindOrphan:
                {
                    var orphan = await _enumerator.LookupOrphanByHashAsync(
                        parsed.OrphanHash!, cancellationToken).ConfigureAwait(false);
                    return orphan is null ? null! : await BuildOrphanMovieItemAsync(orphan, cancellationToken).ConfigureAwait(false);
                }

            default:
                return null!;
        }
    }

    /// <summary>
    /// Build a single movie ChannelItemInfo. <paramref name="materialised"/>
    /// when non-null gives a real FUSE MediaSource; null produces a phantom
    /// item with a native opening MediaSource and Tags=["phantom"]. Returns null
    /// if no <c>tmdb_metadata</c> row exists yet — the caller skips the item
    /// for this tick and the next DiscoveryRefreshTask warms the metadata.
    /// </summary>
    private async Task<ChannelItemInfo?> BuildMovieItemAsync(int tmdb, MaterialisedStateRow? materialised, IReadOnlyList<MediaSourceInfo>? variants, CancellationToken ct)
    {
        var meta = await _db.GetTmdbMetadataAsync(tmdb, "movie", ct).ConfigureAwait(false);
        if (meta is null)
        {
            _logger.LogDebug("Skipping tmdb={Tmdb} (no metadata row yet)", tmdb);
            return null;
        }

        var id = ChannelItemId.ForMovie(tmdb).Encode();
        var sources = new List<MediaSourceInfo>();
        var tags = new List<string>();
        if (materialised is not null)
        {
            var materialisedPath = GostreamPathResolver.ResolveMoviePath(materialised.FusePath);
            if (File.Exists(materialisedPath))
            {
                sources.Add(await FuseMediaSourceAsync(materialisedPath, ct).ConfigureAwait(false));
            }
            else
            {
                sources.Add(PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(tmdb), prefixedToken: true));
                tags.Add("phantom");
            }
        }
        else if (variants is { Count: > 0 })
        {
            sources.Add(SelectDefaultVariant(variants));
            tags.Add("external");
        }
        else
        {
            sources.Add(PhantomMaterialisingMediaSourceProvider.CreateOpeningMediaSource(ChannelItemId.ForMovie(tmdb), prefixedToken: true));
            tags.Add("phantom");
        }

        return BuildMovieItemFromMetadata(meta, sources, tags);
    }

    private sealed record EnrichedGostreamMovie(int TmdbId, TmdbMetadataRow Metadata, MediaSourceInfo Source);

    private async Task<EnrichedGostreamMovie?> TryResolveEnrichedGostreamMovieAsync(string path, CancellationToken ct)
    {
        if (!TryParseGostreamMovieName(path, out var title, out var year))
        {
            return null;
        }

        int tmdbId;
        lock (_gostreamMovieTmdbByPath)
        {
            _gostreamMovieTmdbByPath.TryGetValue(path, out tmdbId);
        }

        if (tmdbId == 0)
        {
            var persisted = await _db.GetGostreamPathTmdbAsync(path, "movie", ct).ConfigureAwait(false);
            if (persisted is { } cached && cached != 0)
            {
                tmdbId = cached;
                lock (_gostreamMovieTmdbByPath)
                {
                    _gostreamMovieTmdbByPath[path] = tmdbId;
                }
            }
        }

        if (tmdbId == 0)
        {
            IReadOnlyList<TmdbSearchHit> hits;
            try
            {
                hits = await _tmdbClient.SearchMoviesAsync(title, year, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "TMDB search failed for gostream file {Path}", path);
                return null;
            }

            if (hits.Count == 0)
            {
                return null;
            }

            tmdbId = hits[0].Id;
            await _db.UpsertGostreamPathTmdbAsync(path, "movie", tmdbId, ct).ConfigureAwait(false);
            lock (_gostreamMovieTmdbByPath)
            {
                _gostreamMovieTmdbByPath[path] = tmdbId;
            }
        }

        var details = await _db.GetTmdbMetadataAsync(tmdbId, "movie", ct).ConfigureAwait(false);
        if (details is null)
        {
            try
            {
                var movie = await _tmdbClient.GetMovieAsync(tmdbId, null, ct).ConfigureAwait(false);
                if (movie is null)
                {
                    return null;
                }

                details = MapMovieDetails(movie);
                await _db.UpsertTmdbMetadataAsync(details, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "TMDB details fetch failed for gostream file {Path} tmdb={Tmdb}", path, tmdbId);
                return null;
            }
        }

        return new EnrichedGostreamMovie(details.TmdbId, details, await FuseMediaSourceAsync(path, ct).ConfigureAwait(false));
    }

    private static MediaSourceInfo SelectDefaultVariant(IReadOnlyList<MediaSourceInfo> sources)
        => sources
            .OrderByDescending(s => ScoreVariantPath(s.Path ?? string.Empty))
            .ThenBy(s => s.Path, StringComparer.Ordinal)
            .First();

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

    private static ChannelItemInfo BuildMovieItemFromMetadata(TmdbMetadataRow meta, IReadOnlyList<MediaSourceInfo> sources, List<string> tags)
    {
        var item = new ChannelItemInfo
        {
            Id = ChannelItemId.ForMovie(meta.TmdbId).Encode(),
            Name = meta.Title,
            OriginalTitle = meta.OriginalTitle,
            Overview = meta.Overview,
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            ImageUrl = meta.PosterUrl,
            ProductionYear = meta.Year,
            PremiereDate = meta.Year is { } y ? new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            // p10-relevance-sort: "Recently added" sort proxy — when this
            // title first entered the plugin's own catalogue.
            DateCreated = meta.FetchedAt.UtcDateTime,
            CommunityRating = meta.CommunityRating is { } cr ? (float)cr : null,
            OfficialRating = meta.OfficialRating,
            Tags = tags,
            MediaSources = sources.ToList(),
        };

        if (meta.Genres is { Length: > 0 })
        {
            item.Genres = meta.Genres.ToList();
        }

        if (meta.RuntimeMinutes is { } rt && rt > 0)
        {
            item.RunTimeTicks = TimeSpan.FromMinutes(rt).Ticks;
        }

        item.ProviderIds["Tmdb"] = meta.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return item;
    }

    private static TmdbMetadataRow MapMovieDetails(TmdbMovieDetails movie)
    {
        var title = !string.IsNullOrWhiteSpace(movie.Title) ? movie.Title! : (movie.OriginalTitle ?? string.Empty);
        var year = ParseYear(movie.ReleaseDate);
        return new TmdbMetadataRow(
            movie.Id,
            "movie",
            title,
            year,
            movie.Overview,
            BuildPosterUrl(movie.PosterPath),
            BuildPosterUrl(movie.BackdropPath),
            movie.Genres,
            null,
            movie.VoteAverage,
            movie.OriginalTitle,
            DateTimeOffset.UtcNow,
            movie.Runtime > 0 ? movie.Runtime : null);
    }

    private static bool TryParseGostreamMovieName(string path, out string title, out int? year)
    {
        var stem = Path.GetFileNameWithoutExtension(path).Replace('_', ' ');
        stem = Regex.Replace(stem, @"\b(480p|720p|1080p|2160p|4k|hdr|dv|atmos|remux|x264|x265|h264|h265|hevc|aac|5\.1|7\.1)\b", string.Empty, RegexOptions.IgnoreCase).Trim();
        stem = Regex.Replace(stem, @"\b[a-f0-9]{8}\b$", string.Empty, RegexOptions.IgnoreCase).Trim();
        var m = Regex.Match(stem, @"^(?<title>.+?)\s+(?<year>(19|20)\d{2})(\b|$)");
        if (m.Success)
        {
            title = Regex.Replace(m.Groups["title"].Value, @"\s+", " ").Trim();
            year = int.Parse(m.Groups["year"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            title = Regex.Replace(stem, @"\s+", " ").Trim();
            year = null;
        }

        return !string.IsNullOrWhiteSpace(title);
    }

    private static int? ParseYear(string? date)
        => !string.IsNullOrWhiteSpace(date) && date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : null;

    private static string? BuildPosterUrl(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : "https://image.tmdb.org/t/p/w500" + path;

    private async Task<ChannelItemInfo> BuildOrphanMovieItemAsync(GostreamFileEntry o, CancellationToken ct)
    {
        var id = ChannelItemId.ForOrphanPath(o.Path).Encode();
        return new ChannelItemInfo
        {
            Id = id,
            Name = Path.GetFileNameWithoutExtension(o.Path),
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            Tags = new List<string> { "external" },
            MediaSources = new List<MediaSourceInfo> { await FuseMediaSourceAsync(o.Path, ct).ConfigureAwait(false) },
        };
    }

    private Task<MediaSourceInfo> FuseMediaSourceAsync(string path, CancellationToken ct, bool probe = false)
        => probe
            ? PhantomMediaSourceBuilder.CreateFileMediaSourceAsync(path, _mediaEncoder, _logger, ct)
            : Task.FromResult(PhantomMediaSourceBuilder.CreateFileMediaSource(path));
}
