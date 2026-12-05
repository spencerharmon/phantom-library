using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.State;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// p0-intent-bounded-probing: REAL PostgreSQL + real producers/worker/rescheduler.
/// The only seam is the probe delegate (the network indexer call); the
/// scheduler, claims, budgets, eviction and completion are the shipped code.
/// </summary>
[Collection("Availability claims PostgreSQL")]
public sealed class IntentBoundedProbingPostgresTests(ITestOutputHelper output)
{
    private const int LegacyMovies = 600_000;
    private const int LegacySeries = 34_000;   // x100 episodes = 3.4M
    private const int Budget = 500;
    private const int OpenEpisodes = 24;
    private const int OpenedMovie = 1_000;            // legacy dormant-to-be movie
    private const int OpenedSeries = 2_000_500;       // legacy series (100 episodes)
    private const int FreshSeries = 9_500_001;        // opened before expansion
    private readonly string _schema = "intent_" + Guid.NewGuid().ToString("N");
    private readonly string _evidence = Environment.GetEnvironmentVariable("PHANTOM_TEST_RESULTS")
        ?? throw new InvalidOperationException("PHANTOM_TEST_RESULTS required");
    private readonly Dictionary<string, object> _record = new();
    private NpgsqlConnection _connection = null!;
    private string _dsn = null!;

    private async Task<object?> Sql(string sql)
    {
        // Fixture seeding only. Bounded production paths are measured separately.
        await using var command = new NpgsqlCommand(sql, _connection) { CommandTimeout = 1200 };
        return await command.ExecuteScalarAsync();
    }

    private async Task<long> Count(string where) => (long)(await Sql("SELECT count(*) FROM availability_items WHERE " + where))!;

    private async Task OpenSchemaAsync(int version)
    {
        var supplied = Environment.GetEnvironmentVariable("PHANTOM_TEST_POSTGRES_DSN");
        Assert.False(string.IsNullOrWhiteSpace(supplied), "PostgreSQL is mandatory, never skipped");
        _dsn = new NpgsqlConnectionStringBuilder(supplied) { SearchPath = _schema, MaxPoolSize = 20 }.ConnectionString;
        _connection = new NpgsqlConnection(_dsn);
        await _connection.OpenAsync();
        await Sql($"CREATE SCHEMA {_schema}");
        await Sql((string)typeof(PhantomDb).GetField("SchemaV10Sql", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!);
        await Sql($"CREATE TABLE phantom_schema_meta(version integer NOT NULL); INSERT INTO phantom_schema_meta VALUES({version})");
    }

    private async Task DropSchemaAsync()
    {
        await using var cleanup = new NpgsqlConnection(_dsn);
        await cleanup.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA {_schema} CASCADE", cleanup) { CommandTimeout = 120 };
        await drop.ExecuteNonQueryAsync();
        await _connection.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }

    private static PluginConfiguration Config() => new()
    {
        AvailabilityProbeEnabled = true,
        AvailabilityLeaseMinutes = 2,
        AvailabilityMaxBatchSize = 4,
        AvailabilityYieldToUserSeconds = 0,
        AvailabilityBackgroundBudgetPerType = Budget,
        AvailabilitySeriesOpenEpisodes = OpenEpisodes,
        AvailabilityDormantNegativeStreak = 6,
        AvailabilityDormantTransientAttempts = 12,
        AvailabilityAvailableTtlDays = 7,
        AvailabilityUnavailableTtlDays = 7,
        AvailabilityUnavailableMaxTtlDays = 56,
        MagnetCacheTtlHours = 24,
        EpisodeReleaseDelayHours = 0,
        SourcePickerPreset = "intent",
        MinSeeders = 1,
        MinSizeGb1080p = 1,
        MinSizeGb4K = 1,
    };

    private static AvailabilityProbeWorker Worker(PhantomDb db, PluginConfiguration cfg, AvailabilityProbeWorker.ProbeDelegate probe)
    {
        var tmdb = new Mock<ITmdbClient>(MockBehavior.Loose).Object;
        var selector = new MagnetSelector(Array.Empty<IIndexerClient>(), new QualityScorer(NullLogger<QualityScorer>.Instance),
            NullLogger<MagnetSelector>.Instance, () => cfg);
        return new AvailabilityProbeWorker(db, selector,
            new TmdbExternalIdResolver(db, tmdb, NullLogger<TmdbExternalIdResolver>.Instance), tmdb,
            new ChannelStateProvider(db), NullLogger<AvailabilityProbeWorker>.Instance, () => cfg, probe);
    }

    private static MagnetProbeResult AvailableResult(int tmdb, int? season, int? episode)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{tmdb}/{season}/{episode}"))).ToLowerInvariant();
        return MagnetProbeResult.Available(new[]
        {
            new MagnetCandidate("magnet:?xt=urn:btih:" + hash + "&dn=Intent+Fixture+1080p", hash, 4L * 1024 * 1024 * 1024, 80, "intent-oracle"),
        });
    }

    private async Task<AvailabilityIntentCounts[]> Snapshot(PhantomDb db, string label)
    {
        var counts = new[]
        {
            await db.CountAvailabilityIntentAsync("movie", DateTimeOffset.UtcNow, default),
            await db.CountAvailabilityIntentAsync("episode", DateTimeOffset.UtcNow, default),
        };
        _record[label] = counts;
        foreach (var c in counts)
            output.WriteLine($"COUNTS {label} {c.Type}: total={c.Total} eligible={c.Eligible} dormant={c.Dormant} outstanding_background={c.OutstandingBackground} user={c.User} due_now={c.DueNow}");
        return counts;
    }

