using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Prometheus;

namespace Jellyfin.Plugin.PhantomLibrary.Playback;

/// <summary>What the static-stream filter must do after a failed mid-file read.</summary>
public enum MidfileRecoveryAction
{
    /// <summary>Re-serve the same request ONCE (same source or a byte-identical replacement).</summary>
    Retry,

    /// <summary>Answer a typed failure (503/409/416) — never an untyped 500.</summary>
    Fail,
}

/// <summary>One recovery decision for a failed static range read of a materialised Phantom item.</summary>
public sealed record MidfileRecoveryDecision(
    MidfileRecoveryAction Action,
    string Cause,
    int StatusCode,
    int? RetryAfterSeconds,
    bool Reopen,
    string? EngineCause,
    string? ServePath);

/// <summary>Recorded switch away from a dead source, consulted by later range requests.</summary>
internal sealed record MidfileSwitchRecord(
    string OldPath, string NewPath, string OldHash, bool ByteIdentical, DateTimeOffset At);

/// <summary>Identity of the Phantom item a static-stream request serves.</summary>
public sealed record MidfileReadTarget(
    string ExternalId, string ItemType, string Kind, PlayingSource Source, IReadOnlyCollection<string> Paths);

/// <summary>
/// p12b-midfile-read-resilience (ROI P12b outcome 2). Decides what happens when
/// Jellyfin's static direct-play read of a materialised Phantom item fails in the
/// middle of the file (gostream FUSE answers ETIMEDOUT / EINTR / ENOENT / EIO per
/// gostream <c>docs/read-range-contract.md</c>). Root cause from live scenario-52
/// evidence: the head is cached, the demanded middle range has no / slow
/// verified-piece progress, the FUSE read fails, Jellyfin's ExceptionMiddleware
/// turns the IOException into an untyped HTTP 500 after ~42 s.
///
/// Classification uses gostream's typed <c>last_read_outcome</c> for the playing
/// hash, accepted only when it is fresh for THIS request and covers this range:
/// <list type="bullet">
/// <item><c>no_progress</c> → dead source for this range: switch to the next
/// viable candidate (<see cref="PhantomSourceManager.FailoverPlayingSourceAsync"/>,
/// P13 ranking/search reuse). A byte-identical replacement (same size + head) is
/// served at the SAME offset in the same request; a different encoding is never
/// spliced at a byte offset — the request answers 409 <c>midfile_source_switched</c>
/// (reopen via PlaybackInfo at the same playback position, the P14 resume path).
/// No alternate → 503 <c>midfile_no_alternate</c>, current source kept.</item>
/// <item><c>progressing_slow</c>/<c>busy</c>/<c>metadata_pending</c>/<c>deadline</c>
/// → healthy-but-slow: retry once within <see cref="PluginConfiguration.MidfileReadRetryBudgetSeconds"/>,
/// else 503 + Retry-After <c>midfile_slow</c>. Never a candidate switch.</item>
/// <item><c>not_loaded</c>/<c>file_missing</c> → retry once (engine re-registers on
/// open), else 503 <c>midfile_unloaded</c>. <c>cancelled</c> (seek interruption) →
/// retry. <c>invalid_range</c> → 416. <c>io_error</c> → retry, else 503.</item>
/// <item>No fresh matching observation (old image / unreachable / stale) → unknown:
/// retry once, else 503 <c>midfile_unknown</c>. Unknown is NEVER treated as dead.</item>
/// </list>
/// </summary>
public sealed class MidfileReadRecoveryService
{
    /// <summary>Typed causes (bounded label set of <c>phantom_midfile_read_outcome_total</c>).</summary>
    public const string CauseRecovered = "recovered";
    public const string CauseRecoveredSwitched = "recovered_switched";
    public const string CauseSourceSwitched = "midfile_source_switched";
    public const string CauseNoAlternate = "midfile_no_alternate";
    public const string CauseSwitchFailed = "midfile_switch_failed";
    public const string CauseSlow = "midfile_slow";
    public const string CauseUnloaded = "midfile_unloaded";
    public const string CauseIoError = "midfile_io_error";
    public const string CauseInvalidRange = "midfile_invalid_range";
    public const string CauseUnknown = "midfile_unknown";
    public const string CauseTruncated = "midfile_truncated";

