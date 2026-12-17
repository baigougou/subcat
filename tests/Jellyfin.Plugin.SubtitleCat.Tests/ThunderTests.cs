using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Providers;
using Jellyfin.Plugin.SubtitleCat.Util;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class ThunderTests
    {
        [Fact]
        public void XunleiCidCalculator_SmallFile_MatchesFullSha1()
        {
            var data = Encoding.UTF8.GetBytes("small video test payload");
            using var ms = new MemoryStream(data);

            var expected = Convert.ToHexString(SHA1.HashData(data));
            Assert.Equal(expected, XunleiCidCalculator.Calculate(ms));
        }

        [Fact]
        public void XunleiCidCalculator_LargeFile_HashesThree20KbSlices()
        {
            var totalSize = 300_000;
            var data = new byte[totalSize];
            for (var i = 0; i < totalSize; i++)
            {
                data[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var expectedSlice = new byte[XunleiCidCalculator.SmallFileThreshold];
            Buffer.BlockCopy(data, 0, expectedSlice, 0, XunleiCidCalculator.BlockSize);
            Buffer.BlockCopy(data, totalSize / 3, expectedSlice, XunleiCidCalculator.BlockSize, XunleiCidCalculator.BlockSize);
            Buffer.BlockCopy(data, totalSize - XunleiCidCalculator.BlockSize, expectedSlice, XunleiCidCalculator.BlockSize * 2, XunleiCidCalculator.BlockSize);
            var expected = Convert.ToHexString(SHA1.HashData(expectedSlice));

            using var ms = new MemoryStream(data);
            Assert.Equal(expected, XunleiCidCalculator.Calculate(ms));
        }

        [Fact]
        public void ThunderClient_ParseResponseJson_ParsesSupportedFormatsAndSkipsArchives()
        {
            const string json = """
                {
                  "code": 0,
                  "result": "ok",
                  "data": [
                    {
                      "url": "https://subtitle.v.geilijiasu.com/9F/D6/test1.srt",
                      "ext": "srt",
                      "name": "ABW-108.chs.srt",
                      "duration": 6920520,
                      "languages": ["简体"],
                      "score": 8.5,
                      "fingerprintf_score": 95,
                      "extra_name": "（网友上传）"
                    },
                    {
                      "url": "https://subtitle.v.geilijiasu.com/9F/D6/test2.zip",
                      "ext": "zip",
                      "name": "ABW-108.zip",
                      "languages": ["简体"]
                    }
                  ]
                }
                """;

            using var http = new HttpClient();
            var client = new ThunderClient(http, NullLogger.Instance);
            var items = client.ParseResponseJson(json, isCidMatch: true);

            Assert.Single(items);
            Assert.Equal("srt", items[0].Format);
            Assert.Equal("ABW-108.chs.srt", items[0].Name);
            Assert.True(items[0].IsCidMatch);
            Assert.Equal(8.5, items[0].Score);
            Assert.Equal(95, items[0].FingerprintScore);
        }

        [Fact]
        public void ThunderClient_ValidatesSrtAndAssAndNormalizesUtf16()
        {
            var utf16Srt = Encoding.Unicode.GetPreamble();
            var body = Encoding.Unicode.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\n你好世界\r\n");
            var combined = new byte[utf16Srt.Length + body.Length];
            Buffer.BlockCopy(utf16Srt, 0, combined, 0, utf16Srt.Length);
            Buffer.BlockCopy(body, 0, combined, utf16Srt.Length, body.Length);

            var normalized = ThunderClient.NormalizeTextEncodingToUtf8(combined);
            Assert.Contains("你好世界", Encoding.UTF8.GetString(normalized));
            Assert.True(ThunderClient.LooksLikeValidSubtitle(normalized, "srt"));

            var assBytes = Encoding.UTF8.GetBytes("[Script Info]\nTitle: Test\n[Events]\nDialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,你好\n");
            Assert.True(ThunderClient.LooksLikeValidSubtitle(assBytes, "ass"));

            var htmlBytes = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Not found</body></html>");
            Assert.False(ThunderClient.LooksLikeValidSubtitle(htmlBytes, "srt"));
            Assert.False(ThunderClient.LooksLikeValidSubtitle(htmlBytes, "ass"));
        }

        [Fact]
        public void ThunderProvider_RankAndFilter_PrefersCidAndSimplifiedAndRejectsWrongCodeOrLanguage()
        {
            var config = new PluginConfiguration
            {
                ChineseVariantPreference = ChineseVariant.PreferSimplified,
            };

            var items = new[]
            {
                // English-only subtitle when asking for Chinese -> rejected
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/en.srt",
                    Format = "srt",
                    Name = "ABW-108.eng.srt",
                    Languages = new[] { "英语" },
                    Score = 10,
                    IsCidMatch = true,
                },
                // Traditional CID match
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/cht.srt",
                    Format = "srt",
                    Name = "ABW-108.cht.srt",
                    Languages = new[] { "繁体" },
                    Score = 9,
                    IsCidMatch = true,
                },
                // Simplified CID match -> should rank #1
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/chs.srt",
                    Format = "srt",
                    Name = "ABW-108.chs.srt",
                    Languages = new[] { "简体" },
                    Score = 8,
                    IsCidMatch = true,
                },
                // Wrong code on name-only search -> rejected
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/wrong.srt",
                    Format = "srt",
                    Name = "ABW-999.chs.srt",
                    Languages = new[] { "简体" },
                    Score = 10,
                    IsCidMatch = false,
                },
            };

            var ranked = ThunderSubtitleProvider.RankAndFilterThunderItems(
                items,
                query: "ABW-108",
                isCodeQuery: true,
                mediaCode: "ABW-108",
                season: null,
                episode: null,
                year: null,
                requestedLanguage: "chi",
                requestedTwoLetter: "zh",
                localMeta: null,
                config: config);

            Assert.Equal(2, ranked.Count);
            Assert.Equal("https://example.com/chs.srt", ranked[0].Url);
            Assert.Equal("https://example.com/cht.srt", ranked[1].Url);
        }
    }
}
