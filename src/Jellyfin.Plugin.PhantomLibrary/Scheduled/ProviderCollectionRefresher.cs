using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

/// <summary>
/// Rebuilds streaming-service / TV-network membership (<see cref="ProviderCollectionStore"/>)
/// from TMDB discover, and writes every title it sees into the append-only catalogue
/// (<see cref="ProviderCollections.SourceProviderCollection"/>) so collection titles become
/// normal phantom items: availability-probed, searchable, and shown on shelves once playable.
/// Runs shortly after startup and then every <c>ProviderCollectionsRefreshHours</c>.
/// </summary>
public sealed class ProviderCollectionRefresher : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan PageDelay = TimeSpan.FromMilliseconds(120);

    private readonly ITmdbClient _tmdb;
    private readonly PhantomDb _db;
    private readonly ProviderCollectionStore _store;
    private readonly ILogger<ProviderCollectionRefresher> _logger;
    private readonly Func<PluginConfiguration> _config;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _pageDelay;

    /// <summary>Initializes a new instance of the <see cref="ProviderCollectionRefresher"/> class.</summary>
    public ProviderCollectionRefresher(ITmdbClient tmdb, PhantomDb db, ProviderCollectionStore store, ILogger<ProviderCollectionRefresher> logger)
        : this(tmdb, db, store, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration(), StartupDelay, PageDelay)
    {
    }

    internal ProviderCollectionRefresher(
        ITmdbClient tmdb,
        PhantomDb db,
        ProviderCollectionStore store,
        ILogger<ProviderCollectionRefresher> logger,
        Func<PluginConfiguration> config,
        TimeSpan startupDelay,
        TimeSpan pageDelay)
    {
        _tmdb = tmdb ?? throw new ArgumentNullException(nameof(tmdb));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _startupDelay = startupDelay;
        _pageDelay = pageDelay;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var cfg = _config();
                if (cfg.ProviderCollectionsEnabled)
                {
                    await RefreshAllAsync(stoppingToken).ConfigureAwait(false);
                }

                var hours = Math.Max(1, cfg.ProviderCollectionsRefreshHours);
                await Task.Delay(TimeSpan.FromHours(hours), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Refreshes every configured collection (test seam).</summary>
    internal async Task RefreshAllAsync(CancellationToken ct)
    {
        var cfg = _config();
        var definitions = ProviderCollections.Parse(cfg.ProviderCollectionsSpec);
        _store.RetainOnly(definitions.Select(d => d.Key));
        foreach (var def in definitions)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await RefreshOneAsync(def, cfg, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep the previous snapshot; one failing service must not blank the others.
                _logger.LogWarning(ex, "Collection refresh failed for {Name} ({Kind} {Id})", def.Name, def.Kind, def.TmdbId);
            }
        }
    }

    private async Task RefreshOneAsync(ProviderCollectionDefinition def, PluginConfiguration cfg, CancellationToken ct)
    {
        var maxPages = Math.Clamp(cfg.ProviderCollectionsMaxPages, 1, 500);
        var language = string.IsNullOrWhiteSpace(cfg.DiscoveryLanguage) ? null : cfg.DiscoveryLanguage;
        var region = string.IsNullOrWhiteSpace(cfg.ProviderCollectionsRegion) ? "US" : cfg.ProviderCollectionsRegion;

        var movies = def.HasMovies
            ? await ReadAllAsync(def, isSeries: false, region, language, maxPages, ct).ConfigureAwait(false)
            : Array.Empty<int>();
        var series = await ReadAllAsync(def, isSeries: true, region, language, maxPages, ct).ConfigureAwait(false);

        _store.Set(new ProviderCollectionSnapshot(def, movies, series, DateTimeOffset.UtcNow));
        _logger.LogInformation(
            "Collection {Name} ({Kind} {Id}, {Region}): {Movies} movies, {Series} series",
            def.Name,
            def.Kind,
            def.TmdbId,
            region,
            movies.Count,
            series.Count);
    }

    private async Task<IReadOnlyList<int>> ReadAllAsync(
        ProviderCollectionDefinition def,
        bool isSeries,
        string region,
        string? language,
        int maxPages,
        CancellationToken ct)
    {
        var type = isSeries ? "series" : "movie";
        var ids = new List<int>();
        var seen = new HashSet<int>();
        var totalPages = 1;
        for (var page = 1; page <= Math.Min(totalPages, maxPages); page++)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _tmdb.DiscoverCollectionPageAsync(isSeries, def.Kind, def.TmdbId, region, page, language, ct).ConfigureAwait(false);
            totalPages = result.TotalPages;
            var rows = new List<TmdbMetadataRow>(result.Hits.Count);
            foreach (var hit in result.Hits)
            {
                if (!seen.Add(hit.Id))
                {
                    continue;
                }

                ids.Add(hit.Id);
                var row = TmdbHitMapper.MapSearchHitToMetadata(hit, type);
                if (!string.IsNullOrWhiteSpace(row.Title))
                {
                    rows.Add(row);
                }
            }

            if (rows.Count > 0)
            {
                await _db.UpsertCatalogueHitsAsync(rows, ProviderCollections.SourceProviderCollection, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            }

            if (result.Hits.Count == 0)
            {
                break;
            }

            if (_pageDelay > TimeSpan.Zero)
            {
                await Task.Delay(_pageDelay, ct).ConfigureAwait(false);
            }
        }

        return ids;
    }
}