    private static TmdbMetadataRow Meta(int tmdb, string type, string title) =>
        new(tmdb, type, title, 2020, null, null, null, null, null, null, null, DateTimeOffset.UtcNow);

    private async Task ExplainNoSeqScan(string name, NpgsqlCommand command)
    {
        await using var tx = await _connection.BeginTransactionAsync();
        command.Connection = _connection;
        command.Transaction = tx;
        command.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + command.CommandText;
        var json = (string)(await command.ExecuteScalarAsync())!;
        await File.WriteAllTextAsync(Path.Combine(_evidence, $"intent-plan-{name}.json"), json);
        using var plan = JsonDocument.Parse(json);
        static void Reject(JsonElement node, string name)
        {
            Assert.False(node.GetProperty("Node Type").GetString()!.Contains("Seq Scan", StringComparison.Ordinal), name + ": Seq Scan");
            if (node.TryGetProperty("Plans", out var children)) foreach (var child in children.EnumerateArray()) Reject(child, name);
        }
        Reject(plan.RootElement[0].GetProperty("Plan"), name);
        output.WriteLine($"PLAN {name} {plan.RootElement[0].GetProperty("Execution Time").GetDouble():F3}ms no Seq Scan");
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task FourMillionCatalogue_GrowthBounded_IntentAdmittedFirst_PolicyChangeBounded()
    {
        await OpenSchemaAsync(24);
        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var now = DateTimeOffset.UtcNow;
            var n = now.ToUnixTimeSeconds();
            // ---- Legacy clone (pre-change producer shape) ----------------------
            // Movies: discovery enqueued EVERY movie as due-now, never checked.
            // Episodes: expansion enqueued EVERY episode: one rep due now, the
            // rest deferred 30 days — i.e. the whole catalogue is eventual work.
            // Small checked/user cohorts represent real interest/visibility.
            await Sql($@"INSERT INTO availability_items(tmdb_id,type,season,episode,status,checked_at,next_check_at,priority,probe_policy_hash,attempt_count)
SELECT m,'movie',-1,-1,
 CASE WHEN m<=1000 THEN 'unknown' WHEN m<=3000 THEN 'available' WHEN m<=3600 THEN 'unavailable' ELSE 'unknown' END,
 CASE WHEN m<=1000 THEN NULL WHEN m<=3600 THEN {n - 86400} ELSE NULL END,
 CASE WHEN m<=50 THEN {n - 60} WHEN m<=1000 THEN {n - 3600} WHEN m<=3600 THEN {n + 2 * 86400} ELSE {n - 3600} END,
 CASE WHEN m<=50 THEN 100 ELSE 0 END,'legacy-policy',CASE WHEN m%7=0 THEN 3 ELSE 0 END
FROM generate_series(1,{LegacyMovies}) m;
INSERT INTO availability_items(tmdb_id,type,season,episode,status,checked_at,next_check_at,priority,probe_policy_hash)
SELECT 2000001+(k/100),'episode',1+(k%100)/10,1+(k%10),
 CASE WHEN k<2000 THEN 'available' ELSE 'unknown' END,
 CASE WHEN k<2000 THEN {n - 86400} ELSE NULL END,
 CASE WHEN k<2000 THEN {n + 3 * 86400} WHEN k%100=0 THEN {n - 3600} ELSE {n + 30 * 86400} END,
 0,'legacy-policy'
FROM generate_series(0,{LegacySeries * 100 - 1}) k;
ANALYZE availability_items");
            var legacyTotal = await Count("true");
            Assert.Equal((long)LegacyMovies + LegacySeries * 100, legacyTotal);
            await Sql("CHECKPOINT");

            using var db = PhantomDb.CreatePostgres(_dsn);
            await db.CountCatalogueItemsAsync("movie", null, default); // real startup: expand + projection trigger
            var before = await Snapshot(db, "before");
            // Every legacy row is eligible (not dormant): the backlog is the catalogue.
            Assert.All(before, c => Assert.Equal(0, c.Dormant));
            Assert.Equal(legacyTotal, before.Sum(c => c.Eligible));
            var legacyOutstanding = before.Sum(c => c.OutstandingBackground);
            output.WriteLine($"BEFORE legacy eligible={legacyTotal} never-checked background outstanding={legacyOutstanding}");

            // ---- Clone rehearsal: PREDICTED counts before any availability UPDATE.
            var predictedEvict = await Count($"checked_at IS NULL AND priority=0 AND next_check_at<{PhantomDb.DormantDue} AND (lease_until IS NULL OR lease_until<{n})");
            var predictedKeep = legacyTotal - predictedEvict;
            output.WriteLine($"CLONE REHEARSAL predicted evict={predictedEvict} keep_eligible={predictedKeep}");
            _record["rehearsal"] = new { predictedEvict, predictedKeep };

            // ---- Gradual indexed eviction through the real rescheduler --------
            const string policy = "intent-probe-policy";
            var clock = now;
            long evicted = 0;
            var slices = 0;
            // Cancellation mid-slice: a held row lock makes the slice block on
            // its FOR UPDATE; cancel must roll back rows AND cursor together.
            evicted += await db.RescheduleAvailabilityPolicyAsync(policy, clock, default);
            slices++;
            clock = clock.AddSeconds(1);
            var cursorBefore = await Sql("SELECT cursor_tmdb||'/'||cursor_type||'/'||cursor_season||'/'||cursor_episode FROM availability_reschedule");
            var dormantBefore = await Count($"next_check_at>={PhantomDb.DormantDue}");
            await using (var locker = new NpgsqlConnection(_dsn))
            {
                await locker.OpenAsync();
                await using var hold = await locker.BeginTransactionAsync();
                await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM availability_items WHERE tmdb_id=300 AND type='movie' FOR UPDATE", locker, hold))
                    await lockCmd.ExecuteScalarAsync();
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.RescheduleAvailabilityPolicyAsync(policy, clock, cancel.Token));
                await hold.RollbackAsync();
            }
            Assert.Equal(cursorBefore, await Sql("SELECT cursor_tmdb||'/'||cursor_type||'/'||cursor_season||'/'||cursor_episode FROM availability_reschedule"));
            Assert.Equal(dormantBefore, await Count($"next_check_at>={PhantomDb.DormantDue}"));
            output.WriteLine($"CANCEL mid-slice rolled back rows+cursor (cursor {cursorBefore}, dormant {dormantBefore})");
            // Restart: a NEW instance resumes the persisted cursor.
            using var restarted = PhantomDb.CreatePostgres(_dsn);
            var maxSlice = 0;
            while ((int)(await Sql("SELECT scanning FROM availability_reschedule"))! == 1)
            {
                var changed = await restarted.RescheduleAvailabilityPolicyAsync(policy, clock, default);
                Assert.InRange(changed, 0, 256);
                Assert.Equal(0, await restarted.RescheduleAvailabilityPolicyAsync(policy, clock, default)); // global rate limit
                maxSlice = Math.Max(maxSlice, changed);
                evicted += changed;
                slices++;
                clock = clock.AddSeconds(1);
                Assert.True(slices < 40_000, "sweep did not terminate");
            }

            // Every legacy row was unadmitted (claim_bucket -1): the same sweep
            // admits each row exactly once AND evicts the predicted subset.
            Assert.Equal(legacyTotal, evicted);
            Assert.Equal(predictedEvict, await Count($"next_check_at>={PhantomDb.DormantDue}"));
            Assert.Equal(0L, await Count("claim_bucket=-1"));
            output.WriteLine($"EVICTION slices={slices} max_rows_per_slice={maxSlice} changed_total={evicted} (admission+eviction) dormant={predictedEvict} == predicted; restart resumed; stable EOF idle");
            output.WriteLine($"TIMING eviction sweep done at {timer.Elapsed}");
            var evictedCounts = await Snapshot(db, "after-eviction");
            Assert.Equal(predictedKeep, evictedCounts.Sum(c => c.Eligible));
            Assert.Equal(predictedEvict, evictedCounts.Sum(c => c.Dormant));
            Assert.All(evictedCounts, c => Assert.Equal(0, c.OutstandingBackground));
            Assert.Equal(50L, evictedCounts[0].User); // user-touched movies survive eviction
            Assert.Equal(50L, await Count($"priority>=100 AND next_check_at<{PhantomDb.DormantDue}"));
            Assert.Equal(0L, await Count($"checked_at IS NOT NULL AND next_check_at>={PhantomDb.DormantDue}")); // visible/TTL cohort retained
            Assert.Equal(0, await restarted.RescheduleAvailabilityPolicyAsync(policy, clock, default)); // stable: idle

            // ---- Catalogue growth past 4M WITHOUT interest growth -------------
            var cfg = Config();
            await ExplainBudget();
            var growth1 = Enumerable.Range(5_000_001, 20_000).Select(i => Meta(i, "movie", "Growth Movie " + i)).ToList();
            var admittedWave1 = 0;
            foreach (var chunk in growth1.Chunk(1000))
                admittedWave1 += (await db.UpsertCatalogueHitsAsync(chunk, 2, DateTimeOffset.UtcNow, default, Budget)).AvailabilityInserted;
            Assert.Equal(20_000, admittedWave1); // all retained as records ...
            Assert.Equal((long)Budget, await Count("type='movie' AND priority=1 AND checked_at IS NULL AND next_check_at<" + PhantomDb.DormantDue)); // ... only budget is work
            Assert.Equal(20_000L - Budget, await Count($"type='movie' AND tmdb_id BETWEEN 5000001 AND 5020000 AND next_check_at>={PhantomDb.DormantDue}"));
            // Series catalogue + real expansion lease/complete through the producer.
            var seriesIds = Enumerable.Range(6_000_001, 800).ToList();
            await db.UpsertCatalogueHitsAsync(seriesIds.Select(i => Meta(i, "series", "Growth Series " + i)).ToList(), 2, DateTimeOffset.UtcNow, default, Budget);
            for (var i = 0; i < seriesIds.Count; i++)
            {
                var lease = await db.ClaimDueSeriesExpansionAsync("intent-expander", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow, default);
                Assert.NotNull(lease);
                var eps = Enumerable.Range(0, 40).Select(k => new TmdbEpisodeRow(lease!.SeriesTmdbId, 1 + k / 10, 1 + k % 10, $"E{k}", null, null, "2020-01-01", 42, DateTimeOffset.UtcNow)).ToList();
                var ids = eps.ToDictionary(e => (e.Season, e.Episode), e => (lease!.SeriesTmdbId * 100 + e.Episode, (string?)"2020-01-01"));
                Assert.True(await db.CompleteSeriesExpansionAsync(lease!, eps, ids, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7),
                    TimeSpan.Zero, 1, default, Budget, OpenEpisodes));
            }
            var afterWave1 = await Snapshot(db, "after-growth-wave-1");
            Assert.Equal((long)Budget, afterWave1[0].OutstandingBackground);
            Assert.Equal((long)Budget, afterWave1[1].OutstandingBackground);
            Assert.Equal(predictedKeep + 2 * Budget, afterWave1.Sum(c => c.Eligible));
            // Wave 2: 5k NEW movies + every growth movie re-sighted + 200 more series.
            var growth2 = Enumerable.Range(5_020_001, 5_000).Select(i => Meta(i, "movie", "Growth Movie " + i)).Concat(growth1).ToList();
            foreach (var chunk in growth2.Chunk(1000))
                await db.UpsertCatalogueHitsAsync(chunk, 1, DateTimeOffset.UtcNow, default, Budget);
            var series2 = Enumerable.Range(6_000_801, 200).ToList();
            await db.UpsertCatalogueHitsAsync(series2.Select(i => Meta(i, "series", "Growth Series " + i)).ToList(), 2, DateTimeOffset.UtcNow, default, Budget);
            for (var i = 0; i < series2.Count; i++)
            {
                var lease = await db.ClaimDueSeriesExpansionAsync("intent-expander", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow, default);
                var eps = Enumerable.Range(0, 40).Select(k => new TmdbEpisodeRow(lease!.SeriesTmdbId, 1 + k / 10, 1 + k % 10, $"E{k}", null, null, "2020-01-01", 42, DateTimeOffset.UtcNow)).ToList();
                var ids = eps.ToDictionary(e => (e.Season, e.Episode), e => (lease!.SeriesTmdbId * 100 + e.Episode, (string?)"2020-01-01"));
                Assert.True(await db.CompleteSeriesExpansionAsync(lease!, eps, ids, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7),
                    TimeSpan.Zero, 1, default, Budget, OpenEpisodes));
            }
            output.WriteLine($"TIMING growth done at {timer.Elapsed}");
            var afterGrowth = await Snapshot(db, "after-growth-wave-2");
            var total = afterGrowth.Sum(c => c.Total);
            Assert.True(total > 4_000_000, $"catalogue {total} must exceed 4M");
            Assert.Equal(afterWave1.Sum(c => c.Eligible), afterGrowth.Sum(c => c.Eligible)); // growth added NO eligible work
            Assert.Equal((long)Budget, afterGrowth[0].OutstandingBackground);
            Assert.Equal((long)Budget, afterGrowth[1].OutstandingBackground);
            Assert.True(afterGrowth.Sum(c => c.Dormant) > afterWave1.Sum(c => c.Dormant));
            output.WriteLine($"GROWTH total={total} (>4M) eligible stayed {afterGrowth.Sum(c => c.Eligible)}; outstanding background movie={afterGrowth[0].OutstandingBackground}/{Budget} episode={afterGrowth[1].OutstandingBackground}/{Budget}; dormant={afterGrowth.Sum(c => c.Dormant)}");

