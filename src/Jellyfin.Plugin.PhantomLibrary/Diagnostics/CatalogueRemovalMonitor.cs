using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Diagnostics;

/// <summary>
/// Makes Phantom catalogue loss visible (2026-12-05: one Home load made core delete ~29k Phantom
/// BaseItems and the only trace was INFO "Removing item" lines). Every removal of a Phantom
/// channel item is counted (<c>phantom_catalogue_items_removed_total</c>) and remembered in the
/// <see cref="PhantomRemovalLedger"/>; when removals within a minute reach
/// <see cref="PluginConfiguration.CatalogueMassRemovalThreshold"/> an ERROR is logged once per
/// burst (with a per-type breakdown and sample names) and again when the burst ends.
/// </summary>
public sealed class CatalogueRemovalMonitor : IHostedService, IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    private const int WindowTicks = 6; // 60 s sliding window

    private readonly ILibraryManager _libraryManager;
    private readonly PhantomRemovalLedger _ledger;
    private readonly ILogger<CatalogueRemovalMonitor> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly object _lock = new();
    private readonly Queue<int> _window = new();
    private Dictionary<string, int> _current = new(StringComparer.Ordinal);
    private Dictionary<string, int> _burstByType = new(StringComparer.Ordinal);
    private List<string> _burstSamples = new();
    private DateTimeOffset _burstStart;
    private bool _inBurst;
    private Timer? _timer;

    public CatalogueRemovalMonitor(ILibraryManager libraryManager, PhantomRemovalLedger ledger, ILogger<CatalogueRemovalMonitor> logger)
        : this(libraryManager, ledger, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal CatalogueRemovalMonitor(
        ILibraryManager libraryManager,
        PhantomRemovalLedger ledger,
        ILogger<CatalogueRemovalMonitor> logger,
        Func<PluginConfiguration> configProvider)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved += OnItemRemoved;
        _timer = new Timer(_ => Evaluate(), null, Tick, Tick);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    internal void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var item = e?.Item;
        if (item is null || (item.ChannelId != ChannelIds.Movies && item.ChannelId != ChannelIds.Shows))
        {
            return;
        }

        var type = item.GetBaseItemKind().ToString();
        _ledger.RecordRemoved(item.Id, item.Name, type);
        lock (_lock)
        {
            _current[type] = _current.GetValueOrDefault(type) + 1;
            if (_burstSamples.Count < 10)
            {
                _burstSamples.Add($"{type} \"{item.Name}\"");
            }
        }

        _logger.LogDebug("Phantom item removed by Jellyfin: {Type} {Name} ({Id})", type, item.Name, item.Id);
    }

    /// <summary>Close the current tick and log burst start/end. Called by the timer (and tests).</summary>
    internal void Evaluate()
    {
        var threshold = Math.Max(1, _configProvider().CatalogueMassRemovalThreshold);
        Dictionary<string, int> tick;
        lock (_lock)
        {
            tick = _current;
            _current = new Dictionary<string, int>(StringComparer.Ordinal);
            _window.Enqueue(tick.Values.Sum());
            while (_window.Count > WindowTicks)
            {
                _window.Dequeue();
            }

            foreach (var (type, n) in tick)
            {
                _burstByType[type] = _burstByType.GetValueOrDefault(type) + n;
            }

            var inWindow = _window.Sum();
            if (!_inBurst && inWindow >= threshold)
            {
                _inBurst = true;
                _burstStart = DateTimeOffset.UtcNow;
                PhantomRemovalLedger.RecordMassRemoval();
                _logger.LogError(
                    "Phantom catalogue mass removal: Jellyfin removed {Count} Phantom items in the last minute ({Breakdown}); e.g. {Samples}. Open detail pages and playback of these items will fail until they are re-created.",
                    inWindow,
                    Describe(_burstByType),
                    string.Join(", ", _burstSamples));
            }
            else if (_inBurst && tick.Count == 0 && _window.All(n => n == 0))
            {
                _logger.LogError(
                    "Phantom catalogue mass removal ended after {Duration}: {Total} Phantom items removed ({Breakdown}).",
                    DateTimeOffset.UtcNow - _burstStart,
                    _burstByType.Values.Sum(),
                    Describe(_burstByType));
                _inBurst = false;
            }

            if (!_inBurst && _window.All(n => n == 0))
            {
                _burstByType = new Dictionary<string, int>(StringComparer.Ordinal);
                _burstSamples = new List<string>();
            }
        }

        _ledger.Prune();
    }

    private static string Describe(Dictionary<string, int> byType)
        => string.Join(", ", byType.OrderByDescending(k => k.Value).Select(k => $"{k.Value} {k.Key}"));
}
