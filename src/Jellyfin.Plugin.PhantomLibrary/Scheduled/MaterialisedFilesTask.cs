using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

/// <summary>Reconcile registrations independently of optional idle eviction.</summary>
public sealed class MaterialisedFilesTask : IScheduledTask
{
    private readonly PhantomDb _db;
    private readonly MaterialisedItemRecovery _recovery;
    private readonly ILogger<MaterialisedFilesTask> _logger;

    public MaterialisedFilesTask(PhantomDb db, MaterialisedItemRecovery recovery, ILogger<MaterialisedFilesTask> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "Phantom Library — Reconcile Materialised Files";
    public string Key => "PhantomLibrary.MaterialisedFiles";
    public string Description => "Correct missing gostream files so the next play transparently materialises again.";
    public string Category => "Phantom Library";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromMinutes(5).Ticks },
    };

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        foreach (var type in new[] { "movie", "episode" })
        {
            var rows = await _db.ListMaterialisedStateAsync(type, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var live = await MaterialisedFileState.CheckAsync(_db, row, _logger, "reconcile", cancellationToken).ConfigureAwait(false);
                if (live is not null)
                    continue;
                // Same rebuild as PlaybackInfo access: the BaseItem must stop
                // advertising the dead file, not only the registration row.
                await _recovery.RefreshAsync(row, cancellationToken).ConfigureAwait(false);
            }
        }
        progress.Report(100);
    }
}
