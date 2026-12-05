using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;

namespace Jellyfin.Plugin.PhantomLibrary.Sources;

public sealed record PhantomSourceCandidateDto
{
    public required string Magnet { get; init; }
    public required string InfoHash { get; init; }
    public required string? Indexer { get; init; }
    public string? Title { get; init; }
    public required int? Seeders { get; init; }
    public required long? Size { get; init; }
    public required int Rank { get; init; }
    public required bool IsCurrent { get; init; }
    public required bool IsRejected { get; init; }
    public string? FailureReason { get; init; }
    public DateTimeOffset? RetryAfter { get; init; }
}

public sealed record PhantomCurrentSourceDto
{
    public string? Magnet { get; init; }
    public string? InfoHash { get; init; }
    public string? Indexer { get; init; }
    public int? Seeders { get; init; }
    public long? Size { get; init; }
    public required string StubPath { get; init; }
    public required string FusePath { get; init; }
    public required DateTimeOffset MaterialisedAt { get; init; }
}

public sealed record PhantomSourcesResponse
{
    public required string ExternalId { get; init; }
    public required string Type { get; init; }
    public required int TmdbId { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public required string Status { get; init; }
    public PhantomCurrentSourceDto? CurrentSource { get; init; }
    public IReadOnlyList<PhantomSourceCandidateDto> Candidates { get; init; } = Array.Empty<PhantomSourceCandidateDto>();
    public required bool CanResetCurrent { get; init; }
    public required bool CanRejectCurrent { get; init; }
    public required bool CanMaterialiseSelected { get; init; }
    public required string Message { get; init; }
    public string? ProbeErrorKind { get; init; }
    public string? ProbeErrorMessage { get; init; }
}

/// <summary>p12b-midfile-read-resilience: the playing source of a materialised item.</summary>
public sealed record PlayingSource(MaterialisedStateRow State, string InfoHash, string Magnet, long Size, bool Witnessed);

public sealed record PhantomMaterialiseCandidateRequest
{
    public string? Magnet { get; init; }
    public string? InfoHash { get; init; }
    public string? Indexer { get; init; }
    public string? Title { get; init; }
    public long? Size { get; init; }
    public int? Seeders { get; init; }
    public bool OverrideRejected { get; init; }
}

public enum PhantomSourceOperationStatus
{
    Success,
    NotFound,
    NoCurrent,
    InFlight,
    NoAlternate,
    CandidateNotFound,
    Error,
}

public sealed record PhantomSourceOperationResult
{
    public required PhantomSourceOperationStatus Status { get; init; }
    public required string Code { get; init; }
    public required string Message { get; init; }
    public MaterialisationOutcome? Outcome { get; init; }
    public PhantomSourceCandidateDto? Candidate { get; init; }

    public static PhantomSourceOperationResult FromOutcome(MaterialisationOutcome outcome, PhantomSourceCandidateDto candidate)
        => outcome.Status switch
        {
            MaterialisationStatus.Success or MaterialisationStatus.Duplicate => new()
            {
                Status = PhantomSourceOperationStatus.Success,
                Code = "materialised",
                Message = "Source materialised",
                Outcome = outcome,
                Candidate = candidate,
            },
            MaterialisationStatus.AlreadyInProgress => new()
            {
                Status = PhantomSourceOperationStatus.InFlight,
                Code = "in_flight",
                Message = "Materialisation already in flight",
                Outcome = outcome,
                Candidate = candidate,
            },
            _ => new()
            {
                Status = PhantomSourceOperationStatus.Error,
                Code = "materialise_failed",
                Message = outcome.Error ?? "Materialise failed",
                Outcome = outcome,
                Candidate = candidate,
            },
        };
}

public sealed class PhantomSourceManager
{
    private static readonly TimeSpan OperatorRejectedRetry = TimeSpan.FromDays(3650);

    private readonly PhantomDb _db;
    private readonly MagnetSelector _magnetSelector;
    private readonly IMaterialiser _materialiser;
    private readonly IGostreamClient _gostream;
    private readonly TmdbExternalIdResolver _externalIds;
    private readonly IChannelItemRefreshManager _refreshManager;
    private readonly ChannelStateProvider _state;
    private readonly Func<PluginConfiguration> _configProvider;

    private sealed record SourceKey(
        string ExternalId,
        int TmdbId,
        string Type,
        int? Season,
        int? Episode,
        int SeasonSentinel,
        int EpisodeSentinel,
        string MetadataType);

    private sealed record CandidateWithFailure(MagnetCandidate Candidate, MagnetFailureEntry? Failure, SourceCandidateRow? SourceRow, int Rank, bool IsCurrent);

