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
    /// Subtitle provider backed by subtitlecat.com.
    /// </summary>
    public class SubtitleCatProvider : ISubtitleProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<SubtitleCatProvider> _logger;
        private readonly RecentDownloadTracker _recentDownloads;

        public SubtitleCatProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<SubtitleCatProvider> logger,
            RecentDownloadTracker recentDownloads)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _recentDownloads = recentDownloads;
        }

        /// <inheritdoc />
        public string Name => "SubtitleCat";

        /// <inheritdoc />
        public IEnumerable<VideoContentType> SupportedMediaTypes { get; } =
            new[] { VideoContentType.Movie, VideoContentType.Episode };

        /// <inheritdoc />
        public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnableSubtitleCat)
            {
                return Array.Empty<RemoteSubtitleInfo>();
            }

            _logger.LogInformation(
                "SubtitleCat: Search called. Name={Name}, SeriesName={SeriesName}, Season={Season}, Episode={Episode}, Year={Year}, Language={Language}, TwoLetter={TwoLetter}, IsAutomated={IsAutomated}",
                request.Name,
                request.SeriesName,
                request.ParentIndexNumber,
                request.IndexNumber,
                request.ProductionYear,
                request.Language,
                request.TwoLetterISOLanguageName,
                request.IsAutomated);

            var mediaKey = LocalSubtitleDetector.ComputeMediaKey(request.MediaPath);
            var requestedLanguage = request.Language;
            var requestedTwoLetter = request.TwoLetterISOLanguageName;

            if (request.IsAutomated && VideoDurationProbe.IsPromotionalSpamVideo(request.MediaPath))
            {
                _logger.LogInformation(
                    "SubtitleCat: skipping automated search for promotional/ad clip {MediaPath}.",
                    request.MediaPath);
                return Array.Empty<RemoteSubtitleInfo>();
            }

            if (request.IsAutomated
                && config.SkipHardcodedChineseSuffixes
                && LanguageMap.IsChineseCode(requestedLanguage ?? requestedTwoLetter)
                && MediaCodeExtractor.HasHardcodedChineseSuffix(request.MediaPath))
            {
                _logger.LogInformation(
                    "SubtitleCat: skipping automated search for {MediaPath}; filename carries a hardcoded-Chinese marker.",
                    request.MediaPath);
                return Array.Empty<RemoteSubtitleInfo>();
            }

            // Duplicate download guard for automated tasks (never blocks manual UI searches).
            if (request.IsAutomated && config.SkipIfSubtitleExists)
            {
                var existing = LocalSubtitleDetector.FindExistingSubtitle(
                    request.MediaPath,
                    requestedLanguage,
                    requestedTwoLetter);
                if (existing is not null)
                {
                    _logger.LogInformation(
                        "SubtitleCat: skipping automated search for {MediaPath}; matching local subtitle already exists: {Existing}",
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
                        "SubtitleCat: skipping automated search for {MediaPath}; language {Language} was already downloaded recently.",
                        request.MediaPath,
                        trackingLang);
                    return Array.Empty<RemoteSubtitleInfo>();
                }
            }

            var queries = SearchQueryBuilder.Create(
                request.Name,
                request.MediaPath,
                request.SeriesName,
                request.ParentIndexNumber,
                request.IndexNumber,
                request.ProductionYear,
                config.AllowParentFolderCodeFallback);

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

            _logger.LogInformation(
                "SubtitleCat: trusted media codes = [{MediaCodes}], durationMs = {DurationMs}; query plan = {Queries}",
                string.Join(", ", trustedCodes),
                localVideoDurationMs?.ToString(CultureInfo.InvariantCulture) ?? "<unknown>",
                string.Join(" | ", queries));

            if (queries.Count == 0)
            {
                _logger.LogWarning("SubtitleCat: Search returned no query.");
                return Array.Empty<RemoteSubtitleInfo>();
            }

            var client = CreateClient();
            var maxCandidates = Math.Max(1, config.MaxCandidates);
            var maxPerLanguage = request.IsAutomated
                ? 1
                : Math.Max(1, config.MaxPerLanguage);
            var results = new List<RemoteSubtitleInfo>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var perLanguage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fallbackUrlsByLanguage = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var effectiveSeason = request.ParentIndexNumber ?? localMeta.Season;
            var effectiveEpisode = request.IndexNumber ?? localMeta.Episode;
            var effectiveYear = request.ProductionYear ?? localMeta.Year ?? folderContext.Year;
            var hasLanguageFilter = !string.IsNullOrWhiteSpace(requestedLanguage)
                                    || !string.IsNullOrWhiteSpace(requestedTwoLetter);

            try
            {
                for (var queryIndex = 0; queryIndex < queries.Count; queryIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var query = queries[queryIndex];
                    var isCodeQuery = IsMediaCodeQuery(query, trustedCodes);

                    _logger.LogInformation(
                        "SubtitleCat: Search query #{Index}/{Total} ({Type}) = \"{Query}\"",
                        queryIndex + 1,
                        queries.Count,
                        isCodeQuery ? "MEDIA_CODE" : "TITLE",
                        query);

                    var candidates = await client.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation(
                        "SubtitleCat: SearchAsync returned {Count} candidates for \"{Query}\"",
                        candidates.Count,
                        query);

                    if (candidates.Count == 0)
                    {
                        continue;
                    }

                    var rankingContext = new SubtitleRankingContext
                    {
                        Query = query,
                        IsCodeQuery = isCodeQuery,
                        MediaCode = primaryCode,
                        AllowedMediaCodes = trustedCodes,
                        Season = effectiveSeason,
                        Episode = effectiveEpisode,
                        Year = effectiveYear,
                        RequestedLanguage = requestedLanguage,
                        RequestedTwoLetter = requestedTwoLetter,
                        LocalMedia = localMeta,
                    };

                    var ranked = SubtitleRanker.Rank(candidates, rankingContext, config)
                        .Take(maxCandidates)
                        .ToList();

                    if (ranked.Count == 0)
                    {
                        _logger.LogWarning(
                            "SubtitleCat: subtitlecat.com returned {Count} row(s) for \"{Query}\" but none passed accuracy filtering; ignoring them.",
                            candidates.Count,
                            query);
                        continue;
                    }

                    var queryResultCountBefore = results.Count;

                    foreach (var candidate in ranked)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var isExactCodeMatch = trustedCodes.Count > 0
                            && MediaCodeExtractor.ContainsAnyMatchingCode(trustedCodes, candidate.Title);

                        _logger.LogDebug(
                            "SubtitleCat: candidate title=\"{Title}\", url={Url}, source={Source}, codeMatch={CodeMatch}",
                            candidate.Title,
                            candidate.DetailUrl,
                            candidate.SourceLanguage ?? "<unknown>",
                            isExactCodeMatch);

                        IReadOnlyList<LanguageEntry> languages;
                        try
                        {
                            languages = await client.GetLanguagesAsync(candidate.DetailUrl, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                        {
                            _logger.LogWarning(ex, "SubtitleCat: failed to load detail page {Url}", candidate.DetailUrl);
                            continue;
                        }

                        var orderedLanguages = languages
                            .Where(l => l.HasSubtitle)
                            .Where(l => !hasLanguageFilter || LanguageMap.Matches(l.Code, requestedLanguage, requestedTwoLetter))
                            .Where(l => LanguageMap.AllowedByChinesePreference(l.Code, requestedLanguage, config.ChineseVariantPreference))
                            .OrderBy(l => LanguageMap.ChinesePreferenceOrder(l.Code, requestedLanguage, config.ChineseVariantPreference))
                            .ToList();

                        foreach (var lang in orderedLanguages)
                        {
                            if (!seenUrls.Add(lang.DownloadUrl!))
                            {
                                continue;
                            }

                            var outputLanguage = LanguageMap.ResolveOutputLanguage(lang.Code, requestedLanguage);
                            var bucketKey = LanguageMap.ToThreeLetter(outputLanguage) ?? outputLanguage;

                            perLanguage.TryGetValue(bucketKey, out var alreadyOffered);
                            if (alreadyOffered >= maxPerLanguage)
                            {
                                // Collect up to 2 backup URLs per language bucket when maxPerLanguage == 1
                                // so GetSubtitles can fall back if candidate #1 fails duration/content checks.
                                if (maxPerLanguage == 1)
                                {
                                    if (!fallbackUrlsByLanguage.TryGetValue(bucketKey, out var fbList))
                                    {
                                        fbList = new List<string>();
                                        fallbackUrlsByLanguage[bucketKey] = fbList;
                                    }

                                    if (fbList.Count < 2)
                                    {
                                        fbList.Add(lang.DownloadUrl!);
                                    }
                                }

                                continue;
                            }

                            perLanguage[bucketKey] = alreadyOffered + 1;

                            bool? machineTranslated = null;
                            if (!string.IsNullOrWhiteSpace(candidate.SourceLanguage))
                            {
                                machineTranslated = !LanguageMap.EnglishNameMatches(
                                    candidate.SourceLanguage,
                                    requestedLanguage ?? lang.Code,
                                    requestedTwoLetter);
                            }

                            var token = EncodeToken(lang.DownloadUrl!, outputLanguage, mediaKey, localVideoDurationMs, null);
                            results.Add(new RemoteSubtitleInfo
                            {
                                Id = token,
                                ProviderName = Name,
                                Name = BuildDisplayName(candidate, lang, machineTranslated),
                                Comment = BuildComment(candidate, machineTranslated),
                                Format = "srt",
                                ThreeLetterISOLanguageName = outputLanguage,
                                DownloadCount = candidate.Downloads,
                                CommunityRating = candidate.IsRatedGood ? 10f : (candidate.IsRatedBad ? 1f : (float?)null),
                                MachineTranslated = machineTranslated,
                                IsHashMatch = isExactCodeMatch,
                                Forced = false,
                            });
                        }

                        var haveEnoughBackups = maxPerLanguage > 1
                            || fallbackUrlsByLanguage.Values.Any(v => v.Count >= 1);
                        if (hasLanguageFilter && results.Count - queryResultCountBefore >= maxPerLanguage && haveEnoughBackups)
                        {
                            break;
                        }
                    }

                    // Attach collected fallback URLs to single-result tokens.
                    if (maxPerLanguage == 1 && fallbackUrlsByLanguage.Count > 0)
                    {
                        for (var i = 0; i < results.Count; i++)
                        {
                            var info = results[i];
                            var bucketKey = LanguageMap.ToThreeLetter(info.ThreeLetterISOLanguageName) ?? info.ThreeLetterISOLanguageName;
                            if (bucketKey is not null
                                && fallbackUrlsByLanguage.TryGetValue(bucketKey, out var fbUrls)
                                && fbUrls.Count > 0)
                            {
                                var decoded = DecodeToken(info.Id);
                                if (decoded.FallbackUrls is null || decoded.FallbackUrls.Count == 0)
                                {
                                    info.Id = EncodeToken(decoded.Url, decoded.Language, decoded.MediaKey, decoded.VideoDurationMs, fbUrls);
                                }
                            }
                        }
                    }

                    var added = results.Count - queryResultCountBefore;
                    _logger.LogInformation(
                        "SubtitleCat: query #{Index} added {Added} subtitle result(s); total={TotalResults}",
                        queryIndex + 1,
                        added,
                        results.Count);

                    if (added > 0 && hasLanguageFilter)
                    {
                        break;
                    }

                    if (isCodeQuery && added > 0)
                    {
                        break;
                    }
                }

                _logger.LogInformation("SubtitleCat: Search completed. Returning {Count} subtitle candidates.", results.Count);
                return results;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("SubtitleCat: Search cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SubtitleCat: Search failed.");
                throw;
            }
        }

        /// <inheritdoc />
        public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
        {
            _logger.LogInformation("SubtitleCat: GetSubtitles called.");

            var token = DecodeToken(id);
            var client = CreateClient();

            var urls = new List<string> { token.Url };
            if (token.FallbackUrls is not null)
            {
                foreach (var fb in token.FallbackUrls)
                {
                    if (!string.IsNullOrWhiteSpace(fb) && !urls.Contains(fb, StringComparer.OrdinalIgnoreCase))
                    {
                        urls.Add(fb);
                    }
                }
            }

            foreach (var url in urls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogInformation("SubtitleCat: downloading subtitle. Language={Language}, Url={Url}", token.Language, url);

                var bytes = await client.DownloadValidatedSubtitleAsync(
                    url,
                    token.VideoDurationMs,
                    token.Language,
                    cancellationToken).ConfigureAwait(false);

                if (bytes is not null)
                {
                    _recentDownloads.RecordDownload(token.MediaKey, token.Language);
                    _logger.LogInformation("SubtitleCat: subtitle download validated & completed. Bytes={Bytes}", bytes.Length);

                    return new SubtitleResponse
                    {
                        Format = "srt",
                        Language = token.Language,
                        Stream = new MemoryStream(bytes),
                    };
                }
            }

            throw new InvalidOperationException($"SubtitleCat: no valid SRT subtitle passed verification from {token.Url}");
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

        private SubtitleCatClient CreateClient()
        {
            var httpClient = _httpClientFactory.CreateClient(nameof(SubtitleCatProvider));
            var timeoutSeconds = Plugin.Instance?.Configuration.RequestTimeoutSeconds ?? 15;
            httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds));
            return new SubtitleCatClient(httpClient, _logger);
        }

        private static string BuildDisplayName(TitleSearchResult candidate, LanguageEntry language, bool? machineTranslated)
        {
            var sb = new StringBuilder(candidate.Title);
            sb.Append(" [").Append(language.DisplayName).Append(']');

            if (machineTranslated == false)
            {
                sb.Append(" · original");
            }
            else if (machineTranslated == true && !string.IsNullOrWhiteSpace(candidate.SourceLanguage))
            {
                sb.Append(" · from ").Append(candidate.SourceLanguage);
            }

            if (candidate.IsRatedGood)
            {
                sb.Append(" · rated good");
            }

            if (candidate.Downloads is int downloads && downloads > 0)
            {
                sb.Append(" · ").Append(downloads.ToString(CultureInfo.InvariantCulture)).Append(" downloads");
            }

            if (candidate.SizeBytes is long size && size > 0)
            {
                sb.Append(" · ").Append(Math.Max(1, size / 1024).ToString(CultureInfo.InvariantCulture)).Append(" KB");
            }

            return sb.ToString();
        }

        private static string? BuildComment(TitleSearchResult candidate, bool? machineTranslated)
        {
            if (string.IsNullOrWhiteSpace(candidate.SourceLanguage))
            {
                return null;
            }

            return machineTranslated == false
                ? $"Original subtitle ({candidate.SourceLanguage})"
                : $"Translated from {candidate.SourceLanguage}";
        }

        private static string EncodeToken(
            string url,
            string language,
            string? mediaKey,
            long? videoDurationMs,
            IReadOnlyList<string>? fallbackUrls)
        {
            var payload = JsonSerializer.Serialize(new SubtitleToken(url, language, mediaKey, videoDurationMs, fallbackUrls));
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        }

        private static SubtitleToken DecodeToken(string id)
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(id));
            return JsonSerializer.Deserialize<SubtitleToken>(json)
                   ?? throw new InvalidOperationException("SubtitleCat: malformed subtitle id.");
        }

        private sealed record SubtitleToken(
            string Url,
            string Language,
            string? MediaKey = null,
            long? VideoDurationMs = null,
            IReadOnlyList<string>? FallbackUrls = null);
    }
}
