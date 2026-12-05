using System;
using System.Globalization;
using System.IO;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.PhantomLibrary.Playback;

/// <summary>
/// p12b-midfile-read-resilience: global MVC result filter around Jellyfin's
/// static direct-play <see cref="PhysicalFileResult"/> (VideosController /
/// AudioController <c>?static=true</c>, LibraryController Download) for
/// materialised Phantom items.
///
/// Why a RESULT filter: the FUSE read fails inside the result execution
/// (<c>SendFileAsync</c>). Jellyfin's <c>ExceptionMiddleware</c> sits inside any
/// plugin middleware, so a middleware only ever sees the finished untyped 500.
/// A result filter observes the exception before ExceptionMiddleware does and —
/// as long as the response has not started (the first chunk failed, the live
/// scenario-52 shape) — can retry, serve a byte-identical replacement at the
/// SAME range, or answer a typed 503/409/416. If bytes were already sent the
/// status cannot change: the cause is recorded (<c>midfile_truncated</c>), the
/// failover still runs for the player's next range request, and the exception
/// propagates (connection reset — the player re-requests the range).
/// </summary>
public sealed class MidfileReadResilienceFilter : IAsyncResultFilter
{
    /// <summary>Response header carrying the typed cause.</summary>
    public const string CauseHeader = "X-Phantom-Playback-Outcome";

    private readonly MidfileReadRecoveryService _recovery;
    private readonly ILogger<MidfileReadResilienceFilter> _logger;

    /// <summary>Initializes a new instance of the <see cref="MidfileReadResilienceFilter"/> class.</summary>
    public MidfileReadResilienceFilter(MidfileReadRecoveryService recovery, ILogger<MidfileReadResilienceFilter> logger)
    {
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.Result is not PhysicalFileResult file
            || !_recovery.Enabled
            || HttpMethods.IsHead(context.HttpContext.Request.Method)
            || !TryGetItemId(context, out var itemId))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var startedAt = DateTimeOffset.UtcNow;
        var rangeStart = ParseRangeStart(http.Request.Headers.Range.ToString(), file.FileName);

        // A request after a switch away from a dead source: serve the byte-identical
        // replacement, or tell the player to reopen (never splice another encoding).
        if (_recovery.CheckSwitched(itemId, file.FileName, rangeStart) is { } prior)
        {
            if (prior.Action == MidfileRecoveryAction.Retry && prior.ServePath is not null)
            {
                context.Result = Clone(file, prior.ServePath);
                file = (PhysicalFileResult)context.Result;
            }
            else
            {
                var itemType = (await _recovery.ResolveAsync(itemId, ct).ConfigureAwait(false))?.ItemType
                    ?? Diagnostics.PhantomFlowMetrics.ItemTypeMovie;
                MidfileReadRecoveryService.Record(itemType, prior.Cause);
                context.Result = TypedResult(prior, itemId, rangeStart);
                await next().ConfigureAwait(false);
                return;
            }
        }

        var executed = await next().ConfigureAwait(false);
        if (executed.Exception is null || executed.ExceptionHandled || !IsReadFailure(executed.Exception, ct))
        {
            return;
        }

        var target = await _recovery.ResolveAsync(itemId, ct).ConfigureAwait(false);
        if (target is null || !target.Paths.Contains(file.FileName) && _recovery.CheckSwitched(itemId, file.FileName, rangeStart) is null)
        {
            // Not a materialised Phantom file (or not the one we track): leave Jellyfin's handling intact.
            return;
        }

        var failure = executed.Exception;
        if (http.Response.HasStarted)
        {
            // Bytes already went out: status is fixed. Still decide (no retry) so a dead
            // source is switched for the player's next range request, record, and let it reset.
            var late = await _recovery.DecideAsync(itemId, target, file.FileName, rangeStart, startedAt, allowRetry: false, failure, ct)
                .ConfigureAwait(false);
            MidfileReadRecoveryService.Record(target.ItemType, MidfileReadRecoveryService.CauseTruncated);
            _logger.LogWarning(
                "Phantom mid-file read of {Item} failed after the response started at range {Start}; engine cause {EngineCause}, decision {Cause}",
                target.ExternalId,
                rangeStart,
                late.EngineCause ?? "unknown",
                late.Cause);
            return;
        }

        var decision = await _recovery.DecideAsync(itemId, target, file.FileName, rangeStart, startedAt, allowRetry: true, failure, ct)
            .ConfigureAwait(false);
        if (decision.Action == MidfileRecoveryAction.Retry && decision.ServePath is not null)
        {
            ResetResponse(http);
            var retry = Clone(file, decision.ServePath);
            try
            {
                await ExecuteAsync(context, retry).ConfigureAwait(false);
                executed.ExceptionHandled = true;
                MidfileReadRecoveryService.Record(
                    target.ItemType,
                    string.Equals(decision.ServePath, file.FileName, StringComparison.Ordinal)
                        ? MidfileReadRecoveryService.CauseRecovered
                        : MidfileReadRecoveryService.CauseRecoveredSwitched);
                return;
            }
            catch (Exception second) when (IsReadFailure(second, ct))
            {
                if (http.Response.HasStarted)
                {
                    MidfileReadRecoveryService.Record(target.ItemType, MidfileReadRecoveryService.CauseTruncated);
                    executed.Exception = second;
                    return;
                }

                decision = await _recovery.DecideAsync(itemId, target, decision.ServePath, rangeStart, startedAt, allowRetry: false, second, ct)
                    .ConfigureAwait(false);
            }
        }

