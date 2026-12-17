using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Extracts catalog/JAV media codes (such as ABP-984, SSIS-001, FC2-PPV-1234567,
    /// T28-123) while avoiding false positives on regular movies, TV episodes, years,
    /// and codec/release tags (e.g. "Avatar 2009", "Iron Man 2008", "Season 01",
    /// "HDR10", "AAC20", "DD51", "BD1080").
    /// </summary>
    internal static class MediaCodeExtractor
    {
        private static readonly Regex Fc2Code = new(
            @"(?<![A-Z0-9])FC2[-_ ]?PPV[-_ ]?(\d{4,8})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Pure-letter prefixes (e.g. ABP-984, SSIS_001, abp984, ssis001, ABP 984).
        private static readonly Regex LetterCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{2,6})(?<sep>[-_ ]?)(?<num>\d{2,6})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Alphanumeric prefixes containing digits (e.g. T28-123, S2MBD-001) require
        // an explicit hyphen or underscore separator to avoid matching codecs.
        private static readonly Regex AlphaNumHyphenCode = new(
            @"(?<![A-Z0-9])(?<prefix>(?=[A-Z0-9]*[A-Z])(?=[A-Z0-9]*\d)[A-Z0-9]{2,6})(?<sep>[-_])(?<num>\d{3,6})(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Prefixes that frequently precede digits in normal movie/TV filenames
        // and technical release tags, never real media codes.
        private static readonly HashSet<string> ExcludedPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            // Episode / disc / volume / part markers
            "EP", "E", "S", "SE", "SEASON", "EPISODE", "PART", "PT", "VOL", "CD", "DISC", "DISK", "CHAPTER", "CH",
            "OVA", "OAD", "OAV", "SP", "NCOP", "NCED", "OP", "ED",
            // Video & audio codecs / technical tags
            "HDR", "SDR", "DV", "DOVI", "HEVC", "AVC", "H264", "H265", "X264", "X265", "MPEG", "MPG", "MP", "VP", "AV",
            "AAC", "AC", "EAC", "DD", "DDP", "DTS", "DTSHD", "FLAC", "PCM", "LPCM", "OPUS", "TRUEHD", "ATMOS",
            "BIT", "FPS", "KBPS", "MBPS",
            // Sources & resolutions
            "BD", "BDRIP", "BRRIP", "BLURAY", "DVD", "DVDRIP", "WEB", "WEBDL", "WEBRIP", "HDTV", "UHD", "FHD", "HD", "SD",
            "REMUX", "CAM", "TS", "TC", "RAW", "SUB", "DUB",
            // Common English words that appear before years or sequel numbers
            "THE", "AND", "FOR", "WITH", "FROM", "INTO", "OVER", "UNDER", "AFTER", "BEFORE",
            "MAN", "MEN", "WAR", "WARS", "DAY", "DAYS", "YEAR", "YEARS", "AGE", "END", "TOP", "NEW", "OLD", "BAD", "BIG",
            "RED", "BLUE", "DARK", "DEAD", "FAST", "LAST", "LOST", "LOVE", "STAR", "IRON", "KING", "LION", "BEAR", "BOYS",
            "DUNE", "AVATAR", "MATRIX", "ALIEN", "ALIENS", "ROCKY", "RAMBO", "SHREK", "CREED", "JOKER", "LOGAN", "BLADE",
            "OCEAN", "SPEED", "TAKEN", "DRIVE", "TRAIN", "HOUSE", "WORLD", "NIGHT", "LIGHT", "BLACK", "WHITE", "GREEN",
            "MOVIE", "FILM", "SHOW", "LIVE", "ZERO", "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN",
            "NO", "VER", "REV",
        };

        private static readonly HashSet<int> ResolutionNumbers = new()
        {
            240, 360, 480, 540, 576, 720, 1080, 1440, 2160, 4320,
        };

        public static string? Extract(string? value)
        {
            foreach (var code in ExtractAll(value))
            {
                return code;
            }

            return null;
        }

        /// <summary>
        /// Extracts all plausible media codes from a filename or candidate title,
        /// normalized as "PREFIX-NUMBER" (uppercase).
        /// </summary>
        public static IReadOnlyList<string> ExtractAll(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Array.Empty<string>();
            }

            var text = StripFileExtensionIfFilename(value.Trim());
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match fc2 in Fc2Code.Matches(text))
            {
                var normalized = $"FC2-PPV-{fc2.Groups[1].Value}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            foreach (Match match in LetterCode.Matches(text))
            {
                var prefix = match.Groups["prefix"].Value.ToUpperInvariant();
                var sep = match.Groups["sep"].Value;
                var numStr = match.Groups["num"].Value;

                if (!IsPlausibleCode(prefix, sep, numStr))
                {
                    continue;
                }

                var normalized = $"{prefix}-{numStr}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            foreach (Match match in AlphaNumHyphenCode.Matches(text))
            {
                var prefix = match.Groups["prefix"].Value.ToUpperInvariant();
                var sep = match.Groups["sep"].Value;
                var numStr = match.Groups["num"].Value;

                if (!IsPlausibleCode(prefix, sep, numStr))
                {
                    continue;
                }

                var normalized = $"{prefix}-{numStr}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            return results;
        }

        /// <summary>
        /// Returns true if <paramref name="candidateText"/> contains a media code
        /// equivalent to <paramref name="expectedCode"/>, tolerating separator
        /// differences (ABP-984 / ABP984 / ABP_984) and leading zeros (ABP-0984).
        /// </summary>
        public static bool ContainsMatchingCode(string? expectedCode, string? candidateText)
        {
            if (string.IsNullOrWhiteSpace(expectedCode) || string.IsNullOrWhiteSpace(candidateText))
            {
                return false;
            }

            var expectedKey = CanonicalComparisonKey(expectedCode);
            if (expectedKey is null)
            {
                return false;
            }

            foreach (var candidateCode in ExtractAll(candidateText))
            {
                if (string.Equals(CanonicalComparisonKey(candidateCode), expectedKey, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string? CanonicalComparisonKey(string code)
        {
            var trimmed = code.Trim().ToUpperInvariant();
            if (trimmed.StartsWith("FC2-PPV-", StringComparison.Ordinal))
            {
                var digits = trimmed.Substring("FC2-PPV-".Length).TrimStart('0');
                return "FC2-PPV-" + (digits.Length == 0 ? "0" : digits);
            }

            var dash = trimmed.LastIndexOf('-');
            if (dash <= 0 || dash >= trimmed.Length - 1)
            {
                return trimmed;
            }

            var prefix = trimmed.Substring(0, dash);
            var num = trimmed.Substring(dash + 1).TrimStart('0');
            return $"{prefix}-{(num.Length == 0 ? "0" : num)}";
        }

        private static bool IsPlausibleCode(string prefix, string sep, string numStr)
        {
            if (ExcludedPrefixes.Contains(prefix))
            {
                return false;
            }

            // Reject S01E02-like prefixes (e.g. "S01E" + "02").
            if (prefix.StartsWith("S", StringComparison.Ordinal)
                && prefix.EndsWith("E", StringComparison.Ordinal)
                && prefix.Length >= 3
                && char.IsDigit(prefix[1]))
            {
                return false;
            }

            if (!int.TryParse(numStr, out var number))
            {
                return false;
            }

            var looksLikeYear = numStr.Length == 4 && number >= 1900 && number <= 2099;

            // Prefix with embedded digits (e.g. T28, S2MBD, 1PON) requires an explicit
            // hyphen/underscore separator so technical tags like H264 / X265 / M4V01 don't match.
            var prefixHasDigit = false;
            foreach (var ch in prefix)
            {
                if (char.IsDigit(ch))
                {
                    prefixHasDigit = true;
                    break;
                }
            }

            if (prefixHasDigit)
            {
                if (sep is not ("-" or "_"))
                {
                    return false;
                }

                // Require at least 3 digits (e.g. T28-123, S2MBD-001).
                return numStr.Length >= 3 && !looksLikeYear;
            }

            // Space-separated "WORD 2021" or "WORD 01" is almost always a regular
            // movie title + year or sequel number, not a JAV media code.
            if (sep == " ")
            {
                if (looksLikeYear || numStr.Length < 3 || numStr.Length > 5 || ResolutionNumbers.Contains(number))
                {
                    return false;
                }

                // Space-separated codes are rare; restrict to classic 2-5 letter studio prefixes
                // and require 3-4 digits (e.g. "ABP 984").
                return prefix.Length is >= 2 and <= 5 && numStr.Length is >= 3 and <= 4;
            }

            // Compact form without separator (e.g. "abp984", "ssis001"):
            // must be 2-5 letters + 3-5 digits and not a year or resolution.
            if (sep.Length == 0)
            {
                if (looksLikeYear || ResolutionNumbers.Contains(number))
                {
                    return false;
                }

                return prefix.Length is >= 2 and <= 5 && numStr.Length is >= 3 and <= 5;
            }

            // Explicit hyphen/underscore form (e.g. "ABP-984", "SSIS-001", "HEYZO-1234", "ABW-276"):
            if (ResolutionNumbers.Contains(number))
            {
                return false;
            }

            // A 4-digit year after a 5-6 letter word like "Dune-2021" or "Alien-1979"
            // is usually a movie title + year unless the prefix is a short studio code.
            if (looksLikeYear && prefix.Length >= 4)
            {
                return false;
            }

            // Require at least 3 digits (or 2 digits only for short 2-4 letter prefixes
            // like "SD-01" excluded above, "MK-99" etc. — keep 3..6 to avoid "CD-01" noise).
            return numStr.Length >= 3;
        }

        private static string StripFileExtensionIfFilename(string text)
        {
            // Only strip known media/subtitle extensions so dotted release titles
            // like "Breaking.Bad.S01E01.1080p.BluRay" do not lose their final token.
            var ext = Path.GetExtension(text);
            if (!string.IsNullOrEmpty(ext) && ext.Length <= 5)
            {
                var lower = ext.ToLowerInvariant();
                if (lower is ".mkv" or ".mp4" or ".avi" or ".mov" or ".wmv" or ".m4v" or ".ts" or ".m2ts"
                    or ".webm" or ".flv" or ".iso" or ".strm" or ".srt" or ".ass" or ".ssa" or ".vtt" or ".html")
                {
                    var withoutExt = Path.GetFileNameWithoutExtension(text);
                    if (!string.IsNullOrWhiteSpace(withoutExt))
                    {
                        return withoutExt;
                    }
                }
            }

            // If it looks like a full path, take just the file name portion.
            if (text.Contains('/') || text.Contains('\\'))
            {
                var fileName = Path.GetFileName(text);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    return StripFileExtensionIfFilename(fileName);
                }
            }

            return text;
        }
    }
}
