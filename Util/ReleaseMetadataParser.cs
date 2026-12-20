using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Normalized release source family used to prefer time-synced subtitles
    /// (for example matching BluRay to BluRay, WEB-DL to WEB-DL).
    /// </summary>
    internal enum ReleaseSource
    {
        Unknown,
        BluRay,
        Web,
        Hdtv,
        Dvd,
        Cam,
    }

    /// <summary>
    /// Structured metadata parsed from either a local video filename
    /// (SubtitleSearchRequest.MediaPath) or a subtitle candidate title.
    /// </summary>
    internal sealed class ReleaseMetadata
    {
        public string CleanTitle { get; init; } = string.Empty;

        public int? Season { get; init; }

        public int? Episode { get; init; }

        public int? Year { get; init; }

        public ReleaseSource Source { get; init; }

        public string? Resolution { get; init; }

        public string? ReleaseGroup { get; init; }

        public IReadOnlySet<string> Editions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool HasSeasonEpisode => Season.HasValue && Episode.HasValue;
    }

    /// <summary>
    /// Parses release tags, season/episode markers, years, editions, and clean
    /// titles from media paths and subtitle titles.
    /// </summary>
    internal static class ReleaseMetadataParser
    {
        private static readonly Regex SeasonEpisodeStandard = new(
            @"(?<![A-Z0-9])S(?<season>\d{1,2})\s*E(?<episode>\d{1,3})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SeasonEpisodeX = new(
            @"(?<![A-Z0-9])(?<season>\d{1,2})x(?<episode>\d{1,3})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SeasonEpisodeVerbose = new(
            @"\bSeason\s*(?<season>\d{1,2})\s*(?:Episode|Ep\.?)\s*(?<episode>\d{1,3})\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SeasonEpisodeChinese = new(
            @"第\s*(?<season>\d{1,2}|[一二三四五六七八九十]{1,3})\s*季[\s._-]*第\s*(?<episode>\d{1,3}|[一二三四五六七八九十百]{1,4})\s*[集话話期]",
            RegexOptions.Compiled);

        private static readonly Regex EpisodeOnlyPattern = new(
            @"(?<![A-Z0-9])(?:EP|E)(?<episode>\d{2,3})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex EpisodeOnlyChinese = new(
            @"第\s*(?<episode>\d{1,3}|[一二三四五六七八九十百]{1,4})\s*[集话話期]",
            RegexOptions.Compiled);

        private static readonly Regex YearPattern = new(
            @"(?<!\d)(18\d{2}|19\d{2}|20\d{2})(?!\d)",
            RegexOptions.Compiled);

        private static readonly Regex ResolutionPattern = new(
            @"(?<![A-Z0-9])(2160p|1080p|1080i|720p|576p|480p|4k)(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ReleaseGroupPattern = new(
            @"-(?<group>[A-Za-z][A-Za-z0-9]{1,15})(?:\.(?:eng|en|zh|chi|zho|chs|cht|srt|mkv|mp4))?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex TechnicalCutoffPattern = new(
            @"(?:(?<![A-Z0-9])(?:S\d{1,2}E\d{1,3}|\d{1,2}x\d{1,3}|2160p|1080p|1080i|720p|576p|480p|4K|8K|UHD|FHD|BluRay|Blu-Ray|BDRip|BRRip|Remux|WEB-DL|WEBDL|WEBRip|WEB|HDTV|DVDRip|DVDSCR|HDRip|x264|x265|H\.?264|H\.?265|HEVC|AVC|10bit|8bit|HDR10\+?|HDR|DV|DoVi|DDP?\d|DD\d|AAC|AC3|DTS|FLAC|Atmos|TrueHD|PROPER|REPACK|EXTENDED|UNRATED|IMAX|INTERNAL|LIMITED|UNCENSORED|DECENSORED|LEAKED|LEAK|HACKED|HACK)(?![A-Z0-9]))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Trailing release/subtitle/disc markers (e.g. "-uc", "-c", "-u", "-ch", "-ltx", "-cd1").
        private static readonly Regex TrailingVariantSuffix = new(
            @"(?:[-_.\s]+(?:uc|u|c|ch|chs|cht|cn|sub|ltx|uncensored|decensored|leak|leaked|hack|hacked|4k|8k|fhd|hd|sd|cd\d+|part\d+|disc\d+))+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex BracketedTagPattern = new(
            @"\[[^\]]*\]|【[^】]*】|\((?:18|19|20)\d{2}\)",
            RegexOptions.Compiled);

        private static readonly HashSet<string> NonReleaseGroupSuffixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "dl", "rip", "ray", "x264", "x265", "h264", "h265", "hevc", "avc", "10bit", "hdr", "hdr10",
            "eng", "en", "zh", "cn", "tw", "cht", "chs", "chi", "zho", "jpn", "ja", "kor", "ko",
            "orig", "sub", "subs", "srt", "co", "com", "net", "org", "tv", "hd", "sd", "4k", "8k", "fhd",
            "uc", "u", "c", "ltx", "leak", "hack", "uncensored",
        };

        public static ReleaseMetadata Parse(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return new ReleaseMetadata();
            }

            var raw = MediaCodeExtractor.CleanNoisePrefixes(input);
            var (season, episode) = ParseSeasonEpisode(raw);
            var year = ParseYear(raw);
            var source = ParseSource(raw);
            var resolution = ParseResolution(raw);
            var releaseGroup = ParseReleaseGroup(raw);
            var editions = ParseEditions(raw);
            var cleanTitle = ExtractCleanTitle(raw, year);

            return new ReleaseMetadata
            {
                CleanTitle = cleanTitle,
                Season = season,
                Episode = episode,
                Year = year,
                Source = source,
                Resolution = resolution,
                ReleaseGroup = releaseGroup,
                Editions = editions,
            };
        }

        /// <summary>
        /// Strips trailing variant markers (such as "-uc", "-c", "-ltx", "-cd1")
        /// from a raw title so fallback queries are not polluted by suffix tags.
        /// </summary>
        public static string StripTrailingVariantSuffixes(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return string.Empty;
            }

            var cleaned = TrailingVariantSuffix.Replace(title.Trim(), string.Empty).Trim();
            return string.IsNullOrWhiteSpace(cleaned) ? title.Trim() : cleaned;
        }

        public static bool ContainsCjk(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (var ch in text)
            {
                if ((ch >= '\u4E00' && ch <= '\u9FFF')
                    || (ch >= '\u3400' && ch <= '\u4DBF')
                    || (ch >= '\u3040' && ch <= '\u30FF')
                    || (ch >= '\uAC00' && ch <= '\uD7AF'))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ContainsLatinLetters(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            var count = 0;
            foreach (var ch in text)
            {
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                {
                    count++;
                    if (count >= 2)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static (int? Season, int? Episode) ParseSeasonEpisode(string text)
        {
            var match = SeasonEpisodeStandard.Match(text);
            if (!match.Success)
            {
                match = SeasonEpisodeX.Match(text);
            }

            if (!match.Success)
            {
                match = SeasonEpisodeVerbose.Match(text);
            }

            if (match.Success
                && int.TryParse(match.Groups["season"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
                && int.TryParse(match.Groups["episode"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var episode))
            {
                return (season, episode);
            }

            var cnSe = SeasonEpisodeChinese.Match(text);
            if (cnSe.Success)
            {
                var cnSeason = ParseArabicOrChineseInt(cnSe.Groups["season"].Value);
                var cnEpisode = ParseArabicOrChineseInt(cnSe.Groups["episode"].Value);
                if (cnSeason.HasValue && cnEpisode.HasValue)
                {
                    return (cnSeason.Value, cnEpisode.Value);
                }
            }

            var epOnly = EpisodeOnlyPattern.Match(text);
            if (epOnly.Success
                && int.TryParse(epOnly.Groups["episode"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ep))
            {
                return (null, ep);
            }

            var cnEpOnly = EpisodeOnlyChinese.Match(text);
            if (cnEpOnly.Success)
            {
                var cnEp = ParseArabicOrChineseInt(cnEpOnly.Groups["episode"].Value);
                if (cnEp.HasValue)
                {
                    return (null, cnEp.Value);
                }
            }

            return (null, null);
        }

        private static int? ParseArabicOrChineseInt(string raw)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var arabic))
            {
                return arabic;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var total = 0;
            var current = 0;
            foreach (var ch in raw.Trim())
            {
                var digit = ch switch
                {
                    '一' => 1,
                    '二' => 2,
                    '三' => 3,
                    '四' => 4,
                    '五' => 5,
                    '六' => 6,
                    '七' => 7,
                    '八' => 8,
                    '九' => 9,
                    _ => -1,
                };

                if (digit > 0)
                {
                    current = digit;
                }
                else if (ch == '十')
                {
                    total += (current == 0 ? 1 : current) * 10;
                    current = 0;
                }
                else if (ch == '百')
                {
                    total += (current == 0 ? 1 : current) * 100;
                    current = 0;
                }
                else
                {
                    return null;
                }
            }

            var result = total + current;
            return result > 0 ? result : null;
        }

        private static int? ParseYear(string text)
        {
            var cutoff = TechnicalCutoffPattern.Match(text);
            var scope = cutoff.Success && cutoff.Index > 0 ? text.Substring(0, cutoff.Index) : text;

            int? found = null;
            foreach (Match m in YearPattern.Matches(scope))
            {
                if (int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                {
                    found = y;
                }
            }

            if (found.HasValue)
            {
                return found;
            }

            foreach (Match m in YearPattern.Matches(text))
            {
                if (int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                {
                    return y;
                }
            }

            return null;
        }

        private static ReleaseSource ParseSource(string text)
        {
            var lower = text.ToLowerInvariant();
            if (Regex.IsMatch(lower, @"(?<![a-z0-9])(blu-?ray|bdrip|brrip|bdremux|remux)(?![a-z0-9])"))
            {
                return ReleaseSource.BluRay;
            }

            if (Regex.IsMatch(lower, @"(?<![a-z0-9])(web-?dl|webrip|web|amzn|nf|dsnp|atvp|hmax)(?![a-z0-9])"))
            {
                return ReleaseSource.Web;
            }

            if (Regex.IsMatch(lower, @"(?<![a-z0-9])(hdtv|pdtv|sdtv|dsr)(?![a-z0-9])"))
            {
                return ReleaseSource.Hdtv;
            }

            if (Regex.IsMatch(lower, @"(?<![a-z0-9])(dvdrip|dvdscr|dvd|dvdr)(?![a-z0-9])"))
            {
                return ReleaseSource.Dvd;
            }

            if (Regex.IsMatch(lower, @"(?<![a-z0-9])(hdcam|camrip|cam|hdts|telesync)(?![a-z0-9])"))
            {
                return ReleaseSource.Cam;
            }

            return ReleaseSource.Unknown;
        }

        private static string? ParseResolution(string text)
        {
            var match = ResolutionPattern.Match(text);
            if (!match.Success)
            {
                return null;
            }

            var value = match.Groups[1].Value.ToLowerInvariant();
            return value == "4k" ? "2160p" : value;
        }

        private static string? ParseReleaseGroup(string text)
        {
            if (!TechnicalCutoffPattern.IsMatch(text))
            {
                return null;
            }

            var trimmed = Regex.Replace(text, @"\s*\([^)]*\)\s*$", string.Empty).Trim();
            var match = ReleaseGroupPattern.Match(trimmed);
            if (!match.Success)
            {
                return null;
            }

            var group = match.Groups["group"].Value;
            if (NonReleaseGroupSuffixes.Contains(group))
            {
                return null;
            }

            return group;
        }

        private static HashSet<string> ParseEditions(string text)
        {
            var editions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lower = text.ToLowerInvariant();

            if (Regex.IsMatch(lower, @"\bextended\b"))
            {
                editions.Add("extended");
            }

            if (Regex.IsMatch(lower, @"\bdirector'?s?[\s._-]*cut\b"))
            {
                editions.Add("directors-cut");
            }

            if (Regex.IsMatch(lower, @"\bunrated\b"))
            {
                editions.Add("unrated");
            }

            if (Regex.IsMatch(lower, @"\bimax\b"))
            {
                editions.Add("imax");
            }

            if (Regex.IsMatch(lower, @"\btheatrical\b"))
            {
                editions.Add("theatrical");
            }

            if (Regex.IsMatch(lower, @"\b(?:proper|repack)\b"))
            {
                editions.Add("repack");
            }

            return editions;
        }

        private static string ExtractCleanTitle(string raw, int? year)
        {
            var working = BracketedTagPattern.Replace(raw, " ");

            var techMatch = TechnicalCutoffPattern.Match(working);
            if (techMatch.Success && techMatch.Index > 0)
            {
                working = working.Substring(0, techMatch.Index);
            }

            if (year.HasValue)
            {
                var yearToken = year.Value.ToString(CultureInfo.InvariantCulture);
                var yearIndex = working.LastIndexOf(yearToken, StringComparison.Ordinal);
                if (yearIndex > 0)
                {
                    working = working.Substring(0, yearIndex);
                }
            }

            working = StripTrailingVariantSuffixes(working);

            var sb = new StringBuilder(working.Length);
            foreach (var ch in working)
            {
                if (char.IsLetterOrDigit(ch) || ch == '\'')
                {
                    sb.Append(ch);
                }
                else if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }
            }

            return sb.ToString().Trim();
        }
    }
}
