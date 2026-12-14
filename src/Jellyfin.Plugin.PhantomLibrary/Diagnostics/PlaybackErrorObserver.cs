using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Diagnostics;

/// <summary>
/// Counts and logs playback requests (stream, PlaybackInfo, live-stream open, HLS) that end in an
/// error status — what a native client (Jellyfin for Android, Xbox) experiences as "failed to play"
/// without running any plugin JavaScript. Sits at the front of the pipeline, outside Jellyfin's
/// ExceptionMiddleware, so it sees the final status (e.g. the 400 Jellyfin returns for
/// <c>ArgumentNullException: mediaSource</c>). Client-aborted requests (499-style cancellations)
/// are ignored. Cost on the hot path: one status check.
/// </summary>
public sealed class PlaybackErrorObserver
{
    private readonly RequestDelegate _next;
    private readonly ILogger<PlaybackErrorObserver> _logger;

    public PlaybackErrorObserver(RequestDelegate next, ILogger<PlaybackErrorObserver> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _next(context).ConfigureAwait(false);
        var status = context.Response.StatusCode;
        if (status < 400 || context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        Observe(context, status);
    }

    /// <summary>Classify, count and log one error response (test seam). Returns the route, or null when not a playback route.</summary>
    internal string? Observe(HttpContext context, int status)
    {
        var path = context.Request.Path.Value;
        var route = ClientErrorMetrics.PlaybackRoute(path);
        if (route is null)
        {
            return null;
        }

        var (client, device) = ClientOf(context);
        var label = ClientErrorMetrics.NormaliseClient(client);
        ClientErrorMetrics.Record(ClientErrorMetrics.SourceServerObserved, label, "http_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture), route);
        _logger.LogWarning(
            "ClientError server_observed: {Route} returned {Status} to {Client} ({Device}) user {UserId} — {Method} {Path}{Query}",
            route,
            status,
            client ?? "unknown",
            device ?? "unknown",
            context.User?.FindFirst("Jellyfin-UserId")?.Value ?? "anonymous",
            context.Request.Method,
            path,
            RedactQuery(context.Request.QueryString.Value));
        return route;
    }

    /// <summary>Client/device from Jellyfin's auth claims, else the authorization headers.</summary>
    internal static (string? Client, string? Device) ClientOf(HttpContext context)
    {
        var user = context.User;
        var client = user?.FindFirst("Jellyfin-Client")?.Value;
        var device = user?.FindFirst("Jellyfin-Device")?.Value;
        if (!string.IsNullOrEmpty(client))
        {
            return (client, device);
        }

        var header = context.Request.Headers.Authorization.FirstOrDefault()
            ?? context.Request.Headers["X-Emby-Authorization"].FirstOrDefault();
        return ClientErrorMetrics.ParseAuthorization(header);
    }

    /// <summary>Drops credentials (api_key / ApiKey / token) from a logged query string.</summary>
    internal static string RedactQuery(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        return System.Text.RegularExpressions.Regex.Replace(
            query,
            "(?i)([?&](?:api_key|apikey|token|x-emby-token|accesstoken)=)[^&]*",
            "$1REDACTED");
    }
}

/// <summary>Adds <see cref="PlaybackErrorObserver"/> at the front of Jellyfin's pipeline.</summary>
public sealed class PlaybackErrorObserverStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<PlaybackErrorObserver>();
            next(app);
        };
}
