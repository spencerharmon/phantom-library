using System;
using System.Collections.Concurrent;
using System.Linq;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Api;

/// <summary>One client-side error report.</summary>
public sealed class ClientErrorReport
{
    /// <summary>js_error | unhandled_rejection | media_error | playback_error | other.</summary>
    public string? Kind { get; set; }

    /// <summary>Error message.</summary>
    public string? Message { get; set; }

    /// <summary>Stack trace or source location.</summary>
    public string? Stack { get; set; }

    /// <summary>Client route (location.hash) when it happened.</summary>
    public string? Url { get; set; }

    /// <summary>Item being played, if any.</summary>
    public string? ItemId { get; set; }

    /// <summary>Media source being played, if any.</summary>
    public string? MediaSourceId { get; set; }

    /// <summary>Video element MediaError code (1–4), for media_error.</summary>
    public int? MediaErrorCode { get; set; }

    /// <summary>Client user agent.</summary>
    public string? UserAgent { get; set; }
}

/// <summary>
/// <c>POST /Plugins/PhantomLibrary/ClientErrors</c>: web clients (jellyfin-web, the Xbox UWP WebView)
/// report JS / media errors here. Counted in <c>phantom_client_errors_total{source="client_report"}</c>
/// and logged as WARNING <c>ClientError client_report</c> for log-based investigation. Rate-limited per
/// device; field lengths are capped.
/// </summary>
[ApiController]
[Route("Plugins/PhantomLibrary")]
[Authorize]
public sealed class PhantomLibraryClientErrorsController : ControllerBase
{
    private const int MaxPerMinute = 30;
    private static readonly ConcurrentDictionary<string, (long Minute, int Count)> Budget = new(StringComparer.Ordinal);
    private readonly ILogger<PhantomLibraryClientErrorsController> _logger;

    /// <summary>Initializes a new instance of the <see cref="PhantomLibraryClientErrorsController"/> class.</summary>
    public PhantomLibraryClientErrorsController(ILogger<PhantomLibraryClientErrorsController> logger)
        => _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>Records one client-side error.</summary>
    /// <param name="report">The error.</param>
    /// <returns>204, or 429 when the device exceeded its budget.</returns>
    [HttpPost("ClientErrors")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public ActionResult Report([FromBody] ClientErrorReport report)
    {
        if (report is null)
        {
            return BadRequest();
        }

        var (client, device) = PlaybackErrorObserver.ClientOf(HttpContext);
        var deviceId = User?.FindFirst("Jellyfin-DeviceId")?.Value ?? device ?? "unknown";
        if (!TakeBudget(deviceId, DateTimeOffset.UtcNow))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var kind = report.Kind is not null && ClientErrorMetrics.ReportKinds.Contains(report.Kind) ? report.Kind : "other";
        // The Xbox app's WebView may identify as plain jellyfin-web; its user agent says Xbox.
        var label = ClientErrorMetrics.NormaliseClient(client);
        if ((label == "web" || label == "unknown" || label == "other")
            && (report.UserAgent ?? string.Empty).Contains("Xbox", StringComparison.OrdinalIgnoreCase))
        {
            label = "xbox";
        }

        ClientErrorMetrics.Record(ClientErrorMetrics.SourceClientReport, label, kind, RouteOf(report.Url));
        _logger.LogWarning(
            "ClientError client_report: {Kind} on {Client} ({Device}) user {UserId} at {Url}: {Message} | item {ItemId} source {MediaSourceId} mediaError {MediaErrorCode} | ua {UserAgent} | {Stack}",
            kind,
            client ?? "unknown",
            device ?? "unknown",
            User?.FindFirst("Jellyfin-UserId")?.Value ?? "unknown",
            Cap(report.Url, 300),
            Cap(report.Message, 1000),
            Cap(report.ItemId, 64),
            Cap(report.MediaSourceId, 64),
            report.MediaErrorCode,
            Cap(report.UserAgent, 300),
            Cap(report.Stack, 4000));
        return NoContent();
    }

    /// <summary>Bounded route label from a client location hash (video | details | home | search | other).</summary>
    internal static string RouteOf(string? url)
    {
        var u = url ?? string.Empty;
        return u.Contains("/video", StringComparison.OrdinalIgnoreCase) ? "video"
            : u.Contains("details", StringComparison.OrdinalIgnoreCase) ? "details"
            : u.Contains("search", StringComparison.OrdinalIgnoreCase) ? "search"
            : u.Contains("home", StringComparison.OrdinalIgnoreCase) ? "home"
            : "other";
    }

    internal static bool TakeBudget(string deviceId, DateTimeOffset now)
    {
        var minute = now.ToUnixTimeSeconds() / 60;
        if (Budget.Count > 5000)
        {
            Budget.Clear();
        }

        var next = Budget.AddOrUpdate(deviceId, _ => (minute, 1), (_, cur) => cur.Minute == minute ? (minute, cur.Count + 1) : (minute, 1));
        return next.Count <= MaxPerMinute;
    }

    private static string? Cap(string? value, int max)
        => value is null ? null : value.Length <= max ? value : value[..max] + "…";
}
