using System;
using System.Data;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.State.Db;
using Npgsql;

namespace Jellyfin.Plugin.PhantomLibrary.State;

public sealed record MagnetCacheKey(int? TmdbId, string? ImdbId, string Type, int? Season, int? Episode, string Preset);

public sealed record MagnetCacheEntry
{
    public required string Magnet { get; init; }
    public required string InfoHash { get; init; }
    public required long Size { get; init; }
    public required int Seeders { get; init; }
    public required string Indexer { get; init; }
    public required DateTimeOffset CachedAt { get; init; }
    public required TimeSpan Ttl { get; init; }
    public required string Source { get; init; } // "eager" | "user"
}

public sealed record UnavailableKey(int? TmdbId, string? ImdbId, string Type, int? Season, int? Episode);

public sealed record MagnetFailureKey(int? TmdbId, string? ImdbId, string Type, int? Season, int? Episode, string Preset, string Magnet);

public sealed record MagnetFailureEntry
{
    public required string InfoHash { get; init; }
    public required string Reason { get; init; }
    public required DateTimeOffset FailedAt { get; init; }
    public required DateTimeOffset RetryAfter { get; init; }
    public string ValidationPolicyVersion { get; init; } = "legacy";
}

public sealed record SourceCandidateRow(
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string Preset,
    string Magnet,
    string InfoHash,
    string Indexer,
    string Title,
    int? Seeders,
    long? Size,
    int Rank,
    string Source,
    DateTimeOffset FetchedAt,
    DateTimeOffset ExpiresAt,
    string ValidationStatus = "unknown",
    string? ValidationReason = null,
    DateTimeOffset? ValidatedAt = null,
    DateTimeOffset? ValidationExpiresAt = null,
    long? ValidationDurationMs = null,
    string ValidationPolicyVersion = "unknown",
    long? SelectedFileId = null,
    string? SelectedFilePath = null,
    long? SelectedFileSize = null);


public sealed record SourceCandidateValidationUpdate(
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string Preset,
    string Magnet,
    string ValidationStatus,
    string? ValidationReason,
    DateTimeOffset? ValidatedAt,
    DateTimeOffset? ValidationExpiresAt,
    long? ValidationDurationMs,
    string ValidationPolicyVersion,
    long? SelectedFileId,
    string? SelectedFilePath,
    long? SelectedFileSize);

/// <summary>
/// A row of the <c>magnet_cache_jobs</c> queue (p6-magnet-cache-store): a
/// request to build/refresh the magnet cache for one phantom item, at a
/// given priority, claimed by a builder in priority order.
/// </summary>
public sealed record MagnetCacheJobRow(
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string Preset,
    string Status,
    int Priority,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset UpdatedAt,
    string? LeaseOwner,
    DateTimeOffset? LeaseUntil,
    int AttemptCount,
    string? LastError,
    int? CandidateCount);

public sealed record BulkMaterialiseRequestRow(
    string RequestId,
    string UserId,
    string ParentExternalId,
    string ParentKind,
    int TmdbId,
    int Season,
    string Trigger,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset UpdatedAt,
    string? LastError,
    DateTimeOffset? LastUnfavoritedAt,
    int Generation);

public sealed record BulkMaterialiseItemRow(
    string RequestId,
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string Status,
    int Generation,
    string? ClaimToken,
    int Attempts,
    DateTimeOffset NextRunAt,
    DateTimeOffset UpdatedAt,
    string? LastError);

/// <summary>
/// Row of the <c>discovery_cache</c> table. Movies and series only;
/// season/episode level discovery is not tracked here (those come
/// from TMDB on-demand during channel-folder browse).
/// </summary>
public sealed record DiscoveryCacheRow(
    int TmdbId,
    string Type,
    DateTimeOffset DiscoveredAt,
    DateTimeOffset LastRefreshed);

public sealed record CatalogueHitWriteResult(int Seen, int Inserted, int MetadataInserted, int MetadataSkipped, int AvailabilityInserted, int SeriesExpansionInserted);

public sealed record AvailabilityItemRow(
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string Status,
    DateTimeOffset? CheckedAt,
    DateTimeOffset NextCheckAt,
    string? CandidateMagnet,
    string? CandidateInfoHash,
    long? CandidateSize,
    int? CandidateSeeders,
    string? CandidateIndexer,
    string? CandidateSource,
    int ProbeGeneration,
    string? LeaseOwner,
    int AttemptCount = 0,
    int NegativeStreak = 0);

public sealed record VisibleMovieRow(
    TmdbMetadataRow Metadata,
    MaterialisedStateRow? Materialised,
    AvailabilityItemRow? Availability);

public sealed record VisibleSeriesRow(TmdbMetadataRow Metadata, int AvailableEpisodeCount, int MaterialisedEpisodeCount);

/// <summary>An available item whose candidate infohash needs a (re)measurement of its DHT swarm.</summary>
public sealed record SwarmHealthDueItem(int TmdbId, string Type, int Season, int Episode, string InfoHash);

/// <summary>One DHT swarm measurement for a candidate infohash (ROI Priority 0.5).</summary>
public sealed record SwarmHealthMeasurement(string InfoHash, int TmdbId, string Type, int Season, int Episode, int DhtPeers, DateTimeOffset CheckedAt);

public sealed record VisibleSeasonRow(int SeriesTmdbId, int Season, int AvailableEpisodeCount, int MaterialisedEpisodeCount);

public sealed record SeasonAvailabilitySummary(int KnownCount, int PlayableCount, int UnknownCount, int UnavailableCount);

public sealed record DueSeriesExpansionRow(int SeriesTmdbId, int ProbeGeneration, string LeaseOwner);

/// <summary>
/// Row of the <c>materialised_state</c> table. <c>Season</c> and
/// <c>Episode</c> use the <c>-1</c> sentinel for movies (per critic v2
/// BLOCKER 3 — SQLite treats NULL as distinct in UNIQUE/PK, so we use
/// a real integer sentinel instead). Callers above the DB layer pass
/// <c>null</c> for movies and the <see cref="ChannelItemId"/> codec
/// converts at the boundary.
/// </summary>
public sealed record MaterialisedStateRow(
    int TmdbId,
    string Type,
    int Season,
    int Episode,
    string StubPath,
    string FusePath,
    DateTimeOffset MaterialisedAt);

/// <summary>
/// Row of the <c>tmdb_external_ids</c> table. <see cref="ImdbId"/>
/// nullable: a row with null ImdbId is a negative-cache entry (TMDB
/// returned no external IMDb id) — the TTL window is interpreted by
/// the resolver layer, not by the DB.
/// </summary>
public sealed record TmdbExternalIdRow(string? ImdbId, DateTimeOffset FetchedAt);

/// <summary>
/// Row of the <c>tmdb_metadata</c> table. Per-(tmdb_id, type) cached
/// metadata used to synthesise <c>ChannelItemInfo</c>s in the channel
/// browse pipeline without re-hitting TMDB on every render. Warmed by
/// <c>DiscoveryRefreshTask</c> for every (tmdb_id, type) it discovers.
/// </summary>
public sealed record TmdbMetadataRow(
    int TmdbId,
    string Type,
    string Title,
    int? Year,
    string? Overview,
    string? PosterUrl,
    string? BackdropUrl,
    string[]? Genres,
    string? OfficialRating,
    double? CommunityRating,
    string? OriginalTitle,
    DateTimeOffset FetchedAt,
    int? RuntimeMinutes = null,
    // p10-relevance-sort: cheap, precomputed blend of availability
    // confidence + newness + popularity, refreshed by the availability
    // sweep. See PhantomDb class doc, schema v20.
    double RelevanceScore = 0);

/// <summary>
/// Row of the <c>tmdb_episode_cache</c> table. Per-(series_tmdb_id,
/// season, episode) cached title/overview/still/airdate/runtime warmed
/// by the shows-channel browse path (Stage 5.1) so the
/// IChannelItemRefresh path (post-flight materialise refresh) can
/// rebuild the episode ChannelItemInfo without re-hitting TMDB.
/// </summary>
public sealed record TmdbEpisodeRow(
    int SeriesTmdbId,
    int Season,
    int Episode,
    string Title,
    string? Overview,
    string? StillUrl,
    string? AirDate,
    int? RuntimeMinutes,
    DateTimeOffset FetchedAt);

/// <summary>
/// The three per-user Phantom toggles persisted in <c>user_prefs</c> (one
/// row per Jellyfin user). A user with no row falls back to
/// <see cref="Defaults"/> (all on): only explicit toggle choices are stored,
/// so an absent row means "this user has never changed a toggle", never a
/// denial. Favourite state is <b>not</b> stored here — it is read live from
/// Jellyfin's own <c>UserData</c>.
///
/// <list type="bullet">
/// <item><c>ProtectFavourites</c> — this user's favourites pin the shared
///   materialised file against idle eviction (the server-wide master switch
///   in <c>PluginConfiguration.ProtectFavourites</c> still applies).</item>
/// <item><c>ShowPhantoms</c> — not-yet-materialised phantom titles appear in
///   this user's channel browse. Persisted here for the show/hide surface;
///   the channel-visible wiring lands in the dependent show/hide + rig
///   tasks (its cache is not per-user keyed — see the m14-per-user eval).</item>
/// <item><c>AllowEager</c> — this user's own interactions (favouriting,
///   playback progress) may trigger eager source probing / materialise.</item>
/// </list>
/// </summary>
public sealed record UserPrefs(bool ProtectFavourites, bool ShowPhantoms, bool AllowEager)
{
    /// <summary>The all-on defaults applied when a user has no <c>user_prefs</c> row.</summary>
    public static UserPrefs Defaults { get; } = new(true, true, true);
}

/// <summary>
/// Row of the <c>user_hidden_items</c> table: one catalogue title a user has
/// explicitly hidden from their channel browse. <see cref="Type"/> is
/// <c>movie</c> or <c>series</c> — hiding is title-level, so an episode is
/// hidden iff its parent series is.
/// </summary>
public sealed record HiddenItemRow(int TmdbId, string Type, DateTimeOffset HiddenAt);

/// <summary>
/// SQLite-backed persistence for the plugin's private state under the
/// channel architecture (schema v16). Single writer, serialised via a
/// process-wide <see cref="SemaphoreSlim"/>; concurrent readers
/// permitted via separate short-lived connections.
///
/// Schema v14 is a clean break from the v5 file-on-disk schema (v6/v7/v8
/// were intermediate channel-arch revisions that never reached prod;
/// v9 adds the <c>tmdb_episode_cache</c> table the shows channel needs
/// for per-episode display metadata at refresh time; v10 adds
/// <c>magnet_failure_cache</c> so rejected pack candidates do not
/// block viable alternatives; v11 adds append-only catalogue and
/// availability scheduler state; v12 adds ranked source candidates;
/// v13 persists movie runtime minutes for resume eligibility; v14 adds source validation state, failure policy versions, and a durable bulk materialise queue; v15 adds the persistent gostream path→tmdb resolution cache; v16 adds the two <b>additive</b>
/// per-user preference tables <c>user_prefs</c> (one row per Jellyfin
/// user carrying the per-user toggles) and <c>user_hidden_items</c>
/// (a user's per-item hidden set) — the foundation for REQ-M14-PER-USER
/// (branch B). Favourite state is <b>not</b> stored here; it is read
/// live from Jellyfin's own <c>UserData</c>. Per
/// AGENTS.md "No database migrations until v1.0", existing databases
/// at any pre-v16 user_version are HARD-REFUSED and the operator must
/// wipe (<c>scripts/phantom-wipe.sh --commit</c>) before restart. v17
/// adds an <b>additive</b> nullable <c>owner</c> column to
/// <c>materialise_in_flight</c> (p4-phantomdb-multiwriter-safety-fixes):
/// per the multiwriter audit (docs/tasks/p4-phantomdb-multiwriter-audit.md),
/// the table previously had no way to distinguish "my own leaked lock"
/// from "another live replica's fresh lock" when purged, so a shared-DB
/// startup sweeper on one host could silently steal another host's
/// in-flight dedup guard. The column is populated with <see cref="HostId"/>
/// on every claim/steal so <see cref="PurgeStaleMaterialiseInFlightAsync"/>
/// can tell them apart. No existing table/column is touched.
/// v18 adds an <c>availability_items.priority</c> column (INTEGER NOT NULL
/// DEFAULT 0) that the claim ordering sorts by (DESC) so user-initiated
/// paths can promote rows ahead of the background backlog. Per AGENTS.md
/// "No database migrations until v1.0" this is a schema-version bump:
/// existing pre-v18 databases are HARD-REFUSED and the operator must wipe
/// (<c>scripts/phantom-wipe.sh --commit</c>) before restart. Both the SQLite
/// and Postgres backends build the column from the same
/// <c>SchemaV10Sql</c> DDL, so no ALTER path is required.
/// v19 adds the <c>magnet_cache_jobs</c> table (p6-magnet-cache-store): a
/// job-queue primitive that opportunistic/background callers enqueue
/// "build/refresh the magnet cache for item X" work against, claimed in
/// priority order (higher <c>priority</c> first) with the same lease/claim
/// discipline as <c>availability_items</c>. The magnet-cache builder runs the
/// full Prowlarr fan-out for a claimed job and writes its high-confidence
/// candidate set into the existing <c>source_candidates</c> store. This is a
/// PURELY ADDITIVE delta (one new table + indexes, no existing table touched);
/// per AGENTS.md it is a schema-version bump — pre-v19 databases are
/// HARD-REFUSED and the operator must wipe
/// (<c>scripts/phantom-wipe.sh --commit</c>) before restart.
/// v20 adds a stored <c>tmdb_metadata.relevance_score</c> column (REAL NOT
/// NULL DEFAULT 0, backed by <c>idx_tmdb_metadata_relevance</c>) for
/// p10-relevance-sort: the default browse ordering blends availability
/// confidence, newness and a popularity proxy into a single cheap,
/// precomputed number so <see cref="ListVisibleMovieRowsAsync(CancellationToken)"/>
/// / <see cref="ListVisibleSeriesRowsAsync(int,CancellationToken)"/> never
/// need an O(catalogue) scan to rank the list. It is refreshed in-place by
/// the availability sweep (<see cref="CompleteAvailabilityProbeAsync"/> /
/// <see cref="MarkAvailabilityAvailableAsync"/>) whenever an item's
/// availability status changes — an O(1) write per touched item, never a
/// bulk recompute. This is a PURELY ADDITIVE delta (one new column + index
/// on the existing table, backfilled to 0 for every pre-existing row by
/// <c>EnsureSchemaAsync</c>'s from-scratch CREATE). Per
/// <c>p7-additive-expand-relevance-score-and-gate</c>, a v19 Postgres database
/// is no longer HARD-REFUSED for this bump: <see cref="EnsureSchemaOnceAsync"/>
/// self-applies the v19-&gt;v20 EXPAND migration (registered in
/// <see cref="ExpandMigrations"/>, additive/idempotent/advisory-locked via
/// <see cref="SchemaExpandMigrator"/>) so an older-build blue color and a
/// newer-build green color can share one logical Postgres DB across the bump
/// without an operator hand-applying DDL. A v19 SQLite database (single-
/// writer, no blue/green) still hard-refuses and requires
/// <c>scripts/phantom-wipe.sh --commit</c>, as does ANY database more than
/// one schema version behind (no registered migration path covers a gap
/// wider than what <see cref="ExpandMigrations"/> lists).
/// v23 (postgres-media-size-int64-expand) adds nullable BIGINT companion
/// columns <c>source_candidates.size_bytes</c>,
/// <c>source_candidates.selected_file_size_bytes</c>,
/// <c>availability_items.candidate_size_bytes</c> and
/// <c>magnet_cache.size_bytes</c>. PostgreSQL <c>INTEGER</c> is 32-bit, so a
/// real &gt;= 2 GiB movie/episode size threw 22003 "integer out of range".
/// EXPAND phase only: the legacy INTEGER columns are kept (never retyped or
/// dropped here), new writers dual-write (legacy column = the size when it
/// fits int32, else <see cref="LegacySizeOverflowSentinel"/>; companion =
/// the exact value plus nullable candidate/file identity witnesses), and
/// every read resolves through
/// <see cref="ResolvedSizeSql"/>, which tolerates a still-running pre-v23
/// writer that updates only the legacy column. No data update/backfill is
/// performed; the v22-&gt;v23 Postgres migration self-applies via
/// <see cref="ExpandMigrations"/>. Proven by
/// <c>scripts/tests/postgres-media-size-int64.test.sh</c>.
/// </summary>
public sealed partial class PhantomDb : IDisposable
{
    public const int CurrentSchemaVersion = 25;

    /// <summary>
    /// Sentinel written into a LEGACY 32-bit media-size column (<c>size</c>,
    /// <c>selected_file_size</c>, <c>candidate_size</c>) when the real byte
    /// count does not fit a PostgreSQL <c>INTEGER</c> (postgres-media-size-
    /// int64-expand). The real value lives in the paired <c>*_bytes</c> BIGINT
    /// companion column. A pre-v23 reader treats any non-positive size as
    /// "size unknown" (QualityScorer only rejects on <c>Size &gt; 0</c>), so the
    /// sentinel degrades gracefully for the older color instead of a 22003
    /// <c>integer out of range</c> failure — it is NEVER a clamp/truncation of
    /// the real value, which is preserved verbatim in the companion.
    /// </summary>
    internal const long LegacySizeOverflowSentinel = -1;

    /// <summary>
    /// Maps a real media size onto the value written to its LEGACY 32-bit
    /// column: the size itself when it fits <see cref="int"/>, otherwise
    /// <see cref="LegacySizeOverflowSentinel"/>; <see langword="null"/> stays
    /// null. Paired with writing the unmodified value to the <c>*_bytes</c>
    /// companion (see <see cref="ResolvedSizeSql"/> for the read side).
    /// </summary>
    internal static long? LegacySizeValue(long? size)
        => size is null ? null : size.Value is >= int.MinValue and <= int.MaxValue ? size.Value : LegacySizeOverflowSentinel;

    /// <summary>
    /// SQL expression resolving a media size from a legacy 32-bit column and
    /// its BIGINT <c>*_bytes</c> companion, tolerant of a still-running pre-v23
    /// (legacy) writer that only knows the legacy column. The companion is
    /// trusted when the legacy value equals it, or when BOTH the overflow
    /// sentinel and the saved identity witness still match. Old readers CAN
    /// feed -1 back into old writers (Materialiser recaches source candidates;
    /// PhantomSourceManager re-marks availability from cache). Sentinel alone
    /// cannot prove that the leftover bytes describe the current candidate.
    /// Identity comprises magnet AND info hash; selected-file sizes additionally
    /// witness file ID AND path, null-safely. New writers atomically save these
    /// witnesses with bytes. A legacy identity change therefore degrades to
    /// explicit unknown, never the preceding candidate's positive byte count.
    /// Pre-expand rows (companion NULL) need no backfill. Arguments are trusted
    /// SQL identifiers only; candidatePrefix includes any table alias.
    /// </summary>
    internal static string ResolvedSizeSql(string legacyColumn, string bytesColumn, string candidatePrefix = "", bool selectedFile = false)
    {
        var identity = $"{candidatePrefix}magnet = {bytesColumn}_magnet AND {candidatePrefix}info_hash = {bytesColumn}_info_hash";
        if (selectedFile)
        {
            identity += $" AND {NullSafeEqualSql("selected_file_id", bytesColumn + "_file_id")} AND {NullSafeEqualSql("selected_file_path", bytesColumn + "_file_path")}";
        }

        return $"(CASE WHEN {bytesColumn} IS NOT NULL AND ({legacyColumn} = {bytesColumn} OR ({legacyColumn} = {LegacySizeOverflowSentinel.ToString(CultureInfo.InvariantCulture)} AND {identity})) THEN {bytesColumn} ELSE {legacyColumn} END)";
    }

    private static string NullSafeEqualSql(string left, string right)
        => $"({left} = {right} OR ({left} IS NULL AND {right} IS NULL))";

    /// <summary>
    /// Ordered registry of additive, idempotent EXPAND migrations
    /// (<c>p7-additive-expand-relevance-score-and-gate</c>) that
    /// <see cref="EnsureSchemaOnceAsync"/> self-applies (via
    /// <see cref="SchemaExpandMigrator"/>, advisory-locked) when it finds a
    /// Postgres database behind <see cref="CurrentSchemaVersion"/>, instead of
    /// hard-refusing and forcing an operator wipe. Each entry's
    /// <c>Statements</c> MUST reproduce, column-for-column, the corresponding
    /// slice of a fresh <see cref="SchemaV10Sql"/> install — kept in sync by
    /// the fresh==expanded parity test
    /// (<c>PhantomDbPostgresIntegrationTests.FreshSchema_MatchesExpandedSchema_ForRelevanceScore</c>).
    /// SQLite is never a target here: it is single-writer/single-color, so a
    /// pre-v1.0 SQLite database behind version stays hard-refused (see the
    /// AGENTS.md "no migrations until v1.0" policy) — this registry exists
    /// purely for the shared-Postgres blue/green topology where the OLDER
    /// color's build must keep working against a NEWER color's already-bumped
    /// database rather than disabling itself.
    /// </summary>
    private static readonly IReadOnlyList<(int FromVersion, int ToVersion, string Name, string[] Statements)> ExpandMigrations = new[]
    {
        (
            19,
            20,
            "v19_v20_tmdb_metadata_relevance_score",
            new[]
            {
                "ALTER TABLE tmdb_metadata ADD COLUMN IF NOT EXISTS relevance_score REAL NOT NULL DEFAULT 0;",
                "CREATE INDEX IF NOT EXISTS idx_tmdb_metadata_relevance ON tmdb_metadata(type, relevance_score DESC);",
            }),
        (
            20,
            21,
            "v20_v21_availability_items_negative_streak",
            new[]
            {
                "ALTER TABLE availability_items ADD COLUMN IF NOT EXISTS negative_streak INTEGER NOT NULL DEFAULT 0;",
            }),
        (
            21,
            22,
            "v21_v22_dead_swarm_confirmations",
            new[]
            {
                "CREATE TABLE IF NOT EXISTS dead_swarm_confirmations (tmdb_id INTEGER NOT NULL, type TEXT NOT NULL, season INTEGER NOT NULL DEFAULT -1, episode INTEGER NOT NULL DEFAULT -1, preset TEXT NOT NULL DEFAULT '', magnet TEXT NOT NULL, confirmations INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL, PRIMARY KEY (tmdb_id, type, season, episode, preset, magnet));",
                "CREATE INDEX IF NOT EXISTS idx_dead_swarm_confirmations_item ON dead_swarm_confirmations(tmdb_id, type, season, episode, preset);",
            }),
        (
            // postgres-media-size-int64-expand: PostgreSQL INTEGER is 32-bit,
            // so a real >=2 GiB movie/episode size threw 22003 "integer out of
            // range" in UpsertSourceCandidatesAsync. EXPAND only: add nullable
            // BIGINT companions next to every media-size column; the existing
            // INTEGER columns are NOT retyped/dropped (that is a later
            // contract-phase step after the flip). Nullable + no default =
            // metadata-only in Postgres (no table rewrite, no data update).
            22,
            23,
            "v22_v23_media_size_bigint_companions",
            new[]
            {
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS size_bytes BIGINT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS selected_file_size_bytes BIGINT;",
                "ALTER TABLE availability_items ADD COLUMN IF NOT EXISTS candidate_size_bytes BIGINT;",
                "ALTER TABLE magnet_cache ADD COLUMN IF NOT EXISTS size_bytes BIGINT;",
                // Identity witnesses prevent legacy read(-1) -> write(-1)
                // from associating a stale companion with a different source.
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS size_bytes_magnet TEXT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS size_bytes_info_hash TEXT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS selected_file_size_bytes_magnet TEXT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS selected_file_size_bytes_info_hash TEXT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS selected_file_size_bytes_file_id BIGINT;",
                "ALTER TABLE source_candidates ADD COLUMN IF NOT EXISTS selected_file_size_bytes_file_path TEXT;",
                "ALTER TABLE availability_items ADD COLUMN IF NOT EXISTS candidate_size_bytes_magnet TEXT;",
                "ALTER TABLE availability_items ADD COLUMN IF NOT EXISTS candidate_size_bytes_info_hash TEXT;",
                "ALTER TABLE magnet_cache ADD COLUMN IF NOT EXISTS size_bytes_magnet TEXT;",
                "ALTER TABLE magnet_cache ADD COLUMN IF NOT EXISTS size_bytes_info_hash TEXT;",
            }),
        (
            // dht-swarm-health (ROI Priority 0.5): measured DHT swarm size per
            // candidate infohash. EXPAND only — a brand-new table, nothing
            // existing is touched, so an older color simply never reads it.
            23,
            24,
            "v23_v24_swarm_health",
            new[]
            {
                SwarmHealthTableSql,
                SwarmHealthItemIndexSql,
                SwarmHealthCheckedIndexSql,
            }),
        (24, 25, "v24_v25_indexer_health", new[] { IndexerHealthStore.TableSql }),
    };

    private const string SwarmHealthTableSql =
        "CREATE TABLE IF NOT EXISTS swarm_health (info_hash TEXT NOT NULL PRIMARY KEY, tmdb_id INTEGER NOT NULL, type TEXT NOT NULL, season INTEGER NOT NULL DEFAULT -1, episode INTEGER NOT NULL DEFAULT -1, dht_peers INTEGER NOT NULL, checked_at BIGINT NOT NULL);";

    private const string SwarmHealthItemIndexSql =
        "CREATE INDEX IF NOT EXISTS idx_swarm_health_item ON swarm_health(type, tmdb_id);";

    private const string SwarmHealthCheckedIndexSql =
        "CREATE INDEX IF NOT EXISTS idx_swarm_health_checked ON swarm_health(checked_at);";

    /// <summary>Gets the registered EXPAND migration statements for the given name (test seam).</summary>
    internal static IReadOnlyList<string> GetExpandMigrationStatements(string name)
        => ExpandMigrations.Single(m => string.Equals(m.Name, name, StringComparison.Ordinal)).Statements;

    private readonly IPhantomDbProvider _provider;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _schemaEnsured;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private int _connectionsOpenedForTests;

    /// <summary>
    /// Test-only counter of DB connections opened (≈ round trips) via
    /// <see cref="OpenAsync"/>. Used by regression tests
    /// (ttfb-list-load-movie-render-profile) to assert that a bulk read path
    /// stays O(1)/O(batches) rather than issuing one connection per catalogue
    /// item. Not used by production code paths.
    /// </summary>
    internal int ConnectionsOpenedForTests => _connectionsOpenedForTests;

