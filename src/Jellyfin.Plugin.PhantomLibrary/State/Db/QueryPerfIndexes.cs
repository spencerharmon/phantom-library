using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Jellyfin.Plugin.PhantomLibrary.State.Db;

/// <summary>
/// PostgreSQL additive indexes for hot background queries (expand-only; applied once, both
/// colours safe). idx_availability_available_walk: the magnet-cache background sweep walks
/// status='available' rows in (tmdb, season, episode) order; without it every tick scanned the
/// whole primary key (~2.1M rows, 0.5 s) filtering status.
/// </summary>
internal static class QueryPerfIndexes
{
    internal const string Name = "query_perf_indexes_v1";

    internal static readonly string[] Statements =
    {
        "CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_availability_available_walk ON availability_items (tmdb_id, season, episode, type) WHERE status='available';",
    };

    internal static Task<bool> ExpandAsync(NpgsqlConnection connection, CancellationToken ct) =>
        SchemaExpandMigrator.ApplyAsync(connection, Name, Statements, ct);
}
