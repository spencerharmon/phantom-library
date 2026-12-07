using Jellyfin.Plugin.PhantomLibrary.Sources;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public class ReleaseTitleMatcherTests
{
    [Theory]
    // The 2026-12 wrong-show / wrong-film plays.
    [InlineData("www.UIndex.org    -    Adventure Time Side Quests S01E04 Rescue Princess 1080p DSNP WEB-DL", "Adventure Time", null, false)]
    [InlineData("Adventure.Time.Side.Quests.S01E05.1080p.WEB.h264-DOLORES[EZTVx.to].mkv", "Adventure Time", null, false)]
    [InlineData("【更多蓝光电影访问 www.BBQDDQ.com】IMDB电影合集.TOP101-150.简繁英字幕.大部分国语音轨", "Yojimbo", 1961, false)]
    [InlineData("IMDB TOP 101-150 BluRay 1080p x265 10bit MNHD-FRDS", "Yojimbo", 1961, false)]
    // Correct releases, incl. site prefixes, separators, country tags, bracket groups.
    [InlineData("www.Torrenting.com - Adventure Time S01E03 Prisoners of Love 1080p MAX WEB-DL DDP2 0 H 264-Kitsune", "Adventure Time", null, true)]
    [InlineData("Adventure.Time.S01.1080p.BluRay.x264", "Adventure Time", null, true)]
    [InlineData("Yojimbo (1961) [1080p] [BluRay] [YTS.MX]", "Yojimbo", 1961, true)]
    [InlineData("Yojimbo.1961.1080p.CRITERION.BluRay.x264.anoXmous", "Yojimbo", 1961, true)]
    [InlineData("Телохранитель / Yojimbo [1961 BDRip 1080p] MVO + AVO", "Yojimbo", 1961, true)]
    [InlineData("Euphoria US S01E01 iNTERNAL MULTi 1080p WEB H264-PRiNTER", "Euphoria", null, true)]
    [InlineData("Euphoria.US.S01.REPACK.1080p.AMZN.WEBRip.DDP5.1.x264-KiNGS[rartv]", "Euphoria", null, true)]
    [InlineData("Sex and the City S01E01 Sex and the City 1080p AMZN WEB-DL DDP5 1 H 264-NTb", "Sex and the City", null, true)]
    [InlineData("Sex.And.The.City.S01.1080p.BluRay.x265-RARBG", "Sex and the City", null, true)]
    [InlineData("The Office US S02E01 720p", "The Office", null, true)]
    [InlineData("Office.US.S02E01.720p", "The Office", null, true)]
    [InlineData("Greys.Anatomy.S01E01.1080p", "Grey's Anatomy", null, true)]
    [InlineData("Fast & Furious 2009 1080p", "Fast & Furious", 2009, true)]
    [InlineData("Pokemon S01E01 1080p", "Pokémon", null, true)]
    // A remake with the same title but another year is a different film.
    [InlineData("Scarface 1983 1080p BluRay", "Scarface", 1932, false)]
    [InlineData("Scarface 1932 1080p BluRay", "Scarface", 1932, true)]
    // Title must be whole words and not a prefix of a longer title.
    [InlineData("Batman Begins 2005 1080p", "Batman", 1989, false)]
    [InlineData("Antman 2015 1080p", "Ant", 2015, false)]
    public void MatchesRequestedTitleOnly(string release, string title, int? year, bool expected)
        => Assert.Equal(expected, ReleaseTitleMatcher.Matches(release, title, year));

    [Fact]
    public void NoRequestedTitleFiltersNothing()
        => Assert.True(ReleaseTitleMatcher.Matches("anything", null));
}

public class MagnetSelectorReleaseTitleFilterTests
{
    private static Jellyfin.Plugin.PhantomLibrary.Clients.IndexerCandidate C(string title) => new()
    {
        Title = title,
        Magnet = "magnet:?xt=urn:btih:" + System.Guid.NewGuid().ToString("N"),
        InfoHash = System.Guid.NewGuid().ToString("N"),
        Size = 2L * 1024 * 1024 * 1024,
        Seeders = 10,
        IndexerName = "test",
    };

    [Fact]
    public void ProductionSelectorDropsReleasesOfOtherTitles()
    {
        var sel = new MagnetSelector(
            System.Array.Empty<Jellyfin.Plugin.PhantomLibrary.Clients.IIndexerClient>(),
            new Jellyfin.Plugin.PhantomLibrary.Materialisation.QualityScorer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.PhantomLibrary.Materialisation.QualityScorer>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MagnetSelector>.Instance,
            () => new Jellyfin.Plugin.PhantomLibrary.Configuration.PluginConfiguration(),
            filterByReleaseTitle: true);
        var kept = sel.OnlyRequestedTitle(
            new System.Collections.Generic.List<Jellyfin.Plugin.PhantomLibrary.Clients.IndexerCandidate>
            {
                C("Adventure.Time.S01E04.1080p.WEB"),
                C("Adventure.Time.Side.Quests.S01E04.1080p.WEB.h264-DOLORES"),
            },
            new Jellyfin.Plugin.PhantomLibrary.Clients.IndexerQuery { Type = "episode", Tmdb = 15260, Title = "Adventure Time", Season = 1, Episode = 4 },
            "episode");
        Assert.Equal(new[] { "Adventure.Time.S01E04.1080p.WEB" }, System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(kept, k => k.Title)));
    }
}
