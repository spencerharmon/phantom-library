using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

/// <summary>Reconcile registrations independently of optional idle eviction.</summary>
public sealed class MaterialisedFilesTask : IScheduledTask
{
    private readonly PhantomDb _db;
    private readonly ChannelStateProvider _state;
    private readonly IChannelItemRefreshManager _refresh;
    private readonly ILogger<MaterialisedFilesTask> _logger;

    public MaterialisedFilesTask(PhantomDb db, ChannelStateProvider state,
        IChannelItemRefreshManager refresh, ILogger<MaterialisedFilesTask> logger)
    {
        _db = db;
        _state = state;
        _refresh = refresh;
        _logger = logger;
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
                var movie = type == "movie";
                var kind = movie ? ChannelStateProvider.KindMovies : ChannelStateProvider.KindShows;
                var id = movie ? ChannelItemId.ForMovie(row.TmdbId) : ChannelItemId.ForEpisode(row.TmdbId, row.Season, row.Episode);
                _state.BumpDataVersion(kind);
                await _refresh.RefreshChannelItemAsync(ChannelIds.For(kind), id.Encode(), new ChannelItemRefreshOptions
                {
                    ForceUpdate = true,
                    ForceProbe = false,
                    InvalidateMediaInfoCache = true,
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        progress.Report(100);
    }
}
