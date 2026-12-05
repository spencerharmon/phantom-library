using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>2026-12-05: catalogue loss and the user-facing 404s it causes must be logged as errors.</summary>
public sealed class CatalogueLossLoggingTests
{
    [Fact]
    public void MassRemoval_LogsOneErrorWhenBurstStarts_AndOneWhenItEnds()
    {
        var (monitor, ledger, log) = NewMonitor(threshold: 5);
        for (var i = 0; i < 8; i++)
        {
            monitor.OnItemRemoved(null, Removed(new Movie { Id = Guid.NewGuid(), Name = "M" + i, ChannelId = ChannelIds.Movies }));
        }

        monitor.OnItemRemoved(null, Removed(new Series { Id = Guid.NewGuid(), Name = "S", ChannelId = ChannelIds.Shows }));
        monitor.Evaluate(); // tick with 9 removals -> burst starts
        monitor.Evaluate(); // quiet tick, still inside the 60 s window -> no new log

        var started = Assert.Single(log.Errors);
        Assert.Contains("mass removal", started, StringComparison.Ordinal);
        Assert.Contains("8 Movie", started, StringComparison.Ordinal);
        Assert.Contains("1 Series", started, StringComparison.Ordinal);
        Assert.Equal(9, ledger.Count);

        for (var i = 0; i < 6; i++)
        {
            monitor.Evaluate(); // window drains
        }

        Assert.Equal(2, log.Errors.Count);
        Assert.Contains("ended", log.Errors[1], StringComparison.Ordinal);
        Assert.Contains("9 Phantom items removed", log.Errors[1], StringComparison.Ordinal);
    }

    [Fact]
    public void FewRemovals_AndNonPhantomItems_AreNotErrors()
    {
        var (monitor, ledger, log) = NewMonitor(threshold: 100);
        monitor.OnItemRemoved(null, Removed(new Movie { Id = Guid.NewGuid(), Name = "pruned", ChannelId = ChannelIds.Movies }));
        monitor.OnItemRemoved(null, Removed(new Movie { Id = Guid.NewGuid(), Name = "library movie", ChannelId = Guid.Empty }));
        monitor.Evaluate();

        Assert.Empty(log.Errors);
        Assert.Equal(1, ledger.Count); // only the Phantom item is remembered
    }

    [Fact]
    public void NotFoundRequestForRemovedPhantomItem_IsAnErrorNamingTheItem()
    {
        var ledger = new PhantomRemovalLedger();
        var id = Guid.Parse("6b14bddf-23d2-890c-1053-ea63caa7426b");
        ledger.RecordRemoved(id, "Season 1", "Season");
        var log = new CapturingLogger<MissingItemRequestLogger>();
        var mw = new MissingItemRequestLogger(_ => System.Threading.Tasks.Task.CompletedTask, ledger, log);

        Assert.Equal(("item", "removed_phantom"), mw.Inspect("GET", "/Users/b09b2ea2838e4a4892a5a78369493c8f/Items/6b14bddf23d2890c1053ea63caa7426b"));
        Assert.Equal(("playback_info", "removed_phantom"), mw.Inspect("POST", "/Items/6b14bddf-23d2-890c-1053-ea63caa7426b/PlaybackInfo"));
        Assert.Equal(("video_stream", "removed_phantom"), mw.Inspect("GET", "/Videos/6b14bddf23d2890c1053ea63caa7426b/stream.mkv"));

        Assert.Equal(3, log.Errors.Count);
        Assert.All(log.Errors, e => Assert.Contains("Season Season 1", e, StringComparison.Ordinal));
    }

    [Fact]
    public void NotFoundRequestForUnknownItem_IsAWarning_AndOtherRoutesAreIgnored()
    {
        var log = new CapturingLogger<MissingItemRequestLogger>();
        var mw = new MissingItemRequestLogger(_ => System.Threading.Tasks.Task.CompletedTask, new PhantomRemovalLedger(), log);

        Assert.Equal(("item", "unknown"), mw.Inspect("GET", "/Items/" + Guid.NewGuid().ToString("N")));
        Assert.Null(mw.Inspect("GET", "/web/index.html"));
        Assert.Null(mw.Inspect("GET", "/Items/not-a-guid"));

        Assert.Empty(log.Errors);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void Ledger_ForgetsRemovalsAfterRetention()
    {
        var now = DateTimeOffset.UtcNow;
        var ledger = new PhantomRemovalLedger(() => now);
        var id = Guid.NewGuid();
        ledger.RecordRemoved(id, "x", "Movie");
        Assert.True(ledger.TryGet(id, out _));

        now += PhantomRemovalLedger.Retention + TimeSpan.FromMinutes(1);
        Assert.False(ledger.TryGet(id, out _));
        ledger.Prune();
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public void ZeroSeries_ReachAListenerThatSubscribesLater()
    {
        _ = new PhantomRemovalLedger(); // constructor seeds before this listener exists
        var seen = new List<(string Name, long Value, string Tags)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Name.StartsWith("phantom_catalogue_", StringComparison.Ordinal) || inst.Name == "phantom_missing_item_requests_total")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
        {
            lock (seen)
            {
                seen.Add((inst.Name, value, string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
            }
        });
        listener.Start();

        PhantomRemovalLedger.SeedZeroSeries(); // what PhantomMetricsExporter does after subscribing

        Assert.Contains(seen, m => m.Name == "phantom_catalogue_items_removed_total" && m.Value == 0 && m.Tags == "type=Season");
        Assert.Contains(seen, m => m.Name == "phantom_catalogue_mass_removals_total" && m.Value == 0);
        Assert.Contains(seen, m => m.Name == "phantom_missing_item_requests_total" && m.Value == 0 && m.Tags == "route=item,cause=removed_phantom");
    }

    private static ItemChangeEventArgs Removed(BaseItem item) => new() { Item = item };

    private static (CatalogueRemovalMonitor Monitor, PhantomRemovalLedger Ledger, CapturingLogger<CatalogueRemovalMonitor> Log) NewMonitor(int threshold)
    {
        var ledger = new PhantomRemovalLedger();
        var log = new CapturingLogger<CatalogueRemovalMonitor>();
        var cfg = new PluginConfiguration { CatalogueMassRemovalThreshold = threshold };
        var monitor = new CatalogueRemovalMonitor(new Mock<ILibraryManager>().Object, ledger, log, () => cfg);
        return (monitor, ledger, log);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Errors { get; } = new();

        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
            else if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
