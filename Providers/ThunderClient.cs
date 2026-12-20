using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubtitleCat.Util;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleCat.Providers
{
    /// <summary>
    /// Client for Xunlei (Thunder) subtitle oracle API:
    ///   https://api-shoulei-ssl.xunlei.com/oracle/subtitle?cid=...
    ///   https://api-shoulei-ssl.xunlei.com/oracle/subtitle?name=...
    /// No account or API key required.
    /// </summary>
    internal sealed class ThunderClient
    {
        private const string Endpoint = "https://api-shoulei-ssl.xunlei.com/oracle/subtitle";

        private static readonly HashSet<string> SupportedFormats = new(StringComparer.OrdinalIgnoreCase)
        {
            "srt", "ass", "ssa", "vtt", "sub",
        };

        private static readonly Regex SrtOrVttTimestamp = new(
            @"\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}\s*-->\s*\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}",
            RegexOptions.Compiled);

        private readonly HttpClient _httpClient;
        private readonly ILogger _logger;

        static ThunderClient()
        {
            // Required on .NET Core / .NET 8+ so GB18030 (54936) and GBK (936) legacy
            // Chinese subtitles decode cleanly to UTF-8 instead of throwing NotSupportedException.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public ThunderClient(HttpClient httpClient, ILogger logger)
        {
            _httpClient = httpClient;
            _logger = logger;
        }

        public async Task<IReadOnlyList<ThunderSubtitleItem>> SearchByCidAsync(string cid, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(cid))
            {
                return Array.Empty<ThunderSubtitleItem>();
            }

            var url = $"{Endpoint}?cid={Uri.EscapeDataString(cid)}";
            var json = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return json is null ? Array.Empty<ThunderSubtitleItem>() : ParseResponseJson(json, isCidMatch: true);
        }

        public async Task<IReadOnlyList<ThunderSubtitleItem>> SearchByNameAsync(string name, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return Array.Empty<ThunderSubtitleItem>();
            }

            var url = $"{Endpoint}?name={Uri.EscapeDataString(name)}";
            var json = await GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return json is null ? Array.Empty<ThunderSubtitleItem>() : ParseResponseJson(json, isCidMatch: false);
        }

        internal IReadOnlyList<ThunderSubtitleItem> ParseResponseJson(string json, bool isCidMatch)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return Array.Empty<ThunderSubtitleItem>();
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return Array.Empty<ThunderSubtitleItem>();
                }

                if (root.TryGetProperty("code", out var codeEl)
                    && codeEl.ValueKind == JsonValueKind.Number
                    && codeEl.TryGetInt32(out var code)
                    && code != 0)
                {
                    return Array.Empty<ThunderSubtitleItem>();
                }

                if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                {
                    return Array.Empty<ThunderSubtitleItem>();
                }

                var items = new List<ThunderSubtitleItem>();
                var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in dataEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var url = GetString(entry, "url");
                    if (string.IsNullOrWhiteSpace(url)
                        || (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var name = GetString(entry, "name") ?? string.Empty;
                    var ext = NormalizeFormat(GetString(entry, "ext"), name, url);
                    if (ext is null)
                    {
                        continue;
                    }

                    if (!seenUrls.Add(url))
                    {
                        continue;
                    }

                    var languages = new List<string>();
                    if (entry.TryGetProperty("languages", out var langsEl) && langsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var langEl in langsEl.EnumerateArray())
                        {
                            var langStr = langEl.ValueKind == JsonValueKind.String ? langEl.GetString()?.Trim() : null;
                            if (!string.IsNullOrWhiteSpace(langStr))
                            {
                                languages.Add(langStr);
                            }
                        }
                    }

                    items.Add(new ThunderSubtitleItem
                    {
                        Url = url,
                        Format = ext,
                        Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(url) : name.Trim(),
                        Languages = languages,
                        Score = GetDouble(entry, "score"),
                        FingerprintScore = GetDouble(entry, "fingerprintf_score"),
                        ExtraName = GetString(entry, "extra_name"),
                        DurationMs = GetInt64(entry, "duration"),
                        IsCidMatch = isCidMatch,
                    });
                }

                return items;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Thunder: failed to parse subtitle API JSON response.");
                return Array.Empty<ThunderSubtitleItem>();
            }
        }

        public Task<byte[]?> DownloadSubtitleAsync(string url, string format, CancellationToken cancellationToken)
        {
            return DownloadValidatedSubtitleAsync(url, format, localVideoDurationMs: null, requestedLanguage: null, cancellationToken);
        }

        public async Task<byte[]?> DownloadValidatedSubtitleAsync(
            string url,
            string format,
            long? localVideoDurationMs,
            string? requestedLanguage,
            CancellationToken cancellationToken)
        {
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Thunder: refusing non-http subtitle url {Url}", url);
                return null;
            }

            using var response = await SendAsync(url, cancellationToken).ConfigureAwait(false);
            if (response is null || !response.IsSuccessStatusCode)
            {
                return null;
            }

            var rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var normalized = NormalizeTextEncodingToUtf8(rawBytes);

            if (!LooksLikeValidSubtitle(normalized, format))
            {
                _logger.LogWarning(
                    "Thunder: downloaded payload ({Bytes} bytes) for {Url} is not a valid {Format} subtitle.",
                    rawBytes.Length,
                    url,
                    format);
                return null;
            }

            var cleaned = SubtitleContentAnalyzer.StripLeadingSpamCues(normalized, format);
            var analysis = SubtitleContentAnalyzer.Analyze(cleaned, format);
            if (!SubtitleContentAnalyzer.IsAcceptableContent(
                    analysis,
                    format,
                    localVideoDurationMs,
                    requestedLanguage,
                    out var reason))
            {
                _logger.LogWarning(
                    "Thunder: rejecting downloaded {Format} subtitle {Url} ({Reason}).",
                    format,
                    url,
                    reason);
                return null;
            }

            return cleaned;
        }

        /// <summary>
        /// Normalizes UTF-16 or legacy GB18030/GBK/Big5 subtitle files (common in Xunlei's
        /// archive) to UTF-8 so Jellyfin players render Chinese characters cleanly.
        /// </summary>
        internal static byte[] NormalizeTextEncodingToUtf8(byte[] bytes)
        {
            if (bytes is null || bytes.Length < 2)
            {
                return bytes ?? Array.Empty<byte>();
            }

            // UTF-8 BOM
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return bytes;
            }

            // UTF-16 LE BOM
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                var text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                return Encoding.UTF8.GetBytes(text);
            }

            // UTF-16 BE BOM
            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                var text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                return Encoding.UTF8.GetBytes(text);
            }

            // Heuristic for BOM-less UTF-16 LE / BE (interleaved NUL bytes on ASCII timestamps).
            if (bytes.Length >= 16 && bytes[1] == 0x00 && bytes[3] == 0x00 && bytes[0] != 0x00)
            {
                var text = Encoding.Unicode.GetString(bytes);
                return Encoding.UTF8.GetBytes(text);
            }

            if (bytes.Length >= 16 && bytes[0] == 0x00 && bytes[2] == 0x00 && bytes[1] != 0x00)
            {
                var text = Encoding.BigEndianUnicode.GetString(bytes);
                return Encoding.UTF8.GetBytes(text);
            }

            // Valid UTF-8 without BOM -> keep as-is.
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                strictUtf8.GetString(bytes);
                return bytes;
            }
            catch (DecoderFallbackException)
            {
                // Non-UTF-8 bytes; decode using GB18030 / GBK / Big5 registered via CodePagesEncodingProvider.
            }

            foreach (var codePage in new[] { 54936, 936, 950 })
            {
                try
                {
                    var encoding = Encoding.GetEncoding(
                        codePage,
                        EncoderFallback.ReplacementFallback,
                        DecoderFallback.ExceptionFallback);
                    var text = encoding.GetString(bytes);
                    return Encoding.UTF8.GetBytes(text);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or DecoderFallbackException)
                {
                    // Try next encoding.
                }
            }

            try
            {
                var lenientGb = Encoding.GetEncoding(54936);
                return Encoding.UTF8.GetBytes(lenientGb.GetString(bytes));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return bytes;
            }
        }

        internal static bool LooksLikeValidSubtitle(byte[] bytes, string format)
        {
            if (bytes is null || bytes.Length < 16)
            {
                return false;
            }

            var probeLength = Math.Min(bytes.Length, 8192);
            var probe = Encoding.UTF8.GetString(bytes, 0, probeLength);
            var trimmed = probe.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

            if (trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<body", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var lower = format.ToLowerInvariant();
            if (lower is "ass" or "ssa")
            {
                var hasAssStructure = probe.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase)
                                      || probe.Contains("Dialogue:", StringComparison.OrdinalIgnoreCase);
                if (!hasAssStructure)
                {
                    return false;
                }

                // Immediately reject Bilibili / AcPlay / DanmakuFactory scrolling bullet-comment files.
                return !SubtitleContentAnalyzer.Analyze(bytes, lower).IsDanmaku;
            }

            return lower switch
            {
                "srt" or "vtt" => SrtOrVttTimestamp.IsMatch(probe),
                "sub" => trimmed.Length >= 16,
                _ => false,
            };
        }

        private static string? NormalizeFormat(string? ext, string name, string url)
        {
            var candidate = ext?.Trim().TrimStart('.');
            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = Path.GetExtension(name).TrimStart('.');
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                var urlNoQuery = url.Split('?')[0];
                candidate = Path.GetExtension(urlNoQuery).TrimStart('.');
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            var lower = candidate.ToLowerInvariant();
            return SupportedFormats.Contains(lower) ? lower : null;
        }

        private static string? GetString(JsonElement obj, string propertyName)
        {
            return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        }

        private static double GetDouble(JsonElement obj, string propertyName)
        {
            if (!obj.TryGetProperty(propertyName, out var el))
            {
                return 0;
            }

            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
            {
                return d;
            }

            if (el.ValueKind == JsonValueKind.String
                && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return 0;
        }

        private static long GetInt64(JsonElement obj, string propertyName)
        {
            if (!obj.TryGetProperty(propertyName, out var el))
            {
                return 0;
            }

            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var n))
            {
                return n;
            }

            if (el.ValueKind == JsonValueKind.String
                && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return 0;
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
                _logger.LogWarning("Thunder API returned HTTP {StatusCode} for {Url}", (int)response.StatusCode, url);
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

                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "Request to Thunder subtitle API failed for {Url}", url);
                return null;
            }
        }
    }
}
