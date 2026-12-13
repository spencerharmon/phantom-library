using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Library;

/// <summary>
/// Asks YouTube's oEmbed endpoint whether a video can be played in an embedded player.
/// 401 = the owner disabled embedding, 403/404 = private or removed; any of those makes
/// jellyfin-web's YouTube player fail with a playback error, so such trailers are skipped.
/// When YouTube cannot be reached the video is assumed playable (never hide trailers
/// because of our own connectivity). Results are cached in-process.
/// </summary>
public class YouTubeEmbedChecker
{
    internal static readonly TimeSpan KnownTtl = TimeSpan.FromHours(24);
    internal static readonly TimeSpan UnknownTtl = TimeSpan.FromMinutes(10);
    private const int MaxCacheEntries = 50_000;

    private readonly HttpClient _http;
    private readonly ILogger<YouTubeEmbedChecker> _logger;
    private readonly ConcurrentDictionary<string, (bool Embeddable, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="YouTubeEmbedChecker"/> class.</summary>
    public YouTubeEmbedChecker(HttpClient http, ILogger<YouTubeEmbedChecker> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Whether the YouTube video <paramref name="key"/> can be embedded.</summary>
    public async Task<bool> IsEmbeddableAsync(string key, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var hit) && hit.Expires > now)
        {
            return hit.Embeddable;
        }

        bool embeddable;
        TimeSpan ttl;
        try
        {
            var url = "https://www.youtube.com/oembed?format=json&url="
                + Uri.EscapeDataString("https://www.youtube.com/watch?v=" + key);
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            switch (resp.StatusCode)
            {
                case HttpStatusCode.OK:
                    embeddable = true;
                    ttl = KnownTtl;
                    break;
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.Forbidden:
                case HttpStatusCode.NotFound:
                    embeddable = false;
                    ttl = KnownTtl;
                    break;
                default:
                    embeddable = true;
                    ttl = UnknownTtl;
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "YouTube oEmbed check failed for {Key}; assuming embeddable", key);
            embeddable = true;
            ttl = UnknownTtl;
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        _cache[key] = (embeddable, now + ttl);
        return embeddable;
    }
}
