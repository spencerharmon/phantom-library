using System;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.State.Db;

namespace Jellyfin.Plugin.PhantomLibrary.State;

/// <summary>
/// p0-intent-bounded-probing. Availability probing is bounded useful work
/// driven by intent, not a pre-probe of every catalogue episode/movie.
///
/// Tiers, encoded in EXISTING columns (no schema change, no new index):
/// <list type="bullet">
/// <item><b>user</b>: <c>priority &gt;= 100</c> — playback/details/materialise/
///   favourite/series-open touched. Never evicted; normal TTL re-entry.</item>
/// <item><b>background admitted</b>: <c>priority = 1</c> and never checked —
///   the outstanding background backlog. Producers admit only while the
///   per-type outstanding count is below the configured budget.</item>
/// <item><b>checked</b>: any priority, <c>checked_at</c> set — the visible /
///   TTL cohort (available rows re-enter on TTL; negatives age out).</item>
/// <item><b>dormant</b>: <c>next_check_at &gt;= DormantDue</c> — retained
///   catalogue record, never due, NOT outstanding work. Search still emits it
///   (search reads <c>tmdb_metadata</c>), browse never did (unprobed).</item>
/// </list>
/// The PostgreSQL claim index orders by <c>claim_due</c>; a dormant row's
/// <c>claim_due</c> is in 2038, so it is never inside a claim range.
/// </summary>
public sealed partial class PhantomDb
{
    /// <summary>
    /// next_check_at of a dormant row. <c>next_check_at</c> is INTEGER (int4)
    /// on PostgreSQL, so this is the largest representable value.
    /// </summary>
    public const long DormantDue = int.MaxValue;

    /// <summary>Priority of a producer-admitted, not-yet-checked background row.</summary>
    public const int BackgroundAdmittedPriority = 1;

    /// <summary>Default per-type outstanding background budget.</summary>
    public const int DefaultBackgroundBudgetPerType = 500;

    /// <summary>
    /// Bumped whenever the intent eviction rules change. Folded into the
    /// rescheduler's persisted sweep key (NOT the per-row probe policy hash),
    /// so a deploy runs exactly one gradual, resumable, indexed sweep that
    /// evicts the legacy never-checked background backlog.
    /// </summary>
    public const string IntentPolicyVersion = "intent-v1";

    private const string SeriesOpenMarkerPrefix = "availability.series_open.";
    private static readonly TimeSpan SeriesOpenMarkerTtl = TimeSpan.FromDays(1);

    internal static string ReschedulePolicyKey(string probePolicy) => probePolicy + "|" + IntentPolicyVersion;

