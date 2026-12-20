using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Builds an ordered, deduplicated list of search queries for subtitle providers.
    ///
    /// Priority order:
    /// 1. Verified catalog/JAV/FC2 media codes from filename AND parent folder
    ///    (e.g. "ABP-984", corrected parent-folder code "CWPBD-138", "FC2-PPV-4889513",
    ///    plus the bare FC2 numeric ID "4889513" as a secondary FC2 fallback).
    /// 2. Descriptive parent/grandparent folder title when the media folder is
    ///    cleanly named (e.g. "[CWPBD-138] Catwalk Poison 138 ~ Nasty Sex (2015.11.07)",
    ///    "FC2-PPV-2526023 Aya Sazanami Act 3 of the turbulence 1920x1080",
    ///    "The Godfather Part II (1974)", or JAV_output/<title>/<code/>).
    /// 3. Latin/English title extracted from the video filename when Jellyfin's
    ///    metadata title is non-Latin.
    /// 4. Jellyfin metadata title (Series SxxExx for episodes, Name + Year for movies).
    /// 5. Clean title without year as a last-resort movie fallback.
    /// </summary>
    internal static class SearchQueryBuilder
    {
        private static readonly HashSet<string> GenericBucketFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            "av", "fc2", "wuma", "usa", "jingdian", "tmovie", "tmoive", "tyvideo",
            "media", "video", "videos", "movie", "movies", "film", "films", "tv", "tvshows", "shows", "series",
            "downloads", "download", "complete", "completed", "incoming", "temp", "tmp", "backup", "cloud_sync",
            "jav_output", "av_data_capture", "output", "failed", "unclassified", "recycle", "@recycle", "#recycle",
            "外语电影", "华语电影", "动画电影", "动漫", "日番", "欧美剧", "日韩剧", "国产剧", "电视剧", "电影",
            "纪录片", "综艺", "其他", "儿童", "未分类", "fc2系列", "无码", "無碼", "有码", "有碼", "字幕",
        };

        private static readonly Regex PackOrStructuralFolderPattern = new(
            @"(?:合集|全集|作品集|精选集|精選集|\bmegapack\b|\bpack\b|\bcollection\b|\bcomplete\s+series\b|\bdiscography\b|^season\s*\d+$|^s\d{1,2}$|^specials$|^cd\s*\d+$|^disc\s*\d+$|^disk\s*\d+$|^dvd\s*\d+$|^part\s*\d+$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ParenthesizedDateOrTech = new(
            @"[\(\[【]\s*(?:(?:19|20)\d{2}[.\-/]\d{1,2}[.\-/]\d{1,2}|(?:19|20)\d{2}|uncensored|decensored|leaked|leak|fhd|uhd|hd|4k|1080p|720p|2160p|bd|blu-?ray|dvd|english\s*sub|chs|cht|中字|無碼|无码)[^\)】\]]*[\)\]】]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex DimensionResolution = new(
            @"\b\d{3,4}x\d{3,4}\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex JavChapterJunkStem = new(
            @"_\d+[-_][a-z0-9._-]+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static IReadOnlyList<string> Create(
            string? name,
            string? mediaPath,
            string? seriesName,
            int? season,
            int? episode,
            int? year,
            bool allowParentFolderCodeFallback = true)
        {
            var queries = new List<string>();
            var cleanedFileStem = MediaCodeExtractor.CleanNoisePrefixes(mediaPath);
            var fileMeta = ReleaseMetadataParser.Parse(mediaPath);
            var trimmedName = string.IsNullOrWhiteSpace(name)
                ? null
                : ReleaseMetadataParser.StripTrailingVariantSuffixes(MediaCodeExtractor.CleanNoisePrefixes(name));
            var trimmedSeries = string.IsNullOrWhiteSpace(seriesName) ? null : seriesName.Trim();

            // 1. Trusted media codes (filename -> parent/grandparent folder -> opaque-file metadata fallback).
            var trustedCodes = MediaCodeExtractor.ExtractTrustedCodes(mediaPath, name, allowParentFolderCodeFallback);
            foreach (var mediaCode in trustedCodes)
            {
                AddQuery(queries, mediaCode);

                // For FC2, some subtitle uploads omit "PPV" or use spaces; searching
                // by the 5-8 digit numeric ID is a clean secondary fallback.
                var fc2Digits = MediaCodeExtractor.ExtractFc2Digits(mediaCode);
                if (!string.IsNullOrWhiteSpace(fc2Digits))
                {
                    AddQuery(queries, fc2Digits);
                }
            }

            // Inspect parent / grandparent folder for clean descriptive titles and year fallback.
            var folderContext = allowParentFolderCodeFallback
                ? ExtractFolderSearchContext(mediaPath, trustedCodes)
                : FolderSearchContext.Empty;

            var effectiveSeason = season ?? fileMeta.Season;
            var effectiveEpisode = episode ?? fileMeta.Episode;
            var effectiveYear = year ?? fileMeta.Year ?? folderContext.Year;
            var fileTitle = NormalizeFileCandidateTitle(fileMeta.CleanTitle, cleanedFileStem, trustedCodes);

            // 2. TV Episodes
            if (effectiveSeason.HasValue && effectiveEpisode.HasValue)
            {
                var epTag = string.Format(
                    CultureInfo.InvariantCulture,
                    "S{0:D2}E{1:D2}",
                    effectiveSeason.Value,
                    effectiveEpisode.Value);

                var bestFolderSeries = folderContext.PrimaryTitle;
                var preferFolderFirst = ShouldPreferLatinOverCjk(trimmedSeries, bestFolderSeries)
                                        && string.IsNullOrWhiteSpace(fileTitle);
                var preferFileTitleFirst = ShouldPreferLatinOverCjk(trimmedSeries, fileTitle);

                if (preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, $"{fileTitle} {epTag}");
                }
                else if (preferFolderFirst && !string.IsNullOrWhiteSpace(bestFolderSeries))
                {
                    AddQuery(queries, $"{bestFolderSeries} {epTag}");
                }

                if (!string.IsNullOrWhiteSpace(trimmedSeries))
                {
                    AddQuery(queries, $"{trimmedSeries} {epTag}");
                }

                if (!preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, $"{fileTitle} {epTag}");
                }

                if (!string.IsNullOrWhiteSpace(bestFolderSeries))
                {
                    AddQuery(queries, $"{bestFolderSeries} {epTag}");
                }
            }
            else
            {
                // 3. Movies / AV / standalone videos
                var folderTitle = folderContext.PrimaryTitle;

                // Prefer a well-named parent folder title ahead of a noisy/code-only filename
                // or when the parent folder carries an English title while metadata/filename is CJK.
                var folderBeatsFile = !string.IsNullOrWhiteSpace(folderTitle)
                                      && (string.IsNullOrWhiteSpace(fileTitle)
                                          || folderContext.IsHighConfidenceMovieFolder
                                          || ShouldPreferLatinOverCjk(trimmedName ?? fileTitle, folderTitle));

                if (folderBeatsFile && !string.IsNullOrWhiteSpace(folderTitle))
                {
                    AddMovieTitleQuery(queries, folderTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                }

                var preferFileTitleFirst = ShouldPreferLatinOverCjk(trimmedName, fileTitle);

                if (preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddMovieTitleQuery(queries, fileTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                }

                // Only use Jellyfin's scraped metadata title when it is not polluted by a
                // conflicting bogus media code (e.g. MetaTube scraping "MDBM-2503" onto a Western scene).
                if (!string.IsNullOrWhiteSpace(trimmedName) && !HasUntrustedCodeInMetadata(trimmedName, trustedCodes))
                {
                    var cleanMetaTitle = StripLeadingMediaCodes(trimmedName, trustedCodes);
                    if (!string.IsNullOrWhiteSpace(cleanMetaTitle))
                    {
                        AddMovieTitleQuery(queries, cleanMetaTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                    }
                }

                if (!preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddMovieTitleQuery(queries, fileTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                }

                if (!folderBeatsFile && !string.IsNullOrWhiteSpace(folderTitle))
                {
                    AddMovieTitleQuery(queries, folderTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                }

                foreach (var extraFolderTitle in folderContext.SecondaryTitles)
                {
                    AddMovieTitleQuery(queries, extraFolderTitle, effectiveYear, hasCodes: trustedCodes.Count > 0);
                }

                var bareFallback = folderBeatsFile
                    ? (folderTitle ?? fileTitle ?? trimmedName)
                    : (preferFileTitleFirst ? (fileTitle ?? trimmedName) : (trimmedName ?? fileTitle));
                if (effectiveYear.HasValue && !string.IsNullOrWhiteSpace(bareFallback) && trustedCodes.Count == 0)
                {
                    AddQuery(queries, bareFallback);
                }
            }

            if (queries.Count == 0 && !string.IsNullOrWhiteSpace(cleanedFileStem))
            {
                AddQuery(queries, ReleaseMetadataParser.StripTrailingVariantSuffixes(cleanedFileStem));
            }

            return queries.Take(5).ToList();
        }

        /// <summary>
        /// Extracts clean descriptive title(s) from the media file's parent or
        /// grandparent directory when the folder is well-named rather than a
        /// generic library bucket, actress folder, or multi-movie collection pack.
        /// </summary>
        internal static FolderSearchContext ExtractFolderSearchContext(
            string? mediaPath,
            IReadOnlyList<string>? knownCodes = null)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return FolderSearchContext.Empty;
            }

            var codes = knownCodes ?? MediaCodeExtractor.ExtractCodesFromPath(mediaPath, allowParentFolderFallback: true);
            var fileStemIsWeak = IsWeakOrCodeOnlyFileStem(mediaPath, codes);

            var candidateFolders = GetCandidateAncestorFolderNames(mediaPath);
            if (candidateFolders.Count == 0)
            {
                return FolderSearchContext.Empty;
            }

            var accepted = new List<string>();
            int? detectedYear = null;
            var highConfidence = false;

            foreach (var (folderName, depth) in candidateFolders)
            {
                if (IsIgnoredFolder(folderName))
                {
                    // Once we hit a library root / bucket like "av", "wuma", "JAV_output", stop climbing.
                    break;
                }

                var folderCodes = MediaCodeExtractor.ExtractAll(folderName);
                var folderMeta = ReleaseMetadataParser.Parse(folderName);
                if (!detectedYear.HasValue && folderMeta.Year.HasValue)
                {
                    detectedYear = folderMeta.Year;
                }

                var cleanedTitle = CleanDescriptiveFolderTitle(folderName, codes, folderCodes, folderMeta.Year);
                if (string.IsNullOrWhiteSpace(cleanedTitle))
                {
                    // Bare code folder (e.g. "300MAAN-639" inside "あやか20歳.../300MAAN-639/300MAAN-639-C.mp4"):
                    // keep climbing one more level to see if the grandparent is a descriptive movie title folder.
                    continue;
                }

                var folderHasCodeOrYear = folderCodes.Count > 0 || folderMeta.Year.HasValue;
                if (!IsDescriptiveMovieFolderTitle(cleanedTitle, folderHasCodeOrYear, fileStemIsWeak, depth))
                {
                    continue;
                }

                if (!accepted.Contains(cleanedTitle, StringComparer.OrdinalIgnoreCase))
                {
                    accepted.Add(cleanedTitle);
                    if (accepted.Count == 1 && folderHasCodeOrYear)
                    {
                        highConfidence = true;
                    }
                }
            }

            if (accepted.Count == 0)
            {
                return new FolderSearchContext(null, Array.Empty<string>(), detectedYear, false);
            }

            return new FolderSearchContext(
                accepted[0],
                accepted.Skip(1).ToList(),
                detectedYear,
                highConfidence);
        }

        private static List<(string Name, int Depth)> GetCandidateAncestorFolderNames(string mediaPath)
        {
            var result = new List<(string Name, int Depth)>();
            try
            {
                var current = Path.GetDirectoryName(mediaPath.Trim());
                var depth = 1;
                while (!string.IsNullOrWhiteSpace(current) && depth <= 2)
                {
                    var trimmed = current.TrimEnd('/', '\\');
                    var folderName = Path.GetFileName(trimmed);
                    if (string.IsNullOrWhiteSpace(folderName))
                    {
                        break;
                    }

                    // If immediate parent is a structural folder ("Season 1", "CD1"), skip it without counting against depth.
                    if (Regex.IsMatch(folderName.Trim(), @"^(?:season\s*\d+|s\d{1,2}|specials|cd\s*\d+|disc\s*\d+|disk\s*\d+|part\s*\d+)$", RegexOptions.IgnoreCase))
                    {
                        current = Path.GetDirectoryName(trimmed);
                        continue;
                    }

                    result.Add((folderName.Trim(), depth));
                    current = Path.GetDirectoryName(trimmed);
                    depth++;
                }
            }
            catch (ArgumentException)
            {
                // Ignore malformed paths.
            }

            return result;
        }

        private static bool IsIgnoredFolder(string folderName)
        {
            var trimmed = folderName.Trim();
            if (trimmed.Length <= 1 || GenericBucketFolders.Contains(trimmed))
            {
                return true;
            }

            return PackOrStructuralFolderPattern.IsMatch(trimmed);
        }

        private static string CleanDescriptiveFolderTitle(
            string folderName,
            IReadOnlyList<string> pathCodes,
            IReadOnlyList<string> folderCodes,
            int? year)
        {
            var working = MediaCodeExtractor.CleanNoisePrefixes(folderName);
            working = ParenthesizedDateOrTech.Replace(working, " ");
            working = DimensionResolution.Replace(working, " ");

            // Remove bracketed catalog codes like "[CWPBD-138]" or leading/inline catalog codes
            // so the remaining string reflects the actual human title.
            var allCodes = new List<string>(pathCodes.Count + folderCodes.Count);
            allCodes.AddRange(pathCodes);
            allCodes.AddRange(folderCodes);
            working = StripMediaCodesFromTitle(working, allCodes);

            var meta = ReleaseMetadataParser.Parse(working);
            var clean = !string.IsNullOrWhiteSpace(meta.CleanTitle) ? meta.CleanTitle : working;
            if (year.HasValue)
            {
                var yStr = year.Value.ToString(CultureInfo.InvariantCulture);
                clean = Regex.Replace(clean, $@"(?<!\d){Regex.Escape(yStr)}(?!\d)", " ").Trim();
            }

            clean = ReleaseMetadataParser.StripTrailingVariantSuffixes(clean);
            var sb = new StringBuilder(clean.Length);
            foreach (var ch in clean)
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

        private static bool IsDescriptiveMovieFolderTitle(
            string cleanedTitle,
            bool folderHasCodeOrYear,
            bool fileStemIsWeak,
            int depth)
        {
            if (string.IsNullOrWhiteSpace(cleanedTitle))
            {
                return false;
            }

            // Reject strings that are still just a media code or pure digits.
            if (MediaCodeExtractor.Extract(cleanedTitle) is not null
                && StripMediaCodesFromTitle(cleanedTitle, MediaCodeExtractor.ExtractAll(cleanedTitle)).Trim().Length < 3)
            {
                return false;
            }

            var cjkCount = CountCjkChars(cleanedTitle);
            var words = cleanedTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var latinWordCount = words.Count(w => w.Any(ch => (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')));

            // Folders that carry their own catalog code or release year (e.g.
            // "[CWPBD-138] Catwalk Poison 138 ~ Nasty Sex (2015.11.07)",
            // "The Godfather Part II (1974)", "消失的爱人 (2014)") are genuine
            // single-title folders even with short titles.
            if (folderHasCodeOrYear)
            {
                return cjkCount >= 2 || latinWordCount >= 2 || (words.Length >= 2 && cleanedTitle.Length >= 5);
            }

            // Grandparent folders without a code/year (e.g. JAV_output/<title>/300MAAN-639/ vs JAV_output/三原ほのか/RBD-712/)
            // must look like a real sentence/title rather than a short actress name ("三原ほのか", "Eva Elfie").
            if (depth >= 2)
            {
                return cjkCount >= 8 || latinWordCount >= 4;
            }

            // Immediate parent folder without code/year:
            // If the filename itself is weak/opaque ("1.mp4"), accept >= 5 CJK chars or >= 3 Latin words;
            // if the filename already has its own rich title ("Eva Elfie/Lady Jay in sexy body paint.mp4"),
            // require >= 8 CJK chars or >= 4 Latin words so short actress folders ("Eva Elfie") aren't treated as movie titles.
            return fileStemIsWeak
                ? (cjkCount >= 5 || latinWordCount >= 3)
                : (cjkCount >= 8 || latinWordCount >= 4);
        }

        private static bool IsWeakOrCodeOnlyFileStem(string? mediaPath, IReadOnlyList<string> codes)
        {
            if (string.IsNullOrWhiteSpace(mediaPath) || MediaCodeExtractor.IsGenericOrOpaqueFileStem(mediaPath))
            {
                return true;
            }

            var stem = MediaCodeExtractor.CleanNoisePrefixes(mediaPath);
            if (JavChapterJunkStem.IsMatch(stem))
            {
                return true;
            }

            var stripped = StripMediaCodesFromTitle(stem, codes);
            stripped = ReleaseMetadataParser.StripTrailingVariantSuffixes(stripped);
            var alnumCount = stripped.Count(char.IsLetterOrDigit);
            return alnumCount <= 3;
        }

        private static string? NormalizeFileCandidateTitle(
            string? parsedCleanTitle,
            string? cleanedFileStem,
            IReadOnlyList<string> trustedCodes)
        {
            if (string.IsNullOrWhiteSpace(parsedCleanTitle))
            {
                return null;
            }

            // Drop JAV chapter suffixes like "CWPDB-138_4-fm.sex" -> "_4-fm.sex" is chapter metadata, not a movie title.
            if (!string.IsNullOrWhiteSpace(cleanedFileStem)
                && trustedCodes.Count > 0
                && JavChapterJunkStem.IsMatch(cleanedFileStem))
            {
                return null;
            }

            var withoutCodes = StripMediaCodesFromTitle(parsedCleanTitle, trustedCodes);
            withoutCodes = ReleaseMetadataParser.StripTrailingVariantSuffixes(withoutCodes).Trim();
            if (withoutCodes.Count(char.IsLetterOrDigit) < 2)
            {
                // Pure-code filename (e.g. "489155.com@ABW-108-UC.mp4") already has its code query;
                // don't emit a duplicate degraded "ABW 108" title query.
                return null;
            }

            return trustedCodes.Count > 0 ? withoutCodes : parsedCleanTitle.Trim();
        }

        private static void AddMovieTitleQuery(
            List<string> queries,
            string title,
            int? year,
            bool hasCodes)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            // For JAV/FC2 coded items, appending year ("2022") to Japanese/Chinese titles
            // usually hurts Xunlei/SubtitleCat recall, whereas standard movies benefit from "Title Year".
            if (year.HasValue && !hasCodes)
            {
                AddQuery(queries, $"{title} {year.Value}");
            }
            else
            {
                AddQuery(queries, title);
            }
        }

        private static bool HasUntrustedCodeInMetadata(string metadataTitle, IReadOnlyList<string> trustedCodes)
        {
            var metaCodes = MediaCodeExtractor.ExtractAll(metadataTitle);
            if (metaCodes.Count == 0)
            {
                return false;
            }

            if (trustedCodes.Count == 0)
            {
                return true;
            }

            return !metaCodes.Any(mc => MediaCodeExtractor.ContainsAnyMatchingCode(trustedCodes, mc));
        }

        private static string StripLeadingMediaCodes(string text, IReadOnlyList<string> codes)
        {
            if (codes.Count == 0)
            {
                return text.Trim();
            }

            var stripped = StripMediaCodesFromTitle(text, codes).Trim();
            return string.IsNullOrWhiteSpace(stripped) ? string.Empty : stripped;
        }

        private static string StripMediaCodesFromTitle(string text, IReadOnlyList<string> codes)
        {
            if (string.IsNullOrWhiteSpace(text) || codes.Count == 0)
            {
                return text;
            }

            var working = text;
            foreach (var code in codes)
            {
                if (string.IsNullOrWhiteSpace(code))
                {
                    continue;
                }

                if (code.StartsWith("FC2-PPV-", StringComparison.OrdinalIgnoreCase))
                {
                    var digits = code.Substring("FC2-PPV-".Length);
                    working = Regex.Replace(
                        working,
                        $@"[\[\(【]?\s*FC2(?:[-_\s]?PPV)?[-_\s]?0*{Regex.Escape(digits)}(?:[-_]?[A-Z]{{1,3}})?\s*[\]\)】]?",
                        " ",
                        RegexOptions.IgnoreCase);
                    continue;
                }

                var dash = code.LastIndexOf('-');
                if (dash > 0 && dash < code.Length - 1)
                {
                    var prefix = code.Substring(0, dash);
                    var suffix = code.Substring(dash + 1);
                    working = Regex.Replace(
                        working,
                        $@"[\[\(【]?\s*(?<![A-Z0-9]){Regex.Escape(prefix)}[-_\s]?0*{Regex.Escape(suffix)}(?:[-_]?(?:UC|CH|CHS|CHT|U|C|LTX|HD|FHD|4K))?(?![A-Z0-9])\s*[\]\)】]?",
                        " ",
                        RegexOptions.IgnoreCase);
                }
            }

            return Regex.Replace(working, @"\s+", " ").Trim();
        }

        private static int CountCjkChars(string text)
        {
            var count = 0;
            foreach (var ch in text)
            {
                if ((ch >= '\u4E00' && ch <= '\u9FFF')
                    || (ch >= '\u3400' && ch <= '\u4DBF')
                    || (ch >= '\u3040' && ch <= '\u30FF')
                    || (ch >= '\uAC00' && ch <= '\uD7AF'))
                {
                    count++;
                }
            }

            return count;
        }

        private static bool ShouldPreferLatinOverCjk(string? referenceTitle, string? candidateLatinTitle)
        {
            if (string.IsNullOrWhiteSpace(candidateLatinTitle))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(referenceTitle))
            {
                return true;
            }

            return ReleaseMetadataParser.ContainsCjk(referenceTitle)
                   && !ReleaseMetadataParser.ContainsLatinLetters(referenceTitle)
                   && ReleaseMetadataParser.ContainsLatinLetters(candidateLatinTitle);
        }

        private static void AddQuery(List<string> queries, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            var trimmed = candidate.Trim();
            if (!queries.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                queries.Add(trimmed);
            }
        }
    }

    internal sealed record FolderSearchContext(
        string? PrimaryTitle,
        IReadOnlyList<string> SecondaryTitles,
        int? Year,
        bool IsHighConfidenceMovieFolder)
    {
        public static readonly FolderSearchContext Empty = new(null, Array.Empty<string>(), null, false);
    }
}