    /// <summary>Resets <see cref="ConnectionsOpenedForTests"/> to zero.</summary>
    internal void ResetConnectionsOpenedForTests() => Interlocked.Exchange(ref _connectionsOpenedForTests, 0);

    /// <summary>
    /// A per-instance identity for THIS PhantomDb (i.e. this host/process),
    /// used to stamp the <c>owner</c> column of <c>materialise_in_flight</c>
    /// rows this instance claims. Regenerated on every process start (a new
    /// <see cref="Guid"/> component), which is intentional: a row this same
    /// physical host owned before a crash/restart is no longer distinguishable
    /// from any other replica's row by identity alone, so it correctly falls
    /// through to the hard crash-recovery TTL path in
    /// <see cref="PurgeStaleMaterialiseInFlightAsync"/> rather than being
    /// silently reclaimed as "mine" the moment the process restarts.
    /// </summary>
    public string HostId { get; } = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";

    /// <summary>
    /// Initializes a new instance of the <see cref="PhantomDb"/> class backed by a
    /// per-color SQLite file (the compiled-in default).
    /// </summary>
    /// <param name="dbPath">Path to the SQLite database file.</param>
    public PhantomDb(string dbPath)
        : this(new SqliteDbProvider(dbPath))
    {
    }

    private PhantomDb(IPhantomDbProvider provider)
    {
        _provider = provider;
    }

    /// <summary>
    /// Creates a <see cref="PhantomDb"/> backed by a shared PostgreSQL logical
    /// database instead of a per-color SQLite file. Opt-in only — see
    /// <c>p4-phantomdb-postgres-provider</c> and <c>PhantomDbOptions</c>; SQLite
    /// via the <see cref="PhantomDb(string)"/> constructor remains the default.
    /// </summary>
    /// <param name="connectionString">An Npgsql connection string.</param>
    public static PhantomDb CreatePostgres(string connectionString) => new(new PostgresDbProvider(connectionString));

    /// <summary>Gets which engine this instance is backed by.</summary>
    public PhantomDbBackend Backend => _provider.Backend;

    public void Dispose()
    {
        _writeLock.Dispose();
        _schemaLock.Dispose();
        _provider.ClearPool();
    }

    internal Task<DbConnection> OpenIndexerHealthConnectionAsync(CancellationToken ct) => OpenAsync(ct);

