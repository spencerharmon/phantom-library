using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.State;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// The tracks gostream's validation chose for a torrent's file under the original-language policy:
/// the original-language audio stream and, for non-English originals, the English subtitle stream
/// (-1 = subtitles off for English originals; null = no English subtitle, an English dub exists).
/// Stream indexes are container indexes, which Jellyfin uses as MediaStream.Index.
/// </summary>
/// <param name="AudioStreamIndex">Original-language audio stream index.</param>
/// <param name="SubtitleStreamIndex">English subtitle stream index, -1 for off, null for none chosen.</param>
/// <param name="OriginalLanguage">TMDB original language the selection was made for.</param>
public sealed record StreamSelection(int AudioStreamIndex, int? SubtitleStreamIndex, string? OriginalLanguage)
{
    private static string Key(string infoHash)
        => string.Create(CultureInfo.InvariantCulture, $"stream-selection/v1/{infoHash.ToUpperInvariant()}");

    /// <summary>Stores the selection for a torrent.</summary>
    /// <param name="db">Phantom DB.</param>
    /// <param name="infoHash">Torrent info hash.</param>
    /// <param name="selection">Selection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public static Task SaveAsync(PhantomDb db, string infoHash, StreamSelection selection, CancellationToken ct)
        => db.SetMetaAsync(Key(infoHash), JsonSerializer.Serialize(selection), ct);

    /// <summary>Loads the selection for a torrent, or null.</summary>
    /// <param name="db">Phantom DB.</param>
    /// <param name="infoHash">Torrent info hash.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The selection or null.</returns>
    public static async Task<StreamSelection?> LoadAsync(PhantomDb db, string infoHash, CancellationToken ct)
    {
        var json = await db.GetMetaAsync(Key(infoHash), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StreamSelection>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
