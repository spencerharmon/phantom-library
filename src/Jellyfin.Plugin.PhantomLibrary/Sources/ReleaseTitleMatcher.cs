using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.PhantomLibrary.Sources;

/// <summary>
/// Decides whether a torrent release names the requested title. Indexer results are matched by
/// relevance only, and gostream validates episodes by SxxEyy alone, so a release of a different
/// show/film that shares a prefix or a multi-film pack was accepted and served (2026-12:
/// "Adventure Time Side Quests S01E04" played for Adventure Time S01E04; a 50-film pack played
/// Indiana Jones for Yojimbo). A release matches when, in one of its "/"-separated name segments,
/// the requested title appears as whole words and is followed only by release markers (year,
/// season/episode, resolution/source tags, country tags) or nothing — never by more title words.
/// </summary>
public static partial class ReleaseTitleMatcher
{
    private static readonly char[] SegmentSeparators = { '/', '|' };

    private static readonly HashSet<string> CountryTags = new(StringComparer.Ordinal) { "us", "uk", "au", "nz", "ca", "usa" };

    private static readonly HashSet<string> MarkerWords = new(StringComparer.Ordinal)
    {
        "complete", "season", "seasons", "series", "temporada", "saison", "staffel", "collection",
        "bluray", "bdrip", "brrip", "bdremux", "remux", "webrip", "web", "webdl", "dl", "hdtv", "hdrip",
        "dvdrip", "dvd", "uhd", "hdr", "hdr10", "dv", "dovi", "4k", "x264", "x265", "h264", "h265", "hevc",
        "avc", "aac", "ac3", "dts", "ddp", "ddp5", "dd5", "atmos", "10bit", "8bit", "repack", "proper",
        "internal", "multi", "dual", "criterion", "extended", "uncut", "remastered", "imax", "unrated",
        "directors", "limited", "amzn", "nf", "dsnp", "hmax", "max", "atvp", "hulu", "pcok", "mini",
        "miniseries", "part", "vol", "volume", "pilot", "special", "specials", "ova", "batch", "movie",
    };

    [GeneratedRegex(@"^(s\d{1,2}(e\d{1,3})*|e\d{1,3}|ep\d{1,3}|\d{1,2}x\d{1,3}|\d{3,4}p|\d{3,4}i|s\d{1,2}e\d{1,3}e\d{1,3})$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkerTokenRegex();

    [GeneratedRegex(@"^(19|20)\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex YearRegex();

    /// <summary>
    /// Returns true when <paramref name="releaseTitle"/> names <paramref name="title"/>. With no
    /// title to check against (null/blank) nothing is filtered. <paramref name="year"/> (movies only)
    /// rejects a different year immediately following the title (remakes / namesakes), ±1 tolerated.
    /// </summary>
    /// <param name="releaseTitle">Indexer release / torrent name.</param>
    /// <param name="title">Requested movie or series title.</param>
    /// <param name="year">Requested movie year, or null (series).</param>
    /// <returns>Whether the release is for the requested title.</returns>
    public static bool Matches(string? releaseTitle, string? title, int? year = null)
    {
        var want = Tokens(title);
        if (want.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(releaseTitle))
        {
            return false;
        }

        var wantNoThe = want.Count > 1 && want[0] == "the" ? want.Skip(1).ToList() : null;
        foreach (var segment in releaseTitle.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = Tokens(segment);
            if (MatchesIn(tokens, want, year) || (wantNoThe is not null && MatchesIn(tokens, wantNoThe, year)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesIn(List<string> tokens, List<string> want, int? year)
    {
        for (var start = 0; start + want.Count <= tokens.Count; start++)
        {
            if (!want.Select((w, i) => tokens[start + i] == w).All(x => x))
            {
                continue;
            }

            if (FollowedByMarkers(tokens, start + want.Count, year))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FollowedByMarkers(List<string> tokens, int i, int? year)
    {
        // Skip a leading "the"/country tag/year run right after the title, then require the end of
        // the name or a release marker. Anything else is another title ("Adventure Time Side Quests").
        for (; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (YearRegex().IsMatch(t))
            {
                if (year is int y && Math.Abs(int.Parse(t, CultureInfo.InvariantCulture) - y) > 1)
                {
                    return false;
                }

                continue;
            }

            if (CountryTags.Contains(t))
            {
                continue;
            }

            return MarkerWords.Contains(t) || MarkerTokenRegex().IsMatch(t);
        }

        return true;
    }

    private static List<string> Tokens(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return new List<string>();
        }

        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch == '&')
            {
                sb.Append(" and ");
            }
            else if (ch == '\'' || ch == '\u2019')
            {
                // "Grey's" -> "greys"
            }
            else
            {
                sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
            }
        }

        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}
