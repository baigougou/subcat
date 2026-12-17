using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Builds an ordered, deduplicated list of search queries for subtitlecat.com.
    ///
    /// Priority order:
    /// 1. Verified catalog/JAV media code (e.g. "ABP-984", "FC2-PPV-1234567").
    /// 2. Latin/English title extracted from the video filename when Jellyfin's
    ///    metadata title is non-Latin (subtitlecat.com primarily indexes English
    ///    release titles, so "Inception 2010" finds dozens of results where
    ///    "盗梦空间 2010" returns 0).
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
            int? year)
        {
            var queries = new List<string>();
            var fileName = string.IsNullOrWhiteSpace(mediaPath) ? null : Path.GetFileNameWithoutExtension(mediaPath);
            var fileMeta = ReleaseMetadataParser.Parse(mediaPath);
            var trimmedName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            var trimmedSeries = string.IsNullOrWhiteSpace(seriesName) ? null : seriesName.Trim();

            // 1. Media code (only genuine catalog codes; MediaCodeExtractor rejects
            //    normal titles + years and codec tags like "Avatar 2009" / "HDR10").
            var mediaCode = MediaCodeExtractor.Extract(fileName) ?? MediaCodeExtractor.Extract(trimmedName);
            if (!string.IsNullOrWhiteSpace(mediaCode))
            {
                AddQuery(queries, mediaCode);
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

                // Bare-title fallback without year in case uploads omit the year.
                var bareFallback = preferFileTitleFirst
                    ? (fileTitle ?? trimmedName)
                    : (trimmedName ?? fileTitle);
                if (effectiveYear.HasValue && !string.IsNullOrWhiteSpace(bareFallback))
                {
                    AddQuery(queries, bareFallback);
                }
            }

            if (queries.Count == 0 && !string.IsNullOrWhiteSpace(fileName))
            {
                AddQuery(queries, fileName);
            }

            // Cap query plan to avoid excessive upstream requests on unmatched items.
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

            // If metadata is CJK (e.g. "盗梦空间") while the filename carries a Latin
            // title (e.g. "Inception"), try the Latin title first on subtitlecat.com.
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
