using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.PhantomLibrary.Library;

/// <summary>A tracked streaming service (TMDB watch provider) or TV network.</summary>
/// <param name="Kind"><c>provider</c> or <c>network</c>.</param>
/// <param name="TmdbId">TMDB watch-provider id or network id.</param>
/// <param name="Name">Display name (shelf title).</param>
public sealed record ProviderCollectionDefinition(string Kind, int TmdbId, string Name)
{
    /// <summary>Kind value for a streaming service.</summary>
    public const string KindProvider = "provider";

    /// <summary>Kind value for a TV network.</summary>
    public const string KindNetwork = "network";

    /// <summary>Gets the stable shelf category key, e.g. <c>coll_provider_11</c>.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{ProviderCollections.KeyPrefix}{Kind}_{TmdbId}");

    /// <summary>Gets a value indicating whether the collection has movies (networks are TV-only).</summary>
    public bool HasMovies => Kind == KindProvider;
}

/// <summary>Built-in collections and the operator override parser.</summary>
public static class ProviderCollections
{
    /// <summary>Category-key prefix shared by every collection shelf.</summary>
    public const string KeyPrefix = "coll_";

    /// <summary>Catalogue source-mask bit for titles found through a collection refresh.</summary>
    public const int SourceProviderCollection = 8;

    /// <summary>Gets the default collections (TMDB ids verified 2026-12-13 against the US provider list / network endpoint).</summary>
    public static IReadOnlyList<ProviderCollectionDefinition> Defaults { get; } = new[]
    {
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 8, "Netflix"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 9, "Prime Video"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 337, "Disney+"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 1899, "HBO Max"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 15, "Hulu"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 350, "Apple TV+"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 2303, "Paramount+"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 386, "Peacock"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 11, "MUBI"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 258, "Criterion Channel"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 99, "Shudder"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 191, "Kanopy"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 283, "Crunchyroll"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 526, "AMC+"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindProvider, 151, "BritBox"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 49, "HBO"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 174, "AMC"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 88, "FX"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 67, "Showtime"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 318, "Starz"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 80, "Adult Swim"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 47, "Comedy Central"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 56, "Cartoon Network"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 6, "NBC"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 2, "ABC"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 16, "CBS"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 19, "FOX"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 14, "PBS"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 4, "BBC One"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 332, "BBC Two"),
        new ProviderCollectionDefinition(ProviderCollectionDefinition.KindNetwork, 26, "Channel 4"),
    };

    /// <summary>
    /// Parses <c>ProviderCollectionsSpec</c> (<c>provider|network &lt;id&gt; &lt;Name&gt;</c> per line,
    /// <c>#</c> comments). Blank/whitespace spec → <see cref="Defaults"/>. Malformed lines are skipped.
    /// </summary>
    public static IReadOnlyList<ProviderCollectionDefinition> Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return Defaults;
        }

        var result = new List<ProviderCollectionDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in spec.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                || id <= 0)
            {
                continue;
            }

            string kind;
            if (string.Equals(parts[0], ProviderCollectionDefinition.KindProvider, StringComparison.OrdinalIgnoreCase))
            {
                kind = ProviderCollectionDefinition.KindProvider;
            }
            else if (string.Equals(parts[0], ProviderCollectionDefinition.KindNetwork, StringComparison.OrdinalIgnoreCase))
            {
                kind = ProviderCollectionDefinition.KindNetwork;
            }
            else
            {
                continue;
            }

            var def = new ProviderCollectionDefinition(kind, id, parts[2].Trim());
            if (seen.Add(def.Key))
            {
                result.Add(def);
            }
        }

        return result;
    }
}

/// <summary>A collection's current membership: TMDB ids in collection (popularity) order.</summary>
public sealed record ProviderCollectionSnapshot(
    ProviderCollectionDefinition Definition,
    IReadOnlyList<int> MovieIds,
    IReadOnlyList<int> SeriesIds,
    DateTimeOffset RefreshedAt)
{
    private readonly Lazy<Dictionary<int, int>> _movieRank = new(() => Rank(MovieIds));
    private readonly Lazy<Dictionary<int, int>> _seriesRank = new(() => Rank(SeriesIds));

    /// <summary>Position of <paramref name="tmdbId"/> in the collection (0 = most popular), or null.</summary>
    public int? RankOf(bool isSeries, int tmdbId)
        => (isSeries ? _seriesRank.Value : _movieRank.Value).TryGetValue(tmdbId, out var r) ? r : null;

    private static Dictionary<int, int> Rank(IReadOnlyList<int> ids)
    {
        var map = new Dictionary<int, int>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            map.TryAdd(ids[i], i);
        }

        return map;
    }
}

/// <summary>
/// In-memory current membership of every tracked collection. Rebuilt by
/// <see cref="Scheduled.ProviderCollectionRefresher"/> (no schema: after a restart the shelves
/// reappear once the first refresh completes).
/// </summary>
public sealed class ProviderCollectionStore
{
    private readonly ConcurrentDictionary<string, ProviderCollectionSnapshot> _snapshots = new(StringComparer.Ordinal);
    private long _version;
    private long _changedAtTicks;

    /// <summary>Gets how many collections are loaded.</summary>
    public int Count => _snapshots.Count;

    /// <summary>Gets a counter that changes whenever any collection's membership changes (cache key for built shelves).</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Gets when membership last changed (UTC; MinValue before the first refresh).</summary>
    public DateTime ChangedAt => new(Interlocked.Read(ref _changedAtTicks), DateTimeKind.Utc);

    private void Changed()
    {
        Interlocked.Increment(ref _version);
        Interlocked.Exchange(ref _changedAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>Gets all current snapshots in definition order of insertion.</summary>
    public IReadOnlyList<ProviderCollectionSnapshot> All
        => _snapshots.Values.OrderBy(s => s.Definition.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Replaces one collection's membership.</summary>
    public void Set(ProviderCollectionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshots[snapshot.Definition.Key] = snapshot;
        Changed();
    }

    /// <summary>Drops collections no longer configured.</summary>
    public void RetainOnly(IEnumerable<string> keys)
    {
        var keep = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var key in _snapshots.Keys)
        {
            if (!keep.Contains(key))
            {
                _snapshots.TryRemove(key, out _);
                Changed();
            }
        }
    }

    /// <summary>Looks up a collection by its category key.</summary>
    public bool TryGet(string key, out ProviderCollectionSnapshot snapshot)
        => _snapshots.TryGetValue(key, out snapshot!);
}
