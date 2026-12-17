using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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
    /// Searches by exact video file CID hash first, then falls back to cleaned
    /// media-code / title search with strict accuracy filtering.
    /// </summary>
    public class ThunderSubtitleProvider : ISubtitleProvider
    {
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
            var mediaCode = MediaCodeExtractor.ExtractFromPath(request.MediaPath, config.AllowParentFolderCodeFallback)
                            ?? MediaCodeExtractor.Extract(request.Name);
            var effectiveSeason = request.ParentIndexNumber ?? localMeta.Season;
            var effectiveEpisode = request.IndexNumber ?? localMeta.Episode;
            var effectiveYear = request.ProductionYear ?? localMeta.Year;
            var maxResults = request.IsAutomated ? 1 : Math.Max(1, config.MaxPerLanguage);

            var collected = new List<ThunderSubtitleItem>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // 1. Exact video CID hash lookup (highest accuracy & timing sync).
                var cid = XunleiCidCalculator.Calculate(request.MediaPath);
                if (!string.IsNullOrWhiteSpace(cid))
                {
                    _logger.LogInformation("Thunder: querying by CID={Cid}", cid);
                    var cidItems = await client.SearchByCidAsync(cid, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Thunder: CID query returned {Count} item(s).", cidItems.Count);
                    foreach (var item in cidItems)
                    {
                        if (seenUrls.Add(item.Url))
                        {
                            collected.Add(item);
                        }
                    }
                }

                // Filter/rank CID hits first; if we already have enough high-confidence CID hits, skip name search.
                var cidRanked = RankAndFilterThunderItems(
                    collected,
                    query: string.Empty,
                    isCodeQuery: false,
                    mediaCode,
                    effectiveSeason,
                    effectiveEpisode,
                    effectiveYear,
                    requestedLanguage,
                    requestedTwoLetter,
                    localMeta,
                    config);

                if (cidRanked.Count >= maxResults)
                {
                    return BuildRemoteResults(cidRanked.Take(maxResults), requestedLanguage, mediaKey);
                }

                // 2. Fallback to cleaned media-code / title name queries.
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
                    var isCodeQuery = IsMediaCodeQuery(query, mediaCode);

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
                        mediaCode,
                        effectiveSeason,
                        effectiveEpisode,
                        effectiveYear,
                        requestedLanguage,
                        requestedTwoLetter,
                        localMeta,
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

                var finalResults = BuildRemoteResults(bestOverall.Take(maxResults), requestedLanguage, mediaKey);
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
            _logger.LogInformation("Thunder: downloading subtitle. Format={Format}, Language={Language}, Url={Url}", token.Format, token.Language, token.Url);

            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var client = CreateClient(config);

            var bytes = await client.DownloadSubtitleAsync(token.Url, token.Format, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
            {
                throw new InvalidOperationException($"Thunder: could not download valid {token.Format} subtitle from {token.Url}");
            }

            _recentDownloads.RecordDownload(token.MediaKey, token.Language);
            _logger.LogInformation("Thunder: subtitle download completed. Bytes={Bytes}", bytes.Length);

            return new SubtitleResponse
            {
                Format = token.Format,
                Language = token.Language,
                Stream = new MemoryStream(bytes),
            };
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
            if (items.Count == 0)
            {
                return Array.Empty<ThunderSubtitleItem>();
            }

            var hasLanguageFilter = !string.IsNullOrWhiteSpace(requestedLanguage) || !string.IsNullOrWhiteSpace(requestedTwoLetter);
            var wantChinese = LanguageMap.IsChineseCode(requestedLanguage ?? requestedTwoLetter);
            var isEpisodeSearch = season.HasValue && episode.HasValue;
            var normalizedQuery = SubtitleRanker.Normalize(query);
            var queryTokens = SubtitleRanker.DistinctiveTokens(normalizedQuery, year);

            var scored = new List<(ThunderSubtitleItem Item, int Score)>(items.Count);

            foreach (var item in items)
            {
                // Language compatibility check.
                var langEval = EvaluateThunderLanguage(item, requestedLanguage, requestedTwoLetter, config.ChineseVariantPreference);
                if (hasLanguageFilter && langEval == ThunderLanguageMatch.Rejected)
                {
                    continue;
                }

                // For non-CID (name-based) results, apply strict title/code/episode accuracy gates.
                var codeMatch = !string.IsNullOrWhiteSpace(mediaCode)
                    && MediaCodeExtractor.ContainsMatchingCode(mediaCode, item.Name);
                var candidateMeta = ReleaseMetadataParser.Parse(item.Name);

                if (!item.IsCidMatch)
                {
                    if (isCodeQuery && !string.IsNullOrWhiteSpace(mediaCode) && !codeMatch)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(mediaCode) && !codeMatch)
                    {
                        var candidateCodes = MediaCodeExtractor.ExtractAll(item.Name);
                        if (candidateCodes.Count > 0)
                        {
                            continue;
                        }
                    }

                    if (isEpisodeSearch)
                    {
                        if (candidateMeta.HasSeasonEpisode
                            && (candidateMeta.Season != season || candidateMeta.Episode != episode))
                        {
                            continue;
                        }

                        if (!candidateMeta.HasSeasonEpisode && candidateMeta.Episode.HasValue && candidateMeta.Episode != episode)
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
                        var normName = SubtitleRanker.Normalize(item.Name);
                        var words = new HashSet<string>(normName.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                        var matched = queryTokens.Count(t => ReleaseMetadataParser.ContainsCjk(t)
                            ? normName.Contains(t, StringComparison.Ordinal)
                            : words.Contains(t));
                        var minRequired = queryTokens.Count switch
                        {
                            1 => 1,
                            2 => 2,
                            _ => (int)Math.Ceiling(queryTokens.Count * 0.6),
                        };
                        if (matched < minRequired)
                        {
                            continue;
                        }
                    }
                }

                var score = 0;
                if (item.IsCidMatch)
                {
                    score += 10000;
                }

                if (codeMatch)
                {
                    score += 5000;
                }

                if (isEpisodeSearch && candidateMeta.HasSeasonEpisode && candidateMeta.Season == season && candidateMeta.Episode == episode)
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

                score += (int)Math.Round(Math.Clamp(item.FingerprintScore, 0, 100) * 15);
                score += (int)Math.Round(Math.Clamp(item.Score, 0, 100) * 10);

                // Prefer ASS/SRT over SUB/VTT.
                score += item.Format.ToLowerInvariant() switch
                {
                    "ass" or "ssa" => 60,
                    "srt" => 50,
                    _ => 0,
                };

                if (localMeta is not null && localMeta.Source != ReleaseSource.Unknown && candidateMeta.Source == localMeta.Source)
                {
                    score += 200;
                }

                scored.Add((item, score));
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Item.IsCidMatch)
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

            // Also inspect filename tags (.chs., .cht., .zh., .chi., .eng., .jpn., 简体, 繁体, 中字).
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
                    if (reqScript == LanguageMap.ChineseScript.Simplified && hasTraditional && !hasSimplified)
                    {
                        return ThunderLanguageMatch.Rejected;
                    }

                    if (reqScript == LanguageMap.ChineseScript.Traditional && hasSimplified && !hasTraditional)
                    {
                        return ThunderLanguageMatch.Rejected;
                    }

                    if (reqScript == LanguageMap.ChineseScript.None)
                    {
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
                }

                return ThunderLanguageMatch.Exact;
            }

            // No explicit language tags (e.g. ["默认"] or empty):
            // Xunlei's database is predominantly Chinese, so only allow untagged
            // entries as a fallback when Chinese is requested.
            return wantChinese && (item.IsCidMatch || hasDefaultOnly || item.Languages.Count == 0)
                ? ThunderLanguageMatch.DefaultFallback
                : ThunderLanguageMatch.Rejected;
        }

        private List<RemoteSubtitleInfo> BuildRemoteResults(
            IEnumerable<ThunderSubtitleItem> items,
            string? requestedLanguage,
            string? mediaKey)
        {
            var results = new List<RemoteSubtitleInfo>();
            var outputLang = LanguageMap.ResolveOutputLanguage("zh-CN", requestedLanguage);

            foreach (var item in items)
            {
                var token = EncodeToken(item.Url, outputLang, item.Format, mediaKey);
                var langSummary = item.Languages.Count > 0 ? string.Join("/", item.Languages) : "默认";
                var matchTag = item.IsCidMatch ? "CID exact" : "Name match";

                var displayName = new StringBuilder(item.Name);
                displayName.Append(" [").Append(langSummary).Append(" · ").Append(matchTag).Append(']');
                if (item.Score > 0)
                {
                    displayName.Append(" · score ").Append(item.Score.ToString("0.#", CultureInfo.InvariantCulture));
                }

                results.Add(new RemoteSubtitleInfo
                {
                    Id = token,
                    ProviderName = Name,
                    Name = displayName.ToString(),
                    Comment = string.IsNullOrWhiteSpace(item.ExtraName) ? matchTag : $"{matchTag} {item.ExtraName}",
                    Format = item.Format,
                    ThreeLetterISOLanguageName = outputLang,
                    CommunityRating = item.Score > 0 ? (float)Math.Min(10.0, item.Score) : (float?)null,
                    IsHashMatch = item.IsCidMatch,
                    MachineTranslated = false,
                    Forced = false,
                });
            }

            return results;
        }

        private static bool IsMediaCodeQuery(string query, string? mediaCode)
        {
            if (string.IsNullOrWhiteSpace(mediaCode))
            {
                return false;
            }

            if (string.Equals(query, mediaCode, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var fc2Digits = MediaCodeExtractor.ExtractFc2Digits(mediaCode);
            return !string.IsNullOrWhiteSpace(fc2Digits)
                   && string.Equals(query, fc2Digits, StringComparison.OrdinalIgnoreCase);
        }

        private ThunderClient CreateClient(PluginConfiguration config)
        {
            var httpClient = _httpClientFactory.CreateClient(nameof(ThunderSubtitleProvider));
            httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(5, config.RequestTimeoutSeconds));
            return new ThunderClient(httpClient, _logger);
        }

        private static string EncodeToken(string url, string language, string format, string? mediaKey)
        {
            var payload = JsonSerializer.Serialize(new ThunderToken(url, language, format, mediaKey));
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        }

        private static ThunderToken DecodeToken(string id)
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(id));
            return JsonSerializer.Deserialize<ThunderToken>(json)
                   ?? throw new InvalidOperationException("Thunder: malformed subtitle id.");
        }

        private sealed record ThunderToken(string Url, string Language, string Format, string? MediaKey = null);
    }
}
