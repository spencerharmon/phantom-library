using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.PhantomLibrary.Api;

/// <summary>
/// home-shelves-per-user-curation.
///
/// A user's derived viewing taste: normalized genre affinities plus the
/// movie/TV split of what they actually watch. Built cheaply from a bounded
/// recent-play-history query (never an O(catalogue) scan) — see
/// <c>PhantomLibraryShelvesController.BuildTasteProfileAsync</c>.
/// </summary>
/// <param name="GenreWeights">
/// Lower-cased genre name → affinity in [0,1] (1 = the user's most-watched
/// genre). Empty when there is no history.
/// </param>
/// <param name="MovieShare">Fraction of watched titles that are movies, in [0,1].</param>
/// <param name="TvShare">Fraction of watched titles that are TV, in [0,1].</param>
/// <param name="SampleCount">Number of played titles the profile was built from (0 = cold start).</param>
public sealed record TasteProfile(
    IReadOnlyDictionary<string, double> GenreWeights,
    double MovieShare,
    double TvShare,
    int SampleCount)
{
    /// <summary>
    /// Gets the per streaming-service / network affinity in [0,1], keyed by collection
    /// category key (e.g. <c>coll_provider_11</c>): how much of the user's recent viewing is
    /// in that collection (1 = the collection they watch most). Empty when unknown.
    /// </summary>
    public IReadOnlyDictionary<string, double> CollectionWeights { get; init; } = new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>A cold-start profile (no history): no genre bias, neutral 50/50 type split.</summary>
    public static TasteProfile Empty { get; } = new TasteProfile(
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
        0.5,
        0.5,
        0);
}

/// <summary>
/// One candidate Home-screen rail before per-user selection: a single
/// (category, media-type) pairing with its already-resolved navigable members.
/// </summary>
/// <param name="Key">Unique rail key (<c>{category}::{movie|tv}</c>).</param>
/// <param name="Category">Base curated-row key (e.g. <c>available_now</c>, <c>genre_action</c>).</param>
/// <param name="Title">Human category title (e.g. "Available now", "Action").</param>
/// <param name="MediaType">"Movie" or "Series" — the rail's single media type.</param>
/// <param name="Items">Ordered, navigable members.</param>
public sealed record RailCandidate(
    string Key,
    string Category,
    string Title,
    string MediaType,
    IReadOnlyList<ShelfItem> Items);

