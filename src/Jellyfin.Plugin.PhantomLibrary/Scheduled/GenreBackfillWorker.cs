using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

/// <summary>
/// Fills genres for catalogued titles that have none (series especially: list-hit writes
/// dropped TMDB genre ids until 0.5.7.90, so only ~0.1% of series had genres and TV genre
/// shelves were nearly empty). Most of the backlog is filled by ordinary re-upserts now that
/// list hits carry genres; this worker fetches details for the remainder, most relevant
/// first, at a gentle rate. Only ever writes into an empty genres column.
/// </summary>
public sealed class GenreBackfillWorker : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan PerLookup = TimeSpan.FromMilliseconds(250);
    private const int BatchSize = 500;

    private readonly ITmdbClient _tmdb;
    private readonly PhantomDb _db;
    private readonly ILogger<GenreBackfillWorker> _logger;
    private readonly Func<PluginConfiguration> _config;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _perLookup;
    private readonly System.Collections.Generic.HashSet<(string Type, int Id)> _noGenres = new();

    /// <summary>Initializes a new instance of the <see cref="GenreBackfillWorker"/> class.</summary>
    public GenreBackfillWorker(ITmdbClient tmdb, PhantomDb db, ILogger<GenreBackfillWorker> logger)
        : this(tmdb, db, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration(), StartupDelay, PerLookup)
    {
    }

    internal GenreBackfillWorker(
        ITmdbClient tmdb,
        PhantomDb db,
        ILogger<GenreBackfillWorker> logger,
        Func<PluginConfiguration> config,
        TimeSpan startupDelay,
        TimeSpan perLookup)
    {
        _tmdb = tmdb ?? throw new ArgumentNullException(nameof(tmdb));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _startupDelay = startupDelay;
        _perLookup = perLookup;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var filled = await RunBatchAsync("series", stoppingToken).ConfigureAwait(false)
                    + await RunBatchAsync("movie", stoppingToken).ConfigureAwait(false);

                // Keep going while there is backlog; otherwise check again later.
                await Task.Delay(filled > 0 ? TimeSpan.FromSeconds(5) : IdleInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Fills one batch of <paramref name="type"/> titles; returns how many got genres (test seam).</summary>
    internal async Task<int> RunBatchAsync(string type, CancellationToken ct)
    {
        // Titles TMDB has no genres for stay "missing"; skip past them instead of re-reading them.
        var listed = await _db.ListTmdbIdsMissingGenresAsync(type, BatchSize + _noGenres.Count, ct).ConfigureAwait(false);
        var ids = new System.Collections.Generic.List<int>(BatchSize);
        foreach (var candidate in listed)
        {
            if (!_noGenres.Contains((type, candidate)) && ids.Count < BatchSize)
            {
                ids.Add(candidate);
            }
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        var language = string.IsNullOrWhiteSpace(_config().DiscoveryLanguage) ? null : _config().DiscoveryLanguage;
        var filled = 0;
        var looked = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            string[]? genres;
            try
            {
                genres = type == "series"
                    ? (await _tmdb.GetSeriesAsync(id, language, ct).ConfigureAwait(false))?.Genres
                    : (await _tmdb.GetMovieAsync(id, language, ct).ConfigureAwait(false))?.Genres;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Genre backfill lookup failed for {Type} {Id}", type, id);
                genres = null;
            }

            looked++;
            if (genres is { Length: > 0 })
            {
                if (await _db.SetGenresIfMissingAsync(id, type, genres, ct).ConfigureAwait(false))
                {
                    filled++;
                }
            }
            else
            {
                _noGenres.Add((type, id));
            }

            if (_perLookup > TimeSpan.Zero)
            {
                await Task.Delay(_perLookup, ct).ConfigureAwait(false);
            }
        }

        _logger.LogInformation("Genre backfill: {Type} looked up {Looked}, filled {Filled}", type, looked, filled);
        return filled;
    }
}
