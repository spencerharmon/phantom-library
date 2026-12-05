using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;

namespace Jellyfin.Plugin.PhantomLibrary.Diagnostics;

/// <summary>
/// Remembers recently removed Phantom channel BaseItems (id → name/type/time) so a later
/// request for one of them can be logged as "the user hit an item the server deleted", and
/// owns the catalogue-loss metrics. Bounded: entries expire after <see cref="Retention"/> and the
/// ledger never holds more than <see cref="MaxEntries"/> ids.
/// </summary>
public sealed class PhantomRemovalLedger
{
    /// <summary>How long a removal is remembered.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    /// <summary>Upper bound on remembered ids.</summary>
    public const int MaxEntries = 200_000;

    private static readonly Meter Meter = new(PhantomFlowMetrics.MeterName, "1.0.0");

    private static readonly Counter<long> Removed = Meter.CreateCounter<long>(
        "phantom_catalogue_items_removed_total",
        unit: "{item}",
        description: "Phantom channel BaseItems removed by Jellyfin, by item type.");

    private static readonly Counter<long> MassRemovals = Meter.CreateCounter<long>(
        "phantom_catalogue_mass_removals_total",
        unit: "{burst}",
        description: "Bursts in which Jellyfin removed at least the configured threshold of Phantom items within a minute.");

    private static readonly Counter<long> MissingRequests = Meter.CreateCounter<long>(
        "phantom_missing_item_requests_total",
        unit: "{request}",
        description: "Item/playback API requests that returned 404, by route and cause (removed_phantom|unknown).");

    private static readonly Prometheus.Counter RemovedProm = Prometheus.Metrics.CreateCounter(
        "phantom_catalogue_items_removed_total",
        "Phantom channel BaseItems removed by Jellyfin, by item type.",
        new Prometheus.CounterConfiguration { LabelNames = new[] { "type" } });

    private static readonly Prometheus.Counter MassRemovalsProm = Prometheus.Metrics.CreateCounter(
        "phantom_catalogue_mass_removals_total",
        "Bursts in which Jellyfin removed at least the configured threshold of Phantom items within a minute.");

    private static readonly Prometheus.Counter MissingRequestsProm = Prometheus.Metrics.CreateCounter(
        "phantom_missing_item_requests_total",
        "Item/playback API requests that returned 404, by route and cause (removed_phantom|unknown).",
        new Prometheus.CounterConfiguration { LabelNames = new[] { "route", "cause" } });

    private static readonly string[] ItemTypes = { "Movie", "Series", "Season", "Episode", "Folder" };
    private static readonly string[] Routes = { "item", "playback_info", "video_stream", "audio_stream", "shows" };
    private static readonly string[] Causes = { "removed_phantom", "unknown" };

    private readonly ConcurrentDictionary<Guid, RemovedItem> _items = new();
    private readonly Func<DateTimeOffset> _clock;

    public PhantomRemovalLedger()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    internal PhantomRemovalLedger(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        SeedZeroSeries();
    }

    /// <summary>
    /// Publish every counter series at 0 (idempotent; never resets counts). An alert on
    /// increase() needs a previous sample; a series born at 1 makes the FIRST removal / 404 after
    /// a restart — the case that matters most — invisible to it. Synchronous OTel measurements are
    /// not replayed to listeners that subscribe later, so <see cref="PhantomMetricsExporter"/> calls
    /// this again right after its provider subscribes (same as SeedPlaybackOutcomes).
    /// </summary>
    public static void SeedZeroSeries()
    {
        foreach (var type in ItemTypes)
        {
            Removed.Add(0, new KeyValuePair<string, object?>("type", type));
            RemovedProm.WithLabels(type);
        }

        MassRemovals.Add(0);
        foreach (var route in Routes)
        {
            foreach (var cause in Causes)
            {
                MissingRequests.Add(0, new KeyValuePair<string, object?>("route", route), new KeyValuePair<string, object?>("cause", cause));
                MissingRequestsProm.WithLabels(route, cause);
            }
        }
    }

    /// <summary>Gets the number of remembered removals.</summary>
    public int Count => _items.Count;

    /// <summary>Record one removed Phantom item.</summary>
    public void RecordRemoved(Guid id, string? name, string type)
    {
        var now = _clock();
        _items[id] = new RemovedItem(name ?? string.Empty, type, now);
        Removed.Add(1, new KeyValuePair<string, object?>("type", type));
        RemovedProm.WithLabels(type).Inc();
        if (_items.Count > MaxEntries)
        {
            Prune(force: true);
        }
    }

    /// <summary>Look up a remembered removal.</summary>
    public bool TryGet(Guid id, out RemovedItem item)
    {
        if (_items.TryGetValue(id, out item!) && _clock() - item.RemovedAt <= Retention)
        {
            return true;
        }

        item = default!;
        return false;
    }

    /// <summary>Drop expired entries (and, when <paramref name="force"/>, the oldest beyond the cap).</summary>
    public void Prune(bool force = false)
    {
        var cutoff = _clock() - Retention;
        foreach (var kv in _items)
        {
            if (kv.Value.RemovedAt < cutoff)
            {
                _items.TryRemove(kv.Key, out _);
            }
        }

        if (force && _items.Count > MaxEntries)
        {
            foreach (var kv in _items.OrderBy(k => k.Value.RemovedAt).Take(_items.Count - MaxEntries))
            {
                _items.TryRemove(kv.Key, out _);
            }
        }
    }

    internal static void RecordMassRemoval()
    {
        MassRemovals.Add(1);
        MassRemovalsProm.Inc();
    }

    internal static void RecordMissingRequest(string route, string cause)
    {
        MissingRequests.Add(1, new KeyValuePair<string, object?>("route", route), new KeyValuePair<string, object?>("cause", cause));
        MissingRequestsProm.WithLabels(route, cause).Inc();
    }

}

/// <summary>A Phantom item removal remembered by <see cref="PhantomRemovalLedger"/>.</summary>
public sealed record RemovedItem(string Name, string Type, DateTimeOffset RemovedAt);
