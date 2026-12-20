using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Providers;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Search context passed to <see cref="SubtitleRanker"/> so accuracy gates
    /// and quality scoring can evaluate each candidate against the full request.
    /// </summary>
    internal sealed class SubtitleRankingContext
    {
        public required string Query { get; init; }

        public bool IsCodeQuery { get; init; }

        public string? MediaCode { get; init; }

        public IReadOnlyList<string>? AllowedMediaCodes { get; init; }

        public int? Season { get; init; }

        public int? Episode { get; init; }

        public int? Year { get; init; }

        public string? RequestedLanguage { get; init; }

        public string? RequestedTwoLetter { get; init; }

        public ReleaseMetadata? LocalMedia { get; init; }
    }

    /// <summary>
    /// Filters and ranks subtitlecat.com search rows by accuracy first (exact media
    /// code, exact season/episode, word-level title match, release year) and quality
    /// second (original vs machine translation, release/source sync, user rating,
    /// file size, download count).
    /// </summary>
    internal static class SubtitleRanker
    {
        private static readonly Regex YearPattern = new(
            @"(?<!\d)(18\d{2}|19\d{2}|20\d{2})(?!\d)",
            RegexOptions.Compiled);

        private static readonly Regex DoubleTranslatedPrefix = new(
            @"^translate[a-z]{2,5}_{2,}",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SeasonEpisodeToken = new(
            @"^s\d{1,2}e\d{1,3}$|^\d{1,2}x\d{1,3}$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "a", "an", "of", "in", "on", "at", "to", "for", "and", "or", "is", "it", "by", "as", "be", "my",
        };

        public static IReadOnlyList<TitleSearchResult> Rank(
            IReadOnlyList<TitleSearchResult> candidates,
            SubtitleRankingContext context,
            PluginConfiguration config)
        {
            var normalizedQuery = Normalize(context.Query);
            var queryTokens = DistinctiveTokens(normalizedQuery, context.Year);
            var isEpisodeSearch = context.Season.HasValue && context.Episode.HasValue;
            var scored = new List<(TitleSearchResult Result, int Score)>(candidates.Count);

            var allowedCodes = context.AllowedMediaCodes is { Count: > 0 }
                ? context.AllowedMediaCodes
                : (!string.IsNullOrWhiteSpace(context.MediaCode) ? new[] { context.MediaCode! } : Array.Empty<string>());
            var hasAllowedCodes = allowedCodes.Count > 0;

            foreach (var candidate in candidates)
            {
                if (config.ExcludeBadlyRated && candidate.IsRatedBad)
                {
                    continue;
                }

                var normalizedTitle = Normalize(candidate.Title);
                var titleWords = new HashSet<string>(
                    normalizedTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.Ordinal);
                var candidateMeta = ReleaseMetadataParser.Parse(candidate.Title);

                var codeMatch = hasAllowedCodes
                    && MediaCodeExtractor.ContainsAnyMatchingCode(allowedCodes, candidate.Title);

                // Gate 1: Strict media-code gate.
                // When searching by a verified media code (e.g. ABP-984 or parent-folder CWPBD-138),
                // never accept a different catalog code (e.g. ABP-123) or an unrelated title.
                if (context.IsCodeQuery && hasAllowedCodes && !codeMatch)
                {
                    continue;
                }

                // If the local item has verified media code(s) and the candidate explicitly carries
                // a *different* media code, reject it even on title fallback queries.
                if (hasAllowedCodes && !codeMatch)
                {
                    var candidateCodes = MediaCodeExtractor.ExtractAll(candidate.Title);
                    if (candidateCodes.Count > 0)
                    {
                        continue;
                    }

                    // For coded AV items, only allow codeless fallback titles when a descriptive
                    // multi-word folder/movie title matches >= 80% (at least 3 tokens).
                    var fallbackMatches = CountTokenMatches(queryTokens, titleWords, normalizedTitle);
                    if (queryTokens.Count < 3 || fallbackMatches < Math.Max(3, (int)Math.Ceiling(queryTokens.Count * 0.8)))
                    {
                        continue;
                    }
                }

                // Gate 2: Strict TV season/episode gate.
                // Never download S01E02 or S02E01 when searching for S01E01.
                var episodeExactMatch = false;
                if (isEpisodeSearch)
                {
                    if (candidateMeta.HasSeasonEpisode)
                    {
                        if (candidateMeta.Season != context.Season || candidateMeta.Episode != context.Episode)
                        {
                            continue;
                        }

                        episodeExactMatch = true;
                    }
                    else if (candidateMeta.Episode.HasValue && candidateMeta.Episode != context.Episode)
                    {
                        continue;
                    }
                }
                else if (config.RequireTitleTokenMatch && !codeMatch && candidateMeta.HasSeasonEpisode)
                {
                    // Searching for a movie, not a TV episode (e.g. "Fargo 1996" vs "Fargo S01E01").
                    continue;
                }

                // Gate 3: Word-level title relevance & coverage gate.
                var tokenMatches = CountTokenMatches(queryTokens, titleWords, normalizedTitle);
                if (config.RequireTitleTokenMatch && !codeMatch && queryTokens.Count > 0)
                {
                    var minRequired = MinimumRequiredTokenMatches(queryTokens.Count, isEpisodeSearch);
                    if (tokenMatches < minRequired)
                    {
                        continue;
                    }
                }

                var score = 0;

                if (codeMatch)
                {
                    score += 10000;
                }

                if (isEpisodeSearch)
                {
                    score += episodeExactMatch ? 6000 : -2500;
                }

                // Title word coverage & phrase containment.
                if (queryTokens.Count > 0)
                {
                    score += (int)Math.Round(600.0 * tokenMatches / queryTokens.Count);
                    if (tokenMatches == queryTokens.Count)
                    {
                        score += 250;
                    }
                }

                if (!string.IsNullOrEmpty(normalizedQuery)
                    && ContainsWholePhrase(normalizedTitle, normalizedQuery))
                {
                    score += 400;
                }

                // Year alignment (only meaningful for movies or when year is known).
                if (context.Year.HasValue && !isEpisodeSearch)
                {
                    var candidateYears = ExtractYears(normalizedTitle);
                    if (candidateYears.Count > 0)
                    {
                        if (candidateYears.Contains(context.Year.Value))
                        {
                            score += 250;
                        }
                        else
                        {
                            // Different release year (remake / wrong film).
                            score -= 1200;
                        }
                    }
                }

                // Original vs. machine translation.
                if (config.PreferRequestedLanguageAsSource
                    && (!string.IsNullOrWhiteSpace(context.RequestedLanguage) || !string.IsNullOrWhiteSpace(context.RequestedTwoLetter))
                    && !string.IsNullOrWhiteSpace(candidate.SourceLanguage))
                {
                    if (LanguageMap.EnglishNameMatches(candidate.SourceLanguage, context.RequestedLanguage, context.RequestedTwoLetter))
                    {
                        score += 3000;
                    }
                    else
                    {
                        score -= 1500;

                        // When falling back to machine translation, translations from
                        // English tend to be cleaner than double-hop obscure pivots.
                        if (string.Equals(LanguageMap.ToThreeLetterFromEnglishName(candidate.SourceLanguage), "eng", StringComparison.OrdinalIgnoreCase))
                        {
                            score += 150;
                        }
                    }
                }

                // Penalize obvious double-translated uploads like "translatehi____...".
                if (DoubleTranslatedPrefix.IsMatch(candidate.Title))
                {
                    score -= 500;
                }

                // Release / timing sync bonus (BluRay vs WEB-DL, release group, edition, resolution).
                if (context.LocalMedia is not null)
                {
                    score += ScoreReleaseSync(context.LocalMedia, candidateMeta);
                }

                // Site quality signals.
                if (candidate.IsRatedGood)
                {
                    score += 400;
                }

                if (candidate.Downloads is int downloads)
                {
                    score += Math.Min(60, (int)(Math.Log10(downloads + 1) * 25));
                }

                if (candidate.SizeBytes is long size)
                {
                    if (size < 4 * 1024)
                    {
                        // Tiny files are almost always broken stubs or trailer subs.
                        score -= 400;
                    }
                    else if (size < 8 * 1024)
                    {
                        score -= 120;
                    }
                    else if (size <= 512 * 1024)
                    {
                        score += 20;
                    }
                }

                scored.Add((candidate, score));
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Result.IsRatedGood)
                .ThenByDescending(x => x.Result.Downloads ?? 0)
                .ThenBy(x => x.Result.Title.Length)
                .Select(x => x.Result)
                .ToList();
        }

        private static int ScoreReleaseSync(ReleaseMetadata local, ReleaseMetadata candidate)
        {
            var bonus = 0;

            if (!string.IsNullOrWhiteSpace(local.ReleaseGroup)
                && !string.IsNullOrWhiteSpace(candidate.ReleaseGroup)
                && string.Equals(local.ReleaseGroup, candidate.ReleaseGroup, StringComparison.OrdinalIgnoreCase))
            {
                bonus += 350;
            }

            if (local.Source != ReleaseSource.Unknown && candidate.Source != ReleaseSource.Unknown)
            {
                if (local.Source == candidate.Source)
                {
                    bonus += 250;
                }
                else if (candidate.Source == ReleaseSource.Cam)
                {
                    bonus -= 400;
                }
                else
                {
                    // Different source family (e.g. BluRay vs HDTV/DVDRip) often drifts in timing.
                    bonus -= 200;
                }
            }

            if (local.Editions.Count > 0 || candidate.Editions.Count > 0)
            {
                var sharedEditions = local.Editions.Count(e => candidate.Editions.Contains(e));
                if (sharedEditions > 0)
                {
                    bonus += 200;
                }
                else if (HasConflictingCut(local.Editions, candidate.Editions))
                {
                    // Extended / Director's Cut vs theatrical cut will be out of sync.
                    bonus -= 250;
                }
            }

            if (!string.IsNullOrWhiteSpace(local.Resolution)
                && string.Equals(local.Resolution, candidate.Resolution, StringComparison.OrdinalIgnoreCase))
            {
                bonus += 50;
            }

            return bonus;
        }

        private static bool HasConflictingCut(IReadOnlySet<string> local, IReadOnlySet<string> candidate)
        {
            var cuts = new[] { "extended", "directors-cut", "unrated", "theatrical" };
            var localCut = cuts.Any(c => local.Contains(c));
            var candidateCut = cuts.Any(c => candidate.Contains(c));
            return localCut != candidateCut || (localCut && candidateCut);
        }

        private static int MinimumRequiredTokenMatches(int tokenCount, bool isEpisodeSearch = false)
        {
            return tokenCount switch
            {
                <= 0 => 0,
                1 => 1,
                2 => 2,
                3 => isEpisodeSearch ? 2 : 3,
                _ => (int)Math.Ceiling(tokenCount * 0.75),
            };
        }

        private static int CountTokenMatches(
            IReadOnlyList<string> queryTokens,
            HashSet<string> titleWords,
            string normalizedTitle)
        {
            var matches = 0;
            foreach (var token in queryTokens)
            {
                if (ReleaseMetadataParser.ContainsCjk(token))
                {
                    if (normalizedTitle.Contains(token, StringComparison.Ordinal))
                    {
                        matches++;
                    }
                }
                else if (titleWords.Contains(token))
                {
                    matches++;
                }
            }

            return matches;
        }

        internal static IReadOnlyList<string> DistinctiveTokens(string normalizedQuery, int? year)
        {
            var yearToken = year?.ToString(CultureInfo.InvariantCulture);
            var rawTokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var tokens = new List<string>();
            var fallbackStopWords = new List<string>();

            foreach (var token in rawTokens)
            {
                if (string.Equals(token, yearToken, StringComparison.Ordinal)
                    || SeasonEpisodeToken.IsMatch(token))
                {
                    continue;
                }

                if (token.Length < 2 && !ReleaseMetadataParser.ContainsCjk(token))
                {
                    continue;
                }

                if (StopWords.Contains(token))
                {
                    if (!fallbackStopWords.Contains(token, StringComparer.Ordinal))
                    {
                        fallbackStopWords.Add(token);
                    }

                    continue;
                }

                if (!tokens.Contains(token, StringComparer.Ordinal))
                {
                    tokens.Add(token);
                }
            }

            // If the entire title consists of stop words (e.g. "It"), keep them.
            return tokens.Count > 0 ? tokens : fallbackStopWords;
        }

        private static bool ContainsWholePhrase(string normalizedTitle, string normalizedQuery)
        {
            if (string.IsNullOrEmpty(normalizedQuery))
            {
                return false;
            }

            if (ReleaseMetadataParser.ContainsCjk(normalizedQuery))
            {
                return normalizedTitle.Contains(normalizedQuery, StringComparison.Ordinal);
            }

            var paddedTitle = " " + normalizedTitle + " ";
            var paddedQuery = " " + normalizedQuery + " ";
            return paddedTitle.Contains(paddedQuery, StringComparison.Ordinal);
        }

        private static HashSet<int> ExtractYears(string normalizedTitle)
        {
            var years = new HashSet<int>();
            foreach (Match match in YearPattern.Matches(normalizedTitle))
            {
                if (int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    years.Add(parsed);
                }
            }

            return years;
        }

        internal static string Normalize(string value)
        {
            var sb = new StringBuilder(value.Length);
            foreach (var ch in value.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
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
