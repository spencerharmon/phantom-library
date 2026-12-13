using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Clients.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Library;

/// <summary>A playable YouTube trailer for an item.</summary>
public sealed record TrailerInfo(string YouTubeKey, string? Name, string? Language);

/// <summary>
/// Resolves a movie / series / season (phantom channel item or materialised
/// library item) to its best TMDB YouTube trailer. Looked up on demand when a
/// details page opens — never during browse — and cached in-process so repeat
/// views cost no TMDB call.
/// </summary>
public sealed class TrailerService
{
    internal static readonly TimeSpan HitTtl = TimeSpan.FromHours(24);
    internal static readonly TimeSpan MissTtl = TimeSpan.FromHours(6);
    internal static readonly TimeSpan ErrorTtl = TimeSpan.FromMinutes(5);
    private const int MaxCacheEntries = 20_000;
    private const int MaxEmbedChecks = 5;

    private readonly ILibraryManager _libraryManager;
    private readonly ITmdbClient _tmdb;
    private readonly ILogger<TrailerService> _logger;
    private readonly Func<string?> _language;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string, CancellationToken, Task<bool>> _embeddable;
    private readonly ConcurrentDictionary<string, (TrailerInfo? Trailer, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="TrailerService"/> class.</summary>
    public TrailerService(ILibraryManager libraryManager, ITmdbClient tmdb, YouTubeEmbedChecker embedChecker, ILogger<TrailerService> logger)
        : this(
            libraryManager,
            tmdb,
            logger,
            () => Plugin.Instance?.Configuration?.DiscoveryLanguage,
            () => DateTimeOffset.UtcNow,
            (embedChecker ?? throw new ArgumentNullException(nameof(embedChecker))).IsEmbeddableAsync)
    {
    }

    internal TrailerService(
        ILibraryManager libraryManager,
        ITmdbClient tmdb,
        ILogger<TrailerService> logger,
        Func<string?> language,
        Func<DateTimeOffset> now,
        Func<string, CancellationToken, Task<bool>>? embeddable = null)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _tmdb = tmdb ?? throw new ArgumentNullException(nameof(tmdb));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _language = language;
        _now = now;
        _embeddable = embeddable ?? ((_, _) => Task.FromResult(true));
    }

    /// <summary>Returns the item's trailer, or null when it has none / is not a movie, series or season.</summary>
    public async Task<TrailerInfo?> GetForItemAsync(Guid itemId, CancellationToken ct)
    {
        var target = ResolveTarget(_libraryManager.GetItemById(itemId));
        if (target is null)
        {
            return null;
        }

        var (isSeries, tmdbId) = target.Value;
        var language = _language();
        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{(isSeries ? "tv" : "movie")}:{tmdbId}:{language}");
        var now = _now();
        if (_cache.TryGetValue(cacheKey, out var hit) && hit.Expires > now)
        {
            return hit.Trailer;
        }

        TrailerInfo? trailer;
        TimeSpan ttl;
        try
        {
            var videos = await _tmdb.GetVideosAsync(isSeries, tmdbId, string.IsNullOrWhiteSpace(language) ? null : language, ct)
                .ConfigureAwait(false);
            trailer = null;
            foreach (var candidate in Rank(videos, language).Take(MaxEmbedChecks))
            {
                if (await _embeddable(candidate.YouTubeKey, ct).ConfigureAwait(false))
                {
                    trailer = candidate;
                    break;
                }
            }

            ttl = trailer is null ? MissTtl : HitTtl;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Trailer lookup failed for {Kind} tmdb={TmdbId}", isSeries ? "tv" : "movie", tmdbId);
            trailer = null;
            ttl = ErrorTtl;
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            foreach (var kv in _cache.Where(kv => kv.Value.Expires <= now).ToList())
            {
                _cache.TryRemove(kv.Key, out _);
            }

            if (_cache.Count >= MaxCacheEntries)
            {
                _cache.Clear();
            }
        }

        _cache[cacheKey] = (trailer, now + ttl);
        return trailer;
    }

    /// <summary>Maps an item to the TMDB (isSeries, id) whose trailer it shows.</summary>
    internal static (bool IsSeries, int TmdbId)? ResolveTarget(BaseItem? item)
    {
        if (item is null)
        {
            return null;
        }

        if (ChannelIds.IsPhantom(item.ChannelId) && ChannelItemId.TryParse(item.ExternalId, out var parsed) && parsed.TmdbId is int channelTmdb)
        {
            return parsed.Kind switch
            {
                ChannelItemId.KindMovie => (false, channelTmdb),
                ChannelItemId.KindSeries or ChannelItemId.KindSeason => (true, channelTmdb),
                _ => null,
            };
        }

        return item switch
        {
            Movie movie => TmdbOf(movie) is int m ? (false, m) : null,
            Series series => TmdbOf(series) is int s ? (true, s) : null,
            Season season when season.Series is not null => TmdbOf(season.Series) is int ss ? (true, ss) : null,
            _ => null,
        };
    }

    /// <summary>
    /// Best YouTube trailer: official trailers in the configured language, then
    /// English, then any language; falls back to teasers only when no trailer exists.
    /// </summary>
    internal static TrailerInfo? Pick(IReadOnlyList<TmdbVideo> videos, string? language)
    {
        var ranked = Rank(videos, language);
        return ranked.Count > 0 ? ranked[0] : null;
    }

    /// <summary>All playable candidates, best first (see <see cref="Pick"/>).</summary>
    internal static IReadOnlyList<TrailerInfo> Rank(IReadOnlyList<TmdbVideo> videos, string? language)
    {
        var lang = string.IsNullOrWhiteSpace(language) ? "en" : language.Split('-')[0];
        int LangRank(TmdbVideo v)
            => string.Equals(v.Language, lang, StringComparison.OrdinalIgnoreCase) ? 0
                : string.Equals(v.Language, "en", StringComparison.OrdinalIgnoreCase) ? 1
                : 2;

        var ranked = videos
            .Where(v => string.Equals(v.Site, "YouTube", StringComparison.OrdinalIgnoreCase))
            .Where(v => IsValidYouTubeKey(v.Key))
            .Select(v => (Video: v, TypeRank: string.Equals(v.Type, "Trailer", StringComparison.OrdinalIgnoreCase) ? 0
                : string.Equals(v.Type, "Teaser", StringComparison.OrdinalIgnoreCase) ? 1
                : -1))
            .Where(x => x.TypeRank >= 0)
            .OrderBy(x => x.TypeRank)
            .ThenBy(x => LangRank(x.Video))
            .ThenBy(x => x.Video.Official ? 0 : 1)
            .ThenByDescending(x => x.Video.Size ?? 0)
            .ThenByDescending(x => x.Video.PublishedAt, StringComparer.Ordinal)
            .Select(x => new TrailerInfo(x.Video.Key, x.Video.Name, x.Video.Language))
            .ToList();
        return ranked;
    }

    private static bool IsValidYouTubeKey(string key)
        => key.Length is > 0 and <= 32 && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    private static int? TmdbOf(BaseItem item)
        => int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
}
