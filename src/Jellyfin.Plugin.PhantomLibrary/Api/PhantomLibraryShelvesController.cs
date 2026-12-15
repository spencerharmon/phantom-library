using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace Jellyfin.Plugin.PhantomLibrary.Api;

/// <summary>A single item in a Home-screen shelf.</summary>
public sealed class ShelfItem
{
    /// <summary>The navigable Jellyfin item guid (32-hex, no dashes) — the client opens <c>#/details?id=&lt;Id&gt;</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Display name.</summary>
    public required string Name { get; init; }

    /// <summary>Poster image URL (may be null/empty; the shim renders a placeholder).</summary>
    public string? ImageUrl { get; init; }

    /// <summary>"Movie" | "Series" — for a11y / analytics only.</summary>
    public required string Type { get; init; }

    /// <summary>
    /// "unavailable" / "unknown" for titles with no confirmed source (only ever returned by
    /// the full-page view with <c>includeUnavailable=true</c>), else null.
    /// </summary>
    public string? State { get; init; }
}

/// <summary>A titled Home-screen shelf (curated row) with its ordered members.</summary>
public sealed class ShelfRow
{
    /// <summary>Unique row key (<c>{category}::{movie|tv}</c>, e.g. <c>genre_action::movie</c>).</summary>
    public required string Key { get; init; }

    /// <summary>Base curated category key (e.g. <c>available_now</c>, <c>genre_action</c>) — shared by the Movie and TV variants.</summary>
    public required string Category { get; init; }

    /// <summary>Human category title (e.g. "Available now", "Action").</summary>
    public required string Title { get; init; }

    /// <summary>"Movie" or "Series" — the single media type of every member; drives the Home Movies/TV filter toggle.</summary>
    public required string MediaType { get; init; }

    /// <summary>Ordered, navigable members.</summary>
    public required IReadOnlyList<ShelfItem> Items { get; init; }
}

/// <summary>One page of a shelf's full (uncapped) membership.</summary>
public sealed class ShelfPage
{
    /// <summary>The rail key requested (<c>{category}::{movie|tv}</c>).</summary>
    public required string Key { get; init; }

    /// <summary>Base category key.</summary>
    public required string Category { get; init; }

    /// <summary>Shelf title.</summary>
    public required string Title { get; init; }

    /// <summary>"Movie" or "Series".</summary>
    public required string MediaType { get; init; }

    /// <summary>Total navigable members (all pages).</summary>
    public required int TotalRecordCount { get; init; }

    /// <summary>Index of the first returned item.</summary>
    public required int StartIndex { get; init; }

    /// <summary>This page's members.</summary>
    public required IReadOnlyList<ShelfItem> Items { get; init; }

    /// <summary>Rolling window (titles kept in the page) for normal clients.</summary>
    public int WindowTitles { get; init; }

    /// <summary>Rolling window for lean clients (Xbox).</summary>
    public int LeanWindowTitles { get; init; }
}

/// <summary>One browsable genre or channel shelf on the Genres / Channels pages.</summary>
public sealed class ShelfCatalogEntry
{
    /// <summary>Rail key (<c>{category}::{movie|tv}</c>) — opens the full-page shelf.</summary>
    public required string Key { get; init; }

    /// <summary>Shelf title (genre or channel name).</summary>
    public required string Title { get; init; }

    /// <summary>"Movie" or "Series".</summary>
    public required string MediaType { get; init; }

    /// <summary>Playable titles in the shelf.</summary>
    public required int Count { get; init; }

    /// <summary>Poster of the shelf's top title.</summary>
    public string? ImageUrl { get; init; }

    /// <summary>Whether the current user pinned it to Home.</summary>
    public bool Pinned { get; init; }
}

/// <summary>The Genres / Channels navigation payload.</summary>
public sealed class ShelfCatalog
{
    /// <summary>Every genre shelf (movies and TV).</summary>
    public required IReadOnlyList<ShelfCatalogEntry> Genres { get; init; }

    /// <summary>Every streaming-service / network shelf (movies and TV).</summary>
    public required IReadOnlyList<ShelfCatalogEntry> Channels { get; init; }
}

/// <summary>The current user's pinned shelves.</summary>
public sealed class ShelfPins
{
    /// <summary>Pinned rail keys.</summary>
    public required IReadOnlyList<string> Keys { get; init; }
}

/// <summary>The <c>/Plugins/PhantomLibrary/Shelves</c> payload.</summary>
public sealed class ShelvesResponse
{
    /// <summary>Ordered shelves for the Home screen.</summary>
    public required IReadOnlyList<ShelfRow> Rows { get; init; }
}

