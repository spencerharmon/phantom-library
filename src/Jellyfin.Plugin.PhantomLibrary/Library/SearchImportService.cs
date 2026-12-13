using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Library;

/// <summary>Outcome of one search-term import.</summary>
/// <param name="Term">Normalised search term.</param>
/// <param name="Imported">Titles newly written to the catalogue (and created as Jellyfin items).</param>
/// <param name="AlreadyKnown">TMDB hits the catalogue already had.</param>
public sealed record SearchImportResult(string Term, int Imported, int AlreadyKnown)
{
    /// <summary>Gets the catalogued movie hits for the term (TMDB order).</summary>
    public IReadOnlyList<int> MovieIds { get; init; } = Array.Empty<int>();

    /// <summary>Gets the catalogued series hits for the term (TMDB order).</summary>
    public IReadOnlyList<int> SeriesIds { get; init; } = Array.Empty<int>();
}

/// <summary>
/// User-driven import outside the discovery process: a search term is looked up on TMDB
/// (movies + series) and every hit the catalogue does not have is written to it
/// (<see cref="SourceUserSearch"/>) and created as a Jellyfin channel item via the patched
/// per-item refresh, so the same search returns it. New titles enter as unprobed phantoms:
/// searchable (badged), kept off browse lists/shelves until availability finds a source.
/// Concurrent requests for one term share a single import; a term is re-imported at most
/// once per <see cref="TermTtl"/>.
/// </summary>
public class SearchImportService
{
    /// <summary>Catalogue source-mask bit for titles imported by a user search.</summary>
    public const int SourceUserSearch = 16;

    internal static readonly TimeSpan TermTtl = TimeSpan.FromMinutes(30);
    private const int MinTermLength = 3;
    private const int MaxTermLength = 100;
    private const int MaxTrackedTerms = 5000;

    private readonly ITmdbClient _tmdb;
    private readonly PhantomDb _db;
    private readonly IChannelItemRefreshManager _refresh;
    private readonly ChannelStateProvider _state;
    private readonly MediaBrowser.Controller.Library.ILibraryManager? _library;
    private readonly ILogger<SearchImportService> _logger;
    private readonly Func<PluginConfiguration> _config;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<string, (Task<SearchImportResult> Task, DateTimeOffset Started)> _terms = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _creating = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="SearchImportService"/> class.</summary>
    public SearchImportService(
        ITmdbClient tmdb,
        PhantomDb db,
        IChannelItemRefreshManager refresh,
        ChannelStateProvider state,
        MediaBrowser.Controller.Library.ILibraryManager library,
        ILogger<SearchImportService> logger)
        : this(tmdb, db, refresh, state, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration(), () => DateTimeOffset.UtcNow, library)
    {
    }

    internal SearchImportService(
        ITmdbClient tmdb,
        PhantomDb db,
        IChannelItemRefreshManager refresh,
        ChannelStateProvider state,
        ILogger<SearchImportService> logger,
        Func<PluginConfiguration> config,
        Func<DateTimeOffset> now,
        MediaBrowser.Controller.Library.ILibraryManager? library = null)
    {
        _library = library;
        _tmdb = tmdb ?? throw new ArgumentNullException(nameof(tmdb));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _now = now ?? throw new ArgumentNullException(nameof(now));
    }

