using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Jellyfin.Plugin.PhantomLibrary.Playback;
using Jellyfin.Plugin.PhantomLibrary.State.Db;

namespace Jellyfin.Plugin.PhantomLibrary.State;

public sealed partial class PhantomDb
{
    // Source-safety fallback for snapshots whose magnet-cache recommendation has
    // since changed. Only used on destructive source operations, never polling.
    internal async Task<bool> HasOtherMaterialisedSourceHashAsync(int tmdb, string type, int season, int episode, string? hash, CancellationToken ct)
    {
        hash = PlayerStatsService.NormaliseInfoHash(hash);
        if (hash is null) return false;
        foreach (var kind in new[] { "movie", "episode" })
        {
            foreach (var row in await ListMaterialisedStateAsync(kind, ct).ConfigureAwait(false))
            {
                if (row.TmdbId == tmdb && row.Type == type && row.Season == season && row.Episode == episode) continue;
                var source = await GetMaterialisedSourceAsync(row, ct).ConfigureAwait(false);
                if (PlayerStatsService.NormaliseInfoHash(source?.InfoHash) == hash) return true;
            }
        }

        return false;
    }

    // Two atomic counters per candidate hash in the existing key/value store.
    // No schema change, runtime migration or read/modify/write race across replicas.
    public async Task RecordCandidatePlaybackOutcomeAsync(string hash, string type, string outcome, CancellationToken ct)
    {
        hash = PlayerStatsService.NormaliseInfoHash(hash) ?? throw new ArgumentException("Invalid candidate hash", nameof(hash));
        if (type is not ("movie" or "episode") || outcome is not ("stall" or "user_switch"))
        {
            throw new ArgumentException("Invalid playback outcome");
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO plugin_meta(key,value) VALUES(@key,'1')
                ON CONFLICT(key) DO UPDATE SET value=CAST(CAST(plugin_meta.value AS BIGINT)+1 AS TEXT);";
            cmd.AddWithValue("@key", $"candidate-outcome/v1/{hash}/{outcome}");
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        PhantomFlowMetrics.RecordPlaybackOutcome(PhantomFlowMetrics.PlaybackFlowPlayAlreadyMaterialised, type, outcome);
    }

    public async Task<long> GetCandidatePlaybackPenaltyAsync(string hash, CancellationToken ct)
    {
        hash = PlayerStatsService.NormaliseInfoHash(hash) ?? string.Empty;
        if (hash.Length == 0) return 0;
        long total = 0;
        foreach (var outcome in new[] { "stall", "user_switch" })
        {
            var value = await GetMetaAsync($"candidate-outcome/v1/{hash}/{outcome}", ct).ConfigureAwait(false);
            if (value is not null) total = checked(total + long.Parse(value, CultureInfo.InvariantCulture));
        }

        return total;
    }

    /// <summary>Stable penalty tier, preserving P13/quality order within each tier.</summary>
    public async Task<IReadOnlyList<T>> PenalisePlaybackCandidatesAsync<T>(IEnumerable<T> ranked, Func<T, string> hash, CancellationToken ct)
    {
        var penalties = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var values = ranked.ToArray();
        foreach (var candidate in values)
        {
            var key = hash(candidate);
            if (!penalties.ContainsKey(key)) penalties[key] = await GetCandidatePlaybackPenaltyAsync(key, ct).ConfigureAwait(false);
        }

        return Materialisation.QualityScorer.ApplyPlaybackPenalties(values, c => penalties[hash(c)]);
    }
}