            // ---- Open a dormant movie and a dormant series --------------------
            await db.UpsertCatalogueHitsAsync(new[] { Meta(OpenedMovie, "movie", "Opened Dormant Movie"), Meta(OpenedSeries, "series", "Opened Dormant Series"), Meta(FreshSeries, "series", "Opened Unexpanded Series") }, 1, DateTimeOffset.UtcNow, default, Budget);
            Assert.Equal((long)PhantomDb.DormantDue, (long)(int)(await Sql($"SELECT next_check_at FROM availability_items WHERE tmdb_id={OpenedMovie} AND type='movie'"))!); // budget full: stays dormant
            await db.SetImdbIdAsync(OpenedMovie, "movie", "tt0001000", default);
            await db.SetImdbIdAsync(OpenedSeries, "series", "tt2000500", default);
            await db.SetImdbIdAsync(FreshSeries, "series", "tt9500001", default);
            await ExplainPromote();
            await db.PromoteForUserActivityAsync(OpenedMovie, "movie", null, null, DateTimeOffset.UtcNow, default);
            Assert.Equal(OpenEpisodes, await db.PromoteSeriesOpenAsync(OpenedSeries, 3, OpenEpisodes, DateTimeOffset.UtcNow, default));
            Assert.Equal(0, await db.PromoteSeriesOpenAsync(FreshSeries, null, OpenEpisodes, DateTimeOffset.UtcNow, default));
            Assert.Equal(10L, await Count($"tmdb_id={OpenedSeries} AND season=3 AND priority=100")); // opened season first
            Assert.Equal(76L, await Count($"tmdb_id={OpenedSeries} AND next_check_at>={PhantomDb.DormantDue}")); // rest stays dormant
            Assert.Equal(0, (int)(await Sql($"SELECT next_expand_at FROM series_expansion_state WHERE series_tmdb_id={FreshSeries}"))!);
            // Fresh series expands (real lease ordering: never-expanded, due 0 first) and applies its open marker.
            var freshLease = await db.ClaimDueSeriesExpansionAsync("intent-expander", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow, default);
            Assert.Equal(FreshSeries, freshLease!.SeriesTmdbId);
            var freshEps = Enumerable.Range(0, 60).Select(k => new TmdbEpisodeRow(FreshSeries, 1 + k / 20, 1 + k % 20, $"E{k}", null, null, "2020-01-01", 42, DateTimeOffset.UtcNow)).ToList();
            Assert.True(await db.CompleteSeriesExpansionAsync(freshLease, freshEps, freshEps.ToDictionary(e => (e.Season, e.Episode), e => (e.Season * 100 + e.Episode, (string?)"2020-01-01")),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7), TimeSpan.Zero, 1, default, Budget, OpenEpisodes));
            Assert.Equal((long)OpenEpisodes, await Count($"tmdb_id={FreshSeries} AND priority=100"));
            Assert.Equal(60L - OpenEpisodes, await Count($"tmdb_id={FreshSeries} AND next_check_at>={PhantomDb.DormantDue}"));
            var userRows = await Count($"priority=100 AND next_check_at<={DateTimeOffset.UtcNow.ToUnixTimeSeconds()} AND checked_at IS NULL");
            Assert.Equal(1L + 2 * OpenEpisodes + 50, userRows); // opened movie + 2x24 episodes + 50 legacy user movies

            // ---- Admission AND completion ahead of background work ------------
            // Single-lease batches make claim order == probe order (no intra-
            // batch concurrency race in the evidence). Types alternate, so this
            // also proves movie/episode parity under one shared worker.
            var opened = new HashSet<int> { OpenedMovie, OpenedSeries, FreshSeries };
            var order = new ConcurrentQueue<(string Type, int Tmdb)>();
            var worker = Worker(db, cfg, (tmdb, imdb, type, season, episode, title, year, ct) =>
            {
                order.Enqueue((type, tmdb));
                return Task.FromResult(AvailableResult(tmdb, season, episode));
            });
            var openedLeft = $"tmdb_id IN ({OpenedMovie},{OpenedSeries},{FreshSeries}) AND priority=100 AND checked_at IS NULL";
            var batches = 0;
            for (; batches < 1000 && await Count(openedLeft) > 0; batches++)
                await worker.ProbeAvailabilityBatchAsync(cfg, 1, default);
            Assert.Equal(0L, await Count(openedLeft));
            // Legacy metadata-less user movies are served as missing_metadata
            // and never reach the indexer; every opened row reached it once.
            var userProbes = order.Count(p => opened.Contains(p.Tmdb));
            Assert.Equal(1 + 2 * OpenEpisodes, userProbes);
            Assert.All(order, p => Assert.True(opened.Contains(p.Tmdb) || p.Tmdb >= 5_000_001, $"unexpected probe {p}"));
            // Per type, NO background row was probed before that type's user
            // rows were exhausted (asserted below on the full probe order; a
            // drained type's slot legitimately proceeds to its background
            // backlog — alternating slots are the movie/TV parity guarantee).
            // Background work then proceeds (bounded, same real worker).
            for (var i = 0; i < 20; i++) await worker.ProbeAvailabilityBatchAsync(cfg, 1, default);
            var probes = order.ToArray();
            output.WriteLine("PROBE ORDER " + string.Join(" ", probes.Select(p => $"{p.Type[0]}{p.Tmdb}")));
            foreach (var type in new[] { "movie", "episode" })
            {
                var user = probes.Select((p, i) => (p, i)).Where(x => x.p.Type == type && opened.Contains(x.p.Tmdb)).Select(x => x.i).ToList();
                var background = probes.Select((p, i) => (p, i)).Where(x => x.p.Type == type && !opened.Contains(x.p.Tmdb)).Select(x => x.i).ToList();
                Assert.NotEmpty(user);
                Assert.NotEmpty(background);
                Assert.True(user.Max() < background.Min(), $"{type}: user probe after background probe");
            }
            var backgroundDone = await Count($"tmdb_id>=5000001 AND tmdb_id<>{FreshSeries} AND checked_at IS NOT NULL");
            Assert.Equal((long)(probes.Length - userProbes), backgroundDone);
            output.WriteLine($"TIMING admission+background phase done at {timer.Elapsed}");
            Assert.Equal(0L, await Count($"tmdb_id>=5000001 AND tmdb_id<>{FreshSeries} AND checked_at IS NOT NULL AND priority<>0")); // completion releases budget
            Assert.Equal(2L * Budget - backgroundDone, (await db.CountAvailabilityIntentAsync("movie", DateTimeOffset.UtcNow, default)).OutstandingBackground
                + (await db.CountAvailabilityIntentAsync("episode", DateTimeOffset.UtcNow, default)).OutstandingBackground);
            Assert.Equal(1L, await Count($"tmdb_id={OpenedMovie} AND type='movie' AND status='available' AND priority=100 AND next_check_at<{PhantomDb.DormantDue} AND next_check_at>{DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds()}")); // TTL re-entry
            Assert.Equal((long)(2 * OpenEpisodes), await Count($"tmdb_id IN ({OpenedSeries},{FreshSeries}) AND status='available' AND priority=100"));
            Assert.Contains(OpenedMovie, (await db.ListVisibleMovieRowsAsync(default)).Select(r => r.Metadata.TmdbId));
            var visibleSeries = (await db.ListVisibleSeriesRowsAsync(1, default)).Select(r => r.Metadata.TmdbId).ToList();
            Assert.Contains(OpenedSeries, visibleSeries);
            Assert.Contains(FreshSeries, visibleSeries);
            output.WriteLine($"ADMISSION {userProbes} opened probes (movie + {2 * OpenEpisodes} episodes) completed in {batches} single-lease batches before ANY of {2 * Budget} background rows; then {backgroundDone} background completions released budget; visibility recovered movie + 2 series; movie/episode parity");
            _record["admission"] = new { userProbes, batches, backgroundDone };

            // ---- Policy change: bounded, gradual, repeated, never touches dormant
            var dormantKeys = await Count($"next_check_at>={PhantomDb.DormantDue}");
            var eligibleKeys = await Count($"next_check_at<{PhantomDb.DormantDue}");
            var predictedEvict2 = await Count($"checked_at IS NULL AND priority=0 AND next_check_at<{PhantomDb.DormantDue} AND (lease_until IS NULL OR lease_until<{clock.ToUnixTimeSeconds()})");
            output.WriteLine($"POLICY before: eligible={eligibleKeys} dormant={dormantKeys} predicted further eviction={predictedEvict2}");
            long policyChanged = 0;
            var policySlices = 0;
            var switched = false;
            var active = "policy-B";
            while (true)
            {
                var changed = await db.RescheduleAvailabilityPolicyAsync(active, clock, default);
                Assert.InRange(changed, 0, 256);
                policyChanged += changed;
                policySlices++;
                clock = clock.AddSeconds(1);
                if (!switched && policySlices == 200)
                {
                    // Repeated change mid-sweep: cursor continues, never resets.
                    var mid = (int)(await Sql("SELECT cursor_tmdb FROM availability_reschedule"))!;
                    active = "policy-C";
                    switched = true;
                    var c = await db.RescheduleAvailabilityPolicyAsync(active, clock, default);
                    Assert.InRange(c, 0, 256);
                    policyChanged += c;
                    clock = clock.AddSeconds(1);
                    Assert.True((int)(await Sql("SELECT cursor_tmdb FROM availability_reschedule"))! > mid, "policy change reset the sweep cursor");
                }
                if (switched && (int)(await Sql("SELECT scanning FROM availability_reschedule"))! == 0) break;
                Assert.True(policySlices < 80_000, "policy sweep did not terminate");
            }
            Assert.Equal(dormantKeys + predictedEvict2, await Count($"next_check_at>={PhantomDb.DormantDue}")); // no dormant record became work
            Assert.Equal(0L, await Count($"next_check_at<{PhantomDb.DormantDue} AND next_check_at>{clock.ToUnixTimeSeconds()}")); // every eligible row re-validated
            Assert.True(policyChanged <= eligibleKeys, $"policy sweeps changed {policyChanged} rows > eligible {eligibleKeys}");
            output.WriteLine($"TIMING policy sweeps done at {timer.Elapsed}");
            var afterPolicy = await Snapshot(db, "after-policy-change");
            Assert.Equal(dormantKeys + predictedEvict2, afterPolicy.Sum(c => c.Dormant));
            output.WriteLine($"POLICY B->C mid-sweep: slices={policySlices} changed={policyChanged} <= eligible {eligibleKeys} of {afterPolicy.Sum(c => c.Total)}; dormant {dormantKeys} never invalidated; cursor continued");
            _record["policy"] = new { policySlices, policyChanged, eligibleKeys, dormantKeys };
            await File.WriteAllTextAsync(Path.Combine(_evidence, "p0-intent-counts.json"), JsonSerializer.Serialize(_record, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            await DropSchemaAsync();
        }
    }

    private async Task ExplainBudget()
    {
        await using var cmd = new NpgsqlCommand($@"SELECT COUNT(*) FROM (SELECT 1 FROM availability_items
            WHERE priority=1 AND status='unknown' AND next_check_at < {PhantomDb.DormantDue}
              AND checked_at IS NULL AND type='movie' LIMIT {Budget}) budget");
        await ExplainNoSeqScan("budget-count", cmd);
    }

    private async Task ExplainPromote()
    {
        await using var cmd = new NpgsqlCommand($@"UPDATE availability_items SET priority=100,
                next_check_at=CASE WHEN checked_at IS NULL OR next_check_at >= {PhantomDb.DormantDue} THEN 0 ELSE next_check_at END
            WHERE tmdb_id={OpenedSeries} AND type='episode'
              AND EXISTS (SELECT 1 FROM (
                    SELECT season AS s, episode AS e FROM availability_items
                    WHERE tmdb_id={OpenedSeries} AND type='episode'
                    ORDER BY CASE WHEN season=3 THEN 0 WHEN season>0 THEN 1 ELSE 2 END, season, episode
                    LIMIT {OpenEpisodes}) chosen
                  WHERE chosen.s=availability_items.season AND chosen.e=availability_items.episode)");
        await ExplainNoSeqScan("series-open-promote", cmd);
        await using var readmit = new NpgsqlCommand($@"UPDATE availability_items SET priority=1, next_check_at=0
            WHERE tmdb_id={OpenedMovie} AND type='movie' AND season=-1 AND episode=-1
              AND next_check_at >= {PhantomDb.DormantDue} AND checked_at IS NULL AND priority=0");
        await ExplainNoSeqScan("readmit-dormant", readmit);
    }

    [Fact]
    public async Task Aging_YieldPreemption_RepeatedPolicyCancelRestart()
    {
        await OpenSchemaAsync(24);
        try
        {
            using var db = PhantomDb.CreatePostgres(_dsn);
            await db.CountCatalogueItemsAsync("movie", null, default);
            var cfg = Config();
            var now = DateTimeOffset.UtcNow;
            // Producer path for metadata + admission; 6 movies admitted (budget 500).
            await db.UpsertCatalogueHitsAsync(Enumerable.Range(1, 6).Select(i => Meta(i, "movie", "Aging " + i)).ToList(), 1, now, default, Budget);
            foreach (var i in Enumerable.Range(1, 6)) await db.SetImdbIdAsync(i, "movie", $"tt000000{i}", default);
            Assert.Equal(6L, await Count("priority=1 AND checked_at IS NULL"));
            // 1: background, negative streak 5 -> 6th negative => dormant.
            // 2: USER, same streak -> keeps bounded TTL re-entry.
            // 3: background, attempts 11 -> 12th transient => dormant, budget released.
            // 4: USER, same attempts -> long backoff, stays eligible.
            await Sql("UPDATE availability_items SET negative_streak=5 WHERE tmdb_id IN (1,2); UPDATE availability_items SET attempt_count=11 WHERE tmdb_id IN (3,4); UPDATE availability_items SET priority=100 WHERE tmdb_id IN (2,4); UPDATE availability_items SET priority=0, next_check_at=" + PhantomDb.DormantDue + " WHERE tmdb_id IN (5,6);"
                // claim_due < now is strict (one-second boundary, see p0-indexed-batch-availability).
                + "UPDATE availability_items SET next_check_at=next_check_at-5 WHERE tmdb_id<=4");
            var worker = Worker(db, cfg, (tmdb, _, _, s, e, _, _, _) => Task.FromResult(tmdb <= 2
                ? new MagnetProbeResult(MagnetProbeOutcome.DefinitiveUnavailable, Array.Empty<MagnetCandidate>(), null, null)
                : new MagnetProbeResult(MagnetProbeOutcome.IndeterminateTransient, Array.Empty<MagnetCandidate>(), "timeout", "indexer timeout")));
            for (var i = 0; i < 4 && await Count($"tmdb_id<=4 AND lease_owner IS NULL AND next_check_at<={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}") > 0; i++)
                await worker.ProbeAvailabilityBatchAsync(cfg, 4, default);
            output.WriteLine("AGING rows " + await Sql("SELECT json_agg(a ORDER BY tmdb_id)::text FROM (SELECT tmdb_id,status,checked_at,next_check_at,priority,negative_streak,attempt_count,last_error_kind FROM availability_items WHERE tmdb_id<=6) a"));
            Assert.Equal(1L, await Count($"tmdb_id=1 AND status='unavailable' AND next_check_at={PhantomDb.DormantDue} AND priority=0"));
            Assert.Equal(1L, await Count($"tmdb_id=2 AND status='unavailable' AND priority=100 AND next_check_at<{PhantomDb.DormantDue} AND next_check_at>{now.AddDays(50).ToUnixTimeSeconds()}"));
            Assert.Equal(1L, await Count($"tmdb_id=3 AND next_check_at={PhantomDb.DormantDue} AND priority=0 AND last_error_kind='timeout'"));
            Assert.Equal(1L, await Count($"tmdb_id=4 AND next_check_at<{PhantomDb.DormantDue} AND priority=100 AND last_error_kind='timeout'"));
            Assert.Equal(0L, await Count("priority=1 AND checked_at IS NULL AND next_check_at<" + PhantomDb.DormantDue)); // budget released
            output.WriteLine("AGING background negative streak>=6 -> dormant; background 12 transient attempts -> dormant (budget released); user rows keep TTL/long backoff");

            // Re-sighting a dormant never-checked movie re-admits it under budget.
            await db.UpsertCatalogueHitsAsync(new[] { Meta(5, "movie", "Aging 5") }, 1, DateTimeOffset.UtcNow, default, Budget);
            Assert.Equal(1L, await Count($"tmdb_id=5 AND priority=1 AND next_check_at<={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"));
            // ...but NOT past a full budget.
            await db.UpsertCatalogueHitsAsync(new[] { Meta(6, "movie", "Aging 6") }, 1, DateTimeOffset.UtcNow, default, 1);
            Assert.Equal(1L, await Count($"tmdb_id=6 AND next_check_at={PhantomDb.DormantDue}"));
            output.WriteLine("READMIT re-sighted dormant movie admitted only while budget remains");

            // Interactive preemption inside the yield window: the REAL tick claims
            // user rows, never background rows, and skips background maintenance.
            await Sql($"UPDATE availability_items SET next_check_at={DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds()}, lease_owner=NULL, lease_until=NULL, checked_at=NULL, status='unknown', attempt_count=0, negative_streak=0, priority=CASE WHEN tmdb_id=2 THEN 100 ELSE 1 END WHERE tmdb_id IN (2,5)");
            var yieldCfg = Config();
            yieldCfg.AvailabilityYieldToUserSeconds = 600;
            yieldCfg.AvailabilityProbeMaxIntervalSeconds = 3600;
            var probed = new ConcurrentQueue<int>();
            var yieldWorker = Worker(db, yieldCfg, (tmdb, _, _, s, e, _, _, _) => { probed.Enqueue(tmdb); return Task.FromResult(AvailableResult(tmdb, s, e)); });
            await db.TouchUserActivityAsync(DateTimeOffset.UtcNow, default);
            var tick = typeof(AvailabilityProbeWorker).GetMethod("TickAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)tick.Invoke(yieldWorker, new object[] { CancellationToken.None })!;
            Assert.Equal(new[] { 2 }, probed.ToArray());
            Assert.Equal(1L, await Count("tmdb_id=2 AND status='available'"));
            Assert.Equal(1L, await Count("tmdb_id=5 AND checked_at IS NULL AND priority=1"));
            Assert.Null(await Sql("SELECT policy FROM availability_reschedule")); // background maintenance skipped while yielding
            output.WriteLine("YIELD user row claimed+completed inside the yield window; background row and policy sweep deferred");

            // Same-second admission: a just-opened series must win the VERY NEXT
            // claim against a due background representative (claim_due < now is
            // strict; promotion must not leave the user row unclaimable for the
            // rest of its second).
            await Sql($@"INSERT INTO availability_items(tmdb_id,type,season,episode,status,next_check_at,priority)
VALUES (700,'episode',1,1,'unknown',{DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()},1),
       (701,'episode',1,1,'unknown',{PhantomDb.DormantDue},0),(701,'episode',1,2,'unknown',{PhantomDb.DormantDue},0)");
            var openedAt = DateTimeOffset.UtcNow;
            Assert.Equal(2, await db.PromoteSeriesOpenAsync(701, null, 2, openedAt, default));
            await db.PromoteForUserActivityAsync(2, "movie", null, null, openedAt, default);
            var sameSecond = await db.ClaimDueAvailabilityBatchAsync("same-second", TimeSpan.FromMinutes(1), openedAt, "p", 1, default, "episode");
            Assert.Equal(701, Assert.Single(sameSecond).TmdbId);
            foreach (var l in sameSecond) await db.ReleaseAvailabilityLeaseAsync(l, default);
            await Sql("DELETE FROM availability_items WHERE tmdb_id IN (700,701)");
            output.WriteLine("SAME-SECOND opened series episode claimed ahead of a due background representative");

            // Repeated policy changes + cancellation + restart on a 600-row clone.
            await Sql($@"INSERT INTO availability_items(tmdb_id,type,season,episode,status,checked_at,next_check_at,priority,probe_policy_hash)
SELECT 1000+k,CASE WHEN k%2=0 THEN 'movie' ELSE 'episode' END,CASE WHEN k%2=0 THEN -1 ELSE 1 END,CASE WHEN k%2=0 THEN -1 ELSE 1 END,
 CASE WHEN k%3=0 THEN 'available' ELSE 'unknown' END,CASE WHEN k%3=0 THEN {now.AddDays(-1).ToUnixTimeSeconds()} ELSE NULL END,
 CASE WHEN k%3=0 THEN {now.AddDays(5).ToUnixTimeSeconds()} WHEN k%3=1 THEN {now.AddDays(30).ToUnixTimeSeconds()} ELSE {PhantomDb.DormantDue} END,
 CASE WHEN k%3=1 THEN 1 ELSE 0 END,'old' FROM generate_series(0,599) k");
            var eligible = await Count($"tmdb_id>=1000 AND next_check_at<{PhantomDb.DormantDue}");
            var dormant = await Count($"tmdb_id>=1000 AND next_check_at>={PhantomDb.DormantDue}");
            var t = DateTimeOffset.UtcNow;
            long total = 0;
            foreach (var p in new[] { "A", "B", "C", "D" })
            {
                total += await db.RescheduleAvailabilityPolicyAsync(p, t, default);
                t = t.AddSeconds(1);
            }
            using var restarted = PhantomDb.CreatePostgres(_dsn);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted.RescheduleAvailabilityPolicyAsync("D", t, cancelled.Token));
            }
            for (var i = 0; i < 10 && (int)(await Sql("SELECT scanning FROM availability_reschedule"))! == 1; i++)
            {
                total += await restarted.RescheduleAvailabilityPolicyAsync("D", t, default);
                t = t.AddSeconds(1);
            }
            Assert.Equal(0, (int)(await Sql("SELECT scanning FROM availability_reschedule"))!);
            Assert.Equal(PhantomDb.ReschedulePolicyKey("D"), await Sql("SELECT policy FROM availability_reschedule"));
            Assert.Equal(dormant, await Count($"tmdb_id>=1000 AND next_check_at>={PhantomDb.DormantDue}"));
            Assert.Equal(0L, await Count($"tmdb_id>=1000 AND next_check_at<{PhantomDb.DormantDue} AND next_check_at>{t.ToUnixTimeSeconds()}"));
            Assert.InRange(total, eligible, eligible + 6);
            output.WriteLine($"REPEATED POLICY A->B->C->D + cancel + restart: changed={total} bounded by eligible={eligible} (+6 earlier rows); dormant {dormant} never invalidated");
        }
        finally
        {
            await DropSchemaAsync();
        }
    }
}