    /// <summary>Every cause tag, seeded at zero.</summary>
    public static readonly string[] Causes =
    {
        CauseRecovered, CauseRecoveredSwitched, CauseSourceSwitched, CauseNoAlternate, CauseSwitchFailed,
        CauseSlow, CauseUnloaded, CauseIoError, CauseInvalidRange, CauseUnknown, CauseTruncated,
    };

    internal const int HeadCompareBytes = 64 * 1024;
    internal static readonly TimeSpan OutcomeLookupTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan SwitchRecordTtl = TimeSpan.FromMinutes(15);

    // Kernel/FUSE readahead may move the engine-observed offset a little before or
    // after the HTTP range start; the demand must still be "this" read.
    internal const long OffsetToleranceBytes = 8L * 1024 * 1024;
    internal static readonly TimeSpan ObservationSkew = TimeSpan.FromSeconds(5);

    private static readonly Meter Meter = new(Diagnostics.PhantomFlowMetrics.MeterName, "1.0.0");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>(
        "phantom_midfile_read_outcome_total",
        unit: "{read}",
        description: "Typed outcome of a failed mid-file static read of a materialised Phantom item, by item_type/cause.");

    private static readonly Prometheus.Counter OutcomesPrometheus = Metrics.CreateCounter(
        "phantom_midfile_read_outcome_total",
        "Typed outcome of a failed mid-file static read of a materialised Phantom item, by item_type/cause.",
        new CounterConfiguration { LabelNames = new[] { "item_type", "cause" } });

    private readonly ILibraryManager _libraryManager;
    private readonly PhantomSourceManager _sources;
    private readonly IGostreamClient _gostream;
    private readonly ILogger<MidfileReadRecoveryService> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly ConcurrentDictionary<string, MidfileSwitchRecord> _switches = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Initializes a new instance of the <see cref="MidfileReadRecoveryService"/> class.</summary>
    public MidfileReadRecoveryService(
        ILibraryManager libraryManager,
        PhantomSourceManager sources,
        IGostreamClient gostream,
        ILogger<MidfileReadRecoveryService> logger)
        : this(libraryManager, sources, gostream, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal MidfileReadRecoveryService(
        ILibraryManager libraryManager,
        PhantomSourceManager sources,
        IGostreamClient gostream,
        ILogger<MidfileReadRecoveryService> logger,
        Func<PluginConfiguration> configProvider)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _gostream = gostream ?? throw new ArgumentNullException(nameof(gostream));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    /// <summary>Gets a value indicating whether the recovery path is enabled.</summary>
    public bool Enabled => _configProvider().MidfileReadRecoveryEnabled;

    /// <summary>Publishes every series at zero (Prometheus at construction; OTLP after subscribe).</summary>
    public static void SeedOutcomes()
    {
        foreach (var itemType in Diagnostics.PhantomFlowMetrics.ItemTypes)
        {
            foreach (var cause in Causes)
            {
                Outcomes.Add(0, new KeyValuePair<string, object?>("item_type", itemType), new KeyValuePair<string, object?>("cause", cause));
                OutcomesPrometheus.WithLabels(itemType, cause);
            }
        }
    }

    /// <summary>Records one typed mid-file read outcome.</summary>
    public static void Record(string itemType, string cause)
    {
        Outcomes.Add(1, new KeyValuePair<string, object?>("item_type", itemType), new KeyValuePair<string, object?>("cause", cause));
        OutcomesPrometheus.WithLabels(itemType, cause).Inc();
    }

    /// <summary>
    /// Resolves the materialised Phantom item served by <paramref name="itemId"/>.
    /// Null for anything that is not a materialised Phantom movie/episode with a
    /// known playing hash (real library media, phantom stubs, external files).
    /// </summary>
    public async Task<MidfileReadTarget?> ResolveAsync(Guid itemId, CancellationToken ct)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null || !PlayerStatsService.TryParsePlayable(item, out var parsed))
        {
            return null;
        }

        var externalId = parsed.Encode();
        var source = await _sources.GetPlayingSourceAsync(externalId, ct).ConfigureAwait(false);
        if (source is null)
        {
            return null;
        }

