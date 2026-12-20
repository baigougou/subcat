using System.Net.Http;
using System.Text;
using Jellyfin.Plugin.SubtitleCat.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class SubtitleCatClientTests
    {
        [Fact]
        public void ParseSearchHtml_ExtractsMetricsRatingAndSourceLanguage()
        {
            const string html = """
                <html><body>
                <table class="table sub-table"><tbody>
                  <tr>
                    <td><a href="subs/1027/Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG.html">Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG</a> (translated from English)</td>
                    <td class="sub-table__stars"><span title="Rated good by users">👍</span></td>
                    <td class="sub-table__metric"><span class="sub-table__metric-label">Size</span><span class="sub-table__metric-value">39 KB</span></td>
                    <td class="sub-table__metric"><span class="sub-table__metric-label">Downloads</span><span class="sub-table__metric-value">40<span class="sub-table__metric-unit"> downloads</span></span></td>
                    <td class="sub-table__metric"><span class="sub-table__metric-label">Languages</span><span class="sub-table__metric-value">40<span class="sub-table__metric-unit"> languages</span></span></td>
                  </tr>
                </tbody></table>
                </body></html>
                """;

            using var http = new HttpClient();
            var client = new SubtitleCatClient(http, NullLogger.Instance);
            var rows = client.ParseSearchHtml(html);

            Assert.Single(rows);
            var row = rows[0];
            Assert.Equal("https://www.subtitlecat.com/subs/1027/Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG.html", row.DetailUrl);
            Assert.Equal("Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG", row.Title);
            Assert.True(row.IsRatedGood);
            Assert.Equal(40, row.Downloads);
            Assert.Equal(39 * 1024, row.SizeBytes);
            Assert.Equal(40, row.LanguageCount);
            Assert.Equal("English", row.SourceLanguage);
        }

        [Fact]
        public void ParseDetailHtml_ExtractsDownloadableAndTranslateOnlyLanguages()
        {
            const string html = """
                <html><body>
                <div class="sub-single">
                  <span><img src="/assets/flags/cn.png" alt="zh-CN" class="flag"></span>
                  <span>Chinese (Simplified)</span>
                  <span><a id="download_zh-CN" href="/subs/1517/test-zh-CN.srt" class="green-link">Download</a></span>
                </div>
                <div class="sub-single">
                  <span><img src="/assets/flags/tw.png" alt="zh-TW" class="flag"></span>
                  <span>Chinese (Traditional)</span>
                  <span><button id="zh-TW" class="yellow-link">Translate</button></span>
                </div>
                </body></html>
                """;

            using var http = new HttpClient();
            var client = new SubtitleCatClient(http, NullLogger.Instance);
            var entries = client.ParseDetailHtml(html);

            Assert.Equal(2, entries.Count);
            Assert.Equal("zh-CN", entries[0].Code);
            Assert.Equal("Chinese (Simplified)", entries[0].DisplayName);
            Assert.Equal("https://www.subtitlecat.com/subs/1517/test-zh-CN.srt", entries[0].DownloadUrl);
            Assert.True(entries[0].HasSubtitle);

            Assert.Equal("zh-TW", entries[1].Code);
            Assert.Equal("Chinese (Traditional)", entries[1].DisplayName);
            Assert.False(entries[1].HasSubtitle);
        }

        [Fact]
        public void LooksLikeValidSrt_ValidatesTimestampsAndRejectsHtmlOrEmpty()
        {
            var valid = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:03,500\r\nHello world\r\n");
            var html = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Error 404</body></html>");
            var empty = Encoding.UTF8.GetBytes("   ");
            var garbage = Encoding.UTF8.GetBytes("File not found on server.");

            Assert.True(SubtitleCatClient.LooksLikeValidSrt(valid));
            Assert.False(SubtitleCatClient.LooksLikeValidSrt(html));
            Assert.False(SubtitleCatClient.LooksLikeValidSrt(empty));
            Assert.False(SubtitleCatClient.LooksLikeValidSrt(garbage));
        }
    }
}