/// <summary>
/// home-shelves-web-shim.
///
/// Serves the Netflix-style Home-screen shelves for phantom-library. Two
/// endpoints, mirroring the established kebab.js/badges.js web-shim pattern
/// (Jellyfin 10.11.x exposes CustomCss but no CustomJs, so the fork image injects
/// plugin-served scripts into jellyfin-web/index.html):
///
///   GET /Plugins/PhantomLibrary/shelves.js  — the injected browser shim (no-auth,
///        served as text/javascript from the embedded resource).
///   GET /Plugins/PhantomLibrary/Shelves     — the row data (authenticated): the
///        SAME tested <see cref="CuratedRows"/> categorisation the retired folder
///        view used, over the bounded flat movie + top-level-series lists, with
///        each member resolved to its navigable Jellyfin item guid.
///
/// Guid resolution reuses the derivation verified against 10.11.9's ChannelManager
/// (<c>GetNewItemId(externalId + channelName + "16", typeof(T))</c>; see
/// <see cref="Channels.ChannelIds"/> / PhantomLibraryBadgesController). Every guid
/// is validated with <see cref="ILibraryManager.GetItemById(Guid)"/>; a member
/// whose BaseItem core has not (yet) wrapped is dropped rather than emitted with a
/// non-navigable id — never a placeholder.
/// </summary>
[ApiController]
[Route("Plugins/PhantomLibrary")]
[Produces("application/json")]
public sealed class PhantomLibraryShelvesController : ControllerBase
{
    private const string ShelvesScriptResource = "Jellyfin.Plugin.PhantomLibrary.Configuration.phantomShelves.js";

    // Hard cap on the recent-play-history sample the per-user taste profile is
    // built from — keeps the profile query O(recent), never O(catalogue).
    private const int PlayHistorySampleCap = 250;

    // A favourite counts as much as two recent plays.
    private const double FavouriteWeight = 2.0;

