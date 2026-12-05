using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Sources;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

public enum MaterialiseTrigger
{
    Favourite,
    Play,
    Autopilot,
    PreResolve,
    Manual,
}

public enum MaterialisationStatus
{
    Success,
    Unavailable,
    Duplicate,
    AlreadyInProgress,
    Error,
}

public sealed record MaterialisationOutcome
{
    public required MaterialisationStatus Status { get; init; }
    public string? FusePath { get; init; }
    public string? StubPath { get; init; }
    public string? Error { get; init; }

    public static MaterialisationOutcome Success(string fusePath, string stubPath)
        => new()
        {
            Status = MaterialisationStatus.Success,
            FusePath = fusePath,
            StubPath = stubPath,
        };

    public static MaterialisationOutcome Duplicate { get; } = new()
    {
        Status = MaterialisationStatus.Duplicate,
    };

    public static MaterialisationOutcome AlreadyInProgress { get; } = new()
    {
        Status = MaterialisationStatus.AlreadyInProgress,
    };

    /// <summary>
    /// A typed "known unavailable" outcome: the item is negative-cached by a
    /// live <c>unavailable_marker</c> (a prior materialise found no usable
    /// source), so this attempt was skipped without searching. Distinct from
    /// <see cref="ErrorResult"/> so consumers classify it structurally — the
    /// playback-outcome metric records <c>availability_abstain</c> (never the
    /// catch-all <c>plugin_host_error</c>), the API answers 422, and the item
    /// action reports code <c>unavailable</c>. <paramref name="message"/> keeps
    /// the human-readable reason (including the marker expiry).
    /// </summary>
    public static MaterialisationOutcome UnavailableResult(string message)
        => new()
        {
            Status = MaterialisationStatus.Unavailable,
            Error = message,
        };

    public static MaterialisationOutcome ErrorResult(string message)
        => new()
        {
            Status = MaterialisationStatus.Error,
            Error = message,
        };
}

public enum MaterialisationLifecyclePhase
{
    Queued,
    Started,
    Finished,
}

public sealed record MaterialisationLifecycleEvent(
    Guid ItemId,
    MaterialisationLifecyclePhase Phase,
    MaterialisationOutcome? Outcome);

/// <summary>
/// Materialise a phantom channel item into a real gostream-backed
/// MediaSource. Two entry points:
/// <list type="bullet">
///   <item>The tuple form (<see cref="MaterialiseAsync(int, string, int?, int?, MaterialiseTrigger, CancellationToken)"/>)
///   takes channel-arch primary keys directly; preferred for plugin-internal
///   callers that already know the tmdb id (autopilot, queue, listeners).</item>
///   <item>The Guid form
///   (<see cref="MaterialiseAsync(Guid, MaterialiseTrigger, CancellationToken)"/>)
///   resolves a Jellyfin BaseItem into channel-id form and dispatches to
///   the tuple path. Retained for the existing
///   <c>MaterialisationQueue</c>-driven user-trigger flow.</item>
/// </list>
/// </summary>
public interface IMaterialiser
{
    event EventHandler<MaterialisationLifecycleEvent>? LifecycleChanged;

    Task<MaterialisationOutcome> MaterialiseAsync(
        Guid jellyfinItemId,
        MaterialiseTrigger trigger,
        CancellationToken ct);

    Task<MaterialisationOutcome> MaterialiseAsync(
        int tmdbId,
        string type,
        int? season,
        int? episode,
        MaterialiseTrigger trigger,
        CancellationToken ct);

    Task<MaterialisationOutcome> MaterialiseAsync(
        int tmdbId,
        string type,
        int? season,
        int? episode,
        MagnetCandidate selectedCandidate,
        MaterialiseTrigger trigger,
        CancellationToken ct);

    /// <summary>
    /// Re-checks the source an already-materialised item is actually served from against the
    /// CURRENT validation policy and replaces it (re-materialise from the best valid candidate)
    /// when it no longer passes. A materialised item is otherwise never re-evaluated.
    /// </summary>
    Task<MaterialisedSourceVerdict> ReverifyMaterialisedSourceAsync(State.MaterialisedStateRow row, CancellationToken ct)
        => Task.FromResult(MaterialisedSourceVerdict.Unknown);
}

/// <summary>Result of <see cref="IMaterialiser.ReverifyMaterialisedSourceAsync"/>.</summary>
public enum MaterialisedSourceVerdict
{
    /// <summary>The served source passes the current policy.</summary>
    Kept,

    /// <summary>The served source failed and the item was re-materialised from another candidate.</summary>
    Replaced,

    /// <summary>The served source failed; no other candidate could be materialised (state cleared).</summary>
    ReplaceFailed,

    /// <summary>Could not be judged (no candidate row for the served hash, transient validation error).</summary>
    Unknown,
}
