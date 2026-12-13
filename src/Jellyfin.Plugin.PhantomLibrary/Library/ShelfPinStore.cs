using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.State;

namespace Jellyfin.Plugin.PhantomLibrary.Library;

/// <summary>
/// Per-user shelves pinned to Home ("pin to home"), stored as a JSON list of rail keys under
/// <c>plugin_meta['shelf_pins:&lt;userId&gt;']</c> in the shared phantom DB — no schema change,
/// shared by both blue/green colours, nothing to backfill (no pins = today's behaviour).
/// </summary>
public sealed class ShelfPinStore
{
    private const string KeyPrefix = "shelf_pins:";
    private const int MaxPins = 30;

    private readonly PhantomDb _db;

    /// <summary>Initializes a new instance of the <see cref="ShelfPinStore"/> class.</summary>
    public ShelfPinStore(PhantomDb db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    /// <summary>The user's pinned rail keys, in pin order.</summary>
    public async Task<IReadOnlyList<string>> GetAsync(Guid userId, CancellationToken ct)
    {
        if (userId == Guid.Empty)
        {
            return Array.Empty<string>();
        }

        var raw = await _db.GetMetaAsync(KeyOf(userId), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Pins or unpins <paramref name="railKey"/>; returns the resulting list.</summary>
    public async Task<IReadOnlyList<string>> SetAsync(Guid userId, string railKey, bool pinned, CancellationToken ct)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A user is required.", nameof(userId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(railKey);
        var pins = (await GetAsync(userId, ct).ConfigureAwait(false)).ToList();
        var present = pins.Contains(railKey, StringComparer.Ordinal);
        if (!pinned)
        {
            pins.RemoveAll(k => string.Equals(k, railKey, StringComparison.Ordinal));
        }
        else if (!present)
        {
            pins.Add(railKey);
            if (pins.Count > MaxPins)
            {
                pins.RemoveRange(0, pins.Count - MaxPins);
            }
        }

        await _db.SetMetaAsync(KeyOf(userId), JsonSerializer.Serialize(pins), ct).ConfigureAwait(false);
        return pins;
    }

    private static string KeyOf(Guid userId) => KeyPrefix + userId.ToString("N", CultureInfo.InvariantCulture);
}