    public PhantomSourceManager(
        PhantomDb db,
        MagnetSelector magnetSelector,
        IMaterialiser materialiser,
        IGostreamClient gostream,
        TmdbExternalIdResolver externalIds,
        IChannelItemRefreshManager refreshManager,
        ChannelStateProvider state)
        : this(db, magnetSelector, materialiser, gostream, externalIds, refreshManager, state,
               () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal PhantomSourceManager(
        PhantomDb db,
        MagnetSelector magnetSelector,
        IMaterialiser materialiser,
        IGostreamClient gostream,
        TmdbExternalIdResolver externalIds,
        IChannelItemRefreshManager refreshManager,
        ChannelStateProvider state,
        Func<PluginConfiguration> configProvider)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _magnetSelector = magnetSelector ?? throw new ArgumentNullException(nameof(magnetSelector));
        _materialiser = materialiser ?? throw new ArgumentNullException(nameof(materialiser));
        _gostream = gostream ?? throw new ArgumentNullException(nameof(gostream));
        _externalIds = externalIds ?? throw new ArgumentNullException(nameof(externalIds));
        _refreshManager = refreshManager ?? throw new ArgumentNullException(nameof(refreshManager));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<PhantomSourcesResponse?> GetSourcesAsync(string externalId, CancellationToken ct)
        => await GetSourcesAsync(externalId, refreshCandidates: false, ct).ConfigureAwait(false);

    public async Task<PhantomSourcesResponse?> GetSourcesAsync(string externalId, bool refreshCandidates, CancellationToken ct)
    {
        if (!TryResolveKey(externalId, out var key))
        {
            return null;
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        var meta = await _db.GetTmdbMetadataAsync(key.TmdbId, key.MetadataType, ct).ConfigureAwait(false);
        if (meta is null)
        {
            return null;
        }

        await ClearStaleInFlightAsync(key, ct).ConfigureAwait(false);
        var current = await GetCurrentAsync(key, imdb, ct).ConfigureAwait(false);
        var inFlight = await _db.IsMaterialiseInFlightAsync(
            key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false);

        var currentMagnet = current is null ? null : current.Value.Entry?.Magnet;
        var cfg = _configProvider();

        // User-initiated availability wiring (ROI P6): a details/playback view
        // that actively refreshes candidates IS a user-initiated availability
        // action. Bump this item's availability-row priority and stamp the
        // user-activity yield marker so the background sweep preempts to it and
        // backs off. Best effort — never block the user's view on a promote.
        if (refreshCandidates)
        {
            try
            {
                if (key.Type == "movie" || key.Type == "episode")
                {
                    await _db.PromoteForUserActivityAsync(key.TmdbId, key.Type, key.Season, key.Episode, DateTimeOffset.UtcNow, ct)
                        .ConfigureAwait(false);

                    // Opportunistic magnet-cache prefetch (ROI P6, item 2a):
                    // a details/playback view that actively refreshes
                    // candidates ALSO enqueues a HIGH-priority
                    // magnet_cache_jobs row for the touched item, preempting
                    // any competing low-priority background-sweep job. Best
                    // effort — never block the user's view on an enqueue.
                    await _db.EnqueueOpportunisticMagnetCacheJobAsync(key.TmdbId, key.Type, key.Season, key.Episode, cfg.SourcePickerPreset, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    // series/season detail view: promote the whole series.
                    await _db.PromoteSeriesForUserActivityAsync(key.TmdbId, DateTimeOffset.UtcNow, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Best effort: a promote failure must never break the user's
                // source view. Swallow (no logger on this manager).
                _ = ex;
            }
        }

        var (candidates, errorKind, errorMessage) = await GetRankedCandidatesAsync(key, imdb, meta, includeRejected: true, currentMagnet: currentMagnet, allowProbe: refreshCandidates, ct)
            .ConfigureAwait(false);

        var status = inFlight
            ? "materialising"
            : current is not null
                ? "materialised"
                : errorKind is null && candidates.Count == 0
                    ? "unavailable"
                    : "unmaterialised";
        var canReset = !inFlight
            && (current is not null
                || string.Equals(status, "unavailable", StringComparison.OrdinalIgnoreCase)
                || candidates.Any(c => c.Failure is not null || IsValidationRejected(c.SourceRow, cfg)));
        var canReject = current is not null && current.Value.Entry is not null && !inFlight;
        var canMaterialise = !inFlight && candidates.Any(c => c.Failure is null && !IsValidationRejected(c.SourceRow, cfg));
        var message = inFlight
            ? "Materialisation already in flight"
            : canReject || canMaterialise
                ? "Source actions available"
                : errorMessage ?? (candidates.Count == 0 ? "No source candidates available" : "No enabled source action");

        return new PhantomSourcesResponse
        {
            ExternalId = key.ExternalId,
            Type = key.Type,
            TmdbId = key.TmdbId,
            Season = key.Season,
            Episode = key.Episode,
            Status = status,
            CurrentSource = current is null ? null : ToCurrentDto(current.Value.State, current.Value.Entry),
            Candidates = candidates.Select(ToCandidateDto).ToArray(),
            CanResetCurrent = canReset,
            CanRejectCurrent = canReject,
            CanMaterialiseSelected = canMaterialise,
            Message = message,
            ProbeErrorKind = errorKind,
            ProbeErrorMessage = errorMessage,
        };
    }

    public async Task<PhantomSourceOperationResult> ResetCurrentAsync(string externalId, CancellationToken ct)
    {
        if (!TryResolveKey(externalId, out var key))
        {
            return Result(PhantomSourceOperationStatus.NotFound, "not_found", "Phantom movie or episode external id not found");
        }

        await ClearStaleInFlightAsync(key, ct).ConfigureAwait(false);
        if (await _db.IsMaterialiseInFlightAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false))
        {
            return Result(PhantomSourceOperationStatus.InFlight, "in_flight", "Materialisation already in flight");
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        var current = await GetCurrentAsync(key, imdb, ct).ConfigureAwait(false);
        if (current is not null)
        {
            await _db.MarkAvailabilityAvailableAsync(
                key.TmdbId,
                key.Type,
                key.SeasonSentinel,
                key.EpisodeSentinel,
                current.Value.Entry,
                ct).ConfigureAwait(false);
            await DeleteCurrentStateAndMaybeRemoveAsync(key, current.Value.State, current.Value.Entry?.InfoHash, ct).ConfigureAwait(false);
        }

        var cfg = _configProvider();
        await _db.DeleteMagnetFailuresAsync(
            CacheKey(key, imdb, cfg.SourcePickerPreset),
            ct).ConfigureAwait(false);
        await _db.ClearSourceCandidateValidationAsync(
            key.TmdbId,
            key.Type,
            key.SeasonSentinel,
            key.EpisodeSentinel,
            cfg.SourcePickerPreset,
            ct).ConfigureAwait(false);
        await _db.DeleteUnavailableAsync(
            new UnavailableKey(key.TmdbId, imdb, key.Type, key.Season, key.Episode),
            ct).ConfigureAwait(false);
        await RefreshItemAsync(key, forceProbe: false, ct).ConfigureAwait(false);

        return Result(
            PhantomSourceOperationStatus.Success,
            "reset",
            current is null
                ? "Phantom item was already in base state; unavailable marker cleared"
                : "Phantom materialisation state reset");
    }

    public async Task<PhantomSourceOperationResult> RejectCurrentAsync(string externalId, CancellationToken ct)
    {
        if (!TryResolveKey(externalId, out var key))
        {
            return Result(PhantomSourceOperationStatus.NotFound, "not_found", "Phantom movie or episode external id not found");
        }

        await ClearStaleInFlightAsync(key, ct).ConfigureAwait(false);
        if (await _db.IsMaterialiseInFlightAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false))
        {
            return Result(PhantomSourceOperationStatus.InFlight, "in_flight", "Materialisation already in flight");
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        var current = await GetCurrentAsync(key, imdb, ct).ConfigureAwait(false);
        if (current is null || current.Value.Entry is null)
        {
            return Result(PhantomSourceOperationStatus.NoCurrent, "no_current", "No current materialised source with stored magnet exists");
        }

        var cfg = _configProvider();
        var cacheKey = CacheKey(key, imdb, cfg.SourcePickerPreset);
        var now = DateTimeOffset.UtcNow;
        await _db.MarkMagnetFailedAsync(
            new MagnetFailureKey(cacheKey.TmdbId, cacheKey.ImdbId, cacheKey.Type, cacheKey.Season, cacheKey.Episode, cacheKey.Preset, current.Value.Entry.Magnet),
            new MagnetFailureEntry
            {
                InfoHash = current.Value.Entry.InfoHash,
                Reason = "operator_rejected",
                FailedAt = now,
                RetryAfter = now.Add(OperatorRejectedRetry),
                ValidationPolicyVersion = cfg.SourceValidationPolicyVersion,
            },
            ct).ConfigureAwait(false);

        var meta = await _db.GetTmdbMetadataAsync(key.TmdbId, key.MetadataType, ct).ConfigureAwait(false);
        if (meta is null)
        {
            await DeleteCurrentStateAndMaybeRemoveAsync(key, current.Value.State, current.Value.Entry.InfoHash, ct).ConfigureAwait(false);
            await RefreshItemAsync(key, forceProbe: false, ct).ConfigureAwait(false);
            return Result(PhantomSourceOperationStatus.NoAlternate, "no_alternate", "No metadata is cached for this item, so no alternate source can be selected");
        }

        var (ranked, _, _) = await GetRankedCandidatesAsync(key, imdb, meta, includeRejected: false, currentMagnet: current.Value.Entry.Magnet, allowProbe: true, ct).ConfigureAwait(false);
        var hasAlternate = ranked.Any(c => !string.Equals(c.Candidate.Magnet, current.Value.Entry.Magnet, StringComparison.Ordinal));

        await DeleteCurrentStateAndMaybeRemoveAsync(key, current.Value.State, current.Value.Entry.InfoHash, ct).ConfigureAwait(false);
        await _db.DeleteUnavailableAsync(
            new UnavailableKey(key.TmdbId, imdb, key.Type, key.Season, key.Episode),
            ct).ConfigureAwait(false);

        if (!hasAlternate)
        {
            await RefreshItemAsync(key, forceProbe: false, ct).ConfigureAwait(false);
            return Result(PhantomSourceOperationStatus.NoAlternate, "no_alternate", "Current source rejected; no non-rejected alternate candidate is available");
        }

        var outcome = await _materialiser.MaterialiseAsync(
            key.TmdbId,
            key.Type,
            key.Season,
            key.Episode,
            MaterialiseTrigger.Manual,
            ct).ConfigureAwait(false);
        return FromRejectMaterialisationOutcome(outcome);
    }

    /// <summary>
    /// p12b-midfile-read-resilience: the playing source of a materialised item as
    /// the read-recovery path sees it. <see cref="PlayingSource.Witnessed"/> is
    /// true when it comes from the immutable successful-source snapshot; false for
    /// a legacy row whose hash is only the (mutable) magnet-cache recommendation —
    /// callers must corroborate such a hash (e.g. with a gostream observation of
    /// the failing range) before acting on it. Null when not materialised or no
    /// hash is known.
    /// </summary>
    public async Task<PlayingSource?> GetPlayingSourceAsync(string externalId, CancellationToken ct)
    {
        if (!TryResolveKey(externalId, out var key))
        {
            return null;
        }

        var state = await _db.GetMaterialisedStateAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct)
            .ConfigureAwait(false);
        if (state is null)
        {
            return null;
        }

        var snapshot = await _db.GetMaterialisedSourceAsync(state, ct).ConfigureAwait(false);
        if (snapshot is not null)
        {
            var hash = Playback.PlayerStatsService.NormaliseInfoHash(snapshot.InfoHash)
                ?? Playback.PlayerStatsService.NormaliseInfoHash(Playback.PlayerStatsService.ExtractBtih(snapshot.Magnet));
            return hash is null ? null : new PlayingSource(state, hash, snapshot.Magnet, snapshot.Size, Witnessed: true);
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        var entry = await _db.GetCachedMagnetAsync(CacheKey(key, imdb, _configProvider().SourcePickerPreset), ct).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        var legacyHash = Playback.PlayerStatsService.NormaliseInfoHash(entry.InfoHash)
            ?? Playback.PlayerStatsService.NormaliseInfoHash(Playback.PlayerStatsService.ExtractBtih(entry.Magnet));
        return legacyHash is null ? null : new PlayingSource(state, legacyHash, entry.Magnet, entry.Size, Witnessed: false);
    }

    /// <summary>
    /// p12b-midfile-read-resilience: automatic switch away from a playing
    /// candidate whose demanded mid-file range made no progress. Reuses the
    /// RejectCurrent candidate machinery (ranked cached candidates in P13 order,
    /// failure cache, shared-hash-safe removal, Materialiser validation of the
    /// next allowed candidate) with three differences from the operator action:
    /// the failure is <paramref name="reason"/> with a SHORT retry window (a
    /// bounded no-progress observation is not permanent death); the switch only
    /// happens if <paramref name="expectedHash"/> is still the playing hash (a
    /// concurrent read already switched → <c>source_changed</c>, no double
    /// reject); and when no alternate exists the current state is KEPT (nothing
    /// better to play, and the swarm may recover) → <c>no_alternate</c>.
    /// </summary>
    public async Task<PhantomSourceOperationResult> FailoverPlayingSourceAsync(
        string externalId, string expectedHash, string reason, TimeSpan retryAfter, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (!TryResolveKey(externalId, out var key))
        {
            return Result(PhantomSourceOperationStatus.NotFound, "not_found", "Phantom movie or episode external id not found");
        }

        await ClearStaleInFlightAsync(key, ct).ConfigureAwait(false);
        if (await _db.IsMaterialiseInFlightAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false))
        {
            return Result(PhantomSourceOperationStatus.InFlight, "in_flight", "Materialisation already in flight");
        }

        var playing = await GetPlayingSourceAsync(externalId, ct).ConfigureAwait(false);
        if (playing is null)
        {
            return Result(PhantomSourceOperationStatus.NoCurrent, "no_current", "No current materialised source with a known hash exists");
        }

        if (!string.Equals(playing.InfoHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return Result(PhantomSourceOperationStatus.InFlight, "source_changed", "Playing source already changed");
        }

        var meta = await _db.GetTmdbMetadataAsync(key.TmdbId, key.MetadataType, ct).ConfigureAwait(false);
        if (meta is null)
        {
            return Result(PhantomSourceOperationStatus.NoAlternate, "no_alternate", "No metadata is cached for this item, so no alternate source can be selected");
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        bool IsAlternate(CandidateWithFailure c)
            => !string.Equals(c.Candidate.Magnet, playing.Magnet, StringComparison.Ordinal)
               && !string.Equals(
                   Playback.PlayerStatsService.NormaliseInfoHash(c.Candidate.InfoHash),
                   playing.InfoHash,
                   StringComparison.OrdinalIgnoreCase);

        // Cached P13-ranked candidates first (no indexer traffic on the hot path);
        // only when none survive, reuse the P13 parallel indexer search (probe).
        var (ranked, _, _) = await GetRankedCandidatesAsync(key, imdb, meta, includeRejected: false, currentMagnet: playing.Magnet, allowProbe: false, ct).ConfigureAwait(false);
        var hasAlternate = ranked.Any(IsAlternate);
        if (!hasAlternate)
        {
            (ranked, _, _) = await GetRankedCandidatesAsync(key, imdb, meta, includeRejected: false, currentMagnet: playing.Magnet, allowProbe: true, ct).ConfigureAwait(false);
            hasAlternate = ranked.Any(IsAlternate);
        }

        if (!hasAlternate)
        {
            return Result(PhantomSourceOperationStatus.NoAlternate, "no_alternate", "No non-rejected alternate candidate is available; current source kept");
        }

        var cfg = _configProvider();
        var cacheKey = CacheKey(key, imdb, cfg.SourcePickerPreset);
        var now = DateTimeOffset.UtcNow;
        await _db.MarkMagnetFailedAsync(
            new MagnetFailureKey(cacheKey.TmdbId, cacheKey.ImdbId, cacheKey.Type, cacheKey.Season, cacheKey.Episode, cacheKey.Preset, playing.Magnet),
            new MagnetFailureEntry
            {
                InfoHash = playing.InfoHash,
                Reason = reason,
                FailedAt = now,
                RetryAfter = now.Add(retryAfter),
                ValidationPolicyVersion = cfg.SourceValidationPolicyVersion,
            },
            ct).ConfigureAwait(false);

        await DeleteCurrentStateAndMaybeRemoveAsync(key, playing.State, playing.InfoHash, ct).ConfigureAwait(false);
        var outcome = await _materialiser.MaterialiseAsync(
            key.TmdbId,
            key.Type,
            key.Season,
            key.Episode,
            MaterialiseTrigger.Play,
            ct).ConfigureAwait(false);
        return FromRejectMaterialisationOutcome(outcome);
    }

    public async Task<PhantomSourceOperationResult> MaterialiseCandidateAsync(
        string externalId,
        PhantomMaterialiseCandidateRequest? request,
        CancellationToken ct)
    {
        if (!TryResolveKey(externalId, out var key))
        {
            return Result(PhantomSourceOperationStatus.NotFound, "not_found", "Phantom movie or episode external id not found");
        }

        if (string.IsNullOrWhiteSpace(request?.Magnet))
        {
            return Result(PhantomSourceOperationStatus.CandidateNotFound, "candidate_not_found", "Request must include a candidate magnet");
        }

        await ClearStaleInFlightAsync(key, ct).ConfigureAwait(false);
        if (await _db.IsMaterialiseInFlightAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false))
        {
            return Result(PhantomSourceOperationStatus.InFlight, "in_flight", "Materialisation already in flight");
        }

        var imdb = await ResolveImdbAsync(key, ct).ConfigureAwait(false);
        var meta = await _db.GetTmdbMetadataAsync(key.TmdbId, key.MetadataType, ct).ConfigureAwait(false);
        if (meta is null)
        {
            return Result(PhantomSourceOperationStatus.NotFound, "not_found", "Cached metadata for this item was not found");
        }

        var (ranked, _, _) = await GetRankedCandidatesAsync(key, imdb, meta, includeRejected: request.OverrideRejected, currentMagnet: null, allowProbe: true, ct).ConfigureAwait(false);
        var selected = ranked.FirstOrDefault(c => string.Equals(c.Candidate.Magnet, request.Magnet, StringComparison.Ordinal));
        if (selected is null)
        {
            var requested = TryBuildRequestedCandidate(request);
            if (requested is null)
            {
                return Result(PhantomSourceOperationStatus.CandidateNotFound, "candidate_not_found", "Selected candidate is not in the current list and request did not include exact candidate metadata");
            }

            var cfg = _configProvider();
            var failure = await GetCandidateFailureAsync(CacheKey(key, imdb, cfg.SourcePickerPreset), requested, cfg, ct).ConfigureAwait(false);
            selected = new CandidateWithFailure(requested, failure, null, 1, false);
        }

        if ((selected.Failure is not null || IsValidationRejected(selected.SourceRow, _configProvider())) && !request.OverrideRejected)
        {
            return Result(PhantomSourceOperationStatus.CandidateNotFound, "candidate_not_found", "Selected candidate is currently rejected");
        }

        var current = await GetCurrentAsync(key, imdb, ct).ConfigureAwait(false);
        if (current is not null)
        {
            if (string.Equals(current.Value.Entry?.Magnet, selected.Candidate.Magnet, StringComparison.Ordinal))
            {
                return new PhantomSourceOperationResult
                {
                    Status = PhantomSourceOperationStatus.Success,
                    Code = "already_current",
                    Message = "Selected candidate is already the current source",
                    Outcome = MaterialisationOutcome.Duplicate,
                    Candidate = ToCandidateDto(selected),
                };
            }

            await DeleteCurrentStateAndMaybeRemoveAsync(key, current.Value.State, current.Value.Entry?.InfoHash, ct).ConfigureAwait(false);
        }

        var outcome = await _materialiser.MaterialiseAsync(
            key.TmdbId, key.Type, key.Season, key.Episode,
            selected.Candidate,
            MaterialiseTrigger.Manual,
            ct).ConfigureAwait(false);
        return PhantomSourceOperationResult.FromOutcome(outcome, ToCandidateDto(selected));
    }

    private async Task ClearStaleInFlightAsync(SourceKey key, CancellationToken ct)
    {
        var started = await _db.GetMaterialiseInFlightStartedAtAsync(
            key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false);
        if (!started.HasValue)
        {
            return;
        }

        var staleAfter = TimeSpan.FromMinutes(Math.Max(1, _configProvider().MaterialiseInFlightStaleMinutes));
        if (DateTimeOffset.UtcNow - started.Value <= staleAfter)
        {
            return;
        }

        await _db.DeleteMaterialiseInFlightAsync(
            key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct).ConfigureAwait(false);
    }

    private static MagnetCandidate? TryBuildRequestedCandidate(PhantomMaterialiseCandidateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Magnet)
            || string.IsNullOrWhiteSpace(request.InfoHash)
            || string.IsNullOrWhiteSpace(request.Indexer)
            || !request.Size.HasValue
            || !request.Seeders.HasValue)
        {
            return null;
        }

        return new MagnetCandidate(
            request.Magnet,
            request.InfoHash,
            request.Size.Value,
            request.Seeders.Value,
            request.Indexer)
        {
            Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title,
        };
    }

    private async Task DeleteCurrentStateAndMaybeRemoveAsync(SourceKey key, MaterialisedStateRow state, string? infoHash, CancellationToken ct)
    {
        var refs = await _db.CountOtherMaterialisedReferencesAsync(
            key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel,
            state.StubPath,
            infoHash,
            ct).ConfigureAwait(false);
        if (refs == 0)
        {
            await _gostream.RemoveAsync(state.StubPath, ct).ConfigureAwait(false);
        }

        await _db.DeleteMaterialisedStateAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct)
            .ConfigureAwait(false);
    }

    private async Task RefreshItemAsync(SourceKey key, bool forceProbe, CancellationToken ct)
    {
        var channelKind = key.Type == "movie" ? ChannelStateProvider.KindMovies : ChannelStateProvider.KindShows;
        _state.BumpDataVersion(channelKind);
        await _refreshManager.RefreshChannelItemAsync(
            ChannelIds.For(channelKind),
            key.ExternalId,
            new ChannelItemRefreshOptions
            {
                ForceUpdate = true,
                ForceProbe = forceProbe,
                InvalidateMediaInfoCache = true,
            },
            ct).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<CandidateWithFailure> Candidates, string? ErrorKind, string? ErrorMessage)> GetRankedCandidatesAsync(
        SourceKey key,
        string? imdb,
        TmdbMetadataRow meta,
        bool includeRejected,
        string? currentMagnet,
        bool allowProbe,
        CancellationToken ct)
    {
        var cfg = _configProvider();
        var cacheKey = CacheKey(key, imdb, cfg.SourcePickerPreset);
        var result = new List<CandidateWithFailure>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rank = 0;

        var cachedCandidates = await _db.ListSourceCandidatesAsync(
            key.TmdbId,
            key.Type,
            key.SeasonSentinel,
            key.EpisodeSentinel,
            cfg.SourcePickerPreset,
            includeExpired: false,
            ct).ConfigureAwait(false);
        foreach (var cached in cachedCandidates)
        {
            rank++;
            var candidate = ToMagnetCandidate(cached);
            var failure = await GetCandidateFailureAsync(cacheKey, candidate, cfg, ct).ConfigureAwait(false);
            var validationRejected = IsValidationRejected(cached, cfg);
            if ((failure is null && !validationRejected || includeRejected) && seen.Add(candidate.Magnet))
            {
                result.Add(new CandidateWithFailure(
                    candidate,
                    failure,
                    cached,
                    rank,
                    string.Equals(candidate.Magnet, currentMagnet, StringComparison.Ordinal)));
            }
        }

        MagnetProbeResult? probe = null;
        if (allowProbe)
        {
            probe = await _magnetSelector.ProbeAsync(
                key.TmdbId, imdb, key.Type, key.Season, key.Episode,
                meta.Title, meta.Year,
                ct).ConfigureAwait(false);

            if (probe.Outcome == MagnetProbeOutcome.Available)
            {
                await _db.UpsertSourceCandidatesAsync(
                    key.TmdbId,
                    key.Type,
                    key.SeasonSentinel,
                    key.EpisodeSentinel,
                    cfg.SourcePickerPreset,
                    probe.Candidates,
                    "details_probe",
                    TimeSpan.FromHours(Math.Max(1, cfg.MagnetCacheTtlHours)),
                    ct).ConfigureAwait(false);
            }
        }

        var availability = await _db.GetAvailabilityItemAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(availability?.CandidateMagnet)
            && !string.IsNullOrWhiteSpace(availability.CandidateInfoHash)
            && availability.CandidateSize.HasValue
            && availability.CandidateSeeders.HasValue
            && !string.IsNullOrWhiteSpace(availability.CandidateIndexer))
        {
            rank++;
            var candidate = new MagnetCandidate(
                availability.CandidateMagnet,
                availability.CandidateInfoHash,
                availability.CandidateSize.Value,
                availability.CandidateSeeders.Value,
                availability.CandidateIndexer)
            {
                Title = meta.Title,
            };
            var failure = await GetCandidateFailureAsync(cacheKey, candidate, cfg, ct).ConfigureAwait(false);
            if ((failure is null || includeRejected) && seen.Add(candidate.Magnet))
            {
                result.Add(new CandidateWithFailure(
                    candidate,
                    failure,
                    null,
                    rank,
                    string.Equals(candidate.Magnet, currentMagnet, StringComparison.Ordinal)));
            }
        }

        if (probe?.Outcome == MagnetProbeOutcome.Available)
        {
            foreach (var candidate in probe.Candidates)
            {
                ct.ThrowIfCancellationRequested();
                rank++;
                var failure = await GetCandidateFailureAsync(cacheKey, candidate, cfg, ct).ConfigureAwait(false);
                if ((failure is null || includeRejected) && seen.Add(candidate.Magnet))
                {
                    result.Add(new CandidateWithFailure(
                        candidate,
                        failure,
                        null,
                        rank,
                        string.Equals(candidate.Magnet, currentMagnet, StringComparison.Ordinal)));
                }
            }
        }

        return result.Count > 0
            ? (result, null, null)
            : (result, probe?.ErrorKind, probe?.ErrorMessage);
    }

    private async Task<MagnetFailureEntry?> GetCandidateFailureAsync(
        MagnetCacheKey cacheKey,
        MagnetCandidate candidate,
        PluginConfiguration cfg,
        CancellationToken ct)
    {
        var byMagnet = await _db.GetMagnetFailureAsync(
            new MagnetFailureKey(cacheKey.TmdbId, cacheKey.ImdbId, cacheKey.Type, cacheKey.Season, cacheKey.Episode, cacheKey.Preset, candidate.Magnet),
            cfg.SourceValidationPolicyVersion,
            ct).ConfigureAwait(false);
        if (byMagnet is not null)
        {
            return byMagnet;
        }

        return await _db.GetMagnetFailureByInfoHashAsync(cacheKey, candidate.InfoHash, cfg.SourceValidationPolicyVersion, ct).ConfigureAwait(false);
    }

    private static MagnetCandidate ToMagnetCandidate(SourceCandidateRow row)
        => new(
            row.Magnet,
            row.InfoHash,
            row.Size ?? 0,
            row.Seeders ?? 0,
            row.Indexer)
        {
            Title = row.Title,
        };

    private async Task<(MaterialisedStateRow State, MagnetCacheEntry? Entry)?> GetCurrentAsync(SourceKey key, string? imdb, CancellationToken ct)
    {
        var state = await _db.GetMaterialisedStateAsync(key.TmdbId, key.Type, key.SeasonSentinel, key.EpisodeSentinel, ct)
            .ConfigureAwait(false);
        if (state is null)
        {
            return null;
        }

        var entry = await _db.GetCachedMagnetAsync(CacheKey(key, imdb, _configProvider().SourcePickerPreset), ct)
            .ConfigureAwait(false);
        return (state, entry);
    }

    private async Task<string?> ResolveImdbAsync(SourceKey key, CancellationToken ct)
    {
        var imdbLookupType = key.Type == "episode" ? "series" : "movie";
        return await _externalIds.GetImdbIdAsync(key.TmdbId, imdbLookupType, ct).ConfigureAwait(false);
    }

    private static MagnetCacheKey CacheKey(SourceKey key, string? imdb, string preset)
        => new(key.TmdbId, imdb, key.Type, key.Season, key.Episode, preset);

    private static PhantomCurrentSourceDto ToCurrentDto(MaterialisedStateRow state, MagnetCacheEntry? entry)
        => new()
        {
            Magnet = entry?.Magnet,
            InfoHash = entry?.InfoHash,
            Size = entry?.Size,
            Seeders = entry?.Seeders,
            Indexer = entry?.Indexer,
            StubPath = state.StubPath,
            FusePath = state.FusePath,
            MaterialisedAt = state.MaterialisedAt,
        };

    private static PhantomSourceCandidateDto ToCandidateDto(CandidateWithFailure candidate)
    {
        var validationRejected = IsValidationRejected(candidate.SourceRow, null);
        return new()
        {
            Magnet = candidate.Candidate.Magnet,
            InfoHash = candidate.Candidate.InfoHash,
            Size = candidate.Candidate.Size,
            Seeders = candidate.Candidate.Seeders,
            Indexer = candidate.Candidate.Indexer,
            Title = candidate.Candidate.Title,
            Rank = candidate.Rank,
            IsCurrent = candidate.IsCurrent,
            IsRejected = candidate.Failure is not null || validationRejected,
            FailureReason = candidate.Failure?.Reason ?? (validationRejected ? candidate.SourceRow?.ValidationReason ?? candidate.SourceRow?.ValidationStatus : null),
            RetryAfter = candidate.Failure?.RetryAfter ?? (validationRejected ? candidate.SourceRow?.ValidationExpiresAt : null),
        };
    }

    private static bool IsValidationRejected(SourceCandidateRow? row, PluginConfiguration? cfg)
    {
        if (row?.ValidationExpiresAt is null || row.ValidationExpiresAt.Value < DateTimeOffset.UtcNow)
        {
            return false;
        }

        if (cfg is not null && !string.Equals(row.ValidationPolicyVersion, cfg.SourceValidationPolicyVersion, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(row.ValidationStatus, "invalid", StringComparison.OrdinalIgnoreCase);
    }

    private static PhantomSourceOperationResult FromRejectMaterialisationOutcome(MaterialisationOutcome outcome)
        => outcome.Status switch
        {
            MaterialisationStatus.Success or MaterialisationStatus.Duplicate => Result(
                PhantomSourceOperationStatus.Success,
                "materialised",
                "Current source rejected; alternate source materialised"),
            MaterialisationStatus.AlreadyInProgress => Result(
                PhantomSourceOperationStatus.InFlight,
                "in_flight",
                "Current source rejected; materialisation already in flight"),
            _ => Result(
                PhantomSourceOperationStatus.Error,
                "materialise_failed",
                outcome.Error ?? "Current source rejected; alternate materialisation failed"),
        } with
        {
            Outcome = outcome,
        };

    private static PhantomSourceOperationResult Result(PhantomSourceOperationStatus status, string code, string message)
        => new()
        {
            Status = status,
            Code = code,
            Message = message,
        };

    private static bool TryResolveKey(string externalId, out SourceKey key)
    {
        key = new SourceKey(string.Empty, 0, string.Empty, null, null, ChannelItemId.Sentinel, ChannelItemId.Sentinel, string.Empty);
        if (!ChannelItemId.TryParse(externalId, out var parsed) || parsed.TmdbId is null)
        {
            return false;
        }

        string type;
        int? season;
        int? episode;
        string metadataType;
        switch (parsed.Kind)
        {
            case ChannelItemId.KindMovie:
                type = "movie";
                season = null;
                episode = null;
                metadataType = "movie";
                break;
            case ChannelItemId.KindEpisode:
                if (!parsed.Season.HasValue || !parsed.Episode.HasValue)
                {
                    return false;
                }

                type = "episode";
                season = parsed.Season;
                episode = parsed.Episode;
                metadataType = "series";
                break;
            default:
                return false;
        }

        var (sSentinel, eSentinel) = ChannelItemId.ToSentinels(season, episode);
        key = new SourceKey(externalId, parsed.TmdbId.Value, type, season, episode, sSentinel, eSentinel, metadataType);
        return true;
    }
}
