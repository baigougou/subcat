using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Extracts catalog/JAV/FC2 media codes (such as ABP-984, ABW-108-UC,
    /// hhd800.com@ABW-108, FC2-PPV-4889513, FC2-4889513, 300MIUM-123,
    /// CW3D2BD-04, LAFBD-56, MKBD-S94, 010120-001, T28-123) while avoiding
    /// false positives on regular movies, TV episodes, years, and codec tags.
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

        // Strip leading non-code quality brackets such as "[FHD]STAR-467", "[HD]", "[4K]", "[中字]", "[無碼]".
        private static readonly Regex LeadingQualityBracket = new(
            @"^(?:\s*[\[\(【]\s*(?:FHD|UHD|HD|SD|4K|8K|1080P|720P|2160P|BD|DVD|中字|中文|中文字幕|無碼|无码|有碼|有码|流出|破解|UNCENSORED|SUB|CHS|CHT)\s*[\]\)】]\s*[-_@\s]*)+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LeadingDomainPrefix = new(
            @"^(?:(?:https?://)?(?:www\.)?[a-z0-9][a-z0-9-]{0,30}\.(?:com|net|org|cc|la|me|tv|cn|jp|xyz|info|biz|top|club|vip|io|co|pw|gg|to|pro|site|online)\s*[@_\-\s]+)+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Strip trailing website/domain watermarks such as "IPX-347-nyap2p.com" or "ABW-108_489155.com"
        // without consuming the catalog number ("-347") preceding the domain.
        private static readonly Regex TrailingDomainSuffix = new(
            @"(?:[-_@\s]+(?:www\.)?(?:[a-z][a-z0-9]{1,24}(?:-[a-z][a-z0-9]{1,20})?|[0-9]{2,12}[a-z0-9]{0,12})\.(?:com|net|org|cc|la|me|tv|cn|jp|xyz|info|biz|top|club|vip|io|co|pw|gg|to|pro|site|online))+$",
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

        // Matches S-series uncensored Blu-ray codes such as MKBD-S94, CWPBD-S12, KPBD-S05.
        private static readonly Regex SeriesSubPrefixCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{3,7})[-_](?<snum>S\d{2,4})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Alphanumeric prefixes containing digits (e.g. 300MIUM-123, 259LUXU-1234,
        // 200GANA-2500, 546EROFV-123, T28-123, S2MBD-001, CW3D2BD-04, SM3D2DBD-17) require an explicit - or _ separator.
        private static readonly Regex AlphaNumHyphenCode = new(
            @"(?<![A-Z0-9])(?<prefix>(?=[A-Z0-9]*[A-Z])(?=[A-Z0-9]*\d)[A-Z0-9]{2,9})(?<sep>[-_])(?<num>\d{2,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Pure-letter prefixes with explicit hyphen/underscore separator (e.g. ABP-984, ABW-108-UC, LAFBD-56, HEYZO-1234).
        private static readonly Regex LetterHyphenCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{2,7})(?<sep>[-_])(?<num>\d{2,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Pure-letter prefixes with space or no separator (e.g. abw108, abw108uc, ssis088, ABP 984).
        private static readonly Regex LetterCompactCode = new(
            @"(?<![A-Z0-9])(?<prefix>[A-Z]{2,6})(?<sep> ?)(?<num>\d{3,6})" + TrailingBoundary,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Detects common hardcoded-Chinese filename markers like -C, -UC, -CH, -CHS, -CHT, or tight 123C / 123UC.
        private static readonly Regex HardcodedChineseMarker = new(
            @"(?:[-_.\s](?:UC|CH|CHS|CHT|C)(?=$|[-_.\s])|\d(?:UC|CH|CHS|CHT|C)$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex DiscOrSeasonSubfolder = new(
            @"^(?:CD\s*\d+|DISC\s*\d+|DISK\s*\d+|PART\s*\d+|DVD\s*\d+|SEASON\s*\d+|S\d{1,2}|SPECIALS)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex GenericOpaqueStem = new(
            @"^(?:\d{1,4}|[0-9a-f]{16,64}|movie|video|film|main|full|hd|fhd|uhd|4k|1080p|720p|part\s*\d+|cd\s*\d+|disc\s*\d+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> ExcludedPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            // Episode / disc / volume / part / structural markers
            "EP", "E", "S", "SE", "SEASON", "EPISODE", "PART", "PT", "VOL", "CD", "DISC", "DISK", "CHAPTER", "CH",
            "OVA", "OAD", "OAV", "SP", "NCOP", "NCED", "OP", "ED", "ACT", "CASE", "SCENE", "SC", "STAGE", "TYPE", "LEVEL",
            // Video & audio codecs / technical tags
            "HDR", "SDR", "DV", "DOVI", "HEVC", "AVC", "H264", "H265", "X264", "X265", "MPEG", "MPG", "MP", "VP", "AV",
            "AAC", "AC", "EAC", "DD", "DDP", "DTS", "DTSHD", "FLAC", "PCM", "LPCM", "OPUS", "TRUEHD", "ATMOS",
            "BIT", "FPS", "KBPS", "MBPS", "UTF", "ISO", "WIN", "SHA", "MD",
            // Sources & resolutions
            "BD", "BDRIP", "BRRIP", "BLURAY", "DVD", "DVDRIP", "WEB", "WEBDL", "WEBRIP", "HDTV", "UHD", "FHD", "HD", "SD",
            "REMUX", "CAM", "TS", "TC", "RAW", "SUB", "DUB",
            // Uncensored studio tags that precede date-style codes (date code is extracted instead)
            "1PON", "1PONDO", "CARIB", "CARIBBEAN", "CARIBBEANCOM", "10MUSUME", "PACOPACOMAMA", "PACO",
            // Common English words that appear before years or sequel numbers
            "THE", "AND", "FOR", "WITH", "FROM", "INTO", "OVER", "UNDER", "AFTER", "BEFORE",
            "MAN", "MEN", "WAR", "WARS", "DAY", "DAYS", "YEAR", "YEARS", "AGE", "END", "TOP", "NEW", "OLD", "BAD", "BIG",
            "RED", "BLUE", "DARK", "DEAD", "FAST", "LAST", "LOST", "LOVE", "IRON", "KING", "LION", "BEAR", "BOYS",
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
        /// Extracts the primary media code from a full media path: inspects the
        /// filename first, and if none is found (e.g. "ABW-108-UC/1.mp4"), falls
        /// back to the immediate parent directory name.
        /// </summary>
        public static string? ExtractFromPath(string? mediaPath, bool allowParentFolderFallback = true)
        {
            var codes = ExtractCodesFromPath(mediaPath, allowParentFolderFallback);
            return codes.Count > 0 ? codes[0] : null;
        }

        /// <summary>
        /// Extracts all verified media codes from a media path: checks the video
        /// filename AND (when <paramref name="allowParentFolderFallback"/> is true)
        /// the parent folder (or grandparent folder if the parent is a disc folder).
        /// When a filename carries a typo (e.g. "CWPDB-138_4.mkv") inside a cleanly
        /// named parent folder ("[CWPBD-138] Catwalk Poison 138"), both codes are
        /// returned in priority order so search and ranking can match either.
        /// </summary>
        public static IReadOnlyList<string> ExtractCodesFromPath(string? mediaPath, bool allowParentFolderFallback = true)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return Array.Empty<string>();
            }

            var results = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCode(string? code)
            {
                if (string.IsNullOrWhiteSpace(code))
                {
                    return;
                }

                var key = CanonicalComparisonKey(code) ?? code;
                if (seenKeys.Add(key))
                {
                    results.Add(code);
                }
            }

            AddCode(Extract(mediaPath));

            if (!allowParentFolderFallback)
            {
                return results;
            }

            try
            {
                var dir = Path.GetDirectoryName(mediaPath.Trim());
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    var folderName = Path.GetFileName(dir.TrimEnd('/', '\\'));
                    if (!string.IsNullOrWhiteSpace(folderName))
                    {
                        if (DiscOrSeasonSubfolder.IsMatch(folderName.Trim()))
                        {
                            var grandDir = Path.GetDirectoryName(dir.TrimEnd('/', '\\'));
                            var grandName = string.IsNullOrWhiteSpace(grandDir) ? null : Path.GetFileName(grandDir.TrimEnd('/', '\\'));
                            AddCode(Extract(grandName));
                        }
                        else
                        {
                            AddCode(Extract(folderName));
                        }
                    }
                }
            }
            catch (ArgumentException)
            {
                // Ignore malformed paths.
            }

            return results;
        }

        /// <summary>
        /// Resolves trusted media codes for a subtitle search request. Prefers codes
        /// present in the actual file/folder path and avoids trusting hallucinated
        /// scraper codes in <paramref name="metadataName"/> when the local filename
        /// is already a descriptive non-coded title (such as Western scenes).
        /// </summary>
        public static IReadOnlyList<string> ExtractTrustedCodes(
            string? mediaPath,
            string? metadataName,
            bool allowParentFolderFallback = true)
        {
            var pathCodes = ExtractCodesFromPath(mediaPath, allowParentFolderFallback);
            if (pathCodes.Count > 0)
            {
                return pathCodes;
            }

            var metaCode = Extract(metadataName);
            if (string.IsNullOrWhiteSpace(metaCode))
            {
                return Array.Empty<string>();
            }

            // Accept metadataName's code only when there is no local path or the local
            // filename is opaque/generic (e.g. "1.mp4", "video.mp4", hash name).
            if (string.IsNullOrWhiteSpace(mediaPath) || IsGenericOrOpaqueFileStem(mediaPath))
            {
                return new[] { metaCode };
            }

            return Array.Empty<string>();
        }

        internal static bool IsGenericOrOpaqueFileStem(string? mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return true;
            }

            var stem = CleanNoisePrefixes(mediaPath).Trim();
            if (stem.Length <= 3 || GenericOpaqueStem.IsMatch(stem))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Strips leading site/ad prefixes (e.g. "hhd800.com@", "[Thz.la]", "[FHD]"),
        /// trailing domain watermarks (e.g. "-nyap2p.com"), and known media file extensions.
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
                text = LeadingQualityBracket.Replace(text, string.Empty).Trim();
                text = LeadingDomainPrefix.Replace(text, string.Empty).Trim();
                text = TrailingDomainSuffix.Replace(text, string.Empty).Trim();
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

            // 3. Series S-number codes (e.g. MKBD-S94, CWPBD-S12).
            foreach (Match seriesMatch in SeriesSubPrefixCode.Matches(text))
            {
                var prefix = seriesMatch.Groups["prefix"].Value.ToUpperInvariant();
                if (ExcludedPrefixes.Contains(prefix))
                {
                    continue;
                }

                var snum = seriesMatch.Groups["snum"].Value.ToUpperInvariant();
                var normalized = $"{prefix}-{snum}";
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            // 4. Explicit hyphen/underscore pure-letter codes (ABP-984, ABW-108-UC, LAFBD-56, HEYZO-1234).
            AddPatternMatches(LetterHyphenCode, text, results, seen);

            // 5. Explicit hyphen/underscore alphanumeric-prefix codes (300MIUM-123, 259LUXU-1234, T28-123, CW3D2BD-04).
            AddPatternMatches(AlphaNumHyphenCode, text, results, seen);

            // 6. Compact/space-separated pure-letter codes (abw108, abw108uc, ssis088, ABP 984).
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

        /// <summary>
        /// Returns true if <paramref name="candidateText"/> matches any of the
        /// verified media codes in <paramref name="expectedCodes"/>.
        /// </summary>
        public static bool ContainsAnyMatchingCode(IReadOnlyList<string>? expectedCodes, string? candidateText)
        {
            if (expectedCodes is null || expectedCodes.Count == 0 || string.IsNullOrWhiteSpace(candidateText))
            {
                return false;
            }

            foreach (var code in expectedCodes)
            {
                if (ContainsMatchingCode(code, candidateText))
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

        internal static string? CanonicalComparisonKey(string code)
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
            var suffix = trimmed.Substring(dash + 1);
            if (suffix.Length >= 2 && suffix[0] == 'S' && char.IsDigit(suffix[1]))
            {
                var sDigits = suffix.Substring(1).TrimStart('0');
                return $"{prefix}-S{(sDigits.Length == 0 ? "0" : sDigits)}";
            }

            var num = suffix.TrimStart('0');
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

                if (looksLikeYear || ResolutionNumbers.Contains(number))
                {
                    return false;
                }

                // Studio codes like CW3D2BD-04 or SM3D2DBD-17 start and end with letters and use 2+ digits;
                // numeric-leading prefixes like 300MIUM-123 or short T28-123 require 3+ digits.
                if (numStr.Length == 2)
                {
                    return prefix.Length >= 4 && char.IsLetter(prefix[0]) && char.IsLetter(prefix[^1]);
                }

                return numStr.Length >= 3;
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

            // Explicit hyphen/underscore form (e.g. ABP-984, SSIS-088, LAFBD-56, HEYZO-1234):
            if (ResolutionNumbers.Contains(number))
            {
                return false;
            }

            if (looksLikeYear && prefix.Length >= 4)
            {
                return false;
            }

            // 2-digit numbers require at least a 3-letter studio prefix (e.g. LAFBD-56, RHJ-56, XV-151 uses 3 digits).
            if (numStr.Length == 2)
            {
                return prefix.Length >= 3;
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
