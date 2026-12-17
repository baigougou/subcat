using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Builds an ordered, deduplicated list of search queries for subtitle providers.
    ///
    /// Priority order:
    /// 1. Verified catalog/JAV/FC2 media code (e.g. "ABP-984", "FC2-PPV-4889513",
    ///    plus the bare FC2 numeric ID "4889513" as a secondary FC2 fallback).
    /// 2. Latin/English title extracted from the video filename when Jellyfin's
    ///    metadata title is non-Latin.
    /// 3. Jellyfin metadata title (Series SxxExx for episodes, Name + Year for movies).
    /// 4. Clean title without year as a last-resort movie fallback.
    /// </summary>
    internal static class SearchQueryBuilder
    {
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

            // 1. Media code (filename -> parent folder -> metadata name).
            var mediaCode = MediaCodeExtractor.ExtractFromPath(mediaPath, allowParentFolderCodeFallback)
                            ?? MediaCodeExtractor.Extract(name);
            if (!string.IsNullOrWhiteSpace(mediaCode))
            {
                AddQuery(queries, mediaCode);

                // For FC2, some subtitle uploads omit "PPV" or use spaces; searching
                // by the 5-8 digit numeric ID is a clean secondary fallback (still
                // gated by FC2 code verification in SubtitleRanker).
                var fc2Digits = MediaCodeExtractor.ExtractFc2Digits(mediaCode);
                if (!string.IsNullOrWhiteSpace(fc2Digits))
                {
                    AddQuery(queries, fc2Digits);
                }
            }

            var effectiveSeason = season ?? fileMeta.Season;
            var effectiveEpisode = episode ?? fileMeta.Episode;
            var effectiveYear = year ?? fileMeta.Year;
            var fileTitle = string.IsNullOrWhiteSpace(fileMeta.CleanTitle) ? null : fileMeta.CleanTitle;

            // 2. TV Episodes
            if (effectiveSeason.HasValue && effectiveEpisode.HasValue)
            {
                var epTag = string.Format(
                    CultureInfo.InvariantCulture,
                    "S{0:D2}E{1:D2}",
                    effectiveSeason.Value,
                    effectiveEpisode.Value);

                var preferFileTitleFirst = ShouldPreferFileTitle(trimmedSeries, fileTitle);
                if (preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, $"{fileTitle} {epTag}");
                }

                if (!string.IsNullOrWhiteSpace(trimmedSeries))
                {
                    AddQuery(queries, $"{trimmedSeries} {epTag}");
                }

                if (!preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, $"{fileTitle} {epTag}");
                }
            }
            else
            {
                // 3. Movies / standalone videos
                var preferFileTitleFirst = ShouldPreferFileTitle(trimmedName, fileTitle);

                if (preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, effectiveYear.HasValue ? $"{fileTitle} {effectiveYear.Value}" : fileTitle);
                }

                if (!string.IsNullOrWhiteSpace(trimmedName))
                {
                    AddQuery(queries, effectiveYear.HasValue ? $"{trimmedName} {effectiveYear.Value}" : trimmedName);
                }

                if (!preferFileTitleFirst && !string.IsNullOrWhiteSpace(fileTitle))
                {
                    AddQuery(queries, effectiveYear.HasValue ? $"{fileTitle} {effectiveYear.Value}" : fileTitle);
                }

                var bareFallback = preferFileTitleFirst
                    ? (fileTitle ?? trimmedName)
                    : (trimmedName ?? fileTitle);
                if (effectiveYear.HasValue && !string.IsNullOrWhiteSpace(bareFallback))
                {
                    AddQuery(queries, bareFallback);
                }
            }

            if (queries.Count == 0 && !string.IsNullOrWhiteSpace(cleanedFileStem))
            {
                AddQuery(queries, ReleaseMetadataParser.StripTrailingVariantSuffixes(cleanedFileStem));
            }

            return queries.Take(4).ToList();
        }

        private static bool ShouldPreferFileTitle(string? metadataTitle, string? fileTitle)
        {
            if (string.IsNullOrWhiteSpace(fileTitle))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(metadataTitle))
            {
                return true;
            }

            return ReleaseMetadataParser.ContainsCjk(metadataTitle)
                   && !ReleaseMetadataParser.ContainsLatinLetters(metadataTitle)
                   && ReleaseMetadataParser.ContainsLatinLetters(fileTitle);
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
}
