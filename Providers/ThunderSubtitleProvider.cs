using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Util;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleCat.Providers
{
    /// <summary>
    /// Subtitle provider backed by Xunlei (Thunder) subtitle oracle API.
    /// Searches by video file CID hash first (with conflict &amp; duration verification),
    /// then falls back to cleaned media-code / parent-folder / title search with
    /// local video duration matching and post-download content validation.
    /// </summary>
    public class ThunderSubtitleProvider : ISubtitleProvider
    {
        private static readonly Regex SplitDiscMarker = new(
            @"(?<![A-Z0-9])(?:CD\s*[1-4]|DISC\s*[1-9]|DISK\s*0*[1-9]|PART\s*[1-4])(?![A-Z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RevisedQualityMarker = new(
            @"(?:修正|校对|校對|精校|打調|打调|原版)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex TweakedOrMachineMarker = new(
            @"(?:改\.(?:ass|ssa|srt)$|\(\d+\)\.(?:ass|ssa|srt)$|机翻|機翻|transub)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex YearTokenPattern = new(
            @"(?<!\d)(19\d{2}|20\d{2})(?!\d)",
            RegexOptions.Compiled);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<ThunderSubtitleProvider> _logger;
        private readonly RecentDownloadTracker _recentDownloads;

        public ThunderSubtitleProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<ThunderSubtitleProvider> logger,
            RecentDownloadTracker recentDownloads)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _recentDownloads = recentDownloads;
        }

        /// <inheritdoc />
        public string Name => "Thunder (Xunlei)";

        /// <inheritdoc />
        public IEnumerable<VideoContentType> SupportedMediaTypes { get; } =
            new[] { VideoContentType.Movie, VideoContentType.Episode };

        /// <inheritdoc />
        public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnableThunder)
            {
                return Array.Empty<RemoteSubtitleInfo>();
            }

            _logger.LogInformation(
                "Thunder: Search called. Name={Name}, SeriesName={SeriesName}, Season={Season}, Episode={Episode}, Year={Year}, Language={Language}, IsAutomated={IsAutomated}",
                request.Name,
                request.SeriesName,
                request.ParentIndexNumber,
                request.IndexNumber,
                request.ProductionYear,
                request.Language,
                request.IsAutomated);

            var mediaKey = LocalSubtitleDetector.ComputeMediaKey(request.MediaPath);
            var requestedLanguage = request.Language;
            var requestedTwoLetter = request.TwoLetterISOLanguageName;

            if (request.IsAutomated)
            {
                if (VideoDurationProbe.IsPromotionalSpamVideo(request.MediaPath))
                {
                    _logger.LogInformation(
                        "Thunder: skipping automated search for promotional/ad clip {MediaPath}.",
                        request.MediaPath);
                    return Array.Empty<RemoteSubtitleInfo>();
                }

                if (config.SkipHardcodedChineseSuffixes
                    && LanguageMap.IsChineseCode(requestedLanguage ?? requestedTwoLetter)
                    && MediaCodeExtractor.HasHardcodedChineseSuffix(request.MediaPath))
                {
                    _logger.LogInformation(
                        "Thunder: skipping automated search for {MediaPath}; filename carries a hardcoded-Chinese marker.",
                        request.MediaPath);
                    return Array.Empty<RemoteSubtitleInfo>();
                }

                if (config.SkipIfSubtitleExists)
                {
                    var existing = LocalSubtitleDetector.FindExistingSubtitle(
                        request.MediaPath,
                        requestedLanguage,
                        requestedTwoLetter);
                    if (existing is not null)
                    {
                        _logger.LogInformation(
                            "Thunder: skipping automated search for {MediaPath}; matching local subtitle already exists: {Existing}",
                            request.MediaPath,
                            existing);
                        return Array.Empty<RemoteSubtitleInfo>();
                    }

                    var trackingLang = !string.IsNullOrWhiteSpace(requestedLanguage)
                        ? requestedLanguage
                        : requestedTwoLetter;
                    if (_recentDownloads.WasRecentlyDownloaded(mediaKey, trackingLang))
                    {
                        _logger.LogInformation(
                            "Thunder: skipping automated search for {MediaPath}; language {Language} was already downloaded recently.",
                            request.MediaPath,
                            trackingLang);
                        return Array.Empty<RemoteSubtitleInfo>();
                    }
                }
            }

            var client = CreateClient(config);
            var localMeta = ReleaseMetadataParser.Parse(request.MediaPath);
            var trustedCodes = MediaCodeExtractor.ExtractTrustedCodes(
                request.MediaPath,
                request.Name,
                config.AllowParentFolderCodeFallback);
            var primaryCode = trustedCodes.Count > 0 ? trustedCodes[0] : null;
            var localVideoDurationMs = VideoDurationProbe.ProbeDurationMs(request.MediaPath);
            var folderContext = config.AllowParentFolderCodeFallback
                ? SearchQueryBuilder.ExtractFolderSearchContext(request.MediaPath, trustedCodes)
                : FolderSearchContext.Empty;

            var effectiveSeason = request.ParentIndexNumber ?? localMeta.Season;
            var effectiveEpisode = request.IndexNumber ?? localMeta.Episode;
            var effectiveYear = request.ProductionYear ?? localMeta.Year ?? folderContext.Year;
            var maxResults = request.IsAutomated ? 1 : Math.Max(1, config.MaxPerLanguage);

            _logger.LogInformation(
                "Thunder: trusted codes=[{Codes}], videoDurationMs={DurationMs}, folderTitle={FolderTitle}",
                string.Join(", ", trustedCodes),
                localVideoDurationMs?.ToString(CultureInfo.InvariantCulture) ?? "<unknown>",
                folderContext.PrimaryTitle ?? "<none>");

            var collectedCid = new List<ThunderSubtitleItem>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // 1. Video CID hash lookup (verified against code/year/episode conflicts & duration).
                var cid = XunleiCidCalculator.Calculate(request.MediaPath);
                if (!string.IsNullOrWhiteSpace(cid))
                {
                    _logger.LogInformation("Thunder: querying by CID={Cid}", cid);
                    var cidItems = await client.SearchByCidAsync(cid, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Thunder: CID query returned {Count} raw item(s).", cidItems.Count);
                    foreach (var item in cidItems)
                    {
                        if (seenUrls.Add(item.Url))
                        {
                            collectedCid.Add(item);
                        }
                    }
                }

                var cidReferenceTitle = folderContext.PrimaryTitle ?? localMeta.CleanTitle ?? request.Name ?? string.Empty;
                var cidRanked = RankAndFilterThunderItems(
                    collectedCid,
                    query: cidReferenceTitle,
                    isCodeQuery: false,
                    allowedMediaCodes: trustedCodes,
                    season: effectiveSeason,
                    episode: effectiveEpisode,
                    year: effectiveYear,
                    requestedLanguage: requestedLanguage,
                    requestedTwoLetter: requestedTwoLetter,
                    localMeta: localMeta,
                    localVideoDurationMs: localVideoDurationMs,
                    config: config);

                if (cidRanked.Count >= maxResults
                    && IsHighConfidenceCidHit(cidRanked[0], trustedCodes, localVideoDurationMs))
                {
                    return BuildRemoteResults(cidRanked, maxResults, requestedLanguage, mediaKey, localVideoDurationMs);
                }

                // 2. Fallback to cleaned media-code / parent-folder / title name queries.
                var queries = SearchQueryBuilder.Create(
                    request.Name,
                    request.MediaPath,
                    request.SeriesName,
                    request.ParentIndexNumber,
                    request.IndexNumber,
                    request.ProductionYear,
                    config.AllowParentFolderCodeFallback);

                var bestOverall = new List<ThunderSubtitleItem>(cidRanked);
                var usedUrls = new HashSet<string>(bestOverall.Select(x => x.Url), StringComparer.OrdinalIgnoreCase);

                foreach (var query in queries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isCodeQuery = IsMediaCodeQuery(query, trustedCodes);

                    _logger.LogInformation("Thunder: querying by name=\"{Query}\" (codeQuery={IsCode})", query, isCodeQuery);
                    var nameItems = await client.SearchByNameAsync(query, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Thunder: name query \"{Query}\" returned {Count} item(s).", query, nameItems.Count);

                    if (nameItems.Count == 0)
                    {
                        continue;
                    }

                    var ranked = RankAndFilterThunderItems(
                        nameItems,
                        query,
                        isCodeQuery,
                        trustedCodes,
                        effectiveSeason,
                        effectiveEpisode,
                        effectiveYear,
                        requestedLanguage,
                        requestedTwoLetter,
                        localMeta,
                        localVideoDurationMs,
                        config);

                    foreach (var item in ranked)
                    {
                        if (usedUrls.Add(item.Url))
                        {
                            bestOverall.Add(item);
                        }
                    }

                    if (bestOverall.Count >= maxResults)
                    {
                        break;
                    }
                }

                var finalResults = BuildRemoteResults(bestOverall, maxResults, requestedLanguage, mediaKey, localVideoDurationMs);
                _logger.LogInformation("Thunder: Search completed. Returning {Count} subtitle candidate(s).", finalResults.Count);
                return finalResults;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Thunder: Search cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Thunder: Search failed.");
                throw;
            }
        }

        /// <inheritdoc />
        public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
        {
            var token = DecodeToken(id);
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var client = CreateClient(config);

            var candidates = new List<ThunderFallbackCandidate>
            {
                new(token.Url, token.Format),
            };

            if (token.Fallbacks is not null)
            {
                foreach (var fb in token.Fallbacks)
                {
                    if (!string.IsNullOrWhiteSpace(fb.Url)
                        && !candidates.Any(c => string.Equals(c.Url, fb.Url, StringComparison.OrdinalIgnoreCase)))
                    {
                        candidates.Add(fb);
                    }
                }
            }

            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogInformation(
                    "Thunder: downloading subtitle candidate. Format={Format}, Language={Language}, Url={Url}",
                    candidate.Format,
                    token.Language,
                    candidate.Url);

                var bytes = await client.DownloadValidatedSubtitleAsync(
                    candidate.Url,
                    candidate.Format,
                    token.VideoDurationMs,
                    token.Language,
                    cancellationToken).ConfigureAwait(false);

                if (bytes is not null)
                {
                    _recentDownloads.RecordDownload(token.MediaKey, token.Language);
                    _logger.LogInformation(
                        "Thunder: subtitle download validated & completed. Format={Format}, Bytes={Bytes}",
                        candidate.Format,
                        bytes.Length);

                    return new SubtitleResponse
                    {
                        Format = candidate.Format,
                        Language = token.Language,
                        Stream = new MemoryStream(bytes),
                    };
                }
            }

            throw new InvalidOperationException($"Thunder: no valid {token.Format} subtitle passed verification for {token.Url}");
        }

        internal static IReadOnlyList<ThunderSubtitleItem> RankAndFilterThunderItems(
            IReadOnlyList<ThunderSubtitleItem> items,
            string query,
            bool isCodeQuery,
            string? mediaCode,
            int? season,
            int? episode,
            int? year,
            string? requestedLanguage,
            string? requestedTwoLetter,
            ReleaseMetadata? localMeta,
            PluginConfiguration config)
        {
            var codes = string.IsNullOrWhiteSpace(mediaCode)
                ? Array.Empty<string>()
                : new[] { mediaCode };
            return RankAndFilterThunderItems(
                items,
                query,
                isCodeQuery,
                codes,
                season,
                episode,
                year,
                requestedLanguage,
                requestedTwoLetter,
                localMeta,
                localVideoDurationMs: null,
                config);
        }

        internal static IReadOnlyList<ThunderSubtitleItem> RankAndFilterThunderItems(
            IReadOnlyList<ThunderSubtitleItem> items,
            string query,
            bool isCodeQuery,
            IReadOnlyList<string> allowedMediaCodes,
            int? season,
            int? episode,
            int? year,
            string? requestedLanguage,
            string? requestedTwoLetter,
            ReleaseMetadata? localMeta,
            long? localVideoDurationMs,
            PluginConfiguration config)
        {
            if (items.Count == 0)
            {
                return Array.Empty<ThunderSubtitleItem>();
            }

            var hasLanguageFilter = !string.IsNullOrWhiteSpace(requestedLanguage) || !string.IsNullOrWhiteSpace(requestedTwoLetter);
            var wantChinese = LanguageMap.IsChineseCode(requestedLanguage ?? requestedTwoLetter);
            var isEpisodeSearch = season.HasValue && episode.HasValue;
            var hasAllowedCodes = allowedMediaCodes is not null && allowedMediaCodes.Count > 0;
            var normalizedQuery = SubtitleRanker.Normalize(query);
            var queryTokens = SubtitleRanker.DistinctiveTokens(normalizedQuery, year);
            var localIsSplitDisc = localMeta is not null && SplitDiscMarker.IsMatch(localMeta.CleanTitle);

            var scored = new List<(ThunderSubtitleItem Item, int Score)>(items.Count);

            foreach (var item in items)
            {
                // 1. Language compatibility check.
                var langEval = EvaluateThunderLanguage(item, requestedLanguage, requestedTwoLetter, config.ChineseVariantPreference);
                if (hasLanguageFilter && langEval == ThunderLanguageMatch.Rejected)
                {
                    continue;
                }

                var codeMatch = hasAllowedCodes
                    && MediaCodeExtractor.ContainsAnyMatchingCode(allowedMediaCodes, item.Name);
                var candidateCodes = MediaCodeExtractor.ExtractAll(item.Name);
                var candidateMeta = ReleaseMetadataParser.Parse(item.Name);

                // 2. Universal anti-conflict gates (applied even to CID results because Xunlei's
                // oracle CID endpoint also returns low-fingerprint fuzzy/misassociated entries).
                if (hasAllowedCodes && !codeMatch && candidateCodes.Count > 0)
                {
                    // E.g. CW3D2BD-04 CID returning SNIS-986 -> always reject conflicting catalog code.
                    continue;
                }

                var episodeExactMatch = false;
                if (isEpisodeSearch)
                {
                    if (candidateMeta.HasSeasonEpisode)
                    {
                        if (candidateMeta.Season != season || candidateMeta.Episode != episode)
                        {
                            continue;
                        }

                        episodeExactMatch = true;
                    }
                    else if (candidateMeta.Episode.HasValue)
                    {
                        if (candidateMeta.Episode != episode)
                        {
                            continue;
                        }

                        episodeExactMatch = true;
                    }
                    else if (MatchesDottedSeasonEpisode(item.Name, season!.Value, episode!.Value))
                    {
                        episodeExactMatch = true;
                    }
                }

                // Movie release year conflict check (e.g. Memories of Murder 2003 CID returning Inglourious Basterds 2009).
                if (!isEpisodeSearch && !hasAllowedCodes && year.HasValue)
                {
                    var candidateYears = ExtractMovieYears(item.Name);
                    if (candidateYears.Count > 0
                        && !candidateYears.Contains(year.Value)
                        && (!item.IsCidMatch || item.FingerprintScore < 85))
                    {
                        continue;
                    }
                }

                // 3. Duration sanity gate when local video duration is known.
                var durationAlignedTight = false;
                var durationScore = 0;
                if (localVideoDurationMs.HasValue && localVideoDurationMs.Value >= 10 * 60_000L)
                {
                    var videoMs = localVideoDurationMs.Value;
                    if (item.DurationMs > 0)
                    {
                        // Reject truncated half-subtitles / short clips (< 50% of video duration).
                        if (item.DurationMs < (long)(videoMs * 0.50))
                        {
                            continue;
                        }

                        // Reject impossible timeline overflows (> video + clamp(2%, 60s..135s)).
                        var maxOverflow = Math.Clamp((long)(videoMs * 0.02), 60_000L, 135_000L);
                        if (item.DurationMs > videoMs + maxOverflow)
                        {
                            continue;
                        }

                        var diffMs = Math.Abs(item.DurationMs - videoMs);
                        if (diffMs <= 45_000L)
                        {
                            durationAlignedTight = true;
                            durationScore = 2400;
                        }
                        else if (diffMs <= 120_000L)
                        {
                            durationAlignedTight = true;
                            durationScore = 1600;
                        }
                        else if (diffMs <= 240_000L)
                        {
                            durationScore = 700;
                        }
                        else if (diffMs <= 480_000L)
                        {
                            durationScore = 100;
                        }
                        else
                        {
                            durationScore = -900;
                        }
                    }
                    else
                    {
                        // Unknown duration (duration=0, such as private "FSDSS-437改.ass" edits):
                        // rank below verified-duration subtitles.
                        durationScore = -400;
                    }
                }

                var normName = SubtitleRanker.Normalize(item.Name);
                var nameWords = new HashSet<string>(normName.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                var matchedTokens = queryTokens.Count(t => ReleaseMetadataParser.ContainsCjk(t)
                    ? normName.Contains(t, StringComparison.Ordinal)
                    : nameWords.Contains(t));

                // 4. CID-specific confidence check: block low-fingerprint fuzzy guesses
                // (e.g. CW3D2BD-04 CID returning "高颜值大奶妹.srt" with fingerprintf_score=11.82).
                if (item.IsCidMatch)
                {
                    if (hasAllowedCodes && !codeMatch && item.FingerprintScore < 55)
                    {
                        continue;
                    }

                    if (!codeMatch
                        && item.FingerprintScore > 0
                        && item.FingerprintScore < 40
                        && matchedTokens == 0
                        && !durationAlignedTight)
                    {
                        continue;
                    }
                }
                else
                {
                    // 5. Strict non-CID (name search) accuracy gates.
                    if (isCodeQuery && hasAllowedCodes && !codeMatch)
                    {
                        continue;
                    }

                    // For coded AV items (JAV / FC2 / Uncensored), do not accept random codeless
                    // titles unless a descriptive multi-token parent-folder title matched >= 80%.
                    if (hasAllowedCodes && !codeMatch)
                    {
                        if (queryTokens.Count < 3 || matchedTokens < Math.Max(3, (int)Math.Ceiling(queryTokens.Count * 0.8)))
                        {
                            continue;
                        }
                    }

                    if (isEpisodeSearch)
                    {
                        if (!episodeExactMatch)
                        {
                            continue;
                        }
                    }
                    else if (config.RequireTitleTokenMatch && !codeMatch && candidateMeta.HasSeasonEpisode)
                    {
                        continue;
                    }

                    if (config.RequireTitleTokenMatch && !codeMatch && queryTokens.Count > 0)
                    {
                        var minRequired = queryTokens.Count switch
                        {
                            1 => 1,
                            2 => 2,
                            3 => isEpisodeSearch ? 2 : 3,
                            _ => (int)Math.Ceiling(queryTokens.Count * 0.75),
                        };

                        if (matchedTokens < minRequired)
                        {
                            // Allow pure-Latin BluRay/scene release filenames returned by Xunlei for a
                            // pure-CJK query (e.g. "教父2 1974" -> "The.Godfather.PartII.1974.BD-Remux.srt"
                            // or "大侦探波洛 S03E10" -> "Agatha.Christies.Poirot.S03E10.1080p.BluRay.srt")
                            // ONLY when episode or (movie year + tight video duration) corroborates the match.
                            var queryIsPureCjk = ReleaseMetadataParser.ContainsCjk(query) && !ReleaseMetadataParser.ContainsLatinLetters(query);
                            var candidateIsPureLatin = !ReleaseMetadataParser.ContainsCjk(item.Name) && ReleaseMetadataParser.ContainsLatinLetters(item.Name);
                            var corroboratedCrossScript = queryIsPureCjk
                                && candidateIsPureLatin
                                && ((isEpisodeSearch && episodeExactMatch)
                                    || (!isEpisodeSearch && year.HasValue && candidateMeta.Year == year.Value && durationAlignedTight));

                            if (!corroboratedCrossScript)
                            {
                                continue;
                            }
                        }
                    }
                }

                // 6. Composite accuracy & quality scoring.
                var score = 0;

                if (item.IsCidMatch)
                {
                    var verifiedCid = IsHighConfidenceCidHit(item, allowedMediaCodes ?? Array.Empty<string>(), localVideoDurationMs);
                    score += verifiedCid ? 10000 : 3500;
                }

                if (codeMatch)
                {
                    score += 5000;
                }

                if (isEpisodeSearch && episodeExactMatch)
                {
                    score += 4000;
                }

                score += langEval switch
                {
                    ThunderLanguageMatch.PreferredExact => 2000,
                    ThunderLanguageMatch.Exact => 1500,
                    ThunderLanguageMatch.DefaultFallback => wantChinese ? 400 : 100,
                    _ => 0,
                };

                score += durationScore;
                score += (int)Math.Round(Math.Clamp(item.FingerprintScore, 0, 100) * 20);

                // Xunlei popularity scores range from 0 up to 5,000,000+; use log10 scaling instead of clamping at 100.
                if (item.Score > 0)
                {
                    score += (int)Math.Round(Math.Log10(item.Score + 1.0) * 120.0);
                }

                // Slightly prefer clean SRT over ASS/SSA so unverified private ".ass" edits or fancy effects
                // do not override time-accurate SRT releases on ties.
                score += item.Format.ToLowerInvariant() switch
                {
                    "srt" => 60,
                    "ass" or "ssa" => 50,
                    _ => 0,
                };

                if (RevisedQualityMarker.IsMatch(item.Name))
                {
                    score += 90;
                }

                if (TweakedOrMachineMarker.IsMatch(item.Name))
                {
                    score -= 160;
                }

                if (!localIsSplitDisc && SplitDiscMarker.IsMatch(item.Name))
                {
                    score -= 2500;
                }

                if (localMeta is not null && localMeta.Source != ReleaseSource.Unknown && candidateMeta.Source == localMeta.Source)
                {
                    score += 200;
                }

                scored.Add((item, score));
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Item.IsCidMatch)
                .ThenByDescending(x => x.Item.FingerprintScore)
                .ThenByDescending(x => x.Item.Score)
                .Select(x => x.Item)
                .ToList();
        }

        internal enum ThunderLanguageMatch
        {
            Rejected,
            DefaultFallback,
            Exact,
            PreferredExact,
        }

        internal static ThunderLanguageMatch EvaluateThunderLanguage(
            ThunderSubtitleItem item,
            string? requestedLanguage,
            string? requestedTwoLetter,
            ChineseVariant chinesePreference)
        {
            if (string.IsNullOrWhiteSpace(requestedLanguage) && string.IsNullOrWhiteSpace(requestedTwoLetter))
            {
                return ThunderLanguageMatch.Exact;
            }

            var wantChinese = LanguageMap.IsChineseCode(requestedLanguage ?? requestedTwoLetter);
            var requestedCanonical = LanguageMap.ToThreeLetter(requestedLanguage) ?? LanguageMap.ToThreeLetter(requestedTwoLetter);

            var detectedLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasSimplified = false;
            var hasTraditional = false;
            var hasDefaultOnly = false;

            foreach (var raw in item.Languages)
            {
                var label = raw.Trim();
                if (string.IsNullOrEmpty(label))
                {
                    continue;
                }

                if (label.Contains("默认", StringComparison.OrdinalIgnoreCase)
                    || label.Equals("default", StringComparison.OrdinalIgnoreCase)
                    || label.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    hasDefaultOnly = true;
                    continue;
                }

                if (label.Contains("简", StringComparison.OrdinalIgnoreCase) || label.Contains("chs", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("zho");
                    hasSimplified = true;
                }

                if (label.Contains("繁", StringComparison.OrdinalIgnoreCase) || label.Contains("cht", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("zho");
                    hasTraditional = true;
                }

                if (label.Contains("中", StringComparison.OrdinalIgnoreCase) || label.Contains("华", StringComparison.OrdinalIgnoreCase) || label.Contains("双语", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("zho");
                }

                if (label.Contains("英", StringComparison.OrdinalIgnoreCase) || label.Contains("eng", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("eng");
                }

                if (label.Contains("日", StringComparison.OrdinalIgnoreCase) || label.Contains("jpn", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("jpn");
                }

                if (label.Contains("韩", StringComparison.OrdinalIgnoreCase) || label.Contains("kor", StringComparison.OrdinalIgnoreCase))
                {
                    detectedLangs.Add("kor");
                }

                var mapped = LanguageMap.ToThreeLetter(label) ?? LanguageMap.ToThreeLetterFromEnglishName(label);
                if (mapped is not null)
                {
                    detectedLangs.Add(mapped);
                }
            }

            var lowerName = item.Name.ToLowerInvariant();
            if (lowerName.Contains(".chs.") || lowerName.Contains(".sc.") || lowerName.Contains("zh-cn") || lowerName.Contains("简体"))
            {
                detectedLangs.Add("zho");
                hasSimplified = true;
            }

            if (lowerName.Contains(".cht.") || lowerName.Contains(".tc.") || lowerName.Contains("zh-tw") || lowerName.Contains("繁体"))
            {
                detectedLangs.Add("zho");
                hasTraditional = true;
            }

            if (lowerName.Contains(".chi.") || lowerName.Contains(".zho.") || lowerName.Contains(".zh.") || lowerName.Contains("中字") || lowerName.Contains("中文") || lowerName.Contains("双语"))
            {
                detectedLangs.Add("zho");
            }

            if (lowerName.Contains(".eng.") || lowerName.Contains(".en."))
            {
                detectedLangs.Add("eng");
            }

            if (lowerName.Contains(".jpn.") || lowerName.Contains(".ja."))
            {
                detectedLangs.Add("jpn");
            }

            if (detectedLangs.Count > 0)
            {
                if (requestedCanonical is null || !detectedLangs.Contains(requestedCanonical))
                {
                    return ThunderLanguageMatch.Rejected;
                }

                if (wantChinese)
                {
                    var reqScript = LanguageMap.DetectChineseScript(requestedLanguage);
                    if (reqScript == LanguageMap.ChineseScript.Simplified)
                    {
                        if (hasTraditional && !hasSimplified)
                        {
                            return ThunderLanguageMatch.Rejected;
                        }

                        return hasSimplified ? ThunderLanguageMatch.PreferredExact : ThunderLanguageMatch.Exact;
                    }

                    if (reqScript == LanguageMap.ChineseScript.Traditional)
                    {
                        if (hasSimplified && !hasTraditional)
                        {
                            return ThunderLanguageMatch.Rejected;
                        }

                        return hasTraditional ? ThunderLanguageMatch.PreferredExact : ThunderLanguageMatch.Exact;
                    }

                    if (chinesePreference == ChineseVariant.SimplifiedOnly && hasTraditional && !hasSimplified)
                    {
                        return ThunderLanguageMatch.Rejected;
                    }

                    if (chinesePreference == ChineseVariant.TraditionalOnly && hasSimplified && !hasTraditional)
                    {
                        return ThunderLanguageMatch.Rejected;
                    }

                    if ((chinesePreference is ChineseVariant.PreferSimplified or ChineseVariant.SimplifiedOnly) && hasSimplified)
                    {
                        return ThunderLanguageMatch.PreferredExact;
                    }

                    if ((chinesePreference is ChineseVariant.PreferTraditional or ChineseVariant.TraditionalOnly) && hasTraditional)
                    {
                        return ThunderLanguageMatch.PreferredExact;
                    }
                }

                return ThunderLanguageMatch.Exact;
            }

            return wantChinese && (item.IsCidMatch || hasDefaultOnly || item.Languages.Count == 0)
                ? ThunderLanguageMatch.DefaultFallback
                : ThunderLanguageMatch.Rejected;
        }

        private static bool IsHighConfidenceCidHit(
            ThunderSubtitleItem item,
            IReadOnlyList<string> trustedCodes,
            long? localVideoDurationMs)
        {
            if (!item.IsCidMatch)
            {
                return false;
            }

            if (item.FingerprintScore >= 55)
            {
                return true;
            }

            if (trustedCodes.Count > 0 && MediaCodeExtractor.ContainsAnyMatchingCode(trustedCodes, item.Name))
            {
                return true;
            }

            return localVideoDurationMs.HasValue
                   && item.DurationMs > 0
                   && Math.Abs(item.DurationMs - localVideoDurationMs.Value) <= 90_000L;
        }

        private static bool MatchesDottedSeasonEpisode(string name, int season, int episode)
        {
            var stem = Path.GetFileNameWithoutExtension(name).Trim();
            var m = Regex.Match(stem, @"^(?<s>\d{1,2})[._-](?<e>\d{2})$");
            return m.Success
                   && int.TryParse(m.Groups["s"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                   && int.TryParse(m.Groups["e"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e)
                   && s == season
                   && e == episode;
        }

        private static HashSet<int> ExtractMovieYears(string text)
        {
            var years = new HashSet<int>();
            foreach (Match m in YearTokenPattern.Matches(text))
            {
                if (int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                {
                    years.Add(y);
                }
            }

            return years;
        }

        private List<RemoteSubtitleInfo> BuildRemoteResults(
            IReadOnlyList<ThunderSubtitleItem> rankedItems,
            int maxResults,
            string? requestedLanguage,
            string? mediaKey,
            long? localVideoDurationMs)
        {
            var results = new List<RemoteSubtitleInfo>();
            if (rankedItems.Count == 0)
            {
                return results;
            }

            var outputLang = LanguageMap.ResolveOutputLanguage("zh-CN", requestedLanguage);
            var selected = rankedItems.Take(maxResults).ToList();

            for (var i = 0; i < selected.Count; i++)
            {
                var item = selected[i];

                // When returning a single top match (automated download or MaxPerLanguage=1),
                // attach up to 2 backup candidates so GetSubtitles can seamlessly fall back
                // if the primary payload overflows video duration or fails content validation.
                List<ThunderFallbackCandidate>? fallbacks = null;
                if (selected.Count == 1 && rankedItems.Count > 1)
                {
                    fallbacks = rankedItems
                        .Skip(1)
                        .Take(2)
                        .Select(x => new ThunderFallbackCandidate(x.Url, x.Format))
                        .ToList();
                }

                var token = EncodeToken(item.Url, outputLang, item.Format, mediaKey, localVideoDurationMs, fallbacks);
                var langSummary = item.Languages.Count > 0 ? string.Join("/", item.Languages) : "默认";
                var matchTag = item.IsCidMatch ? "CID match" : "Name match";

                var displayName = new StringBuilder(item.Name);
                displayName.Append(" [").Append(langSummary).Append(" · ").Append(matchTag);
                if (item.DurationMs > 0)
                {
                    displayName.Append(" · ").Append((item.DurationMs / 60_000.0).ToString("0.0", CultureInfo.InvariantCulture)).Append('m');
                }

                displayName.Append(']');

                results.Add(new RemoteSubtitleInfo
                {
                    Id = token,
                    ProviderName = Name,
                    Name = displayName.ToString(),
                    Comment = string.IsNullOrWhiteSpace(item.ExtraName) ? matchTag : $"{matchTag} {item.ExtraName}",
                    Format = item.Format,
                    ThreeLetterISOLanguageName = outputLang,
                    CommunityRating = item.Score > 0 ? (float)Math.Min(10.0, Math.Log10(item.Score + 1.0) * 1.5) : (float?)null,
                    IsHashMatch = item.IsCidMatch,
                    MachineTranslated = false,
                    Forced = false,
                });
            }

            return results;
        }

        private static bool IsMediaCodeQuery(string query, IReadOnlyList<string> trustedCodes)
        {
            if (trustedCodes is null || trustedCodes.Count == 0)
            {
                return false;
            }

            foreach (var code in trustedCodes)
            {
                if (string.Equals(query, code, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var fc2Digits = MediaCodeExtractor.ExtractFc2Digits(code);
                if (!string.IsNullOrWhiteSpace(fc2Digits)
                    && string.Equals(query, fc2Digits, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private ThunderClient CreateClient(PluginConfiguration config)
        {
            var httpClient = _httpClientFactory.CreateClient(nameof(ThunderSubtitleProvider));
            httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(5, config.RequestTimeoutSeconds));
            return new ThunderClient(httpClient, _logger);
        }

        private static string EncodeToken(
            string url,
            string language,
            string format,
            string? mediaKey,
            long? videoDurationMs,
            IReadOnlyList<ThunderFallbackCandidate>? fallbacks)
        {
            var payload = JsonSerializer.Serialize(new ThunderToken(url, language, format, mediaKey, videoDurationMs, fallbacks));
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        }

        private static ThunderToken DecodeToken(string id)
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(id));
            return JsonSerializer.Deserialize<ThunderToken>(json)
                   ?? throw new InvalidOperationException("Thunder: malformed subtitle id.");
        }

        private sealed record ThunderFallbackCandidate(string Url, string Format);

        private sealed record ThunderToken(
            string Url,
            string Language,
            string Format,
            string? MediaKey = null,
            long? VideoDurationMs = null,
            IReadOnlyList<ThunderFallbackCandidate>? Fallbacks = null);
    }
}