    /// <summary>Normalises a raw search term; null when it should not trigger an import.</summary>
    public static string? NormaliseTerm(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var term = string.Join(' ', raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        if (term.Length < MinTermLength || term.Length > MaxTermLength || !term.Any(char.IsLetterOrDigit))
        {
            return null;
        }

        return term;
    }

    /// <summary>
    /// Starts (or joins) the import for <paramref name="rawTerm"/> and waits for it up to
    /// <paramref name="maxWait"/>. The import itself is never cancelled by the caller: it
    /// finishes in the background so a slow TMDB still benefits the next search.
    /// </summary>
    public async Task<SearchImportResult?> ImportAsync(string? rawTerm, TimeSpan maxWait, CancellationToken ct)
    {
        var cfg = _config();
        var term = NormaliseTerm(rawTerm);
        if (!cfg.SearchImportEnabled || term is null)
        {
            return null;
        }

        var now = _now();
        if (_terms.Count > MaxTrackedTerms)
        {
            foreach (var kv in _terms.Where(kv => now - kv.Value.Started > TermTtl).ToList())
            {
                _terms.TryRemove(kv.Key, out _);
            }
        }

        var entry = _terms.AddOrUpdate(
            term,
            _ => (RunAsync(term), now),
            (_, existing) => now - existing.Started > TermTtl || existing.Task.IsFaulted
                ? (RunAsync(term), now)
                : existing);

        var waitFor = EnsureAfterAsync(entry.Task);
        var winner = await Task.WhenAny(waitFor, Task.Delay(maxWait, ct)).ConfigureAwait(false);
        return winner == waitFor && waitFor.IsCompletedSuccessfully ? waitFor.Result : null;
    }

    /// <summary>
    /// After the (possibly cached) TMDB import, make sure every hit has a Jellyfin item. Runs on
    /// every search, not once per term: an item for an already-catalogued title can be removed
    /// later by core's channel refresh (titles with no source have no persistent parent until
    /// the "Not yet available" folder is on), and re-importing would skip it as known.
    /// </summary>
    private async Task<SearchImportResult> EnsureAfterAsync(Task<SearchImportResult> import)
    {
        var result = await import.ConfigureAwait(false);
        foreach (var id in result.MovieIds)
        {
            await EnsureItemAsync(ChannelIds.Movies, ChannelIds.MoviesName, ChannelItemId.ForMovie(id).Encode(), typeof(MediaBrowser.Controller.Entities.Movies.Movie)).ConfigureAwait(false);
        }

        foreach (var id in result.SeriesIds)
        {
            await EnsureItemAsync(ChannelIds.Shows, ChannelIds.ShowsName, ChannelItemId.ForSeries(id).Encode(), typeof(MediaBrowser.Controller.Entities.TV.Series)).ConfigureAwait(false);
        }

        return result;
    }

    private async Task EnsureItemAsync(Guid channelId, string channelName, string externalId, Type itemType)
    {
        if (_library is not null
            && _library.GetItemById(_library.GetNewItemId(externalId + channelName + "16", itemType)) is not null)
        {
            return;
        }

        // Concurrent search requests (jellyfin-web fires several per search) share one creation.
        var creation = _creating.GetOrAdd(externalId, _ => CreateItemAsync(channelId, externalId, CancellationToken.None));
        try
        {
            await creation.ConfigureAwait(false);
        }
        finally
        {
            _creating.TryRemove(new KeyValuePair<string, Task>(externalId, creation));
        }
    }

    private Task<SearchImportResult> RunAsync(string term)
        => Task.Run(() => ImportTermAsync(term, CancellationToken.None));

    /// <summary>Performs one term's import (test seam; no dedupe/TTL).</summary>
    internal async Task<SearchImportResult> ImportTermAsync(string term, CancellationToken ct)
    {
        var cfg = _config();
        var max = Math.Clamp(cfg.SearchImportMaxResultsPerType, 1, 20);
        var language = string.IsNullOrWhiteSpace(cfg.DiscoveryLanguage) ? null : cfg.DiscoveryLanguage;

        var moviesTask = _tmdb.SearchMoviesAsync(term, null, language, ct);
        var seriesTask = _tmdb.SearchSeriesAsync(term, null, language, ct);
        IReadOnlyList<TmdbSearchHit> movieHits;
        IReadOnlyList<TmdbSearchHit> seriesHits;
        try
        {
            movieHits = await moviesTask.ConfigureAwait(false);
            seriesHits = await seriesTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Search import: TMDB search failed for {Term}", term);
            throw;
        }

        var (newMovies, knownMovies) = await ImportHitsAsync(movieHits.Take(max).ToList(), "movie", ct).ConfigureAwait(false);
        var (newSeries, knownSeries) = await ImportHitsAsync(seriesHits.Take(max).ToList(), "series", ct).ConfigureAwait(false);

        if (newMovies.Count > 0)
        {
            _state.BumpDataVersion(ChannelStateProvider.KindMovies);
        }

        if (newSeries.Count > 0)
        {
            _state.BumpDataVersion(ChannelStateProvider.KindShows);
        }

        // Jellyfin items are created by EnsureAfterAsync (for new and already-known hits alike).
        var result = new SearchImportResult(term, newMovies.Count + newSeries.Count, knownMovies + knownSeries)
        {
            MovieIds = movieHits.Take(max).Select(h => h.Id).Distinct().ToList(),
            SeriesIds = seriesHits.Take(max).Select(h => h.Id).Distinct().ToList(),
        };
        if (result.Imported > 0)
        {
            _logger.LogInformation(
                "Search import for {Term}: imported {Movies} movies + {Series} series ({Known} already catalogued)",
                term,
                newMovies.Count,
                newSeries.Count,
                result.AlreadyKnown);
        }

        return result;
    }

    private async Task<(List<int> Imported, int Known)> ImportHitsAsync(List<TmdbSearchHit> hits, string type, CancellationToken ct)
    {
        if (hits.Count == 0)
        {
            return (new List<int>(), 0);
        }

        var ids = hits.Select(h => h.Id).Distinct().ToList();
        var existing = await _db.GetTmdbMetadataBatchAsync(ids, type, ct).ConfigureAwait(false);
        var rows = new List<TmdbMetadataRow>();
        var imported = new List<int>();
        foreach (var hit in hits)
        {
            if (existing.ContainsKey(hit.Id) || imported.Contains(hit.Id))
            {
                continue;
            }

            var row = TmdbHitMapper.MapSearchHitToMetadata(hit, type);
            if (string.IsNullOrWhiteSpace(row.Title))
            {
                continue;
            }

            rows.Add(row);
            imported.Add(hit.Id);
        }

        if (rows.Count > 0)
        {
            await _db.UpsertCatalogueHitsAsync(rows, SourceUserSearch, _now(), ct).ConfigureAwait(false);
        }

        return (imported, existing.Count);
    }

    private async Task CreateItemAsync(Guid channelId, string externalId, CancellationToken ct)
    {
        try
        {
            await _refresh.RefreshChannelItemAsync(
                channelId,
                externalId,
                new ChannelItemRefreshOptions { ForceUpdate = true, ForceProbe = false, InvalidateMediaInfoCache = false },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The catalogue row is written; the periodic search sync creates the item later.
            _logger.LogWarning(ex, "Search import: could not create Jellyfin item {ExternalId}", externalId);
        }
    }
}