        MidfileReadRecoveryService.Record(target.ItemType, decision.Cause);
        _logger.LogWarning(
            "Phantom mid-file read of {Item} at range {Start} failed ({Error}); engine cause {EngineCause} -> {Status} {Cause}",
            target.ExternalId,
            rangeStart,
            failure.GetType().Name,
            decision.EngineCause ?? "unknown",
            decision.StatusCode,
            decision.Cause);
        ResetResponse(http);
        await ExecuteAsync(context, TypedResult(decision, itemId, rangeStart)).ConfigureAwait(false);
        executed.ExceptionHandled = true;
    }

    /// <summary>The typed failure body (never upstream text, hashes or paths).</summary>
    internal static ObjectResult TypedResult(MidfileRecoveryDecision decision, Guid itemId, long rangeStart)
        => new TypedOutcomeResult(decision, itemId, rangeStart);

    /// <summary>First byte the request demands (0 for a full / malformed range).</summary>
    internal static long ParseRangeStart(string? rangeHeader, string path)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader) || !RangeHeaderValue.TryParse(rangeHeader, out var parsed))
        {
            return 0;
        }

        foreach (var r in parsed.Ranges)
        {
            if (r.From is { } from)
            {
                return from;
            }

            if (r.To is { } suffix)
            {
                try
                {
                    return Math.Max(0, new FileInfo(path).Length - suffix);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return 0;
                }
            }
        }

        return 0;
    }

    private static bool IsReadFailure(Exception ex, System.Threading.CancellationToken requestAborted)
        => !requestAborted.IsCancellationRequested
           && ex is IOException or UnauthorizedAccessException or OperationCanceledException;

    private static bool TryGetItemId(ResultExecutingContext context, out Guid itemId)
    {
        itemId = Guid.Empty;
        return context.RouteData.Values.TryGetValue("itemId", out var raw)
               && raw is not null
               && Guid.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), out itemId)
               && itemId != Guid.Empty;
    }

    private static PhysicalFileResult Clone(PhysicalFileResult file, string path)
        => new(path, file.ContentType)
        {
            EnableRangeProcessing = file.EnableRangeProcessing,
            FileDownloadName = file.FileDownloadName,
            LastModified = file.LastModified,
            EntityTag = file.EntityTag,
        };

    private static void ResetResponse(HttpContext http)
    {
        http.Response.Clear();
        http.Response.StatusCode = StatusCodes.Status200OK;
    }

    private static Task ExecuteAsync(ResultExecutingContext context, IActionResult result)
        => result.ExecuteResultAsync(new ActionContext(context.HttpContext, context.RouteData, context.ActionDescriptor));

    private sealed class TypedOutcomeResult : ObjectResult
    {
        private readonly MidfileRecoveryDecision _decision;

        public TypedOutcomeResult(MidfileRecoveryDecision decision, Guid itemId, long rangeStart)
            : base(new MidfileReadOutcomeBody
            {
                Cause = decision.Cause,
                EngineCause = decision.EngineCause,
                Retryable = decision.StatusCode == StatusCodes.Status503ServiceUnavailable,
                Reopen = decision.Reopen,
                RangeStart = rangeStart,
                ItemId = itemId.ToString("N", CultureInfo.InvariantCulture),
            })
        {
            _decision = decision;
            StatusCode = decision.StatusCode;
        }

        public override async Task ExecuteResultAsync(ActionContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var response = context.HttpContext.Response;
            response.StatusCode = _decision.StatusCode;
            response.Headers[CauseHeader] = _decision.Cause;
            if (_decision.RetryAfterSeconds is { } retryAfter)
            {
                response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
            }

            response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(response.Body, (MidfileReadOutcomeBody)Value!, cancellationToken: context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>JSON body of a typed mid-file read failure.</summary>
public sealed record MidfileReadOutcomeBody
{
    [System.Text.Json.Serialization.JsonPropertyName("cause")] public required string Cause { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("engineCause")] public string? EngineCause { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("retryable")] public bool Retryable { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("reopen")] public bool Reopen { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("rangeStart")] public long RangeStart { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("itemId")] public required string ItemId { get; init; }
}

/// <summary>Adds <see cref="MidfileReadResilienceFilter"/> to Jellyfin's global MVC filters.</summary>
public sealed class MidfileReadResilienceMvcSetup : IConfigureOptions<MvcOptions>
{
    /// <inheritdoc />
    public void Configure(MvcOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Filters.AddService<MidfileReadResilienceFilter>();
    }
}