    /// <summary>
    /// Outstanding background backlog for one type, capped at <paramref name="cap"/>
    /// (the COUNT never reads more than <paramref name="cap"/> index entries).
    /// Rides <c>idx_availability_priority_due(priority,status,next_check_at,...)</c>.
    /// </summary>
    internal static async Task<int> CountOutstandingBackgroundAsync(DbConnection conn, DbTransaction? tx, string type, int cap, CancellationToken ct)
    {
        if (cap <= 0)
        {
            return 0;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT COUNT(*) FROM (SELECT 1 FROM availability_items
            WHERE priority=@admitted AND status='unknown' AND next_check_at < @dormant
              AND checked_at IS NULL AND type=@type LIMIT @cap) budget;";
        cmd.AddWithValue("@admitted", BackgroundAdmittedPriority);
        cmd.AddWithValue("@dormant", DormantDue);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@cap", cap);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Re-admit an EXISTING dormant, never-checked, background row that a
    /// producer sighted again (e.g. it is trending again). Exact primary key.
    /// </summary>
    internal static async Task<int> ReadmitDormantAsync(DbConnection conn, DbTransaction tx, int tmdbId, string type, int season, int episode, long now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE availability_items SET priority=@admitted, next_check_at=@now
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
              AND next_check_at >= @dormant AND checked_at IS NULL AND priority=0
              AND (lease_until IS NULL OR lease_until < @now);";
        cmd.AddWithValue("@admitted", BackgroundAdmittedPriority);
        cmd.AddWithValue("@now", now);
        cmd.AddWithValue("@dormant", DormantDue);
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A user opened a series (or one of its seasons). Promote at most
    /// <paramref name="limit"/> episodes to <see cref="UserActivityPriority"/>:
    /// the opened season first, then real seasons, specials last. Never-checked
    /// or dormant rows become due now; rows with a valid TTL keep their TTL.
    /// A series with no episode rows yet gets a one-day open marker (applied
    /// when its expansion completes) and its expansion is made due now —
    /// bounded per open, never the whole catalogue. Returns rows promoted.
    /// </summary>
    public async Task<int> PromoteSeriesOpenAsync(int seriesTmdbId, int? season, int limit, DateTimeOffset now, CancellationToken ct)
    {
        limit = Math.Max(1, limit);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var promoted = await PromoteSeriesEpisodesInTransactionAsync(conn, tx, seriesTmdbId, season, limit, now, ct).ConfigureAwait(false);
            if (promoted == 0 && !await SeriesHasEpisodeRowsAsync(conn, tx, seriesTmdbId, ct).ConfigureAwait(false))
            {
                await SetMetaInTransactionAsync(conn, tx, SeriesOpenMarkerPrefix + seriesTmdbId.ToString(CultureInfo.InvariantCulture),
                    now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + ":" + (season ?? -1).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO series_expansion_state
                    (series_tmdb_id, next_expand_at) VALUES (@tmdb,0);");
                cmd.AddWithValue("@tmdb", seriesTmdbId);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                {
                    await using var due = conn.CreateCommand();
                    due.Transaction = tx;
                    due.CommandText = "UPDATE series_expansion_state SET next_expand_at=0 WHERE series_tmdb_id=@tmdb AND last_expanded_at IS NULL;";
                    due.AddWithValue("@tmdb", seriesTmdbId);
                    await due.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return promoted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<bool> SeriesHasEpisodeRowsAsync(DbConnection conn, DbTransaction tx, int seriesTmdbId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM availability_items WHERE tmdb_id=@tmdb AND type='episode' LIMIT 1;";
        cmd.AddWithValue("@tmdb", seriesTmdbId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not (null or DBNull);
    }

    private static async Task<int> PromoteSeriesEpisodesInTransactionAsync(DbConnection conn, DbTransaction tx, int seriesTmdbId, int? season, int limit, DateTimeOffset now, CancellationToken ct)
    {
        // Primary key (tmdb_id,type,...) bounds the candidate set to one series.
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE availability_items SET
                priority=@user,
                next_check_at=CASE WHEN checked_at IS NULL OR next_check_at >= @dormant THEN @now ELSE next_check_at END
            WHERE tmdb_id=@tmdb AND type='episode'
              AND EXISTS (SELECT 1 FROM (
                    SELECT season AS s, episode AS e FROM availability_items
                    WHERE tmdb_id=@tmdb AND type='episode'
                    ORDER BY CASE WHEN season=@season THEN 0 WHEN season>0 THEN 1 ELSE 2 END, season, episode
                    LIMIT @limit) chosen
                  WHERE chosen.s=availability_items.season AND chosen.e=availability_items.episode)
              AND (priority < @user OR checked_at IS NULL OR next_check_at >= @dormant);";
        cmd.AddWithValue("@user", UserActivityPriority);
        cmd.AddWithValue("@dormant", DormantDue);
        // claim_due < now is strict: one second in the past makes the opened
        // episodes claimable in the SAME second (otherwise background buckets
        // win every claim for up to a second after the open).
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds() - 1);
        cmd.AddWithValue("@tmdb", seriesTmdbId);
        cmd.AddWithValue("@season", season ?? int.MinValue);
        cmd.AddWithValue("@limit", limit);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Called inside <see cref="CompleteSeriesExpansionAsync"/>'s transaction:
    /// a series opened before its episodes existed gets its bounded open
    /// promotion now. Stale (&gt;1 day) or absent markers do nothing.
    /// </summary>
    private static async Task<int> ApplySeriesOpenMarkerAsync(DbConnection conn, DbTransaction tx, int seriesTmdbId, int limit, DateTimeOffset now, CancellationToken ct)
    {
        var key = SeriesOpenMarkerPrefix + seriesTmdbId.ToString(CultureInfo.InvariantCulture);
        string? raw;
        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT value FROM plugin_meta WHERE key=@k;";
            read.AddWithValue("@k", key);
            raw = await read.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }

        if (raw is null)
        {
            return 0;
        }

        await using (var delete = conn.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM plugin_meta WHERE key=@k;";
            delete.AddWithValue("@k", key);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var parts = raw.Split(':');
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var at)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
            || now - DateTimeOffset.FromUnixTimeSeconds(at) > SeriesOpenMarkerTtl)
        {
            return 0;
        }

        return await PromoteSeriesEpisodesInTransactionAsync(conn, tx, seriesTmdbId, season < 0 ? null : season, Math.Max(1, limit), now, ct).ConfigureAwait(false);
    }

    public async Task<AvailabilityIntentCounts> CountAvailabilityIntentAsync(string type, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*),
              COALESCE(SUM(CASE WHEN next_check_at >= @dormant THEN 1 ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN next_check_at < @dormant THEN 1 ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN next_check_at < @dormant AND checked_at IS NULL AND priority < @user THEN 1 ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN priority >= @user THEN 1 ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN next_check_at <= @now THEN 1 ELSE 0 END),0)
            FROM availability_items WHERE type=@type;";
        cmd.AddWithValue("@dormant", DormantDue);
        cmd.AddWithValue("@user", UserActivityPriority);
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
        cmd.AddWithValue("@type", type);
        cmd.CommandTimeout = 600;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await r.ReadAsync(ct).ConfigureAwait(false);
        long L(int i) => Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
        return new AvailabilityIntentCounts(type, L(0), L(1), L(2), L(3), L(4), L(5));
    }
}

/// <summary>Diagnostic intent-tier counts (tests/evidence; full scans, never on a hot path).</summary>
public sealed record AvailabilityIntentCounts(string Type, long Total, long Dormant, long Eligible, long OutstandingBackground, long User, long DueNow);
