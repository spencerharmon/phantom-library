using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Prometheus;

namespace Jellyfin.Plugin.PhantomLibrary.Diagnostics;

/// <summary>
/// Client-visible errors, from two sources:
/// <list type="bullet">
///   <item><c>client_report</c> — errors a web client (jellyfin-web, the Xbox UWP WebView) posts to
///   <c>POST /Plugins/PhantomLibrary/ClientErrors</c> (JS errors, unhandled rejections, video
///   element media errors).</item>
///   <item><c>server_observed</c> — playback requests (stream, PlaybackInfo, live-stream open, HLS)
///   that returned an error status to a client. Covers native players (Jellyfin for Android,
///   ExoPlayer, Xbox native) that run no plugin JavaScript.</item>
/// </list>
/// Dual-emitted like <c>phantom_playback_outcome_total</c>: OTLP (<see cref="PhantomFlowMetrics.MeterName"/>)
/// and the prometheus-net scrape. Labels are bounded: client is normalised to a fixed set and kind/route
/// come from allowlists. Every event is also logged as a WARNING with the stable prefix
/// <c>ClientError</c> so log-based investigation picks it up with full detail.
/// </summary>
public static partial class ClientErrorMetrics
{
    /// <summary>Source: reported by the client itself.</summary>
    public const string SourceClientReport = "client_report";

    /// <summary>Source: an error response the server sent to a client's playback request.</summary>
    public const string SourceServerObserved = "server_observed";

    /// <summary>Kinds a client may report; anything else is recorded as <c>other</c>.</summary>
    public static readonly IReadOnlySet<string> ReportKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "js_error", "unhandled_rejection", "media_error", "playback_error", "other",
    };

    private static readonly Counter<long> Errors = new Meter(PhantomFlowMetrics.MeterName, "1.0.0").CreateCounter<long>(
        "phantom_client_errors_total",
        unit: "{error}",
        description: "Client-visible errors by source (client_report|server_observed), client, kind and route.");

    private static readonly Prometheus.Counter ErrorsPrometheus = Metrics.CreateCounter(
        "phantom_client_errors_total",
        "Client-visible errors by source (client_report|server_observed), client, kind and route.",
        new CounterConfiguration { LabelNames = new[] { "source", "client", "kind", "route" } });

    /// <summary>Records one client error.</summary>
    public static void Record(string source, string client, string kind, string route)
    {
        Errors.Add(
            1,
            new KeyValuePair<string, object?>("source", source),
            new KeyValuePair<string, object?>("client", client),
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("route", route));
        ErrorsPrometheus.WithLabels(source, client, kind, route).Inc();
    }

    /// <summary>
    /// Maps a Jellyfin client name (the <c>Client="…"</c> of the authorization header) to a bounded
    /// label: android, android_tv, web, xbox, ios, roku, kodi, swiftfin, findroid, mpv, other.
    /// </summary>
    public static string NormaliseClient(string? client)
    {
        var c = client ?? string.Empty;
        if (c.Length == 0)
        {
            return "unknown";
        }

        if (c.Contains("android tv", StringComparison.OrdinalIgnoreCase) || c.Contains("androidtv", StringComparison.OrdinalIgnoreCase))
        {
            return "android_tv";
        }

        if (c.Contains("findroid", StringComparison.OrdinalIgnoreCase))
        {
            return "findroid";
        }

        if (c.Contains("android", StringComparison.OrdinalIgnoreCase))
        {
            return "android";
        }

        if (c.Contains("xbox", StringComparison.OrdinalIgnoreCase) || c.Contains("uwp", StringComparison.OrdinalIgnoreCase))
        {
            return "xbox";
        }

        if (c.Contains("swiftfin", StringComparison.OrdinalIgnoreCase))
        {
            return "swiftfin";
        }

        if (c.Contains("ios", StringComparison.OrdinalIgnoreCase) || c.Contains("iphone", StringComparison.OrdinalIgnoreCase))
        {
            return "ios";
        }

        if (c.Contains("roku", StringComparison.OrdinalIgnoreCase))
        {
            return "roku";
        }

        if (c.Contains("kodi", StringComparison.OrdinalIgnoreCase))
        {
            return "kodi";
        }

        if (c.Contains("mpv", StringComparison.OrdinalIgnoreCase))
        {
            return "mpv";
        }

        if (c.Contains("web", StringComparison.OrdinalIgnoreCase))
        {
            return "web";
        }

        return "other";
    }

    /// <summary>
    /// Classifies a request path as a playback route, or null when it is not one. Routes:
    /// video_stream, audio_stream, playback_info, live_stream_open, hls.
    /// </summary>
    public static string? PlaybackRoute(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        if (LiveStreamOpen().IsMatch(path))
        {
            return "live_stream_open";
        }

        if (PlaybackInfo().IsMatch(path))
        {
            return "playback_info";
        }

        var m = Stream().Match(path);
        if (!m.Success)
        {
            return null;
        }

        var tail = m.Groups["tail"].Value;
        if (tail.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || tail.StartsWith("hls", StringComparison.OrdinalIgnoreCase))
        {
            return "hls";
        }

        return m.Groups["kind"].Value.Equals("Audio", StringComparison.OrdinalIgnoreCase) ? "audio_stream" : "video_stream";
    }

    /// <summary>Extracts the <c>Client="…"</c> and <c>Device="…"</c> values from a Jellyfin authorization header.</summary>
    public static (string? Client, string? Device) ParseAuthorization(string? header)
    {
        if (string.IsNullOrEmpty(header))
        {
            return (null, null);
        }

        string? Get(string key)
        {
            var m = Regex.Match(header, key + "=\"(?<v>[^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return m.Success ? Uri.UnescapeDataString(m.Groups["v"].Value) : null;
        }

        return (Get("Client"), Get("Device"));
    }

    [GeneratedRegex(@"^/LiveStreams/Open/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LiveStreamOpen();

    [GeneratedRegex(@"^/Items/[0-9a-fA-F-]{32,36}/PlaybackInfo/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaybackInfo();

    [GeneratedRegex(@"^/(?<kind>Videos|Audio)/[0-9a-fA-F-]{32,36}/(?<tail>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Stream();
}
