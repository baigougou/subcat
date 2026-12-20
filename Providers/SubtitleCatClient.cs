using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;
using Jellyfin.Plugin.SubtitleCat.Util;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleCat.Providers
{
    /// <summary>
    /// Thin scraping client for subtitlecat.com. There is no public API, so
    /// this parses the same two page types a human browser would hit:
    /// the search-results page and a title's detail page.
    ///
    /// The site's markup isn't guaranteed to stay stable - if subtitlecat
    /// changes its templates this is the only file that should need updates.
    /// </summary>
    internal sealed class SubtitleCatClient
    {
        private const string BaseUrl = "https://www.subtitlecat.com";

        /// <summary>
        /// The first integer in a metric cell. The cell's text is e.g.
        /// "13 downloads" / "13 languages" because the unit is a nested
        /// &lt;span&gt; whose InnerText is concatenated by HtmlAgilityPack.
        /// </summary>
        private static readonly Regex MetricNumber = new(@"(\d+)", RegexOptions.Compiled);

        /// <summary>Matches the "65 KB" / "1.2 MB" form of the Size cell.</summary>
        private static readonly Regex SizePattern = new(
            @"([\d.]+)\s*(TB|GB|MB|KB|B)?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Matches the source-language label subtitlecat prints after a row's
        /// title, e.g. "(translated from Chinese)". Note that this text sits
        /// in the surrounding &lt;td&gt;, *outside* the &lt;a&gt; element.
        /// </summary>
        private static readonly Regex SourceLanguagePattern = new(
            @"\(\s*translated\s+from\s+(?<lang>[^)]+?)\s*\)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Matches a standard SRT cue timestamp line such as "00:01:23,456 --> 00:01:25,789".</summary>
        private static readonly Regex SrtTimestampPattern = new(
            @"\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}\s*-->\s*\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}",
            RegexOptions.Compiled);

        private readonly HttpClient _httpClient;
        private readonly ILogger _logger;

        public SubtitleCatClient(HttpClient httpClient, ILogger logger)
        {
            _httpClient = httpClient;
            _logger = logger;
        }

        /// <summary>
        /// Runs a title search and returns the candidate rows, in the order
        /// subtitlecat returned them (which is roughly relevance/recency).
        /// </summary>
        public async Task<IReadOnlyList<TitleSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
        {
            var url = $"{BaseUrl}/index.php?search={Uri.EscapeDataString(query)}";
            var html = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            if (html is null)
            {
                return Array.Empty<TitleSearchResult>();
            }

            return ParseSearchHtml(html, url);
        }

        internal IReadOnlyList<TitleSearchResult> ParseSearchHtml(string html, string? sourceUrl = null)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var results = new List<TitleSearchResult>();

            // NOTE: the search-results page renders its rows with *relative*
            // hrefs ("subs/1330/foo.html"), whereas the detail page uses
            // root-absolute ones ("/subs/815/foo.srt"). Matching on "subs/"
            // (no leading slash) covers both forms.
            var links = doc.DocumentNode.SelectNodes("//a[contains(@href,'subs/') and contains(@href,'.html')]");
            if (links is null)
            {
                _logger.LogDebug(
                    "subtitlecat.com search page {Url} contained no subtitle links.",
                    sourceUrl ?? "<html-fixture>");
                return results;
            }

            foreach (var link in links)
            {
                var href = link.GetAttributeValue("href", string.Empty);
                if (string.IsNullOrEmpty(href) || href.Contains("list_all.php", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = HtmlEntity.DeEntitize(link.InnerText)?.Trim();
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                var absolute = ResolveUrl(href);
                if (results.Any(r => string.Equals(r.DetailUrl, absolute, StringComparison.OrdinalIgnoreCase)))
                {
                    continue; // dedupe
                }

                var (downloads, sizeBytes, languageCount) = ParseRowMetrics(link);

                results.Add(new TitleSearchResult(
                    absolute,
                    title,
                    ParseRating(link),
                    downloads,
                    sizeBytes,
                    languageCount,
                    ParseSourceLanguage(link)));
            }

            return results;
        }

        /// <summary>
        /// Loads a title's detail page and returns every language row found on it.
        /// </summary>
        public async Task<IReadOnlyList<LanguageEntry>> GetLanguagesAsync(string detailUrl, CancellationToken cancellationToken)
        {
            var html = await GetStringAsync(detailUrl, cancellationToken).ConfigureAwait(false);
            if (html is null)
            {
                return Array.Empty<LanguageEntry>();
            }

            return ParseDetailHtml(html);
        }

        internal IReadOnlyList<LanguageEntry> ParseDetailHtml(string html)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var entries = new List<LanguageEntry>();

            // Preferred path: subtitlecat wraps every language item in
            // <div class="sub-single"> with its flag <img>, display name <span>,
            // and either a .srt Download <a> or a Translate <button>.
            var cards = doc.DocumentNode.SelectNodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' sub-single ')]");
            if (cards is not null && cards.Count > 0)
            {
                foreach (var card in cards)
                {
                    var flag = card.SelectSingleNode(".//img[contains(@src,'/flags/')]");
                    var code = flag?.GetAttributeValue("alt", string.Empty).Trim();
                    if (string.IsNullOrEmpty(code))
                    {
                        continue;
                    }

                    string displayName = string.Empty;
                    var spans = card.SelectNodes("./span");
                    if (spans is not null)
                    {
                        foreach (var span in spans)
                        {
                            if (span.SelectSingleNode(".//img | .//a | .//button") is not null)
                            {
                                continue;
                            }

                            var text = HtmlEntity.DeEntitize(span.InnerText)?.Trim();
                            if (!string.IsNullOrEmpty(text)
                                && !string.Equals(text, "Translate", StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(text, "Download", StringComparison.OrdinalIgnoreCase))
                            {
                                displayName = text;
                                break;
                            }
                        }
                    }

                    string? downloadUrl = null;
                    var downloadLinks = card.SelectNodes(".//a[@href]");
                    if (downloadLinks is not null)
                    {
                        foreach (var link in downloadLinks)
                        {
                            var href = link.GetAttributeValue("href", string.Empty);
                            if (href.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                            {
                                downloadUrl = ResolveUrl(href);
                                break;
                            }
                        }
                    }

                    entries.Add(new LanguageEntry(code, string.IsNullOrEmpty(displayName) ? code : displayName, downloadUrl));
                }

                if (entries.Count > 0)
                {
                    return entries;
                }
            }

            // Fallback path: walk following nodes after each flag <img> in case
            // the site renames the .sub-single wrapper class.
            var flags = doc.DocumentNode.SelectNodes("//img[contains(@src,'/flags/')]");
            if (flags is null)
            {
                return entries;
            }

            foreach (var flag in flags)
            {
                var code = flag.GetAttributeValue("alt", string.Empty).Trim();
                if (string.IsNullOrEmpty(code))
                {
                    continue;
                }

                string displayName = string.Empty;
                string? downloadUrl = null;

                var following = flag.SelectNodes("following::node()[position()<=20]");
                if (following != null)
                {
                    foreach (var node in following)
                    {
                        if (string.Equals(node.Name, "img", StringComparison.OrdinalIgnoreCase)
                            && node.GetAttributeValue("src", string.Empty).Contains("/flags/", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        if (string.Equals(node.Name, "a", StringComparison.OrdinalIgnoreCase))
                        {
                            var href = node.GetAttributeValue("href", string.Empty);
                            if (href.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                            {
                                downloadUrl = ResolveUrl(href);
                                break;
                            }

                            continue;
                        }

                        if (string.IsNullOrEmpty(displayName) && string.Equals(node.Name, "#text", StringComparison.OrdinalIgnoreCase))
                        {
                            var text = HtmlEntity.DeEntitize(node.InnerText)?.Trim();
                            if (!string.IsNullOrEmpty(text) && !string.Equals(text, "Translate", StringComparison.OrdinalIgnoreCase))
                            {
                                displayName = text;
                            }
                        }
                    }
                }

                entries.Add(new LanguageEntry(code, string.IsNullOrEmpty(displayName) ? code : displayName, downloadUrl));
            }

            return entries;
        }

        /// <summary>
        /// Downloads the raw bytes of a .srt file and verifies it is genuine,
        /// properly timed, target-language subtitle content.
        /// </summary>
        public Task<byte[]?> DownloadSubtitleAsync(string absoluteSrtUrl, CancellationToken cancellationToken)
        {
            return DownloadValidatedSubtitleAsync(absoluteSrtUrl, localVideoDurationMs: null, requestedLanguage: null, cancellationToken);
        }

        public async Task<byte[]?> DownloadValidatedSubtitleAsync(
            string absoluteSrtUrl,
            long? localVideoDurationMs,
            string? requestedLanguage,
            CancellationToken cancellationToken)
        {
            if (!absoluteSrtUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !absoluteSrtUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "subtitlecat.com: refusing to download non-http subtitle url {Url}",
                    absoluteSrtUrl);
                return null;
            }

            using var response = await SendAsync(absoluteSrtUrl, cancellationToken).ConfigureAwait(false);
            if (response is null || !response.IsSuccessStatusCode)
            {
                return null;
            }

            var rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var bytes = ThunderClient.NormalizeTextEncodingToUtf8(rawBytes);

            if (!LooksLikeValidSrt(bytes))
            {
                _logger.LogWarning(
                    "subtitlecat.com returned invalid or non-SRT payload ({Bytes} bytes) for {Url}",
                    rawBytes.Length,
                    absoluteSrtUrl);
                return null;
            }

            var cleaned = SubtitleContentAnalyzer.StripLeadingSpamCues(bytes, "srt");
            var analysis = SubtitleContentAnalyzer.Analyze(cleaned, "srt");
            if (!SubtitleContentAnalyzer.IsAcceptableContent(
                    analysis,
                    "srt",
                    localVideoDurationMs,
                    requestedLanguage,
                    out var reason))
            {
                _logger.LogWarning(
                    "subtitlecat.com: rejecting downloaded SRT {Url} ({Reason}).",
                    absoluteSrtUrl,
                    reason);
                return null;
            }

            return cleaned;
        }

        internal static bool LooksLikeValidSrt(byte[] bytes)
        {
            if (bytes is null || bytes.Length < 16)
            {
                return false;
            }

            if (LooksLikeHtml(bytes))
            {
                return false;
            }

            // Probe up to the first 8 KB for at least one SRT timestamp cue ("00:00:01,000 --> 00:00:02,000").
            var probeLength = Math.Min(bytes.Length, 8192);
            var probe = Encoding.UTF8.GetString(bytes, 0, probeLength);
            return SrtTimestampPattern.IsMatch(probe);
        }

        private static bool LooksLikeHtml(byte[] bytes)
        {
            var probeLength = Math.Min(bytes.Length, 256);
            var probe = Encoding.UTF8.GetString(bytes, 0, probeLength).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            return probe.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                   || probe.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
                   || probe.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
                   || probe.StartsWith("<body", StringComparison.OrdinalIgnoreCase);
        }

        private static (int? Downloads, long? SizeBytes, int? LanguageCount) ParseRowMetrics(HtmlNode link)
        {
            int? downloads = null;
            long? sizeBytes = null;
            int? languageCount = null;

            var row = link.Ancestors("tr").FirstOrDefault();
            if (row is null)
            {
                return (downloads, sizeBytes, languageCount);
            }

            var metrics = row.SelectNodes(".//td[contains(@class,'sub-table__metric')]");
            if (metrics is null)
            {
                return (downloads, sizeBytes, languageCount);
            }

            foreach (var metric in metrics)
            {
                var label = metric.SelectSingleNode(".//span[contains(@class,'sub-table__metric-label')]")?.InnerText
                            ?? string.Empty;
                var value = metric.SelectSingleNode(".//span[contains(@class,'sub-table__metric-value')]")?.InnerText
                            ?? string.Empty;

                if (label.Contains("Size", StringComparison.OrdinalIgnoreCase))
                {
                    sizeBytes = ParseSize(value);
                }
                else if (label.Contains("Download", StringComparison.OrdinalIgnoreCase))
                {
                    downloads = ParseLeadingInt(value);
                }
                else if (label.Contains("Language", StringComparison.OrdinalIgnoreCase))
                {
                    languageCount = ParseLeadingInt(value);
                }
            }

            return (downloads, sizeBytes, languageCount);
        }

        private static string? ParseSourceLanguage(HtmlNode link)
        {
            var cell = link.ParentNode;
            if (cell is null)
            {
                return null;
            }

            var text = HtmlEntity.DeEntitize(cell.InnerText);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var match = SourceLanguagePattern.Match(text);
            return match.Success ? match.Groups["lang"].Value.Trim() : null;
        }

        private static UserRating ParseRating(HtmlNode link)
        {
            var row = link.Ancestors("tr").FirstOrDefault();
            var badge = row?.SelectSingleNode(".//td[contains(@class,'sub-table__stars')]//*[@title]");
            var tooltip = badge?.GetAttributeValue("title", string.Empty) ?? string.Empty;

            if (tooltip.Contains("good", StringComparison.OrdinalIgnoreCase))
            {
                return UserRating.Good;
            }

            if (tooltip.Contains("bad", StringComparison.OrdinalIgnoreCase))
            {
                return UserRating.Bad;
            }

            return UserRating.None;
        }

        private static int? ParseLeadingInt(string value)
        {
            var match = MetricNumber.Match(value);
            return match.Success
                   && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        private static long? ParseSize(string value)
        {
            var match = SizePattern.Match(value);
            if (!match.Success
                || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
            {
                return null;
            }

            var multiplier = match.Groups[2].Value.ToUpperInvariant() switch
            {
                "TB" => 1024L * 1024 * 1024 * 1024,
                "GB" => 1024L * 1024 * 1024,
                "MB" => 1024L * 1024,
                "KB" => 1024L,
                _ => 1L,
            };

            return (long)(amount * multiplier);
        }

        internal static string ResolveUrl(string href)
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute))
            {
                if (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
                {
                    return absolute.ToString();
                }

                if (!href.StartsWith('/'))
                {
                    return href;
                }
            }

            if (href.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + href;
            }

            return href.StartsWith('/') ? BaseUrl + href : BaseUrl + "/" + href;
        }

        private async Task<string?> GetStringAsync(string url, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(url, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "subtitlecat.com returned HTTP {StatusCode} for {Url}",
                    (int)response.StatusCode,
                    url);
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<HttpResponseMessage?> SendAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36 Jellyfin-SubtitleCat-Plugin");

                var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                return response;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "Request to subtitlecat.com failed for {Url}", url);
                return null;
            }
        }
    }
}