/// <summary>
/// Pure, testable per-user Home-rail curation. Given every candidate
/// (category × media-type) rail and the user's <see cref="TasteProfile"/>,
/// scores each rail by how well it matches what the user normally watches
/// (genre affinity × media-type share) and returns a bounded subset in a
/// stable display order. Cold-start users (no history) get a sensible default
/// subset instead of an empty or arbitrary one.
/// </summary>
public static class HomeRailSelector
{
    // Base desirability of the well-known "spotlight" categories, independent
    // of genre taste. Genre rails derive their base from the user's affinity
    // for that genre instead (see ScoreCategory).
    private static readonly Dictionary<string, double> SpotlightBase = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        [Channels.CuratedRows.KeyAvailableNow] = 1.00,
        [Channels.CuratedRows.KeyForYou] = 0.95,
        [Channels.CuratedRows.KeyHealthiestSwarms] = 0.92,
        [Channels.CuratedRows.KeyTrending] = 0.90,
        [Channels.CuratedRows.KeyNewReleases] = 0.85,
        [Channels.CuratedRows.KeyPopular] = 0.80,
        [Channels.CuratedRows.KeyLeavingSoon] = 0.45,
    };

    /// <summary>
    /// Select and order the Home rails for a user.
    /// </summary>
    /// <param name="all">Every candidate rail (both media types).</param>
    /// <param name="profile">The user's taste profile (<see cref="TasteProfile.Empty"/> for cold start).</param>
    /// <param name="maxRails">Hard cap on rails returned (clamped to ≥1).</param>
    /// <param name="displayOrder">Category → display rank (lower first); unknown categories sort after known.</param>
    /// <returns>The chosen rails in display order.</returns>
    public static IReadOnlyList<RailCandidate> Select(
        IReadOnlyList<RailCandidate> all,
        TasteProfile profile,
        int maxRails,
        IReadOnlyDictionary<string, int> displayOrder)
        => Select(all, profile, maxRails, displayOrder, new RotationOptions(MinInterestRails: 0));

    /// <summary>Compatibility overload (no pins, default temperature/interest slots).</summary>
    public static IReadOnlyList<RailCandidate> Select(
        IReadOnlyList<RailCandidate> all,
        TasteProfile profile,
        int maxRails,
        IReadOnlyDictionary<string, int> displayOrder,
        int maxCollectionRails,
        int? rotationSeed)
        => Select(all, profile, maxRails, displayOrder, new RotationOptions(maxCollectionRails, rotationSeed, MinInterestRails: 0));

    /// <summary>
    /// Select and order the Home rails for a user.
    /// <list type="number">
    ///   <item>Pinned rails (the user's own choices) are always kept.</item>
    ///   <item>Spotlight rails (Available now, For you, …) are taken by score, but leave at
    ///   least <see cref="RotationOptions.MinInterestRails"/> slots.</item>
    ///   <item>Interest rails (genres, streaming services / networks) fill the rest. With a
    ///   rotation seed they are <b>sampled without replacement</b> with probability ∝
    ///   exp(score / temperature) (Gumbel-top-k): the user's frequent genres and channels are
    ///   most likely, unfamiliar ones still appear sometimes, and the draw is stable within a
    ///   rotation period and changes in the next. Without a seed the highest scores win.</item>
    /// </list>
    /// </summary>
    /// <param name="all">Every candidate rail (both media types).</param>
    /// <param name="profile">The user's taste profile.</param>
    /// <param name="maxRails">Hard cap on rails returned (clamped to ≥1; pins always fit).</param>
    /// <param name="displayOrder">Category → display rank (lower first).</param>
    /// <param name="options">Rotation knobs.</param>
    /// <returns>The chosen rails in display order.</returns>
    public static IReadOnlyList<RailCandidate> Select(
        IReadOnlyList<RailCandidate> all,
        TasteProfile profile,
        int maxRails,
        IReadOnlyDictionary<string, int> displayOrder,
        RotationOptions options)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(displayOrder);
        ArgumentNullException.ThrowIfNull(options);
        if (all.Count == 0)
        {
            return Array.Empty<RailCandidate>();
        }

        var pinnedKeys = options.PinnedKeys ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal);
        var cap = Math.Max(Math.Max(1, maxRails), all.Count(r => pinnedKeys.Contains(r.Key)));
        var collectionCap = Math.Max(0, options.MaxCollectionRails);

        // Score every rail, keeping its incoming index for a stable tie-break.
        var scored = all
            .Select((rail, index) => (rail, index, score: Score(rail, profile)))
            .OrderByDescending(t => t.score)
            .ThenBy(t => t.index)
            .ToList();

        var kept = new List<(RailCandidate Rail, int Index)>();
        var keptKeys = new HashSet<string>(StringComparer.Ordinal);
        var collectionsTaken = 0;

        void Keep((RailCandidate rail, int index, double score) t)
        {
            kept.Add((t.rail, t.index));
            keptKeys.Add(t.rail.Key);
            if (IsCollection(t.rail))
            {
                collectionsTaken++;
            }
        }

        // 1. Pins.
        foreach (var t in scored.Where(t => pinnedKeys.Contains(t.rail.Key)))
        {
            Keep(t);
        }

        if (options.RotationSeed is int seed)
        {
            // 2. Spotlights by score, leaving room for interests (when interests exist).
            var interestPool = scored.Where(t => !keptKeys.Contains(t.rail.Key) && !SpotlightBase.ContainsKey(t.rail.Category)).ToList();
            var reserve = Math.Min(Math.Max(0, options.MinInterestRails), interestPool.Count);
            foreach (var t in scored.Where(t => !keptKeys.Contains(t.rail.Key) && SpotlightBase.ContainsKey(t.rail.Category)))
            {
                if (kept.Count >= cap - reserve)
                {
                    break;
                }

                Keep(t);
            }

            // 3. Interests sampled without replacement, P ∝ exp(score / T) (Gumbel-top-k).
            var temperature = Math.Max(0.01, options.Temperature);
            var drawn = interestPool
                .Select(t => (t, key: (t.score / temperature) + Gumbel(seed, t.rail.Key)))
                .OrderByDescending(x => x.key)
                .ThenBy(x => x.t.index)
                .Select(x => x.t);
            foreach (var t in drawn)
            {
                if (kept.Count >= cap)
                {
                    break;
                }

                if (IsCollection(t.rail) && collectionsTaken >= collectionCap)
                {
                    continue;
                }

                Keep(t);
            }

            // 4. Spotlights may use slots interests could not fill.
            foreach (var t in scored.Where(t => !keptKeys.Contains(t.rail.Key) && SpotlightBase.ContainsKey(t.rail.Category)))
            {
                if (kept.Count >= cap)
                {
                    break;
                }

                Keep(t);
            }
        }
        else
        {
            // No seed: the original single ranking by score (spotlights and interests
            // compete directly), with pins and the collection cap applied.
            foreach (var t in scored.Where(t => !keptKeys.Contains(t.rail.Key)))
            {
                if (kept.Count >= cap)
                {
                    break;
                }

                if (IsCollection(t.rail) && collectionsTaken >= collectionCap)
                {
                    continue;
                }

                Keep(t);
            }
        }

        // Keep the filter toggle meaningful: if the user demonstrably watches a
        // media type (share ≥ 15%) but selection dropped every rail of it,
        // swap the lowest-priority unpinned rail for the best rail of the
        // missing type. Cold-start (SampleCount 0) uses neutral 50/50 shares so
        // both types are guaranteed representation here too.
        if (profile.MovieShare >= 0.15)
        {
            EnsureTypePresence(kept, scored, "Movie", pinnedKeys);
        }

        if (profile.TvShare >= 0.15)
        {
            EnsureTypePresence(kept, scored, "Series", pinnedKeys);
        }

        // Final display order: pins first, then by category rank, movies before TV, title.
        return kept
            .OrderBy(k => pinnedKeys.Contains(k.Rail.Key) ? 0 : 1)
            .ThenBy(k => displayOrder.TryGetValue(k.Rail.Category, out var o) ? o : IsCollection(k.Rail) ? 60 : 50)
            .ThenBy(k => k.Rail.MediaType == "Movie" ? 0 : 1)
            .ThenBy(k => k.Rail.Title, StringComparer.OrdinalIgnoreCase)
            .Select(k => k.Rail)
            .ToList();
    }

    private static double Score(RailCandidate rail, TasteProfile profile)
    {
        double categoryBase;
        if (SpotlightBase.TryGetValue(rail.Category, out var spotlight))
        {
            categoryBase = spotlight;
        }
        else if (IsCollection(rail))
        {
            // Streaming service / network: like genres, driven by how much of the user's
            // viewing is in that collection. Range 0.25..1.25 (slightly below an unwatched
            // genre at cold start, so services rotate in as history accumulates).
            var weight = profile.CollectionWeights.TryGetValue(rail.Category, out var cw) ? cw : 0d;
            categoryBase = 0.25 + weight;
        }
        else
        {
            // Genre rail: base is driven by the user's affinity for this genre.
            // Range 0.30 (never watched) .. 1.30 (top genre) so a strongly
            // matched genre can out-rank a low-value spotlight (e.g. leaving_soon).
            var weight = profile.GenreWeights.TryGetValue(rail.Title, out var w) ? w : 0d;
            categoryBase = 0.30 + weight;
        }

        // Media-type multiplier: favour the type the user watches more, with a
        // 0.35 floor so the non-preferred type is de-emphasised, never erased.
        var share = rail.MediaType == "Movie" ? profile.MovieShare : profile.TvShare;
        var typeMultiplier = 0.35 + (0.65 * share);

        return categoryBase * typeMultiplier;
    }

    private static bool IsCollection(RailCandidate rail)
        => rail.Category.StartsWith(Library.ProviderCollections.KeyPrefix, StringComparison.Ordinal);

    /// <summary>Deterministic standard Gumbel noise for (seed, rail key).</summary>
    internal static double Gumbel(int seed, string key)
    {
        unchecked
        {
            var h = 2166136261u ^ (uint)seed;
            foreach (var ch in key)
            {
                h = (h ^ ch) * 16777619u;
            }

            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            h *= 3266489917u;
            h ^= h >> 16;
            var u = (h + 0.5) / 4294967296.0; // (0,1)
            return -Math.Log(-Math.Log(u));
        }
    }

    private static void EnsureTypePresence(
        List<(RailCandidate Rail, int Index)> kept,
        List<(RailCandidate rail, int index, double score)> scored,
        string mediaType,
        IReadOnlySet<string> pinned)
    {
        if (kept.Any(k => k.Rail.MediaType == mediaType))
        {
            return;
        }

        var keptKeys = new HashSet<string>(kept.Select(k => k.Rail.Key), StringComparer.Ordinal);
        var candidate = scored.FirstOrDefault(t => t.rail.MediaType == mediaType && !keptKeys.Contains(t.rail.Key));
        if (candidate.rail is null)
        {
            return; // no rail of this type exists at all
        }

        // Evict the last-chosen unpinned rail (lowest priority) and insert the missing type's best rail.
        for (var i = kept.Count - 1; i >= 0; i--)
        {
            if (!pinned.Contains(kept[i].Rail.Key))
            {
                kept.RemoveAt(i);
                break;
            }
        }

        kept.Add((candidate.rail, candidate.index));
    }
}

/// <summary>Home rail rotation knobs.</summary>
/// <param name="MaxCollectionRails">Cap on streaming-service / network rails (pins excluded from the cap check order).</param>
/// <param name="RotationSeed">Per user + rotation-period seed; null = deterministic top scores.</param>
/// <param name="Temperature">Sampling temperature: higher explores more (default 0.35).</param>
/// <param name="MinInterestRails">Slots reserved for genre / channel rails (default 6).</param>
/// <param name="PinnedKeys">Rail keys the user pinned to Home.</param>
public sealed record RotationOptions(
    int MaxCollectionRails = int.MaxValue,
    int? RotationSeed = null,
    double Temperature = 0.35,
    int MinInterestRails = 6,
    IReadOnlySet<string>? PinnedKeys = null);
