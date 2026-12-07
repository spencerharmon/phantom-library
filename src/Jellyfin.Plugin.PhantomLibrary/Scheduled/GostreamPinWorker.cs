using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

// Info hashes are canonically lower-case hex (bitmagnet's Hash20, gostream pin keys).
#pragma warning disable CA1308

/// <summary>
/// Pushes the info hashes of every materialised item to gostream's pin set
/// (<c>POST /api/library/pins</c>) every few minutes. Pinned torrents never idle out in gostream,
/// so their swarms stay connected and announced, and NAT'd seeders that find us via the DHT
/// minutes later can still connect: a materialised (favourited / in-progress / played) item
/// starts at full swarm speed instead of rediscovering peers on every play.
/// </summary>
public sealed class GostreamPinWorker : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly Regex FuseHashSuffix = new(@"_([0-9a-fA-F]{8})\.[A-Za-z0-9]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly PhantomDb _db;
    private readonly IGostreamClient _gostream;
    private readonly ILogger<GostreamPinWorker> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _lastPinned = -1;

    /// <summary>Initializes a new instance of the <see cref="GostreamPinWorker"/> class.</summary>
    /// <param name="db">Phantom state database.</param>
    /// <param name="gostream">gostream client.</param>
    /// <param name="logger">Logger.</param>
    public GostreamPinWorker(PhantomDb db, IGostreamClient gostream, ILogger<GostreamPinWorker> logger)
        : this(db, gostream, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal GostreamPinWorker(PhantomDb db, IGostreamClient gostream, ILogger<GostreamPinWorker> logger, Func<PluginConfiguration> configProvider)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _gostream = gostream ?? throw new ArgumentNullException(nameof(gostream));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null || _loop is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc />
    public void Dispose() => _cts?.Dispose();

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await PushAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Pushing materialised items' pins to gostream failed; retrying in {Interval}", Interval);
                }

                await Task.Delay(Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task<IReadOnlyCollection<string>> CollectAsync(CancellationToken ct)
    {
        var cfg = _configProvider();
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in new[] { "movie", "episode" })
        {
            foreach (var row in await _db.ListMaterialisedStateAsync(type, ct).ConfigureAwait(false))
            {
                var source = await _db.GetMaterialisedSourceAsync(row, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(source?.InfoHash))
                {
                    hashes.Add(source!.InfoHash.ToLowerInvariant());
                    continue;
                }

                var m = FuseHashSuffix.Match(row.FusePath ?? string.Empty);
                if (!m.Success)
                {
                    continue;
                }

                var candidates = await _db.ListSourceCandidatesAsync(row.TmdbId, row.Type, row.Season, row.Episode, cfg.SourcePickerPreset, includeExpired: true, ct).ConfigureAwait(false);
                var served = candidates.FirstOrDefault(c => c.InfoHash is { Length: 40 } h && h.EndsWith(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                if (served?.InfoHash is { } hash)
                {
                    hashes.Add(hash.ToLowerInvariant());
                }
            }
        }

        return hashes;
    }

    internal async Task PushAsync(CancellationToken ct)
    {
        var hashes = await CollectAsync(ct).ConfigureAwait(false);
        var pinned = await _gostream.SetPinsAsync(hashes, ct).ConfigureAwait(false);
        if (pinned != _lastPinned)
        {
            _logger.LogInformation("gostream pins: {Pinned} materialised torrents kept connected", pinned);
            _lastPinned = pinned;
        }
    }
}
