using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// Re-verifies the source of every materialised item in the background. Source selection is
/// re-evaluated whenever validation rules change (policy version bump) but a materialised item
/// kept serving whatever it was first materialised from — a 50-film pack serving the wrong film,
/// a dubbed release picked before the audio rule existed — and was shown to users as playable.
/// Each pass walks materialised_state and asks the materialiser to re-verify each item's served
/// source; a failing source is replaced by the best currently-valid candidate.
/// </summary>
public sealed class MaterialisedSourceAuditor : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PassInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan PerItemPause = TimeSpan.FromSeconds(2);

    private readonly PhantomDb _db;
    private readonly IMaterialiser _materialiser;
    private readonly ILogger<MaterialisedSourceAuditor> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Initializes a new instance of the <see cref="MaterialisedSourceAuditor"/> class.</summary>
    /// <param name="db">Phantom state database.</param>
    /// <param name="materialiser">Materialiser that re-verifies and replaces sources.</param>
    /// <param name="logger">Logger.</param>
    public MaterialisedSourceAuditor(PhantomDb db, IMaterialiser materialiser, ILogger<MaterialisedSourceAuditor> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _materialiser = materialiser ?? throw new ArgumentNullException(nameof(materialiser));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
                await RunPassAsync(ct).ConfigureAwait(false);
                await Task.Delay(PassInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task RunPassAsync(CancellationToken ct)
    {
        int kept = 0, replaced = 0, failed = 0, unknown = 0;
        foreach (var type in new[] { "movie", "episode" })
        {
            var rows = await _db.ListMaterialisedStateAsync(type, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                MaterialisedSourceVerdict verdict;
                try
                {
                    verdict = await _materialiser.ReverifyMaterialisedSourceAsync(row, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Re-verifying materialised {Type}/{Tmdb} s{Season}e{Episode} failed", row.Type, row.TmdbId, row.Season, row.Episode);
                    verdict = MaterialisedSourceVerdict.Unknown;
                }

                switch (verdict)
                {
                    case MaterialisedSourceVerdict.Kept: kept++; break;
                    case MaterialisedSourceVerdict.Replaced: replaced++; break;
                    case MaterialisedSourceVerdict.ReplaceFailed: failed++; break;
                    default: unknown++; break;
                }

                await Task.Delay(PerItemPause, ct).ConfigureAwait(false);
            }
        }

        _logger.LogInformation(
            "Materialised source audit: {Kept} kept, {Replaced} replaced, {Failed} rejected with no replacement, {Unknown} not judged",
            kept, replaced, failed, unknown);
    }
}