    private async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        var conn = _provider.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _connectionsOpenedForTests);
        if (Volatile.Read(ref _schemaEnsured) == 0)
        {
            try
            {
                await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_schemaEnsured == 0)
                    {
                        await EnsureSchemaAsync(conn, ct).ConfigureAwait(false);
                        if (conn is NpgsqlConnection postgres)
                        {
                            await AvailabilitySchedule.ExpandAsync(postgres, ct).ConfigureAwait(false);
                            await QueryPerfIndexes.ExpandAsync(postgres, ct).ConfigureAwait(false);
                        }
                        Volatile.Write(ref _schemaEnsured, 1);
                    }
                }
                finally { _schemaLock.Release(); }
            }
            catch
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return conn;
    }

    private async Task EnsureSchemaAsync(DbConnection conn, CancellationToken ct)
    {
        // Concurrent replicas (N Jellyfin instances sharing one Postgres logical
        // DB) can both observe a fresh version==0 DB and race the schema-creation
        // transaction below; "CREATE TABLE IF NOT EXISTS" is not atomic against a
        // concurrent sibling also creating the same tables for the first time, and
        // Postgres can abort the loser's transaction with a duplicate-key error
        // against its own system catalog. Retry: on the next attempt the winner's
        // transaction has committed, so ReadSchemaVersionAsync sees
        // CurrentSchemaVersion and returns immediately.
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await EnsureSchemaOnceAsync(conn, ct).ConfigureAwait(false);
                return;
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505" && attempt < maxAttempts)
            {
                // Lost the create race to a concurrent sibling replica; retry.
            }
        }
    }

    private async Task EnsureSchemaOnceAsync(DbConnection conn, CancellationToken ct)
    {
        await _provider.PrepareConnectionAsync(conn, ct).ConfigureAwait(false);

        var version = await _provider.ReadSchemaVersionAsync(conn, ct).ConfigureAwait(false);

        // MINIMUM-required gate (forward-tolerant): proceed whenever the DB is
        // AT LEAST as new as what this build requires. This is the blue/green
        // coexistence contract — both colors share one Postgres logical DB, so
        // a newer-schema color's additive (expand-phase) migration must not
        // disable an older-schema color still reading/writing the same rows.
        // A db_version strictly GREATER than CurrentSchemaVersion means a
        // newer color already ran its additive migration; that is tolerated,
        // never a hard-fail, PROVIDED every query in this file selects/writes
        // explicit named columns (never `SELECT *` / positional access), so an
        // extra defaulted/NULLABLE column from the newer schema is invisible
        // and harmless to this older build. We never rewrite the recorded
        // version downward in that case — the newer color's stamp stands.
        if (version >= CurrentSchemaVersion)
        {
            return;
        }

        if (version > 0 && version < CurrentSchemaVersion)
        {
            // Behind-version DB. Per p7-additive-expand-relevance-score-and-gate:
            // a behind-version Postgres database is NOT automatically a
            // "genuinely missing structure" case — most schema bumps to date
            // (v17 owner column, v19 magnet_cache_jobs table, v20 relevance_score
            // column+index) are PURELY ADDITIVE, and blue/green shares one
            // Postgres logical DB, so hard-refusing here disables the older
            // color the instant the newer color's migration lands. Self-apply
            // every registered additive EXPAND migration that covers the gap,
            // advisory-locked and idempotent via SchemaExpandMigrator, and only
            // fall through to the hard refuse below if the gap is NOT fully
            // covered by known-additive migrations (a genuine pre-migration
            // structural gap, or a SQLite database — SQLite has no advisory-lock
            // primitive and is single-writer/single-color, so it stays on the
            // original hard-refuse-and-wipe contract).
            if (_provider.Backend == PhantomDbBackend.Postgres && conn is NpgsqlConnection npgsqlConn)
            {
                var applied = version;
                foreach (var migration in ExpandMigrations)
                {
                    if (migration.FromVersion != applied)
                    {
                        continue;
                    }

                    await SchemaExpandMigrator.ApplyAsync(npgsqlConn, migration.Name, migration.Statements, ct)
                        .ConfigureAwait(false);
                    applied = migration.ToVersion;
                }

                if (applied >= CurrentSchemaVersion)
                {
                    await using var expandTx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await _provider.WriteSchemaVersionAsync(conn, expandTx, applied, ct).ConfigureAwait(false);
                    await expandTx.CommitAsync(ct).ConfigureAwait(false);
                    return;
                }
            }

            // HARD-REFUSE: the gap is not (fully) covered by a registered
            // additive expand migration — this is the genuinely-missing-
            // structure case (the DB predates a structure this build's queries
            // assume exists) that forward tolerance must NOT paper over.
            throw new InvalidOperationException(
                $"Phantom Library schema is at version {version}; this build requires" + Environment.NewLine
                + $"version {CurrentSchemaVersion}, and no additive expand migration path covers the gap." + Environment.NewLine
                + "Stop Jellyfin, run" + Environment.NewLine
                + "`sudo bash scripts/phantom-wipe.sh --commit`, then restart.");
        }

        // version == 0: fresh / never-initialised DB. Create the current schema.
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = SchemaV10Sql + IndexerHealthStore.TableSql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await _provider.WriteSchemaVersionAsync(conn, tx, CurrentSchemaVersion, ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private const string SchemaV10Sql = @"
-- Channel-arch discovery: trending + similar-of-favourited TMDB ids,
-- one row per (tmdb_id, type). Synthesised into ChannelItemInfos by
-- PhantomMoviesChannel / PhantomShowsChannel at browse time.
CREATE TABLE IF NOT EXISTS discovery_cache (
    tmdb_id        INTEGER NOT NULL,
    type           TEXT NOT NULL,        -- 'movie' or 'series'
    discovered_at  INTEGER NOT NULL,
    last_refreshed INTEGER NOT NULL,
    PRIMARY KEY (tmdb_id, type)
);
CREATE INDEX IF NOT EXISTS idx_discovery_cache_last_refreshed
    ON discovery_cache(last_refreshed);

-- v11 append-only catalogue. Discovery/recommendation surfaces feed this
-- table; absence from a later TMDB response does not delete a row.
CREATE TABLE IF NOT EXISTS catalogue_items (
    tmdb_id       INTEGER NOT NULL,
    type          TEXT NOT NULL CHECK(type IN ('movie','series')),
    first_seen_at INTEGER NOT NULL,
    last_seen_at  INTEGER NOT NULL,
    source_mask   INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (tmdb_id, type)
);
CREATE INDEX IF NOT EXISTS idx_catalogue_items_type_last_seen
    ON catalogue_items(type, last_seen_at);

-- Series expansion state. Separate from catalogue_items so expansion has
-- its own due/lease lifecycle.
CREATE TABLE IF NOT EXISTS series_expansion_state (
    series_tmdb_id   INTEGER PRIMARY KEY,
    last_expanded_at INTEGER,
    next_expand_at   INTEGER NOT NULL,
    lease_owner      TEXT,
    lease_until      INTEGER,
    probe_generation INTEGER NOT NULL DEFAULT 0,
    last_error_kind  TEXT,
    last_error_message TEXT
);
CREATE INDEX IF NOT EXISTS idx_series_expansion_due
    ON series_expansion_state(next_expand_at, lease_until);

-- Episode catalogue derived from TMDB season payloads. Availability is
-- tracked separately because search source state changes independently
-- from TMDB's episode list.
CREATE TABLE IF NOT EXISTS series_episode_catalogue (
    series_tmdb_id INTEGER NOT NULL,
    episode_tmdb_id INTEGER NOT NULL,
    season INTEGER NOT NULL CHECK(season >= 0),
    episode INTEGER NOT NULL CHECK(episode > 0),
    air_date TEXT,
    first_seen_at INTEGER NOT NULL,
    last_seen_at INTEGER NOT NULL,
    PRIMARY KEY (series_tmdb_id, season, episode)
);
CREATE INDEX IF NOT EXISTS idx_series_episode_catalogue_episode_tmdb
    ON series_episode_catalogue(episode_tmdb_id);

-- Probe scheduler state. Materialised rows and real gostream files remain
-- visible regardless of this table; availability only gates unmaterialised
-- phantom visibility.
CREATE TABLE IF NOT EXISTS availability_items (
    tmdb_id INTEGER NOT NULL,
    type TEXT NOT NULL CHECK(type IN ('movie','episode')),
    season INTEGER NOT NULL DEFAULT -1,
    episode INTEGER NOT NULL DEFAULT -1,
    status TEXT NOT NULL CHECK(status IN ('unknown','available','unavailable')),
    checked_at INTEGER,
    next_check_at INTEGER NOT NULL,
    priority INTEGER NOT NULL DEFAULT 0,
    candidate_magnet TEXT,
    candidate_info_hash TEXT,
    candidate_size INTEGER,
    -- v23 (postgres-media-size-int64-expand): 64-bit companion of the legacy
    -- 32-bit candidate_size; see PhantomDb.ResolvedSizeSql.
    candidate_size_bytes BIGINT,
    candidate_size_bytes_magnet TEXT,
    candidate_size_bytes_info_hash TEXT,
    candidate_seeders INTEGER,
    candidate_indexer TEXT,
    candidate_source TEXT,
    probe_policy_hash TEXT,
    last_error_kind TEXT,
    last_error_message TEXT,
    lease_owner TEXT,
    lease_until INTEGER,
    probe_generation INTEGER NOT NULL DEFAULT 0,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    -- Consecutive confirmed-negative (DefinitiveUnavailable) probe streak.
    -- Reset to 0 on any 'available' completion; incremented on each
    -- 'unavailable' completion. Drives the bounded exponential negative
    -- re-probe backoff in AvailabilityProbeWorker (availability-probe-
    -- reconcile-001 item 3) so a genuinely unavailable item is probed
    -- ever less often (never more than attempt_count's ordinary
    -- transient cadence) yet is eventually re-checked.
    negative_streak INTEGER NOT NULL DEFAULT 0,
    CHECK ((type='movie' AND season=-1 AND episode=-1) OR (type='episode' AND season>=0 AND episode>0)),
    PRIMARY KEY (tmdb_id, type, season, episode)
);
CREATE INDEX IF NOT EXISTS idx_availability_due
    ON availability_items(next_check_at, lease_until, status);
CREATE INDEX IF NOT EXISTS idx_availability_priority_due
    ON availability_items(priority, status, next_check_at, lease_until);
CREATE INDEX IF NOT EXISTS idx_availability_status_type
    ON availability_items(status, type, tmdb_id, season, episode);

-- Channel-arch materialised state: one row per (tmdb_id, type, season,
-- episode). Movies use sentinel season=-1, episode=-1; series episodes
-- use the real season/episode integers. The sentinel scheme (per critic
-- v2 BLOCKER 3) sidesteps SQLite's quirky UNIQUE-on-NULL semantics.
CREATE TABLE IF NOT EXISTS materialised_state (
    tmdb_id         INTEGER NOT NULL,
    type            TEXT NOT NULL,        -- 'movie' or 'episode'
    season          INTEGER NOT NULL DEFAULT -1,
    episode         INTEGER NOT NULL DEFAULT -1,
    stub_path       TEXT NOT NULL,
    fuse_path       TEXT NOT NULL,
    materialised_at INTEGER NOT NULL,
    PRIMARY KEY (tmdb_id, type, season, episode)
);
CREATE INDEX IF NOT EXISTS idx_materialised_state_type
    ON materialised_state(type);
CREATE INDEX IF NOT EXISTS idx_materialised_state_materialised_at
    ON materialised_state(materialised_at);

-- Channel-arch in-flight tracking: a row exists for the duration of an
-- in-progress Materialiser run. Same (tmdb_id, type, season, episode)
-- shape + sentinel discipline as materialised_state. Deleted by the
-- Materialiser's finally block; stale rows (process crashed mid-flight)
-- are swept by Stage 4's startup sweep via
-- PurgeStaleMaterialiseInFlightAsync.
-- v17 (additive): owner records which PhantomDb.HostId (i.e. which
-- replica process) currently holds this row, so a shared-DB purge can
-- tell my own leaked lock apart from another live replica's fresh
-- lock (docs/tasks/p4-phantomdb-multiwriter-audit.md). NULL for rows
-- written before this column existed (no wipe required to add it,
-- purely additive) or, defensively, any writer that predates the fix.
CREATE TABLE IF NOT EXISTS materialise_in_flight (
    tmdb_id    INTEGER NOT NULL,
    type       TEXT NOT NULL,
    season     INTEGER NOT NULL DEFAULT -1,
    episode    INTEGER NOT NULL DEFAULT -1,
    started_at INTEGER NOT NULL,
    owner      TEXT,
    PRIMARY KEY (tmdb_id, type, season, episode)
);

-- Channel-arch external-id cache: TMDB → IMDb lookup result, plus
-- negative-cache rows (imdb_id NULL). TTL interpretation is the
-- resolver layer's responsibility; this table just stores
-- (key → optional value + fetched-at).
CREATE TABLE IF NOT EXISTS tmdb_external_ids (
    tmdb_id    INTEGER NOT NULL,
    type       TEXT NOT NULL,    -- 'movie' or 'series'
    imdb_id    TEXT,             -- NULL = negative-cache row
    fetched_at INTEGER NOT NULL,
    PRIMARY KEY (tmdb_id, type)
);

-- Surviving table from v3: cached TMDB endpoint responses. Reused by
-- channel item synthesis.
CREATE TABLE IF NOT EXISTS tmdb_cache (
    endpoint     TEXT NOT NULL,
    params_hash  TEXT NOT NULL,
    language     TEXT NOT NULL,
    response_json TEXT NOT NULL,
    cached_at    INTEGER NOT NULL,
    ttl_seconds  INTEGER NOT NULL,
    PRIMARY KEY (endpoint, params_hash, language)
);
CREATE INDEX IF NOT EXISTS idx_tmdb_cache_expiry
    ON tmdb_cache(cached_at, ttl_seconds);

-- Surviving table from v1: per-source magnet cache.
CREATE TABLE IF NOT EXISTS magnet_cache (
    tmdb_id     INTEGER NOT NULL DEFAULT 0,
    imdb_id     TEXT NOT NULL DEFAULT '',
    type        TEXT NOT NULL,
    season      INTEGER NOT NULL DEFAULT 0,
    episode     INTEGER NOT NULL DEFAULT 0,
    preset      TEXT NOT NULL DEFAULT '',
    magnet      TEXT NOT NULL,
    info_hash   TEXT NOT NULL,
    size        INTEGER NOT NULL,
    seeders     INTEGER NOT NULL,
    indexer     TEXT NOT NULL,
    cached_at   INTEGER NOT NULL,
    ttl_seconds INTEGER NOT NULL,
    source      TEXT NOT NULL,
    size_bytes  BIGINT,
    size_bytes_magnet TEXT,
    size_bytes_info_hash TEXT,
    PRIMARY KEY (tmdb_id, imdb_id, type, season, episode, preset)
);

-- Candidate-level negative cache: a specific magnet failed for a
-- specific materialisation key. This is distinct from
-- unavailable_marker, which means no acceptable candidate exists for
-- the item at all.
CREATE TABLE IF NOT EXISTS magnet_failure_cache (
    tmdb_id     INTEGER NOT NULL DEFAULT 0,
    imdb_id     TEXT NOT NULL DEFAULT '',
    type        TEXT NOT NULL,
    season      INTEGER NOT NULL DEFAULT 0,
    episode     INTEGER NOT NULL DEFAULT 0,
    preset      TEXT NOT NULL DEFAULT '',
    magnet      TEXT NOT NULL,
    info_hash   TEXT NOT NULL,
    reason      TEXT NOT NULL,
    failed_at   INTEGER NOT NULL,
    retry_after INTEGER NOT NULL,
    validation_policy_version TEXT NOT NULL DEFAULT 'legacy',
    PRIMARY KEY (tmdb_id, imdb_id, type, season, episode, preset, magnet)
);
CREATE INDEX IF NOT EXISTS idx_magnet_failure_cache_retry_after
    ON magnet_failure_cache(retry_after);

-- Ranked source candidates cached from availability probes and source
-- details page probes. No FK by operator-approved design (2026-06-23):
-- candidates are keyed by the same stable item tuple as availability /
-- materialised state and may exist before/after either row.
CREATE TABLE IF NOT EXISTS source_candidates (
    tmdb_id    INTEGER NOT NULL,
    type       TEXT NOT NULL,
    season     INTEGER NOT NULL DEFAULT -1,
    episode    INTEGER NOT NULL DEFAULT -1,
    preset     TEXT NOT NULL DEFAULT '',
    magnet     TEXT NOT NULL,
    info_hash  TEXT NOT NULL,
    indexer    TEXT NOT NULL,
    title      TEXT NOT NULL,
    seeders    INTEGER,
    size       INTEGER,
    rank       INTEGER NOT NULL,
    source     TEXT NOT NULL,
    fetched_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    validation_status TEXT NOT NULL DEFAULT 'unknown',
    validation_reason TEXT,
    validated_at INTEGER,
    validation_expires_at INTEGER,
    validation_duration_ms INTEGER,
    validation_policy_version TEXT NOT NULL DEFAULT 'unknown',
    selected_file_id INTEGER,
    selected_file_path TEXT,
    selected_file_size INTEGER,
    -- v23 (postgres-media-size-int64-expand): 64-bit companions of the
    -- legacy 32-bit size / selected_file_size; see PhantomDb.ResolvedSizeSql.
    size_bytes BIGINT,
    size_bytes_magnet TEXT,
    size_bytes_info_hash TEXT,
    selected_file_size_bytes BIGINT,
    selected_file_size_bytes_magnet TEXT,
    selected_file_size_bytes_info_hash TEXT,
    selected_file_size_bytes_file_id BIGINT,
    selected_file_size_bytes_file_path TEXT,
    PRIMARY KEY (tmdb_id, type, season, episode, preset, magnet)
);
CREATE INDEX IF NOT EXISTS idx_source_candidates_item_rank
    ON source_candidates(tmdb_id, type, season, episode, preset, rank);
CREATE INDEX IF NOT EXISTS idx_source_candidates_validation
    ON source_candidates(tmdb_id, type, season, episode, preset, validation_status, rank);
CREATE INDEX IF NOT EXISTS idx_source_candidates_expiry
    ON source_candidates(expires_at);
CREATE INDEX IF NOT EXISTS idx_source_candidates_hash
    ON source_candidates(info_hash);

-- browse-prune-dead-swarm-001 (ROI P12 dial #2): per-candidate count of how
-- many times a candidate has been re-confirmed as a dead/stale swarm (a
-- magnet_dead_stale-family transient validation failure). Purely-additive new
-- table (keyed by the same stable candidate tuple as source_candidates); it is
-- consulted by ListVisible*RowsAsync so an available item whose every candidate
-- is either invalid OR a threshold-exceeded dead swarm is pruned from default
-- browse while staying searchable/badged, and reset to zero when a fresh
-- non-dead candidate validates. No existing table is touched.
CREATE TABLE IF NOT EXISTS dead_swarm_confirmations (
    tmdb_id       INTEGER NOT NULL,
    type          TEXT NOT NULL,
    season        INTEGER NOT NULL DEFAULT -1,
    episode       INTEGER NOT NULL DEFAULT -1,
    preset        TEXT NOT NULL DEFAULT '',
    magnet        TEXT NOT NULL,
    confirmations INTEGER NOT NULL DEFAULT 0,
    updated_at    INTEGER NOT NULL,
    PRIMARY KEY (tmdb_id, type, season, episode, preset, magnet)
);
CREATE INDEX IF NOT EXISTS idx_dead_swarm_confirmations_item
    ON dead_swarm_confirmations(tmdb_id, type, season, episode, preset);

-- v24 (dht-swarm-health, ROI Priority 0.5): DHT swarm size measured per
-- candidate infohash by the swarm-health service; drives the Peers ranking.
CREATE TABLE IF NOT EXISTS swarm_health (info_hash TEXT NOT NULL PRIMARY KEY, tmdb_id INTEGER NOT NULL, type TEXT NOT NULL, season INTEGER NOT NULL DEFAULT -1, episode INTEGER NOT NULL DEFAULT -1, dht_peers INTEGER NOT NULL, checked_at BIGINT NOT NULL);
CREATE INDEX IF NOT EXISTS idx_swarm_health_item ON swarm_health(type, tmdb_id);
CREATE INDEX IF NOT EXISTS idx_swarm_health_checked ON swarm_health(checked_at);

-- Surviving table from v1: indexers returned nothing for a key; back
-- off until retry_after.
CREATE TABLE IF NOT EXISTS unavailable_marker (
    tmdb_id     INTEGER NOT NULL DEFAULT 0,
    imdb_id     TEXT NOT NULL DEFAULT '',
    type        TEXT NOT NULL,
    season      INTEGER NOT NULL DEFAULT 0,
    episode     INTEGER NOT NULL DEFAULT 0,
    marked_at   INTEGER NOT NULL,
    retry_after INTEGER NOT NULL,
    PRIMARY KEY (tmdb_id, imdb_id, type, season, episode)
);

-- Durable bulk favourite materialisation requests. No FK to item table by
-- operator-approved no-FK schema design; request/item relationship is
-- enforced by composite keys in code.
CREATE TABLE IF NOT EXISTS bulk_materialise_requests (
    request_id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL,
    parent_external_id TEXT NOT NULL,
    parent_kind TEXT NOT NULL,
    tmdb_id INTEGER NOT NULL,
    season INTEGER NOT NULL DEFAULT -1,
    trigger TEXT NOT NULL,
    status TEXT NOT NULL,
    requested_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    last_error TEXT,
    last_unfavorited_at INTEGER,
    generation INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_bulk_materialise_requests_status
    ON bulk_materialise_requests(status, updated_at);
CREATE UNIQUE INDEX IF NOT EXISTS idx_bulk_materialise_requests_active_parent
    ON bulk_materialise_requests(user_id, parent_external_id)
    WHERE status IN ('pending','running');

CREATE TABLE IF NOT EXISTS bulk_materialise_items (
    request_id TEXT NOT NULL,
    tmdb_id INTEGER NOT NULL,
    type TEXT NOT NULL,
    season INTEGER NOT NULL,
    episode INTEGER NOT NULL,
    status TEXT NOT NULL,
    generation INTEGER NOT NULL DEFAULT 0,
    claim_token TEXT,
    attempts INTEGER NOT NULL DEFAULT 0,
    next_run_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    last_error TEXT,
    PRIMARY KEY (request_id, tmdb_id, type, season, episode)
);
CREATE INDEX IF NOT EXISTS idx_bulk_materialise_items_due
    ON bulk_materialise_items(status, next_run_at);
CREATE INDEX IF NOT EXISTS idx_bulk_materialise_items_episode
    ON bulk_materialise_items(tmdb_id, type, season, episode);

-- Surviving table from v5: key/value store for one-shot migration
-- markers and similar small metadata that needs to outlive plugin
-- restarts.
CREATE TABLE IF NOT EXISTS plugin_meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

-- Channel-arch per-(tmdb_id, type) metadata cache. One row per
-- discoverable item; the channel browse pipeline reads this to
-- synthesise ChannelItemInfo without hitting TMDB on every render.
-- Warmed by DiscoveryRefreshTask (Stage 3.1). Genres are stored as a
-- JSON array of strings so we can round-trip them without a side
-- table.
CREATE TABLE IF NOT EXISTS tmdb_metadata (
    tmdb_id          INTEGER NOT NULL,
    type             TEXT NOT NULL,           -- 'movie' or 'series'
    title            TEXT NOT NULL,
    year             INTEGER,
    overview         TEXT,
    poster_url       TEXT,
    backdrop_url     TEXT,
    genres_json      TEXT,                    -- JSON array of strings
    official_rating  TEXT,
    community_rating REAL,
    original_title   TEXT,
    runtime_minutes  INTEGER,
    fetched_at       INTEGER NOT NULL,
    -- p10-relevance-sort: cheap, precomputed blend of availability
    -- confidence + newness + popularity proxy. Refreshed in-place by the
    -- availability sweep (see PhantomDb class doc, schema v20) — never
    -- recomputed with a per-list-load catalogue scan.
    relevance_score  REAL NOT NULL DEFAULT 0,
    PRIMARY KEY (tmdb_id, type)
);
CREATE INDEX IF NOT EXISTS idx_tmdb_metadata_fetched_at
    ON tmdb_metadata(fetched_at);
CREATE INDEX IF NOT EXISTS idx_tmdb_metadata_relevance
    ON tmdb_metadata(type, relevance_score DESC);

-- Channel-arch per-episode metadata cache. One row per
-- (series_tmdb_id, season, episode). Warmed lazily by the shows
-- channel browse path (Stage 5.1); read by BuildEpisodeItemAsync on
-- the IChannelItemRefresh post-flight path so materialise post-flight
-- doesn't re-hit TMDB to know the episode's title/overview/still.
CREATE TABLE IF NOT EXISTS tmdb_episode_cache (
    series_tmdb_id  INTEGER NOT NULL,
    season          INTEGER NOT NULL,
    episode         INTEGER NOT NULL,
    title           TEXT NOT NULL,
    overview        TEXT,
    still_url       TEXT,
    air_date        TEXT,
    runtime_minutes INTEGER,
    fetched_at      INTEGER NOT NULL,
    PRIMARY KEY (series_tmdb_id, season, episode)
);
CREATE INDEX IF NOT EXISTS idx_tmdb_episode_cache_fetched_at
    ON tmdb_episode_cache(fetched_at);

-- v15 persistent gostream FUSE-path -> tmdb_id resolution cache. Without
-- this, channel cold-browse re-runs TMDB search per orphan file every
-- restart (movies ~40s, shows ~5.3s). 'kind' is 'movie' or 'series'.
CREATE TABLE IF NOT EXISTS gostream_path_tmdb (
    path        TEXT PRIMARY KEY,
    kind        TEXT NOT NULL,
    tmdb_id     INTEGER NOT NULL,
    resolved_at INTEGER NOT NULL
);

-- v16 per-user preferences (additive; REQ-M14-PER-USER branch B). One row
-- per Jellyfin user holding that user's Phantom toggles. Favourites are NOT
-- stored here — favourite state is read live from Jellyfin's own UserData;
-- this table only persists the explicit per-user toggle choices. A user with
-- no row falls back to the code-level defaults (all toggles on); the backend
-- task interprets an absent row, the schema only persists explicit writes.
-- protect_favourites / show_phantoms / allow_eager are the three toggles the
-- (removed, now being revived) per-user admin surface exposed.
CREATE TABLE IF NOT EXISTS user_prefs (
    user_id            TEXT NOT NULL PRIMARY KEY,   -- Jellyfin user GUID (canonical string form)
    protect_favourites INTEGER NOT NULL DEFAULT 1 CHECK(protect_favourites IN (0,1)),
    show_phantoms      INTEGER NOT NULL DEFAULT 1 CHECK(show_phantoms IN (0,1)),
    allow_eager        INTEGER NOT NULL DEFAULT 1 CHECK(allow_eager IN (0,1)),
    updated_at         INTEGER NOT NULL
);

-- v12 per-user hidden set (additive; REQ-M14-PER-USER branch B, Surface 3).
-- The set of catalogue titles a specific user has explicitly hidden from
-- their channel browse. A separate table from user_prefs because it is a
-- multi-row set per user (0..N hidden titles) rather than a single toggle
-- row. Keyed (user_id, tmdb_id, type) to match the catalogue's identity;
-- type is 'movie' or 'series' (hiding is title-level, matching the movie/TV
-- visibility queries — episodes are not independently hidden).
CREATE TABLE IF NOT EXISTS user_hidden_items (
    user_id   TEXT NOT NULL,
    tmdb_id   INTEGER NOT NULL,
    type      TEXT NOT NULL CHECK(type IN ('movie','series')),
    hidden_at INTEGER NOT NULL,
    PRIMARY KEY (user_id, tmdb_id, type)
);
CREATE INDEX IF NOT EXISTS idx_user_hidden_items_user
    ON user_hidden_items(user_id);

-- v19 magnet-cache job queue (additive; p6-magnet-cache-store). Callers
-- (opportunistic prefetch, background sweep) enqueue one row per phantom
-- item they want the magnet cache built/refreshed for. A builder claims the
-- highest-priority pending job (priority DESC, then oldest enqueued first),
-- runs the full Prowlarr fan-out for that item, writes the resulting
-- candidate set into source_candidates, and marks the job done. Same
-- (tmdb_id, type, season, episode, preset) item tuple + sentinel discipline
-- (movie => season=-1, episode=-1) as source_candidates / availability_items.
-- The claim/lease columns mirror availability_items so competing builders
-- never claim the same job: a pending or lease-expired row is claimable,
-- ORDER BY priority DESC picks the most urgent, and claiming stamps
-- lease_owner + lease_until.
CREATE TABLE IF NOT EXISTS magnet_cache_jobs (
    tmdb_id     INTEGER NOT NULL,
    type        TEXT NOT NULL CHECK(type IN ('movie','episode')),
    season      INTEGER NOT NULL DEFAULT -1,
    episode     INTEGER NOT NULL DEFAULT -1,
    preset      TEXT NOT NULL DEFAULT '',
    status      TEXT NOT NULL DEFAULT 'pending' CHECK(status IN ('pending','running','done','failed')),
    priority    INTEGER NOT NULL DEFAULT 0,
    enqueued_at INTEGER NOT NULL,
    updated_at  INTEGER NOT NULL,
    lease_owner TEXT,
    lease_until INTEGER,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    last_error  TEXT,
    candidate_count INTEGER,
    CHECK ((type='movie' AND season=-1 AND episode=-1) OR (type='episode' AND season>=0 AND episode>0)),
    PRIMARY KEY (tmdb_id, type, season, episode, preset)
);
CREATE INDEX IF NOT EXISTS idx_magnet_cache_jobs_claim
    ON magnet_cache_jobs(status, priority, lease_until, enqueued_at);
";

    // ---- magnet_cache ----

    public async Task<MagnetCacheEntry?> GetCachedMagnetAsync(MagnetCacheKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT magnet, info_hash, {ResolvedSizeSql("size", "size_bytes")}, seeders, indexer, cached_at, ttl_seconds, source
            FROM magnet_cache
            WHERE tmdb_id = @tmdb
              AND imdb_id = @imdb
              AND type = @type
              AND season = @season
              AND episode = @episode
              AND preset = @preset
            LIMIT 1;";
        BindKey(cmd, key);
        cmd.AddWithValue("@preset", key.Preset);

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var cachedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(5));
        var ttlSec = r.GetInt64(6);
        if (DateTimeOffset.UtcNow > cachedAt + TimeSpan.FromSeconds(ttlSec))
        {
            return null;
        }

        return new MagnetCacheEntry
        {
            Magnet = r.GetString(0),
            InfoHash = r.GetString(1),
            Size = r.GetInt64(2),
            Seeders = r.GetInt32(3),
            Indexer = r.GetString(4),
            CachedAt = cachedAt,
            Ttl = TimeSpan.FromSeconds(ttlSec),
            Source = r.GetString(7),
        };
    }

    public async Task PutCachedMagnetAsync(MagnetCacheKey key, MagnetCacheEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(entry);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO magnet_cache
                (tmdb_id, imdb_id, type, season, episode, preset, magnet, info_hash, size, seeders, indexer, cached_at, ttl_seconds, source, size_bytes, size_bytes_magnet, size_bytes_info_hash)
                VALUES (@tmdb,@imdb,@type,@season,@episode,@preset,@magnet,@hash,@size,@seeders,@indexer,@cached,@ttl,@source,@sizeBytes,@magnet,@hash);");
            BindKey(cmd, key);
            cmd.AddWithValue("@preset", key.Preset);
            cmd.AddWithValue("@magnet", entry.Magnet);
            cmd.AddWithValue("@hash", entry.InfoHash);
            cmd.AddWithValue("@size", LegacySizeValue(entry.Size)!.Value);
            cmd.AddWithValue("@sizeBytes", entry.Size);
            cmd.AddWithValue("@seeders", entry.Seeders);
            cmd.AddWithValue("@indexer", entry.Indexer);
            cmd.AddWithValue("@cached", entry.CachedAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@ttl", (long)entry.Ttl.TotalSeconds);
            cmd.AddWithValue("@source", entry.Source);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteCachedMagnetAsync(MagnetCacheKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM magnet_cache
                WHERE tmdb_id=@tmdb
                  AND imdb_id=@imdb
                  AND type=@type
                  AND season=@season
                  AND episode=@episode
                  AND preset=@preset;";
            BindKey(cmd, key);
            cmd.AddWithValue("@preset", key.Preset);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- magnet_failure_cache ----

    public async Task<MagnetFailureEntry?> GetMagnetFailureAsync(MagnetFailureKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT info_hash, reason, failed_at, retry_after, validation_policy_version
            FROM magnet_failure_cache
            WHERE tmdb_id=@tmdb
              AND imdb_id=@imdb
              AND type=@type
              AND season=@season
              AND episode=@episode
              AND preset=@preset
              AND magnet=@magnet
            LIMIT 1;";
        BindKey(cmd, new MagnetCacheKey(key.TmdbId, key.ImdbId, key.Type, key.Season, key.Episode, key.Preset));
        cmd.AddWithValue("@preset", key.Preset);
        cmd.AddWithValue("@magnet", key.Magnet);

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var retryAfter = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(3));
        if (DateTimeOffset.UtcNow >= retryAfter)
        {
            return null;
        }

        return new MagnetFailureEntry
        {
            InfoHash = r.GetString(0),
            Reason = r.GetString(1),
            FailedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)),
            RetryAfter = retryAfter,
            ValidationPolicyVersion = r.GetString(4),
        };
    }

    public async Task<MagnetFailureEntry?> GetMagnetFailureAsync(
        MagnetFailureKey key,
        string currentValidationPolicyVersion,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentValidationPolicyVersion);
        var failure = await GetMagnetFailureAsync(key, ct).ConfigureAwait(false);
        return IsCurrentFailure(failure, currentValidationPolicyVersion) ? failure : null;
    }

    public async Task<MagnetFailureEntry?> GetMagnetFailureByInfoHashAsync(
        MagnetCacheKey key,
        string infoHash,
        string currentValidationPolicyVersion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(infoHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentValidationPolicyVersion);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT info_hash, reason, failed_at, retry_after, validation_policy_version
            FROM magnet_failure_cache
            WHERE tmdb_id=@tmdb
              AND imdb_id=@imdb
              AND type=@type
              AND season=@season
              AND episode=@episode
              AND preset=@preset
              AND lower(info_hash)=lower(@hash)
            ORDER BY retry_after DESC
            LIMIT 1;";
        BindKey(cmd, key);
        cmd.AddWithValue("@preset", key.Preset);
        cmd.AddWithValue("@hash", infoHash);

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var failure = new MagnetFailureEntry
        {
            InfoHash = r.GetString(0),
            Reason = r.GetString(1),
            FailedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)),
            RetryAfter = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(3)),
            ValidationPolicyVersion = r.GetString(4),
        };
        return IsCurrentFailure(failure, currentValidationPolicyVersion) ? failure : null;
    }

    private static bool IsCurrentFailure(MagnetFailureEntry? failure, string currentValidationPolicyVersion)
    {
        if (failure is null || DateTimeOffset.UtcNow >= failure.RetryAfter)
        {
            return false;
        }

        return !IsPolicySensitiveFailureReason(failure.Reason)
            || string.Equals(failure.ValidationPolicyVersion, currentValidationPolicyVersion, StringComparison.Ordinal);
    }

    public async Task MarkMagnetFailedAsync(MagnetFailureKey key, MagnetFailureEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(entry);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO magnet_failure_cache
                (tmdb_id, imdb_id, type, season, episode, preset, magnet, info_hash, reason, failed_at, retry_after, validation_policy_version)
                VALUES (@tmdb,@imdb,@type,@season,@episode,@preset,@magnet,@hash,@reason,@failed,@retry,@policy);");
            BindKey(cmd, new MagnetCacheKey(key.TmdbId, key.ImdbId, key.Type, key.Season, key.Episode, key.Preset));
            cmd.AddWithValue("@preset", key.Preset);
            cmd.AddWithValue("@magnet", key.Magnet);
            cmd.AddWithValue("@hash", entry.InfoHash);
            cmd.AddWithValue("@reason", entry.Reason);
            cmd.AddWithValue("@failed", entry.FailedAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@retry", entry.RetryAfter.ToUnixTimeSeconds());
            cmd.AddWithValue("@policy", entry.ValidationPolicyVersion);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> DeleteMagnetFailuresAsync(MagnetCacheKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM magnet_failure_cache
                WHERE tmdb_id=@tmdb
                  AND imdb_id=@imdb
                  AND type=@type
                  AND season=@season
                  AND episode=@episode
                  AND preset=@preset;";
            BindKey(cmd, key);
            cmd.AddWithValue("@preset", key.Preset);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PurgeExpiredMagnetFailuresAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM magnet_failure_cache WHERE retry_after < @now;";
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool IsPolicySensitiveFailureReason(string reason)
        => string.Equals(reason, "target_episode_not_found", StringComparison.Ordinal)
           || string.Equals(reason, "target_movie_not_found", StringComparison.Ordinal)
           || string.Equals(reason, "no_original_audio", StringComparison.Ordinal)
           || string.Equals(reason, "no_english_subtitle_or_dub", StringComparison.Ordinal)
           || string.Equals(reason, "no_valid_files", StringComparison.Ordinal)
           || string.Equals(reason, "fuse_path_missing", StringComparison.Ordinal)
           || string.Equals(reason, "no_english_audio", StringComparison.Ordinal)
           || string.Equals(reason, "no_main_english_audio", StringComparison.Ordinal)
           || string.Equals(reason, "audio_probe_unsupported_format", StringComparison.Ordinal);

    // ---- p14-player-stats-overlay: materialised source lookup ----

    private static string MaterialisedSourceKey(int tmdbId, string type, int season, int episode)
        => FormattableString.Invariant($"materialised-source/v1/{type}/{tmdbId}/{season}/{episode}");

    /// <summary>Read only the successful materialisation snapshot, never the mutable recommendation cache.</summary>
    public async Task<MaterialisedSource?> GetMaterialisedSourceAsync(
        MaterialisedStateRow state, CancellationToken ct)
    {
        var json = await GetMetaAsync(MaterialisedSourceKey(state.TmdbId, state.Type, state.Season, state.Episode), ct).ConfigureAwait(false);
        if (json is null) return null;
        try
        {
            var binding = System.Text.Json.JsonSerializer.Deserialize<MaterialisedSourceBinding>(json);
            return binding is { Version: 1 }
                && binding.StubPath == state.StubPath && binding.FusePath == state.FusePath
                && binding.MaterialisedAt == state.MaterialisedAt.ToUnixTimeSeconds()
                ? binding.Source : null;
        }
        catch (System.Text.Json.JsonException)
        {
            // Unknown/corrupt optional metadata must never guess a playing hash.
            return null;
        }
    }

    /// <summary>
    /// p14-player-stats-overlay: the indexer release title for the materialised
    /// source (the <c>source_candidates</c> row with the same item tuple and the
    /// same magnet or info-hash). <paramref name="season"/>/<paramref name="episode"/>
    /// use the -1 sentinel discipline of <c>source_candidates</c>. Null when the
    /// candidate row has been swept/never cached.
    /// </summary>
    public async Task<string?> GetSourceCandidateTitleAsync(
        int tmdbId, string type, int season, int episode, string magnet, string infoHash, string preferredPreset, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT title
            FROM source_candidates
            WHERE tmdb_id = @tmdb AND type = @type AND season = @season AND episode = @episode
              AND (magnet = @magnet OR lower(info_hash) = lower(@hash))
              AND title <> ''
            ORDER BY CASE WHEN magnet = @magnet THEN 0 ELSE 1 END,
                     CASE WHEN preset = @preset THEN 0 ELSE 1 END,
                     fetched_at DESC
            LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        cmd.AddWithValue("@magnet", magnet ?? string.Empty);
        cmd.AddWithValue("@hash", infoHash ?? string.Empty);
        cmd.AddWithValue("@preset", preferredPreset ?? string.Empty);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    // ---- source_candidates ----

    public async Task<IReadOnlyList<SourceCandidateRow>> ListSourceCandidatesAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        bool includeExpired,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT tmdb_id,type,season,episode,preset,magnet,info_hash,indexer,title,seeders,{ResolvedSizeSql("size", "size_bytes")},rank,source,fetched_at,expires_at,
                   validation_status,validation_reason,validated_at,validation_expires_at,validation_duration_ms,validation_policy_version,
                   selected_file_id,selected_file_path,{ResolvedSizeSql("selected_file_size", "selected_file_size_bytes", selectedFile: true)}
            FROM source_candidates
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset
              AND (@includeExpired=1 OR expires_at >= @now)
            ORDER BY rank ASC, seeders DESC, {ResolvedSizeSql("size", "size_bytes")} DESC;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        cmd.AddWithValue("@preset", preset);
        cmd.AddWithValue("@includeExpired", includeExpired ? 1 : 0);
        cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var list = new List<SourceCandidateRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadSourceCandidate(r));
        }

        return list;
    }

    public async Task UpsertSourceCandidatesAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        IReadOnlyList<Jellyfin.Plugin.PhantomLibrary.Sources.MagnetCandidate> candidates,
        string source,
        TimeSpan ttl,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (candidates.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var expires = now.Add(ttl <= TimeSpan.Zero ? TimeSpan.FromHours(1) : ttl);
            var rank = 0;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(candidate.Magnet) || string.IsNullOrWhiteSpace(candidate.InfoHash))
                {
                    continue;
                }

                rank++;
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO source_candidates
                    (tmdb_id,type,season,episode,preset,magnet,info_hash,indexer,title,seeders,size,size_bytes,size_bytes_magnet,size_bytes_info_hash,rank,source,fetched_at,expires_at)
                    VALUES (@tmdb,@type,@season,@episode,@preset,@magnet,@hash,@indexer,@title,@seeders,@size,@sizeBytes,@magnet,@hash,@rank,@source,@fetched,@expires)
                    ON CONFLICT(tmdb_id,type,season,episode,preset,magnet) DO UPDATE SET
                        info_hash=excluded.info_hash,
                        indexer=excluded.indexer,
                        title=excluded.title,
                        seeders=excluded.seeders,
                        size=excluded.size,
                        size_bytes=excluded.size_bytes,
                        size_bytes_magnet=excluded.size_bytes_magnet,
                        size_bytes_info_hash=excluded.size_bytes_info_hash,
                        rank=excluded.rank,
                        source=excluded.source,
                        fetched_at=excluded.fetched_at,
                        expires_at=excluded.expires_at;";
                cmd.AddWithValue("@tmdb", tmdbId);
                cmd.AddWithValue("@type", type);
                cmd.AddWithValue("@season", season);
                cmd.AddWithValue("@episode", episode);
                cmd.AddWithValue("@preset", preset);
                cmd.AddWithValue("@magnet", candidate.Magnet);
                cmd.AddWithValue("@hash", candidate.InfoHash);
                cmd.AddWithValue("@indexer", candidate.Indexer);
                cmd.AddWithValue("@title", candidate.Title ?? string.Empty);
                cmd.AddWithValue("@seeders", candidate.Seeders);
                cmd.AddWithValue("@size", LegacySizeValue(candidate.Size)!.Value);
                cmd.AddWithValue("@sizeBytes", candidate.Size);
                cmd.AddWithValue("@rank", rank);
                cmd.AddWithValue("@source", source);
                cmd.AddWithValue("@fetched", now.ToUnixTimeSeconds());
                cmd.AddWithValue("@expires", expires.ToUnixTimeSeconds());
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateSourceCandidateValidationAsync(SourceCandidateValidationUpdate update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Type);
        ArgumentNullException.ThrowIfNull(update.Preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Magnet);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.ValidationStatus);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.ValidationPolicyVersion);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE source_candidates
                SET validation_status=@status,
                    validation_reason=@reason,
                    validated_at=@validated,
                    validation_expires_at=@validationExpires,
                    validation_duration_ms=@duration,
                    validation_policy_version=@policy,
                    selected_file_id=@fileId,
                    selected_file_path=@filePath,
                    selected_file_size=@fileSize,
                    selected_file_size_bytes=@fileSizeBytes,
                    selected_file_size_bytes_magnet=magnet,
                    selected_file_size_bytes_info_hash=info_hash,
                    selected_file_size_bytes_file_id=@fileId,
                    selected_file_size_bytes_file_path=@filePath
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset AND magnet=@magnet;";
            cmd.AddWithValue("@tmdb", update.TmdbId);
            cmd.AddWithValue("@type", update.Type);
            cmd.AddWithValue("@season", update.Season);
            cmd.AddWithValue("@episode", update.Episode);
            cmd.AddWithValue("@preset", update.Preset);
            cmd.AddWithValue("@magnet", update.Magnet);
            cmd.AddWithValue("@status", update.ValidationStatus);
            cmd.AddWithValue("@reason", (object?)update.ValidationReason ?? DBNull.Value);
            cmd.AddWithValue("@validated", update.ValidatedAt.HasValue ? update.ValidatedAt.Value.ToUnixTimeSeconds() : DBNull.Value);
            cmd.AddWithValue("@validationExpires", update.ValidationExpiresAt.HasValue ? update.ValidationExpiresAt.Value.ToUnixTimeSeconds() : DBNull.Value);
            cmd.AddWithValue("@duration", (object?)update.ValidationDurationMs ?? DBNull.Value);
            cmd.AddWithValue("@policy", update.ValidationPolicyVersion);
            cmd.AddWithValue("@fileId", (object?)update.SelectedFileId ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@filePath", (object?)update.SelectedFilePath ?? DBNull.Value);
            cmd.AddWithValue("@fileSize", (object?)LegacySizeValue(update.SelectedFileSize) ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@fileSizeBytes", (object?)update.SelectedFileSize ?? DBNull.Value, DbType.Int64);
            var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (affected != 1)
            {
                throw new InvalidOperationException("source_candidates validation update matched no row");
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> ClearSourceCandidateValidationAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE source_candidates
                SET validation_status='unknown',
                    validation_reason=NULL,
                    validated_at=NULL,
                    validation_expires_at=NULL,
                    validation_duration_ms=NULL,
                    validation_policy_version='unknown',
                    selected_file_id=NULL,
                    selected_file_path=NULL,
                    selected_file_size=NULL,
                    selected_file_size_bytes=NULL,
                    selected_file_size_bytes_magnet=NULL,
                    selected_file_size_bytes_info_hash=NULL,
                    selected_file_size_bytes_file_id=NULL,
                    selected_file_size_bytes_file_path=NULL
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@preset", preset);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- dead-swarm confirmation bookkeeping (browse-prune-dead-swarm-001) ----

    /// <summary>
    /// The stable, enumerated set of candidate <c>validation_reason</c> strings
    /// that the <see cref="Materialiser"/> writes when a candidate resolves and
    /// then dies/stalls at the swarm — the <c>magnet_dead_stale</c>-family
    /// transient failures. These are SOFT/transient failures (the candidate
    /// stays <c>validation_status</c> transient/unknown, never <c>invalid</c>),
    /// so P10's all-invalid prune leaves them visible; this set is what
    /// browse-prune-dead-swarm-001 counts re-confirmations of. Matched exactly
    /// (never a free-text substring) so an unrelated reason can never be
    /// misclassified as a dead swarm.
    /// </summary>
    public static readonly IReadOnlyList<string> DeadSwarmReasons = new[]
    {
        "metadata_timeout",
        "validation_transient",
    };

    private static readonly string DeadSwarmReasonSqlList =
        string.Join(",", DeadSwarmReasons.Select(r => "'" + r.Replace("'", "''", StringComparison.Ordinal) + "'"));

    /// <summary>
    /// Builds the correlated SQL predicate "this <paramref name="scAlias"/>
    /// source_candidates row is a THRESHOLD-EXCEEDED dead swarm" — i.e. its
    /// <c>validation_reason</c> is in the enumerated <see cref="DeadSwarmReasons"/>
    /// set AND it has been re-confirmed dead at least <paramref name="thresholdParam"/>
    /// times (per its <c>dead_swarm_confirmations</c> row). A candidate with no
    /// confirmations row, or a below-threshold count, is NOT a threshold dead
    /// swarm, so a single transient blip never evicts an item. Used to subtract
    /// such candidates from the "viable candidate exists" browse predicate.
    /// </summary>
    /// <summary>
    /// Builds the correlated SQL predicate "this <paramref name="aiAlias"/>
    /// availability_items row (status='available') has NEVER been assessed to
    /// the point of caching a source candidate" — i.e. its
    /// <c>candidate_magnet</c> column is still NULL. This is the distinguisher
    /// (availability-stale-candidate-reprobe-001, ROI P12 dial #1/#2 follow-up)
    /// that closes the stale-available-with-no-live-candidates browse gap: the
    /// "no source_candidates row" browse branch admits BOTH a brand-new item
    /// that was never probed (correct — it must stay visible so it can be
    /// tried) AND an item that WAS probed, cached a candidate, and then had that
    /// candidate expire out of / prune from <c>source_candidates</c> while the
    /// stale <c>availability_items.status='available'</c> row lingered. The
    /// latter is visible-but-empty — a cold attempt goes straight to
    /// no_candidate/availability_abstain — so it must NOT stay visible. A
    /// successful probe (<see cref="MarkAvailabilityAvailableAsync"/> /
    /// <c>CompleteAvailableAsync</c>) records the winning magnet in
    /// <c>candidate_magnet</c> (COALESCE-preserved across later updates), so a
    /// NULL <c>candidate_magnet</c> is exactly "never had a candidate cached"
    /// (never assessed) and a non-NULL one with zero live <c>source_candidates</c>
    /// rows is exactly "assessed, cached, then cache emptied" — excluded from
    /// default browse until a background re-probe restores a live candidate or
    /// confirms unavailability. No schema change: reuses the existing
    /// <c>candidate_magnet</c> column. Applied ONLY inside the "no
    /// source_candidates row" browse branch (movie + episode parity), so it
    /// never relaxes the existing dead-swarm / all-invalid prune.
    /// </summary>
    private static string AvailableNeverAssessedSql(string aiAlias)
        => $"{aiAlias}.candidate_magnet IS NULL";

    private static string CandidateIsThresholdDeadSwarmSql(string scAlias, string thresholdParam)
        => $@"{scAlias}.validation_reason IN ({DeadSwarmReasonSqlList})
              AND EXISTS (
                  SELECT 1 FROM dead_swarm_confirmations dsc
                  WHERE dsc.tmdb_id={scAlias}.tmdb_id AND dsc.type={scAlias}.type
                    AND dsc.season={scAlias}.season AND dsc.episode={scAlias}.episode
                    AND dsc.preset={scAlias}.preset AND dsc.magnet={scAlias}.magnet
                    AND dsc.confirmations >= {thresholdParam}
              )";

    /// <summary>
    /// Records one more dead/stale-swarm re-confirmation for a candidate,
    /// upserting its <c>dead_swarm_confirmations</c> row (+1). Returns the new
    /// confirmation count. Purely-additive: touches no existing table.
    /// </summary>
    public async Task<int> IncrementDeadSwarmConfirmationAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        string magnet,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(magnet);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO dead_swarm_confirmations
                    (tmdb_id,type,season,episode,preset,magnet,confirmations,updated_at)
                VALUES (@tmdb,@type,@season,@episode,@preset,@magnet,1,@now)
                ON CONFLICT (tmdb_id,type,season,episode,preset,magnet)
                DO UPDATE SET confirmations = dead_swarm_confirmations.confirmations + 1,
                              updated_at = @now;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@preset", preset);
            cmd.AddWithValue("@magnet", magnet);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var read = conn.CreateCommand();
            read.CommandText = @"SELECT confirmations FROM dead_swarm_confirmations
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset AND magnet=@magnet;";
            read.AddWithValue("@tmdb", tmdbId);
            read.AddWithValue("@type", type);
            read.AddWithValue("@season", season);
            read.AddWithValue("@episode", episode);
            read.AddWithValue("@preset", preset);
            read.AddWithValue("@magnet", magnet);
            var result = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is null or DBNull ? 0 : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Clears any dead-swarm re-confirmation count for a single candidate (its
    /// swarm came back / it validated). Removing the row makes the candidate
    /// count as viable again on the next browse read.
    /// </summary>
    public async Task ClearDeadSwarmConfirmationAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        string magnet,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(magnet);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM dead_swarm_confirmations
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset AND magnet=@magnet;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@preset", preset);
            cmd.AddWithValue("@magnet", magnet);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static SourceCandidateRow ReadSourceCandidate(DbDataReader r)
        => new(
            r.GetInt32(0),
            r.GetString(1),
            r.GetInt32(2),
            r.GetInt32(3),
            r.GetString(4),
            r.GetString(5),
            r.GetString(6),
            r.GetString(7),
            r.GetString(8),
            r.IsDBNull(9) ? null : r.GetInt32(9),
            r.IsDBNull(10) ? null : r.GetInt64(10),
            r.GetInt32(11),
            r.GetString(12),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(13)),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(14)),
            r.GetString(15),
            r.IsDBNull(16) ? null : r.GetString(16),
            r.IsDBNull(17) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(17)),
            r.IsDBNull(18) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(18)),
            r.IsDBNull(19) ? null : r.GetInt64(19),
            r.GetString(20),
            r.IsDBNull(21) ? null : r.GetInt64(21),
            r.IsDBNull(22) ? null : r.GetString(22),
            r.IsDBNull(23) ? null : r.GetInt64(23));

    // ---- magnet_cache_jobs (p6-magnet-cache-store) ----

    /// <summary>
    /// Enqueue (or re-prioritise) a build/refresh job for the magnet cache of
    /// one item. If a job for the same item tuple already exists it is reset to
    /// <c>pending</c> and its priority is RAISED to the max of the existing and
    /// requested priority (never lowered), so an opportunistic high-priority
    /// enqueue always wins over a stale background one. Returns the resulting
    /// (effective) priority of the job.
    /// </summary>
    public async Task<int> EnqueueMagnetCacheJobAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        int priority,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO magnet_cache_jobs
                        (tmdb_id,type,season,episode,preset,status,priority,enqueued_at,updated_at,attempt_count)
                    VALUES (@tmdb,@type,@season,@episode,@preset,'pending',@priority,@now,@now,0)
                    ON CONFLICT(tmdb_id,type,season,episode,preset) DO UPDATE SET
                        status='pending',
                        priority=CASE WHEN excluded.priority > magnet_cache_jobs.priority
                                      THEN excluded.priority ELSE magnet_cache_jobs.priority END,
                        updated_at=excluded.updated_at,
                        lease_owner=NULL,
                        lease_until=NULL,
                        last_error=NULL;";
                cmd.AddWithValue("@tmdb", tmdbId);
                cmd.AddWithValue("@type", type);
                cmd.AddWithValue("@season", season);
                cmd.AddWithValue("@episode", episode);
                cmd.AddWithValue("@preset", preset);
                cmd.AddWithValue("@priority", priority);
                cmd.AddWithValue("@now", now);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var read = conn.CreateCommand())
            {
                read.CommandText = @"SELECT priority FROM magnet_cache_jobs
                    WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset;";
                read.AddWithValue("@tmdb", tmdbId);
                read.AddWithValue("@type", type);
                read.AddWithValue("@season", season);
                read.AddWithValue("@episode", episode);
                read.AddWithValue("@preset", preset);
                var v = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return v is null || v is DBNull ? priority : Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically claim the single highest-priority claimable magnet-cache job
    /// (status <c>pending</c>, or <c>running</c> with an expired lease), stamp
    /// it <c>running</c> with the given lease, and return it. Ties on priority
    /// break to the oldest enqueued job first. Returns <c>null</c> when no job
    /// is claimable. Two competing builders never claim the same job because
    /// the claim happens inside the write lock + a transaction.
    /// </summary>
    public async Task<MagnetCacheJobRow?> ClaimNextMagnetCacheJobAsync(
        string owner,
        TimeSpan lease,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var nowUnix = now.ToUnixTimeSeconds();

            MagnetCacheJobRow? candidate;
            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = @"SELECT tmdb_id,type,season,episode,preset,status,priority,enqueued_at,updated_at,lease_owner,lease_until,attempt_count,last_error,candidate_count
                    FROM magnet_cache_jobs
                    WHERE (status='pending' OR (status='running' AND (lease_until IS NULL OR lease_until < @now)))
                    ORDER BY priority DESC, enqueued_at ASC, tmdb_id ASC, season ASC, episode ASC
                    LIMIT 1;";
                sel.AddWithValue("@now", nowUnix);
                await using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                candidate = await r.ReadAsync(ct).ConfigureAwait(false) ? ReadMagnetCacheJob(r) : null;
            }

            if (candidate is null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            var leaseUntil = now.Add(lease <= TimeSpan.Zero ? TimeSpan.FromMinutes(5) : lease);
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"UPDATE magnet_cache_jobs
                    SET status='running', lease_owner=@owner, lease_until=@leaseUntil,
                        attempt_count=attempt_count+1, updated_at=@now
                    WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset;";
                upd.AddWithValue("@owner", owner);
                upd.AddWithValue("@leaseUntil", leaseUntil.ToUnixTimeSeconds());
                upd.AddWithValue("@now", nowUnix);
                upd.AddWithValue("@tmdb", candidate.TmdbId);
                upd.AddWithValue("@type", candidate.Type);
                upd.AddWithValue("@season", candidate.Season);
                upd.AddWithValue("@episode", candidate.Episode);
                upd.AddWithValue("@preset", candidate.Preset);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return candidate with
            {
                Status = "running",
                LeaseOwner = owner,
                LeaseUntil = leaseUntil,
                AttemptCount = candidate.AttemptCount + 1,
                UpdatedAt = now,
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Mark a claimed job <c>done</c>, recording how many candidates were written.</summary>
    public async Task CompleteMagnetCacheJobAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        int candidateCount,
        CancellationToken ct)
        => await SetMagnetCacheJobTerminalAsync(tmdbId, type, season, episode, preset, "done", candidateCount, null, ct).ConfigureAwait(false);

    /// <summary>Mark a claimed job <c>failed</c>, recording the error.</summary>
    public async Task FailMagnetCacheJobAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        string error,
        CancellationToken ct)
        => await SetMagnetCacheJobTerminalAsync(tmdbId, type, season, episode, preset, "failed", null, error, ct).ConfigureAwait(false);

    private async Task SetMagnetCacheJobTerminalAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        string status,
        int? candidateCount,
        string? error,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE magnet_cache_jobs
                SET status=@status, updated_at=@now, lease_owner=NULL, lease_until=NULL,
                    candidate_count=@count, last_error=@error
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset;";
            cmd.AddWithValue("@status", status);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.AddWithValue("@count", (object?)candidateCount ?? DBNull.Value);
            cmd.AddWithValue("@error", (object?)error ?? DBNull.Value);
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@preset", preset);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Read a single magnet-cache job by its item tuple, or <c>null</c>.</summary>
    public async Task<MagnetCacheJobRow?> GetMagnetCacheJobAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string preset,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id,type,season,episode,preset,status,priority,enqueued_at,updated_at,lease_owner,lease_until,attempt_count,last_error,candidate_count
            FROM magnet_cache_jobs
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode AND preset=@preset;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        cmd.AddWithValue("@preset", preset);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadMagnetCacheJob(r) : null;
    }

    private static MagnetCacheJobRow ReadMagnetCacheJob(DbDataReader r)
        => new(
            r.GetInt32(0),
            r.GetString(1),
            r.GetInt32(2),
            r.GetInt32(3),
            r.GetString(4),
            r.GetString(5),
            r.GetInt32(6),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)),
            r.GetInt32(11),
            r.IsDBNull(12) ? null : r.GetString(12),
            r.IsDBNull(13) ? null : r.GetInt32(13));

    /// <summary>
    /// Priority stamped onto a background-sweep-enqueued
    /// <c>magnet_cache_jobs</c> row (p6-magnet-cache-background-sweep). The
    /// lowest lane in the magnet-cache priority scheme: below
    /// <see cref="OpportunisticMagnetCachePriority"/> (100) and the queue's
    /// implicit default (0), so a background-sweep row is ALWAYS claimed
    /// after any pending opportunistic job, no matter how large the
    /// background backlog grows (see <see cref="ClaimNextMagnetCacheJobAsync"/>'s
    /// priority-first ordering).
    /// </summary>
    public const int BackgroundSweepMagnetCachePriority = 0;

    /// <summary>
    /// Breadth-first candidate scan for the background magnet-cache sweep
    /// (p6-magnet-cache-background-sweep, mirrors
    /// <see cref="AvailabilityProbeWorker"/>'s claim pattern): returns up to
    /// <paramref name="limit"/> available (<c>availability_items.status='available'</c>)
    /// movie/episode tuples that currently lack a FRESH <c>source_candidates</c>
    /// row for <paramref name="preset"/> (missing entirely, or its
    /// <c>expires_at</c> has passed the TTL — the same row a stale entry is
    /// re-enqueued from) AND have no already-pending/running
    /// <c>magnet_cache_jobs</c> row for the same tuple+preset (so a sweep
    /// tick never re-enqueues work already in flight). Ordered by
    /// tmdb/season/episode for a deterministic breadth-first walk across
    /// ticks. Movie and episode tuples both flow through this single query.
    /// </summary>
    public Task<IReadOnlyList<(int TmdbId, string Type, int Season, int Episode)>> GetAvailableItemsMissingFreshMagnetCacheAsync(
        string preset,
        int limit,
        DateTimeOffset now,
        CancellationToken ct)
        => GetAvailableItemsMissingFreshMagnetCacheAsync(preset, limit, now, after: null, ct);

    /// <summary>
    /// As above, resuming strictly after <paramref name="after"/> (tmdb, season, episode) so a
    /// sweep continues where its previous tick stopped instead of re-walking the head of the
    /// table every tick (the walk uses the partial index idx_availability_available_walk).
    /// Returns fewer than <paramref name="limit"/> rows at the end of the table: the caller
    /// wraps to the start.
    /// </summary>
    public async Task<IReadOnlyList<(int TmdbId, string Type, int Season, int Episode)>> GetAvailableItemsMissingFreshMagnetCacheAsync(
        string preset,
        int limit,
        DateTimeOffset now,
        (int TmdbId, int Season, int Episode)? after,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preset);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        // The cursor predicate is only emitted when there is a cursor: an untyped NULL
        // parameter in "@p IS NULL" cannot be typed by PostgreSQL (42P08).
        var resume = after is null ? string.Empty : "AND (ai.tmdb_id, ai.season, ai.episode) > (@afterTmdb, @afterSeason, @afterEpisode)";
        cmd.CommandText = $@"SELECT ai.tmdb_id, ai.type, ai.season, ai.episode
            FROM availability_items ai
            WHERE ai.status='available'
              {resume}
              AND NOT EXISTS (
                  SELECT 1 FROM source_candidates sc
                  WHERE sc.tmdb_id=ai.tmdb_id AND sc.type=ai.type AND sc.season=ai.season AND sc.episode=ai.episode
                    AND sc.preset=@preset AND sc.expires_at > @now
              )
              AND NOT EXISTS (
                  SELECT 1 FROM magnet_cache_jobs mcj
                  WHERE mcj.tmdb_id=ai.tmdb_id AND mcj.type=ai.type AND mcj.season=ai.season AND mcj.episode=ai.episode
                    AND mcj.preset=@preset AND mcj.status IN ('pending','running')
              )
            ORDER BY ai.tmdb_id ASC, ai.season ASC, ai.episode ASC
            LIMIT @limit;";
        cmd.AddWithValue("@preset", preset);
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
        cmd.AddWithValue("@limit", Math.Max(1, limit));
        if (after is { } cursor)
        {
            cmd.AddWithValue("@afterTmdb", cursor.TmdbId);
            cmd.AddWithValue("@afterSeason", cursor.Season);
            cmd.AddWithValue("@afterEpisode", cursor.Episode);
        }
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<(int, string, int, int)>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add((r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3)));
        }

        return results;
    }

    // ---- unavailable_marker ----

    /// <summary>
    /// Returns the marker's <c>retry_after</c> instant if the key is
    /// currently marked unavailable, or <c>null</c> if no live marker
    /// exists.
    /// </summary>
    public async Task<DateTimeOffset?> IsMarkedUnavailableAsync(UnavailableKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT retry_after FROM unavailable_marker
            WHERE tmdb_id=@tmdb
              AND imdb_id=@imdb
              AND type=@type
              AND season=@season
              AND episode=@episode
            LIMIT 1;";
        BindKey(cmd, new MagnetCacheKey(key.TmdbId, key.ImdbId, key.Type, key.Season, key.Episode, string.Empty));
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (v is null || v is DBNull)
        {
            return null;
        }

        var retryAfter = DateTimeOffset.FromUnixTimeSeconds(
            Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture));
        return DateTimeOffset.UtcNow < retryAfter ? retryAfter : null;
    }

    public async Task MarkUnavailableAsync(UnavailableKey key, TimeSpan retryAfter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO unavailable_marker (tmdb_id, imdb_id, type, season, episode, marked_at, retry_after)
                VALUES (@tmdb,@imdb,@type,@season,@episode,@marked,@retry);");
            BindKey(cmd, new MagnetCacheKey(key.TmdbId, key.ImdbId, key.Type, key.Season, key.Episode, string.Empty));
            var now = DateTimeOffset.UtcNow;
            cmd.AddWithValue("@marked", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@retry", now.Add(retryAfter).ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteUnavailableAsync(UnavailableKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM unavailable_marker
                WHERE tmdb_id=@tmdb AND imdb_id=@imdb AND type=@type AND season=@season AND episode=@episode;";
            BindKey(cmd, new MagnetCacheKey(key.TmdbId, key.ImdbId, key.Type, key.Season, key.Episode, string.Empty));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PurgeExpiredUnavailableMarkersAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM unavailable_marker WHERE retry_after < @now;";
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- tmdb_cache ----

    /// <summary>
    /// Returns cached TMDB response JSON for (endpoint, paramsHash,
    /// language) if present and unexpired, else null.
    /// </summary>
    public async Task<string?> GetTmdbCacheAsync(string endpoint, string paramsHash, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(paramsHash);
        ArgumentNullException.ThrowIfNull(language);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT response_json, cached_at, ttl_seconds FROM tmdb_cache
            WHERE endpoint=@ep AND params_hash=@ph AND language=@lang LIMIT 1;";
        cmd.AddWithValue("@ep", endpoint);
        cmd.AddWithValue("@ph", paramsHash);
        cmd.AddWithValue("@lang", language);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var json = r.GetString(0);
        var cachedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1));
        var ttlSec = r.GetInt64(2);
        if (DateTimeOffset.UtcNow > cachedAt + TimeSpan.FromSeconds(ttlSec))
        {
            return null;
        }

        return json;
    }

    public async Task PutTmdbCacheAsync(string endpoint, string paramsHash, string language, string responseJson, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(paramsHash);
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(responseJson);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO tmdb_cache
                (endpoint, params_hash, language, response_json, cached_at, ttl_seconds)
                VALUES (@ep,@ph,@lang,@json,@cached,@ttl);");
            cmd.AddWithValue("@ep", endpoint);
            cmd.AddWithValue("@ph", paramsHash);
            cmd.AddWithValue("@lang", language);
            cmd.AddWithValue("@json", responseJson);
            cmd.AddWithValue("@cached", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.AddWithValue("@ttl", (long)ttl.TotalSeconds);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PurgeExpiredTmdbCacheAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM tmdb_cache WHERE (cached_at + ttl_seconds) < @now;";
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- plugin_meta (key/value store) ----

    public async Task<string?> GetMetaAsync(string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM plugin_meta WHERE key=@k LIMIT 1;";
        cmd.AddWithValue("@k", key);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is null or DBNull ? null : (string)v;
    }

    /// <summary>
    /// Catalogued titles of <paramref name="type"/> with no stored genres, most relevant
    /// first (genre backfill worklist). Read-only.
    /// </summary>
    public async Task<IReadOnlyList<int>> ListTmdbIdsMissingGenresAsync(string type, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id FROM tmdb_metadata
            WHERE type=@type AND (genres_json IS NULL OR genres_json='' OR genres_json='[]')
            ORDER BY relevance_score DESC, tmdb_id
            LIMIT @limit;";
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@limit", Math.Max(1, limit));
        var ids = new List<int>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
        }

        return ids;
    }

    /// <summary>
    /// Stores genres for one title only when it has none yet (never overwrites). Returns
    /// whether a row changed.
    /// </summary>
    public async Task<bool> SetGenresIfMissingAsync(int tmdbId, string type, IReadOnlyList<string> genres, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(genres);
        if (genres.Count == 0)
        {
            return false;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE tmdb_metadata SET genres_json=@genres
                WHERE tmdb_id=@id AND type=@type AND (genres_json IS NULL OR genres_json='' OR genres_json='[]');";
            cmd.AddWithValue("@genres", System.Text.Json.JsonSerializer.Serialize(genres));
            cmd.AddWithValue("@id", tmdbId);
            cmd.AddWithValue("@type", type);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetMetaAsync(string key, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO plugin_meta(key, value) VALUES(@k, @v)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
            cmd.AddWithValue("@k", key);
            cmd.AddWithValue("@v", value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- discovery_cache ----

    /// <summary>
    /// Upsert a (tmdb_id, type) row. On insert, sets both
    /// <c>discovered_at</c> and <c>last_refreshed</c> to now; on
    /// update, refreshes only <c>last_refreshed</c> (so the first-seen
    /// timestamp is preserved for "newly discovered" UI surfacing).
    /// </summary>
    public async Task UpsertDiscoveryCacheAsync(int tmdbId, string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO discovery_cache
                (tmdb_id, type, discovered_at, last_refreshed)
                VALUES (@tmdb, @type, @now, @now)
                ON CONFLICT(tmdb_id, type) DO UPDATE SET
                    last_refreshed = excluded.last_refreshed;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<DiscoveryCacheRow>> ListDiscoveryCacheAsync(string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, discovered_at, last_refreshed
            FROM discovery_cache WHERE type=@type
            ORDER BY discovered_at DESC;";
        cmd.AddWithValue("@type", type);
        var list = new List<DiscoveryCacheRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DiscoveryCacheRow(
                r.GetInt32(0),
                r.GetString(1),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(3))));
        }

        return list;
    }

    /// <summary>
    /// TTL-only purge: deletes discovery_cache rows whose
    /// <c>last_refreshed</c> is older than <paramref name="ttl"/>.
    /// Returns the number of rows deleted.
    ///
    /// <para><paramref name="protectFavourited"/> is currently ignored
    /// at this layer. The favourite-protection requirement (Stage 3.1
    /// of the channel-handoff plan) needs an <c>ILibraryManager</c>
    /// lookup, which doesn't belong inside the DB layer. Callers that
    /// need favourite-protection should two-pass it:
    /// <see cref="ListDiscoveryCacheAsync"/> → filter favourites in C#
    /// → <see cref="DeleteDiscoveryCacheRowAsync"/> per kept row.</para>
    /// </summary>
    public async Task<int> PurgeStaleDiscoveryAsync(TimeSpan ttl, bool protectFavourited, CancellationToken ct)
    {
        _ = protectFavourited;
        // TODO(stage-3.1): wire favourited-protection via ILibraryManager lookup
        // in the DiscoveryRefreshTask (two-pass: list → filter → delete-per-row)
        // rather than pushing the dependency into PhantomDb.
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM discovery_cache WHERE last_refreshed < @cutoff;";
            cmd.AddWithValue("@cutoff",
                DateTimeOffset.UtcNow.Subtract(ttl).ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Per-row delete helper for the Stage 3.1 two-pass favourite-protected
    /// purge. Provided so DiscoveryRefreshTask can call this in a loop
    /// after filtering the listed rows in C# against ILibraryManager.
    /// </summary>
    public async Task DeleteDiscoveryCacheRowAsync(int tmdbId, string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM discovery_cache WHERE tmdb_id=@tmdb AND type=@type;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- catalogue / availability v11 ----

    public async Task<int> CountCatalogueItemsAsync(string type, int? sourceMask, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sourceMask.HasValue
            ? "SELECT COUNT(*) FROM catalogue_items WHERE type=@type AND (source_mask & @mask) != 0;"
            : "SELECT COUNT(*) FROM catalogue_items WHERE type=@type;";
        cmd.AddWithValue("@type", type);
        if (sourceMask.HasValue)
        {
            cmd.AddWithValue("@mask", sourceMask.Value);
        }

        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<CatalogueHitWriteResult> UpsertCatalogueHitsAsync(IReadOnlyList<TmdbMetadataRow> rows, int sourceMask, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var seen = 0;
            var inserted = 0;
            var metadataInserted = 0;
            var metadataSkipped = 0;
            var availabilityInserted = 0;
            var seriesExpansionInserted = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (row.Type != "movie" && row.Type != "series")
                {
                    throw new ArgumentException($"Unsupported catalogue type '{row.Type}'", nameof(rows));
                }

                if (string.IsNullOrWhiteSpace(row.Title))
                {
                    continue;
                }

                seen++;
                var nowUnix = now.ToUnixTimeSeconds();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO catalogue_items
                        (tmdb_id, type, first_seen_at, last_seen_at, source_mask)
                        VALUES (@tmdb,@type,@now,@now,@mask);");
                    cmd.AddWithValue("@tmdb", row.TmdbId);
                    cmd.AddWithValue("@type", row.Type);
                    cmd.AddWithValue("@now", nowUnix);
                    cmd.AddWithValue("@mask", sourceMask);
                    inserted += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"UPDATE catalogue_items
                        SET last_seen_at=@now, source_mask=(source_mask | @mask)
                        WHERE tmdb_id=@tmdb AND type=@type;";
                    cmd.AddWithValue("@tmdb", row.TmdbId);
                    cmd.AddWithValue("@type", row.Type);
                    cmd.AddWithValue("@now", nowUnix);
                    cmd.AddWithValue("@mask", sourceMask);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var metaChange = 0;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO tmdb_metadata
                        (tmdb_id, type, title, year, overview, poster_url, backdrop_url,
                         genres_json, official_rating, community_rating, original_title, runtime_minutes, fetched_at)
                        VALUES (@tmdb,@type,@title,@year,@overview,@poster,@backdrop,
                                @genres,@rating,@community,@origtitle,@runtime,@fetched)
                        ON CONFLICT(tmdb_id, type) DO UPDATE SET
                            runtime_minutes=excluded.runtime_minutes,
                            genres_json=COALESCE(tmdb_metadata.genres_json, excluded.genres_json),
                            official_rating=COALESCE(tmdb_metadata.official_rating, excluded.official_rating),
                            community_rating=COALESCE(tmdb_metadata.community_rating, excluded.community_rating),
                            original_title=COALESCE(tmdb_metadata.original_title, excluded.original_title),
                            overview=COALESCE(tmdb_metadata.overview, excluded.overview),
                            poster_url=COALESCE(tmdb_metadata.poster_url, excluded.poster_url),
                            backdrop_url=COALESCE(tmdb_metadata.backdrop_url, excluded.backdrop_url)
                        WHERE tmdb_metadata.runtime_minutes IS NULL
                          AND excluded.runtime_minutes IS NOT NULL;";
                    BindMetadata(cmd, row);
                    metaChange = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (metaChange > 0)
                {
                    metadataInserted += metaChange;
                }
                else
                {
                    metadataSkipped++;
                }

                if (row.Type == "movie")
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO availability_items
                        (tmdb_id, type, season, episode, status, next_check_at)
                        VALUES (@tmdb,'movie',-1,-1,'unknown',@now);");
                    cmd.AddWithValue("@tmdb", row.TmdbId);
                    cmd.AddWithValue("@now", nowUnix);
                    availabilityInserted += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO series_expansion_state
                        (series_tmdb_id, next_expand_at) VALUES (@tmdb,@now);");
                    cmd.AddWithValue("@tmdb", row.TmdbId);
                    cmd.AddWithValue("@now", nowUnix);
                    seriesExpansionInserted += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new CatalogueHitWriteResult(seen, inserted, metadataInserted, metadataSkipped, availabilityInserted, seriesExpansionInserted);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void BindMetadata(DbCommand cmd, TmdbMetadataRow row)
    {
        cmd.AddWithValue("@tmdb", row.TmdbId);
        cmd.AddWithValue("@type", row.Type);
        cmd.AddWithValue("@title", row.Title);
        cmd.AddWithValue("@year", (object?)row.Year ?? DBNull.Value, DbType.Int32);
        cmd.AddWithValue("@overview", (object?)row.Overview ?? DBNull.Value);
        cmd.AddWithValue("@poster", (object?)row.PosterUrl ?? DBNull.Value);
        cmd.AddWithValue("@backdrop", (object?)row.BackdropUrl ?? DBNull.Value);
        cmd.AddWithValue("@genres", row.Genres is null ? (object)DBNull.Value : System.Text.Json.JsonSerializer.Serialize(row.Genres));
        cmd.AddWithValue("@rating", (object?)row.OfficialRating ?? DBNull.Value);
        cmd.AddWithValue("@community", (object?)row.CommunityRating ?? DBNull.Value);
        cmd.AddWithValue("@origtitle", (object?)row.OriginalTitle ?? DBNull.Value);
        cmd.AddWithValue("@runtime", (object?)row.RuntimeMinutes ?? DBNull.Value);
        cmd.AddWithValue("@fetched", row.FetchedAt.ToUnixTimeSeconds());
    }

    public async Task<AvailabilityItemRow?> ClaimDueAvailabilityAsync(string owner, TimeSpan leaseDuration, DateTimeOffset now, string policyHash, CancellationToken ct, string? preferredType = null)
    {
        var rows = await ClaimDueAvailabilityBatchAsync(owner, leaseDuration, now, policyHash, 1, ct, preferredType).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    // SQLite only. PostgreSQL never executes the legacy policy/NULL/CASE scan.
    private async Task<AvailabilityItemRow?> ClaimDueAvailabilitySqliteAsync(string owner, TimeSpan leaseDuration, DateTimeOffset now, string policyHash, string? preferredType, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyHash);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var sqliteTx = tx;
            var preferredEpisode = string.Equals(preferredType, "episode", StringComparison.Ordinal);

            AvailabilityItemRow? row;
            if (preferredEpisode)
            {
                var cursor = await GetLongMetaInTransactionAsync(conn, sqliteTx, "availability.cursor.episode_series", ct).ConfigureAwait(false);
                row = await TryReadDueEpisodeAfterCursorAsync(conn, sqliteTx, now, policyHash, cursor, ct).ConfigureAwait(false)
                    ?? await TryReadDueEpisodeAfterCursorAsync(conn, sqliteTx, now, policyHash, null, ct).ConfigureAwait(false);
            }
            else
            {
                row = await TryReadDueAvailabilityAsync(conn, sqliteTx, now, policyHash, preferredType, ct).ConfigureAwait(false);
            }

            if (row is null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            var generation = row.ProbeGeneration + 1;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = sqliteTx;
                cmd.CommandText = @"UPDATE availability_items
                    SET lease_owner=@owner, lease_until=@until, probe_generation=@gen, attempt_count=attempt_count+1
                    WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
                      AND probe_generation=@oldGen
                      AND (lease_until IS NULL OR lease_until < @now);";
                cmd.AddWithValue("@owner", owner);
                cmd.AddWithValue("@until", now.Add(leaseDuration).ToUnixTimeSeconds());
                cmd.AddWithValue("@gen", generation);
                cmd.AddWithValue("@oldGen", row.ProbeGeneration);
                cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
                cmd.AddWithValue("@tmdb", row.TmdbId);
                cmd.AddWithValue("@type", row.Type);
                cmd.AddWithValue("@season", row.Season);
                cmd.AddWithValue("@episode", row.Episode);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return null;
                }
            }

            if (preferredEpisode)
            {
                await SetMetaInTransactionAsync(conn, sqliteTx, "availability.cursor.episode_series", row.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return row with { ProbeGeneration = generation, LeaseOwner = owner, AttemptCount = row.AttemptCount + 1 };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<AvailabilityItemRow?> TryReadDueAvailabilityAsync(
        DbConnection conn,
        DbTransaction tx,
        DateTimeOffset now,
        string policyHash,
        string? preferredType,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"SELECT tmdb_id,type,season,episode,status,checked_at,next_check_at,
                   candidate_magnet,candidate_info_hash,{ResolvedSizeSql("candidate_size", "candidate_size_bytes", "candidate_")},candidate_seeders,
                   candidate_indexer,candidate_source,probe_generation,lease_owner,attempt_count,negative_streak
            FROM availability_items
            WHERE (next_check_at <= @now OR probe_policy_hash IS NULL OR probe_policy_hash <> @policy)
              AND (lease_until IS NULL OR lease_until < @now)
              AND (@preferred IS NULL OR type=@preferred)
            ORDER BY priority DESC,
                     CASE WHEN checked_at IS NULL THEN 0 WHEN status='available' THEN 1 WHEN status='unavailable' THEN 2 ELSE 3 END,
                     next_check_at ASC
            LIMIT 1;";
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
        cmd.AddWithValue("@policy", policyHash);
        cmd.AddWithValue("@preferred", (object?)preferredType ?? DBNull.Value, DbType.String);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadAvailability(r) : null;
    }

    private static async Task<AvailabilityItemRow?> TryReadDueEpisodeAfterCursorAsync(
        DbConnection conn,
        DbTransaction tx,
        DateTimeOffset now,
        string policyHash,
        long? cursor,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"SELECT tmdb_id,type,season,episode,status,checked_at,next_check_at,
                   candidate_magnet,candidate_info_hash,{ResolvedSizeSql("candidate_size", "candidate_size_bytes", "candidate_")},candidate_seeders,
                   candidate_indexer,candidate_source,probe_generation,lease_owner,attempt_count,negative_streak
            FROM availability_items
            WHERE type='episode'
              AND (@cursor IS NULL OR tmdb_id > @cursor)
              AND (next_check_at <= @now OR probe_policy_hash IS NULL OR probe_policy_hash <> @policy)
              AND (lease_until IS NULL OR lease_until < @now)
            ORDER BY priority DESC,
                     tmdb_id ASC,
                     CASE WHEN checked_at IS NULL THEN 0 WHEN status='available' THEN 1 WHEN status='unavailable' THEN 2 ELSE 3 END,
                     season ASC,
                     episode ASC
            LIMIT 1;";
        cmd.AddWithValue("@cursor", (object?)cursor ?? DBNull.Value, DbType.Int64);
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
        cmd.AddWithValue("@policy", policyHash);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadAvailability(r) : null;
    }

    private static async Task<long?> GetLongMetaInTransactionAsync(DbConnection conn, DbTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM plugin_meta WHERE key=@k LIMIT 1;";
        cmd.AddWithValue("@k", key);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is null or DBNull)
        {
            return null;
        }

        return long.TryParse((string)value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static async Task SetMetaInTransactionAsync(DbConnection conn, DbTransaction tx, string key, string value, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO plugin_meta(key, value) VALUES(@k, @v)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        cmd.AddWithValue("@k", key);
        cmd.AddWithValue("@v", value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Recomputes and persists <c>tmdb_metadata.relevance_score</c> for the
    /// catalogue title an availability-sweep write just touched
    /// (p10-relevance-sort). Called on the SAME already-open <paramref
    /// name="conn"/>, inside the caller's <see cref="_writeLock"/> hold —
    /// it must never call <see cref="OpenAsync"/> or take the write lock
    /// itself, or a nested probe/available write would deadlock.
    ///
    /// A movie touch (<paramref name="availabilityType"/> == "movie")
    /// recomputes the movie's own row. An episode touch recomputes its
    /// PARENT SERIES row (<paramref name="tmdbId"/> is already the series'
    /// tmdb id for an episode-type availability row — see
    /// <see cref="ListVisibleSeriesRowsAsync(int,CancellationToken)"/>'s
    /// identical join) using the series' current available-episode count as
    /// its availability signal, so one newly-available episode nudges a
    /// long-buried series back up the list without waiting on every episode.
    ///
    /// Cost: one indexed SELECT (plus, for a series touch, one indexed
    /// COUNT over <c>availability_items</c>) and one single-row UPDATE — an
    /// O(1) write per touched item, never an O(catalogue) scan, satisfying
    /// the task's "cheap/precomputed ... never an O(catalogue) scan per list
    /// load" requirement.
    /// </summary>
    private static async Task RefreshRelevanceScoreAsync(DbConnection conn, int tmdbId, string availabilityType, DateTimeOffset now, CancellationToken ct)
    {
        var metadataType = string.Equals(availabilityType, "episode", StringComparison.Ordinal) ? "series" : availabilityType;

        double availabilityConfidence;
        if (string.Equals(metadataType, "series", StringComparison.Ordinal))
        {
            await using var countCmd = conn.CreateCommand();
            countCmd.CommandText = @"SELECT COUNT(*) FROM availability_items
                WHERE tmdb_id=@tmdb AND type='episode' AND status='available';";
            countCmd.AddWithValue("@tmdb", tmdbId);
            var availableEpisodes = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            // Three-or-more available episodes is treated as "fully relevant"
            // availability-wise for a series; fewer scales down linearly.
            availabilityConfidence = Math.Clamp(availableEpisodes / 3.0, 0.0, 1.0);
        }
        else
        {
            await using var statusCmd = conn.CreateCommand();
            statusCmd.CommandText = @"SELECT status FROM availability_items
                WHERE tmdb_id=@tmdb AND type=@type AND season=-1 AND episode=-1 LIMIT 1;";
            statusCmd.AddWithValue("@tmdb", tmdbId);
            statusCmd.AddWithValue("@type", metadataType);
            var status = await statusCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            availabilityConfidence = string.Equals(status, "available", StringComparison.Ordinal) ? 1.0 : 0.0;
        }

        await using var metaCmd = conn.CreateCommand();
        metaCmd.CommandText = @"SELECT community_rating, fetched_at FROM tmdb_metadata
            WHERE tmdb_id=@tmdb AND type=@type LIMIT 1;";
        metaCmd.AddWithValue("@tmdb", tmdbId);
        metaCmd.AddWithValue("@type", metadataType);
        await using var reader = await metaCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // Not yet ingested into tmdb_metadata (should not normally happen —
            // an availability row implies a catalogued title — but a missing
            // row is not this method's problem to fix; just skip the score
            // write rather than throw from a probe-completion hot path.
            return;
        }

        double? communityRating = reader.IsDBNull(0) ? null : reader.GetDouble(0);
        var fetchedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
        await reader.DisposeAsync().ConfigureAwait(false);

        var score = ComputeRelevanceScore(availabilityConfidence, communityRating, fetchedAt, now);

        await using var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = @"UPDATE tmdb_metadata SET relevance_score=@score WHERE tmdb_id=@tmdb AND type=@type;";
        updateCmd.AddWithValue("@score", score);
        updateCmd.AddWithValue("@tmdb", tmdbId);
        updateCmd.AddWithValue("@type", metadataType);
        await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The p10-relevance-sort scoring formula: a 0..1 blend of availability
    /// confidence (dominant — "most-available-first" is the default browse
    /// promise), newness (linear decay over a 90-day window off
    /// <c>tmdb_metadata.fetched_at</c> — the closest signal this layer has
    /// to "recently released/recently added"; see the class doc's schema v20
    /// note), and a popularity proxy (TMDB community/vote-average rating,
    /// normalised — the plugin does not currently persist TMDB's own
    /// "popularity" field, see the change doc's Notes for why that is
    /// explicitly out of scope here). Weights: 0.6 / 0.25 / 0.15.
    ///
    /// Deliberately excluded from this formula (see change doc Notes):
    /// favourites-adjacency and genre affinity (no per-user signal reaches
    /// this DB layer today) and recently-played-adjacency (blocked on the
    /// separate <c>recently-played-fix</c> task this task's ROI item names
    /// as its dependency for that specific signal).
    /// </summary>
    internal static double ComputeRelevanceScore(double availabilityConfidence, double? communityRating, DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var ageDays = Math.Max(0.0, (now - fetchedAt).TotalDays);
        var newness = Math.Clamp(1.0 - (ageDays / 90.0), 0.0, 1.0);
        var popularity = communityRating.HasValue ? Math.Clamp(communityRating.Value / 10.0, 0.0, 1.0) : 0.0;
        return Math.Clamp((availabilityConfidence * 0.6) + (newness * 0.25) + (popularity * 0.15), 0.0, 1.0);
    }

    public async Task<bool> CompleteAvailabilityProbeAsync(
        AvailabilityItemRow lease,
        string status,
        DateTimeOffset checkedAt,
        DateTimeOffset nextCheckAt,
        string policyHash,
        MagnetCacheEntry? candidate,
        string? errorKind,
        string? errorMessage,
        CancellationToken ct,
        int negativeStreak = 0)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        if (status != "unknown" && status != "available" && status != "unavailable")
        {
            throw new ArgumentException($"Unsupported availability status '{status}'", nameof(status));
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE availability_items SET
                    status=@status,
                    checked_at=@checked,
                    next_check_at=@next,
                    candidate_magnet=@magnet,
                    candidate_info_hash=@hash,
                    candidate_size=@size,
                    candidate_size_bytes=@sizeBytes,
                    candidate_size_bytes_magnet=@magnet,
                    candidate_size_bytes_info_hash=@hash,
                    candidate_seeders=@seeders,
                    candidate_indexer=@indexer,
                    candidate_source=@source,
                    probe_policy_hash=@policy,
                    last_error_kind=@errKind,
                    last_error_message=@errMsg,
                    lease_owner=NULL,
                    lease_until=NULL,
                    attempt_count=0,
                    negative_streak=@negStreak
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
                  AND lease_owner=@owner AND probe_generation=@generation;";
            cmd.AddWithValue("@negStreak", negativeStreak);
            cmd.AddWithValue("@status", status);
            cmd.AddWithValue("@checked", checkedAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@next", nextCheckAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@magnet", (object?)candidate?.Magnet ?? DBNull.Value);
            cmd.AddWithValue("@hash", (object?)candidate?.InfoHash ?? DBNull.Value);
            cmd.AddWithValue("@size", (object?)LegacySizeValue(candidate?.Size) ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@sizeBytes", (object?)candidate?.Size ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@seeders", (object?)candidate?.Seeders ?? DBNull.Value);
            cmd.AddWithValue("@indexer", (object?)candidate?.Indexer ?? DBNull.Value);
            cmd.AddWithValue("@source", (object?)candidate?.Source ?? DBNull.Value);
            cmd.AddWithValue("@policy", policyHash);
            cmd.AddWithValue("@errKind", (object?)SanitizeError(errorKind, 64) ?? DBNull.Value);
            cmd.AddWithValue("@errMsg", (object?)SanitizeError(errorMessage, 512) ?? DBNull.Value);
            cmd.AddWithValue("@tmdb", lease.TmdbId);
            cmd.AddWithValue("@type", lease.Type);
            cmd.AddWithValue("@season", lease.Season);
            cmd.AddWithValue("@episode", lease.Episode);
            cmd.AddWithValue("@owner", lease.LeaseOwner ?? string.Empty);
            cmd.AddWithValue("@generation", lease.ProbeGeneration);
            var updated = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            if (updated)
            {
                await RefreshRelevanceScoreAsync(conn, lease.TmdbId, lease.Type, checkedAt, ct).ConfigureAwait(false);
            }

            return updated;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task MarkAvailabilityAvailableAsync(int tmdbId, string type, int season, int episode, MagnetCacheEntry? candidate, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var now = DateTimeOffset.UtcNow;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO availability_items
                    (tmdb_id, type, season, episode, status, checked_at, next_check_at,
                     candidate_magnet, candidate_info_hash, candidate_size, candidate_size_bytes, candidate_size_bytes_magnet, candidate_size_bytes_info_hash, candidate_seeders,
                     candidate_indexer, candidate_source, last_error_kind, last_error_message,
                     lease_owner, lease_until)
                VALUES (@tmdb,@type,@season,@episode,'available',@checked,@next,
                    @magnet,@hash,@size,@sizeBytes,@magnet,@hash,@seeders,@indexer,@source,NULL,NULL,NULL,NULL)
                ON CONFLICT(tmdb_id, type, season, episode) DO UPDATE SET
                    status='available',
                    checked_at=excluded.checked_at,
                    next_check_at=excluded.next_check_at,
                    candidate_magnet=COALESCE(excluded.candidate_magnet, availability_items.candidate_magnet),
                    candidate_info_hash=COALESCE(excluded.candidate_info_hash, availability_items.candidate_info_hash),
                    candidate_size=COALESCE(excluded.candidate_size, availability_items.candidate_size),
                    candidate_size_bytes=CASE WHEN excluded.candidate_size IS NULL THEN availability_items.candidate_size_bytes ELSE excluded.candidate_size_bytes END,
                    candidate_size_bytes_magnet=CASE WHEN excluded.candidate_size IS NULL THEN availability_items.candidate_size_bytes_magnet ELSE excluded.candidate_size_bytes_magnet END,
                    candidate_size_bytes_info_hash=CASE WHEN excluded.candidate_size IS NULL THEN availability_items.candidate_size_bytes_info_hash ELSE excluded.candidate_size_bytes_info_hash END,
                    candidate_seeders=COALESCE(excluded.candidate_seeders, availability_items.candidate_seeders),
                    candidate_indexer=COALESCE(excluded.candidate_indexer, availability_items.candidate_indexer),
                    candidate_source=COALESCE(excluded.candidate_source, availability_items.candidate_source),
                    last_error_kind=NULL,
                    last_error_message=NULL,
                    lease_owner=NULL,
                    lease_until=NULL,
                    attempt_count=0,
                    negative_streak=0;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@checked", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@next", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@magnet", (object?)candidate?.Magnet ?? DBNull.Value);
            cmd.AddWithValue("@hash", (object?)candidate?.InfoHash ?? DBNull.Value);
            cmd.AddWithValue("@size", (object?)LegacySizeValue(candidate?.Size) ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@sizeBytes", (object?)candidate?.Size ?? DBNull.Value, DbType.Int64);
            cmd.AddWithValue("@seeders", (object?)candidate?.Seeders ?? DBNull.Value);
            cmd.AddWithValue("@indexer", (object?)candidate?.Indexer ?? DBNull.Value);
            cmd.AddWithValue("@source", (object?)candidate?.Source ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await RefreshRelevanceScoreAsync(conn, tmdbId, type, now, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> RescheduleAvailabilityTransientAsync(AvailabilityItemRow lease, DateTimeOffset nextCheckAt, string errorKind, string? errorMessage, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE availability_items SET
                    next_check_at=@next,
                    last_error_kind=@errKind,
                    last_error_message=@errMsg,
                    lease_owner=NULL,
                    lease_until=NULL
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
                  AND lease_owner=@owner AND probe_generation=@generation;";
            cmd.AddWithValue("@next", nextCheckAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@errKind", SanitizeError(errorKind, 64));
            cmd.AddWithValue("@errMsg", (object?)SanitizeError(errorMessage, 512) ?? DBNull.Value);
            cmd.AddWithValue("@tmdb", lease.TmdbId);
            cmd.AddWithValue("@type", lease.Type);
            cmd.AddWithValue("@season", lease.Season);
            cmd.AddWithValue("@episode", lease.Episode);
            cmd.AddWithValue("@owner", lease.LeaseOwner ?? string.Empty);
            cmd.AddWithValue("@generation", lease.ProbeGeneration);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Sets the claim priority for a single availability row. Higher priority
    /// is claimed first by the background sweep. Used by user-initiated paths
    /// to promote a specific item. Returns true if a row was updated.
    /// </summary>
    public async Task<bool> SetAvailabilityPriorityAsync(int tmdbId, string type, int season, int episode, int priority, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE availability_items SET priority=@priority
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode;";
            cmd.AddWithValue("@priority", priority);
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// availability-stale-candidate-reprobe-001 (ROI P12 dial #1/#2 follow-up):
    /// force an EAGER re-probe of every "stale available, no live candidates"
    /// row — an <c>availability_items</c> row that reads <c>status='available'</c>
    /// and was previously assessed to the point of caching a candidate
    /// (<c>candidate_magnet IS NOT NULL</c>) but now has ZERO live
    /// <c>source_candidates</c> rows (they expired out of / were pruned from the
    /// magnet cache). Such a row is actively LYING that the item is playable, so
    /// it is a WORSE offender than a never-probed row and must jump the queue:
    /// this makes it due NOW (<c>next_check_at=0</c>) and RAISES its claim
    /// priority to at least <paramref name="priority"/> (never lowers an already-
    /// higher one), so <see cref="ClaimDueAvailabilityAsync"/> picks it up ahead
    /// of the ordinary backlog. Only touches unleased rows (never steals an
    /// in-flight probe) and never touches <c>candidate_magnet</c> / status, so
    /// the browse-exclusion distinguisher is preserved until a real re-probe
    /// resolves the row. Returns the number of rows promoted.
    /// </summary>
    public async Task<int> MarkStaleAvailableItemsDueAsync(int priority, DateTimeOffset now, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"UPDATE availability_items
                SET next_check_at=0,
                    priority=CASE WHEN priority < @priority THEN @priority ELSE priority END
                WHERE status='available'
                  AND candidate_magnet IS NOT NULL
                  AND (lease_until IS NULL OR lease_until < @now)
                  -- (a) candidate expired out (ZERO surviving source_candidates rows) OR
                  -- (b) availability-deadswarm-eager-reprobe-001: every surviving
                  -- candidate is a confirmed threshold dead swarm. (a) OR (b) is exactly
                  -- no surviving candidate that is NOT a threshold dead swarm: one
                  -- anti-join instead of three correlated subqueries (1.05 s -> 0.6 s on
                  -- 123k available rows). Reuses CandidateIsThresholdDeadSwarmSql verbatim.
                  AND NOT EXISTS (
                      SELECT 1 FROM source_candidates sc
                      WHERE sc.tmdb_id=availability_items.tmdb_id
                        AND sc.type=availability_items.type
                        AND sc.season=availability_items.season
                        AND sc.episode=availability_items.episode
                        AND NOT ({CandidateIsThresholdDeadSwarmSql("sc", "@deadSwarmThreshold")})
                  );";
            cmd.AddWithValue("@priority", priority);
            cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@deadSwarmThreshold", DefaultDeadSwarmBrowsePruneThreshold);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Raises (never lowers) the priority of every episode availability row of
    /// a series so a user-initiated series-level request promotes its
    /// representative (and any other) episodes ahead of the background
    /// backlog. Returns the number of rows raised.
    /// </summary>
    public async Task<int> BumpSeriesAvailabilityPriorityAsync(int seriesTmdbId, int priority, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE availability_items SET priority=@priority
                WHERE tmdb_id=@tmdb AND type='episode' AND priority<@priority;";
            cmd.AddWithValue("@priority", priority);
            cmd.AddWithValue("@tmdb", seriesTmdbId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Reads the last recorded user-activity timestamp (a probe/on-demand path
    /// touched <c>availability.user_activity_at</c>), or null if never set.
    /// The background sweep uses this to yield while the user is actively
    /// driving on-demand probes.
    /// </summary>
    public async Task<DateTimeOffset?> GetUserActivityAtAsync(CancellationToken ct)
    {
        var raw = await GetMetaAsync("availability.user_activity_at", ct).ConfigureAwait(false);
        if (raw is null
            || !long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var secs))
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(secs);
    }

    /// <summary>
    /// Records that a user-initiated availability action just happened, so the
    /// background sweep yields for <c>AvailabilityYieldToUserSeconds</c>.
    /// </summary>
    public Task TouchUserActivityAsync(DateTimeOffset now, CancellationToken ct)
        => SetMetaAsync("availability.user_activity_at", now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ct);

    /// <summary>
    /// Priority value stamped onto an availability row by a user-initiated
    /// path (playback/details, materialise, autopilot prefetch, favourite
    /// ingest). It sits above the background default (0) so the sweep's
    /// priority-first claim ordering preempts to the user's item.
    /// </summary>
    public const int UserActivityPriority = 100;

    /// <summary>
    /// Wire-point for every user-initiated availability path: promote the
    /// target availability row's claim priority to <see cref="UserActivityPriority"/>
    /// (movie or a single episode) AND stamp the user-activity yield marker,
    /// in one call. The background sweep (priority-first + marker-honouring)
    /// then preempts to this item and backs off the UI. <paramref name="type"/>
    /// is <c>movie</c> or <c>episode</c>; a series/season promotion uses
    /// <see cref="PromoteSeriesForUserActivityAsync"/>. A missing row (nothing
    /// to promote) still stamps the marker — the user is active regardless.
    /// </summary>
    public async Task PromoteForUserActivityAsync(int tmdbId, string type, int? season, int? episode, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var (sSentinel, eSentinel) = ChannelItemId.ToSentinels(season, episode);
        if (type == "movie" || type == "episode")
        {
            await SetAvailabilityPriorityAsync(tmdbId, type, sSentinel, eSentinel, UserActivityPriority, ct)
                .ConfigureAwait(false);
        }

        await TouchUserActivityAsync(now, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Priority stamped onto an opportunistically-enqueued
    /// <c>magnet_cache_jobs</c> row (p6-magnet-cache-opportunistic-prefetch).
    /// Sits above the background sweep's default (0) so
    /// <see cref="ClaimNextMagnetCacheJobAsync"/>'s priority-first claim
    /// ordering preempts to the user's touched item ahead of any queued
    /// low-priority background-sweep backlog.
    /// </summary>
    public const int OpportunisticMagnetCachePriority = 100;

    /// <summary>
    /// Wire-point for every user-initiated action that touches a single
    /// movie/episode item (playback/details refresh, materialise, autopilot
    /// prefetch, favourite ingest): ENQUEUE a HIGH-priority
    /// <c>magnet_cache_jobs</c> row for the touched item, alongside (never
    /// replacing) the existing availability-priority + activity-marker stamp
    /// done by <see cref="PromoteForUserActivityAsync"/>. Movie/episode only —
    /// a series/season-level view has no single touched item to enqueue for
    /// (see <see cref="PromoteSeriesForUserActivityAsync"/>, which does not
    /// enqueue a magnet-cache job for the same reason). Reuses
    /// <see cref="EnqueueMagnetCacheJobAsync"/>'s max-never-lowered priority
    /// semantics, so re-touching an already-queued job only ever raises it.
    /// </summary>
    public async Task<int?> EnqueueOpportunisticMagnetCacheJobAsync(int tmdbId, string type, int? season, int? episode, string preset, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(preset);
        if (type != "movie" && type != "episode")
        {
            return null;
        }

        var (sSentinel, eSentinel) = ChannelItemId.ToSentinels(season, episode);
        return await EnqueueMagnetCacheJobAsync(tmdbId, type, sSentinel, eSentinel, preset, OpportunisticMagnetCachePriority, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Series/season-level counterpart to <see cref="PromoteForUserActivityAsync"/>:
    /// raise every episode availability row of the series to
    /// <see cref="UserActivityPriority"/> and stamp the user-activity marker.
    /// Used by favourite ingest of a series/season favourite where the exact
    /// episodes are materialised episode-by-episode.
    /// </summary>
    public async Task PromoteSeriesForUserActivityAsync(int seriesTmdbId, DateTimeOffset now, CancellationToken ct)
    {
        await BumpSeriesAvailabilityPriorityAsync(seriesTmdbId, UserActivityPriority, ct).ConfigureAwait(false);
        await TouchUserActivityAsync(now, ct).ConfigureAwait(false);
    }

    private static string? SanitizeError(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    public async Task<DueSeriesExpansionRow?> ClaimDueSeriesExpansionAsync(string owner, TimeSpan leaseDuration, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            int? seriesTmdb = null;
            var oldGeneration = 0;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"SELECT series_tmdb_id, probe_generation FROM series_expansion_state
                    WHERE next_expand_at <= @now AND (lease_until IS NULL OR lease_until < @now)
                    ORDER BY CASE WHEN last_expanded_at IS NULL THEN 0 ELSE 1 END, next_expand_at ASC
                    LIMIT 1;";
                cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    seriesTmdb = r.GetInt32(0);
                    oldGeneration = r.GetInt32(1);
                }
            }

            if (!seriesTmdb.HasValue)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            var generation = oldGeneration + 1;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE series_expansion_state
                    SET lease_owner=@owner, lease_until=@until, probe_generation=@gen
                    WHERE series_tmdb_id=@tmdb AND probe_generation=@oldGen
                      AND (lease_until IS NULL OR lease_until < @now);";
                cmd.AddWithValue("@owner", owner);
                cmd.AddWithValue("@until", now.Add(leaseDuration).ToUnixTimeSeconds());
                cmd.AddWithValue("@gen", generation);
                cmd.AddWithValue("@oldGen", oldGeneration);
                cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
                cmd.AddWithValue("@tmdb", seriesTmdb.Value);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return null;
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new DueSeriesExpansionRow(seriesTmdb.Value, generation, owner);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> CompleteSeriesExpansionAsync(
        DueSeriesExpansionRow lease,
        IReadOnlyList<TmdbEpisodeRow> episodes,
        IReadOnlyDictionary<(int Season, int Episode), (int EpisodeTmdbId, string? AirDate)> episodeIds,
        DateTimeOffset now,
        DateTimeOffset nextExpandAt,
        TimeSpan releaseDelay,
        int backgroundEpisodesPerSeries,
        TimeSpan deferredEpisodeDelay,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(episodes);
        ArgumentNullException.ThrowIfNull(episodeIds);

        // Breadth-first: only a small set of REPRESENTATIVE episodes per series
        // is enqueued as immediately due; the rest are deferred far into the
        // future so the background sweep does not probe every episode (the TV
        // churn). Series visibility keys off the representative(s). On-demand /
        // user probes bypass this queue and can check any episode immediately.
        // Representatives are the earliest-aired real episodes, falling back to
        // the lowest season/episode when no air dates are known.
        var reps = SelectRepresentativeEpisodes(episodes, Math.Max(1, backgroundEpisodesPerSeries));
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var row in episodes)
            {
                ct.ThrowIfCancellationRequested();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO tmdb_episode_cache
                        (series_tmdb_id, season, episode, title, overview, still_url, air_date, runtime_minutes, fetched_at)
                        VALUES (@series,@season,@episode,@title,@overview,@still,@air,@runtime,@fetched);");
                    cmd.AddWithValue("@series", row.SeriesTmdbId);
                    cmd.AddWithValue("@season", row.Season);
                    cmd.AddWithValue("@episode", row.Episode);
                    cmd.AddWithValue("@title", row.Title);
                    cmd.AddWithValue("@overview", (object?)row.Overview ?? DBNull.Value);
                    cmd.AddWithValue("@still", (object?)row.StillUrl ?? DBNull.Value);
                    cmd.AddWithValue("@air", (object?)row.AirDate ?? DBNull.Value);
                    cmd.AddWithValue("@runtime", (object?)row.RuntimeMinutes ?? DBNull.Value);
                    cmd.AddWithValue("@fetched", row.FetchedAt.ToUnixTimeSeconds());
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                episodeIds.TryGetValue((row.Season, row.Episode), out var ids);
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO series_episode_catalogue
                        (series_tmdb_id, episode_tmdb_id, season, episode, air_date, first_seen_at, last_seen_at)
                        VALUES (@series,@epTmdb,@season,@episode,@air,@now,@now)
                        ON CONFLICT(series_tmdb_id, season, episode) DO UPDATE SET
                            episode_tmdb_id=excluded.episode_tmdb_id,
                            air_date=excluded.air_date,
                            last_seen_at=excluded.last_seen_at;";
                    cmd.AddWithValue("@series", row.SeriesTmdbId);
                    cmd.AddWithValue("@epTmdb", ids.EpisodeTmdbId);
                    cmd.AddWithValue("@season", row.Season);
                    cmd.AddWithValue("@episode", row.Episode);
                    cmd.AddWithValue("@air", (object?)ids.AirDate ?? DBNull.Value);
                    cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var nextCheck = ComputeEpisodeNextCheck(row.AirDate, now, releaseDelay);
                if (!reps.Contains((row.Season, row.Episode)))
                {
                    // Non-representative: defer far into the future. Keep the
                    // later of the computed (air-date-derived) time and the
                    // deferral horizon so a not-yet-aired episode is never made
                    // due earlier than its release-derived schedule.
                    var deferred = now.Add(deferredEpisodeDelay);
                    if (deferred > nextCheck)
                    {
                        nextCheck = deferred;
                    }
                }

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR IGNORE INTO availability_items
                        (tmdb_id, type, season, episode, status, next_check_at)
                        VALUES (@series,'episode',@season,@episode,'unknown',@next);");
                    cmd.AddWithValue("@series", row.SeriesTmdbId);
                    cmd.AddWithValue("@season", row.Season);
                    cmd.AddWithValue("@episode", row.Episode);
                    cmd.AddWithValue("@next", nextCheck.ToUnixTimeSeconds());
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE series_expansion_state SET
                        last_expanded_at=@now,
                        next_expand_at=@next,
                        lease_owner=NULL,
                        lease_until=NULL,
                        last_error_kind=NULL,
                        last_error_message=NULL
                    WHERE series_tmdb_id=@series AND lease_owner=@owner AND probe_generation=@generation;";
                cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
                cmd.AddWithValue("@next", nextExpandAt.ToUnixTimeSeconds());
                cmd.AddWithValue("@series", lease.SeriesTmdbId);
                cmd.AddWithValue("@owner", lease.LeaseOwner);
                cmd.AddWithValue("@generation", lease.ProbeGeneration);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return false;
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static HashSet<(int Season, int Episode)> SelectRepresentativeEpisodes(IReadOnlyList<TmdbEpisodeRow> episodes, int count)
    {
        // Order: earliest parseable air date first (unparseable/absent sort
        // last), then lowest season, then lowest episode. The first `count`
        // become the immediately-due representatives.
        static (DateTimeOffset Air, int Season, int Episode) SortKey(TmdbEpisodeRow e)
        {
            var air = DateTimeOffset.MaxValue;
            if (!string.IsNullOrWhiteSpace(e.AirDate)
                && DateTimeOffset.TryParse(e.AirDate, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            {
                air = parsed;
            }

            return (air, e.Season, e.Episode);
        }

        var reps = new HashSet<(int Season, int Episode)>();
        foreach (var e in episodes.OrderBy(SortKey, RepresentativeComparer.Instance))
        {
            if (reps.Count >= count)
            {
                break;
            }

            reps.Add((e.Season, e.Episode));
        }

        return reps;
    }

    private sealed class RepresentativeComparer : IComparer<(DateTimeOffset Air, int Season, int Episode)>
    {
        public static readonly RepresentativeComparer Instance = new();

        public int Compare((DateTimeOffset Air, int Season, int Episode) x, (DateTimeOffset Air, int Season, int Episode) y)
        {
            var c = x.Air.CompareTo(y.Air);
            if (c != 0)
            {
                return c;
            }

            c = x.Season.CompareTo(y.Season);
            return c != 0 ? c : x.Episode.CompareTo(y.Episode);
        }
    }

    /// <summary>
    /// Computes the next_check_at boundary for an episode given its TMDB air
    /// date: if the air date parses and is still in the future, defer to
    /// <c>airDate + releaseDelay</c>; otherwise <paramref name="now"/> (due
    /// immediately). Shared by series-expansion scheduling and the
    /// availability-sweep claim path's future-aired pre-classification so
    /// both use one definition of "not yet aired".
    /// </summary>
    internal static DateTimeOffset ComputeEpisodeNextCheck(string? airDate, DateTimeOffset now, TimeSpan releaseDelay)
    {
        if (!string.IsNullOrWhiteSpace(airDate)
            && DateTimeOffset.TryParse(airDate, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            && parsed > now)
        {
            return parsed.Add(releaseDelay);
        }

        return now;
    }

    public async Task<bool> FailSeriesExpansionAsync(DueSeriesExpansionRow lease, DateTimeOffset nextExpandAt, string errorKind, string? errorMessage, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE series_expansion_state SET
                    next_expand_at=@next,
                    lease_owner=NULL,
                    lease_until=NULL,
                    last_error_kind=@kind,
                    last_error_message=@message
                WHERE series_tmdb_id=@series AND lease_owner=@owner AND probe_generation=@generation;";
            cmd.AddWithValue("@next", nextExpandAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@kind", SanitizeError(errorKind, 64));
            cmd.AddWithValue("@message", (object?)SanitizeError(errorMessage, 512) ?? DBNull.Value);
            cmd.AddWithValue("@series", lease.SeriesTmdbId);
            cmd.AddWithValue("@owner", lease.LeaseOwner);
            cmd.AddWithValue("@generation", lease.ProbeGeneration);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// dht-swarm-health: available items whose candidate infohash has no swarm
    /// measurement newer than <paramref name="staleBefore"/>, movies first, then
    /// episodes, each by catalogue relevance (what users see first is measured
    /// first). Bounded by <paramref name="limit"/>; the anti-join probes
    /// <c>swarm_health</c>'s primary key, and the outer scan rides
    /// <c>idx_availability_status_type</c> (status='available' only).
    /// </summary>
    public async Task<IReadOnlyList<SwarmHealthDueItem>> GetSwarmHealthDueItemsAsync(int limit, DateTimeOffset staleBefore, CancellationToken ct)
    {
        limit = Math.Max(1, limit);
        var list = new List<SwarmHealthDueItem>(limit);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        foreach (var (itemType, metaType) in new[] { ("movie", "movie"), ("episode", "series") })
        {
            if (list.Count >= limit)
            {
                break;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT a.tmdb_id, a.type, a.season, a.episode, LOWER(a.candidate_info_hash)
                FROM availability_items a
                LEFT JOIN tmdb_metadata m ON m.tmdb_id = a.tmdb_id AND m.type = @metaType
                WHERE a.status = 'available' AND a.type = @type
                  AND a.candidate_info_hash IS NOT NULL AND LENGTH(a.candidate_info_hash) = 40
                  AND NOT EXISTS (
                      SELECT 1 FROM swarm_health sh
                      WHERE sh.info_hash = LOWER(a.candidate_info_hash) AND sh.checked_at >= @stale)
                ORDER BY COALESCE(m.relevance_score, 0) DESC, a.tmdb_id, a.season, a.episode
                LIMIT @limit;";
            cmd.AddWithValue("@type", itemType);
            cmd.AddWithValue("@metaType", metaType);
            cmd.AddWithValue("@stale", staleBefore.ToUnixTimeSeconds());
            cmd.AddWithValue("@limit", limit - list.Count);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new SwarmHealthDueItem(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4)));
            }
        }

        return list;
    }

    /// <summary>dht-swarm-health: upserts swarm measurements keyed by infohash.</summary>
    public async Task UpsertSwarmHealthAsync(IReadOnlyCollection<SwarmHealthMeasurement> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO swarm_health (info_hash,tmdb_id,type,season,episode,dht_peers,checked_at)
                    VALUES (LOWER(@hash),@tmdb,@type,@season,@episode,@peers,@at)
                    ON CONFLICT (info_hash) DO UPDATE SET
                        tmdb_id = @tmdb, type = @type, season = @season, episode = @episode,
                        dht_peers = @peers, checked_at = @at;";
                cmd.AddWithValue("@hash", row.InfoHash);
                cmd.AddWithValue("@tmdb", row.TmdbId);
                cmd.AddWithValue("@type", row.Type);
                cmd.AddWithValue("@season", row.Season);
                cmd.AddWithValue("@episode", row.Episode);
                cmd.AddWithValue("@peers", Math.Max(0, row.DhtPeers));
                cmd.AddWithValue("@at", row.CheckedAt.ToUnixTimeSeconds());
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// dht-swarm-health: best measured DHT peer count per TMDB id for
    /// <paramref name="type"/> ("movie", or "episode" aggregated to its series
    /// TMDB id), considering only measurements newer than <paramref name="freshAfter"/>.
    /// Reads only the small <c>swarm_health</c> table via its (type, tmdb_id) index.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, int>> GetSwarmPeersByTmdbAsync(string type, DateTimeOffset freshAfter, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var map = new Dictionary<int, int>();
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, MAX(dht_peers) FROM swarm_health
            WHERE type = @type AND checked_at >= @fresh
            GROUP BY tmdb_id;";
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@fresh", freshAfter.ToUnixTimeSeconds());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            map[r.GetInt32(0)] = Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
        }

        return map;
    }

    /// <summary>
    /// p05-baseitem-writeback: <see cref="GetSwarmPeersByTmdbAsync"/> restricted to the
    /// given TMDB ids — the per-batch read of the BaseItem score sweep. Each lookup is an
    /// equality probe on <c>idx_swarm_health_item(type, tmdb_id)</c>, so the cost is
    /// O(batch), never a scan of every measurement on every tick.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, int>> GetSwarmPeersForTmdbIdsAsync(
        string type,
        IReadOnlyCollection<int> tmdbIds,
        DateTimeOffset freshAfter,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(tmdbIds);
        var map = new Dictionary<int, int>();
        var ids = tmdbIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return map;
        }

        const int Chunk = 500;
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        for (var offset = 0; offset < ids.Count; offset += Chunk)
        {
            var chunk = ids.Skip(offset).Take(Chunk).ToList();
            await using var cmd = conn.CreateCommand();
            var names = new string[chunk.Count];
            for (var i = 0; i < chunk.Count; i++)
            {
                names[i] = "@t" + i.ToString(CultureInfo.InvariantCulture);
                cmd.AddWithValue(names[i], chunk[i]);
            }

            cmd.CommandText = $@"SELECT tmdb_id, MAX(dht_peers) FROM swarm_health
                WHERE type = @type AND tmdb_id IN ({string.Join(',', names)}) AND checked_at >= @fresh
                GROUP BY tmdb_id;";
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@fresh", freshAfter.ToUnixTimeSeconds());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                map[r.GetInt32(0)] = Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
            }
        }

        return map;
    }

    public async Task<IReadOnlyList<VisibleMovieRow>> ListVisibleMovieRowsAsync(CancellationToken ct)
        => await ListVisibleMovieRowsAsync(DefaultDeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);

    /// <summary>
    /// Default dead-swarm re-confirmation threshold used by the parameterless
    /// browse overloads; mirrors <c>PluginConfiguration.DeadSwarmBrowsePruneThreshold</c>'s
    /// default so a caller without config sees the same behaviour.
    /// </summary>
    public const int DefaultDeadSwarmBrowsePruneThreshold = 2;

    public async Task<IReadOnlyList<VisibleMovieRow>> ListVisibleMovieRowsAsync(int deadSwarmThreshold, CancellationToken ct)
    {
        deadSwarmThreshold = Math.Max(1, deadSwarmThreshold);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT m.tmdb_id,m.type,m.title,m.year,m.overview,m.poster_url,m.backdrop_url,
                   m.genres_json,m.official_rating,m.community_rating,m.original_title,m.fetched_at,m.runtime_minutes,m.relevance_score,
                   ms.tmdb_id,ms.type,ms.season,ms.episode,ms.stub_path,ms.fuse_path,ms.materialised_at,
                   a.tmdb_id,a.type,a.season,a.episode,a.status,a.checked_at,a.next_check_at,
                   a.candidate_magnet,a.candidate_info_hash,{ResolvedSizeSql("a.candidate_size", "a.candidate_size_bytes", "a.candidate_")},a.candidate_seeders,
                   a.candidate_indexer,a.candidate_source,a.probe_generation,a.lease_owner,a.attempt_count,a.negative_streak
            FROM tmdb_metadata m
            LEFT JOIN materialised_state ms ON ms.tmdb_id=m.tmdb_id AND ms.type='movie'
            LEFT JOIN availability_items a ON a.tmdb_id=m.tmdb_id AND a.type='movie' AND a.season=-1 AND a.episode=-1
            WHERE m.type='movie' AND (
                ms.tmdb_id IS NOT NULL
                OR (a.status='available' AND (
                    (NOT EXISTS (
                        SELECT 1 FROM source_candidates sc
                        WHERE sc.tmdb_id=m.tmdb_id AND sc.type='movie' AND sc.season=-1 AND sc.episode=-1
                     ) AND {AvailableNeverAssessedSql("a")})
                    OR EXISTS (
                        SELECT 1 FROM source_candidates sc
                        WHERE sc.tmdb_id=m.tmdb_id AND sc.type='movie' AND sc.season=-1 AND sc.episode=-1
                          AND sc.validation_status <> 'invalid'
                          AND NOT ({CandidateIsThresholdDeadSwarmSql("sc", "@deadSwarmThreshold")})
                    )
                ))
            )
            ORDER BY CASE WHEN ms.tmdb_id IS NOT NULL THEN 0 ELSE 1 END,
                     m.relevance_score DESC,
                     COALESCE(ms.materialised_at, m.fetched_at) DESC;";
        cmd.AddWithValue("@deadSwarmThreshold", deadSwarmThreshold);
        var list = new List<VisibleMovieRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var meta = ReadTmdbMetadata(r, 0);
            MaterialisedStateRow? mat = r.IsDBNull(14) ? null : new MaterialisedStateRow(
                r.GetInt32(14), r.GetString(15), r.GetInt32(16), r.GetInt32(17), r.GetString(18), r.GetString(19), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(20)));
            AvailabilityItemRow? av = r.IsDBNull(21) ? null : ReadAvailability(r, 21);
            list.Add(new VisibleMovieRow(meta, mat, av));
        }

        return list;
    }

    /// <summary>
    /// The full movie catalogue (every discovered <c>tmdb_metadata</c> row of
    /// type "movie"), regardless of materialise/availability state — used by
    /// the search/BaseItem emission path (p6-search-list-surface-split) so an
    /// unavailable/unknown phantom still becomes a real, badge-able BaseItem
    /// even though <see cref="ListVisibleMovieRowsAsync(CancellationToken)"/>
    /// (the browse-LIST path) filters it out.
    /// </summary>
    public async Task<IReadOnlyList<VisibleMovieRow>> ListAllMovieRowsAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT m.tmdb_id,m.type,m.title,m.year,m.overview,m.poster_url,m.backdrop_url,
                   m.genres_json,m.official_rating,m.community_rating,m.original_title,m.fetched_at,m.runtime_minutes,m.relevance_score,
                   ms.tmdb_id,ms.type,ms.season,ms.episode,ms.stub_path,ms.fuse_path,ms.materialised_at,
                   a.tmdb_id,a.type,a.season,a.episode,a.status,a.checked_at,a.next_check_at,
                   a.candidate_magnet,a.candidate_info_hash,{ResolvedSizeSql("a.candidate_size", "a.candidate_size_bytes", "a.candidate_")},a.candidate_seeders,
                   a.candidate_indexer,a.candidate_source,a.probe_generation,a.lease_owner,a.attempt_count,a.negative_streak
            FROM tmdb_metadata m
            LEFT JOIN materialised_state ms ON ms.tmdb_id=m.tmdb_id AND ms.type='movie'
            LEFT JOIN availability_items a ON a.tmdb_id=m.tmdb_id AND a.type='movie' AND a.season=-1 AND a.episode=-1
            WHERE m.type='movie'
            ORDER BY COALESCE(ms.materialised_at, m.fetched_at) DESC;";
        var list = new List<VisibleMovieRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var meta = ReadTmdbMetadata(r, 0);
            MaterialisedStateRow? mat = r.IsDBNull(14) ? null : new MaterialisedStateRow(
                r.GetInt32(14), r.GetString(15), r.GetInt32(16), r.GetInt32(17), r.GetString(18), r.GetString(19), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(20)));
            AvailabilityItemRow? av = r.IsDBNull(21) ? null : ReadAvailability(r, 21);
            list.Add(new VisibleMovieRow(meta, mat, av));
        }

        return list;
    }

    public async Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(int minAvailableEpisodes, CancellationToken ct)
        => await ListVisibleSeriesRowsAsync(minAvailableEpisodes, DefaultDeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(int minAvailableEpisodes, int deadSwarmThreshold, CancellationToken ct)
    {
        minAvailableEpisodes = Math.Max(1, minAvailableEpisodes);
        deadSwarmThreshold = Math.Max(1, deadSwarmThreshold);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT m.tmdb_id,m.type,m.title,m.year,m.overview,m.poster_url,m.backdrop_url,
                   m.genres_json,m.official_rating,m.community_rating,m.original_title,m.fetched_at,m.runtime_minutes,m.relevance_score,
                   COALESCE(av.available_count,0), COALESCE(mat.materialised_count,0)
            FROM tmdb_metadata m
            LEFT JOIN (
                SELECT ai.tmdb_id, COUNT(*) AS available_count FROM availability_items ai
                WHERE ai.type='episode' AND ai.status='available'
                  AND (
                    (NOT EXISTS (
                        SELECT 1 FROM source_candidates sc
                        WHERE sc.tmdb_id=ai.tmdb_id AND sc.type='episode' AND sc.season=ai.season AND sc.episode=ai.episode
                     ) AND {AvailableNeverAssessedSql("ai")})
                    OR EXISTS (
                        SELECT 1 FROM source_candidates sc
                        WHERE sc.tmdb_id=ai.tmdb_id AND sc.type='episode' AND sc.season=ai.season AND sc.episode=ai.episode
                          AND sc.validation_status <> 'invalid'
                          AND NOT ({CandidateIsThresholdDeadSwarmSql("sc", "@deadSwarmThreshold")})
                    )
                  )
                GROUP BY ai.tmdb_id
            ) av ON av.tmdb_id=m.tmdb_id
            LEFT JOIN (
                SELECT tmdb_id, COUNT(*) AS materialised_count FROM materialised_state
                WHERE type='episode'
                GROUP BY tmdb_id
            ) mat ON mat.tmdb_id=m.tmdb_id
            LEFT JOIN (
                SELECT tmdb_id, COUNT(*) AS display_count FROM (
                    SELECT ai.tmdb_id, ai.season, ai.episode FROM availability_items ai
                    WHERE ai.type='episode' AND ai.status='available'
                      AND (
                        (NOT EXISTS (
                            SELECT 1 FROM source_candidates sc
                            WHERE sc.tmdb_id=ai.tmdb_id AND sc.type='episode' AND sc.season=ai.season AND sc.episode=ai.episode
                         ) AND {AvailableNeverAssessedSql("ai")})
                        OR EXISTS (
                            SELECT 1 FROM source_candidates sc
                            WHERE sc.tmdb_id=ai.tmdb_id AND sc.type='episode' AND sc.season=ai.season AND sc.episode=ai.episode
                              AND sc.validation_status <> 'invalid'
                              AND NOT ({CandidateIsThresholdDeadSwarmSql("sc", "@deadSwarmThreshold")})
                        )
                      )
                    UNION
                    SELECT tmdb_id, season, episode FROM materialised_state
                    WHERE type='episode'
                ) GROUP BY tmdb_id
            ) display ON display.tmdb_id=m.tmdb_id
            WHERE m.type='series' AND COALESCE(display.display_count,0) >= @min
            ORDER BY CASE WHEN COALESCE(mat.materialised_count,0) > 0 THEN 0 ELSE 1 END,
                     m.relevance_score DESC,
                     m.fetched_at DESC;";
        cmd.AddWithValue("@min", minAvailableEpisodes);
        cmd.AddWithValue("@deadSwarmThreshold", deadSwarmThreshold);
        var list = new List<VisibleSeriesRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new VisibleSeriesRow(
                ReadTmdbMetadata(r, 0),
                Convert.ToInt32(r.GetInt64(14)),
                Convert.ToInt32(r.GetInt64(15))));
        }

        return list;
    }

    public Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(CancellationToken ct)
        => ListVisibleSeriesRowsAsync(1, ct);

    /// <summary>
    /// The full series catalogue (every discovered <c>tmdb_metadata</c> row
    /// of type "series"), regardless of <c>SeriesMinAvailableEpisodes</c> —
    /// used by the search/BaseItem emission path (p6-search-list-surface-
    /// split) so a series with too few available episodes to appear in the
    /// browse LIST (<see cref="ListVisibleSeriesRowsAsync(int,CancellationToken)"/>)
    /// still becomes a real, badge-able BaseItem reachable via search.
    /// </summary>
    public async Task<IReadOnlyList<VisibleSeriesRow>> ListAllSeriesRowsAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT m.tmdb_id,m.type,m.title,m.year,m.overview,m.poster_url,m.backdrop_url,
                   m.genres_json,m.official_rating,m.community_rating,m.original_title,m.fetched_at,m.runtime_minutes,m.relevance_score,
                   COALESCE(av.available_count,0), COALESCE(mat.materialised_count,0)
            FROM tmdb_metadata m
            LEFT JOIN (
                SELECT tmdb_id, COUNT(*) AS available_count FROM availability_items
                WHERE type='episode' AND status='available'
                GROUP BY tmdb_id
            ) av ON av.tmdb_id=m.tmdb_id
            LEFT JOIN (
                SELECT tmdb_id, COUNT(*) AS materialised_count FROM materialised_state
                WHERE type='episode'
                GROUP BY tmdb_id
            ) mat ON mat.tmdb_id=m.tmdb_id
            WHERE m.type='series'
            ORDER BY m.fetched_at DESC;";
        var list = new List<VisibleSeriesRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new VisibleSeriesRow(
                ReadTmdbMetadata(r, 0),
                Convert.ToInt32(r.GetInt64(14)),
                Convert.ToInt32(r.GetInt64(15))));
        }

        return list;
    }

    public async Task<IReadOnlyList<VisibleSeasonRow>> ListVisibleSeasonsAsync(int seriesTmdbId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT season,
                   SUM(CASE WHEN source='available' THEN 1 ELSE 0 END) AS available_count,
                   SUM(CASE WHEN source='materialised' THEN 1 ELSE 0 END) AS materialised_count
            FROM (
                SELECT season, 'available' AS source FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND status='available'
                UNION ALL
                SELECT season, 'materialised' AS source FROM materialised_state
                WHERE tmdb_id=@series AND type='episode'
            )
            GROUP BY season
            ORDER BY season;";
        cmd.AddWithValue("@series", seriesTmdbId);
        var list = new List<VisibleSeasonRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new VisibleSeasonRow(seriesTmdbId, r.GetInt32(0), Convert.ToInt32(r.GetInt64(1)), Convert.ToInt32(r.GetInt64(2))));
        }

        return list;
    }

    public async Task<IReadOnlyList<(int SeriesTmdbId, int Season, int Episode)>> ListDisplayEpisodeIdsForVisibleSeriesAsync(int minAvailableEpisodes, CancellationToken ct)
    {
        minAvailableEpisodes = Math.Max(1, minAvailableEpisodes);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"WITH visible_series AS (
                SELECT tmdb_id FROM (
                    SELECT tmdb_id, season, episode FROM availability_items
                    WHERE type='episode' AND status='available'
                    UNION
                    SELECT tmdb_id, season, episode FROM materialised_state
                    WHERE type='episode'
                )
                GROUP BY tmdb_id
                HAVING COUNT(*) >= @min
            )
            SELECT series_tmdb_id, season, episode FROM tmdb_episode_cache
                WHERE series_tmdb_id IN (SELECT tmdb_id FROM visible_series)
            UNION
            SELECT tmdb_id, season, episode FROM availability_items
                WHERE type='episode' AND tmdb_id IN (SELECT tmdb_id FROM visible_series)
            UNION
            SELECT tmdb_id, season, episode FROM materialised_state
                WHERE type='episode' AND tmdb_id IN (SELECT tmdb_id FROM visible_series)
            ORDER BY series_tmdb_id, season, episode;";
        cmd.AddWithValue("@min", minAvailableEpisodes);
        var list = new List<(int SeriesTmdbId, int Season, int Episode)>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add((r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)));
        }

        return list;
    }

    public async Task<IReadOnlyList<(int SeriesTmdbId, int Season, int Episode)>> ListVisibleEpisodeIdsAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, season, episode FROM availability_items
                WHERE type='episode' AND status='available'
            UNION
            SELECT tmdb_id, season, episode FROM materialised_state
                WHERE type='episode'
            ORDER BY tmdb_id, season, episode;";
        var list = new List<(int SeriesTmdbId, int Season, int Episode)>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add((r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)));
        }

        return list;
    }

    public async Task<SeasonAvailabilitySummary> GetSeasonAvailabilitySummaryAsync(int seriesTmdbId, int season, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"WITH
            known AS (
                SELECT season, episode FROM tmdb_episode_cache
                WHERE series_tmdb_id=@series AND season=@season
                UNION
                SELECT season, episode FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND season=@season
                UNION
                SELECT season, episode FROM materialised_state
                WHERE tmdb_id=@series AND type='episode' AND season=@season
            ),
            playable AS (
                SELECT season, episode FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND season=@season AND status='available'
                UNION
                SELECT season, episode FROM materialised_state
                WHERE tmdb_id=@series AND type='episode' AND season=@season
            ),
            unavailable_only AS (
                SELECT season, episode FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND season=@season AND status='unavailable'
                EXCEPT
                SELECT season, episode FROM playable
            ),
            resolved AS (
                SELECT season, episode FROM playable
                UNION
                SELECT season, episode FROM unavailable_only
            )
            SELECT
                (SELECT COUNT(*) FROM known),
                (SELECT COUNT(*) FROM playable),
                (SELECT COUNT(*) FROM (SELECT season, episode FROM known EXCEPT SELECT season, episode FROM resolved)),
                (SELECT COUNT(*) FROM unavailable_only);";
        cmd.AddWithValue("@series", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return new SeasonAvailabilitySummary(0, 0, 0, 0);
        }

        return new SeasonAvailabilitySummary(
            Convert.ToInt32(r.GetInt64(0)),
            Convert.ToInt32(r.GetInt64(1)),
            Convert.ToInt32(r.GetInt64(2)),
            Convert.ToInt32(r.GetInt64(3)));
    }

    public async Task<bool> IsSeriesVisibleAsync(int seriesTmdbId, int minAvailableEpisodes, CancellationToken ct)
    {
        minAvailableEpisodes = Math.Max(1, minAvailableEpisodes);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM (
                SELECT season, episode FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND status='available'
                UNION
                SELECT season, episode FROM materialised_state
                WHERE tmdb_id=@series AND type='episode'
            );";
        cmd.AddWithValue("@series", seriesTmdbId);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(v, CultureInfo.InvariantCulture) >= minAvailableEpisodes;
    }

    public async Task<AvailabilityItemRow?> GetAvailabilityItemAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT tmdb_id,type,season,episode,status,checked_at,next_check_at,
                   candidate_magnet,candidate_info_hash,{ResolvedSizeSql("candidate_size", "candidate_size_bytes", "candidate_")},candidate_seeders,
                   candidate_indexer,candidate_source,probe_generation,lease_owner,attempt_count,negative_streak
            FROM availability_items
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
            LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadAvailability(r) : null;
    }

    /// <summary>
    /// badge-deadswarm-episode-parity-001: "this item (identified by the
    /// availability_items key) has at least one surviving (non-'invalid')
    /// <c>source_candidates</c> row AND every such surviving candidate is a
    /// THRESHOLD-EXCEEDED dead swarm" — i.e. a cold playback attempt would go
    /// straight to <c>magnet_dead_stale</c>. This is exactly the state dial #2's
    /// browse-prune (<see cref="ListVisibleMovieRowsAsync(int, CancellationToken)"/>)
    /// hides a movie for, but which season-detail episode listing (and the
    /// search/direct-link movie path) deliberately bypass — so the badge layer
    /// must surface it as a distinct "stale, re-probe pending" signal instead of
    /// an ordinary phantom. Reuses the SAME <see cref="CandidateIsThresholdDeadSwarmSql"/>
    /// predicate dial #2 uses (no duplication, no schema change). Requiring at
    /// least one surviving candidate keeps a brand-new/never-probed item (no
    /// source_candidates rows at all) OUT of this state — that item is a genuine
    /// fresh phantom, not a known-dead one.
    /// </summary>
    public async Task<bool> AllSurvivingCandidatesAreThresholdDeadSwarmAsync(
        int tmdbId, string type, int season, int episode, CancellationToken ct)
        => await AllSurvivingCandidatesAreThresholdDeadSwarmAsync(
            tmdbId, type, season, episode, DefaultDeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);

    /// <inheritdoc cref="AllSurvivingCandidatesAreThresholdDeadSwarmAsync(int, string, int, int, CancellationToken)"/>
    public async Task<bool> AllSurvivingCandidatesAreThresholdDeadSwarmAsync(
        int tmdbId, string type, int season, int episode, int deadSwarmThreshold, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        deadSwarmThreshold = Math.Max(1, deadSwarmThreshold);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT
                EXISTS (
                    SELECT 1 FROM source_candidates sc
                    WHERE sc.tmdb_id=@tmdb AND sc.type=@type AND sc.season=@season AND sc.episode=@episode
                      AND sc.validation_status <> 'invalid'
                )
                AND NOT EXISTS (
                    SELECT 1 FROM source_candidates sc
                    WHERE sc.tmdb_id=@tmdb AND sc.type=@type AND sc.season=@season AND sc.episode=@episode
                      AND sc.validation_status <> 'invalid'
                      AND NOT ({CandidateIsThresholdDeadSwarmSql("sc", "@deadSwarmThreshold")})
                );";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        cmd.AddWithValue("@deadSwarmThreshold", deadSwarmThreshold);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is not null and not DBNull && Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    public async Task<bool> IsEpisodeVisibleAsync(int seriesTmdbId, int season, int episode, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT 1 FROM materialised_state
                WHERE tmdb_id=@series AND type='episode' AND season=@season AND episode=@episode
            UNION ALL
            SELECT 1 FROM availability_items
                WHERE tmdb_id=@series AND type='episode' AND season=@season AND episode=@episode AND status='available'
            LIMIT 1;";
        cmd.AddWithValue("@series", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is not null and not DBNull;
    }

    // ---- user_prefs (per-user toggles) ----

    /// <summary>
    /// Read a user's toggles. A user with no <c>user_prefs</c> row falls back
    /// to <see cref="UserPrefs.Defaults"/> (all on) — an absent row means the
    /// user has never changed a toggle, not that anything is denied.
    /// </summary>
    public async Task<UserPrefs> GetUserPrefsAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT protect_favourites, show_phantoms, allow_eager
            FROM user_prefs WHERE user_id=@uid LIMIT 1;";
        cmd.AddWithValue("@uid", UserKey(userId));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return UserPrefs.Defaults;
        }

        return new UserPrefs(r.GetInt32(0) != 0, r.GetInt32(1) != 0, r.GetInt32(2) != 0);
    }

    /// <summary>
    /// Upsert a user's toggles, replacing any existing row for the user.
    /// </summary>
    public async Task UpsertUserPrefsAsync(Guid userId, UserPrefs prefs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO user_prefs
                    (user_id, protect_favourites, show_phantoms, allow_eager, updated_at)
                    VALUES (@uid, @pf, @sp, @ae, @now)
                ON CONFLICT(user_id) DO UPDATE SET
                    protect_favourites = excluded.protect_favourites,
                    show_phantoms      = excluded.show_phantoms,
                    allow_eager        = excluded.allow_eager,
                    updated_at         = excluded.updated_at;";
            cmd.AddWithValue("@uid", UserKey(userId));
            cmd.AddWithValue("@pf", prefs.ProtectFavourites ? 1 : 0);
            cmd.AddWithValue("@sp", prefs.ShowPhantoms ? 1 : 0);
            cmd.AddWithValue("@ae", prefs.AllowEager ? 1 : 0);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- user_hidden_items (per-user hidden set) ----

    /// <summary>
    /// Hide a catalogue title for a user. Idempotent — re-hiding just refreshes
    /// <c>hidden_at</c>. <paramref name="type"/> is <c>movie</c> or
    /// <c>series</c> (title-level; episodes follow their parent series).
    /// </summary>
    public async Task AddHiddenItemAsync(Guid userId, int tmdbId, string type, CancellationToken ct)
    {
        var normType = NormalizeHiddenType(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO user_hidden_items (user_id, tmdb_id, type, hidden_at)
                    VALUES (@uid, @tmdb, @type, @now)
                ON CONFLICT(user_id, tmdb_id, type) DO UPDATE SET
                    hidden_at = excluded.hidden_at;";
            cmd.AddWithValue("@uid", UserKey(userId));
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", normType);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Un-hide a title for a user. Idempotent — a no-op if not currently hidden.
    /// </summary>
    public async Task RemoveHiddenItemAsync(Guid userId, int tmdbId, string type, CancellationToken ct)
    {
        var normType = NormalizeHiddenType(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM user_hidden_items
                WHERE user_id=@uid AND tmdb_id=@tmdb AND type=@type;";
            cmd.AddWithValue("@uid", UserKey(userId));
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", normType);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// True iff the user has explicitly hidden this (tmdb_id, type) title.
    /// </summary>
    public async Task<bool> IsItemHiddenAsync(Guid userId, int tmdbId, string type, CancellationToken ct)
    {
        var normType = NormalizeHiddenType(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT 1 FROM user_hidden_items
            WHERE user_id=@uid AND tmdb_id=@tmdb AND type=@type LIMIT 1;";
        cmd.AddWithValue("@uid", UserKey(userId));
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", normType);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is not null and not DBNull;
    }

    /// <summary>
    /// All titles a user has hidden, most-recently-hidden first.
    /// </summary>
    public async Task<IReadOnlyList<HiddenItemRow>> ListHiddenItemsAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, hidden_at FROM user_hidden_items
            WHERE user_id=@uid ORDER BY hidden_at DESC, tmdb_id;";
        cmd.AddWithValue("@uid", UserKey(userId));
        var list = new List<HiddenItemRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new HiddenItemRow(r.GetInt32(0), r.GetString(1), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2))));
        }

        return list;
    }

    private async Task<HashSet<int>> HiddenTmdbIdsAsync(Guid userId, string type, CancellationToken ct)
    {
        var normType = NormalizeHiddenType(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id FROM user_hidden_items
            WHERE user_id=@uid AND type=@type;";
        cmd.AddWithValue("@uid", UserKey(userId));
        cmd.AddWithValue("@type", normType);
        var set = new HashSet<int>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            set.Add(r.GetInt32(0));
        }

        return set;
    }

    /// <summary>
    /// Public batch form of the user hidden-set lookup (ttfb-list-load-movie-
    /// render-profile): every (tmdb_id, type) a user has hidden, in ONE round
    /// trip. Callers that previously checked <see cref="IsItemHiddenAsync"/>
    /// once per catalogue item (an O(catalogue) round-trip chain) should
    /// fetch this set once per browse instead and check membership in
    /// memory. <see cref="Guid.Empty"/> (no user context) always returns an
    /// empty set without a DB round trip.
    /// </summary>
    public async Task<IReadOnlyCollection<int>> ListHiddenTmdbIdsAsync(Guid userId, string type, CancellationToken ct)
        => userId == Guid.Empty ? Array.Empty<int>() : await HiddenTmdbIdsAsync(userId, type, ct).ConfigureAwait(false);

    // ---- per-user visibility (composition over the server-wide queries) ----
    //
    // These filter the server-wide visibility results by the user's hidden set.
    // They are deliberately NOT wired into the cached channel-browse path (that
    // cache is not keyed per user — see docs/plans/channel-architecture.md and
    // the m14-per-user eval Surface 3); the per-user show/hide surface + rig
    // task consume them. Hiding is title-level: an episode is visible to a user
    // iff its parent series is both server-visible and not hidden by that user.

    public async Task<IReadOnlyList<VisibleMovieRow>> ListVisibleMovieRowsAsync(Guid userId, CancellationToken ct)
        => await ListVisibleMovieRowsAsync(userId, DefaultDeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<VisibleMovieRow>> ListVisibleMovieRowsAsync(Guid userId, int deadSwarmThreshold, CancellationToken ct)
    {
        var baseRows = await ListVisibleMovieRowsAsync(deadSwarmThreshold, ct).ConfigureAwait(false);
        var hidden = await HiddenTmdbIdsAsync(userId, "movie", ct).ConfigureAwait(false);
        if (hidden.Count == 0)
        {
            return baseRows;
        }

        var list = new List<VisibleMovieRow>(baseRows.Count);
        foreach (var row in baseRows)
        {
            if (!hidden.Contains(row.Metadata.TmdbId))
            {
                list.Add(row);
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(Guid userId, int minAvailableEpisodes, CancellationToken ct)
        => await ListVisibleSeriesRowsAsync(userId, minAvailableEpisodes, DefaultDeadSwarmBrowsePruneThreshold, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(Guid userId, int minAvailableEpisodes, int deadSwarmThreshold, CancellationToken ct)
    {
        var baseRows = await ListVisibleSeriesRowsAsync(minAvailableEpisodes, deadSwarmThreshold, ct).ConfigureAwait(false);
        var hidden = await HiddenTmdbIdsAsync(userId, "series", ct).ConfigureAwait(false);
        if (hidden.Count == 0)
        {
            return baseRows;
        }

        var list = new List<VisibleSeriesRow>(baseRows.Count);
        foreach (var row in baseRows)
        {
            if (!hidden.Contains(row.Metadata.TmdbId))
            {
                list.Add(row);
            }
        }

        return list;
    }

    public Task<IReadOnlyList<VisibleSeriesRow>> ListVisibleSeriesRowsAsync(Guid userId, CancellationToken ct)
        => ListVisibleSeriesRowsAsync(userId, 1, ct);

    public async Task<bool> IsSeriesVisibleAsync(Guid userId, int seriesTmdbId, int minAvailableEpisodes, CancellationToken ct)
    {
        if (await IsItemHiddenAsync(userId, seriesTmdbId, "series", ct).ConfigureAwait(false))
        {
            return false;
        }

        return await IsSeriesVisibleAsync(seriesTmdbId, minAvailableEpisodes, ct).ConfigureAwait(false);
    }

    public async Task<bool> IsEpisodeVisibleAsync(Guid userId, int seriesTmdbId, int season, int episode, CancellationToken ct)
    {
        // Hiding is title-level: an episode disappears for a user exactly when
        // its parent series is hidden. Otherwise defer to server-wide episode
        // visibility.
        if (await IsItemHiddenAsync(userId, seriesTmdbId, "series", ct).ConfigureAwait(false))
        {
            return false;
        }

        return await IsEpisodeVisibleAsync(seriesTmdbId, season, episode, ct).ConfigureAwait(false);
    }

    private static string UserKey(Guid userId)
        => userId.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>
    /// Validate and normalise a hidden-item type to the canonical
    /// <c>movie</c>/<c>series</c> tokens the <c>user_hidden_items.type</c>
    /// CHECK constraint accepts. Throws for anything else so a bad caller fails
    /// loudly instead of writing a row that can never match a query.
    /// </summary>
    private static string NormalizeHiddenType(string type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
#pragma warning disable CA1308 // Canonical hidden-item tokens are lowercase ('movie'/'series'), not identifiers used for round-trip display.
        return type.ToLowerInvariant() switch
#pragma warning restore CA1308
        {
            "movie" => "movie",
            "series" => "series",
            _ => throw new ArgumentException(
                "Hidden-item type must be 'movie' or 'series', got: " + type, nameof(type)),
        };
    }

    private static TmdbMetadataRow ReadTmdbMetadata(DbDataReader r, int offset)
    {
        string[]? genres = null;
        if (!r.IsDBNull(offset + 7))
        {
            try
            {
                genres = System.Text.Json.JsonSerializer.Deserialize<string[]>(r.GetString(offset + 7));
            }
            catch (System.Text.Json.JsonException)
            {
                genres = null;
            }
        }

        return new TmdbMetadataRow(
            r.GetInt32(offset),
            r.GetString(offset + 1),
            r.GetString(offset + 2),
            r.IsDBNull(offset + 3) ? null : r.GetInt32(offset + 3),
            r.IsDBNull(offset + 4) ? null : r.GetString(offset + 4),
            r.IsDBNull(offset + 5) ? null : r.GetString(offset + 5),
            r.IsDBNull(offset + 6) ? null : r.GetString(offset + 6),
            genres,
            r.IsDBNull(offset + 8) ? null : r.GetString(offset + 8),
            r.IsDBNull(offset + 9) ? null : r.GetDouble(offset + 9),
            r.IsDBNull(offset + 10) ? null : r.GetString(offset + 10),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(offset + 11)),
            r.IsDBNull(offset + 12) ? null : r.GetInt32(offset + 12),
            r.GetDouble(offset + 13));
    }

    private static AvailabilityItemRow ReadAvailability(DbDataReader r, int offset = 0)
        => new(
            r.GetInt32(offset),
            r.GetString(offset + 1),
            r.GetInt32(offset + 2),
            r.GetInt32(offset + 3),
            r.GetString(offset + 4),
            r.IsDBNull(offset + 5) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(offset + 5)),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(offset + 6)),
            r.IsDBNull(offset + 7) ? null : r.GetString(offset + 7),
            r.IsDBNull(offset + 8) ? null : r.GetString(offset + 8),
            r.IsDBNull(offset + 9) ? null : r.GetInt64(offset + 9),
            r.IsDBNull(offset + 10) ? null : r.GetInt32(offset + 10),
            r.IsDBNull(offset + 11) ? null : r.GetString(offset + 11),
            r.IsDBNull(offset + 12) ? null : r.GetString(offset + 12),
            r.GetInt32(offset + 13),
            r.IsDBNull(offset + 14) ? null : r.GetString(offset + 14),
            r.GetInt32(offset + 15),
            r.GetInt32(offset + 16));

    // ---- materialise_in_flight ----

    /// <summary>
    /// Attempts to claim the materialise_in_flight row for the given
    /// tuple. If no row exists, inserts one and returns true. If a row
    /// already exists, the claim is granted (the existing row is
    /// stolen and its started_at bumped to now) only when that row's
    /// started_at is OLDER than <paramref name="staleThreshold"/> —
    /// i.e. it can only belong to a materialise that crashed mid-
    /// flight and leaked the row (the process's own finally-block
    /// delete never ran), never to a genuinely still-running
    /// materialise, which by definition has a fresh started_at. This
    /// makes the leaked-claim recovery inline and deterministic
    /// (no reliance on <see cref="MaterialiseInFlightSweeper"/>'s
    /// startup-only sweep, which a claim younger than the threshold
    /// at sweep time would otherwise survive indefinitely). A fresh
    /// (non-stale) existing row still blocks the caller, exactly as
    /// before — this only widens the reclaim path for provably-leaked
    /// rows.
    /// </summary>
    /// <param name="staleThreshold">
    /// Age past which an existing row is presumed leaked and
    /// reclaimable inline. Pass <see cref="TimeSpan.MaxValue"/> (or
    /// omit) to disable inline reclaim and preserve the original
    /// insert-or-ignore-only behaviour.
    /// </param>
    public async Task<bool> TryInsertMaterialiseInFlightAsync(int tmdbId, string type, int season, int episode, CancellationToken ct, TimeSpan? staleThreshold = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var cutoff = staleThreshold.HasValue
                ? now.Subtract(staleThreshold.Value).ToUnixTimeSeconds()
                : long.MinValue;

            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO materialise_in_flight
                (tmdb_id, type, season, episode, started_at, owner)
                VALUES (@tmdb, @type, @season, @episode, @now, @owner)
                ON CONFLICT (tmdb_id, type, season, episode)
                DO UPDATE SET started_at = excluded.started_at, owner = excluded.owner
                WHERE materialise_in_flight.started_at < @cutoff;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@cutoff", cutoff);
            cmd.AddWithValue("@owner", HostId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpsertMaterialiseInFlightAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        _ = await TryInsertMaterialiseInFlightAsync(tmdbId, type, season, episode, ct).ConfigureAwait(false);
    }

    public async Task DeleteMaterialiseInFlightAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM materialise_in_flight
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> IsMaterialiseInFlightAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        var started = await GetMaterialiseInFlightStartedAtAsync(tmdbId, type, season, episode, ct).ConfigureAwait(false);
        return started.HasValue;
    }

    public async Task<DateTimeOffset?> GetMaterialiseInFlightStartedAtAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT started_at FROM materialise_in_flight
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
            LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (v is null || v is DBNull)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(v, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Purges stale <c>materialise_in_flight</c> rows, owner-aware.
    ///
    /// Per the multiwriter audit
    /// (docs/tasks/p4-phantomdb-multiwriter-audit.md), a shared-DB startup
    /// sweeper cannot assume every row younger than the normal stale
    /// threshold belongs to an actively-running materialise "on this very
    /// process" — with N replicas sharing the DB file, a fresh row may
    /// belong to a DIFFERENT, still-live replica. So this purge treats
    /// rows differently depending on whether they carry THIS instance's
    /// <see cref="HostId"/> in their <c>owner</c> column:
    ///
    ///   * Rows owned by THIS host (<paramref name="threshold"/>): the
    ///     original semantics — presumed leaked once older than the
    ///     configured (short) stale window, because only this process
    ///     could have written them.
    ///   * Rows owned by ANY OTHER host, or with a NULL/legacy owner
    ///     (<paramref name="foreignOwnerThreshold"/>): purged ONLY past a
    ///     much longer hard crash-recovery TTL, since a fresh row here may
    ///     be a genuinely in-flight materialise on a live sibling replica —
    ///     never stolen out from under it just because it crossed the
    ///     short single-process threshold.
    ///
    /// Returns the count of rows deleted so the Stage 4 startup sweeper can
    /// log it.
    /// </summary>
    /// <param name="threshold">
    /// Age past which a row owned by THIS host is presumed leaked.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="foreignOwnerThreshold">
    /// Age past which a row owned by a DIFFERENT host (or with a
    /// NULL/legacy owner) is presumed leaked — a hard crash-recovery TTL,
    /// intentionally much longer than <paramref name="threshold"/> so a
    /// live sibling replica's fresh claim is never purged out from under
    /// it. Defaults to <c>threshold</c> scaled by
    /// <see cref="ForeignOwnerHardTtlMultiplier"/> when omitted.
    /// </param>
    public async Task<int> PurgeStaleMaterialiseInFlightAsync(TimeSpan threshold, CancellationToken ct, TimeSpan? foreignOwnerThreshold = null)
    {
        var foreignThreshold = foreignOwnerThreshold ?? TimeSpan.FromTicks(threshold.Ticks * ForeignOwnerHardTtlMultiplier);
        if (foreignThreshold < threshold)
        {
            // Never let the foreign-owner window be tighter than the
            // same-host window — that would defeat the whole point of
            // distinguishing them (a caller-supplied inversion is almost
            // certainly a mistake, not intent).
            foreignThreshold = threshold;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateSql(@"DELETE FROM materialise_in_flight
                WHERE (owner IS @self AND started_at < @ownCutoff)
                   OR (owner IS NOT @self AND started_at < @foreignCutoff);");
            var now = DateTimeOffset.UtcNow;
            cmd.AddWithValue("@self", HostId);
            cmd.AddWithValue("@ownCutoff", now.Subtract(threshold).ToUnixTimeSeconds());
            cmd.AddWithValue("@foreignCutoff", now.Subtract(foreignThreshold).ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Default multiplier applied to a caller's own-host stale threshold to
    /// derive the hard crash-recovery TTL for a foreign-owned (or legacy
    /// NULL-owner) <c>materialise_in_flight</c> row when the caller does not
    /// supply an explicit <see cref="TimeSpan"/>. Deliberately large: this
    /// window only exists to reclaim a row from a replica that is actually
    /// gone (crashed and never coming back for it), not to race a live one.
    /// </summary>
    public const int ForeignOwnerHardTtlMultiplier = 6;

    // ---- materialised_state ----

    /// <summary>
    /// Inserts a materialised_state row. Uses INSERT OR REPLACE so a
    /// re-materialise of the same (tmdb, type, season, episode) tuple
    /// overwrites the previous path pair atomically rather than
    /// throwing — re-materialise IS the expected upsert path (e.g.
    /// gostream re-cached an evicted file under a new stub path).
    /// </summary>
    /// <param name="materialisedAt">
    /// Optional explicit <c>materialised_at</c> stamp. Omit (default: now)
    /// for a genuine new materialise. A caller that must put a row BACK
    /// after provisionally claiming/removing it (e.g.
    /// <see cref="Materialisation.EvictionSweeper"/> re-inserting on a
    /// failed gostream remove) should pass the ORIGINAL value through so
    /// re-inserting a not-actually-evicted row does not reset its idle
    /// clock and make it look freshly materialised.
    /// </param>
    public async Task InsertMaterialisedStateAsync(int tmdbId, string type, int season, int episode, string stubPath, string fusePath, CancellationToken ct, DateTimeOffset? materialisedAt = null, MaterialisedSource? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(stubPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fusePath);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            cmd.Transaction = tx;
            var stamp = (materialisedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO materialised_state
                (tmdb_id, type, season, episode, stub_path, fuse_path, materialised_at)
                VALUES (@tmdb, @type, @season, @episode, @stub, @fuse, @now);");
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@stub", stubPath);
            cmd.AddWithValue("@fuse", fusePath);
            cmd.AddWithValue("@now", stamp);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // Preserve a failed eviction's explicit original state; genuine new
            // writes replace/clear the snapshot even when their paths are equal.
            if (source is not null || materialisedAt is null)
            {
                cmd.Parameters.Clear();
                cmd.CommandText = source is null
                    ? "DELETE FROM plugin_meta WHERE key=@key;"
                    : "INSERT INTO plugin_meta(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                cmd.AddWithValue("@key", MaterialisedSourceKey(tmdbId, type, season, episode));
                if (source is not null)
                    cmd.AddWithValue("@value", System.Text.Json.JsonSerializer.Serialize(new MaterialisedSourceBinding(1, stubPath, fusePath, stamp, source)));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<MaterialisedStateRow?> GetMaterialisedStateAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, season, episode, stub_path, fuse_path, materialised_at
            FROM materialised_state
            WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode
            LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new MaterialisedStateRow(
            r.GetInt32(0),
            r.GetString(1),
            r.GetInt32(2),
            r.GetInt32(3),
            r.GetString(4),
            r.GetString(5),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)));
    }

    /// <summary>
    /// Batched, season-keyed form of <see cref="GetMaterialisedStateAsync"/> for
    /// episodes: every materialised episode of (series, season) in ONE round
    /// trip, keyed by episode number (ttfb-list-load-episode-render-profile).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, MaterialisedStateRow>> ListMaterialisedEpisodesForSeasonAsync(
        int seriesTmdbId, int season, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, season, episode, stub_path, fuse_path, materialised_at
            FROM materialised_state
            WHERE tmdb_id=@tmdb AND type='episode' AND season=@season;";
        cmd.AddWithValue("@tmdb", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        var result = new Dictionary<int, MaterialisedStateRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new MaterialisedStateRow(
                r.GetInt32(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetInt32(3),
                r.GetString(4),
                r.GetString(5),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)));
            result.TryAdd(row.Episode, row);
        }

        return result;
    }

    public async Task<IReadOnlyList<MaterialisedStateRow>> ListMaterialisedStateAsync(string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, season, episode, stub_path, fuse_path, materialised_at
            FROM materialised_state WHERE type=@type
            ORDER BY materialised_at DESC;";
        cmd.AddWithValue("@type", type);
        var list = new List<MaterialisedStateRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new MaterialisedStateRow(
                r.GetInt32(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetInt32(3),
                r.GetString(4),
                r.GetString(5),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6))));
        }

        return list;
    }

    /// <summary>
    /// Deletes a <c>materialised_state</c> row. Returns the number of rows
    /// actually deleted (0 or 1) so a caller can use this as an atomic
    /// "claim" — under concurrent writers/sweepers racing the SAME row,
    /// exactly one caller's delete affects a row; every other concurrent
    /// caller sees 0 and knows another writer already claimed/evicted it,
    /// rather than both proceeding to double-act on the same materialised
    /// item (see <see cref="Materialisation.EvictionSweeper"/>).
    /// </summary>
    public async Task<int> DeleteMaterialisedStateAsync(int tmdbId, string type, int season, int episode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM materialised_state
                WHERE tmdb_id=@tmdb AND type=@type AND season=@season AND episode=@episode;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> CountOtherMaterialisedReferencesAsync(
        int tmdbId,
        string type,
        int season,
        int episode,
        string stubPath,
        string? infoHash,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(stubPath);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*)
            FROM materialised_state ms
            WHERE NOT (ms.tmdb_id=@tmdb AND ms.type=@type AND ms.season=@season AND ms.episode=@episode)
              AND (
                    ms.stub_path=@stub
                    OR (
                        @hash <> ''
                        AND EXISTS (
                            SELECT 1
                            FROM magnet_cache mc
                            WHERE mc.tmdb_id=ms.tmdb_id
                              AND mc.type=ms.type
                              AND mc.season=CASE WHEN ms.season < 0 THEN 0 ELSE ms.season END
                              AND mc.episode=CASE WHEN ms.episode < 0 THEN 0 ELSE ms.episode END
                              AND mc.info_hash=@hash
                        )
                    )
                  );";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        cmd.AddWithValue("@stub", stubPath);
        cmd.AddWithValue("@hash", string.IsNullOrWhiteSpace(infoHash) ? string.Empty : infoHash);
        var count = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    // ---- bulk_materialise_* ----

    public static string ComputeBulkMaterialiseRequestId(string userId, string parentExternalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentExternalId);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userId + ":" + parentExternalId));
        return Convert.ToHexStringLower(bytes);
    }

    public async Task UpsertBulkMaterialiseRequestAsync(BulkMaterialiseRequestRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO bulk_materialise_requests
                (request_id,user_id,parent_external_id,parent_kind,tmdb_id,season,trigger,status,requested_at,updated_at,last_error,last_unfavorited_at,generation)
                VALUES (@request,@user,@parent,@kind,@tmdb,@season,@trigger,@status,@requested,@updated,@error,@unfav,@generation)
                ON CONFLICT(request_id) DO UPDATE SET
                    user_id=excluded.user_id,
                    parent_external_id=excluded.parent_external_id,
                    parent_kind=excluded.parent_kind,
                    tmdb_id=excluded.tmdb_id,
                    season=excluded.season,
                    trigger=excluded.trigger,
                    status=excluded.status,
                    updated_at=excluded.updated_at,
                    last_error=excluded.last_error,
                    last_unfavorited_at=excluded.last_unfavorited_at,
                    generation=excluded.generation;";
            BindBulkRequest(cmd, row);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<BulkMaterialiseRequestRow?> GetBulkMaterialiseRequestAsync(string requestId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT request_id,user_id,parent_external_id,parent_kind,tmdb_id,season,trigger,status,requested_at,updated_at,last_error,last_unfavorited_at,generation
            FROM bulk_materialise_requests WHERE request_id=@request LIMIT 1;";
        cmd.AddWithValue("@request", requestId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadBulkRequest(r) : null;
    }

    public async Task UpsertBulkMaterialiseItemAsync(BulkMaterialiseItemRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO bulk_materialise_items
                (request_id,tmdb_id,type,season,episode,status,generation,claim_token,attempts,next_run_at,updated_at,last_error)
                VALUES (@request,@tmdb,@type,@season,@episode,@status,@generation,@claim,@attempts,@next,@updated,@error)
                ON CONFLICT(request_id,tmdb_id,type,season,episode) DO UPDATE SET
                    status=excluded.status,
                    generation=excluded.generation,
                    claim_token=excluded.claim_token,
                    attempts=excluded.attempts,
                    next_run_at=excluded.next_run_at,
                    updated_at=excluded.updated_at,
                    last_error=excluded.last_error;";
            BindBulkItem(cmd, row);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<BulkMaterialiseItemRow>> ListBulkMaterialiseItemsAsync(string requestId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT request_id,tmdb_id,type,season,episode,status,generation,claim_token,attempts,next_run_at,updated_at,last_error
            FROM bulk_materialise_items WHERE request_id=@request ORDER BY season, episode;";
        cmd.AddWithValue("@request", requestId);
        var list = new List<BulkMaterialiseItemRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadBulkItem(r));
        }

        return list;
    }

    public async Task<IReadOnlyList<BulkMaterialiseItemRow>> PeekDueBulkMaterialiseItemsAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return Array.Empty<BulkMaterialiseItemRow>();
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT request_id,tmdb_id,type,season,episode,status,generation,claim_token,attempts,next_run_at,updated_at,last_error
            FROM bulk_materialise_items
            WHERE status IN ('pending','retry') AND next_run_at <= @now
            ORDER BY next_run_at ASC, updated_at ASC
            LIMIT @limit;";
        cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
        cmd.AddWithValue("@limit", limit);
        var list = new List<BulkMaterialiseItemRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadBulkItem(r));
        }

        return list;
    }

    public async Task<bool> TryClaimBulkMaterialiseItemAsync(
        string requestId,
        int tmdbId,
        string type,
        int season,
        int episode,
        int generation,
        string claimToken,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE bulk_materialise_items
                SET status='running', claim_token=@claim, attempts=attempts+1, updated_at=@now
                WHERE request_id=@request AND tmdb_id=@tmdb AND type=@type
                  AND season=@season AND episode=@episode AND generation=@generation
                  AND status IN ('pending','retry') AND next_run_at <= @now;";
            cmd.AddWithValue("@request", requestId);
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@generation", generation);
            cmd.AddWithValue("@claim", claimToken);
            cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> CompleteBulkMaterialiseItemAsync(
        string requestId,
        int tmdbId,
        string type,
        int season,
        int episode,
        int generation,
        string claimToken,
        string status,
        DateTimeOffset nextRunAt,
        string? lastError,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE bulk_materialise_items
                SET status=@status, claim_token=NULL, next_run_at=@next, updated_at=@now, last_error=@error
                WHERE request_id=@request AND tmdb_id=@tmdb AND type=@type
                  AND season=@season AND episode=@episode AND generation=@generation
                  AND claim_token=@claim;";
            cmd.AddWithValue("@request", requestId);
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@season", season);
            cmd.AddWithValue("@episode", episode);
            cmd.AddWithValue("@generation", generation);
            cmd.AddWithValue("@claim", claimToken);
            cmd.AddWithValue("@status", status);
            cmd.AddWithValue("@next", nextRunAt.ToUnixTimeSeconds());
            cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@error", (object?)lastError ?? DBNull.Value);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> ResetStaleBulkMaterialiseItemsAsync(TimeSpan staleAge, DateTimeOffset now, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE bulk_materialise_items
                SET status='retry', claim_token=NULL, next_run_at=@now, updated_at=@now, last_error='stale_running_reset'
                WHERE status='running' AND updated_at < @cutoff;";
            cmd.AddWithValue("@now", now.ToUnixTimeSeconds());
            cmd.AddWithValue("@cutoff", now.Subtract(staleAge).ToUnixTimeSeconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void BindBulkRequest(DbCommand cmd, BulkMaterialiseRequestRow row)
    {
        cmd.AddWithValue("@request", row.RequestId);
        cmd.AddWithValue("@user", row.UserId);
        cmd.AddWithValue("@parent", row.ParentExternalId);
        cmd.AddWithValue("@kind", row.ParentKind);
        cmd.AddWithValue("@tmdb", row.TmdbId);
        cmd.AddWithValue("@season", row.Season);
        cmd.AddWithValue("@trigger", row.Trigger);
        cmd.AddWithValue("@status", row.Status);
        cmd.AddWithValue("@requested", row.RequestedAt.ToUnixTimeSeconds());
        cmd.AddWithValue("@updated", row.UpdatedAt.ToUnixTimeSeconds());
        cmd.AddWithValue("@error", (object?)row.LastError ?? DBNull.Value);
        cmd.AddWithValue("@unfav", row.LastUnfavoritedAt.HasValue ? row.LastUnfavoritedAt.Value.ToUnixTimeSeconds() : DBNull.Value);
        cmd.AddWithValue("@generation", row.Generation);
    }

    private static BulkMaterialiseRequestRow ReadBulkRequest(DbDataReader r)
        => new(
            r.GetString(0),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.GetInt32(4),
            r.GetInt32(5),
            r.GetString(6),
            r.GetString(7),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)),
            r.IsDBNull(10) ? null : r.GetString(10),
            r.IsDBNull(11) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(11)),
            r.GetInt32(12));

    private static void BindBulkItem(DbCommand cmd, BulkMaterialiseItemRow row)
    {
        cmd.AddWithValue("@request", row.RequestId);
        cmd.AddWithValue("@tmdb", row.TmdbId);
        cmd.AddWithValue("@type", row.Type);
        cmd.AddWithValue("@season", row.Season);
        cmd.AddWithValue("@episode", row.Episode);
        cmd.AddWithValue("@status", row.Status);
        cmd.AddWithValue("@generation", row.Generation);
        cmd.AddWithValue("@claim", (object?)row.ClaimToken ?? DBNull.Value);
        cmd.AddWithValue("@attempts", row.Attempts);
        cmd.AddWithValue("@next", row.NextRunAt.ToUnixTimeSeconds());
        cmd.AddWithValue("@updated", row.UpdatedAt.ToUnixTimeSeconds());
        cmd.AddWithValue("@error", (object?)row.LastError ?? DBNull.Value);
    }

    private static BulkMaterialiseItemRow ReadBulkItem(DbDataReader r)
        => new(
            r.GetString(0),
            r.GetInt32(1),
            r.GetString(2),
            r.GetInt32(3),
            r.GetInt32(4),
            r.GetString(5),
            r.GetInt32(6),
            r.IsDBNull(7) ? null : r.GetString(7),
            r.GetInt32(8),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)),
            r.IsDBNull(11) ? null : r.GetString(11));

    // ---- tmdb_external_ids ----

    /// <summary>
    /// Reads the cached (tmdb_id, type) → imdb_id mapping. Returns
    /// <c>null</c> if no row exists. A returned row with
    /// <c>ImdbId == null</c> is a negative-cache entry; callers that
    /// care about negative-cache TTL must inspect <c>FetchedAt</c>.
    /// </summary>
    public async Task<TmdbExternalIdRow?> GetImdbIdAsync(int tmdbId, string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT imdb_id, fetched_at FROM tmdb_external_ids
            WHERE tmdb_id=@tmdb AND type=@type LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var imdbId = r.IsDBNull(0) ? null : r.GetString(0);
        var fetchedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1));
        return new TmdbExternalIdRow(imdbId, fetchedAt);
    }

    /// <summary>
    /// Upserts the (tmdb_id, type) → imdb_id mapping. A null
    /// <paramref name="imdbId"/> writes a negative-cache row.
    /// </summary>
    public async Task SetImdbIdAsync(int tmdbId, string type, string? imdbId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO tmdb_external_ids
                (tmdb_id, type, imdb_id, fetched_at)
                VALUES (@tmdb, @type, @imdb, @now)
                ON CONFLICT(tmdb_id, type) DO UPDATE SET
                    imdb_id = excluded.imdb_id,
                    fetched_at = excluded.fetched_at;";
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@type", type);
            cmd.AddWithValue("@imdb", (object?)imdbId ?? DBNull.Value);
            cmd.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- tmdb_metadata ----

    /// <summary>
    /// Upserts a (tmdb_id, type) metadata row. INSERT OR REPLACE
    /// semantics: the latest fetch wins. <paramref name="row"/>'s
    /// <see cref="TmdbMetadataRow.Genres"/> is serialised as a JSON
    /// array; null is stored as SQL NULL.
    /// </summary>
    public async Task UpsertTmdbMetadataAsync(TmdbMetadataRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentException.ThrowIfNullOrWhiteSpace(row.Type);
        ArgumentException.ThrowIfNullOrWhiteSpace(row.Title);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO tmdb_metadata
                (tmdb_id, type, title, year, overview, poster_url, backdrop_url,
                 genres_json, official_rating, community_rating, original_title, runtime_minutes, fetched_at)
                VALUES (@tmdb,@type,@title,@year,@overview,@poster,@backdrop,
                        @genres,@rating,@community,@origtitle,@runtime,@fetched);");
            cmd.AddWithValue("@tmdb", row.TmdbId);
            cmd.AddWithValue("@type", row.Type);
            cmd.AddWithValue("@title", row.Title);
            cmd.AddWithValue("@year", (object?)row.Year ?? DBNull.Value, DbType.Int32);
            cmd.AddWithValue("@overview", (object?)row.Overview ?? DBNull.Value);
            cmd.AddWithValue("@poster", (object?)row.PosterUrl ?? DBNull.Value);
            cmd.AddWithValue("@backdrop", (object?)row.BackdropUrl ?? DBNull.Value);
            cmd.AddWithValue("@genres",
                row.Genres is null
                    ? (object)DBNull.Value
                    : System.Text.Json.JsonSerializer.Serialize(row.Genres));
            cmd.AddWithValue("@rating", (object?)row.OfficialRating ?? DBNull.Value);
            cmd.AddWithValue("@community", (object?)row.CommunityRating ?? DBNull.Value);
            cmd.AddWithValue("@origtitle", (object?)row.OriginalTitle ?? DBNull.Value);
            cmd.AddWithValue("@runtime", (object?)row.RuntimeMinutes ?? DBNull.Value);
            cmd.AddWithValue("@fetched", row.FetchedAt.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<TmdbMetadataRow?> FindTmdbMetadataByTitleYearAsync(string type, string title, int? year, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, title, year, overview, poster_url, backdrop_url,
                   genres_json, official_rating, community_rating, original_title, fetched_at, runtime_minutes, relevance_score
            FROM tmdb_metadata
            WHERE type=@type AND (@year IS NULL OR year=@year)
            ORDER BY fetched_at DESC;";
        cmd.AddWithValue("@type", type);
        cmd.AddWithValue("@year", (object?)year ?? DBNull.Value, DbType.Int32);
        var wanted = NormalizeTitle(title);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = ReadTmdbMetadata(r);
            if (string.Equals(NormalizeTitle(row.Title), wanted, StringComparison.Ordinal)
                || string.Equals(NormalizeTitle(row.OriginalTitle), wanted, StringComparison.Ordinal))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// Raw TMDB air_date string for a single cached episode, or null if the
    /// episode has not been catalogued (e.g. series not yet expanded) or has
    /// no air date. Used by the availability-sweep claim path to
    /// pre-classify not-yet-aired episodes so they deep-defer instead of
    /// churning at the transient-retry cadence.
    /// </summary>
    public async Task<string?> GetEpisodeAirDateAsync(int seriesTmdbId, int season, int episode, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT air_date FROM series_episode_catalogue
            WHERE series_tmdb_id=@tmdb AND season=@season AND episode=@episode LIMIT 1;";
        cmd.AddWithValue("@tmdb", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is null || v is DBNull ? null : (string)v;
    }

    public async Task<TmdbMetadataRow?> GetTmdbMetadataAsync(int tmdbId, string type, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, type, title, year, overview, poster_url, backdrop_url,
                   genres_json, official_rating, community_rating, original_title, fetched_at, runtime_minutes, relevance_score
            FROM tmdb_metadata WHERE tmdb_id=@tmdb AND type=@type LIMIT 1;";
        cmd.AddWithValue("@tmdb", tmdbId);
        cmd.AddWithValue("@type", type);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadTmdbMetadata(r);
    }

    public async Task<int?> GetGostreamPathTmdbAsync(string path, string kind, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id FROM gostream_path_tmdb WHERE path=@path AND kind=@kind LIMIT 1;";
        cmd.AddWithValue("@path", path);
        cmd.AddWithValue("@kind", kind);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (v is null || v is DBNull)
        {
            return null;
        }

        return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task UpsertGostreamPathTmdbAsync(string path, string kind, int tmdbId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO gostream_path_tmdb (path, kind, tmdb_id, resolved_at)
                VALUES (@path,@kind,@tmdb,@at);");
            cmd.AddWithValue("@path", path);
            cmd.AddWithValue("@kind", kind);
            cmd.AddWithValue("@tmdb", tmdbId);
            cmd.AddWithValue("@at", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Batched form of <see cref="GetGostreamPathTmdbAsync"/> — resolves every
    /// already-cached (path,kind) → tmdb_id mapping in <paramref name="paths"/>
    /// with ONE round trip instead of one query per path.
    /// (ttfb-list-list-movie-render-profile: the movie <c>list_load</c> flow
    /// previously issued this lookup per orphan gostream file — an O(catalogue)
    /// sequential DB round-trip chain that dominated the flow's cost for a
    /// large orphan set. A path absent from the result has no cached mapping
    /// yet — the caller falls back to its existing per-path TMDB search.)
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> GetGostreamPathTmdbsAsync(
        IReadOnlyCollection<string> paths,
        string kind,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (paths.Count == 0)
        {
            return result;
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var paramNames = new List<string>(paths.Count);
        var i = 0;
        foreach (var path in paths)
        {
            var p = "@p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            paramNames.Add(p);
            cmd.AddWithValue(p, path);
            i++;
        }

        cmd.CommandText = $"SELECT path, tmdb_id FROM gostream_path_tmdb WHERE kind=@kind AND path IN ({string.Join(",", paramNames)});";
        cmd.AddWithValue("@kind", kind);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            result[r.GetString(0)] = r.GetInt32(1);
        }

        return result;
    }

    /// <summary>
    /// Batched form of <see cref="GetTmdbMetadataAsync"/> — resolves every
    /// already-catalogued tmdb id in <paramref name="tmdbIds"/> with ONE round
    /// trip instead of one query per id. See
    /// <see cref="GetGostreamPathTmdbsAsync"/> for the flow this feeds.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, TmdbMetadataRow>> GetTmdbMetadataBatchAsync(
        IReadOnlyCollection<int> tmdbIds,
        string type,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tmdbIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var result = new Dictionary<int, TmdbMetadataRow>();
        if (tmdbIds.Count == 0)
        {
            return result;
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var paramNames = new List<string>(tmdbIds.Count);
        var i = 0;
        foreach (var id in tmdbIds)
        {
            var p = "@t" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            paramNames.Add(p);
            cmd.AddWithValue(p, id);
            i++;
        }

        cmd.CommandText = $@"SELECT tmdb_id, type, title, year, overview, poster_url, backdrop_url,
                   genres_json, official_rating, community_rating, original_title, fetched_at, runtime_minutes, relevance_score
            FROM tmdb_metadata WHERE type=@type AND tmdb_id IN ({string.Join(",", paramNames)});";
        cmd.AddWithValue("@type", type);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = ReadTmdbMetadata(r);
            result[row.TmdbId] = row;
        }

        return result;
    }

    private static TmdbMetadataRow ReadTmdbMetadata(DbDataReader r)
    {
        string[]? genres = null;
        if (!r.IsDBNull(7))
        {
            try
            {
                genres = System.Text.Json.JsonSerializer.Deserialize<string[]>(r.GetString(7));
            }
            catch (System.Text.Json.JsonException)
            {
                genres = null;
            }
        }

        return new TmdbMetadataRow(
            r.GetInt32(0),
            r.GetString(1),
            r.GetString(2),
            r.IsDBNull(3) ? null : r.GetInt32(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetString(6),
            genres,
            r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetDouble(9),
            r.IsDBNull(10) ? null : r.GetString(10),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(11)),
            r.IsDBNull(12) ? null : r.GetInt32(12),
            r.GetDouble(13));
    }

    private static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(title.Length);
        foreach (var ch in title)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
        }

        return sb.ToString();
    }

    // ---- tmdb_episode_cache ----

    /// <summary>
    /// Upserts a (series_tmdb_id, season, episode) row. INSERT OR
    /// REPLACE semantics so the latest fetch overwrites the prior cached
    /// title/overview/still without throwing on conflict.
    /// </summary>
    public async Task UpsertTmdbEpisodeAsync(TmdbEpisodeRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentException.ThrowIfNullOrWhiteSpace(row.Title);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO tmdb_episode_cache
                (series_tmdb_id, season, episode, title, overview, still_url,
                 air_date, runtime_minutes, fetched_at)
                VALUES (@series, @season, @episode, @title, @overview, @still,
                        @air, @runtime, @fetched);");
            cmd.AddWithValue("@series", row.SeriesTmdbId);
            cmd.AddWithValue("@season", row.Season);
            cmd.AddWithValue("@episode", row.Episode);
            cmd.AddWithValue("@title", row.Title);
            cmd.AddWithValue("@overview", (object?)row.Overview ?? DBNull.Value);
            cmd.AddWithValue("@still", (object?)row.StillUrl ?? DBNull.Value);
            cmd.AddWithValue("@air", (object?)row.AirDate ?? DBNull.Value);
            cmd.AddWithValue("@runtime", (object?)row.RuntimeMinutes ?? DBNull.Value);
            cmd.AddWithValue("@fetched", row.FetchedAt.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Batched form of <see cref="UpsertTmdbEpisodeAsync"/> — upserts every row
    /// on ONE connection inside ONE transaction instead of one connection per
    /// episode (ttfb-list-load-episode-render-profile: the episode
    /// <c>list_load</c> flow upserted each season episode separately — an
    /// O(page-size) sequential DB round-trip chain).
    /// </summary>
    public async Task UpsertTmdbEpisodesAsync(IReadOnlyCollection<TmdbEpisodeRow> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            ArgumentException.ThrowIfNullOrWhiteSpace(row.Title);
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var sql = _provider.TranslateUpsertSql(@"INSERT OR REPLACE INTO tmdb_episode_cache
                (series_tmdb_id, season, episode, title, overview, still_url,
                 air_date, runtime_minutes, fetched_at)
                VALUES (@series, @season, @episode, @title, @overview, @still,
                        @air, @runtime, @fetched);");
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.AddWithValue("@series", row.SeriesTmdbId);
                cmd.AddWithValue("@season", row.Season);
                cmd.AddWithValue("@episode", row.Episode);
                cmd.AddWithValue("@title", row.Title);
                cmd.AddWithValue("@overview", (object?)row.Overview ?? DBNull.Value);
                cmd.AddWithValue("@still", (object?)row.StillUrl ?? DBNull.Value);
                cmd.AddWithValue("@air", (object?)row.AirDate ?? DBNull.Value);
                cmd.AddWithValue("@runtime", (object?)row.RuntimeMinutes ?? DBNull.Value);
                cmd.AddWithValue("@fetched", row.FetchedAt.ToUnixTimeSeconds());
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<TmdbEpisodeRow?> GetTmdbEpisodeAsync(int seriesTmdbId, int season, int episode, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT series_tmdb_id, season, episode, title, overview, still_url,
                   air_date, runtime_minutes, fetched_at
            FROM tmdb_episode_cache
            WHERE series_tmdb_id=@series AND season=@season AND episode=@episode
            LIMIT 1;";
        cmd.AddWithValue("@series", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        cmd.AddWithValue("@episode", episode);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadEpisodeRow(r);
    }

    /// <summary>
    /// Lists all cached episodes for a season ordered by episode
    /// number ascending. Empty list when the season has not been
    /// warmed yet.
    /// </summary>
    public async Task<IReadOnlyList<TmdbEpisodeRow>> ListEpisodesForSeasonAsync(int seriesTmdbId, int season, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT series_tmdb_id, season, episode, title, overview, still_url,
                   air_date, runtime_minutes, fetched_at
            FROM tmdb_episode_cache
            WHERE series_tmdb_id=@series AND season=@season
            ORDER BY episode ASC;";
        cmd.AddWithValue("@series", seriesTmdbId);
        cmd.AddWithValue("@season", season);
        var list = new List<TmdbEpisodeRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadEpisodeRow(r));
        }

        return list;
    }

    private static TmdbEpisodeRow ReadEpisodeRow(DbDataReader r)
    {
        return new TmdbEpisodeRow(
            r.GetInt32(0),
            r.GetInt32(1),
            r.GetInt32(2),
            r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetString(6),
            r.IsDBNull(7) ? null : r.GetInt32(7),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)));
    }

    private static void BindKey(DbCommand cmd, MagnetCacheKey key)
    {
        cmd.AddWithValue("@tmdb", key.TmdbId ?? 0);
        cmd.AddWithValue("@imdb", key.ImdbId ?? string.Empty);
        cmd.AddWithValue("@type", key.Type);
        cmd.AddWithValue("@season", key.Season ?? 0);
        cmd.AddWithValue("@episode", key.Episode ?? 0);
    }
}