        var isEpisode = parsed.Kind == ChannelItemId.KindEpisode;
        var resolved = isEpisode
            ? GostreamPathResolver.ResolveEpisodePath(source.State.FusePath)
            : GostreamPathResolver.ResolveMoviePath(source.State.FusePath);
        var paths = new HashSet<string>(StringComparer.Ordinal) { source.State.FusePath, resolved };
        if (!string.IsNullOrEmpty(item.Path))
        {
            paths.Add(item.Path);
        }

        return new MidfileReadTarget(
            externalId,
            isEpisode ? Diagnostics.PhantomFlowMetrics.ItemTypeEpisode : Diagnostics.PhantomFlowMetrics.ItemTypeMovie,
            parsed.Kind,
            source,
            paths);
    }

    /// <summary>
    /// A request arriving AFTER a switch for this item. Returns the path to serve
    /// instead (byte-identical replacement), a typed reopen decision (different
    /// encoding — never spliced at a byte offset), or null (no switch / already
    /// reopened onto the new source / switch expired).
    /// </summary>
    public MidfileRecoveryDecision? CheckSwitched(Guid itemId, string servedPath, long rangeStart)
    {
        var key = itemId.ToString("N", CultureInfo.InvariantCulture);
        if (!_switches.TryGetValue(key, out var record))
        {
            return null;
        }

        if (DateTimeOffset.UtcNow - record.At > SwitchRecordTtl)
        {
            _switches.TryRemove(new KeyValuePair<string, MidfileSwitchRecord>(key, record));
            return null;
        }

        if (!string.Equals(servedPath, record.OldPath, StringComparison.Ordinal))
        {
            return null;
        }

        if (record.ByteIdentical)
        {
            return new MidfileRecoveryDecision(MidfileRecoveryAction.Retry, CauseRecoveredSwitched, 206, null, false, "no_progress", record.NewPath);
        }

        // A fresh open (range start 0) of a stale URL still reads a different file
        // than the one the player probed; the player must reopen either way.
        _ = rangeStart;
        return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseSourceSwitched, 409, null, true, "no_progress", null);
    }

    /// <summary>
    /// Decides the recovery for one failed static read of <paramref name="target"/>.
    /// <paramref name="allowRetry"/> is false on the second failure of the same
    /// request (bounded: at most one retry per request).
    /// </summary>
    public async Task<MidfileRecoveryDecision> DecideAsync(
        Guid itemId,
        MidfileReadTarget target,
        string servedPath,
        long rangeStart,
        DateTimeOffset requestStartedAt,
        bool allowRetry,
        Exception failure,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(failure);
        var cfg = _configProvider();
        var budget = TimeSpan.FromSeconds(Math.Clamp(cfg.MidfileReadRetryBudgetSeconds, 0, 120));
        var withinBudget = allowRetry && DateTimeOffset.UtcNow - requestStartedAt < budget;

        var engineCause = await LookupEngineCauseAsync(target.Source.InfoHash, rangeStart, requestStartedAt, ct).ConfigureAwait(false);
        if (engineCause is null && failure is FileNotFoundException or DirectoryNotFoundException)
        {
            engineCause = "not_loaded";
        }

        MidfileRecoveryDecision Transient(string cause, int retryAfter)
            => withinBudget
                ? new MidfileRecoveryDecision(MidfileRecoveryAction.Retry, cause, 206, null, false, engineCause, servedPath)
                : new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, cause, 503, retryAfter, false, engineCause, null);

        switch (engineCause)
        {
            case "no_progress":
                return await SwitchAsync(itemId, target, servedPath, cfg, ct).ConfigureAwait(false);
            case "progressing_slow":
            case "busy":
            case "metadata_pending":
            case "deadline":
                return Transient(CauseSlow, 5);
            case "not_loaded":
            case "file_missing":
                return Transient(CauseUnloaded, 5);
            case "cancelled":
                return Transient(CauseSlow, 1);
            case "invalid_range":
                return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseInvalidRange, 416, null, false, engineCause, null);
            case "io_error":
                return Transient(CauseIoError, 5);
            default:
                // complete/eof (the failure was not the engine's) or no fresh observation.
                return Transient(CauseUnknown, 5);
        }
    }

    private async Task<string?> LookupEngineCauseAsync(string hash, long rangeStart, DateTimeOffset requestStartedAt, CancellationToken ct)
    {
        GostreamReadOutcomeLookup lookup;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(OutcomeLookupTimeout);
            try
            {
                lookup = await _gostream.GetLastReadOutcomeAsync(hash, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }

        if (lookup.Availability != GostreamReadOutcomeAvailability.Answered || lookup.Outcome is not { } outcome)
        {
            return null;
        }

        // Accept ONLY an observation of this demand: fresh for this request and at
        // this range. Anything else (older request, another handle's range) is unknown.
        if (outcome.ObservedAt < requestStartedAt - ObservationSkew
            || Math.Abs(outcome.Offset - rangeStart) > OffsetToleranceBytes)
        {
            return null;
        }

        return outcome.Cause;
    }

    private async Task<MidfileRecoveryDecision> SwitchAsync(
        Guid itemId, MidfileReadTarget target, string servedPath, PluginConfiguration cfg, CancellationToken ct)
    {
        var key = itemId.ToString("N", CultureInfo.InvariantCulture);
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A concurrent read of the same item already switched: reuse its record.
            if (CheckSwitched(itemId, servedPath, 0) is { } already)
            {
                return already;
            }

            // Head of the dead file is cached by gostream (scenario 52: heads succeed),
            // read it BEFORE the failover removes the stub.
            var oldHead = await TryReadHeadAsync(servedPath, ct).ConfigureAwait(false);
            var oldLength = TryLength(servedPath);
            var retryAfter = TimeSpan.FromHours(Math.Clamp(cfg.MidfileDeadSourceRetryHours, 1, 168));
            PhantomSourceOperationResult result;
            try
            {
                result = await _sources.FailoverPlayingSourceAsync(target.ExternalId, target.Source.InfoHash, "midfile_no_progress", retryAfter, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Phantom mid-file failover for {Item} threw", target.ExternalId);
                return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseSwitchFailed, 503, 30, false, "no_progress", null);
            }

            if (result.Status == PhantomSourceOperationStatus.NoAlternate)
            {
                return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseNoAlternate, 503, 60, false, "no_progress", null);
            }

            if (result.Status != PhantomSourceOperationStatus.Success)
            {
                _logger.LogWarning(
                    "Phantom mid-file failover for {Item} did not switch: {Code} {Message}",
                    target.ExternalId,
                    result.Code,
                    result.Message);
                return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseSwitchFailed, 503, 30, false, "no_progress", null);
            }

            var now = await _sources.GetPlayingSourceAsync(target.ExternalId, ct).ConfigureAwait(false);
            if (now is null)
            {
                return new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseSwitchFailed, 503, 30, false, "no_progress", null);
            }

            var newPath = target.Kind == ChannelItemId.KindEpisode
                ? GostreamPathResolver.ResolveEpisodePath(now.State.FusePath)
                : GostreamPathResolver.ResolveMoviePath(now.State.FusePath);
            var newHead = await TryReadHeadAsync(newPath, ct).ConfigureAwait(false);
            var identical = oldHead is not null && newHead is not null
                && oldLength is not null && oldLength == TryLength(newPath)
                && oldHead.AsSpan().SequenceEqual(newHead);
            _switches[key] = new MidfileSwitchRecord(servedPath, newPath, target.Source.InfoHash, identical, DateTimeOffset.UtcNow);
            _logger.LogWarning(
                "Phantom mid-file read of {Item} made no progress on {OldHash}; switched to {NewHash} ({Mode})",
                target.ExternalId,
                target.Source.InfoHash,
                now.InfoHash,
                identical ? "byte-identical, resuming at the same offset" : "different encoding, player must reopen at the same position");
            return identical
                ? new MidfileRecoveryDecision(MidfileRecoveryAction.Retry, CauseRecoveredSwitched, 206, null, false, "no_progress", newPath)
                : new MidfileRecoveryDecision(MidfileRecoveryAction.Fail, CauseSourceSwitched, 409, null, true, "no_progress", null);
        }
        finally
        {
            gate.Release();
        }
    }

    private static long? TryLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryReadHeadAsync(string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            var buffer = new byte[HeadCompareBytes];
            var read = await fs.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token).ConfigureAwait(false);
            return read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }
    }
}
