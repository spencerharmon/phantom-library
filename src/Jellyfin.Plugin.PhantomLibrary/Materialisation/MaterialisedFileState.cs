using System;
using System.Diagnostics.Metrics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// A persisted registration is not proof of a live file. Shared by playback,
/// materialisation and the periodic task; never removes gostream data or user data.
/// </summary>
internal static class MaterialisedFileState
{
    private static readonly Meter Meter = new(PhantomFlowMetrics.MeterName, "1.0.0");
    private static readonly Counter<long> Corrections = Meter.CreateCounter<long>("phantom_materialised_file_corrections_total");

    internal static string Resolve(MaterialisedStateRow row) => row.Type == "movie"
        ? GostreamPathResolver.ResolveMoviePath(row.FusePath)
        : GostreamPathResolver.ResolveEpisodePath(row.FusePath);

    internal static async Task<MaterialisedStateRow?> CheckAsync(
        PhantomDb db, MaterialisedStateRow? row, ILogger logger, string origin, CancellationToken ct)
    {
        if (row is null)
            return null;
        var path = Resolve(row);
        try
        {
            // File.Exists collapses permission/IO/FUSE errors into false. Only
            // ENOENT is evidence for deleting a registration. Other errors fail
            // the request/tick without turning a mount outage into mass eviction.
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
                return row;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        if (await db.DeleteMaterialisedStateIfMatchesAsync(row, ct).ConfigureAwait(false) == 1)
        {
            Corrections.Add(1, new("type", row.Type), new("origin", origin));
            logger.LogWarning("[MaterialisedFiles] corrected missing file: type={Type} tmdb={Tmdb} season={Season} episode={Episode} path={Path} materialisedAt={At} origin={Origin}",
                row.Type, row.TmdbId, row.Season, row.Episode, path, row.MaterialisedAt, origin);
            return null;
        }

        // A sibling may have replaced the observed registration while we stat'ed
        // its old path. Never delete that new binding or advertise an absent file.
        var current = await db.GetMaterialisedStateAsync(row.TmdbId, row.Type, row.Season, row.Episode, ct).ConfigureAwait(false);
        return current is not null && File.Exists(Resolve(current)) ? current : null;
    }
}
