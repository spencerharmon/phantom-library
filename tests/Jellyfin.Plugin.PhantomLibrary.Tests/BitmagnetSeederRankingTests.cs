using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.Swarm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// Indexer seeder counts are stale/inflated; when bitmagnet knows a torrent's DHT swarm, ranking
/// must use that (2026-12: a "122 seeder" pack had 21 DHT seeders, a "17 seeder" episode 7).
/// </summary>
public class BitmagnetSeederRankingTests
{
    private sealed class FakeBitmagnet : BitmagnetClient
    {
        private readonly Dictionary<string, DhtSwarm> _swarms;

        public FakeBitmagnet(Dictionary<string, DhtSwarm> swarms)
            : base(new HttpClient(), NullLogger<BitmagnetClient>.Instance, () => new PluginConfiguration { BitmagnetGraphqlUrl = "http://bitmagnet.example.net/graphql" })
            => _swarms = swarms;

        public int Calls { get; private set; }

        public override Task<IReadOnlyDictionary<string, DhtSwarm>> LookupAsync(IEnumerable<string> infoHashes, CancellationToken ct)
        {
            Calls++;
            var wanted = infoHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            IReadOnlyDictionary<string, DhtSwarm> hit = _swarms.Where(kv => wanted.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(hit);
        }
    }

    private static IndexerCandidate Candidate(string hash, int seeders) => new()
    {
        Title = "Some.Show.S01E01.1080p.WEB-DL",
        Magnet = "magnet:?xt=urn:btih:" + hash,
        InfoHash = hash,
        Size = 2L * 1024 * 1024 * 1024,
        Seeders = seeders,
        IndexerName = "test",
    };

    private static MagnetSelector Selector(BitmagnetClient? bitmagnet)
        => new(Array.Empty<IIndexerClient>(), new QualityScorer(NullLogger<QualityScorer>.Instance), NullLogger<MagnetSelector>.Instance,
            () => new PluginConfiguration(), titleRepair: null, lateSink: null, bitmagnet: bitmagnet);

    [Fact]
    public async Task DhtSeedersReplaceIndexerSeedersWhereKnown()
    {
        var inflated = new string('a', 40);
        var honest = new string('b', 40);
        var unknown = new string('c', 40);
        var bm = new FakeBitmagnet(new() { [inflated] = new DhtSwarm(21, 9), [honest] = new DhtSwarm(30, 1) });

        var result = await Selector(bm).WithDhtSeedersAsync(
            new List<IndexerCandidate> { Candidate(inflated.ToUpperInvariant(), 122), Candidate(honest, 28), Candidate(unknown, 17) },
            CancellationToken.None);

        Assert.Equal(new[] { 21, 30, 17 }, result.Select(c => c.Seeders).ToArray());
    }

    [Fact]
    public async Task WithoutBitmagnetCandidatesAreUnchanged()
    {
        var list = new List<IndexerCandidate> { Candidate(new string('d', 40), 50) };
        Assert.Same(list, await Selector(null).WithDhtSeedersAsync(list, CancellationToken.None));
    }
}
