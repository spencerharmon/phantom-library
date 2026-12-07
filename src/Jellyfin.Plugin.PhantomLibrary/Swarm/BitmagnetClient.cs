using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Swarm;

// Info hashes are canonically lower-case hex (bitmagnet's Hash20, gostream pin keys).
#pragma warning disable CA1308

/// <summary>Seeders / leechers bitmagnet's DHT crawler observed for a torrent.</summary>
public readonly record struct DhtSwarm(int Seeders, int Leechers);

/// <summary>
/// Reads DHT swarm sizes from the site's bitmagnet instance (GraphQL
/// <c>torrentContent.search(infoHashes)</c>). Indexer seeder counts are frequently stale or
/// inflated (2026-12: "122 seeders" for a pack the DHT saw 21 seeders of), so source ranking uses
/// these when available. Inert while <see cref="PluginConfiguration.BitmagnetGraphqlUrl"/> is
/// empty; any failure returns an empty result (ranking falls back to indexer counts).
/// </summary>
public class BitmagnetClient
{
    private const int BatchSize = 100;
    private const string Query =
        "query($h:[Hash20!]){torrentContent{search(input:{infoHashes:$h,limit:" + "100" + "}){items{infoHash seeders leechers}}}}";

    private readonly HttpClient _http;
    private readonly ILogger<BitmagnetClient> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    /// <summary>Initializes a new instance of the <see cref="BitmagnetClient"/> class.</summary>
    /// <param name="http">HTTP client.</param>
    /// <param name="logger">Logger.</param>
    public BitmagnetClient(HttpClient http, ILogger<BitmagnetClient> logger)
        : this(http, logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal BitmagnetClient(HttpClient http, ILogger<BitmagnetClient> logger, Func<PluginConfiguration> configProvider)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    /// <summary>Gets a value indicating whether a bitmagnet URL is configured.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(_configProvider().BitmagnetGraphqlUrl);

    /// <summary>Looks up DHT swarm sizes; keys are lower-case info hashes. Never throws.</summary>
    /// <param name="infoHashes">Info hashes (any case).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Swarm sizes for the hashes bitmagnet knows.</returns>
    public virtual async Task<IReadOnlyDictionary<string, DhtSwarm>> LookupAsync(IEnumerable<string> infoHashes, CancellationToken ct)
    {
        var result = new Dictionary<string, DhtSwarm>(StringComparer.OrdinalIgnoreCase);
        var url = _configProvider().BitmagnetGraphqlUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return result;
        }

        var hashes = infoHashes
            .Where(h => !string.IsNullOrWhiteSpace(h) && h.Length == 40)
            .Select(h => h.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        for (var i = 0; i < hashes.Count; i += BatchSize)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var body = new { query = Query, variables = new { h = hashes.Skip(i).Take(BatchSize).ToArray() } };
                using var resp = await _http.PostAsJsonAsync(url, body, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false), cancellationToken: cts.Token).ConfigureAwait(false);
                var items = doc.RootElement.GetProperty("data").GetProperty("torrentContent").GetProperty("search").GetProperty("items");
                foreach (var item in items.EnumerateArray())
                {
                    var hash = item.GetProperty("infoHash").GetString();
                    if (string.IsNullOrEmpty(hash)
                        || item.GetProperty("seeders").ValueKind != JsonValueKind.Number)
                    {
                        continue;
                    }

                    var leechers = item.GetProperty("leechers").ValueKind == JsonValueKind.Number ? item.GetProperty("leechers").GetInt32() : 0;
                    result[hash] = new DhtSwarm(item.GetProperty("seeders").GetInt32(), leechers);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "bitmagnet DHT swarm lookup failed for {Count} hashes; ranking uses indexer seeders", Math.Min(BatchSize, hashes.Count - i));
            }
        }

        return result;
    }
}
