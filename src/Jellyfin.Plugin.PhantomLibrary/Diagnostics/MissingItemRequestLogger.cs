using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Diagnostics;

/// <summary>
/// Logs item/playback API requests that end in 404 — the user-visible failure of opening or
/// playing an item that no longer exists. When the id is a Phantom item Jellyfin removed
/// recently (<see cref="PhantomRemovalLedger"/>) it is an ERROR naming the item and how long ago
/// it was removed; otherwise a WARNING. Both are counted in <c>phantom_missing_item_requests_total</c>.
/// Only inspects requests whose response is already 404, so the hot path costs one status check.
/// </summary>
public sealed partial class MissingItemRequestLogger
{
    private readonly RequestDelegate _next;
    private readonly PhantomRemovalLedger _ledger;
    private readonly ILogger<MissingItemRequestLogger> _logger;

    public MissingItemRequestLogger(RequestDelegate next, PhantomRemovalLedger ledger, ILogger<MissingItemRequestLogger> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _next(context).ConfigureAwait(false);
        if (context.Response.StatusCode == StatusCodes.Status404NotFound)
        {
            Inspect(context.Request.Method, context.Request.Path.Value);
        }
    }

    /// <summary>Classify and log one 404 request path (test seam).</summary>
    internal (string Route, string Cause)? Inspect(string method, string? path)
    {
        if (string.IsNullOrEmpty(path) || !TryParse(path, out var route, out var id))
        {
            return null;
        }

        if (_ledger.TryGet(id, out var removed))
        {
            PhantomRemovalLedger.RecordMissingRequest(route, "removed_phantom");
            _logger.LogError(
                "Request for a Phantom item Jellyfin removed {Ago} ago: {Type} \"{Name}\" ({Id}) — {Method} {Path} returned 404 (detail page / playback failed for the user)",
                DateTimeOffset.UtcNow - removed.RemovedAt,
                removed.Type,
                removed.Name,
                id,
                method,
                path);
            return (route, "removed_phantom");
        }

        PhantomRemovalLedger.RecordMissingRequest(route, "unknown");
        _logger.LogWarning("Item request returned 404 for unknown item {Id} — {Method} {Path}", id, method, path);
        return (route, "unknown");
    }

    internal static bool TryParse(string path, out string route, out Guid id)
    {
        var m = ItemRoute().Match(path);
        if (m.Success && Guid.TryParse(m.Groups["id"].Value, out id))
        {
            route = m.Groups["route"].Value.ToUpperInvariant() switch
            {
                "VIDEOS" => "video_stream",
                "AUDIO" => "audio_stream",
                "SHOWS" => "shows",
                _ => path.Contains("/PlaybackInfo", StringComparison.OrdinalIgnoreCase) ? "playback_info" : "item",
            };
            return true;
        }

        route = string.Empty;
        id = Guid.Empty;
        return false;
    }

    [GeneratedRegex(@"^/(?:Users/[^/]+/)?(?<route>Items|Videos|Audio|Shows)/(?<id>[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemRoute();
}

/// <summary>Adds <see cref="MissingItemRequestLogger"/> at the front of Jellyfin's pipeline.</summary>
public sealed class MissingItemRequestLoggerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<MissingItemRequestLogger>();
            next(app);
        };
}