    // Display order for well-known rows; genre_* rows sort after these (alpha),
    // leaving_soon last. Unlisted keys fall between the two via a large default.
    private static readonly Dictionary<string, int> RowOrder = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [CuratedRows.KeyAvailableNow] = 0,
        [CuratedRows.KeyHealthiestSwarms] = 1,
        [CuratedRows.KeyNewReleases] = 1,
        [CuratedRows.KeyTrending] = 2,
        [CuratedRows.KeyPopular] = 3,
        [CuratedRows.KeyForYou] = 4,
        [CuratedRows.KeyLeavingSoon] = 100,
    };

    private readonly PhantomMoviesChannel? _movies;
    private readonly PhantomShowsChannel? _shows;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly Library.ProviderCollectionStore _collections;
    private readonly Library.ShelfPinStore _pins;
    private readonly ILogger<PhantomLibraryShelvesController> _logger;

    /// <summary>Initializes a new instance of the <see cref="PhantomLibraryShelvesController"/> class.</summary>
    /// <param name="channels">All registered channels; the phantom movie/show channels are selected out.</param>
    /// <param name="libraryManager">Library manager for channel-item guid derivation + validation.</param>
    /// <param name="userManager">User manager for resolving the acting user's watch history.</param>
    /// <param name="collections">Current streaming-service / network membership.</param>
    /// <param name="pins">Per-user pinned shelves.</param>
    /// <param name="logger">Logger.</param>
    public PhantomLibraryShelvesController(
        IEnumerable<IChannel> channels,
        ILibraryManager libraryManager,
        IUserManager userManager,
        Library.ProviderCollectionStore collections,
        Library.ShelfPinStore pins,
        ILogger<PhantomLibraryShelvesController> logger)
    {
        _pins = pins ?? throw new ArgumentNullException(nameof(pins));
        _collections = collections ?? throw new ArgumentNullException(nameof(collections));
        ArgumentNullException.ThrowIfNull(channels);
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var list = channels as IReadOnlyList<IChannel> ?? channels.ToList();
        _movies = list.OfType<PhantomMoviesChannel>().FirstOrDefault();
        _shows = list.OfType<PhantomShowsChannel>().FirstOrDefault();
    }

    /// <summary>Serves the injected Home-shelves browser shim.</summary>
    /// <returns>The <c>phantomShelves.js</c> script.</returns>
    [HttpGet("shelves.js")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetShelvesScript()
    {
        var stream = typeof(PhantomLibraryShelvesController).Assembly.GetManifestResourceStream(ShelvesScriptResource);
        if (stream is null)
        {
            _logger.LogError("phantomShelves.js embedded resource {Resource} not found", ShelvesScriptResource);
            return NotFound();
        }

        return File(stream, "text/javascript");
    }

    /// <summary>Builds the curated, per-user Home-screen shelves (separate Movie and TV rails).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The ordered shelves.</returns>
    [HttpGet("Shelves")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ShelvesResponse>> GetShelves(CancellationToken ct)
    {
        // Per-user visibility (subtracts the user's hidden set); Guid.Empty gives
        // the server-wide visible catalogue, which is the correct fallback when
        // the claim is absent rather than an error.
        _ = TryGetCurrentUserId(out var userId);

        // Building Home takes seconds (every shelf for both channels + the taste profile), so it
        // is cached per user and served stale-while-revalidate: fresh (< HomeFreshFor) is
        // returned as is; older (< HomeServeStaleFor) is returned immediately while one
        // background rebuild runs; anything older (or a cold cache) waits for a build.
        var key = userId.ToString("N", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        if (HomeCache.TryGetValue(key, out var cached) && now - cached.BuiltAt < HomeServeStaleFor)
        {
            // Built while streaming-service / network collections were still loading (after a
            // restart): serve it, rebuild once. Routine membership refreshes do not rebuild.
            if (now - cached.BuiltAt >= HomeFreshFor || cached.Collections < _collections.Count)
            {
                _ = RebuildHomeAsync(key, userId);
            }

            return Ok(cached.Response);
        }

        return Ok(await RebuildHomeAsync(key, userId).WaitAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Rebuild interval per user (config ShelvesRebuildHours, default 12 h, clamped 1 h .. 7 d).</summary>
    internal static TimeSpan RebuildEvery
        => TimeSpan.FromHours(Math.Clamp((Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration()).ShelvesRebuildHours is > 0 and var h ? h : 12, 1, 168));

    private static TimeSpan HomeFreshFor => RebuildEvery;

    // Past this a request waits for a fresh build instead of serving the old one.
    private static TimeSpan HomeServeStaleFor => RebuildEvery * 2;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ShelvesResponse Response, DateTimeOffset BuiltAt, int Collections)> HomeCache = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<ShelvesResponse>> HomeBuilds = new(StringComparer.Ordinal);

    /// <summary>
    /// Preload (HomePreloadWorker): rebuild the user's Home and both full-shelf row sets, one build
    /// at a time with <paramref name="gap"/> between them so preloading never adds more than one
    /// concurrent build to the server.
    /// </summary>
    internal async Task PreloadAsync(Guid userId, TimeSpan gap, CancellationToken ct)
    {
        // Rebuild only what is missing or older than RebuildEvery (or built before collections
        // finished loading): each user is rebuilt at most once per interval.
        var key = userId.ToString("N", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        if (!HomeCache.TryGetValue(key, out var home) || now - home.BuiltAt >= RebuildEvery || home.Collections < _collections.Count)
        {
            await RebuildHomeAsync(key, userId).WaitAsync(ct).ConfigureAwait(false);
            await Task.Delay(gap, ct).ConfigureAwait(false);
        }

        foreach (var isSeries in new[] { false, true })
        {
            var fullKey = string.Create(CultureInfo.InvariantCulture, $"{userId:N}|{(isSeries ? "tv" : "movie")}|False");
            if (!FullRowsCache.TryGetValue(fullKey, out var full) || now - full.BuiltAt >= RebuildEvery || full.Collections < _collections.Count)
            {
                await GetFullRowsAsync(userId, isSeries, includeUnavailable: false, forceRebuild: true).WaitAsync(ct).ConfigureAwait(false);
                await Task.Delay(gap, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Drops a user's cached Home (after a pin change).</summary>
    internal static void InvalidateHome(Guid userId) => HomeCache.TryRemove(userId.ToString("N", CultureInfo.InvariantCulture), out _);

    /// <summary>Single-flight Home build per user; the result replaces the cache entry.</summary>
    private Task<ShelvesResponse> RebuildHomeAsync(string key, Guid userId)
    {
        return HomeBuilds.GetOrAdd(key, buildKey => Task.Run(async () =>
        {
            try
            {
                var collectionCount = _collections.Count;
                var response = await BuildHomeAsync(userId, CancellationToken.None).ConfigureAwait(false);
                if (HomeCache.Count > 1000)
                {
                    HomeCache.Clear();
                }

                HomeCache[key] = (response, DateTimeOffset.UtcNow, collectionCount);
                return response;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Home shelves build failed for user {UserId}", key);
                throw;
            }
            finally
            {
                HomeBuilds.TryRemove(buildKey, out var unused);
            }
        }));
    }

    private async Task<ShelvesResponse> BuildHomeAsync(Guid userId, CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var collections = CollectionsFor(config);
        var rowSize = Math.Max(1, config.CuratedRowSize);

        // Movies, TV and the taste profile are independent: build them concurrently.
        var movieTask = _movies is not null
            ? _movies.BuildShelfRowsAsync(userId, rowSize, includeUnavailable: false, collections, ct)
            : Task.FromResult((IReadOnlyList<CuratedRow>)Array.Empty<CuratedRow>());
        var showTask = _shows is not null
            ? _shows.BuildShelfRowsAsync(userId, rowSize, includeUnavailable: false, collections, ct)
            : Task.FromResult((IReadOnlyList<CuratedRow>)Array.Empty<CuratedRow>());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long moviesMs = 0, showsMs = 0, profileMs = 0;
        movieTask = movieTask.ContinueWith(t => { moviesMs = sw.ElapsedMilliseconds; return t; }, TaskScheduler.Default).Unwrap();
        showTask = showTask.ContinueWith(t => { showsMs = sw.ElapsedMilliseconds; return t; }, TaskScheduler.Default).Unwrap();
        var profileTask = Task.Run(() => { var p = BuildTasteProfile(userId, collections, ct); profileMs = sw.ElapsedMilliseconds; return p; }, ct);
        var movieRows = await movieTask.ConfigureAwait(false);
        var showRows = await showTask.ConfigureAwait(false);

        // home-shelves-split-tv-movie: do NOT merge the two channels' rows. Each
        // (category, media-type) pairing becomes its own rail so a category like
        // "Available now" or "Action" yields a separate Movie rail and TV rail.
        var rails = new List<RailCandidate>();

        void Collect(IReadOnlyList<CuratedRow> rows, string mediaType, string typeSlug)
        {
            foreach (var row in rows)
            {
                var items = new List<ShelfItem>();
                foreach (var item in row.Items)
                {
                    var shelfItem = ToShelfItem(item);
                    if (shelfItem is not null)
                    {
                        items.Add(shelfItem);
                    }
                }

                if (items.Count == 0)
                {
                    continue;
                }

                rails.Add(new RailCandidate(
                    Key: row.Key + "::" + typeSlug,
                    Category: row.Key,
                    Title: row.Title,
                    MediaType: mediaType,
                    Items: items));
            }
        }

        Collect(movieRows, "Movie", "movie");
        Collect(showRows, "Series", "tv");

        // home-shelves-per-user-curation: rank + trim the candidate rails to the
        // subset that best matches what this user actually watches (genre
        // affinity × movie/TV share), bounded by config. Cold-start users get a
        // sensible default subset from the same selector.
        var maxRails = Math.Max(1, config.CuratedHomeMaxRails);
        var profile = await profileTask.ConfigureAwait(false);
        var pins = await _pins.GetAsync(userId, ct).ConfigureAwait(false);
        var selected = HomeRailSelector.Select(
            rails,
            profile,
            maxRails,
            RowOrder,
            new RotationOptions(
                Math.Max(0, config.CuratedHomeMaxCollectionRails),
                RotationSeed(userId, DateTime.UtcNow, config.CuratedHomeRotationHours),
                config.CuratedHomeTemperature > 0 ? config.CuratedHomeTemperature : 0.35,
                Math.Max(0, config.CuratedHomeInterestRails),
                new HashSet<string>(pins, StringComparer.Ordinal)));

        var ordered = selected
            .Select(r => new ShelfRow
            {
                Key = r.Key,
                Category = r.Category,
                Title = r.Title,
                MediaType = r.MediaType,
                Items = r.Items,
            })
            .ToList();

        _logger.LogInformation(
            "Home shelves built for {UserId} in {TotalMs} ms (movies {MoviesMs} ms, tv {ShowsMs} ms, taste profile {ProfileMs} ms, {Rows} rows)",
            userId.ToString("N", CultureInfo.InvariantCulture),
            sw.ElapsedMilliseconds,
            moviesMs,
            showsMs,
            profileMs,
            ordered.Count);
        return new ShelvesResponse { Rows = ordered };
    }

    /// <summary>
    /// The full, uncapped membership of one shelf (the "See all" page), paged. Unavailable /
    /// unprobed titles are excluded unless <paramref name="includeUnavailable"/> is set — the
    /// only list surface that shows them besides search.
    /// </summary>
    /// <param name="key">Rail key, <c>{category}::{movie|tv}</c>.</param>
    /// <param name="includeUnavailable">Include titles with no confirmed source.</param>
    /// <param name="startIndex">First item to return.</param>
    /// <param name="limit">Page size (1..500).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The requested page.</returns>
    [HttpGet("Shelves/Full")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ShelfPage>> GetShelfPage(
        [FromQuery] string key,
        [FromQuery] bool includeUnavailable = false,
        [FromQuery] int startIndex = 0,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        if (!TryParseRailKey(key, out var category, out var isSeries))
        {
            return NotFound();
        }

        _ = TryGetCurrentUserId(out var userId);
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var entry = await GetFullRowsAsync(userId, isSeries, includeUnavailable).ConfigureAwait(false);
        var cached = entry.MembersOf(category, ToShelfItem);
        if (cached is null)
        {
            return NotFound();
        }

        var title = cached.Value.Title;
        var members = cached.Value.Members;
        var start = Math.Clamp(startIndex, 0, members.Count);
        var take = Math.Clamp(limit, 1, 500);
        return Ok(new ShelfPage
        {
            Key = category + "::" + (isSeries ? "tv" : "movie"),
            Category = category,
            Title = title,
            MediaType = isSeries ? "Series" : "Movie",
            TotalRecordCount = members.Count,
            StartIndex = start,
            Items = members.Skip(start).Take(take).ToList(),
            WindowTitles = Math.Clamp(config.FullShelfWindowTitles, 24, 2000),
            LeanWindowTitles = Math.Clamp(config.FullShelfLeanWindowTitles, 24, 2000),
        });
    }

    // Every full-page shelf (and the Genres / Channels catalogue) is a slice of the same uncapped
    // row set per (user, media type, toggle), which costs seconds to build (O(catalogue)). Build
    // it once, cache it stale-while-revalidate (fresh FullFreshFor, served while one background
    // rebuild runs up to FullServeStaleFor), and slice per shelf. Bounded to FullRowsMaxEntries
    // entries, oldest evicted first.
    private static TimeSpan FullFreshFor => RebuildEvery;

    private static TimeSpan FullServeStaleFor => RebuildEvery * 2;
    private const int FullRowsMaxEntries = 24;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FullRows> FullRowsCache = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<FullRows>> FullRowsBuilds = new(StringComparer.Ordinal);

    /// <summary>One user's uncapped shelves of one media type, plus lazily converted per-shelf members.</summary>
    internal sealed class FullRows
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Title, IReadOnlyList<ShelfItem> Members)?> _members = new(StringComparer.Ordinal);

        public FullRows(IReadOnlyList<CuratedRow> rows, DateTimeOffset builtAt, int collections)
        {
            Rows = rows;
            BuiltAt = builtAt;
            Collections = collections;
        }

        public int Collections { get; }

        public IReadOnlyList<CuratedRow> Rows { get; }

        public DateTimeOffset BuiltAt { get; }

        public (string Title, IReadOnlyList<ShelfItem> Members)? MembersOf(string category, Func<ChannelItemInfo, ShelfItem?> convert)
            => _members.GetOrAdd(category, c =>
            {
                var row = CuratedRows.Find(Rows, c);
                if (row is null)
                {
                    return null;
                }

                var members = new List<ShelfItem>(row.Items.Count);
                foreach (var item in row.Items)
                {
                    if (convert(item) is { } shelfItem)
                    {
                        members.Add(shelfItem);
                    }
                }

                return (row.Title, members);
            });
    }

    /// <summary>The user's uncapped rows for a media type, from cache (stale-while-revalidate) or a single-flight build.</summary>
    internal async Task<FullRows> GetFullRowsAsync(Guid userId, bool isSeries, bool includeUnavailable, bool forceRebuild = false)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{userId:N}|{(isSeries ? "tv" : "movie")}|{includeUnavailable}");
        var now = DateTimeOffset.UtcNow;
        if (!forceRebuild && FullRowsCache.TryGetValue(key, out var cached) && now - cached.BuiltAt < FullServeStaleFor)
        {
            if (now - cached.BuiltAt >= FullFreshFor || cached.Collections < _collections.Count)
            {
                _ = BuildFullRowsAsync(key, userId, isSeries, includeUnavailable);
            }

            return cached;
        }

        return await BuildFullRowsAsync(key, userId, isSeries, includeUnavailable).ConfigureAwait(false);
    }

    private Task<FullRows> BuildFullRowsAsync(string key, Guid userId, bool isSeries, bool includeUnavailable)
    {
        return FullRowsBuilds.GetOrAdd(key, buildKey => Task.Run(async () =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var collectionCount = _collections.Count;
                var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
                var collections = CollectionsFor(config);
                IReadOnlyList<CuratedRow> rows = isSeries
                    ? (_shows is null ? Array.Empty<CuratedRow>() : await _shows.BuildShelfRowsAsync(userId, int.MaxValue, includeUnavailable, collections, CancellationToken.None).ConfigureAwait(false))
                    : (_movies is null ? Array.Empty<CuratedRow>() : await _movies.BuildShelfRowsAsync(userId, int.MaxValue, includeUnavailable, collections, CancellationToken.None).ConfigureAwait(false));
                var entry = new FullRows(rows, DateTimeOffset.UtcNow, collectionCount);

                // Convert every shelf now (off the request path) so opening any of them is a slice.
                // Existence is checked once per unique title in batches — per-card lookups made
                // this tens of thousands of DB round trips.
                var existing = ExistingItemIds(rows);
                foreach (var row in rows)
                {
                    entry.MembersOf(row.Key, item => ToShelfItem(item, existing));
                }
                while (FullRowsCache.Count >= FullRowsMaxEntries)
                {
                    var oldest = FullRowsCache.OrderBy(kv => kv.Value.BuiltAt).FirstOrDefault();
                    if (oldest.Key is null || !FullRowsCache.TryRemove(oldest.Key, out var removed))
                    {
                        break;
                    }
                }

                FullRowsCache[buildKey] = entry;
                _logger.LogInformation("Full shelves built for {Key} in {Ms} ms ({Rows} rows)", buildKey, sw.ElapsedMilliseconds, rows.Count);
                return entry;
            }
            finally
            {
                FullRowsBuilds.TryRemove(buildKey, out var unused);
            }
        }));
    }

    /// <summary>Every genre and channel shelf available to the user (Genres / Channels pages).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The catalogue.</returns>
    [HttpGet("Shelves/Catalog")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ShelfCatalog>> GetShelfCatalog(CancellationToken ct)
    {
        _ = TryGetCurrentUserId(out var userId);
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var cacheKey = userId.ToString("N", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        if (!CatalogCache.TryGetValue(cacheKey, out var cached) || cached.Expires <= now)
        {
            var entries = await BuildCatalogEntriesAsync(userId, config, CancellationToken.None).ConfigureAwait(false);
            if (CatalogCache.Count >= 64)
            {
                CatalogCache.Clear();
            }

            cached = (entries, now + CatalogCacheTtl);
            CatalogCache[cacheKey] = cached;
        }

        var pins = new HashSet<string>(await _pins.GetAsync(userId, ct).ConfigureAwait(false), StringComparer.Ordinal);
        ShelfCatalogEntry WithPin(ShelfCatalogEntry e) => new()
        {
            Key = e.Key, Title = e.Title, MediaType = e.MediaType, Count = e.Count, ImageUrl = e.ImageUrl, Pinned = pins.Contains(e.Key),
        };
        return Ok(new ShelfCatalog
        {
            Genres = cached.Entries.Where(e => e.Key.StartsWith(CuratedRows.GenreKeyPrefix, StringComparison.Ordinal)).Select(WithPin).ToList(),
            Channels = cached.Entries.Where(e => e.Key.StartsWith(Library.ProviderCollections.KeyPrefix, StringComparison.Ordinal)).Select(WithPin).ToList(),
        });
    }

    /// <summary>The current user's pinned shelves.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The pins.</returns>
    [HttpGet("Shelves/Pins")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ShelfPins>> GetPins(CancellationToken ct)
    {
        _ = TryGetCurrentUserId(out var userId);
        return Ok(new ShelfPins { Keys = await _pins.GetAsync(userId, ct).ConfigureAwait(false) });
    }

    /// <summary>Pins or unpins a shelf on the current user's Home.</summary>
    /// <param name="key">Rail key, <c>{category}::{movie|tv}</c>.</param>
    /// <param name="pinned">Pin (true) or unpin (false).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resulting pins.</returns>
    [HttpPost("Shelves/Pins")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ShelfPins>> SetPin([FromQuery] string key, [FromQuery] bool pinned, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId) || !TryParseRailKey(key, out _, out _))
        {
            return BadRequest();
        }

        var keys = await _pins.SetAsync(userId, key, pinned, ct).ConfigureAwait(false);
        InvalidateHome(userId);
        return Ok(new ShelfPins { Keys = keys });
    }

    /// <summary>Admin: pins or unpins a shelf on another user's Home.</summary>
    /// <param name="userId">Target user.</param>
    /// <param name="key">Rail key.</param>
    /// <param name="pinned">Pin or unpin.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The user's resulting pins.</returns>
    [HttpPost("Admin/ShelfPins")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ShelfPins>> SetPinForUser([FromQuery] Guid userId, [FromQuery] string key, [FromQuery] bool pinned, CancellationToken ct)
    {
        if (!TryParseRailKey(key, out _, out _))
        {
            return BadRequest();
        }

        if (_userManager.GetUserById(userId) is null)
        {
            return NotFound();
        }

        var keys = await _pins.SetAsync(userId, key, pinned, ct).ConfigureAwait(false);
        InvalidateHome(userId);
        return Ok(new ShelfPins { Keys = keys });
    }

    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IReadOnlyList<ShelfCatalogEntry> Entries, DateTimeOffset Expires)> CatalogCache = new(StringComparer.Ordinal);

    private async Task<IReadOnlyList<ShelfCatalogEntry>> BuildCatalogEntriesAsync(Guid userId, Configuration.PluginConfiguration config, CancellationToken ct)
    {
        var collections = CollectionsFor(config);
        var entries = new List<ShelfCatalogEntry>();

        void Add(IReadOnlyList<CuratedRow> rows, string mediaType, string slug)
        {
            foreach (var row in rows)
            {
                if (!row.Key.StartsWith(CuratedRows.GenreKeyPrefix, StringComparison.Ordinal)
                    && !row.Key.StartsWith(Library.ProviderCollections.KeyPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                entries.Add(new ShelfCatalogEntry
                {
                    Key = row.Key + "::" + slug,
                    Title = row.Title,
                    MediaType = mediaType,
                    Count = row.Items.Count,
                    ImageUrl = row.Items.FirstOrDefault(i => !string.IsNullOrEmpty(i.ImageUrl))?.ImageUrl,
                });
            }
        }

        if (_movies is not null)
        {
            Add((await GetFullRowsAsync(userId, false, false).ConfigureAwait(false)).Rows, "Movie", "movie");
        }

        if (_shows is not null)
        {
            Add((await GetFullRowsAsync(userId, true, false).ConfigureAwait(false)).Rows, "Series", "tv");
        }

        return entries
            .OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.MediaType == "Movie" ? 0 : 1)
            .ToList();
    }

    internal static bool TryParseRailKey(string? key, out string category, out bool isSeries)
    {
        category = string.Empty;
        isSeries = false;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var sep = key.LastIndexOf("::", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        var slug = key[(sep + 2)..];
        if (slug != "movie" && slug != "tv")
        {
            return false;
        }

        category = key[..sep];
        isSeries = slug == "tv";
        return true;
    }

    /// <summary>Per user, per rotation period (<paramref name="hours"/>) seed: stable within a period.</summary>
    internal static int RotationSeed(Guid userId, DateTime utcNow, int hours)
    {
        var periodHours = Math.Clamp(hours, 1, 24 * 14);
        var period = (long)Math.Floor((utcNow - DateTime.UnixEpoch).TotalHours / periodHours);
        unchecked
        {
            var h = 17;
            foreach (var b in userId.ToByteArray())
            {
                h = (h * 31) + b;
            }

            return (h * 31) + (int)period;
        }
    }

    /// <summary>Per user, per UTC day rotation seed (stable within a day).</summary>
    internal static int RotationSeed(Guid userId, DateTime utcNow)
    {
        unchecked
        {
            var h = 17;
            foreach (var b in userId.ToByteArray())
            {
                h = (h * 31) + b;
            }

            return (h * 31) + DateOnly.FromDateTime(utcNow).DayNumber;
        }
    }

    private IReadOnlyList<Library.ProviderCollectionSnapshot> CollectionsFor(Configuration.PluginConfiguration config)
        => config.ProviderCollectionsEnabled ? _collections.All : Array.Empty<Library.ProviderCollectionSnapshot>();

    /// <summary>
    /// Build the acting user's <see cref="TasteProfile"/> from a BOUNDED recent
    /// play-history query (movies + episodes, capped by <see cref="PlayHistorySampleCap"/>,
    /// most-recently-played first) — never an O(catalogue) scan. Movie genres come
    /// from the item; episode genres are resolved from the parent series (bounded,
    /// cached distinct lookups). Genre weights decay with recency and are
    /// normalized so the top genre = 1.0. Guid.Empty / an unknown user / no
    /// history all yield <see cref="TasteProfile.Empty"/> (cold start).
    /// </summary>
    private TasteProfile BuildTasteProfile(Guid userId, IReadOnlyList<Library.ProviderCollectionSnapshot> collections, CancellationToken ct)
    {
        if (userId == Guid.Empty)
        {
            return TasteProfile.Empty;
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return TasteProfile.Empty;
        }

        IReadOnlyList<BaseItem> played;
        try
        {
            played = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IsPlayed = true,
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                Recursive = true,
                Limit = PlayHistorySampleCap,
                OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
                EnableTotalRecordCount = false,
            }) ?? (IReadOnlyList<BaseItem>)Array.Empty<BaseItem>();
        }
        catch (Exception ex)
        {
            // A history-query failure must never break the Home screen: fall back
            // to the cold-start default subset rather than erroring the endpoint.
            _logger.LogWarning(ex, "taste-profile play-history query failed for user {UserId}; using cold-start default", userId);
            return TasteProfile.Empty;
        }

        // Favourites are explicit taste signals: they weigh more than any single play and
        // include favourited series (not only watched episodes).
        IReadOnlyList<BaseItem> favourites;
        try
        {
            favourites = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IsFavorite = true,
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode },
                Recursive = true,
                Limit = PlayHistorySampleCap,
                EnableTotalRecordCount = false,
            }) ?? (IReadOnlyList<BaseItem>)Array.Empty<BaseItem>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "taste-profile favourites query failed for user {UserId}; using plays only", userId);
            favourites = Array.Empty<BaseItem>();
        }

        var genreRaw = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var collectionRaw = new Dictionary<string, double>(StringComparer.Ordinal);
        var seriesGenreCache = new Dictionary<Guid, string[]>();
        var seriesTmdbCache = new Dictionary<Guid, int?>();
        double movieCount = 0;
        double tvCount = 0;

        void Accumulate(BaseItem item, double weight)
        {
            string[] genres;
            int? tmdb;
            bool isSeries;
            if (item is Episode episode)
            {
                genres = ResolveSeriesGenres(episode, seriesGenreCache);
                tmdb = ResolveSeriesTmdb(episode, seriesTmdbCache);
                isSeries = true;
            }
            else if (item is Series series)
            {
                genres = series.Genres ?? Array.Empty<string>();
                tmdb = TmdbIdOf(series, ChannelItemId.KindSeries);
                isSeries = true;
            }
            else
            {
                genres = item.Genres ?? Array.Empty<string>();
                tmdb = TmdbIdOf(item, ChannelItemId.KindMovie);
                isSeries = false;
            }

            if (isSeries)
            {
                tvCount += weight;
            }
            else
            {
                movieCount += weight;
            }

            if (tmdb is int id)
            {
                foreach (var collection in collections)
                {
                    if (collection.RankOf(isSeries, id) is not null)
                    {
                        var key = collection.Definition.Key;
                        collectionRaw[key] = collectionRaw.TryGetValue(key, out var cw) ? cw + weight : weight;
                    }
                }
            }

            foreach (var genre in genres)
            {
                if (!string.IsNullOrWhiteSpace(genre))
                {
                    genreRaw[genre] = genreRaw.TryGetValue(genre, out var w) ? w + weight : weight;
                }
            }
        }

        var n = played.Count;
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();

            // Recency decay: most-recent play weighs 1.0, oldest in the sample 0.4.
            Accumulate(played[i], 1.0 - (0.6 * i / Math.Max(1, n - 1)));
        }

        foreach (var favourite in favourites)
        {
            ct.ThrowIfCancellationRequested();
            Accumulate(favourite, FavouriteWeight);
        }

        var total = movieCount + tvCount;
        if (total <= 0)
        {
            return TasteProfile.Empty;
        }

        var maxWeight = genreRaw.Count > 0 ? genreRaw.Values.Max() : 0d;
        var normalized = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (maxWeight > 0)
        {
            foreach (var kvp in genreRaw)
            {
                normalized[kvp.Key] = kvp.Value / maxWeight;
            }
        }

        var collectionWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        var maxCollection = collectionRaw.Count > 0 ? collectionRaw.Values.Max() : 0d;
        if (maxCollection > 0)
        {
            foreach (var kvp in collectionRaw)
            {
                collectionWeights[kvp.Key] = kvp.Value / maxCollection;
            }
        }

        var movieShare = movieCount / total;
        return new TasteProfile(normalized, movieShare, 1d - movieShare, played.Count + favourites.Count) { CollectionWeights = collectionWeights };
    }

    /// <summary>TMDB id of a played library or phantom item (provider id, else channel external id).</summary>
    private static int? TmdbIdOf(BaseItem item, string channelKind)
    {
        if (int.TryParse(item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            return id;
        }

        return ChannelItemId.TryParse(item.ExternalId, out var parsed) && parsed.Kind == channelKind ? parsed.TmdbId : null;
    }

    /// <summary>Series TMDB id for an episode (phantom external id, else the parent series), cached per series.</summary>
    private int? ResolveSeriesTmdb(Episode episode, Dictionary<Guid, int?> cache)
    {
        if (ChannelItemId.TryParse(episode.ExternalId, out var parsed) && parsed.Kind == ChannelItemId.KindEpisode)
        {
            return parsed.TmdbId;
        }

        var seriesId = episode.SeriesId;
        if (seriesId == Guid.Empty)
        {
            return null;
        }

        if (!cache.TryGetValue(seriesId, out var tmdb))
        {
            var series = _libraryManager.GetItemById(seriesId);
            tmdb = series is null ? null : TmdbIdOf(series, ChannelItemId.KindSeries);
            cache[seriesId] = tmdb;
        }

        return tmdb;
    }

    /// <summary>
    /// Resolve an episode's genres from its parent series (episodes rarely carry
    /// their own genres). Bounded + cached by series id so a long play history
    /// costs at most one lookup per distinct watched series.
    /// </summary>
    private string[] ResolveSeriesGenres(Episode episode, Dictionary<Guid, string[]> cache)
    {
        var ownGenres = episode.Genres;
        if (ownGenres is { Length: > 0 })
        {
            return ownGenres;
        }

        var seriesId = episode.SeriesId;
        if (seriesId == Guid.Empty)
        {
            return Array.Empty<string>();
        }

        if (cache.TryGetValue(seriesId, out var cached))
        {
            return cached;
        }

        var genres = _libraryManager.GetItemById(seriesId)?.Genres ?? Array.Empty<string>();
        cache[seriesId] = genres;
        return genres;
    }

    /// <summary>
    /// Map a curated-row channel item to a navigable shelf item, or null when its
    /// Jellyfin guid does not resolve (core has not wrapped it yet / not a leaf).
    /// </summary>
    private ShelfItem? ToShelfItem(ChannelItemInfo item) => ToShelfItem(item, null);

    /// <summary>
    /// Ids of <paramref name="rows"/>' items that core has wrapped into a BaseItem, checked in
    /// batched queries (one per <see cref="ExistBatch"/> ids) instead of one lookup per card.
    /// </summary>
    private HashSet<Guid> ExistingItemIds(IReadOnlyList<CuratedRow> rows)
    {
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
        {
            foreach (var item in row.Items)
            {
                if (ShelfGuid(item) is { } g)
                {
                    ids.Add(g.Guid);
                }
            }
        }

        var existing = new HashSet<Guid>();
        var all = ids.ToArray();
        for (var i = 0; i < all.Length; i += ExistBatch)
        {
            var chunk = all.Skip(i).Take(ExistBatch).ToArray();
            foreach (var found in _libraryManager.GetItemIds(new InternalItemsQuery { ItemIds = chunk, EnableTotalRecordCount = false }))
            {
                existing.Add(found);
            }
        }

        return existing;
    }

    private const int ExistBatch = 500;

    private (Guid Guid, string Type)? ShelfGuid(ChannelItemInfo item)
    {
        if (item is null || !ChannelItemId.TryParse(item.Id, out var parsed))
        {
            return null;
        }

        return parsed.Kind switch
        {
            ChannelItemId.KindMovie => (_libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.MoviesName + "16", typeof(Movie)), "Movie"),
            ChannelItemId.KindSeries => (_libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.ShowsName + "16", typeof(Series)), "Series"),
            ChannelItemId.KindEpisode => (_libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.ShowsName + "16", typeof(Episode)), "Episode"),
            _ => null,
        };
    }

    private ShelfItem? ToShelfItem(ChannelItemInfo item, HashSet<Guid>? existing)
    {
        if (item is null || !ChannelItemId.TryParse(item.Id, out var parsed))
        {
            return null;
        }

        Guid guid;
        string type;
        switch (parsed.Kind)
        {
            case ChannelItemId.KindMovie:
                guid = _libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.MoviesName + "16", typeof(Movie));
                type = "Movie";
                break;
            case ChannelItemId.KindSeries:
                guid = _libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.ShowsName + "16", typeof(Series));
                type = "Series";
                break;
            case ChannelItemId.KindEpisode:
                guid = _libraryManager.GetNewItemId(parsed.Encode() + ChannelIds.ShowsName + "16", typeof(Episode));
                type = "Episode";
                break;
            default:
                // season / orphan folders are not shelf cards.
                return null;
        }

        // Only emit ids core has actually wrapped into a BaseItem, so the client's
        // #/details?id=<guid> navigation always resolves. Dropping the rest is
        // preferable to shipping a non-navigable placeholder.
        if (existing is not null ? !existing.Contains(guid) : _libraryManager.GetItemById(guid) is null)
        {
            return null;
        }

        var tags = item.Tags;
        return new ShelfItem
        {
            Id = guid.ToString("N", CultureInfo.InvariantCulture),
            Name = item.Name ?? string.Empty,
            ImageUrl = item.ImageUrl,
            Type = type,
            State = tags is null ? null
                : tags.Contains("unavailable") ? "unavailable"
                : tags.Contains("unknown") ? "unknown"
                : null,
        };
    }

    /// <summary>Resolves the acting user from the <c>Jellyfin-UserId</c> claim.</summary>
    private bool TryGetCurrentUserId(out Guid userId)
    {
        userId = Guid.Empty;
        var claim = User?.Claims
            .FirstOrDefault(c => string.Equals(c.Type, "Jellyfin-UserId", StringComparison.OrdinalIgnoreCase))?.Value;
        return !string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out userId);
    }
}
