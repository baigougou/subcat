using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Extracts catalog/JAV/FC2 media codes (such as ABP-984, ABW-108-UC,
    /// hhd800.com@ABW-108, FC2-PPV-4889513, FC2-4889513, 300MIUM-123,
    /// 010120-001, T28-123) while avoiding false positives on regular movies,
    /// TV episodes, years, and codec/release tags.
    /// </summary>
    internal static class MediaCodeExtractor
    {
        // Known media/subtitle file extensions stripped before code or title parsing.
        internal static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".avi", ".mov", ".wmv", ".m4v", ".ts", ".m2ts", ".mts",
            ".webm", ".flv", ".f4v", ".rmvb", ".rm", ".mpg", ".mpeg", ".vob", ".asf",
            ".3gp", ".divx", ".ogm", ".ogv", ".wtv", ".iso", ".strm",
            ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup", ".html",
        };

        // Strip leading ad/website prefixes such as "hhd800.com@", "4k688.com@",
        // "www.kcf9.cc@", "[Thz.la]", "【xxx.com】".
        private static readonly Regex LeadingBracketDomain = new(
            @"^(?:\s*[\[\(【]\s*(?:https?://)?(?:www\.)?[a-z0-9][a-z0-9-]*\.(?:com|net|org|cc|la|me|tv|cn|jp|xyz|info|biz|top|club|vip|io|co|pw|gg|to|pro|site|online)[^\]\)】]*[\]\)】]\s*[-_@\s]*)+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LeadingDomainPrefix = new(
            @"^(?:(?:https?://)?(?:www\.)?[a-z0-9][a-z0-9-]{0,30}\.(?:com|net|org|cc|la|me|tv|cn|jp|xyz|info|biz|top|club|vip|io|co|pw|gg|to|pro|site|online)\s*[@_\-\s]+)+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Trailing version suffix that may appear directly attached to digits (e.g. ABW-108UC, ABW-108C, FC2-PPV-1234567C).
        private const string TrailingBoundary = @"(?:(?=(?:UC|CH|CHS|CHT|CN|EN|JP|4K|U|C|A|B)(?![A-Z0-9]))|(?![A-Z0-9]))";

        // Matches FC2-PPV-4889513, fc2-ppv-834923, FC2 PPV 1925457, FC2PPV1234567,
        // FC2-4889513, FC2_4889513, FC2 4889513, FC24889513 (5-8 digits).
        private static readonly Regex Fc2Code = new(
            @"(?<![A-Z0-9])FC2(?:[-_ ]?PPV)?[-_ ]?(?<num>\d{5,8})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Matches date-style uncensored codes such as 010120-001, 010120_001, 1PON-010120-001, CARIB-010120-001.
        private static readonly Regex DateStyleCode = new(
            @"(?<![A-Z0-9])(?<date>(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{2}|\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01]))[-_](?<num>\d{3})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Alphanumeric prefixes containing digits (e.g. 300MIUM-123, 259LUXU-1234,
        // 200GANA-2500, 546EROFV-123, T28-123, S2MBD-001) require an explicit - or _ separator.
        private static readonly Regex AlphaNumHyphenCode = new(
            @"(?<![A-Z0-9])(?<prefix>(?=[A-Z0-9]*[A-Z])(?=[A-Z0-9]*\d)[A-Z0-9]{2,8})(?<sep>[-_])(?<num>\d{3,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Pure-letter prefixes with explicit hyphen/underscore separator (e.g. ABP-984, ABW-108-UC, ABW-108UC, HEYZO-1234).
        private static readonly Regex LetterHyphenCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{2,6})(?<sep>[-_])(?<num>\d{2,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Pure-letter prefixes with space or no separator (e.g. abw108, abw108uc, ssis088, ABP 984).
        private static readonly Regex LetterCompactCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{2,6})(?<sep> ?)(?<num>\d{3,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Detects common hardcoded-Chinese filename markers like -C, -UC, -CH, -CHS, -CHT, or tight 123C / 123UC.
        private static readonly Regex HardcodedChineseMarker = new(
            @"(?:[-_.\s](?:UC|CH|CHS|CHT|C)(?=$|[-_.\s])|\d(?:UC|CH|CHS|CHT|C)$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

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
            // Uncensored studio tags that precede date-style codes (date code is extracted instead)
            "1PON", "1PONDO", "CARIB", "CARIBBEAN", "CARIBBEANCOM", "10MUSUME", "PACOPACOMAMA", "PACO",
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

        /// <summary>
        /// Extracts the highest-confidence media code from a filename or title.
        /// </summary>
        public static string? Extract(string? value)
        {
            foreach (var code in ExtractAll(value))
            {
                return code;
            }

            return null;
        }

        /// <summary>
        /// Extracts a media code from a full media path: inspects the filename
        /// first, and if none is found (e.g. "ABW-108-UC/1.mp4"), falls back to
        /// the immediate parent directory name.
        /// </summary>
        public static string? ExtractFromPath(string? mediaPath, bool allowParentFolderFallback = true)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return null;
            }

            var fromFile = Extract(mediaPath);
            if (!string.IsNullOrWhiteSpace(fromFile) || !allowParentFolderFallback)
            {
                return fromFile;
            }

            try
            {
                var dir = Path.GetDirectoryName(mediaPath.Trim());
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    var folderName = Path.GetFileName(dir.TrimEnd('/', '\\'));
                    if (!string.IsNullOrWhiteSpace(folderName))
                    {
                        return Extract(folderName);
                    }
                }
            }
            catch (ArgumentException)
            {
                // Ignore malformed paths.
            }

            return null;
        }

        /// <summary>
        /// Strips leading site/ad prefixes (e.g. "hhd800.com@", "[Thz.la]") and
        /// known media file extensions.
        /// </summary>
        public static string CleanNoisePrefixes(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var text = StripFileExtensionIfFilename(value.Trim());
            string previous;
            do
            {
                previous = text;
                text = LeadingBracketDomain.Replace(text, string.Empty).Trim();
                text = LeadingDomainPrefix.Replace(text, string.Empty).Trim();
            }
            while (!string.Equals(text, previous, StringComparison.Ordinal));

            return text;
        }

        /// <summary>
        /// Returns true if the filename carries a common hardcoded-Chinese marker
        /// such as "-C", "-UC", "-CH", "-CHS", "-CHT", or "108UC" / "108C".
        /// </summary>
        public static bool HasHardcodedChineseSuffix(string? mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return false;
            }

            var stem = StripFileExtensionIfFilename(mediaPath.Trim());
            return HardcodedChineseMarker.IsMatch(stem);
        }

        /// <summary>
        /// If <paramref name="code"/> is an FC2 code ("FC2-PPV-4889513"), returns
        /// its numeric ID ("4889513"); otherwise returns null.
        /// </summary>
        public static string? ExtractFc2Digits(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return null;
            }

            const string prefix = "FC2-PPV-";
            return code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? code.Substring(prefix.Length)
                : null;
        }

        /// <summary>
        /// Extracts all plausible media codes from a filename or candidate title,
        /// ordered from highest confidence (FC2, date-style, hyphenated) to compact.
        /// </summary>
        public static IReadOnlyList<string> ExtractAll(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Array.Empty<string>();
            }

            var text = CleanNoisePrefixes(value);
            if (string.IsNullOrWhiteSpace(text))
            {
                return Array.Empty<string>();
            }

            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. FC2 codes (always normalized to FC2-PPV-<digits>).
            foreach (Match fc2 in Fc2Code.Matches(text))
            {
                var normalized = $"FC2-PPV-{fc2.Groups["num"].Value}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            // 2. Date-style codes (e.g. 010120-001, 1PON-010120_001).
            foreach (Match dateMatch in DateStyleCode.Matches(text))
            {
                var normalized = $"{dateMatch.Groups["date"].Value}-{dateMatch.Groups["num"].Value}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            // 3. Explicit hyphen/underscore pure-letter codes (ABP-984, ABW-108-UC, HEYZO-1234).
            AddPatternMatches(LetterHyphenCode, text, results, seen);

            // 4. Explicit hyphen/underscore alphanumeric-prefix codes (300MIUM-123, 259LUXU-1234, T28-123).
            AddPatternMatches(AlphaNumHyphenCode, text, results, seen);

            // 5. Compact/space-separated pure-letter codes (abw108, abw108uc, ssis088, ABP 984).
            AddPatternMatches(LetterCompactCode, text, results, seen);

            return results;
        }

        /// <summary>
        /// Returns true if <paramref name="candidateText"/> contains a media code
        /// equivalent to <paramref name="expectedCode"/>, tolerating separator
        /// differences (ABP-984 / ABP984 / FC2-PPV-4889513 / FC2-4889513 / FC2 PPV 4889513)
        /// and leading zeros (ABP-0984).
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

        private static void AddPatternMatches(
            Regex pattern,
            string text,
            List<string> results,
            HashSet<string> seen)
        {
            foreach (Match match in pattern.Matches(text))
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
            if (ExcludedPrefixes.Contains(prefix)
                || string.Equals(prefix, "FC2", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prefix, "FC2PPV", StringComparison.OrdinalIgnoreCase))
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

                // Require at least 3 digits (e.g. 300MIUM-123, 259LUXU-1234, T28-123, S2MBD-001).
                return numStr.Length >= 3 && !looksLikeYear && !ResolutionNumbers.Contains(number);
            }

            if (sep == " ")
            {
                if (looksLikeYear || ResolutionNumbers.Contains(number))
                {
                    return false;
                }

                return prefix.Length is >= 2 and <= 5 && numStr.Length is >= 3 and <= 4;
            }

            if (sep.Length == 0)
            {
                if (looksLikeYear || ResolutionNumbers.Contains(number))
                {
                    return false;
                }

                return prefix.Length is >= 2 and <= 5 && numStr.Length is >= 3 and <= 5;
            }

            // Explicit hyphen/underscore form (e.g. ABP-984, SSIS-088, HEYZO-1234):
            if (ResolutionNumbers.Contains(number))
            {
                return false;
            }

            if (looksLikeYear && prefix.Length >= 4)
            {
                return false;
            }

            return numStr.Length >= 3;
        }

        internal static string StripFileExtensionIfFilename(string text)
        {
            if (text.Contains('/') || text.Contains('\\'))
            {
                var fileName = Path.GetFileName(text);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    text = fileName;
                }
            }

            var ext = Path.GetExtension(text);
            if (!string.IsNullOrEmpty(ext) && KnownExtensions.Contains(ext))
            {
                var withoutExt = Path.GetFileNameWithoutExtension(text);
                if (!string.IsNullOrWhiteSpace(withoutExt))
                {
                    return withoutExt;
                }
            }

            return text;
        }
    }
}
